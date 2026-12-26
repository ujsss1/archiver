using System.Buffers.Binary;

internal static class RecordShuffleAdaptive
{
    // [длина записи, 1 байт][маска полей с дельтами, 8 байт][столбцы][неполная запись]
    private const int HeaderBytes = 1 + sizeof(ulong);
    private const int MaxWidth = 64;
    private const int MinProbeBytes = 4 * 1024;
    private const int MaxProbeBytes = 128 * 1024;

    public static byte[]? TryEncode(byte[] data, bool compact = false) =>
        TryEncode(data, out _, compact);

    public static byte[]? TryEncode(byte[] data, out int alternative, bool compact = false)
    {
        alternative = 0;
        if (data.Length < MinProbeBytes || data.Length > int.MaxValue - HeaderBytes)
        {
            return null;
        }

        ReadOnlySpan<byte> sample = data.AsSpan(0, Math.Min(data.Length, MaxProbeBytes));
        var (rawBits, _) = Score(sample, 1);
        var bestBits = rawBits - 0.20;
        var bestWidth = 0;
        var bestMask = 0UL;
        var shortScore = bestBits;
        int shortWidth = 0;
        double runnerUp = double.MaxValue;
        int secondWidth = 0;

        for (var width = 2; width <= MaxWidth; width++)
        {
            var (bits, mask) = Score(sample, width);
            // Соседние кратные ширины иногда почти равны по энтропии,
            // но при упаковке целых полей дают разную цену заголовков.
            double penalized = bits + width * 32.0 / sample.Length;
            if (penalized < shortScore)
            {
                shortScore = penalized;
                shortWidth = width;
            }
            if (compact) bits += width * 16.0 / sample.Length;
            if (bits < bestBits)
            {
                runnerUp = bestBits;
                secondWidth = bestWidth;
                bestBits = bits;
                bestWidth = width;
                bestMask = mask;
            }
            else if (bits < runnerUp)
            {
                runnerUp = bits;
                secondWidth = width;
            }
        }

        if (bestWidth == 0)
        {
            return null;
        }

        if (shortWidth != 0 && shortWidth != bestWidth)
            alternative = shortWidth;
        else if (runnerUp - bestBits < 0.04)
            alternative = secondWidth;
        var encoded = new byte[data.Length + HeaderBytes];
        encoded[0] = (byte)bestWidth;
        BinaryPrimitives.WriteUInt64LittleEndian(encoded.AsSpan(1), bestMask);
        Transform(data, encoded.AsSpan(HeaderBytes), bestWidth, bestMask, encode: true);
        return encoded;
    }

    private static (double Bits, ulong Mask) Score(ReadOnlySpan<byte> sample, int width)
    {
        Span<int> rawCounts = stackalloc int[256];
        Span<int> deltaCounts = stackalloc int[256];
        var rows = sample.Length / width;
        var bits = 0.0;
        var mask = 0UL;

        for (var column = 0; column < width; column++)
        {
            rawCounts.Clear();
            deltaCounts.Clear();
            var previous = 0;
            for (var row = 0; row < rows; row++)
            {
                var value = sample[row * width + column];
                rawCounts[value]++;
                deltaCounts[(value - previous) & 255]++;
                previous = value;
            }

            var rawBits = Entropy(rawCounts, rows);
            var deltaBits = Entropy(deltaCounts, rows);
            // Старшие байты счётчика могут не меняться на короткой пробе.
            var carry = column > 0 && rawBits < 1e-9 &&
                ((mask >> (column - 1)) & 1) != 0;
            if (width > 1 && (deltaBits + 0.05 < rawBits || carry))
            {
                bits += deltaBits;
                mask |= 1UL << column;
            }
            else
            {
                bits += rawBits;
            }
        }

        return (bits / width, mask);
    }

    private static double Entropy(ReadOnlySpan<int> counts, int total)
    {
        var sum = 0.0;
        foreach (var count in counts)
        {
            if (count > 0)
            {
                sum += count * Math.Log2(count);
            }
        }

        return Math.Log2(total) - sum / total;
    }

