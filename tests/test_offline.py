"""Offline login, storage, expiration and account boundaries. No remote requests."""
import hashlib
import asyncio
import os
import time
import tempfile
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

import httpx

from backend.accounts import AccountStore
from backend.api import create_app
from backend.offline import DAY, AuthorityDenied, AuthorityUnavailable, OfflineAuthority, OfflineGrants
from backend.vault import Vault, dpapi


class OfflineTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        self.store = AccountStore(self.root / 'account.sqlite3')
        self.grants = OfflineGrants(self.root)
        clock = patch('backend.offline.time')
        self.clock = clock.start()
        self.addCleanup(clock.stop)
        self.now = 1800000000
        self.clock.time.return_value = self.now
        self.clock.monotonic.return_value = 100
        self.client = None
        await self.start()

    async def start(self, authority=None):
        if self.client:
            await self.client.aclose()
            await self.lifespan.__aexit__(None, None, None)
        api = create_app('sandbox', Vault(self.root / 'secret.dpapi'), httpx.MockTransport(None),
                         self.store, offline_authority=authority)
        self.lifespan = api.router.lifespan_context(api)
        await self.lifespan.__aenter__()
        self.client = httpx.AsyncClient(transport=httpx.ASGITransport(app=api), base_url='http://test',
                                        headers={'X-FinEdu-Session': 'sandbox'})

    async def asyncTearDown(self):
        await self.client.aclose()
        await self.lifespan.__aexit__(None, None, None)

    async def login(self, mode, name='student', password=None, expected=200):
        body = dpapi((password or name).encode('utf-16-le'), decrypt=False)
        response = await self.client.post('/auth/login', content=body,
                                          params={'username': name, 'mode': mode, 'replace': 'true'})
        self.assertEqual(response.status_code, expected)
        if expected == 200:
            self.client.headers['X-FinEdu-Auth'] = response.json()['token']
        return response.json()

    async def test_local_engine_selection(self):
        await self.login('enable')
        await self.login('offline')
        for value in ('other', '../worker.exe', ''):
            response = await self.client.post('/local/jobs', json={'prompt': 'hello', 'backend': value})
            self.assertIn(response.status_code, (400, 422))
        with patch('backend.local_ai.LocalAI.check'), patch('backend.local_ai.Path.is_file', return_value=False):
            response = await self.client.post('/local/jobs', json={'prompt': 'hello', 'backend': 'cuda'})
            self.assertEqual(response.status_code, 202)
            await asyncio.sleep(0)
            job = (await self.client.get('/local/jobs/' + response.json()['id'])).json()
            self.assertEqual(job['state'], 'failed')
            self.assertIn('CUDA', job['error'])

    @unittest.skipUnless(os.getenv('FINEDU_TEST_LOCAL_AI') == '1', 'requires bundled GGUF')
    async def test_local_ai(self):
        await self.login('enable')
        self.assertNotEqual((await self.client.get('/local/models')).status_code, 200)
        grant = await self.login('offline')
        self.assertEqual((await self.client.get('/local/models')).status_code, 200)
        self.assertEqual((await self.client.post('/jobs', json={})).status_code, 403)
        history = []
        for question in ('只写答案：求 x² 的导数。', '将上面得到的导数在 x=3 处求值，只写数字。'):
            start = time.perf_counter()
            engine = os.getenv('FINEDU_TEST_ENGINE', 'auto')
            res = await self.client.post('/local/jobs', json=dict(
                prompt=question, history=history, backend=engine, enable_tools=False))
            self.assertEqual(res.status_code, 202, res.text)
            path = '/local/jobs/' + res.json()['id']
            async with asyncio.timeout(40):
                while True:
                    await asyncio.sleep(.05)
                    job = (await self.client.get(path)).json()
                    if job['state'] != 'running':
                        break
            print(f'{time.perf_counter()-start:.2f}s', job['localProfile'], ascii(job['answer'][:120]))
            self.assertEqual(job['state'], 'completed', job['error'])
            if engine != 'auto':
                self.assertEqual(job['localProfile']['backend'], engine)
            if os.getenv('FINEDU_REQUIRE_GPU') == '1':
                self.assertGreater(job['localProfile']['gpuLayers'], 0)
            self.assertEqual(job['localProfile']['cachedTokens'] > 0, bool(history))
            history += [dict(role='user', content=question), dict(role='assistant', content=job['answer'])]
        self.clock.time.return_value = grant['offlineExpiresAt']
        self.assertEqual((await self.client.get(path)).status_code, 401)

    async def test_expiry_restart_and_no_sliding_renewal(self):
        await self.login('local')
        await self.login('offline', expected=403)
        expiry = self.now + 30 * DAY
        self.assertEqual((await self.login('enable'))['offlineExpiresAt'], expiry)
        await self.start()
        self.clock.time.return_value = expiry - 1
        grant = await self.login('offline')
        self.assertTrue(grant['offline'])
        self.assertEqual(grant['offlineExpiresAt'], expiry)
        self.assertEqual((await self.client.get('/workspace')).status_code, 200)
        self.clock.time.return_value = expiry
        self.assertEqual((await self.client.get('/workspace')).status_code, 401)
        self.clock.time.return_value = expiry - 1
        self.assertFalse((await self.client.get('/auth/state')).json()['authenticated'])
        await self.start()
        await self.login('offline', expected=403)
        await self.start()
        self.clock.time.return_value = self.now
        await self.login('offline', expected=403)

    async def test_teacher_lease_monotonic_and_rollback(self):
        self.assertEqual((await self.login('enable', 'teacher'))['offlineExpiresAt'], self.now + 30 * DAY)
        await self.login('offline', 'teacher')
        self.assertEqual((await self.client.get('/workspace')).status_code, 403)
        self.clock.monotonic.return_value += 30 * DAY
        self.assertEqual((await self.client.get('/status')).status_code, 401)
        self.clock.time.return_value -= 300
        await self.login('offline', 'teacher', expected=403)

    async def test_managed_requires_confirmation_and_rejects_revoked_device(self):
        await self.login('enable')  # Local demo grants never count as server authorization.
        authority = Mock(spec=OfflineAuthority)
        authority.subject.return_value = 'issuer/device-1/account-1'
        authority.confirm.return_value = self.now + 3600
        await self.start(authority)
        await self.login('offline', expected=403)
        grant = await self.login('enable')
        self.assertEqual(grant['offlineExpiresAt'], self.now + 3600)
        authority.confirm.side_effect = AuthorityUnavailable()
        await self.login('local', expected=503)
        await self.login('enable', expected=503)
        await self.start(authority)
        authority.subject.return_value = 'issuer/device-2/account-1'
        await self.login('offline', expected=403)
        authority.subject.return_value = 'issuer/device-1/account-1'
        self.assertEqual((await self.login('offline'))['offlineExpiresAt'], self.now + 3600)
        authority.confirm.side_effect = AuthorityDenied()
        await self.login('local', expected=403)
        self.assertEqual((await self.client.get('/workspace')).status_code, 401)
        await self.login('offline', expected=403)

    async def test_auto_login_probes_server_and_falls_back_to_offline(self):
        # No remote service configured: automatic login uses the ordinary local account.
        online = await self.login('auto')
        self.assertFalse(online.get('offline', False))
        self.assertEqual(online['offlineExpiresAt'], self.now + 30 * DAY)
        self.assertEqual((await self.client.get('/workspace')).status_code, 200)

        # Managed service reachable: auto login goes online and refreshes the offline grant.
        authority = Mock()
        authority.subject.return_value = 'issuer/device-1/account-1'
        authority.confirm.return_value = self.now + 3600
        authority.reachable.return_value = True
        await self.start(authority)
        grant = await self.login('auto')
        self.assertFalse(grant.get('offline', False))
        self.assertEqual(grant['offlineExpiresAt'], self.now + 3600)

        # No response from the service: automatic login switches to the saved offline grant.
        authority.reachable.return_value = False
        authority.confirm.side_effect = AssertionError('offline login must not call the server')
        offline = await self.login('auto')
        self.assertTrue(offline['offline'])
        self.assertEqual(offline['offlineExpiresAt'], self.now + 3600)
        self.assertEqual((await self.client.get('/workspace')).status_code, 200)

        # Without a valid local grant the automatic offline switch is refused clearly.
        authority.confirm.side_effect = None
        authority.reachable.return_value = True
        await self.login('revoke')
        authority.reachable.return_value = False
        # The exact error is checked explicitly below.
        body = dpapi('student'.encode('utf-16-le'), decrypt=False)
        denied = await self.client.post('/auth/login', content=body,
                                        params={'username': 'student', 'mode': 'auto', 'replace': 'true'})
        self.assertEqual(denied.status_code, 403)
        self.assertIn('服务端未响应', denied.json()['detail'])

    async def test_auto_login_falls_back_when_confirm_connection_drops(self):
        authority = Mock()
        authority.subject.return_value = 'issuer/device-1/account-1'
        authority.confirm.return_value = self.now + 3600
        authority.reachable.return_value = True
        await self.start(authority)
        await self.login('auto')
        authority.confirm.side_effect = AuthorityUnavailable()
        offline = await self.login('auto')
        self.assertTrue(offline['offline'])
        self.assertEqual(offline['offlineExpiresAt'], self.now + 3600)
        self.assertEqual((await self.client.get('/workspace')).status_code, 200)

    async def test_auto_login_does_not_fall_back_on_explicit_denial(self):
        authority = Mock()
        authority.subject.return_value = 'issuer/device-1/account-1'
        authority.confirm.return_value = self.now + 3600
        authority.reachable.return_value = True
        await self.start(authority)
        await self.login('auto')
        authority.confirm.side_effect = AuthorityDenied()
        await self.login('auto', expected=403)
        authority.reachable.return_value = False
        await self.login('auto', expected=403)

    async def test_revocation_wrong_password_and_replaced_session(self):
        previous = (await self.login('enable'))['token']
        await self.login('offline', password='wrong', expected=401)
        self.assertEqual((await self.client.get('/status')).status_code, 200)
        token = (await self.login('offline'))['token']
        response = await self.client.get('/status', headers={'X-FinEdu-Auth': previous})
        self.assertEqual(response.status_code, 401)
        await self.login('revoke')
        response = await self.client.get('/workspace', headers={'X-FinEdu-Auth': token})
        self.assertEqual(response.status_code, 401)
        await self.login('offline', expected=403)
        await self.login('enable')
        await self.login('offline')
        self.assertEqual((await self.client.delete('/auth/logout')).status_code, 200)
        self.assertEqual((await self.client.get('/workspace')).status_code, 401)

    async def test_isolated_registered_profiles_and_no_key_resolution(self):
        for i, name in enumerate(('学生甲', '学生乙')):
            self.store.register(name, f'a{i}@example.org', name.encode())
            grant = await self.login('enable', name)
            path = self.root / 'profiles' / grant['profile'] / 'workspaces' / 'student' / 'study-coach'
            path.mkdir(parents=True, exist_ok=True)
            (path / 'profile.md').write_text(f'档案{i}', encoding='utf-8')
        with patch.object(self.store, 'get_credential', side_effect=AssertionError('key access')):
            for i, name in enumerate(('学生甲', '学生乙')):
                await self.login('offline', name)
                self.assertEqual((await self.client.get('/study/archive')).json()['profile'], f'档案{i}')
                self.assertEqual((await self.client.get('/auth/state')).json()['accounts'], [name])
                for method, path in [('GET', '/models'), ('POST', '/jobs'), ('GET', '/jobs/abc'),
                                     ('POST', '/auth/register'),
                                     ('DELETE', '/workspace/memories/abc'), ('PUT', '/key'),
                                     ('POST', '/key/test'), ('POST', '/sharing/v1/uploads')]:
                    self.assertEqual((await self.client.request(method, path)).status_code, 403, path)

    async def test_corrupt_swapped_and_unwritable_grants(self):
        await self.login('enable')
        sealed = self.grants.path('student').read_bytes()
        self.assertNotIn(b'student', sealed)
        self.grants.path('teacher').write_bytes(sealed)
        await self.login('offline', 'teacher', expected=403)
        self.grants.path('student').write_bytes(b'broken')
        await self.login('offline', expected=403)
        with patch('backend.offline.os.replace', side_effect=PermissionError()):
            await self.login('enable', expected=503)
        self.assertEqual(self.grants.path('student').read_bytes(), b'broken')

    async def test_read_only_my_resources_even_if_id_known(self):
        ids = {}
        for name in ('teacher', 'student'):
            await self.login('enable', name)
            data = name.encode()
            meta = dict(kind='document', title=name, description='', fileName='note.txt',
                        size=len(data), sha256=hashlib.sha256(data).hexdigest())
            created = await self.client.post('/sharing/v1/uploads', json=meta)
            path = '/sharing/v1/uploads/' + created.json()['uploadId']
            await self.client.post(path + '/parts/0', content=data, headers={'Content-Type': 'application/octet-stream'})
            self.assertEqual((await self.client.post(path + '/complete')).status_code, 204)
            ids[name] = (await self.client.get('/sharing/v1/resources?mine=true')).json()['items'][0]['id']
        await self.login('offline')
        base = '/sharing/v1/resources'
        items = (await self.client.get(base + '?mine=false')).json()['items']
        self.assertEqual([item['id'] for item in items], [ids['student']])
        own = base + '/' + ids['student']
        self.assertEqual((await self.client.get(own + '/content')).content, b'student')
        self.assertEqual((await self.client.get(base + '/' + ids['teacher'] + '/content')).status_code, 404)
        self.assertEqual((await self.client.delete(own)).status_code, 403)
