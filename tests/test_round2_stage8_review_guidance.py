"""第 8 阶段补充专项：审慎处理（合理不同解法/材料不足/学生质疑）与本地数学核验能力边界。

全部为本地、离线、虚构数据；不调用任何模型（grader.review 使用替身 ask）。
"""
from __future__ import annotations

import asyncio
import json
import os
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import httpx

from backend import agent as agent_module
from backend import grader
from backend import math_equiv as me
from backend import math_tools as mt
from backend import studio
from backend import workspace as ws
from backend import study
from backend.accounts import AccountStore
from backend.api import SECRET_ENV, create_app
from backend.agent import record_review_evidence
from backend.practice import hand_off
from backend.round2 import evidence as ev
from backend.vault import Vault, dpapi
from backend.workspace import Grade
from tests.round2_support import make_store, temp_root
from tests.test_round2_stage8 import practice_payload, workspace


class ReviewGuidanceTests(unittest.TestCase):
    """审慎处理指导必须真实出现在模型可见的提示里（不是只写在注释/文档里）。"""

    def test_grade_note_contains_alternative_solution_missing_material_and_challenge_guidance(self):
        note = ws.GRADE_NOTE
        for phrase in ('合理的不同解法', '等价变形', '不因与参考答案写法不同而扣分',
                       '材料不足', '缺少原题', '请学生补充',
                       '学生质疑：质疑只是复核线索，不是改判依据', '维持原判', '确属误判才输出候选',
                       '数值代入', '普遍证明', '不会直接改变成绩', '学习者画像', '个人笔记与自评',
                       '必须由学生在看到受影响记录预览后确认'):
            self.assertIn(phrase, note, phrase)

    def test_studio_review_system_and_grader_policy_carry_the_same_cautious_guidance(self):
        studio_system = studio._studio_system('student', 'review')
        self.assertIn(ws.GRADE_NOTE, studio_system)
        self.assertIn('合理的不同解法', studio_system)
        self.assertIn('质疑只是复核线索，不是改判依据', studio_system)
        # 在线主路径：只有 review 才带作业评分规则，coach 不进入评分/更正候选流程
        self.assertNotIn('FINEDU_CORRECTION', studio._studio_system('student', 'coach'))
        self.assertIn(ws.GRADE_NOTE, studio._studio_system('student', 'review'))
        # 本地复核员提示词也有边界：不同解法判对 + 不能把代入/抽样当普遍证明
        self.assertIn('数学含义或关键结论一致，就应判为 correct', grader.SYSTEM)
        self.assertIn('不能把可代入或数值抽样一致当成对任意取值成立的普遍证明', grader.SYSTEM)
        self.assertIn('不要据此误判学生合理的不同解法', grader.SYSTEM)
        self.assertIn('核验边界', mt.TOOL_PROTOCOL_POLICY)
        self.assertIn('不能当成对任意取值成立的普遍证明', mt.TOOL_PROTOCOL_POLICY)

    def test_studio_review_hides_correction_marker_and_requires_student_confirmation_text(self):
        text = ws.GRADE_NOTE
        self.assertIn('不会直接改变成绩', text)
        self.assertIn('必须由学生', text)
        # 真正改分只经 confirm（见 test_round2_stage8 的预览/确认/拒绝/重复确认用例），提示词本身不授予写入。

    def test_review_grader_cautious_guidance_does_not_force_a_verdict_when_uncertain(self):
        """模型（替身）给出不确定措辞时，复核服务不会凭空制造结论。"""
        payload = dict(question='化简', expected='2x+6', answer='2x+6 或 2(x+3)', type='fill', force=True)
        deterministic = grader.deterministic_result(payload)
        self.assertFalse(deterministic['correct'])

        prompts = []

        async def ask(prompt):
            prompts.append(prompt)
            return '无法核验，需要进一步确认。'

        result = __import__('asyncio').run(grader.review(payload, deterministic, ask))
        self.assertEqual(result['source'], 'deterministic')
        self.assertEqual(result['verdict'], 'wrong')
        self.assertTrue(prompts and all('[待复核作答]' in p for p in prompts))
        self.assertIn('不能把可代入或数值抽样一致当成对任意取值成立的普遍证明', grader.SYSTEM)


