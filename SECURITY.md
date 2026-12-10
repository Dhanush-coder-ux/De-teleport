# RemoteX Security Policy

RemoteX is designed from Milestone 1 with strict security boundaries to prevent silent, unauthorized, or unattended remote access.

## Core Security Invariants

1. **Online session authorization:** Both users sign in through DAuth. The host verifies and consumes the current access code before accepting the session. That code authorizes screen sharing, keyboard and mouse control, and text clipboard synchronization. LAN Direct uses its incoming consent dialog.
2. **Non-Secret Device IDs:** The 9-digit `DeviceId` (`###-###-###`) is a randomly generated public routing identifier. It never uses hardware serial numbers or OS machine GUIDs, and is never treated as an authentication secret.
3. **Cryptographically Random, Single-Use, Short-Lived Pairing Codes:**
   - Generated via `System.Security.Cryptography.RandomNumberGenerator` using an unambiguous 32-character alphabet (8 characters formatted `XXXX-XXXX`).
   - Configurable short TTL (default 5 minutes).
   - Validated using constant-time comparison (`CryptographicOperations.FixedTimeEquals`).
   - Atomically consumed by the host and blocked from reuse.
4. **Zero Secret Logging:** `PairingCode.ToString()` returns `[REDACTED]`. Diagnostic logs record only credential UUIDs and timestamps—never raw or formatted pairing codes.
5. **Visible Active-Session Indicator & Immediate Disconnect:** While any session is active, a high-visibility banner remains pinned at the top of the window with a one-click `Disconnect` action.
6. **Transport & media encryption:** Online sign-in and access-code signaling use HTTPS and WSS. Peer media and data channels use WebRTC encryption.
7. **File approval:** Each file requires the recipient to approve the offer and choose a destination. DTele pauses injected input during the host's file approval and save dialog.
8. **Session persistence:** The server holds the DAuth client secret. On Windows, DTele protects the saved refresh token with user-scoped DPAPI.

## Reporting a Vulnerability

Please report security issues privately to the project maintainers rather than opening a public issue. Include reproduction steps, affected component, and potential impact.
