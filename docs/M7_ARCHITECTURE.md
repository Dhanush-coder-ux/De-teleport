# RemoteX Milestone 7 Architecture — NAT Traversal, TURN Relay & Scalable Signaling

## 1. Objectives & Control-Plane Guarantee
Milestone 7 extends RemoteX across restrictive NAT topologies and multi-instance backend deployments while preserving peer-to-peer WebRTC media and DTLS-SRTP DataChannels:
- **Control Plane (`FastAPI + PostgreSQL + Redis`):** Authentication, device presence, host-approved session state, temporary HMAC-SHA1 TURN credentials (`POST /api/v1/ice-servers`), and Redis Pub/Sub cross-instance signaling.
- **Media / Data Plane (`SIPSorcery WebRTC + Coturn`):** Direct host/srflx P2P UDP whenever reachable, or Coturn `relay` fallback across symmetric NATs / strict firewalls. RemoteX never relays screen video frames, system audio, clipboard data, files, or input through FastAPI.

## 2. Dynamic TURN REST Credential Flow (`M7.2` + `M7.3`)
1. Authenticated `.NET` desktop client (`BackendIceConfigurationService`) sends `POST /api/v1/ice-servers` with `Bearer <device_token>` (or user access token), optional `session_id`, and `include_tls`.
2. Backend validates token claims, device ownership/non-revocation, and optional session participant membership.
3. `TurnCredentialService` constructs coturn REST credentials (`use-auth-secret`):
   - `username = "<unix_expiry_timestamp>:<device_id>"`
   - `credential = base64(HMAC-SHA1(TURN_SHARED_SECRET, username))`
4. Backend returns STUN URLs, TURN UDP/TCP URLs, optional `turns:` TLS URLs, `username`, `credential`, `ttl_seconds`, and `expires_at`. The permanent `TURN_SHARED_SECRET` never leaves the backend or coturn containers and is never logged.
5. `BackendIceConfigurationService` caches credentials until `expires_at - 30s`, refreshes safely on expiry or new session start, and honors `IceFallbackStrategy` (`AutoDirectWithTurnFallback`, `LanDirectOnly`, or `PreferTurnRelay`) while preserving existing `LanDirect` mode.

## 3. ICE Candidate Selection Explanation
WebRTC ICE evaluates connectivity in latency priority order:
1. **`host` (Highest Priority):** Direct LAN/local interface IP:port — lowest latency, zero relay bandwidth (used in LAN Direct or same-subnet sessions).
2. **`srflx` (Server Reflexive via STUN):** Public NAT-mapped IP:port discovered via coturn STUN (`3478/udp`) — direct P2P hole-punching across Cone/Address-Restricted NATs without media relay.
3. **`relay` (TURN Fallback via Coturn):** Relayed `XOR-RELAYED-ADDRESS` UDP (`49160–49200` dev / `49152–65535` prod) or TCP/TLS transport — succeeds even across symmetric NATs and UDP-blocked corporate networks while preserving end-to-end DTLS-SRTP encryption between endpoints.

## 4. Redis Pub/Sub Cross-Instance Signaling Architecture (`M7.4`)
- Each FastAPI backend instance creates a unique `instance_id` and subscribes via `SignalingPubSubBus` (`backend/app/websocket/pubsub.py`) to `"{PUBSUB_CHANNEL_PREFIX}:instance:{instance_id}"`.
- `PresenceService` stores `instance_id`, `connection_id`, `user_id`, and `device_code` in TTL-bounded Redis presence keys (`presence:device:{device_id}`).
- When Peer 1 on **Instance A** sends a session invite or SDP/ICE signal targeting Peer 2 on **Instance B**, Instance A queries Peer 2's `instance_id` from Redis and publishes an **HMAC-SHA256 signed `PubSubRoutingPacket`** directly to Instance B's channel.
- Instance B receives packets through a **bounded `asyncio.Queue`** (`maxsize=PUBSUB_QUEUE_MAXSIZE`), verifies HMAC-SHA256 signature, deduplicates `routing_id` / `event_id`, re-validates local WebSocket user ownership & database session participation, and forwards to Peer 2's WebSocket. Redis disconnects trigger exponential-backoff re-subscription (`0.5s` to `5s`).

## 5. Connection Reliability Diagnostics (`M7.5`)
`SIPSorceryWebRtcPeerTransport` tracks:
- `IceGatheringState` (`New`, `Gathering`, `Complete`)
- `IceConnectionState` (`New`, `Checking`, `Connected`, `Disconnected`, `Failed`, `Closed`)
- Nominated candidate pair route detail (`"{localType} ({proto}) -> {remoteType}"`) & `IsTurnRelayActive`
- Connection establishment duration (`ConnectionEstablishmentMs`)
- Surfaced in `SessionViewer` telemetry strip without ever exposing TURN credentials or authentication tokens.

## 6. Environment Variable Reference (`backend/.env.example`)
- `STUN_SERVER_URLS`, `TURN_SERVER_URLS`, `TURNS_SERVER_URLS`: Comma-separated ICE URIs issued to clients.
- `TURN_SHARED_SECRET`: Shared HMAC-SHA1 secret (`>= 24` chars, validated non-placeholder in `staging`/`production`).
- `TURN_REALM`: Coturn realm (`remotex.local` for dev, your domain in production).
- `TURN_CREDENTIAL_TTL_SECONDS`: Ephemeral TURN credential lifetime (default `600s`).
- `TURN_LISTENING_PORT` (`3478`), `TURN_TLS_LISTENING_PORT` (`5349`), `TURN_MIN_PORT` (`49160`), `TURN_MAX_PORT` (`49200`).
- `TURN_EXTERNAL_IP`: Public/NAT-mapped IP mapping (e.g. `PUBLIC_IP/PRIVATE_IP`) for production cloud VMs behind 1:1 NAT.
- `TURN_TLS_CERT_FILE`, `TURN_TLS_KEY_FILE`: PEM paths enabling `5349/tcp` TURNS inside `coturn`.
- `TURN_DENY_PRIVATE_PEERS`: Set `true` in production internet deployments to block TURN SSRF to RFC1918/loopback ranges (`false` in local Docker dev so localhost tests can relay).
- `PUBSUB_CHANNEL_PREFIX`, `PUBSUB_QUEUE_MAXSIZE`: Redis Pub/Sub prefix and bounded delivery queue size (`512` default).
