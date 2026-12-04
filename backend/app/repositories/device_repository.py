from datetime import datetime, timezone
import uuid

from sqlalchemy import select, update
from sqlalchemy.ext.asyncio import AsyncSession

from app.models.device import Device


class DeviceRepository:
    def __init__(self, db: AsyncSession) -> None:
        self._db = db

    async def get_by_id(self, device_id: uuid.UUID) -> Device | None:
        res = await self._db.execute(select(Device).where(Device.id == device_id))
        return res.scalar_one_or_none()

    async def get_by_code(self, device_code: str) -> Device | None:
        res = await self._db.execute(select(Device).where(Device.device_code == device_code))
        return res.scalar_one_or_none()

    async def get_by_user_and_fingerprint(
        self, user_id: uuid.UUID, fingerprint: str
    ) -> Device | None:
        res = await self._db.execute(
            select(Device).where(
                Device.user_id == user_id,
                Device.device_fingerprint == fingerprint,
            )
        )
        return res.scalar_one_or_none()

    async def list_for_user(self, user_id: uuid.UUID, include_revoked: bool = False) -> list[Device]:
        stmt = select(Device).where(Device.user_id == user_id)
        if not include_revoked:
            stmt = stmt.where(Device.is_revoked.is_(False))
        stmt = stmt.order_by(Device.created_at.desc())
        res = await self._db.execute(stmt)
        return list(res.scalars().all())

    async def create_device(
        self,
        user_id: uuid.UUID,
        device_code: str,
        device_name: str,
        device_fingerprint: str,
        device_secret_hash: str,
        operating_system: str,
    ) -> Device:
        device = Device(
            user_id=user_id,
            device_code=device_code,
            device_name=device_name,
            device_fingerprint=device_fingerprint,
            device_secret_hash=device_secret_hash,
            operating_system=operating_system,
            is_trusted=False,
            is_revoked=False,
            is_online=False,
        )
        self._db.add(device)
        await self._db.flush()
        return device

    async def set_presence(
        self, device_id: uuid.UUID, is_online: bool, last_seen_at: datetime | None = None
    ) -> None:
        seen = last_seen_at or datetime.now(timezone.utc)
        await self._db.execute(
            update(Device)
            .where(Device.id == device_id)
            .values(is_online=is_online, last_seen_at=seen)
        )

    async def revoke_device(self, device_id: uuid.UUID) -> None:
        await self._db.execute(
            update(Device)
            .where(Device.id == device_id)
            .values(is_revoked=True, is_trusted=False, is_online=False)
        )
