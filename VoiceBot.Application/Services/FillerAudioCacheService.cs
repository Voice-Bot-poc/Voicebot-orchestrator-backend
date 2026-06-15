using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NAudio.Wave;

namespace VoiceBot.Application.Services;

public sealed class FillerAudioCacheService : IHostedService
{
    private readonly ILogger<FillerAudioCacheService> _logger;
    private readonly IConfiguration _configuration;

    // Maps filename -> pre-decoded raw PCM48k bytes
    private readonly ConcurrentDictionary<string, byte[]> _pcmCache = new();

    private const int WebRtcOpusSampleRate = 48000;
    private const int MonoChannels = 1;

    private readonly (string[] Keywords, string Filename)[] _keywordMap =
    {
        (new[] { "book", "appointment" }, "please_wait.wav"),
        (new[] { "slot", "slots", "available" }, "checking_slots.wav"),
        (new[] { "reschedule" }, "looking_up.wav"),
        (new[] { "confirm" }, "booking_now.wav"),
        (new[] { "yes", "ok", "okay", "name" }, "one_moment.wav")
    };

    private readonly (string[] Keywords, string Filename)[] _hindiKeywordMap =
    {
        (new[] { "\u092c\u0941\u0915", "\u0905\u092a\u0949\u0907\u0902\u091f\u092e\u0947\u0902\u091f", "appointment", "book" }, "hi_please_wait.wav"),
        (new[] { "\u0938\u094d\u0932\u0949\u091f", "\u0909\u092a\u0932\u092c\u094d\u0927", "slot", "slots", "available" }, "hi_checking.wav"),
        (new[] { "\u0930\u093f\u0936\u0947\u0921\u094d\u092f\u0942\u0932", "reschedule" }, "hi_looking_up.wav"),
        (new[] { "\u0915\u0928\u094d\u092b\u0930\u094d\u092e", "confirm" }, "hi_processing.wav"),
        (new[] { "\u0939\u093e\u0901", "\u0920\u0940\u0915", "\u0928\u093e\u092e", "yes", "ok", "okay", "name" }, "hi_one_moment.wav")
    };

    private const string DefaultInstruction = "one_moment.wav";
    private const string HindiDefaultInstruction = "hi_one_moment.wav";
    private const string HoldTune = "hold.wav";

    public FillerAudioCacheService(ILogger<FillerAudioCacheService> logger, IConfiguration configuration)
    {
        _logger = logger;
        _configuration = configuration;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var audioDir = _configuration.GetValue<string>("VoiceBot:FillerAudioDirectory");

        if (string.IsNullOrWhiteSpace(audioDir) || !Directory.Exists(audioDir))
        {
            _logger.LogWarning("[FILLER CACHE] Filler audio directory not found or configured: '{Dir}'", audioDir);
            return Task.CompletedTask;
        }

        var wavFiles = Directory.GetFiles(audioDir, "*.wav");
        foreach (var wavFile in wavFiles)
        {
            try
            {
                var filename = Path.GetFileName(wavFile);
                var rawBytes = File.ReadAllBytes(wavFile);
                var pcm48k = ConvertToPcm48kMono16(rawBytes, filename);
                
                if (pcm48k.Length > 0)
                {
                    _pcmCache[filename] = pcm48k;
                    _logger.LogInformation("[FILLER CACHE] Pre-decoded {Filename}: {Bytes} PCM bytes", filename, pcm48k.Length);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[FILLER CACHE] Failed to load/decode filler file: {File}", wavFile);
            }
        }

        _logger.LogInformation("[FILLER CACHE] Successfully preloaded {Count} filler audio files.", _pcmCache.Count);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _pcmCache.Clear();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Returns the pre-decoded PCM bytes for the best matching instruction and the hold tune.
    /// Returns nulls if the cache is empty or files are missing.
    /// Selects the correct keyword map based on <paramref name="language"/>.
    /// </summary>
    public (byte[]? InstructionPcm, byte[]? HoldTunePcm) GetFillerPcm(string transcript, string language = "en")
    {
        if (_pcmCache.IsEmpty)
        {
            return (null, null);
        }

        var isHindi = string.Equals(language, "hi", StringComparison.OrdinalIgnoreCase);
        var activeKeywordMap = isHindi ? _hindiKeywordMap : _keywordMap;
        var defaultInstruction = isHindi ? HindiDefaultInstruction : DefaultInstruction;

        var words = transcript.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var matchedInstruction = defaultInstruction;

        foreach (var (keywords, filename) in activeKeywordMap)
        {
            if (words.Any(w => keywords.Contains(w)))
            {
                matchedInstruction = filename;
                break;
            }
        }

        _logger.LogInformation("[FILLER_SELECTED] language={Language} file={SelectedFiller}", language, matchedInstruction);

        _pcmCache.TryGetValue(matchedInstruction, out var instructionPcm);
        _pcmCache.TryGetValue(HoldTune, out var holdTunePcm);

        return (instructionPcm, holdTunePcm);
    }

    private byte[] ConvertToPcm48kMono16(byte[] audioBytes, string filenameForLog)
    {
        if (audioBytes.Length <= 44)
        {
            return Array.Empty<byte>();
        }

        using var wavStream = new MemoryStream(audioBytes);
        using var wavReader = new WaveFileReader(wavStream);

        if (wavReader.WaveFormat.SampleRate == WebRtcOpusSampleRate &&
            wavReader.WaveFormat.Channels == MonoChannels &&
            wavReader.WaveFormat.BitsPerSample == 16)
        {
            using var directPcm = new MemoryStream();
            var buffer = new byte[8192];
            int read;
            while ((read = wavReader.Read(buffer, 0, buffer.Length)) > 0)
            {
                directPcm.Write(buffer, 0, read);
            }
            return directPcm.ToArray();
        }

        var targetFormat = new WaveFormat(WebRtcOpusSampleRate, 16, MonoChannels);
        using var resampler = new MediaFoundationResampler(wavReader, targetFormat)
        {
            ResamplerQuality = 60
        };

        using var resampledPcm = new MemoryStream();
        var resampleBuffer = new byte[8192];
        int resampledRead;
        while ((resampledRead = resampler.Read(resampleBuffer, 0, resampleBuffer.Length)) > 0)
        {
            resampledPcm.Write(resampleBuffer, 0, resampledRead);
        }

        return resampledPcm.ToArray();
    }
}
