using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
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

namespace VoiceBot.Application.Services;

public sealed class WebRtcHandler : IWebRtcHandler
{
    private const int WebRtcOpusSampleRate = 48000;
    private const int PipelinePcmSampleRate = 16000;
    private const int MonoChannels = 1;
    private const int MinPipelineChunkBytes = 160000;

    private sealed class PeerSession
    {
        public required string CallId { get; init; }
        public required RTCPeerConnection PeerConnection { get; init; }
        public required OpusDecoder OpusDecoder { get; init; }
        public short[] Pcm48kBuffer { get; } = ArrayPool<short>.Shared.Rent(5760);
        public short[] Pcm16kBuffer { get; } = ArrayPool<short>.Shared.Rent(1920);
        public object DecodeLock { get; } = new();

        public void DisposeBuffers()
        {
            ArrayPool<short>.Shared.Return(Pcm48kBuffer);
            ArrayPool<short>.Shared.Return(Pcm16kBuffer);
        }
    }

    private readonly ISessionManager _sessionManager;
    private readonly IMetaApiService _metaApiService;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptions<WebRtcOptions> _options;
    private readonly ILogger<WebRtcHandler> _logger;
    private readonly Dictionary<string, PeerSession> _peerSessions = new();
    private readonly object _peerLock = new();
    private readonly HashSet<string> _preAcceptSent = new(StringComparer.Ordinal);
    private readonly HashSet<string> _acceptSent = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _keepAliveTasks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _firstRtpTcs = new(StringComparer.Ordinal);

    public WebRtcHandler(
        ISessionManager sessionManager,
        IMetaApiService metaApiService,
        IServiceScopeFactory scopeFactory,
        IOptions<WebRtcOptions> options,
        ILogger<WebRtcHandler> logger)
    {
        _sessionManager = sessionManager;
        _metaApiService = metaApiService;
        _scopeFactory = scopeFactory;
        _options = options;
        _logger = logger;
    }

