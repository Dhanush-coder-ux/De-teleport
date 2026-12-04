# RemoteX Milestone 7 Testing Report & Physical Verification Guide

## 1. Automated Verification Results (Docker + Windows Host)

**IMPORTANT DISTINCTION:** All automated checks below executed on localhost and Docker bridge networks on a single Windows workstation. True cross-network internet/NAT behavior across separate routers/ISPs must still be validated physically (Section 3).

### Backend & Multi-Instance Docker Tests (`pytest` inside `remotex_internal`)
- **Total:** `26 / 26 passed` (`27.53 s`)
- **Covers:**
  - RFC/coturn HMAC-SHA1 TURN credential generation, vector verification, expiry rejection (`verify_turn_credential`), placeholder secret startup guard (`test_turn_credentials.py`).
  - `POST /api/v1/ice-servers` authentication, cross-device/session authorization isolation (`403`), revoked device rejection (`401`), API rate limiting (`429`), secret non-disclosure (`test_turn_and_pubsub_security.py`).
  - Redis Pub/Sub HMAC-SHA256 routing signature, bounded `asyncio.Queue` backpressure (`maxsize`), duplicate `routing_id` deduplication, cross-instance WebSocket invite/accept/SDP/ICE/end delivery across **two live Uvicorn/FastAPI instances connected to real PostgreSQL 16 and real Redis 7**, plus **real Coturn 4.6.3 UDP `XOR-RELAYED-ADDRESS` TURN Allocate probe** (`test_multi_instance_and_turn.py`).
  - Existing M6 WebSocket signaling, security controls, Argon2id, JWT rotation/replay detection, and presence suites.

### .NET Desktop & WebRTC Tests (`Release`)
- **Solution Build & Desktop Publish (`win-x64`):** `0 Warning(s), 0 Error(s)` (`RemoteX.sln`); self-contained `RemoteX.Desktop.exe` publish & launch smoke test passed (`SmokeLaunchAlive=True`).
- **`RemoteX.UnitTests`:** `75 / 75 passed` (`3.20 s`), including `M7IceAndReliabilityUnitTests` (dynamic ICE retrieval, UDP/TCP/TURNS parsing, near-expiry auto-refresh, expired payload rejection, credential log redaction, and `LanDirectOnly` fallback preservation) and `BackendClientUnitTests`.
- **`RemoteX.SecurityTests`:** `8 / 8 passed` (`2.50 s`).
- **`RemoteX.IntegrationTests` (Full M1–M7 Suite):** `26 / 27 passed` (`1.59 min`) in single-process batch run (M4 performance, M5A–D clipboard/transfer/audio/multi-monitor, M6/M7 LAN & backend tests all passed, including `BackendIntegrationTests.CentralizedBackendSignaling_CoordinatesHostApproval_AndStreamsLiveH264VideoOverWebRtc` (`4 s`) and `BackendIntegrationTests.CentralizedBackend_RetrievesDynamicTurnCredentials_AndConnectsThroughCoturnRelay` (`5 s`), which enforced `RTCIceTransportPolicy.relay`, allocated temporary TURN credentials from backend, relayed live WGC H.264 video through `coturn:3478`, verified `IsTurnRelayActive == true`, and decoded frames on the viewer).
  - Under consecutive hardware-encoder tests in the same process, `Codec_HardwareAndSoftwareFallback_EncodeDecode_AndHandleResolutionChange` hit MFT encoder contention (`Microsoft AVC DX12 Encoder` returned null at `CodecAndWebRtcIntegrationTests.cs:118`), and passed **`1 / 1` (`5 s`)** when re-run standalone.

## 2. Commands Used to Run M7 Tests
```powershell
# Full Docker Backend + Multi-Instance + Real Postgres/Redis/Coturn Suite
docker compose run --rm -T --no-deps `
  -v "D:/Remote-Pc/backend/tests:/app/tests:ro" `
  -v "D:/Remote-Pc/backend/pytest.ini:/app/pytest.ini:ro" `
  -e "TEST_POSTGRES_URL=postgresql+asyncpg://remotex:remotex_dev_only_change_me@postgres:5432/remotex" `
  -e "TEST_REDIS_URL=redis://:remotex_redis_dev_change_me@redis:6379/0" `
  -e "TEST_COTURN_HOST=coturn" -e "TEST_COTURN_PORT=3478" `
  backend python -m pytest -o cache_dir=/tmp/pytest_cache -v

# .NET Tests
dotnet test tests\unit\RemoteX.UnitTests.csproj -c Release --no-build
dotnet test tests\security\RemoteX.SecurityTests.csproj -c Release --no-build
dotnet test tests\integration\RemoteX.IntegrationTests.csproj -c Release --no-build
```

## 3. Cross-Network Physical Validation Procedure (Manual Required)
To validate real internet NAT traversal across separate physical networks:
1. Deploy the Docker stack on a public-IP host (Linux VPS/cloud VM) with TLS termination (`https://` / `wss://`), `APP_ENV=production`, `TURN_DENY_PRIVATE_PEERS=true`, `TURN_EXTERNAL_IP=<PUBLIC_IP>`, and open firewall ports (`443/tcp`, `3478/udp+tcp`, `5349/tcp`, `49152-65535/udp`).
2. Place Host PC on Network A (e.g., home Wi-Fi behind NAT) and Viewer PC on Network B (e.g., mobile hotspot / separate ISP).
3. On both desktops in **Settings**, set **Backend URL** -> `https://<your-domain>`, sign in to user accounts, click **Register Device & Connect WS**, and switch **Connection Mode** to `CentralizedBackend`.
4. Connect from Viewer -> Host, explicitly accept on Host's Consent Overlay, and inspect Session Viewer bottom diagnostics:
   - Direct hole-punching shows `srflx (UDP) -> srflx`
   - Symmetric NAT fallback shows `TURN Relay (relay (...) -> ...)` with `ICE: Connected`
   - Verify keyboard/mouse input, clipboard opt-in, file transfer, audio opt-in, and multi-monitor switching all operate cleanly without relaying media through FastAPI.
