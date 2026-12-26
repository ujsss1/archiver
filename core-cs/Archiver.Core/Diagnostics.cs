using System.Buffers.Binary;
using System.Diagnostics;

namespace Archiver;

public readonly record struct ModelTrial(string Kind, string Test, string Method,
    int Sample, int Bytes, double EncodeMs, double DecodeMs, string Result);

public static partial class ArchiveCodec
{
    // Используется только командой diagnose. Никакой статистики между файлами не сохраняем.
    public static IReadOnlyList<ModelTrial> Diagnose(byte[] data)
    {
        var results = new List<ModelTrial>();
        var kind = TypeDetector.Detect(data);
        if (data.Length > 1024 * 1024)
        {
            results.Add(new(kind.ToString(), "пропуск", "-", 0, 0, 0, 0, "файл больше 1 МиБ"));
            return results;
        }

        void Check(string name, Func<byte[]?> compress, int sample = 0, string skip = "не подходит структура")
        {
            var timer = Stopwatch.StartNew();
            var archive = compress();
            double encode = timer.Elapsed.TotalMilliseconds;
            if (archive is null)
            {
                results.Add(new(kind.ToString(), name, "-", sample, 0, encode, 0, skip));
                return;
            }
            timer.Restart();
            string status;
            try
            {
                status = Decompress(archive).AsSpan().SequenceEqual(data) ? "ok" : "ошибка восстановления";
            }
            catch (InvalidDataException ex)
            {
                status = "ошибка: " + ex.Message;
            }
            results.Add(new(kind.ToString(), name, MethodName(archive), sample,
                archive.Length, encode, timer.Elapsed.TotalMilliseconds, status));
        }

        void Payload(string name, byte method, Func<byte[]?> build, int sample = 0) =>
            Check(name, () => build() is { } bytes ? WithHeader(method, data, bytes) : null, sample);

        void Model(byte method, byte[]? input, bool enhanced = false)
        {
            string name = MethodName(method) + (enhanced ? " +" : "");
            Payload(name, method, () =>
            {
                if (input is null) return null;
                var bytes = CompressBlocks(input, 1, method, enhanced);
                return enhanced || method == JpegMethod ? [0, .. bytes] : bytes;
            }, Math.Min(input?.Length ?? 0, SamplePartBytes * 3));
        }

        Check("штатный", () => Compress(data));
        Payload("Store", StoreMethod, () => data);
        if (kind == FileKind.Empty) return results;
        if (kind is FileKind.Text or FileKind.Csv or FileKind.Json)
            Payload("шаблоны", ContextCsvMethod, () =>
                TemplateRows.TryEncode(data, kind == FileKind.Json ? (byte)'}' : (byte)'\n', int.MaxValue));
        if (kind is FileKind.Binary or FileKind.Compressed)
            Payload("серии или расстояния", MatchRecords8Method, () => SparseBytes.TryEncode(data, data.Length));
        Model(MatchMethod, data);
        Model(MatchMethod, data, true);
        if (kind != FileKind.Compressed) Model(ContextMethod, data);
        if (kind is FileKind.Text or FileKind.Binary or FileKind.Json or FileKind.Compressed)
            Payload("настройка весов", MatchMethod, () =>
                [0, 0, .. BlockCodec.Compress(data, 1, () => new MatchMixModel(enhanced: true, tuned: true))]);

        if (data.Length > PrefixBytes && kind is FileKind.Csv or FileKind.Json or FileKind.Binary)
        {
            Payload("16 байт + тело", PrefixedMethod, () =>
            {
                var inner = CompressCore(data[PrefixBytes..], CompressOptions.Default, out _, false);
                return [.. data.AsSpan(0, PrefixBytes), .. inner];
            });
        }
        if (kind == FileKind.Csv)
        {
            var columns = CsvColumns.TryEncode(data);
            Model(ContextCsvMethod, columns);
            Model(MatchCsvMethod, columns);
            var delta = columns is null ? null : CsvColumns.TryEncodeNumericDeltas(columns);
            Model(MatchCsvDeltaMethod, delta);
            foreach (var (method, input) in new[] { (MatchCsvMethod, columns), (MatchCsvDeltaMethod, delta) })
                Payload(method == MatchCsvMethod ? "поля" : "поля + дельты", method,
                    () => input is null ? null : [0, .. BlockCodec.Compress(input, 1, () => new CsvFieldModel())]);
            var reduced = columns is null ? null : CsvDerivedTotal.TryRemove(data, columns);
            Model(MatchCsvDerivedTotalMethod, reduced);
            if (reduced != null) Model(MatchCsvDerivedTotalMethod, CsvDerivedTotal.TryEncodeDeltas(reduced));
            var sizes = new List<string>();
            Payload("продажи", PackedSalesMethod, () => CsvPackedSales.TryEncode(data, int.MaxValue,
                (name, bytes) => sizes.Add($"{name}={bytes}")));
            if (sizes.Count > 0) results.Add(new(kind.ToString(), "расход байтов", "-", 0, 0, 0, 0,
                string.Join(", ", sizes)));
            foreach (bool dict in new[] { false, true })
                Payload(dict ? "числа + словари" : "числа", PackedCsvCyclesMethod,
                    () => columns is null ? null : CsvPackedIntegers.TryEncode(columns, int.MaxValue, out _, dict));
        }
        if (kind == FileKind.Json)
        {
            Model(JsonColumnsMethod, TryJsonColumns(data));
            Payload("упаковка JSON", JsonColumnsMethod, () => JsonPackedRows.TryEncode(data, int.MaxValue));
        }
        if (kind == FileKind.Binary)
        {
            var x86 = X86Filter.Encode(data);
            if (X86Filter.Decode(x86).AsSpan().SequenceEqual(data))
            {
                Model(MatchX86Method, x86);
                Model(MatchX86Method, x86, true);
            }
            if (data.Length >= 16) Model(MatchRecords8Method, RecordShuffle8.Encode(data));
        }
        if (kind is FileKind.Binary or FileKind.Text)
        {
            var adaptive = RecordShuffleAdaptive.TryEncode(data, out int alternativeWidth);
            Model(MatchAdaptiveRecordsMethod, adaptive);
            if (adaptive != null)
            {
                var borrowed = RecordShuffleAdaptive.EncodeWithBorrow(data, adaptive);
                Model(MatchAdaptiveRecordsMethod, borrowed);
                foreach (var records in new[] { adaptive, borrowed })
                {
                    Payload(records == adaptive ? "периоды" : "периоды + перенос", MatchAdaptiveRecordsMethod, () =>
                    {
                        ulong raw = RecordShuffleAdaptive.RawMask(records);
                        var block = BlockCodec.Compress(records, 1, () => new RecordModel(records.Length, raw));
                        var bytes = new byte[9 + block.Length];
                        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(1), raw);
                        block.CopyTo(bytes, 9);
                        return bytes;
                    });
                }
                foreach (int width in new[] { (int)adaptive[0], alternativeWidth })
                {
                    if (width == 0) continue;
                    foreach (int prefix in new[] { 0, PrefixBytes })
                        Payload($"целые поля {width} + {prefix}", MatchAdaptiveRecordsMethod,
                            () => PackedRecords.TryEncode(data, width, prefix, int.MaxValue));
                }
            }
        }
        if (kind == FileKind.Text)
        {
            Payload("слова", MatchMethod, () => [0, 0, 0, 0, .. BlockCodec.Compress(data, 1,
                () => new MatchMixModel(enhanced: true, tuned: true, wordModel: true))]);
            Payload("пары слов", MatchMethod, () => [0, 0, 0, 0, 0, .. BlockCodec.Compress(data, 1,
                () => new MatchMixModel(enhanced: true, tuned: true, phraseModel: true))]);
            Payload("словарь", ContextMethod, () => PackedWords.TryEncode(data, int.MaxValue));
        }
        if (kind == FileKind.Compressed)
        {
            Payload("разворот битов", MatchMethod, () =>
            {
                var bytes = (byte[])data.Clone();
                ReverseBits(bytes);
                return [0, 0, 0, .. BlockCodec.Compress(bytes, 1,
                    () => new MatchMixModel(true, true, enhanced: true, tuned: true))];
            });
        }
        return results;
    }
}
