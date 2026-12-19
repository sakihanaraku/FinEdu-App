"""Canonical signed tokens shared by the authority service and the desktop adapter."""
import base64
import hashlib
import hmac
import json
from urllib.parse import urlsplit

from . import ed25519

VERSION = 1
BINDING = 'finedu.binding'
LICENSE = 'finedu.license'
ACCESS = 'finedu.access'
POLICY = 'finedu.deployment'
MAX_TOKEN_CHARS = 8192
CLOCK_SKEW = 120


class TokenError(Exception):
    """Invalid, forged, expired or wrongly scoped token. Never carries token bytes."""


def b64url_encode(data: bytes) -> str:
    return base64.urlsafe_b64encode(data).rstrip(b'=').decode('ascii')


def b64url_decode(text: str, *, max_bytes: int = MAX_TOKEN_CHARS) -> bytes:
    if not isinstance(text, str) or not text or len(text) > max_bytes * 2:
        raise TokenError('invalid encoding')
    try:
        raw = base64.urlsafe_b64decode(text + '=' * (-len(text) % 4))
    except (ValueError, TypeError):
        raise TokenError('invalid encoding') from None
    if b64url_encode(raw) != text:
        raise TokenError('invalid encoding')
    return raw


def key_id(public: bytes) -> str:
    return b64url_encode(hashlib.sha256(public).digest()[:8])


def canonical(payload: dict) -> bytes:
    try:
        return json.dumps(payload, sort_keys=True, separators=(',', ':'),
                          ensure_ascii=False, allow_nan=False).encode('utf-8')
    except (TypeError, ValueError):
        raise TokenError('invalid payload') from None


def sign_token(seed: bytes, payload: dict) -> str:
    body = b64url_encode(canonical(payload))
    signature = ed25519.sign(seed, body.encode('ascii'))
    return body + '.' + b64url_encode(signature)


def _open(public: bytes, token: str) -> dict:
    if not isinstance(token, str) or len(token) > MAX_TOKEN_CHARS or token.count('.') != 1:
        raise TokenError('malformed token')
    body, signature = token.split('.')
    try:
        raw_sig = b64url_decode(signature, max_bytes=64)
        body_bytes = body.encode('ascii')
    except (TokenError, UnicodeEncodeError):
        raise TokenError('malformed token') from None
    if len(raw_sig) != 64 or not ed25519.verify(public, body_bytes, raw_sig):
        raise TokenError('bad signature')
    try:
        payload = json.loads(b64url_decode(body, max_bytes=2048))
    except (TokenError, ValueError, UnicodeDecodeError, RecursionError):
        raise TokenError('malformed payload') from None
    if not isinstance(payload, dict):
        raise TokenError('malformed payload')
    return payload


def _common(payload: dict, *, typ: str, issuer: str, kid: str) -> None:
    if payload.get('v') != VERSION or payload.get('typ') != typ:
        raise TokenError('wrong token type')
    if payload.get('iss') != issuer or payload.get('kid') != kid:
        raise TokenError('wrong issuer')


def _text(value, low=1, high=80) -> bool:
    return isinstance(value, str) and low <= len(value) <= high and all(ord(ch) >= 32 for ch in value)


def _integer(value) -> bool:
    return type(value) is int


def verify_binding(public: bytes, token: str, *, issuer: str, kid: str) -> dict:
    payload = _open(public, token)
    _common(payload, typ=BINDING, issuer=issuer, kid=kid)
    if not all(_text(payload.get(k), 1, 80) for k in ('sub', 'device')):
        raise TokenError('invalid binding')
    if payload.get('role') not in ('teacher', 'student') or not _integer(payload.get('iat')):
        raise TokenError('invalid binding')
    return payload


def verify_license(public: bytes, token: str, *, issuer: str, kid: str, now: int,
                   subject: str | None = None, device: str | None = None,
                   role: str | None = None) -> dict:
    payload = _open(public, token)
    _common(payload, typ=LICENSE, issuer=issuer, kid=kid)
    fields = ('sub', 'device', 'iat', 'nbf', 'exp', 'offlineUntil', 'epoch')
    if not _text(payload.get('sub'), 1, 80) or not _text(payload.get('device'), 1, 80):
        raise TokenError('invalid license')
    if not all(_integer(payload.get(k)) for k in ('iat', 'nbf', 'exp', 'offlineUntil', 'epoch')):
        raise TokenError('invalid license')
    if payload.get('role') not in ('teacher', 'student'):
        raise TokenError('invalid license')
    if subject is not None and payload['sub'] != subject:
        raise TokenError('wrong subject')
    if device is not None and payload['device'] != device:
        raise TokenError('wrong device')
    if role is not None and payload['role'] != role:
        raise TokenError('wrong role')
    issued, not_before = payload['iat'], payload['nbf']
    expires, offline_until = payload['exp'], payload['offlineUntil']
    # exp is the short online window; offlineUntil is an independent (longer)
    # offline allowance, capped only to reject obviously bogus values.
    if (not_before > issued + CLOCK_SKEW or expires <= issued
            or not 0 < offline_until <= issued + 400 * 86400):
        raise TokenError('invalid license window')
    if now < not_before - CLOCK_SKEW or now >= expires:
        raise TokenError('license expired')
    return payload


