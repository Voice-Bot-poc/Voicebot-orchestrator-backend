# WhatsApp Phone Number Capture Guide

## Problem
Your system was logging errors: `"Cannot create patient without a 10-15 digit phone number"`

The issue is that **Meta's WhatsApp Cloud API may only send a `wacid` (WhatsApp ID)** instead of an actual phone number in the webhook.

## Phone Number Extraction Flow

```
Meta Webhook
    ↓
VoiceController.HandleCallWebhook()
    ↓
MetaCallEvent fields checked in this order:
    1. From          (try first)
    2. FromPhoneNumber
    3. Caller
    4. WaId          (may be "wacid.xxxxx" format - not a valid phone)
    ↓
If all fail or only wacid available:
    → Generate fallback ID: wa_[hash] for session tracking
    ↓
Phone number sent to WebRtcHandler → Backend/ClinicQueue
```

## Where the Phone Number Comes From

The phone number should appear in the Meta webhook in one of these fields:

```json
{
  "entry": [{
    "changes": [{
      "value": {
        "calls": [{
          "id": "call_123",
          "event": "offer",
          "from": "+919876543210",              // ← Try this first
          "from_phone_number": "+919876543210", // ← Or this
          "caller": "+919876543210",            // ← Or this
          "wa_id": "919876543210",              // ← Or plain digits
          // OR (worst case)
          "wa_id": "wacid.IhggMDA1RTdCNzlDNTQ2Mjg2Q0ZFRTAyRThGN0ZFOTRGNDccGAs..." // ← Rejected
        }]
      }
    }]
  }]
}
```

## Enhancements Added

### 1. Enhanced Logging in VoiceController
Logs all available phone fields when webhook arrives:

```csharp
_logger.LogInformation(
    "Raw webhook fields - From={From}, FromPhoneNumber={FromPhoneNumber}, Caller={Caller}, WaId={WaId}",
    offer.From ?? "(null)",
    offer.FromPhoneNumber ?? "(null)", 
    offer.Caller ?? "(null)",
    offer.WaId ?? "(null)");
```

### 2. Detailed Normalization Logging
Logs each validation step:

```
[DEBUG] Normalizing: input='+919876543210', digitsOnly='919876543210', length=12, hasPlus=true
[DEBUG] ✅ Normalized to: +919876543210
```

OR (if it fails):

```
[DEBUG] Rejecting wacid format: wacid.IhggMDA1RTdCNzlDNTQ2Mjg2Q0ZFRTAyRThGN0ZFOTRGNDccGAs...
```

### 3. Fallback for wacid
When only `wacid` is available, creates a pseudo-identifier:
- Input: `"wacid.IhggMDA1RTdCNzlDNTQ2Mjg2Q0ZFRTAyRThGN0ZFOTRGNDccGAs..."`
- Output: `"wa_[10-char-hash]"` for session tracking

## How to Debug

### Step 1: Check Application Logs
Look for lines like:
```
VoiceController: Raw webhook fields - From=+919876543210, FromPhoneNumber=null, Caller=null, WaId=919876543210
```

### Step 2: Identify Missing Field
If all show `(null)`, the Meta webhook doesn't contain phone data. Contact your Meta business account representative.

### Step 3: Test Manual Webhook
```bash
curl -X POST "http://localhost:5292/api/voice/webhook/calls" \
  -H "Content-Type: application/json" \
  -H "X-Webhook-Token: ClinicQueue101" \
  -d '{
    "entry": [{
      "changes": [{
        "value": {
          "calls": [{
            "id": "test_call_123",
            "event": "offer",
            "from": "+919876543210",
            "session": {
              "sdp": "v=0\r\no=- 0 0 IN IP4 0.0.0.0\r\n"
            }
          }]
        }
      }]
    }]
  }'
```

Expected response:
```json
{
  "accepted": true,
  "callId": "test_call_123",
  "callerNumber": "+919876543210",
  "eventType": "offer"
}
```

## Next Steps

1. **Run your app** and make a test call through WhatsApp
2. **Check logs** for what phone fields are populated
3. **Report what you see** - this will tell us:
   - If Meta is sending phone number ✓
   - In which field it's appearing
   - If phone validation is the real issue

## Phone Validation Rules
- **Min digits**: 8 (soon changing to 10 for India)
- **Max digits**: 15
- **Format**: Digits only, optional leading `+`
- **Rejected**: `wacid.*` format, strings with letters

## Configuration
To adjust phone validation limits (if ClinicQueue requires 10 digits minimum):

```csharp
// In MetaWebhookPayload.cs
private const int MinPhoneDigits = 10;  // Changed from 8
private const int MaxPhoneDigits = 15;
```

Then rebuild: `dotnet build`
