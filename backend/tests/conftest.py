import pytest
import pytest_asyncio
from httpx import ASGITransport, AsyncClient

from app.cache.redis import RedisManager
from app.core.config import Settings
from app.database.base import Base
from app.database.session import DatabaseManager
from app.main import create_app
from tests.fakes import FakeRedisClient


@pytest_asyncio.fixture
async def test_app(tmp_path):
    db_file = tmp_path / "remotex_test.db"
    settings = Settings(
        app_env="test",
        database_url=f"sqlite+aiosqlite:///{db_file.as_posix()}",
        database_sync_url=f"sqlite:///{db_file.as_posix()}",
        redis_url="redis://localhost:6379/15",
        jwt_secret_key="unit-test-secret-key-at-least-32-chars-long-0001",
    )
    db_mgr = DatabaseManager(settings)
    async with db_mgr.engine.begin() as conn:
        await conn.run_sync(Base.metadata.create_all)

    redis_mgr = RedisManager(settings, client=FakeRedisClient())
    app = create_app(settings=settings, db_manager=db_mgr, redis_manager=redis_mgr)
    try:
        yield app
    finally:
        await redis_mgr.close()
        await db_mgr.dispose()


@pytest_asyncio.fixture
async def client(test_app):
    async with AsyncClient(transport=ASGITransport(app=test_app), base_url="http://test") as ac:
        yield ac
