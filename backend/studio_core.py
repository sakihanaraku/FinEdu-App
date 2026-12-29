"""FinEdu Studio 核心常量、协议清理、富文本块与识别字段校验。

本模块不访问数据库，也不依赖 FastAPI，便于 agent.py、studio.py 与单元测试直接复用。
"""
from __future__ import annotations

import hashlib
import json
import re
from datetime import datetime, timezone
from typing import Any, Callable

from .suggestion import _valid_suggestion

# ---------------------------------------------------------------------------
# 常量
# ---------------------------------------------------------------------------

STUDIO_BODY_LIMIT = 24_000_000
KEY_BODY_LIMIT = 8_192

ROLE_STUDENT = 'student'
ROLE_TEACHER = 'teacher'
ROLES = (ROLE_STUDENT, ROLE_TEACHER)

CORRUPT_MESSAGE = '本地学习数据校验失败，请勿继续写入，并联系管理员或从备份恢复。'
UNAVAILABLE_MESSAGE = '本地数据加密组件不可用，无法读取或保存学习数据。'
UNREADABLE_MESSAGE = '本地学习数据暂时无法读取。'
VALIDATION_MESSAGE = '请求内容不符合要求，请检查后重试。'
FORBIDDEN_NOTEBOOK_MESSAGE = '教师无权访问学生整理本。'
DUPLICATE_NOTE_MESSAGE = '整理本中已有相同内容。'
INTERRUPTED_MESSAGE = '上次生成已中断，请重新发送。'

# action -> 中文标签（学生三动作 + 教师四入口）
ACTION_LABELS: dict[str, str] = {
    'coach': '学习教练',
    'practice': '练习生成',
    'review': '作业点评',
    'discussion': '备课讨论',
    'design': '备课设计',
    'exercise': '练习生成',
    'feedback': '作业点评',
}
STUDENT_ACTIONS: tuple[str, ...] = ('coach', 'practice', 'review')
TEACHER_ACTIONS: tuple[str, ...] = ('discussion', 'design', 'exercise', 'feedback')
ROLE_ACTIONS: dict[str, tuple[str, ...]] = {
    ROLE_STUDENT: STUDENT_ACTIONS,
    ROLE_TEACHER: TEACHER_ACTIONS,
}
# 动作 -> 兼容的 /jobs mode（带 studio 提交时必须一致）
ACTION_MODES: dict[str, tuple[str, ...]] = {
    'coach': ('coach',),
    'practice': ('quiz',),
    'review': ('review',),
    'discussion': ('tutor',),
    'design': ('lesson',),
    'exercise': ('quiz',),
    'feedback': ('review',),
}

# 教师一次性产出动作；讨论为多轮
TEACHER_ONE_SHOT: tuple[str, ...] = ('design', 'exercise', 'feedback')

# 学生可携带的主动选择上下文：coach -> profile, practice -> memory
STUDENT_CONTEXT_KINDS: dict[str, tuple[str, ...]] = {
    'coach': ('profile',),
    'practice': ('memory',),
    'review': (),
}

MASTERY_LABELS: dict[str, str] = {
    'unfamiliar': '不熟',
    'fuzzy': '模糊',
    'understood': '懂了',
    'unmarked': '未标记',
}
MASTERY_LEVELS: tuple[str, ...] = ('unfamiliar', 'fuzzy', 'understood', 'unmarked')
MASTERY_SORT_ORDER: dict[str, int] = {
    'unfamiliar': 0, 'fuzzy': 1, 'understood': 2, 'unmarked': 3,
}
DEFAULT_MASTERY = 'unmarked'
BUILTIN_TAGS: tuple[str, ...] = ('易忘', '积累')

BLOCK_TYPES: tuple[str, ...] = ('text', 'formula', 'table', 'code', 'list', 'quote', 'image')
MAX_BLOCKS = 40
MAX_BLOCK_TEXT = 20_000
MAX_NOTE = 2_000
MAX_TAGS = 20
MAX_TAG_LENGTH = 20
MAX_FIELD = 40
MAX_TITLE = 80
MAX_PROMPT = 8_000
MAX_QUOTE = 2_000
MAX_CONTEXT_ITEMS = 5
MAX_CONTEXT_EXCERPT = 1_200
MAX_CONTEXT_TOTAL = 4_000
MAX_TARGET_RESULT_CHARS = 6_000
MAX_HISTORY_CHARS = 8_000
MAX_REFERENCE_CHARS = 4_000
MAX_IMAGES = 8
MAX_IMAGE_BYTES = 6 * 1024 * 1024
MAX_ASSET_NAME = 120
MAX_DIALOGUE_TURNS = 100
DEFAULT_PAGE_SIZE = 20
MAX_PAGE_SIZE = 100

ALLOWED_IMAGE_MIMES: dict[str, str] = {
    'image/png': 'image/png',
    'image/jpeg': 'image/jpeg',
    'image/jpg': 'image/jpeg',
    'image/webp': 'image/webp',
    'image/gif': 'image/gif',
}

# 隐藏识别字段（仅这些进入元数据；其余字段忽略）
META_FIELDS: dict[str, tuple[str, ...]] = {
    ROLE_STUDENT: ('subject', 'topic'),
    ROLE_TEACHER: ('subject', 'stage', 'topic'),
}
META_DEFAULTS: dict[str, dict[str, str]] = {
    ROLE_STUDENT: {'subject': '综合', 'stage': '', 'topic': '未分类'},
    ROLE_TEACHER: {'subject': '未分类', 'stage': '未设置', 'topic': '未命名课题'},
}
# 所有协议可能出现的字段（strip_studio_meta 不区分角色时使用）
META_PROTOCOL_FIELDS: tuple[str, ...] = ('subject', 'stage', 'topic')
META_MAX_VISIBLE = 20


