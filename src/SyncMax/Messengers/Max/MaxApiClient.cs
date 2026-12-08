using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SyncMax.Configuration;
using SyncMax.Models;
using SyncMax.Services;

namespace SyncMax.Messengers.Max;

/// <summary>
/// Тонкий HTTP-клиент над Bot API MAX. Токен передаётся как query-параметр
/// access_token. Базовый URL берётся из конфигурации (Max:ApiBaseUrl).
/// Реализует <see cref="IMessengerApiClient"/> — общий контракт отправки для LinkingService.
/// </summary>
public sealed class MaxApiClient : IMessengerApiClient
{
    /// <summary>Имя HttpClient для скачивания/загрузки медиа (тот же TLS-handler, но без Authorization).</summary>
    public const string MediaHttpClientName = "max-media";

    // MAX обрабатывает медиа после загрузки. Для видео даём серверу до минуты между
    // запросами суммарно и постепенно увеличиваем паузу, переиспользуя токен загрузки.
    private const int SendAttempts = 6;
    private static readonly TimeSpan SendRetryDelay = TimeSpan.FromSeconds(2);
    private static readonly int[] VideoRetryDelaySeconds = [2, 3, 5, 8, 12, 15, 15];

    private static int GetSendAttempts(bool isVideo) => isVideo ? VideoRetryDelaySeconds.Length + 1 : SendAttempts;

    private static Task WaitBeforeRetryAsync(bool isVideo, int attempt, CancellationToken ct) =>
        Task.Delay(isVideo ? TimeSpan.FromSeconds(VideoRetryDelaySeconds[attempt - 1]) : SendRetryDelay, ct);

    private static bool IsAttachmentNotReady(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("code", out var code)
                && code.ValueKind == JsonValueKind.String
                && code.GetString() == "attachment.not.ready";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private readonly HttpClient _http;
    private readonly IHttpClientFactory _httpFactory;
    private readonly MaxOptions _options;
    private readonly MediaOptions _media;
    private readonly MiniAppOptions _miniApp;
    private readonly MediaConverter _converter;
    private readonly ILogger<MaxApiClient> _logger;

    public MaxApiClient(
        HttpClient http,
        IHttpClientFactory httpFactory,
        IOptions<MaxOptions> options,
        IOptions<MediaOptions> media,
        IOptions<MiniAppOptions> miniApp,
        MediaConverter converter,
        ILogger<MaxApiClient> logger)
    {
        _http = http;
        _httpFactory = httpFactory;
        _options = options.Value;
        _media = media.Value;
        _miniApp = miniApp.Value;
        _converter = converter;
        _logger = logger;

        // Токен MAX Bot API передаётся заголовком Authorization (без "Bearer"),
        // передача через query-параметр access_token отключена платформой.
        if (IsConfigured)
            _http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", _options.Token);
    }

    public MessengerType Messenger => MessengerType.Max;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_options.Token);

    /// <summary>Long polling входящих обновлений.</summary>
    public async Task<MaxUpdatesResponse?> GetUpdatesAsync(long? marker, CancellationToken ct)
    {
        var url = $"{BaseUrl}/updates?timeout=30&limit=100";
        if (marker.HasValue)
            url += $"&marker={marker.Value}";

        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseContentRead, ct);
        response.EnsureSuccessStatusCode();
        var raw = await response.Content.ReadAsStringAsync(ct);

        var encoding = response.Content.Headers.ContentEncoding.Count > 0
            ? string.Join(",", response.Content.Headers.ContentEncoding)
            : "-";
        _logger.LogInformation("[MAX] RAW /updates ({Len} симв., Content-Length={CL}, Content-Encoding={CE}):\n{Raw}",
            raw.Length, response.Content.Headers.ContentLength, encoding, raw);
        // Дублируем сырой ответ в файл рядом с бинарником — консольные логи у пользователя
        // не сохраняются, а полный сырой JSON нужен для разбора реального формата (напр. аудио).
        await DumpRawAsync(raw, encoding, ct);

