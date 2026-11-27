using System.Globalization;
using System.Text.Json;
using MessengerBridge.Services;
using Microsoft.Data.Sqlite;

namespace MessengerBridge.Persistence;

/// <summary>
/// Хранит курсоры чтения и очередь доставки в SQLite, последовательно выполняя операции с соединением.
/// </summary>
/// <remarks>Постановка сообщений и обновление курсора выполняются одной транзакцией. Дедупликация защищает очередь, но не исключает повтор после неопределённого результата сетевой отправки.</remarks>
public sealed class BridgeStore : IDisposable
{
    /// <summary>
    /// Максимальное число одновременных операций с SQLite-соединением.
    /// </summary>
    private const int _sqliteLockCount = 1;

    /// <summary>
    /// Время ожидания освобождения блокировки SQLite в секундах.
    /// </summary>
    private const int _sqliteDefaultTimeoutSeconds = 10;

    /// <summary>
    /// Единственное соединение с локальной SQLite-базой.
    /// </summary>
    private readonly SqliteConnection _connection;

    /// <summary>
    /// Синхронизирует доступ параллельных обработчиков к соединению.
    /// </summary>
    private readonly SemaphoreSlim _gate = new(_sqliteLockCount);

    /// <summary>
    /// Значок в начале заголовка сообщений, которые ставятся в очередь.
    /// </summary>
    private readonly string _headerIcon;

