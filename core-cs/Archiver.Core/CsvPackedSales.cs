using System.Globalization;
using System.Text;

internal static class CsvPackedSales
{
    private const string Header =
        "id,date,city,product,qty,price,total,manager";

    private const string DateFormat = "yyyy-MM-dd HH:mm";
    private const int MaxDictionary = 4096;
    private const int MaxField = 1024;
    private const int MaxBytes = 110_000_000;
    private const int ColumnFlag = 4;
    private const int MaxColumnRows = 65536;
    private const int FlagsOffset = 7 * sizeof(int) + sizeof(long);

    public static bool HasColumns(ReadOnlySpan<byte> payload) =>
        payload.Length > FlagsOffset && (payload[FlagsOffset] & ColumnFlag) != 0;

    private static readonly CultureInfo Culture =
        CultureInfo.InvariantCulture;

    private static readonly UTF8Encoding Utf8 =
        new(false, true);

    private readonly record struct Row(
        int Gap,
        int City,
        int Product,
        int Quantity,
        int Price,
        int Manager);

    private static int Number(string value) =>
        int.Parse(value, NumberStyles.None, Culture);

    private static InvalidDataException Invalid() =>
        new("Некорректная упакованная таблица продаж");

    private static int GetIndex(
        Dictionary<string, int> dictionary,
        string value)
    {
        if (dictionary.TryGetValue(value, out var index))
        {
            return index;
        }

        if (dictionary.Count >= MaxDictionary ||
            value.Length == 0 ||
            Utf8.GetByteCount(value) > MaxField)
        {
            throw Invalid();
        }

        index = dictionary.Count;
        dictionary.Add(value, index);
        return index;
    }

    private static int GetWidth(ulong radix)
    {
        if (radix < 2 || radix > (1UL << 40))
        {
            throw Invalid();
        }

        var combinations = (UInt128)radix * radix * radix;
        return (int)UInt128.Log2(combinations - 1u) + 1;
    }

    public static byte[]? TryEncode(
        byte[] source, int maxPayloadLength, Action<string, int>? measure = null)
    {
        if (source.Length > MaxBytes ||
            maxPayloadLength <= 0 ||
            !source.AsSpan().StartsWith(
                "id,date,city,product,qty,price,total,manager"u8))
        {
            return null;
        }

        try
        {
            return Encode(source, maxPayloadLength, measure);
        }
        catch (Exception e) when (
            e is FormatException or OverflowException
            or ArgumentException or IOException
            or InvalidDataException or NotSupportedException)
        {
            return null;
        }
    }

    private static byte[]? Encode(
        byte[] source, int maxPayloadLength, Action<string, int>? measure)
    {
        var text = Utf8.GetString(source);
        using var reader = new StringReader(text);

        if (reader.ReadLine() != Header)
        {
            return null;
        }

        var crlf = text.StartsWith(
            Header + "\r\n", StringComparison.Ordinal);

        var finalNewline = text.EndsWith('\n');

        var dictionaries = Enumerable.Range(0, 4)
            .Select(_ => new Dictionary<string, int>(
                StringComparer.Ordinal))
            .ToArray();

        var rows = new List<Row>();
        var minimum = new int[MaxDictionary];
        var maximum = new int[MaxDictionary];

        Array.Fill(minimum, int.MaxValue);

        var firstId = 0;
        var step = 0;
        var firstDate = default(DateTime);
        var previousDate = default(DateTime);
        var minGap = int.MaxValue;
        var maxGap = 0;

        while (reader.ReadLine() is { } line)
        {
            if (line.Length > 8192)
            {
                return null;
            }

            var fields = line.Split(',');

            if (fields.Length != 8)
            {
                return null;
            }

            var id = Number(fields[0]);

            var date = DateTime.ParseExact(
                fields[1], DateFormat, Culture);

            var qty = Number(fields[4]);
            var price = Number(fields[5]);

            var expectedTotal =
                ((long)qty * price).ToString(Culture);

            if (fields[6] != expectedTotal)
            {
                return null;
            }

            var gap = 0;

            if (rows.Count == 0)
            {
                firstId = id;
                firstDate = date;
            }
            else
            {
                if (rows.Count == 1)
                {
                    step = checked(id - firstId);
                }

                if (id != firstId + (long)rows.Count * step)
                {
                    return null;
                }

                gap = checked((int)(
                    (date - previousDate).Ticks /
                    TimeSpan.TicksPerMinute));

                if (gap < 0)
                {
                    return null;
                }

                minGap = Math.Min(minGap, gap);
                maxGap = Math.Max(maxGap, gap);
            }

            previousDate = date;

            var city = GetIndex(dictionaries[0], fields[2]);
            var product = GetIndex(dictionaries[1], fields[3]);
            var quantity = GetIndex(dictionaries[2], fields[4]);
            var manager = GetIndex(dictionaries[3], fields[7]);

            minimum[product] = Math.Min(
                minimum[product], price);

            maximum[product] = Math.Max(
                maximum[product], price);

            rows.Add(new Row(
                gap, city, product, quantity, price, manager));
        }

        if (rows.Count < 2)
        {
            return null;
        }

        var gapRange = checked(maxGap - minGap + 1);
        var priceRange = 1;

        for (var i = 0; i < dictionaries[1].Count; i++)
        {
            priceRange = Math.Max(
                priceRange,
                checked(maximum[i] - minimum[i] + 1));
        }

        var radix = checked(
            (ulong)gapRange *
            (ulong)dictionaries[0].Count *
            (ulong)dictionaries[1].Count *
            (ulong)dictionaries[2].Count *
            (ulong)dictionaries[3].Count *
            (ulong)priceRange);

        var width = GetWidth(radix);

        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);

