"""Tests for the unified C server (server-c/): authority service + sharing platform.

The executable is started as a real subprocess on loopback. Authority routes
(provisioning, enrollment, device authorization, revocation) live next to the
six /sharing/v1 routes. Sharing requests authenticate with the short-lived
Ed25519 online access token issued by the same server
("Authorization: Bearer <accessToken>"); the long-lived offline license is
rejected there.
"""
from __future__ import annotations

import concurrent.futures
import hashlib
import json
import os
import sqlite3
import shutil
import socket
import subprocess
import sys
import threading
import time
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory

import httpx

REPO = Path(__file__).resolve().parents[1]
for _path in (str(REPO), str(Path(__file__).resolve().parent)):
    if _path not in sys.path:
        sys.path.insert(0, _path)

from authority_py import ed25519  # noqa: E402
from authority_py.tokens import (b64url_decode, key_id, sign_token, verify_access,  # noqa: E402
                                 verify_binding, verify_license)

SERVER_DIR = REPO / 'server-c'
BUILD_PS1 = SERVER_DIR / 'build.ps1'
EXE = SERVER_DIR / 'build' / 'finedu_server_c.exe'
ADMIN = 'admin-token-for-tests-0123456789'
ISSUER = 'finedu-authority'
MSG_DENIED = '拒绝访问。'
MSG_TOO_LARGE = '请求大小无效。'
MSG_LOGIN = '请先登录。'
MSG_NOT_FOUND = '资源不存在或已撤回。'
MSG_FORBIDDEN = '当前账户没有执行此操作的权限。'

_BUILT = False


def ensure_built() -> None:
    global _BUILT
    if _BUILT and EXE.is_file():
        return
    if not EXE.is_file():
        shell = shutil.which('powershell') or shutil.which('powershell.exe') or shutil.which('pwsh')
        if not shell:
            raise AssertionError('PowerShell is required to build the unified C server')
        proc = subprocess.run(
            [shell, '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', str(BUILD_PS1)],
            cwd=str(SERVER_DIR), capture_output=True, text=True, encoding='utf-8', errors='replace',
            timeout=600)
        if proc.returncode != 0:
            raise AssertionError(f'unified server build failed ({proc.returncode}):\n{proc.stdout}\n{proc.stderr}')
    if not EXE.is_file():
        raise AssertionError(f'unified server executable missing after build: {EXE}')
    _BUILT = True


def free_port() -> int:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as sock:
        sock.bind(('127.0.0.1', 0))
        return int(sock.getsockname()[1])


def clean_env(extra: dict | None = None) -> dict:
    env = dict(os.environ)
    for name in ('FINEDU_AUTHORITY_DB', 'FINEDU_AUTHORITY_ADMIN_TOKEN', 'FINEDU_SERVER_ROOT',
                 'FINEDU_SERVER_PORT', 'FINEDU_ACCESS_TTL', 'FINEDU_MAX_CONNECTIONS'):
        env.pop(name, None)
    if extra:
        env.update(extra)
    return env


def run_cli(*args, env=None, timeout=30):
    return subprocess.run([str(EXE), *args], capture_output=True, text=True, encoding='utf-8',
                          errors='replace', timeout=timeout, env=clean_env(env))


def make_key(folder: Path, name: str = 'signing-key.json') -> dict:
    key_path = folder / name
    proc = run_cli('keygen', '--out', str(key_path))
    if proc.returncode != 0:
        raise AssertionError(f'keygen failed: {proc.stderr}')
    document = json.loads(key_path.read_text(encoding='utf-8'))
    seed = b64url_decode(document['seed'], max_bytes=64)
    public = ed25519.public_key(seed)
    assert public == b64url_decode(document['publicKey'], max_bytes=64)
    assert document['keyId'] == key_id(public)
    summary = json.loads(proc.stdout)
    assert summary == {'publicKey': document['publicKey'], 'keyId': document['keyId']}
    return {'path': key_path, 'document': document, 'seed': seed, 'public': public,
            'kid': document['keyId']}


def sign_license(seed: bytes, issuer: str, kid: str, *, sub: str, device: str, role: str,
                 iat: int | None = None, nbf: int | None = None, exp: int | None = None,
                 offline_until: int | None = None, epoch: int = 0) -> str:
    now = int(time.time())
    iat = now if iat is None else iat
    nbf = iat if nbf is None else nbf
    exp = iat + 3600 if exp is None else exp
    offline_until = exp if offline_until is None else offline_until
    payload = {
        'v': 1, 'typ': 'finedu.license', 'iss': issuer, 'kid': kid,
        'sub': sub, 'device': device, 'role': role, 'iat': iat, 'nbf': nbf,
        'exp': exp, 'offlineUntil': offline_until, 'epoch': epoch, 'jti': 'a' * 24,
    }
    return sign_token(seed, payload)


def sign_access(seed: bytes, issuer: str, kid: str, *, sub: str, device: str, role: str,
                iat: int | None = None, nbf: int | None = None, exp: int | None = None,
                epoch: int = 0) -> str:
    now = int(time.time())
    iat = now if iat is None else iat
    nbf = iat if nbf is None else nbf
    exp = iat + 900 if exp is None else exp
    payload = {
        'v': 1, 'typ': 'finedu.access', 'iss': issuer, 'kid': kid,
        'sub': sub, 'device': device, 'role': role, 'iat': iat, 'nbf': nbf,
        'exp': exp, 'epoch': epoch, 'jti': 'b' * 24,
    }
    return sign_token(seed, payload)


def upload_resource(server: UnifiedServer, auth: dict, title: str, file_name: str, data: bytes) -> str:
    digest = hashlib.sha256(data).hexdigest()
    with server.client(auth) as c:
        created = c.post('/sharing/v1/uploads', json={
            'kind': 'document', 'title': title, 'description': '', 'fileName': file_name,
            'size': len(data), 'sha256': digest})
        assert created.status_code == 201, created.text
        upload_id = created.json()['uploadId']
        part = c.post(f'/sharing/v1/uploads/{upload_id}/parts/0', content=data,
                      headers={'Content-Type': 'application/octet-stream'})
        assert part.status_code == 204, part.text
        done = c.post(f'/sharing/v1/uploads/{upload_id}/complete', content=b'')
        assert done.status_code == 204, done.text
    with server.client(auth) as c:
        page = c.get('/sharing/v1/resources', params={'limit': 20, 'mine': 'true', 'q': ''})
        assert page.status_code == 200, page.text
        for item in page.json()['items']:
            if item['title'] == title:
                return item['id']
    raise AssertionError(f'uploaded resource not found: {title}')


