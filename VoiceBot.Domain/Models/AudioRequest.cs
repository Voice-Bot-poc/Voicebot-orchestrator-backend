namespace VoiceBot.Domain.Models;

// public class AudioRequest
// {
//     public byte[] AudioData { get; set; }
//     public string FileName { get; set; }
// }


public class AudioRequest
{
    public byte[] AudioData { get; set; } = Array.Empty<byte>();
    public string FileName { get; set; } = string.Empty;
    public string SessionID { get; set; } = string.Empty;
    public string PhoneNumber { get; set; } = string.Empty;
    public bool PreferStreamingTts { get; set; }
}
