import json
import logging
from typing import Any

from redis.asyncio import Redis
from redis.exceptions import RedisError

from app.core.config import Settings

logger = logging.getLogger(__name__)


class RedisManager:
    """Manages Redis async pool lifecycle with graceful error isolation."""

    def __init__(self, settings: Settings, client: Any | None = None) -> None:
        self._settings = settings
        self._client: Any = client or Redis.from_url(
            settings.redis_url,
            encoding="utf-8",
            decode_responses=True,
            socket_connect_timeout=2.0,
            socket_timeout=2.0,
        )

    @property
    def client(self) -> Any:
        return self._client

    async def ping(self) -> bool:
        try:
            return bool(await self._client.ping())
        except Exception as exc:
            logger.warning("Redis readiness ping failed: %s", type(exc).__name__)
            return False

    async def set_json(self, key: str, value: dict[str, Any], ttl_seconds: int) -> bool:
        try:
            await self._client.set(key, json.dumps(value), ex=ttl_seconds)
            return True
        except RedisError as exc:
            logger.warning("Redis set_json failed (%s)", type(exc).__name__)
            return False

    async def get_json(self, key: str) -> dict[str, Any] | None:
        try:
            raw = await self._client.get(key)
            if not raw:
                return None
            parsed = json.loads(raw)
            return parsed if isinstance(parsed, dict) else None
        except (RedisError, json.JSONDecodeError) as exc:
            logger.warning("Redis get_json failed (%s)", type(exc).__name__)
            return None

    async def set_value(self, key: str, value: str, ttl_seconds: int, nx: bool = False) -> bool:
        try:
            res = await self._client.set(key, value, ex=ttl_seconds, nx=nx)
            return bool(res)
        except RedisError as exc:
            logger.warning("Redis set_value failed (%s)", type(exc).__name__)
            return False

    async def get_value(self, key: str) -> str | None:
        try:
            raw = await self._client.get(key)
            return str(raw) if raw is not None else None
        except RedisError as exc:
            logger.warning("Redis get_value failed (%s)", type(exc).__name__)
            return None

    async def delete_keys(self, *keys: str) -> None:
        if not keys:
            return
        try:
            await self._client.delete(*keys)
        except RedisError as exc:
            logger.warning("Redis delete_keys failed (%s)", type(exc).__name__)

    async def increment_with_ttl(self, key: str, window_seconds: int) -> int | None:
        try:
            count = int(await self._client.incr(key))
            if count == 1:
                await self._client.expire(key, window_seconds)
            return count
        except RedisError as exc:
            logger.warning("Redis rate-limit increment failed (%s)", type(exc).__name__)
            return None

    async def publish(self, channel: str, message: str) -> int:
        try:
            return int(await self._client.publish(channel, message))
        except RedisError as exc:
            logger.warning("Redis publish failed (%s)", type(exc).__name__)
            return 0

    def create_pubsub(self) -> Any:
        return self._client.pubsub(ignore_subscribe_messages=True)

    async def close(self) -> None:
        close_fn = getattr(self._client, "aclose", None) or getattr(self._client, "close", None)
        if callable(close_fn):
            res = close_fn()
            if hasattr(res, "__await__"):
                await res
