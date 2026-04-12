# Voice Bot API Usage Examples

## 1. File Upload Endpoint: /api/voice/process

This endpoint requires multipart/form-data.

### curl

```bash
curl -X POST "http://localhost:5292/api/voice/process" \
  -H "Accept: application/json" \
  -F "File=@path/to/audio.wav" \
  -F "SessionId=my-session-123"
```

### Python

```python
import requests

with open("audio.wav", "rb") as f:
    files = {
        "File": f,
        "SessionId": "my-session-123",
    }
    response = requests.post("http://localhost:5292/api/voice/process", files=files)

print(response.json())
```

### JavaScript Fetch

```javascript
const formData = new FormData();
formData.append("File", audioFile);
formData.append("SessionId", "my-session-123");

fetch("http://localhost:5292/api/voice/process", {
  method: "POST",
  body: formData
})
  .then((r) => r.json())
  .then((data) => console.log(data));
```

## 2. Webhook Endpoint: /api/voice/webhook/calls

### Meta configuration

- Webhook URL: https://your-ngrok-url/api/voice/webhook/calls
- Verification token source: Meta:Webhook:VerificationToken
- Content-Type: application/json

### Offer payload example

```json
{
  "entry": [
    {
      "changes": [
        {
          "value": {
            "event_type": "offer",
            "call_id": "call_abc123xyz789",
            "sdp_offer": "v=0\\r\\no=- 1234567890 0 IN IP4 192.168.1.1\\r\\n..."
          }
        }
      ]
    }
  ]
}
```

### Local webhook test

```bash
curl -X POST "http://localhost:5292/api/voice/webhook/calls" \
  -H "Content-Type: application/json" \
  -H "X-Webhook-Token: ClinicQueue101" \
  -d '{
    "entry": [{
      "changes": [{
        "value": {
          "event_type": "offer",
          "call_id": "call_test_123",
          "sdp_offer": "v=0\\r\\no=- 0 0 IN IP4 0.0.0.0\\r\\n"
        }
      }]
    }]
  }'
```

## 3. Media Endpoint: /api/voice/webhook/calls/{callId}/media

### Payload example

```json
{
  "audio_data": "UklGRi4AAAAASUVOAABBU1A9MQ==",
  "sample_rate": 16000,
  "duration_ms": 2500
}
```

### curl media test

```bash
curl -X POST "http://localhost:5292/api/voice/webhook/calls/call_test_123/media" \
  -H "Content-Type: application/json" \
  -d '{
    "audio_data": "UklGRi4AAAAASUVOAABBU1A9MQ==",
    "sample_rate": 16000,
    "duration_ms": 2500
  }'
```

## Common mistakes

- Do not send application/json to /api/voice/process.
- Do not post webhooks to /api/whatsapp/webhook.
- Correct webhook route is /api/voice/webhook/calls.