def verify_access(public: bytes, token: str, *, issuer: str, kid: str, now: int,
                  subject: str | None = None, device: str | None = None,
                  role: str | None = None) -> dict:
    """Verify a short-lived online access token (typ=finedu.access).

    Online APIs such as the sharing platform accept this token, not the
    long-lived offline license. Device/user revocation is checked separately
    by the service on every request.
    """
    payload = _open(public, token)
    _common(payload, typ=ACCESS, issuer=issuer, kid=kid)
    if not _text(payload.get('sub'), 1, 80) or not _text(payload.get('device'), 1, 80):
        raise TokenError('invalid access token')
    if not all(_integer(payload.get(k)) for k in ('iat', 'nbf', 'exp', 'epoch')):
        raise TokenError('invalid access token')
    if payload.get('role') not in ('teacher', 'student'):
        raise TokenError('invalid access token')
    if subject is not None and payload['sub'] != subject:
        raise TokenError('wrong subject')
    if device is not None and payload['device'] != device:
        raise TokenError('wrong device')
    if role is not None and payload['role'] != role:
        raise TokenError('wrong role')
    issued, not_before = payload['iat'], payload['nbf']
    expires = payload['exp']
    if not_before > issued + CLOCK_SKEW or expires <= issued:
        raise TokenError('invalid access window')
    if now < not_before - CLOCK_SKEW or now >= expires:
        raise TokenError('access token expired')
    return payload


def valid_authority_url(url: str) -> bool:
    if (not _text(url, 8, 200) or any(c.isspace() or c in '\\?#@' or ord(c) == 127 for c in url)):
        return False
    try:
        parts = urlsplit(url)
        if not parts.hostname or parts.port == 0:
            return False
    except ValueError:
        return False
    return parts.scheme == 'https' or (
        parts.scheme == 'http' and parts.hostname in ('127.0.0.1', 'localhost'))


def verify_policy(public: bytes, payload: dict) -> dict:
    """A deployment policy is signed by the issuer key pinned in the managed build."""
    if not isinstance(payload, dict) or payload.get('v') != VERSION or payload.get('typ') != POLICY:
        raise TokenError('invalid policy')
    if not _text(payload.get('issuer'), 1, 64) or '/' in payload['issuer']:
        raise TokenError('invalid policy')
    if payload.get('kid') != key_id(public):
        raise TokenError('invalid policy')
    if not valid_authority_url(payload.get('authorityUrl')):
        raise TokenError('invalid authority url')
    if payload.get('sharing', 'local') not in ('local', 'unified-v1'):
        raise TokenError('invalid sharing mode')
    if payload.get('publicKey') != b64url_encode(public):
        raise TokenError('invalid policy key')
    return payload


def verify_policy_token(token: str, *, trusted_public: bytes | None = None) -> tuple[dict, bytes]:
    """Verify a self-describing deployment policy token and return (payload, public key).

    `trusted_public` is the trust anchor pinned by a managed release; when given the
    policy must commit to exactly that key, otherwise loading is refused.
    """
    if not isinstance(token, str) or len(token) > MAX_TOKEN_CHARS or token.count('.') != 1:
        raise TokenError('malformed policy')
    body = token.split('.')[0]
    try:
        claimed = json.loads(b64url_decode(body, max_bytes=2048))
    except (TokenError, ValueError, UnicodeDecodeError, RecursionError):
        raise TokenError('malformed policy') from None
    if not isinstance(claimed, dict) or not isinstance(claimed.get('publicKey'), str):
        raise TokenError('malformed policy')
    try:
        public = b64url_decode(claimed['publicKey'], max_bytes=64)
    except TokenError:
        raise TokenError('malformed policy') from None
    if len(public) != 32:
        raise TokenError('malformed policy')
    payload = _open(public, token)
    verified = verify_policy(public, payload)
    if trusted_public is not None and not hmac.compare_digest(public, trusted_public):
        raise TokenError('untrusted policy key')
    return verified, public
