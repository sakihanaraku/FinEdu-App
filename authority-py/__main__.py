"""Run the FinEdu authority service.

  python -m authority-py keygen --out signing-key.json
  python -m authority-py serve --db authority.sqlite3 --key signing-key.json --port 8787

Admin routes require the X-Authority-Admin header. Supply its value through the
FINEDU_AUTHORITY_ADMIN_TOKEN environment variable (never as a command argument).
Bind to 127.0.0.1 and put a TLS reverse proxy in front for remote deployments.
"""
import argparse
import json
import os
import sys
from pathlib import Path

from . import ed25519
from .tokens import POLICY, TokenError, b64url_decode, b64url_encode, key_id, sign_token, verify_policy


def _keygen(out: Path) -> int:
    if out.exists():
        print('error: refusing to overwrite an existing key file', file=sys.stderr)
        return 1
    seed = os.urandom(32)
    public = ed25519.public_key(seed)
    document = {'v': 1, 'seed': b64url_encode(seed), 'publicKey': b64url_encode(public), 'keyId': key_id(public)}
    out.parent.mkdir(parents=True, exist_ok=True)
    fd = os.open(str(out), os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
    with os.fdopen(fd, 'w', encoding='utf-8') as handle:
        json.dump(document, handle)
    print(json.dumps({'publicKey': document['publicKey'], 'keyId': document['keyId']}))
    return 0


def _load_key(path: Path) -> bytes:
    document = json.loads(path.read_text(encoding='utf-8'))
    seed = b64url_decode(document['seed'], max_bytes=64)
    if len(seed) != 32 or b64url_decode(document['publicKey'], max_bytes=64) != ed25519.public_key(seed):
        raise ValueError('signing key file is invalid')
    return seed


def _serve(args) -> int:
    import uvicorn
    seed = _load_key(Path(args.key))
    admin_token = os.environ.get('FINEDU_AUTHORITY_ADMIN_TOKEN', '')
    if len(admin_token) < 16:
        print('error: FINEDU_AUTHORITY_ADMIN_TOKEN must be at least 16 characters', file=sys.stderr)
        return 2
    from .service import create_authority_app

    app = create_authority_app(Path(args.db), private_key=seed, admin_token=admin_token,
                               issuer=args.issuer)
    uvicorn.run(app, host=args.host, port=args.port, access_log=False,
                proxy_headers=args.proxy_headers, log_level='warning')
    return 0


def _policy(args) -> int:
    """Run on the issuer host. Only the signed public policy goes to the desktop."""
    try:
        seed = _load_key(Path(args.key))
        public = ed25519.public_key(seed)
        payload = dict(v=1, typ=POLICY, issuer=args.issuer, kid=key_id(public),
                       publicKey=b64url_encode(public), authorityUrl=args.url, sharing='unified-v1')
        verify_policy(public, payload)
        token = sign_token(seed, payload)
        with Path(args.out).open('x', encoding='ascii') as target:
            target.write(token)
    except (OSError, ValueError, KeyError, TypeError, TokenError):
        print('error: check signing key, issuer, URL and unused output path', file=sys.stderr)
        return 2
    print('Public trust key:', payload['publicKey'])
    return 0


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(prog='python -m authority-py')
    commands = parser.add_subparsers(dest='command', required=True)
    keygen = commands.add_parser('keygen')
    keygen.add_argument('--out', required=True)
    policy = commands.add_parser('policy', help='sign a desktop policy for the unified server')
    policy.add_argument('--key', required=True)
    policy.add_argument('--url', required=True)
    policy.add_argument('--issuer', default='finedu-authority')
    policy.add_argument('--out', required=True)
    serve = commands.add_parser('serve')
    serve.add_argument('--db', required=True)
    serve.add_argument('--key', required=True)
    serve.add_argument('--host', default='127.0.0.1')
    serve.add_argument('--port', type=int, default=8787)
    serve.add_argument('--issuer', default='finedu-authority')
    serve.add_argument('--proxy-headers', action='store_true')
    args = parser.parse_args(argv)
    if args.command == 'keygen':
        return _keygen(Path(args.out))
    if args.command == 'policy':
        return _policy(args)
    return _serve(args)


if __name__ == '__main__':
    raise SystemExit(main())
