using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mafia.Server.ReferenceClient;

public sealed class ReferenceMcpStdioServer
{
    private const string ProtocolVersion = "2024-11-05";
    private readonly ReferenceMcpToolHost _toolHost;
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly string _serverName;
    private readonly string _serverVersion;

    public ReferenceMcpStdioServer(
        ReferenceMcpToolHost toolHost,
        Stream? input = null,
        Stream? output = null,
        string serverName = "mafia-reference-client-mcp",
        string serverVersion = "1.0.0",
        JsonSerializerOptions? jsonOptions = null)
    {
        _toolHost = toolHost ?? throw new ArgumentNullException(nameof(toolHost));
        _input = input ?? Console.OpenStandardInput();
        _output = output ?? Console.OpenStandardOutput();
        _serverName = serverName;
        _serverVersion = serverVersion;
        _jsonOptions = jsonOptions ?? ReferenceJson.Options;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var shouldExit = false;
        while (!cancellationToken.IsCancellationRequested && !shouldExit)
        {
            var payload = await ReadMessageAsync(_input, cancellationToken);
            if (payload is null)
            {
                return;
            }

            JsonDocument requestDocument;
            try
            {
                requestDocument = JsonDocument.Parse(payload);
            }
            catch (JsonException)
            {
                continue;
            }

            using (requestDocument)
            {
                var root = requestDocument.RootElement;
                if (!root.TryGetProperty("method", out var methodElement))
                {
                    continue;
                }

                var method = methodElement.GetString();
                if (string.IsNullOrWhiteSpace(method))
                {
                    continue;
                }

                var hasId = root.TryGetProperty("id", out var idElement);
                var id = hasId ? idElement.Clone() : default;
                var parameters = root.TryGetProperty("params", out var paramsElement)
                    ? paramsElement.Clone()
                    : default;

                switch (method)
                {
                    case "initialize":
                    {
                        if (hasId)
                        {
                            var result = BuildInitializeResult();
                            await WriteResultAsync(id, result, cancellationToken);
                        }

                        break;
                    }
                    case "ping":
                    {
                        if (hasId)
                        {
                            await WriteResultAsync(id, new JsonObject(), cancellationToken);
                        }

                        break;
                    }
                    case "tools/list":
                    {
                        if (hasId)
                        {
                            var result = BuildToolsListResult();
                            await WriteResultAsync(id, result, cancellationToken);
                        }

                        break;
                    }
                    case "tools/call":
                    {
                        if (!hasId)
                        {
                            break;
                        }

                        if (!TryGetToolCallParams(parameters, out var toolName, out var arguments))
                        {
                            await WriteErrorAsync(id, -32602, "Invalid tool call params.", cancellationToken);
                            break;
                        }

                        var toolResult = await _toolHost.CallToolAsync(toolName, arguments, cancellationToken);
                        var result = BuildToolCallResult(toolResult);
                        await WriteResultAsync(id, result, cancellationToken);
                        break;
                    }
                    case "notifications/initialized":
                        break;
                    case "shutdown":
                    {
                        if (hasId)
                        {
                            await WriteResultAsync(id, new JsonObject(), cancellationToken);
                        }

                        shouldExit = true;
                        break;
                    }
                    case "exit":
                        shouldExit = true;
                        break;
                    default:
                    {
                        if (hasId)
                        {
                            await WriteErrorAsync(id, -32601, $"Method not found: {method}", cancellationToken);
                        }

                        break;
                    }
                }
            }
        }
    }

