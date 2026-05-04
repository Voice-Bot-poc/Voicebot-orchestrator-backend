using Microsoft.AspNetCore.Mvc;
using VoiceBot.Application.Services;
using VoiceBot.Domain.Exceptions;
using VoiceBot.Domain.Models;
using Microsoft.AspNetCore.Http; // This provides IFormFile

namespace VoiceBot.API.Controllers;

public class AudioUploadRequest
{
    public IFormFile File { get; set; }
    public string SessionId { get; set; }
}

[ApiController]
[Route("api/[controller]")]
public class VoiceController : ControllerBase
{
    private readonly IVoiceOrchestrator _orchestrator;
    private readonly ILogger<VoiceController> _logger;

    public VoiceController(
        IVoiceOrchestrator orchestrator,
        ILogger<VoiceController> logger)
    {
        _orchestrator = orchestrator;
        _logger = logger;
    }

    /// <summary>
    /// Accepts an audio file and returns TTS audio.
    /// POST /api/voice/process
    /// </summary>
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

        if (string.IsNullOrEmpty(sessionId))
        {
            _logger.LogWarning("⚠️ Request received without a SessionID");
            // You can choose to return BadRequest or generate one here as a fallback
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
            SessionID =  sessionId
        };

        try
        {
            _logger.LogInformation("⚙️ Sending audio to orchestrator");

            var (_, text, audio) = await _orchestrator.ProcessAudioAsync(request);

            stopwatch.Stop();

            _logger.LogInformation(
                "✅ Processing completed in {ElapsedMs} ms | Text length: {TextLength} | Audio bytes: {AudioSize}",
                stopwatch.ElapsedMilliseconds,
                text?.Length ?? 0,
                audio?.Length ?? 0
            );

            return File(audio ?? Array.Empty<byte>(), "audio/mpeg");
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
}
 
