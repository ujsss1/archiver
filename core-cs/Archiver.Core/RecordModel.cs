internal sealed class RecordModel(int length, ulong raw) : IModel
{
    private const int Header = 9;
    private readonly int[] counts = new int[512];
    private readonly byte[] history = new byte[128];
    private int column = -1;
    private int prefix = 1, position, rows, left, index, period;

    public int Predict()
    {
        if (position < Header || column >= 64 || ((raw >> column) & 1) != 0) return 32768;
        if (period != 0)
        {
            int shift = 7 - System.Numerics.BitOperations.Log2((uint)prefix);
            int expected = (256 + history[(index - period) & 127]) >> shift;
            if ((expected >> 1) == prefix) return (expected & 1) == 1 ? 65535 : 1;
        }
        int i = prefix * 2;
        long n = counts[i] + counts[i + 1];
        return (int)Math.Clamp((counts[i + 1] * 524288L + 32768) / (8 * n + 1), 1, 65535);
    }

    public void Update(int bit)
    {
        counts[prefix * 2 + bit]++;
        prefix = prefix * 2 + bit;
        if (prefix < 256) return;
        if (position == 0) rows = (length - Header) / Math.Max(1, prefix & 127);
        if (period != 0 && history[(index - period) & 127] != (byte)prefix) period = 0;
        history[index++ & 127] = (byte)prefix;
        if (index == 128)
        {
            for (int p = 1; p <= 40; p++)
            {
                if (!history.AsSpan(8, 120 - p).SequenceEqual(history.AsSpan(8 + p))) continue;
                period = p;
                break;
            }
        }
        prefix = 1;
        if (++position == Header || (position > Header && --left == 0))
        {
            Array.Clear(counts);
            index = period = 0;
            column++;
            left = rows;
        }
    }
}
