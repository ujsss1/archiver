using System.Buffers.Binary;
using System.Buffers.Text;

internal static class CsvDerivedTotal
{
    // [длина исходных столбцов, 4 байта][индексы total, qty, price][флаги][оставшиеся столбцы]
    private const int MetadataBytes = 8;
    private const byte CarriageReturnFlag = 1;
    private const byte DeltasFlag = 2;

    public static byte[]? TryRemove(byte[] original, byte[] encoded)
    {
        ReadOnlySpan<byte> source = original;
        var lineEnd = source.IndexOf((byte)'\n');
        if (lineEnd < 0)
        {
            return null;
        }

        var header = TrimCr(source[..lineEnd]);
        var separator = encoded[0];
        var quantity = FindColumn(header, separator, "qty"u8);
        var price = FindColumn(header, separator, "price"u8);
        var total = FindColumn(header, separator, "total"u8);
        if (quantity < 0 || price < 0 || total < 0 ||
            !TryReadOffsets(encoded, out var rows, out var offsets) ||
            Math.Max(total, Math.Max(quantity, price)) >= offsets.Length - 1)
        {
            return null;
        }

        var quantityData = DataFields(encoded, offsets, quantity);
        var priceData = DataFields(encoded, offsets, price);
        ReadOnlySpan<byte> totalData = encoded.AsSpan(offsets[total], offsets[total + 1] - offsets[total]);
        var hasCr = ReadField(ref totalData).EndsWith("\r"u8);
        Span<byte> expected = stackalloc byte[20];

        for (var row = 1; row < rows; row++)
        {
            var field = ReadField(ref totalData);
            if (!TryProduct(ReadField(ref quantityData), ReadField(ref priceData), out var product) ||
                !Utf8Formatter.TryFormat(product, expected, out var written) ||
                hasCr != field.EndsWith("\r"u8) || !TrimCr(field).SequenceEqual(expected[..written]))
            {
                return null;
            }
        }

        var removedBytes = offsets[total + 1] - offsets[total];
        if (removedBytes <= MetadataBytes)
        {
            return null;
        }

        var result = new byte[encoded.Length - removedBytes + MetadataBytes];
        BinaryPrimitives.WriteInt32LittleEndian(result, encoded.Length);
        result[4] = (byte)total;
        result[5] = (byte)(quantity > total ? quantity - 1 : quantity);
        result[6] = (byte)(price > total ? price - 1 : price);
        result[7] = hasCr ? CarriageReturnFlag : (byte)0;
        var reduced = result.AsSpan(MetadataBytes);
        encoded.AsSpan(0, offsets[total]).CopyTo(reduced);
        encoded.AsSpan(offsets[total + 1]).CopyTo(reduced[offsets[total]..]);
        BinaryPrimitives.WriteInt32LittleEndian(reduced[6..], offsets.Length - 2);
        return result;
    }

    public static byte[]? TryEncodeDeltas(byte[] data)
    {
        var result = (byte[])data.Clone();
        var reduced = result.AsSpan(MetadataBytes);
        var rows = BinaryPrimitives.ReadInt32LittleEndian(reduced[2..]);
        var columns = BinaryPrimitives.ReadInt32LittleEndian(reduced[6..]);

        if (!CsvNumericDelta.Transform(reduced[CsvColumns.HeaderBytes..], rows, columns, encode: true))
        {
            return null;
        }

        result[7] |= DeltasFlag;
        return result;
    }

