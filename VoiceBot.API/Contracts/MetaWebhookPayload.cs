using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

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

    // Meta call payloads may expose caller identity via one of these fields.
    [JsonPropertyName("from")]
    public string? From { get; set; }

    [JsonPropertyName("wa_id")]
    public string? WaId { get; set; }

    [JsonPropertyName("caller")]
    public string? Caller { get; set; }

    [JsonPropertyName("from_phone_number")]
    public string? FromPhoneNumber { get; set; }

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
    private const int MinPhoneDigits = 10;
    private const int MaxPhoneDigits = 15;
    private static readonly Regex DigitRunRegex = new(@"\d{10,15}", RegexOptions.Compiled);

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

    public static string? ExtractCallerNumber(this MetaCallEvent call)
    {
        return FirstValidPhone(
            call.From,
            call.FromPhoneNumber,
            call.Caller,
            call.WaId,
            ExtractPhoneFromWacid(call.WaId));
    }

    public static string? FindCallerNumber(this MetaWebhookEnvelope envelope)
    {
        var calls = EnumerateCalls(envelope)
            .Where(c => !string.IsNullOrWhiteSpace(c.Id))
            .ToList();

        var fromOffer = calls
            .Where(c => string.Equals(c.Event, "offer", StringComparison.OrdinalIgnoreCase))
            .Select(c => c.ExtractCallerNumber())
            .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

        if (!string.IsNullOrWhiteSpace(fromOffer))
        {
            return fromOffer;
        }

        return calls
            .Select(c => c.ExtractCallerNumber())
            .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }

    private static string? FirstValidPhone(params string?[] values)
    {
        foreach (var value in values)
        {
            var normalized = NormalizePhone(value);
            if (!string.IsNullOrWhiteSpace(normalized))
            {
                return normalized;
            }
        }

        return null;
    }

    private static string? ExtractPhoneFromWacid(string? wacid)
    {
        if (string.IsNullOrWhiteSpace(wacid))
        {
            return null;
        }

        var token = wacid.Trim();
        if (token.StartsWith("wacid.", StringComparison.OrdinalIgnoreCase))
        {
            token = token[6..];
        }

        var decoded = TryBase64Decode(token);
        var decodedCandidate = ExtractDigitRun(decoded);
        if (!string.IsNullOrWhiteSpace(decodedCandidate))
        {
            return decodedCandidate;
        }

        return ExtractDigitRun(token);
    }

    private static string? TryBase64Decode(string token)
    {
        try
        {
            var decodedBytes = Convert.FromBase64String(PadBase64(token));
            return System.Text.Encoding.UTF8.GetString(decodedBytes);
        }
        catch
        {
            return null;
        }
    }

    private static string PadBase64(string token)
    {
        var remainder = token.Length % 4;
        return remainder switch
        {
            2 => token + "==",
            3 => token + "=",
            _ => token
        };
    }

    private static string? ExtractDigitRun(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return DigitRunRegex.Matches(text)
            .Select(match => match.Value)
            .OrderByDescending(value => value.Length)
            .FirstOrDefault();
    }

    private static string? NormalizePhone(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith("wacid.", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var hasLeadingPlus = trimmed.StartsWith('+');
        var digitsOnly = new string(trimmed.Where(char.IsDigit).ToArray());

        if (digitsOnly.Length < MinPhoneDigits || digitsOnly.Length > MaxPhoneDigits)
        {
            return null;
        }

        // Reject identifiers that contain alphabetic characters and are not pure phones.
        if (trimmed.Any(char.IsLetter))
        {
            return null;
        }

        return hasLeadingPlus ? $"+{digitsOnly}" : digitsOnly;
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
