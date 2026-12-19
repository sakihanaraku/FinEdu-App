"""The parent receives the ephemeral port and session capability over stdout."""
import json
import secrets
import socket
import sys
import threading

import uvicorn

from .accounts import AccountStore
from .api import create_app
from .remote_authority import ManagedConfigError, authority_from_environment
from .vault import Vault


def managed_authority(accounts: AccountStore):
    """Fail closed when a managed distribution is configured but unusable."""
    try:
        authority = authority_from_environment(accounts.path.parent)
    except ManagedConfigError as exc:
        print(f'error: {exc}', file=sys.stderr)
        raise SystemExit(2) from None
    if authority is not None and not accounts.path.exists():
        print('error: managed deployment requires a pre-provisioned account database', file=sys.stderr)
        raise SystemExit(2)
    return authority


def main():
    token = secrets.token_urlsafe(32)
    accounts = AccountStore()
    authority = managed_authority(accounts)
    server = uvicorn.Server(uvicorn.Config(
        create_app(token, Vault(), accounts=accounts, offline_authority=authority),
        access_log=False, log_level='critical',
        proxy_headers=False, ws='none', timeout_graceful_shutdown=3,
    ))

    def watch_parent():
        try:
            sys.stdin.buffer.read(1)
        finally:
            server.should_exit = True

    with socket.socket() as sock:
        sock.bind(('127.0.0.1', 0))
        sock.listen(128)
        print(json.dumps({'port': sock.getsockname()[1], 'session': token}), flush=True)
        threading.Thread(target=watch_parent, daemon=True, name='parent-watch').start()
        server.run(sockets=[sock])


if __name__ == '__main__':
    main()
