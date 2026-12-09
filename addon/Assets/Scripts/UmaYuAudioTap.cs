using System;
using System.IO;
using System.Threading;
using UnityEngine;

/// <summary>
/// Captures the exact mix Unity feeds to the Live 3D <see cref="AudioListener"/> and stores it as a
/// 16-bit stereo RIFF WAV file that <c>ffmpeg</c> later muxes into the recorded video.
///
/// <para>The capture is split in two halves so no file or heap work ever runs on Unity's audio
/// thread: <see cref="UmaYuAudioTap"/> receives the DSP callback, and <see cref="UmaYuAudioCapture"/>
/// owns the lock-free ring buffer, the background WAV writer and the monotonic sample clock the
/// video frame pacer locks onto.</para>
/// </summary>
public sealed class UmaYuAudioTap : MonoBehaviour
{
    /// <summary>The capture this tap forwards its DSP callbacks to.</summary>
    public UmaYuAudioCapture Capture;

    /// <summary>
    /// Attaches a tap to the scene's active <see cref="AudioListener"/>. A listener is created only
    /// when the loaded scene has none, so the tap never duplicates an existing one.
    /// </summary>
    public static UmaYuAudioTap Attach(UmaYuAudioCapture capture)
    {
        if (capture == null) return null;

        AudioListener listener = FindObjectOfType<AudioListener>();
        GameObject host;
        if (listener != null)
        {
            host = listener.gameObject;
        }
        else
        {
            host = new GameObject("UmaYuRecordingAudioListener");
            host.AddComponent<AudioListener>();
        }

        UmaYuAudioTap tap = host.AddComponent<UmaYuAudioTap>();
        tap.Capture = capture;
        return tap;
    }

    /// <summary>Audio-thread callback: hands the mixed float samples to the capture ring.</summary>
    private void OnAudioFilterRead(float[] data, int channels)
    {
        UmaYuAudioCapture capture = Capture;
        if (capture != null) capture.Push(data, channels);
    }
}

/// <summary>
/// Lock-free single-producer/single-consumer audio ring with a background WAV writer, used to tap
/// the Live 3D mix without stalling the audio thread.
/// </summary>
public sealed class UmaYuAudioCapture
{
    private const int RingSeconds = 4;
    private const int MinRingSamples = 1 << 15;
    private const int WriterPollMilliseconds = 4;
    private const int DrainShorts = 4096;
    private const int HeaderBytes = 44;
    private const int BitsPerSample = 16;
    private const int FallbackSampleRate = 48000;
    private const int StreamBufferBytes = 1 << 18;

    private readonly object _fileGate = new object();
    private short[] _ring;
    private int _ringMask;
    private int _writeIndex;
    private int _readIndex;
    private int _available;
    private int _channels;
    private readonly int _sampleRate;
    private long _capturedFrames;
    private long _droppedFrames;
    private volatile bool _active;
    private volatile bool _stopRequested;
    private volatile string _error;
    private volatile string _path;
    private Thread _writer;
    private FileStream _stream;
    private byte[] _chunk;
    private long _dataBytes;

    public UmaYuAudioCapture()
    {
        _sampleRate = AudioSettings.outputSampleRate > 0
            ? AudioSettings.outputSampleRate
            : FallbackSampleRate;
    }

    /// <summary>Destination WAV path, used by the recorder when muxing.</summary>
    public string Path => _path;

    /// <summary>Monotonic capture clock: the exact number of frames already mixed into the file.</summary>
    public double CapturedSeconds =>
        Interlocked.Read(ref _capturedFrames) / (double)_sampleRate;

    /// <summary>True when at least one audio frame reached the file.</summary>
    public bool HasData => Interlocked.Read(ref _dataBytes) > 0;

    /// <summary>Frames the ring had to drop because the writer could not keep up.</summary>
    public long DroppedFrames => Interlocked.Read(ref _droppedFrames);

    /// <summary>Writer failure text, or null.</summary>
    public string Error => _error;

    /// <summary>Starts capturing into <paramref name="path"/> on a background writer thread.</summary>
    public void Begin(string path)
    {
        _path = path;
        int capacity = _sampleRate * 2 * RingSeconds;
        int size = MinRingSamples;
        while (size < capacity) size <<= 1;
        _ring = new short[size];
        _ringMask = size - 1;
        _chunk = new byte[DrainShorts * 2];
        _active = true;

        _writer = new Thread(WriterLoop)
        {
            IsBackground = true,
            Name = "UmaYuAudioWriter"
        };
        _writer.Start();
    }

    /// <summary>Stops accepting new samples; whatever is already buffered is still written.</summary>
    public void RequestStop()
    {
        _active = false;
        _stopRequested = true;
    }

    /// <summary>Waits for the writer thread to flush the ring and patch the RIFF header.</summary>
    public bool EndAndWait(int timeoutMs)
    {
        Thread writer = _writer;
        if (writer == null) return true;
        if (!writer.Join(timeoutMs)) return false;
        _writer = null;
        return true;
    }

