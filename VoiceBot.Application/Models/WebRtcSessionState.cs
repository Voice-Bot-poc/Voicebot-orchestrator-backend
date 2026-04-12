using System.Collections.Concurrent;

namespace VoiceBot.Application.Models;

public sealed class AudioBuffer
{
    public byte[] Buffer { get; set; } = Array.Empty<byte>();
    public int SampleRate { get; set; } = 16000;
    public int CurrentLength { get; set; }
    public int MaxLength { get; set; }
    public bool IsFull => CurrentLength >= MaxLength;
}

public sealed class WebRtcSessionState
{
    public string CallId { get; set; } = string.Empty;
    public string SdpOffer { get; set; } = string.Empty;
    public string SdpAnswer { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastActivityUtc { get; set; } = DateTime.UtcNow;
    public bool IsActive { get; set; } = true;
    public int ChunkCount { get; set; }
    public AudioBuffer AudioBuffer { get; set; } = new();
    public Queue<byte[]> PendingChunks { get; } = new();
    public SemaphoreSlim ProcessingLock { get; } = new(1, 1);
    public object SyncRoot { get; } = new();
}
