using VoiceBot.Application.Models;

namespace VoiceBot.Application.Interfaces;

public interface IWebRtcHandler
{
    Task<string> InitializeSessionAsync(string callId, string sdpOffer, string? phoneNumber = null, CancellationToken cancellationToken = default);
    Task HandleIncomingAudioAsync(string callId, byte[] audioBytes, int sampleRate, CancellationToken cancellationToken = default);
    Task EndSessionAsync(string callId, string reason = "normal", CancellationToken cancellationToken = default);
    WebRtcSessionState? GetSessionState(string callId);
}
