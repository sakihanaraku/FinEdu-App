"""Local-account offline grants. Never use a grant as a remote identity or API key."""
import hashlib
import json
import os
import secrets
import tempfile
import time
from dataclasses import dataclass, field
from pathlib import Path
from typing import Protocol

from .accounts import derive_secret_entropy
from .vault import dpapi

DAY = 86400
CLOCK_SKEW = 120
OFFLINE_DENIED = '本机未授权、授权已失效或系统时间异常。请核对时间后重新授权。'


class InvalidGrant(Exception):
    pass


class AuthorityUnavailable(Exception):
    pass


class AuthorityDenied(Exception):
    """Explicit revocation/disabled account, not a transient network failure."""


class OfflineAuthority(Protocol):
    """Trusted adapter supplied at startup, never by the desktop or request headers.

    For a managed deployment all accounts must already have a durable binding.
    The adapter authenticates the current device/subject using its own secure
    channel. It must not derive a remote identity by matching usernames.
    """

    def subject(self, username: str, salt: bytes) -> str:
        """Resolve a provisioned, immutable issuer/device/user binding locally."""
        ...

    def confirm(self, subject: str) -> int:
        """Require fresh online proof, returning an absolute Unix expiry cap."""
        ...


@dataclass
class Lease:
    username: str
    salt: bytes = field(repr=False)
    expires: int
    deadline: float
    high_water: int
    path: Path
    entropy: bytes = field(repr=False)
    locked: bool = False

    def active(self) -> bool:
        now = int(time.time())
        if (now < self.high_water - CLOCK_SKEW or now >= self.expires
                or time.monotonic() >= self.deadline):
            self.locked = True
        self.high_water = min(self.expires, max(self.high_water, now))
        return not self.locked


class OfflineGrants:
    """All disk calls run serially on the local account worker."""

    def __init__(self, root: Path, authority: OfflineAuthority | None = None):
        self.authority = authority
        self.root = root / 'offline' / ('managed' if authority is not None else 'local')

    def path(self, username: str) -> Path:
        return self.root / (hashlib.sha256(username.encode()).hexdigest() + '.dpapi')

    @staticmethod
    def _entropy(username: str, password: bytes, salt: bytes, subject: str) -> bytes:
        return (b'FinEdu/local-offline/v1\0' + username.encode() + b'\0'
                + hashlib.sha256(subject.encode()).digest() + derive_secret_entropy(password, salt))

    def subject(self, username: str, salt: bytes) -> str:
        if self.authority is None:
            return ''
        subject = self.authority.subject(username, salt)
        if not isinstance(subject, str) or not subject.strip():
            raise AuthorityDenied()
        return subject

    def confirm(self, username: str, salt: bytes, password: bytes, enable: bool,
                confirm_online=None) -> int | None:
        """Full login. A managed issuer can shorten, but never extend, local policy."""
        try:
            subject = self.subject(username, salt)
            cap = None
            if self.authority is not None:
                cap = (confirm_online or self.authority.confirm)(subject)
        except AuthorityDenied:
            self.revoke(username)
            raise
        now = int(time.time())
        if self.authority is not None and (type(cap) is not int or cap <= now):
            self.revoke(username)
            raise AuthorityDenied()
        if not enable:
            return None
        expires = now + 30 * DAY
        if cap is not None:
            expires = min(expires, cap)
        self._save(self.path(username), self._entropy(username, password, salt, subject), expires, now)
        return expires

    @staticmethod
    def _save(path: Path, entropy: bytes, expires: int, seen: int):
        data = json.dumps([expires, seen]).encode()
        sealed = dpapi(data, decrypt=False, entropy=entropy)
        path.parent.mkdir(parents=True, exist_ok=True)
        tmp = None
        try:
            with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as f:
                tmp = Path(f.name)
                f.write(sealed)
                f.flush()
                os.fsync(f.fileno())
            os.replace(tmp, path)
        finally:
            if tmp is not None:
                tmp.unlink(missing_ok=True)

    @staticmethod
    def _read(path: Path, entropy: bytes) -> tuple[int, int]:
        try:
            with path.open('rb') as f:
                sealed = f.read(4097)
            if not 0 < len(sealed) <= 4096:
                raise InvalidGrant()
            try:
                expires, seen = json.loads(dpapi(sealed, decrypt=True, entropy=entropy))
            except OSError as exc:
                raise InvalidGrant() from exc
            if type(expires) is not int or type(seen) is not int or not 0 < seen <= expires:
                raise InvalidGrant()
            return expires, seen
        except (FileNotFoundError, ValueError, TypeError, RecursionError) as exc:
            raise InvalidGrant() from exc

    def revoke(self, username: str):
        self.path(username).unlink(missing_ok=True)

    def resume(self, username: str, password: bytes, salt: bytes) -> Lease:
        path = self.path(username)
        entropy = self._entropy(username, password, salt, self.subject(username, salt))
        expires, seen = self._read(path, entropy)
        now = int(time.time())
        if now < seen - CLOCK_SKEW or now >= expires or seen == expires:
            if now >= expires:
                self._save(path, entropy, expires, expires)
            raise InvalidGrant()
        high_water = max(now, seen)
        self._save(path, entropy, expires, high_water)
        return Lease(username, salt, expires, time.monotonic() + expires - high_water,
                     high_water, path, entropy)

    def checkpoint(self, lease: Lease):
        # A stale session must not recreate a revoked grant or overwrite a renewal.
        expires, seen = self._read(lease.path, lease.entropy)
        if expires != lease.expires or seen == expires:
            raise InvalidGrant()
        now = int(time.time())
        high_water = min(expires, max(seen, lease.high_water, now,
                                      int(expires - (lease.deadline - time.monotonic()))))
        if high_water > seen:
            self._save(lease.path, lease.entropy, expires, high_water)
        lease.high_water = max(lease.high_water, high_water)


class OfflineSessions:
    """A separate token namespace: no general account token is ever minted on resume."""

    def __init__(self):
        self.sessions: dict[str, Lease] = {}

    def issue(self, lease: Lease) -> str:
        self.revoke(lease.username)
        token = 'offline.' + secrets.token_urlsafe(32)
        self.sessions[token] = lease
        return token

    def revoke(self, username: str):
        for token, lease in list(self.sessions.items()):
            if lease.username == username:
                del self.sessions[token]

    def get(self, token: str) -> Lease | None:
        lease = self.sessions.get(token)
        if lease is not None and lease.active():
            return lease
        return None
