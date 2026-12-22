using System.Text;

namespace NetworkManager.Core.Maintenance;

// Self-contained ISO/IEC 18004 QR Code encoder (Byte mode, ECC Level L, Versions 1..10).
public static class QrCode
{
    readonly record struct VersionSpec(int Version, int DataCodewords, int EccPerBlock, int BlocksGroup1, int DataGroup1, int BlocksGroup2, int DataGroup2, int[] AlignCenters);

    static readonly VersionSpec[] Specs =
    [
        new(1, 19, 7, 1, 19, 0, 0, []),
        new(2, 34, 10, 1, 34, 0, 0, [6, 18]),
        new(3, 55, 15, 1, 55, 0, 0, [6, 22]),
        new(4, 80, 20, 1, 80, 0, 0, [6, 26]),
        new(5, 108, 26, 1, 108, 0, 0, [6, 30]),
        new(6, 136, 18, 2, 68, 0, 0, [6, 34]),
        new(7, 156, 20, 2, 78, 0, 0, [6, 22, 38]),
        new(8, 194, 24, 2, 97, 0, 0, [6, 24, 42]),
        new(9, 232, 30, 2, 116, 0, 0, [6, 26, 46]),
        new(10, 274, 18, 2, 68, 2, 69, [6, 28, 50])
    ];

    static readonly byte[] Exp = new byte[512];
    static readonly byte[] Log = new byte[256];

    static QrCode()
    {
        int x = 1;
        for (int i = 0; i < 255; i++)
        {
            Exp[i] = (byte)x;
            Log[x] = (byte)i;
            x <<= 1;
            if ((x & 0x100) != 0) x ^= 0x11D;
        }
        for (int i = 255; i < 512; i++) Exp[i] = Exp[i - 255];
    }

    static byte GfMul(byte a, byte b) => (a == 0 || b == 0) ? (byte)0 : Exp[Log[a] + Log[b]];

    static byte[] RsGenerator(int degree)
    {
        var poly = new byte[] { 1 };
        for (int i = 0; i < degree; i++)
        {
            var next = new byte[poly.Length + 1];
            byte factor = Exp[i];
            for (int j = 0; j < poly.Length; j++)
            {
                next[j] ^= poly[j];
                next[j + 1] ^= GfMul(poly[j], factor);
            }
            poly = next;
        }
        return poly;
    }

    static byte[] RsCompute(byte[] data, int eccLen)
    {
        var gen = RsGenerator(eccLen);
        var rem = new byte[eccLen];
        foreach (byte b in data)
        {
            byte factor = (byte)(b ^ rem[0]);
            Array.Copy(rem, 1, rem, 0, eccLen - 1);
            rem[eccLen - 1] = 0;
            if (factor == 0) continue;
            for (int i = 0; i < eccLen; i++)
                rem[i] ^= GfMul(gen[i + 1], factor);
        }
        return rem;
    }

