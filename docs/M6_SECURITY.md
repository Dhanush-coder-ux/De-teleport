# RemoteX Milestone 6 Security Controls

1. **Password & Device Secret Storage**: User passwords and per-device secrets are hashed exclusively with Argon2id (`argon2-cffi`). Plaintext secrets are never stored in PostgreSQL or written to logs.
2. **Separate Device Authentication**: Registered devices authenticate via `(device_id, device_secret)` at `POST /api/v1/devices/token` to obtain a device-scoped JWT (`token_type="device"`). `device_fingerprint` is non-secret metadata and cannot authenticate a device. Newly registered devices start with `is_trusted=false`.
3. **JWT Validation & Refresh Rotation**: Every JWT requires valid `iss`, `aud`, `exp`, `iat`, `jti`, `sub`, and `token_type` claims. Refresh tokens are rotated on every `/refresh` call; reusing a rotated/revoked token immediately revokes the entire token family (`REFRESH_REPLAY_DETECTED`).
4. **Runtime Secret Enforcement**: When `APP_ENV` is `staging` or `production`, `Settings.validate_runtime_security()` aborts startup if `JWT_SECRET_KEY` is shorter than 32 chars or contains placeholder markers (`CHANGE_ME`, `dev-only`, `placeholder`).
5. **Mandatory Host Consent**: Viewers cannot call `accept` (`HOST_APPROVAL_REQUIRED`, HTTP `403` / WS `session.error`), and `webrtc.offer` / `webrtc.answer` / `webrtc.ice_candidate` are rejected unless `session_status` is `ACCEPTED`, `NEGOTIATING`, or `CONNECTED`.
6. **Cross-Session & Payload Protection**:
   - Every signaling frame validates session participant identity against the authenticated JWT principal.
   - `SignalingEnvelope` uses `extra="forbid"` and strict `SignalingEventType` enum validation, preventing arbitrary payloads or media relay.
   - Messages over `65,536` bytes close the WebSocket with `1009` (`MESSAGE_TOO_LARGE`).
   - `event_id` replay deduplication blocks replayed `session.accept`, `webrtc.offer`, and `webrtc.answer` events.
7. **Origin & Transport Security**:
   - WebSocket handshakes enforce `WS_ALLOWED_ORIGINS` when an HTTP `Origin` header is supplied (mitigating Cross-Site WebSocket Hijacking).
   - Direct Uvicorn TLS/WSS is supported via `TLS_CERT_FILE` and `TLS_KEY_FILE` (or reverse-proxy TLS termination).
   - Rate limits (`AUTH_RATE_LIMIT_MAX_REQUESTS`, `API_RATE_LIMIT_MAX_REQUESTS`, `WS_RATE_LIMIT_MAX_EVENTS`) protect login, device token, API, and WebSocket endpoints.
8. **Log Redaction**: `StructuredJsonFormatter` redacts `password`, `token`, `secret`, `authorization`, `credential`, and Bearer headers from logs.
