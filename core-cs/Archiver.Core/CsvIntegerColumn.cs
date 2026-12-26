using System;
using System.IO;
using System.Numerics;

internal static class CsvIntegerColumn
{
    // [ширина, 1 байт][начальное значение, 4 байта][упакованные значения или шаг]
    private const byte Progression = byte.MaxValue;
    private const byte Cycle = byte.MaxValue - 1;
    private const byte Grouped = byte.MaxValue - 2;
    private const byte Streamed = byte.MaxValue - 3;
    private const ulong Floor = 1UL << 24;

    // Записываем младшие байты с конца, чтобы читать поток в прямом порядке.
    private static bool TryStream(BinaryWriter writer, ReadOnlySpan<uint> values,
        uint min, uint radix, long limit)
    {
        int overhead = 2 + BitOperations.Log2(min) / 7 + BitOperations.Log2(radix) / 7;
        if (limit <= overhead || limit > (32L << 20)) return false;
        var bytes = new byte[(int)limit - overhead];
        int pos = bytes.Length;
        ulong state = Floor;
        for (int i = values.Length - 1; i >= 0; i--)
        {
            state = state * radix + (values[i] - min);
            while (state > uint.MaxValue)
            {
                if (pos == 0) return false;
                bytes[--pos] = (byte)state;
                state >>= 8;
            }
        }
        if (pos == 0) return false;
        writer.Write(Streamed);
        writer.Write7BitEncodedInt(unchecked((int)min));
        writer.Write7BitEncodedInt(unchecked((int)radix));
        writer.Write((uint)state);
        writer.Write(bytes.AsSpan(pos));
        return true;
    }

    private static void ReadStream(BinaryReader reader, Span<uint> values)
    {
        uint min = unchecked((uint)reader.Read7BitEncodedInt());
        uint radix = unchecked((uint)reader.Read7BitEncodedInt());
        ulong state = reader.ReadUInt32();
        if (radix < 2 || (ulong)min + radix - 1 > uint.MaxValue || state < Floor)
            throw new InvalidDataException("Неверный диапазон потока CSV");
        for (int i = 0; i < values.Length; i++)
        {
            while (state < Floor * radix)
                state = (state << 8) | reader.ReadByte();
            values[i] = min + (uint)(state % radix);
            state /= radix;
        }
        if (state != Floor)
            throw new InvalidDataException("Неверное завершение потока CSV");
    }

    private static (int Count, byte Bits) GroupSize(ulong radix)
    {
        int count = 1, best = 1;
        ulong range = radix;
        int bits = BitOperations.Log2(range - 1) + 1;
        while (range <= (1UL << 56) / radix)
        {
            range *= radix;
            count++;
            int next = BitOperations.Log2(range - 1) + 1;
            if (next * best < bits * count)
                (best, bits) = (count, next);
        }
        return (best, (byte)bits);
    }
    private const int MaxCycleLength = 4096;

    public static bool Write(BinaryWriter writer, ReadOnlySpan<uint> values)
        => Write(writer, values, allowCycles: true);

    private static bool Write(BinaryWriter writer, ReadOnlySpan<uint> values, bool allowCycles)
    {
        if (values.IsEmpty)
        {
            throw new ArgumentException("Столбец должен содержать хотя бы одно число", nameof(values));
        }

        var first = values[0];
        var step = values.Length > 1 ? (long)values[1] - first : 0L;
        var isProgression = true;
        var min = first;
        var max = first;

        foreach (var value in values)
        {
            min = Math.Min(min, value);
            max = Math.Max(max, value);
        }

        var width = (byte)(32 - BitOperations.LeadingZeroCount(max - min));
        var packedBytes = ((long)values.Length * width + 7) / 8;

        if (packedBytes > sizeof(long))
        {
            for (var index = 2; index < values.Length; index++)
            {
                if ((long)values[index] - values[index - 1] != step)
                {
                    isProgression = false;
                    break;
                }
            }

            if (isProgression)
            {
                writer.Write(Progression);
                writer.Write(first);
                writer.Write(step);
                return false;
            }
        }

        if (allowCycles && packedBytes > 3 && TryWriteCycle(writer, values, packedBytes))
        {
            return true;
        }

        int group = 1;
        ulong radix = (ulong)max - min + 1;
        if (width > 0 && radix <= uint.MaxValue)
        {
            var (count, bitsPerGroup) = GroupSize(radix);
            long groups = (values.Length + (long)count - 1) / count;
            if (4 + (groups * bitsPerGroup + 7) / 8 < packedBytes)
            {
                packedBytes = 4 + (groups * bitsPerGroup + 7) / 8;
                group = count;
                width = bitsPerGroup;
            }
        }
        if (allowCycles && radix <= uint.MaxValue && !BitOperations.IsPow2(radix) &&
            TryStream(writer, values, min, (uint)radix, packedBytes))
            return true;
        writer.Write(group == 1 ? width : Grouped);
        writer.Write(min);
        if (group > 1) writer.Write((uint)radix);

        if (width == 0)
        {
            return false;
        }

        ulong buffer = 0;
        var bits = 0;
        for (int i = 0; i < values.Length; i += group)
        {
            ulong code = 0;
            for (int j = Math.Min(group, values.Length - i) - 1; j >= 0; j--)
                code = code * radix + (values[i + j] - min);
            buffer |= code << bits;
            bits += width;

            while (bits >= 8)
            {
                writer.Write((byte)buffer);
                buffer >>= 8;
                bits -= 8;
            }
        }

        if (bits != 0)
        {
            writer.Write((byte)buffer);
        }

        return false;
    }

