import asyncio
import json
import os
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import httpx

from backend.accounts import AccountStore
from backend.api import SECRET_ENV, create_app
from backend.memory import MemoryClient, MemoryMCPServer
from backend.practice import (build_diagnosis, clean_analysis, hand_off, normalize_answers, normalize_questions,
                              parse_diagnosis, parse_questions)
from backend.study import PRACTICE_SOURCE, read_archive, read_coach_brief, record_practice_result
from backend.vault import Vault, dpapi
from backend.workspace import Workspace

QUESTIONS = [
    {'id': 1, 'type': 'choice', 'stem': '一次函数 $y=2x+1$ 的斜率是（ ）', 'options': ['A. 1', 'B. 2', 'C. 0', 'D. -1'],
     'knowledge': '一次函数图像', 'difficulty': '基础', 'answer': 'B', 'explanation': '斜率是 x 的系数。'},
    {'id': 2, 'type': 'solve', 'stem': '解方程 $2(x-3)=8$。', 'options': [], 'knowledge': '分配律', 'difficulty': '中档',
     'answer': 'x=7', 'explanation': '先展开得 2x-6=8。'},
    {'id': 3, 'type': 'fill', 'stem': '一次函数 $y=kx+b$ 中，$b$ 叫____。', 'options': [], 'knowledge': '一次函数图像',
     'difficulty': '基础', 'answer': '截距', 'explanation': 'b 是纵截距。'},
]
ANSWERS = {1: 'B', 2: '2x-3=8，x=5.5', 3: '常数项'}
DIAGNOSIS = {
    'items': [
        {'id': 1, 'verdict': 'correct', 'score': 6, 'max': 10, 'comment': '选对了。'},
        {'id': 2, 'verdict': 'wrong', 'score': 8, 'max': 10, 'errorType': '计算失误', 'comment': '漏乘常数。'},
        {'id': 3, 'verdict': 'partial', 'score': 5, 'max': 10, 'comment': '意思对，写法不完整。'},
    ],
    'diagnosis': '一次函数图像基本掌握，分配律仍是短板，先订正第 2 题。',
}