    public static bool[,] Encode(string text)
    {
        if (string.IsNullOrEmpty(text)) throw new ArgumentException("QR text cannot be empty", nameof(text));
        byte[] payload = Encoding.UTF8.GetBytes(text);

        VersionSpec spec = default;
        bool found = false;
        foreach (var s in Specs)
        {
            int countBits = s.Version <= 9 ? 8 : 16;
            int totalBits = 4 + countBits + payload.Length * 8;
            if ((totalBits + 7) / 8 <= s.DataCodewords)
            {
                spec = s;
                found = true;
                break;
            }
        }
        if (!found) throw new InvalidDataException("链接过长，无法生成二维码。");

        // Build data bitstream
        var bits = new List<bool>(spec.DataCodewords * 8);
        void Append(int val, int len)
        {
            for (int i = len - 1; i >= 0; i--) bits.Add(((val >> i) & 1) != 0);
        }
        Append(0b0100, 4); // Byte mode
        Append(payload.Length, spec.Version <= 9 ? 8 : 16);
        foreach (byte b in payload) Append(b, 8);
        int maxBits = spec.DataCodewords * 8;
        int term = Math.Min(4, maxBits - bits.Count);
        Append(0, term);
        while (bits.Count % 8 != 0) bits.Add(false);

        var dataBytes = new byte[spec.DataCodewords];
        for (int i = 0; i < bits.Count / 8; i++)
        {
            byte val = 0;
            for (int b = 0; b < 8; b++) val = (byte)((val << 1) | (bits[i * 8 + b] ? 1 : 0));
            dataBytes[i] = val;
        }
        int padIdx = bits.Count / 8;
        bool toggle = true;
        while (padIdx < dataBytes.Length)
        {
            dataBytes[padIdx++] = toggle ? (byte)0xEC : (byte)0x11;
            toggle = !toggle;
        }

        // Split into RS blocks and interleave
        var dataBlocks = new List<byte[]>();
        var eccBlocks = new List<byte[]>();
        int offset = 0;
        for (int i = 0; i < spec.BlocksGroup1; i++)
        {
            var block = dataBytes[offset..(offset + spec.DataGroup1)];
            offset += spec.DataGroup1;
            dataBlocks.Add(block);
            eccBlocks.Add(RsCompute(block, spec.EccPerBlock));
        }
        for (int i = 0; i < spec.BlocksGroup2; i++)
        {
            var block = dataBytes[offset..(offset + spec.DataGroup2)];
            offset += spec.DataGroup2;
            dataBlocks.Add(block);
            eccBlocks.Add(RsCompute(block, spec.EccPerBlock));
        }

        var interleaved = new List<byte>(spec.DataCodewords + eccBlocks.Count * spec.EccPerBlock);
        int maxDataLen = dataBlocks.Max(b => b.Length);
        for (int i = 0; i < maxDataLen; i++)
            foreach (var b in dataBlocks)
                if (i < b.Length) interleaved.Add(b[i]);
        for (int i = 0; i < spec.EccPerBlock; i++)
            foreach (var e in eccBlocks) interleaved.Add(e[i]);

        int size = 17 + spec.Version * 4;
        var modules = new bool[size, size];
        var isFunc = new bool[size, size];

        void SetFunc(int x, int y, bool dark)
        {
            modules[y, x] = dark;
            isFunc[y, x] = true;
        }

        // Finder patterns + separators
        void DrawFinder(int cx, int cy)
        {
            for (int dy = -4; dy <= 4; dy++)
            {
                for (int dx = -4; dx <= 4; dx++)
                {
                    int x = cx + dx, y = cy + dy;
                    if (x < 0 || y < 0 || x >= size || y >= size) continue;
                    int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    SetFunc(x, y, dist is 0 or 1 or 3);
                }
            }
        }
        DrawFinder(3, 3);
        DrawFinder(size - 4, 3);
        DrawFinder(3, size - 4);

        // Alignment patterns
        int[] centers = spec.AlignCenters;
        foreach (int cy in centers)
        {
            foreach (int cx in centers)
            {
                if ((cx == 6 && cy == 6) || (cx == 6 && cy == size - 7) || (cx == size - 7 && cy == 6)) continue;
                for (int dy = -2; dy <= 2; dy++)
                    for (int dx = -2; dx <= 2; dx++)
                        SetFunc(cx + dx, cy + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
            }
        }

        // Timing patterns
        for (int i = 8; i < size - 8; i++)
        {
            SetFunc(i, 6, i % 2 == 0);
            SetFunc(6, i, i % 2 == 0);
        }

        // Dark module
        SetFunc(8, size - 8, true);

        // Reserve format info areas
        for (int i = 0; i <= 8; i++)
        {
            if (i != 6) { isFunc[8, i] = true; isFunc[i, 8] = true; }
        }
        for (int i = 0; i < 8; i++)
        {
            isFunc[8, size - 1 - i] = true;
            isFunc[size - 1 - i, 8] = true;
        }

        // Version info (v7+)
        if (spec.Version >= 7)
        {
            int rem = spec.Version;
            for (int i = 0; i < 12; i++) rem = (rem << 1) ^ (((rem >> 11) & 1) * 0x1F25);
            int verBits = (spec.Version << 12) | rem;
            for (int i = 0; i < 18; i++)
            {
                bool bit = ((verBits >> i) & 1) != 0;
                int a = size - 11 + (i % 3);
                int b = i / 3;
                SetFunc(a, b, bit);
                SetFunc(b, a, bit);
            }
        }

        // Place data bits (zigzag)
        int bitIdx = 0;
        int totalDataBits = interleaved.Count * 8;
        bool upward = true;
        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (int vert = 0; vert < size; vert++)
            {
                int y = upward ? size - 1 - vert : vert;
                for (int j = 0; j < 2; j++)
                {
                    int x = right - j;
                    if (isFunc[y, x]) continue;
                    bool dark = false;
                    if (bitIdx < totalDataBits)
                    {
                        dark = ((interleaved[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1) != 0;
                        bitIdx++;
                    }
                    modules[y, x] = dark;
                }
            }
            upward = !upward;
        }

        // Choose best mask (0..7)
        bool[,]? best = null;
        int bestPenalty = int.MaxValue;
        for (int mask = 0; mask < 8; mask++)
        {
            var cand = (bool[,])modules.Clone();
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    if (isFunc[y, x]) continue;
                    bool flip = mask switch
                    {
                        0 => (x + y) % 2 == 0,
                        1 => y % 2 == 0,
                        2 => x % 3 == 0,
                        3 => (x + y) % 3 == 0,
                        4 => (y / 2 + x / 3) % 2 == 0,
                        5 => (x * y) % 2 + (x * y) % 3 == 0,
                        6 => ((x * y) % 2 + (x * y) % 3) % 2 == 0,
                        _ => ((x + y) % 2 + (x * y) % 3) % 2 == 0
                    };
                    if (flip) cand[y, x] = !cand[y, x];
                }
            }
            DrawFormatBits(cand, size, mask);
            int p = Penalty(cand, size);
            if (p < bestPenalty)
            {
                bestPenalty = p;
                best = cand;
            }
        }
        return best!;
    }

