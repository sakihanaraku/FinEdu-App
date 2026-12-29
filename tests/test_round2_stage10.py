"""第二轮第 10 阶段（10A）专项回归：回收站完整生命周期 × 统一证据 × 成长反馈/个人地图。

全部使用虚构数据、本地临时目录、替身加密器；不联网、不调用任何模型。
覆盖 Plan 118 / 交接 §3 第 5 条的 10A 空白：
- 会话移入回收站 → 到期前仍保留 → 到期（含“关机跨期”后新进程/新存储句柄）彻底删除；
  成长反馈/地图/节点详情/统一证据列表与摘要始终撤下且不泄原文；
- 证据直接入回收站、恢复不覆盖新资料、不重复计分；彻底删除后重建地图/重开仍不复活；
- 清理失败整体回滚、仍隐藏且可重试；切换学生/教师账户隔离，教师不可清理他人条目；
- 独立的学习记忆、摘录、归档不随来源删除。
"""
from __future__ import annotations

import asyncio
import json
import unittest
from datetime import timedelta

import httpx

from backend.round2 import evidence as ev
from backend.round2 import growth, trash
from backend.round2.contracts import (Round2Conflict, Round2NotFound, parse_iso,
                                      utcnow)
from tests.round2_support import make_store, route_app, temp_root

MARK = 'S10-PURGED-MARK-7f3a 虚构题面不应出现在任何日常读取或摘要中'
ANSWER_MARK = 'S10-ANSWER-MARK-91c2 虚构作答不应出现在摘要中'


class Base(unittest.TestCase):
    def setUp(self):
        self.root = temp_root(self)
        self._n = 0

    def student(self, name=None):
        self._n += 1
        return make_store(self.root, role='student', username=name or f'student-s10-{self._n}')

    def teacher(self, name=None):
        self._n += 1
        return make_store(self.root, role='teacher', username=name or f'teacher-s10-{self._n}')

    def call(self, store, method, path, **kw):
        async def go():
            app = route_app(store)
            async with httpx.AsyncClient(transport=httpx.ASGITransport(app=app), base_url='http://t') as c:
                return await c.request(method, path, **kw)
        return asyncio.run(go())

    def ok(self, store, method, path, **kw):
        r = self.call(store, method, path, **kw)
        self.assertTrue(200 <= r.status_code < 300, f'{method} {path} -> {r.status_code} {r.text[:400]}')
        return r.json()

    def err(self, store, method, path, expect=422, **kw):
        r = self.call(store, method, path, **kw)
        self.assertEqual(r.status_code, expect, f'{method} {path} -> {r.status_code} {r.text[:400]}')
        return r.json()

    def add(self, store, key, **kw):
        body = {'sourceKey': key, 'source': 'practice', 'subject': '数学', 'topic': '一次函数',
                'outcome': 'correct', 'question': f'虚构题目 {key}', 'answer': '虚构作答',
                'difficulty': '基础'}
        body.update(kw)
        return self.ok(store, 'POST', '/round2/evidence/events', json=body)['event']

    def events_payload(self, store):
        return json.dumps(self.ok(store, 'GET', '/round2/evidence/events'), ensure_ascii=False)

    def growth_payloads(self, store):
        out = [json.dumps(self.ok(store, 'GET', '/round2/growth/feedback'), ensure_ascii=False),
               json.dumps(self.ok(store, 'GET', '/round2/growth/map'), ensure_ascii=False)]
        for topic in ('二次函数', '一次函数'):
            node_id = growth._node_id('数学', topic)
            r = self.call(store, 'GET', '/round2/growth/map/nodes/' + node_id)
            out.append(r.text)
        return out

    def assert_no_mark(self, payloads, marks=(MARK, ANSWER_MARK, 'turn-s10-1', 'sess-s10-1')):
        blob = '\n'.join(payloads)
        for mark in marks:
            self.assertNotIn(mark, blob, 'withdrawn source text leaked: ' + mark)


