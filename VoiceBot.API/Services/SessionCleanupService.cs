using Microsoft.Extensions.Options;
using VoiceBot.Application.Interfaces;
using VoiceBot.Application.Options;

namespace VoiceBot.API.Services;

public sealed class SessionCleanupService : BackgroundService
{
    private readonly ISessionManager _sessionManager;
    private readonly IWebRtcHandler _webRtcHandler;
    private readonly IOptions<WebRtcOptions> _options;
    private readonly ILogger<SessionCleanupService> _logger;

    public SessionCleanupService(
        ISessionManager sessionManager,
        IWebRtcHandler webRtcHandler,
        IOptions<WebRtcOptions> options,
        ILogger<SessionCleanupService> logger)
    {
        _sessionManager = sessionManager;
        _webRtcHandler = webRtcHandler;
        _options = options;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var now = DateTime.UtcNow;
            var ttl = TimeSpan.FromMinutes(_options.Value.SessionTtlMinutes);

            foreach (var session in _sessionManager.GetAll())
            {
                if (!session.IsActive)
                {
                    continue;
                }

                if (now - session.LastActivityUtc <= ttl)
                {
                    continue;
                }

                _logger.LogWarning("SessionCleanupService: expiring callId={CallId} due to inactivity", session.CallId);
                await _webRtcHandler.EndSessionAsync(session.CallId, "ttl_expired", stoppingToken);
            }

            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        }
    }
}
