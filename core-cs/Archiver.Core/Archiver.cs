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
    {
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
        var packedCsvMethod = PackedCsvMethod;

        switch (kind)
        {
            case FileKind.Compressed:
                candidates.Add((MatchMethod, data));
                break;

            case FileKind.Csv:
                candidates.Add((ContextMethod, data));
                var columns = options.UseFilters ? CsvColumns.TryEncode(data) : null;

                if (columns != null)
                {
                    packedCsv = CsvPackedIntegers.TryEncode(columns, data.Length - HeaderBytes, out var usesCycles);
                    packedCsvMethod = usesCycles ? PackedCsvCyclesMethod : PackedCsvMethod;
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
                break;
        }

        // Пробуем все варианты на кусочке одновременно, каждый на своём ядре: они друг от друга не зависят
        // Заодно засекаем время каждой пробы: по нему прогнозируем время для всего файла
        var samples = new byte[candidates.Count][];
        var probes = new byte[candidates.Count][];
        var probeSeconds = new double[candidates.Count];

        Parallel.For(0, candidates.Count, i =>
        {
            samples[i] = candidates[i].Method == MatchAdaptiveRecordsMethod
                ? RecordShuffleAdaptive.TakeSample(candidates[i].Data, SamplePartBytes * 3)
                : TakeSample(candidates[i].Data);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            probes[i] = CompressSample(samples[i], candidates[i].Method);
            probeSeconds[i] = timer.Elapsed.TotalSeconds;
        });

        var minimumRatio = kind == FileKind.Compressed ? CompressedMinUsefulRatio : MinUsefulRatio;
        var best = -1;
        var bestArchiveBytes = double.PositiveInfinity;
        var bestRatio = 0.0;
        var predictedSeconds = 0.0;
        var blocks = 0;
        var bestProbeRatio = 0.0;
        var bestProbeSeconds = 0.0;

        for (var i = 0; i < candidates.Count; i++)
        {
            var sampleLength = samples[i].Length;
            var candidateLength = candidates[i].Data.Length;
            var ratio = (double)sampleLength / probes[i].Length;
            var candidateSeconds = probeSeconds[i] / sampleLength * candidateLength * DecompressSlowdown;
            var useful = kind == FileKind.Compressed && sampleLength == candidateLength
                ? (long)probes[i].Length + 1 < data.Length
                : ratio >= minimumRatio;

            if (ratio > bestProbeRatio)
            {
                bestProbeRatio = ratio;
                bestProbeSeconds = useful ? candidateSeconds : 0.0;
            }

            if (!useful)
            {
                continue;
            }

            var candidateBlocks = options.ForceBlocks ?? ChooseBlocks(candidateSeconds, data.Length, candidateLength);
            if (candidateBlocks == 0)
            {
                continue;
            }

            var candidateArchiveBytes = HeaderBytes + 1.0
                + (double)probes[i].Length * candidateLength / sampleLength
                + (candidateBlocks - 1) * (double)AdditionalBlockOverheadBytes;

            if (candidateArchiveBytes >= bestArchiveBytes)
            {
                continue;
            }

            best = i;
            bestArchiveBytes = candidateArchiveBytes;
            bestRatio = ratio;
            predictedSeconds = candidateSeconds;
            blocks = candidateBlocks;
        }

        if (best < 0)
        {
            var fallbackMethod = packedCsv is null ? StoreMethod : packedCsvMethod;
            report = new CompressReport(kind.ToString(), MethodName(fallbackMethod), bestProbeRatio, 0, bestProbeSeconds);
            return WithHeader(fallbackMethod, data, packedCsv ?? data);
        }

        var (bestMethod, bestData) = candidates[best];

        // Если кусочек и есть весь файл, сжимать второй раз незачем
        var isWholeFile = samples[best].Length == bestData.Length && blocks == 1;
        var payload = isWholeFile
            ? BlockCodec.WrapSingle(probes[best])
            : CompressBlocks(bestData, blocks, bestMethod);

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

    // Сколько блоков нужно, чтобы прогноз уложился в бюджет. 0 — не успеваем даже на всех блоках
    private static int ChooseBlocks(double predictedSeconds, int originalLength, int dataLength)
    {
        var limit = LimitBaseSeconds + LimitSecondsPerMegabyte * originalLength / 1_000_000.0;
        var budget = limit * TimeBudgetShare;

        if (predictedSeconds <= budget)
        {
            return 1;
        }

        var maxBlocks = Math.Min(Math.Min(MaxBlocks, Environment.ProcessorCount), Math.Max(1, dataLength / MinBlockBytes));

        for (var blocks = 2; blocks <= maxBlocks; blocks++)
        {
            if (predictedSeconds / (blocks * ParallelEfficiency) <= budget)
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

        if (method > MatchCsvDerivedTotalMethod)
        {
            throw new InvalidDataException($"Неизвестный метод: {method}");
        }

        var expectedCrc = BitConverter.ToUInt32(archive, 1);
        var payload = archive.AsMemory(HeaderBytes);
        byte[] data;

        try
        {
            data = method switch
            {
                StoreMethod => payload.ToArray(),
                PackedCsvMethod or PackedCsvCyclesMethod => CsvPackedIntegers.Decode(
                    archive, HeaderBytes, DecompressionBudgetBytes - archive.Length,
                    allowCycles: method == PackedCsvCyclesMethod),
                _ => DecompressBlocks(payload, method),
            };

            // Отменяем фильтр, если он был
            data = method switch
            {
                MatchX86Method => X86Filter.Decode(data),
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
            PackedCsvCyclesMethod => "битовая упаковка целых чисел CSV с циклами",
            MatchAdaptiveRecordsMethod => "двоичные записи с подбором длины и дельтами + CM match",
            MatchCsvDerivedTotalMethod => "вычисляемый столбец total в CSV + CM match",
            _ => "неизвестно",
        };
    }

    private static bool UsesMatchModel(byte method)
    {
        return method is MatchMethod or MatchX86Method or MatchCsvMethod
            or MatchRecords8Method or MatchCsvDeltaMethod or MatchAdaptiveRecordsMethod or MatchCsvDerivedTotalMethod;
    }

    private static byte[] CompressSample(byte[] data, byte method)
    {
        return UsesMatchModel(method)
            ? Codec.Compress(data, new MatchMixModel())
            : Codec.Compress(data, new ContextMixingModel());
    }

    private static byte[] CompressBlocks(byte[] data, int blocks, byte method)
    {
        return UsesMatchModel(method)
            ? BlockCodec.Compress(data, blocks, () => new MatchMixModel())
            : BlockCodec.Compress(data, blocks, () => new ContextMixingModel());
    }

    private static byte[] DecompressBlocks(ReadOnlyMemory<byte> payload, byte method)
    {
        var parallelLimit = Math.Min(MaxBlocks, Environment.ProcessorCount);

        // История Match растёт удвоением. Учитываем и старые массивы до сборки мусора.
        return UsesMatchModel(method)
            ? BlockCodec.Decompress(
                payload, () => new MatchMixModel(), length => MatchModelBytes + 4L * length, parallelLimit)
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
