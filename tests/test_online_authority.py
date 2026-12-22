"""Online authority service, device binding, signed licenses and revocation polling."""
import json
import os
import threading
import time
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest.mock import patch

import httpx
import uvicorn
from fastapi.testclient import TestClient

import backend.api as api_module
from authority_py import ed25519
from authority_py.service import create_authority_app
from authority_py.tokens import (BINDING, LICENSE, POLICY, TokenError, b64url_encode, key_id,
                                 sign_token, verify_access, verify_binding, verify_license,
                                 verify_policy_token)
from backend.accounts import AccountStore
from backend.api import create_app
from backend.offline import AuthorityDenied, AuthorityUnavailable, OfflineAuthority
from backend.remote_authority import (ManagedConfigError, RemoteAuthority, EnrollmentRejected,
                                      authority_from_environment, load_policy)
from backend.vault import Vault, dpapi

SEED = bytes.fromhex('9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60')
PUBLIC = ed25519.public_key(SEED)
KID = key_id(PUBLIC)
ISSUER = 'finedu-authority'
ADMIN = 'admin-token-for-tests-0123456789'


class Clock:
    def __init__(self, value=None):
        self.value = int(time.time()) if value is None else value

    def __call__(self):
        return self.value


def policy_token(seed=SEED, url='https://auth.example.edu', issuer=ISSUER):
    public = ed25519.public_key(seed)
    return sign_token(seed, {
        'v': 1, 'typ': POLICY, 'issuer': issuer, 'kid': key_id(public),
        'authorityUrl': url, 'publicKey': b64url_encode(public),
    })


class ServerThread:
    def __init__(self, app):
        self.server = uvicorn.Server(uvicorn.Config(app, host='127.0.0.1', port=0,
                                                    log_level='critical', access_log=False))
        self.thread = threading.Thread(target=self.server.run, daemon=True)

    def __enter__(self):
        self.thread.start()
        deadline = time.time() + 10
        while not self.server.started:
            if not self.thread.is_alive() or time.time() > deadline:
                raise RuntimeError('authority server did not start')
            time.sleep(0.02)
        port = self.server.servers[0].sockets[0].getsockname()[1]
        self.url = f'http://127.0.0.1:{port}'
        return self

    def __exit__(self, *exc):
        self.server.should_exit = True
        self.thread.join(5)


class Ed25519Tests(unittest.TestCase):
    def test_rfc8032_vectors_and_rejection(self):
        vectors = [
            ('9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60',
             'd75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a', '',
             'e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e065224901555f'
             'b8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b'),
            ('4ccd089b28ff96da9db6c346ec114e0f5b8a319f35aba624da8cf6ed4fb8a6fb',
             '3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c', '72',
             '92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da0'
             '85ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00'),
        ]
        for seed, public, message, signature in vectors:
            seed_b, public_b = bytes.fromhex(seed), bytes.fromhex(public)
            message_b, signature_b = bytes.fromhex(message), bytes.fromhex(signature)
            self.assertEqual(ed25519.public_key(seed_b), public_b)
            self.assertEqual(ed25519.sign(seed_b, message_b), signature_b)
            self.assertTrue(ed25519.verify(public_b, message_b, signature_b))
            self.assertFalse(ed25519.verify(public_b, message_b + b'x', signature_b))
            self.assertFalse(ed25519.verify(public_b, message_b, b'\x00' * 63))
            self.assertFalse(ed25519.verify(b'\x00' * 32, message_b, signature_b))


