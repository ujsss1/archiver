// Улучшенная контекстная модель. Отличия от ContextMixingModel:
// 1) модель совпадений находит длинные повторы, которых не видят короткие контексты;
// 2) счётчики учатся быстро на редких контекстах и медленно на частых;
// 3) данные одного полубайта лежат рядом в памяти, поэтому процессор реже ждёт память.

sealed class MatchMixModel : IModel
{
    private const int HashedCount = 5;
    private const int InputCount = HashedCount + 2; // контексты + без контекста + совпадения
    private const int TableBits = 22;
    private const int MatchTableBits = 22;
    private const int MinMatchBytes = 6; // по скольким байтам ищем прошлое вхождение
    private const int MaxMatchLength = 65535;
    private const uint CounterStart = 0x80000000u; // вероятность 1/2, счётчик наблюдений 0
    private const int CounterLimit = 127;

    private static readonly ulong[] ContextMasks =
    {
        0xFFUL, 0xFFFFUL, 0xFFFFFFUL, 0xFFFFFFFFUL, 0xFFFFFFFFFFFFUL,
    };

    private static readonly int[] StretchTable = BuildStretchTable();
    private static readonly int[] SquashTable = BuildSquashTable();
    private static readonly int[] RateTable = BuildRateTable();

    // Все контекстные счётчики в одном массиве: у каждого контекста свой участок
    private readonly uint[] counters = new uint[HashedCount << TableBits];
    private readonly uint[] order0;
    private readonly uint[] matchCounters;
    private int orderSlot;
    private readonly bool linkedJpeg, bands, executable, color;
    private readonly uint[] hashes = new uint[HashedCount];
    private readonly int[] nibbleStarts = new int[HashedCount];
    private readonly int[] slots = new int[HashedCount];
    private readonly int[] inputs = new int[Fast.MixerWidth];
    private readonly int[] weights = new int[4 * 256 * Fast.MixerWidth];
    private readonly int[] matchTable = new int[1 << MatchTableBits];

    private byte[] buffer = new byte[1 << 20];
    private int position;
    private int matchPointer;
    private int matchLength;
    private int matchSlot = -1;

    private ulong history;
    private readonly bool wordModel;
    private readonly bool phraseModel;
    private uint olderWord, prefixKey;
    private uint word, previousWord, classes;
    private int partialByte = 1;
    private int partialNibble = 1;
    private int bitCount;
    private int mixedProbability = 2048;
    private readonly int[] calibration;
    private int calibrationSlot = -1;
    private readonly bool fastExe;
    private readonly uint[] cross;
    private readonly int[] crossWeights, crossSlots, crossInputs;
    private int crossStart = -1;
    private int weightStart;
    private readonly bool refined;
    private readonly int[] bitWeights, historyWeights;
    private int bitStart, historyStart;

    private readonly bool bitContexts;
    private int recent;
    private readonly JpegScan? scan;
    private readonly PngScan? png;
    private readonly bool jointJpeg;
    private readonly bool spatialJpeg;
    private readonly bool coefficientJpeg;
    private readonly bool edgeJpeg;
    private readonly bool directionalJpeg;

    private readonly bool adaptiveJpeg;

    private readonly bool enhanced;
    private readonly bool tuned;
    private readonly uint[] distant;
    private readonly int[] extraWeights;
    private int distantSlot, extraStart;

