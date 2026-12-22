"""Tests for the C (MSVC) online authority service in authority/.

The service is started as a real subprocess (loopback only) and exercised with
httpx. Tokens signed by the C build are verified with the independent Python
implementation in authority-py/tokens.py, and the desktop-side RemoteAuthority
adapter runs against the real process as well.
"""
from __future__ import annotations

import json
import os
import shutil
import socket
import subprocess
import sys
import time
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory

import httpx

REPO = Path(__file__).resolve().parents[1]
for _path in (str(REPO), str(Path(__file__).resolve().parent)):
    if _path not in sys.path:
        sys.path.insert(0, _path)

import backend.api as api_module  # noqa: E402
from authority_py import ed25519  # noqa: E402
from authority_py.service import AuthorityStore  # noqa: E402
from authority_py.tokens import (TokenError, b64url_decode, key_id, verify_access,  # noqa: E402
                                 verify_binding, verify_license)
from backend.accounts import AccountStore  # noqa: E402
from backend.api import create_app  # noqa: E402
from backend.offline import AuthorityDenied  # noqa: E402
from backend.remote_authority import (EnrollmentRejected, RemoteAuthority,  # noqa: E402
                                      expected_role)
from backend.vault import Vault, dpapi  # noqa: E402

C_DIR = REPO / 'authority'
BUILD_PS1 = C_DIR / 'build.ps1'
EXE = C_DIR / 'build' / 'finedu_authority_c.exe'
ADMIN = 'admin-token-for-tests-0123456789'
ISSUER = 'finedu-authority'

_BUILT = False


def ensure_built() -> None:
    """Build the MSVC executable on demand when it does not exist yet."""
    global _BUILT
    if _BUILT and EXE.is_file():
        return
    if not EXE.is_file():
        shell = shutil.which('powershell') or shutil.which('powershell.exe') or shutil.which('pwsh')
        if not shell:
            raise AssertionError('PowerShell is required to build the C authority service')
        proc = subprocess.run(
            [shell, '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', str(BUILD_PS1)],
            cwd=str(C_DIR), capture_output=True, text=True, encoding='utf-8', errors='replace', timeout=600)
        if proc.returncode != 0:
            raise AssertionError(f'C authority build failed ({proc.returncode}):\n{proc.stdout}\n{proc.stderr}')
    if not EXE.is_file():
        raise AssertionError(f'C authority executable missing after build: {EXE}')
    _BUILT = True


def free_port() -> int:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as sock:
        sock.bind(('127.0.0.1', 0))
        return int(sock.getsockname()[1])


def run_cli(*args, env=None, timeout=30):
    full_env = dict(os.environ)
    full_env.pop('FINEDU_AUTHORITY_DB', None)
    full_env.pop('FINEDU_AUTHORITY_ADMIN_TOKEN', None)
    if env:
        full_env.update(env)
    return subprocess.run([str(EXE), *args], capture_output=True, text=True, encoding='utf-8',
                          errors='replace', timeout=timeout, env=full_env)


def make_key(folder: Path) -> dict:
    key_path = folder / 'signing-key.json'
    proc = run_cli('keygen', '--out', str(key_path))
    if proc.returncode != 0:
        raise AssertionError(f'keygen failed: {proc.stderr}')
    document = json.loads(key_path.read_text(encoding='utf-8'))
    seed = b64url_decode(document['seed'], max_bytes=64)
    public = ed25519.public_key(seed)
    assert public == b64url_decode(document['publicKey'], max_bytes=64)
    assert document['keyId'] == key_id(public)
    return {'path': key_path, 'document': document, 'seed': seed, 'public': public,
            'kid': document['keyId']}


