using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mafia.Server.ReferenceClient;

public sealed record CommandEnvelope(
    Guid CommandId,
    string RoomId,
    string Type,
    JsonElement Payload,
    long? ClientLastSeenSeq,
    DateTime? SentAtUtc,
    int SchemaVersion)
{
    public static CommandEnvelope Create(
        string roomId,
        string type,
        object payload,
        int schemaVersion,
        Guid? commandId = null,
        long? clientLastSeenSeq = null,
        DateTime? sentAtUtc = null,
        JsonSerializerOptions? options = null)
    {
        var jsonOptions = options ?? ReferenceJson.Options;
        var element = JsonSerializer.SerializeToElement(payload, jsonOptions);
        return new CommandEnvelope(
            commandId ?? Guid.NewGuid(),
            roomId,
            type,
            element,
            clientLastSeenSeq,
            sentAtUtc,
            schemaVersion);
    }
}

public sealed record ClientEventEnvelope(
    string RoomId,
    long Seq,
    string Type,
    JsonElement Payload,
    DateTime ServerTimeUtc,
    int SchemaVersion);

public sealed record SnapshotEnvelope(
    string RoomId,
    long SnapshotSeq,
    JsonElement SnapshotPayload,
    DateTime ServerTimeUtc,
    int SchemaVersion);

public sealed record ErrorEnvelope(
    string RoomId,
    Guid CommandId,
    string Code,
    string Message,
    JsonElement? Details,
    DateTime ServerTimeUtc,
    int SchemaVersion);

public sealed record CreateRoomRequest(
    int PlayersCount,
    string? RoomName,
    string? PresetId,
    JsonNode? RoomRulesOverrides);

public sealed record CreateRoomResponse(string RoomId);

public sealed record CreateAndJoinRequest(
    int PlayersCount,
    string? RoomName,
    string? PresetId,
    JsonNode? RoomRulesOverrides,
    string DisplayName);

public sealed record JoinRoomRequest(string DisplayName);

public sealed record JoinRoomResponse(
    string RoomId,
    string PlayerId,
    string RoomSessionToken,
    DateTime ExpiresAtUtc);

public sealed record RoomRulesEnvelope(
    int RoomRulesVersion,
    JsonElement RoomRules);

public sealed record RoomRulesGuideResponse(
    int Version,
    IReadOnlyList<RoomRulesGuideField> Fields);

public sealed record RoomListResponse(
    IReadOnlyList<RoomListItem> Items,
    string? NextCursor);

public sealed record RoomListItem(
    string RoomId,
    string? Name,
    string Status,
    string? Winner,
    DateTime? FinishedAtUtc,
    string? OutcomeSummary,
    int PlayersCount,
    int MaxPlayers,
    DateTime CreatedAtUtc);

public sealed record RoomDetailsResponse(
    string RoomId,
    string? Name,
    string Status,
    string? Winner,
    DateTime? FinishedAtUtc,
    string? OutcomeSummary,
    int PlayersCount,
    int MinPlayers,
    int MaxPlayers,
    DateTime CreatedAtUtc);

public sealed record RoomSummaryPlayerItem(
    string PlayerId,
    string DisplayName,
    bool IsAlive,
    bool IsReady,
    string? Role);

public sealed record RoomSummaryDeathItem(
    long Seq,
    string PlayerId,
    string DisplayName,
    string Cause,
    DateTime OccurredAtUtc);

public sealed record RoomSummaryEventItem(
    long Seq,
    string Type,
    JsonElement Payload,
    JsonElement Audience,
    DateTime TimestampUtc,
    Guid CommandId);

public sealed record RoomSummaryResponse(
    string RoomId,
    string Status,
    string Winner,
    DateTime FinishedAtUtc,
    string OutcomeSummary,
    IReadOnlyList<RoomSummaryPlayerItem> Players,
    IReadOnlyList<RoomSummaryDeathItem> Deaths,
    IReadOnlyList<RoomSummaryEventItem> Events,
    DateTime ServerTimeUtc,
    int SchemaVersion);

public sealed record DevAccessTokenRequest(string? UserId, bool IsAdmin);

public sealed record DevAccessTokenResponse(string AccessToken, string UserId, bool IsAdmin);

public sealed record AuthLoginRequest(string UserId, string Password);

public sealed record AuthAccessTokenResponse(
    string AccessToken,
    string UserId,
    DateTime ExpiresAtUtc,
    bool IsAdmin,
    string? DisplayName);

public sealed record RoomRulesGuideField(
    string Path,
    string Type,
    JsonElement? Default,
    double? Min,
    double? Max,
    string Description);

public sealed record CommandAcceptedResponse(string Status);

public sealed record ErrorResponse(string Code, string Message, JsonElement? Details = null);

public sealed record HealthResponse(string Status);

public enum ServerMessageKind
{
    Unknown = 0,
    Snapshot = 1,
    ClientEvent = 2,
    Error = 3
}

public sealed record ServerMessage(
    ServerMessageKind Kind,
    string RawJson,
    SnapshotEnvelope? Snapshot,
    ClientEventEnvelope? ClientEvent,
    ErrorEnvelope? Error);
