"""FinEdu online authority service: enrollment, device auth, signed licenses, revocation.

The service is self-contained (FastAPI + stdlib sqlite3). In production terminate
TLS in front of it (reverse proxy / managed ingress); never expose the admin
token or the signing key to clients. The database stores only hashes of device
secrets and enrollment codes, never plaintext credentials.
"""
import hashlib
import hmac
import re
import secrets
import sqlite3
import threading
import time
from contextlib import contextmanager
from pathlib import Path
from typing import Callable

from fastapi import FastAPI, Request
from fastapi.responses import JSONResponse

from . import ed25519
from .tokens import ACCESS, LICENSE, VERSION, key_id, sign_token

MAX_BODY = 16_384
USER_ID_RE = re.compile(r'^usr_[0-9a-f]{24}$')
DEVICE_ID_RE = re.compile(r'^dev_[0-9a-f]{24}$')
LOGIN_RE = re.compile(r'^[^\x00-\x1f\x7f]{1,64}$')
ORG_RE = re.compile(r'[A-Za-z0-9][A-Za-z0-9._-]{0,63}')
ROLES = ('teacher', 'student')
DEFAULT_TTL = {'teacher': 7 * 86400, 'student': 30 * 86400}
MIN_ENROLLMENT_TTL = 60
MAX_ENROLLMENT_TTL = 24 * 3600
DEFAULT_ENROLLMENT_TTL = 900
ACCESS_TTL = 900
MAX_DEVICE_SECRET = 256

SCHEMA = (
    '''CREATE TABLE IF NOT EXISTS meta (
        key TEXT PRIMARY KEY,
        value TEXT NOT NULL
    )''',
    '''CREATE TABLE IF NOT EXISTS users (
        user_id TEXT PRIMARY KEY,
        login TEXT NOT NULL UNIQUE,
        role TEXT NOT NULL CHECK (role IN ('teacher', 'student')),
        status TEXT NOT NULL DEFAULT 'active' CHECK (status IN ('active', 'disabled')),
        created_at INTEGER NOT NULL,
        org TEXT NOT NULL DEFAULT 'default'
    )''',
    '''CREATE TABLE IF NOT EXISTS devices (
        device_id TEXT PRIMARY KEY,
        user_id TEXT NOT NULL REFERENCES users(user_id),
        secret_hash TEXT NOT NULL,
        label TEXT NOT NULL DEFAULT '',
        status TEXT NOT NULL DEFAULT 'active' CHECK (status IN ('active', 'revoked')),
        created_at INTEGER NOT NULL,
        last_seen_at INTEGER,
        revoked_at INTEGER,
        revoke_reason TEXT
    )''',
    '''CREATE TABLE IF NOT EXISTS enrollment_codes (
        code_hash TEXT PRIMARY KEY,
        user_id TEXT NOT NULL REFERENCES users(user_id),
        created_at INTEGER NOT NULL,
        expires_at INTEGER NOT NULL,
        used_at INTEGER,
        used_device_id TEXT
    )''',
    '''CREATE TABLE IF NOT EXISTS revocations (
        epoch INTEGER PRIMARY KEY,
        target_type TEXT NOT NULL CHECK (target_type IN ('user', 'device')),
        target_id TEXT NOT NULL,
        reason TEXT NOT NULL DEFAULT '',
        created_at INTEGER NOT NULL
    )''',
    '''CREATE TABLE IF NOT EXISTS audit (
        id INTEGER PRIMARY KEY AUTOINCREMENT,
        at INTEGER NOT NULL,
        event TEXT NOT NULL,
        subject TEXT,
        detail TEXT NOT NULL DEFAULT ''
    )''',
)


class AuthorityError(Exception):
    """Fixed internal error; mapped to a generic HTTP response, never shown raw."""


class EnrollmentRejected(AuthorityError):
    pass


class IdentityError(AuthorityError):
    pass


def _hash_secret(value: str) -> str:
    return hashlib.sha256(value.encode('utf-8')).hexdigest()


