using System.Buffers.Text;
using System.Text;

// Повторяющиеся строки храним как буквальные шаблоны с пропусками вместо чисел.
// Нулевые байты разрешены в префиксе и хвосте, внутри шаблона ноль обозначает пропуск.
internal static class TemplateRows
{
    private const int MaxLength = 4 << 20;
    private const byte Date = 254;
    private const int MaxFields = 64;
    private const int MaxTemplates = 512;
    private const int MaxRow = 4096;
    private const byte Clock = 255;

    public static byte[]? TryEncode(byte[] data, byte separator, int limit)
    {
        if (data.Length is < 128 or > MaxLength) return null;
        int end = Array.LastIndexOf(data, separator) + 1;
        if (end == 0 || data.Length - end > MaxRow) return null;
        int start = 0;
        var best = Encode(data, separator, start, end, limit);
        if (best == null && end > 16)
        {
            start = 16;
            best = Encode(data, separator, start, end, limit);
        }
        if (separator == '}' && data.AsSpan().Contains((byte)'-'))
        {
            int bound = best?.Length ?? limit;
            var dated = Encode(data, separator, start, end, bound, true);
            if (dated != null && dated.Length < bound) best = dated;
        }
        if (best == null && separator == '\n')
        {
            int header = Array.IndexOf(data, separator, 16) + 1;
            if (header > 0 && header < end && header < MaxRow)
                best = Encode(data, separator, header, end, limit);
        }
        return best;
    }

    private static byte[]? Encode(byte[] data, byte separator, int start, int end, int limit, bool dates = false)
    {
        var rest = data.AsSpan(start, end - start);
        int rows = rest.Count(separator);
        if (rows is < 8 or > 131072 || rest.Contains((byte)0)) return null;
        var ids = new uint[rows];
        var templates = new Dictionary<string, uint>(StringComparer.Ordinal);
        var pattern = new byte[MaxRow];
        var columns = new List<uint[]>();
        var widths = new int[MaxFields];
        var padded = new bool[MaxFields];
        int templateBytes = 0;
        for (int row = 0; row < rows; row++)
        {
            int size = rest.IndexOf(separator) + 1;
            if (size > MaxRow) return null;
            var line = rest[..size];
            rest = rest[size..];
            int n = 0, col = 0;
            for (int i = 0; i < line.Length;)
            {
                if (!Digit(line[i]))
                {
                    pattern[n++] = line[i++];
                    continue;
                }
                if (col >= MaxFields || (row > 0 && col >= columns.Count)) return null;
                if (row == 0)
                {
                    if ((long)(col + 1) * rows > data.Length) return null;
                    columns.Add(new uint[rows]);
                }
                int begin = i;
                int width;
                uint number;
                if (dates && TryDate(line[i..], out number))
                {
                    width = Date;
                    i += 10;
                }
                else if (TryClock(line[i..], out number))
                {
                    width = Clock;
                    i += 8;
                }
                else
                {
                    while (i < line.Length && Digit(line[i])) i++;
                    width = i - begin;
                    if (width > 10 || !Utf8Parser.TryParse(line[begin..i], out number, out int used) ||
                        used != width) return null;
                    padded[col] |= width > 1 && line[begin] == '0';
                }
                if (row == 0) widths[col] = width;
                if (widths[col] != width)
                {
                    if (width >= Date || widths[col] >= Date) return null;
                    widths[col] = 0;
                }
                if (padded[col] && widths[col] == 0) return null;
                columns[col++][row] = number;
                pattern[n++] = 0;
            }
            if (col == 0 || col != columns.Count) return null;
            string key = Encoding.Latin1.GetString(pattern, 0, n);
            if (!templates.TryGetValue(key, out uint id))
            {
                if (templates.Count == MaxTemplates) return null;
                templateBytes += n;
                if (templateBytes > 4L * limit) return null;
                id = (uint)templates.Count;
                templates.Add(key, id);
            }
            ids[row] = id;
        }
        if (dates && !widths.Contains((int)Date)) return null;
        if (templates.Count * 2 > rows) return null;
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write((ushort)0);
        writer.Write7BitEncodedInt(data.Length);
        writer.Write7BitEncodedInt(start);
        writer.Write(data.AsSpan(0, start));
        writer.Write7BitEncodedInt(data.Length - end);
        writer.Write(data.AsSpan(end));
        writer.Write7BitEncodedInt(rows);
        writer.Write((byte)columns.Count);
        writer.Write7BitEncodedInt(templates.Count);
        // Между шаблонами часто различаются лишь несколько байтов.
        // Копируем общий префикс и суффикс наиболее похожего предыдущего шаблона.
        var keys = templates.OrderBy(p => p.Value).Select(p => p.Key).ToArray();
        for (int i = 0; i < keys.Length; i++)
        {
            string key = keys[i];
            int basis = 0, left = 0, right = 0;
            for (int j = Math.Max(0, i - 32); j < i; j++)
            {
                int a = 0, b = 0, size = Math.Min(key.Length, keys[j].Length);
                while (a < size && key[a] == keys[j][a]) a++;
                while (b < size - a && key[^(b + 1)] == keys[j][^(b + 1)]) b++;
                if (a + b > left + right) (basis, left, right) = (j, a, b);
            }
            writer.Write7BitEncodedInt(basis);
            writer.Write7BitEncodedInt(left);
            writer.Write7BitEncodedInt(right);
            writer.Write7BitEncodedInt(key.Length - left - right);
            writer.Write(Encoding.Latin1.GetBytes(key[left..(key.Length - right)]));
        }
        // Первая строка может включать начало массива, остальные образуют цикл.
        if (keys.Length > 1) CsvIntegerColumn.Write(writer, ids.AsSpan(1));
        for (int col = 0; col < columns.Count; col++)
        {
            writer.Write((byte)widths[col]);
            CsvIntegerColumn.Write(writer, columns[col]);
            if (output.Length >= limit) return null;
        }
        var payload = output.ToArray();
        return Decode(payload, 0).AsSpan().SequenceEqual(data) ? payload : null;
    }

