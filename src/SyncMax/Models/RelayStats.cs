using System.Text;

namespace SyncMax.Models;

/// <summary>
/// Вклад одного события в статистику: пересланного сообщения (<see cref="From"/>) либо
/// скачанного функцией «видео из ссылок» ролика (<see cref="YouTube"/>). Считается из уже
/// готового к отправке <see cref="RelayMessage"/> и размеров временных файлов вложений —
/// платформо-независимо, как и всё в пересылке.
///
/// Показатели двух разных вопросов лежат в одной структуре намеренно, потому что событие
/// одно: <see cref="Messages"/> и объём вложений отвечают на «сколько перенесено между
/// чатами», а счётчики видов (<see cref="PhotoCount"/>… <see cref="YoutubeCount"/>) — на
/// «сколько бот скачал». У пересылки это одни и те же файлы (скачали из источника, залили
/// в цель), у видео по ссылке — только скачивание: <see cref="YoutubeBytes"/> в объём
/// пересылки не входит, иначе ролик считался бы дважды.
///
/// Виды медиа сведены в четыре группы: подробнее (отдельно «кружок» и анимация)
/// в интерфейсе всё равно не показывается, а колонок в таблице стало бы вдвое больше.
/// </summary>
public readonly record struct RelayStatsDelta
{
    public long Messages { get; init; }

    /// <summary>Сообщений с непустым текстом/подписью — штучный счётчик к <see cref="TextBytes"/>.</summary>
    public long TextCount { get; init; }

    /// <summary>Длина отправленного текста/подписи в UTF-8, включая служебную «шапку».</summary>
    public long TextBytes { get; init; }

    public long PhotoCount { get; init; }

    public long PhotoBytes { get; init; }

    /// <summary>Видео, анимации и «кружки» video_note.</summary>
    public long VideoCount { get; init; }

    public long VideoBytes { get; init; }

    /// <summary>Музыка и голосовые сообщения.</summary>
    public long AudioCount { get; init; }

    public long AudioBytes { get; init; }

    public long FileCount { get; init; }

    public long FileBytes { get; init; }

    /// <summary>Роликов, скачанных по ссылке функцией «видео из ссылок».</summary>
    public long YoutubeCount { get; init; }

    /// <summary>Объём скачанных роликов. В объём пересылки не входит — см. описание типа.</summary>
    public long YoutubeBytes { get; init; }

    /// <summary>
    /// Вклад одной отправки. <paramref name="sizes"/> — размеры файлов вложений в том же
    /// порядке, что и <paramref name="attachments"/>; недостающие считаются нулевыми
    /// (файл мог оказаться недоступен — статистика не повод терять сообщение).
    /// </summary>
    public static RelayStatsDelta From(
        FormattedText caption, IReadOnlyList<MediaAttachment> attachments, IReadOnlyList<long> sizes)
    {
        long photoCount = 0, photoBytes = 0;
        long videoCount = 0, videoBytes = 0;
        long audioCount = 0, audioBytes = 0;
        long fileCount = 0, fileBytes = 0;

        for (var i = 0; i < attachments.Count; i++)
        {
            var size = i < sizes.Count ? sizes[i] : 0;

            switch (attachments[i].Kind)
            {
                case MediaKind.Photo:
                    photoCount++;
                    photoBytes += size;
                    break;
                case MediaKind.Video or MediaKind.Animation or MediaKind.VideoNote:
                    videoCount++;
                    videoBytes += size;
                    break;
                case MediaKind.Audio or MediaKind.Voice:
                    audioCount++;
                    audioBytes += size;
                    break;
                default:
                    fileCount++;
                    fileBytes += size;
                    break;
            }
        }

        return new RelayStatsDelta
        {
            Messages = 1,
            TextCount = string.IsNullOrEmpty(caption.Text) ? 0 : 1,
            TextBytes = Encoding.UTF8.GetByteCount(caption.Text),
            PhotoCount = photoCount,
            PhotoBytes = photoBytes,
            VideoCount = videoCount,
            VideoBytes = videoBytes,
            AudioCount = audioCount,
            AudioBytes = audioBytes,
            FileCount = fileCount,
            FileBytes = fileBytes
        };
    }

    /// <summary>
    /// Вклад одного скачанного по ссылке ролика. Ни сообщением, ни объёмом пересылки он не
    /// считается: сообщение с самой ссылкой уже учтено обычной пересылкой, а в чаты ролик
    /// уходит правкой уже существующего статусного сообщения (см. <c>VideoEmbedStatusBoard</c>).
    /// </summary>
    public static RelayStatsDelta YouTube(long bytes) =>
        new() { YoutubeCount = 1, YoutubeBytes = bytes };
}

/// <summary>
/// Строка статистики за сутки по одной связке чатов в одном направлении — то, что
/// накопитель отдаёт на запись, а репозиторий прибавляет к уже лежащему в БД.
/// </summary>
public sealed class RelayStatsRow
{
    public long AccountId { get; init; }

    /// <summary>
    /// Связка чатов. Хранится как историческое значение: связку могли удалить, но её
    /// вклад в суммы аккаунта остаётся (см. миграцию M009).
    /// </summary>
    public long ChatLinkId { get; init; }

    /// <summary>Сутки в UTC, "YYYY-MM-DD".</summary>
    public string Day { get; init; } = string.Empty;

    /// <summary>Куда переслано: "max_to_tg" или "tg_to_max".</summary>
    public string Direction { get; init; } = string.Empty;

    public long Messages { get; set; }

    public long TextCount { get; set; }

    public long TextBytes { get; set; }

    public long PhotoCount { get; set; }

    public long PhotoBytes { get; set; }

    public long VideoCount { get; set; }

    public long VideoBytes { get; set; }

    public long AudioCount { get; set; }

