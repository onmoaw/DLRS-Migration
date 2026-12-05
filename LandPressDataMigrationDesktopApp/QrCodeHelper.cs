using System;
using System.Collections.Generic;
using System.Text;

namespace LandPressDataMigrationDesktopApp
{
    /// <summary>
    /// Lightweight, dependency-free ISO-18004 QR Code generator (Byte mode, ECC Level L)
    /// for generating scannable vector QR matrices on WPF Canvas.
    /// </summary>
    public static class QrCodeHelper
    {
        // Version 1 (21x21) to Version 4 (33x33) capacities for Byte mode, ECC Level L
        private static readonly int[] DataCodewordsL = { 0, 19, 34, 55, 80 };
        private static readonly int[] EccCodewordsL  = { 0, 7, 10, 15, 20 };

        public static bool[,] Encode(string text)
        {
            byte[] data = Encoding.UTF8.GetBytes(text ?? string.Empty);

            int version = 1;
            while (version <= 4 && data.Length + 2 > DataCodewordsL[version])
                version++;

            if (version > 4)
            {
                Array.Resize(ref data, DataCodewordsL[4] - 2);
                version = 4;
            }

            int size = 17 + version * 4;
            int totalDataCw = DataCodewordsL[version];
            int eccCw = EccCodewordsL[version];

            // Build bit stream: Mode 0100 (Byte), 8-bit length, data bytes, terminator, padding
            var bits = new List<int>(totalDataCw * 8);
            AppendBits(bits, 0b0100, 4);
            AppendBits(bits, data.Length, 8);
            foreach (byte b in data) AppendBits(bits, b, 8);
            AppendBits(bits, 0, Math.Min(4, totalDataCw * 8 - bits.Count));
            while (bits.Count % 8 != 0) bits.Add(0);

            byte[] padBytes = { 0xEC, 0x11 };
            int padIdx = 0;
            while (bits.Count < totalDataCw * 8)
            {
                AppendBits(bits, padBytes[padIdx % 2], 8);
                padIdx++;
            }

            byte[] dataBytes = new byte[totalDataCw];
            for (int i = 0; i < totalDataCw; i++)
            {
                int val = 0;
                for (int b = 0; b < 8; b++)
                    val = (val << 1) | bits[i * 8 + b];
                dataBytes[i] = (byte)val;
            }

            byte[] eccBytes = ComputeReedSolomonEcc(dataBytes, eccCw);
            var allBits = new List<int>((totalDataCw + eccCw) * 8);
            foreach (byte b in dataBytes) AppendBits(allBits, b, 8);
            foreach (byte b in eccBytes) AppendBits(allBits, b, 8);

            var modules = new bool[size, size];
            var isFunction = new bool[size, size];

            DrawFinderPattern(modules, isFunction, 0, 0);
            DrawFinderPattern(modules, isFunction, size - 7, 0);
            DrawFinderPattern(modules, isFunction, 0, size - 7);

            if (version >= 2)
                DrawAlignmentPattern(modules, isFunction, size - 9, size - 9);

            // Timing patterns
            for (int i = 8; i < size - 8; i++)
            {
                bool dark = (i % 2 == 0);
                modules[6, i] = dark; isFunction[6, i] = true;
                modules[i, 6] = dark; isFunction[i, 6] = true;
            }

            // Dark module & reserve format info areas
            modules[4 * version + 9, 8] = true;
            isFunction[4 * version + 9, 8] = true;
            ReserveFormatArea(isFunction, size);

            // Place data + ECC bits
            int bitIdx = 0;
            for (int right = size - 1; right >= 1; right -= 2)
            {
                if (right == 6) right = 5;
                for (int vert = 0; vert < size; vert++)
                {
                    for (int j = 0; j < 2; j++)
                    {
                        int x = right - j;
                        bool upward = ((right + 1) & 2) == 0;
                        int y = upward ? size - 1 - vert : vert;
                        if (!isFunction[y, x] && bitIdx < allBits.Count)
                        {
                            modules[y, x] = allBits[bitIdx] == 1;
                            bitIdx++;
                        }
                    }
                }
            }

            // Apply Mask 0: (y + x) % 2 == 0
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                    if (!isFunction[y, x] && ((y + x) % 2 == 0))
                        modules[y, x] = !modules[y, x];

            // Format info for ECC L (01) + Mask 0 (000) => 15-bit BCH: 0x77C4
            int fmt = 0x77C4;
            for (int i = 0; i <= 5; i++) modules[8, i] = ((fmt >> (14 - i)) & 1) == 1;
            modules[8, 7] = ((fmt >> 8) & 1) == 1;
            modules[8, 8] = ((fmt >> 7) & 1) == 1;
            modules[7, 8] = ((fmt >> 6) & 1) == 1;
            for (int i = 9; i < 15; i++) modules[14 - i, 8] = ((fmt >> (14 - i)) & 1) == 1;

            for (int i = 0; i < 8; i++) modules[8, size - 1 - i] = ((fmt >> i) & 1) == 1;
            for (int i = 8; i < 15; i++) modules[size - 15 + i, 8] = ((fmt >> i) & 1) == 1;

            return modules;
        }