    // В пробу попадают начало, середина и конец каждого столбца.
    public static byte[] TakeSample(byte[] encoded, int maxBytes)
    {
        if (encoded.Length <= maxBytes)
        {
            return encoded;
        }

        var width = encoded[0];
        var rows = (encoded.Length - HeaderBytes) / width;
        var sampleRows = (maxBytes - HeaderBytes) / width;
        var edge = sampleRows / 3;
        var middle = sampleRows - 2 * edge;
        var sample = new byte[HeaderBytes + width * sampleRows];
        encoded.AsSpan(0, HeaderBytes).CopyTo(sample);

        for (var column = 0; column < width; column++)
        {
            var lane = encoded.AsSpan(HeaderBytes + column * rows, rows);
            var target = sample.AsSpan(HeaderBytes + column * sampleRows, sampleRows);
            lane[..edge].CopyTo(target);
            lane.Slice((rows - middle) / 2, middle).CopyTo(target[edge..]);
            lane[^edge..].CopyTo(target[(edge + middle)..]);
        }

        return sample;
    }

    // Вторая разность полезна, когда меняется само приращение счётчика.
    // Сравниваем остатки для каждого столбца, сохраняя исходный вариант при равенстве.
    public static (byte[] Records, ulong Second) PredictColumns(byte[] data, int width)
    {
        int rows = data.Length / width;
        var records = new byte[data.Length + HeaderBytes];
        records[0] = (byte)width;
        ulong first = 0, second = 0;
        Span<int> counts = stackalloc int[3 * 256];
        for (int col = 0; col < width; col++)
        {
            counts.Clear();
            int previous = 0, step = 0;
            for (int i = col; i < rows * width; i += width)
            {
                int value = data[i];
                int delta = (value - previous) & 255;
                counts[value]++;
                counts[256 + delta]++;
                counts[512 + ((delta - step) & 255)]++;
                step = delta;
                previous = value;
            }
            double rawBits = Entropy(counts[..256], rows);
            double firstBits = Entropy(counts[256..512], rows);
            double secondBits = Entropy(counts[512..], rows);
            if (Math.Min(firstBits, secondBits) < rawBits)
            {
                first |= 1UL << col;
                if (secondBits < firstBits) second |= 1UL << col;
            }
        }
        BinaryPrimitives.WriteUInt64LittleEndian(records.AsSpan(1), first);
        Transform(data, records.AsSpan(HeaderBytes), width, first, encode: true);
        if (second != 0) ApplySecond(records, second, encode: true);
        return (records, second);
    }

    public static void ApplySecond(byte[] records, ulong mask, bool encode)
    {
        if (records.Length < HeaderBytes)
            throw new InvalidDataException("Обрезан заголовок вторых разностей");
        int width = records[0];
        ulong first = BinaryPrimitives.ReadUInt64LittleEndian(records.AsSpan(1));
        if (width < 2 || width > MaxWidth || records.Length - HeaderBytes < 2 * width ||
            mask == 0 || (mask & ~first) != 0 || (width < MaxWidth && first >> width != 0))
            throw new InvalidDataException("Неверная маска вторых разностей");
        int rows = (records.Length - HeaderBytes) / width;
        for (int col = 0; col < width; col++)
        {
            if ((mask & (1UL << col)) == 0) continue;
            var lane = records.AsSpan(HeaderBytes + col * rows, rows);
            if (encode)
            {
                for (int i = rows - 1; i > 0; i--)
                    lane[i] = unchecked((byte)(lane[i] - lane[i - 1]));
            }
            else
            {
                for (int i = 1; i < rows; i++)
                    lane[i] = unchecked((byte)(lane[i] + lane[i - 1]));
            }
        }
    }

