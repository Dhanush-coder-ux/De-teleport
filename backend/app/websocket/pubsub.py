import asyncio
from collections import deque
from collections.abc import Awaitable, Callable
from datetime import datetime, timezone
import hashlib
import hmac
import json
import logging
import uuid

from pydantic import BaseModel, ConfigDict, ValidationError

from app.cache.redis import RedisManager
from app.core.config import Settings
from app.schemas.signaling import SignalingEnvelope

logger = logging.getLogger(__name__)


class PubSubRoutingPacket(BaseModel):
    """Signed cross-instance signaling routing wrapper transmitted via Redis Pub/Sub."""

    model_config = ConfigDict(extra="forbid")

    routing_id: str
    origin_instance_id: str
    target_instance_id: str
    target_device_id: uuid.UUID
    target_user_id: uuid.UUID
    sent_at: datetime
    envelope: SignalingEnvelope
    sig: str

    def canonical_payload(self) -> str:
        data = {
            "routing_id": self.routing_id,
            "origin_instance_id": self.origin_instance_id,
            "target_instance_id": self.target_instance_id,
            "target_device_id": str(self.target_device_id),
            "target_user_id": str(self.target_user_id),
            "sent_at": self.sent_at.isoformat(),
            "envelope": self.envelope.model_dump(mode="json"),
        }
        return json.dumps(data, sort_keys=True, separators=(",", ":"))


def sign_routing_packet(
    origin_instance_id: str,
    target_instance_id: str,
    target_device_id: uuid.UUID,
    target_user_id: uuid.UUID,
    envelope: SignalingEnvelope,
    signing_key: str,
) -> PubSubRoutingPacket:
    packet = PubSubRoutingPacket(
        routing_id=str(uuid.uuid4()),
        origin_instance_id=origin_instance_id,
        target_instance_id=target_instance_id,
        target_device_id=target_device_id,
        target_user_id=target_user_id,
        sent_at=datetime.now(timezone.utc),
        envelope=envelope,
        sig="",
    )
    digest = hmac.new(
        signing_key.encode("utf-8"),
        packet.canonical_payload().encode("utf-8"),
        hashlib.sha256,
    ).hexdigest()
    return packet.model_copy(update={"sig": digest})


def verify_routing_packet(packet: PubSubRoutingPacket, signing_key: str) -> bool:
    expected = hmac.new(
        signing_key.encode("utf-8"),
        packet.canonical_payload().encode("utf-8"),
        hashlib.sha256,
    ).hexdigest()
    return hmac.compare_digest(packet.sig, expected)


class SignalingPubSubBus:
    """Manages Redis Pub/Sub subscriptions with bounded queues, deduplication, and reconnect safety."""

    def __init__(
        self,
        instance_id: str,
        redis_manager: RedisManager,
        settings: Settings,
        on_packet: Callable[[PubSubRoutingPacket], Awaitable[None]],
    ) -> None:
        self._instance_id = instance_id
        self._redis = redis_manager
        self._settings = settings
        self._on_packet = on_packet

        self._queue: asyncio.Queue[str] = asyncio.Queue(maxsize=settings.pubsub_queue_maxsize)
        self._seen_routing_ids: deque[str] = deque(maxlen=4096)
        self._seen_set: set[str] = set()
        self._reader_task: asyncio.Task[None] | None = None
        self._worker_task: asyncio.Task[None] | None = None
        self._dropped_count = 0
        self._running = False

    @property
    def instance_channel(self) -> str:
        return f"{self._settings.pubsub_channel_prefix}:instance:{self._instance_id}"

    def channel_for_instance(self, instance_id: str) -> str:
        return f"{self._settings.pubsub_channel_prefix}:instance:{instance_id}"

    async def start(self) -> None:
        if self._running:
            return
        self._running = True
        self._reader_task = asyncio.create_task(self._reader_loop())
        self._worker_task = asyncio.create_task(self._worker_loop())

    async def stop(self) -> None:
        self._running = False
        for task in (self._reader_task, self._worker_task):
            if task is not None:
                task.cancel()
                try:
                    await task
                except asyncio.CancelledError:
                    pass
        self._reader_task = None
        self._worker_task = None

    async def publish_to_instance(
        self,
        target_instance_id: str,
        target_device_id: uuid.UUID,
        target_user_id: uuid.UUID,
        envelope: SignalingEnvelope,
    ) -> bool:
        packet = sign_routing_packet(
            origin_instance_id=self._instance_id,
            target_instance_id=target_instance_id,
            target_device_id=target_device_id,
            target_user_id=target_user_id,
            envelope=envelope,
            signing_key=self._settings.jwt_secret_key,
        )
        receivers = await self._redis.publish(
            self.channel_for_instance(target_instance_id),
            packet.model_dump_json(),
        )
        return receivers > 0

    def _enqueue_raw(self, raw: str) -> None:
        try:
            self._queue.put_nowait(raw)
        except asyncio.QueueFull:
            self._dropped_count += 1
            if self._dropped_count % 50 == 1:
                logger.warning(
                    "PubSub bounded delivery queue full (maxsize=%d, dropped=%d)",
                    self._queue.maxsize,
                    self._dropped_count,
                )

    def _claim_routing_id(self, routing_id: str) -> bool:
        if routing_id in self._seen_set:
            return False
        if len(self._seen_routing_ids) == self._seen_routing_ids.maxlen:
            evicted = self._seen_routing_ids.popleft()
            self._seen_set.discard(evicted)
        self._seen_routing_ids.append(routing_id)
        self._seen_set.add(routing_id)
        return True

    async def _reader_loop(self) -> None:
        backoff = 0.5
        while self._running:
            pubsub = None
            try:
                pubsub = self._redis.create_pubsub()
                await pubsub.subscribe(self.instance_channel)
                backoff = 0.5
                logger.info("Subscribed backend instance to Redis channel %s", self.instance_channel)

                while self._running:
                    msg = await pubsub.get_message(ignore_subscribe_messages=True, timeout=1.0)
                    if msg is None:
                        await asyncio.sleep(0.01)
                        continue
                    data = msg.get("data")
                    if isinstance(data, str):
                        self._enqueue_raw(data)
            except asyncio.CancelledError:
                raise
            except Exception as exc:
                logger.warning("Redis Pub/Sub reader disconnected (%s); reconnecting", type(exc).__name__)
                await asyncio.sleep(backoff)
                backoff = min(backoff * 2.0, 5.0)
            finally:
                if pubsub is not None:
                    close_fn = getattr(pubsub, "aclose", None) or getattr(pubsub, "close", None)
                    if callable(close_fn):
                        try:
                            res = close_fn()
                            if hasattr(res, "__await__"):
                                await res
                        except Exception:
                            pass

    async def _worker_loop(self) -> None:
        while self._running:
            raw = await self._queue.get()
            try:
                packet = PubSubRoutingPacket.model_validate_json(raw)
            except ValidationError:
                logger.warning("Rejected malformed Redis Pub/Sub packet")
                continue

            if packet.target_instance_id != self._instance_id:
                continue

            if not verify_routing_packet(packet, self._settings.jwt_secret_key):
                logger.warning("Rejected Redis Pub/Sub packet with invalid HMAC signature")
                continue

            if not self._claim_routing_id(packet.routing_id):
                continue

            try:
                await self._on_packet(packet)
            except Exception as exc:
                logger.warning("Error delivering Pub/Sub signaling packet (%s)", type(exc).__name__)