class UnifiedServer:
    def __init__(self, folder: Path, key: dict | None = None, db_name: str = 'authority.sqlite3',
                 root_name: str = 'root', admin: str | None = ADMIN, issuer: str | None = None,
                 start: bool = True, env_token: str | None = None,
                 extra_args: list[str] | None = None):
        self.folder = folder
        self.key = key if key is not None else make_key(folder)
        self.db = folder / db_name
        self.root = folder / root_name
        self.port = free_port()
        self.url = f'http://127.0.0.1:{self.port}'
        self.admin = admin
        self.issuer = issuer
        self.env_token = env_token
        self.extra_args = list(extra_args or [])
        self.proc: subprocess.Popen | None = None
        self.banner = ''
        self.stderr = ''
        if start:
            self.start()

    def start(self) -> None:
        ensure_built()
        env = clean_env()
        if self.admin is not None:
            env['FINEDU_AUTHORITY_ADMIN_TOKEN'] = self.admin
        elif self.env_token is not None:
            env['FINEDU_AUTHORITY_ADMIN_TOKEN'] = self.env_token
        args = [str(EXE), 'serve', '--db', str(self.db), '--key', str(self.key['path']),
                '--root', str(self.root), '--port', str(self.port)]
        if self.issuer:
            args += ['--issuer', self.issuer]
        args += self.extra_args
        self.proc = subprocess.Popen(args, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True,
                                     encoding='utf-8', errors='replace', env=env)
        deadline = time.time() + 15
        while time.time() < deadline:
            if self.proc.poll() is not None:
                out, err = self.proc.communicate(timeout=5)
                raise AssertionError(f'unified server exited early ({self.proc.returncode}): {out} {err}')
            try:
                response = httpx.get(self.url + '/health', timeout=0.5, trust_env=False)
                if response.status_code == 200:
                    return
            except httpx.HTTPError:
                pass
            time.sleep(0.03)
        self.stop()
        raise AssertionError('unified server did not become ready')

    def stop(self) -> None:
        if self.proc is None:
            return
        if self.proc.poll() is None:
            self.proc.terminate()
        try:
            out, err = self.proc.communicate(timeout=5)
        except subprocess.TimeoutExpired:
            self.proc.kill()
            out, err = self.proc.communicate()
        if not self.banner:
            self.banner = out or ''
        if not self.banner and err:
            self.banner = err
        if err:
            self.stderr += err
        self.proc = None

    def client(self, headers: dict | None = None) -> httpx.Client:
        return httpx.Client(base_url=self.url, timeout=5.0, trust_env=False, headers=headers or {})

    # ---- authority helpers ----
    def admin_headers(self) -> dict:
        return {'X-Authority-Admin': self.admin or ''}

    def create_user(self, login: str, role: str, org: str | None = None) -> dict:
        payload = {'login': login, 'role': role}
        if org is not None:
            payload['org'] = org
        with self.client(self.admin_headers()) as c:
            r = c.post('/admin/users', json=payload)
            assert r.status_code == 201, r.text
            return r.json()

    def enroll_device(self, user_id: str, secret: str | None = None, label: str = 'lab') -> dict:
        secret = secret or 's' * 32
        with self.client(self.admin_headers()) as c:
            e = c.post('/admin/enrollments', json={'userId': user_id})
            assert e.status_code == 201, e.text
            en = c.post('/v1/enroll', json={'code': e.json()['code'], 'deviceSecret': secret,
                                            'label': label})
            assert en.status_code == 201, en.text
            data = en.json()
        headers = {'X-Device-Id': data['deviceId'], 'X-Device-Secret': secret}
        with self.client(headers) as c:
            a = c.post('/v1/device/authorize')
            assert a.status_code == 200, a.text
            grant = a.json()
        return {'deviceId': data['deviceId'], 'userId': data['userId'], 'role': data['role'],
                'secret': secret, 'binding': data['binding'], 'license': grant['license'],
                'accessToken': grant['accessToken'], 'expiresAt': grant['expiresAt'],
                'offlineExpiresAt': grant['offlineExpiresAt'],
                'accessExpiresAt': grant['accessExpiresAt'], 'deviceHeaders': headers,
                'auth': {'Authorization': 'Bearer ' + grant['accessToken']}}

    def make_identity(self, login: str, role: str, org: str | None = None) -> dict:
        user = self.create_user(login, role, org)
        enrolled = self.enroll_device(user['userId'])
        enrolled['login'] = login
        enrolled['role'] = role
        enrolled['org'] = user.get('org', 'default')
        return enrolled

    def fake_license_request(self, license: str, method: str, path: str, **kwargs) -> httpx.Response:
        with self.client({'Authorization': 'Bearer ' + license}) as c:
            return c.request(method, path, **kwargs)


