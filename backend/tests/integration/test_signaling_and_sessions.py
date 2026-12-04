import asyncio
import json
import os
import threading
import time
import uuid

import pytest
from fastapi.testclient import TestClient
from httpx import ASGITransport, AsyncClient
import uvicorn
import websockets

from app.cache.redis import RedisManager
from app.core.config import Settings
from app.database.base import Base
from app.database.session import DatabaseManager
from app.main import create_app
from tests.fakes import FakeRedisClient


def _register_user_and_device(sync_client: TestClient, email: str, name: str, fp: str) -> dict:
    reg = sync_client.post(
        "/api/v1/auth/register",
        json={"email": email, "password": "StrongPassword#2026"},
    )
    assert reg.status_code == 201
    access = reg.json()["access_token"]
    dev = sync_client.post(
        "/api/v1/devices/register",
        headers={"Authorization": f"Bearer {access}"},
        json={
            "device_name": name,
            "device_fingerprint": fp,
            "operating_system": "Windows 11",
        },
    )
    assert dev.status_code == 201
    dev_id = dev.json()["device"]["id"]
    dev_secret = dev.json()["device_secret"]
    tok = sync_client.post(
        "/api/v1/devices/token",
        json={"device_id": dev_id, "device_secret": dev_secret},
    )
    assert tok.status_code == 200
    return {
        "access_token": access,
        "device_id": dev_id,
        "device_code": dev.json()["device"]["device_code"],
        "device_token": tok.json()["device_token"],
    }


def test_websocket_signaling_full_session_and_reconnection_flow(test_app) -> None:
    """Tests REST registration/session creation + WS invite/accept/offer/answer/ice/heartbeat/end + reconnect."""
    with TestClient(test_app) as client:
        host = _register_user_and_device(client, "host@example.com", "Host-PC", "fp-host-1111")
        viewer = _register_user_and_device(client, "viewer@example.com", "Viewer-PC", "fp-viewer-2222")

        with client.websocket_connect(
            "/api/v1/signaling/ws",
            headers={"Authorization": f"Bearer {host['device_token']}"},
        ) as host_ws, client.websocket_connect(
            "/api/v1/signaling/ws",
            headers={"Authorization": f"Bearer {viewer['device_token']}"},
        ) as viewer_ws:
            # 1. Presence check via REST confirms both online in Redis
            host_info = client.get(
                f"/api/v1/devices/{host['device_id']}",
                headers={"Authorization": f"Bearer {host['access_token']}"},
            )
            assert host_info.status_code == 200
            assert host_info.json()["is_online"] is True

            # 2. Heartbeat ping -> pong
            viewer_ws.send_text(json.dumps({"event_id": str(uuid.uuid4()), "type": "heartbeat.ping", "payload": {}}))
            pong = json.loads(viewer_ws.receive_text())
            assert pong["type"] == "heartbeat.pong"

            # 3. Viewer creates session and invites host over WS
            viewer_ws.send_text(
                json.dumps(
                    {
                        "event_id": str(uuid.uuid4()),
                        "type": "session.create",
                        "payload": {"target_device_code": host["device_code"]},
                    }
                )
            )
            created_evt = json.loads(viewer_ws.receive_text())
            assert created_evt["type"] == "session.create"
            session_id = created_evt["session_id"]

            viewer_ws.send_text(
                json.dumps(
                    {
                        "event_id": str(uuid.uuid4()),
                        "type": "session.invite",
                        "session_id": session_id,
                        "payload": {},
                    }
                )
            )
            invite_evt = json.loads(host_ws.receive_text())
            assert invite_evt["type"] == "session.invite"
            assert invite_evt["session_id"] == session_id

            # 4. Host explicitly accepts
            host_ws.send_text(
                json.dumps(
                    {
                        "event_id": str(uuid.uuid4()),
                        "type": "session.accept",
                        "session_id": session_id,
                        "payload": {},
                    }
                )
            )
            accept_evt = json.loads(viewer_ws.receive_text())
            assert accept_evt["type"] == "session.accept"

            # 5. SDP offer, answer, and ICE candidate forwarding between authorized peers
            host_ws.send_text(
                json.dumps(
                    {
                        "event_id": str(uuid.uuid4()),
                        "type": "webrtc.offer",
                        "session_id": session_id,
                        "payload": {"sdp": "v=0\r\no=- 123 2 IN IP4 127.0.0.1\r\n", "sdp_type": "offer"},
                    }
                )
            )
            offer_evt = json.loads(viewer_ws.receive_text())
            assert offer_evt["type"] == "webrtc.offer"
            assert "v=0" in offer_evt["payload"]["sdp"]

            viewer_ws.send_text(
                json.dumps(
                    {
                        "event_id": str(uuid.uuid4()),
                        "type": "webrtc.answer",
                        "session_id": session_id,
                        "payload": {"sdp": "v=0\r\no=- 456 2 IN IP4 127.0.0.1\r\n", "sdp_type": "answer"},
                    }
                )
            )
            answer_evt = json.loads(host_ws.receive_text())
            assert answer_evt["type"] == "webrtc.answer"

            host_ws.send_text(
                json.dumps(
                    {
                        "event_id": str(uuid.uuid4()),
                        "type": "webrtc.ice_candidate",
                        "session_id": session_id,
                        "payload": {
                            "candidate": "candidate:1 1 udp 2122260223 192.168.1.10 50000 typ host",
                            "sdp_mid": "0",
                            "sdp_mline_index": 0,
                        },
                    }
                )
            )
            ice_evt = json.loads(viewer_ws.receive_text())
            assert ice_evt["type"] == "webrtc.ice_candidate"

            # 6. Session termination notifies peer and records ENDED state in DB
            viewer_ws.send_text(
                json.dumps(
                    {
                        "event_id": str(uuid.uuid4()),
                        "type": "session.end",
                        "session_id": session_id,
                        "payload": {"reason": "Viewer closed stream"},
                    }
                )
            )
            end_evt = json.loads(host_ws.receive_text())
            assert end_evt["type"] == "session.end"
            assert end_evt["payload"]["status"] == "ENDED"

            persisted = client.get(
                f"/api/v1/sessions/{session_id}",
                headers={"Authorization": f"Bearer {host['access_token']}"},
            )
            assert persisted.status_code == 200
            assert persisted.json()["session_status"] == "ENDED"

        # 7. After disconnecting, device presence is offline; reconnect restores online presence
        offline_info = client.get(
            f"/api/v1/devices/{host['device_id']}",
            headers={"Authorization": f"Bearer {host['access_token']}"},
        )
        assert offline_info.json()["is_online"] is False

        with client.websocket_connect(
            "/api/v1/signaling/ws",
            headers={"Authorization": f"Bearer {host['device_token']}"},
        ):
            reconnected = client.get(
                f"/api/v1/devices/{host['device_id']}",
                headers={"Authorization": f"Bearer {host['access_token']}"},
            )
            assert reconnected.json()["is_online"] is True


