"""Studio HTTP 路由（挂载到 api.create_app 的 FastAPI 实例）。

所有路由通过调用方注入的 ``scope(request) -> StudioStore`` 解析账户角色与数据根：
在线会话取自账户上下文（root/salt），离线租约取自租约（username/salt），二者都按
账户根 / studio/<role> 隔离。教师访问任何 ``/studio/notebook*`` 均由 store 拒绝（403）。
"""
from __future__ import annotations

import asyncio
import json
from typing import Any, Awaitable, Callable

from fastapi import FastAPI, Request
from fastapi.responses import JSONResponse

from .studio import StudioStore
from .studio_core import (
    FORBIDDEN_NOTEBOOK_MESSAGE,
    STUDIO_BODY_LIMIT,
    StudioError,
    StudioForbidden,
    StudioInvalid,
    StudioPayloadTooLarge,
    VALIDATION_MESSAGE,
)

_JSON_LIMIT = 200_000
_TOO_LARGE_MESSAGE = '请求内容过大。'


async def _read_json(request: Request, *, limit: int = _JSON_LIMIT, allow_empty: bool = False) -> dict[str, Any]:
    raw = await request.body()
    if len(raw) > limit:
        raise StudioPayloadTooLarge(_TOO_LARGE_MESSAGE)
    if not raw.strip():
        if allow_empty:
            return {}
        raise StudioInvalid(VALIDATION_MESSAGE)
    try:
        data = json.loads(raw)
    except (ValueError, RecursionError):
        raise StudioInvalid(VALIDATION_MESSAGE) from None
    if not isinstance(data, dict):
        raise StudioInvalid(VALIDATION_MESSAGE)
    return data


def _student(store: StudioStore) -> StudioStore:
    if store.role != 'student':
        raise StudioForbidden(FORBIDDEN_NOTEBOOK_MESSAGE)
    return store


