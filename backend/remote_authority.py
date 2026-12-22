"""Remote authority adapter for managed deployments.

The desktop talks to the online authority service over HTTPS (loopback HTTP is
allowed only for local integration). The signing key is pinned in a deployment
policy; the device secret is DPAPI-sealed per Windows user and bound to one
local account (username + account salt). Never derive identity from a username
alone and never accept grants from the desktop process or HTTP request headers.
"""
import hashlib
import json
import os
import re
import secrets
import sys
import tempfile
import threading
import time
from dataclasses import dataclass, field
from pathlib import Path

import httpx

from authority_py.tokens import (TokenError, b64url_decode, b64url_encode, key_id, valid_authority_url,
                                 verify_access, verify_binding, verify_license, verify_policy_token)
from .offline import AuthorityDenied, AuthorityUnavailable
from .vault import dpapi

ISSUER_RE = re.compile(r'^[^\x00-\x1f\x7f/]{1,64}$')
DEVICE_RE = re.compile(r'^dev_[0-9a-f]{24}$')
USER_RE = re.compile(r'^usr_[0-9a-f]{24}$')
POLICY_MAX_BYTES = 8192
BINDING_MAX_BYTES = 16384
SECRET_MIN = 32
SECRET_MAX = 256


@dataclass(frozen=True)
class Access:
    token: str = field(repr=False)
    expires: int


class ManagedConfigError(Exception):
    """Managed distribution configuration is missing or invalid; startup must fail."""


class EnrollmentRejected(Exception):
    """The one-time enrollment code was rejected by the authority."""


def _account_fingerprint(username: str, salt: bytes) -> str:
    return hashlib.sha256(b'FinEdu/remote-binding/v1\0' + username.encode('utf-8') + b'\0' + salt).hexdigest()[:32]


def _secret_entropy(username: str, salt: bytes) -> bytes:
    return b'FinEdu/remote-binding/v1\0' + _account_fingerprint(username, salt).encode('ascii')


def expected_role(username: str) -> str:
    # Only the built-in teacher account carries teacher permissions (see docs/offline-auth.md).
    return 'teacher' if username == 'teacher' else 'student'


def load_policy(source: str | Path, *, trusted_public: bytes | None = None) -> dict:
    """Load and verify a signed deployment policy token from a file path."""
    path = Path(source)
    try:
        raw = path.read_bytes()
    except OSError as exc:
        raise ManagedConfigError('无法读取受管部署策略。') from exc
    if not 0 < len(raw) <= POLICY_MAX_BYTES:
        raise ManagedConfigError('受管部署策略无效。')
    try:
        token = raw.decode('utf-8').strip()
        payload, public = verify_policy_token(token, trusted_public=trusted_public)
    except (UnicodeDecodeError, TokenError) as exc:
        raise ManagedConfigError('受管部署策略校验失败。') from exc
    return {'issuer': payload['issuer'], 'keyId': payload['kid'], 'authorityUrl': payload['authorityUrl'],
            'publicKey': public, 'token': token, 'unified': payload.get('sharing') == 'unified-v1'}


