using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PromptDrawer.Services;

/// <summary>
/// Pure C# offline ISO/IEC 18004 QR Code encoder (Byte mode, ECC Level L, Versions 1..6)
/// with full ISO penalty rules 1-4 and independent self-verification helper.
/// </summary>
public static class QrCodeGenerator
{
    public readonly record struct VersionSpec(int Version, int Size, int TotalDataCw, int Blocks, int DataCwPerBlock, int EcCwPerBlock, int[] AlignCenters);

    private static readonly VersionSpec[] Specs =
    {
        new(1, 21, 19,  1, 19,  7, Array.Empty<int>()),
        new(2, 25, 34,  1, 34, 10, new[] { 6, 18 }),
        new(3, 29, 55,  1, 55, 15, new[] { 6, 22 }),
        new(4, 33, 80,  1, 80, 20, new[] { 6, 26 }),
        new(5, 37, 108, 1, 108, 26, new[] { 6, 30 }),
        new(6, 41, 136, 2, 68, 18, new[] { 6, 34 }),
    };

    public static bool[,] EncodeMatrix(string text)
    {
        var payload = Encoding.UTF8.GetBytes(text);
        VersionSpec? chosen = null;
        foreach (var s in Specs)
        {
            if (payload.Length + 2 <= s.TotalDataCw) { chosen = s; break; }
        }
        if (chosen is null)
            throw new ArgumentException("QR payload exceeds Version 6 capacity (134 UTF-8 bytes).");

        var spec = chosen.Value;
        var dataCodewords = BuildDataCodewords(payload, spec.TotalDataCw);
        var fullCodewords = BuildInterleavedCodewords(dataCodewords, spec);

        int size = spec.Size;
        var modules = new bool[size, size];
        var isFunction = new bool[size, size];

        DrawFunctionPatterns(modules, isFunction, spec);
        PlaceDataBits(modules, isFunction, fullCodewords);

        int bestPenalty = int.MaxValue;
        bool[,]? bestMatrix = null;

        for (int mask = 0; mask < 8; mask++)
        {
            var candidate = (bool[,])modules.Clone();
            ApplyMask(candidate, isFunction, mask);
            DrawFormatBits(candidate, mask);
            int penalty = ComputePenalty(candidate);
            if (penalty < bestPenalty)
            {
                bestPenalty = penalty;
                bestMatrix = candidate;
            }
        }
        return bestMatrix!;
    }

