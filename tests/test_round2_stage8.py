"""第二轮第 8 阶段专项回归：8A 统一证据 / 8B 学生确认后的逐题更正。

全部使用虚构数据、本地临时目录、替身加密器或本机 DPAPI，不联网、不调用模型。
这些用例走真实业务函数（练习交接、评分后的副作用入口、复习/变式/复测/学习任务、
聊天证据与更正），核对 Round2Store 证据与旧学习档案的真实联动。
"""
from __future__ import annotations

import asyncio
import json
import unittest
from datetime import datetime
from unittest import mock
from pathlib import Path

import httpx

from backend import learning_coach as lc
from backend import mastery_model as mm
from backend import study
from backend.agent import record_review_evidence
from backend.memory import MemoryClient, MemoryMCPServer
from backend.practice import build_diagnosis, hand_off
from backend.round2 import evidence as ev
from backend.workspace import Grade, Workspace
from tests.round2_support import make_store, route_app, temp_root

SALT = b'round2-test-salt-01'

QUESTIONS = [
    {'id': 1, 'type': 'choice', 'stem': '一次函数 $y=2x+1$ 的斜率是（ ）', 'options': ['A. 1', 'B. 2', 'C. 0', 'D. -1'],
     'knowledge': '一次函数', 'difficulty': '基础', 'answer': 'B', 'explanation': '斜率是 x 的系数。'},
    {'id': 2, 'type': 'solve', 'stem': '解方程 $2(x-3)=8$。', 'options': [], 'knowledge': '一次函数', 'difficulty': '中档',
     'answer': 'x=7', 'explanation': '先展开得 2x-6=8。'},
    {'id': 3, 'type': 'fill', 'stem': '二次函数 $y=x^2$ 的对称轴是直线____。', 'options': [], 'knowledge': '二次函数',
     'difficulty': '基础', 'answer': 'x=0', 'explanation': '顶点在原点，对称轴为 y 轴。'},
]
ANSWERS = {1: 'B', 2: '2x-3=8，x=5.5', 3: 'x=1'}
DIAGNOSIS = {
    'items': [
        {'id': 1, 'verdict': 'correct', 'score': 10, 'max': 10, 'comment': '选对了。'},
        {'id': 2, 'verdict': 'wrong', 'score': 3, 'max': 10, 'errorType': '计算失误', 'comment': '漏乘常数。'},
        {'id': 3, 'verdict': 'wrong', 'score': 0, 'max': 10, 'comment': '把对称轴当成 x=1 了。'},
    ],
    'diagnosis': '一次函数基本掌握，二次函数对称轴还混淆，先订正第 2、3 题。',
}


def practice_payload() -> dict:
    return dict(title='函数专项巩固', subject='数学', questions=QUESTIONS, answers=ANSWERS,
                diagnosis=build_diagnosis(DIAGNOSIS, QUESTIONS, ANSWERS))


def workspace(root, store=None):
    folder = Path(root)
    ws = Workspace(folder, SALT)
    ws.round2_store = store
    return ws


def counted(store):
    return sum(1 for e in store.list(ev.K_EVENT) if ev._event_view(e)['counted'])


def events_of(store, **match):
    rows = store.list(ev.K_EVENT)
    return [e for e in rows if all(e.get(k) == v for k, v in match.items())]


