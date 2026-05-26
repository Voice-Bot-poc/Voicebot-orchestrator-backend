using System.Collections.Concurrent;
using VoiceBot.Application.Interfaces;
using VoiceBot.Application.Models;

namespace VoiceBot.Infrastructure.Services;

public sealed class SessionManager : ISessionManager
{
    private readonly ConcurrentDictionary<string, WebRtcSessionState> _sessions = new();

    public bool TryGet(string callId, out WebRtcSessionState state)
        => _sessions.TryGetValue(callId, out state!);

    public WebRtcSessionState CreateOrUpdate(string callId, string sdpOffer, string? phoneNumber = null)
    {
        var session = _sessions.AddOrUpdate(
            callId,
            _ => new WebRtcSessionState
            {
                CallId = callId,
                PhoneNumber = phoneNumber ?? string.Empty,
                SdpOffer = sdpOffer,
                CreatedAtUtc = DateTime.UtcNow,
                LastActivityUtc = DateTime.UtcNow,
                IsActive = true,
            },
            (_, existing) =>
            {
                existing.SdpOffer = sdpOffer;
                if (!string.IsNullOrWhiteSpace(phoneNumber))
                {
                    existing.PhoneNumber = phoneNumber;
                }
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
