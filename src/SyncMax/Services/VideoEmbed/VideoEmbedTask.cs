namespace SyncMax.Services.VideoEmbed;

/// <summary>
/// Что происходит с видео прямо сейчас. Нужно только для показа пользователю
/// (см. <see cref="VideoEmbedTexts"/>): пока видео едет, статусное сообщение в чате
/// переписывается под текущий этап.
///
/// Первые четыре этапа — поле <c>phase</c> сервиса-загрузчика (см. c:\sync_video\docs\API.md),
/// последние два наши собственные: сервис живёт отдельным приложением (возможно, на другой
/// машине), поэтому готовый файл сначала едет по сети к нам (<see cref="ResultDownload"/>),
/// и только потом — в мессенджеры (<see cref="Uploading"/>).
/// </summary>
public enum VideoTaskStage
{
    /// <summary>Задача принята сервисом и ждёт свободного слота.</summary>
    Queued,

    /// <summary>Сервис читает метаданные видео (длительность, форматы).</summary>
    Probing,

    /// <summary>Сервис качает видео с YouTube — единственный этап с процентами от сервиса.</summary>
    DownloadSource,

    /// <summary>Сервис приводит файл к MP4/H.264/AAC.</summary>
    Converting,

    /// <summary>Мы выкачиваем готовый файл с сервиса к себе (проценты считаем сами).</summary>
    ResultDownload,

    /// <summary>Мы заливаем файл в мессенджеры.</summary>
    Uploading
}

/// <summary>
/// Ход выполнения задачи. <see cref="Percent"/> есть только когда этап измерим (скачивание
/// с известным размером файла) — остальные этапы показываются без числа.
/// </summary>
public sealed record VideoTaskProgress(VideoTaskStage Stage, int? Percent);

/// <summary>
/// Итог: путь к скачанному временному файлу либо код причины, по которой видео не будет
/// (коды сервиса — <c>VIDEO_TOO_LONG</c>, <c>UNAVAILABLE</c> и т.п., плюс наши собственные
/// из <see cref="VideoEmbedErrors"/>). Код нужен, чтобы в чате вместо статуса показать
/// человеку внятную причину, а не молча оставить «скачивается…».
/// </summary>
public sealed record VideoDownloadResult(string? FilePath, string? ErrorCode)
{
    public static VideoDownloadResult Ok(string filePath) => new(filePath, null);

    public static VideoDownloadResult Failed(string errorCode) => new(null, errorCode);
}

/// <summary>
/// Лимиты на ролик, которые бот отправляет сервису-загрузчику вместе с задачей: сервис своих
/// не хранит, ограничения задаёт заказчик (см. <c>VideoEmbed:MaxDurationSeconds</c> и
/// <c>MaxFileSizeBytes</c>). Здесь же — их человеческий вид: если сервис отказал по лимиту,
/// в чате должно быть видно не только «слишком длинное», но и насколько именно.
/// </summary>
public sealed record VideoEmbedLimits(int MaxDurationSeconds, long MaxFileSizeBytes)
{
    /// <summary>Длительность словами: «90 мин» либо «45 с» для совсем коротких лимитов.</summary>
    public string DurationText => MaxDurationSeconds >= 60
        ? $"{MaxDurationSeconds / 60} мин"
        : $"{MaxDurationSeconds} с";

    /// <summary>Размер словами: гигабайты, если лимит от гигабайта, иначе мегабайты.</summary>
    public string SizeText
    {
        get
        {
            const long megabyte = 1024 * 1024;
            const long gigabyte = 1024 * megabyte;
            return MaxFileSizeBytes >= gigabyte
                ? $"{(double)MaxFileSizeBytes / gigabyte:0.#} ГБ"
                : $"{MaxFileSizeBytes / megabyte} МБ";
        }
    }
}

/// <summary>Коды причин, которых нет у сервиса — они возникают на нашей стороне.</summary>
public static class VideoEmbedErrors
{
    /// <summary>Сервис не ответил, ответил не тем или оборвал соединение.</summary>
    public const string ServiceError = "SERVICE_ERROR";

    /// <summary>Задача не завершилась за <c>VideoEmbed:MaxWaitSeconds</c>.</summary>
    public const string Timeout = "TIMEOUT";

    /// <summary>Видео скачано, но мессенджер его не принял — ни правкой статуса, ни отправкой.</summary>
    public const string SendFailed = "SEND_FAILED";
}
