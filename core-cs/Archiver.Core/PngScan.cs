// Модель видит только уже прочитанные биты. Ошибка разбора отключает подсказки.
internal sealed class PngScan
{
    private static readonly int[] Order = [16,17,18,0,8,7,9,6,10,5,11,4,12,3,13,2,14,1,15];
    private readonly int[] lens = new int[320], codes = new int[19];
    private readonly int[] literals = new int[65536], distances = new int[65536];
    // 0 поиск IDAT, 1–5 таблицы DEFLATE, 6–7 литерал или длина, 8–9 расстояние.
    private int state, need = 3, pos, value, node = 1, nl, nd, nc, index, repeat;
    private ulong window;
    private int octet, bits, skip, blocks;
    private long left;
    private bool inData;
    private bool final;
    public int Last { get; private set; }
    public int Prior { get; private set; }
    public int Len { get; private set; }
    public int Dist { get; private set; }
    public int Key => state >= 6 && skip == 0 && left > 0 ? (state << 16) + (state is 6 or 8 ? node : pos + need * 16) : 0;

    private static bool Build(int[] tree, ReadOnlySpan<int> lengths)
    {
        Span<int> counts = stackalloc int[16], next = stackalloc int[16];
        counts.Clear();
        foreach (int n in lengths) if (n > 0) counts[n]++;
        int code = 0;
        for (int n = 1; n <= 15; n++)
        {
            code = (code + counts[n - 1]) << 1;
            if (code + counts[n] > 1 << n) return false;
            next[n] = code;
        }
        Array.Clear(tree);
        for (int i = 0; i < lengths.Length; i++)
            if (lengths[i] > 0) tree[(1 << lengths[i]) + next[lengths[i]]++] = i + 1;
        return true;
    }

    private void Set(int s, int n = 0)
    {
        state = s;
        need = n;
        pos = value = 0;
        node = 1;
    }

    public void Bit(int bit)
    {
        if (state < 0) return;
        // Пропускаем заголовок zlib и CRC между частями IDAT.
        if (left == 0 || skip > 0)
        {
            octet |= bit << bits;
            if (++bits != 8) return;
            window = (window << 8) | (uint)octet;
            octet = bits = 0;
            if (skip > 0) { skip--; return; }
            if ((uint)window == 0x49444154)
            {
                left = (long)(window >> 32) * 8;
                if (!inData)
                {
                    if (left < 16) { state = -1; return; }
                    inData = true;
                    skip = 2;
                    left -= 16;
                    Set(1, 3);
                }
            }
            return;
        }
        if (--left == 0) skip = 4;
        if (state is 4 or 6 or 8)
        {
            node = node * 2 + bit;
            if (node >= 65536) { state = -1; return; }
            int symbol = (state == 8 ? distances : literals)[node] - 1;
            if (symbol < 0) return;
            if (state == 4)
            {
                if (symbol < 16) { lens[index++] = symbol; Next(); }
                else { repeat = symbol; Set(5, symbol == 16 ? 2 : symbol == 17 ? 3 : 7); }
            }
            else if (state == 6)
            {
                Prior = Last;
                Last = symbol;
                if (symbol == 256) Set(final ? -1 : 1, 3);
                else if (symbol < 256) Set(6);
                else
                {
                    Len = symbol - 256;
                    int extra = symbol == 285 ? 0 : (symbol - 261) / 4;
                    if (extra > 0) Set(7, extra); else Set(8);
                }
            }
            else
            {
                Dist = symbol;
                int extra = symbol / 2 - 1;
                if (extra > 0) Set(9, extra); else Set(6);
            }
            return;
        }
        value |= bit << pos;
        if (++pos != need) return;
        switch (state)
        {
            case 1:
                if (++blocks > 512) { state = -1; return; }
                final = (value & 1) != 0;
                Set(value >> 1 == 2 ? 2 : -1, 14);
                break;
            case 2:
                nl = 257 + (value & 31);
                nd = 1 + ((value >> 5) & 31);
                nc = 4 + (value >> 10);
                index = 0;
                Array.Clear(codes);
                Set(3, 3);
                break;
            case 3:
                codes[Order[index++]] = value;
                if (index < nc) Set(3, 3);
                else { index = 0; Set(Build(literals, codes) ? 4 : -1); }
                break;
            case 5:
                int count = value + (repeat == 18 ? 11 : 3);
                if (index + count > nl + nd || (repeat == 16 && index == 0)) { state = -1; break; }
                Array.Fill(lens, repeat == 16 ? lens[index - 1] : 0, index, count);
                index += count;
                Next();
                break;
            case 7: Set(8); break;
            case 9: Set(6); break;
        }
    }

    private void Next()
    {
        if (index < nl + nd) Set(4);
        else Set(Build(literals, lens.AsSpan(0, nl)) && Build(distances, lens.AsSpan(nl, nd)) ? 6 : -1);
    }
}
