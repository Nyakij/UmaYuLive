using System;
using System.IO;

/// <summary>
/// Read-only decoder for the game's authored racing line
/// (`race/course/{track}/pos/an_pos_race{track}_00_{distance}_{ground-1:00}_{inout-1}_{variant}`).
///
/// The asset is a `Gallop.CourseLaneAnim` ScriptableObject. The viewer fork has no managed class for
/// that type, so Unity reads the type tree but cannot instantiate the object and `LoadAllAssets()`
/// returns nothing (measured in Plan 1 Phase 2). This decoder therefore reads the serialized file
/// itself: it decrypts the bundle with the same XOR keystream <see cref="UmaAssetBundleStream"/>
/// uses, decodes the UnityFS container, and extracts the four sample arrays.
///
/// Measured object layout (identical on every probed course):
/// <code>
/// float32            sample interval (33.3333)
/// int32              course distance in metres
/// int32              sample count N
/// int32 N, float32 N world X
/// int32 N, float32 N world Y   (true course elevation)
/// int32 N, float32 N world Z
/// int32 N, Vector4 N orientation quaternion (x, y, z, w)
/// </code>
/// The last sample of every array is a denormal padding row (all components ~1e-42) and is dropped.
/// Nothing here writes to the game tree: the file is read once and the bytes are discarded.
/// </summary>
public static class UmaYuRacePosClip
{
    /// <summary>Bytes the bundle encryption leaves in clear at the start of the file.</summary>
    private const int ClearHeaderBytes = 256;

    /// <summary>Below this a decoded array is not a racing line.</summary>
    private const int MinimumSamples = 8;

    /// <summary>Above this the "count" field is a misaligned read, not a sample count.</summary>
    private const int MaximumSamples = 1 << 20;

    /// <summary>Plausible declared course distance for a racing line, in metres.</summary>
    private const int MinimumDistance = 200;
    private const int MaximumDistance = 6000;

    /// <summary>Largest tolerated disagreement between polyline arc length and declared distance.</summary>
    private const float MaximumArcError = 0.10f;

    /// <summary>
    /// One decoded racing line: world position, orientation and declared distance per sample.
    /// Arrays are trimmed to <see cref="Count"/>.
    /// </summary>
    public sealed class Data
    {
        /// <summary>Course distance the clip was authored for, in metres.</summary>
        public int Distance;

        /// <summary>Authored sample interval, informational only.</summary>
        public float Interval;

        /// <summary>Number of usable samples (the denormal padding row is already dropped).</summary>
        public int Count;

        public float[] X;
        public float[] Y;
        public float[] Z;

        /// <summary>Sample orientation, `Quaternion(x, y, z, w)`; `rotation * Vector3.forward` is the heading.</summary>
        public float[] RotationX;
        public float[] RotationY;
        public float[] RotationZ;
        public float[] RotationW;
    }

    private struct Block
    {
        public int Uncompressed;
        public int Compressed;
        public int Flags;
    }

    /// <summary>
    /// Reads and decodes one racing-line bundle from disk. Returns false with a reason instead of
    /// throwing, so a course with no readable clip degrades to the schematic line.
    /// </summary>
    public static bool TryLoadFile(string path, byte[] key, out Data data, out string reason)
    {
        data = null;
        reason = null;
        if (string.IsNullOrEmpty(path))
        {
            reason = "no bundle path";
            return false;
        }
        if (!File.Exists(path))
        {
            reason = "bundle file is missing from the install";
            return false;
        }

        byte[] raw;
        try
        {
            raw = File.ReadAllBytes(path);
        }
        catch (Exception exception)
        {
            reason = "cannot read " + Path.GetFileName(path) + ": " + exception.Message;
            return false;
        }
        return TryDecode(raw, key, out data, out reason);
    }

    /// <summary>Decodes one encrypted racing-line bundle held in memory.</summary>
    public static bool TryDecode(byte[] raw, byte[] key, out Data data, out string reason)
    {
        data = null;
        reason = null;
        if (raw == null || raw.Length < 64)
        {
            reason = "bundle is too short";
            return false;
        }

        byte[] bundle = Decrypt(raw, key);
        if (!TryOpenPayload(bundle, out byte[] payload, out reason)) return false;
        return TryDecodeSamples(payload, out data, out reason);
    }

