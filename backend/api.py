import asyncio
import base64
import hashlib
import json
import os
import secrets
from concurrent.futures import ThreadPoolExecutor
from contextlib import asynccontextmanager, suppress
from dataclasses import dataclass, field
from typing import Literal

import httpx
from fastapi import FastAPI, HTTPException, Request
from fastapi.exceptions import RequestValidationError
from fastapi.responses import JSONResponse
from pydantic import BaseModel, Field, StrictBool, field_validator, model_validator

from .accounts import (DEMO_ACCOUNTS, KEY_INVALID_MESSAGE, AccountStore, AlreadyRegistered, Auth,
                       InvalidPassword, Locked, RegistrationError, Unavailable, derive_secret_entropy,
                       parse_password, seal_credential, unseal_credential)
from .agent import MAX_GENERATION_REQUESTS, AgentError, Generation, Model, Scheduler, list_models
from .memory import KIND_LABELS, KINDS, MemoryClient, MemoryFailure, MemoryMCPServer, StorageFailure
from .sharing import SharingService, add_sharing_routes
from .study import StudyError, apply_study_ops, read_archive
from .vault import Vault, dpapi, valid_key
from .workspace import STORAGE_ERRORS, Workspace

# Account endpoints that answer before a bearer token exists.
AUTH_FREE = ('/auth/state', '/auth/login', '/auth/register')
# The DeepSeek key has no UI: it comes from the environment and is sealed per account.
SECRET_ENV = 'FINEDU_DEEPSEEK_KEY'
PASSWORD_RULE = '密码长度需为 1–128 位，且不含控制字符。'
ACCOUNT_UNAVAILABLE = '账户数据不可用，请检查本地账户数据库。'
KEY_BUSY = '有任务正在生成，请等待结束后再更换密钥。'
KEY_MISSING = '尚未配置密钥。'
KEY_REQUEST_INVALID = '请检查请求内容。'
KEY_BODY_LIMIT = 8192
MASK_CHARS = 8


def mask_key(key: bytes | None) -> str | None:
    """Reveal only the first six characters; a fixed mask never leaks the real length."""
    if not key:
        return None
    return key[:6].decode('ascii', 'replace') + '•' * MASK_CHARS


@dataclass
class AccountContext:
    key: bytes | None = field(repr=False)
    load_error: bool
    sealed: bool
    source: str
    updated_at: str | None
    workspace: Workspace | None
    catalog: dict[str, Model] = field(default_factory=dict)
    demo: bool = False


class HistoryMessage(BaseModel):
    role: Literal['user', 'assistant']
    content: str = Field(min_length=1, max_length=8000)


class Submission(BaseModel):
    mode: Literal['tutor', 'lesson', 'quiz', 'review', 'coach']
    prompt: str = Field(min_length=1, max_length=8000)
    model: str = Field(min_length=1, max_length=128)
    effort: str = Field(min_length=1, max_length=128)
    history: list[HistoryMessage] = Field(default_factory=list, max_length=24)
    workflow: StrictBool = False
    confirmSend: StrictBool = False

    @field_validator('prompt')
    @classmethod
    def nonempty(cls, prompt: str) -> str:
        if not prompt.strip():
            raise ValueError('Empty prompt')
        return prompt.strip()

    @model_validator(mode='after')
    def validate_mode_options(self):
        # Delegation does not turn a one-shot lesson into a conversation.
        if self.history and self.mode not in ('tutor', 'coach'):
            raise ValueError('History requires a conversation')
        if self.workflow and self.mode not in ('tutor', 'coach', 'lesson'):
            raise ValueError('Delegation unavailable for this mode')
        return self


