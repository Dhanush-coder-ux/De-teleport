import uuid

import pytest
from pydantic import ValidationError

from app.core.exceptions import ConflictError
from app.models.session import SessionStatus
from app.schemas.signaling import SignalingEnvelope, SignalingEventType
from app.services.session_service import SessionService


def test_session_state_transitions_enforce_lifecycle() -> None:
    SessionService._assert_transition(SessionStatus.CREATED, SessionStatus.INVITED)
    SessionService._assert_transition(SessionStatus.INVITED, SessionStatus.ACCEPTED)
    SessionService._assert_transition(SessionStatus.ACCEPTED, SessionStatus.NEGOTIATING)
    SessionService._assert_transition(SessionStatus.NEGOTIATING, SessionStatus.ENDED)

    # Host approval cannot be skipped to NEGOTIATING/CONNECTED directly
    with pytest.raises(ConflictError):
        SessionService._assert_transition(SessionStatus.INVITED, SessionStatus.NEGOTIATING)
    with pytest.raises(ConflictError):
        SessionService._assert_transition(SessionStatus.ENDED, SessionStatus.ACCEPTED)


def test_signaling_envelope_validates_types_and_rejects_media_or_extra_fields() -> None:
    env = SignalingEnvelope(
        type=SignalingEventType.WEBRTC_OFFER,
        session_id=uuid.uuid4(),
        payload={"sdp": "v=0...", "sdp_type": "offer"},
    )
    assert env.type == SignalingEventType.WEBRTC_OFFER

    with pytest.raises(ValidationError):
        SignalingEnvelope(
            type="video.frame",  # type: ignore[arg-type]
            payload={"data": "raw-h264-bytes"},
        )

    with pytest.raises(ValidationError):
        SignalingEnvelope(
            type=SignalingEventType.HEARTBEAT_PING,
            unexpected_extra_field="forbidden",  # type: ignore[call-arg]
        )
