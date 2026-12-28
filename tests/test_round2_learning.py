"""第二轮 6A–9B：教师成果版本/草稿/差异审阅、归档检索/班级适配/组合导出、学习证据/更正、成长反馈/知识地图。

全部为虚构数据与本地存储，不联网、不调用模型。
"""
from __future__ import annotations

import asyncio
import io
import unittest
import zipfile

import httpx

from tests.round2_support import make_store, route_app, temp_root


class Base(unittest.TestCase):
    def setUp(self):
        self.root = temp_root(self)
        self._n = 0

    def store(self, role='teacher'):
        self._n += 1
        return make_store(self.root / f'acct-{self._n}', role=role, username=f'{role}-{self._n}')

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

    def v(self, store, project, kind, title, content, **extra):
        body = {'kind': kind, 'title': title, 'content': content, **extra}
        return self.ok(store, 'POST', f'/round2/outcomes/projects/{project}/versions', json=body)['version']

    def adopt(self, store, project, vid):
        return self.ok(store, 'POST', f'/round2/outcomes/projects/{project}/adopt', json={'versionId': vid})

    def draft(self, store, project, content, rev, **extra):
        return self.ok(store, 'PUT', f'/round2/outcomes/projects/{project}/draft',
                       json={'content': content, 'baseRevision': rev, **extra})


class VersionAdoptionTests(Base):
    def test_adoption_switches_only_its_kind_and_pairing_notice(self):
        s = self.store()
        v1 = self.v(s, 'p1', 'lesson', '函数教案', '第一版正文', adopt=True)
        self.assertTrue(v1['adopted'])
        self.assertEqual(v1['number'], 1)
        v2 = self.v(s, 'p1', 'lesson', '函数教案', '第二版正文')
        self.assertFalse(v2['adopted'])
        self.assertEqual(v2['number'], 2)
        ad = self.ok(s, 'GET', '/round2/outcomes/projects/p1/adoptions')
        self.assertEqual(ad['lesson']['id'], v1['id'])
        self.assertIsNone(ad['exercise'])
        self.assertIsNone(ad['notice'])
        # 配套练习依据第1版教案
        e1 = self.v(s, 'p1', 'exercise', '配套练习', '练习正文', basedOnVersionId=v1['id'], adopt=True)
        self.assertEqual(e1['basedOnLessonVersionId'], v1['id'])
        self.assertEqual(e1['basedOnLessonNumber'], 1)
        # 采用第二版教案：只切换教案，练习的采用状态不变，并提示配套练习仍依据旧版
        r = self.adopt(s, 'p1', v2['id'])
        self.assertEqual(r['previousAdoptedId'], v1['id'])
        self.assertEqual(r['adoptions']['lesson']['id'], v2['id'])
        self.assertEqual(r['adoptions']['exercise']['id'], e1['id'])
        self.assertIsNotNone(r['adoptions']['notice'])
        self.assertIn('第1版', r['adoptions']['notice']['message'])
        self.assertFalse(r['adoptions']['notice']['requiresModel'])
        vs = self.ok(s, 'GET', '/round2/outcomes/projects/p1/versions')['items']
        self.assertEqual({x['id']: x['adopted'] for x in vs}, {v1['id']: False, v2['id']: True, e1['id']: True})
        # 新的配套练习依据第2版并采用后，差异提示消失；不影响教案采用
        e2 = self.v(s, 'p1', 'exercise', '新配套练习', '练习二', basedOnVersionId=v2['id'], adopt=True)
        ad2 = self.ok(s, 'GET', '/round2/outcomes/projects/p1/adoptions')
        self.assertIsNone(ad2['notice'])
        self.assertEqual(ad2['exercise']['id'], e2['id'])
        self.assertEqual(ad2['lesson']['id'], v2['id'])
        self.assertEqual(self.ok(s, 'GET', '/round2/outcomes/projects/p1/versions')['items'][0]['id'], v1['id'])

    def test_generated_third_version_keeps_adopted_second(self):
        s = self.store()
        self.v(s, 'p2', 'lesson', '课题', '一', adopt=True)
        v2 = self.v(s, 'p2', 'lesson', '课题', '二', adopt=True)
        v3 = self.v(s, 'p2', 'lesson', '课题', '三')
        self.assertEqual(v3['number'], 3)
        ad = self.ok(s, 'GET', '/round2/outcomes/projects/p2/adoptions')
        self.assertEqual(ad['lesson']['id'], v2['id'])
        self.assertFalse(v3['adopted'])
        self.assertEqual(len(self.ok(s, 'GET', '/round2/outcomes/projects/p2/versions')['items']), 3)


class DraftTests(Base):
    def test_autosave_revision_guard_and_manual_confirm_is_idempotent(self):
        s = self.store()
        v1 = self.v(s, 'p1', 'lesson', '函数教案', '原版正文', adopt=True)
        self.assertEqual(self.ok(s, 'GET', '/round2/outcomes/projects/p1/draft')['exists'], False)
        d1 = self.draft(s, 'p1', '手改第一行\n原版正文', 0, autoSaved=True, baseVersionId=v1['id'])['draft']
        self.assertEqual(d1['revision'], 1)
        d2 = self.draft(s, 'p1', '手改第一行\n原版正文\n补充', 1)['draft']
        self.assertEqual(d2['revision'], 2)
        # 旧修订号保存被拒绝且不覆盖手改
        r = self.err(s, 'PUT', '/round2/outcomes/projects/p1/draft', 409,
                     json={'content': '过期的覆盖', 'baseRevision': 1})
        self.assertEqual(r['code'], 'draft_conflict')
        self.assertEqual(self.ok(s, 'GET', '/round2/outcomes/projects/p1/draft')['draft']['content'], '手改第一行\n原版正文\n补充')
        # 采用标记仍为原版
        self.assertEqual(self.ok(s, 'GET', '/round2/outcomes/projects/p1/adoptions')['lesson']['id'], v1['id'])
        # 手动确认才形成新版，不自动采用
        c = self.ok(s, 'POST', '/round2/outcomes/projects/p1/draft/confirm', json={})
        self.assertTrue(c['created'])
        self.assertEqual(c['version']['number'], 2)
        self.assertEqual(c['version']['source'], 'edit')
        self.assertEqual(c['version']['content'], '手改第一行\n原版正文\n补充')
        self.assertEqual(c['adoptions']['lesson']['id'], v1['id'])
        # 重复确认不产生第二份版本
        c2 = self.ok(s, 'POST', '/round2/outcomes/projects/p1/draft/confirm', json={})
        self.assertFalse(c2['created'])
        self.assertTrue(c2['alreadyConfirmed'])
        self.assertEqual(c2['version']['id'], c['version']['id'])
        vs = self.ok(s, 'GET', '/round2/outcomes/projects/p1/versions')['items']
        self.assertEqual(len(vs), 2)
        self.assertEqual(vs[0]['content'], '原版正文')
        # 切回原版（15 分钟时限由界面计时，不改版本）
        rev = self.ok(s, 'POST', '/round2/outcomes/projects/p1/draft/revert', json={'versionId': v1['id']})
        self.assertEqual(rev['draft']['content'], '原版正文')
        self.assertEqual(rev['baseVersion']['id'], v1['id'])

    def test_confirm_can_explicitly_adopt(self):
        s = self.store()
        v1 = self.v(s, 'p1', 'lesson', '课题', '一', adopt=True)
        self.draft(s, 'p1', '二', 0)
        c = self.ok(s, 'POST', '/round2/outcomes/projects/p1/draft/confirm', json={'adopt': True, 'title': '课题（改）'})
        self.assertEqual(self.ok(s, 'GET', '/round2/outcomes/projects/p1/adoptions')['lesson']['id'], c['version']['id'])
        self.assertNotEqual(c['version']['id'], v1['id'])


