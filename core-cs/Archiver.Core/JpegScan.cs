// Состояние кодов Хаффмана для прогноза битов базового JPEG.
// Энкодер и декодер видят только уже обработанные данные.
internal sealed class JpegScan(bool linked = false, bool bands = false)
{
    private int[] current = new int[64], previous = new int[64];
    private readonly int[] first = bands ? new int[64] : [];
    private readonly byte[] east = bands ? new byte[12 * 64] : [];
    private byte[] up = [];
    public int Plane => component[block] / 2;
    public int Channels => block == 0 ? 0 : Math.Abs(first[k]) * 16 + Math.Abs(previous[k]);
    public int Bands => (east[West * 8 + k] + up[North * 8 + k]) * 16 +
        (k < 63 ? east[West * 8 + k + 1] + up[North * 8 + k + 1] : 0);
    public int Other => block == 0 ? 0 : previous[Math.Clamp(k - (left > 0 ? 1 : 0), 0, 63)];
    private readonly ushort[][] trees = new ushort[8][];
    private readonly List<int> blocks = new();
    private readonly int[] prior = new int[12];
    private int block, k, node = 1, left, last, used;
    private bool active, skip, attempted;

    public bool Active => active && !skip;
    private int Table => (blocks[block] >> (k == 0 ? 4 : 0) & 3) + (k == 0 ? 0 : 4);
    public int Key => (Table << 17) | (left > 0 ? 65536 + left : node);
    public int Index => k;
    public int Last => last;
    public int Prior => prior[block];
    private readonly int[] horizontal = new int[12], vertical = new int[12], side = new int[12];
    private readonly int[] above = new int[12 * 8192];
    private int columns, column;
    private int energy, prefix;
    public int Local => left > 0 ? prefix : energy / 4;
    public int Bucket => left > 0 ? Math.Min(prefix, 8) : energy / 4;
    public int Neighbors => (above[column * 12 + horizontal[block]] + side[vertical[block]]) / 2;
    public int Group => left > 0 ? 1 : k == 0 ? 2 : 3 + (k >> 3);

    // Порядок обхода коэффициентов и веса на границе блока, масштаб 256.
    private static readonly int[] Zig = [
        0,1,8,16,9,2,3,10,17,24,32,25,18,11,4,5,
        12,19,26,33,40,48,41,34,27,20,13,6,7,14,21,28,
        35,42,49,56,57,50,43,36,29,22,15,23,30,37,44,51,
        58,59,52,45,38,31,39,46,53,60,61,54,47,55,62,63];
    private static readonly int[] W = [181,251,237,213,181,142,98,50];
    private readonly int[] dc = new int[12], component = new int[12], table = new int[12];
    private readonly byte[] quant = new byte[256];
    private readonly int[] west = new int[96];
    private int[] north = [];
    private readonly int[] l = new int[8], r = new int[8], t0 = new int[8], b = new int[8];
    private int West => vertical[block] * 8;
    private int North => (column * 12 + horizontal[block]) * 8;
    public int Prediction { get; private set; }
    public int Horizontal { get; private set; }
    public int Vertical { get; private set; }
    public bool FullColor => blocks.Count == 3;
    public int Color => first[Math.Clamp(k - 1, 0, 63)] * 32 + previous[Math.Clamp(k - 1, 0, 63)];
    public int Fine { get; private set; }

    public int Detail()
    {
        if (Sign) return Color * 128 + Math.Clamp(Fine, -15, 15);
        int i = Math.Clamp(k - (Value ? 1 : 0), 0, 63);
        int u = Zig[i] % 8, v = Zig[i] / 8;
        if (!Value)
        {
            int a = 0, b = 0;
            for (int j = 1; j < i; j++)
            {
                if (Zig[j] % 8 == u) a = Math.Abs(current[j]);
                if (Zig[j] / 8 == v) b = Math.Abs(current[j]);
            }
            return a * 32 + b;
        }

        long q = Math.Max(1, (int)quant[table[block] + i]);
        long baseline = i == 0 ? dc[component[block]] * q * W[0] : 0;
        long x = (west[West + v] - (long)l[v] - baseline) * 256 / W[u];
        long y = (north[North + u] - (long)t0[u] - baseline) * 256 / W[v];
        int wx = (u + 1) * (u + 1), wy = (v + 1) * (v + 1);
        long mean = (x * wx + y * wy) / (wx + wy);
        long scale = 256 * q * (1 << left);
        int offset = 1 << ((last & 15) - left);
        int known = prefix - offset;
        if (known < offset / 2) known -= offset;
        int r = (int)Math.Clamp(mean * 8 / scale - known * 8, -127, 127);
        int w = (int)Math.Clamp((u > v ? x : y) * 8 / scale - known * 8, -127, 127);
        return r * 32 + w + Fine * 8192;
    }

