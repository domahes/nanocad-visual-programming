using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Graph.Core;

/// <summary>Portable request data and offline result. No adapter, executable or credentials.</summary>
[JsonConverter(typeof(ManualNodeSettingsConverter))]
public sealed record ManualNodeSettings(
    string Prompt = "",
    string ServerId = "",
    string ToolName = "",
    string ArgumentsJson = "{}",
    int TimeoutMs = 3000,
    string? PinnedValue = null,
    DateTimeOffset? PinnedAt = null,
    string? Source = null,
    string? PinnedRequest = null,
    bool ManualOnly = true)
{
    public static bool IsManual(string type) => type is "AiPromptNode" or "McpToolNode";

    public static ManualNodeSettings Parse(JsonElement element, string type, string id)
    {
        var settings = ManualNodeSettingsConverter.ReadSettings(element, id);
        settings.Validate(type, id);
        return settings;
    }

    public void Validate(string type, string id)
    {
        if (!IsManual(type))
            throw new GraphException("Параметры ручного запуска недоступны этому узлу.", "invalid_manual_node", id);
        ValidateFields(id);
        if (type == "AiPromptNode" && (ServerId.Length != 0 || ToolName.Length != 0 || ArgumentsJson != "{}") ||
            type == "McpToolNode" && Prompt.Length != 0)
            throw new GraphException("Настройки не соответствуют типу ручного узла.", "invalid_manual_node", id);
    }

    internal void ValidateFields(string? id)
    {
        if (!ManualOnly)
            throw new GraphException("Внешний узел допускает только ручной запуск.", "manual_only", id);
        if (TimeoutMs is < 1 or > 120000)
            throw new GraphException("Тайм-аут должен быть от 1 до 120000 мс.", "invalid_timeout", id);
        if (Prompt == null || ToolName == null || ServerId == null || ArgumentsJson == null ||
            ServerId.Length > 128 || ToolName.Length > 128 || Source?.Length > 256)
            throw new GraphException("Недопустимые настройки внешнего узла.", "invalid_manual_node", id);
        if (PinnedValue == null
            ? PinnedAt != null || Source != null || PinnedRequest != null
            : PinnedAt == null || string.IsNullOrWhiteSpace(Source) || string.IsNullOrWhiteSpace(PinnedValue))
            throw new GraphException("Для фиксации нужны ответ, источник и время.", "invalid_pin", id);
        if (PinnedRequest != null && (PinnedRequest.Length != 64 || !Regex.IsMatch(PinnedRequest, @"\A[0-9A-F]{64}\z")))
            throw new GraphException("Недопустимая метка запроса.", "invalid_pin", id);

        CheckText(ServerId, id);
        CheckText(ToolName, id);
        CheckText(Prompt, id);
        if (Source != null) CheckText(Source, id);
        CheckPayload(ArgumentsJson, id, requireObject: true);
        if (PinnedValue != null) CheckPayload(PinnedValue, id, requireObject: false);
    }

    // Only persisted data is visible to the evaluator. Editing a request keeps
    // the previous answer usable offline until the user explicitly refreshes it.
    public string ReadPinned(string type, string id)
    {
        Validate(type, id);
        if (PinnedValue != null) return PinnedValue;
        throw type == "AiPromptNode"
            ? new GraphException("Нет ответа AI. Подключите адаптер и запустите узел вручную.", "adapter_not_configured", id)
            : new GraphException("Запустите MCP-узел вручную, чтобы зафиксировать ответ.", "manual_run_required", id);
    }

    public bool IsStale(string type) => PinnedValue == null || RequestKey(type) != PinnedRequest;

    public ManualNodeSettings Unpin() =>
        this with { PinnedValue = null, PinnedAt = null, PinnedRequest = null, Source = null };

    internal ManualNodeSettings Pin(string type, string id, string value, string source)
    {
        var updated = this with
        {
            PinnedValue = value, PinnedAt = DateTimeOffset.UtcNow, Source = source, PinnedRequest = RequestKey(type)
        };
        updated.Validate(type, id);
        return updated;
    }

    private string RequestKey(string type) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new[] { type, Prompt, ServerId, ToolName, ArgumentsJson })));

    // The host owns credentials. Reject common leaks in user text and nested
    // JSON (including escaped names) before sending a request or storing a pin.
    private const string SensitiveName =
        @"(?:api[_-]?key|access[_-]?key|authorization|password|passwd|(?:access|refresh|id|auth|api)?[_-]?token|(?:client[_-]?)?secret|private[_-]?key|cookie)";
    private static readonly Regex SecretField = new("^" + SensitiveName + "$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SecretText = new(
        @"\b" + SensitiveName + @"[""']?\s*[:=]|\bBearer\s+\S+|\b(?:sk-|ghp_|github_pat_|xox[baprs]-)[A-Za-z0-9_-]{6,}|-----BEGIN [^-\r\n]*PRIVATE KEY-----",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static GraphException Secret(string? id) =>
        new("Обнаружены признаки ключа или секрета. Настройте авторизацию вне графа.", "sensitive_data", id);

    private static void CheckText(string text, string? id)
    {
        if (Encoding.UTF8.GetByteCount(text) > 65536)
            throw new GraphException("Превышен предел 64 КиБ для одного запроса или ответа.", "manual_value_too_large", id);
        if (SecretText.IsMatch(text)) throw Secret(id);
    }

    private static void CheckPayload(string text, string? id, bool requireObject)
    {
        CheckText(text, id);
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (requireObject && doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new GraphException("Аргументы инструмента должны быть объектом JSON.", "invalid_arguments", id);
            Inspect(doc.RootElement);
        }
        catch (JsonException)
        {
            if (requireObject)
                throw new GraphException("Неверный JSON аргументов инструмента.", "invalid_arguments", id);
        }

        void Inspect(JsonElement item)
        {
            switch (item.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var field in item.EnumerateObject())
                    {
                        if (SecretField.IsMatch(field.Name)) throw Secret(id);
                        Inspect(field.Value);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var child in item.EnumerateArray()) Inspect(child);
                    break;
                case JsonValueKind.String:
                    CheckText(item.GetString()!, id);
                    break;
            }
        }
    }
}