class GrowthTrashLifecycleStage10Tests(Base):
    def _session_evidence(self, s):
        ev.record_chat_evidence(s, turn_id='turn-s10-1', prompt=MARK + ' 请讲讲二次函数的图像与对称轴',
                                action='coach', mode='studio', job_id='job-s10-1', session_id='sess-s10-1')
        self.add(s, 'a-keep', topic='一次函数', outcome='correct')

    def test_session_discussion_stays_withdrawn_across_expiry_and_purge(self):
        s = self.student('student-s10-purge')
        self._session_evidence(s)
        m0 = self.ok(s, 'GET', '/round2/growth/map')
        self.assertEqual({n['topic'] for n in m0['nodes']}, {'二次函数', '一次函数'})
        f0 = self.ok(s, 'GET', '/round2/growth/feedback')
        self.assertEqual(f0['counts']['discussions'], 1)
        listed0 = self.events_payload(s)
        self.assertIn(MARK, listed0, 'sanity: the discussion evidence is visible before trashing')

        t0 = utcnow()
        moved = trash.move_to_trash(s, source_kind='session', source_id='sess-s10-1', title='虚构会话',
                                    payload={'session': {'id': 'sess-s10-1', 'title': '虚构会话'},
                                             'turns': [{'id': 'turn-s10-1', 'question': MARK,
                                                        'answer': ANSWER_MARK}]}, now=t0)
        tid = moved['item']['id']
        expires = parse_iso(moved['item']['expiresAt'])
        self.assertEqual(self.ok(s, 'GET', '/round2/trash/stats')['purged'], 0)

        # 移入回收站后：日常学习证据列表/摘要/成长反馈/地图/详情全部不再出现已删正文。
        for label in ('trashed'):
            payloads = self.growth_payloads(s) + [self.events_payload(s),
                                                  json.dumps(self.ok(s, 'GET', '/round2/evidence/summary'), ensure_ascii=False)]
            self.assert_no_mark(payloads)
            self.err(s, 'GET', '/round2/growth/map/nodes/' + growth._node_id('数学', '二次函数'), 404)
        f1 = self.ok(s, 'GET', '/round2/growth/feedback')
        self.assertEqual((f1['counts']['answers'], f1['counts']['discussions']), (1, 0))
        self.assertEqual(f1['withdrawn']['count'], 1)
        summary1 = self.ok(s, 'GET', '/round2/evidence/summary')
        self.assertEqual(summary1['total'], 1, '统一证据摘要不应计入回收站中的已删证据')
        self.assertEqual(summary1['kinds']['discussion'], 0)

        # 到期前 1 秒（含“关机”后新存储句柄）仍保留，不误删。
        before = expires - timedelta(seconds=1)
        self.assertEqual(trash.cleanup_expired(s, now=before), [])
        reopened = make_store(self.root, role='student', username='student-s10-purge')
        self.assertEqual(trash.cleanup_expired(reopened, now=before), [])
        self.assertEqual(len(self.ok(reopened, 'GET', '/round2/trash')['items']), 1)
        self.assert_no_mark(self.growth_payloads(reopened) + [self.events_payload(reopened)])
        # 到期前仍可以恢复；此处不恢复，直接验证跨期到期清理。
        self.assertTrue(reopened.exists(trash.KIND_ITEM, tid))

        # 模拟关机跨期：到期后由新的存储句柄清理 → 彻底删除，留下不可逆标记。
        cleaned = trash.cleanup_expired(reopened, now=expires + timedelta(seconds=1))
        self.assertEqual([c['trashId'] for c in cleaned], [tid])
        self.assertTrue(cleaned[0]['purged'])
        self.assertIsNone(reopened.get(trash.KIND_ITEM, tid))
        self.assertEqual(self.ok(reopened, 'GET', '/round2/trash')['total'], 0)
        self.assertTrue(reopened.exists(trash.KIND_PURGED, trash._mark_id('session', 'sess-s10-1')))

        # 彻底删除后：成长反馈、地图、详情、统一证据列表/摘要仍撤下且不泄文（不因内部原始事件仍在而复活）。
        payloads = self.growth_payloads(reopened) + [self.events_payload(reopened),
                                                    json.dumps(self.ok(reopened, 'GET', '/round2/evidence/summary'), ensure_ascii=False)]
        self.assert_no_mark(payloads)
        self.err(reopened, 'GET', '/round2/growth/map/nodes/' + growth._node_id('数学', '二次函数'), 404)
        f2 = self.ok(reopened, 'GET', '/round2/growth/feedback')
        self.assertEqual((f2['counts']['answers'], f2['counts']['discussions']), (1, 0))
        summary2 = self.ok(reopened, 'GET', '/round2/evidence/summary')
        self.assertEqual(summary2['total'], 1)
        self.assertEqual(summary2['kinds']['discussion'], 0)

        # 重建地图/重建证据摘要/再次读取仍不复活旧证据。
        self.ok(reopened, 'POST', '/round2/growth/map/rebuild', json={})
        again = self.growth_payloads(reopened) + [self.events_payload(reopened)]
        self.assert_no_mark(again)
        self.assertEqual({n['topic'] for n in self.ok(reopened, 'GET', '/round2/growth/map')['nodes']}, {'一次函数'})

        # 同一话题的新资料仍可正常入图/计入，且看不到旧被删内容。
        self.add(reopened, 'a-new-two', topic='二次函数', outcome='wrong',
                 question='新二次函数题 S10-NEW-2 虚构', answer='新作答', difficulty='基础')
        m3 = self.ok(reopened, 'GET', '/round2/growth/map')
        two = next(n for n in m3['nodes'] if n['topic'] == '二次函数')
        self.assertEqual((two['answers'], two['discussions'], two['correct'], two['wrong']), (1, 0, 0, 1))
        d3 = self.ok(reopened, 'GET', '/round2/growth/map/nodes/' + two['id'])
        self.assertIn('S10-NEW-2', json.dumps(d3, ensure_ascii=False))
        self.assert_no_mark(self.growth_payloads(reopened))

    def test_evidence_trash_restore_conflict_no_double_count_and_purge_no_revive(self):
        s = self.student()
        self.add(s, 'a-one', topic='一次函数', outcome='correct', question='第一题 S10-E-1')
        self.add(s, 'a-two', topic='一次函数', outcome='wrong', question='第二题 S10-E-2', answer=ANSWER_MARK)
        self.ok(s, 'POST', '/round2/evidence/events', json={'sourceKey': 'sr-1', 'source': 'chat',
               'subject': '数学', 'topic': '一次函数', 'outcome': 'correct', 'selfReport': True,
               'question': ''})
        self.assertEqual(self.ok(s, 'GET', '/round2/growth/map')['nodes'][0]['answers'], 2)

        # 直接移入回收站（payload 为真实事件文档）→ 计入撤下。
        moved = trash.move_to_trash(s, source_kind='evidence', source_id='a-two', now=utcnow())
        tid = moved['item']['id']
        self.assertEqual(self.ok(s, 'GET', '/round2/growth/map')['nodes'][0]['answers'], 1)
        self.assertNotIn(ANSWER_MARK, self.events_payload(s))
        summary = self.ok(s, 'GET', '/round2/evidence/summary')
        self.assertEqual(summary['total'], 2)
        self.assertEqual(summary['kinds']['answer'], 1)

        # 回收站期间出现同话题新资料：不受旧副本影响、不被覆盖。
        self.add(s, 'a-new', topic='一次函数', outcome='correct', question='新资料 S10-E-NEW')
        m1 = self.ok(s, 'GET', '/round2/growth/map')['nodes'][0]
        self.assertEqual((m1['answers'], m1['correct'], m1['wrong']), (2, 2, 0))

        # 恢复原证据：不覆盖新资料，两份都在，各计一次（不重复计分）。
        res = trash.restore(s, tid, now=utcnow())
        self.assertEqual((res['restored'], res['scored'], res['notified'], res['copiesRevived']), (True, False, False, 0))
        m2 = self.ok(s, 'GET', '/round2/growth/map')['nodes'][0]
        self.assertEqual((m2['answers'], m2['correct'], m2['wrong']), (3, 2, 1))
        self.assertIsNotNone(s.get(ev.K_EVENT, 'a-two'))
        self.assertIn('S10-E-NEW', self.events_payload(s))
        with self.assertRaises(Round2NotFound):
            trash.restore(s, tid, now=utcnow())
        self.assertEqual(len(s.list(ev.K_EVENT)), 4)
        self.assertEqual(self.ok(s, 'GET', '/round2/growth/map')['nodes'][0]['answers'], 3)

        # 再移入并恢复两次以上仍不重复计分/不产生副本。
        moved2 = trash.move_to_trash(s, source_kind='evidence', source_id='a-two', now=utcnow())
        self.assertEqual(self.ok(s, 'GET', '/round2/growth/map')['nodes'][0]['answers'], 2)
        trash.restore(s, moved2['item']['id'], now=utcnow())
        self.assertEqual(self.ok(s, 'GET', '/round2/growth/map')['nodes'][0]['answers'], 3)
        self.assertEqual(len(s.list(ev.K_EVENT)), 4)

        # 彻底删除：原证据文档被还原到回收站后彻底删除，不再出现在列表/摘要/成长中，重建不复活。
        moved3 = trash.move_to_trash(s, source_kind='evidence', source_id='a-two', now=utcnow())
        self.assertTrue(trash.purge(s, moved3['item']['id'], now=utcnow())['purged'])
        self.assertIsNone(s.get(ev.K_EVENT, 'a-two'))
        self.ok(s, 'POST', '/round2/growth/map/rebuild', json={})
        payloads = self.growth_payloads(s) + [self.events_payload(s),
                                              json.dumps(self.ok(s, 'GET', '/round2/evidence/summary'), ensure_ascii=False)]
        self.assert_no_mark(payloads, marks=(ANSWER_MARK, 'S10-E-2'))
        m3 = self.ok(s, 'GET', '/round2/growth/map')['nodes'][0]
        self.assertEqual((m3['answers'], m3['correct'], m3['wrong']), (2, 2, 0))
        summary3 = self.ok(s, 'GET', '/round2/evidence/summary')
        self.assertEqual(summary3['kinds']['answer'], 2)
        # 不存在的旧 id 不能通过恢复重新出现。
        with self.assertRaises(Round2NotFound):
            trash.restore(s, moved3['item']['id'], now=utcnow())

        # 回收站期间出现同话题新资料：原证据恢复后与新资料并存、不覆盖新资料、各计一次。
        s2 = self.student()
        self.add(s2, 'b-one', topic='一次函数', outcome='correct', question='旧内容 S10-B-1')
        mv = trash.move_to_trash(s2, source_kind='evidence', source_id='b-one', now=utcnow())
        self.add(s2, 'b-new', topic='一次函数', outcome='wrong', question='原位新内容 S10-B-NEW')
        self.assertEqual(self.ok(s2, 'GET', '/round2/growth/map')['nodes'][0]['answers'], 1)
        res2 = trash.restore(s2, mv['item']['id'], now=utcnow())
        self.assertTrue(res2['restored'])
        self.assertEqual(s2.get(ev.K_EVENT, 'b-new')['question'], '原位新内容 S10-B-NEW')
        m = self.ok(s2, 'GET', '/round2/growth/map')['nodes'][0]
        self.assertEqual((m['answers'], m['correct'], m['wrong']), (2, 1, 1))
        # 同一稳定 id 已被新内容占用：恢复拒绝，回收站副本保留，原位内容不被覆盖。
        mv2 = trash.move_to_trash(s2, source_kind='evidence', source_id='b-one', now=utcnow())
        fresh = ev.make_event('b-one', 'practice', 'wrong', topic='一次函数', subject='数学',
                              question='占用同位的新内容 S10-B-FRESH')
        s2.put(ev.K_EVENT, 'b-one', fresh)
        with self.assertRaises(Round2Conflict):
            trash.restore(s2, mv2['item']['id'], now=utcnow())
        self.assertIsNotNone(s2.get(trash.KIND_ITEM, mv2['item']['id']))
        self.assertEqual(s2.get(ev.K_EVENT, 'b-one')['question'], '占用同位的新内容 S10-B-FRESH')

    def test_cleanup_failure_stays_hidden_and_retry_purges_for_growth(self):
        s = self.student()
        self._session_evidence(s)
        moved = trash.move_to_trash(s, source_kind='session', source_id='sess-s10-1', title='虚构会话',
                                    payload={'session': {'id': 'sess-s10-1'}, 'turns': [{'id': 'turn-s10-1'}]},
                                    retention_days=1, now=utcnow())
        tid = moved['item']['id']

        def boom(store, kind, sid):
            raise RuntimeError('disk full (simulated cleanup failure)')

        trash.register_purge_hook('session', boom)
        try:
            with self.assertRaises(RuntimeError):
                trash.cleanup_expired(s, now=utcnow() + timedelta(days=3))
            # 清理失败整体回滚：条目/隐藏标记仍在，成长与证据仍不露原文；未留下半清理的 purged 标记。
            self.assertIsNotNone(s.get(trash.KIND_ITEM, tid))
            self.assertFalse(s.exists(trash.KIND_PURGED, trash._mark_id('session', 'sess-s10-1')))
            self.assert_no_mark(self.growth_payloads(s) + [self.events_payload(s)])
            self.assertEqual(self.ok(s, 'GET', '/round2/evidence/summary')['total'], 1)
            self.err(s, 'GET', '/round2/growth/map/nodes/' + growth._node_id('数学', '二次函数'), 404)
        finally:
            trash._PURGE_HOOKS['session'].remove(boom)
        cleaned = trash.cleanup_expired(s, now=utcnow() + timedelta(days=3))
        self.assertEqual([c['trashId'] for c in cleaned], [tid])
        self.assertIsNone(s.get(trash.KIND_ITEM, tid))
        self.assert_no_mark(self.growth_payloads(s) + [self.events_payload(s)])
        self.assertEqual(self.ok(s, 'GET', '/round2/evidence/summary')['total'], 1)

    def test_account_switch_and_teacher_isolation_for_trash_and_growth(self):
        a = self.student('student-s10-a')
        b = self.student('student-s10-b')
        t = self.teacher('teacher-s10-t')
        self._session_evidence(a)
        self.add(b, 'b-keep', topic='二次函数', outcome='correct', question='B 的二次函数 S10-B-ONLY')
        moved = trash.move_to_trash(a, source_kind='session', source_id='sess-s10-1', title='A 的虚构会话',
                                    payload={'session': {'id': 'sess-s10-1'}, 'turns': [{'id': 'turn-s10-1'}]},
                                    now=utcnow())
        tid = moved['item']['id']
        # 切换到另一学生：看不到 A 的回收站条目，自己的地图/反馈不受影响，也不能清理/恢复/彻底删除 A 的条目。
        self.assertEqual(self.ok(b, 'GET', '/round2/trash')['total'], 0)
        self.err(b, 'POST', '/round2/trash/%s/purge' % tid, 404, json={})
        self.err(b, 'POST', '/round2/trash/%s/restore' % tid, 404, json={})
        self.assertIsNotNone(a.get(trash.KIND_ITEM, tid))
        bmap = json.dumps(self.ok(b, 'GET', '/round2/growth/map'), ensure_ascii=False)
        self.assertNotIn(MARK, bmap + json.dumps(self.ok(b, 'GET', '/round2/growth/feedback'), ensure_ascii=False))
        bnodes = self.ok(b, 'GET', '/round2/growth/map')['nodes']
        self.assertEqual([(n['topic'], n['answers']) for n in bnodes], [('二次函数', 1)])
        self.assertIn('S10-B-ONLY', self.events_payload(b))
        # 教师账户：学生专用的成长接口被拒；自己的回收站是独立空库，看不到/动不了学生的条目。
        self.err(t, 'GET', '/round2/growth/map', 403)
        self.err(t, 'GET', '/round2/growth/feedback', 403)
        self.assertEqual(self.ok(t, 'GET', '/round2/trash')['total'], 0)
        self.err(t, 'POST', '/round2/trash/%s/purge' % tid, 404, json={})
        self.err(t, 'POST', '/round2/trash/%s/restore' % tid, 404, json={})
        self.assertIsNotNone(a.get(trash.KIND_ITEM, tid))
        # 切回 A：仍隐藏、仍不泄文。
        self.assert_no_mark(self.growth_payloads(a) + [self.events_payload(a)])
        self.err(a, 'GET', '/round2/growth/map/nodes/' + growth._node_id('数学', '二次函数'), 404)
        # A 自己恢复 → 成长与证据列表重新可见；B 仍看不到 A 的内容。
        self.ok(a, 'POST', '/round2/trash/%s/restore' % tid, json={})
        d = self.ok(a, 'GET', '/round2/growth/map/nodes/' + growth._node_id('数学', '二次函数'))
        self.assertEqual(d['timelineCount'], 1)
        self.assertIn(MARK, self.events_payload(a))
        self.assertNotIn('sess-s10-1', json.dumps(self.ok(b, 'GET', '/round2/evidence/events'), ensure_ascii=False))
        self.assertNotIn(MARK, json.dumps(self.ok(b, 'GET', '/round2/evidence/events'), ensure_ascii=False))

    def test_independent_memory_excerpt_archive_survive_trash_and_purge(self):
        s = self.student()
        self._session_evidence(s)
        # 独立资料：不登记为来源副本（或即使登记为独立种类也不应随来源删除）。
        s.put('memory', 'mem-s10', {'id': 'mem-s10', 'kind': 'memory', 'text': '独立学习记忆 S10-IND-1',
                                    'sourceRef': {'kind': 'session', 'id': 'sess-s10-1'}})
        s.put('excerpt', 'ex-s10', {'id': 'ex-s10', 'kind': 'excerpt', 'text': '独立摘录 S10-IND-2'})
        s.put('archive', 'ar-s10', {'id': 'ar-s10', 'kind': 'archive', 'text': '独立归档 S10-IND-3'})
        for kind, cid in (('memory', 'mem-s10'), ('excerpt', 'ex-s10'), ('archive', 'ar-s10')):
            trash.remember_copy(s, 'session', 'sess-s10-1', kind, cid)
        # 一个真实的内部副本（非独立资料）应随来源彻底删除。
        s.put('version_snapshot', 'vs-s10', {'id': 'vs-s10', 'text': '内部快照 S10-COPY',
                                             'sourceRef': {'kind': 'session', 'id': 'sess-s10-1'}})
        moved = trash.move_to_trash(s, source_kind='session', source_id='sess-s10-1', title='虚构会话',
                                    payload={'session': {'id': 'sess-s10-1'}, 'turns': [{'id': 'turn-s10-1'}]},
                                    now=utcnow())
        res = trash.purge(s, moved['item']['id'], now=utcnow())
        self.assertTrue(res['purged'])
        self.assertEqual(s.get('memory', 'mem-s10')['text'], '独立学习记忆 S10-IND-1')
        self.assertEqual(s.get('excerpt', 'ex-s10')['text'], '独立摘录 S10-IND-2')
        self.assertEqual(s.get('archive', 'ar-s10')['text'], '独立归档 S10-IND-3')
        self.assertIsNone(s.get('version_snapshot', 'vs-s10'))
        self.assert_no_mark(self.growth_payloads(s) + [self.events_payload(s)])

    def test_evidence_preview_does_not_expose_hidden_source(self):
        s = self.student()
        self._session_evidence(s)
        # 会话关联的讨论证据被隐藏后，统一的更正预览也不得回显已删原文。
        trash.move_to_trash(s, source_kind='session', source_id='sess-s10-1', title='虚构会话',
                            payload={'session': {'id': 'sess-s10-1'}, 'turns': [{'id': 'turn-s10-1'}]},
                            now=utcnow())
        r = self.call(s, 'POST', '/round2/evidence/corrections/preview',
                      json={'eventId': 'chat:turn-s10-1', 'outcome': 'correct', 'reason': 'misjudged',
                            'basis': '虚构依据', 'expectedVersion': 'v1'})
        self.assertNotIn(MARK, r.text, 'hidden evidence text leaked through correction preview')
        self.assertIn(r.status_code, (404, 422), r.text[:300])


if __name__ == '__main__':
    unittest.main()