    public static byte[] Decode(byte[] data, long budget)
    {
        if (data.Length < MetadataBytes + CsvColumns.HeaderBytes)
        {
            throw new InvalidDataException("Параметры вычисляемого столбца обрезаны");
        }

        var originalLength = BinaryPrimitives.ReadInt32LittleEndian(data);
        var total = data[4];
        var quantity = data[5];
        var price = data[6];
        var flags = data[7];
        var reduced = data.AsSpan(MetadataBytes);
        if (originalLength <= reduced.Length || (flags & ~(CarriageReturnFlag | DeltasFlag)) != 0 ||
            !TryReadOffsets(reduced, out var rows, out var offsets))
        {
            throw new InvalidDataException("Некорректный заголовок вычисляемого столбца");
        }

        var columns = offsets.Length - 1;
        var remainingBudget = budget - data.Length;
        if (total > columns || quantity >= columns || price >= columns || quantity == price ||
            2L * originalLength + ((long)rows * (columns + 1) + 1) * sizeof(int) > remainingBudget)
        {
            throw new InvalidDataException("Некорректные размеры вычисляемого столбца");
        }

        if ((flags & DeltasFlag) != 0 &&
            !CsvNumericDelta.Transform(reduced[CsvColumns.HeaderBytes..], rows, columns, encode: false))
        {
            throw new InvalidDataException("В таблице не найдены числовые дельты");
        }

        var restored = new byte[originalLength];
        var insert = offsets[total];
        var insertLength = originalLength - reduced.Length;
        reduced[..insert].CopyTo(restored);
        reduced[insert..].CopyTo(restored.AsSpan(insert + insertLength));
        BinaryPrimitives.WriteInt32LittleEndian(restored.AsSpan(6), columns + 1);

        var destination = restored.AsSpan(insert, insertLength);
        var hasCr = (flags & CarriageReturnFlag) != 0;
        ReadOnlySpan<byte> header = hasCr ? "total\r\n"u8 : "total\n"u8;
        if (destination.Length < header.Length)
        {
            throw new InvalidDataException("Вычисляемый столбец короче заголовка");
        }

        header.CopyTo(destination);
        destination = destination[header.Length..];
        var quantityData = DataFields(reduced, offsets, quantity);
        var priceData = DataFields(reduced, offsets, price);
        var ending = hasCr ? 2 : 1;
        for (var row = 1; row < rows; row++)
        {
            if (!TryProduct(ReadField(ref quantityData), ReadField(ref priceData), out var product) ||
                destination.Length <= ending ||
                !Utf8Formatter.TryFormat(product, destination[..^ending], out var written))
            {
                throw new InvalidDataException("Не удалось восстановить вычисляемый столбец");
            }

            if (hasCr)
            {
                destination[written++] = (byte)'\r';
            }

            destination[written++] = (byte)'\n';
            destination = destination[written..];
        }

        if (!destination.IsEmpty)
        {
            throw new InvalidDataException("Длина вычисляемого столбца не совпала с заголовком");
        }

        return CsvColumns.Decode(restored, remainingBudget);
    }

    private static bool TryReadOffsets(ReadOnlySpan<byte> encoded, out int rows, out int[] offsets)
    {
        rows = BinaryPrimitives.ReadInt32LittleEndian(encoded[2..]);
        var columns = BinaryPrimitives.ReadInt32LittleEndian(encoded[6..]);
        offsets = Array.Empty<int>();
        if (rows < 2 || columns < 2 || columns > byte.MaxValue ||
            (long)rows * columns > encoded.Length - CsvColumns.HeaderBytes)
        {
            return false;
        }

        offsets = new int[columns + 1];
        var position = CsvColumns.HeaderBytes;
        for (var column = 0; column < columns; column++)
        {
            offsets[column] = position;
            for (var row = 0; row < rows; row++)
            {
                var length = encoded[position..].IndexOf((byte)'\n');
                if (length < 0)
                {
                    return false;
                }

                position += length + 1;
            }
        }

        offsets[columns] = position;
        return position == encoded.Length;
    }

    private static int FindColumn(ReadOnlySpan<byte> header, byte separator, ReadOnlySpan<byte> name)
    {
        var index = 0;
        var found = -1;
        foreach (var range in header.Split(separator))
        {
            if (header[range].SequenceEqual(name))
            {
                if (found >= 0)
                {
                    return -1;
                }

                found = index;
            }

            index++;
        }

        return found;
    }

    private static ReadOnlySpan<byte> DataFields(ReadOnlySpan<byte> encoded, int[] offsets, int column)
    {
        var fields = encoded[offsets[column]..offsets[column + 1]];
        return fields[(fields.IndexOf((byte)'\n') + 1)..];
    }

    private static ReadOnlySpan<byte> ReadField(ref ReadOnlySpan<byte> remaining)
    {
        var length = remaining.IndexOf((byte)'\n');
        var field = remaining[..length];
        remaining = remaining[(length + 1)..];
        return field;
    }

    private static ReadOnlySpan<byte> TrimCr(ReadOnlySpan<byte> field) =>
        field.EndsWith("\r"u8) ? field[..^1] : field;

    private static bool TryProduct(ReadOnlySpan<byte> quantity, ReadOnlySpan<byte> price, out ulong product)
    {
        quantity = TrimCr(quantity);
        price = TrimCr(price);
        product = 0;
        if (!Utf8Parser.TryParse(quantity, out uint q, out var qLength) || qLength != quantity.Length ||
            !Utf8Parser.TryParse(price, out uint p, out var pLength) || pLength != price.Length)
        {
            return false;
        }

        product = (ulong)q * p;
        return true;
    }
}