class ProposalTests(Base):
    def _draft3(self, s, pid='p1'):
        return self.draft(s, pid, '第一段\n第二段\n第三段', 0)['draft']

    def test_partial_accept_insert_delete_and_undo(self):
        s = self.store()
        self.v(s, 'p1', 'lesson', '课题', '原文', adopt=True)
        self._draft3(s)
        p = self.ok(s, 'POST', '/round2/outcomes/projects/p1/proposals', json={'baseRevision': 1, 'edits': [
            {'id': 'e1', 'op': 'replace', 'index': 0, 'find': '第一段', 'text': '第一段（改）'},
            {'id': 'e2', 'op': 'insert', 'index': 1, 'text': '插入段'},
            {'id': 'e3', 'op': 'delete', 'index': 2, 'find': '第三段'},
        ]})['proposal']
        self.assertEqual(p['status'], 'preview')
        self.assertEqual(p['mode'], 'whole')
        # 预览不改草稿
        self.assertEqual(self.ok(s, 'GET', '/round2/outcomes/projects/p1/draft')['draft']['content'], '第一段\n第二段\n第三段')
        # 部分接受：只改第一段并在第二段后插入，第三段保留
        r = self.ok(s, 'POST', f"/round2/outcomes/proposals/{p['id']}/apply", json={'accept': ['e1', 'e2'], 'ignore': ['e3']})
        self.assertTrue(r['applied'])
        self.assertEqual(r['appliedIds'], ['e1', 'e2'])
        self.assertEqual(r['ignoredIds'], ['e3'])
        self.assertEqual(r['draft']['content'], '第一段（改）\n第二段\n插入段\n第三段')
        self.assertEqual(r['draft']['revision'], 2)
        # 重复确认幂等：不再改草稿
        r2 = self.ok(s, 'POST', f"/round2/outcomes/proposals/{p['id']}/apply", json={'accept': 'all'})
        self.assertTrue(r2['alreadyApplied'])
        self.assertEqual(r2['draft']['content'], '第一段（改）\n第二段\n插入段\n第三段')
        self.assertEqual(r2['draft']['revision'], 2)
        # 整批撤销恢复应用前内容
        u = self.ok(s, 'POST', f"/round2/outcomes/proposals/{p['id']}/undo")
        self.assertTrue(u['undone'])
        self.assertEqual(u['draft']['content'], '第一段\n第二段\n第三段')
        self.assertEqual(u['draft']['revision'], 3)
        # 已采用的正式版本始终未变
        vs = self.ok(s, 'GET', '/round2/outcomes/projects/p1/versions')['items']
        self.assertEqual([v['content'] for v in vs], ['原文'])

    def test_hand_edit_during_review_never_overwritten(self):
        s = self.store()
        self.v(s, 'p1', 'lesson', '课题', '原文', adopt=True)
        self._draft3(s)
        p = self.ok(s, 'POST', '/round2/outcomes/projects/p1/proposals', json={'edits': [
            {'op': 'replace', 'index': 1, 'find': '第二段', 'text': 'AI 改第二段'}]})['proposal']
        # 审阅期间手改
        self.draft(s, 'p1', '第一段\n我手改的第二段\n第三段', 1)
        r = self.err(s, 'POST', f"/round2/outcomes/proposals/{p['id']}/apply", 409, json={'accept': 'all'})
        self.assertEqual(r['code'], 'proposal_conflict')
        self.assertEqual(self.ok(s, 'GET', '/round2/outcomes/projects/p1/draft')['draft']['content'], '第一段\n我手改的第二段\n第三段')
        self.assertEqual(self.ok(s, 'GET', f"/round2/outcomes/proposals/{p['id']}")['proposal']['status'], 'preview')
        # 忽略全部 → 422，不改草稿
        p2 = self.ok(s, 'POST', '/round2/outcomes/projects/p1/proposals', json={'edits': [
            {'op': 'replace', 'index': 0, 'find': '第一段', 'text': '改'}]})['proposal']
        self.err(s, 'POST', f"/round2/outcomes/proposals/{p2['id']}/apply", 422, json={'accept': 'all', 'ignore': ['e1']})
        self.assertEqual(self.ok(s, 'GET', '/round2/outcomes/projects/p1/draft')['draft']['content'], '第一段\n我手改的第二段\n第三段')

    def test_overlapping_proposals_and_undo_blocked_after_new_edit(self):
        s = self.store()
        self.v(s, 'p1', 'lesson', '课题', '原文', adopt=True)
        self._draft3(s)
        p1 = self.ok(s, 'POST', '/round2/outcomes/projects/p1/proposals', json={'edits': [
            {'op': 'replace', 'index': 0, 'find': '第一段', 'text': 'A 版本第一段'}]})['proposal']
        p2 = self.ok(s, 'POST', '/round2/outcomes/projects/p1/proposals', json={'edits': [
            {'op': 'replace', 'index': 0, 'find': '第一段', 'text': 'B 版本第一段'}]})['proposal']
        self.ok(s, 'POST', f"/round2/outcomes/proposals/{p1['id']}/apply", json={'accept': 'all'})
        # 重叠建议基于旧稿，应用时整批拒绝，不误改
        r = self.err(s, 'POST', f"/round2/outcomes/proposals/{p2['id']}/apply", 409, json={'accept': 'all'})
        self.assertEqual(r['code'], 'proposal_conflict')
        self.assertEqual(self.ok(s, 'GET', '/round2/outcomes/projects/p1/draft')['draft']['content'], 'A 版本第一段\n第二段\n第三段')
        # 应用后再手改，则不允许整批撤销（不丢手改）
        self.draft(s, 'p1', 'A 版本第一段\n第二段\n第三段\n我新加的', 2)
        r = self.err(s, 'POST', f"/round2/outcomes/proposals/{p1['id']}/undo", 409)
        self.assertEqual(self.ok(s, 'GET', '/round2/outcomes/projects/p1/draft')['draft']['content'], 'A 版本第一段\n第二段\n第三段\n我新加的')
        # 取消预览后不能应用
        p3 = self.ok(s, 'POST', '/round2/outcomes/projects/p1/proposals', json={'edits': [
            {'op': 'replace', 'index': 0, 'find': 'A 版本第一段', 'text': 'X'}]})['proposal']
        self.ok(s, 'POST', f"/round2/outcomes/proposals/{p3['id']}/cancel")
        self.err(s, 'POST', f"/round2/outcomes/proposals/{p3['id']}/apply", 409, json={'accept': 'all'})

    def test_anchor_mismatch_and_stale_revision(self):
        s = self.store()
        self._draft3(s)
        r = self.err(s, 'POST', '/round2/outcomes/projects/p1/proposals', 409, json={'edits': [
            {'op': 'replace', 'index': 1, 'find': '不存在的段落', 'text': 'X'}]})
        self.assertEqual(r['code'], 'anchor_mismatch')
        r = self.err(s, 'POST', '/round2/outcomes/projects/p1/proposals', 409, json={'baseRevision': 0, 'edits': [
            {'op': 'replace', 'index': 0, 'find': '第一段', 'text': 'X'}]})
        self.assertEqual(r['code'], 'proposal_stale')
        self.err(s, 'POST', '/round2/outcomes/projects/p1/proposals', 422, json={'edits': []})