# ---------------------------------------------------------------------------
# 异常
# ---------------------------------------------------------------------------


class StudioError(Exception):
    """Studio 业务错误基类；路由层据 status 转换为统一错误响应。"""

    status = 400

    def __init__(self, message: str = VALIDATION_MESSAGE, *, status: int | None = None):
        super().__init__(message)
        self.message = message
        if status is not None:
            self.status = status


class StudioInvalid(StudioError):
    status = 422


class StudioForbidden(StudioError):
    status = 403


class StudioNotFound(StudioError):
    status = 404


class StudioConflict(StudioError):
    status = 409


class StudioPayloadTooLarge(StudioError):
    status = 413


class StudioUnavailable(StudioError):
    status = 503

    def __init__(self, message: str = UNAVAILABLE_MESSAGE):
        super().__init__(message)


class StudioCorrupt(StudioError):
    """兼容旧模块名称；损坏读路径统一以 503 安全文案呈现。"""

    status = 503

    def __init__(self, message: str = CORRUPT_MESSAGE):
        super().__init__(message)


# ---------------------------------------------------------------------------
# 时间与基础文本
# ---------------------------------------------------------------------------

_CONTROL_RE = re.compile(r'[\x00-\x08\x0b\x0c\x0e-\x1f\x7f]')


def utc_now() -> datetime:
    return datetime.now(timezone.utc)


def stamp(dt: datetime | None = None) -> str:
    value = dt or utc_now()
    if value.tzinfo is None:
        value = value.replace(tzinfo=timezone.utc)
    return value.astimezone(timezone.utc).strftime('%Y-%m-%dT%H:%M:%S.%fZ')


def parse_stamp(value: Any) -> datetime:
    try:
        return datetime.strptime(str(value), '%Y-%m-%dT%H:%M:%S.%fZ').replace(tzinfo=timezone.utc)
    except (TypeError, ValueError):
        return datetime(1970, 1, 1, tzinfo=timezone.utc)


def compact_ws(text: str) -> str:
    return ' '.join((text or '').split())


def visible_len(text: str) -> int:
    return len(re.sub(r'\s+', '', text or ''))


def clean_single(value: Any, *, max_length: int, allow_empty: bool = True) -> str:
    """单行用户字段：去控制字符、压缩空白、限长。"""
    if value is None:
        value = ''
    if not isinstance(value, str):
        raise StudioInvalid(VALIDATION_MESSAGE)
    text = compact_ws(_CONTROL_RE.sub('', value))
    if not allow_empty and not text:
        raise StudioInvalid(VALIDATION_MESSAGE)
    if len(text) > max_length:
        raise StudioInvalid(VALIDATION_MESSAGE)
    return text


def clean_multiline(value: Any, *, max_length: int, allow_empty: bool = True) -> str:
    """多行用户正文：统一换行、去控制字符、去首尾空白、限长。"""
    if value is None:
        value = ''
    if not isinstance(value, str):
        raise StudioInvalid(VALIDATION_MESSAGE)
    text = _CONTROL_RE.sub('', value.replace('\r\n', '\n').replace('\r', '\n')).strip()
    if not allow_empty and not text:
        raise StudioInvalid(VALIDATION_MESSAGE)
    if len(text) > max_length:
        raise StudioInvalid(VALIDATION_MESSAGE)
    return text


def clean_asset_name(value: Any, *, required: bool = False) -> str:
    """只保留文件名（去除路径），去控制字符并限制 120 字。"""
    if value is None:
        value = ''
    if not isinstance(value, str):
        raise StudioInvalid(VALIDATION_MESSAGE)
    name = _CONTROL_RE.sub('', value).replace('\\', '/').split('/')[-1].strip()
    if required and not name:
        raise StudioInvalid(VALIDATION_MESSAGE)
    if len(name) > MAX_ASSET_NAME:
        raise StudioInvalid(VALIDATION_MESSAGE)
    return name


def normalize_image_id(value: Any) -> str:
    if not isinstance(value, str):
        raise StudioInvalid(VALIDATION_MESSAGE)
    asset_id = value.strip()
    if not re.fullmatch(r'[A-Za-z0-9_-]{8,64}', asset_id):
        raise StudioInvalid(VALIDATION_MESSAGE)
    return asset_id


def normalize_tag_name(value: Any) -> str:
    """标签名：去空白后 1..20 字。"""
    if not isinstance(value, str):
        raise StudioInvalid(VALIDATION_MESSAGE)
    name = compact_ws(_CONTROL_RE.sub('', value))
    if not name or len(name) > MAX_TAG_LENGTH:
        raise StudioInvalid(VALIDATION_MESSAGE)
    return name


def parse_pagination(page_raw: Any, size_raw: Any, *, default_size: int = DEFAULT_PAGE_SIZE,
                     max_size: int = MAX_PAGE_SIZE) -> tuple[int, int]:
    def _parse(raw: Any, default: int, name: str) -> int:
        if raw is None or raw == '':
            return default
        if isinstance(raw, bool):
            raise StudioInvalid(VALIDATION_MESSAGE)
        if isinstance(raw, int):
            value = raw
        elif isinstance(raw, str) and raw.strip().isdigit():
            value = int(raw.strip())
        else:
            raise StudioInvalid(VALIDATION_MESSAGE)
        if value < 1 or value > 10_000:
            raise StudioInvalid(VALIDATION_MESSAGE)
        return value

    page = _parse(page_raw, 1, 'page')
    size = _parse(size_raw, default_size, 'pageSize')
    if size > max_size:
        raise StudioInvalid(VALIDATION_MESSAGE)
    return page, size


