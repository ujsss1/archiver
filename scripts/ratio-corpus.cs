#:property PublishAot=false
// Синтетическая выборка. Параметры: новая папка, начальное значение, [large].
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

if (args.Length < 2 || Directory.Exists(args[0]))
    throw new ArgumentException("Укажи новую папку и начальное значение генератора");
string root = args[0];
int seed = int.Parse(args[1]);
var rng = new Random(seed);
var salt = new Random(seed + 1);
Directory.CreateDirectory(Path.Combine(root, "plain"));
Directory.CreateDirectory(Path.Combine(root, "prefixed"));
int index = 0;
void Save(string name, byte[] bytes)
{
    File.WriteAllBytes(Path.Combine(root, "plain", name), bytes);
    byte[] prefix = new byte[16];
    salt.NextBytes(prefix);
    if (index++ % 2 == 0) prefix[0] = 0;
    else prefix[5] = 10;
    using var file = File.Create(Path.Combine(root, "prefixed", name));
    file.Write(prefix);
    file.Write(bytes);
}

if (args.Length == 3 && args[2] == "large")
{
    var noise = new byte[100_000_000];
    rng.NextBytes(noise);
    Save("large-noise.bin", noise);
    Save("large-counter.bin", Records(100_000_000, 16));
    return;
}

byte[] Text(int length, bool russian)
{
    var subjects = (russian ? "поезд город ветер сторож автобус прохожий кот сад" :
        "station river bicycle engineer house wind ship moon musician visitor").Split(' ');
    var actions = (russian ? "исчез появился замер остался" :
        "stopped appeared disappeared turned moved rested").Split(' ');
    var places = (russian ? "у дома|за поворотом|в тумане|на рассвете" :
        "outside the window|in the evening|near the quiet market|in the fog|after the rain").Split('|');
    var output = new StringBuilder();
    int current = 0;
    while (current < length)
    {
        string noun = subjects[rng.Next(subjects.Length)];
        string verb = actions[rng.Next(actions.Length)];
        string place = places[rng.Next(places.Length)];
        string line = russian ? $"И снова {noun} {verb} {place}. " : $"The {noun} {verb} {place}. ";
        if (rng.Next(5) == 0) line = line.TrimEnd() + "\n";
        int size = Encoding.UTF8.GetByteCount(line);
        if (current + size > length) break;
        output.Append(line);
        current += size;
    }
    return Encoding.UTF8.GetBytes(output.Append(' ', length - current).ToString());
}

byte[] Table(int length, bool sales)
{
    var time = new DateTime(2026, 1, 1);
    int meter = 40000, id = 0;
    var text = new StringBuilder(sales ? "id,date,city,product,qty,price,total,manager\n" : "index,meter,status\r\n");
    while (text.Length < length)
    {
        time = time.AddMinutes(rng.Next(1, 20));
        int product = rng.Next(32), city = rng.Next(12), qty = rng.Next(1, 21);
        int manager = seed % 2 == 0 ? rng.Next(18) : city * 3 + rng.Next(3);
        int price = product * 40 + 500 + rng.Next(seed % 2 == 0 ? 80 : 3 + product);
        meter += rng.Next(-10, 11);
        string row = sales
            ? $"{id},{time:yyyy-MM-dd HH:mm},C{city},T{product},{qty},{price},{qty * price},M{manager}\n"
            : $"{id},{meter},{rng.Next(16)}\r\n";
        if (text.Length + row.Length > length) break;
        text.Append(row);
        id++;
    }
    // Уточняем размер, сохраняя все строки и поля.
    int pos = sales ? text.ToString().IndexOf(",C", StringComparison.Ordinal) + 1 : 0;
    text.Insert(pos, new string('x', length - text.Length));
    return Encoding.ASCII.GetBytes(text.ToString());
}

