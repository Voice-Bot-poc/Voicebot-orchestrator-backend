using VoiceBot.API.Contracts;
using Xunit;

namespace VoiceBot.Tests;

public class MetaWebhookPayloadExtensionsTests
{
    [Fact]
    public void ExtractCallerNumber_ReturnsPhoneDigitsFromEncodedWacid()
    {
        var call = new MetaCallEvent
        {
            WaId = "wacid.MTIzNDU2Nzg5MDEy"
        };

        var caller = call.ExtractCallerNumber();

        Assert.Equal("123456789012", caller);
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

    [Theory]
    [InlineData("Unknown")]
    [InlineData("voice:call_123")]
    [InlineData("call-session-123")]
    public void ExtractCallerNumber_RejectsPlaceholderIdentifiers(string from)
    {
        var call = new MetaCallEvent
        {
            From = from
        };

        var caller = call.ExtractCallerNumber();

        Assert.Null(caller);
    }
}
