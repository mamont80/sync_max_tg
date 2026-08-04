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
    private readonly SyncVideoApi _api;
    private readonly VideoEmbedOptions _options;
    private readonly ILogger<VideoEmbedDownloader> _logger;

    public VideoEmbedDownloader(SyncVideoApi api, IOptions<VideoEmbedOptions> options, ILogger<VideoEmbedDownloader> logger)
    {
        _api = api;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>Сервис настроен — без адреса функция отключена целиком.</summary>
    public bool IsConfigured => _api.IsConfigured;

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

        var created = await _api.CreateTaskAsync(url, Limits, ct);
        if (created.TaskId is not { } taskId)
            return VideoDownloadResult.Failed(created.ErrorCode ?? VideoEmbedErrors.ServiceError);

        return await WaitAndFetchAsync(taskId, url, onProgress, ct);
    }

    private async Task<VideoDownloadResult> WaitAndFetchAsync(
        string taskId, string url, Func<VideoTaskProgress, CancellationToken, Task>? onProgress, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(_options.MaxWaitSeconds);
        var pollInterval = TimeSpan.FromSeconds(Math.Max(1, _options.PollIntervalSeconds));
        VideoTaskStage? lastStage = null;

        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(pollInterval, ct);

            var status = await _api.GetTaskAsync(taskId, ct);
            if (status is null)
                return VideoDownloadResult.Failed(VideoEmbedErrors.ServiceError);

            switch (status.Status)
            {
                case "completed" when status.DownloadUrl is { Length: > 0 } downloadUrl:
                    return await FetchResultAsync(taskId, downloadUrl, onProgress, ct);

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
        string taskId, string downloadUrl, Func<VideoTaskProgress, CancellationToken, Task>? onProgress, CancellationToken ct)
    {
        _logger.LogInformation("Видео-функция: задача {TaskId} готова, забираю результат {Url}.", taskId, downloadUrl);
        await ReportAsync(onProgress, new VideoTaskProgress(VideoTaskStage.ResultDownload, null), ct);

        var download = await _api.DownloadResultAsync(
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
