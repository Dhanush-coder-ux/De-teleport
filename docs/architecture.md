# RemoteX Architecture

## 1. Architectural Principles

RemoteX follows **Clean Architecture** and **SOLID** boundaries in a modular monorepo:

```
RemoteX.Desktop / RemoteX.Host
        │
        ├──▶ RemoteX.Infrastructure (JSON atomic stores, structured logging)
        ├──▶ RemoteX.Application    (Use cases, state machine, pairing, MockConnectionService)
        ├──▶ RemoteX.Capture / Input / Codec / WebRTC (Platform adapter modules)
        │           │
        │           ▼
        └──────▶ RemoteX.Contracts (Interfaces & engine contracts)
                    │
                    ▼
                RemoteX.Domain (Value objects, entities, state transition table)
                    │
                    ▼
                RemoteX.Core   (OperationResult, AppError, CryptoUtilities)
```

## 2. Module Responsibilities

| Layer / Project | Responsibility |
| :--- | :--- |
| `RemoteX.Core` | `OperationResult`, `AppError`, `ErrorCode`, `CryptoUtilities`, `SecretRedactor`. Zero external dependencies. |
| `RemoteX.Domain` | `DeviceId`, `PairingCode`, `ConnectionStateTransitions`, `ConnectionRequest`, `ConnectionApproval`, `ConnectionSession`, `AppSettings`, `RecentSessionRecord`, `KnownDeviceRecord`. |
| `RemoteX.Contracts` | Service contracts (`IDeviceIdentityService`, `IPairingCodeService`, `IConnectionRequestService`, `IConnectionStateService`, `IClipboardService`, `ISettingsService`), persistence store interfaces, `IConnectionTransport`, and Milestone 2–4 engine contracts (`IScreenCaptureService`, `IScreenCaptureSession`, `ICapturedFrame`, `IMonitorProvider`, `IVideoEncoder`, `IVideoDecoder`, `IInputInjector`, `IWebRtcPeerTransport`). |
| `RemoteX.Application` | Business workflows, thread-safe state machine enforcement, single-use credential management, and `MockConnectionService` (isolated under `RemoteX.Application.Development`). |
| `RemoteX.Infrastructure` | Atomic temp-file-and-move JSON persistence (`%LOCALAPPDATA%\RemoteX`) and daily structured JSONL file logging (`logs/remotex-yyyyMMdd.jsonl`). |
| `engines/RemoteX.*` | Platform-isolated capture, codec, input, and WebRTC modules. OS-specific frame buffers and native handles never cross `ICapturedFrame` into the application or UI layers. |
| `apps/desktop/RemoteX.Desktop` | Avalonia UI 12.2.1 desktop client using `CommunityToolkit.Mvvm`, compiled bindings, light/dark design tokens, and zero business logic in XAML code-behind. |

## 3. Platform Adapter Design

OS-specific implementations are isolated behind `RemoteX.Contracts.Engines` and native C ABI boundaries (`engines/RemoteX.Native`):

- **Windows:** Windows Graphics Capture (WGC) primary, DXGI Desktop Duplication fallback; Media Foundation (NVENC / QuickSync / AMF) H.264 hardware encoding; Win32 `SendInput` gated by approved session ID.
- **macOS:** `ScreenCaptureKit`; `VideoToolbox`; `CGEvent` / Accessibility APIs.
- **Linux:** `PipeWire` via XDG Desktop Portal (Wayland) / X11 fallback; `VA-API` / `NVENC`; `libei` / Portal RemoteDesktop.

## 4. Media & WebRTC Integration Strategy (Milestone 3 Implemented)

Open-source .NET/C++ WebRTC stacks evaluated:

- **`Microsoft.MixedReality.WebRTC` (Rejected):** Officially deprecated and unmaintained.
- **`SIPSorcery` 10.0.17 (Selected for Milestone 3):** Actively maintained pure-managed .NET 10 WebRTC stack providing `RTCPeerConnection`, DTLS-SRTP, ICE/STUN/TURN, RFC 6184 H.264 RTP packetization/reassembly, RTCP feedback (PLI/RR), and `RTCDataChannel`.
  - *Licensing Transparency:* `SIPSorcery` carries BSD-3-Clause plus an author-added ethical restriction clause. It is isolated strictly behind `IWebRtcPeerTransport` in `engines/RemoteX.WebRTC`, allowing a clean swap to `libdatachannel` (MPL-2.0) or `libwebrtc` (BSD-3-Clause) if required by distribution policy.

## 5. Active Windows Media Pipeline (Milestones 2–3)

```
Screen Capture (WGC / DXGI)
  ├──[GPU-Direct Path (when D3D11-aware HW MFT available)]──▶ Shared D3D11 Texture → ID3D11VideoProcessor (BGRA→NV12) → MFCreateDXGISurfaceBuffer
  └──[CPU Fallback Path]──────────────────────────────────────▶ Pooled BGRA32 → BT.601 NV12
        │
        ▼
  Windows Media Foundation H.264 MFT (Hardware NVENC/QSV/AMF or Software CMSH264EncoderMFT)
        │
        ▼
  WebRTC DTLS-SRTP (SIPSorcery RFC 6184 H.264 RTP + STUN/TURN + AdaptiveBitrateController)
        │
        ▼
  Windows Media Foundation H.264 Decoder MFT (Hardware D3D11VA or Software CMSH264DecoderMFT)
        │
        ▼
  SessionViewer Live Render (WriteableBitmap BGRA8888 + LiveBitmapView)
```
