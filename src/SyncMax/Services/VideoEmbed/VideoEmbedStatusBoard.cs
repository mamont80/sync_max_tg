using Microsoft.Extensions.Logging;
using SyncMax.Messengers;
using SyncMax.Models;

namespace SyncMax.Services.VideoEmbed;

/// <summary>
/// Статусные сообщения «видео из ссылок» — по одному в каждом чате связки (обычно их два: чат
/// MAX и чат Telegram), живущие один цикл загрузки. Видео при этом одно на всех: сюда приходит
/// один готовый файл, а чатов, куда его надо положить, несколько — отсюда и список
/// <see cref="ChatStatus"/>, это адресаты, а не файлы.
///
/// Сообщение отправляется СРАЗУ после пересылки оригинала и тем самым занимает своё место в
/// ленте: пока видео едет, в нём переписывается строка состояния, а готовое видео встаёт в это
/// же сообщение (<see cref="IMessengerApiClient.TryReplaceChatMessageMediaAsync"/>), а не
/// уезжает вниз за все сообщения, пришедшие за время загрузки.
///
/// Правки идут не чаще <see cref="MinEditInterval"/> и только при смене показанного текста:
/// опрос сервиса частый (секунды), а лимиты на правку есть у обеих платформ. Терминальные
/// состояния (готово, ошибка) показываются без задержки.
///
/// Ошибка в одном чате не мешает второму: каждая операция обёрнута отдельно, и в худшем случае
/// теряется необязательное сообщение.
/// </summary>
public sealed class VideoEmbedStatusBoard
{
    private static readonly TimeSpan MinEditInterval = TimeSpan.FromSeconds(5);

    private readonly List<ChatStatus> _chats;
    private readonly FormattedText _caption;
    private readonly ILogger _logger;

    /// <summary>
    /// Одна правка сообщений за раз. Фоновые показы прогресса пропускаются, пока идёт
    /// предыдущий, а замена статуса готовым видео дожидается — иначе запоздавшая правка
    /// текста легла бы поверх уже вставшего видео.
    /// </summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string _shownLine;
    private DateTime _lastEdit = DateTime.UtcNow;

    private VideoEmbedStatusBoard(List<ChatStatus> chats, FormattedText caption, string shownLine, ILogger logger)
    {
        _chats = chats;
        _caption = caption;
        _shownLine = shownLine;
        _logger = logger;
    }

    /// <summary>
    /// Отправляет статусное сообщение в каждый из чатов. Чат, в котором отправить не удалось,
    /// остаётся в списке без id: видео туда уйдёт обычным сообщением в конце.
    /// </summary>
    public static async Task<VideoEmbedStatusBoard> PostAsync(
        IEnumerable<(IMessengerApiClient Client, string ChatId)> targets,
        FormattedText caption, string statusLine, ILogger logger, CancellationToken ct)
    {
        // Превью не разворачиваем: ту же ссылку уже развернул пересланный оригинал прямо над
        // этим сообщением, а само оно вот-вот станет видео.
        var payload = new RelayMessage
        {
            Caption = VideoEmbedTexts.WithStatus(caption, statusLine),
            DisableLinkPreview = true
        };
        var chats = new List<ChatStatus>();

        foreach (var (client, chatId) in targets)
        {
            var chat = new ChatStatus(client, chatId);
            try
            {
                chat.MessageId = await client.SendChatMessageAsync(chatId, payload, ct);
                if (chat.MessageId is { } mid)
                    logger.LogInformation("Видео-функция: статусное сообщение {Mid} создано в {Messenger}:{ChatId}.",
                        mid, client.Messenger, chatId);
                else
                    logger.LogWarning("Видео-функция: статусное сообщение в {Messenger}:{ChatId} не создано (нет id в ответе).",
                        client.Messenger, chatId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Видео-функция: не удалось отправить статус в {Messenger}:{ChatId}.",
                    client.Messenger, chatId);
            }
            chats.Add(chat);
        }

        return new VideoEmbedStatusBoard(chats, caption, statusLine, logger);
    }

    /// <summary>Показать новое состояние (с троттлингом и без повторов одного и того же текста).</summary>
    public Task ShowAsync(string statusLine, CancellationToken ct) => ShowAsync(statusLine, force: false, ct);

