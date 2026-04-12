namespace VoiceBot.Application.Interfaces;

public interface IMetaApiService
{
    Task<bool> SendPreAcceptActionAsync(string callId, string sdpAnswer, CancellationToken cancellationToken = default);
    Task<bool> SendAcceptActionAsync(string callId, string sdpAnswer, CancellationToken cancellationToken = default);
    Task<bool> SendAnswerAsync(string callId, string sdpAnswer, CancellationToken cancellationToken = default);
    Task<bool> SendAudioAsync(string callId, byte[] audioBytes, CancellationToken cancellationToken = default);
    Task<bool> NotifyDisconnectAsync(string callId, string reason, CancellationToken cancellationToken = default);
}
