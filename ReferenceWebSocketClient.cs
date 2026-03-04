using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Mafia.Server.ReferenceClient;

public sealed class ReferenceWebSocketClient : IAsyncDisposable
{
    private readonly WebSocket _socket;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly Channel<ServerMessage> _messages;
    private readonly List<ServerMessage> _backlog = new();
    private readonly object _backlogLock = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _receiveLoop;
    private long _lastSeenSeq;

    public ReferenceWebSocketClient(WebSocket socket, JsonSerializerOptions? jsonOptions = null)
    {
        _socket = socket ?? throw new ArgumentNullException(nameof(socket));
        _jsonOptions = jsonOptions ?? ReferenceJson.Options;
        _messages = Channel.CreateUnbounded<ServerMessage>();
        _receiveLoop = Task.Run(ReceiveLoopAsync);
    }

    public long LastSeenSeq => Interlocked.Read(ref _lastSeenSeq);

    public async Task SendCommandAsync(CommandEnvelope envelope, CancellationToken cancellationToken = default)
    {
        var json = JsonSerializer.Serialize(envelope, _jsonOptions);
        var buffer = Encoding.UTF8.GetBytes(json);
        await _socket.SendAsync(buffer, WebSocketMessageType.Text, true, cancellationToken);
    }

    public async Task<SnapshotEnvelope> WaitForSnapshotAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var message = await WaitForAsync(m => m.Kind == ServerMessageKind.Snapshot, timeout, cancellationToken);
        return message.Snapshot!;
    }

    public async Task<ClientEventEnvelope> WaitForClientEventAsync(string type, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var message = await WaitForAsync(
            m => m.Kind == ServerMessageKind.ClientEvent
                 && string.Equals(m.ClientEvent!.Type, type, StringComparison.Ordinal),
            timeout,
            cancellationToken);
        return message.ClientEvent!;
    }

    public async Task<ErrorEnvelope> WaitForErrorAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var message = await WaitForAsync(m => m.Kind == ServerMessageKind.Error, timeout, cancellationToken);
        return message.Error!;
    }

    public Task<ServerMessage> ReadNextAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        => WaitForAsync(_ => true, timeout, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        _shutdown.Cancel();
        try
        {
            await _receiveLoop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            try
            {
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "closed", CancellationToken.None);
            }
            catch (WebSocketException)
            {
                _socket.Abort();
            }
        }

        _shutdown.Dispose();
        _socket.Dispose();
    }

    private async Task ReceiveLoopAsync()
    {
        try
        {
            while (!_shutdown.IsCancellationRequested && _socket.State == WebSocketState.Open)
            {
                var json = await ReceiveTextAsync(_shutdown.Token);
                if (json is null)
                {
                    break;
                }

                var message = ParseMessage(json);
                UpdateLastSeen(message);
                await _messages.Writer.WriteAsync(message, _shutdown.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _messages.Writer.TryComplete();
        }
    }

    private async Task<ServerMessage> WaitForAsync(
        Func<ServerMessage, bool> predicate,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (TryDequeueBacklog(predicate, out var backlogMessage))
        {
            return backlogMessage;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        timeoutCts.CancelAfter(timeout);

        try
        {
            while (await _messages.Reader.WaitToReadAsync(timeoutCts.Token))
            {
                while (_messages.Reader.TryRead(out var message))
                {
                    if (predicate(message))
                    {
                        return message;
                    }

                    AddToBacklog(message);
                }
            }
        }
        catch (OperationCanceledException) when (
            timeoutCts.IsCancellationRequested
            && !cancellationToken.IsCancellationRequested
            && !_shutdown.IsCancellationRequested)
        {
            // Timeout for this wait operation is not a connection failure.
            throw new TimeoutException("Timed out waiting for message.");
        }

        throw new TimeoutException("Timed out waiting for message.");
    }

    private bool TryDequeueBacklog(Func<ServerMessage, bool> predicate, out ServerMessage message)
    {
        lock (_backlogLock)
        {
            var index = _backlog.FindIndex(item => predicate(item));
            if (index >= 0)
            {
                message = _backlog[index];
                _backlog.RemoveAt(index);
                return true;
            }
        }

        message = default!;
        return false;
    }

    private void AddToBacklog(ServerMessage message)
    {
        lock (_backlogLock)
        {
            _backlog.Add(message);
        }
    }

    private void UpdateLastSeen(ServerMessage message)
    {
        if (message.Kind == ServerMessageKind.ClientEvent && message.ClientEvent is not null)
        {
            var current = Interlocked.Read(ref _lastSeenSeq);
            var updated = Math.Max(current, message.ClientEvent.Seq);
            Interlocked.Exchange(ref _lastSeenSeq, updated);
        }
        else if (message.Kind == ServerMessageKind.Snapshot && message.Snapshot is not null)
        {
            var current = Interlocked.Read(ref _lastSeenSeq);
            var updated = Math.Max(current, message.Snapshot.SnapshotSeq);
            Interlocked.Exchange(ref _lastSeenSeq, updated);
        }
    }

    private ServerMessage ParseMessage(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.TryGetProperty("snapshotSeq", out _))
        {
            var snapshot = JsonSerializer.Deserialize<SnapshotEnvelope>(json, _jsonOptions);
            return new ServerMessage(ServerMessageKind.Snapshot, json, snapshot, null, null);
        }

        if (root.TryGetProperty("seq", out _) && root.TryGetProperty("type", out _))
        {
            var clientEvent = JsonSerializer.Deserialize<ClientEventEnvelope>(json, _jsonOptions);
            return new ServerMessage(ServerMessageKind.ClientEvent, json, null, clientEvent, null);
        }

        if (root.TryGetProperty("code", out _))
        {
            var error = JsonSerializer.Deserialize<ErrorEnvelope>(json, _jsonOptions);
            return new ServerMessage(ServerMessageKind.Error, json, null, null, error);
        }

        return new ServerMessage(ServerMessageKind.Unknown, json, null, null, null);
    }

    private async Task<string?> ReceiveTextAsync(CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            using var stream = new MemoryStream();
            while (true)
            {
                var result = await _socket.ReceiveAsync(buffer, cancellationToken);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }

                if (result.MessageType != WebSocketMessageType.Text)
                {
                    return null;
                }

                if (result.Count > 0)
                {
                    stream.Write(buffer, 0, result.Count);
                }

                if (result.EndOfMessage)
                {
                    break;
                }
            }

            return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
