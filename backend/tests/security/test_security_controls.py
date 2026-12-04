from datetime import datetime, timedelta, timezone
import json
import uuid

import jwt
from fastapi.testclient import TestClient
from starlette.websockets import WebSocketDisconnect

from app.core.config import Settings
from tests.integration.test_signaling_and_sessions import _register_user_and_device


def test_security_rejects_unauthenticated_and_invalid_ws(test_app) -> None:
    with TestClient(test_app) as client:
        # Missing token
        try:
            with client.websocket_connect("/api/v1/signaling/ws"):
                assert False, "Unauthenticated WS connection should fail"
        except WebSocketDisconnect as exc:
            assert exc.code == 1008

        # Forged/invalid JWT
        try:
            with client.websocket_connect(
                "/api/v1/signaling/ws",
                headers={"Authorization": "Bearer invalid.jwt.token"},
            ):
                assert False, "Invalid JWT WS connection should fail"
        except WebSocketDisconnect as exc:
            assert exc.code == 1008

        # Disallowed WebSocket Origin (CSWSH protection)
        host = _register_user_and_device(client, "orig@example.com", "OriginHost", "fp-origin-01")
        try:
            with client.websocket_connect(
                "/api/v1/signaling/ws",
                headers={
                    "Authorization": f"Bearer {host['device_token']}",
                    "Origin": "https://evil-attacker.invalid",
                },
            ):
                assert False, "Disallowed origin WS connection should fail"
        except WebSocketDisconnect as exc:
            assert exc.code == 1008


def test_security_expired_jwt_rejected(test_app) -> None:
    settings: Settings = test_app.state.settings
    expired = jwt.encode(
        {
            "sub": str(uuid.uuid4()),
            "token_type": "access",
            "jti": str(uuid.uuid4()),
            "iss": settings.jwt_issuer,
            "aud": settings.jwt_audience,
            "iat": int((datetime.now(timezone.utc) - timedelta(hours=2)).timestamp()),
            "exp": int((datetime.now(timezone.utc) - timedelta(minutes=5)).timestamp()),
        },
        settings.jwt_secret_key,
        algorithm=settings.jwt_algorithm,
    )
    with TestClient(test_app) as client:
        res = client.get("/api/v1/devices", headers={"Authorization": f"Bearer {expired}"})
        assert res.status_code == 401


