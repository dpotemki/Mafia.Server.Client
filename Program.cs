using System.Text.Json;
using System.Text.Json.Nodes;
using Mafia.Server.ReferenceClient;

var cli = CliOptions.Parse(args);
return cli.Mode switch
{
    ClientMode.Mcp => await RunMcpAsync(cli),
    ClientMode.Agent => await RunAgentAsync(cli),
    _ => await RunSampleAsync(cli)
};

static async Task<int> RunSampleAsync(CliOptions cli)
{
    if (!TryLoadConfig(cli.ConfigPath, out var config, out var error))
    {
        Console.Error.WriteLine(error);
        return 1;
    }

    if (!string.IsNullOrWhiteSpace(cli.BaseUrl))
    {
        config = config with { BaseUrl = cli.BaseUrl };
    }

    using var client = new ReferenceClient(new Uri(config.BaseUrl));
    var accessToken = await ResolveAccessTokenAsync(client, config);

    var room = await client.CreateRoomAsync(
        new CreateRoomRequest(config.PlayersCount, config.RoomName, config.PresetId, config.RoomRulesOverrides),
        accessToken);

    var join = await client.JoinRoomAsync(
        room.RoomId,
        new JoinRoomRequest(config.DisplayName),
        accessToken);

    await using var socket = await client.ConnectPlayerAsync(join.RoomSessionToken);
    var snapshot = await socket.WaitForSnapshotAsync(TimeSpan.FromSeconds(5));
    Console.WriteLine($"Connected to room {snapshot.RoomId} at seq {snapshot.SnapshotSeq}.");

    var ready = CommandEnvelope.Create(
        join.RoomId,
        "SetReady",
        new { isReady = true },
        schemaVersion: config.SchemaVersion);
    await socket.SendCommandAsync(ready);

    var readyEvent = await socket.WaitForClientEventAsync("PlayerReadyChanged", TimeSpan.FromSeconds(5));
    Console.WriteLine($"Ready event: seq {readyEvent.Seq}.");

    return 0;
}

static async Task<int> RunMcpAsync(CliOptions cli)
{
    ReferenceClientConfig config = new();
    if (File.Exists(cli.ConfigPath) && !TryLoadConfig(cli.ConfigPath, out config, out var error))
    {
        Console.Error.WriteLine(error);
        return 1;
    }

    var baseUrl = !string.IsNullOrWhiteSpace(cli.BaseUrl)
        ? cli.BaseUrl
        : config.BaseUrl;

    if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri))
    {
        Console.Error.WriteLine($"Invalid base URL: {baseUrl}");
        return 1;
    }

    using var client = new ReferenceClient(baseUri);
    var host = new ReferenceMcpToolHost(client, config.SchemaVersion);
    var server = new ReferenceMcpStdioServer(host);
    await server.RunAsync(CancellationToken.None);
    return 0;
}

static async Task<int> RunAgentAsync(CliOptions cli)
{
    if (!TryLoadConfig(cli.ConfigPath, out var config, out var error))
    {
        Console.Error.WriteLine(error);
        return 1;
    }

    if (!string.IsNullOrWhiteSpace(cli.BaseUrl))
    {
        config = config with { BaseUrl = cli.BaseUrl };
    }

    if (!string.IsNullOrWhiteSpace(cli.AgentRole))
    {
        config = config with
        {
            Agent = config.Agent with
            {
                Role = cli.AgentRole
            }
        };
    }

    if (!string.IsNullOrWhiteSpace(cli.RoomId))
    {
        config = config with
        {
            Agent = config.Agent with
            {
                RoomId = cli.RoomId
            }
        };
    }

    using var client = new ReferenceClient(new Uri(config.BaseUrl));
    var runner = new ReferenceAgentRunner(client, config.SchemaVersion);
    try
    {
        var result = await runner.RunAsync(config, CancellationToken.None);
        var artifactPath = await ReferenceAgentArtifactWriter.SaveAsync(
            result,
            config,
            ReferenceJson.Options,
            CancellationToken.None);

        var envelope = new
        {
            result,
            artifactPath
        };
        var output = JsonSerializer.Serialize(envelope, new JsonSerializerOptions(ReferenceJson.Options)
        {
            WriteIndented = true
        });
        Console.WriteLine(output);
        return result.Completed ? 0 : 2;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Agent failed: {ex.Message}");
        return 1;
    }
}

static async Task<string> ResolveAccessTokenAsync(ReferenceClient client, ReferenceClientConfig config)
{
    if (!string.IsNullOrWhiteSpace(config.AccessToken))
    {
        return config.AccessToken;
    }

    if (string.IsNullOrWhiteSpace(config.UserId) || string.IsNullOrWhiteSpace(config.Password))
    {
        throw new InvalidOperationException(
            "Auth is not configured. Set either auth.token (token mode) or auth.user/auth.password (login mode).");
    }

    var login = await client.LoginAsync(new AuthLoginRequest(config.UserId, config.Password));
    return login.AccessToken;
}

static bool TryLoadConfig(string configPath, out ReferenceClientConfig config, out string error)
{
    config = new ReferenceClientConfig();
    error = string.Empty;
    var resolvedPath = ResolveConfigPath(configPath);

    if (!File.Exists(resolvedPath))
    {
        error = $"Config not found: {resolvedPath}";
        return false;
    }

    try
    {
        var json = LoadConfigJson(resolvedPath);
        config = ParseConfig(json);
        return true;
    }
    catch (Exception ex) when (ex is JsonException or IOException)
    {
        error = $"Failed to read config: {ex.Message}";
        return false;
    }
}