    private static bool Digit(byte b) => b is >= 48 and <= 57;
    private static int Pair(ReadOnlySpan<byte> s) => 10 * (s[0] - 48) + s[1] - 48;

    private static bool TryDate(ReadOnlySpan<byte> s, out uint day)
    {
        day = 0;
        if (s.Length < 10 || s[4] != '-' || s[7] != '-' ||
            (s.Length > 10 && Digit(s[10]))) return false;
        for (int i = 0; i < 10; i++)
            if (i != 4 && i != 7 && !Digit(s[i])) return false;
        int y = Pair(s) * 100 + Pair(s[2..]), m = Pair(s[5..]), d = Pair(s[8..]);
        if (y == 0 || m is < 1 or > 12 || d < 1 || d > DateTime.DaysInMonth(y, m)) return false;
        day = (uint)new DateOnly(y, m, d).DayNumber;
        return true;
    }

    private static bool TryClock(ReadOnlySpan<byte> s, out uint seconds)
    {
        seconds = 0;
        if (s.Length < 8 || s[2] != ':' || s[5] != ':' || !Digit(s[1]) ||
            !Digit(s[3]) || !Digit(s[4]) || !Digit(s[6]) || !Digit(s[7])) return false;
        int h = Pair(s), m = Pair(s[3..]), sec = Pair(s[6..]);
        if (h >= 24 || m >= 60 || sec >= 60) return false;
        seconds = (uint)(h * 3600 + m * 60 + sec);
        return true;
    }

