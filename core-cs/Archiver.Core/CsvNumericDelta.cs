static class CsvNumericDelta
{
    private readonly record struct NumberFormat(int Digits, int Point, byte Sign, bool HasCarriageReturn);

    // Формат полей сохраняется, поэтому те же столбцы определяются при распаковке.
    public static bool Transform(Span<byte> body, int rows, int columns, bool encode)
    {
        if (rows < 2)
        {
            return false;
        }

        var transformed = false;
        var offset = 0;
        for (var column = 0; column < columns; column++)
        {
            var first = ReadField(body, ref offset);
            var firstIsNumeric = TryReadNumber(first, out var firstFormat, out var firstValue);
            var start = offset;
            var format = default(NumberFormat);
            var eligible = true;

            for (var row = 1; row < rows; row++)
            {
                var field = ReadField(body, ref offset);
                if (eligible)
                {
                    eligible = TryReadNumber(field, out var rowFormat, out _)
                        && (row == 1 || rowFormat == format);
                    format = rowFormat;
                }
            }

            if (!eligible)
            {
                continue;
            }

            transformed = true;
            var previous = firstIsNumeric && firstFormat == format ? firstValue : 0L;
            var modulus = 1L;
            for (var digit = 0; digit < format.Digits; digit++)
            {
                modulus *= 10;
            }

            for (var row = 1; row < rows; row++)
            {
                var field = ReadField(body, ref start);
                TryReadNumber(field, out _, out var value);
                var rewritten = encode
                    ? (value - previous + modulus) % modulus
                    : (value + previous) % modulus;
                previous = encode ? value : rewritten;

                for (var index = field.Length - 1; index >= 0; index--)
                {
                    if (field[index] >= '0' && field[index] <= '9')
                    {
                        field[index] = (byte)('0' + rewritten % 10);
                        rewritten /= 10;
                    }
                }
            }
        }

        return transformed;
    }

    private static Span<byte> ReadField(Span<byte> body, scoped ref int offset)
    {
        var rest = body[offset..];
        var length = rest.IndexOf((byte)'\n');
        offset += length + 1;
        return rest[..length];
    }

    private static bool TryReadNumber(ReadOnlySpan<byte> field, out NumberFormat format, out long value)
    {
        format = default;
        value = 0;
        var hasCarriageReturn = !field.IsEmpty && field[^1] == '\r';
        if (hasCarriageReturn)
        {
            field = field[..^1];
        }

        if (field.IsEmpty)
        {
            return false;
        }

        var sign = field[0] == '+' || field[0] == '-' ? field[0] : (byte)0;
        var digits = 0;
        var point = -1;
        for (var index = sign == 0 ? 0 : 1; index < field.Length; index++)
        {
            var next = field[index];
            if (next == '.' && point < 0 && digits != 0 && index < field.Length - 1)
            {
                point = digits;
                continue;
            }

            if (next < '0' || next > '9' || digits == 18)
            {
                return false;
            }

            value = value * 10 + next - '0';
            digits++;
        }

        format = new NumberFormat(digits, point, sign, hasCarriageReturn);
        return digits != 0;
    }
}
