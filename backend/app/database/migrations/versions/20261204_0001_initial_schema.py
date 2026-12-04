"""Initial RemoteX M6 schema: users, refresh_tokens, devices, sessions.

Revision ID: 20261204_0001
Revises:
Create Date: 2026-12-04 17:15:00+00:00
"""

from typing import Sequence, Union

from alembic import op
import sqlalchemy as sa


revision: str = "20261204_0001"
down_revision: Union[str, None] = None
branch_labels: Union[str, Sequence[str], None] = None
depends_on: Union[str, Sequence[str], None] = None


def upgrade() -> None:
    op.create_table(
        "users",
        sa.Column("id", sa.Uuid(), nullable=False),
        sa.Column("email", sa.String(length=320), nullable=False),
        sa.Column("password_hash", sa.String(length=512), nullable=False),
        sa.Column("is_active", sa.Boolean(), nullable=False, server_default=sa.text("true")),
        sa.Column("created_at", sa.DateTime(timezone=True), nullable=False),
        sa.Column("updated_at", sa.DateTime(timezone=True), nullable=False),
        sa.PrimaryKeyConstraint("id", name=op.f("pk_users")),
    )
    op.create_index(op.f("ix_users_email"), "users", ["email"], unique=True)

    op.create_table(
        "refresh_tokens",
        sa.Column("id", sa.Uuid(), nullable=False),
        sa.Column("user_id", sa.Uuid(), nullable=False),
        sa.Column("token_hash", sa.String(length=128), nullable=False),
        sa.Column("family_id", sa.Uuid(), nullable=False),
        sa.Column("expires_at", sa.DateTime(timezone=True), nullable=False),
        sa.Column("revoked_at", sa.DateTime(timezone=True), nullable=True),
        sa.Column("replaced_by_id", sa.Uuid(), nullable=True),
        sa.Column("created_at", sa.DateTime(timezone=True), nullable=False),
        sa.ForeignKeyConstraint(["user_id"], ["users.id"], name=op.f("fk_refresh_tokens_user_id_users"), ondelete="CASCADE"),
        sa.PrimaryKeyConstraint("id", name=op.f("pk_refresh_tokens")),
    )
    op.create_index(op.f("ix_refresh_tokens_family_id"), "refresh_tokens", ["family_id"], unique=False)
    op.create_index(op.f("ix_refresh_tokens_token_hash"), "refresh_tokens", ["token_hash"], unique=True)
    op.create_index("ix_refresh_tokens_user_family", "refresh_tokens", ["user_id", "family_id"], unique=False)
    op.create_index(op.f("ix_refresh_tokens_user_id"), "refresh_tokens", ["user_id"], unique=False)

    op.create_table(
        "devices",
        sa.Column("id", sa.Uuid(), nullable=False),
        sa.Column("user_id", sa.Uuid(), nullable=False),
        sa.Column("device_code", sa.String(length=32), nullable=False),
        sa.Column("device_name", sa.String(length=128), nullable=False),
        sa.Column("device_fingerprint", sa.String(length=128), nullable=False),
        sa.Column("device_secret_hash", sa.String(length=512), nullable=False),
        sa.Column("operating_system", sa.String(length=64), nullable=False),
        sa.Column("is_trusted", sa.Boolean(), nullable=False, server_default=sa.text("false")),
        sa.Column("is_revoked", sa.Boolean(), nullable=False, server_default=sa.text("false")),
        sa.Column("last_seen_at", sa.DateTime(timezone=True), nullable=True),
        sa.Column("is_online", sa.Boolean(), nullable=False, server_default=sa.text("false")),
        sa.Column("created_at", sa.DateTime(timezone=True), nullable=False),
        sa.ForeignKeyConstraint(["user_id"], ["users.id"], name=op.f("fk_devices_user_id_users"), ondelete="CASCADE"),
        sa.PrimaryKeyConstraint("id", name=op.f("pk_devices")),
        sa.UniqueConstraint("user_id", "device_fingerprint", name="uq_devices_user_fingerprint"),
    )
    op.create_index(op.f("ix_devices_device_code"), "devices", ["device_code"], unique=True)
    op.create_index(op.f("ix_devices_device_fingerprint"), "devices", ["device_fingerprint"], unique=False)
    op.create_index(op.f("ix_devices_user_id"), "devices", ["user_id"], unique=False)
    op.create_index("ix_devices_user_online", "devices", ["user_id", "is_online"], unique=False)

    op.create_table(
        "sessions",
        sa.Column("id", sa.Uuid(), nullable=False),
        sa.Column("host_device_id", sa.Uuid(), nullable=False),
        sa.Column("viewer_device_id", sa.Uuid(), nullable=False),
        sa.Column("session_status", sa.String(length=24), nullable=False),
        sa.Column("created_at", sa.DateTime(timezone=True), nullable=False),
        sa.Column("expires_at", sa.DateTime(timezone=True), nullable=True),
        sa.Column("started_at", sa.DateTime(timezone=True), nullable=True),
        sa.Column("ended_at", sa.DateTime(timezone=True), nullable=True),
        sa.Column("ended_reason", sa.String(length=256), nullable=True),
        sa.ForeignKeyConstraint(["host_device_id"], ["devices.id"], name=op.f("fk_sessions_host_device_id_devices"), ondelete="CASCADE"),
        sa.ForeignKeyConstraint(["viewer_device_id"], ["devices.id"], name=op.f("fk_sessions_viewer_device_id_devices"), ondelete="CASCADE"),
        sa.PrimaryKeyConstraint("id", name=op.f("pk_sessions")),
    )
    op.create_index(op.f("ix_sessions_host_device_id"), "sessions", ["host_device_id"], unique=False)
    op.create_index("ix_sessions_host_status", "sessions", ["host_device_id", "session_status"], unique=False)
    op.create_index(op.f("ix_sessions_session_status"), "sessions", ["session_status"], unique=False)
    op.create_index(op.f("ix_sessions_viewer_device_id"), "sessions", ["viewer_device_id"], unique=False)
    op.create_index("ix_sessions_viewer_status", "sessions", ["viewer_device_id", "session_status"], unique=False)


def downgrade() -> None:
    op.drop_index("ix_sessions_viewer_status", table_name="sessions")
    op.drop_index(op.f("ix_sessions_viewer_device_id"), table_name="sessions")
    op.drop_index(op.f("ix_sessions_session_status"), table_name="sessions")
    op.drop_index("ix_sessions_host_status", table_name="sessions")
    op.drop_index(op.f("ix_sessions_host_device_id"), table_name="sessions")
    op.drop_table("sessions")

    op.drop_index("ix_devices_user_online", table_name="devices")
    op.drop_index(op.f("ix_devices_user_id"), table_name="devices")
    op.drop_index(op.f("ix_devices_device_fingerprint"), table_name="devices")
    op.drop_index(op.f("ix_devices_device_code"), table_name="devices")
    op.drop_table("devices")

    op.drop_index(op.f("ix_refresh_tokens_user_id"), table_name="refresh_tokens")
    op.drop_index("ix_refresh_tokens_user_family", table_name="refresh_tokens")
    op.drop_index(op.f("ix_refresh_tokens_token_hash"), table_name="refresh_tokens")
    op.drop_index(op.f("ix_refresh_tokens_family_id"), table_name="refresh_tokens")
    op.drop_table("refresh_tokens")

    op.drop_index(op.f("ix_users_email"), table_name="users")
    op.drop_table("users")
