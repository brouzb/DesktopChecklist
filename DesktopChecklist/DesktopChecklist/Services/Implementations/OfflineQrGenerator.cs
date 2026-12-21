using System;
using System.Collections.Generic;
using System.Text;
using System.Windows;
using System.Windows.Media;

namespace DesktopChecklist.Services.Implementations
{
    public static class OfflineQrGenerator
    {
        // Realistic upper limit for fast, reliable smartphone scanning on a desktop sticky note:
        // Fits within QR Version 15-L (77x77 modules): ~500 ASCII chars or ~250-280 Persian chars.
        public const int MaxUtf8Bytes = 500;

        private readonly struct VersionSpec
        {
            public readonly int Version;
            public readonly int G1Blocks;
            public readonly int G1Data;
            public readonly int G2Blocks;
            public readonly int G2Data;
            public readonly int EccPerBlock;
            public readonly int[] AlignCoords;

            public int TotalDataBytes => G1Blocks * G1Data + G2Blocks * G2Data;

            public VersionSpec(int v, int g1b, int g1d, int g2b, int g2d, int ecc, int[] align)
            {
                Version = v;
                G1Blocks = g1b;
                G1Data = g1d;
                G2Blocks = g2b;
                G2Data = g2d;
                EccPerBlock = ecc;
                AlignCoords = align;
            }
        }

        // ISO/IEC 18004 ECC Level L specifications for Versions 1..15
        private static readonly VersionSpec[] Specs =
        {
            new VersionSpec(1,  1, 19,  0, 0,   7,  Array.Empty<int>()),
            new VersionSpec(2,  1, 34,  0, 0,   10, new[] { 6, 18 }),
            new VersionSpec(3,  1, 55,  0, 0,   15, new[] { 6, 22 }),
            new VersionSpec(4,  1, 80,  0, 0,   20, new[] { 6, 26 }),
            new VersionSpec(5,  1, 108, 0, 0,   26, new[] { 6, 30 }),
            new VersionSpec(6,  2, 68,  0, 0,   18, new[] { 6, 34 }),
            new VersionSpec(7,  2, 78,  0, 0,   20, new[] { 6, 22, 38 }),
            new VersionSpec(8,  2, 97,  0, 0,   24, new[] { 6, 24, 42 }),
            new VersionSpec(9,  2, 116, 0, 0,   30, new[] { 6, 26, 46 }),
            new VersionSpec(10, 2, 68,  2, 69,  18, new[] { 6, 28, 50 }),
            new VersionSpec(11, 4, 81,  0, 0,   20, new[] { 6, 30, 54 }),
            new VersionSpec(12, 2, 92,  2, 93,  24, new[] { 6, 32, 58 }),
            new VersionSpec(13, 4, 107, 0, 0,   26, new[] { 6, 34, 62 }),
            new VersionSpec(14, 3, 115, 1, 116, 30, new[] { 6, 26, 46, 66 }),
            new VersionSpec(15, 5, 87,  1, 88,  22, new[] { 6, 26, 48, 70 })
        };

        public static ImageSource GenerateBitmap(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;

            byte[] payload = Encoding.UTF8.GetBytes(text);
            if (payload.Length > MaxUtf8Bytes) return null;

            bool hasNonAscii = false;
            for (int i = 0; i < payload.Length; i++)
            {
                if (payload[i] >= 0x80)
                {
                    hasNonAscii = true;
                    break;
                }
            }

            VersionSpec? selected = null;
            for (int i = 0; i < Specs.Length; i++)
            {
                var s = Specs[i];
                int countBits = s.Version <= 9 ? 8 : 16;
                int requiredBits = (hasNonAscii ? 12 : 0) + 4 + countBits + payload.Length * 8;
                if (requiredBits <= s.TotalDataBytes * 8)
                {
                    selected = s;
                    break;
                }
            }

            if (selected == null) return null;

            bool[,] matrix = EncodeMatrix(payload, hasNonAscii, selected.Value);
            return RenderToVectorImage(matrix);
        }

