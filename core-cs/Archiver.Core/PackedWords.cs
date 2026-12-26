using System.Text;

// Словарь самодостаточен. Все байты между пробелами, включая переводы строк,
// считаем частью слова. Пустое слово сохраняет повторные и крайние пробелы.
internal static class PackedWords
{
    private const int MaxBytes = 1 << 20;
    private const int MaxEntries = 8192;
    private const int ContextFlag = 0x8000;
    private const int LineFlag = 0x4000;

    public static byte[]? TryEncode(byte[] data, int limit)
    {
        var plain = Pack(data, limit, 0);
        int lines = data.AsSpan().Count((byte)'\n');
        if (lines < 2 || data.Length + 2 * lines > MaxBytes) return plain;
        // Перевод строки становится отдельным словом. Исходные пробелы сохраняются.
        var expanded = new byte[data.Length + 2 * lines];
        int pos = 0;
        foreach (byte value in data)
        {
            if (value == '\n') expanded[pos++] = (byte)' ';
            expanded[pos++] = value;
            if (value == '\n') expanded[pos++] = (byte)' ';
        }
        return Pack(expanded, plain?.Length ?? limit, LineFlag) ?? plain;
    }

    private static byte[]? Pack(byte[] data, int limit, int flags)
    {
        int count = data.AsSpan().Count((byte)' ') + 1;
        if (count < 32 || count > MaxBytes / 2 || data.Length > MaxBytes) return null;
        var index = new Dictionary<string, uint>(StringComparer.Ordinal);
        var ids = new uint[count];
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write((byte)0);
        writer.Write(data.Length);
        writer.Write(count);
        writer.Write((ushort)0);
        int pos = 0;
        ReadOnlySpan<byte> bytes = data;
        foreach (var range in bytes.Split((byte)' '))
        {
            var word = bytes[range];
            // Latin1 однозначно сопоставляет каждому байту один символ ключа.
            string key = Encoding.Latin1.GetString(word);
            if (!index.TryGetValue(key, out uint id))
            {
                if (index.Count >= MaxEntries || output.Length + word.Length >= limit) return null;
                id = (uint)index.Count;
                index.Add(key, id);
                writer.Write7BitEncodedInt(word.Length);
                writer.Write(word);
            }
            ids[pos++] = id;
        }
        long start = output.Length;
        CsvIntegerColumn.Write(writer, ids);
        if (index.Count <= 256 && count >= 128 && output.Length - start > 20)
        {
            var tokens = Array.ConvertAll(ids, id => (byte)id);
            var stream = Codec.Compress(tokens, new WordIdModel());
            if (stream.Length < output.Length - start)
            {
                output.SetLength(start);
                writer.Write(stream);
                flags |= ContextFlag;
            }
        }
        if (output.Length >= limit) return null;
        output.Position = 9;
        writer.Write((ushort)(flags | index.Count));
        return output.ToArray();
    }

    public static byte[] Decode(byte[] archive, int offset)
    {
        using var input = new MemoryStream(archive, offset + 1, archive.Length - offset - 1);
        using var reader = new BinaryReader(input);
        int length = reader.ReadInt32();
        int count = reader.ReadInt32();
        int header = reader.ReadUInt16();
        int size = header & ~(ContextFlag | LineFlag);
        if (length is < 1 or > MaxBytes || count is < 32 or > MaxBytes / 2 ||
            count > length + 1 || size is < 1 or > MaxEntries || size > count)
            throw new InvalidDataException("Неверные размеры словаря текста");
        var words = new byte[size][];
        int remaining = length - count + 1;
        for (int i = 0; i < size; i++)
        {
            int n = reader.Read7BitEncodedInt();
            if (n < 0 || n > remaining) throw new InvalidDataException("Неверная длина слова");
            words[i] = new byte[n];
            input.ReadExactly(words[i]);
            remaining -= n;
        }
        var ids = new uint[count];
        if ((header & ContextFlag) != 0)
        {
            var stream = archive.AsSpan(offset + 1 + (int)input.Position);
            if (size > 256 || Codec.ReadDecompressedLength(stream, out int skip) != count)
                throw new InvalidDataException("Неверный размер потока слов");
            var tokens = new byte[count];
            Codec.Decompress(stream[skip..], tokens, new WordIdModel());
            for (int i = 0; i < count; i++) ids[i] = tokens[i];
        }
        else
        {
            CsvIntegerColumn.Read(reader, ids, allowCycles: true);
            if (input.Position != input.Length) throw new InvalidDataException("Лишние данные после словаря");
        }
        var result = new byte[length];
        int pos = 0;
        for (int i = 0; i < count; i++)
        {
            uint id = ids[i];
            if (id >= size || (i > 0 && pos >= length)) throw new InvalidDataException("Неверный индекс слова");
            if (i > 0) result[pos++] = (byte)' ';
            if (words[id].Length > length - pos) throw new InvalidDataException("Переполнение текста");
            words[id].CopyTo(result, pos);
            pos += words[id].Length;
        }
        if (pos != length) throw new InvalidDataException("Не совпала длина текста");
        if ((header & LineFlag) != 0)
        {
            int written = 0;
            for (int i = 0; i < length; i++)
            {
                if (result[i] == '\n')
                {
                    if (written == 0 || result[written - 1] != ' ' || i + 1 >= length || result[i + 1] != ' ')
                        throw new InvalidDataException("Повреждён разделитель строк");
                    result[written - 1] = (byte)'\n';
                    i++;
                }
                else result[written++] = result[i];
            }
            return result[..written];
        }
        return result;
    }

    // Уточняем общую частоту бита по предыдущему слову, затем по паре слов.
    // Пока наблюдений мало, преобладает прогноз более короткого контекста.
    private sealed class WordIdModel : IModel
    {
        private readonly int[] counts = new int[(1 + 257 + 4096) * 512];
        private int last = 256, one = 257 * 512, two = 258 * 512;
        private int prefix = 1;

        private int Estimate(int start, int prior, int weight)
        {
            int slot = start + 2 * prefix;
            int total = counts[slot] + counts[slot + 1];
            return (int)(((long)counts[slot + 1] * 65536 + weight * prior) / (total + weight));
        }

        public int Predict()
        {
            int global = Estimate(0, 32768, 1);
            int local = Estimate(one, global, 2);
            return Math.Clamp(Estimate(two, local, 12), 1, 65535);
        }

        public void Update(int bit)
        {
            int slot = 2 * prefix + bit;
            counts[slot]++;
            counts[one + slot]++;
            counts[two + slot]++;
            prefix = slot;
            if (prefix < 256) return;
            int id = prefix - 256;
            one = (id + 1) * 512;
            two = (258 + ((last * 257 + id) & 4095)) * 512;
            last = id;
            prefix = 1;
        }
    }
}
