using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Reflection;
using System.Linq.Expressions;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Concentus.Enums;
using Concentus.Structs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NAudio.Wave;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;
using VoiceBot.Application.Interfaces;
using VoiceBot.Application.Models;
using VoiceBot.Application.Options;
using VoiceBot.Domain.Models;
using StackExchange.Redis;

namespace VoiceBot.Application.Services;

internal enum TurnOwner
{
    None,
    User,
    Assistant
}

internal enum UtteranceLifecycle
{
    Idle,
    Listening,
    SpeechDetected,
    Speaking,
    Finalized
}

internal enum InterruptReason
{
    BargeIn,
    TtsReady,
    Error
}

internal enum PlaybackItemType
{
    TTS,
    Instruction,
    HoldTune
}

public sealed class WebRtcHandler : IWebRtcHandler
{
    private const int WebRtcOpusSampleRate = 48000;
    private const int PipelinePcmSampleRate = 16000;
    private static readonly int WebRtcOpusChannels = 2;
    private const int MonoChannels = 1;
    private const int MinPipelineChunkBytes = 160000;

    private sealed class PeerSession
    {
        public required string CallId { get; init; }
        public required RTCPeerConnection PeerConnection { get; init; }
        public required OpusDecoder OpusDecoder { get; init; }
        public required Channel<IncomingOpusFrame> InputQueue { get; init; }
        public required Channel<PipelineChunk> PipelineQueue { get; init; }
        public required Channel<TtsPlaybackItem> OutputQueue { get; init; }
        public required RealtimeTurnManager TurnManager { get; init; }
        public required BargeInDetector BargeInDetector { get; init; }
        public required UtteranceTurnDetector UtteranceDetector { get; init; }
        public required EchoSuppressor EchoSuppressor { get; init; }
        public CancellationTokenSource SessionCts { get; } = new();
        public short[] Pcm48kBuffer { get; } = ArrayPool<short>.Shared.Rent(11520);
        public short[] Pcm16kBuffer { get; } = ArrayPool<short>.Shared.Rent(1920);
        public object DecodeLock { get; } = new();
        public object PlaybackLock { get; } = new();
        public Task? InputLoop { get; set; }
        public Task? TurnLoop { get; set; }
        public Task? OutputLoop { get; set; }
        public CancellationTokenSource? PlaybackCts { get; set; }
        public TtsPlaybackItem? CurrentPlaybackItem { get; set; }
        public byte[]? CachedHoldTunePcm { get; set; }
        public int HoldTuneOffset { get; set; }
        public double LastOutboundRms { get; set; }
        public long LastOutboundTicks { get; set; }
        public short[] LastOutbound16kFrame { get; } = new short[320];
        public int LastOutbound16kLength { get; set; }
        public object EchoReferenceLock { get; } = new();
        public long InboundRtpPackets;
        public long DecodedPcmFrames;
        public long OutboundRtpPackets;

        public void DisposeBuffers()
        {
            ArrayPool<short>.Shared.Return(Pcm48kBuffer);
            ArrayPool<short>.Shared.Return(Pcm16kBuffer);
            SessionCts.Dispose();
            PlaybackCts?.Dispose();
        }
    }

    private sealed record IncomingOpusFrame(byte[] Payload, ushort SequenceNumber, uint Timestamp, uint Ssrc);

    private sealed record PipelineChunk(int ChunkNumber, byte[] AudioBytes);

    private sealed record TtsPlaybackItem(int ChunkNumber, byte[] AudioBytes, string? Text = null, PlaybackItemType ItemType = PlaybackItemType.TTS, bool IsPcm = false)
    {
        public static TtsPlaybackItem FromAudio(int chunkNumber, byte[] audioBytes, PlaybackItemType itemType = PlaybackItemType.TTS)
            => new(chunkNumber, audioBytes, ItemType: itemType);

        public static TtsPlaybackItem FromText(int chunkNumber, string text, PlaybackItemType itemType = PlaybackItemType.TTS)
            => new(chunkNumber, Array.Empty<byte>(), text, itemType);

        public static TtsPlaybackItem FromPcm(int chunkNumber, byte[] pcmBytes, PlaybackItemType itemType = PlaybackItemType.TTS)
            => new(chunkNumber, pcmBytes, ItemType: itemType, IsPcm: true);
    }

    private readonly record struct FinalizedUtterance(byte[] AudioBytes, int DurationMs, string Reason);

    private readonly record struct BargeInDecision(
        bool HasSpeech,
        bool IsInterruption,
        double WebRtcRatio,
        double SileroScore,
        double Rms,
        string Reason);

    private readonly record struct EchoSuppressionDecision(
        bool SuppressVad,
        bool IsLikelyEcho,
        bool NearEndSpeech,
        double InboundRms,
        double OutboundRms,
        double Correlation,
        double AppliedAttenuation,
        string Reason);

    private readonly record struct IceCandidateInfo(string Type, string Ip, int Port, string Protocol);

    private readonly record struct IceGatheringResult(bool Completed, bool HasSrflxOrRelay, IReadOnlyList<IceCandidateInfo> Candidates);

    private sealed class RealtimeTurnManager
    {
        private readonly object _gate = new();

        public bool UserSpeaking { get; private set; }

        public bool AiSpeaking { get; private set; }

        public TurnOwner CurrentOwner { get; private set; } = TurnOwner.None;

        public long Interruptions { get; private set; }

        public bool IsUserSpeaking
        {
            get
            {
                lock (_gate)
                {
                    return UserSpeaking;
                }
            }
        }

        public bool IsAiSpeaking
        {
            get
            {
                lock (_gate)
                {
                    return AiSpeaking;
                }
            }
        }

        public bool MarkUserSpeech(bool isSpeaking, bool isInterruption)
        {
            lock (_gate)
            {
                UserSpeaking = isSpeaking;

                if (isSpeaking)
                {
                    CurrentOwner = TurnOwner.User;
                    if (isInterruption && AiSpeaking)
                    {
                        Interruptions++;
                        AiSpeaking = false;
                    }
                }
                else if (!AiSpeaking)
                {
                    CurrentOwner = TurnOwner.None;
                }

                return isInterruption;
            }
        }

        public void BeginAssistantWork()
        {
            lock (_gate)
            {
                if (!UserSpeaking)
                {
                    CurrentOwner = TurnOwner.Assistant;
                }
            }
        }

        public void BeginAssistantSpeech()
        {
            lock (_gate)
            {
                AiSpeaking = true;
                CurrentOwner = TurnOwner.Assistant;
            }
        }

        public void CompleteAssistantSpeech()
        {
            lock (_gate)
            {
                AiSpeaking = false;
                CurrentOwner = UserSpeaking ? TurnOwner.User : TurnOwner.None;
            }
        }

        public void CancelAssistantSpeech()
        {
            lock (_gate)
            {
                AiSpeaking = false;
                CurrentOwner = UserSpeaking ? TurnOwner.User : TurnOwner.None;
            }
        }
    }

    private sealed class BargeInDetector
    {
        private const int SampleRate = PipelinePcmSampleRate;
        private const int WebRtcFrameSamples = SampleRate / 100; // 10ms.
        private readonly WebRtcOptions _options;
        private readonly SileroVadConfirmation _silero;
        private int _sustainedSpeechMs;
        private long _lastInterruptionTicks;

        public BargeInDetector(WebRtcOptions options)
        {
            _options = options;
            _silero = new SileroVadConfirmation(options.BargeInSileroSpeechThreshold);
        }

        public BargeInDecision Process(
            ReadOnlySpan<short> pcm16k,
            bool aiSpeaking,
            double lastOutboundRms,
            long lastOutboundTicks)
        {
            if (!_options.BargeInEnabled || pcm16k.IsEmpty)
            {
                ResetSpeech();
                return new BargeInDecision(false, false, 0, 0, 0, "disabled_or_empty");
            }

            var metrics = Analyze(pcm16k);
            var webRtcRatio = ComputeWebRtcRatio(pcm16k);
            var webRtcSpeech = webRtcRatio >= _options.BargeInWebRtcSpeechRatio;
            var sileroScore = _silero.Score(pcm16k, metrics.Rms, metrics.VoicedRatio, metrics.ZeroCrossingRate);
            var sileroSpeech = sileroScore >= _options.BargeInSileroSpeechThreshold;
            var leakedPlayback = IsLikelyPlaybackLeakage(metrics.Rms, lastOutboundRms, lastOutboundTicks);
            var speech = webRtcSpeech && sileroSpeech && !leakedPlayback;

            if (speech)
            {
                _sustainedSpeechMs = Math.Min(2000, _sustainedSpeechMs + SamplesToMs(pcm16k.Length));
            }
            else
            {
                ResetSpeech();
            }

            var nowTicks = Environment.TickCount64;
            var cooldownElapsed = unchecked(nowTicks - _lastInterruptionTicks) >= _options.BargeInCooldownMs;
            var sustained = _sustainedSpeechMs >= _options.BargeInMinSpeechMs;
            var interruption = aiSpeaking && sustained && cooldownElapsed;

            if (interruption)
            {
                _lastInterruptionTicks = nowTicks;
                _sustainedSpeechMs = 0;
            }

            var reason = leakedPlayback
                ? "playback_leakage"
                : !webRtcSpeech
                    ? "webrtc_reject"
                    : !sileroSpeech
                        ? "silero_reject"
                        : sustained
                            ? "sustained_speech"
                            : "speech_warmup";

            return new BargeInDecision(speech, interruption, webRtcRatio, sileroScore, metrics.Rms, reason);
        }

        private void ResetSpeech()
        {
            _sustainedSpeechMs = 0;
        }

        private bool IsLikelyPlaybackLeakage(double inboundRms, double lastOutboundRms, long lastOutboundTicks)
        {
            if (lastOutboundRms <= 0 || inboundRms <= 0)
            {
                return false;
            }

            var recentPlayback = unchecked(Environment.TickCount64 - lastOutboundTicks) <= 120;
            if (!recentPlayback)
            {
                return false;
            }

            return inboundRms < lastOutboundRms * _options.BargeInLeakageSuppressionRatio;
        }

        private static int SamplesToMs(int samples)
            => Math.Max(1, samples * 1000 / SampleRate);

        private static double ComputeWebRtcRatio(ReadOnlySpan<short> samples)
        {
            var frames = 0;
            var speechFrames = 0;

            for (var offset = 0; offset + WebRtcFrameSamples <= samples.Length; offset += WebRtcFrameSamples)
            {
                frames++;
                if (LooksLikeWebRtcSpeech(samples.Slice(offset, WebRtcFrameSamples)))
                {
                    speechFrames++;
                }
            }

            return frames == 0 ? 0 : speechFrames / (double)frames;
        }

        private static bool LooksLikeWebRtcSpeech(ReadOnlySpan<short> frame)
        {
            var metrics = Analyze(frame);
            return metrics.Rms >= 380
                   && metrics.VoicedRatio >= 0.06
                   && metrics.ZeroCrossingRate is >= 0.015 and <= 0.32;
        }

        private static AudioMetrics Analyze(ReadOnlySpan<short> samples)
        {
            if (samples.IsEmpty)
            {
                return new AudioMetrics(0, 0, 0);
            }

            long energy = 0;
            var voiced = 0;
            var zeroCrossings = 0;
            var previous = samples[0];

            for (var i = 0; i < samples.Length; i++)
            {
                var sample = samples[i];
                var absolute = Math.Abs(sample);
                energy += sample * sample;

                if (absolute > 650)
                {
                    voiced++;
                }

                if (i > 0 && Math.Sign(previous) != Math.Sign(sample))
                {
                    zeroCrossings++;
                }

                previous = sample;
            }

            var rms = Math.Sqrt(energy / (double)samples.Length);
            return new AudioMetrics(
                rms,
                voiced / (double)samples.Length,
                zeroCrossings / (double)Math.Max(1, samples.Length - 1));
        }

        private readonly record struct AudioMetrics(double Rms, double VoicedRatio, double ZeroCrossingRate);
    }

    private sealed class EchoSuppressor
    {
        private readonly WebRtcOptions _options;
        private long _lastEchoSuppressionTicks;

        public EchoSuppressor(WebRtcOptions options)
        {
            _options = options;
        }

        public EchoSuppressionDecision Process(
            Span<short> inboundPcm16k,
            bool aiSpeaking,
            double lastOutboundRms,
            long lastOutboundTicks,
            ReadOnlySpan<short> outboundReference16k)
        {
            if (!_options.EchoSuppressionEnabled || inboundPcm16k.IsEmpty)
            {
                return new EchoSuppressionDecision(false, false, false, ComputeRms(inboundPcm16k), lastOutboundRms, 0, 1, "disabled_or_empty");
            }

            var inboundRms = ComputeRms(inboundPcm16k);
            var nowTicks = Environment.TickCount64;
            var recentPlayback = unchecked(nowTicks - lastOutboundTicks) <= _options.EchoReferenceWindowMs;
            if (!aiSpeaking || !recentPlayback || lastOutboundRms <= 0)
            {
                return new EchoSuppressionDecision(false, false, false, inboundRms, lastOutboundRms, 0, 1, "no_recent_playback");
            }

            var correlation = ComputeCorrelation(inboundPcm16k, outboundReference16k);
            var rmsRatio = inboundRms / Math.Max(1.0, lastOutboundRms);
            var nearEndSpeech = rmsRatio >= _options.NearEndSpeechRmsRatio
                                && correlation < Math.Min(0.92, _options.EchoCorrelationThreshold + 0.22);
            var likelyEcho = !nearEndSpeech
                             && correlation >= _options.EchoCorrelationThreshold
                             && rmsRatio <= _options.EchoLeakageRmsRatio;

            if (!likelyEcho)
            {
                return new EchoSuppressionDecision(false, false, nearEndSpeech, inboundRms, lastOutboundRms, correlation, 1, nearEndSpeech ? "near_end_speech" : "not_echo");
            }

            var attenuation = Math.Clamp(_options.EchoAttenuationFactor, 0.0, 1.0);
            ApplyAttenuation(inboundPcm16k, attenuation);
            _lastEchoSuppressionTicks = nowTicks;

            return new EchoSuppressionDecision(
                SuppressVad: true,
                IsLikelyEcho: true,
                NearEndSpeech: false,
                InboundRms: inboundRms,
                OutboundRms: lastOutboundRms,
                Correlation: correlation,
                AppliedAttenuation: attenuation,
                Reason: "correlated_playback_leakage");
        }

        public bool IsRecentlySuppressingEcho()
            => unchecked(Environment.TickCount64 - _lastEchoSuppressionTicks) <= _options.EchoReferenceWindowMs;

        private static void ApplyAttenuation(Span<short> samples, double factor)
        {
            for (var i = 0; i < samples.Length; i++)
            {
                samples[i] = (short)Math.Clamp((int)Math.Round(samples[i] * factor), short.MinValue, short.MaxValue);
            }
        }

