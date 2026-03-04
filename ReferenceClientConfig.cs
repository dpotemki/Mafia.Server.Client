using System.Text.Json.Nodes;

namespace Mafia.Server.ReferenceClient;

public sealed record ReferenceClientConfig
{
    public string BaseUrl { get; init; } = "https://localhost:7230";
    public string? AccessToken { get; init; }
    public string UserId { get; init; } = "alice";
    public string Password { get; init; } = "alice-pass";
    public int PlayersCount { get; init; } = 4;
    public string? RoomName { get; init; } = "Reference Room";
    public string? PresetId { get; init; } = "Party";
    public JsonNode? RoomRulesOverrides { get; init; }
    public string DisplayName { get; init; } = "Player";
    public int SchemaVersion { get; init; } = 1;
    public ReferenceAgentConfig Agent { get; init; } = new();
}

public sealed record ReferenceAgentConfig
{
    public string Role { get; init; } = "Joiner";
    public string? RoomId { get; init; }
    public string? RoomNameFilter { get; init; }
    public int DiscoverPollMs { get; init; } = 1000;
    public int DiscoverTimeoutSeconds { get; init; } = 120;
    public bool AutoReady { get; init; } = true;
    public bool AutoStartIfHost { get; init; } = true;
    public int WsReadTimeoutMs { get; init; } = 1000;
    public int LoopIdleMs { get; init; } = 200;
    public int MaxRuntimeSeconds { get; init; } = 180;
    public int DiagnosticsMaxEntries { get; init; } = 2000;
    public bool SaveDiagnosticsArtifact { get; init; } = true;
    public string DiagnosticsDirectory { get; init; } = "artifacts/agent-runs";
    public string ArtifactFilePrefix { get; init; } = "agent-run";
    public string DecisionProvider { get; init; } = "Rules";
    public ReferenceAgentLlmConfig Llm { get; init; } = new();
    public ReferenceAgentPromptConfig Prompt { get; init; } = new();
    public bool ChatDecisionEnabled { get; init; } = true;
    public int ChatMinIntervalMs { get; init; } = 1500;
    public int ChatMaxMessagesPerPhase { get; init; } = 2;
    public int DecisionRetryBudget { get; init; } = 1;
    public ReferenceAgentDecisionPolicyConfig DecisionPolicy { get; init; } = new();
}

public sealed record ReferenceAgentLlmConfig
{
    public string Provider { get; init; } = "OpenAICompatible";
    public string BaseUrl { get; init; } = "https://api.openai.com";
    public string Model { get; init; } = "gpt-4.1-nano";
    public string? ModelVoting { get; init; }
    public string? ModelNightActions { get; init; }
    public string? ModelChat { get; init; }
    public string? ModelGeneral { get; init; }
    public string ApiKey { get; init; } = string.Empty;
    public bool PromptCachingEnabled { get; init; } = true;
    public string PromptCacheKeyPrefix { get; init; } = "mafia-agent";
    public ReferenceAgentLlmPricingConfig Pricing { get; init; } = new();
    public int TimeoutMs { get; init; } = 5000;
    public double Temperature { get; init; } = 0.2;
    public int MaxTokens { get; init; } = 300;
}

public sealed record ReferenceAgentLlmPricingConfig
{
    public double InputUsdPer1M { get; init; }
    public double CachedInputUsdPer1M { get; init; }
    public double OutputUsdPer1M { get; init; }
}

public sealed record ReferenceAgentPromptConfig
{
    public string Persona { get; init; } = "Rational teammate";
    public string BehavioralStyle { get; init; } = "Calm, concise, evidence-based.";
    public string AdditionalSystemInstruction { get; init; } = string.Empty;
    public string ObjectiveVoting { get; init; } =
        "Focus on day voting decision quality. Return Command Vote, Chat, or Skip.";
    public string ObjectiveNightActions { get; init; } =
        "Focus on valid night action for your role. Return SubmitNightAction, Chat, or Skip.";
    public string ObjectiveChat { get; init; } =
        "Focus on social inference from recent chat. Decide to Chat or Skip unless command is clearly needed.";
    public string ObjectiveGeneral { get; init; } =
        "Focus on safe progress in current phase with minimum invalid commands.";
    public int ChatContextMessages { get; init; } = 12;
    public int SnapshotMaxChars { get; init; } = 3500;
}

public sealed record ReferenceAgentDecisionPolicyConfig
{
    public bool LlmCanControlLobbyCommands { get; init; } = false;
    public bool LlmCanIssueSetPhaseReady { get; init; } = true;
    public bool RequireVoteBeforeChatInVoting { get; init; } = true;
    public bool ChatAllowedInLobby { get; init; } = true;
    public bool ChatAllowedInDayDiscussion { get; init; } = true;
    public bool ChatAllowedInDayVoting { get; init; } = true;
    public bool ChatAllowedInNight { get; init; } = false;
    public int MinVoteCommandRemainingMs { get; init; } = 1500;
    public int MinNightActionRemainingMs { get; init; } = 700;
    public int MinChatRemainingMs { get; init; } = 1200;
    public string[] LlmAllowedCommandTypes { get; init; } =
    [
        "Vote",
        "SubmitNightAction",
        "SendChatMessage",
        "SetPhaseReady"
    ];
}
