// Арифметический кодер и простые контекстные модели.

// Модель предсказывает следующий бит: вероятность единицы от 1 до 65535 (из 65536).
interface IModel
{
    int Predict();
    void Update(int bit);
}

// ---------- Блок 1. Арифметический кодер ----------
// Держим отрезок [low, high]. Каждый бит сужает его пропорционально вероятности:
// чем увереннее и вернее предсказание, тем меньше сужение и тем меньше места занимает бит.
static class Codec
{
    public static byte[] Compress<TModel>(ReadOnlySpan<byte> data, TModel model)
        where TModel : IModel
    {
        var output = new byte[data.Length + data.Length / 8 + 1024];
        var size = 0;

        // В начале архива записываем исходный размер, чтобы распаковка знала, когда остановиться.
        // По 7 бит в байте, старший бит = «дальше есть ещё байт»: до 127 Б — 1 байт, до 16 КБ — 2, до 256 МБ — 4
        var remaining = (ulong)data.Length;

        while (remaining >= 0x80)
        {
            output[size++] = (byte)(remaining | 0x80);
            remaining >>= 7;
        }

        output[size++] = (byte)remaining;

        var low = 0u;
        var high = 0xFFFFFFFFu;

        foreach (var value in data)
        {
            for (var shift = 7; shift >= 0; shift--)
            {
                var bit = (value >> shift) & 1;
                var middle = low + (uint)(((ulong)(high - low) * (ulong)model.Predict()) >> 16);

                // Без if: при bit = 1 маска из одних единиц и high = middle, при bit = 0 маска нулевая и low = middle + 1.
                // Процессору не надо угадывать, куда пойдёт условие, а угадывает он здесь часто неверно.
                var mask = 0u - (uint)bit;
                high = (middle & mask) | (high & ~mask);
                low = (low & mask) | ((middle + 1) & ~mask);

                model.Update(bit);

                // Старшие байты границ совпали: они уже точно известны, отправляем их в архив
                while (((low ^ high) & 0xFF000000u) == 0)
                {
                    if (size == output.Length)
                    {
                        Array.Resize(ref output, output.Length * 2);
                    }

                    output[size++] = (byte)(high >> 24);
                    low <<= 8;
                    high = (high << 8) | 255;
                }
            }
        }

        // Дописываем нижнюю границу целиком, этого хватит, чтобы распаковка попала в отрезок
        if (size + 4 > output.Length)
        {
            Array.Resize(ref output, output.Length + 4);
        }

        for (var i = 0; i < 4; i++)
        {
            output[size++] = (byte)(low >> 24);
            low <<= 8;
        }

        Array.Resize(ref output, size);
        return output;
    }

    internal static int ReadDecompressedLength(ReadOnlySpan<byte> archive, out int position)
    {
        // Битый архив может «заявить» любой размер: не даём ему выделить гигантский массив
        const long MaxLength = 1L << 30;

        var length = 0L;
        position = 0;

        for (var shift = 0; ; shift += 7)
        {
            if (position == archive.Length || shift > 35)
            {
                throw new InvalidDataException("Архив обрезан или размер записан неверно");
            }

            var part = archive[position++];
            length |= (long)(part & 0x7F) << shift;

            if (part < 0x80)
            {
                break;
            }
        }

        if (length > MaxLength)
        {
            throw new InvalidDataException($"Неправдоподобный размер файла в архиве: {length}");
        }

        return (int)length;
    }

    public static void Decompress<TModel>(ReadOnlySpan<byte> archive, Span<byte> result, TModel model)
        where TModel : IModel
    {
        var position = 0;

        var low = 0u;
        var high = 0xFFFFFFFFu;
        var code = 0u;

        if (archive.Length < 4) throw new InvalidDataException("Обрезано начало арифметического потока");
        for (var i = 0; i < 4; i++)
        {
            code = (code << 8) | archive[position++];
        }

        for (var index = 0; index < result.Length; index++)
        {
            var value = 0;

            for (var shift = 0; shift < 8; shift++)
            {
                var middle = low + (uint)(((ulong)(high - low) * (ulong)model.Predict()) >> 16);
                var bit = code <= middle ? 1 : 0;

                var mask = 0u - (uint)bit;
                high = (middle & mask) | (high & ~mask);
                low = (low & mask) | ((middle + 1) & ~mask);

                model.Update(bit);
                value = (value << 1) | bit;

                while (((low ^ high) & 0xFF000000u) == 0)
                {
                    low <<= 8;
                    high = (high << 8) | 255;
                    if (position == archive.Length) throw new InvalidDataException("Обрезан арифметический поток");
                    code = (code << 8) | archive[position++];
                }
            }

            result[index] = (byte)value;
        }
        // Кодер завершает каждый блок четырьмя байтами нижней границы.
        if (position != archive.Length || code != low)
            throw new InvalidDataException("Неверное завершение арифметического потока");
    }
}

