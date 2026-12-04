from datetime import datetime, timezone
from fastapi import APIRouter, Request, status
from fastapi.responses import JSONResponse
from pydantic import BaseModel

from app.core.config import get_settings

router = APIRouter(prefix="/health", tags=["Health"])


class HealthResponse(BaseModel):
    status: str
    service: str
    version: str
    environment: str
    timestamp: datetime


class ReadinessResponse(BaseModel):
    status: str
    postgres: str
    redis: str
    timestamp: datetime


@router.get("", response_model=HealthResponse, summary="Liveness probe")
async def health_check() -> HealthResponse:
    settings = get_settings()
    return HealthResponse(
        status="ok",
        service=settings.app_name,
        version=settings.app_version,
        environment=settings.app_env,
        timestamp=datetime.now(timezone.utc),
    )


@router.get("/ready", response_model=ReadinessResponse, summary="Readiness probe")
async def readiness_check(request: Request) -> JSONResponse:
    db_checker = getattr(request.app.state, "check_database", None)
    redis_checker = getattr(request.app.state, "check_redis", None)

    pg_ok = await db_checker() if callable(db_checker) else True
    redis_ok = await redis_checker() if callable(redis_checker) else True

    ready = pg_ok and redis_ok
    payload = ReadinessResponse(
        status="ready" if ready else "degraded",
        postgres="ok" if pg_ok else "unavailable",
        redis="ok" if redis_ok else "unavailable",
        timestamp=datetime.now(timezone.utc),
    )
    return JSONResponse(
        status_code=status.HTTP_200_OK if ready else status.HTTP_503_SERVICE_UNAVAILABLE,
        content=payload.model_dump(mode="json"),
    )
