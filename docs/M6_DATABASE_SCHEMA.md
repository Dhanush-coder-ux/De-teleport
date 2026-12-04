# RemoteX Milestone 6 Database Schema

Migrations are managed by Alembic (`backend/app/database/migrations/versions/20261204_0001_initial_schema.py`).

## PostgreSQL Tables

### `users`
- `id` (`UUID`, PK)
- `email` (`VARCHAR(320)`, unique indexed)
- `password_hash` (`VARCHAR(512)` — Argon2id hash only)
- `is_active` (`BOOLEAN`, default `true`)
- `created_at` (`TIMESTAMPTZ`)
- `updated_at` (`TIMESTAMPTZ`)

### `refresh_tokens`
- `id` (`UUID`, PK)
- `user_id` (`UUID`, FK -> `users.id` `ON DELETE CASCADE`, indexed)
- `token_hash` (`VARCHAR(128)`, unique indexed — SHA-256 hex digest)
- `family_id` (`UUID`, indexed — enables token family revocation on replay)
- `expires_at` (`TIMESTAMPTZ`)
- `revoked_at` (`TIMESTAMPTZ`, nullable)
- `replaced_by_id` (`UUID`, nullable)
- `created_at` (`TIMESTAMPTZ`)

### `devices`
- `id` (`UUID`, PK)
- `user_id` (`UUID`, FK -> `users.id` `ON DELETE CASCADE`, indexed)
- `device_code` (`VARCHAR(32)`, unique indexed — 9-digit `###-###-###` routing identifier)
- `device_name` (`VARCHAR(128)`)
- `device_fingerprint` (`VARCHAR(128)`, indexed, unique per `(user_id, device_fingerprint)` — metadata only, never an auth credential)
- `device_secret_hash` (`VARCHAR(512)` — Argon2id hash of server-issued device secret)
- `operating_system` (`VARCHAR(64)`)
- `is_trusted` (`BOOLEAN`, default `false` — new devices are never auto-trusted)
- `is_revoked` (`BOOLEAN`, default `false`)
- `last_seen_at` (`TIMESTAMPTZ`, nullable)
- `is_online` (`BOOLEAN`, default `false`)
- `created_at` (`TIMESTAMPTZ`)

### `sessions`
- `id` (`UUID`, PK)
- `host_device_id` (`UUID`, FK -> `devices.id` `ON DELETE CASCADE`, indexed)
- `viewer_device_id` (`UUID`, FK -> `devices.id` `ON DELETE CASCADE`, indexed)
- `session_status` (`VARCHAR(24)`, indexed — `CREATED`, `INVITED`, `ACCEPTED`, `NEGOTIATING`, `CONNECTED`, `ENDED`, `REJECTED`, `CANCELLED`, `FAILED`, `EXPIRED`)
- `created_at` (`TIMESTAMPTZ`)
- `expires_at` (`TIMESTAMPTZ`, nullable)
- `started_at` (`TIMESTAMPTZ`, nullable)
- `ended_at` (`TIMESTAMPTZ`, nullable)
- `ended_reason` (`VARCHAR(256)`, nullable)

## Redis Key Namespaces (TTL-Bounded Ephemeral State)

| Key Pattern | Purpose | Default TTL |
| :--- | :--- | :--- |
| `presence:device:{device_id}` | Live connection metadata (`status`, `connection_id`, timestamps) | `45s` |
| `presence:code:{device_code}` | Live device code -> `device_id` lookup | `45s` |
| `heartbeat:device:{device_id}` | Last heartbeat UTC timestamp | `45s` |
| `ws:connection:{connection_id}` | Active WebSocket connection metadata | `45s` |
| `session:state:{session_id}` | Short-lived session coordination snapshot | `14400s` |
| `replay:event:{device_id}:{event_id}` | Replay protection lock (`SET NX`) for critical WS events | `300s` |
| `ratelimit:{bucket}:{subject}` | Distributed fixed-window request counters | `60s` |