        private static bool[,] EncodeMatrix(byte[] payload, bool hasNonAscii, VersionSpec spec)
        {
            int capacityBits = spec.TotalDataBytes * 8;
            var bits = new List<bool>(capacityBits);

            void AppendBits(int val, int len)
            {
                for (int i = len - 1; i >= 0; i--)
                    bits.Add(((val >> i) & 1) != 0);
            }

            // ECI 26 explicitly signals UTF-8 for Persian / Unicode text on all scanners
            if (hasNonAscii)
            {
                AppendBits(0b0111, 4); // ECI Mode
                AppendBits(26, 8);     // UTF-8 Assignment Number
            }

            AppendBits(0b0100, 4); // Byte Mode
            AppendBits(payload.Length, spec.Version <= 9 ? 8 : 16);
            foreach (byte b in payload)
                AppendBits(b, 8);

            // Terminator + byte alignment + pad codewords (0xEC, 0x11)
            AppendBits(0, Math.Min(4, capacityBits - bits.Count));
            while (bits.Count % 8 != 0) bits.Add(false);

            bool padToggle = false;
            while (bits.Count < capacityBits)
            {
                AppendBits(padToggle ? 0x11 : 0xEC, 8);
                padToggle = !padToggle;
            }

            byte[] dataCodewords = new byte[spec.TotalDataBytes];
            for (int i = 0; i < bits.Count; i++)
            {
                if (bits[i])
                    dataCodewords[i >> 3] |= (byte)(1 << (7 - (i & 7)));
            }

            byte[] allCodewords = AddEccAndInterleave(dataCodewords, spec);

            int size = 17 + 4 * spec.Version;
            bool[,] modules = new bool[size, size];
            bool[,] isFunc = new bool[size, size];

            DrawFunctionPatterns(modules, isFunc, size, spec);
            DrawCodewords(modules, isFunc, size, allCodewords);

            int bestMask = 0;
            long bestPenalty = long.MaxValue;
            for (int mask = 0; mask < 8; mask++)
            {
                ApplyMask(modules, isFunc, size, mask);
                DrawFormatBits(modules, isFunc, size, mask);
                long penalty = ComputePenalty(modules, size);
                if (penalty < bestPenalty)
                {
                    bestPenalty = penalty;
                    bestMask = mask;
                }
                ApplyMask(modules, isFunc, size, mask); // Undo mask
            }

            ApplyMask(modules, isFunc, size, bestMask);
            DrawFormatBits(modules, isFunc, size, bestMask);
            return modules;
        }

