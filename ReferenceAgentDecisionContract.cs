using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mafia.Server.ReferenceClient;

public static class ReferenceAgentDecisionContract
{
    public static ReferenceAgentDecision ParseStrict(
        string rawContent,
        string provider,
        string promptVersion,
        string promptTemplate)
    {
        var json = ExtractJson(rawContent);
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"LLM output is not valid JSON: {ex.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException("LLM output must be a JSON object.");
            }

            var actionType = RequireString(root, "actionType");
            var reason = RequireString(root, "reason");
            var confidence = RequireDouble(root, "confidence");
            if (confidence is < 0 or > 1)
            {
                throw new InvalidOperationException("Field 'confidence' must be in range [0..1].");
            }

            if (string.Equals(actionType, "Skip", StringComparison.OrdinalIgnoreCase))
            {
                return ReferenceAgentDecision.Skip(
                    provider,
                    reason,
                    confidence,
                    promptVersion,
                    promptTemplate);
            }

            if (string.Equals(actionType, "Chat", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryReadProperty(root, "chat", out var chat) || chat.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidOperationException("Field 'chat' must be object for actionType='Chat'.");
                }

                var channel = RequireString(chat, "channel");
                if (!IsValidChatChannel(channel))
                {
                    throw new InvalidOperationException(
                        "Field 'chat.channel' must be one of: Public, Mafia, Dead.");
                }

                var text = RequireString(chat, "text");
                if (string.IsNullOrWhiteSpace(text))
                {
                    throw new InvalidOperationException("Field 'chat.text' must be non-empty.");
                }

                return ReferenceAgentDecision.Chat(
                    provider,
                    channel,
                    text.Trim(),
                    reason,
                    confidence,
                    promptVersion,
                    promptTemplate);
            }

            if (string.Equals(actionType, "Command", StringComparison.OrdinalIgnoreCase))
            {
                var commandType = RequireString(root, "commandType");
                if (!TryReadProperty(root, "payload", out var payloadElement) || payloadElement.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidOperationException("Field 'payload' must be object for actionType='Command'.");
                }

                var payloadNode = JsonNode.Parse(payloadElement.GetRawText()) ?? new JsonObject();
                return ReferenceAgentDecision.Command(
                    provider,
                    commandType,
                    payloadNode,
                    reason,
                    confidence,
                    promptVersion,
                    promptTemplate);
            }

            throw new InvalidOperationException(
                $"Field 'actionType' must be one of: Command, Chat, Skip. Actual: '{actionType}'.");
        }
    }

    private static bool IsValidChatChannel(string channel)
        => string.Equals(channel, "Public", StringComparison.OrdinalIgnoreCase)
           || string.Equals(channel, "Mafia", StringComparison.OrdinalIgnoreCase)
           || string.Equals(channel, "Dead", StringComparison.OrdinalIgnoreCase);

    private static string RequireString(JsonElement source, string propertyName)
    {
        if (!TryReadProperty(source, propertyName, out var element))
        {
            throw new InvalidOperationException($"Missing required field '{propertyName}'.");
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            throw new InvalidOperationException($"Field '{propertyName}' must be string.");
        }

        var value = element.GetString();
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"Field '{propertyName}' must be non-empty string.");
        }

        return value;
    }

    private static double RequireDouble(JsonElement source, string propertyName)
    {
        if (!TryReadProperty(source, propertyName, out var element))
        {
            throw new InvalidOperationException($"Missing required field '{propertyName}'.");
        }

        return element.ValueKind switch
        {
            JsonValueKind.Number when element.TryGetDouble(out var number) => number,
            JsonValueKind.String when double.TryParse(
                element.GetString(),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var parsed) => parsed,
            _ => throw new InvalidOperationException($"Field '{propertyName}' must be number.")
        };
    }

    private static string ExtractJson(string content)
    {
        var trimmed = (content ?? string.Empty).Trim();
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            var lines = trimmed.Split('\n')
                .Where(line => !line.TrimStart().StartsWith("```", StringComparison.Ordinal))
                .ToArray();
            trimmed = string.Join('\n', lines).Trim();
        }

        return trimmed;
    }

    private static bool TryReadProperty(JsonElement source, string propertyName, out JsonElement value)
    {
        if (source.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in source.EnumerateObject())
            {
                if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }
}
