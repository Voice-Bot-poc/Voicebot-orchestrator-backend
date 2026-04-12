using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace VoiceBot.Tests.Integration;

public class WebhookIntegrationTests
{
    private static HttpClient CreateClient() => new WebApplicationFactory<Program>().CreateClient();

    [Fact]
    public async Task HandleCallWebhook_OfferEvent_ReturnsOk()
    {
        using var client = CreateClient();

        var payload = new
        {
            entry = new[]
            {
                new
                {
                    changes = new[]
                    {
                        new
                        {
                            field = "calls",
                            value = new
                            {
                                calls = new[]
                                {
                                    new
                                    {
                                        id = "call_test_123",
                                        @event = "offer",
                                        session = new
                                        {
                                            sdp_type = "offer",
                                            sdp = "v=0\\r\\no=- 0 0 IN IP4 0.0.0.0\\r\\n"
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/voice/webhook/calls")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-Webhook-Token", "ClinicQueue102");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task ReceiveCallMedia_ValidAudioChunk_ReturnsExpectedStatus()
    {
        using var client = CreateClient();

        var callId = "call_test_456";
        var audioData = Convert.ToBase64String(new byte[4000]);

        var payload = new
        {
            audio_data = audioData,
            sample_rate = 16000,
            duration_ms = 2500
        };

        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        var response = await client.PostAsync($"/api/voice/webhook/calls/{callId}/media", content);

        Assert.True(response.StatusCode == HttpStatusCode.OK || response.StatusCode == HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ProcessAudio_WithJsonContentType_Returns415()
    {
        using var client = CreateClient();

        var payload = new { File = "base64_audio", SessionId = "test" };
        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        var response = await client.PostAsync("/api/voice/process", content);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
    }

    [Fact]
    public async Task ProcessAudio_WithMultipartFormData_ReturnsOkOrBadRequest()
    {
        using var client = CreateClient();

        var audioBytes = new byte[16000];
        using var content = new MultipartFormDataContent();
        content.Add(new ByteArrayContent(audioBytes), "File", "test.wav");
        content.Add(new StringContent("test-session-123"), "SessionId");

        var response = await client.PostAsync("/api/voice/process", content);

        Assert.True(response.StatusCode == HttpStatusCode.OK || response.StatusCode == HttpStatusCode.BadRequest);
    }
}
