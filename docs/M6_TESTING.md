# RemoteX Milestone 6 Testing Guide

## 1. Local Python Backend Unit, Integration & Security Tests (SQLite + FakeRedis)

Always invoke the backend virtual environment Python (`backend/.venv`):

```powershell
cd D:\Remote-Pc\backend
.\.venv\Scripts\python.exe -m pytest -v
```

*(Running bare `pytest` from `D:\Remote-Pc` invokes global Python without `pytest-asyncio` / `pytest.ini`.)*

## 2. Full Backend Suite Against Live Docker PostgreSQL 16 + Redis 7

Ensure the stack is running (`docker compose up -d`), then execute the entire suite inside the container against live PostgreSQL and Redis:

```powershell
docker compose run --rm -T --no-deps `
  -v "D:/Remote-Pc/backend/tests:/app/tests:ro" `
  -v "D:/Remote-Pc/backend/pytest.ini:/app/pytest.ini:ro" `
  -e "TEST_POSTGRES_URL=postgresql+asyncpg://remotex:remotex_dev_only_change_me@postgres:5432/remotex" `
  -e "TEST_REDIS_URL=redis://:remotex_redis_dev_change_me@redis:6379/0" `
  backend python -m pytest -o cache_dir=/tmp/pytest_cache -v
```

## 3. .NET Solution Build & Test Suites (M1–M6)

```powershell
dotnet build RemoteX.sln -c Release
dotnet test tests\unit\RemoteX.UnitTests.csproj -c Release --no-build
dotnet test tests\security\RemoteX.SecurityTests.csproj -c Release --no-build
dotnet test tests\integration\RemoteX.IntegrationTests.csproj -c Release --no-build --filter "FullyQualifiedName~BackendIntegrationTests|FullyQualifiedName~LanReadinessIntegrationTests"
```
