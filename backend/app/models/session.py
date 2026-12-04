from datetime import datetime
from enum import Enum
import uuid

from sqlalchemy import DateTime, Enum as SqlEnum, ForeignKey, Index, String, Uuid
from sqlalchemy.orm import Mapped, mapped_column

from app.database.base import Base, utc_now


class SessionStatus(str, Enum):
    CREATED = "CREATED"
    INVITED = "INVITED"
    ACCEPTED = "ACCEPTED"
    NEGOTIATING = "NEGOTIATING"
    CONNECTED = "CONNECTED"
    ENDED = "ENDED"
    REJECTED = "REJECTED"
    CANCELLED = "CANCELLED"
    FAILED = "FAILED"
    EXPIRED = "EXPIRED"


class RemoteSession(Base):
    """Persistent audit & coordination record for remote desktop signaling sessions.

    Never stores SDP payloads, ICE credentials, pairing codes, or session secrets.
    """

    __tablename__ = "sessions"
    __table_args__ = (
        Index("ix_sessions_host_status", "host_device_id", "session_status"),
        Index("ix_sessions_viewer_status", "viewer_device_id", "session_status"),
    )

    id: Mapped[uuid.UUID] = mapped_column(Uuid(as_uuid=True), primary_key=True, default=uuid.uuid4)
    host_device_id: Mapped[uuid.UUID] = mapped_column(
        Uuid(as_uuid=True), ForeignKey("devices.id", ondelete="CASCADE"), nullable=False, index=True
    )
    viewer_device_id: Mapped[uuid.UUID] = mapped_column(
        Uuid(as_uuid=True), ForeignKey("devices.id", ondelete="CASCADE"), nullable=False, index=True
    )
    session_status: Mapped[SessionStatus] = mapped_column(
        SqlEnum(SessionStatus, native_enum=False, length=24),
        nullable=False,
        default=SessionStatus.CREATED,
        index=True,
    )
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), nullable=False, default=utc_now)
    expires_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)
    started_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)
    ended_at: Mapped[datetime | None] = mapped_column(DateTime(timezone=True), nullable=True)
    ended_reason: Mapped[str | None] = mapped_column(String(256), nullable=True)
