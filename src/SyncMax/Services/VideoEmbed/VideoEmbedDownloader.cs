using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SyncMax.Configuration;

namespace SyncMax.Services.VideoEmbed;

/// <summary>
/// Доводит одну ссылку до готового файла на диске: ставит задачу сервису-загрузчику
/// (<see cref="SyncVideoApi"/>), ждёт её выполнения, опрашивая статус, и выкачивает результат
/// к себе. Всё, что связано с HTTP-протоколом сервиса, живёт в <see cref="SyncVideoApi"/>;
/// здесь — только ожидание, этапы и причины отказа.
///
/// Ход работы отдаётся наружу колбэком <c>onProgress</c> — вызывающий
/// (<see cref="VideoEmbedRelayService"/>) показывает этап в статусном сообщении чата. Этапы
/// сервиса (<see cref="VideoTaskStage.Queued"/>…<see cref="VideoTaskStage.Converting"/>)
/// приходят из его ответа, <see cref="VideoTaskStage.ResultDownload"/> — наш собственный:
/// файл едет по сети с чужой машины и на десятках мегабайт это заметный этап.
///
/// Исключения наружу не выходят: неудача — это <see cref="VideoDownloadResult.ErrorCode"/>,
/// потому что вся функция необязательная.
/// </summary>
public sealed class VideoEmbedDownloader
{
    /// <summary>Имена именованных HttpClient (регистрация — в Program.cs).</summary>
    public const string PrimaryClient = "sync_video_primary";
    public const string FallbackClient = "sync_video_fallback";

    private readonly IReadOnlyList<SyncVideoApi> _apis;
    private readonly VideoEmbedOptions _options;
    private readonly ILogger<VideoEmbedDownloader> _logger;

    public VideoEmbedDownloader(
        IHttpClientFactory httpFactory, ILoggerFactory loggerFactory,
        IOptions<VideoEmbedOptions> options, ILogger<VideoEmbedDownloader> logger)
    {
        _options = options.Value;
        _logger = logger;

        // Порядок важен: основной первым, запасной — только после его неудачи.
        var apis = new List<SyncVideoApi>();
        if (!string.IsNullOrWhiteSpace(_options.BaseUrl))
            apis.Add(new SyncVideoApi(httpFactory.CreateClient(PrimaryClient),
                _options.BaseUrl, _options.ApiKey, loggerFactory.CreateLogger<SyncVideoApi>()));
        if (!string.IsNullOrWhiteSpace(_options.FallbackBaseUrl))
            apis.Add(new SyncVideoApi(httpFactory.CreateClient(FallbackClient),
                _options.FallbackBaseUrl,
                string.IsNullOrWhiteSpace(_options.FallbackApiKey) ? _options.ApiKey : _options.FallbackApiKey,
                loggerFactory.CreateLogger<SyncVideoApi>()));
        _apis = apis;
    }

    /// <summary>Хоть один сервис настроен — без адресов функция отключена целиком.</summary>
    public bool IsConfigured => _apis.Count > 0;

    /// <summary>
    /// Отказы, после которых имеет смысл пробовать другой экземпляр: сервис недоступен, завис или
    /// не смог скачать (например, YouTube блокирует IP дата-центра, а домашний IP пускает).
    /// Остальные коды — приговор самому ролику (слишком длинный, недоступен, плохая ссылка) и на
    /// другой машине будут теми же.
    /// </summary>
    private static bool IsRetryableOnOtherService(string? code) => code is
        VideoEmbedErrors.ServiceError or VideoEmbedErrors.Timeout
        or "DOWNLOAD_FAILED" or "QUEUE_TIMEOUT" or "QUEUE_FULL" or "INTERNAL_ERROR";

    /// <summary>
    /// Лимиты, с которыми ставятся задачи. Нужны и снаружи: если сервис отказал по лимиту,
    /// в сообщении чата показывается, какой именно предел превышен.
    /// </summary>
    public VideoEmbedLimits Limits => new(_options.MaxDurationSeconds, _options.MaxFileSizeBytes);

    /// <summary>
    /// Ставит ссылку в очередь, дожидается готовности и скачивает файл во временный файл на
    /// диске (см. <see cref="TempFiles"/>). При неудаче (видео недоступно, слишком длинное или
    /// большое, очередь переполнена, сервис не ответил, не дождались за
    /// <see cref="VideoEmbedOptions.MaxWaitSeconds"/>) возвращает код причины вместо пути.
    /// <paramref name="onProgress"/> вызывается на каждом опросе статуса и по ходу скачивания
    /// результата; его ошибки подавляются — показ хода работы не повод бросать саму загрузку.
    /// </summary>
    public async Task<VideoDownloadResult> DownloadAsync(
        string url, Func<VideoTaskProgress, CancellationToken, Task>? onProgress, CancellationToken ct)
    {
        if (!IsConfigured)
        {
            _logger.LogWarning("Видео-функция: сервис-загрузчик не настроен (VideoEmbed:BaseUrl пуст).");
            return VideoDownloadResult.Failed(VideoEmbedErrors.ServiceError);
        }

        VideoDownloadResult? result = null;
        for (var i = 0; i < _apis.Count; i++)
        {
            var api = _apis[i];
            result = await TryOnServiceAsync(api, url, onProgress, ct);
            if (result.FilePath is not null || !IsRetryableOnOtherService(result.ErrorCode))
                return result;

            if (i + 1 < _apis.Count)
                _logger.LogWarning(
                    "Видео-функция: сервис {Service} не справился ({Code}) для {Url} — пробую запасной {Next}.",
                    api.BaseAddress, result.ErrorCode, url, _apis[i + 1].BaseAddress);
        }

        return result!;
    }