class TokenTests(unittest.TestCase):
    def license(self, **changes):
        now = 1_800_000_000
        payload = {'v': 1, 'typ': LICENSE, 'iss': ISSUER, 'kid': KID, 'sub': 'usr_' + 'a' * 24,
                   'device': 'dev_' + 'b' * 24, 'role': 'student', 'iat': now, 'nbf': now,
                   'exp': now + 3600, 'offlineUntil': now + 3600, 'epoch': 3}
        payload.update(changes)
        return payload, sign_token(SEED, payload)

    def test_license_verification_binds_issuer_subject_device_role_and_time(self):
        payload, token = self.license()
        checked = verify_license(PUBLIC, token, issuer=ISSUER, kid=KID, now=1_800_000_001,
                                 subject=payload['sub'], device=payload['device'], role='student')
        self.assertEqual(checked['epoch'], 3)
        for kwargs in ({'issuer': 'other'}, {'kid': 'wrong'}, {'subject': 'usr_' + 'c' * 24},
                       {'device': 'dev_' + 'c' * 24}, {'role': 'teacher'}, {'now': payload['exp']}):
            options = dict(issuer=ISSUER, kid=KID, now=payload['iat'], subject=payload['sub'],
                           device=payload['device'], role='student')
            options.update(kwargs)
            with self.assertRaises(TokenError, msg=str(kwargs)):
                verify_license(PUBLIC, token, **options)

    def test_license_rejects_tampering_and_bad_windows(self):
        _, token = self.license()
        body, signature = token.split('.')
        flipped = ('A' if signature[0] != 'A' else 'B') + signature[1:]
        with self.assertRaises(TokenError):
            verify_license(PUBLIC, body + '.' + flipped, issuer=ISSUER, kid=KID, now=1_800_000_000)
        for changes in ({'offlineUntil': 1_800_000_001 + 10 ** 9}, {'exp': 1_800_000_000},
                        {'epoch': '3'}, {'role': 'admin'}, {'typ': BINDING}):
            _, bad = self.license(**changes)
            with self.assertRaises(TokenError, msg=str(changes)):
                verify_license(PUBLIC, bad, issuer=ISSUER, kid=KID, now=1_800_000_000)
        other = ed25519.public_key(b'\x01' * 32)
        _, foreign = self.license()
        with self.assertRaises(TokenError):
            verify_license(other, foreign, issuer=ISSUER, kid=key_id(other), now=1_800_000_000)

    def test_binding_and_policy_tokens_require_pinned_key(self):
        now = 1_800_000_000
        token = sign_token(SEED, {'v': 1, 'typ': BINDING, 'iss': ISSUER, 'kid': KID,
                                  'sub': 'usr_' + 'a' * 24, 'device': 'dev_' + 'b' * 24,
                                  'role': 'teacher', 'iat': now})
        self.assertEqual(verify_binding(PUBLIC, token, issuer=ISSUER, kid=KID)['role'], 'teacher')
        with self.assertRaises(TokenError):
            verify_binding(PUBLIC, token, issuer=ISSUER, kid='other')
        policy = policy_token(url='https://auth.example.edu')
        payload, public = verify_policy_token(policy, trusted_public=PUBLIC)
        self.assertEqual(payload['authorityUrl'], 'https://auth.example.edu')
        self.assertEqual(public, PUBLIC)
        other = ed25519.public_key(b'\x02' * 32)
        with self.assertRaises(TokenError):
            verify_policy_token(policy, trusted_public=other)
        for bad in (policy_token(url='http://auth.example.edu'), policy_token(url='ftp://x'),
                    'not-a-token', policy + 'x'):
            with self.assertRaises(TokenError):
                verify_policy_token(bad)


