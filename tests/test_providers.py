"""Custom provider: configuration storage, model discovery, routing and switching."""
import asyncio
import base64
import json
import os
import sqlite3
import tempfile
import unittest
from contextlib import closing
from pathlib import Path
from unittest import mock

import httpx

from backend.accounts import AccountStore
from backend.api import SECRET_ENV, create_app
from backend.providers import (BASE_URL_MESSAGE, MODELS_MESSAGE, NAME_MESSAGE, ProviderError,
                               build_config, decode_config, encode_config, mask_custom_key,
                               normalize_base_url)
from backend.vault import Vault, dpapi

SESSION = {'X-FinEdu-Session': 'test-session'}
PASSWORD = 'teacher'
CUSTOM_KEY = 'sk-custom-unit-test-key'
BASE_URL = 'https://api.example.com/v1'
MODELS = [{'id': 'gpt-x', 'name': 'GPT X', 'input': ['text', 'image', 'file']}]


def envelope(value: bytes) -> bytes:
    return dpapi(value, decrypt=False)


def password_secret(text: str) -> bytes:
    return envelope(text.encode('utf-16-le'))


def password_envelope(text: str = PASSWORD) -> str:
    return base64.b64encode(password_secret(text)).decode()


def secret_envelope(text: str) -> str:
    return base64.b64encode(envelope(text.encode('utf-8'))).decode()


class BaseUrlTests(unittest.TestCase):
    def test_accepts_service_roots_and_strips_endpoints(self):
        self.assertEqual(normalize_base_url('https://api.example.com/v1'), 'https://api.example.com/v1')
        self.assertEqual(normalize_base_url('  https://api.example.com/v1/  '), 'https://api.example.com/v1')
        self.assertEqual(normalize_base_url('https://api.example.com/v1/chat/completions'),
                         'https://api.example.com/v1')
        self.assertEqual(normalize_base_url('https://api.example.com/v1/models'), 'https://api.example.com/v1')
        self.assertEqual(normalize_base_url('https://API.Example.com:8443'), 'https://api.example.com:8443')
        self.assertEqual(normalize_base_url('http://localhost:11434/v1'), 'http://localhost:11434/v1')

    def test_rejects_unsafe_or_ambiguous_urls(self):
        for value in ('', 'api.example.com', 'ftp://api.example.com', 'http://api.example.com',
                      'https://user:pw@api.example.com', 'https://api.example.com?x=1',
                      'https://api.example.com#frag', 'https://api.example.com/v1 space',
                      'https://api.exämple.com', 'https://api.example.com/' + 'a' * 300):
            with self.subTest(value=value), self.assertRaises(ProviderError) as caught:
                normalize_base_url(value)
            self.assertEqual(str(caught.exception), BASE_URL_MESSAGE)


