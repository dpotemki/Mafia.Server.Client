using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;

namespace Mafia.Server.ReferenceClient;

public sealed class ReferenceClient : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly ReferenceClientOptions _options;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly bool _disposeClient;

    public ReferenceClient(Uri baseUri, ReferenceClientOptions? options = null, JsonSerializerOptions? jsonOptions = null)
        : this(new HttpClient { BaseAddress = baseUri }, options, jsonOptions, disposeClient: true)
    {
    }

    public ReferenceClient(HttpClient httpClient, ReferenceClientOptions? options = null, JsonSerializerOptions? jsonOptions = null)
        : this(httpClient, options, jsonOptions, disposeClient: false)
    {
    }

    private ReferenceClient(
        HttpClient httpClient,
        ReferenceClientOptions? options,
        JsonSerializerOptions? jsonOptions,
        bool disposeClient)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options ?? new ReferenceClientOptions();
        _jsonOptions = jsonOptions ?? ReferenceJson.Options;
        _disposeClient = disposeClient;
    }

    public Task<HealthResponse> GetHealthAsync(CancellationToken cancellationToken = default)
        => GetAsync<HealthResponse>("/api/v1/health", null, cancellationToken);

    public Task<AuthAccessTokenResponse> LoginAsync(
        AuthLoginRequest request,
        CancellationToken cancellationToken = default)
        => SendAsync<AuthLoginRequest, AuthAccessTokenResponse>(
            HttpMethod.Post,
            "/api/v1/auth/login",
            request,
            null,
            cancellationToken);

    public Task<RoomListResponse> GetRoomsAsync(
        string? cursor = null,
        int? take = null,
        string? status = null,
        bool? hasSlots = null,
        string? text = null,
        string? accessToken = null,
        CancellationToken cancellationToken = default)
    {
        var path = BuildQueryPath(
            "/api/v1/rooms",
            ("cursor", cursor),
            ("take", take?.ToString(CultureInfo.InvariantCulture)),
            ("status", status),
            ("hasSlots", hasSlots?.ToString().ToLowerInvariant()),
            ("text", text));
        return GetAsync<RoomListResponse>(path, accessToken, cancellationToken);
    }

    public Task<RoomDetailsResponse> GetRoomDetailsAsync(
        string roomId,
        string? accessToken = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfNullOrWhitespace(roomId, nameof(roomId));
        return GetAsync<RoomDetailsResponse>($"/api/v1/rooms/{roomId}", accessToken, cancellationToken);
    }

    public Task<RoomSummaryResponse> GetRoomSummaryAsync(
        string roomId,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        ThrowIfNullOrWhitespace(roomId, nameof(roomId));
        ThrowIfNullOrWhitespace(accessToken, nameof(accessToken));
        return GetAsync<RoomSummaryResponse>($"/api/v1/rooms/{roomId}/summary", accessToken, cancellationToken);
    }

    public Task<SnapshotEnvelope> GetSnapshotAsync(
        string roomId,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        ThrowIfNullOrWhitespace(roomId, nameof(roomId));
        ThrowIfNullOrWhitespace(accessToken, nameof(accessToken));
        return GetAsync<SnapshotEnvelope>($"/api/v1/rooms/{roomId}/snapshot", accessToken, cancellationToken);
    }

    public Task<RoomRulesEnvelope> GetDefaultsAsync(CancellationToken cancellationToken = default)
        => GetAsync<RoomRulesEnvelope>("/api/v1/room-rules/defaults", null, cancellationToken);

    public Task<RoomRulesGuideResponse> GetGuideAsync(CancellationToken cancellationToken = default)
        => GetAsync<RoomRulesGuideResponse>("/api/v1/room-rules/guide", null, cancellationToken);

    public Task<RoomRulesEnvelope> GetRulesAsync(string roomId, CancellationToken cancellationToken = default)
    {
        ThrowIfNullOrWhitespace(roomId, nameof(roomId));
        return GetAsync<RoomRulesEnvelope>($"/api/v1/rooms/{roomId}/rules", null, cancellationToken);
    }

    public Task<DevAccessTokenResponse> IssueDevAccessTokenAsync(
        DevAccessTokenRequest request,
        CancellationToken cancellationToken = default)
        => SendAsync<DevAccessTokenRequest, DevAccessTokenResponse>(
            HttpMethod.Post,
            "/api/v1/debug/access-tokens",
            request,
            null,
            cancellationToken);

    public Task<CreateRoomResponse> CreateRoomAsync(
        CreateRoomRequest request,
        string accessToken,
        CancellationToken cancellationToken = default)
        => SendAsync<CreateRoomRequest, CreateRoomResponse>(
            HttpMethod.Post,
            "/api/v1/rooms",
            request,
            accessToken,
            cancellationToken);

    public Task<CreateRoomResponse> CreateRoomAdvancedAsync(
        RoomRulesEnvelope request,
        string accessToken,
        CancellationToken cancellationToken = default)
        => SendAsync<RoomRulesEnvelope, CreateRoomResponse>(
            HttpMethod.Post,
            "/api/v1/rooms/advanced",
            request,
            accessToken,
            cancellationToken);

    public Task<JoinRoomResponse> CreateAndJoinAsync(
        CreateAndJoinRequest request,
        string accessToken,
        CancellationToken cancellationToken = default)
        => SendAsync<CreateAndJoinRequest, JoinRoomResponse>(
            HttpMethod.Post,
            "/api/v1/rooms/create-and-join",
            request,
            accessToken,
            cancellationToken);

    public Task<JoinRoomResponse> JoinRoomAsync(
        string roomId,
        JoinRoomRequest request,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        ThrowIfNullOrWhitespace(roomId, nameof(roomId));
        return SendAsync<JoinRoomRequest, JoinRoomResponse>(
            HttpMethod.Post,
            $"/api/v1/rooms/{roomId}/join",
            request,
            accessToken,
            cancellationToken);
    }

    public Task<CommandAcceptedResponse> SendDebugCommandAsync(
        CommandEnvelope command,
        string roomSessionToken,
        CancellationToken cancellationToken = default)
        => SendAsync<CommandEnvelope, CommandAcceptedResponse>(
            HttpMethod.Post,
            "/api/v1/debug/commands",
            command,
            roomSessionToken,
            cancellationToken);

    public async Task<ReferenceWebSocketClient> ConnectPlayerAsync(
        string roomSessionToken,
        long? fromSeq = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfNullOrWhitespace(roomSessionToken, nameof(roomSessionToken));

        var query = $"roomSessionToken={Uri.EscapeDataString(roomSessionToken)}";
        if (fromSeq is not null)
        {
            query += $"&fromSeq={fromSeq.Value}";
        }

        var uri = BuildWebSocketUri($"/api/v1/ws?{query}");
        var socket = await ConnectWebSocketAsync(uri, cancellationToken);
        return new ReferenceWebSocketClient(socket, _jsonOptions);
    }

    public void Dispose()
    {
        if (_disposeClient)
        {
            _httpClient.Dispose();
        }
    }

    private Task<TResponse> GetAsync<TResponse>(
        string path,
        string? accessToken,
        CancellationToken cancellationToken)
        => SendAsync<object, TResponse>(HttpMethod.Get, path, null, accessToken, cancellationToken);

    private async Task<TResponse> SendAsync<TRequest, TResponse>(
        HttpMethod method,
        string path,
        TRequest? request,
        string? accessToken,
        CancellationToken cancellationToken)
    {
        using var httpRequest = new HttpRequestMessage(method, path);
        if (!string.IsNullOrWhiteSpace(accessToken))
        {
            httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        }

        if (request is not null)
        {
            httpRequest.Content = JsonContent.Create(request, options: _jsonOptions);
        }

        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"Request failed ({(int)response.StatusCode}): {payload}",
                null,
                response.StatusCode);
        }

        if (string.IsNullOrWhiteSpace(payload))
        {
            throw new InvalidOperationException("Response body is empty.");
        }

        var result = JsonSerializer.Deserialize<TResponse>(payload, _jsonOptions);
        return result ?? throw new InvalidOperationException("Response could not be deserialized.");
    }

    private Uri BuildWebSocketUri(string pathAndQuery)
    {
        var baseUri = _options.BaseUri ?? _httpClient.BaseAddress;
        if (baseUri is null)
        {
            throw new InvalidOperationException("BaseAddress is required for WebSocket connections.");
        }

        var wsScheme = baseUri.Scheme switch
        {
            "https" => "wss",
            "http" => "ws",
            "wss" => "wss",
            "ws" => "ws",
            _ => throw new InvalidOperationException($"Unsupported scheme: {baseUri.Scheme}")
        };

        var fullUri = new Uri(baseUri, pathAndQuery);
        var builder = new UriBuilder(fullUri)
        {
            Scheme = wsScheme
        };

        return builder.Uri;
    }

    private async Task<WebSocket> ConnectWebSocketAsync(Uri uri, CancellationToken cancellationToken)
    {
        if (_options.WebSocketConnector is not null)
        {
            return await _options.WebSocketConnector(uri, cancellationToken);
        }

        var socket = new ClientWebSocket();
        await socket.ConnectAsync(uri, cancellationToken);
        return socket;
    }

    private static string BuildQueryPath(string path, params (string Key, string? Value)[] queryParameters)
    {
        var filtered = queryParameters
            .Where(item => !string.IsNullOrWhiteSpace(item.Value))
            .Select(item => $"{Uri.EscapeDataString(item.Key)}={Uri.EscapeDataString(item.Value!)}")
            .ToArray();

        if (filtered.Length == 0)
        {
            return path;
        }

        return $"{path}?{string.Join("&", filtered)}";
    }

    private static void ThrowIfNullOrWhitespace(string? value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Value is required.", paramName);
        }
    }
}
