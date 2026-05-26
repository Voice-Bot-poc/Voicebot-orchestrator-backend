using VoiceBot.Application.Models;

namespace VoiceBot.Application.Interfaces;

public interface ISessionManager
{
    bool TryGet(string callId, out WebRtcSessionState state);
    WebRtcSessionState CreateOrUpdate(string callId, string sdpOffer, string? phoneNumber = null);
    bool TryRemove(string callId, out WebRtcSessionState? state);
    IReadOnlyCollection<WebRtcSessionState> GetAll();
}
