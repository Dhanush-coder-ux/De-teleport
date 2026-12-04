# RemoteX Milestone 7 — Coturn, Docker Compose & Firewall Deployment Guide

## 1. Docker Compose Stack (`docker-compose.yml`)
Services orchestrated on internal network `remotex_internal`:
1. `postgres` (`postgres:16-alpine`): Persistent volume `remotex_pg_data`, healthcheck via `pg_isready`, **internal port `5432` only (NOT published publicly)**.
2. `redis` (`redis:7-alpine`): Password-protected, AOF persistence (`remotex_redis_data`), healthcheck via `redis-cli ping`, **internal port `6379` only (NOT published publicly)**.
3. `backend` (`./backend/Dockerfile`): Runs Alembic migrations on startup, connects to PostgreSQL + Redis, exposes `127.0.0.1:${BACKEND_PORT:-8000}:8000` (put behind TLS reverse proxy / WSS in production).
4. `coturn` (`coturn/coturn:4.6.3-alpine`): Rendered dynamically by `infra/coturn/entrypoint.sh`, supporting STUN + TURN UDP/TCP (`3478`), TURNS (`5349` when certs mounted), and bounded UDP media relay ports (`49160–49200` default dev range).

## 2. Firewall & Router Port Requirements

| Port & Protocol | Service | Expose Publicly? | Purpose & Justification |
| :--- | :--- | :--- | :--- |
| **443 / TCP** (or `8000/TCP` dev) | HTTPS / WSS Reverse Proxy -> FastAPI `backend` | Yes (TLS) | REST API authentication, device registry, `/api/v1/ice-servers`, and `/api/v1/signaling/ws`. |
| **3478 / UDP & TCP** | `coturn` STUN / TURN | Yes | STUN public-IP discovery, UDP TURN allocations, and TCP TURN fallback when UDP is blocked. |
| **5349 / TCP** | `coturn` TURNS (TLS) | Yes (when certs configured) | TLS-wrapped TURN signaling/media relay across restrictive HTTPS-only firewalls. |
| **49160–49200 / UDP** (dev) or **49152–65535 / UDP** (prod) | `coturn` Relay Port Range | Yes | Dynamic `XOR-RELAYED-ADDRESS` peer relay ports for WebRTC media/DataChannel packets when direct P2P fails. |
| **5432 / TCP** | `postgres` | **NO** | Internal DB only (`remotex_internal`). Never expose to the public internet. |
| **6379 / TCP** | `redis` | **NO** | Internal cache & Pub/Sub only (`remotex_internal`). Never expose to the public internet. |
| **47920 / TCP** | Desktop LAN Listener | LAN Only | Optional direct peer-to-peer TLS LAN mode; not required for centralized internet sessions. |

## 3. Production Hardening Checklist (Before Public Internet Deployment)
1. Generate unique random secrets for `JWT_SECRET_KEY`, `TURN_SHARED_SECRET`, `POSTGRES_PASSWORD`, and `REDIS_PASSWORD`.
2. Set `APP_ENV=production`, `TURN_DENY_PRIVATE_PEERS=true` (blocks SSRF against RFC1918/loopback), and set `TURN_EXTERNAL_IP=<PUBLIC_IP>` (or `<PUBLIC_IP>/<PRIVATE_IP>` if behind AWS/GCP 1:1 NAT).
3. Mount valid TLS certificates for HTTPS/WSS reverse proxy (`ALLOWED_ORIGINS` / `WS_ALLOWED_ORIGINS`) and coturn `TURN_TLS_CERT_FILE` / `TURN_TLS_KEY_FILE`.
4. Expand `TURN_MIN_PORT`/`TURN_MAX_PORT` (e.g. `49152–65535`) on Linux host networking or cloud VM firewall for production concurrency.

## 4. Useful Docker Operations
```powershell
docker compose up -d --build
docker compose ps
docker compose logs -f coturn backend
docker compose down
```
