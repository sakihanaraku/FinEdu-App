"""第二轮第 9 阶段专项回归：9A 个人成长反馈 + 9B 个人成长地图（默认个人视图/双视图数据）。

全部使用虚构数据、本地临时目录、替身加密器；不联网、不调用任何模型。
覆盖 Plan 106–114 / Product 42–68 / Technical 59–107 的验收场景：
四类事实分开、缺提示/难度不同不随意判定、可比样本才展示变化、不把做对写成整章掌握、
验证可跳过、停止/忽略提醒不反复、更正后反馈/地图一致且不改写自评/画像、
有效接触才入图、同名跨学科/包外概念、局部拓展/简介不入图、来源删除撤下且不露原文、
归类修正/移除预览确认且重建不复活、空/密集/窄筛选稳定、零模型请求、学生隔离。
"""
from __future__ import annotations

import asyncio
import copy
import json
import unittest

import httpx

from backend import learning_coach as lc
from backend import study
from backend.practice import build_diagnosis, hand_off
from backend.round2 import evidence as ev
from backend.round2 import growth
from backend.round2 import trash
from backend.workspace import Workspace
from tests.round2_support import make_store, route_app, temp_root

SALT = b'round2-test-salt-01'


class Base(unittest.TestCase):
    def setUp(self):
        self.root = temp_root(self)
        self._n = 0

    def store(self, role='student', root=None, username=None):
        self._n += 1
        return make_store(root or self.root, role=role, username=username or f'{role}-9-{self._n}')

    def call(self, store, method, path, **kw):
        async def go():
            app = route_app(store)
            async with httpx.AsyncClient(transport=httpx.ASGITransport(app=app), base_url='http://t') as c:
                return await c.request(method, path, **kw)
        return asyncio.run(go())

    def ok(self, store, method, path, **kw):
        r = self.call(store, method, path, **kw)
        self.assertTrue(200 <= r.status_code < 300, f'{method} {path} -> {r.status_code} {r.text[:500]}')
        return r.json()

    def err(self, store, method, path, expect=422, **kw):
        r = self.call(store, method, path, **kw)
        self.assertEqual(r.status_code, expect, f'{method} {path} -> {r.status_code} {r.text[:500]}')
        return r.json()

    def add(self, store, key, **kw):
        body = {'sourceKey': key, 'source': 'practice', 'subject': '数学', 'topic': '一次函数',
                'outcome': 'correct', 'question': f'虚构题目 {key}', 'answer': '虚构作答'}
        body.update(kw)
        return self.ok(store, 'POST', '/round2/evidence/events', json=body)['event']

    def snapshot(self, store):
        return json.dumps([[e.get('id'), e.get('outcome'), e.get('corrected'), e.get('updatedAt')]
                           for e in store.list(ev.K_EVENT)], ensure_ascii=False)


def practice_payload():
    questions = [
        {'id': 1, 'type': 'choice', 'stem': '一次函数 $y=2x+1$ 的斜率是（ ）', 'options': ['A. 1', 'B. 2', 'C. 0', 'D. -1'],
         'knowledge': '一次函数', 'difficulty': '基础', 'answer': 'B', 'explanation': '斜率是 x 的系数。'},
        {'id': 2, 'type': 'solve', 'stem': '解方程 $2(x-3)=8$。', 'options': [], 'knowledge': '一次函数', 'difficulty': '中档',
         'answer': 'x=7', 'explanation': '先展开得 2x-6=8。'},
    ]
    answers = {1: 'B', 2: 'x=5'}
    diagnosis = {'items': [
        {'id': 1, 'verdict': 'correct', 'score': 10, 'max': 10, 'comment': '选对了。'},
        {'id': 2, 'verdict': 'wrong', 'score': 3, 'max': 10, 'errorType': '计算失误', 'comment': '移项出错。'},
    ], 'diagnosis': '一次函数定义正确，解方程还需订正。'}
    return dict(title='函数专项巩固', subject='数学', questions=questions, answers=answers,
                diagnosis=build_diagnosis(diagnosis, questions, answers))