def authority_from_environment(data_root: Path, *, trusted_public: bytes | None = None,
                               transport: httpx.BaseTransport | None = None,
                               timeout: float | None = None) -> 'RemoteAuthority | None':
    """Build the managed authority from deployment configuration.

    * `FINEDU_MANAGED_POLICY` points to a signed policy token -> managed mode.
    * `FINEDU_REQUIRE_MANAGED=1` without a policy is a fatal configuration error so
      a managed distribution can never silently fall back to local-only mode.
    * `FINEDU_MANAGED_TRUST_KEY` optionally pins the expected issuer public key.
    * Without any managed configuration the ordinary local/demo install is used.
    """
    policy_path = os.environ.get('FINEDU_MANAGED_POLICY', '').strip()
    pin_text = os.environ.get('FINEDU_MANAGED_TRUST_KEY', '').strip()
    if pin_text and trusted_public is None:
        try:
            trusted_public = b64url_decode(pin_text, max_bytes=64)
        except TokenError:
            raise ManagedConfigError('受管部署信任锚无效。') from None
        if len(trusted_public) != 32:
            raise ManagedConfigError('受管部署信任锚无效。')
    if not policy_path:
        if os.environ.get('FINEDU_REQUIRE_MANAGED') == '1':
            raise ManagedConfigError('受管发行版缺少授权策略配置，拒绝启动。')
        return None
    if trusted_public is None:
        raise ManagedConfigError('受管发行版缺少信任锚（FINEDU_MANAGED_TRUST_KEY），拒绝启动。')
    policy = load_policy(policy_path, trusted_public=trusted_public)
    if timeout is None:
        try:
            timeout = float(os.environ.get('FINEDU_AUTHORITY_TIMEOUT', '8'))
        except ValueError:
            timeout = 8.0
    return RemoteAuthority(issuer=policy['issuer'], public_key=policy['publicKey'], url=policy['authorityUrl'],
                          root=data_root, timeout=max(1.0, min(30.0, timeout)), transport=transport,
                          unified=policy['unified'])


