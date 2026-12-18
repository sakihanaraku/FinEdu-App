"""Built-in and registered accounts: storage, authentication and student isolation."""
import base64
import hashlib
import json
import os
import sqlite3
import tempfile
import threading
import unittest
from contextlib import closing
from pathlib import Path
from unittest.mock import patch

import httpx

from backend.accounts import AccountStore, AlreadyRegistered
from backend.api import SECRET_ENV, create_app
from backend.vault import dpapi
from backend.workspace import Grade, Workspace

SESSION = {'X-FinEdu-Session': 'test-session'}
ACCOUNTS = ('teacher', 'student')
WRONG = 'not-the-password'
RULE = '密码长度需为 1–128 位，且不含控制字符。'
UNAVAILABLE = '账户数据不可用，请检查本地账户数据库。'


class EmptyVault:
    def load(self, entropy):
        return None

    def replace(self, key, entropy):
        pass


def envelope(value: bytes) -> bytes:
    return dpapi(value, decrypt=False)


def secret(text: str) -> bytes:
    return envelope(text.encode('utf-16-le'))


class AuthTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.folder = tempfile.TemporaryDirectory()
        self.addCleanup(self.folder.cleanup)
        self.path = Path(self.folder.name) / 'account.sqlite3'
        self.legacy = self.path.with_name('account.json')
        await self.start()

    async def start(self):
        api = create_app('test-session', EmptyVault(), httpx.MockTransport(None),
                         AccountStore(self.path))
        await self.enterAsyncContext(api.router.lifespan_context(api))
        self.client = await self.enterAsyncContext(httpx.AsyncClient(
            base_url='http://test', transport=httpx.ASGITransport(app=api), headers=SESSION))

    async def login(self, username='teacher', password=None):
        r = await self.client.post(f'/auth/login?username={username}',
                                   content=secret(password if password is not None else username))
        self.assertEqual(r.status_code, 200, r.text)
        return r.json()['token']

    def use(self, token):
        self.client.headers['X-FinEdu-Auth'] = token

    async def register(self, name='小林_01', email='lin+study@example.org', password='课本-Pass!', key=None):
        payload = {'username': name, 'email': email,
                   'password': base64.b64encode(secret(password)).decode()}
        if key is not None:
            payload['key'] = base64.b64encode(envelope(key)).decode()
        return await self.client.post('/auth/register', json=payload)

    async def test_registration_persists_without_signing_in_or_returning_email(self):
        r = await self.register()
        self.assertEqual((r.status_code, r.json()), (201, {'username': '小林_01'}))
        self.assertEqual((await self.client.get('/status')).status_code, 401)
        with closing(sqlite3.connect(self.path)) as db:
            email, salt, digest = db.execute('SELECT email, salt, password_hash FROM accounts WHERE username=?',
                                             ('小林_01',)).fetchone()
        self.assertEqual(email, 'lin+study@example.org')
        self.assertEqual(digest, hashlib.pbkdf2_hmac('sha256', '课本-Pass!'.encode(), salt, 600_000))
        self.assertNotIn('课本-Pass!'.encode(), self.path.read_bytes())
        await self.start()
        self.assertNotIn(email, (await self.client.get('/auth/state')).text)
        self.use(await self.login('小林_01', '课本-Pass!'))
        self.assertEqual((await self.client.get('/workspace')).json()['total'], 0)
        data = dict(mode='lesson', workflow=True, prompt='备课', model='mock', effort='none')
        self.assertEqual((await self.client.post('/jobs', json=data)).status_code, 403)

    async def test_registration_rejects_invalid_input_and_duplicates_without_switching_user(self):
        self.use(await self.login())
        for username in ('', '../test', 'a b', 'a' * 33):
            self.assertEqual((await self.register(name=username)).status_code, 400)
        for email in ('', 'a@', 'tom@example', 'x..x@example.org', 'a@-example.org', 'a@b@c.org'):
            self.assertEqual((await self.register(email=email)).status_code, 400)
        for password in ('', '    ', 'x\n', 'a' * 129):
            self.assertEqual((await self.register(password=password)).status_code, 400)
        for data in ({}, {'username': 'a', 'email': 'a@example.org', 'password': 'plaintext!'},
                     {'username': 'a', 'email': 'a@example.org', 'password': 'YQ==', 'role': 'teacher'}):
            self.assertEqual((await self.client.post('/auth/register', json=data)).status_code, 400)
        self.assertEqual((await self.client.post('/auth/register', content=b'x' * 4097)).status_code, 413)
        self.assertEqual((await self.client.post('/auth/register', headers={'X-FinEdu-Session': ''})).status_code, 403)
        self.assertEqual((await self.register('Lin')).status_code, 201)
        for name in ('Teacher', 'student', 'LIN'):
            self.assertEqual((await self.register(name, 'other@example.org')).status_code, 409)
        self.assertEqual((await self.register('other', 'LIN+study@example.org')).status_code, 409)
        self.assertEqual((await self.client.get('/workspace')).status_code, 403)
        self.assertEqual(AccountStore(self.path).names(), [*ACCOUNTS, 'Lin'])

    async def test_existing_v1_upgrade_is_atomic_and_preserves_passwords(self):
        teacher = AccountStore(self.path).get('teacher')
        with closing(sqlite3.connect(self.path)) as db, db:
            db.execute('ALTER TABLE accounts RENAME TO original')
            db.execute('CREATE TABLE accounts AS SELECT username, algorithm, iterations, salt, password_hash FROM original')
            db.execute('DROP TABLE original')
            db.execute('PRAGMA user_version=1')
        await self.start()
        await self.login()
        self.assertEqual((await self.register('teacher')).status_code, 409)
        with closing(sqlite3.connect(self.path)) as db:
            self.assertEqual(db.execute('PRAGMA user_version').fetchone(), (1,))
        self.assertEqual((await self.register()).status_code, 201)
        self.assertEqual(AccountStore(self.path).get('teacher'), teacher)
        await self.login('小林_01', '课本-Pass!')
        await self.login('student')

    async def test_active_student_tokens_keep_separate_workspaces_and_keys(self):
        with patch.dict(os.environ, {SECRET_ENV: 'sk-unit-test-only'}):
            self.assertEqual((await self.register(key=b'sk-unit-test-only')).status_code, 201)
            first = await self.login('小林_01', '课本-Pass!')
        with patch.dict(os.environ, {SECRET_ENV: ''}):
            self.assertEqual((await self.register('小华', 'hua@example.org')).status_code, 201)
            second = await self.login('小华', '课本-Pass!')
            self.use(second)
            self.assertFalse((await self.client.get('/status')).json()['configured'])
            self.assertEqual((await self.client.get('/workspace')).json()['total'], 0)
            self.use(first)
            self.assertTrue((await self.client.get('/status')).json()['configured'])
            salt = AccountStore(self.path).get('小林_01')['salt']
            root = self.path.parent / 'profiles' / hashlib.sha256(salt).hexdigest()[:32]
            profile = root / 'workspaces' / 'student' / 'study-coach' / 'profile.md'
            profile.parent.mkdir(parents=True, exist_ok=True)
            profile.write_text('仅小林可见', encoding='utf-8')
            self.assertIn('仅小林可见', (await self.client.get('/study/archive')).json()['profile'])
            self.use(second)
            self.assertEqual((await self.client.get('/study/archive')).json()['profile'], '')
            await self.start()
            self.use(await self.login('小林_01', '课本-Pass!'))
            self.assertTrue((await self.client.get('/status')).json()['configured'])
            self.assertIn('仅小林可见', (await self.client.get('/study/archive')).json()['profile'])

    async def test_two_demo_accounts_are_created_with_username_passwords(self):
        state = (await self.client.get('/auth/state')).json()
        self.assertEqual(state, {'initialized': True, 'authenticated': False, 'loadError': False,
                                 'accounts': list(ACCOUNTS)})
        raw = self.path.read_bytes()
        self.assertNotIn('teacher'.encode('utf-16-le'), raw)
        self.assertNotIn('student'.encode('utf-16-le'), raw)
        self.assertFalse(self.legacy.exists())
        with closing(sqlite3.connect(self.path)) as db:
            self.assertEqual(db.execute('PRAGMA user_version').fetchone(), (3,))
            rows = db.execute('SELECT * FROM accounts ORDER BY rowid')
            self.assertEqual([col[0] for col in rows.description],
                             ['username', 'algorithm', 'iterations', 'salt', 'password_hash', 'email'])
            records = rows.fetchall()
        self.assertEqual([row[0] for row in records], list(ACCOUNTS))
        self.assertNotEqual(records[0][3], records[1][3])
        for name, algorithm, iterations, salt, digest, email in records:
            self.assertIsNone(email)
            self.assertEqual((algorithm, iterations, len(salt)), ('pbkdf2_sha256', 600_000, 16))
            self.assertEqual(digest, hashlib.pbkdf2_hmac('sha256', name.encode(), salt, iterations))
        teacher = await self.login('teacher')
        student = await self.login('student')
        self.assertEqual((await self.client.get('/auth/state', headers={'X-FinEdu-Auth': teacher})).json()['authenticated'], True)
        self.use(teacher)
        self.assertEqual((await self.client.get('/status')).status_code, 200)
        self.use(student)
        self.assertEqual((await self.client.get('/status')).status_code, 200)

    async def test_login_checks_account_and_password(self):
        wrong = await self.client.post('/auth/login?username=teacher', content=secret(WRONG))
        self.assertEqual((wrong.status_code, wrong.json()['detail']), (401, '账号或密码不正确。'))
        self.assertNotIn(WRONG.encode(), wrong.content)
        other = await self.client.post('/auth/login?username=teacher', content=secret('student'))
        self.assertEqual((other.status_code, other.json()['detail']), (401, '账号或密码不正确。'))
        unknown = await self.client.post('/auth/login?username=admin', content=secret('teacher'))
        self.assertEqual((unknown.status_code, unknown.json()['detail']), (401, '账号或密码不正确。'))
        self.assertEqual((await self.client.post('/auth/login', content=secret('teacher'))).status_code, 401)
        right = await self.client.post('/auth/login?username=teacher', content=secret('teacher'))
        self.assertEqual(right.status_code, 200)
        self.assertEqual(right.json()['username'], 'teacher')
        self.assertNotIn('password', right.json())
        self.use(right.json()['token'])
        self.assertEqual((await self.client.get('/status')).status_code, 200)

    async def test_protected_endpoints_need_the_token(self):
        for method, path in [('GET', '/status'), ('GET', '/models'), ('GET', '/jobs/none'),
                             ('POST', '/jobs'), ('DELETE', '/auth/logout')]:
            body = b'' if method in ('POST', 'PUT') else None
            r = await self.client.request(method, path, content=body)
            self.assertEqual((r.status_code, r.json()['detail']), (401, '请先登录。'), path)
        self.assertEqual((await self.client.get('/auth/state')).status_code, 200)

    async def test_logout_drops_only_the_current_token(self):
        self.use(await self.login('teacher'))
        student = await self.login('student')
        self.assertEqual((await self.client.delete('/auth/logout')).json(), {'authenticated': False})
        self.assertEqual((await self.client.get('/status')).status_code, 401)
        self.use(student)
        self.assertEqual((await self.client.get('/status')).status_code, 200)

    async def test_password_policy_is_enforced_before_verification(self):
        before = self.path.read_bytes()
        for bad in [secret(''), secret('x' * 129), secret('pass\tword12'),
                    envelope(b'\x00'), envelope(b'\x00\xd8' + b'a' * 20)]:
            r = await self.client.post('/auth/login?username=teacher', content=bad)
            self.assertEqual((r.status_code, r.json()['detail']), (400, RULE))
        r = await self.client.post('/auth/login?username=teacher', content=b'not-a-dpapi-blob')
        self.assertEqual((r.status_code, r.json()['detail']), (400, '密码解密失败，请重新输入。'))
        self.assertEqual(self.path.read_bytes(), before)
        self.assertEqual((await self.client.post('/auth/login?username=teacher',
                                                  content=secret('teacher'))).status_code, 200)

    async def test_repeated_failures_lock_only_that_account(self):
        for _ in range(5):
            r = await self.client.post('/auth/login?username=teacher', content=secret(WRONG))
            self.assertEqual(r.status_code, 401)
        r = await self.client.post('/auth/login?username=teacher', content=secret('teacher'))
        self.assertEqual((r.status_code, r.json()['detail']), (429, '登录尝试过多，请稍后再试。'))
        student = await self.client.post('/auth/login?username=student', content=secret('student'))
        self.assertEqual(student.status_code, 200)

    async def test_accounts_survive_a_restart(self):
        teacher = await self.login('teacher')
        self.use(teacher)
        self.assertEqual((await self.client.get('/status')).status_code, 200)
        await self.start()
        state = (await self.client.get('/auth/state')).json()
        self.assertEqual((state['initialized'], state['authenticated'], state['accounts']),
                         (True, False, list(ACCOUNTS)))
        self.assertEqual((await self.client.post('/auth/login?username=teacher',
                                                  content=secret(WRONG))).status_code, 401)
        self.assertEqual((await self.client.post('/auth/login?username=teacher',
                                                  content=secret('teacher'))).status_code, 200)
        self.assertEqual((await self.client.post('/auth/login?username=student',
                                                  content=secret('student'))).status_code, 200)

    async def test_login_and_state_read_live_database(self):
        await self.login('teacher')
        with closing(sqlite3.connect(self.path)) as db, db:
            salt, count = db.execute('SELECT salt, iterations FROM accounts WHERE username=?', ('teacher',)).fetchone()
            digest = hashlib.pbkdf2_hmac('sha256', b'changed', salt, count)
            db.execute('UPDATE accounts SET password_hash=? WHERE username=?', (digest, 'teacher'))
            db.execute('DELETE FROM accounts WHERE username=?', ('student',))
        self.assertEqual((await self.client.get('/auth/state')).json()['accounts'], ['teacher'])
        for name in ACCOUNTS:
            r = await self.client.post('/auth/login', params={'username': name}, content=secret(name))
            self.assertEqual(r.status_code, 401)
        await self.login('teacher', 'changed')
        await self.start()
        self.assertEqual((await self.client.get('/auth/state')).json()['accounts'], ['teacher'])
        await self.login('teacher', 'changed')

    async def test_invalid_database_record_is_not_verified(self):
        with closing(sqlite3.connect(self.path)) as db, db:
            db.execute('UPDATE accounts SET iterations=1 WHERE username=?', ('teacher',))
        self.assertTrue((await self.client.get('/auth/state')).json()['loadError'])
        r = await self.client.post('/auth/login?username=teacher', content=secret('teacher'))
        self.assertEqual((r.status_code, r.json()['detail']), (503, UNAVAILABLE))

    async def test_unreadable_database_is_reported_without_reset(self):
        self.path.write_bytes(b'not a database')
        r = await self.client.post('/auth/login?username=teacher', content=secret('teacher'))
        self.assertEqual(r.status_code, 503)
        await self.start()
        state = (await self.client.get('/auth/state')).json()
        self.assertEqual((state['initialized'], state['loadError'], state['accounts']), (False, True, []))
        r = await self.client.post('/auth/login?username=teacher', content=secret('teacher'))
        self.assertEqual((r.status_code, r.json()['detail']), (503, UNAVAILABLE))
        self.assertEqual(self.path.read_bytes(), b'not a database')

    async def test_legacy_hashes_and_encrypted_student_records_survive_migration(self):
        self.path.unlink()
        records = []
        for name in ACCOUNTS:
            salt = name.encode().ljust(16, b'-')
            digest = hashlib.pbkdf2_hmac('sha256', b'legacy-password', salt, 120_000)
            records.append(dict(username=name, algorithm='pbkdf2_sha256', iterations=120_000,
                                salt=base64.b64encode(salt).decode(), hash=base64.b64encode(digest).decode()))
        original = json.dumps({'version': 2, 'accounts': records})
        self.legacy.write_text(original)
        old = Workspace(self.path.parent, base64.b64decode(records[1]['salt']))
        old.append('before', Grade(score=82, topics=['代数'], mistakes=[]), '迁移前的反馈')
        await self.start()
        self.assertEqual(self.legacy.read_text(), original)
        for row in records:
            self.assertEqual(AccountStore(self.path).get(row['username']), {
                'iterations': row['iterations'], 'salt': base64.b64decode(row['salt']),
                'hash': base64.b64decode(row['hash'])})
            self.use(await self.login(row['username'], 'legacy-password'))
        r = await self.client.get('/workspace')
        self.assertEqual(r.status_code, 200)
        self.assertIn('迁移前的反馈', r.text)
        self.legacy.write_text('ignored after migration')
        await self.start()
        await self.login('student', 'legacy-password')

    async def test_invalid_legacy_data_does_not_create_default_accounts(self):
        self.path.unlink()
        self.legacy.write_text('{"version":2,"accounts":[]}')
        await self.start()
        self.assertTrue((await self.client.get('/auth/state')).json()['loadError'])
        r = await self.client.post('/auth/login?username=teacher', content=secret('teacher'))
        self.assertEqual(r.status_code, 503)
        self.assertFalse(self.path.exists())

    async def test_legacy_admin_is_not_imported(self):
        self.path.unlink()
        self.legacy.write_text(json.dumps({
            'version': 1, 'username': 'admin', 'algorithm': 'pbkdf2_sha256',
            'iterations': 600_000, 'salt': 'AAAAAAAAAAAAAAAAAAAAAA==',
            'hash': 'AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA='}))
        await self.start()
        state = (await self.client.get('/auth/state')).json()
        self.assertEqual((state['initialized'], state['accounts']), (True, list(ACCOUNTS)))
        self.assertEqual(json.loads(self.legacy.read_bytes())['version'], 1)
        old = await self.client.post('/auth/login?username=admin', content=secret('admin'))
        self.assertEqual((old.status_code, old.json()['detail']), (401, '账号或密码不正确。'))
        self.assertEqual((await self.client.post('/auth/login?username=teacher',
                                                  content=secret('teacher'))).status_code, 200)