    /// <summary>XORs everything after the clear header, exactly like the viewer's bundle stream.</summary>
    private static byte[] Decrypt(byte[] raw, byte[] key)
    {
        if (key == null || key.Length == 0) return raw;
        var copy = (byte[])raw.Clone();
        int length = key.Length;
        for (int index = ClearHeaderBytes; index < copy.Length; index++)
        {
            copy[index] ^= key[index % length];
        }
        return copy;
    }

    /// <summary>Decodes the UnityFS container and returns the concatenated serialized payload.</summary>
    private static bool TryOpenPayload(byte[] bundle, out byte[] payload, out string reason)
    {
        payload = null;
        reason = null;
        if (!StartsWith(bundle, "UnityFS"))
        {
            reason = "not a UnityFS bundle";
            return false;
        }

        int cursor = 11;
        cursor = SkipCString(bundle, cursor);
        cursor = SkipCString(bundle, cursor);
        cursor += 8;
        int infoCompressed = (int)ReadUInt32BE(bundle, cursor);
        cursor += 4;
        int infoUncompressed = (int)ReadUInt32BE(bundle, cursor);
        cursor += 4;
        int flags = (int)ReadUInt32BE(bundle, cursor);
        cursor += 4;

        int infoStart = Align16(cursor + 4);
        if (infoCompressed <= 0 || infoUncompressed <= 0
            || infoStart + infoCompressed > bundle.Length)
        {
            reason = "bundle block info runs past the file";
            return false;
        }

        byte[] info;
        try
        {
            info = (flags & 0x3F) == 0
                ? Slice(bundle, infoStart, infoCompressed)
                : Lz4Decompress(bundle, infoStart, infoCompressed, infoUncompressed);
        }
        catch (Exception exception)
        {
            reason = "cannot decode bundle block info: " + exception.Message;
            return false;
        }
        if (info == null || !TryReadBlocks(info, out Block[] blocks, out reason)) return false;

        int dataStart = Align16(infoStart + infoCompressed);
        var output = new ByteBuffer(blocks.Length > 0 ? blocks[0].Uncompressed * 2 : 64 * 1024);
        for (int index = 0; index < blocks.Length; index++)
        {
            Block block = blocks[index];
            if (block.Compressed <= 0 || dataStart + block.Compressed > bundle.Length)
            {
                reason = "bundle data block " + index + " runs past the file";
                return false;
            }
            try
            {
                if ((block.Flags & 0x3F) == 0)
                {
                    output.Write(bundle, dataStart, block.Compressed);
                }
                else
                {
                    byte[] chunk = Lz4Decompress(bundle, dataStart, block.Compressed,
                        block.Uncompressed);
                    output.Write(chunk, 0, chunk.Length);
                }
            }
            catch (Exception exception)
            {
                reason = "cannot decode bundle data block " + index + ": " + exception.Message;
                return false;
            }
            dataStart += block.Compressed;
        }

        payload = output.ToArray();
        return true;
    }

    /// <summary>Reads the big-endian block table (`>IIH` per block) from the blocks-info blob.</summary>
    private static bool TryReadBlocks(byte[] info, out Block[] blocks, out string reason)
    {
        blocks = null;
        reason = null;
        if (info.Length < 20)
        {
            reason = "bundle block info is too short";
            return false;
        }
        int count = ReadInt32BE(info, 16);
        if (count < 0 || count > 4096)
        {
            reason = "implausible bundle block count " + count;
            return false;
        }

        var result = new Block[count];
        int cursor = 20;
        for (int index = 0; index < count; index++)
        {
            if (cursor + 10 > info.Length)
            {
                reason = "bundle block info is truncated";
                return false;
            }
            result[index] = new Block
            {
                Uncompressed = (int)ReadUInt32BE(info, cursor),
                Compressed = (int)ReadUInt32BE(info, cursor + 4),
                Flags = ReadUInt16BE(info, cursor + 8)
            };
            cursor += 10;
        }
        blocks = result;
        return true;
    }