class AuthorityServiceTests(unittest.TestCase):
    def setUp(self):
        self.folder = TemporaryDirectory()
        self.addCleanup(self.folder.cleanup)
        self.db = Path(self.folder.name) / 'authority.sqlite3'
        self.clock = Clock()
        self.app = create_authority_app(self.db, private_key=SEED, admin_token=ADMIN, clock=self.clock,
                                        role_ttl={'teacher': 600, 'student': 1200})
        self.client = TestClient(self.app)
        self.admin = {'X-Authority-Admin': ADMIN}

    def provision(self, login='teacher', role='teacher'):
        created = self.client.post('/admin/users', json={'login': login, 'role': role}, headers=self.admin)
        self.assertEqual(created.status_code, 201, created.text)
        user_id = created.json()['userId']
        code = self.client.post('/admin/enrollments', json={'userId': user_id}, headers=self.admin)
        self.assertEqual(code.status_code, 201, code.text)
        return user_id, code.json()['code']

    def enroll(self, code, secret='s' * 32, label='lab'):
        return self.client.post('/v1/enroll', json={'code': code, 'deviceSecret': secret, 'label': label})

    def test_enrollment_is_single_use_and_hashes_secrets(self):
        user_id, code = self.provision()
        enrolled = self.enroll(code)
        self.assertEqual(enrolled.status_code, 201, enrolled.text)
        body = enrolled.json()
        self.assertEqual((body['userId'], body['role'], body['issuer'], body['keyId']),
                         (user_id, 'teacher', ISSUER, KID))
        claims = verify_binding(PUBLIC, body['binding'], issuer=ISSUER, kid=KID)
        self.assertEqual((claims['sub'], claims['device']), (user_id, body['deviceId']))
        self.assertEqual(self.enroll(code, secret='t' * 32).status_code, 403)
        self.assertEqual(self.enroll('x' * 24).status_code, 403)
        self.assertEqual(self.enroll(code, secret='short').status_code, 403)

        expired_user, expired_code = self.provision('student2', 'student')
        self.clock.value += 901
        self.assertEqual(self.enroll(expired_code).status_code, 403)

        raw = self.db.read_bytes()
        self.assertNotIn(code.encode(), raw)
        self.assertNotIn(b'ssssssss', raw)
        self.assertNotIn(ADMIN.encode(), raw)

    def test_admin_routes_require_token_and_validate_input(self):
        for method, path, body in (('post', '/admin/users', {'login': 'a', 'role': 'student'}),
                                   ('post', '/admin/enrollments', {'userId': 'usr_' + '0' * 24}),
                                   ('post', '/admin/revoke', {'targetType': 'device', 'targetId': 'x'})):
            self.assertEqual(getattr(self.client, method)(path, json=body).status_code, 403)
            self.assertEqual(getattr(self.client, method)(path, json=body,
                                                          headers={'X-Authority-Admin': 'wrong'}).status_code, 403)
        self.assertEqual(self.client.get('/admin/users').status_code, 403)
        self.assertEqual(self.client.post('/admin/users', json={'login': 'a', 'role': 'admin'},
                                          headers=self.admin).status_code, 422)
        self.assertEqual(self.client.post('/admin/users', json={'login': 'a'},
                                          headers=self.admin).status_code, 400)
        user_id, _ = self.provision('teacher', 'teacher')
        self.assertEqual(self.client.post('/admin/users', json={'login': 'teacher', 'role': 'teacher'},
                                          headers=self.admin).status_code, 409)
        self.assertEqual(self.client.post('/admin/enrollments', json={'userId': 'usr_' + '0' * 24},
                                          headers=self.admin).status_code, 404)
        self.assertEqual(self.client.post('/admin/enrollments', json={'userId': user_id, 'ttlSeconds': 5},
                                          headers=self.admin).status_code, 422)
        self.assertEqual(self.client.post('/admin/revoke', json={'targetType': 'device', 'targetId': 'dev_' + '0' * 24},
                                          headers=self.admin).status_code, 404)

    def test_device_authorization_issues_scoped_license(self):
        user_id, code = self.provision('student-a', 'student')
        enrolled = self.enroll(code).json()
        device_id, secret = enrolled['deviceId'], 's' * 32
        headers = {'X-Device-Id': device_id, 'X-Device-Secret': secret}
        response = self.client.post('/v1/device/authorize', headers=headers)
        self.assertEqual(response.status_code, 200, response.text)
        body = response.json()
        self.assertEqual(body['expiresAt'], self.clock.value + 1200)
        self.assertEqual(body['offlineExpiresAt'], self.clock.value + 1200)
        self.assertEqual(body['accessExpiresAt'], self.clock.value + 900)
        claims = verify_license(PUBLIC, body['license'], issuer=ISSUER, kid=KID, now=self.clock.value,
                                subject=user_id, device=device_id, role='student')
        self.assertEqual((claims['exp'], claims['offlineUntil'], claims['epoch']),
                         (self.clock.value + 900, self.clock.value + 1200, 0))
        access = verify_access(PUBLIC, body['accessToken'], issuer=ISSUER, kid=KID,
                               now=self.clock.value, subject=user_id, device=device_id, role='student')
        self.assertEqual((access['exp'], access['epoch']), (self.clock.value + 900, 0))
        self.assertNotIn('offlineUntil', access)
        self.assertEqual(self.client.post('/v1/device/authorize',
                                          headers={'X-Device-Id': device_id, 'X-Device-Secret': 't' * 32}).status_code, 401)
        self.assertEqual(self.client.post('/v1/device/authorize',
                                          headers={'X-Device-Id': 'bad', 'X-Device-Secret': secret}).status_code, 401)
        status = self.client.get('/v1/device/status', headers=headers)
        self.assertEqual(status.json()['active'], True)
        listed = self.client.get('/admin/users', headers=self.admin).json()['users'][0]
        self.assertEqual(listed['devices'][0]['deviceId'], device_id)
        self.assertIsNotNone(listed['devices'][0]['lastSeenAt'])
        health = self.client.get('/health').json()
        self.assertEqual((health['ok'], health['issuer'], health['kid'], health['epoch']), (True, ISSUER, KID, 0))

    def test_revocation_blocks_authorization_and_reports_status(self):
        user_id, code = self.provision('student-a', 'student')
        enrolled = self.enroll(code).json()
        headers = {'X-Device-Id': enrolled['deviceId'], 'X-Device-Secret': 's' * 32}
        device_id = enrolled['deviceId']
        self.assertEqual(self.client.post('/v1/device/authorize', headers=headers).status_code, 200)
        revoked = self.client.post('/admin/revoke', json={'targetType': 'device', 'targetId': device_id,
                                                          'reason': 'lost'}, headers=self.admin)
        self.assertEqual(revoked.json()['epoch'], 1)
        again = self.client.post('/admin/revoke', json={'targetType': 'device', 'targetId': device_id},
                                 headers=self.admin)
        self.assertEqual(again.json()['epoch'], 1)  # idempotent, no epoch inflation
        self.assertEqual(self.client.post('/v1/device/authorize', headers=headers).status_code, 403)
        status = self.client.get('/v1/device/status', headers=headers)
        self.assertEqual(status.status_code, 200)
        self.assertEqual((status.json()['active'], status.json()['reason']), (False, 'device-revoked'))

        other_id, other_code = self.provision('student-b', 'student')
        other = self.enroll(other_code).json()
        other_headers = {'X-Device-Id': other['deviceId'], 'X-Device-Secret': 's' * 32}
        disabled = self.client.post('/admin/revoke', json={'targetType': 'user', 'targetId': other_id},
                                    headers=self.admin)
        self.assertEqual(disabled.json()['epoch'], 2)
        self.assertEqual(self.client.post('/v1/device/authorize', headers=other_headers).status_code, 403)
        self.assertEqual(self.client.get('/v1/device/status', headers=other_headers).json()['reason'],
                         'device-revoked')
        self.assertEqual(self.client.get('/health').json()['epoch'], 2)