    public MatchMixModel(bool bitContexts = false, bool adaptiveJpeg = false, bool enhanced = false,
        bool scanJpeg = false, bool jointJpeg = false, bool spatialJpeg = false,
        bool tuned = false, bool coefficientJpeg = false, bool edgeJpeg = false,
        bool directionalJpeg = false, bool linkedJpeg = false, bool wordModel = false,
        bool phraseModel = false, bool refined = false, bool deflate = false, bool bands = false,
        bool executable = false, bool color = false, bool detail = false,
        bool crossJpeg = false, bool fastExe = false)
    {
        this.bands = bands;
        this.executable = executable;
        this.color = color;
        calibration = detail ? new int[65536] : [];
        this.fastExe = fastExe;
        cross = crossJpeg ? new uint[4 << 20] : [];
        crossWeights = crossJpeg ? new int[36] : [];
        crossSlots = crossJpeg ? new int[4] : [];
        crossInputs = crossJpeg ? new int[4] : [];
        if (deflate) png = new PngScan();
        this.refined = refined;
        enhanced |= refined;
        phraseModel |= refined;
        bitWeights = refined || bands || executable ? new int[weights.Length] : [];
        historyWeights = refined || bands || executable ? new int[weights.Length] : [];
        this.phraseModel = phraseModel;
        wordModel |= phraseModel;
        this.wordModel = wordModel;
        this.linkedJpeg = linkedJpeg;
        order0 = new uint[linkedJpeg ? 1 << 20 : 256];
        matchCounters = new uint[linkedJpeg ? 1 << 20 : 64 * 2];
        this.directionalJpeg = directionalJpeg;
        enhanced |= directionalJpeg;
        this.edgeJpeg = edgeJpeg;
        this.coefficientJpeg = coefficientJpeg;
        this.tuned = tuned;
        this.spatialJpeg = spatialJpeg;
        this.jointJpeg = jointJpeg;
        if (scanJpeg) scan = new JpegScan(linkedJpeg, bands);
        this.enhanced = enhanced;
        distant = enhanced ? new uint[directionalJpeg ? 1 << TableBits : wordModel ? 1 << 21 : 256 * 256] : [];
        extraWeights = enhanced ? new int[weights.Length] : [];
        if (enhanced) Array.Fill(distant, CounterStart);
        this.bitContexts = bitContexts;
        this.adaptiveJpeg = adaptiveJpeg;
        Array.Fill(counters, CounterStart);
        Array.Fill(order0, CounterStart);
        Array.Fill(matchCounters, CounterStart);
        if (!adaptiveJpeg) Array.Fill(weights, 14000);
        FindNibbleStarts();
    }

