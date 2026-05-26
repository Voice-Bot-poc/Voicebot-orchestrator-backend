using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using System.Collections.Concurrent;
using VoiceBot.API.Contracts;
using VoiceBot.Application.Interfaces;
using VoiceBot.Application.Options;
using VoiceBot.Application.Services;
using VoiceBot.Domain.Exceptions;
using VoiceBot.Domain.Models;
using Microsoft.AspNetCore.Http; // This provides IFormFile

namespace VoiceBot.API.Controllers;

public class AudioUploadRequest
{
    public IFormFile? File { get; set; }
    public string? SessionId { get; set; }
    public string? PhoneNumber { get; set; }
}

[ApiController]
[Route("api/[controller]")]
public class VoiceController : ControllerBase
{
    private static readonly ConcurrentDictionary<string, byte> _activeCallIds = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, string> _callerNumbersByCallId = new(StringComparer.Ordinal);

    private readonly IVoiceOrchestrator _orchestrator;
    private readonly IWebRtcHandler _webRtcHandler;
    private readonly IMetaApiService _metaApiService;
    private readonly IOptions<MetaWebhookOptions> _metaWebhookOptions;
    private readonly ILogger<VoiceController> _logger;

    public VoiceController(
        IVoiceOrchestrator orchestrator,
        IWebRtcHandler webRtcHandler,
        IMetaApiService metaApiService,
        IOptions<MetaWebhookOptions> metaWebhookOptions,
        ILogger<VoiceController> logger)
    {
        _orchestrator = orchestrator;
        _webRtcHandler = webRtcHandler;
        _metaApiService = metaApiService;
        _metaWebhookOptions = metaWebhookOptions;
        _logger = logger;
    }

    /// <summary>
    /// Processes an audio file (upload flow) and returns LLM response plus TTS audio.
    /// IMPORTANT: This endpoint requires multipart/form-data, not application/json.
    /// </summary>
    /// <remarks>
    /// POST /api/voice/process
    ///
    /// Correct curl usage:
    /// curl -X POST "http://localhost:5292/api/voice/process" -F "File=@audio.wav" -F "SessionId=session-123"
    ///
    /// Incorrect usage:
    /// Content-Type: application/json with base64 payload.
    /// </remarks>
    [HttpPost("process")]
    [Consumes("multipart/form-data")]
    public async Task<IActionResult> ProcessAudio([FromForm] AudioUploadRequest req)
    {
        var file = req.File;
        var sessionId = req.SessionId;
        // ------------------------------------------------------------------
        // 📨 Request Validation
        // ------------------------------------------------------------------
        if (file == null || file.Length == 0)
        {
            _logger.LogWarning("⚠️ No audio file provided in request");
            return BadRequest(new { error = "No audio file provided." });
        }

        if (string.IsNullOrWhiteSpace(sessionId))
        {
            sessionId = Guid.NewGuid().ToString("N");
            _logger.LogWarning("⚠️ Request received without a SessionID. Generated sessionId={SessionId}", sessionId);
        }

        _logger.LogInformation("🎤 Received audio file: {FileName}, Size: {Size} bytes",
            file.FileName, file.Length);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        using var memoryStream = new MemoryStream();
        await file.CopyToAsync(memoryStream);

        var request = new AudioRequest
        {
            AudioData = memoryStream.ToArray(),
            FileName = file.FileName,
            SessionID = sessionId,
            PhoneNumber = NormalizePhoneNumber(req.PhoneNumber)
        };

        try
        {
            _logger.LogInformation("⚙️ Sending audio to orchestrator");

            var (query, text, audio) = await _orchestrator.ProcessAudioAsync(request);

            stopwatch.Stop();

            _logger.LogInformation(
                "✅ Processing completed in {ElapsedMs} ms | Text length: {TextLength} | Audio bytes: {AudioSize}",
                stopwatch.ElapsedMilliseconds,
                text?.Length ?? 0,
                audio?.Length ?? 0
            );

            return Ok(new
            {
                sessionId,                // echo back so the frontend can reuse it
                callerNumber = TryGetCallerNumber(sessionId),
                text,
                audioBase64 = Convert.ToBase64String(audio ?? Array.Empty<byte>()),
            });
        }
        catch (PipelineException ex)
        {
            stopwatch.Stop();

            _logger.LogWarning(
                "⚠️ PipelineException at stage {Stage}: {Detail} | Time: {ElapsedMs} ms",
                ex.Stage,
                ex.Detail,
                stopwatch.ElapsedMilliseconds
            );

            return BadRequest(new
            {
                stage = ex.Stage,
                detail = ex.Detail,
            });
        }
        catch (Exception ex)
        {
            stopwatch.Stop();

            _logger.LogError(ex,
                "❌ Unexpected error while processing audio | Time: {ElapsedMs} ms",
                stopwatch.ElapsedMilliseconds
            );

            throw; // let ASP.NET handle 500
        }
    }

