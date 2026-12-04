from fastapi.testclient import TestClient

from tests.integration.test_signaling_and_sessions import _register_user_and_device


def test_turn_ice_servers_session_authorization_and_rate_limit(test_app) -> None:
    test_app.state.settings.api_rate_limit_max_requests = 12
    with TestClient(test_app) as client:
        host = _register_user_and_device(client, "tsec_h@example.com", "TSecHost", "fp-tsec-h1")
        viewer = _register_user_and_device(client, "tsec_v@example.com", "TSecViewer", "fp-tsec-v1")
        intruder = _register_user_and_device(client, "tsec_i@example.com", "TSecIntruder", "fp-tsec-i1")

        sess = client.post(
            "/api/v1/sessions",
            headers={"Authorization": f"Bearer {viewer['device_token']}"},
            json={
                "viewer_device_id": viewer["device_id"],
                "host_device_id": host["device_id"],
            },
        )
        assert sess.status_code == 201
        session_id = sess.json()["id"]

        # Intruder cannot request session-scoped ICE credentials for another user's session
        forbid = client.post(
            "/api/v1/ice-servers",
            headers={"Authorization": f"Bearer {intruder['device_token']}"},
            json={"session_id": session_id},
        )
        assert forbid.status_code == 403

        # Participant CAN retrieve session-scoped ICE credentials
        allowed = client.post(
            "/api/v1/ice-servers",
            headers={"Authorization": f"Bearer {viewer['device_token']}"},
            json={"session_id": session_id},
        )
        assert allowed.status_code == 200

        # Exceeding API rate limit triggers 429 on /ice-servers
        hit_429 = False
        for _ in range(15):
            r = client.post(
                "/api/v1/ice-servers",
                headers={"Authorization": f"Bearer {viewer['device_token']}"},
                json={"session_id": session_id},
            )
            if r.status_code == 429:
                hit_429 = True
                break
        assert hit_429
