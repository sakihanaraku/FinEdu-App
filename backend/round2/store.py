"""第二轮本地加密存储。

设计要点（Technical 二）：
- 每个「账户 + 角色」一个独立 SQLite 文件：``<root>/round2/<role>/round2.sqlite3``；
- 文档正文整体 DPAPI 加密（entropy 绑定角色 + 用户名 + 账户盐），库里只留 kind/id/seq/updated_at；
- 因此跨账户、跨角色、同账户不同盐都无法解密彼此的数据；身份由服务端认证会话决定，客户端只传业务 id；
- schema 版本记录在 meta 表，迁移前写一致性快照（各 kind 文档计数 + 版本），迁移可重复执行、失败回滚；
- 删改仅通过本模块的 put/delete，文档内部字段（如来源、版本号）由各业务服务维护，旧数据不做无依据补造。
"""
from __future__ import annotations

import hashlib
import json
import os
import sqlite3
import threading
from contextlib import contextmanager
from datetime import datetime
from pathlib import Path
from typing import Any, Callable, Iterator

from .contracts import (
    Round2Error,
    Round2Forbidden,
    Round2Invalid,
    Round2Unavailable,
    ROLES,
    iso,
    utcnow,
)

SCHEMA_VERSION = 1
DB_NAME = 'round2.sqlite3'
ENTROPY_PREFIX = b'FinEduRound2|v1|'
_MAX_DOC_BYTES = 48 * 1024 * 1024

_UNREADABLE = '本地第二轮数据暂时无法读取。'
_UNAVAILABLE = '本地数据加密组件不可用，无法读取或保存数据。'
_CORRUPT = '本地第二轮数据校验失败，请勿继续写入，并联系管理员或从备份恢复。'

_SCHEMA = """
CREATE TABLE IF NOT EXISTS docs (
    kind TEXT NOT NULL,
    id TEXT NOT NULL,
    seq INTEGER NOT NULL,
    updated_at TEXT NOT NULL,
    blob BLOB NOT NULL,
    PRIMARY KEY (kind, id)
);
CREATE INDEX IF NOT EXISTS idx_r2_docs_kind_seq ON docs(kind, seq);
CREATE TABLE IF NOT EXISTS meta (
    key TEXT PRIMARY KEY,
    value TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS migrations (
    version INTEGER PRIMARY KEY,
    applied_at TEXT NOT NULL,
    snapshot TEXT NOT NULL
);
"""


def _dpapi(data: bytes, *, decrypt: bool, entropy: bytes) -> bytes:
    """默认加密器：延迟导入，便于在非 Windows 测试环境注入替身。"""
    from .. import vault

    return vault.dpapi(data, decrypt=decrypt, entropy=entropy)


def _as_bytes(value: Any, *, name: str) -> bytes:
    if isinstance(value, bytes):
        raw = value
    elif isinstance(value, str):
        raw = value.encode('utf-8')
    else:
        raise ValueError(f'invalid {name}')
    if not raw:
        raise ValueError(f'invalid {name}')
    return raw