    private static int SignedLog(long value) =>
        Math.Sign(value) * System.Numerics.BitOperations.Log2(1UL + (ulong)Math.Abs(value));
    public bool Sign => left > 0 && prefix == 1;
    public bool Value => left > 0;

    private void Predict(int i)
    {
        if ((uint)i >= 64) { Prediction = Horizontal = Vertical = Fine = 0; return; }
        int u = Zig[i] % 8, v = Zig[i] / 8;
        int q = Math.Max(1, (int)quant[table[block] + i]);
        long x = (long)west[West + v] - l[v];
        long y = (long)north[North + u] - t0[u];
        if (linked && i == 0)
        {
            long baseline = dc[component[block]] * q * (long)W[0];
            x -= baseline;
            y -= baseline;
        }
        int offset = !linked && i == 0 ? dc[component[block]] * 4 : 0;
        Horizontal = SignedLog(x / (q * 50) - offset);
        Vertical = SignedLog(y / (q * 50) - offset);
        Fine = SignedLog((x * (u + 1) + y * (v + 1)) / ((u + v + 2) * q * 50) - offset);
        int p = (int)((x * (u + 1) + y * (v + 1)) / ((u + v + 2) * q * 200));
        if (!linked && i == 0) p -= dc[component[block]];
        Prediction = Math.Sign(p) * System.Numerics.BitOperations.Log2(1u + (uint)Math.Abs(p));
    }

    private void Record(int i, int value)
    {
        if ((uint)i >= 64) return;
        if (linked) current[i] = SignedLog(value);
        if (i == 0) value = dc[component[block]] = Math.Clamp(dc[component[block]] + value, -2048, 2047);
        int u = Zig[i] % 8, v = Zig[i] / 8;
        int a = Math.Clamp(value, -2048, 2047) * quant[table[block] + i];
        l[v] += a * W[u];
        r[v] += a * W[u] * (1 - 2 * (u & 1));
        t0[u] += a * W[v];
        b[u] += a * W[v] * (1 - 2 * (v & 1));
    }

    public void Bit(int bit)
    {
        if (!Active) return;
        if (left > 0)
        {
            left--;
            prefix = prefix * 2 + bit;
            if (left != 0) return;
            int limit = 1 << (last & 15);
            int raw = prefix - limit;
            Record(k - 1, raw < limit / 2 ? raw + 1 - limit : raw);
        }
        else
        {
            node = node * 2 + bit;
            int entry = trees[Table][node];
            if (entry == 0)
            {
                if (node >= 65536) active = false;
                return;
            }
            int symbol = entry - 1;
            node = 1;
            left = symbol & 15;
            last = symbol;
            used++;
            energy += left;
            prefix = 1;
            if (k == 0 && left == 0) Record(0, 0);
            k = k == 0 ? 1 : symbol == 0 ? 64 : k + 1 + (symbol >> 4);
        }
        if (k >= 64 && left == 0)
        {
            if (bands)
            {
                if (block == 0) current.CopyTo(first, 0);
                for (int i = 0; i < 64; i++)
                    up[North * 8 + i] = east[West * 8 + i] = (byte)Math.Abs(current[i]);
            }
            r.CopyTo(west, West);
            b.CopyTo(north, North);
            Array.Clear(l); Array.Clear(r); Array.Clear(t0); Array.Clear(b);
            above[column * 12 + horizontal[block]] = side[vertical[block]] = used;
            if (block + 1 == blocks.Count && ++column == columns)
            {
                column = 0;
                Array.Clear(side);
                Array.Clear(west);
                if (bands) Array.Clear(east);
            }
            if (linked)
            {
                (previous, current) = (current, previous);
                Array.Clear(current);
            }
            prior[block] = used;
            block = (block + 1) % blocks.Count;
            k = used = last = energy = 0;
        }
        Predict(left > 0 ? k - 1 : k);
    }