    /// <summary>
    /// Meta webhook verification endpoint used by the dashboard subscription flow.
    /// </summary>
    [HttpGet("webhook/calls")]
    public IActionResult VerifyWebhook(
        [FromQuery(Name = "hub.mode")] string? mode,
        [FromQuery(Name = "hub.verify_token")] string? verifyToken,
        [FromQuery(Name = "hub.challenge")] string? challenge)
    {
        var expectedToken = _metaWebhookOptions.Value.VerificationToken;

        if (string.Equals(mode, "subscribe", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(verifyToken?.Trim(), expectedToken?.Trim(), StringComparison.Ordinal))
        {
            _logger.LogInformation("VoiceController: webhook verify succeeded.");
            return Content(challenge ?? string.Empty, "text/plain");
        }

        _logger.LogWarning("VoiceController: webhook verify failed.");
        return Forbid();
    }

    /// <summary>
    /// Legacy verification route kept for compatibility with old dashboard configuration.
    /// </summary>
    [HttpGet("/api/whatsapp/webhook")]
    public IActionResult VerifyWebhookLegacy(
        [FromQuery(Name = "hub.mode")] string? mode,
        [FromQuery(Name = "hub.verify_token")] string? verifyToken,
        [FromQuery(Name = "hub.challenge")] string? challenge)
    {
        return VerifyWebhook(mode, verifyToken, challenge);
    }

    /// <summary>
    /// Receives WhatsApp call lifecycle webhooks (offer, disconnect, status).
    /// Returns 200 immediately and processes signaling asynchronously.
    /// </summary>
    /// <remarks>
    /// POST /api/voice/webhook/calls
    ///
    /// Header: X-Webhook-Token: verification_token
    /// Content-Type: application/json
    ///
    /// Expected payload shape:
    /// {
    ///   "entry": [{
    ///     "changes": [{
    ///       "value": {
    ///         "calls": [{
    ///           "id": "call_12345",
    ///           "event": "offer|disconnect|status_update",
    ///           "session": {
    ///             "sdp_type": "offer",
    ///             "sdp": "v=0\\r\\no=..."
    ///           }
    ///         }]
    ///       }
    ///     }]
    ///   }]
    /// }
    /// </remarks>
    [HttpPost("webhook/calls")]
    public IActionResult HandleCallWebhook(
        [FromBody] MetaWebhookEnvelope payload,
        [FromHeader(Name = "X-Webhook-Token")] string? webhookToken)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        if (!IsWebhookAuthorized(webhookToken))
        {
            _logger.LogWarning("VoiceController: webhook authorization failed.");
            return Unauthorized();
        }

        var offer = payload.FindOffer();
        if (offer is not null)
        {
            var callId = offer.Id!;
            var remoteSdp = offer.Session!.Sdp!;
            
            // DEBUG: Log all phone fields from webhook
            _logger.LogInformation(
                "VoiceController: Raw webhook fields - From={From}, FromPhoneNumber={FromPhoneNumber}, Caller={Caller}, WaId={WaId}",
                offer.From ?? "(null)",
                offer.FromPhoneNumber ?? "(null)", 
                offer.Caller ?? "(null)",
                offer.WaId ?? "(null)");
            
            var callerNumber = offer.ExtractCallerNumber() ?? payload.FindCallerNumber();

            if (!string.IsNullOrWhiteSpace(callerNumber))
            {
                _callerNumbersByCallId[callId] = callerNumber;
            }

            if (!_activeCallIds.TryAdd(callId, 0))
            {
                _logger.LogWarning("VoiceController: duplicate webhook offer ignored callId={CallId}", callId);
                return Ok(new { accepted = true, callId, callerNumber, eventType = "offer_duplicate" });
            }

            _logger.LogInformation("VoiceController: webhook offer callId={CallId} caller={Caller}", callId, callerNumber ?? "(unknown)");

            _ = Task.Run(async () =>
            {
                var initStopwatch = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    await _webRtcHandler.InitializeSessionAsync(callId, remoteSdp, callerNumber);
                    _logger.LogInformation(
                        "VoiceController: InitializeSessionAsync completed callId={CallId} elapsedMs={ElapsedMs}",
                        callId,
                        initStopwatch.ElapsedMilliseconds);
                }
                catch (Exception ex)
                {
                    _activeCallIds.TryRemove(callId, out _);
                    _logger.LogError(ex, "VoiceController: async offer handling failed callId={CallId}", callId);
                }
            });

            _logger.LogInformation(
                "VoiceController: webhook offer accepted callId={CallId} caller={Caller} elapsedMs={ElapsedMs}",
                callId,
                callerNumber ?? "(unknown)",
                stopwatch.ElapsedMilliseconds);
            return Ok(new { accepted = true, callId, callerNumber, eventType = "offer" });
        }