class LocalMathBoundaryTests(unittest.TestCase):
    def test_supported_exact_symbolic_proof_is_labelled_exact(self):
        graded = me.grade('(x+1)^2', 'x^2+2*x+1')
        self.assertTrue(graded['correct'])
        self.assertEqual(graded['method'], 'symbolic')
        tool = mt.execute_tool('symbolic', {'operation': 'simplify', 'expression': '(x+1)^2-(x^2+2*x+1)'})
        self.assertTrue(tool['ok'], tool)
        self.assertEqual(tool['result'], '0')
        self.assertTrue(tool['verification']['passed'])
        self.assertEqual(tool['verification'].get('method'), 'exact_polynomial_normal_form')
        solve = mt.execute_tool('symbolic', {'operation': 'solve', 'expression': '2*x-1=0'})
        self.assertTrue(solve['ok'], solve)
        self.assertEqual(solve['exact_rational_roots'], ['1/2'])
        self.assertTrue(solve['verification']['passed'])
        self.assertEqual(solve['verification'].get('method'), 'substitution_residual_and_exact_rational_check')

    def test_numeric_substitution_is_only_sampled_evidence_not_a_universal_proof(self):
        graded = me.grade('sqrt(x)+1', 'sqrt(x)+1.0')
        self.assertTrue(graded['correct'])
        self.assertEqual(graded['method'], 'sampled')
        deterministic = grader.deterministic_result(dict(answer='sqrt(x)+1', expected='sqrt(x)+1.0', accept=[]))
        self.assertEqual(deterministic['method'], 'sampled')
        self.assertIn('抽样', deterministic['reason'])
        self.assertIn('非符号证明', deterministic['reason'])
        self.assertNotIn('等价', deterministic['reason'])
        policy_lines = grader.SYSTEM.splitlines()
        self.assertTrue(any('普遍证明' in line and '数值代入' in line for line in policy_lines))

    def test_unsupported_and_uncertain_tools_fail_closed(self):
        for tool in (
            mt.execute_tool('symbolic', {'operation': 'solve', 'expression': 'sin(x)=0'}),
            mt.execute_tool('symbolic', {'operation': 'integrate', 'expression': 'sin(x)'}),
            mt.execute_tool('calculator', {'expression': 'x+1'}),
        ):
            self.assertFalse(tool['ok'], tool)
            self.assertFalse(tool['verification']['passed'], tool)
            self.assertTrue(tool['error']['code'])
        nonpoly = mt.execute_tool('symbolic', {'operation': 'solve', 'expression': 'sin(x)=0'})
        self.assertEqual(nonpoly['error']['code'], 'unsupported_operation')
        pole = mt.execute_tool('numerical', {'operation': 'solve', 'function': '1/(x-1)', 'lower': 0, 'upper': 2})
        self.assertFalse(pole['ok'], pole)
        self.assertFalse(pole['verification']['passed'], pole)
        self.assertIn(pole['error']['code'], ('non_convergent', 'domain_error', 'verification_failed'))
        # 自由文本（非数学等价）不当作数学已判定，由 method=text 交给语义复核；语义复核失败则保持确定性结论
        self.assertEqual(me.grade('移项不用变号', '移项要变号')['method'], 'text')
        self.assertFalse(me.grade('移项不用变号', '移项要变号')['correct'])


class ProfileIsNotRewrittenTests(unittest.TestCase):
    """单题更正只改目标证据与关联记录；学习者画像不得被预览/拒绝/确认改写。"""

    def test_preview_reject_and_confirm_never_rewrite_profile(self):
        root = temp_root(self)
        store = make_store(root, username='stage8-profile', role='student')
        w = workspace(root, store)
        hand_off(w, practice_payload(), run_id='run-p1', round2_store=store)
        base = study.archive_root(root)
        profile = base / 'profile.md'
        profile.write_text('# 学习者画像（虚构原文）\n稳健、偏重理解；不要被单题更正改写。\n', encoding='utf-8')
        before = profile.read_bytes()

        preview = ev.preview_correction(store, {'eventId': 'practice:run-p1:q3', 'correctOutcome': 'correct',
                                               'reason': 'misjudged'})
        self.assertIn('writes', preview)
        self.assertEqual(profile.read_bytes(), before)
        rejected = ev.reject_correction(store, {'eventId': 'practice:run-p1:q3'})
        self.assertFalse(rejected['evidenceChanged'])
        self.assertEqual(profile.read_bytes(), before)

        confirmed = ev.confirm_correction(store, {'eventId': 'practice:run-p1:q3', 'correctOutcome': 'correct',
                                                  'reason': 'misjudged', 'version': preview['version'],
                                                  'requestId': 'req-profile-0001'})
        self.assertTrue(confirmed['written'])
        self.assertEqual(profile.read_bytes(), before)
        self.assertEqual(study.read_archive(root)['profile'], '# 学习者画像（虚构原文）\n稳健、偏重理解；不要被单题更正改写。\n')
        self.assertEqual(store.get(ev.K_EVENT, 'practice:run-p1:q3')['corrected'], True)


