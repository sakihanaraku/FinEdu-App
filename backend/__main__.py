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


class _WindowsServerPlatform:
    """Uvicorn's view of platform without Python 3.12's Windows WMI lookup.

    uvicorn.server asks platform.system() for each socket passed to startup.
    Only this module-local name is replaced; the socket and auth stay intact.
    """

    def __init__(self, real):
        self._real = real

    def system(self):
        return 'Windows' if sys.platform == 'win32' else self._real.system()

    def __getattr__(self, name):
        return getattr(self._real, name)


def _avoid_windows_wmi_in_uvicorn():
    """Keep uvicorn.server's Windows check off platform.system()/WMI."""
    if sys.platform != 'win32':
        return
    import platform as stdlib_platform
    import uvicorn.server as server_module
    if isinstance(server_module.platform, _WindowsServerPlatform):
        return
    server_module.platform = _WindowsServerPlatform(stdlib_platform)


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
    _avoid_windows_wmi_in_uvicorn()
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