    public void Byte(byte[] data, int n)
    {
        if (skip)
        {
            skip = false;
            if (data[n - 1] == 0) return;
            if (data[n - 1] is >= 0xD0 and <= 0xD7)
            {
                node = 1;
                block = k = left = used = last = energy = 0;
                Array.Clear(dc);
                Array.Clear(l); Array.Clear(r); Array.Clear(t0); Array.Clear(b);
                Predict(0);
                active = true;
            }
            else active = false;
            return;
        }
        if (blocks.Count > 0)
        {
            skip = data[n - 1] == 255;
            return;
        }
        if (attempted || n < 14 || n > 1048576 ||
            data[n - 14] != 255 || data[n - 13] != 218 || data[n - 10] != 3) return;
        attempted = true;
        active = Parse(data.AsSpan(0, n));
        if (!active) blocks.Clear();
    }

    private bool Parse(ReadOnlySpan<byte> d)
    {
        int start = d.IndexOf((ReadOnlySpan<byte>)[255,216,255]);
        if (start < 0 || start > 61) return false;
        int pos = start + 2;
        Span<byte> sampling = stackalloc byte[256];
        sampling.Clear();
        var ids = new byte[256];
        int width = 0, maxH = 1;
        while (pos + 4 <= d.Length && d[pos] == 255)
        {
            int marker = d[pos + 1], len = d[pos + 2] * 256 + d[pos + 3];
            if (len < 2 || len > d.Length - pos - 2) return false;
            var body = d.Slice(pos + 4, len - 2);
            pos += len + 2;
            if (marker == 192 && body.Length == 15)
            {
                width = body[3] * 256 + body[4];
                for (int i = 6; i < 15; i += 3)
                {
                    sampling[body[i]] = body[i + 1];
                    ids[body[i]] = (byte)(body[i + 2] & 3);
                }
            }
            if (marker == 219)
            {
                while (body.Length >= 65 && body[0] < 4)
                {
                    body.Slice(1, 64).CopyTo(quant.AsSpan(body[0] * 64));
                    body = body[65..];
                }
            }
            if (marker == 196)
            {
                while (!body.IsEmpty)
                {
                    if (body.Length < 17 || (body[0] & 0xEC) != 0) return false;
                    int slot = (body[0] >> 4) * 4 + (body[0] & 3);
                    if (trees[slot] != null) return false;
                    var tree = trees[slot] = new ushort[131072];
                    int p = 17, code = 1;
                    for (int i = 1; i <= 16; i++)
                    {
                        code *= 2;
                        for (int j = 0; j < body[i]; j++)
                        {
                            if (p >= body.Length || code >= (2 << i)) return false;
                            tree[code++] = (ushort)(1 + body[p++]);
                        }
                    }
                    body = body[p..];
                }
            }
            if (marker == 218 && pos == d.Length && len == 12)
            {
                for (int i = 1; i <= 5; i += 2)
                {
                    int t = body[i + 1], f = sampling[body[i]];
                    int h = f >> 4, count = h * (f & 15);
                    if ((t & 0xCC) != 0 || count is < 1 or > 4 ||
                        trees[t >> 4] == null || trees[4 + (t & 3)] == null) return false;
                    maxH = Math.Max(maxH, h);
                    int startBlock = blocks.Count;
                    for (int j = 0; j < count; j++)
                    {
                        horizontal[blocks.Count] = startBlock + j % h;
                        vertical[blocks.Count] = startBlock + j / h;
                        table[blocks.Count] = ids[body[i]] * 64;
                        component[blocks.Count] = i;
                        blocks.Add(t);
                    }
                }
                columns = Math.Max(1, (width + 8 * maxH - 1) / (8 * maxH));
                north = new int[columns * 96];
                if (bands) up = new byte[columns * 12 * 64];
                return true;
            }
        }
        return false;
    }
}
