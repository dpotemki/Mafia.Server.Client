using System.Text.Json.Nodes;

namespace Mafia.Server.ReferenceClient;

public sealed record ReferenceClientAppSettings
{
    public ReferenceClientServerSettings Server { get; init; } = new();
    public ReferenceClientAuthSettings Auth { get; init; } = new();
    public ReferenceClientBotSettings Bot { get; init; } = new();
    public ReferenceClientAiSettings Ai { get; init; } = new();
    public ReferenceClientAdvancedSettings? Advanced { get; init; }
}

public sealed record ReferenceClientServerSettings
{
    public string Url { get; init; } = "https://localhost:7230";
}

public sealed record ReferenceClientAuthSettings
{
    public string Mode { get; init; } = "login";
    public string? User { get; init; } = "alice";
    public string? Password { get; init; } = "alice-pass";
    public string? Token { get; init; }
}

public sealed record ReferenceClientBotSettings
{
    public string Role { get; init; } = "joiner";
    public string DisplayName { get; init; } = "Player";
    public string RoomName { get; init; } = "Reference Room";
    public string? RoomId { get; init; }
    public int PlayersCount { get; init; } = 4;
    public string Preset { get; init; } = "Party";
    public string Style { get; init; } = "balanced";
    public bool AutoReady { get; init; } = true;
    public bool AutoStartIfHost { get; init; } = true;
    public int MaxRuntimeSeconds { get; init; } = 180;
}

public sealed record ReferenceClientAiSettings
{
    public bool Enabled { get; init; } = false;
    public string ApiKey { get; init; } = string.Empty;
    public string Quality { get; init; } = "cheap";
    public string BaseUrl { get; init; } = "https://api.openai.com";
    public int TimeoutMs { get; init; } = 5000;
    public double Temperature { get; init; } = 0.2;
    public int MaxTokens { get; init; } = 300;
}

public sealed record ReferenceClientAdvancedSettings
{
    public JsonNode? RoomRulesOverrides { get; init; }
    public bool? SaveDiagnosticsArtifact { get; init; }
    public string? DiagnosticsDirectory { get; init; }
    public string? ArtifactFilePrefix { get; init; }
    public int? DiagnosticsMaxEntries { get; init; }
    public ReferenceAgentPromptConfig? Prompt { get; init; }
    public ReferenceAgentDecisionPolicyConfig? DecisionPolicy { get; init; }
}

public static class ReferenceClientAppSettingsMapper
{
    public static ReferenceClientConfig ToRuntimeConfig(ReferenceClientAppSettings appSettings)
    {
        ArgumentNullException.ThrowIfNull(appSettings);

        var defaults = new ReferenceClientConfig();
        var defaultAgent = defaults.Agent;
        var advanced = appSettings.Advanced;

        var authMode = NormalizeLower(appSettings.Auth.Mode, "login");
        var accessToken = authMode == "token"
            ? NullIfWhiteSpace(appSettings.Auth.Token)
            : null;

        var userId = CoalesceOrDefault(appSettings.Auth.User, defaults.UserId);
        var password = CoalesceOrDefault(appSettings.Auth.Password, defaults.Password);
        var defaultRoomName = defaults.RoomName ?? "Reference Room";
        var defaultPresetId = defaults.PresetId ?? "Party";

        var roomName = CoalesceOrDefault(appSettings.Bot.RoomName, defaultRoomName);
        var role = NormalizeRole(appSettings.Bot.Role, defaultAgent.Role);
        var style = NormalizeLower(appSettings.Bot.Style, "balanced");
        var aiEnabled = appSettings.Ai.Enabled;

        var prompt = BuildPrompt(defaultAgent.Prompt, style, advanced?.Prompt);
        var llm = BuildLlm(defaultAgent.Llm, appSettings.Ai);
        var decisionPolicy = advanced?.DecisionPolicy ?? defaultAgent.DecisionPolicy;

        var agent = defaultAgent with
        {
            Role = role,
            RoomId = NullIfWhiteSpace(appSettings.Bot.RoomId),
            RoomNameFilter = roomName,
            AutoReady = appSettings.Bot.AutoReady,
            AutoStartIfHost = appSettings.Bot.AutoStartIfHost,
            MaxRuntimeSeconds = Math.Clamp(appSettings.Bot.MaxRuntimeSeconds, 10, 7200),
            DiagnosticsMaxEntries = advanced?.DiagnosticsMaxEntries is int maxEntries
                ? Math.Clamp(maxEntries, 200, 20_000)
                : defaultAgent.DiagnosticsMaxEntries,
            SaveDiagnosticsArtifact = advanced?.SaveDiagnosticsArtifact ?? defaultAgent.SaveDiagnosticsArtifact,
            DiagnosticsDirectory = CoalesceOrDefault(advanced?.DiagnosticsDirectory, defaultAgent.DiagnosticsDirectory),
            ArtifactFilePrefix = CoalesceOrDefault(advanced?.ArtifactFilePrefix, defaultAgent.ArtifactFilePrefix),
            DecisionProvider = aiEnabled ? "Llm" : "Rules",
            Prompt = prompt,
            Llm = llm,
            DecisionPolicy = decisionPolicy,
            ChatDecisionEnabled = style switch
            {
                "quiet" => true,
                "aggressive" => true,
                _ => defaultAgent.ChatDecisionEnabled
            },
            ChatMinIntervalMs = style switch
            {
                "quiet" => 3000,
                "aggressive" => 700,
                _ => defaultAgent.ChatMinIntervalMs
            },
            ChatMaxMessagesPerPhase = style switch
            {
                "quiet" => 1,
                "aggressive" => 4,
                _ => defaultAgent.ChatMaxMessagesPerPhase
            }
        };

        return defaults with
        {
            BaseUrl = CoalesceOrDefault(appSettings.Server.Url, defaults.BaseUrl),
            AccessToken = accessToken,
            UserId = userId,
            Password = password,
            PlayersCount = Math.Clamp(appSettings.Bot.PlayersCount, 4, 20),
            RoomName = roomName,
            PresetId = CoalesceOrDefault(appSettings.Bot.Preset, defaultPresetId),
            RoomRulesOverrides = advanced?.RoomRulesOverrides ?? defaults.RoomRulesOverrides,
            DisplayName = CoalesceOrDefault(appSettings.Bot.DisplayName, defaults.DisplayName),
            Agent = agent
        };
    }