    public int Predict()
    {
        // Здесь и ниже Fast.At — доступ без проверки границ: все индексы берутся по маске таблиц
        // Независимые адреса пяти контекстов.
        var s0 = Fast.At(nibbleStarts, 0) + partialNibble;
        var s1 = Fast.At(nibbleStarts, 1) + partialNibble;
        var s2 = Fast.At(nibbleStarts, 2) + partialNibble;
        var s3 = Fast.At(nibbleStarts, 3) + partialNibble;
        var s4 = Fast.At(nibbleStarts, 4) + partialNibble;
        if (bitContexts)
        {
            s0 = recent & 0xFF;
            s1 = (1 << TableBits) + (recent & 0xFFF);
            s2 = (2 << TableBits) + (recent & 0x7FFF);
            s3 = (3 << TableBits) + (recent & 0x3FFFF);
            s4 = (4 << TableBits) + (recent & 0x3FFFFF);
        }

        if (scan is { Active: true })
        {
            const int mask = (1 << TableBits) - 1;
            int x = scan.Key;
            if (jointJpeg) s0 = (x * 997 + scan.Index * 256 + scan.Last) & mask;
            s1 = (1 << TableBits) + (x & mask);
            s2 = (2 << TableBits) + ((x * 67 + scan.Index) & mask);
            s3 = (3 << TableBits) + ((x * 257 + scan.Last) & mask);
            int prior = spatialJpeg ? scan.Neighbors : scan.Prior;
            s4 = (4 << TableBits) + (unchecked(x * 8191 + scan.Index * 65 + prior) & mask);
            if (coefficientJpeg)
            {
                int key = unchecked(x * 8191);
                s1 = (1 << TableBits) + (unchecked(key + scan.Index * 128 + scan.Bucket) & mask);
                s4 = (4 << TableBits) + (unchecked(key + scan.Index * 256 + prior / 2 * 32 + scan.Local) & mask);
                if (edgeJpeg && (scan.Sign || !scan.Value))
                {
                    int p = scan.Sign ? scan.Prediction : Math.Abs(scan.Prediction);
                    s3 = (3 << TableBits) + ((x * 997 + scan.Index * 64 + p) & mask);
                    if (scan.Sign) s1 = (1 << TableBits) + ((x * 257 + p) & mask);
                }
                if (directionalJpeg)
                {
                    if (scan.Sign)
                        s0 = (x * 997 + scan.Fine * 64 + scan.Index) & mask;
                    else if (scan.Value)
                        s3 = (3 << TableBits) + ((x * 997 + Math.Abs(scan.Fine) * 256 + scan.Local) & mask);
                }
            }
        }
        if (bands && scan is { Active: true })
        {
            if (!scan.Value)
            {
                const int mask = (1 << TableBits) - 1;
                int key = unchecked(scan.Key * 8191 + scan.Index * 512);
                s1 = (1 << TableBits) + (unchecked(key + scan.Bands) & mask);
                s3 = (3 << TableBits) + (unchecked(key + scan.Channels) & mask);
            }
            else if (color && scan.FullColor && scan.Plane > 0)
            {
                int key = unchecked(scan.Key * 8191 + scan.Color * 32 + scan.Fine);
                const int mask = (1 << TableBits) - 1;
                if (scan.Sign) s0 = key & mask;
                else s2 = (2 << TableBits) + (key & mask);
            }
            if (calibration.Length != 0)
            {
                int key = unchecked(scan.Key * 8191 + scan.Detail());
                s4 = (4 << TableBits) + (key & ((1 << TableBits) - 1));
            }
            int kind = scan.Sign ? 0 : scan.Value ? 1 : 2;
            bitStart = (scan.Plane * 64 + kind * 16 + Math.Min(15, Math.Abs(scan.Fine))) * Fast.MixerWidth;
            historyStart = ((scan.Key & 63) * 3 + kind) * Fast.MixerWidth;
        }
        if (png is { Key: > 0 })
        {
            int k = unchecked((png.Key ^ (png.Key >> 13)) * 26544357);
            const int mask = (1 << TableBits) - 1;
            s0 = k & mask;
            s1 = (1 << TableBits) + ((k + png.Last * 257) & mask);
            s2 = (2 << TableBits) + ((k + png.Len * 101 + png.Dist * 3) & mask);
            s3 = (3 << TableBits) + ((k + png.Last * 313 + png.Prior * 31) & mask);
            s4 = (4 << TableBits) + ((k + (recent & 31)) & mask);
        }
        // Читаем счётчики до обращения к StretchTable.
        var p0 = (int)(Fast.At(counters, s0) >> 20);
        var p1 = (int)(Fast.At(counters, s1) >> 20);
        var p2 = (int)(Fast.At(counters, s2) >> 20);
        var p3 = (int)(Fast.At(counters, s3) >> 20);
        var p4 = (int)(Fast.At(counters, s4) >> 20);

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

        orderSlot = partialByte;
        Fast.At(inputs, HashedCount + 1) = PredictFromMatch();
        if (linkedJpeg && scan is { Active: true })
        {
            int key = unchecked(scan.Key * 8191);
            orderSlot = unchecked(key + scan.Index * 256 + scan.Bucket * 16 + Math.Abs(scan.Fine))
                & (order0.Length - 1);
            matchSlot = unchecked(key + scan.Index * 1024 + scan.Bucket * 32 + scan.Other)
                & (matchCounters.Length - 1);
            inputs[HashedCount + 1] = StretchTable[matchCounters[matchSlot] >> 20];
        }
        Fast.At(inputs, HashedCount) = Fast.At(StretchTable, (int)(Fast.At(order0, orderSlot) >> 20));

        var lengthGroup = matchLength == 0 ? 0 : matchLength < 16 ? 1 : matchLength < 32 ? 2 : 3;
        var group = bitContexts ? recent & 31 : partialByte;
        if (wordModel) group = (int)(classes & 31) * 8 + bitCount;
        if (scan is { Active: true })
            group = scan.Group * 16 + System.Numerics.BitOperations.Log2(1 + (counters[s2] & 15));
        else if (adaptiveJpeg)
        {
            // Учитываем, сколько наблюдений есть у длинного и короткого контекстов.
            group = System.Numerics.BitOperations.Log2(1 + (counters[s4] & 127)) * 16
                + System.Numerics.BitOperations.Log2(1 + (counters[s2] & 127));
        }
        weightStart = (lengthGroup * 256 + group) * Fast.MixerWidth;
        if (enhanced)
        {
            int context = (int)(history & 255);
            distantSlot = (int)((history >> 24) & 255) * 256 + partialByte;
            if (wordModel)
                distantSlot = (int)(unchecked((phraseModel ? prefixKey : word) * 2654435761u) >> 11) ^ partialByte;
            if (directionalJpeg)
            {
                context = 0;
                distantSlot = partialByte;
                if (scan is { Active: true })
                {
                    int pair = scan.Sign
                        ? scan.Horizontal * 64 + scan.Vertical
                        : Math.Abs(scan.Horizontal) * 32 + Math.Abs(scan.Vertical);
                    distantSlot = (scan.Key * 997 + scan.Index * 4096 + pair) & (distant.Length - 1);
                    int category = scan.Sign ? 15 : scan.Value ? 14 : scan.Bucket % 14;
                    context = (scan.Index / 4 + 16 * category) & 255;
                }
            }
            if (png is { Key: > 0 })
            {
                context = (png.Key >> 16) * 16 + (png.Last & 15);
                distantSlot = recent & 255;
            }
            inputs[InputCount] = StretchTable[distant[distantSlot] >> 20];
            extraStart = (lengthGroup * 256 + context) * Fast.MixerWidth;
        }

        if (refined)
        {
            int seen = ((counters[s4] & 1023) != 0 ? 1 : 0) |
                       ((counters[s3] & 1023) != 0 ? 2 : 0) |
                       ((counters[s2] & 1023) != 0 ? 4 : 0) |
                       ((distant[distantSlot] & 1023) != 0 ? 8 : 0);
            int context = seen * 16 + (int)(classes & 15);
            bitStart = (lengthGroup * 256 + partialByte) * Fast.MixerWidth;
            historyStart = (lengthGroup * 256 + context) * Fast.MixerWidth;
        }
        if (executable)
        {
            bitStart = (lengthGroup * 256 + (position & 3)) * Fast.MixerWidth;
            historyStart = (lengthGroup * 256 + (int)((history >> 8) & 255)) * Fast.MixerWidth;
        }
        var sum = 0L;

        var count = enhanced ? InputCount + 1 : InputCount;
        for (var i = 0; i < count; i++)
        {
            int weight = Fast.At(weights, weightStart + i);
            if (enhanced) weight += extraWeights[extraStart + i];
            if (refined || bands || executable) weight += bitWeights[bitStart + i] + historyWeights[historyStart + i];
            sum += (long)weight * Fast.At(inputs, i);
        }

        if (cross.Length != 0 && scan is { Active: true })
        {
            int kind = scan.Sign ? 0 : scan.Value ? 1 : 2;
            crossStart = (scan.Plane * 3 + kind) * 4;
            int key = unchecked(scan.Key * 8191);
            int pair = scan.Horizontal * 64 + scan.Vertical;
            int colorKey = scan.Color;
            for (int j = 0; j < 4; j++)
            {
                int feature = j switch
                {
                    0 => pair * 4 + scan.Plane,
                    1 => scan.Fine * 256 + colorKey,
                    2 => scan.Index * 256 + colorKey,
                    _ => scan.Fine * 64 + scan.Other
                };
                int slot = (j << 20) + (unchecked(key + feature) & 0xFFFFF);
                crossSlots[j] = slot;
                uint state = cross[slot];
                crossInputs[j] = state == 0 ? 0 : StretchTable[state >> 20];
                sum += (long)crossWeights[crossStart + j] * crossInputs[j];
            }
        }
        var stretched = (int)Math.Clamp(sum >> 16, -2047L, 2047L);
        mixedProbability = Fast.At(SquashTable, stretched + 2048);
        calibrationSlot = -1;
        if (calibration.Length != 0 && scan is { Active: true })
        {
            int kind = scan.Sign ? 0 : scan.Value ? 1 : 2;
            int c = scan.Key * 16 + scan.Bucket + kind * 256;
            calibrationSlot = (c & 1023) * 64 + ((stretched + 2048) >> 6);
            int bias = calibration[calibrationSlot] >> 11;
            mixedProbability = SquashTable[Math.Clamp(stretched + 2048 + bias, 1, 4095)];
        }
        return mixedProbability << 4;
    }