class GrowthFeedbackStage9Tests(Base):
    def test_four_facts_are_separated_and_hints_are_never_fabricated(self):
        s = self.store()
        ws = Workspace(self.root, SALT)
        ws.round2_store = s
        hand_off(ws, practice_payload(), run_id='run-9a-real-1', round2_store=s)
        rows = {e['id']: e for e in s.list(ev.K_EVENT)}
        self.assertEqual(len(rows), 2)
        q1, q2 = rows['practice:run-9a-real-1:q1'], rows['practice:run-9a-real-1:q2']
        # 题目难度来自真实练习载荷（题目自带 difficulty）；没有 hint 记录就不写 hintUsed。
        self.assertEqual((q1.get('difficulty'), q2.get('difficulty')), ('基础', '中档'))
        self.assertEqual(q1.get('questionType'), 'choice')
        self.assertNotIn('hintUsed', q1)
        self.assertNotIn('hintUsed', q2)
        before = self.snapshot(s)
        f = self.ok(s, 'GET', '/round2/growth/feedback')
        self.assertEqual(self.snapshot(s), before)
        self.assertEqual(f['modelRequests'], 0)
        self.assertFalse(f['writes'])
        self.assertFalse(f['abilityFromStreak'])
        cards = {c['key']: c for c in f['cards']}
        for key in ('activity', 'self_report', 'verification', 'reminders', 'independence', 'tasks', 'history'):
            self.assertIn(key, cards)
        self.assertEqual(cards['independence']['value'], '未记录是否使用提示')
        self.assertIn('不称“独立完成”', cards['independence']['note'])
        self.assertEqual(cards['activity']['value'], '2 次作答 · 0 次有效讨论')
        # 真实旧教练数据：掌握历史 / 复习队列 / 今日任务都被读取，不外推整章掌握
        self.assertGreaterEqual(f['masteryHistory']['count'], 1)
        self.assertTrue(any(r['knowledge'] == '一次函数' for r in f['masteryHistory']['series']))
        self.assertTrue(f['reviewQueue'])
        self.assertIn('tasks', f)
        self.assertIn('done', f['tasks'])
        topics = {t['topic']: t for t in f['topics']}
        t = topics['一次函数']
        self.assertEqual((t['answers'], t['correct'], t['wrong']), (2, 1, 1))
        self.assertFalse(t['comparable'])
        self.assertIsNone(t['change'])
        self.assertIn('可比样本不足', t['reason'])
        obs = {o['id']: o for o in t['observations']}
        self.assertEqual(obs['practice:run-9a-real-1:q1']['difficultyLabel'], '基础')
        self.assertEqual(obs['practice:run-9a-real-1:q2']['difficultyLabel'], '中档')
        self.assertTrue(all(o['hintRecorded'] is False for o in obs.values()))
        self.assertEqual(obs['practice:run-9a-real-1:q1']['hintLabel'], '未记录是否使用提示')
        self.assertTrue(all(o['corrected'] is False for o in obs.values()))
        # 自评只作主观记录，不改变作答事实/比较
        self.add(s, 'sr-9a-1', source='chat', subject='数学', topic='一次函数', outcome='correct', selfReport=True)
        f2 = self.ok(s, 'GET', '/round2/growth/feedback')
        t2 = {x['topic']: x for x in f2['topics']}['一次函数']
        self.assertEqual((t2['answers'], t2['selfReports']), (2, 1))
        self.assertFalse(t2['comparable'])
        self.assertEqual(f2['counts']['selfReports'], 1)
        self.assertNotIn('一次函数', [s['topic'] for s in f2['comparableChanges']])
        # 离线导入可显式带真实条件；没带就不写字段
        self.add(s, 'cond-1', difficulty='挑战', hintUsed=True, questionType='choice')
        self.add(s, 'cond-2')
        c1 = s.get(ev.K_EVENT, 'cond-1')
        c2 = s.get(ev.K_EVENT, 'cond-2')
        self.assertEqual((c1['difficulty'], c1['hintUsed'], c1['questionType']), ('挑战', True, 'choice'))
        self.assertNotIn('difficulty', c2)
        self.assertNotIn('hintUsed', c2)
        self.assertNotIn('questionType', c2)

    def test_real_practice_answer_meta_hint_source_is_explicit_and_missing_stays_unknown(self):
        from backend.api import PracticeAnswer
        # 桌面作答通过 PracticeAnswer.hintUsed 上报；缺省 None 保持未知
        self.assertTrue(PracticeAnswer(id=1, answer='B', hintUsed=True).hintUsed)
        self.assertFalse(PracticeAnswer(id=2, answer='x=5', hintUsed=False).hintUsed)
        self.assertIsNone(PracticeAnswer(id=3, answer='x=5').hintUsed)
        # 真实闭环 payload：answers 是 {题号: 作答}，提示条件由 answerMeta 逐题携带
        payload = practice_payload()
        payload['answerMeta'] = [{'id': 1, 'hintUsed': True}, {'id': 2, 'hintUsed': False}]
        docs, _ = ev.practice_docs(payload, 'run-real-hint-1')
        d = {x['id']: x for x in docs}
        self.assertEqual(d['practice:run-real-hint-1:q1']['hintUsed'], True)
        self.assertEqual(d['practice:run-real-hint-1:q2']['hintUsed'], False)
        self.assertEqual(d['practice:run-real-hint-1:q2']['difficulty'], '中档')
        self.assertEqual(d['practice:run-real-hint-1:q1']['answer'], 'B')
        # 没有显式 answerMeta（旧载荷）绝不默认成“未使用提示”
        docs2, _ = ev.practice_docs(practice_payload(), 'run-real-hint-2')
        for doc in docs2:
            self.assertNotIn('hintUsed', doc)
        # answerMeta 只认显式布尔值，其他形态/缺 id 不写入
        payload3 = practice_payload()
        payload3['answerMeta'] = [{'id': 1, 'hintUsed': 'false'}, {'hintUsed': True}, {'id': 2}]
        docs3, _ = ev.practice_docs(payload3, 'run-real-hint-3')
        for doc in docs3:
            self.assertNotIn('hintUsed', doc)
        # 有记录后才显示提示条件；真正的可比较数据由下面 WPF 真实服务正向联验产生
        s = self.store()
        ws = Workspace(self.root, SALT)
        ws.round2_store = s
        hand_off(ws, payload, run_id='run-real-hint-4', round2_store=s)
        f = self.ok(s, 'GET', '/round2/growth/feedback')
        obs = {o['id']: o for o in {t['topic']: t for t in f['topics']}['一次函数']['observations']}
        self.assertEqual(obs['practice:run-real-hint-4:q1']['hintLabel'], '使用了提示')
        self.assertEqual(obs['practice:run-real-hint-4:q2']['hintLabel'], '未使用提示')
        self.assertEqual(obs['practice:run-real-hint-4:q1']['difficultyLabel'], '基础')
        self.assertEqual(obs['practice:run-real-hint-4:q2']['difficultyLabel'], '中档')
        self.assertEqual(obs['practice:run-real-hint-4:q2']['questionType'], 'solve')

    def test_comparable_samples_and_condition_guards(self):
        s = self.store()
        # A：同来源、同难度、同提示条件（未使用提示）→ 可比，仅说明这些题目
        for i, oc in enumerate(['correct', 'correct', 'wrong', 'correct'], start=1):
            self.add(s, f'a-{i}', source='practice', subject='数学', topic='一次函数', outcome=oc,
                     difficulty='基础', hintUsed=False, questionType='choice')
        # B：难度明显不同 → 不比较
        for i, (oc, diff) in enumerate([('correct', '基础'), ('correct', '基础'), ('wrong', '挑战'), ('correct', '挑战')], start=1):
            self.add(s, f'b-{i}', source='practice', subject='数学', topic='二次函数', outcome=oc,
                     difficulty=diff, hintUsed=False)
        # C：难度/来源相同，但提示条件有真实记录且前后不同 → 标注“提示条件变化”，不说独立成就是无条件比较
        for i, (oc, hint) in enumerate([('correct', True), ('wrong', True), ('correct', False), ('correct', False)], start=1):
            self.add(s, f'c-{i}', source='practice', subject='数学', topic='方程与不等式', outcome=oc,
                     difficulty='中档', hintUsed=hint)
        # D：缺提示记录 → 不判断变化（“质量守恒”是知识包别名，归并为概念全名“质量守恒定律”）
        for i, oc in enumerate(['correct', 'correct', 'wrong', 'correct'], start=1):
            self.add(s, f'd-{i}', source='practice', subject='化学', topic='质量守恒', outcome=oc, difficulty='基础')
        # E：样本不足
        for i, oc in enumerate(['correct', 'wrong', 'correct'], start=1):
            self.add(s, f'e-{i}', source='practice', subject='物理', topic='力与运动', outcome=oc,
                     difficulty='基础', hintUsed=False)
        # F：同条件连续 5 次正确 → 只说明这些题，不写成整章掌握
        for i in range(1, 6):
            self.add(s, f'f-{i}', source='practice', subject='数学', topic='整式加减', outcome='correct',
                     difficulty='基础', hintUsed=False)
        before = self.snapshot(s)
        f = self.ok(s, 'GET', '/round2/growth/feedback')
        self.assertEqual(self.snapshot(s), before)
        self.assertEqual(f['modelRequests'], 0)
        topics = {t['topic']: t for t in f['topics']}
        a = topics['一次函数']
        self.assertTrue(a['comparable'])
        self.assertEqual((a['change']['from'], a['change']['to']), (1.0, 0.5))
        self.assertEqual(a['change']['kind'], 'accuracy')
        self.assertIn('4 次', a['change']['note'])
        self.assertIn('基础', a['change']['basis']['difficulty'])
        self.assertIn('未使用提示', a['change']['note'])
        self.assertIn('不代表整章掌握', a['change']['scope'])
        self.assertNotIn('独立完成', a['change']['note'])
        # B 难度不同
        b = topics['二次函数']
        self.assertFalse(b['comparable'])
        self.assertIsNone(b['change'])
        self.assertIn('难度不同', b['reason'])
        self.assertEqual((b['answers'], b['wrong']), (4, 1))
        # C 提示条件变化：明确标注两种条件与正确率事实
        c = topics['方程与不等式']
        self.assertTrue(c['comparable'])
        self.assertEqual(c['change']['kind'], 'support_change')
        self.assertTrue(c['change']['hintChanged'])
        self.assertEqual((c['change']['hintBefore'], c['change']['hintAfter']), ('使用了提示', '未使用提示'))
        self.assertIn('提示条件', c['change']['note'])
        self.assertEqual((c['change']['from'], c['change']['to']), (0.5, 1.0))
        # D 未记录提示
        d = topics['质量守恒定律']
        self.assertFalse(d['comparable'])
        self.assertIn('未记录是否使用提示', d['reason'])
        self.assertTrue(all(o['hintLabel'] == '未记录是否使用提示' for o in d['observations']))
        # E 样本不足
        e = topics['力与运动']
        self.assertFalse(e['comparable'])
        self.assertIn('可比样本不足', e['reason'])
        # F 连续正确 ≠ 整章掌握
        ff = topics['整式加减']
        self.assertTrue(ff['comparable'])
        self.assertEqual((ff['change']['from'], ff['change']['to']), (1.0, 1.0))
        self.assertIn('不代表整章掌握', ff['change']['scope'])
        changed = {(x['subject'], x['topic']) for x in f['comparableChanges']}
        self.assertEqual(changed, {('数学', '一次函数'), ('数学', '方程与不等式'), ('数学', '整式加减')})
        self.assertEqual(len(f['changes']), 3)
        self.assertTrue(any('一次函数' in x['headline'] for x in f['changes']))
        self.assertTrue(any('二次函数' == x['topic'] for x in f['stuck']))
        self.assertTrue(any('一次函数' == x['topic'] for x in f['stuck']))
        self.assertTrue(any(x['topic'] == '质量守恒定律' for x in f['insufficient']))
        # 没有任何一项结论把连续正确写成稳定/掌握
        text = json.dumps(f, ensure_ascii=False)
        self.assertNotIn('inferredMastery": true', text)
        self.assertNotIn('已掌握整章', text)
        # 地图：连续 5 次正确仍只是“有作答记录，仅限这些题目”，不推断掌握
        m = self.ok(s, 'GET', '/round2/growth/map')
        fnode = next(n for n in m['nodes'] if n['topic'] == '整式加减')
        self.assertFalse(fnode['inferredMastery'])
        self.assertEqual(fnode['masteryClaim'], '')
        self.assertIn('不代表整章掌握', fnode['note'])
        self.assertNotEqual(fnode['state'], 'stable')
        self.assertIn('待验证', fnode['masteryNote'])
        self.assertEqual(f['modelRequests'], 0)

    def test_skip_verify_and_reminders_are_side_effect_free_and_not_repeated(self):
        s = self.store()
        self.add(s, 'disc-1', source='chat', subject='物理', topic='力与运动', outcome='discussed',
                 question='请讲讲力与运动')
        self.add(s, 'sr-1', source='chat', subject='化学', topic='质量守恒', outcome='correct', selfReport=True)
        self.add(s, 'ans-1', source='practice', subject='数学', topic='一次函数', outcome='wrong', difficulty='基础')
        before = self.snapshot(s)
        f = self.ok(s, 'GET', '/round2/growth/feedback')
        vrem = [r for r in f['reminders'] if r['kind'] == 'verify']
        self.assertTrue(vrem)
        target = next(r for r in vrem if r['topic'] == '力与运动')
        key = target['key']
        self.assertTrue(key.startswith('verify:'))
        # 开始新任务/出现新证据后，旧验证邀请收起（key 绑定最新证据）
        self.add(s, 'disc-2', source='chat', subject='物理', topic='力与运动', outcome='discussed',
                 question='再讲讲力与运动')
        before = self.snapshot(s)
        f_new = self.ok(s, 'GET', '/round2/growth/feedback')
        new_keys = {x['key'] for x in f_new['reminders'] if x['kind'] == 'verify'}
        self.assertNotIn(key, new_keys)
        newer = next(x for x in f_new['reminders'] if x['kind'] == 'verify' and x['topic'] == '力与运动')
        key = newer['key']
        # 忽略一条提醒：不写证据、不改自评；同一证据不再反复出现
        r = self.ok(s, 'POST', '/round2/growth/reminders/stop', json={'reminderKey': key})
        self.assertTrue(r['dismissed'])
        self.assertFalse(r['evidenceChanged'])
        self.assertEqual(r['modelRequests'], 0)
        for _ in range(2):
            f2 = self.ok(s, 'GET', '/round2/growth/feedback')
            self.assertNotIn(key, [x['key'] for x in f2['reminders']])
        # 停止全部提醒 / 恢复
        st = self.ok(s, 'POST', '/round2/growth/reminders/stop', json={'stop': True})
        self.assertTrue(st['remindersStopped'])
        self.assertFalse(st['evidenceChanged'])
        f3 = self.ok(s, 'GET', '/round2/growth/feedback')
        self.assertEqual(f3['reminders'], [])
        self.assertTrue({c['key']: c for c in f3['cards']}['reminders']['stopped'])
        self.assertEqual(self.snapshot(s), before)
        self.ok(s, 'POST', '/round2/growth/reminders/stop', json={'stop': False})
        f4 = self.ok(s, 'GET', '/round2/growth/feedback')
        self.assertNotIn(key, [x['key'] for x in f4['reminders']])
        # 验证可跳过：只写 growthstate，不写负面证据，不改自评，不调模型
        sk = self.ok(s, 'POST', '/round2/growth/verification/skip', json={'skip': True})
        self.assertTrue(sk['verificationSkipped'])
        self.assertFalse(sk['evidenceChanged'])
        self.assertFalse(sk['selfReportChanged'])
        self.assertFalse(sk['notebookChanged'])
        self.assertEqual(sk['modelRequests'], 0)
        f5 = self.ok(s, 'GET', '/round2/growth/feedback')
        self.assertTrue(f5['skippedVerification'])
        self.assertTrue({c['key']: c for c in f5['cards']}['verification']['skipped'])
        self.assertFalse([x for x in f5['reminders'] if x['kind'] == 'verify'])
        self.assertFalse([x for x in f5['nextSteps'] if x['kind'] == 'verify'])
        self.assertEqual(self.snapshot(s), before)
        self.assertEqual(len(s.list(ev.K_EVENT)), 4)
        sr = s.get(ev.K_EVENT, 'sr-1')
        self.assertEqual((sr['selfReport'], sr['outcome'], sr['evidenceKind']), (True, 'correct', 'self_report'))
        self.assertFalse(sr.get('corrected'))
        self.ok(s, 'POST', '/round2/growth/verification/skip', json={'skip': False})
        # 取消跳过后，验证邀请恢复；但已被忽略的那条（disc-2）仍不再出现
        f6 = self.ok(s, 'GET', '/round2/growth/feedback')
        old_keys = {x['key'] for x in f6['reminders'] if x['kind'] == 'verify'}
        self.assertNotIn(key, old_keys)
        self.assertNotIn('力与运动', [x['topic'] for x in f6['reminders'] if x['kind'] == 'verify'])
        self.assertTrue([x for x in f6['nextSteps'] if x['kind'] == 'verify'])
        self.assertEqual(self.snapshot(s), before)
        # 跳过验证后仍可继续使用其它控制并且状态持久
        st2 = self.ok(s, 'POST', '/round2/growth/reminders/stop', json={'stop': True})
        self.assertTrue(st2['remindersStopped'])
        reopened = growth._growth_state(s)
        self.assertTrue(reopened['remindersStopped'])

    def test_confirmed_correction_updates_feedback_and_keeps_profile_and_self_report(self):
        s = self.store()
        ws = Workspace(self.root, SALT)
        ws.round2_store = s
        base = study.archive_root(self.root)
        base.mkdir(parents=True, exist_ok=True)
        profile = base / 'profile.md'
        profile.write_text('# 学习者画像（虚构原文）\n稳健、偏重理解；不得被反馈/地图/更正改写。\n', encoding='utf-8')
        profile_before = profile.read_bytes()
        self.add(s, 'sr-1', source='chat', subject='数学', topic='一次函数', outcome='wrong', selfReport=True)
        for i, oc in enumerate(['correct', 'correct', 'wrong', 'correct'], start=1):
            self.add(s, f'a-{i}', source='practice', subject='数学', topic='一次函数', outcome=oc,
                     difficulty='基础', hintUsed=False)
        before = self.ok(s, 'GET', '/round2/growth/feedback')
        t = {x['topic']: x for x in before['topics']}['一次函数']
        self.assertTrue(t['comparable'])
        self.assertEqual((t['change']['from'], t['change']['to']), (1.0, 0.5))
        sr_before = copy.deepcopy(s.get(ev.K_EVENT, 'sr-1'))
        m_before = self.ok(s, 'GET', '/round2/growth/map')
        node = next(n for n in m_before['nodes'] if n['topic'] == '一次函数')
        self.assertEqual((node['answers'], node['wrong']), (4, 1))
        # 8B 单题更正：wrong → correct
        p = self.ok(s, 'POST', '/round2/evidence/corrections/preview',
                    json={'eventId': 'a-3', 'correctOutcome': 'correct', 'reason': 'misjudged'})
        self.assertFalse(p['writes'])
        self.assertEqual(p['modelRequests'], 0)
        c = self.ok(s, 'POST', '/round2/evidence/corrections/confirm',
                    json={'eventId': 'a-3', 'correctOutcome': 'correct', 'reason': 'misjudged',
                          'version': p['version'], 'requestId': 'req-stage9-corr-0001'})
        self.assertTrue(c['written'])
        fixed = s.get(ev.K_EVENT, 'a-3')
        self.assertEqual((fixed['outcome'], fixed['corrected'], fixed['originalOutcome']), ('correct', True, 'wrong'))
        after = self.ok(s, 'GET', '/round2/growth/feedback')
        t2 = {x['topic']: x for x in after['topics']}['一次函数']
        self.assertEqual((t2['answers'], t2['correct'], t2['wrong'], t2['correctedCount']), (4, 4, 0, 1))
        self.assertFalse(t2['comparable'])
        self.assertIsNone(t2['change'])
        self.assertIn('已更正', t2['reason'])
        self.assertEqual(after['comparableChanges'], [])
        obs = {o['id']: o for o in t2['observations']}
        self.assertTrue(obs['a-3']['corrected'])
        self.assertIn('已由学生确认更正', obs['a-3']['correctedNote'])
        self.assertFalse(obs['a-3']['comparisonEligible'])
        self.assertTrue(obs['a-1']['comparisonEligible'])
        # 地图同步：按更正后的结果计入事实，仍不推断掌握
        m = self.ok(s, 'GET', '/round2/growth/map')
        node2 = next(n for n in m['nodes'] if n['topic'] == '一次函数')
        self.assertEqual((node2['answers'], node2['correct'], node2['wrong'], node2['correctedCount']), (4, 4, 0, 1))
        self.assertFalse(node2['inferredMastery'])
        self.assertNotEqual(node2['state'], 'stable')
        detail = self.ok(s, 'GET', '/round2/growth/map/nodes/' + node2['id'])
        tl = {o['id']: o for o in detail['timeline']}
        self.assertTrue(tl['a-3']['corrected'])
        self.assertEqual(tl['a-3']['outcomeLabel'], '正确')
        # 自评/画像不被改写
        self.assertEqual(s.get(ev.K_EVENT, 'sr-1'), sr_before)
        self.assertEqual(profile.read_bytes(), profile_before)
        self.assertEqual(study.read_archive(self.root)['profile'],
                         '# 学习者画像（虚构原文）\n稳健、偏重理解；不得被反馈/地图/更正改写。\n')
        self.assertEqual(len(s.list(ev.K_EVENT)), 5)

    def test_teacher_and_other_student_cannot_read_or_change_growth(self):
        teacher = self.store(role='teacher')
        self.err(teacher, 'GET', '/round2/growth/feedback', 403)
        self.err(teacher, 'GET', '/round2/growth/map', 403)
        self.err(teacher, 'GET', '/round2/growth/subjects', 403)
        self.err(teacher, 'GET', '/round2/growth/subjects?subject=数学', 403)
        self.err(teacher, 'POST', '/round2/growth/verification/skip', 403, json={'skip': True})
        self.err(teacher, 'POST', '/round2/growth/reminders/stop', 403, json={'stop': True})
        self.err(teacher, 'POST', '/round2/growth/map/rebuild', 403)
        self.err(teacher, 'POST', '/round2/growth/map/corrections/preview', 403, json={'eventId': 'a-1'})
        self.err(teacher, 'POST', '/round2/growth/map/corrections/confirm', 403,
                 json={'eventId': 'a-1', 'topic': '二次函数', 'version': 'x' * 20, 'requestId': 'req-teacher-0001'})
        self.err(teacher, 'GET', '/round2/growth/map/nodes/n_abc', 403)
        self.err(teacher, 'POST', '/round2/growth/map/nodes/n_abc/remove', 403, json={})
        # 两个学生：完全隔离
        s1 = self.store(root=self.root / 's1', username='stage9-s1')
        s2 = self.store(root=self.root / 's2', username='stage9-s2')
        self.add(s1, 'a-1', source='practice', subject='数学', topic='一次函数', outcome='correct', difficulty='基础')
        node = self.ok(s1, 'GET', '/round2/growth/map')['nodes'][0]
        self.ok(s2, 'GET', '/round2/growth/feedback')['empty']
        self.assertEqual(self.ok(s2, 'GET', '/round2/growth/map')['nodes'], [])
        self.err(s2, 'GET', '/round2/growth/map/nodes/' + node['id'], 404)
        self.err(s2, 'POST', '/round2/growth/map/corrections/preview', 404, json={'eventId': 'a-1', 'topic': '二次函数'})
        self.err(s2, 'POST', '/round2/growth/map/nodes/' + node['id'] + '/remove', 404, json={})
        # s1 的记录未受任何影响
        self.assertEqual(len(self.ok(s1, 'GET', '/round2/growth/map')['nodes']), 1)
        self.assertEqual(len(s1.list(ev.K_EVENT)), 1)
        self.assertEqual(growth._growth_state(s1).get('excludedEvidence'), {})
        self.assertEqual(growth._growth_state(s1).get('mappings'), {})


