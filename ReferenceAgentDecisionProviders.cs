using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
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
            return (new OpenAiCompatibleDecisionProvider(config.Llm, config.Prompt, jsonOptions), fallback);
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
    private sealed record PriceCard(double InputUsdPer1M, double CachedInputUsdPer1M, double OutputUsdPer1M);

    private readonly ReferenceAgentLlmConfig _config;
    private readonly ReferenceAgentPromptConfig _promptConfig;
    private readonly HttpClient _httpClient;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly bool _disposeClient;
    private readonly string? _apiKey;

    public OpenAiCompatibleDecisionProvider(
        ReferenceAgentLlmConfig config,
        ReferenceAgentPromptConfig? promptConfig = null,
        JsonSerializerOptions? jsonOptions = null,
        HttpClient? httpClient = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _promptConfig = promptConfig ?? new ReferenceAgentPromptConfig();
        _jsonOptions = jsonOptions ?? ReferenceJson.Options;
        _apiKey = string.IsNullOrWhiteSpace(config.ApiKey)
            ? null
            : config.ApiKey.Trim();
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

            var hasDefaultModel = !string.IsNullOrWhiteSpace(_config.Model);
            var hasTemplateModels =
                !string.IsNullOrWhiteSpace(_config.ModelVoting)
                || !string.IsNullOrWhiteSpace(_config.ModelNightActions)
                || !string.IsNullOrWhiteSpace(_config.ModelChat)
                || !string.IsNullOrWhiteSpace(_config.ModelGeneral);
            if (!hasDefaultModel && !hasTemplateModels)
            {
                return "llm.model is empty.";
            }

            if (string.IsNullOrWhiteSpace(_apiKey))
            {
                return "llm.apiKey is empty.";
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

        var prompt = ReferenceAgentPromptPack.Build(context, _promptConfig);
        var model = ResolveModel(prompt.TemplateId);
        if (string.IsNullOrWhiteSpace(model))
        {
            throw new InvalidOperationException($"No model configured for template '{prompt.TemplateId}'.");
        }

        var endpoint = BuildCompletionsUri(_config.BaseUrl);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        var promptCacheKey = BuildPromptCacheKey(prompt.TemplateId, model);
        var body = new JsonObject
        {
            ["model"] = model,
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
        if (!string.IsNullOrWhiteSpace(promptCacheKey))
        {
            body["prompt_cache_key"] = promptCacheKey;
        }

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

        using var responseDoc = JsonDocument.Parse(payload);
        var root = responseDoc.RootElement;
        var content = ExtractCompletionContent(root);
        var decision = ReferenceAgentDecisionContract.ParseStrict(
            content,
            Name,
            prompt.Version,
            prompt.TemplateId);
        var usage = BuildLlmUsage(root, model, promptCacheKey);
        return decision with { LlmUsage = usage };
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

    private string ResolveModel(string templateId)
    {
        var overrideModel = templateId switch
        {
            "Voting" => _config.ModelVoting,
            "NightActions" => _config.ModelNightActions,
            "Chat" => _config.ModelChat,
            _ => _config.ModelGeneral
        };

        var model = string.IsNullOrWhiteSpace(overrideModel)
            ? _config.Model
            : overrideModel;
        return model?.Trim() ?? string.Empty;
    }

    private string? BuildPromptCacheKey(string templateId, string model)
    {
        if (!_config.PromptCachingEnabled)
        {
            return null;
        }

        var prefix = string.IsNullOrWhiteSpace(_config.PromptCacheKeyPrefix)
            ? "mafia-agent"
            : _config.PromptCacheKeyPrefix;
        var safePrefix = SanitizeCacheToken(prefix, 60);
        var safeVersion = SanitizeCacheToken(ReferenceAgentPromptPack.PromptVersion, 32);
        var safeTemplate = SanitizeCacheToken(templateId, 32);
        var safeModel = SanitizeCacheToken(model, 48);
        return $"{safePrefix}:{safeVersion}:{safeTemplate}:{safeModel}";
    }

    private static string SanitizeCacheToken(string value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "na";
        }

        var builder = new StringBuilder(value.Length);
        foreach (var ch in value.Trim())
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' or ':')
            {
                builder.Append(char.ToLowerInvariant(ch));
                continue;
            }

            if (char.IsWhiteSpace(ch) || ch is '/')
            {
                builder.Append('-');
            }
        }

        if (builder.Length == 0)
        {
            return "na";
        }

        if (builder.Length > maxLength)
        {
            return builder.ToString(0, maxLength);
        }

        return builder.ToString();
    }

    private ReferenceAgentLlmUsage BuildLlmUsage(JsonElement root, string requestedModel, string? promptCacheKey)
    {
        string? responseModel = null;
        var promptTokens = 0;
        var cachedPromptTokens = 0;
        var completionTokens = 0;
        var totalTokens = 0;

        if (TryReadProperty(root, "model", out var modelElement) && modelElement.ValueKind == JsonValueKind.String)
        {
            responseModel = modelElement.GetString();
        }

        if (TryReadProperty(root, "usage", out var usageElement) && usageElement.ValueKind == JsonValueKind.Object)
        {
            promptTokens = ReadInt32(usageElement, "prompt_tokens");
            completionTokens = ReadInt32(usageElement, "completion_tokens");
            totalTokens = ReadInt32(usageElement, "total_tokens");

            if (TryReadProperty(usageElement, "prompt_tokens_details", out var promptDetails)
                && promptDetails.ValueKind == JsonValueKind.Object)
            {
                cachedPromptTokens = ReadInt32(promptDetails, "cached_tokens");
            }
        }

        if (totalTokens <= 0)
        {
            totalTokens = promptTokens + completionTokens;
        }

        cachedPromptTokens = Math.Clamp(cachedPromptTokens, 0, Math.Max(promptTokens, 0));
        var estimatedCostUsd = EstimateCostUsd(requestedModel, promptTokens, cachedPromptTokens, completionTokens);
        return new ReferenceAgentLlmUsage(
            RequestedModel: requestedModel,
            ResponseModel: responseModel,
            PromptTokens: Math.Max(promptTokens, 0),
            CachedPromptTokens: cachedPromptTokens,
            CompletionTokens: Math.Max(completionTokens, 0),
            TotalTokens: Math.Max(totalTokens, 0),
            PromptCacheKey: promptCacheKey,
            EstimatedCostUsd: estimatedCostUsd);
    }

    private double? EstimateCostUsd(
        string requestedModel,
        int promptTokens,
        int cachedPromptTokens,
        int completionTokens)
    {
        if (promptTokens <= 0 && completionTokens <= 0)
        {
            return null;
        }

        var pricing = ResolvePricing(requestedModel);
        if (pricing is null)
        {
            return null;
        }

        var safePromptTokens = Math.Max(promptTokens, 0);
        var safeCachedTokens = Math.Clamp(cachedPromptTokens, 0, safePromptTokens);
        var safeCompletionTokens = Math.Max(completionTokens, 0);
        var uncachedPromptTokens = safePromptTokens - safeCachedTokens;
        var costUsd = (
            (uncachedPromptTokens * pricing.InputUsdPer1M) +
            (safeCachedTokens * pricing.CachedInputUsdPer1M) +
            (safeCompletionTokens * pricing.OutputUsdPer1M)) / 1_000_000d;
        return Math.Round(costUsd, 8, MidpointRounding.AwayFromZero);
    }

    private PriceCard? ResolvePricing(string requestedModel)
    {
        var cfg = _config.Pricing;
        if (cfg.InputUsdPer1M > 0 || cfg.CachedInputUsdPer1M > 0 || cfg.OutputUsdPer1M > 0)
        {
            return new PriceCard(
                InputUsdPer1M: Math.Max(cfg.InputUsdPer1M, 0d),
                CachedInputUsdPer1M: Math.Max(cfg.CachedInputUsdPer1M, 0d),
                OutputUsdPer1M: Math.Max(cfg.OutputUsdPer1M, 0d));
        }

        var normalized = requestedModel.Trim().ToLowerInvariant();
        if (normalized.StartsWith("gpt-4.1-nano", StringComparison.Ordinal))
        {
            return new PriceCard(InputUsdPer1M: 0.10, CachedInputUsdPer1M: 0.025, OutputUsdPer1M: 0.40);
        }

        if (normalized.StartsWith("gpt-4.1-mini", StringComparison.Ordinal))
        {
            return new PriceCard(InputUsdPer1M: 0.40, CachedInputUsdPer1M: 0.10, OutputUsdPer1M: 1.60);
        }

        return null;
    }

    private static string ExtractCompletionContent(JsonElement root)
    {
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

    private static int ReadInt32(JsonElement source, string propertyName)
    {
        if (!TryReadProperty(source, propertyName, out var value))
        {
            return 0;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => 0
        };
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

    private static string Truncate(string value, int maxLen)
    {
        if (value.Length <= maxLen)
        {
            return value;
        }

        return value[..maxLen];
    }
}