class ConfigTests(unittest.TestCase):
    def test_round_trip_keeps_declared_modalities(self):
        config = build_config(' 示例服务 ', BASE_URL, CUSTOM_KEY.encode(), MODELS)
        self.assertEqual(config['name'], '示例服务')
        self.assertEqual(config['baseUrl'], BASE_URL)
        self.assertEqual(config['models'],
                         [{'id': 'gpt-x', 'name': 'GPT X', 'input': ['text', 'image', 'file']}])
        self.assertEqual(decode_config(encode_config(config)), config)

    def test_text_input_is_required_and_unknown_fields_are_refused(self):
        for models in ([], [{'id': 'gpt-x', 'input': ['image']}],
                       [{'id': 'gpt-x', 'input': ['text'], 'extra': 1}],
                       [{'id': 'bad id', 'input': ['text']}], [{'id': 'gpt-x', 'input': 'text'}]):
            with self.subTest(models=models), self.assertRaises(ProviderError) as caught:
                build_config('示例服务', BASE_URL, CUSTOM_KEY.encode(), models)
            self.assertEqual(str(caught.exception), MODELS_MESSAGE)
        with self.assertRaises(ProviderError) as caught:
            build_config('   ', BASE_URL, CUSTOM_KEY.encode(), MODELS)
        self.assertEqual(str(caught.exception), NAME_MESSAGE)

    def test_duplicate_models_collapse_to_the_first_declaration(self):
        config = build_config('示例服务', BASE_URL, CUSTOM_KEY.encode(),
                              [{'id': 'gpt-x', 'input': ['text']},
                               {'id': 'gpt-x', 'input': ['text', 'image']}])
        self.assertEqual(config['models'], [{'id': 'gpt-x', 'name': 'gpt-x', 'input': ['text']}])

    def test_stored_blob_is_refused_when_it_is_not_a_configuration(self):
        blob = encode_config(build_config('示例服务', BASE_URL, CUSTOM_KEY.encode(), MODELS))
        legacy = json.dumps({'v': 1, 'name': 'x', 'baseUrl': BASE_URL, 'key': CUSTOM_KEY, 'model': 'gpt-x'})
        for value in (b'', b'not json', b'{}', blob[:-1] + b'x', blob[:len(blob) // 2], legacy.encode()):
            with self.subTest(value=value), self.assertRaises(ProviderError):
                decode_config(value)

    def test_mask_never_shows_more_than_half_of_a_short_key(self):
        self.assertEqual(mask_custom_key(b'abcdefghijklmnop'), 'abcdef' + '•' * 8)
        self.assertEqual(mask_custom_key(b'abcd'), 'ab' + '•' * 8)
        self.assertEqual(mask_custom_key(b'a'), '•' * 8)
        self.assertIsNone(mask_custom_key(b''))


class CustomProviderTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.folder = tempfile.TemporaryDirectory()
        self.addCleanup(self.folder.cleanup)
        self.base = Path(self.folder.name)
        self.path = self.base / 'account.sqlite3'
        self.requests = []
        self.chat_status = 200
        patcher = mock.patch.dict(os.environ)
        patcher.start()
        self.addCleanup(patcher.stop)
        os.environ.pop(SECRET_ENV, None)

        async def provider(request):
            self.requests.append(request)
            if request.url.path.endswith('/models'):
                return httpx.Response(200, json={'data': [{'id': 'gpt-x', 'name': 'GPT X'}, {'id': 'gpt-y'}]})
            if request.url.path.endswith('/chat/completions'):
                if self.chat_status != 200:
                    return httpx.Response(self.chat_status, json={'error': {'message': 'nope'}})
                return httpx.Response(200, json={'choices': [{'finish_reason': 'stop',
                                                              'message': {'content': 'ok'}}]})
            return httpx.Response(404, json={'error': 'not found'})

        self.provider = provider
        await self.start()

    async def start(self):
        api = create_app('test-session', Vault(self.base / 'secret.dpapi'),
                         httpx.MockTransport(self.provider), AccountStore(self.path))
        await self.enterAsyncContext(api.router.lifespan_context(api))
        self.client = await self.enterAsyncContext(httpx.AsyncClient(
            base_url='http://test', transport=httpx.ASGITransport(app=api), headers=SESSION))

    async def login(self, username='teacher'):
        r = await self.client.post(f'/auth/login?username={username}', content=password_secret(PASSWORD))
        self.assertEqual(r.status_code, 200, r.text)
        self.client.headers['X-FinEdu-Auth'] = r.json()['token']

    async def save(self, models=None, **overrides):
        payload = {'password': password_envelope(), 'name': '示例服务', 'baseUrl': BASE_URL,
                   'key': secret_envelope(CUSTOM_KEY),
                   'models': MODELS if models is None else models}
        payload.update(overrides)
        return await self.client.put('/provider/custom', json=payload)

    async def status(self):
        r = await self.client.get('/status')
        self.assertEqual(r.status_code, 200, r.text)
        return r.json()

    async def use_custom(self, models=None):
        self.assertEqual((await self.save(models)).status_code, 200)
        self.assertEqual((await self.client.post('/provider/select', json={'provider': 'custom'})).status_code, 200)
        self.assertEqual((await self.client.get('/models')).status_code, 200)

    async def run_job(self, model='gpt-x', attachments=()):
        r = await self.client.post('/jobs', json={'mode': 'quiz', 'prompt': '出一道题', 'model': model,
                                                  'effort': 'none',
                                                  'attachments': [{'id': item} for item in attachments]})
        self.assertEqual(r.status_code, 202, r.text)
        path = '/jobs/' + r.json()['id']
        for _ in range(250):
            view = (await self.client.get(path)).json()
            if view['state'] in ('completed', 'failed', 'cancelled'):
                return view
            await asyncio.sleep(0.02)
        self.fail('job did not finish')

    async def test_discovery_lists_candidates_from_the_service(self):
        await self.login()
        r = await self.client.post('/provider/custom/models',
                                   json={'baseUrl': BASE_URL, 'key': secret_envelope(CUSTOM_KEY)})
        self.assertEqual(r.status_code, 200, r.text)
        body = r.json()
        self.assertEqual((body['ok'], [m['id'] for m in body['models']]), (True, ['gpt-x', 'gpt-y']))
        self.assertEqual(str(self.requests[-1].url), BASE_URL + '/models')
        self.assertEqual(self.requests[-1].headers['Authorization'], 'Bearer ' + CUSTOM_KEY)
        self.assertNotIn(CUSTOM_KEY, r.text)

    async def test_discovery_refuses_unsafe_base_url_and_missing_credentials(self):
        await self.login()
        r = await self.client.post('/provider/custom/models',
                                   json={'baseUrl': 'http://api.example.com', 'key': secret_envelope(CUSTOM_KEY)})
        self.assertEqual((r.status_code, r.json()['detail']), (400, BASE_URL_MESSAGE))
        self.assertEqual(self.requests, [])
        self.assertEqual((await self.client.post('/provider/custom/models', json={})).status_code, 400)

    async def test_saved_configuration_is_sealed_and_reported(self):
        await self.login()
        r = await self.save()
        self.assertEqual(r.status_code, 200, r.text)
        custom = r.json()['custom']
        self.assertEqual((custom['configured'], custom['stored'], custom['source']), (True, True, 'database'))
        self.assertEqual((custom['name'], custom['baseUrl']), ('示例服务', BASE_URL))
        self.assertEqual(custom['models'], [{'id': 'gpt-x', 'name': 'GPT X',
                                             'input': ['text', 'image', 'file']}])
        self.assertEqual(custom['masked'], CUSTOM_KEY[:6] + '•' * 8)
        self.assertNotIn(CUSTOM_KEY, r.text)
        with closing(sqlite3.connect(self.path)) as db:
            row = db.execute('SELECT encrypted_key FROM account_credentials '
                             'WHERE username = ? AND provider = ?', ('teacher', 'custom')).fetchone()
        self.assertIsNotNone(row)
        self.assertNotIn(CUSTOM_KEY.encode(), row[0])
        self.assertNotIn(BASE_URL.encode(), row[0])
        # Saving never contacts any model service.
        self.assertEqual(self.requests, [])

    async def test_saving_requires_a_model_with_text_input(self):
        await self.login()
        r = await self.save([{'id': 'gpt-x', 'input': ['image']}])
        self.assertEqual((r.status_code, r.json()['detail']), (400, MODELS_MESSAGE))

    async def test_saving_without_a_key_reuses_the_saved_one(self):
        await self.login()
        self.assertEqual((await self.save()).status_code, 200)
        r = await self.save([{'id': 'gpt-y', 'input': ['text', 'image']}], key='')
        self.assertEqual(r.status_code, 200, r.text)
        custom = r.json()['custom']
        self.assertEqual([m['id'] for m in custom['models']], ['gpt-y'])
        self.assertEqual(custom['masked'], CUSTOM_KEY[:6] + '•' * 8)
        # The stored key still authenticates against the same service.
        self.assertEqual((await self.client.post('/provider/custom/test', json={})).json()['ok'], True)

    async def test_a_changed_base_url_never_reuses_the_saved_key(self):
        await self.login()
        self.assertEqual((await self.save()).status_code, 200)
        r = await self.client.post('/provider/custom/models',
                                   json={'baseUrl': 'https://other.example.com/v1'})
        self.assertEqual((r.status_code, r.json()['detail']), (400, '接口地址已更改，请重新输入密钥。'))
        self.assertEqual(self.requests, [])
        r = await self.save(baseUrl='https://other.example.com/v1', key='')
        self.assertEqual((r.status_code, r.json()['detail']), (400, '接口地址已更改，请重新输入密钥。'))
        with closing(sqlite3.connect(self.path)) as db:
            blob = db.execute('SELECT encrypted_key FROM account_credentials '
                              'WHERE username = ? AND provider = ?', ('teacher', 'custom')).fetchone()[0]
        self.assertNotIn(b'other.example.com', blob)

    async def test_short_custom_key_is_accepted_and_masked(self):
        await self.login()
        r = await self.save(key=secret_envelope('abc'))
        self.assertEqual(r.status_code, 200, r.text)
        self.assertEqual(r.json()['custom']['masked'], 'a' + '•' * 8)

    async def test_model_catalogue_uses_declared_capabilities_without_network(self):
        await self.login()
        await self.use_custom([{'id': 'gpt-x', 'name': 'GPT X', 'input': ['text', 'image']}])
        before = len(self.requests)
        r = await self.client.get('/models')
        self.assertEqual(r.status_code, 200, r.text)
        models = r.json()['models']
        self.assertEqual([m['id'] for m in models], ['gpt-x'])
        self.assertEqual(models[0]['capabilities'], {'images': True, 'files': False})
        self.assertEqual(models[0]['levels'], [])
        self.assertIsNone(models[0]['contextWindow'])
        self.assertEqual(len(self.requests), before)

    async def test_generation_targets_the_custom_endpoint_with_an_openai_body(self):
        await self.login()
        await self.use_custom()
        view = await self.run_job()
        self.assertEqual(view['state'], 'completed', view)
        request = self.requests[-1]
        self.assertEqual(str(request.url), BASE_URL + '/chat/completions')
        self.assertEqual(request.headers['Authorization'], 'Bearer ' + CUSTOM_KEY)
        body = json.loads(request.content)
        self.assertEqual(body['model'], 'gpt-x')
        self.assertTrue(body['stream'])
        for field in ('thinking', 'reasoning_effort', 'stream_options'):
            self.assertNotIn(field, body)
        self.assertNotIn(CUSTOM_KEY, view['answer'])

    async def test_attachments_are_inlined_as_openai_content_blocks(self):
        await self.login()
        await self.use_custom()
        text = await self.client.post('/attachments', json={
            'name': 'note.txt', 'data': base64.b64encode('课堂笔记'.encode('utf-8')).decode()})
        image = await self.client.post('/attachments', json={
            'name': 'pic.png', 'data': base64.b64encode(b'\x89PNG\r\n\x1a\n' + b'0' * 16).decode()})
        self.assertEqual((text.status_code, image.status_code), (201, 201))
        view = await self.run_job(attachments=[text.json()['id'], image.json()['id']])
        self.assertEqual(view['state'], 'completed', view)
        blocks = json.loads(self.requests[-1].content)['messages'][-1]['content']
        self.assertEqual([block['type'] for block in blocks], ['text', 'file', 'image_url'])
        self.assertEqual(blocks[1]['file']['filename'], 'note.txt')
        self.assertTrue(blocks[1]['file']['file_data'].startswith('data:text/plain;base64,'))
        self.assertTrue(blocks[2]['image_url']['url'].startswith('data:image/png;base64,'))
        self.assertFalse(any(request.url.path.endswith('/files') for request in self.requests))

    async def test_undeclared_capability_is_refused_before_any_request(self):
        await self.login()
        await self.use_custom([{'id': 'gpt-x', 'input': ['text']}])
        image = await self.client.post('/attachments', json={
            'name': 'pic.png', 'data': base64.b64encode(b'\x89PNG\r\n\x1a\n' + b'0' * 16).decode()})
        self.assertEqual(image.status_code, 201)
        before = len(self.requests)
        r = await self.client.post('/jobs', json={'mode': 'quiz', 'prompt': '出一道题', 'model': 'gpt-x',
                                                  'effort': 'none',
                                                  'attachments': [{'id': image.json()['id']}]})
        self.assertEqual((r.status_code, r.json()['detail']), (422, '当前模型不支持图片输入。'))
        self.assertEqual(len(self.requests), before)

    async def test_switching_requires_a_configured_target_and_survives_relogin(self):
        await self.login()
        r = await self.client.post('/provider/select', json={'provider': 'custom'})
        self.assertEqual((r.status_code, r.json()['detail']), (409, '请先配置自定义提供商。'))
        r = await self.client.post('/provider/select', json={'provider': 'deepseek'})
        self.assertEqual((r.status_code, r.json()['detail']), (409, '请先配置 DeepSeek 密钥。'))
        self.assertEqual((await self.save()).status_code, 200)
        self.assertEqual((await self.client.post('/provider/select', json={'provider': 'custom'})).json()['active'],
                         'custom')
        await self.start()
        await self.login()
        status = await self.status()
        self.assertEqual((status['active'], status['custom']['configured']), ('custom', True))

    async def test_removal_falls_back_to_deepseek_and_leaves_a_tombstone(self):
        await self.login()
        await self.use_custom()
        r = await self.client.request('DELETE', '/provider/custom', json={'password': password_envelope()})
        self.assertEqual(r.status_code, 200, r.text)
        body = r.json()
        self.assertEqual((body['active'], body['custom']['configured']), ('deepseek', False))
        with closing(sqlite3.connect(self.path)) as db:
            row = db.execute('SELECT encrypted_key FROM account_credentials '
                             'WHERE username = ? AND provider = ?', ('teacher', 'custom')).fetchone()
        self.assertEqual(row, (None,))
        await self.start()
        await self.login()
        status = await self.status()
        self.assertEqual((status['active'], status['custom']['configured']), ('deepseek', False))

    async def test_connection_test_reports_the_service_model_count(self):
        await self.login()
        self.assertEqual((await self.save()).status_code, 200)
        r = await self.client.post('/provider/custom/test', json={})
        self.assertEqual((r.status_code, r.json()['ok'], r.json()['models']), (200, True, 2))

    async def test_provider_errors_are_custom_and_never_echo_the_key(self):
        await self.login()
        await self.use_custom()
        self.chat_status = 401
        view = await self.run_job()
        self.assertEqual(view['state'], 'failed')
        self.assertEqual(view['error'], '密钥无效，请检查自定义提供商配置。')
        self.assertNotIn(CUSTOM_KEY, json.dumps(view, ensure_ascii=False))
