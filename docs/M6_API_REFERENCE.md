# RemoteX Milestone 6 API & WebSocket Reference

Base Prefix: `/api/v1`

## Health Endpoints
- `GET /api/v1/health` — Liveness probe returning service metadata and UTC timestamp.
- `GET /api/v1/health/ready` — Readiness probe verifying PostgreSQL (`SELECT 1`) and Redis (`PING`), returning `200` or `503`.

## Authentication Endpoints
- `POST /api/v1/auth/register` — Register user (`email`, `password` >= 12 chars); returns `access_token`, `refresh_token`, `user`. Rate-limited.
- `POST /api/v1/auth/login` — Authenticate with Argon2id verification; returns rotated token pair. Rate-limited.
- `POST /api/v1/auth/refresh` — Rotate refresh token; detects reuse of rotated/revoked tokens and revokes the entire token family.
- `POST /api/v1/auth/logout` — Revoke current refresh token family or all user refresh tokens (`revoke_all: true`).

## Device Endpoints
- `POST /api/v1/devices/register` — Register or rotate credentials for an owned device (`is_trusted` starts `false`); returns one-time `device_secret`.
- `POST /api/v1/devices/token` — Device authentication endpoint exchanging `(device_id, device_secret)` for a `device_token` (`token_type="device"`).
- `GET /api/v1/devices` — List caller's active (non-revoked) devices overlaid with live Redis online presence.
- `GET /api/v1/devices/{device_id}` — Fetch owned device details and live Redis presence.
- `DELETE /api/v1/devices/{device_id}` — Revoke device and evict Redis online presence immediately.

## Session Endpoints
- `POST /api/v1/sessions` — Create a session request targeting `host_device_id` or `host_device_code`; notifies host over WebSocket if connected.
- `GET /api/v1/sessions` — List recent/active sessions involving caller's devices.
- `GET /api/v1/sessions/{session_id}` — Get session status (participant authorization enforced).
- `POST /api/v1/sessions/{session_id}/accept` — **Host-only** explicit approval (`CREATED`/`INVITED` -> `ACCEPTED`); notifies viewer.
- `POST /api/v1/sessions/{session_id}/reject` — **Host-only** rejection (`-> REJECTED`).
- `POST /api/v1/sessions/{session_id}/end` — Terminate active session (`-> ENDED` / `CANCELLED`) and notify both peers.

## WebSocket Signaling Protocol (`WS /api/v1/signaling/ws`)

Connect with `Authorization: Bearer <device_token>` (or `Sec-WebSocket-Protocol: remotex-v1`). Max payload: `65,536` bytes.

Envelope format:
```json
{
  "event_id": "uuid-string",
  "type": "webrtc.offer",
  "session_id": "uuid-or-null",
  "timestamp": "2026-12-04T12:00:00Z",
  "payload": {}
}
```

Supported `type` values:
- `device.register` — Refresh device metadata and confirm online registration.
- `device.presence` — Update explicit `online`/`away` status in Redis.
- `session.create` — Create a session targeting `target_device_id` or `target_device_code`.
- `session.invite` — Deliver invitation to online host device.
- `session.accept` — **Host-only**, replay-protected (`event_id` NX lock in Redis); transitions session to `ACCEPTED`.
- `session.reject` — **Host-only** rejection with optional `reason`.
- `session.cancel` — Cancel pending invitation prior to streaming.
- `session.end` — End active session and notify remote peer.
- `webrtc.offer` — Participant-only, requires `ACCEPTED`/`NEGOTIATING`/`CONNECTED` state, transitions `ACCEPTED -> NEGOTIATING`.
- `webrtc.answer` — Participant-only, requires approved active session.
- `webrtc.ice_candidate` — Participant-only trickle ICE forwarding.
- `session.error` — Structured server error feedback (`code`, `message`, `correlation_event_id`).
- `heartbeat.ping` / `heartbeat.pong` — Keeps WebSocket & Redis TTLs alive (`15s` interval / `45s` timeout).