class AccountStoreTests(unittest.TestCase):
    def test_concurrent_registration_rejects_duplicate_email(self):
        with tempfile.TemporaryDirectory() as folder:
            store = AccountStore(Path(folder) / 'account.sqlite3')
            store.ensure()
            barrier = threading.Barrier(2)
            outcomes = []

            def attempt(name):
                barrier.wait()
                try:
                    store.register(name, 'same@example.org', b'test')
                    outcomes.append('created')
                except AlreadyRegistered:
                    outcomes.append('duplicate')

            threads = [threading.Thread(target=attempt, args=(name,)) for name in ('first', 'second')]
            for thread in threads:
                thread.start()
            for thread in threads:
                thread.join()
            self.assertCountEqual(outcomes, ['created', 'duplicate'])
            self.assertEqual(len(store.names()), 3)

    def test_concurrent_first_load_creates_one_valid_file(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        store = AccountStore(Path(folder.name) / 'account.sqlite3')
        barrier = threading.Barrier(8)
        errors = []
        salts = []

        def attempt():
            barrier.wait()
            try:
                store.ensure()
                salts.append(store.get('student')['salt'])
            except Exception as exc:  # noqa: BLE001 - the test records every failure
                errors.append(exc)

        threads = [threading.Thread(target=attempt) for _ in range(8)]
        for thread in threads:
            thread.start()
        for thread in threads:
            thread.join()
        self.assertEqual(errors, [])
        self.assertEqual(store.names(), list(ACCOUNTS))
        self.assertEqual(salts, [store.get('student')['salt']] * len(threads))