class RemoteAuthority:
    """OfflineAuthority implementation backed by the online service."""

    def __init__(self, *, issuer: str, public_key: bytes, url: str, root: Path,
                 clock=time.time, timeout: float = 8.0, transport: httpx.BaseTransport | None = None,
                 unified: bool = False):
        if not isinstance(issuer, str) or not ISSUER_RE.fullmatch(issuer):
            raise ValueError('invalid issuer')
        if not isinstance(public_key, bytes) or len(public_key) != 32:
            raise ValueError('invalid public key')
        if not valid_authority_url(url):
            raise ValueError('authority url must be HTTPS (loopback HTTP is allowed for local testing)')
        self.issuer = issuer
        self.public = public_key
        self.kid = key_id(public_key)
        self.url = url.rstrip('/')
        self.root = Path(root)
        self.bindings = self.root / 'offline' / 'bindings'
        self.clock = clock
        self.timeout = timeout
        self.transport = transport
        self.unified = unified
        self._lock = threading.RLock()
        self._contexts: dict[str, dict] = {}

    # -- local binding helpers -------------------------------------------------

    @staticmethod
    def _username_part(username: str) -> str:
        return hashlib.sha256(username.encode('utf-8')).hexdigest()

    def binding_path(self, username: str) -> Path:
        return self.bindings / (self._username_part(username) + '.json')

    def _load_binding(self, username: str, salt: bytes) -> dict | None:
        path = self.binding_path(username)
        try:
            with path.open('rb') as handle:
                raw = handle.read(BINDING_MAX_BYTES + 1)
        except OSError:
            return None
        if not 0 < len(raw) <= BINDING_MAX_BYTES:
            return None
        try:
            document = json.loads(raw.decode('utf-8'))
        except (ValueError, UnicodeDecodeError, RecursionError):
            return None
        if not isinstance(document, dict) or document.get('v') != 1:
            return None
        if document.get('username') != username or document.get('account') != _account_fingerprint(username, salt):
            return None
        token = document.get('binding')
        try:
            claims = verify_binding(self.public, token, issuer=self.issuer, kid=self.kid)
        except TokenError:
            return None
        if (claims['role'] != expected_role(username) or not DEVICE_RE.fullmatch(claims['device'])
                or not USER_RE.fullmatch(claims['sub'])):
            return None
        sealed = document.get('secret')
        if not isinstance(sealed, str) or not 16 <= len(sealed) <= 4096:
            return None
        try:
            device_secret = dpapi(b64url_decode(sealed, max_bytes=2048), decrypt=True,
                                  entropy=_secret_entropy(username, salt)).decode('ascii')
        except (TokenError, OSError, UnicodeDecodeError):
            return None
        if not SECRET_MIN <= len(device_secret) <= SECRET_MAX:
            return None
        return {'claims': claims, 'device_secret': device_secret}

    def _write_binding(self, username: str, salt: bytes, token: str, device_secret: str) -> None:
        sealed = dpapi(device_secret.encode('ascii'), decrypt=False, entropy=_secret_entropy(username, salt))
        document = {'v': 1, 'username': username, 'account': _account_fingerprint(username, salt),
                    'binding': token, 'secret': b64url_encode(sealed)}
        data = json.dumps(document, ensure_ascii=False, separators=(',', ':')).encode('utf-8')
        path = self.binding_path(username)
        path.parent.mkdir(parents=True, exist_ok=True)
        temp = None
        try:
            with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as handle:
                temp = Path(handle.name)
                handle.write(data)
                handle.flush()
                os.fsync(handle.fileno())
            os.replace(temp, path)
        finally:
            if temp is not None:
                temp.unlink(missing_ok=True)

    # -- OfflineAuthority protocol (called on the local account worker) --------

    def subject(self, username: str, salt: bytes) -> str:
        if not isinstance(username, str) or not isinstance(salt, bytes):
            raise AuthorityDenied()
        loaded = self._load_binding(username, salt)
        if loaded is None:
            raise AuthorityDenied()
        claims = loaded['claims']
        subject = f"{self.issuer}/{claims['device']}/{claims['sub']}"
        context = {'username': username, 'salt': salt, 'claims': claims,
                   'device_secret': loaded['device_secret']}
        with self._lock:
            self._contexts[subject] = context
        return subject

    def forget(self, subject: str) -> None:
        with self._lock:
            self._contexts.pop(subject, None)

    def _context(self, subject: str) -> dict:
        if not isinstance(subject, str):
            raise AuthorityDenied()
        with self._lock:
            context = self._contexts.get(subject)
        if context is None:
            raise AuthorityDenied()
        return context

    def _call(self, method: str, path: str, *, headers: dict | None = None, json_body=None,
              denied=AuthorityDenied) -> httpx.Response:
        try:
            with httpx.Client(base_url=self.url, timeout=self.timeout, trust_env=False,
                              follow_redirects=False, transport=self.transport) as client:
                with client.stream(method, path, headers=headers, json=json_body) as response:
                    if 200 <= response.status_code < 300:
                        data = bytearray()
                        for block in response.iter_bytes(16384):
                            data.extend(block)
                            if len(data) > 32768:
                                raise AuthorityUnavailable()
                        return httpx.Response(response.status_code, content=bytes(data))
        except (httpx.HTTPError, OSError) as exc:
            raise AuthorityUnavailable() from exc
        if response.status_code in (401, 403):
            raise denied()
        raise AuthorityUnavailable()

    @staticmethod
    def _payload(response: httpx.Response) -> dict:
        try:
            data = response.json()
        except ValueError:
            raise AuthorityUnavailable() from None
        if not isinstance(data, dict):
            raise AuthorityUnavailable()
        return data

    def reachable(self) -> bool:
        """Connection test for automatic login.

        Any HTTP response means the online service is reachable (even 401/403/404
        from a reverse proxy); only transport failures count as no response.
        """
        try:
            with httpx.Client(base_url=self.url, timeout=min(self.timeout, 3.0), trust_env=False,
                              follow_redirects=False, transport=self.transport) as client:
                with client.stream('GET', '/health'):
                    return True
        except (httpx.HTTPError, OSError):
            return False

    def confirm(self, subject: str) -> int:
        return self.authorize(subject)[0]

    def authorize(self, subject: str) -> tuple[int, Access | None]:
        """Verify both tokens against the same enrolled identity, never the display name."""
        context = self._context(subject)
        claims = context['claims']
        response = self._call('POST', '/v1/device/authorize', headers={
            'X-Device-Id': claims['device'], 'X-Device-Secret': context['device_secret']})
        body = self._payload(response)
        expected = dict(issuer=self.issuer, kid=self.kid, now=int(self.clock()),
                        subject=claims['sub'], device=claims['device'], role=claims['role'])
        try:
            license_claims = verify_license(self.public, body.get('license'), **expected)
        except TokenError:
            raise AuthorityDenied() from None
        access = None
        if self.unified:
            try:
                token = body.get('accessToken')
                verified = verify_access(self.public, token, **expected)
            except TokenError:
                # An incompatible/malformed response is not a revocation.
                raise AuthorityUnavailable() from None
            access = Access(token, verified['exp'])
        return int(license_claims['offlineUntil']), access

    def check(self, subject: str) -> bool:
        """Return True while the device is active, False once explicitly revoked/disabled."""
        context = self._context(subject)
        claims = context['claims']
        response = self._call('GET', '/v1/device/status', headers={
            'X-Device-Id': claims['device'], 'X-Device-Secret': context['device_secret']})
        body = self._payload(response)
        active = body.get('active')
        if type(active) is not bool:
            raise AuthorityUnavailable()
        return active

    # -- enrollment (local operator command, never exposed over local HTTP) -----

    def enroll(self, username: str, salt: bytes, code: str, label: str = '') -> dict:
        if not isinstance(code, str) or not 16 <= len(code) <= 256:
            raise EnrollmentRejected()
        device_secret = secrets.token_urlsafe(32)
        response = self._call('POST', '/v1/enroll', json_body={
            'code': code, 'deviceSecret': device_secret, 'label': (label or '')[:64]}, denied=EnrollmentRejected)
        body = self._payload(response)
        token = body.get('binding')
        try:
            claims = verify_binding(self.public, token, issuer=self.issuer, kid=self.kid)
        except TokenError:
            raise AuthorityUnavailable() from None
        if (claims['role'] != expected_role(username) or not DEVICE_RE.fullmatch(claims['device'])
                or not USER_RE.fullmatch(claims['sub'])):
            raise AuthorityDenied()
        self._write_binding(username, salt, token, device_secret)
        return claims


