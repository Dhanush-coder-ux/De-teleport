import uuid

import pytest

from app.core.config import Settings
from app.core.exceptions import AuthenticationError
from app.core.security import (
    create_access_token,
    create_device_token,
    decode_and_validate_token,
    hash_secret,
    verify_secret,
)


def test_argon2id_password_hashing_and_verification() -> None:
    hashed = hash_secret("CorrectHorseBatteryStaple!99")
    assert hashed.startswith("$argon2id$")
    assert verify_secret("CorrectHorseBatteryStaple!99", hashed)
    assert not verify_secret("WrongPassword!", hashed)


def test_jwt_claims_and_type_enforcement() -> None:
    settings = Settings(
        app_env="test",
        jwt_secret_key="unit-test-secret-key-at-least-32-chars-long-0001",
    )
    uid = uuid.uuid4()
    did = uuid.uuid4()
    access, _ = create_access_token(uid, settings)
    dev_tok, _ = create_device_token(uid, did, settings)

    p = decode_and_validate_token(access, settings, allowed_types=("access",))
    assert p.user_id == uid
    assert p.device_id is None

    with pytest.raises(AuthenticationError):
        decode_and_validate_token(dev_tok, settings, allowed_types=("access",))

    dp = decode_and_validate_token(dev_tok, settings, allowed_types=("device",))
    assert dp.user_id == uid
    assert dp.device_id == did


@pytest.mark.asyncio
async def test_auth_rotation_replay_and_device_auth_lifecycle(client) -> None:
    # 1. Register & login
    reg = await client.post(
        "/api/v1/auth/register",
        json={"email": "alice@example.com", "password": "StrongPassword#2026"},
    )
    assert reg.status_code == 201
    tokens = reg.json()
    access = tokens["access_token"]
    refresh_1 = tokens["refresh_token"]

    # 2. Refresh rotation
    ref = await client.post("/api/v1/auth/refresh", json={"refresh_token": refresh_1})
    assert ref.status_code == 200
    refresh_2 = ref.json()["refresh_token"]
    assert refresh_2 != refresh_1

    # 3. Reusing refresh_1 triggers replay detection and revokes family (so refresh_2 also fails)
    replay = await client.post("/api/v1/auth/refresh", json={"refresh_token": refresh_1})
    assert replay.status_code == 401
    assert replay.json()["error"]["code"] == "REFRESH_REPLAY_DETECTED"

    revoked_2 = await client.post("/api/v1/auth/refresh", json={"refresh_token": refresh_2})
    assert revoked_2.status_code == 401

    # 4. Login again & register device (untrusted by default, fingerprint != auth)
    login = await client.post(
        "/api/v1/auth/login",
        json={"email": "alice@example.com", "password": "StrongPassword#2026"},
    )
    assert login.status_code == 200
    access2 = login.json()["access_token"]

    dev_reg = await client.post(
        "/api/v1/devices/register",
        headers={"Authorization": f"Bearer {access2}"},
        json={
            "device_name": "Alice Workstation",
            "device_fingerprint": "fp-workstation-001",
            "operating_system": "Windows 11",
        },
    )
    assert dev_reg.status_code == 201
    dev_data = dev_reg.json()
    assert dev_data["device"]["is_trusted"] is False
    device_id = dev_data["device"]["id"]
    device_secret = dev_data["device_secret"]

    # 5. Separate device auth succeeds with device_secret, fails with fingerprint alone
    bad_dev_auth = await client.post(
        "/api/v1/devices/token",
        json={"device_id": device_id, "device_secret": "fp-workstation-001"},
    )
    assert bad_dev_auth.status_code == 401

    good_dev_auth = await client.post(
        "/api/v1/devices/token",
        json={"device_id": device_id, "device_secret": device_secret},
    )
    assert good_dev_auth.status_code == 200
    dev_token = good_dev_auth.json()["device_token"]

    # 6. List and revoke device
    listed = await client.get(
        "/api/v1/devices",
        headers={"Authorization": f"Bearer {dev_token}"},
    )
    assert listed.status_code == 200
    assert len(listed.json()) == 1

    revoked = await client.delete(
        f"/api/v1/devices/{device_id}",
        headers={"Authorization": f"Bearer {access2}"},
    )
    assert revoked.status_code == 204

    listed_after = await client.get(
        "/api/v1/devices",
        headers={"Authorization": f"Bearer {access2}"},
    )
    assert listed_after.status_code == 200
    assert listed_after.json() == []