class AdaptationTests(Base):
    def test_only_one_class_adapted_and_conflict_protected_sync(self):
        s = self.store()
        common = '共同例题\n通用讲解\n课堂小结'
        v1 = self.v(s, 'p1', 'lesson', '通用教案', common, adopt=True)
        k3 = self.ok(s, 'POST', '/round2/teaching/classes', json={'name': '三班', 'grade': '七年级', 'schoolYear': '2026', 'background': '三班独立背景：仅基础例题'})['class']
        k4 = self.ok(s, 'POST', '/round2/teaching/classes', json={'name': '四班', 'grade': '八年级', 'schoolYear': '2026', 'background': '四班独立背景：小组实验'})['class']
        k5 = self.ok(s, 'POST', '/round2/teaching/classes', json={'name': '五班', 'grade': '九年级', 'schoolYear': '2026', 'background': '五班独立背景：精简小结'})['class']
        c3, c4, c5 = k3['id'], k4['id'], k5['id']
        self.assertEqual(len({c3, c4, c5}), 3)
        a3 = self.ok(s, 'POST', '/round2/library/adaptations', json={'sourceVersionId': v1['id'], 'classId': c3,
                                                                    'content': common})['version']
        a4 = self.ok(s, 'POST', '/round2/library/adaptations', json={'sourceVersionId': v1['id'], 'classId': c4,
                                                                    'content': '共同例题\n四班改写例题\n课堂小结\n四班独立拓展'})['version']
        a5 = self.ok(s, 'POST', '/round2/library/adaptations', json={'sourceVersionId': v1['id'], 'classId': c5,
                                                                    'content': '共同例题\n通用讲解'})['version']
        self.assertEqual((a3['classId'], a3['number'], a3['adaptedFrom']), (c3, 1, v1['id']))
        self.assertFalse(a3['adopted'])
        classes = sorted(v['classId'] for v in self.ok(s, 'GET', '/round2/outcomes/projects/p1/versions')['items'] if v['classId'])
        self.assertEqual(classes, sorted([c3, c4, c5]))
        # 三班独立采用不改变通用版、四班、五班的采用状态或正文。
        self.adopt(s, 'p1', a3['id'])
        adoptions = self.ok(s, 'GET', '/round2/outcomes/projects/p1/adoptions')
        self.assertEqual(adoptions['lesson']['id'], v1['id'])
        groups = {g['classId']: g for g in self.ok(s, 'GET', '/round2/library/adoptions')['items'][0]['classes']}
        self.assertEqual(groups[c3]['lesson']['id'], a3['id'])
        self.assertEqual(set(groups), {c3})
        vs = {v['id']: v for v in self.ok(s, 'GET', '/round2/outcomes/projects/p1/versions')['items']}
        self.assertTrue(vs[v1['id']]['adopted'] and vs[a3['id']]['adopted'])
        self.assertFalse(vs[a4['id']]['adopted'] or vs[a5['id']]['adopted'])
        # 通用新版只新增候选，不改采用；影响按三/四/五班及段落定位。
        v2 = self.v(s, 'p1', 'lesson', '通用教案', '共同例题（新）\n通用讲解（新）\n课堂小结（新）')
        imp = self.ok(s, 'GET', f"/round2/library/adaptations/impact?sourceVersionId={v2['id']}")
        by_class = {t['classId']: t for t in imp['targets']}
        self.assertEqual(set(by_class), {c3, c4, c5})
        self.assertEqual(by_class[c3]['conflicts'], 0)
        self.assertEqual([i['canBatch'] for i in by_class[c3]['items']], [True, True, True])
        self.assertEqual(by_class[c4]['conflicts'], 1)
        self.assertEqual(by_class[c4]['items'][1]['reason'], 'both_modified')
        self.assertNotIn(3, [it['index'] for it in by_class[c4]['items']])
        self.assertEqual(by_class[c5]['conflicts'], 1)
        self.assertTrue(by_class[c5]['items'][2]['localDeleted'])
        self.assertFalse(by_class[c5]['items'][2]['canBatch'])
        self.assertEqual(imp['conflictCount'], 2)
        # 部分同步只写三班选中段的工作稿；正式采用版本、通用版与其他班工作稿/正文不变。
        d3 = by_class[c3]['draftId']
        a3_draft_before = self.ok(s, 'GET', f'/round2/library/adaptations/drafts/{d3}')['draft']
        sync = self.ok(s, 'POST', '/round2/library/adaptations/sync', json={'sourceVersionId': v2['id'], 'targets': [
            {'adaptationVersionId': a3['id'], 'baseRevision': a3_draft_before['revision'], 'accept': [0]}]})
        self.assertEqual(sync['updated'][0]['applied'], [0])
        self.assertEqual(sync['updated'][0]['pending'], [1, 2])
        self.assertFalse(sync['updated'][0]['complete'])
        self.assertFalse(sync['adoptedVersionsChanged'])
        self.assertFalse(sync['requiresModel'])
        self.assertEqual(sync['updated'][0]['draft']['content'], '共同例题（新）\n通用讲解\n课堂小结')
        self.assertEqual(sync['updated'][0]['draft']['baseSourceVersionId'], v1['id'])
        vs = {v['id']: v for v in self.ok(s, 'GET', '/round2/outcomes/projects/p1/versions')['items']}
        self.assertEqual(vs[a3['id']]['content'], common)
        self.assertTrue(vs[a3['id']]['adopted'])
        self.assertEqual(vs[a4['id']]['content'], '共同例题\n四班改写例题\n课堂小结\n四班独立拓展')
        self.assertEqual(vs[v1['id']]['content'], common)
        self.assertEqual(self.ok(s, 'GET', f'/round2/library/adaptations/drafts/{d3}')['draft']['revision'], a3_draft_before['revision'] + 1)
        # 相同结果重复确认：不再写入、不涨修订、不覆盖撤销快照。
        again = self.ok(s, 'POST', '/round2/library/adaptations/sync', json={'sourceVersionId': v2['id'], 'targets': [
            {'adaptationVersionId': a3['id'], 'accept': [0]}]})
        self.assertEqual(again['updated'][0]['applied'], [])
        self.assertEqual(again['updated'][0]['draft']['revision'], a3_draft_before['revision'] + 1)
        self.assertTrue(again['updated'][0]['draft']['undoAvailable'])
        # 撤销恢复同步前工作稿/底稿；采用版本、通用版不变。
        undone = self.ok(s, 'POST', f'/round2/library/adaptations/drafts/{d3}/undo')
        self.assertTrue(undone['undone'])
        self.assertEqual(undone['draft']['content'], common)
        self.assertEqual(undone['draft']['baseSourceVersionId'], v1['id'])
        self.assertEqual(undone['draft']['revision'], a3_draft_before['revision'] + 2)
        self.assertFalse(undone['draft']['undoAvailable'])
        # 预览后手改：旧修订同步整条拒绝、不覆盖手改；手改后不可撤销旧同步。
        hand = self.ok(s, 'PUT', f'/round2/library/adaptations/drafts/{d3}', json={'content': '共同例题（新）\n三班老师手改', 'baseRevision': a3_draft_before['revision'] + 2})['draft']
        stale = self.err(s, 'POST', '/round2/library/adaptations/sync', 409, json={'sourceVersionId': v2['id'], 'targets': [
            {'adaptationVersionId': a3['id'], 'baseRevision': a3_draft_before['revision'] + 2, 'accept': [0]}]})
        self.assertEqual(stale['code'], 'adaptation_conflict')
        self.assertEqual(self.ok(s, 'GET', f'/round2/library/adaptations/drafts/{d3}')['draft']['content'], '共同例题（新）\n三班老师手改')
        self.err(s, 'POST', f'/round2/library/adaptations/drafts/{d3}/undo', 409)
        # 冲突/有手改段落不能用 all 覆盖；显式逐项确认只处理这一项；后续再批量安全项。
        target4 = by_class[c4]
        blocked = self.err(s, 'POST', '/round2/library/adaptations/sync', 409, json={'sourceVersionId': v2['id'], 'targets': [
            {'adaptationVersionId': a4['id'], 'accept': [1]}]})
        self.assertEqual(blocked['code'], 'adaptation_conflict')
        self.assertEqual(self.ok(s, 'GET', f"/round2/library/adaptations/drafts/{target4['draftId']}")['draft']['content'], '共同例题\n四班改写例题\n课堂小结\n四班独立拓展')
        self.err(s, 'POST', '/round2/library/adaptations/sync', 409, json={'sourceVersionId': v2['id'], 'targets': [
            {'adaptationVersionId': a4['id'], 'accept': 'all-with-conflicts', 'confirmConflicts': True}]})
        one = self.ok(s, 'POST', '/round2/library/adaptations/sync', json={'sourceVersionId': v2['id'], 'targets': [
            {'adaptationVersionId': a4['id'], 'accept': [1], 'confirmConflicts': True}]})
        self.assertEqual(one['updated'][0]['applied'], [1])
        self.assertEqual(one['updated'][0]['pending'], [0, 2])
        self.assertIn('四班独立拓展', one['updated'][0]['draft']['content'])
        self.assertTrue(one['updated'][0]['draft']['undoAvailable'])
        rest = self.ok(s, 'POST', '/round2/library/adaptations/sync', json={'sourceVersionId': v2['id'], 'targets': [
            {'adaptationVersionId': a4['id'], 'accept': 'all'}]})
        self.assertEqual(rest['updated'][0]['applied'], [0, 2])
        self.assertTrue(rest['updated'][0]['complete'])
        self.assertEqual(rest['updated'][0]['draft']['content'], '共同例题（新）\n通用讲解（新）\n课堂小结（新）\n四班独立拓展')
        # 五班本地删除不进批量；all 不改它。
        safe5 = self.ok(s, 'POST', '/round2/library/adaptations/sync', json={'sourceVersionId': v2['id'], 'targets': [
            {'adaptationVersionId': a5['id'], 'accept': 'all'}]})
        self.assertEqual(safe5['updated'][0]['applied'], [0, 1])
        self.assertIn(2, safe5['updated'][0]['pending'])
        self.assertEqual(safe5['updated'][0]['draft']['content'], '共同例题（新）\n通用讲解（新）')
        self.assertFalse(safe5['updated'][0]['complete'])
        self.assertEqual(self.ok(s, 'GET', f"/round2/library/adaptations/drafts/{target4['draftId']}")['draft']['content'],
                         '共同例题（新）\n通用讲解（新）\n课堂小结（新）\n四班独立拓展')
        # 手动确认才生成新的适配候选版本；重复确认幂等；不自动采用。
        confirmed = self.ok(s, 'POST', f'/round2/library/adaptations/drafts/{d3}/confirm', json={})
        self.assertTrue(confirmed['created'])
        self.assertFalse(confirmed['version']['adopted'])
        self.assertEqual(confirmed['version']['classId'], c3)
        self.assertEqual(confirmed['version']['content'], '共同例题（新）\n三班老师手改')
        self.assertEqual(confirmed['version']['adaptedFrom'], v1['id'])
        self.assertEqual(confirmed['version']['number'], a3['number'] + 1)
        again_confirm = self.ok(s, 'POST', f'/round2/library/adaptations/drafts/{d3}/confirm', json={})
        self.assertFalse(again_confirm['created'])
        self.assertEqual(again_confirm['version']['id'], confirmed['version']['id'])
        latest = {v['id']: v for v in self.ok(s, 'GET', '/round2/outcomes/projects/p1/versions')['items']}
        self.assertEqual(latest[a3['id']]['content'], common)
        self.assertTrue(latest[a3['id']]['adopted'])
        self.assertFalse(latest[confirmed['version']['id']]['adopted'])