    private JsonObject BuildInitializeResult()
        => new()
        {
            ["protocolVersion"] = ProtocolVersion,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject()
            },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = _serverName,
                ["version"] = _serverVersion
            }
        };

    private JsonObject BuildToolsListResult()
    {
        var tools = new JsonArray();
        foreach (var tool in _toolHost.Tools)
        {
            tools.Add(new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["inputSchema"] = tool.InputSchema.DeepClone()
            });
        }

        return new JsonObject
        {
            ["tools"] = tools
        };
    }

    private static JsonObject BuildToolCallResult(ReferenceMcpToolCallResult toolResult)
    {
        var result = new JsonObject
        {
            ["isError"] = toolResult.IsError,
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = toolResult.Message
                }
            }
        };

        if (toolResult.Data is not null)
        {
            result["structuredContent"] = toolResult.Data.DeepClone();
        }

        return result;
    }

    private static bool TryGetToolCallParams(JsonElement parameters, out string name, out JsonElement arguments)
    {
        name = string.Empty;
        arguments = default;

        if (parameters.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!parameters.TryGetProperty("name", out var nameElement) || nameElement.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        name = nameElement.GetString() ?? string.Empty;
        arguments = parameters.TryGetProperty("arguments", out var argsElement)
            ? argsElement.Clone()
            : JsonSerializer.SerializeToElement(new JsonObject());
        return !string.IsNullOrWhiteSpace(name);
    }

    private async Task WriteResultAsync(JsonElement id, JsonObject result, CancellationToken cancellationToken)
    {
        var response = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = CloneJsonElement(id),
            ["result"] = result
        };

        await WriteMessageAsync(_output, response, cancellationToken);
    }

    private async Task WriteErrorAsync(
        JsonElement id,
        int code,
        string message,
        CancellationToken cancellationToken)
    {
        var response = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = CloneJsonElement(id),
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message
            }
        };

        await WriteMessageAsync(_output, response, cancellationToken);
    }

    private async Task WriteMessageAsync(Stream output, JsonObject message, CancellationToken cancellationToken)
    {
        var payload = message.ToJsonString(_jsonOptions);
        var payloadBytes = Encoding.UTF8.GetBytes(payload);
        var header = Encoding.ASCII.GetBytes($"Content-Length: {payloadBytes.Length}\r\n\r\n");
        await output.WriteAsync(header, cancellationToken);
        await output.WriteAsync(payloadBytes, cancellationToken);
        await output.FlushAsync(cancellationToken);
    }

    private static async Task<string?> ReadMessageAsync(Stream input, CancellationToken cancellationToken)
    {
        var contentLength = -1;
        while (true)
        {
            var line = await ReadHeaderLineAsync(input, cancellationToken);
            if (line is null)
            {
                return null;
            }

            if (line.Length == 0)
            {
                break;
            }

            const string headerName = "Content-Length:";
            if (line.StartsWith(headerName, StringComparison.OrdinalIgnoreCase))
            {
                var rawValue = line[headerName.Length..].Trim();
                if (!int.TryParse(rawValue, out contentLength) || contentLength < 0)
                {
                    throw new InvalidOperationException("Invalid Content-Length header.");
                }
            }
        }

        if (contentLength < 0)
        {
            throw new InvalidOperationException("Missing Content-Length header.");
        }

        var buffer = new byte[contentLength];
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await input.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), cancellationToken);
            if (read == 0)
            {
                return null;
            }

            offset += read;
        }

        return Encoding.UTF8.GetString(buffer);
    }

    private static async Task<string?> ReadHeaderLineAsync(Stream input, CancellationToken cancellationToken)
    {
        var bytes = new List<byte>(128);
        var oneByte = new byte[1];
        while (true)
        {
            var read = await input.ReadAsync(oneByte.AsMemory(0, 1), cancellationToken);
            if (read == 0)
            {
                return bytes.Count == 0 ? null : Encoding.ASCII.GetString(bytes.ToArray()).TrimEnd('\r');
            }

            if (oneByte[0] == (byte)'\n')
            {
                return Encoding.ASCII.GetString(bytes.ToArray()).TrimEnd('\r');
            }

            bytes.Add(oneByte[0]);
        }
    }

    private static JsonNode? CloneJsonElement(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Undefined)
        {
            return null;
        }

        return JsonNode.Parse(element.GetRawText());
    }
}