class Stage8PracticeEvidenceTests(unittest.TestCase):
    def setUp(self):
        self.root = temp_root(self)
        self.store = make_store(self.root, username='stage8-student', role='student')
        self.ws = workspace(self.root, self.store)

    def test_practice_handoff_feeds_evidence_ledger_memory_and_queue(self):
        payload = practice_payload()
        summary = hand_off(self.ws, payload, run_id='run-s8-1', round2_store=self.store)
        self.assertEqual(summary['evidence'], 3)
        self.assertEqual((summary['mistakes'], summary['mastery'], summary['memories'], summary['tasks']), (2, 2, 1, 1))
        rows = events_of(self.store)
        self.assertEqual(len(rows), 3)
        self.assertTrue(all(e['status'] == 'active' for e in rows))
        self.assertTrue(all(e['evidenceKind'] == 'answer' for e in rows))
        self.assertTrue(all(e['source'] == 'practice' and e['links']['runId'] == 'run-s8-1' for e in rows))
        by_no = {e['questionNo']: e for e in rows}
        self.assertEqual([by_no[n]['outcome'] for n in (1, 2, 3)], ['correct', 'wrong', 'wrong'])
        self.assertEqual(by_no[1]['topic'], '一次函数')
        self.assertEqual(by_no[3]['topic'], '二次函数')
        self.assertEqual(sorted(e['id'] for e in rows), ['practice:run-s8-1:q1', 'practice:run-s8-1:q2', 'practice:run-s8-1:q3'])
        self.assertTrue(by_no[2]['links']['mistakeIds'])
        self.assertTrue(by_no[3]['links']['mistakeIds'])
        self.assertEqual(by_no[2]['links']['memoryIds'], [])
        memory_id = by_no[3]['links']['memoryIds'][0]
        entries = MemoryClient(MemoryMCPServer(self.ws)).recall('')['entries']
        self.assertEqual(len(entries), 1)
        self.assertEqual(entries[0]['id'], memory_id)
        self.assertEqual(entries[0]['refs'], ['practice:run-s8-1:q3'])
        # 错题 Markdown 带稳定 origin，与统一证据 key 一一对应
        archive = study.read_archive(self.root)
        origins = {row['origin'] for row in archive['mistakes']}
        self.assertEqual(origins, {'practice:run-s8-1:q2', 'practice:run-s8-1:q3'})
        # 掌握度账本：按知识点聚合本次逐题观测
        ledger = ev._get_ledger(self.store)
        self.assertEqual(set(ledger['topics']), {'一次函数', '二次函数'})
        ops = ledger['topics']['一次函数']['ops']
        self.assertEqual(len(ops), 1)
        self.assertEqual(ops[0]['kind'], 'practice')
        self.assertEqual(ops[0]['weight'], 0.6)
        self.assertEqual(ops[0]['firstFactor'], 1.0)
        self.assertEqual(set(ops[0]['eventIds']), {'practice:run-s8-1:q1', 'practice:run-s8-1:q2'})
        self.assertEqual(ops[0]['score'], 0.65)
        # 旧档案本身（progress / 错题 / 记忆）与浏览器读到的复习队列、洞察真实联动
        progress = study.read_archive(self.root)['progress']
        self.assertEqual(progress['mastery'], {'一次函数': 0.65, '二次函数': 0.0})
        queue = lc.review_queue(self.root)
        queued_ids = {item['id'] for item in queue['items']}
        self.assertIn('mistake:' + archive['mistakes'][0]['id'], queued_ids)
        home = lc.home_view(self.root)
        self.assertEqual(home['mistakeCount'], 2)
        self.assertTrue(home['insight'])
        # 重复回调（同一作答 run-1）：不新增错题、证据或账本操作
        again = hand_off(self.ws, payload, run_id='run-s8-1', round2_store=self.store)
        self.assertEqual(again['mistakes'], 0)
        self.assertEqual(len(events_of(self.store)), 3)
        self.assertEqual(len(ev._get_ledger(self.store)['topics']['一次函数']['ops']), 1)
        self.assertEqual(len(study.read_archive(self.root)['mistakes']), 2)
        self.assertEqual(len(MemoryClient(MemoryMCPServer(self.ws)).recall('')['entries']), 1)

    def test_pending_events_do_not_count_and_recover_after_archive_failure(self):
        payload = practice_payload()
        with mock.patch('backend.practice.record_practice_result', side_effect=OSError('disk full')):
            failed = hand_off(self.ws, payload, run_id='run-s8-2', round2_store=self.store)
        self.assertEqual(failed['evidence'], 0)
        self.assertTrue(failed['notes'])
        rows = events_of(self.store)
        self.assertEqual(len(rows), 3)
        self.assertTrue(all(e['status'] == 'pending' for e in rows))
        summary = ev.evidence_summary(self.store)
        self.assertEqual(summary['total'], 3)
        self.assertEqual(summary['pending'], 3)
        self.assertEqual(summary['kinds']['answer'], 3)
        self.assertEqual(counted(self.store), 0)
        self.assertEqual(ev._get_ledger(self.store)['topics'], {})
        self.assertEqual(study.read_archive(self.root)['mistakes'], [])
        # pending 证据不能更正
        p = ev.preview_correction(self.store, {'eventId': rows[0]['id'], 'correctOutcome': 'wrong'})
        self.assertTrue(p['preview']['verification'])
        # 没有旧记录确认时对账不会擅自让 pending 生效
        rec = ev.reconcile(self.store)
        self.assertEqual(rec['activated'], 0)
        self.assertEqual(rec['backfilled'], 0)
        self.assertTrue(all(e['status'] == 'pending' for e in events_of(self.store)))
        self.assertEqual(ev._get_ledger(self.store)['topics'], {})
        # 重试同一作答：旧档案写入成功后才激活并应用账本操作
        ok = hand_off(self.ws, payload, run_id='run-s8-2', round2_store=self.store)
        self.assertEqual(ok['mistakes'], 2)
        self.assertEqual(ok['evidence'], 3)
        rows = events_of(self.store)
        self.assertTrue(all(e['status'] == 'active' for e in rows))
        self.assertEqual(counted(self.store), 3)
        self.assertEqual(len(ev._get_ledger(self.store)['topics']), 2)
        # 重启（新 store 实例）后仍然生效且不重复计分
        reopened = make_store(self.root, username='stage8-student', role='student')
        self.assertEqual(len(events_of(reopened)), 3)
        self.assertEqual(counted(reopened), 3)
        self.assertEqual(len(ev._get_ledger(reopened)['topics']['一次函数']['ops']), 1)

    def test_reconcile_backfills_archive_after_store_unavailable(self):
        payload = practice_payload()
        ws = workspace(self.root, None)
        summary = hand_off(ws, payload, run_id='run-s8-3')
        self.assertEqual(summary['mistakes'], 2)
        self.assertEqual(events_of(self.store), [])
        first = ev.reconcile(self.store)
        self.assertEqual(first['events'], 2)
        rows = events_of(self.store)
        self.assertEqual({e['id'] for e in rows}, {'practice:run-s8-3:q2', 'practice:run-s8-3:q3'})
        self.assertTrue(all(e.get('verification') == 'needs_verification' for e in rows))
        self.assertTrue(all(e['links']['recovered'] is True for e in rows))
        wrong = next(e for e in rows if e['questionNo'] == 2)
        self.assertEqual(wrong['topic'], '一次函数')
        self.assertEqual(wrong['source'], 'practice')
        # 回填后不会再次新增；无账本操作的旧观测只能让更正“待核实”，不伪造掌握度历史
        second = ev.reconcile(self.store)
        self.assertEqual(second['events'], 0)
        self.assertEqual(len(events_of(self.store)), 2)

    def test_grading_hook_links_mistakes_memory_and_marks_missing_metadata(self):
        ws = self.ws
        grade = Grade(score=55, topics=['一次函数'], mistakes=[
            '第1题 一次函数斜率求错：把 2x 的系数看成了 1。',
            '第2题 解方程漏乘常数：2(x-3) 应展开为 2x-6。',
        ])
        out = record_review_evidence(ws, 1, grade, turn_id='turn-grade-1', job_id='job-grade-1')
        self.assertEqual(out['evidence'], 2)
        self.assertEqual(out['mistakes'], 2)
        self.assertEqual(out['memories'], 1)
        rows = events_of(self.store, source='grading')
        self.assertEqual({e['id'] for e in rows}, {'grading:1:item:1', 'grading:1:item:2'})
        self.assertTrue(all(e['status'] == 'active' and e['outcome'] == 'wrong' for e in rows))
        self.assertEqual({e['questionNo'] for e in rows}, {1, 2})
        self.assertTrue(all(e['topic'] == '一次函数' and e['attributed'] for e in rows))
        self.assertTrue(all(e['links']['turnIds'] == ['turn-grade-1'] for e in rows))
        self.assertTrue(all(e['links']['jobId'] == 'job-grade-1' for e in rows))
        self.assertTrue(all(e['links']['mistakeIds'] for e in rows))
        self.assertTrue(all(e['links']['memoryIds'] for e in rows))
        memory_id = rows[0]['links']['memoryIds'][0]
        self.assertEqual(rows[1]['links']['memoryIds'], [memory_id])
        archive = study.read_archive(self.root)
        by_origin = {m['origin']: m for m in archive['mistakes']}
        self.assertEqual(set(by_origin), {'grading:1:item:1', 'grading:1:item:2'})
        self.assertEqual(archive['mistakes'], study.active_mistakes(archive['mistakes']))
        entries = MemoryClient(MemoryMCPServer(ws)).recall('')['entries']
        self.assertEqual(len(entries), 1)
        self.assertEqual(entries[0]['refs'], ['grading:1:item:1', 'grading:1:item:2'])
        # 同一评分轮重复回调：错题/记忆/证据都不重复
        again = record_review_evidence(ws, 1, grade, turn_id='turn-grade-1', job_id='job-grade-1')
        self.assertEqual(again['mistakes'], 2)
        self.assertEqual(len(events_of(self.store, source='grading')), 2)
        self.assertEqual(len(study.read_archive(self.root)['mistakes']), 2)
        self.assertEqual(len(MemoryClient(MemoryMCPServer(ws)).recall('')['entries']), 1)
        self.assertEqual(len(ev._get_ledger(self.store)['topics']), 0)  # 作业评分没有逐题掌握度观测，不臆造
        # 缺元数据：多个主题时无法归因的错题必须标缺、不计入、不可更正
        vague = Grade(score=40, topics=['一次函数', '二次函数'], mistakes=['计算有误，过程需要再检查。'])
        record_review_evidence(ws, 2, vague, turn_id='turn-grade-2', job_id='job-grade-2')
        unknown = next(e for e in events_of(self.store, source='grading') if e['links'].get('round') == 2)
        self.assertEqual(unknown['missing'], ['questionNo', 'topic'])
        self.assertFalse(unknown['attributed'])
        self.assertFalse(unknown['sourceComplete'])
        self.assertFalse(ev._event_view(unknown)['counted'])
        self.assertEqual(counted(self.store), 2)

    def test_legacy_mistakes_without_origin_are_registered_but_not_attributed(self):
        # 用学习档案旧写法直接落一条没有 origin 的错题
        today = datetime.now().astimezone().date().isoformat()
        study.record_practice_result(self.root, topic='旧练习', score=50, mistakes=[{
            'date': today, 'topic': '一次函数', 'question': '旧版导入的题目', 'my_answer': '错答',
            'correct_answer': '正答', 'error_type': '计算失误', 'stage': 1, 'next_review': today,
            'source': '旧版归档', 'analysis': '旧版解析'}], mastery={'一次函数': 0.4})
        legacy = events_of(self.store)
        self.assertEqual(legacy, [])
        rec = ev.reconcile(self.store)
        self.assertEqual(rec['legacy'], 1)
        row = events_of(self.store)[0]
        self.assertEqual(row['source'], 'mistake')
        self.assertEqual(row['origin'], 'legacy_mistake')
        self.assertFalse(row['attributed'])
        self.assertEqual(row['verification'], 'needs_verification')
        self.assertIn('origin', row['missing'])
        self.assertFalse(ev._event_view(row)['counted'])
        self.assertEqual(ev.reconcile(self.store)['legacy'], 0)



