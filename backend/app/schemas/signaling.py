from datetime import datetime, timezone
from enum import Enum
from typing import Any
import uuid

from pydantic import BaseModel, ConfigDict, Field


class SignalingEventType(str, Enum):
    DEVICE_REGISTER = "device.register"
    DEVICE_PRESENCE = "device.presence"
    SESSION_CREATE = "session.create"
    SESSION_INVITE = "session.invite"
    SESSION_ACCEPT = "session.accept"
    SESSION_REJECT = "session.reject"
    SESSION_CANCEL = "session.cancel"
    SESSION_END = "session.end"
    WEBRTC_OFFER = "webrtc.offer"
    WEBRTC_ANSWER = "webrtc.answer"
    WEBRTC_ICE_CANDIDATE = "webrtc.ice_candidate"
    SESSION_ERROR = "session.error"
    HEARTBEAT_PING = "heartbeat.ping"
    HEARTBEAT_PONG = "heartbeat.pong"


class SignalingEnvelope(BaseModel):
    """Strict WebSocket signaling envelope. Rejects arbitrary extra fields or media payloads."""

    model_config = ConfigDict(extra="forbid")

    event_id: str = Field(default_factory=lambda: str(uuid.uuid4()), min_length=8, max_length=64)
    type: SignalingEventType
    session_id: uuid.UUID | None = None
    timestamp: datetime = Field(default_factory=lambda: datetime.now(timezone.utc))
    payload: dict[str, Any] = Field(default_factory=dict)


class DeviceRegisterPayload(BaseModel):
    model_config = ConfigDict(extra="forbid")

    device_name: str | None = Field(default=None, max_length=128)
    operating_system: str | None = Field(default=None, max_length=64)


class DevicePresencePayload(BaseModel):
    model_config = ConfigDict(extra="forbid")

    status: str = Field(default="online", pattern=r"^(online|away)$")


class SessionCreatePayload(BaseModel):
    model_config = ConfigDict(extra="forbid")

    target_device_id: uuid.UUID | None = None
    target_device_code: str | None = Field(default=None, pattern=r"^\d{3}-\d{3}-\d{3}$")


class SessionReasonPayload(BaseModel):
    model_config = ConfigDict(extra="forbid")

    reason: str | None = Field(default=None, max_length=256)


class WebRtcSdpPayload(BaseModel):
    model_config = ConfigDict(extra="forbid")

    sdp: str = Field(min_length=8, max_length=32768)
    sdp_type: str = Field(pattern=r"^(offer|answer)$")


class WebRtcIcePayload(BaseModel):
    model_config = ConfigDict(extra="forbid")

    candidate: str = Field(min_length=4, max_length=4096)
    sdp_mid: str = Field(default="0", max_length=64)
    sdp_mline_index: int = Field(default=0, ge=0, le=32)


class HeartbeatPayload(BaseModel):
    model_config = ConfigDict(extra="forbid")

    client_time: datetime | None = None
    server_time: datetime | None = None