class RemoteAuthorityTestCase(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.folder = TemporaryDirectory()
        self.addCleanup(self.folder.cleanup)
        self.root = Path(self.folder.name)
        self.db = self.root / 'authority.sqlite3'
        self.clock = Clock()
        self.app = create_authority_app(self.db, private_key=SEED, admin_token=ADMIN, clock=self.clock,
                                        role_ttl={'teacher': 600, 'student': 1200})
        self.server = ServerThread(self.app).__enter__()
        self.addCleanup(self.server.__exit__, None, None, None)
        self.admin = {'X-Authority-Admin': ADMIN}
        self.store = AccountStore(self.root / 'account.sqlite3')
        self.store.ensure()
        self.authority = RemoteAuthority(issuer=ISSUER, public_key=PUBLIC, url=self.server.url,
                                         root=self.root, clock=self.clock, timeout=3.0)

    def provision(self, login='teacher', role='teacher'):
        with httpx.Client(base_url=self.server.url, trust_env=False, headers=self.admin) as client:
            user_id = client.post('/admin/users', json={'login': login, 'role': role}).json()['userId']
            code = client.post('/admin/enrollments', json={'userId': user_id}).json()['code']
        return user_id, code

    def admin_post(self, path, body):
        with httpx.Client(base_url=self.server.url, trust_env=False, headers=self.admin) as client:
            return client.post(path, json=body)

    def test_enroll_binding_and_confirm_license(self):
        self.assertTrue(callable(getattr(self.authority, 'subject')) and callable(getattr(self.authority, 'confirm')))
        user_id, code = self.provision('teacher', 'teacher')
        record = self.store.get('teacher')
        claims = self.authority.enroll('teacher', record['salt'], code, label='front-desk')
        self.assertEqual((claims['sub'], claims['role']), (user_id, 'teacher'))
        binding = self.authority.binding_path('teacher').read_text(encoding='utf-8')
        self.assertNotIn('deviceSecret', binding)
        self.assertNotIn(code, binding)
        subject = self.authority.subject('teacher', record['salt'])
        self.assertEqual(subject, f'{ISSUER}/{claims["device"]}/{user_id}')
        self.assertEqual(self.authority.confirm(subject), self.clock.value + 600)
        self.assertTrue(self.authority.check(subject))
        with self.assertRaises(AuthorityDenied):
            self.authority.subject('student', self.store.get('student')['salt'])
        with self.assertRaises(AuthorityDenied):
            self.authority.subject('teacher', b'\x00' * 16)
        with self.assertRaises(EnrollmentRejected):
            self.authority.enroll('teacher', record['salt'], code)

    def test_role_mismatch_and_corrupt_binding_are_rejected(self):
        user_id, code = self.provision('teacher', 'teacher')
        with self.assertRaises(AuthorityDenied):
            self.authority.enroll('student', self.store.get('student')['salt'], code)
        user_id, code = self.provision('student-role', 'student')
        with self.assertRaises(AuthorityDenied):
            self.authority.enroll('teacher', self.store.get('teacher')['salt'], code)
        record = self.store.get('teacher')
        # No binding yet -> denied; a swapped binding from another local account is also refused.
        with self.assertRaises(AuthorityDenied):
            self.authority.subject('teacher', record['salt'])
        _, teacher_code = self.provision('teacher2', 'teacher')
        self.authority.enroll('teacher', record['salt'], teacher_code)
        path = self.authority.binding_path('teacher')
        document = json.loads(path.read_text(encoding='utf-8'))
        document['account'] = '0' * 32
        path.write_text(json.dumps(document), encoding='utf-8')
        with self.assertRaises(AuthorityDenied):
            self.authority.subject('teacher', record['salt'])

    def test_revoked_device_is_reported_and_denied(self):
        user_id, code = self.provision('student-a', 'student')
        record = self.store.get('student')
        claims = self.authority.enroll('student', record['salt'], code)
        subject = self.authority.subject('student', record['salt'])
        self.assertEqual(self.authority.confirm(subject), self.clock.value + 1200)
        self.assertEqual(self.admin_post('/admin/revoke', {'targetType': 'device', 'targetId': claims['device'],
                                                           'reason': 'returned'}).json()['epoch'], 1)
        self.assertFalse(self.authority.check(subject))
        with self.assertRaises(AuthorityDenied):
            self.authority.confirm(subject)
        # Revoked device credentials still receive an explicit status (not a network ambiguity).
        self.assertEqual(self.admin_post('/admin/revoke', {'targetType': 'device', 'targetId': 'dev_' + '0' * 24}).status_code, 404)

    async def test_connection_probe_detects_live_and_dead_service(self):
        self.assertTrue(self.authority.reachable())
        dead = RemoteAuthority(issuer=ISSUER, public_key=PUBLIC, url='http://127.0.0.1:9', root=self.root,
                               clock=self.clock, timeout=0.5)
        self.assertFalse(dead.reachable())

    async def test_unavailable_service_raises_transient_error(self):
        user_id, code = self.provision('student-a', 'student')
        record = self.store.get('student')
        self.authority.enroll('student', record['salt'], code)
        subject = self.authority.subject('student', record['salt'])
        dead = RemoteAuthority(issuer=ISSUER, public_key=PUBLIC, url='http://127.0.0.1:9', root=self.root,
                               clock=self.clock, timeout=0.5)
        dead.subject('student', record['salt'])
        with self.assertRaises(AuthorityUnavailable):
            dead.confirm(subject)
        with self.assertRaises(AuthorityUnavailable):
            dead.check(subject)

    async def test_managed_login_requires_online_authority_and_polls_revocation(self):
        user_id, code = self.provision('student-a', 'student')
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

        # Unbound local accounts cannot use a managed desktop at all.
        await login('local', 'teacher', expected=403)
        grant = await login('enable')
        self.assertLessEqual(abs(grant['offlineExpiresAt'] - (int(time.time()) + 1200)), 5)
        offline = await login('offline')
        self.assertTrue(offline['offline'])
        self.assertEqual((await client.get('/workspace')).status_code, 200)

        revoked = self.admin_post('/admin/revoke', {'targetType': 'device', 'targetId': claims['device'],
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


class ManagedPolicyTests(unittest.TestCase):
    def setUp(self):
        self.folder = TemporaryDirectory()
        self.addCleanup(self.folder.cleanup)
        self.root = Path(self.folder.name)
        self.policy_path = self.root / 'policy.token'
        self.policy_path.write_text(policy_token(url='https://auth.example.edu'), encoding='utf-8')

    def test_policy_loading_and_environment_fail_closed(self):
        with patch.dict(os.environ, {}, clear=False):
            for key in ('FINEDU_MANAGED_POLICY', 'FINEDU_REQUIRE_MANAGED', 'FINEDU_MANAGED_TRUST_KEY'):
                os.environ.pop(key, None)
            self.assertIsNone(authority_from_environment(self.root))
            os.environ['FINEDU_MANAGED_POLICY'] = str(self.policy_path)
            with self.assertRaises(ManagedConfigError):
                authority_from_environment(self.root)  # policy alone is not a trust anchor
            os.environ['FINEDU_MANAGED_TRUST_KEY'] = b64url_encode(PUBLIC)
            authority = authority_from_environment(self.root)
            self.assertIsInstance(authority, RemoteAuthority)
            self.assertEqual(authority.url, 'https://auth.example.edu')
            self.assertEqual(authority.public, PUBLIC)
            os.environ['FINEDU_MANAGED_TRUST_KEY'] = b64url_encode(b'\x03' * 32)
            with self.assertRaises(ManagedConfigError):
                authority_from_environment(self.root)
            os.environ.pop('FINEDU_MANAGED_TRUST_KEY')
            os.environ.pop('FINEDU_MANAGED_POLICY')
            os.environ['FINEDU_REQUIRE_MANAGED'] = '1'
            with self.assertRaises(ManagedConfigError):
                authority_from_environment(self.root)
            os.environ['FINEDU_MANAGED_POLICY'] = str(self.root / 'missing.token')
            os.environ['FINEDU_MANAGED_TRUST_KEY'] = b64url_encode(PUBLIC)
            with self.assertRaises(ManagedConfigError):
                authority_from_environment(self.root)

    def test_tampered_or_plain_http_policy_is_rejected(self):
        self.policy_path.write_text(policy_token(url='http://auth.example.edu'), encoding='utf-8')
        with self.assertRaises(ManagedConfigError):
            load_policy(self.policy_path)
        self.policy_path.write_text(policy_token().replace('.', '.x', 1), encoding='utf-8')
        with self.assertRaises(ManagedConfigError):
            load_policy(self.policy_path)
        self.policy_path.write_text('{"v":1}', encoding='utf-8')
        with self.assertRaises(ManagedConfigError):
            load_policy(self.policy_path)


class ManagedStartupTests(unittest.TestCase):
    def test_backend_entry_refuses_managed_without_policy_or_accounts(self):
        import importlib

        main_module = importlib.import_module('backend.__main__')
        with TemporaryDirectory() as folder:
            store = AccountStore(Path(folder) / 'account.sqlite3')
            with patch.dict(os.environ, {'FINEDU_REQUIRE_MANAGED': '1'}, clear=False):
                os.environ.pop('FINEDU_MANAGED_POLICY', None)
                with self.assertRaises(SystemExit) as caught:
                    main_module.managed_authority(store)
                self.assertEqual(caught.exception.code, 2)
            policy = Path(folder) / 'policy.token'
            policy.write_text(policy_token(), encoding='utf-8')
            with patch.dict(os.environ, {'FINEDU_MANAGED_POLICY': str(policy),
                                         'FINEDU_MANAGED_TRUST_KEY': b64url_encode(PUBLIC)}, clear=False):
                with self.assertRaises(SystemExit) as caught:
                    main_module.managed_authority(store)  # account db not provisioned yet
                self.assertEqual(caught.exception.code, 2)
                store.ensure()
                authority = main_module.managed_authority(store)
                self.assertIsInstance(authority, RemoteAuthority)
