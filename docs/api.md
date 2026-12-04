# RemoteX Backend & Signaling API Specification (Milestone 6 Plan)

> **Status:** Planned for Milestone 6. Milestone 1 runs purely locally using `MockConnectionService` (`IConnectionTransport`).

## Planned Endpoints (`backend/app/`)

### Authentication & Devices
- `POST /api/v1/auth/register` — Account registration
- `POST /api/v1/auth/login` — JWT / refresh token issuance
- `POST /api/v1/devices/register` — Register Device ID + public key fingerprint
- `GET /api/v1/devices/{device_id}/presence` — Query online signaling availability

### Session Authorization & WebRTC Signaling
- `POST /api/v1/sessions` — Create authorized session request
- `POST /api/v1/sessions/{session_id}/approve` — Host explicit approval signal
- `POST /api/v1/sessions/{session_id}/reject` — Host explicit rejection signal
- `POST /api/v1/sessions/{session_id}/terminate` — Immediate session revocation
- `GET /api/v1/ice-servers` — Short-lived HMAC coturn TURN/STUN credentials
- `WS /ws/signaling/{device_id}` — WebSocket signaling channel for SDP offer/answer and trickle ICE candidates

Media traffic flows peer-to-peer over WebRTC (UDP) with `coturn` TURN relay fallback—never proxied through FastAPI.
