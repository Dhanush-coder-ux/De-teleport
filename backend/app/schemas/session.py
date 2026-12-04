from datetime import datetime
import uuid

from pydantic import BaseModel, ConfigDict, Field

from app.models.session import SessionStatus


class SessionCreateRequest(BaseModel):
    model_config = ConfigDict(extra="forbid")

    viewer_device_id: uuid.UUID
    host_device_id: uuid.UUID | None = None
    host_device_code: str | None = Field(default=None, pattern=r"^\d{3}-\d{3}-\d{3}$")


class SessionActionRequest(BaseModel):
    model_config = ConfigDict(extra="forbid")

    device_id: uuid.UUID | None = None
    reason: str | None = Field(default=None, max_length=256)


class SessionResponse(BaseModel):
    id: uuid.UUID
    host_device_id: uuid.UUID
    viewer_device_id: uuid.UUID
    session_status: SessionStatus
    created_at: datetime
    expires_at: datetime | None
    started_at: datetime | None
    ended_at: datetime | None
    ended_reason: str | None
