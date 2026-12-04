from datetime import datetime
import uuid

from pydantic import BaseModel, ConfigDict, Field


class DeviceRegisterRequest(BaseModel):
    model_config = ConfigDict(extra="forbid")

    device_name: str = Field(min_length=1, max_length=128)
    device_fingerprint: str = Field(min_length=8, max_length=128)
    operating_system: str = Field(min_length=2, max_length=64)
    preferred_device_code: str | None = Field(default=None, pattern=r"^\d{3}-\d{3}-\d{3}$")


class DeviceResponse(BaseModel):
    id: uuid.UUID
    user_id: uuid.UUID
    device_code: str
    device_name: str
    device_fingerprint: str
    operating_system: str
    is_trusted: bool
    is_revoked: bool
    is_online: bool
    last_seen_at: datetime | None
    created_at: datetime


class DeviceRegistrationResponse(BaseModel):
    """Returns per-device secret ONCE upon registration or secret rotation."""

    device: DeviceResponse
    device_secret: str


class DeviceTokenRequest(BaseModel):
    model_config = ConfigDict(extra="forbid")

    device_id: uuid.UUID
    device_secret: str = Field(min_length=16, max_length=256)


class DeviceTokenResponse(BaseModel):
    device_token: str
    token_type: str = "Bearer"
    expires_in: int
    device: DeviceResponse
