using System.Net;
using System.Text.Json;
using MessengerBridge.Configuration;

namespace MessengerBridge.Clients;

/// <summary>
/// Создаёт HTTP-клиенты и читает ответы API с безопасной обработкой ошибок.
/// </summary>
public static class ApiTransport
{
    /// <summary>
    /// Тайм-аут HTTP-запросов к API мессенджеров и проверок подключения в секундах.
    /// </summary>
    public const int RequestTimeoutSeconds = 90;

    /// <summary>
    /// Задержка повтора по умолчанию в секундах при временной неготовности вложения MAX.
    /// </summary>
    private const int _attachmentNotReadyRetrySeconds = 3;

    /// <summary>
    /// Создаёт HTTP-клиент с явной настройкой прокси, проверкой TLS и запретом перенаправлений.
    /// </summary>
    /// <param name="options">Параметры подключения; пустой адрес прокси отключает также системный прокси.</param>
    /// <param name="baseAddress">Базовый адрес API мессенджера.</param>
    /// <returns>HTTP-клиент с тайм-аутом 90 секунд, который должен освободить вызывающий код.</returns>
    public static HttpClient Create(EndpointOptions options, Uri baseAddress)
    {
        HttpClientHandler handler = new()
        {
            AllowAutoRedirect = false,
            // Deliberate: ignore environment/system proxies when ProxyUrl is blank.
            UseProxy = !string.IsNullOrWhiteSpace(options.ProxyUrl)
        };
        if (handler.UseProxy)
        {
            handler.Proxy = new WebProxy(options.ProxyUrl);
        }

        return new HttpClient(handler)
        {
            BaseAddress = baseAddress,
            Timeout = TimeSpan.FromSeconds(RequestTimeoutSeconds)
        };
    }

    /// <summary>
    /// Читает JSON-ответ и преобразует ошибку API в исключение без чувствительных данных.
    /// </summary>
    /// <param name="response">HTTP-ответ, который будет освобождён после чтения.</param>
    /// <param name="ct">Токен отмены операции.</param>
    /// <returns>Копия корневого JSON-элемента, независимая от времени жизни документа.</returns>
    /// <exception cref="ApiException">HTTP-статус указывает на неуспешный ответ; сведения о повторе и миграции извлекаются при наличии.</exception>
    /// <exception cref="JsonException">Успешный ответ не содержит корректного JSON.</exception>
    public static async Task<JsonElement> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        using (response)
        {
            return await ReadInternalAsync(response, ct);
        }
    }

    /// <summary>
    /// Читает JSON-ответ Telegram Bot API (включая HTTP 200 OK с ok=false) и возвращает поле result.
    /// </summary>
    /// <param name="response">HTTP-ответ Telegram, который будет освобождён после чтения.</param>
    /// <param name="ct">Токен отмены операции.</param>
    /// <returns>Копия поля result при успешном ответе ok=true.</returns>
    /// <exception cref="ApiException">HTTP-статус или поле ok указывают на ошибку API; параметры retry_after и migrate_to_chat_id извлекаются независимо от HTTP-статуса.</exception>
    /// <exception cref="JsonException">Ответ не содержит корректного JSON или ожидаемой структуры Telegram.</exception>
    public static async Task<JsonElement> ReadTelegramAsync(HttpResponseMessage response, CancellationToken ct)
    {
        using (response)
        {
            int? headerRetryAfter = ParseRetryAfterHeader(response);
            JsonElement root = await ReadInternalAsync(response, ct, headerRetryAfter);
            if (!root.GetProperty("ok").GetBoolean())
            {
                int status = (root.TryGetProperty("error_code", out JsonElement code)
                    && code.ValueKind == JsonValueKind.Number
                    && code.TryGetInt32(out int errorCode))
                    ? errorCode
                    : (int)HttpStatusCode.InternalServerError;

                throw CreateException(root, status, headerRetryAfter);
            }

            return root.GetProperty("result");
        }
    }

    /// <summary>
    /// Извлекает сведения о повторе, миграции группы и неготовности вложения из JSON-ответа с ошибкой API.
    /// </summary>
    /// <param name="error">Корневой JSON-элемент ответа об ошибке.</param>
    /// <param name="status">Код HTTP-ответа или поле error_code ответа Telegram.</param>
    /// <param name="retryAfterSeconds">Задержка повтора из HTTP-заголовка Retry-After либо null.</param>
    /// <returns>Исключение API без чувствительных данных.</returns>
    public static ApiException CreateException(JsonElement error, int status, int? retryAfterSeconds = null)
    {
        int? seconds = retryAfterSeconds;
        long? migrate = null;
        bool attachmentNotReady = error.Text("code") == "attachment.not.ready";
        if (error.ValueKind == JsonValueKind.Object
            && error.TryGetProperty("parameters", out JsonElement parameters)
            && parameters.ValueKind == JsonValueKind.Object)
        {
            if (parameters.TryGetProperty("retry_after", out JsonElement after)
                && after.ValueKind == JsonValueKind.Number
                && after.TryGetInt32(out int retryValue))
            {
                seconds = retryValue;
            }

            if (parameters.TryGetProperty("migrate_to_chat_id", out JsonElement id)
                && id.ValueKind == JsonValueKind.Number
                && id.TryGetInt64(out long chatId))
            {
                migrate = chatId;
            }
        }

        return new ApiException(attachmentNotReady ? (int)HttpStatusCode.ServiceUnavailable : status,
            attachmentNotReady ? seconds ?? _attachmentNotReadyRetrySeconds : seconds, migrate);
    }

    /// <summary>
    /// Читает тело HTTP-ответа, обрабатывает коды ошибок HTTP и возвращает клонированный корневой JSON.
    /// </summary>
    private static async Task<JsonElement> ReadInternalAsync(HttpResponseMessage response, CancellationToken ct,
        int? precomputedRetryAfter = null)
    {
        string json = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            int? seconds = precomputedRetryAfter ?? ParseRetryAfterHeader(response);
            JsonElement? parsed = null;
            try
            {
                using var error = JsonDocument.Parse(json);
                parsed = error.RootElement.Clone();
            }
            catch (JsonException)
            {
            }

            throw (parsed is { } errorRoot)
                ? CreateException(errorRoot, (int)response.StatusCode, seconds)
                : new ApiException((int)response.StatusCode, seconds);
        }

        using var doc = JsonDocument.Parse(json);

        return doc.RootElement.Clone();
    }

    /// <summary>
    /// Извлекает задержку повтора из HTTP-заголовка Retry-After в секундах.
    /// </summary>
    private static int? ParseRetryAfterHeader(HttpResponseMessage response)
    {
        double? retry = response.Headers.RetryAfter?.Delta?.TotalSeconds;
        if (retry is null && response.Headers.RetryAfter?.Date is { } date)
        {
            retry = Math.Max(0, (date - DateTimeOffset.UtcNow).TotalSeconds);
        }

        return (retry is { } value) ? (int)Math.Ceiling(Math.Min(value, int.MaxValue)) : null;
    }
}