// ---------- Блок 2. Простая модель: частоты байтов без контекста ----------
sealed class Order0Model : IModel
{
    private readonly ushort[] probabilities = new ushort[256];
    private int partialByte = 1; // уже известные биты текущего байта с ведущей единицей

    public Order0Model()
    {
        Array.Fill(probabilities, (ushort)32768);
    }

    public int Predict()
    {
        return Math.Clamp((int)probabilities[partialByte], 32, 65535 - 32);
    }

    public void Update(int bit)
    {
        var probability = (int)probabilities[partialByte];
        probability += bit == 1 ? (65535 - probability) >> 5 : -(probability >> 5);
        probabilities[partialByte] = (ushort)probability;

        partialByte = partialByte * 2 + bit;

        if (partialByte >= 256)
        {
            partialByte = 1;
        }
    }
}

// ---------- Блок 3. Контекстная модель со смешиванием ----------
// Несколько предсказателей смотрят на разное число предыдущих байтов (1, 2, 3, 4, 6, плюс без контекста).
// Маленькая нейросеть-смеситель учится на лету, кому из них сейчас верить.
sealed class ContextMixingModel : IModel
{
    private const int HashedCount = 5;
    private const int InputCount = HashedCount + 1;
    private const int TableBits = 23;

    // Сколько младших битов истории берёт каждый контекст
    private static readonly ulong[] ContextMasks =
    {
        0xFFUL, 0xFFFFUL, 0xFFFFFFUL, 0xFFFFFFFFUL, 0xFFFFFFFFFFFFUL,
    };

    private static readonly int[] StretchTable = BuildStretchTable();
    private static readonly int[] SquashTable = BuildSquashTable();

    // Все таблицы контекстов в одном массиве: у контекста i участок с (i << TableBits)
    private readonly ushort[] tables = new ushort[HashedCount << TableBits];
    private readonly ushort[] order0 = new ushort[256];
    private readonly uint[] hashes = new uint[HashedCount];
    private readonly int[] nibbleStarts = new int[HashedCount];
    private readonly int[] slots = new int[HashedCount];
    private readonly int[] inputs = new int[Fast.MixerWidth];
    private readonly int[] weights = new int[256 * Fast.MixerWidth];

    private ulong history;
    private int partialByte = 1;
    private int partialNibble = 1; // известные биты текущего полубайта с ведущей единицей: от 1 до 15
    private int bitCount;
    private int mixedProbability = 2048; // 12 бит

    public ContextMixingModel()
    {
        Array.Fill(tables, (ushort)32768);
        Array.Fill(order0, (ushort)32768);
        Array.Fill(weights, 16000);
        FindNibbleStarts();
    }

    public int Predict()
    {
        // Fast.At — доступ без проверки границ: индексы берутся по маске таблиц.
        // Счётчики одного полубайта лежат рядом (блок из 16), поэтому в память ходим раз на 4 бита, а не на каждый
        // Независимые адреса пяти контекстов.
        var s0 = Fast.At(nibbleStarts, 0) + partialNibble;
        var s1 = Fast.At(nibbleStarts, 1) + partialNibble;
        var s2 = Fast.At(nibbleStarts, 2) + partialNibble;
        var s3 = Fast.At(nibbleStarts, 3) + partialNibble;
        var s4 = Fast.At(nibbleStarts, 4) + partialNibble;

        // Читаем счётчики до обращения к StretchTable.
        var p0 = Fast.At(tables, s0) >> 4;
        var p1 = Fast.At(tables, s1) >> 4;
        var p2 = Fast.At(tables, s2) >> 4;
        var p3 = Fast.At(tables, s3) >> 4;
        var p4 = Fast.At(tables, s4) >> 4;

        // Сохраняем адреса для последующего обучения.
        Fast.At(slots, 0) = s0;
        Fast.At(slots, 1) = s1;
        Fast.At(slots, 2) = s2;
        Fast.At(slots, 3) = s3;
        Fast.At(slots, 4) = s4;

        Fast.At(inputs, 0) = Fast.At(StretchTable, p0);
        Fast.At(inputs, 1) = Fast.At(StretchTable, p1);
        Fast.At(inputs, 2) = Fast.At(StretchTable, p2);
        Fast.At(inputs, 3) = Fast.At(StretchTable, p3);
        Fast.At(inputs, 4) = Fast.At(StretchTable, p4);

        Fast.At(inputs, HashedCount) = Fast.At(StretchTable, Fast.At(order0, partialByte) >> 4);

        // Смеситель: взвешенная сумма предсказаний, набор весов зависит от известных битов байта
        var weightStart = partialByte * Fast.MixerWidth;
        var sum = 0L;

        for (var i = 0; i < InputCount; i++)
        {
            sum += (long)Fast.At(weights, weightStart + i) * Fast.At(inputs, i);
        }

        var stretched = (int)Math.Clamp(sum >> 16, -2047L, 2047L);
        mixedProbability = Fast.At(SquashTable, stretched + 2048);
        return mixedProbability << 4;
    }