class UnifiedServerTests(unittest.TestCase):
    maxDiff = None

    def setUp(self):
        self._tmp = TemporaryDirectory(prefix='finedu-uni-')
        self.folder = Path(self._tmp.name)
        self.server = UnifiedServer(self.folder)

    def tearDown(self):
        try:
            if self.server.proc is not None:
                self.server.stop()
        finally:
            self._tmp.cleanup()

    # ---- helpers ----
    def upload_document(self, auth: dict, title: str, file_name: str, data: bytes) -> str:
        return upload_resource(self.server, auth, title, file_name, data)

    # ---- tests ----
    def test_health_and_authority_routes_on_same_port(self):
        with self.server.client() as c:
            health = c.get('/health')
            self.assertEqual(health.status_code, 200)
            data = health.json()
            self.assertTrue(data['ok'])
            self.assertEqual(data['issuer'], ISSUER)
            self.assertEqual(data['kid'], self.server.key['kid'])
            self.assertEqual(data['epoch'], 0)
            self.assertEqual(health.headers.get('cache-control'), 'no-store')

            # admin guard
            self.assertEqual(c.post('/admin/users', json={'login': 'x', 'role': 'student'}).status_code, 403)
            self.assertEqual(c.post('/admin/users', json={'login': 'x', 'role': 'student'},
                                    headers={'X-Authority-Admin': 'wrong-token-0123456789'}).status_code, 403)
            created = c.post('/admin/users', json={'login': 'teacher-a', 'role': 'teacher'},
                             headers=self.server.admin_headers())
            self.assertEqual(created.status_code, 201)
            self.assertEqual(created.json()['login'], 'teacher-a')
            dup = c.post('/admin/users', json={'login': 'teacher-a', 'role': 'teacher'},
                         headers=self.server.admin_headers())
            self.assertEqual(dup.status_code, 409)
            bad = c.post('/admin/users', content=b'{"login":"n","role":"teacher","login":"m"}',
                         headers={**self.server.admin_headers(), 'Content-Type': 'application/json'})
            self.assertEqual(bad.status_code, 400)

            # unknown paths and local-only auth routes are not exposed
            self.assertEqual(c.get('/nope').status_code, 404)
            self.assertEqual(c.get('/auth/state').status_code, 404)
            self.assertEqual(c.post('/auth/login?username=teacher', content=b'').status_code, 404)
            self.assertEqual(c.get('/sharing/v1/resources').status_code, 401)

            # storage and provisioning views stay consistent
            users = c.get('/admin/users', headers=self.server.admin_headers())
            self.assertEqual(users.status_code, 200)
            self.assertEqual(users.json()['epoch'], 0)
            self.assertEqual([u['login'] for u in users.json()['users']], ['teacher-a'])

    def test_cli_guardrails(self):
        key_path = self.folder / 'guard-key.json'
        self.assertEqual(run_cli('--help').returncode, 0)
        self.assertEqual(run_cli('bogus').returncode, 2)
        self.assertEqual(run_cli('keygen').returncode, 2)
        self.assertEqual(run_cli('keygen', '--out', str(key_path)).returncode, 0)
        again = run_cli('keygen', '--out', str(key_path))
        self.assertNotEqual(again.returncode, 0)
        self.assertIn('error: ', again.stderr)

        base = ['serve', '--db', str(self.folder / 'guard.sqlite3'), '--key', str(key_path),
                '--root', str(self.folder / 'guard-root')]
        # missing admin token
        proc = run_cli(*base, env={'FINEDU_AUTHORITY_ADMIN_TOKEN': 'short'})
        self.assertEqual(proc.returncode, 2)
        self.assertIn('error: ', proc.stderr)
        # missing key file
        proc = run_cli('serve', '--db', str(self.folder / 'guard.sqlite3'), '--key',
                       str(self.folder / 'missing.json'), '--root', str(self.folder / 'guard-root'),
                       env={'FINEDU_AUTHORITY_ADMIN_TOKEN': ADMIN})
        self.assertEqual(proc.returncode, 2)
        self.assertIn('error: ', proc.stderr)
        # invalid issuer
        proc = run_cli(*base, '--issuer', '', env={'FINEDU_AUTHORITY_ADMIN_TOKEN': ADMIN})
        self.assertEqual(proc.returncode, 2)
        # unused command line / bad port
        proc = run_cli(*base, '--port', '70000', env={'FINEDU_AUTHORITY_ADMIN_TOKEN': ADMIN})
        self.assertEqual(proc.returncode, 2)
        # missing --key
        proc = run_cli('serve', '--db', str(self.folder / 'guard.sqlite3'), '--root',
                       str(self.folder / 'guard-root'), env={'FINEDU_AUTHORITY_ADMIN_TOKEN': ADMIN})
        self.assertEqual(proc.returncode, 2)

    def test_enroll_authorize_and_sharing_lifecycle(self):
        teacher = self.server.make_identity('teacher-1', 'teacher')
        student = self.server.make_identity('student-1', 'student')

        # tokens issued by the C server verify with the independent Python implementation
        claims = verify_binding(self.server.key['public'], teacher['binding'], issuer=ISSUER,
                                kid=self.server.key['kid'])
        self.assertEqual(claims['sub'], teacher['userId'])
        self.assertEqual(claims['role'], 'teacher')
        now = int(time.time())
        lic_claims = verify_license(self.server.key['public'], teacher['license'], issuer=ISSUER,
                                    kid=self.server.key['kid'], now=now,
                                    subject=teacher['userId'], device=teacher['deviceId'], role='teacher')
        self.assertEqual(lic_claims['typ'], 'finedu.license')
        # offline license: short online window (exp) vs longer offline allowance
        self.assertEqual(lic_claims['offlineUntil'], teacher['offlineExpiresAt'])
        self.assertLessEqual(lic_claims['exp'], lic_claims['offlineUntil'])
        self.assertGreaterEqual(lic_claims['exp'], now)
        self.assertLessEqual(lic_claims['exp'] - now, 900 + 5)
        self.assertGreater(lic_claims['offlineUntil'] - lic_claims['exp'], 6 * 86400)
        # short-lived online access token is the sharing credential
        access_claims = verify_access(self.server.key['public'], teacher['accessToken'],
                                      issuer=ISSUER, kid=self.server.key['kid'], now=now,
                                      subject=teacher['userId'], device=teacher['deviceId'],
                                      role='teacher')
        self.assertEqual(access_claims['typ'], 'finedu.access')
        self.assertEqual(access_claims['exp'], teacher['accessExpiresAt'])
        self.assertNotIn('offlineUntil', access_claims)

        # teacher uploads a document
        resource_id = self.upload_document(teacher['auth'], 'Test Doc', 'a.txt', b'abc')

        with self.server.client(teacher['auth']) as c:
            page = c.get('/sharing/v1/resources', params={'limit': 20, 'mine': 'false', 'q': ''})
            self.assertEqual(page.status_code, 200, page.text)
            items = page.json()['items']
            self.assertEqual(len(items), 1)
            item = items[0]
            self.assertEqual(item['id'], resource_id)
            self.assertEqual(item['author'], 'teacher-1')
            self.assertEqual(item['role'], 'teacher')
            self.assertTrue(item['mine'])
            self.assertEqual(item['fileName'], 'a.txt')
            self.assertEqual(item['sha256'], hashlib.sha256(b'abc').hexdigest())
            self.assertEqual(c.get(f'/sharing/v1/resources/{resource_id}/content').content, b'abc')

        with self.server.client(student['auth']) as c:
            page = c.get('/sharing/v1/resources', params={'limit': 20, 'mine': 'false', 'q': 'Test'})
            self.assertEqual(page.status_code, 200, page.text)
            items = page.json()['items']
            self.assertEqual(len(items), 1)
            self.assertEqual(items[0]['author'], 'teacher-1')
            self.assertEqual(items[0]['role'], 'teacher')
            self.assertFalse(items[0]['mine'])
            # cross-user withdraw is rejected
            denied = c.delete(f'/sharing/v1/resources/{resource_id}')
            self.assertEqual(denied.status_code, 403)
            self.assertEqual(denied.json()['detail'], MSG_FORBIDDEN)
            # still downloadable and listable
            self.assertEqual(c.get(f'/sharing/v1/resources/{resource_id}/content').content, b'abc')

            # student publishes their own resource
            student_id = self.upload_document(student['auth'], 'Student Notes', 'notes.txt', b'def')

            mine = c.get('/sharing/v1/resources', params={'limit': 20, 'mine': 'true', 'q': ''})
            self.assertEqual([i['id'] for i in mine.json()['items']], [student_id])
            self.assertTrue(mine.json()['items'][0]['mine'])
            self.assertEqual(mine.json()['items'][0]['role'], 'student')

        with self.server.client(teacher['auth']) as c:
            page = c.get('/sharing/v1/resources', params={'limit': 20, 'mine': 'false', 'q': ''})
            by_id = {i['id']: i for i in page.json()['items']}
            self.assertEqual(set(by_id), {resource_id, student_id})
            self.assertFalse(by_id[student_id]['mine'])
            self.assertEqual(by_id[student_id]['author'], 'student-1')
            self.assertEqual(by_id[student_id]['role'], 'student')
            # teacher can withdraw own resource, then it is gone
            self.assertEqual(c.delete(f'/sharing/v1/resources/{resource_id}').status_code, 204)
            self.assertEqual(c.get(f'/sharing/v1/resources/{resource_id}/content').status_code, 404)
            self.assertEqual(c.delete(f'/sharing/v1/resources/{resource_id}').status_code, 404)

        # restart with the same database and storage root: resources and licenses survive
        self.server.stop()
        self.server.port = free_port()
        self.server.url = f'http://127.0.0.1:{self.server.port}'
        self.server.start()
        with self.server.client(student['auth']) as c:
            page = c.get('/sharing/v1/resources', params={'limit': 20, 'mine': 'true', 'q': ''})
            self.assertEqual(page.status_code, 200, page.text)
            self.assertEqual([i['id'] for i in page.json()['items']], [student_id])
            self.assertEqual(c.get(f'/sharing/v1/resources/{student_id}/content').content, b'def')

    def test_license_validation_rejects_forged_tokens(self):
        teacher = self.server.make_identity('teacher-2', 'teacher')
        self.upload_document(teacher['auth'], 'Doc', 'doc.txt', b'hello')
        key = self.server.key

        # no credential / legacy header only
        with self.server.client() as c:
            r = c.get('/sharing/v1/resources', params={'limit': 20, 'mine': 'false', 'q': ''})
            self.assertEqual(r.status_code, 401)
            self.assertEqual(r.json()['detail'], MSG_LOGIN)
        with self.server.client({'X-FinEdu-Auth': teacher['license']}) as c:
            r = c.get('/sharing/v1/resources', params={'limit': 20, 'mine': 'false', 'q': ''})
            self.assertEqual(r.status_code, 401)

        good = teacher['accessToken']
        bad_tokens = [
            'not-a-token',
            good[:-4] + ('AAAA' if not good.endswith('AAAA') else 'BBBB'),  # tampered signature
            good.split('.')[0] + '.' + 'A' * 86,  # garbage signature
            good + '.extra',  # two dots
            # the long-lived offline license is not accepted as an online credential
            teacher['license'],
            sign_access(key['seed'], ISSUER, key['kid'], sub=teacher['userId'],
                        device=teacher['deviceId'], role='teacher',
                        iat=int(time.time()) - 7200, nbf=int(time.time()) - 7200,
                        exp=int(time.time()) - 3600),  # expired
            sign_access(key['seed'], 'other-issuer', key['kid'], sub=teacher['userId'],
                        device=teacher['deviceId'], role='teacher'),  # wrong issuer
            sign_access(key['seed'], ISSUER, 'wrong-kid', sub=teacher['userId'],
                        device=teacher['deviceId'], role='teacher'),  # wrong kid
            sign_access(key['seed'], ISSUER, key['kid'], sub=teacher['userId'],
                        device=teacher['deviceId'], role='student'),  # role mismatch
            sign_access(key['seed'], ISSUER, key['kid'], sub='usr_' + '0' * 24,
                        device=teacher['deviceId'], role='teacher'),  # subject mismatch
            sign_access(key['seed'], ISSUER, key['kid'], sub=teacher['userId'],
                        device='dev_' + '0' * 24, role='teacher'),  # unknown device
        ]
        # signed by a different key
        other = make_key(self.folder, 'other-key.json')
        bad_tokens.append(sign_access(other['seed'], ISSUER, key['kid'], sub=teacher['userId'],
                                       device=teacher['deviceId'], role='teacher'))

        for token in bad_tokens:
            r = self.server.fake_license_request(
                token, 'GET', '/sharing/v1/resources', params={'limit': 20, 'mine': 'false', 'q': ''})
            self.assertEqual(r.status_code, 401, f'token should be rejected: {token[:40]}... -> {r.text}')

        # Origin header is rejected even with a valid license
        with self.server.client({**teacher['auth'], 'Origin': 'http://evil.example'}) as c:
            r = c.get('/sharing/v1/resources', params={'limit': 20, 'mine': 'false', 'q': ''})
            self.assertEqual(r.status_code, 403)
            self.assertEqual(r.json()['detail'], MSG_DENIED)

        # The same token with lowercase scheme still works
        lower = {'Authorization': 'bearer ' + teacher['accessToken']}
        with self.server.client(lower) as c:
            r = c.get('/sharing/v1/resources', params={'limit': 20, 'mine': 'false', 'q': ''})
            self.assertEqual(r.status_code, 200, r.text)

    def test_revocation_takes_effect_immediately(self):
        teacher = self.server.make_identity('teacher-3', 'teacher')
        self.upload_document(teacher['auth'], 'Doc', 'doc.txt', b'xyz')
        with self.server.client(teacher['auth']) as c:
            self.assertEqual(c.get('/sharing/v1/resources',
                                   params={'limit': 20, 'mine': 'false', 'q': ''}).status_code, 200)
            epoch_before = c.get('/health').json()['epoch']

        with self.server.client(self.server.admin_headers()) as c:
            r = c.post('/admin/revoke', json={'targetType': 'device', 'targetId': teacher['deviceId'],
                                              'reason': 'lost'})
            self.assertEqual(r.status_code, 200)
            self.assertEqual(r.json()['epoch'], epoch_before + 1)
            # idempotent revoke keeps the epoch
            again = c.post('/admin/revoke', json={'targetType': 'device',
                                                  'targetId': teacher['deviceId']})
            self.assertEqual(again.status_code, 200)
            self.assertEqual(again.json()['epoch'], epoch_before + 1)

        # old license no longer opens sharing routes
        for method, path in (('GET', '/sharing/v1/resources'), ('POST', '/sharing/v1/uploads')):
            kw = {'params': {'limit': 20, 'mine': 'false', 'q': ''}} if method == 'GET' else {'json': {}}
            r = self.server.fake_license_request(teacher['accessToken'], method, path, **kw)
            self.assertEqual(r.status_code, 401, r.text)
        with self.server.client(teacher['deviceHeaders']) as c:
            status = c.get('/v1/device/status')
            self.assertEqual(status.status_code, 200)
            self.assertFalse(status.json()['active'])
            self.assertEqual(status.json()['reason'], 'device-revoked')
            self.assertEqual(c.post('/v1/device/authorize').status_code, 403)

        # user-level revocation disables every device of that user
        student = self.server.make_identity('student-3', 'student')
        second = self.server.enroll_device(student['userId'], label='second')
        with self.server.client(self.server.admin_headers()) as c:
            rev = c.post('/admin/revoke', json={'targetType': 'user', 'targetId': student['userId'],
                                                'reason': 'left school'})
            self.assertEqual(rev.status_code, 200)
        for identity in (student, second):
            r = self.server.fake_license_request(
                identity['accessToken'], 'GET', '/sharing/v1/resources',
                params={'limit': 20, 'mine': 'false', 'q': ''})
            self.assertEqual(r.status_code, 401)
            with self.server.client(identity['deviceHeaders']) as c:
                self.assertFalse(c.get('/v1/device/status').json()['active'])

    def test_middleware_limits_and_routing(self):
        teacher = self.server.make_identity('teacher-4', 'teacher')
        # unknown sharing route still needs a credential, then 404
        r = self.server.fake_license_request(teacher['accessToken'], 'GET', '/sharing/v1/nope')
        self.assertEqual(r.status_code, 404)

        # oversized Content-Length is rejected with 413 (the server reads the
        # body per its parser limits before the middleware rejects the size)
        with socket.create_connection(('127.0.0.1', self.server.port), timeout=10) as sock:
            sock.sendall((
                'POST /sharing/v1/uploads HTTP/1.1\r\n'
                f'Host: 127.0.0.1:{self.server.port}\r\n'
                f'Authorization: Bearer {teacher["accessToken"]}\r\n'
                'Content-Type: application/json\r\n'
                'Content-Length: 200001\r\n\r\n').encode('ascii') + b'x' * 200001)
            data = b''
            while True:
                chunk = sock.recv(4096)
                if not chunk:
                    break
                data += chunk
        head, _, body = data.partition(b'\r\n\r\n')
        self.assertTrue(head.startswith(b'HTTP/1.1 413'), head[:80])
        self.assertEqual(json.loads(body.decode('utf-8'))['detail'], MSG_TOO_LARGE)

        # Transfer-Encoding is refused for sharing writes as well
        with socket.create_connection(('127.0.0.1', self.server.port), timeout=5) as sock:
            sock.sendall((
                'POST /sharing/v1/uploads HTTP/1.1\r\n'
                f'Host: 127.0.0.1:{self.server.port}\r\n'
                f'Authorization: Bearer {teacher["accessToken"]}\r\n'
                'Transfer-Encoding: chunked\r\n\r\n0\r\n\r\n').encode('ascii'))
            data = b''
            while True:
                chunk = sock.recv(4096)
                if not chunk:
                    break
                data += chunk
        self.assertTrue(data.startswith(b'HTTP/1.1 413'), data[:80])

        # authority routes enforce their own body limit (400 for bodies > 16384)
        with self.server.client(self.server.admin_headers()) as c:
            r = c.post('/admin/users', content=b'x' * 20000,
                       headers={'Content-Type': 'application/json'})
            self.assertEqual(r.status_code, 400)
        # authority malformed request line still gets a response
        with socket.create_connection(('127.0.0.1', self.server.port), timeout=5) as sock:
            sock.sendall(b'GET /health HTTP/1.1\r\nHost: x\r\n\r\n')
            data = b''
            while True:
                chunk = sock.recv(4096)
                if not chunk:
                    break
                data += chunk
        self.assertTrue(data.startswith(b'HTTP/1.1 200'), data[:80])

    def test_external_teacher_and_boundary_resources_survive_restarts(self):
        accounts = [('teacher-1', 'teacher'), ('teacher', 'teacher'),
                    ('student-1', 'student'), ('student-2', 'student'),
                    ('张老师', 'teacher'), ('t' * 64, 'teacher'), ('math teacher', 'student')]
        published = []
        for login, role in accounts:
            identity = self.server.make_identity(login, role)
            data = ('content-' + login).encode('utf-8')
            rid = self.upload_document(identity['auth'], 'Doc ' + role, 'a.txt', data)
            published.append((identity, rid, data))

        resources = self.server.root / 'sharing' / 'resources'
        for cycle in range(2):
            self.server.stop()
            self.server.port = free_port()
            self.server.url = f'http://127.0.0.1:{self.server.port}'
            self.server.start()
            for identity, rid, data in published:
                with self.server.client(identity['auth']) as c:
                    page = c.get('/sharing/v1/resources',
                                 params={'limit': 100, 'mine': 'false', 'q': ''})
                    self.assertEqual(page.status_code, 200, page.text)
                    by_id = {i['id']: i for i in page.json()['items']}
                    self.assertIn(rid, by_id, f'cycle {cycle}: missing {rid} for {identity["login"]}')
                    item = by_id[rid]
                    self.assertEqual(item['author'], identity['login'])
                    self.assertEqual(item['role'], identity['role'])
                    self.assertEqual(item['sha256'], hashlib.sha256(data).hexdigest())
                    down = c.get(f'/sharing/v1/resources/{rid}/content')
                    self.assertEqual(down.status_code, 200)
                    self.assertEqual(down.content, data)
                self.assertTrue((resources / f'{rid}.json').is_file())
                self.assertEqual((resources / f'{rid}.bin').read_bytes(), data)

    def test_unverifiable_owner_is_kept_hidden_and_recovers(self):
        owner = self.server.make_identity('teacher-hidden', 'teacher')
        other = self.server.make_identity('student-viewer', 'student')
        data = b'hidden-content'
        rid = self.upload_document(owner['auth'], 'Hidden Doc', 'a.txt', data)
        resources = self.server.root / 'sharing' / 'resources'

        self.server.stop()
        conn = sqlite3.connect(str(self.server.db))
        try:
            row = conn.execute('SELECT user_id, login, role, status, created_at FROM users WHERE login = ?',
                               ('teacher-hidden',)).fetchone()
            self.assertIsNotNone(row)
            conn.execute('DELETE FROM users WHERE login = ?', ('teacher-hidden',))
            conn.commit()
        finally:
            conn.close()
        self.server.port = free_port()
        self.server.url = f'http://127.0.0.1:{self.server.port}'
        self.server.start()

        # the resource is not served to anyone while its owner cannot be verified...
        with self.server.client(other['auth']) as c:
            page = c.get('/sharing/v1/resources', params={'limit': 20, 'mine': 'false', 'q': ''})
            self.assertEqual(page.status_code, 200, page.text)
            self.assertEqual(page.json()['items'], [])
            self.assertEqual(c.get(f'/sharing/v1/resources/{rid}/content').status_code, 404)
            self.assertEqual(c.delete(f'/sharing/v1/resources/{rid}').status_code, 404)
        # ...but the original files are kept on disk
        self.assertTrue((resources / f'{rid}.json').is_file())
        self.assertEqual((resources / f'{rid}.bin').read_bytes(), data)
        self.server.stop()
        self.assertIn('identity could not be verified', self.server.stderr)

        # restore the user row: the same resource becomes available again
        conn = sqlite3.connect(str(self.server.db))
        try:
            conn.execute('INSERT INTO users(user_id, login, role, status, created_at) VALUES (?, ?, ?, ?, ?)',
                         row)
            conn.commit()
        finally:
            conn.close()
        self.server.port = free_port()
        self.server.url = f'http://127.0.0.1:{self.server.port}'
        self.server.start()
        with self.server.client(other['auth']) as c:
            page = c.get('/sharing/v1/resources', params={'limit': 20, 'mine': 'false', 'q': ''})
            self.assertEqual(page.status_code, 200, page.text)
            self.assertIn(rid, [i['id'] for i in page.json()['items']])
            self.assertEqual(c.get(f'/sharing/v1/resources/{rid}/content').content, data)
        with self.server.client(owner['auth']) as c:
            mine = c.get('/sharing/v1/resources', params={'limit': 20, 'mine': 'true', 'q': ''})
            self.assertEqual([i['id'] for i in mine.json()['items']], [rid])

    def test_parallel_requests_with_one_access_token(self):
        teacher = self.server.make_identity('teacher-5', 'teacher')
        self.upload_document(teacher['auth'], 'Doc', 'd.txt', b'123')
        workers = 16
        barrier = threading.Barrier(workers)

        def hit(_):
            barrier.wait(timeout=10)
            with self.server.client(teacher['auth']) as c:
                return c.get('/sharing/v1/resources',
                             params={'limit': 20, 'mine': 'false', 'q': ''}).status_code

        with concurrent.futures.ThreadPoolExecutor(max_workers=workers) as pool:
            codes = list(pool.map(hit, range(workers)))
        self.assertEqual(codes, [200] * workers)

    def test_access_token_lifetime_and_account_status_recheck(self):
        # separate server with a 1-second online access window
        folder = self.folder / 'short-ttl'
        folder.mkdir()
        short = UnifiedServer(folder, admin=ADMIN, extra_args=['--access-ttl', '1'], start=False)
        short.start()
        try:
            user = short.create_user('teacher-short', 'teacher')
            identity = short.enroll_device(user['userId'])
            with short.client(identity['auth']) as c:
                self.assertEqual(c.get('/sharing/v1/resources',
                                       params={'limit': 20, 'mine': 'false', 'q': ''}).status_code, 200)
            deadline = time.time() + 5
            expired_status = None
            while time.time() < deadline:
                with short.client(identity['auth']) as c:
                    expired_status = c.get('/sharing/v1/resources',
                                           params={'limit': 20, 'mine': 'false', 'q': ''}).status_code
                if expired_status == 401:
                    break
                time.sleep(0.2)
            self.assertEqual(expired_status, 401, 'expired access token must be rejected')
            # the offline license is not a substitute for the online token
            with short.client({'Authorization': 'Bearer ' + identity['license']}) as c:
                self.assertEqual(c.get('/sharing/v1/resources',
                                       params={'limit': 20, 'mine': 'false', 'q': ''}).status_code, 401)
            # re-authorizing issues a fresh short-lived token
            with short.client(identity['deviceHeaders']) as c:
                grant = c.post('/v1/device/authorize').json()
            with short.client({'Authorization': 'Bearer ' + grant['accessToken']}) as c:
                self.assertEqual(c.get('/sharing/v1/resources',
                                       params={'limit': 20, 'mine': 'false', 'q': ''}).status_code, 200)
        finally:
            short.stop()

        # account status is re-checked online on every request (no restart / epoch needed)
        teacher = self.server.make_identity('teacher-status', 'teacher')
        self.upload_document(teacher['auth'], 'Doc', 'd.txt', b'abc')
        with self.server.client(teacher['auth']) as c:
            self.assertEqual(c.get('/sharing/v1/resources',
                                   params={'limit': 20, 'mine': 'false', 'q': ''}).status_code, 200)
        conn = sqlite3.connect(str(self.server.db))
        try:
            conn.execute("UPDATE users SET status = 'disabled' WHERE user_id = ?", (teacher['userId'],))
            conn.commit()
        finally:
            conn.close()
        with self.server.client(teacher['auth']) as c:
            self.assertEqual(c.get('/sharing/v1/resources',
                                   params={'limit': 20, 'mine': 'false', 'q': ''}).status_code, 401)
        with self.server.client(teacher['deviceHeaders']) as c:
            self.assertEqual(c.post('/v1/device/authorize').status_code, 403)

    def test_org_spaces_isolate_resources(self):
        teacher_a = self.server.make_identity('teacher-a', 'teacher', org='school-a')
        student_a = self.server.make_identity('student-a', 'student', org='school-a')
        teacher_b = self.server.make_identity('teacher-b', 'teacher', org='school-b')
        default_user = self.server.make_identity('teacher-default', 'teacher')
        self.assertEqual(teacher_a['org'], 'school-a')
        self.assertEqual(default_user['org'], 'default')

        # invalid organisation ids are rejected before any account exists
        with self.server.client(self.server.admin_headers()) as c:
            for bad in ('', 'has space', '../x', 'a' * 65, 7):
                r = c.post('/admin/users', json={'login': 'bad-org', 'role': 'teacher', 'org': bad})
                self.assertIn(r.status_code, (400, 422), (bad, r.text))
            listed = c.get('/admin/users').json()['users']
            self.assertEqual({u['login']: u['org'] for u in listed}[ 'teacher-a'], 'school-a')

        rid_a = self.upload_document(teacher_a['auth'], 'A Doc', 'a.txt', b'school-a-data')
        rid_b = self.upload_document(teacher_b['auth'], 'B Doc', 'b.txt', b'school-b-data')

        # same organisation (teacher + student) sees and can download the resource
        with self.server.client(student_a['auth']) as c:
            page = c.get('/sharing/v1/resources', params={'limit': 20, 'mine': 'false', 'q': ''})
            self.assertEqual(page.status_code, 200, page.text)
            self.assertEqual([i['id'] for i in page.json()['items']], [rid_a])
            self.assertEqual(c.get(f'/sharing/v1/resources/{rid_a}/content').content, b'school-a-data')
            self.assertEqual(c.delete(f'/sharing/v1/resources/{rid_a}').status_code, 403)

        # another organisation cannot list, download or withdraw it
        with self.server.client(teacher_b['auth']) as c:
            page = c.get('/sharing/v1/resources', params={'limit': 20, 'mine': 'false', 'q': ''})
            self.assertEqual([i['id'] for i in page.json()['items']], [rid_b])
            self.assertEqual(c.get(f'/sharing/v1/resources/{rid_a}/content').status_code, 404)
            self.assertEqual(c.delete(f'/sharing/v1/resources/{rid_a}').status_code, 404)
            # a cursor minted for one space is not accepted in another space
            cursor = c.get('/sharing/v1/resources',
                           params={'limit': 1, 'mine': 'false', 'q': ''}).json()['nextCursor']
        if cursor:
            with self.server.client(student_a['auth']) as c:
                self.assertEqual(c.get('/sharing/v1/resources',
                                       params={'limit': 20, 'mine': 'false', 'q': '', 'cursor': cursor}).status_code, 422)

        # the default org ("local" space) does not see org resources either
        with self.server.client(default_user['auth']) as c:
            page = c.get('/sharing/v1/resources', params={'limit': 20, 'mine': 'false', 'q': ''})
            self.assertEqual(page.json()['items'], [])

        # metadata records the space; isolation survives a restart
        resources = self.server.root / 'sharing' / 'resources'
        meta_a = json.loads((resources / f'{rid_a}.json').read_text(encoding='utf-8'))
        meta_b = json.loads((resources / f'{rid_b}.json').read_text(encoding='utf-8'))
        self.assertEqual(meta_a['space'], 'org-school-a')
        self.assertEqual(meta_b['space'], 'org-school-b')
        self.server.stop()
        self.server.port = free_port()
        self.server.url = f'http://127.0.0.1:{self.server.port}'
        self.server.start()
        with self.server.client(teacher_a['auth']) as c:
            page = c.get('/sharing/v1/resources', params={'limit': 20, 'mine': 'false', 'q': ''})
            self.assertEqual([i['id'] for i in page.json()['items']], [rid_a])
            self.assertEqual(c.get(f'/sharing/v1/resources/{rid_a}/content').content, b'school-a-data')
            self.assertEqual(c.get(f'/sharing/v1/resources/{rid_b}/content').status_code, 404)
        with self.server.client(teacher_b['auth']) as c:
            self.assertEqual(c.get(f'/sharing/v1/resources/{rid_b}/content').content, b'school-b-data')
            self.assertEqual(c.get(f'/sharing/v1/resources/{rid_a}/content').status_code, 404)

    def test_capacity_and_connection_limits(self):
        # published capacity per space, global pending capacity, disk headroom
        folder = self.folder / 'capacity'
        folder.mkdir()
        limited = UnifiedServer(folder, admin=ADMIN, start=False,
                                extra_args=['--max-published-bytes', '20',
                                            '--max-pending-bytes', '500',
                                            '--min-free-bytes', '67108864'])
        limited.start()
        try:
            teacher = limited.make_identity('teacher-cap', 'teacher')
            data12 = b'x' * 12
            rid = upload_resource(limited, teacher['auth'], 'First', 'a.txt', data12)
            # the second 12-byte document exceeds the 20-byte published cap
            digest = hashlib.sha256(data12).hexdigest()
            with limited.client(teacher['auth']) as c:
                created = c.post('/sharing/v1/uploads', json={
                    'kind': 'document', 'title': 'Second', 'description': '', 'fileName': 'b.txt',
                    'size': 12, 'sha256': digest})
                self.assertEqual(created.status_code, 201, created.text)
                up = created.json()['uploadId']
                self.assertEqual(c.post(f'/sharing/v1/uploads/{up}/parts/0', content=data12,
                                        headers={'Content-Type': 'application/octet-stream'}).status_code, 204)
                done = c.post(f'/sharing/v1/uploads/{up}/complete', content=b'')
                self.assertEqual(done.status_code, 429, done.text)
                # existing published data is intact and the rejected upload is gone
                page = c.get('/sharing/v1/resources', params={'limit': 20, 'mine': 'false', 'q': ''})
                self.assertEqual([i['id'] for i in page.json()['items']], [rid])
                self.assertEqual(c.get(f'/sharing/v1/resources/{rid}/content').content, data12)
            # global pending bytes cap rejects a new upload before any part is written
            with limited.client(teacher['auth']) as c:
                r = c.post('/sharing/v1/uploads', json={
                    'kind': 'document', 'title': 'Big', 'description': '', 'fileName': 'c.txt',
                    'size': 990, 'sha256': 'a' * 64})
                self.assertEqual(r.status_code, 429, r.text)
        finally:
            limited.stop()

        # disk headroom check: a 1 TiB reserve can never be met
        disk = UnifiedServer(self.folder / 'disk', admin=ADMIN, start=False,
                             extra_args=['--min-free-bytes', str(1 << 40)])
        (self.folder / 'disk').mkdir(exist_ok=True)
        disk.start()
        try:
            teacher = disk.make_identity('teacher-disk', 'teacher')
            with disk.client(teacher['auth']) as c:
                r = c.post('/sharing/v1/uploads', json={
                    'kind': 'document', 'title': 'Doc', 'description': '', 'fileName': 'a.txt',
                    'size': 3, 'sha256': hashlib.sha256(b'abc').hexdigest()})
                self.assertEqual(r.status_code, 503, r.text)
        finally:
            disk.stop()

        # active connection cap: excess connections get 503 immediately, then recover
        capped = UnifiedServer(self.folder / 'conn', admin=ADMIN, start=False,
                               extra_args=['--max-connections', '2'])
        (self.folder / 'conn').mkdir(exist_ok=True)
        capped.start()
        idle = []
        try:
            busy = []
            for _ in range(2):
                sock = socket.create_connection(('127.0.0.1', capped.port), timeout=5)
                idle.append(sock)
            time.sleep(0.4)  # let the accept loop hand both slots to worker threads
            for _ in range(10):
                r = httpx.get(capped.url + '/health', timeout=2.0, trust_env=False)
                busy.append(r.status_code)
                if r.status_code == 503:
                    self.assertIn('服务暂时不可用', r.text)
                    break
                time.sleep(0.1)
            self.assertIn(503, busy, busy)
            for sock in idle:
                sock.close()
            idle = []
            deadline = time.time() + 10
            status = None
            while time.time() < deadline:
                try:
                    status = httpx.get(capped.url + '/health', timeout=1.0, trust_env=False).status_code
                except httpx.HTTPError:
                    status = None
                if status == 200:
                    break
                time.sleep(0.1)
            self.assertEqual(status, 200, 'connections should be released after idle clients close')
        finally:
            for sock in idle:
                try:
                    sock.close()
                except OSError:
                    pass
            capped.stop()


