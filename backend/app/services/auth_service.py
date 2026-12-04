from datetime import datetime, timedelta, timezone
import logging
import uuid

from sqlalchemy.ext.asyncio import AsyncSession

from app.core.config import Settings
from app.core.exceptions import AuthenticationError, ConflictError
from app.core.security import (
    create_access_token,
    generate_opaque_token,
    hash_refresh_token,
    hash_secret,
    verify_secret,
)
from app.models.user import RefreshToken, User
from app.repositories.user_repository import UserRepository
from app.schemas.auth import AuthTokenResponse, UserResponse

logger = logging.getLogger(__name__)


def _to_user_response(user: User) -> UserResponse:
    return UserResponse(
        id=user.id,
        email=user.email,
        is_active=user.is_active,
        created_at=user.created_at,
    )


class AuthService:
    """Handles account registration, Argon2id verification, JWT access tokens, and refresh token rotation."""

    def __init__(self, db: AsyncSession, settings: Settings) -> None:
        self._db = db
        self._settings = settings
        self._users = UserRepository(db)

    async def register_user(self, email: str, password: str) -> AuthTokenResponse:
        existing = await self._users.get_by_email(email)
        if existing is not None:
            raise ConflictError("EMAIL_EXISTS", "An account with this email already exists.")

        password_hash = hash_secret(password)
        user = await self._users.create_user(email=email, password_hash=password_hash)
        tokens = await self._issue_token_pair(user)
        await self._db.commit()
        logger.info("Registered user account %s", user.id)
        return tokens

    async def login_user(self, email: str, password: str) -> AuthTokenResponse:
        user = await self._users.get_by_email(email)
        if user is None or not verify_secret(password, user.password_hash):
            raise AuthenticationError("INVALID_CREDENTIALS", "Invalid email or password.")
        if not user.is_active:
            raise AuthenticationError("ACCOUNT_DISABLED", "This user account is deactivated.")

        tokens = await self._issue_token_pair(user)
        await self._db.commit()
        logger.info("Authenticated user account %s", user.id)
        return tokens

    async def refresh_session(self, raw_refresh_token: str) -> AuthTokenResponse:
        token_hash = hash_refresh_token(raw_refresh_token)
        existing: RefreshToken | None = await self._users.get_refresh_token_by_hash(token_hash)
        if existing is None:
            raise AuthenticationError("REFRESH_INVALID", "Refresh token is invalid.")

        now = datetime.now(timezone.utc)
        expires_at = (
            existing.expires_at
            if existing.expires_at.tzinfo is not None
            else existing.expires_at.replace(tzinfo=timezone.utc)
        )

        # Replay detection: reuse of a revoked/rotated token compromises the token family
        if existing.revoked_at is not None:
            await self._users.revoke_token_family(existing.family_id)
            await self._db.commit()
            logger.warning(
                "Refresh token replay detected for user %s family %s — revoked family",
                existing.user_id,
                existing.family_id,
            )
            raise AuthenticationError(
                "REFRESH_REPLAY_DETECTED",
                "Refresh token has already been rotated or revoked.",
            )

        if expires_at <= now:
            await self._users.revoke_token_family(existing.family_id)
            await self._db.commit()
            raise AuthenticationError("REFRESH_EXPIRED", "Refresh token has expired.")

        user = await self._users.get_by_id(existing.user_id)
        if user is None or not user.is_active:
            await self._users.revoke_token_family(existing.family_id)
            await self._db.commit()
            raise AuthenticationError("ACCOUNT_DISABLED", "Account is unavailable.")

        raw_new_refresh = generate_opaque_token(48)
        new_hash = hash_refresh_token(raw_new_refresh)
        new_expires = now + timedelta(days=self._settings.refresh_token_expire_days)
        new_record = await self._users.create_refresh_token(
            user_id=user.id,
            token_hash=new_hash,
            family_id=existing.family_id,
            expires_at=new_expires,
        )
        await self._users.mark_refresh_token_rotated(existing.id, new_record.id)
        access_token, expires_in = create_access_token(user.id, self._settings)
        await self._db.commit()

        return AuthTokenResponse(
            access_token=access_token,
            refresh_token=raw_new_refresh,
            expires_in=expires_in,
            user=_to_user_response(user),
        )

    async def logout(
        self,
        user_id: uuid.UUID,
        raw_refresh_token: str | None = None,
        revoke_all: bool = False,
    ) -> None:
        if revoke_all or not raw_refresh_token:
            await self._users.revoke_all_user_tokens(user_id)
            await self._db.commit()
            logger.info("Revoked all refresh tokens for user %s", user_id)
            return

        token_hash = hash_refresh_token(raw_refresh_token)
        record = await self._users.get_refresh_token_by_hash(token_hash)
        if record is not None and record.user_id == user_id:
            await self._users.revoke_token_family(record.family_id)
            await self._db.commit()
            logger.info("Revoked refresh token family %s for user %s", record.family_id, user_id)

    async def _issue_token_pair(self, user: User) -> AuthTokenResponse:
        now = datetime.now(timezone.utc)
        raw_refresh = generate_opaque_token(48)
        refresh_hash = hash_refresh_token(raw_refresh)
        await self._users.create_refresh_token(
            user_id=user.id,
            token_hash=refresh_hash,
            family_id=uuid.uuid4(),
            expires_at=now + timedelta(days=self._settings.refresh_token_expire_days),
        )
        access_token, expires_in = create_access_token(user.id, self._settings)
        return AuthTokenResponse(
            access_token=access_token,
            refresh_token=raw_refresh,
            expires_in=expires_in,
            user=_to_user_response(user),
        )
