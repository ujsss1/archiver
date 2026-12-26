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
    private const byte Differences = byte.MaxValue - 4;
    private const byte Exceptions = byte.MaxValue - 5;
    private const byte WrappedStep = byte.MaxValue - 6;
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
    {
        if (values.Length is < 32 or > 524288) return WriteBestStep(writer, values);
        // Если одно значение встречается более чем в половине строк,
        // после попарного исключения разных значений останется именно оно.
        uint common = 0;
        int votes = 0;
        foreach (uint value in values)
        {
            if (votes == 0) common = value;
            votes += value == common ? 1 : -1;
        }
        if (votes == 0) return WriteBestStep(writer, values);
        int count = values.Length - values.Count(common);
        if (count == 0 || count * 2 >= values.Length) return WriteBestStep(writer, values);

        using var plain = new MemoryStream();
        using var plainWriter = new BinaryWriter(plain);
        bool extended = WriteBestStep(plainWriter, values);
        if (plain.Length > 16)
        {
            var gaps = new uint[count];
            var other = new uint[count];
            int previous = -1, index = 0;
            for (int i = 0; i < values.Length; i++)
            {
                if (values[i] == common) continue;
                gaps[index] = (uint)(i - previous - 1);
                other[index++] = values[i];
                previous = i;
            }
            using var sparse = new MemoryStream();
            using var sparseWriter = new BinaryWriter(sparse);
            sparseWriter.Write(Exceptions);
            sparseWriter.Write(common);
            sparseWriter.Write7BitEncodedInt(count);
            Write(sparseWriter, gaps, allowCycles: true);
            Write(sparseWriter, other, allowCycles: true);
            if (sparse.Length < plain.Length)
            {
                writer.Write(sparse.GetBuffer().AsSpan(0, (int)sparse.Length));
                return true;
            }
        }
        writer.Write(plain.GetBuffer().AsSpan(0, (int)plain.Length));
        return extended;
    }

    private static bool WriteBestStep(BinaryWriter writer, ReadOnlySpan<uint> values)
    {
        // У счётчиков диапазон приращений часто гораздо уже диапазона значений.
        // Смещение на 2^31 ставит отрицательные и положительные шаги рядом.
        if (values.Length is < 16 or > 524288)
            return Write(writer, values, allowCycles: true);
        uint min = values[0], max = values[0], minStep = uint.MaxValue, maxStep = 0;
        for (int i = 1; i < values.Length; i++)
        {
            uint step = unchecked(values[i] - values[i - 1] + 0x80000000u);
            minStep = Math.Min(minStep, step);
            maxStep = Math.Max(maxStep, step);
            min = Math.Min(min, values[i]);
            max = Math.Max(max, values[i]);
        }
        if (maxStep != minStep && maxStep - minStep > max - min && values.Length >= 64 &&
            TryWrappedStep(writer, values, min, max))
            return true;
        if (maxStep == minStep || maxStep - minStep >= max - min)
            return Write(writer, values, allowCycles: true);

        using var plain = new MemoryStream();
        using var plainWriter = new BinaryWriter(plain);
        bool extended = Write(plainWriter, values, allowCycles: true);
        var steps = new uint[values.Length - 1];
        for (int i = 0; i < steps.Length; i++)
            steps[i] = unchecked(values[i + 1] - values[i] + 0x80000000u);
        using var delta = new MemoryStream();
        using var deltaWriter = new BinaryWriter(delta);
        deltaWriter.Write(Differences);
        deltaWriter.Write(values[0]);
        Write(deltaWriter, steps, allowCycles: true);
        bool useDelta = delta.Length < plain.Length;
        var best = useDelta ? delta : plain;
        writer.Write(best.GetBuffer().AsSpan(0, (int)best.Length));
        return useDelta || extended;
    }

    // У циклического счётчика два возможных изменения: обычный шаг и шаг за вычетом периода.
    private static bool TryWrappedStep(BinaryWriter writer, ReadOnlySpan<uint> values, uint min, uint max)
    {
        long a = (long)values[1] - values[0], b = a;
        for (int i = 2; i < values.Length && a == b; i++) b = (long)values[i] - values[i - 1];
        long step = Math.Max(a, b), period = Math.Abs(a - b);
        if (step <= 0 || step >= period || period <= max - min || min + period - 1 > uint.MaxValue ||
            period > uint.MaxValue) return false;
        for (int i = 1; i < values.Length; i++)
        {
            long delta = (long)values[i] - values[i - 1];
            if (delta != a && delta != b) return false;
        }
        using var buffer = new MemoryStream();
        using var compact = new BinaryWriter(buffer);
        compact.Write(WrappedStep);
        compact.Write7BitEncodedInt(unchecked((int)min));
        compact.Write7BitEncodedInt(unchecked((int)(values[0] - min)));
        compact.Write7BitEncodedInt(unchecked((int)step));
        compact.Write7BitEncodedInt(unchecked((int)period));
        using var original = new MemoryStream();
        using var regular = new BinaryWriter(original);
        Write(regular, values, allowCycles: true);
        if (buffer.Length >= original.Length) return false;
        writer.Write(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        return true;
    }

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
        => Read(reader, values, allowCycles, allowDelta: allowCycles);

    private static void Read(BinaryReader reader, Span<uint> values, bool allowCycles, bool allowDelta)
    {
        if (values.IsEmpty)
        {
            throw new InvalidDataException("Пустой столбец числового CSV");
        }

        var width = reader.ReadByte();
        if (width == WrappedStep && allowDelta)
        {
            uint min = unchecked((uint)reader.Read7BitEncodedInt());
            ulong state = unchecked((uint)reader.Read7BitEncodedInt());
            uint step = unchecked((uint)reader.Read7BitEncodedInt());
            uint period = unchecked((uint)reader.Read7BitEncodedInt());
            if (state >= period || step == 0 || step >= period || (ulong)min + period - 1 > uint.MaxValue)
                throw new InvalidDataException("Параметры циклического счётчика вне диапазона");
            for (int i = 0; i < values.Length; i++)
            {
                values[i] = min + (uint)state;
                state += step;
                if (state >= period) state -= period;
            }
            return;
        }
        if (width == Exceptions && allowDelta)
        {
            uint common = reader.ReadUInt32();
            int count = reader.Read7BitEncodedInt();
            if (values.Length > 524288 || count <= 0 || count > (values.Length - 1) / 2)
                throw new InvalidDataException("Некорректное число исключений");
            var gaps = new uint[count];
            var other = new uint[count];
            Read(reader, gaps, allowCycles: true, allowDelta: false);
            Read(reader, other, allowCycles: true, allowDelta: false);
            values.Fill(common);
            int pos = 0;
            for (int i = 0; i < count; i++)
            {
                if (gaps[i] >= values.Length - pos || other[i] == common)
                    throw new InvalidDataException("Неверное исключение в столбце");
                pos += (int)gaps[i];
                values[pos++] = other[i];
            }
            return;
        }
        if (width == Differences && allowDelta)
        {
            if (values.Length < 2) throw new InvalidDataException("Пустой поток приращений");
            values[0] = reader.ReadUInt32();
            Read(reader, values[1..], allowCycles: true, allowDelta: false);
            for (int i = 1; i < values.Length; i++)
                values[i] = unchecked(values[i - 1] + values[i] - 0x80000000u);
            return;
        }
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
