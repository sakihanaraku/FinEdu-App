"""Pure-stdlib Ed25519 (RFC 8032, PureEdDSA over SHA-512).

Only used to sign/verify short FinEdu license tokens. It is not a general
cryptography toolkit; keep the API limited to 32-byte seeds/keys and messages.
"""
import hashlib

_P = 2 ** 255 - 19
_L = 2 ** 252 + 27742317777372353535851937790883648493
_D = (-121665 * pow(121666, _P - 2, _P)) % _P
_I = pow(2, (_P - 1) // 4, _P)


def _inv(x: int) -> int:
    return pow(x, _P - 2, _P)


def _recover_x(y: int) -> int | None:
    xx = (y * y - 1) * _inv(_D * y * y + 1) % _P
    x = pow(xx, (_P + 3) // 8, _P)
    if (x * x - xx) % _P != 0:
        x = x * _I % _P
    if (x * x - xx) % _P != 0:
        return None
    if x & 1:
        x = _P - x
    return x


_BY = 4 * _inv(5) % _P
_BX = _recover_x(_BY)
_B = (_BX, _BY, 1, _BX * _BY % _P)  # extended coordinates (X, Y, Z, T)
_IDENTITY = (0, 1, 1, 0)


def _add(p1, p2):
    x1, y1, z1, t1 = p1
    x2, y2, z2, t2 = p2
    a = (y1 - x1) * (y2 - x2) % _P
    b = (y1 + x1) * (y2 + x2) % _P
    c = 2 * _D * t1 * t2 % _P
    d = 2 * z1 * z2 % _P
    e, f, g, h = (b - a) % _P, (d - c) % _P, (d + c) % _P, (b + a) % _P
    return e * f % _P, g * h % _P, f * g % _P, e * h % _P


def _mul(point, scalar: int):
    result = _IDENTITY
    addend = point
    while scalar > 0:
        if scalar & 1:
            result = _add(result, addend)
        addend = _add(addend, addend)
        scalar >>= 1
    return result


def _encode(point) -> bytes:
    x, y, z, _ = point
    inv_z = _inv(z)
    x, y = x * inv_z % _P, y * inv_z % _P
    return (y | ((x & 1) << 255)).to_bytes(32, 'little')


def _decode(data: bytes):
    if len(data) != 32:
        raise ValueError('invalid point length')
    bits = int.from_bytes(data, 'little')
    sign = bits >> 255
    y = bits & ((1 << 255) - 1)
    if y >= _P:
        raise ValueError('invalid point')
    x = _recover_x(y)
    if x is None:
        raise ValueError('invalid point')
    if x == 0 and sign:
        raise ValueError('invalid point')
    if x & 1 != sign:
        x = _P - x
    return (x, y, 1, x * y % _P)


def _expand(seed: bytes):
    if len(seed) != 32:
        raise ValueError('seed must be 32 bytes')
    digest = hashlib.sha512(seed).digest()
    scalar = int.from_bytes(digest[:32], 'little')
    scalar &= (1 << 254) - 8
    scalar |= 1 << 254
    return scalar, digest[32:]


def public_key(seed: bytes) -> bytes:
    scalar, _ = _expand(seed)
    return _encode(_mul(_B, scalar))


def sign(seed: bytes, message: bytes) -> bytes:
    scalar, prefix = _expand(seed)
    public = _encode(_mul(_B, scalar))
    nonce = int.from_bytes(hashlib.sha512(prefix + message).digest(), 'little') % _L
    r = _encode(_mul(_B, nonce))
    challenge = int.from_bytes(hashlib.sha512(r + public + message).digest(), 'little') % _L
    s = (nonce + challenge * scalar) % _L
    return r + s.to_bytes(32, 'little')


def verify(public: bytes, message: bytes, signature: bytes) -> bool:
    if len(public) != 32 or len(signature) != 64:
        return False
    try:
        a = _decode(public)
        r = _decode(signature[:32])
    except ValueError:
        return False
    s = int.from_bytes(signature[32:], 'little')
    if s >= _L:
        return False
    challenge = int.from_bytes(hashlib.sha512(signature[:32] + public + message).digest(), 'little') % _L
    left = _mul(_B, s)
    right = _add(r, _mul(a, challenge))
    return _encode(left) == _encode(right)
