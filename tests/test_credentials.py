"""DeepSeek key management: database storage, resolution order, masking and management routes."""
import asyncio
import base64
import hashlib
import logging
import os
import sqlite3
import tempfile
import unittest
from contextlib import closing, contextmanager
from datetime import datetime
from pathlib import Path
from unittest import mock

import httpx

from backend.accounts import AccountStore, derive_secret_entropy
from backend.api import SECRET_ENV, create_app
from backend.vault import Vault, dpapi

SESSION = {'X-FinEdu-Session': 'test-session'}
KEY_A = 'sk-test-alpha-1234567890'
KEY_B = 'sk-test-bravo-0987654321'
KEY_C = 'sk-test-charlie-abcdefgh'
INVALID_KEY = '密钥格式不正确，请检查后重试。'
BUSY_MESSAGE = '有任务正在生成，请等待结束后再更换密钥。'
ACCOUNT_UNAVAILABLE = '账户数据不可用，请检查本地账户数据库。'
MASK_CHARS = 8


def mask(key: str) -> str:
    return key[:6] + '•' * MASK_CHARS


def expected_status(**overrides):
    """The full /status contract: the DeepSeek fields plus the provider selection."""
    status = {'configured': False, 'loadError': False, 'stored': False, 'masked': None,
              'source': 'none', 'updatedAt': None, 'demo': False, 'active': 'deepseek',
              'custom': {'configured': False, 'loadError': False, 'stored': False, 'name': None,
                         'baseUrl': None, 'masked': None, 'source': 'none', 'updatedAt': None,
                         'models': []}}
    status.update(overrides)
    return status


def envelope(value: bytes) -> bytes:
    return dpapi(value, decrypt=False)


def password_secret(text: str) -> bytes:
    return envelope(text.encode('utf-16-le'))


def key_envelope(key) -> str:
    if isinstance(key, str):
        key = key.encode('utf-8')
    return base64.b64encode(envelope(key)).decode()


class CredentialTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.folder = tempfile.TemporaryDirectory()
        self.addCleanup(self.folder.cleanup)
        self.base = Path(self.folder.name)
        self.path = self.base / 'account.sqlite3'
        self.vault = Vault(self.base / 'secret.dpapi')
        self.requests = []
        self.chat_requests = 0
        self.catalog_code = 200
        self.network_error = False
        self.release = None

        async def provider(request):
            self.requests.append(request)
            if request.url.path == '/models':
                if self.network_error:
                    raise httpx.ConnectError('offline', request=request)
                if self.catalog_code != 200:
                    return httpx.Response(self.catalog_code, json={'error': {'message': 'unauthorized'}})
                return httpx.Response(200, json={'data': [
                    {'id': 'model-a', 'name': 'Model A', 'input_modalities': ['text'],
                     'output_modalities': ['text']},
                    {'id': 'model-b', 'name': 'Model B', 'input_modalities': ['text'],
                     'output_modalities': ['text']},
                ]})
            self.chat_requests += 1
            if self.release is not None:
                await self.release.wait()
            return httpx.Response(200, json={'choices': [
                {'finish_reason': 'stop', 'message': {'content': 'ok'}}]})

        self.provider = provider
        await self.start()

    async def start(self):
        api = create_app('test-session', self.vault, httpx.MockTransport(self.provider),
                         AccountStore(self.path))
        await self.enterAsyncContext(api.router.lifespan_context(api))
        self.client = await self.enterAsyncContext(httpx.AsyncClient(
            base_url='http://test', transport=httpx.ASGITransport(app=api), headers=SESSION))

    @contextmanager
    def env(self, key=None):
        with mock.patch.dict(os.environ, {}, clear=False):
            os.environ.pop(SECRET_ENV, None)
            if key is not None:
                os.environ[SECRET_ENV] = key
            yield

    def use(self, token):
        self.client.headers['X-FinEdu-Auth'] = token

    async def login(self, username='teacher', password=None, env_key=None):
        with self.env(env_key):
            r = await self.client.post(
                f'/auth/login?username={username}',
                content=password_secret(password if password is not None else username))
        self.assertEqual(r.status_code, 200, r.text)
        token = r.json()['token']
        self.use(token)
        return token

    async def register(self, name='小林_01', email='lin+study@example.org', password='课本-Pass!',
                       key=None, raw_key=None):
        payload = {'username': name, 'email': email,
                   'password': base64.b64encode(password_secret(password)).decode()}
        if raw_key is not None:
            payload['key'] = raw_key
        elif key is not None:
            payload['key'] = key_envelope(key)
        return await self.client.post('/auth/register', json=payload)

    async def get_status(self):
        r = await self.client.get('/status')
        self.assertEqual(r.status_code, 200, r.text)
        return r.json()

    async def put_key(self, password, key):
        return await self.client.put('/key', json={
            'password': base64.b64encode(password_secret(password)).decode(),
            'key': key_envelope(key)})

    async def delete_key(self, password):
        return await self.client.request('DELETE', '/key', json={
            'password': base64.b64encode(password_secret(password)).decode()})

    async def post_key_test(self, key=None, raw=None):
        if raw is not None:
            return await self.client.post('/key/test', content=raw)
        if key is None:
            return await self.client.post('/key/test', json={})
        return await self.client.post('/key/test', json={'key': key_envelope(key)})

    def write_legacy(self, username, password, key):
        salt = AccountStore(self.path).get(username)['salt']
        entropy = derive_secret_entropy(password.encode('utf-8'), salt)
        if username in ('teacher', 'student'):
            vault = self.vault
        else:
            root = self.base / 'profiles' / hashlib.sha256(salt).hexdigest()[:32]
            vault = Vault(root / 'secret.dpapi')
        vault.replace(key.encode('utf-8'), entropy)
        return vault.path

    def credential_row(self, username):
        with closing(sqlite3.connect(self.path)) as db:
            return db.execute(
                'SELECT provider, encrypted_key, encryption_version, created_at, updated_at '
                'FROM account_credentials WHERE username = ?', (username,)).fetchone()

    async def test_registration_with_and_without_key_masks_and_never_stores_plaintext(self):
        r = await self.register('plain_one', 'plain@example.org')
        self.assertEqual((r.status_code, r.json()), (201, {'username': 'plain_one'}))
        await self.login('plain_one', '课本-Pass!')
        self.assertEqual(await self.get_status(), expected_status())

        r = await self.register('keyed_one', 'keyed@example.org', key=KEY_A)
        self.assertEqual((r.status_code, r.json()), (201, {'username': 'keyed_one'}))
        self.assertNotIn(KEY_A, r.text)
        raw = self.path.read_bytes()
        self.assertNotIn(KEY_A.encode('utf-8'), raw)
        self.assertNotIn(KEY_A.encode('utf-16-le'), raw)

        await self.login('keyed_one', '课本-Pass!')
        status = await self.get_status()
        self.assertEqual(status['configured'], True)
        self.assertEqual(status['loadError'], False)
        self.assertEqual(status['stored'], True)
        self.assertEqual(status['source'], 'database')
        self.assertEqual(status['demo'], False)
        self.assertEqual(status['masked'], mask(KEY_A))
        self.assertNotEqual(status['masked'], KEY_A)
        self.assertEqual(status['masked'][:6], KEY_A[:6])
        self.assertEqual(status['masked'][6:], '•' * MASK_CHARS)
        self.assertEqual(len(status['masked']), 6 + MASK_CHARS)
        self.assertNotIn(KEY_A[6:], status['masked'])
        self.assertIsNotNone(status['updatedAt'])
        datetime.fromisoformat(status['updatedAt'].replace('Z', '+00:00'))
        page = await self.client.get('/status')
        self.assertNotIn(KEY_A, page.text)

        with closing(sqlite3.connect(self.path)) as db:
            self.assertEqual(db.execute('PRAGMA user_version').fetchone(), (3,))
        row = self.credential_row('keyed_one')
        self.assertIsNotNone(row)
        provider, encrypted, version, created, updated = row
        self.assertEqual((provider, version), ('deepseek', 1))
        self.assertIsInstance(encrypted, bytes)
        self.assertNotEqual(encrypted, KEY_A.encode('utf-8'))
        self.assertEqual(created, updated)
        self.assertIsNone(self.credential_row('plain_one'))

    async def test_key_survives_restart_and_accounts_stay_isolated(self):
        await self.register('alpha', 'alpha@example.org', key=KEY_A)
        await self.register('beta', 'beta@example.org', password='另一个-Pass!', key=KEY_B)
        token_a = await self.login('alpha', '课本-Pass!')
        status_a = await self.get_status()
        token_b = await self.login('beta', '另一个-Pass!')
        status_b = await self.get_status()
        self.assertEqual((status_a['source'], status_a['stored']), ('database', True))
        self.assertEqual((status_b['source'], status_b['stored']), ('database', True))
        self.assertEqual(status_a['masked'], mask(KEY_A))
        self.assertEqual(status_b['masked'], mask(KEY_B))

        self.use(token_a)
        self.assertEqual((await self.client.get('/models')).status_code, 200)
        self.assertEqual(self.requests[-1].headers['Authorization'], 'Bearer ' + KEY_A)
        self.use(token_b)
        self.assertEqual((await self.client.get('/models')).status_code, 200)
        self.assertEqual(self.requests[-1].headers['Authorization'], 'Bearer ' + KEY_B)
        self.use(token_a)
        self.assertEqual((await self.get_status())['masked'], mask(KEY_A))

        await self.start()
        await self.login('alpha', '课本-Pass!')
        restored = await self.get_status()
        self.assertEqual((restored['configured'], restored['source'], restored['stored']),
                         (True, 'database', True))
        self.assertEqual(restored['masked'], mask(KEY_A))
        self.assertEqual(restored['updatedAt'], status_a['updatedAt'])
        await self.login('beta', '另一个-Pass!')
        self.assertEqual((await self.get_status())['masked'], mask(KEY_B))

    async def test_rotation_requires_current_password_and_invalidates_old_key(self):
        await self.register('rotator', 'rot@example.org', key=KEY_A)
        token = await self.login('rotator', '课本-Pass!')
        before = await self.get_status()
        old_blob = self.credential_row('rotator')[1]
        self.assertEqual((await self.client.get('/models')).status_code, 200)
        self.assertEqual(self.requests[-1].headers['Authorization'], 'Bearer ' + KEY_A)

        r = await self.put_key('wrong-password', KEY_C)
        self.assertEqual((r.status_code, r.json()['detail']), (401, '当前密码不正确。'))
        self.assertNotIn('token', r.json())
        self.assertEqual(self.client.headers['X-FinEdu-Auth'], token)
        unchanged = await self.get_status()
        self.assertEqual((unchanged['masked'], unchanged['updatedAt']), (mask(KEY_A), before['updatedAt']))
        self.assertEqual((await self.client.get('/models')).status_code, 200)
        self.assertEqual(self.requests[-1].headers['Authorization'], 'Bearer ' + KEY_A)

        r = await self.put_key('课本-Pass!', KEY_B)
        self.assertEqual(r.status_code, 200, r.text)
        updated = r.json()
        self.assertEqual(updated['configured'], True)
        self.assertEqual(updated['loadError'], False)
        self.assertEqual(updated['stored'], True)
        self.assertEqual(updated['source'], 'database')
        self.assertEqual(updated['masked'], mask(KEY_B))
        self.assertNotIn(KEY_A, r.text)
        self.assertNotIn(KEY_B, r.text)
        self.assertGreater(updated['updatedAt'], before['updatedAt'])
        self.assertEqual(self.client.headers['X-FinEdu-Auth'], token)
        new_blob = self.credential_row('rotator')[1]
        self.assertNotEqual(new_blob, old_blob)
        self.assertNotIn(KEY_B.encode(), new_blob)

        # The account's model catalog was cleared by the rotation.
        r = await self.client.post('/jobs', json={
            'mode': 'quiz', 'prompt': '测试', 'model': 'model-a', 'effort': 'none'})
        self.assertEqual((r.status_code, r.json()['detail']), (409, '所选模型不可用，请刷新模型列表。'))
        self.assertEqual((await self.client.get('/models')).status_code, 200)
        self.assertEqual(self.requests[-1].headers['Authorization'], 'Bearer ' + KEY_B)

        await self.start()
        await self.login('rotator', '课本-Pass!')
        self.assertEqual((await self.get_status())['masked'], mask(KEY_B))
        self.assertEqual((await self.client.get('/models')).status_code, 200)
        self.assertEqual(self.requests[-1].headers['Authorization'], 'Bearer ' + KEY_B)

    async def test_key_management_password_check_shares_login_lockout(self):
        await self.register('locked_user', 'lock@example.org', key=KEY_A)
        await self.login('locked_user', '课本-Pass!')
        for _ in range(5):
            r = await self.put_key('nope', KEY_B)
            self.assertEqual((r.status_code, r.json()['detail']), (401, '当前密码不正确。'))
        r = await self.put_key('课本-Pass!', KEY_B)
        self.assertEqual((r.status_code, r.json()['detail']), (429, '登录尝试过多，请稍后再试。'))
        with self.env():
            r = await self.client.post('/auth/login?username=locked_user',
                                       content=password_secret('课本-Pass!'))
        self.assertEqual((r.status_code, r.json()['detail']), (429, '登录尝试过多，请稍后再试。'))
        self.assertEqual((await self.get_status())['masked'], mask(KEY_A))

    async def test_remove_writes_tombstone_and_blocks_environment_and_legacy_files(self):
        await self.register('remover', 'rm@example.org', key=KEY_A)
        await self.login('remover', '课本-Pass!')
        before = await self.get_status()

        r = await self.delete_key('wrong-password')
        self.assertEqual((r.status_code, r.json()['detail']), (401, '当前密码不正确。'))
        self.assertEqual((await self.get_status())['masked'], mask(KEY_A))

        r = await self.delete_key('课本-Pass!')
        self.assertEqual(r.status_code, 200, r.text)
        removed = r.json()
        self.assertEqual(removed['configured'], False)
        self.assertEqual(removed['loadError'], False)
        self.assertEqual(removed['stored'], False)
        self.assertEqual(removed['masked'], None)
        self.assertEqual(removed['source'], 'none')
        self.assertIsNotNone(removed['updatedAt'])
        self.assertGreaterEqual(removed['updatedAt'], before['updatedAt'])
        self.assertNotIn(KEY_A, r.text)
        row = self.credential_row('remover')
        self.assertIsNotNone(row)
        self.assertIsNone(row[1])

        await self.login('remover', '课本-Pass!', env_key=KEY_B)
        status = await self.get_status()
        self.assertEqual((status['configured'], status['loadError'], status['stored'],
                          status['masked'], status['source']),
                         (False, False, False, None, 'none'))
        self.assertEqual(self.requests, [])

        legacy = self.write_legacy('remover', '课本-Pass!', KEY_C)
        self.assertTrue(legacy.exists())
        await self.login('remover', '课本-Pass!', env_key=KEY_B)
        self.assertEqual((await self.get_status())['configured'], False)
        self.assertTrue(legacy.exists())
        await self.login('remover', '课本-Pass!')
        status = await self.get_status()
        self.assertEqual((status['configured'], status['source'], status['loadError']),
                         (False, 'none', False))
        self.assertTrue(legacy.exists())

        r = await self.delete_key('课本-Pass!')
        self.assertEqual(r.status_code, 200)
        self.assertEqual(r.json()['configured'], False)
        await self.start()
        await self.login('remover', '课本-Pass!', env_key=KEY_B)
        self.assertEqual((await self.get_status())['configured'], False)

    async def test_legacy_secret_file_migrates_on_first_login_and_is_deleted(self):
        legacy = self.write_legacy('teacher', 'teacher', KEY_A)
        self.assertEqual(legacy, self.base / 'secret.dpapi')
        self.assertTrue(legacy.exists())
        await self.login('teacher', 'teacher')
        status = await self.get_status()
        self.assertEqual(status['configured'], True)
        self.assertEqual(status['loadError'], False)
        self.assertEqual(status['stored'], True)
        self.assertEqual(status['source'], 'migrated')
        self.assertEqual(status['masked'], mask(KEY_A))
        self.assertEqual(status['demo'], True)
        self.assertIsNotNone(status['updatedAt'])
        self.assertFalse(legacy.exists())
        raw = self.path.read_bytes()
        self.assertNotIn(KEY_A.encode('utf-8'), raw)
        self.assertNotIn(KEY_A.encode('utf-16-le'), raw)
        row = self.credential_row('teacher')
        self.assertIsNotNone(row)
        self.assertIsInstance(row[1], bytes)

        await self.start()
        await self.login('teacher', 'teacher')
        restored = await self.get_status()
        self.assertEqual((restored['source'], restored['stored']), ('database', True))
        self.assertEqual(restored['masked'], mask(KEY_A))
        self.assertEqual(restored['updatedAt'], status['updatedAt'])
        self.assertFalse(legacy.exists())

    async def test_database_key_wins_over_environment_and_environment_is_never_stored(self):
        await self.register('db_user', 'db@example.org', key=KEY_A)
        await self.login('db_user', '课本-Pass!', env_key=KEY_B)
        status = await self.get_status()
        self.assertEqual((status['configured'], status['source'], status['stored']), (True, 'database', True))
        self.assertEqual(status['masked'], mask(KEY_A))
        self.assertEqual((await self.client.get('/models')).status_code, 200)
        self.assertEqual(self.requests[-1].headers['Authorization'], 'Bearer ' + KEY_A)
        blob = self.credential_row('db_user')[1]

        await self.start()
        await self.login('db_user', '课本-Pass!', env_key=KEY_B)
        self.assertEqual((await self.get_status())['masked'], mask(KEY_A))
        self.assertEqual(self.credential_row('db_user')[1], blob)

        await self.register('env_user', 'env@example.org')
        legacy = self.write_legacy('env_user', '课本-Pass!', KEY_C)
        legacy_bytes = legacy.read_bytes()
        self.requests.clear()
        await self.login('env_user', '课本-Pass!', env_key=KEY_B)
        status = await self.get_status()
        self.assertEqual((status['configured'], status['source'], status['stored']), (True, 'environment', False))
        self.assertEqual(status['masked'], mask(KEY_B))
        self.assertIsNone(status['updatedAt'])
        self.assertEqual(status['demo'], False)
        self.assertIsNone(self.credential_row('env_user'))
        self.assertTrue(legacy.exists())
        self.assertEqual(legacy.read_bytes(), legacy_bytes)
        self.assertEqual((await self.client.get('/models')).status_code, 200)
        self.assertEqual(self.requests[-1].headers['Authorization'], 'Bearer ' + KEY_B)
        self.assertNotIn(KEY_B.encode('utf-8'), self.path.read_bytes())

        await self.start()
        await self.login('env_user', '课本-Pass!')
        status = await self.get_status()
        self.assertEqual((status['source'], status['stored']), ('migrated', True))
        self.assertEqual(status['masked'], mask(KEY_C))
        self.assertFalse(legacy.exists())
        self.assertNotIn(KEY_B.encode('utf-8'), self.path.read_bytes())
        self.assertNotIn(KEY_C.encode('utf-8'), self.path.read_bytes())

    async def test_corrupted_ciphertext_reports_load_error_without_blocking_login(self):
        await self.register('broken_cipher', 'broken@example.org', key=KEY_A)
        with closing(sqlite3.connect(self.path)) as db, db:
            db.execute('UPDATE account_credentials SET encrypted_key = ? WHERE username = ?',
                       (b'not-a-dpapi-blob', 'broken_cipher'))
        await self.login('broken_cipher', '课本-Pass!')
        status = await self.get_status()
        self.assertEqual(status['configured'], False)
        self.assertEqual(status['loadError'], True)
        self.assertEqual(status['stored'], False)
        self.assertEqual(status['masked'], None)
        self.assertEqual(status['source'], 'none')
        self.assertIsNotNone(status['updatedAt'])
        page = await self.client.get('/status')
        self.assertNotIn(KEY_A, page.text)
        self.assertNotIn('not-a-dpapi-blob', page.text)
        self.assertEqual((await self.client.get('/workspace')).status_code, 200)
        self.assertEqual((await self.client.get('/models')).status_code, 409)
        r = await self.client.post('/jobs', json={
            'mode': 'quiz', 'prompt': '测试', 'model': 'model-a', 'effort': 'none'})
        self.assertEqual(r.status_code, 409)
        self.assertEqual(self.requests, [])

    async def test_invalid_key_formats_are_rejected_without_creating_accounts(self):
        bad_keys = [b'short', b'has space', b'line\nbreak', b'x' * 513,
                    'éééééééé'.encode('utf-8'), b'12345678\x7f']
        for index, bad in enumerate(bad_keys):
            r = await self.register(f'bad_{index}', f'bad{index}@example.org', key=bad)
            self.assertEqual((r.status_code, r.json()['detail']), (400, INVALID_KEY), bad)
            self.assertNotIn('bad_' + str(index), r.text)
        r = await self.register('bad_env', 'badenv@example.org',
                                raw_key=base64.b64encode(envelope(b'short')).decode())
        self.assertEqual((r.status_code, r.json()['detail']), (400, INVALID_KEY))
        r = await self.register('bad_b64', 'badb64@example.org', raw_key='not base64!!')
        self.assertEqual((r.status_code, r.json()['detail']), (400, INVALID_KEY))
        self.assertEqual(AccountStore(self.path).names(), ['teacher', 'student'])

        for index, raw in enumerate(('', '   ', '\t\n')):
            r = await self.register(f'blank_{index}', f'blank{index}@example.org', raw_key=raw)
            self.assertEqual(r.status_code, 201)
            await self.login(f'blank_{index}', '课本-Pass!')
            status = await self.get_status()
            self.assertEqual((status['configured'], status['source'], status['masked']),
                             (False, 'none', None))

        await self.register('valid_user', 'valid@example.org', password='pw-valid', key=KEY_A)
        await self.login('valid_user', 'pw-valid')
        r = await self.put_key('pw-valid', b'short')
        self.assertEqual((r.status_code, r.json()['detail']), (400, INVALID_KEY))
        r = await self.client.post('/key/test', json={'key': key_envelope(b'has space')})
        self.assertEqual((r.status_code, r.json()['detail']), (400, INVALID_KEY))
        self.assertEqual((await self.get_status())['masked'], mask(KEY_A))

    async def test_key_test_success_auth_failure_network_and_missing_key(self):
        await self.register('tester', 'test@example.org', key=KEY_A)
        await self.register('nokey', 'nokey@example.org')
        await self.login('nokey', '课本-Pass!')
        r = await self.post_key_test()
        self.assertEqual((r.status_code, r.json()['detail']), (400, '尚未配置密钥。'))
        self.assertEqual(self.requests, [])
        self.assertEqual(self.chat_requests, 0)

        await self.login('tester', '课本-Pass!')
        self.requests.clear()
        r = await self.post_key_test()
        self.assertEqual(r.status_code, 200, r.text)
        body = r.json()
        self.assertEqual((body['ok'], body['models']), (True, 2))
        self.assertIn('连接正常', body['message'])
        self.assertIn('2', body['message'])
        self.assertNotIn(KEY_A, r.text)
        self.assertEqual([request.url.path for request in self.requests], ['/models'])
        self.assertEqual(self.requests[-1].headers['Authorization'], 'Bearer ' + KEY_A)
        self.assertEqual(self.chat_requests, 0)

        self.requests.clear()
        r = await self.post_key_test(key=KEY_B)
        self.assertEqual(r.status_code, 200)
        self.assertEqual((r.json()['ok'], r.json()['models']), (True, 2))
        self.assertEqual(self.requests[-1].headers['Authorization'], 'Bearer ' + KEY_B)
        self.assertEqual((await self.get_status())['masked'], mask(KEY_A))
        self.assertEqual(self.chat_requests, 0)

        self.catalog_code = 401
        r = await self.post_key_test()
        self.assertEqual(r.status_code, 200)
        body = r.json()
        self.assertEqual((body['ok'], body['models']), (False, 0))
        self.assertIn('密钥无效', body['message'])
        self.assertNotIn(KEY_A, r.text)

        self.catalog_code = 200
        self.network_error = True
        r = await self.post_key_test()
        self.assertEqual(r.status_code, 200)
        body = r.json()
        self.assertEqual((body['ok'], body['models']), (False, 0))
        self.assertIn('无法连接', body['message'])
        self.assertNotIn(KEY_A, r.text)

        self.network_error = False
        r = await self.post_key_test(raw=b'')
        self.assertEqual(r.status_code, 200)
        self.assertEqual(r.json()['ok'], True)
        self.assertEqual(self.chat_requests, 0)

    async def test_key_changes_are_refused_while_a_job_is_generating(self):
        await self.login('teacher', 'teacher', env_key=KEY_A)
        self.assertEqual((await self.client.get('/models')).status_code, 200)
        self.release = asyncio.Event()
        r = await self.client.post('/jobs', json={
            'mode': 'quiz', 'prompt': '测试', 'model': 'model-a', 'effort': 'none'})
        self.assertEqual(r.status_code, 202, r.text)
        job_path = '/jobs/' + r.json()['id']

        r = await self.put_key('teacher', KEY_B)
        self.assertEqual((r.status_code, r.json()['detail']), (409, BUSY_MESSAGE))
        r = await self.delete_key('teacher')
        self.assertEqual((r.status_code, r.json()['detail']), (409, BUSY_MESSAGE))
        status = await self.get_status()
        self.assertEqual((status['configured'], status['masked'], status['source']),
                         (True, mask(KEY_A), 'environment'))

        self.assertEqual((await self.client.delete(job_path)).status_code, 200)
        self.release.set()

    async def test_registration_and_credential_write_roll_back_together(self):
        with closing(sqlite3.connect(self.path)) as db, db:
            db.execute("""CREATE TRIGGER block_credentials BEFORE INSERT ON account_credentials
                          BEGIN SELECT RAISE(ABORT, 'blocked'); END""")
        r = await self.register('atomic_user', 'atomic@example.org', key=KEY_A)
        self.assertEqual(r.status_code, 503)
        self.assertEqual(r.json()['detail'], ACCOUNT_UNAVAILABLE)
        self.assertNotIn(KEY_A, r.text)
        self.assertNotIn('atomic_user', AccountStore(self.path).names())
        self.assertIsNone(self.credential_row('atomic_user'))
        with closing(sqlite3.connect(self.path)) as db, db:
            db.execute('DROP TRIGGER block_credentials')
        r = await self.register('atomic_user', 'atomic@example.org', key=KEY_A)
        self.assertEqual(r.status_code, 201)
        await self.login('atomic_user', '课本-Pass!')
        self.assertEqual((await self.get_status())['masked'], mask(KEY_A))

    async def test_responses_and_logs_never_contain_the_full_key(self):
        records = []
        handler = logging.Handler()
        handler.emit = lambda record: records.append(record.getMessage())
        logger = logging.getLogger()
        logger.addHandler(handler)
        try:
            responses = [await self.register('log_user', 'log@example.org', key=KEY_A)]
            await self.login('log_user', '课本-Pass!')
            responses.append(await self.client.get('/status'))
            responses.append(await self.client.get('/models'))
            responses.append(await self.put_key('课本-Pass!', KEY_B))
            responses.append(await self.client.get('/status'))
            responses.append(await self.post_key_test())
            responses.append(await self.delete_key('课本-Pass!'))
            responses.append(await self.client.get('/status'))
        finally:
            logger.removeHandler(handler)
        for response in responses:
            for key in (KEY_A, KEY_B):
                self.assertNotIn(key, response.text)
                self.assertNotIn(key.encode('utf-8'), response.content)
        for message in records:
            for key in (KEY_A, KEY_B):
                self.assertNotIn(key, message)
        raw = self.path.read_bytes()
        for key in (KEY_A, KEY_B):
            self.assertNotIn(key.encode('utf-8'), raw)
            self.assertNotIn(key.encode('utf-16-le'), raw)
        self.assertEqual(self.chat_requests, 0)

    async def test_v2_database_upgrades_in_place_and_preserves_accounts(self):
        before = AccountStore(self.path)
        teacher = before.get('teacher')
        soldier = before.get('student')
        with closing(sqlite3.connect(self.path)) as db, db:
            db.execute('DROP TABLE account_credentials')
            db.execute('PRAGMA user_version = 2')
        r = await self.register('upgraded', 'up@example.org', key=KEY_A)
        self.assertEqual(r.status_code, 201, r.text)
        with closing(sqlite3.connect(self.path)) as db:
            self.assertEqual(db.execute('PRAGMA user_version').fetchone(), (3,))
            tables = {row[0] for row in db.execute(
                "SELECT name FROM sqlite_master WHERE type = 'table'")}
        self.assertIn('account_credentials', tables)
        self.assertEqual(AccountStore(self.path).get('teacher'), teacher)
        self.assertEqual(AccountStore(self.path).get('student'), soldier)
        row = self.credential_row('upgraded')
        self.assertIsNotNone(row)
        self.assertIsInstance(row[1], bytes)
        await self.login('upgraded', '课本-Pass!')
        status = await self.get_status()
        self.assertEqual((status['source'], status['stored'], status['masked']),
                         ('database', True, mask(KEY_A)))
