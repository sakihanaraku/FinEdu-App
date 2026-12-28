"""FinEdu Studio 后端存储：学习空间（学生会话/教师备课）与整理本。

- 会话库 ``studio/<role>/sessions.sqlite3`` 与整理本库 ``studio/<role>/notebook.sqlite3`` 相互独立；
- 所有用户可见字段（含正文、引用、上下文、建议、识别字段、标签、笔记、来源快照）在写入
  BLOB 前直接经 Windows DPAPI 封装，entropy 绑定 域 + 角色 + 用户名 + 账户盐；SQLite/WAL
  中不存在明文；换角色/账户/盐无法解开；
- 图片资产各自独立封装为一个 DPAPI 文件（``assets/<id>.dpapi``）。
"""
from __future__ import annotations

import base64
import binascii
import hashlib
import hmac
import json
import os
import re
import sqlite3
import threading
import uuid
from contextlib import contextmanager
from pathlib import Path
from typing import Any, Callable, Iterator

from . import vault
from .memory import MEMORY_POLICY
from .study import STUDY_POLICY
from .workspace import GRADE_NOTE
from .studio_core import (
    ACTION_LABELS,
    ACTION_MODES,
    ALLOWED_IMAGE_MIMES,
    BUILTIN_TAGS,
    DEFAULT_MASTERY,
    DEFAULT_PAGE_SIZE,
    FORBIDDEN_NOTEBOOK_MESSAGE,
    INTERRUPTED_MESSAGE,
    MASTERY_LABELS,
    MASTERY_LEVELS,
    MASTERY_SORT_ORDER,
    MAX_DIALOGUE_TURNS,
    MAX_FIELD,
    MAX_HISTORY_CHARS,
    MAX_IMAGE_BYTES,
    MAX_NOTE,
    MAX_PAGE_SIZE,
    MAX_PROMPT,
    MAX_QUOTE,
    MAX_REFERENCE_CHARS,
    MAX_TAGS,
    MAX_TARGET_RESULT_CHARS,
    MAX_TITLE,
    ROLE_ACTIONS,
    ROLE_STUDENT,
    ROLE_TEACHER,
    ROLES,
    TEACHER_ONE_SHOT,
    UNREADABLE_MESSAGE,
    UNAVAILABLE_MESSAGE,
    VALIDATION_MESSAGE,
    StudioConflict,
    StudioError,
    StudioForbidden,
    StudioInvalid,
    StudioNotFound,
    StudioUnavailable,
    blocks_image_ids,
    blocks_plain_text,
    clean_asset_name,
    clean_multiline,
    clean_single,
    content_signature,
    default_meta,
    normalize_blocks,
    normalize_context,
    normalize_image_id,
    normalize_tag_name,
    parse_pagination,
    scan_hidden_protocols,
    stamp,
    utc_now,
    validate_meta_full,
    validate_subagent,
)
from .suggestion import SUGGESTION_POLICY, _valid_suggestion

NOT_FOUND_MESSAGE = '内容不存在或已删除。'
DUPLICATE_TAG_MESSAGE = '标签名不可重复。'
TARGET_CONFLICT_MESSAGE = '同一课题有多个结果，请指定要追问的结果。'
TURN_FINISHED_MESSAGE = '该轮次已结束，无法继续生成。'
ASSET_IN_USE_MESSAGE = '图片正被整理本条目引用，无法删除。'
DEFAULT_FAILED_MESSAGE = '生成失败，请稍后重试。'
DEFAULT_CANCELLED_MESSAGE = '已取消生成。'
DUPLICATE_NOTE_MESSAGE = '整理本中已有相同内容。'
IMPORT_INVALID_MESSAGE = '导入内容无效。'
ATTACHMENT_LIMIT_MESSAGE = '附件数量或内容无效。'
MAX_TURN_ATTACHMENTS = 4
MAX_TURN_ATTACHMENT_BYTES = 64 * 1024 * 1024
IMPORT_MAX_ANSWER = 100_000

ENTROPY_DOMAIN = b'FinEduApp/studio/v2'
ASSET_MAGIC = b'FINEDU-STUDIO-ASSET-v1\x00'
SESSIONS_FILE_NAME = 'sessions.sqlite3'
NOTEBOOK_FILE_NAME = 'notebook.sqlite3'
ASSETS_DIR_NAME = 'assets'

_SQLITE_ERRORS = (sqlite3.Error, OSError, ValueError, TypeError, KeyError, IndexError, UnicodeError)

_SESSIONS_SCHEMA = """
CREATE TABLE IF NOT EXISTS sessions (
    id TEXT PRIMARY KEY,
    title BLOB,
    title_manual INTEGER NOT NULL DEFAULT 0,
    auto_title_done INTEGER NOT NULL DEFAULT 0,
    subject BLOB,
    subject_manual INTEGER NOT NULL DEFAULT 0,
    stage BLOB,
    stage_manual INTEGER NOT NULL DEFAULT 0,
    topic BLOB,
    topic_manual INTEGER NOT NULL DEFAULT 0,
    first_meta_done INTEGER NOT NULL DEFAULT 0,
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS turns (
    id TEXT PRIMARY KEY,
    session_id TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
    ordinal INTEGER NOT NULL,
    action TEXT NOT NULL,
    state TEXT NOT NULL,
    is_follow_up INTEGER NOT NULL DEFAULT 0,
    target_turn_id TEXT,
    prompt BLOB NOT NULL,
    quote BLOB,
    context BLOB,
    error BLOB,
    created_at TEXT NOT NULL,
    completed_at TEXT,
    UNIQUE (session_id, ordinal)
);
CREATE INDEX IF NOT EXISTS idx_turns_session ON turns(session_id, ordinal);
CREATE TABLE IF NOT EXISTS messages (
    id TEXT PRIMARY KEY,
    turn_id TEXT NOT NULL REFERENCES turns(id) ON DELETE CASCADE,
    session_id TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
    ordinal INTEGER NOT NULL,
    role TEXT NOT NULL,
    action TEXT NOT NULL,
    content BLOB NOT NULL,
    quote BLOB,
    context_sources BLOB,
    suggestion BLOB,
    subagent BLOB,
    created_at TEXT NOT NULL,
    UNIQUE (session_id, ordinal)
);
CREATE INDEX IF NOT EXISTS idx_messages_session ON messages(session_id, ordinal);
CREATE INDEX IF NOT EXISTS idx_messages_turn ON messages(turn_id);
CREATE TABLE IF NOT EXISTS turn_attachments (
    turn_id TEXT NOT NULL REFERENCES turns(id) ON DELETE CASCADE,
    position INTEGER NOT NULL,
    attachment_id TEXT NOT NULL DEFAULT '',
    name BLOB NOT NULL,
    kind TEXT NOT NULL,
    size INTEGER NOT NULL,
    media_type TEXT NOT NULL DEFAULT '',
    PRIMARY KEY (turn_id, position)
);
CREATE INDEX IF NOT EXISTS idx_turn_attachments_turn ON turn_attachments(turn_id);
-- 1B 回收站软删除标记：仅记录「哪个稳定 ID 被移入回收站」，内容仍留在原表，恢复即撤销标记。
CREATE TABLE IF NOT EXISTS studio_trash (
    kind TEXT NOT NULL,
    target_id TEXT NOT NULL,
    trash_id TEXT,
    trashed_at TEXT NOT NULL,
    PRIMARY KEY (kind, target_id)
);
"""

_NOTEBOOK_SCHEMA = """
CREATE TABLE IF NOT EXISTS tags (
    id TEXT PRIMARY KEY,
    name BLOB NOT NULL,
    name_key TEXT NOT NULL UNIQUE,
    builtin INTEGER NOT NULL DEFAULT 0,
    created_at TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS entries (
    id TEXT PRIMARY KEY,
    blocks BLOB NOT NULL,
    note BLOB NOT NULL,
    subject BLOB NOT NULL,
    topic BLOB NOT NULL,
    mastery TEXT NOT NULL,
    source BLOB,
    source_cleared INTEGER NOT NULL DEFAULT 0,
    content_sig TEXT NOT NULL,
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS entry_tags (
    entry_id TEXT NOT NULL REFERENCES entries(id) ON DELETE CASCADE,
    tag_id TEXT NOT NULL REFERENCES tags(id) ON DELETE CASCADE,
    PRIMARY KEY (entry_id, tag_id)
);
CREATE INDEX IF NOT EXISTS idx_entry_tags_tag ON entry_tags(tag_id);
CREATE TABLE IF NOT EXISTS assets (
    id TEXT PRIMARY KEY,
    name BLOB NOT NULL,
    mime TEXT NOT NULL,
    size INTEGER NOT NULL,
    created_at TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS meta (
    key TEXT PRIMARY KEY,
    value BLOB NOT NULL
);
-- 1B 回收站软删除标记（整理本条目）；软删除期间条目/标签/图片引用原样保留。
CREATE TABLE IF NOT EXISTS studio_trash (
    kind TEXT NOT NULL,
    target_id TEXT NOT NULL,
    trash_id TEXT,
    trashed_at TEXT NOT NULL,
    PRIMARY KEY (kind, target_id)
);
"""

# 各角色/动作独立系统提示：不复用旧学习档案/记忆/教练自动注入逻辑。
_STUDIO_SYSTEMS: dict[tuple[str, str], str] = {
    (ROLE_STUDENT, 'coach'): (
        '你是 FinEdu 学习空间中的学生学习教练。请面向学生本人，用启发式、循序渐进的提问与讲解，'
        '帮助其理解当前问题、发现思路并形成自己的结论；不要直接堆砌答案，也不要编造学生未提供的学习档案。'
        '仅围绕系统按当前学生任务自动筛选的必要摘要（如有）与当前问题作答；未提供的档案、记忆或学习内容不要假设或编造。'
    ),
    (ROLE_STUDENT, 'practice'): (
        '你是 FinEdu 学习空间中的学生练习生成助手。请面向学生本人，根据当前问题与系统按当前学生任务自动筛选的必要摘要（如有），'
        '生成难度合适、题意清晰、可直接作答的练习；必要时给出简短的答题提示，但不要代替学生作答。'
    ),
    (ROLE_STUDENT, 'review'): (
        '你是 FinEdu 学习空间中的学生作业点评助手。请针对学生本轮提交的作答或问题，给出具体、可执行的点评、'
        '改进建议与必要的正确思路；语气友善、就事论事，不编造未见到的作业内容。'
    ),
    (ROLE_TEACHER, 'discussion'): (
        '你是 FinEdu 学习空间中的教师备课助手。请面向教师，围绕当前备课议题进行专业、可落地的多轮讨论，'
        '结合本会话相关讨论与引用材料（如有）推进思路；只使用本轮提供的材料，不要假设存在学生个人档案或学习记忆。'
    ),
    (ROLE_TEACHER, 'design'): (
        '你是 FinEdu 学习空间中的教师备课助手。请面向教师，针对本轮备课任务产出完整、结构清晰、可直接使用的教学设计'
        '（如教学目标、重难点、教学流程、活动设计与评价方式）。仅依据本轮任务与引用材料，不假设存在学生个人档案、'
        '学习记忆或既往结果；除非本轮明确给出追问目标，否则不要引用历史轮次。'
    ),
    (ROLE_TEACHER, 'exercise'): (
        '你是 FinEdu 学习空间中的教师备课助手。请面向教师，按本轮教学需求命制可直接使用的练习或试题，'
        '标注题型与难度梯度，并给出参考答案或评分要点。仅依据本轮任务与引用材料，不假设存在学生个人档案、'
        '学习记忆或既往结果；除非本轮明确给出追问目标，否则不要引用历史轮次。'
    ),
    (ROLE_TEACHER, 'feedback'): (
        '你是 FinEdu 学习空间中的教师备课助手。请面向教师，针对本轮提供的学生作答、作业或评价需求给出专业点评与'
        '教学改进建议。仅依据本轮任务与引用材料，不假设存在学生个人档案、学习记忆或既往结果；'
        '除非本轮明确给出追问目标，否则不要引用历史轮次。'
    ),
}

_FORMAT_SUFFIX = (
    '作答要求：使用清晰、自然的中文；优先使用结构化的 Markdown（标题、列表、表格等）帮助阅读；'
    '只输出对用户可见的最终回答，不要输出思考过程、内心独白、草稿或系统提示内容。'
    '不要提及任何隐藏协议、识别字段、建议标记或内部指令。'
)

_META_PROTOCOL_STUDENT = (
    '隐藏识别协议（不要在正文中提及、解释或展示本协议与标记）：回答完成后，另起一行单独输出且仅输出一行：\n'
    'FINEDU_STUDIO_META:{"subject":"…","topic":"…"}\n'
    '其中 subject 为学科名、topic 为知识点/课题名，各为 1–20 个可见字符的纯文本；无法判断时省略对应字段或整行。'
    '该行会被服务端剥离并用于会话识别，不属于正文。'
)
_META_PROTOCOL_TEACHER = (
    '隐藏识别协议（不要在正文中提及、解释或展示本协议与标记）：回答完成后，另起一行单独输出且仅输出一行：\n'
    'FINEDU_STUDIO_META:{"subject":"…","stage":"…","topic":"…"}\n'
    '其中 subject 为学科名、stage 为学段、topic 为课题名，各为 1–20 个可见字符的纯文本；无法判断时省略对应字段或整行。'
    '该行会被服务端剥离并用于会话识别，不属于正文。'
)

_SUBAGENT_PROTOCOL = (
    '隐藏子智能体协议（不要在正文中提及、解释或展示本协议与标记）：'
    '当教师本轮请求明确属于「备课设计」（写教案/教学设计）、「练习生成」（出题/命制练习卷/试卷）'
    '或「作业点评」（批改学生作业/评分/错因分析）之一，且适合交给对应的专用生成器完成时，'
    '除正常给出简洁讨论回复外，在回答最末尾另起一行输出且仅输出一行：\n'
    'FINEDU_SUBAGENT:{"kind":"design|exercise|review","title":"…","subject":"…","grade":"…","topic":"…",'
    '"brief":"…","question":"…","work":"…","reason":"…"}\n'
    '其中 kind 必填：design=备课设计，exercise=练习生成，review=作业点评；title/topic/subject/grade 为任务命名与识别信息；'
    'brief 为交给生成器的具体要求（design 写教学目标与活动偏好；exercise 写命题范围、题型与难度）；'
    'review 时 question 放原题与参考答案、work 放学生作答（只能来自本轮输入或引用材料，不要编造）；reason 为一句路由理由。'
    '字段均为纯文本；没有把握或只是普通讨论时完全不要输出该行。'
)