# ---------------------------------------------------------------------------
# 识别数据（meta）校验
# ---------------------------------------------------------------------------


def default_meta(role: str) -> dict[str, str]:
    base = META_DEFAULTS.get(role, META_DEFAULTS[ROLE_STUDENT])
    return {key: base.get(key, '') for key in ('subject', 'stage', 'topic')}


def default_title(role: str) -> str:
    meta = default_meta(role)
    if role == ROLE_TEACHER:
        return f"{meta['subject']} · {meta['stage']} · {meta['topic']}"
    return f"{meta['subject']} · {meta['topic']}"


def _valid_meta_value(value: Any) -> str | None:
    if not isinstance(value, str):
        return None
    text = compact_ws(_CONTROL_RE.sub('', value))
    if not text or visible_len(text) > META_MAX_VISIBLE or len(text) > META_MAX_VISIBLE:
        return None
    return text


def validate_meta_full(raw: Any, role: str) -> dict[str, Any] | None:
    """严格校验隐藏识别 JSON：只保留角色允许且合法的字段；全非法/缺失返回 None。"""
    if not isinstance(raw, dict) or role not in ROLES:
        return None
    result: dict[str, Any] = {}
    for key in META_FIELDS[role]:
        if key not in raw:
            continue
        value = _valid_meta_value(raw[key])
        if value is not None:
            result[key] = value
    return result or None


def validate_protocol_meta(raw: Any) -> dict[str, Any] | None:
    """不区分角色的协议解析：校验 subject/stage/topic，忽略未知/非法字段。"""
    if not isinstance(raw, dict):
        return None
    result: dict[str, Any] = {}
    for key in META_PROTOCOL_FIELDS:
        if key not in raw:
            continue
        value = _valid_meta_value(raw[key])
        if value is not None:
            result[key] = value
    return result or None


def apply_meta_defaults(meta: dict[str, Any] | None, role: str) -> dict[str, str]:
    """把识别结果合并到明确默认值上；学生不含 stage。"""
    base = default_meta(role)
    if isinstance(meta, dict):
        for key in META_FIELDS[role]:
            value = _valid_meta_value(meta.get(key))
            if value is not None:
                base[key] = value
    if role == ROLE_STUDENT:
        base['stage'] = ''
    return base


# ---------------------------------------------------------------------------
# 上下文（引用材料）
# ---------------------------------------------------------------------------


def normalize_context(raw: Any, role: str, action: str) -> list[dict[str, str]]:
    """校验主动选择的参考摘要：仅学生 coach(profile) / practice(memory) 允许。"""
    if raw is None:
        return []
    if isinstance(raw, str) or not isinstance(raw, (list, tuple)):
        raise StudioInvalid(VALIDATION_MESSAGE)
    if not raw:
        return []
    allowed = STUDENT_CONTEXT_KINDS.get(action, ()) if role == ROLE_STUDENT else ()
    if not allowed:
        raise StudioInvalid(VALIDATION_MESSAGE)
    if len(raw) > MAX_CONTEXT_ITEMS:
        raise StudioInvalid(VALIDATION_MESSAGE)
    result: list[dict[str, str]] = []
    total = 0
    for item in raw:
        if not isinstance(item, dict):
            raise StudioInvalid(VALIDATION_MESSAGE)
        kind = item.get('kind')
        if not isinstance(kind, str) or kind.strip() not in allowed:
            raise StudioInvalid(VALIDATION_MESSAGE)
        label = clean_single(item.get('label'), max_length=80)
        excerpt = clean_multiline(item.get('excerpt'), max_length=MAX_CONTEXT_EXCERPT, allow_empty=False)
        total += len(excerpt)
        result.append({'kind': kind.strip(), 'label': label, 'excerpt': excerpt})
    if total > MAX_CONTEXT_TOTAL:
        raise StudioInvalid(VALIDATION_MESSAGE)
    return result


# ---------------------------------------------------------------------------
# 富文本块校验（整理本）
# ---------------------------------------------------------------------------


def _cell_text(value: Any) -> str:
    if value is None:
        return ''
    if not isinstance(value, str):
        raise StudioInvalid(VALIDATION_MESSAGE)
    text = _CONTROL_RE.sub('', value.replace('\r\n', '\n').replace('\r', '\n'))
    return ' '.join(text.split())