    /// <summary>
    /// Locates the four `count + values` arrays by their invariant shape: they share one count and
    /// are read back to back, with the declared distance directly before the first count. Locating
    /// by shape keeps the decoder valid for asset revisions whose object preamble differs.
    /// </summary>
    private static bool TryDecodeSamples(byte[] payload, out Data data, out string reason)
    {
        data = null;
        reason = null;
        int end = payload.Length;
        int count = 0;
        int arraysAt = -1;

        for (int probe = 0; probe + 20 <= end; probe += 4)
        {
            int candidate = ReadInt32LE(payload, probe);
            if (candidate < MinimumSamples || candidate > MaximumSamples) continue;

            long cursor = probe + 4L + 4L * candidate;
            bool matched = true;
            for (int extra = 0; extra < 3; extra++)
            {
                if (cursor + 4 > end || ReadInt32LE(payload, (int)cursor) != candidate)
                {
                    matched = false;
                    break;
                }
                cursor += 4L + 4L * candidate;
            }
            if (!matched) continue;
            if (cursor > end) continue;

            int distance = probe >= 4 ? ReadInt32LE(payload, probe - 4) : 0;
            if (distance < MinimumDistance || distance > MaximumDistance) continue;

            count = candidate;
            arraysAt = probe;
            break;
        }

        if (arraysAt < 0)
        {
            reason = "no racing-line sample array found in the bundle";
            return false;
        }

        int distanceValue = ReadInt32LE(payload, arraysAt - 4);
        float interval = arraysAt >= 8 ? ReadSingleLE(payload, arraysAt - 8) : 0f;

        // Each block is `[int32 count][count values]`; `at` always points at a count field.
        var x = new float[count];
        var y = new float[count];
        var z = new float[count];
        var rx = new float[count];
        var ry = new float[count];
        var rz = new float[count];
        var rw = new float[count];

        int at = arraysAt;
        for (int index = 0; index < count; index++) x[index] = ReadSingleLE(payload, at + 4 + 4 * index);
        at += 4 + 4 * count;
        for (int index = 0; index < count; index++) y[index] = ReadSingleLE(payload, at + 4 + 4 * index);
        at += 4 + 4 * count;
        for (int index = 0; index < count; index++) z[index] = ReadSingleLE(payload, at + 4 + 4 * index);
        at += 4 + 4 * count;
        int rotationsAt = at + 4;
        for (int index = 0; index < count; index++)
        {
            int row = rotationsAt + 16 * index;
            rx[index] = ReadSingleLE(payload, row);
            ry[index] = ReadSingleLE(payload, row + 4);
            rz[index] = ReadSingleLE(payload, row + 8);
            rw[index] = ReadSingleLE(payload, row + 12);
        }

        int usable = count;

        // The authored arrays end with one denormal padding row that is not a course position.
        if (usable > 1 && IsPadding(x[usable - 1], y[usable - 1], z[usable - 1])) usable--;

        if (usable < MinimumSamples)
        {
            reason = "racing line has only " + usable + " usable samples";
            return false;
        }

        float arc = 0f;
        for (int index = 1; index < usable; index++)
        {
            arc += ArcBetween(x, y, z, index - 1, index);
        }
        float declared = distanceValue;
        if (!(arc > 0f) || Math.Abs(arc - declared) / declared > MaximumArcError)
        {
            reason = "decoded line arc " + arc.ToString("F1") + " m does not match declared "
                + declared.ToString("F0") + " m";
            return false;
        }

        data = new Data
        {
            Distance = distanceValue,
            Interval = interval,
            Count = usable,
            X = Trim(x, usable),
            Y = Trim(y, usable),
            Z = Trim(z, usable),
            RotationX = Trim(rx, usable),
            RotationY = Trim(ry, usable),
            RotationZ = Trim(rz, usable),
            RotationW = Trim(rw, usable)
        };
        return true;
    }

    private static bool IsPadding(float x, float y, float z)
    {
        return Math.Abs(x) < 1e-6f && Math.Abs(y) < 1e-6f && Math.Abs(z) < 1e-6f;
    }