    public static ulong RawMask(byte[] records, byte[]? ranges = null)
    {
        int width = records[0] & 127;
        int rows = (records.Length - HeaderBytes) / width;
        double threshold = 8.0 * rows - 300 - 128 * Math.Log2(1 + rows / 256.0);
        Span<int> counts = stackalloc int[256];
        ulong mask = 0;
        for (int col = 0; col < width; col++)
        {
            counts.Clear();
            foreach (byte value in records.AsSpan(HeaderBytes + col * rows, rows))
                counts[value]++;
            if (ranges != null)
            {
                counts[records[HeaderBytes + col * rows]]--;
                counts[records[HeaderBytes + col * rows + 1]]--;
                int lo = 0, hi = 255;
                while (counts[lo] == 0) lo++;
                while (counts[hi] == 0) hi--;
                if (hi > lo && (Math.Log2(hi - lo + 1) - Entropy(counts, rows - 2)) * (rows - 2) < hi - lo + 8)
                {
                    ranges[col * 2] = (byte)lo;
                    ranges[col * 2 + 1] = (byte)hi;
                    mask |= 1UL << col;
                }
                continue;
            }
            if (Entropy(counts, rows) * rows > threshold) mask |= 1UL << col;
        }
        return mask;
    }

    public static byte[] EncodeWithBorrow(byte[] data, byte[] original)
    {
        var result = (byte[])original.Clone();
        result[0] |= 128;
        TransformBorrow(data, result.AsSpan(HeaderBytes), original[0],
            BinaryPrimitives.ReadUInt64LittleEndian(original.AsSpan(1)), true);
        return result;
    }

    private static void TransformBorrow(ReadOnlySpan<byte> source, Span<byte> target,
        int width, ulong mask, bool encode)
    {
        int rows = source.Length / width;
        for (int row = 0; row < rows; row++)
        {
            int borrow = 0;
            for (int col = 0; col < width; col++)
            {
                int p = row * width + col, q = col * rows + row;
                bool delta = row > 0 && (mask & (1UL << col)) != 0;
                int previous = delta ? (encode ? source[p - width] : target[p - width]) + borrow : 0;
                int value = encode ? source[p] - previous : source[q] + previous;
                target[encode ? q : p] = unchecked((byte)value);
                borrow = (uint)value > 255 ? 1 : 0;
            }
        }
        source[(rows * width)..].CopyTo(target[(rows * width)..]);
    }

    public static byte[] Decode(byte[] encoded, long budget)
    {
        if (encoded.Length < HeaderBytes)
        {
            throw new InvalidDataException("Заголовок двоичных записей обрезан");
        }

        var width = encoded[0] & 127;
        var mask = BinaryPrimitives.ReadUInt64LittleEndian(encoded.AsSpan(1));
        var length = encoded.Length - HeaderBytes;
        if (width < 2 || width > MaxWidth || length < 2 * width ||
            (width < MaxWidth && mask >> width != 0) || (long)encoded.Length + length > budget)
        {
            throw new InvalidDataException("Некорректные параметры двоичных записей");
        }

        var decoded = new byte[length];
        if (encoded[0] >= 128)
            TransformBorrow(encoded.AsSpan(HeaderBytes), decoded, width, mask, false);
        else
            Transform(encoded.AsSpan(HeaderBytes), decoded, width, mask, encode: false);
        return decoded;
    }

    private static void Transform(ReadOnlySpan<byte> source, Span<byte> target, int width, ulong mask, bool encode)
    {
        var rows = source.Length / width;
        var grouped = 0;
        for (var column = 0; column < width; column++)
        {
            var useDelta = (mask & (1UL << column)) != 0;
            byte previous = 0;

            for (var row = 0; row < rows; row++)
            {
                var position = row * width + column;
                if (encode)
                {
                    var value = source[position];
                    target[grouped] = useDelta ? unchecked((byte)(value - previous)) : value;
                    previous = value;
                }
                else
                {
                    var value = source[grouped];
                    target[position] = useDelta ? unchecked((byte)(value + previous)) : value;
                    previous = target[position];
                }

                grouped++;
            }
        }

        source[grouped..].CopyTo(target[grouped..]);
    }
}
