"""Isolated UI test backend for DeepSeek key management. Never installed in the application backend.

Mirrors tests/suggestion_mock.py: the desktop app starts this file as `backend.__main__`. It
implements the fixed key-management contract locally, reuses the real account database and
DPAPI helper, makes no network calls and only accepts clearly fake keys of the form
`sk-xxx-unit-test-only-...`. The full key is never logged, returned or placed in a response;
/status only exposes the fixed-width masked summary. FINEDU_DEEPSEEK_KEY is ignored on purpose.

Environment:
  FINEDU_TEST_ROOT  repository root (required)
"""
import base64
import hashlib
import json
import os
import re
import secrets
import socket
import sys
import threading
from datetime import datetime, timezone
from pathlib import Path

root = Path(os.environ["FINEDU_TEST_ROOT"])
sys.path.insert(0, str(root / ".venv" / "Lib" / "site-packages"))
import backend
backend.__path__ = [str(root / "backend")]

import uvicorn
from fastapi import FastAPI, HTTPException, Request
from fastapi.responses import JSONResponse

from backend.accounts import (DEMO_ACCOUNTS, AccountStore, AlreadyRegistered, Auth, InvalidPassword, Locked,
                              RegistrationError, Unavailable, _derive, parse_password)
from backend.vault import dpapi, valid_key

AUTH_FREE = ('/auth/state', '/auth/login', '/auth/register')
PASSWORD_RULE = '密码长度需为 1–128 位，且不含控制字符。'
FAKE_KEY = re.compile(r'sk-[a-z0-9]{3}-unit-test-only-[a-z0-9-]+')
MASK_CHAR = '\u2022'
MASK_LENGTH = 8
VISIBLE_PREFIX = 6
MOCK_MODELS = [{'id': 'deepseek-mock', 'name': 'DeepSeek 模拟模型', 'levels': ['none'],
                'defaultLevel': 'none', 'limit': 8192, 'contextWindow': 65536}]


def _store_path() -> Path:
    return Path(os.environ['LOCALAPPDATA']) / 'FinEduApp' / 'key-mock.json'


def _now() -> str:
    return datetime.now(timezone.utc).replace(microsecond=0).isoformat().replace('+00:00', 'Z')


def _read_store() -> dict:
    try:
        data = json.loads(_store_path().read_text(encoding='utf-8'))
        return data if isinstance(data, dict) else {}
    except (OSError, ValueError):
        return {}


def _write_store(data: dict) -> None:
    path = _store_path()
    path.parent.mkdir(parents=True, exist_ok=True)
    temp = path.with_name(path.name + '.tmp')
    temp.write_text(json.dumps(data), encoding='utf-8')
    os.replace(temp, path)


def _fake_key(value: bytes) -> str | None:
    """Only clearly fake test keys are accepted, so a real key can never be stored by the mock."""
    if not 8 <= len(value) <= 512 or not valid_key(value):
        return None
    try:
        text = value.decode('ascii')
    except UnicodeDecodeError:
        return None
    return text if FAKE_KEY.fullmatch(text) else None


def _mask(key: str) -> str:
    return key[:VISIBLE_PREFIX] + MASK_CHAR * MASK_LENGTH


def _decode_envelope(text: object, message: str) -> bytes:
    if not isinstance(text, str):
        raise HTTPException(400, message)
    try:
        return base64.b64decode(text, validate=True)
    except ValueError:
        raise HTTPException(400, message) from None


def _unprotect_key(envelope: bytes) -> str:
    """Keys are DPAPI-protected printable ASCII bytes (8–512, every byte 33–126), exactly like
    the real backend's valid_key(); UTF-16LE envelopes are rejected instead of being accepted leniently."""
    try:
        raw = dpapi(envelope, decrypt=True)
    except OSError:
        raise HTTPException(400, '密钥格式不正确，请检查后重试。') from None
    if not valid_key(raw):
        raise HTTPException(400, '密钥格式不正确，请检查后重试。')
    try:
        text = raw.decode('ascii')
    except UnicodeDecodeError:
        raise HTTPException(400, '密钥格式不正确，请检查后重试。') from None
    if not FAKE_KEY.fullmatch(text):
        raise HTTPException(400, '密钥格式不正确，请检查后重试。')
    return text