    static void DrawFormatBits(bool[,] m, int size, int mask)
    {
        // ECC Level L = 01
        int data = (0b01 << 3) | mask;
        int rem = data;
        for (int i = 0; i < 10; i++) rem = (rem << 1) ^ (((rem >> 9) & 1) * 0x537);
        int bits = ((data << 10) | rem) ^ 0x5412;

        for (int i = 0; i <= 5; i++) m[8, i] = ((bits >> (14 - i)) & 1) != 0;
        m[8, 7] = ((bits >> 8) & 1) != 0;
        m[8, 8] = ((bits >> 7) & 1) != 0;
        m[7, 8] = ((bits >> 6) & 1) != 0;
        for (int i = 0; i < 6; i++) m[5 - i, 8] = ((bits >> (5 - i)) & 1) != 0;

        for (int i = 0; i < 7; i++) m[size - 1 - i, 8] = ((bits >> (14 - i)) & 1) != 0;
        for (int i = 0; i < 8; i++) m[8, size - 8 + i] = ((bits >> (7 - i)) & 1) != 0;
    }

    static int Penalty(bool[,] m, int size)
    {
        int score = 0;
        // Rule 1: runs of 5+
        for (int y = 0; y < size; y++)
        {
            int run = 1;
            for (int x = 1; x < size; x++)
            {
                if (m[y, x] == m[y, x - 1]) run++;
                else { if (run >= 5) score += 3 + (run - 5); run = 1; }
            }
            if (run >= 5) score += 3 + (run - 5);
        }
        for (int x = 0; x < size; x++)
        {
            int run = 1;
            for (int y = 1; y < size; y++)
            {
                if (m[y, x] == m[y - 1, x]) run++;
                else { if (run >= 5) score += 3 + (run - 5); run = 1; }
            }
            if (run >= 5) score += 3 + (run - 5);
        }
        // Rule 2: 2x2 blocks
        for (int y = 0; y < size - 1; y++)
            for (int x = 0; x < size - 1; x++)
                if (m[y, x] == m[y, x + 1] && m[y, x] == m[y + 1, x] && m[y, x] == m[y + 1, x + 1])
                    score += 3;
        // Rule 3: finder-like patterns
        static bool Match(bool[] seq, int i, bool[] pat)
        {
            for (int k = 0; k < pat.Length; k++) if (seq[i + k] != pat[k]) return false;
            return true;
        }
        bool[] p1 = [true, false, true, true, true, false, true, false, false, false, false];
        bool[] p2 = [false, false, false, false, true, false, true, true, true, false, true];
        var buf = new bool[size];
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++) buf[x] = m[y, x];
            for (int x = 0; x <= size - 11; x++)
                if (Match(buf, x, p1) || Match(buf, x, p2)) score += 40;
        }
        for (int x = 0; x < size; x++)
        {
            for (int y = 0; y < size; y++) buf[y] = m[y, x];
            for (int y = 0; y <= size - 11; y++)
                if (Match(buf, y, p1) || Match(buf, y, p2)) score += 40;
        }
        // Rule 4: dark ratio
        int dark = 0;
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++) if (m[y, x]) dark++;
        int pct = dark * 100 / (size * size);
        score += Math.Min(Math.Abs((pct / 5) * 5 - 50) / 5, Math.Abs(((pct / 5) * 5 + 5) - 50) / 5) * 10;
        return score;
    }
}