class CServers:
    """Subprocess wrapper for finedu_authority_c.exe serve."""

    def __init__(self, folder: Path, key: dict | None = None, db_name: str = 'authority.sqlite3',
                 admin: str | None = ADMIN, issuer: str | None = None, start: bool = True):
        self.folder = folder
        self.key = key if key is not None else make_key(folder)
        self.db = folder / db_name
        self.port = free_port()
        self.url = f'http://127.0.0.1:{self.port}'
        self.admin = admin
        self.issuer = issuer
        self.proc: subprocess.Popen | None = None
        self.banner = ''
        if start:
            self.start()

    def start(self) -> None:
        ensure_built()
        env = dict(os.environ)
        env.pop('FINEDU_AUTHORITY_DB', None)
        if self.admin is None:
            env.pop('FINEDU_AUTHORITY_ADMIN_TOKEN', None)
        else:
            env['FINEDU_AUTHORITY_ADMIN_TOKEN'] = self.admin
        args = [str(EXE), 'serve', '--db', str(self.db), '--key', str(self.key['path']),
                '--port', str(self.port)]
        if self.issuer:
            args += ['--issuer', self.issuer]
        self.proc = subprocess.Popen(args, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True,
                                     encoding='utf-8', errors='replace', env=env)
        deadline = time.time() + 15
        while time.time() < deadline:
            if self.proc.poll() is not None:
                out, err = self.proc.communicate(timeout=5)
                raise AssertionError(f'authority server exited early ({self.proc.returncode}): {out} {err}')
            try:
                response = httpx.get(self.url + '/health', timeout=0.5, trust_env=False)
                if response.status_code == 200:
                    return
            except httpx.HTTPError:
                pass
            time.sleep(0.03)
        self.stop()
        raise AssertionError('authority server did not become ready')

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
        self.banner = out or ''
        self.proc = None

    def client(self, **kwargs) -> httpx.Client:
        return httpx.Client(base_url=self.url, trust_env=False, timeout=5.0, **kwargs)

    def provision(self, login='teacher', role='teacher') -> tuple[str, str]:
        with self.client(headers={'X-Authority-Admin': ADMIN}) as client:
            created = client.post('/admin/users', json={'login': login, 'role': role})
            assert created.status_code == 201, created.text
            user_id = created.json()['userId']
            code = client.post('/admin/enrollments', json={'userId': user_id})
            assert code.status_code == 201, code.text
            return user_id, code.json()['code']

    def enroll(self, code: str, secret: str = 's' * 32, label: str = 'lab') -> httpx.Response:
        with self.client() as client:
            return client.post('/v1/enroll', json={'code': code, 'deviceSecret': secret, 'label': label})

    def admin_post(self, path: str, body: dict) -> httpx.Response:
        with self.client(headers={'X-Authority-Admin': ADMIN}) as client:
            return client.post(path, json=body)


