using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SyncMax.Messengers;
using SyncMax.Models;
using SyncMax.Services.Stats;

namespace SyncMax.Services.VideoEmbed;

/// <summary>
/// Опциональное дополнение к обычной пересылке (см. <see cref="MessageRelayService"/>): если в
/// сообщении есть ссылка на YouTube-видео/Shorts, скачивает само видео через внешний сервис
/// (<see cref="VideoEmbedDownloader"/> поверх <see cref="SyncVideoApi"/>) и публикует его
/// в оба чата связки — и в тот, откуда пришло
/// сообщение, и в связанный, — чтобы по обе стороны видео можно было посмотреть не переходя
/// по ссылке.
///
/// Тот же механизм работает и без всякой связки — когда ссылку прислали боту в личный чат
/// (<see cref="TryHandleDirectInBackground"/>): адресат тогда один, сам этот диалог, а всё
/// остальное (статусное сообщение, прогресс, замена его готовым видео) не отличается ничем.
/// Поэтому и детектирование ссылки, и запуск задачи — одни на оба входа
/// (<see cref="TryStartInBackground"/>): расходятся они только в списке чатов-адресатов и
/// в подписи.
///
/// Порядок в чате важен и задан жёстко: сначала уходит сам репост оригинала (его этот сервис
/// не касается — <see cref="TryRelayInBackground"/> вызывается уже ПОСЛЕ отправки), затем
/// сразу же — статусное сообщение, которое занимает место в ленте и показывает ход загрузки
/// («в очереди», «скачивается 45%»), и в него же по готовности встаёт само видео
/// (<see cref="VideoEmbedStatusBoard"/>). Публиковать видео «когда скачается» отдельным
/// сообщением нельзя: за минуты загрузки чат уходит вперёд, и видео теряет связь с ссылкой.
///
/// Вся работа идёт в фоне, не блокируя пересылку: скачивание может занимать от секунд до
/// нескольких минут (очередь на сервисе, скачивание, конвертация), и ждать этого на горячем
/// пути (последовательная обработка апдейтов в *BotService) значило бы задерживать обработку
/// следующих сообщений того же бота. Поэтому <see cref="TryRelayInBackground"/> только
/// проверяет условия и уводит всё остальное — включая отправку статусного сообщения — в
/// <see cref="Task.Run(Func{Task}, CancellationToken)"/>, чтобы на вызывающем потоке не
/// осталось даже начала запроса; любая ошибка там — не более чем потерянное необязательное
/// сообщение, наружу не пробрасывается.
///
/// Фоновая задача намеренно берёт токен отмены из <see cref="IHostApplicationLifetime"/>, а не
/// токен вызывающего: в режиме Webhook это <c>HttpContext.RequestAborted</c>, который отменяется
/// вскоре после завершения HTTP-ответа на апдейт — задача, ещё скачивающая видео (минуты),
/// оборвалась бы почти сразу же после старта. Переживать нужно только остановку приложения.
/// </summary>
public sealed class VideoEmbedRelayService
{
    private readonly VideoEmbedDownloader _downloader;
    private readonly RelayStatsCollector _stats;
    private readonly IReadOnlyDictionary<MessengerType, IMessengerApiClient> _clients;
    private readonly CancellationToken _appStopping;
    private readonly ILogger<VideoEmbedRelayService> _logger;

    public VideoEmbedRelayService(
        VideoEmbedDownloader downloader, RelayStatsCollector stats, IEnumerable<IMessengerApiClient> clients,
        IHostApplicationLifetime lifetime, ILogger<VideoEmbedRelayService> logger)
    {
        _downloader = downloader;
        _stats = stats;
        _clients = clients.ToDictionary(c => c.Messenger);
        _appStopping = lifetime.ApplicationStopping;
        _logger = logger;
    }

