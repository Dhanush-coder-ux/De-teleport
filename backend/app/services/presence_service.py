from datetime import datetime, timezone
import uuid

from app.cache.redis import RedisManager
from app.core.config import Settings


class PresenceService:
    """Tracks live device presence, WebSocket connection metadata, heartbeat timestamps, and replay guards in Redis."""

    def __init__(self, redis: RedisManager, settings: Settings) -> None:
        self._redis = redis
        self._settings = settings

    @staticmethod
    def _device_key(device_id: uuid.UUID) -> str:
        return f"presence:device:{device_id}"

    @staticmethod
    def _code_key(device_code: str) -> str:
        return f"presence:code:{device_code}"

    @staticmethod
    def _ws_key(connection_id: str) -> str:
        return f"ws:connection:{connection_id}"

    @staticmethod
    def _heartbeat_key(device_id: uuid.UUID) -> str:
        return f"heartbeat:device:{device_id}"

    async def set_device_online(
        self,
        device_id: uuid.UUID,
        user_id: uuid.UUID,
        device_code: str,
        connection_id: str,
        client_addr: str = "unknown",
        instance_id: str = "default",
    ) -> None:
        now_iso = datetime.now(timezone.utc).isoformat()
        ttl = self._settings.presence_ttl_seconds
        payload = {
            "device_id": str(device_id),
            "user_id": str(user_id),
            "device_code": device_code,
            "connection_id": connection_id,
            "instance_id": instance_id,
            "status": "online",
            "connected_at": now_iso,
            "last_heartbeat_at": now_iso,
        }
        await self._redis.set_json(self._device_key(device_id), payload, ttl_seconds=ttl)
        await self._redis.set_value(self._code_key(device_code), str(device_id), ttl_seconds=ttl)
        await self._redis.set_value(self._heartbeat_key(device_id), now_iso, ttl_seconds=ttl)
        await self._redis.set_json(
            self._ws_key(connection_id),
            {
                "connection_id": connection_id,
                "device_id": str(device_id),
                "user_id": str(user_id),
                "client_addr": client_addr,
                "connected_at": now_iso,
            },
            ttl_seconds=ttl,
        )

    async def refresh_heartbeat(
        self,
        device_id: uuid.UUID,
        user_id: uuid.UUID,
        device_code: str,
        connection_id: str,
        instance_id: str = "default",
    ) -> str:
        now_iso = datetime.now(timezone.utc).isoformat()
        await self.set_device_online(
            device_id=device_id,
            user_id=user_id,
            device_code=device_code,
            connection_id=connection_id,
            instance_id=instance_id,
        )
        return now_iso

    async def set_device_offline(
        self,
        device_id: uuid.UUID,
        device_code: str | None = None,
        connection_id: str | None = None,
    ) -> None:
        keys = [self._device_key(device_id), self._heartbeat_key(device_id)]
        if device_code:
            keys.append(self._code_key(device_code))
        if connection_id:
            keys.append(self._ws_key(connection_id))
        await self._redis.delete_keys(*keys)

    async def is_device_online(self, device_id: uuid.UUID) -> bool:
        data = await self._redis.get_json(self._device_key(device_id))
        return data is not None and data.get("status") == "online"

    async def get_device_presence(self, device_id: uuid.UUID) -> dict[str, object] | None:
        return await self._redis.get_json(self._device_key(device_id))

    async def claim_event_nonce(self, device_id: uuid.UUID, event_id: str, ttl_seconds: int = 300) -> bool:
        """Prevents replay of sensitive signaling events (e.g., accept/offer) within TTL window."""
        key = f"replay:event:{device_id}:{event_id}"
        return await self._redis.set_value(key, "1", ttl_seconds=ttl_seconds, nx=True)

    async def set_ephemeral_session_state(
        self,
        session_id: uuid.UUID,
        host_device_id: uuid.UUID,
        viewer_device_id: uuid.UUID,
        status: str,
    ) -> None:
        await self._redis.set_json(
            f"session:state:{session_id}",
            {
                "session_id": str(session_id),
                "host_device_id": str(host_device_id),
                "viewer_device_id": str(viewer_device_id),
                "status": status,
                "updated_at": datetime.now(timezone.utc).isoformat(),
            },
            ttl_seconds=self._settings.session_state_ttl_seconds,
        )

    async def clear_ephemeral_session_state(self, session_id: uuid.UUID) -> None:
        await self._redis.delete_keys(f"session:state:{session_id}")