class CliAndKeygenTests(unittest.TestCase):
    def setUp(self):
        self.folder = TemporaryDirectory()
        self.addCleanup(self.folder.cleanup)
        self.root = Path(self.folder.name)
        ensure_built()

    def test_selftest_runs_rfc8032_vectors(self):
        proc = run_cli('selftest')
        self.assertEqual(proc.returncode, 0, proc.stderr)
        self.assertIn('selftest ok', proc.stdout)

    def test_help_lists_commands(self):
        for flag in ('--help', '-h'):
            proc = run_cli(flag)
            self.assertEqual(proc.returncode, 0)
            self.assertIn('keygen', proc.stdout)
            self.assertIn('serve', proc.stdout)

    def test_keygen_creates_verifiable_key_and_refuses_overwrite(self):
        key_path = self.root / 'nested' / 'signing-key.json'
        proc = run_cli('keygen', '--out', str(key_path))
        self.assertEqual(proc.returncode, 0, proc.stderr)
        summary = json.loads(proc.stdout)
        document = json.loads(key_path.read_text(encoding='utf-8'))
        self.assertEqual(document['v'], 1)
        seed = b64url_decode(document['seed'], max_bytes=64)
        self.assertEqual(len(seed), 32)
        public = ed25519.public_key(seed)
        self.assertEqual(b64url_decode(document['publicKey'], max_bytes=64), public)
        self.assertEqual(document['keyId'], key_id(public))
        self.assertEqual(summary, {'publicKey': document['publicKey'], 'keyId': document['keyId']})
        self.assertNotIn('seed', summary)

        again = run_cli('keygen', '--out', str(key_path))
        self.assertNotEqual(again.returncode, 0)
        self.assertTrue(again.stderr.startswith('error: '))
        self.assertIn('refusing to overwrite', again.stderr)
        self.assertEqual(key_path.read_text(encoding='utf-8'), json.dumps(document, separators=(',', ':')))

    def test_keygen_accepts_equals_syntax_and_validates_arguments(self):
        out = self.root / 'k.json'
        self.assertEqual(run_cli('keygen', f'--out={out}').returncode, 0)
        self.assertTrue(out.is_file())
        self.assertEqual(run_cli('keygen').returncode, 2)
        self.assertEqual(run_cli('keygen', '--bogus').returncode, 2)
        self.assertEqual(run_cli('unknown-command').returncode, 2)
        self.assertEqual(run_cli().returncode, 2)

    def test_serve_refuses_missing_admin_token_and_bad_configuration(self):
        key = make_key(self.root)
        db = self.root / 'a.sqlite3'
        proc = run_cli('serve', '--db', str(db), '--key', str(key['path']))
        self.assertEqual(proc.returncode, 2)
        self.assertIn('FINEDU_AUTHORITY_ADMIN_TOKEN', proc.stderr)

        short = run_cli('serve', '--db', str(db), '--key', str(key['path']),
                        env={'FINEDU_AUTHORITY_ADMIN_TOKEN': 'too-short'})
        self.assertEqual(short.returncode, 2)

        env = {'FINEDU_AUTHORITY_ADMIN_TOKEN': ADMIN}
        self.assertEqual(run_cli('serve', '--key', str(key['path']), env=env).returncode, 2)
        self.assertEqual(run_cli('serve', '--db', str(db), env=env).returncode, 2)
        self.assertEqual(run_cli('serve', '--key', str(key['path']), '--port', 'abc', env=env).returncode, 2)
        self.assertEqual(run_cli('serve', '--key', str(key['path']), '--port', '70000', env=env).returncode, 2)
        self.assertEqual(run_cli('serve', '--db', str(db), '--key', str(key['path']),
                                 '--unknown', 'x', env=env).returncode, 2)
        self.assertEqual(run_cli('serve', '--db', str(db), '--key', str(self.root / 'missing.json'),
                                 env=env).returncode, 2)

        broken = self.root / 'broken-key.json'
        broken.write_text(json.dumps({'v': 1, 'seed': key['document']['seed'],
                                      'publicKey': 'A' * 43, 'keyId': 'x'}), encoding='utf-8')
        tampered = run_cli('serve', '--db', str(db), '--key', str(broken), env=env)
        self.assertEqual(tampered.returncode, 2)
        self.assertIn('invalid', tampered.stderr)

        garbage = self.root / 'garbage.json'
        garbage.write_text('not json', encoding='utf-8')
        self.assertEqual(run_cli('serve', '--db', str(db), '--key', str(garbage), env=env).returncode, 2)

    def test_serve_banner_and_reject_bad_issuer(self):
        key = make_key(self.root)
        db = self.root / 'a.sqlite3'
        env = {'FINEDU_AUTHORITY_ADMIN_TOKEN': ADMIN}
        bad = run_cli('serve', '--db', str(db), '--key', str(key['path']), '--issuer', 'x' * 65, env=env)
        self.assertEqual(bad.returncode, 2)
        port = free_port()
        proc = subprocess.Popen([str(EXE), 'serve', '--db', str(db), '--key', str(key['path']),
                                 '--port', str(port), '--issuer', 'school-auth'],
                                stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True,
                                encoding='utf-8', env=dict(os.environ, **env))
        try:
            deadline = time.time() + 10
            ok = False
            while time.time() < deadline:
                try:
                    response = httpx.get(f'http://127.0.0.1:{port}/health', timeout=0.5, trust_env=False)
                    ok = response.status_code == 200
                    break
                except httpx.HTTPError:
                    time.sleep(0.03)
            self.assertTrue(ok)
            self.assertEqual(response.json()['issuer'], 'school-auth')
            with httpx.Client(base_url=f'http://127.0.0.1:{port}', trust_env=False, timeout=5.0) as client:
                self.assertEqual(client.get('/health').headers.get('cache-control'), 'no-store')
        finally:
            proc.terminate()
            out, _ = proc.communicate(timeout=5)
        self.assertIn('FinEdu authority service (C build, MSVC)', out)
        self.assertIn('school-auth', out)
        self.assertIn(f'127.0.0.1:{port}', out)


