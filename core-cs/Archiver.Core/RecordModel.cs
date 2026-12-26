internal sealed class RecordModel(int length, ulong raw, byte[]? ranges = null) : IModel
{
    private const int Header = 9;
    private readonly int[] counts = new int[512];
    private readonly byte[] history = new byte[128];
    private int column = -1;
    private int prefix = 1, position, rows, left, index, period;

    public int Predict()
    {
        if (ranges != null && position >= Header)
        {
            if (column >= 64) return 32768;
            if (((raw >> column) & 1) != 0)
            {
                if (index < 2) return 32768;
                int shift = 7 - System.Numerics.BitOperations.Log2((uint)prefix);
                int start = (prefix << (shift + 1)) - 256;
                int low = Math.Max(start, (int)ranges[column * 2]);
                int high = Math.Min(start + (2 << shift), ranges[column * 2 + 1] + 1);
                int ones = high - Math.Max(low, start + (1 << shift));
                return high <= low ? 32768 : Math.Clamp(ones * 65536 / (high - low), 1, 65535);
            }
        }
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
        if (ranges != null && index == 8 && history.AsSpan(2, 5).SequenceEqual(history.AsSpan(3, 5)))
            period = 1;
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