def normalize_blocks(raw: Any, *, asset_exists: Callable[[str], bool] | None = None) -> list[dict[str, Any]]:
    """规范化整理本富文本块（7 类），拒绝空块/未知类型/越界结构。"""
    if not isinstance(raw, list):
        raise StudioInvalid(VALIDATION_MESSAGE)
    if not 1 <= len(raw) <= MAX_BLOCKS:
        raise StudioInvalid(VALIDATION_MESSAGE)
    blocks: list[dict[str, Any]] = []
    image_count = 0
    for item in raw:
        if not isinstance(item, dict):
            raise StudioInvalid(VALIDATION_MESSAGE)
        kind = item.get('type')
        if kind not in BLOCK_TYPES:
            raise StudioInvalid(VALIDATION_MESSAGE)
        if kind == 'text':
            text = clean_multiline(item.get('text'), max_length=MAX_BLOCK_TEXT, allow_empty=False)
            blocks.append({'type': 'text', 'text': text})
        elif kind == 'quote':
            text = clean_multiline(item.get('text'), max_length=MAX_BLOCK_TEXT, allow_empty=False)
            blocks.append({'type': 'quote', 'text': text})
        elif kind == 'formula':
            latex = clean_multiline(item.get('latex'), max_length=MAX_BLOCK_TEXT, allow_empty=False)
            fallback = clean_multiline(item.get('fallback'), max_length=MAX_BLOCK_TEXT)
            blocks.append({'type': 'formula', 'latex': latex, 'fallback': fallback})
        elif kind == 'code':
            language = clean_single(item.get('language'), max_length=40)
            text = clean_multiline(item.get('text'), max_length=MAX_BLOCK_TEXT, allow_empty=False)
            blocks.append({'type': 'code', 'language': language, 'text': text})
        elif kind == 'list':
            ordered = item.get('ordered', False)
            if not isinstance(ordered, bool):
                raise StudioInvalid(VALIDATION_MESSAGE)
            items_raw = item.get('items')
            if not isinstance(items_raw, list) or not 1 <= len(items_raw) <= 100:
                raise StudioInvalid(VALIDATION_MESSAGE)
            items: list[str] = []
            for value in items_raw:
                text = clean_single(value, max_length=MAX_BLOCK_TEXT, allow_empty=False)
                items.append(text)
            blocks.append({'type': 'list', 'ordered': ordered, 'items': items})
        elif kind == 'table':
            rows_raw = item.get('rows')
            if not isinstance(rows_raw, list) or not 1 <= len(rows_raw) <= 100:
                raise StudioInvalid(VALIDATION_MESSAGE)
            rows: list[list[str]] = []
            width: int | None = None
            for row_raw in rows_raw:
                if not isinstance(row_raw, list) or not 1 <= len(row_raw) <= 20:
                    raise StudioInvalid(VALIDATION_MESSAGE)
                if width is None:
                    width = len(row_raw)
                elif len(row_raw) != width:
                    raise StudioInvalid(VALIDATION_MESSAGE)
                rows.append([_cell_text(cell) for cell in row_raw])
            fallback_raw = item.get('text')
            if fallback_raw is None:
                text = '\n'.join(' | '.join(row) for row in rows)
            elif isinstance(fallback_raw, str):
                text = clean_multiline(fallback_raw, max_length=MAX_BLOCK_TEXT)
                if not text:
                    text = '\n'.join(' | '.join(row) for row in rows)
            else:
                raise StudioInvalid(VALIDATION_MESSAGE)
            blocks.append({'type': 'table', 'rows': rows, 'text': text})
        else:  # image
            image_count += 1
            if image_count > MAX_IMAGES:
                raise StudioInvalid(VALIDATION_MESSAGE)
            asset_id = normalize_image_id(item.get('assetId'))
            if asset_exists is not None and not asset_exists(asset_id):
                raise StudioInvalid('图片不存在或已失效，请重新上传。')
            name = clean_asset_name(item.get('name'))
            alt = clean_single(item.get('alt'), max_length=200)
            blocks.append({'type': 'image', 'assetId': asset_id, 'name': name, 'alt': alt})
    if not blocks:
        raise StudioInvalid(VALIDATION_MESSAGE)
    if blocks_text_length(blocks) > MAX_BLOCK_TEXT:
        raise StudioInvalid(VALIDATION_MESSAGE)
    return blocks


def block_visible_text(block: dict[str, Any]) -> str:
    kind = block.get('type')
    if kind in ('text', 'quote'):
        return str(block.get('text') or '')
    if kind == 'formula':
        return str(block.get('fallback') or block.get('latex') or '')
    if kind == 'code':
        return str(block.get('text') or '')
    if kind == 'list':
        return '\n'.join(str(x) for x in block.get('items') or [])
    if kind == 'table':
        text = str(block.get('text') or '')
        if text:
            return text
        return '\n'.join(' | '.join(str(c) for c in row) for row in block.get('rows') or [])
    if kind == 'image':
        return str(block.get('alt') or '')
    return ''


def blocks_plain_text(blocks: list[dict[str, Any]]) -> str:
    parts = [block_visible_text(block) for block in blocks or []]
    return '\n\n'.join(part for part in parts if part)


def blocks_text_length(blocks: list[dict[str, Any]]) -> int:
    total = 0
    for block in blocks or []:
        kind = block.get('type')
        if kind in ('text', 'quote', 'code'):
            total += len(str(block.get('text') or ''))
        elif kind == 'formula':
            total += len(str(block.get('latex') or '')) + len(str(block.get('fallback') or ''))
        elif kind == 'list':
            total += sum(len(str(x)) for x in block.get('items') or [])
        elif kind == 'table':
            total += len(str(block.get('text') or ''))
            total += sum(len(str(c)) for row in block.get('rows') or [] for c in row)
        elif kind == 'image':
            total += len(str(block.get('name') or '')) + len(str(block.get('alt') or ''))
    return total


def blocks_image_ids(blocks: list[dict[str, Any]]) -> list[str]:
    result: list[str] = []
    for block in blocks or []:
        if block.get('type') == 'image':
            asset_id = block.get('assetId')
            if isinstance(asset_id, str) and asset_id not in result:
                result.append(asset_id)
    return result


