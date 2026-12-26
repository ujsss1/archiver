internal sealed class CsvFieldModel : IModel
{
    private readonly int[] counts = new int[1 << 21];
    private int prefix = 1, position, rows, row, start, next;
    private uint field, previous, column;

    public int Predict()
    {
        uint key = unchecked((field + column) * 2654435761u + (uint)prefix);
        start = (int)(key & 524287) * 2;
        next = (1 << 20) + (int)((key ^ previous) & 524287) * 2;
        int n = counts[next] + counts[next + 1];
        bool usePrevious = counts[start] != 0 && counts[start + 1] != 0 &&
            n >= 5 && (counts[next] == 0 || counts[next + 1] == 0);
        int i = usePrevious ? next : start;
        long total = counts[i] + counts[i + 1];
        return (int)Math.Clamp((counts[i + 1] * 524288L + 32768) / (total * 8 + 1), 1, 65535);
    }

    public void Update(int bit)
    {
        counts[start + bit]++;
        counts[next + bit]++;
        prefix = prefix * 2 + bit;
        if (prefix < 256) return;
        byte value = (byte)prefix;
        prefix = 1;
        if (position++ < CsvColumns.HeaderBytes)
        {
            if (position >= 3 && position <= 6) rows |= value << (8 * (position - 3));
            return;
        }
        if (value != 10)
        {
            field = unchecked(field * 257 + value + 1u);
            return;
        }
        previous = unchecked(field * 2246822519u);
        field = 0;
        if (++row == rows)
        {
            column += 1009;
            row = 0;
            previous = 0;
        }
    }
}