    public static BitmapSource RenderBitmap(string text, int pixelsPerModule = 7, int quietZone = 4)
    {
        var matrix = EncodeMatrix(text);
        int size = matrix.GetLength(0);
        int totalModules = size + quietZone * 2;
        int width = totalModules * pixelsPerModule;
        int stride = width * 4;
        var pixels = new byte[stride * width];
        Array.Fill(pixels, (byte)255);

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                if (!matrix[y, x]) continue;
                int px0 = (x + quietZone) * pixelsPerModule;
                int py0 = (y + quietZone) * pixelsPerModule;
                for (int dy = 0; dy < pixelsPerModule; dy++)
                {
                    int rowOffset = (py0 + dy) * stride;
                    for (int dx = 0; dx < pixelsPerModule; dx++)
                    {
                        int idx = rowOffset + (px0 + dx) * 4;
                        pixels[idx + 0] = 24;
                        pixels[idx + 1] = 20;
                        pixels[idx + 2] = 18;
                        pixels[idx + 3] = 255;
                    }
                }
            }
        }

        var bmp = BitmapSource.Create(width, width, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        bmp.Freeze();
        return bmp;
    }

    /// <summary>
    /// Independent ISO/IEC 18004 decoder & RS syndrome verifier used by --self-test
    /// to mathematically prove every generated matrix decodes back to the exact original UTF-8 text.
    /// </summary>
    public static string DecodeAndVerifyMatrix(bool[,] m)
    {
        int size = m.GetLength(0);
        var spec = Specs.First(s => s.Size == size);

        // 1. Verify both format info strips match and pass BCH(15,5)
        int fmt1 = 0;
        for (int i = 0; i <= 5; i++) fmt1 = (fmt1 << 1) | (m[8, i] ? 1 : 0);
        fmt1 = (fmt1 << 1) | (m[8, 7] ? 1 : 0);
        fmt1 = (fmt1 << 1) | (m[8, 8] ? 1 : 0);
        fmt1 = (fmt1 << 1) | (m[7, 8] ? 1 : 0);
        for (int i = 5; i >= 0; i--) fmt1 = (fmt1 << 1) | (m[i, 8] ? 1 : 0);

        int fmt2 = 0;
        for (int i = 0; i < 7; i++) fmt2 = (fmt2 << 1) | (m[size - 1 - i, 8] ? 1 : 0);
        for (int i = 0; i < 8; i++) fmt2 = (fmt2 << 1) | (m[8, size - 8 + i] ? 1 : 0);

        if (fmt1 != fmt2) throw new InvalidOperationException($"QR format strips mismatch: {fmt1:X} vs {fmt2:X}");
        int unmaskedFmt = fmt1 ^ 0x5412;
        int data5 = (unmaskedFmt >> 10) & 0x1F;
        int rem = data5;
        for (int i = 0; i < 10; i++) rem = (rem << 1) ^ (((rem >> 9) & 1) * 0x537);
        if (unmaskedFmt != ((data5 << 10) | rem))
            throw new InvalidOperationException("QR format BCH(15,5) checksum failed.");
        int ecLevel = (data5 >> 3) & 0b11;
        int mask = data5 & 0b111;
        if (ecLevel != 0b01) throw new InvalidOperationException($"Unexpected EC level {ecLevel}");

        // 2. Verify dark module
        if (!m[size - 8, 8]) throw new InvalidOperationException("Missing dark module.");

        // 3. Reconstruct function map & read masked data bits
        var dummy = new bool[size, size];
        var isFunction = new bool[size, size];
        DrawFunctionPatterns(dummy, isFunction, spec);

        int totalCw = spec.TotalDataCw + spec.Blocks * spec.EcCwPerBlock;
        var bits = new List<bool>(totalCw * 8);
        bool upward = true;
        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (int vert = 0; vert < size; vert++)
            {
                int r = upward ? (size - 1 - vert) : vert;
                for (int j = 0; j < 2; j++)
                {
                    int c = right - j;
                    if (isFunction[r, c]) continue;
                    if (bits.Count < totalCw * 8)
                    {
                        bool bit = m[r, c] ^ ShouldInvert(r, c, mask);
                        bits.Add(bit);
                    }
                }
            }
            upward = !upward;
        }

        var rawCw = new byte[totalCw];
        for (int i = 0; i < totalCw; i++)
        {
            byte v = 0;
            for (int b = 0; b < 8; b++) v = (byte)((v << 1) | (bits[i * 8 + b] ? 1 : 0));
            rawCw[i] = v;
        }

        // 4. De-interleave blocks & verify Reed-Solomon syndromes == 0 for every block
        var dataBytes = new List<byte>(spec.TotalDataCw);
        for (int b = 0; b < spec.Blocks; b++)
        {
            var blockAll = new byte[spec.DataCwPerBlock + spec.EcCwPerBlock];
            for (int i = 0; i < spec.DataCwPerBlock; i++)
            {
                blockAll[i] = rawCw[i * spec.Blocks + b];
                dataBytes.Add(blockAll[i]);
            }
            int ecOffset = spec.TotalDataCw;
            for (int i = 0; i < spec.EcCwPerBlock; i++)
                blockAll[spec.DataCwPerBlock + i] = rawCw[ecOffset + i * spec.Blocks + b];

            // Evaluate polynomial at alpha^0 .. alpha^(ec-1); all syndromes must be 0
            byte alpha = 1;
            for (int s = 0; s < spec.EcCwPerBlock; s++)
            {
                byte eval = 0;
                foreach (byte coeff in blockAll) eval = (byte)(GfMul(eval, alpha) ^ coeff);
                if (eval != 0) throw new InvalidOperationException($"RS syndrome non-zero on block {b}, root {s}");
                alpha = GfMul(alpha, 0x02);
            }
        }

        // 5. Decode byte-mode payload
        var dataBits = new List<bool>(dataBytes.Count * 8);
        foreach (byte db in dataBytes) AppendBits(dataBits, db, 8);
        int pos = 0;
        int mode = ReadBits(dataBits, ref pos, 4);
        if (mode != 0b0100) throw new InvalidOperationException($"Unexpected mode {mode}");
        int byteCount = ReadBits(dataBits, ref pos, 8);
        var outBytes = new byte[byteCount];
        for (int i = 0; i < byteCount; i++) outBytes[i] = (byte)ReadBits(dataBits, ref pos, 8);
        return Encoding.UTF8.GetString(outBytes);
    }

    private static int ReadBits(List<bool> bits, ref int pos, int count)
    {
        int val = 0;
        for (int i = 0; i < count; i++) val = (val << 1) | (bits[pos++] ? 1 : 0);
        return val;
    }

    private static byte[] BuildDataCodewords(byte[] payload, int totalDataCw)
    {
        var bits = new List<bool>(totalDataCw * 8);
        AppendBits(bits, 0b0100, 4);
        AppendBits(bits, payload.Length, 8);
        foreach (byte b in payload) AppendBits(bits, b, 8);

        int capacityBits = totalDataCw * 8;
        int terminator = Math.Min(4, capacityBits - bits.Count);
        AppendBits(bits, 0, terminator);
        while (bits.Count % 8 != 0) bits.Add(false);

        var result = new List<byte>(totalDataCw);
        for (int i = 0; i < bits.Count; i += 8)
        {
            byte val = 0;
            for (int b = 0; b < 8; b++) val = (byte)((val << 1) | (bits[i + b] ? 1 : 0));
            result.Add(val);
        }

        byte[] padBytes = { 0xEC, 0x11 };
        int padIdx = 0;
        while (result.Count < totalDataCw) { result.Add(padBytes[padIdx]); padIdx ^= 1; }
        return result.ToArray();
    }

    private static byte[] BuildInterleavedCodewords(byte[] data, VersionSpec spec)
    {
        var dataBlocks = new List<byte[]>(spec.Blocks);
        var ecBlocks = new List<byte[]>(spec.Blocks);
        var gen = ReedSolomonGenerator(spec.EcCwPerBlock);

        for (int b = 0; b < spec.Blocks; b++)
        {
            var block = new byte[spec.DataCwPerBlock];
            Array.Copy(data, b * spec.DataCwPerBlock, block, 0, spec.DataCwPerBlock);
            dataBlocks.Add(block);
            ecBlocks.Add(ReedSolomonCompute(block, gen));
        }

        var output = new List<byte>(spec.TotalDataCw + spec.Blocks * spec.EcCwPerBlock);
        for (int i = 0; i < spec.DataCwPerBlock; i++)
            for (int b = 0; b < spec.Blocks; b++)
                output.Add(dataBlocks[b][i]);
        for (int i = 0; i < spec.EcCwPerBlock; i++)
            for (int b = 0; b < spec.Blocks; b++)
                output.Add(ecBlocks[b][i]);
        return output.ToArray();
    }

    private static byte[] ReedSolomonGenerator(int degree)
    {
        var poly = new byte[degree];
        poly[degree - 1] = 1;
        byte root = 1;
        for (int i = 0; i < degree; i++)
        {
            for (int j = 0; j < degree; j++)
            {
                poly[j] = GfMul(poly[j], root);
                if (j + 1 < degree) poly[j] ^= poly[j + 1];
            }
            root = GfMul(root, 0x02);
        }
        return poly;
    }

    private static byte[] ReedSolomonCompute(byte[] data, byte[] gen)
    {
        var rem = new byte[gen.Length];
        foreach (byte b in data)
        {
            byte factor = (byte)(b ^ rem[0]);
            Array.Copy(rem, 1, rem, 0, rem.Length - 1);
            rem[^1] = 0;
            for (int i = 0; i < gen.Length; i++) rem[i] ^= GfMul(gen[i], factor);
        }
        return rem;
    }

    private static byte GfMul(byte x, byte y)
    {
        int z = 0;
        for (int i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }
        return (byte)z;
    }

    private static void DrawFunctionPatterns(bool[,] m, bool[,] f, VersionSpec spec)
    {
        int size = spec.Size;
        for (int i = 0; i < size; i++)
        {
            SetFunc(m, f, 6, i, i % 2 == 0);
            SetFunc(m, f, i, 6, i % 2 == 0);
        }
        DrawFinder(m, f, 0, 0, size);
        DrawFinder(m, f, 0, size - 7, size);
        DrawFinder(m, f, size - 7, 0, size);

        foreach (int r in spec.AlignCenters)
        {
            foreach (int c in spec.AlignCenters)
            {
                if ((r == 6 && c == 6) || (r == 6 && c == size - 7) || (r == size - 7 && c == 6)) continue;
                for (int dy = -2; dy <= 2; dy++)
                    for (int dx = -2; dx <= 2; dx++)
                        SetFunc(m, f, r + dy, c + dx, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
            }
        }

        for (int i = 0; i <= 8; i++)
        {
            if (i != 6) { f[8, i] = true; f[i, 8] = true; }
        }
        for (int i = size - 8; i < size; i++)
        {
            f[8, i] = true;
            f[i, 8] = true;
        }
        SetFunc(m, f, size - 8, 8, true);
    }

    private static void DrawFinder(bool[,] m, bool[,] f, int row0, int col0, int size)
    {
        for (int dy = -1; dy <= 7; dy++)
        {
            for (int dx = -1; dx <= 7; dx++)
            {
                int r = row0 + dy, c = col0 + dx;
                if (r < 0 || r >= size || c < 0 || c >= size) continue;
                bool dark = dx >= 0 && dx <= 6 && dy >= 0 && dy <= 6 &&
                            (dx == 0 || dx == 6 || dy == 0 || dy == 6 || (dx >= 2 && dx <= 4 && dy >= 2 && dy <= 4));
                SetFunc(m, f, r, c, dark);
            }
        }
    }

    private static void PlaceDataBits(bool[,] m, bool[,] f, byte[] codewords)
    {
        int size = m.GetLength(0);
        int bitIdx = 0;
        int totalBits = codewords.Length * 8;
        bool upward = true;

        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (int vert = 0; vert < size; vert++)
            {
                int r = upward ? (size - 1 - vert) : vert;
                for (int j = 0; j < 2; j++)
                {
                    int c = right - j;
                    if (f[r, c]) continue;
                    bool bit = false;
                    if (bitIdx < totalBits)
                    {
                        bit = ((codewords[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1) != 0;
                        bitIdx++;
                    }
                    m[r, c] = bit;
                }
            }
            upward = !upward;
        }
    }

    private static bool ShouldInvert(int r, int c, int mask) => mask switch
    {
        0 => (r + c) % 2 == 0,
        1 => r % 2 == 0,
        2 => c % 3 == 0,
        3 => (r + c) % 3 == 0,
        4 => ((r / 2) + (c / 3)) % 2 == 0,
        5 => ((r * c) % 2 + (r * c) % 3) == 0,
        6 => (((r * c) % 2 + (r * c) % 3) % 2) == 0,
        7 => (((r + c) % 2 + (r * c) % 3) % 2) == 0,
        _ => false
    };

    private static void ApplyMask(bool[,] m, bool[,] f, int mask)
    {
        int size = m.GetLength(0);
        for (int r = 0; r < size; r++)
            for (int c = 0; c < size; c++)
                if (!f[r, c] && ShouldInvert(r, c, mask))
                    m[r, c] = !m[r, c];
    }

    private static void DrawFormatBits(bool[,] m, int mask)
    {
        int data = (0b01 << 3) | (mask & 0b111);
        int rem = data;
        for (int i = 0; i < 10; i++) rem = (rem << 1) ^ (((rem >> 9) & 1) * 0x537);
        int bits = ((data << 10) | rem) ^ 0x5412;

        int size = m.GetLength(0);
        for (int i = 0; i <= 5; i++) m[8, i] = ((bits >> (14 - i)) & 1) != 0;
        m[8, 7] = ((bits >> 8) & 1) != 0;
        m[8, 8] = ((bits >> 7) & 1) != 0;
        m[7, 8] = ((bits >> 6) & 1) != 0;
        for (int i = 0; i <= 5; i++) m[5 - i, 8] = ((bits >> (5 - i)) & 1) != 0;

        for (int i = 0; i < 7; i++) m[size - 1 - i, 8] = ((bits >> (14 - i)) & 1) != 0;
        for (int i = 0; i < 8; i++) m[8, size - 8 + i] = ((bits >> (7 - i)) & 1) != 0;
    }

    private static int ComputePenalty(bool[,] m)
    {
        int size = m.GetLength(0);
        int penalty = 0;

        // Rule 1: adjacent runs >= 5
        for (int r = 0; r < size; r++)
        {
            int run = 1;
            for (int c = 1; c < size; c++)
            {
                if (m[r, c] == m[r, c - 1]) run++;
                else { if (run >= 5) penalty += 3 + (run - 5); run = 1; }
            }
            if (run >= 5) penalty += 3 + (run - 5);
        }
        for (int c = 0; c < size; c++)
        {
            int run = 1;
            for (int r = 1; r < size; r++)
            {
                if (m[r, c] == m[r - 1, c]) run++;
                else { if (run >= 5) penalty += 3 + (run - 5); run = 1; }
            }
            if (run >= 5) penalty += 3 + (run - 5);
        }

        // Rule 2: 2x2 blocks
        for (int r = 0; r < size - 1; r++)
            for (int c = 0; c < size - 1; c++)
                if (m[r, c] == m[r, c + 1] && m[r, c] == m[r + 1, c] && m[r, c] == m[r + 1, c + 1])
                    penalty += 3;

        // Rule 3: 1:1:3:1:1 finder-like patterns (0x5D0 = 10111010000, 0x05D = 00001011101)
        for (int r = 0; r < size; r++)
        {
            int bits = 0;
            for (int c = 0; c < size; c++)
            {
                bits = ((bits << 1) | (m[r, c] ? 1 : 0)) & 0x7FF;
                if (c >= 10 && (bits == 0x5D0 || bits == 0x05D)) penalty += 40;
            }
        }
        for (int c = 0; c < size; c++)
        {
            int bits = 0;
            for (int r = 0; r < size; r++)
            {
                bits = ((bits << 1) | (m[r, c] ? 1 : 0)) & 0x7FF;
                if (r >= 10 && (bits == 0x5D0 || bits == 0x05D)) penalty += 40;
            }
        }

        // Rule 4: dark ratio balance
        int dark = 0;
        for (int r = 0; r < size; r++)
            for (int c = 0; c < size; c++)
                if (m[r, c]) dark++;
        int k = Math.Abs(dark * 20 - size * size * 10) / (size * size);
        penalty += k * 10;

        return penalty;
    }

    private static void SetFunc(bool[,] m, bool[,] f, int r, int c, bool val) { m[r, c] = val; f[r, c] = true; }

    private static void AppendBits(List<bool> bits, int val, int len)
    {
        for (int i = len - 1; i >= 0; i--) bits.Add(((val >> i) & 1) != 0);
    }
}
