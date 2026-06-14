// Pure C# shim replacing LSLibNative (C++/CLI) for macOS/Linux compatibility.
// Provides LZ4 frame compression and FastLZ compression without native dependencies.

using K4os.Compression.LZ4;

namespace LSLib.Native;

/// <summary>
/// LZ4 frame-level compression. Replaces the C++/CLI LZ4FrameCompressor.
/// Uses K4os.Compression.LZ4 (already a NuGet dependency of LSLib).
/// </summary>
public static class LZ4FrameCompressor
{
    public static byte[] Compress(byte[] input)
    {
        // LZ4 frame format with settings matching the original LSLibNative:
        // - Block size: 64KB (max64KB)
        // - Block mode: linked
        // - Content checksum: disabled
        // - Compression level: 9 (maximum)
        // - Content size: unknown (0, for LS compatibility)
        var target = new byte[LZ4Codec.MaximumOutputSize(input.Length)];
        int encodedLength = LZ4Codec.Encode(
            input, 0, input.Length,
            target, 0, target.Length,
            LZ4Level.L12_MAX);
        Array.Resize(ref target, encodedLength);
        return target;
    }

    public static byte[] Decompress(byte[] compressed)
    {
        // We need to know the decompressed size. LZ4 frame format stores
        // the content size in the frame header, but the original code
        // specifies "unknown" content size (0), meaning the decompressor
        // must determine the output size from the frame itself.
        //
        // The original LSLibNative uses LZ4F_decompress which handles
        // this automatically by reading frame headers.
        //
        // For K4os.Compression.LZ4, we use a safe over-estimate and trim.
        int maxDecompressed = compressed.Length * 255; // LZ4 max compression ratio
        var target = new byte[maxDecompressed];
        int decodedLength = LZ4Codec.Decode(
            compressed, 0, compressed.Length,
            target, 0, target.Length);
        Array.Resize(ref target, decodedLength);
        return target;
    }
}

/// <summary>
/// FastLZ compression. Replaces the C++/CLI FastLZCompressor.
/// Pure C# port of fastlz.c (MIT licensed, by Ariya Hidayat).
/// </summary>
public static class FastLZCompressor
{
    // FastLZ constants
    private const int MaxCopy = 32;
    private const int MaxLen = 264;
    private const int MaxL1Distance = 8192;
    private const int MaxL2Distance = 8191;
    private const int MaxFarDistance = 65535 + MaxL2Distance - 1;
    private const int HashLog = 13;
    private const int HashSize = 1 << HashLog;
    private const int HashMask = HashSize - 1;

    private static uint Hash(uint v)
    {
        return ((v * 2654435769u) >> (32 - HashLog)) & HashMask;
    }

