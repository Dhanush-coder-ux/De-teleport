from collections import deque
from dataclasses import dataclass, field
from datetime import datetime, timezone
import time
import uuid

from fastapi import WebSocket

from app.schemas.signaling import SignalingEnvelope, SignalingEventType


@dataclass
class WebSocketConnection:
    connection_id: str
    websocket: WebSocket
    user_id: uuid.UUID
    device_id: uuid.UUID
    device_code: str
    device_name: str
    client_addr: str
    connected_at: datetime = field(default_factory=lambda: datetime.now(timezone.utc))
    last_heartbeat_mono: float = field(default_factory=time.monotonic)
    _rate_window: deque[float] = field(default_factory=deque)

    def touch_heartbeat(self) -> None:
        self.last_heartbeat_mono = time.monotonic()

    def check_ws_rate_limit(self, max_events: int, window_seconds: int) -> bool:
        now = time.monotonic()
        cutoff = now - window_seconds
        while self._rate_window and self._rate_window[0] <= cutoff:
            self._rate_window.popleft()
        if len(self._rate_window) >= max_events:
            return False
        self._rate_window.append(now)
        return True

    async def send_envelope(self, envelope: SignalingEnvelope) -> bool:
        try:
            await self.websocket.send_text(envelope.model_dump_json())
            return True
        except Exception:
            return False


def build_error_envelope(
    code: str,
    message: str,
    session_id: uuid.UUID | None = None,
    correlation_event_id: str | None = None,
) -> SignalingEnvelope:
    return SignalingEnvelope(
        type=SignalingEventType.SESSION_ERROR,
        session_id=session_id,
        payload={
            "code": code,
            "message": message,
            "correlation_event_id": correlation_event_id,
        },
    )