class AuthorityStore:
    """Cloud database access layer (SQLite reference implementation)."""

    def __init__(self, path: Path | str):
        self.path = Path(path)
        self.path.parent.mkdir(parents=True, exist_ok=True)
        self._lock = threading.RLock()
        with self._connect() as db:
            db.execute('PRAGMA journal_mode = WAL')
            for statement in SCHEMA:
                db.execute(statement)
            try:
                db.execute("ALTER TABLE users ADD COLUMN org TEXT NOT NULL DEFAULT 'default'")
            except sqlite3.OperationalError:
                pass
            db.execute("INSERT OR IGNORE INTO meta(key, value) VALUES ('revocation_epoch', '0')")

    @contextmanager
    def _connect(self):
        connection = sqlite3.connect(str(self.path), timeout=10.0, isolation_level=None)
        connection.row_factory = sqlite3.Row
        try:
            connection.execute('PRAGMA foreign_keys = ON')
            connection.execute('PRAGMA busy_timeout = 10000')
            yield connection
        finally:
            connection.close()

    @contextmanager
    def _transaction(self, clock: Callable[[], float]):
        with self._lock:
            with self._connect() as db:
                db.execute('BEGIN IMMEDIATE')
                try:
                    yield db
                except BaseException:
                    db.execute('ROLLBACK')
                    raise
                else:
                    db.execute('COMMIT')

    @staticmethod
    def _audit(db, at: int, event: str, subject: str | None = None, detail: str = '') -> None:
        db.execute('INSERT INTO audit(at, event, subject, detail) VALUES (?, ?, ?, ?)',
                   (at, event, subject, detail[:200]))

    def epoch(self) -> int:
        with self._connect() as db:
            row = db.execute("SELECT value FROM meta WHERE key = 'revocation_epoch'").fetchone()
            return int(row['value']) if row else 0

    def create_user(self, login: str, role: str, now: int, org: str = 'default') -> dict:
        if not isinstance(login, str) or not LOGIN_RE.fullmatch(login.strip()):
            raise AuthorityError('invalid login')
        if role not in ROLES:
            raise AuthorityError('invalid role')
        if not isinstance(org, str) or not ORG_RE.fullmatch(org):
            raise AuthorityError('invalid org')
        user_id = 'usr_' + secrets.token_hex(12)
        with self._transaction(lambda: now) as db:
            if db.execute('SELECT 1 FROM users WHERE login = ?', (login.strip(),)).fetchone():
                raise IdentityError('login already exists')
            db.execute('INSERT INTO users(user_id, login, role, status, created_at, org) VALUES (?, ?, ?, ?, ?, ?)',
                       (user_id, login.strip(), role, 'active', now, org))
            self._audit(db, now, 'user.created', user_id)
        return {'userId': user_id, 'login': login.strip(), 'role': role, 'org': org, 'status': 'active'}

    def create_enrollment(self, user_id: str, ttl_seconds: int, now: int) -> dict:
        if not isinstance(ttl_seconds, int) or not MIN_ENROLLMENT_TTL <= ttl_seconds <= MAX_ENROLLMENT_TTL:
            raise AuthorityError('invalid ttl')
        code = secrets.token_urlsafe(24)
        expires = now + ttl_seconds
        with self._transaction(lambda: now) as db:
            user = db.execute('SELECT status FROM users WHERE user_id = ?', (user_id,)).fetchone()
            if user is None or user['status'] != 'active':
                raise IdentityError('unknown user')
            outstanding = db.execute(
                'SELECT COUNT(*) AS n FROM enrollment_codes WHERE user_id = ? AND used_at IS NULL AND expires_at > ?',
                (user_id, now)).fetchone()['n']
            if outstanding >= 20:
                raise AuthorityError('too many open enrollments')
            db.execute('INSERT INTO enrollment_codes(code_hash, user_id, created_at, expires_at) VALUES (?, ?, ?, ?)',
                       (_hash_secret(code), user_id, now, expires))
            self._audit(db, now, 'enrollment.created', user_id)
        return {'code': code, 'userId': user_id, 'expiresAt': expires}

    def enroll(self, code: str, device_secret: str, label: str, now: int) -> dict:
        if not isinstance(code, str) or not 16 <= len(code) <= 256:
            raise EnrollmentRejected('invalid enrollment')
        if not isinstance(device_secret, str) or not 32 <= len(device_secret) <= MAX_DEVICE_SECRET:
            raise EnrollmentRejected('invalid enrollment')
        if not isinstance(label, str) or len(label) > 64 or any(ord(ch) < 32 for ch in label):
            raise EnrollmentRejected('invalid enrollment')
        code_hash = _hash_secret(code)
        device_id = 'dev_' + secrets.token_hex(12)
        with self._transaction(lambda: now) as db:
            row = db.execute('''SELECT e.user_id, e.expires_at, e.used_at, u.role, u.status
                                FROM enrollment_codes e JOIN users u ON u.user_id = e.user_id
                                WHERE e.code_hash = ?''', (code_hash,)).fetchone()
            if row is None or row['used_at'] is not None or now >= row['expires_at'] or row['status'] != 'active':
                raise EnrollmentRejected('invalid enrollment')
            claimed = db.execute(
                'UPDATE enrollment_codes SET used_at = ?, used_device_id = ? WHERE code_hash = ? AND used_at IS NULL',
                (now, device_id, code_hash))
            if claimed.rowcount != 1:
                raise EnrollmentRejected('invalid enrollment')
            db.execute('''INSERT INTO devices(device_id, user_id, secret_hash, label, status, created_at)
                          VALUES (?, ?, ?, ?, 'active', ?)''',
                       (device_id, row['user_id'], _hash_secret(device_secret), label.strip(), now))
            self._audit(db, now, 'device.enrolled', device_id)
            return {'deviceId': device_id, 'userId': row['user_id'], 'role': row['role'], 'iat': now}

    def identify(self, device_id: str, device_secret: str) -> dict | None:
        if not isinstance(device_id, str) or not DEVICE_ID_RE.fullmatch(device_id):
            return None
        if not isinstance(device_secret, str) or not 32 <= len(device_secret) <= MAX_DEVICE_SECRET:
            return None
        with self._connect() as db:
            row = db.execute('''SELECT d.device_id, d.user_id, d.secret_hash, d.label, d.status AS device_status,
                                       d.revoke_reason, u.role, u.status AS user_status, u.org
                                FROM devices d JOIN users u ON u.user_id = d.user_id
                                WHERE d.device_id = ?''', (device_id,)).fetchone()
        if row is None or not hmac.compare_digest(row['secret_hash'], _hash_secret(device_secret)):
            return None
        active = row['device_status'] == 'active' and row['user_status'] == 'active'
        reason = 'device-revoked' if row['device_status'] != 'active' else (
            'user-disabled' if row['user_status'] != 'active' else '')
        return {'deviceId': row['device_id'], 'userId': row['user_id'], 'role': row['role'],
                'org': row['org'], 'active': active, 'reason': reason}

    def touch_device(self, device_id: str, now: int) -> None:
        with self._transaction(lambda: now) as db:
            db.execute('UPDATE devices SET last_seen_at = ? WHERE device_id = ?', (now, device_id))

    def revoke(self, target_type: str, target_id: str, reason: str, now: int) -> int:
        if target_type not in ('device', 'user') or not isinstance(target_id, str) or not 1 <= len(target_id) <= 80:
            raise AuthorityError('invalid target')
        if not isinstance(reason, str) or len(reason) > 200:
            raise AuthorityError('invalid reason')
        with self._transaction(lambda: now) as db:
            if target_type == 'device':
                row = db.execute('SELECT status FROM devices WHERE device_id = ?', (target_id,)).fetchone()
                changed = row is not None and row['status'] == 'active'
                if changed:
                    db.execute("UPDATE devices SET status = 'revoked', revoked_at = ?, revoke_reason = ? "
                               'WHERE device_id = ?', (now, reason, target_id))
            else:
                row = db.execute('SELECT status FROM users WHERE user_id = ?', (target_id,)).fetchone()
                changed = row is not None and row['status'] == 'active'
                if changed:
                    db.execute("UPDATE users SET status = 'disabled' WHERE user_id = ?", (target_id,))
                    db.execute("UPDATE devices SET status = 'revoked', revoked_at = ?, revoke_reason = ? "
                               "WHERE user_id = ? AND status = 'active'", (now, reason, target_id))
            if row is None:
                raise IdentityError('unknown target')
            current = int(db.execute("SELECT value FROM meta WHERE key = 'revocation_epoch'").fetchone()['value'])
            if not changed:
                return current
            epoch = current + 1
            db.execute("UPDATE meta SET value = ? WHERE key = 'revocation_epoch'", (str(epoch),))
            db.execute('INSERT INTO revocations(epoch, target_type, target_id, reason, created_at) '
                       'VALUES (?, ?, ?, ?, ?)', (epoch, target_type, target_id, reason, now))
            self._audit(db, now, 'revoked', target_id, target_type)
            return epoch

    def list_users(self, now: int) -> list[dict]:
        with self._connect() as db:
            users = db.execute('SELECT user_id, login, role, status, created_at, org FROM users ORDER BY created_at, user_id').fetchall()
            devices = db.execute('SELECT device_id, user_id, label, status, created_at, last_seen_at, revoke_reason '
                                 'FROM devices ORDER BY created_at, device_id').fetchall()
        grouped: dict[str, list] = {}
        for row in devices:
            grouped.setdefault(row['user_id'], []).append({
                'deviceId': row['device_id'], 'label': row['label'], 'status': row['status'],
                'createdAt': row['created_at'], 'lastSeenAt': row['last_seen_at'],
                'revokeReason': row['revoke_reason'] or ''})
        return [{'userId': row['user_id'], 'login': row['login'], 'role': row['role'],
                 'org': row['org'], 'status': row['status'], 'createdAt': row['created_at'],
                 'devices': grouped.get(row['user_id'], [])} for row in users]


