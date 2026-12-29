import asyncio
import base64
import hashlib
import json
import os
import re
import secrets
from concurrent.futures import ThreadPoolExecutor
from contextlib import asynccontextmanager, suppress
from dataclasses import dataclass, field
from pathlib import Path
from typing import Annotated, Literal

import httpx
from fastapi import FastAPI, HTTPException, Request
from fastapi.exceptions import RequestValidationError
from fastapi.responses import JSONResponse
from pydantic import BaseModel, Field, StrictBool, StringConstraints, field_validator, model_validator

from . import learning_coach as coach_loop
from . import practice as practice_loop
from . import providers
from .learning_coach import CoachError
from .accounts import (CUSTOM_PROVIDER, DEMO_ACCOUNTS, KEY_INVALID_MESSAGE, PREFERENCE_PROVIDER, AccountStore,
                       AlreadyRegistered, Auth, InvalidPassword, Locked, RegistrationError, Unavailable,
                       derive_secret_entropy, parse_password, seal_blob, seal_credential, unseal_blob,
                       unseal_credential)
from .agent import (MAX_GENERATION_REQUESTS, AgentError, Generation, Model, PracticeJob, Scheduler, StudioJob,
                    custom_catalog, list_models, list_remote_models)
from .memory import KIND_LABELS, KINDS, MemoryClient, MemoryFailure, MemoryMCPServer, StorageFailure
from .multimodal import (ATTACHMENT_BODY_LIMIT, MAX_ATTACHMENTS_PER_MESSAGE, OFFLINE_MULTIMODAL,
                         ApiMultimodal, AttachmentError, AttachmentStore, OfflineMultimodal, ProviderState,
                         decode_attachment_payload)
from .offline import (OFFLINE_DENIED, AuthorityDenied, AuthorityUnavailable, InvalidGrant,
                      OfflineAuthority, OfflineGrants, OfflineSessions)
from .local_auth import LocalAuth
from .remote_authority import RemoteAuthority
from .local_ai import LocalAI
from .math_tools import execute_tool, tool_catalog
from .remote_sharing import SharingSession
from .sharing import SharingService, add_sharing_routes
from .studio import StudioStore, reset_studio_cache, studio_store
from .studio_core import (ACTION_MODES, FORBIDDEN_NOTEBOOK_MESSAGE, STUDIO_BODY_LIMIT, StudioConflict, StudioError,
                          StudioInvalid, StudioNotFound, VALIDATION_MESSAGE as STUDIO_VALIDATION_MESSAGE,
                          safe_error_text)
from .studio_routes import add_studio_routes
from .study import StudyError, apply_study_ops, read_archive
from .textbook import TEXTBOOK_BODY_LIMIT, TextbookService
from .textbook_routes import add_textbook_routes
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
# 练习闭环会回传整份题目、作答与诊断结果；其余字段上限由练习模型逐项约束。
PRACTICE_BODY_LIMIT = 400_000
MASK_CHARS = 8
OFFLINE_READS = {'/auth/state', '/status', '/workspace', '/workspace/memories',
                 '/study/archive', '/sharing/v1/resources', '/multimodal'}
OFFLINE_AUTO_DENIED = '服务端未响应，且本机未授权离线使用或授权已失效。'
# Managed authority revocation poll interval (seconds). Tests may patch this before create_app.
AUTHORITY_POLL_SECONDS = 60


def account_profile(username: str, salt: bytes) -> str | None:
    return None if username in DEMO_ACCOUNTS else hashlib.sha256(salt).hexdigest()[:32]


def mask_key(key: bytes | None) -> str | None:
    """Reveal only the first six characters; a fixed mask never leaks the real length."""
    if not key:
        return None
    return key[:6].decode('ascii', 'replace') + '•' * MASK_CHARS


@dataclass
class CustomState:
    """The saved custom provider of one account; `config` is None when nothing is usable."""

    config: dict | None = field(default=None, repr=False)
    load_error: bool = False
    sealed: bool = False
    source: str = 'none'
    updated_at: str | None = None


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
    root: Path | None = None
    salt: bytes | None = field(default=None, repr=False)
    custom: CustomState = field(default_factory=CustomState)
    active: str = providers.DEEPSEEK


class HistoryMessage(BaseModel):
    role: Literal['user', 'assistant']
    content: str = Field(min_length=1, max_length=8000)


class LocalQuestion(BaseModel):
    model_config = {'extra': 'forbid'}
    backend: Literal['auto', 'cpu', 'vulkan', 'cuda'] = 'auto'
    prompt: str = Field(min_length=1, max_length=8000, pattern=r'\S')
    history: list[HistoryMessage] = Field(default_factory=list, max_length=24)
    enable_tools: bool = True


class LocalToolRequest(BaseModel):
    model_config = {'extra': 'forbid'}
    tool: Literal['calculator', 'symbolic', 'numerical']
    arguments: dict = Field(default_factory=dict, max_length=32)
    request_id: str | None = Field(default=None, min_length=1, max_length=64,
                                  pattern=r'^[A-Za-z0-9_.:-]+$')


class AttachmentRef(BaseModel):
    id: str = Field(min_length=16, max_length=64, pattern=r'^[A-Za-z0-9_-]+$')


class StudioRef(BaseModel):
    model_config = {'extra': 'forbid'}
    sessionId: str = Field(min_length=1, max_length=128, pattern=r'^[A-Za-z0-9_-]+$')
    turnId: str = Field(min_length=1, max_length=128, pattern=r'^[A-Za-z0-9_-]+$')


class Submission(BaseModel):
    mode: Literal['tutor', 'lesson', 'quiz', 'review', 'coach']
    prompt: str = Field(min_length=1, max_length=8000)
    model: str = Field(min_length=1, max_length=128)
    effort: str = Field(min_length=1, max_length=128)
    history: list[HistoryMessage] = Field(default_factory=list, max_length=24)
    workflow: StrictBool = False
    confirmSend: StrictBool = False
    attachments: list[AttachmentRef] = Field(default_factory=list, max_length=MAX_ATTACHMENTS_PER_MESSAGE)
    studio: StudioRef | None = None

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


class PracticeQuestion(BaseModel):
    model_config = {'extra': 'ignore'}
    id: int = Field(ge=1, le=practice_loop.MAX_QUESTIONS)
    type: str = Field(default='solve', max_length=20)
    stem: str = Field(min_length=1, max_length=practice_loop.MAX_STEM)
    options: list[Annotated[str, StringConstraints(max_length=practice_loop.MAX_OPTION)]] = Field(
        default_factory=list, max_length=practice_loop.MAX_OPTIONS)
    knowledge: str = Field(default='', max_length=practice_loop.MAX_KNOWLEDGE)
    difficulty: str = Field(default='', max_length=20)
    answer: str = Field(min_length=1, max_length=practice_loop.MAX_REFERENCE)
    explanation: str = Field(default='', max_length=practice_loop.MAX_EXPLANATION)


class PracticeAnswer(BaseModel):
    model_config = {'extra': 'ignore'}
    id: int = Field(ge=1, le=practice_loop.MAX_QUESTIONS)
    answer: str = Field(default='', max_length=practice_loop.MAX_STUDENT_ANSWER)
    # 第 9 阶段：学生在本次作答界面是否打开过本题提示。缺省 None = 未记录（旧客户端/旧数据），
    # 不能默认成“未使用提示”。
    hintUsed: bool | None = None


class PracticeModelChoice(BaseModel):
    model_config = {'extra': 'ignore'}
    model: str = Field(min_length=1, max_length=128)
    effort: str = Field(min_length=1, max_length=128)


class PracticeGenerate(PracticeModelChoice):
    title: str = Field(min_length=1, max_length=practice_loop.MAX_TITLE)
    subject: str = Field(default='', max_length=practice_loop.MAX_SUBJECT)
    grade: str = Field(default='', max_length=practice_loop.MAX_SUBJECT)
    scope: str = Field(default='', max_length=300)
    format: str = Field(default='', max_length=300)
    difficulty: str = Field(default='', max_length=300)
    notes: str = Field(default='', max_length=2000)
    count: int = Field(default=5, ge=1, le=practice_loop.MAX_QUESTIONS)


class PracticeDiagnose(PracticeModelChoice):
    title: str = Field(default='', max_length=practice_loop.MAX_TITLE)
    subject: str = Field(default='', max_length=practice_loop.MAX_SUBJECT)
    questions: list[PracticeQuestion] = Field(min_length=1, max_length=practice_loop.MAX_QUESTIONS)
    answers: list[PracticeAnswer] = Field(default_factory=list, max_length=practice_loop.MAX_QUESTIONS)


class PracticeCoach(PracticeDiagnose):
    diagnosis: dict


# 学习教练每日学习（/coach/*）：字段上限在模块内校验，缺省字段走模块的固定中文错误。
class CoachReviewDone(BaseModel):
    model_config = {'extra': 'ignore'}
    itemId: str = Field(default='', max_length=120)
    rating: str = Field(default='', max_length=16)