class Stage8CoachEvidenceTests(unittest.TestCase):
    def setUp(self):
        self.root = temp_root(self)
        self.store = make_store(self.root, username='stage8-student', role='student')
        self.ws = workspace(self.root, self.store)
        self.payload = practice_payload()
        self.summary = hand_off(self.ws, self.payload, run_id='run-c1', round2_store=self.store)
        archive = study.read_archive(self.root)
        self.mistakes = {m['topic']: m for m in archive['mistakes']}
        self.mistake_id = self.mistakes['一次函数']['id']

    def test_review_variant_retest_and_learn_feed_the_ledger_and_dedupe(self):
        today = lc._today().isoformat()
        before_ops = len(ev._get_ledger(self.store)['topics']['一次函数']['ops'])
        out = lc.complete_review(self.root, 'mistake:' + self.mistake_id, 'good', round2_store=self.store)
        self.assertEqual(out['mastery']['knowledge'], '一次函数')
        self.assertFalse(out.get('alreadyReviewed'))
        key = f'review:mistake:{self.mistake_id}:{today}'
        event = self.store.get(ev.K_EVENT, key)
        self.assertIsInstance(event, dict)
        self.assertEqual((event['source'], event['evidenceKind'], event['outcome'], event['status']),
                         ('review', 'answer', 'correct', 'active'))
        self.assertEqual(event['obsScore'], 0.8)
        self.assertEqual(event['links']['mistakeId'], self.mistake_id)
        self.assertEqual(event['links']['date'], today)
        ledger = ev._get_ledger(self.store)
        ops = ledger['topics']['一次函数']['ops']
        self.assertEqual(len(ops), before_ops + 1)
        review_op = next(o for o in ops if o['id'] == f'op:review:{key}')
        self.assertEqual((review_op['kind'], review_op['weight'], review_op['firstFactor'], review_op['score']),
                         ('review', 0.3, 0.8, 0.8))
        self.assertEqual(review_op['eventIds'], [key])
        self.assertEqual(lc._load_state(self.root)['reviews'][self.mistake_id]['lastReview'], today)
        # 同日重复点击：不重复推进间隔、不新增证据或账本观测
        again = lc.complete_review(self.root, 'mistake:' + self.mistake_id, 'good', round2_store=self.store)
        self.assertTrue(again['alreadyReviewed'])
        self.assertEqual(len(events_of(self.store, source='review')), 1)
        self.assertEqual(len(ev._get_ledger(self.store)['topics']['一次函数']['ops']), before_ops + 1)
        # 变式训练：逐题证据 + 一次按知识点的观测
        gen = lc.variants_generate(self.root, mistake_id=self.mistake_id, knowledge='一次函数', count=3)
        sid = gen['sessionId']
        answers = [{'id': item['id'], 'answer': '', 'selfRating': 'good'} for item in gen['items']]
        vres = lc.variants_submit(self.root, sid, answers, round2_store=self.store)
        variant_rows = events_of(self.store, source='variant')
        self.assertEqual(len(variant_rows), len(gen['items']))
        self.assertTrue(all(row['status'] == 'active' for row in variant_rows))
        self.assertEqual({row['links']['sessionId'] for row in variant_rows}, {sid})
        self.assertEqual([row['id'] for row in variant_rows][:1], [f'variant:{sid}:q{gen["items"][0]["id"]}'])
        self.assertTrue(all(row['answer'] == '' for row in variant_rows))
        ledger = ev._get_ledger(self.store)
        variant_ops = [o for o in ledger['topics']['一次函数']['ops'] if o['id'] == f'op:variant:{sid}']
        self.assertEqual(len(variant_ops), 1)
        self.assertEqual((variant_ops[0]['kind'], variant_ops[0]['weight'], variant_ops[0]['firstFactor']), ('variant', 0.3, 0.8))
        self.assertEqual(set(variant_ops[0]['eventIds']), {row['id'] for row in variant_rows})
        self.assertAlmostEqual(variant_ops[0]['score'], vres['results'] and round(sum(r['score'] for r in vres['results']) / len(vres['results']), 2), places=4)
        # Mastery follows the upstream logit model, not the retired Round2 weighted average;
        # the ledger keeps its own immutable observation for replay/audit.
        variant_point = lc._load_state(self.root)['masteryHistory']['一次函数'][-1]
        self.assertEqual(variant_point['source'], '变式训练')
        self.assertEqual(variant_point['model'], mm.MODEL_V2)
        self.assertEqual(variant_point['value'], vres['mastery']['after'])
        self.assertEqual(variant_point['items'], len(variant_rows))
        self.assertGreater(variant_point['info'], 0.0)
        # Persisted confidence fields are rounded to four decimals; recomputing from the rounded
        # info can differ by one unit in that last decimal place.
        self.assertAlmostEqual(variant_point['sigma'], mm.point_fields(
            mm.logit(variant_point['value']), variant_point['info'])['sigma'], delta=0.0002)
        self.assertLessEqual(variant_point['low'], variant_point['value'])
        self.assertGreaterEqual(variant_point['high'], variant_point['value'])
        # 重复回调（已提交）：409 且不重复计分
        with self.assertRaises(lc.CoachError) as ctx:
            lc.variants_submit(self.root, sid, answers, round2_store=self.store)
        self.assertEqual(getattr(ctx.exception, 'status', None), 409)
        self.assertEqual(len(events_of(self.store, source='variant')), len(variant_rows))
        self.assertEqual(len([o for o in ev._get_ledger(self.store)['topics']['一次函数']['ops'] if o['kind'] == 'variant']), 1)
        # 阶段复测：按知识点聚合观测
        rt = lc.retest_generate(self.root, knowledge=['一次函数'], count=3)
        rid = rt['retestId']
        answers = [{'id': item['id'], 'answer': '', 'selfRating': 'good'} for item in rt['items']]
        rres = lc.retest_submit(self.root, rid, answers, round2_store=self.store)
        retest_rows = events_of(self.store, source='retest')
        self.assertEqual(len(retest_rows), len(rt['items']))
        self.assertEqual({row['links']['retestId'] for row in retest_rows}, {rid})
        self.assertTrue(all(row['status'] == 'active' for row in retest_rows))
        retest_ops = [o for o in ev._get_ledger(self.store)['topics']['一次函数']['ops'] if o['kind'] == 'retest']
        self.assertEqual(len(retest_ops), 1)
        self.assertTrue(retest_ops[0]['id'].startswith(f'op:retest:{rid}:'))
        self.assertNotIn('一次函数', retest_ops[0]['id'])
        self.assertEqual(set(retest_ops[0]['eventIds']), {row['id'] for row in retest_rows})
        self.assertEqual(rres['correct'], sum(1 for r in rres['results'] if r['correct']))
        with self.assertRaises(lc.CoachError) as ctx:
            lc.retest_submit(self.root, rid, answers, round2_store=self.store)
        self.assertEqual(getattr(ctx.exception, 'status', None), 409)
        self.assertEqual(len(events_of(self.store, source='retest')), len(retest_rows))
        # 学习新知识：无逐题证据的观测也进入账本
        home = lc.home_view(self.root)
        learn_tasks = [t for t in home['tasks'] if t.get('kind') == 'learn']
        self.assertTrue(learn_tasks)
        task = learn_tasks[0]
        count_before = len(store_events(self.store))
        home2 = lc.complete_task(self.root, task['id'], round2_store=self.store)
        self.assertTrue(any(t.get('status') == 'done' for t in home2['tasks'] if t.get('id') == task['id']))
        learn_ops = [o for o in ev._get_ledger(self.store)['topics'].get(task['knowledge'], {}).get('ops', [])
                     if o['kind'] == 'learn']
        self.assertEqual(len(learn_ops), 1)
        self.assertEqual((learn_ops[0]['score'], learn_ops[0]['eventIds']), (0.45, []))
        self.assertEqual(len(store_events(self.store)), count_before)
        again = lc.complete_task(self.root, task['id'], round2_store=self.store)
        self.assertEqual(len([o for o in ev._get_ledger(self.store)['topics'][task['knowledge']]['ops'] if o['kind'] == 'learn']), 1)
        # 所有证据最终都是当前学生自己的、可重启读取
        reopened = make_store(self.root, username='stage8-student', role='student')
        self.assertGreaterEqual(len(events_of(reopened)), 3 + 1 + len(variant_rows) + len(retest_rows))

    def test_chat_evidence_candidate_whitelist_and_preview_only(self):
        ws = self.ws
        store = self.store
        # 1) 聊天讨论只记“接触”，不计掌握度、不改变账本
        prompt = '请帮我回顾一次函数的斜率怎么求'
        out = ev.record_chat_evidence(store, turn_id='turn-chat-1', prompt=prompt, action='tutor', mode='studio',
                                      job_id='job-chat-1')
        self.assertEqual(out, {'discussion': 1, 'candidates': 0})
        chat = store.get(ev.K_EVENT, 'chat:turn-chat-1')
        self.assertEqual((chat['evidenceKind'], chat['outcome'], chat['topic'], chat['subject']),
                         ('discussion', 'discussed', '一次函数', '数学'))
        self.assertTrue(chat['attributed'])
        self.assertFalse(ev._event_view(chat)['counted'])
        self.assertEqual(len(ev._get_ledger(store)['topics']), 2)  # 仍只有练习诊断的两个知识点
        # 本轮提问没有显式知识点：不继承会话/旧主题，明确标缺
        out = ev.record_chat_evidence(store, turn_id='turn-chat-2', prompt='老师这道题我还是不懂',
                                      action='tutor', mode='legacy', job_id='job-chat-2')
        chat2 = store.get(ev.K_EVENT, 'chat:turn-chat-2')
        self.assertEqual(chat2['topic'], '')
        self.assertFalse(chat2['attributed'])
        self.assertEqual(chat2['missing'], ['topic'])
        self.assertFalse(chat2['sourceComplete'])
        # 同一回合重放不新增
        ev.record_chat_evidence(store, turn_id='turn-chat-1', prompt=prompt, action='tutor', mode='studio',
                                job_id='job-chat-1')
        self.assertEqual(len(events_of(store, evidenceKind='discussion')), 2)
        self.assertEqual(counted(store), 3)  # 只有练习诊断的三道作答；讨论不计入
        # 2) 模型在追问里提出候选：白名单过滤，只登记待学生预览，不改证据
        grade = Grade(score=50, topics=['一次函数'], mistakes=['第1题 斜率求成 1 了。', '第2题 解方程漏乘常数。'])
        record_review_evidence(ws, 1, grade, turn_id='turn-review-1', job_id='job-review-1')
        target = store.get(ev.K_EVENT, 'grading:1:item:2')
        self.assertEqual((target['outcome'], target['corrected'], target['topic']), ('wrong', False, '一次函数'))
        corrections = [
            {'action': 'correct_evidence', 'questionNo': 2, 'to': 'correct', 'reason': 'misjudged',
             'basis': '2(x-3)=8 展开得 2x-6=8，移项得 2x=14，x=7，与原作答一致。'},
            {'action': 'delete_all'},
            {'action': 'correct_evidence', 'questionNo': True, 'to': 'correct'},
            {'action': 'correct_evidence', 'questionNo': 1, 'to': 'correct', 'score': 100},
        ]
        out = ev.record_chat_evidence(store, turn_id='turn-follow-1', prompt='老师第2题我写的是 x=7，请复核', action='review',
                                      mode='studio', job_id='job-follow-1', corrections=corrections,
                                      target_turn_id='turn-review-1', quote='第2题我写的是 x=7')
        self.assertEqual(out['candidates'], 1)
        cands = ev.list_candidates(store)['items']
        self.assertEqual(len(cands), 1)
        cand = cands[0]
        self.assertEqual((cand['eventId'], cand['to'], cand['reason'], cand['unique'], cand['ambiguous'], cand['status']),
                         ('grading:1:item:2', 'correct', 'misjudged', True, False, 'pending'))
        self.assertEqual(cand['originalOutcome'], 'wrong')
        self.assertTrue(cands[0]['eventStillValid'])
        self.assertEqual(cand['basis'], corrections[0]['basis'])
        # 未确认前证据、错题、账本均不变
        self.assertEqual(store.get(ev.K_EVENT, 'grading:1:item:2')['outcome'], 'wrong')
        self.assertFalse(store.get(ev.K_EVENT, 'grading:1:item:2')['corrected'])
        self.assertEqual(store.list(ev.K_CORRECTION), [])
        self.assertEqual(len(study.active_mistakes(study.read_archive(self.root)['mistakes'])), 4)
        # 预览只读，返回版本号
        pv = ev.candidate_confirm(store, {'candidateId': cand['id'], 'previewOnly': True})
        self.assertFalse(pv['writes'])
        self.assertEqual(pv['preview']['evidence']['from'], 'wrong')
        self.assertEqual(pv['preview']['evidence']['to'], 'correct')
        self.assertEqual(pv['preview']['topic']['before']['wrong'], 2)
        self.assertEqual(pv['preview']['topic']['after']['wrong'], 1)
        self.assertTrue(pv['version'])
        self.assertEqual(store.get(ev.K_EVENT, 'grading:1:item:2')['outcome'], 'wrong')
        # 学生没有版本/请求标识不能确认
        with self.assertRaises(Exception):
            ev.candidate_confirm(store, {'candidateId': cand['id'], 'requestId': 'req-cand-0001'})
        # 学生确认：走同一版本校验，只改这一题
        done = ev.candidate_confirm(store, {'candidateId': cand['id'], 'version': pv['version'],
                                             'requestId': 'req-cand-0001'})
        self.assertTrue(done['written'])
        self.assertFalse(done.get('processing'))
        self.assertEqual(store.get(ev.K_EVENT, 'grading:1:item:2')['outcome'], 'correct')
        self.assertTrue(store.get(ev.K_EVENT, 'grading:1:item:2')['corrected'])
        self.assertEqual(store.get(ev.K_EVENT, 'grading:1:item:1')['outcome'], 'wrong')
        self.assertFalse(store.get(ev.K_EVENT, 'grading:1:item:1')['corrected'])
        listed = ev.list_candidates(store)['items'][0]
        self.assertEqual(listed['status'], 'confirmed')
        self.assertFalse(listed['eventStillValid'])
        # 选“暂时保留”的候选不改证据
        target3 = store.get(ev.K_EVENT, 'grading:1:item:1')
        more = ev.register_candidates(store, candidates=[{'action': 'correct_evidence', 'questionNo': 1, 'to': 'correct',
                                                           'reason': 'other', 'basis': '学生认为第1题也算对'}],
                                      turn_id='turn-follow-2', target_turn_id='turn-review-1', quote='第1题')
        self.assertEqual(len(more), 1)
        kept = ev.dismiss_candidate(store, more[0]['id'], status='kept')
        self.assertEqual(kept['candidate']['status'], 'kept')
        self.assertFalse(kept['written'])
        self.assertEqual(store.get(ev.K_EVENT, 'grading:1:item:1')['outcome'], 'wrong')
        # 目标回合不匹配的候选不能定位
        wrong_turn = ev.register_candidates(store, candidates=[{'action': 'correct_evidence', 'questionNo': 1, 'to': 'correct'}],
                                            turn_id='turn-follow-3', target_turn_id='turn-not-exist', quote='第1题')
        self.assertEqual(len(wrong_turn), 1)
        self.assertFalse(wrong_turn[0]['unique'])

    def test_legacy_and_studio_hooks_are_wired_to_the_same_evidence_entry(self):
        import inspect
        from backend import agent as agent_mod
        studio_src = inspect.getsource(agent_mod.Scheduler._run_studio)
        legacy_src = inspect.getsource(agent_mod.Scheduler._run)
        self.assertIn('record_review_evidence', studio_src)
        self.assertIn('record_review_evidence', legacy_src)
        self.assertIn('record_chat_evidence', studio_src)
        self.assertIn('record_chat_evidence', legacy_src)
        self.assertIn('strip_correction_markers', legacy_src)
        self.assertNotIn('record_weaknesses, workspace, end, grade', legacy_src)
        self.assertNotIn("record_grade_mistakes, workspace.root, end, grade", legacy_src)
        # 隐藏协议：Studio 解析出 corrections 且正文/预览不出现标记；旧路径剥离隐藏行
        from backend.studio_core import StudioStreamSanitizer, scan_hidden_protocols
        raw = ('先复核第2题：2(x-3)=8 展开得 2x-6=8，所以 x=7。\n'
               'FINEDU_CORRECTION:{"action":"correct_evidence","questionNo":2,"to":"correct",'
               '"reason":"misjudged","basis":"代入检验 x=7 成立"}\n'
               'FINEDU_STUDY:{"op":"profile","markdown":"x"}')
        details = scan_hidden_protocols(raw, role='student')
        self.assertNotIn('FINEDU', details['clean'])
        self.assertNotIn('FINEDU_CORRECTION', details['clean'])
        self.assertEqual(len(details['corrections']), 1)
        self.assertEqual(details['corrections'][0]['questionNo'], 2)
        sanitizer = StudioStreamSanitizer(role='student')
        preview = ''
        for i in range(0, len(raw), 7):
            preview += sanitizer.feed(raw[i:i + 7])
        final = sanitizer.finish_details()
        self.assertEqual(final['clean'], details['clean'])
        self.assertEqual(final['clean'], preview.strip() or final['clean'])
        self.assertNotIn('FINEDU', preview)
        self.assertEqual(len(final['corrections']), 1)
        clean, candidates = ev.strip_correction_markers(raw)
        self.assertNotIn('FINEDU_CORRECTION', clean)
        self.assertIn('先复核第2题', clean)
        self.assertEqual(len(candidates), 1)
        # 旧路径随后还会按既有步骤剥离 STUDY/MEMORY 等协议，候选替换后不干扰评分行解析
        from backend.study import strip_study_markers
        clean, _ = strip_study_markers(clean)
        self.assertNotIn('FINEDU_STUDY', clean)
        from backend.workspace import split_grade
        body, grade = split_grade('正文\nFINEDU_GRADE:{"score":80,"topics":["一次函数"],"mistakes":[]}', 'secret')
        self.assertEqual(grade.score, 80)
        self.assertEqual(candidates[0]['action'], 'correct_evidence')
        # 畸形/截断的候选被剥离但不登记
        clean2, bad = ev.strip_correction_markers('正文\nFINEDU_CORRECTION:{bad json\n结尾')
        self.assertEqual(clean2, '正文\n结尾')
        self.assertEqual(bad, [])
        # 评分提示明确把候选限定为学生确认后的预览，不能直接改分
        from backend.workspace import GRADE_NOTE
        self.assertIn('FINEDU_CORRECTION', GRADE_NOTE)
        self.assertIn('只是交由学生预览确认的候选', GRADE_NOTE)


