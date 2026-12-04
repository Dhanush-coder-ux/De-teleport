from collections import deque
import asyncio
import logging
import time
import uuid

from sqlalchemy.ext.asyncio import AsyncSession

from app.cache.redis import RedisManager
from app.core.config import Settings
from app.database.session import DatabaseManager
from app.repositories.device_repository import DeviceRepository
from app.repositories.session_repository import SessionRepository
from app.schemas.signaling import SignalingEnvelope, SignalingEventType
from app.services.presence_service import PresenceService
from app.services.session_service import SessionService
from app.websocket.connection import WebSocketConnection
from app.websocket.pubsub import PubSubRoutingPacket, SignalingPubSubBus

logger = logging.getLogger(__name__)


class ConnectionManager:
    """In-memory connection table synchronized with Redis presence and cross-instance Pub/Sub routing."""

    def __init__(
        self,
        db_manager: DatabaseManager,
        redis_manager: RedisManager,
        settings: Settings,
        instance_id: str | None = None,
    ) -> None:
        self._db_manager = db_manager
        self._redis = redis_manager
        self._settings = settings
        self.instance_id = instance_id or str(uuid.uuid4())
        self._connections: dict[uuid.UUID, WebSocketConnection] = {}
        self._delivered_events: deque[str] = deque(maxlen=4096)
        self._delivered_events_set: set[str] = set()
        self._lock = asyncio.Lock()
        self._reaper_task: asyncio.Task[None] | None = None
        self._pubsub = SignalingPubSubBus(
            instance_id=self.instance_id,
            redis_manager=redis_manager,
            settings=settings,
            on_packet=self._handle_pubsub_packet,
        )

    async def start(self) -> None:
        await self._pubsub.start()
        if self._reaper_task is None:
            self._reaper_task = asyncio.create_task(self._reaper_loop())

    async def stop(self) -> None:
        await self._pubsub.stop()
        if self._reaper_task is not None:
            self._reaper_task.cancel()
            try:
                await self._reaper_task
            except asyncio.CancelledError:
                pass
            self._reaper_task = None

        async with self._lock:
            conns = list(self._connections.values())
            self._connections.clear()
        for conn in conns:
            try:
                await conn.websocket.close(code=1001, reason="Server shutting down")
            except Exception:
                pass

    async def register(self, conn: WebSocketConnection, db: AsyncSession) -> None:
        previous: WebSocketConnection | None
        async with self._lock:
            previous = self._connections.get(conn.device_id)
            self._connections[conn.device_id] = conn

        if previous is not None and previous.connection_id != conn.connection_id:
            try:
                await previous.websocket.close(code=4000, reason="Replaced by newer connection")
            except Exception:
                pass

        presence = PresenceService(self._redis, self._settings)
        await presence.set_device_online(
            device_id=conn.device_id,
            user_id=conn.user_id,
            device_code=conn.device_code,
            connection_id=conn.connection_id,
            client_addr=conn.client_addr,
            instance_id=self.instance_id,
        )
        await DeviceRepository(db).set_presence(conn.device_id, is_online=True)
        await db.commit()
        logger.info("WebSocket connected for device %s (conn=%s)", conn.device_id, conn.connection_id)

    async def disconnect(
        self,
        device_id: uuid.UUID,
        connection_id: str,
        reason: str = "Signaling connection closed.",
    ) -> None:
        should_cleanup = False
        device_code: str | None = None
        async with self._lock:
            current = self._connections.get(device_id)
            if current is not None and current.connection_id == connection_id:
                self._connections.pop(device_id, None)
                should_cleanup = True
                device_code = current.device_code

        if not should_cleanup:
            return

        presence = PresenceService(self._redis, self._settings)
        await presence.set_device_offline(
            device_id=device_id,
            device_code=device_code,
            connection_id=connection_id,
        )

        async with self._db_manager.session_factory() as db:
            await DeviceRepository(db).set_presence(device_id, is_online=False)
            session_svc = SessionService(db, presence, self._settings)
            ended_sessions = await session_svc.end_sessions_for_disconnected_device(
                device_id, reason=reason
            )
            await db.commit()

        for s in ended_sessions:
            peer_id = s.viewer_device_id if s.host_device_id == device_id else s.host_device_id
            await self.send_to_device(
                peer_id,
                SignalingEnvelope(
                    type=SignalingEventType.SESSION_END,
                    session_id=s.id,
                    payload={"reason": reason, "status": s.session_status.value},
                ),
            )
        logger.info("WebSocket disconnected for device %s (%s)", device_id, reason)

    async def is_connected(self, device_id: uuid.UUID) -> bool:
        async with self._lock:
            return device_id in self._connections

    async def send_to_device(self, device_id: uuid.UUID, envelope: SignalingEnvelope) -> bool:
        async with self._lock:
            conn = self._connections.get(device_id)
        if conn is not None:
            if not self._mark_delivered(f"{device_id}:{envelope.event_id}"):
                return True
            return await conn.send_envelope(envelope)

        presence = PresenceService(self._redis, self._settings)
        info = await presence.get_device_presence(device_id)
        if not info or info.get("status") != "online":
            return False

        target_instance = info.get("instance_id")
        target_user_raw = info.get("user_id")
        if not isinstance(target_instance, str) or not isinstance(target_user_raw, str):
            return False
        if target_instance == self.instance_id:
            return False

        try:
            target_user_id = uuid.UUID(target_user_raw)
        except ValueError:
            return False

        return await self._pubsub.publish_to_instance(
            target_instance_id=target_instance,
            target_device_id=device_id,
            target_user_id=target_user_id,
            envelope=envelope,
        )

    async def _handle_pubsub_packet(self, packet: PubSubRoutingPacket) -> None:
        async with self._lock:
            conn = self._connections.get(packet.target_device_id)
        if conn is None:
            return

        if conn.user_id != packet.target_user_id:
            logger.warning(
                "Blocked cross-user PubSub delivery (target_device=%s, expected_user=%s, actual_user=%s)",
                packet.target_device_id,
                conn.user_id,
                packet.target_user_id,
            )
            return

        if packet.envelope.session_id is not None:
            async with self._db_manager.session_factory() as db:
                session = await SessionRepository(db).get_by_id(packet.envelope.session_id)
                if session is None or conn.device_id not in (
                    session.host_device_id,
                    session.viewer_device_id,
                ):
                    logger.warning(
                        "Blocked unauthorized cross-session PubSub delivery (session=%s, device=%s)",
                        packet.envelope.session_id,
                        conn.device_id,
                    )
                    return

        if not self._mark_delivered(f"{conn.device_id}:{packet.envelope.event_id}"):
            return
        await conn.send_envelope(packet.envelope)

    def _mark_delivered(self, key: str) -> bool:
        if key in self._delivered_events_set:
            return False
        if len(self._delivered_events) == self._delivered_events.maxlen:
            evicted = self._delivered_events.popleft()
            self._delivered_events_set.discard(evicted)
        self._delivered_events.append(key)
        self._delivered_events_set.add(key)
        return True

    async def _reaper_loop(self) -> None:
        while True:
            await asyncio.sleep(5)
            try:
                await self.sweep_stale_and_expired()
            except asyncio.CancelledError:
                raise
            except Exception as exc:
                logger.warning("Background signaling sweep error: %s", type(exc).__name__)

    async def sweep_stale_and_expired(self) -> None:
        now_mono = time.monotonic()
        timeout = float(self._settings.heartbeat_timeout_seconds)
        stale: list[WebSocketConnection] = []
        async with self._lock:
            for conn in self._connections.values():
                if (now_mono - conn.last_heartbeat_mono) > timeout:
                    stale.append(conn)

        for conn in stale:
            logger.warning("Closing stale WebSocket for device %s (heartbeat timeout)", conn.device_id)
            try:
                await conn.websocket.close(code=4008, reason="Heartbeat timeout")
            except Exception:
                pass
            await self.disconnect(
                conn.device_id,
                conn.connection_id,
                reason="Heartbeat timeout.",
            )

        presence = PresenceService(self._redis, self._settings)
        async with self._db_manager.session_factory() as db:
            expired_count = await SessionRepository(db).expire_stale_sessions()
            if expired_count > 0:
                await db.commit()
                logger.info("Expired %d stale session invites", expired_count)
        _ = presence
