# RemoteX Security Architecture

## 1. Threat Model

| Threat | Mitigation |
| :--- | :--- |
| Unauthorized / silent remote control | Explicit host consent dialog with countdown expiration (`IncomingRequestOverlay`); unattended access is disabled in Milestone 1 and enforced by `AppSettings.Sanitize()`. |
| Device ID enumeration / impersonation | `DeviceId` (`###-###-###`) is a non-secret routing address generated with `RandomNumberGenerator`—never derived from hardware serials or machine GUIDs. Possession of a Device ID alone never grants access. |
| Pairing code brute-force or replay | 8-character code from a 32-symbol unambiguous alphabet ($32^8 \approx 1.09 \times 10^{12}$ combinations), short configurable TTL (default 5 min), constant-time verification (`FixedTimeEquals`), and atomic single-use consumption. |
| Credential leakage in logs or UI crash dumps | `PairingCode.ToString()` returns `[REDACTED]`. Services log only credential UUIDs (`Guid`), never secrets. |
| Forgotten active remote session | Persistent top-level Active Session banner with one-click `Disconnect` and graceful disconnect on window close. |
| Eavesdropping / MITM (Milestones 3 & 6) | Mandatory TLS/WSS for FastAPI signaling and WebRTC DTLS-SRTP for media and input data channels. |

## 2. Pairing & Authorization Flow (Milestone 1)

1. Host displays local `DeviceId` and active `PairingCode` (with live expiration countdown).
2. Requester submits `ConnectionRequest` with target `DeviceId` and `PairingCode`.
3. Host validates `DeviceId`, rejects self-connections, verifies pairing code format, expiry, and single-use status using `CryptographicOperations.FixedTimeEquals`.
4. Host UI presents `IncomingRequestOverlay` showing requester info and expiration timer.
5. Only upon explicit host `Accept` is the pairing code atomically consumed (`TryConsume`) and a `ConnectionSession` created.

## 3. Authenticated LAN Signaling & WebRTC Transport Security (Milestone 3)

- **TLS 1.2/1.3 Wire Encryption (`SslStream`):** LAN direct signaling encrypts pairing credentials, session tokens, SDP DTLS fingerprints, and ICE candidates over TLS using an ephemeral ECDSA P-256 certificate generated at listener startup.
- **Per-Session Authorization Token:** Only after explicit host approval (`IncomingRequestOverlay`) and atomic single-use consumption of the `PairingCode` does the host issue a 256-bit random `SessionAuthToken`. Every `OfferSdp`, `AnswerSdp`, `IceCandidate`, and `SessionEnd` frame is authenticated via `CryptographicOperations.FixedTimeEquals`.
- **DTLS-SRTP Mandatory:** All WebRTC video RTP packets and `RTCDataChannel` messages are encrypted end-to-end by WebRTC DTLS-SRTP.
- **No Credential Logging:** Pairing codes, session auth tokens, and TURN credentials are never written to diagnostic logs.

## 4. Permissions & OS Boundaries (Milestones 2–7)

RemoteX never attempts to bypass OS security prompts (Windows UAC/Session 0 isolation, macOS Screen Recording & Accessibility permissions, Linux Wayland XDG Desktop Portal consent). Input injection (`IInputInjector`) in Milestone 4 requires a valid, active `ConnectionSession` ID.
