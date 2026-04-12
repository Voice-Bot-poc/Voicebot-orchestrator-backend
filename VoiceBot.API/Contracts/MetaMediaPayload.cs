using System.Text.Json.Serialization;

namespace VoiceBot.API.Contracts;

public sealed class MetaMediaPayload
{
    [JsonPropertyName("audio_data")]
    public string AudioData { get; set; } = string.Empty;

    [JsonPropertyName("sample_rate")]
    public int SampleRate { get; set; } = 16000;

    [JsonPropertyName("duration_ms")]
    public int DurationMs { get; set; } = 2500;

    [JsonPropertyName("encoding")]
    public string Encoding { get; set; } = "pcm_s16le";
}
