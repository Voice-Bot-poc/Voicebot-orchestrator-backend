namespace VoiceBot.Application.Options;

public sealed class MetaApiOptions
{
    public string AccessToken { get; set; } = string.Empty;
    public string ApiVersion { get; set; } = "v25.0";
    public string BaseUrl { get; set; } = "https://graph.facebook.com";
    public string PhoneNumberId { get; set; } = string.Empty;
    public string BusinessAccountId { get; set; } = string.Empty;
}

public sealed class MetaWebhookOptions
{
    public string VerificationToken { get; set; } = string.Empty;
}
