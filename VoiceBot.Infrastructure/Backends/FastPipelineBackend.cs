using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using VoiceBot.Application.Interfaces;
using VoiceBot.Domain.Exceptions;

namespace VoiceBot.Infrastructure.Backends;

public sealed class FastPipelineBackend : ILlmBackend
{
    private readonly HttpClient _http;
    private readonly ILogger<FastPipelineBackend> _logger;

    public FastPipelineBackend(HttpClient http, ILogger<FastPipelineBackend> logger)
    {
        _http = http;
        _logger = logger;
    }

    public async Task<LlmBackendResponse> ProcessAsync(
        string sessionId,
        byte[] audioBytes,
        string audioFileName,
        CancellationToken ct = default)
    {
        _logger.LogInformation(
            "FastPipelineBackend: sending {Bytes} bytes, session={Session}, file={File}",
            audioBytes.Length, sessionId, audioFileName);

        var wsUri = BuildWebSocketUri();

        using var ws = new ClientWebSocket();

        try
        {
            await ws.ConnectAsync(wsUri, ct);

            await ws.SendAsync(
                audioBytes,
                WebSocketMessageType.Binary,
                endOfMessage: true,
                cancellationToken: ct);

            var controlBytes = Encoding.UTF8.GetBytes("""{"type":"end_of_utterance"}""");
            await ws.SendAsync(
                controlBytes,
                WebSocketMessageType.Text,
                endOfMessage: true,
                cancellationToken: ct);

            string? turnId = null;
            byte[]? responseAudio = null;

            while (ws.State == WebSocketState.Open && responseAudio is null)
            {
                var message = await ReceiveMessageAsync(ws, ct);

                if (message.MessageType == WebSocketMessageType.Close)
                    break;

                if (message.MessageType == WebSocketMessageType.Text)
                {
                    var text = Encoding.UTF8.GetString(message.Payload);
                    using var doc = JsonDocument.Parse(text);

                    if (doc.RootElement.TryGetProperty("type", out var type)
                        && type.GetString() == "turn_id"
                        && doc.RootElement.TryGetProperty("turn_id", out var id))
                    {
                        turnId = id.GetString();
                        _logger.LogInformation(
                            "FastPipelineBackend: received Python turn_id={TurnId}, session={Session}",
                            turnId,
                            sessionId);
                    }

                    continue;
                }

                if (message.MessageType == WebSocketMessageType.Binary)
                    responseAudio = message.Payload;
            }

            if (responseAudio is null)
                throw new PipelineException("websocket", "Python pipeline closed without returning audio.");

            if (ws.State == WebSocketState.Open || ws.State == WebSocketState.CloseReceived)
            {
                await ws.CloseAsync(
                    WebSocketCloseStatus.NormalClosure,
                    "turn complete",
                    CancellationToken.None);
            }

            return new LlmBackendResponse(
                Transcript: string.Empty,
                ResponseText: string.Empty,
                AudioBytes: responseAudio,
                AudioFormat: "mp3",
                LatencyMs: new Dictionary<string, int>());
        }
        catch (WebSocketException ex)
        {
            _logger.LogError(ex, "FastPipelineBackend: WebSocket connection failed.");
            throw new PipelineException("websocket", "The Python pipeline service is unreachable.", ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "FastPipelineBackend: WebSocket request timed out.");
            throw new PipelineException("websocket", "The Python pipeline service timed out.", ex);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "FastPipelineBackend: unexpected text frame from Python service.");
            throw new PipelineException("websocket", "Unexpected control message from pipeline service.", ex);
        }
    }

    private Uri BuildWebSocketUri()
    {
        var baseAddress = _http.BaseAddress
            ?? throw new PipelineException("configuration", "PythonPipeline BaseAddress is not configured.");

        var httpUri = new Uri(baseAddress, "/ws/session");
        var builder = new UriBuilder(httpUri)
        {
            Scheme = httpUri.Scheme == Uri.UriSchemeHttps ? "wss" : "ws",
        };

        return builder.Uri;
    }

    private static async Task<(WebSocketMessageType MessageType, byte[] Payload)> ReceiveMessageAsync(
        ClientWebSocket ws,
        CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var memory = new MemoryStream();
        WebSocketReceiveResult result;

        do
        {
            result = await ws.ReceiveAsync(buffer, ct);

            if (result.Count > 0)
                memory.Write(buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);

        return (result.MessageType, memory.ToArray());
    }
}