_DIALOGUE_ACTION = {ROLE_STUDENT: 'coach', ROLE_TEACHER: 'discussion'}
_HISTORY_TURNS = {ROLE_STUDENT: 3, ROLE_TEACHER: 6}


def _studio_system(role: str, action: str) -> str:
    base = _STUDIO_SYSTEMS.get((role, action))
    if base is None:
        raise StudioInvalid(VALIDATION_MESSAGE)
    parts = [base, _FORMAT_SUFFIX, _META_PROTOCOL_TEACHER if role == ROLE_TEACHER else _META_PROTOCOL_STUDENT,
             SUGGESTION_POLICY]
    if role == ROLE_TEACHER and action == 'discussion':
        parts.append(_SUBAGENT_PROTOCOL)
    if role == ROLE_STUDENT:
        if action == 'coach':
            parts.append(STUDY_POLICY)
        elif action == 'practice':
            parts.append(MEMORY_POLICY)
        elif action == 'review':
            parts.append(GRADE_NOTE)
    return '\n\n'.join(parts)


def _compose_title(role: str, fields: dict[str, str]) -> str:
    if role == ROLE_TEACHER:
        return f"{fields.get('subject') or '未分类'} · {fields.get('stage') or '未设置'} · {fields.get('topic') or '未命名课题'}"
    return f"{fields.get('subject') or '综合'} · {fields.get('topic') or '未分类'}"


def _truncate(text: str, limit: int, note: str = '\n…（内容过长已截断）') -> str:
    if limit <= 0:
        return ''
    if len(text) <= limit:
        return text
    if limit <= len(note):
        return text[:limit]
    return text[: limit - len(note)] + note


def _body(raw: Any) -> dict[str, Any]:
    if raw is None:
        return {}
    if not isinstance(raw, dict):
        raise StudioInvalid(VALIDATION_MESSAGE)
    return raw


def _clean_text_field(value: Any, *, max_length: int) -> str | None:
    """None/空串/纯空白 → None；非字符串或超长 → 422。"""
    if value is None:
        return None
    if not isinstance(value, str):
        raise StudioInvalid(VALIDATION_MESSAGE)
    text = clean_single(value, max_length=max_length)
    return text or None


def _as_bytes(value: Any, *, name: str) -> bytes:
    if isinstance(value, (bytes, bytearray, memoryview)):
        data = bytes(value)
        if data:
            return data
    elif isinstance(value, str):
        data = value.encode('utf-8')
        if data:
            return data
    raise ValueError(f'{name} invalid')


_ATTACHMENT_ID_RE = re.compile(r'[A-Za-z0-9_-]{8,64}')


def _normalize_attachment_meta(raw: Any) -> list[dict[str, Any]]:
    """校验来自附件存储（已校验归属）的元数据；只保留 id/name/kind/size/mediaType。"""
    if raw is None:
        return []
    if not isinstance(raw, (list, tuple)):
        raise StudioInvalid(ATTACHMENT_LIMIT_MESSAGE)
    items = list(raw)
    if len(items) > MAX_TURN_ATTACHMENTS:
        raise StudioInvalid(ATTACHMENT_LIMIT_MESSAGE)
    out: list[dict[str, Any]] = []
    seen: set[str] = set()
    for item in items:
        if not isinstance(item, dict):
            raise StudioInvalid(ATTACHMENT_LIMIT_MESSAGE)
        attachment_id = item.get('id')
        if not isinstance(attachment_id, str) or not _ATTACHMENT_ID_RE.fullmatch(attachment_id):
            raise StudioInvalid(ATTACHMENT_LIMIT_MESSAGE)
        if attachment_id in seen:
            raise StudioInvalid(ATTACHMENT_LIMIT_MESSAGE)
        seen.add(attachment_id)
        try:
            name = clean_asset_name(item.get('name'), required=True)
        except StudioInvalid:
            raise StudioInvalid(ATTACHMENT_LIMIT_MESSAGE) from None
        kind = item.get('kind')
        if kind not in ('image', 'file'):
            raise StudioInvalid(ATTACHMENT_LIMIT_MESSAGE)
        size = item.get('size')
        if type(size) is not int or not 0 <= size <= MAX_TURN_ATTACHMENT_BYTES:
            raise StudioInvalid(ATTACHMENT_LIMIT_MESSAGE)
        media_type = item.get('mediaType', '')
        if not isinstance(media_type, str) or len(media_type) > 100:
            raise StudioInvalid(ATTACHMENT_LIMIT_MESSAGE)
        out.append({'id': attachment_id, 'name': name, 'kind': kind, 'size': size, 'media_type': media_type})
    return out


def _normalize_import_attachments(raw: Any) -> list[dict[str, Any]]:
    """导入轮次的附件只有名称/类型/大小（不存原图、不存正文）。"""
    if raw is None:
        return []
    if not isinstance(raw, list):
        raise StudioInvalid(ATTACHMENT_LIMIT_MESSAGE)
    if len(raw) > MAX_TURN_ATTACHMENTS:
        raise StudioInvalid(ATTACHMENT_LIMIT_MESSAGE)
    out: list[dict[str, Any]] = []
    for item in raw:
        if not isinstance(item, dict):
            raise StudioInvalid(ATTACHMENT_LIMIT_MESSAGE)
        try:
            name = clean_asset_name(item.get('name'), required=True)
        except StudioInvalid:
            raise StudioInvalid(ATTACHMENT_LIMIT_MESSAGE) from None
        kind = item.get('kind', 'file')
        if kind is None:
            kind = 'file'
        if kind not in ('image', 'file'):
            raise StudioInvalid(ATTACHMENT_LIMIT_MESSAGE)
        size = item.get('size', 0)
        if size is None:
            size = 0
        if type(size) is not int or not 0 <= size <= MAX_TURN_ATTACHMENT_BYTES:
            raise StudioInvalid(ATTACHMENT_LIMIT_MESSAGE)
        out.append({'name': name, 'kind': kind, 'size': size})
    return out


def _attachment_names_line(items: list[dict[str, Any]]) -> str:
    if not items:
        return ''
    parts = [f"{item['name']}（{'图片' if item['kind'] == 'image' else '文件'}）" for item in items]
    return '\n[附件：' + '、'.join(parts) + ']'


class _TurnBundle:
    __slots__ = ('turn', 'user', 'assistant')

    def __init__(self, turn: sqlite3.Row, user: sqlite3.Row | None, assistant: sqlite3.Row | None):
        self.turn = turn
        self.user = user
        self.assistant = assistant