class LibraryTests(Base):
    def test_archive_snapshot_search_and_stale_favorite(self):
        s = self.store()
        # 生成/采用不会自动入库：没有显式收藏或归档时资源库为空。
        self.assertEqual(self.ok(s, 'GET', '/round2/library/items')['total'], 0)
        v1 = self.v(s, 'p1', 'lesson', '函数教案', '一次函数教案正文 关键词甲乙', subject='数学', adopt=True)
        v2 = self.v(s, 'p1', 'exercise', '配套练习', '练习里的关键词甲乙', subject='数学', adopt=True)
        self.assertEqual(self.ok(s, 'GET', '/round2/library/items')['total'], 0)
        a = self.ok(s, 'POST', '/round2/library/items', json={'versionId': v1['id'], 'archive': True, 'favorite': True,
                                                              'tags': ['重点', '易错']})['item']
        self.assertEqual(a['state'], 'archived')
        self.assertIn('关键词甲乙', a['content'])
        # 同源版本再次收录不重复
        again = self.ok(s, 'POST', '/round2/library/items', json={'versionId': v1['id'], 'archive': True})
        self.assertTrue(again['deduped'])
        f = self.ok(s, 'POST', '/round2/library/items', json={'versionId': v2['id'], 'favorite': True})['item']
        self.assertEqual(f['state'], 'favorite')
        self.assertEqual(f['content'], '')
        items = self.ok(s, 'GET', '/round2/library/items')['items']
        self.assertEqual(len(items), 2)
        # 检索：归档命中正文，仅收藏不因残留索引恢复正文
        hit = self.ok(s, 'GET', '/round2/library/items?query=关键词甲乙')['items']
        self.assertEqual([i['id'] for i in hit], [a['id']])
        self.assertEqual(len(self.ok(s, 'GET', '/round2/library/items?tag=重点')['items']), 1)
        self.assertEqual(len(self.ok(s, 'GET', '/round2/library/items?subject=数学')['items']), 2)
        # 取消归档项的收藏标记只移除快捷入口，不影响归档正文；归档原文只读。
        unfav = self.ok(s, 'PATCH', f"/round2/library/items/{a['id']}", json={'favorite': False})['item']
        self.assertFalse(unfav['favorite'])
        self.assertEqual(unfav['state'], 'archived')
        self.assertIn('关键词甲乙', unfav['content'])
        self.err(s, 'PUT', f"/round2/library/items/{a['id']}/content", 409, json={'content': '试图改归档原文'})
        self.assertEqual(self.ok(s, 'GET', '/round2/library/items?tag=重点')['items'][0]['content'], unfav['content'])
        # 取消仅收藏入口：原成果/原版本仍在；收藏记录与索引清理。
        removed = self.ok(s, 'PATCH', f"/round2/library/items/{f['id']}", json={'favorite': False})
        self.assertTrue(removed['removedFavorite'])
        self.assertIsNone(removed['item'])
        self.assertEqual(self.ok(s, 'GET', '/round2/outcomes/projects/p1/versions')['total'], 2)
        self.assertEqual(self.ok(s, 'GET', '/round2/library/items')['total'], 1)
        # 重新收藏第 2 版，随后删除原课题：归档保留正文/标签与检索；收藏入口和残留索引被清理。
        f2 = self.ok(s, 'POST', '/round2/library/items', json={'versionId': v2['id'], 'favorite': True})['item']
        deleted = self.ok(s, 'DELETE', '/round2/outcomes/projects/p1')
        self.assertEqual(deleted['removedFavorites'], 1)
        self.assertEqual(deleted['preservedArchives'], 1)
        listed = self.ok(s, 'GET', '/round2/library/items')['items']
        self.assertEqual([i['id'] for i in listed], [a['id']])
        self.assertEqual(listed[0]['state'], 'archived')
        self.assertIn('关键词甲乙', listed[0]['content'])
        self.assertNotIn(f2['id'], str(self.ok(s, 'GET', '/round2/library/items')))
        self.assertEqual(self.ok(s, 'GET', '/round2/library/items?query=练习里的关键词甲乙')['total'], 0)
        self.err(s, 'POST', f"/round2/library/items/{f2['id']}/reuse", 404)
        self.assertEqual(self.ok(s, 'GET', '/round2/outcomes/projects/p1/versions')['total'], 0)
        hit = self.ok(s, 'GET', '/round2/library/items?query=关键词甲乙')['items']
        self.assertEqual([i['id'] for i in hit], [a['id']])
        # 标签可改，删除
        upd = self.ok(s, 'PATCH', f"/round2/library/items/{a['id']}", json={'tags': ['重点']})['item']
        self.assertEqual(upd['tags'], ['重点'])
        self.assertTrue(self.ok(s, 'DELETE', f"/round2/library/items/{a['id']}")['deleted'])
        self.assertEqual(self.ok(s, 'GET', '/round2/library/items')['total'], 0)

    def test_reuse_copy_is_independent_and_never_inherits_context(self):
        s = self.store()
        v1 = self.v(s, 'p1', 'lesson', '函数教案', '原名教案正文', subject='数学', adopt=True)
        a = self.ok(s, 'POST', '/round2/library/items', json={'versionId': v1['id'], 'archive': True})['item']
        copy = self.ok(s, 'POST', f"/round2/library/items/{a['id']}/reuse")
        c = copy['item']
        self.assertNotEqual(c['id'], a['id'])
        self.assertIn('复用', c['title'])
        self.assertEqual(c['reusedFrom'], a['id'])
        self.assertFalse(copy['inheritsClassContext'])
        self.assertFalse(copy['adoptionCopied'])
        self.assertEqual(c['sourceVersionId'], '')
        self.assertEqual(c['content'], '原名教案正文')
        self.assertEqual(copy['version']['content'], '原名教案正文')
        self.assertEqual(copy['version']['source'], 'reuse')
        self.assertFalse(copy['version']['adopted'])
        self.assertEqual(copy['version']['classId'], '')
        self.assertEqual(copy['project']['id'], copy['version']['projectId'])
        self.assertEqual(copy['project']['classId'], '')
        self.assertNotEqual(copy['project']['id'], 'p1')
        self.assertEqual(copy['project']['background'], '')
        self.assertFalse(copy['inheritsClassContext'] or copy['adoptionCopied'] or copy['backgroundCopied'])
        copies = self.ok(s, 'GET', '/round2/outcomes/projects/' + copy['project']['id'] + '/versions')['items']
        self.assertEqual([v['id'] for v in copies], [copy['version']['id']])
        self.assertEqual(self.ok(s, 'GET', '/round2/library/items')['total'], 2)
        edited = self.ok(s, 'PUT', f"/round2/library/items/{c['id']}/content", json={'content': '复用副本改过的正文'})['item']
        self.assertEqual(edited['content'], '复用副本改过的正文')
        items = {i['id']: i for i in self.ok(s, 'GET', '/round2/library/items')['items']}
        self.assertEqual(items[a['id']]['content'], '原名教案正文')
        self.assertEqual(self.ok(s, 'GET', '/round2/outcomes/projects/' + copy['project']['id'] + '/versions')['items'][0]['content'], '原名教案正文')
        # 仅收藏项不可复用
        v2 = self.v(s, 'p1', 'exercise', '练习', '练习正文')
        f = self.ok(s, 'POST', '/round2/library/items', json={'versionId': v2['id'], 'favorite': True})['item']
        self.err(s, 'POST', f"/round2/library/items/{f['id']}/reuse", 409)

    def test_teacher_isolation_and_grade_filter_for_library(self):
        first = self.store()
        second = self.store()
        v = self.v(first, 'p1', 'lesson', '函数教案', '仅第一位教师的虚构关键词', subject='数学', grade='八年级', adopt=True)
        a = self.ok(first, 'POST', '/round2/library/items', json={'versionId': v['id'], 'archive': True, 'favorite': True,
                                                                  'tags': ['函数']})['item']
        self.assertEqual(self.ok(first, 'GET', '/round2/library/items?grade=八年级&tag=函数')['total'], 1)
        self.assertEqual(self.ok(first, 'GET', '/round2/library/items?grade=七年级')['total'], 0)
        other = self.ok(second, 'GET', '/round2/library/items')
        self.assertEqual(other['total'], 0)
        self.assertNotIn('虚构关键词', str(other))
        self.err(second, 'POST', f"/round2/library/items/{a['id']}/reuse", 404)
        self.err(second, 'GET', f"/round2/library/adaptations/impact?sourceVersionId={v['id']}", 404)


