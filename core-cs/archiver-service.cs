#:sdk Microsoft.NET.Sdk.Web
#:project Archiver.Core/Archiver.Core.csproj
// Сразу полностью оптимизированный код (как в Archiver.Cli): иначе первые секунды .NET работает медленнее,
// и проба времени в ядре ошибочно решит, что файл не успеет сжаться
#:property TieredCompilation=false
// Без native AOT: файловые приложения .NET 10 по умолчанию собираются в AOT, а в этом режиме отключён
// обычный JSON-сериализатор — /v1/health и ответы с ошибками падали бы с 500
#:property PublishAot=false

// HTTP-сервис архиватора по спецификации арены v1.
// Автор: Nordic (@NORDIC-01).
// Ядро — Archiver.Core (контекстные модели + арифметический кодер),
// этот файл — только обвязка: API + веб-страница.
// Запуск из папки core-cs: dotnet run -c Release archiver-service.cs
// Только Release: в Debug ядро работает в разы медленнее, и большие файлы уходят без сжатия (по прогнозу времени)

using System.Diagnostics;
using System.Text.Json;
using Archiver;

const long BodyLimit = 110L * 1024 * 1024;

var builder = WebApplication.CreateBuilder(args);

builder.WebHost.ConfigureKestrel(options =>
{
    // Файлы арены — до 100 МБ; точную границу (110 МБ) проверяем при чтении тела.
    options.Limits.MaxRequestBodySize = 115L * 1024 * 1024;
});

var app = builder.Build();

var heavyGate = new SemaphoreSlim(1, 1);
string? arenaToken = Environment.GetEnvironmentVariable("ARENA_TOKEN");
if (string.IsNullOrWhiteSpace(arenaToken)) arenaToken = null;

// ---------- CORS для песочницы арены + лог одной строкой ----------
app.Use(async (context, next) =>
{
    var res = context.Response;
    res.Headers["Access-Control-Allow-Origin"] = "*";
    res.Headers["Access-Control-Allow-Private-Network"] = "true";
    res.Headers["Access-Control-Allow-Headers"] = "*";
    res.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";

    if (HttpMethods.IsOptions(context.Request.Method))
    {
        res.StatusCode = StatusCodes.Status204NoContent;
        return;
    }

    var sw = Stopwatch.StartNew();
    Exception? failure = null;
    try
    {
        await next();
    }
    catch (Exception ex)
    {
        failure = ex;
        if (!res.HasStarted)
        {
            res.StatusCode = StatusCodes.Status500InternalServerError;
            res.ContentType = "application/json; charset=utf-8";
            await res.WriteAsync(JsonError("internal", "внутренняя ошибка сервера"));
        }
    }
    finally
    {
        sw.Stop();
        var items = context.Items;
        string inSize = items.TryGetValue("in", out var v1) ? v1!.ToString()! : "-";
        string outSize = items.TryGetValue("out", out var v2) ? v2!.ToString()! : "-";
        app.Logger.LogInformation(
            "{Method} {Path} run={Run} file={File} in={In} out={Out} {Ms}ms status={Status}",
            context.Request.Method, context.Request.Path,
            context.Request.Headers["X-Arena-Run"].ToString(),
            context.Request.Headers["X-Arena-File"].ToString(),
            inSize, outSize, sw.ElapsedMilliseconds, res.StatusCode);
        if (failure is not null) app.Logger.LogError(failure, "запрос завершился ошибкой");
    }
});

// ---------- веб-страница (встроена в этот же файл, wwwroot не нужен) ----------
app.MapGet("/", () => Results.Content(Page.Html, "text/html; charset=utf-8"));

// ---------- служебные методы ----------
app.MapGet("/v1/health", () => Results.Json(new { status = "ok" }));

app.MapGet("/v1/info", () => Results.Json(new
{
    name = "archiver",
    version = "1.0.0",
    project = "archiver",
    specVersion = "v1"
}));

// ---------- рабочие методы ----------
// Приведение к Delegate обязательно: без него лямбда считается «сырым» обработчиком (RequestDelegate),
// и возвращённый IResult выбрасывается — сервис отвечал бы 200 с пустым телом (предупреждение ASP0016)
app.MapPost("/v1/compress", (Delegate)((HttpContext ctx) => HandleBytesAsync(ctx, isCompress: true)));
app.MapPost("/v1/decompress", (Delegate)((HttpContext ctx) => HandleBytesAsync(ctx, isCompress: false)));

