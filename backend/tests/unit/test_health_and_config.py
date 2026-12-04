import pytest
from httpx import ASGITransport, AsyncClient

from app.cache.redis import RedisManager
from app.core.config import Settings
from app.core.logging import redact_value
from app.database.base import Base
from app.database.session import DatabaseManager
from app.main import create_app
from tests.fakes import FakeRedisClient


def test_settings_rejects_short_jwt_secret() -> None:
    with pytest.raises(ValueError, match="32 characters"):
        Settings(jwt_secret_key="too-short")


def test_settings_rejects_placeholder_in_production() -> None:
    s = Settings(
        app_env="production",
        jwt_secret_key="dev-only-jwt-secret-replace-before-staging-or-production-32bytes",
    )
    with pytest.raises(ValueError, match="placeholder"):
        s.validate_runtime_security()


def test_logging_redacts_secrets() -> None:
    redacted = redact_value(
        {
            "email": "user@example.com",
            "password": "SuperSecretPassword!",
            "refresh_token": "tok_12345",
            "header": "Bearer eyJhbGciOiJIUzI1NiJ9.payload.sig",
        }
    )
    assert redacted["email"] == "user@example.com"
    assert redacted["password"] == "[REDACTED]"
    assert redacted["refresh_token"] == "[REDACTED]"
    assert redacted["header"] == "Bearer [REDACTED]"


@pytest.mark.asyncio
async def test_health_and_readiness_endpoints() -> None:
    settings = Settings(
        app_env="test",
        database_url="sqlite+aiosqlite:///:memory:",
        jwt_secret_key="unit-test-secret-key-at-least-32-chars-long-0001",
    )
    db_mgr = DatabaseManager(settings)
    async with db_mgr.engine.begin() as conn:
        await conn.run_sync(Base.metadata.create_all)
    redis_mgr = RedisManager(settings, client=FakeRedisClient())
    app = create_app(settings=settings, db_manager=db_mgr, redis_manager=redis_mgr)
    try:
        async with AsyncClient(transport=ASGITransport(app=app), base_url="http://test") as client:
            res = await client.get("/api/v1/health")
            assert res.status_code == 200
            assert res.json()["status"] == "ok"
            assert "X-Request-ID" in res.headers

            ready = await client.get("/api/v1/health/ready")
            assert ready.status_code == 200
            assert ready.json()["status"] == "ready"
            assert ready.json()["postgres"] == "ok"
            assert ready.json()["redis"] == "ok"
    finally:
        await redis_mgr.close()
        await db_mgr.dispose()
