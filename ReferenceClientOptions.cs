using System.Net.WebSockets;

namespace Mafia.Server.ReferenceClient;

public sealed class ReferenceClientOptions
{
    public Uri? BaseUri { get; init; }
    public Func<Uri, CancellationToken, Task<WebSocket>>? WebSocketConnector { get; init; }
    public int SchemaVersion { get; init; } = 1;
}
