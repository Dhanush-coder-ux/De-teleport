import base64
from datetime import datetime, timezone
import hashlib
import hmac

from fastapi.testclient import TestClient
import pytest

from app.core.config import Settings
from app.services.turn_service import generate_turn_credentials, verify_turn_credential
from tests.integration.test_signaling_and_sessions import _register_user_and_device


def test_turn_hmac_sha1_matches_known_coturn_vector() -> None:
    secret = "super-strong-coturn-test-secret-key-01"
    fixed_now = datetime(2026, 12, 4, 15, 0, 0, tzinfo=timezone.utc)
    creds = generate_turn_credentials(
        subject="device-abc",
        shared_secret=secret,
        ttl_seconds=600,
        now=fixed_now,
    )

    expected_expiry = int(fixed_now.timestamp()) + 600
    expected_username = f"{expected_expiry}:device-abc"
    expected_cred = base64.b64encode(
        hmac.new(secret.encode("utf-8"), expected_username.encode("utf-8"), hashlib.sha1).digest()
    ).decode("ascii")

    assert creds.username == expected_username
    assert creds.credential == expected_cred
    assert verify_turn_credential(creds.username, creds.credential, secret, now_epoch=int(fixed_now.timestamp()) + 599)
    # Expired at expiry + 1
    assert not verify_turn_credential(creds.username, creds.credential, secret, now_epoch=expected_expiry + 1)
    # Tampered or malformed rejected
    assert not verify_turn_credential(creds.username, "tampered", secret, now_epoch=expected_expiry)
    assert not verify_turn_credential("notanepoch:peer", creds.credential, secret, now_epoch=expected_expiry)


def test_settings_rejects_placeholder_turn_secret_in_production() -> None:
    s = Settings(
        app_env="production",
        jwt_secret_key="a-real-random-jwt-signing-key-not-marked-insecure-32bytes",
        turn_shared_secret="dev-only-turn-shared-secret-replace-before-prod-32b",
    )
    with pytest.raises(ValueError, match="TURN_SHARED_SECRET"):
        s.validate_runtime_security()


def test_ice_servers_endpoint_auth_isolation_and_secret_protection(test_app) -> None:
    test_app.state.settings.turns_server_urls = "turns:turn.example.com:5349?transport=tcp"

    with TestClient(test_app) as client:
        # Unauthenticated rejected
        unauth = client.post("/api/v1/ice-servers")
        assert unauth.status_code == 401

        host = _register_user_and_device(client, "turnhost@example.com", "TurnHost", "fp-turn-h")
        other = _register_user_and_device(client, "turnother@example.com", "TurnOther", "fp-turn-o")

        # Valid device gets short-lived STUN + TURN UDP/TCP + TURNS credentials
        ok = client.post(
            "/api/v1/ice-servers",
            headers={"Authorization": f"Bearer {host['device_token']}"},
            json={"include_tls": True},
        )
        assert ok.status_code == 200
        body = ok.json()
        assert body["turn_enabled"] is True
        assert body["ttl_seconds"] == test_app.state.settings.turn_credential_ttl_seconds
        assert test_app.state.settings.turn_shared_secret not in ok.text

        turn_entry = next(s for s in body["ice_servers"] if s["credential"] is not None)
        assert "turn:127.0.0.1:3478?transport=udp" in turn_entry["urls"]
        assert "turn:127.0.0.1:3478?transport=tcp" in turn_entry["urls"]
        assert "turns:turn.example.com:5349?transport=tcp" in turn_entry["urls"]
        assert verify_turn_credential(
            turn_entry["username"],
            turn_entry["credential"],
            test_app.state.settings.turn_shared_secret,
        )

        # Cross-device impersonation rejected (403)
        spoof = client.post(
            "/api/v1/ice-servers",
            headers={"Authorization": f"Bearer {other['access_token']}"},
            json={"device_id": host["device_id"]},
        )
        assert spoof.status_code == 403

        # Revoked device token rejected
        client.delete(
            f"/api/v1/devices/{host['device_id']}",
            headers={"Authorization": f"Bearer {host['access_token']}"},
        )
        revoked = client.post(
            "/api/v1/ice-servers",
            headers={"Authorization": f"Bearer {host['device_token']}"},
        )
        assert revoked.status_code == 401