/// <summary>The same closed, camelCase schema is used in graph JSON and NVP files.</summary>
public sealed class ManualNodeSettingsConverter : JsonConverter<ManualNodeSettings>
{
    public override ManualNodeSettings Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        var value = ReadSettings(doc.RootElement, null);
        value.ValidateFields(null);
        return value;
    }

    internal static ManualNodeSettings ReadSettings(JsonElement element, string? id)
    {
        GraphException Invalid() => new("Неизвестное, повторное или неверное поле manual.", "invalid_manual_node", id);
        if (element.ValueKind != JsonValueKind.Object) throw Invalid();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var value = new ManualNodeSettings();
        foreach (var field in element.EnumerateObject())
        {
            if (!seen.Add(field.Name)) throw Invalid();
            var v = field.Value;
            string Text() => v.ValueKind == JsonValueKind.String ? v.GetString()! : throw Invalid();
            value = field.Name switch
            {
                "prompt" => value with { Prompt = Text() },
                "serverId" => value with { ServerId = Text() },
                "toolName" => value with { ToolName = Text() },
                "argumentsJson" => value with { ArgumentsJson = Text() },
                "timeoutMs" when v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) => value with { TimeoutMs = n },
                "manualOnly" when v.ValueKind is JsonValueKind.True or JsonValueKind.False => value with { ManualOnly = v.GetBoolean() },
                "pinnedValue" => value with { PinnedValue = Text() },
                "pinnedAt" when v.ValueKind == JsonValueKind.String && v.TryGetDateTimeOffset(out var date) => value with { PinnedAt = date },
                "source" => value with { Source = Text() },
                "pinnedRequest" => value with { PinnedRequest = Text() },
                _ => throw Invalid()
            };
        }
        return value;
    }

    public override void Write(Utf8JsonWriter writer, ManualNodeSettings value, JsonSerializerOptions options)
    {
        value.ValidateFields(null);
        writer.WriteStartObject();
        writer.WriteBoolean("manualOnly", true);
        writer.WriteNumber("timeoutMs", value.TimeoutMs);
        if (value.Prompt.Length != 0) writer.WriteString("prompt", value.Prompt);
        if (value.ServerId.Length != 0) writer.WriteString("serverId", value.ServerId);
        if (value.ToolName.Length != 0) writer.WriteString("toolName", value.ToolName);
        if (value.ArgumentsJson != "{}") writer.WriteString("argumentsJson", value.ArgumentsJson);
        if (value.PinnedValue != null)
        {
            writer.WriteString("pinnedValue", value.PinnedValue);
            writer.WriteString("pinnedAt", value.PinnedAt!.Value);
            writer.WriteString("source", value.Source);
            if (value.PinnedRequest != null) writer.WriteString("pinnedRequest", value.PinnedRequest);
        }
        writer.WriteEndObject();
    }
}
