using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VoiceBot.Application.Interfaces;
using VoiceBot.Application.Options;

namespace VoiceBot.Infrastructure.ExternalApis;

public sealed class MetaApiService : IMetaApiService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IOptions<MetaApiOptions> _metaApiOptions;
    private readonly ILogger<MetaApiService> _logger;

    public MetaApiService(
        IHttpClientFactory httpClientFactory,
        IOptions<MetaApiOptions> metaApiOptions,
        ILogger<MetaApiService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _metaApiOptions = metaApiOptions;
        _logger = logger;
    }

    public async Task<bool> SendPreAcceptActionAsync(string callId, string sdpAnswer, CancellationToken cancellationToken = default)
    {
        var trimmedCallId = (callId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmedCallId))
        {
            _logger.LogError("MetaApiService: callId is empty; cannot send pre_accept.");
            return false;
        }

        if (string.IsNullOrWhiteSpace(sdpAnswer))
        {
            _logger.LogError("MetaApiService: sdpAnswer is empty; cannot send pre_accept for callId={CallId}.", trimmedCallId);
            return false;
        }

        var sanitizedSdp = EnsureCrLfSdp(sdpAnswer);
        var payload = new
        {
            messaging_product = "whatsapp",
            call_id = trimmedCallId,
            action = "pre_accept",
            session = new
            {
                sdp_type = "answer",
                sdp = sanitizedSdp
            }
        };

        var client = _httpClientFactory.CreateClient("MetaGraphApi");
        var options = _metaApiOptions.Value;
        var requestUri = BuildCallsRequestUri();
        var fullUrl = BuildFullUrl(client, requestUri);
        var payloadJson = JsonSerializer.Serialize(payload);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, requestUri)
            {
                Content = JsonContent.Create(payload)
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.AccessToken);

            _logger.LogInformation(
                "MetaApiService: sending pre_accept callId={CallId} url={Url} payload={Payload}",
                trimmedCallId,
                fullUrl,
                payloadJson);

            using var response = await client.SendAsync(request, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
            var fbTraceId = ExtractFbTraceId(responseBody);

            _logger.LogInformation(
                "MetaApiService: pre_accept response callId={CallId} status={Status} fbtrace_id={FbTraceId} body={Body}",
                trimmedCallId,
                (int)response.StatusCode,
                fbTraceId,
                responseBody);

            if (response.IsSuccessStatusCode)
            {
                return true;
            }

            _logger.LogWarning(
                "MetaApiService: pre_accept failed callId={CallId} status={Status} fbtrace_id={FbTraceId}",
                trimmedCallId,
                (int)response.StatusCode,
                fbTraceId);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "MetaApiService: exception sending pre_accept for callId={CallId}", trimmedCallId);
            return false;
        }
    }

    public async Task<bool> SendAnswerAsync(string callId, string sdpAnswer, CancellationToken cancellationToken = default)
    {
        return await SendPreAcceptActionAsync(callId, sdpAnswer, cancellationToken);
    }

    public async Task<bool> SendAcceptActionAsync(string callId, string sdpAnswer, CancellationToken cancellationToken = default)
    {
        var trimmedCallId = (callId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmedCallId))
        {
            _logger.LogError("MetaApiService: callId is empty; cannot send accept.");
            return false;
        }

        if (string.IsNullOrWhiteSpace(sdpAnswer))
        {
            _logger.LogError("MetaApiService: sdpAnswer is empty; cannot send accept for callId={CallId}.", trimmedCallId);
            return false;
        }

        var sanitizedSdp = EnsureCrLfSdp(sdpAnswer);

        var payload = new
        {
            messaging_product = "whatsapp",
            call_id = trimmedCallId,
            action = "accept",
            session = new
            {
                sdp_type = "answer",
                sdp = sanitizedSdp
            }
        };

        _logger.LogInformation("MetaApiService: sending ACCEPT action with session for callId={CallId}", trimmedCallId);
        var sent = await SendCallActionAsync(trimmedCallId, "accept", payload, cancellationToken);
        if (sent)
        {
            _logger.LogInformation("MetaApiService: ACCEPT action succeeded for callId={CallId}", trimmedCallId);
        }
        else
        {
            _logger.LogError("MetaApiService: ACCEPT action failed for callId={CallId}", trimmedCallId);
        }

        return sent;
    }

    public async Task<bool> SendAudioAsync(string callId, byte[] audioBytes, CancellationToken cancellationToken = default)
    {
        if (audioBytes is null || audioBytes.Length == 0)
        {
            _logger.LogWarning("MetaApiService: SendAudioAsync called with empty payload for callId={CallId}", callId);
            await Task.CompletedTask;
            return false;
        }

        var looksLikeWav = audioBytes.Length >= 12
            && audioBytes[0] == (byte)'R' && audioBytes[1] == (byte)'I' && audioBytes[2] == (byte)'F' && audioBytes[3] == (byte)'F'
            && audioBytes[8] == (byte)'W' && audioBytes[9] == (byte)'A' && audioBytes[10] == (byte)'V' && audioBytes[11] == (byte)'E';

        _logger.LogInformation(
            "MetaApiService: SendAudioAsync called for callId={CallId}, bytes={Bytes}, looksLikeWav={LooksLikeWav}. Outgoing call audio must be 48kHz Opus in 20ms packets and is sent over WebRTC path.",
            callId,
            audioBytes.Length,
            looksLikeWav);

        await Task.CompletedTask;
        return true;
    }

    public async Task<bool> NotifyDisconnectAsync(string callId, string reason, CancellationToken cancellationToken = default)
    {
        var trimmedCallId = (callId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmedCallId))
        {
            _logger.LogError("MetaApiService: callId is empty after trim; cannot send disconnect.");
            return false;
        }

        var payload = new
        {
            messaging_product = "whatsapp",
            call_id = trimmedCallId,
            action = "terminate"
        };

        return await SendCallActionAsync(trimmedCallId, "terminate", payload, cancellationToken);
    }

    private string BuildCallsRequestUri()
    {
        var options = _metaApiOptions.Value;
        if (string.IsNullOrWhiteSpace(options.PhoneNumberId))
        {
            throw new InvalidOperationException("Meta:Api:PhoneNumberId is required.");
        }

        return $"{options.ApiVersion}/{options.PhoneNumberId}/calls";
    }

    private static string BuildFullUrl(HttpClient client, string requestUri)
    {
        var baseUrl = client.BaseAddress?.ToString().TrimEnd('/') ?? string.Empty;
        return string.IsNullOrWhiteSpace(baseUrl) ? requestUri : $"{baseUrl}/{requestUri}";
    }

    private async Task<bool> SendCallActionAsync(
        string trimmedCallId,
        string action,
        object payload,
        CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient("MetaGraphApi");
        var options = _metaApiOptions.Value;
        var requestUri = BuildCallsRequestUri();
        var fullUrl = BuildFullUrl(client, requestUri);
        var payloadJson = JsonSerializer.Serialize(payload);

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, requestUri)
                {
                    Content = JsonContent.Create(payload)
                };

                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.AccessToken);

                _logger.LogInformation(
                    "MetaApiService: sending action callId={CallId} action={Action} attempt={Attempt} url={Url} payload={Payload}",
                    trimmedCallId,
                    action,
                    attempt,
                    fullUrl,
                    payloadJson);

                _logger.LogInformation("MetaApiService: final request URL={Url}", fullUrl);

                using var response = await client.SendAsync(request, cancellationToken);
                if (response.IsSuccessStatusCode)
                {
                    _logger.LogInformation(
                        "MetaApiService: action succeeded callId={CallId} action={Action} attempt={Attempt} url={Url}",
                        trimmedCallId,
                        action,
                        attempt,
                        fullUrl);
                    return true;
                }

                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                var fbTraceId = ExtractFbTraceId(body);
                _logger.LogWarning(
                    "MetaApiService: action failed callId={CallId} action={Action} status={Status} attempt={Attempt} url={Url} fbtrace_id={FbTraceId} body={Body}",
                    trimmedCallId,
                    action,
                    (int)response.StatusCode,
                    attempt,
                    fullUrl,
                    fbTraceId,
                    body);

                if ((int)response.StatusCode < 500)
                {
                    return false;
                }
            }
            catch (Exception ex) when (attempt < 3)
            {
                _logger.LogWarning(ex,
                    "MetaApiService: transient action failure callId={CallId} action={Action} attempt={Attempt} url={Url}",
                    trimmedCallId,
                    action,
                    attempt,
                    fullUrl);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), cancellationToken);
        }

        return false;
    }

    private static string? ExtractFbTraceId(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.TryGetProperty("error", out var errorElement) &&
                errorElement.TryGetProperty("fbtrace_id", out var traceIdElement))
            {
                return traceIdElement.GetString();
            }
        }
        catch
        {
            return null;
        }

        return null;
    }

    private static string EnsureCrLfSdp(string sdp)
    {
        if (string.IsNullOrWhiteSpace(sdp))
        {
            return string.Empty;
        }

        var normalized = sdp
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\r", "\n", StringComparison.Ordinal);

        var lines = normalized.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return string.Join("\r\n", lines) + "\r\n";
    }
}