def _error(status: int, detail: str) -> JSONResponse:
    return JSONResponse({'detail': detail}, status_code=status, headers={'Cache-Control': 'no-store'})


async def _json_body(request: Request, required: set[str], optional: set[str] = frozenset()) -> dict | None:
    size = request.headers.get('content-length', '')
    if not size.isdecimal() or len(size) > 6 or int(size) > MAX_BODY:
        return None
    try:
        data = await request.json()
    except Exception:
        return None
    if not isinstance(data, dict):
        return None
    if not required.issubset(data) or set(data) - required - set(optional):
        return None
    return data


def create_authority_app(db_path: Path | str, *, private_key: bytes, admin_token: str,
                         issuer: str = 'finedu-authority',
                         clock: Callable[[], float] = time.time,
                         role_ttl: dict[str, int] | None = None) -> FastAPI:
    if not isinstance(private_key, bytes) or len(private_key) != 32:
        raise ValueError('signing key must be a 32-byte seed')
    if not isinstance(admin_token, str) or len(admin_token) < 16:
        raise ValueError('admin token must be at least 16 characters')
    if not isinstance(issuer, str) or not 1 <= len(issuer) <= 64:
        raise ValueError('issuer must be 1-64 characters')
    public = ed25519.public_key(private_key)
    kid = key_id(public)
    ttl = dict(DEFAULT_TTL)
    if role_ttl:
        for role, seconds in role_ttl.items():
            if role not in ROLES or type(seconds) is not int or not 60 <= seconds <= 365 * 86400:
                raise ValueError('invalid role ttl')
            ttl[role] = seconds
    store = AuthorityStore(db_path)
    app = FastAPI(docs_url=None, redoc_url=None, openapi_url=None)

    def now() -> int:
        return int(clock())

    def admin(request: Request) -> bool:
        supplied = request.headers.get('X-Authority-Admin', '')
        return bool(supplied) and hmac.compare_digest(supplied, admin_token)

    def device_headers(request: Request) -> tuple[str, str]:
        return request.headers.get('X-Device-Id', ''), request.headers.get('X-Device-Secret', '')

    @app.middleware('http')
    async def headers(request: Request, call_next):
        response = await call_next(request)
        response.headers['Cache-Control'] = 'no-store'
        return response

    @app.get('/health')
    def health():
        return {'ok': True, 'issuer': issuer, 'kid': kid, 'epoch': store.epoch()}

    @app.post('/admin/users', status_code=201)
    async def admin_create_user(request: Request):
        if not admin(request):
            return _error(403, 'forbidden')
        data = await _json_body(request, {'login', 'role'}, {'org'})
        if data is None:
            return _error(400, 'invalid request')
        try:
            return JSONResponse(store.create_user(data['login'], data['role'], now(),
                                                  data.get('org', 'default')), status_code=201)
        except IdentityError:
            return _error(409, 'user already exists')
        except AuthorityError:
            return _error(422, 'invalid request')

    @app.get('/admin/users')
    def admin_list_users(request: Request):
        if not admin(request):
            return _error(403, 'forbidden')
        return {'users': store.list_users(now()), 'epoch': store.epoch()}

    @app.post('/admin/enrollments', status_code=201)
    async def admin_create_enrollment(request: Request):
        if not admin(request):
            return _error(403, 'forbidden')
        data = await _json_body(request, {'userId'}, {'ttlSeconds'})
        if data is None:
            return _error(400, 'invalid request')
        try:
            created = store.create_enrollment(data['userId'], data.get('ttlSeconds', DEFAULT_ENROLLMENT_TTL), now())
            return JSONResponse(created, status_code=201)
        except IdentityError:
            return _error(404, 'unknown user')
        except AuthorityError:
            return _error(422, 'invalid request')

    @app.post('/admin/revoke')
    async def admin_revoke(request: Request):
        if not admin(request):
            return _error(403, 'forbidden')
        data = await _json_body(request, {'targetType', 'targetId'}, {'reason'})
        if data is None:
            return _error(400, 'invalid request')
        try:
            epoch = store.revoke(data['targetType'], data['targetId'], data.get('reason', ''), now())
            return {'epoch': epoch}
        except IdentityError:
            return _error(404, 'unknown target')
        except AuthorityError:
            return _error(422, 'invalid request')

    @app.post('/v1/enroll', status_code=201)
    async def enroll(request: Request):
        data = await _json_body(request, {'code', 'deviceSecret'}, {'label'})
        if data is None:
            return _error(400, 'invalid request')
        try:
            enrolled = store.enroll(data['code'], data['deviceSecret'], data.get('label', ''), now())
        except EnrollmentRejected:
            return _error(403, 'enrollment rejected')
        except AuthorityError:
            return _error(422, 'invalid request')
        binding = sign_token(private_key, {
            'v': VERSION, 'typ': 'finedu.binding', 'iss': issuer, 'kid': kid,
            'sub': enrolled['userId'], 'device': enrolled['deviceId'],
            'role': enrolled['role'], 'iat': enrolled['iat'], 'jti': secrets.token_hex(12),
        })
        return JSONResponse({'binding': binding, 'issuer': issuer, 'keyId': kid,
                             'deviceId': enrolled['deviceId'], 'userId': enrolled['userId'],
                             'role': enrolled['role']}, status_code=201)

    @app.post('/v1/device/authorize')
    def authorize(request: Request):
        device_id, secret = device_headers(request)
        identified = store.identify(device_id, secret)
        if identified is None:
            return _error(401, 'device authentication failed')
        if not identified['active']:
            return _error(403, 'device is not active')
        moment = now()
        store.touch_device(identified['deviceId'], moment)
        offline_expires = moment + ttl[identified['role']]
        access_expires = moment + ACCESS_TTL
        epoch = store.epoch()
        license_token = sign_token(private_key, {
            'v': VERSION, 'typ': LICENSE, 'iss': issuer, 'kid': kid,
            'sub': identified['userId'], 'device': identified['deviceId'],
            'role': identified['role'], 'iat': moment, 'nbf': moment,
            'exp': access_expires, 'offlineUntil': offline_expires, 'epoch': epoch,
            'jti': secrets.token_hex(12),
        })
        access_token = sign_token(private_key, {
            'v': VERSION, 'typ': ACCESS, 'iss': issuer, 'kid': kid,
            'sub': identified['userId'], 'device': identified['deviceId'],
            'role': identified['role'], 'iat': moment, 'nbf': moment,
            'exp': access_expires, 'epoch': epoch, 'jti': secrets.token_hex(12),
        })
        return {'license': license_token, 'accessToken': access_token,
                'expiresAt': offline_expires, 'offlineExpiresAt': offline_expires,
                'accessExpiresAt': access_expires, 'epoch': epoch}

    @app.get('/v1/device/status')
    def status(request: Request):
        device_id, secret = device_headers(request)
        identified = store.identify(device_id, secret)
        if identified is None:
            return _error(401, 'device authentication failed')
        body = {'active': identified['active'], 'epoch': store.epoch()}
        if not identified['active']:
            body['reason'] = identified['reason']
        return body

    return app
