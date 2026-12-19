"""Acceptance tests for the C sharing test server (API v1).

The C server (tests/sharing_test_server_c) is started as a real subprocess
against a sandbox account database and storage directory. The four scenarios
from tests/test_sharing_test_server.py are inherited unchanged; additional
tests cover the English UTF-8 console output, startup guardrails, login
profile directory IDs, middleware rules, upload validation, on-disk layout and
byte-level interoperability with the Python test server on the same storage.
"""
from __future__ import annotations

import hashlib
import io
import json
import os
import shutil
import socket
import stat
import subprocess
import sys
import tempfile
import time
import unittest
import zipfile
from datetime import datetime, timezone
from pathlib import Path

import httpx

REPO = Path(__file__).resolve().parents[1]
TESTS = Path(__file__).resolve().parent
for _path in (str(REPO), str(TESTS)):
    if _path not in sys.path:
        sys.path.insert(0, _path)

import test_sharing_test_server as base  # noqa: E402
from backend.accounts import AccountStore  # noqa: E402

C_DIR = REPO / 'tests' / 'sharing_test_server_c'
BUILD_PS1 = C_DIR / 'build.ps1'
EXE = C_DIR / 'build' / 'finedu_sharing_test_server_c.exe'
SESSION = base.SESSION
PASSWORD_A = base.PASSWORD_A
PASSWORD_B = base.PASSWORD_B
MSG_INVALID = '请检查资源信息或文件格式。'
MSG_NOT_FOUND = '资源不存在或已撤回。'
MSG_STORAGE = '共享文件暂时不可用，请稍后重试。'

_BUILT = False


def ensure_built() -> None:
    """Build the C executable on demand when it does not exist yet."""
    global _BUILT
    if _BUILT and EXE.is_file():
        return
    if not EXE.is_file():
        shell = shutil.which('powershell') or shutil.which('powershell.exe') or shutil.which('pwsh')
        if not shell:
            raise AssertionError('PowerShell is required to build the C test server')
        proc = subprocess.run(
            [shell, '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', str(BUILD_PS1)],
            cwd=str(C_DIR), capture_output=True, text=True, encoding='utf-8', errors='replace', timeout=300)
        if proc.returncode != 0:
            raise AssertionError(f'C server build failed ({proc.returncode}):\n{proc.stdout}\n{proc.stderr}')
    if not EXE.is_file():
        raise AssertionError(f'C server executable missing after build: {EXE}')
    _BUILT = True


