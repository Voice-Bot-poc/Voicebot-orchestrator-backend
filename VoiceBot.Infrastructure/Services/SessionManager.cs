using System.Collections.Concurrent;
using VoiceBot.Application.Interfaces;
using VoiceBot.Application.Models;

namespace VoiceBot.Infrastructure.Services;

public sealed class SessionManager : ISessionManager
{
    private readonly ConcurrentDictionary<string, WebRtcSessionState> _sessions = new();

    public bool TryGet(string callId, out WebRtcSessionState state)
        => _sessions.TryGetValue(callId, out state!);

    public WebRtcSessionState CreateOrUpdate(string callId, string sdpOffer)
    {
        var session = _sessions.AddOrUpdate(
            callId,
            _ => new WebRtcSessionState
            {
                CallId = callId,
                SdpOffer = sdpOffer,
                CreatedAtUtc = DateTime.UtcNow,
                LastActivityUtc = DateTime.UtcNow,
                IsActive = true,
            },
            (_, existing) =>
            {
                existing.SdpOffer = sdpOffer;
                existing.LastActivityUtc = DateTime.UtcNow;
                existing.IsActive = true;
                return existing;
            });

        return session;
    }

    public bool TryRemove(string callId, out WebRtcSessionState? state)
        => _sessions.TryRemove(callId, out state);

    public IReadOnlyCollection<WebRtcSessionState> GetAll()
        => _sessions.Values.ToArray();
}