def content_signature(blocks: list[dict[str, Any]], image_digest: Callable[[str], str] | None = None) -> str:
    """内容块规范签名：文本/公式/表格/代码/列表/引用 + 图片 assetId+内容摘要。"""
    canonical: list[Any] = []
    for block in blocks or []:
        kind = block.get('type')
        if kind in ('text', 'quote'):
            canonical.append([kind, block.get('text') or ''])
        elif kind == 'formula':
            canonical.append(['formula', block.get('latex') or '', block.get('fallback') or ''])
        elif kind == 'code':
            canonical.append(['code', block.get('language') or '', block.get('text') or ''])
        elif kind == 'list':
            canonical.append(['list', bool(block.get('ordered')), list(block.get('items') or [])])
        elif kind == 'table':
            canonical.append(['table', block.get('rows') or [], block.get('text') or ''])
        elif kind == 'image':
            asset_id = str(block.get('assetId') or '')
            digest = ''
            if image_digest is not None:
                try:
                    digest = image_digest(asset_id)
                except Exception:
                    digest = ''
            canonical.append(['image', asset_id, digest])
        else:
            canonical.append(['unknown', block])
    payload = json.dumps(canonical, ensure_ascii=False, separators=(',', ':'))
    return hashlib.sha256(payload.encode('utf-8')).hexdigest()


# ---------------------------------------------------------------------------
# 隐藏协议清理（一次性与流式共用同一套分段扫描器）
# ---------------------------------------------------------------------------
#
# 设计要点：
# - 任意正文中的 ``FINEDU`` 协议起点（大小写、空格/下划线分隔、截断的前缀）都视为
#   隐藏片段；分段删除而不是整行删除，因此标记前后的正文都会保留。
# - ``FINEDU_STUDIO_META`` / ``FINEDU_SUGGESTION`` 的 JSON 负载只用于校验解析；
#   无法解析、截断、缺字段或含非法值的片段同样整体删除，绝不回显。
# - ``StudioStreamSanitizer`` 只放行已确认安全的可见前缀：可能正在成形中的标记、
#   未闭合的 JSON 负载以及尾部空白都会扣留，``finish`` 时与一次性清洗结果严格对齐。

_TOKEN_RE = re.compile(r'FINEDU(?:[ \t_\-]*[A-Za-z0-9]+)*', re.I)
_META_WORD = 'FINEDUSTUDIOMETA'
_SUGGESTION_WORD = 'FINEDUSUGGESTION'
_SUBAGENT_WORD = 'FINEDUSUBAGENT'
_STUDY_WORD = 'FINEDUSTUDY'
_MEMORY_WORD = 'FINEDUMEMORY'
_GRADE_WORD = 'FINEDUGRADE'
# 第 8 阶段：模型在追问里提出的“更正先前误判”候选（只登记预览候选，绝不直接改证据）。
_CORRECTION_WORD = 'FINEDUCORRECTION'
_HIDDEN_WORDS = (_STUDY_WORD, _MEMORY_WORD, _GRADE_WORD, _CORRECTION_WORD)
_REMOVED = '\x00'
_SKIP_H = ' \t`*_~>#-:：'
_SKIP_ALL = ' \t\r\n`*_~>#-:：'
_TRAIL_H = ' \t`*_~>#-'
_JSON_START_CHARS = '{['
_MAX_PROTOCOL_JSON = 16_000


def _normalized_token(token: str) -> str:
    return re.sub(r'[^A-Za-z0-9]', '', token or '').upper()


def _boundary_before(raw: str, pos: int) -> bool:
    if pos <= 0:
        return True
    prev = raw[pos - 1]
    return not (prev.isascii() and prev.isalnum())


def _trailing_partial_start(raw: str, start: int = 0, *, min_len: int = 1) -> int | None:
    """返回末尾 FINEDU 截断前缀的起点（仅 1..5 个字符，完整 FINEDU 由 token 处理）。"""
    n = len(raw)
    for size in range(5, min_len - 1, -1):
        if n - start < size:
            continue
        if raw[n - size:].upper() != _PARTIAL_WORD[:size]:
            continue
        pos = n - size
        if _boundary_before(raw, pos):
            return pos
    return None


_PARTIAL_WORD = 'FINEDU'

# 模型若把思考内容直接写进正文（<think>…</think> / <thinking>…</thinking>），
# 同样视为隐藏内容整体丢弃；流式侧在思考块闭合前不会放行任何字节。
_THINK_OPEN_RE = re.compile(r'<think(?:ing)?\s*>', re.I)
_THINK_CLOSE_RE = re.compile(r'</think(?:ing)?\s*>', re.I)
_THINK_START_RE = re.compile(r'<think(?:ing)?', re.I)
_THINK_TAGS = ('<think>', '<thinking>')


def _strip_think_blocks(raw: str) -> str:
    """移除成对的思考块；未闭合的思考块（截断）连同其后内容一并丢弃。"""
    if '<think' not in raw.lower():
        return raw
    out: list[str] = []
    pos = 0
    n = len(raw)
    while pos < n:
        match = _THINK_START_RE.search(raw, pos)
        if match is None:
            out.append(raw[pos:])
            break
        out.append(raw[pos:match.start()])
        tail = raw[match.end():]
        head = re.match(r'[ \t]*>', tail)
        if head is None:
            # 截断的思考开始标签：其后内容同样视为未完成的思考，整体丢弃。
            break
        close = _THINK_CLOSE_RE.search(raw, match.end() + head.end())
        if close is None:
            break
        pos = close.end()
    return ''.join(out)


