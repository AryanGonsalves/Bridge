using System.Text;

namespace Bridge.Core.Qr;

public enum QrEcc { Low, Medium, Quartile, High }

/// <summary>
/// A small QR Code Model 2 encoder (ISO/IEC 18004), byte mode only, versions 1 to 40.
/// Written in-house so Bridge needs no third-party packages to show its pairing code.
/// </summary>
public sealed class QrCode
{
    private readonly bool[,] _modules;   // [y, x], true = dark
    private readonly bool[,] _isFunction;

    public int Version { get; }
    public int Size { get; }
    public QrEcc Ecc { get; }
    public int Mask { get; private set; }

    /// <summary>True when the module at column <paramref name="x"/>, row <paramref name="y"/> is dark.</summary>
    public bool this[int x, int y] => x >= 0 && x < Size && y >= 0 && y < Size && _modules[y, x];

    public static QrCode EncodeText(string text, QrEcc ecc = QrEcc.Medium) => EncodeBytes(Encoding.UTF8.GetBytes(text), ecc);

    public static QrCode EncodeBytes(byte[] data, QrEcc ecc = QrEcc.Medium)
    {
        for (int version = 1; version <= 40; version++)
        {
            int capacityBits = NumDataCodewords(version, ecc) * 8;
            int usedBits = 4 + CharCountBits(version) + data.Length * 8;
            if (usedBits <= capacityBits)
                return new QrCode(version, ecc, data);
        }
        throw new ArgumentException("Data is too long for a QR code.", nameof(data));
    }

    private QrCode(int version, QrEcc ecc, byte[] data)
    {
        Version = version;
        Ecc = ecc;
        Size = version * 4 + 17;
        _modules = new bool[Size, Size];
        _isFunction = new bool[Size, Size];

        DrawFunctionPatterns();
        var codewords = AddEccAndInterleave(EncodeData(data));
        DrawCodewords(codewords);

        int bestMask = 0;
        long bestPenalty = long.MaxValue;
        for (int mask = 0; mask < 8; mask++)
        {
            ApplyMask(mask);
            DrawFormatBits(mask);
            long penalty = PenaltyScore();
            if (penalty < bestPenalty)
            {
                bestPenalty = penalty;
                bestMask = mask;
            }
            ApplyMask(mask); // XOR again to undo
        }
        Mask = bestMask;
        ApplyMask(bestMask);
        DrawFormatBits(bestMask);
    }

    // ------------------------------------------------------------------ rendering helpers

