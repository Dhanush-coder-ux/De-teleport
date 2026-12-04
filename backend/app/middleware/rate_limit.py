from collections import defaultdict, deque
import time

from fastapi import Request

from app.cache.redis import RedisManager
from app.core.exceptions import RateLimitExceededError


class RateLimiter:
    """Distributed Redis fixed-window limiter with deterministic local fallback if Redis degrades."""

    def __init__(self, redis: RedisManager) -> None:
        self._redis = redis
        self._local_windows: dict[str, deque[float]] = defaultdict(deque)

    async def check_limit(
        self, bucket: str, subject: str, max_requests: int, window_seconds: int
    ) -> None:
        key = f"ratelimit:{bucket}:{subject}"
        redis_count = await self._redis.increment_with_ttl(key, window_seconds)
        if redis_count is not None:
            if redis_count > max_requests:
                raise RateLimitExceededError()
            return

        now = time.monotonic()
        dq = self._local_windows[key]
        cutoff = now - window_seconds
        while dq and dq[0] <= cutoff:
            dq.popleft()
        if len(dq) >= max_requests:
            raise RateLimitExceededError()
        dq.append(now)


def extract_client_ip(request: Request) -> str:
    forwarded = request.headers.get("X-Forwarded-For")
    if forwarded:
        return forwarded.split(",")[0].strip()[:64]
    if request.client and request.client.host:
        return request.client.host[:64]
    return "unknown"
