import logging
import uuid

from fastapi import APIRouter, Query, WebSocket, status

from app.core.config import Settings
from app.core.exceptions import AuthenticationError
from app.core.security import decode_and_validate_token
from app.database.session import DatabaseManager
from app.repositories.device_repository import DeviceRepository
from app.repositories.user_repository import UserRepository
from app.websocket.connection import WebSocketConnection
from app.websocket.handlers import run_signaling_loop
from app.websocket.manager import ConnectionManager

logger = logging.getLogger(__name__)

router = APIRouter(prefix="/signaling", tags=["Signaling"])


def _extract_ws_bearer(websocket: WebSocket) -> str | None:
    auth_header = websocket.headers.get("authorization")
    if auth_header:
        parts = auth_header.split(" ", 1)
        if len(parts) == 2 and parts[0].lower() == "bearer" and parts[1].strip():
            return parts[1].strip()

    # Optional subprotocol carrier (remotex-v1, bearer.<jwt>) avoiding URL query exposure
    proto_header = websocket.headers.get("sec-websocket-protocol")
    if proto_header:
        for proto in proto_header.split(","):
            trimmed = proto.strip()
            if trimmed.startswith("bearer.") and len(trimmed) > 7:
                return trimmed[7:]
    return None


def _is_origin_allowed(websocket: WebSocket, settings: Settings) -> bool:
    origin = websocket.headers.get("origin")
    if not origin:
        return settings.allow_empty_ws_origin
    return origin in settings.ws_allowed_origins_list


@router.websocket("/ws")
async def signaling_websocket(
    websocket: WebSocket,
    device_id: uuid.UUID | None = Query(default=None),
) -> None:
    settings: Settings = websocket.app.state.settings
    db_manager: DatabaseManager = websocket.app.state.db_manager
    redis_manager = websocket.app.state.redis_manager
    manager: ConnectionManager = websocket.app.state.connection_manager

    if not _is_origin_allowed(websocket, settings):
        await websocket.close(code=status.WS_1008_POLICY_VIOLATION, reason="Origin not allowed")
        return

    token = _extract_ws_bearer(websocket)
    if not token:
        await websocket.close(code=status.WS_1008_POLICY_VIOLATION, reason="Missing authentication token")
        return

    try:
        principal = decode_and_validate_token(token, settings, allowed_types=("device", "access"))
    except AuthenticationError:
        await websocket.close(code=status.WS_1008_POLICY_VIOLATION, reason="Invalid or expired token")
        return

    target_device_id = principal.device_id or device_id
    if target_device_id is None:
        await websocket.close(code=status.WS_1008_POLICY_VIOLATION, reason="device_id required")
        return
    if principal.device_id is not None and device_id is not None and principal.device_id != device_id:
        await websocket.close(code=status.WS_1008_POLICY_VIOLATION, reason="Device identity mismatch")
        return

    async with db_manager.session_factory() as db:
        user = await UserRepository(db).get_by_id(principal.user_id)
        if user is None or not user.is_active:
            await websocket.close(code=status.WS_1008_POLICY_VIOLATION, reason="Account inactive")
            return

        device = await DeviceRepository(db).get_by_id(target_device_id)
        if device is None or device.user_id != principal.user_id or device.is_revoked:
            await websocket.close(code=status.WS_1008_POLICY_VIOLATION, reason="Device revoked or unauthorized")
            return

        selected_subprotocol = None
        if websocket.headers.get("sec-websocket-protocol"):
            for p in websocket.headers["sec-websocket-protocol"].split(","):
                if p.strip() == "remotex-v1":
                    selected_subprotocol = "remotex-v1"
                    break

        await websocket.accept(subprotocol=selected_subprotocol)
        client_addr = websocket.client.host if websocket.client else "unknown"
        conn = WebSocketConnection(
            connection_id=str(uuid.uuid4()),
            websocket=websocket,
            user_id=user.id,
            device_id=device.id,
            device_code=device.device_code,
            device_name=device.device_name,
            client_addr=client_addr,
        )
        await manager.register(conn, db)

    await run_signaling_loop(websocket, conn, db_manager, redis_manager, manager, settings)
