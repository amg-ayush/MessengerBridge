using System.Net;
using System.Text;
using System.Text.Json;
using MessengerBridge.Clients;
using MessengerBridge.Configuration;
using MessengerBridge.Persistence;
using MessengerBridge.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MessengerBridge.Tests;

/// <summary>
/// Проверяет разбор событий, форматирование текста, сохранность очереди и формат HTTP-запросов.
/// </summary>
public sealed class BridgeTests : IDisposable
{
    /// <summary>
    /// Уникальный временный каталог базы данных текущего теста.
    /// </summary>
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "bridge-tests-" + Guid.NewGuid());

    /// <summary>
    /// Путь к SQLite-базе текущего теста.
    /// </summary>
    private string Db => Path.Combine(_directory, "test.db");

    /// <summary>
    /// Проверяет фильтрацию обычных ботов и чужих чатов с допуском sender_chat и продвижением offset.
    /// </summary>
    [Fact]
    public void TelegramFiltersBotsAndOtherGroupsAllowsSenderChatAndAdvancesOffset()
    {
        JsonElement root = Json("""
            [
              {"update_id":10,"message":{"message_id":1,"chat":{"id":-5369085414},"from":{"is_bot":false,"first_name":"Amgalan"},"text":"Виски и Пепси"}},
              {"update_id":11,"message":{"message_id":2,"chat":{"id":-5369085414},"from":{"is_bot":true},"text":"echo"}},
              {"update_id":12,"message":{"message_id":3,"chat":{"id":99},"from":{"is_bot":false},"text":"private"}},
              {"update_id":13,"edited_message":{"text":"ignored"}},
              {"update_id":14,"message":{"message_id":4,"chat":{"id":-5369085414},"sender_chat":{"id":-10099,"title":"Анонимный чат","type":"supergroup"},"from":{"id":1087968824,"is_bot":true,"username":"GroupAnonymousBot"},"author_signature":"Админ","text":"anonymous"}},
              {"update_id":15,"message":{"message_id":5,"chat":{"id":-5369085414},"sender_chat":{"id":-10077,"title":"Другой бот","type":"channel"},"from":{"id":999999,"is_bot":true},"text":"bot-with-sender-chat"}},
              {"update_id":16,"message":{"message_id":6,"chat":{"id":-5369085414},"from":{"is_bot":false},"photo":[{}]}}
            ]
            """);
        PollBatch batch = TelegramClient.ParseUpdates(root, -5369085414, null);
        Assert.Equal(17, batch.NextCursor);
        Assert.Equal(2, batch.Messages.Count);
        Assert.Equal("Виски и Пепси", batch.Messages[0].Text);
        Assert.Equal("Amgalan", batch.Messages[0].Author);
        Assert.Equal("Анонимный чат (Админ)", batch.Messages[1].Author);
        Assert.Equal("anonymous", batch.Messages[1].Text);
    }

    /// <summary>
    /// Проверяет разбор всех типов forward_origin, автопересылок, каналов-отправителей и историй Telegram.
    /// </summary>
    [Fact]
    public void TelegramParsesForwardedMessagesStoriesAndChannelAutoForwards()
    {
        JsonElement root = Json("""
            [
              {"update_id":1,"message":{"message_id":10,"chat":{"id":-1},"from":{"is_bot":false,"first_name":"Анна"},
                "forward_origin":{"type":"user","date":1700000000,"sender_user":{"first_name":"Борис","last_name":"Иванов"}},"text":"Текст от пользователя"}},
              {"update_id":2,"message":{"message_id":11,"chat":{"id":-1},"from":{"is_bot":false,"first_name":"Анна"},
                "forward_origin":{"type":"hidden_user","date":1700000001,"sender_user_name":"Скрытый автор"},"text":"Скрытый текст"}},
              {"update_id":3,"message":{"message_id":12,"chat":{"id":-1},"from":{"is_bot":false,"first_name":"Анна"},
                "forward_origin":{"type":"chat","date":1700000002,"sender_chat":{"id":-200,"title":"Рабочая группа"},"author_signature":"Иван"},"text":"Из чата"}},
              {"update_id":4,"message":{"message_id":13,"chat":{"id":-1},"sender_chat":{"id":-10055,"title":"Новости","type":"channel"},
                "from":{"id":777000,"is_bot":false,"first_name":"Telegram"},"is_automatic_forward":true,
                "forward_origin":{"type":"channel","date":1700000003,"chat":{"id":-10055,"title":"Новости"},"message_id":42,"author_signature":"Редактор"},"text":"Пост канала"}},
              {"update_id":5,"message":{"message_id":14,"chat":{"id":-1},"sender_chat":{"id":-10088,"title":"Партнёр","type":"channel"},
                "from":{"id":136817688,"is_bot":true,"username":"Channel_Bot"},"text":"Сообщение от канала"}},
              {"update_id":6,"message":{"message_id":15,"chat":{"id":-1},"from":{"is_bot":false,"first_name":"Анна"},
                "story":{"chat":{"id":-300,"title":"Блог"},"id":7}}}
            ]
            """);
        PollBatch batch = TelegramClient.ParseUpdates(root, -1, null);
        Assert.Equal(7, batch.NextCursor);
        Assert.Equal(6, batch.Messages.Count);
        Assert.Equal("Переслано от Борис Иванов:\nТекст от пользователя", batch.Messages[0].Text);
        Assert.Equal("Переслано от Скрытый автор:\nСкрытый текст", batch.Messages[1].Text);
        Assert.Equal("Переслано из чата Рабочая группа (Иван):\nИз чата", batch.Messages[2].Text);
        Assert.Equal("Новости", batch.Messages[3].Author);
        Assert.Equal("Переслано из канала Новости (Редактор):\nПост канала", batch.Messages[3].Text);
        Assert.Equal("Партнёр", batch.Messages[4].Author);
        Assert.Equal("Сообщение от канала", batch.Messages[4].Text);
        Assert.Equal("[Пересланная история Telegram от Блог]", batch.Messages[5].Text);
    }

    /// <summary>
    /// Проверяет разбор пересланных сообщений MAX: без комментария, с комментарием, при null-body, от канала и с reply.
    /// </summary>
    [Fact]
    public void MaxParsesForwardedMessagesWithAndWithoutBodyAndIgnoresReplyContext()
    {
        JsonElement root = Json("""
            {"marker":50,"updates":[
              {"update_type":"message_created","message":{"recipient":{"chat_id":-2},"sender":{"is_bot":false,"name":"Амгалан"},"timestamp":1000,
                "link":{"type":"forward","sender":{"is_bot":false,"first_name":"Борис"},"chat_id":-99,"message":{"mid":"mid.orig1","text":"Оригинал без комментария","markup":[{"type":"link","url":"https://example.com/orig"}]}},
                "body":{"mid":"mid.1","seq":1,"text":"","attachments":[]}}},
              {"update_type":"message_created","message":{"recipient":{"chat_id":-2},"sender":{"is_bot":false,"name":"Амгалан"},"timestamp":1001,
                "link":{"type":"forward","sender":{"is_bot":false,"name":"Виктор"},"message":{"mid":"mid.orig2","text":"Вложенный текст"}},
                "body":{"mid":"mid.2","seq":2,"text":"Мой комментарий"}}},
              {"update_type":"message_created","message":{"recipient":{"chat_id":-2},"sender":{"is_bot":false,"name":"Амгалан"},"timestamp":1002,
                "link":{"type":"forward","message":null},
                "body":null}},
              {"update_type":"message_created","message":{"recipient":{"chat_id":-2},"timestamp":1003,
                "link":{"type":"forward","chat_id":-77,"message":{"mid":"mid.orig4","text":"Пост канала"}},
                "body":{"mid":"mid.4","seq":4}}},
              {"update_type":"message_created","message":{"recipient":{"chat_id":-2},"sender":{"is_bot":false,"name":"Амгалан"},"timestamp":1004,
                "link":{"type":"reply","sender":{"is_bot":false,"name":"Кто-то"},"message":{"mid":"mid.prev","text":"Старое сообщение"}},
                "body":{"mid":"mid.5","seq":5,"text":"Ответ"}}}
            ]}
            """);
        PollBatch batch = MaxClient.ParseUpdates(root, -2);
        Assert.Equal(50, batch.NextCursor);
        Assert.Equal(5, batch.Messages.Count);
        Assert.Equal("mid.1", batch.Messages[0].SourceId);
        Assert.Equal("Переслано от Борис:\nОригинал без комментария\nhttps://example.com/orig", batch.Messages[0].Text);
        Assert.Equal("Мой комментарий\n\nПереслано от Виктор:\nВложенный текст", batch.Messages[1].Text);
        Assert.Equal("fwd:1002", batch.Messages[2].SourceId);
        Assert.Equal("[Пересланное сообщение без доступного содержимого]", batch.Messages[2].Text);
        Assert.Equal("", batch.Messages[3].Author);
        Assert.Equal("Пересланное сообщение:\nПост канала", batch.Messages[3].Text);
        Assert.Equal("Ответ", batch.Messages[4].Text);
    }

    /// <summary>
    /// Проверяет 64-разрядный идентификатор группы MAX и исключение сообщений ботов и чужих чатов.
    /// </summary>
    [Fact]
    public void MaxParsesInt64ChatAndSkipsBotEchoes()
    {
        JsonElement root = Json("""
            {"updates":[
              {"update_type":"message_created","message":{"recipient":{"chat_id":-80442349966802},"sender":{"is_bot":false,"first_name":"Amgalan","last_name":"Ayush"},"body":{"mid":"mid.1","text":"Пепси"}}},
              {"update_type":"message_created","message":{"recipient":{"chat_id":-80442349966802},"sender":{"is_bot":true},"body":{"mid":"mid.2","text":"echo"}}},
              {"update_type":"message_created","message":{"recipient":{"chat_id":1},"sender":{"is_bot":false},"body":{"mid":"mid.3","text":"elsewhere"}}},
              {"update_type":"message_removed"}
            ],"marker":83040}
            """);
        PollBatch batch = MaxClient.ParseUpdates(root, -80442349966802);
        Assert.Equal(83040, batch.NextCursor);
        Assert.Equal("Amgalan Ayush", Assert.Single(batch.Messages).Author);
    }

    /// <summary>
    /// Проверяет ограничение длины частей и сохранение Unicode-текста без разрыва суррогатных пар.
    /// </summary>
    [Fact]
    public void LongUnicodeMessageIsSplitWithoutLosingTextOrBreakingSurrogates()
    {
        string text = string.Concat(Enumerable.Repeat("Пепси 🐈‍⬛ ", 2000));
        IReadOnlyList<string> parts = MessageFormatter.Format(Platform.Max, new("mid", -1, "Amgalan", text));
        const string header = "🎃 Amgalan из МАХ\n\n";
        Assert.True(parts.Count > 1);
        Assert.Equal(text, string.Concat(parts.Select(p => p[header.Length..])));
        foreach (string part in parts)
        {
            Assert.InRange(part.Length, 1, MessageFormatter.MaxLength);
            _ = new UTF8Encoding(false, true).GetBytes(part);
        }
    }

    /// <summary>
    /// Проверяет замену значка заголовка и его отключение пустой строкой.
    /// </summary>
    /// <param name="icon">Значок из настроек.</param>
    /// <param name="expected">Ожидаемый текст с заголовком.</param>
    [Theory]
    [InlineData("👻", "👻 Анна из Телеграм\n\nПривет")]
    [InlineData(" ⭐ ", "⭐ Анна из Телеграм\n\nПривет")]
    [InlineData("", "Анна из Телеграм\n\nПривет")]
    public void HeaderIconIsConfigurable(string icon, string expected)
    {
        IReadOnlyList<string> parts = MessageFormatter.Format(Platform.Telegram, new("mid", -1, "Анна", "Привет"), icon);
        Assert.Equal(expected, Assert.Single(parts));
    }

    /// <summary>
    /// Проверяет, что слишком длинный значок заголовка отклоняется при проверке настроек.
    /// </summary>
    [Fact]
    public void TooLongHeaderIconIsRejected()
    {
        BridgeOptions options = new()
        {
            Telegram = new EndpointOptions { ChatId = -1 },
            Max = new EndpointOptions { ChatId = -2 },
            HeaderIcon = new string('*', MessageFormatter.MaxIconLength + 1)
        };
        Assert.Throws<InvalidOperationException>(() => options.Validate(requireTokens: false));
    }

    /// <summary>
    /// Проверяет сохранение очереди и курсора после переоткрытия базы и дедупликацию повторных порций.
    /// </summary>
    /// <returns>Задача выполнения проверки.</returns>
    [Fact]
    public async Task QueueAndCursorSurviveRestartAndRepeatedBatchDoesNotResend()
    {
        PollBatch batch = new(42, [new("message-1", -1, "Amgalan", "Пепси")]);
        long id;
        using (BridgeStore store = new(Db))
        {
            Assert.Equal(1, await store.SaveBatchAsync(Platform.Telegram, -2, batch));
            id = (await store.GetNextAsync(Platform.Telegram))!.Id;
        }

        using (BridgeStore store = new(Db))
        {
            Assert.Equal(42, await store.GetCursorAsync(Platform.Telegram));
            Assert.Equal(id, (await store.GetNextAsync(Platform.Telegram))!.Id);
            Assert.Equal(0, await store.SaveBatchAsync(Platform.Telegram, -2, batch));
            await store.MarkSentAsync(id, "target-1");
        }

        using (BridgeStore store = new(Db))
        {
            Assert.Equal(0, await store.SaveBatchAsync(Platform.Telegram, -2, batch));
            Assert.Null(await store.GetNextAsync(Platform.Telegram));
        }
    }

    /// <summary>
    /// Проверяет откат очереди и курсора одной транзакцией при ошибке вставки сообщения.
    /// </summary>
    /// <returns>Задача выполнения проверки.</returns>
    [Fact]
    public async Task FailedBatchRollsBackBothQueueAndCursor()
    {
        using BridgeStore store = new(Db);
        await store.SaveBatchAsync(Platform.Max, -2, new PollBatch(100, []));
        await using (SqliteConnection connection = new($"Data Source={Db};Pooling=False"))
        {
            connection.Open();
            await using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = """
                CREATE TRIGGER reject_bad BEFORE INSERT ON outbox
                WHEN NEW.source_message_id='bad' BEGIN SELECT RAISE(ABORT, 'simulated failure'); END;
                """;
            cmd.ExecuteNonQuery();
        }

        await Assert.ThrowsAsync<SqliteException>(() => store.SaveBatchAsync(Platform.Max, -2,
            new PollBatch(200, [new("ok", -1, "A", "first"), new("bad", -1, "B", "second")])));
        Assert.Equal(100, await store.GetCursorAsync(Platform.Max));
        Assert.Null(await store.GetNextAsync(Platform.Max));
    }

    /// <summary>
    /// Проверяет порядок очереди при отложенном повторе и возврат failed-записи с обновлённым адресатом.
    /// </summary>
    /// <returns>Задача выполнения проверки.</returns>
    [Fact]
    public async Task RetryKeepsHeadOfQueueAndFailureCanBeExplicitlyRequeued()
    {
        using BridgeStore store = new(Db);
        await store.SaveBatchAsync(Platform.Max, -2,
            new PollBatch(1, [new("1", -1, "A", "first"), new("2", -1, "A", "second")]));
        OutboxItem first = (await store.GetNextAsync(Platform.Max))!;
        await store.MarkErrorAsync(first.Id, "Network", TimeSpan.FromMinutes(1), false);
        OutboxItem retry = (await store.GetNextAsync(Platform.Max))!;
        Assert.Equal(first.Id, retry.Id);
        Assert.Equal(1, retry.Attempts);
        Assert.True(retry.NextAttemptAt > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        await store.MarkErrorAsync(first.Id, "API 403", TimeSpan.Zero, true);
        Assert.NotEqual(first.Id, (await store.GetNextAsync(Platform.Max))!.Id);
        Assert.Equal(1, await store.RetryFailedAsync(-99, -88));
        OutboxItem requeued = (await store.GetNextAsync(Platform.Max))!;
        Assert.Equal(first.Id, requeued.Id);
        Assert.Equal(-99, requeued.DestinationChatId);
    }

    /// <summary>
    /// Проверяет независимость направлений и дедупликацию с учётом исходного чата.
    /// </summary>
    /// <returns>Задача выполнения проверки.</returns>
    [Fact]
    public async Task IndependentDirectionsAndSourceChatIdsDoNotCollide()
    {
        using BridgeStore store = new(Db);
        await Task.WhenAll(
            store.SaveBatchAsync(Platform.Max, -2, new PollBatch(10, [new("1", -1, "A", "a")])),
            store.SaveBatchAsync(Platform.Telegram, -1, new PollBatch(20, [new("1", -2, "B", "b")])));
        Assert.NotNull(await store.GetNextAsync(Platform.Max));
        Assert.NotNull(await store.GetNextAsync(Platform.Telegram));
        Assert.Equal(1, await store.SaveBatchAsync(Platform.Max, -2,
            new PollBatch(11, [new("1", -99, "C", "c")])));
    }

    /// <summary>
    /// Проверяет извлечение retry_after и отсутствие чувствительного тела ответа в исключении.
    /// </summary>
    /// <returns>Задача выполнения проверки.</returns>
    [Fact]
    public async Task TelegramHonorsRetryAfterWithoutExposingResponseOrToken()
    {
        using HttpResponseMessage response = new(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("""
                {"ok":false,"description":"sensitive-value","parameters":{"retry_after":35}}
                """)
        };
        ApiException error = await Assert.ThrowsAsync<ApiException>(() => ApiTransport.ReadAsync(response, default));
        Assert.True(error.Transient);
        Assert.Equal(35, error.RetryAfterSeconds);
        Assert.DoesNotContain("sensitive-value", error.ToString());
        Assert.True(SafeError.Backoff(1, error.RetryAfterSeconds).TotalSeconds >= 35);
    }

    /// <summary>
    /// Проверяет извлечение 64-разрядного идентификатора группы после миграции Telegram.
    /// </summary>
    /// <returns>Задача выполнения проверки.</returns>
    [Fact]
    public async Task MigrationResponseReportsInt64NewChatId()
    {
        using HttpResponseMessage response = new(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""
                {"ok":false,"parameters":{"migrate_to_chat_id":-1005369085414}}
                """)
        };
        ApiException error = await Assert.ThrowsAsync<ApiException>(() => ApiTransport.ReadAsync(response, default));
        Assert.False(error.Transient);
        Assert.Equal(-1005369085414, error.MigratedChatId);
    }

    /// <summary>
    /// Проверяет параметры получения событий и отправки обычного текста в Telegram без режима разметки.
    /// </summary>
    /// <returns>Задача выполнения проверки.</returns>
    [Fact]
    public async Task TelegramPollAndSendHaveCorrectWireShapeAndPlainText()
    {
        List<(string Path, JsonElement Body)> requests = [];
        using FakeHandler handler = new(async request =>
        {
            requests.Add((request.RequestUri!.AbsolutePath,
                Json(await request.Content!.ReadAsStringAsync())));

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent((requests.Count == 1)
                    ? "{\"ok\":true,\"result\":[]}" : "{\"ok\":true,\"result\":{\"message_id\":7}}")
            };
        });
        using TelegramClient client = new(new HttpClient(handler) { BaseAddress = new Uri("https://example.invalid/") },
            new BridgeOptions { Telegram = new EndpointOptions { Token = "1:fake", ChatId = -5369085414 } });
        await client.PollAsync(123, default);
        Assert.Equal(123, requests[0].Body.GetProperty("offset").GetInt64());
        Assert.Equal("message", requests[0].Body.GetProperty("allowed_updates")[0].GetString());
        Assert.Equal("7", await client.SendAsync(-5369085414, "<b>Пепси</b>", default));
        Assert.Equal("/bot1:fake/sendMessage", requests[1].Path);
        Assert.False(requests[1].Body.TryGetProperty("parse_mode", out _));
        Assert.Equal(-5369085414, requests[1].Body.GetProperty("chat_id").GetInt64());
    }

    /// <summary>
    /// Проверяет раздельные интервалы отправки по умолчанию, обратную совместимость и границы проверки настроек.
    /// </summary>
    [Fact]
    public void SendIntervalSupportsPerPlatformDefaultsLegacyFallbackAndValidation()
    {
        BridgeOptions defaults = new()
        {
            Telegram = new EndpointOptions { ChatId = -1 },
            Max = new EndpointOptions { ChatId = -2 }
        };
        defaults.Validate(requireTokens: false);
        Assert.Equal(BridgeOptions.DefaultTelegramSendIntervalMilliseconds, defaults.GetSendIntervalMilliseconds(Platform.Telegram));
        Assert.Equal(BridgeOptions.DefaultMaxSendIntervalMilliseconds, defaults.GetSendIntervalMilliseconds(Platform.Max));

        BridgeOptions legacy = new()
        {
            Telegram = new EndpointOptions { ChatId = -1 },
            Max = new EndpointOptions { ChatId = -2, SendIntervalMilliseconds = 200 },
            SendIntervalMilliseconds = 4500,
            RetentionDays = 0
        };
        legacy.Validate(requireTokens: false);
        Assert.Equal(4500, legacy.GetSendIntervalMilliseconds(Platform.Telegram));
        Assert.Equal(200, legacy.GetSendIntervalMilliseconds(Platform.Max));

        BridgeOptions disabledRetention = new()
        {
            Telegram = new EndpointOptions { ChatId = -1 },
            Max = new EndpointOptions { ChatId = -2 },
            RetentionDays = null
        };
        disabledRetention.Validate(requireTokens: false);

        BridgeOptions lowTelegram = new()
        {
            Telegram = new EndpointOptions { ChatId = -1, SendIntervalMilliseconds = 3099 },
            Max = new EndpointOptions { ChatId = -2 }
        };
        Assert.Throws<InvalidOperationException>(() => lowTelegram.Validate(requireTokens: false));

        BridgeOptions lowMax = new()
        {
            Telegram = new EndpointOptions { ChatId = -1 },
            Max = new EndpointOptions { ChatId = -2, SendIntervalMilliseconds = 99 }
        };
        Assert.Throws<InvalidOperationException>(() => lowMax.Validate(requireTokens: false));

        BridgeOptions negativeRetention = new()
        {
            Telegram = new EndpointOptions { ChatId = -1 },
            Max = new EndpointOptions { ChatId = -2 },
            RetentionDays = -1
        };
        Assert.Throws<InvalidOperationException>(() => negativeRetention.Validate(requireTokens: false));
    }

    /// <summary>
    /// Проверяет извлечение retry_after, migrate_to_chat_id и Retry-After при HTTP 200 OK с ok=false в Telegram.
    /// </summary>
    /// <returns>Задача выполнения проверки.</returns>
    [Fact]
    public async Task TelegramOkFalseWith200ExtractsRetryAfterAndMigration()
    {
        int call = 0;
        using FakeHandler handler = new(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent((++call == 1)
                ? """{"ok":false,"error_code":429,"parameters":{"retry_after":42}}"""
                : """{"ok":false,"error_code":400,"parameters":{"migrate_to_chat_id":-1005369085414}}""")
        }));
        using TelegramClient client = new(new HttpClient(handler) { BaseAddress = new Uri("https://example.invalid/") },
            new BridgeOptions { Telegram = new EndpointOptions { Token = "1:fake", ChatId = -5369085414 } });

        ApiException rateLimit = await Assert.ThrowsAsync<ApiException>(() => client.SendAsync(-5369085414, "test", default));
        Assert.Equal(429, rateLimit.Status);
        Assert.True(rateLimit.Transient);
        Assert.Equal(42, rateLimit.RetryAfterSeconds);

        ApiException migration = await Assert.ThrowsAsync<ApiException>(() => client.PollAsync(null, default));
        Assert.Equal(400, migration.Status);
        Assert.False(migration.Transient);
        Assert.Equal(-1005369085414, migration.MigratedChatId);

        using HttpResponseMessage headerResponse = new(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"ok":false}""")
        };
        headerResponse.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(12));
        ApiException fallback = await Assert.ThrowsAsync<ApiException>(() => ApiTransport.ReadTelegramAsync(headerResponse, default));
        Assert.Equal(500, fallback.Status);
        Assert.Equal(12, fallback.RetryAfterSeconds);
    }

    /// <summary>
    /// Проверяет очистку текста и вложений при доставке, удаление устаревших записей outbox и сохранность message_links и дедупликации.
    /// </summary>
    /// <returns>Задача проверки SQLite.</returns>
    [Fact]
    public async Task MarkSentClearsPayloadSavesLinksAndCleanupCompactsOutboxWithoutResending()
    {
        using BridgeStore store = new(Db);
        string longText = new('A', 4000);
        PollBatch oldBatch = new(10, [new("old-msg", -1, "Аня", longText)]);
        PollBatch freshBatch = new(11, [new("fresh-msg", -1, "Борис", "Свежее")]);
        PollBatch activeBatch = new(12, [new("failed-msg", -1, "Вера", "Сбой"), new("pending-msg", -1, "Глеб", "Ожидает")]);

        Assert.Equal(2, await store.SaveBatchAsync(Platform.Telegram, -2, oldBatch));
        Assert.Equal(1, await store.SaveBatchAsync(Platform.Telegram, -2, freshBatch));
        Assert.Equal(2, await store.SaveBatchAsync(Platform.Telegram, -2, activeBatch));

        OutboxItem part0 = (await store.GetNextAsync(Platform.Telegram))!;
        await store.MarkSentAsync(part0.Id, "max-part-0");
        OutboxItem part1 = (await store.GetNextAsync(Platform.Telegram))!;
        await store.MarkSentAsync(part1.Id, "max-part-1");
        OutboxItem freshItem = (await store.GetNextAsync(Platform.Telegram))!;
        await store.MarkSentAsync(freshItem.Id, "max-fresh");
        OutboxItem failedItem = (await store.GetNextAsync(Platform.Telegram))!;
        await store.MarkErrorAsync(failedItem.Id, "Ошибка API: 400", TimeSpan.Zero, true);

        Assert.Equal("max-part-0", await store.GetTargetMessageIdAsync(Platform.Telegram, -1, "old-msg"));
        Assert.Equal(["max-part-0", "max-part-1"], await store.GetTargetMessageIdsAsync(Platform.Telegram, -1, "old-msg"));
        Assert.Equal("old-msg", await store.GetSourceMessageIdAsync(Platform.Telegram, -2, "max-part-1"));

        DateTimeOffset now = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
        await using (SqliteConnection connection = new($"Data Source={Db};Pooling=False"))
        {
            connection.Open();
            await using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT text,attachment FROM outbox WHERE source_message_id='old-msg'";
            await using (SqliteDataReader reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    Assert.Equal("", reader.GetString(0));
                    Assert.True(reader.IsDBNull(1));
                }
            }

            cmd.CommandText = "UPDATE outbox SET sent_at=$old WHERE source_message_id='old-msg'; UPDATE outbox SET sent_at=$fresh WHERE source_message_id='fresh-msg';";
            cmd.Parameters.AddWithValue("$old", now.AddDays(-31).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss"));
            cmd.Parameters.AddWithValue("$fresh", now.AddDays(-5).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss"));
            cmd.ExecuteNonQuery();
        }

        Assert.Equal(2, await store.CleanupAsync(30, now));
        Assert.Equal(0, await store.SaveBatchAsync(Platform.Telegram, -2, oldBatch));
        Assert.Equal(["max-part-0", "max-part-1"], await store.GetTargetMessageIdsAsync(Platform.Telegram, -1, "old-msg"));

        Assert.Equal(1, await store.CleanupAsync(0, now));
        Assert.Equal(0, await store.SaveBatchAsync(Platform.Telegram, -2, freshBatch));
        Assert.Equal("fresh-msg", await store.GetSourceMessageIdAsync(Platform.Telegram, -2, "max-fresh"));

        OutboxItem remainingPending = (await store.GetNextAsync(Platform.Telegram))!;
        Assert.Equal("🎃 Глеб из Телеграм\n\nОжидает", remainingPending.Text);

        IReadOnlyList<string> status = await store.GetStatusAsync();
        Assert.Contains("Telegram -> MAX: links=3", status);
        Assert.Contains("Telegram -> MAX: failed=1", status);
        Assert.Contains("Telegram -> MAX: pending=1", status);
        Assert.DoesNotContain(status, s => s.Contains("sent=", StringComparison.Ordinal));
    }

    /// <summary>
    /// Проверяет перенос прежних сопоставлений из outbox в message_links и очистку текста у ранее доставленных записей.
    /// </summary>
    /// <returns>Задача проверки миграции БД.</returns>
    [Fact]
    public async Task UpgradeMigratesSentIdsToMessageLinksAndScrubsLegacyPayload()
    {
        using (BridgeStore store = new(Db))
        {
            await store.SaveBatchAsync(Platform.Max, -1, new PollBatch(7, [new("mid.legacy", -2, "Иван", "Секретный текст")]));
            OutboxItem item = (await store.GetNextAsync(Platform.Max))!;
            await store.MarkSentAsync(item.Id, "tg-999");
        }

        await using (SqliteConnection connection = new($"Data Source={Db};Pooling=False"))
        {
            connection.Open();
            await using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = """
                DROP TABLE message_links;
                UPDATE outbox SET text='Старый текст', attachment='{"Type":"image"}' WHERE source_message_id='mid.legacy';
                """;
            cmd.ExecuteNonQuery();
        }

        using (BridgeStore upgraded = new(Db))
        {
            Assert.Equal("tg-999", await upgraded.GetTargetMessageIdAsync(Platform.Max, -2, "mid.legacy"));
            Assert.Equal("mid.legacy", await upgraded.GetSourceMessageIdAsync(Platform.Max, -1, "tg-999"));
            Assert.Equal(0, await upgraded.CleanupAsync(30));
        }

        await using (SqliteConnection connection = new($"Data Source={Db};Pooling=False"))
        {
            connection.Open();
            await using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT text,attachment FROM outbox WHERE source_message_id='mid.legacy'";
            await using SqliteDataReader reader = cmd.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal("", reader.GetString(0));
            Assert.True(reader.IsDBNull(1));
        }
    }

    /// <summary>
    /// Проверяет заголовок авторизации MAX, передачу marker и идентификатор отправленного сообщения.
    /// </summary>
    /// <returns>Задача выполнения проверки.</returns>
    [Fact]
    public async Task MaxUsesAuthorizationHeaderAndPersistedMarker()
    {
        List<string> requests = [];
        using FakeHandler handler = new(request =>
        {
            requests.Add(request.RequestUri!.PathAndQuery);
            Assert.Equal("fake-token", Assert.Single(request.Headers.GetValues("Authorization")));
            string result = (request.Method == HttpMethod.Get)
                ? "{\"updates\":[],\"marker\":83041}"
                : "{\"message\":{\"body\":{\"mid\":\"mid.sent\"}}}";

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(result) });
        });
        using MaxClient client = new(new HttpClient(handler) { BaseAddress = new Uri("https://example.invalid/") },
            new BridgeOptions { Max = new EndpointOptions { Token = "fake-token", ChatId = -80442349966802 } });
        Assert.Equal(83041, (await client.PollAsync(83040, default)).NextCursor);
        Assert.Contains("marker=83040", requests[0]);
        Assert.Equal("mid.sent", await client.SendAsync(-80442349966802, "Пепси", default));
        Assert.Equal("/messages?chat_id=-80442349966802", requests[1]);
    }

    /// <summary>
    /// Проверяет, что ответ 404 при проверке группы MAX указывает на настройку группы без данных запроса.
    /// </summary>
    /// <returns>Задача выполнения проверки.</returns>
    [Fact]
    public async Task MaxVerificationReportsConfiguredGroupWhenChatReturnsNotFound()
    {
        const long chatId = -12345;
        const string token = "fake-max-token";
        const string responseDetail = "private-response-detail";
        string chatPath = $"/chats/{chatId}";
        List<string> requests = [];
        using FakeHandler handler = new(request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            requests.Add(path);
            HttpResponseMessage response = path switch
            {
                "/me" => new(HttpStatusCode.OK) { Content = new StringContent("{}") },
                "/subscriptions" => new(HttpStatusCode.OK) { Content = new StringContent("""{"subscriptions":[]}""") },
                _ => new(HttpStatusCode.NotFound) { Content = new StringContent(responseDetail) }
            };

            return Task.FromResult(response);
        });
        using MaxClient client = new(new HttpClient(handler) { BaseAddress = new Uri("https://example.invalid/") },
            new BridgeOptions { Max = new EndpointOptions { Token = token, ChatId = chatId } });

        ConfigurationException failure = await Assert.ThrowsAsync<ConfigurationException>(() => client.VerifyAsync(default));

        Assert.Equal(["/me", "/subscriptions", chatPath], requests);
        Assert.Contains("HTTP 404", failure.Message);
        Assert.Contains("Bridge:Max:ChatId", failure.Message);
        Assert.DoesNotContain(token, failure.ToString());
        Assert.DoesNotContain(responseDetail, failure.ToString());
        Assert.DoesNotContain(chatPath, failure.ToString());
    }

    /// <summary>
    /// Проверяет привязку appsettings.json, переопределение интервалов и отключение RetentionDays через конфигурацию.
    /// </summary>
    [Fact]
    public void AppsettingsAndConfigurationBindingResolveIntervalsAndRetention()
    {
        string appsettingsPath = Path.GetFullPath(
            Path.Combine(AppContext.BaseDirectory, "appsettings.json"));
        IConfigurationRoot config = new ConfigurationBuilder()
            .AddJsonFile(appsettingsPath, optional: false)
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Bridge:RetentionDays"] = ""
            })
            .Build();
        BridgeOptions bound = config.GetSection("Bridge").Get<BridgeOptions>()!;
        bound.Validate(requireTokens: false);
        Assert.Equal(3100, bound.GetSendIntervalMilliseconds(Platform.Telegram));
        Assert.Equal(300, bound.GetSendIntervalMilliseconds(Platform.Max));
        Assert.Null(bound.RetentionDays);
    }

    /// <summary>
    /// Удаляет временный каталог теста вместе с файлами SQLite, если он был создан.
    /// </summary>
    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, true);
        }
    }

    /// <summary>
    /// Разбирает тестовый JSON и возвращает копию его корневого элемента.
    /// </summary>
    /// <param name="text">JSON-строка тестового сценария.</param>
    /// <returns>Корневой элемент, доступный после освобождения JSON-документа.</returns>
    private static JsonElement Json(string text)
    {
        using var doc = JsonDocument.Parse(text);

        return doc.RootElement.Clone();
    }
}