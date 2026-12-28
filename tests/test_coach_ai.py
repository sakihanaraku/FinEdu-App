import asyncio
import json
import os
import tempfile
import unittest
from uuid import uuid4
from pathlib import Path
from unittest.mock import patch

import httpx

from backend import learning_coach as lc
from backend.accounts import AccountStore
from backend.api import SECRET_ENV, create_app
from backend.vault import Vault, dpapi
from tests.test_coach import _seed
from tests.test_variant_ai import GOOD

BAD_CANDIDATE = {'type': 'fill', 'kind': 'equation', 'expression': '2x+5=11', 'stem': '解方程：2x+5=11',
                 'answer': 'x=4', 'explanation': '错误答案', 'focus': '移项'}


class CoachAiApiTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        self.calls = []
        self.replies = []
        self.reply = ''
        api = create_app('test', Vault(self.root / 'test.dpapi'), httpx.MockTransport(self.provider),
                         AccountStore(self.root / 'account.sqlite3'))
        self.lifespan = api.router.lifespan_context(api)
        await self.lifespan.__aenter__()
        self.client = httpx.AsyncClient(base_url='http://test', transport=httpx.ASGITransport(app=api),
                                        headers={'X-FinEdu-Session': 'test'})
        await self.login('student')
        self.assertEqual((await self.client.get('/models')).status_code, 200)
        _seed(self.root)

    async def asyncTearDown(self):
        await self.client.aclose()
        await self.lifespan.__aexit__(None, None, None)

    async def login(self, name):
        with patch.dict(os.environ, {SECRET_ENV: 'sk-unit-test-only'}):
            response = await self.client.post('/auth/login?username=' + name,
                                              content=dpapi(name.encode('utf-16-le'), decrypt=False))
        self.client.headers['X-FinEdu-Auth'] = response.json()['token']

    async def provider(self, request):
        if request.url.path == '/models':
            return httpx.Response(200, json={'data': [{'id': 'mock', 'input_modalities': ['text'],
                                                       'output_modalities': ['text']}]})
        self.calls.append(json.loads(request.content)['messages'])
        reply = self.replies.pop(0) if self.replies else self.reply
        return httpx.Response(200, json={'choices': [{'finish_reason': 'stop',
                                                     'message': {'content': reply}}]})

    async def run_job(self, path, payload):
        if path == '/coach/variants/ai-generate':
            # 旧入口现在也要求先预览授权；测试按真实客户端步骤取得授权与幂等标识。
            preview = await self.client.post('/round2/tasks/variant/preview', json=payload)
            self.assertEqual(preview.status_code, 200, preview.text)
            authorized = preview.json()
            if authorized['requiresAuthorization']:
                auth = await self.client.post('/round2/tasks/variant/authorize', json=dict(
                    payload, confirm=True, fingerprint=authorized['fingerprint']))
                self.assertEqual(auth.status_code, 200, auth.text)
                payload = dict(payload, authorizationId=auth.json()['authorizationId'])
            payload = dict(payload, submissionId='coach-' + uuid4().hex)
        response = await self.client.post(path, json=payload)
        self.assertEqual(response.status_code, 202, response.text)
        job_path = '/jobs/' + response.json()['id']
        for _ in range(400):
            job = (await self.client.get(job_path)).json()
            if job['state'] in ('completed', 'failed', 'cancelled'):
                return job
            await asyncio.sleep(.01)
        self.fail('Job timeout')

    async def test_ai_variants_are_verified_and_shortfall_filled_by_templates(self):
        self.replies = [json.dumps({'questions': [GOOD[0], BAD_CANDIDATE, GOOD[1]]}, ensure_ascii=False)]
        job = await self.run_job('/coach/variants/ai-generate', dict(
            mistakeId='001', count=3, model='mock', effort='none'))
        self.assertEqual(job['state'], 'completed', job)
        self.assertEqual(job['practice']['kind'], 'variant')
        variant = job['practice']['variant']
        self.assertEqual(variant['source'], 'hybrid')
        self.assertEqual(variant['knowledge'], '负数移项')
        self.assertEqual([item['source'] for item in variant['items']],
                         ['ai-verified', 'ai-verified', 'template'])
        self.assertEqual([item['id'] for item in variant['items']], ['q1', 'q2', 'q3'])
        self.assertIn('数学验证 2 题', variant['note'])
        for item in variant['items']:
            self.assertNotIn('answer', item)
            self.assertNotIn('verify', item)
            self.assertNotIn('expression', item)
        # 模型只收到出题提示与源错题，不收到标准答案或判分协议。
        system = self.calls[0][0]['content']
        user = self.calls[0][-1]['content']
        self.assertIn('同类变式题', system)
        self.assertIn('"questions"', system)
        self.assertIn('负数移项', user)
        self.assertIn('解方程 2x - 3 = 5', user)
        self.assertEqual(len(self.calls), 1)
        # 入库的题可以正常提交判分（答案来自服务端验证过的存储记录）。
        stored = lc._load_state(self.root)['variantSessions'][-1]
        submitted = (await self.client.post('/coach/variants/submit', json={
            'sessionId': variant['sessionId'],
            'answers': [{'id': item['id'], 'answer': item['answer']} for item in stored['items']]})).json()
        self.assertEqual(submitted['score'], 100, submitted['results'])
        self.assertEqual(submitted['results'][0]['method'], 'solutions')

    async def test_unusable_model_output_falls_back_to_templates_after_one_retry(self):
        self.replies = ['抱歉，今天不想出题。', '还是不行。']
        job = await self.run_job('/coach/variants/ai-generate', dict(
            knowledge='判别式', count=2, model='mock', effort='none'))
        self.assertEqual(job['state'], 'completed', job)
        variant = job['practice']['variant']
        self.assertEqual(variant['source'], 'template')
        self.assertEqual(len(variant['items']), 2)
        self.assertEqual({item['source'] for item in variant['items']}, {'template'})
        self.assertIn('未通过数学验证', variant['note'])
        self.assertEqual(len(self.calls), 2)
        self.assertIn('JSON', self.calls[1][-1]['content'])

    async def test_grade_review_runs_tools_only_for_free_text_mismatches(self):
        self.replies = [
            '<tool_call>{"name":"symbolic","arguments":{"operation":"simplify","expression":"(2x+6)-(6+2x)"}}</tool_call>',
            '{"verdict":"correct","reason":"学生说移项要变号，与标准答案含义一致。"}',
        ]
        job = await self.run_job('/coach/grade/review', dict(
            question='移项时要注意什么？', expected='移项要变号', accept=['移项要变号'],
            answer='把一项移到等号另一边时，符号要变成相反数', type='fill', model='mock', effort='none'))
        self.assertEqual(job['state'], 'completed', job)
        result = job['practice']['result']
        self.assertEqual(result['source'], 'ai-tool')
        self.assertEqual((result['verdict'], result['score'], result['correct']), ('correct', 1.0, True))
        self.assertEqual(result['rounds'], 2)
        self.assertEqual(result['tools'][0]['tool'], 'symbolic')
        self.assertTrue(result['tools'][0]['ok'])
        self.assertEqual(len(self.calls), 2)
        self.assertIn('答案复核员', self.calls[0][0]['content'])
        self.assertIn('[TOOL_RESULTS]', self.calls[1][-1]['content'])
        self.assertIn('"result":"0"', self.calls[1][-1]['content'])

        # 数学上可判定的错误答案直接由确定性判分给出结论，不再调用模型。
        before = len(self.calls)
        math_job = await self.run_job('/coach/grade/review', dict(
            question='化简', expected='2x+6', answer='2x-6', type='fill', model='mock', effort='none'))
        self.assertEqual(math_job['state'], 'completed')
        deterministic = math_job['practice']['result']
        self.assertEqual(deterministic['source'], 'deterministic')
        self.assertEqual((deterministic['verdict'], deterministic['correct']), ('wrong', False))
        self.assertEqual(len(self.calls), before)

    async def test_knowledge_graph_subject_filter_and_unknown_subject(self):
        graph = (await self.client.get('/coach/knowledge', params={'subject': '物理'})).json()
        self.assertEqual(graph['subject'], '物理')
        self.assertEqual({node['subject'] for node in graph['nodes']}, {'物理'})
        self.assertEqual(len(graph['nodes']), 42)
        self.assertEqual([item['name'] for item in graph['subjects']], ['数学', '物理', '化学'])
        focused = (await self.client.get('/coach/knowledge',
                                         params={'subject': '化学', 'focus': '中和反应'})).json()
        self.assertEqual(focused['focus'], '中和反应')
        trace = [row['name'] for row in focused['trace']]
        self.assertEqual(trace[-1], '中和反应')
        self.assertLess(trace.index('常见的酸'), trace.index('中和反应'))
        self.assertLess(trace.index('常见的碱'), trace.index('中和反应'))
        self.assertTrue(all(row['name'] in {node['id'] for node in focused['nodes']} for row in focused['trace']))
        bad = await self.client.get('/coach/knowledge', params={'subject': '生物'})
        self.assertEqual(bad.status_code, 422)
        self.assertEqual(bad.json()['detail'], '未知学科，请重新选择。')
        long_name = await self.client.get('/coach/knowledge', params={'subject': '物' * 31})
        self.assertEqual(long_name.status_code, 422)
        self.assertEqual(long_name.json()['detail'], '学科名称过长。')

    async def test_non_math_variants_skip_ai_and_use_concept_recall_templates(self):
        job = await self.run_job('/coach/variants/ai-generate', dict(
            knowledge='欧姆定律', count=3, model='mock', effort='none'))
        self.assertEqual(job['state'], 'completed', job)
        variant = job['practice']['variant']
        self.assertEqual(variant['knowledge'], '欧姆定律')
        self.assertEqual(variant['source'], 'template')
        self.assertEqual(len(variant['items']), 3)
        self.assertEqual([item['id'] for item in variant['items']], ['q1', 'q2', 'q3'])
        self.assertEqual({item['type'] for item in variant['items']}, {'selfcheck'})
        self.assertEqual(self.calls, [])
        for item in variant['items']:
            self.assertNotIn('answer', item)
            self.assertNotIn('explanation', item)
            self.assertTrue(item['reference'])

    async def test_grade_review_validates_inputs_and_student_role(self):
        blank = await self.client.post('/coach/grade/review', json=dict(
            expected='x=3', answer='  ', model='mock', effort='none'))
        self.assertEqual(blank.status_code, 422)
        self.assertEqual(blank.json()['detail'], '请先填写学生答案再复核。')
        missing = await self.client.post('/coach/grade/review', json=dict(
            answer='x=3', expected='', model='mock', effort='none'))
        self.assertEqual(missing.status_code, 422)
        self.assertEqual(missing.json()['detail'], '缺少标准答案，无法复核。')
        missing_mistake = await self.client.post('/coach/variants/ai-generate', json=dict(
            mistakeId='404', count=2, model='mock', effort='none'))
        self.assertEqual(missing_mistake.status_code, 404)
        self.assertEqual(missing_mistake.json()['detail'], '未找到这道错题，可能已删除。')
        await self.login('teacher')
        for path, payload in (('/coach/variants/ai-generate', dict(knowledge='判别式', count=2)),
                              ('/coach/grade/review', dict(expected='x=3', answer='x=3'))):
            response = await self.client.post(path, json=dict(payload, model='mock', effort='none'))
            self.assertEqual(response.status_code, 403, path)
            self.assertEqual(response.json()['detail'], '仅学生账户可使用今日学习。')
        self.assertEqual(self.calls, [])


if __name__ == '__main__':
    unittest.main()