class BatLauncherTests(unittest.TestCase):
    """The start-server.bat wrapper prepares key/data/token and forwards options."""

    @staticmethod
    def _launch(root: Path, data_dir: str, port: int, extra: list[str], env: dict):
        return subprocess.Popen(
            ['cmd', '/c', str(root / 'Start-Server.bat'), '--port', str(port), '--data', data_dir,
             *extra],
            cwd=str(root), env=env, stdin=subprocess.DEVNULL,
            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, encoding='utf-8',
            errors='replace')

    @staticmethod
    def _wait_admin(port: int, token: str) -> int:
        deadline = time.time() + 30
        while time.time() < deadline:
            try:
                r = httpx.get(f'http://127.0.0.1:{port}/admin/users', timeout=1.0, trust_env=False,
                              headers={'X-Authority-Admin': token})
                return r.status_code
            except httpx.HTTPError:
                time.sleep(0.1)
        raise AssertionError('bat launcher did not start the server')

    @staticmethod
    def _kill(p):
        subprocess.run(['taskkill', '/T', '/F', '/PID', str(p.pid)], capture_output=True)
        try:
            p.communicate(timeout=5)
        except Exception:
            p.kill()

    def test_help_and_launch_with_admin_rotation(self):
        ensure_built()
        root = REPO
        proc = subprocess.run(['cmd', '/c', str(root / 'Start-Server.bat'), '--help'],
                              capture_output=True, text=True, env=clean_env(), timeout=30)
        self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)
        self.assertIn('--port', proc.stdout)
        self.assertIn('--data', proc.stdout)

        with TemporaryDirectory(prefix='finedu-uni-bat-') as tmp:
            token1 = 'bat-admin-token-0123456789'
            token2 = 'bat-rotated-token-9876543210'
            env = clean_env({'FINEDU_NO_PAUSE': '1'})
            port = free_port()
            p = self._launch(root, tmp, port, ['--admin', token1], env)
            try:
                self.assertEqual(self._wait_admin(port, token1), 200)
            finally:
                self._kill(p)

            # --admin rotates the stored token hash: old token stops working, no env needed
            port2 = free_port()
            p2 = self._launch(root, tmp, port2, ['--admin', token2], env)
            try:
                self.assertEqual(self._wait_admin(port2, token1), 403)
                self.assertEqual(self._wait_admin(port2, token2), 200)
            finally:
                self._kill(p2)