def _tag_prefix_len(text: str) -> int:
    """返回 text 末尾与某个思考开始标签前缀匹配的最长长度（用于流式扣留）。"""
    lower = text.lower()
    best = 0
    for tag in _THINK_TAGS:
        max_len = min(len(lower), len(tag))
        for size in range(max_len, best, -1):
            if tag.startswith(lower[-size:]):
                best = size
                break
    return best


def _incomplete_think_start(raw: str, start: int) -> int | None:
    """返回末尾尚未闭合的 ``<think`` 开始标签位置（含缺 ``>`` 的截断形态）。"""
    idx = raw.lower().rfind('<think', start)
    if idx == -1:
        return None
    after = raw[idx + 6:].lower()
    if after.startswith('ing'):
        after = after[3:]
    if re.match(r'[ \t]*>', after):
        return None
    return idx


def _find_matching(raw: str, k: int) -> int | None:
    """从 raw[k]（'{' 或 '['）起做字符串/转义感知的括号匹配，返回闭合后的下标。"""
    n = len(raw)
    depth = 0
    in_string = False
    escaped = False
    for idx in range(k, n):
        ch = raw[idx]
        if in_string:
            if escaped:
                escaped = False
            elif ch == '\\':
                escaped = True
            elif ch == '"':
                in_string = False
            continue
        if ch == '"':
            in_string = True
        elif ch in '{[':
            depth += 1
        elif ch in '}]':
            depth -= 1
            if depth <= 0:
                return idx + 1
    return None


def _try_json(payload: str) -> Any | None:
    candidate = payload.strip(_SKIP_ALL)
    if not candidate or len(candidate) > _MAX_PROTOCOL_JSON:
        return None
    try:
        return json.loads(candidate)
    except (ValueError, RecursionError, TypeError):
        return None


def _skip_payload_ws(raw: str, k: int) -> int:
    """跳过空白、包装符与可选 json 语言标记，返回下一个有效字符下标。"""
    p = k
    n = len(raw)
    while p < n:
        ch = raw[p]
        if ch in _SKIP_ALL:
            p += 1
            continue
        if raw[p:p + 4].lower() == 'json':
            q = p + 4
            if q >= n or raw[q] in _SKIP_ALL or raw[q] in _JSON_START_CHARS:
                p = q
                continue
        break
    return p


def _consume_trailing(raw: str, close: int) -> int:
    """JSON 负载闭合后，吃掉行内包装符；若下一行是纯代码围栏行也一并吃掉。"""
    n = len(raw)
    e = close
    while e < n and raw[e] in _TRAIL_H:
        e += 1
    p = e
    while p < n and raw[p] in ' \t':
        p += 1
    if p < n and raw[p] == '\n':
        r = p + 1
        q = r
        while q < n and raw[q] in ' \t`*_~>#-':
            q += 1
        if q > r and (q >= n or raw[q] == '\n'):
            e = q + 1 if q < n else n
    return e


def _consume_payload(raw: str, j: int, *, final: bool) -> tuple[str, int, Any | None]:
    """从 token 结束处 j 起判定并消费协议负载。

    返回 ``(status, end, parsed)``；status 为 ``'ok'`` 或 ``'incomplete'``。
    非 final（流式）时，任何可能随后续输入改变含义的尾巴都返回 ``incomplete``。
    """
    n = len(raw)
    k = _skip_payload_ws(raw, j)
    if k >= n:
        return ('ok' if final else 'incomplete'), n, None
    if raw[k] not in _JSON_START_CHARS:
        # 标记行没有合法 JSON 负载：只消费到标记所在行的换行，保留后续正文行。
        nl = raw.find('\n', j)
        if nl == -1:
            return ('ok' if final else 'incomplete'), n, None
        return 'ok', nl + 1, None
    close = _find_matching(raw, k)
    if close is None:
        return ('ok' if final else 'incomplete'), n, None
    parsed = _try_json(raw[k:close])
    end = _consume_trailing(raw, close)
    return 'ok', end, parsed


def _finalize_marked(marked: str) -> str:
    kept: list[str] = []
    for line in marked.split('\n'):
        if _REMOVED in line:
            line = re.sub(r'[ \t]*\x00[\x00 \t]*', _REMOVED, line)
            parts = line.split(_REMOVED)
            built = ''
            for part in parts:
                if not part:
                    continue
                if built and not built.endswith(' ') and not part.startswith(' '):
                    built += ' '
                built += part
            line = built.strip(' \t')
            if not line:
                continue
            kept.append(line)
        else:
            kept.append(line)
    text = '\n'.join(kept)
    # 无论是否存在隐藏标记都做同样的空行折叠，保证流式预览与最终清洗结果一致。
    text = re.sub(r'\n{3,}', '\n\n', text)
    return text.strip()


