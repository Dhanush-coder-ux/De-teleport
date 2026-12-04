import uuid

from fastapi import APIRouter, Depends, status
from sqlalchemy.ext.asyncio import AsyncSession

from app.api.v1.deps import (
    enforce_api_rate_limit,
    enforce_auth_rate_limit,
    get_app_settings,
    get_current_device_or_user_principal,
    get_current_user_principal,
    get_db_session,
    get_presence_service,
)
from app.core.config import Settings
from app.core.security import AuthenticatedPrincipal
from app.schemas.device import (
    DeviceRegisterRequest,
    DeviceRegistrationResponse,
    DeviceResponse,
    DeviceTokenRequest,
    DeviceTokenResponse,
)
from app.services.device_service import DeviceService, to_device_response
from app.services.presence_service import PresenceService

router = APIRouter(prefix="/devices", tags=["Devices"])


@router.post(
    "/register",
    response_model=DeviceRegistrationResponse,
    status_code=status.HTTP_201_CREATED,
    dependencies=[Depends(enforce_api_rate_limit)],
    summary="Register or rotate credentials for a device owned by the authenticated user",
)
async def register_device(
    body: DeviceRegisterRequest,
    principal: AuthenticatedPrincipal = Depends(get_current_user_principal),
    db: AsyncSession = Depends(get_db_session),
    settings: Settings = Depends(get_app_settings),
) -> DeviceRegistrationResponse:
    return await DeviceService(db, settings).register_device(principal.user_id, body)


@router.post(
    "/token",
    response_model=DeviceTokenResponse,
    dependencies=[Depends(enforce_auth_rate_limit)],
    summary="Authenticate a registered device with its device_secret (separate from user login)",
)
async def issue_device_token(
    body: DeviceTokenRequest,
    db: AsyncSession = Depends(get_db_session),
    settings: Settings = Depends(get_app_settings),
) -> DeviceTokenResponse:
    return await DeviceService(db, settings).authenticate_device(body.device_id, body.device_secret)


@router.get(
    "",
    response_model=list[DeviceResponse],
    dependencies=[Depends(enforce_api_rate_limit)],
    summary="List active (non-revoked) devices owned by the caller with live Redis presence",
)
async def list_devices(
    principal: AuthenticatedPrincipal = Depends(get_current_device_or_user_principal),
    db: AsyncSession = Depends(get_db_session),
    settings: Settings = Depends(get_app_settings),
    presence: PresenceService = Depends(get_presence_service),
) -> list[DeviceResponse]:
    items = await DeviceService(db, settings).list_devices(principal.user_id)
    enriched: list[DeviceResponse] = []
    for item in items:
        live = await presence.is_device_online(item.id)
        enriched.append(item.model_copy(update={"is_online": live}))
    return enriched


@router.get(
    "/{device_id}",
    response_model=DeviceResponse,
    dependencies=[Depends(enforce_api_rate_limit)],
    summary="Retrieve details and live presence for an owned device",
)
async def get_device(
    device_id: uuid.UUID,
    principal: AuthenticatedPrincipal = Depends(get_current_device_or_user_principal),
    db: AsyncSession = Depends(get_db_session),
    settings: Settings = Depends(get_app_settings),
    presence: PresenceService = Depends(get_presence_service),
) -> DeviceResponse:
    device = await DeviceService(db, settings).get_device_for_user(principal.user_id, device_id)
    live = await presence.is_device_online(device.id)
    return to_device_response(device, online_override=live)


@router.delete(
    "/{device_id}",
    status_code=status.HTTP_204_NO_CONTENT,
    dependencies=[Depends(enforce_api_rate_limit)],
    summary="Revoke a device and clear its online presence",
)
async def revoke_device(
    device_id: uuid.UUID,
    principal: AuthenticatedPrincipal = Depends(get_current_user_principal),
    db: AsyncSession = Depends(get_db_session),
    settings: Settings = Depends(get_app_settings),
    presence: PresenceService = Depends(get_presence_service),
) -> None:
    device = await DeviceService(db, settings).get_device_for_user(principal.user_id, device_id)
    await DeviceService(db, settings).revoke_device(principal.user_id, device_id)
    await presence.set_device_offline(device.id, device_code=device.device_code)