    public static byte[] Decode(byte[] archive, int offset)
    {
        using var input = new MemoryStream(archive, offset + 2, archive.Length - offset - 2);
        using var reader = new BinaryReader(input);
        int length = reader.Read7BitEncodedInt();
        if (length is < 128 or > MaxLength) throw Invalid();
        var result = new byte[length];
        int pos = reader.Read7BitEncodedInt();
        if (pos < 0 || pos > Math.Min(length, MaxRow)) throw Invalid();
        input.ReadExactly(result.AsSpan(0, pos));
        int tail = reader.Read7BitEncodedInt();
        if (tail < 0 || tail > Math.Min(length - pos, MaxRow)) throw Invalid();
        int end = length - tail;
        input.ReadExactly(result.AsSpan(end));
        int rows = reader.Read7BitEncodedInt();
        int fields = reader.ReadByte();
        int count = reader.Read7BitEncodedInt();
        if (rows is < 8 or > 131072 || fields is < 1 or > MaxFields ||
            fields * rows > end - pos || count is < 1 or > MaxTemplates || count > rows) throw Invalid();
        var templates = new byte[count][];
        for (int i = 0; i < count; i++)
        {
            int basis = reader.Read7BitEncodedInt();
            int left = reader.Read7BitEncodedInt(), right = reader.Read7BitEncodedInt();
            int middle = reader.Read7BitEncodedInt();
            if (basis < 0 || basis > Math.Max(0, i - 1) || left < 0 || right < 0 ||
                middle < 0 || (long)left + middle + right > MaxRow) throw Invalid();
            byte[] copy = i == 0 ? [] : templates[basis];
            if (left + right > copy.Length) throw Invalid();
            byte[] pattern = new byte[left + middle + right];
            copy.AsSpan(0, left).CopyTo(pattern);
            input.ReadExactly(pattern.AsSpan(left, middle));
            copy.AsSpan(copy.Length - right).CopyTo(pattern.AsSpan(left + middle));
            if (pattern.AsSpan().Count((byte)0) != fields) throw Invalid();
            templates[i] = pattern;
        }
        var ids = new uint[rows];
        if (count > 1) CsvIntegerColumn.Read(reader, ids.AsSpan(1), true);
        var widths = new byte[fields];
        var columns = new uint[fields][];
        for (int col = 0; col < fields; col++)
        {
            widths[col] = reader.ReadByte();
            if (widths[col] > 10 && widths[col] < Date) throw Invalid();
            columns[col] = new uint[rows];
            CsvIntegerColumn.Read(reader, columns[col], true);
        }
        if (input.Position != input.Length) throw Invalid();
        for (int row = 0; row < rows; row++)
        {
            if (ids[row] >= count) throw Invalid();
            int col = 0;
            foreach (byte value in templates[ids[row]])
            {
                if (pos >= end) throw Invalid();
                if (value != 0) result[pos++] = value;
                else
                {
                    pos += Format(columns[col][row], widths[col], result.AsSpan(pos, end - pos));
                    col++;
                }
            }
        }
        if (pos != end) throw Invalid();
        return result;
    }

    private static int Format(uint value, byte width, Span<byte> target)
    {
        if (width == Date)
        {
            if (target.Length < 10 || value > DateOnly.MaxValue.DayNumber) throw Invalid();
            var date = DateOnly.FromDayNumber((int)value);
            if (!date.TryFormat(target, out int n, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
                || n != 10) throw Invalid();
            return n;
        }
        if (width == Clock)
        {
            if (target.Length < 8 || value >= 86400) throw Invalid();
            int seconds = (int)value;
            for (int i = 6; i >= 0; i -= 3)
            {
                target[i] = (byte)(48 + seconds % 60 / 10);
                target[i + 1] = (byte)(48 + seconds % 10);
                seconds /= 60;
            }
            target[2] = target[5] = (byte)':';
            return 8;
        }
        if (!Utf8Formatter.TryFormat(value, target, out int written,
            new System.Buffers.StandardFormat('D', width)) || (width != 0 && written != width)) throw Invalid();
        return written;
    }

    private static InvalidDataException Invalid() => new("Некорректная таблица шаблонов");
}