def create_app(token: str, vault: Vault, transport=None,
               accounts: AccountStore | None = None) -> FastAPI:
    if not token:
        raise ValueError('Session token required')
    auth = Auth(accounts or AccountStore())
    sharing = SharingService(auth.store.path.parent / 'sharing')
    account_lock = asyncio.Lock()
    credential_lock = asyncio.Lock()
    catalog_lock = asyncio.Lock()
    contexts: dict[str, AccountContext] = {}

    async def collect():
        while True:
            await asyncio.sleep(60)
            scheduler.prune()
            async with sharing.lock:
                sharing.cleanup()

    @asynccontextmanager
    async def lifespan(app: FastAPI):
        nonlocal scheduler, pool
        with ThreadPoolExecutor(max_workers=1, thread_name_prefix='vault') as pool:
            # The DeepSeek key stays sealed until a login supplies the password-derived entropy.
            await asyncio.get_running_loop().run_in_executor(pool, auth.load)
            await asyncio.get_running_loop().run_in_executor(pool, sharing.load)
            async with httpx.AsyncClient(transport=transport, trust_env=False,
                                         timeout=httpx.Timeout(10, read=1800),
                                         limits=httpx.Limits(max_connections=MAX_GENERATION_REQUESTS + 1)) as client:
                scheduler = Scheduler(client)
                reaper = asyncio.create_task(collect())
                try:
                    yield
                finally:
                    reaper.cancel()
                    with suppress(asyncio.CancelledError):
                        await reaper
                    await scheduler.cancel_all()
                    contexts.clear()

    scheduler: Scheduler
    pool: ThreadPoolExecutor
    api = FastAPI(lifespan=lifespan, docs_url=None, redoc_url=None, openapi_url=None)

    @api.middleware('http')
    async def authorize(request: Request, call_next):
        no_store = {'Cache-Control': 'no-store'}
        supplied = request.headers.get('X-FinEdu-Session', '').encode('latin1')
        if 'origin' in request.headers or not secrets.compare_digest(supplied, token.encode()):
            return JSONResponse({'detail': '拒绝访问。'}, status_code=403, headers=no_store)
        key_route = request.url.path in ('/key', '/key/test')
        if request.method in ('PUT', 'POST') or (request.method == 'DELETE' and request.url.path == '/key'):
            auth_route = request.url.path.startswith('/auth/')
            if key_route:
                limit = KEY_BODY_LIMIT
            elif request.method == 'PUT' or auth_route:
                limit = 4096
            else:
                limit = 200_000
            size = request.headers.get('Content-Length', '')
            # h11 prefers Transfer-Encoding over Content-Length; reject chunked bodies so the
            # declared size cap cannot be bypassed while the body is buffered.
            if ('transfer-encoding' in request.headers or not size.isdecimal()
                    or len(size) > 6 or int(size) > limit):
                return JSONResponse({'detail': '请求大小无效。'}, status_code=413, headers=no_store)
        # The process session only proves the caller is this app; the account token proves the
        # user behind it. Everything except the three sign-in routes needs both.
        if request.url.path not in AUTH_FREE and not auth.verify(
                request.headers.get('X-FinEdu-Auth', '').encode('utf-8')):
            return JSONResponse({'detail': '请先登录。'}, status_code=401, headers=no_store)
        response = await call_next(request)
        response.headers['Cache-Control'] = 'no-store'
        return response

    @api.exception_handler(RequestValidationError)
    async def invalid(request: Request, exc: RequestValidationError):
        return JSONResponse({'detail': '请检查任务类型、输入长度、对话历史及所选模型参数。'}, status_code=422)

    def bearer(request: Request) -> bytes:
        return request.headers.get('X-FinEdu-Auth', '').encode('utf-8')

    add_sharing_routes(api, auth, bearer, sharing)

    @api.get('/auth/state')
    async def auth_state(request: Request):
        return await asyncio.get_running_loop().run_in_executor(pool, auth.state, bearer(request))

    async def read_password(envelope: bytes) -> bytes:
        # The desktop app wraps the password with DPAPI, so it never crosses the loopback socket
        # in the clear; the envelope is capped at 4096 bytes by the middleware.
        try:
            value = await asyncio.get_running_loop().run_in_executor(
                pool, lambda: dpapi(envelope, decrypt=True))
        except OSError:
            raise HTTPException(400, '密码解密失败，请重新输入。') from None
        text = parse_password(value)
        if text is None:
            raise HTTPException(400, PASSWORD_RULE)
        return text.encode('utf-8')

    def decode_envelope(text: str, message: str) -> bytes:
        try:
            return base64.b64decode(text, validate=True)
        except (ValueError, RecursionError):
            raise HTTPException(400, message) from None

    async def limited_json(request: Request, *, allow_empty=False) -> dict:
        raw = await request.body()
        if len(raw) > KEY_BODY_LIMIT:
            raise HTTPException(413, '请求大小无效。')
        if not raw.strip():
            if allow_empty:
                return {}
            raise HTTPException(400, KEY_REQUEST_INVALID)
        try:
            data = json.loads(raw)
        except (ValueError, RecursionError):
            raise HTTPException(400, KEY_REQUEST_INVALID) from None
        if not isinstance(data, dict):
            raise HTTPException(400, KEY_REQUEST_INVALID)
        return data

    async def read_secret_key(text: str) -> bytes:
        blob = decode_envelope(text, KEY_INVALID_MESSAGE)
        try:
            value = await asyncio.get_running_loop().run_in_executor(
                pool, lambda: dpapi(blob, decrypt=True))
        except (OSError, ValueError):
            raise HTTPException(400, KEY_INVALID_MESSAGE) from None
        if not valid_key(value):
            raise HTTPException(400, KEY_INVALID_MESSAGE)
        return value

    async def verify_account_password(username: str, password: bytes) -> bytes:
        try:
            async with account_lock:
                return await asyncio.get_running_loop().run_in_executor(
                    pool, auth.verify_password, username, password)
        except InvalidPassword:
            raise HTTPException(401, '当前密码不正确。') from None
        except Locked:
            raise HTTPException(429, '登录尝试过多，请稍后再试。') from None
        except Unavailable:
            raise HTTPException(503, ACCOUNT_UNAVAILABLE) from None

    def active_job(username: str) -> bool:
        return any(job.owner == username and job.finished is None for job in scheduler.jobs.values())

    def status_payload(ctx: AccountContext) -> dict:
        return {'configured': ctx.key is not None, 'loadError': ctx.load_error, 'stored': ctx.sealed,
                'masked': mask_key(ctx.key), 'source': ctx.source, 'updatedAt': ctx.updated_at,
                'demo': ctx.demo}

    @api.post('/auth/register', status_code=201)
    async def register(request: Request):
        base_keys = {'username', 'email', 'password'}
        try:
            data = await request.json()
            if (not isinstance(data, dict) or set(data) not in (base_keys, base_keys | {'key'})
                    or not all(isinstance(v, str) for v in data.values())):
                raise ValueError
            envelope = base64.b64decode(data['password'], validate=True)
        except (ValueError, RecursionError):
            raise HTTPException(400, '请检查注册信息。') from None
        password = await read_password(envelope)
        key_text = data.get('key')
        key = None
        if isinstance(key_text, str) and key_text.strip():
            key = await read_secret_key(key_text)
        username = data['username'].strip()
        try:
            await asyncio.get_running_loop().run_in_executor(
                pool, auth.register, username, data['email'].strip(), password, key)
        except AlreadyRegistered as exc:
            raise HTTPException(409, str(exc)) from None
        except RegistrationError as exc:
            raise HTTPException(400, str(exc)) from None
        except Unavailable:
            raise HTTPException(503, ACCOUNT_UNAVAILABLE) from None
        return {'username': username}

    def resolve_secret(username: str, password: bytes, salt: bytes, storage) -> tuple:
        """Resolve the key for this login in the fixed order: database, tombstone, env, legacy.

        Runs on the worker thread; failures never include the key material.
        """
        try:
            row = auth.store.get_credential(username)
        except STORAGE_ERRORS:
            return None, True, False, 'none', None
        if row is not None:
            updated = row['updated_at']
            encrypted = row['encrypted_key']
            if encrypted is None:
                # A tombstone blocks the environment variable and any leftover legacy file.
                return None, False, False, 'none', updated
            try:
                value = unseal_credential(encrypted, password, salt)
            except STORAGE_ERRORS:
                return None, True, False, 'none', updated
            return value, False, True, 'database', updated
        supplied = os.environ.get(SECRET_ENV, '').encode('utf-8')
        if supplied:
            if not valid_key(supplied):
                return None, True, False, 'none', None
            # Session-only: never written to the database, never migrates the legacy file.
            return supplied, False, False, 'environment', None
        entropy = derive_secret_entropy(password, salt)
        try:
            value = storage.load(entropy)
        except STORAGE_ERRORS:
            return None, True, False, 'none', None
        if value is None:
            return None, False, False, 'none', None
        if not valid_key(value):
            return None, True, False, 'none', None
        try:
            encrypted = seal_credential(value, password, salt)
            updated = auth.store.set_credential(username, encrypted)
            stored_row = auth.store.get_credential(username)
            if stored_row is None or stored_row['encrypted_key'] is None:
                raise ValueError('Credential verification failed')
            check = unseal_credential(stored_row['encrypted_key'], password, salt)
            if not secrets.compare_digest(check, value):
                raise ValueError('Credential verification failed')
        except STORAGE_ERRORS:
            return None, True, False, 'none', None
        try:
            # Delete the legacy file only after the database copy was read back successfully.
            storage.replace(None, entropy)
        except (OSError, ValueError):
            pass  # The database row wins on every later login; a stale legacy file is ignored.
        return value, False, True, 'migrated', stored_row['updated_at']

    async def drop_context(username: str):
        contexts.pop(username, None)
        await asyncio.gather(*(scheduler.cancel(job, shutdown=True) for job in scheduler.jobs.values()
                               if job.owner == username and job.task))

    async def prune_contexts():
        active = {name for name, _ in auth.tokens.values()}
        for name in contexts.keys() - active:
            await drop_context(name)

    async def bind_secret(username: str, password: bytes, salt: bytes) -> str | None:
        """Resolve the DeepSeek key for this login and bind it to the account context."""
        root = auth.store.path.parent
        profile = None
        storage = vault
        if username not in DEMO_ACCOUNTS:
            # Never use a user-chosen name as a Windows directory component.
            profile = hashlib.sha256(salt).hexdigest()[:32]
            root = root / 'profiles' / profile
            storage = Vault(root / 'secret.dpapi')
        async with credential_lock:
            # PBKDF2, DPAPI, SQLite and the legacy file all stay on the worker thread.
            value, failed, stored, source, updated_at = await asyncio.get_running_loop().run_in_executor(
                pool, resolve_secret, username, password, salt, storage)
            await prune_contexts()
            previous = contexts.get(username)
            workspace = None if username == 'teacher' else Workspace(root, salt)
            if previous and previous.workspace and workspace and previous.workspace.entropy == workspace.entropy:
                workspace = previous.workspace
            if previous and (previous.key != value or previous.workspace is not workspace):
                await drop_context(username)
            # A catalog can be reused only for the very same provider credential.
            catalog = next((c.catalog for c in contexts.values() if value and c.key == value and c.catalog), {})
            contexts[username] = AccountContext(value, failed, stored, source, updated_at,
                                                workspace, catalog, username in DEMO_ACCOUNTS)
        return profile

    def current(request: Request) -> AccountContext:
        name = auth.username(bearer(request))
        if not name or name not in contexts:
            raise HTTPException(401, '请先登录。')
        return contexts[name]

    @api.post('/auth/login')
    async def login(request: Request):
        username = request.query_params.get('username', '')
        password = await read_password(await request.body())
        async with account_lock:
            try:
                token, salt = await asyncio.get_running_loop().run_in_executor(
                    pool, auth.login, username, password)
            except InvalidPassword:
                raise HTTPException(401, '账号或密码不正确。') from None
            except Locked:
                raise HTTPException(429, '登录尝试过多，请稍后再试。') from None
            except Unavailable:
                raise HTTPException(503, ACCOUNT_UNAVAILABLE) from None
            profile = await bind_secret(username, password, salt)
            return {'token': token, 'username': username, 'profile': profile}

    @api.delete('/auth/logout')
    async def logout(request: Request):
        await sharing.revoke_session(bearer(request))
        async with account_lock, credential_lock:
            auth.logout(bearer(request))
            await prune_contexts()
        return {'authenticated': False}

    @api.get('/status')
    async def status(request: Request):
        # stored tells the UI whether the key survives the next login, not just this session.
        return status_payload(current(request))

    @api.put('/key')
    async def put_key(request: Request):
        data = await limited_json(request)
        if set(data) != {'password', 'key'} or not all(isinstance(v, str) for v in data.values()):
            raise HTTPException(400, KEY_REQUEST_INVALID)
        current(request)
        username = auth.username(bearer(request))
        if not username:
            raise HTTPException(401, '请先登录。')
        envelope = decode_envelope(data['password'], '密码解密失败，请重新输入。')
        password = await read_password(envelope)
        salt = await verify_account_password(username, password)
        key = await read_secret_key(data['key'])

        def save_key() -> str:
            encrypted = seal_credential(key, password, salt)
            return auth.store.set_credential(username, encrypted)

        async with credential_lock:
            if active_job(username):
                raise HTTPException(409, KEY_BUSY)
            try:
                updated_at = await asyncio.get_running_loop().run_in_executor(pool, save_key)
            except STORAGE_ERRORS:
                raise HTTPException(503, ACCOUNT_UNAVAILABLE) from None
            previous = contexts.get(username)
            if previous is None:
                raise HTTPException(401, '请先登录。')
            contexts[username] = AccountContext(key, False, True, 'database', updated_at,
                                                previous.workspace, {}, username in DEMO_ACCOUNTS)
            return status_payload(contexts[username])

    @api.delete('/key')
    async def delete_key(request: Request):
        data = await limited_json(request)
        if set(data) != {'password'} or not all(isinstance(v, str) for v in data.values()):
            raise HTTPException(400, KEY_REQUEST_INVALID)
        current(request)
        username = auth.username(bearer(request))
        if not username:
            raise HTTPException(401, '请先登录。')
        envelope = decode_envelope(data['password'], '密码解密失败，请重新输入。')
        password = await read_password(envelope)
        await verify_account_password(username, password)
        async with credential_lock:
            if active_job(username):
                raise HTTPException(409, KEY_BUSY)
            try:
                updated_at = await asyncio.get_running_loop().run_in_executor(
                    pool, auth.store.remove_credential, username)
            except STORAGE_ERRORS:
                raise HTTPException(503, ACCOUNT_UNAVAILABLE) from None
            previous = contexts.get(username)
            if previous is None:
                raise HTTPException(401, '请先登录。')
            contexts[username] = AccountContext(None, False, False, 'none', updated_at,
                                                previous.workspace, {}, username in DEMO_ACCOUNTS)
            return status_payload(contexts[username])

    @api.post('/key/test')
    async def test_key(request: Request):
        data = await limited_json(request, allow_empty=True)
        if set(data) - {'key'} or not all(isinstance(v, str) for v in data.values()):
            raise HTTPException(400, KEY_REQUEST_INVALID)
        text = data.get('key')
        if isinstance(text, str) and text.strip():
            key = await read_secret_key(text)
        else:
            key = current(request).key
            if not key:
                raise HTTPException(400, KEY_MISSING)
        try:
            async with asyncio.timeout(9):
                fetched = await list_models(scheduler.client, key)
        except AgentError as exc:
            message = str(exc)
            if message == '密钥无效，请检查环境变量后重启。':
                message = '密钥无效，请检查密钥后重试。'
            return {'ok': False, 'message': message, 'models': 0}
        except (TimeoutError, httpx.HTTPError, ValueError):
            return {'ok': False, 'message': '无法连接 DeepSeek 服务，请检查网络后重试。', 'models': 0}
        return {'ok': True, 'message': f'连接正常，可用模型 {len(fetched)} 个。', 'models': len(fetched)}

    @api.get('/models')
    async def models(request: Request):
        async with catalog_lock:
            ctx = current(request)
            if not ctx.key:
                raise HTTPException(409, '请先配置 DeepSeek 密钥。')
            try:
                async with asyncio.timeout(9):
                    fetched = await list_models(scheduler.client, ctx.key)
            except AgentError as exc:
                raise HTTPException(502, str(exc)) from None
            except (TimeoutError, httpx.HTTPError, ValueError):
                raise HTTPException(502, '无法读取 DeepSeek 模型列表，请刷新重试。') from None
            if current(request) is not ctx:
                raise HTTPException(409, '密钥已变更，请刷新模型列表。')
            ctx.catalog = fetched
        return {'models': [
            {'id': m.id, 'name': m.name, 'levels': list(m.levels),
             'defaultLevel': m.default_level, 'limit': m.limit, 'contextWindow': m.context_window}
            for m in fetched.values()
        ]}

    def student_workspace(request: Request) -> Workspace:
        workspace = current(request).workspace
        if workspace is None:
            raise HTTPException(403, '仅学生账户可访问学习工作区。')
        return workspace

    @api.get('/workspace')
    async def progress(request: Request, end: int = 0):
        store = student_workspace(request)
        if not 0 <= end <= 2_147_483_647:
            raise HTTPException(422, '无效的轮次。')
        # A publish can commit between the SQLite snapshot and the return to the event loop.
        # In that case let the desktop fetch one more snapshot before it stops polling.
        pending = bool(store.generating)
        try:
            data = await asyncio.to_thread(store.snapshot, end)
        except STORAGE_ERRORS:
            raise HTTPException(503, '无法读取学习工作区，请检查本地数据。') from None
        return dict(**data, generating=pending or bool(store.generating))

    def memory_client(store: Workspace) -> MemoryClient:
        # The learning memory runs as an in-process MCP server over the same DPAPI-protected store.
        return MemoryClient(MemoryMCPServer(store))

    @api.get('/workspace/memories')
    async def list_memories(request: Request):
        store = student_workspace(request)
        try:
            data = await asyncio.to_thread(memory_client(store).recall, '', limit=200)
        except StorageFailure:
            raise HTTPException(503, '无法读取学习记忆，请检查本地数据。') from None
        except MemoryFailure as exc:
            raise HTTPException(503, str(exc)) from None
        entries = data['entries']
        by_kind = {kind: 0 for kind in KINDS}
        by_subject: dict[str, int] = {}
        for entry in entries:
            by_kind[entry['kind']] = by_kind.get(entry['kind'], 0) + 1
            if entry['subject']:
                by_subject[entry['subject']] = by_subject.get(entry['subject'], 0) + 1
        # corrupt counts stored rows that could not be decrypted and were skipped, so damage stays visible.
        return dict(entries=entries, total=len(entries), byKind=by_kind, byKindLabels=KIND_LABELS,
                    bySubject=dict(sorted(by_subject.items(), key=lambda item: (-item[1], item[0]))),
                    corrupt=data.get('corrupt', 0))

    @api.delete('/workspace/memories/{memory_id}')
    async def remove_memory(request: Request, memory_id: str):
        store = student_workspace(request)
        try:
            return await asyncio.to_thread(memory_client(store).forget, memory_id)
        except StorageFailure:
            raise HTTPException(503, '学习记忆删除失败，请检查本地数据。') from None
        except MemoryFailure as exc:
            message = str(exc)
            if message == '未找到这条记忆，可能已删除。':
                raise HTTPException(404, message) from None
            raise HTTPException(422, message) from None

    @api.get('/study/archive')
    async def study_archive(request: Request):
        store = student_workspace(request)
        try:
            return await asyncio.to_thread(read_archive, store.root)
        except (StudyError,) + STORAGE_ERRORS:
            raise HTTPException(503, '无法读取学习档案，请检查本地数据。') from None

    @api.post('/jobs', status_code=202)
    async def submit(request: Request, data: Submission):
        async with credential_lock:
            owner = auth.username(bearer(request))
            if not owner:
                raise HTTPException(401, '请先登录。')
            ctx = current(request)
            if data.mode == 'coach' and ctx.workspace is None:
                raise HTTPException(403, '仅学生账户可使用学习教练。')
            if data.mode == 'coach' and not data.confirmSend:
                raise HTTPException(409, '请先确认向模型发送本轮学习资料。')
            if data.mode == 'lesson' and data.workflow and owner != 'teacher':
                raise HTTPException(403, '仅教师账户可使用备课自动委派。')
            if not ctx.key:
                raise HTTPException(409, '请先配置 DeepSeek 密钥。')
            model = ctx.catalog.get(data.model)
            if model is None:
                raise HTTPException(409, '所选模型不可用，请刷新模型列表。')
            # 'none' is only an internal fallback when the provider lists no levels.
            if data.effort not in (model.levels or ('none',)):
                raise HTTPException(422, '所选模型不支持该思考等级。')
            total_chars = len(data.prompt) + sum(len(m.content) for m in data.history)
            if total_chars > 28_000:
                raise HTTPException(422, '对话上下文过长，请新建对话。')
            try:
                return scheduler.submit(
                    ctx.key, data.mode, data.prompt,
                    Generation(model.id, data.effort, model.limit),
                    history=[{'role': m.role, 'content': m.content} for m in data.history],
                    workflow=data.workflow,
                    owner=owner, workspace=ctx.workspace).view()
            except asyncio.QueueFull:
                raise HTTPException(429, '任务队列已满，请等待或取消其他任务。') from None

    def owned_job(request: Request, job_id: str):
        job = scheduler.jobs.get(job_id)
        if job is None or job.owner != auth.username(bearer(request)):
            raise HTTPException(404, '任务不存在或已过期。')
        return job

    @api.get('/jobs/{job_id}')
    async def query(request: Request, job_id: str):
        return owned_job(request, job_id).view()

    @api.post('/jobs/{job_id}/archive/{decision}')
    async def decide_archive(request: Request, job_id: str, decision: Literal['approve', 'reject']):
        store = student_workspace(request)
        job = owned_job(request, job_id)
        if job.state != 'completed' or not job.drafts:
            raise HTTPException(409, '没有待确认的档案变更。')
        # Claim the exact batch before yielding: a second request cannot replay or replace the draft.
        drafts, job.drafts = job.drafts, []
        if decision == 'approve':
            try:
                applied = await asyncio.to_thread(apply_study_ops, store.root, drafts)
            except (StudyError,) + STORAGE_ERRORS:
                applied = []
            if len(applied) != len(drafts):
                raise HTTPException(503, '部分档案未能保存，请核对学习档案后重新生成。')
        return job.view()

    @api.delete('/jobs/{job_id}')
    async def cancel(request: Request, job_id: str):
        job = owned_job(request, job_id)
        await scheduler.cancel(job)
        return job.view()

    return api
