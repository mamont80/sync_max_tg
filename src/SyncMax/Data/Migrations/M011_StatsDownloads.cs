using Microsoft.Data.Sqlite;

namespace SyncMax.Data.Migrations;

/// <summary>
/// Учёт скачанного: к строке суток (<see cref="M009_RelayStats"/>) добавляются ролики,
/// выкачанные функцией «видео из ссылок», и число текстовых сообщений.
///
/// Почему в той же таблице, а не в своей: скачивание всегда происходит по поводу
/// конкретной пересылки в конкретной связке и в те же сутки — ключ у него ровно тот же
/// (<c>account_id, chat_link_id, day, direction</c>). Отдельная таблица дала бы второй
/// источник правды с тем же ключом и заставила бы каждую выборку экрана делать JOIN
/// ради двух чисел.
///
/// <c>youtube_bytes</c> намеренно НЕ входит в объём пересылки (см. <c>BytesSum</c> в
/// <c>RelayStatsRepository</c>): это то, что бот скачал к себе, а не то, что он перенёс
/// между чатами. Иначе один ролик считался бы дважды — и как скачанный, и как
/// перенесённый (а перенесён он, вдобавок, в оба чата связки).
///
/// <c>text_count</c> — сообщений с непустым текстом; отдельный счётчик нужен, чтобы в
/// разбивке «сколько чего скачано» у текста была не только строка объёма, но и штуки,
/// как у остальных видов.
/// </summary>
public sealed class M011_StatsDownloads : IMigration
{
    public int Version => 11;

    public string Name => "Relay stats downloads";

    public void Up(SqliteConnection connection, SqliteTransaction transaction)
    {
        // Старые строки получают 0 по DEFAULT: до этой миграции ни ролики, ни текстовые
        // сообщения поштучно не считались, и восстановить их задним числом неоткуда.
        foreach (var column in (string[])["text_count", "youtube_count", "youtube_bytes"])
        {
            using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = $"ALTER TABLE relay_stats ADD COLUMN {column} INTEGER NOT NULL DEFAULT 0;";
            cmd.ExecuteNonQuery();
        }
    }
}