class ExportTests(Base):
    def test_class_pairing_notice_and_clean_markdown_docx(self):
        s = self.store()
        l1 = self.v(s, 'p1', 'lesson', '函数教案', '教案一正文：一次函数\n第二行', adopt=True)
        e1 = self.v(s, 'p1', 'exercise', '配套练习', '练习一正文：求解析式', basedOnVersionId=l1['id'], adopt=True)
        self.v(s, 'p2', 'lesson', '其他课题', '其他课题不应出现的内容', adopt=True)
        l2 = self.v(s, 'p1', 'lesson', '函数教案', '教案二正文：正比例函数')
        self.adopt(s, 'p1', l2['id'])
        body = {'title': '期中复习组合', 'versionIds': [l2['id'], e1['id']]}
        prev = self.ok(s, 'POST', '/round2/library/exports/preview', json=body)
        self.assertFalse(prev['writes'])
        pr = prev['preview']
        self.assertEqual(len(pr['items']), 2)
        self.assertEqual(pr['items'][0]['versionId'], l2['id'])
        self.assertEqual([i['adoptionScope'] for i in pr['items']], ['general', 'general'])
        self.assertEqual(pr['fallbackCount'], 0)
        self.assertEqual(len(pr['notices']), 1)
        self.assertEqual(pr['notices'][0]['kind'], 'paired')
        self.assertIn('教案二正文：正比例函数', pr['markdown'])
        self.assertNotIn('教案一正文：一次函数', pr['markdown'])
        self.assertIn('练习一正文：求解析式', pr['markdown'])
        self.assertNotIn('其他课题不应出现的内容', pr['markdown'])
        self.assertNotIn('仍基于更早', pr['markdown'])
        self.assertNotIn('提示', pr['markdown'])
        ex = self.ok(s, 'POST', '/round2/library/exports', json=body)['export']
        self.assertEqual(len(ex['notices']), 1)
        self.assertEqual(len(ex['items']), 2)
        # Markdown 下载：只有所选内容
        md = self.call(s, 'GET', f"/round2/library/exports/{ex['id']}/download?format=md")
        self.assertEqual(md.status_code, 200)
        text = md.content.decode('utf-8')
        self.assertIn('教案二正文：正比例函数', text)
        self.assertIn('练习一正文：求解析式', text)
        self.assertNotIn('其他课题不应出现的内容', text)
        self.assertNotIn('基于更早', text)
        self.assertNotIn('教案一正文', text)
        # Word 下载：合法 zip，正文只含所选内容
        docx = self.call(s, 'GET', f"/round2/library/exports/{ex['id']}/download?format=docx")
        self.assertEqual(docx.status_code, 200)
        with zipfile.ZipFile(io.BytesIO(docx.content)) as z:
            self.assertIn('word/document.xml', z.namelist())
            xml = z.read('word/document.xml').decode('utf-8')
        self.assertIn('教案二正文：正比例函数', xml)
        self.assertIn('练习一正文：求解析式', xml)
        self.assertNotIn('其他课题不应出现的内容', xml)
        self.assertNotIn('基于更早', xml)
        self.assertNotIn('提示', xml)
        # 主动更新导出选择：只改导出，不改采用清单；非法版本不破坏原导出
        self.adopt(s, 'p1', l1['id'])  # 教师显式重新采用第1版，与导出无关
        upd = self.ok(s, 'POST', f"/round2/library/exports/{ex['id']}/items", json={'versionIds': [l1['id'], e1['id']]})
        self.assertFalse(upd['adoptionsChanged'])
        self.assertEqual([i['versionId'] for i in upd['export']['items']], [l1['id'], e1['id']])
        self.assertEqual(upd['export']['notices'], [])
        self.assertIn('教案一正文：一次函数', upd['markdown'])
        self.assertEqual(self.ok(s, 'GET', '/round2/outcomes/projects/p1/adoptions')['lesson']['id'], l1['id'])
        # 已被替换、不再采用的旧版本不能加入导出：409 且原导出保持
        self.err(s, 'POST', f"/round2/library/exports/{ex['id']}/items", 409, json={'versionIds': [l2['id']]})
        after = self.ok(s, 'GET', f"/round2/library/exports/{ex['id']}")['export']
        self.assertEqual([i['versionId'] for i in after['items']], [l1['id'], e1['id']])
        # 删除导出不影响采用
        self.ok(s, 'DELETE', f"/round2/library/exports/{ex['id']}")
        self.err(s, 'GET', f"/round2/library/exports/{ex['id']}", 404)
        self.assertEqual(len(self.ok(s, 'GET', '/round2/library/adoptions')['items']), 2)

    def test_export_rejects_unadopted_and_class_specific_pick(self):
        s = self.store()
        l1 = self.v(s, 'p1', 'lesson', '通用教案', '通用正文', adopt=True)
        draft = self.v(s, 'p1', 'lesson', '草稿版本', '未采用正文')
        e1 = self.v(s, 'p1', 'exercise', '配套练习', '配套正文', basedOnVersionId=l1['id'], adopt=True)
        self.err(s, 'POST', '/round2/library/exports', 409, json={'title': 'x', 'versionIds': [draft['id']]})
        k3 = self.ok(s, 'POST', '/round2/teaching/classes', json={'name': '实验班', 'grade': '七年级', 'schoolYear': '2026', 'background': '三班仅自己的背景'})['class']
        k4 = self.ok(s, 'POST', '/round2/teaching/classes', json={'name': '实验班', 'grade': '八年级', 'schoolYear': '2026', 'background': '四班仅自己的背景'})['class']
        c3, c4 = k3['id'], k4['id']
        self.assertNotEqual(c3, c4)
        self.assertEqual((k3['name'], k4['name']), ('实验班', '实验班'))
        # 仅按真实档案ID查找；同名不同年级或手填班名不能创建适配稿。
        self.err(s, 'POST', '/round2/library/adaptations', 404, json={'sourceVersionId': l1['id'], 'classId': '实验班', 'content': '手填班名'})
        self.err(s, 'POST', '/round2/library/adaptations', 404, json={'sourceVersionId': l1['id'], 'classId': '不存在的班级ID', 'content': '虚构ID'})
        # 班级适配稿：三班优先自己的适配稿
        a3 = self.ok(s, 'POST', '/round2/library/adaptations', json={'sourceVersionId': l1['id'], 'classId': c3,
                                                                    'content': '三班适配正文'})['version']
        self.adopt(s, 'p1', a3['id'])
        p = self.ok(s, 'POST', '/round2/library/exports/preview', json={'title': '三班复习', 'classId': c3,
                                                                        'versionIds': [a3['id']]})['preview']
        self.assertEqual(p['items'][0]['versionId'], a3['id'])
        self.assertEqual(p['items'][0]['adoptionScope'], 'class')
        self.assertEqual(p['fallbackCount'], 0)
        self.assertIn('三班适配正文', p['markdown'])
        self.assertNotIn('通用正文', p['markdown'])
        # 明确逐项勾选：只选教案时，已采用的通用练习不被自动打包。
        only_lesson = self.ok(s, 'GET', '/round2/library/adoptions')['items'][0]
        self.assertEqual(only_lesson['lesson']['id'], l1['id'])
        picked = self.ok(s, 'POST', '/round2/library/exports/preview', json={
            'title': '只导出勾选教案', 'classId': c3, 'versionIds': [a3['id']]})['preview']
        self.assertEqual([i['versionId'] for i in picked['items']], [a3['id']])
        self.assertNotIn('配套正文', picked['markdown'])
        # 四班没有本班已采用版：只有教师明确勾选通用版才回落，并明确标注 generalFallback。
        self.assertEqual(self.ok(s, 'GET', '/round2/outcomes/projects/p1/adoptions')['lesson']['id'], l1['id'])
        other = self.ok(s, 'POST', '/round2/library/exports/preview', json={
            'title': '四班复习', 'classId': c4, 'versionIds': [l1['id']]})['preview']
        self.assertEqual(other['items'][0]['versionId'], l1['id'])
        self.assertEqual(other['items'][0]['adoptionScope'], 'generalFallback')
        self.assertEqual(other['fallbackCount'], 1)
        self.assertEqual(other['fallbacks'][0]['versionId'], l1['id'])
        self.assertIn('明确回落', other['items'][0]['adoptionScopeLabel'])
        self.assertIn('通用正文', other['markdown'])
        self.assertNotIn('三班适配正文', other['markdown'])
        # 四班明确勾选通用练习也标为回落；三班没有本班练习同样标为回落，不拿其他班顶替。
        fb_ex = self.ok(s, 'POST', '/round2/library/exports/preview', json={
            'title': '四班练习', 'classId': c4, 'versionIds': [e1['id']]})['preview']
        self.assertEqual((fb_ex['items'][0]['adoptionScope'], fb_ex['fallbackCount']), ('generalFallback', 1))
        self.assertNotIn('回落', fb_ex['markdown'])
        self.err(s, 'POST', '/round2/library/exports', 409, json={
            'title': '串班导出', 'classId': c4, 'versionIds': [a3['id']]})
        self.err(s, 'POST', '/round2/library/exports', 409, json={
            'title': '通用范围不能含三班稿', 'versionIds': [a3['id']]})
        # 预览后教师重新采用了三班的另一版：旧选择创建时 409，不自动替换成新版。
        a3b = self.ok(s, 'POST', '/round2/library/adaptations', json={'sourceVersionId': l1['id'], 'classId': c3,
                                                                      'content': '三班第二适配候选'})['version']
        before_exports = self.ok(s, 'GET', '/round2/library/exports')['total']
        self.adopt(s, 'p1', a3b['id'])
        stale = self.err(s, 'POST', '/round2/library/exports', 409, json={
            'title': '旧预览选中旧版', 'classId': c3, 'versionIds': [a3['id']]})
        self.assertEqual(stale['code'], 'export_selection_stale')
        self.assertEqual(self.ok(s, 'GET', '/round2/library/exports')['total'], before_exports)


