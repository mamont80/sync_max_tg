using Dapper;
using Microsoft.Data.Sqlite;
using SyncMax.Models;

namespace SyncMax.Data.Repositories;

/// <summary>
/// Запись и чтение статистики пересылки (<c>relay_stats</c>). Пишет сюда только фоновая
/// выгрузка накопителя (<see cref="Services.Stats.RelayStatsFlushService"/>) — пачкой и
/// одной транзакцией.
/// </summary>
public sealed class RelayStatsRepository
{
    private readonly SqliteConnectionFactory _factory;

    public RelayStatsRepository(SqliteConnectionFactory factory) => _factory = factory;

    /// <summary>
    /// Прибавляет накопленное к тому, что уже лежит в БД, — одной транзакцией на всю пачку.
    ///
    /// Именно прибавляет: строка суток заводится первой выгрузкой, а каждая следующая
    /// увеличивает её счётчики (<c>ON CONFLICT ... DO UPDATE SET messages = messages +
    /// excluded.messages</c>). Перезапись здесь была бы ошибкой — накопитель отдаёт
    /// прирост с прошлой выгрузки, а не итог за сутки.
    /// </summary>
    public async Task UpsertBatchAsync(IReadOnlyList<RelayStatsRow> rows, CancellationToken ct)
    {
        if (rows.Count == 0)
            return;

        await using var conn = await _factory.CreateOpenAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);

        const string sql =
            """
            INSERT INTO relay_stats
                (account_id, chat_link_id, day, direction, messages, text_count, text_bytes,
                 photo_count, photo_bytes, video_count, video_bytes,
                 audio_count, audio_bytes, file_count, file_bytes,
                 youtube_count, youtube_bytes, updated_at)
            VALUES
                (@AccountId, @ChatLinkId, @Day, @Direction, @Messages, @TextCount, @TextBytes,
                 @PhotoCount, @PhotoBytes, @VideoCount, @VideoBytes,
                 @AudioCount, @AudioBytes, @FileCount, @FileBytes,
                 @YoutubeCount, @YoutubeBytes, @UpdatedAt)
            ON CONFLICT (account_id, chat_link_id, day, direction) DO UPDATE SET
                messages      = messages      + excluded.messages,
                text_count    = text_count    + excluded.text_count,
                text_bytes    = text_bytes    + excluded.text_bytes,
                photo_count   = photo_count   + excluded.photo_count,
                photo_bytes   = photo_bytes   + excluded.photo_bytes,
                video_count   = video_count   + excluded.video_count,
                video_bytes   = video_bytes   + excluded.video_bytes,
                audio_count   = audio_count   + excluded.audio_count,
                audio_bytes   = audio_bytes   + excluded.audio_bytes,
                file_count    = file_count    + excluded.file_count,
                file_bytes    = file_bytes    + excluded.file_bytes,
                youtube_count = youtube_count + excluded.youtube_count,
                youtube_bytes = youtube_bytes + excluded.youtube_bytes,
                updated_at    = excluded.updated_at;
            """;

