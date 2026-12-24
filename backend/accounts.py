"""SQLite-backed sign-in. Only bearer tokens and login throttling live in memory."""
import base64
import hashlib
import json
import os
import re
import secrets
import sqlite3
import tempfile
from contextlib import closing, contextmanager
from datetime import datetime, timedelta, timezone
from pathlib import Path
from time import monotonic

from .vault import dpapi, valid_key

DEMO_ACCOUNTS = ('teacher', 'student')
ALGORITHM = 'pbkdf2_sha256'
ITERATIONS = 600_000
MIN_ITERATIONS = 100_000
MAX_ITERATIONS = 5_000_000
SALT_BYTES = 16
HASH_BYTES = 32
MIN_PASSWORD = 1
MAX_PASSWORD = 128
MAX_LEGACY_BYTES = 8_192
MAX_DATABASE_BYTES = 4 * 1024 * 1024
MAX_TOKENS = 8
MAX_FAILURES = 5
FAILURE_WINDOW = 60.0
SECRET_CONTEXT = b'finedu-secret-v1'
SCHEMA_VERSION = 3
PROVIDER = 'deepseek'
CUSTOM_PROVIDER = 'custom'
PREFERENCE_PROVIDER = 'preference'
CREDENTIAL_PROVIDERS = (PROVIDER, CUSTOM_PROVIDER, PREFERENCE_PROVIDER)
MAX_CREDENTIAL_BLOB = 8192
KEY_INVALID_MESSAGE = '密钥格式不正确，请检查后重试。'
CREDENTIAL_TABLE_SQL = '''CREATE TABLE IF NOT EXISTS account_credentials (
    username TEXT NOT NULL,
    provider TEXT NOT NULL,
    encrypted_key BLOB,
    encryption_version INTEGER NOT NULL DEFAULT 1,
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL,
    PRIMARY KEY (username, provider),
    FOREIGN KEY (username) REFERENCES accounts(username) ON DELETE CASCADE
)'''


class AccountError(Exception):
    """Account problems; the API maps each one to a fixed client message."""


class InvalidPassword(AccountError):
    pass


class Locked(AccountError):
    pass


class Unavailable(AccountError):
    pass


class RegistrationError(AccountError):
    """Only fixed, user-facing validation messages, never the submitted values."""


class AlreadyRegistered(RegistrationError):
    pass


def valid_email(email: str) -> bool:
    local, _, domain = email.partition('@')
    if not 1 <= len(local) <= 64 or len(email) > 254 or '.' not in domain:
        return False
    if not all(re.fullmatch(r"[a-zA-Z0-9!#$%&'*+/=?^_`{|}~-]+", part) for part in local.split('.')):
        return False
    return all(re.fullmatch(r'[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?', label)
               for label in domain.split('.'))


def parse_password(value: bytes) -> str | None:
    """Passwords arrive as UTF-16LE from the desktop SecureString; anything else is rejected."""
    try:
        text = value.decode('utf-16-le')
    except UnicodeDecodeError:
        return None
    if not MIN_PASSWORD <= len(text) <= MAX_PASSWORD:
        return None
    if any(ord(ch) < 32 or ord(ch) == 127 for ch in text):
        return None
    return text


def _derive(password: bytes, salt: bytes, iterations: int) -> bytes:
    return hashlib.pbkdf2_hmac('sha256', password, salt, iterations)


def derive_secret_entropy(password: bytes, salt: bytes) -> bytes:
    """Entropy for the account-bound DeepSeek key: same password, separate derivation context."""
    return hashlib.pbkdf2_hmac('sha256', password, salt + SECRET_CONTEXT, ITERATIONS, dklen=32)


def seal_credential(key: bytes, password: bytes, salt: bytes) -> bytes:
    """Seal the provider key with entropy derived from the account password and salt."""
    return dpapi(key, decrypt=False, entropy=derive_secret_entropy(password, salt))