class EvidenceCorrectionTests(Base):
    def ev(self, s, key, **kw):
        body = {'sourceKey': key, 'source': 'practice', **kw}
        return self.ok(s, 'POST', '/round2/evidence/events', json=body)

    def test_dedupe_by_sourcekey_and_fingerprint_and_kind_classification(self):
        s = self.store('student')
        a = self.ev(s, 'practice-1-q1', refId='practice-1', questionNo=1, subject='数学', topic='一次函数',
                    outcome='correct', question='求解析式', answer='y=2x')
        self.assertFalse(a['deduped'])
        self.assertTrue(a['counted'])
        self.assertEqual(a['evidenceKind'], 'answer')
        same = self.ev(s, 'practice-1-q1', refId='practice-1', questionNo=1, subject='数学', topic='一次函数', outcome='wrong')
        self.assertTrue(same['deduped'])
        self.assertFalse(same['counted'])
        # 重复回调：不同 sourceKey 但同一作答指纹只计一次
        dup = self.ev(s, 'practice-1-q1-retry', refId='practice-1', questionNo=1, subject='数学', topic='一次函数', outcome='correct')
        self.assertTrue(dup['deduped'])
        self.assertEqual(dup['event']['id'], 'practice-1-q1')
        # 自评、浏览、未归因旧记录
        sr = self.ev(s, 'self-1', source='chat', subject='数学', topic='一次函数', outcome='correct', selfReport=True)
        self.assertEqual(sr['evidenceKind'], 'self_report')
        self.assertFalse(sr['counted'])
        rd = self.ev(s, 'read-1', source='chat', subject='数学', topic='二次函数', outcome='read')
        self.assertEqual(rd['evidenceKind'], 'view')
        self.assertFalse(rd['counted'])
        legacy = self.ev(s, 'legacy-1', source='legacy', subject='数学', topic='一次函数', outcome='correct')
        self.assertFalse(legacy['event']['attributed'])
        self.assertFalse(legacy['counted'])
        unt = self.ev(s, 'chat-9', source='chat', subject='数学', outcome='correct')
        self.assertFalse(unt['event']['attributed'])
        self.assertFalse(unt['counted'])
        # 讨论归为 discussion
        d = self.ev(s, 'chat-disc-1', source='chat', subject='物理', topic='力与运动', outcome='discussed')
        self.assertEqual(d['evidenceKind'], 'discussion')
        self.assertFalse(d['counted'])
        lst = self.ok(s, 'GET', '/round2/evidence/events')
        self.assertEqual(lst['total'], 6)
        self.assertEqual(len(self.ok(s, 'GET', '/round2/evidence/events?includeUnattributed=0')['items']), 4)
        sm = self.ok(s, 'GET', '/round2/evidence/summary')
        self.assertEqual(sm['kinds'], {'answer': 3, 'discussion': 1, 'self_report': 1, 'view': 1})
        self.assertEqual(sm['attributed'], 4)

    def test_correction_preview_only_then_confirm_and_reject(self):
        s = self.store('student')
        self.ev(s, 'p-q1', refId='p', questionNo=1, subject='数学', topic='二次函数', outcome='correct', question='配方', answer='x=1')
        self.ev(s, 'p-q2', refId='p', questionNo=2, subject='数学', topic='一次函数', outcome='wrong', question='斜率', answer='2')
        self.ev(s, 'self-1', source='chat', subject='数学', topic='二次函数', outcome='correct', selfReport=True)
        # 非作答证据不可更正
        self.err(s, 'POST', '/round2/evidence/corrections/preview', 422,
                 json={'eventId': 'self-1', 'correctOutcome': 'wrong'})
        before = {e['id']: e for e in self.ok(s, 'GET', '/round2/evidence/events')['items']}
        p = self.ok(s, 'POST', '/round2/evidence/corrections/preview',
                    json={'eventId': 'p-q1', 'correctOutcome': 'wrong', 'reason': 'misjudged'})
        self.assertFalse(p['writes'])
        pv = p['preview']
        self.assertEqual(pv['evidence']['from'], 'correct')
        self.assertEqual(pv['evidence']['to'], 'wrong')
        self.assertEqual(pv['topic']['before']['correct'], 1)
        self.assertEqual(pv['topic']['after']['wrong'], 1)
        self.assertEqual(pv['topic']['after']['correct'], 0)
        self.assertEqual(pv['reviewQueue'][0]['stateBefore'], 'practicing')
        self.assertEqual(pv['reviewQueue'][0]['stateAfter'], 'needs_review')
        self.assertTrue(pv['reviewQueue'][0]['changed'])
        self.assertTrue(pv['history']['otherEventsUnchanged'])
        self.assertEqual(pv['modelRequests'], 0)
        # 预览后未写任何数据
        after_preview = {e['id']: e for e in self.ok(s, 'GET', '/round2/evidence/events')['items']}
        self.assertEqual(after_preview['p-q1']['outcome'], 'correct')
        self.assertFalse(after_preview['p-q1']['corrected'])
        # 确认更正：只改该题，其余证据/自评不变
        c = self.ok(s, 'POST', '/round2/evidence/corrections/confirm',
                    json={'eventId': 'p-q1', 'correctOutcome': 'wrong', 'reason': 'misjudged', 'note': '老师批改有误',
                          'version': p['version'], 'requestId': 'req-scaffold-0001'})
        self.assertFalse(c['alreadyConfirmed'])
        self.assertTrue(c['written'])
        self.assertEqual(c['event']['outcome'], 'wrong')
        self.assertTrue(c['event']['corrected'])
        self.assertEqual(c['event']['originalOutcome'], 'correct')
        self.assertEqual(c['effect']['topic']['after']['wrong'], 1)
        after = {e['id']: e for e in self.ok(s, 'GET', '/round2/evidence/events')['items']}
        self.assertEqual(after['p-q2'], before['p-q2'])
        self.assertEqual(after['self-1'], before['self-1'])
        self.assertEqual(after['p-q1']['question'], '配方')
        # 重复确认无副作用
        c2 = self.ok(s, 'POST', '/round2/evidence/corrections/confirm',
                     json={'eventId': 'p-q1', 'correctOutcome': 'wrong', 'reason': 'misjudged',
                           'version': p['version'], 'requestId': 'req-scaffold-0002'})
        self.assertTrue(c2['alreadyConfirmed'])
        self.assertFalse(c2['written'])
        self.assertEqual(len(self.ok(s, 'GET', '/round2/evidence/events')['items']), 3)
        sm = self.ok(s, 'GET', '/round2/evidence/summary')
        t2 = next(t for t in sm['topics'] if t['topic'] == '二次函数')
        self.assertEqual((t2['answers'], t2['correct'], t2['wrong'], t2['selfReports']), (1, 0, 1, 1))
        t1 = next(t for t in sm['topics'] if t['topic'] == '一次函数')
        self.assertEqual((t1['answers'], t1['wrong']), (1, 1))
        # 拒绝：不写入任何东西
        rej = self.ok(s, 'POST', '/round2/evidence/corrections/reject', json={'eventId': 'p-q2'})
        self.assertTrue(rej['rejected'])
        self.assertFalse(rej['written'])
        self.assertFalse(rej['evidenceChanged'])
        self.assertEqual(rej['event']['outcome'], 'wrong')
        self.assertEqual(rej['event']['corrected'], False)
        # “重启”后（重新打开同一存储）另两题、自评与更正仍在
        reopened = make_store(self.root / 'acct-1', role='student', username='student-1')
        items = {e['id']: e for e in self.ok(reopened, 'GET', '/round2/evidence/events')['items']}
        self.assertEqual(set(items), {'p-q1', 'p-q2', 'self-1'})
        self.assertEqual(items['p-q1']['outcome'], 'wrong')
        self.assertEqual(items['p-q2']['outcome'], 'wrong')
        self.assertEqual(items['self-1']['evidenceKind'], 'self_report')

    def test_correct_wrong_to_right_and_same_outcome_noop(self):
        s = self.store('student')
        self.ev(s, 'q1', refId='p', questionNo=1, subject='数学', topic='一次函数', outcome='wrong')
        p = self.ok(s, 'POST', '/round2/evidence/corrections/preview', json={'eventId': 'q1', 'correctOutcome': 'correct'})
        self.assertEqual(p['preview']['topic']['after']['correct'], 1)
        self.assertEqual(p['preview']['topic']['after']['wrong'], 0)
        c = self.ok(s, 'POST', '/round2/evidence/corrections/confirm',
                    json={'eventId': 'q1', 'correctOutcome': 'correct', 'version': p['version'],
                          'requestId': 'req-scaffold-0003'})
        self.assertEqual(c['event']['outcome'], 'correct')
        noop = self.ok(s, 'POST', '/round2/evidence/corrections/preview', json={'eventId': 'q1', 'correctOutcome': 'correct'})
        self.assertTrue(noop['preview']['noop'])
        c2 = self.ok(s, 'POST', '/round2/evidence/corrections/confirm',
                     json={'eventId': 'q1', 'correctOutcome': 'correct', 'version': noop['version'],
                           'requestId': 'req-scaffold-0004'})
        self.assertTrue(c2['alreadyConfirmed'])


