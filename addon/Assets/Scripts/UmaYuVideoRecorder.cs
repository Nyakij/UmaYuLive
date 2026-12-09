using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using Gallop.Live;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;

/// <summary>One validated `record_start` payload, as sent by the UmaYu desktop client.</summary>
public sealed class RecordRequest
{
    public string Path;
    public string FfmpegPath;
    public int Width;
    public int Height;
    public int Fps;
    public string Quality;
    public string Format;
    public string Encoder;
    public bool Audio;

    /// <summary>Container extension the encoder writes (without the dot).</summary>
    public string Extension => Format == "mkv" ? "mkv" : "mp4";
}

/// <summary>
/// Non-blocking Live 3D video recorder: captures the composited URP backbuffer (post effects,
/// anti-aliasing and 3D subtitles included, floating desktop windows naturally excluded), encodes
/// it with an external <c>ffmpeg.exe</c> subprocess and muxes the tapped stereo mix at the end.
///
/// <para>Frame capture never blocks the GPU: the backbuffer is blitted into a scaled slot of a
/// four-deep render-texture ring and read back asynchronously. Frame pacing is locked to the audio
/// tap's sample clock, so the picture stays in sync with the song however Unity's own framerate
/// fluctuates. Nothing is allocated, no subprocess runs and no DSP callback fires while idle.</para>
/// </summary>
public sealed class UmaYuVideoRecorder : MonoBehaviour
{
    /// <summary>Render-texture ring depth; readbacks land one to two frames after the request.</summary>
    private const int CaptureSlots = 4;

    /// <summary>Frames allowed in flight before new capture results are dropped.</summary>
    private const int MaxPendingFrames = 8;

    private const int MinCaptureWidth = 320;
    private const int MinCaptureHeight = 180;

    /// <summary>How long the encoder is given to flush after its stdin closes.</summary>
    private const int StageOneExitTimeoutMs = 30000;

    /// <summary>How long the final audio mux may take (a full song copy plus AAC).</summary>
    private const int MuxTimeoutMs = 300000;

    /// <summary>How long a quit waits for the active recording to be finalized.</summary>
    private const int ShutdownTimeoutMs = 120000;

    private const int AudioWriterTimeoutMs = 10000;

    /// <summary>Raw-frame pacing clamp: a stalled clock never bursts more than two seconds at once.</summary>
    private const int MaxRepeatFramesFactor = 2;

    private const int StderrTailLines = 40;

    /// <summary>Encoder capability probe size and frame count; small enough to stay imperceptible.</summary>
    private const int ProbeWidth = 320;
    private const int ProbeHeight = 180;
    private const int ProbeFrames = 4;
    private const int ProbeTimeoutMs = 15000;
    private const int ProbeFrameRate = 30;

    // CRF for the software encoders and constant QP for the hardware ones, indexed by quality.
    private static readonly int[] SoftwareQualityByIndex = { 26, 21, 17, 14 };
    private static readonly int[] HardwareQualityByIndex = { 28, 23, 19, 16 };
    private static readonly int[] AudioBitrateByIndex = { 192000, 192000, 320000, 320000 };

    // Captures are read back in top-down row order on this D3D11 player (measured against the
    // screenshot command's PNG), so the blit only rescales and never mirrors the picture.
    private static readonly Vector2 CaptureScale = new Vector2(1f, 1f);
    private static readonly Vector2 CaptureOffset = new Vector2(0f, 0f);

    private enum State
    {
        Idle,
        Starting,
        Recording,
        Finalizing
    }

    private sealed class Slot
    {
        public RenderTexture Target;
        public bool Busy;
        public Action<AsyncGPUReadbackRequest> Callback;
    }

    private struct FrameItem
    {
        public byte[] Buffer;
        public int Repeat;
    }

    /// <summary>Resolved encoder name plus the arguments that select it.</summary>
    private struct EncoderPlan
    {
        public string Name;
        public string[] Args;
    }

    public static UmaYuVideoRecorder Instance { get; private set; }

    private readonly ConcurrentQueue<Action> _mainThreadQueue = new ConcurrentQueue<Action>();
    private readonly object _queueGate = new object();
    private readonly object _poolGate = new object();
    private readonly Queue<FrameItem> _pendingFrames = new Queue<FrameItem>();
    private readonly Queue<byte[]> _bufferPool = new Queue<byte[]>();
    private readonly Dictionary<string, bool> _encoderCache = new Dictionary<string, bool>();
    private readonly ManualResetEventSlim _finalizeDone = new ManualResetEventSlim(false);

    private int _state = (int)State.Idle;
    private RecordRequest _request;
    private int _captureWidth;
    private int _captureHeight;
    private string _resolvedEncoder;
    private RenderTexture _rawCapture;
    private Slot[] _slots;
    private Coroutine _captureLoop;
    private int _frameBytes;

