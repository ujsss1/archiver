using Archiver;
using System.Buffers.Binary;
using System.Text;

var random = new Random(739);
int passed = 0;
void Require(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException(name);
    passed++;
}

void Reject(byte[] archive, string name)
{
    try { ArchiveCodec.Decompress(archive); }
    catch (InvalidDataException) { passed++; return; }
    throw new InvalidOperationException("Принят повреждённый архив: " + name);
}

byte[] CheckPayload(byte method, byte[] input, byte[] payload)
{
    byte[] archive = [(byte)(0xA0 | method), 0, 0, 0, 0, .. payload];
    BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(1), Crc32.Compute(input));
    Require(ArchiveCodec.Decompress(archive).AsSpan().SequenceEqual(input), $"Метод {method}");
    Reject(archive[..^1], "обрезан поток");
    Reject([.. archive, 0], "лишний байт");
    archive[1] ^= 1;
    Reject(archive, "неверная контрольная сумма");
    archive[1] ^= 1;
    return archive;
}

// Случайные границы счётчиков, разные размеры записей, префикс и хвост.
foreach (int width in new[] { 2, 3, 4, 7, 8, 12, 16, 31, 32, 63, 64 })
foreach (int prefix in new[] { 0, 16 })
foreach (int tail in new[] { 0, 1, width - 1 })
{
    var bytes = new byte[width * 301 + prefix + tail];
    random.NextBytes(bytes);
    ulong position = ulong.MaxValue - 300;
    for (int i = 0; i < 301; i++)
    {
        var row = bytes.AsSpan(prefix + i * width, width);
        position += (uint)random.Next(30, 35);
        BinaryPrimitives.WriteUInt16LittleEndian(row, (ushort)(65530 + i));
        if (width >= 4) BinaryPrimitives.WriteUInt16BigEndian(row[2..], (ushort)(257 - i));
        if (width >= 8) BinaryPrimitives.WriteUInt64BigEndian(row, position);
        if (width >= 16) BinaryPrimitives.WriteUInt64LittleEndian(row[8..], position);
        if (width > 16) row[^1] = row[0];
    }

    var packed = PackedRecords.TryEncode(bytes, width, prefix, int.MaxValue)!;
    var archive = CheckPayload(10, bytes, packed);
    var invalid = (byte[])archive.Clone();
    invalid[10] = 0;
    Reject(invalid, "нулевая ширина записи");
    invalid = (byte[])archive.Clone();
    invalid[15 + prefix] = 129;
    Reject(invalid, "ссылка из первого поля");
    var (columns, mask) = RecordShuffleAdaptive.PredictColumns(bytes, width);
    if (mask != 0) RecordShuffleAdaptive.ApplySecond(columns, mask, false);
    Require(RecordShuffleAdaptive.Decode(columns, 1 << 20).AsSpan().SequenceEqual(bytes), "Вторые разности");
}

// Каждую операцию декодера проверяем независимо от того, выберет ли её оптимизатор.
foreach (int size in new[] { 1, 2, 4, 8 })
foreach (int order in new[] { 0, 64 })
foreach (int mode in new[] { 0, 16, 32, 48 })
{
    if ((size == 8 && mode == 0) || (size == 1 && order == 64)) continue;
    int width = Math.Max(2, size);
    var source = new byte[width * 100];
    var numbers = new uint[100];
    int start = mode switch { 0 => 0, 32 => 2, _ => 1 };
    ulong a = 0, b = 0;
    for (int i = 0; i < 100; i++)
    {
        int step = random.Next(-7, 8);
        uint token = (uint)random.Next(256);
        ulong n = mode switch
        {
            16 => unchecked(b + (ulong)step),
            32 => unchecked(2 * b - a + (ulong)step),
            48 => b ^ token,
            _ => token
        };
        numbers[i] = mode is 16 or 32 ? unchecked(0x80000000u + (uint)step) : token;
        for (int j = 0; j < size; j++)
            source[i * width + (order == 0 ? j : size - 1 - j)] = (byte)(n >> (j * 8));
        (a, b) = (b, n);
    }
    using var output = new MemoryStream();
    using var writer = new BinaryWriter(output);
    writer.Write((byte)0);
    writer.Write(source.Length);
    writer.Write((byte)width);
    writer.Write(new byte[] { 0, 0, 0, 2, (byte)(size | order | mode) });
    for (int i = 0; i < start; i++) writer.Write(source.AsSpan(i * width, size));
    CsvIntegerColumn.Write(writer, numbers.AsSpan(start));
    if (size == 1)
    {
        writer.Write((byte)1);
        CsvIntegerColumn.Write(writer, new uint[100]);
    }
    CheckPayload(10, source, output.ToArray());
}