byte[] Json(int length, bool compact)
{
    var text = new StringBuilder("[");
    for (int i = 0; ; i++)
    {
        string item = $"{{\"id\":{i},\"city\":\"T{rng.Next(23)}\",\"value\":{rng.Next(5000)},\"active\":{(i % 3 == 0 ? "false" : "true")}}}";
        if (i > 0) item = (compact ? "," : ",\n  ") + item;
        if (text.Length + item.Length >= length) break;
        text.Append(item);
    }
    return Encoding.ASCII.GetBytes(text.Append(']').ToString().PadRight(length));
}

byte[] Records(int length, int width)
{
    var data = new byte[length];
    rng.NextBytes(data);
    int value = 65520;
    for (int pos = 0, i = 0; pos <= length - width; pos += width, i++)
    {
        var row = data.AsSpan(pos, width);
        value += rng.Next(-2, 4);
        BinaryPrimitives.WriteUInt32LittleEndian(row, (uint)(1700000000 + i * 60));
        BinaryPrimitives.WriteUInt16LittleEndian(row[4..], (ushort)value);
        row[6] = (byte)(i % 24);
        if (width >= 12) BinaryPrimitives.WriteInt32BigEndian(row[8..], i * 5000);
        if (width >= 16) BinaryPrimitives.WriteInt32LittleEndian(row[12..], value);
    }
    return data;
}

byte[] Sparse(int length, bool clustered)
{
    var data = new byte[length];
    if (clustered) rng.NextBytes(data.AsSpan(length / 3, 1250));
    else for (int i = 0; i < 600; i++) data[rng.Next(length)] = (byte)rng.Next(1, 256);
    return data;
}

// Простой корректный PNG в оттенках серого. Размер доводим служебным блоком tEXt.
byte[] Png(int length, int side)
{
    using var file = new MemoryStream();
    file.Write([137, 80, 78, 71, 13, 10, 26, 10]);
    void Number(uint n)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, n);
        file.Write(bytes);
    }
    void Chunk(string type, byte[] bytes)
    {
        Number((uint)bytes.Length);
        byte[] chunk = [.. Encoding.ASCII.GetBytes(type), .. bytes];
        file.Write(chunk);
        uint crc = uint.MaxValue;
        foreach (byte value in chunk)
        {
            crc ^= value;
            for (int j = 0; j < 8; j++)
                crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xEDB88320u : 0u);
        }
        Number(~crc);
    }
    Chunk("IHDR", [0, 0, 0, (byte)side, 0, 0, 0, (byte)side, 8, 0, 0, 0, 0]);
    using var compressed = new MemoryStream();
    using (var z = new ZLibStream(compressed, CompressionLevel.Optimal, true))
    {
        var line = new byte[side + 1];
        for (int i = 0; i < side; i++)
        {
            rng.NextBytes(line.AsSpan(1));
            z.Write(line);
        }
    }
    Chunk("IDAT", compressed.ToArray());
    int padding = length - (int)file.Length - 24;
    Chunk("tEXt", Encoding.ASCII.GetBytes("Note\0".PadRight(padding, 'x')));
    Chunk("IEND", []);
    return file.ToArray();
}

Save("ru-1.txt", Text(184408, true));
Save("ru-2.txt", Text(61522, true));
Save("en-1.txt", Text(245760, false));
Save("en-2.txt", Text(20480, false));
Save("table-1.csv", Table(390890, true));
Save("table-2.csv", Table(117713, false));
Save("data-1.json", Json(223012, true));
Save("data-2.json", Json(33525, false));
Save("records-1.bin", Records(409600, seed % 2 == 0 ? 8 : 16));
Save("records-2.bin", Records(65536, 12));
Save("records-3.bin", Records(8192, 8));
Save("zeros-1.dat", Sparse(262144, false));
Save("zeros-2.dat", Sparse(16384, true));
Save("image-1.png", Png(12703, 110));
Save("image-2.png", Png(6226, 76));
Save("small-1.txt", Text(431, true));
Save("small-2.txt", Text(1000, false));
Save("one.bin", [0xC6]);
Save("empty.bin", []);
var random = new byte[65536];
rng.NextBytes(random);
Save("noise.bin", random);