    public async Task<string> InitializeSessionAsync(string callId, string sdpOffer, CancellationToken cancellationToken = default)
    {
        PurgeInactiveSessions();

        if (_sessionManager.TryGet(callId, out var existingSession) && existingSession is not null)
        {
            lock (existingSession.SyncRoot)
            {
                existingSession.PendingChunks.Clear();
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

            StopKeepAlive(callId);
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
        await WaitForIceGatheringCompleteAsync(peerConnection, TimeSpan.FromSeconds(8), cancellationToken);

        if (peerConnection.iceGatheringState != RTCIceGatheringState.complete)
        {
            _logger.LogWarning(
                "WebRtcHandler: ICE gathering not complete within timeout for callId={CallId}; continuing with best-effort SDP. Configure STUN/TURN to obtain public candidates.",
                callId);
        }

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

        localSdp = HardenSdpForMeta(localSdp, _options.Value.PublicIp);
        _logger.LogInformation("WebRtcHandler: hardened SDP answer for callId={CallId}:{NewLine}{Sdp}", callId, Environment.NewLine, localSdp);

        var chunkBytes = Math.Max(
            ComputeChunkBytes(_options.Value.InputSampleRate, _options.Value.AudioChunkDuration),
            MinPipelineChunkBytes);

        var session = _sessionManager.CreateOrUpdate(callId, sdpOffer);
        session.SdpAnswer = localSdp;
        session.AudioBuffer = new AudioBuffer
        {
            SampleRate = _options.Value.InputSampleRate,
            Buffer = new byte[chunkBytes * 2],
            MaxLength = chunkBytes,
            CurrentLength = 0
        };

        lock (_peerLock)
        {
            _peerSessions[callId] = new PeerSession
            {
                CallId = callId,
                PeerConnection = peerConnection,
                OpusDecoder = CreateOpusDecoder()
            };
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

                _logger.LogInformation("WebRtcHandler: pre_accept sent, now sending ACCEPT to pickup for callId={CallId}", callId);
                var sentAccept = await SendAcceptActionToMetaAsync(callId, localSdp);
                if (sentAccept)
                {
                    _logger.LogInformation("WebRtcHandler: ACCEPT sent successfully - call picked up for callId={CallId}", callId);
                    StartKeepAlive(callId);
                    
                    // Wait for first RTP packet (indicating DTLS is ready) or timeout after 10 seconds
                    if (_firstRtpTcs.TryGetValue(callId, out var rtpTcs))
                    {
                        var completedTask = await Task.WhenAny(rtpTcs.Task, Task.Delay(10000, cancellationToken));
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
                                "WebRtcHandler: no RTP received within 10 seconds after ACCEPT; no DTLS confirmation for callId={CallId}",
                                callId);
                            await EndSessionAsync(callId, "no_rtp_after_accept", cancellationToken);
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
            "WebRtcHandler: initialized callId={CallId}, chunkBytes={ChunkBytes}, maxCalls={MaxCalls}",
            callId,
            chunkBytes,
            _options.Value.MaxConcurrentCalls);

        return localSdp;
    }

    public async Task HandleIncomingAudioAsync(string callId, byte[] audioBytes, int sampleRate, CancellationToken cancellationToken = default)
    {
        await BufferIncomingPcmAsync(callId, audioBytes, sampleRate, cancellationToken);
    }

    private async Task BufferIncomingPcmAsync(string callId, ReadOnlyMemory<byte> audioBytes, int sampleRate, CancellationToken cancellationToken = default)
    {
        if (!_sessionManager.TryGet(callId, out var session) || !session.IsActive)
        {
            _logger.LogWarning(
                "WebRtcHandler: session not found or inactive callId={CallId}",
                callId);
            throw new KeyNotFoundException($"Session not found for callId={callId}");
        }

        session.LastActivityUtc = DateTime.UtcNow;

        // For now we assume incoming payload is PCM16 mono. If sample rate differs,
        // keep metadata in session and process with current buffer cadence.
        if (sampleRate > 0)
        {
            session.AudioBuffer.SampleRate = sampleRate;
        }

        lock (session.SyncRoot)
        {
            EnsureCapacity(session, audioBytes.Length);

            audioBytes.Span.CopyTo(session.AudioBuffer.Buffer.AsSpan(session.AudioBuffer.CurrentLength));
            session.AudioBuffer.CurrentLength += audioBytes.Length;

            _logger.LogInformation(
                "WebRtcHandler: buffered audio callId={CallId} currentBytes={Current}/{Max} chunks={PendingChunks}",
                callId,
                session.AudioBuffer.CurrentLength,
                session.AudioBuffer.MaxLength,
                session.PendingChunks.Count);

            while (session.AudioBuffer.CurrentLength >= session.AudioBuffer.MaxLength)
            {
                var chunk = new byte[session.AudioBuffer.MaxLength];
                Buffer.BlockCopy(session.AudioBuffer.Buffer, 0, chunk, 0, chunk.Length);
                session.PendingChunks.Enqueue(chunk);

                _logger.LogInformation(
                    "WebRtcHandler: chunk ready callId={CallId} chunkNum={Count}",
                    callId,
                    session.ChunkCount + session.PendingChunks.Count);

                var remaining = session.AudioBuffer.CurrentLength - chunk.Length;
                if (remaining > 0)
                {
                    Buffer.BlockCopy(session.AudioBuffer.Buffer, chunk.Length, session.AudioBuffer.Buffer, 0, remaining);
                }

                session.AudioBuffer.CurrentLength = remaining;
            }
        }

        await ProcessPendingChunksAsync(session, cancellationToken);
    }

    public async Task EndSessionAsync(string callId, string reason = "normal", CancellationToken cancellationToken = default)
    {
        if (!_sessionManager.TryRemove(callId, out var session) || session is null)
        {
            return;
        }

        session.IsActive = false;
        session.PendingChunks.Clear();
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

        StopKeepAlive(callId);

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
                stale.PendingChunks.Clear();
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

            StopKeepAlive(stale.CallId);
            _logger.LogInformation("WebRtcHandler: purged inactive session buffers callId={CallId}", stale.CallId);
        }
    }

    public WebRtcSessionState? GetSessionState(string callId)
    {
        return _sessionManager.TryGet(callId, out var session) ? session : null;
    }

    private async Task ProcessPendingChunksAsync(WebRtcSessionState session, CancellationToken cancellationToken)
    {
        if (!await session.ProcessingLock.WaitAsync(0, cancellationToken))
        {
            return;
        }

        try
        {
            while (session.PendingChunks.Count > 0 && session.IsActive)
            {
                var chunk = session.PendingChunks.Dequeue();
                session.ChunkCount++;
                var chunkNumber = session.ChunkCount;

                using var scope = _scopeFactory.CreateScope();
                var orchestrator = scope.ServiceProvider.GetRequiredService<IVoiceOrchestrator>();

                var request = new AudioRequest
                {
                    AudioData = chunk,
                    FileName = $"{session.CallId}-chunk-{chunkNumber}.wav",
                    SessionID = session.CallId
                };

                var ttsTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                ttsTimeoutCts.CancelAfter(TimeSpan.FromMilliseconds(_options.Value.TtsResponseTimeout));

                try
                {
                    // Keep comfort-noise RTP flowing while upstream STT/LLM work is in progress.
                    StartKeepAlive(session.CallId);
                    var (_, text, audio) = await orchestrator.ProcessAudioAsync(request);
                    _logger.LogInformation(
                        "WebRtcHandler: processed callId={CallId} chunk={Chunk} replyChars={ReplyChars} audioBytes={AudioBytes}",
                        session.CallId,
                        chunkNumber,
                        text?.Length ?? 0,
                        audio?.Length ?? 0);

                    if (audio is { Length: > 0 })
                    {
                        await SendTtsAudioToCallerAsync(session.CallId, audio, cancellationToken);
                    }
                }
                catch (OperationCanceledException) when (ttsTimeoutCts.IsCancellationRequested)
                {
                    _logger.LogWarning(
                        "WebRtcHandler: TTS response timeout callId={CallId}, chunk={Chunk}",
                        session.CallId,
                        chunkNumber);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex,
                        "WebRtcHandler: chunk processing failed callId={CallId}, chunk={Chunk}",
                        session.CallId,
                        chunkNumber);
                }
            }
        }
        finally
        {
            session.ProcessingLock.Release();
        }
    }

    private static int ComputeChunkBytes(int sampleRate, int durationMs)
    {
        var bytesPerSample = 2;
        var bytesPerSecond = sampleRate * bytesPerSample;
        return Math.Max(bytesPerSecond * durationMs / 1000, bytesPerSample);
    }

    private static void EnsureCapacity(WebRtcSessionState session, int additionalBytes)
    {
        var required = session.AudioBuffer.CurrentLength + additionalBytes;
        if (required <= session.AudioBuffer.Buffer.Length)
        {
            return;
        }

        var newLength = Math.Max(session.AudioBuffer.Buffer.Length * 2, required);
        var resized = new byte[newLength];
        Buffer.BlockCopy(session.AudioBuffer.Buffer, 0, resized, 0, session.AudioBuffer.CurrentLength);
        session.AudioBuffer.Buffer = resized;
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

            _logger.LogInformation(
                "WebRtcHandler: RTP RECEIVED callId={CallId} remote={Remote} media={Media} payload={Length} sequence={Sequence}",
                callId,
                remoteEndPoint,
                mediaType,
                rtpPacket.Payload.Length,
                rtpPacket.Header.SequenceNumber);

            // Signal first RTP packet (DTLS handshake is complete)
            if (_firstRtpTcs.TryGetValue(callId, out var rtpTcs))
            {
                rtpTcs.TrySetResult(true);
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await HandleIncomingOpusPacketAsync(callId, rtpPacket.Payload);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "WebRtcHandler: RTP decode failed callId={CallId}", callId);
                }
            });
        };

        peerConnection.oniceconnectionstatechange += state =>
        {
            _logger.LogInformation("WebRtcHandler: ICE state callId={CallId}, state={State}", callId, state);
        };

        TryWireDtlsDiagnostics(callId, peerConnection);
    }

    private void TryWireDtlsDiagnostics(string callId, RTCPeerConnection peerConnection)
    {
        var dtlsEvent = peerConnection.GetType().GetEvent("OnDtlsHandshakeComplete");
        if (dtlsEvent is null || dtlsEvent.EventHandlerType is null)
        {
            _logger.LogInformation(
                "WebRtcHandler: RTCPeerConnection does not expose OnDtlsHandshakeComplete; using ICE/RTP logs for DTLS troubleshooting. callId={CallId}",
                callId);
            return;
        }

        try
        {
            Action onComplete = () =>
                _logger.LogInformation("WebRtcHandler: DTLS handshake complete for callId={CallId}", callId);

            var handler = Delegate.CreateDelegate(dtlsEvent.EventHandlerType, onComplete.Target, onComplete.Method);
            dtlsEvent.AddEventHandler(peerConnection, handler);

            _logger.LogInformation(
                "WebRtcHandler: attached DTLS completion diagnostics for callId={CallId}",
                callId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "WebRtcHandler: failed to attach DTLS completion diagnostics; using ICE/RTP logs. callId={CallId}",
                callId);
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

    private Task HandleIncomingOpusPacketAsync(string callId, ReadOnlyMemory<byte> opusPayload)
    {
        _logger.LogInformation(
            "WebRtcHandler: decoding Opus packet callId={CallId} payloadBytes={Bytes}",
            callId,
            opusPayload.Length);

        PeerSession? peer;
        lock (_peerLock)
        {
            _peerSessions.TryGetValue(callId, out peer);
        }

        if (peer is null || opusPayload.IsEmpty)
        {
            _logger.LogWarning(
                "WebRtcHandler: peer is null or payload empty callId={CallId}",
                callId);
            return Task.CompletedTask;
        }

        byte[]? rented = null;
        var length = 0;

        try
        {
            lock (peer.DecodeLock)
            {
                var pcm48k = peer.Pcm48kBuffer.AsSpan();
                var pcm16k = peer.Pcm16kBuffer.AsSpan();

                int decodedSamples;
                try
                {
                    decodedSamples = peer.OpusDecoder.Decode(opusPayload.Span, pcm48k, pcm48k.Length, false);
                    _logger.LogInformation(
                        "WebRtcHandler: Opus decoded callId={CallId} samples={Samples}",
                        callId,
                        decodedSamples);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "WebRtcHandler: Opus decode exception callId={CallId}", callId);
                    return Task.CompletedTask;
                }

                if (decodedSamples <= 0)
                {
                    _logger.LogWarning(
                        "WebRtcHandler: Opus decode returned 0 samples callId={CallId}",
                        callId);
                    return Task.CompletedTask;
                }

                var pcm48kValid = pcm48k.Slice(0, decodedSamples);
                var pcm16Count = decodedSamples / 3;
                if (pcm16Count <= 0)
                {
                    return Task.CompletedTask;
                }

                pcm16k = peer.Pcm16kBuffer.AsSpan(0, pcm16Count);
                var outIndex = 0;
                for (var i = 0; i + 2 < pcm48kValid.Length; i += 3)
                {
                    pcm16k[outIndex++] = pcm48kValid[i];
                }

                var pcmBytes = MemoryMarshal.AsBytes(pcm16k.Slice(0, outIndex));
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

        return BufferIncomingPcmAndReturnBufferAsync(callId, rented, length);
    }

    private async Task BufferIncomingPcmAndReturnBufferAsync(string callId, byte[] rented, int length)
    {
        try
        {
            await BufferIncomingPcmAsync(callId, rented.AsMemory(0, length), PipelinePcmSampleRate);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private async Task SendTtsAudioToCallerAsync(string callId, byte[] ttsAudioBytes, CancellationToken cancellationToken)
    {
        StopKeepAlive(callId);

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

        byte[] pcm48k;
        try
        {
            pcm48k = ConvertToPcm48kMono16(ttsAudioBytes);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "WebRtcHandler: failed to convert TTS audio to PCM callId={CallId}", callId);
            return;
        }

        if (pcm48k.Length == 0)
        {
            _logger.LogWarning("WebRtcHandler: converted TTS audio is empty callId={CallId}", callId);
            return;
        }

        _logger.LogInformation(
            "WebRtcHandler: sending TTS over RTP callId={CallId}, sourceBytes={SourceBytes}, pcm48kBytes={PcmBytes}, gain={Gain}",
            callId,
            ttsAudioBytes.Length,
            pcm48k.Length,
            Math.Max(1f, _options.Value.TtsOutputGainMultiplier));

        const int samplesPerFrame = 960; // 20ms at 48kHz.
        const int bytesPerSample = 2;    // PCM16 mono.
        const int frameBytes = samplesPerFrame * bytesPerSample;
        var gainMultiplier = Math.Max(1f, _options.Value.TtsOutputGainMultiplier);

        #pragma warning disable CS0618
        var encoder = new OpusEncoder(WebRtcOpusSampleRate, MonoChannels, OpusApplication.OPUS_APPLICATION_AUDIO);
        #pragma warning restore CS0618
        var encodedBuffer = new byte[4000];
        var pcmFrame = new short[samplesPerFrame];

        var offset = 0;
        var packetsSent = 0;
        var encodeFailures = 0;

        while (offset < pcm48k.Length && !cancellationToken.IsCancellationRequested)
        {
            var remaining = pcm48k.Length - offset;
            var copyBytes = Math.Min(frameBytes, remaining);

            Array.Clear(pcmFrame, 0, pcmFrame.Length);
            Buffer.BlockCopy(pcm48k, offset, pcmFrame, 0, copyBytes);

            ApplyGainInPlace(pcmFrame, gainMultiplier);

            var encodedLength = encoder.Encode(
                pcmFrame.AsSpan(),
                samplesPerFrame,
                encodedBuffer.AsSpan(),
                encodedBuffer.Length);

            if (encodedLength > 0)
            {
                var payload = new byte[encodedLength];
                Buffer.BlockCopy(encodedBuffer, 0, payload, 0, encodedLength);
                peer.PeerConnection.SendAudio(960u, payload);
                packetsSent++;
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
            "WebRtcHandler: completed TTS RTP send callId={CallId}, packets={PacketsSent}, encodeFailures={EncodeFailures}",
            callId,
            packetsSent,
            encodeFailures);

        StartKeepAlive(callId);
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

    private static void FillComfortNoiseFrame(short[] samples)
    {
        // Very low-level pseudo-random noise keeps RTP/audio activity alive without audible speech.
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = (short)Random.Shared.Next(-3, 4);
        }
    }

    private void StartKeepAlive(string callId)
    {
        if (string.IsNullOrWhiteSpace(callId))
        {
            return;
        }

        var cts = new CancellationTokenSource();
        if (!_keepAliveTasks.TryAdd(callId, cts))
        {
            cts.Dispose();
            return;
        }

        _ = Task.Run(async () =>
        {
            #pragma warning disable CS0618
            var encoder = new OpusEncoder(WebRtcOpusSampleRate, MonoChannels, OpusApplication.OPUS_APPLICATION_AUDIO);
            #pragma warning restore CS0618

            var comfortNoisePcm = new short[960]; // 20ms @ 48kHz mono.
            var encoded = new byte[4000];

            try
            {
                while (!cts.Token.IsCancellationRequested)
                {
                    PeerSession? peer;
                    lock (_peerLock)
                    {
                        _peerSessions.TryGetValue(callId, out peer);
                    }

                    if (peer is null)
                    {
                        break;
                    }

                    FillComfortNoiseFrame(comfortNoisePcm);
                    var encodedLength = encoder.Encode(
                        comfortNoisePcm.AsSpan(),
                        comfortNoisePcm.Length,
                        encoded.AsSpan(),
                        encoded.Length);

                    if (encodedLength <= 0)
                    {
                        await Task.Delay(20, cts.Token);
                        continue;
                    }

                    var payload = new byte[encodedLength];
                    Buffer.BlockCopy(encoded, 0, payload, 0, encodedLength);
                    peer.PeerConnection.SendAudio(960u, payload);
                    await Task.Delay(20, cts.Token);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "WebRtcHandler: keepalive loop error callId={CallId}", callId);
            }
            finally
            {
                _keepAliveTasks.TryRemove(callId, out _);
                cts.Dispose();
            }
        }, cts.Token);

        _logger.LogInformation("WebRtcHandler: RTP keepalive started for callId={CallId}", callId);
    }

    private void StopKeepAlive(string callId)
    {
        if (_keepAliveTasks.TryRemove(callId, out var cts))
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
            }
            finally
            {
                cts.Dispose();
            }

            _logger.LogInformation("WebRtcHandler: RTP keepalive stopped for callId={CallId}", callId);
        }
    }

    private async Task PlayGreetingAsync(string callId, CancellationToken cancellationToken)
    {
        const string greetingText = "Hello! How can I help you today?";

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var clientFactory = scope.ServiceProvider.GetRequiredService<IHttpClientFactory>();
            var client = clientFactory.CreateClient("PythonPipeline");

            var response = await client.PostAsJsonAsync(
                "/synthesise",
                new { text = greetingText },
                cancellationToken);

            response.EnsureSuccessStatusCode();

            var payload = await response.Content.ReadFromJsonAsync<SynthesiseResponse>(cancellationToken: cancellationToken);
            if (string.IsNullOrWhiteSpace(payload?.AudioBase64))
            {
                _logger.LogWarning("WebRtcHandler: greeting synth returned empty audio callId={CallId}", callId);
                return;
            }

            var audioBytes = Convert.FromBase64String(payload.AudioBase64);
            _logger.LogInformation("WebRtcHandler: sending initial greeting callId={CallId}, bytes={Bytes}", callId, audioBytes.Length);
            await SendTtsAudioToCallerAsync(callId, audioBytes, cancellationToken);
            _logger.LogInformation("WebRtcHandler: greeting played for callId={CallId}", callId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "WebRtcHandler: greeting playback failed for callId={CallId}", callId);
        }
    }

    private sealed class SynthesiseResponse
    {
        [JsonPropertyName("audio_base64")]
        public string AudioBase64 { get; set; } = string.Empty;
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
            servers.Add(new RTCIceServer { urls = stun });
        }

        // Ensure at least two STUN servers for redundancy (Bug 1 fix)
        if (!servers.Any(s => s.urls?.Contains("stun1.l.google.com") ?? false))
        {
            servers.Add(new RTCIceServer { urls = "stun:stun1.l.google.com:19302" });
        }

        foreach (var turn in options.TurnServers)
        {
            servers.Add(new RTCIceServer
            {
                urls = turn.Url,
                username = turn.Username,
                credential = turn.Password
            });
        }

        return servers;
    }

    private static async Task WaitForIceGatheringCompleteAsync(
        RTCPeerConnection peerConnection,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (peerConnection.iceGatheringState == RTCIceGatheringState.complete)
        {
            return;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnIceGatheringStateChanged(RTCIceGatheringState state)
        {
            if (state == RTCIceGatheringState.complete)
            {
                tcs.TrySetResult();
            }
        }

        peerConnection.onicegatheringstatechange += OnIceGatheringStateChanged;
        try
        {
            if (peerConnection.iceGatheringState == RTCIceGatheringState.complete)
            {
                return;
            }

            using var timeoutCts = new CancellationTokenSource(timeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            await tcs.Task.WaitAsync(linkedCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Timeout path: caller performs final state validation and decides whether to fail.
        }
        finally
        {
            peerConnection.onicegatheringstatechange -= OnIceGatheringStateChanged;
        }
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

            if (createDecoder?.Invoke(null, new object[] { 48000, 1 }) is OpusDecoder decoder)
            {
                return decoder;
            }
        }

        // Compatibility fallback: some Concentus builds do not expose OpusCodecFactory.
        // The constructor remains valid and keeps call setup functional.
#pragma warning disable CS0618
        return new OpusDecoder(48000, 1);
#pragma warning restore CS0618
    }
}
