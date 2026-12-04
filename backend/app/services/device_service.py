from datetime import datetime, timezone
import logging
import uuid

from sqlalchemy.ext.asyncio import AsyncSession

from app.core.config import Settings
from app.core.exceptions import AuthenticationError, AuthorizationError, ConflictError, NotFoundError
from app.core.security import (
    create_device_token,
    generate_device_code,
    generate_opaque_token,
    hash_secret,
    verify_secret,
)
from app.models.device import Device
from app.repositories.device_repository import DeviceRepository
from app.schemas.device import (
    DeviceRegisterRequest,
    DeviceRegistrationResponse,
    DeviceResponse,
    DeviceTokenResponse,
)

logger = logging.getLogger(__name__)


def to_device_response(device: Device, online_override: bool | None = None) -> DeviceResponse:
    return DeviceResponse(
        id=device.id,
        user_id=device.user_id,
        device_code=device.device_code,
        device_name=device.device_name,
        device_fingerprint=device.device_fingerprint,
        operating_system=device.operating_system,
        is_trusted=device.is_trusted,
        is_revoked=device.is_revoked,
        is_online=device.is_online if online_override is None else online_override,
        last_seen_at=device.last_seen_at,
        created_at=device.created_at,
    )


class DeviceService:
    """Manages device registration, separate device credential auth, and device revocation."""

    def __init__(self, db: AsyncSession, settings: Settings) -> None:
        self._db = db
        self._settings = settings
        self._devices = DeviceRepository(db)

    async def register_device(
        self, user_id: uuid.UUID, req: DeviceRegisterRequest
    ) -> DeviceRegistrationResponse:
        existing = await self._devices.get_by_user_and_fingerprint(user_id, req.device_fingerprint)
        raw_secret = generate_opaque_token(36)
        secret_hash = hash_secret(raw_secret)

        if existing is not None:
            if existing.is_revoked:
                raise ConflictError(
                    "DEVICE_REVOKED",
                    "This device identity was previously revoked and must be re-registered with a new identity.",
                )
            # Re-issuing secret rotates credential; never auto-elevate trust state
            existing.device_name = req.device_name.strip()
            existing.operating_system = req.operating_system.strip()
            existing.device_secret_hash = secret_hash
            existing.last_seen_at = datetime.now(timezone.utc)
            await self._db.commit()
            await self._db.refresh(existing)
            logger.info("Rotated credential for device %s belonging to user %s", existing.id, user_id)
            return DeviceRegistrationResponse(device=to_device_response(existing), device_secret=raw_secret)

        code = req.preferred_device_code or await self._allocate_unique_code()
        if req.preferred_device_code:
            taken = await self._devices.get_by_code(code)
            if taken is not None:
                code = await self._allocate_unique_code()

        device = await self._devices.create_device(
            user_id=user_id,
            device_code=code,
            device_name=req.device_name.strip(),
            device_fingerprint=req.device_fingerprint.strip(),
            device_secret_hash=secret_hash,
            operating_system=req.operating_system.strip(),
        )
        await self._db.commit()
        await self._db.refresh(device)
        logger.info("Registered untrusted device %s (%s) for user %s", device.id, device.device_code, user_id)
        return DeviceRegistrationResponse(device=to_device_response(device), device_secret=raw_secret)

    async def authenticate_device(self, device_id: uuid.UUID, device_secret: str) -> DeviceTokenResponse:
        device = await self._devices.get_by_id(device_id)
        if device is None or not verify_secret(device_secret, device.device_secret_hash):
            raise AuthenticationError("DEVICE_AUTH_INVALID", "Invalid device credentials.")
        if device.is_revoked:
            raise AuthenticationError("DEVICE_REVOKED", "This device has been revoked.")

        device.last_seen_at = datetime.now(timezone.utc)
        await self._db.commit()

        token, expires_in = create_device_token(device.user_id, device.id, self._settings)
        logger.info("Issued device token for device %s", device.id)
        return DeviceTokenResponse(
            device_token=token,
            expires_in=expires_in,
            device=to_device_response(device),
        )

    async def list_devices(self, user_id: uuid.UUID) -> list[DeviceResponse]:
        devices = await self._devices.list_for_user(user_id, include_revoked=False)
        return [to_device_response(d) for d in devices]

    async def get_device_for_user(self, user_id: uuid.UUID, device_id: uuid.UUID) -> Device:
        device = await self._devices.get_by_id(device_id)
        if device is None:
            raise NotFoundError("DEVICE_NOT_FOUND", "Device was not found.")
        if device.user_id != user_id:
            raise AuthorizationError("DEVICE_FORBIDDEN", "You do not own this device.")
        if device.is_revoked:
            raise NotFoundError("DEVICE_REVOKED", "This device has been revoked.")
        return device

    async def revoke_device(self, user_id: uuid.UUID, device_id: uuid.UUID) -> None:
        device = await self.get_device_for_user(user_id, device_id)
        await self._devices.revoke_device(device.id)
        await self._db.commit()
        logger.info("Revoked device %s for user %s", device.id, user_id)

    async def _allocate_unique_code(self) -> str:
        for _ in range(10):
            candidate = generate_device_code()
            if await self._devices.get_by_code(candidate) is None:
                return candidate
        raise ConflictError("DEVICE_CODE_EXHAUSTED", "Unable to allocate unique device code.")
