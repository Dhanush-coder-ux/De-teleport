import asyncio
from collections import defaultdict
import time
from typing import Any


class FakePubSub:
    """Async Redis PubSub fake backed by shared in-memory channel queues."""

    def __init__(self, broker: "FakeRedisClient") -> None:
        self._broker = broker
        self._channels: set[str] = set()
        self._queue: asyncio.Queue[dict[str, str]] = asyncio.Queue()
        self._loop: asyncio.AbstractEventLoop | None = None

    async def subscribe(self, *channels: str) -> None:
        self._loop = asyncio.get_running_loop()
        for ch in channels:
            self._channels.add(ch)
            self._broker._subscribers[ch].add(self)

    async def get_message(
        self, ignore_subscribe_messages: bool = True, timeout: float = 0.0
    ) -> dict[str, str] | None:
        _ = ignore_subscribe_messages
        try:
            return await asyncio.wait_for(self._queue.get(), timeout=max(0.01, timeout))
        except asyncio.TimeoutError:
            return None

    async def aclose(self) -> None:
        for ch in self._channels:
            self._broker._subscribers[ch].discard(self)
        self._channels.clear()


class FakeRedisClient:
    """In-memory async Redis substitute with TTL expiration and Pub/Sub for fast isolated unit tests."""

    def __init__(self) -> None:
        self._store: dict[str, tuple[str, float | None]] = {}
        self._subscribers: dict[str, set[FakePubSub]] = defaultdict(set)

    def _purge_if_expired(self, key: str) -> None:
        item = self._store.get(key)
        if item is not None and item[1] is not None and time.monotonic() >= item[1]:
            self._store.pop(key, None)

    async def ping(self) -> bool:
        return True

    async def set(
        self, key: str, value: Any, ex: int | None = None, nx: bool = False
    ) -> bool:
        self._purge_if_expired(key)
        if nx and key in self._store:
            return False
        exp = (time.monotonic() + ex) if ex is not None else None
        self._store[key] = (str(value), exp)
        return True

    async def get(self, key: str) -> str | None:
        self._purge_if_expired(key)
        item = self._store.get(key)
        return item[0] if item is not None else None

    async def delete(self, *keys: str) -> int:
        deleted = 0
        for key in keys:
            if key in self._store:
                self._store.pop(key, None)
                deleted += 1
        return deleted

    async def incr(self, key: str) -> int:
        self._purge_if_expired(key)
        item = self._store.get(key)
        current = int(item[0]) if item is not None else 0
        exp = item[1] if item is not None else None
        nxt = current + 1
        self._store[key] = (str(nxt), exp)
        return nxt

    async def expire(self, key: str, seconds: int) -> bool:
        self._purge_if_expired(key)
        item = self._store.get(key)
        if item is None:
            return False
        self._store[key] = (item[0], time.monotonic() + seconds)
        return True

    async def publish(self, channel: str, message: str) -> int:
        subs = list(self._subscribers.get(channel, set()))
        payload = {"type": "message", "channel": channel, "data": message}
        for sub in subs:
            if sub._loop is not None and sub._loop.is_running():
                sub._loop.call_soon_threadsafe(sub._queue.put_nowait, payload)
            else:
                sub._queue.put_nowait(payload)
        return len(subs)

    def pubsub(self, ignore_subscribe_messages: bool = True) -> FakePubSub:
        _ = ignore_subscribe_messages
        return FakePubSub(self)

    async def aclose(self) -> None:
        return None
