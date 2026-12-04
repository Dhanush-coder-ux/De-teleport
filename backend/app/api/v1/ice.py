from fastapi import APIRouter, Depends
from sqlalchemy.ext.asyncio import AsyncSession

from app.api.v1.deps import (
    enforce_api_rate_limit,
    get_app_settings,
    get_current_device_or_user_principal,
    get_db_session,
    get_presence_service,
)
from app.core.config import Settings
from app.core.exceptions import AuthorizationError
from app.core.security import AuthenticatedPrincipal
from app.repositories.device_repository import DeviceRepository
from app.schemas.ice import IceServersRequest, IceServersResponse
from app.services.presence_service import PresenceService
from app.services.session_service import SessionService
from app.services.turn_service import TurnCredentialService

router = APIRouter(prefix="/ice-servers", tags=["ICE & TURN"])


@router.post(
    "",
    response_model=IceServersResponse,
    dependencies=[Depends(enforce_api_rate_limit)],
    summary="Issue short-lived HMAC-SHA1 TURN/STUN ICE configuration for an authenticated device/session",
)
async def issue_ice_servers(
    body: IceServersRequest | None = None,
    principal: AuthenticatedPrincipal = Depends(get_current_device_or_user_principal),
    db: AsyncSession = Depends(get_db_session),
    presence: PresenceService = Depends(get_presence_service),
    settings: Settings = Depends(get_app_settings),
) -> IceServersResponse:
    req = body or IceServersRequest()
    acting_device_id = principal.device_id or req.device_id

    if principal.device_id is not None and req.device_id is not None and principal.device_id != req.device_id:
        raise AuthorizationError("DEVICE_FORBIDDEN", "Token device does not match requested device_id.")

    if acting_device_id is not None:
        device = await DeviceRepository(db).get_by_id(acting_device_id)
        if device is None or device.user_id != principal.user_id or device.is_revoked:
            raise AuthorizationError("DEVICE_FORBIDDEN", "Device is unauthorized or revoked.")

    if req.session_id is not None:
        await SessionService(db, presence, settings).get_session_for_user(
            req.session_id,
            caller_user_id=principal.user_id,
            caller_device_id=acting_device_id,
        )

    subject = str(acting_device_id) if acting_device_id is not None else f"user-{principal.user_id}"
    return TurnCredentialService(settings).build_ice_servers_response(
        subject=subject,
        include_tls=req.include_tls,
    )
