# RemoteX Engineering Roadmap

## Milestone 1: Desktop Foundation — **Completed**
- [x] Modular .NET 10 monorepo & solution (`RemoteX.sln`)
- [x] `DeviceIdentityService` (cryptographically random non-hardware ID + atomic JSON persistence)
- [x] `PairingCodeService` (8-char single-use expiring tokens, constant-time compare, zero secret logging)
- [x] `ClipboardService` (Avalonia TopLevel clipboard with error handling & user toast feedback)
- [x] `ConnectionStateService` (8-state deterministic transition machine)
- [x] `ConnectionRequestService` & `MockConnectionService` (incoming/outgoing validation, explicit host approval, rejection, cancellation, expiration, disconnection)
- [x] Avalonia UI 12.2.1 desktop client (Light-by-default & Dark theme tokens, Sidebar navigation, Home Dashboard, Connect screen, Incoming Request consent dialog, Session Viewer scaffold, Recent Sessions, My Devices, Settings, About)
- [x] Global exception handling, structured JSONL file logging, graceful shutdown
- [x] Unit, integration, and security test suites

## Milestone 2: Screen Capture — **Completed (Windows)**
- [x] C++20 native capture library (`RemoteX.Native.dll`) with pure C ABI via CMake/MSVC
- [x] Windows Graphics Capture (WGC) primary adapter (`CreateFreeThreaded` + `ID3D11Texture2D` staging)
- [x] DXGI Desktop Duplication (`IDXGIOutputDuplication`) fallback adapter
- [x] `IMonitorProvider`, `IScreenCaptureService`, `IScreenCaptureSession`, `PooledCapturedFrame`, `BoundedFrameDispatcher`
- [x] Capture FPS, frame drops, and rolling latency metrics (`CapturePerformanceTracker`)
- [x] Real local BGRA32 capture preview in `RemoteX.Desktop` Session Viewer (`WriteableBitmap` + `LiveBitmapView`)

## Milestone 3: Real-Time Streaming — **Completed (Windows + LAN WebRTC)**
- [x] `SIPSorcery 10.0.17` WebRTC peer transport (`DTLS-SRTP`, `ICE/STUN/TURN`, RFC 6184 H.264 RTP, `RTCDataChannel`, RTCP & DataChannel RTT telemetry)
- [x] Windows Media Foundation H.264 hardware/software encoder & decoder (`mf_h264_encoder.cpp`, `mf_h264_decoder.cpp`) with dynamic resolution handling & keyframe recovery
- [x] D3D11 GPU-direct `ID3D11VideoProcessor` (`BGRA8 -> NV12 -> MFCreateDXGISurfaceBuffer`) path + CPU fallback
- [x] `AdaptiveBitrateController` and `StreamingSessionCoordinator` with bounded frame queues
- [x] Authenticated TLS LAN signaling (`AuthenticatedLanSignalingServer` / `Client`) enforcing explicit host consent
- [x] Live WebRTC streaming UI & telemetry inside `SessionViewer` + STUN/TURN settings

## Milestone 4: Remote Input — **Completed (Windows)**
- [x] Authorized Windows `SendInput` injector behind `IInputInjector` with coordinate scaling & modifier key mapping

## Milestone 5: Advanced Features — **Completed (Windows)**
- [x] Phase 5A: Default-off per-session authorized bidirectional UTF-8 clipboard sync (`AddClipboardFormatListener`, SHA-256 loop guard)
- [x] Phase 5B: Secure bidirectional file transfer over ordered `"remotex-file"` DataChannel (`RXFT`, size limits, safe filenames, pause/resume, SHA-256 verification)
- [x] Phase 5C: Default-off per-session authorized remote system audio streaming (`WASAPI` loopback + Opus 48 kHz RTP + local mute/volume)
- [x] Phase 5D: Dynamic multi-monitor switching (`MonitorSync` / `SelectMonitor` / `RequestMonitorSync`, hot-plug refresh, loop-free UI sync, mixed-resolution encoder reconfiguration)

## Milestone 6: Backend & Centralized Signaling — **Completed (LAN + Control Plane)**
- [x] Modular Python/FastAPI backend (`backend/app/`) with Uvicorn, Pydantic v2, structured JSON logging with secret redaction, and OpenAPI docs (`/docs`)
- [x] PostgreSQL 16 + SQLAlchemy 2.0 + Alembic migrations (`users`, `refresh_tokens`, `devices`, `sessions`)
- [x] Argon2id password/device-secret hashing, short-lived JWT access/device tokens, refresh-token rotation with replay-family revocation, rate limiting
- [x] Redis 7 TTL-bounded live device presence, heartbeat tracking, WS connection registry, replay protection, and ephemeral session coordination state
- [x] Authenticated centralized WebSocket signaling (`/api/v1/signaling/ws`) enforcing host consent, participant checks, message limits, and disconnect cleanup (DTLS-SRTP P2P media untouched)
- [x] Docker Compose stack (`postgres`, `redis`, `backend`) with healthchecks, non-exposed DB/Redis ports, and persistent volumes
- [x] .NET backend client (`RemoteX.Backend`) + `ISignalingChannel` abstraction integrated into `RemoteX.Desktop` (Dual mode: `LanDirect` default & `CentralizedBackend`)

## Milestone 7: NAT Traversal, Secure TURN Relay & Scalable Signaling — **Completed (Docker/Control Plane Verified; Public WAN Physical Test Pending)**
- [x] Pinned `coturn/coturn:4.6.3-alpine` STUN/TURN service in `docker-compose.yml` (`3478/udp+tcp`, optional `5349/tcp` TURNS, configurable UDP relay range, SSRF peer blocks)
- [x] Time-limited HMAC-SHA1 TURN REST credential service & `POST /api/v1/ice-servers` endpoint (`TurnCredentialService`)
- [x] .NET `IIceConfigurationService` (`BackendIceConfigurationService`) with near-expiry refresh, fallback strategies (`AutoDirectWithTurnFallback`, `LanDirectOnly`, `PreferTurnRelay`), and zero secret logging
- [x] ICE diagnostics (`IceGatheringState`, `IceConnectionState`, `SelectedCandidatePairDetail`, `ConnectionEstablishmentMs`, `IsTurnRelayActive`) surfaced safely in Session Viewer
- [x] Cross-instance Redis Pub/Sub WebSocket signaling (`SignalingPubSubBus` with HMAC-SHA256 integrity, bounded queues, deduplication, participant verification, and reconnect)

## Milestone 8: Cross-Platform Native Parity
- [ ] macOS (`ScreenCaptureKit`, `VideoToolbox`, `CGEvent`) and Linux (`PipeWire`, `VA-API`, `libei`) adapters

## Milestone 9: Release Engineering
- [ ] Installers, code signing, auto-updater, privacy-preserving diagnostics, security audit

## Known Milestone 1 Limitations
- Minimize-to-tray preference is persisted and window minimize is wired, while native OS system tray icon integration is deferred to Milestone 8.
