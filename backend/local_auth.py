"""Small C account verifier used by the local backend.

The process is loopback-private (stdin/stdout only); it never serves the
remote authority or sharing API.  Python keeps the existing account DB and
DPAPI grant format, while PBKDF2/password verification is performed by C.
"""
from __future__ import annotations

import struct
import subprocess
from pathlib import Path

from .accounts import AccountStore, InvalidPassword, Locked, Unavailable


class LocalAuth:
    def __init__(self, store: AccountStore, executable: Path | None = None):
        root = Path(__file__).resolve().parents[1]
        self.executable = executable or (root / "server-c" / "build" / "finedu-local-auth.exe")
        self.store = store
        self.process: subprocess.Popen | None = None

    def start(self) -> None:
        if self.process and self.process.poll() is None:
            return
        if self.process:
            self.close()
        if not self.executable.is_file():
            raise FileNotFoundError(self.executable)
        self.process = subprocess.Popen(
            [str(self.executable), str(self.store.path)],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
        )

    def close(self) -> None:
        p, self.process = self.process, None
        if p:
            if p.stdin:
                p.stdin.close()
            if p.stdout:
                p.stdout.close()
            p.terminate()
            try:
                p.wait(timeout=1)
            except subprocess.TimeoutExpired:
                p.kill()

    def verify_password(self, username: str, password: bytes) -> bytes:
        try:
            self.start()
            assert self.process and self.process.stdin and self.process.stdout
            name = username.encode("utf-8")
            # K = verify only; C returns status + 16-byte account salt.
            header = struct.pack("<cHHQQ", b"K", len(name), len(password), 0, 0)
            self.process.stdin.write(header + name + password)
            self.process.stdin.flush()
            reply = self.process.stdout.read(53)
            if len(reply) != 53:
                raise Unavailable()
        except (OSError, BrokenPipeError, AssertionError):
            self.close()
            raise Unavailable() from None
        status = reply[0]
        if status == 1:
            raise InvalidPassword()
        if status == 2:
            raise Locked()
        if status != 0:
            raise Unavailable()
        return reply[1:17]
