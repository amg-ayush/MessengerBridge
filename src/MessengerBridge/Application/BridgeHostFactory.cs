using MessengerBridge.Clients;
using MessengerBridge.Configuration;
using MessengerBridge.Persistence;
using MessengerBridge.Workers;

namespace MessengerBridge.Application;

/// <summary>
/// Загружает настройки и настраивает хост приложения MessengerBridge.
/// </summary>
public static class BridgeHostFactory
{
    /// <summary>
    /// Создаёт построитель хоста, загружает и проверяет настройки моста.
    /// </summary>
    /// <param name="requireTokens">Признак обязательной проверки токенов ботов.</param>
    /// <returns>Построитель хоста и проверенные настройки моста.</returns>
    public static (HostApplicationBuilder Builder, BridgeOptions Options) CreateBuilder(bool requireTokens)
    {
        // Относительные пути конфигурации и базы отсчитываются от каталога сборки.
        HostApplicationBuilder builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = [],
            ContentRootPath = AppContext.BaseDirectory
        });

        // User Secrets загружаются при локальном запуске в любом окружении.
        builder.Configuration.AddUserSecrets(typeof(BridgeHostFactory).Assembly, optional: true).AddEnvironmentVariables();
        BridgeOptions options = builder.Configuration.GetSection("Bridge").Get<BridgeOptions>() ?? new BridgeOptions();
        options.Validate(requireTokens);
        options.DatabasePath = Path.GetFullPath(options.DatabasePath, AppContext.BaseDirectory);

        return (builder, options);
    }

    /// <summary>
    /// Регистрирует зависимости моста и строит хост.
    /// </summary>
    /// <param name="builder">Построитель хоста с загруженной конфигурацией.</param>
    /// <param name="options">Проверенные настройки моста.</param>
    /// <returns>Хост с настроенным журналом, клиентами и фоновым сервисом.</returns>
    public static IHost Build(HostApplicationBuilder builder, BridgeOptions options)
    {
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(console =>
        {
            console.SingleLine = true;
            console.TimestampFormat = "HH:mm:ss ";
        });
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(_ => new BridgeStore(options.DatabasePath, options.HeaderIcon));

        // Клиенты создаются без журналирования URL, поскольку Telegram включает токен в адрес запроса.
        builder.Services.AddSingleton(_ => new TelegramClient(ApiTransport.Create(options.Telegram,
            new Uri("https://api.telegram.org/")), options));
        builder.Services.AddSingleton(_ => new MaxClient(ApiTransport.Create(options.Max,
            new Uri("https://platform-api2.max.ru/")), options));
        builder.Services.AddHostedService<BridgeWorker>();

        return builder.Build();
    }
}