        await conn.ExecuteAsync(new CommandDefinition(sql, rows, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
    }

    /// <summary>
    /// Сводка по аккаунту за период: что перенесено в каждую сторону и что скачано, по видам.
    /// Период — образец для <c>day LIKE</c> (см. <see cref="StatsPeriodExtensions.ToDayPattern"/>);
    /// «за всё время» — тот же запрос с образцом <c>%</c>, отдельной ветки он не требует.
    ///
    /// Сторона считается по адресату: <c>max_to_tg</c> — это то, что доставлено в Telegram.
    /// </summary>
    public async Task<RelayStatsSummary> GetSummaryAsync(long accountId, StatsPeriod period, CancellationToken ct)
    {
        await using var conn = await _factory.CreateOpenAsync(ct);
        const string sql =
            $"""
             SELECT
                 COALESCE(SUM(CASE WHEN direction = '{RepostDirectionExtensions.TgToMaxCode}'
                                   THEN messages ELSE 0 END), 0)   AS ToMaxMessages,
                 COALESCE(SUM(CASE WHEN direction = '{RepostDirectionExtensions.MaxToTgCode}'
                                   THEN messages ELSE 0 END), 0)   AS ToTgMessages,
                 COALESCE(SUM(CASE WHEN direction = '{RepostDirectionExtensions.TgToMaxCode}'
                                   THEN {BytesSum} ELSE 0 END), 0) AS ToMaxBytes,
                 COALESCE(SUM(CASE WHEN direction = '{RepostDirectionExtensions.MaxToTgCode}'
                                   THEN {BytesSum} ELSE 0 END), 0) AS ToTgBytes,
                 COALESCE(SUM(text_count), 0)    AS TextCount,
                 COALESCE(SUM(text_bytes), 0)    AS TextBytes,
                 COALESCE(SUM(photo_count), 0)   AS PhotoCount,
                 COALESCE(SUM(photo_bytes), 0)   AS PhotoBytes,
                 COALESCE(SUM(video_count), 0)   AS VideoCount,
                 COALESCE(SUM(video_bytes), 0)   AS VideoBytes,
                 COALESCE(SUM(audio_count), 0)   AS AudioCount,
                 COALESCE(SUM(audio_bytes), 0)   AS AudioBytes,
                 COALESCE(SUM(file_count), 0)    AS FileCount,
                 COALESCE(SUM(file_bytes), 0)    AS FileBytes,
                 COALESCE(SUM(youtube_count), 0) AS YoutubeCount,
                 COALESCE(SUM(youtube_bytes), 0) AS YoutubeBytes
             FROM relay_stats
             WHERE account_id = @accountId AND day LIKE @dayPattern;
             """;
        return await conn.QuerySingleAsync<RelayStatsSummary>(new CommandDefinition(sql,
            new { accountId, dayPattern = period.ToDayPattern(DateTimeOffset.UtcNow) }, cancellationToken: ct));
    }

    /// <summary>
    /// Итоги по связкам чатов за тот же период. Связка могла быть удалена — тогда названия
    /// нет, а её вклад в сумму аккаунта остаётся (см. миграцию M009), поэтому LEFT JOIN.
    /// Связки, по которым за период не было ничего, в выдачу не попадают: строк за эти сутки
    /// у них просто нет.
    /// </summary>
    public async Task<IReadOnlyList<RelayStatsLink>> GetByLinksAsync(
        long accountId, StatsPeriod period, CancellationToken ct)
    {
        await using var conn = await _factory.CreateOpenAsync(ct);
        const string sql =
            $"""
             SELECT
                 s.chat_link_id             AS ChatLinkId,
                 c.title                    AS Title,
                 SUM(s.messages)            AS Messages,
                 SUM({BytesSumPrefixed})    AS Bytes
             FROM relay_stats s
             LEFT JOIN chat_links c ON c.id = s.chat_link_id
             WHERE s.account_id = @accountId AND s.day LIKE @dayPattern
             GROUP BY s.chat_link_id, c.title
             ORDER BY Messages DESC;
             """;
        var rows = await conn.QueryAsync<RelayStatsLink>(new CommandDefinition(sql,
            new { accountId, dayPattern = period.ToDayPattern(DateTimeOffset.UtcNow) }, cancellationToken: ct));
        return rows.AsList();
    }

    /// <summary>
    /// Объём одной пересылки: текст плюс вложения. Ролики видео-функции (<c>youtube_bytes</c>)
    /// сюда НЕ входят — это скачанное, а не перенесённое между чатами (см. миграцию M011).
    /// </summary>
    private const string BytesSum = "text_bytes + photo_bytes + video_bytes + audio_bytes + file_bytes";

    private const string BytesSumPrefixed =
        "s.text_bytes + s.photo_bytes + s.video_bytes + s.audio_bytes + s.file_bytes";
}
