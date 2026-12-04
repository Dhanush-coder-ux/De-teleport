import asyncio
import hashlib
import hmac
import json
import os
import secrets
import socket
import struct
import threading
import time
import uuid

import httpx
import pytest
import uvicorn
import websockets

from app.cache.redis import RedisManager
from app.core.config import Settings
from app.database.session import DatabaseManager
from app.main import create_app


def _find_free_port() -> int:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as s:
        s.bind(("127.0.0.1", 0))
        return int(s.getsockname()[1])


def _stun_attr(attr_type: int, value: bytes) -> bytes:
    pad = (4 - (len(value) % 4)) % 4
    return struct.pack("!HH", attr_type, len(value)) + value + (b"\x00" * pad)


def _stun_msg(msg_type: int, tid: bytes, attrs: bytes) -> bytes:
    return struct.pack("!HHI12s", msg_type, len(attrs), 0x2112A442, tid) + attrs


def _parse_stun_attrs(packet: bytes) -> tuple[int, dict[int, bytes]]:
    msg_type, length, _cookie, _tid = struct.unpack("!HHI12s", packet[:20])
    attrs: dict[int, bytes] = {}
    idx = 20
    end = min(len(packet), 20 + length)
    while idx + 4 <= end:
        atype, alen = struct.unpack("!HH", packet[idx : idx + 4])
        idx += 4
        attrs[atype] = packet[idx : idx + alen]
        pad = (4 - (alen % 4)) % 4
        idx += alen + pad
    return msg_type, attrs


def _turn_allocate_probe(host: str, port: int, realm: str, username: str, credential: str) -> tuple[int, dict[int, bytes]]:
    """Executes RFC 5766 two-step TURN Allocate (0x0003) over UDP and returns final STUN message type & attributes."""
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.settimeout(3.0)
    try:
        # Step 1: Unauthenticated Allocate -> expect 401 with NONCE & REALM
        tid1 = secrets.token_bytes(12)
        req1 = _stun_msg(0x0003, tid1, _stun_attr(0x0019, struct.pack("!I", 17 << 24)))  # REQUESTED-TRANSPORT UDP (17)
        sock.sendto(req1, (host, port))
        resp1, _ = sock.recvfrom(2048)
        type1, attrs1 = _parse_stun_attrs(resp1)
        assert type1 == 0x0113  # Allocate Error Response
        nonce = attrs1[0x0015]
        srv_realm = attrs1.get(0x0014, realm.encode("utf-8"))

        # Step 2: Authenticated Allocate with HMAC-SHA1 MESSAGE-INTEGRITY (key = MD5(user:realm:password))
        tid2 = secrets.token_bytes(12)
        body = (
            _stun_attr(0x0019, struct.pack("!I", 17 << 24))
            + _stun_attr(0x0006, username.encode("utf-8"))
            + _stun_attr(0x0014, srv_realm)
            + _stun_attr(0x0015, nonce)
        )
        # RFC 5389 Section 15.4: length field includes the 24-byte MESSAGE-INTEGRITY attribute
        key = hashlib.md5(username.encode("utf-8") + b":" + srv_realm + b":" + credential.encode("utf-8")).digest()
        header_with_mi_len = struct.pack("!HHI12s", 0x0003, len(body) + 24, 0x2112A442, tid2)
        integrity = hmac.new(key, header_with_mi_len + body, hashlib.sha1).digest()
        req2 = header_with_mi_len + body + _stun_attr(0x0008, integrity)

        sock.sendto(req2, (host, port))
        resp2, _ = sock.recvfrom(2048)
        return _parse_stun_attrs(resp2)
    finally:
        sock.close()


class _ServerRunner:
    def __init__(self, app, port: int) -> None:
        self.config = uvicorn.Config(app, host="127.0.0.1", port=port, log_level="warning")
        self.server = uvicorn.Server(self.config)
        self.thread = threading.Thread(target=self.server.run, daemon=True)

    def start(self) -> None:
        self.thread.start()
        deadline = time.monotonic() + 10.0
        while not self.server.started and time.monotonic() < deadline:
            time.sleep(0.05)

    def stop(self) -> None:
        self.server.should_exit = True
        self.thread.join(timeout=5.0)


