"""第二轮共用契约：固定安全文案、错误类型、ID 与时间工具。

所有对外错误只暴露固定中文文案，绝不包含数据原文或凭据。
"""
from __future__ import annotations

import re
import uuid
from datetime import datetime, timedelta, timezone

# 第二轮所有新增对象共用的身份/角色/状态常量
ROLE_STUDENT = 'student'
ROLE_TEACHER = 'teacher'
ROLES = (ROLE_STUDENT, ROLE_TEACHER)

# 默认回收站保留天数（Plan 1B：默认 30 天）
TRASH_RETENTION_DAYS = 30

_INVALID_MESSAGE = '请求内容不符合要求，请检查后重试。'
_FORBIDDEN_MESSAGE = '当前账户无权执行此操作。'
_NOT_FOUND_MESSAGE = '未找到对应记录，可能已被删除或不属于当前账户。'
_CONFLICT_MESSAGE = '记录已发生变化，请刷新后重试。'
_GONE_MESSAGE = '该记录已超过保留期限或已被彻底删除，无法恢复。'
_UNAVAILABLE_MESSAGE = '本地数据暂时无法读取或保存，请稍后重试。'


class Round2Error(Exception):
    """业务错误基类：携带 HTTP 状态与固定安全文案。"""

    status = 400
    code = 'round2_error'
    message = _INVALID_MESSAGE

    def __init__(self, message: str | None = None, *, code: str | None = None):
        self.message = message or type(self).message
        if code:
            self.code = code
        super().__init__(self.message)


class Round2Invalid(Round2Error):
    status = 422
    code = 'invalid'
    message = _INVALID_MESSAGE


class Round2Forbidden(Round2Error):
    status = 403
    code = 'forbidden'
    message = _FORBIDDEN_MESSAGE


class Round2NotFound(Round2Error):
    status = 404
    code = 'not_found'
    message = _NOT_FOUND_MESSAGE


class Round2Conflict(Round2Error):
    status = 409
    code = 'conflict'
    message = _CONFLICT_MESSAGE


class Round2Gone(Round2Error):
    status = 410
    code = 'gone'
    message = _GONE_MESSAGE


class Round2Unavailable(Round2Error):
    status = 503
    code = 'unavailable'
    message = _UNAVAILABLE_MESSAGE


# ---------------------------------------------------------------------------
# 时间：统一 UTC ISO-8601（带 Z），可按传入 now 注入以便测试
# ---------------------------------------------------------------------------
def utcnow() -> datetime:
    return datetime.now(timezone.utc)


def iso(moment: datetime | None = None) -> str:
    moment = moment or utcnow()
    if moment.tzinfo is None:
        moment = moment.replace(tzinfo=timezone.utc)
    return moment.astimezone(timezone.utc).isoformat().replace('+00:00', 'Z')


def parse_iso(value: object) -> datetime | None:
    if not isinstance(value, str) or not value.strip():
        return None
    text = value.strip()
    if text.endswith('Z'):
        text = text[:-1] + '+00:00'
    try:
        moment = datetime.fromisoformat(text)
    except ValueError:
        return None
    if moment.tzinfo is None:
        moment = moment.replace(tzinfo=timezone.utc)
    return moment.astimezone(timezone.utc)


def plus_days(moment: datetime, days: int) -> datetime:
    return moment + timedelta(days=days)


# ---------------------------------------------------------------------------
# ID 与校验
# ---------------------------------------------------------------------------
_ID_PATTERN = re.compile(r'^[A-Za-z0-9][A-Za-z0-9_.:-]{0,95}$')


def new_id(prefix: str) -> str:
    return f'{prefix}_{uuid.uuid4().hex}'


def valid_id(value: object, *, max_length: int = 96) -> bool:
    return isinstance(value, str) and len(value) <= max_length and bool(_ID_PATTERN.match(value))


def require_id(value: object, *, name: str = 'id') -> str:
    if not valid_id(value):
        raise Round2Invalid()
    return str(value)


def require_text(value: object, *, name: str = 'text', max_length: int = 20_000, allow_empty: bool = False) -> str:
    """校验并返回字符串；不做隐式改写，错误统一为固定文案。"""
    if not isinstance(value, str):
        raise Round2Invalid()
    if len(value) > max_length:
        raise Round2Invalid()
    text = value.strip()
    if not allow_empty and not text:
        raise Round2Invalid()
    return value if allow_empty else text


def require_int(value: object, *, minimum: int | None = None, maximum: int | None = None) -> int:
    if isinstance(value, bool) or not isinstance(value, int):
        raise Round2Invalid()
    if minimum is not None and value < minimum:
        raise Round2Invalid()
    if maximum is not None and value > maximum:
        raise Round2Invalid()
    return value


def require_list(value: object, *, max_items: int = 200) -> list:
    if not isinstance(value, list) or len(value) > max_items:
        raise Round2Invalid()
    return value


def require_dict(value: object) -> dict:
    if not isinstance(value, dict):
        raise Round2Invalid()
    return value


def require_bool(value: object) -> bool:
    if not isinstance(value, bool):
        raise Round2Invalid()
    return value


def require_choice(value: object, choices: tuple[str, ...] | list[str] | set[str]) -> str:
    if not isinstance(value, str) or value not in choices:
        raise Round2Invalid()
    return value


def safe_text(value: object, *, max_length: int = 20_000) -> str:
    """给非关键展示字段使用：非字符串或超长即拒绝，而不是静默截断。"""
    return require_text(value, max_length=max_length, allow_empty=True)


def public_meta(doc: dict, *, keys: tuple[str, ...] = ('id', 'updatedAt', 'createdAt')) -> dict:
    return {key: doc[key] for key in keys if key in doc}
