"""Desktop loopback -> signed, managed sharing -> real C server. Only synthetic data."""
import hashlib
import json
import os
import secrets
import subprocess
import sys
import tempfile
import time
import unittest
from contextlib import contextmanager
from pathlib import Path

import httpx

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO))
sys.path.insert(0, str(REPO / 'tests'))

from test_unified_server import UnifiedServer, ISSUER
from authority_py.tokens import b64url_encode, valid_authority_url
from backend.accounts import AccountStore
from backend.remote_authority import RemoteAuthority
from backend.remote_sharing import SharingSession
from backend.remote_authority import Access
from backend.offline import AuthorityUnavailable
from backend.vault import dpapi


class BridgeContractTests(unittest.IsolatedAsyncioTestCase):
    def test_policy_destinations(self):
        self.assertTrue(valid_authority_url('https://school.example.edu/fin'))
        self.assertTrue(valid_authority_url('http://127.0.0.1:8787'))
        for url in ('http://localhost.example.edu', 'http://127.0.0.1:80@example.edu',
                    'http://school.example.edu', 'https://host/?token=test', 'https://'):
            self.assertFalse(valid_authority_url(url))

    async def test_no_redirects_or_ambient_headers(self):
        seen = []

        def handler(req):
            seen.append(req.url.host)
            self.assertEqual(req.headers['authorization'], 'Bearer test-access')
            for key in ('cookie', 'x-finedu-session', 'x-finedu-auth', 'x-device-secret', 'x-authority-admin'):
                self.assertNotIn(key, req.headers)
            return httpx.Response(307, headers={'Location': 'https://other.example.edu/'})

        authority = RemoteAuthority(issuer=ISSUER, public_key=bytes(32), url='https://school.example.edu',
                                    root=Path('.'), unified=True)
        session = SharingSession(authority)
        session.subject = 'test'
        session.access = Access('test-access', int(time.time()) + 600)
        async with httpx.AsyncClient(transport=httpx.MockTransport(handler), follow_redirects=True,
                                     headers={'X-FinEdu-Auth': 'local'}, cookies={'a': 'b'}) as c:
            with self.assertRaises(AuthorityUnavailable):
                await session.send(c, 'GET', 'resources')
        self.assertEqual(seen, ['school.example.edu'])


class UnifiedBridgeTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.local = self.root / 'FinEduApp'
        self.store = AccountStore(self.local / 'account.sqlite3')
        self.store.ensure()
        self.server = UnifiedServer(self.root, admin=secrets.token_hex(24))
        self.addCleanup(self.server.stop)
        self.policy = self.root / 'deployment.token'
        self.env = {k: v for k, v in os.environ.items() if not k.startswith('FINEDU_')}
        self.env.update(LOCALAPPDATA=str(self.root), FINEDU_MANAGED_POLICY=str(self.policy),
                        FINEDU_MANAGED_TRUST_KEY=b64url_encode(self.server.key['public']),
                        FINEDU_REQUIRE_MANAGED='1')
        subprocess.run([sys.executable, '-B', '-m', 'authority-py', 'policy', '--key',
                        str(self.server.key['path']), '--url', self.server.url, '--out', str(self.policy)],
                       env=self.env, cwd=REPO, check=True, stdout=subprocess.DEVNULL, timeout=10)
        self.authority = RemoteAuthority(issuer=ISSUER, url=self.server.url,
                                         public_key=self.server.key['public'], root=self.local)
        self.teacher = self.bind('teacher', 'teacher')

    def bind(self, name, role, org='alpha'):
        user = self.server.create_user(name, role, org)
        with self.server.client(self.server.admin_headers()) as c:
            code = c.post('/admin/enrollments', json={'userId': user['userId']}).json()['code']
        return self.authority.enroll(name, self.store.get(name)['salt'], code)

    @contextmanager
    def desktop(self):
        with subprocess.Popen([sys.executable, '-B', '-m', 'backend'], cwd=REPO, env=self.env,
                              stdin=subprocess.PIPE, stdout=subprocess.PIPE) as proc:
            try:
                hello = json.loads(proc.stdout.readline())
                with httpx.Client(base_url=f'http://127.0.0.1:{hello["port"]}', trust_env=False,
                                  headers={'X-FinEdu-Session': hello['session']}, timeout=15) as client:
                    yield client
            finally:
                proc.stdin.close()
                try:
                    proc.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    proc.terminate()

    def login(self, client, name='teacher', mode='local'):
        r = client.post('/auth/login', params=dict(username=name, mode=mode, replace='true'),
                        content=dpapi(name.encode('utf-16-le'), decrypt=False))
        self.assertEqual(r.status_code, 200)
        body = r.json()
        self.assertNotIn('accessToken', body)
        self.assertNotIn('license', body)
        self.assertEqual(body.get('remoteSharing', False), mode != 'offline')
        client.headers['X-FinEdu-Auth'] = body['token']

    def ticket(self, c):
        r = c.post('/sharing/v1/uploads', json=dict(kind='document', title='sample', description='',
                   fileName='note.txt', size=3, sha256=hashlib.sha256(b'abc').hexdigest()))
        self.assertEqual(r.status_code, 201)
        path = '/sharing/v1/uploads/' + r.json()['uploadId']
        self.assertEqual(c.post(path + '/parts/0', content=b'abc',
                                headers={'Content-Type': 'application/octet-stream'}).status_code, 204)
        return path + '/complete'

    def test_managed_isolation_offline_and_outage(self):
        self.bind('student', 'student', 'beta')
        route = '/sharing/v1/resources'
        with self.desktop() as c:
            self.login(c, mode='enable')
            self.assertEqual(c.post(self.ticket(c)).status_code, 204)
            item = c.get(route).json()['items'][0]
            resource = f'{route}/{item["id"]}/content'
            self.assertEqual(c.get(resource).content, b'abc')
            self.assertFalse(list((self.local / 'sharing' / 'resources').glob('*.bin')))
            pending = self.ticket(c)
            self.login(c, 'student')
            self.assertEqual(c.get(route).json()['items'], [])
            self.assertEqual(c.get(resource).status_code, 404)
            self.assertEqual(c.post(pending).status_code, 404)
            self.server.stop()
            self.assertEqual(c.get(route).status_code, 503)
            self.assertTrue(c.get('/auth/state').json()['authenticated'])
            self.login(c, mode='offline')
            self.assertEqual(c.get(route).json()['items'], [])
            self.assertEqual(c.get(resource).status_code, 404)
            self.assertEqual(c.post('/sharing/v1/uploads', json={}).status_code, 403)

    def test_expiry_restart_and_revoke(self):
        self.server.stop()
        self.server.extra_args = ['--access-ttl', '4']
        self.server.start()
        with self.desktop() as c:
            self.login(c, mode='enable')
            pending = self.ticket(c)
            time.sleep(4.1)
            expired = c.post(pending)
            self.assertEqual(expired.status_code, 409)
            self.assertEqual(expired.headers.get('X-FinEdu-Restart-Upload'), '1')
            self.assertEqual(c.post(self.ticket(c)).status_code, 204)
            self.assertEqual(len(c.get('/sharing/v1/resources').json()['items']), 1)
            with self.server.client(self.server.admin_headers()) as admin:
                self.assertEqual(admin.post('/admin/revoke', json={
                    'targetType': 'device', 'targetId': self.teacher['device']}).status_code, 200)
            self.assertEqual(c.get('/sharing/v1/resources').status_code, 401)
            self.assertFalse(c.get('/auth/state').json()['authenticated'])
            self.assertFalse(list((self.local / 'offline' / 'managed').glob('*.dpapi')))

    def test_desktop_http_client(self):
        """Opt in with a prebuilt .NET client to exercise the exact desktop code."""
        if os.environ.get('FINEDU_TEST_DESKTOP_BRIDGE') != '1':
            self.skipTest('set FINEDU_TEST_DESKTOP_BRIDGE=1 after building SharingInterop')
        from sharing_interop import CLIENT
        name = 'interop_学生'
        password = secrets.token_urlsafe(24)
        self.store.register(name, 'interop@example.org', password.encode())
        self.bind(name, 'student')
        profile = hashlib.sha256(self.store.get(name)['salt']).hexdigest()[:32]
        for phase in ('publish', 'restart'):
            with self.desktop() as c:
                subprocess.run(['dotnet', str(CLIENT), str(c.base_url.port), phase], cwd=REPO,
                               env=self.env, input=f'{c.headers["X-FinEdu-Session"]}\n{password}\n{profile}\n'.encode(),
                               timeout=120, check=True)
            self.assertFalse(list((self.local / 'sharing' / 'resources').glob('*.bin')))
            files = list((self.server.root / 'sharing' / 'resources').glob('*.bin'))
            self.assertEqual(len(files), 21 if phase == 'publish' else 20)
            if phase == 'publish':
                self.server.stop()
                self.server.start()


if __name__ == '__main__':
    unittest.main()
