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
    public int IceGatheringTimeoutMs { get; set; } = 20000;
    public int RtpWaitTimeoutAfterAcceptMs { get; set; } = 30000;
    public int DtlsEstablishmentTimeoutMs { get; set; } = 15000;
    public int TtsResponseTimeout { get; set; } = 8000;
    public int AudioChunkDuration { get; set; } = 2500;
    public int SessionTtlMinutes { get; set; } = 30;
    public int InputSampleRate { get; set; } = 16000;
    public float TtsOutputGainMultiplier { get; set; } = 2.0f;
    public string PublicIp { get; set; } = string.Empty;
    public bool BargeInEnabled { get; set; } = true;
    public int BargeInMinSpeechMs { get; set; } = 160;
    public int BargeInCooldownMs { get; set; } = 700;
    public double BargeInWebRtcSpeechRatio { get; set; } = 0.65;
    public double BargeInSileroSpeechThreshold { get; set; } = 0.72;
    public double BargeInLeakageSuppressionRatio { get; set; } = 0.42;
    public bool EchoSuppressionEnabled { get; set; } = true;
    public int EchoReferenceWindowMs { get; set; } = 180;
    public double EchoCorrelationThreshold { get; set; } = 0.58;
    public double EchoLeakageRmsRatio { get; set; } = 0.55;
    public double NearEndSpeechRmsRatio { get; set; } = 0.78;
    public double EchoAttenuationFactor { get; set; } = 0.18;
    public double PlaybackDuckingMultiplier { get; set; } = 0.55;
    public int SpeechStartActivationMs { get; set; } = 200;
    public int SpeechEndSilenceMs { get; set; } = 750;
    public int UtterancePreRollMs { get; set; } = 300;
    public int MinUtteranceMs { get; set; } = 350;
    public int MaxUtteranceMs { get; set; } = 12000;
}

public sealed class TurnServerOptions
{
    public string Url { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string Credential { get; set; } = string.Empty;

    public string EffectiveCredential => !string.IsNullOrWhiteSpace(Password) ? Password : Credential;
}