foreach (int length in new[] { 1, 2, 15, 16, 127, 128, 255, 256, 4097, 65537 })
foreach (int kind in Enumerable.Range(0, 7))
{
    uint previous = uint.MaxValue - 5;
    var source = new uint[length];
    for (int i = 0; i < length; i++)
    {
        source[i] = kind switch
        {
            0 => (uint)(i % 7),
            1 => (uint)random.Next(103),
            2 => unchecked(previous + (uint)random.Next(-5, 9)),
            3 => (uint)random.NextInt64(1L << 32),
            4 => i % 99 == 0 ? (uint)i : 42,
            5 => (uint)(i + 1),
            _ => uint.MaxValue
        };
        previous = source[i];
    }
    using var output = new MemoryStream();
    using var writer = new BinaryWriter(output);
    bool extended = CsvIntegerColumn.Write(writer, source);
    output.Position = 0;
    using var reader = new BinaryReader(output);
    var restored = new uint[length];
    CsvIntegerColumn.Read(reader, restored, extended);
    Require(source.SequenceEqual(restored) && output.Position == output.Length, $"Числа {length}/{kind}");
}

foreach (string separator in new[] { "\n", "\r\n" })
foreach (bool final in new[] { true, false })
{
    string[] lines = ["id,city,qty,price,total", "0001,\"a,b\",3,2,6", "0002,,01,0002,2"];
    var csv = Encoding.UTF8.GetBytes(string.Join(separator, lines) + (final ? separator : ""));
    Require(ArchiveCodec.Decompress(ArchiveCodec.Compress(csv)).SequenceEqual(csv), "Кавычки и пустые поля");
    var list = new List<string> { "id,date,city,product,qty,price,total,manager" };
    for (int i = 0; i < 800; i++)
    {
        int price = i % 23 == 0 ? 12345 : 40 + (i % 3);
        var time = new DateTime(2024, 2, 28).AddMinutes(i * 5);
        list.Add($"{i},{time:yyyy-MM-dd HH:mm},C{i % 9},T{i % 7},3,{price},{3 * price},M{i % 9}");
    }
    var sales = Encoding.UTF8.GetBytes(string.Join(separator, list) + (final ? separator : ""));
    CheckPayload(12, sales, CsvPackedSales.TryEncode(sales, sales.Length)!);

    foreach (string[] amounts in new[]
    {
        new[] { "-21474836.48", "21474836.47", "0.00", "-0.01", "1.20" },
        new[] { "0.000000001", "-0.123456789", "2.000000000" },
        new[] { "-0.00", "01.20", "12.3", "1.23456", "0", "" }
    })
    {
        var body = Enumerable.Range(0, 400).Select(i => $"{i},{amounts[i % amounts.Length]}");
        var numbers = Encoding.UTF8.GetBytes("id,price" + separator + string.Join(separator, body) +
            (final ? separator : ""));
        var columns = CsvColumns.TryEncode(numbers)!;
        var payload = CsvPackedIntegers.TryEncode(columns, int.MaxValue, out _, allowDictionary: true)!;
        CheckPayload(9, numbers, payload);
    }
}

var words = Encoding.UTF8.GetBytes("  " + string.Concat(Enumerable.Repeat("ёЖ\tHello  кот,\r\n ", 200)));
CheckPayload(2, words, PackedWords.TryEncode(words, words.Length)!);
var rows = Enumerable.Range(0, 900).Select(i => $"{{\"код\":{i},\"x\":\"a\\\"b\",\"n\":1.00}}");
byte[] json = [0, 10, 255, .. Encoding.UTF8.GetBytes("[ " + string.Join(",\n", rows) + " ]\n")];
CheckPayload(14, json, JsonPackedRows.TryEncode(json, json.Length)!);
foreach (int length in new[] { 16, 127, 128, 4095, 8192, 16384, 262144, 1048576 })
{
    var sparse = new byte[length];
    CheckPayload(6, sparse, SparseBytes.TryEncode(sparse, length)!);
    for (int i = 0; i < length; i += random.Next(8, 297))
        sparse[i] = (byte)random.Next(1, 256);
    sparse[^1] = 67;
    if (SparseBytes.TryEncode(sparse, length) is { } distances)
        CheckPayload(6, sparse, distances);
    sparse.AsSpan(length / 3, length / 3).Fill(137);
    if (SparseBytes.TryEncode(sparse, length) is { } repeated)
        CheckPayload(6, sparse, repeated);
}
Console.WriteLine($"Проверок пройдено: {passed}");