def add_studio_routes(
    api: FastAPI,
    scope: Callable[[Request], StudioStore],
    run: Callable[[Callable[..., Any], Any], Awaitable[Any]] | None = None,
    *,
    body_limit: int = STUDIO_BODY_LIMIT,
    attachments_lookup: Callable[[Request, list[str]], list[dict[str, Any]]] | None = None,
    delete_hook: Callable[[Request, str, str], Any] | None = None,
) -> None:
    """挂载 /studio 路由。``run(fn, *args)`` 允许调用方复用账户的线程池执行阻塞存储调用。"""
    async def call(fn: Callable[..., Any], *args: Any, **kwargs: Any) -> Any:
        if run is not None:
            return await run(fn, *args, **kwargs)
        return await asyncio.to_thread(fn, *args, **kwargs)

    # ------------------------------------------------------------------
    # 会话
    # ------------------------------------------------------------------
    @api.get('/studio/sessions')
    async def studio_list_sessions(request: Request):
        store = scope(request)
        q = request.query_params
        return await call(store.list_sessions, q.get('page'), q.get('pageSize'), q.get('query'))

    @api.post('/studio/sessions', status_code=201)
    async def studio_create_session(request: Request):
        store = scope(request)
        data = await _read_json(request, allow_empty=True)
        return await call(store.create_session, data)

    @api.get('/studio/sessions/{sid}')
    async def studio_get_session(request: Request, sid: str):
        store = scope(request)
        return await call(store.get_session, sid)

    @api.patch('/studio/sessions/{sid}')
    async def studio_patch_session(request: Request, sid: str):
        store = scope(request)
        data = await _read_json(request)
        return await call(store.patch_session, sid, data)

    @api.delete('/studio/sessions/{sid}')
    async def studio_delete_session(request: Request, sid: str):
        if delete_hook is not None:
            # 1B：原桌面删除入口统一先进入第二轮回收站（完整快照 + 旧库软删除），不再物理删除。
            return await call(delete_hook, request, 'session', sid)
        store = scope(request)
        return await call(store.delete_session, sid)

    @api.get('/studio/sessions/{sid}/turns')
    async def studio_session_turns(request: Request, sid: str):
        store = scope(request)
        q = request.query_params
        return await call(store.session_turns, sid, q.get('page'), q.get('pageSize'))

    @api.post('/studio/sessions/{sid}/turns', status_code=201)
    async def studio_start_turn(request: Request, sid: str):
        store = scope(request)
        data = await _read_json(request)
        raw_ids = data.get('attachmentIds')
        metas: list[dict[str, Any]] = []
        if raw_ids is not None:
            if (not isinstance(raw_ids, list) or len(raw_ids) > 4
                    or any(not isinstance(item, str) for item in raw_ids)):
                raise StudioInvalid(VALIDATION_MESSAGE)
            if raw_ids:
                if attachments_lookup is None:
                    raise StudioInvalid(VALIDATION_MESSAGE)
                metas = attachments_lookup(request, raw_ids)
        return await call(store.start_turn, sid, data, attachment_meta=metas)

    @api.post('/studio/sessions/{sid}/import')
    async def studio_import_turn(request: Request, sid: str):
        store = scope(request)
        data = await _read_json(request)
        data.pop('sessionId', None)
        return await call(store.import_turn, sid, data)

    @api.post('/studio/import')
    async def studio_import(request: Request):
        store = scope(request)
        data = await _read_json(request)
        return await call(store.import_any, data)

    @api.get('/studio/sessions/{sid}/export')
    async def studio_export_session(request: Request, sid: str):
        store = scope(request)
        raw = request.query_params.get('includeResults')
        if raw is None or raw == '' or raw == 'false':
            include = False
        elif raw == 'true':
            include = True
        else:
            raise StudioInvalid(VALIDATION_MESSAGE)
        return await call(store.export_session, sid, include)

    @api.get('/studio/turns/{tid}')
    async def studio_get_turn(request: Request, tid: str):
        store = scope(request)
        return await call(store.get_turn, tid)

    @api.post('/studio/turns/{tid}/fail')
    async def studio_fail_turn(request: Request, tid: str):
        store = scope(request)
        data = await _read_json(request, allow_empty=True)
        return await call(store.fail_turn, tid, data)

    # ------------------------------------------------------------------
    # 整理本（仅学生；教师 403）
    # ------------------------------------------------------------------
    @api.get('/studio/notebook/tags')
    async def studio_list_tags(request: Request):
        store = _student(scope(request))
        return await call(store.list_tags)

    @api.post('/studio/notebook/tags', status_code=201)
    async def studio_create_tag(request: Request):
        store = _student(scope(request))
        data = await _read_json(request)
        return await call(store.create_tag, data)

    @api.patch('/studio/notebook/tags/{tag_id}')
    async def studio_rename_tag(request: Request, tag_id: str):
        store = _student(scope(request))
        data = await _read_json(request)
        return await call(store.rename_tag, tag_id, data)

    @api.delete('/studio/notebook/tags/{tag_id}')
    async def studio_delete_tag(request: Request, tag_id: str):
        store = _student(scope(request))
        return await call(store.delete_tag, tag_id)

    @api.get('/studio/notebook/entries')
    async def studio_list_entries(request: Request):
        store = _student(scope(request))
        return await call(store.list_entries, dict(request.query_params))

    @api.post('/studio/notebook/entries')
    async def studio_create_entry(request: Request):
        store = _student(scope(request))
        data = await _read_json(request, limit=body_limit, allow_empty=False)
        result = await call(store.create_entry, data)
        status = 200 if result.get('duplicate') else 201
        return JSONResponse(content=result, status_code=status)

    @api.get('/studio/notebook/entries/{entry_id}')
    async def studio_get_entry(request: Request, entry_id: str):
        store = _student(scope(request))
        return await call(store.get_entry, entry_id)

    @api.patch('/studio/notebook/entries/{entry_id}')
    async def studio_patch_entry(request: Request, entry_id: str):
        store = _student(scope(request))
        data = await _read_json(request, limit=body_limit)
        return await call(store.patch_entry, entry_id, data)

    @api.delete('/studio/notebook/entries/{entry_id}')
    async def studio_delete_entry(request: Request, entry_id: str):
        store = _student(scope(request))
        if delete_hook is not None:
            return await call(delete_hook, request, 'notebook', entry_id)
        return await call(store.delete_entry, entry_id)

    @api.patch('/studio/notebook/entries/{entry_id}/mastery')
    async def studio_set_mastery(request: Request, entry_id: str):
        store = _student(scope(request))
        data = await _read_json(request)
        return await call(store.set_mastery, entry_id, data)

    @api.post('/studio/notebook/entries/{entry_id}/source')
    async def studio_entry_source(request: Request, entry_id: str):
        store = _student(scope(request))
        data = await _read_json(request)
        return await call(store.entry_source, entry_id, data)

    @api.get('/studio/notebook/meta')
    async def studio_notebook_meta(request: Request):
        store = _student(scope(request))
        return await call(store.notebook_meta)

    @api.post('/studio/notebook/assets', status_code=201)
    async def studio_upload_asset(request: Request):
        store = _student(scope(request))
        data = await _read_json(request, limit=body_limit)
        return await call(store.upload_asset, data)

    @api.get('/studio/notebook/assets/{asset_id}')
    async def studio_get_asset(request: Request, asset_id: str):
        store = _student(scope(request))
        return await call(store.get_asset, asset_id)

    @api.delete('/studio/notebook/assets/{asset_id}')
    async def studio_delete_asset(request: Request, asset_id: str):
        store = _student(scope(request))
        return await call(store.delete_asset, asset_id)