class AuthorityServerTests(unittest.TestCase):
    def setUp(self):
        self.folder = TemporaryDirectory()
        self.addCleanup(self.folder.cleanup)
        self.root = Path(self.folder.name)
        self.server = CServers(self.root)
        self.addCleanup(self.server.stop)
        self.admin = {'X-Authority-Admin': ADMIN}
        self.key = self.server.key

    def test_enrollment_is_single_use_and_hashes_secrets(self):
        user_id, code = self.server.provision('teacher', 'teacher')
        enrolled = self.server.enroll(code, label='front desk ')
        self.assertEqual(enrolled.status_code, 201, enrolled.text)
        body = enrolled.json()
        self.assertEqual((body['userId'], body['role'], body['issuer'], body['keyId']),
                         (user_id, 'teacher', ISSUER, self.key['kid']))
        self.assertRegex(body['deviceId'], r'^dev_[0-9a-f]{24}$')
        claims = verify_binding(self.key['public'], body['binding'], issuer=ISSUER, kid=self.key['kid'])
        self.assertEqual((claims['sub'], claims['device']), (user_id, body['deviceId']))
        self.assertRegex(claims['jti'], r'^[0-9a-f]{24}$')

        self.assertEqual(self.server.enroll(code, secret='t' * 32).status_code, 403)
        self.assertEqual(self.server.enroll('x' * 24).status_code, 403)
        self.assertEqual(self.server.enroll(code, secret='short').status_code, 403)
        self.assertEqual(self.server.enroll(code, label='x' * 65).status_code, 403)
        self.assertEqual(self.server.enroll(code, label='bad\x01label').status_code, 403)

        raw = self.server.db.read_bytes() + (self.server.folder / 'authority.sqlite3-wal').read_bytes() \
            if (self.server.folder / 'authority.sqlite3-wal').exists() else self.server.db.read_bytes()
        self.assertNotIn(code.encode(), raw)
        self.assertNotIn(b'ssssssss', raw)
        self.assertNotIn(ADMIN.encode(), raw)

        # a second device can enroll with a fresh code; labels are trimmed on storage
        with self.server.client(headers=self.admin) as client:
            created = client.post('/admin/users', json={'login': 'student-a', 'role': 'student'})
            self.assertEqual(created.status_code, 201)
            code2 = client.post('/admin/enrollments', json={'userId': created.json()['userId'],
                                                             'ttlSeconds': 120}).json()
            self.assertGreaterEqual(code2['expiresAt'], int(time.time()) + 119)
            self.assertLessEqual(code2['expiresAt'], int(time.time()) + 121)
            self.assertEqual(len(code2['code']), 32)
            listed = client.get('/admin/users').json()
            device = [u for u in listed['users'] if u['userId'] == user_id][0]['devices'][0]
            self.assertEqual(device['label'], 'front desk')
            self.assertEqual(device['status'], 'active')
            self.assertEqual(device['revokeReason'], '')

    def test_admin_routes_require_token_and_validate_input(self):
        cases = (('/admin/users', {'login': 'a', 'role': 'student'}),
                 ('/admin/enrollments', {'userId': 'usr_' + '0' * 24}),
                 ('/admin/revoke', {'targetType': 'device', 'targetId': 'x'}))
        with self.server.client() as client:
            for path, body in cases:
                self.assertEqual(client.post(path, json=body).status_code, 403)
                self.assertEqual(client.post(path, json=body, headers={'X-Authority-Admin': 'wrong'}).status_code, 403)
                self.assertEqual(client.post(path, json=body, headers={'X-Authority-Admin': ADMIN + 'x'}).status_code, 403)
            self.assertEqual(client.get('/admin/users').status_code, 403)
            self.assertEqual(client.post('/admin/users', json={'login': 'a', 'role': 'admin'},
                                         headers=self.admin).status_code, 422)
            self.assertEqual(client.post('/admin/users', json={'login': 'a'},
                                         headers=self.admin).status_code, 400)
            self.assertEqual(client.post('/admin/users', content=b'not-json', headers=self.admin).status_code, 400)
            self.assertEqual(client.post('/admin/users', json={'login': 'a', 'role': 'student', 'x': 1},
                                         headers=self.admin).status_code, 400)
            self.assertEqual(client.post('/admin/users', json={'login': '  ', 'role': 'student'},
                                         headers=self.admin).status_code, 422)
            self.assertEqual(client.post('/admin/users', json={'login': 'a\nb', 'role': 'student'},
                                         headers=self.admin).status_code, 422)
            self.assertEqual(client.post('/admin/users', json={'login': 'x' * 65, 'role': 'student'},
                                         headers=self.admin).status_code, 422)
            self.assertEqual(client.post('/admin/users', json={'login': 5, 'role': 'student'},
                                         headers=self.admin).status_code, 422)

        user_id, _ = self.server.provision('teacher', 'teacher')
        with self.server.client(headers=self.admin) as client:
            self.assertEqual(client.post('/admin/users', json={'login': 'teacher', 'role': 'teacher'}).status_code, 409)
            self.assertEqual(client.post('/admin/users', json={'login': ' teacher ', 'role': 'teacher'}).status_code, 409)
            self.assertEqual(client.post('/admin/enrollments', json={'userId': 'usr_' + '0' * 24}).status_code, 404)
            self.assertEqual(client.post('/admin/enrollments', json={'userId': user_id, 'ttlSeconds': 5}).status_code, 422)
            self.assertEqual(client.post('/admin/enrollments', json={'userId': user_id, 'ttlSeconds': 90000}).status_code, 422)
            self.assertEqual(client.post('/admin/enrollments', json={'userId': user_id, 'ttlSeconds': 'x'}).status_code, 422)
            self.assertEqual(client.post('/admin/enrollments', json={'userId': user_id, 'ttlSeconds': True}).status_code, 422)
            self.assertEqual(client.post('/admin/revoke', json={'targetType': 'device', 'targetId': 'dev_' + '0' * 24}).status_code, 404)
            self.assertEqual(client.post('/admin/revoke', json={'targetType': 'user', 'targetId': 'usr_' + '0' * 24}).status_code, 404)
            self.assertEqual(client.post('/admin/revoke', json={'targetType': 'group', 'targetId': 'x'}).status_code, 422)
            self.assertEqual(client.post('/admin/revoke', json={'targetType': 'device', 'targetId': ''}).status_code, 422)
            self.assertEqual(client.post('/admin/revoke', json={'targetType': 'device', 'targetId': 'dev_' + '0' * 24,
                                                                 'reason': 'x' * 201}).status_code, 422)
            self.assertEqual(client.post('/admin/revoke', json={'targetType': 'device', 'targetId': 'dev_' + '0' * 24,
                                                                 'reason': 7}).status_code, 422)

    def test_malformed_and_oversized_requests(self):
        with self.server.client() as client:
            self.assertEqual(client.get('/missing').status_code, 404)
            self.assertEqual(client.get('/missing').json(), {'detail': 'Not Found'})
            self.assertEqual(client.post('/v1/enroll', content=b'{', headers={'Content-Type': 'application/json'}).status_code, 400)
            self.assertEqual(client.post('/v1/enroll', json=[1, 2]).status_code, 400)
            self.assertEqual(client.post('/v1/enroll', json={'code': 'x' * 24}).status_code, 400)
            self.assertEqual(client.post('/v1/enroll', json={'code': 'x' * 24, 'deviceSecret': 's' * 32,
                                                             'extra': 1}).status_code, 400)
            raw = b'{"code":"' + b'x' * 24 + b'","deviceSecret":"' + b's' * 32 + b'","deviceSecret":"' + b't' * 32 + b'"}'
            self.assertEqual(client.post('/v1/enroll', content=raw,
                                         headers={'Content-Type': 'application/json'}).status_code, 400)
            big = b'{"code":"' + b'x' * 17000 + b'"}'
            self.assertEqual(client.post('/v1/enroll', content=big,
                                         headers={'Content-Type': 'application/json'}).status_code, 400)
            self.assertEqual(client.post('/v1/enroll', json={'code': 12345678901234567890, 'deviceSecret': 's' * 32}).status_code, 403)

    def test_device_authorization_issues_scoped_license(self):
        user_id, code = self.server.provision('student-a', 'student')
        enrolled = self.server.enroll(code).json()
        device_id, secret = enrolled['deviceId'], 's' * 32
        headers = {'X-Device-Id': device_id, 'X-Device-Secret': secret}
        with self.server.client() as client:
            before = int(time.time())
            response = client.post('/v1/device/authorize', headers=headers)
            after = int(time.time())
            self.assertEqual(response.status_code, 200, response.text)
            body = response.json()
            self.assertGreaterEqual(body['expiresAt'], before + 30 * 86400)
            self.assertLessEqual(body['expiresAt'], after + 30 * 86400)
            self.assertEqual(body['offlineExpiresAt'], body['expiresAt'])
            self.assertGreaterEqual(body['accessExpiresAt'], before + 900)
            self.assertLessEqual(body['accessExpiresAt'], after + 900)
            claims = verify_license(self.key['public'], body['license'], issuer=ISSUER, kid=self.key['kid'],
                                    now=int(time.time()), subject=user_id, device=device_id, role='student')
            # offline license: short online window (exp) + longer offline allowance
            self.assertEqual((claims['exp'], claims['offlineUntil'], claims['epoch']),
                             (body['accessExpiresAt'], body['offlineExpiresAt'], 0))
            self.assertGreater(claims['offlineUntil'], claims['exp'])
            access = verify_access(self.key['public'], body['accessToken'], issuer=ISSUER,
                                   kid=self.key['kid'], now=int(time.time()), subject=user_id,
                                   device=device_id, role='student')
            self.assertEqual((access['exp'], access['epoch']), (body['accessExpiresAt'], 0))
            self.assertNotIn('offlineUntil', access)
            self.assertEqual(body['epoch'], 0)
            self.assertRegex(claims['jti'], r'^[0-9a-f]{24}$')
            self.assertEqual(client.post('/v1/device/authorize',
                                         headers={'X-Device-Id': device_id, 'X-Device-Secret': 't' * 32}).status_code, 401)
            self.assertEqual(client.post('/v1/device/authorize',
                                         headers={'X-Device-Id': 'bad', 'X-Device-Secret': secret}).status_code, 401)
            self.assertEqual(client.post('/v1/device/authorize').status_code, 401)
            status = client.get('/v1/device/status', headers=headers)
            self.assertEqual(status.json(), {'active': True, 'epoch': 0})
            self.assertEqual(client.get('/v1/device/status', headers={'X-Device-Id': device_id,
                                                                      'X-Device-Secret': 't' * 32}).status_code, 401)
            listed = client.get('/admin/users', headers=self.admin).json()
            user = [u for u in listed['users'] if u['userId'] == user_id][0]
            self.assertEqual(user['login'], 'student-a')
            self.assertEqual(user['role'], 'student')
            self.assertEqual(user['status'], 'active')
            self.assertEqual(user['devices'][0]['deviceId'], device_id)
            self.assertIsNotNone(user['devices'][0]['lastSeenAt'])
            self.assertGreaterEqual(user['devices'][0]['lastSeenAt'], before)
            health = client.get('/health').json()
            self.assertEqual((health['ok'], health['issuer'], health['kid'], health['epoch']),
                             (True, ISSUER, self.key['kid'], 0))
            self.assertEqual(listed['epoch'], 0)

        # teacher role gets the 7 day TTL
        user_id_t, code_t = self.server.provision('teacher', 'teacher')
        enrolled_t = self.server.enroll(code_t, secret='q' * 40).json()
        th = {'X-Device-Id': enrolled_t['deviceId'], 'X-Device-Secret': 'q' * 40}
        with self.server.client() as client:
            before = int(time.time())
            body_t = client.post('/v1/device/authorize', headers=th).json()
            self.assertGreaterEqual(body_t['expiresAt'], before + 7 * 86400)
            self.assertLessEqual(body_t['expiresAt'], int(time.time()) + 7 * 86400)
            verify_license(self.key['public'], body_t['license'], issuer=ISSUER, kid=self.key['kid'],
                           now=int(time.time()), subject=user_id_t, device=enrolled_t['deviceId'], role='teacher')

    def test_revocation_blocks_authorization_and_reports_status(self):
        user_id, code = self.server.provision('student-a', 'student')
        enrolled = self.server.enroll(code).json()
        device_id = enrolled['deviceId']
        headers = {'X-Device-Id': device_id, 'X-Device-Secret': 's' * 32}
        with self.server.client() as client:
            self.assertEqual(client.post('/v1/device/authorize', headers=headers).status_code, 200)
            revoked = client.post('/admin/revoke', json={'targetType': 'device', 'targetId': device_id,
                                                         'reason': 'lost'}, headers=self.admin)
            self.assertEqual(revoked.status_code, 200)
            self.assertEqual(revoked.json(), {'epoch': 1})
            again = client.post('/admin/revoke', json={'targetType': 'device', 'targetId': device_id},
                                headers=self.admin)
            self.assertEqual(again.json(), {'epoch': 1})  # idempotent, no epoch inflation
            denied = client.post('/v1/device/authorize', headers=headers)
            self.assertEqual(denied.status_code, 403)
            self.assertEqual(denied.json(), {'detail': 'device is not active'})
            status = client.get('/v1/device/status', headers=headers)
            self.assertEqual(status.status_code, 200)
            self.assertEqual(status.json(), {'active': False, 'epoch': 1, 'reason': 'device-revoked'})

            listed = client.get('/admin/users', headers=self.admin).json()
            device = [u for u in listed['users'] if u['userId'] == user_id][0]['devices'][0]
            self.assertEqual(device['status'], 'revoked')
            self.assertEqual(device['revokeReason'], 'lost')

            other_id, other_code = self.server.provision('student-b', 'student')
            other = self.server.enroll(other_code).json()
            other_headers = {'X-Device-Id': other['deviceId'], 'X-Device-Secret': 's' * 32}
            disabled = client.post('/admin/revoke', json={'targetType': 'user', 'targetId': other_id},
                                   headers=self.admin)
            self.assertEqual(disabled.json(), {'epoch': 2})
            self.assertEqual(client.post('/v1/device/authorize', headers=other_headers).status_code, 403)
            self.assertEqual(client.get('/v1/device/status', headers=other_headers).json(),
                             {'active': False, 'epoch': 2, 'reason': 'device-revoked'})
            self.assertEqual(client.get('/health').json()['epoch'], 2)
            # enrolling again with the revoked user's code is refused
            self.assertEqual(self.server.enroll(other_code).status_code, 403)

    def test_concurrent_requests_are_serialized_safely(self):
        user_id, code = self.server.provision('student-a', 'student')
        enrolled = self.server.enroll(code).json()
        headers = {'X-Device-Id': enrolled['deviceId'], 'X-Device-Secret': 's' * 32}
        import concurrent.futures

        def call(i):
            with self.server.client() as client:
                if i % 2 == 0:
                    return client.get('/v1/device/status', headers=headers).status_code
                return client.post('/v1/device/authorize', headers=headers).status_code

        with concurrent.futures.ThreadPoolExecutor(max_workers=8) as pool:
            results = list(pool.map(call, range(24)))
        self.assertEqual(results, [200] * 24)


