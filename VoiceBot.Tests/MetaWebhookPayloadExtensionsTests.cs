using VoiceBot.API.Contracts;
using Xunit;

namespace VoiceBot.Tests;

public class MetaWebhookPayloadExtensionsTests
{
    [Fact]
    public void ExtractCallerNumber_IgnoresWacidStyleIdentifier()
    {
        var call = new MetaCallEvent
        {
            WaId = "wacid.IhggMDBFRTZGMjgxODBGNTk1MTBDRTUwQzY1NENFN0I3Q0McGAsxNTU1MTcxNDc4NRUCABUMAA=="
        };

        var caller = call.ExtractCallerNumber();

        Assert.Null(caller);
    }

    [Fact]
    public void ExtractCallerNumber_ReturnsNormalizedPhoneDigits()
    {
        var call = new MetaCallEvent
        {
            From = "+91 98765-43210"
        };

        var caller = call.ExtractCallerNumber();

        Assert.Equal("+919876543210", caller);
    }
}
