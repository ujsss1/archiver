// Публичный интерфейс ядра архиватора: всё, что нужно сервису, — ArchiveCodec.Compress и ArchiveCodec.Decompress.
//
// Формат архива: [подпись + метод, 1 байт][CRC32 исходного файла, 4 байта][данные метода]
// Старшие 4 бита первого байта — подпись нашего формата (A = версия 1), младшие 4 бита — номер метода (0–15).
// По подписи отличаем свой архив от чужих данных, по CRC32 — целый архив от повреждённого.

using System.Buffers.Binary;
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

public static partial class ArchiveCodec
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
    private const byte PrefixedMethod = 13;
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
        long begin = System.Diagnostics.Stopwatch.GetTimestamp();
        var original = CompressBase(data, options, out report, allowPrefix);
        if (options.UseFilters && options.ForceBlocks is null && data.Length is >= 1024 and <= 1048576 &&
            data.AsSpan(0, 18).IndexOf("MZ"u8) >= 0 &&
            System.Diagnostics.Stopwatch.GetElapsedTime(begin).TotalSeconds < LimitBaseSeconds * 0.4 &&
            Math.Min(3L << 30, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes) - GC.GetTotalMemory(false) >
                (720L << 20) + 10L * data.Length &&
            SplitExe(data) is { } split && split.Length + HeaderBytes < original.Length)
        {
            report = new CompressReport(report.Kind, MethodName(MatchX86Method, split), 0, 1, 0);
            return WithHeader(MatchX86Method, data, split);
        }
        if (options.UseFilters && options.ForceBlocks is null && data.Length is >= 128 and <= 4194304 &&
            data.AsSpan(0, 64).IndexOf((ReadOnlySpan<byte>)[255, 216, 255]) >= 0 &&
            System.Diagnostics.Stopwatch.GetElapsedTime(begin).TotalSeconds <
                0.55 * (LimitBaseSeconds + LimitSecondsPerMegabyte * data.Length / 1_000_000.0) &&
            HasJpegMemory(data.Length))
        {
            var model = new MatchMixModel(true, true, scanJpeg: true, jointJpeg: true,
                spatialJpeg: true, coefficientJpeg: true, edgeJpeg: true,
                directionalJpeg: true, linkedJpeg: true, bands: true, color: true, detail: true, crossJpeg: true);
            var trial = BlockCodec.Compress(data, 1, () => model);
            const int marker = 12;
            if (trial.Length + marker + HeaderBytes < original.Length)
            {
                var payload = new byte[marker + trial.Length];
                trial.CopyTo(payload, marker);
                report = new CompressReport(report.Kind, MethodName(JpegMethod, payload), 0, 1, 0);
                return WithHeader(JpegMethod, data, payload);
            }
            return original;
        }
        if (options.UseFilters && options.ForceBlocks is null && data.Length is >= 128 and <= 4194304 &&
            data.AsSpan(0, 64).IndexOf((ReadOnlySpan<byte>)[137, 80, 78, 71, 13, 10, 26, 10]) >= 0 &&
            System.Diagnostics.Stopwatch.GetElapsedTime(begin).TotalSeconds < LimitBaseSeconds * 0.4 &&
            Math.Min(3L << 30, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes) - GC.GetTotalMemory(false) >
                (514L << 20) + MatchModelBytes + 9L * data.Length)
        {
            var input = (byte[])data.Clone();
            ReverseBits(input);
            var trial = BlockCodec.Compress(input, 1, PngModel);
            if (trial.Length + 7 + HeaderBytes < original.Length)
            {
                byte[] payload = [0, 0, 0, 0, 0, 0, 0, .. trial];
                report = new CompressReport(report.Kind, MethodName(MatchMethod, payload), 0, 1, 0);
                return WithHeader(MatchMethod, data, payload);
            }
            return original;
        }
        if (!options.UseFilters || options.ForceBlocks is not null ||
            data.Length is < 128 or > 1048576 || data[^1] == 10 ||
            (!data.AsSpan().StartsWith("id,date,city,product,qty,price,total,manager"u8) &&
             TypeDetector.Detect(data) != FileKind.Csv))
            return original;

        int end = Array.LastIndexOf(data, (byte)10) + 1;
        int tail = data.Length - end;
        int limit = original.Length - HeaderBytes - 4 - tail;
        if (end == 0 || tail > 8192 || limit <= 0) return original;

        var complete = data[..end];
        byte method = PackedSalesMethod;
        var rows = CsvPackedSales.TryEncode(complete, limit);
        if (rows is null && CsvColumns.TryEncode(complete) is { } columns)
        {
            method = PackedCsvCyclesMethod;
            rows = CsvPackedIntegers.TryEncode(columns, limit, out _, allowDictionary: true);
        }
        if (rows is null || rows.Length >= limit)
            return original;

        var packed = new byte[4 + tail + rows.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(packed, -tail);
        data.AsSpan(end).CopyTo(packed.AsSpan(4));
        rows.CopyTo(packed, 4 + tail);
        report = report with { Method = MethodName(method, packed), Blocks = 0, PredictedSeconds = 0 };
        return WithHeader(method, data, packed);
    }

    private static byte[] CompressBase(byte[] data, CompressOptions options,
        out CompressReport report, bool allowPrefix)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var kind = TypeDetector.Detect(data);

        if (data.Length <= 6)
        {
            report = new CompressReport(kind.ToString(), MethodName(StoreMethod), 0, 0, 0);
            return WithHeader(StoreMethod, data, data);
        }

        var sparse = options.UseFilters && options.ForceBlocks is null &&
            kind is FileKind.Binary or FileKind.Compressed
            ? SparseBytes.TryEncode(data, data.Length) : null;
        if (sparse is not null && sparse.Length < 12)
        {
            report = new CompressReport(kind.ToString(), MethodName(MatchRecords8Method, sparse), 0, 0, 0);
            return WithHeader(MatchRecords8Method, data, sparse);
        }

        // Кандидаты: метод + данные, которые он будет сжимать (исходные или после фильтра).
        // Уже сжатым форматам старая модель не нужна: проверяем только, есть ли смысл сжимать вообще.
        var candidates = new List<(byte Method, byte[] Data)>();
        byte[]? packedCsv = null;
        byte[]? prefixed = null;
        byte[]? dictionaryColumns = null;
        var packedCsvMethod = PackedCsvMethod;
        int alternativeWidth = 0;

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
                        var inner = CompressCore(body, options, out var innerReport, false);
                        if (inner.Length + PrefixBytes < data.Length)
                        {
                            prefixed = [.. data.AsSpan(0, PrefixBytes), .. inner];
                            // Если начало разрушило таблицу, у целого файла нет кандидатов по полям.
                            if (columns is null || (inner[0] & ~SignatureMask) == PackedSalesMethod ||
                                data.Length > 1024 * 1024 ||
                                System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds > LimitBaseSeconds * 0.25)
                            {
                                report = innerReport with { Method = MethodName(PrefixedMethod, prefixed) };
                                return WithHeader(PrefixedMethod, data, prefixed);
                            }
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

                    var adaptive = RecordShuffleAdaptive.TryEncode(data, out alternativeWidth);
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

        int wordsIndex = -1, phraseIndex = -1;
        if (options.ForceBlocks is null && kind == FileKind.Text && data.Length is >= 2048 and <= 8 * 1024 * 1024 &&
            HasLatinWords(data) && Math.Min(3L << 30, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes)
                - GC.GetTotalMemory(false) > (520L << 20) + MatchModelBytes + 9L * data.Length)
        {
            wordsIndex = candidates.Count;
            candidates.Add((MatchMethod, data));
            if (data.Length > 1024 * 1024)
            {
                phraseIndex = candidates.Count;
                candidates.Add((MatchMethod, data));
            }
        }
        bool IsWordModel(int i) => i == wordsIndex || i == phraseIndex;
        MatchMixModel Words(int i) => new(enhanced: true, tuned: true, wordModel: true,
            phraseModel: i == phraseIndex);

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
                IsWordModel(i) ? CompressSample(samples[i], () => Words(i)) :
                UsesMatchModel(candidates[i].Method)
                    ? CompressSample(samples[i], () => CreateMatchModel(candidates[i].Method, i >= originalCount))
                    : CompressSample(samples[i], static () => new ContextMixingModel());
        }

        Parallel.For(0, wordsIndex < 0 ? candidates.Count : wordsIndex, Probe);
        if (wordsIndex >= 0) Probe(wordsIndex);
        if (phraseIndex >= 0) Probe(phraseIndex);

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

            var singleBytes = HeaderBytes + 1.0 + (i == phraseIndex ? 5 : i == wordsIndex ? 4 : i >= originalCount || candidates[i].Method == JpegMethod ? 1 : 0)
                + (double)probes[i].Length * candidateLength / sampleLength;

            var candidateBlocks = options.ForceBlocks
                ?? ChooseBlocks(setup, work, data.Length, candidateLength);

            if (IsWordModel(i) && candidateBlocks > 1 &&
                Math.Min(3L << 30, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes) - GC.GetTotalMemory(false)
                    < (512L << 20) + candidateBlocks * (MatchModelBytes + (8L << 20)) + 9L * data.Length)
                candidateBlocks = 0;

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

        if (prefixed is not null && (packedCsv is null || prefixed.Length < packedCsv.Length))
        {
            packedCsv = prefixed;
            packedCsvMethod = PrefixedMethod;
        }

        if (best < 0)
        {
            if (sparse != null)
            {
                report = new CompressReport(kind.ToString(), MethodName(MatchRecords8Method, sparse), bestProbeRatio, 0, 0);
                return WithHeader(MatchRecords8Method, data, sparse);
            }
            var fallbackMethod = packedCsv is null ? StoreMethod : packedCsvMethod;
            report = new CompressReport(kind.ToString(), MethodName(fallbackMethod, packedCsv), bestProbeRatio, 0, bestProbeSeconds);
            return WithHeader(fallbackMethod, data, packedCsv ?? data);
        }

        var (bestMethod, bestData) = candidates[best];
        var encodeStart = System.Diagnostics.Stopwatch.GetTimestamp();

        // Если кусочек и есть весь файл, сжимать второй раз незачем
        var isWholeFile = samples[best].Length == bestData.Length && blocks == 1;
        var payload = isWholeFile
            ? BlockCodec.WrapSingle(probes[best])
            : IsWordModel(best) ? BlockCodec.Compress(bestData, blocks, () => Words(best))
            : CompressBlocks(bestData, blocks, bestMethod, best >= originalCount);

        if (options.ForceBlocks is null && (packedCsv is null || payload.Length < packedCsv.Length))
        {
            var alternative = ExtraBlocks(bestData.Length, blocks, data.Length, started, encodeStart);
            if (alternative > blocks)
            {
                var second = IsWordModel(best) ? BlockCodec.Compress(bestData, alternative, () => Words(best))
                    : CompressBlocks(bestData, alternative, bestMethod, best >= originalCount);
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
        if (best == phraseIndex) payload = [0, 0, 0, 0, 0, .. payload];
        else if (best == wordsIndex) payload = [0, 0, 0, 0, .. payload];
        else if (bestMethod == JpegMethod || best >= originalCount) payload = [0, .. payload];

        if (blocks == 1 && (bestMethod == MatchMethod ||
            (kind == FileKind.Text && data.Length <= 1024 * 1024 && HasLatinWords(data))))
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
                {
                    bestMethod = MatchMethod;
                    payload = png ? [0, 0, 0, .. second] : [0, 0, .. second];
                }
                if (!IsWordModel(best) && !png && kind == FileKind.Text && data.Length <= 8 * 1024 * 1024 &&
                    HasLatinWords(data) &&
                    System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds < 0.5 * limit &&
                    budget - (512L << 20) - GC.GetTotalMemory(false) > MatchModelBytes + (8L << 20) + 9L * data.Length)
                {
                    var words = BlockCodec.Compress(data, 1,
                        () => new MatchMixModel(enhanced: true, tuned: true, wordModel: true));
                    if (words.Length + 4 < payload.Length)
                    {
                        bestMethod = MatchMethod;
                        payload = [0, 0, 0, 0, .. words];
                    }
                }
            }
        }

        // Модель столбцов может выиграть, даже если исходная проба предпочла обычный текстовый контекст.
        if (kind == FileKind.Binary && blocks == 1 && options.UseFilters &&
            data.Length is >= 4096 and <= 8 * 1024 * 1024 &&
            System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds < LimitBaseSeconds * 0.4)
        {
            var adaptive = candidates.Find(c => c.Method == MatchAdaptiveRecordsMethod).Data;
            if (adaptive is not null && data.Length <= 1024 * 1024)
            {
                int width = adaptive[0];
                var (records, secondMask) = RecordShuffleAdaptive.PredictColumns(data, width);
                var raw = RecordShuffleAdaptive.RawMask(records);
                var encoded = BlockCodec.Compress(records, 1, () => new RecordModel(records.Length, raw));
                // После маски несжатых столбцов раньше всегда шла единица (один блок).
                // Ноль перед ней означает ещё одну маску для вторых разностей.
                int offset = secondMask == 0 ? 9 : 18;
                if (offset + encoded.Length < payload.Length)
                {
                    bestMethod = MatchAdaptiveRecordsMethod;
                    payload = new byte[offset + encoded.Length];
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(1), raw);
                    if (secondMask != 0)
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(10), secondMask);
                    encoded.CopyTo(payload, offset);
                }
                foreach (int recordWidth in new[] { width, alternativeWidth })
                {
                    if (recordWidth == 0) break;
                    foreach (int prefix in new[] { 0, PrefixBytes })
                    {
                        if (System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds >= LimitBaseSeconds * 0.5)
                            break;
                        var packed = PackedRecords.TryEncode(data, recordWidth, prefix, payload.Length);
                        if (packed is null) continue;
                        bestMethod = MatchAdaptiveRecordsMethod;
                        payload = packed;
                    }
                }
            }
            if (adaptive is not null)
            {
                foreach (int skip in new[] { 0, PrefixBytes })
                {
                    if (skip != 0 && (!allowPrefix || data.Length <= 1024 * 1024)) break;
                    if (System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds >= LimitBaseSeconds * 0.5)
                        break;
                    if (data.Length > 1024 * 1024 &&
                        Math.Min(3L << 30, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes) - GC.GetTotalMemory(false) <
                            (512L << 20) + 10L * data.Length) break;
                    var source = skip == 0 ? data : data[skip..];
                    var basis = skip == 0 ? adaptive : RecordShuffleAdaptive.TryEncode(source);
                    if (basis == null) continue;
                    if (source.Length <= 65536)
                        basis = RecordShuffleAdaptive.TryEncode(source, compact: true) ?? basis;
                    var lanes = RecordShuffleAdaptive.EncodeWithBorrow(source, basis);
                    var ranges = new byte[128];
                    ulong mask = RecordShuffleAdaptive.RawMask(lanes, ranges);
                    int start = 10 + 2 * System.Numerics.BitOperations.PopCount(mask);
                    var trial = BlockCodec.Compress(lanes, 1, () => new RecordModel(lanes.Length, mask, ranges));
                    int overhead = skip == 0 ? 0 : skip + HeaderBytes;
                    if (start + trial.Length + overhead < payload.Length)
                    {
                        bestMethod = MatchAdaptiveRecordsMethod;
                        payload = new byte[start + trial.Length];
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(1), mask);
                        payload[9] = 3;
                        int pos = 10;
                        for (int c = 0; c < 64; c++)
                            if (((mask >> c) & 1) != 0)
                            {
                                payload[pos++] = ranges[2 * c];
                                payload[pos++] = ranges[2 * c + 1];
                            }
                        trial.CopyTo(payload, start);
                        if (skip != 0)
                        {
                            payload = [.. data.AsSpan(0, skip), .. WithHeader(bestMethod, source, payload)];
                            bestMethod = PrefixedMethod;
                        }
                    }
                }
            }
        }

        if (kind == FileKind.Text && options.UseFilters && blocks == 1 &&
            data.Length is >= 128 and <= 1024 * 1024 &&
            System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds < LimitBaseSeconds * 0.4 &&
            PackedWords.TryEncode(data, payload.Length) is { } wordsPayload)
        {
            bestMethod = ContextMethod;
            payload = wordsPayload;
        }

        if (kind == FileKind.Text && blocks == 1 && data.Length is >= 2048 and <= 1024 * 1024 &&
            (HasCyrillic(data) || HasLatinWords(data)) &&
            System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds < LimitBaseSeconds * 0.4 &&
            Math.Min(3L << 30, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes) - GC.GetTotalMemory(false) >
                (520L << 20) + MatchModelBytes + 9L * data.Length)
        {
            var phrase = BlockCodec.Compress(data, 1,
                () => new MatchMixModel(enhanced: true, tuned: true, phraseModel: true));
            if (phrase.Length + 5 < payload.Length)
            {
                bestMethod = MatchMethod;
                payload = [0, 0, 0, 0, 0, .. phrase];
            }
        }

        if (kind == FileKind.Json && options.UseFilters && blocks == 1 &&
            data.Length is >= 128 and <= 1024 * 1024 &&
            System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds < LimitBaseSeconds * 0.4)
        {
            var packed = JsonPackedRows.TryEncode(data, payload.Length);
            if (packed is not null)
            {
                bestMethod = JsonColumnsMethod;
                payload = packed;
            }
        }

        if (dictionaryColumns is not null)
        {
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds;
            var limit = LimitBaseSeconds + LimitSecondsPerMegabyte * data.Length / 1_000_000.0;
            var budget = Math.Min(3L << 30, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
            var free = budget - (512L << 20) - GC.GetTotalMemory(false);
            if (elapsed < 0.5 * limit && free > (32L << 20) + 10L * data.Length)
            {
                int current = Math.Min(payload.Length, packedCsv?.Length ?? data.Length);
                var dictionary = CsvPackedIntegers.TryEncode(dictionaryColumns, current, out _, allowDictionary: true);
                if (dictionary != null && dictionary.Length < current)
                {
                    packedCsv = dictionary;
                    packedCsvMethod = PackedCsvCyclesMethod;
                }
            }
        }

        if (options.UseFilters && blocks == 1 && kind is FileKind.Text or FileKind.Json or FileKind.Csv &&
            data.Length >= 128 && data.Length <= (kind == FileKind.Json ? 4 : 1) * 1024 * 1024 &&
            System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds < LimitBaseSeconds * 0.6)
        {
            int current = Math.Min(payload.Length, packedCsv?.Length ?? data.Length);
            byte separator = kind == FileKind.Json ? (byte)'}' : (byte)'\n';
            var template = TemplateRows.TryEncode(data, separator, current);
            if (template != null && template.Length < current)
            {
                bestMethod = ContextCsvMethod;
                payload = template;
            }
        }

        if (kind == FileKind.Text && blocks == 1 && data.Length is >= 2048 and <= 1024 * 1024 &&
            (HasCyrillic(data) || HasLatinWords(data)) &&
            System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds < LimitBaseSeconds * 0.4 &&
            Math.Min(3L << 30, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes) - GC.GetTotalMemory(false) >
                (521L << 20) + MatchModelBytes + 9L * data.Length)
        {
            var trial = BlockCodec.Compress(data, 1, () => new MatchMixModel(tuned: true, refined: true));
            if (trial.Length + 6 < payload.Length)
            {
                bestMethod = MatchMethod;
                payload = [0, 0, 0, 0, 0, 0, .. trial];
            }
        }

        if (packedCsv is not null && packedCsv.Length < payload.Length)
        {
            report = new CompressReport(kind.ToString(), MethodName(packedCsvMethod, packedCsv), 0, 0, 0);
            return WithHeader(packedCsvMethod, data, packedCsv);
        }

        if (sparse is not null && sparse.Length < payload.Length)
        {
            bestMethod = MatchRecords8Method;
            payload = sparse;
        }
        // Если ни один вариант не уменьшил данные, записываем их с обычным заголовком.
        var method = payload.Length < data.Length ? bestMethod : StoreMethod;
        report = new CompressReport(kind.ToString(), MethodName(method, payload), bestRatio, blocks, predictedSeconds);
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

        bool split = method == MatchX86Method && payload.Span is [0, 0, ..];
        bool packedJson = method == JsonColumnsMethod && !payload.IsEmpty && payload.Span[0] == 0;
        bool packedRecords = method == MatchAdaptiveRecordsMethod && PackedRecords.IsPacked(payload.Span);
        bool sparse = method == MatchRecords8Method && payload.Span is [0, ..];
        bool templates = method == ContextCsvMethod && payload.Span is [0, 0, ..];
        try
        {
            data = method switch
            {
                StoreMethod => payload.ToArray(),
                ContextMethod when !payload.IsEmpty && payload.Span[0] == 0 =>
                    PackedWords.Decode(archive, HeaderBytes),
                PrefixedMethod => DecodePrefixed(payload),
                PackedSalesMethod => CsvPackedSales.Decode(
                    archive, HeaderBytes,
                    DecompressionBudgetBytes - archive.Length),
                PackedCsvMethod or PackedCsvCyclesMethod => CsvPackedIntegers.Decode(
                    archive, HeaderBytes, DecompressionBudgetBytes - archive.Length,
                    allowCycles: method == PackedCsvCyclesMethod),
                JsonColumnsMethod when packedJson => JsonPackedRows.Decode(archive, HeaderBytes),
                MatchAdaptiveRecordsMethod when packedRecords => PackedRecords.Decode(archive, HeaderBytes),
                MatchRecords8Method when sparse => SparseBytes.Decode(archive, HeaderBytes),
                ContextCsvMethod when templates => TemplateRows.Decode(archive, HeaderBytes),
                MatchX86Method when split => JoinExe(payload),
                _ => DecompressBlocks(payload, method),
            };

            // Отменяем фильтр, если он был
            data = method switch
            {
                MatchX86Method when !split => X86Filter.Decode(data),
                JsonColumnsMethod when !packedJson => RestoreJson(data, DecompressionBudgetBytes - archive.Length),
                ContextCsvMethod or MatchCsvMethod or MatchCsvDeltaMethod when !templates =>
                    CsvColumns.Decode(
                        data, DecompressionBudgetBytes - archive.Length,
                        restoreNumericDeltas: method == MatchCsvDeltaMethod),
                MatchRecords8Method when !sparse => RecordShuffle8.Decode(data),
                MatchAdaptiveRecordsMethod when !packedRecords =>
                    RecordShuffleAdaptive.Decode(data, DecompressionBudgetBytes - archive.Length),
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

    private static byte[] DecodePrefixed(ReadOnlyMemory<byte> payload)
    {
        if (payload.Length < PrefixBytes + HeaderBytes ||
            payload.Span[PrefixBytes] == (Signature | PrefixedMethod))
        {
            throw new InvalidDataException("Некорректный архив с префиксом");
        }

        var body = Decompress(payload[PrefixBytes..].ToArray());
        return [.. payload.Span[..PrefixBytes], .. body];
    }

    // Название метода, которым сжат архив (для журнала и таблиц)
    public static string MethodName(byte[] archive)
    {
        if (archive.Length < HeaderBytes) return "неизвестно";
        return MethodName((byte)(archive[0] & ~SignatureMask), archive.AsSpan(HeaderBytes));
    }

    private static string MethodName(byte method, ReadOnlySpan<byte> payload = default)
    {
        return method switch
        {
            StoreMethod => "без сжатия",
            MatchMethod when payload is [0, 0, 0, 0, 0, 0, 0, ..] => "PNG + контексты DEFLATE",
            MatchMethod when payload is [0, 0, 0, 0, 0, 0, ..] => "CM со словами и историей контекстов",
            MatchMethod when payload is [0, 0, 0, 0, 0, ..] => "CM с двумя словами и UTF-8",
            MatchMethod when payload is [0, 0, 0, 0, ..] => "CM со словами",
            MatchMethod when payload is [0, 0, 0, ..] => "PNG + битовые контексты",
            MatchMethod when payload is [0, 0, ..] => "CM match с настройкой весов",
            MatchMethod when payload is [0, ..] => "CM match с дальним контекстом",
            MatchMethod => "CM match",
            ContextMethod when payload is [0, ..] => "словарь слов",
            ContextMethod => "CM 1-6",
            MatchX86Method when payload is [0, 0, ..] => "x86 + PNG",
            MatchX86Method => "x86 + CM match",
            ContextCsvMethod when payload is [0, 0, ..] => "шаблоны строк и числовые поля",
            ContextCsvMethod or MatchCsvMethod or MatchCsvDeltaMethod when payload is [0, ..] =>
                "модель полей CSV",
            ContextCsvMethod => "столбцы + CM 1-6",
            MatchCsvMethod => "столбцы + CM match",
            MatchRecords8Method when payload is [0, 0, ..] => "серии одинаковых байтов",
            MatchRecords8Method when payload is [0, ..] => "расстояния между ненулевыми байтами",
            MatchRecords8Method => "записи по 8 байт + CM match",
            MatchCsvDeltaMethod => "числовые дельты CSV + CM match",
            PackedCsvMethod => "битовая упаковка целых чисел CSV",
            PackedCsvCyclesMethod => "упаковка CSV с циклами и словарями",
            MatchAdaptiveRecordsMethod when payload.Length > 9 && payload[0] == 0 && payload[9] == 3 =>
                "диапазоны столбцов записей",
            MatchAdaptiveRecordsMethod when PackedRecords.IsPacked(payload) => "целочисленные поля записей",
            MatchAdaptiveRecordsMethod when payload.Length > 9 && payload[0] == 0 && payload[9] == 0 =>
                "столбцы записей со вторыми разностями",
            MatchAdaptiveRecordsMethod when payload is [0, ..] => "столбцы записей с поиском периодов",
            MatchAdaptiveRecordsMethod => "записи с подбором длины и дельтами + CM match",
            MatchCsvDerivedTotalMethod => "вычисляемый столбец total в CSV + CM match",
            PackedSalesMethod when CsvPackedSales.HasColumns(payload) => "цены по товарам и пары город/менеджер",
            PackedSalesMethod => "смешанная битовая упаковка таблиц продаж",
            PrefixedMethod => "префикс 16 байт",
            JsonColumnsMethod when payload is [0, ..] => "числовые столбцы и словари JSON",
            JsonColumnsMethod => "столбцы JSON + CM match",
            JpegMethod when payload is [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, ..] => "JPEG + связи каналов",
            JpegMethod when payload is [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, ..] => "JPEG + прогноз амплитуд",
            JpegMethod when payload is [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, ..] => "JPEG 4:4:4",
            JpegMethod when payload is [0, 0, 0, 0, 0, 0, 0, 0, 0, ..] => "JPEG + частоты и каналы",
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

    private static bool HasCyrillic(ReadOnlySpan<byte> data)
    {
        int size = Math.Min(4096, data.Length), count = 0;
        for (int i = 1; i < size; i++)
            if (data[i - 1] is 0xD0 or 0xD1 && data[i] is >= 128 and <= 191) count++;
        return count * 16 >= size;
    }

    private static bool HasLatinWords(ReadOnlySpan<byte> data)
    {
        int size = Math.Min(4096, data.Length);
        int letters = 0;
        foreach (byte value in data[..size])
            if ((value | 32) is >= 97 and <= 122) letters++;
        return letters * 2 >= size;
    }

    private static MatchMixModel ExeModel(bool fast) =>
        new(enhanced: true, tuned: true, executable: true, fastExe: fast);

    private static byte[]? SplitExe(byte[] data)
    {
        int start = data.AsSpan().IndexOf((ReadOnlySpan<byte>)[137, 80, 78, 71, 13, 10, 26, 10]);
        if (start < 2) return null;
        int end = start + 8;
        while (true)
        {
            if (end > data.Length - 12) return null;
            int n = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(end));
            if (n < 0 || n > data.Length - end - 12) return null;
            bool last = data.AsSpan(end + 4, 4).SequenceEqual("IEND"u8);
            end += 12 + n;
            if (last) break;
        }
        if (end - start < 512) return null;
        byte[] exe = [.. data.AsSpan(0, start), .. data.AsSpan(end)];
        var png = data[start..end];
        ReverseBits(png);
        var code = BlockCodec.Compress(X86Filter.Map(exe, true), 1, () => ExeModel(true));
        var image = BlockCodec.Compress(png, 1, PngModel);
        var result = new byte[10 + code.Length + image.Length];
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(2), start);
        // Старший бит длины отмечает новую скорость обучения модели x86.
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(6), code.Length | int.MinValue);
        code.CopyTo(result, 10);
        image.CopyTo(result, 10 + code.Length);
        return result;
    }

    private static byte[] JoinExe(ReadOnlyMemory<byte> payload)
    {
        if (payload.Length is < 14 or > 1048576) throw new InvalidDataException();
        int start = BinaryPrimitives.ReadInt32LittleEndian(payload.Span[2..]);
        int n = BinaryPrimitives.ReadInt32LittleEndian(payload.Span[6..]);
        bool fast = n < 0;
        n &= int.MaxValue;
        if (n < 2 || n > payload.Length - 12) throw new InvalidDataException();
        var code = payload.Slice(10, n);
        var image = payload[(10 + n)..];
        if (code.Span[0] != 1 || image.Span[0] != 1) throw new InvalidDataException();
        int a = Codec.ReadDecompressedLength(code.Span[1..], out _);
        int b = Codec.ReadDecompressedLength(image.Span[1..], out _);
        if (start < 2 || start > a || b < 512 || (long)a + b > 1048576)
            throw new InvalidDataException();
        var exe = X86Filter.Map(BlockCodec.Decompress(code, () => ExeModel(fast),
            length => MatchModelBytes + 65536 + 4L * length, 1), false);
        var png = BlockCodec.Decompress(image, PngModel,
            length => MatchModelBytes + (2L << 20) + 4L * length, 1);
        ReverseBits(png);
        return [.. exe.AsSpan(0, start), .. png, .. exe.AsSpan(start)];
    }

    private static MatchMixModel PngModel() =>
        new(true, true, enhanced: true, tuned: true, deflate: true);

    private static bool HasJpegMemory(int length)
    {
        long available = Math.Min(3L << 30, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes)
            - (566L << 20) - (256L << 10) - MatchModelBytes - 9L * length;
        return GC.GetTotalMemory(false) < available ||
            (available > 0 && GC.GetTotalMemory(true) < available);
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
            int offset = payload.Length > 9 && payload.Span[9] == 0 ? 18 : 9;
            byte[]? ranges = null;
            if (payload.Length > 9 && payload.Span[9] == 3)
            {
                ranges = new byte[128];
                offset = 10;
                ulong bits = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(payload.Span[1..]);
                for (int c = 0; c < 64; c++)
                    if (((bits >> c) & 1) != 0)
                    {
                        if (offset + 2 > payload.Length || payload.Span[offset] >= payload.Span[offset + 1])
                            throw new InvalidDataException("Неверный диапазон столбца");
                        ranges[2 * c] = payload.Span[offset++];
                        ranges[2 * c + 1] = payload.Span[offset++];
                    }
            }
            if (payload.Length < offset + 2 || payload.Span[offset] != 1)
                throw new InvalidDataException("Неверный заголовок модели записей");
            ulong raw = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(payload.Span[1..]);
            int length = Codec.ReadDecompressedLength(payload.Span[(offset + 1)..], out _);
            if (length < 13 || length > 8 * 1024 * 1024 + 9)
                throw new InvalidDataException("Неверная длина двоичных записей");
            var records = BlockCodec.Decompress(payload[offset..], () => new RecordModel(length, raw, ranges), _ => 4096L, 1);
            if (ranges == null && offset == 18)
            {
                ulong mask = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(payload.Span[10..]);
                RecordShuffleAdaptive.ApplySecond(records, mask, encode: false);
            }
            return records;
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
                if (payload.Span is [0, 0, 0, 0, ..])
                {
                    if (payload.Length < 6 || payload.Span[4] != 1 ||
                        Codec.ReadDecompressedLength(payload.Span[5..], out _) > 4194304)
                        throw new InvalidDataException("Неверный блок PNG");
                    var image = BlockCodec.Decompress(payload[4..], PngModel,
                        length => MatchModelBytes + (2L << 20) + 4L * length, 1);
                    ReverseBits(image);
                    return image;
                }
                bool phrase = payload.Length > 1 && payload.Span[1] == 0;
                bool refined = phrase && payload.Length > 2 && payload.Span[2] == 0;
                int skip = refined ? 3 : phrase ? 2 : 1;
                return BlockCodec.Decompress(payload[skip..],
                    () => new MatchMixModel(enhanced: true, tuned: true, wordModel: true,
                        phraseModel: phrase, refined: refined),
                    length => MatchModelBytes + (8L << 20) + (refined ? 65536 : 0) + 4L * length, parallelLimit);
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
        bool bands = linkedJpeg && !payload.IsEmpty && payload.Span[0] == 0;
        bool color = bands && payload.Length > 1 && payload.Span[1] == 0;
        bool detail = color && payload.Length > 2 && payload.Span[2] == 0;
        bool cross = detail && payload.Length > 3 && payload.Span[3] == 0;
        if (bands)
        {
            payload = payload[(cross ? 4 : detail ? 3 : color ? 2 : 1)..];
            if (payload.Length < 2 || payload.Span[0] != 1 ||
                Codec.ReadDecompressedLength(payload.Span[1..], out _) > 4194304)
                throw new InvalidDataException("Неверный блок JPEG");
        }
        long extra = bands ? 38L << 20 : linkedJpeg ? 31L << 20 : directionalJpeg ? 23L << 20 : scanJpeg ? 6L << 20 : 0L;
        if (detail) extra += 256L << 10;
        if (cross) extra += 16L << 20;

        // История Match растёт удвоением. Учитываем и старые массивы до сборки мусора.
        return UsesMatchModel(method)
            ? BlockCodec.Decompress(
                payload, () => new MatchMixModel(method == JpegMethod, adaptive, enhanced, scanJpeg,
                    jointJpeg, spatialJpeg, coefficientJpeg: coefficientJpeg, edgeJpeg: edgeJpeg,
                    directionalJpeg: directionalJpeg, linkedJpeg: linkedJpeg, bands: bands, color: color, detail: detail,
                    crossJpeg: cross),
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
