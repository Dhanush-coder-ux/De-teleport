import json
import logging

from fastapi import WebSocket, WebSocketDisconnect
from pydantic import ValidationError

from app.cache.redis import RedisManager
from app.core.config import Settings
from app.database.session import DatabaseManager
from app.schemas.signaling import SignalingEnvelope
from app.services.presence_service import PresenceService
from app.services.signaling_service import SignalingService
from app.websocket.connection import WebSocketConnection, build_error_envelope
from app.websocket.manager import ConnectionManager

logger = logging.getLogger(__name__)


async def run_signaling_loop(
    websocket: WebSocket,
    conn: WebSocketConnection,
    db_manager: DatabaseManager,
    redis_manager: RedisManager,
    manager: ConnectionManager,
    settings: Settings,
) -> None:
    """Reads, validates size & rate limits, parses, and dispatches WS frames safely."""
    try:
        while True:
            raw_text = await websocket.receive_text()
            raw_bytes = len(raw_text.encode("utf-8", errors="ignore"))
            if raw_bytes > settings.ws_max_message_bytes:
                await conn.send_envelope(
                    build_error_envelope(
                        code="MESSAGE_TOO_LARGE",
                        message=f"Signaling frame exceeds {settings.ws_max_message_bytes} byte limit.",
                    )
                )
                await websocket.close(code=1009, reason="Message too large")
                break

            if not conn.check_ws_rate_limit(
                settings.ws_rate_limit_max_events,
                settings.ws_rate_limit_window_seconds,
            ):
                await conn.send_envelope(
                    build_error_envelope(
                        code="WS_RATE_LIMIT_EXCEEDED",
                        message="Signaling event rate limit exceeded.",
                    )
                )
                continue

            try:
                data = json.loads(raw_text)
                envelope = SignalingEnvelope.model_validate(data)
            except (json.JSONDecodeError, ValidationError):
                await conn.send_envelope(
                    build_error_envelope(
                        code="INVALID_SIGNALING_MESSAGE",
                        message="Malformed or unsupported signaling event.",
                    )
                )
                continue

            async with db_manager.session_factory() as db:
                presence = PresenceService(redis_manager, settings)
                service = SignalingService(db, presence, manager, settings)
                await service.handle_envelope(conn, envelope)
    except WebSocketDisconnect:
        pass
    except Exception as exc:
        logger.warning("WebSocket loop error for device %s: %s", conn.device_id, type(exc).__name__)
    finally:
        await manager.disconnect(conn.device_id, conn.connection_id)
