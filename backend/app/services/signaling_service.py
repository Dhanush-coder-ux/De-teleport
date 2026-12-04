from datetime import datetime, timezone
import uuid

from sqlalchemy.ext.asyncio import AsyncSession

from app.core.config import Settings
from app.core.exceptions import AppError, AuthorizationError, ConflictError, NotFoundError
from app.models.session import RemoteSession, SessionStatus
from app.repositories.device_repository import DeviceRepository
from app.schemas.signaling import (
    DevicePresencePayload,
    DeviceRegisterPayload,
    SessionCreatePayload,
    SessionReasonPayload,
    SignalingEnvelope,
    SignalingEventType,
    WebRtcIcePayload,
    WebRtcSdpPayload,
)
from app.services.presence_service import PresenceService
from app.services.session_service import SessionService
from app.websocket.connection import WebSocketConnection, build_error_envelope
from app.websocket.manager import ConnectionManager


class SignalingService:
    """Validates signaling authorization, enforces host approval, and forwards SDP/ICE only to peers."""

    def __init__(
        self,
        db: AsyncSession,
        presence: PresenceService,
        manager: ConnectionManager,
        settings: Settings,
    ) -> None:
        self._db = db
        self._presence = presence
        self._manager = manager
        self._settings = settings
        self._sessions = SessionService(db, presence, settings)
        self._devices = DeviceRepository(db)

    async def handle_envelope(self, conn: WebSocketConnection, env: SignalingEnvelope) -> None:
        try:
            await self._dispatch(conn, env)
        except AppError as exc:
            await conn.send_envelope(
                build_error_envelope(
                    code=exc.code,
                    message=exc.message,
                    session_id=env.session_id,
                    correlation_event_id=env.event_id,
                )
            )

    async def _dispatch(self, conn: WebSocketConnection, env: SignalingEnvelope) -> None:
        if env.type in (SignalingEventType.HEARTBEAT_PING, SignalingEventType.HEARTBEAT_PONG):
            conn.touch_heartbeat()
            await self._presence.refresh_heartbeat(
                device_id=conn.device_id,
                user_id=conn.user_id,
                device_code=conn.device_code,
                connection_id=conn.connection_id,
                instance_id=self._manager.instance_id,
            )
            if env.type == SignalingEventType.HEARTBEAT_PING:
                await conn.send_envelope(
                    SignalingEnvelope(
                        type=SignalingEventType.HEARTBEAT_PONG,
                        session_id=env.session_id,
                        payload={"server_time": datetime.now(timezone.utc).isoformat()},
                    )
                )
            return

        if env.type == SignalingEventType.DEVICE_REGISTER:
            reg_payload = DeviceRegisterPayload.model_validate(env.payload)
            device = await self._devices.get_by_id(conn.device_id)
            if device is None or device.is_revoked:
                raise AuthorizationError("DEVICE_REVOKED", "Device is revoked.")
            if reg_payload.device_name:
                device.device_name = reg_payload.device_name.strip()
            if reg_payload.operating_system:
                device.operating_system = reg_payload.operating_system.strip()
            device.is_online = True
            device.last_seen_at = datetime.now(timezone.utc)
            await self._db.commit()
            await self._presence.set_device_online(
                conn.device_id,
                conn.user_id,
                conn.device_code,
                conn.connection_id,
                conn.client_addr,
                instance_id=self._manager.instance_id,
            )
            await conn.send_envelope(
                SignalingEnvelope(
                    type=SignalingEventType.DEVICE_REGISTER,
                    payload={"device_id": str(conn.device_id), "device_code": conn.device_code},
                )
            )
            return

        if env.type == SignalingEventType.DEVICE_PRESENCE:
            pres_payload = DevicePresencePayload.model_validate(env.payload)
            if pres_payload.status == "online":
                await self._presence.set_device_online(
                    conn.device_id,
                    conn.user_id,
                    conn.device_code,
                    conn.connection_id,
                    conn.client_addr,
                    instance_id=self._manager.instance_id,
                )
            else:
                await self._presence.set_device_offline(
                    conn.device_id, conn.device_code, conn.connection_id
                )
            return

        if env.type == SignalingEventType.SESSION_CREATE:
            payload = SessionCreatePayload.model_validate(env.payload)
            session = await self._sessions.create_session(
                caller_user_id=conn.user_id,
                viewer_device_id=conn.device_id,
                host_device_id=payload.target_device_id,
                host_device_code=payload.target_device_code,
                initial_status=SessionStatus.CREATED,
            )
            await conn.send_envelope(
                SignalingEnvelope(
                    type=SignalingEventType.SESSION_CREATE,
                    session_id=session.id,
                    payload={
                        "session_id": str(session.id),
                        "host_device_id": str(session.host_device_id),
                        "viewer_device_id": str(session.viewer_device_id),
                        "status": session.session_status.value,
                    },
                )
            )
            return

        # All remaining events require an explicit valid session_id and participant membership
        if env.session_id is None:
            raise AppError("SESSION_ID_REQUIRED", "session_id is required for this signaling event.")

        if env.type == SignalingEventType.SESSION_INVITE:
            session = await self._sessions.invite_session(
                env.session_id, conn.user_id, caller_device_id=conn.device_id
            )
            forwarded = SignalingEnvelope(
                type=SignalingEventType.SESSION_INVITE,
                session_id=session.id,
                payload={
                    "session_id": str(session.id),
                    "viewer_device_id": str(conn.device_id),
                    "viewer_device_code": conn.device_code,
                    "viewer_name": conn.device_name,
                    "expires_at": session.expires_at.isoformat() if session.expires_at else None,
                },
            )
            delivered = await self._manager.send_to_device(session.host_device_id, forwarded)
            if not delivered:
                raise NotFoundError("HOST_OFFLINE", "Target host device is not connected to signaling.")
            return

        if env.type == SignalingEventType.SESSION_ACCEPT:
            await self._claim_replay_nonce(conn.device_id, env.event_id)
            session = await self._sessions.accept_session(
                env.session_id, conn.user_id, caller_device_id=conn.device_id
            )
            await self._manager.send_to_device(
                session.viewer_device_id,
                SignalingEnvelope(
                    type=SignalingEventType.SESSION_ACCEPT,
                    session_id=session.id,
                    payload={
                        "session_id": str(session.id),
                        "host_device_id": str(session.host_device_id),
                        "host_name": conn.device_name,
                        "status": session.session_status.value,
                    },
                ),
            )
            return

        if env.type == SignalingEventType.SESSION_REJECT:
            reason_payload = SessionReasonPayload.model_validate(env.payload)
            session = await self._sessions.reject_session(
                env.session_id,
                conn.user_id,
                caller_device_id=conn.device_id,
                reason=reason_payload.reason,
            )
            await self._manager.send_to_device(
                session.viewer_device_id,
                SignalingEnvelope(
                    type=SignalingEventType.SESSION_REJECT,
                    session_id=session.id,
                    payload={"reason": session.ended_reason or "Rejected by host."},
                ),
            )
            return

        if env.type == SignalingEventType.SESSION_CANCEL:
            reason_payload = SessionReasonPayload.model_validate(env.payload)
            session = await self._sessions.cancel_session(
                env.session_id,
                conn.user_id,
                caller_device_id=conn.device_id,
                reason=reason_payload.reason,
            )
            peer_id = self._peer_for(session, conn.device_id)
            await self._manager.send_to_device(
                peer_id,
                SignalingEnvelope(
                    type=SignalingEventType.SESSION_CANCEL,
                    session_id=session.id,
                    payload={"reason": session.ended_reason or "Session cancelled."},
                ),
            )
            return

        if env.type == SignalingEventType.SESSION_END:
            reason_payload = SessionReasonPayload.model_validate(env.payload)
            session = await self._sessions.end_session(
                env.session_id,
                conn.user_id,
                caller_device_id=conn.device_id,
                reason=reason_payload.reason,
            )
            peer_id = self._peer_for(session, conn.device_id)
            await self._manager.send_to_device(
                peer_id,
                SignalingEnvelope(
                    type=SignalingEventType.SESSION_END,
                    session_id=session.id,
                    payload={
                        "reason": session.ended_reason or "Session ended.",
                        "status": session.session_status.value,
                    },
                ),
            )
            return

        if env.type in (
            SignalingEventType.WEBRTC_OFFER,
            SignalingEventType.WEBRTC_ANSWER,
            SignalingEventType.WEBRTC_ICE_CANDIDATE,
        ):
            session = await self._sessions.get_session_for_user(
                env.session_id, conn.user_id, caller_device_id=conn.device_id
            )
            self._ensure_signaling_approved(session)

            if env.type == SignalingEventType.WEBRTC_OFFER:
                await self._claim_replay_nonce(conn.device_id, env.event_id)
                sdp = WebRtcSdpPayload.model_validate(env.payload)
                if sdp.sdp_type != "offer":
                    raise AppError("SDP_TYPE_MISMATCH", "Expected offer SDP payload.")
                await self._sessions.mark_negotiating(session)
            elif env.type == SignalingEventType.WEBRTC_ANSWER:
                await self._claim_replay_nonce(conn.device_id, env.event_id)
                sdp = WebRtcSdpPayload.model_validate(env.payload)
                if sdp.sdp_type != "answer":
                    raise AppError("SDP_TYPE_MISMATCH", "Expected answer SDP payload.")
            else:
                WebRtcIcePayload.model_validate(env.payload)

            peer_id = self._peer_for(session, conn.device_id)
            delivered = await self._manager.send_to_device(peer_id, env)
            if not delivered:
                raise NotFoundError("PEER_OFFLINE", "Remote peer is no longer connected to signaling.")
            return

        raise AppError("UNSUPPORTED_EVENT", f"Unsupported signaling event type: {env.type.value}")

    async def _claim_replay_nonce(self, device_id: uuid.UUID, event_id: str) -> None:
        ok = await self._presence.claim_event_nonce(device_id, event_id)
        if not ok:
            raise ConflictError("REPLAY_DETECTED", "Duplicate signaling event_id rejected.")

    @staticmethod
    def _ensure_signaling_approved(session: RemoteSession) -> None:
        if session.session_status not in (
            SessionStatus.ACCEPTED,
            SessionStatus.NEGOTIATING,
            SessionStatus.CONNECTED,
        ):
            raise AuthorizationError(
                "HOST_APPROVAL_REQUIRED",
                f"Cannot forward WebRTC signaling while session is {session.session_status.value}.",
            )

    @staticmethod
    def _peer_for(session: RemoteSession, sender_device_id: uuid.UUID) -> uuid.UUID:
        return (
            session.viewer_device_id
            if session.host_device_id == sender_device_id
            else session.host_device_id
        )
