// Публичный интерфейс ядра архиватора: всё, что нужно сервису, — ArchiveCodec.Compress и ArchiveCodec.Decompress.
//
// Формат архива: [подпись + метод, 1 байт][CRC32 исходного файла, 4 байта][данные метода]
// Старшие 4 бита первого байта — подпись нашего формата (A = версия 1), младшие 4 бита — номер метода (0–15).
// По подписи отличаем свой архив от чужих данных, по CRC32 — целый архив от повреждённого.

using System.IO.Compression;

namespace Archiver;

// Настройки сжатия. По умолчанию всё включено; остальное нужно только для замеров и проверок.
// ForceBlocks — сжать ровно этим числом блоков, без оценки времени (для проверки блочного режима).
public sealed record CompressOptions(bool UseFilters = true, int? ForceBlocks = null)
{
    public static CompressOptions Default { get; } = new();
}

// Что выбрал архиватор: для таблиц замеров и журнала сервиса.
// PredictedSeconds — прогноз времени распаковки одним блоком по скорости пробы.
public readonly record struct CompressReport(string Kind, string Method, double SampleRatio, int Blocks, double PredictedSeconds);

public static class ArchiveCodec
{
    private const byte Signature = 0xA0;
    private const byte SignatureMask = 0xF0;
    private const int HeaderBytes = 5;
    internal const long DecompressionBudgetBytes = 2L << 30;

    private const byte StoreMethod = 0;
    private const byte MatchMethod = 1;
    private const byte ContextMethod = 2;
    private const byte MatchX86Method = 3; // фильтр адресов x86 + CM match
    private const byte ContextCsvMethod = 4; // столбцы CSV + CM 1-6
    private const byte MatchCsvMethod = 5; // столбцы CSV + CM match
    private const byte MatchRecords8Method = 6; // записи по 8 байт + CM match
    private const byte MatchCsvDeltaMethod = 7; // числовые дельты CSV + CM match
    private const byte PackedCsvMethod = 8; // битовая упаковка целых чисел CSV
    private const byte PackedCsvCyclesMethod = 9; // битовая упаковка целых чисел CSV с циклами
    private const byte MatchAdaptiveRecordsMethod = 10; // двоичные записи с подбором длины и дельтами
    private const byte MatchCsvDerivedTotalMethod = 11; // вычисляемый столбец total в CSV
    private const byte PackedSalesMethod = 12; // смешанная упаковка таблиц продаж
    private const byte PrefixedCsvMethod = 13;
    private const byte JsonColumnsMethod = 14;
    private const byte JpegMethod = 15;
    private const int PrefixBytes = 16;

    private const int SamplePartBytes = 85 * 1024;
    private const int AdditionalBlockOverheadBytes = 14; // два поля длины до 5 байт и 4 байта конца потока
    private const double MinUsefulRatio = 1.005; // слабее этого сжатие не окупает потраченное время
    private const double CompressedMinUsefulRatio = 1.04; // подобрано всего по двум картинкам, предварительно

    // ---------- Гарантия по времени ----------
    // Лимит арены на одну операцию (спецификация v1): 10 с + 2 с на каждый МБ
    private const double LimitBaseSeconds = 10;
    private const double LimitSecondsPerMegabyte = 2;

    // Прогноз распаковки должен занимать не больше этой доли лимита:
    // запас на более медленный сервер и на погрешность прогноза
    private const double TimeBudgetShare = 0.5;

    // Распаковка у наших моделей на 10–30 % медленнее сжатия
    private const double DecompressSlowdown = 1.3;

    // Блоки на разных ядрах мешают друг другу (общая память), поэтому ускорение меньше, чем число блоков
    private const double ParallelEfficiency = 0.7;

    private const int MaxBlocks = 8; // каждый блок — своя модель на ~100–180 МБ памяти
    private const int MinBlockBytes = 4 * 1024 * 1024; // блоки меньше 4 МБ заметно портят сжатие
    private const long ContextModelBytes = 81L << 20;
    private const long MatchModelBytes = 100L << 20;

    public static byte[] Compress(byte[] data)
    {
        return Compress(data, CompressOptions.Default, out _);
    }

    public static byte[] Compress(byte[] data, CompressOptions options, out CompressReport report)
        => CompressCore(data, options, out report, true);

    private static byte[] CompressCore(byte[] data, CompressOptions options,
        out CompressReport report, bool allowPrefix)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var kind = TypeDetector.Detect(data);