@pytest.mark.asyncio
async def test_live_docker_multi_instance_pubsub_and_coturn_allocation() -> None:
    """Runs against real Docker PostgreSQL, Redis, and Coturn when env vars are set."""
    pg_url = os.getenv("TEST_POSTGRES_URL")
    redis_url = os.getenv("TEST_REDIS_URL")
    coturn_host = os.getenv("TEST_COTURN_HOST")
    coturn_port = int(os.getenv("TEST_COTURN_PORT", "3478"))
    if not pg_url or not redis_url:
        pytest.skip("Set TEST_POSTGRES_URL and TEST_REDIS_URL to run live multi-instance Docker integration tests.")

    turn_secret = os.getenv("TURN_SHARED_SECRET", "dev-only-turn-shared-secret-replace-before-prod-32b")
    port_a = _find_free_port()
    port_b = _find_free_port()
    settings_a = Settings(
        app_env="test",
        database_url=pg_url,
        redis_url=redis_url,
        jwt_secret_key="docker-multi-instance-jwt-signing-secret-32b",
        turn_shared_secret=turn_secret,
        turn_realm=os.getenv("TURN_REALM", "remotex.local"),
        port=port_a,
    )
    settings_b = Settings(
        app_env="test",
        database_url=pg_url,
        redis_url=redis_url,
        jwt_secret_key="docker-multi-instance-jwt-signing-secret-32b",
        turn_shared_secret=turn_secret,
        turn_realm=os.getenv("TURN_REALM", "remotex.local"),
        port=port_b,
    )

    app_a = create_app(settings_a, DatabaseManager(settings_a), RedisManager(settings_a))
    app_b = create_app(settings_b, DatabaseManager(settings_b), RedisManager(settings_b))
    runner_a = _ServerRunner(app_a, port_a)
    runner_b = _ServerRunner(app_b, port_b)
    runner_a.start()
    runner_b.start()

    try:
        async with httpx.AsyncClient(timeout=10.0) as http:
            suffix = uuid.uuid4().hex[:8]
            host_reg = await http.post(
                f"http://127.0.0.1:{port_a}/api/v1/auth/register",
                json={"email": f"mi_host_{suffix}@example.com", "password": "StrongPassword#2026"},
            )
            viewer_reg = await http.post(
                f"http://127.0.0.1:{port_b}/api/v1/auth/register",
                json={"email": f"mi_viewer_{suffix}@example.com", "password": "StrongPassword#2026"},
            )
            assert host_reg.status_code == 201
            assert viewer_reg.status_code == 201
            host_access = host_reg.json()["access_token"]
            viewer_access = viewer_reg.json()["access_token"]

            h_dev = await http.post(
                f"http://127.0.0.1:{port_a}/api/v1/devices/register",
                headers={"Authorization": f"Bearer {host_access}"},
                json={"device_name": "InstA-Host", "device_fingerprint": f"fp-ha-{suffix}", "operating_system": "Linux"},
            )
            v_dev = await http.post(
                f"http://127.0.0.1:{port_b}/api/v1/devices/register",
                headers={"Authorization": f"Bearer {viewer_access}"},
                json={"device_name": "InstB-Viewer", "device_fingerprint": f"fp-vb-{suffix}", "operating_system": "Linux"},
            )
            assert h_dev.status_code == 201 and v_dev.status_code == 201

            h_tok = (
                await http.post(
                    f"http://127.0.0.1:{port_a}/api/v1/devices/token",
                    json={"device_id": h_dev.json()["device"]["id"], "device_secret": h_dev.json()["device_secret"]},
                )
            ).json()["device_token"]
            v_tok = (
                await http.post(
                    f"http://127.0.0.1:{port_b}/api/v1/devices/token",
                    json={"device_id": v_dev.json()["device"]["id"], "device_secret": v_dev.json()["device_secret"]},
                )
            ).json()["device_token"]

            # Retrieve temporary HMAC-SHA1 TURN credentials from Instance B
            ice_resp = await http.post(
                f"http://127.0.0.1:{port_b}/api/v1/ice-servers",
                headers={"Authorization": f"Bearer {v_tok}"},
            )
            assert ice_resp.status_code == 200
            ice_data = ice_resp.json()
            turn_entry = next(s for s in ice_data["ice_servers"] if s["credential"] is not None)

            # Live Coturn TURN Allocate verification with real HMAC-SHA1 temporary credentials
            if coturn_host:
                resp_type, attrs = _turn_allocate_probe(
                    coturn_host,
                    coturn_port,
                    ice_data["realm"],
                    turn_entry["username"],
                    turn_entry["credential"],
                )
                assert resp_type == 0x0103, f"Expected TURN Allocate Success (0x0103), got {hex(resp_type)}"
                assert 0x0016 in attrs  # XOR-RELAYED-ADDRESS returned by real coturn

                # Verify bogus credentials fail authentication against live coturn
                bad_type, _ = _turn_allocate_probe(
                    coturn_host,
                    coturn_port,
                    ice_data["realm"],
                    turn_entry["username"],
                    "invalid-credential==",
                )
                assert bad_type == 0x0113

            async with (
                websockets.connect(
                    f"ws://127.0.0.1:{port_a}/api/v1/signaling/ws",
                    additional_headers={"Authorization": f"Bearer {h_tok}"},
                ) as host_ws,
                websockets.connect(
                    f"ws://127.0.0.1:{port_b}/api/v1/signaling/ws",
                    additional_headers={"Authorization": f"Bearer {v_tok}"},
                ) as viewer_ws,
            ):
                await asyncio.sleep(0.15)

                # Viewer on Instance B invites Host on Instance A
                sess = await http.post(
                    f"http://127.0.0.1:{port_b}/api/v1/sessions",
                    headers={"Authorization": f"Bearer {v_tok}"},
                    json={
                        "viewer_device_id": v_dev.json()["device"]["id"],
                        "host_device_code": h_dev.json()["device"]["device_code"],
                    },
                )
                assert sess.status_code == 201
                sid = sess.json()["id"]

                inv = json.loads(await asyncio.wait_for(host_ws.recv(), timeout=5.0))
                assert inv["type"] == "session.invite"
                assert inv["session_id"] == sid

                await host_ws.send(json.dumps({"event_id": str(uuid.uuid4()), "type": "session.accept", "session_id": sid, "payload": {}}))
                acc = json.loads(await asyncio.wait_for(viewer_ws.recv(), timeout=5.0))
                assert acc["type"] == "session.accept"

                await host_ws.send(json.dumps({"event_id": str(uuid.uuid4()), "type": "webrtc.offer", "session_id": sid, "payload": {"sdp": "v=0 offer real redis", "sdp_type": "offer"}}))
                offer = json.loads(await asyncio.wait_for(viewer_ws.recv(), timeout=5.0))
                assert offer["type"] == "webrtc.offer"

                await viewer_ws.send(json.dumps({"event_id": str(uuid.uuid4()), "type": "webrtc.ice_candidate", "session_id": sid, "payload": {"candidate": "candidate:1 1 udp 100 127.0.0.1 49165 typ relay", "sdp_mid": "0", "sdp_mline_index": 0}}))
                ice_msg = json.loads(await asyncio.wait_for(host_ws.recv(), timeout=5.0))
                assert ice_msg["type"] == "webrtc.ice_candidate"

                # Clean session end routed across instances
                await viewer_ws.send(json.dumps({"event_id": str(uuid.uuid4()), "type": "session.end", "session_id": sid, "payload": {"reason": "Docker multi-instance test complete"}}))
                end_msg = json.loads(await asyncio.wait_for(host_ws.recv(), timeout=5.0))
                assert end_msg["type"] == "session.end"
    finally:
        runner_a.stop()
        runner_b.stop()