    private UmaYuChildProcess _encoder;
    private Stream _encoderInput;
    private Thread _encoderWriterThread;
    private bool _writerExit;
    private volatile bool _writerFailed;
    private string _writerError;
    private long _writtenFrames;
    private long _droppedFrames;
    private long _scheduledFrames;
    private int _pendingCount;
    private volatile string _cancelReason;
    private string _lastProbeError;

    private Stopwatch _clock;
    private double _lastElapsed;
    private UmaYuAudioCapture _audioCapture;
    private UmaYuAudioTap _audioTap;

    private string _finalPath;
    private string _tempVideoPath;
    private string _tempAudioPath;

    private void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Destroy(this);
            return;
        }
        Instance = this;
    }

    private void OnDestroy()
    {
        if (Instance == this) Instance = null;
    }

    private void Update()
    {
        DrainMainThreadQueue();

        // Safety net for a live that disappears without an explicit exit path (scene unload,
        // failed song switch): the recording still finalizes instead of leaking the encoder.
        if (IsRecording && Director.instance == null) RequestStop();
    }

    private void OnApplicationQuit()
    {
        if (IsBusy) FinalizeForQuit(ShutdownTimeoutMs);
    }

    /// <summary>Returns the recorder hosted on <paramref name="host"/>, creating it on first use.</summary>
    public static UmaYuVideoRecorder Ensure(GameObject host)
    {
        if (Instance != null) return Instance;
        UmaYuVideoRecorder recorder = host.GetComponent<UmaYuVideoRecorder>();
        if (recorder == null) recorder = host.AddComponent<UmaYuVideoRecorder>();
        return recorder;
    }

    /// <summary>Stops an active recording without waiting, for hooks that tear down the live scene.</summary>
    public static void StopIfRecording()
    {
        if (Instance != null) Instance.RequestStop();
    }

    /// <summary>True while frames are being captured.</summary>
    public bool IsRecording => (State)Volatile.Read(ref _state) == State.Recording;

    /// <summary>True while the recorded file is being muxed and closed.</summary>
    public bool IsFinalizing => (State)Volatile.Read(ref _state) == State.Finalizing;

    /// <summary>True while a session owns capture resources (starting, recording or finalizing).</summary>
    public bool IsBusy => (State)Volatile.Read(ref _state) != State.Idle;

    /// <summary>Seconds of video captured so far (or the last session's length while finalizing).</summary>
    public double ElapsedSeconds
    {
        get
        {
            State state = (State)Volatile.Read(ref _state);
            if (state == State.Recording) return ClockSeconds();
            return state == State.Finalizing ? _lastElapsed : 0.0;
        }
    }

    /// <summary>Frames handed to the encoder, duplicates included.</summary>
    public long WrittenFrames => Interlocked.Read(ref _writtenFrames);

    /// <summary>Frames the pipeline could not keep up with.</summary>
    public long DroppedFrames => Interlocked.Read(ref _droppedFrames);

    /// <summary>Runs the actions the background threads queued for the main thread.</summary>
    public void DrainMainThreadQueue()
    {
        Action action;
        while (_mainThreadQueue.TryDequeue(out action)) action();
    }

    /// <summary>
    /// Validates preconditions the IPC layer cannot check and starts the session. The encoder probe
    /// and the subprocess spawn run on a worker thread, so no UI frame is ever stalled.
    /// </summary>
    public bool TryStart(RecordRequest request, out string code, out string error)
    {
        code = null;
        error = null;

        if (request == null)
        {
            code = "bad_request";
            error = "missing record request";
            return false;
        }
        if (IsBusy)
        {
            code = "already_recording";
            error = "a recording is already running or finalizing";
            return false;
        }

        int width = request.Width;
        int height = request.Height;
        if (width <= 0 || height <= 0)
        {
            width = Screen.width;
            height = Screen.height;
        }
        width -= width & 1;
        height -= height & 1;
        if (width < MinCaptureWidth || height < MinCaptureHeight)
        {
            code = "bad_request";
            error = "the window is too small to record at an even size";
            return false;
        }

        string directory = Path.GetDirectoryName(request.Path) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(request.Path);
        try
        {
            if (directory.Length > 0) Directory.CreateDirectory(directory);
            _tempVideoPath = Path.Combine(directory, stem + ".tmp_video." + request.Extension);
            _tempAudioPath = Path.Combine(directory, stem + ".tmp_audio.wav");
        }
        catch (Exception ex)
        {
            code = "bad_request";
            error = "output folder is not usable: " + ex.Message;
            return false;
        }

        _request = request;
        _captureWidth = width;
        _captureHeight = height;
        _finalPath = request.Path;
        _frameBytes = width * height * 4;
        _resolvedEncoder = null;
        _writerFailed = false;
        _writerError = null;
        _writerExit = false;
        _cancelReason = null;
        _writtenFrames = 0;
        _droppedFrames = 0;
        _scheduledFrames = 0;
        _pendingCount = 0;
        _lastElapsed = 0.0;
        _lastProbeError = null;
        _finalizeDone.Reset();
        lock (_queueGate) _pendingFrames.Clear();

        Volatile.Write(ref _state, (int)State.Starting);
        Thread worker = new Thread(StartWorker) { IsBackground = true, Name = "UmaYuRecordStart" };
        worker.Start();
        return true;
    }

    /// <summary>
    /// Stops the capture pipeline. The file is closed and muxed on a worker thread; the
    /// `recording_saved` / `recording_error` event follows once that finishes.
    /// </summary>
    public void RequestStop()
    {
        State state = (State)Volatile.Read(ref _state);
        if (state == State.Starting)
        {
            _cancelReason = "stopped before capture began";
            return;
        }
        if (state != State.Recording) return;

        _lastElapsed = ClockSeconds();
        Volatile.Write(ref _state, (int)State.Finalizing);

        if (_captureLoop != null)
        {
            StopCoroutine(_captureLoop);
            _captureLoop = null;
        }
        if (_audioCapture != null) _audioCapture.RequestStop();
        if (_audioTap != null)
        {
            Destroy(_audioTap);
            _audioTap = null;
        }

        lock (_queueGate)
        {
            _writerExit = true;
            Monitor.PulseAll(_queueGate);
        }

        Thread worker = new Thread(FinalizeWorker) { IsBackground = true, Name = "UmaYuRecordFinalize" };
        worker.Start();
    }

    /// <summary>
    /// Finalizes the active recording and blocks until it is written, for quit paths that must not
    /// leave a truncated file or an orphan encoder behind.
    /// </summary>
    public bool FinalizeForQuit(int timeoutMs)
    {
        if (!IsBusy) return true;
        RequestStop();
        bool done = _finalizeDone.Wait(timeoutMs);
        DrainMainThreadQueue();
        return done;
    }

    // ---------------------------------------------------------------- capture pipeline

    private void StartWorker()
    {
        try
        {
            string encoder = ResolveEncoder();
            if (_cancelReason != null)
            {
                FinishCanceledStart();
                return;
            }
            if (encoder == null)
            {
                FailStart("encoder_unavailable", string.IsNullOrEmpty(_lastProbeError)
                    ? "no encoder of the requested family could be initialized by FFmpeg"
                    : _lastProbeError);
                return;
            }

            _resolvedEncoder = encoder;
            SpawnEncoder();
            if (_cancelReason != null)
            {
                FinishCanceledStart();
                return;
            }
            QueueMainThread(OnPipelineReady);
        }
        catch (Exception ex)
        {
            FailStart("internal_error", ex.Message);
        }
    }

    private void OnPipelineReady()
    {
        if (_cancelReason != null)
        {
            FinishCanceledStart();
            return;
        }

        try
        {
            BuildCaptureTargets();
        }
        catch (Exception ex)
        {
            ShutdownEncoder();
            ReportFailure("capture_failed", ex.Message);
            return;
        }

        _encoderWriterThread = new Thread(EncoderWriterLoop)
        {
            IsBackground = true,
            Name = "UmaYuRecordWriter"
        };
        _encoderWriterThread.Start();

        if (_request.Audio)
        {
            _audioCapture = new UmaYuAudioCapture();
            _audioCapture.Begin(_tempAudioPath);
            _audioTap = UmaYuAudioTap.Attach(_audioCapture);
        }

        _clock = Stopwatch.StartNew();
        Volatile.Write(ref _state, (int)State.Recording);
        _captureLoop = StartCoroutine(CaptureFrames());

        Send(new JObject
        {
            ["evt"] = "recording_started",
            ["session_id"] = CurrentSessionId(),
            ["path"] = _finalPath,
            ["width"] = _captureWidth,
            ["height"] = _captureHeight,
            ["fps"] = _request.Fps,
            ["encoder"] = _resolvedEncoder
        });
        Log("recording started: " + _finalPath + " (" + _captureWidth + "x" + _captureHeight
            + " @ " + _request.Fps + " fps, " + _resolvedEncoder + ")");
        UmaYuIpcServer.NotifyStateChanged();
    }

    private void BuildCaptureTargets()
    {
        ReleaseCaptureTargets();
        _slots = new Slot[CaptureSlots];
        for (int i = 0; i < _slots.Length; i++)
        {
            Slot slot = new Slot
            {
                Target = new RenderTexture(_captureWidth, _captureHeight, 0, RenderTextureFormat.ARGB32)
                {
                    name = "UmaYuCaptureSlot" + i,
                    antiAliasing = 1,
                    useMipMap = false,
                    wrapMode = TextureWrapMode.Clamp
                }
            };
            slot.Target.Create();
            slot.Callback = request => OnReadbackComplete(slot, request);
            _slots[i] = slot;
        }

        lock (_poolGate)
        {
            _bufferPool.Clear();
            for (int i = 0; i < MaxPendingFrames; i++) _bufferPool.Enqueue(new byte[_frameBytes]);
        }
    }

    private void ReleaseCaptureTargets()
    {
        if (_slots != null)
        {
            for (int i = 0; i < _slots.Length; i++)
            {
                Slot slot = _slots[i];
                if (slot == null || slot.Target == null) continue;
                slot.Target.Release();
                Destroy(slot.Target);
            }
            _slots = null;
        }
        if (_rawCapture != null)
        {
            _rawCapture.Release();
            Destroy(_rawCapture);
            _rawCapture = null;
        }
    }

    private System.Collections.IEnumerator CaptureFrames()
    {
        while ((State)Volatile.Read(ref _state) == State.Recording)
        {
            yield return new WaitForEndOfFrame();
            if ((State)Volatile.Read(ref _state) != State.Recording) break;
            CaptureOneFrame();
        }
    }

    private void CaptureOneFrame()
    {
        if (_slots == null) return;

        long due = (long)Math.Floor(ClockSeconds() * _request.Fps);
        if (due <= Interlocked.Read(ref _scheduledFrames)) return;

        Slot slot = RentSlot();
        if (slot == null)
        {
            Interlocked.Increment(ref _droppedFrames);
            return;
        }

        if (!EnsureRawCapture())
        {
            slot.Busy = false;
            return;
        }

        RenderTexture previous = RenderTexture.active;
        try
        {
            ScreenCapture.CaptureScreenshotIntoRenderTexture(_rawCapture);
            Graphics.Blit(_rawCapture, slot.Target, CaptureScale, CaptureOffset);
        }
        finally
        {
            RenderTexture.active = previous;
        }

        AsyncGPUReadback.Request(slot.Target, 0, TextureFormat.RGBA32, slot.Callback);
    }

    private bool EnsureRawCapture()
    {
        int width = Screen.width;
        int height = Screen.height;
        if (width <= 0 || height <= 0) return false;
        if (_rawCapture != null && _rawCapture.width == width && _rawCapture.height == height)
        {
            return true;
        }

        if (_rawCapture != null)
        {
            _rawCapture.Release();
            Destroy(_rawCapture);
        }
        _rawCapture = new RenderTexture(width, height, 0, RenderTextureFormat.ARGB32)
        {
            name = "UmaYuCaptureBackbuffer",
            antiAliasing = 1,
            useMipMap = false,
            wrapMode = TextureWrapMode.Clamp
        };
        _rawCapture.Create();
        return true;
    }

    private Slot RentSlot()
    {
        Slot[] slots = _slots;
        if (slots == null) return null;
        for (int i = 0; i < slots.Length; i++)
        {
            if (slots[i].Busy) continue;
            slots[i].Busy = true;
            return slots[i];
        }
        return null;
    }

    private void OnReadbackComplete(Slot slot, AsyncGPUReadbackRequest request)
    {
        slot.Busy = false;
        if ((State)Volatile.Read(ref _state) != State.Recording) return;
        if (request.hasError)
        {
            Interlocked.Increment(ref _droppedFrames);
            return;
        }
        if (Volatile.Read(ref _pendingCount) >= MaxPendingFrames)
        {
            Interlocked.Increment(ref _droppedFrames);
            return;
        }

        byte[] buffer = RentBuffer();
        if (buffer == null)
        {
            Interlocked.Increment(ref _droppedFrames);
            return;
        }
        request.GetData<byte>().CopyTo(buffer);

        long due = (long)Math.Floor(ClockSeconds() * _request.Fps);
        long repeat = due - Interlocked.Read(ref _scheduledFrames);
        long maxRepeat = (long)_request.Fps * MaxRepeatFramesFactor;
        if (repeat < 1) repeat = 1;
        else if (repeat > maxRepeat) repeat = maxRepeat;
        Interlocked.Add(ref _scheduledFrames, repeat);

        lock (_queueGate)
        {
            _pendingFrames.Enqueue(new FrameItem { Buffer = buffer, Repeat = (int)repeat });
            Interlocked.Increment(ref _pendingCount);
            Monitor.PulseAll(_queueGate);
        }
    }

    private byte[] RentBuffer()
    {
        lock (_poolGate)
        {
            return _bufferPool.Count > 0 ? _bufferPool.Dequeue() : null;
        }
    }

    private void ReturnBuffer(byte[] buffer)
    {
        if (buffer == null) return;
        lock (_poolGate)
        {
            if (_bufferPool.Count < MaxPendingFrames) _bufferPool.Enqueue(buffer);
        }
    }

    // ---------------------------------------------------------------- encoder subprocess

    private void SpawnEncoder()
    {
        _encoder = UmaYuChildProcess.Start(_request.FfmpegPath, BuildEncoderArguments(),
            StderrTailLines);
        _encoderInput = _encoder.StandardInput;
    }

    /// <summary>Arguments that turn the piped raw RGBA frames into the requested container.</summary>
    private string BuildEncoderArguments()
    {
        EncoderPlan plan = BuildEncoderPlan(_resolvedEncoder ?? _request.Encoder, _request.Quality);
        List<string> args = new List<string>
        {
            "-y", "-hide_banner", "-v", "warning",
            "-f", "rawvideo",
            "-pix_fmt", "rgba",
            "-s", _captureWidth + "x" + _captureHeight,
            "-r", _request.Fps.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-i", "pipe:0"
        };
        args.AddRange(plan.Args);
        args.Add("-pix_fmt");
        args.Add("yuv420p");
        if (_request.Format != "mkv")
        {
            args.Add("-movflags");
            args.Add("+faststart");
        }
        args.Add(_request.Audio ? _tempVideoPath : _finalPath);
        return JoinArguments(args);
    }

    /// <summary>Resolves the encoder to use, probing hardware support once per session.</summary>
    private string ResolveEncoder()
    {
        foreach (EncoderPlan plan in EncoderCandidates(_request.Encoder, _request.Quality))
        {
            if (ProbeEncoder(plan)) return plan.Name;
        }
        return null;
    }

    private bool ProbeEncoder(EncoderPlan plan)
    {
        string key = plan.Name + "|" + _request.Quality;
        lock (_encoderCache)
        {
            bool cached;
            if (_encoderCache.TryGetValue(key, out cached)) return cached;
        }

        bool ok = RunProbe(plan);
        lock (_encoderCache) _encoderCache[key] = ok;
        if (!ok) Log("encoder probe rejected " + plan.Name);
        return ok;
    }

    /// <summary>Encodes a few black frames with the exact arguments the session would use.</summary>
    private bool RunProbe(EncoderPlan plan)
    {
        List<string> args = new List<string>
        {
            "-y", "-hide_banner", "-v", "error",
            "-f", "rawvideo", "-pix_fmt", "rgba",
            "-s", ProbeWidth + "x" + ProbeHeight,
            "-r", ProbeFrameRate.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-i", "pipe:0",
            "-frames:v", ProbeFrames.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
        args.AddRange(plan.Args);
        args.Add("-pix_fmt");
        args.Add("yuv420p");
        args.Add("-f");
        args.Add("null");
        args.Add("-");

        UmaYuChildProcess child = null;
        try
        {
            child = UmaYuChildProcess.Start(_request.FfmpegPath, JoinArguments(args),
                StderrTailLines);
            byte[] frame = new byte[ProbeWidth * ProbeHeight * 4];
            Stream input = child.StandardInput;
            for (int i = 0; i < ProbeFrames; i++) input.Write(frame, 0, frame.Length);
            child.CloseInput();

            if (!child.WaitForExit(ProbeTimeoutMs))
            {
                _lastProbeError = plan.Name + ": the encoder probe timed out (" + child.StderrTail + ")";
                child.Kill();
                return false;
            }
            if (child.ExitCode != 0)
            {
                string detail = child.StderrTail;
                _lastProbeError = plan.Name + " rejected by FFmpeg"
                    + (detail.Length > 0 ? ": " + detail : " (exit " + child.ExitCode + ")");
                Log("encoder probe error for " + plan.Name + ": " + detail);
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            _lastProbeError = plan.Name + ": " + ex.GetType().Name + " — " + ex.Message;
            Log("encoder probe failed for " + plan.Name + ": " + ex.Message);
            return false;
        }
        finally
        {
            if (child != null) child.Dispose();
        }
    }

    private static int QualityIndex(string quality)
    {
        if (quality == "compact") return 0;
        if (quality == "high") return 2;
        if (quality == "ultra") return 3;
        return 1;
    }

    /// <summary>The encoders to try for one `encoder` selection, most preferred first.</summary>
    private static List<EncoderPlan> EncoderCandidates(string encoder, string quality)
    {
        int index = QualityIndex(quality);
        string crf = SoftwareQualityByIndex[index].ToString(System.Globalization.CultureInfo.InvariantCulture);
        string qp = HardwareQualityByIndex[index].ToString(System.Globalization.CultureInfo.InvariantCulture);

        List<EncoderPlan> plans = new List<EncoderPlan>();
        if (encoder == "cpu_h264")
        {
            plans.Add(Libx264(crf));
            return plans;
        }
        if (encoder == "hevc")
        {
            plans.Add(new EncoderPlan
            {
                Name = "hevc_nvenc",
                Args = new[] { "-c:v", "hevc_nvenc", "-preset", "p4", "-tune", "hq", "-rc", "constqp", "-qp", qp }
            });
            plans.Add(new EncoderPlan
            {
                Name = "hevc_amf",
                Args = new[]
                {
                    "-c:v", "hevc_amf", "-quality", "balanced", "-rc", "cqp",
                    "-qp_i", qp, "-qp_p", qp
                }
            });
            plans.Add(new EncoderPlan
            {
                Name = "hevc_qsv",
                Args = new[] { "-c:v", "hevc_qsv", "-global_quality", qp }
            });
            plans.Add(new EncoderPlan
            {
                Name = "libx265",
                Args = new[]
                {
                    "-c:v", "libx265", "-preset", "veryfast", "-crf", crf,
                    "-x265-params", "log-level=error"
                }
            });
            return plans;
        }

        plans.Add(new EncoderPlan
        {
            Name = "h264_nvenc",
            Args = new[] { "-c:v", "h264_nvenc", "-preset", "p4", "-tune", "hq", "-rc", "constqp", "-qp", qp }
        });
        plans.Add(new EncoderPlan
        {
            Name = "h264_amf",
            Args = new[]
            {
                "-c:v", "h264_amf", "-quality", "balanced", "-rc", "cqp",
                "-qp_i", qp, "-qp_p", qp, "-qp_b", qp
            }
        });
        plans.Add(new EncoderPlan
        {
            Name = "h264_qsv",
            Args = new[] { "-c:v", "h264_qsv", "-global_quality", qp }
        });
        plans.Add(Libx264(crf));
        return plans;
    }

    private static EncoderPlan Libx264(string crf)
    {
        return new EncoderPlan
        {
            Name = "libx264",
            Args = new[] { "-c:v", "libx264", "-preset", "veryfast", "-crf", crf }
        };
    }

    private static EncoderPlan BuildEncoderPlan(string encoder, string quality)
    {
        List<EncoderPlan> plans = EncoderCandidates(encoder, quality);
        foreach (EncoderPlan plan in plans)
        {
            if (plan.Name == encoder) return plan;
        }
        return plans[0];
    }

    // ---------------------------------------------------------------- writer thread

    private void EncoderWriterLoop()
    {
        try
        {
            while (true)
            {
                FrameItem item;
                lock (_queueGate)
                {
                    while (_pendingFrames.Count == 0 && !_writerExit) Monitor.Wait(_queueGate, 100);
                    if (_pendingFrames.Count == 0 && _writerExit) break;
                    item = _pendingFrames.Dequeue();
                }

                Stream input = _encoderInput;
                if (input == null) break;
                for (int i = 0; i < item.Repeat; i++) input.Write(item.Buffer, 0, item.Buffer.Length);
                Interlocked.Add(ref _writtenFrames, item.Repeat);
                ReturnBuffer(item.Buffer);
                Interlocked.Decrement(ref _pendingCount);
            }
        }
        catch (Exception ex)
        {
            _writerFailed = true;
            _writerError = ex.Message;
            lock (_queueGate) _pendingFrames.Clear();
        }
    }

    // ---------------------------------------------------------------- finalize

    private void FinalizeWorker()
    {
        string errorCode = null;
        string errorMessage = null;
        long sizeBytes = 0;

        try
        {
            if (_audioCapture != null)
            {
                _audioCapture.EndAndWait(AudioWriterTimeoutMs);
                if (_audioCapture.DroppedFrames > 0)
                {
                    Log("audio tap dropped " + _audioCapture.DroppedFrames + " frames");
                }
                if (!string.IsNullOrEmpty(_audioCapture.Error))
                {
                    Log("audio tap failed: " + _audioCapture.Error);
                }
            }

            if (_encoderWriterThread != null)
            {
                _encoderWriterThread.Join(StageOneExitTimeoutMs);
                _encoderWriterThread = null;
            }

            UmaYuChildProcess encoder = _encoder;
            _encoderInput = null;
            if (encoder != null)
            {
                encoder.CloseInput();
                if (!encoder.WaitForExit(StageOneExitTimeoutMs))
                {
                    encoder.Kill();
                    errorCode = "ffmpeg_timeout";
                    errorMessage = "FFmpeg did not finish writing the video in time";
                }
            }

            if (_writerFailed)
            {
                errorCode = "ffmpeg_exit";
                errorMessage = _writerError ?? "the encoder stopped accepting frames";
            }
            else if (encoder != null && errorCode == null && encoder.ExitCode != 0)
            {
                errorCode = "ffmpeg_exit";
                string detail = encoder.StderrTail;
                errorMessage = detail.Length > 0 ? detail : "FFmpeg exited with code " + encoder.ExitCode;
            }

            string audioPath = _audioCapture != null && _audioCapture.HasData
                ? _audioCapture.Path
                : null;
            string videoOnly = _request.Audio ? _tempVideoPath : _finalPath;

            if (_request.Audio)
            {
                if (audioPath != null)
                {
                    string muxError;
                    if (!TryMux(videoOnly, audioPath, _finalPath, out muxError))
                    {
                        MoveFile(videoOnly, _finalPath);
                        if (errorCode == null)
                        {
                            errorCode = "audio_mux_failed";
                            errorMessage = muxError;
                        }
                    }
                }
                else
                {
                    MoveFile(videoOnly, _finalPath);
                    Log("no audio frames were captured; the video was saved without an audio track");
                }
            }

            FileInfo saved = new FileInfo(_finalPath);
            sizeBytes = saved.Exists ? saved.Length : 0;
            if (sizeBytes == 0 && errorCode == null)
            {
                errorCode = "empty_output";
                errorMessage = "the recorded file is empty";
            }

            DeleteFile(_tempVideoPath);
            DeleteFile(_tempAudioPath);
            if (encoder != null) encoder.Dispose();
            _encoder = null;
        }
        catch (Exception ex)
        {
            if (errorCode == null)
            {
                errorCode = "finalize_failed";
                errorMessage = ex.Message;
            }
        }

        double duration = _lastElapsed;
        if (duration <= 0 && _request != null && _request.Fps > 0)
        {
            duration = Interlocked.Read(ref _writtenFrames) / (double)_request.Fps;
        }

        bool succeeded = errorCode == null && sizeBytes > 0;
        string path = _finalPath;
        long size = sizeBytes;
        long frames = Interlocked.Read(ref _writtenFrames);
        long dropped = Interlocked.Read(ref _droppedFrames);

        _finalizeDone.Set();
        QueueMainThread(() => OnFinalized(succeeded, path, duration, size, frames, dropped,
            errorCode, errorMessage));
    }

    private void OnFinalized(bool succeeded, string path, double duration, long sizeBytes,
        long frames, long dropped, string errorCode, string errorMessage)
    {
        string encoder = _resolvedEncoder;
        int width = _captureWidth;
        int height = _captureHeight;
        int fps = _request != null ? _request.Fps : 0;
        int droppedFrames = dropped > int.MaxValue ? int.MaxValue : (int)dropped;

        ReleaseCaptureTargets();
        _audioCapture = null;
        _audioTap = null;
        _clock = null;
        _request = null;
        _resolvedEncoder = null;
        Volatile.Write(ref _state, (int)State.Idle);

        if (succeeded)
        {
            Send(new JObject
            {
                ["evt"] = "recording_saved",
                ["session_id"] = CurrentSessionId(),
                ["path"] = path,
                ["duration_secs"] = Math.Round(duration, 3),
                ["size_bytes"] = sizeBytes,
                ["width"] = width,
                ["height"] = height,
                ["fps"] = fps,
                ["encoder"] = encoder,
                ["frames"] = frames,
                ["dropped_frames"] = droppedFrames
            });
            Log("recording saved: " + path + " (" + sizeBytes + " bytes, " + frames + " frames, "
                + droppedFrames + " dropped)");
        }
        else
        {
            Send(new JObject
            {
                ["evt"] = "recording_error",
                ["session_id"] = CurrentSessionId(),
                ["code"] = errorCode ?? "unknown",
                ["msg"] = errorMessage ?? "the recording could not be finalized"
            });
            Log("recording failed: " + errorCode + " " + errorMessage);
        }

        UmaYuIpcServer.NotifyStateChanged();
    }

    private bool TryMux(string videoPath, string audioPath, string outputPath, out string error)
    {
        error = null;
        int index = QualityIndex(_request.Quality);
        List<string> args = new List<string>
        {
            "-y", "-hide_banner", "-v", "error",
            "-i", videoPath,
            "-i", audioPath,
            "-map", "0:v:0",
            "-map", "1:a:0",
            "-c:v", "copy",
            "-c:a", "aac",
            "-b:a", AudioBitrateByIndex[index].ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-shortest"
        };
        if (_request.Format != "mkv")
        {
            args.Add("-movflags");
            args.Add("+faststart");
        }
        args.Add(outputPath);

        UmaYuChildProcess child = null;
        try
        {
            child = UmaYuChildProcess.Start(_request.FfmpegPath, JoinArguments(args),
                StderrTailLines);
            if (!child.WaitForExit(MuxTimeoutMs))
            {
                child.Kill();
                error = "the audio mux timed out";
                return false;
            }
            if (child.ExitCode != 0)
            {
                string detail = child.StderrTail;
                error = detail.Length > 0 ? detail : "the audio mux failed";
                return false;
            }
            return File.Exists(outputPath);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            if (child != null) child.Dispose();
        }
    }

    private void FailStart(string code, string message)
    {
        Log("record_start failed: " + code + " " + message);
        QueueMainThread(() => ReportFailure(code, message));
    }

    private void FinishCanceledStart()
    {
        ShutdownEncoder();
        DeleteFile(_tempVideoPath);
        DeleteFile(_tempAudioPath);
        _finalizeDone.Set();
        QueueMainThread(() =>
        {
            ReleaseCaptureTargets();
            _request = null;
            _resolvedEncoder = null;
            _cancelReason = null;
            Volatile.Write(ref _state, (int)State.Idle);
            UmaYuIpcServer.NotifyStateChanged();
        });
    }

    private void ReportFailure(string code, string message)
    {
        ShutdownEncoder();
        DeleteFile(_tempVideoPath);
        DeleteFile(_tempAudioPath);
        ReleaseCaptureTargets();
        _request = null;
        _resolvedEncoder = null;
        Volatile.Write(ref _state, (int)State.Idle);

        Send(new JObject
        {
            ["evt"] = "recording_error",
            ["session_id"] = CurrentSessionId(),
            ["code"] = code,
            ["msg"] = message
        });
        UmaYuIpcServer.NotifyStateChanged();
        _finalizeDone.Set();
    }

    private void ShutdownEncoder()
    {
        _encoderInput = null;
        UmaYuChildProcess encoder = _encoder;
        _encoder = null;
        if (encoder == null) return;
        try
        {
            encoder.Kill();
        }
        catch (Exception ex)
        {
            Log("killing encoder failed: " + ex.Message);
        }
        encoder.Dispose();
    }

    // ---------------------------------------------------------------- helpers

    private double ClockSeconds()
    {
        if (_request != null && _request.Audio && _audioCapture != null)
        {
            double audio = _audioCapture.CapturedSeconds;
            if (audio > 0.0) return audio;
        }
        return _clock != null ? _clock.Elapsed.TotalSeconds : 0.0;
    }

    private void QueueMainThread(Action action)
    {
        if (action != null) _mainThreadQueue.Enqueue(action);
    }

    private static string CurrentSessionId()
    {
        UmaYuIpcServer server = UmaYuIpcServer.Instance;
        return server != null ? server.SessionId : string.Empty;
    }

    private static void Send(JObject message)
    {
        UmaYuIpcServer server = UmaYuIpcServer.Instance;
        if (server != null) server.SendEventToClient(message);
    }

    private static void MoveFile(string source, string destination)
    {
        if (string.IsNullOrEmpty(source)) return;
        if (string.Equals(source, destination, StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            if (File.Exists(destination)) File.Delete(destination);
            if (File.Exists(source)) File.Move(source, destination);
        }
        catch (Exception ex)
        {
            Log("moving " + source + " failed: " + ex.Message);
        }
    }

    private static void DeleteFile(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            Log("deleting " + path + " failed: " + ex.Message);
        }
    }

    /// <summary>Joins process arguments, quoting only the ones the shell-less launcher needs.</summary>
    private static string JoinArguments(List<string> args)
    {
        StringBuilder builder = new StringBuilder();
        for (int i = 0; i < args.Count; i++)
        {
            if (i > 0) builder.Append(' ');
            builder.Append(QuoteArgument(args[i]));
        }
        return builder.ToString();
    }

    /// <summary>Quotes one argument following the MSVCRT parsing rules <c>CreateProcess</c> uses.</summary>
    private static string QuoteArgument(string value)
    {
        if (string.IsNullOrEmpty(value)) return "\"\"";
        bool needsQuotes = false;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == ' ' || c == '\t' || c == '"')
            {
                needsQuotes = true;
                break;
            }
        }
        if (!needsQuotes) return value;

        StringBuilder builder = new StringBuilder(value.Length + 8);
        builder.Append('"');
        int backslashes = 0;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '\\')
            {
                backslashes++;
                continue;
            }
            if (c == '"')
            {
                builder.Append('\\', backslashes * 2 + 1);
                builder.Append('"');
                backslashes = 0;
                continue;
            }
            if (backslashes > 0) builder.Append('\\', backslashes);
            backslashes = 0;
            builder.Append(c);
        }
        if (backslashes > 0) builder.Append('\\', backslashes * 2);
        builder.Append('"');
        return builder.ToString();
    }

    private static void Log(string message)
    {
        Debug.Log("[UmaYuVideoRecorder] " + message);
        UmaYuIpcServer server = UmaYuIpcServer.Instance;
        if (server != null) server.Log("[video] " + message);
    }
}
