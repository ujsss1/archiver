using System.Buffers.Binary;
using System.Buffers.Text;

internal static class CsvPackedIntegers
{
    // [длина представления CsvColumns][заголовок CsvColumns][упакованные столбцы]
    // В каждом столбце сохраняем первое поле буквально, остальные — числами.
    public static byte[]? TryEncode(byte[] encoded, int maxPayloadLength, out bool usesCycles)
    {
        usesCycles = false;
        var header = encoded.AsSpan(0, CsvColumns.HeaderBytes);
        var rows = BinaryPrimitives.ReadInt32LittleEndian(header[2..]);
        var columns = BinaryPrimitives.ReadInt32LittleEndian(header[6..]);
        ReadOnlySpan<byte> body = encoded.AsSpan(CsvColumns.HeaderBytes);
        var numbers = new uint[rows - 1];
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write(encoded.Length);
        writer.Write(header);

        for (var column = 0; column < columns; column++)
        {
            var first = ReadField(ref body);
            writer.Write(first.Length);
            writer.Write(first);
            var firstCr = false;
            var lastCr = false;
            var width = 0;
            var padded = false;

            for (var row = 0; row < numbers.Length; row++)
            {
                var field = ReadField(ref body);
                var hasCr = !field.IsEmpty && field[^1] == '\r';
                if (row == 0)
                {
                    firstCr = hasCr;
                }

                if (row == numbers.Length - 1)
                {
                    lastCr = hasCr;
                }
                else if (hasCr != firstCr)
                {
                    return null;
                }

                if (hasCr)
                {
                    field = field[..^1];
                }

                if (field.IsEmpty || field[0] < '0' || field[0] > '9' ||
                    !Utf8Parser.TryParse(field, out numbers[row], out var read) || read != field.Length)
                {
                    return null;
                }

                if (row == 0)
                {
                    width = field.Length;
                }
                else if (width != field.Length)
                {
                    width = -1;
                }

                padded |= field.Length > 1 && field[0] == '0';
                if (padded && (width < 2 || width > 10))
                {
                    return null;
                }
            }

            // Два младших бита хранят CR, остальные — ширину с ведущими нулями.
            writer.Write((byte)((firstCr ? 1 : 0) | (lastCr ? 2 : 0) |
                (padded ? width << 2 : 0)));
            usesCycles |= CsvIntegerColumn.Write(writer, numbers);
            if (output.Length >= maxPayloadLength)
            {
                return null;
            }
        }

        return output.ToArray();
    }

    public static byte[] Decode(byte[] archive, int payloadOffset, long budget, bool allowCycles)
    {
        using var input = new MemoryStream(archive, payloadOffset, archive.Length - payloadOffset);
        using var reader = new BinaryReader(input);
        var expandedLength = reader.ReadInt32();
        var header = reader.ReadBytes(CsvColumns.HeaderBytes);
        if (header.Length != CsvColumns.HeaderBytes)
        {
            throw new InvalidDataException("Заголовок числового CSV обрезан");
        }

        var rows = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(2));
        var columns = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(6));
        var fields = (long)rows * columns;
        if (rows < 2 || columns < 2 || fields > (long)expandedLength - CsvColumns.HeaderBytes ||
            columns > (input.Length - input.Position) / 10 ||
            2L * expandedLength + sizeof(int) * (fields + rows) > budget)
        {
            throw new InvalidDataException("Неверные размеры числового CSV");
        }

        var expanded = new byte[expandedLength];
        header.CopyTo(expanded, 0);
        var numbers = new uint[rows - 1];
        var position = CsvColumns.HeaderBytes;

        for (var column = 0; column < columns; column++)
        {
            var length = reader.ReadInt32();
            if (length < 0 || length >= expanded.Length - position)
            {
                throw new InvalidDataException("Неверная длина первого поля числового CSV");
            }

            input.ReadExactly(expanded.AsSpan(position, length));
            position += length;
            expanded[position++] = (byte)'\n';

            var flags = reader.ReadByte();
            var width = flags >> 2;
            if (width == 1 || width > 10)
            {
                throw new InvalidDataException("Неверная ширина поля числового CSV");
            }

            var format = width == 0 ? default : new System.Buffers.StandardFormat('D', (byte)width);

            CsvIntegerColumn.Read(reader, numbers, allowCycles);
            for (var row = 0; row < numbers.Length; row++)
            {
                var hasCr = (flags & (row == numbers.Length - 1 ? 2 : 1)) != 0;
                var endingLength = hasCr ? 2 : 1;
                if (expanded.Length - position <= endingLength ||
                    !Utf8Formatter.TryFormat(
                        numbers[row], expanded.AsSpan(position, expanded.Length - position - endingLength),
                        out var lengthWritten, format) ||
                    (width != 0 && lengthWritten != width))
                {
                    throw new InvalidDataException("Данные числового CSV превышают заявленный размер");
                }

                position += lengthWritten;
                if (hasCr)
                {
                    expanded[position++] = (byte)'\r';
                }

                expanded[position++] = (byte)'\n';
            }
        }

        if (position != expanded.Length || input.Position != input.Length)
        {
            throw new InvalidDataException("Размер числового CSV не совпал с заголовком");
        }

        return CsvColumns.Decode(expanded, budget);
    }

    private static ReadOnlySpan<byte> ReadField(ref ReadOnlySpan<byte> body)
    {
        var length = body.IndexOf((byte)'\n');
        var field = body[..length];
        body = body[(length + 1)..];
        return field;
    }
}
