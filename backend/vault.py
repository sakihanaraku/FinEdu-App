"""DPAPI is scoped to the current Windows account, never to the machine."""
import ctypes as ct
import os
import tempfile
from ctypes import wintypes as win
from pathlib import Path

MAX_CREDENTIAL_BYTES = 16_384


class Blob(ct.Structure):
    _fields_ = [('size', win.DWORD), ('data', ct.c_void_p)]


def dpapi(data: bytes, *, decrypt: bool) -> bytes:
    crypt = ct.WinDLL('crypt32', use_last_error=True)
    kernel = ct.WinDLL('kernel32', use_last_error=True)
    kernel.LocalFree.argtypes = [ct.c_void_p]
    kernel.LocalFree.restype = ct.c_void_p
    fn = crypt.CryptUnprotectData if decrypt else crypt.CryptProtectData
    fn.argtypes = [ct.POINTER(Blob), ct.c_void_p, ct.c_void_p, ct.c_void_p,
                   ct.c_void_p, win.DWORD, ct.POINTER(Blob)]
    fn.restype = win.BOOL
    buf = ct.create_string_buffer(data)
    source, result = Blob(len(data), ct.addressof(buf)), Blob()
    try:
        # CRYPTPROTECT_UI_FORBIDDEN: no interactive prompts on worker threads.
        if not fn(ct.byref(source), None, None, None, None, 1, ct.byref(result)):
            raise ct.WinError(ct.get_last_error())
        return ct.string_at(result.data, result.size)
    finally:
        ct.memset(buf, 0, len(buf))
        if result.data:
            ct.memset(result.data, 0, result.size)
            kernel.LocalFree(result.data)


def valid_key(value: bytes) -> bool:
    return 8 <= len(value) <= 512 and all(33 <= ch <= 126 for ch in value)


class Vault:
    def __init__(self, path: Path | None = None):
        self.path = path or Path(os.environ['LOCALAPPDATA']) / 'FinEduApp' / 'key.dpapi'

    def load(self) -> bytes | None:
        try:
            if self.path.stat().st_size > MAX_CREDENTIAL_BYTES:
                raise ValueError('Credential file too large')
            encrypted = self.path.read_bytes()
        except FileNotFoundError:
            return None
        value = dpapi(encrypted, decrypt=True)
        if not valid_key(value):
            raise ValueError('Invalid credential')
        return value

    def replace(self, key: bytes | None, remember: bool) -> None:
        if not remember or not key:
            self.path.unlink(missing_ok=True)
            return
        encrypted = dpapi(key, decrypt=False)
        self.path.parent.mkdir(parents=True, exist_ok=True)
        tmp = None
        try:
            with tempfile.NamedTemporaryFile(dir=self.path.parent, delete=False) as f:
                tmp = Path(f.name)
                f.write(encrypted)
            os.replace(tmp, self.path)
        finally:
            if tmp is not None:
                tmp.unlink(missing_ok=True)
