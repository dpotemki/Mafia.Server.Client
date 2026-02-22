using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mafia.Server.ReferenceClient;

public sealed record ReferenceMcpToolDefinition(
    string Name,
    string Description,
    JsonObject InputSchema);

public sealed record ReferenceMcpToolCallResult(
    bool IsError,
    string Message,
    JsonNode? Data);

public sealed class ReferenceMcpToolHost
{
    private readonly ReferenceClient _client;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly int _defaultSchemaVersion;
    private readonly IReadOnlyList<ReferenceMcpToolDefinition> _tools;

    public ReferenceMcpToolHost(
        ReferenceClient client,
        int defaultSchemaVersion = 1,
        JsonSerializerOptions? jsonOptions = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _defaultSchemaVersion = defaultSchemaVersion;
        _jsonOptions = jsonOptions ?? ReferenceJson.Options;
        _tools = BuildToolDefinitions();
    }

    public IReadOnlyList<ReferenceMcpToolDefinition> Tools => _tools;

    public async Task<ReferenceMcpToolCallResult> CallToolAsync(
        string toolName,
        JsonElement arguments,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(toolName))
        {
            return Failure("Tool name is required.");
        }

        try
        {
            return toolName switch
            {
                "auth_login" => await AuthLoginAsync(arguments, cancellationToken),
                "rooms_list" => await RoomsListAsync(arguments, cancellationToken),
                "room_create" => await RoomCreateAsync(arguments, cancellationToken),
                "room_join" => await RoomJoinAsync(arguments, cancellationToken),
                "room_snapshot" => await RoomSnapshotAsync(arguments, cancellationToken),
                "command_send" => await CommandSendAsync(arguments, cancellationToken),
                "ws_pull_events" => await WsPullEventsAsync(arguments, cancellationToken),
                _ => Failure($"Unknown tool: {toolName}")
            };
        }
        catch (ArgumentException ex)
        {
            return Failure(ex.Message);
        }
        catch (Exception ex)
        {
            return Failure(
                $"Tool '{toolName}' failed: {ex.Message}",
                new JsonObject
                {
                    ["exceptionType"] = ex.GetType().Name
                });
        }
    }

    private async Task<ReferenceMcpToolCallResult> AuthLoginAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        var userId = ReadRequiredString(arguments, "userId");
        var password = ReadRequiredString(arguments, "password");
        var response = await _client.LoginAsync(new AuthLoginRequest(userId, password), cancellationToken);

        return Success(
            "Logged in.",
            SerializeNode(response));
    }

    private async Task<ReferenceMcpToolCallResult> RoomsListAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        var cursor = ReadOptionalString(arguments, "cursor");
        var take = ReadOptionalInt(arguments, "take");
        var status = ReadOptionalString(arguments, "status");
        var hasSlots = ReadOptionalBool(arguments, "hasSlots");
        var text = ReadOptionalString(arguments, "text");
        var accessToken = ReadOptionalString(arguments, "accessToken");

        var response = await _client.GetRoomsAsync(
            cursor,
            take,
            status,
            hasSlots,
            text,
            accessToken,
            cancellationToken);

        return Success(
            "Rooms listed.",
            SerializeNode(response));
    }

    private async Task<ReferenceMcpToolCallResult> RoomCreateAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        var accessToken = ReadRequiredString(arguments, "accessToken");
        var playersCount = ReadRequiredInt(arguments, "playersCount");
        var roomName = ReadOptionalString(arguments, "roomName");
        var presetId = ReadOptionalString(arguments, "presetId");
        var overrides = ReadOptionalJsonNode(arguments, "roomRulesOverrides");

        var response = await _client.CreateRoomAsync(
            new CreateRoomRequest(playersCount, roomName, presetId, overrides),
            accessToken,
            cancellationToken);

        return Success(
            "Room created.",
            SerializeNode(response));
    }

    private async Task<ReferenceMcpToolCallResult> RoomJoinAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        var accessToken = ReadRequiredString(arguments, "accessToken");
        var roomId = ReadRequiredString(arguments, "roomId");
        var displayName = ReadRequiredString(arguments, "displayName");

        var response = await _client.JoinRoomAsync(
            roomId,
            new JoinRoomRequest(displayName),
            accessToken,
            cancellationToken);

        return Success(
            "Joined room.",
            SerializeNode(response));
    }

    private async Task<ReferenceMcpToolCallResult> RoomSnapshotAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        var accessToken = ReadRequiredString(arguments, "accessToken");
        var roomId = ReadRequiredString(arguments, "roomId");

        var response = await _client.GetSnapshotAsync(roomId, accessToken, cancellationToken);
        return Success(
            "Snapshot fetched.",
            SerializeNode(response));
    }

    private async Task<ReferenceMcpToolCallResult> CommandSendAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        var roomSessionToken = ReadRequiredString(arguments, "roomSessionToken");
        var roomId = ReadRequiredString(arguments, "roomId");
        var type = ReadRequiredString(arguments, "type");
        var payload = ReadRequiredJsonElement(arguments, "payload");
        var schemaVersion = ReadOptionalInt(arguments, "schemaVersion") ?? _defaultSchemaVersion;
        var clientLastSeenSeq = ReadOptionalLong(arguments, "clientLastSeenSeq");
        var commandId = ReadOptionalGuid(arguments, "commandId") ?? Guid.NewGuid();

        var command = new CommandEnvelope(
            commandId,
            roomId,
            type,
            payload.Clone(),
            clientLastSeenSeq,
            SentAtUtc: null,
            schemaVersion);

        var response = await _client.SendDebugCommandAsync(command, roomSessionToken, cancellationToken);
        return Success(
            "Command accepted.",
            new JsonObject
            {
                ["commandId"] = command.CommandId.ToString("D", CultureInfo.InvariantCulture),
                ["roomId"] = roomId,
                ["type"] = type,
                ["status"] = response.Status,
                ["schemaVersion"] = schemaVersion
            });
    }

    private async Task<ReferenceMcpToolCallResult> WsPullEventsAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        var roomSessionToken = ReadRequiredString(arguments, "roomSessionToken");
        var fromSeq = ReadOptionalLong(arguments, "fromSeq");
        var maxEvents = Math.Clamp(ReadOptionalInt(arguments, "maxEvents") ?? 20, 1, 100);
        var timeoutMs = Math.Clamp(ReadOptionalInt(arguments, "timeoutMs") ?? 1500, 100, 30_000);
        var timeout = TimeSpan.FromMilliseconds(timeoutMs);

        var messages = new JsonArray();
        await using var socket = await _client.ConnectPlayerAsync(roomSessionToken, fromSeq, cancellationToken);
        for (var i = 0; i < maxEvents; i++)
        {
            try
            {
                var message = await socket.ReadNextAsync(timeout, cancellationToken);
                messages.Add(SerializeMessage(message));
            }
            catch (TimeoutException)
            {
                break;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }

        return Success(
            "Events pulled.",
            new JsonObject
            {
                ["count"] = messages.Count,
                ["lastSeenSeq"] = socket.LastSeenSeq,
                ["messages"] = messages
            });
    }

    private JsonObject SerializeMessage(ServerMessage message)
    {
        var node = new JsonObject
        {
            ["kind"] = message.Kind.ToString(),
            ["rawJson"] = message.RawJson
        };

        if (message.Snapshot is not null)
        {
            node["snapshot"] = SerializeNode(message.Snapshot);
        }

        if (message.ClientEvent is not null)
        {
            node["clientEvent"] = SerializeNode(message.ClientEvent);
        }

        if (message.Error is not null)
        {
            node["error"] = SerializeNode(message.Error);
        }

        return node;
    }

    private JsonNode SerializeNode<T>(T value)
        => JsonSerializer.SerializeToNode(value, _jsonOptions)
           ?? new JsonObject();

    private static ReferenceMcpToolCallResult Success(string message, JsonNode? data)
        => new(false, message, data);

    private static ReferenceMcpToolCallResult Failure(string message, JsonNode? data = null)
        => new(true, message, data);

    private static IReadOnlyList<ReferenceMcpToolDefinition> BuildToolDefinitions()
    {
        return
        [
            new ReferenceMcpToolDefinition(
                "auth_login",
                "Authenticate user with userId/password and return access token.",
                BuildSchema(
                    required: ["userId", "password"],
                    properties: new Dictionary<string, JsonNode?>
                    {
                        ["userId"] = Property("string", "User identifier."),
                        ["password"] = Property("string", "User password.")
                    })),
            new ReferenceMcpToolDefinition(
                "rooms_list",
                "List rooms with optional filters.",
                BuildSchema(
                    required: [],
                    properties: new Dictionary<string, JsonNode?>
                    {
                        ["cursor"] = Property("string", "Pagination cursor."),
                        ["take"] = Property("integer", "Page size."),
                        ["status"] = Property("string", "Lobby|InGame|Finished."),
                        ["hasSlots"] = Property("boolean", "Only rooms with available slots."),
                        ["text"] = Property("string", "Name search text."),
                        ["accessToken"] = Property("string", "Optional bearer access token.")
                    })),
            new ReferenceMcpToolDefinition(
                "room_create",
                "Create room in simple mode.",
                BuildSchema(
                    required: ["accessToken", "playersCount"],
                    properties: new Dictionary<string, JsonNode?>
                    {
                        ["accessToken"] = Property("string", "Bearer access token."),
                        ["playersCount"] = Property("integer", "Requested players count."),
                        ["roomName"] = Property("string", "Optional room name."),
                        ["presetId"] = Property("string", "Optional preset id."),
                        ["roomRulesOverrides"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["description"] = "Optional partial rules override."
                        }
                    })),
            new ReferenceMcpToolDefinition(
                "room_join",
                "Join room and get room session token.",
                BuildSchema(
                    required: ["accessToken", "roomId", "displayName"],
                    properties: new Dictionary<string, JsonNode?>
                    {
                        ["accessToken"] = Property("string", "Bearer access token."),
                        ["roomId"] = Property("string", "Room id."),
                        ["displayName"] = Property("string", "Player display name.")
                    })),
            new ReferenceMcpToolDefinition(
                "room_snapshot",
                "Get player snapshot for room.",
                BuildSchema(
                    required: ["accessToken", "roomId"],
                    properties: new Dictionary<string, JsonNode?>
                    {
                        ["accessToken"] = Property("string", "Bearer access token."),
                        ["roomId"] = Property("string", "Room id.")
                    })),
            new ReferenceMcpToolDefinition(
                "command_send",
                "Send player command through HTTP debug command gateway with room session token.",
                BuildSchema(
                    required: ["roomSessionToken", "roomId", "type", "payload"],
                    properties: new Dictionary<string, JsonNode?>
                    {
                        ["roomSessionToken"] = Property("string", "Room session token from join."),
                        ["roomId"] = Property("string", "Room id."),
                        ["type"] = Property("string", "Domain command type."),
                        ["payload"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["description"] = "Command payload object."
                        },
                        ["schemaVersion"] = Property("integer", "Optional command schema version."),
                        ["clientLastSeenSeq"] = Property("integer", "Optional client last seen seq."),
                        ["commandId"] = Property("string", "Optional command id GUID.")
                    })),
            new ReferenceMcpToolDefinition(
                "ws_pull_events",
                "Connect to player websocket and pull snapshot/events in a bounded window.",
                BuildSchema(
                    required: ["roomSessionToken"],
                    properties: new Dictionary<string, JsonNode?>
                    {
                        ["roomSessionToken"] = Property("string", "Room session token from join."),
                        ["fromSeq"] = Property("integer", "Optional replay start seq."),
                        ["maxEvents"] = Property("integer", "Max messages to pull (1..100)."),
                        ["timeoutMs"] = Property("integer", "Per-message timeout in ms (100..30000).")
                    }))
        ];
    }

    private static JsonObject BuildSchema(
        IEnumerable<string> required,
        IReadOnlyDictionary<string, JsonNode?> properties)
    {
        var requiredArray = new JsonArray();
        foreach (var item in required)
        {
            requiredArray.Add(item);
        }

        var props = new JsonObject();
        foreach (var property in properties)
        {
            props[property.Key] = property.Value;
        }

        return new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["properties"] = props,
            ["required"] = requiredArray
        };
    }

    private static JsonObject Property(string type, string description)
        => new()
        {
            ["type"] = type,
            ["description"] = description
        };

    private static string ReadRequiredString(JsonElement arguments, string propertyName)
    {
        if (!TryReadString(arguments, propertyName, out var value) || string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"'{propertyName}' is required.");
        }

        return value;
    }

    private static string? ReadOptionalString(JsonElement arguments, string propertyName)
    {
        TryReadString(arguments, propertyName, out var value);
        return value;
    }

    private static bool TryReadString(JsonElement arguments, string propertyName, out string? value)
    {
        value = null;
        if (!TryGetProperty(arguments, propertyName, out var element))
        {
            return false;
        }

        if (element.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        value = element.ValueKind == JsonValueKind.String ? element.GetString() : element.GetRawText();
        return true;
    }

    private static int ReadRequiredInt(JsonElement arguments, string propertyName)
        => ReadOptionalInt(arguments, propertyName)
           ?? throw new ArgumentException($"'{propertyName}' is required.");

    private static int? ReadOptionalInt(JsonElement arguments, string propertyName)
    {
        if (!TryGetProperty(arguments, propertyName, out var element))
        {
            return null;
        }

        return element.ValueKind switch
        {
            JsonValueKind.Number when element.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            JsonValueKind.Null => null,
            _ => throw new ArgumentException($"'{propertyName}' must be integer.")
        };
    }

    private static long? ReadOptionalLong(JsonElement arguments, string propertyName)
    {
        if (!TryGetProperty(arguments, propertyName, out var element))
        {
            return null;
        }

        return element.ValueKind switch
        {
            JsonValueKind.Number when element.TryGetInt64(out var number) => number,
            JsonValueKind.String when long.TryParse(element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            JsonValueKind.Null => null,
            _ => throw new ArgumentException($"'{propertyName}' must be integer.")
        };
    }

    private static bool? ReadOptionalBool(JsonElement arguments, string propertyName)
    {
        if (!TryGetProperty(arguments, propertyName, out var element))
        {
            return null;
        }

        return element.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(element.GetString(), out var parsed) => parsed,
            JsonValueKind.Null => null,
            _ => throw new ArgumentException($"'{propertyName}' must be boolean.")
        };
    }

    private static Guid? ReadOptionalGuid(JsonElement arguments, string propertyName)
    {
        if (!TryGetProperty(arguments, propertyName, out var element))
        {
            return null;
        }

        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.String || !Guid.TryParse(element.GetString(), out var parsed))
        {
            throw new ArgumentException($"'{propertyName}' must be GUID string.");
        }

        return parsed;
    }

    private static JsonNode? ReadOptionalJsonNode(JsonElement arguments, string propertyName)
    {
        if (!TryGetProperty(arguments, propertyName, out var element))
        {
            return null;
        }

        if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        return JsonNode.Parse(element.GetRawText());
    }

    private static JsonElement ReadRequiredJsonElement(JsonElement arguments, string propertyName)
    {
        if (!TryGetProperty(arguments, propertyName, out var element)
            || element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            throw new ArgumentException($"'{propertyName}' is required.");
        }

        return element;
    }

    private static bool TryGetProperty(JsonElement arguments, string propertyName, out JsonElement element)
    {
        if (arguments.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in arguments.EnumerateObject())
            {
                if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    element = property.Value;
                    return true;
                }
            }
        }

        element = default;
        return false;
    }
}
