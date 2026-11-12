using System.Buffers;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace SyncMax.Services.VideoEmbed;

/// <summary>
/// Транспорт к сервису-загрузчику sync_video (протокол — c:\sync_video\docs\AI_CONTEXT.md):
/// поставить задачу, спросить статус, забрать готовый файл. Только HTTP — ни ожидания
/// готовности, ни показа хода работы здесь нет, этим занимается <see cref="VideoEmbedDownloader"/>.
///
/// Сервис — отдельное приложение и может стоять на другой машине, поэтому <c>downloadUrl</c>
/// из ответа никогда не трактуется как путь в файловой системе: это относительный HTTP-адрес,
/// файл всегда выкачивается к себе во временный файл (см. <see cref="DownloadResultAsync"/>).
///
/// Исключения наружу не пробрасываются: любая неудача — это код причины, потому что вся
/// функция «видео из ссылок» необязательная.
/// </summary>
public sealed class SyncVideoApi
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Размер буфера при выкачивании результата — как у стандартного Stream.CopyTo.</summary>
    private const int CopyBufferSize = 81920;

    private readonly HttpClient _http;
    private readonly ILogger<SyncVideoApi> _logger;

    /// <summary>
    /// Клиент одного экземпляра сервиса. Экземпляров может быть несколько (основной и запасной,
    /// см. <see cref="VideoEmbedDownloader"/>), поэтому адрес и ключ передаются явно, а не
    /// берутся из настроек, и класс не регистрируется в DI.
    /// </summary>
    public SyncVideoApi(HttpClient http, string baseUrl, string apiKey, ILogger<SyncVideoApi> logger)
    {
        _logger = logger;

        if (!string.IsNullOrWhiteSpace(baseUrl))
            http.BaseAddress = new Uri(baseUrl);
        if (!string.IsNullOrWhiteSpace(apiKey))
            http.DefaultRequestHeaders.Add("X-API-Key", apiKey);

        _http = http;
    }

    /// <summary>Задан базовый адрес сервиса — без него функция отключена целиком.</summary>
    public bool IsConfigured => _http.BaseAddress is not null;

    /// <summary>Адрес сервиса — для логов, чтобы по журналу было видно, к кому ходили.</summary>
    public Uri? BaseAddress => _http.BaseAddress;

    /// <summary>
    /// Ставит ссылку в очередь, передавая лимиты заказчика: сервис своих не хранит и отбраковывает
    /// неподходящий ролик сразу после чтения метаданных, ничего не скачивая (ответ на опрос —
    /// <c>VIDEO_TOO_LONG</c>/<c>FILE_TOO_LARGE</c>). TaskId = null означает отказ уже на постановке,
    /// причина — в ErrorCode.
    /// </summary>
    public async Task<SyncVideoTaskCreated> CreateTaskAsync(string url, VideoEmbedLimits limits, CancellationToken ct)
    {
        try
        {
            var request = new
            {
                url,
                maxDurationSec = limits.MaxDurationSeconds,
                maxFileSizeBytes = limits.MaxFileSizeBytes
            };
            using var response = await _http.PostAsJsonAsync("/api/v1/tasks", request, JsonOptions, ct);

            if (response.StatusCode != System.Net.HttpStatusCode.Accepted)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                var code = ParseErrorCode(body);
                _logger.LogWarning("sync_video: POST /tasks для {Url} вернул {Status} ({Code}): {Body}",
                    url, response.StatusCode, code, body);
                return new SyncVideoTaskCreated(null, code);
            }

            var created = await response.Content.ReadFromJsonAsync<TaskCreatedResponse>(JsonOptions, ct);
            if (created?.TaskId is not { Length: > 0 } taskId)
            {
                _logger.LogWarning("sync_video: POST /tasks для {Url} принят, но taskId в ответе нет.", url);
                return new SyncVideoTaskCreated(null, VideoEmbedErrors.ServiceError);
            }

            _logger.LogInformation(
                "sync_video: задача {TaskId} поставлена в очередь ({Url}, сервис {Service}, лимиты: {Duration} с / {Bytes} байт).",
                taskId, url, BaseAddress, limits.MaxDurationSeconds, limits.MaxFileSizeBytes);
            return new SyncVideoTaskCreated(taskId, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "sync_video: не удалось поставить задачу для {Url}.", url);
            return new SyncVideoTaskCreated(null, VideoEmbedErrors.ServiceError);
        }
    }

    /// <summary>
    /// Текущее состояние задачи. null — спросить не удалось (сеть, не-200, нечитаемый ответ);
    /// вызывающий решает, прекращать ли ожидание. Отдельно не логируется на каждом опросе:
    /// опрос идёт каждые несколько секунд, в журнал пишутся только смены этапа и ошибки.
    /// </summary>
    public async Task<SyncVideoTaskStatus?> GetTaskAsync(string taskId, CancellationToken ct)
    {
        try
        {
            using var response = await _http.GetAsync($"/api/v1/tasks/{taskId}", ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("sync_video: опрос задачи {TaskId} вернул {Status}.", taskId, response.StatusCode);
                return null;
            }

            var status = await response.Content.ReadFromJsonAsync<TaskStatusResponse>(JsonOptions, ct);
            if (status is null)
            {
                _logger.LogWarning("sync_video: пустой ответ на опрос задачи {TaskId}.", taskId);
                return null;
            }

            return new SyncVideoTaskStatus(
                status.Status, status.Phase, status.Progress, status.DownloadUrl,
                status.Error?.Code, status.Error?.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "sync_video: не удалось опросить задачу {TaskId}.", taskId);
            return null;
        }
    }

    /// <summary>
    /// Выкачивает готовый файл во временный файл на диске, сообщая прогресс: сервис отдаёт
    /// относительный <paramref name="downloadUrl"/>, который резолвится к адресу сервиса, —
    /// файл едет по сети, а не берётся с локального диска, поэтому этот шаг на десятках
    /// мегабайт заметен и показывается пользователю наравне со скачиванием с YouTube.
    ///
    /// <paramref name="onProgress"/> получает процент (null, если сервер не сообщил размер)
    /// и число уже полученных байт; зовётся не чаще чем раз в <see cref="ReportInterval"/>
    /// или на каждые 5% — чаще нет смысла, всё равно упрётся в троттлинг правок сообщений.
    /// </summary>
    public async Task<SyncVideoDownload> DownloadResultAsync(
        string downloadUrl, Func<int?, long, CancellationToken, Task>? onProgress, CancellationToken ct)
    {
        string? path = null;
        try
        {
            using var response = await _http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("sync_video: скачивание результата {Url} вернуло {Status}.",
                    downloadUrl, response.StatusCode);
                return new SyncVideoDownload(null, 0, VideoEmbedErrors.ServiceError);
            }

            var total = response.Content.Headers.ContentLength;
            _logger.LogInformation("sync_video: скачиваю результат {Url} ({Size}).",
                downloadUrl, total is { } size ? $"{size / 1024} КБ" : "размер неизвестен");

            var started = Stopwatch.StartNew();
            path = TempFiles.NewPath(".mp4");
            var copied = await CopyToFileAsync(response, path, total, onProgress, ct);

            _logger.LogInformation("sync_video: результат {Url} получен: {Bytes} КБ за {Seconds:0.0} с.",
                downloadUrl, copied / 1024, started.Elapsed.TotalSeconds);
            return new SyncVideoDownload(path, copied, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            TempFiles.TryDelete(path);
            _logger.LogWarning(ex, "sync_video: не удалось скачать результат {Url}.", downloadUrl);
            return new SyncVideoDownload(null, 0, VideoEmbedErrors.ServiceError);
        }
    }

    /// <summary>Пауза между отчётами о ходе скачивания, когда процент не двигается на 5.</summary>
    private static readonly TimeSpan ReportInterval = TimeSpan.FromSeconds(2);

    private static async Task<long> CopyToFileAsync(
        HttpResponseMessage response, string path, long? total,
        Func<int?, long, CancellationToken, Task>? onProgress, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            await using var source = await response.Content.ReadAsStreamAsync(ct);
            await using var file = File.Create(path);

            long copied = 0;
            var lastReport = DateTime.UtcNow;
            var lastPercent = -1;

            int read;
            while ((read = await source.ReadAsync(buffer.AsMemory(0, CopyBufferSize), ct)) > 0)
            {
                await file.WriteAsync(buffer.AsMemory(0, read), ct);
                copied += read;

                if (onProgress is null)
                    continue;

                var percent = total is > 0 ? (int)(copied * 100 / total.Value) : (int?)null;
                if (percent / 5 != lastPercent / 5 && DateTime.UtcNow - lastReport >= ReportInterval)
                {
                    lastPercent = percent ?? -1;
                    lastReport = DateTime.UtcNow;
                    await onProgress(percent, copied, ct);
                }
            }

            return copied;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Код причины из тела ответа сервиса; если тело не разобрать — по HTTP-статусу.</summary>
    private static string ParseErrorCode(string body)
    {
        try
        {
            var error = string.IsNullOrWhiteSpace(body)
                ? null
                : JsonSerializer.Deserialize<TaskErrorEnvelope>(body, JsonOptions);
            if (error?.Error?.Code is { Length: > 0 } code)
                return code;
        }
        catch (JsonException)
        {
            // Не JSON — значит, отвечал не сам сервис (прокси, заглушка): причина неизвестна.
        }

        return VideoEmbedErrors.ServiceError;
    }

    private sealed record TaskCreatedResponse([property: JsonPropertyName("taskId")] string TaskId);

    private sealed record TaskStatusResponse(
        [property: JsonPropertyName("status")] string Status,
        [property: JsonPropertyName("phase")] string? Phase,
        [property: JsonPropertyName("progress")] int? Progress,
        [property: JsonPropertyName("downloadUrl")] string? DownloadUrl,
        [property: JsonPropertyName("error")] TaskErrorResponse? Error);

    private sealed record TaskErrorEnvelope(
        [property: JsonPropertyName("error")] TaskErrorResponse? Error);

    private sealed record TaskErrorResponse(
        [property: JsonPropertyName("code")] string Code,
        [property: JsonPropertyName("message")] string Message);
}

/// <summary>Ответ на постановку задачи: id либо код причины отказа.</summary>
public sealed record SyncVideoTaskCreated(string? TaskId, string? ErrorCode);

/// <summary>
/// Состояние задачи как его отдаёт сервис. <c>Phase</c>/<c>Progress</c> появились позже самой
/// функции, поэтому их может не быть — старый сервис различает только «в очереди» и «в работе».
/// </summary>
public sealed record SyncVideoTaskStatus(
    string Status, string? Phase, int? Progress, string? DownloadUrl, string? ErrorCode, string? ErrorMessage);

/// <summary>Итог выкачивания результата: путь к временному файлу и его размер либо причина.</summary>
public sealed record SyncVideoDownload(string? FilePath, long Bytes, string? ErrorCode);
