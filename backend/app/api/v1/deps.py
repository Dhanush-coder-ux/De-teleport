from collections.abc import AsyncIterator
import uuid

from fastapi import Depends, Header, Request
from sqlalchemy.ext.asyncio import AsyncSession

from app.core.config import Settings
from app.core.exceptions import AuthenticationError
from app.core.security import AuthenticatedPrincipal, decode_and_validate_token
from app.middleware.rate_limit import RateLimiter, extract_client_ip
from app.repositories.device_repository import DeviceRepository
from app.repositories.user_repository import UserRepository
from app.services.presence_service import PresenceService


def get_app_settings(request: Request) -> Settings:
    return request.app.state.settings


async def get_db_session(request: Request) -> AsyncIterator[AsyncSession]:
    async with request.app.state.db_manager.session_factory() as session:
        yield session


def get_presence_service(request: Request) -> PresenceService:
    return PresenceService(request.app.state.redis_manager, request.app.state.settings)


def get_rate_limiter(request: Request) -> RateLimiter:
    return request.app.state.rate_limiter


def extract_bearer_token(authorization: str | None = Header(default=None)) -> str:
    if not authorization:
        raise AuthenticationError("AUTH_HEADER_MISSING", "Authorization header is required.")
    parts = authorization.split(" ", 1)
    if len(parts) != 2 or parts[0].lower() != "bearer" or not parts[1].strip():
        raise AuthenticationError("AUTH_HEADER_INVALID", "Bearer authorization token is malformed.")
    return parts[1].strip()


async def get_current_user_principal(
    request: Request,
    token: str = Depends(extract_bearer_token),
    db: AsyncSession = Depends(get_db_session),
) -> AuthenticatedPrincipal:
    settings: Settings = request.app.state.settings
    principal = decode_and_validate_token(token, settings, allowed_types=("access",))
    user = await UserRepository(db).get_by_id(principal.user_id)
    if user is None or not user.is_active:
        raise AuthenticationError("USER_INACTIVE", "Authenticated account is inactive or missing.")
    return principal


async def get_current_device_or_user_principal(
    request: Request,
    token: str = Depends(extract_bearer_token),
    db: AsyncSession = Depends(get_db_session),
) -> AuthenticatedPrincipal:
    settings: Settings = request.app.state.settings
    principal = decode_and_validate_token(token, settings, allowed_types=("access", "device"))
    user = await UserRepository(db).get_by_id(principal.user_id)
    if user is None or not user.is_active:
        raise AuthenticationError("USER_INACTIVE", "Authenticated account is inactive or missing.")
    if principal.device_id is not None:
        device = await DeviceRepository(db).get_by_id(principal.device_id)
        if device is None or device.is_revoked or device.user_id != principal.user_id:
            raise AuthenticationError("DEVICE_REVOKED", "Authenticated device is revoked or unavailable.")
    return principal


async def enforce_auth_rate_limit(
    request: Request,
    limiter: RateLimiter = Depends(get_rate_limiter),
    settings: Settings = Depends(get_app_settings),
) -> None:
    ip = extract_client_ip(request)
    await limiter.check_limit(
        bucket="auth",
        subject=ip,
        max_requests=settings.auth_rate_limit_max_requests,
        window_seconds=settings.auth_rate_limit_window_seconds,
    )


async def enforce_api_rate_limit(
    request: Request,
    limiter: RateLimiter = Depends(get_rate_limiter),
    settings: Settings = Depends(get_app_settings),
) -> None:
    ip = extract_client_ip(request)
    await limiter.check_limit(
        bucket="api",
        subject=ip,
        max_requests=settings.api_rate_limit_max_requests,
        window_seconds=settings.api_rate_limit_window_seconds,
    )
