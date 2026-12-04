from datetime import datetime, timedelta, timezone
import logging
import uuid

from sqlalchemy.ext.asyncio import AsyncSession

from app.core.config import Settings
from app.core.exceptions import (
    AppError,
    AuthorizationError,
    ConflictError,
    NotFoundError,
)
from app.models.device import Device
from app.models.session import RemoteSession, SessionStatus
from app.repositories.device_repository import DeviceRepository
from app.repositories.session_repository import SessionRepository
from app.schemas.session import SessionResponse
from app.services.presence_service import PresenceService

logger = logging.getLogger(__name__)

VALID_SESSION_TRANSITIONS: dict[SessionStatus, set[SessionStatus]] = {
    SessionStatus.CREATED: {
        SessionStatus.INVITED,
        SessionStatus.ACCEPTED,
        SessionStatus.REJECTED,
        SessionStatus.CANCELLED,
        SessionStatus.FAILED,
        SessionStatus.EXPIRED,
    },
    SessionStatus.INVITED: {
        SessionStatus.ACCEPTED,
        SessionStatus.REJECTED,
        SessionStatus.CANCELLED,
        SessionStatus.FAILED,
        SessionStatus.EXPIRED,
    },
    SessionStatus.ACCEPTED: {
        SessionStatus.NEGOTIATING,
        SessionStatus.CONNECTED,
        SessionStatus.ENDED,
        SessionStatus.CANCELLED,
        SessionStatus.FAILED,
        SessionStatus.EXPIRED,
    },
    SessionStatus.NEGOTIATING: {
        SessionStatus.CONNECTED,
        SessionStatus.ENDED,
        SessionStatus.FAILED,
    },
    SessionStatus.CONNECTED: {
        SessionStatus.ENDED,
        SessionStatus.FAILED,
    },
    SessionStatus.ENDED: set(),
    SessionStatus.REJECTED: set(),
    SessionStatus.CANCELLED: set(),
    SessionStatus.FAILED: set(),
    SessionStatus.EXPIRED: set(),
}


def to_session_response(session: RemoteSession) -> SessionResponse:
    return SessionResponse(
        id=session.id,
        host_device_id=session.host_device_id,
        viewer_device_id=session.viewer_device_id,
        session_status=session.session_status,
        created_at=session.created_at,
        expires_at=session.expires_at,
        started_at=session.started_at,
        ended_at=session.ended_at,
        ended_reason=session.ended_reason,
    )


def _as_utc(dt: datetime | None) -> datetime | None:
    if dt is None:
        return None
    return dt if dt.tzinfo is not None else dt.replace(tzinfo=timezone.utc)