class GrowthMapTests(Base):
    def ev(self, s, key, **kw):
        body = {'sourceKey': key, 'source': 'practice', **kw}
        return self.ok(s, 'POST', '/round2/evidence/events', json=body)

    def seed(self, s):
        # 数学/一次函数：前两次对，后两次一错一对 → 正确率 100% → 50%，需要 4 次可比样本。
        # 第 9 阶段起只有真实记录了同难度、同来源/题型、同提示条件的样本才比较：
        # 这里显式带上离线导入的真实条件字段（旧事件缺这些字段时只陈述事实、不比较）。
        for i, oc in enumerate(['correct', 'correct', 'wrong', 'correct'], start=1):
            self.ev(s, f'a-{i}', refId=f'p-{i}', questionNo=1, subject='数学', topic='一次函数', outcome=oc,
                    question=f'题{i}', answer='x', difficulty='基础', hintUsed=False)
        self.ev(s, 'sr-1', source='chat', subject='数学', topic='一次函数', outcome='correct', selfReport=True)
        self.ev(s, 'sr-2', source='chat', subject='数学', topic='方程与不等式', outcome='correct', selfReport=True)
        self.ev(s, 'disc-1', source='chat', subject='物理', topic='力与运动', outcome='discussed')
        self.ev(s, 'read-1', source='chat', subject='英语', topic='时态', outcome='read')

    def test_feedback_truthful_samples_and_controls(self):
        s = self.store('student')
        self.seed(s)
        f = self.ok(s, 'GET', '/round2/growth/feedback')
        self.assertEqual(f['counts']['answers'], 4)
        self.assertEqual(f['counts']['selfReports'], 2)
        self.assertEqual(f['counts']['discussions'], 1)
        self.assertEqual(f['counts']['views'], 1)
        self.assertFalse(f['abilityFromStreak'])
        self.assertEqual(f['modelRequests'], 0)
        self.assertFalse(f['empty'])
        topics = {t['topic']: t for t in f['topics']}
        t = topics['一次函数']
        self.assertTrue(t['comparable'])
        self.assertEqual(t['change']['from'], 1.0)
        self.assertEqual(t['change']['to'], 0.5)
        self.assertIn('4 次', t['change']['note'])
        self.assertEqual((t['answers'], t['selfReports']), (4, 1))
        # 样本不足的主题不判断变化
        self.assertFalse(topics['方程与不等式']['comparable'])
        self.assertIsNone(topics['方程与不等式']['change'])
        self.assertIn('可比样本不足', topics['方程与不等式']['reason'])
        cards = {c['key']: c for c in f['cards']}
        self.assertIn('4 次作答', cards['activity']['value'])
        self.assertIn('2 条自评', cards['self_report']['value'])
        self.assertFalse(f['skippedVerification'])
        self.assertFalse(cards['verification']['skipped'])
        # 跳过验证、停止提醒后可持久，不影响继续使用
        self.assertTrue(self.ok(s, 'POST', '/round2/growth/verification/skip', json={'skip': True})['verificationSkipped'])
        self.assertTrue(self.ok(s, 'POST', '/round2/growth/reminders/stop', json={'stop': True})['remindersStopped'])
        f2 = self.ok(s, 'GET', '/round2/growth/feedback')
        self.assertTrue(f2['skippedVerification'])
        self.assertTrue(f2['remindersStopped'])
        cards2 = {c['key']: c for c in f2['cards']}
        self.assertTrue(cards2['verification']['skipped'])
        self.assertTrue(cards2['reminders']['stopped'])
        self.assertEqual(f2['counts']['answers'], 4)
        # 空数据明确说明
        empty = self.store('student')
        fe = self.ok(empty, 'GET', '/round2/growth/feedback')
        self.assertTrue(fe['empty'])
        self.assertEqual(fe['counts']['answers'], 0)
        self.assertIn('还没有', fe['emptyNote'])
        self.assertEqual(self.ok(empty, 'GET', '/round2/growth/map')['nodes'], [])

    def test_personal_map_filters_views_selfreport_and_rebuild(self):
        s = self.store('student')
        self.seed(s)
        m = self.ok(s, 'GET', '/round2/growth/map')
        self.assertEqual(m['defaultView'], 'personal')
        nodes = {n['topic']: n for n in m['nodes']}
        # 只有真实作答/有效讨论入图：浏览(时态)、仅自评(方程与不等式) 不入图
        self.assertEqual(set(nodes), {'一次函数', '力与运动'})
        self.assertEqual(nodes['一次函数']['state'], 'needs_review')
        self.assertEqual(nodes['一次函数']['answers'], 4)
        self.assertEqual(nodes['一次函数']['correct'], 3)
        self.assertEqual(nodes['一次函数']['wrong'], 1)
        self.assertEqual(nodes['一次函数']['selfReports'], 1)
        self.assertEqual(nodes['力与运动']['state'], 'discussed')
        self.assertEqual(nodes['力与运动']['answers'], 0)
        self.assertFalse(nodes['力与运动']['inferredMastery'])
        # 单次做对：只记为已接触，不推断掌握整章
        one = self.store('student')
        self.ev(one, 'only-1', subject='化学', topic='质量守恒', outcome='correct')
        mm = self.ok(one, 'GET', '/round2/growth/map')
        n = mm['nodes'][0]
        self.assertEqual(n['state'], 'touched')
        self.assertFalse(n['inferredMastery'])
        self.assertIn('不代表', n['note'])
        # 学科筛选
        phy = self.ok(s, 'GET', '/round2/growth/map?subject=物理')
        self.assertEqual([n['topic'] for n in phy['nodes']], ['力与运动'])
        # 移除节点：地图不再显示，但证据保留；重建不复活
        nid = nodes['一次函数']['id']
        rm = self.ok(s, 'POST', f'/round2/growth/map/nodes/{nid}/remove', json={'reason': '已掌握，不想再看'})
        self.assertTrue(rm['removed'])
        self.assertFalse(rm['evidenceDeleted'])
        m2 = self.ok(s, 'GET', '/round2/growth/map')
        self.assertEqual([n['topic'] for n in m2['nodes']], ['力与运动'])
        self.assertEqual([n['topic'] for n in m2['removed']], ['一次函数'])
        self.assertEqual(m2['removedCount'], 1)
        rb = self.ok(s, 'POST', '/round2/growth/map/rebuild')
        self.assertTrue(rb['rebuilt'])
        self.assertEqual(rb['revivedFromRemoved'], 0)
        self.assertEqual(rb['nodes'], 1)
        m3 = self.ok(s, 'GET', '/round2/growth/map')
        self.assertEqual([n['topic'] for n in m3['nodes']], ['力与运动'])
        self.assertEqual(len(self.ok(s, 'GET', '/round2/evidence/events')['items']), 8)

    def test_subject_catalog_is_view_only(self):
        s = self.store('student')
        self.seed(s)
        before = self.ok(s, 'GET', '/round2/evidence/summary')['total']
        cats = self.ok(s, 'GET', '/round2/growth/subjects')
        self.assertTrue(cats['viewOnly'])
        names = [x['subject'] for x in cats['subjects']]
        self.assertIn('数学', names)
        math = next(x for x in cats['subjects'] if x['subject'] == '数学')
        self.assertIn('一次函数', math['concepts'])
        self.assertEqual(math['touched'], 1)  # 仅真实作答入图：一次函数；仅自评的方程与不等式不计
        d = self.ok(s, 'GET', '/round2/growth/subjects?subject=数学')
        self.assertEqual(d['viewOnly'], True)
        self.assertIn('一次函数', d['concepts'])
        self.assertIn('一次函数', d['touchedConcepts'])
        # 只读浏览不增加学习经历、不调用模型
        self.assertEqual(self.ok(s, 'GET', '/round2/evidence/summary')['total'], before)
        self.assertEqual(d['modelRequests'], 0)
        self.err(s, 'GET', '/round2/growth/subjects?subject=不存在的学科', 404)


class RoleIsolationTests(Base):
    def test_teacher_and_student_endpoints_are_separated(self):
        t = self.store('teacher')
        self.err(t, 'POST', '/round2/evidence/events', 403, json={'sourceKey': 'x', 'outcome': 'correct', 'topic': 't'})
        self.err(t, 'GET', '/round2/growth/feedback', 403)
        self.err(t, 'GET', '/round2/growth/map', 403)
        self.err(t, 'POST', '/round2/evidence/corrections/confirm', 403, json={'eventId': 'x', 'correctOutcome': 'wrong'})
        s = self.store('student')
        self.err(s, 'GET', '/round2/library/items', 403)
        self.err(s, 'POST', '/round2/library/exports/preview', 403, json={})
        self.err(s, 'GET', '/round2/outcomes/projects/p1/versions', 403)
        self.err(s, 'POST', '/round2/library/items', 403, json={'title': 'x', 'archive': True})


if __name__ == '__main__':
    unittest.main()