class CoachAnswer(BaseModel):
    model_config = {'extra': 'ignore'}
    id: str = Field(default='', max_length=16)
    answer: str = Field(default='', max_length=coach_loop.MAX_ANSWER)
    selfRating: str = Field(default='', max_length=16)


class CoachVariantsGenerate(BaseModel):
    model_config = {'extra': 'ignore'}
    mistakeId: str = Field(default='', max_length=32)
    knowledge: str = Field(default='', max_length=coach_loop.MAX_KNOWLEDGE)
    topic: str = Field(default='', max_length=80)
    errorType: str = Field(default='', max_length=40)
    count: int = Field(default=coach_loop.VARIANT_COUNT)


class CoachVariantsAiGenerate(PracticeModelChoice):
    """AI 生成变式题：候选题经服务端数学工具验证后入库，不足部分用本地模板补足。"""
    mistakeId: str = Field(default='', max_length=32)
    knowledge: str = Field(default='', max_length=coach_loop.MAX_KNOWLEDGE)
    topic: str = Field(default='', max_length=80)
    errorType: str = Field(default='', max_length=40)
    count: int = Field(default=coach_loop.VARIANT_COUNT)
    # Round 2 统一流程：旧入口也只转发到同一套授权 / 幂等 / 后台任务实现。
    authorizationId: str = Field(default='', max_length=96)
    submissionId: str = Field(default='', max_length=96)
    newVersion: bool = False


class CoachVariantsSubmit(BaseModel):
    model_config = {'extra': 'ignore'}
    sessionId: str = Field(default='', max_length=32)
    answers: list[CoachAnswer] = Field(default_factory=list, max_length=20)


class CoachRetestGenerate(BaseModel):
    model_config = {'extra': 'ignore'}
    knowledge: list[Annotated[str, StringConstraints(max_length=coach_loop.MAX_KNOWLEDGE)]] = Field(
        default_factory=list, max_length=coach_loop.RETEST_MAX)
    count: int = Field(default=coach_loop.RETEST_COUNT)


class CoachRetestSubmit(BaseModel):
    model_config = {'extra': 'ignore'}
    retestId: str = Field(default='', max_length=32)
    answers: list[CoachAnswer] = Field(default_factory=list, max_length=20)


class CoachDailyGenerate(BaseModel):
    model_config = {'extra': 'ignore'}
    count: int | None = None


class CoachDailySubmit(BaseModel):
    model_config = {'extra': 'ignore'}
    sessionId: str = Field(default='', max_length=32)
    answers: list[CoachAnswer] = Field(default_factory=list, max_length=20)


class CoachGradeReview(PracticeModelChoice):
    """第二层判分复核：确定性判分无法判定的自由文本答案交给模型调用数学工具核验。"""
    question: str = Field(default='', max_length=600)
    expected: str = Field(default='', max_length=600)
    accept: list[Annotated[str, StringConstraints(max_length=600)]] = Field(default_factory=list, max_length=10)
    answer: str = Field(default='', max_length=coach_loop.MAX_ANSWER)
    type: str = Field(default='fill', max_length=16)
    knowledge: str = Field(default='', max_length=coach_loop.MAX_KNOWLEDGE)
    force: bool = False


class CoachTodayComplete(BaseModel):
    model_config = {'extra': 'ignore'}
    taskId: str = Field(default='', max_length=24)


class CoachTodayRefresh(BaseModel):
    model_config = {'extra': 'ignore'}
    minutes: int | None = Field(default=None, ge=coach_loop.MIN_MINUTES, le=coach_loop.MAX_MINUTES)