class Stage8CorrectionTests(unittest.TestCase):
    def setUp(self):
        self.root = temp_root(self)
        self.store = make_store(self.root, username='stage8-student', role='student')
        self.ws = workspace(self.root, self.store)
        hand_off(self.ws, practice_payload(), run_id='run-c2', round2_store=self.store)
        self.event_id = 'practice:run-c2:q2'
        archive = study.read_archive(self.root)
        self.mistakes = {m['origin']: m for m in archive['mistakes']}
        # 让计划/今日学习真实生成一次，便于观察更正后的队列、风险与建议联动
        self.home_before = lc.home_view(self.root)

    def files_snapshot(self):
        base = study.archive_root(self.root)
        result = {}
        for path in sorted(base.rglob('*')):
            if path.is_file() and path.suffix in ('.json', '.md'):
                result[str(path.relative_to(base))] = path.read_bytes()
        for path in sorted((Path(self.root) / 'round2').rglob('*.sqlite3')):
            result['round2-db-' + path.name] = path.read_bytes()
        return result

    def preview(self, outcome='correct'):
        return ev.preview_correction(self.store, {'eventId': self.event_id, 'correctOutcome': outcome,
                                                  'reason': 'misjudged'})

    def test_preview_confirm_recomputes_real_archive_and_survives_restart(self):
        pv_before = self.files_snapshot()
        store_before = {k: json.dumps([e.get('outcome'), e.get('corrected'), e.get('updatedAt')])
                        for k, e in enumerate(self.store.list(ev.K_EVENT))}
        p = self.preview()
        self.assertFalse(p['writes'])
        self.assertEqual(p['modelRequests'], 0)
        self.assertEqual(p['preview']['evidence']['from'], 'wrong')
        self.assertEqual(p['preview']['evidence']['to'], 'correct')
        self.assertEqual(p['preview']['evidence']['questionNo'], 2)
        self.assertEqual(p['preview']['topic']['after']['wrong'], 0)
        self.assertEqual(p['preview']['topic']['before']['wrong'], 1)
        # 预览不写任何文件、不改证据（包括预览生成的快照）
        self.assertEqual(self.files_snapshot(), pv_before)
        self.assertEqual({k: json.dumps([e.get('outcome'), e.get('corrected'), e.get('updatedAt')])
                          for k, e in enumerate(self.store.list(ev.K_EVENT))}, store_before)
        version = p['version']
        # 缺请求标识 / 缺版本 / 陈旧版本都拒绝
        with self.assertRaises(Exception):
            ev.confirm_correction(self.store, {'eventId': self.event_id, 'correctOutcome': 'correct', 'version': version})
        with self.assertRaises(Exception):
            ev.confirm_correction(self.store, {'eventId': self.event_id, 'correctOutcome': 'correct',
                                               'version': 'short'})
        # 预览后数据变化（另一条同知识点证据被安全补全 links）→ 旧版本必须重新预览
        ev.merge_event(self.store, 'practice:run-c2:q1', {'links': {'note': 'preview-stale'}})
        with self.assertRaises(Exception) as stale:
            ev.confirm_correction(self.store, {'eventId': self.event_id, 'correctOutcome': 'correct',
                                               'version': version, 'requestId': 'req-stale-0001'})
        self.assertIn('重新', str(stale.exception))
        self.assertEqual(self.store.get(ev.K_EVENT, self.event_id)['outcome'], 'wrong')
        self.assertFalse(self.store.get(ev.K_EVENT, self.event_id)['corrected'])
        # 重新预览取得新版本
        p = self.preview()
        version = p['version']
        c = ev.confirm_correction(self.store, {'eventId': self.event_id, 'correctOutcome': 'correct',
                                                'reason': 'misjudged', 'version': version,
                                                'requestId': 'req-confirm-0001'})
        self.assertTrue(c['written'])
        self.assertFalse(c.get('processing'))
        self.assertEqual(c['modelRequests'], 0)
        self.assertEqual(c['pendingSteps'], [])
        event = self.store.get(ev.K_EVENT, self.event_id)
        self.assertEqual((event['outcome'], event['originalOutcome'], event['corrected']), ('correct', 'wrong', True))
        # 其他两题、自评/笔记/原报告不变
        self.assertEqual(self.store.get(ev.K_EVENT, 'practice:run-c2:q1')['outcome'], 'correct')
        self.assertFalse(self.store.get(ev.K_EVENT, 'practice:run-c2:q1')['corrected'])
        self.assertEqual(self.store.get(ev.K_EVENT, 'practice:run-c2:q3')['outcome'], 'wrong')
        self.assertFalse(self.store.get(ev.K_EVENT, 'practice:run-c2:q3')['corrected'])
        archive = study.read_archive(self.root)
        voided = [m for m in archive['mistakes'] if m.get('voided')]
        self.assertEqual(len(voided), 1)
        self.assertEqual(voided[0]['origin'], self.event_id)
        self.assertTrue(voided[0]['correctedOutcome'])
        self.assertEqual(voided[0]['correctionId'], c['correction']['id'])
        active = study.active_mistakes(archive['mistakes'])
        self.assertEqual({m['topic'] for m in active}, {'二次函数'})
        self.assertTrue(voided[0]['markdown'])  # 旧错题原文保留可查阅
        # 掌握度/历史：按上游 v2 掌握度模型从更正前状态重算（不再用第二轮旧加权公式），
        # 重放值、归档值和历史末点必须一致，并携带可用于风险计算的 v2 置信信息。
        progress = archive['progress']
        self.assertEqual(progress['mastery']['一次函数'], p['preview']['mastery']['after'])
        self.assertEqual(progress['mastery']['二次函数'], 0.0)
        state = lc._load_state(self.root)
        history = state['masteryHistory']['一次函数']
        point = history[-1]
        self.assertEqual(point['value'], progress['mastery']['一次函数'])
        self.assertEqual(point['source'], '误判更正')
        self.assertEqual(point['correctionId'], c['correction']['id'])
        self.assertEqual(sum(1 for h in history if h.get('source') == '误判更正'), 1)
        self.assertEqual(point['model'], mm.MODEL_V2)
        self.assertEqual((point['items'], point['selfItems']), (2, 0))
        self.assertGreater(point['info'], 0.0)
        self.assertAlmostEqual(point['info'], mm.state_for(
            point['value'], history, lc._today(None))['info'], places=3)
        self.assertAlmostEqual(point['sigma'], mm.point_fields(
            mm.logit(point['value']), point['info'])['sigma'], delta=0.0002)
        self.assertLessEqual(point['low'], point['value'])
        self.assertGreaterEqual(point['high'], point['value'])
        self.assertEqual(point['delta'], 0.0)  # baseline had no prior mastery; this is the first v2 observation
        # 复习队列、风险、洞察、建议的真实视图联动
        queue_ids = {item['id'] for item in lc.review_queue(self.root)['items']}
        self.assertNotIn('mistake:' + voided[0]['id'], queue_ids)
        self.assertIn('mistake:' + next(m['id'] for m in active), queue_ids)
        home_after = lc.home_view(self.root)
        # Reading home must not mistake the corrected progress for an external write and append
        # a second "学习档案" point (which would double-count evidence and lower confidence).
        self.assertEqual(lc._load_state(self.root)['masteryHistory']['一次函数'], history)
        self.assertEqual(home_after['mistakeCount'], 1)
        self.assertNotEqual(home_after['insight'], self.home_before['insight'])
        # The upstream posterior for 一次函数 is below WEAK after replaying from the cold-start
        # prior, so both low-mastery knowledge points are weak; this count follows mastery, not
        # the number of remaining mistakes.
        self.assertEqual(home_after['weakCount'],
                         sum(1 for value in progress['mastery'].values() if value < lc.WEAK))
        self.assertEqual({row['knowledge'] for row in lc.forgetting_view(self.root)['items']
                          if row['status'] == 'weak'}, {'一次函数', '二次函数'})
        risk_before = p['preview']['risk']['scoreBefore']
        risk_after = p['preview']['risk']['scoreAfter']
        self.assertIsNotNone(risk_before)
        self.assertLess(risk_after, risk_before)
        live_row = next(r for r in lc.forgetting_view(self.root)['items'] if r['knowledge'] == '一次函数')
        self.assertEqual(live_row['risk'], risk_after)
        self.assertEqual(live_row['mastery'], progress['mastery']['一次函数'])
        self.assertEqual(live_row['confidenceInterval'], [point['low'], point['high']])
        self.assertTrue(p['preview']['suggestions'])
        self.assertTrue(p['preview']['realReviewQueue']['removed'])
        # 学习记忆（薄弱点只关联二次函数 q3）不被这次更正删除
        entries = MemoryClient(MemoryMCPServer(self.ws)).recall('')['entries']
        self.assertEqual(len(entries), 1)
        self.assertEqual(entries[0]['refs'], ['practice:run-c2:q3'])
        # 重复确认：同 requestId 幂等回放，不重复写
        snapshot_now = self.files_snapshot()
        c2 = ev.confirm_correction(self.store, {'eventId': self.event_id, 'correctOutcome': 'correct',
                                                 'reason': 'misjudged', 'version': version,
                                                 'requestId': 'req-confirm-0001'})
        self.assertTrue(c2['alreadyConfirmed'])
        self.assertFalse(c2['written'])
        self.assertEqual(self.files_snapshot(), snapshot_now)
        # 同请求标识不能挪作另一个目标
        with self.assertRaises(Exception):
            ev.confirm_correction(self.store, {'eventId': 'practice:run-c2:q3', 'correctOutcome': 'correct',
                                               'reason': 'misjudged', 'version': version,
                                               'requestId': 'req-confirm-0001'})
        # 不同请求标识重复确认同一目标：仍幂等，不新增更正/历史点
        again = self.preview()
        c3 = ev.confirm_correction(self.store, {'eventId': self.event_id, 'correctOutcome': 'correct',
                                                 'reason': 'misjudged', 'version': again['version'],
                                                 'requestId': 'req-confirm-0002'})
        self.assertTrue(c3['alreadyConfirmed'])
        self.assertFalse(c3['written'])
        self.assertEqual(len(self.store.list(ev.K_CORRECTION)), 1)
        self.assertEqual(sum(1 for h in lc._load_state(self.root)['masteryHistory']['一次函数']
                             if h.get('source') == '误判更正'), 1)
        # “暂时保留”零写入
        snap = self.files_snapshot()
        rej = ev.reject_correction(self.store, {'eventId': self.event_id})
        self.assertTrue(rej['rejected'])
        self.assertFalse(rej['written'])
        self.assertFalse(rej['evidenceChanged'])
        self.assertEqual(self.files_snapshot(), snap)
        # 重启（新实例）后：证据、作废错题、掌握历史、记忆、队列一致，重放旧副本不复活
        reopened = make_store(self.root, username='stage8-student', role='student')
        self.assertEqual(reopened.get(ev.K_EVENT, self.event_id)['outcome'], 'correct')
        self.assertTrue(reopened.get(ev.K_EVENT, self.event_id)['corrected'])
        self.assertEqual(lc.home_view(self.root)['mistakeCount'], 1)
        corrected_mastery = progress['mastery']['一次函数']
        self.assertEqual(study.read_archive(self.root)['progress']['mastery']['一次函数'], corrected_mastery)
        # 旧副本/旧待办：同 id 的旧“wrong”文档与引用该证据的待办账本操作重放/对账后都不复活
        stale_doc = dict(event)
        stale_doc.update({'outcome': 'wrong', 'corrected': False, 'originalOutcome': '', 'updatedAt': event['updatedAt']})
        ev.stage_evidence(reopened, [stale_doc], [])
        self.assertEqual(reopened.get(ev.K_EVENT, self.event_id)['outcome'], 'correct')
        stale_op = ev.ledger_op('一次函数', before=0.65, score=0.65, weight=0.6, first_factor=1.0,
                                source='练习诊断', kind='practice', event_ids=[self.event_id],
                                op_id='op:stale-copy-1')
        with reopened.transaction():
            reopened.put(ev.K_PENDING_OP, 'op:stale-copy-1', {'id': 'op:stale-copy-1', 'op': stale_op, 'status': 'pending'})
        rec = ev.reconcile(reopened)
        self.assertEqual(reopened.get(ev.K_EVENT, self.event_id)['outcome'], 'correct')
        self.assertIsNone(reopened.get(ev.K_PENDING_OP, 'op:stale-copy-1'))
        self.assertFalse(any(o.get('id') == 'op:stale-copy-1' for o in ev._get_ledger(reopened)['topics']['一次函数']['ops']))
        self.assertEqual(study.read_archive(self.root)['progress']['mastery']['一次函数'], corrected_mastery)
        self.assertEqual(sum(1 for h in lc._load_state(self.root)['masteryHistory']['一次函数']
                             if h.get('source') == '误判更正'), 1)

    def test_correction_after_review_replays_upstream_v2_and_does_not_double_count(self):
        archive = study.read_archive(self.root)
        mistake_id = next(m['id'] for m in archive['mistakes']
                          if m['topic'] == '一次函数' and not m.get('voided'))
        review = lc.complete_review(self.root, 'mistake:' + mistake_id, 'good', round2_store=self.store)
        self.assertEqual(review['mastery']['after'],
                         study.read_archive(self.root)['progress']['mastery']['一次函数'])
        actual = lc._load_state(self.root)['masteryHistory']['一次函数']
        self.assertEqual(actual[-1]['model'], mm.MODEL_V2)
        self.assertEqual(actual[-1]['source'], '错题复习')
        self.assertGreater(actual[-1]['info'], 0.0)
        # Replaying the stored observations before correcting must reproduce the upstream v2
        # history exactly (including the later review point), rather than the retired weighted sum.
        p = self.preview()
        self.assertTrue(p['preview']['mastery']['safe'])
        self.assertEqual(p['preview']['history']['before'], actual)
        rebuilt = p['preview']['history']['after']
        self.assertTrue(all(point.get('model') == mm.MODEL_V2 for point in rebuilt[-2:]))
        self.assertEqual(rebuilt[-1]['source'], '错题复习')
        self.assertEqual(rebuilt[-1]['value'], p['preview']['mastery']['after'])
        self.assertLess(p['preview']['risk']['scoreAfter'], p['preview']['risk']['scoreBefore'])

        c = ev.confirm_correction(self.store, {'eventId': self.event_id, 'correctOutcome': 'correct',
                                                'reason': 'misjudged', 'version': p['version'],
                                                'requestId': 'req-review-replay-0001'})
        self.assertTrue(c['written'])
        self.assertEqual(c['pendingSteps'], [])
        progress_value = study.read_archive(self.root)['progress']['mastery']['一次函数']
        self.assertEqual(progress_value, p['preview']['mastery']['after'])
        history = lc._load_state(self.root)['masteryHistory']['一次函数']
        self.assertEqual([point['value'] for point in history], [point['value'] for point in rebuilt])
        corrected = [point for point in history if point.get('source') == '误判更正']
        self.assertEqual(len(corrected), 1)
        self.assertEqual(corrected[0]['correctionId'], c['correction']['id'])
        self.assertEqual(corrected[0]['correctedEventId'], self.event_id)
        # A later home read must use lastMastery updated by the correction; otherwise it would
        # record the same progress change as a second external observation.
        lc.home_view(self.root)
        self.assertEqual(lc._load_state(self.root)['masteryHistory']['一次函数'], history)
        live = next(row for row in lc.forgetting_view(self.root)['items'] if row['knowledge'] == '一次函数')
        self.assertEqual(live['mastery'], progress_value)
        self.assertEqual(live['risk'], p['preview']['risk']['scoreAfter'])

    def test_failure_processing_resume_and_isolation(self):
        from unittest import mock
        p = self.preview()
        expected_mastery = p['preview']['mastery']['after']
        self.assertTrue(p['preview']['mastery']['safe'])
        real_void = study.void_mistake
        with mock.patch('backend.study.void_mistake', side_effect=OSError('locked')):
            c = ev.confirm_correction(self.store, {'eventId': self.event_id, 'correctOutcome': 'correct',
                                                    'version': p['version'], 'requestId': 'req-fail-0001'})
        self.assertTrue(c['processing'])
        self.assertEqual(c['pendingSteps'], ['mistakes'])
        self.assertEqual(c['correction']['status'], 'pending')
        self.assertEqual(self.store.get(ev.K_EVENT, self.event_id)['outcome'], 'correct')  # 证据已确认，不丢
        # 失败的错题作废步骤不影响已成功的重算步骤；此时错题仍可复习，直到对账补完
        self.assertEqual(study.read_archive(self.root)['progress']['mastery']['一次函数'], expected_mastery)
        self.assertEqual([m for m in study.read_archive(self.root)['mistakes'] if m.get('voided')], [])
        # 失败后同 requestId 回放返回同一条处理中结果，不会重复写
        replay = ev.confirm_correction(self.store, {'eventId': self.event_id, 'correctOutcome': 'correct',
                                                     'version': p['version'], 'requestId': 'req-fail-0001'})
        self.assertTrue(replay['alreadyConfirmed'])
        self.assertFalse(replay['written'])
        # 修复后由对账继续：错题作废、掌握度重算、记忆保留
        rec = ev.reconcile(self.store)
        self.assertEqual(rec['corrections'], 1)
        self.assertEqual(study.read_archive(self.root)['progress']['mastery']['一次函数'], expected_mastery)
        archive = study.read_archive(self.root)
        self.assertEqual(len([m for m in archive['mistakes'] if m.get('voided')]), 1)
        self.assertNotIn('mistake:' + next(m['id'] for m in archive['mistakes'] if m.get('voided')),
                         {item['id'] for item in lc.review_queue(self.root)['items']})
        voided = [m for m in archive['mistakes'] if m.get('voided')]
        self.assertEqual(len(voided), 1)
        corr = self.store.get(ev.K_CORRECTION, c['correction']['id'])
        self.assertEqual(corr['status'], 'confirmed')
        self.assertEqual(corr['pendingSteps'], [])
        self.assertEqual(corr.get('masteryAfter'), expected_mastery)
        self.assertEqual(len(MemoryClient(MemoryMCPServer(self.ws)).recall('')['entries']), 1)
        # 跨身份/教师隔离：其他学生看不到也改不了，教师不可操作
        from backend.round2.contracts import Round2Forbidden, Round2NotFound
        other = make_store(self.root, username='another-student', role='student')
        with self.assertRaises(Round2NotFound):
            ev.preview_correction(other, {'eventId': self.event_id, 'correctOutcome': 'correct'})
        self.assertEqual(ev.list_candidates(other)['items'], [])
        teacher = make_store(self.root, username='stage8-teacher', role='teacher')
        with self.assertRaises(Round2Forbidden):
            ev.preview_correction(teacher, {'eventId': self.event_id, 'correctOutcome': 'correct'})
        with self.assertRaises(Round2Forbidden):
            ev.confirm_correction(teacher, {'eventId': self.event_id, 'correctOutcome': 'correct',
                                            'version': p['version'], 'requestId': 'req-teacher-0001'})
        with self.assertRaises(Round2Forbidden):
            ev.list_evidence(teacher)

    def test_correction_without_ledger_marks_pending_verification_not_inventing_mastery(self):
        # 旧档案回填的证据没有账本观测：可以说“待核实”，不能按现值倒推或重写旧分数
        root = temp_root(self)
        store = make_store(root, username='legacy-student', role='student')
        ws = workspace(root, None)
        hand_off(ws, practice_payload(), run_id='run-legacy', round2_store=None)
        rec = ev.reconcile(store)
        self.assertEqual(rec['events'], 2)
        event_id = 'practice:run-legacy:q2'
        progress_before = study.read_archive(root)['progress']['mastery']['一次函数']
        p = ev.preview_correction(store, {'eventId': event_id, 'correctOutcome': 'correct'})
        self.assertFalse(p['preview']['mastery']['safe'])
        self.assertTrue(p['preview']['verification'])
        c = ev.confirm_correction(store, {'eventId': event_id, 'correctOutcome': 'correct',
                                           'version': p['version'], 'requestId': 'req-verify-0001'})
        self.assertFalse(c.get('processing'))
        self.assertEqual(c['event']['outcome'], 'correct')
        archive = study.read_archive(root)
        self.assertEqual(archive['progress']['mastery']['一次函数'], progress_before)
        ledger = ev._get_ledger(store)
        self.assertIn('一次函数', ledger['pendingTopics'])
        self.assertTrue(any(m.get('voided') and m.get('origin') == event_id for m in archive['mistakes']))
        self.assertEqual(c['pendingVerification'], ['掌握度历史不足，已标记待核实（未改动旧掌握度/历史）。'])
        # 回填的列表型证据在重启后仍在（学习档案不会丢更正后的证据状态）
        reopened = make_store(root, username='legacy-student', role='student')
        self.assertEqual(reopened.get(ev.K_EVENT, event_id)['outcome'], 'correct')


