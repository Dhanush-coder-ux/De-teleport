from datetime import datetime
import uuid

from pydantic import BaseModel, ConfigDict, Field


class IceServersRequest(BaseModel):
    model_config = ConfigDict(extra="forbid")

    device_id: uuid.UUID | None = None
    session_id: uuid.UUID | None = None
    include_tls: bool = True


class IceServerEntry(BaseModel):
    urls: list[str]
    username: str | None = None
    credential: str | None = None


class IceServersResponse(BaseModel):
    ice_servers: list[IceServerEntry]
    ttl_seconds: int = Field(ge=30)
    expires_at: datetime
    realm: str
    turn_enabled: bool