    /// <summary>Audio-thread entry point. Allocation free by construction.</summary>
    public void Push(float[] data, int channels)
    {
        if (!_active || data == null || channels <= 0) return;

        int targetChannels = Volatile.Read(ref _channels);
        if (targetChannels == 0)
        {
            targetChannels = channels;
            Volatile.Write(ref _channels, targetChannels);
        }

        int frames = data.Length / channels;
        if (frames <= 0) return;

        int space = _ring.Length - Volatile.Read(ref _available);
        int maxFrames = space / targetChannels;
        int take = frames < maxFrames ? frames : maxFrames;

        int write = _writeIndex;
        for (int frame = 0; frame < take; frame++)
        {
            int source = frame * channels;
            int target = write + frame * targetChannels;
            for (int channel = 0; channel < targetChannels; channel++)
            {
                int index = source + (channel < channels ? channel : channels - 1);
                float sample = data[index];
                if (sample > 1f) sample = 1f;
                else if (sample < -1f) sample = -1f;
                _ring[(target + channel) & _ringMask] = (short)(sample * 32767f);
            }
        }

        if (take > 0)
        {
            _writeIndex = (write + take * targetChannels) & _ringMask;
            Interlocked.Add(ref _available, take * targetChannels);
            Interlocked.Add(ref _capturedFrames, take);
        }

        if (take < frames)
        {
            Interlocked.Add(ref _droppedFrames, frames - take);
        }
    }

    private void WriterLoop()
    {
        try
        {
            while (true)
            {
                int available = Volatile.Read(ref _available);
                if (available <= 0)
                {
                    if (_stopRequested && Volatile.Read(ref _available) <= 0) break;
                    Thread.Sleep(WriterPollMilliseconds);
                    continue;
                }

                EnsureFile();
                if (_stream == null)
                {
                    Thread.Sleep(WriterPollMilliseconds);
                    continue;
                }

                Drain(available < DrainShorts ? available : DrainShorts);
            }
        }
        catch (Exception ex)
        {
            _error = ex.Message;
        }
        finally
        {
            CloseFile();
        }
    }

    private void EnsureFile()
    {
        if (_stream != null) return;
        int channels = Volatile.Read(ref _channels);
        if (channels <= 0) return;

        lock (_fileGate)
        {
            if (_stream != null) return;
            string directory = System.IO.Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            _stream = new FileStream(_path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read,
                StreamBufferBytes);
            WriteHeader(0, channels);
        }
    }

    private void Drain(int samples)
    {
        int read = _readIndex;
        byte[] chunk = _chunk;
        for (int i = 0; i < samples; i++)
        {
            short value = _ring[(read + i) & _ringMask];
            chunk[i * 2] = (byte)value;
            chunk[i * 2 + 1] = (byte)((value >> 8) & 0xFF);
        }
        _readIndex = (read + samples) & _ringMask;
        Interlocked.Add(ref _available, -samples);
        _stream.Write(chunk, 0, samples * 2);
        Interlocked.Add(ref _dataBytes, samples * 2);
    }

    private void CloseFile()
    {
        lock (_fileGate)
        {
            if (_stream == null) return;
            try
            {
                _stream.Flush();
                WriteHeader(Interlocked.Read(ref _dataBytes), Volatile.Read(ref _channels));
                _stream.Dispose();
            }
            catch (Exception ex)
            {
                if (_error == null) _error = ex.Message;
            }
            finally
            {
                _stream = null;
            }
        }
    }

    /// <summary>Writes (or patches) the canonical 44-byte PCM RIFF header.</summary>
    private void WriteHeader(long dataBytes, int channels)
    {
        if (channels <= 0) channels = 2;
        int blockAlign = channels * BitsPerSample / 8;
        byte[] header = new byte[HeaderBytes];
        WriteAscii(header, 0, "RIFF");
        WriteInt32(header, 4, (int)(36 + dataBytes));
        WriteAscii(header, 8, "WAVE");
        WriteAscii(header, 12, "fmt ");
        WriteInt32(header, 16, 16);
        WriteInt16(header, 20, 1);
        WriteInt16(header, 22, channels);
        WriteInt32(header, 24, _sampleRate);
        WriteInt32(header, 28, _sampleRate * blockAlign);
        WriteInt16(header, 32, blockAlign);
        WriteInt16(header, 34, BitsPerSample);
        WriteAscii(header, 36, "data");
        WriteInt32(header, 40, (int)dataBytes);
        _stream.Seek(0, SeekOrigin.Begin);
        _stream.Write(header, 0, header.Length);
        _stream.Seek(0, SeekOrigin.End);
    }

    private static void WriteAscii(byte[] target, int offset, string value)
    {
        for (int i = 0; i < value.Length; i++) target[offset + i] = (byte)value[i];
    }

    private static void WriteInt16(byte[] target, int offset, int value)
    {
        target[offset] = (byte)value;
        target[offset + 1] = (byte)((value >> 8) & 0xFF);
    }

    private static void WriteInt32(byte[] target, int offset, int value)
    {
        target[offset] = (byte)value;
        target[offset + 1] = (byte)((value >> 8) & 0xFF);
        target[offset + 2] = (byte)((value >> 16) & 0xFF);
        target[offset + 3] = (byte)((value >> 24) & 0xFF);
    }
}