def store_events(store):
    return store.list(ev.K_EVENT)




class Stage8MemoryAndStorageProtectionTests(unittest.TestCase):
    def test_memory_refs_keep_until_last_evidence_then_remove(self):
        root = temp_root(self)
        store = make_store(root, username='stage8-mem', role='student')
        ws = workspace(root, store)
        questions = [
            {'id': 1, 'type': 'fill', 'stem': '二次函数 $y=x^2$ 的对称轴是直线____。', 'options': [],
             'knowledge': '二次函数', 'difficulty': '基础', 'answer': 'x=0', 'explanation': '顶点在原点。'},
            {'id': 2, 'type': 'fill', 'stem': '二次函数 $y=x^2$ 的顶点坐标是____。', 'options': [],
             'knowledge': '二次函数', 'difficulty': '基础', 'answer': '(0,0)', 'explanation': '顶点在原点。'},
        ]
        answers = {1: 'x=1', 2: '(1,1)'}
        diagnosis = {'items': [
            {'id': 1, 'verdict': 'wrong', 'score': 2, 'max': 10, 'comment': '对称轴看错了。'},
            {'id': 2, 'verdict': 'wrong', 'score': 0, 'max': 10, 'comment': '顶点坐标看错了。'},
        ], 'diagnosis': '二次函数需要先巩固图像。'}
        payload = dict(title='二次函数巩固', subject='数学', questions=questions, answers=answers,
                       diagnosis=build_diagnosis(diagnosis, questions, answers))
        summary = hand_off(ws, payload, run_id='run-mem', round2_store=store)
        self.assertEqual((summary['mistakes'], summary['memories']), (2, 1))
        e1, e2 = 'practice:run-mem:q1', 'practice:run-mem:q2'
        doc1, doc2 = store.get(ev.K_EVENT, e1), store.get(ev.K_EVENT, e2)
        self.assertEqual(doc1['links']['memoryIds'], doc2['links']['memoryIds'])
        mid = doc1['links']['memoryIds'][0]
        entries = MemoryClient(MemoryMCPServer(ws)).recall('')['entries']
        self.assertEqual([(e['id'], e['refs']) for e in entries], [(mid, [e1, e2])])
        self.assertEqual(study.read_archive(root)['progress']['mastery']['二次函数'], 0.1)
        # 更正第 1 题：该薄弱点仍被第 2 题支撑，保留并只移除一个 ref
        p1 = ev.preview_correction(store, {'eventId': e1, 'correctOutcome': 'correct', 'reason': 'misjudged'})
        self.assertEqual(p1['preview']['weaknesses']['kept'][0]['id'], mid)
        self.assertEqual(p1['preview']['weaknesses']['removed'], [])
        c1 = ev.confirm_correction(store, {'eventId': e1, 'correctOutcome': 'correct', 'reason': 'misjudged',
                                            'version': p1['version'], 'requestId': 'req-mem-0001'})
        self.assertFalse(c1.get('processing'))
        entries = MemoryClient(MemoryMCPServer(ws)).recall('')['entries']
        self.assertEqual([(e['id'], e['refs']) for e in entries], [(mid, [e2])])
        archive = study.read_archive(root)
        # Upstream v2 posterior, computed from the remaining evidence and checked against preview.
        self.assertEqual(archive['progress']['mastery']['二次函数'], p1['preview']['mastery']['after'])
        point1 = lc._load_state(root)['masteryHistory']['二次函数'][-1]
        self.assertEqual((point1['model'], point1['value']), (mm.MODEL_V2, archive['progress']['mastery']['二次函数']))
        self.assertGreater(point1['info'], 0.0)
        self.assertEqual(len(study.active_mistakes(archive['mistakes'])), 1)
        # 更正第 2 题：最后一条证据也撤销后，自动生成的薄弱点记忆才移除
        p2 = ev.preview_correction(store, {'eventId': e2, 'correctOutcome': 'correct', 'reason': 'misjudged'})
        self.assertEqual(p2['preview']['weaknesses']['removed'][0]['id'], mid)
        c2 = ev.confirm_correction(store, {'eventId': e2, 'correctOutcome': 'correct', 'reason': 'misjudged',
                                            'version': p2['version'], 'requestId': 'req-mem-0002'})
        self.assertFalse(c2.get('processing'))
        self.assertEqual(MemoryClient(MemoryMCPServer(ws)).recall('')['entries'], [])
        archive = study.read_archive(root)
        self.assertEqual(archive['progress']['mastery']['二次函数'], p2['preview']['mastery']['after'])
        point2 = lc._load_state(root)['masteryHistory']['二次函数'][-1]
        self.assertEqual((point2['model'], point2['value']), (mm.MODEL_V2, archive['progress']['mastery']['二次函数']))
        # Information depends on the two items' quality/difficulty, not on their scores; correcting
        # the second answer raises the estimate while confidence stays at the same two-item level.
        self.assertGreater(point2['value'], point1['value'])
        self.assertGreaterEqual(point2['info'], point1['info'])
        self.assertEqual(study.active_mistakes(archive['mistakes']), [])
        # Both mistakes are gone from the queue, but the upstream knowledge-point memory remains
        # due because its corrected mastery (0.57) is still weak. That is a forgetting review, not
        # a resurrected mistake/evidence record.
        queue_after = lc.review_queue(root)['items']
        self.assertTrue(queue_after)
        self.assertEqual({item['kind'] for item in queue_after}, {'knowledge'})
        self.assertEqual({item['knowledge'] for item in queue_after}, {'二次函数'})
        self.assertEqual(queue_after[0]['mastery'], archive['progress']['mastery']['二次函数'])
        self.assertEqual(lc.home_view(root)['mistakeCount'], 0)
        self.assertNotEqual(lc.home_view(root)['insight'], '')
        # 再次对账/重启：旧证据或旧待办不能让已移除的记忆/错题复活
        rec = ev.reconcile(store)
        self.assertEqual(rec['pending'], 0)
        self.assertEqual(MemoryClient(MemoryMCPServer(ws)).recall('')['entries'], [])
        reopened = make_store(root, username='stage8-mem', role='student')
        self.assertEqual(ev.evidence_summary(reopened)['corrected'], 2)
        self.assertEqual(MemoryClient(MemoryMCPServer(ws)).recall('')['entries'], [])

    def test_protected_storage_no_plaintext_outbox_or_temp_leak(self):
        root = temp_root(self)
        store = make_store(root, username='stage8-disk', role='student')
        ws = workspace(root, store)
        payload = practice_payload()
        hand_off(ws, payload, run_id='run-disk', round2_store=store)
        # 新链路仅使用 Round2Store（按身份加密的 SQLite），不再写任何明文 outbox 文件
        names = [p.relative_to(root).as_posix().lower() for p in root.rglob('*') if p.is_file()]
        self.assertFalse([n for n in names if 'outbox' in n or 'stage8' in n])
        round2_files = [p for p in (root / 'round2').rglob('*') if p.is_file()]
        self.assertTrue(round2_files)
        plaintext_markers = ['解方程'.encode('utf-8'), '2x-3=8，x=5.5'.encode('utf-8'),
                             '漏乘常数'.encode('utf-8'), '一次函数'.encode('utf-8')]
        for path in round2_files:
            raw = path.read_bytes()
            for index, marker in enumerate(plaintext_markers):
                self.assertNotIn(marker, raw, f'第 {index} 个敏感标记明文出现在 {path.name} 中')
        # 同身份可读（密文确实保存了完整题目/答案），另一学生身份物理上是另一个库读不到
        doc = store.get(ev.K_EVENT, 'practice:run-disk:q2')
        self.assertIn('2x-3=8', doc['answer'])
        self.assertIn('解方程', doc['question'])
        other = make_store(root, username='another-student', role='student')
        self.assertIsNone(other.get(ev.K_EVENT, 'practice:run-disk:q2'))
        self.assertEqual(other.list(ev.K_EVENT), [])
        # 跨身份直接拿到密文 blob 也解不开（替身加密器按身份熵混淆）
        other_cryptor = make_store(root, username='stage8-disk', role='teacher')
        self.assertIsNone(other_cryptor.get(ev.K_EVENT, 'practice:run-disk:q2'))
        # 旧学习档案目录没有新增任何本阶段文件，原有文件格式保持不变（错题可选字段只在有值时写出）
        base = study.archive_root(root)
        leaked = [p.name for p in base.rglob('*') if p.is_file() and p.name.startswith('round2-')]
        self.assertEqual(leaked, [])



if __name__ == '__main__':
    unittest.main()
