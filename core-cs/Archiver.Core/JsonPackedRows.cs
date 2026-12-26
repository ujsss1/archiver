// В массивах однотипных объектов оставляем ключ и значение в одном поле.
// Нулевой маркер отличает упаковку от обычного потока с ненулевым числом блоков.
internal static class JsonPackedRows
{
    private const int MaxBytes = 1024 * 1024;

    public static byte[]? TryEncode(byte[] data, int limit)
    {
        int first = Array.IndexOf(data, (byte)'{');
        int last = Array.LastIndexOf(data, (byte)'}');
        int suffix = data.Length - last - 1;
        int overhead = 3 + first + suffix;
        if (first < 0 || last <= first || first > 255 || suffix > 255 ||
            data.Length > MaxBytes || limit <= overhead) return null;

        // Запятая между объектами относится к следующей строке.
        // У первой строки добавляем такую же запятую для выравнивания полей.
        byte[] rows = [(byte)',', .. data.AsSpan(first, last - first + 1)];
        SwapLineEnds(rows);
        var columns = CsvColumns.TryEncode(rows);
        if (columns is null) return null;
        var packed = CsvPackedIntegers.TryEncode(columns, limit - overhead, out _, allowDictionary: true);
        if (packed is null || packed.Length + overhead >= limit) return null;

        byte[] result = [0, (byte)first, (byte)suffix, .. data.AsSpan(0, first),
            .. data.AsSpan(last + 1), .. packed];
        try
        {
            return Decode(result, 0).AsSpan().SequenceEqual(data) ? result : null;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    public static byte[] Decode(byte[] archive, int offset)
    {
        var source = archive.AsSpan(offset);
        if (source.Length < 3) throw new InvalidDataException("Обрезан заголовок JSON");
        int first = source[1], suffix = source[2];
        int start = 3 + first + suffix;
        if (start >= source.Length) throw new InvalidDataException("Обрезано тело JSON");
        var rows = CsvPackedIntegers.Decode(archive, offset + start, 32L << 20, allowCycles: true);
        if (rows.Length < 3 || rows[0] != ',' || rows[^1] != '\n' ||
            rows.Length - 1 + first + suffix > MaxBytes)
            throw new InvalidDataException("Неверные строки JSON");
        SwapLineEnds(rows);
        return [.. source.Slice(3, first), .. rows.AsSpan(1), .. source.Slice(3 + first, suffix)];
    }

    private static void SwapLineEnds(Span<byte> rows)
    {
        for (int i = 0; i < rows.Length; i++)
            rows[i] = rows[i] switch { 10 => 125, 125 => 10, _ => rows[i] };
    }
}
