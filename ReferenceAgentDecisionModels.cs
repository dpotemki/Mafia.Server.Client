using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mafia.Server.ReferenceClient;

public enum ReferenceAgentDecisionType
{
    Skip = 0,
    Command = 1,
    Chat = 2
}

public sealed record ReferenceAgentDecision(
    ReferenceAgentDecisionType Type,
    string Provider,
    string Reason,
    double Confidence,
    string? CommandType = null,
    JsonNode? CommandPayload = null,
    string? ChatChannel = null,
    string? ChatText = null,
    string? PromptVersion = null,
    string? PromptTemplate = null,
    ReferenceAgentLlmUsage? LlmUsage = null)
{
    public static ReferenceAgentDecision Skip(
        string provider,
        string reason,
        double confidence = 1.0,
        string? promptVersion = null,
        string? promptTemplate = null,
        ReferenceAgentLlmUsage? llmUsage = null)
        => new(
            ReferenceAgentDecisionType.Skip,
            provider,
            reason,
            confidence,
            PromptVersion: promptVersion,
            PromptTemplate: promptTemplate,
            LlmUsage: llmUsage);

    public static ReferenceAgentDecision Command(
        string provider,
        string commandType,
        JsonNode commandPayload,
        string reason,
        double confidence = 0.5,
        string? promptVersion = null,
        string? promptTemplate = null,
        ReferenceAgentLlmUsage? llmUsage = null)
        => new(
            ReferenceAgentDecisionType.Command,
            provider,
            reason,
            confidence,
            CommandType: commandType,
            CommandPayload: commandPayload,
            PromptVersion: promptVersion,
            PromptTemplate: promptTemplate,
            LlmUsage: llmUsage);

    public static ReferenceAgentDecision Chat(
        string provider,
        string channel,
        string text,
        string reason,
        double confidence = 0.5,
        string? promptVersion = null,
        string? promptTemplate = null,
        ReferenceAgentLlmUsage? llmUsage = null)
        => new(
            ReferenceAgentDecisionType.Chat,
            provider,
            reason,
            confidence,
            ChatChannel: channel,
            ChatText: text,
            PromptVersion: promptVersion,
            PromptTemplate: promptTemplate,
            LlmUsage: llmUsage);
}

public sealed record ReferenceAgentLlmUsage(
    string RequestedModel,
    string? ResponseModel,
    int PromptTokens,
    int CachedPromptTokens,
    int CompletionTokens,
    int TotalTokens,
    string? PromptCacheKey,
    double? EstimatedCostUsd);

public sealed record ReferenceAgentChatMessageContext(
    long Seq,
    string Channel,
    string SenderPlayerId,
    string SenderDisplayName,
    string Text,
    DateTime CreatedAtUtc);

public sealed record ReferenceAgentDecisionContext(
    string RoomId,
    string PlayerId,
    string Status,
    string? MainPhase,
    string? SubPhase,
    int DayIndex,
    int NightIndex,
    string? SelfRole,
    bool IsSelfAlive,
    bool IsSelfReady,
    bool IsSelfPhaseReady,
    bool SelfNightActionSubmitted,
    string? SelfVoteTarget,
    IReadOnlyList<string> AllowedVoteTargets,
    long LatestChatSeq,
    long LastDecisionChatSeq,
    IReadOnlyList<ReferenceAgentChatMessageContext> RecentChat,
    JsonElement SnapshotPayload);
