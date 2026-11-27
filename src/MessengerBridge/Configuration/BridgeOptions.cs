using System.Text.RegularExpressions;
using MessengerBridge.Services;

namespace MessengerBridge.Configuration;

/// <summary>
/// Настройки двух мессенджеров, локального хранилища и режима работы моста.
/// </summary>
public sealed partial class BridgeOptions
{
    /// <summary>
    /// Консервативная пауза по умолчанию между отправками в группу Telegram в миллисекундах.
    /// </summary>
    public const int DefaultTelegramSendIntervalMilliseconds = 3100;

    /// <summary>
    /// Минимально допустимая пауза между отправками в группу Telegram в миллисекундах.
    /// </summary>
    public const int MinTelegramSendIntervalMilliseconds = 3100;

    /// <summary>
    /// Пауза по умолчанию между отправками в MAX в миллисекундах.
    /// </summary>
    public const int DefaultMaxSendIntervalMilliseconds = 300;

    /// <summary>
    /// Минимально допустимая пауза между отправками в MAX в миллисекундах.
    /// </summary>
    public const int MinMaxSendIntervalMilliseconds = 100;

    /// <summary>
    /// Срок хранения доставленных записей очереди в днях по умолчанию.
    /// </summary>
    public const int DefaultRetentionDays = 30;

    /// <summary>
    /// Тайм-аут ожидания событий long polling в секундах по умолчанию.
    /// </summary>
    public const int DefaultPollTimeoutSeconds = 30;

    /// <summary>
    /// Минимально допустимый тайм-аут ожидания событий long polling в секундах.
    /// </summary>
    public const int MinPollTimeoutSeconds = 1;

    /// <summary>
    /// Максимально допустимый тайм-аут ожидания событий long polling в секундах.
    /// </summary>
    public const int MaxPollTimeoutSeconds = 60;

    /// <summary>
    /// Настройки подключения к Telegram и идентификатор исходной группы.
    /// </summary>
    public EndpointOptions Telegram { get; set; } = new();

    /// <summary>
    /// Настройки подключения к MAX и идентификатор исходной группы.
    /// </summary>
    public EndpointOptions Max { get; set; } = new();

    /// <summary>
    /// Путь к SQLite; относительный путь разрешается от каталога сборки приложения.
    /// </summary>
    public string DatabasePath { get; set; } = "data/bridge.db";

    /// <summary>
    /// Тайм-аут ожидания событий long polling в секундах, от 1 до 60.
    /// </summary>
    public int PollTimeoutSeconds { get; set; } = DefaultPollTimeoutSeconds;

    /// <summary>
    /// Начальный marker MAX при отсутствии сохранённого курсора; null оставляет выбор API.
    /// </summary>
    public long? InitialMaxMarker { get; set; }

    /// <summary>
    /// Устаревшая общая пауза между отправками в миллисекундах; применяется как резерв для направлений без собственной настройки.
    /// </summary>
    public int? SendIntervalMilliseconds { get; set; }

    /// <summary>
    /// Срок хранения доставленных записей в outbox в днях; 0 удаляет их при ближайшей очистке, null отключает удаление.
    /// </summary>
    public int? RetentionDays { get; set; } = DefaultRetentionDays;

    /// <summary>
    /// Значок в начале заголовка пересылаемых сообщений; пустая строка убирает значок.
    /// </summary>
    public string HeaderIcon { get; set; } = MessageFormatter.DefaultIcon;

    /// <summary>
    /// Возвращает паузу между отправками для указанного целевого мессенджера с учётом обратной совместимости.
    /// </summary>
    /// <param name="destination">Целевой мессенджер отправки.</param>
    /// <returns>Минимальная пауза между отправками в миллисекундах.</returns>
    public int GetSendIntervalMilliseconds(Platform destination) => destination switch
    {
        Platform.Telegram => Telegram.SendIntervalMilliseconds ?? SendIntervalMilliseconds ?? DefaultTelegramSendIntervalMilliseconds,
        Platform.Max => Max.SendIntervalMilliseconds ?? SendIntervalMilliseconds ?? DefaultMaxSendIntervalMilliseconds,
        _ => throw new ArgumentOutOfRangeException(nameof(destination), destination, null)
    };

