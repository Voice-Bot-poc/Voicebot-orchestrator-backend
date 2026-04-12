using System.Text.Json.Serialization;

namespace VoiceBot.API.Contracts;

public sealed class MetaWebhookEnvelope
{
    [JsonPropertyName("object")]
    public string? Object { get; set; }

    [JsonPropertyName("entry")]
    public List<MetaWebhookEntry> Entry { get; set; } = new();
}

public sealed class MetaWebhookEntry
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("changes")]
    public List<MetaWebhookChange> Changes { get; set; } = new();
}

public sealed class MetaWebhookChange
{
    [JsonPropertyName("field")]
    public string? Field { get; set; }

    [JsonPropertyName("value")]
    public MetaWebhookValue? Value { get; set; }
}

public sealed class MetaWebhookValue
{
    [JsonPropertyName("messaging_product")]
    public string? MessagingProduct { get; set; }

    [JsonPropertyName("metadata")]
    public MetaWebhookMetadata? Metadata { get; set; }

    [JsonPropertyName("calls")]
    public List<MetaCallEvent> Calls { get; set; } = new();
}

public sealed class MetaWebhookMetadata
{
    [JsonPropertyName("display_phone_number")]
    public string? DisplayPhoneNumber { get; set; }

    [JsonPropertyName("phone_number_id")]
    public string? PhoneNumberId { get; set; }
}

public sealed class MetaCallEvent
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("event")]
    public string? Event { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("direction")]
    public string? Direction { get; set; }

    [JsonPropertyName("timestamp")]
    public string? Timestamp { get; set; }

    [JsonPropertyName("session")]
    public MetaCallSession? Session { get; set; }
}

public sealed class MetaCallSession
{
    [JsonPropertyName("sdp_type")]
    public string? SdpType { get; set; }

    [JsonPropertyName("sdp")]
    public string? Sdp { get; set; }
}

public static class MetaWebhookEnvelopeExtensions
{
    private static IEnumerable<MetaCallEvent> EnumerateCalls(MetaWebhookEnvelope envelope)
    {
        return envelope.Entry
            .SelectMany(e => e.Changes)
            .SelectMany(c => c.Value?.Calls ?? new List<MetaCallEvent>());
    }

    public static MetaCallEvent? FindOffer(this MetaWebhookEnvelope envelope)
    {
        var calls = EnumerateCalls(envelope)
            .Where(c => !string.IsNullOrWhiteSpace(c.Id))
            .ToList();

        // Preferred: explicit offer event with SDP.
        var explicitOffer = calls.FirstOrDefault(c =>
            string.Equals(c.Event, "offer", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(c.Session?.Sdp));
        if (explicitOffer is not null)
        {
            return explicitOffer;
        }

        // Fallback: any call event carrying an SDP blob.
        return calls.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.Session?.Sdp));
    }

    public static MetaCallEvent? FindDisconnectOrEnded(this MetaWebhookEnvelope envelope)
    {
        return EnumerateCalls(envelope)
            .FirstOrDefault(c =>
                string.Equals(c.Event, "disconnect", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(c.Status, "ended", StringComparison.OrdinalIgnoreCase));
    }

    public static string GetDiagnosticsSummary(this MetaWebhookEnvelope envelope)
    {
        var calls = EnumerateCalls(envelope).ToList();
        if (calls.Count == 0)
        {
            var fields = envelope.Entry
                .SelectMany(e => e.Changes)
                .Select(c => c.Field ?? "(null)")
                .Distinct(StringComparer.OrdinalIgnoreCase);

            return $"calls=0 fields=[{string.Join(",", fields)}]";
        }

        var first = calls[0];
        return $"calls={calls.Count} firstEvent={first.Event ?? "(null)"} firstStatus={first.Status ?? "(null)"} firstSdpType={first.Session?.SdpType ?? "(null)"} hasSdp={!string.IsNullOrWhiteSpace(first.Session?.Sdp)}";
    }
}
