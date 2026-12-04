import base64
from dataclasses import dataclass
from datetime import datetime, timedelta, timezone
import hashlib
import hmac

from app.core.config import Settings
from app.core.exceptions import AppError
from app.schemas.ice import IceServerEntry, IceServersResponse


@dataclass(frozen=True, slots=True)
class TemporaryTurnCredentials:
    username: str
    credential: str
    ttl_seconds: int
    expires_at: datetime


def generate_turn_credentials(
    subject: str,
    shared_secret: str,
    ttl_seconds: int,
    now: datetime | None = None,
) -> TemporaryTurnCredentials:
    """Generate coturn REST API time-limited credentials using HMAC-SHA1.

    Format specified by coturn `use-auth-secret`:
      username   = "<unix_expiry_timestamp>:<subject>"
      credential = base64(HMAC-SHA1(key=shared_secret, msg=username))
    """
    cleaned_secret = shared_secret.strip()
    if len(cleaned_secret) < 16:
        raise AppError("TURN_NOT_CONFIGURED", "TURN shared secret is missing or insecure.")

    cleaned_subject = subject.strip()
    if not cleaned_subject or ":" in cleaned_subject:
        cleaned_subject = cleaned_subject.replace(":", "-") or "peer"

    current = now.astimezone(timezone.utc) if now is not None else datetime.now(timezone.utc)
    expires_at = current + timedelta(seconds=ttl_seconds)
    expiry_epoch = int(expires_at.timestamp())
    username = f"{expiry_epoch}:{cleaned_subject}"

    digest = hmac.new(
        cleaned_secret.encode("utf-8"),
        username.encode("utf-8"),
        hashlib.sha1,
    ).digest()
    credential = base64.b64encode(digest).decode("ascii")

    return TemporaryTurnCredentials(
        username=username,
        credential=credential,
        ttl_seconds=ttl_seconds,
        expires_at=expires_at,
    )


def verify_turn_credential(
    username: str,
    credential: str,
    shared_secret: str,
    now_epoch: int | None = None,
) -> bool:
    """Verify a coturn REST temporary username + HMAC-SHA1 credential and reject expired/malformed inputs."""
    if not username or not credential or not shared_secret:
        return False

    parts = username.split(":", 1)
    if len(parts) != 2 or not parts[0].isdigit() or not parts[1]:
        return False

    expiry_epoch = int(parts[0])
    current_epoch = int(datetime.now(timezone.utc).timestamp()) if now_epoch is None else now_epoch
    if expiry_epoch < current_epoch:
        return False

    expected_digest = hmac.new(
        shared_secret.strip().encode("utf-8"),
        username.encode("utf-8"),
        hashlib.sha1,
    ).digest()
    expected_b64 = base64.b64encode(expected_digest).decode("ascii")
    return hmac.compare_digest(credential, expected_b64)


class TurnCredentialService:
    """Builds client ICE server bundles without ever exposing permanent shared secrets."""

    def __init__(self, settings: Settings) -> None:
        self._settings = settings

    def build_ice_servers_response(
        self,
        subject: str,
        include_tls: bool = True,
        now: datetime | None = None,
    ) -> IceServersResponse:
        servers: list[IceServerEntry] = []
        stun_urls = self._settings.stun_urls_list
        if stun_urls:
            servers.append(IceServerEntry(urls=stun_urls))

        turn_urls = list(self._settings.turn_urls_list)
        if include_tls:
            turn_urls.extend(self._settings.turns_urls_list)

        creds = generate_turn_credentials(
            subject=subject,
            shared_secret=self._settings.turn_shared_secret,
            ttl_seconds=self._settings.turn_credential_ttl_seconds,
            now=now,
        )

        turn_enabled = bool(turn_urls)
        if turn_enabled:
            servers.append(
                IceServerEntry(
                    urls=turn_urls,
                    username=creds.username,
                    credential=creds.credential,
                )
            )

        return IceServersResponse(
            ice_servers=servers,
            ttl_seconds=creds.ttl_seconds,
            expires_at=creds.expires_at,
            realm=self._settings.turn_realm,
            turn_enabled=turn_enabled,
        )