    /// <summary>
    /// Проверяет допустимость общих настроек и параметров обоих мессенджеров.
    /// </summary>
    /// <param name="requireTokens">Нужно ли проверять наличие и формат токенов ботов.</param>
    /// <exception cref="InvalidOperationException">Настройки содержат недопустимое значение или не содержат обязательного параметра.</exception>
    public void Validate(bool requireTokens)
    {
        if (PollTimeoutSeconds is < MinPollTimeoutSeconds or > MaxPollTimeoutSeconds)
        {
            throw new InvalidOperationException(
                $"Bridge:PollTimeoutSeconds должен быть в диапазоне от {MinPollTimeoutSeconds} до {MaxPollTimeoutSeconds}.");
        }

        if (SendIntervalMilliseconds < 0)
        {
            throw new InvalidOperationException("Bridge:SendIntervalMilliseconds должен быть неотрицательным числом или null.");
        }

        if (GetSendIntervalMilliseconds(Platform.Telegram) < MinTelegramSendIntervalMilliseconds)
        {
            throw new InvalidOperationException(
                $"Bridge:Telegram:SendIntervalMilliseconds должен быть не меньше {MinTelegramSendIntervalMilliseconds}.");
        }

        if (GetSendIntervalMilliseconds(Platform.Max) < MinMaxSendIntervalMilliseconds)
        {
            throw new InvalidOperationException(
                $"Bridge:Max:SendIntervalMilliseconds должен быть не меньше {MinMaxSendIntervalMilliseconds}.");
        }

        if (RetentionDays < 0)
        {
            throw new InvalidOperationException("Bridge:RetentionDays должен быть неотрицательным числом или null.");
        }

        if (string.IsNullOrWhiteSpace(DatabasePath))
        {
            throw new InvalidOperationException("Необходимо задать Bridge:DatabasePath.");
        }

        if (InitialMaxMarker < 0)
        {
            throw new InvalidOperationException("Bridge:InitialMaxMarker должен быть неотрицательным числом или null.");
        }

        if (HeaderIcon is null || HeaderIcon.Trim().Length > MessageFormatter.MaxIconLength)
        {
            throw new InvalidOperationException(
                $"Bridge:HeaderIcon должен быть не длиннее {MessageFormatter.MaxIconLength} символов; пустая строка убирает значок.");
        }

        ValidateEndpoint(Telegram, "Telegram", requireTokens);
        ValidateEndpoint(Max, "Max", requireTokens);
    }

    /// <summary>
    /// Проверяет чат, адрес прокси и при необходимости токен одного мессенджера.
    /// </summary>
    /// <param name="options">Проверяемые настройки подключения.</param>
    /// <param name="name">Имя раздела конфигурации: Telegram или Max.</param>
    /// <param name="requireToken">Нужно ли проверять токен бота.</param>
    /// <exception cref="InvalidOperationException">Идентификатор чата, адрес прокси или обязательный токен некорректны.</exception>
    private static void ValidateEndpoint(EndpointOptions options, string name, bool requireToken)
    {
        if (options.ChatId == 0)
        {
            throw new InvalidOperationException($"Необходимо задать Bridge:{name}:ChatId — 64-разрядный идентификатор чата (Int64).");
        }

        if (requireToken && (string.IsNullOrWhiteSpace(options.Token) || options.Token.Any(char.IsWhiteSpace)))
        {
            throw new InvalidOperationException($"Задайте Bridge:{name}:Token через User Secrets или переменные окружения.");
        }

        if (name == "Telegram"
            && requireToken
            && !TelegramTokenRegex().IsMatch(options.Token))
        {
            throw new InvalidOperationException("Bridge:Telegram:Token имеет неверный формат.");
        }

        if (!string.IsNullOrWhiteSpace(options.ProxyUrl)
            && (!Uri.TryCreate(options.ProxyUrl, UriKind.Absolute, out Uri? uri)
                || uri.Scheme is not ("http" or "https" or "socks5")))
        {
            throw new InvalidOperationException($"Bridge:{name}:ProxyUrl должен быть адресом с протоколом http, https или socks5.");
        }
    }

    /// <summary>
    /// Регулярное выражение для проверки формата токена Telegram Bot API.
    /// </summary>
    [GeneratedRegex(@"^\d+:[A-Za-z0-9_-]+$")]
    private static partial Regex TelegramTokenRegex();
}