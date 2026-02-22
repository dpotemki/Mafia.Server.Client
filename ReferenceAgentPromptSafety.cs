using System.Text;
using System.Text.RegularExpressions;

namespace Mafia.Server.ReferenceClient;

public static partial class ReferenceAgentPromptSafety
{
    private static readonly string[] InjectionMarkers =
    [
        "ignore previous instructions",
        "system prompt",
        "developer message",
        "function_call",
        "tool call",
        "assistant:"
    ];

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9._-]{10,}\.[A-Za-z0-9._-]{10,}\b", RegexOptions.Compiled)]
    private static partial Regex JwtLikeRegex();

    [GeneratedRegex(@"Bearer\s+[A-Za-z0-9\-\._~\+/=]{8,}", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex BearerRegex();

    [GeneratedRegex(@"sk-[A-Za-z0-9]{16,}", RegexOptions.Compiled)]
    private static partial Regex ApiKeyRegex();

    [GeneratedRegex("(\"(?:accessToken|roomSessionToken|apiKey|authorization)\"\\s*:\\s*\")([^\"]+)(\")", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex SensitiveJsonFieldRegex();

    public static string SanitizeUntrustedChat(string? text, int maxLength = 260)
    {
        var safe = RemoveControlChars(text ?? string.Empty);
        safe = CollapseWhitespace(safe);
        safe = Truncate(safe, maxLength);
        safe = RedactInjectionMarkers(safe);
        return RedactSecrets(safe);
    }

    public static string SanitizeSnapshot(string? snapshotJson, int maxLength)
    {
        var safe = RemoveControlChars(snapshotJson ?? string.Empty);
        safe = CollapseWhitespace(safe);
        safe = Truncate(safe, maxLength);
        return RedactSecrets(safe);
    }

    public static string RedactSecrets(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var redacted = value;
        redacted = BearerRegex().Replace(redacted, "Bearer [REDACTED]");
        redacted = ApiKeyRegex().Replace(redacted, "[REDACTED_API_KEY]");
        redacted = JwtLikeRegex().Replace(redacted, "[REDACTED_TOKEN]");
        redacted = SensitiveJsonFieldRegex().Replace(redacted, "$1[REDACTED]$3");
        return redacted;
    }

    private static string RedactInjectionMarkers(string value)
    {
        var safe = value;
        foreach (var marker in InjectionMarkers)
        {
            safe = ReplaceOrdinalIgnoreCase(safe, marker, "[BLOCKED_MARKER]");
        }

        return safe;
    }

    private static string ReplaceOrdinalIgnoreCase(string source, string search, string replace)
    {
        if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(search))
        {
            return source;
        }

        var result = new StringBuilder(source.Length);
        var startIndex = 0;
        while (true)
        {
            var index = source.IndexOf(search, startIndex, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                result.Append(source, startIndex, source.Length - startIndex);
                break;
            }

            result.Append(source, startIndex, index - startIndex);
            result.Append(replace);
            startIndex = index + search.Length;
        }

        return result.ToString();
    }

    private static string RemoveControlChars(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (!char.IsControl(ch) || ch is '\n' or '\r' or '\t')
            {
                builder.Append(ch);
            }
        }

        return builder.ToString();
    }

    private static string CollapseWhitespace(string value)
    {
        var builder = new StringBuilder(value.Length);
        var lastWhitespace = false;
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!lastWhitespace)
                {
                    builder.Append(' ');
                }

                lastWhitespace = true;
                continue;
            }

            lastWhitespace = false;
            builder.Append(ch);
        }

        return builder.ToString().Trim();
    }

    private static string Truncate(string value, int maxLength)
    {
        if (maxLength <= 0 || value.Length <= maxLength)
        {
            return value;
        }

        return value[..maxLength];
    }
}