        var disconnect = payload.FindDisconnectOrEnded();
        if (disconnect is not null && !string.IsNullOrWhiteSpace(disconnect.Id))
        {
            var callId = disconnect.Id!;
            _ = Task.Run(async () =>
            {
                try
                {
                    await _webRtcHandler.EndSessionAsync(callId, "meta_disconnect");
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "VoiceController: async disconnect handling failed callId={CallId}", callId);
                }
                finally
                {
                    _activeCallIds.TryRemove(callId, out _);
                    _callerNumbersByCallId.TryRemove(callId, out _);
                }
            });

            return Ok(new { accepted = true, callId, callerNumber = TryGetCallerNumber(callId), eventType = "disconnect" });
        }

        _logger.LogWarning(
            "VoiceController: webhook accepted but no actionable event found. entryCount={EntryCount} details={Details}",
            payload.Entry?.Count ?? 0,
            payload.GetDiagnosticsSummary());
        _logger.LogInformation(
            "VoiceController: webhook no-op elapsedMs={ElapsedMs}",
            stopwatch.ElapsedMilliseconds);
        return Ok(new { accepted = true, eventType = "ignored" });
    }

    /// <summary>
    /// Legacy POST route kept for compatibility with old dashboard configuration.
    /// </summary>
    [HttpPost("/api/whatsapp/webhook")]
    public IActionResult HandleCallWebhookLegacy(
        [FromBody] MetaWebhookEnvelope payload,
        [FromHeader(Name = "X-Webhook-Token")] string? webhookToken)
    {
        return HandleCallWebhook(payload, webhookToken);
    }

    /// <summary>
    /// Receives media chunks (base64 PCM/WAV) for an active call session.
    /// </summary>
    /// <remarks>
    /// POST /api/voice/webhook/calls/{callId}/media
    /// Content-Type: application/json
    ///
    /// Expected payload shape:
    /// {
    ///   "audio_data": "base64_encoded_pcm_bytes",
    ///   "sample_rate": 16000,
    ///   "duration_ms": 2500
    /// }
    /// </remarks>
    [HttpPost("webhook/calls/{callId}/media")]
    public async Task<IActionResult> ReceiveCallMedia(string callId, [FromBody] MetaMediaPayload payload)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        if (!_webRtcHandler.GetSessionState(callId)?.IsActive ?? true)
        {
            _logger.LogWarning("VoiceController: media received for unknown callId={CallId}", callId);
            return NotFound(new { error = "session_not_found" });
        }

        if (string.IsNullOrWhiteSpace(payload.AudioData))
        {
            return BadRequest(new { error = "audio_data is required" });
        }

        byte[] audioBytes;
        try
        {
            audioBytes = Convert.FromBase64String(payload.AudioData);
        }
        catch (FormatException)
        {
            return BadRequest(new { error = "audio_data must be valid base64" });
        }

        await _webRtcHandler.HandleIncomingAudioAsync(callId, audioBytes, payload.SampleRate);
        _logger.LogInformation(
            "VoiceController: media ingested callId={CallId} bytes={Bytes} sampleRate={SampleRate} elapsedMs={ElapsedMs}",
            callId,
            audioBytes.Length,
            payload.SampleRate,
            stopwatch.ElapsedMilliseconds);
        return Ok(new { accepted = true, bytes = audioBytes.Length });
    }

    private bool IsWebhookAuthorized(string? providedToken)
    {
        var expectedToken = _metaWebhookOptions.Value.VerificationToken;
        if (string.IsNullOrWhiteSpace(expectedToken))
        {
            return true;
        }

        var expectedTrimmed = expectedToken.Trim();
        var providedTrimmed = providedToken?.Trim();

        if (string.IsNullOrWhiteSpace(providedTrimmed))
        {
            _logger.LogWarning(
                "VoiceController: X-Webhook-Token header missing; skipping header token check. Configure Meta signature validation (X-Hub-Signature-256) for production hardening.");
            return true;
        }

        var authorized = string.Equals(providedTrimmed, expectedTrimmed, StringComparison.Ordinal);

        if (!authorized)
        {
            _logger.LogWarning(
                "VoiceController: webhook token mismatch expected={ExpectedFingerprint} provided={ProvidedFingerprint}",
                FingerprintToken(expectedTrimmed),
                FingerprintToken(providedTrimmed));
        }

        return authorized;
    }

    private static string? TryGetCallerNumber(string? callId)
    {
        if (string.IsNullOrWhiteSpace(callId))
        {
            return null;
        }

        return _callerNumbersByCallId.TryGetValue(callId, out var number)
            ? number
            : null;
    }

    private static string NormalizePhoneNumber(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith("voice:", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "Unknown", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        if (trimmed.Any(char.IsLetter))
        {
            return string.Empty;
        }

        var digitsOnly = new string(trimmed.Where(char.IsDigit).ToArray());
        return digitsOnly.Length is >= 10 and <= 15 ? digitsOnly : string.Empty;
    }

    private static string FingerprintToken(string? token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return "(null)";
        }

        if (token.Length <= 3)
        {
            return token;
        }

        return token[..3];
    }
}
 