    private int PredictFromMatch()
    {
        matchSlot = -1;

        if (matchLength == 0)
        {
            return 0;
        }

        var expectedPrefix =
            (buffer[matchPointer] | 256) >> (7 - bitCount);

        // Уже известные биты текущего байта разошлись с повтором: совпадение закончилось
        if ((expectedPrefix >> 1) != partialByte)
        {
            matchLength = 0;
            return 0;
        }

        var expectedBit = expectedPrefix & 1;
        matchSlot = MatchLengthGroup(matchLength) * 2 + expectedBit;
        return Fast.At(StretchTable, (int)(Fast.At(matchCounters, matchSlot) >> 20));
    }

    // Группы длин: короткие различаем точно, длинные укрупняем
    private static int MatchLengthGroup(int length)
    {
        if (length < 32)
        {
            return length;
        }

        return Math.Min(32 + ((length - 32) >> 5), 63);
    }

    public void Update(int bit)
    {
        var error = (bit << 12) - mixedProbability;
        if (calibrationSlot >= 0)
            calibration[calibrationSlot] = Math.Clamp(calibration[calibrationSlot] + error, -8388608, 8388608);

        if (enhanced)
        {
            error = directionalJpeg ? error >> 2 :
                !tuned ? error >> 1 : bitContexts ? error >> 3 : (error * 7) >> 4;
            if (refined || bands || executable)
            {
                error = executable ? (error * (fastExe ? 7 : 11)) >> 4 : (error * 3) >> (!bands && position < 16384 ? 2 : 3);
                Fast.UpdateWeights(bitWeights, bitStart, inputs, InputCount + 1, error);
                Fast.UpdateWeights(historyWeights, historyStart, inputs, InputCount + 1, error);
            }
            Fast.UpdateWeights(extraWeights, extraStart, inputs, InputCount + 1, error);
            UpdateCounter(ref distant[distantSlot], bit);
        }
        Fast.UpdateWeights(weights, weightStart, inputs, enhanced ? InputCount + 1 : InputCount, error);

        for (var i = 0; i < HashedCount; i++)
        {
            UpdateCounter(ref Fast.At(counters, Fast.At(slots, i)), bit);
        }

        UpdateCounter(ref Fast.At(order0, orderSlot), bit);

        if (matchSlot >= 0)
        {
            UpdateCounter(ref Fast.At(matchCounters, matchSlot), bit);
        }

        if (crossStart >= 0)
        {
            for (int j = 0; j < 4; j++)
            {
                ref uint state = ref cross[crossSlots[j]];
                if (state == 0) state = CounterStart;
                UpdateCounter(ref state, bit);
                crossWeights[crossStart + j] += (crossInputs[j] * error) >> 9;
            }
            crossStart = -1;
        }
        scan?.Bit(bit);
        png?.Bit(bit);
        if (bitContexts) recent = (recent << 1) | bit;
        partialByte = partialByte * 2 + bit;
        partialNibble = partialNibble * 2 + bit;
        bitCount++;

        if (bitCount == 8)
        {
            FinishByte((byte)partialByte);
            partialByte = 1;
            partialNibble = 1;
            bitCount = 0;
            FindNibbleStarts();
        }
        else if (bitCount == 4)
        {
            partialNibble = 1;
            FindNibbleStarts();
        }
    }

