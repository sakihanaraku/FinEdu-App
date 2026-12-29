"""Round 2 存储工厂与请求级解析。

与 ``backend.studio.studio_store`` 相同的缓存策略：同一「根目录 + 角色 + 盐 + 用户名」
复用同一个 ``Round2Store``；不同账户/角色/盐的加密熵不同，物理上也无法互相解密。
"""
from __future__ import annotations

import threading
from pathlib import Path

from .contracts import ROLES
from .store import Round2Store

_CACHE_LOCK = threading.Lock()
_STORES: dict[tuple, Round2Store] = {}


def _salt_bytes(salt) -> bytes:
    if isinstance(salt, bytes):
        return salt
    if isinstance(salt, bytearray):
        return bytes(salt)
    if isinstance(salt, str):
        return salt.encode('utf-8')
    raise TypeError('salt must be bytes or str')


def store_for(root: Path | str, *, role: str, salt, username: str) -> Round2Store:
    """按身份取得（或创建）Round 2 存储。只有服务端解析出的身份可以调用。"""
    if role not in ROLES:
        raise ValueError('invalid role')
    key = (str(Path(root).resolve()), role, _salt_bytes(salt), username)
    with _CACHE_LOCK:
        store = _STORES.get(key)
        if store is None:
            store = Round2Store(root, username=username, salt=salt, role=role)
            _STORES[key] = store
        return store


def clear_cache() -> None:
    """测试用：关闭并清空缓存（不删除任何文件）。"""
    with _CACHE_LOCK:
        stores = list(_STORES.values())
        _STORES.clear()
    for store in stores:
        try:
            store.close()
        except Exception:
            pass
