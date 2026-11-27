namespace MessengerBridge.Clients;

/// <summary>
/// Формирует безопасные описания ошибок и задержки повторных попыток.
/// </summary>
public static class SafeError
{
    /// <summary>
    /// Максимальная экспоненциальная задержка между попытками в секундах.
    /// </summary>
    private const double _maxBackoffSeconds = 300;

    /// <summary>
    /// Основание степени для экспоненциальной задержки повтора.
    /// </summary>
    private const double _backoffBase = 2;

    /// <summary>
    /// Максимальный показатель степени экспоненциальной задержки.
    /// </summary>
    private const int _maxBackoffExponent = 8;

    /// <summary>
    /// Описывает ошибку без URL запросов, токенов и содержимого сообщений.
    /// </summary>
    /// <param name="exception">Ошибка, которую нужно записать в журнал или очередь.</param>
    /// <returns>Безопасное краткое описание ошибки.</returns>
    public static string Describe(Exception exception) => exception switch
    {
        ApiException api when api.MigratedChatId is { } id =>
            $"Ошибка API: {api.Status}; группа Telegram преобразована в супергруппу, задайте ChatId={id} (см. README)",
        ApiException api => $"Ошибка API: {api.Status}",
        ConfigurationException config => config.Message,
        AttachmentException attachment => attachment.Message,
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } =>
            "Ошибка проверки TLS; проверьте цепочку сертификатов (для MAX см. README)",
        HttpRequestException http => $"Ошибка сети: {http.HttpRequestError}",
        OperationCanceledException => "Время ожидания запроса истекло или запрос был отменён",
        System.Text.Json.JsonException => "Неожиданный JSON-ответ API",
        _ => $"Ошибка: {exception.GetType().Name}"
    };

    /// <summary>
    /// Вычисляет экспоненциальную задержку со случайной добавкой и учётом требования сервера.
    /// </summary>
    /// <param name="attempts">Номер неудачной попытки, начиная с 1.</param>
    /// <param name="retryAfter">Минимальная задержка сервера в секундах либо null.</param>
    /// <returns>Максимум из задержки сервера и экспоненциальной задержки со случайной добавкой менее секунды.</returns>
    /// <remarks>Экспоненциальная составляющая ограничивается показателем 8, то есть 256 секундами; требование сервера может быть больше.</remarks>
    public static TimeSpan Backoff(int attempts, int? retryAfter = null) =>
        TimeSpan.FromSeconds(Math.Max(retryAfter ?? 0,
            Math.Min(_maxBackoffSeconds, Math.Pow(_backoffBase, Math.Min(attempts, _maxBackoffExponent)))
                + Random.Shared.NextDouble()));
}