class RemoteAuthorityAgainstCTests(unittest.IsolatedAsyncioTestCase):
    """The real desktop adapter (backend/remote_authority.py) against the C service."""

    async def asyncSetUp(self):
        self.folder = TemporaryDirectory()
        self.addCleanup(self.folder.cleanup)
        self.root = Path(self.folder.name)
        self.server = CServers(self.root)
        self.addCleanup(self.server.stop)
        self.key = self.server.key
        self.store = AccountStore(self.root / 'account.sqlite3')
        self.store.ensure()
        self.authority = RemoteAuthority(issuer=ISSUER, public_key=self.key['public'], url=self.server.url,
                                         root=self.root, timeout=3.0)

    async def test_enroll_binding_and_confirm_license(self):
        user_id, code = self.server.provision('teacher', 'teacher')
        record = self.store.get('teacher')
        claims = self.authority.enroll('teacher', record['salt'], code, label='front-desk')
        self.assertEqual((claims['sub'], claims['role']), (user_id, 'teacher'))
        binding = self.authority.binding_path('teacher').read_text(encoding='utf-8')
        self.assertNotIn('deviceSecret', binding)
        self.assertNotIn(code, binding)
        subject = self.authority.subject('teacher', record['salt'])
        self.assertEqual(subject, f'{ISSUER}/{claims["device"]}/{user_id}')
        offline_until = self.authority.confirm(subject)
        self.assertLessEqual(abs(offline_until - (int(time.time()) + 7 * 86400)), 5)
        self.assertTrue(self.authority.check(subject))
        with self.assertRaises(AuthorityDenied):
            self.authority.subject('student', self.store.get('student')['salt'])
        with self.assertRaises(AuthorityDenied):
            self.authority.subject('teacher', b'\x00' * 16)
        with self.assertRaises(EnrollmentRejected):
            self.authority.enroll('teacher', record['salt'], code)

    async def test_role_mismatch_is_rejected(self):
        user_id, code = self.server.provision('teacher', 'teacher')
        with self.assertRaises(AuthorityDenied):
            self.authority.enroll('student', self.store.get('student')['salt'], code)
        user_id, code = self.server.provision('student-role', 'student')
        with self.assertRaises(AuthorityDenied):
            self.authority.enroll('teacher', self.store.get('teacher')['salt'], code)
        # nothing was persisted for the rejected attempts
        with self.assertRaises(AuthorityDenied):
            self.authority.subject('teacher', self.store.get('teacher')['salt'])

    async def test_revoked_device_is_reported_and_denied(self):
        user_id, code = self.server.provision('student-a', 'student')
        record = self.store.get('student')
        claims = self.authority.enroll('student', record['salt'], code)
        subject = self.authority.subject('student', record['salt'])
        self.assertTrue(self.authority.check(subject))
        self.assertTrue(self.authority.confirm(subject) > int(time.time()))
        revoked = self.server.admin_post('/admin/revoke', {'targetType': 'device', 'targetId': claims['device'],
                                                           'reason': 'returned'})
        self.assertEqual(revoked.json()['epoch'], 1)
        self.assertFalse(self.authority.check(subject))
        with self.assertRaises(AuthorityDenied):
            self.authority.confirm(subject)

    async def test_managed_login_requires_online_authority_and_polls_revocation(self):
        user_id, code = self.server.provision('student-a', 'student')
        record = self.store.get('student')
        claims = self.authority.enroll('student', record['salt'], code)
        old_interval = api_module.AUTHORITY_POLL_SECONDS
        api_module.AUTHORITY_POLL_SECONDS = 0.05
        self.addCleanup(setattr, api_module, 'AUTHORITY_POLL_SECONDS', old_interval)
        api = create_app('sandbox', Vault(self.root / 'secret.dpapi'), httpx.MockTransport(None),
                         self.store, offline_authority=self.authority)
        lifespan = api.router.lifespan_context(api)
        await lifespan.__aenter__()
        self.addAsyncCleanup(lifespan.__aexit__, None, None, None)
        client = httpx.AsyncClient(transport=httpx.ASGITransport(app=api), base_url='http://test',
                                   headers={'X-FinEdu-Session': 'sandbox'})
        self.addAsyncCleanup(client.aclose)

        async def login(mode, name='student', expected=200):
            body = dpapi(name.encode('utf-16-le'), decrypt=False)
            response = await client.post('/auth/login', content=body,
                                         params={'username': name, 'mode': mode, 'replace': 'true'})
            self.assertEqual(response.status_code, expected, response.text)
            if expected == 200:
                client.headers['X-FinEdu-Auth'] = response.json()['token']
            return response.json()

        await login('local', 'teacher', expected=403)
        grant = await login('enable')
        self.assertLessEqual(abs(grant['offlineExpiresAt'] - (int(time.time()) + 30 * 86400)), 5)
        offline = await login('offline')
        self.assertTrue(offline['offline'])
        self.assertEqual((await client.get('/workspace')).status_code, 200)

        revoked = self.server.admin_post('/admin/revoke', {'targetType': 'device', 'targetId': claims['device'],
                                                           'reason': 'admin'})
        self.assertEqual(revoked.status_code, 200)
        deadline = time.time() + 5
        while time.time() < deadline:
            if (await client.get('/workspace')).status_code == 401:
                break
            await __import__('asyncio').sleep(0.05)
        self.assertEqual((await client.get('/workspace')).status_code, 401)
        await login('offline', expected=403)
        await login('local', expected=403)