def _scan_protocols(text: str) -> dict[str, Any]:
    raw = (text or '').replace('\r\n', '\n').replace('\r', '\n')
    raw = _strip_think_blocks(raw)
    out: list[str] = []
    removed = False
    meta_payloads: list[Any] = []
    suggestion_payloads: list[Any] = []
    subagent_payloads: list[Any] = []
    protocol_payloads: dict[str, list[dict[str, Any]]] = {}
    i = 0
    n = len(raw)
    while i < n:
        match = _TOKEN_RE.search(raw, i)
        if match is None:
            tail = _trailing_partial_start(raw, i, min_len=2)
            if tail is not None:
                out.append(raw[i:tail])
                out.append(_REMOVED)
                removed = True
            else:
                out.append(raw[i:])
            break
        start = match.start()
        out.append(raw[i:start])
        out.append(_REMOVED)
        removed = True
        normalized = _normalized_token(match.group(0))
        _, end, parsed = _consume_payload(raw, match.end(), final=True)
        if isinstance(parsed, dict):
            if normalized == _SUGGESTION_WORD:
                suggestion_payloads.append(parsed)
            elif normalized == _SUBAGENT_WORD:
                subagent_payloads.append(parsed)
            elif normalized == _META_WORD:
                meta_payloads.append(parsed)
            elif normalized in _HIDDEN_WORDS:
                protocol_payloads.setdefault(normalized, []).append(parsed)
        i = end if end > i else max(end, start + 1)
    return {
        'clean': _finalize_marked(''.join(out)),
        'removed': removed,
        'meta_payloads': meta_payloads,
        'suggestion_payloads': suggestion_payloads,
        'subagent_payloads': subagent_payloads,
        'protocol_payloads': protocol_payloads,
    }


def line_has_studio_meta_marker(line: str) -> bool:
    if not isinstance(line, str) or not line:
        return False
    for match in _TOKEN_RE.finditer(line):
        if _normalized_token(match.group(0)) == _META_WORD:
            return True
    return False


def line_is_partial_studio_meta(line: str) -> bool:
    if not isinstance(line, str) or not line:
        return False
    probe = line.rstrip(' \t\r\n`*_~>:：-')
    match = re.search(r'FINEDU(?:[ \t_\-]*[A-Za-z0-9]+)*$', probe, re.I)
    if match is None:
        return False
    normalized = _normalized_token(match.group(0))
    return bool(normalized) and normalized != _META_WORD and _META_WORD.startswith(normalized)


def strip_studio_meta(text: str) -> tuple[str, dict[str, Any] | None]:
    """剥离正文中全部 FINEDU 协议/``FINEDU_STUDIO_META`` 标记并校验识别 JSON。

    返回 ``(clean, meta|None)``。任何畸形、截断、非法字段或混入正文/建议的标记片段
    都不会出现在 ``clean`` 中；识别结果只保留合法的 subject/stage/topic 字段。
    """
    if not isinstance(text, str) or not text:
        return (text if isinstance(text, str) else ''), None
    scan = _scan_protocols(text)
    meta: dict[str, Any] | None = None
    for payload in scan['meta_payloads']:
        candidate = validate_protocol_meta(payload)
        if candidate is not None:
            meta = candidate
            break
    return scan['clean'], meta


_SUBAGENT_KINDS = ('design', 'exercise', 'review')
_SUBAGENT_FIELDS: dict[str, int] = {
    'title': 60, 'subject': 30, 'grade': 30, 'topic': 80,
    'brief': 1200, 'question': 3000, 'work': 3000, 'reason': 160,
}


def validate_subagent(raw: Any) -> dict[str, Any] | None:
    """校验 备课讨论 路由出的子智能体指令：kind 必填，其余为有长度上限的纯文本字段。"""
    if not isinstance(raw, dict):
        return None
    kind = raw.get('kind')
    if not isinstance(kind, str) or kind not in _SUBAGENT_KINDS:
        return None
    out: dict[str, Any] = {'kind': kind}
    for key, limit in _SUBAGENT_FIELDS.items():
        value = raw.get(key)
        if not isinstance(value, str):
            continue
        text = value.replace('\r\n', '\n').replace('\r', '\n').strip()
        if not text:
            continue
        if len(text) > limit:
            text = text[:limit].rstrip()
        if any((ord(ch) < 32 and ch not in '\n\t') or ch == '\x7f' for ch in text):
            return None
        if 'FINEDU_' in text.upper():
            return None
        out[key] = text
    if not any(out.get(key) for key in ('title', 'topic', 'brief', 'question', 'work')):
        return None
    return out


def _resolve_scan(scan: dict[str, Any], *, role: str,
                  allow_suggestion: bool | None = None) -> tuple[str, str | None, dict[str, Any] | None]:
    suggestion: str | None = None
    if allow_suggestion:
        for payload in scan['suggestion_payloads']:
            candidate = _valid_suggestion(payload)
            if candidate is not None:
                suggestion = candidate
                break
    meta: dict[str, Any] | None = None
    for payload in scan['meta_payloads']:
            candidate = validate_meta_full(payload, role)
            if candidate is not None:
                meta = candidate
                break
    return scan['clean'], suggestion, meta


def clean_studio_answer(answer: str, *, role: str = ROLE_STUDENT,
                        allow_suggestion: bool | None = None) -> tuple[str, str | None, dict[str, Any] | None]:
    """清理 studio 模型最终输出：剥离全部隐藏协议，解析建议与识别 JSON。

    返回 ``(clean_text, suggestion|None, meta|None)``。学生与教师均保留建议。
    任何畸形/截断的协议片段都不会出现在 ``clean_text`` 中。
    """
    if not isinstance(answer, str) or not answer:
        return '', None, None
    if allow_suggestion is None:
        allow_suggestion = True
    return _resolve_scan(_scan_protocols(answer), role=role, allow_suggestion=allow_suggestion)