    public long AudioBytes { get; set; }

    public long FileCount { get; set; }

    public long FileBytes { get; set; }

    public long YoutubeCount { get; set; }

    public long YoutubeBytes { get; set; }

    public string UpdatedAt { get; set; } = string.Empty;

    /// <summary>Нечего записывать: за период по этому ключу не было ни одной пересылки.</summary>
    public bool IsEmpty =>
        Messages == 0 && TextCount == 0 && TextBytes == 0
        && PhotoCount == 0 && PhotoBytes == 0
        && VideoCount == 0 && VideoBytes == 0
        && AudioCount == 0 && AudioBytes == 0
        && FileCount == 0 && FileBytes == 0
        && YoutubeCount == 0 && YoutubeBytes == 0;
}

/// <summary>
/// Период, за который экран статистики показывает сводку. Хранятся только дневные строки
/// (см. миграцию M009), поэтому период — это фильтр по <c>day</c>, а не отдельная таблица:
/// три согласованных источника правды не нужны, строк здесь единицы на связку в день.
/// </summary>
public enum StatsPeriod
{
    /// <summary>Текущие сутки UTC.</summary>
    Day,

    /// <summary>Текущий календарный месяц.</summary>
    Month,

    /// <summary>Текущий календарный год.</summary>
    Year,

    /// <summary>За всё время.</summary>
    All
}

public static class StatsPeriodExtensions
{
    public const string DayCode = "day";
    public const string MonthCode = "month";
    public const string YearCode = "year";
    public const string AllCode = "all";

    public static string ToCode(this StatsPeriod period) => period switch
    {
        StatsPeriod.Day => DayCode,
        StatsPeriod.Month => MonthCode,
        StatsPeriod.Year => YearCode,
        StatsPeriod.All => AllCode,
        _ => throw new ArgumentOutOfRangeException(nameof(period), period, null)
    };

    /// <summary>Разбор значения из запроса. null — значение незнакомое, эндпоинт отвечает 400.</summary>
    public static StatsPeriod? FromCode(string? code) => code switch
    {
        DayCode => StatsPeriod.Day,
        MonthCode => StatsPeriod.Month,
        YearCode => StatsPeriod.Year,
        AllCode => StatsPeriod.All,
        _ => null
    };

    /// <summary>
    /// Образец для <c>day LIKE</c>: сутки целиком, месяц или год по префиксу, «всё время» —
    /// один <c>%</c>. Сравнение по префиксу строки, а не по датам, потому что <c>day</c>
    /// хранится как "YYYY-MM-DD" — лексикографический порядок у него совпадает с календарным.
    /// </summary>
    public static string ToDayPattern(this StatsPeriod period, DateTimeOffset now) => period switch
    {
        StatsPeriod.Day => now.ToString("yyyy-MM-dd"),
        StatsPeriod.Month => now.ToString("yyyy-MM") + "-%",
        StatsPeriod.Year => now.ToString("yyyy") + "-%",
        _ => "%"
    };
}

/// <summary>
/// Сводка по аккаунту за период. Отвечает на два разных вопроса сразу, и делить её на две
/// незачем — обе половины читаются одним проходом по тем же строкам:
///
/// «Что перенесено между чатами» — <see cref="ToMaxMessages"/>/<see cref="ToTgMessages"/> и
/// объём в каждую сторону. Сторона названа по адресату («в MAX»), а не по коду направления:
/// на экране это ответ на вопрос «сколько прилетело в мой MAX».
///
/// «Что бот скачал к себе» — счётчики по видам, включая ролики видео-функции
/// (<see cref="YoutubeCount"/>). Объём скачанного не равен объёму пересылки: ролик по ссылке
/// скачан, но как сообщение не переносился, а вложения пересылки, наоборот, входят в оба.
/// </summary>
public sealed class RelayStatsSummary
{
    /// <summary>Сообщений, доставленных в MAX (направление tg_to_max).</summary>
    public long ToMaxMessages { get; init; }

    /// <summary>Сообщений, доставленных в Telegram (направление max_to_tg).</summary>
    public long ToTgMessages { get; init; }

    /// <summary>Объём, доставленный в MAX: текст плюс вложения.</summary>
    public long ToMaxBytes { get; init; }

    /// <summary>Объём, доставленный в Telegram: текст плюс вложения.</summary>
    public long ToTgBytes { get; init; }

    public long TextCount { get; init; }

    public long TextBytes { get; init; }

    public long PhotoCount { get; init; }

    public long PhotoBytes { get; init; }

    public long VideoCount { get; init; }

    public long VideoBytes { get; init; }

    public long AudioCount { get; init; }

    public long AudioBytes { get; init; }

    public long FileCount { get; init; }

    public long FileBytes { get; init; }

    public long YoutubeCount { get; init; }

    public long YoutubeBytes { get; init; }

    /// <summary>Всего перенесённых сообщений — обе стороны вместе.</summary>
    public long Messages => ToMaxMessages + ToTgMessages;

    /// <summary>Скачано штук: вложения всех видов плюс ролики по ссылкам, без текста.</summary>
    public long DownloadedCount => PhotoCount + VideoCount + AudioCount + FileCount + YoutubeCount;

    /// <summary>Скачано байт из всех источников — то же, что <see cref="DownloadedCount"/>, но объёмом.</summary>
    public long DownloadedBytes => PhotoBytes + VideoBytes + AudioBytes + FileBytes + YoutubeBytes;
}

/// <summary>Итог по одной связке чатов за всё время.</summary>
public sealed class RelayStatsLink
{
    public long ChatLinkId { get; init; }

    /// <summary>Название связки; null — связка уже удалена, а её вклад в сумму остался.</summary>
    public string? Title { get; init; }

    public long Messages { get; init; }

    public long Bytes { get; init; }
}