def create_app(token: str, vault: Vault, transport=None,
               accounts: AccountStore | None = None, *,
               offline_authority: OfflineAuthority | None = None) -> FastAPI:
    if not token:
        raise ValueError('Session token required')
    auth = Auth(accounts or AccountStore())
    local_auth = LocalAuth(auth.store)
    grants = OfflineGrants(auth.store.path.parent, offline_authority)
    attachments = AttachmentStore()
    api_multimodal = ApiMultimodal()
    offline_multimodal = OfflineMultimodal()
    offline = OfflineSessions()
    local_ai = LocalAI(offline)
    sharing = SharingService(auth.store.path.parent / 'sharing')
    textbook = TextbookService(auth.store.path.parent)
    unified = (offline_authority if isinstance(offline_authority, RemoteAuthority)
               and offline_authority.unified else None)
    sessions: dict[str, SharingSession] = {}
    account_lock = asyncio.Lock()
    credential_lock = asyncio.Lock()
    catalog_lock = asyncio.Lock()
    contexts: dict[str, AccountContext] = {}

    def prune_sessions():
        for key in sessions.keys() - auth.tokens.keys():
            sessions.pop(key).close()

    async def revoke_account(username: str):
        # Called with account_lock held, including on explicit device denial during renewal.
        offline.revoke(username)
        attachments.clear(username)
        for active, (name, _) in list(auth.tokens.items()):
            if name == username:
                auth.logout(active.encode())
                await sharing.revoke_session(active.encode())
        prune_sessions()
        with suppress(OSError):
            await asyncio.get_running_loop().run_in_executor(pool, grants.revoke, username)
        async with credential_lock:
            await prune_contexts()

    async def checkpoint_leases():
        async with account_lock:
            for lease in list(offline.sessions.values()):
                try:
                    await asyncio.get_running_loop().run_in_executor(pool, grants.checkpoint, lease)
                    if lease.active():
                        continue
                except (InvalidGrant, OSError):
                    pass
                offline.revoke(lease.username)

    async def check_authority_revocations():
        check = getattr(offline_authority, 'check', None)
        if not callable(check):
            return
        loop = asyncio.get_running_loop()
        targets: dict[str, bytes] = {}
        for lease in list(offline.sessions.values()):
            targets[lease.username] = lease.salt
        for active, (name, _) in list(auth.tokens.items()):
            if name not in targets:
                try:
                    record = await loop.run_in_executor(pool, auth.store.get, name)
                except Exception:
                    continue
                if record:
                    targets[name] = record['salt']
        for username, salt in targets.items():
            revoked = False
            try:
                subject = await loop.run_in_executor(pool, grants.subject, username, salt)
            except AuthorityDenied:
                revoked = True
            except Exception:
                continue
            else:
                try:
                    revoked = not await loop.run_in_executor(pool, check, subject)
                except AuthorityDenied:
                    revoked = True
                except Exception:
                    continue
            if not revoked:
                continue
            async with account_lock:
                await revoke_account(username)

    async def poll_authority():
        if offline_authority is None or not callable(getattr(offline_authority, 'check', None)):
            return
        while True:
            await asyncio.sleep(AUTHORITY_POLL_SECONDS)
            try:
                await check_authority_revocations()
            except asyncio.CancelledError:
                raise
            except Exception:
                pass

    async def collect():
        while True:
            await asyncio.sleep(60)
            scheduler.prune()
            await checkpoint_leases()
            async with sharing.lock:
                sharing.cleanup()

    @asynccontextmanager
    async def lifespan(app: FastAPI):
        nonlocal scheduler, pool, share_client
        with ThreadPoolExecutor(max_workers=1, thread_name_prefix='vault') as pool:
            # The DeepSeek key stays sealed until a login supplies the password-derived entropy.
            await asyncio.get_running_loop().run_in_executor(pool, auth.load)
            if local_auth.executable.is_file() and os.getenv('FINEDU_LOCAL_C_AUTH') == '1':
                await asyncio.get_running_loop().run_in_executor(pool, local_auth.start)
            await asyncio.get_running_loop().run_in_executor(pool, sharing.load)
            async with (httpx.AsyncClient(trust_env=False, timeout=httpx.Timeout(15, read=40))
                        as share_client,
                        httpx.AsyncClient(transport=transport, trust_env=False,
                                         timeout=httpx.Timeout(10, read=1800),
                                         limits=httpx.Limits(max_connections=MAX_GENERATION_REQUESTS + 1)) as client):
                scheduler = Scheduler(client)
                textbook.attach(client)
                reaper = asyncio.create_task(collect())
                authority_watcher = asyncio.create_task(poll_authority())
                local_monitor = asyncio.create_task(local_ai.monitor())
                try:
                    yield
                finally:
                    for task in (local_monitor, authority_watcher, reaper):
                        task.cancel()
                        with suppress(asyncio.CancelledError):
                            await task
                    await local_ai.close()
                    local_auth.close()
                    await scheduler.cancel_all()
                    await textbook.shutdown()
                    contexts.clear()
                    for session in sessions.values():
                        session.close()
                    sessions.clear()
                    await checkpoint_leases()
                    offline.sessions.clear()
                    reset_studio_cache()
                    # 关闭并清空第二轮加密存储缓存：释放 SQLite 连接（停机/测试临时目录清理都依赖此步）。
                    _reset_round2_cache()

    scheduler: Scheduler
    share_client: httpx.AsyncClient
    pool: ThreadPoolExecutor
    api = FastAPI(lifespan=lifespan, docs_url=None, redoc_url=None, openapi_url=None)

    @api.middleware('http')
    async def authorize(request: Request, call_next):
        no_store = {'Cache-Control': 'no-store'}
        supplied = request.headers.get('X-FinEdu-Session', '').encode('latin1')
        if 'origin' in request.headers or not secrets.compare_digest(supplied, token.encode()):
            return JSONResponse({'detail': '拒绝访问。'}, status_code=403, headers=no_store)
        path = request.url.path
        key_route = path in ('/key', '/key/test') or path.startswith('/provider/')
        if (request.method in ('PUT', 'POST', 'PATCH')
                or (request.method == 'DELETE' and path in ('/key', '/provider/custom'))):
            auth_route = request.url.path.startswith('/auth/')
            if key_route:
                limit = KEY_BODY_LIMIT
            elif request.method == 'POST' and request.url.path == '/attachments':
                limit = ATTACHMENT_BODY_LIMIT
            elif request.method == 'POST' and request.url.path.startswith('/textbook/'):
                limit = TEXTBOOK_BODY_LIMIT
            elif request.method == 'POST' and request.url.path.startswith('/practice/'):
                limit = PRACTICE_BODY_LIMIT
            elif (request.url.path in ('/studio/notebook/assets', '/studio/notebook/entries')
                  or (request.method == 'PATCH' and re.fullmatch(r'/studio/notebook/entries/[^/]+', request.url.path))):
                # Studio 富文本条目与图片上传的正文上限；其他路由仍沿用原限制。
                limit = STUDIO_BODY_LIMIT
            elif request.method == 'PUT' or auth_route:
                limit = 4096
            else:
                limit = 200_000
            size = request.headers.get('Content-Length', '')
            # h11 prefers Transfer-Encoding over Content-Length; reject chunked bodies so the
            # declared size cap cannot be bypassed while the body is buffered.
            if ('transfer-encoding' in request.headers or not size.isdecimal()
                    or len(size) > 12 or int(size) > limit):
                return JSONResponse({'detail': '请求大小无效。'}, status_code=413, headers=no_store)
        # The process session only proves the caller is this app; the account token proves the
        # user behind it. Everything except the three sign-in routes needs both.
        raw = request.headers.get('X-FinEdu-Auth', '')
        lease = offline.get(raw)
        local_route = ((request.method == 'GET' and path in ('/local/models', '/local/tools'))
                       or (request.method == 'POST' and path in ('/local/jobs', '/local/tools/execute'))
                       or (request.method in ('GET', 'DELETE')
                           and re.fullmatch(r'/local/jobs/[a-f0-9]{32}', path)))
        if local_route and not lease:
            return JSONResponse({'detail': '请先离线登录。'}, status_code=401, headers=no_store)
        if lease and path not in ('/auth/login', '/auth/state'):
            studio_route = path == '/studio' or path.startswith('/studio/')
            allowed = studio_route or (request.method == 'GET' and (path in OFFLINE_READS or
                       re.fullmatch(r'/sharing/v1/resources/[A-Za-z0-9_-]{1,80}/content', path)))
            if not allowed and not local_route and not (request.method == 'DELETE' and path == '/auth/logout'):
                detail = OFFLINE_MULTIMODAL if path == '/attachments' else '离线模式仅允许查看个人资料。'
                return JSONResponse({'detail': detail}, status_code=403, headers=no_store)
            request.state.offline = lease
        elif path not in AUTH_FREE and not auth.verify(bearer(request)):
            return JSONResponse({'detail': '请先登录。'}, status_code=401, headers=no_store)
        response = await call_next(request)
        if lease and path not in AUTH_FREE and path != '/auth/logout' and offline.get(raw) is not lease:
            return JSONResponse({'detail': OFFLINE_DENIED}, status_code=401, headers=no_store)
        response.headers['Cache-Control'] = 'no-store'
        return response

    @api.exception_handler(RequestValidationError)
    async def invalid(request: Request, exc: RequestValidationError):
        return JSONResponse({'detail': '请检查任务类型、输入长度、对话历史及所选模型参数。'}, status_code=422)

    @api.exception_handler(StudioError)
    async def studio_error(request: Request, exc: StudioError):
        # Studio 使用契约规定的固定安全中文文案；损坏数据不泄露原文。
        return JSONResponse({'detail': exc.message}, status_code=exc.status, headers={'Cache-Control': 'no-store'})

    @api.exception_handler(CoachError)
    async def coach_error(request: Request, exc: CoachError):
        # 学习计划只返回固定中文文案；损坏数据或内部异常不泄露原文。
        return JSONResponse({'detail': exc.message}, status_code=exc.status, headers={'Cache-Control': 'no-store'})

    def bearer(request: Request) -> bytes:
        return request.headers.get('X-FinEdu-Auth', '').encode('utf-8')

    async def relay(request: Request, route: str, **kwargs):
        key = request.headers.get('X-FinEdu-Auth', '')
        session = sessions.get(key)
        username = auth.username(key)
        if not session or not username or getattr(request.state, 'offline', None):
            raise HTTPException(401, '请先登录。')
        try:
            async with asyncio.timeout(55):
                response = await session.send(share_client, request.method, route, **kwargs)
        except AuthorityDenied:
            async with account_lock:
                if sessions.get(key) is session:
                    await revoke_account(username)
            raise HTTPException(401, '账户或设备已失效，请重新登录。') from None
        except (AuthorityUnavailable, httpx.HTTPError, OSError):
            raise HTTPException(503, '在线共享服务暂不可用，请稍后重试。') from None
        if sessions.get(key) is not session or not auth.verify(bearer(request)):
            raise HTTPException(401, '请先登录。')
        return response

    add_sharing_routes(api, auth, bearer, sharing, relay=relay if unified else None)

    @api.get('/auth/state')
    async def auth_state(request: Request):
        raw = request.headers.get('X-FinEdu-Auth', '')
        if raw.startswith('offline.'):
            lease = offline.get(raw)
            return {'initialized': True, 'authenticated': bool(lease), 'loadError': False,
                    'accounts': [lease.username] if lease else []}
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

    async def read_custom_key(text: str) -> bytes:
        """A custom provider key may be shorter than a DeepSeek key, but stays printable ASCII."""
        blob = decode_envelope(text, providers.CUSTOM_KEY_MESSAGE)
        try:
            value = await asyncio.get_running_loop().run_in_executor(
                pool, lambda: dpapi(blob, decrypt=True))
        except (OSError, ValueError):
            raise HTTPException(400, providers.CUSTOM_KEY_MESSAGE) from None
        if not providers.valid_custom_key(value):
            raise HTTPException(400, providers.CUSTOM_KEY_MESSAGE)
        return value

    async def verify_account_password(username: str, password: bytes) -> bytes:
        try:
            async with account_lock:
                verifier = (local_auth.verify_password
                            if local_auth.executable.is_file() and os.getenv('FINEDU_LOCAL_C_AUTH') == '1'
                            else auth.verify_password)
                try:
                    return await asyncio.get_running_loop().run_in_executor(pool, verifier, username, password)
                except Unavailable:
                    if verifier is not auth.verify_password:
                        return await asyncio.get_running_loop().run_in_executor(
                            pool, auth.verify_password, username, password)
                    raise
        except InvalidPassword:
            raise HTTPException(401, '当前密码不正确。') from None
        except Locked:
            raise HTTPException(429, '登录尝试过多，请稍后再试。') from None
        except Unavailable:
            raise HTTPException(503, ACCOUNT_UNAVAILABLE) from None

    def active_job(username: str) -> bool:
        return (any(job.owner == username and job.finished is None for job in scheduler.jobs.values())
                or (username == 'teacher' and textbook.active()))

    def custom_payload(state: CustomState) -> dict:
        config = state.config
        return {'configured': config is not None, 'loadError': state.load_error, 'stored': state.sealed,
                'name': config['name'] if config else None,
                'baseUrl': config['baseUrl'] if config else None,
                'masked': providers.mask_custom_key(config['key']) if config else None,
                'source': state.source, 'updatedAt': state.updated_at,
                'models': [{'id': item['id'], 'name': item['name'], 'input': list(item['input'])}
                           for item in config['models']] if config else []}

    def status_payload(ctx: AccountContext) -> dict:
        return {'configured': ctx.key is not None, 'loadError': ctx.load_error, 'stored': ctx.sealed,
                'masked': mask_key(ctx.key), 'source': ctx.source, 'updatedAt': ctx.updated_at,
                'demo': ctx.demo, 'active': ctx.active, 'custom': custom_payload(ctx.custom)}

    def active_provider(ctx: AccountContext) -> providers.Provider:
        """The credential every model request of this account must use."""
        if ctx.active == providers.CUSTOM:
            if ctx.custom.config is None:
                raise HTTPException(409, '请先配置自定义提供商。')
            return providers.custom(ctx.custom.config)
        if not ctx.key:
            raise HTTPException(409, '请先配置 DeepSeek 密钥。')
        return providers.deepseek(ctx.key)

    def initial_catalog(ctx: AccountContext) -> dict[str, Model]:
        """A custom provider has no catalogue endpoint: the saved selection is the catalogue."""
        if ctx.active == providers.CUSTOM and ctx.custom.config is not None:
            return custom_catalog(ctx.custom.config)
        return {}

    def read_active(username: str) -> str:
        """The provider preference is not a secret; DPAPI keeps it tamper-evident per Windows user."""
        try:
            row = auth.store.get_credential(username, PREFERENCE_PROVIDER)
        except STORAGE_ERRORS:
            return providers.DEEPSEEK
        if row is None or row['encrypted_key'] is None:
            return providers.DEEPSEEK
        try:
            value = dpapi(row['encrypted_key'], decrypt=True).decode('utf-8')
        except (OSError, ValueError, UnicodeDecodeError):
            return providers.DEEPSEEK
        return value if value in providers.PROVIDERS else providers.DEEPSEEK

    def write_active(username: str, value: str) -> None:
        auth.store.set_credential(username, dpapi(value.encode('utf-8'), decrypt=False), PREFERENCE_PROVIDER)

    def resolve_custom(username: str, password: bytes, salt: bytes) -> tuple:
        """Resolve the saved custom provider configuration for this login."""
        try:
            row = auth.store.get_credential(username, CUSTOM_PROVIDER)
        except STORAGE_ERRORS:
            return None, True, False, 'none', None
        if row is None:
            return None, False, False, 'none', None
        updated = row['updated_at']
        encrypted = row['encrypted_key']
        if encrypted is None:
            # A tombstone: the configuration was removed on purpose and never falls back.
            return None, False, False, 'none', updated
        try:
            config = providers.decode_config(unseal_blob(encrypted, password, salt))
        except (providers.ProviderError, STORAGE_ERRORS):
            return None, True, False, 'none', updated
        return config, False, True, 'database', updated

    @api.post('/auth/register', status_code=201)
    async def register(request: Request):
        if offline_authority is not None:
            raise HTTPException(403, '受管设备需通过账户服务注册。')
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
        attachments.clear(username)
        await asyncio.gather(*(scheduler.cancel(job, shutdown=True) for job in scheduler.jobs.values()
                               if job.owner == username and job.task))
        await textbook.cancel_user(username)

    async def prune_contexts():
        active = {name for name, _ in auth.tokens.values()}
        for name in contexts.keys() - active:
            await drop_context(name)

    async def bind_secret(username: str, password: bytes, salt: bytes) -> str | None:
        """Resolve the DeepSeek key for this login and bind it to the account context."""
        root = auth.store.path.parent
        profile = account_profile(username, salt)
        storage = vault
        if profile:
            # Never use a user-chosen name as a Windows directory component.
            root = root / 'profiles' / profile
            storage = Vault(root / 'secret.dpapi')
        loop = asyncio.get_running_loop()
        async with credential_lock:
            # PBKDF2, DPAPI, SQLite and the legacy file all stay on the worker thread.
            value, failed, stored, source, updated_at = await loop.run_in_executor(
                pool, resolve_secret, username, password, salt, storage)
            custom_config, custom_failed, custom_sealed, custom_source, custom_updated = await loop.run_in_executor(
                pool, resolve_custom, username, password, salt)
            active = await loop.run_in_executor(pool, read_active, username)
            if active == providers.CUSTOM and (custom_config is None or custom_failed):
                active = providers.DEEPSEEK
            await prune_contexts()
            previous = contexts.get(username)
            workspace = None if username == 'teacher' else Workspace(root, salt)
            if previous and previous.workspace and workspace and previous.workspace.entropy == workspace.entropy:
                workspace = previous.workspace
            if previous and (previous.key != value or previous.workspace is not workspace):
                await drop_context(username)
            context = AccountContext(value, failed, stored, source, updated_at,
                                     workspace, {}, username in DEMO_ACCOUNTS,
                                     root=root, salt=salt,
                                     custom=CustomState(custom_config, custom_failed, custom_sealed,
                                                        custom_source, custom_updated),
                                     active=active)
            # A catalog can be reused only for the very same provider credential.
            if active == providers.DEEPSEEK:
                context.catalog = next((c.catalog for c in contexts.values()
                                        if value and c.active == providers.DEEPSEEK
                                        and c.key == value and c.catalog), {})
            else:
                context.catalog = initial_catalog(context)
            contexts[username] = context
        return profile

    def current(request: Request) -> AccountContext:
        name = auth.username(bearer(request))
        if not name or name not in contexts:
            raise HTTPException(401, '请先登录。')
        return contexts[name]

    @api.post('/auth/login')
    async def login(request: Request):
        username = request.query_params.get('username', '')
        mode = request.query_params.get('mode', 'local')
        if mode not in ('auto', 'local', 'enable', 'offline', 'revoke'):
            raise HTTPException(400, '请选择有效的登录方式。')
        if os.getenv('FINEDU_OFFLINE_ONLY') == '1':
            if mode in ('auto', 'enable'):
                mode = 'offline'
            elif mode == 'revoke':
                mode = 'revoke'
        password = await read_password(await request.body())
        loop = asyncio.get_running_loop()
        async with account_lock:
            try:
                verifier = (local_auth.verify_password
                            if local_auth.executable.is_file() and os.getenv('FINEDU_LOCAL_C_AUTH') == '1'
                            else auth.verify_password)
                try:
                    salt = await loop.run_in_executor(pool, verifier, username, password)
                except Unavailable:
                    if verifier is not auth.verify_password:
                        salt = await loop.run_in_executor(pool, auth.verify_password, username, password)
                    else:
                        raise
            except InvalidPassword:
                raise HTTPException(401, '账号或密码不正确。') from None
            except Locked:
                raise HTTPException(429, '登录尝试过多，请稍后再试。') from None
            except Unavailable:
                raise HTTPException(503, ACCOUNT_UNAVAILABLE) from None
            auto = mode == 'auto'
            effective = mode
            if auto:
                # Automatic mode starts with a connection test: no response from the
                # online authority switches the login to the local offline grant.
                reachable = True
                probe = getattr(offline_authority, 'reachable', None)
                if callable(probe):
                    try:
                        reachable = bool(await loop.run_in_executor(pool, probe))
                    except Exception:
                        reachable = False
                effective = 'enable' if reachable else 'offline'
            result = {}
            remote = SharingSession(unified) if unified and effective != 'offline' else None
            offline_session = effective == 'offline'
            try:
                if offline_session:
                    lease = await loop.run_in_executor(pool, grants.resume, username, password, salt)
                    result = {'token': offline.issue(lease), 'username': username,
                              'profile': account_profile(username, salt), 'offline': True,
                              'offlineExpiresAt': lease.expires}
                else:
                    try:
                        expires = await loop.run_in_executor(
                            pool, grants.confirm, username, salt, password,
                            effective == 'enable', remote.confirm if remote else None)
                    except AuthorityUnavailable:
                        if not auto:
                            raise
                        # The connection test can pass just before an outage; still fall back.
                        remote = None
                        offline_session = True
                        lease = await loop.run_in_executor(pool, grants.resume, username, password, salt)
                        result = {'token': offline.issue(lease), 'username': username,
                                  'profile': account_profile(username, salt), 'offline': True,
                                  'offlineExpiresAt': lease.expires}
                    else:
                        if effective == 'enable':
                            result['offlineExpiresAt'] = expires
                            offline.revoke(username)
                        elif effective == 'revoke':
                            await loop.run_in_executor(pool, grants.revoke, username)
                            offline.revoke(username)
            except AuthorityDenied:
                await revoke_account(username)
                raise HTTPException(403, '账户或设备未获授权，请联系管理员。') from None
            except AuthorityUnavailable:
                raise HTTPException(503, '账户服务不可用，已授权的设备可选择离线登录。') from None
            except InvalidGrant:
                raise HTTPException(403, OFFLINE_AUTO_DENIED if auto else OFFLINE_DENIED) from None
            except OSError:
                raise HTTPException(503, '无法读写本机离线授权，请检查存储与权限。') from None
            # A desktop switch replaces just the supplied session, not another client's login.
            previous = (request.headers.get('X-FinEdu-Auth', '')
                        if request.query_params.get('replace') == 'true' else '')
            if previous and auth.verify(bearer(request)):
                previous_user = auth.username(bearer(request))
                await sharing.revoke_session(bearer(request))
                auth.logout(bearer(request))
                if previous_user:
                    attachments.clear(previous_user)
                prune_sessions()
                async with credential_lock:
                    await prune_contexts()
            offline.sessions.pop(previous, None)
            if offline_session:
                return result
            token = auth.issue_verified(username)
            prune_sessions()
            profile = await bind_secret(username, password, salt)
            if remote:
                sessions[token] = remote
                result['remoteSharing'] = True
            return {'token': token, 'username': username, 'profile': profile, **result}

    @api.delete('/auth/logout')
    async def logout(request: Request):
        if getattr(request.state, 'offline', None):
            async with account_lock:
                lease = offline.sessions.pop(request.headers['X-FinEdu-Auth'], None)
                if lease:
                    attachments.clear(lease.username)
                    with suppress(InvalidGrant, OSError):
                        await asyncio.get_running_loop().run_in_executor(pool, grants.checkpoint, lease)
            return {'authenticated': False}
        username = auth.username(bearer(request))
        await sharing.revoke_session(bearer(request))
        async with account_lock, credential_lock:
            auth.logout(bearer(request))
            if username:
                attachments.clear(username)
            prune_sessions()
            await prune_contexts()
        return {'authenticated': False}

    @api.get('/status')
    async def status(request: Request):
        if getattr(request.state, 'offline', None):
            return {'configured': False, 'loadError': False, 'stored': False, 'offline': True}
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
            context = AccountContext(key, False, True, 'database', updated_at,
                                     previous.workspace, {}, username in DEMO_ACCOUNTS,
                                     root=previous.root, salt=previous.salt,
                                     custom=previous.custom, active=previous.active)
            context.catalog = initial_catalog(context)
            contexts[username] = context
            return status_payload(context)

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
            context = AccountContext(None, False, False, 'none', updated_at,
                                     previous.workspace, {}, username in DEMO_ACCOUNTS,
                                     root=previous.root, salt=previous.salt,
                                     custom=previous.custom, active=previous.active)
            context.catalog = initial_catalog(context)
            contexts[username] = context
            return status_payload(context)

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

    @api.post('/provider/custom/models')
    async def custom_models(request: Request):
        """List candidate models for the dialog, before or after the configuration is saved."""
        data = await limited_json(request)
        if set(data) - {'baseUrl', 'key'} or not all(isinstance(v, str) for v in data.values()):
            raise HTTPException(400, KEY_REQUEST_INVALID)
        ctx = current(request)
        text = data.get('key')
        base_url = data.get('baseUrl')
        if isinstance(text, str) and text.strip():
            if not isinstance(base_url, str) or not base_url.strip():
                raise HTTPException(400, providers.BASE_URL_MESSAGE)
            key = await read_custom_key(text)
            try:
                url = providers.normalize_base_url(base_url)
            except providers.ProviderError as exc:
                raise HTTPException(400, str(exc)) from None
            provider = providers.Provider(providers.CUSTOM, key, url)
        elif ctx.custom.config is not None:
            stored = ctx.custom.config
            if isinstance(base_url, str) and base_url.strip():
                try:
                    changed = providers.normalize_base_url(base_url) != stored['baseUrl']
                except providers.ProviderError as exc:
                    raise HTTPException(400, str(exc)) from None
                # The saved key must never be sent to a host the user has just changed.
                if changed:
                    raise HTTPException(400, '接口地址已更改，请重新输入密钥。')
            provider = providers.custom(stored)
        else:
            raise HTTPException(400, '请先填写接口地址和密钥。')
        try:
            async with asyncio.timeout(15):
                fetched = await list_remote_models(scheduler.client, provider)
        except AgentError as exc:
            return {'ok': False, 'message': str(exc), 'models': []}
        except (TimeoutError, httpx.HTTPError, ValueError):
            return {'ok': False, 'message': '无法连接自定义服务，请检查接口地址和网络。', 'models': []}
        return {'ok': True, 'message': f'获取到 {len(fetched)} 个模型。', 'models': fetched}

    @api.put('/provider/custom')
    async def put_custom(request: Request):
        data = await limited_json(request)
        if (set(data) != {'password', 'name', 'baseUrl', 'key', 'models'}
                or not all(isinstance(data[field], str) for field in ('password', 'name', 'baseUrl', 'key'))
                or not isinstance(data['models'], list)):
            raise HTTPException(400, KEY_REQUEST_INVALID)
        current(request)
        username = auth.username(bearer(request))
        if not username:
            raise HTTPException(401, '请先登录。')
        envelope = decode_envelope(data['password'], '密码解密失败，请重新输入。')
        password = await read_password(envelope)
        salt = await verify_account_password(username, password)
        # An empty key keeps the saved one, so model selection can be edited without retyping it.
        key = await read_custom_key(data['key']) if data['key'].strip() else None

        loop = asyncio.get_running_loop()
        async with credential_lock:
            if active_job(username):
                raise HTTPException(409, KEY_BUSY)
            previous = contexts.get(username)
            if previous is None:
                raise HTTPException(401, '请先登录。')
            if key is None:
                stored = previous.custom.config
                if stored is None:
                    raise HTTPException(400, providers.CUSTOM_KEY_MESSAGE)
                try:
                    changed = providers.normalize_base_url(data['baseUrl']) != stored['baseUrl']
                except providers.ProviderError as exc:
                    raise HTTPException(400, str(exc)) from None
                # The saved key must never be sealed for a host the user has just changed.
                if changed:
                    raise HTTPException(400, '接口地址已更改，请重新输入密钥。')
                key = stored['key']
            try:
                config = providers.build_config(data['name'], data['baseUrl'], key, data['models'])
                blob = providers.encode_config(config)
            except providers.ProviderError as exc:
                raise HTTPException(400, str(exc)) from None

            def save_custom() -> str:
                return auth.store.set_credential(username, seal_blob(blob, password, salt), CUSTOM_PROVIDER)

            try:
                updated_at = await loop.run_in_executor(pool, save_custom)
            except STORAGE_ERRORS:
                raise HTTPException(503, ACCOUNT_UNAVAILABLE) from None
            context = AccountContext(previous.key, previous.load_error, previous.sealed, previous.source,
                                     previous.updated_at, previous.workspace, {}, previous.demo,
                                     root=previous.root, salt=previous.salt,
                                     custom=CustomState(config, False, True, 'database', updated_at),
                                     active=previous.active)
            context.catalog = initial_catalog(context)
            contexts[username] = context
            return status_payload(context)

    @api.delete('/provider/custom')
    async def delete_custom(request: Request):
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
        loop = asyncio.get_running_loop()
        async with credential_lock:
            if active_job(username):
                raise HTTPException(409, KEY_BUSY)
            previous = contexts.get(username)
            if previous is None:
                raise HTTPException(401, '请先登录。')
            active = previous.active
            try:
                updated_at = await loop.run_in_executor(
                    pool, auth.store.remove_credential, username, CUSTOM_PROVIDER)
                if active == providers.CUSTOM:
                    # The removed provider can no longer be the active one.
                    active = providers.DEEPSEEK
                    await loop.run_in_executor(pool, write_active, username, active)
            except STORAGE_ERRORS:
                raise HTTPException(503, ACCOUNT_UNAVAILABLE) from None
            context = AccountContext(previous.key, previous.load_error, previous.sealed, previous.source,
                                     previous.updated_at, previous.workspace, {}, previous.demo,
                                     root=previous.root, salt=previous.salt,
                                     custom=CustomState(None, False, False, 'none', updated_at),
                                     active=active)
            context.catalog = initial_catalog(context)
            contexts[username] = context
            return status_payload(context)

    @api.post('/provider/custom/test')
    async def test_custom(request: Request):
        data = await limited_json(request, allow_empty=True)
        if data:
            raise HTTPException(400, KEY_REQUEST_INVALID)
        ctx = current(request)
        if ctx.custom.config is None:
            raise HTTPException(400, '请先配置自定义提供商。')
        try:
            async with asyncio.timeout(15):
                fetched = await list_remote_models(scheduler.client, providers.custom(ctx.custom.config))
        except AgentError as exc:
            return {'ok': False, 'message': str(exc), 'models': 0}
        except (TimeoutError, httpx.HTTPError, ValueError):
            return {'ok': False, 'message': '无法连接自定义服务，请检查接口地址和网络。', 'models': 0}
        return {'ok': True, 'message': f'连接正常，服务提供 {len(fetched)} 个模型。', 'models': len(fetched)}

    @api.post('/provider/select')
    async def select_provider(request: Request):
        data = await limited_json(request)
        if set(data) != {'provider'} or not isinstance(data.get('provider'), str):
            raise HTTPException(400, KEY_REQUEST_INVALID)
        target = data['provider']
        if target not in providers.PROVIDERS:
            raise HTTPException(400, '请选择有效的提供商。')
        current(request)
        username = auth.username(bearer(request))
        if not username:
            raise HTTPException(401, '请先登录。')
        loop = asyncio.get_running_loop()
        async with credential_lock:
            if active_job(username):
                raise HTTPException(409, '有任务正在生成，请等待结束后再切换提供商。')
            previous = contexts.get(username)
            if previous is None:
                raise HTTPException(401, '请先登录。')
            if target == providers.CUSTOM and previous.custom.config is None:
                raise HTTPException(409, '请先配置自定义提供商。')
            if target == providers.DEEPSEEK and not previous.key:
                raise HTTPException(409, '请先配置 DeepSeek 密钥。')
            try:
                await loop.run_in_executor(pool, write_active, username, target)
            except STORAGE_ERRORS:
                raise HTTPException(503, ACCOUNT_UNAVAILABLE) from None
            context = AccountContext(previous.key, previous.load_error, previous.sealed, previous.source,
                                     previous.updated_at, previous.workspace, {}, previous.demo,
                                     root=previous.root, salt=previous.salt,
                                     custom=previous.custom, active=target)
            context.catalog = initial_catalog(context)
            contexts[username] = context
            return status_payload(context)

    @api.get('/models')
    async def models(request: Request):
        async with catalog_lock:
            ctx = current(request)
            if ctx.active == providers.CUSTOM:
                if ctx.custom.config is None:
                    raise HTTPException(409, '请先配置自定义提供商。')
                fetched = custom_catalog(ctx.custom.config)
            else:
                if not ctx.key:
                    raise HTTPException(409, '请先配置 DeepSeek 密钥。')
                try:
                    async with asyncio.timeout(9):
                        fetched = await list_models(scheduler.client, providers.deepseek(ctx.key))
                except AgentError as exc:
                    raise HTTPException(502, str(exc)) from None
                except (TimeoutError, httpx.HTTPError, ValueError):
                    raise HTTPException(502, '无法读取 DeepSeek 模型列表，请刷新重试。') from None
                if current(request) is not ctx:
                    raise HTTPException(409, '密钥已变更，请刷新模型列表。')
            ctx.catalog = fetched
        return {'models': [
            {'id': m.id, 'name': m.name, 'levels': list(m.levels),
             'defaultLevel': m.default_level, 'limit': m.limit, 'contextWindow': m.context_window,
             'capabilities': {'images': m.images, 'files': m.files}}
            for m in fetched.values()
        ]}

    @api.get('/multimodal')
    async def multimodal(request: Request):
        if getattr(request.state, 'offline', None):
            return offline_multimodal.state().view()
        ctx = current(request)
        if ctx.active == providers.CUSTOM:
            models = ctx.custom.config['models'] if ctx.custom.config else []
            kinds = tuple(kind for kind in ('image', 'file')
                          if any(kind in item['input'] for item in models))
            return ProviderState('custom', True, bool(kinds), kinds,
                                 '' if kinds else '自定义提供商未启用支持附件的模型。').view()
        return api_multimodal.state().view()

    @api.post('/attachments', status_code=201)
    async def upload_attachment(request: Request):
        provider = offline_multimodal if getattr(request.state, 'offline', None) else api_multimodal
        provider.require_upload()
        owner = auth.username(bearer(request))
        if not owner or owner not in contexts:
            raise HTTPException(401, '请先登录。')
        raw = await request.body()
        if len(raw) > ATTACHMENT_BODY_LIMIT:
            raise HTTPException(413, '请求大小无效。')
        try:
            payload = json.loads(raw)
        except (ValueError, RecursionError):
            raise HTTPException(400, '请检查附件名称和内容。') from None
        try:
            name, blob = decode_attachment_payload(payload)
            draft = await asyncio.get_running_loop().run_in_executor(pool, attachments.add, owner, name, blob)
        except AttachmentError as exc:
            raise HTTPException(exc.status, str(exc)) from None
        return attachments.public(draft)

    @api.delete('/attachments/{attachment_id}')
    async def delete_attachment(request: Request, attachment_id: str):
        owner = auth.username(bearer(request))
        if not owner or owner not in contexts:
            raise HTTPException(401, '请先登录。')
        removed = await asyncio.get_running_loop().run_in_executor(
            pool, attachments.discard, owner, attachment_id)
        return {'removed': removed}

    def attach_round2_store(request: Request, workspace):
        """把当前请求身份对应的 Round2Store 挂到工作区对象上，供旧学习链路登记统一证据。"""
        if workspace is not None and getattr(workspace, 'round2_store', None) is None:
            try:
                workspace.round2_store = round2_scope(request)
            except Exception:
                pass
        return workspace

    def student_workspace(request: Request) -> Workspace:
        lease = getattr(request.state, 'offline', None)
        if lease and lease.username != 'teacher':
            profile = account_profile(lease.username, lease.salt)
            root = auth.store.path.parent
            return attach_round2_store(request, Workspace(root / 'profiles' / profile if profile else root, lease.salt))
        if lease:
            raise HTTPException(403, '仅学生账户可访问学习工作区。')
        workspace = current(request).workspace
        if workspace is None:
            raise HTTPException(403, '仅学生账户可访问学习工作区。')
        return attach_round2_store(request, workspace)

    def studio_scope(request: Request) -> StudioStore:
        """解析 Studio 的数据根、角色、盐与账户名：在线取自账户上下文，离线取自租约。"""
        lease = getattr(request.state, 'offline', None)
        if lease:
            profile = account_profile(lease.username, lease.salt)
            base = auth.store.path.parent
            root = base / 'profiles' / profile if profile else base
            role = 'teacher' if lease.username == 'teacher' else 'student'
            return studio_store(root, role=role, salt=lease.salt, username=lease.username)
        ctx = current(request)
        username = auth.username(bearer(request))
        if not username or ctx.root is None or ctx.salt is None:
            raise HTTPException(401, '请先登录。')
        role = 'teacher' if username == 'teacher' else 'student'
        return studio_store(ctx.root, role=role, salt=ctx.salt, username=username)

    def studio_attachment_lookup(request: Request, ids: list[str]) -> list[dict]:
        """把 Studio 轮次上的附件 id 解析为本人待发送附件元数据（仅在线可用）。"""
        if getattr(request.state, 'offline', None):
            raise StudioConflict('离线状态下不可用附件。')
        owner = auth.username(bearer(request))
        if not owner or owner not in contexts:
            raise HTTPException(401, '请先登录。')
        try:
            drafts = attachments.select(owner, ids)
        except AttachmentError as exc:
            raise StudioConflict(str(exc)) from None
        return [attachments.public(draft) for draft in drafts]

    # ---- Round 2：本地加密业务存储（身份由服务端会话决定，客户端只传业务 id） ----
    from .round2.http import install_error_handler as _install_round2_errors
    from .round2.routes import add_round2_routes
    from .round2.scope import clear_cache as _reset_round2_cache
    from .round2.scope import store_for as _round2_store_for

    def round2_scope(request: Request):
        lease = getattr(request.state, 'offline', None)
        if lease:
            profile = account_profile(lease.username, lease.salt)
            base = auth.store.path.parent
            root = base / 'profiles' / profile if profile else base
            role = 'teacher' if lease.username == 'teacher' else 'student'
            return _round2_store_for(root, role=role, salt=lease.salt, username=lease.username)
        ctx = current(request)
        username = auth.username(bearer(request))
        if not username or ctx.root is None or ctx.salt is None:
            raise HTTPException(401, '请先登录。')
        role = 'teacher' if username == 'teacher' else 'student'
        return _round2_store_for(ctx.root, role=role, salt=ctx.salt, username=username)

    def round2_runtime(request: Request, body: dict) -> dict:
        """统一后台任务的运行上下文：在线学生、所选模型、实际接收方与发送范围都在服务端解析。"""
        ctx = current(request)
        if ctx.workspace is None:
            raise HTTPException(403, '仅学生账户可使用今日学习。')
        model_id = body.get('model') if isinstance(body, dict) else None
        effort = body.get('effort') if isinstance(body, dict) else None
        if not isinstance(model_id, str) or not model_id or not isinstance(effort, str) or not effort:
            raise HTTPException(422, '请选择模型与思考档位。')
        model = ctx.catalog.get(model_id)
        if model is None:
            raise HTTPException(409, '所选模型不可用，请刷新模型列表。')
        if effort not in (model.levels or ('none',)):
            raise HTTPException(422, '所选模型不支持该思考等级。')
        provider = active_provider(ctx)
        if provider.custom:
            config = ctx.custom.config or {}
            name = config.get('name') or '自定义提供商'
        else:
            name = 'DeepSeek 官方'
        recipient = {
            'provider': provider.kind,
            'providerName': name,
            'model': model.id,
            'modelName': model.name,
            'endpoint': provider.base_url,
            'custom': bool(provider.custom),
        }
        username = auth.username(bearer(request))
        return {
            'store': round2_scope(request),
            'workspace': ctx.workspace,
            'provider': provider,
            'options': Generation(model.id, effort, model.limit, model.context_window),
            'recipient': recipient,
            'modelId': model.id,
            'effort': effort,
            'username': username,
            'role': 'teacher' if username == 'teacher' else 'student',
        }

    submit_lock = asyncio.Lock()
    round2_hooks = {'runtime': round2_runtime, 'scheduler': lambda: scheduler, 'submit_lock': submit_lock}
    _install_round2_errors(api)
    add_round2_routes(api, round2_scope, studio_scope=studio_scope, hooks=round2_hooks)

    # 1B：旧桌面删除入口（会话/整理本）改走第二轮回收站：完整快照先入站，旧库只做事务软删除。
    def round2_legacy_delete(request: Request, kind: str, source_id: str):
        from .round2.trash import move_legacy

        return move_legacy(round2_scope(request), studio_scope(request), kind=kind, source_id=source_id)

    add_studio_routes(api, studio_scope, attachments_lookup=studio_attachment_lookup,
                      delete_hook=round2_legacy_delete)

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

    @api.get('/local/models')
    async def local_models():
        local_ai.check()
        return {'models': [dict(id='local-gguf', name='本地问答 · llama.cpp',
                                levels=[], defaultLevel=None, limit=None, contextWindow=None)]}

    @api.post('/local/jobs', status_code=202)
    async def local_submit(request: Request, data: LocalQuestion):
        return local_ai.submit(request.headers['X-FinEdu-Auth'], data)

    @api.get('/local/tools')
    async def local_tools():
        # Pure deterministic tools are available even while the GGUF model is still loading.
        return tool_catalog()

    @api.post('/local/tools/execute')
    async def local_tool_execute(request: Request, data: LocalToolRequest):
        return await asyncio.to_thread(execute_tool, data.tool, data.arguments, data.request_id)

    @api.get('/local/jobs/{job_id}')
    @api.delete('/local/jobs/{job_id}')
    async def local_job(request: Request, job_id: str):
        return local_ai.lookup(request.headers['X-FinEdu-Auth'], job_id, request.method == 'DELETE')

    def save_studio_job(job) -> None:
        """Scheduler 在任务终态后同步调用：把清洗后的结果或失败/取消状态落独立 Studio 库。"""
        studio_job = job.studio
        if studio_job is None:
            return
        store: StudioStore = studio_job.store
        try:
            if job.state == 'completed':
                store.complete_turn(
                    studio_job.turn_id, answer=job.answer,
                    suggestion=job.suggestion,
                    meta=job.meta, subagent=job.subagent)
            elif job.state == 'failed':
                store.fail_turn(studio_job.turn_id,
                                {'state': 'failed', 'error': job.error or '生成失败，请稍后重试。'})
            elif job.state == 'cancelled':
                store.fail_turn(studio_job.turn_id, {'state': 'cancelled', 'error': '已停止本轮生成。'})
            else:
                return
            job.studio_saved = True
        except Exception as exc:
            job.studio_saved = False
            job.studio_error = safe_error_text(exc, '保存失败，请稍后重试。')

    def normalize_prompt(text: str) -> str:
        return text.replace('\r\n', '\n').replace('\r', '\n').strip()

    async def submit_studio(request: Request, data: Submission, owner: str, ctx: AccountContext):
        ref = data.studio
        assert ref is not None
        if data.history or data.workflow:
            raise HTTPException(422, 'Studio 任务不支持历史或委派参数。')
        if not data.confirmSend:
            raise HTTPException(409, '请先确认向模型发送本轮内容。')
        try:
            store = studio_scope(request)
            payload = await asyncio.to_thread(store.get_turn, ref.turnId)
            turn = payload['turn']
            if turn['sessionId'] != ref.sessionId:
                raise StudioNotFound('未找到对应的会话或轮次。')
            stored_user = ((turn.get('userMessage') or {}).get('content')) or ''
            if normalize_prompt(data.prompt) != normalize_prompt(stored_user):
                raise HTTPException(409, '提交的问题与已保存的轮次内容不一致，请重新发送。')
            if data.mode not in ACTION_MODES.get(turn['action'], ()):
                raise HTTPException(422, '所选任务类型与当前动作不匹配。')
            stored_ids = await asyncio.to_thread(store.get_turn_attachment_ids, ref.turnId)
        except StudioError as exc:
            raise HTTPException(exc.status, exc.message) from None
        requested_ids = [item.id for item in data.attachments]
        if len(set(requested_ids)) != len(requested_ids):
            raise HTTPException(422, '附件列表无效，请重新选择。')
        if set(requested_ids) != set(stored_ids):
            raise HTTPException(422, '附件与已保存的轮次不一致，请重新选择附件。')
        provider = active_provider(ctx)
        model = ctx.catalog.get(data.model)
        if model is None:
            raise HTTPException(409, '所选模型不可用，请刷新模型列表。')
        if data.effort not in (model.levels or ('none',)):
            raise HTTPException(422, '所选模型不支持该思考等级。')
        drafts: list[Any] = []
        if requested_ids:
            try:
                drafts = attachments.select(owner, requested_ids)
            except AttachmentError as exc:
                raise HTTPException(exc.status, str(exc)) from None
            for draft in drafts:
                if draft.kind == 'image' and not model.images:
                    raise HTTPException(422, '当前模型不支持图片输入。')
                if draft.kind == 'file' and not model.files:
                    raise HTTPException(422, '当前模型不支持文件上传。')
        try:
            plan = await asyncio.to_thread(store.claim_generation, ref.sessionId, ref.turnId)
        except StudioError as exc:
            raise HTTPException(exc.status, exc.message) from None
        studio_job = StudioJob(
            store=store, session_id=plan['sessionId'], turn_id=plan['turnId'], role=plan['role'],
            action=plan['action'], system=plan['system'], prompt=plan['prompt'], history=plan['history'],
            attachments=list(drafts),
            workspace=attach_round2_store(request, ctx.workspace) if plan['role'] == 'student' else None)
        try:
            job = scheduler.submit(
                provider, data.mode, plan['prompt'], Generation(model.id, data.effort, model.limit, model.context_window),
                history=plan['history'], workflow=False, owner=owner, workspace=None, attachments=tuple(drafts),
                studio=studio_job, on_job_done=save_studio_job)
        except asyncio.QueueFull:
            raise HTTPException(429, '任务队列已满，请等待或取消其他任务。') from None
        if requested_ids:
            attachments.remove(owner, requested_ids)
        return job.view()

    @api.post('/jobs', status_code=202)
    async def submit(request: Request, data: Submission):
        async with credential_lock:
            owner = auth.username(bearer(request))
            if not owner:
                raise HTTPException(401, '请先登录。')
            ctx = current(request)
            if data.studio is not None:
                return await submit_studio(request, data, owner, ctx)
            if data.mode == 'coach' and ctx.workspace is None:
                raise HTTPException(403, '仅学生账户可使用学习教练。')
            if data.mode == 'coach' and not data.confirmSend:
                raise HTTPException(409, '请先确认向模型发送本轮学习资料。')
            if data.mode == 'lesson' and data.workflow and owner != 'teacher':
                raise HTTPException(403, '仅教师账户可使用备课自动委派。')
            provider = active_provider(ctx)
            model = ctx.catalog.get(data.model)
            if model is None:
                raise HTTPException(409, '所选模型不可用，请刷新模型列表。')
            # 'none' is only an internal fallback when the provider lists no levels.
            if data.effort not in (model.levels or ('none',)):
                raise HTTPException(422, '所选模型不支持该思考等级。')
            total_chars = len(data.prompt) + sum(len(m.content) for m in data.history)
            if total_chars > 28_000:
                raise HTTPException(422, '对话上下文过长，请新建对话。')
            if data.attachments and data.workflow:
                raise HTTPException(422, '使用附件时暂不支持子代理委派，请关闭子代理。')
            attachment_ids = [item.id for item in data.attachments]
            if len(set(attachment_ids)) != len(attachment_ids):
                raise HTTPException(422, '附件列表无效，请重新选择。')
            try:
                drafts = attachments.select(owner, attachment_ids)
            except AttachmentError as exc:
                raise HTTPException(exc.status, str(exc)) from None
            for draft in drafts:
                if draft.kind == 'image' and not model.images:
                    raise HTTPException(422, '当前模型不支持图片输入。')
                if draft.kind == 'file' and not model.files:
                    raise HTTPException(422, '当前模型不支持文件上传。')
            try:
                job = scheduler.submit(
                    provider, data.mode, data.prompt,
                    Generation(model.id, data.effort, model.limit, model.context_window),
                    history=[{'role': m.role, 'content': m.content} for m in data.history],
                    workflow=data.workflow,
                    owner=owner, workspace=attach_round2_store(request, ctx.workspace), attachments=drafts)
            except asyncio.QueueFull:
                raise HTTPException(429, '任务队列已满，请等待或取消其他任务。') from None
            attachments.remove(owner, attachment_ids)
            return job.view()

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

    def practice_context(request: Request, model_id: str, effort: str):
        """Resolve the student workspace, provider and generation options of one practice request."""
        ctx = current(request)
        if ctx.workspace is None:
            raise HTTPException(403, '仅学生账户可使用练习闭环。')
        provider = active_provider(ctx)
        model = ctx.catalog.get(model_id)
        if model is None:
            raise HTTPException(409, '所选模型不可用，请刷新模型列表。')
        if effort not in (model.levels or ('none',)):
            raise HTTPException(422, '所选模型不支持该思考等级。')
        return attach_round2_store(request, ctx.workspace), provider, Generation(model.id, effort, model.limit, model.context_window)

    def submit_practice(request: Request, provider, options: Generation, kind: str, payload: dict, workspace):
        try:
            job = scheduler.submit(provider, 'practice', '', options, owner=auth.username(bearer(request)),
                                   workspace=None, practice=PracticeJob(kind, payload, workspace))
        except asyncio.QueueFull:
            raise HTTPException(429, '任务队列已满，请等待或取消其他任务。') from None
        return job.view()

    def practice_submission(data: PracticeDiagnose) -> tuple[list[dict], dict[int, str], list[dict]]:
        questions = practice_loop.normalize_questions([item.model_dump() for item in data.questions])
        if questions is None:
            raise HTTPException(422, '练习题目数据无效，请重新生成练习。')
        answers = practice_loop.normalize_answers([item.model_dump() for item in data.answers], questions)
        if not any(answers.values()):
            raise HTTPException(422, '请先至少作答一道题再提交诊断。')
        # 只有客户端明确给出布尔 hintUsed 的作答才有提示条件记录；未给（旧客户端/未记录）保持缺失。
        answer_meta = [{'id': item.id, 'hintUsed': item.hintUsed} for item in data.answers
                       if isinstance(item.hintUsed, bool)]
        return questions, answers, answer_meta

    @api.post('/practice/generate', status_code=202)
    async def practice_generate(request: Request, data: PracticeGenerate):
        workspace, provider, options = practice_context(request, data.model, data.effort)
        payload = dict(title=data.title.strip(), subject=data.subject.strip(), grade=data.grade.strip(),
                       scope=data.scope.strip(), format=data.format.strip(), difficulty=data.difficulty.strip(),
                       notes=data.notes.strip(), count=data.count)
        return submit_practice(request, provider, options, 'generate', payload, workspace)

    @api.post('/practice/diagnose', status_code=202)
    async def practice_diagnose(request: Request, data: PracticeDiagnose):
        workspace, provider, options = practice_context(request, data.model, data.effort)
        questions, answers, answer_meta = practice_submission(data)
        payload = dict(title=data.title.strip(), subject=data.subject.strip(), questions=questions, answers=answers,
                       answerMeta=answer_meta)
        return submit_practice(request, provider, options, 'diagnose', payload, workspace)

    @api.post('/practice/coach', status_code=202)
    async def practice_coach(request: Request, data: PracticeCoach):
        workspace, provider, options = practice_context(request, data.model, data.effort)
        questions, answers, answer_meta = practice_submission(data)
        diagnosis = practice_loop.build_diagnosis(data.diagnosis, questions, answers)
        if diagnosis is None:
            raise HTTPException(422, '诊断数据无效，请重新诊断后再交给教练。')
        payload = dict(title=data.title.strip(), subject=data.subject.strip(), questions=questions,
                       answers=answers, answerMeta=answer_meta, diagnosis=diagnosis)
        return submit_practice(request, provider, options, 'coach', payload, workspace)

    # ------------------------------------------------------------ 学习教练 · 每日学习计划

    def coach_workspace(request: Request) -> Workspace:
        """学习计划仅对在线学生账户开放；离线令牌与教师账户在中间件/此处被拒绝。"""
        ctx = current(request)
        if ctx.workspace is None:
            raise HTTPException(403, '仅学生账户可使用今日学习。')
        return attach_round2_store(request, ctx.workspace)

    async def run_coach(func, *args, **kwargs):
        try:
            return await asyncio.to_thread(func, *args, **kwargs)
        except CoachError:
            raise
        except (StudyError,) + STORAGE_ERRORS:
            raise HTTPException(503, '无法读取学习计划，请检查本地数据。') from None

    @api.get('/coach/home')
    async def coach_home(request: Request):
        store = coach_workspace(request)
        return await run_coach(coach_loop.home_view, store.root)

    @api.post('/coach/today/refresh')
    async def coach_today_refresh(request: Request, data: CoachTodayRefresh | None = None):
        store = coach_workspace(request)
        minutes = data.minutes if data is not None else None
        return await run_coach(coach_loop.refresh_plan, store.root, minutes)

    @api.post('/coach/today/complete')
    async def coach_today_complete(request: Request, data: CoachTodayComplete):
        store = coach_workspace(request)
        return await run_coach(coach_loop.complete_task, store.root, data.taskId,
                               round2_store=round2_scope(request))

    @api.get('/coach/review-queue')
    async def coach_review_queue(request: Request):
        store = coach_workspace(request)
        return await run_coach(coach_loop.review_queue, store.root)

    @api.post('/coach/review/complete')
    async def coach_review_complete(request: Request, data: CoachReviewDone):
        store = coach_workspace(request)
        return await run_coach(coach_loop.complete_review, store.root, data.itemId, data.rating,
                               round2_store=round2_scope(request))

    @api.post('/coach/variants/generate')
    async def coach_variants_generate(request: Request, data: CoachVariantsGenerate):
        store = coach_workspace(request)
        return await run_coach(coach_loop.variants_generate, store.root, mistake_id=data.mistakeId,
                               knowledge=data.knowledge, topic=data.topic, error_type=data.errorType,
                               count=data.count)

    @api.post('/coach/variants/ai-generate', status_code=202)
    async def coach_variants_ai_generate(request: Request, data: CoachVariantsAiGenerate):
        # 旧入口只做协议适配：与 /round2/tasks/variant 共用预览授权、幂等与后台任务实现，
        # 未获授权时不发送任何模型请求。
        from .round2.contracts import Round2Error
        from .round2.tasks import submit_variant

        payload = data.model_dump()
        try:
            runtime = round2_runtime(request, payload)
            result = await submit_variant(runtime, payload, scheduler=scheduler, lock=submit_lock)
        except Round2Error:
            raise
        except CoachError:
            raise
        except (StudyError,) + STORAGE_ERRORS:
            raise HTTPException(503, '无法读取学习计划，请检查本地数据。') from None
        task = result['task']
        view = result.get('job')
        if view is None:
            # 进程重启后旧任务仍在 Round2 存储里；旧协议只认内存 /jobs，这里按同一状态合成视图。
            view = {'id': task['jobId'], 'state': task['state'], 'answer': '', 'reasoning': '',
                    'error': task.get('error', '') if task['state'] == 'failed' else '',
                    'suggestion': None, 'subagent': None,
                    'practice': {'kind': 'variant', 'result': None,
                                 'variant': task.get('result') if task['state'] == 'completed' else None},
                    'usage': None}
        combined = dict(view)
        combined.update({'taskId': task['id'], 'task': task, 'reused': result['reused']})
        return combined

    @api.post('/coach/variants/submit')
    async def coach_variants_submit(request: Request, data: CoachVariantsSubmit):
        store = coach_workspace(request)
        answers = [item.model_dump() for item in data.answers]
        return await run_coach(coach_loop.variants_submit, store.root, data.sessionId, answers,
                               round2_store=round2_scope(request))

    @api.get('/coach/knowledge')
    async def coach_knowledge(request: Request, focus: str = '', subject: str = ''):
        store = coach_workspace(request)
        if len(focus) > 80:
            raise HTTPException(422, '知识点名称过长。')
        if len(subject) > 30:
            raise HTTPException(422, '学科名称过长。')
        return await run_coach(coach_loop.graph_view, store.root, focus, subject)

    @api.get('/coach/mastery/history')
    async def coach_mastery_history(request: Request):
        store = coach_workspace(request)
        return await run_coach(coach_loop.mastery_history, store.root)

    @api.get('/coach/forgetting')
    async def coach_forgetting(request: Request):
        store = coach_workspace(request)
        return await run_coach(coach_loop.forgetting_view, store.root)

    @api.get('/coach/retests')
    async def coach_retests(request: Request):
        store = coach_workspace(request)
        return await run_coach(coach_loop.retest_list, store.root)

    @api.post('/coach/retest/generate')
    async def coach_retest_generate(request: Request, data: CoachRetestGenerate):
        store = coach_workspace(request)
        return await run_coach(coach_loop.retest_generate, store.root, knowledge=list(data.knowledge),
                               count=data.count)

    @api.post('/coach/retest/submit')
    async def coach_retest_submit(request: Request, data: CoachRetestSubmit):
        store = coach_workspace(request)
        answers = [item.model_dump() for item in data.answers]
        return await run_coach(coach_loop.retest_submit, store.root, data.retestId, answers,
                               round2_store=round2_scope(request))

    @api.post('/coach/daily/generate')
    async def coach_daily_generate(request: Request, data: CoachDailyGenerate | None = None):
        store = coach_workspace(request)
        count = data.count if data is not None else None
        return await run_coach(coach_loop.daily_generate, store.root, count)

    @api.post('/coach/daily/submit')
    async def coach_daily_submit(request: Request, data: CoachDailySubmit):
        store = coach_workspace(request)
        answers = [item.model_dump() for item in data.answers]
        return await run_coach(coach_loop.daily_submit, store.root, data.sessionId, answers)

    @api.post('/coach/grade/review', status_code=202)
    async def coach_grade_review(request: Request, data: CoachGradeReview):
        coach_workspace(request)
        workspace, provider, options = practice_context(request, data.model, data.effort)
        payload = dict(question=data.question.strip(), expected=data.expected.strip(),
                       accept=[item.strip() for item in data.accept if item.strip()],
                       answer=data.answer.strip(), type=data.type.strip() or 'fill',
                       knowledge=data.knowledge.strip(), force=bool(data.force))
        if not payload['answer']:
            raise HTTPException(422, '请先填写学生答案再复核。')
        if not (payload['expected'] or payload['accept']):
            raise HTTPException(422, '缺少标准答案，无法复核。')
        return submit_practice(request, provider, options, 'grade', payload, workspace)

    add_textbook_routes(api, auth, bearer, current, textbook, provider_for=active_provider)
    return api