        writer.Write(source.Length);
        writer.Write(rows.Count);
        writer.Write(firstId);
        writer.Write(step);
        writer.Write(firstDate.Ticks);
        writer.Write(minGap);
        writer.Write(gapRange);
        writer.Write(priceRange);

        var flags = (crlf ? 1 : 0) |
                    (finalNewline ? 2 : 0);
        var groupedBytes = ((rows.Count + 2L) / 3 * width + 7) / 8;
        var columns = rows.Count <= MaxColumnRows
            ? PackColumns(rows, dictionaries[1].Count, dictionaries[3].Count, minGap, minimum, measure)
            : null;
        if (columns != null && columns.Length < groupedBytes)
            flags |= ColumnFlag;

        writer.Write(flags);
        measure?.Invoke("заголовок продаж", (int)output.Length);
        measure?.Invoke("группы по три строки", (int)groupedBytes);

        foreach (var dictionary in dictionaries)
        {
            long start = output.Length;
            writer.Write((ushort)dictionary.Count);

            foreach (var item in dictionary.OrderBy(
                pair => pair.Value))
            {
                var bytes = Utf8.GetBytes(item.Key);

                writer.Write((ushort)bytes.Length);
                writer.Write(bytes);
            }
            measure?.Invoke($"словарь {Array.IndexOf(dictionaries, dictionary)}", (int)(output.Length - start));
        }

        measure?.Invoke("минимумы цен", sizeof(int) * dictionaries[1].Count);
        for (var i = 0; i < dictionaries[1].Count; i++)
        {
            writer.Write(minimum[i]);
        }

        if (output.Length + ((flags & ColumnFlag) != 0 ? columns!.Length : groupedBytes) >= maxPayloadLength)
        {
            return null;
        }

        if ((flags & ColumnFlag) != 0)
            writer.Write(columns!);
        else
            WriteGroups(writer, rows, dictionaries, minGap, priceRange, minimum, width, radix);

