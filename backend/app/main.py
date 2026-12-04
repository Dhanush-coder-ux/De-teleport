from contextlib import asynccontextmanager
import logging
from typing import AsyncIterator

from fastapi import FastAPI, HTTPException
from fastapi.exceptions import RequestValidationError
from fastapi.middleware.cors import CORSMiddleware

from app.api.v1.router import api_v1_router
from app.cache.redis import RedisManager
from app.core.config import Settings, get_settings
from app.core.exceptions import (
    AppError,
    app_error_handler,
    http_exception_handler,
    unhandled_exception_handler,
    validation_exception_handler,
)
from app.core.logging import configure_logging
from app.database.session import DatabaseManager
from app.middleware.rate_limit import RateLimiter
from app.middleware.request_id import RequestIdMiddleware
from app.websocket.manager import ConnectionManager

logger = logging.getLogger(__name__)


@asynccontextmanager
async def lifespan(app: FastAPI) -> AsyncIterator[None]:
    settings: Settings = app.state.settings
    manager: ConnectionManager = app.state.connection_manager
    logger.info(
        "Starting %s (env=%s, version=%s)",
        settings.app_name,
        settings.app_env,
        settings.app_version,
    )
    await manager.start()
    try:
        yield
    finally:
        logger.info("Shutting down %s", settings.app_name)
        await manager.stop()
        await app.state.redis_manager.close()
        await app.state.db_manager.dispose()


def create_app(
    settings: Settings | None = None,
    db_manager: DatabaseManager | None = None,
    redis_manager: RedisManager | None = None,
) -> FastAPI:
    resolved_settings = settings or get_settings()
    resolved_settings.validate_runtime_security()
    configure_logging(resolved_settings.log_level)

    resolved_db = db_manager or DatabaseManager(resolved_settings)
    resolved_redis = redis_manager or RedisManager(resolved_settings)
    connection_manager = ConnectionManager(resolved_db, resolved_redis, resolved_settings)

    app = FastAPI(
        title=resolved_settings.app_name,
        version=resolved_settings.app_version,
        description=(
            "Centralized RemoteX signaling, device registry, and session coordination API. "
            "Media, clipboard, file transfer, and input traffic always remain P2P DTLS-SRTP."
        ),
        docs_url="/docs",
        redoc_url="/redoc",
        openapi_url="/openapi.json",
        lifespan=lifespan,
    )
    app.state.settings = resolved_settings
    app.state.db_manager = resolved_db
    app.state.redis_manager = resolved_redis
    app.state.connection_manager = connection_manager
    app.state.rate_limiter = RateLimiter(resolved_redis)
    app.state.check_database = resolved_db.check_health
    app.state.check_redis = resolved_redis.ping

    app.add_middleware(RequestIdMiddleware)
    app.add_middleware(
        CORSMiddleware,
        allow_origins=resolved_settings.cors_origins_list,
        allow_credentials=True,
        allow_methods=["GET", "POST", "DELETE", "OPTIONS"],
        allow_headers=["Authorization", "Content-Type", "X-Request-ID"],
    )

    app.add_exception_handler(AppError, app_error_handler)
    app.add_exception_handler(HTTPException, http_exception_handler)
    app.add_exception_handler(RequestValidationError, validation_exception_handler)
    app.add_exception_handler(Exception, unhandled_exception_handler)

    app.include_router(api_v1_router)
    return app


app = create_app()
