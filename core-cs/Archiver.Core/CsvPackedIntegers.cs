using System.Buffers.Binary;
using System.Buffers.Text;

internal static class CsvPackedIntegers
{
    // [длина представления CsvColumns][заголовок CsvColumns][упакованные столбцы]
    // В каждом столбце сохраняем первое поле буквально, остальные — числами.
    public static byte[]? TryEncode(byte[] encoded, int maxPayloadLength, out bool usesCycles,
        bool allowDictionary = false)
    {
        var result = Encode(encoded, maxPayloadLength, out usesCycles, allowDictionary, false);
        if (!allowDictionary) return result;
        var series = Encode(encoded, result?.Length ?? maxPayloadLength, out _, true, true);
        if (series is null) return result;
        usesCycles = true;
        return series;
    }

    private static byte[]? Encode(byte[] encoded, int maxPayloadLength, out bool usesCycles,
        bool allowDictionary, bool allowSeries)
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

            var saved = body;
            ReadOnlySpan<byte> prefix = default;
            if (allowSeries)
            {
                var probe = body;
                var sample = ReadField(ref probe);
                int end = sample.Length;
                if (end > 0 && sample[end - 1] == '\r') end--;
                int n = end;
                while (n > 0 && sample[n - 1] is >= 48 and <= 57) n--;
                if (n > 0 && n <= MaxField && n < end) prefix = body[..n];
            }
            int row = 0;
            for (; row < numbers.Length; row++)
            {
                var field = ReadField(ref body);
                if (!prefix.IsEmpty)
                {
                    if (!field.StartsWith(prefix)) break;
                    field = field[prefix.Length..];
                }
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
                    break;
                }

                if (hasCr)
                {
                    field = field[..^1];
                }