@pytest.mark.asyncio
async def test_live_postgres_and_redis_integration_when_configured() -> None:
    """Runs against real PostgreSQL and Redis when TEST_POSTGRES_URL & TEST_REDIS_URL are supplied (e.g. Docker Compose)."""
    pg_url = os.getenv("TEST_POSTGRES_URL")
    redis_url = os.getenv("TEST_REDIS_URL")
    if not pg_url or not redis_url:
        pytest.skip("Set TEST_POSTGRES_URL and TEST_REDIS_URL to run live PostgreSQL+Redis integration check.")

    settings = Settings(
        app_env="test",
        database_url=pg_url,
        redis_url=redis_url,
        jwt_secret_key="integration-test-secret-key-at-least-32-chars-01",
    )
    db_mgr = DatabaseManager(settings)
    redis_mgr = RedisManager(settings)
    app = create_app(settings=settings, db_manager=db_mgr, redis_manager=redis_mgr)
    try:
        async with AsyncClient(transport=ASGITransport(app=app), base_url="http://test") as ac:
            ready = await ac.get("/api/v1/health/ready")
            assert ready.status_code == 200
            assert ready.json()["postgres"] == "ok"
            assert ready.json()["redis"] == "ok"

            email = f"pgtest-{uuid.uuid4().hex[:8]}@example.com"
            reg = await ac.post("/api/v1/auth/register", json={"email": email, "password": "StrongPassword#2026"})
            assert reg.status_code == 201
            access = reg.json()["access_token"]

            dev = await ac.post(
                "/api/v1/devices/register",
                headers={"Authorization": f"Bearer {access}"},
                json={
                    "device_name": "Docker-Host",
                    "device_fingerprint": f"fp-{uuid.uuid4().hex}",
                    "operating_system": "Linux",
                },
            )
            assert dev.status_code == 201
    finally:
        await redis_mgr.close()
        await db_mgr.dispose()
