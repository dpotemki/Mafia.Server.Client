using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mafia.Server.ReferenceClient;

public static class ReferenceAgentArtifactWriter
{
    public static async Task<string?> SaveAsync(
        ReferenceAgentRunResult result,
        ReferenceClientConfig config,
        JsonSerializerOptions? jsonOptions = null,
        CancellationToken cancellationToken = default)
    {
        if (!config.Agent.SaveDiagnosticsArtifact)
        {
            return null;
        }

        var directory = string.IsNullOrWhiteSpace(config.Agent.DiagnosticsDirectory)
            ? "artifacts/agent-runs"
            : config.Agent.DiagnosticsDirectory;
        Directory.CreateDirectory(directory);

        var prefix = string.IsNullOrWhiteSpace(config.Agent.ArtifactFilePrefix)
            ? "agent-run"
            : config.Agent.ArtifactFilePrefix;

        var startedTag = result.StartedAtUtc.ToString("yyyyMMdd-HHmmss");
        var roomTag = Sanitize(result.RoomId, 20);
        var playerTag = Sanitize(result.PlayerId, 16);
        var fileName = $"{prefix}-{startedTag}-{roomTag}-{playerTag}.json";
        var path = Path.Combine(directory, fileName);

        var options = jsonOptions is null
            ? CreateArtifactJsonOptions()
            : new JsonSerializerOptions(jsonOptions)
            {
                WriteIndented = true
            };

        var artifact = new ReferenceAgentRunArtifact(
            Version: 1,
            GeneratedAtUtc: DateTime.UtcNow,
            Config: new ReferenceAgentRunConfigSnapshot(
                BaseUrl: config.BaseUrl,
                UserId: config.UserId,
                DisplayName: config.DisplayName,
                PlayersCount: config.PlayersCount,
                RoomName: config.RoomName,
                PresetId: config.PresetId,
                AgentRole: config.Agent.Role,
                AgentRoomId: config.Agent.RoomId),
            Result: result);

        await using var stream = File.Create(path);
        await JsonSerializer.SerializeAsync(stream, artifact, options, cancellationToken);
        await stream.FlushAsync(cancellationToken);
        return path;
    }

    private static JsonSerializerOptions CreateArtifactJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    private static string Sanitize(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "na";
        }

        var safe = value
            .Trim()
            .Replace(" ", "-", StringComparison.Ordinal)
            .Replace("/", "-", StringComparison.Ordinal)
            .Replace("\\", "-", StringComparison.Ordinal)
            .Replace(":", "-", StringComparison.Ordinal);

        if (safe.Length > maxLength)
        {
            safe = safe[..maxLength];
        }

        return safe;
    }
}

public sealed record ReferenceAgentRunArtifact(
    int Version,
    DateTime GeneratedAtUtc,
    ReferenceAgentRunConfigSnapshot Config,
    ReferenceAgentRunResult Result);

public sealed record ReferenceAgentRunConfigSnapshot(
    string BaseUrl,
    string UserId,
    string DisplayName,
    int PlayersCount,
    string? RoomName,
    string? PresetId,
    string AgentRole,
    string? AgentRoomId);
