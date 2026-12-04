import uuid

from fastapi import APIRouter, Depends, Request, status
from sqlalchemy.ext.asyncio import AsyncSession

from app.api.v1.deps import (
    enforce_api_rate_limit,
    get_app_settings,
    get_current_device_or_user_principal,
    get_db_session,
    get_presence_service,
)
from app.core.config import Settings
from app.core.security import AuthenticatedPrincipal
from app.repositories.device_repository import DeviceRepository
from app.schemas.session import SessionActionRequest, SessionCreateRequest, SessionResponse
from app.schemas.signaling import SignalingEnvelope, SignalingEventType
from app.services.presence_service import PresenceService
from app.services.session_service import SessionService, to_session_response
from app.websocket.manager import ConnectionManager

router = APIRouter(prefix="/sessions", tags=["Sessions"])


@router.post(
    "",
    response_model=SessionResponse,
    status_code=status.HTTP_201_CREATED,
    dependencies=[Depends(enforce_api_rate_limit)],
    summary="Create and send an authenticated session invitation to a host device",
)
async def create_session(
    body: SessionCreateRequest,
    request: Request,
    principal: AuthenticatedPrincipal = Depends(get_current_device_or_user_principal),
    db: AsyncSession = Depends(get_db_session),
    presence: PresenceService = Depends(get_presence_service),
    settings: Settings = Depends(get_app_settings),
) -> SessionResponse:
    service = SessionService(db, presence, settings)
    session = await service.create_session(
        caller_user_id=principal.user_id,
        viewer_device_id=body.viewer_device_id,
        host_device_id=body.host_device_id,
        host_device_code=body.host_device_code,
    )

    viewer = await DeviceRepository(db).get_by_id(session.viewer_device_id)
    manager: ConnectionManager = request.app.state.connection_manager
    await manager.send_to_device(
        session.host_device_id,
        SignalingEnvelope(
            type=SignalingEventType.SESSION_INVITE,
            session_id=session.id,
            payload={
                "session_id": str(session.id),
                "viewer_device_id": str(session.viewer_device_id),
                "viewer_device_code": viewer.device_code if viewer else None,
                "viewer_name": viewer.device_name if viewer else "Remote Viewer",
                "expires_at": session.expires_at.isoformat() if session.expires_at else None,
            },
        ),
    )
    return to_session_response(session)


@router.get(
    "",
    response_model=list[SessionResponse],
    dependencies=[Depends(enforce_api_rate_limit)],
    summary="List recent and active sessions involving the caller's devices",
)
async def list_sessions(
    principal: AuthenticatedPrincipal = Depends(get_current_device_or_user_principal),
    db: AsyncSession = Depends(get_db_session),
    presence: PresenceService = Depends(get_presence_service),
    settings: Settings = Depends(get_app_settings),
) -> list[SessionResponse]:
    sessions = await SessionService(db, presence, settings).list_sessions_for_user(principal.user_id)
    return [to_session_response(s) for s in sessions]


@router.get(
    "/{session_id}",
    response_model=SessionResponse,
    dependencies=[Depends(enforce_api_rate_limit)],
    summary="Retrieve details for a session owned by a participating device",
)
async def get_session(
    session_id: uuid.UUID,
    principal: AuthenticatedPrincipal = Depends(get_current_device_or_user_principal),
    db: AsyncSession = Depends(get_db_session),
    presence: PresenceService = Depends(get_presence_service),
    settings: Settings = Depends(get_app_settings),
) -> SessionResponse:
    session = await SessionService(db, presence, settings).get_session_for_user(
        session_id, principal.user_id, caller_device_id=principal.device_id
    )
    return to_session_response(session)


@router.post(
    "/{session_id}/accept",
    response_model=SessionResponse,
    dependencies=[Depends(enforce_api_rate_limit)],
    summary="Explicit host acceptance required before WebRTC negotiation",
)
async def accept_session(
    session_id: uuid.UUID,
    request: Request,
    body: SessionActionRequest | None = None,
    principal: AuthenticatedPrincipal = Depends(get_current_device_or_user_principal),
    db: AsyncSession = Depends(get_db_session),
    presence: PresenceService = Depends(get_presence_service),
    settings: Settings = Depends(get_app_settings),
) -> SessionResponse:
    acting_device_id = principal.device_id or (body.device_id if body else None)
    session = await SessionService(db, presence, settings).accept_session(
        session_id, principal.user_id, caller_device_id=acting_device_id
    )
    host = await DeviceRepository(db).get_by_id(session.host_device_id)
    manager: ConnectionManager = request.app.state.connection_manager
    await manager.send_to_device(
        session.viewer_device_id,
        SignalingEnvelope(
            type=SignalingEventType.SESSION_ACCEPT,
            session_id=session.id,
            payload={
                "session_id": str(session.id),
                "host_device_id": str(session.host_device_id),
                "host_name": host.device_name if host else "Remote Host",
                "status": session.session_status.value,
            },
        ),
    )
    return to_session_response(session)


@router.post(
    "/{session_id}/reject",
    response_model=SessionResponse,
    dependencies=[Depends(enforce_api_rate_limit)],
    summary="Explicit host rejection of an incoming session request",
)
async def reject_session(
    session_id: uuid.UUID,
    request: Request,
    body: SessionActionRequest | None = None,
    principal: AuthenticatedPrincipal = Depends(get_current_device_or_user_principal),
    db: AsyncSession = Depends(get_db_session),
    presence: PresenceService = Depends(get_presence_service),
    settings: Settings = Depends(get_app_settings),
) -> SessionResponse:
    acting_device_id = principal.device_id or (body.device_id if body else None)
    reason = body.reason if body else None
    session = await SessionService(db, presence, settings).reject_session(
        session_id, principal.user_id, caller_device_id=acting_device_id, reason=reason
    )
    manager: ConnectionManager = request.app.state.connection_manager
    await manager.send_to_device(
        session.viewer_device_id,
        SignalingEnvelope(
            type=SignalingEventType.SESSION_REJECT,
            session_id=session.id,
            payload={"reason": session.ended_reason or "Rejected by host."},
        ),
    )
    return to_session_response(session)


@router.post(
    "/{session_id}/end",
    response_model=SessionResponse,
    dependencies=[Depends(enforce_api_rate_limit)],
    summary="Terminate or cancel a session and notify both participants",
)
async def end_session(
    session_id: uuid.UUID,
    request: Request,
    body: SessionActionRequest | None = None,
    principal: AuthenticatedPrincipal = Depends(get_current_device_or_user_principal),
    db: AsyncSession = Depends(get_db_session),
    presence: PresenceService = Depends(get_presence_service),
    settings: Settings = Depends(get_app_settings),
) -> SessionResponse:
    acting_device_id = principal.device_id or (body.device_id if body else None)
    reason = body.reason if body else None
    session = await SessionService(db, presence, settings).end_session(
        session_id, principal.user_id, caller_device_id=acting_device_id, reason=reason
    )
    manager: ConnectionManager = request.app.state.connection_manager
    envelope = SignalingEnvelope(
        type=SignalingEventType.SESSION_END,
        session_id=session.id,
        payload={
            "reason": session.ended_reason or "Session ended.",
            "status": session.session_status.value,
        },
    )
    await manager.send_to_device(session.host_device_id, envelope)
    await manager.send_to_device(session.viewer_device_id, envelope)
    return to_session_response(session)