    /// <summary>
    /// Открывает SQLite-базу, создаёт каталог и таблицы, включает WAL и полную синхронизацию записи.
    /// </summary>
    /// <param name="path">Путь к файлу базы данных.</param>
    /// <param name="headerIcon">Значок в начале заголовка; пустая строка убирает значок.</param>
    public BridgeStore(string path, string headerIcon = MessageFormatter.DefaultIcon)
    {
        _headerIcon = headerIcon;
        string fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        SqliteConnectionStringBuilder builder = new()
        {
            DataSource = fullPath,
            Pooling = false,
            DefaultTimeout = _sqliteDefaultTimeoutSeconds
        };
        _connection = new SqliteConnection(builder.ToString());
        _connection.Open();
        using SqliteCommand cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='message_links'";
        bool hadMessageLinks = cmd.ExecuteScalar() is not null;
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=FULL;
            CREATE TABLE IF NOT EXISTS cursors (
                source TEXT PRIMARY KEY, value INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS outbox (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                source TEXT NOT NULL,
                source_chat_id INTEGER NOT NULL,
                source_message_id TEXT NOT NULL,
                part INTEGER NOT NULL,
                destination_chat_id INTEGER NOT NULL,
                text TEXT NOT NULL,
                status TEXT NOT NULL DEFAULT 'pending',
                attempts INTEGER NOT NULL DEFAULT 0,
                next_attempt_at INTEGER NOT NULL DEFAULT 0,
                target_message_id TEXT,
                last_error TEXT,
                created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                sent_at TEXT,
                UNIQUE(source, source_chat_id, source_message_id, part)
            );
            CREATE INDEX IF NOT EXISTS ix_outbox_pending ON outbox(source, status, id);
            CREATE TABLE IF NOT EXISTS message_links (
                source TEXT NOT NULL,
                source_chat_id INTEGER NOT NULL,
                source_message_id TEXT NOT NULL,
                part INTEGER NOT NULL,
                destination_chat_id INTEGER NOT NULL,
                target_message_id TEXT NOT NULL,
                created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                PRIMARY KEY (source, source_chat_id, source_message_id, part)
            );
            CREATE INDEX IF NOT EXISTS ix_message_links_target
                ON message_links(source, destination_chat_id, target_message_id);
            """;
        cmd.ExecuteNonQuery();
        // Existing databases retain cursors, delivery history and pending text messages.
        cmd.CommandText = "PRAGMA table_info(outbox)";
        var hasAttachment = false;
        using (SqliteDataReader reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                hasAttachment |= reader.GetString(1) == "attachment";
            }
        }

        if (!hasAttachment)
        {
            cmd.CommandText = "ALTER TABLE outbox ADD COLUMN attachment TEXT";
            cmd.ExecuteNonQuery();
        }

        if (!hadMessageLinks)
        {
            cmd.CommandText = """
                INSERT OR IGNORE INTO message_links
                    (source,source_chat_id,source_message_id,part,destination_chat_id,target_message_id,created_at)
                SELECT source,source_chat_id,source_message_id,part,destination_chat_id,target_message_id,
                    COALESCE(sent_at,created_at)
                FROM outbox
                WHERE status='sent' AND target_message_id IS NOT NULL
                """;
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Читает сохранённый курсор заданной платформы.
    /// </summary>
    /// <param name="source">Платформа, для которой запрашивается курсор.</param>
    /// <param name="ct">Токен отмены операции.</param>
    /// <returns>Сохранённый курсор либо null, если чтение ещё не фиксировалось.</returns>
    public Task<long?> GetCursor(Platform source, CancellationToken ct = default) => Locked(() =>
    {
        using SqliteCommand cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT value FROM cursors WHERE source=$source";
        cmd.Parameters.AddWithValue("$source", source.ToString());

        return (cmd.ExecuteScalar() is long value) ? (long?)value : null;
    }, ct);

    // Enqueue and cursor advancement commit together, before acknowledging updates remotely.
    /// <summary>
    /// Атомарно ставит части сообщений в очередь и сохраняет курсор следующего чтения.
    /// </summary>
    /// <param name="source">Платформа, из которой получено сообщение.</param>
    /// <param name="destinationChatId">Идентификатор целевого группового чата.</param>
    /// <param name="batch">Порция сообщений и следующий курсор.</param>
    /// <param name="ct">Токен отмены операции.</param>
    /// <returns>Число новых частей, добавленных в очередь без учёта дубликатов.</returns>
    /// <remarks>Повторы определяются по платформе, исходному чату, идентификатору сообщения и номеру части. При ошибке транзакция откатывает и очередь, и курсор.</remarks>
    public Task<int> SaveBatch(Platform source, long destinationChatId, PollBatch batch,
        CancellationToken ct = default) => Locked(() =>
    {
        using SqliteTransaction transaction = _connection.BeginTransaction();
        int inserted = 0;
        foreach (IncomingMessage message in batch.Messages)
        {
            IReadOnlyList<string> parts = MessageFormatter.Format(source, message, _headerIcon);
            IReadOnlyList<MessageAttachment> attachments = message.Attachments ?? [];
            int total = parts.Count + Math.Max(0, attachments.Count - 1);
            for (int part = 0; part < total; part++)
            {
                MessageAttachment? attachment = null;
                if (part == 0)
                {
                    attachment = (attachments.Count > 0) ? attachments[0] : null;
                }
                else if (part >= parts.Count)
                {
                    attachment = attachments[part - parts.Count + 1];
                }

                string text = (part < parts.Count)
                    ? parts[part]
                    : MessageFormatter.Format(source, message with { Text = "", Attachments = [attachment!] }, _headerIcon)[0];
                using SqliteCommand cmd = _connection.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = """
                    INSERT OR IGNORE INTO outbox
                        (source,source_chat_id,source_message_id,part,destination_chat_id,text,attachment)
                    SELECT $source,$chat,$message,$part,$destination,$text,$attachment
                    WHERE NOT EXISTS (
                        SELECT 1 FROM message_links
                        WHERE source=$source AND source_chat_id=$chat AND source_message_id=$message AND part=$part
                    )
                    """;
                cmd.Parameters.AddWithValue("$source", source.ToString());
                cmd.Parameters.AddWithValue("$chat", message.SourceChatId);
                cmd.Parameters.AddWithValue("$message", message.SourceId);
                cmd.Parameters.AddWithValue("$part", part);
                cmd.Parameters.AddWithValue("$destination", destinationChatId);
                cmd.Parameters.AddWithValue("$text", text);
                cmd.Parameters.AddWithValue("$attachment", (attachment is null) ? DBNull.Value : JsonSerializer.Serialize(attachment));
                inserted += cmd.ExecuteNonQuery();
            }
        }

        if (batch.NextCursor is { } cursor)
        {
            using SqliteCommand cmd = _connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = """
                INSERT INTO cursors(source,value) VALUES($source,$value)
                ON CONFLICT(source) DO UPDATE SET value=excluded.value
                """;
            cmd.Parameters.AddWithValue("$source", source.ToString());
            cmd.Parameters.AddWithValue("$value", cursor);
            cmd.ExecuteNonQuery();
        }

        transaction.Commit();

        return inserted;
    }, ct);

    /// <summary>
    /// Возвращает самую раннюю ожидающую часть в одном направлении, не извлекая её из очереди.
    /// </summary>
    /// <param name="source">Платформа, из которой получено сообщение.</param>
    /// <param name="ct">Токен отмены операции.</param>
    /// <returns>Первая ожидающая часть либо null, если очередь пуста.</returns>
    /// <remarks>Отложенная первая часть блокирует следующие; время NextAttemptAt проверяет отправитель.</remarks>
    public Task<OutboxItem?> GetNext(Platform source, CancellationToken ct = default) => Locked(() =>
    {
        using SqliteCommand cmd = _connection.CreateCommand();
        cmd.CommandText = """
            SELECT id,destination_chat_id,text,attempts,next_attempt_at,attachment
            FROM outbox WHERE source=$source AND status='pending' ORDER BY id LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$source", source.ToString());
        using SqliteDataReader reader = cmd.ExecuteReader();

        return (reader.Read()) ? new OutboxItem(reader.GetInt64(0), source, reader.GetInt64(1),
            reader.GetString(2), reader.GetInt32(3), reader.GetInt64(4),
            (reader.IsDBNull(5)) ? null : JsonSerializer.Deserialize<MessageAttachment>(reader.GetString(5))) : null;
    }, ct);

