from dataclasses import dataclass
from datetime import datetime, timedelta, timezone
import hashlib
import hmac
import secrets
import uuid

from argon2 import PasswordHasher
from argon2.exceptions import InvalidHashError, VerifyMismatchError
import jwt
from jwt import InvalidTokenError

from app.core.config import Settings
from app.core.exceptions import AuthenticationError


_password_hasher = PasswordHasher(
    time_cost=3,
    memory_cost=65536,
    parallelism=2,
    hash_len=32,
    salt_len=16,
)


def hash_secret(plain: str) -> str:
    """Hash a password or device secret with Argon2id."""
    return _password_hasher.hash(plain)


def verify_secret(plain: str, hashed: str) -> bool:
    """Constant-time Argon2id verification against stored hash."""
    if not plain or not hashed:
        return False
    try:
        return _password_hasher.verify(hashed, plain)
    except (VerifyMismatchError, InvalidHashError):
        return False


def hash_refresh_token(raw_token: str) -> str:
    """Deterministic SHA-256 hex digest for storing refresh token lookup hashes."""
    return hashlib.sha256(raw_token.encode("utf-8")).hexdigest()


def generate_opaque_token(num_bytes: int = 48) -> str:
    return secrets.token_urlsafe(num_bytes)


def generate_device_code() -> str:
    """Generate a formatted 9-digit device address (e.g. 482-910-374)."""
    digits = f"{secrets.randbelow(900_000_000) + 100_000_000}"
    return f"{digits[0:3]}-{digits[3:6]}-{digits[6:9]}"


def constant_time_equals(a: str, b: str) -> bool:
    return hmac.compare_digest(a.encode("utf-8"), b.encode("utf-8"))


@dataclass(frozen=True, slots=True)
class AuthenticatedPrincipal:
    user_id: uuid.UUID
    token_type: str
    jti: str
    device_id: uuid.UUID | None = None


def create_access_token(user_id: uuid.UUID, settings: Settings) -> tuple[str, int]:
    now = datetime.now(timezone.utc)
    expires_delta = timedelta(minutes=settings.access_token_expire_minutes)
    exp = now + expires_delta
    payload = {
        "sub": str(user_id),
        "token_type": "access",
        "jti": str(uuid.uuid4()),
        "iss": settings.jwt_issuer,
        "aud": settings.jwt_audience,
        "iat": int(now.timestamp()),
        "exp": int(exp.timestamp()),
    }
    token = jwt.encode(payload, settings.jwt_secret_key, algorithm=settings.jwt_algorithm)
    return token, int(expires_delta.total_seconds())


def create_device_token(
    user_id: uuid.UUID, device_id: uuid.UUID, settings: Settings
) -> tuple[str, int]:
    now = datetime.now(timezone.utc)
    expires_delta = timedelta(minutes=settings.device_token_expire_minutes)
    exp = now + expires_delta
    payload = {
        "sub": str(user_id),
        "device_id": str(device_id),
        "token_type": "device",
        "jti": str(uuid.uuid4()),
        "iss": settings.jwt_issuer,
        "aud": settings.jwt_audience,
        "iat": int(now.timestamp()),
        "exp": int(exp.timestamp()),
    }
    token = jwt.encode(payload, settings.jwt_secret_key, algorithm=settings.jwt_algorithm)
    return token, int(expires_delta.total_seconds())


def decode_and_validate_token(
    token: str,
    settings: Settings,
    allowed_types: tuple[str, ...] = ("access",),
) -> AuthenticatedPrincipal:
    try:
        payload = jwt.decode(
            token,
            settings.jwt_secret_key,
            algorithms=[settings.jwt_algorithm],
            issuer=settings.jwt_issuer,
            audience=settings.jwt_audience,
            options={"require": ["exp", "iat", "iss", "aud", "sub", "jti", "token_type"]},
        )
    except InvalidTokenError as exc:
        raise AuthenticationError(
            code="TOKEN_INVALID",
            message="Authentication token is invalid or expired.",
        ) from exc

    token_type = payload.get("token_type")
    if token_type not in allowed_types:
        raise AuthenticationError(
            code="TOKEN_TYPE_INVALID",
            message="Token type is not permitted for this operation.",
        )

    try:
        user_id = uuid.UUID(str(payload["sub"]))
        device_raw = payload.get("device_id")
        device_id = uuid.UUID(str(device_raw)) if device_raw else None
    except ValueError as exc:
        raise AuthenticationError(
            code="TOKEN_CLAIMS_INVALID",
            message="Token subject claims are malformed.",
        ) from exc

    return AuthenticatedPrincipal(
        user_id=user_id,
        token_type=str(token_type),
        jti=str(payload["jti"]),
        device_id=device_id,
    )