class EvidenceOrderTests(unittest.TestCase):
    """评分先成功 / 会话先成功：两种写入顺序得到同一组证据，互不覆盖、不重复计分。"""

    def test_chat_first_and_grading_first_orders_converge(self):
        root = temp_root(self)
        store = make_store(root, username='stage8-order', role='student')
        w = workspace(root, store)
        grade = Grade(score=55, topics=['一次函数'], mistakes=['第1题 一次函数定义判断错误，请回顾定义。'])

        # 顺序 A：会话证据先成功，随后评分副作用成功
        first = ev.record_chat_evidence(store, turn_id='turn-ord-a', prompt='请点评一次函数作业', action='review',
                                        mode='studio', job_id='job-a')
        self.assertEqual(first, {'discussion': 1, 'candidates': 0})
        self.assertTrue(ev.record_chat_evidence(store, turn_id='turn-ord-a', prompt='请点评一次函数作业',
                                                action='review', mode='studio', job_id='job-a') == {'discussion': 0, 'candidates': 0})
        out_a = record_review_evidence(w, 1, grade, turn_id='turn-ord-a', job_id='job-a')
        self.assertEqual(out_a['evidence'], 1)

        # 顺序 B：评分副作用先成功，随后会话证据成功
        out_b = record_review_evidence(w, 2, grade, turn_id='turn-ord-b', job_id='job-b')
        self.assertEqual(out_b['evidence'], 1)
        second = ev.record_chat_evidence(store, turn_id='turn-ord-b', prompt='请点评一次函数作业', action='review',
                                         mode='studio', job_id='job-b')
        self.assertEqual(second, {'discussion': 1, 'candidates': 0})

        chat_a = store.get(ev.K_EVENT, 'chat:turn-ord-a')
        chat_b = store.get(ev.K_EVENT, 'chat:turn-ord-b')
        self.assertEqual((chat_a['evidenceKind'], chat_a['status']), ('discussion', 'active'))
        self.assertEqual((chat_b['evidenceKind'], chat_b['status']), ('discussion', 'active'))
        self.assertFalse(ev._event_view(chat_a)['counted'])
        self.assertFalse(ev._event_view(chat_b)['counted'])
        for turn in ('turn-ord-a', 'turn-ord-b'):
            row = next(e for e in store.list(ev.K_EVENT) if e.get('source') == 'grading' and turn in (e.get('links') or {}).get('turnIds', []))
            self.assertTrue(row['attributed'])
            self.assertTrue(ev._event_view(row)['counted'])
            self.assertEqual(row['outcome'], 'wrong')
        # 两种顺序汇总一致：两个讨论 + 两条已计入作答；重放/对账不新增
        summary = ev.evidence_summary(store)
        self.assertEqual(summary['kinds']['discussion'], 2)
        self.assertEqual(summary['kinds']['answer'], 2)
        self.assertEqual(summary['corrected'], 0)
        ev.reconcile(store)
        self.assertEqual(ev.evidence_summary(store)['kinds'], summary['kinds'])
        self.assertEqual(ev.evidence_summary(store)['total'], summary['total'])