def unseal_credential(encrypted: bytes, password: bytes, salt: bytes) -> bytes:
    value = dpapi(encrypted, decrypt=True, entropy=derive_secret_entropy(password, salt))
    if not valid_key(value):
        raise ValueError('Invalid credential')
    return value


def seal_blob(blob: bytes, password: bytes, salt: bytes) -> bytes:
    """Seal a whole provider configuration with the same account-bound entropy as a key."""
    if not isinstance(blob, bytes) or not blob or len(blob) > MAX_CREDENTIAL_BLOB:
        raise ValueError('Invalid credential blob')
    return dpapi(blob, decrypt=False, entropy=derive_secret_entropy(password, salt))


def unseal_blob(encrypted: bytes, password: bytes, salt: bytes) -> bytes:
    """Unseal a provider configuration; DPAPI already proves authenticity, so only the size is checked."""
    value = dpapi(encrypted, decrypt=True, entropy=derive_secret_entropy(password, salt))
    if not value or len(value) > MAX_CREDENTIAL_BLOB:
        raise ValueError('Invalid credential')
    return value


def _timestamp(previous: str | None = None) -> str:
    """UTC ISO8601 with microseconds, strictly increasing per stored row."""
    now = datetime.now(timezone.utc)
    text = now.isoformat(timespec='microseconds').replace('+00:00', 'Z')
    if previous:
        try:
            prior = datetime.fromisoformat(previous.replace('Z', '+00:00'))
        except ValueError:
            prior = None
        if prior is not None and text <= previous:
            text = (prior + timedelta(microseconds=1)).isoformat(timespec='microseconds').replace('+00:00', 'Z')
    return text


def _record(algorithm, iterations, salt, digest) -> dict:
    if algorithm != ALGORITHM or type(iterations) is not int or not MIN_ITERATIONS <= iterations <= MAX_ITERATIONS:
        raise ValueError('Unsupported password parameters')
    if not isinstance(salt, bytes) or len(salt) != SALT_BYTES:
        raise ValueError('Invalid account salt')
    if not isinstance(digest, bytes) or len(digest) != HASH_BYTES:
        raise ValueError('Invalid password hash')
    return {'iterations': iterations, 'salt': salt, 'hash': digest}


def _decode(value: object) -> bytes:
    if not isinstance(value, str):
        raise ValueError('Account field must be text')
    return base64.b64decode(value, validate=True)


def _initial_records(legacy: Path) -> dict[str, dict]:
    """Only used before the first database is published. Never modify the legacy file."""
    try:
        with legacy.open('rb') as source:
            raw = source.read(MAX_LEGACY_BYTES + 1)
    except FileNotFoundError:
        raw = None
    if raw is not None:
        if len(raw) > MAX_LEGACY_BYTES:
            raise ValueError('Account file too large')
        data = json.loads(raw)
        if not isinstance(data, dict):
            raise ValueError('Unsupported account file')
        if data.get('version') == 2 and isinstance(data.get('accounts'), list):
            records = {}
            for item in data['accounts']:
                if not isinstance(item, dict):
                    raise ValueError('Invalid account record')
                name = item.get('username')
                if name not in DEMO_ACCOUNTS or name in records:
                    raise ValueError('Invalid legacy account')
                records[name] = _record(item.get('algorithm'), item.get('iterations'),
                                        _decode(item.get('salt')), _decode(item.get('hash')))
            if set(records) != set(DEMO_ACCOUNTS):
                raise ValueError('Incomplete legacy accounts')
            return records
        if data.get('version') != 1 or data.get('username') != 'admin':
            raise ValueError('Unsupported account file')

    # Fresh installation or obsolete single-admin demo. There is no default-password
    # fallback during authentication, even if a row is later removed.
    records = {}
    for name in DEMO_ACCOUNTS:
        salt = secrets.token_bytes(SALT_BYTES)
        records[name] = _record(ALGORITHM, ITERATIONS, salt, _derive(name.encode(), salt, ITERATIONS))
    return records