    /// <summary>
    /// Проверяет условия (связка допускает фичу, сервис настроен, в тексте есть ссылка) и, если
    /// они выполнены, запускает обработку в фоне. Вызывать только ПОСЛЕ того, как сам оригинал
    /// уже переслан, и только для сообщений, для которых пересылка разрешена (модерацией не
    /// заблокирована, направление связки проверено вызывающим) — этот метод сам направление
    /// не проверяет.
    /// </summary>
    public void TryRelayInBackground(
        ChatLink link, MessengerType source, string sourceChatId, string? senderName, FormattedText originalCaption)
    {
        if (!link.VideoEmbedEnabled)
            return;

        // Билет на запись в статистику: скачивание закончится через минуты, когда связки под
        // рукой уже не будет. Связка без аккаунта не считается — вешать показатели не на что.
        var ticket = link.AccountId is { } accountId
            ? new RelayStatsTicket(accountId, link.Id,
                source == MessengerType.Max ? RepostDirection.MaxToTg : RepostDirection.TgToMax)
            : null;

        TryStartInBackground(
            originalCaption, source, sourceChatId,
            targets: [.. Targets(link, source, sourceChatId)],
            caption: url => VideoEmbedTexts.Caption(source, senderName, url),
            ticket: ticket,
            context: $"связка {link.Id}");
    }

    /// <summary>
    /// То же самое для ссылки, присланной боту в личный чат: связки нет, адресат один — этот же
    /// диалог (<paramref name="chatId"/> — id чата в терминах платформы, не пользователя).
    /// Возвращает true, если ссылка найдена и задача взята в работу: вызывающий *BotService по
    /// этому признаку прекращает обычный разбор сообщения, иначе ссылку разбирал бы ещё и
    /// <see cref="LinkingService"/> и отвечал бы на неё справкой.
    ///
    /// В статистику такое скачивание не попадает: она ведётся по аккаунту и связке, а у чата
    /// с ботом нет ни того, ни другого (см. <c>docs/accounts-subscriptions-standalone-chats.md</c>).
    /// </summary>
    public bool TryHandleDirectInBackground(MessengerType messenger, string chatId, FormattedText text)
    {
        if (!_clients.TryGetValue(messenger, out var client))
            return false;

        return TryStartInBackground(
            text, messenger, chatId,
            targets: [(client, chatId)],
            caption: VideoEmbedTexts.DirectCaption,
            ticket: null,
            context: "личный чат");
    }

    /// <summary>
    /// Единственная точка детектирования ссылки и запуска работы — общая и для связанных чатов,
    /// и для личного. Проверяет, настроен ли сервис и есть ли в тексте ссылка, после чего уводит
    /// всё остальное в фон. <paramref name="caption"/> вызывается уже с найденной ссылкой:
    /// подпись у двух входов разная, а всё, что до неё, — одинаковое.
    /// <paramref name="context"/> попадает только в журнал.
    /// </summary>
    private bool TryStartInBackground(
        FormattedText text, MessengerType source, string sourceChatId,
        IReadOnlyList<(IMessengerApiClient Client, string ChatId)> targets,
        Func<string, FormattedText> caption, RelayStatsTicket? ticket, string context)
    {
        if (!_downloader.IsConfigured || targets.Count == 0)
            return false;

        var url = YouTubeLinkExtractor.TryFind(text);
        if (url is null)
            return false;

        _logger.LogInformation("Видео-функция: в сообщении из {Messenger}:{ChatId} найдена ссылка {Url} — беру в работу ({Context}).",
            source, sourceChatId, url, context);

        _ = Task.Run(
            () => RunAsync(targets, caption(url), source, sourceChatId, url, ticket, context, _appStopping),
            CancellationToken.None);
        return true;
    }

