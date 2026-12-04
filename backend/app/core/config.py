from functools import lru_cache
from typing import Literal

from pydantic import Field, field_validator
from pydantic_settings import BaseSettings, SettingsConfigDict


_INSECURE_PLACEHOLDER_MARKERS = (
    "change_me",
    "dev-only",
    "secret",
    "placeholder",
    "default",
)


class Settings(BaseSettings):
    """Environment-driven application settings. Never hardcode production secrets."""

    model_config = SettingsConfigDict(
        env_file=".env",
        env_file_encoding="utf-8",
        case_sensitive=False,
        extra="ignore",
    )

    app_name: str = "RemoteX Signaling Backend"
    app_env: Literal["development", "staging", "production", "test"] = "development"
    app_version: str = "0.6.0"
    debug: bool = False
    log_level: str = "INFO"

    host: str = "0.0.0.0"
    port: int = 8000
    allowed_origins: str = "http://localhost:3000,http://127.0.0.1:3000"
    ws_allowed_origins: str = "http://localhost:3000,http://127.0.0.1:3000,app://remotex"
    allow_empty_ws_origin: bool = True  # Native desktop WebSocket clients often omit Origin header

    database_url: str = Field(
        default="postgresql+asyncpg://remotex:remotex_dev_only_change_me@localhost:5432/remotex"
    )
    database_sync_url: str = Field(
        default="postgresql+psycopg://remotex:remotex_dev_only_change_me@localhost:5432/remotex"
    )
    db_pool_size: int = 10
    db_max_overflow: int = 20

    redis_url: str = Field(default="redis://localhost:6379/0")

    jwt_secret_key: str = Field(
        default="dev-only-jwt-secret-replace-before-staging-or-production-32bytes"
    )
    jwt_algorithm: str = "HS256"
    jwt_issuer: str = "remotex-backend"
    jwt_audience: str = "remotex-clients"
    access_token_expire_minutes: int = Field(default=15, ge=1, le=120)
    refresh_token_expire_days: int = Field(default=14, ge=1, le=90)
    device_token_expire_minutes: int = Field(default=60, ge=5, le=1440)

    presence_ttl_seconds: int = Field(default=45, ge=10, le=300)
    session_invite_ttl_seconds: int = Field(default=60, ge=15, le=300)
    session_state_ttl_seconds: int = Field(default=14400, ge=60, le=86400)
    heartbeat_interval_seconds: int = Field(default=15, ge=5, le=60)
    heartbeat_timeout_seconds: int = Field(default=45, ge=15, le=180)
    ws_max_message_bytes: int = Field(default=65536, ge=4096, le=262144)
    ws_rate_limit_max_events: int = Field(default=120, ge=10, le=1000)
    ws_rate_limit_window_seconds: int = Field(default=10, ge=1, le=60)

    auth_rate_limit_max_requests: int = Field(default=20, ge=5, le=500)
    auth_rate_limit_window_seconds: int = Field(default=60, ge=5, le=3600)
    api_rate_limit_max_requests: int = Field(default=120, ge=10, le=5000)
    api_rate_limit_window_seconds: int = Field(default=60, ge=5, le=3600)

    require_wss_in_production: bool = True
    tls_cert_file: str = ""
    tls_key_file: str = ""

    # Milestone 7: STUN / TURN (coturn REST HMAC-SHA1) & Redis Pub/Sub
    stun_server_urls: str = "stun:127.0.0.1:3478,stun:stun.l.google.com:19302"
    turn_server_urls: str = "turn:127.0.0.1:3478?transport=udp,turn:127.0.0.1:3478?transport=tcp"
    turns_server_urls: str = ""
    turn_shared_secret: str = Field(
        default="dev-only-turn-shared-secret-replace-before-prod-32b"
    )
    turn_realm: str = "remotex.local"
    turn_credential_ttl_seconds: int = Field(default=600, ge=30, le=86400)
    pubsub_channel_prefix: str = "remotex:signaling"
    pubsub_queue_maxsize: int = Field(default=512, ge=32, le=10000)

    @field_validator("jwt_secret_key")
    @classmethod
    def validate_secret_length(cls, value: str) -> str:
        if len(value.strip()) < 32:
            raise ValueError("JWT_SECRET_KEY must be at least 32 characters long.")
        return value

    def validate_runtime_security(self) -> None:
        if self.app_env in ("staging", "production"):
            lowered = self.jwt_secret_key.lower()
            if any(marker in lowered for marker in _INSECURE_PLACEHOLDER_MARKERS):
                raise ValueError(
                    "Production/staging deployment cannot use a placeholder JWT_SECRET_KEY."
                )
            turn_lowered = self.turn_shared_secret.lower()
            if len(self.turn_shared_secret.strip()) < 24 or any(
                marker in turn_lowered for marker in _INSECURE_PLACEHOLDER_MARKERS
            ):
                raise ValueError(
                    "Production/staging deployment cannot use a placeholder or short TURN_SHARED_SECRET."
                )

    @property
    def stun_urls_list(self) -> list[str]:
        return [u.strip() for u in self.stun_server_urls.split(",") if u.strip()]

    @property
    def turn_urls_list(self) -> list[str]:
        return [u.strip() for u in self.turn_server_urls.split(",") if u.strip()]

    @property
    def turns_urls_list(self) -> list[str]:
        return [u.strip() for u in self.turns_server_urls.split(",") if u.strip()]

    @property
    def cors_origins_list(self) -> list[str]:
        return [o.strip() for o in self.allowed_origins.split(",") if o.strip()]

    @property
    def ws_allowed_origins_list(self) -> list[str]:
        return [o.strip() for o in self.ws_allowed_origins.split(",") if o.strip()]


@lru_cache
def get_settings() -> Settings:
    settings = Settings()
    settings.validate_runtime_security()
    return settings
