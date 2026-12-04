import pytest
from sqlalchemy import inspect
from sqlalchemy.ext.asyncio import create_async_engine

from app.database.base import Base
import app.models  # noqa: F401
from app.models.session import SessionStatus


def test_orm_metadata_defines_required_tables_and_foreign_keys() -> None:
    tables = Base.metadata.tables
    assert {"users", "refresh_tokens", "devices", "sessions"}.issubset(tables.keys())

    devices_fks = {fk.column.table.name for fk in tables["devices"].foreign_keys}
    assert "users" in devices_fks

    sessions_fks = {fk.column.table.name for fk in tables["sessions"].foreign_keys}
    assert "devices" in sessions_fks

    # Security checks: no password plaintext column, no sensitive session secrets stored
    user_cols = set(tables["users"].columns.keys())
    assert "password_hash" in user_cols
    assert "password" not in user_cols

    session_cols = set(tables["sessions"].columns.keys())
    assert "session_auth_token" not in session_cols
    assert "sdp" not in session_cols

    device_cols = set(tables["devices"].columns.keys())
    assert "is_trusted" in device_cols
    assert "device_secret_hash" in device_cols
    assert "device_secret" not in device_cols


@pytest.mark.asyncio
async def test_database_schema_creates_cleanly() -> None:
    engine = create_async_engine("sqlite+aiosqlite:///:memory:")
    async with engine.begin() as conn:
        await conn.run_sync(Base.metadata.create_all)

        def check(sync_conn):
            insp = inspect(sync_conn)
            return set(insp.get_table_names())

        created = await conn.run_sync(check)
        assert {"users", "refresh_tokens", "devices", "sessions"}.issubset(created)
    await engine.dispose()
    assert SessionStatus.CREATED.value == "CREATED"
