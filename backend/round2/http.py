"""第二轮（Round 2）本地服务共用的 HTTP 小工具。

所有业务模块都复用这里的 JSON 读取、错误映射与存储获取方式，保证：
- 请求体大小受限（默认 1 MiB，大型文档由各模块按需放宽并说明原因）；
- 非法 JSON / 非对象请求统一抛出 ``Round2Invalid``（固定中文安全文案，不泄露原文）；
- ``Round2Error`` 统一映射为 ``{'detail': message, 'code': code}``，不返回堆栈或原文。
"""
from __future__ import annotations

import json

from starlette.requests import Request
from starlette.responses import JSONResponse

from .contracts import Round2Error, Round2Invalid

MAX_BODY_BYTES = 1024 * 1024
_BAD_BODY = '请求内容不符合要求，请检查后重试。'


async def read_json(request: Request, *, max_bytes: int = MAX_BODY_BYTES) -> dict:
    """读取并解析 JSON 对象请求体；超限或非法时抛出固定文案的校验错误。"""
    body = await request.body()
    if len(body) > max_bytes:
        raise Round2Invalid(_BAD_BODY)
    if not body.strip():
        return {}
    try:
        data = json.loads(body.decode('utf-8'))
    except (UnicodeDecodeError, ValueError):
        raise Round2Invalid(_BAD_BODY) from None
    if not isinstance(data, dict):
        raise Round2Invalid(_BAD_BODY)
    return data


def install_error_handler(app) -> None:
    """在 FastAPI 应用上注册 Round2Error 处理器（幂等）。"""
    if getattr(app.state, 'round2_error_handler', False):
        return

    @app.exception_handler(Round2Error)
    async def _round2_error(request: Request, exc: Round2Error):  # pragma: no cover - 路由级测试覆盖
        return JSONResponse(
            {'detail': exc.message, 'code': exc.code},
            status_code=exc.status,
            headers={'Cache-Control': 'no-store'},
        )

    app.state.round2_error_handler = True