                if (field.IsEmpty || field[0] < '0' || field[0] > '9' ||
                    !Utf8Parser.TryParse(field, out numbers[row], out var read) || read != field.Length)
                {
                    break;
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
                    break;
                }
            }

            if (row != numbers.Length)
            {
                body = saved;
                if (!allowDictionary) return null;
                if (!TryWriteDecimal(writer, ref body, numbers) &&
                    !WriteDictionary(writer, ref body, numbers, maxPayloadLength))
                    return null;
                if (output.Length >= maxPayloadLength) return null;
                usesCycles = true;
                continue;
            }

            // Два младших бита хранят CR, остальные — ширину с ведущими нулями.
            writer.Write((byte)((firstCr ? 1 : 0) | (lastCr ? 2 : 0) |
                (padded ? width << 2 : 0) | (prefix.IsEmpty ? 0 : SeriesFlag)));
            if (!prefix.IsEmpty)
            {
                writer.Write((ushort)prefix.Length);
                writer.Write(prefix);
            }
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
        byte[] tail = [];
        if (allowCycles && expandedLength is >= -8192 and < 0)
        {
            tail = reader.ReadBytes(-expandedLength);
            expandedLength = reader.ReadInt32();
            if (expandedLength > 1048576 + CsvColumns.HeaderBytes - tail.Length)
                throw new InvalidDataException("Слишком длинная таблица с остатком");
            budget -= expandedLength + 2L * tail.Length;
        }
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
            if ((flags & ~3) == DecimalFlag && allowCycles)
            {
                ReadDecimal(reader, numbers, flags, expanded, ref position);
                continue;
            }
            if (flags == DictionaryFlag && allowCycles)
            {
                if (2L * expandedLength + sizeof(int) * (fields + rows) + (5L << 20) > budget)
                    throw new InvalidDataException("Недостаточно памяти для словаря CSV");
                ReadDictionary(reader, numbers, expanded, ref position);
                continue;
            }
            ReadOnlySpan<byte> prefix = default;
            if ((flags & SeriesFlag) != 0 && allowCycles)
            {
                int size = reader.ReadUInt16();
                if (size < 1 || size > MaxField || size > input.Length - input.Position)
                    throw new InvalidDataException("Неверная длина префикса CSV");
                prefix = reader.ReadBytes(size);
                flags ^= SeriesFlag;
            }
            var width = flags >> 2;
            if (width == 1 || width > 10)
            {
                throw new InvalidDataException("Неверная ширина поля числового CSV");
            }

            var format = width == 0 ? default : new System.Buffers.StandardFormat('D', (byte)width);

            CsvIntegerColumn.Read(reader, numbers, allowCycles);
            for (var row = 0; row < numbers.Length; row++)
            {
                if (!prefix.IsEmpty)
                {
                    if (prefix.Length > expanded.Length - position)
                        throw new InvalidDataException("Префикс CSV превышает размер таблицы");
                    prefix.CopyTo(expanded.AsSpan(position));
                    position += prefix.Length;
                }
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

        var data = CsvColumns.Decode(expanded, budget);
        return tail.Length == 0 ? data : [.. data, .. tail];
    }

    private const byte SeriesFlag = 64;
    private const byte DictionaryFlag = 128;
    private const byte DecimalFlag = 144;

    // Масштаб одинаков во всём столбце. Не используем float, чтобы не потерять копейки.
    private static bool TryWriteDecimal(BinaryWriter writer, ref ReadOnlySpan<byte> body, uint[] numbers)
    {
        if (numbers.Length > 524288) return false;
        var probe = body;
        int scale = 0;
        byte flags = DecimalFlag;
        for (int i = 0; i < numbers.Length; i++)
        {
            var field = ReadField(ref probe);
            bool cr = field.EndsWith("\r"u8);
            if (i == 0 && cr) flags |= 1;
            if (i == numbers.Length - 1)
            {
                if (cr) flags |= 2;
            }
            else if (cr != ((flags & 1) != 0)) return false;
            if (cr) field = field[..^1];
            bool negative = field.StartsWith("-"u8);
            if (negative) field = field[1..];
            int point = field.IndexOf((byte)'.');
            if (point < 1 || field.Length > 11 || (point > 1 && field[0] == '0')) return false;
            if (i == 0) scale = field.Length - point - 1;
            if (scale is < 1 or > 9 || field.Length - point - 1 != scale) return false;
            long value = 0;
            for (int j = 0; j < field.Length; j++)
            {
                if (j == point) continue;
                if (field[j] is < 48 or > 57) return false;
                value = value * 10 + field[j] - '0';
            }
            if (negative && value == 0) return false;
            if (negative) value = -value;
            if (value is < int.MinValue or > int.MaxValue) return false;
            numbers[i] = (uint)(value - int.MinValue);
        }

        using var together = new MemoryStream();
        using var first = new BinaryWriter(together);
        CsvIntegerColumn.Write(first, numbers);
        // Если дробные части повторяются по циклу, их выгоднее хранить отдельно.
        uint factor = PowerOfTen(scale);
        var fraction = new uint[numbers.Length];
        for (int i = 0; i < numbers.Length; i++)
        {
            fraction[i] = numbers[i] % factor;
            numbers[i] /= factor;
        }
        using var split = new MemoryStream();
        using var second = new BinaryWriter(split);
        CsvIntegerColumn.Write(second, numbers);
        CsvIntegerColumn.Write(second, fraction);
        bool separate = split.Length < together.Length;
        var best = separate ? split : together;
        writer.Write(flags);
        writer.Write((byte)(scale | (separate ? 128 : 0)));
        writer.Write(best.GetBuffer().AsSpan(0, (int)best.Length));
        body = probe;
        return true;
    }

    private static uint PowerOfTen(int digits)
    {
        uint factor = 1;
        for (int i = 0; i < digits; i++) factor *= 10;
        return factor;
    }

    private static void ReadDecimal(BinaryReader reader, uint[] numbers, byte flags,
        Span<byte> expanded, ref int position)
    {
        int format = reader.ReadByte();
        int scale = format & 127;
        if (scale is < 1 or > 9 || numbers.Length > 524288)
            throw new InvalidDataException("Неверный масштаб десятичного столбца");
        CsvIntegerColumn.Read(reader, numbers, true);
        if ((format & 128) != 0)
        {
            uint factor = PowerOfTen(scale);
            var fraction = new uint[numbers.Length];
            CsvIntegerColumn.Read(reader, fraction, true);
            for (int i = 0; i < numbers.Length; i++)
            {
                if (fraction[i] >= factor) throw new InvalidDataException("Неверная дробная часть");
                numbers[i] = checked(numbers[i] * factor + fraction[i]);
            }
        }
        Span<byte> digits = stackalloc byte[10];
        var digitsFormat = new System.Buffers.StandardFormat('D', (byte)(scale + 1));
        for (int i = 0; i < numbers.Length; i++)
        {
            long value = (long)numbers[i] + int.MinValue;
            bool cr = (flags & (i == numbers.Length - 1 ? 2 : 1)) != 0;
            if (!Utf8Formatter.TryFormat(Math.Abs(value), digits, out int n, digitsFormat) ||
                n + 2 + (value < 0 ? 1 : 0) + (cr ? 1 : 0) > expanded.Length - position)
                throw new InvalidDataException("Десятичный столбец превышает размер таблицы");
            if (value < 0) expanded[position++] = (byte)'-';
            digits[..(n - scale)].CopyTo(expanded[position..]);
            position += n - scale;
            expanded[position++] = (byte)'.';
            digits.Slice(n - scale, scale).CopyTo(expanded[position..]);
            position += scale;
            if (cr) expanded[position++] = (byte)'\r';
            expanded[position++] = (byte)'\n';
        }
    }
    private const int MaxEntries = 4096, MaxField = 1024;

    private static bool WriteDictionary(BinaryWriter writer, ref ReadOnlySpan<byte> body,
        uint[] ids, int limit)
    {
        var index = new Dictionary<string, uint>(StringComparer.Ordinal);
        writer.Write(DictionaryFlag);
        long start = writer.BaseStream.Position;
        writer.Write((ushort)0);
        for (int i = 0; i < ids.Length; i++)
        {
            var field = ReadField(ref body);
            if (field.Length > MaxField) return false;
            // Latin1 даёт взаимно однозначный ключ для любых байтов.
            var key = System.Text.Encoding.Latin1.GetString(field);
            if (!index.TryGetValue(key, out uint id))
            {
                if (index.Count >= MaxEntries || writer.BaseStream.Position + 2 + field.Length >= limit)
                    return false;
                id = (uint)index.Count;
                index.Add(key, id);
                writer.Write((ushort)field.Length);
                writer.Write(field);
            }
            ids[i] = id;
        }
        long end = writer.BaseStream.Position;
        writer.BaseStream.Position = start;
        writer.Write((ushort)index.Count);
        writer.BaseStream.Position = end;
        CsvIntegerColumn.Write(writer, ids);
        return writer.BaseStream.Position < limit;
    }

    private static void ReadDictionary(BinaryReader reader, uint[] ids, byte[] expanded, ref int position)
    {
        int count = reader.ReadUInt16();
        if (count < 1 || count > MaxEntries || count > ids.Length)
            throw new InvalidDataException("Неверный размер словаря CSV");
        var fields = new byte[count][];
        for (int i = 0; i < count; i++)
        {
            int length = reader.ReadUInt16();
            if (length > MaxField) throw new InvalidDataException("Слишком длинное поле CSV");
            fields[i] = new byte[length];
            reader.BaseStream.ReadExactly(fields[i]);
        }
        CsvIntegerColumn.Read(reader, ids, true);
        foreach (var id in ids)
        {
            if (id >= count || fields[id].Length >= expanded.Length - position)
                throw new InvalidDataException("Неверная ссылка на поле CSV");
            fields[id].CopyTo(expanded, position);
            position += fields[id].Length;
            expanded[position++] = (byte)'\n';
        }
    }

    private static ReadOnlySpan<byte> ReadField(ref ReadOnlySpan<byte> body)
    {
        var length = body.IndexOf((byte)'\n');
        var field = body[..length];
        body = body[(length + 1)..];
        return field;
    }
}