    public void Update(int bit)
    {
        // Обучение смесителя: сдвигаем веса в сторону тех, кто оказался прав
        var error = (bit << 12) - mixedProbability;
        var weightStart = partialByte * Fast.MixerWidth;

        Fast.UpdateWeights(
            weights, weightStart, inputs, InputCount, error);

        for (var i = 0; i < HashedCount; i++)
        {
            ref var cell = ref Fast.At(tables, Fast.At(slots, i));
            cell = (ushort)(cell - (cell >> 4) + bit * 4095);
        }

        ref var zeroCell = ref Fast.At(order0, partialByte);
        zeroCell = (ushort)(zeroCell - (zeroCell >> 5) + bit * 2047);

        partialByte = partialByte * 2 + bit;
        partialNibble = partialNibble * 2 + bit;
        bitCount++;

        if (bitCount == 8)
        {
            history = (history << 8) | (byte)partialByte;
            partialByte = 1;
            partialNibble = 1;
            bitCount = 0;

            for (var i = 0; i < HashedCount; i++)
            {
                var hash = ((history & ContextMasks[i]) + (ulong)i + 1) * 0x9E3779B97F4A7C15UL;
                hashes[i] = (uint)(hash >> 32);
            }

            FindNibbleStarts();
        }
        else if (bitCount == 4)
        {
            partialNibble = 1;
            FindNibbleStarts();
        }
    }

    // Начало блока из 16 счётчиков для текущего полубайта: зависит от контекста и уже известных битов байта
    private void FindNibbleStarts()
    {
        var mix = (uint)partialByte * 0x2F0B4C87u;

        for (var i = 0; i < HashedCount; i++)
        {
            var slot = (int)(((hashes[i] ^ mix) * 0x9E3779B1u) >> (32 - TableBits)) & ~15;
            nibbleStarts[i] = (i << TableBits) + slot;
        }
    }

    // stretch(p) = ln(p / (1 - p)): переводит вероятность в удобную для смешивания шкалу
    private static int[] BuildStretchTable()
    {
        var table = new int[4096];

        for (var i = 0; i < table.Length; i++)
        {
            var probability = (i + 0.5) / 4096;
            table[i] = (int)Math.Clamp(Math.Round(Math.Log(probability / (1 - probability)) * 256), -2047, 2047);
        }

        return table;
    }

    // squash — обратное преобразование: из шкалы смешивания обратно в вероятность
    private static int[] BuildSquashTable()
    {
        var table = new int[4096];

        for (var i = 0; i < table.Length; i++)
        {
            table[i] = Math.Clamp(
                (int)(4096 / (1 + Math.Exp(-(i - 2048) / 256.0))),
                1, 4095);
        }

        return table;
    }
}

// ---------- Блочный режим: большой файл сжимается кусками на нескольких ядрах ----------
// Каждый блок сжимается своей моделью независимо, поэтому блоки можно сжимать и распаковывать одновременно.
// Цена — модель каждого блока учится с нуля, сжатие чуть хуже (около 1 %).
//
// Формат: [число блоков][сжатый размер каждого блока, кроме последнего][блоки подряд]
// Числа записаны по 7 бит в байте, как размер файла в Codec.
static class BlockCodec
{
    private const int MaxBlocks = 64; // защита от битого архива: больше блоков мы никогда не пишем