class Round2Store:
    """单个账户角色的第二轮加密文档库；线程安全。"""

    def __init__(
        self,
        root: Path | str,
        *,
        username: str,
        salt: bytes | str,
        role: str,
        cryptor: Callable[..., bytes] | None = None,
        schema_version: int = SCHEMA_VERSION,
    ):
        if role not in ROLES:
            raise ValueError('invalid round2 role')
        if not isinstance(username, str) or not username.strip():
            raise ValueError('invalid round2 username')
        if not isinstance(root, (str, Path)) or not str(root).strip():
            raise ValueError('invalid round2 root')
        self.role = role
        self.username = username
        self.root = Path(root)
        self.dir = self.root / 'round2' / role
        # 用户名只以哈希出现在文件名中：同一 root 下不同账户物理隔离，且不泄露名称。
        account_tag = hashlib.sha256(username.encode('utf-8')).hexdigest()[:20]
        self.db_name = f'round2-{account_tag}.sqlite3'
        self.path = self.dir / self.db_name
        self._salt = _as_bytes(salt, name='salt')
        self._entropy = ENTROPY_PREFIX + role.encode('ascii') + b'|' + username.encode('utf-8') + b'|' + self._salt
        self._cryptor = cryptor or _dpapi
        self._lock = threading.RLock()
        self._tls = threading.local()
        # 记录所有线程建立的连接：close() 时必须全部释放（路由在线程池中执行，连接不在调用线程上）。
        self._conns: list[sqlite3.Connection] = []
        self._generation = 0
        self._schema_version = int(schema_version)
        # 就绪标记按线程保存：不同线程各自建立连接；新线程打开连接时不能把
        # 其他线程正在使用的连接标记为“未迁移”，否则会在事务中途重跑迁移并失败。
        self._ready_pid = os.getpid()

    # ------------------------------------------------------------------
    # 加解密
    # ------------------------------------------------------------------
    def _enc(self, doc: dict[str, Any]) -> bytes:
        try:
            payload = json.dumps(doc, ensure_ascii=False, separators=(',', ':')).encode('utf-8')
        except (TypeError, ValueError):
            raise Round2Invalid() from None
        if len(payload) > _MAX_DOC_BYTES:
            raise Round2Invalid()
        try:
            return self._cryptor(payload, decrypt=False, entropy=self._entropy)
        except Round2Error:
            raise
        except Exception:
            raise Round2Unavailable(_UNAVAILABLE) from None

    def _dec(self, blob: Any) -> dict[str, Any]:
        if not isinstance(blob, (bytes, bytearray, memoryview)) or len(blob) == 0:
            raise Round2Unavailable(_UNREADABLE)
        try:
            raw = self._cryptor(bytes(blob), decrypt=True, entropy=self._entropy)
        except Round2Error:
            raise
        except Exception:
            raise Round2Unavailable(_UNREADABLE) from None
        try:
            doc = json.loads(raw.decode('utf-8'))
        except Exception:
            raise Round2Unavailable(_CORRUPT) from None
        if not isinstance(doc, dict):
            raise Round2Unavailable(_CORRUPT)
        return doc

    # ------------------------------------------------------------------
    # SQLite 基础设施
    # ------------------------------------------------------------------
    def _connect(self) -> sqlite3.Connection:
        try:
            self.dir.mkdir(parents=True, exist_ok=True)
            conn = sqlite3.connect(str(self.path), timeout=10, isolation_level=None, check_same_thread=False)
            conn.row_factory = sqlite3.Row
            conn.execute('PRAGMA busy_timeout=10000')
            conn.execute('PRAGMA journal_mode=WAL')
            conn.execute('PRAGMA synchronous=NORMAL')
            return conn
        except (sqlite3.Error, OSError):
            raise Round2Unavailable(_UNAVAILABLE) from None

    def _conn(self) -> sqlite3.Connection:
        pid = os.getpid()
        generation = self._generation
        conn = getattr(self._tls, 'conn', None)
        if conn is None or self._ready_pid != pid or getattr(self._tls, 'gen', None) != generation:
            conn = self._connect()
            self._tls.conn = conn
            self._tls.gen = generation
            self._tls.depth = 0
            self._ready_pid = pid
            self._tls.ready = False
            with self._lock:
                self._conns.append(conn)
        if not getattr(self._tls, 'ready', False):
            self._migrate(conn)
            self._tls.ready = True
        return conn

    def close(self) -> None:
        with self._lock:
            self._generation += 1
            conns = list(self._conns)
            self._conns.clear()
        for conn in conns:
            try:
                conn.close()
            except sqlite3.Error:
                pass
        self._tls.conn = None
        self._tls.depth = 0
        self._tls.ready = False

    # ------------------------------------------------------------------
    # schema 版本与迁移（可重复执行、失败回滚、迁移前快照）
    # ------------------------------------------------------------------
    def _read_version(self, conn: sqlite3.Connection) -> int:
        try:
            row = conn.execute("SELECT value FROM meta WHERE key='schema_version'").fetchone()
        except sqlite3.Error:
            return 0
        if row is None:
            return 0
        try:
            return int(row['value'])
        except (TypeError, ValueError):
            raise Round2Unavailable(_CORRUPT) from None

    def _snapshot(self, conn: sqlite3.Connection, version: int) -> dict[str, Any]:
        counts: dict[str, int] = {}
        has_docs = conn.execute("SELECT name FROM sqlite_master WHERE type='table' AND name='docs'").fetchone()
        if has_docs:
            try:
                for row in conn.execute('SELECT kind, COUNT(*) AS n FROM docs GROUP BY kind ORDER BY kind'):
                    counts[str(row['kind'])] = int(row['n'])
            except sqlite3.Error:
                raise Round2Unavailable(_UNREADABLE) from None
        return {'version': version, 'at': iso(), 'counts': counts, 'schemaVersion': SCHEMA_VERSION}

    def _migrate(self, conn: sqlite3.Connection) -> None:
        """把库升级到 SCHEMA_VERSION；每一步在事务内，失败停在原版本。"""
        with self._lock:
            try:
                conn.execute('BEGIN IMMEDIATE')
            except sqlite3.Error:
                raise Round2Unavailable(_UNAVAILABLE) from None
            try:
                existing = self._read_version(conn)
                if existing > SCHEMA_VERSION:
                    raise Round2Unavailable('本地数据来自更新版本的应用，请升级后再打开。')
                for statement in _SCHEMA.split(';'):
                    if statement.strip():
                        conn.execute(statement)
                if existing == 0:
                    snapshot = self._snapshot(conn, 0)
                    conn.execute(
                        'INSERT OR REPLACE INTO migrations (version, applied_at, snapshot) VALUES (?, ?, ?)',
                        (0, iso(), json.dumps(snapshot, ensure_ascii=False)),
                    )
                if existing < SCHEMA_VERSION:
                    before = self._snapshot(conn, existing)
                    # v1：建立文档表 + meta（后续版本在此按版本号逐级追加）
                    conn.execute(
                        "INSERT INTO meta (key, value) VALUES ('schema_version', ?) "
                        "ON CONFLICT(key) DO UPDATE SET value=excluded.value",
                        (str(SCHEMA_VERSION),),
                    )
                    conn.execute(
                        'INSERT OR REPLACE INTO migrations (version, applied_at, snapshot) VALUES (?, ?, ?)',
                        (SCHEMA_VERSION, iso(), json.dumps(before, ensure_ascii=False)),
                    )
                conn.execute('COMMIT')
            except Round2Error:
                try:
                    conn.execute('ROLLBACK')
                except sqlite3.Error:
                    pass
                raise
            except sqlite3.Error:
                try:
                    conn.execute('ROLLBACK')
                except sqlite3.Error:
                    pass
                raise Round2Unavailable(_CORRUPT) from None

    @property
    def schema_version(self) -> int:
        return self._read_version(self._conn())

    def migration_history(self) -> list[dict[str, Any]]:
        rows = self._conn().execute('SELECT version, applied_at, snapshot FROM migrations ORDER BY version').fetchall()
        out = []
        for row in rows:
            try:
                snapshot = json.loads(row['snapshot'])
            except (TypeError, ValueError):
                snapshot = {}
            out.append({'version': row['version'], 'appliedAt': row['applied_at'], 'snapshot': snapshot})
        return out

    # ------------------------------------------------------------------
    # 事务
    # ------------------------------------------------------------------
    @contextmanager
    def transaction(self) -> Iterator['Round2Store']:
        """可重入写事务；内层加入外层事务，任何异常整体回滚。"""
        conn = self._conn()
        with self._lock:
            depth = getattr(self._tls, 'depth', 0)
            if depth:
                self._tls.depth = depth + 1
                try:
                    yield self
                finally:
                    self._tls.depth = depth
                return
            try:
                conn.execute('BEGIN IMMEDIATE')
            except sqlite3.Error:
                raise Round2Unavailable(_UNAVAILABLE) from None
            self._tls.depth = 1
            try:
                yield self
                conn.execute('COMMIT')
            except BaseException:
                try:
                    conn.execute('ROLLBACK')
                except sqlite3.Error:
                    pass
                raise
            finally:
                self._tls.depth = 0

    # ------------------------------------------------------------------
    # 文档读写
    # ------------------------------------------------------------------
    def _execute(self, sql: str, params: tuple = ()) -> sqlite3.Cursor:
        try:
            return self._conn().execute(sql, params)
        except sqlite3.Error:
            raise Round2Unavailable(_UNAVAILABLE) from None

    def put(self, kind: str, doc_id: str, doc: dict[str, Any]) -> dict[str, Any]:
        """新增或整体替换一份加密文档；保留首次写入的 seq，以便稳定排序。"""
        if not isinstance(kind, str) or not kind or not isinstance(doc_id, str) or not doc_id or len(doc_id) > 96:
            raise Round2Invalid()
        if not isinstance(doc, dict):
            raise Round2Invalid()
        with self._lock:
            blob = self._enc(doc)
            now = iso(utcnow())
            row = self._execute('SELECT seq FROM docs WHERE kind=? AND id=?', (kind, doc_id)).fetchone()
            if row is None:
                seq = int(self._execute('SELECT COALESCE(MAX(seq), 0) + 1 AS n FROM docs').fetchone()['n'])
                self._execute(
                    'INSERT INTO docs (kind, id, seq, updated_at, blob) VALUES (?, ?, ?, ?, ?)',
                    (kind, doc_id, seq, now, sqlite3.Binary(blob)),
                )
            else:
                seq = int(row['seq'])
                self._execute(
                    'UPDATE docs SET updated_at=?, blob=? WHERE kind=? AND id=?',
                    (now, sqlite3.Binary(blob), kind, doc_id),
                )
            return {'seq': seq, 'updatedAt': now}

    def get(self, kind: str, doc_id: str) -> dict[str, Any] | None:
        row = self._execute('SELECT blob FROM docs WHERE kind=? AND id=?', (kind, doc_id)).fetchone()
        if row is None:
            return None
        return self._dec(row['blob'])

    def exists(self, kind: str, doc_id: str) -> bool:
        row = self._execute('SELECT 1 AS x FROM docs WHERE kind=? AND id=?', (kind, doc_id)).fetchone()
        return row is not None

    def delete(self, kind: str, doc_id: str) -> bool:
        with self._lock:
            cur = self._execute('DELETE FROM docs WHERE kind=? AND id=?', (kind, doc_id))
            return bool(cur.rowcount)

    def list(self, kind: str) -> list[dict[str, Any]]:
        """按首次写入顺序返回某类的全部文档（不含内部 seq）。"""
        rows = self._execute('SELECT blob FROM docs WHERE kind=? ORDER BY seq ASC, id ASC', (kind,)).fetchall()
        return [self._dec(row['blob']) for row in rows]

    def count(self, kind: str | None = None) -> int:
        if kind is None:
            row = self._execute('SELECT COUNT(*) AS n FROM docs').fetchone()
        else:
            row = self._execute('SELECT COUNT(*) AS n FROM docs WHERE kind=?', (kind,)).fetchone()
        return int(row['n'])

    def kinds(self) -> list[str]:
        rows = self._execute('SELECT DISTINCT kind FROM docs ORDER BY kind').fetchall()
        return [str(row['kind']) for row in rows]

    def stats(self) -> dict[str, Any]:
        return {
            'role': self.role,
            'schemaVersion': self.schema_version,
            'counts': {kind: self.count(kind) for kind in self.kinds()},
            'database': self.db_name,
        }

    # ------------------------------------------------------------------
    # 身份守卫
    # ------------------------------------------------------------------
    def require_role(self, role: str, *, message: str | None = None) -> None:
        if self.role != role:
            raise Round2Forbidden(message)

    def belongs_to(self, doc: dict[str, Any]) -> bool:
        """文档若带显式 owner 字段，必须与本库身份一致（纵深防御）。"""
        owner = doc.get('owner')
        if owner is None:
            return True
        if isinstance(owner, dict):
            return owner.get('username') == self.username and owner.get('role', self.role) == self.role
        return False