    private async Task RunAsync(
        IReadOnlyList<(IMessengerApiClient Client, string ChatId)> targets, FormattedText caption,
        MessengerType source, string sourceChatId, string url, RelayStatsTicket? ticket, string context,
        CancellationToken ct)
    {
        string? filePath = null;
        VideoEmbedStatusBoard? board = null;
        try
        {
            board = await VideoEmbedStatusBoard.PostAsync(
                targets, caption, VideoEmbedTexts.QueuedLine, _logger, ct);

            var result = await _downloader.DownloadAsync(
                url, (progress, token) => board.ShowAsync(VideoEmbedTexts.StatusLine(progress), token), ct);

            if (result.FilePath is not { } path)
            {
                // Отказ по нашим же лимитам (VIDEO_TOO_LONG/FILE_TOO_LARGE) — обычный, ожидаемый
                // исход, а не поломка: пользователю в чате называется конкретный предел.
                await board.FailAsync(VideoEmbedTexts.FailureLine(result.ErrorCode, _downloader.Limits), ct);
                _logger.LogWarning("Видео-функция: видео по ссылке {Url} не получено ({Code}); лимиты: {Duration} с / {Bytes} байт.",
                    url, result.ErrorCode, _downloader.Limits.MaxDurationSeconds, _downloader.Limits.MaxFileSizeBytes);
                return;
            }

            filePath = path;

            // Скачанное считаем здесь, а не после отправки: ресурс потрачен именно на скачивание,
            // и дошло ли видео до чатов, на этот расход уже не влияет. Размер снимаем до отправки —
            // в finally файл удаляется, и по нему размер уже не узнать (как и в MessageRelayService).
            RecordDownload(ticket, path, url);

            // Последний этап — заливка файла в мессенджеры; она тоже занимает секунды,
            // и пользователь должен видеть, что это уже не «скачивание», а отправка.
            await board.ShowAsync(
                VideoEmbedTexts.StatusLine(new VideoTaskProgress(VideoTaskStage.Uploading, null)), force: true, ct);
            _logger.LogInformation("Видео-функция: отправляю видео по ссылке {Url} ({Context}).", url, context);

            var delivered = await board.PublishAsync(new MediaAttachment { Kind = MediaKind.Video, FilePath = path }, ct);

            if (delivered)
                _logger.LogInformation("Видео-функция: ссылка {Url} из {Messenger}:{ChatId} разослана во все чаты ({Context}).",
                    url, source, sourceChatId, context);
            else
                _logger.LogWarning("Видео-функция: видео по ссылке {Url} ({Context}) дошло не во все чаты — подробности выше.",
                    url, context);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Видео-функция: не удалось разослать видео по ссылке {Url}.", url);

            // Статусное сообщение уже висит в чатах — оставлять его с «скачивается…» нельзя.
            if (board is not null)
                await board.FailAsync(VideoEmbedTexts.FailureLine(VideoEmbedErrors.ServiceError), CancellationToken.None);
        }
        finally
        {
            TempFiles.TryDelete(filePath);
        }
    }

    /// <summary>
    /// Учитывает один скачанный ролик. Без билета (личный чат, связка без аккаунта) — молча
    /// ничего: статистике не на что опереться. Недоступный файл считается нулевым, как и в
    /// пересылке: показатели не повод потерять уже скачанное видео.
    /// </summary>
    private void RecordDownload(RelayStatsTicket? ticket, string filePath, string url)
    {
        if (ticket is null)
            return;

        long bytes;
        try
        {
            var file = new FileInfo(filePath);
            bytes = file.Exists ? file.Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Видео-функция: не удалось измерить файл по ссылке {Url} для статистики.", url);
            bytes = 0;
        }

        _stats.Record(ticket.AccountId, ticket.ChatLinkId, ticket.Direction, RelayStatsDelta.YouTube(bytes));
    }

    /// <summary>Оба чата связки: тот, откуда пришла ссылка, и связанный с ним.</summary>
    private IEnumerable<(IMessengerApiClient Client, string ChatId)> Targets(
        ChatLink link, MessengerType source, string sourceChatId)
    {
        var targetMessenger = source == MessengerType.Max ? MessengerType.Telegram : MessengerType.Max;
        var targetChatId = source == MessengerType.Max ? link.TgChatId : link.MaxChatId;

        if (_clients.TryGetValue(source, out var sourceClient))
            yield return (sourceClient, sourceChatId);

        if (_clients.TryGetValue(targetMessenger, out var targetClient))
            yield return (targetClient, targetChatId);
    }
}
