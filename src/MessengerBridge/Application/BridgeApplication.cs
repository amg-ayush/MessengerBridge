using MessengerBridge.Clients;
using MessengerBridge.Configuration;
using MessengerBridge.Persistence;

namespace MessengerBridge.Application;

/// <summary>
/// Запускает мост или выполняет выбранную команду обслуживания.
/// </summary>
public static class BridgeApplication
{
    private const string _checkMode = "--check";
    private const string _statusMode = "--status";
    private const string _retryFailedMode = "--retry-failed";

    /// <summary>
    /// Код успешного завершения процесса.
    /// </summary>
    private const int _exitSuccess = 0;

    /// <summary>
    /// Код завершения при ошибке запуска или выполнения.
    /// </summary>
    private const int _exitFailure = 1;

    /// <summary>
    /// Код завершения при неверных аргументах командной строки.
    /// </summary>
    private const int _exitUsageError = 2;

    /// <summary>
    /// Проверяет аргументы, открывает блокировку базы и выполняет выбранный режим.
    /// </summary>
    /// <param name="args">Аргументы командной строки.</param>
    /// <returns>Код завершения процесса.</returns>
    public static async Task<int> Run(string[] args)
    {
        try
        {
            if (args is not ([] or [_checkMode or _statusMode or _retryFailedMode]))
            {
                Console.Error.WriteLine($"Использование: MessengerBridge [{_checkMode} | {_statusMode} | {_retryFailedMode}]");

                return _exitUsageError;
            }

            string? mode = args.FirstOrDefault();
            bool requireTokens = mode is not (_statusMode or _retryFailedMode);
            (HostApplicationBuilder builder, BridgeOptions options) = BridgeHostFactory.CreateBuilder(requireTokens);
            await using FileStream instanceLock = OpenDatabaseLock(options.DatabasePath);
            using IHost host = BridgeHostFactory.Build(builder, options);

            return await RunMode(mode, host, options);
        }
        catch (Exception ex)
        {
            // Полный текст HTTP-ошибки может содержать токен Telegram.
            Console.Error.WriteLine((ex is InvalidOperationException) ? ex.Message : SafeError.Describe(ex));
            if (ex is IOException)
            {
                Console.Error.WriteLine("Проверьте путь к базе данных и убедитесь, что другой экземпляр моста не запущен.");
            }

            return _exitFailure;
        }
    }

    private static FileStream OpenDatabaseLock(string databasePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);

        return new FileStream(databasePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private static async Task<int> RunMode(string? mode, IHost host, BridgeOptions options)
    {
        if (mode == _checkMode)
        {
            await VerifyConnections(host.Services);

            return _exitSuccess;
        }

        BridgeStore store = host.Services.GetRequiredService<BridgeStore>();
        if (mode == _retryFailedMode)
        {
            int count = await store.RetryFailed(options.Telegram.ChatId, options.Max.ChatId);
            Console.WriteLine($"Частей сообщений возвращено в очередь с текущими идентификаторами чатов: {count}.");

            return _exitSuccess;
        }

        if (mode == _statusMode)
        {
            await ShowStatus(store);

            return _exitSuccess;
        }

        Console.WriteLine("MessengerBridge: Telegram <-> MAX. Для остановки нажмите Ctrl+C.");
        Console.WriteLine($"Файл базы данных: {options.DatabasePath}");
        await host.RunAsync();

        return Environment.ExitCode;
    }

    private static async Task VerifyConnections(IServiceProvider services)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(ApiTransport.RequestTimeoutSeconds));
        await services.GetRequiredService<TelegramClient>().Verify(timeout.Token);
        Console.WriteLine("Telegram: проверка пройдена. Подключение, группа и права бота в порядке, активных вебхуков нет.");
        await services.GetRequiredService<MaxClient>().Verify(timeout.Token);
        Console.WriteLine("MAX: проверка пройдена. TLS, группа и права бота в порядке, активных вебхуков нет.");
    }

    private static async Task ShowStatus(BridgeStore store)
    {
        IReadOnlyList<string> status = await store.GetStatus();
        foreach (string line in status)
        {
            Console.WriteLine(line);
        }

        if (status.Count == 0)
        {
            Console.WriteLine("Очередь пуста. Курсоры ещё не сохранены.");
        }
    }
}