    /// <summary>
    /// Сохраняет токен загрузки до попытки отправить сообщение с вложением.
    /// </summary>
    /// <param name="id">Идентификатор записи очереди.</param>
    /// <param name="attachment">Подготовленное вложение.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Число обновлённых записей.</returns>
    public Task<int> SetAttachment(long id, MessageAttachment attachment, CancellationToken ct = default) => Locked(() =>
    {
        using SqliteCommand cmd = _connection.CreateCommand();
        cmd.CommandText = "UPDATE outbox SET attachment=$attachment WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$attachment", JsonSerializer.Serialize(attachment));

        return cmd.ExecuteNonQuery();
    }, ct);

    /// <summary>
    /// Отмечает часть доставленной, очищает её содержимое в очереди и сохраняет связь идентификаторов.
    /// </summary>
    /// <param name="id">Идентификатор записи очереди.</param>
    /// <param name="targetId">Идентификатор отправленного сообщения в целевом мессенджере.</param>
    /// <param name="ct">Токен отмены операции.</param>
    /// <returns>Число обновлённых записей.</returns>
    public Task<int> MarkSent(long id, string targetId, CancellationToken ct = default) => Locked(() =>
    {
        using SqliteTransaction transaction = _connection.BeginTransaction();
        int updated;
        using (SqliteCommand cmd = _connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = """
                UPDATE outbox SET status='sent',target_message_id=$target,
                    sent_at=CURRENT_TIMESTAMP,last_error=NULL,text='',attachment=NULL
                WHERE id=$id
                """;
            cmd.Parameters.AddWithValue("$target", targetId);
            cmd.Parameters.AddWithValue("$id", id);
            updated = cmd.ExecuteNonQuery();
        }

        if (updated > 0)
        {
            using SqliteCommand linkCmd = _connection.CreateCommand();
            linkCmd.Transaction = transaction;
            linkCmd.CommandText = """
                INSERT INTO message_links
                    (source,source_chat_id,source_message_id,part,destination_chat_id,target_message_id)
                SELECT source,source_chat_id,source_message_id,part,destination_chat_id,$target
                FROM outbox WHERE id=$id
                ON CONFLICT(source,source_chat_id,source_message_id,part) DO UPDATE SET
                    destination_chat_id=excluded.destination_chat_id,
                    target_message_id=excluded.target_message_id,
                    created_at=CURRENT_TIMESTAMP
                """;
            linkCmd.Parameters.AddWithValue("$target", targetId);
            linkCmd.Parameters.AddWithValue("$id", id);
            linkCmd.ExecuteNonQuery();
        }

        transaction.Commit();

        return updated;
    }, ct);

    /// <summary>
    /// Удаляет доставленные записи очереди старше заданного срока хранения, очищает их остаточные данные и уплотняет БД.
    /// </summary>
    /// <param name="retentionDays">Срок хранения доставленных записей в днях; 0 удаляет все записи со статусом sent.</param>
    /// <param name="utcNow">Опорное время UTC для расчёта срока; null использует текущее время.</param>
    /// <param name="ct">Токен отмены операции.</param>
    /// <returns>Число удалённых из outbox доставленных записей.</returns>
    public Task<int> Cleanup(int retentionDays, DateTimeOffset? utcNow = null, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(retentionDays);

        return Locked(() =>
        {
            int deleted;
            int scrubbed;
            using (SqliteTransaction transaction = _connection.BeginTransaction())
            {
                using (SqliteCommand deleteCmd = _connection.CreateCommand())
                {
                    deleteCmd.Transaction = transaction;
                    if (retentionDays == 0)
                    {
                        deleteCmd.CommandText = "DELETE FROM outbox WHERE status='sent'";
                    }
                    else
                    {
                        string cutoff = (utcNow ?? DateTimeOffset.UtcNow)
                            .AddDays(-retentionDays)
                            .UtcDateTime
                            .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                        deleteCmd.CommandText = "DELETE FROM outbox WHERE status='sent' AND COALESCE(sent_at,created_at)<=$cutoff";
                        deleteCmd.Parameters.AddWithValue("$cutoff", cutoff);
                    }

                    deleted = deleteCmd.ExecuteNonQuery();
                }

                using (SqliteCommand scrubCmd = _connection.CreateCommand())
                {
                    scrubCmd.Transaction = transaction;
                    scrubCmd.CommandText = "UPDATE outbox SET text='',attachment=NULL WHERE status='sent' AND (text!='' OR attachment IS NOT NULL)";
                    scrubbed = scrubCmd.ExecuteNonQuery();
                }

                transaction.Commit();
            }

            if (deleted > 0 || scrubbed > 0)
            {
                using SqliteCommand compactCmd = _connection.CreateCommand();
                compactCmd.CommandText = "VACUUM; PRAGMA wal_checkpoint(TRUNCATE);";
                compactCmd.ExecuteNonQuery();
            }

            return deleted;
        }, ct);
    }

    /// <summary>
    /// Находит идентификатор первого или основного отправленного сообщения в целевом чате по исходному сообщению.
    /// </summary>
    /// <param name="source">Платформа исходного сообщения.</param>
    /// <param name="sourceChatId">Идентификатор исходного чата.</param>
    /// <param name="sourceMessageId">Идентификатор сообщения на исходной платформе.</param>
    /// <param name="ct">Токен отмены операции.</param>
    /// <returns>Идентификатор отправленного сообщения либо null, если связь не найдена.</returns>
    public Task<string?> GetTargetMessageId(Platform source, long sourceChatId, string sourceMessageId,
        CancellationToken ct = default) => Locked(() =>
    {
        using SqliteCommand cmd = _connection.CreateCommand();
        cmd.CommandText = """
            SELECT target_message_id FROM message_links
            WHERE source=$source AND source_chat_id=$chat AND source_message_id=$message
            ORDER BY part LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$source", source.ToString());
        cmd.Parameters.AddWithValue("$chat", sourceChatId);
        cmd.Parameters.AddWithValue("$message", sourceMessageId);

        return cmd.ExecuteScalar() as string;
    }, ct);

    /// <summary>
    /// Находит все идентификаторы отправленных частей сообщения в целевом чате.
    /// </summary>
    /// <param name="source">Платформа исходного сообщения.</param>
    /// <param name="sourceChatId">Идентификатор исходного чата.</param>
    /// <param name="sourceMessageId">Идентификатор сообщения на исходной платформе.</param>
    /// <param name="ct">Токен отмены операции.</param>
    /// <returns>Упорядоченный по номеру части список идентификаторов отправленных сообщений.</returns>
    public Task<IReadOnlyList<string>> GetTargetMessageIds(Platform source, long sourceChatId, string sourceMessageId,
        CancellationToken ct = default) => Locked(() =>
    {
        List<string> ids = [];
        using SqliteCommand cmd = _connection.CreateCommand();
        cmd.CommandText = """
            SELECT target_message_id FROM message_links
            WHERE source=$source AND source_chat_id=$chat AND source_message_id=$message
            ORDER BY part
            """;
        cmd.Parameters.AddWithValue("$source", source.ToString());
        cmd.Parameters.AddWithValue("$chat", sourceChatId);
        cmd.Parameters.AddWithValue("$message", sourceMessageId);
        using SqliteDataReader reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ids.Add(reader.GetString(0));
        }

        return (IReadOnlyList<string>)ids;
    }, ct);

    /// <summary>
    /// Находит исходный идентификатор сообщения по идентификатору сообщения, отправленного ботом в целевом чате.
    /// </summary>
    /// <param name="source">Исходная платформа, с которой сообщение было переслано.</param>
    /// <param name="destinationChatId">Идентификатор целевого чата, в котором находится отправленное сообщение.</param>
    /// <param name="targetMessageId">Идентификатор отправленного сообщения в целевом чате.</param>
    /// <param name="ct">Токен отмены операции.</param>
    /// <returns>Идентификатор исходного сообщения либо null, если связь не найдена.</returns>
    public Task<string?> GetSourceMessageId(Platform source, long destinationChatId, string targetMessageId,
        CancellationToken ct = default) => Locked(() =>
    {
        using SqliteCommand cmd = _connection.CreateCommand();
        cmd.CommandText = """
            SELECT source_message_id FROM message_links
            WHERE source=$source AND destination_chat_id=$destination AND target_message_id=$target
            ORDER BY part LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$source", source.ToString());
        cmd.Parameters.AddWithValue("$destination", destinationChatId);
        cmd.Parameters.AddWithValue("$target", targetMessageId);

        return cmd.ExecuteScalar() as string;
    }, ct);

    /// <summary>
    /// Регистрирует ошибку отправки, увеличивает число попыток и назначает повтор либо статус failed.
    /// </summary>
    /// <param name="id">Идентификатор записи очереди.</param>
    /// <param name="safeError">Описание ошибки без секретов и текста переписки.</param>
    /// <param name="delay">Пауза до следующей разрешённой попытки.</param>
    /// <param name="permanent">true для статуса failed; false оставляет запись в pending.</param>
    /// <param name="ct">Токен отмены операции.</param>
    /// <returns>Число обновлённых записей.</returns>
    public Task<int> MarkError(long id, string safeError, TimeSpan delay, bool permanent,
        CancellationToken ct = default) => Locked(() =>
    {
        using SqliteCommand cmd = _connection.CreateCommand();
        cmd.CommandText = """
            UPDATE outbox SET attempts=attempts+1,last_error=$error,status=$status,
                next_attempt_at=$next WHERE id=$id
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$error", safeError);
        cmd.Parameters.AddWithValue("$status", permanent ? "failed" : "pending");
        cmd.Parameters.AddWithValue("$next", DateTimeOffset.UtcNow.Add(delay).ToUnixTimeMilliseconds());

        return cmd.ExecuteNonQuery();
    }, ct);

    /// <summary>
    /// Возвращает все failed-записи в очередь с текущими адресатами из конфигурации.
    /// </summary>
    /// <param name="telegramChatId">Текущий идентификатор группы Telegram.</param>
    /// <param name="maxChatId">Текущий идентификатор группы MAX.</param>
    /// <param name="ct">Токен отмены операции.</param>
    /// <returns>Число повторно поставленных в очередь частей.</returns>
    /// <remarks>Время следующей попытки и последняя ошибка сбрасываются; накопленное число попыток сохраняется.</remarks>
    public Task<int> RetryFailed(long telegramChatId, long maxChatId, CancellationToken ct = default) =>
        Locked(() =>
        {
            using SqliteCommand cmd = _connection.CreateCommand();
            cmd.CommandText = """
                UPDATE outbox SET status='pending',next_attempt_at=0,last_error=NULL,
                    destination_chat_id=CASE WHEN source='Telegram' THEN $max ELSE $telegram END
                WHERE status='failed'
                """;
            cmd.Parameters.AddWithValue("$telegram", telegramChatId);
            cmd.Parameters.AddWithValue("$max", maxChatId);

            return cmd.ExecuteNonQuery();
        }, ct);

    /// <summary>
    /// Получает счётчики состояний очереди и сохранённые курсоры без текста сообщений.
    /// </summary>
    /// <param name="ct">Токен отмены операции.</param>
    /// <returns>Строки состояния, пригодные для вывода в консоль.</returns>
    public Task<IReadOnlyList<string>> GetStatus(CancellationToken ct = default) => Locked(() =>
    {
        List<string> lines = [];
        using SqliteCommand cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT source,status,COUNT(*) FROM outbox GROUP BY source,status ORDER BY source,status";
        using (SqliteDataReader reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                string status = reader.GetString(1);
                string label = status switch
                {
                    "pending" => "ожидают отправки",
                    "sent" => "доставлено",
                    "failed" => "ошибки отправки",
                    _ => $"неизвестное состояние ({status})"
                };
                lines.Add($"{reader.GetString(0)} -> {((reader.GetString(0) == "Telegram") ? "MAX" : "Telegram")}: {label} = {reader.GetInt64(2)}");
            }
        }

        cmd.CommandText = "SELECT source,COUNT(*) FROM message_links GROUP BY source ORDER BY source";
        using (SqliteDataReader reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                lines.Add($"{reader.GetString(0)} -> {((reader.GetString(0) == "Telegram") ? "MAX" : "Telegram")}: связи сообщений = {reader.GetInt64(1)}");
            }
        }

        cmd.CommandText = "SELECT source,value FROM cursors ORDER BY source";
        using (SqliteDataReader reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                lines.Add($"{reader.GetString(0)}: курсор = {reader.GetInt64(1)}");
            }
        }

        return (IReadOnlyList<string>)lines;
    }, ct);

    /// <summary>
    /// Освобождает соединение SQLite и семафор доступа к базе данных.
    /// </summary>
    public void Dispose()
    {
        _connection.Dispose();
        _gate.Dispose();
    }

    /// <summary>
    /// Выполняет синхронную операцию с базой под общей асинхронной блокировкой.
    /// </summary>
    /// <typeparam name="T">Тип результата операции.</typeparam>
    /// <param name="action">Операция, выполняемая после захвата блокировки.</param>
    /// <param name="ct">Токен отмены ожидания блокировки; не прерывает уже начатый SQL-запрос.</param>
    /// <returns>Результат переданной операции.</returns>
    private async Task<T> Locked<T>(Func<T> action, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return action();
        }
        finally
        {
            _gate.Release();
        }
    }
}