    /// <summary>Text rendering for terminals: two rows per line using half-block characters, with a quiet zone.</summary>
    public string ToTerminalString(int border = 2)
    {
        var sb = new StringBuilder();
        for (int y = -border; y < Size + border; y += 2)
        {
            for (int x = -border; x < Size + border; x++)
            {
                bool top = this[x, y], bottom = this[x, y + 1];
                // Light terminal text on dark background is common, so draw LIGHT modules as filled blocks.
                sb.Append((!top, !bottom) switch
                {
                    (true, true) => '█',
                    (true, false) => '▀',
                    (false, true) => '▄',
                    _ => ' ',
                });
            }
            sb.Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>SVG markup with a 4-module quiet zone.</summary>
    public string ToSvg(int border = 4)
    {
        var sb = new StringBuilder();
        int dim = Size + border * 2;
        sb.Append($"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {dim} {dim}\" shape-rendering=\"crispEdges\">");
        sb.Append($"<rect width=\"{dim}\" height=\"{dim}\" fill=\"#fff\"/><path fill=\"#000\" d=\"");
        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
                if (this[x, y]) sb.Append($"M{x + border},{y + border}h1v1h-1z");
        sb.Append("\"/></svg>");
        return sb.ToString();
    }

    // ------------------------------------------------------------------ data encoding

    private byte[] EncodeData(byte[] data)
    {
        var bits = new BitBuffer();
        bits.Append(0b0100, 4); // byte mode
        bits.Append(data.Length, CharCountBits(Version));
        foreach (var b in data) bits.Append(b, 8);

        int capacity = NumDataCodewords(Version, Ecc) * 8;
        bits.Append(0, Math.Min(4, capacity - bits.Count));
        bits.Append(0, (8 - bits.Count % 8) % 8);
        for (byte pad = 0xEC; bits.Count < capacity; pad ^= 0xEC ^ 0x11)
            bits.Append(pad, 8);

        return bits.ToBytes();
    }

    private byte[] AddEccAndInterleave(byte[] data)
    {
        int numBlocks = NumBlocks[(int)Ecc][Version];
        int eccLen = EccPerBlock[(int)Ecc][Version];
        int rawCodewords = NumRawDataModules(Version) / 8;
        int numShortBlocks = numBlocks - rawCodewords % numBlocks;
        int shortBlockLen = rawCodewords / numBlocks;

        var divisor = ReedSolomon.Divisor(eccLen);
        var blocks = new List<byte[]>();
        for (int i = 0, k = 0; i < numBlocks; i++)
        {
            int dataLen = shortBlockLen - eccLen + (i < numShortBlocks ? 0 : 1);
            var block = new byte[shortBlockLen + 1];
            Array.Copy(data, k, block, 0, dataLen);
            k += dataLen;
            var ecc = ReedSolomon.Remainder(data.AsSpan(k - dataLen, dataLen), divisor);
            // Short blocks leave one slot empty before the ECC so every block has the same length.
            ecc.CopyTo(block, shortBlockLen + 1 - eccLen);
            blocks.Add(block);
        }

        var result = new byte[rawCodewords];
        int index = 0;
        for (int i = 0; i < shortBlockLen + 1; i++)
        {
            for (int j = 0; j < blocks.Count; j++)
            {
                if (i != shortBlockLen - eccLen || j >= numShortBlocks)
                    result[index++] = blocks[j][i];
            }
        }
        return result;
    }

    // ------------------------------------------------------------------ function patterns

    private void DrawFunctionPatterns()
    {
        for (int i = 0; i < Size; i++)
        {
            SetFunction(6, i, i % 2 == 0);
            SetFunction(i, 6, i % 2 == 0);
        }

        DrawFinder(3, 3);
        DrawFinder(Size - 4, 3);
        DrawFinder(3, Size - 4);

        var positions = AlignmentPositions();
        int n = positions.Length;
        for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++)
                if (!((i == 0 && j == 0) || (i == 0 && j == n - 1) || (i == n - 1 && j == 0)))
                    DrawAlignment(positions[i], positions[j]);

        DrawFormatBits(0); // reserve the area; real bits are drawn after masking
        DrawVersion();
    }

    private void DrawFinder(int cx, int cy)
    {
        for (int dy = -4; dy <= 4; dy++)
        {
            for (int dx = -4; dx <= 4; dx++)
            {
                int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                int x = cx + dx, y = cy + dy;
                if (x >= 0 && x < Size && y >= 0 && y < Size)
                    SetFunction(x, y, dist != 2 && dist != 4);
            }
        }
    }

    private void DrawAlignment(int cx, int cy)
    {
        for (int dy = -2; dy <= 2; dy++)
            for (int dx = -2; dx <= 2; dx++)
                SetFunction(cx + dx, cy + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
    }

    private void DrawFormatBits(int mask)
    {
        int data = EccFormatBits[(int)Ecc] << 3 | mask;
        int rem = data;
        for (int i = 0; i < 10; i++) rem = (rem << 1) ^ ((rem >> 9) * 0x537);
        int bits = (data << 10 | rem) ^ 0x5412;

        for (int i = 0; i <= 5; i++) SetFunction(8, i, Bit(bits, i));
        SetFunction(8, 7, Bit(bits, 6));
        SetFunction(8, 8, Bit(bits, 7));
        SetFunction(7, 8, Bit(bits, 8));
        for (int i = 9; i < 15; i++) SetFunction(14 - i, 8, Bit(bits, i));

        for (int i = 0; i < 8; i++) SetFunction(Size - 1 - i, 8, Bit(bits, i));
        for (int i = 8; i < 15; i++) SetFunction(8, Size - 15 + i, Bit(bits, i));
        SetFunction(8, Size - 8, true); // always-dark module
    }

    private void DrawVersion()
    {
        if (Version < 7) return;
        int rem = Version;
        for (int i = 0; i < 12; i++) rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
        int bits = Version << 12 | rem;
        for (int i = 0; i < 18; i++)
        {
            bool bit = Bit(bits, i);
            int a = Size - 11 + i % 3, b = i / 3;
            SetFunction(a, b, bit);
            SetFunction(b, a, bit);
        }
    }

    private int[] AlignmentPositions()
    {
        if (Version == 1) return [];
        int count = Version / 7 + 2;
        int step = Version == 32 ? 26 : (Version * 4 + count * 2 + 1) / (count * 2 - 2) * 2;
        var result = new int[count];
        result[0] = 6;
        for (int i = count - 1, pos = Size - 7; i >= 1; i--, pos -= step) result[i] = pos;
        return result;
    }

    private void SetFunction(int x, int y, bool dark)
    {
        _modules[y, x] = dark;
        _isFunction[y, x] = true;
    }

    // ------------------------------------------------------------------ codewords and masks

    private void DrawCodewords(byte[] data)
    {
        int i = 0;
        for (int right = Size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (int vert = 0; vert < Size; vert++)
            {
                for (int j = 0; j < 2; j++)
                {
                    int x = right - j;
                    bool upward = ((right + 1) & 2) == 0;
                    int y = upward ? Size - 1 - vert : vert;
                    if (!_isFunction[y, x] && i < data.Length * 8)
                    {
                        _modules[y, x] = Bit(data[i >> 3], 7 - (i & 7));
                        i++;
                    }
                }
            }
        }
    }

    private void ApplyMask(int mask)
    {
        for (int y = 0; y < Size; y++)
        {
            for (int x = 0; x < Size; x++)
            {
                if (_isFunction[y, x]) continue;
                bool invert = mask switch
                {
                    0 => (x + y) % 2 == 0,
                    1 => y % 2 == 0,
                    2 => x % 3 == 0,
                    3 => (x + y) % 3 == 0,
                    4 => (x / 3 + y / 2) % 2 == 0,
                    5 => x * y % 2 + x * y % 3 == 0,
                    6 => (x * y % 2 + x * y % 3) % 2 == 0,
                    _ => ((x + y) % 2 + x * y % 3) % 2 == 0,
                };
                if (invert) _modules[y, x] = !_modules[y, x];
            }
        }
    }

    /// <summary>The four penalty rules from the standard, used only to pick the most readable mask.</summary>
    private long PenaltyScore()
    {
        long penalty = 0;

        // Rule 1: runs of 5+ same-colored modules in a row or column.
        for (int pass = 0; pass < 2; pass++)
        {
            for (int a = 0; a < Size; a++)
            {
                int run = 1;
                for (int b = 1; b < Size; b++)
                {
                    bool same = pass == 0 ? _modules[a, b] == _modules[a, b - 1] : _modules[b, a] == _modules[b - 1, a];
                    if (same)
                    {
                        run++;
                    }
                    else
                    {
                        if (run >= 5) penalty += 3 + (run - 5);
                        run = 1;
                    }
                }
                if (run >= 5) penalty += 3 + (run - 5);
            }
        }

        // Rule 2: 2x2 blocks of one color.
        for (int y = 0; y < Size - 1; y++)
            for (int x = 0; x < Size - 1; x++)
            {
                bool c = _modules[y, x];
                if (c == _modules[y, x + 1] && c == _modules[y + 1, x] && c == _modules[y + 1, x + 1])
                    penalty += 3;
            }

        // Rule 3: finder-like 1:1:3:1:1 patterns with 4 light modules on one side.
        bool[] p1 = [true, false, true, true, true, false, true, false, false, false, false];
        bool[] p2 = [false, false, false, false, true, false, true, true, true, false, true];
        for (int a = 0; a < Size; a++)
        {
            for (int b = 0; b + 11 <= Size; b++)
            {
                if (Matches(p1, a, b, true) || Matches(p2, a, b, true)) penalty += 40;
                if (Matches(p1, a, b, false) || Matches(p2, a, b, false)) penalty += 40;
            }
        }

        // Rule 4: balance of dark and light.
        int dark = 0;
        foreach (var m in _modules) if (m) dark++;
        int total = Size * Size;
        int k = (Math.Abs(dark * 20 - total * 10) + total - 1) / total - 1;
        penalty += Math.Max(0, k) * 10;

        return penalty;
    }

    private bool Matches(bool[] pattern, int line, int start, bool horizontal)
    {
        for (int i = 0; i < pattern.Length; i++)
        {
            bool module = horizontal ? _modules[line, start + i] : _modules[start + i, line];
            if (module != pattern[i]) return false;
        }
        return true;
    }

    // ------------------------------------------------------------------ tables

    private static bool Bit(int value, int index) => ((value >> index) & 1) != 0;

    private static int CharCountBits(int version) => version <= 9 ? 8 : 16;

    private static int NumRawDataModules(int version)
    {
        int result = (16 * version + 128) * version + 64;
        if (version >= 2)
        {
            int align = version / 7 + 2;
            result -= (25 * align - 10) * align - 55;
            if (version >= 7) result -= 36;
        }
        return result;
    }

    private static int NumDataCodewords(int version, QrEcc ecc) =>
        NumRawDataModules(version) / 8 - EccPerBlock[(int)ecc][version] * NumBlocks[(int)ecc][version];

    private static readonly int[] EccFormatBits = [1, 0, 3, 2]; // L, M, Q, H

    private static readonly int[][] EccPerBlock =
    [
        [-1, 7, 10, 15, 20, 26, 18, 20, 24, 30, 18, 20, 24, 26, 30, 22, 24, 28, 30, 28, 28, 28, 28, 30, 30, 26, 28, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30],
        [-1, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26, 30, 22, 22, 24, 24, 28, 28, 26, 26, 26, 26, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28],
        [-1, 13, 22, 18, 26, 18, 24, 18, 22, 20, 24, 28, 26, 24, 20, 30, 24, 28, 28, 26, 30, 28, 30, 30, 30, 30, 28, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30],
        [-1, 17, 28, 22, 16, 22, 28, 26, 26, 24, 28, 24, 28, 22, 24, 24, 30, 28, 28, 26, 28, 30, 24, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30],
    ];

    private static readonly int[][] NumBlocks =
    [
        [-1, 1, 1, 1, 1, 1, 2, 2, 2, 2, 4, 4, 4, 4, 4, 6, 6, 6, 6, 7, 8, 8, 9, 9, 10, 12, 12, 12, 13, 14, 15, 16, 17, 18, 19, 19, 20, 21, 22, 24, 25],
        [-1, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5, 5, 8, 9, 9, 10, 10, 11, 13, 14, 16, 17, 17, 18, 20, 21, 23, 25, 26, 28, 29, 31, 33, 35, 37, 38, 40, 43, 45, 47, 49],
        [-1, 1, 1, 2, 2, 4, 4, 6, 6, 8, 8, 8, 10, 12, 16, 12, 17, 16, 18, 21, 20, 23, 23, 25, 27, 29, 34, 34, 35, 38, 40, 43, 45, 48, 51, 53, 56, 59, 62, 65, 68],
        [-1, 1, 1, 2, 4, 4, 4, 5, 6, 8, 8, 11, 11, 16, 16, 18, 16, 19, 21, 25, 25, 25, 34, 30, 32, 35, 37, 40, 42, 45, 48, 51, 54, 57, 60, 63, 66, 70, 74, 77, 81],
    ];

    private sealed class BitBuffer
    {
        private readonly List<bool> _bits = [];
        public int Count => _bits.Count;

        public void Append(int value, int length)
        {
            for (int i = length - 1; i >= 0; i--) _bits.Add(((value >> i) & 1) != 0);
        }

        public byte[] ToBytes()
        {
            var result = new byte[_bits.Count / 8];
            for (int i = 0; i < _bits.Count; i++)
                if (_bits[i]) result[i >> 3] |= (byte)(0x80 >> (i & 7));
            return result;
        }
    }

    private static class ReedSolomon
    {
        public static byte[] Divisor(int degree)
        {
            var result = new byte[degree];
            result[degree - 1] = 1;
            int root = 1;
            for (int i = 0; i < degree; i++)
            {
                for (int j = 0; j < degree; j++)
                {
                    result[j] = Multiply(result[j], root);
                    if (j + 1 < degree) result[j] ^= result[j + 1];
                }
                root = Multiply(root, 0x02);
            }
            return result;
        }

        public static byte[] Remainder(ReadOnlySpan<byte> data, byte[] divisor)
        {
            var result = new byte[divisor.Length];
            foreach (var b in data)
            {
                int factor = b ^ result[0];
                Array.Copy(result, 1, result, 0, result.Length - 1);
                result[^1] = 0;
                for (int i = 0; i < result.Length; i++) result[i] ^= Multiply(divisor[i], factor);
            }
            return result;
        }

        private static byte Multiply(int x, int y)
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
