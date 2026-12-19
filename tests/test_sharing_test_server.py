"""Acceptance tests for the standalone sharing test server.

They start tests/sharing_test_server.py as a real process against a sandbox
account database and storage directory, then exercise the six /sharing/v1
routes, the login boundary and persistence across a restart. No network, no
real key, no user data.
"""
import hashlib
import os
import shutil
import socket
import subprocess
import sys
import tempfile
import time
import unittest
from pathlib import Path

import httpx

REPO = Path(__file__).resolve().parents[1]
if str(REPO) not in sys.path:
    sys.path.insert(0, str(REPO))

from backend.accounts import AccountStore  # noqa: E402
from backend.vault import dpapi  # noqa: E402

SERVER = REPO / 'tests' / 'sharing_test_server.py'
SESSION = 'unit-test-session-token'
PASSWORD_A = 'pw-student-a'
PASSWORD_B = 'pw-student-b'


def free_port() -> int:
    with socket.socket() as probe:
        probe.bind(('127.0.0.1', 0))
        return probe.getsockname()[1]


def envelope(password: str) -> bytes:
    """Wrap a password exactly like the desktop client does (UTF-16LE + DPAPI)."""
    return dpapi(password.encode('utf-16-le'), decrypt=False)


class SharingTestServerTests(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp(prefix='finedu-test-server-'))
        self.accounts = self.tmp / 'account.sqlite3'
        store = AccountStore(self.accounts)
        store.ensure()
        store.register('student_a', 'a@example.org', PASSWORD_A.encode('utf-8'))
        store.register('student_b', 'b@example.org', PASSWORD_B.encode('utf-8'))
        self.root = self.tmp / 'server'
        self.port = free_port()
        self.base = f'http://127.0.0.1:{self.port}'
        self.proc = None

    def tearDown(self):
        self.stop()
        shutil.rmtree(self.tmp, ignore_errors=True)

    # -- process helpers ---------------------------------------------------

    def start(self):
        env = dict(os.environ)
        env['FINEDU_TEST_SERVER_PORT'] = str(self.port)
        env['FINEDU_TEST_SERVER_ACCOUNTS'] = str(self.accounts)
        env['FINEDU_TEST_SERVER_ROOT'] = str(self.root)
        env['FINEDU_TEST_SERVER_SESSION'] = SESSION
        env.pop('FINEDU_DEEPSEEK_KEY', None)
        # The startup banner contains the session; do not persist or echo it on failure.
        self.proc = subprocess.Popen([sys.executable, str(SERVER)], cwd=str(REPO), env=env,
                                     stdout=subprocess.DEVNULL)
        deadline = time.time() + 40
        while time.time() < deadline:
            if self.proc.poll() is not None:
                raise AssertionError(f'server exited early ({self.proc.returncode})')
            try:
                response = httpx.get(self.base + '/auth/state',
                                     headers={'X-FinEdu-Session': SESSION}, timeout=2)
                if response.status_code == 200:
                    return
            except httpx.HTTPError:
                pass
            time.sleep(0.2)
        raise AssertionError('server did not become ready')

    def stop(self):
        if self.proc is None:
            return
        if self.proc.poll() is None:
            self.proc.terminate()
            try:
                self.proc.wait(timeout=10)
            except subprocess.TimeoutExpired:
                self.proc.kill()
                self.proc.wait(timeout=10)
        self.proc = None

    # -- request helpers ---------------------------------------------------

    def client(self, token=None, session=SESSION):
        headers = {'X-FinEdu-Session': session}
        if token:
            headers['X-FinEdu-Auth'] = token
        return httpx.Client(base_url=self.base, headers=headers, timeout=30)

    def login(self, username, password):
        with self.client() as client:
            response = client.post(f'/auth/login?username={username}', content=envelope(password))
        self.assertEqual(response.status_code, 200, response.text)
        return response.json()['token']

    def publish(self, token, title, *, name='note.txt', body=b'hello sharing', description=''):
        meta = {'kind': 'skill' if name.endswith('.md') else 'document',
                'title': title, 'description': description, 'fileName': name,
                'size': len(body), 'sha256': hashlib.sha256(body).hexdigest()}
        with self.client(token) as client:
            created = client.post('/sharing/v1/uploads', json=meta)
            self.assertEqual(created.status_code, 201, created.text)
            upload_id = created.json()['uploadId']
            part = client.post(f'/sharing/v1/uploads/{upload_id}/parts/0', content=body,
                               headers={'Content-Type': 'application/octet-stream'})
            self.assertEqual(part.status_code, 204, part.text)
            done = client.post(f'/sharing/v1/uploads/{upload_id}/complete', content=b'')
            self.assertEqual(done.status_code, 204, done.text)
        with self.client(token) as client:
            listing = client.get('/sharing/v1/resources', params={'limit': 20, 'mine': 'true'})
        self.assertEqual(listing.status_code, 200, listing.text)
        items = [item for item in listing.json()['items'] if item['title'] == title]
        self.assertEqual(len(items), 1, listing.text)
        return items[0]

    # -- tests -------------------------------------------------------------

    def test_desktop_login_contract(self):
        original = self.accounts.read_bytes()
        store = AccountStore(self.accounts)
        self.start()
        with self.client() as client:
            path = '/auth/login?username=student_a'
            self.assertEqual(client.post(path, content=b'x' * 4097).status_code, 413)
            self.assertEqual(client.post(path, content=b'not-a-dpapi-envelope').status_code, 400)
            for username, password in [('teacher', 'teacher'), ('student', 'student'),
                                       ('student_a', PASSWORD_A), ('student_b', PASSWORD_B)]:
                response = client.post('/auth/login', params={'username': username},
                                       content=envelope(password))
                self.assertEqual(response.status_code, 200)
                login = response.json()
                self.assertEqual(login['username'], username)
                self.assertTrue(login['token'])
                expected = None if username in ('teacher', 'student') else (
                    hashlib.sha256(store.get(username)['salt']).hexdigest()[:32])
                self.assertEqual(login['profile'], expected)
        self.assertEqual(self.accounts.read_bytes(), original)

    def test_six_routes_and_ownership(self):
        self.start()
        owner = self.login('student_a', PASSWORD_A)
        other = self.login('student_b', PASSWORD_B)
        body = b'shared classroom note'
        resource = self.publish(owner, '课堂笔记', name='note.txt', body=body, description='第一版')
        self.assertEqual(resource['author'], 'student_a')
        self.assertEqual(resource['role'], 'student')
        self.assertTrue(resource['mine'])
        self.assertEqual(resource['sha256'], hashlib.sha256(body).hexdigest())

        with self.client(other) as client:
            listing = client.get('/sharing/v1/resources', params={'limit': 20})
            self.assertEqual(listing.status_code, 200, listing.text)
            seen = listing.json()['items']
            self.assertEqual(len(seen), 1)
            self.assertFalse(seen[0]['mine'])
            download = client.get(f"/sharing/v1/resources/{resource['id']}/content")
            self.assertEqual(download.status_code, 200, download.text)
            self.assertEqual(download.content, body)
            forbidden = client.delete(f"/sharing/v1/resources/{resource['id']}")
            self.assertEqual(forbidden.status_code, 403, forbidden.text)

        with self.client(owner) as client:
            withdrawn = client.delete(f"/sharing/v1/resources/{resource['id']}")
            self.assertEqual(withdrawn.status_code, 204, withdrawn.text)
            listing = client.get('/sharing/v1/resources', params={'limit': 20})
            self.assertEqual(listing.json(), {'items': [], 'nextCursor': None})
            missing = client.get(f"/sharing/v1/resources/{resource['id']}/content")
            self.assertEqual(missing.status_code, 404, missing.text)

    def test_login_and_session_boundaries(self):
        self.start()
        with httpx.Client(base_url=self.base, timeout=30) as anonymous:
            self.assertEqual(anonymous.get('/sharing/v1/resources').status_code, 403)
        with self.client(session='wrong-session') as client:
            self.assertEqual(client.get('/sharing/v1/resources').status_code, 403)
        with self.client() as client:
            self.assertEqual(client.get('/sharing/v1/resources').status_code, 401)
            wrong = client.post('/auth/login?username=student_a', content=envelope('not-the-password'))
            self.assertEqual(wrong.status_code, 401, wrong.text)
            unknown = client.post('/auth/login?username=nobody', content=envelope(PASSWORD_A))
            self.assertEqual(unknown.status_code, 401, unknown.text)
        token = self.login('student_a', PASSWORD_A)
        with self.client(token) as client:
            self.assertEqual(client.get('/sharing/v1/resources').status_code, 200)
            logged_out = client.delete('/auth/logout')
            self.assertEqual(logged_out.status_code, 200, logged_out.text)
        with self.client(token) as client:
            self.assertEqual(client.get('/sharing/v1/resources').status_code, 401)

    def test_filters_and_pagination(self):
        self.start()
        token = self.login('student_a', PASSWORD_A)
        self.publish(token, '函数练习一', name='one.txt')
        self.publish(token, '函数练习二', name='two.txt')
        self.publish(token, '课堂技能', name='skill.md', body=b'# skill')

        with self.client(token) as client:
            page = client.get('/sharing/v1/resources', params={'limit': 2})
            self.assertEqual(page.status_code, 200, page.text)
            payload = page.json()
            self.assertEqual(len(payload['items']), 2)
            self.assertIsNotNone(payload['nextCursor'])

            rest = client.get('/sharing/v1/resources',
                              params={'limit': 2, 'cursor': payload['nextCursor']})
            self.assertEqual(rest.status_code, 200, rest.text)
            self.assertEqual(len(rest.json()['items']), 1)
            self.assertIsNone(rest.json()['nextCursor'])

            reused = client.get('/sharing/v1/resources',
                                params={'limit': 2, 'cursor': payload['nextCursor'], 'q': '函数'})
            self.assertEqual(reused.status_code, 422, reused.text)

            search = client.get('/sharing/v1/resources', params={'limit': 20, 'q': '函数'})
            self.assertEqual(len(search.json()['items']), 2)
            skills = client.get('/sharing/v1/resources', params={'limit': 20, 'kind': 'skill'})
            self.assertEqual([item['title'] for item in skills.json()['items']], ['课堂技能'])
            other = self.login('student_b', PASSWORD_B)
        with self.client(other) as client:
            mine = client.get('/sharing/v1/resources', params={'limit': 20, 'mine': 'true'})
            self.assertEqual(mine.json(), {'items': [], 'nextCursor': None})

    def test_resources_survive_restart(self):
        self.start()
        token = self.login('student_a', PASSWORD_A)
        body = b'persisted note'
        resource = self.publish(token, '重启保留', name='keep.txt', body=body)
        self.stop()

        self.start()
        token = self.login('student_a', PASSWORD_A)
        with self.client(token) as client:
            listing = client.get('/sharing/v1/resources', params={'limit': 20})
            self.assertEqual(listing.status_code, 200, listing.text)
            titles = [item['title'] for item in listing.json()['items']]
            self.assertIn('重启保留', titles)
            download = client.get(f"/sharing/v1/resources/{resource['id']}/content")
            self.assertEqual(download.status_code, 200, download.text)
            self.assertEqual(download.content, body)