class SessionService:
    """Enforces session lifecycle state machine, participant authorization, and mandatory host approval."""

    def __init__(
        self, db: AsyncSession, presence: PresenceService, settings: Settings
    ) -> None:
        self._db = db
        self._presence = presence
        self._settings = settings
        self._sessions = SessionRepository(db)
        self._devices = DeviceRepository(db)

    async def create_session(
        self,
        caller_user_id: uuid.UUID,
        viewer_device_id: uuid.UUID,
        host_device_id: uuid.UUID | None = None,
        host_device_code: str | None = None,
        initial_status: SessionStatus = SessionStatus.INVITED,
    ) -> RemoteSession:
        viewer = await self._devices.get_by_id(viewer_device_id)
        if viewer is None or viewer.is_revoked:
            raise NotFoundError("VIEWER_DEVICE_NOT_FOUND", "Viewer device not found or revoked.")
        if viewer.user_id != caller_user_id:
            raise AuthorizationError("VIEWER_FORBIDDEN", "Caller does not own the viewer device.")

        host: Device | None = None
        if host_device_id is not None:
            host = await self._devices.get_by_id(host_device_id)
        elif host_device_code is not None:
            host = await self._devices.get_by_code(host_device_code)
        else:
            raise AppError("HOST_TARGET_REQUIRED", "Specify host_device_id or host_device_code.")

        if host is None or host.is_revoked:
            raise NotFoundError("HOST_DEVICE_NOT_FOUND", "Target host device not found or revoked.")

        if host.id == viewer.id:
            raise AppError("SELF_SESSION_FORBIDDEN", "Host and viewer devices must be distinct.")

        # Expire overdue invites before duplicate detection
        await self._sessions.expire_stale_sessions()

        existing = await self._sessions.get_active_between_devices(host.id, viewer.id)
        if existing is not None:
            raise ConflictError(
                "SESSION_ALREADY_ACTIVE",
                "An active or pending session already exists between these devices.",
            )

        now = datetime.now(timezone.utc)
        expires_at = now + timedelta(seconds=self._settings.session_invite_ttl_seconds)
        session = await self._sessions.create_session(
            host_device_id=host.id,
            viewer_device_id=viewer.id,
            status=initial_status,
            expires_at=expires_at,
        )
        await self._db.commit()
        await self._db.refresh(session)
        await self._presence.set_ephemeral_session_state(
            session.id, host.id, viewer.id, session.session_status.value
        )
        logger.info(
            "Created session %s (host=%s, viewer=%s, status=%s)",
            session.id,
            host.id,
            viewer.id,
            session.session_status.value,
        )
        return session

    async def get_session_for_user(
        self,
        session_id: uuid.UUID,
        caller_user_id: uuid.UUID,
        caller_device_id: uuid.UUID | None = None,
    ) -> RemoteSession:
        session = await self._sessions.get_by_id(session_id)
        if session is None:
            raise NotFoundError("SESSION_NOT_FOUND", "Session was not found.")
        await self._ensure_participant(session, caller_user_id, caller_device_id)
        return session

    async def list_sessions_for_user(self, caller_user_id: uuid.UUID) -> list[RemoteSession]:
        devices = await self._devices.list_for_user(caller_user_id, include_revoked=True)
        device_ids = [d.id for d in devices]
        return await self._sessions.list_for_device_ids(device_ids)

    async def invite_session(
        self,
        session_id: uuid.UUID,
        caller_user_id: uuid.UUID,
        caller_device_id: uuid.UUID | None = None,
    ) -> RemoteSession:
        session = await self.get_session_for_user(session_id, caller_user_id, caller_device_id)
        if caller_device_id is not None and caller_device_id != session.viewer_device_id:
            raise AuthorizationError("ONLY_VIEWER_CAN_INVITE", "Only the viewer device may send an invite.")
        self._assert_transition(session.session_status, SessionStatus.INVITED)
        session.session_status = SessionStatus.INVITED
        session.expires_at = datetime.now(timezone.utc) + timedelta(
            seconds=self._settings.session_invite_ttl_seconds
        )
        await self._db.commit()
        await self._presence.set_ephemeral_session_state(
            session.id, session.host_device_id, session.viewer_device_id, session.session_status.value
        )
        return session

    async def accept_session(
        self,
        session_id: uuid.UUID,
        caller_user_id: uuid.UUID,
        caller_device_id: uuid.UUID | None = None,
    ) -> RemoteSession:
        session = await self.get_session_for_user(session_id, caller_user_id, caller_device_id)
        await self._ensure_host_role(session, caller_user_id, caller_device_id)

        now = datetime.now(timezone.utc)
        exp = _as_utc(session.expires_at)
        if exp is not None and exp <= now and session.session_status in (
            SessionStatus.CREATED,
            SessionStatus.INVITED,
        ):
            session.session_status = SessionStatus.EXPIRED
            session.ended_at = now
            session.ended_reason = "Session invitation expired before acceptance."
            await self._db.commit()
            await self._presence.clear_ephemeral_session_state(session.id)
            raise ConflictError("SESSION_EXPIRED", "Session invitation has expired.")

        self._assert_transition(session.session_status, SessionStatus.ACCEPTED)
        session.session_status = SessionStatus.ACCEPTED
        session.started_at = now
        session.expires_at = None
        await self._db.commit()
        await self._presence.set_ephemeral_session_state(
            session.id, session.host_device_id, session.viewer_device_id, session.session_status.value
        )
        logger.info("Host explicitly accepted session %s", session.id)
        return session

    async def reject_session(
        self,
        session_id: uuid.UUID,
        caller_user_id: uuid.UUID,
        caller_device_id: uuid.UUID | None = None,
        reason: str | None = None,
    ) -> RemoteSession:
        session = await self.get_session_for_user(session_id, caller_user_id, caller_device_id)
        await self._ensure_host_role(session, caller_user_id, caller_device_id)
        self._assert_transition(session.session_status, SessionStatus.REJECTED)

        session.session_status = SessionStatus.REJECTED
        session.ended_at = datetime.now(timezone.utc)
        session.ended_reason = (reason or "Rejected by host.").strip()[:256]
        await self._db.commit()
        await self._presence.clear_ephemeral_session_state(session.id)
        logger.info("Host rejected session %s", session.id)
        return session

    async def cancel_session(
        self,
        session_id: uuid.UUID,
        caller_user_id: uuid.UUID,
        caller_device_id: uuid.UUID | None = None,
        reason: str | None = None,
    ) -> RemoteSession:
        session = await self.get_session_for_user(session_id, caller_user_id, caller_device_id)
        self._assert_transition(session.session_status, SessionStatus.CANCELLED)

        session.session_status = SessionStatus.CANCELLED
        session.ended_at = datetime.now(timezone.utc)
        session.ended_reason = (reason or "Cancelled prior to active streaming.").strip()[:256]
        await self._db.commit()
        await self._presence.clear_ephemeral_session_state(session.id)
        return session

    async def end_session(
        self,
        session_id: uuid.UUID,
        caller_user_id: uuid.UUID,
        caller_device_id: uuid.UUID | None = None,
        reason: str | None = None,
    ) -> RemoteSession:
        session = await self.get_session_for_user(session_id, caller_user_id, caller_device_id)
        if session.session_status in (SessionStatus.CREATED, SessionStatus.INVITED):
            return await self.cancel_session(session_id, caller_user_id, caller_device_id, reason)

        self._assert_transition(session.session_status, SessionStatus.ENDED)
        session.session_status = SessionStatus.ENDED
        session.ended_at = datetime.now(timezone.utc)
        session.ended_reason = (reason or "Ended by participant.").strip()[:256]
        await self._db.commit()
        await self._presence.clear_ephemeral_session_state(session.id)
        logger.info("Ended session %s", session.id)
        return session

    async def mark_negotiating(self, session: RemoteSession) -> RemoteSession:
        if session.session_status == SessionStatus.ACCEPTED:
            session.session_status = SessionStatus.NEGOTIATING
            await self._db.commit()
            await self._presence.set_ephemeral_session_state(
                session.id, session.host_device_id, session.viewer_device_id, session.session_status.value
            )
        return session

    async def end_sessions_for_disconnected_device(
        self, device_id: uuid.UUID, reason: str = "Peer signaling connection dropped."
    ) -> list[RemoteSession]:
        sessions = await self._sessions.list_for_device_ids([device_id], limit=100)
        ended: list[RemoteSession] = []
        now = datetime.now(timezone.utc)
        for s in sessions:
            if s.session_status in (
                SessionStatus.CREATED,
                SessionStatus.INVITED,
                SessionStatus.ACCEPTED,
                SessionStatus.NEGOTIATING,
                SessionStatus.CONNECTED,
            ):
                s.session_status = (
                    SessionStatus.FAILED
                    if s.session_status in (SessionStatus.ACCEPTED, SessionStatus.NEGOTIATING, SessionStatus.CONNECTED)
                    else SessionStatus.CANCELLED
                )
                s.ended_at = now
                s.ended_reason = reason[:256]
                await self._presence.clear_ephemeral_session_state(s.id)
                ended.append(s)
        if ended:
            await self._db.commit()
        return ended

    async def _ensure_participant(
        self,
        session: RemoteSession,
        caller_user_id: uuid.UUID,
        caller_device_id: uuid.UUID | None,
    ) -> None:
        if caller_device_id is not None:
            if caller_device_id not in (session.host_device_id, session.viewer_device_id):
                raise AuthorizationError(
                    "SESSION_FORBIDDEN", "Device is not a participant in this session."
                )
            device = await self._devices.get_by_id(caller_device_id)
            if device is None or device.user_id != caller_user_id or device.is_revoked:
                raise AuthorizationError("DEVICE_FORBIDDEN", "Caller device is unauthorized or revoked.")
            return

        host = await self._devices.get_by_id(session.host_device_id)
        viewer = await self._devices.get_by_id(session.viewer_device_id)
        if not (
            (host is not None and host.user_id == caller_user_id)
            or (viewer is not None and viewer.user_id == caller_user_id)
        ):
            raise AuthorizationError("SESSION_FORBIDDEN", "User does not participate in this session.")

    async def _ensure_host_role(
        self,
        session: RemoteSession,
        caller_user_id: uuid.UUID,
        caller_device_id: uuid.UUID | None,
    ) -> None:
        if caller_device_id is not None:
            if caller_device_id != session.host_device_id:
                raise AuthorizationError(
                    "HOST_APPROVAL_REQUIRED",
                    "Only the host device can accept or reject this session.",
                )
            return

        host = await self._devices.get_by_id(session.host_device_id)
        if host is None or host.user_id != caller_user_id:
            raise AuthorizationError(
                "HOST_APPROVAL_REQUIRED",
                "Only the host device owner can accept or reject this session.",
            )

    @staticmethod
    def _assert_transition(current: SessionStatus, target: SessionStatus) -> None:
        if target not in VALID_SESSION_TRANSITIONS.get(current, set()):
            raise ConflictError(
                "INVALID_SESSION_TRANSITION",
                f"Cannot transition session from {current.value} to {target.value}.",
            )
