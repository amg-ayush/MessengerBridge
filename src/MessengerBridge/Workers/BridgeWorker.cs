using MessengerBridge.Clients;
using MessengerBridge.Configuration;
using MessengerBridge.Persistence;

namespace MessengerBridge.Workers;

/// <summary>
/// Параллельно получает сообщения двух мессенджеров и отправляет сохранённые части в противоположные чаты.
/// </summary>
/// <param name="telegram">Клиент Telegram.</param>
/// <param name="max">Клиент MAX.</param>
/// <param name="store">Общее хранилище курсоров и очереди.</param>
/// <param name="options">Настройки чатов, начального marker и частоты отправки.</param>
/// <param name="logger">Журнал событий без содержимого переписки.</param>
/// <param name="lifetime">Управление остановкой приложения при неисправимой ошибке.</param>
public sealed partial class BridgeWorker(TelegramClient telegram, MaxClient max, BridgeStore store,
    BridgeOptions options, ILogger<BridgeWorker> logger, IHostApplicationLifetime lifetime) : BackgroundService
{
    /// <summary>
    /// Код завершения процесса при неисправимой ошибке конфигурации.
    /// </summary>
    private const int _failureExitCode = 1;

    /// <summary>
    /// Пауза между итерациями опроса обновлений в миллисекундах.
    /// </summary>
    private const int _pollDelayMilliseconds = 500;

    /// <summary>
    /// Пауза ожидания при пустой очереди отправки в миллисекундах.
    /// </summary>
    private const int _emptyQueueDelayMilliseconds = 500;

    /// <summary>
    /// Максимальный шаг ожидания до времени следующей попытки в миллисекундах.
    /// </summary>
    private const int _maxRetryWaitSliceMilliseconds = 1000;

    /// <summary>
    /// Интервал периодической очистки и уплотнения базы данных в часах.
    /// </summary>
    private const int _cleanupIntervalHours = 6;

    /// <summary>
    /// Запускает два цикла приёма и два независимых цикла отправки до остановки приложения.
    /// </summary>
    /// <param name="stoppingToken">Токен остановки фонового сервиса.</param>
    /// <returns>Задача, завершающаяся после остановки всех циклов.</returns>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.WhenAll(
                ReceiveAsync(telegram, options.Max.ChatId, stoppingToken),
                ReceiveAsync(max, options.Telegram.ChatId, stoppingToken),
                RelayAsync(Platform.Telegram, max, stoppingToken),
                RelayAsync(Platform.Max, telegram, stoppingToken),
                MaintainStoreAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogCritical("Bridge stopped: {Reason}", SafeError.Describe(ex));
            Environment.ExitCode = _failureExitCode;
            lifetime.StopApplication();
        }
    }

    /// <summary>
    /// Записывает безопасную причину неисправимой ошибки и запрашивает остановку с кодом 1.
    /// </summary>
    /// <param name="platform">Платформа, при обработке которой возникла ошибка.</param>
    /// <param name="ex">Причина остановки.</param>
    private void StopForConfiguration(Platform platform, Exception ex)
    {
        logger.LogCritical("{Platform}: {Reason}. Fix configuration and restart.",
            platform, SafeError.Describe(ex));
        Environment.ExitCode = _failureExitCode;
        lifetime.StopApplication();
    }

    /// <summary>
    /// Проверяет подключение, получает события и сохраняет их вместе с курсором, повторяя временные ошибки.
    /// </summary>
    /// <param name="client">Клиент исходной платформы.</param>
    /// <param name="destinationChatId">Идентификатор целевого группового чата.</param>
    /// <param name="ct">Токен остановки цикла приёма.</param>
    /// <returns>Задача цикла приёма до отмены или неисправимой ошибки.</returns>
    private async Task ReceiveAsync(IMessengerClient client, long destinationChatId, CancellationToken ct)
    {
        var verified = false;
        int failures = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!verified)
                {
                    await client.VerifyAsync(ct);
                    verified = true;
                    LogPollingChecksPassed(logger, client.Platform);
                }

                long? cursor = await store.GetCursorAsync(client.Platform, ct);
                if (client.Platform == Platform.Max)
                {
                    cursor ??= options.InitialMaxMarker;
                }

                PollBatch batch = await client.PollAsync(cursor, ct);
                if (client.Platform == Platform.Max && batch.NextCursor is null && batch.Messages.Count > 0)
                {
                    throw new System.Text.Json.JsonException("MAX не вернул маркер продолжения чтения событий.");
                }

                int count = await store.SaveBatchAsync(client.Platform, destinationChatId, batch, ct);
                failures = 0;
                if (count > 0)
                {
                    LogQueuedMessages(logger, client.Platform, count);
                }
                // Prevent busy polling if the API returns immediately (including filtered bot events).
                await Task.Delay(TimeSpan.FromMilliseconds(_pollDelayMilliseconds), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is ConfigurationException or ApiException { Transient: false })
            {
                StopForConfiguration(client.Platform, ex);

                return;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or
                ApiException or System.Text.Json.JsonException)
            {
                TimeSpan delay = SafeError.Backoff(++failures, (ex as ApiException)?.RetryAfterSeconds);
                logger.LogWarning("{Platform} polling: {Reason}; retry in {Seconds:F0}s.",
                    client.Platform, SafeError.Describe(ex), delay.TotalSeconds);
                await Task.Delay(delay, ct);
            }
            catch (Exception ex)
            {
                StopForConfiguration(client.Platform, ex);

                return;
            }
        }
    }

    /// <summary>
    /// Последовательно доставляет очередь одного направления с учётом повторов и ограничения частоты.
    /// </summary>
    /// <param name="source">Платформа, из которой получено сообщение.</param>
    /// <param name="destination">Клиент целевого мессенджера.</param>
    /// <param name="ct">Токен остановки цикла отправки.</param>
    /// <returns>Задача цикла отправки до отмены или неисправимой ошибки.</returns>
    /// <remarks>Ошибка записи результата в SQLite после успешной отправки останавливает цикл, чтобы избежать немедленной повторной отправки.</remarks>
    private async Task RelayAsync(Platform source, IMessengerClient destination, CancellationToken ct)
    {
        int sendIntervalMilliseconds = options.GetSendIntervalMilliseconds(destination.Platform);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                OutboxItem? item = await store.GetNextAsync(source, ct);
                if (item is null)
                {
                    await Task.Delay(_emptyQueueDelayMilliseconds, ct);
                    continue;
                }

                long wait = item.NextAttemptAt - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (wait > 0)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(wait, _maxRetryWaitSliceMilliseconds)), ct);
                    continue;
                }

                string targetId;
                try
                {
                    if (item.Attachment is { } attachment)
                    {
                        IMessengerClient sourceClient = (source == Platform.Telegram) ? telegram : max;
                        MessageAttachment prepared = await destination.PrepareAttachmentAsync(attachment, sourceClient, ct);
                        if (prepared != attachment)
                        {
                            await store.SetAttachmentAsync(item.Id, prepared, ct);
                        }

                        targetId = await destination.SendAttachmentAsync(item.DestinationChatId, item.Text, prepared, sourceClient, ct);
                    }
                    else
                    {
                        targetId = await destination.SendAsync(item.DestinationChatId, item.Text, ct);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or
                    ApiException or AttachmentException or System.Text.Json.JsonException)
                {
                    bool permanent = ex is AttachmentException or ApiException { Transient: false };
                    TimeSpan delay = SafeError.Backoff(item.Attempts + 1, (ex as ApiException)?.RetryAfterSeconds);
                    await store.MarkErrorAsync(item.Id, SafeError.Describe(ex), delay, permanent, ct);
                    logger.LogWarning("{Source} -> {Target}, queue #{Id}: {Reason}; {Action}.",
                        source, destination.Platform, item.Id, SafeError.Describe(ex),
                        permanent ? "saved as failed; use --retry-failed after fixing" : "retry scheduled");
                    // Respect rate limits even for messages that fail permanently.
                    await Task.Delay(sendIntervalMilliseconds, ct);
                    continue;
                }
                // A DB failure after a successful send must stop this sender, not trigger immediate resend.
                await store.MarkSentAsync(item.Id, targetId, ct);
                LogDeliveredQueuePart(logger, source, destination.Platform, item.Id);
                await Task.Delay(sendIntervalMilliseconds, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            StopForConfiguration(destination.Platform, ex);
        }
    }

    /// <summary>
    /// Периодически удаляет устаревшие доставленные записи очереди и уплотняет SQLite при включённом RetentionDays.
    /// </summary>
    /// <param name="ct">Токен остановки сервиса.</param>
    /// <returns>Задача обслуживания базы данных до отмены работы моста.</returns>
    private async Task MaintainStoreAsync(CancellationToken ct)
    {
        if (options.RetentionDays is not { } retentionDays)
        {
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                int deleted = await store.CleanupAsync(retentionDays, ct: ct);
                if (deleted > 0)
                {
                    LogDatabaseCompacted(logger, deleted);
                }

                await Task.Delay(TimeSpan.FromHours(_cleanupIntervalHours), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning("Database cleanup failed: {Reason}.", SafeError.Describe(ex));
                await Task.Delay(TimeSpan.FromHours(_cleanupIntervalHours), ct);
            }
        }
    }

    /// <summary>
    /// Записывает событие успешной проверки подключения и прав бота для платформы.
    /// </summary>
    [LoggerMessage(Level = LogLevel.Information, Message = "{Platform}: bot, group and polling checks passed.")]
    private static partial void LogPollingChecksPassed(ILogger logger, Platform platform);

    /// <summary>
    /// Записывает число частей сообщений, поставленных в очередь после опроса платформы.
    /// </summary>
    [LoggerMessage(Level = LogLevel.Information, Message = "{Platform}: queued {Count} message part(s).")]
    private static partial void LogQueuedMessages(ILogger logger, Platform platform, int count);

    /// <summary>
    /// Записывает факт доставки одной части сообщения из очереди.
    /// </summary>
    [LoggerMessage(Level = LogLevel.Information, Message = "{Source} -> {Target}: delivered queue #{Id}.")]
    private static partial void LogDeliveredQueuePart(ILogger logger, Platform source, Platform target, long id);

    /// <summary>
    /// Записывает число удалённых устаревших записей после уплотнения SQLite.
    /// </summary>
    [LoggerMessage(Level = LogLevel.Information, Message = "Database compacted: removed {Count} delivered queue part(s).")]
    private static partial void LogDatabaseCompacted(ILogger logger, int count);
}