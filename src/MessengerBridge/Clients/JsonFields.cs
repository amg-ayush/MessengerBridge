using System.Text.Json;

namespace MessengerBridge.Clients;

/// <summary>
/// Вспомогательные операции чтения текстовых полей и данных автора из JSON API.
/// </summary>
internal static class JsonFields
{
    /// <summary>
    /// Читает строковое поле JSON-объекта без преобразования других типов.
    /// </summary>
    /// <param name="element">Проверяемый JSON-элемент.</param>
    /// <param name="name">Имя строкового поля.</param>
    /// <returns>Строка поля либо null, если объект или строковое поле отсутствуют.</returns>
    public static string? Text(this JsonElement element, string name) =>
        (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out JsonElement value)
            && value.ValueKind == JsonValueKind.String)
            ? value.GetString()
            : null;

    /// <summary>
    /// Проверяет признак бота в JSON-объекте отправителя.
    /// </summary>
    /// <param name="element">JSON-объект отправителя.</param>
    /// <returns>true, только если поле is_bot содержит логическое значение true.</returns>
    public static bool IsBot(this JsonElement element) =>
        element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty("is_bot", out JsonElement value)
            && value.ValueKind == JsonValueKind.True;

    /// <summary>
    /// Читает необязательное 64-разрядное целое число из JSON-объекта.
    /// </summary>
    /// <param name="element">Проверяемый JSON-объект.</param>
    /// <param name="name">Имя числового поля.</param>
    /// <returns>Значение поля либо null, если объект или целое число отсутствуют.</returns>
    public static long? Number(this JsonElement element, string name) =>
        (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out JsonElement value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt64(out long number))
            ? number
            : null;

    /// <summary>
    /// Читает необязательный логический флаг из JSON-объекта.
    /// </summary>
    /// <param name="element">Проверяемый JSON-объект.</param>
    /// <param name="name">Имя логического поля.</param>
    /// <returns>Значение флага либо null.</returns>
    public static bool? Flag(this JsonElement element, string name) =>
        (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out JsonElement value)
            && value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            ? value.GetBoolean()
            : null;

    /// <summary>
    /// Извлекает имя автора из поля name либо объединяет first_name и last_name.
    /// </summary>
    /// <param name="element">JSON-объект отправителя.</param>
    /// <returns>Имя автора; пустая строка, если подходящие поля отсутствуют.</returns>
    public static string Author(this JsonElement element) => (element.ValueKind != JsonValueKind.Object)
        ? ""
        : element.Text("name")
            ?? string.Join(" ", new[] { element.Text("first_name"), element.Text("last_name") }
                .Where(x => !string.IsNullOrWhiteSpace(x)));

    /// <summary>
    /// Извлекает отображаемое имя пользователя, группы или канала из объекта JSON.
    /// </summary>
    /// <param name="element">JSON-объект пользователя или чата.</param>
    /// <returns>Название чата, имя пользователя или @username; пустая строка при отсутствии данных.</returns>
    public static string ChatName(this JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return "";
        }

        string? title = element.Text("title");
        if (!string.IsNullOrWhiteSpace(title))
        {
            return title.Trim();
        }

        string author = element.Author();
        if (!string.IsNullOrWhiteSpace(author))
        {
            return author.Trim();
        }

        string? username = element.Text("username");
        return (!string.IsNullOrWhiteSpace(username)) ? "@" + username.Trim() : "";
    }
}