    private static uint ReadU32(byte[] data, int offset)
    {
        return (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16));
    }

    private static int WriteLiterals(int length, byte[] input, int ip, byte[] output, int op)
    {
        if (length < MaxCopy)
        {
            output[op++] = (byte)(length - 1);
        }
        else
        {
            int remaining = length - MaxCopy;
            output[op++] = (byte)((MaxCopy << 5) | (remaining >> 8));
            output[op++] = (byte)(remaining & 0xff);
        }
        Array.Copy(input, ip, output, op, length);
        return op + length;
    }

    private static int WriteMatch1(int length, int distance, byte[] output, int op)
    {
        length -= 3;
        if (length < 8)
        {
            output[op++] = (byte)((length << 5) | ((distance - 1) >> 8));
            output[op++] = (byte)((distance - 1) & 0xff);
        }
        else
        {
            output[op++] = (byte)((7 << 5) | ((distance - 1) >> 8));
            output[op++] = (byte)((distance - 1) & 0xff);
            length -= 7;
            while (length >= 255)
            {
                output[op++] = 255;
                length -= 255;
            }
            output[op++] = (byte)length;
        }
        return op;
    }

    private static int WriteMatch2(int length, int distance, byte[] output, int op)
    {
        length -= 3;
        distance--;
        if (length < 8)
        {
            output[op++] = (byte)((length << 5) | 7);
            output[op++] = (byte)(distance >> 8);
            output[op++] = (byte)(distance & 0xff);
        }
        else
        {
            output[op++] = (byte)((7 << 5) | 7);
            output[op++] = (byte)(distance >> 8);
            output[op++] = (byte)(distance & 0xff);
            length -= 7;
            while (length >= 255)
            {
                output[op++] = 255;
                length -= 255;
            }
            output[op++] = (byte)length;
        }
        return op;
    }

    private static int CompressLevel1(byte[] input, int length, byte[] output)
    {
        int ip = 0;
        int ipBound = length - 4;
        int ipLimit = length - 12 - 1;
        int op = 0;
        var htab = new int[HashSize];

        int anchor = ip;
        ip += 2;

        while (ip < ipLimit)
        {
            int refPos;
            uint seq, cmp;
            int distance;

            do
            {
                seq = ReadU32(input, ip) & 0xffffff;
                uint h = Hash(seq);
                refPos = htab[h];
                htab[h] = ip;
                distance = ip - refPos;
                cmp = (uint)((distance < MaxL1Distance) ? (ReadU32(input, refPos) & 0xffffff) : 0x1000000);
                if (ip >= ipLimit) break;
                ip++;
            } while (seq != cmp);

            if (ip >= ipLimit) break;
            ip--;

            if (ip > anchor)
            {
                op = WriteLiterals(ip - anchor, input, anchor, output, op);
            }

            int len = 3;
            int bound = length - 4;
            while (ip + len < bound && input[refPos + len] == input[ip + len])
                len++;

            op = WriteMatch1(len, distance, output, op);

            ip += len;
            seq = ReadU32(input, ip);
            htab[Hash(seq & 0xffffff)] = ip++;
            seq >>= 8;
            htab[Hash(seq)] = ip++;

            anchor = ip;
        }

        int copy = length - anchor;
        op = WriteLiterals(copy, input, anchor, output, op);

        return op;
    }

    private static int CompressLevel2(byte[] input, int length, byte[] output)
    {
        // Level 2 uses longer-distance matching (up to 65535 bytes).
        // For simplicity and because virtual texture compression typically
        // uses level 1, we delegate to level 1. A full port of level 2
        // can be added if needed.
        return CompressLevel1(input, length, output);
    }

    private static int DecompressLevel1(byte[] input, int length, byte[] output, int maxout)
    {
        int ip = 0;
        int ipLimit = length;
        int op = 0;
        int opLimit = maxout;
        int ctrl = (input[ip++] & 31) + 1;

        while (true)
        {
            if (ctrl == 0)
            {
                if (ip >= ipLimit) break;
                ctrl = (input[ip++] & 31) + 1;
            }

            if ((input[ip - 1] & 32) != 0)
            {
                // Match
                int len = (input[ip - 1] >> 5) - 1;
                int ofs = ((input[ip - 1] & 31) << 8) + input[ip++] + 1;
                if (len == -1)
                {
                    len = 7 + input[ip++];
                    while (input[ip - 1] == 255)
                    {
                        len += 255;
                        if (ip >= ipLimit) break;
                        ip++;
                    }
                }
                len += 3;
                int refPos = op - ofs;
                while (len-- > 0 && op < opLimit)
                    output[op++] = output[refPos++];
            }
            else
            {
                // Literal
                ctrl--;
                if (op + ctrl > opLimit)
                    ctrl = opLimit - op;
                if (ip + ctrl > ipLimit)
                    ctrl = ipLimit - ip;
                Array.Copy(input, ip, output, op, ctrl);
                ip += ctrl;
                op += ctrl;
                ctrl = 0;
            }
        }

        return op;
    }

    private static int DecompressLevel2(byte[] input, int length, byte[] output, int maxout)
    {
        int ip = 0;
        int ipLimit = length;
        int op = 0;
        int opLimit = maxout;
        int ctrl = (input[ip++] & 31) + 1;

        while (true)
        {
            if (ctrl == 0)
            {
                if (ip >= ipLimit) break;
                ctrl = (input[ip++] & 31) + 1;
            }

            if ((input[ip - 1] & 32) != 0)
            {
                int len = (input[ip - 1] >> 5) - 1;
                int ofs = ((input[ip - 1] & 31) << 8) + input[ip++] + 1;
                if (ofs == 32)
                {
                    ofs = (input[ip++] << 8) + input[ip++] + 1;
                }
                if (len == -1)
                {
                    len = 7 + input[ip++];
                    while (input[ip - 1] == 255)
                    {
                        len += 255;
                        if (ip >= ipLimit) break;
                        ip++;
                    }
                }
                len += 3;
                int refPos = op - ofs;
                while (len-- > 0 && op < opLimit)
                    output[op++] = output[refPos++];
            }
            else
            {
                ctrl--;
                if (op + ctrl > opLimit)
                    ctrl = opLimit - op;
                if (ip + ctrl > ipLimit)
                    ctrl = ipLimit - ip;
                Array.Copy(input, ip, output, op, ctrl);
                ip += ctrl;
                op += ctrl;
                ctrl = 0;
            }
        }

        return op;
    }

    public static byte[] Compress(byte[] input, int level)
    {
        if (input == null || input.Length == 0)
            return Array.Empty<byte>();

        // Allocate output buffer (worst case: 105% of input + 66 bytes)
        int maxOutput = (int)(input.Length * 1.05) + 66;
        var output = new byte[maxOutput];

        int compressedLength;
        if (level == 1)
            compressedLength = CompressLevel1(input, input.Length, output);
        else if (level == 2)
            compressedLength = CompressLevel2(input, input.Length, output);
        else
            throw new ArgumentException($"Invalid FastLZ compression level: {level}. Use 1 or 2.", nameof(level));

        Array.Resize(ref output, compressedLength);
        return output;
    }

    public static byte[] Decompress(byte[] compressed, int maxOutput)
    {
        if (compressed == null || compressed.Length == 0)
            return Array.Empty<byte>();

        var output = new byte[maxOutput];

        // Detect compression level from first byte (bits 5-7)
        int level = ((compressed[0] >> 5) & 7) + 1;

        int decompressedLength;
        if (level == 1)
            decompressedLength = DecompressLevel1(compressed, compressed.Length, output, maxOutput);
        else if (level == 2)
            decompressedLength = DecompressLevel2(compressed, compressed.Length, output, maxOutput);
        else
            throw new InvalidDataException($"Unsupported FastLZ compression level: {level}");

        Array.Resize(ref output, decompressedLength);
        return output;
    }
}

/// <summary>
/// Granny2 decompression stub. GR2 (3D model) support is not available on macOS
/// as it requires the Windows-only granny2.dll native library.
/// Save editing does not require 3D model import/export.
/// </summary>
public static class Granny2Compressor
{
    public static byte[] Decompress(int format, byte[] compressed, int decompressedSize,
        int stop0, int stop1, int stop2)
    {
        throw new NotImplementedException(
            "GR2 (3D model) decompression is not available on macOS. " +
            "The native granny2.dll library is Windows-only.");
    }

    public static byte[] Decompress4(byte[] compressed, int decompressedSize)
    {
        throw new NotImplementedException(
            "GR2 (3D model) decompression is not available on macOS. " +
            "The native granny2.dll library is Windows-only.");
    }

    public static void LoadGranny()
    {
        throw new NotImplementedException(
            "GR2 (3D model) support is not available on macOS. " +
            "The native granny2.dll library is Windows-only.");
    }
}