    // В старших 22 битах вероятность единицы, в младших 10 число наблюдений.
    // Чем больше наблюдений, тем меньше шаг: 1, 1/2, 1/3... до предела CounterLimit.
    private void UpdateCounter(ref uint counter, int bit)
    {
        var count = (int)(counter & 1023);
        var probability = (int)(counter >> 10);

        int limit = fastExe ? 9 : cross.Length != 0 ? 63 :
            adaptiveJpeg && !bands ? 15 : enhanced ? 31 : CounterLimit;
        var increment = count < limit ? 1u : 0u;
        var delta = (uint)((((bit << 22) - probability) >> 3)
            * (fastExe ? 65536 / (6 * count + 10) : cross.Length != 0 ? 65536 / (4 * count + 12) :
               bands ? 65536 / (8 * count + 10) : refined ? 65536 / (8 * count + 9) : Fast.At(RateTable, count)));

        counter += (delta & 0xFFFFFC00u) + increment;
    }

    private void FinishByte(byte value)
    {
        if (position == buffer.Length)
        {
            Array.Resize(ref buffer, buffer.Length * 2);
        }

        buffer[position++] = value;
        scan?.Byte(buffer, position);
        history = (history << 8) | value;
        if (phraseModel)
        {
            UpdatePhrase(value);
        }
        else if (wordModel)
        {
            uint ch = (uint)(value | 32);
            bool letter = ch is >= 97 and <= 122;
            if (letter) word = unchecked(word * 257 + ch);
            else if (word != 0)
            {
                previousWord = word;
                word = 0;
            }
            uint kind = letter ? 1u : value == 32 ? 2u : value is >= 48 and <= 57 ? 3u : value < 32 ? 4u : 5u;
            classes = (classes << 3) | kind;
        }

        for (var i = 0; i < HashedCount; i++)
        {
            var hash = ((history & ContextMasks[i]) + (ulong)i + 1) * 0x9E3779B97F4A7C15UL;
            hashes[i] = (uint)(hash >> 32);
        }
        if (phraseModel)
        {
            hashes[3] = unchecked((prefixKey + previousWord * 31) * 2654435761u);
            hashes[4] = unchecked((prefixKey + previousWord * 31 + olderWord * 997) * 2654435761u);
        }
        else if (wordModel) hashes[4] = unchecked((word + previousWord * 31) * 2654435761u);

        // Продолжаем текущий повтор или ищем новый по последним MinMatchBytes байтам
        if (matchLength > 0 && buffer[matchPointer] == value)
        {
            matchPointer++;

            if (matchLength < MaxMatchLength)
            {
                matchLength++;
            }
        }
        else
        {
            matchLength = 0;
        }

        if (position < MinMatchBytes)
        {
            return;
        }

        var matchHash = (int)(((history & 0xFFFFFFFFFFFFUL) * 0x9E3779B97F4A7C15UL) >> (64 - MatchTableBits));

        if (matchLength == 0)
        {
            matchPointer = matchTable[matchHash];

            if (matchPointer > 0)
            {
                // Проверяем реальную длину совпадения: разные данные могли дать один хеш
                while (matchLength < 32 && matchPointer - matchLength > 0
                    && buffer[matchPointer - matchLength - 1] == buffer[position - matchLength - 1])
                {
                    matchLength++;
                }

                if (matchLength < MinMatchBytes)
                {
                    matchLength = 0;
                }
            }
        }

        matchTable[matchHash] = position;
    }