        return string.IsNullOrWhiteSpace(raw)
            ? null
            : JsonSerializer.Deserialize<MaxUpdatesResponse>(raw);
    }

    private static async Task DumpRawAsync(string raw, string encoding, CancellationToken ct)
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "max-updates-raw.log");
            await File.AppendAllTextAsync(path, $"{DateTimeOffset.Now:O} len={raw.Length} enc={encoding}\n{raw}\n\n", ct);
        }
        catch
        {
            // Диагностический дамп — не критично, если не удалось записать.
        }
    }

    /// <summary>Отправка текстового сообщения пользователю по его open_id.</summary>
    public async Task SendTextAsync(string userId, string text, CancellationToken ct)
    {
        var url = $"{BaseUrl}/messages?user_id={userId}";
        using var response = await _http.PostAsJsonAsync(url, new MaxSendMessageRequest { Text = text }, ct);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Сообщение с inline-кнопкой, открывающей мини-приложение (<c>open_app</c>).
    /// Формат этой кнопки не задокументирован публично (см. <see cref="MaxButton"/>),
    /// поэтому отказ сервера здесь ожидаем: в этом случае сообщение переотправляется
    /// без кнопки — текст до пользователя дойдёт в любом случае. Основной путь открытия
    /// приложения в MAX — кнопка, появляющаяся в чате сама после привязки URL в кабинете.
    /// </summary>
    public async Task SendMiniAppButtonAsync(string userId, string text, string buttonText, CancellationToken ct)
    {
        var url = $"{BaseUrl}/messages?user_id={userId}";
        var miniAppUrl = _miniApp.Url;

        if (!string.IsNullOrWhiteSpace(miniAppUrl))
        {
            var request = new MaxSendMessageRequest
            {
                Text = text,
                Attachments =
                [
                    new MaxAttachmentRequest
                    {
                        Type = "inline_keyboard",
                        Payload = new MaxAttachmentRequestPayload
                        {
                            Buttons =
                            [
                                [new MaxButton
                                {
                                    Type = "open_app",
                                    Text = buttonText,
                                    WebApp = new MaxWebAppInfo { Url = miniAppUrl }
                                }]
                            ]
                        }
                    }
                ]
            };

            using var response = await _http.PostAsJsonAsync(url, request, ct);
            if (response.IsSuccessStatusCode)
                return;

            var body = await response.Content.ReadAsStringAsync(ct);
            _logger.LogWarning(
                "[MAX] Кнопка мини-приложения не принята ({Status}), отправляю сообщение без неё. Ответ: {Body}",
                (int)response.StatusCode, body);
        }

        await SendTextAsync(userId, text, ct);
    }

    /// <summary>
    /// Отправка сообщения (текст и/или медиа) в чат/канал по chat_id. Текст уходит как
    /// markdown (format=markdown) либо plain. Каждое вложение загружается по upload-flow MAX
    /// и прикрепляется своим типом; подпись (с «шапкой») ставится только на первое вложение.
    /// Если родная отправка вложения не удалась — откат на отправку файлом (type=file).
    /// </summary>
    public async Task<string?> SendChatMessageAsync(string chatId, RelayMessage message, CancellationToken ct)
    {
        if (!message.HasMedia)
            return await SendMessageBodyAsync(
                chatId, message.Caption, attachments: null, message.ReplyToTargetMessageId, message.DisableLinkPreview, ct);

        string? firstId = null;
        var captionConsumed = false;
        foreach (var att in message.Attachments)
        {
            var caption = captionConsumed ? FormattedText.Plain(string.Empty) : message.Caption;
            var replyMid = captionConsumed ? null : message.ReplyToTargetMessageId;
            var mid = await SendOneAttachmentAsync(chatId, att, caption, replyMid, ct);
            firstId ??= mid;
            captionConsumed = true;
        }
        return firstId;
    }

    private async Task<string?> SendOneAttachmentAsync(string chatId, MediaAttachment att, FormattedText caption, string? replyMid, CancellationToken ct)
    {
        var maxType = MapType(att.Kind);
        var path = att.FilePath;
        var fileName = att.FileName;
        var mime = att.MimeType;
        string? converted = null;

        // Разрешена конвертация аудио: голос (ogg/opus) → mp3 для совместимости с MAX.
        if (att.Kind == MediaKind.Voice && _converter.IsAvailable)
        {
            converted = await _converter.TryConvertAudioToMp3Async(att.FilePath, ct);
            if (converted is not null)
            {
                path = converted;
                mime = "audio/mpeg";
                fileName = Path.ChangeExtension(fileName ?? Path.GetFileName(att.FilePath), ".mp3");
            }
        }

        try
        {
            try
            {
                var attach = await UploadAsync(maxType, path, fileName, mime, ct);
                return await SendMessageBodyAsync(chatId, caption, [attach], replyMid, disableLinkPreview: false, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "MAX: не удалось отправить {Kind} как {MaxType}, откат на файл.", att.Kind, maxType);
                var attach = await UploadAsync("file", att.FilePath, att.FileName ?? Path.GetFileName(att.FilePath), att.MimeType, ct);
                return await SendMessageBodyAsync(chatId, caption, [attach], replyMid, disableLinkPreview: false, ct);
            }
        }
        finally
        {
            TempFiles.TryDelete(converted);
        }
    }

    /// <summary>Полный upload-flow одного файла: получить upload url → загрузить → собрать AttachmentRequest.</summary>
    private async Task<MaxAttachmentRequest> UploadAsync(string maxType, string path, string? fileName, string? mime, CancellationToken ct)
    {
        var endpoint = await GetUploadUrlAsync(maxType, ct);
        if (endpoint?.Url is not { Length: > 0 } uploadUrl)
            throw new InvalidOperationException($"MAX: не получен upload url для type={maxType}.");

        var uploaded = await UploadBinaryAsync(uploadUrl, path, fileName, mime, ct);

        var payload = new MaxAttachmentRequestPayload();
        if (maxType == "image")
        {
            // Для изображений токены приходят в теле ответа загрузки (photos-map).
            if (uploaded?.Photos is { Count: > 0 } photos)
                payload.Photos = photos;
            else
                payload.Token = uploaded?.Token ?? endpoint.Token;
        }
        else
        {
            // Для video/audio токен обычно приходит уже в ответе /uploads, для file — после загрузки.
            payload.Token = endpoint.Token ?? uploaded?.Token;
        }

        if (payload.Token is null && payload.Photos is null)
            throw new InvalidOperationException($"MAX: не удалось получить token вложения type={maxType}.");

        return new MaxAttachmentRequest { Type = maxType, Payload = payload };
    }

    private async Task<MaxUploadEndpoint?> GetUploadUrlAsync(string type, CancellationToken ct)
    {
        var url = $"{BaseUrl}/uploads?type={type}";
        using var response = await _http.PostAsync(url, content: null, ct);
        response.EnsureSuccessStatusCode();
        var raw = await response.Content.ReadAsStringAsync(ct);

        // Ответ /uploads — единственный источник токена для video/audio, поэтому пишем его
        // в лог: без этого разбирать проблемы с вложениями приходится по стеку исключения.
        _logger.LogInformation("[MAX] /uploads?type={Type}: {Raw}", type, Shorten(raw));

        return string.IsNullOrWhiteSpace(raw) ? null : JsonSerializer.Deserialize<MaxUploadEndpoint>(raw);
    }

    private async Task<MaxUploadResult?> UploadBinaryAsync(string uploadUrl, string path, string? fileName, string? mime, CancellationToken ct)
    {
        // Отдельный клиент: тот же TLS-handler (Russian CA для CDN), но без заголовка Authorization.
        var media = _httpFactory.CreateClient(MediaHttpClientName);

        using var form = new MultipartFormDataContent();
        await using var fs = File.OpenRead(path);
        using var fileContent = new StreamContent(fs);
        if (MediaTypeHeaderValue.TryParse(mime ?? "application/octet-stream", out var contentType))
            fileContent.Headers.ContentType = contentType;
        // Имя поля формы — "data" (см. документацию загрузки MAX).
        form.Add(fileContent, "data", fileName ?? Path.GetFileName(path));

        using var response = await media.PostAsync(uploadUrl, form, ct);
        response.EnsureSuccessStatusCode();
        var raw = await response.Content.ReadAsStringAsync(ct);

        // Штатный ответ CDN MAX при загрузке видео и аудио.
        if (string.IsNullOrWhiteSpace(raw) || raw.Trim() == "<retval>1</retval>")
            return new MaxUploadResult();

        try
        {
            return JsonSerializer.Deserialize<MaxUploadResult>(raw);
        }
        catch (JsonException)
        {
            // Загрузка прошла (статус успешный), но тело ответа — не JSON: CDN MAX на
            // видео отдаёт HTML-страницу. Для video/audio это не беда — токен вложения
            // уже получен из /uploads, и тело ответа не нужно вовсе. Раньше исключение
            // отсюда откатывало отправку на обычный файл, и видео приходило документом.
            //
            // Пустой результат тут не «проглатывание ошибки»: если токена нет и в
            // /uploads, вызывающий UploadAsync всё равно выбросит исключение — просто
            // уже по существу, а не из-за формата ответа.
            _logger.LogWarning("[MAX] Ответ загрузки не JSON (статус {Status}), продолжаем по токену из /uploads: {Raw}",
                (int)response.StatusCode, Shorten(raw));
            return new MaxUploadResult();
        }
    }

    /// <summary>Обрезает тело ответа для лога: HTML-страница целиком в журнале не нужна.</summary>
    private static string Shorten(string raw)
    {
        const int limit = 300;
        var text = raw.ReplaceLineEndings(" ").Trim();
        return text.Length <= limit ? text : text[..limit] + "…";
    }

    /// <summary>
    /// Отправка тела сообщения (текст+вложения, опционально ответ). Ретраи на 400, пока медиа
    /// обрабатывается сервером. Возвращает mid отправленного сообщения (для карты ответов) или null.
    /// </summary>
    private async Task<string?> SendMessageBodyAsync(
        string chatId, FormattedText caption, List<MaxAttachmentRequest>? attachments, string? replyMid,
        bool disableLinkPreview, CancellationToken ct)
    {
        var (text, format) = MaxFormatting.ToRequestText(caption);
        var body = new MaxSendMessageRequest
        {
            Text = string.IsNullOrEmpty(text) ? null : text,
            Format = format,
            Attachments = attachments,
            Link = string.IsNullOrEmpty(replyMid) ? null : new MaxNewMessageLink { Type = "reply", Mid = replyMid }
        };

        var url = $"{BaseUrl}/messages?chat_id={chatId}{LinkPreviewQuery(disableLinkPreview)}";
        var isVideo = attachments?.Any(attachment => attachment.Type == "video") == true;
        var maxAttempts = GetSendAttempts(isVideo);
        for (var attempt = 1; ; attempt++)
        {
            using var response = await _http.PostAsJsonAsync(url, body, ct);
            if (response.IsSuccessStatusCode)
            {
                var ok = await response.Content.ReadAsStringAsync(ct);
                return string.IsNullOrWhiteSpace(ok)
                    ? null
                    : JsonSerializer.Deserialize<MaxSendMessageResponse>(ok)?.Message?.Body?.Mid;
            }

            var err = await response.Content.ReadAsStringAsync(ct);
            if (response.StatusCode == HttpStatusCode.BadRequest && attachments is { Count: > 0 }
                && attempt < maxAttempts && (!isVideo || IsAttachmentNotReady(err)))
            {
                await WaitBeforeRetryAsync(isVideo, attempt, ct);
                continue;
            }

            _logger.LogError("MAX: отправка сообщения не удалась ({Status}): {Body}", response.StatusCode, err);
            response.EnsureSuccessStatusCode();
            return null;
        }
    }

    /// <summary>
    /// Редактирует сообщение MAX (PUT /messages?message_id=). Чтобы правка подписи не стёрла
    /// медиа, дотягиваем текущие вложения сообщения (GET) и переотправляем их по token.
    /// Ошибки (в т.ч. истёкшее окно редактирования) логируются, не пробрасываются.
    /// </summary>
    public async Task EditChatMessageAsync(
        string chatId, string messageId, FormattedText caption, bool isMediaCaption, bool disableLinkPreview,
        CancellationToken ct)
    {
        var (text, format) = MaxFormatting.ToRequestText(caption);
        var body = new MaxSendMessageRequest
        {
            Text = string.IsNullOrEmpty(text) ? null : text,
            Format = format,
            // У текстового сообщения дотягивать нечего — лишний GET на каждую правку заметен,
            // когда сообщение переписывается часто (статус загрузки видео).
            Attachments = isMediaCaption ? await KeepExistingAttachmentsAsync(messageId, ct) : null
        };

        var url = $"{BaseUrl}/messages?message_id={messageId}{LinkPreviewQuery(disableLinkPreview)}";
        try
        {
            using var response = await _http.PutAsJsonAsync(url, body, ct);
            if (!response.IsSuccessStatusCode)
            {
                var err = await response.Content.ReadAsStringAsync(ct);
                _logger.LogWarning("MAX: не удалось отредактировать сообщение {Mid} ({Status}): {Body}", messageId, response.StatusCode, err);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "MAX: ошибка редактирования сообщения {Mid}.", messageId);
        }
    }

    /// <summary>
    /// Заменяет содержимое сообщения на медиа: загружает файл обычным upload-flow и правит
    /// сообщение (PUT /messages?message_id=), подставляя новое вложение вместо прежних.
    ///
    /// Успешный ответ на PUT сам по себе ничего не гарантирует: свежезагруженное видео сервер
    /// обрабатывает не мгновенно, и на правку с ещё не готовым вложением MAX отвечает 200,
    /// молча оставляя сообщение без него (в отличие от отправки, где тот же случай даёт 400 и
    /// ловится ретраем). Поэтому после каждой попытки сообщение перечитывается, и правка
    /// повторяется, пока вложение действительно не появится. false — заменить не удалось:
    /// вызывающий отправит содержимое отдельным сообщением.
    /// </summary>
    public async Task<bool> TryReplaceChatMessageMediaAsync(
        string chatId, string messageId, MediaAttachment media, FormattedText caption, CancellationToken ct)
    {
        var (text, format) = MaxFormatting.ToRequestText(caption);
        var url = $"{BaseUrl}/messages?message_id={messageId}";

        try
        {
            var attach = await UploadAsync(MapType(media.Kind), media.FilePath, media.FileName, media.MimeType, ct);
            var body = new MaxSendMessageRequest
            {
                Text = string.IsNullOrEmpty(text) ? null : text,
                Format = format,
                Attachments = [attach]
            };

            var isVideo = attach.Type == "video";
            var maxAttempts = GetSendAttempts(isVideo);
            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                using var response = await _http.PutAsJsonAsync(url, body, ct);
                if (!response.IsSuccessStatusCode)
                {
                    var err = await response.Content.ReadAsStringAsync(ct);
                    if (response.StatusCode == HttpStatusCode.BadRequest && attempt < maxAttempts
                        && (!isVideo || IsAttachmentNotReady(err)))
                    {
                        await WaitBeforeRetryAsync(isVideo, attempt, ct);
                        continue;
                    }

                    _logger.LogWarning("MAX: не удалось заменить содержимое сообщения {Mid} ({Status}): {Body}",
                        messageId, response.StatusCode, err);
                    return false;
                }

                if (await HasAttachmentAsync(messageId, attach.Type, ct))
                    return true;

                if (attempt < maxAttempts)
                    await WaitBeforeRetryAsync(isVideo, attempt, ct);
            }

            _logger.LogWarning(
                "MAX: правка сообщения {Mid} принята, но вложение {Kind} за {Attempts} попыток так и не появилось.",
                messageId, media.Kind, maxAttempts);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "MAX: ошибка замены содержимого сообщения {Mid} на {Kind}.", messageId, media.Kind);
            return false;
        }
    }

    /// <summary>
    /// Проверяет, что после правки у сообщения появилось вложение ожидаемого типа.
    /// </summary>
    private async Task<bool> HasAttachmentAsync(string messageId, string type, CancellationToken ct)
    {
        try
        {
            var raw = await _http.GetStringAsync($"{BaseUrl}/messages?message_ids={messageId}", ct);
            var message = string.IsNullOrWhiteSpace(raw)
                ? null
                : JsonSerializer.Deserialize<MaxMessagesResponse>(raw)?.Messages?.FirstOrDefault();

            return message?.Body?.Attachments?.Any(attachment => attachment.Type == type) == true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "MAX: не удалось проверить вложения сообщения {Mid} после правки.", messageId);
            return false;
        }
    }

    /// <summary>
    /// Query-параметр отключения превью ссылок. Как и остальные части MAX API (см. примечание
    /// в MaxModels.cs), заполнен по типовому шаблону Bot API; неизвестный параметр сервер
    /// игнорирует, поэтому в худшем случае превью просто останется.
    /// </summary>
    private static string LinkPreviewQuery(bool disabled) => disabled ? "&disable_link_preview=true" : string.Empty;

    public async Task DeleteChatMessageAsync(string chatId, string messageId, CancellationToken ct)
    {
        var url = $"{BaseUrl}/messages?message_id={messageId}";
        try
        {
            using var response = await _http.DeleteAsync(url, ct);
            if (!response.IsSuccessStatusCode)
                _logger.LogWarning("MAX: не удалось удалить сообщение {Mid} ({Status}).", messageId, response.StatusCode);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "MAX: ошибка удаления сообщения {Mid}.", messageId);
        }
    }

    /// <summary>
    /// Возвращает вложения существующего сообщения как запросы на переотправку (по token) —
    /// чтобы при правке текста медиа не потерялось. null/пусто, если вложений нет или GET не удался.
    /// </summary>
    private async Task<List<MaxAttachmentRequest>?> KeepExistingAttachmentsAsync(string messageId, CancellationToken ct)
    {
        try
        {
            var url = $"{BaseUrl}/messages?message_ids={messageId}";
            var raw = await _http.GetStringAsync(url, ct);
            var message = string.IsNullOrWhiteSpace(raw)
                ? null
                : JsonSerializer.Deserialize<MaxMessagesResponse>(raw)?.Messages?.FirstOrDefault();

            var kept = message?.Body?.Attachments?
                .Where(a => a.Type is "image" or "video" or "audio" or "file" && a.Payload?.Token is { Length: > 0 })
                .Select(a => new MaxAttachmentRequest { Type = a.Type!, Payload = new MaxAttachmentRequestPayload { Token = a.Payload!.Token } })
                .ToList();

            return kept is { Count: > 0 } ? kept : null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "MAX: не удалось получить вложения сообщения {Mid} для сохранения при правке.", messageId);
            return null;
        }
    }

    /// <summary>
    /// Скачивает вложение MAX по прямому url во временный файл. null при ошибке/превышении лимита.
    /// Сначала пробуем без авторизации (так отдаётся публичный CDN, напр. изображения); если не
    /// вышло — повторяем с заголовком Authorization API (url аудио/видео/файлов может требовать токен).
    /// </summary>
    public async Task<string?> DownloadUrlToTempAsync(string mediaUrl, string? extension, CancellationToken ct)
    {
        var path = TempFiles.NewPath(extension);
        var maxBytes = (long)_media.MaxFileMegabytes * 1024 * 1024;

        if (await TryDownloadAsync(_httpFactory.CreateClient(MediaHttpClientName), mediaUrl, path, maxBytes, ct))
            return path;

        _logger.LogInformation("MAX: повтор скачивания {Url} с авторизацией API.", mediaUrl);
        if (await TryDownloadAsync(_http, mediaUrl, path, maxBytes, ct))
            return path;

        TempFiles.TryDelete(path);
        return null;
    }

    private async Task<bool> TryDownloadAsync(HttpClient client, string url, string path, long maxBytes, CancellationToken ct)
    {
        try
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("MAX: скачивание {Url} вернуло {Status}.", url, (int)response.StatusCode);
                return false;
            }

            if (response.Content.Headers.ContentLength is { } len && len > maxBytes)
            {
                _logger.LogWarning("MAX: вложение {Url} больше лимита ({Len} байт) — пропущено.", url, len);
                return false;
            }

            await using var fs = File.Create(path);
            await response.Content.CopyToAsync(fs, ct);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "MAX: не удалось скачать {Url}.", url);
            return false;
        }
    }

    private static string MapType(MediaKind kind) => kind switch
    {
        MediaKind.Photo => "image",
        MediaKind.Video or MediaKind.Animation or MediaKind.VideoNote => "video",
        MediaKind.Voice or MediaKind.Audio => "audio",
        _ => "file"
    };

    /// <summary>
    /// Подписывает бота на webhook: MAX начнёт слать обновления POST-запросом на <paramref name="url"/>
    /// вместо необходимости их вычитывать через /updates. Формат эндпоинта — по аналогии с
    /// подпиской Bot API (см. примечание в MaxModels.cs); если у реального API отличается —
    /// правится только этот метод.
    /// </summary>
    public async Task SubscribeWebhookAsync(string url, CancellationToken ct)
    {
        var requestUrl = $"{BaseUrl}/subscriptions";
        using var response = await _http.PostAsJsonAsync(requestUrl, new MaxSubscribeRequest { Url = url }, ct);
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync(ct);
            _logger.LogError("MAX: не удалось подписаться на webhook {Url} ({Status}): {Body}", url, response.StatusCode, err);
            response.EnsureSuccessStatusCode();
        }
    }

    /// <summary>
    /// Есть ли среди подписок бота <paramref name="url"/> (<c>GET /subscriptions</c>). null — выяснить
    /// не удалось (сеть, не-200, нечитаемый ответ): вызывающий в этом случае подписывается заново,
    /// потому что повторная подписка на тот же адрес безвредна. Нужно, потому что MAX может снять
    /// подписку сам (например, после серии недоставленных запросов), а приложение раньше
    /// подписывалось только при старте и после этого молча переставало получать сообщения.
    /// </summary>
    public async Task<bool?> IsWebhookSubscribedAsync(string url, CancellationToken ct)
    {
        try
        {
            using var response = await _http.GetAsync($"{BaseUrl}/subscriptions", ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("MAX: GET /subscriptions вернул {Status}.", response.StatusCode);
                return null;
            }

            using var doc = await System.Text.Json.JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            if (!doc.RootElement.TryGetProperty("subscriptions", out var list) ||
                list.ValueKind != System.Text.Json.JsonValueKind.Array)
                return null;

            foreach (var item in list.EnumerateArray())
            {
                if (item.TryGetProperty("url", out var u) &&
                    string.Equals(u.GetString(), url, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "MAX: не удалось получить список подписок.");
            return null;
        }
    }

    /// <summary>Отписывает ранее зарегистрированный webhook (используется при переключении обратно на long polling).</summary>
    public async Task UnsubscribeWebhookAsync(string url, CancellationToken ct)
    {
        try
        {
            var requestUrl = $"{BaseUrl}/subscriptions?url={Uri.EscapeDataString(url)}";
            using var response = await _http.DeleteAsync(requestUrl, ct);
            if (!response.IsSuccessStatusCode)
                _logger.LogWarning("MAX: не удалось отписаться от webhook {Url} ({Status}).", url, response.StatusCode);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "MAX: ошибка отписки от webhook {Url}.", url);
        }
    }

    /// <summary>Информация о самом боте (свой user_id) — нужна, чтобы не пересылать эхо собственных сообщений.</summary>
    public async Task<MaxUser?> GetMeAsync(CancellationToken ct)
    {
        var url = $"{BaseUrl}/me";
        using var response = await _http.GetAsync(url, ct);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("[MAX] Не удалось получить информацию о боте: {Status}.", response.StatusCode);
            return null;
        }

        var raw = await response.Content.ReadAsStringAsync(ct);
        return string.IsNullOrWhiteSpace(raw) ? null : JsonSerializer.Deserialize<MaxUser>(raw);
    }

    /// <summary>
    /// Информация о групповом чате/канале по его id (для определения типа и названия
    /// при создании связки чатов). null, если чат недоступен боту или запрос не удался —
    /// это ожидаемая ситуация (бот мог никогда не состоять в этом чате), а не сбой опроса.
    /// </summary>
    public async Task<MaxChat?> GetChatOrNullAsync(long chatId, CancellationToken ct)
    {
        var url = $"{BaseUrl}/chats/{chatId}";
        using var response = await _http.GetAsync(url, ct);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("[MAX] Не удалось получить чат {ChatId}: {Status}.", chatId, response.StatusCode);
            return null;
        }

        var raw = await response.Content.ReadAsStringAsync(ct);
        return string.IsNullOrWhiteSpace(raw) ? null : JsonSerializer.Deserialize<MaxChat>(raw);
    }

    private string BaseUrl => _options.ApiBaseUrl.TrimEnd('/');
}