def main(argv=None) -> int:
    import argparse

    from .accounts import AccountStore

    parser = argparse.ArgumentParser(prog='python -m backend.remote_authority')
    commands = parser.add_subparsers(dest='command', required=True)
    enroll = commands.add_parser('enroll')
    enroll.add_argument('--username', required=True)
    enroll.add_argument('--code', help='omit to enter the one-time code privately')
    enroll.add_argument('--label', default='')
    forget = commands.add_parser('forget')
    forget.add_argument('--username', required=True)
    args = parser.parse_args(argv)
    store = AccountStore()
    root = store.path.parent
    try:
        authority = authority_from_environment(root)
    except ManagedConfigError as exc:
        print(f'error: {exc}', file=sys.stderr)
        return 2
    if authority is None:
        print('error: FINEDU_MANAGED_POLICY is not configured', file=sys.stderr)
        return 2
    if args.command == 'forget':
        authority.binding_path(args.username).unlink(missing_ok=True)
        print('binding removed')
        return 0
    try:
        record = store.get(args.username)
    except Exception:
        record = None
    if not record:
        print('error: local account not found', file=sys.stderr)
        return 2
    try:
        from getpass import getpass
        code = args.code if args.code is not None else getpass('Enrollment code: ')
        claims = authority.enroll(args.username, record['salt'], code, args.label)
    except EnrollmentRejected:
        print('error: enrollment code rejected', file=sys.stderr)
        return 1
    except AuthorityDenied:
        print('error: authority refused this account or device', file=sys.stderr)
        return 1
    except AuthorityUnavailable:
        print('error: authority service unavailable', file=sys.stderr)
        return 1
    print(json.dumps({'userId': claims['sub'], 'deviceId': claims['device'], 'role': claims['role']}))
    return 0


if __name__ == '__main__':
    raise SystemExit(main())
