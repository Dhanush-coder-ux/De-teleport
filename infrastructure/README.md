# RemoteX Infrastructure (Milestone 6 Plan)

Planned containerized infrastructure services:
- `docker/` — Backend & signaling Dockerfiles and Compose stack
- `postgres/` — PostgreSQL initialization & schema bootstrap
- `redis/` — Ephemeral signaling presence & rate-limiting store
- `coturn/` — STUN/TURN relay configuration for NAT traversal fallback