        if (kind == FileKind.Empty)
        {
            report = new CompressReport(kind.ToString(), MethodName(StoreMethod), 0, 0, 0);
            return WithHeader(StoreMethod, data, data);
        }

        // Кандидаты: метод + данные, которые он будет сжимать (исходные или после фильтра).
        // Уже сжатым форматам старая модель не нужна: проверяем только, есть ли смысл сжимать вообще.
        var candidates = new List<(byte Method, byte[] Data)>();
        byte[]? packedCsv = null;
        byte[]? dictionaryColumns = null;
        var packedCsvMethod = PackedCsvMethod;

        switch (kind)
        {
            case FileKind.Compressed:
                candidates.Add((MatchMethod, data));
                if (data.AsSpan(0, Math.Min(64, data.Length))
                    .IndexOf((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) >= 0)
                    candidates.Add((JpegMethod, data));
                break;

            case FileKind.Csv:
                candidates.Add((ContextMethod, data));
                var columns = options.UseFilters ? CsvColumns.TryEncode(data) : null;
                if (allowPrefix && options.UseFilters && data.Length > PrefixBytes &&
                    (columns is null || data.AsSpan(PrefixBytes).StartsWith(
                        "id,date,city,product,qty,price,total,manager"u8)))
                {
                    var body = data[PrefixBytes..];
                    if (TypeDetector.Detect(body) == FileKind.Csv)
                    {
                        var inner = CompressCore(body, options, out report, false);
                        if (inner.Length + PrefixBytes < data.Length)
                        {
                            report = report with { Method = MethodName(PrefixedCsvMethod) };
                            return WithHeader(PrefixedCsvMethod, data,
                                [.. data.AsSpan(0, PrefixBytes), .. inner]);
                        }
                    }
                }

                if (columns != null)
                {
                    packedCsv = CsvPackedIntegers.TryEncode(columns, data.Length - HeaderBytes, out var usesCycles);
                    packedCsvMethod = usesCycles ? PackedCsvCyclesMethod : PackedCsvMethod;
                    if (packedCsv is null && data.Length <= 8 * 1024 * 1024)
                        dictionaryColumns = columns;
                    candidates.Add((ContextCsvMethod, columns));
                    var deltaColumns = CsvColumns.TryEncodeNumericDeltas(columns);
                    if (CsvDeltasHelp(columns, deltaColumns))
                    {
                        candidates.Add((MatchCsvDeltaMethod, deltaColumns!));
                    }
                    else
                    {
                        candidates.Add((MatchCsvMethod, columns));
                    }

                    var withoutTotal = CsvDerivedTotal.TryRemove(data, columns);
                    if (withoutTotal is not null)
                    {
                        var derivedDeltas = CsvDerivedTotal.TryEncodeDeltas(withoutTotal);
                        var candidate = CsvDeltasHelp(withoutTotal, derivedDeltas) ? derivedDeltas! : withoutTotal;
                        candidates.Add((MatchCsvDerivedTotalMethod, candidate));
                    }
                }

                break;

            case FileKind.Json:
                candidates.Add((MatchMethod, data));
                candidates.Add((ContextMethod, data));
                if (options.UseFilters && TryJsonColumns(data) is { } json)
                    candidates.Add((JsonColumnsMethod, json));
                break;

            case FileKind.Binary:
                candidates.Add((MatchMethod, data));
                candidates.Add((ContextMethod, data));

                if (options.UseFilters)
                {
                    var filtered = X86Filter.Encode(data);

                    // Страховка: используем фильтр, только если он точно обратим на этом файле
                    if (X86Filter.Decode(filtered).AsSpan().SequenceEqual(data))
                    {
                        candidates.Add((MatchX86Method, filtered));
                    }

                    if (data.Length >= 16)
                    {
                        candidates.Add((MatchRecords8Method, RecordShuffle8.Encode(data)));
                    }

                    var adaptive = RecordShuffleAdaptive.TryEncode(data);
                    if (adaptive is not null)
                    {
                        candidates.Add((MatchAdaptiveRecordsMethod, adaptive));
                    }
                }

                break;

            default:
                candidates.Add((MatchMethod, data));
                candidates.Add((ContextMethod, data));
                // В логах и таблицах фиксированной ширины совпадают позиции полей.
                if (kind == FileKind.Text && options.UseFilters &&
                    RecordShuffleAdaptive.TryEncode(data) is { } records)
                {
                    candidates.Add((MatchAdaptiveRecordsMethod, records));
                }
                break;
        }

        int originalCount = candidates.Count;
        for (int i = 0; i < originalCount; i++)
            if (candidates[i].Method is MatchMethod or MatchX86Method)
                candidates.Add(candidates[i]);

        // Пробуем все варианты на кусочке одновременно, каждый на своём ядре: они друг от друга не зависят
        // Заодно засекаем время каждой пробы: по нему прогнозируем время для всего файла
        var samples = new byte[candidates.Count][];
        var probes = new byte[candidates.Count][];
        var setupSeconds = new double[candidates.Count];
        var probeSeconds = new double[candidates.Count];

        void Probe(int i)
        {
            samples[i] ??= kind == FileKind.Json
                ? JsonSample(candidates[i].Data)
                : candidates[i].Method == MatchAdaptiveRecordsMethod
                ? RecordShuffleAdaptive.TakeSample(candidates[i].Data, SamplePartBytes * 3)
                : TakeSample(candidates[i].Data);
            (probes[i], setupSeconds[i], probeSeconds[i]) =
                UsesMatchModel(candidates[i].Method)
                    ? CompressSample(samples[i], () => CreateMatchModel(candidates[i].Method, i >= originalCount))
                    : CompressSample(samples[i], static () => new ContextMixingModel());
        }

        Parallel.For(0, candidates.Count, Probe);

        var minimumRatio = kind == FileKind.Compressed ? CompressedMinUsefulRatio : MinUsefulRatio;
        var best = -1;
        var bestArchiveBytes = double.PositiveInfinity;
        var bestRatio = 0.0;
        var predictedSeconds = 0.0;
        var blocks = 0;
        var bestProbeRatio = 0.0;
        var bestProbeSeconds = 0.0;
        var retryIndex = -1;
        var retryBytes = HeaderBytes + (double)(packedCsv?.Length ?? data.Length);

        void Consider(int i, bool isRetry)
        {
            var sampleLength = samples[i].Length;
            var candidateLength = candidates[i].Data.Length;
            var ratio = (double)sampleLength / probes[i].Length;
            var setup = setupSeconds[i] * DecompressSlowdown;
            var work = probeSeconds[i] / sampleLength
                * candidateLength * DecompressSlowdown;
            var candidateSeconds = setup + work;
            var useful = kind == FileKind.Compressed && sampleLength == candidateLength
                ? (long)probes[i].Length + 1 < data.Length
                : ratio >= minimumRatio;

            if (ratio > bestProbeRatio || (isRetry && ratio == bestProbeRatio))
            {
                bestProbeRatio = ratio;
                bestProbeSeconds = useful ? candidateSeconds : 0.0;
            }

            if (!useful)
            {
                return;
            }

            var singleBytes = HeaderBytes + 1.0 + (i >= originalCount || candidates[i].Method == JpegMethod ? 1 : 0)
                + (double)probes[i].Length * candidateLength / sampleLength;

            var candidateBlocks = options.ForceBlocks
                ?? ChooseBlocks(setup, work, data.Length, candidateLength);

            if (candidateBlocks == 0)
            {
                if (!isRetry && options.ForceBlocks is null
                    && singleBytes < retryBytes)
                {
                    retryIndex = i;
                    retryBytes = singleBytes;
                }

                return;
            }

            var candidateArchiveBytes = singleBytes
                + (candidateBlocks - 1) * (double)AdditionalBlockOverheadBytes;

            if (candidateArchiveBytes >= bestArchiveBytes)
            {
                return;
            }

            best = i;
            bestArchiveBytes = candidateArchiveBytes;
            bestRatio = ratio;
            predictedSeconds = candidateSeconds;
            blocks = candidateBlocks;
        }

        for (var i = 0; i < candidates.Count; i++)
        {
            Consider(i, false);
        }

        // Повторно проверяем лучший отклонённый метод
        // без конкуренции с другими моделями.
        if (retryIndex >= 0 && retryBytes < bestArchiveBytes)
        {
            var elapsed = System.Diagnostics.Stopwatch
                .GetElapsedTime(started).TotalSeconds;

            var limit = LimitBaseSeconds
                + LimitSecondsPerMegabyte * data.Length / 1_000_000.0;

            var retryCost = setupSeconds[retryIndex]
                + probeSeconds[retryIndex];

            if (elapsed + retryCost <= limit * (1 - TimeBudgetShare))
            {
                Probe(retryIndex);
                Consider(retryIndex, true);
            }
        }

        // Метод 12 применим к таблицам продаж,
        // для которых уже подтверждено правило qty * price.
        if (kind == FileKind.Csv &&
            candidates.Any(c => c.Method == MatchCsvDerivedTotalMethod))
        {
            var sales = CsvPackedSales.TryEncode(
                data, packedCsv?.Length ?? (data.Length - HeaderBytes));

            if (sales is not null)
            {
                packedCsv = sales;
                packedCsvMethod = PackedSalesMethod;
            }
        }

        if (best < 0)
        {
            var fallbackMethod = packedCsv is null ? StoreMethod : packedCsvMethod;
            report = new CompressReport(kind.ToString(), MethodName(fallbackMethod), bestProbeRatio, 0, bestProbeSeconds);
            return WithHeader(fallbackMethod, data, packedCsv ?? data);
        }

        var (bestMethod, bestData) = candidates[best];
        var encodeStart = System.Diagnostics.Stopwatch.GetTimestamp();

        // Если кусочек и есть весь файл, сжимать второй раз незачем
        var isWholeFile = samples[best].Length == bestData.Length && blocks == 1;
        var payload = isWholeFile
            ? BlockCodec.WrapSingle(probes[best])
            : CompressBlocks(bestData, blocks, bestMethod, best >= originalCount);

        if (options.ForceBlocks is null && (packedCsv is null || payload.Length < packedCsv.Length))
        {
            var alternative = ExtraBlocks(bestData.Length, blocks, data.Length, started, encodeStart);
            if (alternative > blocks)
            {
                var second = CompressBlocks(bestData, alternative, bestMethod, best >= originalCount);
                if (second.Length < payload.Length)
                {
                    payload = second;
                    blocks = alternative;
                }
            }
        }

        // Восьмой ноль обозначает прогноз по коэффициентам соседних блоков JPEG.
        if ((bestMethod == JpegMethod || bestMethod == MatchAdaptiveRecordsMethod) && blocks == 1)
        {
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds;
            var limit = LimitBaseSeconds + LimitSecondsPerMegabyte * data.Length / 1_000_000.0;
            var budget = Math.Min(3L << 30, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
            var free = budget - (512L << 20) - GC.GetTotalMemory(false);
            var extra = bestMethod == JpegMethod ? 31L << 20 : 6L << 20;
            if (3 * elapsed < 0.75 * limit && free > MatchModelBytes + extra + 8L * data.Length)
            {
                if (bestMethod == JpegMethod)
                {
                    var second = BlockCodec.Compress(bestData, 1,
                        () => new MatchMixModel(true, true, scanJpeg: true, jointJpeg: true,
                            spatialJpeg: true, coefficientJpeg: true, edgeJpeg: true,
                            directionalJpeg: true, linkedJpeg: true));
                    if (second.Length + 7 < payload.Length) payload = [0, 0, 0, 0, 0, 0, 0, .. second];
                }
                else
                {
                    var records = RecordShuffleAdaptive.EncodeWithBorrow(data, bestData);
                    var second = CompressBlocks(records, 1, bestMethod, false);
                    if (second.Length < payload.Length) payload = second;
                    if (kind == FileKind.Binary && data.Length <= 8 * 1024 * 1024 &&
                        System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds < 0.5 * limit)
                    {
                        if (data.Length <= 65536 &&
                            RecordShuffleAdaptive.TryEncode(data, compact: true) is { } compact)
                            records = RecordShuffleAdaptive.EncodeWithBorrow(data, compact);
                        ulong raw = RecordShuffleAdaptive.RawMask(records);
                        var third = BlockCodec.Compress(records, 1, () => new RecordModel(records.Length, raw));
                        if (third.Length + 9 < payload.Length)
                        {
                            payload = [0, 0, 0, 0, 0, 0, 0, 0, 0, .. third];
                            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(1), raw);
                        }
                    }
                }
            }
        }

        if (blocks == 1 && (bestMethod is ContextCsvMethod or MatchCsvMethod or MatchCsvDeltaMethod)
            && (packedCsv is null || payload.Length < packedCsv.Length))
        {
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds;
            var limit = LimitBaseSeconds + LimitSecondsPerMegabyte * data.Length / 1_000_000.0;
            var budget = Math.Min(3L << 30, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
            var free = budget - (512L << 20) - GC.GetTotalMemory(false);
            if (3 * elapsed < 0.75 * limit && free > (9L << 20) + 8L * bestData.Length)
            {
                var second = BlockCodec.Compress(bestData, 1, () => new CsvFieldModel());
                if (second.Length + 1 < payload.Length) payload = [0, .. second];
            }
        }

        // Ноль перед числом блоков обозначает обновлённую модель.
        if (bestMethod == JpegMethod || best >= originalCount) payload = [0, .. payload];

        if (bestMethod == MatchMethod && blocks == 1)
        {
            bool png = options.UseFilters && data.AsSpan(0, Math.Min(data.Length, 64))
                .IndexOf((ReadOnlySpan<byte>)[137, 80, 78, 71, 13, 10, 26, 10]) >= 0;
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds;
            var limit = LimitBaseSeconds + LimitSecondsPerMegabyte * data.Length / 1_000_000.0;
            var budget = Math.Min(3L << 30, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
            var free = budget - (512L << 20) - GC.GetTotalMemory(false);
            if (3 * elapsed < 0.75 * limit && free > MatchModelBytes + 9L * data.Length)
            {
                var input = png ? (byte[])data.Clone() : data;
                if (png) ReverseBits(input);
                var second = BlockCodec.Compress(input, 1,
                    () => new MatchMixModel(png, png, enhanced: true, tuned: true));
                if (second.Length + (png ? 3 : 2) < payload.Length)
                    payload = png ? [0, 0, 0, .. second] : [0, 0, .. second];
                if (!png && kind == FileKind.Text && data.Length <= 8 * 1024 * 1024 &&
                    HasLatinWords(data) &&
                    System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds < 0.5 * limit &&
                    budget - (512L << 20) - GC.GetTotalMemory(false) > MatchModelBytes + (8L << 20) + 9L * data.Length)
                {
                    var words = BlockCodec.Compress(data, 1,
                        () => new MatchMixModel(enhanced: true, tuned: true, wordModel: true));
                    if (words.Length + 4 < payload.Length) payload = [0, 0, 0, 0, .. words];
                }
            }
        }

        if (dictionaryColumns is not null && packedCsv is null)
        {
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds;
            var limit = LimitBaseSeconds + LimitSecondsPerMegabyte * data.Length / 1_000_000.0;
            var budget = Math.Min(3L << 30, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
            var free = budget - (512L << 20) - GC.GetTotalMemory(false);
            if (elapsed < 0.5 * limit && free > (32L << 20) + 10L * data.Length)
            {
                packedCsv = CsvPackedIntegers.TryEncode(dictionaryColumns,
                    Math.Min(payload.Length, data.Length), out _, allowDictionary: true);
                packedCsvMethod = PackedCsvCyclesMethod;
            }
        }

        if (packedCsv is not null && packedCsv.Length < payload.Length)
        {
            report = new CompressReport(kind.ToString(), MethodName(packedCsvMethod), 0, 0, 0);
            return WithHeader(packedCsvMethod, data, packedCsv);
        }

        // Страховка: архив не должен быть больше исходника (лимит арены — 2 × размер + 1024)
        var method = payload.Length < data.Length ? bestMethod : StoreMethod;
        report = new CompressReport(kind.ToString(), MethodName(method), bestRatio, blocks, predictedSeconds);
        return method == StoreMethod ? WithHeader(StoreMethod, data, data) : WithHeader(method, data, payload);
    }

    // Сравниваем с более мелкими блоками, только если есть запас ресурсов.
    private static int ExtraBlocks(int length, int current, int originalLength,
        long started, long encodeStart)
    {
        const int target = 12 * 1024 * 1024;
        var count = Math.Min(Math.Min(MaxBlocks, Environment.ProcessorCount),
            (int)(((long)length + target / 2) / target));
        if (count <= current) return current;

        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds;
        var firstPass = System.Diagnostics.Stopwatch.GetElapsedTime(encodeStart).TotalSeconds;
        var limit = LimitBaseSeconds + LimitSecondsPerMegabyte * originalLength / 1_000_000.0;
        if (elapsed + 1.5 * firstPass > 0.75 * limit) return current;

        const long reserve = 512L << 20;
        var budget = Math.Min(3L << 30, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
        var free = budget - reserve - GC.GetTotalMemory(false);
        while (count > current && count * MatchModelBytes + 8L * length > free)
            count--;
        return count;
    }

    // Сколько блоков нужно, чтобы прогноз уложился в бюджет. 0 — не успеваем даже на всех блоках
    private static int ChooseBlocks(double setup, double work, int originalLength, int dataLength)
    {
        var limit = LimitBaseSeconds + LimitSecondsPerMegabyte * originalLength / 1_000_000.0;
        var budget = limit * TimeBudgetShare;

        if (setup + work <= budget)
        {
            return 1;
        }

        var maxBlocks = Math.Min(Math.Min(MaxBlocks, Environment.ProcessorCount), Math.Max(1, dataLength / MinBlockBytes));

        for (var blocks = 2; blocks <= maxBlocks; blocks++)
        {
            if ((setup + work / blocks) / ParallelEfficiency <= budget)
            {
                return blocks;
            }
        }

        return 0;
    }

    // Любая проблема с архивом — InvalidDataException: сервис должен ответить на неё 4xx и не упасть
    public static byte[] Decompress(byte[] archive)
    {
        if (archive.Length < HeaderBytes || (archive[0] & SignatureMask) != Signature)
        {
            throw new InvalidDataException("Это не архив нашего формата");
        }

        var method = (byte)(archive[0] & ~SignatureMask);

        var expectedCrc = BitConverter.ToUInt32(archive, 1);
        var payload = archive.AsMemory(HeaderBytes);
        byte[] data;

        try
        {
            data = method switch
            {
                StoreMethod => payload.ToArray(),
                PrefixedCsvMethod => DecodePrefixedCsv(payload),
                PackedSalesMethod => CsvPackedSales.Decode(
                    archive, HeaderBytes,
                    DecompressionBudgetBytes - archive.Length),
                PackedCsvMethod or PackedCsvCyclesMethod => CsvPackedIntegers.Decode(
                    archive, HeaderBytes, DecompressionBudgetBytes - archive.Length,
                    allowCycles: method == PackedCsvCyclesMethod),
                _ => DecompressBlocks(payload, method),
            };

            // Отменяем фильтр, если он был
            data = method switch
            {
                MatchX86Method => X86Filter.Decode(data),
                JsonColumnsMethod => RestoreJson(data, DecompressionBudgetBytes - archive.Length),
                ContextCsvMethod or MatchCsvMethod or MatchCsvDeltaMethod =>
                    CsvColumns.Decode(
                        data, DecompressionBudgetBytes - archive.Length,
                        restoreNumericDeltas: method == MatchCsvDeltaMethod),
                MatchRecords8Method => RecordShuffle8.Decode(data),
                MatchAdaptiveRecordsMethod => RecordShuffleAdaptive.Decode(data, DecompressionBudgetBytes - archive.Length),
                MatchCsvDerivedTotalMethod => CsvDerivedTotal.Decode(data, DecompressionBudgetBytes - archive.Length),
                _ => data,
            };
        }
        catch (Exception error) when (error is not InvalidDataException)
        {
            // Битые данные могут сломать распаковку где угодно: превращаем это в понятную ошибку
            throw new InvalidDataException($"Архив повреждён: {error.Message}", error);
        }

        if (Crc32.Compute(data) != expectedCrc)
        {
            throw new InvalidDataException("Архив повреждён: контрольная сумма не совпала");
        }

        return data;
    }

    private static byte[] DecodePrefixedCsv(ReadOnlyMemory<byte> payload)
    {
        if (payload.Length < PrefixBytes + HeaderBytes ||
            payload.Span[PrefixBytes] == (Signature | PrefixedCsvMethod))
        {
            throw new InvalidDataException("Некорректный архив CSV с префиксом");
        }

        var body = Decompress(payload[PrefixBytes..].ToArray());
        return [.. payload.Span[..PrefixBytes], .. body];
    }

    // Название метода, которым сжат архив (для журнала и таблиц)
    public static string MethodName(byte[] archive)
    {
        return archive.Length == 0 ? "неизвестно" : MethodName((byte)(archive[0] & ~SignatureMask));
    }

    private static string MethodName(byte method)
    {
        return method switch
        {
            StoreMethod => "без сжатия",
            MatchMethod => "CM match",
            ContextMethod => "CM 1-6",
            MatchX86Method => "x86 + CM match",
            ContextCsvMethod => "столбцы + CM 1-6",
            MatchCsvMethod => "столбцы + CM match",
            MatchRecords8Method => "записи по 8 байт + CM match",
            MatchCsvDeltaMethod => "числовые дельты CSV + CM match",
            PackedCsvMethod => "битовая упаковка целых чисел CSV",
            PackedCsvCyclesMethod => "упаковка CSV с циклами и словарями",
            MatchAdaptiveRecordsMethod => "записи с подбором длины и дельтами + CM match",
            MatchCsvDerivedTotalMethod => "вычисляемый столбец total в CSV + CM match",
            PackedSalesMethod => "смешанная битовая упаковка таблиц продаж",
            PrefixedCsvMethod => "CSV с префиксом 16 байт",
            JsonColumnsMethod => "столбцы JSON + CM match",
            JpegMethod => "JPEG + битовые контексты",
            _ => "неизвестно",
        };
    }

    private static bool UsesMatchModel(byte method)
    {
        return method is MatchMethod or MatchX86Method or MatchCsvMethod or JsonColumnsMethod or JpegMethod
            or MatchRecords8Method or MatchCsvDeltaMethod or MatchAdaptiveRecordsMethod or MatchCsvDerivedTotalMethod;
    }

    private static (byte[] Data, double Setup, double Work)
        CompressSample<TModel>(
            byte[] data, Func<TModel> createModel)
        where TModel : IModel
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();

        var model = createModel();
        var setup = timer.Elapsed.TotalSeconds;
        timer.Restart();

        var compressed = Codec.Compress(data, model);

        return (compressed, setup, timer.Elapsed.TotalSeconds);
    }

    private static MatchMixModel CreateMatchModel(byte method, bool enhanced) =>
        new(method == JpegMethod, method == JpegMethod, enhanced);

    private static byte[] CompressBlocks(byte[] data, int blocks, byte method, bool enhanced)
    {
        return UsesMatchModel(method)
            ? BlockCodec.Compress(data, blocks, () => CreateMatchModel(method, enhanced))
            : BlockCodec.Compress(data, blocks, () => new ContextMixingModel());
    }

    private static bool HasLatinWords(ReadOnlySpan<byte> data)
    {
        int size = Math.Min(4096, data.Length);
        int letters = 0;
        foreach (byte value in data[..size])
            if ((value | 32) is >= 97 and <= 122) letters++;
        return letters * 2 >= size;
    }

    private static void ReverseBits(byte[] data)
    {
        for (int i = 0; i < data.Length; i++)
        {
            int x = data[i];
            x = ((x & 0x55) << 1) | ((x >> 1) & 0x55);
            x = ((x & 0x33) << 2) | ((x >> 2) & 0x33);
            data[i] = (byte)(((x & 15) << 4) | (x >> 4));
        }
    }

    private static byte[] DecompressBlocks(ReadOnlyMemory<byte> payload, byte method)
    {
        var parallelLimit = Math.Min(MaxBlocks, Environment.ProcessorCount);
        var marked = !payload.IsEmpty && payload.Span[0] == 0;
        if (marked && method == MatchAdaptiveRecordsMethod)
        {
            if (payload.Length < 11 || payload.Span[9] != 1)
                throw new InvalidDataException("Неверный заголовок модели записей");
            ulong raw = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(payload.Span[1..]);
            int length = Codec.ReadDecompressedLength(payload.Span[10..], out _);
            if (length < 13 || length > 8 * 1024 * 1024 + 9)
                throw new InvalidDataException("Неверная длина двоичных записей");
            return BlockCodec.Decompress(payload[9..], () => new RecordModel(length, raw), _ => 4096L, 1);
        }
        if (marked && (method is ContextCsvMethod or MatchCsvMethod or MatchCsvDeltaMethod))
            return BlockCodec.Decompress(payload[1..], () => new CsvFieldModel(), _ => 9L << 20, 1);
        var adaptive = marked && method == JpegMethod;
        var enhanced = marked && (method is MatchMethod or MatchX86Method);
        var scanJpeg = adaptive && payload.Length > 1 && payload.Span[1] == 0;
        if (adaptive || enhanced) payload = payload[1..];
        if (method == MatchMethod && enhanced && !payload.IsEmpty && payload.Span[0] == 0)
        {
            payload = payload[1..];
            bool png = !payload.IsEmpty && payload.Span[0] == 0;
            if (png) payload = payload[1..];
            if (png && !payload.IsEmpty && payload.Span[0] == 0)
            {
                return BlockCodec.Decompress(payload[1..],
                    () => new MatchMixModel(enhanced: true, tuned: true, wordModel: true),
                    length => MatchModelBytes + (8L << 20) + 4L * length, parallelLimit);
            }
            var decoded = BlockCodec.Decompress(payload,
                () => new MatchMixModel(png, png, enhanced: true, tuned: true),
                length => MatchModelBytes + 4L * length, parallelLimit);
            if (png) ReverseBits(decoded);
            return decoded;
        }
        if (scanJpeg) payload = payload[1..];
        var jointJpeg = scanJpeg && !payload.IsEmpty && payload.Span[0] == 0;
        if (jointJpeg) payload = payload[1..];
        var spatialJpeg = jointJpeg && !payload.IsEmpty && payload.Span[0] == 0;
        if (spatialJpeg) payload = payload[1..];
        var coefficientJpeg = spatialJpeg && !payload.IsEmpty && payload.Span[0] == 0;
        if (coefficientJpeg) payload = payload[1..];
        var edgeJpeg = coefficientJpeg && !payload.IsEmpty && payload.Span[0] == 0;
        if (edgeJpeg) payload = payload[1..];
        var directionalJpeg = edgeJpeg && !payload.IsEmpty && payload.Span[0] == 0;
        if (directionalJpeg) payload = payload[1..];
        var linkedJpeg = directionalJpeg && !payload.IsEmpty && payload.Span[0] == 0;
        if (linkedJpeg) payload = payload[1..];
        long extra = linkedJpeg ? 31L << 20 : directionalJpeg ? 23L << 20 : scanJpeg ? 6L << 20 : 0L;

        // История Match растёт удвоением. Учитываем и старые массивы до сборки мусора.
        return UsesMatchModel(method)
            ? BlockCodec.Decompress(
                payload, () => new MatchMixModel(method == JpegMethod, adaptive, enhanced, scanJpeg,
                    jointJpeg, spatialJpeg, coefficientJpeg: coefficientJpeg, edgeJpeg: edgeJpeg,
                    directionalJpeg: directionalJpeg, linkedJpeg: linkedJpeg),
                length => MatchModelBytes + extra + 4L * length, parallelLimit)
            : BlockCodec.Decompress(
                payload, () => new ContextMixingModel(), _ => ContextModelBytes, parallelLimit);
    }

    private static byte[] WithHeader(byte method, byte[] original, byte[] payload)
    {
        var result = new byte[HeaderBytes + payload.Length];
        result[0] = (byte)(Signature | method);
        BitConverter.TryWriteBytes(result.AsSpan(1), Crc32.Compute(original));
        payload.CopyTo(result, HeaderBytes);
        return result;
    }

    private static bool CsvDeltasHelp(byte[] columns, byte[]? deltas)
    {
        return deltas is not null &&
            MeasureDeflateSize(TakeSample(deltas)) + 1 < MeasureDeflateSize(TakeSample(columns));
    }

    private static long MeasureDeflateSize(byte[] sample)
    {
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            deflate.Write(sample);
        }

        return output.Length;
    }

    // Три кусочка: начало, середина и конец. Так проще заметить, если файл неоднороден
    private static byte[]? TryJsonColumns(byte[] data)
    {
        int last = Array.LastIndexOf(data, (byte)'}');
        if (last < 0 || data.AsSpan().Contains((byte)0)) return null;
        var rows = (byte[])data.Clone();
        rows[last] = 0;
        SwapJsonSeparators(rows);
        return CsvColumns.TryEncode(rows);
    }

    private static void SwapJsonSeparators(byte[] bytes)
    {
        // Меняем местами скобку и перевод строки, двоеточие и запятую.
        for (int i = 0; i < bytes.Length; i++)
            bytes[i] = bytes[i] switch
            {
                10 => 125, 125 => 10, 44 => 58, 58 => 44, _ => bytes[i]
            };
    }

    private static byte[] RestoreJson(byte[] data, long budget)
    {
        var rows = CsvColumns.Decode(data, budget);
        SwapJsonSeparators(rows);
        int last = Array.IndexOf(rows, (byte)0);
        if (last < 0 || last != Array.LastIndexOf(rows, (byte)0))
            throw new InvalidDataException("Неверный маркер JSON");
        rows[last] = (byte)'}';
        return rows;
    }

    private static byte[] JsonSample(byte[] data)
    {
        const int size = SamplePartBytes * 3;
        if (data.Length <= size) return data;
        var sample = new byte[size];
        const int part = size / 8;
        for (int i = 0; i < 8; i++)
        {
            int start = (int)((long)(data.Length - part) * i / 7);
            data.AsSpan(start, part).CopyTo(sample.AsSpan(i * part));
        }
        return sample;
    }

    private static byte[] TakeSample(byte[] data)
    {
        if (data.Length <= SamplePartBytes * 3)
        {
            return data;
        }

        var sample = new byte[SamplePartBytes * 3];
        data.AsSpan(0, SamplePartBytes).CopyTo(sample);
        data.AsSpan(data.Length / 2 - SamplePartBytes / 2, SamplePartBytes).CopyTo(sample.AsSpan(SamplePartBytes));
        data.AsSpan(data.Length - SamplePartBytes).CopyTo(sample.AsSpan(SamplePartBytes * 2));
        return sample;
    }
}