class StudioTurnInterruptionTests(unittest.IsolatedAsyncioTestCase):
    """回合中断（模型请求失败）不得留下半条证据；随后成功的一轮只计一次。"""

    async def asyncSetUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        self.reply = ''
        self.fail = False
        api = create_app('test', Vault(self.root / 'test.dpapi'), httpx.MockTransport(self.provider),
                         AccountStore(self.root / 'account.sqlite3'))
        self.lifespan = api.router.lifespan_context(api)
        await self.lifespan.__aenter__()
        self.client = httpx.AsyncClient(base_url='http://test', transport=httpx.ASGITransport(app=api),
                                        headers={'X-FinEdu-Session': 'test'})
        with patch.dict(os.environ, {SECRET_ENV: 'sk-unit-test-only'}):
            response = await self.client.post('/auth/login?username=student',
                                              content=dpapi('student'.encode('utf-16-le'), decrypt=False))
        self.assertEqual(response.status_code, 200, response.text)
        self.client.headers['X-FinEdu-Auth'] = response.json()['token']
        self.assertEqual((await self.client.get('/models')).status_code, 200)

    async def asyncTearDown(self):
        await self.client.aclose()
        await self.lifespan.__aexit__(None, None, None)

    async def provider(self, request):
        if request.url.path == '/models':
            return httpx.Response(200, json={'data': [{'id': 'mock', 'input_modalities': ['text'],
                                                       'output_modalities': ['text']}]})
        if self.fail:
            return httpx.Response(500, json={'error': {'message': 'loopback fake failure'}})
        return httpx.Response(200, json={'choices': [{'finish_reason': 'stop',
                                                     'message': {'content': self.reply}}]})

    async def wait_job(self, job_id):
        for _ in range(900):
            job = (await self.client.get('/jobs/' + job_id)).json()
            if job['state'] in ('completed', 'failed', 'cancelled'):
                return job
            await asyncio.sleep(.01)
        self.fail('job timeout')

    async def start_studio_job(self, prompt, action='coach'):
        sess = (await self.client.post('/studio/sessions', json={'title': 'S8 中断回归'})).json()['session']['id']
        turn = (await self.client.post(f'/studio/sessions/{sess}/turns',
                                       json={'action': action, 'prompt': prompt})).json()['turn']
        mode = {'coach': 'coach', 'review': 'review'}[action]
        payload = dict(mode=mode, prompt=prompt, model='mock', effort='none', confirmSend=True,
                       studio=dict(sessionId=sess, turnId=turn['id']), history=[], workflow=False)
        response = await self.client.post('/jobs', json=payload)
        self.assertEqual(response.status_code, 202, response.text)
        job = await self.wait_job(response.json()['id'])
        return job, turn['id']

    async def test_interrupted_turn_writes_no_evidence_and_successful_retry_counts_once(self):
        self.fail = True
        bad, bad_turn = await self.start_studio_job('一次函数 请回顾斜率')
        self.assertNotEqual(bad['state'], 'completed', bad)
        items = (await self.client.get('/round2/evidence/events')).json()['items']
        self.assertEqual([e for e in items if e.get('evidenceKind') == 'discussion'], [])
        turn = (await self.client.get('/studio/turns/' + bad_turn)).json()['turn']
        self.assertNotEqual(turn['state'], 'completed')
        # 中断的轮次不产生任何“接触”证据，也不计入摘要
        summary = (await self.client.get('/round2/evidence/summary')).json()
        self.assertEqual(summary['total'], 0)
        self.assertEqual(summary['kinds']['discussion'], 0)

        self.fail = False
        self.reply = '一次函数 y=kx+b 的斜率是 k，表示向右走 1 个单位纵坐标的变化量。'
        good, good_turn = await self.start_studio_job('一次函数 请回顾斜率')
        self.assertEqual(good['state'], 'completed', good)
        items = (await self.client.get('/round2/evidence/events')).json()['items']
        discussions = [e for e in items if e.get('evidenceKind') == 'discussion']
        self.assertEqual(len(discussions), 1)
        self.assertEqual(discussions[0]['links']['turnId'], good_turn)
        self.assertTrue(discussions[0]['attributed'])
        self.assertFalse(discussions[0]['counted'])
        summary = (await self.client.get('/round2/evidence/summary')).json()
        self.assertEqual((summary['total'], summary['corrected'], summary['pending']), (1, 0, 0))
        # 再次对账不复制成功轮次；重复 GET 不增
        self.assertEqual((await self.client.get('/round2/evidence/events')).json()['total'], 1)


if __name__ == '__main__':
    unittest.main()
