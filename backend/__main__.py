"""The parent receives the ephemeral port and session capability over stdout."""
import json
import secrets
import socket
import sys
import threading

import uvicorn

from .api import create_app
from .vault import Vault


def main():
    token = secrets.token_urlsafe(32)
    server = uvicorn.Server(uvicorn.Config(
        create_app(token, Vault()), access_log=False, log_level='critical',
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
