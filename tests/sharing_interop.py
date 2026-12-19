"""Run the desktop sharing client against an isolated standalone server (Windows).

    .\\.venv\\Scripts\\python.exe tests\\sharing_interop.py

Use --server PATH for an executable supporting --port, --accounts, --root and
FINEDU_TEST_SERVER_SESSION. Never connects to an existing desktop instance.
"""
import argparse
import hashlib
import os
import secrets
import socket
import subprocess
import sys
import tempfile
import time
from pathlib import Path

import httpx

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO))

from backend.accounts import AccountStore  # noqa: E402

PROJECT = REPO / 'tests' / 'SharingInterop'
CLIENT = PROJECT / 'bin' / 'Release' / 'net8.0-windows' / 'SharingInterop.dll'


def wait_ready(server, port, session):
    deadline = time.monotonic() + 20
    with httpx.Client(trust_env=False, timeout=1) as client:
        while time.monotonic() < deadline:
            if server.poll() is not None:
                raise RuntimeError(f'Sharing server exited during startup ({server.returncode})')
            try:
                response = client.get(f'http://127.0.0.1:{port}/auth/state',
                                      headers={'X-FinEdu-Session': session})
            except httpx.TransportError:
                time.sleep(0.1)
                continue
            response.raise_for_status()
            if not response.json()['initialized']:
                raise RuntimeError('Sandbox account database unavailable')
            return
    raise TimeoutError('Sharing server did not become ready')


def run(command, root):
    accounts = root / 'account.sqlite3'
    store = AccountStore(accounts)
    store.ensure()
    password = '联调-' + secrets.token_urlsafe(16)
    store.register('interop_学生', 'interop@example.org', password.encode())
    profile = hashlib.sha256(store.get('interop_学生')['salt']).hexdigest()[:32]
    original = accounts.read_bytes()
    env = {k: v for k, v in os.environ.items() if not k.startswith('FINEDU_')}
    env.update(LOCALAPPDATA=str(root), PYTHONUTF8='1')
    for phase in ('publish', 'restart'):
        with socket.socket() as probe:
            probe.bind(('127.0.0.1', 0))
            port = probe.getsockname()[1]
        session = secrets.token_urlsafe(24)
        args = [*command, '--port', str(port), '--accounts', str(accounts), '--root', str(root / 'server')]
        # The server banner contains a token. Keep it out of logs and command lines.
        with subprocess.Popen(args, cwd=REPO, env=dict(env, FINEDU_TEST_SERVER_SESSION=session),
                              stdout=subprocess.DEVNULL) as server:
            try:
                wait_ready(server, port, session)
                subprocess.run(['dotnet', str(CLIENT), str(port), phase], cwd=REPO, env=env,
                               input=f'{session}\n{password}\n{profile}\n'.encode(), timeout=120, check=True)
            finally:
                server.terminate()
                server.wait(timeout=10)
        if accounts.read_bytes() != original:
            raise RuntimeError('Server modified the sandbox account database')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--server', type=Path, help='Standalone test server executable (default: Python)')
    options = parser.parse_args()
    command = ([str(options.server.resolve(strict=True))] if options.server else
               [sys.executable, str(REPO / 'tests' / 'sharing_test_server.py')])
    with tempfile.TemporaryDirectory(prefix='finedu-sharing-interop-') as directory:
        subprocess.run(['dotnet', 'build', str(PROJECT), '-c', 'Release', '--disable-build-servers'],
                       env=dict(os.environ, TEMP=directory, TMP=directory), check=True)
        run(command, Path(directory))
