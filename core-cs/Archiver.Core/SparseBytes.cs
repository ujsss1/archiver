using System.Numerics;

// Два варианта для длинных серий и для редких ненулевых байтов.
// Нулевой маркер заменяет число блоков обычного метода 6.
internal static class SparseBytes
{
    private const int MaxLength = 1 << 20;

    public static byte[]? TryEncode(byte[] data, int limit)
    {
        if (data.Length is < 16 or > MaxLength) return null;
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write((ushort)0);
        writer.Write7BitEncodedInt(data.Length);
        int start = 0, nonzero = 0;
        for (int i = 0; i < data.Length;)
        {
            int end = i + 1;
            while (end < data.Length && data[end] == data[i]) end++;
            int length = end - i;
            if (data[i] != 0) nonzero += length;
            if (length >= 7 && output.Length < limit)
            {
                writer.Write7BitEncodedInt(i - start);
                writer.Write(data.AsSpan(start, i - start));
                writer.Write7BitEncodedInt(length);
                writer.Write(data[i]);
                start = end;
            }
            i = end;
        }
        byte[]? runs = null;
        if (output.Length + data.Length - start < limit)
        {
            if (start < data.Length)
            {
                writer.Write7BitEncodedInt(data.Length - start);
                writer.Write(data.AsSpan(start));
            }
            if (output.Length < limit) runs = output.ToArray();
        }
        if (nonzero == 0 || nonzero * 8 > data.Length) return runs;

        // Код Райса: у расстояния храним частное в унарном коде и k бит остатка.
        // Два соседних параметра сравниваем по реальной длине.
        int bits = BitOperations.Log2((uint)(data.Length / nonzero));
        int bestBits = bits;
        long bestCost = long.MaxValue;
        for (int k = bits - 1; k <= bits; k++)
        {
            int previous = -1;
            long cost = nonzero * (long)(k + 1);
            for (int i = 0; i < data.Length; i++)
            {
                if (data[i] == 0) continue;
                cost += (i - previous - 1) >> k;
                previous = i;
            }
            if (cost < bestCost) (bestCost, bestBits) = (cost, k);
        }
        int target = runs?.Length ?? limit;
        if (nonzero + (bestCost + 7) / 8 + 4 >= target) return runs;
        output.SetLength(0);
        writer.Write((byte)0);
        writer.Write((byte)(bestBits + 1));
        writer.Write7BitEncodedInt(data.Length);
        writer.Write7BitEncodedInt(nonzero);
        var gaps = new byte[(bestCost + 7) / 8];
        int bit = 0, last = -1;
        for (int i = 0; i < data.Length; i++)
        {
            if (data[i] == 0) continue;
            writer.Write(data[i]);
            int gap = i - last - 1;
            last = i;
            bit += gap >> bestBits;
            gaps[bit >> 3] |= (byte)(1 << (bit & 7));
            bit++;
            for (int j = 0; j < bestBits; j++, bit++)
                gaps[bit >> 3] |= (byte)(((gap >> j) & 1) << (bit & 7));
        }
        writer.Write(gaps);
        return output.Length < target ? output.ToArray() : runs;
    }

    public static byte[] Decode(byte[] archive, int offset)
    {
        using var input = new MemoryStream(archive, offset + 1, archive.Length - offset - 1);
        using var reader = new BinaryReader(input);
        int k = reader.ReadByte() - 1;
        int length = reader.Read7BitEncodedInt();
        if (length is < 16 or > MaxLength || k > 20) throw Invalid();
        var data = new byte[length];
        int position = 0;
        if (k < 0)
        {
            while (position < length)
            {
                int literal = reader.Read7BitEncodedInt();
                if (literal < 0 || literal > length - position) throw Invalid();
                input.ReadExactly(data.AsSpan(position, literal));
                position += literal;
                if (position == length) break;
                int run = reader.Read7BitEncodedInt();
                if (run < 7 || run > length - position) throw Invalid();
                data.AsSpan(position, run).Fill(reader.ReadByte());
                position += run;
            }
            if (input.Position != input.Length) throw Invalid();
            return data;
        }

        int count = reader.Read7BitEncodedInt();
        if (count < 1 || count > length / 8 || input.Length - input.Position <= count) throw Invalid();
        int start = offset + 1 + (int)input.Position;
        var values = archive.AsSpan(start, count);
        var gaps = archive.AsSpan(start + count);
        int bit = 0;
        foreach (byte value in values)
        {
            if (value == 0) throw Invalid();
            while (ReadBit(gaps, ref bit) == 0)
            {
                position += 1 << k;
                if (position >= length) throw Invalid();
            }
            for (int j = 0; j < k; j++) position += ReadBit(gaps, ref bit) << j;
            if (position >= length) throw Invalid();
            data[position++] = value;
        }
        if ((bit + 7) / 8 != gaps.Length || ((bit & 7) != 0 && gaps[^1] >> (bit & 7) != 0))
            throw Invalid();
        return data;
    }

    private static int ReadBit(ReadOnlySpan<byte> bytes, ref int bit)
    {
        if ((bit >> 3) >= bytes.Length) throw Invalid();
        int value = (bytes[bit >> 3] >> (bit & 7)) & 1;
        bit++;
        return value;
    }

    private static InvalidDataException Invalid() => new("Неверные данные серий или расстояний");
}