    /// <summary>
    /// То же, но <paramref name="force"/> = true обходит троттлинг: смена этапа (например,
    /// переход к отправке в мессенджер) должна быть видна сразу, а не через паузу.
    ///
    /// Обычный (нефорсированный) показ прогресса ничего не ждёт: его зовут из цикла, который
    /// в этот момент качает файл, и две HTTP-правки внутри него останавливали бы само
    /// скачивание на сотни миллисекунд. Поэтому правка уходит в фон, а если предыдущая ещё
    /// не закончилась — отчёт просто пропускается: следующий придёт через пару секунд.
    /// Форсированный показ, наоборот, дожидается — этап и причина важнее скорости, и порядок
    /// правок должен быть соблюдён.
    /// </summary>
    public async Task ShowAsync(string statusLine, bool force, CancellationToken ct)
    {
        if (statusLine == _shownLine || (!force && DateTime.UtcNow - _lastEdit < MinEditInterval))
            return;

        if (!force)
        {
            if (!await _gate.WaitAsync(0, ct))
                return;

            _shownLine = statusLine;
            _lastEdit = DateTime.UtcNow;
            _ = Task.Run(async () =>
            {
                try
                {
                    await EditAllAsync(statusLine, ct);
                }
                finally
                {
                    _gate.Release();
                }
            }, CancellationToken.None);
            return;
        }

        await _gate.WaitAsync(ct);
        try
        {
            _shownLine = statusLine;
            _lastEdit = DateTime.UtcNow;
            await EditAllAsync(statusLine, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task EditAllAsync(string statusLine, CancellationToken ct)
    {
        foreach (var chat in _chats)
            await EditAsync(chat, statusLine, ct);
    }

    /// <summary>
    /// Заменить статус готовым видео. Файл один и тот же для всех чатов: у сообщений, чьи
    /// платформы позволили замену, оно встаёт прямо в них; остальным приходится отправить видео
    /// отдельным сообщением (иначе в чате навсегда осталось бы «скачивается…»). Возвращает true,
    /// только если видео дошло во все чаты; там, где не дошло, на месте статуса остаётся
    /// причина, а не бесконечное «отправляется…».
    /// </summary>
    public async Task<bool> PublishAsync(MediaAttachment media, CancellationToken ct)
    {
        // Ждём, пока договорит последний фоновый показ прогресса: иначе он мог бы прилететь
        // уже после того, как сообщение стало видео, и вернуть на его место текст статуса.
        await _gate.WaitAsync(ct);
        try
        {
            // Обработка вложения в одном мессенджере не должна задерживать второй.
            var delivered = await Task.WhenAll(_chats.Select(chat => PublishToAsync(chat, media, ct)));
            return delivered.All(result => result);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Показать причину, по которой видео не будет, вместо строки состояния. Причина приходит
    /// уже готовой строкой: её собирает вызывающий, у которого есть контекст (например, лимиты,
    /// по которым сервис отбраковал ролик).
    /// </summary>
    public Task FailAsync(string failureLine, CancellationToken ct) =>
        ShowAsync(failureLine, force: true, ct);

    private async Task<bool> PublishToAsync(ChatStatus chat, MediaAttachment media, CancellationToken ct)
    {
        try
        {
            if (chat.MessageId is { } mid
                && await chat.Client.TryReplaceChatMessageMediaAsync(chat.ChatId, mid, media, _caption, ct))
            {
                _logger.LogInformation("Видео-функция: видео встало в статусное сообщение {Mid} ({Messenger}:{ChatId}).",
                    mid, chat.Client.Messenger, chat.ChatId);
                return true;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Видео-функция: не удалось заменить статус видео в {Messenger}:{ChatId}.",
                chat.Client.Messenger, chat.ChatId);
        }

        // Запасной путь. Статус удаляем только ПОСЛЕ удачной отправки: если отправить не выйдет,
        // сообщение должно остаться на месте, чтобы было куда написать причину.
        try
        {
            var payload = new RelayMessage { Caption = _caption, Attachments = [media] };
            if (await chat.Client.SendChatMessageAsync(chat.ChatId, payload, ct) is { } sentId)
            {
                _logger.LogInformation(
                    "Видео-функция: видео отправлено отдельным сообщением {Mid} ({Messenger}:{ChatId}) — заменить статус не вышло.",
                    sentId, chat.Client.Messenger, chat.ChatId);

                if (chat.MessageId is { } stale)
                {
                    await chat.Client.DeleteChatMessageAsync(chat.ChatId, stale, ct);
                    chat.MessageId = null;
                }
                return true;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Видео-функция: не удалось отправить видео в {Messenger}:{ChatId}.",
                chat.Client.Messenger, chat.ChatId);
        }

        _logger.LogError("Видео-функция: видео не доставлено в {Messenger}:{ChatId} — ни правкой, ни отправкой.",
            chat.Client.Messenger, chat.ChatId);
        await EditAsync(chat, VideoEmbedTexts.FailureLine(VideoEmbedErrors.SendFailed), ct);
        return false;
    }

    /// <summary>Переписать строку состояния в одном чате; чат без статусного сообщения пропускается.</summary>
    private async Task EditAsync(ChatStatus chat, string statusLine, CancellationToken ct)
    {
        if (chat.MessageId is not { } mid)
            return;

        try
        {
            // isMediaCaption: false — до самого конца это обычное текстовое сообщение.
            await chat.Client.EditChatMessageAsync(
                chat.ChatId, mid, VideoEmbedTexts.WithStatus(_caption, statusLine),
                isMediaCaption: false, disableLinkPreview: true, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Видео-функция: не удалось обновить статус в {Messenger}:{ChatId}.",
                chat.Client.Messenger, chat.ChatId);
        }
    }

    /// <summary>Один чат-адресат и его статусное сообщение (пока оно ещё статусное).</summary>
    private sealed class ChatStatus(IMessengerApiClient client, string chatId)
    {
        public IMessengerApiClient Client { get; } = client;

        public string ChatId { get; } = chatId;

        /// <summary>Id статусного сообщения; null — отправить его не удалось либо оно уже удалено.</summary>
        public string? MessageId { get; set; }
    }
}
