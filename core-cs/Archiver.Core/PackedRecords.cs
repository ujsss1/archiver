using System.Buffers.Binary;

// Подбираем границы целочисленных полей по фактической цене их упаковки.
internal static class PackedRecords
{
    private const int MaxBytes = 1024 * 1024;
    private const int Header = 10;
    private const int Delta = 16;
    private const int Acceleration = 32;
    private const int Xor = 48;
    private const int BigEndian = 64;
    private const byte CopyColumn = 129;

    // У старой модели после нуля и восьми байт маски стоит число блоков 1.
    // Здесь на его месте 2, а восемь байт заняты длиной, шириной и префиксом.
    public static bool IsPacked(ReadOnlySpan<byte> payload) =>
        payload.Length >= Header && payload[0] == 0 && payload[9] == 2;

    public static byte[]? TryEncode(byte[] data, int width, int prefix, int limit)
    {
        int rows = (data.Length - prefix) / width;
        int tail = prefix + rows * width;
        int overhead = Header + prefix + data.Length - tail;
        if (rows < 16 || data.Length > MaxBytes || limit <= overhead) return null;

        // cost[i] — минимальный размер всех полей от байта i до конца записи.
        var cost = new int[width + 1];
        var fields = new byte[width][];
        var values = new ulong[rows];
        var codes = new uint[rows];
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        for (int col = width - 1; col >= 0; col--)
        {
            cost[col] = int.MaxValue;
            // Ссылка разрешена только на уже восстановленный столбец.
            for (int source = 0; source < col; source++)
            {
                int i = prefix;
                while (i < tail && data[i + source] == data[i + col]) i += width;
                if (i != tail) continue;
                fields[col] = [CopyColumn, (byte)source];
                cost[col] = 2 + cost[col + 1];
                break;
            }
            for (int size = 1; size <= 8 && col + size <= width; size *= 2)
            {
                if (cost[col + size] + 6 >= cost[col]) continue;
                for (int order = 0; order <= (size == 1 ? 0 : BigEndian); order += BigEndian)
                {
                    for (int i = 0, pos = prefix + col; i < rows; i++, pos += width)
                        values[i] = ReadField(data.AsSpan(pos, size), order == BigEndian);

                    for (int mode = size == 8 ? Delta : 0; mode <= Xor; mode += Delta)
                    {
                        int initial = InitialRows(mode);
                        int budget = cost[col] - cost[col + size] - 1 - initial * size;
                        if (budget <= 5 || !Predict(values, size, mode, codes, budget)) continue;
                        buffer.SetLength(0);
                        writer.Write((byte)(size | order | mode));
                        for (int i = 0; i < initial; i++)
                            writer.Write(data.AsSpan(prefix + col + i * width, size));
                        CsvIntegerColumn.Write(writer, codes.AsSpan(initial));
                        int total = (int)buffer.Length + cost[col + size];
                        if (total >= cost[col]) continue;
                        cost[col] = total;
                        fields[col] = buffer.ToArray();
                    }
                }
            }
        }
        if (cost[0] + overhead >= limit) return null;
        var output = new byte[cost[0] + overhead];
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(1), data.Length);
        output[5] = (byte)width;
        output[6] = (byte)prefix;
        output[9] = 2;
        data.AsSpan(0, prefix).CopyTo(output.AsSpan(Header));
        int offset = Header + prefix;
        for (int col = 0; col < width; col += fields[col][0] & 15)
        {
            fields[col].CopyTo(output, offset);
            offset += fields[col].Length;
        }
        data.AsSpan(tail).CopyTo(output.AsSpan(offset));
        return output;
    }

    private static int InitialRows(int mode) => mode switch { 0 => 0, Acceleration => 2, _ => 1 };

    private static ulong ReadField(ReadOnlySpan<byte> bytes, bool big) => bytes.Length switch
    {
        1 => bytes[0],
        2 => big ? BinaryPrimitives.ReadUInt16BigEndian(bytes) : BinaryPrimitives.ReadUInt16LittleEndian(bytes),
        4 => big ? BinaryPrimitives.ReadUInt32BigEndian(bytes) : BinaryPrimitives.ReadUInt32LittleEndian(bytes),
        _ => big ? BinaryPrimitives.ReadUInt64BigEndian(bytes) : BinaryPrimitives.ReadUInt64LittleEndian(bytes)
    };

    // Учитываем переполнение именно на ширине поля. Например, 65535 -> 0 для ushort даёт +1.
    // У 64-битного счётчика храним начальное значение целиком, а шаги только если они помещаются в 32 бита.
    private static bool Predict(ulong[] values, int size, int mode, uint[] codes, int budget)
    {
        int shift = 64 - size * 8;
        uint min = uint.MaxValue, max = 0;
        int first = InitialRows(mode);
        for (int i = first; i < values.Length; i++)
        {
            ulong value = values[i];
            if (mode == Xor)
            {
                value ^= values[i - 1];
                if (value > uint.MaxValue) return false;
            }
            else if (mode != 0)
            {
                ulong step = unchecked(value - values[i - 1]);
                if (mode == Acceleration) step = unchecked(step - (values[i - 1] - values[i - 2]));
                long signed = unchecked((long)(step << shift)) >> shift;
                if (signed < int.MinValue || signed > int.MaxValue) return false;
                value = (uint)(signed - int.MinValue);
            }
            uint code = (uint)value;
            codes[i] = code;
            min = Math.Min(min, code);
            max = Math.Max(max, code);
        }
        // Сырые значения проверяем всегда: они могут оказаться циклом или прогрессией.
        return mode == 0 || Math.Log2(1.0 + max - min) * (values.Length - first) < 8.0 * budget;
    }

    public static byte[] Decode(byte[] archive, int offset)
    {
        var payload = archive.AsSpan(offset);
        int length = BinaryPrimitives.ReadInt32LittleEndian(payload[1..]);
        int width = payload[5], prefix = payload[6];
        if (width is < 2 or > 64 || prefix is not (0 or 16) ||
            length > MaxBytes || length < prefix + 16 * width || payload[7] != 0 || payload[8] != 0)
            throw new InvalidDataException("Неверные параметры целочисленных записей");
        var result = new byte[length];
        int rows = (length - prefix) / width;
        var values = new uint[rows];
        using var input = new MemoryStream(archive, offset + Header, payload.Length - Header);
        using var reader = new BinaryReader(input);
        input.ReadExactly(result.AsSpan(0, prefix));
        for (int col = 0; col < width;)
        {
            int flags = reader.ReadByte();
            if (flags == CopyColumn)
            {
                int source = reader.ReadByte();
                if (source >= col) throw new InvalidDataException("Ссылка на недоступный столбец");
                for (int i = 0, pos = prefix; i < rows; i++, pos += width)
                    result[pos + col] = result[pos + source];
                col++;
                continue;
            }
            int size = flags & 15, mode = flags & 48;
            bool big = (flags & BigEndian) != 0;
            if (flags >= 128 || size is not (1 or 2 or 4 or 8) || col + size > width ||
                (size == 8 && mode == 0) || (size == 1 && big))
                throw new InvalidDataException("Неверная ширина поля записи");
            int initial = InitialRows(mode);
            for (int i = 0; i < initial; i++)
                input.ReadExactly(result.AsSpan(prefix + col + i * width, size));
            CsvIntegerColumn.Read(reader, values.AsSpan(initial), allowCycles: true);
            ulong previous = 0, before = 0;
            ulong mask = ulong.MaxValue >> (64 - 8 * size);
            for (int i = 0, pos = prefix + col; i < rows; i++, pos += width)
            {
                var field = result.AsSpan(pos, size);
                ulong value;
                if (i < initial) value = ReadField(field, big);
                else
                {
                    value = values[i];
                    if (mode == Xor) value ^= previous;
                    if (mode is Delta or Acceleration)
                    {
                        long step = (long)values[i] + int.MinValue;
                        if (size < 4 && (step < -(long)(mask / 2 + 1) || step > (long)(mask / 2)))
                            throw new InvalidDataException("Приращение не помещается в поле");
                        ulong prediction = mode == Delta ? previous : unchecked(previous * 2 - before);
                        value = unchecked(prediction + (ulong)step) & mask;
                    }
                    if (value > mask) throw new InvalidDataException("Число не помещается в поле");
                    for (int j = 0; j < size; j++)
                        field[big ? size - j - 1 : j] = (byte)(value >> (8 * j));
                }
                before = previous;
                previous = value;
            }
            col += size;
        }
        input.ReadExactly(result.AsSpan(prefix + rows * width));
        if (input.Position != input.Length) throw new InvalidDataException("Лишние байты в конце записей");
        return result;
    }
}