    // Учитываем только уже прочитанные байты. Регистр и граница UTF-8 влияют на прогноз,
    // сами байты кодируются без изменений, в том числе в некорректном UTF-8.
    private void UpdatePhrase(byte value)
    {
        if (value is 0xD0 or 0xD1)
        {
            prefixKey = unchecked(word * 521 + value);
            classes = (classes << 3) | 6;
            return;
        }
        uint symbol = value;
        uint lead = (uint)(history >> 8) & 255;
        if (lead is 0xD0 or 0xD1 && value is >= 128 and <= 191)
            symbol = ((lead & 31) << 6) | (uint)(value & 63);
        bool upper = symbol is >= 'A' and <= 'Z' or >= 'А' and <= 'Я' or 'Ё';
        bool letter = upper || symbol is >= 'a' and <= 'z' or >= 'а' and <= 'я' or 'ё';
        if (letter)
        {
            if (upper) symbol = symbol == 'Ё' ? 'ё' : symbol + 32;
            word = unchecked(word * 521 + symbol);
        }
        else if (word != 0)
        {
            olderWord = previousWord;
            previousWord = word;
            word = 0;
        }
        prefixKey = word;
        uint kind = upper ? 7u : letter ? 1u : value == 32 ? 2u :
            value is >= 48 and <= 57 ? 3u : value < 32 ? 4u : 5u;
        classes = (classes << 3) | kind;
    }

    // Один раз на полубайт считаем начало блока из 16 счётчиков: они помещаются в одну строку кэша
    private void FindNibbleStarts()
    {
        var mix = (uint)partialByte * 0x2F0B4C87u;

        for (var i = 0; i < HashedCount; i++)
        {
            var slot = (int)(((hashes[i] ^ mix) * 0x9E3779B1u) >> (32 - TableBits)) & ~15;
            nibbleStarts[i] = (i << TableBits) + slot;
        }
    }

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

    private static int[] BuildRateTable()
    {
        var table = new int[1024];

        for (var i = 0; i < table.Length; i++)
        {
            table[i] = 16384 / (i + i + 3);
        }

        return table;
    }
}
