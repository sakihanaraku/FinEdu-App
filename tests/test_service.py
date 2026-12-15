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

    async def test_framing_and_size_guards(self):
        r = await self.client.get('/status', headers={'Origin': 'http://test'})
        self.assertEqual((r.status_code, r.headers.get('Cache-Control')), (403, 'no-store'))
        r = await self.client.put('/credential', headers={'Transfer-Encoding': 'chunked'}, content=b'{}')
        self.assertEqual((r.status_code, r.headers.get('Cache-Control')), (413, 'no-store'))
        # Transfer-Encoding overrides Content-Length at the HTTP layer; a small declared length
        # must not let a chunked body reach the handlers.
        r = await self.client.post('/jobs', headers={'Transfer-Encoding': 'chunked', 'Content-Length': '10'},
                                   content=b'{}')
        self.assertEqual(r.status_code, 413)
        r = await self.client.post('/jobs', content=b'x' * 100_001)
        self.assertEqual(r.status_code, 413)

    async def test_rotation_storage_failure_keeps_key(self):
        await self.configure()
        self.release.set()
        path = await self.submit()
        self.assertEqual((await self.client.get(path)).json()['state'], 'completed')

        def broken_replace(key, remember):
            raise OSError('disk full')

        self.vault.replace = broken_replace
        r = await self.client.put('/credential', content=dpapi(b'new-testing-key', decrypt=False))
        self.assertEqual(r.status_code, 503)
        self.assertNotIn(KEY, r.content)
        self.assertEqual(self.vault.saved, KEY)
        self.assertEqual((await self.client.get('/status')).json()['configured'], True)
        second = await self.submit()
        self.assertEqual((await self.client.get(second)).json()['state'], 'completed')
        self.assertEqual(self.requests[-1].headers['Authorization'], 'Bearer ' + KEY.decode())

    async def test_unreadable_vault_reports_load_error(self):
        class BrokenVault:
            def load(self):
                raise ValueError('vault too large')

            def replace(self, key, remember):
                raise AssertionError('replace must not run')

        api = create_app('test-session', BrokenVault(), httpx.MockTransport(None))
        async with api.router.lifespan_context(api):
            async with httpx.AsyncClient(base_url='http://test', transport=httpx.ASGITransport(app=api),
                                         headers=SESSION) as client:
                status = (await client.get('/status')).json()
                self.assertEqual((status['configured'], status['remembered'], status['loadError']),
                                 (False, False, True))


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
        self.assertIsNone(Vault(path).load())

    def test_unreadable_files_raise(self):
        path = Path(__file__).parent / (uuid4().hex + '.dpapi')
        self.addCleanup(path.unlink, missing_ok=True)
        path.write_bytes(b'x' * 20_000)
        with self.assertRaises(ValueError):
            Vault(path).load()
        path.write_bytes(b'not-a-dpapi-blob')
        with self.assertRaises(OSError):
            Vault(path).load()