class AdminTokenStorageTests(unittest.TestCase):
    """The admin token lives in the database as a salted SHA-256 hash only."""

    @staticmethod
    def _db_bytes(folder: Path) -> bytes:
        blob = b''
        for path in folder.iterdir():
            if path.is_file() and path.name.startswith('authority.sqlite3'):
                blob += path.read_bytes()
        return blob

    def test_cli_token_is_hashed_and_rotation_is_live(self):
        ensure_built()
        with TemporaryDirectory(prefix='finedu-uni-token-') as tmp:
            folder = Path(tmp)
            key = make_key(folder)
            db = folder / 'authority.sqlite3'
            proc = run_cli('admin-token', '--db', str(db))
            self.assertEqual(proc.returncode, 0, proc.stderr)
            first = None
            for line in proc.stdout.splitlines():
                if line.startswith('Admin token:'):
                    first = line.split(':', 1)[1].strip()
            self.assertTrue(first and len(first) >= 16, proc.stdout)
            self.assertNotIn(first.encode('ascii'), self._db_bytes(folder))
            short = run_cli('admin-token', '--db', str(db), '--token', 'short')
            self.assertNotEqual(short.returncode, 0)
            self.assertIn('error: ', short.stderr)

            srv = UnifiedServer(folder, key=key, admin=None, start=False)
            srv.start()
            try:
                with srv.client({'X-Authority-Admin': first}) as c:
                    self.assertEqual(c.get('/admin/users').status_code, 200)
                with srv.client({'X-Authority-Admin': 'wrong-token-0123456789'}) as c:
                    self.assertEqual(c.get('/admin/users').status_code, 403)
                rotated_token = 'rotated-admin-token-0123456789'
                rotated = run_cli('admin-token', '--db', str(db), '--token', rotated_token)
                self.assertEqual(rotated.returncode, 0, rotated.stderr)
                with srv.client({'X-Authority-Admin': rotated_token}) as c:
                    self.assertEqual(c.get('/admin/users').status_code, 200)
                with srv.client({'X-Authority-Admin': first}) as c:
                    self.assertEqual(c.get('/admin/users').status_code, 403)
                self.assertNotIn(rotated_token.encode('ascii'), self._db_bytes(folder))
            finally:
                srv.stop()

    def test_first_start_generates_token_printed_once(self):
        ensure_built()
        with TemporaryDirectory(prefix='finedu-uni-token2-') as tmp:
            folder = Path(tmp)
            key = make_key(folder)
            srv = UnifiedServer(folder, key=key, admin=None)
            srv.stop()
            token = None
            for line in srv.banner.splitlines():
                stripped = line.strip()
                if stripped.startswith('admin token   :'):
                    token = stripped.split(':', 1)[1].strip()
            self.assertTrue(token and len(token) >= 16, srv.banner)
            self.assertNotIn(token.encode('ascii'), self._db_bytes(folder))

            srv2 = UnifiedServer(folder, key=key, admin=None)
            try:
                with srv2.client({'X-Authority-Admin': token}) as c:
                    self.assertEqual(c.get('/admin/users').status_code, 200)
            finally:
                srv2.stop()
            self.assertNotIn(token, srv2.banner)
            self.assertIn('stored in the database', srv2.banner)