        private static double ComputeRms(ReadOnlySpan<short> samples)
        {
            if (samples.IsEmpty)
            {
                return 0;
            }

            double energy = 0;
            for (var i = 0; i < samples.Length; i++)
            {
                energy += samples[i] * samples[i];
            }

            return Math.Sqrt(energy / samples.Length);
        }

        private static double ComputeCorrelation(ReadOnlySpan<short> inbound, ReadOnlySpan<short> outbound)
        {
            var count = Math.Min(inbound.Length, outbound.Length);
            if (count < 80)
            {
                return 0;
            }

            double dot = 0;
            double inboundEnergy = 0;
            double outboundEnergy = 0;

            for (var i = 0; i < count; i++)
            {
                var x = inbound[i];
                var y = outbound[i];
                dot += x * y;
                inboundEnergy += x * x;
                outboundEnergy += y * y;
            }

            if (inboundEnergy <= 0 || outboundEnergy <= 0)
            {
                return 0;
            }

            return Math.Abs(dot / Math.Sqrt(inboundEnergy * outboundEnergy));
        }
    }

    private sealed class SileroVadConfirmation
    {
        private readonly double _threshold;

        public SileroVadConfirmation(double threshold)
        {
            _threshold = threshold;
        }

        public double Score(ReadOnlySpan<short> pcm16k, double rms, double voicedRatio, double zeroCrossingRate)
        {
            if (pcm16k.Length < 160)
            {
                return 0;
            }

            var rmsScore = Clamp01((rms - 280) / 1250);
            var voicedScore = Clamp01((voicedRatio - 0.035) / 0.22);
            var zcrScore = zeroCrossingRate is >= 0.015 and <= 0.30 ? 1.0 : 0.25;
            var score = (0.52 * rmsScore) + (0.34 * voicedScore) + (0.14 * zcrScore);

            return score >= _threshold ? score : score * 0.92;
        }

        private static double Clamp01(double value)
            => value < 0 ? 0 : value > 1 ? 1 : value;
    }

    private sealed class UtteranceTurnDetector
    {
        private readonly WebRtcOptions _options;
        private readonly List<byte> _preRoll = new();
        private readonly List<byte> _utterance = new();
        private int _speechMs;
        private int _silenceMs;
        private int _utteranceMs;

        public UtteranceTurnDetector(WebRtcOptions options)
        {
            _options = options;
        }

        public UtteranceLifecycle State { get; private set; } = UtteranceLifecycle.Idle;

        public FinalizedUtterance? Process(ReadOnlySpan<byte> pcm16Bytes, int sampleRate, bool speech)
        {
            if (pcm16Bytes.IsEmpty)
            {
                return null;
            }

            var frameMs = BytesToMs(pcm16Bytes.Length, sampleRate);
            TrimAndAppendPreRoll(pcm16Bytes, sampleRate);

            if (State == UtteranceLifecycle.Idle)
            {
                State = UtteranceLifecycle.Listening;
            }

            if (speech)
            {
                _speechMs += frameMs;
                _silenceMs = 0;
                var activatedThisFrame = false;

                if (State == UtteranceLifecycle.Listening && _speechMs >= _options.SpeechStartActivationMs)
                {
                    State = UtteranceLifecycle.SpeechDetected;
                    _utterance.Clear();
                    _utterance.AddRange(_preRoll);
                    _utteranceMs = BytesToMs(_utterance.Count, sampleRate);
                    activatedThisFrame = true;
                }

                if (State is UtteranceLifecycle.SpeechDetected or UtteranceLifecycle.Speaking)
                {
                    State = UtteranceLifecycle.Speaking;
                    if (!activatedThisFrame)
                    {
                        AppendUtterance(pcm16Bytes, frameMs);
                    }
                }
            }
            else
            {
                _speechMs = 0;

                if (State is UtteranceLifecycle.SpeechDetected or UtteranceLifecycle.Speaking)
                {
                    _silenceMs += frameMs;
                    AppendUtterance(pcm16Bytes, frameMs);

                    if (_silenceMs >= _options.SpeechEndSilenceMs)
                    {
                        return Finalize(sampleRate, "silence_timeout");
                    }
                }
            }

            if (State is UtteranceLifecycle.SpeechDetected or UtteranceLifecycle.Speaking
                && _utteranceMs >= _options.MaxUtteranceMs)
            {
                return Finalize(sampleRate, "max_duration");
            }

            return null;
        }

        public void Reset()
        {
            State = UtteranceLifecycle.Idle;
            _speechMs = 0;
            _silenceMs = 0;
            _utteranceMs = 0;
            _utterance.Clear();
            _preRoll.Clear();
        }

        private FinalizedUtterance? Finalize(int sampleRate, string reason)
        {
            State = UtteranceLifecycle.Finalized;

            var trimBytes = MsToBytes(Math.Min(_silenceMs, _options.SpeechEndSilenceMs), sampleRate);
            var finalLength = Math.Max(0, _utterance.Count - trimBytes);
            var durationMs = BytesToMs(finalLength, sampleRate);

            if (durationMs < _options.MinUtteranceMs)
            {
                ResetAfterFinalization();
                return null;
            }

            var finalized = new byte[finalLength];
            _utterance.CopyTo(0, finalized, 0, finalLength);
            ResetAfterFinalization();
            return new FinalizedUtterance(finalized, durationMs, reason);
        }

        private void ResetAfterFinalization()
        {
            State = UtteranceLifecycle.Listening;
            _speechMs = 0;
            _silenceMs = 0;
            _utteranceMs = 0;
            _utterance.Clear();
        }

        private void AppendUtterance(ReadOnlySpan<byte> pcm16Bytes, int frameMs)
        {
            _utterance.AddRange(pcm16Bytes.ToArray());
            _utteranceMs += frameMs;
        }

        private void TrimAndAppendPreRoll(ReadOnlySpan<byte> pcm16Bytes, int sampleRate)
        {
            _preRoll.AddRange(pcm16Bytes.ToArray());
            var maxBytes = MsToBytes(_options.UtterancePreRollMs, sampleRate);
            if (_preRoll.Count <= maxBytes)
            {
                return;
            }

            var remove = _preRoll.Count - maxBytes;
            _preRoll.RemoveRange(0, remove);
        }

        private static int BytesToMs(int byteCount, int sampleRate)
            => Math.Max(1, byteCount / 2 * 1000 / Math.Max(1, sampleRate));

        private static int MsToBytes(int ms, int sampleRate)
        {
            var bytes = Math.Max(0, ms) * Math.Max(1, sampleRate) * 2 / 1000;
            return bytes - (bytes % 2);
        }
    }

    private readonly ISessionManager _sessionManager;
    private readonly IMetaApiService _metaApiService;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptions<WebRtcOptions> _options;
    private readonly ILogger<WebRtcHandler> _logger;
    private readonly FillerAudioCacheService _fillerCache;
    private readonly IConnectionMultiplexer? _redis;
    private readonly Dictionary<string, PeerSession> _peerSessions = new();
    private readonly object _peerLock = new();
    private readonly HashSet<string> _preAcceptSent = new(StringComparer.Ordinal);
    private readonly HashSet<string> _acceptSent = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _firstRtpTcs = new(StringComparer.Ordinal);

    public WebRtcHandler(
        ISessionManager sessionManager,
        IMetaApiService metaApiService,
        IServiceScopeFactory scopeFactory,
        IOptions<WebRtcOptions> options,
        ILogger<WebRtcHandler> logger,
        FillerAudioCacheService fillerCache,
        IConnectionMultiplexer? redis = null)
    {
        _sessionManager = sessionManager;
        _metaApiService = metaApiService;
        _scopeFactory = scopeFactory;
        _options = options;
        _logger = logger;
        _fillerCache = fillerCache;
        _redis = redis;
    }

