import asyncio
import json
import uuid

from fastapi.testclient import TestClient
import pytest

from app.cache.redis import RedisManager
from app.core.config import Settings
from app.database.base import Base
from app.database.session import DatabaseManager
from app.main import create_app
from app.schemas.signaling import SignalingEnvelope, SignalingEventType
from app.websocket.pubsub import SignalingPubSubBus, sign_routing_packet, verify_routing_packet
from tests.fakes import FakeRedisClient
from tests.integration.test_signaling_and_sessions import _register_user_and_device


def test_pubsub_hmac_signature_and_bounded_queue_dedup() -> None:
    secret = "pubsub-signing-secret-at-least-32-chars-0001"
    env = SignalingEnvelope(
        type=SignalingEventType.WEBRTC_OFFER,
        session_id=uuid.uuid4(),
        payload={"sdp": "v=0", "sdp_type": "offer"},
    )
    pkt = sign_routing_packet("inst-a", "inst-b", uuid.uuid4(), uuid.uuid4(), env, secret)
    assert verify_routing_packet(pkt, secret)

    tampered = pkt.model_copy(update={"target_device_id": uuid.uuid4()})
    assert not verify_routing_packet(tampered, secret)

    settings = Settings(app_env="test", jwt_secret_key=secret, pubsub_queue_maxsize=32)

    async def noop(_p) -> None:
        return None

    bus = SignalingPubSubBus("inst-a", RedisManager(settings, FakeRedisClient()), settings, noop)
    # Bounded queue never grows beyond maxsize=32
    for i in range(40):
        bus._enqueue_raw(f"msg-{i}")
    assert bus._queue.qsize() == 32
    assert bus._dropped_count == 8

    # Deduplication prevents duplicate delivery of same routing_id
    assert bus._claim_routing_id("r-1") is True
    assert bus._claim_routing_id("r-1") is False


@pytest.mark.asyncio
async def test_multi_instance_cross_backend_signaling_over_shared_redis(tmp_path) -> None:
    """Spins up two independent FastAPI backend instances (A & B) sharing DB + Redis Pub/Sub."""
    db_file = tmp_path / "multi_inst.db"
    shared_redis_client = FakeRedisClient()
    settings = Settings(
        app_env="test",
        database_url=f"sqlite+aiosqlite:///{db_file.as_posix()}",
        database_sync_url=f"sqlite:///{db_file.as_posix()}",
        redis_url="redis://localhost:6379/15",
        jwt_secret_key="multi-instance-test-secret-key-at-least-32-01",
    )

    db_a = DatabaseManager(settings)
    db_b = DatabaseManager(settings)
    async with db_a.engine.begin() as conn:
        await conn.run_sync(Base.metadata.create_all)

    app_a = create_app(settings, db_a, RedisManager(settings, client=shared_redis_client))
    app_b = create_app(settings, db_b, RedisManager(settings, client=shared_redis_client))
    assert app_a.state.connection_manager.instance_id != app_b.state.connection_manager.instance_id

    try:
        with TestClient(app_a) as client_a, TestClient(app_b) as client_b:
            host = _register_user_and_device(client_a, "crosshost@example.com", "Host-InstA", "fp-cross-host-001")
            viewer = _register_user_and_device(client_b, "crossviewer@example.com", "Viewer-InstB", "fp-cross-viewer-001")

            # Host connects to Instance A; Viewer connects to Instance B
            with client_a.websocket_connect(
                "/api/v1/signaling/ws",
                headers={"Authorization": f"Bearer {host['device_token']}"},
            ) as host_ws, client_b.websocket_connect(
                "/api/v1/signaling/ws",
                headers={"Authorization": f"Bearer {viewer['device_token']}"},
            ) as viewer_ws:
                # Wait briefly for Redis pubsub subscriber tasks to subscribe
                await asyncio.sleep(0.05)

                # Viewer on Instance B creates session & invites Host on Instance A
                created = client_b.post(
                    "/api/v1/sessions",
                    headers={"Authorization": f"Bearer {viewer['device_token']}"},
                    json={
                        "viewer_device_id": viewer["device_id"],
                        "host_device_code": host["device_code"],
                    },
                )
                assert created.status_code == 201
                session_id = created.json()["id"]

                invite_evt = json.loads(host_ws.receive_text())
                assert invite_evt["type"] == "session.invite"
                assert invite_evt["session_id"] == session_id

                # Host on Instance A accepts -> delivered cross-instance to Viewer on Instance B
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

                # SDP Offer Host(A) -> Viewer(B) and Answer Viewer(B) -> Host(A)
                host_ws.send_text(
                    json.dumps(
                        {
                            "event_id": str(uuid.uuid4()),
                            "type": "webrtc.offer",
                            "session_id": session_id,
                            "payload": {"sdp": "v=0 offer cross-instance", "sdp_type": "offer"},
                        }
                    )
                )
                offer_evt = json.loads(viewer_ws.receive_text())
                assert offer_evt["type"] == "webrtc.offer"
                assert "cross-instance" in offer_evt["payload"]["sdp"]

                viewer_ws.send_text(
                    json.dumps(
                        {
                            "event_id": str(uuid.uuid4()),
                            "type": "webrtc.answer",
                            "session_id": session_id,
                            "payload": {"sdp": "v=0 answer cross-instance", "sdp_type": "answer"},
                        }
                    )
                )
                answer_evt = json.loads(host_ws.receive_text())
                assert answer_evt["type"] == "webrtc.answer"

                # Unauthorized foreign packet targeting Host via tampered PubSub signature is blocked
                rogue_env = SignalingEnvelope(
                    type=SignalingEventType.WEBRTC_OFFER,
                    session_id=uuid.UUID(session_id),
                    payload={"sdp": "v=0 forged-pubsub", "sdp_type": "offer"},
                )
                bad_pkt = sign_routing_packet(
                    "rogue-inst",
                    app_a.state.connection_manager.instance_id,
                    uuid.UUID(host["device_id"]),
                    uuid.UUID(host_ws_uid := created.json()["host_device_id"]),  # intentionally wrong user UUID!
                    rogue_env,
                    settings.jwt_secret_key,
                )
                _ = host_ws_uid
                await shared_redis_client.publish(
                    app_a.state.connection_manager._pubsub.instance_channel,
                    bad_pkt.model_dump_json(),
                )

                # Viewer ends session -> Host receives session.end (NOT the rogue packet)
                viewer_ws.send_text(
                    json.dumps(
                        {
                            "event_id": str(uuid.uuid4()),
                            "type": "session.end",
                            "session_id": session_id,
                            "payload": {"reason": "Done cross-instance"},
                        }
                    )
                )
                end_evt = json.loads(host_ws.receive_text())
                assert end_evt["type"] == "session.end"
    finally:
        await db_a.dispose()
        await db_b.dispose()
