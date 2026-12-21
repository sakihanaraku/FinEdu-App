import asyncio
import json
import os
import sys
import tempfile
import unittest
from pathlib import Path
from time import monotonic
from unittest import mock
from uuid import uuid4

import httpx

from backend.accounts import AccountStore
from backend.agent import (REASONING_CLIPPED, REASONING_LIMIT, AgentError, Generation, Scheduler,
                           list_models)
from backend.api import SECRET_ENV, create_app
from backend.suggestion import SUGGESTION_POLICY
from backend.vault import Vault, dpapi

KEY = b'fake-unit-test-key'
PASSWORD = 'teacher'


def masked(key: bytes) -> str:
    return key[:6].decode() + '•' * 8
SESSION = {'X-FinEdu-Session': 'test-session'}
PROMPT = {'mode': 'quiz', 'prompt': '生成一道小学算术题', 'model': 'test-text-model', 'effort': 'none'}
SYSTEM_SUFFIX = '优先用清晰的中文 Markdown（小标题、列表、表格、代码块）作答，数学公式使用 LaTeX（行内用 $...$，独立公式用 $$...$$）。对不确定的信息明确说明。'
MULTI_TURN_NOTE = '这是多轮对话：请结合上文回答当前问题，不要重复已经讲过的内容。'
TUTOR_SYSTEM = ('你是教师的备课讨论伙伴。围绕教师当前的问题，结合学段、学情和教学目标，'
                '给出可操作的课堂建议，说明不同教法的取舍。必要时追问关键信息，未要求时不必展开成整份教案。'
                + SYSTEM_SUFFIX + MULTI_TURN_NOTE + '\n\n' + SUGGESTION_POLICY)
QUIZ_SYSTEM = ('你是命题老师。按指定学段和难度出题，先给全部题目，随后单独列出参考答案、解析和对应知识点。'
               + SYSTEM_SUFFIX + '\n\n' + SUGGESTION_POLICY)
GENERIC_422 = '请检查任务类型、输入长度、对话历史及所选模型参数。'


class MemoryVault:
    saved = None

    def load(self, entropy):
        return self.saved

    def replace(self, key, entropy):
        self.saved = key


async def sign_in(client, key=KEY):
    """Sign the demo teacher account in with its DeepSeek key, then attach the token."""
    envelope = dpapi(PASSWORD.encode('utf-16-le'), decrypt=False)
    with mock.patch.dict(os.environ):
        if key is None:
            os.environ.pop(SECRET_ENV, None)
        else:
            os.environ[SECRET_ENV] = key.decode()
        r = await client.post('/auth/login?username=teacher', content=envelope)
    if r.status_code != 200:
        raise AssertionError(f'sign-in failed: {r.status_code} {r.text}')
    client.headers['X-FinEdu-Auth'] = r.json()['token']


class ServiceTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.folder = tempfile.TemporaryDirectory()
        self.addCleanup(self.folder.cleanup)
        self.account_path = Path(self.folder.name) / 'account.sqlite3'
        self.vault = MemoryVault()
        self.key = KEY
        self.requests = []
        self.release = asyncio.Event()
        self.code = 200
        self.catalog_code = 200
        self.effort = {'supported_levels': ['low', 'high', 'max'], 'default_level': 'high'}
        self.reasoning = None

        async def provider(request):
            if request.url.path == '/models':
                self.assertEqual(str(request.url), 'https://api.deepseek.com/models')
                self.assertEqual(request.headers['Authorization'], 'Bearer ' + self.key.decode())
                return httpx.Response(self.catalog_code, json={'object': 'list', 'data': [
                    {'id': 'test-reasoning-model', 'name': 'Test Reasoning', 'context_window': 1048576,
                     'max_output_tokens': 393216, 'input_modalities': ['text'],
                     'output_modalities': ['text'],
                     'effort': self.effort},
                    {'id': 'test-text-model', 'name': 'Test Text', 'input_modalities': ['text'],
                     'output_modalities': ['text']},
                    {'id': 'not-text', 'output_modalities': ['audio']},
                    {'id': 'missing-fields'},
                ]})
            self.requests.append(request)
            await self.release.wait()
            message = {'content': '答案 ' + KEY.decode()}
            if self.reasoning is not None:
                message['reasoning_content'] = self.reasoning
            return httpx.Response(self.code, json={'choices': [{'message': message}]})

        api = create_app('test-session', self.vault, httpx.MockTransport(provider),
                         AccountStore(self.account_path))
        await self.enterAsyncContext(api.router.lifespan_context(api))
        self.client = await self.enterAsyncContext(httpx.AsyncClient(
            base_url='http://test', transport=httpx.ASGITransport(app=api), headers=SESSION))

    async def sign_in(self, key=KEY):
        if key is not None:
            self.key = key
        await sign_in(self.client, key)

    async def configure(self, key=KEY):
        await self.sign_in(key)
        self.assertEqual((await self.client.get('/models')).status_code, 200)

    async def submit(self):
        r = await self.client.post('/jobs', json=PROMPT)
        self.assertEqual(r.status_code, 202)
        return '/jobs/' + r.json()['id']

    async def wait_completed(self, path):
        for _ in range(500):
            payload = (await self.client.get(path)).json()
            if payload['state'] in ('completed', 'failed', 'cancelled'):
                return payload
            await asyncio.sleep(0.005)
        self.fail('job did not finish')

    async def test_gate_and_validation(self):
        self.assertEqual((await self.client.get('/status', headers={'X-FinEdu-Session': ''})).status_code, 403)
        self.assertEqual((await self.client.get('/status', headers={'Origin': 'http://test'})).status_code, 403)
        self.assertEqual((await self.client.get('/models', headers={'Origin': 'http://test'})).status_code, 403)
        self.assertEqual((await self.client.get('/models')).status_code, 401)
        await self.sign_in(None)
        self.assertEqual((await self.client.get('/models')).status_code, 409)
        self.assertEqual((await self.client.post('/jobs', json=PROMPT)).status_code, 409)
        # The key dialog is gone: no HTTP route configures the DeepSeek key any more.
        self.assertEqual((await self.client.put('/credential', content=KEY)).status_code, 404)
        r = await self.client.post('/jobs', json={'mode': KEY.decode(), 'prompt': '  '})
        self.assertEqual(r.status_code, 422)
        self.assertEqual(r.json()['detail'], GENERIC_422)
        self.assertNotIn(KEY, r.content)

    async def test_credentials_and_provider_contract(self):
        await self.configure()
        # Environment keys are session-only and are never sealed to the vault.
        self.assertIsNone(self.vault.saved)
        self.release.set()
        path = await self.submit()
        answer = await self.client.get(path)
        self.assertEqual(answer.json()['state'], 'completed')
        self.assertNotIn(KEY, answer.content)
        req = self.requests[0]
        self.assertEqual(req.headers['Authorization'], 'Bearer ' + KEY.decode())
        self.assertEqual(str(req.url), 'https://api.deepseek.com/chat/completions')
        self.assertEqual(json.loads(req.content)['model'], PROMPT['model'])
        self.assertNotIn('max_tokens', json.loads(req.content))
        self.assertNotIn('reasoning_effort', json.loads(req.content))
        self.assertEqual(json.loads(req.content)['thinking'], {'type': 'disabled'})
        self.assertEqual(json.loads(req.content)['messages'][-1]['content'], PROMPT['prompt'])
        self.assertNotIn(KEY, (await self.client.get('/status')).content)
        # Signing out drops the key from memory; without the environment variable or a database
        # credential the next login has no key.
        self.assertEqual((await self.client.delete('/auth/logout')).json(), {'authenticated': False})
        self.assertEqual((await self.client.get('/status')).status_code, 401)
        await self.sign_in(None)
        self.assertEqual((await self.client.get('/status')).json(),
                         {'configured': False, 'loadError': False, 'stored': False, 'masked': None,
                          'source': 'none', 'updatedAt': None, 'demo': True})

    async def test_model_catalog_and_generation_options(self):
        await self.configure()
        catalog = await self.client.get('/models')
        self.assertEqual(catalog.status_code, 200)
        first, second = catalog.json()['models']
        self.assertEqual([first['id'], second['id']], ['test-reasoning-model', 'test-text-model'])
        self.assertEqual(first['levels'], ['low', 'high', 'max'])
        self.assertEqual(first['defaultLevel'], 'high')
        self.assertEqual(first['limit'], 393216)
        self.assertEqual(second['levels'], [])
        self.assertIsNone(second['limit'])
        self.assertEqual((await self.client.post('/jobs', json={**PROMPT, 'model': 'unlisted'})).status_code, 409)
        self.assertEqual((await self.client.post('/jobs', json={**PROMPT, 'effort': 'max'})).status_code, 422)
        self.assertEqual(self.requests, [])
        self.release.set()
        r = await self.client.post('/jobs', json={
            **PROMPT, 'model': first['id'], 'effort': 'max'})
        self.assertEqual(r.status_code, 202)
        self.assertEqual((await self.client.get('/jobs/' + r.json()['id'])).json()['state'], 'completed')
        body = json.loads(self.requests[-1].content)
        self.assertEqual((body['model'], body['reasoning_effort'], body['max_tokens']),
                         (first['id'], 'max', 393216))
        self.assertEqual(body['thinking'], {'type': 'enabled'})

    async def test_model_catalog_requires_text_input_and_output_modalities(self):
        async def catalog(data):
            async def provider(request):
                return httpx.Response(200, json={'data': data})

            async with httpx.AsyncClient(transport=httpx.MockTransport(provider)) as client:
                return await list_models(client, KEY)

        models = await catalog([
            {'id': 'valid', 'input_modalities': ['image', 'text'], 'output_modalities': ['text']},
            {'id': 'missing-fields'},
            {'id': 'missing-input', 'output_modalities': ['text']},
            {'id': 'missing-output', 'input_modalities': ['text']},
            {'id': 'input-not-list', 'input_modalities': 'text', 'output_modalities': ['text']},
            {'id': 'output-not-list', 'input_modalities': ['text'], 'output_modalities': {'text': True}},
            {'id': 'image-only', 'input_modalities': ['image'], 'output_modalities': ['text']},
            {'id': 'audio-output', 'input_modalities': ['text'], 'output_modalities': ['audio']},
        ])
        self.assertEqual(list(models), ['valid'])
        self.assertEqual(models['valid'].name, 'valid')
        with self.assertRaises(AgentError) as caught:
            await catalog([
                {'id': 'missing-fields'},
                {'id': 'image-only', 'input_modalities': ['image'], 'output_modalities': ['audio']},
            ])
        self.assertEqual(str(caught.exception), '未找到可用的文本模型，请刷新重试。')

    async def test_effort_levels_follow_provider_on_refresh(self):
        await self.configure()
        self.release.set()
        request = {**PROMPT, 'model': 'test-reasoning-model'}
        for missing in ('none', 'medium'):
            r = await self.client.post('/jobs', json={**request, 'effort': missing})
            self.assertEqual(r.status_code, 422)
        self.assertEqual(self.requests, [])

        self.effort = {'supported_levels': ['custom', 'none', 'custom', 'low'], 'default_level': 'none'}
        model = (await self.client.get('/models')).json()['models'][0]
        self.assertEqual(model['levels'], ['custom', 'none', 'low'])
        self.assertEqual(model['defaultLevel'], 'none')
        for level in ('custom', 'none'):
            r = await self.client.post('/jobs', json={**request, 'effort': level})
            self.assertEqual(r.status_code, 202)
            result = await self.wait_completed('/jobs/' + r.json()['id'])
            self.assertEqual(result['state'], 'completed')
            body = json.loads(self.requests[-1].content)
            if level == 'none':
                self.assertEqual(body['thinking'], {'type': 'disabled'})
                self.assertNotIn('reasoning_effort', body)
            else:
                self.assertEqual(body['reasoning_effort'], level)

        self.effort = {'supported_levels': ['only'], 'default_level': 'obsolete'}
        model = (await self.client.get('/models')).json()['models'][0]
        self.assertEqual(model['levels'], ['only'])
        self.assertIsNone(model['defaultLevel'])
        self.assertEqual((await self.client.post('/jobs', json=request)).status_code, 422)

    async def test_tutor_history_messages(self):
        await self.configure()
        self.release.set()
        # The tutor system prompt always describes a conversation, even on the first turn.
        r = await self.client.post('/jobs', json={**PROMPT, 'mode': 'tutor', 'prompt': '什么是复利？'})
        self.assertEqual(r.status_code, 202)
        self.assertEqual((await self.wait_completed('/jobs/' + r.json()['id']))['state'], 'completed')
        self.assertEqual(json.loads(self.requests[-1].content)['messages'], [
            {'role': 'system', 'content': TUTOR_SYSTEM},
            {'role': 'user', 'content': '什么是复利？'},
        ])
        history = [
            {'role': 'user', 'content': '什么是复利？'},
            {'role': 'assistant', 'content': '复利是利息也参与计息。'},
        ]
        r = await self.client.post('/jobs', json={
            **PROMPT, 'mode': 'tutor', 'prompt': '能举个例子吗？', 'history': history})
        self.assertEqual(r.status_code, 202)
        self.assertEqual((await self.wait_completed('/jobs/' + r.json()['id']))['state'], 'completed')
        self.assertEqual(json.loads(self.requests[-1].content)['messages'], [
            {'role': 'system', 'content': TUTOR_SYSTEM},
            {'role': 'user', 'content': '什么是复利？'},
            {'role': 'assistant', 'content': '复利是利息也参与计息。'},
            {'role': 'user', 'content': '能举个例子吗？'},
        ])

    async def test_multi_turn_keeps_generation_options(self):
        await self.configure()
        self.release.set()
        history = [
            {'role': 'user', 'content': '第一问'},
            {'role': 'assistant', 'content': '第一答'},
        ]
        r = await self.client.post('/jobs', json={
            **PROMPT, 'mode': 'tutor', 'model': 'test-reasoning-model', 'effort': 'max',
            'prompt': '第二问', 'history': history})
        self.assertEqual(r.status_code, 202)
        self.assertEqual((await self.wait_completed('/jobs/' + r.json()['id']))['state'], 'completed')
        body = json.loads(self.requests[-1].content)
        self.assertEqual((body['model'], body['reasoning_effort'], body['max_tokens']),
                         ('test-reasoning-model', 'max', 393216))
        self.assertEqual(body['thinking'], {'type': 'enabled'})
        self.assertEqual(body['messages'], [
            {'role': 'system', 'content': TUTOR_SYSTEM},
            {'role': 'user', 'content': '第一问'},
            {'role': 'assistant', 'content': '第一答'},
            {'role': 'user', 'content': '第二问'},
        ])

    async def test_single_turn_non_tutor_body_unchanged(self):
        await self.configure()
        self.release.set()
        path = await self.submit()
        self.assertEqual((await self.wait_completed(path))['state'], 'completed')
        self.assertEqual(json.loads(self.requests[-1].content), {
            'model': PROMPT['model'],
            'thinking': {'type': 'disabled'},
            'stream': True,
            'stream_options': {'include_usage': True},
            'messages': [
                {'role': 'system', 'content': QUIZ_SYSTEM},
                {'role': 'user', 'content': PROMPT['prompt']},
            ],
        })

    async def test_invalid_history_is_rejected_generically(self):
        await self.configure()
        bad_histories = [
            'not-a-list',
            {'role': 'user', 'content': 'hi'},
            ['not-an-object'],
            [{'role': 'system', 'content': 'hi'}],
            [{'role': 'tool', 'content': 'hi'}],
            [{'role': 'user'}],
            [{'role': 'user', 'content': ''}],
            [{'role': 'assistant', 'content': 'x' * 8001}],
        ]
        for history in bad_histories:
            r = await self.client.post('/jobs', json={
                **PROMPT, 'mode': 'tutor', 'history': history})
            self.assertEqual(r.status_code, 422, history)
            self.assertEqual(r.json()['detail'], GENERIC_422)
        self.assertEqual(self.requests, [])

    async def test_history_char_budget(self):
        await self.configure()
        self.release.set()
        exactly = [{'role': 'user', 'content': 'a' * 8000},
                   {'role': 'assistant', 'content': 'b' * 8000},
                   {'role': 'user', 'content': 'c' * 4000}]
        r = await self.client.post('/jobs', json={
            **PROMPT, 'mode': 'tutor', 'prompt': 'd' * 8000, 'history': exactly})
        self.assertEqual(r.status_code, 202)
        self.assertEqual((await self.wait_completed('/jobs/' + r.json()['id']))['state'], 'completed')
        over = [{**exactly[0]}, {**exactly[1]}, {'role': 'user', 'content': 'c' * 4001}]
        r = await self.client.post('/jobs', json={
            **PROMPT, 'mode': 'tutor', 'prompt': 'd' * 8000, 'history': over})
        self.assertEqual((r.status_code, r.json()['detail']), (422, '对话上下文过长，请新建对话。'))
        self.assertEqual(len(self.requests), 1)

    async def test_history_item_limit(self):
        await self.configure()
        history = [{'role': 'user' if i % 2 == 0 else 'assistant', 'content': f'第{i}条'}
                   for i in range(25)]
        r = await self.client.post('/jobs', json={
            **PROMPT, 'mode': 'tutor', 'prompt': '继续', 'history': history})
        self.assertEqual((r.status_code, r.json()['detail']), (422, GENERIC_422))
        self.assertEqual(self.requests, [])
        self.release.set()
        r = await self.client.post('/jobs', json={
            **PROMPT, 'mode': 'tutor', 'prompt': '继续', 'history': history[:24]})
        self.assertEqual(r.status_code, 202)
        self.assertEqual((await self.wait_completed('/jobs/' + r.json()['id']))['state'], 'completed')

    async def test_post_body_byte_cap(self):
        await self.configure()
        self.release.set()
        payload = json.dumps({**PROMPT, 'mode': 'tutor', 'prompt': '继续',
                              'history': [{'role': 'user', 'content': '你好'}]}).encode()
        headers = {'Content-Type': 'application/json'}
        r = await self.client.post('/jobs', content=payload + b' ' * (200_000 - len(payload)),
                                   headers=headers)
        self.assertEqual(r.status_code, 202)
        self.assertEqual((await self.wait_completed('/jobs/' + r.json()['id']))['state'], 'completed')
        r = await self.client.post('/jobs', content=payload + b' ' * (200_001 - len(payload)),
                                   headers=headers)
        self.assertEqual((r.status_code, r.json()['detail']), (413, '请求大小无效。'))
        self.assertEqual(len(self.requests), 1)

    async def test_catalog_error_and_key_rotation(self):
        await self.configure()
        self.catalog_code = 401
        r = await self.client.get('/models')
        self.assertEqual((r.status_code, r.json()['detail']), (502, '密钥无效，请检查环境变量后重启。'))
        self.assertNotIn(KEY, r.content)
        await self.sign_in(b'new-testing-key')
        self.assertEqual((await self.client.post('/jobs', json=PROMPT)).status_code, 409)
        self.assertEqual(self.requests, [])

    async def test_queue_and_rotation(self):
        await self.configure()
        paths = [await self.submit() for _ in range(15)]
        self.assertEqual(len(self.requests), 3)
        self.assertEqual((await self.client.post('/jobs', json=PROMPT)).status_code, 429)
        self.assertEqual((await self.client.get(paths[5])).json()['state'], 'queued')
        for path in [paths[5], paths[0]]:
            self.assertEqual((await self.client.delete(path)).json()['state'], 'cancelled')
        self.assertEqual(len(self.requests), 4)
        paths.append(await self.submit())
        await self.sign_in(b'new-testing-key')
        self.assertIsNone(self.vault.saved)
        for path in paths:
            self.assertEqual((await self.client.get(path)).json()['state'], 'cancelled')

    async def test_upstream_error_does_not_echo(self):
        await self.configure()
        self.code = 401
        self.release.set()
        r = await self.client.get(await self.submit())
        self.assertEqual(r.json()['state'], 'failed')
        self.assertNotIn(KEY, r.content)

    async def test_reasoning_passthrough_is_redacted(self):
        await self.configure()
        self.release.set()
        self.reasoning = '先看题目，再把 ' + KEY.decode() + ' 代进去。\n\n第二步：核对单位。'
        payload = await self.wait_completed(await self.submit())
        self.assertEqual(payload['state'], 'completed')
        self.assertEqual(payload['reasoning'], '先看题目，再把 [已隐藏] 代进去。\n\n第二步：核对单位。')
        self.assertEqual(payload['answer'], '答案 [已隐藏]')

    async def test_reasoning_is_bounded_and_optional(self):
        await self.configure()
        self.release.set()
        # A model without a thinking chain reports an empty string, never a missing field.
        payload = await self.wait_completed(await self.submit())
        self.assertEqual(payload['reasoning'], '')
        self.reasoning = '思' * (REASONING_LIMIT + 500)
        payload = await self.wait_completed(await self.submit())
        self.assertEqual(payload['reasoning'],
                         '思' * REASONING_LIMIT + REASONING_CLIPPED)
        # Non-string payloads from the provider must not reach the API.
        self.reasoning = 42
        payload = await self.wait_completed(await self.submit())
        self.assertEqual(payload['reasoning'], '')

    async def test_timeout_and_early_cancel(self):
        async def blocked(request):
            await self.release.wait()

        async with httpx.AsyncClient(transport=httpx.MockTransport(blocked)) as client:
            pool = Scheduler(client, parallel=1, waiting=0, timeout=0.02)
            options = Generation(PROMPT['model'], 'none', None)
            first = pool.submit(KEY, 'quiz', 'test', options)
            await pool.cancel(first)
            self.assertEqual(first.state, 'cancelled')
            job = pool.submit(KEY, 'quiz', 'test', options)
            await asyncio.wait_for(job.task, 1)
            self.assertEqual(job.state, 'failed')
            self.assertIn('超时', job.error)
            job.finished = monotonic() - 1801
            pool.prune()
            self.assertNotIn(job.id, pool.jobs)

    async def test_framing_and_size_guards(self):
        r = await self.client.get('/status', headers={'Origin': 'http://test'})
        self.assertEqual((r.status_code, r.headers.get('Cache-Control')), (403, 'no-store'))
        r = await self.client.put('/auth/state', headers={'Transfer-Encoding': 'chunked'}, content=b'{}')
        self.assertEqual((r.status_code, r.headers.get('Cache-Control')), (413, 'no-store'))
        # Transfer-Encoding overrides Content-Length at the HTTP layer; a small declared length
        # must not let a chunked body reach the handlers.
        r = await self.client.post('/jobs', headers={'Transfer-Encoding': 'chunked', 'Content-Length': '10'},
                                   content=b'{}')
        self.assertEqual(r.status_code, 413)
        r = await self.client.post('/jobs', content=b'x' * 200_001)
        self.assertEqual(r.status_code, 413)

    async def test_storage_failure_does_not_cost_the_session_its_key(self):
        await self.configure()
        self.release.set()
        path = await self.submit()
        self.assertEqual((await self.client.get(path)).json()['state'], 'completed')

        def broken_replace(key, entropy):
            raise OSError('disk full')

        self.vault.replace = broken_replace
        await self.sign_in(b'new-testing-key')
        # The session keeps working, but the UI must not claim the key was sealed.
        self.assertEqual((await self.client.get('/status')).json(),
                         {'configured': True, 'loadError': False, 'stored': False,
                          'masked': masked(b'new-testing-key'), 'source': 'environment',
                          'updatedAt': None, 'demo': True})
        self.assertEqual((await self.client.get('/models')).status_code, 200)
        second = await self.submit()
        self.assertEqual((await self.client.get(second)).json()['state'], 'completed')
        self.assertEqual(self.requests[-1].headers['Authorization'], 'Bearer new-testing-key')

    async def test_environment_key_is_sealed_per_account(self):
        await self.sign_in(KEY)
        # Environment keys are session-only: they are never sealed to the vault or database.
        self.assertIsNone(self.vault.saved)
        self.assertEqual((await self.client.get('/status')).json(),
                         {'configured': True, 'loadError': False, 'stored': False,
                          'masked': masked(KEY), 'source': 'environment', 'updatedAt': None, 'demo': True})
        # Without the variable there is no stored key to unseal.
        await self.sign_in(None)
        self.assertEqual((await self.client.get('/status')).json(),
                         {'configured': False, 'loadError': False, 'stored': False, 'masked': None,
                          'source': 'none', 'updatedAt': None, 'demo': True})
        # An unusable environment value is refused instead of being stored.
        with mock.patch.dict(os.environ, {SECRET_ENV: 'short'}):
            r = await self.client.post('/auth/login?username=teacher',
                                       content=dpapi(PASSWORD.encode('utf-16-le'), decrypt=False))
        self.assertEqual(r.status_code, 200)
        self.client.headers['X-FinEdu-Auth'] = r.json()['token']
        self.assertEqual((await self.client.get('/status')).json(),
                         {'configured': False, 'loadError': True, 'stored': False, 'masked': None,
                          'source': 'none', 'updatedAt': None, 'demo': True})
        self.assertIsNone(self.vault.saved)

    async def test_unsealable_secret_reports_load_error(self):
        class BrokenVault:
            def load(self, entropy):
                raise ValueError('vault too large')

            def replace(self, key, entropy):
                raise AssertionError('replace must not run')

        api = create_app('test-session', BrokenVault(), httpx.MockTransport(None),
                         AccountStore(Path(self.folder.name) / 'other.sqlite3'))
        async with api.router.lifespan_context(api):
            async with httpx.AsyncClient(base_url='http://test', transport=httpx.ASGITransport(app=api),
                                         headers=SESSION) as client:
                await sign_in(client, None)
                status = (await client.get('/status')).json()
                self.assertEqual(status, {'configured': False, 'loadError': True, 'stored': False,
                                          'masked': None, 'source': 'none', 'updatedAt': None, 'demo': True})


@unittest.skipUnless(sys.platform == 'win32', 'Windows DPAPI only')
class VaultTests(unittest.TestCase):
    def test_secret_needs_the_account_entropy(self):
        path = Path(__file__).parent / (uuid4().hex + '.dpapi')
        self.addCleanup(path.unlink, missing_ok=True)
        entropy = b'account-derived-entropy'
        store = Vault(path)
        store.replace(KEY, entropy)
        self.assertNotIn(KEY, path.read_bytes())
        self.assertEqual(Vault(path).load(entropy), KEY)
        # Without the password-derived entropy the blob stays sealed, even for the same user.
        with self.assertRaises(OSError):
            Vault(path).load(b'other-entropy')
        store.replace(None, entropy)
        self.assertFalse(path.exists())
        self.assertIsNone(Vault(path).load(entropy))

    def test_unreadable_files_raise(self):
        path = Path(__file__).parent / (uuid4().hex + '.dpapi')
        self.addCleanup(path.unlink, missing_ok=True)
        path.write_bytes(b'x' * 20_000)
        with self.assertRaises(ValueError):
            Vault(path).load(b'entropy')
        path.write_bytes(b'not-a-dpapi-blob')
        with self.assertRaises(OSError):
            Vault(path).load(b'entropy')