static string LoadConfigJson(string resolvedPath)
{
    var baseJson = File.ReadAllText(resolvedPath);
    var baseNode = JsonNode.Parse(baseJson) as JsonObject
        ?? throw new JsonException($"Base config must be a JSON object: {resolvedPath}");
    if (!LooksLikeSimplifiedAppSettingsObject(baseNode))
    {
        return baseJson;
    }

    var overlayPath = ResolveAdvancedOverlayPath(resolvedPath);
    if (overlayPath is null || !File.Exists(overlayPath))
    {
        return baseJson;
    }

    var overlayJson = File.ReadAllText(overlayPath);
    var overlayNode = JsonNode.Parse(overlayJson) as JsonObject
        ?? throw new JsonException($"Advanced config must be a JSON object: {overlayPath}");

    MergeJsonObjects(baseNode, overlayNode);
    return baseNode.ToJsonString();
}

static string? ResolveAdvancedOverlayPath(string resolvedPath)
{
    var fileName = Path.GetFileName(resolvedPath);
    if (!fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
    {
        return null;
    }

    if (fileName.EndsWith(".advanced.json", StringComparison.OrdinalIgnoreCase))
    {
        return null;
    }

    var stem = fileName[..^".json".Length];
    var overlayFileName = $"{stem}.advanced.json";
    var directory = Path.GetDirectoryName(resolvedPath);
    return string.IsNullOrWhiteSpace(directory)
        ? overlayFileName
        : Path.Combine(directory, overlayFileName);
}

static void MergeJsonObjects(JsonObject target, JsonObject overlay)
{
    foreach (var entry in overlay)
    {
        if (entry.Value is JsonObject overlayObject
            && target[entry.Key] is JsonObject targetObject)
        {
            MergeJsonObjects(targetObject, overlayObject);
            continue;
        }

        target[entry.Key] = entry.Value?.DeepClone();
    }
}

static ReferenceClientConfig ParseConfig(string json)
{
    using var doc = JsonDocument.Parse(json);
    var root = doc.RootElement;
    if (LooksLikeSimplifiedAppSettings(root))
    {
        var appSettings = JsonSerializer.Deserialize<ReferenceClientAppSettings>(json, ReferenceJson.Options)
            ?? new ReferenceClientAppSettings();
        return ReferenceClientAppSettingsMapper.ToRuntimeConfig(appSettings);
    }

    return JsonSerializer.Deserialize<ReferenceClientConfig>(json, ReferenceJson.Options)
        ?? new ReferenceClientConfig();
}

static bool LooksLikeSimplifiedAppSettings(JsonElement root)
{
    if (root.ValueKind != JsonValueKind.Object)
    {
        return false;
    }

    return HasProperty(root, "server")
           || HasProperty(root, "auth")
           || HasProperty(root, "bot")
           || HasProperty(root, "ai");
}

static bool LooksLikeSimplifiedAppSettingsObject(JsonObject root)
    => HasPropertyObject(root, "server")
       || HasPropertyObject(root, "auth")
       || HasPropertyObject(root, "bot")
       || HasPropertyObject(root, "ai");

static bool HasProperty(JsonElement root, string propertyName)
{
    foreach (var property in root.EnumerateObject())
    {
        if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
    }

    return false;
}

static bool HasPropertyObject(JsonObject root, string propertyName)
{
    foreach (var property in root)
    {
        if (string.Equals(property.Key, propertyName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
    }

    return false;
}

static string ResolveConfigPath(string configPath)
{
    if (Path.IsPathRooted(configPath))
    {
        return configPath;
    }

    if (File.Exists(configPath))
    {
        return configPath;
    }

    var appBasePath = Path.Combine(AppContext.BaseDirectory, configPath);
    if (File.Exists(appBasePath))
    {
        return appBasePath;
    }

    return configPath;
}

internal enum ClientMode
{
    Sample = 0,
    Mcp = 1,
    Agent = 2
}

internal sealed record CliOptions(
    ClientMode Mode,
    string ConfigPath,
    string? BaseUrl,
    string? RoomId,
    string? AgentRole)
{
    public static CliOptions Parse(string[] args)
    {
        var mode = ClientMode.Sample;
        var configPath = "appsettings.json";
        string? baseUrl = null;
        string? roomId = null;
        string? agentRole = null;
        var configPathSet = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "--mcp":
                    mode = ClientMode.Mcp;
                    continue;
                case "--mode" when i + 1 < args.Length:
                {
                    var modeValue = args[++i];
                    mode = modeValue.ToLowerInvariant() switch
                    {
                        "mcp" => ClientMode.Mcp,
                        "agent" => ClientMode.Agent,
                        _ => ClientMode.Sample
                    };
                    continue;
                }
                case "--config" when i + 1 < args.Length:
                    configPath = args[++i];
                    configPathSet = true;
                    continue;
                case "--base-url" when i + 1 < args.Length:
                    baseUrl = args[++i];
                    continue;
                case "--room-id" when i + 1 < args.Length:
                    roomId = args[++i];
                    continue;
                case "--agent-role" when i + 1 < args.Length:
                    agentRole = args[++i];
                    continue;
            }

            if (i == 0 && string.Equals(arg, "mcp", StringComparison.OrdinalIgnoreCase))
            {
                mode = ClientMode.Mcp;
                continue;
            }
            if (i == 0 && string.Equals(arg, "agent", StringComparison.OrdinalIgnoreCase))
            {
                mode = ClientMode.Agent;
                continue;
            }

            if (!arg.StartsWith("-", StringComparison.Ordinal) && !configPathSet)
            {
                configPath = arg;
                configPathSet = true;
            }
        }

        return new CliOptions(mode, configPath, baseUrl, roomId, agentRole);
    }
}