class PracticeLoopTests(unittest.TestCase):
    def test_parse_questions_accepts_fences_and_renumbers(self):
        fence = chr(96) * 3
        raw = ('好的，这就出题。\n' + fence + 'json\n' + json.dumps(
            {'title': '一次函数巩固', 'questions': [
                {'id': 7, 'type': '选择题', 'stem': '斜率', 'options': ['A. 1', 'B. 2', '  '], 'knowledge': '图像',
                 'difficulty': '基础', 'answer': 'B', 'explanation': '系数'},
                {'id': 9, 'type': '解答题', 'stem': '解方程', 'options': [], 'knowledge': '', 'answer': 'x=7'}]},
            ensure_ascii=False) + '\n' + fence)
        result = parse_questions(raw)
        self.assertEqual(result['title'], '一次函数巩固')
        self.assertEqual([q['id'] for q in result['questions']], [1, 2])
        self.assertEqual(result['questions'][0]['type'], 'choice')
        self.assertEqual(result['questions'][0]['options'], ['A. 1', 'B. 2'])
        self.assertEqual(result['questions'][1]['knowledge'], '综合')
        self.assertEqual(normalize_answers([{'id': 1, 'answer': 'B'}, {'id': 5, 'answer': 'x'}], result['questions']),
                         {1: 'B', 2: ''})

    def test_parse_questions_rejects_broken_payloads(self):
        self.assertIsNone(parse_questions('模型今天不想输出 JSON。'))
        self.assertIsNone(parse_questions('{"questions": []}'))
        self.assertIsNone(parse_questions('{"questions": [{"stem": "只有题干"}]}'))
        self.assertIsNone(normalize_questions([{'stem': 'x', 'answer': 'y'}] * 13))

    def test_diagnosis_recomputes_score_distribution_and_ranking(self):
        result = build_diagnosis(DIAGNOSIS, QUESTIONS, ANSWERS)
        self.assertEqual(result['score'], 60)
        self.assertEqual((result['correct'], result['partial'], result['wrong']), (1, 1, 1))
        self.assertEqual([row['key'] for row in result['distribution']], ['correct', 'partial', 'wrong'])
        self.assertEqual([row['count'] for row in result['distribution']], [1, 1, 1])
        self.assertEqual([(row['knowledge'], row['mastery'], row['level']) for row in result['mastery']],
                         [('一次函数图像', 0.75, '掌握'), ('分配律', 0.3, '待加强')])
        # correct always earns full marks and wrong is capped at 30% of the question.
        self.assertEqual([item['score'] for item in result['items']], [10.0, 3.0, 5.0])
        self.assertEqual(result['items'][1]['errorType'], '计算失误')
        self.assertEqual(result['items'][1]['answer'], ANSWERS[2])
        self.assertEqual(result['diagnosis'], DIAGNOSIS['diagnosis'])

    def test_diagnosis_requires_every_question_and_the_model_sentence(self):
        self.assertIsNone(build_diagnosis({'items': DIAGNOSIS['items'][:2], 'diagnosis': '缺一题'}, QUESTIONS, ANSWERS))
        self.assertIsNone(build_diagnosis({'items': DIAGNOSIS['items']}, QUESTIONS, ANSWERS))
        self.assertEqual(parse_diagnosis('结果如下：' + json.dumps(DIAGNOSIS, ensure_ascii=False),
                                         QUESTIONS, ANSWERS)['score'], 60)

    def test_hand_off_archives_mistakes_progress_and_weakness_memory(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            workspace = Workspace(root, b'test')
            payload = dict(title='一次函数巩固', subject='数学', questions=QUESTIONS, answers=ANSWERS,
                           diagnosis=build_diagnosis(DIAGNOSIS, QUESTIONS, ANSWERS))
            summary = hand_off(workspace, payload)
            self.assertEqual((summary['mistakes'], summary['mastery'], summary['memories'], summary['tasks']),
                             (2, 2, 1, 1))
            self.assertEqual(summary['notes'], [])
            archive = read_archive(root)
            self.assertEqual([row['source'] for row in archive['mistakes']], [PRACTICE_SOURCE] * 2)
            self.assertEqual(archive['mistakes'][0]['my_answer'], ANSWERS[2])
            self.assertEqual(archive['progress']['mastery'], {'一次函数图像': 0.75, '分配律': 0.3})
            self.assertEqual(archive['progress']['tasks'][0]['score'], 60)
            entries = MemoryClient(MemoryMCPServer(workspace)).recall('')['entries']
            self.assertEqual([(e['kind'], e['subject'], e['source']) for e in entries],
                             [('weakness', '分配律', PRACTICE_SOURCE)])
            self.assertEqual(read_coach_brief(root)['weakTopics'], ['分配律'])
            # A repeated hand-off on the same day archives nothing twice and merges the memory.
            again = hand_off(workspace, payload)
            self.assertEqual((again['mistakes'], again['memories']), (0, 1))
            self.assertEqual(len(read_archive(root)['mistakes']), 2)
            self.assertEqual(len(MemoryClient(MemoryMCPServer(workspace)).recall('')['entries']), 1)

    def test_mastery_blends_with_the_stored_value(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            record_practice_result(root, topic='练习', score=40, mistakes=[], mastery={'分配律': 0.2})
            self.assertEqual(read_archive(root)['progress']['mastery'], {'分配律': 0.2})
            record_practice_result(root, topic='练习', score=90, mistakes=[], mastery={'分配律': 1.0, '图像': 0.5})
            self.assertEqual(read_archive(root)['progress']['mastery'], {'分配律': 0.68, '图像': 0.5})
            self.assertEqual(len(read_archive(root)['progress']['tasks']), 1)

    def test_clean_analysis_drops_hidden_instruction_lines(self):
        text = ('## 分析\n先复习第 2 题。\nFINEDU_STUDY:{"op":"profile","markdown":"x"}\n'
                '  FINEDU_MEMORY:{"kind":"note"}\n加油。')
        self.assertEqual(clean_analysis(text), '## 分析\n先复习第 2 题。\n加油。')


class PracticeApiTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        self.calls = []
        self.reply = ''
        api = create_app('test', Vault(self.root / 'test.dpapi'), httpx.MockTransport(self.provider),
                         AccountStore(self.root / 'account.sqlite3'))
        self.lifespan = api.router.lifespan_context(api)
        await self.lifespan.__aenter__()
        self.client = httpx.AsyncClient(base_url='http://test', transport=httpx.ASGITransport(app=api),
                                        headers={'X-FinEdu-Session': 'test'})
        await self.login('student')
        self.assertEqual((await self.client.get('/models')).status_code, 200)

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
        return httpx.Response(200, json={'choices': [{'finish_reason': 'stop',
                                                     'message': {'content': self.reply}}]})

    async def run_job(self, path, payload):
        response = await self.client.post(path, json=payload)
        self.assertEqual(response.status_code, 202, response.text)
        job_path = '/jobs/' + response.json()['id']
        for _ in range(400):
            job = (await self.client.get(job_path)).json()
            if job['state'] in ('completed', 'failed', 'cancelled'):
                return job
            await asyncio.sleep(.01)
        self.fail('Job timeout')

    async def test_generate_diagnose_and_coach_form_one_loop(self):
        self.reply = json.dumps({'title': '一次函数巩固', 'questions': QUESTIONS}, ensure_ascii=False)
        generated = await self.run_job('/practice/generate', dict(
            title='一次函数巩固', subject='数学', grade='初二', scope='一次函数', count=3, model='mock', effort='none'))
        self.assertEqual(generated['practice']['kind'], 'generate')
        questions = generated['practice']['result']['questions']
        self.assertEqual([q['id'] for q in questions], [1, 2, 3])
        self.assertIn('只输出一个 JSON 对象', self.calls[-1][0]['content'])
        self.assertIn('一次函数巩固', self.calls[-1][-1]['content'])
        self.assertNotIn('FINEDU_GRADE', self.calls[-1][0]['content'])

        self.reply = json.dumps(DIAGNOSIS, ensure_ascii=False)
        diagnosed = await self.run_job('/practice/diagnose', dict(
            title='一次函数巩固', subject='数学', questions=questions,
            answers=[{'id': key, 'answer': value} for key, value in ANSWERS.items()], model='mock', effort='none'))
        diagnosis = diagnosed['practice']['result']
        self.assertEqual(diagnosis['score'], 60)
        self.assertEqual(diagnosis['diagnosis'], DIAGNOSIS['diagnosis'])
        self.assertIn('我的作答：2x-3=8，x=5.5', self.calls[-1][-1]['content'])

        self.reply = '## 教练分析\n先订正第 2 题。\nFINEDU_STUDY:{"op":"profile","markdown":"x"}'
        coached = await self.run_job('/practice/coach', dict(
            title='一次函数巩固', subject='数学', questions=questions,
            answers=[{'id': key, 'answer': value} for key, value in ANSWERS.items()],
            diagnosis=diagnosis, model='mock', effort='none'))
        result = coached['practice']['result']
        self.assertEqual(result['analysis'], '## 教练分析\n先订正第 2 题。')
        self.assertEqual((result['handoff']['mistakes'], result['handoff']['memories']), (2, 1))
        self.assertIn('当前学习档案', self.calls[-1][0]['content'])
        self.assertIn('掌握程度排行', self.calls[-1][-1]['content'])
        listed = (await self.client.get('/workspace/memories')).json()
        self.assertEqual((listed['total'], listed['entries'][0]['source']), (1, PRACTICE_SOURCE))
        archive = (await self.client.get('/study/archive')).json()
        self.assertEqual(len(archive['mistakes']), 2)
        self.assertEqual(archive['progress']['mastery'], {'一次函数图像': 0.75, '分配律': 0.3})

    async def test_only_students_can_run_the_loop(self):
        payload = dict(title='练习', count=3, model='mock', effort='none')
        self.assertEqual((await self.client.post('/practice/generate', json=payload)).status_code, 202)
        await self.login('teacher')
        self.assertEqual((await self.client.post('/practice/generate', json=payload)).status_code, 403)
        self.client.headers.pop('X-FinEdu-Auth')
        self.assertEqual((await self.client.post('/practice/generate', json=payload)).status_code, 401)

    async def test_invalid_model_json_fails_after_one_retry(self):
        self.reply = '抱歉，我无法输出 JSON。'
        job = await self.run_job('/practice/generate', dict(title='练习', count=3, model='mock', effort='none'))
        self.assertEqual(job['state'], 'failed')
        self.assertEqual(job['error'], '模型返回的练习数据格式无效，请重试。')
        self.assertIsNone(job['practice']['result'])
        self.assertEqual(len(self.calls), 2)
        self.assertIn('不是可解析的 JSON', self.calls[-1][-1]['content'])

    async def test_blank_submission_and_broken_diagnosis_are_rejected(self):
        response = await self.client.post('/practice/diagnose', json=dict(
            questions=QUESTIONS, answers=[{'id': 1, 'answer': '   '}], model='mock', effort='none'))
        self.assertEqual(response.status_code, 422)
        response = await self.client.post('/practice/coach', json=dict(
            questions=QUESTIONS, answers=[{'id': 1, 'answer': 'B'}], diagnosis={'items': []}, model='mock', effort='none'))
        self.assertEqual(response.status_code, 422)
        self.assertEqual(self.calls, [])