    private static bool TryWriteCycle(BinaryWriter writer, ReadOnlySpan<uint> values, long packedBytes)
    {
        var period = FindCycle(values);
        if (period == 0)
        {
            return false;
        }

        using var buffer = new MemoryStream();
        using var cycleWriter = new BinaryWriter(buffer);
        Write(cycleWriter, values[..period], allowCycles: false);

        if (buffer.Length + 3 >= packedBytes + 5)
        {
            return false;
        }

        writer.Write(Cycle);
        writer.Write((ushort)period);
        writer.Write(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        return true;
    }

    private static int FindCycle(ReadOnlySpan<uint> values)
    {
        var sample = values[..Math.Min(values.Length, 2 * MaxCycleLength)];
        var prefixLengths = new int[sample.Length];

        // Длина наибольшего совпадающего префикса и суффикса каждой части пробы.
        for (var index = 1; index < sample.Length; index++)
        {
            var length = prefixLengths[index - 1];
            while (length > 0 && sample[index] != sample[length])
            {
                length = prefixLengths[length - 1];
            }

            prefixLengths[index] = length + (sample[index] == sample[length] ? 1 : 0);
        }

        var period = sample.Length - prefixLengths[^1];
        return period >= 2 && period <= sample.Length / 2 &&
            values[..^period].SequenceEqual(values[period..]) ? period : 0;
    }

    public static void Read(BinaryReader reader, Span<uint> values, bool allowCycles)
    {
        if (values.IsEmpty)
        {
            throw new InvalidDataException("Пустой столбец числового CSV");
        }

        var width = reader.ReadByte();
        if (width == Cycle)
        {
            var period = reader.ReadUInt16();
            if (!allowCycles || period < 2 || period > MaxCycleLength || period > values.Length / 2)
            {
                throw new InvalidDataException("Некорректный цикл числового столбца");
            }

            Read(reader, values[..period], allowCycles: false);

            var written = (int)period;
            while (written < values.Length)
            {
                var length = Math.Min(written, values.Length - written);
                values[..length].CopyTo(values.Slice(written, length));
                written += length;
            }

            return;
        }

        if (width == Streamed && allowCycles)
        {
            ReadStream(reader, values);
            return;
        }
        var first = reader.ReadUInt32();

        if (width == Progression)
        {
            var step = reader.ReadInt64();
            if (step < -(long)uint.MaxValue || step > uint.MaxValue ||
                (ulong)(first + step * (values.Length - 1)) > uint.MaxValue)
            {
                throw new InvalidDataException("Некорректный шаг числового столбца");
            }

            for (var index = 0; index < values.Length; index++)
            {
                values[index] = (uint)(first + step * index);
            }

            return;
        }

        int group = 1;
        ulong radix = 0;
        if (width == Grouped)
        {
            radix = reader.ReadUInt32();
            if (radix < 2 || first + radix - 1 > uint.MaxValue)
                throw new InvalidDataException("Неверный диапазон группы CSV");
            (group, width) = GroupSize(radix);
            if (group == 1) throw new InvalidDataException("Неверная группа CSV");
        }
        else if (width > 32)
        {
            throw new InvalidDataException("Некорректная ширина числового столбца");
        }

        if (width == 0)
        {
            values.Fill(first);
            return;
        }

        ulong buffer = 0;
        var bits = 0;
        var mask = (1UL << width) - 1;

        for (var index = 0; index < values.Length; index += group)
        {
            while (bits < width)
            {
                buffer |= (ulong)reader.ReadByte() << bits;
                bits += 8;
            }

            var code = buffer & mask;
            if (group == 1)
            {
                if (first + code > uint.MaxValue)
                    throw new InvalidDataException("Переполнение числа в столбце CSV");
                values[index] = (uint)(first + code);
            }
            else
            {
                for (int j = 0; j < Math.Min(group, values.Length - index); j++)
                {
                    values[index + j] = (uint)(first + code % radix);
                    code /= radix;
                }
                if (code != 0) throw new InvalidDataException("Лишние данные в группе CSV");
            }
            buffer >>= width;
            bits -= width;
        }

        if (buffer != 0)
        {
            throw new InvalidDataException("Некорректное заполнение числового столбца");
        }
    }
}
