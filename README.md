# Voicebot Orchestrator Backend

This is the .NET API that orchestrates WhatsApp calling, WebRTC media handling,
and the Python STT-TTS pipeline. It exposes HTTP endpoints for:

- Upload flow: accept an audio file and return LLM response plus TTS audio.
- Webhook flow: receive WhatsApp call offers and media chunks.
- WebRTC flow: negotiate SDP and manage real-time audio playback and barge-in.

It is the entry point for the VoiceBot system in production.

## Architecture overview

At a high level, the system has two paths:

1) Upload path
	 Client -> POST /api/voice/process -> VoiceOrchestrator -> ILlmBackend
	 -> Python STT-TTS service -> response audio/text

2) WhatsApp call path
	 Meta webhook -> VoiceController -> WebRtcHandler
	 -> STT-TTS pipeline (via ILlmBackend) -> TTS playback over WebRTC

### Key projects

- VoiceBot.API
	ASP.NET Core web host, controllers, webhook endpoints.
- VoiceBot.Application
	Orchestration logic and interfaces. No direct HTTP or infrastructure.
- VoiceBot.Domain
	Cross-cutting domain exceptions and models.
- VoiceBot.Infrastructure
	HTTP integrations (Python pipeline, Meta Graph API), session storage.

### Pipeline selection

The orchestrator calls an ILlmBackend implementation:

- FastPipelineBackend: calls the Python FastAPI /process endpoint.
- WhatsAppTeamBackend: stub (not implemented yet).

The backend is selected via the PipelineMode setting in appsettings.json.

## Main request flows

### Upload flow (multipart)

POST /api/voice/process accepts multipart/form-data with fields:

- File: audio file bytes
- SessionId: session identifier (optional, generated if missing)
- PhoneNumber: caller phone number used by ClinicQueue

The controller validates the input, calls the orchestrator, and returns:

- sessionId
- callerNumber (if known)
- text (LLM response text)
- audioBase64 (TTS output)

### Webhook flow (Meta WhatsApp Calling API)

- GET /api/voice/webhook/calls
	Verification endpoint for webhook subscription.

- POST /api/voice/webhook/calls
	Receives call events (offer, disconnect, status) and starts WebRTC session
	initialization in the background.

- POST /api/voice/webhook/calls/{callId}/media
	Receives base64 audio chunks for an active call and forwards them to the
	WebRtcHandler.

Legacy routes /api/whatsapp/webhook are kept for compatibility.

## WebRTC handling (high level)

WebRtcHandler manages:

- SDP offer/answer handling via SIPSorcery.
- Opus decode to PCM, resample to 16 kHz pipeline audio.
- Utterance segmentation and barge-in detection.
- Echo suppression when TTS is playing back.
- Session cleanup on disconnect and TTL expiry.

Real-time playback uses the Python service streaming PCM TTS endpoint. The
handler feeds that PCM into WebRTC output when an assistant response is ready.

## Configuration

Configuration lives in appsettings.json. In production, override via
environment variables or secret stores. Do not commit access tokens.

Key sections:

- PipelineMode: Fast or WhatsAppTeam
- PythonPipeline: BaseUrl for the STT-TTS microservice
- Meta:Api: AccessToken, ApiVersion, BaseUrl, PhoneNumberId, BusinessAccountId
- Meta:Webhook: VerificationToken
- WebRtc: STUN/TURN servers, RTP timeouts, barge-in settings

Example overrides via environment variables:

- PipelineMode=Fast
- PythonPipeline__BaseUrl=http://localhost:8000
- Meta__Api__AccessToken=...

## Running locally

1) Ensure the Python STT-TTS service is running and reachable.
2) Configure appsettings.json (or environment variables).
3) Run the API:
	 dotnet run --project VoiceBot.API

The service uses Swagger by default for endpoint discovery.

## Diagnostics and troubleshooting

- Phone number handling and fallback rules are documented in
	PHONE_NUMBER_CAPTURE_GUIDE.md.
- Example curl requests are in docs/API_EXAMPLES.md.
- FastPipelineBackend wraps raw PCM with a WAV header if needed.
- PipelineException is returned when the Python pipeline reports stage errors.

## Notes for reviewers

- Application layer depends only on interfaces, not HttpClient or JSON.
- Infrastructure layer owns HTTP integrations (Python pipeline, Meta API).
- WebRtcHandler is intentionally complex; it encapsulates barge-in, echo
	suppression, and turn management logic to keep controllers thin.
