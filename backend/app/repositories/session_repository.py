from datetime import datetime, timezone
import uuid

from sqlalchemy import or_, select, update
from sqlalchemy.ext.asyncio import AsyncSession

from app.models.session import RemoteSession, SessionStatus


ACTIVE_SESSION_STATUSES = (
    SessionStatus.CREATED,
    SessionStatus.INVITED,
    SessionStatus.ACCEPTED,
    SessionStatus.NEGOTIATING,
    SessionStatus.CONNECTED,
)


class SessionRepository:
    def __init__(self, db: AsyncSession) -> None:
        self._db = db

    async def get_by_id(self, session_id: uuid.UUID) -> RemoteSession | None:
        res = await self._db.execute(select(RemoteSession).where(RemoteSession.id == session_id))
        return res.scalar_one_or_none()

    async def get_active_between_devices(
        self, host_device_id: uuid.UUID, viewer_device_id: uuid.UUID
    ) -> RemoteSession | None:
        res = await self._db.execute(
            select(RemoteSession).where(
                RemoteSession.host_device_id == host_device_id,
                RemoteSession.viewer_device_id == viewer_device_id,
                RemoteSession.session_status.in_(ACTIVE_SESSION_STATUSES),
            )
        )
        return res.scalar_one_or_none()

    async def list_for_device_ids(
        self, device_ids: list[uuid.UUID], limit: int = 50
    ) -> list[RemoteSession]:
        if not device_ids:
            return []
        res = await self._db.execute(
            select(RemoteSession)
            .where(
                or_(
                    RemoteSession.host_device_id.in_(device_ids),
                    RemoteSession.viewer_device_id.in_(device_ids),
                )
            )
            .order_by(RemoteSession.created_at.desc())
            .limit(limit)
        )
        return list(res.scalars().all())

    async def create_session(
        self,
        host_device_id: uuid.UUID,
        viewer_device_id: uuid.UUID,
        status: SessionStatus = SessionStatus.CREATED,
        expires_at: datetime | None = None,
    ) -> RemoteSession:
        session = RemoteSession(
            host_device_id=host_device_id,
            viewer_device_id=viewer_device_id,
            session_status=status,
            expires_at=expires_at,
        )
        self._db.add(session)
        await self._db.flush()
        return session

    async def expire_stale_sessions(self, now: datetime | None = None) -> int:
        current = now or datetime.now(timezone.utc)
        res = await self._db.execute(
            update(RemoteSession)
            .where(
                RemoteSession.session_status.in_((SessionStatus.CREATED, SessionStatus.INVITED)),
                RemoteSession.expires_at.is_not(None),
                RemoteSession.expires_at < current,
            )
            .values(
                session_status=SessionStatus.EXPIRED,
                ended_at=current,
                ended_reason="Session invitation expired.",
            )
        )
        return int(res.rowcount or 0)