class GrowthMapStage9Tests(Base):
    def test_map_only_valid_contacts_same_name_cross_subject_and_out_of_pack(self):
        s = self.store()
        # 浏览简介 / 仅自评 / 生成未作答（pending）都不入图
        self.add(s, 'read-1', source='chat', subject='数学', topic='一次函数', outcome='read')
        self.add(s, 'sr-1', source='chat', subject='数学', topic='二次函数', outcome='correct', selfReport=True)
        pending = self.add(s, 'pending-1', source='practice', subject='数学', topic='因式分解', outcome='wrong')
        doc = s.get(ev.K_EVENT, 'pending-1')
        doc['status'] = 'pending'
        s.put(ev.K_EVENT, 'pending-1', doc)
        # 有效讨论：只标已讨论/待验证
        self.add(s, 'disc-1', source='chat', subject='数学', topic='一次函数', outcome='discussed')
        # 同名跨学科（不是知识包别名）：数学|同名专题 与 物理|同名专题 两个节点
        self.add(s, 'same-math', source='practice', subject='数学', topic='同名专题', outcome='correct', difficulty='基础')
        self.add(s, 'same-physics', source='practice', subject='物理', topic='同名专题', outcome='wrong', difficulty='基础')
        # 包外概念独立出现
        self.add(s, 'out-1', source='practice', subject='数学', topic='贝叶斯定理', outcome='correct', difficulty='基础')
        # 作业点评的旧写法：subject=topic 应与 数学|二次函数 合并，不出现“二次函数|二次函数”两套
        self.add(s, 'grad-1', source='grading', subject='二次函数', topic='二次函数', outcome='wrong')
        self.add(s, 'math-2th', source='practice', subject='数学', topic='二次函数', outcome='correct', difficulty='基础')
        before = self.snapshot(s)
        m = self.ok(s, 'GET', '/round2/growth/map')
        self.assertEqual(self.snapshot(s), before)
        self.assertEqual((m['modelRequests'], m['writes']), (0, False))
        self.assertEqual((m['defaultView'], m['view']), ('personal', 'personal'))
        self.assertEqual(m['views'], ['personal', 'subject'])
        self.assertEqual(m['catalog']['conceptCount'], 118)
        self.assertEqual(m['catalog']['edgeCount'], 163)
        self.assertEqual(m['catalog']['subjects'], ['数学', '物理', '化学'])
        nodes = m['nodes']
        by_key = {(n['subject'], n['topic']): n for n in nodes}
        self.assertEqual(set(by_key), {('数学', '一次函数'), ('数学', '同名专题'), ('物理', '同名专题'),
                                       ('数学', '贝叶斯定理'), ('数学', '二次函数')})
        self.assertNotIn('因式分解', [n['topic'] for n in nodes])
        self.assertNotIn('英语', [n['subject'] for n in nodes])
        disc = by_key[('数学', '一次函数')]
        self.assertEqual((disc['state'], disc['answers'], disc['discussions']), ('discussed', 0, 1))
        self.assertFalse(disc['inferredMastery'])
        self.assertIn('掌握情况待验证', disc['masteryNote'])
        self.assertIn('掌握情况待验证', disc['note'])
        self.assertEqual(disc['stateLabel'], '已讨论，掌握情况待验证')
        self.assertEqual(by_key[('数学', '同名专题')]['id'] != by_key[('物理', '同名专题')]['id'], True)
        self.assertEqual(by_key[('物理', '同名专题')]['subject'], '物理')
        self.assertTrue(by_key[('物理', '同名专题')]['id'].startswith('n_'))
        out = by_key[('数学', '贝叶斯定理')]
        self.assertEqual((out['answers'], out['inferredMastery']), (1, False))
        self.assertIn('不代表整章掌握', out['note'])
        two = by_key[('数学', '二次函数')]
        self.assertEqual((two['answers'], two['correct'], two['wrong'], two['selfReports']), (2, 1, 1, 1))
        self.assertFalse(any(n['subject'] == '二次函数' for n in nodes))
        # 筛选：按学科 / 关键词
        phy = self.ok(s, 'GET', '/round2/growth/map?subject=物理')
        self.assertEqual([n['topic'] for n in phy['nodes']], ['同名专题'])
        q = self.ok(s, 'GET', '/round2/growth/map?query=贝叶斯')
        self.assertEqual([n['topic'] for n in q['nodes']], ['贝叶斯定理'])
        q2 = self.ok(s, 'GET', '/round2/growth/map?query=函数')
        self.assertEqual({n['topic'] for n in q2['nodes']}, {'一次函数', '二次函数'})
        self.assertEqual(q2['allTotal'], len(nodes))
        self.assertEqual(phy['allTotal'], len(nodes))
        subj = {x['subject']: x['count'] for x in m['subjects']}
        self.assertEqual(subj['数学'], 4)
        self.assertEqual(subj['物理'], 1)
        # 包外概念节点详情：缺可靠关系留空，不编造
        d = self.ok(s, 'GET', '/round2/growth/map/nodes/' + out['id'])
        self.assertEqual(d['expansion']['prerequisites'], [])
        self.assertEqual(d['expansion']['related'], [])
        self.assertEqual(d['expansion']['next'], [])
        self.assertIn('不在内置', d['expansion']['note'])
        self.assertEqual((d['modelRequests'], d['writes']), (0, False))

    def test_node_detail_timeline_local_expansion_and_concept_preview_not_recorded(self):
        s = self.store()
        self.add(s, 'ans-1', source='practice', subject='数学', topic='一元二次方程', outcome='correct',
                 difficulty='基础', question='一元二次方程 x²-5x+6=0 的解是？', answer='x=2 或 x=3')
        m = self.ok(s, 'GET', '/round2/growth/map')
        self.assertEqual([n['topic'] for n in m['nodes']], ['一元二次方程'])
        node = m['nodes'][0]
        d = self.ok(s, 'GET', '/round2/growth/map/nodes/' + node['id'])
        exp = d['expansion']
        self.assertTrue(exp['prerequisites'])
        self.assertEqual({x['name'] for x in exp['prerequisites']}, {'一元一次方程', '因式分解', '配方法'})
        self.assertTrue(all(x['label'] == '建议了解' and x['relation'] == 'prerequisite' for x in exp['prerequisites']))
        names = {x['name'] for x in exp['related']} | {x['name'] for x in exp['next']}
        self.assertIn('二次函数', names)
        for group in ('prerequisites', 'related', 'next'):
            for item in exp[group]:
                self.assertTrue(item['summary'])
                self.assertTrue(item['keyPoints'])
                self.assertTrue(item['startPrompt'])
                self.assertEqual(item['label'], '建议了解')
                self.assertFalse(item['inMap'])
                self.assertNotIn('已掌握整章', item['reason'])
                self.assertNotIn('掌握度', item['reason'])
        two = next(x for x in (exp['related'] + exp['next']) if x['name'] == '二次函数')
        self.assertIn('抛物线', two['summary'])
        self.assertEqual(two['mapNodeId'], growth._node_id('数学', '二次函数'))
        self.assertEqual(two['relationLabel'], '相关知识' if any(x['name'] == '二次函数' for x in exp['related']) else '后续知识')
        # 查看简介/拓展详情不入图、不写证据、不请求模型
        before = self.snapshot(s)
        self.assertEqual((d['modelRequests'], d['writes']), (0, False))
        self.assertEqual(self.snapshot(s), before)
        self.assertEqual([n['topic'] for n in self.ok(s, 'GET', '/round2/growth/map')['nodes']], ['一元二次方程'])
        # 发生有效讨论后自动纳入二次函数：只标已讨论/待验证
        out = ev.record_chat_evidence(s, turn_id='turn-9b-exp-1', prompt='请具体讲讲二次函数的图像和对称轴',
                                      action='coach', mode='studio', job_id='job-9b-1', session_id='sess-9b-1')
        self.assertEqual(out['discussion'], 1)
        m2 = self.ok(s, 'GET', '/round2/growth/map')
        by_topic = {n['topic']: n for n in m2['nodes']}
        self.assertIn('二次函数', by_topic)
        two_node = by_topic['二次函数']
        self.assertEqual((two_node['state'], two_node['answers'], two_node['discussions']), ('discussed', 0, 1))
        self.assertFalse(two_node['inferredMastery'])
        self.assertIn('待验证', two_node['masteryNote'])
        # 时间线：真实题目/作答/日期/来源/提示与难度（缺记录写未记录），可回到原讨论
        d2 = self.ok(s, 'GET', '/round2/growth/map/nodes/' + by_topic['二次函数']['id'])
        self.assertEqual(d2['timelineCount'], 1)
        item = d2['timeline'][0]
        self.assertEqual(item['sourceLabel'], '聊天讨论')
        self.assertEqual(item['review']['kind'], 'turn')
        self.assertEqual((item['review']['sessionId'], item['review']['turnId']), ('sess-9b-1', 'turn-9b-exp-1'))
        self.assertEqual(item['review']['label'], '回到原对话')
        self.assertEqual(item['hintLabel'], '未记录是否使用提示')
        self.assertEqual(item['difficultyLabel'], '未记录')
        self.assertTrue(item['question'].startswith('请具体讲讲二次函数'))
        d1 = self.ok(s, 'GET', '/round2/growth/map/nodes/' + node['id'])
        row = d1['timeline'][0]
        self.assertEqual((row['question'], row['answer']), ('一元二次方程 x²-5x+6=0 的解是？', 'x=2 或 x=3'))
        self.assertEqual((row['difficultyLabel'], row['hintLabel']), ('基础', '未记录是否使用提示'))
        self.assertEqual(row['review']['kind'], 'record')
        self.assertIn('原作答保存在这条证据中', row['review']['label'])
        # 现在二次函数已在图里 → 一元二次方程的拓展会标 inMap=True（仍只是“建议了解”）
        d3 = self.ok(s, 'GET', '/round2/growth/map/nodes/' + node['id'])
        two3 = next(x for x in (d3['expansion']['related'] + d3['expansion']['next']) if x['name'] == '二次函数')
        self.assertTrue(two3['inMap'])
        # 前一节点选中后切换节点：每个节点详情独立（界面收起由 WPF 负责）
        self.assertEqual(len(d3['timeline']), 1)
        self.assertNotEqual(d2['node']['id'], d3['node']['id'])

    def test_deleted_source_is_withdrawn_without_leaking_text(self):
        s = self.store()
        ev.record_chat_evidence(s, turn_id='turn-del-1', prompt='S9-DELETED-MARK 请讲讲二次函数的图像',
                                action='coach', mode='studio', job_id='job-del-1', session_id='sess-del-1')
        self.add(s, 'sr-1', source='chat', subject='数学', topic='二次函数', outcome='correct', selfReport=True)
        self.add(s, 'a-keep', source='practice', subject='数学', topic='一次函数', outcome='correct', difficulty='基础')
        self.add(s, 'a-gone', source='practice', subject='数学', topic='一次函数', outcome='wrong', difficulty='基础',
                 question='S9-EVIDENCE-DELETED 虚构题面不应出现在任何读取结果中')
        m0 = self.ok(s, 'GET', '/round2/growth/map')
        self.assertEqual({n['topic'] for n in m0['nodes']}, {'二次函数', '一次函数'})
        d0 = self.ok(s, 'GET', '/round2/growth/map/nodes/' + growth._node_id('数学', '二次函数'))
        self.assertIn('S9-DELETED-MARK', d0['timeline'][0]['question'])
        self.assertIn('sess-del-1', json.dumps(d0, ensure_ascii=False))
        # 1) 会话移入回收站（与真实回收站相同的隐藏标记/条目语义）
        trashed = trash.move_to_trash(s, source_kind='session', source_id='sess-del-1', title='虚构会话',
                                      payload={'session': {'id': 'sess-del-1', 'title': '虚构会话'},
                                               'turns': [{'id': 'turn-del-1', 'question': 'S9-DELETED-MARK'}]})
        self.assertTrue(trashed['item']['id'])
        # 2) 单条证据来源被隐藏（与回收站隐藏标记相同的语义；原事件文档不删除，只是视图撤下）
        mid = trash._mark_id('evidence', 'a-gone')
        s.put(trash.KIND_MARK, mid, {'kind': trash.KIND_MARK, 'id': mid, 'sourceKind': 'evidence',
                                     'sourceId': 'a-gone', 'trashId': 'tr-stage9-fake', 'at': '2026-12-01T00:00:00Z'})
        self.assertTrue(trash.is_hidden(s, 'evidence', 'a-gone'))
        m = self.ok(s, 'GET', '/round2/growth/map')
        self.assertEqual([(n['subject'], n['topic']) for n in m['nodes']], [('数学', '一次函数')])
        node = m['nodes'][0]
        self.assertEqual((node['answers'], node['correct'], node['wrong']), (1, 1, 0))
        self.assertEqual(m['withdrawn']['count'], 2)
        self.assertIn('无法回看', m['withdrawn']['note'])
        blob = json.dumps(m, ensure_ascii=False)
        for leaked in ('S9-DELETED-MARK', 'S9-EVIDENCE-DELETED', 'sess-del-1', 'turn-del-1', '虚构题面不应出现'):
            self.assertNotIn(leaked, blob)
        # 详情/时间线：撤下的记录不出现；被删话题节点 404，不跳到同名对话
        d = self.ok(s, 'GET', '/round2/growth/map/nodes/' + node['id'])
        dblob = json.dumps(d, ensure_ascii=False)
        for leaked in ('S9-DELETED-MARK', 'S9-EVIDENCE-DELETED', 'turn-del-1', 'sess-del-1'):
            self.assertNotIn(leaked, dblob)
        self.assertEqual([o['id'] for o in d['timeline']], ['a-keep'])
        self.err(s, 'GET', '/round2/growth/map/nodes/' + growth._node_id('数学', '二次函数'), 404)
        # 反馈同样撤下，不露原文；自评记录不受牵连
        f = self.ok(s, 'GET', '/round2/growth/feedback')
        fblob = json.dumps(f, ensure_ascii=False)
        for leaked in ('S9-DELETED-MARK', 'S9-EVIDENCE-DELETED', 'turn-del-1', 'sess-del-1'):
            self.assertNotIn(leaked, fblob)
        self.assertEqual(f['counts']['answers'], 1)
        self.assertEqual(f['counts']['discussions'], 0)
        self.assertEqual(f['counts']['selfReports'], 1)
        self.assertEqual(f['withdrawn']['count'], 2)
        self.assertIn('二次函数', [t['topic'] for t in f['topics']])
        two = next(t for t in f['topics'] if t['topic'] == '二次函数')
        self.assertEqual((two['answers'], two['discussions'], two['selfReports']), (0, 0, 1))
        self.assertEqual(two['observations'], [])
        self.assertIsNone(two['change'])
        self.assertEqual(s.get(ev.K_EVENT, 'sr-1')['selfReport'], True)
        # 原始事件仍在（只是视图撤下），不会因撤下而丢证据/笔记
        self.assertEqual(len(s.list(ev.K_EVENT)), 4)
        # 删除来源后不能修正归类
        self.err(s, 'POST', '/round2/growth/map/corrections/preview', 404,
                 json={'eventId': 'a-gone', 'topic': '一次函数'})

    def test_mapping_correction_exclusion_preview_confirm_and_rebuild(self):
        s = self.store()
        self.add(s, 'm-1', source='practice', subject='数学', topic='二次函数', outcome='correct', difficulty='基础')
        self.add(s, 'r-1', source='practice', subject='数学', topic='因式分解', outcome='correct', difficulty='基础')
        self.add(s, 'r-2', source='practice', subject='数学', topic='因式分解', outcome='wrong', difficulty='基础')
        before_count = len(s.list(ev.K_EVENT))
        m0 = self.ok(s, 'GET', '/round2/growth/map')
        self.assertEqual({n['topic'] for n in m0['nodes']}, {'二次函数', '因式分解'})
        # ---------- 归类修正：预览只读
        pv = self.ok(s, 'POST', '/round2/growth/map/corrections/preview',
                     json={'eventId': 'm-1', 'subject': '物理', 'topic': '函数', 'reason': '跨学科归类错误'})
        self.assertEqual((pv['writes'], pv['modelRequests']), (False, 0))
        p = pv['preview']
        self.assertEqual((p['action'], p['before']['subject'], p['before']['topic']), ('move', '数学', '二次函数'))
        self.assertEqual((p['after']['subject'], p['after']['topic'], p['after']['nodeExists']), ('物理', '函数', True))
        self.assertTrue(all(p['kept'][k] for k in ('originalEvidence', 'conversation', 'excerpts', 'selfReport', 'notebook', 'masteryHistory')))
        self.assertEqual(p['event']['id'], 'm-1')
        # 预览不写状态
        m1 = self.ok(s, 'GET', '/round2/growth/map')
        self.assertEqual({n['topic'] for n in m1['nodes']}, {'二次函数', '因式分解'})
        self.assertEqual(growth._growth_state(s).get('mappings'), {})
        # 陈旧版本 → 409，不写
        self.err(s, 'POST', '/round2/growth/map/corrections/confirm', 409,
                 json={'eventId': 'm-1', 'subject': '物理', 'topic': '函数', 'version': '0' * 32,
                       'requestId': 'req-stage9-map-0001'})
        self.assertEqual(growth._growth_state(s).get('mappings'), {})
        cf = self.ok(s, 'POST', '/round2/growth/map/corrections/confirm',
                     json={'eventId': 'm-1', 'subject': '物理', 'topic': '函数', 'reason': '跨学科归类错误',
                           'version': pv['version'], 'requestId': 'req-stage9-map-0001'})
        self.assertTrue(cf['written'])
        self.assertFalse(cf['evidenceDeleted'])
        self.assertTrue(cf['sourceKept'])
        self.assertEqual((cf['modelRequests'], cf['action']), (0, 'move'))
        # 幂等：同一 requestId 重复确认无副作用
        again = self.ok(s, 'POST', '/round2/growth/map/corrections/confirm',
                        json={'eventId': 'm-1', 'subject': '物理', 'topic': '函数', 'version': pv['version'],
                              'requestId': 'req-stage9-map-0001'})
        self.assertTrue(again['alreadyConfirmed'])
        self.assertFalse(again['written'])
        m2 = self.ok(s, 'GET', '/round2/growth/map')
        self.assertEqual({(n['subject'], n['topic']) for n in m2['nodes']},
                         {('物理', '函数'), ('数学', '因式分解')})
        self.assertNotIn(('数学', '二次函数'), {(n['subject'], n['topic']) for n in m2['nodes']})
        # 原始证据不改写
        raw = s.get(ev.K_EVENT, 'm-1')
        self.assertEqual((raw['subject'], raw['topic'], raw['outcome']), ('数学', '二次函数', 'correct'))
        # 同一归类再改回来？先验证 rebuild 保留映射
        rb = self.ok(s, 'POST', '/round2/growth/map/rebuild')
        self.assertTrue(rb['rebuilt'])
        self.assertEqual((rb['revivedFromRemoved'], rb['modelRequests']), (0, 0))
        self.assertEqual(rb['mappingsCount'], 1)
        m3 = self.ok(s, 'GET', '/round2/growth/map')
        self.assertEqual({(n['subject'], n['topic']) for n in m3['nodes']},
                         {('物理', '函数'), ('数学', '因式分解')})
        # 归类无变化 → 422
        self.err(s, 'POST', '/round2/growth/map/corrections/preview', 422,
                 json={'eventId': 'm-1', 'subject': '物理', 'topic': '函数'})
        # ---------- 移除误收证据：预览显示影响与保留项
        epv = self.ok(s, 'POST', '/round2/growth/map/corrections/preview', json={'eventId': 'r-1', 'exclude': True})
        ep = epv['preview']
        self.assertEqual(ep['action'], 'exclude')
        self.assertEqual(ep['before']['remainingAfter'], 1)
        self.assertTrue(ep['affectedNodes'][0]['stillExists'])
        self.assertIsNone(ep['after'])
        self.assertFalse(epv['writes'])
        ecf = self.ok(s, 'POST', '/round2/growth/map/corrections/confirm',
                      json={'eventId': 'r-1', 'exclude': True, 'reason': '误收', 'version': epv['version'],
                            'requestId': 'req-stage9-map-0002'})
        self.assertTrue(ecf['written'])
        self.assertFalse(ecf['evidenceDeleted'])
        m4 = self.ok(s, 'GET', '/round2/growth/map')
        rnode = next(n for n in m4['nodes'] if n['topic'] == '因式分解')
        self.assertEqual((rnode['answers'], rnode['correct'], rnode['wrong']), (1, 0, 1))
        d4 = self.ok(s, 'GET', '/round2/growth/map/nodes/' + rnode['id'])
        self.assertEqual([o['id'] for o in d4['timeline']], ['r-2'])
        # rebuild 不复活同一被排除的证据
        rb2 = self.ok(s, 'POST', '/round2/growth/map/rebuild')
        self.assertEqual((rb2['revivedFromRemoved'], rb2['revivedFromExcluded']), (0, 0))
        self.assertEqual(rb2['excludedEvidenceCount'], 1)
        m5 = self.ok(s, 'GET', '/round2/growth/map')
        rnode5 = next(n for n in m5['nodes'] if n['topic'] == '因式分解')
        self.assertEqual(rnode5['answers'], 1)
        self.assertEqual(len(s.list(ev.K_EVENT)), before_count)
        # ---------- 人工移除整个节点：仅排除当前证据；rebuild 不复活
        fn_id = growth._node_id('物理', '函数')
        rm = self.ok(s, 'POST', f'/round2/growth/map/nodes/{fn_id}/remove', json={'reason': '误收节点'})
        self.assertTrue(rm['removed'])
        self.assertFalse(rm['evidenceDeleted'])
        self.assertEqual(rm['excludedEvidenceIds'], ['m-1'])
        m6 = self.ok(s, 'GET', '/round2/growth/map')
        self.assertNotIn(fn_id, [n['id'] for n in m6['nodes']])
        self.assertIn(fn_id, [r['id'] for r in m6['removed']])
        rb3 = self.ok(s, 'POST', '/round2/growth/map/rebuild')
        self.assertEqual(rb3['revivedFromRemoved'], 0)
        m7 = self.ok(s, 'GET', '/round2/growth/map')
        self.assertEqual([n['topic'] for n in m7['nodes']], ['因式分解'])
        self.assertEqual(len(s.list(ev.K_EVENT)), before_count)
        self.err(s, 'GET', '/round2/growth/map/nodes/' + fn_id, 404)
        self.err(s, 'POST', '/round2/growth/map/nodes/n_doesnotexist/remove', 404, json={})
        # 证据仍是原始记录：不删自评/笔记的本地文件；不产生模型请求
        self.assertEqual(ev.evidence_summary(s)['total'], before_count)

    def test_empty_dense_and_filter_stability(self):
        s = self.store()
        self.assertEqual(self.ok(s, 'GET', '/round2/growth/map')['nodes'], [])
        fe = self.ok(s, 'GET', '/round2/growth/feedback')
        self.assertTrue(fe['empty'])
        self.assertIn('还没有', fe['emptyNote'])
        self.assertEqual(fe['comparableChanges'], [])
        self.assertEqual(fe['modelRequests'], 0)
        self.assertEqual(len(fe['nextSteps']), 1)
        self.assertEqual(fe['nextSteps'][0]['kind'], 'start')
        # 空地图不提供凭空的建议/掌握
        self.assertEqual(self.ok(s, 'GET', '/round2/growth/subjects')['subjects'][0]['touched'], 0)
        # 密集数据：30 个知识点 × 2 条 = 60 条证据（含跨学科、包外）
        subjects = ['数学', '物理', '化学']
        for i in range(30):
            subj = subjects[i % 3]
            topic = f'密集知识点{i}' if i % 4 else f'密集知识点{i}'
            for j in range(2):
                self.add(s, f'dense-{i}-{j}', source='practice', subject=subj, topic=topic,
                         outcome='correct' if j == 0 else 'wrong', difficulty='基础', hintUsed=False)
        before = self.snapshot(s)
        m = self.ok(s, 'GET', '/round2/growth/map')
        self.assertEqual(len(m['nodes']), 30)
        self.assertEqual(m['total'], 30)
        self.assertEqual(self.snapshot(s), before)
        # 重复读取稳定（顺序/内容一致）
        m2 = self.ok(s, 'GET', '/round2/growth/map')
        self.assertEqual([n['id'] for n in m['nodes']], [n['id'] for n in m2['nodes']])
        self.assertEqual(json.dumps(m['nodes'], ensure_ascii=False, sort_keys=True),
                         json.dumps(m2['nodes'], ensure_ascii=False, sort_keys=True))
        # 学科筛选 + 关键词筛选可叠加
        math = self.ok(s, 'GET', '/round2/growth/map?subject=数学')
        self.assertEqual(len(math['nodes']), 10)
        self.assertEqual(sum(x['count'] for x in math['subjects']), 30)
        q = self.ok(s, 'GET', '/round2/growth/map?query=' + httpx.QueryParams({'q': '密集知识点1'})['q'])
        self.assertEqual({n['topic'] for n in q['nodes']}, {f'密集知识点{i}' for i in range(30) if '密集知识点1' in f'密集知识点{i}'})
        fq = self.ok(s, 'GET', '/round2/growth/map?subject=物理&query=密集知识点2')
        self.assertTrue(all(n['subject'] == '物理' and '密集知识点2' in n['topic'] for n in fq['nodes']))
        # 密集数据下每节点详情响应仍只含本节点记录
        n0 = m['nodes'][0]
        d = self.ok(s, 'GET', '/round2/growth/map/nodes/' + n0['id'])
        self.assertEqual(d['timelineCount'], 2)
        self.assertEqual((d['modelRequests'], d['writes']), (0, False))
        fe2 = self.ok(s, 'GET', '/round2/growth/feedback')
        self.assertEqual(fe2['counts']['answers'], 60)
        self.assertEqual(fe2['counts']['discussions'], 0)
        self.assertTrue(all(not t['comparable'] for t in fe2['topics']))
        self.assertEqual(fe2['comparableChanges'], [])
        self.assertTrue(fe2['modelRequests'] == 0)

    def test_subject_catalog_reuses_knowledge_pack_and_is_view_only(self):
        s = self.store()
        self.add(s, 'a-1', source='practice', subject='数学', topic='一次函数', outcome='correct', difficulty='基础')
        self.add(s, 'a-2', source='chat', subject='数学', topic='二次函数', outcome='discussed')
        before = self.snapshot(s)
        cat = self.ok(s, 'GET', '/round2/growth/subjects')
        self.assertTrue(cat['viewOnly'])
        self.assertEqual(cat['modelRequests'], 0)
        self.assertEqual(cat['catalog']['conceptCount'], 118)
        self.assertEqual(cat['catalog']['edgeCount'], 163)
        names = [x['subject'] for x in cat['subjects']]
        self.assertEqual(names, ['数学', '物理', '化学'])
        math = next(x for x in cat['subjects'] if x['subject'] == '数学')
        self.assertEqual(math['conceptCount'], 47)
        self.assertEqual(len(math['concepts']), 47)
        self.assertIn('一次函数', math['concepts'])
        self.assertEqual(math['touched'], 2)  # 一次函数（作答）与二次函数（有效讨论），自评/浏览不算
        detail = self.ok(s, 'GET', '/round2/growth/subjects?subject=数学')
        self.assertTrue(detail['viewOnly'])
        self.assertEqual(detail['modelRequests'], 0)
        self.assertEqual(len(detail['concepts']), 47)
        self.assertIn('一次函数', detail['concepts'])
        self.assertTrue(detail['touchedConcepts'])
        self.assertEqual(set(detail['touchedConcepts']), {'一次函数', '二次函数'})
        self.assertTrue(detail['edges'])
        first = next(c for c in detail['conceptsDetail'] if c['name'] == '一次函数')
        self.assertTrue(first['summary'])
        self.assertTrue(first['prerequisites'])
        self.assertTrue(first['inPersonalMap'])
        untouched = next(c for c in detail['conceptsDetail'] if c['name'] == '二次函数')
        self.assertTrue(untouched['inPersonalMap'])
        other = next(c for c in detail['conceptsDetail'] if c['name'] not in ('一次函数', '二次函数'))
        self.assertFalse(other['inPersonalMap'])
        # 完整学科节点不进入个人地图
        m = self.ok(s, 'GET', '/round2/growth/map')
        self.assertEqual({n['topic'] for n in m['nodes']}, {'一次函数', '二次函数'})
        for subj in ('物理', '化学'):
            d = self.ok(s, 'GET', f'/round2/growth/subjects?subject={subj}')
            self.assertTrue(d['concepts'])
            self.assertEqual((d['viewOnly'], d['modelRequests'], d['touchedConcepts']), (True, 0, []))
        self.err(s, 'GET', '/round2/growth/subjects?subject=不存在的学科', 404)
        self.assertEqual(self.snapshot(s), before)
        self.assertEqual(len(s.list(ev.K_EVENT)), 2)

    def test_reads_previews_and_rebuilds_are_zero_model_and_do_not_write_evidence(self):
        s = self.store()
        self.add(s, 'a-1', source='practice', subject='数学', topic='一次函数', outcome='wrong', difficulty='基础',
                 hintUsed=False)
        self.add(s, 'a-2', source='practice', subject='数学', topic='一次函数', outcome='correct', difficulty='基础',
                 hintUsed=False)
        self.add(s, 'sr-1', source='chat', subject='数学', topic='一次函数', outcome='correct', selfReport=True)
        before = self.snapshot(s)
        node = self.ok(s, 'GET', '/round2/growth/map')['nodes'][0]
        calls = [
            ('GET', '/round2/growth/feedback', None),
            ('GET', '/round2/growth/map', None),
            ('GET', '/round2/growth/map?subject=数学', None),
            ('GET', '/round2/growth/map?query=一次函数', None),
            ('GET', '/round2/growth/map/nodes/' + node['id'], None),
            ('GET', '/round2/growth/subjects', None),
            ('GET', '/round2/growth/subjects?subject=数学', None),
            ('POST', '/round2/growth/map/corrections/preview', {'eventId': 'a-1', 'topic': '二次函数'}),
            ('POST', '/round2/growth/map/rebuild', {}),
        ]
        for method, path, body in calls:
            kw = {'json': body} if body is not None else {}
            r = self.ok(s, method, path, **kw)
            if isinstance(r, dict):
                self.assertEqual(r.get('modelRequests', 0), 0, path)
                self.assertNotEqual(r.get('writes'), True, path)
        self.assertEqual(self.snapshot(s), before)
        self.assertEqual(len(s.list(ev.K_EVENT)), 3)
        sr = s.get(ev.K_EVENT, 'sr-1')
        self.assertEqual((sr['selfReport'], sr['outcome'], sr['corrected']), (True, 'correct', False))


if __name__ == '__main__':
    unittest.main()
