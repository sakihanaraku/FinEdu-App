import asyncio
import secrets
from concurrent.futures import ThreadPoolExecutor
from contextlib import asynccontextmanager, suppress
from typing import Literal

import httpx
from fastapi import FastAPI, HTTPException, Request
from fastapi.exceptions import RequestValidationError
from fastapi.responses import JSONResponse
from pydantic import BaseModel, Field, field_validator

from .agent import MODEL, Scheduler
from .vault import Vault, dpapi, valid_key


class Submission(BaseModel):
    mode: Literal['tutor', 'lesson', 'quiz', 'review']
    prompt: str = Field(min_length=1, max_length=8000)

    @field_validator('prompt')
    @classmethod
    def nonempty(cls, prompt: str) -> str:
        if not prompt.strip():
            raise ValueError('Empty prompt')
        return prompt.strip()


def create_app(token: str, vault: Vault, transport=None) -> FastAPI:
    if not token:
        raise ValueError('Session token required')
    credential_lock = asyncio.Lock()
    key: bytes | None = None
    remembered = False
    load_error = False

    async def collect():
        while True:
            await asyncio.sleep(60)
            scheduler.prune()

    @asynccontextmanager
    async def lifespan(app: FastAPI):
        nonlocal key, remembered, load_error, scheduler, pool
        with ThreadPoolExecutor(max_workers=1, thread_name_prefix='vault') as pool:
            try:
                key = await asyncio.get_running_loop().run_in_executor(pool, vault.load)
                remembered = key is not None
            except (OSError, ValueError):
                load_error = True
            async with httpx.AsyncClient(transport=transport, trust_env=False,
                                         timeout=httpx.Timeout(90, connect=10),
                                         limits=httpx.Limits(max_connections=3)) as client:
                scheduler = Scheduler(client)
                reaper = asyncio.create_task(collect())
                try:
                    yield
                finally:
                    reaper.cancel()
                    with suppress(asyncio.CancelledError):
                        await reaper
                    await scheduler.cancel_all()
                    key = None

    scheduler: Scheduler
    pool: ThreadPoolExecutor
    api = FastAPI(lifespan=lifespan, docs_url=None, redoc_url=None, openapi_url=None)

    @api.middleware('http')
    async def authorize(request: Request, call_next):
        no_store = {'Cache-Control': 'no-store'}
        supplied = request.headers.get('X-FinEdu-Session', '').encode('latin1')
        if 'origin' in request.headers or not secrets.compare_digest(supplied, token.encode()):
            return JSONResponse({'detail': '拒绝访问。'}, status_code=403, headers=no_store)
        if request.method in ('PUT', 'POST'):
            limit = 4096 if request.method == 'PUT' else 100_000
            size = request.headers.get('Content-Length', '')
            # h11 prefers Transfer-Encoding over Content-Length; reject chunked bodies so the
            # declared size cap cannot be bypassed while the body is buffered.
            if ('transfer-encoding' in request.headers or not size.isdecimal()
                    or len(size) > 6 or int(size) > limit):
                return JSONResponse({'detail': '请求大小无效。'}, status_code=413, headers=no_store)
        response = await call_next(request)
        response.headers['Cache-Control'] = 'no-store'
        return response

    @api.exception_handler(RequestValidationError)
    async def invalid(request: Request, exc: RequestValidationError):
        return JSONResponse({'detail': '请检查任务类型及输入长度。'}, status_code=422)

    @api.get('/status')
    async def status():
        return dict(configured=key is not None, remembered=remembered,
                    loadError=load_error, model=MODEL)

    async def change_key(value: bytes | None, persist: bool):
        nonlocal key, remembered, load_error
        async with credential_lock:
            try:
                await asyncio.get_running_loop().run_in_executor(pool, vault.replace, value, persist)
            except OSError:
                raise HTTPException(503, '密钥存储不可用，未更改配置。') from None
            await scheduler.cancel_all()
            key, remembered, load_error = value, persist, False
            return await status()

    @api.put('/credential')
    async def configure(request: Request, remember: bool = False):
        envelope = await request.body()
        try:
            value = await asyncio.get_running_loop().run_in_executor(
                pool, lambda: dpapi(envelope, decrypt=True))
        except OSError:
            raise HTTPException(400, '密钥解密失败，请重新输入。') from None
        if not valid_key(value):
            raise HTTPException(400, '请输入有效的 Secret Key，不含空格或换行。')
        return await change_key(value, remember)

    @api.delete('/credential')
    async def forget():
        return await change_key(None, False)

    @api.post('/jobs', status_code=202)
    async def submit(data: Submission):
        async with credential_lock:
            if not key:
                raise HTTPException(409, '请先配置 DeepSeek 密钥。')
            try:
                return scheduler.submit(key, data.mode, data.prompt).view()
            except asyncio.QueueFull:
                raise HTTPException(429, '任务队列已满，请等待或取消其他任务。') from None

    @api.get('/jobs/{job_id}')
    async def query(job_id: str):
        if job_id not in scheduler.jobs:
            raise HTTPException(404, '任务不存在或已过期。')
        return scheduler.jobs[job_id].view()

    @api.delete('/jobs/{job_id}')
    async def cancel(job_id: str):
        if job_id not in scheduler.jobs:
            raise HTTPException(404, '任务不存在或已过期。')
        job = scheduler.jobs[job_id]
        await scheduler.cancel(job)
        return job.view()

    return api
