"""第二轮测试共用夹具：可逆（非 DPAPI）替身加密器、临时存储与小型路由装配。

替身加密器只用于加速；真实 DPAPI 兼容性在 test_round2_compat 中用系统 DPAPI 单独验证。
"""
from __future__ import annotations

import hashlib
import itertools
import tempfile
from pathlib import Path

from starlette.concurrency import run_in_threadpool

from backend.round2.store import Round2Store

_PREFIX = b'R2TEST|'


def fake_cryptor(data: bytes, *, decrypt: bool = False, entropy: bytes = b'') -> bytes:
    """可逆混淆，模拟 DPAPI 的“同身份可解、异身份不可解”性质。"""
    key = hashlib.sha256(b'key|' + entropy).digest()
    stream = bytearray()
    counter = itertools.count()
    while len(stream) < len(data):
        stream.extend(hashlib.sha256(key + next(counter).to_bytes(4, 'big')).digest())
    if decrypt:
        if not data.startswith(_PREFIX):
            raise ValueError('bad blob')
        body = data[len(_PREFIX):]
        return bytes(a ^ b for a, b in zip(body, stream))
    body = bytes(a ^ b for a, b in zip(data, stream))
    return _PREFIX + body


def make_store(root, *, role: str = 'student', username: str | None = None,
               salt: bytes = b'round2-test-salt-01', cryptor=None) -> Round2Store:
    username = username or role
    return Round2Store(root, username=username, salt=salt, role=role,
                       cryptor=cryptor or fake_cryptor)


def temp_root(case) -> Path:
    import shutil

    path = Path(tempfile.mkdtemp(prefix='finedu-r2-'))

    def _cleanup():
        # 线程本地 SQLite 连接可能晚于用例释放；测试临时目录清理失败不掩盖断言结果。
        shutil.rmtree(path, ignore_errors=True)

    case.addCleanup(_cleanup)
    return path


def route_app(store):
    """最小 FastAPI 应用，用于验证路由装配与错误映射。"""
    from fastapi import FastAPI

    from backend.round2 import http as r2http
    from backend.round2 import routes as r2routes

    app = FastAPI()
    r2http.install_error_handler(app)
    r2routes.add_round2_routes(app, lambda request: store)
    return app


def run_async(case, fn):
    import asyncio

    return asyncio.run(fn)