def test_security_host_approval_cross_session_replay_oversize_and_revocation(test_app) -> None:
    with TestClient(test_app) as client:
        host = _register_user_and_device(client, "sec_host@example.com", "SecHost", "fp-sec-h")
        viewer = _register_user_and_device(client, "sec_viewer@example.com", "SecViewer", "fp-sec-v")
        attacker = _register_user_and_device(client, "attacker@example.com", "Attacker", "fp-sec-a")

        # Create session via REST
        create_res = client.post(
            "/api/v1/sessions",
            headers={"Authorization": f"Bearer {viewer['device_token']}"},
            json={
                "viewer_device_id": viewer["device_id"],
                "host_device_id": host["device_id"],
            },
        )
        assert create_res.status_code == 201
        session_id = create_res.json()["id"]

        # 1. Viewer CANNOT bypass host approval via REST
        viewer_accept = client.post(
            f"/api/v1/sessions/{session_id}/accept",
            headers={"Authorization": f"Bearer {viewer['device_token']}"},
        )
        assert viewer_accept.status_code == 403

        # 2. Attacker CANNOT view or access another user's session
        attacker_get = client.get(
            f"/api/v1/sessions/{session_id}",
            headers={"Authorization": f"Bearer {attacker['device_token']}"},
        )
        assert attacker_get.status_code == 403

        with client.websocket_connect(
            "/api/v1/signaling/ws",
            headers={"Authorization": f"Bearer {host['device_token']}"},
        ) as host_ws, client.websocket_connect(
            "/api/v1/signaling/ws",
            headers={"Authorization": f"Bearer {viewer['device_token']}"},
        ) as viewer_ws, client.websocket_connect(
            "/api/v1/signaling/ws",
            headers={"Authorization": f"Bearer {attacker['device_token']}"},
        ) as attacker_ws:
            # 3. Viewer CANNOT send webrtc.offer before host approval
            viewer_ws.send_text(
                json.dumps(
                    {
                        "event_id": str(uuid.uuid4()),
                        "type": "webrtc.offer",
                        "session_id": session_id,
                        "payload": {"sdp": "v=0 offer bypass", "sdp_type": "offer"},
                    }
                )
            )
            err = json.loads(viewer_ws.receive_text())
            assert err["type"] == "session.error"
            assert err["payload"]["code"] == "HOST_APPROVAL_REQUIRED"

            # 4. Viewer CANNOT send session.accept over WS either
            viewer_ws.send_text(
                json.dumps(
                    {
                        "event_id": str(uuid.uuid4()),
                        "type": "session.accept",
                        "session_id": session_id,
                        "payload": {},
                    }
                )
            )
            err2 = json.loads(viewer_ws.receive_text())
            assert err2["type"] == "session.error"
            assert err2["payload"]["code"] == "HOST_APPROVAL_REQUIRED"

            # 5. Host accepts with an event_id; replaying the SAME event_id is rejected
            accept_evt_id = str(uuid.uuid4())
            host_ws.send_text(
                json.dumps(
                    {
                        "event_id": accept_evt_id,
                        "type": "session.accept",
                        "session_id": session_id,
                        "payload": {},
                    }
                )
            )
            _ = json.loads(viewer_ws.receive_text())

            host_ws.send_text(
                json.dumps(
                    {
                        "event_id": accept_evt_id,
                        "type": "session.accept",
                        "session_id": session_id,
                        "payload": {},
                    }
                )
            )
            replay_err = json.loads(host_ws.receive_text())
            assert replay_err["type"] == "session.error"
            assert replay_err["payload"]["code"] == "REPLAY_DETECTED"

            # 6. Cross-session injection by attacker is denied
            attacker_ws.send_text(
                json.dumps(
                    {
                        "event_id": str(uuid.uuid4()),
                        "type": "webrtc.offer",
                        "session_id": session_id,
                        "payload": {"sdp": "v=0 hijack", "sdp_type": "offer"},
                    }
                )
            )
            cross_err = json.loads(attacker_ws.receive_text())
            assert cross_err["type"] == "session.error"
            assert cross_err["payload"]["code"] == "SESSION_FORBIDDEN"

            # 7. Invalid payload returns structured error safely
            attacker_ws.send_text("{not-json")
            bad_err = json.loads(attacker_ws.receive_text())
            assert bad_err["type"] == "session.error"
            assert bad_err["payload"]["code"] == "INVALID_SIGNALING_MESSAGE"

            # 8. Oversized message (> 64 KB) is closed with 1009
            oversized = json.dumps(
                {
                    "event_id": str(uuid.uuid4()),
                    "type": "webrtc.offer",
                    "session_id": session_id,
                    "payload": {"sdp": "A" * 70000, "sdp_type": "offer"},
                }
            )
            attacker_ws.send_text(oversized)
            too_big = json.loads(attacker_ws.receive_text())
            assert too_big["payload"]["code"] == "MESSAGE_TOO_LARGE"

        # 9. Device revocation invalidates existing device token immediately
        revoke_res = client.delete(
            f"/api/v1/devices/{host['device_id']}",
            headers={"Authorization": f"Bearer {host['access_token']}"},
        )
        assert revoke_res.status_code == 204
        revoked_ws_try = None
        try:
            with client.websocket_connect(
                "/api/v1/signaling/ws",
                headers={"Authorization": f"Bearer {host['device_token']}"},
            ):
                assert False, "Revoked device token must not open WS"
        except WebSocketDisconnect as exc:
            revoked_ws_try = exc.code
        assert revoked_ws_try == 1008


def test_security_auth_rate_limit_enforced(test_app) -> None:
    test_app.state.settings.auth_rate_limit_max_requests = 4
    with TestClient(test_app) as client:
        statuses = []
        for _ in range(5):
            r = client.post(
                "/api/v1/auth/login",
                json={"email": "nobody@example.com", "password": "wrong-password"},
            )
            statuses.append(r.status_code)
        assert statuses[-1] == 429
