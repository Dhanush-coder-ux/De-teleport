# RemoteX Milestone 6 Architecture — Backend Infrastructure & Centralized Signaling

## Overview

Milestone 6 adds a centralized FastAPI signaling control plane backed by PostgreSQL 16 (via async SQLAlchemy 2.0 + Alembic) and Redis 7 (ephemeral presence, WebSocket metadata, replay protection, and distributed rate limiting), integrated cleanly with the existing .NET 10 / Avalonia desktop client via `RemoteX.Backend`.

## Strict Control-Plane Boundary

The FastAPI backend coordinates:
- User accounts, JWT authentication, and refresh-token rotation
- Device registration, device-scoped credentials, and live presence
- Explicit host-approved session invitations and lifecycle state transitions
- WebRTC signaling relay (`webrtc.offer`, `webrtc.answer`, `webrtc.ice_candidate`)

The backend **never** receives, stores, or relays:
- Remote video frames (DTLS-SRTP RTP)
- System audio packets (DTLS-SRTP Opus RTP)
- Clipboard contents (`RXCB` DataChannel)
- Transferred files (`RXFT` DataChannel)
- Keyboard/mouse events (`RXIN` DataChannel)

## Backend Modular Monolith (`backend/app/`)

- `core/`: Settings validation (`config.py`), Argon2id & JWT helpers (`security.py`), sanitized errors (`exceptions.py`), structured JSON logging with secret redaction (`logging.py`).
- `database/`: Async SQLAlchemy engine (`session.py`), Declarative Base (`base.py`), Alembic migrations (`migrations/`).
- `models/`: `User`, `RefreshToken`, `Device`, `RemoteSession`, `SessionStatus`.
- `repositories/`: Clean data-access repositories separated from services and routers.
- `cache/`: `RedisManager` with TTL enforcement and graceful degradation on transient disconnects.
- `services/`: `AuthService`, `DeviceService`, `PresenceService`, `SessionService`, `SignalingService`.
- `websocket/`: `ConnectionManager`, `WebSocketConnection`, size/rate-checked frame loop (`handlers.py`).
- `api/v1/`: Versioned REST + WebSocket routers (`health`, `auth`, `devices`, `sessions`, `signaling`).

## Desktop Integration (`engines/RemoteX.Backend` & `RemoteX.Desktop`)

- `ISignalingChannel` (`core/RemoteX.Contracts/Engines/WebRtcContracts.cs`) abstracts WebRTC signaling transport cleanly so both:
  - `LanSignalingSession` (P2P TLS LAN Direct mode, M3)
  - `BackendSignalingChannel` (Centralized WebSocket signaling, M6)
  plug into `StreamingSessionCoordinator` without rewriting any video, audio, input, clipboard, or file-transfer pipelines.
- `SignalingConnectionMode` defaults to `LanDirect` (`AppSettings`), preserving offline & LAN workflows when the backend is unavailable.

## Multi-Instance & M7 Readiness

- Redis presence keys (`presence:device:{id}`, `ws:connection:{id}`, `session:state:{id}`) isolate ephemeral state outside process memory.
- Current signaling forwarding routes messages within a single backend instance; horizontal multi-instance Pub/Sub fan-out and TURN/STUN NAT traversal belong to Milestone 7.