        private static void AppendBits(List<int> bits, int val, int len)
        {
            for (int i = len - 1; i >= 0; i--)
                bits.Add((val >> i) & 1);
        }

        private static void DrawFinderPattern(bool[,] m, bool[,] f, int row, int col)
        {
            int size = m.GetLength(0);
            for (int dr = -1; dr <= 7; dr++)
            {
                for (int dc = -1; dc <= 7; dc++)
                {
                    int r = row + dr, c = col + dc;
                    if (r < 0 || r >= size || c < 0 || c >= size) continue;
                    bool dark = (dr >= 0 && dr <= 6 && dc >= 0 && dc <= 6) &&
                                (dr == 0 || dr == 6 || dc == 0 || dc == 6 || (dr >= 2 && dr <= 4 && dc >= 2 && dc <= 4));
                    m[r, c] = dark;
                    f[r, c] = true;
                }
            }
        }

        private static void DrawAlignmentPattern(bool[,] m, bool[,] f, int centerR, int centerC)
        {
            for (int dr = -2; dr <= 2; dr++)
            {
                for (int dc = -2; dc <= 2; dc++)
                {
                    bool dark = Math.Max(Math.Abs(dr), Math.Abs(dc)) != 1;
                    m[centerR + dr, centerC + dc] = dark;
                    f[centerR + dr, centerC + dc] = true;
                }
            }
        }

        private static void ReserveFormatArea(bool[,] f, int size)
        {
            for (int i = 0; i <= 8; i++)
            {
                f[8, i] = true;
                f[i, 8] = true;
            }
            for (int i = 0; i < 8; i++)
                f[8, size - 1 - i] = true;
            for (int i = 0; i < 7; i++)
                f[size - 1 - i, 8] = true;
        }

        private static byte[] ComputeReedSolomonEcc(byte[] data, int eccCount)
        {
            byte[] gen = BuildGeneratorPoly(eccCount);
            byte[] res = new byte[eccCount];
            foreach (byte b in data)
            {
                byte factor = (byte)(b ^ res[0]);
                Array.Copy(res, 1, res, 0, eccCount - 1);
                res[eccCount - 1] = 0;
                for (int i = 0; i < eccCount; i++)
                    res[i] ^= GfMultiply(gen[i], factor);
            }
            return res;
        }

        private static byte[] BuildGeneratorPoly(int degree)
        {
            byte[] result = new byte[degree];
            result[degree - 1] = 1;
            int root = 1;
            for (int i = 0; i < degree; i++)
            {
                for (int j = 0; j < degree; j++)
                {
                    result[j] = GfMultiply(result[j], (byte)root);
                    if (j + 1 < degree)
                        result[j] ^= result[j + 1];
                }
                root = GfMultiply((byte)root, 0x02);
            }
            return result;
        }

        private static byte GfMultiply(byte x, byte y)
        {
            int z = 0;
            for (int i = 7; i >= 0; i--)
            {
                z = (z << 1) ^ ((z >> 7) * 0x11D);
                z ^= ((y >> i) & 1) * x;
            }
            return (byte)z;
        }
    }
}