    private async Task<VideoDownloadResult> TryOnServiceAsync(
        SyncVideoApi api, string url, Func<VideoTaskProgress, CancellationToken, Task>? onProgress, CancellationToken ct)
    {
        var created = await api.CreateTaskAsync(url, Limits, ct);
        if (created.TaskId is not { } taskId)
            return VideoDownloadResult.Failed(created.ErrorCode ?? VideoEmbedErrors.ServiceError);

        return await WaitAndFetchAsync(api, taskId, url, onProgress, ct);
    }

    private async Task<VideoDownloadResult> WaitAndFetchAsync(
        SyncVideoApi api, string taskId, string url, Func<VideoTaskProgress, CancellationToken, Task>? onProgress, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(_options.MaxWaitSeconds);
        var pollInterval = TimeSpan.FromSeconds(Math.Max(1, _options.PollIntervalSeconds));
        VideoTaskStage? lastStage = null;

        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(pollInterval, ct);

            var status = await api.GetTaskAsync(taskId, ct);
            if (status is null)
                return VideoDownloadResult.Failed(VideoEmbedErrors.ServiceError);

            switch (status.Status)
            {
                case "completed" when status.DownloadUrl is { Length: > 0 } downloadUrl:
                    return await FetchResultAsync(api, taskId, downloadUrl, onProgress, ct);

                // completed без downloadUrl — сервис противоречит сам себе; ждать нечего.
                case "completed":
                    _logger.LogWarning("Видео-функция: задача {TaskId} ({Url}) завершена без downloadUrl.", taskId, url);
                    return VideoDownloadResult.Failed(VideoEmbedErrors.ServiceError);

                case "failed":
                    _logger.LogWarning("Видео-функция: задача {TaskId} ({Url}) провалена сервисом: {Code} {Message}",
                        taskId, url, status.ErrorCode, status.ErrorMessage);
                    return VideoDownloadResult.Failed(status.ErrorCode ?? VideoEmbedErrors.ServiceError);

                default:
                    var progress = ToProgress(status);
                    LogStageChange(taskId, url, progress, ref lastStage);
                    await ReportAsync(onProgress, progress, ct);
                    break;
            }
        }

        _logger.LogWarning("Видео-функция: задача {TaskId} ({Url}) не завершилась за {Seconds} с.",
            taskId, url, _options.MaxWaitSeconds);
        return VideoDownloadResult.Failed(VideoEmbedErrors.Timeout);
    }

    /// <summary>
    /// Забирает готовый файл с сервиса, показывая проценты. Путь из ответа — HTTP-адрес на
    /// чужой машине, а не локальный файл, поэтому это полноценный отдельный этап.
    /// </summary>
    private async Task<VideoDownloadResult> FetchResultAsync(
        SyncVideoApi api, string taskId, string downloadUrl, Func<VideoTaskProgress, CancellationToken, Task>? onProgress, CancellationToken ct)
    {
        _logger.LogInformation("Видео-функция: задача {TaskId} готова, забираю результат {Url}.", taskId, downloadUrl);
        await ReportAsync(onProgress, new VideoTaskProgress(VideoTaskStage.ResultDownload, null), ct);

        var download = await api.DownloadResultAsync(
            downloadUrl,
            (percent, _, token) => ReportAsync(onProgress, new VideoTaskProgress(VideoTaskStage.ResultDownload, percent), token),
            ct);

        if (download.FilePath is not { } path)
            return VideoDownloadResult.Failed(download.ErrorCode ?? VideoEmbedErrors.ServiceError);

        _logger.LogInformation("Видео-функция: задача {TaskId} — файл получен ({Bytes} КБ), готов к отправке.",
            taskId, download.Bytes / 1024);
        return VideoDownloadResult.Ok(path);
    }

    /// <summary>Смена этапа — событие для журнала; сами опросы (каждые секунды) не логируются.</summary>
    private void LogStageChange(string taskId, string url, VideoTaskProgress progress, ref VideoTaskStage? lastStage)
    {
        if (lastStage == progress.Stage)
            return;

        lastStage = progress.Stage;
        _logger.LogInformation("Видео-функция: задача {TaskId} ({Url}) — этап {Stage}.", taskId, url, progress.Stage);
    }

    /// <summary>
    /// Этап и проценты для показа пользователю. Поля <c>phase</c>/<c>progress</c> у сервиса
    /// появились позже самой функции, поэтому их отсутствие — не ошибка: старый сервис
    /// различает только «в очереди» и «в работе», и статус тогда показывается без деталей.
    /// </summary>
    private static VideoTaskProgress ToProgress(SyncVideoTaskStatus status)
    {
        var stage = status.Phase switch
        {
            "queued" => VideoTaskStage.Queued,
            "probing" => VideoTaskStage.Probing,
            "downloading" => VideoTaskStage.DownloadSource,
            // done = сервис закончил, но результат мы ещё не забрали — для пользователя это
            // по-прежнему «идёт обработка».
            "converting" or "done" => VideoTaskStage.Converting,
            _ => status.Status == "running" ? VideoTaskStage.DownloadSource : VideoTaskStage.Queued
        };

        return new VideoTaskProgress(stage, stage == VideoTaskStage.DownloadSource ? status.Progress : null);
    }

    private async Task ReportAsync(
        Func<VideoTaskProgress, CancellationToken, Task>? onProgress, VideoTaskProgress progress, CancellationToken ct)
    {
        if (onProgress is null)
            return;

        try
        {
            await onProgress(progress, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Видео-функция: не удалось показать ход работы ({Stage}).", progress.Stage);
        }
    }
}