class DatabaseInteropTests(unittest.TestCase):
    def setUp(self):
        self.folder = TemporaryDirectory()
        self.addCleanup(self.folder.cleanup)
        self.root = Path(self.folder.name)

    def test_database_created_by_c_is_readable_by_python_store(self):
        key = make_key(self.root)
        server = CServers(self.root, key=key)
        try:
            user_id, code = server.provision('teacher', 'teacher')
            enrolled = server.enroll(code).json()
            server.admin_post('/admin/revoke', {'targetType': 'device', 'targetId': enrolled['deviceId'],
                                                'reason': 'lost'})
        finally:
            server.stop()
        store = AuthorityStore(server.db)
        users = store.list_users(int(time.time()))
        self.assertEqual(len(users), 1)
        self.assertEqual(users[0]['userId'], user_id)
        self.assertEqual(users[0]['login'], 'teacher')
        self.assertEqual(users[0]['devices'][0]['deviceId'], enrolled['deviceId'])
        self.assertEqual(users[0]['devices'][0]['status'], 'revoked')
        self.assertEqual(users[0]['devices'][0]['revokeReason'], 'lost')
        self.assertEqual(store.epoch(), 1)
        self.assertTrue(store.identify(enrolled['deviceId'], 's' * 32)['active'] is False)

    def test_database_created_by_python_is_served_by_c(self):
        key = make_key(self.root)
        db_path = self.root / 'shared.sqlite3'
        store = AuthorityStore(db_path)
        now = int(time.time())
        user = store.create_user('teacher', 'teacher', now)
        code = store.create_enrollment(user['userId'], 900, now)['code']
        enrolled = store.enroll(code, 's' * 32, 'lab', now)
        server = CServers(self.root, key=key, db_name='shared.sqlite3')
        try:
            with server.client() as client:
                health = client.get('/health').json()
                self.assertEqual((health['issuer'], health['kid'], health['epoch']),
                                 (ISSUER, key['kid'], 0))
                response = client.post('/v1/device/authorize',
                                       headers={'X-Device-Id': enrolled['deviceId'], 'X-Device-Secret': 's' * 32})
                self.assertEqual(response.status_code, 200, response.text)
                claims = verify_license(key['public'], response.json()['license'], issuer=ISSUER,
                                        kid=key['kid'], now=int(time.time()), subject=user['userId'],
                                        device=enrolled['deviceId'], role='teacher')
                self.assertEqual(claims['role'], 'teacher')
                listed = client.get('/admin/users', headers={'X-Authority-Admin': ADMIN}).json()
                self.assertEqual(listed['users'][0]['userId'], user['userId'])
        finally:
            server.stop()

    def test_same_enrollment_code_cannot_be_claimed_by_both_implementations(self):
        key = make_key(self.root)
        db_path = self.root / 'shared.sqlite3'
        store = AuthorityStore(db_path)
        now = int(time.time())
        user = store.create_user('student', 'student', now)
        code = store.create_enrollment(user['userId'], 900, now)['code']
        # Python implementation claims the code first
        enrolled_py = store.enroll(code, 'p' * 32, 'py', now)
        server = CServers(self.root, key=key, db_name='shared.sqlite3')
        try:
            self.assertEqual(server.enroll(code, secret='c' * 32).status_code, 403)
            # the Python-claimed device still authorizes through the C server
            with server.client() as client:
                response = client.post('/v1/device/authorize',
                                       headers={'X-Device-Id': enrolled_py['deviceId'], 'X-Device-Secret': 'p' * 32})
                self.assertEqual(response.status_code, 200)
        finally:
            server.stop()


if __name__ == '__main__':
    unittest.main()
