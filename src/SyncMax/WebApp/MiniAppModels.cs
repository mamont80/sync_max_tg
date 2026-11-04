namespace SyncMax.WebApp;

/// <summary>
/// Ответы API мини-приложения. Отдельные DTO, а не модели из <c>Models/</c>: наружу
/// уходит только то, что нужно интерфейсу, без внутренних идентификаторов пользователей
/// и служебных полей.
/// </summary>
public sealed record ProfileResponse
{
    /// <summary>Мессенджер, из которого открыто приложение ("tg"/"max").</summary>
    public required string Messenger { get; init; }

    public string? Name { get; init; }

    /// <summary>Аккаунты двух мессенджеров связаны между собой.</summary>
    public required bool Linked { get; init; }

    /// <summary>Мессенджер связанного аккаунта ("tg"/"max"), либо null.</summary>
    public string? LinkedMessenger { get; init; }

    /// <summary>
    /// Текущий 6-значный код связки — только пока аккаунты не связаны. Показывается
    /// в интерфейсе, чтобы ввести его во втором мессенджере.
    /// </summary>
    public string? LinkCode { get; init; }
}

/// <summary>Связка чатов в том виде, в каком её показывает список.</summary>
public sealed record ChatLinkResponse
{
    public required long Id { get; init; }

    /// <summary>Общее название «чат1 &lt;=&gt; чат2» — заголовок карточки.</summary>
    public required string Title { get; init; }

    /// <summary>Название чата на стороне MAX; null у связок, созданных до миграции M005.</summary>
    public string? MaxTitle { get; init; }

    /// <summary>Название чата на стороне Telegram; null у связок, созданных до миграции M005.</summary>
    public string? TgTitle { get; init; }

    /// <summary>"chat" | "channel" — интерфейс рисует по нему подпись стороны.</summary>
    public required string MaxKind { get; init; }

    public required string TgKind { get; init; }

    public required bool Active { get; init; }

    /// <summary>"max_to_tg" | "tg_to_max" | "both".</summary>
    public required string Direction { get; init; }

    /// <summary>Включена ли функция «видео из ссылок» (см. VideoEmbedRelayService).</summary>
    public required bool VideoEmbed { get; init; }

    public required string CreatedAt { get; init; }
}

/// <summary>Тело PATCH: поля необязательны, меняется только присланное.</summary>
public sealed record UpdateChatLinkRequest
{
    public bool? Active { get; init; }

    /// <summary>"max_to_tg" | "tg_to_max" | "both".</summary>
    public string? Direction { get; init; }

    public bool? VideoEmbed { get; init; }
}

/// <summary>
/// Экран статистики за один период — одним ответом. Период выбирается на экране и приходит
/// параметром запроса; данных здесь единицы килобайт, поэтому смена периода — это просто
/// повторный запрос, а не подгрузка кусками.
/// </summary>
public sealed record StatsResponse
{
    /// <summary>Аккаунты ещё не связаны — считать нечего, интерфейс зовёт связать.</summary>
    public required bool Linked { get; init; }

    /// <summary>Период, за который посчитан ответ: "day" | "month" | "year" | "all".</summary>
    public required string Period { get; init; }

    /// <summary>Что перенесено между чатами, по адресатам.</summary>
    public required StatsRepostResponse Repost { get; init; }

    /// <summary>Что бот скачал к себе: вложения пересылки и ролики по ссылкам.</summary>
    public required StatsDownloadsResponse Downloads { get; init; }

    /// <summary>Итоги по связкам чатов за тот же период.</summary>
    public required IReadOnlyList<StatsLinkResponse> Links { get; init; }
}

/// <summary>
/// Пересылка за период. Стороны названы по адресату: <see cref="ToMaxMessages"/> — то, что
/// прилетело в MAX (то есть переносы из Telegram).
/// </summary>
public sealed record StatsRepostResponse
{
    public required long Messages { get; init; }

    public required long Bytes { get; init; }

    public required long ToMaxMessages { get; init; }

    public required long ToTgMessages { get; init; }

    public required long ToMaxBytes { get; init; }

    public required long ToTgBytes { get; init; }
}

/// <summary>
/// Скачанное за период. <see cref="Count"/>/<see cref="Bytes"/> — по всем источникам сразу;
/// остальное — та же величина в разбивке по видам. Текст в общий счёт штук не входит (он не
/// файл), но объём его показывается — он тоже прошёл через сеть.
/// </summary>
public sealed record StatsDownloadsResponse
{
    public required long Count { get; init; }

    public required long Bytes { get; init; }

    public required long VideoCount { get; init; }

    public required long VideoBytes { get; init; }

    public required long PhotoCount { get; init; }

    public required long PhotoBytes { get; init; }

    /// <summary>Ролики, скачанные функцией «видео из ссылок».</summary>
    public required long YoutubeCount { get; init; }

    public required long YoutubeBytes { get; init; }

    public required long AudioCount { get; init; }

    public required long AudioBytes { get; init; }

    public required long FileCount { get; init; }

    public required long FileBytes { get; init; }

    /// <summary>Сообщений с текстом и их суммарный объём в UTF-8.</summary>
    public required long TextCount { get; init; }

    public required long TextBytes { get; init; }
}

/// <summary>Итог по связке чатов. У удалённой связки названия нет — см. <see cref="Deleted"/>.</summary>
public sealed record StatsLinkResponse
{
    public required long Id { get; init; }

    public string? Title { get; init; }

    /// <summary>Связка удалена, но её вклад в суммы аккаунта сохранён.</summary>
    public required bool Deleted { get; init; }

    public required long Messages { get; init; }

    public required long Bytes { get; init; }
}

/// <summary>Единый вид ошибки — интерфейс показывает <c>error</c> как есть.</summary>
public sealed record ErrorResponse(string Error);
