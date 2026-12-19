"""Standalone sharing test server (API v1) for local integration work.

Serves the six /sharing/v1 routes from backend.sharing against a real account
database and its own storage directory, so the desktop contract can be
exercised before the production service exists. It binds 127.0.0.1 only, needs
no DeepSeek key and never touches the user's own sharing directory.

Start it from the repository root:

    python tests/sharing_test_server.py --port 8791

Environment overrides: FINEDU_TEST_SERVER_PORT, FINEDU_TEST_SERVER_ACCOUNTS,
FINEDU_TEST_SERVER_ROOT, FINEDU_TEST_SERVER_SESSION.
"""
from __future__ import annotations

import argparse
import asyncio
import hashlib
import os
import secrets
import sys
from concurrent.futures import ThreadPoolExecutor
from contextlib import asynccontextmanager, suppress
from pathlib import Path

REPO = Path(__file__).resolve().parents[1]
if str(REPO) not in sys.path:
    sys.path.insert(0, str(REPO))

import uvicorn
from fastapi import FastAPI, HTTPException, Request
from fastapi.responses import JSONResponse

from backend.accounts import (DEMO_ACCOUNTS, AccountStore, Auth, InvalidPassword, Locked,
                              Unavailable, parse_password)
from backend.sharing import SharingService, add_sharing_routes
from backend.vault import dpapi

AUTH_FREE = ('/auth/state', '/auth/login')
DEFAULT_PORT = 8791
PASSWORD_RULE = '密码长度需为 1–128 位，且不含控制字符。'
ACCOUNT_UNAVAILABLE = '账户数据不可用，请检查本地账户数据库。'
LOCAL_APPDATA = Path(os.environ.get('LOCALAPPDATA', '.'))
DEFAULT_ACCOUNTS = LOCAL_APPDATA / 'FinEduApp' / 'account.sqlite3'
DEFAULT_ROOT = LOCAL_APPDATA / 'FinEduApp' / 'sharing-test-server'
REAL_SHARING = LOCAL_APPDATA / 'FinEduApp' / 'sharing'


def create_app(session: str, accounts_path: Path, root: Path) -> FastAPI:
    """Build the app: real account logins plus the reference sharing routes."""
    if not accounts_path.is_file():
        raise SystemExit(f'账户数据库不存在，请用 --accounts 指定：{accounts_path}')
    auth = Auth(AccountStore(accounts_path))
    service = SharingService(root / 'sharing')
    account_lock = asyncio.Lock()
    pool: ThreadPoolExecutor

    @asynccontextmanager
    async def lifespan(app: FastAPI):
        nonlocal pool
        with ThreadPoolExecutor(max_workers=1, thread_name_prefix='sharing') as pool:
            loop = asyncio.get_running_loop()
            # Login only reads the account database; storage lives under its own root.
            await loop.run_in_executor(pool, auth.load)
            await loop.run_in_executor(pool, service.load)

            async def collect():
                while True:
                    await asyncio.sleep(60)
                    async with service.lock:
                        service.cleanup()

            reaper = asyncio.create_task(collect())
            try:
                yield
            finally:
                reaper.cancel()
                with suppress(asyncio.CancelledError):
                    await reaper

    api = FastAPI(lifespan=lifespan, docs_url=None, redoc_url=None, openapi_url=None)

    @api.middleware('http')
    async def authorize(request: Request, call_next):
        no_store = {'Cache-Control': 'no-store'}
        supplied = request.headers.get('X-FinEdu-Session', '').encode('latin1')
        if 'origin' in request.headers or not secrets.compare_digest(supplied, session.encode()):
            return JSONResponse({'detail': '拒绝访问。'}, status_code=403, headers=no_store)
        if request.method in ('PUT', 'POST'):
            limit = 4096 if request.method == 'PUT' or request.url.path.startswith('/auth/') else 200_000
            size = request.headers.get('Content-Length', '')
            if ('transfer-encoding' in request.headers or not size.isdecimal()
                    or len(size) > 6 or int(size) > limit):
                return JSONResponse({'detail': '请求大小无效。'}, status_code=413, headers=no_store)
        if request.url.path not in AUTH_FREE and not auth.verify(
                request.headers.get('X-FinEdu-Auth', '').encode('utf-8')):
            return JSONResponse({'detail': '请先登录。'}, status_code=401, headers=no_store)
        response = await call_next(request)
        response.headers['Cache-Control'] = 'no-store'
        return response

    def bearer(request: Request) -> bytes:
        return request.headers.get('X-FinEdu-Auth', '').encode('utf-8')

    @api.get('/auth/state')
    async def auth_state(request: Request):
        return await asyncio.get_running_loop().run_in_executor(pool, auth.state, bearer(request))

    @api.post('/auth/login')
    async def login(request: Request):
        username = request.query_params.get('username', '')
        envelope = await request.body()
        loop = asyncio.get_running_loop()
        try:
            value = await loop.run_in_executor(pool, lambda: dpapi(envelope, decrypt=True))
        except OSError:
            raise HTTPException(400, '密码解密失败，请重新输入。') from None
        text = parse_password(value)
        if text is None:
            raise HTTPException(400, PASSWORD_RULE)
        async with account_lock:
            try:
                token, salt = await loop.run_in_executor(pool, auth.login, username, text.encode('utf-8'))
            except InvalidPassword:
                raise HTTPException(401, '账号或密码不正确。') from None
            except Locked:
                raise HTTPException(429, '登录尝试过多，请稍后再试。') from None
            except Unavailable:
                raise HTTPException(503, ACCOUNT_UNAVAILABLE) from None
        # Match backend.api's account directory ID without loading keys or opening a workspace.
        profile = None if username in DEMO_ACCOUNTS else hashlib.sha256(salt).hexdigest()[:32]
        return {'token': token, 'username': username, 'profile': profile}

    @api.delete('/auth/logout')
    async def logout(request: Request):
        await service.revoke_session(bearer(request))
        auth.logout(bearer(request))
        return {'authenticated': False}

    add_sharing_routes(api, auth, bearer, service)
    return api


def main(argv: list[str] | None = None) -> None:
    parser = argparse.ArgumentParser(description='FinEdu 共享平台 v1 本地测试服务端')
    parser.add_argument('--port', type=int,
                        default=int(os.environ.get('FINEDU_TEST_SERVER_PORT', DEFAULT_PORT)))
    parser.add_argument('--accounts', default=os.environ.get('FINEDU_TEST_SERVER_ACCOUNTS',
                                                             str(DEFAULT_ACCOUNTS)))
    parser.add_argument('--root', default=os.environ.get('FINEDU_TEST_SERVER_ROOT', str(DEFAULT_ROOT)))
    parser.add_argument('--session', default=os.environ.get('FINEDU_TEST_SERVER_SESSION')
                        or secrets.token_urlsafe(24))
    args = parser.parse_args(argv)
    accounts = Path(args.accounts).expanduser()
    root = Path(args.root).expanduser()
    target = (root / 'sharing').resolve()
    real = REAL_SHARING.resolve()
    if target == real or real in target.parents:
        raise SystemExit('存储目录不能是正式的共享目录，请另选 --root。')
    app = create_app(args.session, accounts, root)
    print(f'共享平台测试服务端：http://127.0.0.1:{args.port}/sharing/v1', flush=True)
    print(f'会话令牌 X-FinEdu-Session：{args.session}', flush=True)
    print(f'账户库（仅读取登录校验）：{accounts}', flush=True)
    print(f'存储目录：{target}', flush=True)
    uvicorn.run(app, host='127.0.0.1', port=args.port, log_level='warning')


if __name__ == '__main__':
    main()
