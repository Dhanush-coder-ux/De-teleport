from collections.abc import AsyncIterator
import logging

from sqlalchemy import text
from sqlalchemy.pool import StaticPool
from sqlalchemy.ext.asyncio import (
    AsyncEngine,
    AsyncSession,
    async_sessionmaker,
    create_async_engine,
)

from app.core.config import Settings

logger = logging.getLogger(__name__)


class DatabaseManager:
    """Manages SQLAlchemy 2.x async engine and session factory lifecycle."""

    def __init__(self, settings: Settings) -> None:
        connect_args: dict[str, object] = {}
        engine_kwargs: dict[str, object] = {
            "pool_pre_ping": True,
        }
        if settings.database_url.startswith("sqlite"):
            connect_args["check_same_thread"] = False
            if ":memory:" in settings.database_url:
                engine_kwargs["poolclass"] = StaticPool
        else:
            engine_kwargs["pool_size"] = settings.db_pool_size
            engine_kwargs["max_overflow"] = settings.db_max_overflow

        self.engine: AsyncEngine = create_async_engine(
            settings.database_url,
            connect_args=connect_args,
            **engine_kwargs,
        )
        self.session_factory: async_sessionmaker[AsyncSession] = async_sessionmaker(
            bind=self.engine,
            class_=AsyncSession,
            expire_on_commit=False,
            autoflush=False,
        )

    async def check_health(self) -> bool:
        try:
            async with self.engine.connect() as conn:
                await conn.execute(text("SELECT 1"))
            return True
        except Exception as exc:
            logger.warning("Database readiness check failed: %s", type(exc).__name__)
            return False

    async def session(self) -> AsyncIterator[AsyncSession]:
        async with self.session_factory() as db:
            yield db

    async def dispose(self) -> None:
        await self.engine.dispose()
