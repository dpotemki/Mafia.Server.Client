using System.Text.Json.Nodes;

namespace Mafia.Server.ReferenceClient;

public sealed record ReferenceClientConfig
{
    public string BaseUrl { get; init; } = "https://localhost:7230";
    public string? AccessToken { get; init; }
    public bool UseDevAccessToken { get; init; } = false;
    public bool IsAdmin { get; init; } = false;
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
    public bool ChatDecisionEnabled { get; init; } = true;
    public int ChatMinIntervalMs { get; init; } = 1500;
    public int ChatMaxMessagesPerPhase { get; init; } = 2;
    public int DecisionRetryBudget { get; init; } = 1;
}

public sealed record ReferenceAgentLlmConfig
{
    public string Provider { get; init; } = "OpenAICompatible";
    public string BaseUrl { get; init; } = "https://api.openai.com";
    public string Model { get; init; } = "gpt-4.1-mini";
    public string ApiKeyEnv { get; init; } = "OPENAI_API_KEY";
    public int TimeoutMs { get; init; } = 5000;
    public double Temperature { get; init; } = 0.2;
    public int MaxTokens { get; init; } = 300;
}