def scan_hidden_protocols(text: str, *, role: str = ROLE_STUDENT) -> dict[str, Any]:
    """解析全部隐藏协议（含旧路径的 STUDY/MEMORY/GRADE），供 Studio 作业桥接使用。

    返回 ``{'clean','suggestion','meta','study_ops','memories','grade'}``。所有隐藏片段
    都已从 ``clean`` 中剥离；学生与教师均保留建议。任何字段都不会进入可见正文。
    """
    if not isinstance(text, str) or not text:
        return {'clean': '', 'suggestion': None, 'meta': None, 'subagent': None,
                'study_ops': [], 'memories': [], 'grade': None, 'corrections': []}
    scan = _scan_protocols(text)
    clean, suggestion, meta = _resolve_scan(scan, role=role, allow_suggestion=True)
    subagent: dict[str, Any] | None = None
    if role == ROLE_TEACHER:
        for payload in scan.get('subagent_payloads') or []:
            candidate = validate_subagent(payload)
            if candidate is not None:
                subagent = candidate
                break
    captures = scan.get('protocol_payloads') or {}
    return {
        'clean': clean,
        'suggestion': suggestion,
        'meta': meta,
        'subagent': subagent,
        'study_ops': list(captures.get(_STUDY_WORD, [])),
        'memories': list(captures.get(_MEMORY_WORD, [])),
        'grade': (captures.get(_GRADE_WORD) or [None])[0],
        'corrections': [p for p in (captures.get(_CORRECTION_WORD) or []) if isinstance(p, dict)],
    }


def raw_answer_has_protocol(answer: str) -> bool:
    """诊断/测试辅助：原始文本是否含任意 FINEDU 协议标记或截断前缀。"""
    if not isinstance(answer, str) or not answer:
        return False
    return bool(_scan_protocols(answer)['removed'])


def _stream_cut(raw: str) -> int:
    """返回 raw 中已确认可安全评估的最长前缀长度。"""
    n = len(raw)
    i = 0
    while i < n:
        # 先处理正文里的思考块：闭合前扣留，成对闭合后整体跳过（最终会被清洗掉）。
        open_match = _THINK_OPEN_RE.search(raw, i)
        token_match = _TOKEN_RE.search(raw, i)
        if open_match is not None and (token_match is None or open_match.start() < token_match.start()):
            if i == open_match.start() or open_match.start() <= i:
                close = _THINK_CLOSE_RE.search(raw, open_match.end())
                if close is None:
                    return open_match.start()
                i = close.end()
                continue
        match = _TOKEN_RE.search(raw, i)
        if match is None:
            partial = _trailing_partial_start(raw, i, min_len=1)
            cut = partial if partial is not None else n
            prefix_len = _tag_prefix_len(raw[i:cut]) if cut == n else 0
            if prefix_len:
                return cut - prefix_len
            think_hold = _incomplete_think_start(raw, i)
            if think_hold is not None and think_hold < cut:
                return think_hold
            return cut
        start = match.start()
        if match.end() >= n:
            # token 可能还在追加（如 FINEDU_STU + DIO_META），暂不放行后续内容。
            return start
        status, end, _ = _consume_payload(raw, match.end(), final=False)
        if status != 'ok' or end <= start:
            return start
        i = end
    return n


def _clean_segment(text: str) -> str:
    return _scan_protocols(text)['clean']


class StudioStreamSanitizer:
    """Studio 流式安全预览清洗器。

    ``feed(text)`` 只返回已确认安全的可见正文增量；尚未成形完的标记、未闭合 JSON
    负载、尾部空白与任何疑似隐藏片段都会被扣留。``finish()`` 返回与一次性
    ``clean_studio_answer`` 完全一致的 ``(clean, suggestion, meta)``。
    """

    def __init__(self, *, role: str = ROLE_STUDENT) -> None:
        self.role = role if role in ROLES else ROLE_STUDENT
        self._raw = ''
        self._visible = ''
        self._finished = False
        self._final: tuple[str, str | None, dict[str, Any] | None] | None = None
        self._details: dict[str, Any] | None = None

    @property
    def raw(self) -> str:
        return self._raw

    @property
    def visible(self) -> str:
        return self._visible

    @property
    def finished(self) -> bool:
        return self._finished

    def feed(self, text: str) -> str:
        if self._finished or not isinstance(text, str) or not text:
            return ''
        self._raw += text
        cut = _stream_cut(self._raw)
        if cut <= 0:
            return ''
        visible_raw = self._raw[:cut].rstrip(' \t\r\n')
        if not visible_raw:
            return ''
        preview = _clean_segment(visible_raw)
        if preview.startswith(self._visible):
            delta = preview[len(self._visible):]
            self._visible = preview
            return delta
        # 理论上不会发生；保守起见不再追加以免展示未确认内容。
        return ''

    def finish(self) -> tuple[str, str | None, dict[str, Any] | None]:
        if self._finished and self._final is not None:
            return self._final
        details = self.finish_details()
        self._final = (details['clean'], details['suggestion'], details['meta'])
        self._finished = True
        return self._final

    def finish_details(self) -> dict[str, Any]:
        """返回完整清洗结果（含 STUDy/MEMORY/GRADE 隐藏载荷），可见正文与 ``finish()`` 一致。"""
        if self._details is not None:
            return dict(self._details)
        details = scan_hidden_protocols(self._raw, role=self.role)
        self._details = details
        self._final = (details['clean'], details['suggestion'], details['meta'])
        self._finished = True
        return dict(details)



def safe_error_text(exc: BaseException, fallback: str = '生成服务暂时不可用，请稍后重试。') -> str:
    """把异常映射为固定的中文安全文案，绝不透出上游/内部细节。"""
    if isinstance(exc, StudioError):
        return exc.message
    return fallback