        var packed = output.ToArray();
        var restored = Decode(packed, 0, Archiver.ArchiveCodec.DecompressionBudgetBytes - packed.Length);
        return restored.AsSpan().SequenceEqual(source) ? packed : null;
    }

    private static void WriteGroups(BinaryWriter writer, List<Row> rows,
        Dictionary<string, int>[] dictionaries, int minGap, int priceRange, int[] minimum,
        int width, ulong radix)
    {
        UInt128 buffer = 0;
        var available = 0;
        for (var start = 0; start < rows.Count; start += 3)
        {
            UInt128 group = 0;

            var end = Math.Min(start + 3, rows.Count);

            for (var i = end - 1; i >= start; i--)
            {
                var row = rows[i];

                ulong code = i == 0
                    ? 0UL
                    : (ulong)(row.Gap - minGap);

                code = code * (ulong)dictionaries[0].Count
                    + (ulong)row.City;

                code = code * (ulong)dictionaries[1].Count
                    + (ulong)row.Product;

                code = code * (ulong)dictionaries[2].Count
                    + (ulong)row.Quantity;

                code = code * (ulong)dictionaries[3].Count
                    + (ulong)row.Manager;

                code = code * (ulong)priceRange
                    + (ulong)(row.Price - minimum[row.Product]);

                group = group * radix + code;
            }

            buffer |= group << available;
            available += width;

            while (available >= 8)
            {
                writer.Write((byte)(buffer & 255u));
                buffer >>= 8;
                available -= 8;
            }

        }

        if (available > 0)
        {
            writer.Write((byte)buffer);
        }

    }

    // У каждого товара свой разброс цен. Внутри товара сохраняем порядок строк.
    // Пары город/менеджер кодируем через список реально встретившихся сочетаний.
    private static byte[] PackColumns(List<Row> rows, int products, int managers,
        int minGap, int[] minimum, Action<string, int>? measure)
    {
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        var prices = Enumerable.Range(0, products).Select(_ => new List<uint>()).ToArray();
        var pairs = new Dictionary<uint, uint>();
        var ids = new uint[rows.Count];
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            prices[row.Product].Add((uint)(row.Price - minimum[row.Product]));
            uint key = (uint)(row.City * managers + row.Manager);
            if (!pairs.TryGetValue(key, out uint id))
            {
                id = (uint)pairs.Count;
                pairs.Add(key, id);
            }
            ids[i] = id;
        }
        long start = 0;
        void Record(string name)
        {
            measure?.Invoke(name, (int)(output.Length - start));
            start = output.Length;
        }
        CsvIntegerColumn.Write(writer, rows.Skip(1).Select(r => (uint)(r.Gap - minGap)).ToArray());
        Record("время");
        CsvIntegerColumn.Write(writer, rows.Select(r => (uint)r.Product).ToArray());
        Record("товар");
        CsvIntegerColumn.Write(writer, rows.Select(r => (uint)r.Quantity).ToArray());
        Record("количество");
        writer.Write(pairs.Count);
        CsvIntegerColumn.Write(writer, pairs.OrderBy(p => p.Value).Select(p => p.Key).ToArray());
        Record("словарь пар");
        CsvIntegerColumn.Write(writer, ids);
        Record("город и менеджер");
        foreach (var list in prices)
            CsvIntegerColumn.Write(writer, list.ToArray());
        Record("остатки цен");
        return output.ToArray();
    }

    private static Row[] ReadColumns(BinaryReader reader, int count, string[][] dictionaries,
        int gapRange, int priceRange)
    {
        if (count > MaxColumnRows) throw Invalid();
        uint[] ReadValues(int size, int range)
        {
            if (size <= 0 || size > count) throw Invalid();
            var values = new uint[size];
            CsvIntegerColumn.Read(reader, values, allowCycles: true);
            foreach (var value in values)
                if (value >= range) throw Invalid();
            return values;
        }

        int managers = dictionaries[3].Length;
        var gaps = ReadValues(count - 1, gapRange);
        var products = ReadValues(count, dictionaries[1].Length);
        var quantities = ReadValues(count, dictionaries[2].Length);
        var pairs = ReadValues(reader.ReadInt32(), dictionaries[0].Length * managers);
        var ids = ReadValues(count, pairs.Length);
        var positions = new int[dictionaries[1].Length];
        foreach (var product in products) positions[product]++;
        var prices = positions.Select(n => ReadValues(n, priceRange)).ToArray();
        Array.Clear(positions);
        var result = new Row[count];
        for (int i = 0; i < count; i++)
        {
            int pair = (int)pairs[ids[i]];
            int product = (int)products[i];
            int priceOffset = (int)prices[product][positions[product]++];
            result[i] = new Row(i == 0 ? 0 : (int)gaps[i - 1], pair / managers,
                product, (int)quantities[i], priceOffset, pair % managers);
        }
        return result;
    }

    private static int Take(ref ulong code, int range)
    {
        var value = (int)(code % (ulong)range);
        code /= (ulong)range;
        return value;
    }

    public static byte[] Decode(
        byte[] archive, int offset, long budget)
    {
        using var input = new MemoryStream(
            archive, offset, archive.Length - offset);

        using var reader = new BinaryReader(input);

        var length = reader.ReadInt32();
        byte[] tail = [];
        if (length is >= -8192 and < 0)
        {
            tail = reader.ReadBytes(-length);
            length = reader.ReadInt32();
            budget -= tail.Length * 2L;
        }
        var count = reader.ReadInt32();
        var firstId = reader.ReadInt32();
        var step = reader.ReadInt32();
        var date = new DateTime(reader.ReadInt64());
        var minGap = reader.ReadInt32();
        var gapRange = reader.ReadInt32();
        var priceRange = reader.ReadInt32();
        var flags = reader.ReadInt32();

        if (length <= 0 || length > MaxBytes - tail.Length ||
            count < 2 || count > length / 30 ||
            firstId < 0 || minGap < 0 ||
            gapRange < 1 || priceRange < 1 ||
            (flags & ~(3 | ColumnFlag)) != 0 ||
            date.Ticks % TimeSpan.TicksPerMinute != 0 ||
            length + (64L << 20) > budget)
        {
            throw Invalid();
        }

        var dictionaries = new string[4][];

        for (var d = 0; d < dictionaries.Length; d++)
        {
            var size = reader.ReadUInt16();

            if (size == 0 || size > MaxDictionary)
            {
                throw Invalid();
            }

            dictionaries[d] = new string[size];

            for (var i = 0; i < size; i++)
            {
                var fieldLength = reader.ReadUInt16();

                if (fieldLength == 0 ||
                    fieldLength > MaxField ||
                    fieldLength > input.Length - input.Position)
                {
                    throw Invalid();
                }

                var bytes = reader.ReadBytes(fieldLength);
                var value = Utf8.GetString(bytes);

                if (value.Contains(',') ||
                    value.Contains('\r') ||
                    value.Contains('\n'))
                {
                    throw Invalid();
                }

                dictionaries[d][i] = value;
            }
        }

        var minimum = new int[dictionaries[1].Length];

        for (var i = 0; i < minimum.Length; i++)
        {
            minimum[i] = reader.ReadInt32();

            if (minimum[i] < 0)
            {
                throw Invalid();
            }
        }

        var radix = checked(
            (ulong)gapRange *
            (ulong)dictionaries[0].Length *
            (ulong)dictionaries[1].Length *
            (ulong)dictionaries[2].Length *
            (ulong)dictionaries[3].Length *
            (ulong)priceRange);

        var width = GetWidth(radix);

        var expectedBytes =
            (((count + 2L) / 3) * width + 7) / 8;

        var columns = (flags & ColumnFlag) != 0
            ? ReadColumns(reader, count, dictionaries, gapRange, priceRange)
            : null;
        if (columns is null && input.Length - input.Position != expectedBytes)
        {
            throw Invalid();
        }

        var newline = (flags & 1) != 0 ? "\r\n" : "\n";
        var finalNewline = (flags & 2) != 0;

        var result = new byte[length + tail.Length];

        using var output = new MemoryStream(
            result, writable: true);

        using var writer = new StreamWriter(
            output, Utf8, 4096, leaveOpen: true);

        writer.Write(Header);
        writer.Write(newline);

        UInt128 buffer = 0;
        UInt128 group = 0;
        var available = 0;
        var mask = ((UInt128)1 << width) - 1u;

        for (var i = 0; i < count; i++)
        {
            if (columns is null && i % 3 == 0)
            {
                if (group != 0)
                {
                    throw Invalid();
                }

                while (available < width)
                {
                    buffer |=
                        (UInt128)reader.ReadByte() << available;

                    available += 8;
                }

                group = buffer & mask;
                buffer >>= width;
                available -= width;
            }

            int priceOffset, manager, quantity, product, city, gap;
            if (columns != null)
            {
                (gap, city, product, quantity, priceOffset, manager) = columns[i];
            }
            else
            {
                var code = (ulong)(group % radix);
                group /= radix;
                priceOffset = Take(ref code, priceRange);
                manager = Take(ref code, dictionaries[3].Length);
                quantity = Take(ref code, dictionaries[2].Length);
                product = Take(ref code, dictionaries[1].Length);
                city = Take(ref code, dictionaries[0].Length);
                gap = Take(ref code, gapRange);
                if (code != 0 || (i == 0 && gap != 0)) throw Invalid();
            }

            if (i > 0)
            {
                var minutes = checked(minGap + gap);

                date = date.AddTicks(
                    checked((long)minutes *
                        TimeSpan.TicksPerMinute));
            }

            var id = checked(
                (int)(firstId + (long)i * step));

            if (id < 0)
            {
                throw Invalid();
            }

            var price = checked(
                minimum[product] + priceOffset);

            var qty = Number(dictionaries[2][quantity]);
            var total = (long)qty * price;

            writer.Write(id.ToString(Culture));
            writer.Write(',');
            writer.Write(date.ToString(DateFormat, Culture));
            writer.Write(',');
            writer.Write(dictionaries[0][city]);
            writer.Write(',');
            writer.Write(dictionaries[1][product]);
            writer.Write(',');
            writer.Write(dictionaries[2][quantity]);
            writer.Write(',');
            writer.Write(price.ToString(Culture));
            writer.Write(',');
            writer.Write(total.ToString(Culture));
            writer.Write(',');
            writer.Write(dictionaries[3][manager]);

            if (i + 1 < count || finalNewline)
            {
                writer.Write(newline);
            }
        }

        writer.Flush();

        if (group != 0 || buffer != 0 ||
            input.Position != input.Length ||
            output.Position != length)
        {
            throw Invalid();
        }

        tail.CopyTo(result, length);
        return result;
    }
}
