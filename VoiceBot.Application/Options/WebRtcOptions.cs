namespace VoiceBot.Application.Options;

public sealed class WebRtcOptions
{
    public List<string> StunServers { get; set; } = new()
    {
        "stun:stun.l.google.com:19302"
    };
    public List<TurnServerOptions> TurnServers { get; set; } = new();
    public string BindAddress { get; set; } = "0.0.0.0";
    public int RtpPortMin { get; set; } = 49152;
    public int RtpPortMax { get; set; } = 49200;
    public int MaxConcurrentCalls { get; set; } = 5;
    public int RtpTimeout { get; set; } = 10000;
    public int TtsResponseTimeout { get; set; } = 8000;
    public int AudioChunkDuration { get; set; } = 2500;
    public int SessionTtlMinutes { get; set; } = 30;
    public int InputSampleRate { get; set; } = 16000;
    public float TtsOutputGainMultiplier { get; set; } = 2.0f;
    public string PublicIp { get; set; } = string.Empty;
}

public sealed class TurnServerOptions
{
    public string Url { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
}
