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

## Milestone 6: Backend & Relay Infrastructure
- [ ] FastAPI signaling server, PostgreSQL + Alembic, Redis presence, `coturn` STUN/TURN deployment

## Milestone 7: Cross-Platform Native Parity
- [ ] macOS (`ScreenCaptureKit`, `VideoToolbox`, `CGEvent`) and Linux (`PipeWire`, `VA-API`, `libei`) adapters

## Milestone 8: Release Engineering
- [ ] Installers, code signing, auto-updater, privacy-preserving diagnostics, security audit

## Known Milestone 1 Limitations
- Minimize-to-tray preference is persisted and window minimize is wired, while native OS system tray icon integration is deferred to Milestone 8.
