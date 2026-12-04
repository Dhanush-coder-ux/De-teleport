from fastapi import APIRouter, Depends, status
from sqlalchemy.ext.asyncio import AsyncSession

from app.api.v1.deps import (
    enforce_auth_rate_limit,
    get_app_settings,
    get_current_user_principal,
    get_db_session,
)
from app.core.config import Settings
from app.core.security import AuthenticatedPrincipal
from app.schemas.auth import (
    AuthTokenResponse,
    LogoutRequest,
    RefreshTokenRequest,
    UserLoginRequest,
    UserRegisterRequest,
)
from app.services.auth_service import AuthService

router = APIRouter(prefix="/auth", tags=["Authentication"])


@router.post(
    "/register",
    response_model=AuthTokenResponse,
    status_code=status.HTTP_201_CREATED,
    dependencies=[Depends(enforce_auth_rate_limit)],
    summary="Register a new RemoteX account",
)
async def register_user(
    body: UserRegisterRequest,
    db: AsyncSession = Depends(get_db_session),
    settings: Settings = Depends(get_app_settings),
) -> AuthTokenResponse:
    return await AuthService(db, settings).register_user(body.email, body.password)


@router.post(
    "/login",
    response_model=AuthTokenResponse,
    dependencies=[Depends(enforce_auth_rate_limit)],
    summary="Authenticate user with email and password",
)
async def login_user(
    body: UserLoginRequest,
    db: AsyncSession = Depends(get_db_session),
    settings: Settings = Depends(get_app_settings),
) -> AuthTokenResponse:
    return await AuthService(db, settings).login_user(body.email, body.password)


@router.post(
    "/refresh",
    response_model=AuthTokenResponse,
    dependencies=[Depends(enforce_auth_rate_limit)],
    summary="Rotate refresh token and issue fresh JWT access token",
)
async def refresh_tokens(
    body: RefreshTokenRequest,
    db: AsyncSession = Depends(get_db_session),
    settings: Settings = Depends(get_app_settings),
) -> AuthTokenResponse:
    return await AuthService(db, settings).refresh_session(body.refresh_token)


@router.post(
    "/logout",
    status_code=status.HTTP_204_NO_CONTENT,
    summary="Revoke active refresh token(s)",
)
async def logout_user(
    body: LogoutRequest,
    principal: AuthenticatedPrincipal = Depends(get_current_user_principal),
    db: AsyncSession = Depends(get_db_session),
    settings: Settings = Depends(get_app_settings),
) -> None:
    await AuthService(db, settings).logout(
        user_id=principal.user_id,
        raw_refresh_token=body.refresh_token,
        revoke_all=body.revoke_all,
    )
