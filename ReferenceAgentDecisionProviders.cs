using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mafia.Server.ReferenceClient;

public interface IReferenceAgentDecisionProvider
{
    string Name { get; }
    bool IsAvailable { get; }
    string? UnavailableReason { get; }

    Task<ReferenceAgentDecision> DecideAsync(
        ReferenceAgentDecisionContext context,
        CancellationToken cancellationToken = default);
}

public static class ReferenceAgentDecisionProviderFactory
{
    public static (IReferenceAgentDecisionProvider Primary, IReferenceAgentDecisionProvider Fallback) Create(
        ReferenceAgentConfig config,
        JsonSerializerOptions? jsonOptions = null)
    {
        var fallback = new RuleBasedDecisionProvider();
        if (config is null)
        {
            return (fallback, fallback);
        }

        var mode = config.DecisionProvider?.Trim();
        if (string.Equals(mode, "llm", StringComparison.OrdinalIgnoreCase))
        {
            return (new OpenAiCompatibleDecisionProvider(config.Llm, jsonOptions), fallback);
        }

        return (fallback, fallback);
    }
}

public sealed class RuleBasedDecisionProvider : IReferenceAgentDecisionProvider
{
    public string Name => "rules";
    public bool IsAvailable => true;
    public string? UnavailableReason => null;

    public Task<ReferenceAgentDecision> DecideAsync(
        ReferenceAgentDecisionContext context,
        CancellationToken cancellationToken = default)
        => Task.FromResult(ReferenceAgentDecision.Skip(Name, "rule-engine-owned"));
}

public sealed class OpenAiCompatibleDecisionProvider : IReferenceAgentDecisionProvider
{
    private readonly ReferenceAgentLlmConfig _config;
    private readonly HttpClient _httpClient;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly bool _disposeClient;
    private readonly string? _apiKey;

    public OpenAiCompatibleDecisionProvider(
        ReferenceAgentLlmConfig config,
        JsonSerializerOptions? jsonOptions = null,
        HttpClient? httpClient = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _jsonOptions = jsonOptions ?? ReferenceJson.Options;
        _apiKey = ResolveApiKey(config.ApiKeyEnv);
        _disposeClient = httpClient is null;
        _httpClient = httpClient ?? new HttpClient();
        _httpClient.Timeout = TimeSpan.FromMilliseconds(Math.Clamp(_config.TimeoutMs, 500, 120_000));
    }

    public string Name => "llm";
    public bool IsAvailable => string.IsNullOrWhiteSpace(UnavailableReason);
    public string? UnavailableReason
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_config.BaseUrl))
            {
                return "llm.baseUrl is empty.";
            }

            if (string.IsNullOrWhiteSpace(_config.Model))
            {
                return "llm.model is empty.";
            }

            if (string.IsNullOrWhiteSpace(_apiKey))
            {
                return $"Environment variable '{_config.ApiKeyEnv}' is missing.";
            }

            return null;
        }
    }

    public async Task<ReferenceAgentDecision> DecideAsync(
        ReferenceAgentDecisionContext context,
        CancellationToken cancellationToken = default)
    {
        if (!IsAvailable)
        {
            throw new InvalidOperationException(UnavailableReason);
        }

        var endpoint = BuildCompletionsUri(_config.BaseUrl);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

        var prompt = ReferenceAgentPromptPack.Build(context);
        var body = new JsonObject
        {
            ["model"] = _config.Model,
            ["temperature"] = _config.Temperature,
            ["max_tokens"] = _config.MaxTokens,
            ["messages"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "system",
                    ["content"] = prompt.SystemPrompt
                },
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = prompt.UserPrompt
                }
            }
        };
        request.Content = JsonContent.Create(body, options: _jsonOptions);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"LLM request failed ({(int)response.StatusCode}): {Truncate(payload, 320)}",
                null,
                response.StatusCode);
        }

        var content = ExtractCompletionContent(payload);
        return ReferenceAgentDecisionContract.ParseStrict(
            content,
            Name,
            prompt.Version,
            prompt.TemplateId);
    }

    private static string BuildCompletionsUri(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri))
        {
            throw new InvalidOperationException($"Invalid llm.baseUrl: {baseUrl}");
        }

        if (uri.AbsolutePath.EndsWith("/v1/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            return uri.ToString();
        }

        var root = uri.ToString().TrimEnd('/');
        return $"{root}/v1/chat/completions";
    }

    private static string? ResolveApiKey(string envName)
    {
        if (string.IsNullOrWhiteSpace(envName))
        {
            return null;
        }

        var source = envName.Trim();
        var fromEnv = Environment.GetEnvironmentVariable(source);
        if (!string.IsNullOrWhiteSpace(fromEnv))
        {
            return fromEnv;
        }

        // Dev-mode compatibility: allow direct key in config when env var is not set.
        if (LooksLikeDirectApiKey(source))
        {
            return source;
        }

        return null;
    }

    private static bool LooksLikeDirectApiKey(string value)
    {
        if (value.StartsWith("sk-", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("rk-", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("AIza", StringComparison.Ordinal))
        {
            return true;
        }

        return value.Length >= 24
               && value.Contains('-', StringComparison.Ordinal)
               && !value.All(ch => char.IsLetterOrDigit(ch) || ch == '_');
    }

    private static string ExtractCompletionContent(string payload)
    {
        using var doc = JsonDocument.Parse(payload);
        var root = doc.RootElement;
        if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
        {
            throw new InvalidOperationException("LLM response has no choices.");
        }

        var message = choices[0].GetProperty("message");
        if (!message.TryGetProperty("content", out var contentElement))
        {
            throw new InvalidOperationException("LLM response has no message.content.");
        }

        if (contentElement.ValueKind == JsonValueKind.String)
        {
            return contentElement.GetString() ?? string.Empty;
        }

        if (contentElement.ValueKind == JsonValueKind.Array)
        {
            var text = contentElement
                .EnumerateArray()
                .Select(item => item.TryGetProperty("text", out var t) ? t.GetString() : null)
                .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
            return text ?? string.Empty;
        }

        throw new InvalidOperationException("Unsupported message.content format.");
    }

    private static string Truncate(string value, int maxLen)
    {
        if (value.Length <= maxLen)
        {
            return value;
        }

        return value[..maxLen];
    }
}
