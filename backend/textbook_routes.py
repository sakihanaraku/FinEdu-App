"""HTTP routes for the teacher-only textbook workbench."""

from __future__ import annotations

import asyncio
import base64
import binascii
import json

from fastapi import HTTPException, Request
from fastapi.responses import JSONResponse

from .agent import Generation
from .textbook import MAX_NOTE, TEXTBOOK_BODY_LIMIT, TextbookError, TextbookService

SMALL_BODY = 32_768


def add_textbook_routes(api, auth, bearer, current, textbook: TextbookService, provider_for=None) -> None:
    @api.exception_handler(TextbookError)
    async def textbook_error(request: Request, exc: TextbookError):
        return JSONResponse({'detail': str(exc)}, status_code=exc.status)

    def require_teacher(request: Request):
        if auth.username(bearer(request)) != 'teacher':
            raise HTTPException(403, '教材工作台仅向教师账户开放。')
        if getattr(request.state, 'offline', None):
            raise HTTPException(403, '教材工作台需在线使用。')
        return current(request)

    async def json_body(request: Request, limit: int = SMALL_BODY) -> dict:
        raw = await request.body()
        if len(raw) > limit:
            raise HTTPException(413, '请求大小无效。')
        if not raw:
            return {}
        try:
            data = json.loads(raw)
        except (ValueError, RecursionError):
            raise HTTPException(400, '请求内容不是有效的 JSON。') from None
        if not isinstance(data, dict):
            raise HTTPException(400, '请求内容格式不正确。')
        return data

    def resolve(ctx):
        """The credential this account generates with; older callers pass the raw key."""
        if provider_for is not None:
            return provider_for(ctx)
        if not ctx.key:
            raise HTTPException(409, '请先配置 DeepSeek 密钥。')
        return ctx.key

    def generation_for(request: Request, data: dict) -> tuple:
        ctx = require_teacher(request)
        provider = resolve(ctx)
        model_id = data.get('model')
        effort = data.get('effort')
        if not isinstance(model_id, str) or not isinstance(effort, str):
            raise HTTPException(422, '请选择可用模型与思考等级。')
        model = ctx.catalog.get(model_id)
        if model is None:
            raise HTTPException(409, '所选模型不可用，请刷新模型列表。')
        if effort not in (model.levels or ('none',)):
            raise HTTPException(422, '所选模型不支持该思考等级。')
        return ctx, provider, Generation(model.id, effort, model.limit, model.context_window)

    @api.get('/textbook/projects')
    async def list_textbook_projects(request: Request):
        require_teacher(request)
        projects = await asyncio.to_thread(textbook.list_projects)
        return {'projects': projects}

    @api.post('/textbook/projects', status_code=201)
    async def create_textbook_project(request: Request):
        require_teacher(request)
        data = await json_body(request)
        project = await asyncio.to_thread(
            textbook.create_project, data.get('title', ''), data.get('subject', ''),
            data.get('audience', ''), data.get('requirements', ''))
        return project

    @api.get('/textbook/projects/{project_id}')
    async def get_textbook_project(request: Request, project_id: str):
        require_teacher(request)
        return await asyncio.to_thread(textbook.get_project, project_id)

    @api.post('/textbook/projects/{project_id}/materials')
    async def upload_textbook_material(request: Request, project_id: str):
        require_teacher(request)
        raw = await request.body()
        if len(raw) > TEXTBOOK_BODY_LIMIT:
            raise HTTPException(413, '请求大小无效。')
        try:
            data = json.loads(raw)
        except (ValueError, RecursionError):
            raise HTTPException(400, '请检查材料内容和编码。') from None
        if not isinstance(data, dict) or not isinstance(data.get('data'), str):
            raise HTTPException(400, '请检查材料内容和编码。')
        try:
            blob = base64.b64decode(data['data'], validate=True)
        except (ValueError, binascii.Error):
            raise HTTPException(400, '请检查材料内容和编码。') from None
        return await asyncio.to_thread(textbook.add_material, project_id, data.get('name'), blob)

    @api.post('/textbook/projects/{project_id}/stages/{stage}/start')
    async def start_textbook_stage(request: Request, project_id: str, stage: str):
        data = await json_body(request)
        ctx, provider, generation = generation_for(request, data)
        return await textbook.start_stage(project_id, stage, provider, generation)

    @api.post('/textbook/projects/{project_id}/stages/{stage}/decision')
    async def decide_textbook_stage(request: Request, project_id: str, stage: str):
        require_teacher(request)
        data = await json_body(request)
        return await asyncio.to_thread(
            textbook.decide_stage, project_id, stage, data.get('decision', ''), data.get('note', ''))

    @api.post('/textbook/projects/{project_id}/chapters/start')
    async def start_textbook_chapters(request: Request, project_id: str):
        data = await json_body(request)
        ctx, provider, generation = generation_for(request, data)
        return await textbook.start_chapters(project_id, provider, generation)

    @api.post('/textbook/projects/{project_id}/chapters/{chapter_id}/start')
    async def start_textbook_chapter(request: Request, project_id: str, chapter_id: str):
        data = await json_body(request)
        ctx, provider, generation = generation_for(request, data)
        feedback = data.get('feedback')
        if feedback is not None and not isinstance(feedback, str):
            raise HTTPException(400, '修改意见格式不正确。')
        if isinstance(feedback, str) and len(feedback) > MAX_NOTE:
            raise HTTPException(422, f'修改意见不能超过 {MAX_NOTE} 字。')
        return await textbook.start_chapter(
            project_id, chapter_id, provider, generation, feedback=feedback)

    @api.post('/textbook/projects/{project_id}/chapters/{chapter_id}/decision')
    async def decide_textbook_chapter(request: Request, project_id: str, chapter_id: str):
        require_teacher(request)
        data = await json_body(request)
        return await asyncio.to_thread(
            textbook.decide_chapter, project_id, chapter_id, data.get('decision', ''),
            data.get('note', ''))

    @api.post('/textbook/projects/{project_id}/export')
    async def export_textbook_project(request: Request, project_id: str):
        require_teacher(request)
        return await asyncio.to_thread(textbook.export_markdown, project_id)