    private static ReferenceAgentPromptConfig BuildPrompt(
        ReferenceAgentPromptConfig defaults,
        string style,
        ReferenceAgentPromptConfig? overridePrompt)
    {
        var basePrompt = style switch
        {
            "quiet" => defaults with
            {
                Persona = "Quiet analyst",
                BehavioralStyle = "Speaks rarely, gives short factual messages.",
                ObjectiveChat = "Prefer Skip. Send chat only when it can change a vote or avoid a critical mistake."
            },
            "aggressive" => defaults with
            {
                Persona = "Assertive persuader",
                BehavioralStyle = "Proactive, persuasive, pushes discussion forward.",
                ObjectiveChat = "Actively drive discussion and pressure uncertain players to reveal intent."
            },
            _ => defaults
        };

        if (overridePrompt is null)
        {
            return basePrompt;
        }

        return basePrompt with
        {
            Persona = CoalesceOrDefault(overridePrompt.Persona, basePrompt.Persona),
            BehavioralStyle = CoalesceOrDefault(overridePrompt.BehavioralStyle, basePrompt.BehavioralStyle),
            AdditionalSystemInstruction = overridePrompt.AdditionalSystemInstruction,
            ObjectiveVoting = CoalesceOrDefault(overridePrompt.ObjectiveVoting, basePrompt.ObjectiveVoting),
            ObjectiveNightActions = CoalesceOrDefault(overridePrompt.ObjectiveNightActions, basePrompt.ObjectiveNightActions),
            ObjectiveChat = CoalesceOrDefault(overridePrompt.ObjectiveChat, basePrompt.ObjectiveChat),
            ObjectiveGeneral = CoalesceOrDefault(overridePrompt.ObjectiveGeneral, basePrompt.ObjectiveGeneral),
            ChatContextMessages = overridePrompt.ChatContextMessages,
            SnapshotMaxChars = overridePrompt.SnapshotMaxChars
        };
    }

    private static ReferenceAgentLlmConfig BuildLlm(
        ReferenceAgentLlmConfig defaults,
        ReferenceClientAiSettings ai)
    {
        var quality = NormalizeLower(ai.Quality, "cheap");
        var (model, modelVoting, modelNightActions, modelChat, modelGeneral) = quality switch
        {
            "high" => ("gpt-4.1-mini", "gpt-4.1-mini", "gpt-4.1-mini", "gpt-4.1-mini", "gpt-4.1-mini"),
            "balanced" => ("gpt-4.1-nano", "gpt-4.1-mini", string.Empty, string.Empty, string.Empty),
            _ => ("gpt-4.1-nano", string.Empty, string.Empty, string.Empty, string.Empty)
        };

        return defaults with
        {
            Provider = "OpenAICompatible",
            BaseUrl = CoalesceOrDefault(ai.BaseUrl, defaults.BaseUrl),
            Model = model,
            ModelVoting = modelVoting,
            ModelNightActions = modelNightActions,
            ModelChat = modelChat,
            ModelGeneral = modelGeneral,
            ApiKey = ai.ApiKey?.Trim() ?? string.Empty,
            TimeoutMs = Math.Clamp(ai.TimeoutMs, 500, 120_000),
            Temperature = ai.Temperature,
            MaxTokens = Math.Clamp(ai.MaxTokens, 64, 4096)
        };
    }

    private static string NormalizeRole(string? role, string fallback)
    {
        var normalized = NormalizeLower(role, fallback);
        return normalized switch
        {
            "host" => "Host",
            _ => "Joiner"
        };
    }

    private static string NormalizeLower(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback.ToLowerInvariant();
        }

        return value.Trim().ToLowerInvariant();
    }

    private static string CoalesceOrDefault(string? value, string defaultValue)
        => string.IsNullOrWhiteSpace(value) ? defaultValue : value.Trim();

    private static string? NullIfWhiteSpace(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