class AccountStore:
    """Publish atomically; only registration opens an existing database for writing."""

    def __init__(self, path: Path | None = None):
        self.path = path or Path(os.environ['LOCALAPPDATA']) / 'FinEduApp' / 'account.sqlite3'

    def _create(self) -> None:
        self.path.parent.mkdir(parents=True, exist_ok=True)
        records = _initial_records(self.path.with_name('account.json'))
        with tempfile.TemporaryDirectory(dir=self.path.parent) as folder:
            temp = Path(folder) / 'new.sqlite3'
            with closing(sqlite3.connect(temp)) as db, db:
                db.execute('PRAGMA foreign_keys = ON')
                db.execute('BEGIN')
                db.execute(f'PRAGMA user_version = {SCHEMA_VERSION}')
                db.execute('''CREATE TABLE accounts (
                    username TEXT PRIMARY KEY NOT NULL,
                    algorithm TEXT NOT NULL,
                    iterations INTEGER NOT NULL,
                    salt BLOB NOT NULL CHECK(length(salt) = 16),
                    password_hash BLOB NOT NULL CHECK(length(password_hash) = 32),
                    email TEXT COLLATE NOCASE UNIQUE
                )''')
                db.execute(CREDENTIAL_TABLE_SQL)
                db.executemany('INSERT INTO accounts VALUES (?, ?, ?, ?, ?, NULL)', [
                    (name, ALGORITHM, row['iterations'], row['salt'], row['hash'])
                    for name, row in records.items()])
            # Never overwrite the winner of a concurrent first launch or rotate its salts.
            try:
                if os.name == 'nt':
                    temp.rename(self.path)  # Windows rename refuses an existing destination.
                else:
                    os.link(temp, self.path)
            except FileExistsError:
                pass

    @contextmanager
    def _open(self, *, write=False):
        if not 0 < self.path.stat().st_size <= MAX_DATABASE_BYTES:
            raise ValueError('Invalid account database size')
        uri = self.path.absolute().as_uri() + ('?mode=rw' if write else '?mode=ro')
        with closing(sqlite3.connect(uri, uri=True)) as db, db:
            db.execute('PRAGMA foreign_keys = ON')
            if write:
                page_size = db.execute('PRAGMA page_size').fetchone()[0]
                db.execute(f'PRAGMA max_page_count = {MAX_DATABASE_BYTES // page_size}')
            db.execute('BEGIN IMMEDIATE' if write else 'BEGIN')
            version = db.execute('PRAGMA user_version').fetchone()[0]
            if version not in (1, 2, SCHEMA_VERSION):
                raise ValueError('Unsupported account schema')
            if write and version < SCHEMA_VERSION:
                # Upgrade in place in the same transaction; preserve all salts and password hashes.
                if version == 1:
                    db.execute('ALTER TABLE accounts ADD COLUMN email TEXT COLLATE NOCASE')
                    db.execute('CREATE UNIQUE INDEX account_email ON accounts(email)')
                db.execute(CREDENTIAL_TABLE_SQL)
                db.execute(f'PRAGMA user_version = {SCHEMA_VERSION}')
            yield db

    def ensure(self) -> None:
        if not self.path.exists():
            self._create()
        self.names()

    def names(self) -> list[str]:
        with self._open() as db:
            rows = db.execute('SELECT username, algorithm, iterations, salt, password_hash FROM accounts ORDER BY rowid')
            names = []
            for name, *fields in rows:
                if not isinstance(name, str) or not name:
                    raise ValueError('Invalid username')
                _record(*fields)
                names.append(name)
            if not names:
                raise ValueError('Empty account database')
            return names

    def get(self, username: str) -> dict | None:
        with self._open() as db:
            row = db.execute('SELECT algorithm, iterations, salt, password_hash FROM accounts WHERE username = ?',
                             (username,)).fetchone()
        return _record(*row) if row is not None else None

    def register(self, username: str, email: str, password: bytes, key: bytes | None = None) -> None:
        if not re.fullmatch(r'[\w-]{1,32}', username):
            raise RegistrationError('用户名需为 1–32 位字母、数字、下划线或短横线。')
        if not valid_email(email):
            raise RegistrationError('请输入有效的邮箱地址。')
        if not password.decode('utf-8').strip():
            raise RegistrationError('密码不能全为空格。')
        salt = secrets.token_bytes(SALT_BYTES)
        digest = _derive(password, salt, ITERATIONS)
        encrypted = None
        if key is not None:
            if not valid_key(key):
                raise RegistrationError(KEY_INVALID_MESSAGE)
            encrypted = seal_credential(key, password, salt)
        now = _timestamp()
        with self._open(write=True) as db:
            # BEGIN IMMEDIATE serializes duplicate checks across independent desktop instances.
            name = username.casefold()
            if name in DEMO_ACCOUNTS or any(row[0].casefold() == name for row in db.execute('SELECT username FROM accounts')):
                raise AlreadyRegistered('该用户名已被使用，请换一个用户名。')
            if db.execute('SELECT 1 FROM accounts WHERE email = ?', (email,)).fetchone():
                raise AlreadyRegistered('该邮箱已注册，请直接登录或更换邮箱。')
            db.execute('''INSERT INTO accounts (username, algorithm, iterations, salt, password_hash, email)
                          VALUES (?, ?, ?, ?, ?, ?)''', (username, ALGORITHM, ITERATIONS, salt, digest, email))
            if encrypted is not None:
                # Same transaction as the account row: either both persist or neither does.
                db.execute('''INSERT INTO account_credentials
                              (username, provider, encrypted_key, encryption_version, created_at, updated_at)
                              VALUES (?, ?, ?, 1, ?, ?)''', (username, PROVIDER, encrypted, now, now))

    def get_credential(self, username: str, provider: str = PROVIDER) -> dict | None:
        """Return the credential row, or None when the account has no row for this provider yet."""
        if provider not in CREDENTIAL_PROVIDERS:
            raise ValueError('Unknown credential provider')
        with self._open() as db:
            exists = db.execute("SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'account_credentials'").fetchone()
            if exists is None:
                return None
            row = db.execute('''SELECT encrypted_key, encryption_version, created_at, updated_at
                                FROM account_credentials WHERE username = ? AND provider = ?''',
                             (username, provider)).fetchone()
        if row is None:
            return None
        encrypted, version, created, updated = row
        if version != 1 or not isinstance(created, str) or not isinstance(updated, str):
            raise ValueError('Invalid credential record')
        if encrypted is not None and not isinstance(encrypted, bytes):
            raise ValueError('Invalid credential record')
        return {'encrypted_key': encrypted, 'created_at': created, 'updated_at': updated}

    def set_credential(self, username: str, encrypted_key: bytes, provider: str = PROVIDER) -> str:
        if not isinstance(encrypted_key, bytes) or not encrypted_key:
            raise ValueError('Invalid credential blob')
        if provider not in CREDENTIAL_PROVIDERS:
            raise ValueError('Unknown credential provider')
        with self._open(write=True) as db:
            row = db.execute('SELECT created_at, updated_at FROM account_credentials WHERE username = ? AND provider = ?',
                             (username, provider)).fetchone()
            updated = _timestamp(row[1] if row else None)
            created = row[0] if row else updated
            db.execute('''INSERT INTO account_credentials
                          (username, provider, encrypted_key, encryption_version, created_at, updated_at)
                          VALUES (?, ?, ?, 1, ?, ?)
                          ON CONFLICT(username, provider) DO UPDATE SET
                              encrypted_key = excluded.encrypted_key,
                              encryption_version = 1,
                              updated_at = excluded.updated_at''',
                       (username, provider, encrypted_key, created, updated))
        return updated

    def remove_credential(self, username: str, provider: str = PROVIDER) -> str:
        """Write a tombstone (encrypted_key = NULL) so later logins never fall back."""
        if provider not in CREDENTIAL_PROVIDERS:
            raise ValueError('Unknown credential provider')
        with self._open(write=True) as db:
            row = db.execute('SELECT created_at, updated_at FROM account_credentials WHERE username = ? AND provider = ?',
                             (username, provider)).fetchone()
            updated = _timestamp(row[1] if row else None)
            created = row[0] if row else updated
            db.execute('''INSERT INTO account_credentials
                          (username, provider, encrypted_key, encryption_version, created_at, updated_at)
                          VALUES (?, ?, NULL, 1, ?, ?)
                          ON CONFLICT(username, provider) DO UPDATE SET
                              encrypted_key = NULL,
                              encryption_version = 1,
                              updated_at = excluded.updated_at''',
                       (username, provider, created, updated))
        return updated


