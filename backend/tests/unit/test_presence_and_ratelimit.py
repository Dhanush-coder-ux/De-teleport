import uuid

import pytest

from app.cache.redis import RedisManager
from app.core.config import Settings
from app.core.exceptions import RateLimitExceededError
from app.middleware.rate_limit import RateLimiter
from app.services.presence_service import PresenceService
from tests.fakes import FakeRedisClient


@pytest.mark.asyncio
async def test_presence_online_heartbeat_and_offline_cleanup() -> None:
    settings = Settings(
        app_env="test",
        presence_ttl_seconds=20,
        jwt_secret_key="unit-test-secret-key-at-least-32-chars-long-0001",
    )
    redis = RedisManager(settings, client=FakeRedisClient())
    presence = PresenceService(redis, settings)

    did = uuid.uuid4()
    uid = uuid.uuid4()
    await presence.set_device_online(did, uid, "482-910-374", "conn-1", "127.0.0.1")
    assert await presence.is_device_online(did)

    # Replay guard prevents reusing the same event ID twice
    assert await presence.claim_event_nonce(did, "evt-001") is True
    assert await presence.claim_event_nonce(did, "evt-001") is False

    await presence.set_device_offline(did, "482-910-374", "conn-1")
    assert not await presence.is_device_online(did)


@pytest.mark.asyncio
async def test_rate_limiter_blocks_after_threshold() -> None:
    settings = Settings(
        app_env="test",
        jwt_secret_key="unit-test-secret-key-at-least-32-chars-long-0001",
    )
    redis = RedisManager(settings, client=FakeRedisClient())
    limiter = RateLimiter(redis)

    for _ in range(5):
        await limiter.check_limit("auth", "10.0.0.5", max_requests=5, window_seconds=60)

    with pytest.raises(RateLimitExceededError):
        await limiter.check_limit("auth", "10.0.0.5", max_requests=5, window_seconds=60)
