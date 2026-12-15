import asyncio
import json
import sys
import unittest
from pathlib import Path
from time import monotonic
from uuid import uuid4

import httpx

from backend.agent import MODEL, Scheduler
from backend.api import create_app
from backend.vault import Vault, dpapi

KEY = b'fake-unit-test-key'
SESSION = {'X-FinEdu-Session': 'test-session'}
PROMPT = {'mode': 'quiz', 'prompt': '生成一道小学算术题'}


class MemoryVault:
    saved = None

    def load(self):
        return self.saved

    def replace(self, key, remember):
        self.saved = key if remember else None


class ServiceTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.vault = MemoryVault()
        self.requests = []
        self.release = asyncio.Event()
        self.code = 200

        async def provider(request):
            self.requests.append(request)
            await self.release.wait()
            return httpx.Response(self.code, json={'choices': [{'message': {'content': '答案 ' + KEY.decode()}}]})

        api = create_app('test-session', self.vault, httpx.MockTransport(provider))
        await self.enterAsyncContext(api.router.lifespan_context(api))
        self.client = await self.enterAsyncContext(httpx.AsyncClient(
            base_url='http://test', transport=httpx.ASGITransport(app=api), headers=SESSION))

    async def configure(self):
        r = await self.client.put('/credential?remember=true', content=dpapi(KEY, decrypt=False))
        self.assertEqual(r.status_code, 200)
        self.assertNotIn(KEY, r.content)
        self.assertTrue(r.json()['remembered'])

    async def submit(self):
        r = await self.client.post('/jobs', json=PROMPT)
        self.assertEqual(r.status_code, 202)
        return '/jobs/' + r.json()['id']

    async def test_gate_and_validation(self):
        self.assertEqual((await self.client.get('/status', headers={'X-FinEdu-Session': ''})).status_code, 403)
        self.assertEqual((await self.client.get('/status', headers={'Origin': 'http://test'})).status_code, 403)
        self.assertEqual((await self.client.post('/jobs', json=PROMPT)).status_code, 409)
        for body in [KEY, dpapi(KEY + b'\n', decrypt=False), KEY * 500]:
            r = await self.client.put('/credential', content=body)
            self.assertIn(r.status_code, [400, 413])
            self.assertNotIn(KEY, r.content)
        r = await self.client.post('/jobs', json={'mode': KEY.decode(), 'prompt': '  '})
        self.assertEqual(r.status_code, 422)
        self.assertNotIn(KEY, r.content)

    async def test_credentials_and_provider_contract(self):
        await self.configure()
        self.assertEqual(self.vault.saved, KEY)
        self.release.set()
        path = await self.submit()
        answer = await self.client.get(path)
        self.assertEqual(answer.json()['state'], 'completed')
        self.assertNotIn(KEY, answer.content)
        req = self.requests[0]
        self.assertEqual(req.headers['Authorization'], 'Bearer ' + KEY.decode())
        self.assertEqual(str(req.url), 'https://api.deepseek.com/chat/completions')
        self.assertEqual(json.loads(req.content)['model'], MODEL)
        self.assertEqual(json.loads(req.content)['messages'][-1]['content'], PROMPT['prompt'])
        self.assertNotIn(KEY, (await self.client.get('/status')).content)
        self.assertEqual((await self.client.delete('/credential')).json()['configured'], False)
        self.assertIsNone(self.vault.saved)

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
        r = await self.client.put('/credential', content=dpapi(b'new-testing-key', decrypt=False))
        self.assertFalse(r.json()['remembered'])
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

    async def test_timeout_and_early_cancel(self):
        async def blocked(request):
            await self.release.wait()

        async with httpx.AsyncClient(transport=httpx.MockTransport(blocked)) as client:
            pool = Scheduler(client, parallel=1, waiting=0, timeout=0.02)
            first = pool.submit(KEY, 'quiz', 'test')
            await pool.cancel(first)
            self.assertEqual(first.state, 'cancelled')
            job = pool.submit(KEY, 'quiz', 'test')
            await asyncio.wait_for(job.task, 1)
            self.assertEqual(job.state, 'failed')
            self.assertIn('超时', job.error)
            job.finished = monotonic() - 1801
            pool.prune()
            self.assertNotIn(job.id, pool.jobs)


@unittest.skipUnless(sys.platform == 'win32', 'Windows DPAPI only')
class VaultTests(unittest.TestCase):
    def test_encrypted_round_trip_and_forget(self):
        path = Path(__file__).parent / (uuid4().hex + '.dpapi')
        self.addCleanup(path.unlink, missing_ok=True)
        store = Vault(path)
        store.replace(KEY, True)
        self.assertNotIn(KEY, path.read_bytes())
        self.assertEqual(Vault(path).load(), KEY)
        store.replace(None, False)
        self.assertFalse(path.exists())