STORAGE_ERRORS = (OSError, ValueError, sqlite3.Error, RecursionError)


class Auth:
    """Database-backed password checks and the bearer tokens of one backend process."""

    def __init__(self, store: AccountStore):
        self.store = store
        self.load_error = False
        self.tokens: dict[str, tuple[str, float]] = {}
        self.failures: dict[str, list[float]] = {}

    def load(self) -> None:
        try:
            self.store.ensure()
            self.load_error = False
        except STORAGE_ERRORS:
            # Keep the service reachable: /auth/state reports the failure and offers retry.
            self.load_error = True

    def state(self, token: bytes) -> dict:
        try:
            names = [] if self.load_error else self.store.names()
        except STORAGE_ERRORS:
            names = []
        return {'initialized': bool(names), 'authenticated': self.verify(token),
                'loadError': not names, 'accounts': names}

    def verify(self, token: bytes) -> bool:
        return any(secrets.compare_digest(token, known.encode('utf-8')) for known in self.tokens)

    def username(self, token: bytes | str) -> str | None:
        if isinstance(token, str):
            token = token.encode('utf-8')
        for known, (username, _) in self.tokens.items():
            if secrets.compare_digest(token, known.encode('utf-8')):
                return username
        return None

    def register(self, username: str, email: str, password: bytes, key: bytes | None = None) -> None:
        if self.load_error:
            raise Unavailable()
        try:
            self.store.register(username, email, password, key)
        except STORAGE_ERRORS:
            raise Unavailable() from None

    def _check_password(self, username: str, password: bytes) -> dict:
        if self.load_error:
            raise Unavailable()
        try:
            record = self.store.get(username)
        except STORAGE_ERRORS:
            raise Unavailable() from None
        if record is None:
            raise InvalidPassword()
        now = monotonic()
        seen = [at for at in self.failures.get(username, []) if now - at < FAILURE_WINDOW]
        self.failures[username] = seen
        if len(seen) >= MAX_FAILURES:
            raise Locked()
        digest = _derive(password, record['salt'], record['iterations'])
        if not secrets.compare_digest(digest, record['hash']):
            seen.append(now)
            raise InvalidPassword()
        self.failures[username] = []
        return record

    def login(self, username: str, password: bytes) -> tuple[str, bytes]:
        record = self._check_password(username, password)
        return self.issue_verified(username), record['salt']

    def verify_password(self, username: str, password: bytes) -> bytes:
        """Re-check the current password for key management without issuing another token.

        Shares the failure counter and lockout window with login.
        """
        return self._check_password(username, password)['salt']

    def logout(self, token: bytes) -> None:
        for known in list(self.tokens):
            if secrets.compare_digest(token, known.encode('utf-8')):
                del self.tokens[known]

    def issue_verified(self, username: str) -> str:
        token = secrets.token_urlsafe(32)
        self.tokens[token] = (username, monotonic())
        while len(self.tokens) > MAX_TOKENS:
            del self.tokens[min(self.tokens, key=lambda known: self.tokens[known][1])]
        return token