class EnvTokenRotationTests(unittest.TestCase):
    """The database hash is authoritative; the env token only initializes it once."""

    def test_env_token_only_initializes_and_rotation_survives_old_env(self):
        ensure_built()
        with TemporaryDirectory(prefix='finedu-uni-env-') as tmp:
            folder = Path(tmp)
            key = make_key(folder)
            token_a = 'initial-env-admin-token-0123456789'
            token_b = 'rotated-admin-token-fedcba9876543210'
            srv = UnifiedServer(folder, key=key, admin=None, env_token=token_a)
            try:
                with srv.client({'X-Authority-Admin': token_a}) as c:
                    self.assertEqual(c.get('/admin/users').status_code, 200)
                self.assertEqual(run_cli('admin-token', '--db', str(srv.db),
                                         '--token', token_b).returncode, 0)
                with srv.client({'X-Authority-Admin': token_a}) as c:
                    self.assertEqual(c.get('/admin/users').status_code, 403)
                with srv.client({'X-Authority-Admin': token_b}) as c:
                    self.assertEqual(c.get('/admin/users').status_code, 200)
            finally:
                srv.stop()
            self.assertIn('initialized from FINEDU_AUTHORITY_ADMIN_TOKEN', srv.banner)

            # restart with the OLD env token still configured: it is ignored
            srv2 = UnifiedServer(folder, key=key, admin=None, env_token=token_a)
            try:
                with srv2.client({'X-Authority-Admin': token_a}) as c:
                    self.assertEqual(c.get('/admin/users').status_code, 403)
                with srv2.client({'X-Authority-Admin': token_b}) as c:
                    self.assertEqual(c.get('/admin/users').status_code, 200)
                with srv2.client() as c:
                    self.assertEqual(c.get('/admin/users').status_code, 403)
            finally:
                srv2.stop()
            self.assertIn('ignored', srv2.banner)

            # starting without any env keeps only the rotated token
            srv3 = UnifiedServer(folder, key=key, admin=None)
            try:
                with srv3.client({'X-Authority-Admin': token_b}) as c:
                    self.assertEqual(c.get('/admin/users').status_code, 200)
                with srv3.client({'X-Authority-Admin': token_a}) as c:
                    self.assertEqual(c.get('/admin/users').status_code, 403)
            finally:
                srv3.stop()

            # a failed rotation does not damage the stored token
            bad = run_cli('admin-token', '--db', str(folder / 'authority.sqlite3'), '--token', 'short')
            self.assertNotEqual(bad.returncode, 0)
            self.assertIn('error: ', bad.stderr)
            srv4 = UnifiedServer(folder, key=key, admin=None)
            try:
                with srv4.client({'X-Authority-Admin': token_b}) as c:
                    self.assertEqual(c.get('/admin/users').status_code, 200)
                with srv4.client({'X-Authority-Admin': token_a}) as c:
                    self.assertEqual(c.get('/admin/users').status_code, 403)
            finally:
                srv4.stop()

            # no plaintext tokens in the database or WAL files
            blob = b''.join(p.read_bytes() for p in folder.iterdir()
                            if p.is_file() and p.name.startswith('authority.sqlite3'))
            self.assertNotIn(token_a.encode('ascii'), blob)
            self.assertNotIn(token_b.encode('ascii'), blob)

            # audit trail records time and source, never token contents
            conn = sqlite3.connect(str(folder / 'authority.sqlite3'))
            try:
                rows = conn.execute(
                    "SELECT at, subject, detail FROM audit WHERE event = 'admin_token' ORDER BY id").fetchall()
                dump = '\n'.join(str(r) for r in conn.execute('SELECT * FROM audit'))
            finally:
                conn.close()
            subjects = [r[1] for r in rows]
            self.assertIn('env-init', subjects)
            self.assertIn('cli', subjects)
            for at, subject, detail in rows:
                self.assertGreater(at, 0)
                self.assertNotIn(token_a, dump)
                self.assertNotIn(token_b, dump)


if __name__ == '__main__':
    unittest.main()