def _fmt_time(ns: int) -> str:
    seconds, remainder = divmod(ns, 1_000_000_000)
    value = datetime.fromtimestamp(seconds, tz=timezone.utc).replace(microsecond=remainder // 1000)
    return value.strftime('%Y-%m-%dT%H:%M:%S.%fZ')


def _max_valid_ns() -> int:
    low, high = 1, 10 ** 21
    while low + 1 < high:
        mid = (low + high) // 2
        try:
            _fmt_time(mid)
            low = mid
        except (OverflowError, OSError, ValueError):
            high = mid
    return low


class SharingTestServerCTests(base.SharingTestServerTests):
    """Same four acceptance scenarios as the Python server, against the C build."""

    maxDiff = None

    def setUp(self):
        super().setUp()
        self.log = self.tmp / 'server.log'
        self.log_handle = None

    def stop(self):
        super().stop()
        if getattr(self, 'log_handle', None) is not None:
            self.log_handle.close()
            self.log_handle = None

    def start(self):
        ensure_built()
        env = dict(os.environ)
        env['FINEDU_TEST_SERVER_PORT'] = str(self.port)
        env['FINEDU_TEST_SERVER_ACCOUNTS'] = str(self.accounts)
        env['FINEDU_TEST_SERVER_ROOT'] = str(self.root)
        env['FINEDU_TEST_SERVER_SESSION'] = SESSION
        env.pop('FINEDU_DEEPSEEK_KEY', None)
        self.log_handle = open(self.log, 'a', encoding='utf-8')
        self.proc = subprocess.Popen([str(EXE)], cwd=str(REPO), env=env,
                                     stdout=self.log_handle, stderr=subprocess.STDOUT)
        deadline = time.time() + 40
        while time.time() < deadline:
            if self.proc.poll() is not None:
                raise AssertionError('C server exited early: ' + self.log.read_text(encoding='utf-8'))
            try:
                response = httpx.get(self.base + '/auth/state',
                                     headers={'X-FinEdu-Session': SESSION}, timeout=2)
                if response.status_code == 200:
                    return
            except httpx.HTTPError:
                pass
            time.sleep(0.1)
        raise AssertionError('C server did not become ready: ' + self.log.read_text(encoding='utf-8'))

    # -- helpers -----------------------------------------------------------

    def salt_of(self, username: str) -> bytes:
        return AccountStore(self.accounts).get(username)['salt']

    def run_failing_server(self, args=(), env_updates=None, timeout=20):
        env = dict(os.environ)
        env.pop('FINEDU_DEEPSEEK_KEY', None)
        env.update({
            'FINEDU_TEST_SERVER_PORT': str(base.free_port()),
            'FINEDU_TEST_SERVER_ACCOUNTS': str(self.accounts),
            'FINEDU_TEST_SERVER_ROOT': str(self.root),
            'FINEDU_TEST_SERVER_SESSION': SESSION,
        })
        for key, value in (env_updates or {}).items():
            if value is None:
                env.pop(key, None)
            else:
                env[key] = str(value)
        proc = subprocess.run([str(EXE), *args], cwd=str(REPO), env=env,
                              capture_output=True, timeout=timeout)
        raw = proc.stdout + proc.stderr
        self.assertTrue(all(byte < 128 for byte in raw), raw[:400])
        return proc.returncode, raw.decode('utf-8')

    @staticmethod
    def raw_http(port: int, payload: bytes) -> tuple[int, bytes]:
        with socket.create_connection(('127.0.0.1', port), timeout=10) as sock:
            sock.sendall(payload)
            sock.settimeout(10)
            chunks = []
            while True:
                try:
                    chunk = sock.recv(65536)
                except socket.timeout:
                    break
                if not chunk:
                    break
                chunks.append(chunk)
        data = b''.join(chunks)
        head, _, body = data.partition(b'\r\n\r\n')
        status = int(head.split(b' ', 2)[1])
        return status, body

    # -- console / startup guardrails --------------------------------------

    def test_console_banner_is_english_utf8(self):
        self.start()
        raw = self.log.read_bytes()
        self.assertTrue(raw)
        self.assertTrue(all(byte < 128 for byte in raw), raw[:400])
        text = raw.decode('utf-8')
        self.assertIn('FinEdu sharing test server (C build)', text)
        self.assertIn(f'http://127.0.0.1:{self.port}/sharing/v1', text)
        self.assertIn(f'127.0.0.1:{self.port}', text)
        self.assertIn(SESSION, text)
        self.assertIn(str(self.accounts), text)
        self.assertIn('(read-only)', text)
        self.assertIn('press Ctrl+C to stop', text)
        # HTTP error bodies stay on the Chinese contract text.
        with self.client() as client:
            response = client.get('/sharing/v1/resources')
        self.assertEqual(response.status_code, 401)
        self.assertEqual(response.json(), {'detail': '请先登录。'})
        self.assertEqual(response.headers.get('cache-control'), 'no-store')

    def test_startup_failures_use_error_prefix_and_nonzero_exit(self):
        # Missing account database: refuse and never create the file.
        missing = self.tmp / 'missing.sqlite3'
        code, text = self.run_failing_server(env_updates={'FINEDU_TEST_SERVER_ACCOUNTS': str(missing)})
        self.assertNotEqual(code, 0)
        self.assertIn('error:', text)
        self.assertIn('account database not found', text)
        self.assertFalse(missing.exists())

        # Storage directory guard: target is the real sharing dir or inside it.
        fake_local = self.tmp / 'fake-local'
        real_sharing = fake_local / 'FinEduApp' / 'sharing'
        real_sharing.mkdir(parents=True)
        for root in (fake_local / 'FinEduApp', real_sharing / 'nested'):
            code, text = self.run_failing_server(env_updates={
                'LOCALAPPDATA': str(fake_local), 'FINEDU_TEST_SERVER_ROOT': str(root)})
            self.assertNotEqual(code, 0)
            self.assertIn('error:', text)
            self.assertIn('real FinEdu sharing directory', text)
        self.assertEqual(list(real_sharing.iterdir()), [])

        # Port already in use.
        with socket.socket() as blocker:
            blocker.bind(('127.0.0.1', 0))
            blocker.listen(1)
            busy_port = blocker.getsockname()[1]
            code, text = self.run_failing_server(
                env_updates={'FINEDU_TEST_SERVER_PORT': busy_port})
        self.assertNotEqual(code, 0)
        self.assertIn('error:', text)
        self.assertIn('already in use', text)

        # Invalid arguments.
        code, text = self.run_failing_server(args=('--port', 'not-a-port'))
        self.assertNotEqual(code, 0)
        self.assertIn('error:', text)
        self.assertIn('invalid port', text)
        code, text = self.run_failing_server(args=('--bogus', 'x'))
        self.assertNotEqual(code, 0)
        self.assertIn('error:', text)
        self.assertIn('unknown argument', text)
        code, text = self.run_failing_server(args=('--root',))
        self.assertNotEqual(code, 0)
        self.assertIn('error:', text)
        self.assertIn('missing value', text)

    def test_cli_flags_and_banner(self):
        ensure_built()
        port = base.free_port()
        root2 = self.tmp / 'cli-root'
        env = dict(os.environ)
        for key in ('FINEDU_TEST_SERVER_PORT', 'FINEDU_TEST_SERVER_ACCOUNTS',
                    'FINEDU_TEST_SERVER_ROOT', 'FINEDU_TEST_SERVER_SESSION'):
            env.pop(key, None)
        env.pop('FINEDU_DEEPSEEK_KEY', None)
        log = self.tmp / 'cli.log'
        with open(log, 'ab') as handle:
            proc = subprocess.Popen(
                [str(EXE), '--port', str(port), '--accounts', str(self.accounts),
                 '--root', str(root2), '--session', 'cli-session-token'],
                cwd=str(REPO), env=env, stdout=handle, stderr=subprocess.STDOUT)
            try:
                deadline = time.time() + 20
                ready = False
                while time.time() < deadline:
                    if proc.poll() is not None:
                        raise AssertionError('C server exited early: ' + log.read_bytes().decode('utf-8', 'replace'))
                    try:
                        response = httpx.get(f'http://127.0.0.1:{port}/auth/state',
                                             headers={'X-FinEdu-Session': 'cli-session-token'}, timeout=2)
                        if response.status_code == 200:
                            ready = True
                            break
                    except httpx.HTTPError:
                        pass
                    time.sleep(0.1)
                self.assertTrue(ready, log.read_bytes().decode('utf-8', 'replace'))
                raw = log.read_bytes()
                self.assertTrue(all(byte < 128 for byte in raw))
                text = raw.decode('utf-8')
                self.assertIn(f'http://127.0.0.1:{port}/sharing/v1', text)
                self.assertIn('cli-session-token', text)
                self.assertIn(str(root2 / 'sharing'), text)
            finally:
                if proc.poll() is None:
                    proc.terminate()
                    try:
                        proc.wait(timeout=10)
                    except subprocess.TimeoutExpired:
                        proc.kill()
                        proc.wait(timeout=10)

    # -- login profile directory ID ----------------------------------------

    def test_profile_contract_for_registered_and_demo_accounts(self):
        self.start()
        for username, password in (('student_a', PASSWORD_A), ('student_b', PASSWORD_B)):
            expected = hashlib.sha256(self.salt_of(username)).hexdigest()[:32]
            with self.client() as client:
                response = client.post(f'/auth/login?username={username}',
                                       content=base.envelope(password))
            self.assertEqual(response.status_code, 200, response.text)
            payload = response.json()
            self.assertEqual(set(payload), {'token', 'username', 'profile'})
            self.assertEqual(payload['username'], username)
            profile = payload['profile']
            self.assertIsInstance(profile, str)
            self.assertEqual(len(profile), 32)
            self.assertTrue(all(ch in '0123456789abcdef' for ch in profile), profile)
            self.assertEqual(profile, expected)
        for username in ('teacher', 'student'):
            with self.client() as client:
                response = client.post(f'/auth/login?username={username}',
                                       content=base.envelope(username))
            self.assertEqual(response.status_code, 200, response.text)
            payload = response.json()
            self.assertEqual(payload['username'], username)
            self.assertIsNone(payload['profile'], payload)
        # Wrong password still 401; profile must never leak on failure.
        with self.client() as client:
            wrong = client.post('/auth/login?username=student_a', content=base.envelope('not-the-password'))
        self.assertEqual(wrong.status_code, 401)
        self.assertEqual(wrong.json(), {'detail': '账号或密码不正确。'})

    def test_login_throttle_after_five_failures(self):
        self.start()
        with self.client() as client:
            for _ in range(5):
                response = client.post('/auth/login?username=student_b', content=base.envelope('wrong-password'))
                self.assertEqual(response.status_code, 401, response.text)
                self.assertEqual(response.json(), {'detail': '账号或密码不正确。'})
            locked = client.post('/auth/login?username=student_b', content=base.envelope('wrong-password'))
            self.assertEqual(locked.status_code, 429, locked.text)
            self.assertEqual(locked.json(), {'detail': '登录尝试过多，请稍后再试。'})
            still_locked = client.post('/auth/login?username=student_b', content=base.envelope(PASSWORD_B))
            self.assertEqual(still_locked.status_code, 429, still_locked.text)
            other = client.post('/auth/login?username=student_a', content=base.envelope(PASSWORD_A))
            self.assertEqual(other.status_code, 200, other.text)

    # -- middleware ---------------------------------------------------------

    def test_middleware_headers_and_length_rules(self):
        self.start()
        token = self.login('student_a', PASSWORD_A)
        with self.client(None) as client:
            for path in ('/auth/state', '/auth/login'):
                response = client.get(path, headers={'Origin': 'http://evil.example'})
                self.assertEqual(response.status_code, 403, response.text)
                self.assertEqual(response.json(), {'detail': '拒绝访问。'})
                self.assertEqual(response.headers.get('cache-control'), 'no-store')
        with self.client(token) as client:
            response = client.get('/sharing/v1/resources', headers={'Origin': 'http://evil.example'})
            self.assertEqual(response.status_code, 403, response.text)
            self.assertEqual(response.json(), {'detail': '拒绝访问。'})
            checks = [
                client.get('/auth/state'),
                client.get('/sharing/v1/resources'),
                client.get('/sharing/v1/resources/res_missing/content'),
            ]
            for item in checks:
                self.assertEqual(item.headers.get('cache-control'), 'no-store', item.text)
            self.assertEqual(checks[2].status_code, 404)
            self.assertEqual(checks[2].json(), {'detail': MSG_NOT_FOUND})
        sess = f'X-FinEdu-Session: {SESSION}\r\n'.encode()
        auth = f'X-FinEdu-Auth: {token}\r\n'.encode()
        # Transfer-Encoding / missing Content-Length / non-decimal Content-Length -> 413
        for payload in (
            b'POST /auth/login?username=student_a HTTP/1.1\r\nHost: x\r\n' + sess
            + b'Transfer-Encoding: chunked\r\n\r\n0\r\n\r\n',
            b'POST /auth/login?username=student_a HTTP/1.1\r\nHost: x\r\n' + sess + b'\r\n',
            b'POST /sharing/v1/uploads HTTP/1.1\r\nHost: x\r\n' + sess + auth
            + b'Content-Length: abc\r\nContent-Type: application/json\r\n\r\n',
        ):
            status, body = self.raw_http(self.port, payload)
            self.assertEqual(status, 413, body)
            self.assertEqual(json.loads(body), {'detail': '请求大小无效。'})
        status, body = self.raw_http(
            self.port,
            b'POST /sharing/v1/uploads HTTP/1.1\r\nHost: x\r\n' + sess
            + b'Content-Length: 200001\r\nContent-Type: application/json\r\n\r\n' + b'x' * 200001)
        self.assertEqual(status, 413, body[:200])
        self.assertEqual(json.loads(body), {'detail': '请求大小无效。'})
        status, body = self.raw_http(
            self.port,
            b'PUT /sharing/v1/resources/x HTTP/1.1\r\nHost: x\r\n' + sess + auth
            + b'Content-Length: 4097\r\n\r\n' + b'y' * 4097)
        self.assertEqual(status, 413, body)
        # Session checked before length/auth; auth checked before routing.
        status, body = self.raw_http(
            self.port, b'POST /auth/login HTTP/1.1\r\nHost: x\r\nX-FinEdu-Session: wrong\r\n\r\n')
        self.assertEqual(status, 403, body)
        self.assertEqual(json.loads(body), {'detail': '拒绝访问。'})
        status, body = self.raw_http(
            self.port, b'GET /sharing/v1/resources HTTP/1.1\r\nHost: x\r\n' + sess + b'\r\n')
        self.assertEqual(status, 401, body)
        self.assertEqual(json.loads(body), {'detail': '请先登录。'})

    # -- uploads ------------------------------------------------------------

    def test_upload_validation_conflicts_and_content_rules(self):
        self.start()
        token = self.login('student_a', PASSWORD_A)
        body = b'abc'
        sha = hashlib.sha256(body).hexdigest()
        good = {'kind': 'document', 'title': '  课堂笔记  ', 'description': '',
                'fileName': 'note.txt', 'size': 3, 'sha256': sha.upper()}

        def create(client, meta, raw=None, content_type='application/json'):
            payload = raw if raw is not None else json.dumps(meta, ensure_ascii=False).encode('utf-8')
            return client.post('/sharing/v1/uploads', content=payload,
                               headers={'Content-Type': content_type})

        with self.client(token) as client:
            response = client.post('/sharing/v1/uploads', content=json.dumps(good).encode('utf-8'),
                                   headers={'Content-Type': 'text/plain'})
            self.assertEqual(response.status_code, 422, response.text)
            self.assertEqual(response.json(), {'detail': MSG_INVALID})
            bad_metas = []
            extra = dict(good); extra['owner'] = 'teacher'; bad_metas.append(extra)
            missing = dict(good); missing.pop('description'); bad_metas.append(missing)
            for key, value in (
                ('kind', 'video'), ('title', '   '), ('title', '字' * 81),
                ('description', 'a' * 501), ('fileName', 'CON.txt'),
                ('fileName', 'sub/note.txt'), ('fileName', 'note.exe'),
                ('kind', 'skill'), ('size', 0), ('size', 20971521), ('size', '3'),
                ('sha256', '0' * 63), ('sha256', 'g' * 64),
            ):
                meta = dict(good); meta[key] = value; bad_metas.append(meta)
            for meta in bad_metas:
                r = create(client, meta)
                self.assertEqual(r.status_code, 422, (meta, r.text))
                self.assertEqual(r.json(), {'detail': MSG_INVALID})
            duplicate = ('{"kind":"document","kind":"document","title":"x","description":"",'
                         f'"fileName":"a.txt","size":3,"sha256":"{sha}"}}')
            for raw in (duplicate.encode(), b'{', b'[]',
                        ('{"kind":"document","title":"x","description":"","fileName":"a.txt",'
                         f'"size":3,"sha256":"{sha}","size":NaN}}').encode()):
                r = create(client, None, raw=raw)
                self.assertEqual(r.status_code, 422, raw)
                self.assertEqual(r.json(), {'detail': MSG_INVALID})

            created = create(client, good)
            self.assertEqual(created.status_code, 201, created.text)
            upload_id = created.json()['uploadId']
            self.assertRegex(upload_id, r'^up_[0-9a-f]{24}$')

            def part(index, data, content_type='application/octet-stream'):
                return client.post(f'/sharing/v1/uploads/{upload_id}/parts/{index}', content=data,
                                   headers={'Content-Type': content_type})

            r = client.post(f'/sharing/v1/uploads/{upload_id}/parts/00', content=body,
                            headers={'Content-Type': 'application/octet-stream'})
            self.assertEqual(r.status_code, 422, r.text)
            self.assertEqual(part(1, body).status_code, 409)
            self.assertEqual(part(0, body, 'text/plain').status_code, 422)
            self.assertEqual(part(0, b'ab').status_code, 422)
            self.assertEqual(part(0, b'a' * 192001).status_code, 413)
            self.assertEqual(part(0, body).status_code, 204)
            self.assertEqual(part(0, body).status_code, 204)  # identical replay
            self.assertEqual(part(0, b'abd').status_code, 409)  # conflicting replay
            r = client.post(f'/sharing/v1/uploads/{upload_id}/complete', content=b'x')
            self.assertEqual(r.status_code, 422, r.text)
            self.assertEqual(r.json(), {'detail': MSG_INVALID})
            r = client.post(f'/sharing/v1/uploads/{upload_id}/complete', content=b'')
            self.assertEqual(r.status_code, 204, r.text)
            r = client.post(f'/sharing/v1/uploads/{upload_id}/complete', content=b'')
            self.assertEqual(r.status_code, 204, r.text)  # idempotent, no duplicate
            self.assertEqual(part(0, body).status_code, 409)
            listing = client.get('/sharing/v1/resources', params={'limit': 20}).json()
            self.assertEqual(len(listing['items']), 1)
            item = listing['items'][0]
            self.assertEqual(item['title'], '课堂笔记')
            self.assertEqual(item['sha256'], sha)
            self.assertEqual(item['size'], 3)

            # Hash mismatch fails with the fixed message and invalidates the ticket.
            wrong_meta = dict(good); wrong_meta['sha256'] = '0' * 64
            r = create(client, wrong_meta)
            self.assertEqual(r.status_code, 201, r.text)
            uid = r.json()['uploadId']
            self.assertEqual(client.post(f'/sharing/v1/uploads/{uid}/parts/0', content=body,
                                         headers={'Content-Type': 'application/octet-stream'}).status_code, 204)
            r = client.post(f'/sharing/v1/uploads/{uid}/complete', content=b'')
            self.assertEqual(r.status_code, 422, r.text)
            self.assertEqual(r.json(), {'detail': '文件校验未通过，请重新上传。'})
            r = client.post(f'/sharing/v1/uploads/{uid}/complete', content=b'')
            self.assertEqual(r.status_code, 409, r.text)

            def upload_full(name, data, kind=None):
                meta = {'kind': kind or ('skill' if name.endswith('.md') else 'document'),
                        'title': 'T', 'description': '', 'fileName': name, 'size': len(data),
                        'sha256': hashlib.sha256(data).hexdigest()}
                r = create(client, meta)
                self.assertEqual(r.status_code, 201, r.text)
                u = r.json()['uploadId']
                for index, offset in enumerate(range(0, len(data), 192000)):
                    chunk = data[offset:offset + 192000]
                    pr = client.post(f'/sharing/v1/uploads/{u}/parts/{index}', content=chunk,
                                     headers={'Content-Type': 'application/octet-stream'})
                    self.assertEqual(pr.status_code, 204, pr.text)
                return client.post(f'/sharing/v1/uploads/{u}/complete', content=b'')

            bad_utf8 = b'\xff\xfe'
            r = upload_full('bad.txt', bad_utf8)
            self.assertEqual(r.status_code, 422, r.text)
            self.assertEqual(r.json(), {'detail': MSG_INVALID})
            r = upload_full('bad.pdf', b'hello pdf')
            self.assertEqual(r.status_code, 422, r.text)
            good_pdf = b'%PDF-1.4\n1 0 obj\n<<>>\nendobj\n%%EOF\n'
            r = upload_full('ok.pdf', good_pdf)
            self.assertEqual(r.status_code, 204, r.text)
            buffer = io.BytesIO()
            with zipfile.ZipFile(buffer, 'w') as archive:
                archive.writestr('[Content_Types].xml', '<Types/>')
                archive.writestr('word/document.xml', '<w:document/>')
            good_docx = buffer.getvalue()
            r = upload_full('ok.docx', good_docx)
            self.assertEqual(r.status_code, 204, r.text)
            buffer = io.BytesIO()
            with zipfile.ZipFile(buffer, 'w') as archive:
                archive.writestr('[Content_Types].xml', '<Types/>')
                archive.writestr('word/other.xml', '<x/>')
            missing_part = buffer.getvalue()
            r = upload_full('bad.docx', missing_part)
            self.assertEqual(r.status_code, 422, r.text)

    def test_pending_quota_and_logout_cleans_uploads(self):
        self.start()
        token = self.login('student_a', PASSWORD_A)
        body = b'a'
        meta = {'kind': 'document', 'title': 'T', 'description': '', 'fileName': 'a.txt',
                'size': len(body), 'sha256': hashlib.sha256(body).hexdigest()}
        with self.client(token) as client:
            upload_ids = []
            for _ in range(32):
                r = client.post('/sharing/v1/uploads', json=meta)
                self.assertEqual(r.status_code, 201, r.text)
                upload_ids.append(r.json()['uploadId'])
            r = client.post('/sharing/v1/uploads', json=meta)
            self.assertEqual(r.status_code, 429, r.text)
            self.assertEqual(r.json(), {'detail': '请求频繁，请稍后再试。'})
            tmp = self.root / 'sharing' / 'tmp'
            self.assertTrue((tmp / upload_ids[0]).is_dir())
            r = client.delete('/auth/logout')
            self.assertEqual(r.status_code, 200, r.text)
            self.assertEqual(r.json(), {'authenticated': False})
            for uid in upload_ids:
                self.assertFalse((tmp / uid).exists(), uid)
            self.assertEqual([p.name for p in tmp.iterdir()] if tmp.is_dir() else [], [])
        # Another user's quota is separate.
        other = self.login('student_b', PASSWORD_B)
        with self.client(other) as client:
            r = client.post('/sharing/v1/uploads', json=meta)
            self.assertEqual(r.status_code, 201, r.text)

    # -- storage layout, cleanup, cursor -----------------------------------

    def test_storage_layout_cleanup_and_cursor(self):
        self.start()
        token = self.login('student_a', PASSWORD_A)
        body = b'# Notes\nalpha\n'
        description = '含"引号"和\\反斜杠\n换行'
        resource = self.publish(token, '磁盘布局', name='layout.md', body=body, description=description)
        sh = self.root / 'sharing'
        res_dir = sh / 'resources'
        rid = resource['id']
        raw = (res_dir / f'{rid}.json').read_bytes()
        meta = json.loads(raw.decode('utf-8'))
        self.assertEqual(list(meta.keys()), ['v', 'id', 'space', 'owner', 'role', 'kind', 'title',
                                             'description', 'fileName', 'size', 'sha256',
                                             'createdNs', 'createdAt'])
        self.assertEqual(raw, json.dumps(meta, ensure_ascii=False, separators=(',', ':')).encode('utf-8'))
        self.assertEqual(meta['v'], 1)
        self.assertEqual(meta['id'], rid)
        self.assertEqual(meta['space'], 'local')
        self.assertEqual(meta['owner'], 'student_a')
        self.assertEqual(meta['role'], 'student')
        self.assertEqual(meta['kind'], 'skill')
        self.assertEqual(meta['title'], '磁盘布局')
        self.assertEqual(meta['description'], description)
        self.assertEqual(meta['fileName'], 'layout.md')
        self.assertEqual(meta['size'], len(body))
        self.assertEqual(meta['sha256'], hashlib.sha256(body).hexdigest())
        self.assertEqual(meta['createdAt'], _fmt_time(meta['createdNs']))
        self.assertEqual((res_dir / f'{rid}.bin').read_bytes(), body)
        stored = raw.decode('utf-8')
        self.assertNotIn(SESSION, stored)
        self.assertNotIn(token, stored)

        big = b'#' + b'x' * 192000
        big_meta = {'kind': 'skill', 'title': '大文件', 'description': '', 'fileName': 'big.md',
                    'size': len(big), 'sha256': hashlib.sha256(big).hexdigest()}
        with self.client(token) as client:
            r = client.post('/sharing/v1/uploads', json=big_meta)
            self.assertEqual(r.status_code, 201, r.text)
            uid = r.json()['uploadId']
            r = client.post(f'/sharing/v1/uploads/{uid}/parts/0', content=big[:192000],
                            headers={'Content-Type': 'application/octet-stream'})
            self.assertEqual(r.status_code, 204, r.text)
            self.assertEqual((sh / 'tmp' / uid / 'part-0').read_bytes(), big[:192000])
            r = client.post(f'/sharing/v1/uploads/{uid}/parts/1', content=big[192000:],
                            headers={'Content-Type': 'application/octet-stream'})
            self.assertEqual(r.status_code, 204, r.text)
            self.assertEqual((sh / 'tmp' / uid / 'part-1').read_bytes(), big[192000:])
            r = client.post(f'/sharing/v1/uploads/{uid}/complete', content=b'')
            self.assertEqual(r.status_code, 204, r.text)
            self.assertFalse((sh / 'tmp' / uid).exists())
            items = client.get('/sharing/v1/resources', params={'limit': 20}).json()['items']
            ids = [i['id'] for i in items]
            self.assertEqual(len(ids), 2)
            big_id = [i for i in items if i['size'] == len(big)][0]['id']
            self.assertEqual(ids[0], big_id)
            page1 = client.get('/sharing/v1/resources', params={'limit': 1}).json()
            self.assertEqual([i['id'] for i in page1['items']], [ids[0]])
            old_cursor = page1['nextCursor']
            self.assertIsNotNone(old_cursor)
            page2 = client.get('/sharing/v1/resources', params={'limit': 1, 'cursor': old_cursor}).json()
            self.assertEqual([i['id'] for i in page2['items']], [ids[1]])
            self.assertIsNone(page2['nextCursor'])
            self.assertEqual(client.get('/sharing/v1/resources',
                                        params={'limit': 1, 'cursor': old_cursor + 'x'}).status_code, 422)
            self.assertEqual(client.get('/sharing/v1/resources',
                                        params={'limit': 1, 'cursor': old_cursor, 'q': 'x'}).status_code, 422)
        self.stop()

        # Plant corrupt / orphan / read-only leftovers; startup must scrub them.
        def readonly(path):
            os.chmod(path, stat.S_IREAD)

        orphan = res_dir / ('res_' + 'a' * 24 + '.bin')
        orphan.write_bytes(b'orphan')
        readonly(orphan)
        bad_hash_base = res_dir / ('res_' + 'b' * 24)
        bad_hash_meta = dict(meta)
        bad_hash_meta['id'] = bad_hash_base.name
        bad_hash_meta['sha256'] = '0' * 64
        (res_dir / f'{bad_hash_base.name}.json').write_text(
            json.dumps(bad_hash_meta, ensure_ascii=False), encoding='utf-8')
        (res_dir / f'{bad_hash_base.name}.bin').write_bytes(body)
        bad_json = res_dir / ('res_' + 'c' * 24)
        (res_dir / f'{bad_json.name}.json').write_text('{"v":1,"id":', encoding='utf-8')
        (res_dir / f'{bad_json.name}.bin').write_bytes(body)
        unknown = res_dir / 'readonly-unknown.txt'
        unknown.write_text('junk', encoding='utf-8')
        readonly(unknown)
        ro_dir = res_dir / 'readonly-dir'
        ro_dir.mkdir()
        (ro_dir / 'inner.txt').write_bytes(b'junk')
        readonly(ro_dir)
        near_id = 'res_' + 'd' * 24
        near_ns = _max_valid_ns()
        near_meta = {'v': 1, 'id': near_id, 'space': 'local', 'owner': 'student_a', 'role': 'student',
                     'kind': 'document', 'title': 'Near Max', 'description': '', 'fileName': 'near.txt',
                     'size': len(body), 'sha256': hashlib.sha256(body).hexdigest(),
                     'createdNs': near_ns, 'createdAt': _fmt_time(near_ns)}
        (res_dir / f'{near_id}.json').write_text(
            json.dumps(near_meta, ensure_ascii=False), encoding='utf-8')
        (res_dir / f'{near_id}.bin').write_bytes(body)
        stale = sh / 'tmp' / 'up_stale'
        stale.mkdir(parents=True, exist_ok=True)
        (stale / 'part-0').write_bytes(b'stale')

        self.start()
        token = self.login('student_a', PASSWORD_A)
        with self.client(token) as client:
            stale_cursor = client.get('/sharing/v1/resources',
                                      params={'limit': 1, 'cursor': old_cursor})
            self.assertEqual(stale_cursor.status_code, 422, stale_cursor.text)
            self.assertEqual(stale_cursor.json(), {'detail': MSG_INVALID})
            items = client.get('/sharing/v1/resources', params={'limit': 20}).json()['items']
            self.assertEqual({i['id'] for i in items}, {rid, big_id})
            for name in (orphan.name, f'{bad_hash_base.name}.json', f'{bad_hash_base.name}.bin',
                         f'{bad_json.name}.json', f'{bad_json.name}.bin', unknown.name, ro_dir.name,
                         f'{near_id}.json', f'{near_id}.bin'):
                self.assertFalse((res_dir / name).exists(), name)
            self.assertFalse((sh / 'tmp').exists() and any((sh / 'tmp').iterdir()))
            self.assertEqual(sorted(p.name for p in res_dir.iterdir()),
                             sorted([f'{rid}.bin', f'{rid}.json', f'{big_id}.bin', f'{big_id}.json']))
            download = client.get(f'/sharing/v1/resources/{rid}/content')
            self.assertEqual(download.status_code, 200, download.text)
            self.assertEqual(download.content, body)
        newest = self.publish(token, '重启后', name='after.txt', body=b'after restart')
        with self.client(token) as client:
            after = client.get('/sharing/v1/resources', params={'limit': 20}).json()['items']
        self.assertEqual(after[0]['id'], newest['id'])
        self.assertEqual(len(after), 3)


class SharingInteropTests(unittest.TestCase):
    """Python and C test servers share one storage directory byte-for-byte."""

    maxDiff = None

    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp(prefix='finedu-c-interop-'))
        self.accounts = self.tmp / 'account.sqlite3'
        store = AccountStore(self.accounts)
        store.ensure()
        store.register('student_a', 'a@example.org', PASSWORD_A.encode('utf-8'))
        store.register('student_b', 'b@example.org', PASSWORD_B.encode('utf-8'))
        self.root = self.tmp / 'server'
        self.port = base.free_port()
        self.url = f'http://127.0.0.1:{self.port}'
        self.proc = None
        self.log_handle = None
        self.log = self.tmp / 'server.log'

    def tearDown(self):
        self._stop()
        shutil.rmtree(self.tmp, ignore_errors=True)

    def _start(self, command):
        env = dict(os.environ)
        env['FINEDU_TEST_SERVER_PORT'] = str(self.port)
        env['FINEDU_TEST_SERVER_ACCOUNTS'] = str(self.accounts)
        env['FINEDU_TEST_SERVER_ROOT'] = str(self.root)
        env['FINEDU_TEST_SERVER_SESSION'] = SESSION
        env.pop('FINEDU_DEEPSEEK_KEY', None)
        self.log_handle = open(self.log, 'a', encoding='utf-8')
        self.proc = subprocess.Popen(command, cwd=str(REPO), env=env,
                                     stdout=self.log_handle, stderr=subprocess.STDOUT)
        deadline = time.time() + 40
        while time.time() < deadline:
            if self.proc.poll() is not None:
                raise AssertionError('server exited early: ' + self.log.read_text(encoding='utf-8'))
            try:
                response = httpx.get(self.url + '/auth/state',
                                     headers={'X-FinEdu-Session': SESSION}, timeout=2)
                if response.status_code == 200:
                    return
            except httpx.HTTPError:
                pass
            time.sleep(0.1)
        raise AssertionError('server did not become ready: ' + self.log.read_text(encoding='utf-8'))

    def _start_python(self):
        self._start([sys.executable, str(REPO / 'tests' / 'sharing_test_server.py')])

    def _start_c(self):
        ensure_built()
        self._start([str(EXE)])

    def _stop(self):
        proc, self.proc = self.proc, None
        if proc is not None:
            if proc.poll() is None:
                proc.terminate()
                try:
                    proc.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    proc.kill()
                    proc.wait(timeout=10)
        if self.log_handle is not None:
            self.log_handle.close()
            self.log_handle = None

    def _client(self, token=None):
        headers = {'X-FinEdu-Session': SESSION}
        if token:
            headers['X-FinEdu-Auth'] = token
        return httpx.Client(base_url=self.url, headers=headers, timeout=30)

    def _login(self, username, password):
        with self._client() as client:
            response = client.post(f'/auth/login?username={username}',
                                   content=base.envelope(password))
        self.assertEqual(response.status_code, 200, response.text)
        payload = response.json()
        self.assertEqual(payload['username'], username)
        return payload

    def _items(self, token, **params):
        with self._client(token) as client:
            response = client.get('/sharing/v1/resources', params=params or {'limit': 100})
        self.assertEqual(response.status_code, 200, response.text)
        return response.json()['items']

    def _publish(self, token, title, name='note.txt', body=b'hello sharing', description=''):
        meta = {'kind': 'skill' if name.endswith('.md') else 'document', 'title': title,
                'description': description, 'fileName': name, 'size': len(body),
                'sha256': hashlib.sha256(body).hexdigest()}
        with self._client(token) as client:
            created = client.post('/sharing/v1/uploads', json=meta)
            self.assertEqual(created.status_code, 201, created.text)
            upload_id = created.json()['uploadId']
            for index, offset in enumerate(range(0, len(body), 192000)):
                part = client.post(f'/sharing/v1/uploads/{upload_id}/parts/{index}',
                                   content=body[offset:offset + 192000],
                                   headers={'Content-Type': 'application/octet-stream'})
                self.assertEqual(part.status_code, 204, part.text)
            done = client.post(f'/sharing/v1/uploads/{upload_id}/complete', content=b'')
            self.assertEqual(done.status_code, 204, done.text)
        found = [item for item in self._items(token, limit=100, mine='true') if item['title'] == title]
        self.assertEqual(len(found), 1, found)
        return found[0]

    def _download(self, token, resource_id):
        with self._client(token) as client:
            return client.get(f'/sharing/v1/resources/{resource_id}/content')

    def test_python_and_c_servers_interchange(self):
        salt_a = AccountStore(self.accounts).get('student_a')['salt']
        expected_profile = hashlib.sha256(salt_a).hexdigest()[:32]

        # --- 1. Python server publishes into the shared storage ---
        self._start_python()
        py_login = self._login('student_a', PASSWORD_A)
        self.assertEqual(py_login['profile'], expected_profile)
        self.assertIsNone(self._login('teacher', 'teacher')['profile'])
        self.assertIsNone(self._login('student', 'student')['profile'])
        py_token = py_login['token']
        large = b'#' + b'a' * 192000
        py_large = self._publish(py_token, 'Python 大文件', name='py-big.md',
                                 body=large, description='来自 Python')
        py_small = self._publish(py_token, 'Python 小文件', name='py-small.txt',
                                 body=b'python small body', description='desc')
        py_ids = [item['id'] for item in self._items(py_token)]
        self.assertEqual(py_ids, [py_small['id'], py_large['id']])
        self._stop()

        # --- 2. C server reads and downloads the Python-written data ---
        self._start_c()
        c_login = self._login('student_a', PASSWORD_A)
        self.assertEqual(c_login['profile'], py_login['profile'])
        self.assertEqual(c_login['profile'], expected_profile)
        self.assertIsNone(self._login('teacher', 'teacher')['profile'])
        self.assertIsNone(self._login('student', 'student')['profile'])
        c_token = c_login['token']
        self.assertEqual([item['id'] for item in self._items(c_token)], py_ids)
        for item, payload in ((py_small, b'python small body'), (py_large, large)):
            download = self._download(c_token, item['id'])
            self.assertEqual(download.status_code, 200, download.text)
            self.assertEqual(download.content, payload)
            self.assertEqual(int(download.headers['content-length']), len(payload))

        # --- 3. C server publishes; metadata bytes match Python's serialization ---
        c_large_body = b'#' + b'b' * 192000
        c_large = self._publish(c_token, 'C 大文件', name='c-big.md',
                                body=c_large_body, description='来自 C')
        c_small = self._publish(c_token, 'C 小文件', name='c-small.txt',
                                body=b'c small body', description='desc')
        c_ids = [item['id'] for item in self._items(c_token)]
        self.assertEqual(c_ids[:2], [c_small['id'], c_large['id']])
        self.assertEqual(c_ids[2:], py_ids)
        raw = (self.root / 'sharing' / 'resources' / f"{c_small['id']}.json").read_bytes()
        written = json.loads(raw.decode('utf-8'))
        self.assertEqual(list(written.keys()), ['v', 'id', 'space', 'owner', 'role', 'kind', 'title',
                                                'description', 'fileName', 'size', 'sha256',
                                                'createdNs', 'createdAt'])
        self.assertEqual(raw, json.dumps(written, ensure_ascii=False, separators=(',', ':')).encode('utf-8'))
        self.assertEqual((self.root / 'sharing' / 'resources' / f"{c_small['id']}.bin").read_bytes(),
                         b'c small body')
        self._stop()

        # --- 4. Python server loads the C-written resources and withdraws one ---
        self._start_python()
        py2 = self._login('student_a', PASSWORD_A)
        self.assertEqual(py2['profile'], c_login['profile'])
        self.assertEqual([item['id'] for item in self._items(py2['token'])], c_ids)
        self.assertEqual(self._download(py2['token'], c_large['id']).content, c_large_body)
        self.assertEqual(self._download(py2['token'], c_small['id']).content, b'c small body')
        with self._client(py2['token']) as client:
            withdrawn = client.delete(f"/sharing/v1/resources/{c_small['id']}")
        self.assertEqual(withdrawn.status_code, 204, withdrawn.text)
        self._stop()

        # --- 5. C server sees the withdrawal persisted ---
        self._start_c()
        c2 = self._login('student_a', PASSWORD_A)
        final_ids = [item['id'] for item in self._items(c2['token'])]
        self.assertEqual(final_ids, [c_large['id']] + py_ids)


if __name__ == '__main__':
    unittest.main()