def create_app(token: str) -> FastAPI:
    auth = Auth(AccountStore())
    auth.load()
    contexts: dict[str, dict] = {}
    api = FastAPI(docs_url=None, redoc_url=None, openapi_url=None)

    @api.middleware('http')
    async def guard(request: Request, call_next):
        no_store = {'Cache-Control': 'no-store'}
        supplied = request.headers.get('X-FinEdu-Session', '').encode('latin1')
        if 'origin' in request.headers or not secrets.compare_digest(supplied, token.encode()):
            return JSONResponse({'detail': '拒绝访问。'}, status_code=403, headers=no_store)
        if request.url.path not in AUTH_FREE and not auth.verify(request.headers.get('X-FinEdu-Auth', '').encode('utf-8')):
            return JSONResponse({'detail': '请先登录。'}, status_code=401, headers=no_store)
        response = await call_next(request)
        response.headers['Cache-Control'] = 'no-store'
        return response

    def bearer(request: Request) -> bytes:
        return request.headers.get('X-FinEdu-Auth', '').encode('utf-8')

    def username_of(request: Request) -> str:
        name = auth.username(bearer(request))
        if not name:
            raise HTTPException(401, '请先登录。')
        return name

    def context_of(username: str) -> dict:
        return contexts.setdefault(username, _load_context(username))

    def _load_context(username: str) -> dict:
        record = _read_store().get(username)
        if not isinstance(record, dict) or not isinstance(record.get('blob'), str):
            return {'key': None, 'load_error': False, 'source': 'none', 'updated_at': None}
        try:
            blob = base64.b64decode(record['blob'], validate=True)
            key = _fake_key(dpapi(blob, decrypt=True))
            if key is None:
                raise ValueError('invalid key')
            return {'key': key, 'load_error': False, 'source': 'database', 'updated_at': record.get('updatedAt')}
        except Exception:
            return {'key': None, 'load_error': True, 'source': 'none', 'updated_at': record.get('updatedAt')}

    def status_payload(username: str) -> dict:
        ctx = context_of(username)
        key = ctx['key']
        return {
            'configured': key is not None,
            'loadError': ctx['load_error'],
            'stored': key is not None,
            'masked': _mask(key) if key is not None else None,
            'source': ctx['source'],
            'updatedAt': ctx['updated_at'],
            'demo': username in DEMO_ACCOUNTS,
        }

    async def read_password(envelope: bytes) -> bytes:
        try:
            value = dpapi(envelope, decrypt=True)
        except OSError:
            raise HTTPException(400, '密码解密失败，请重新输入。') from None
        text = parse_password(value)
        if text is None:
            raise HTTPException(400, PASSWORD_RULE)
        return text.encode('utf-8')

    def verify_current_password(username: str, password: bytes) -> None:
        try:
            record = auth.store.get(username)
        except Exception:
            record = None
        if record is None:
            raise HTTPException(401, '当前密码不正确。')
        digest = _derive(password, record['salt'], record['iterations'])
        if not secrets.compare_digest(digest, record['hash']):
            raise HTTPException(401, '当前密码不正确。')

    @api.get('/auth/state')
    async def auth_state(request: Request):
        return auth.state(bearer(request))

    @api.post('/auth/register', status_code=201)
    async def register(request: Request):
        try:
            data = await request.json()
            required = {'username', 'email', 'password'}
            if (not isinstance(data, dict) or not required <= set(data) or not set(data) <= required | {'key'}
                    or not all(isinstance(data[name], str) for name in data)):
                raise ValueError
            envelope = base64.b64decode(data['password'], validate=True)
        except (ValueError, RecursionError):
            raise HTTPException(400, '请检查注册信息。') from None
        key = None
        if 'key' in data:
            key = _unprotect_key(_decode_envelope(data['key'], '密钥格式不正确，请检查后重试。'))
        password = await read_password(envelope)
        username = data['username'].strip()
        try:
            auth.register(username, data['email'].strip(), password)
        except AlreadyRegistered as exc:
            raise HTTPException(409, str(exc)) from None
        except RegistrationError as exc:
            raise HTTPException(400, str(exc)) from None
        except Unavailable:
            raise HTTPException(503, '账户数据不可用，请检查本地账户数据库。') from None
        if key is not None:
            store = _read_store()
            store[username] = {'blob': base64.b64encode(dpapi(key.encode('ascii'), decrypt=False)).decode('ascii'),
                               'updatedAt': _now()}
            _write_store(store)
        return {'username': username}

    @api.post('/auth/login')
    async def login(request: Request):
        username = request.query_params.get('username', '')
        password = await read_password(await request.body())
        try:
            issued, salt = auth.login(username, password)
        except InvalidPassword:
            raise HTTPException(401, '账号或密码不正确。') from None
        except Locked:
            raise HTTPException(429, '登录尝试过多，请稍后再试。') from None
        except Unavailable:
            raise HTTPException(503, '账户数据不可用，请检查本地账户数据库。') from None
        contexts[username] = _load_context(username)
        profile = None if username in DEMO_ACCOUNTS else hashlib.sha256(salt).hexdigest()[:32]
        return {'token': issued, 'username': username, 'profile': profile}

    @api.delete('/auth/logout')
    async def logout(request: Request):
        auth.logout(bearer(request))
        return {'authenticated': False}

    @api.get('/status')
    async def status(request: Request):
        return status_payload(username_of(request))

    @api.get('/models')
    async def models(request: Request):
        username = username_of(request)
        if context_of(username)['key'] is None:
            raise HTTPException(409, '请先配置 DeepSeek 密钥。')
        return {'models': MOCK_MODELS}

    @api.put('/key')
    async def save_key(request: Request):
        username = username_of(request)
        try:
            data = await request.json()
        except ValueError:
            raise HTTPException(400, '请检查请求内容。') from None
        if not isinstance(data, dict) or set(data) != {'password', 'key'}:
            raise HTTPException(400, '请检查请求内容。')
        password = await read_password(_decode_envelope(data['password'], '请检查请求内容。'))
        verify_current_password(username, password)
        key = _unprotect_key(_decode_envelope(data['key'], '密钥格式不正确，请检查后重试。'))
        store = _read_store()
        updated = _now()
        store[username] = {'blob': base64.b64encode(dpapi(key.encode('ascii'), decrypt=False)).decode('ascii'),
                           'updatedAt': updated}
        _write_store(store)
        contexts[username] = {'key': key, 'load_error': False, 'source': 'database', 'updated_at': updated}
        return status_payload(username)

    @api.delete('/key')
    async def remove_key(request: Request):
        username = username_of(request)
        try:
            data = await request.json()
        except ValueError:
            raise HTTPException(400, '请检查请求内容。') from None
        if not isinstance(data, dict) or set(data) != {'password'}:
            raise HTTPException(400, '请检查请求内容。')
        password = await read_password(_decode_envelope(data['password'], '请检查请求内容。'))
        verify_current_password(username, password)
        store = _read_store()
        if username in store:
            del store[username]
            _write_store(store)
        contexts[username] = {'key': None, 'load_error': False, 'source': 'none', 'updated_at': None}
        return status_payload(username)

    @api.post('/key/test')
    async def test_key(request: Request):
        username = username_of(request)
        try:
            data = await request.json()
        except ValueError:
            data = {}
        if not isinstance(data, dict) or not set(data) <= {'key'}:
            raise HTTPException(400, '请检查请求内容。')
        if 'key' in data:
            key = _unprotect_key(_decode_envelope(data['key'], '密钥格式不正确，请检查后重试。'))
        else:
            key = context_of(username)['key']
            if key is None:
                raise HTTPException(400, '尚未配置密钥。')
        # Simulated result only: never contacts DeepSeek.
        return {'ok': True, 'message': '连接成功：模拟 DeepSeek 服务返回 1 个可用模型。', 'models': 1}

    return api


def main():
    token = secrets.token_urlsafe(32)
    server = uvicorn.Server(uvicorn.Config(
        create_app(token), access_log=False, log_level='critical',
        proxy_headers=False, ws='none', timeout_graceful_shutdown=3,
    ))

    def watch_parent():
        try:
            sys.stdin.buffer.read(1)
        finally:
            server.should_exit = True

    with socket.socket() as sock:
        sock.bind(('127.0.0.1', 0))
        sock.listen(128)
        print(json.dumps({'port': sock.getsockname()[1], 'session': token}), flush=True)
        threading.Thread(target=watch_parent, daemon=True, name='parent-watch').start()
        server.run(sockets=[sock])


if __name__ == '__main__':
    main()
