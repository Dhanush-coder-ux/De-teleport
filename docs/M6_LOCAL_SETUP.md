# RemoteX Milestone 6 Local Setup & Docker Operations

## Prerequisites
- Docker Engine & Docker Compose (`v2+`)
- Optional local Python 3.11+ (`backend/.venv`) for running host unit tests
- Optional `.NET 10 SDK` for building/running `RemoteX.Desktop`

## Environment Configuration
1. Copy `backend/.env.example` to `.env` (or `backend/.env` for standalone runs) and replace all `CHANGE_ME_*` secrets before non-local use:
   ```powershell
   Copy-Item backend\.env.example .env
   ```
2. Generate a real JWT signing secret:
   ```powershell
   python -c "import secrets; print(secrets.token_urlsafe(64))"
   ```

## Docker Compose Commands (from repository root `D:\Remote-Pc`)

- **Start / Build full stack (PostgreSQL 16 + Redis 7 + FastAPI + Alembic migrations):**
  ```powershell
  docker compose up -d --build
  ```
- **Inspect container status & health checks:**
  ```powershell
  docker compose ps
  Invoke-RestMethod http://127.0.0.1:8000/api/v1/health/ready
  ```
- **Inspect backend logs:**
  ```powershell
  docker compose logs -f backend
  ```
- **Run Alembic database migrations manually:**
  ```powershell
  docker compose exec backend alembic upgrade head
  ```
- **Stop containers (keeping DB/Redis volumes):**
  ```powershell
  docker compose down
  ```
- **Full reset (destroy containers AND Postgres/Redis persistent volumes):**
  ```powershell
  docker compose down -v
  ```

Note: PostgreSQL (`5432`) and Redis (`6379`) stay isolated inside the `remotex_internal` Docker bridge network and are **not** published to host ports by default. Only `127.0.0.1:8000` is bound for the FastAPI API and OpenAPI docs (`http://127.0.0.1:8000/docs`).