app.Run();

// ---------- обработчик сжатия и распаковки ----------

async Task<IResult> HandleBytesAsync(HttpContext context, bool isCompress)
{
    // токен, если задан в окружении; не задан — проверка отключена
    if (arenaToken is not null)
    {
        var auth = context.Request.Headers.Authorization.ToString();
        var given = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? auth["Bearer ".Length..].Trim()
            : null;
        if (given != arenaToken)
            return Error(StatusCodes.Status401Unauthorized, "unauthorized",
                "неверный или отсутствующий токен");
    }

    // Токен уже проверен выше; очередь на тяжёлую работу встаёт ДО чтения тела:
    // лишние запросы не держат буферы в ожидании, а сразу получают понятный статус
    if (!await heavyGate.WaitAsync(0, context.RequestAborted))
    {
        return Error(StatusCodes.Status503ServiceUnavailable, "busy",
            "сервер занят другой операцией — повторите запрос позже");
    }

    byte[] input;
    byte[] output;
    try
    {
        try
        {
            input = await ReadBodyAsync(context.Request, BodyLimit, context.RequestAborted);
        }
        catch (BodyTooLargeException)
        {
            return Error(StatusCodes.Status413PayloadTooLarge, "too_large",
                "тело запроса больше лимита 110 МБ");
        }

        // одна тяжёлая операция за раз: ядро занимает все ядра процессора
        output = await Task.Run(
            () => isCompress ? ArchiveCodec.Compress(input) : ArchiveCodec.Decompress(input),
            context.RequestAborted);
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
    {
        return Results.Empty; // клиент сам отключился — отмена дошла и до чтения тела, и до сжатия
    }
    catch (InvalidDataException ex)
    {
        return Error(StatusCodes.Status400BadRequest, "bad_archive",
            string.IsNullOrWhiteSpace(ex.Message) ? "битый архив" : ex.Message);
    }
    finally
    {
        heavyGate.Release();
    }

    context.Items["in"] = input.Length;
    context.Items["out"] = output.Length;
    return Results.Bytes(output, "application/octet-stream");
}

// ---------- вспомогательное ----------

static async Task<byte[]> ReadBodyAsync(HttpRequest request, long limit, CancellationToken cancellation)
{
    if (request.ContentLength > limit)
        throw new BodyTooLargeException();

    using var ms = new MemoryStream();
    var buffer = new byte[64 * 1024];
    long total = 0;
    int read;
    // отмену клиента пробрасываем прямо в чтение: отключившийся клиент не держит запрос
    while ((read = await request.Body.ReadAsync(buffer, cancellation)) > 0)
    {
        total += read;
        if (total > limit)
            throw new BodyTooLargeException();
        ms.Write(buffer, 0, read);
    }
    return ms.ToArray();
}

static IResult Error(int status, string code, string message) =>
    Results.Json(new { error = new { code, message } }, statusCode: status);

static string JsonError(string code, string message) =>
    JsonSerializer.Serialize(new { error = new { code, message } });

// Интерфейс поставляется вместе с сервисом, чтобы страница и API работали на одном адресе.
static class Page
{
    public const string Html = """
<!DOCTYPE html>
<html lang="ru">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>Archiver — архиватор файлов</title>
<style>
  :root {
    color-scheme: light;
    font: 100%/1.5 "Inter", "Segoe UI", sans-serif;
    color: #17213a;
    background: #f5f7fb;
    --accent: #234fd2;
    --muted: #52617a;
    --line: #e0e6f0;
    --soft: #edf2ff;
  }
  *, *::before, *::after { box-sizing: border-box; }
  [hidden] { display: none !important; }
  body { margin: 0; min-height: 100vh; }
  button, input { font: inherit; }
  button, a { -webkit-tap-highlight-color: transparent; }
  :focus-visible { outline: 3px solid #496fe0; outline-offset: 3px; }
  .shell { width: min(calc(100% - 48px), 960px); margin-inline: auto; }
  .top { border-bottom: 1px solid var(--line); background: #fff; }
  .brand { display: flex; align-items: center; gap: .65rem; min-height: 65px; font-size: 1.13rem; font-weight: 750; letter-spacing: -.025em; }
  .brand-mark { display: grid; place-items: center; width: 31px; height: 31px; border-radius: 9px; color: white; background: var(--accent); }
  .brand-mark::after { content: ""; width: 14px; height: 13px; border: 2px solid currentColor; border-radius: 3px; box-shadow: inset 0 3px currentColor; }
  main.shell { padding-block: clamp(2.4rem, 6vw, 4.5rem) 4rem; }
  .intro { margin-bottom: 1.85rem; }
  h1, h2, p { margin: 0; }
  h1 { font-size: clamp(2.2rem, 6vw, 3.65rem); line-height: 1.06; letter-spacing: -.06em; font-weight: 750; }
  .intro p { margin-top: .75rem; color: var(--muted); font-size: 1.05rem; }
  .card { background: white; border: 1px solid var(--line); border-radius: 21px; box-shadow: 0 8px 26px #16254a0a; }
  .workspace { padding: clamp(1rem, 3.4vw, 1.65rem); }
  .modes { display: inline-flex; gap: 4px; padding: 4px; border: 1px solid #e8ecf4; background: #f2f5fa; border-radius: 12px; }
  .mode { min-height: 42px; padding: .45rem .95rem; border: 1px solid transparent; border-radius: 9px; color: var(--muted); background: transparent; font-weight: 650; }
  .mode[aria-pressed="true"] { border-color: var(--line); color: #183ba7; background: white; box-shadow: 0 1px 3px #16254a0d; }
  button { cursor: pointer; }
  button:disabled { cursor: default; opacity: .58; }
  .drop-area { display: grid; justify-items: center; place-content: center; gap: .45rem; min-height: 262px; margin-top: 1.2rem; padding: 1.25rem; text-align: center; border: 1.5px dashed #a4b8e4; border-radius: 15px; background: #f7f9ff; }
  .drop-area.dragging { border-color: var(--accent); background: #e9f0ff; }
  .file-mark { display: grid; place-items: center; width: 47px; height: 47px; margin-bottom: .28rem; border-radius: 13px; color: var(--accent); background: #e7eeff; }
  .file-mark::before { content: ""; width: 16px; height: 21px; border: 2px solid currentColor; border-radius: 3px; background: linear-gradient(currentColor, currentColor) center 7px / 7px 2px no-repeat, linear-gradient(currentColor, currentColor) center 12px / 7px 2px no-repeat; }
  .drop-area h2 { font-size: 1.2rem; letter-spacing: -.024em; }
  .drop-area p, .status, details p { color: var(--muted); font-size: .9rem; }
  .button { display: inline-flex; align-items: center; justify-content: center; min-height: 44px; padding: .55rem 1rem; border: 1px solid transparent; border-radius: 10px; font-weight: 700; font-size: .93rem; text-decoration: none; }
  .pick { margin-top: .4rem; background: white; color: #1c3ba1; border-color: #b7c7ed; }
  .pick:hover:not(:disabled) { background: var(--soft); }
  .primary { background: var(--accent); color: white; }
  .primary:hover:not(:disabled) { background: #1b40b2; }
  .actions { display: flex; gap: 1rem; align-items: center; justify-content: space-between; margin-top: 1rem; }
  .status { min-width: 0; overflow-wrap: anywhere; }
  details { margin-top: 1rem; border-top: 1px solid var(--line); padding-top: .85rem; }
  summary { width: fit-content; color: var(--muted); cursor: pointer; font-size: .9rem; }
  details label { display: block; margin: .65rem 0 .25rem; font-size: .9rem; font-weight: 650; }
  details input { width: min(100%, 24rem); padding: .5rem .7rem; border: 1px solid #aebbd2; border-radius: 8px; }
  details p { margin-top: .45rem; }
  .queue { margin-top: 1.25rem; overflow: hidden; }
  .queue-head { display: flex; justify-content: space-between; align-items: center; gap: .75rem; padding: 1rem 1.2rem; }
  .queue-head h2 { font-size: 1.12rem; }
  .queue-actions { display: flex; flex-wrap: wrap; justify-content: flex-end; align-items: center; gap: .35rem; }
  .zip-status { padding: .6rem 1.2rem; color: var(--muted); font-size: .9rem; }
  .text-button { padding: .3rem .5rem; border: none; border-radius: 6px; background: transparent; color: #394d74; font-size: .9rem; }
  .text-button:hover:not(:disabled) { background: #edf2fb; }
  .table-wrap { overflow-x: auto; }
  table { width: 100%; min-width: 710px; border-collapse: collapse; text-align: left; }
  th, td { padding: .78rem .75rem; border-top: 1px solid var(--line); font-size: .9rem; }
  th:first-child, td:first-child { padding-left: 1.2rem; }
  th { background: #f8faff; color: #455677; font-weight: 650; white-space: nowrap; }
  td { font-variant-numeric: tabular-nums; white-space: nowrap; }
  .filename { min-width: 9rem; max-width: 15rem; overflow-wrap: anywhere; white-space: normal; font-weight: 650; }
  .row-status { min-width: 7rem; max-width: 13rem; white-space: normal; color: var(--muted); }
  .row-status[data-state="working"] { color: #1a44bd; }
  .row-status[data-state="done"] { color: #116447; }
  .row-status[data-state="error"] { color: #a3243a; }
  .download { color: #1841b9; font-weight: 650; text-underline-offset: .2em; }
  .totals { display: flex; flex-wrap: wrap; gap: .4rem 1.3rem; padding: .85rem 1.2rem; border-top: 1px solid var(--line); background: #f8faff; font-size: .9rem; color: var(--muted); }
  .totals strong { color: #17213a; }
  @media (max-width: 520px) {
    .shell { width: calc(100% - 32px); }
    .modes { display: flex; }
    .mode { flex: 1; padding-inline: .5rem; }
    .actions { align-items: stretch; flex-direction: column; gap: .65rem; }
    .drop-area { min-height: 225px; }
  }
  @media (prefers-reduced-motion: no-preference) {
    .button, .drop-area { transition: background-color .15s, border-color .15s; }
  }
</style>
</head>
<body>
<header class="top">
  <div class="shell brand"><span class="brand-mark" aria-hidden="true"></span>Archiver</div>
</header>
<main class="shell">
  <div class="intro">
    <h1>Архиватор файлов</h1>
    <p>Сжимайте файлы без потерь и восстанавливайте их из архивов .arc.</p>
  </div>

  <section class="workspace card" aria-label="Обработка файлов">
    <div class="modes" role="group" aria-label="Режим обработки">
      <button type="button" class="mode" data-mode="compress" aria-pressed="true">Сжатие</button>
      <button type="button" class="mode" data-mode="decompress" aria-pressed="false">Распаковка</button>
    </div>

    <div id="drop-area" class="drop-area">
      <span class="file-mark" aria-hidden="true"></span>
      <h2 id="drop-title">Перетащите файлы сюда</h2>
      <p id="drop-hint">Один или несколько файлов</p>
      <input id="file-input" type="file" multiple hidden>
      <button type="button" id="pick" class="button pick">Выбрать файлы</button>
    </div>

    <div class="actions">
      <p id="status" class="status" role="status">Файлы ещё не выбраны</p>
      <button type="button" id="run" class="button primary" disabled>Сжать файлы</button>
    </div>

    <details id="access" hidden>
      <summary>Доступ к сервису</summary>
      <label for="token">Токен доступа</label>
      <input id="token" type="password" autocomplete="off" spellcheck="false">
      <p>Введите токен и запустите обработку ещё раз.</p>
    </details>
  </section>

  <section id="queue" class="queue card" aria-labelledby="queue-title" hidden>
    <div class="queue-head">
      <h2 id="queue-title">Файлы</h2>
      <div class="queue-actions">
        <button type="button" id="download-all" class="button pick" hidden>Скачать всё</button>
        <button type="button" id="clear" class="text-button">Очистить список</button>
      </div>
    </div>
    <p id="zip-status" class="zip-status" role="status" hidden></p>
    <div class="table-wrap">
      <table>
        <thead>
          <tr><th scope="col">Файл</th><th scope="col">Вход</th><th scope="col">Результат</th><th scope="col">Коэф.</th><th scope="col">Время</th><th scope="col">Статус</th><th scope="col">Скачивание</th></tr>
        </thead>
        <tbody id="results"></tbody>
      </table>
    </div>
    <div id="totals" class="totals" hidden>
      <span>Готово <strong id="total-count"></strong></span>
      <span>Вход <strong id="total-input"></strong></span>
      <span>Результат <strong id="total-output"></strong></span>
      <span>Общий коэффициент <strong id="total-ratio"></strong></span>
    </div>
  </section>
</main>

<script>
const modes = {
  compress: { endpoint: "/v1/compress", action: "Сжать файлы", hint: "Один или несколько файлов" },
  decompress: { endpoint: "/v1/decompress", action: "Распаковать файлы", hint: "Файлы .arc или ZIP, полученный через «Скачать всё»" }
};
const queues = { compress: [], decompress: [] };
let mode = "compress";
let running = false;
let packing = false;
let readingZip = false;
let dragDepth = 0;

const dropArea = document.getElementById("drop-area");
const dropHint = document.getElementById("drop-hint");
const fileInput = document.getElementById("file-input");
const pickButton = document.getElementById("pick");
const runButton = document.getElementById("run");
const clearButton = document.getElementById("clear");
const downloadAllButton = document.getElementById("download-all");
const zipStatus = document.getElementById("zip-status");
const queue = document.getElementById("queue");
const results = document.getElementById("results");
const totals = document.getElementById("totals");
const status = document.getElementById("status");
const access = document.getElementById("access");
const tokenInput = document.getElementById("token");
const modeButtons = document.querySelectorAll(".mode");
const sizeFormat = new Intl.NumberFormat("ru-RU", { maximumFractionDigits: 2 });
const ratioFormat = new Intl.NumberFormat("ru-RU", { maximumFractionDigits: 3 });

function formatSize(bytes) {
  if (bytes < 1024) return sizeFormat.format(bytes) + " Б";
  if (bytes < 1024 ** 2) return sizeFormat.format(bytes / 1024) + " КБ";
  return sizeFormat.format(bytes / 1024 ** 2) + " МБ";
}

function formatRatio(inputSize, outputSize) {
  const original = mode === "compress" ? inputSize : outputSize;
  const archive = mode === "compress" ? outputSize : inputSize;
  return archive === 0 ? "—" : ratioFormat.format(original / archive) + "×";
}

function downloadName(name) {
  if (mode === "compress") return name + ".arc";
  return name.length > 4 && /\.arc$/i.test(name)
    ? name.slice(0, -4)
    : name + ".restored";
}

// ZIP хранит готовые результаты без повторного сжатия, CRC-32 проверяет целостность.
const zipCrcTable = Uint32Array.from({ length: 256 }, (_, value) => {
  for (let bit = 0; bit < 8; bit++) {
    value = (value >>> 1) ^ (value & 1 ? 0xedb88320 : 0);
  }
  return value;
});

async function zipCrc(blob) {
  let crc = 0xffffffff;
  for await (const chunk of blob.stream()) {
    for (const byte of chunk) crc = (crc >>> 8) ^ zipCrcTable[(crc ^ byte) & 255];
  }
  return (crc ^ 0xffffffff) >>> 0;
}

function uniqueZipName(name, usedNames) {
  const cleaned = name.replace(/[\\/:\x00-\x1f]/g, "_").replace(/^\.+$/, "_");
  const extensionIndex = cleaned.lastIndexOf(".");
  const base = extensionIndex > 0 ? cleaned.slice(0, extensionIndex) : cleaned;
  const extension = extensionIndex > 0 ? cleaned.slice(extensionIndex) : "";
  let candidate = cleaned;
  for (let number = 2; usedNames.has(candidate.toLowerCase()); number++) {
    candidate = base + " (" + number + ")" + extension;
  }
  usedNames.add(candidate.toLowerCase());
  return candidate;
}

function zipHeader(signature, size, versionOffset, flagsOffset, dateOffset) {
  const header = new DataView(new ArrayBuffer(size));
  header.setUint32(0, signature, true);
  header.setUint16(versionOffset, 20, true);
  header.setUint16(flagsOffset, 0x0800, true); // Имена записаны в UTF-8.
  header.setUint16(dateOffset, 33, true); // 1 января 1980 года в формате DOS.
  return header;
}

async function createZip(entries) {
  const encoder = new TextEncoder();
  const usedNames = new Set();
  const files = entries.map(entry => ({
    blob: entry.blob,
    name: encoder.encode(uniqueZipName(downloadName(entry.file.name), usedNames))
  }));
  const directorySize = files.reduce((total, file) => total + 46 + file.name.length, 0);
  const localSize = files.reduce((total, file) => total + 30 + file.name.length + file.blob.size, 0);
  if (files.length >= 65535 || localSize + directorySize + 22 >= 0xffffffff) {
    throw new Error("Слишком много данных для одного ZIP. Скачайте результаты по отдельности.");
  }

  const parts = [];
  const directory = [];
  let offset = 0;
  for (const { blob, name } of files) {
    const crc = await zipCrc(blob);
    const local = zipHeader(0x04034b50, 30, 4, 6, 12);
    local.setUint32(14, crc, true);
    local.setUint32(18, blob.size, true);
    local.setUint32(22, blob.size, true);
    local.setUint16(26, name.length, true);
    parts.push(local.buffer, name, blob);

    const index = zipHeader(0x02014b50, 46, 6, 8, 14);
    index.setUint16(4, 20, true);
    index.setUint32(16, crc, true);
    index.setUint32(20, blob.size, true);
    index.setUint32(24, blob.size, true);
    index.setUint16(28, name.length, true);
    index.setUint32(42, offset, true);
    directory.push(index.buffer, name);
    offset += 30 + name.length + blob.size;
  }
  const end = new DataView(new ArrayBuffer(22));
  end.setUint32(0, 0x06054b50, true);
  end.setUint16(8, files.length, true);
  end.setUint16(10, files.length, true);
  end.setUint32(12, directorySize, true);
  end.setUint32(16, offset, true);
  return new Blob([...parts, ...directory, end.buffer], { type: "application/zip" });
}

async function zipView(blob, offset, size) {
  return new DataView(await blob.slice(offset, offset + size).arrayBuffer());
}

async function readZip(file) {
  const invalid = "ZIP повреждён или создан в другом формате. Выберите ZIP из «Скачать всё».";
  if (file.size < 22 || file.size >= 0xffffffff) throw new Error(invalid);

  // В наших ZIP файлы хранятся без сжатия, а оглавление заканчивается блоком из 22 байт.
  const endOffset = file.size - 22;
  const end = await zipView(file, endOffset, 22);
  const count = end.getUint16(10, true);
  const directoryOffset = end.getUint32(16, true);
  if (end.getUint32(0, true) !== 0x06054b50 || end.getUint32(4, true) !== 0
      || end.getUint16(8, true) !== count || end.getUint16(20, true) !== 0
      || count === 0 || count === 65535
      || directoryOffset + end.getUint32(12, true) !== endOffset) {
    throw new Error(invalid);
  }

  const decoder = new TextDecoder("utf-8", { fatal: true });
  const archives = [];
  let directoryPosition = directoryOffset;
  let localPosition = 0;
  for (let entry = 0; entry < count; entry++) {
    if (directoryPosition + 46 > endOffset || localPosition + 30 > directoryOffset) {
      throw new Error(invalid);
    }

    const index = await zipView(file, directoryPosition, 46);
    const nameSize = index.getUint16(28, true);
    const size = index.getUint32(24, true);
    const nextPosition = directoryPosition + 46 + nameSize;
    if (index.getUint32(0, true) !== 0x02014b50 || index.getUint32(8, true) !== 0x0800
        || index.getUint32(20, true) !== size || index.getUint16(30, true) !== 0
        || index.getUint16(32, true) !== 0 || index.getUint16(34, true) !== 0
        || index.getUint32(42, true) !== localPosition
        || nameSize === 0 || nextPosition > endOffset) {
      throw new Error(invalid);
    }

    const local = await zipView(file, localPosition, 30);
    const dataStart = localPosition + 30 + nameSize;
    const dataEnd = dataStart + size;
    if (local.getUint32(0, true) !== 0x04034b50 || local.getUint32(6, true) !== 0x0800
        || local.getUint32(14, true) !== index.getUint32(16, true)
        || local.getUint32(18, true) !== size || local.getUint32(22, true) !== size
        || local.getUint16(26, true) !== nameSize || local.getUint16(28, true) !== 0
        || dataEnd > directoryOffset) {
      throw new Error(invalid);
    }

    const nameBytes = await file.slice(directoryPosition + 46, nextPosition).arrayBuffer();
    const localNameBytes = await file.slice(localPosition + 30, dataStart).arrayBuffer();
    let name;
    try {
      name = decoder.decode(nameBytes);
      if (decoder.decode(localNameBytes) !== name) throw new Error(invalid);
    } catch {
      throw new Error(invalid);
    }
    if (!/\.arc$/i.test(name) || /[\\/:\x00-\x1f]/.test(name)) {
      throw new Error("Для распаковки ZIP должен содержать только файлы .arc.");
    }

    const archive = file.slice(dataStart, dataEnd);
    if (await zipCrc(archive) !== index.getUint32(16, true)) throw new Error(invalid);
    archives.push(new File([archive], name));
    directoryPosition = nextPosition;
    localPosition = dataEnd;
  }
  if (directoryPosition !== endOffset || localPosition !== directoryOffset) throw new Error(invalid);
  return archives;
}

async function downloadAll() {
  const entries = queues[mode].filter(entry => entry.state === "done");
  if (running || packing || readingZip || entries.length < 2) return;
  packing = true;
  zipStatus.hidden = false;
  zipStatus.textContent = "Подготовка ZIP…";
  render();
  try {
    const zip = await createZip(entries);
    const url = URL.createObjectURL(zip);
    const link = document.createElement("a");
    link.href = url;
    link.download = mode === "compress" ? "archiver-results.zip" : "restored-files.zip";
    link.click();
    setTimeout(() => URL.revokeObjectURL(url), 60000);
    zipStatus.hidden = true;
  } catch (error) {
    zipStatus.textContent = error.message || "Не удалось собрать ZIP.";
  } finally {
    packing = false;
    render();
  }
}

function addCell(row, value, className) {
  const cell = row.insertCell();
  cell.textContent = value;
  if (className) cell.className = className;
  return cell;
}

function render() {
  const entries = queues[mode];
  const completed = entries.filter(entry => entry.state === "done");
  const inputSize = completed.reduce((sum, entry) => sum + entry.file.size, 0);
  const outputSize = completed.reduce((sum, entry) => sum + entry.resultSize, 0);
  const canRun = entries.some(entry => entry.state === "pending" || entry.state === "error");
  const stateText = { pending: "В очереди", working: "Обработка…", done: "Готово" };

  queue.hidden = entries.length === 0;
  const busy = running || packing || readingZip;
  pickButton.disabled = busy;
  clearButton.disabled = busy;
  runButton.disabled = busy || !canRun;
  downloadAllButton.hidden = completed.length < 2;
  downloadAllButton.disabled = busy;
  downloadAllButton.textContent = "Скачать всё (" + completed.length + ")";
  runButton.textContent = modes[mode].action;
  dropHint.textContent = modes[mode].hint;
  modeButtons.forEach(button => {
    button.disabled = busy;
    button.setAttribute("aria-pressed", String(button.dataset.mode === mode));
  });

  // Имена файлов и сообщения сервера вставляются как текст.
  results.replaceChildren();
  for (const entry of entries) {
    const row = results.insertRow();
    addCell(row, entry.file.name, "filename");
    addCell(row, formatSize(entry.file.size));
    addCell(row, entry.resultSize === undefined ? "—" : formatSize(entry.resultSize));
    addCell(row, entry.resultSize === undefined ? "—" : formatRatio(entry.file.size, entry.resultSize));
    addCell(row, entry.duration === undefined ? "—" : entry.duration + " мс");
    const stateCell = addCell(row, entry.error || stateText[entry.state], "row-status");
    stateCell.dataset.state = entry.state === "invalid" ? "error" : entry.state;
    const action = addCell(row, "—");
    if (entry.url) {
      const link = document.createElement("a");
      link.className = "download";
      link.href = entry.url;
      link.download = downloadName(entry.file.name);
      link.textContent = "Скачать";
      link.setAttribute("aria-label", "Скачать " + link.download);
      action.replaceChildren(link);
    }
  }

  totals.hidden = completed.length === 0;
  document.getElementById("total-count").textContent = completed.length + " из " + entries.length;
  document.getElementById("total-input").textContent = formatSize(inputSize);
  document.getElementById("total-output").textContent = formatSize(outputSize);
  document.getElementById("total-ratio").textContent = formatRatio(inputSize, outputSize);
}

function showQueueSize() {
  const count = queues[mode].length;
  status.textContent = count ? "В списке: " + count : "Файлы ещё не выбраны";
}

async function addFiles(files) {
  if (running || packing || readingZip) return;
  const entries = queues[mode];
  try {
    for (const file of files) {
      if (mode === "compress" || !/\.zip$/i.test(file.name)) {
        entries.push({ file, state: "pending" });
        continue;
      }

      readingZip = true;
      status.textContent = "Открываем ZIP: " + file.name;
      render();
      try {
        const archives = await readZip(file);
        for (const archive of archives) entries.push({ file: archive, state: "pending" });
      } catch (error) {
        entries.push({ file, state: "invalid", error: error.message || "Не удалось открыть ZIP." });
      }
    }
  } finally {
    readingZip = false;
    showQueueSize();
    render();
  }
}

async function processFile(entry) {
  entry.state = "working";
  entry.error = "";
  render();

  const started = performance.now();
  try {
    const headers = { "Content-Type": "application/octet-stream" };
    const token = tokenInput.value.trim();
    if (token) headers.Authorization = "Bearer " + token;

    // Каждый файл передаётся отдельным запросом с исходными байтами.
    const response = await fetch(modes[mode].endpoint, {
      method: "POST",
      headers,
      body: entry.file
    });
    if (!response.ok) {
      const payload = await response.json().catch(() => null);
      if (response.status === 401) {
        access.hidden = false;
        access.open = true;
        entry.error = "Требуется действующий токен";
      } else {
        entry.error = payload?.error?.message || "Ошибка сервера (" + response.status + ")";
      }
      entry.state = "error";
      return;
    }

    const blob = await response.blob();
    entry.blob = blob;
    entry.resultSize = blob.size;
    entry.url = URL.createObjectURL(blob);
    entry.state = "done";
  } catch {
    entry.error = "Не удалось получить ответ сервиса";
    entry.state = "error";
  } finally {
    entry.duration = Math.round(performance.now() - started);
    render();
  }
}

async function runQueue() {
  const pending = queues[mode].filter(entry => entry.state === "pending" || entry.state === "error");
  if (running || packing || readingZip || pending.length === 0) return;
  running = true;
  tokenInput.disabled = true;

  let failed = 0;
  try {
    for (const [index, entry] of pending.entries()) {
      status.textContent = "Обработка: " + (index + 1) + " из " + pending.length;
      await processFile(entry);
      if (entry.state === "error") failed++;
    }
    status.textContent = "Готово: " + (pending.length - failed) + " из " + pending.length
      + (failed ? ". Ошибок: " + failed : "");
  } finally {
    running = false;
    tokenInput.disabled = false;
    render();
  }
}

modeButtons.forEach(button => {
  button.addEventListener("click", () => {
    if (running || packing || readingZip) return;
    mode = button.dataset.mode;
    zipStatus.hidden = true;
    showQueueSize();
    render();
  });
});

pickButton.addEventListener("click", () => fileInput.click());
fileInput.addEventListener("change", () => {
  addFiles(Array.from(fileInput.files));
  fileInput.value = "";
});
clearButton.addEventListener("click", () => {
  for (const entry of queues[mode]) {
    if (entry.url) URL.revokeObjectURL(entry.url);
  }
  queues[mode] = [];
  zipStatus.hidden = true;
  showQueueSize();
  render();
});
runButton.addEventListener("click", runQueue);
downloadAllButton.addEventListener("click", downloadAll);

dropArea.addEventListener("dragenter", event => {
  event.preventDefault();
  if (!running && !packing && !readingZip && event.dataTransfer.types.includes("Files")) {
    dragDepth++;
    dropArea.classList.add("dragging");
  }
});
dropArea.addEventListener("dragover", event => {
  event.preventDefault();
  event.dataTransfer.dropEffect = running || packing || readingZip ? "none" : "copy";
});
dropArea.addEventListener("dragleave", () => {
  dragDepth = Math.max(0, dragDepth - 1);
  if (dragDepth === 0) dropArea.classList.remove("dragging");
});
dropArea.addEventListener("drop", event => {
  event.preventDefault();
  dragDepth = 0;
  dropArea.classList.remove("dragging");
  addFiles(Array.from(event.dataTransfer.files));
});
render();
</script>
</body>
</html>
""";
}

// Объявления типов — только в конце файла: после них верхнеуровневый код писать нельзя (ошибка CS8803)
sealed class BodyTooLargeException : Exception { }