    private static float ArcBetween(float[] x, float[] y, float[] z, int from, int to)
    {
        double dx = x[to] - x[from];
        double dy = y[to] - y[from];
        double dz = z[to] - z[from];
        return (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    private static float[] Trim(float[] source, int count)
    {
        if (source.Length == count) return source;
        var result = new float[count];
        Array.Copy(source, result, count);
        return result;
    }

    /// <summary>Decodes one raw LZ4 block (Unity stores LZ4 and LZ4HC blocks identically).</summary>
    private static byte[] Lz4Decompress(byte[] source, int start, int length, int expected)
    {
        int capacity = expected > 0 ? expected : Math.Max(64, length * 8);
        var output = new byte[capacity];
        int written = 0;
        int index = start;
        int end = start + length;

        while (index < end)
        {
            int token = source[index++];
            int literals = token >> 4;
            if (literals == 15)
            {
                int extra;
                do
                {
                    if (index >= end) throw new InvalidDataException("truncated literal length");
                    extra = source[index++];
                    literals += extra;
                }
                while (extra == 255);
            }
            if (literals > 0)
            {
                if (index + literals > end) throw new InvalidDataException("literal run past block end");
                EnsureCapacity(ref output, written + literals);
                Buffer.BlockCopy(source, index, output, written, literals);
                index += literals;
                written += literals;
            }
            if (index >= end) break;

            if (index + 2 > end) throw new InvalidDataException("truncated match offset");
            int offset = source[index] | (source[index + 1] << 8);
            index += 2;
            if (offset <= 0 || offset > written)
            {
                throw new InvalidDataException("bad match offset " + offset + " at " + written);
            }

            int match = token & 0x0F;
            if (match == 15)
            {
                int extra;
                do
                {
                    if (index >= end) throw new InvalidDataException("truncated match length");
                    extra = source[index++];
                    match += extra;
                }
                while (extra == 255);
            }
            match += 4;

            EnsureCapacity(ref output, written + match);
            int from = written - offset;
            for (int step = 0; step < match; step++)
            {
                output[written++] = output[from + step];
            }
        }

        if (expected > 0 && written != expected)
        {
            throw new InvalidDataException("block produced " + written + " bytes, header said "
                + expected);
        }
        if (written == output.Length) return output;
        var trimmed = new byte[written];
        Buffer.BlockCopy(output, 0, trimmed, 0, written);
        return trimmed;
    }

    private static void EnsureCapacity(ref byte[] buffer, int needed)
    {
        if (needed <= buffer.Length) return;
        int size = buffer.Length;
        while (size < needed) size *= 2;
        var grown = new byte[size];
        Buffer.BlockCopy(buffer, 0, grown, 0, buffer.Length);
        buffer = grown;
    }

    private static bool StartsWith(byte[] data, string text)
    {
        if (data.Length < text.Length) return false;
        for (int index = 0; index < text.Length; index++)
        {
            if (data[index] != text[index]) return false;
        }
        return true;
    }

    private static int SkipCString(byte[] data, int cursor)
    {
        while (cursor < data.Length && data[cursor] != 0) cursor++;
        return cursor + 1;
    }

    private static int Align16(int value)
    {
        return (value + 15) & ~15;
    }

    private static byte[] Slice(byte[] source, int start, int length)
    {
        var result = new byte[length];
        Buffer.BlockCopy(source, start, result, 0, length);
        return result;
    }

    private static uint ReadUInt32BE(byte[] data, int offset)
    {
        return (uint)(data[offset] << 24 | data[offset + 1] << 16 | data[offset + 2] << 8
            | data[offset + 3]);
    }

    private static int ReadInt32BE(byte[] data, int offset)
    {
        return (int)ReadUInt32BE(data, offset);
    }

    private static int ReadUInt16BE(byte[] data, int offset)
    {
        return data[offset] << 8 | data[offset + 1];
    }

    private static uint ReadUInt32LE(byte[] data, int offset)
    {
        return (uint)(data[offset] | data[offset + 1] << 8 | data[offset + 2] << 16
            | data[offset + 3] << 24);
    }

    private static int ReadInt32LE(byte[] data, int offset)
    {
        return (int)ReadUInt32LE(data, offset);
    }

    private static float ReadSingleLE(byte[] data, int offset)
    {
        if (BitConverter.IsLittleEndian) return BitConverter.ToSingle(data, offset);
        return BitConverter.ToSingle(
            new[] { data[offset + 3], data[offset + 2], data[offset + 1], data[offset] }, 0);
    }

    /// <summary>Growable byte sink used to concatenate the decompressed blocks.</summary>
    private sealed class ByteBuffer
    {
        private byte[] _data;
        private int _length;

        public ByteBuffer(int capacity)
        {
            _data = new byte[Math.Max(64, capacity)];
        }

        public void Write(byte[] source, int offset, int count)
        {
            if (_length + count > _data.Length)
            {
                int size = _data.Length;
                while (size < _length + count) size *= 2;
                var grown = new byte[size];
                Buffer.BlockCopy(_data, 0, grown, 0, _length);
                _data = grown;
            }
            Buffer.BlockCopy(source, offset, _data, _length, count);
            _length += count;
        }

        public byte[] ToArray()
        {
            if (_length == _data.Length) return _data;
            var result = new byte[_length];
            Buffer.BlockCopy(_data, 0, result, 0, _length);
            return result;
        }
    }
}