    public async Task<string> InitializeSessionAsync(string callId, string sdpOffer, string? phoneNumber = null, CancellationToken cancellationToken = default)
    {
        PurgeInactiveSessions();

        if (_sessionManager.TryGet(callId, out var existingSession) && existingSession is not null)
        {
            lock (existingSession.SyncRoot)
            {
                existingSession.ChunkCount = 0;
                existingSession.AudioBuffer.CurrentLength = 0;
                if (existingSession.AudioBuffer.Buffer.Length > 0)
                {
                    Array.Clear(existingSession.AudioBuffer.Buffer, 0, existingSession.AudioBuffer.Buffer.Length);
                }
            }

            lock (_peerLock)
            {
                if (_peerSessions.TryGetValue(callId, out var stalePeer))
                {
                    try
                    {
                        stalePeer.SessionCts.Cancel();
                        stalePeer.InputQueue.Writer.TryComplete();
                        stalePeer.PipelineQueue.Writer.TryComplete();
                        stalePeer.OutputQueue.Writer.TryComplete();
                        stalePeer.PeerConnection.Close("reinit");
                        stalePeer.PeerConnection.Dispose();
                        stalePeer.DisposeBuffers();
                    }
                    catch
                    {
                    }

                    _peerSessions.Remove(callId);
                }
            }

            // Clean up first RTP TCS for this call
            _firstRtpTcs.TryRemove(callId, out _);
            _logger.LogInformation("WebRtcHandler: reset stale buffers before initializing new session callId={CallId}", callId);
        }

        var activeCount = _sessionManager.GetAll().Count(s => s.IsActive);
        if (activeCount >= _options.Value.MaxConcurrentCalls)
        {
            throw new InvalidOperationException("Concurrent call limit reached.");
        }

        var rtcConfig = new RTCConfiguration
        {
            iceServers = BuildIceServers(_options.Value)
        };
        LogIceServerConfiguration(callId, _options.Value);

        if (IPAddress.TryParse(_options.Value.BindAddress, out var bindAddress))
        {
            rtcConfig.X_BindAddress = bindAddress;
        }

        _logger.LogInformation(
            "WebRtcHandler: creating RTCPeerConnection callId={CallId}, iceServers={IceServerCount}, bindAddress={BindAddress}",
            callId,
            rtcConfig.iceServers?.Count ?? 0,
            _options.Value.BindAddress);

        var peerConnection = new RTCPeerConnection(rtcConfig);
        WirePeerConnectionEvents(callId, peerConnection);

        // Add an Opus audio track so remote audio m-lines can be matched during SDP negotiation.
        var audioTrack = new MediaStreamTrack(
            AudioCommonlyUsedFormats.OpusWebRTC,
            MediaStreamStatusEnum.SendRecv);
        peerConnection.addTrack(audioTrack);

        var remoteOffer = new RTCSessionDescriptionInit
        {
            type = RTCSdpType.offer,
            sdp = sdpOffer
        };

        var setRemoteResult = peerConnection.setRemoteDescription(remoteOffer);
        if (!string.Equals(setRemoteResult.ToString(), "OK", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Failed to set remote SDP offer. Result={setRemoteResult}");
        }

        var answer = peerConnection.createAnswer(null);
        await peerConnection.setLocalDescription(answer);
        var iceGathering = GetCurrentIceGatheringResult(peerConnection);
        _ = ObserveIceGatheringAsync(
            callId,
            peerConnection,
            TimeSpan.FromMilliseconds(_options.Value.IceGatheringTimeoutMs),
            CancellationToken.None);

        var localSdp = peerConnection.localDescription?.sdp?.ToString()
            ?? answer.sdp?.ToString()
            ?? string.Empty;
        if (string.IsNullOrWhiteSpace(localSdp))
        {
            throw new InvalidOperationException("Failed to generate local SDP answer.");
        }

        if (!localSdp.Contains("m=audio", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Generated SDP answer is missing m=audio; remote offer may be malformed or not applied.");
        }

        LogIceCandidateSummary(callId, "pre-hardened", localSdp, iceGathering.Completed, iceGathering.HasSrflxOrRelay);

        localSdp = HardenSdpForMeta(localSdp, _options.Value.PublicIp);
        var hardenedCandidates = ParseIceCandidates(localSdp);
        LogIceCandidateSummary(callId, "hardened", localSdp, peerConnection.iceGatheringState == RTCIceGatheringState.complete, HasServerReflexiveOrRelay(hardenedCandidates));
        _logger.LogInformation("WebRtcHandler: full SDP answer for callId={CallId}:{NewLine}{Sdp}", callId, Environment.NewLine, localSdp);

        var rollingBufferBytes = Math.Max(
            ComputeChunkBytes(_options.Value.InputSampleRate, _options.Value.MaxUtteranceMs + _options.Value.UtterancePreRollMs),
            MinPipelineChunkBytes);

        var session = _sessionManager.CreateOrUpdate(callId, sdpOffer, phoneNumber);
        session.SdpAnswer = localSdp;
        session.AudioBuffer = new AudioBuffer
        {
            SampleRate = _options.Value.InputSampleRate,
            Buffer = new byte[rollingBufferBytes],
            MaxLength = rollingBufferBytes,
            CurrentLength = 0
        };

        var peer = CreatePeerSession(callId, peerConnection, _options.Value);

        lock (_peerLock)
        {
            _peerSessions[callId] = peer;
        }

        // Initialize first RTP detection task for this call
        var firstRtpTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _firstRtpTcs.TryAdd(callId, firstRtpTcs);

        var shouldSendPreAccept = false;
        lock (_peerLock)
        {
            if (!_preAcceptSent.Contains(callId))
            {
                _preAcceptSent.Add(callId);
                shouldSendPreAccept = true;
            }
        }

        if (shouldSendPreAccept)
        {
            _logger.LogInformation("WebRtcHandler: sending hardened SDP answer to Meta for callId={CallId}", callId);
            _logger.LogInformation("WebRtcHandler: SDP answer payload callId={CallId}:{NewLine}{Sdp}", callId, Environment.NewLine, localSdp);

            var sent = await SendAnswerToMetaAsync(callId, localSdp);
            if (sent)
            {
                _logger.LogInformation("WebRtcHandler: SDP answer sent successfully to Meta for callId={CallId}", callId);

                await WaitForIceConnectedAsync(
                    callId,
                    peerConnection,
                    TimeSpan.FromMilliseconds(_options.Value.DtlsEstablishmentTimeoutMs),
                    cancellationToken);

                _logger.LogInformation("WebRtcHandler: pre_accept sent, now sending ACCEPT to pickup for callId={CallId}", callId);
                var sentAccept = await SendAcceptActionToMetaAsync(callId, localSdp);
                if (sentAccept)
                {
                    _logger.LogInformation("WebRtcHandler: ACCEPT sent successfully - call picked up for callId={CallId}", callId);
                    StartRealtimeRuntime(session, peer);
                    // Wait for first RTP packet (indicating DTLS/SRTP is ready) or configured timeout.
                    if (_firstRtpTcs.TryGetValue(callId, out var rtpTcs))
                    {
                        var completedTask = await Task.WhenAny(
                            rtpTcs.Task,
                            Task.Delay(_options.Value.RtpWaitTimeoutAfterAcceptMs, cancellationToken));
                        if (completedTask == rtpTcs.Task && rtpTcs.Task.IsCompletedSuccessfully)
                        {
                            _logger.LogInformation(
                                "WebRtcHandler: first RTP packet received, DTLS confirmed for callId={CallId}",
                                callId);
                            await PlayGreetingAsync(callId, cancellationToken);
                        }
                        else
                        {
                            _logger.LogWarning(
                                "WebRtcHandler: no RTP received within {TimeoutMs} ms after ACCEPT; keeping session alive for delayed Meta media. callId={CallId} iceState={IceState} gatheringState={GatheringState}",
                                _options.Value.RtpWaitTimeoutAfterAcceptMs,
                                callId,
                                peerConnection.iceConnectionState,
                                peerConnection.iceGatheringState);
                        }
                    }
                    else
                    {
                        // Fallback if TCS not found
                        _logger.LogWarning(
                            "WebRtcHandler: first RTP TCS not found for callId={CallId}; playing greeting anyway",
                            callId);
                        await PlayGreetingAsync(callId, cancellationToken);
                    }
                }
                else
                {
                    _logger.LogError("WebRtcHandler: ACCEPT action failed for callId={CallId}", callId);
                }
            }
            else
            {
                _logger.LogError("WebRtcHandler: failed sending SDP answer to Meta for callId={CallId}", callId);
            }
        }

        _logger.LogInformation(
            "WebRtcHandler: initialized callId={CallId}, utteranceBufferBytes={ChunkBytes}, speechStartMs={SpeechStartMs}, speechEndMs={SpeechEndMs}, maxCalls={MaxCalls}",
            callId,
            rollingBufferBytes,
            _options.Value.SpeechStartActivationMs,
            _options.Value.SpeechEndSilenceMs,
            _options.Value.MaxConcurrentCalls);

        return localSdp;
    }

    public async Task HandleIncomingAudioAsync(string callId, byte[] audioBytes, int sampleRate, CancellationToken cancellationToken = default)
    {
        await ProcessIncomingPcmAsync(callId, audioBytes, sampleRate, null, cancellationToken);
    }

    private Task ProcessIncomingPcmAsync(
        string callId,
        ReadOnlyMemory<byte> audioBytes,
        int sampleRate,
        BargeInDecision? speechDecision = null,
        CancellationToken cancellationToken = default)
    {
        if (!_sessionManager.TryGet(callId, out var session) || !session.IsActive)
        {
            _logger.LogWarning(
                "WebRtcHandler: session not found or inactive callId={CallId}",
                callId);
            throw new KeyNotFoundException($"Session not found for callId={callId}");
        }

        PeerSession? peer;
        lock (_peerLock)
        {
            _peerSessions.TryGetValue(callId, out peer);
        }

        if (peer is null)
        {
            _logger.LogWarning("WebRtcHandler: peer runtime not found callId={CallId}", callId);
            return Task.CompletedTask;
        }

        session.LastActivityUtc = DateTime.UtcNow;

        // For now we assume incoming payload is PCM16 mono. If sample rate differs,
        // keep metadata in session and process with current buffer cadence.
        if (sampleRate > 0)
        {
            session.AudioBuffer.SampleRate = sampleRate;
        }

        var effectiveSampleRate = session.AudioBuffer.SampleRate > 0
            ? session.AudioBuffer.SampleRate
            : PipelinePcmSampleRate;

        lock (session.SyncRoot)
        {
            var decision = speechDecision ?? AnalyzePcmForSpeech(peer, audioBytes.Span);
            var finalized = peer.UtteranceDetector.Process(
                audioBytes.Span,
                effectiveSampleRate,
                decision.HasSpeech);
            var frameDurationMs = audioBytes.Length / 2 * 1000 / Math.Max(1, effectiveSampleRate);

            _logger.LogInformation(
                "[STT INPUT] callId={CallId} state={State} frameMs={FrameMs} bytes={Bytes} rms={Rms:F1} speech={Speech} webrtc={WebRtc:F2} silero={Silero:F2} reason={Reason}",
                callId,
                peer.UtteranceDetector.State,
                frameDurationMs,
                audioBytes.Length,
                decision.Rms,
                decision.HasSpeech,
                decision.WebRtcRatio,
                decision.SileroScore,
                decision.Reason);

            if (decision.HasSpeech)
            {
                _logger.LogDebug(
                    "WebRtcHandler: utterance speech frame callId={CallId} state={State} rms={Rms:F1} webrtc={WebRtc:F2} silero={Silero:F2} reason={Reason}",
                    callId,
                    peer.UtteranceDetector.State,
                    decision.Rms,
                    decision.WebRtcRatio,
                    decision.SileroScore,
                    decision.Reason);
            }

            if (finalized is { } utterance)
            {
                session.ChunkCount++;
                var utteranceNumber = session.ChunkCount;

                if (!peer.PipelineQueue.Writer.TryWrite(new PipelineChunk(utteranceNumber, utterance.AudioBytes)))
                {
                    _logger.LogWarning(
                        "WebRtcHandler: pipeline queue rejected finalized utterance callId={CallId} utterance={Count}",
                        callId,
                        utteranceNumber);
                }

                _logger.LogInformation(
                    "[STT INPUT] finalized utterance callId={CallId} utterance={Count} durationMs={DurationMs} pcmBytes={Bytes} wavPending=true reason={Reason}",
                    callId,
                    utteranceNumber,
                    utterance.DurationMs,
                    utterance.AudioBytes.Length,
                    utterance.Reason);
            }
        }

        return Task.CompletedTask;
    }

    public async Task EndSessionAsync(string callId, string reason = "normal", CancellationToken cancellationToken = default)
    {
        if (!_sessionManager.TryRemove(callId, out var session) || session is null)
        {
            return;
        }

        session.IsActive = false;
        session.AudioBuffer.CurrentLength = 0;
        if (session.AudioBuffer.Buffer.Length > 0)
        {
            Array.Clear(session.AudioBuffer.Buffer, 0, session.AudioBuffer.Buffer.Length);
        }

        lock (_peerLock)
        {
            if (_peerSessions.TryGetValue(callId, out var peer))
            {
                try
                {
                    peer.SessionCts.Cancel();
                    peer.InputQueue.Writer.TryComplete();
                    peer.PipelineQueue.Writer.TryComplete();
                    peer.OutputQueue.Writer.TryComplete();
                    peer.PeerConnection.Close("session_end");
                    peer.PeerConnection.Dispose();
                    peer.DisposeBuffers();
                }
                catch
                {
                }

                _peerSessions.Remove(callId);
            }

            _preAcceptSent.Remove(callId);
            _acceptSent.Remove(callId);
        }

        // Clean up first RTP TCS
        _firstRtpTcs.TryRemove(callId, out _);

        _logger.LogInformation("WebRtcHandler: ended callId={CallId}, reason={Reason}", callId, reason);
        await _metaApiService.NotifyDisconnectAsync(callId, reason, cancellationToken);
    }

    private void PurgeInactiveSessions()
    {
        var staleSessions = _sessionManager
            .GetAll()
            .Where(s => !s.IsActive)
            .ToArray();

        foreach (var stale in staleSessions)
        {
            lock (stale.SyncRoot)
            {
                stale.ChunkCount = 0;
                stale.AudioBuffer.CurrentLength = 0;
                if (stale.AudioBuffer.Buffer.Length > 0)
                {
                    Array.Clear(stale.AudioBuffer.Buffer, 0, stale.AudioBuffer.Buffer.Length);
                }
            }

            _sessionManager.TryRemove(stale.CallId, out _);

            lock (_peerLock)
            {
                if (_peerSessions.TryGetValue(stale.CallId, out var stalePeer))
                {
                    try
                    {
                        stalePeer.SessionCts.Cancel();
                        stalePeer.InputQueue.Writer.TryComplete();
                        stalePeer.PipelineQueue.Writer.TryComplete();
                        stalePeer.OutputQueue.Writer.TryComplete();
                        stalePeer.PeerConnection.Close("stale_session_purge");
                        stalePeer.PeerConnection.Dispose();
                        stalePeer.DisposeBuffers();
                    }
                    catch
                    {
                    }

                    _peerSessions.Remove(stale.CallId);
                }

                _preAcceptSent.Remove(stale.CallId);
                _acceptSent.Remove(stale.CallId);
                _firstRtpTcs.TryRemove(stale.CallId, out _);
            }

            _logger.LogInformation("WebRtcHandler: purged inactive session buffers callId={CallId}", stale.CallId);
        }
    }

    public WebRtcSessionState? GetSessionState(string callId)
    {
        return _sessionManager.TryGet(callId, out var session) ? session : null;
    }

    private static PeerSession CreatePeerSession(string callId, RTCPeerConnection peerConnection, WebRtcOptions options)
    {
        return new PeerSession
        {
            CallId = callId,
            PeerConnection = peerConnection,
            OpusDecoder = CreateOpusDecoder(),
            TurnManager = new RealtimeTurnManager(),
            BargeInDetector = new BargeInDetector(options),
            UtteranceDetector = new UtteranceTurnDetector(options),
            EchoSuppressor = new EchoSuppressor(options),
            InputQueue = Channel.CreateUnbounded<IncomingOpusFrame>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            }),
            PipelineQueue = Channel.CreateUnbounded<PipelineChunk>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = true,
                AllowSynchronousContinuations = false
            }),
            OutputQueue = Channel.CreateUnbounded<TtsPlaybackItem>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            })
        };
    }

    private void StartRealtimeRuntime(WebRtcSessionState session, PeerSession peer)
    {
        peer.InputLoop = Task.Run(() => RunInputLoopAsync(session, peer, peer.SessionCts.Token), peer.SessionCts.Token);
        peer.TurnLoop = Task.Run(() => RunTurnManagerLoopAsync(session, peer, peer.SessionCts.Token), peer.SessionCts.Token);
        peer.OutputLoop = Task.Run(() => RunOutputLoopAsync(peer, peer.SessionCts.Token), peer.SessionCts.Token);

        _logger.LogInformation("WebRtcHandler: realtime runtime started callId={CallId}", session.CallId);
    }

    private async Task RunTurnManagerLoopAsync(WebRtcSessionState session, PeerSession peer, CancellationToken cancellationToken)
    {
        _logger.LogInformation("WebRtcHandler: turn manager loop started callId={CallId}", session.CallId);

        try
        {
            await foreach (var chunk in peer.PipelineQueue.Reader.ReadAllAsync(cancellationToken))
            {
                if (!session.IsActive)
                {
                    break;
                }

                peer.TurnManager.BeginAssistantWork();

                using var scope = _scopeFactory.CreateScope();
                var orchestrator = scope.ServiceProvider.GetRequiredService<IVoiceOrchestrator>();

                var request = new AudioRequest
                {
                    AudioData = chunk.AudioBytes,
                    FileName = $"{session.CallId}-utterance-{chunk.ChunkNumber}.wav",
                    SessionID = session.CallId,
                    PhoneNumber = session.PhoneNumber,
                    PreferStreamingTts = true
                };

                _logger.LogInformation(
                    "[STT POST] callId={CallId} chunk={Chunk} pcmBytes={PcmBytes} durationMs={DurationMs} rms={Rms:F1} file={File}",
                    session.CallId,
                    chunk.ChunkNumber,
                    chunk.AudioBytes.Length,
                    chunk.AudioBytes.Length / 2 * 1000 / PipelinePcmSampleRate,
                    ComputeAudioRmsBytes(chunk.AudioBytes),
                    request.FileName);

                _logger.LogInformation(
                    "WebRtcHandler: turn processing callId={CallId} chunk={Chunk} phone={Phone}",
                    session.CallId,
                    chunk.ChunkNumber,
                    string.IsNullOrWhiteSpace(session.PhoneNumber) ? "(empty)" : session.PhoneNumber);

                using var ttsTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                ttsTimeoutCts.CancelAfter(TimeSpan.FromMilliseconds(_options.Value.TtsResponseTimeout));

                // ── Filler audio: wait for STT to finish and play while LLM processes ──
                _ = FetchAndPlayFillerAsync(peer, peer.CallId, chunk.ChunkNumber, cancellationToken);

                try
                {
                    var (_, text, audio) = await orchestrator.ProcessAudioAsync(request);
                    _logger.LogInformation(
                        "WebRtcHandler: turn processed callId={CallId} chunk={Chunk} replyChars={ReplyChars} audioBytes={AudioBytes}",
                        session.CallId,
                        chunk.ChunkNumber,
                        text?.Length ?? 0,
                        audio?.Length ?? 0);

                    // Note: We no longer interrupt the hold tune here. 
                    // Instead, we enqueue the TTS item, which breaks the HoldTune loop,
                    // and then StreamTtsTextToCallerAsync continues playing the hold tune until the first bytes arrive!

                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        await peer.OutputQueue.Writer.WriteAsync(TtsPlaybackItem.FromText(chunk.ChunkNumber, text), cancellationToken);
                    }
                    else if (audio is { Length: > 0 })
                    {
                        await peer.OutputQueue.Writer.WriteAsync(TtsPlaybackItem.FromAudio(chunk.ChunkNumber, audio), cancellationToken);
                    }
                }
                catch (OperationCanceledException) when (ttsTimeoutCts.IsCancellationRequested)
                {
                    InterruptPlayback(peer, InterruptReason.Error); // Stop filler on timeout too
                    _logger.LogWarning(
                        "WebRtcHandler: turn response timeout callId={CallId}, chunk={Chunk}",
                        session.CallId,
                        chunk.ChunkNumber);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    InterruptPlayback(peer, InterruptReason.Error); // Stop filler on error too
                    _logger.LogError(
                        ex,
                        "WebRtcHandler: turn processing failed callId={CallId}, chunk={Chunk}",
                        session.CallId,
                        chunk.ChunkNumber);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _logger.LogInformation("WebRtcHandler: turn manager loop stopped callId={CallId}", session.CallId);
        }
    }

    private static int ComputeChunkBytes(int sampleRate, int durationMs)
    {
        var bytesPerSample = 2;
        var bytesPerSecond = sampleRate * bytesPerSample;
        return Math.Max(bytesPerSecond * durationMs / 1000, bytesPerSample);
    }

    private static BargeInDecision AnalyzePcmForSpeech(PeerSession peer, ReadOnlySpan<byte> pcm16Bytes)
    {
        if (pcm16Bytes.Length < 2)
        {
            return new BargeInDecision(false, false, 0, 0, 0, "empty_pcm");
        }

        var evenLength = pcm16Bytes.Length - (pcm16Bytes.Length % 2);
        var samples = MemoryMarshal.Cast<byte, short>(pcm16Bytes.Slice(0, evenLength));
        return peer.BargeInDetector.Process(
            samples,
            peer.TurnManager.IsAiSpeaking,
            peer.LastOutboundRms,
            peer.LastOutboundTicks);
    }

    private void WirePeerConnectionEvents(string callId, RTCPeerConnection peerConnection)
    {
        peerConnection.OnAudioFormatsNegotiated += formats =>
        {
            var names = string.Join(", ", formats.Select(f => f.ToString()));
            _logger.LogInformation("WebRtcHandler: audio negotiated callId={CallId}, formats={Formats}", callId, names);
        };

        peerConnection.OnRtpPacketReceived += (remoteEndPoint, mediaType, rtpPacket) =>
        {
            if (mediaType != SDPMediaTypesEnum.audio)
            {
                _logger.LogInformation(
                    "WebRtcHandler: ignoring non-audio RTP callId={CallId} mediaType={MediaType}",
                    callId,
                    mediaType);
                return;
            }

            var timestampValue = TryGetPropertyValue(rtpPacket.Header, "Timestamp", "RtpTimestamp");
            var ssrcValue = TryGetPropertyValue(rtpPacket.Header, "SyncSource", "SSRC", "Ssrc");
            var marker = TryGetPropertyValue(rtpPacket.Header, "MarkerBit", "Marker");
            var timestamp = ToUInt32(timestampValue);
            var ssrc = ToUInt32(ssrcValue);
            _logger.LogInformation(
                "[RTP IN] callId={CallId} remote={Remote} media={Media} payload={Length} seq={Sequence} timestamp={Timestamp} ssrc={Ssrc} marker={Marker} srtpStatus=decrypted_demuxed",
                callId,
                remoteEndPoint,
                mediaType,
                rtpPacket.Payload.Length,
                rtpPacket.Header.SequenceNumber,
                timestamp,
                ssrc,
                marker);

            // Signal first RTP packet (DTLS handshake is complete)
            if (_firstRtpTcs.TryGetValue(callId, out var rtpTcs))
            {
                rtpTcs.TrySetResult(true);
            }

            PeerSession? peer;
            lock (_peerLock)
            {
                _peerSessions.TryGetValue(callId, out peer);
            }

            if (peer is null)
            {
                _logger.LogWarning("WebRtcHandler: RTP received before peer runtime was ready callId={CallId}", callId);
                return;
            }

            var payload = rtpPacket.Payload.ToArray();
            var packetCount = Interlocked.Increment(ref peer.InboundRtpPackets);
            if (!peer.InputQueue.Writer.TryWrite(new IncomingOpusFrame(
                    payload,
                    rtpPacket.Header.SequenceNumber,
                    timestamp,
                    ssrc)))
            {
                _logger.LogWarning(
                    "WebRtcHandler: input queue rejected RTP frame callId={CallId} sequence={Sequence}",
                    callId,
                    rtpPacket.Header.SequenceNumber);
            }
            else if (packetCount == 1 || packetCount % 50 == 0)
            {
                _logger.LogInformation(
                    "[RTP IN] queued callId={CallId} packetCount={PacketCount} seq={Sequence} payload={PayloadBytes}",
                    callId,
                    packetCount,
                    rtpPacket.Header.SequenceNumber,
                    payload.Length);
            }
        };

        peerConnection.oniceconnectionstatechange += state =>
        {
            _logger.LogInformation("[ICE] connection_state={State} callId={CallId}", state, callId);
            if (state == RTCIceConnectionState.connected)
            {
                TryLogSelectedCandidatePair(callId, peerConnection);
            }
            else if (state == RTCIceConnectionState.failed)
            {
                _logger.LogError("[ICE] connection_state=failed callId={CallId}", callId);
            }
        };

        TryWireIceCandidateDiagnostics(callId, peerConnection);
        TryWireSignalingDiagnostics(callId, peerConnection);
        TryWireDtlsDiagnostics(callId, peerConnection);
        TryWireRtcpDiagnostics(callId, peerConnection);
    }

    private void TryWireIceCandidateDiagnostics(string callId, RTCPeerConnection peerConnection)
    {
        var attached = TryWireDiagnosticEvents(
            callId,
            peerConnection,
            "ICE_CANDIDATE",
            "onicecandidate",
            "OnIceCandidate",
            "OnIceCandidateReadytoSend");

        attached |= TryWireDiagnosticFields(
            callId,
            peerConnection,
            "ICE_CANDIDATE",
            "onicecandidate",
            "OnIceCandidate",
            "OnIceCandidateReadytoSend");

        if (!attached)
        {
            _logger.LogInformation(
                "[ICE] candidate_event_unavailable callId={CallId}; SDP candidate summaries will be used.",
                callId);
        }
    }

    private void TryWireSignalingDiagnostics(string callId, RTCPeerConnection peerConnection)
    {
        var attached = TryWireDiagnosticEvents(
            callId,
            peerConnection,
            "SIGNALING",
            "onsignalingstatechange",
            "OnSignalingStateChange",
            "OnSignalingStateChanged");

        attached |= TryWireDiagnosticFields(
            callId,
            peerConnection,
            "SIGNALING",
            "onsignalingstatechange",
            "OnSignalingStateChange",
            "OnSignalingStateChanged");

        if (!attached)
        {
            _logger.LogInformation(
                "[ICE] signaling_event_unavailable callId={CallId}; setRemote/setLocal logs will be used.",
                callId);
        }
    }

    private void TryWireDtlsDiagnostics(string callId, RTCPeerConnection peerConnection)
    {
        var attached = TryWireDiagnosticEvents(
            callId,
            peerConnection,
            "DTLS",
            "OnDtlsHandshakeComplete",
            "OnDtlsTransportStateChange",
            "OnDtlsStateChange");

        if (!attached)
        {
            _logger.LogInformation(
                "WebRtcHandler: RTCPeerConnection exposes no known DTLS diagnostic events; using ICE/RTP logs for DTLS troubleshooting. callId={CallId}",
                callId);
        }
    }

    private void TryWireRtcpDiagnostics(string callId, RTCPeerConnection peerConnection)
    {
        var attached = TryWireDiagnosticEvents(
            callId,
            peerConnection,
            "RTCP",
            "OnRtcpPacketReceived",
            "OnReceiveReport",
            "OnSendReport",
            "OnRtcpBye",
            "OnRtcpFeedback",
            "OnRtcpReport");

        if (!attached)
        {
            _logger.LogInformation(
                "WebRtcHandler: RTCPeerConnection exposes no known RTCP diagnostic events; RTCP reception will be inferred from transport/RTP state. callId={CallId}",
                callId);
        }
    }

    private bool TryWireDiagnosticEvents(string callId, RTCPeerConnection peerConnection, string label, params string[] eventNames)
    {
        var attached = false;
        var peerType = peerConnection.GetType();
        var available = peerType
            .GetEvents(BindingFlags.Instance | BindingFlags.Public)
            .Where(e => e.Name.Contains(label, StringComparison.OrdinalIgnoreCase))
            .Select(e => e.Name)
            .ToArray();

        if (available.Length > 0)
        {
            _logger.LogInformation(
                "WebRtcHandler: available {Label} diagnostic events callId={CallId} events={Events}",
                label,
                callId,
                string.Join(", ", available));
        }

        foreach (var eventName in eventNames)
        {
            var eventInfo = peerType.GetEvent(eventName, BindingFlags.Instance | BindingFlags.Public);
            if (eventInfo?.EventHandlerType is null)
            {
                continue;
            }

            try
            {
                var invoke = eventInfo.EventHandlerType.GetMethod("Invoke");
                if (invoke is null || invoke.ReturnType != typeof(void))
                {
                    continue;
                }

                var parameters = invoke
                    .GetParameters()
                    .Select(p => Expression.Parameter(p.ParameterType, p.Name ?? "arg"))
                    .ToArray();
                var boxedArgs = parameters.Select(p => Expression.Convert(p, typeof(object)));
                var argsArray = Expression.NewArrayInit(typeof(object), boxedArgs);
                var logMethod = typeof(WebRtcHandler).GetMethod(
                    nameof(LogDiagnosticEvent),
                    BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("Diagnostic logger method was not found.");
                var call = Expression.Call(
                    Expression.Constant(this),
                    logMethod,
                    Expression.Constant(callId),
                    Expression.Constant(label),
                    Expression.Constant(eventName),
                    argsArray);
                var handler = Expression.Lambda(eventInfo.EventHandlerType, call, parameters).Compile();
                eventInfo.AddEventHandler(peerConnection, handler);
                attached = true;

                _logger.LogInformation(
                    "WebRtcHandler: attached {Label} diagnostic event callId={CallId} event={EventName}",
                    label,
                    callId,
                    eventName);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "WebRtcHandler: failed to attach {Label} diagnostic event callId={CallId} event={EventName}",
                    label,
                    callId,
                    eventName);
            }
        }

        return attached;
    }

    private bool TryWireDiagnosticFields(string callId, RTCPeerConnection peerConnection, string label, params string[] fieldNames)
    {
        var attached = false;
        var peerType = peerConnection.GetType();

        foreach (var fieldName in fieldNames)
        {
            var fieldInfo = peerType.GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (fieldInfo is null || !typeof(Delegate).IsAssignableFrom(fieldInfo.FieldType))
            {
                continue;
            }

            try
            {
                var invoke = fieldInfo.FieldType.GetMethod("Invoke");
                if (invoke is null || invoke.ReturnType != typeof(void))
                {
                    continue;
                }

                var parameters = invoke
                    .GetParameters()
                    .Select(p => Expression.Parameter(p.ParameterType, p.Name ?? "arg"))
                    .ToArray();
                var boxedArgs = parameters.Select(p => Expression.Convert(p, typeof(object)));
                var argsArray = Expression.NewArrayInit(typeof(object), boxedArgs);
                var logMethod = typeof(WebRtcHandler).GetMethod(
                    nameof(LogDiagnosticEvent),
                    BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("Diagnostic logger method was not found.");
                var call = Expression.Call(
                    Expression.Constant(this),
                    logMethod,
                    Expression.Constant(callId),
                    Expression.Constant(label),
                    Expression.Constant(fieldName),
                    argsArray);
                var handler = Expression.Lambda(fieldInfo.FieldType, call, parameters).Compile();
                var existing = fieldInfo.GetValue(peerConnection) as Delegate;
                var combined = existing is null ? handler : Delegate.Combine(existing, handler);
                fieldInfo.SetValue(peerConnection, combined);
                attached = true;

                _logger.LogInformation(
                    "[ICE] attached_diagnostic_field callId={CallId} label={Label} field={FieldName}",
                    callId,
                    label,
                    fieldName);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "[ICE] failed_to_attach_diagnostic_field callId={CallId} label={Label} field={FieldName}",
                    callId,
                    label,
                    fieldName);
            }
        }

        return attached;
    }

    private void LogDiagnosticEvent(string callId, string label, string eventName, object?[] args)
    {
        if (label.Equals("ICE_CANDIDATE", StringComparison.OrdinalIgnoreCase))
        {
            var candidateLine = ExtractCandidateLine(args);
            if (!string.IsNullOrWhiteSpace(candidateLine))
            {
                var candidates = ParseIceCandidates(candidateLine);
                if (candidates.Count > 0)
                {
                    LogIceCandidates(callId, candidates);
                    return;
                }
            }
        }

        var values = args.Length == 0
            ? "(no args)"
            : string.Join(", ", args.Select(arg => arg?.ToString() ?? "null"));

        _logger.LogInformation(
            "[ICE] diagnostic_event label={Label} callId={CallId} event={EventName} args={Args}",
            label,
            callId,
            eventName,
            values);
    }

    private static string ExtractCandidateLine(object?[] args)
    {
        foreach (var arg in args)
        {
            if (arg is null)
            {
                continue;
            }

            if (arg is string candidateString)
            {
                return candidateString.StartsWith("a=candidate:", StringComparison.OrdinalIgnoreCase)
                    ? candidateString
                    : $"a={candidateString.TrimStart('a', '=')}";
            }

            var candidate = TryGetPropertyValue(arg, "candidate", "Candidate", "SDPCandidateAttribute");
            if (candidate is not null)
            {
                var value = candidate.ToString() ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value.StartsWith("a=candidate:", StringComparison.OrdinalIgnoreCase)
                        ? value
                        : $"a={value.TrimStart('a', '=')}";
                }
            }
        }

        return string.Empty;
    }

    private void TryLogSelectedCandidatePair(string callId, RTCPeerConnection peerConnection)
    {
        var peerType = peerConnection.GetType();
        var members = peerType
            .GetMembers(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(m => m.Name.Contains("selected", StringComparison.OrdinalIgnoreCase)
                        && m.Name.Contains("candidate", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        foreach (var member in members)
        {
            try
            {
                object? value = member switch
                {
                    PropertyInfo propertyInfo when propertyInfo.GetIndexParameters().Length == 0 => propertyInfo.GetValue(peerConnection),
                    FieldInfo fieldInfo => fieldInfo.GetValue(peerConnection),
                    _ => null
                };

                if (value is null)
                {
                    continue;
                }

                _logger.LogInformation(
                    "[ICE] selected_pair callId={CallId} member={MemberName} value={Value}",
                    callId,
                    member.Name,
                    value);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[ICE] selected_pair inspection failed callId={CallId} member={MemberName}", callId, member.Name);
            }
        }
    }

    private static object? TryGetPropertyValue(object? value, params string[] propertyNames)
    {
        if (value is null)
        {
            return null;
        }

        var type = value.GetType();
        foreach (var propertyName in propertyNames)
        {
            var property = type.GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase);
            if (property is null)
            {
                continue;
            }

            try
            {
                return property.GetValue(value);
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    private static uint ToUInt32(object? value)
    {
        try
        {
            return value switch
            {
                uint u => u,
                int i when i >= 0 => (uint)i,
                long l when l >= 0 && l <= uint.MaxValue => (uint)l,
                ulong ul when ul <= uint.MaxValue => (uint)ul,
                string s when uint.TryParse(s, out var parsed) => parsed,
                _ => 0
            };
        }
        catch
        {
            return 0;
        }
    }

    private async Task<bool> SendAnswerToMetaAsync(string callId, string sdpAnswer)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(sdpAnswer))
            {
                _logger.LogError("WebRtcHandler: no SDP answer available for callId={CallId}", callId);
                lock (_peerLock)
                {
                    _preAcceptSent.Remove(callId);
                }

                return false;
            }

            _logger.LogInformation("WebRtcHandler: auto-answering callId={CallId}", callId);
            _logger.LogInformation(
                "WebRtcHandler: SDP answer preview callId={CallId} sdp={SdpPreview}",
                callId,
                sdpAnswer[..Math.Min(100, sdpAnswer.Length)]);

            var sent = await _metaApiService.SendPreAcceptActionAsync(callId, sdpAnswer);
            if (sent)
            {
                _logger.LogInformation("WebRtcHandler: pre_accept sent successfully for callId={CallId}", callId);
                return true;
            }

            _logger.LogError("WebRtcHandler: failed sending pre_accept for callId={CallId}", callId);
            lock (_peerLock)
            {
                _preAcceptSent.Remove(callId);
            }

            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "WebRtcHandler: error while auto-answering callId={CallId}", callId);
            lock (_peerLock)
            {
                _preAcceptSent.Remove(callId);
            }

            return false;
        }
    }

    private async Task<bool> SendAcceptActionToMetaAsync(string callId, string sdpAnswer)
    {
        if (string.IsNullOrWhiteSpace(callId))
        {
            _logger.LogError("WebRtcHandler: callId is empty for ACCEPT action");
            return false;
        }

        if (string.IsNullOrWhiteSpace(sdpAnswer))
        {
            _logger.LogError("WebRtcHandler: sdpAnswer is empty for ACCEPT action callId={CallId}", callId);
            return false;
        }

        var shouldSend = false;
        lock (_peerLock)
        {
            if (!_acceptSent.Contains(callId))
            {
                _acceptSent.Add(callId);
                shouldSend = true;
            }
        }

        if (!shouldSend)
        {
            _logger.LogWarning("WebRtcHandler: ACCEPT action already sent for callId={CallId}", callId);
            return true;
        }

        try
        {
            _logger.LogInformation("WebRtcHandler: sending ACCEPT action to Meta for callId={CallId}", callId);
            var sent = await _metaApiService.SendAcceptActionAsync(callId, sdpAnswer);
            if (sent)
            {
                return true;
            }

            lock (_peerLock)
            {
                _acceptSent.Remove(callId);
            }

            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "WebRtcHandler: error while sending ACCEPT for callId={CallId}", callId);
            lock (_peerLock)
            {
                _acceptSent.Remove(callId);
            }

            return false;
        }
    }

    private async Task RunInputLoopAsync(WebRtcSessionState session, PeerSession peer, CancellationToken cancellationToken)
    {
        _logger.LogInformation("WebRtcHandler: input loop started callId={CallId}", session.CallId);

        try
        {
            await foreach (var frame in peer.InputQueue.Reader.ReadAllAsync(cancellationToken))
            {
                await HandleIncomingOpusPacketAsync(session.CallId, peer, frame, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "WebRtcHandler: input loop failed callId={CallId}", session.CallId);
        }
        finally
        {
            _logger.LogInformation("WebRtcHandler: input loop stopped callId={CallId}", session.CallId);
        }
    }

    private Task HandleIncomingOpusPacketAsync(string callId, PeerSession peer, IncomingOpusFrame frame, CancellationToken cancellationToken)
    {
        var opusPayload = frame.Payload.AsMemory();
        _logger.LogInformation(
            "WebRtcHandler: decoding Opus packet callId={CallId} seq={Sequence} timestamp={Timestamp} payloadBytes={Bytes}",
            callId,
            frame.SequenceNumber,
            frame.Timestamp,
            opusPayload.Length);

        if (opusPayload.IsEmpty)
        {
            _logger.LogWarning(
                "WebRtcHandler: payload empty callId={CallId}",
                callId);
            return Task.CompletedTask;
        }

        byte[]? rented = null;
        var length = 0;
        BargeInDecision? speechDecision = null;

        try
        {
            lock (peer.DecodeLock)
            {
                var pcm48k = peer.Pcm48kBuffer.AsSpan();
                var pcm16k = peer.Pcm16kBuffer.AsSpan();

                int decodedSamplesPerChannel;
                try
                {
                    decodedSamplesPerChannel = peer.OpusDecoder.Decode(
                        opusPayload.Span,
                        pcm48k,
                        pcm48k.Length / WebRtcOpusChannels,
                        false);
                }
                catch (Exception ex)
                {
                    _logger.LogError(
                        ex,
                        "WebRtcHandler: Opus decode exception callId={CallId} seq={Sequence}",
                        callId,
                        frame.SequenceNumber);
                    return Task.CompletedTask;
                }

                if (decodedSamplesPerChannel <= 0)
                {
                    _logger.LogWarning(
                        "WebRtcHandler: Opus decode returned 0 samples callId={CallId} seq={Sequence}",
                        callId,
                        frame.SequenceNumber);
                    return Task.CompletedTask;
                }

                var totalDecodedSamples = decodedSamplesPerChannel * WebRtcOpusChannels;
                if (totalDecodedSamples > pcm48k.Length)
                {
                    _logger.LogWarning(
                        "WebRtcHandler: Opus decode sample count exceeded buffer callId={CallId} seq={Sequence} decodedPerChannel={SamplesPerChannel} channels={Channels} bufferSamples={BufferSamples}",
                        callId,
                        frame.SequenceNumber,
                        decodedSamplesPerChannel,
                        WebRtcOpusChannels,
                        pcm48k.Length);
                    totalDecodedSamples = pcm48k.Length;
                    decodedSamplesPerChannel = totalDecodedSamples / WebRtcOpusChannels;
                }

                var pcm48kValid = pcm48k.Slice(0, totalDecodedSamples);
                var pcm16Count = decodedSamplesPerChannel / 3;
                if (pcm16Count <= 0)
                {
                    return Task.CompletedTask;
                }

                pcm16k = peer.Pcm16kBuffer.AsSpan(0, pcm16Count);
                var outIndex = 0;
                for (var frameIndex = 0; frameIndex + 2 < decodedSamplesPerChannel && outIndex < pcm16k.Length; frameIndex += 3)
                {
                    var sampleIndex = frameIndex * WebRtcOpusChannels;
                    if (WebRtcOpusChannels == 1)
                    {
                        pcm16k[outIndex++] = pcm48kValid[sampleIndex];
                    }
                    else
                    {
                        var left = pcm48kValid[sampleIndex];
                        var right = pcm48kValid[sampleIndex + 1];
                        pcm16k[outIndex++] = (short)((left + right) / 2);
                    }
                }

                var pcm16Valid = pcm16k.Slice(0, outIndex);
                var decodedFrameMs = decodedSamplesPerChannel * 1000 / WebRtcOpusSampleRate;
                var pcmRms = ComputeAudioRms(pcm16Valid);
                var decodedCount = Interlocked.Increment(ref peer.DecodedPcmFrames);
                _logger.LogInformation(
                    "[RTP IN] callId={CallId} packet={PacketCount} seq={Sequence} payload={PayloadBytes} decodedSamplesPerChannel={SamplesPerChannel} channels={Channels} frameMs={FrameMs} pcmBytes={PcmBytes} rms={Rms:F1}",
                    callId,
                    decodedCount,
                    frame.SequenceNumber,
                    opusPayload.Length,
                    decodedSamplesPerChannel,
                    WebRtcOpusChannels,
                    decodedFrameMs,
                    pcm16Valid.Length * 2,
                    pcmRms);
                short[] outboundReference;
                int outboundReferenceLength;
                double outboundRms;
                long outboundTicks;
                lock (peer.EchoReferenceLock)
                {
                    outboundReferenceLength = peer.LastOutbound16kLength;
                    outboundReference = new short[outboundReferenceLength];
                    if (outboundReferenceLength > 0)
                    {
                        Array.Copy(peer.LastOutbound16kFrame, outboundReference, outboundReferenceLength);
                    }

                    outboundRms = peer.LastOutboundRms;
                    outboundTicks = peer.LastOutboundTicks;
                }

                var echoDecision = peer.EchoSuppressor.Process(
                    pcm16Valid,
                    peer.TurnManager.IsAiSpeaking,
                    outboundRms,
                    outboundTicks,
                    outboundReference.AsSpan(0, outboundReferenceLength));
                var pcmBytes = MemoryMarshal.AsBytes(pcm16Valid);
                var decision = echoDecision.SuppressVad
                    ? new BargeInDecision(false, false, 0, 0, echoDecision.InboundRms, echoDecision.Reason)
                    : peer.BargeInDetector.Process(
                        pcm16Valid,
                        peer.TurnManager.IsAiSpeaking,
                        outboundRms,
                        outboundTicks);
                speechDecision = decision;
                var interrupted = peer.TurnManager.MarkUserSpeech(decision.HasSpeech, decision.IsInterruption);
                if (interrupted)
                {
                    InterruptPlayback(peer, InterruptReason.BargeIn);
                    _logger.LogInformation(
                        "WebRtcHandler: caller interrupted assistant playback callId={CallId} interruptions={Interruptions} rms={Rms:F1} webrtc={WebRtc:F2} silero={Silero:F2}",
                        callId,
                        peer.TurnManager.Interruptions,
                        decision.Rms,
                        decision.WebRtcRatio,
                        decision.SileroScore);
                }
                else if (echoDecision.SuppressVad)
                {
                    _logger.LogDebug(
                        "WebRtcHandler: suppressed AI playback leakage callId={CallId} reason={Reason} inboundRms={InboundRms:F1} outboundRms={OutboundRms:F1} corr={Correlation:F2} attenuation={Attenuation:F2}",
                        callId,
                        echoDecision.Reason,
                        echoDecision.InboundRms,
                        echoDecision.OutboundRms,
                        echoDecision.Correlation,
                        echoDecision.AppliedAttenuation);
                }
                else if (decision.HasSpeech)
                {
                    _logger.LogDebug(
                        "WebRtcHandler: caller speech candidate callId={CallId} reason={Reason} rms={Rms:F1} webrtc={WebRtc:F2} silero={Silero:F2}",
                        callId,
                        decision.Reason,
                        decision.Rms,
                        decision.WebRtcRatio,
                        decision.SileroScore);
                }

                rented = ArrayPool<byte>.Shared.Rent(pcmBytes.Length);
                pcmBytes.CopyTo(rented);
                length = pcmBytes.Length;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "WebRtcHandler: unexpected error in HandleIncomingOpusPacketAsync callId={CallId}", callId);
            return Task.CompletedTask;
        }

        if (rented is null || length == 0)
        {
            return Task.CompletedTask;
        }

        return BufferIncomingPcmAndReturnBufferAsync(callId, rented, length, speechDecision, cancellationToken);
    }

    private async Task BufferIncomingPcmAndReturnBufferAsync(
        string callId,
        byte[] rented,
        int length,
        BargeInDecision? speechDecision,
        CancellationToken cancellationToken)
    {
        try
        {
            await ProcessIncomingPcmAsync(callId, rented.AsMemory(0, length), PipelinePcmSampleRate, speechDecision, cancellationToken);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private async Task SendTtsAudioToCallerAsync(string callId, byte[] ttsAudioBytes, CancellationToken cancellationToken)
    {
        PeerSession? peer;
        lock (_peerLock)
        {
            _peerSessions.TryGetValue(callId, out peer);
        }

        if (peer is null)
        {
            _logger.LogWarning("WebRtcHandler: no active peer session for TTS send callId={CallId}", callId);
            return;
        }

        await peer.OutputQueue.Writer.WriteAsync(TtsPlaybackItem.FromAudio(0, ttsAudioBytes), cancellationToken);
    }

    private async Task RunOutputLoopAsync(PeerSession peer, CancellationToken cancellationToken)
    {
        _logger.LogInformation("WebRtcHandler: output loop started callId={CallId}", peer.CallId);

        #pragma warning disable CS0618
        var comfortNoiseEncoder = new OpusEncoder(WebRtcOpusSampleRate, WebRtcOpusChannels, OpusApplication.OPUS_APPLICATION_AUDIO);
        #pragma warning restore CS0618
        var comfortNoisePcm = new short[960];
        var comfortNoiseOpusPcm = new short[960 * WebRtcOpusChannels];
        var comfortNoiseEncoded = new byte[4000];

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (peer.OutputQueue.Reader.TryRead(out var item))
                {
                    using var playbackCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    lock (peer.PlaybackLock)
                    {
                        peer.PlaybackCts = playbackCts;
                        peer.CurrentPlaybackItem = item;
                    }

                    try
                    {
                        if (!string.IsNullOrWhiteSpace(item.Text))
                        {
                            await StreamTtsTextToCallerAsync(peer, item, playbackCts.Token);
                        }
                        else
                        {
                            await PlayTtsAudioToCallerAsync(peer, item, playbackCts.Token);
                        }
                    }
                    finally
                    {
                        lock (peer.PlaybackLock)
                        {
                            if (ReferenceEquals(peer.PlaybackCts, playbackCts))
                            {
                                peer.PlaybackCts = null;
                            }
                            if (ReferenceEquals(peer.CurrentPlaybackItem, item))
                            {
                                peer.CurrentPlaybackItem = null;
                            }
                        }
                    }
                }
                else if (peer.OutputQueue.Reader.Completion.IsCompleted)
                {
                    break;
                }
                else
                {
                    await SendComfortNoiseAsync();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            peer.TurnManager.CancelAssistantSpeech();
            _logger.LogInformation("WebRtcHandler: output loop stopped callId={CallId}", peer.CallId);
        }

        async Task SendComfortNoiseAsync()
        {
            FillComfortNoiseFrame(comfortNoisePcm);
            ExpandMonoToWebRtcChannels(comfortNoisePcm, comfortNoiseOpusPcm);
            var encodedLength = comfortNoiseEncoder.Encode(
                comfortNoiseOpusPcm.AsSpan(),
                comfortNoisePcm.Length,
                comfortNoiseEncoded.AsSpan(),
                comfortNoiseEncoded.Length);

            if (encodedLength > 0)
            {
                var payload = new byte[encodedLength];
                Buffer.BlockCopy(comfortNoiseEncoded, 0, payload, 0, encodedLength);
                peer.PeerConnection.SendAudio(960u, payload);
                Interlocked.Increment(ref peer.OutboundRtpPackets);
            }

            await Task.Delay(20, cancellationToken);
        }
    }

    private async Task PlayTtsAudioToCallerAsync(PeerSession peer, TtsPlaybackItem item, CancellationToken cancellationToken)
    {
        byte[] pcm48k;
        if (item.IsPcm)
        {
            pcm48k = item.AudioBytes;
        }
        else
        {
            try
            {
                pcm48k = ConvertToPcm48kMono16(item.AudioBytes);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "WebRtcHandler: failed to convert TTS audio to PCM callId={CallId}", peer.CallId);
                return;
            }
        }

        if (pcm48k.Length == 0)
        {
            _logger.LogWarning("WebRtcHandler: converted TTS audio is empty callId={CallId}", peer.CallId);
            return;
        }

        peer.TurnManager.BeginAssistantSpeech();

        _logger.LogInformation(
            "WebRtcHandler: sending TTS over RTP callId={CallId}, chunk={Chunk}, sourceBytes={SourceBytes}, pcm48kBytes={PcmBytes}, gain={Gain}",
            peer.CallId,
            item.ChunkNumber,
            item.AudioBytes.Length,
            pcm48k.Length,
            Math.Max(1f, _options.Value.TtsOutputGainMultiplier));

        const int samplesPerFrame = 960; // 20ms at 48kHz.
        const int bytesPerSample = 2;    // PCM16 mono.
        const int frameBytes = samplesPerFrame * bytesPerSample;
        var gainMultiplier = Math.Max(1f, _options.Value.TtsOutputGainMultiplier);

        #pragma warning disable CS0618
        var encoder = new OpusEncoder(WebRtcOpusSampleRate, WebRtcOpusChannels, OpusApplication.OPUS_APPLICATION_AUDIO);
        #pragma warning restore CS0618
        var encodedBuffer = new byte[4000];
        var pcmFrame = new short[samplesPerFrame];
        var opusPcmFrame = new short[samplesPerFrame * WebRtcOpusChannels];

        var offset = (item.ItemType == PlaybackItemType.HoldTune) ? peer.HoldTuneOffset : 0;
        var packetsSent = 0;
        var encodeFailures = 0;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (item.ItemType == PlaybackItemType.HoldTune && peer.OutputQueue.Reader.TryPeek(out _))
                {
                    // A new TTS item has been enqueued! Break the hold tune loop.
                    break;
                }

                if (offset >= pcm48k.Length)
                {
                    if (item.ItemType == PlaybackItemType.HoldTune)
                    {
                        offset = 0; // Loop the hold tune!
                    }
                    else
                    {
                        break;
                    }
                }

                var remaining = pcm48k.Length - offset;
                var copyBytes = Math.Min(frameBytes, remaining);

                Array.Clear(pcmFrame, 0, pcmFrame.Length);
                Buffer.BlockCopy(pcm48k, offset, pcmFrame, 0, copyBytes);

                ApplyGainInPlace(pcmFrame, GetPlaybackGain(peer, gainMultiplier));

                ExpandMonoToWebRtcChannels(pcmFrame, opusPcmFrame);
                var encodedLength = encoder.Encode(
                    opusPcmFrame.AsSpan(),
                    samplesPerFrame,
                    encodedBuffer.AsSpan(),
                    encodedBuffer.Length);

                if (encodedLength > 0)
                {
                    var payload = new byte[encodedLength];
                    Buffer.BlockCopy(encodedBuffer, 0, payload, 0, encodedLength);
                    TrackOutboundSpeech(peer, pcmFrame);
                    peer.PeerConnection.SendAudio(960u, payload);
                    packetsSent++;
                    var packetCount = Interlocked.Increment(ref peer.OutboundRtpPackets);
                    if (packetsSent == 1 || packetsSent % 50 == 0)
                    {
                        _logger.LogInformation(
                            "[RTP OUT] callId={CallId} packet={PacketCount} chunk={Chunk} pcmBytes={PcmBytes} opusBytes={OpusBytes} timestampStep={TimestampStep} rms={Rms:F1}",
                            peer.CallId,
                            packetCount,
                            item.ChunkNumber,
                            frameBytes,
                            encodedLength,
                            samplesPerFrame,
                            ComputeAudioRms(pcmFrame));
                    }
                }
                else
                {
                    encodeFailures++;
                }

                offset += copyBytes;

                try
                {
                    await Task.Delay(20, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            _logger.LogInformation(
                "WebRtcHandler: completed TTS RTP send callId={CallId}, chunk={Chunk}, packets={PacketsSent}, encodeFailures={EncodeFailures}",
                peer.CallId,
                item.ChunkNumber,
                packetsSent,
                encodeFailures);
        }
        finally
        {
            if (item.ItemType == PlaybackItemType.HoldTune)
            {
                peer.HoldTuneOffset = offset;
            }
            peer.TurnManager.CompleteAssistantSpeech();
        }
    }

    private async Task StreamTtsTextToCallerAsync(PeerSession peer, TtsPlaybackItem item, CancellationToken cancellationToken)
    {
        var text = item.Text;
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        peer.TurnManager.BeginAssistantSpeech();

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var clientFactory = scope.ServiceProvider.GetRequiredService<IHttpClientFactory>();
            var client = clientFactory.CreateClient("PythonPipeline");

            _logger.LogInformation(
                "[TTS STREAM] request callId={CallId} chunk={Chunk} textChars={TextChars}",
                peer.CallId,
                item.ChunkNumber,
                text.Length);

            var requestMessage = new HttpRequestMessage(HttpMethod.Post, "/tts/pcm-stream")
            {
                Content = JsonContent.Create(new StreamingTtsRequest(text, peer.CallId))
            };

            var postTask = client.SendAsync(requestMessage, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

            // While waiting for the HTTP POST and Edge-TTS to generate the first chunks, play hold tune
            await PlayHoldTuneWhileWaitingAsync(peer, postTask, cancellationToken);

            using var response = await postTask;

            _logger.LogInformation(
                "[TTS STREAM] response callId={CallId} chunk={Chunk} status={StatusCode} contentType={ContentType}",
                peer.CallId,
                item.ChunkNumber,
                (int)response.StatusCode,
                response.Content.Headers.ContentType?.ToString() ?? "(none)");

            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            await StreamPcm48kToRtpAsync(peer, stream, item.ChunkNumber, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("WebRtcHandler: streaming TTS cancelled callId={CallId} chunk={Chunk}", peer.CallId, item.ChunkNumber);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "WebRtcHandler: streaming TTS failed callId={CallId} chunk={Chunk}", peer.CallId, item.ChunkNumber);
        }
        finally
        {
            peer.TurnManager.CompleteAssistantSpeech();
        }
    }

    private async Task PlayHoldTuneWhileWaitingAsync(PeerSession peer, Task waitTask, CancellationToken cancellationToken)
    {
        var pcm48k = peer.CachedHoldTunePcm;
        if (pcm48k is null || pcm48k.Length == 0)
        {
            return;
        }

        const int samplesPerFrame = 960;
        const int bytesPerSample = 2;
        const int frameBytes = samplesPerFrame * bytesPerSample;
        var gainMultiplier = Math.Max(1f, _options.Value.TtsOutputGainMultiplier);

        #pragma warning disable CS0618
        var encoder = new OpusEncoder(WebRtcOpusSampleRate, WebRtcOpusChannels, OpusApplication.OPUS_APPLICATION_AUDIO);
        #pragma warning restore CS0618

        var encodedBuffer = new byte[4000];
        var pcmFrame = new short[samplesPerFrame];
        var opusPcmFrame = new short[samplesPerFrame * WebRtcOpusChannels];
        var offset = peer.HoldTuneOffset;

        while (!waitTask.IsCompleted && !cancellationToken.IsCancellationRequested)
        {
            if (offset >= pcm48k.Length)
            {
                offset = 0;
            }

            var remaining = pcm48k.Length - offset;
            var copyBytes = Math.Min(frameBytes, remaining);

            Array.Clear(pcmFrame, 0, pcmFrame.Length);
            Buffer.BlockCopy(pcm48k, offset, pcmFrame, 0, copyBytes);

            ApplyGainInPlace(pcmFrame, GetPlaybackGain(peer, gainMultiplier));

            ExpandMonoToWebRtcChannels(pcmFrame, opusPcmFrame);
            var encodedLength = encoder.Encode(opusPcmFrame.AsSpan(), samplesPerFrame, encodedBuffer.AsSpan(), encodedBuffer.Length);

            if (encodedLength > 0)
            {
                var payload = new byte[encodedLength];
                Buffer.BlockCopy(encodedBuffer, 0, payload, 0, encodedLength);
                peer.PeerConnection.SendAudio(960u, payload);
                Interlocked.Increment(ref peer.OutboundRtpPackets);
            }

            offset += copyBytes;

            try
            {
                await Task.Delay(20, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
        peer.HoldTuneOffset = offset;
    }

    private async Task StreamPcm48kToRtpAsync(PeerSession peer, Stream stream, int chunkNumber, CancellationToken cancellationToken)
    {
        const int targetSamplesPerFrame = 960;  // 20ms at 48kHz
        const int sourceSamplesPerFrame = 320;  // 20ms at 16kHz
        const int bytesPerSample = 2;
        const int sourceFrameBytes = sourceSamplesPerFrame * bytesPerSample; // 640 bytes
        var gainMultiplier = Math.Max(1f, _options.Value.TtsOutputGainMultiplier);

        #pragma warning disable CS0618
        var encoder = new OpusEncoder(WebRtcOpusSampleRate, WebRtcOpusChannels, OpusApplication.OPUS_APPLICATION_AUDIO);
        #pragma warning restore CS0618

        var readBuffer = new byte[8192];
        var pcmByteQueue = new Queue<byte>(sourceFrameBytes * 8);
        var sourcePcm16k = new short[sourceSamplesPerFrame];
        var pcmFrame = new short[targetSamplesPerFrame];
        var opusPcmFrame = new short[targetSamplesPerFrame * WebRtcOpusChannels];
        var encodedBuffer = new byte[4000];
        var packetsSent = 0;
        var encodeFailures = 0;
        var totalPcmStreamBytes = 0;

        var isFirstRead = true;

        while (!cancellationToken.IsCancellationRequested)
        {
            int bytesRead;
            if (isFirstRead)
            {
                isFirstRead = false;
                var readTask = stream.ReadAsync(readBuffer.AsMemory(0, readBuffer.Length), cancellationToken).AsTask();
                
                // Keep playing hold tune while waiting for the first chunk of actual speech data from the stream
                await PlayHoldTuneWhileWaitingAsync(peer, readTask, cancellationToken);
                
                bytesRead = await readTask;
            }
            else
            {
                bytesRead = await stream.ReadAsync(readBuffer.AsMemory(0, readBuffer.Length), cancellationToken);
            }

            if (bytesRead == 0)
            {
                break;
            }

            totalPcmStreamBytes += bytesRead;
            for (var i = 0; i < bytesRead; i++)
            {
                pcmByteQueue.Enqueue(readBuffer[i]);
            }

            while (pcmByteQueue.Count >= sourceFrameBytes && !cancellationToken.IsCancellationRequested)
            {
                var frameBytesBuffer = new byte[sourceFrameBytes];
                for (var i = 0; i < sourceFrameBytes; i++)
                {
                    frameBytesBuffer[i] = pcmByteQueue.Dequeue();
                }

                Buffer.BlockCopy(frameBytesBuffer, 0, sourcePcm16k, 0, sourceFrameBytes);

                // Upsample 16kHz to 48kHz (3x interpolation)
                var outIndex = 0;
                for (var i = 0; i < sourcePcm16k.Length; i++)
                {
                    var sample = sourcePcm16k[i];
                    pcmFrame[outIndex++] = sample;
                    pcmFrame[outIndex++] = sample;
                    pcmFrame[outIndex++] = sample;
                }

                ApplyGainInPlace(pcmFrame, GetPlaybackGain(peer, gainMultiplier));

                ExpandMonoToWebRtcChannels(pcmFrame, opusPcmFrame);
                var encodedLength = encoder.Encode(
                    opusPcmFrame.AsSpan(),
                    targetSamplesPerFrame,
                    encodedBuffer.AsSpan(),
                    encodedBuffer.Length);

                if (encodedLength > 0)
                {
                    var payload = new byte[encodedLength];
                    Buffer.BlockCopy(encodedBuffer, 0, payload, 0, encodedLength);
                    TrackOutboundSpeech(peer, pcmFrame);
                    peer.PeerConnection.SendAudio(960u, payload);
                    packetsSent++;
                    var packetCount = Interlocked.Increment(ref peer.OutboundRtpPackets);
                    if (packetsSent == 1 || packetsSent % 50 == 0)
                    {
                        _logger.LogInformation(
                            "[RTP OUT] callId={CallId} packet={PacketCount} chunk={Chunk} pcmBytes={PcmBytes} opusBytes={OpusBytes} timestampStep={TimestampStep} rms={Rms:F1}",
                            peer.CallId,
                            packetCount,
                            chunkNumber,
                            sourceFrameBytes,
                            encodedLength,
                            targetSamplesPerFrame,
                            ComputeAudioRms(pcmFrame));
                    }
                }
                else
                {
                    encodeFailures++;
                }

                await Task.Delay(20, cancellationToken);
            }
        }

        if (pcmByteQueue.Count > 0 && !cancellationToken.IsCancellationRequested)
        {
            // Pad remainder with silence so it forms a complete 20ms frame at 16kHz
            Array.Clear(sourcePcm16k, 0, sourcePcm16k.Length);
            var tail = pcmByteQueue.ToArray();
            Buffer.BlockCopy(tail, 0, sourcePcm16k, 0, Math.Min(tail.Length, sourceFrameBytes));

            // Upsample remainder
            var outIndex = 0;
            for (var i = 0; i < sourcePcm16k.Length; i++)
            {
                var sample = sourcePcm16k[i];
                pcmFrame[outIndex++] = sample;
                pcmFrame[outIndex++] = sample;
                pcmFrame[outIndex++] = sample;
            }

            ApplyGainInPlace(pcmFrame, GetPlaybackGain(peer, gainMultiplier));
            ExpandMonoToWebRtcChannels(pcmFrame, opusPcmFrame);
            var encodedLength = encoder.Encode(opusPcmFrame.AsSpan(), targetSamplesPerFrame, encodedBuffer.AsSpan(), encodedBuffer.Length);
            if (encodedLength > 0)
            {
                var payload = new byte[encodedLength];
                Buffer.BlockCopy(encodedBuffer, 0, payload, 0, encodedLength);
                TrackOutboundSpeech(peer, pcmFrame);
                peer.PeerConnection.SendAudio(960u, payload);
                packetsSent++;
                Interlocked.Increment(ref peer.OutboundRtpPackets);
            }
        }

        _logger.LogInformation(
            "WebRtcHandler: completed streaming TTS RTP send callId={CallId}, chunk={Chunk}, pcmStreamBytes={PcmStreamBytes}, packets={PacketsSent}, encodeFailures={EncodeFailures}",
            peer.CallId,
            chunkNumber,
            totalPcmStreamBytes,
            packetsSent,
            encodeFailures);
    }

    private static void ApplyGainInPlace(short[] samples, float gain)
    {
        if (Math.Abs(gain - 1f) < 0.001f)
        {
            return;
        }

        for (var i = 0; i < samples.Length; i++)
        {
            var amplified = (int)MathF.Round(samples[i] * gain);
            if (amplified > short.MaxValue)
            {
                samples[i] = short.MaxValue;
            }
            else if (amplified < short.MinValue)
            {
                samples[i] = short.MinValue;
            }
            else
            {
                samples[i] = (short)amplified;
            }
        }
    }

    private static void ExpandMonoToWebRtcChannels(ReadOnlySpan<short> monoSamples, Span<short> outputSamples)
    {
        if (WebRtcOpusChannels == MonoChannels)
        {
            monoSamples.CopyTo(outputSamples);
            return;
        }

        var required = monoSamples.Length * WebRtcOpusChannels;
        if (outputSamples.Length < required)
        {
            throw new ArgumentException("Output buffer is too small for WebRTC channel expansion.", nameof(outputSamples));
        }

        var outputIndex = 0;
        for (var i = 0; i < monoSamples.Length; i++)
        {
            var sample = monoSamples[i];
            for (var channel = 0; channel < WebRtcOpusChannels; channel++)
            {
                outputSamples[outputIndex++] = sample;
            }
        }
    }

    private static double ComputeAudioRmsBytes(ReadOnlySpan<byte> pcm16Bytes)
    {
        if (pcm16Bytes.Length < 2)
        {
            return 0;
        }

        var evenLength = pcm16Bytes.Length - (pcm16Bytes.Length % 2);
        return ComputeAudioRms(MemoryMarshal.Cast<byte, short>(pcm16Bytes.Slice(0, evenLength)));
    }

    private static double ComputeAudioRms(ReadOnlySpan<short> samples)
    {
        if (samples.IsEmpty)
        {
            return 0;
        }

        double energy = 0;
        for (var i = 0; i < samples.Length; i++)
        {
            energy += samples[i] * samples[i];
        }

        return Math.Sqrt(energy / samples.Length);
    }

    private float GetPlaybackGain(PeerSession peer, float baseGain)
    {
        if (!peer.TurnManager.IsUserSpeaking && !peer.EchoSuppressor.IsRecentlySuppressingEcho())
        {
            return baseGain;
        }

        var ducking = (float)Math.Clamp(_options.Value.PlaybackDuckingMultiplier, 0.05, 1.0);
        return Math.Max(0.05f, baseGain * ducking);
    }

    private static void TrackOutboundSpeech(PeerSession peer, ReadOnlySpan<short> samples)
    {
        if (samples.IsEmpty)
        {
            return;
        }

        long energy = 0;
        for (var i = 0; i < samples.Length; i++)
        {
            var sample = samples[i];
            energy += sample * sample;
        }

        lock (peer.EchoReferenceLock)
        {
            peer.LastOutboundRms = Math.Sqrt(energy / (double)samples.Length);
            peer.LastOutboundTicks = Environment.TickCount64;

            var outIndex = 0;
            for (var i = 0; i + 2 < samples.Length && outIndex < peer.LastOutbound16kFrame.Length; i += 3)
            {
                peer.LastOutbound16kFrame[outIndex++] = samples[i];
            }

            peer.LastOutbound16kLength = outIndex;
        }
    }

    private static void InterruptPlayback(PeerSession peer, InterruptReason reason)
    {
        if (reason != InterruptReason.TtsReady)
        {
            peer.TurnManager.CancelAssistantSpeech();

            lock (peer.PlaybackLock)
            {
                try
                {
                    peer.PlaybackCts?.Cancel();
                }
                catch
                {
                }
            }

            while (peer.OutputQueue.Reader.TryRead(out _))
            {
            }
        }
        else
        {
            // TtsReady: gracefully interrupt only the hold tune
            lock (peer.PlaybackLock)
            {
                if (peer.CurrentPlaybackItem?.ItemType == PlaybackItemType.HoldTune)
                {
                    try
                    {
                        peer.PlaybackCts?.Cancel();
                    }
                    catch
                    {
                    }
                }
            }

            var itemsToKeep = new System.Collections.Generic.List<TtsPlaybackItem>();
            while (peer.OutputQueue.Reader.TryRead(out var item))
            {
                if (item.ItemType != PlaybackItemType.HoldTune)
                {
                    itemsToKeep.Add(item);
                }
            }
            foreach (var item in itemsToKeep)
            {
                peer.OutputQueue.Writer.TryWrite(item);
            }
        }
    }

    private static void FillComfortNoiseFrame(short[] samples)
    {
        // Very low-level pseudo-random noise keeps RTP/audio activity alive without audible speech.
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = (short)Random.Shared.Next(-3, 4);
        }
    }

    private async Task PlayGreetingAsync(string callId, CancellationToken cancellationToken)
    {
        const string greetingText = "Hello! How can I help you today?";

        try
        {
            PeerSession? peer;
            lock (_peerLock)
            {
                _peerSessions.TryGetValue(callId, out peer);
            }

            if (peer is null)
            {
                _logger.LogWarning("WebRtcHandler: no active peer session for greeting callId={CallId}", callId);
                return;
            }

            await peer.OutputQueue.Writer.WriteAsync(TtsPlaybackItem.FromText(0, greetingText), cancellationToken);
            _logger.LogInformation("WebRtcHandler: greeting played for callId={CallId}", callId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "WebRtcHandler: greeting playback failed for callId={CallId}", callId);
        }
    }

    // ── Filler audio: fetch from Python /filler and play while pipeline runs ─
    private async Task FetchAndPlayFillerAsync(PeerSession peer, string sessionId, int chunkNumber, CancellationToken cancellationToken)
    {
        try
        {
            var language = "en";
            var transcript = string.Empty;

            if (_redis != null && !string.IsNullOrEmpty(sessionId))
            {
                var sub = _redis.GetSubscriber();
                var channel = new RedisChannel($"stt_ready:{sessionId}:{chunkNumber}", RedisChannel.PatternMode.Literal);
                
                var tcs = new TaskCompletionSource<(string Language, string Transcript)>(TaskCreationOptions.RunContinuationsAsynchronously);
                
                await sub.SubscribeAsync(channel, (ch, msg) => {
                    try {
                        var doc = System.Text.Json.JsonDocument.Parse(msg.ToString());
                        var lang = doc.RootElement.GetProperty("language").GetString() ?? "en";
                        var trans = doc.RootElement.GetProperty("transcript").GetString() ?? "";
                        tcs.TrySetResult((lang, trans));
                    } catch {
                        tcs.TrySetResult(("en", ""));
                    }
                });

                // Wait for STT to finish, but timeout after 3 seconds just in case
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));

                try {
                    await using var reg = timeoutCts.Token.Register(() => tcs.TrySetCanceled());
                    var result = await tcs.Task;
                    language = result.Language;
                    transcript = result.Transcript;
                    
                    _logger.LogInformation("[FILLER] STT ready received via PubSub sessionId={SessionId} chunk={Chunk} language={Language} transcriptPreview={Preview}", sessionId, chunkNumber, language, transcript.Length > 20 ? transcript[..20] : transcript);
                }
                catch (OperationCanceledException)
                {
                    _logger.LogWarning("[FILLER] Wait for STT PubSub timed out sessionId={SessionId} chunk={Chunk}, defaulting to en", sessionId, chunkNumber);
                }
                finally
                {
                    await sub.UnsubscribeAsync(channel);
                }
            }

            string sttLang = "unknown";
            string ttsLang = "unknown";
            if (_redis != null && !string.IsNullOrEmpty(sessionId))
            {
                try
                {
                    var db = _redis.GetDatabase();
                    var redisStt = await db.StringGetAsync($"voice:{sessionId}:language");
                    var redisTts = await db.StringGetAsync($"voice:{sessionId}:tts_language");
                    if (redisStt.HasValue) sttLang = redisStt.ToString();
                    if (redisTts.HasValue) ttsLang = redisTts.ToString();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[FILLER] Failed to read debug language from Redis");
                }
            }

            _logger.LogInformation(
                "[FILLER_DEBUG] session={SessionId} stt_lang={SttLang} tts_lang={TtsLang} selected_filler_lang={SelectedLang}",
                sessionId,
                sttLang,
                ttsLang,
                language
            );

            var (instructionPcm, holdTunePcm) = _fillerCache.GetFillerPcm(transcript, language);

            if (instructionPcm == null && holdTunePcm == null)
            {
                _logger.LogInformation("[FILLER] filler disabled or empty cache callId={CallId}", peer.CallId);
                return;
            }

            // Phase 1: Play instruction clip (e.g., "One moment please...")
            if (instructionPcm != null && instructionPcm.Length > 0)
            {
                _logger.LogInformation(
                    "[FILLER] playing instruction clip callId={CallId} bytes={Bytes}",
                    peer.CallId, instructionPcm.Length);
                
                // Directly queue pre-decoded PCM
                await peer.OutputQueue.Writer.WriteAsync(TtsPlaybackItem.FromPcm(0, instructionPcm, PlaybackItemType.Instruction), cancellationToken);
            }

            // Phase 2: Play hold tune (gentle background audio)
            if (holdTunePcm != null && holdTunePcm.Length > 0)
            {
                peer.CachedHoldTunePcm = holdTunePcm;

                _logger.LogInformation(
                    "[FILLER] playing hold tune callId={CallId} bytes={Bytes}",
                    peer.CallId, holdTunePcm.Length);
                
                // Directly queue pre-decoded PCM
                await peer.OutputQueue.Writer.WriteAsync(TtsPlaybackItem.FromPcm(0, holdTunePcm, PlaybackItemType.HoldTune), cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Pipeline responded before filler could play — this is fine
            _logger.LogInformation("[FILLER] cancelled (pipeline responded first) callId={CallId}", peer.CallId);
        }
        catch (Exception ex)
        {
            // Filler failure must never block the real response
            _logger.LogWarning(ex, "[FILLER] failed to fetch/play filler callId={CallId}", peer.CallId);
        }
    }

    private sealed class SynthesiseResponse
    {
        [JsonPropertyName("audio_base64")]
        public string AudioBase64 { get; set; } = string.Empty;
    }

    private sealed record StreamingTtsRequest(
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("session_id")] string SessionId);

    // ── Filler audio DTOs ────────────────────────────────────────────────
    private sealed record FillerRequest(
        [property: JsonPropertyName("transcript")] string Transcript,
        [property: JsonPropertyName("session_id")] string SessionId);

    private sealed class FillerResponse
    {
        [JsonPropertyName("instruction_b64")] public string InstructionB64 { get; set; } = "";
        [JsonPropertyName("instruction_ms")] public int InstructionMs { get; set; }
        [JsonPropertyName("tune_b64")] public string TuneB64 { get; set; } = "";
        [JsonPropertyName("tune_ms")] public int TuneMs { get; set; }
        [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    }

    private byte[] ConvertToPcm48kMono16(byte[] audioBytes)
    {
        if (audioBytes.Length <= 44)
        {
            _logger.LogWarning(
                "WebRtcHandler: TTS payload too small to decode bytes={Bytes}",
                audioBytes.Length);
            return Array.Empty<byte>();
        }

        if (LooksLikeWav(audioBytes))
        {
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

                var pcmBytes = directPcm.ToArray();
                _logger.LogInformation(
                    "WebRtcHandler: WAV->PCM bytes {InputBytes}->{PcmBytes} (native 48k mono)",
                    audioBytes.Length,
                    pcmBytes.Length);
                return pcmBytes;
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

            var resampledBytes = resampledPcm.ToArray();
            _logger.LogInformation(
                "WebRtcHandler: WAV resampled to 48k mono inputRate={InputRate} inputChannels={InputChannels} inputBits={InputBits} pcmBytes={PcmBytes}",
                wavReader.WaveFormat.SampleRate,
                wavReader.WaveFormat.Channels,
                wavReader.WaveFormat.BitsPerSample,
                resampledBytes.Length);
            return resampledBytes;
        }

        // Fallback for raw PCM16 mono from a 16k source.
        var fallbackResampled = ResamplePcm16KhzMonoTo48Khz(audioBytes);
        _logger.LogInformation(
            "WebRtcHandler: raw PCM16 assumed 16k and resampled bytes {InputBytes}->{PcmBytes}",
            audioBytes.Length,
            fallbackResampled.Length);
        return fallbackResampled;
    }

    private static byte[] ResamplePcm16KhzMonoTo48Khz(byte[] pcm16kBytes)
    {
        if (pcm16kBytes.Length < 2)
        {
            return Array.Empty<byte>();
        }

        var sampleCount = pcm16kBytes.Length / 2;
        var inputSamples = new short[sampleCount];
        Buffer.BlockCopy(pcm16kBytes, 0, inputSamples, 0, sampleCount * 2);

        var outputSamples = new short[sampleCount * 3];
        var outIndex = 0;
        for (var i = 0; i < inputSamples.Length; i++)
        {
            var sample = inputSamples[i];
            outputSamples[outIndex++] = sample;
            outputSamples[outIndex++] = sample;
            outputSamples[outIndex++] = sample;
        }

        var outputBytes = new byte[outputSamples.Length * 2];
        Buffer.BlockCopy(outputSamples, 0, outputBytes, 0, outputBytes.Length);
        return outputBytes;
    }

    private static bool LooksLikeWav(byte[] data)
    {
        if (data.Length < 12)
        {
            return false;
        }

        return data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F'
            && data[8] == (byte)'W' && data[9] == (byte)'A' && data[10] == (byte)'V' && data[11] == (byte)'E';
    }

    private static List<RTCIceServer> BuildIceServers(WebRtcOptions options)
    {
        var servers = new List<RTCIceServer>();

        foreach (var stun in options.StunServers)
        {
            if (!string.IsNullOrWhiteSpace(stun))
            {
                servers.Add(new RTCIceServer { urls = stun });
            }
        }

        if (!servers.Any(s => s.urls?.Equals("stun:stun.l.google.com:19302", StringComparison.OrdinalIgnoreCase) ?? false))
        {
            servers.Add(new RTCIceServer { urls = "stun:stun.l.google.com:19302" });
        }

        if (!servers.Any(s => s.urls?.Equals("stun:stun1.l.google.com:19302", StringComparison.OrdinalIgnoreCase) ?? false))
        {
            servers.Add(new RTCIceServer { urls = "stun:stun1.l.google.com:19302" });
        }

        foreach (var turn in options.TurnServers)
        {
            if (string.IsNullOrWhiteSpace(turn.Url))
            {
                continue;
            }

            servers.Add(new RTCIceServer
            {
                urls = turn.Url,
                username = turn.Username,
                credential = turn.EffectiveCredential
            });
        }

        return servers;
    }

    private void LogIceServerConfiguration(string callId, WebRtcOptions options)
    {
        foreach (var stun in options.StunServers)
        {
            _logger.LogInformation("[ICE] server type=stun callId={CallId} url={Url}", callId, stun);
        }

        if (options.TurnServers.Count == 0)
        {
            _logger.LogWarning("[ICE] no TURN servers configured callId={CallId}; relay candidates will not be generated. Example placeholder: turn:YOUR_TURN_SERVER:3478", callId);
        }

        foreach (var turn in options.TurnServers)
        {
            _logger.LogInformation(
                "[ICE] server type=turn callId={CallId} url={Url} username_present={UsernamePresent} credential_present={CredentialPresent}",
                callId,
                turn.Url,
                !string.IsNullOrWhiteSpace(turn.Username),
                !string.IsNullOrWhiteSpace(turn.EffectiveCredential));
        }
    }

    private IceGatheringResult GetCurrentIceGatheringResult(RTCPeerConnection peerConnection)
    {
        var sdp = peerConnection.localDescription?.sdp?.ToString() ?? string.Empty;
        var candidates = ParseIceCandidates(sdp);
        return new IceGatheringResult(
            peerConnection.iceGatheringState == RTCIceGatheringState.complete,
            HasServerReflexiveOrRelay(candidates),
            candidates);
    }

    private async Task<IceGatheringResult> ObserveIceGatheringAsync(
        string callId,
        RTCPeerConnection peerConnection,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnIceGatheringStateChanged(RTCIceGatheringState state)
        {
            _logger.LogInformation("[ICE] gathering_state={State} callId={CallId}", state, callId);
            if (state == RTCIceGatheringState.complete)
            {
                tcs.TrySetResult();
            }
        }

        peerConnection.onicegatheringstatechange += OnIceGatheringStateChanged;
        try
        {
            var start = DateTimeOffset.UtcNow;
            while (!cancellationToken.IsCancellationRequested)
            {
                var sdp = peerConnection.localDescription?.sdp?.ToString() ?? string.Empty;
                var candidates = ParseIceCandidates(sdp);
                var hasSrflxOrRelay = HasServerReflexiveOrRelay(candidates);
                var completed = peerConnection.iceGatheringState == RTCIceGatheringState.complete;

                if (completed || hasSrflxOrRelay)
                {
                    _logger.LogInformation(
                        "[ICE] gathering_ready callId={CallId} completed={Completed} has_srflx_or_relay={HasSrflxOrRelay} elapsed_ms={ElapsedMs}",
                        callId,
                        completed,
                        hasSrflxOrRelay,
                        (DateTimeOffset.UtcNow - start).TotalMilliseconds);
                    LogIceCandidates(callId, candidates);
                    return new IceGatheringResult(completed, hasSrflxOrRelay, candidates);
                }

                var remaining = timeout - (DateTimeOffset.UtcNow - start);
                if (remaining <= TimeSpan.Zero)
                {
                    var hasHost = candidates.Any(c => c.Type.Equals("host", StringComparison.OrdinalIgnoreCase));
                    _logger.LogWarning(
                        "[ICE] gathering_timeout callId={CallId} completed={Completed} has_host={HasHost} has_srflx_or_relay={HasSrflxOrRelay} timeout_ms={TimeoutMs}; continuing with available candidates.",
                        callId,
                        completed,
                        hasHost,
                        hasSrflxOrRelay,
                        timeout.TotalMilliseconds);
                    LogIceCandidates(callId, candidates);

                    return new IceGatheringResult(completed, hasSrflxOrRelay, candidates);
                }

                var delay = Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
                var completedTask = await Task.WhenAny(tcs.Task, delay);
                if (completedTask == tcs.Task)
                {
                    continue;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            return new IceGatheringResult(false, false, Array.Empty<IceCandidateInfo>());
        }
        finally
        {
            peerConnection.onicegatheringstatechange -= OnIceGatheringStateChanged;
        }
    }

    private async Task<bool> WaitForIceConnectedAsync(
        string callId,
        RTCPeerConnection peerConnection,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (peerConnection.iceConnectionState == RTCIceConnectionState.connected)
        {
            _logger.LogInformation(
                "WebRtcHandler: ICE already connected before ACCEPT callId={CallId} state={State}",
                callId,
                peerConnection.iceConnectionState);
            return true;
        }

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnIceConnectionStateChanged(RTCIceConnectionState state)
        {
            _logger.LogInformation("WebRtcHandler: ICE connectivity wait state callId={CallId}, state={State}", callId, state);
            if (state == RTCIceConnectionState.connected)
            {
                tcs.TrySetResult(true);
            }
            else if (state is RTCIceConnectionState.failed or RTCIceConnectionState.closed)
            {
                tcs.TrySetResult(false);
            }
        }

        peerConnection.oniceconnectionstatechange += OnIceConnectionStateChanged;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var delayTask = Task.Delay(timeout, timeoutCts.Token);
            var completedTask = await Task.WhenAny(tcs.Task, delayTask);
            if (completedTask == tcs.Task)
            {
                await timeoutCts.CancelAsync();
                var connected = await tcs.Task;
                if (connected)
                {
                    _logger.LogInformation(
                        "WebRtcHandler: ICE connected before ACCEPT callId={CallId} state={State}",
                        callId,
                        peerConnection.iceConnectionState);
                }
                else
                {
                    _logger.LogWarning(
                        "WebRtcHandler: ICE reached terminal non-connected state before ACCEPT callId={CallId} state={State}; continuing so Meta can complete media establishment.",
                        callId,
                        peerConnection.iceConnectionState);
                }

                return connected;
            }

            cancellationToken.ThrowIfCancellationRequested();
            _logger.LogWarning(
                "WebRtcHandler: ICE did not reach connected within {TimeoutMs} ms before ACCEPT callId={CallId} state={State}; continuing without early termination.",
                timeout.TotalMilliseconds,
                callId,
                peerConnection.iceConnectionState);
            return false;
        }
        finally
        {
            peerConnection.oniceconnectionstatechange -= OnIceConnectionStateChanged;
        }
    }

    private void LogIceCandidateSummary(string callId, string stage, string sdp, bool completed, bool hasSrflxOrRelay)
    {
        var candidates = ParseIceCandidates(sdp);
        var types = candidates.Count == 0
            ? "(none)"
            : string.Join(", ", candidates.GroupBy(c => c.Type).Select(g => $"{g.Key}:{g.Count()}"));

        _logger.LogInformation(
            "WebRtcHandler: SDP ICE summary callId={CallId} stage={Stage} completed={Completed} hasSrflxOrRelay={HasSrflxOrRelay} candidateTypes={Types}",
            callId,
            stage,
            completed,
            hasSrflxOrRelay,
            types);

        if (candidates.Count == 0)
        {
            _logger.LogWarning(
                "WebRtcHandler: SDP has no ICE candidates callId={CallId} stage={Stage}",
                callId,
                stage);
        }

        if (!completed && !hasSrflxOrRelay)
        {
            _logger.LogWarning(
                "[ICE] SDP answer contains no srflx/relay yet callId={CallId} stage={Stage}; continuing with available candidates and background trickle logging.",
                callId,
                stage);
        }

        if (_options.Value.TurnServers.Count > 0 && candidates.Count > 0 && !candidates.Any(c => c.Type.Equals("relay", StringComparison.OrdinalIgnoreCase)))
        {
            _logger.LogWarning(
                "WebRtcHandler: TURN is configured but no relay candidates were discovered callId={CallId} stage={Stage}; verify TURN reachability, credentials, and transport policy.",
                callId,
                stage);
        }

        LogIceCandidates(callId, candidates);
    }

    private void LogIceCandidates(string callId, IReadOnlyList<IceCandidateInfo> candidates)
    {
        foreach (var candidate in candidates)
        {
            _logger.LogInformation(
                "[ICE] candidate type={Type} protocol={Protocol} ip={Ip} port={Port} callId={CallId}",
                candidate.Type,
                candidate.Protocol,
                candidate.Ip,
                candidate.Port,
                callId);
        }
    }

    private static bool HasServerReflexiveOrRelay(IReadOnlyList<IceCandidateInfo> candidates)
        => candidates.Any(c =>
            c.Type.Equals("srflx", StringComparison.OrdinalIgnoreCase) ||
            c.Type.Equals("relay", StringComparison.OrdinalIgnoreCase));

    private static List<IceCandidateInfo> ParseIceCandidates(string sdp)
    {
        var candidates = new List<IceCandidateInfo>();
        var normalized = (sdp ?? string.Empty)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\r", "\n", StringComparison.Ordinal);

        foreach (var line in normalized.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.StartsWith("a=candidate:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var parts = line["a=candidate:".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 8)
            {
                continue;
            }

            var protocol = parts[2];
            var ip = parts[4];
            var port = int.TryParse(parts[5], out var parsedPort) ? parsedPort : 0;
            var typeIndex = Array.FindIndex(parts, p => p.Equals("typ", StringComparison.OrdinalIgnoreCase));
            var type = typeIndex >= 0 && typeIndex + 1 < parts.Length ? parts[typeIndex + 1] : "unknown";
            candidates.Add(new IceCandidateInfo(type, ip, port, protocol));
        }

        return candidates;
    }

    private string HardenSdpForMeta(string sdp, string? configuredPublicIp)
    {
        var normalized = (sdp ?? string.Empty)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\r", "\n", StringComparison.Ordinal);

        var lines = normalized.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();

        int? localAudioPort = null;
        foreach (var line in lines)
        {
            if (!line.StartsWith("a=candidate:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var match = Regex.Match(
                line,
                "^a=candidate:\\S+\\s+\\d+\\s+\\S+\\s+\\d+\\s+\\S+\\s+(\\d+)\\s+typ\\s+host",
                RegexOptions.IgnoreCase);

            if (match.Success && int.TryParse(match.Groups[1].Value, out var parsedPort) && parsedPort > 0)
            {
                localAudioPort = parsedPort;
                break;
            }
        }

        // Meta expects SHA-256 token uppercase in fingerprint attribute.
        for (var i = 0; i < lines.Count; i++)
        {
            lines[i] = Regex.Replace(
                lines[i],
                "^a=fingerprint:sha-256\\s",
                "a=fingerprint:SHA-256 ",
                RegexOptions.IgnoreCase);
        }

        // Remove non-routable host candidates rejected by Meta (loopback + RFC1918 ranges).
        lines = lines
            .Where(line =>
                !Regex.IsMatch(line, "^a=candidate:.*\\s127\\.0\\.0\\.1\\s", RegexOptions.IgnoreCase) &&
                !Regex.IsMatch(line, "^a=candidate:.*\\s10\\.\\d{1,3}\\.\\d{1,3}\\.\\d{1,3}\\s", RegexOptions.IgnoreCase) &&
                !Regex.IsMatch(line, "^a=candidate:.*\\s172\\.(1[6-9]|2\\d|3[0-1])\\.\\d{1,3}\\.\\d{1,3}\\s", RegexOptions.IgnoreCase) &&
                !Regex.IsMatch(line, "^a=candidate:.*\\s192\\.168\\.\\d{1,3}\\.\\d{1,3}\\s", RegexOptions.IgnoreCase) &&
                !Regex.IsMatch(line, "^a=candidate:.*\\slocalhost\\s", RegexOptions.IgnoreCase))
            .ToList();

        // Ensure we respond as answerer with passive DTLS role only.
        lines = lines
            .Where(line => !line.StartsWith("a=setup:", StringComparison.OrdinalIgnoreCase))
            .ToList();

        EnsureSdpAttribute(lines, "a=setup:passive");
        EnsureSdpAttribute(lines, "a=mid:0");

        var publicIp = configuredPublicIp?.Trim() ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(publicIp))
        {
            // If configured, force c-line to public IP so Meta does not see 0.0.0.0.
            var replaced = false;
            for (var i = 0; i < lines.Count; i++)
            {
                if (lines[i].StartsWith("o=", StringComparison.OrdinalIgnoreCase))
                {
                    lines[i] = Regex.Replace(
                        lines[i],
                        "IN IP4\\s+\\d{1,3}(?:\\.\\d{1,3}){3}",
                        $"IN IP4 {publicIp}",
                        RegexOptions.IgnoreCase);
                }

                if (!lines[i].StartsWith("c=IN IP4 ", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                lines[i] = $"c=IN IP4 {publicIp}";
                replaced = true;
            }

            if (!replaced)
            {
                var insertIndex = lines.FindIndex(l => l.StartsWith("t=", StringComparison.OrdinalIgnoreCase));
                if (insertIndex >= 0)
                {
                    lines.Insert(insertIndex + 1, $"c=IN IP4 {publicIp}");
                }
            }

            if (localAudioPort is > 0)
            {
                for (var i = 0; i < lines.Count; i++)
                {
                    if (!lines[i].StartsWith("m=audio ", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    lines[i] = Regex.Replace(
                        lines[i],
                        "^m=audio\\s+\\d+\\s",
                        $"m=audio {localAudioPort.Value} ",
                        RegexOptions.IgnoreCase);
                }

                var candidateLine = $"a=candidate:1 1 UDP 2130706431 {publicIp} {localAudioPort.Value} typ host";
                if (!lines.Any(l => l.Equals(candidateLine, StringComparison.OrdinalIgnoreCase)))
                {
                    var midIndex = lines.FindIndex(l => l.StartsWith("a=mid:", StringComparison.OrdinalIgnoreCase));
                    if (midIndex >= 0)
                    {
                        lines.Insert(midIndex + 1, candidateLine);
                    }
                    else
                    {
                        var mediaIndex = lines.FindIndex(l => l.StartsWith("m=audio", StringComparison.OrdinalIgnoreCase));
                        if (mediaIndex >= 0)
                        {
                            lines.Insert(mediaIndex + 1, candidateLine);
                        }
                        else
                        {
                            lines.Add(candidateLine);
                        }
                    }
                }

                _logger.LogInformation(
                    "WebRtcHandler: injected ICE candidate {PublicIp}:{RtpPort}",
                    publicIp,
                    localAudioPort.Value);
            }
            else
            {
                _logger.LogWarning(
                    "WebRtcHandler: could not inject ICE candidate; parsed local RTP port is unavailable. publicIp={PublicIp}",
                    publicIp);
            }
        }

        // SDP should be CRLF-terminated.
        return string.Join("\r\n", lines) + "\r\n";
    }

    private static void EnsureSdpAttribute(List<string> lines, string attributeLine)
    {
        if (lines.Any(line => line.Equals(attributeLine, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var mediaIndex = lines.FindIndex(line => line.StartsWith("m=audio", StringComparison.OrdinalIgnoreCase));
        if (mediaIndex < 0)
        {
            lines.Add(attributeLine);
            return;
        }

        var insertIndex = mediaIndex + 1;
        while (insertIndex < lines.Count && !lines[insertIndex].StartsWith("m=", StringComparison.OrdinalIgnoreCase))
        {
            insertIndex++;
        }

        lines.Insert(insertIndex, attributeLine);
    }

    private static OpusDecoder CreateOpusDecoder()
    {
        var candidateTypeNames = new[]
        {
            "Concentus.Structs.OpusCodecFactory",
            "Concentus.OpusCodecFactory",
            "Concentus.Native.OpusCodecFactory"
        };

        foreach (var typeName in candidateTypeNames)
        {
            var factoryType = Type.GetType(typeName)
                ?? AppDomain.CurrentDomain.GetAssemblies()
                    .Select(a => a.GetType(typeName, throwOnError: false, ignoreCase: false))
                    .FirstOrDefault(t => t is not null);

            if (factoryType is null)
            {
                continue;
            }

            var createDecoder = factoryType.GetMethod(
                "CreateDecoder",
                BindingFlags.Public | BindingFlags.Static,
                binder: null,
                types: new[] { typeof(int), typeof(int) },
                modifiers: null);

            if (createDecoder?.Invoke(null, new object[] { WebRtcOpusSampleRate, WebRtcOpusChannels }) is OpusDecoder decoder)
            {
                return decoder;
            }
        }

        // Compatibility fallback: some Concentus builds do not expose OpusCodecFactory.
        // The constructor remains valid and keeps call setup functional.
#pragma warning disable CS0618
        return new OpusDecoder(WebRtcOpusSampleRate, WebRtcOpusChannels);
#pragma warning restore CS0618
    }
}