        private static byte[] AddEccAndInterleave(byte[] data, VersionSpec spec)
        {
            int totalBlocks = spec.G1Blocks + spec.G2Blocks;
            byte[][] dataBlocks = new byte[totalBlocks][];
            byte[][] eccBlocks = new byte[totalBlocks][];
            byte[] divisor = RsComputeDivisor(spec.EccPerBlock);

            int offset = 0;
            int idx = 0;
            for (int i = 0; i < spec.G1Blocks; i++)
            {
                var block = new byte[spec.G1Data];
                Array.Copy(data, offset, block, 0, spec.G1Data);
                offset += spec.G1Data;
                dataBlocks[idx] = block;
                eccBlocks[idx] = RsComputeRemainder(block, divisor);
                idx++;
            }
            for (int i = 0; i < spec.G2Blocks; i++)
            {
                var block = new byte[spec.G2Data];
                Array.Copy(data, offset, block, 0, spec.G2Data);
                offset += spec.G2Data;
                dataBlocks[idx] = block;
                eccBlocks[idx] = RsComputeRemainder(block, divisor);
                idx++;
            }

            int maxDataLen = Math.Max(spec.G1Data, spec.G2Data);
            var result = new List<byte>(spec.TotalDataBytes + totalBlocks * spec.EccPerBlock);

            for (int i = 0; i < maxDataLen; i++)
            {
                for (int b = 0; b < totalBlocks; b++)
                {
                    if (i < dataBlocks[b].Length)
                        result.Add(dataBlocks[b][i]);
                }
            }
            for (int i = 0; i < spec.EccPerBlock; i++)
            {
                for (int b = 0; b < totalBlocks; b++)
                    result.Add(eccBlocks[b][i]);
            }

            return result.ToArray();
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

        private static byte[] RsComputeDivisor(int degree)
        {
            byte[] result = new byte[degree];
            result[degree - 1] = 1;
            byte root = 1;
            for (int i = 0; i < degree; i++)
            {
                for (int j = 0; j < degree; j++)
                {
                    result[j] = GfMul(result[j], root);
                    if (j + 1 < degree)
                        result[j] ^= result[j + 1];
                }
                root = GfMul(root, 0x02);
            }
            return result;
        }

        private static byte[] RsComputeRemainder(byte[] data, byte[] divisor)
        {
            byte[] result = new byte[divisor.Length];
            foreach (byte b in data)
            {
                byte factor = (byte)(b ^ result[0]);
                Array.Copy(result, 1, result, 0, result.Length - 1);
                result[result.Length - 1] = 0;
                for (int i = 0; i < divisor.Length; i++)
                    result[i] ^= GfMul(divisor[i], factor);
            }
            return result;
        }

        private static void SetFunc(bool[,] modules, bool[,] isFunc, int row, int col, bool dark)
        {
            modules[row, col] = dark;
            isFunc[row, col] = true;
        }

        private static void DrawFunctionPatterns(bool[,] modules, bool[,] isFunc, int size, VersionSpec spec)
        {
            // Timing patterns
            for (int i = 0; i < size; i++)
            {
                SetFunc(modules, isFunc, 6, i, i % 2 == 0);
                SetFunc(modules, isFunc, i, 6, i % 2 == 0);
            }

            // Three finder patterns + white separators
            DrawFinder(modules, isFunc, size, 3, 3);
            DrawFinder(modules, isFunc, size, 3, size - 4);
            DrawFinder(modules, isFunc, size, size - 4, 3);

            // Alignment patterns
            int[] coords = spec.AlignCoords;
            for (int i = 0; i < coords.Length; i++)
            {
                for (int j = 0; j < coords.Length; j++)
                {
                    if ((i == 0 && j == 0) ||
                        (i == 0 && j == coords.Length - 1) ||
                        (i == coords.Length - 1 && j == 0))
                        continue;

                    int cy = coords[i];
                    int cx = coords[j];
                    for (int dy = -2; dy <= 2; dy++)
                        for (int dx = -2; dx <= 2; dx++)
                            SetFunc(modules, isFunc, cy + dy, cx + dx, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
                }
            }

            // Reserve format and version info modules
            DrawFormatBits(modules, isFunc, size, 0);
            DrawVersionBits(modules, isFunc, size, spec.Version);
        }

        private static void DrawFinder(bool[,] modules, bool[,] isFunc, int size, int cy, int cx)
        {
            for (int dy = -4; dy <= 4; dy++)
            {
                for (int dx = -4; dx <= 4; dx++)
                {
                    int r = cy + dy;
                    int c = cx + dx;
                    if (r >= 0 && r < size && c >= 0 && c < size)
                    {
                        int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                        SetFunc(modules, isFunc, r, c, dist != 2 && dist != 4);
                    }
                }
            }
        }

        private static void DrawFormatBits(bool[,] modules, bool[,] isFunc, int size, int mask)
        {
            // ECC Level L = 01
            int data = (1 << 3) | mask;
            int rem = data << 10;
            for (int i = 14; i >= 10; i--)
                if (((rem >> i) & 1) != 0)
                    rem ^= 0x537 << (i - 10);
            int bits = ((data << 10) | rem) ^ 0x5412;

            for (int i = 0; i <= 5; i++) SetFunc(modules, isFunc, i, 8, ((bits >> i) & 1) != 0);
            SetFunc(modules, isFunc, 7, 8, ((bits >> 6) & 1) != 0);
            SetFunc(modules, isFunc, 8, 8, ((bits >> 7) & 1) != 0);
            SetFunc(modules, isFunc, 8, 7, ((bits >> 8) & 1) != 0);
            for (int i = 9; i < 15; i++) SetFunc(modules, isFunc, 8, 14 - i, ((bits >> i) & 1) != 0);

            for (int i = 0; i < 8; i++) SetFunc(modules, isFunc, 8, size - 1 - i, ((bits >> i) & 1) != 0);
            for (int i = 8; i < 15; i++) SetFunc(modules, isFunc, size - 15 + i, 8, ((bits >> i) & 1) != 0);
            SetFunc(modules, isFunc, size - 8, 8, true);
        }

        private static void DrawVersionBits(bool[,] modules, bool[,] isFunc, int size, int version)
        {
            if (version < 7) return;
            int rem = version << 12;
            for (int i = 17; i >= 12; i--)
                if (((rem >> i) & 1) != 0)
                    rem ^= 0x1F25 << (i - 12);
            int bits = (version << 12) | rem;

            for (int i = 0; i < 18; i++)
            {
                bool bit = ((bits >> i) & 1) != 0;
                int a = size - 11 + (i % 3);
                int b = i / 3;
                SetFunc(modules, isFunc, b, a, bit);
                SetFunc(modules, isFunc, a, b, bit);
            }
        }

        private static void DrawCodewords(bool[,] modules, bool[,] isFunc, int size, byte[] codewords)
        {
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
                        if (!isFunc[r, c])
                        {
                            bool dark = false;
                            if (bitIdx < totalBits)
                                dark = ((codewords[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1) != 0;
                            modules[r, c] = dark;
                            bitIdx++;
                        }
                    }
                }
                upward = !upward;
            }
        }

        private static void ApplyMask(bool[,] modules, bool[,] isFunc, int size, int mask)
        {
            for (int r = 0; r < size; r++)
            {
                for (int c = 0; c < size; c++)
                {
                    if (isFunc[r, c]) continue;
                    bool invert = mask switch
                    {
                        0 => (r + c) % 2 == 0,
                        1 => r % 2 == 0,
                        2 => c % 3 == 0,
                        3 => (r + c) % 3 == 0,
                        4 => (r / 2 + c / 3) % 2 == 0,
                        5 => (r * c) % 2 + (r * c) % 3 == 0,
                        6 => ((r * c) % 2 + (r * c) % 3) % 2 == 0,
                        7 => ((r + c) % 2 + (r * c) % 3) % 2 == 0,
                        _ => false
                    };
                    if (invert) modules[r, c] = !modules[r, c];
                }
            }
        }

        private static long ComputePenalty(bool[,] modules, int size)
        {
            long penalty = 0;
            int darkCount = 0;

            // Rule 1 & Rule 3 on rows
            for (int r = 0; r < size; r++)
            {
                bool runColor = false;
                int runLen = 0;
                int window = 0;
                for (int c = 0; c < size; c++)
                {
                    bool v = modules[r, c];
                    if (v) darkCount++;

                    if (c == 0 || v != runColor)
                    {
                        if (runLen >= 5) penalty += 3 + (runLen - 5);
                        runColor = v;
                        runLen = 1;
                    }
                    else runLen++;

                    window = ((window << 1) | (v ? 1 : 0)) & 0x7FF;
                    if (c >= 10 && (window == 0x5D0 || window == 0x05D))
                        penalty += 40;
                }
                if (runLen >= 5) penalty += 3 + (runLen - 5);
            }

            // Rule 1 & Rule 3 on columns
            for (int c = 0; c < size; c++)
            {
                bool runColor = false;
                int runLen = 0;
                int window = 0;
                for (int r = 0; r < size; r++)
                {
                    bool v = modules[r, c];
                    if (r == 0 || v != runColor)
                    {
                        if (runLen >= 5) penalty += 3 + (runLen - 5);
                        runColor = v;
                        runLen = 1;
                    }
                    else runLen++;

                    window = ((window << 1) | (v ? 1 : 0)) & 0x7FF;
                    if (r >= 10 && (window == 0x5D0 || window == 0x05D))
                        penalty += 40;
                }
                if (runLen >= 5) penalty += 3 + (runLen - 5);
            }

            // Rule 2: 2x2 same-color blocks
            for (int r = 0; r < size - 1; r++)
            {
                for (int c = 0; c < size - 1; c++)
                {
                    bool v = modules[r, c];
                    if (v == modules[r, c + 1] && v == modules[r + 1, c] && v == modules[r + 1, c + 1])
                        penalty += 3;
                }
            }

            // Rule 4: Dark/light balance
            int total = size * size;
            int k = Math.Abs(darkCount * 20 - total * 10) / total;
            penalty += k * 10L;

            return penalty;
        }

        private static ImageSource RenderToVectorImage(bool[,] modules)
        {
            int size = modules.GetLength(0);
            const int quiet = 4;
            const double unit = 10.0;
            double fullSize = (size + quiet * 2) * unit;

            var bgGeometry = new RectangleGeometry(new Rect(0, 0, fullSize, fullSize));
            bgGeometry.Freeze();

            var darkGeometry = new StreamGeometry();
            using (var ctx = darkGeometry.Open())
            {
                for (int r = 0; r < size; r++)
                {
                    int c = 0;
                    while (c < size)
                    {
                        if (!modules[r, c])
                        {
                            c++;
                            continue;
                        }

                        int start = c;
                        while (c < size && modules[r, c]) c++;

                        double x = (start + quiet) * unit;
                        double y = (r + quiet) * unit;
                        double w = (c - start) * unit;

                        ctx.BeginFigure(new Point(x, y), isFilled: true, isClosed: true);
                        ctx.LineTo(new Point(x + w, y), isStroked: false, isSmoothJoin: false);
                        ctx.LineTo(new Point(x + w, y + unit), isStroked: false, isSmoothJoin: false);
                        ctx.LineTo(new Point(x, y + unit), isStroked: false, isSmoothJoin: false);
                    }
                }
            }
            darkGeometry.Freeze();

            var group = new DrawingGroup();
            group.Children.Add(new GeometryDrawing(Brushes.White, null, bgGeometry));
            group.Children.Add(new GeometryDrawing(Brushes.Black, null, darkGeometry));
            group.Freeze();

            var image = new DrawingImage(group);
            image.Freeze();
            return image;
        }
    }
}