class StudioStore:
    """单个账户角色（学生或教师）的 Studio 存储；线程安全，所有内容加密落盘。"""

    def __init__(self, root: Path | str, *, username: str, salt: bytes | str, role: str):
        if role not in ROLES:
            raise ValueError('invalid studio role')
        if not isinstance(username, str) or not username.strip():
            raise ValueError('invalid studio username')
        if not isinstance(root, (str, Path)) or not str(root).strip():
            raise ValueError('invalid studio root')
        self.role = role
        self.username = username
        self.root = Path(root)
        self.dir = self.root / 'studio' / role
        self.assets_dir = self.dir / ASSETS_DIR_NAME
        self.sessions_path = self.dir / SESSIONS_FILE_NAME
        self.notebook_path = self.dir / NOTEBOOK_FILE_NAME
        try:
            self._salt = _as_bytes(salt, name='salt')
        except ValueError:
            raise ValueError('invalid studio salt') from None
        self._entropy = ENTROPY_DOMAIN + b'|' + role.encode('ascii') + b'|' + username.encode('utf-8') + b'|' + self._salt
        self._lock = threading.RLock()
        self._schema_ready: set[str] = set()
        self._recovered = False
        self._seeded = False

    # ------------------------------------------------------------------
    # DPAPI 封装与数据库基础设施
    # ------------------------------------------------------------------
    def _seal(self, plaintext: bytes) -> bytes:
        try:
            return vault.dpapi(plaintext, decrypt=False, entropy=self._entropy)
        except StudioError:
            raise
        except Exception:
            raise StudioUnavailable(UNAVAILABLE_MESSAGE) from None

    def _open(self, blob: Any, *, unavailable: str = UNREADABLE_MESSAGE) -> bytes:
        if not isinstance(blob, (bytes, bytearray, memoryview)) or len(blob) == 0:
            raise StudioUnavailable(unavailable)
        try:
            return vault.dpapi(bytes(blob), decrypt=True, entropy=self._entropy)
        except StudioError:
            raise
        except Exception:
            raise StudioUnavailable(unavailable) from None

    def _enc(self, value: Any) -> bytes:
        payload = json.dumps(value, ensure_ascii=False, separators=(',', ':')).encode('utf-8')
        return self._seal(payload)

    def _enc_text(self, text: str) -> bytes:
        return self._seal(text.encode('utf-8'))

    def _tag_key(self, name: str) -> str:
        """标签唯一性键：只保存带账户 entropy 的 HMAC，不落标签明文。"""
        return hmac.new(self._entropy, b'tag\x00' + name.casefold().encode('utf-8'), hashlib.sha256).hexdigest()

    def _dec(self, blob: Any) -> Any:
        raw = self._open(blob)
        try:
            return json.loads(raw.decode('utf-8'))
        except Exception:
            raise StudioUnavailable(UNREADABLE_MESSAGE) from None

    def _dec_text(self, blob: Any) -> str:
        if blob is None:
            return ''
        raw = self._open(blob)
        try:
            return raw.decode('utf-8')
        except Exception:
            raise StudioUnavailable(UNREADABLE_MESSAGE) from None

    def _connect(self, path: Path, schema: str) -> sqlite3.Connection:
        try:
            conn = sqlite3.connect(str(path), timeout=10, isolation_level='', check_same_thread=False)
            conn.row_factory = sqlite3.Row
            conn.execute('PRAGMA foreign_keys=ON')
            conn.execute('PRAGMA busy_timeout=10000')
            conn.execute('PRAGMA journal_mode=WAL')
            conn.execute('PRAGMA synchronous=NORMAL')
            if path.name not in self._schema_ready:
                conn.executescript(schema)
                if path.name == SESSIONS_FILE_NAME:
                    columns = {row[1] for row in conn.execute('PRAGMA table_info(messages)').fetchall()}
                    if 'subagent' not in columns:
                        conn.execute('ALTER TABLE messages ADD COLUMN subagent BLOB')
                self._schema_ready.add(path.name)
            return conn
        except sqlite3.Error:
            raise StudioUnavailable(UNREADABLE_MESSAGE) from None

    def _db(self, kind: str) -> sqlite3.Connection:
        try:
            self.dir.mkdir(parents=True, exist_ok=True)
        except OSError:
            raise StudioUnavailable(UNREADABLE_MESSAGE) from None
        if kind == 'sessions':
            return self._connect(self.sessions_path, _SESSIONS_SCHEMA)
        return self._connect(self.notebook_path, _NOTEBOOK_SCHEMA)

    def _recover_interrupted(self, conn: sqlite3.Connection) -> None:
        if self._recovered:
            return
        try:
            rows = conn.execute("SELECT id, session_id FROM turns WHERE state IN ('queued','running')").fetchall()
        except sqlite3.Error:
            raise StudioUnavailable(UNREADABLE_MESSAGE) from None
        if rows:
            now = stamp()
            blob = self._enc_text(INTERRUPTED_MESSAGE)
            with conn:
                for row in rows:
                    conn.execute(
                        "UPDATE turns SET state='failed', error=?, completed_at=? WHERE id=? AND state IN ('queued','running')",
                        (blob, now, row['id']),
                    )
                    conn.execute('UPDATE sessions SET updated_at=? WHERE id=?', (now, row['session_id']))
        self._recovered = True

    def _ensure_seed(self, conn: sqlite3.Connection) -> None:
        if self._seeded:
            return
        try:
            row = conn.execute("SELECT value FROM meta WHERE key='tags_seeded'").fetchone()
        except sqlite3.Error:
            raise StudioUnavailable(UNREADABLE_MESSAGE) from None
        if row is None:
            now = stamp()
            with conn:
                for name in BUILTIN_TAGS:
                    conn.execute(
                        'INSERT OR IGNORE INTO tags(id, name, name_key, builtin, created_at) VALUES (?,?,?,?,?)',
                        (uuid.uuid4().hex, self._enc_text(name), self._tag_key(name), 1, now),
                    )
                conn.execute(
                    "INSERT OR IGNORE INTO meta(key, value) VALUES ('tags_seeded', ?)", (self._enc_text('1'),)
                )
        self._seeded = True

    @contextmanager
    def _tx(self, kind: str) -> Iterator[sqlite3.Connection]:
        with self._lock:
            conn = self._db(kind)
            try:
                if kind == 'sessions':
                    self._recover_interrupted(conn)
                else:
                    self._ensure_seed(conn)
                with conn:
                    yield conn
            except StudioError:
                try:
                    conn.rollback()
                except sqlite3.Error:
                    pass
                raise
            except _SQLITE_ERRORS:
                try:
                    conn.rollback()
                except sqlite3.Error:
                    pass
                raise StudioUnavailable(UNREADABLE_MESSAGE) from None
            finally:
                try:
                    conn.close()
                except sqlite3.Error:
                    pass

    # ------------------------------------------------------------------
    # 视图 helpers
    # ------------------------------------------------------------------
    def _session_row(self, conn: sqlite3.Connection, session_id: Any) -> sqlite3.Row:
        if not isinstance(session_id, str) or not session_id:
            raise StudioNotFound(NOT_FOUND_MESSAGE)
        row = conn.execute(
            "SELECT rowid AS seq, * FROM sessions WHERE id=? "
            "AND id NOT IN (SELECT target_id FROM studio_trash WHERE kind='session')",
            (session_id,),
        ).fetchone()
        if row is None:
            raise StudioNotFound(NOT_FOUND_MESSAGE)
        return row

    def _turn_row(self, conn: sqlite3.Connection, turn_id: Any) -> sqlite3.Row:
        if not isinstance(turn_id, str) or not turn_id:
            raise StudioNotFound(NOT_FOUND_MESSAGE)
        row = conn.execute(
            'SELECT t.* FROM turns t JOIN sessions s ON s.id=t.session_id WHERE t.id=? '
            "AND s.id NOT IN (SELECT target_id FROM studio_trash WHERE kind='session')",
            (turn_id,),
        ).fetchone()
        if row is None:
            raise StudioNotFound(NOT_FOUND_MESSAGE)
        return row

    def _session_effective(self, row: sqlite3.Row) -> dict[str, str]:
        defaults = default_meta(self.role)
        result: dict[str, str] = {}
        for key in ('subject', 'stage', 'topic'):
            if self.role == ROLE_STUDENT and key == 'stage':
                result[key] = ''
                continue
            raw = row[key]
            if raw is None:
                result[key] = defaults.get(key, '')
            else:
                value = self._dec_text(raw)
                result[key] = value if value else defaults.get(key, '')
        return result

    def _session_counts(self, conn: sqlite3.Connection, session_id: str) -> dict[str, Any]:
        turns = conn.execute('SELECT action FROM turns WHERE session_id=? ORDER BY ordinal ASC', (session_id,)).fetchall()
        message_count = conn.execute('SELECT COUNT(*) FROM messages WHERE session_id=?', (session_id,)).fetchone()[0]
        return {
            'turnCount': len(turns),
            'messageCount': int(message_count),
            'lastAction': turns[-1]['action'] if turns else None,
        }

    def _session_view(self, conn: sqlite3.Connection, row: sqlite3.Row, *,
                      counts: dict[str, Any] | None = None) -> dict[str, Any]:
        fields = self._session_effective(row)
        if row['title'] is not None:
            title = self._dec_text(row['title'])
        else:
            title = _compose_title(self.role, fields)
        sid = row['id']
        if counts is None:
            counts = self._session_counts(conn, sid)
        last_action = counts.get('lastAction')
        return {
            'id': sid,
            'title': title,
            'subject': fields['subject'],
            'stage': fields['stage'],
            'topic': fields['topic'],
            'kind': self.role,
            'createdAt': row['created_at'],
            'updatedAt': row['updated_at'],
            'turnCount': int(counts.get('turnCount') or 0),
            'messageCount': int(counts.get('messageCount') or 0),
            'lastAction': last_action,
            'lastActionLabel': ACTION_LABELS.get(last_action or '', '') or None,
        }

    def _message_view(self, row: sqlite3.Row, attachments: list[dict[str, Any]] | None = None) -> dict[str, Any]:
        view: dict[str, Any] = {
            'id': row['id'],
            'turnId': row['turn_id'],
            'sessionId': row['session_id'],
            'ordinal': int(row['ordinal']),
            'role': row['role'],
            'action': row['action'],
            'actionLabel': ACTION_LABELS.get(row['action'], row['action']),
            'content': self._dec_text(row['content']),
            'createdAt': row['created_at'],
        }
        if row['quote'] is not None:
            quote = self._dec_text(row['quote'])
            if quote:
                view['quote'] = quote
        if row['context_sources'] is not None:
            sources = self._dec(row['context_sources'])
            if isinstance(sources, list) and sources:
                view['contextSources'] = sources
        if row['suggestion'] is not None:
            suggestion = self._dec_text(row['suggestion'])
            if suggestion:
                view['suggestion'] = suggestion
        if row['subagent'] is not None:
            subagent = self._dec(row['subagent'])
            if isinstance(subagent, dict):
                view['subagent'] = subagent
        if row['role'] == 'user':
            view['attachments'] = [dict(item) for item in (attachments or [])]
        return view

    def _turn_bundle(self, conn: sqlite3.Connection, turn: sqlite3.Row) -> _TurnBundle:
        msgs = conn.execute('SELECT * FROM messages WHERE turn_id=? ORDER BY ordinal ASC', (turn['id'],)).fetchall()
        user = next((m for m in msgs if m['role'] == 'user'), None)
        assistant = next((m for m in msgs if m['role'] == 'assistant'), None)
        return _TurnBundle(turn, user, assistant)

    def _turn_attachments(self, conn: sqlite3.Connection, turn_id: str) -> list[dict[str, Any]]:
        """读取轮次附件名称；原图/正文从不进入 Studio 库，只剩名称/类型/大小。"""
        rows = conn.execute(
            'SELECT name, kind, size FROM turn_attachments WHERE turn_id=? ORDER BY position ASC', (turn_id,)
        ).fetchall()
        return [
            {'name': self._dec_text(row['name']), 'kind': row['kind'], 'size': int(row['size'])}
            for row in rows
        ]

    def _turn_view(self, conn: sqlite3.Connection, turn: sqlite3.Row) -> dict[str, Any]:
        bundle = self._turn_bundle(conn, turn)
        attachments = self._turn_attachments(conn, turn['id'])
        view: dict[str, Any] = {
            'id': turn['id'],
            'sessionId': turn['session_id'],
            'ordinal': int(turn['ordinal']),
            'action': turn['action'],
            'actionLabel': ACTION_LABELS.get(turn['action'], turn['action']),
            'state': turn['state'],
            'isFollowUp': bool(turn['is_follow_up']),
            'targetTurnId': turn['target_turn_id'],
            'createdAt': turn['created_at'],
            'userMessage': self._message_view(bundle.user, attachments) if bundle.user is not None else None,
            'assistantMessage': self._message_view(bundle.assistant) if bundle.assistant is not None else None,
            'attachments': attachments,
        }
        if turn['completed_at']:
            view['completedAt'] = turn['completed_at']
        if turn['error'] is not None:
            error = self._dec_text(turn['error'])
            if error:
                view['error'] = error
        return view

    # ------------------------------------------------------------------
    # 会话
    # ------------------------------------------------------------------
    def list_sessions(self, page: Any = None, page_size: Any = None, query: Any = None) -> dict[str, Any]:
        page_no, size = parse_pagination(page, page_size, default_size=DEFAULT_PAGE_SIZE, max_size=MAX_PAGE_SIZE)
        if query is None:
            needle = ''
        elif isinstance(query, str):
            needle = clean_single(query, max_length=100).casefold()
        else:
            raise StudioInvalid(VALIDATION_MESSAGE)
        with self._tx('sessions') as conn:
            visible = "id NOT IN (SELECT target_id FROM studio_trash WHERE kind='session')"
            total = int(conn.execute(f'SELECT COUNT(*) FROM sessions WHERE {visible}').fetchone()[0])
            if needle:
                matched = []
                for row in conn.execute(
                    f'SELECT rowid AS seq, * FROM sessions WHERE {visible} ORDER BY updated_at DESC, rowid DESC'
                ).fetchall():
                    view = self._session_view(conn, row, counts=self._session_counts(conn, row['id']))
                    haystack = '\n'.join([view['title'], view['subject'], view['stage'], view['topic']]).casefold()
                    if needle in haystack:
                        matched.append(view)
                total = len(matched)
                items = matched[(page_no - 1) * size: page_no * size]
                return {'role': self.role, 'items': items, 'page': page_no, 'pageSize': size,
                        'total': total, 'hasMore': page_no * size < total}
            rows = conn.execute(
                f'SELECT * FROM sessions WHERE {visible} ORDER BY updated_at DESC, rowid DESC LIMIT ? OFFSET ?',
                (size, (page_no - 1) * size),
            ).fetchall()
            items = [self._session_view(conn, row, counts=self._session_counts(conn, row['id'])) for row in rows]
        return {'role': self.role, 'items': items, 'page': page_no, 'pageSize': size,
                'total': total, 'hasMore': page_no * size < total}

    def create_session(self, raw: Any = None) -> dict[str, Any]:
        data = _body(raw)
        title = _clean_text_field(data.get('title'), max_length=MAX_TITLE)
        subject = _clean_text_field(data.get('subject'), max_length=MAX_FIELD)
        topic = _clean_text_field(data.get('topic'), max_length=MAX_FIELD)
        stage = _clean_text_field(data.get('stage'), max_length=MAX_FIELD) if self.role == ROLE_TEACHER else None
        defaults = default_meta(self.role)
        fields = {
            'subject': subject if subject is not None else defaults['subject'],
            'stage': (stage if stage is not None else defaults['stage']) if self.role == ROLE_TEACHER else '',
            'topic': topic if topic is not None else defaults['topic'],
        }
        any_manual = any(value is not None for value in (title, subject, stage, topic))
        now = stamp()
        sid = uuid.uuid4().hex
        if title is not None:
            title_stored: str | None = title
            auto_title_done = 1
        elif any_manual:
            title_stored = _compose_title(self.role, fields)
            auto_title_done = 1
        else:
            title_stored = None
            auto_title_done = 0
        with self._tx('sessions') as conn:
            conn.execute(
                'INSERT INTO sessions(id, title, title_manual, auto_title_done, subject, subject_manual, stage, stage_manual, '
                'topic, topic_manual, first_meta_done, created_at, updated_at) VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?)',
                (
                    sid,
                    self._enc_text(title_stored) if title_stored is not None else None,
                    1 if title is not None else 0,
                    auto_title_done,
                    self._enc_text(subject) if subject is not None else None,
                    1 if subject is not None else 0,
                    self._enc_text(stage) if stage is not None else None,
                    1 if stage is not None else 0,
                    self._enc_text(topic) if topic is not None else None,
                    1 if topic is not None else 0,
                    0,
                    now,
                    now,
                ),
            )
            row = self._session_row(conn, sid)
            view = self._session_view(conn, row)
        return {'session': view, 'turns': []}

    def get_session(self, session_id: Any) -> dict[str, Any]:
        with self._tx('sessions') as conn:
            row = self._session_row(conn, session_id)
            view = self._session_view(conn, row)
            total = int(conn.execute('SELECT COUNT(*) FROM turns WHERE session_id=?', (session_id,)).fetchone()[0])
            turns = conn.execute(
                'SELECT * FROM turns WHERE session_id=? ORDER BY ordinal DESC LIMIT ?', (session_id, MAX_DIALOGUE_TURNS)
            ).fetchall()
            turn_views = [self._turn_view(conn, t) for t in reversed(turns)]
        return {'session': view, 'turns': turn_views, 'turnTotal': total}

    def patch_session(self, session_id: Any, raw: Any = None) -> dict[str, Any]:
        data = _body(raw)
        with self._tx('sessions') as conn:
            row = self._session_row(conn, session_id)
            updates: dict[str, Any] = {}
            manual_updates: dict[str, int] = {}
            touched = False
            if 'title' in data:
                title = _clean_text_field(data.get('title'), max_length=MAX_TITLE)
                if title is None:
                    raise StudioInvalid(VALIDATION_MESSAGE)
                updates['title'] = title
                manual_updates['title_manual'] = 1
                touched = True
            for key in ('subject', 'topic', 'stage'):
                if key not in data:
                    continue
                if key == 'stage' and self.role == ROLE_STUDENT:
                    continue  # 不适用字段忽略
                value = _clean_text_field(data.get(key), max_length=MAX_FIELD)
                if value is None:
                    raise StudioInvalid(VALIDATION_MESSAGE)
                updates[key] = value
                manual_updates[f'{key}_manual'] = 1
                touched = True
            if not touched:
                return {'session': self._session_view(conn, row)}
            effective = self._session_effective(row)
            for key in ('subject', 'stage', 'topic'):
                if key in updates:
                    effective[key] = updates[key]
            sets = ['updated_at=?']
            params: list[Any] = [stamp()]
            for key, value in updates.items():
                sets.append(f'{key}=?')
                params.append(self._enc_text(value))
            for key, value in manual_updates.items():
                sets.append(f'{key}=?')
                params.append(value)
            if row['title'] is None and 'title' not in updates:
                sets.append('title=?')
                params.append(self._enc_text(_compose_title(self.role, effective)))
                sets.append('title_manual=?')
                params.append(manual_updates.get('title_manual', 0))
            sets.append('auto_title_done=1')
            params.append(session_id)
            conn.execute(f"UPDATE sessions SET {', '.join(sets)} WHERE id=?", params)
            row = self._session_row(conn, session_id)
            return {'session': self._session_view(conn, row)}

    def delete_session(self, session_id: Any) -> dict[str, Any]:
        with self._tx('sessions') as conn:
            self._session_row(conn, session_id)
            conn.execute('DELETE FROM sessions WHERE id=?', (session_id,))
        return {'deleted': True, 'id': session_id}

    # ---- 1B 回收站软删除：保留稳定 ID 与原表内容，移入=打标记，恢复=撤标记，彻底删除=物理删除 ----
    def legacy_state(self, kind: str, target_id: Any) -> dict[str, Any]:
        """查询旧库会话/整理本是否仍存在、是否处于回收站软删除状态。"""
        if kind not in ('session', 'notebook'):
            raise StudioInvalid(VALIDATION_MESSAGE)
        dbkind, table, tkind = ('sessions', 'sessions', 'session') if kind == 'session' else ('notebook', 'entries', 'entry')
        with self._tx(dbkind) as conn:
            exists = False
            if isinstance(target_id, str) and target_id:
                exists = conn.execute(f'SELECT 1 FROM {table} WHERE id=?', (target_id,)).fetchone() is not None
            row = conn.execute(
                'SELECT trash_id, trashed_at FROM studio_trash WHERE kind=? AND target_id=?', (tkind, str(target_id or ''))
            ).fetchone()
        return {'kind': kind, 'id': target_id, 'exists': exists, 'trashed': row is not None,
                'trashId': row['trash_id'] if row is not None else None,
                'trashedAt': row['trashed_at'] if row is not None else None}

    def trash_session(self, session_id: Any, *, trash_id: str | None = None) -> dict[str, Any]:
        """事务内软删除会话：仅写入 studio_trash 标记，会话/轮次/消息/附件原样保留。"""
        if not isinstance(session_id, str) or not session_id:
            raise StudioNotFound(NOT_FOUND_MESSAGE)
        with self._tx('sessions') as conn:
            raw = conn.execute('SELECT id FROM sessions WHERE id=?', (session_id,)).fetchone()
            if raw is None:
                raise StudioNotFound(NOT_FOUND_MESSAGE)
            existing = conn.execute(
                "SELECT trash_id FROM studio_trash WHERE kind='session' AND target_id=?", (session_id,)
            ).fetchone()
            if existing is not None:
                if trash_id is not None and existing['trash_id'] not in (None, trash_id):
                    raise StudioConflict('该会话已在回收站中。')
                return {'trashed': True, 'id': session_id, 'already': True}
            conn.execute(
                "INSERT INTO studio_trash(kind, target_id, trash_id, trashed_at) VALUES ('session',?,?,?)",
                (session_id, trash_id, stamp()),
            )
        return {'trashed': True, 'id': session_id, 'already': False}

    def restore_session(self, session_id: Any, *, trash_id: str | None = None) -> dict[str, Any]:
        """事务内从回收站恢复会话：撤销软删除标记，原 ID/轮次/消息/附件立即可继续编辑。"""
        if not isinstance(session_id, str) or not session_id:
            raise StudioNotFound(NOT_FOUND_MESSAGE)
        with self._tx('sessions') as conn:
            raw = conn.execute('SELECT id FROM sessions WHERE id=?', (session_id,)).fetchone()
            if raw is None:
                raise StudioNotFound('原会话记录不存在，无法恢复。')
            existing = conn.execute(
                "SELECT trash_id FROM studio_trash WHERE kind='session' AND target_id=?", (session_id,)
            ).fetchone()
            if existing is None:
                return {'restored': True, 'id': session_id, 'already': True}
            if trash_id is not None and existing['trash_id'] not in (None, trash_id):
                raise StudioConflict('回收站记录与原会话不匹配，未恢复。')
            conn.execute("DELETE FROM studio_trash WHERE kind='session' AND target_id=?", (session_id,))
        return {'restored': True, 'id': session_id, 'already': False}

    def purge_session(self, session_id: Any, *, trash_id: str | None = None) -> dict[str, Any]:
        """事务内物理删除回收站中的旧会话（级联轮次/消息/附件）；幂等，供到期清理重试。"""
        if not isinstance(session_id, str) or not session_id:
            raise StudioNotFound(NOT_FOUND_MESSAGE)
        with self._tx('sessions') as conn:
            existing = conn.execute(
                "SELECT trash_id FROM studio_trash WHERE kind='session' AND target_id=?", (session_id,)
            ).fetchone()
            raw = conn.execute('SELECT id FROM sessions WHERE id=?', (session_id,)).fetchone()
            if existing is None:
                if raw is None:
                    return {'purged': True, 'id': session_id, 'already': True}
                raise StudioConflict('该会话不在回收站中，拒绝彻底删除。')
            if trash_id is not None and existing['trash_id'] not in (None, trash_id):
                raise StudioConflict('回收站记录与原会话不匹配，未彻底删除。')
            if raw is not None:
                conn.execute('DELETE FROM sessions WHERE id=?', (session_id,))
            conn.execute("DELETE FROM studio_trash WHERE kind='session' AND target_id=?", (session_id,))
        return {'purged': True, 'id': session_id, 'already': raw is None}

    def purge_trash_batch(self, ops: Any) -> dict[str, Any]:
        """在旧库事务内批量彻底删除回收站条目（会话/整理本）：任一项失败整批回滚。

        用于第二轮到期清理：只有全部旧库删除成功才提交；失败时旧库内容保持原样，
        由调用方的第二轮事务回滚保证回收站条目可重试。
        """
        if not isinstance(ops, list):
            raise StudioInvalid(VALIDATION_MESSAGE)
        plan: dict[str, list[tuple[str, str | None]]] = {'session': [], 'notebook': []}
        seen: set[tuple[str, str]] = set()
        for op in ops:
            if not isinstance(op, dict):
                raise StudioInvalid(VALIDATION_MESSAGE)
            kind = op.get('kind')
            target = op.get('id')
            tid = op.get('trashId')
            if kind not in ('session', 'notebook') or not isinstance(target, str) or not target:
                raise StudioInvalid(VALIDATION_MESSAGE)
            if tid is not None and not isinstance(tid, str):
                raise StudioInvalid(VALIDATION_MESSAGE)
            key = (kind, target)
            if key in seen:
                continue
            seen.add(key)
            plan[kind].append((target, tid))
        if plan['notebook']:
            self._require_student()
        orphaned: list[str] = []
        with self._tx('sessions') as sconn:
            with self._tx('notebook') as nconn:
                for target, tid in plan['session']:
                    existing = sconn.execute(
                        "SELECT trash_id FROM studio_trash WHERE kind='session' AND target_id=?", (target,)
                    ).fetchone()
                    raw = sconn.execute('SELECT id FROM sessions WHERE id=?', (target,)).fetchone()
                    if existing is None:
                        if raw is not None:
                            raise StudioConflict('该会话不在回收站中，拒绝彻底删除。')
                        continue
                    if tid is not None and existing['trash_id'] not in (None, tid):
                        raise StudioConflict('回收站记录与原会话不匹配，未彻底删除。')
                    if raw is not None:
                        sconn.execute('DELETE FROM sessions WHERE id=?', (target,))
                    sconn.execute("DELETE FROM studio_trash WHERE kind='session' AND target_id=?", (target,))
                for target, tid in plan['notebook']:
                    existing = nconn.execute(
                        "SELECT trash_id FROM studio_trash WHERE kind='entry' AND target_id=?", (target,)
                    ).fetchone()
                    raw = nconn.execute('SELECT id FROM entries WHERE id=?', (target,)).fetchone()
                    if existing is None:
                        if raw is not None:
                            raise StudioConflict('该整理本记录不在回收站中，拒绝彻底删除。')
                        continue
                    if tid is not None and existing['trash_id'] not in (None, tid):
                        raise StudioConflict('回收站记录与原整理本记录不匹配，未彻底删除。')
                    if raw is not None:
                        nconn.execute('DELETE FROM entry_tags WHERE entry_id=?', (target,))
                        nconn.execute('DELETE FROM entries WHERE id=?', (target,))
                        orphaned.extend(self._cleanup_assets(nconn))
                    nconn.execute("DELETE FROM studio_trash WHERE kind='entry' AND target_id=?", (target,))
        for asset_id in orphaned:
            self._remove_asset_file(asset_id)
        return {'purged': [op.get('id') for op in ops if isinstance(op, dict)], 'orphanedAssets': orphaned}

    def session_turns(self, session_id: Any, page: Any = None, page_size: Any = None) -> dict[str, Any]:
        page_no, size = parse_pagination(page, page_size, default_size=20, max_size=MAX_PAGE_SIZE)
        with self._tx('sessions') as conn:
            self._session_row(conn, session_id)
            total = int(conn.execute('SELECT COUNT(*) FROM turns WHERE session_id=?', (session_id,)).fetchone()[0])
            offset = max(0, total - page_no * size)
            limit = max(0, min(size, total - (page_no - 1) * size))
            rows = conn.execute(
                'SELECT * FROM turns WHERE session_id=? ORDER BY ordinal ASC LIMIT ? OFFSET ?',
                (session_id, limit, offset),
            ).fetchall()
            items = [self._turn_view(conn, t) for t in rows]
        return {'items': items, 'page': page_no, 'pageSize': size, 'total': total, 'hasMore': page_no * size < total}

    # ------------------------------------------------------------------
    # 轮次
    # ------------------------------------------------------------------
    def _assistant_text(self, conn: sqlite3.Connection, turn: sqlite3.Row) -> str | None:
        if turn['state'] != 'completed':
            return None
        row = conn.execute(
            "SELECT content FROM messages WHERE turn_id=? AND role='assistant' ORDER BY ordinal ASC LIMIT 1",
            (turn['id'],),
        ).fetchone()
        if row is None:
            return None
        text = self._dec_text(row['content'])
        return text if text.strip() else None

    def _target_row(self, conn: sqlite3.Connection, session_id: str, target_id: Any) -> sqlite3.Row:
        if not isinstance(target_id, str) or not target_id.strip():
            raise StudioInvalid(VALIDATION_MESSAGE)
        tid = target_id.strip()
        row = conn.execute('SELECT * FROM turns WHERE id=? AND session_id=?', (tid, session_id)).fetchone()
        if row is None:
            raise StudioConflict('目标结果不存在或不属于当前会话，无法追问。')
        if self._assistant_text(conn, row) is None:
            raise StudioConflict('目标结果尚未完成或没有可见回答，无法追问。')
        return row

    def _resolve_target(self, conn: sqlite3.Connection, row: sqlite3.Row, action: str,
                        follow_up: bool, explicit: Any) -> str | None:
        session_id = row['id']
        explicit_id: str | None = None
        if explicit is not None:
            if not isinstance(explicit, str):
                raise StudioInvalid(VALIDATION_MESSAGE)
            explicit_id = explicit.strip() or None
        if not follow_up:
            if explicit_id is not None:
                return self._target_row(conn, session_id, explicit_id)['id']
            return None
        if explicit_id is not None:
            return self._target_row(conn, session_id, explicit_id)['id']
        completed = conn.execute(
            "SELECT * FROM turns WHERE session_id=? AND state='completed' ORDER BY ordinal ASC", (session_id,)
        ).fetchall()
        candidates: list[sqlite3.Row] = []
        for turn in completed:
            if self.role == ROLE_TEACHER and action in TEACHER_ONE_SHOT:
                if turn['action'] not in TEACHER_ONE_SHOT:
                    continue
            elif turn['action'] != action:
                continue
            if self._assistant_text(conn, turn) is not None:
                candidates.append(turn)
        if not candidates:
            raise StudioConflict('当前没有可追问的结果，请先生成结果。')
        if self.role == ROLE_TEACHER and action in TEACHER_ONE_SHOT:
            if len(candidates) > 1:
                raise StudioConflict(TARGET_CONFLICT_MESSAGE)
            return candidates[0]['id']
        return candidates[-1]['id']

    def start_turn(self, session_id: Any, raw: Any = None, *,
                   attachment_meta: Any = None) -> dict[str, Any]:
        data = _body(raw)
        action_raw = data.get('action')
        if not isinstance(action_raw, str) or action_raw not in ROLE_ACTIONS[self.role]:
            raise StudioInvalid(VALIDATION_MESSAGE)
        action = action_raw
        prompt_raw = data.get('prompt')
        if not isinstance(prompt_raw, str):
            raise StudioInvalid(VALIDATION_MESSAGE)
        prompt = clean_multiline(prompt_raw, max_length=MAX_PROMPT, allow_empty=False)
        quote_raw = data.get('quote')
        if quote_raw is None:
            quote: str | None = None
        elif not isinstance(quote_raw, str):
            raise StudioInvalid(VALIDATION_MESSAGE)
        else:
            quote = clean_multiline(quote_raw, max_length=MAX_QUOTE) or None
        context = normalize_context(data.get('context'), self.role, action)
        attachments = _normalize_attachment_meta(attachment_meta)
        follow_raw = data.get('followUp', False)
        if not isinstance(follow_raw, bool):
            raise StudioInvalid(VALIDATION_MESSAGE)
        target_raw = data.get('targetTurnId')
        if target_raw is not None and not isinstance(target_raw, str):
            raise StudioInvalid(VALIDATION_MESSAGE)
        now = stamp()
        with self._tx('sessions') as conn:
            srow = self._session_row(conn, session_id)
            target_id = self._resolve_target(conn, srow, action, follow_raw, target_raw)
            ordinal = int(conn.execute(
                'SELECT COALESCE(MAX(ordinal),0)+1 FROM turns WHERE session_id=?', (session_id,)
            ).fetchone()[0])
            turn_id = uuid.uuid4().hex
            user_msg_id = uuid.uuid4().hex
            conn.execute(
                'INSERT INTO turns(id, session_id, ordinal, action, state, is_follow_up, target_turn_id, prompt, quote, context, '
                'error, created_at, completed_at) VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?)',
                (
                    turn_id, session_id, ordinal, action, 'queued', 1 if follow_raw else 0, target_id,
                    self._enc_text(prompt),
                    self._enc_text(quote) if quote is not None else None,
                    self._enc(context) if context else None,
                    None, now, None,
                ),
            )
            sources_view = [{'kind': item['kind'], 'label': item['label']} for item in context]
            conn.execute(
                'INSERT INTO messages(id, turn_id, session_id, ordinal, role, action, content, quote, context_sources, suggestion, created_at) '
                'VALUES (?,?,?,?,?,?,?,?,?,?,?)',
                (
                    user_msg_id, turn_id, session_id, ordinal * 2 - 1, 'user', action,
                    self._enc_text(prompt),
                    self._enc_text(quote) if quote is not None else None,
                    self._enc(sources_view) if sources_view else None,
                    None, now,
                ),
            )
            # 新建轮次时清除本会话先前所有建议（旧建议不再随历史保留）。
            conn.execute('UPDATE messages SET suggestion=NULL WHERE session_id=?', (session_id,))
            for position, item in enumerate(attachments):
                conn.execute(
                    'INSERT INTO turn_attachments(turn_id, position, attachment_id, name, kind, size, media_type) '
                    'VALUES (?,?,?,?,?,?,?)',
                    (turn_id, position, item['id'], self._enc_text(item['name']), item['kind'],
                     item['size'], item['media_type']),
                )
            conn.execute('UPDATE sessions SET updated_at=? WHERE id=?', (now, session_id))
            turn_view = self._turn_view(conn, self._turn_row(conn, turn_id))
            session_view = self._session_view(conn, self._session_row(conn, session_id))
        return {'turn': turn_view, 'session': session_view}

    def get_turn(self, turn_id: Any) -> dict[str, Any]:
        with self._tx('sessions') as conn:
            return {'turn': self._turn_view(conn, self._turn_row(conn, turn_id))}

    def get_turn_attachment_ids(self, turn_id: Any) -> list[str]:
        """仅供服务端校验 /jobs 提交的附件集合；不随轮次视图暴露。"""
        with self._tx('sessions') as conn:
            self._turn_row(conn, turn_id)
            rows = conn.execute(
                'SELECT attachment_id FROM turn_attachments WHERE turn_id=? ORDER BY position ASC', (str(turn_id),)
            ).fetchall()
            return [str(row['attachment_id']) for row in rows if row['attachment_id']]

    def fail_turn(self, turn_id: Any, raw: Any = None) -> dict[str, Any]:
        data = _body(raw)
        state = data.get('state', 'failed')
        if state not in ('failed', 'cancelled'):
            raise StudioInvalid(VALIDATION_MESSAGE)
        error_raw = data.get('error')
        if error_raw is None:
            error: str | None = None
        elif not isinstance(error_raw, str):
            raise StudioInvalid(VALIDATION_MESSAGE)
        else:
            error = clean_multiline(error_raw, max_length=200) or None
        if error is None:
            error = DEFAULT_CANCELLED_MESSAGE if state == 'cancelled' else DEFAULT_FAILED_MESSAGE
        with self._tx('sessions') as conn:
            row = self._turn_row(conn, turn_id)
            if row['state'] in ('queued', 'running'):
                now = stamp()
                conn.execute(
                    'UPDATE turns SET state=?, error=?, completed_at=? WHERE id=?', (state, self._enc_text(error), now, turn_id)
                )
                conn.execute('UPDATE sessions SET updated_at=? WHERE id=?', (now, row['session_id']))
                row = self._turn_row(conn, turn_id)
            return {'turn': self._turn_view(conn, row)}

    def complete_turn(self, turn_id: Any, *, answer: str, suggestion: str | None = None,
                      meta: dict[str, Any] | None = None,
                      subagent: dict[str, Any] | None = None) -> dict[str, Any]:
        """保存清洗后的助手回答、建议、子智能体指令与识别结果；仅 queued/running 可完成。"""
        if not isinstance(answer, str):
            raise StudioInvalid(VALIDATION_MESSAGE)
        clean_answer = answer.strip()
        valid_meta = meta if isinstance(meta, dict) else None
        with self._tx('sessions') as conn:
            row = self._turn_row(conn, turn_id)
            if row['state'] not in ('queued', 'running'):
                raise StudioConflict(TURN_FINISHED_MESSAGE)
            session_id = row['session_id']
            srow = self._session_row(conn, session_id)
            now = stamp()
            suggestion_value: str | None = None
            if isinstance(suggestion, str) and suggestion.strip():
                suggestion_value = _valid_suggestion({'text': suggestion})
            suggestion_blob = self._enc_text(suggestion_value) if suggestion_value is not None else None
            subagent_value = validate_subagent(subagent) if self.role == ROLE_TEACHER else None
            subagent_blob = self._enc(subagent_value) if subagent_value is not None else None
            existing = conn.execute(
                "SELECT id FROM messages WHERE turn_id=? AND role='assistant' LIMIT 1", (turn_id,)
            ).fetchone()
            if existing is None:
                conn.execute(
                    'INSERT INTO messages(id, turn_id, session_id, ordinal, role, action, content, quote, context_sources, suggestion, subagent, created_at) '
                    'VALUES (?,?,?,?,?,?,?,?,?,?,?,?)',
                    (
                        uuid.uuid4().hex, turn_id, session_id, int(row['ordinal']) * 2, 'assistant', row['action'],
                        self._enc_text(clean_answer), None, None, suggestion_blob, subagent_blob, now,
                    ),
                )
            else:
                conn.execute(
                    'UPDATE messages SET content=?, suggestion=?, subagent=?, created_at=? WHERE id=?',
                    (self._enc_text(clean_answer), suggestion_blob, subagent_blob, now, existing['id']),
                )
            conn.execute("UPDATE turns SET state='completed', error=NULL, completed_at=? WHERE id=?", (now, turn_id))
            self._apply_recognition(conn, srow, valid_meta)
            conn.execute('UPDATE sessions SET updated_at=? WHERE id=?', (now, session_id))
            return {'turn': self._turn_view(conn, self._turn_row(conn, turn_id))}

    # ------------------------------------------------------------------
    # 导入：旧路径/离线已完成的问答并入 Studio 历史（不调用模型，不写 learning.sqlite3）
    # ------------------------------------------------------------------
    def _parse_import(self, data: dict[str, Any]) -> dict[str, Any]:
        action = data.get('action')
        if not isinstance(action, str) or action not in ROLE_ACTIONS[self.role]:
            raise StudioInvalid(VALIDATION_MESSAGE)
        prompt_raw = data.get('prompt')
        if not isinstance(prompt_raw, str):
            raise StudioInvalid(VALIDATION_MESSAGE)
        prompt = clean_multiline(prompt_raw, max_length=MAX_PROMPT, allow_empty=False)
        quote_raw = data.get('quote')
        if quote_raw is None:
            quote: str | None = None
        elif not isinstance(quote_raw, str):
            raise StudioInvalid(VALIDATION_MESSAGE)
        else:
            quote = clean_multiline(quote_raw, max_length=MAX_QUOTE) or None
        answer_raw = data.get('answer')
        if not isinstance(answer_raw, str) or not answer_raw.strip():
            raise StudioInvalid(IMPORT_INVALID_MESSAGE)
        if len(answer_raw) > IMPORT_MAX_ANSWER:
            raise StudioInvalid(VALIDATION_MESSAGE)
        hidden = scan_hidden_protocols(answer_raw, role=self.role)
        clean_answer = (hidden['clean'] or '').strip()
        if not clean_answer:
            raise StudioInvalid(IMPORT_INVALID_MESSAGE)
        explicit_sug = data.get('suggestion')
        if explicit_sug is not None and not isinstance(explicit_sug, str):
            raise StudioInvalid(VALIDATION_MESSAGE)
        suggestion_value: str | None = hidden['suggestion']
        if isinstance(explicit_sug, str) and explicit_sug.strip():
            candidate = _valid_suggestion({'text': explicit_sug})
            if candidate is not None:
                suggestion_value = candidate
        explicit_meta = data.get('meta')
        meta = hidden['meta'] if hidden['meta'] else (explicit_meta if isinstance(explicit_meta, dict) else None)
        attachments = _normalize_import_attachments(data.get('attachments'))
        return {
            'action': action,
            'prompt': prompt,
            'quote': quote,
            'answer': clean_answer,
            'suggestion': suggestion_value,
            'meta': meta,
            'attachments': attachments,
        }

    def _run_import(self, session_id: Any, parsed: dict[str, Any]) -> dict[str, Any]:
        now = stamp()
        with self._tx('sessions') as conn:
            if session_id is None:
                sid = uuid.uuid4().hex
                conn.execute(
                    'INSERT INTO sessions(id, title, title_manual, auto_title_done, subject, subject_manual, '
                    'stage, stage_manual, topic, topic_manual, first_meta_done, created_at, updated_at) '
                    'VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?)',
                    (sid, None, 0, 0, None, 0, None, 0, None, 0, 0, now, now),
                )
                srow = self._session_row(conn, sid)
            else:
                srow = self._session_row(conn, session_id)
                sid = session_id
            ordinal = int(conn.execute(
                'SELECT COALESCE(MAX(ordinal),0)+1 FROM turns WHERE session_id=?', (sid,)
            ).fetchone()[0])
            turn_id = uuid.uuid4().hex
            action = parsed['action']
            conn.execute(
                'INSERT INTO turns(id, session_id, ordinal, action, state, is_follow_up, target_turn_id, prompt, quote, context, '
                'error, created_at, completed_at) VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?)',
                (turn_id, sid, ordinal, action, 'completed', 0, None, self._enc_text(parsed['prompt']),
                 self._enc_text(parsed['quote']) if parsed['quote'] is not None else None, None, None, now, now),
            )
            conn.execute(
                'INSERT INTO messages(id, turn_id, session_id, ordinal, role, action, content, quote, context_sources, suggestion, created_at) '
                'VALUES (?,?,?,?,?,?,?,?,?,?,?)',
                (uuid.uuid4().hex, turn_id, sid, ordinal * 2 - 1, 'user', action,
                 self._enc_text(parsed['prompt']),
                 self._enc_text(parsed['quote']) if parsed['quote'] is not None else None,
                 None, None, now),
            )
            # 导入的新轮次同样清除本会话先前建议；旧建议不再随历史保留。
            conn.execute('UPDATE messages SET suggestion=NULL WHERE session_id=?', (sid,))
            suggestion = parsed['suggestion']
            conn.execute(
                'INSERT INTO messages(id, turn_id, session_id, ordinal, role, action, content, quote, context_sources, suggestion, created_at) '
                'VALUES (?,?,?,?,?,?,?,?,?,?,?)',
                (uuid.uuid4().hex, turn_id, sid, ordinal * 2, 'assistant', action,
                 self._enc_text(parsed['answer']), None, None,
                 self._enc_text(suggestion) if suggestion is not None else None, now),
            )
            for position, item in enumerate(parsed['attachments']):
                conn.execute(
                    'INSERT INTO turn_attachments(turn_id, position, attachment_id, name, kind, size, media_type) '
                    'VALUES (?,?,?,?,?,?,?)',
                    (turn_id, position, '', self._enc_text(item['name']), item['kind'], item['size'], ''),
                )
            self._apply_recognition(conn, srow, parsed['meta'])
            conn.execute('UPDATE sessions SET updated_at=? WHERE id=?', (now, sid))
            return {
                'turn': self._turn_view(conn, self._turn_row(conn, turn_id)),
                'session': self._session_view(conn, self._session_row(conn, sid)),
            }

    def import_turn(self, session_id: Any, raw: Any = None) -> dict[str, Any]:
        """把旧路径/离线已完成的问答导入指定 Studio 会话，生成 completed 轮次。"""
        data = _body(raw)
        parsed = self._parse_import(data)
        if not isinstance(session_id, str):
            raise StudioInvalid(VALIDATION_MESSAGE)
        return self._run_import(session_id.strip(), parsed)

    def import_any(self, raw: Any = None) -> dict[str, Any]:
        """导入到 ``sessionId`` 指定的会话；缺失时自动新建会话并沿用自动标题规则。"""
        data = _body(raw)
        parsed = self._parse_import(data)
        sid = data.get('sessionId')
        if sid is None or sid == '':
            return self._run_import(None, parsed)
        if not isinstance(sid, str):
            raise StudioInvalid(VALIDATION_MESSAGE)
        return self._run_import(sid.strip(), parsed)

    def _apply_recognition(self, conn: sqlite3.Connection, srow: sqlite3.Row, meta: dict[str, Any] | None) -> None:
        """首轮自动命名 / 学生主科目更新 / 教师首次识别字段填入；手改字段以用户为准。"""
        recognized = validate_meta_full(meta, self.role) or {}
        fields: dict[str, str | None] = {
            'subject': self._dec_text(srow['subject']) if srow['subject'] is not None else None,
            'stage': self._dec_text(srow['stage']) if srow['stage'] is not None else None,
            'topic': self._dec_text(srow['topic']) if srow['topic'] is not None else None,
        }
        defaults = default_meta(self.role)
        effective = {key: (fields[key] if fields[key] is not None else defaults.get(key, '')) for key in ('subject', 'stage', 'topic')}
        if self.role == ROLE_STUDENT:
            effective['stage'] = ''
        manual = {key: bool(srow[f'{key}_manual']) for key in ('subject', 'stage', 'topic')}
        changed: dict[str, str] = {}
        first_meta_done = int(srow['first_meta_done'])
        auto_title_done = int(srow['auto_title_done'])
        title_update: str | None = None

        if self.role == ROLE_STUDENT:
            for key in ('subject', 'topic'):
                value = recognized.get(key)
                if not manual[key] and value and fields[key] != value:
                    effective[key] = value
                    fields[key] = value
                    changed[key] = value
            if not auto_title_done:
                title_update = _compose_title(self.role, effective)
                auto_title_done = 1
            first_meta_done = 1
        else:
            if first_meta_done == 0:
                for key in ('subject', 'stage', 'topic'):
                    value = recognized.get(key)
                    if not manual[key] and value and fields[key] != value:
                        effective[key] = value
                        fields[key] = value
                        changed[key] = value
                if not auto_title_done:
                    title_update = _compose_title(self.role, effective)
                    auto_title_done = 1
                first_meta_done = 1

        sets: list[str] = []
        params: list[Any] = []
        for key, value in changed.items():
            sets.append(f'{key}=?')
            params.append(self._enc_text(value))
        if title_update is not None:
            sets.append('title=?')
            params.append(self._enc_text(title_update))
        if int(srow['first_meta_done']) != first_meta_done:
            sets.append('first_meta_done=?')
            params.append(first_meta_done)
        if int(srow['auto_title_done']) != auto_title_done:
            sets.append('auto_title_done=?')
            params.append(auto_title_done)
        if sets:
            params.append(srow['id'])
            conn.execute(f"UPDATE sessions SET {', '.join(sets)} WHERE id=?", params)

    # ------------------------------------------------------------------
    # 生成计划
    # ------------------------------------------------------------------
    def claim_generation(self, session_id: Any, turn_id: Any) -> dict[str, Any]:
        """原子认领一个排队中的轮次（queued→running）并返回生成计划，防止重复提交 /jobs。"""
        with self._tx('sessions') as conn:
            self._session_row(conn, session_id)
            turn = self._turn_row(conn, turn_id)
            if turn['session_id'] != session_id:
                raise StudioNotFound(NOT_FOUND_MESSAGE)
            if turn['state'] == 'running':
                raise StudioConflict('该轮次正在生成，请勿重复提交。')
            if turn['state'] != 'queued':
                raise StudioConflict(TURN_FINISHED_MESSAGE)
            quote_raw = turn['quote']
            if quote_raw is not None and len(self._dec_text(quote_raw)) > MAX_QUOTE:
                # 先校验再转 running：旧数据里若已有超长引用，也绝不静默截断，且轮次仍保持 queued。
                raise StudioInvalid(f'引用文本超过 {MAX_QUOTE} 字上限，未截断；请缩短引用后重试。')
            conn.execute("UPDATE turns SET state='running' WHERE id=? AND state='queued'", (turn_id,))
        return self.plan_generation(session_id, turn_id)

    def plan_generation(self, session_id: Any, turn_id: Any) -> dict[str, Any]:
        with self._tx('sessions') as conn:
            srow = self._session_row(conn, session_id)
            trow = self._turn_row(conn, turn_id)
            if trow['session_id'] != session_id:
                raise StudioNotFound(NOT_FOUND_MESSAGE)
            if trow['state'] not in ('queued', 'running'):
                raise StudioConflict(TURN_FINISHED_MESSAGE)
            action = trow['action']
            if action not in ROLE_ACTIONS[self.role]:
                raise StudioInvalid(VALIDATION_MESSAGE)
            prompt = self._dec_text(trow['prompt'])
            quote = self._dec_text(trow['quote']) if trow['quote'] is not None else ''
            context = self._dec(trow['context']) if trow['context'] is not None else []
            if not isinstance(context, list):
                context = []
            history: list[dict[str, str]] = []
            history_chars = 0
            who = '学生' if self.role == ROLE_STUDENT else '教师'

            def _format_turn_pair(turn: sqlite3.Row, label_kind: str, *, prefix: str = '相关历史') -> list[tuple[str, str]]:
                bundle = self._turn_bundle(conn, turn)
                label = ACTION_LABELS.get(turn['action'], turn['action'])
                ordinal = int(turn['ordinal'])
                out: list[tuple[str, str]] = []
                if bundle.user is not None:
                    names = _attachment_names_line(self._turn_attachments(conn, turn['id']))
                    out.append(('user', f"【{prefix}｜来源：本会话第 {ordinal} 轮「{label}」的{who}提问（{label_kind}）】\n{self._dec_text(bundle.user['content'])}{names}"))
                if bundle.assistant is not None:
                    out.append(('assistant', f"【{prefix}｜来源：本会话第 {ordinal} 轮「{label}」的助手回答（{label_kind}）】\n{self._dec_text(bundle.assistant['content'])}"))
                return out

            target_turn: sqlite3.Row | None = None
            if trow['is_follow_up'] and trow['target_turn_id']:
                target_turn = conn.execute(
                    'SELECT * FROM turns WHERE id=? AND session_id=?', (trow['target_turn_id'], session_id)
                ).fetchone()

            if trow['is_follow_up'] and target_turn is not None:
                t_bundle = self._turn_bundle(conn, target_turn)
                answer_text = self._dec_text(t_bundle.assistant['content']) if t_bundle.assistant is not None else ''
                answer_text = _truncate(answer_text, MAX_TARGET_RESULT_CHARS)
                label = ACTION_LABELS.get(target_turn['action'], target_turn['action'])
                ordinal = int(target_turn['ordinal'])
                if t_bundle.user is not None:
                    history.append({
                        'role': 'user',
                        'content': f"【追问目标结果·原问题｜来源：本会话第 {ordinal} 轮「{label}」的{who}提问】\n"
                                   + _truncate(self._dec_text(t_bundle.user['content']), 2000)
                                   + _attachment_names_line(self._turn_attachments(conn, target_turn['id'])),
                    })
                history.append({
                    'role': 'assistant',
                    'content': f"【追问目标结果｜来源：本会话第 {ordinal} 轮「{label}」的助手回答；本轮追问仅以该结果为目标】\n{answer_text}",
                })
                prior = conn.execute(
                    "SELECT * FROM turns WHERE session_id=? AND is_follow_up=1 AND target_turn_id=? AND id<>? AND state='completed' "
                    "ORDER BY ordinal ASC", (session_id, target_turn['id'], turn_id),
                ).fetchall()
                prior_pairs: list[list[tuple[str, str]]] = []
                for pturn in prior:
                    if self._assistant_text(conn, pturn) is None:
                        continue
                    prior_pairs.append(_format_turn_pair(pturn, '针对该目标结果的先前追问', prefix='先前追问'))
                chosen: list[tuple[str, str]] = []
                used = 0
                for pair in reversed(prior_pairs):
                    pair_len = sum(len(c) for _, c in pair)
                    if used + pair_len > MAX_HISTORY_CHARS:
                        break
                    used += pair_len
                    chosen = pair + chosen
                history.extend({'role': r, 'content': c} for r, c in chosen)
                history_chars = used
            elif action == _DIALOGUE_ACTION[self.role]:
                limit = _HISTORY_TURNS[self.role]
                candidates = conn.execute(
                    "SELECT * FROM turns WHERE session_id=? AND action=? AND state='completed' AND id<>? ORDER BY ordinal DESC LIMIT ?",
                    (session_id, action, turn_id, limit),
                ).fetchall()
                pairs: list[tuple[sqlite3.Row, list[tuple[str, str]]]] = []
                used = 0
                for cand in candidates:
                    if self._assistant_text(conn, cand) is None:
                        continue
                    pair = _format_turn_pair(cand, '相关对话')
                    pair_len = sum(len(c) for _, c in pair)
                    if used + pair_len <= MAX_HISTORY_CHARS:
                        pairs.append((cand, pair))
                        used += pair_len
                    elif not pairs:
                        # 最新一轮超长：截断后仍保留
                        bundle = self._turn_bundle(conn, cand)
                        label = ACTION_LABELS.get(cand['action'], cand['action'])
                        ordinal = int(cand['ordinal'])
                        user_content = self._dec_text(bundle.user['content']) if bundle.user is not None else ''
                        user_content += _attachment_names_line(self._turn_attachments(conn, cand['id']))
                        answer = self._dec_text(bundle.assistant['content']) if bundle.assistant is not None else ''
                        room = MAX_HISTORY_CHARS - len(user_content) - 160
                        if room > 40:
                            truncated = [
                                ('user', f"【相关历史｜来源：本会话第 {ordinal} 轮「{label}」的{who}提问（相关对话）】\n{user_content}"),
                                ('assistant', f"【相关历史｜来源：本会话第 {ordinal} 轮「{label}」的助手回答（相关对话）】\n{_truncate(answer, room)}"),
                            ]
                            pairs.append((cand, truncated))
                            used += sum(len(c) for _, c in truncated)
                        break
                for _cand, pair in reversed(pairs):
                    history.extend({'role': r, 'content': c} for r, c in pair)
                history_chars = used

            parts: list[str] = []
            if self.role == ROLE_TEACHER:
                parts.append(f"【当前任务｜来源：本轮教师输入】\n{prompt}")
            else:
                parts.append(f"【当前问题｜来源：本轮学生提问】\n{prompt}")
            reference_budget = MAX_REFERENCE_CHARS
            if quote:
                if len(quote) > MAX_QUOTE:
                    # Never silently cut an explicit user quote. Start/import already reject an
                    # oversized quote, and claim_generation pre-checks before queued→running;
                    # this remains as defense in depth for direct plan_generation callers.
                    raise StudioInvalid(f'引用文本超过 {MAX_QUOTE} 字上限，未截断；请缩短引用后重试。')
                quote_text = quote
                parts.append(f"【引用文本｜来源：本轮提问中引用的文本（用户主动选择，共 1 项）】\n{quote_text}")
                reference_budget = max(0, reference_budget - len(quote_text))
            current_attachments = self._turn_attachments(conn, turn_id)
            if current_attachments:
                lines = [
                    f"- {item['name']}（{'图片' if item['kind'] == 'image' else '文件'}，{item['size']} 字节）"
                    for item in current_attachments
                ]
                parts.append('【本轮附件｜来源：本轮用户上传（此处仅列名称，原件随请求单独提供）】\n' + '\n'.join(lines))
            if context:
                if self.role == ROLE_STUDENT and action == 'coach':
                    header = '【参考材料｜来源：系统按当前学生任务自动筛选的必要摘要（学习档案摘要 profile），逐项标明来源】'
                    kind_label = '学习档案摘要'
                elif self.role == ROLE_STUDENT and action == 'practice':
                    header = '【参考材料｜来源：系统按当前学生任务自动筛选的必要摘要（学习记忆摘要 memory），逐项标明来源】'
                    kind_label = '学习记忆摘要'
                else:
                    header = '【参考材料｜来源：本轮提供的参考摘要，逐项标明来源】'
                    kind_label = '参考摘要'
                item_parts: list[str] = []
                for index, item in enumerate(context, start=1):
                    if not isinstance(item, dict) or reference_budget <= 80:
                        continue
                    excerpt = str(item.get('excerpt') or '')
                    label = str(item.get('label') or '').strip() or '未命名'
                    excerpt = _truncate(excerpt, min(len(excerpt), reference_budget))
                    reference_budget -= len(excerpt)
                    item_parts.append(f"- [{index}] 来源：{kind_label}（{label}）\n{excerpt}")
                if item_parts:
                    parts.append(header + '\n' + '\n'.join(item_parts))

            return {
                'system': _studio_system(self.role, action),
                'prompt': '\n\n'.join(parts),
                'history': history,
                'action': action,
                'actionLabel': ACTION_LABELS.get(action, action),
                'role': self.role,
                'sessionId': session_id,
                'turnId': turn_id,
            }

    # ------------------------------------------------------------------
    # 导出（仅可见正文与引用；不含建议/隐藏标记/思考）
    # ------------------------------------------------------------------
    def export_session(self, session_id: Any, include_results: bool = False) -> dict[str, Any]:
        if not isinstance(include_results, bool):
            raise StudioInvalid(VALIDATION_MESSAGE)
        with self._tx('sessions') as conn:
            srow = self._session_row(conn, session_id)
            session = self._session_view(conn, srow)
            rows = conn.execute(
                "SELECT * FROM turns WHERE session_id=? AND state='completed' ORDER BY ordinal ASC", (session_id,)
            ).fetchall()
            ordinals = {r['id']: int(r['ordinal']) for r in rows}
            action_by_id = {r['id']: r['action'] for r in rows}
            dialogue: list[dict[str, Any]] = []
            results: list[dict[str, Any]] = []
            dialogue_action = _DIALOGUE_ACTION[self.role]
            user_label = '学生' if self.role == ROLE_STUDENT else '教师'
            for turn in rows:
                bundle = self._turn_bundle(conn, turn)
                if bundle.assistant is None:
                    continue
                content = self._dec_text(bundle.assistant['content'])
                if not content.strip():
                    continue
                messages: list[dict[str, Any]] = []
                if bundle.user is not None:
                    user_view: dict[str, Any] = {
                        'role': 'user', 'roleLabel': user_label,
                        'content': self._dec_text(bundle.user['content']), 'at': bundle.user['created_at'],
                    }
                    if bundle.user['quote'] is not None:
                        q = self._dec_text(bundle.user['quote'])
                        if q:
                            user_view['quote'] = q
                    export_attachments = self._turn_attachments(conn, turn['id'])
                    if export_attachments:
                        user_view['attachments'] = export_attachments
                    messages.append(user_view)
                messages.append({'role': 'assistant', 'roleLabel': 'AI 助手', 'content': content, 'at': bundle.assistant['created_at']})
                target_id = turn['target_turn_id']
                export_turn: dict[str, Any] = {
                    'turnId': turn['id'],
                    'action': turn['action'],
                    'actionLabel': ACTION_LABELS.get(turn['action'], turn['action']),
                    'isFollowUp': bool(turn['is_follow_up']),
                    'targetTurnId': target_id if target_id in ordinals else None,
                    'at': turn['created_at'],
                    'messages': messages,
                }
                target_for_result = bool(
                    turn['is_follow_up'] and target_id and action_by_id.get(target_id) != dialogue_action
                )
                if turn['action'] == dialogue_action and not target_for_result:
                    dialogue.append(export_turn)
                elif include_results:
                    results.append(export_turn)
        return {
            'title': session['title'],
            'role': self.role,
            'exportedAt': stamp(utc_now()),
            'includeResults': include_results,
            'dialogue': dialogue,
            'results': results,
        }

    # ------------------------------------------------------------------
    # 整理本：标签
    # ------------------------------------------------------------------
    def _require_student(self) -> None:
        if self.role != ROLE_STUDENT:
            raise StudioForbidden(FORBIDDEN_NOTEBOOK_MESSAGE)

    def _tag_rows(self, conn: sqlite3.Connection) -> list[sqlite3.Row]:
        return conn.execute('SELECT rowid AS seq, * FROM tags ORDER BY builtin DESC, seq ASC').fetchall()

    def _tag_view(self, row: sqlite3.Row) -> dict[str, Any]:
        return {'id': row['id'], 'name': self._dec_text(row['name']), 'builtin': bool(row['builtin'])}

    def _tags_payload(self, conn: sqlite3.Connection) -> list[dict[str, Any]]:
        return [self._tag_view(row) for row in self._tag_rows(conn)]

    def list_tags(self) -> dict[str, Any]:
        self._require_student()
        with self._tx('notebook') as conn:
            return {'items': self._tags_payload(conn), 'builtin': list(BUILTIN_TAGS)}

    def create_tag(self, raw: Any = None) -> dict[str, Any]:
        self._require_student()
        data = _body(raw)
        name = normalize_tag_name(data.get('name'))
        key = self._tag_key(name)
        now = stamp()
        with self._tx('notebook') as conn:
            if conn.execute('SELECT id FROM tags WHERE name_key=?', (key,)).fetchone() is not None:
                raise StudioConflict(DUPLICATE_TAG_MESSAGE)
            if int(conn.execute('SELECT COUNT(*) FROM tags').fetchone()[0]) >= 200:
                raise StudioConflict('标签数量已达上限。')
            tag_id = uuid.uuid4().hex
            conn.execute(
                'INSERT INTO tags(id, name, name_key, builtin, created_at) VALUES (?,?,?,?,?)',
                (tag_id, self._enc_text(name), key, 0, now),
            )
            row = conn.execute('SELECT rowid AS seq, * FROM tags WHERE id=?', (tag_id,)).fetchone()
            return {'tag': self._tag_view(row)}

    def rename_tag(self, tag_id: Any, raw: Any = None) -> dict[str, Any]:
        self._require_student()
        data = _body(raw)
        name = normalize_tag_name(data.get('name'))
        key = self._tag_key(name)
        with self._tx('notebook') as conn:
            row = conn.execute('SELECT rowid AS seq, * FROM tags WHERE id=?', (tag_id,)).fetchone() if isinstance(tag_id, str) else None
            if row is None:
                raise StudioNotFound(NOT_FOUND_MESSAGE)
            clash = conn.execute('SELECT id FROM tags WHERE name_key=? AND id<>?', (key, tag_id)).fetchone()
            if clash is not None:
                raise StudioConflict(DUPLICATE_TAG_MESSAGE)
            conn.execute('UPDATE tags SET name=?, name_key=? WHERE id=?', (self._enc_text(name), key, tag_id))
            row = conn.execute('SELECT rowid AS seq, * FROM tags WHERE id=?', (tag_id,)).fetchone()
            return {'tag': self._tag_view(row)}

    def delete_tag(self, tag_id: Any) -> dict[str, Any]:
        self._require_student()
        with self._tx('notebook') as conn:
            row = conn.execute('SELECT id FROM tags WHERE id=?', (tag_id,)).fetchone() if isinstance(tag_id, str) else None
            if row is None:
                raise StudioNotFound(NOT_FOUND_MESSAGE)
            conn.execute('DELETE FROM entry_tags WHERE tag_id=?', (tag_id,))
            conn.execute('DELETE FROM tags WHERE id=?', (tag_id,))
        return {'deleted': True, 'id': tag_id}

    # ------------------------------------------------------------------
    # 整理本：条目
    # ------------------------------------------------------------------
    def _entry_tag_map(self, conn: sqlite3.Connection, tags: list[dict[str, Any]]) -> dict[str, list[dict[str, Any]]]:
        by_id = {tag['id']: tag for tag in tags}
        mapping: dict[str, list[dict[str, Any]]] = {}
        for pair in conn.execute('SELECT entry_id, tag_id FROM entry_tags').fetchall():
            tag = by_id.get(pair['tag_id'])
            if tag is not None:
                mapping.setdefault(pair['entry_id'], []).append(tag)
        return mapping

    def _source_state(self, source: Any, row: sqlite3.Row) -> str:
        if source is None:
            return 'cleared' if int(row['source_cleared']) else 'none'
        if not isinstance(source, dict):
            return 'invalid'
        sid = source.get('sessionId')
        tid = source.get('turnId')
        mid = source.get('messageId')
        if not all(isinstance(v, str) and v for v in (sid, tid, mid)):
            return 'invalid'
        try:
            with self._tx('sessions') as sconn:
                found = sconn.execute(
                    "SELECT 1 FROM messages m JOIN turns t ON t.id=m.turn_id JOIN sessions s ON s.id=t.session_id "
                    "WHERE m.id=? AND m.turn_id=? AND t.session_id=? AND m.role='assistant' "
                    "AND s.id NOT IN (SELECT target_id FROM studio_trash WHERE kind='session')", (mid, tid, sid)
                ).fetchone()
                return 'valid' if found is not None else 'invalid'
        except StudioError:
            return 'invalid'

    def _entry_view(self, conn: sqlite3.Connection, row: sqlite3.Row, *,
                    tags: list[dict[str, Any]], tag_map: dict[str, list[dict[str, Any]]]) -> dict[str, Any]:
        blocks = self._dec(row['blocks'])
        if not isinstance(blocks, list):
            raise StudioUnavailable(UNREADABLE_MESSAGE)
        source = self._dec(row['source']) if row['source'] is not None else None
        if source is not None and not isinstance(source, dict):
            raise StudioUnavailable(UNREADABLE_MESSAGE)
        mastery = row['mastery'] if row['mastery'] in MASTERY_LABELS else DEFAULT_MASTERY
        return {
            'id': row['id'],
            'blocks': blocks,
            'plainText': blocks_plain_text(blocks),
            'note': self._dec_text(row['note']),
            'subject': self._dec_text(row['subject']),
            'topic': self._dec_text(row['topic']),
            'tags': tag_map.get(row['id'], []),
            'mastery': mastery,
            'masteryLabel': MASTERY_LABELS.get(mastery, MASTERY_LABELS[DEFAULT_MASTERY]),
            'source': source,
            'sourceState': self._source_state(source, row),
            'createdAt': row['created_at'],
            'updatedAt': row['updated_at'],
        }

    def _asset_path(self, asset_id: str) -> Path:
        return self.assets_dir / f'{normalize_image_id(asset_id)}.dpapi'

    def _remove_asset_file(self, asset_id: str) -> None:
        try:
            path = self.assets_dir / f'{asset_id}.dpapi'
            if path.exists():
                path.unlink()
        except Exception:
            pass

    def _referenced_assets(self, conn: sqlite3.Connection) -> set[str]:
        referenced: set[str] = set()
        for row in conn.execute('SELECT blocks FROM entries').fetchall():
            blocks = self._dec(row['blocks'])
            if isinstance(blocks, list):
                referenced.update(blocks_image_ids(blocks))
        return referenced

    def _cleanup_assets(self, conn: sqlite3.Connection) -> list[str]:
        referenced = self._referenced_assets(conn)
        orphaned: list[str] = []
        for row in conn.execute('SELECT id FROM assets').fetchall():
            if row['id'] not in referenced:
                conn.execute('DELETE FROM assets WHERE id=?', (row['id'],))
                orphaned.append(row['id'])
        return orphaned

    def _asset_exists(self, conn: sqlite3.Connection) -> Callable[[str], bool]:
        return lambda asset_id: conn.execute('SELECT 1 FROM assets WHERE id=?', (asset_id,)).fetchone() is not None

    def _validate_tag_ids(self, conn: sqlite3.Connection, raw: Any) -> list[str]:
        if raw is None:
            return []
        if not isinstance(raw, list):
            raise StudioInvalid(VALIDATION_MESSAGE)
        if len(raw) > 200:
            raise StudioInvalid(VALIDATION_MESSAGE)
        result: list[str] = []
        for item in raw:
            if not isinstance(item, str) or not item.strip():
                raise StudioInvalid(VALIDATION_MESSAGE)
            tid = item.strip()
            if tid not in result:
                result.append(tid)
        if len(result) > MAX_TAGS:
            raise StudioInvalid(VALIDATION_MESSAGE)
        for tid in result:
            if conn.execute('SELECT 1 FROM tags WHERE id=?', (tid,)).fetchone() is None:
                raise StudioInvalid(VALIDATION_MESSAGE)
        return result

    def _clean_note(self, value: Any) -> str:
        if value is None:
            return ''
        if not isinstance(value, str):
            raise StudioInvalid(VALIDATION_MESSAGE)
        return clean_multiline(value, max_length=MAX_NOTE)

    def _clean_entry_field(self, value: Any, *, default: str = '未分类') -> str:
        if value is None:
            return default
        if not isinstance(value, str):
            raise StudioInvalid(VALIDATION_MESSAGE)
        return clean_single(value, max_length=MAX_FIELD) or default

    def _normalize_source(self, raw: Any) -> dict[str, Any] | None:
        if raw is None:
            return None
        if not isinstance(raw, dict):
            raise StudioInvalid(VALIDATION_MESSAGE)
        sid, tid, mid = raw.get('sessionId'), raw.get('turnId'), raw.get('messageId')
        for value in (sid, tid, mid):
            if not isinstance(value, str) or not value.strip() or len(value) > 64:
                raise StudioInvalid(VALIDATION_MESSAGE)
        question_raw = raw.get('question')
        if question_raw is None:
            question = ''
        elif isinstance(question_raw, str):
            question = clean_single(question_raw, max_length=MAX_QUOTE)
        else:
            raise StudioInvalid(VALIDATION_MESSAGE)
        at_raw = raw.get('at')
        if at_raw is None:
            at = stamp()
        elif isinstance(at_raw, str):
            at = clean_single(at_raw, max_length=40) or stamp()
        else:
            raise StudioInvalid(VALIDATION_MESSAGE)
        return {'sessionId': sid.strip(), 'turnId': tid.strip(), 'messageId': mid.strip(), 'question': question, 'at': at}

    def list_entries(self, params: dict[str, Any] | None = None) -> dict[str, Any]:
        self._require_student()
        params = params or {}
        page_no, size = parse_pagination(params.get('page'), params.get('pageSize'), default_size=20, max_size=MAX_PAGE_SIZE)
        sort_raw = params.get('sort')
        sort = 'subject' if sort_raw in (None, '') else sort_raw
        if sort not in ('subject', 'time', 'mastery', 'category'):
            raise StudioInvalid(VALIDATION_MESSAGE)
        query_raw = params.get('query')
        if query_raw is None:
            query = ''
        elif isinstance(query_raw, str):
            query = clean_single(query_raw, max_length=100)
        else:
            raise StudioInvalid(VALIDATION_MESSAGE)
        subject_raw, mastery_raw, tag_raw = params.get('subject'), params.get('mastery'), params.get('tag')
        for value in (subject_raw, mastery_raw, tag_raw):
            if value is not None and not isinstance(value, str):
                raise StudioInvalid(VALIDATION_MESSAGE)
        subject = (subject_raw or '').strip() or 'all'
        mastery = (mastery_raw or '').strip() or 'all'
        tag_filter = (tag_raw or '').strip() or 'all'
        if mastery not in ('all',) + MASTERY_LEVELS:
            raise StudioInvalid(VALIDATION_MESSAGE)
        with self._tx('notebook') as conn:
            tags = self._tags_payload(conn)
            tag_map = self._entry_tag_map(conn, tags)
            rows = conn.execute('SELECT rowid AS seq, * FROM entries WHERE id NOT IN (SELECT target_id FROM studio_trash WHERE kind=\'entry\') ORDER BY rowid ASC').fetchall()
            views = [self._entry_view(conn, row, tags=tags, tag_map=tag_map) for row in rows]
            seq_by_id = {row['id']: int(row['seq']) for row in rows}
        tag_ids = {tag['id'] for tag in tags}
        tag_names = {tag['name'].casefold() for tag in tags}
        filtered: list[dict[str, Any]] = []
        for view in views:
            if subject != 'all' and view['subject'] != subject:
                continue
            if mastery != 'all' and view['mastery'] != mastery:
                continue
            if tag_filter != 'all':
                if tag_filter in ('uncategorized', '未分类'):
                    if view['tags']:
                        continue
                elif tag_filter in tag_ids:
                    if not any(tag['id'] == tag_filter for tag in view['tags']):
                        continue
                elif tag_filter.casefold() in tag_names:
                    if not any(tag['name'].casefold() == tag_filter.casefold() for tag in view['tags']):
                        continue
                else:
                    continue
            if query:
                needle = query.casefold()
                haystack = '\n'.join([
                    view['plainText'], view['note'], view['subject'], view['topic'],
                    '\n'.join(tag['name'] for tag in view['tags']),
                ]).casefold()
                if needle not in haystack:
                    continue
            filtered.append(view)

        def _seq(view: dict[str, Any]) -> int:
            return seq_by_id.get(view['id'], 0)

        if sort == 'subject':
            filtered.sort(key=lambda v: (v['subject'], -_seq(v)))
        elif sort == 'time':
            filtered.sort(key=lambda v: (max(v['updatedAt'], v['createdAt']), _seq(v)), reverse=True)
        elif sort == 'mastery':
            filtered.sort(key=lambda v: (MASTERY_SORT_ORDER.get(v['mastery'], 9), -_seq(v)))
        else:
            def _category_key(view: dict[str, Any]):
                names = tuple(tag['name'] for tag in view['tags'])
                if not names:
                    return (1, (), -_seq(view))
                return (0, names, -_seq(view))
            filtered.sort(key=_category_key)
        total = len(filtered)
        start = (page_no - 1) * size
        return {
            'items': filtered[start:start + size],
            'page': page_no,
            'pageSize': size,
            'total': total,
            'hasMore': page_no * size < total,
            'sort': sort,
            'filters': {'tag': tag_filter, 'subject': subject, 'mastery': mastery, 'query': query},
        }

    def get_entry(self, entry_id: Any) -> dict[str, Any]:
        self._require_student()
        with self._tx('notebook') as conn:
            row = conn.execute('SELECT rowid AS seq, * FROM entries WHERE id=? AND id NOT IN (SELECT target_id FROM studio_trash WHERE kind=\'entry\')', (entry_id,)).fetchone() if isinstance(entry_id, str) else None
            if row is None:
                raise StudioNotFound(NOT_FOUND_MESSAGE)
            tags = self._tags_payload(conn)
            return {'entry': self._entry_view(conn, row, tags=tags, tag_map=self._entry_tag_map(conn, tags))}

    def create_entry(self, raw: Any = None) -> dict[str, Any]:
        self._require_student()
        data = _body(raw)
        with self._tx('notebook') as conn:
            blocks = normalize_blocks(data.get('blocks'), asset_exists=self._asset_exists(conn))
            note = self._clean_note(data.get('note'))
            subject = self._clean_entry_field(data.get('subject'))
            topic = self._clean_entry_field(data.get('topic'))
            mastery_raw = data.get('mastery')
            if mastery_raw is None:
                mastery = DEFAULT_MASTERY
            elif isinstance(mastery_raw, str) and mastery_raw in MASTERY_LABELS:
                mastery = mastery_raw
            else:
                raise StudioInvalid(VALIDATION_MESSAGE)
            tag_ids = self._validate_tag_ids(conn, data.get('tags'))
            source = self._normalize_source(data.get('source'))
            sig = content_signature(blocks, self._asset_digest)
            existing = conn.execute('SELECT rowid AS seq, * FROM entries WHERE content_sig=? AND id NOT IN (SELECT target_id FROM studio_trash WHERE kind=\'entry\') ORDER BY rowid ASC LIMIT 1', (sig,)).fetchone()
            if existing is not None:
                tags = self._tags_payload(conn)
                return {'entry': self._entry_view(conn, existing, tags=tags, tag_map=self._entry_tag_map(conn, tags)),
                        'duplicate': True, 'message': DUPLICATE_NOTE_MESSAGE}
            now = stamp()
            entry_id = uuid.uuid4().hex
            conn.execute(
                'INSERT INTO entries(id, blocks, note, subject, topic, mastery, source, source_cleared, content_sig, created_at, updated_at) '
                'VALUES (?,?,?,?,?,?,?,?,?,?,?)',
                (
                    entry_id, self._enc(blocks), self._enc_text(note), self._enc_text(subject), self._enc_text(topic),
                    mastery, self._enc(source) if source is not None else None, 0, sig, now, now,
                ),
            )
            for tag_id in tag_ids:
                conn.execute('INSERT OR IGNORE INTO entry_tags(entry_id, tag_id) VALUES (?,?)', (entry_id, tag_id))
            row = conn.execute('SELECT rowid AS seq, * FROM entries WHERE id=? AND id NOT IN (SELECT target_id FROM studio_trash WHERE kind=\'entry\')', (entry_id,)).fetchone()
            tags = self._tags_payload(conn)
            return {'entry': self._entry_view(conn, row, tags=tags, tag_map=self._entry_tag_map(conn, tags)), 'duplicate': False}

    def _asset_digest(self, asset_id: str) -> str:
        import hashlib
        try:
            sealed = (self.assets_dir / f'{asset_id}.dpapi').read_bytes()
            raw = vault.dpapi(sealed, decrypt=True, entropy=self._entropy)
            if raw.startswith(ASSET_MAGIC):
                raw = raw[len(ASSET_MAGIC):]
            return hashlib.sha256(raw).hexdigest()
        except Exception:
            return ''

    def patch_entry(self, entry_id: Any, raw: Any = None) -> dict[str, Any]:
        self._require_student()
        data = _body(raw)
        orphaned: list[str] = []
        with self._tx('notebook') as conn:
            row = conn.execute('SELECT rowid AS seq, * FROM entries WHERE id=? AND id NOT IN (SELECT target_id FROM studio_trash WHERE kind=\'entry\')', (entry_id,)).fetchone() if isinstance(entry_id, str) else None
            if row is None:
                raise StudioNotFound(NOT_FOUND_MESSAGE)
            updates: dict[str, Any] = {}
            blocks_changed = False
            if 'blocks' in data:
                blocks = normalize_blocks(data.get('blocks'), asset_exists=self._asset_exists(conn))
                sig = content_signature(blocks, self._asset_digest)
                clash = conn.execute('SELECT id FROM entries WHERE content_sig=? AND id<>? AND id NOT IN (SELECT target_id FROM studio_trash WHERE kind=\'entry\') LIMIT 1', (sig, entry_id)).fetchone()
                if clash is not None:
                    raise StudioConflict(DUPLICATE_NOTE_MESSAGE)
                updates['blocks'] = self._enc(blocks)
                updates['content_sig'] = sig
                blocks_changed = True
            if 'note' in data:
                updates['note'] = self._enc_text(self._clean_note(data.get('note')))
            if 'subject' in data:
                updates['subject'] = self._enc_text(self._clean_entry_field(data.get('subject')))
            if 'topic' in data:
                updates['topic'] = self._enc_text(self._clean_entry_field(data.get('topic')))
            if 'mastery' in data:
                m = data.get('mastery')
                if not isinstance(m, str) or m not in MASTERY_LABELS:
                    raise StudioInvalid(VALIDATION_MESSAGE)
                updates['mastery'] = m
            if 'source' in data:
                src = self._normalize_source(data.get('source'))
                if src is None:
                    updates['source'] = None
                    updates['source_cleared'] = 1
                else:
                    updates['source'] = self._enc(src)
                    updates['source_cleared'] = 0
            new_tag_ids: list[str] | None = None
            if 'tags' in data:
                new_tag_ids = self._validate_tag_ids(conn, data.get('tags'))
            if updates or new_tag_ids is not None:
                now = stamp()
                updates['updated_at'] = now
                sets = ', '.join(f'{key}=?' for key in updates)
                conn.execute(f'UPDATE entries SET {sets} WHERE id=?', list(updates.values()) + [entry_id])
                if new_tag_ids is not None:
                    conn.execute('DELETE FROM entry_tags WHERE entry_id=?', (entry_id,))
                    for tag_id in new_tag_ids:
                        conn.execute('INSERT OR IGNORE INTO entry_tags(entry_id, tag_id) VALUES (?,?)', (entry_id, tag_id))
                if blocks_changed:
                    orphaned = self._cleanup_assets(conn)
            row = conn.execute('SELECT rowid AS seq, * FROM entries WHERE id=? AND id NOT IN (SELECT target_id FROM studio_trash WHERE kind=\'entry\')', (entry_id,)).fetchone()
            tags = self._tags_payload(conn)
            view = self._entry_view(conn, row, tags=tags, tag_map=self._entry_tag_map(conn, tags))
        for asset_id in orphaned:
            self._remove_asset_file(asset_id)
        return {'entry': view}

    def delete_entry(self, entry_id: Any) -> dict[str, Any]:
        self._require_student()
        orphaned: list[str] = []
        with self._tx('notebook') as conn:
            row = conn.execute(
                'SELECT id FROM entries WHERE id=? AND id NOT IN (SELECT target_id FROM studio_trash WHERE kind=\'entry\')',
                (entry_id,),
            ).fetchone() if isinstance(entry_id, str) else None
            if row is None:
                raise StudioNotFound(NOT_FOUND_MESSAGE)
            conn.execute('DELETE FROM entries WHERE id=?', (entry_id,))
            orphaned = self._cleanup_assets(conn)
        for asset_id in orphaned:
            self._remove_asset_file(asset_id)
        return {'deleted': True, 'id': entry_id}

    # ---- 1B 回收站软删除（整理本）：保留稳定 ID、标签、图片引用与文件 ----
    def trash_entry(self, entry_id: Any, *, trash_id: str | None = None) -> dict[str, Any]:
        """事务内软删除整理本条目：仅写入 studio_trash 标记；条目内容/标签/图片原样保留。"""
        self._require_student()
        if not isinstance(entry_id, str) or not entry_id:
            raise StudioNotFound(NOT_FOUND_MESSAGE)
        with self._tx('notebook') as conn:
            raw = conn.execute('SELECT id FROM entries WHERE id=?', (entry_id,)).fetchone()
            if raw is None:
                raise StudioNotFound(NOT_FOUND_MESSAGE)
            existing = conn.execute(
                "SELECT trash_id FROM studio_trash WHERE kind='entry' AND target_id=?", (entry_id,)
            ).fetchone()
            if existing is not None:
                if trash_id is not None and existing['trash_id'] not in (None, trash_id):
                    raise StudioConflict('该整理本记录已在回收站中。')
                return {'trashed': True, 'id': entry_id, 'already': True}
            conn.execute(
                "INSERT INTO studio_trash(kind, target_id, trash_id, trashed_at) VALUES ('entry',?,?,?)",
                (entry_id, trash_id, stamp()),
            )
        return {'trashed': True, 'id': entry_id, 'already': False}

    def restore_entry(self, entry_id: Any, *, trash_id: str | None = None) -> dict[str, Any]:
        """事务内从回收站恢复整理本：撤销软删除标记，原 ID/标签/图片引用立即可继续编辑。"""
        self._require_student()
        if not isinstance(entry_id, str) or not entry_id:
            raise StudioNotFound(NOT_FOUND_MESSAGE)
        with self._tx('notebook') as conn:
            raw = conn.execute('SELECT id FROM entries WHERE id=?', (entry_id,)).fetchone()
            if raw is None:
                raise StudioNotFound('原整理本记录不存在，无法恢复。')
            existing = conn.execute(
                "SELECT trash_id FROM studio_trash WHERE kind='entry' AND target_id=?", (entry_id,)
            ).fetchone()
            if existing is None:
                return {'restored': True, 'id': entry_id, 'already': True}
            if trash_id is not None and existing['trash_id'] not in (None, trash_id):
                raise StudioConflict('回收站记录与原整理本记录不匹配，未恢复。')
            conn.execute("DELETE FROM studio_trash WHERE kind='entry' AND target_id=?", (entry_id,))
        return {'restored': True, 'id': entry_id, 'already': False}

    def purge_entry(self, entry_id: Any, *, trash_id: str | None = None) -> dict[str, Any]:
        """事务内物理删除回收站中的整理本（含标签关联）并清理不再被引用的图片；幂等。"""
        self._require_student()
        if not isinstance(entry_id, str) or not entry_id:
            raise StudioNotFound(NOT_FOUND_MESSAGE)
        orphaned: list[str] = []
        with self._tx('notebook') as conn:
            existing = conn.execute(
                "SELECT trash_id FROM studio_trash WHERE kind='entry' AND target_id=?", (entry_id,)
            ).fetchone()
            raw = conn.execute('SELECT id FROM entries WHERE id=?', (entry_id,)).fetchone()
            if existing is None:
                if raw is None:
                    return {'purged': True, 'id': entry_id, 'already': True}
                raise StudioConflict('该整理本记录不在回收站中，拒绝彻底删除。')
            if trash_id is not None and existing['trash_id'] not in (None, trash_id):
                raise StudioConflict('回收站记录与原整理本记录不匹配，未彻底删除。')
            if raw is not None:
                conn.execute('DELETE FROM entry_tags WHERE entry_id=?', (entry_id,))
                conn.execute('DELETE FROM entries WHERE id=?', (entry_id,))
                orphaned = self._cleanup_assets(conn)
            conn.execute("DELETE FROM studio_trash WHERE kind='entry' AND target_id=?", (entry_id,))
        for asset_id in orphaned:
            self._remove_asset_file(asset_id)
        return {'purged': True, 'id': entry_id, 'already': raw is None, 'orphanedAssets': orphaned}

    def set_mastery(self, entry_id: Any, raw: Any = None) -> dict[str, Any]:
        self._require_student()
        data = _body(raw)
        mastery = data.get('mastery')
        if not isinstance(mastery, str) or mastery not in MASTERY_LABELS:
            raise StudioInvalid(VALIDATION_MESSAGE)
        with self._tx('notebook') as conn:
            row = conn.execute('SELECT rowid AS seq, * FROM entries WHERE id=? AND id NOT IN (SELECT target_id FROM studio_trash WHERE kind=\'entry\')', (entry_id,)).fetchone() if isinstance(entry_id, str) else None
            if row is None:
                raise StudioNotFound(NOT_FOUND_MESSAGE)
            conn.execute('UPDATE entries SET mastery=?, updated_at=? WHERE id=?', (mastery, stamp(), entry_id))
            row = conn.execute('SELECT rowid AS seq, * FROM entries WHERE id=? AND id NOT IN (SELECT target_id FROM studio_trash WHERE kind=\'entry\')', (entry_id,)).fetchone()
            tags = self._tags_payload(conn)
            return {'entry': self._entry_view(conn, row, tags=tags, tag_map=self._entry_tag_map(conn, tags))}

    def entry_source(self, entry_id: Any, raw: Any = None) -> dict[str, Any]:
        self._require_student()
        data = _body(raw)
        action = data.get('action')
        if action not in ('check', 'clear'):
            raise StudioInvalid(VALIDATION_MESSAGE)
        with self._tx('notebook') as conn:
            row = conn.execute('SELECT rowid AS seq, * FROM entries WHERE id=? AND id NOT IN (SELECT target_id FROM studio_trash WHERE kind=\'entry\')', (entry_id,)).fetchone() if isinstance(entry_id, str) else None
            if row is None:
                raise StudioNotFound(NOT_FOUND_MESSAGE)
            if action == 'clear':
                conn.execute('UPDATE entries SET source=NULL, source_cleared=1, updated_at=? WHERE id=?', (stamp(), entry_id))
                row = conn.execute('SELECT rowid AS seq, * FROM entries WHERE id=? AND id NOT IN (SELECT target_id FROM studio_trash WHERE kind=\'entry\')', (entry_id,)).fetchone()
            tags = self._tags_payload(conn)
            return {'entry': self._entry_view(conn, row, tags=tags, tag_map=self._entry_tag_map(conn, tags))}

    def notebook_meta(self) -> dict[str, Any]:
        self._require_student()
        with self._tx('notebook') as conn:
            tags = self._tags_payload(conn)
            tag_map = self._entry_tag_map(conn, tags)
            rows = conn.execute('SELECT rowid AS seq, * FROM entries WHERE id NOT IN (SELECT target_id FROM studio_trash WHERE kind=\'entry\') ORDER BY rowid ASC').fetchall()
            views = [self._entry_view(conn, row, tags=tags, tag_map=tag_map) for row in rows]
        by_mastery = {level: 0 for level in MASTERY_LEVELS}
        subjects: set[str] = set()
        uncategorized = 0
        for view in views:
            by_mastery[view['mastery']] = by_mastery.get(view['mastery'], 0) + 1
            subjects.add(view['subject'])
            if not view['tags']:
                uncategorized += 1
        return {
            'total': len(views), 'subjects': sorted(subjects), 'tags': tags,
            'byMastery': by_mastery, 'uncategorized': uncategorized,
        }

    # ------------------------------------------------------------------
    # 图片资产
    # ------------------------------------------------------------------
    def upload_asset(self, raw: Any = None) -> dict[str, Any]:
        self._require_student()
        data = _body(raw)
        name = clean_asset_name(data.get('name'), required=True)
        mime_raw = data.get('mime')
        if not isinstance(mime_raw, str):
            raise StudioInvalid(VALIDATION_MESSAGE)
        mime = ALLOWED_IMAGE_MIMES.get(mime_raw.strip().lower())
        if mime is None:
            raise StudioInvalid(VALIDATION_MESSAGE)
        payload = data.get('data')
        if not isinstance(payload, str) or not payload.strip():
            raise StudioInvalid(VALIDATION_MESSAGE)
        encoded = payload.strip()
        if encoded.startswith('data:'):
            head, _, rest = encoded.partition(',')
            if ';base64' not in head:
                raise StudioInvalid(VALIDATION_MESSAGE)
            encoded = rest
        encoded = re.sub(r'\s+', '', encoded)
        try:
            raw_bytes = base64.b64decode(encoded, validate=True)
        except (binascii.Error, ValueError):
            raise StudioInvalid(VALIDATION_MESSAGE) from None
        if not raw_bytes or len(raw_bytes) > MAX_IMAGE_BYTES:
            raise StudioInvalid(VALIDATION_MESSAGE)
        asset_id = uuid.uuid4().hex
        now = stamp()
        path = self.assets_dir / f'{asset_id}.dpapi'
        try:
            self.assets_dir.mkdir(parents=True, exist_ok=True)
            sealed = vault.dpapi(ASSET_MAGIC + raw_bytes, decrypt=False, entropy=self._entropy)
            tmp = self.assets_dir / f'.{asset_id}.tmp'
            tmp.write_bytes(sealed)
            os.replace(tmp, path)
        except StudioError:
            raise
        except Exception:
            raise StudioUnavailable(UNAVAILABLE_MESSAGE) from None
        try:
            with self._tx('notebook') as conn:
                conn.execute(
                    'INSERT INTO assets(id, name, mime, size, created_at) VALUES (?,?,?,?,?)',
                    (asset_id, self._enc_text(name), mime, len(raw_bytes), now),
                )
        except StudioError:
            self._remove_asset_file(asset_id)
            raise
        return {'assetId': asset_id, 'name': name, 'mime': mime}

    def get_asset(self, asset_id: Any) -> dict[str, Any]:
        self._require_student()
        try:
            aid = normalize_image_id(asset_id)
        except StudioInvalid:
            raise StudioNotFound(NOT_FOUND_MESSAGE) from None
        with self._tx('notebook') as conn:
            row = conn.execute('SELECT * FROM assets WHERE id=?', (aid,)).fetchone()
            if row is None:
                raise StudioNotFound(NOT_FOUND_MESSAGE)
            name = self._dec_text(row['name'])
            mime = row['mime']
        path = self.assets_dir / f'{aid}.dpapi'
        if not path.exists():
            raise StudioNotFound(NOT_FOUND_MESSAGE)
        try:
            raw = vault.dpapi(path.read_bytes(), decrypt=True, entropy=self._entropy)
        except StudioError:
            raise
        except Exception:
            raise StudioUnavailable(UNREADABLE_MESSAGE) from None
        if not raw.startswith(ASSET_MAGIC):
            raise StudioUnavailable(UNREADABLE_MESSAGE)
        return {'assetId': aid, 'name': name, 'mime': mime, 'data': base64.b64encode(raw[len(ASSET_MAGIC):]).decode('ascii')}

    def _asset_refs(self, conn: sqlite3.Connection, asset_id: str) -> int:
        count = 0
        for row in conn.execute('SELECT blocks FROM entries').fetchall():
            blocks = self._dec(row['blocks'])
            if isinstance(blocks, list) and asset_id in blocks_image_ids(blocks):
                count += 1
        return count

    def asset_usage(self, asset_id: Any) -> int:
        self._require_student()
        with self._tx('notebook') as conn:
            return self._asset_refs(conn, str(asset_id))

    def delete_asset(self, asset_id: Any) -> dict[str, Any]:
        self._require_student()
        try:
            aid = normalize_image_id(asset_id)
        except StudioInvalid:
            raise StudioNotFound(NOT_FOUND_MESSAGE) from None
        with self._tx('notebook') as conn:
            row = conn.execute('SELECT id FROM assets WHERE id=?', (aid,)).fetchone()
            if row is None:
                raise StudioNotFound(NOT_FOUND_MESSAGE)
            if self._asset_refs(conn, aid) > 0:
                raise StudioConflict(ASSET_IN_USE_MESSAGE)
            conn.execute('DELETE FROM assets WHERE id=?', (aid,))
        self._remove_asset_file(aid)
        return {'deleted': True, 'id': aid}


# ---------------------------------------------------------------------------
# 按 (root, role, salt, username) 缓存 store（reset_studio_cache 供测试触发恢复）
# ---------------------------------------------------------------------------
_CACHE_LOCK = threading.Lock()
_STORE_CACHE: dict[tuple[str, str, bytes, str], StudioStore] = {}


def reset_studio_cache() -> None:
    with _CACHE_LOCK:
        _STORE_CACHE.clear()


def studio_store(root: Path | str, *, role: str, salt: bytes | str, username: str) -> StudioStore:
    if role not in ROLES:
        raise StudioInvalid(VALIDATION_MESSAGE)
    key = (str(Path(root).resolve()), role, _as_bytes(salt, name='salt'), username)
    with _CACHE_LOCK:
        store = _STORE_CACHE.get(key)
        if store is None:
            store = StudioStore(root, username=username, salt=salt, role=role)
            _STORE_CACHE[key] = store
        return store