    public static byte[] Compress<TModel>(
        byte[] data, int blocks, Func<TModel> newModel)
        where TModel : IModel
    {
        var blockSize = (data.Length + blocks - 1) / blocks;
        var parts = new byte[blocks][];

        Parallel.For(0, blocks, i =>
        {
            var start = Math.Min(i * blockSize, data.Length);
            var length = Math.Min(blockSize, data.Length - start);
            parts[i] = Codec.Compress(data.AsSpan(start, length), newModel());
        });

        using var output = new MemoryStream();
        WriteNumber(output, (ulong)blocks);

        for (var i = 0; i < blocks - 1; i++)
        {
            WriteNumber(output, (ulong)parts[i].Length);
        }

        foreach (var part in parts)
        {
            output.Write(part);
        }

        return output.ToArray();
    }

    // Один блок уже сжат (проба на маленьком файле): только добавляем заголовок
    public static byte[] WrapSingle(byte[] stream)
    {
        var result = new byte[stream.Length + 1];
        result[0] = 1;
        stream.CopyTo(result, 1);
        return result;
    }

    public static byte[] Decompress<TModel>(
        ReadOnlyMemory<byte> payload, Func<TModel> newModel,
        Func<int, long> estimateModelBytes, int parallelLimit)
        where TModel : IModel
    {
        var position = 0;
        var blocks = ReadNumber(payload.Span, ref position);

        if (blocks < 1 || blocks > MaxBlocks)
        {
            throw new InvalidDataException($"Неправдоподобное число блоков: {blocks}");
        }

        // Проверяем границы и распакованные размеры блоков до запуска моделей
        var starts = new int[blocks];
        var lengths = new int[blocks];
        var sizes = new long[blocks - 1];
        var outputOffsets = new int[blocks + 1];
        var largestDecodedBlock = 0;

        for (var i = 0; i < blocks - 1; i++)
        {
            sizes[i] = ReadNumber(payload.Span, ref position);
        }

        for (var i = 0; i < blocks; i++)
        {
            var length = i < blocks - 1 ? sizes[i] : payload.Length - position;

            if (length < 0 || length > payload.Length - position)
            {
                throw new InvalidDataException("Архив обрезан: блок выходит за конец данных");
            }

            var decodedLength = Codec.ReadDecompressedLength(
                payload.Span.Slice(position, (int)length), out var headerLength);
            if (decodedLength > Array.MaxLength - outputOffsets[i])
            {
                throw new InvalidDataException("Неправдоподобный размер файла в архиве");
            }

            starts[i] = position + headerLength;
            lengths[i] = (int)length - headerLength;
            outputOffsets[i + 1] = outputOffsets[i] + decodedLength;
            largestDecodedBlock = Math.Max(largestDecodedBlock, decodedLength);
            position += (int)length;
        }

        var outputLength = outputOffsets[(int)blocks];
        var availableForModels = Archiver.ArchiveCodec.DecompressionBudgetBytes - payload.Length - outputLength;
        var bytesPerWorker = estimateModelBytes(largestDecodedBlock);
        if (availableForModels < bytesPerWorker)
        {
            throw new InvalidDataException("Для распаковки архива требуется слишком много памяти");
        }

        var parallelism = (int)Math.Min(parallelLimit, availableForModels / bytesPerWorker);
        var result = new byte[outputLength];

        Parallel.For(0, (int)blocks, new ParallelOptions { MaxDegreeOfParallelism = parallelism }, i =>
        {
            var output = result.AsSpan(outputOffsets[i], outputOffsets[i + 1] - outputOffsets[i]);
            Codec.Decompress(payload.Span.Slice(starts[i], lengths[i]), output, newModel());
        });

        return result;
    }

    private static void WriteNumber(Stream output, ulong value)
    {
        while (value >= 0x80)
        {
            output.WriteByte((byte)(value | 0x80));
            value >>= 7;
        }

        output.WriteByte((byte)value);
    }

    private static long ReadNumber(ReadOnlySpan<byte> data, ref int position)
    {
        var value = 0L;

        for (var shift = 0; ; shift += 7)
        {
            if (position == data.Length || shift > 35)
            {
                throw new InvalidDataException("Архив обрезан или число записано неверно");
            }

            var part = data[position++];
            value |= (long)(part & 0x7F) << shift;

            if (part < 0x80)
            {
                return value;
            }
        }
    }
}
