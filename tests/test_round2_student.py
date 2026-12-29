"""4A/4B 学生接续与整理本：书签/近期去重/首次提示 + 整理本目录/阅读布局/筛选计数。

全部为 loopback ASGI 内存测试，使用临时目录与假 Studio 数据源，不接触真实服务与真实资料。
"""
from __future__ import annotations

import asyncio
import unittest

import httpx

from backend.round2 import bookmarks as bm
from backend.round2 import refs
from tests.round2_support import make_store, route_app, temp_root


def app_with(store, studio=None):
    from fastapi import FastAPI
    from backend.round2 import http as r2http
    from backend.round2 import routes as r2routes

    app = FastAPI()
    r2http.install_error_handler(app)
    r2routes.add_round2_routes(app, lambda request: store,
                               studio_scope=(lambda request: studio) if studio is not None else None)
    return app


def call_client(app, method, path, **kwargs):
    async def run():
        async with httpx.AsyncClient(base_url='http://test', transport=httpx.ASGITransport(app=app)) as client:
            return await client.request(method, path, **kwargs)
    return asyncio.run(run())


class FakeStudio:
    """只读 Studio 假实现：会话列表 + 轮次查询。"""

    def __init__(self):
        self.sessions: dict[str, dict] = {}
        self.turns: dict[str, str] = {}

    def add_session(self, sid: str, title: str, subject: str = '数学', topic: str = '一次函数', updated: str = '2026-12-20T10:00:00', turns: int = 1):
        self.sessions[sid] = {'id': sid, 'title': title, 'subject': subject, 'topic': topic, 'updatedAt': updated, 'turnCount': turns, 'createdAt': updated}
        return sid

    def add_turn(self, sid: str, tid: str):
        self.turns[tid] = sid
        return tid

    def remove_session(self, sid: str):
        self.sessions.pop(sid, None)

    def list_sessions(self, page=1, page_size=100):
        rows = sorted(self.sessions.values(), key=lambda s: (s['updatedAt'], s['id']), reverse=True)
        start = (int(page or 1) - 1) * int(page_size or 50)
        size = int(page_size or 50)
        items = rows[start:start + size]
        return {'role': 'student', 'items': items, 'page': int(page or 1), 'pageSize': size,
                'total': len(rows), 'hasMore': start + size < len(rows)}

    def get_turn(self, tid):
        if tid not in self.turns:
            raise KeyError(tid)
        return {'id': tid, 'sessionId': self.turns[tid]}


class BookmarkTests(unittest.TestCase):
    def setUp(self):
        self.root = temp_root(self)
        self.store = make_store(self.root, role='student', username='student')
        self.studio = FakeStudio()
        self.s1 = self.studio.add_session('ss-1', '一次函数的复习', '数学', '一次函数', '2026-12-21T09:00:00')
        self.s2 = self.studio.add_session('ss-2', '光的折射', '物理', '光的折射', '2026-12-22T09:00:00')
        self.s3 = self.studio.add_session('ss-3', '现在完成时', '英语', '现在完成时', '2026-12-23T09:00:00')
        self.studio.add_turn('ss-1', 'turn-11')
        self.studio.add_turn('ss-1', 'turn-12')
        self.studio.add_turn('ss-2', 'turn-21')
        self.studio.add_turn('ss-3', 'turn-31')
        self.app = app_with(self.store, self.studio)

    def post(self, path, payload=None):
        return call_client(self.app, 'POST', path, json=payload)

    def get(self, path, **params):
        return call_client(self.app, 'GET', path, params=params or None)

    def _add(self, **kw):
        payload = {'targetKind': 'conversation', 'targetId': 'ss-1', 'turnId': 'turn-11',
                   'title': '一次函数的复习', 'subject': '数学', 'topic': '一次函数', 'positionLabel': '第 11 轮'}
        payload.update(kw)
        return self.post('/round2/bookmarks', payload)

    def test_add_dedupe_and_list(self):
        first = self._add(note='这里的图像平移没听懂')
        self.assertEqual(first.status_code, 200)
        item = first.json()['item']
        self.assertEqual(item['state'], 'active')
        self.assertEqual(item['title'], '一次函数的复习')
        self.assertEqual(item['subject'], '数学')
        self.assertEqual(item['positionLabel'], '第 11 轮')
        self.assertEqual(item['note'], '这里的图像平移没听懂')
        self.assertFalse(first.json()['deduped'])
        again = self._add()
        self.assertTrue(again.json()['deduped'])
        self.assertEqual(again.json()['item']['id'], item['id'])
        # 同一位置重复标记（界面刷新/连点）不产生重复书签
        listed = self.get('/round2/bookmarks').json()
        self.assertEqual(listed['total'], 1)
        # 同一会话的另一轮是不同位置
        other = self._add(turnId='turn-12', positionLabel='第 12 轮')
        self.assertFalse(other.json()['deduped'])
        self.assertEqual(self.get('/round2/bookmarks').json()['total'], 2)

    def test_dedupe_updates_note_only(self):
        item = self._add().json()['item']
        again = self._add(note='新备注').json()
        self.assertTrue(again['deduped'])
        self.assertEqual(again['item']['note'], '新备注')
        self.assertEqual(again['item']['id'], item['id'])
        self.assertEqual(self.get('/round2/bookmarks').json()['total'], 1)

    def test_practice_bookmark_and_patch_delete(self):
        r = self.post('/round2/bookmarks', {'targetKind': 'practice', 'targetId': 'p-123', 'questionNo': 3,
                                            'title': '一次函数练习', 'subject': '数学', 'topic': '一次函数'})
        self.assertEqual(r.status_code, 200)
        item = r.json()['item']
        self.assertEqual(item['state'], 'active')
        self.assertEqual(item['positionLabel'], '练习第 3 题')
        bid = item['id']
        patched = call_client(self.app, 'PATCH', f'/round2/bookmarks/{bid}', json={'note': '回头再做', 'topic': '一次函数图像'})
        self.assertEqual(patched.status_code, 200)
        self.assertEqual(patched.json()['item']['note'], '回头再做')
        self.assertEqual(patched.json()['item']['topic'], '一次函数图像')
        deleted = call_client(self.app, 'DELETE', f'/round2/bookmarks/{bid}')
        self.assertTrue(deleted.json()['deleted'])
        self.assertEqual(self.get('/round2/bookmarks').json()['total'], 0)
        self.assertEqual(call_client(self.app, 'DELETE', f'/round2/bookmarks/{bid}').status_code, 404)

    def test_overview_merges_recent_and_bookmark_dedupe(self):
        b1 = self._add().json()['item']  # ss-1 turn-11
        b2 = self.post('/round2/bookmarks', {'targetKind': 'practice', 'targetId': 'p-9', 'questionNo': 2,
                                             'title': '集合练习', 'subject': '数学'}).json()['item']
        overview = self.get('/round2/bookmarks/overview', limit=10).json()
        items = overview['items']
        by_kind = [(it['targetKind'], it.get('targetId'), it.get('turnId', ''), it.get('bookmarked'), it.get('alsoRecent', False)) for it in items]
        # ss-1 被书签命中：只出现一次（书签视图中，标记 alsoRecent）
        ss1_views = [it for it in items if it['targetKind'] == 'conversation' and it['targetId'] == 'ss-1']
        self.assertEqual(len(ss1_views), 1)
        self.assertEqual(ss1_views[0]['id'], b1['id'])
        self.assertTrue(ss1_views[0]['bookmarked'])
        self.assertTrue(ss1_views[0]['alsoRecent'])
        # ss-2 / ss-3 为最近会话（未被书签）；练习书签单独出现
        recent_ids = {it['targetId'] for it in items if it.get('recent')}
        self.assertEqual(recent_ids, {'ss-2', 'ss-3'})
        self.assertTrue(any(it['id'] == b2['id'] and it['targetKind'] == 'practice' for it in items))
        self.assertEqual(overview['total'], 4)  # b1(ss-1) + b2 + ss-2 + ss-3
        self.assertEqual(overview['counts'], {'bookmarks': 2, 'recent': 2})
        self.assertIn('今日计划', overview['note'])
        # 近期项展示学科/主题/停留位置
        s2 = [it for it in items if it['targetId'] == 'ss-2'][0]
        self.assertEqual(s2['subject'], '物理')
        self.assertEqual(s2['topic'], '光的折射')
        self.assertEqual(s2['positionLabel'], '最近会话')
        self.assertFalse(s2['bookmarked'])
        # limit 生效但 total 为完整数量
        limited = self.get('/round2/bookmarks/overview', limit=2).json()
        self.assertEqual(len(limited['items']), 2)
        self.assertEqual(limited['total'], 4)

    def test_deleted_session_becomes_stale_without_body(self):
        item = self._add(note='含隐私的备注', title='一次函数的复习').json()['item']
        self.studio.remove_session('ss-1')
        listed = self.get('/round2/bookmarks').json()
        self.assertEqual(listed['total'], 1)
        stale = listed['items'][0]
        self.assertEqual(stale['state'], 'stale')
        self.assertEqual(stale['id'], item['id'])
        self.assertIn('原会话已删除', stale['message'])
        self.assertTrue(stale['canRestoreFromTrash'])
        for hidden in ('title', 'subject', 'topic', 'preview', 'note'):
            self.assertNotIn(hidden, stale)
        self.assertNotIn('一次函数', str(stale))
        self.assertNotIn('含隐私的备注', str(stale))
        # 失效书签仍可手动清除
        deleted = call_client(self.app, 'DELETE', f"/round2/bookmarks/{item['id']}")
        self.assertEqual(deleted.status_code, 200)
        self.assertEqual(self.get('/round2/bookmarks').json()['total'], 0)

    def test_stale_bookmark_recovers_after_session_restored(self):
        item = self._add().json()['item']
        self.studio.remove_session('ss-1')
        self.assertEqual(self.get('/round2/bookmarks').json()['items'][0]['state'], 'stale')
        # 从回收站恢复原会话后（Studio 未删除列表重新出现）书签重新可定位
        self.studio.add_session('ss-1', '一次函数的复习', '数学', '一次函数', '2026-12-21T09:00:00')
        listed = self.get('/round2/bookmarks').json()['items'][0]
        self.assertEqual(listed['state'], 'active')
        self.assertEqual(listed['id'], item['id'])
        self.assertEqual(listed['title'], '一次函数的复习')

    def test_unknown_turn_becomes_stale(self):
        # 不存在的轮次不允许添加书签
        self.assertEqual(self._add(turnId='turn-99').status_code, 404)
        # 已标记的轮次之后不存在了（如消息被清理）→ 书签失效且不显示正文
        item = self._add(turnId='turn-12', positionLabel='第 12 轮').json()['item']
        self.assertEqual(item['state'], 'active')
        self.studio.turns.pop('turn-12', None)
        stale = self.get('/round2/bookmarks').json()['items'][0]
        self.assertEqual(stale['state'], 'stale')
        self.assertEqual(stale['id'], item['id'])
        self.assertNotIn('title', stale)

    def test_missing_session_rejected_on_add(self):
        r = self._add(targetId='ss-nope')
        self.assertEqual(r.status_code, 404)
        self.assertIn('原会话不存在或已删除', r.json()['detail'])
        r2 = self._add(turnId='turn-nope')
        self.assertEqual(r2.status_code, 404)
        self.assertEqual(self.get('/round2/bookmarks').json()['total'], 0)

    def test_turn_must_belong_to_the_bookmarked_session(self):
        # 轮次与目标会话分别存在但归属不匹配：拒绝新增，不产生错误关联书签。
        r = self._add(targetId='ss-2', turnId='turn-11', title='光的折射')
        self.assertEqual(r.status_code, 404)
        self.assertIn('不属于原会话', r.json()['detail'])
        self.assertEqual(self.get('/round2/bookmarks').json()['total'], 0)
        # 已保存书签后来出现归属异常时，不能标为 active 或泄露原正文。
        self.assertEqual(self._add().status_code, 200)
        self.studio.turns['turn-11'] = 'ss-2'
        listed = self.get('/round2/bookmarks').json()['items'][0]
        self.assertEqual(listed['state'], 'stale')
        self.assertIn('不匹配', listed['message'])
        self.assertNotIn('title', listed)
        self.assertNotIn('一次函数', str(listed))

    def test_turn_read_failure_is_not_reported_as_deleted(self):
        item = self._add().json()['item']

        def unavailable(_turn_id):
            raise RuntimeError('temporary studio read failure')

        self.studio.get_turn = unavailable
        listed = self.get('/round2/bookmarks').json()['items'][0]
        self.assertEqual(listed['id'], item['id'])
        self.assertEqual(listed['state'], 'unverified')
        self.assertTrue(listed['canRetry'])
        self.assertIn('暂时无法读取', listed['message'])
        self.assertNotIn('已删除', listed['message'])
        # 暂时读不到时新增也不误报已删除，更不能写入一个无法核对的关联。
        r = self._add(targetId='ss-2', turnId='turn-21', title='光的折射')
        self.assertEqual(r.status_code, 503)
        self.assertIn('暂时无法核对', r.json()['detail'])
        self.assertEqual(self.get('/round2/bookmarks').json()['total'], 1)

    def test_practice_target_delete_and_restore(self):
        bid = self.post('/round2/bookmarks', {'targetKind': 'practice', 'targetId': 'p-77', 'questionNo': 1,
                                              'title': '一次函数练习'}).json()['item']['id']
        marked = self.post('/round2/bookmarks/targets/delete', {'targetKind': 'practice', 'targetId': 'p-77'}).json()
        self.assertTrue(marked['marked'])
        self.assertEqual(marked['staleBookmarks'], 1)
        item = self.get('/round2/bookmarks').json()['items'][0]
        self.assertEqual(item['state'], 'stale')
        self.assertFalse(item['canRestoreFromTrash'])
        self.assertNotIn('title', item)
        self.assertIn('原练习已删除', item['message'])
        self.post('/round2/bookmarks/targets/restore', {'targetKind': 'practice', 'targetId': 'p-77'})
        item = self.get('/round2/bookmarks').json()['items'][0]
        self.assertEqual(item['state'], 'active')
        self.assertEqual(item['id'], bid)

    def test_invalid_inputs(self):
        self.assertEqual(self._add(targetKind='unknown').status_code, 422)
        self.assertEqual(self._add(title='').status_code, 422)
        self.assertEqual(self._add(questionNo='abc').status_code, 422)
        self.assertEqual(self._add(questionNo=-1).status_code, 422)
        self.assertEqual(self.post('/round2/bookmarks', ['not', 'dict']).status_code, 422)
        self.assertEqual(self.post('/round2/bookmarks/targets/delete', {'targetKind': 'x', 'targetId': 'y'}).status_code, 422)

    def test_guidance_dismiss_persists_and_is_idempotent(self):
        g = self.get('/round2/bookmarks/guidance').json()
        self.assertEqual(g['role'], 'student')
        self.assertEqual(set(g['pendingKeys']), {'chat.selection', 'bookmark.intro'})
        self.assertTrue(all('title' in h and 'body' in h for h in g['pending']))
        dismissed = self.post('/round2/bookmarks/guidance/chat.selection/dismiss')
        self.assertEqual(dismissed.status_code, 200)
        self.assertTrue(dismissed.json()['dismissed'])
        self.assertFalse(dismissed.json()['alreadyDismissed'])
        again = self.post('/round2/bookmarks/guidance/chat.selection/dismiss').json()
        self.assertTrue(again['alreadyDismissed'])
        after = self.get('/round2/bookmarks/guidance').json()
        self.assertEqual(after['pendingKeys'], ['bookmark.intro'])
        hint = [h for h in after['hints'] if h['key'] == 'chat.selection'][0]
        self.assertTrue(hint['dismissed'])
        # 重新进入（再次 GET）不会让已关闭提示反复出现
        self.assertEqual(self.get('/round2/bookmarks/guidance').json()['pendingKeys'], ['bookmark.intro'])
        self.assertEqual(self.post('/round2/bookmarks/guidance/no.such.key/dismiss').status_code, 422)

    def test_teacher_guidance_and_role_isolation(self):
        teacher_store = make_store(self.root, role='teacher', username='teacher')
        tstudio = FakeStudio()
        tstudio.add_session('ts-1', '函数备课', '数学', '函数', '2026-12-24T09:00:00')
        tstudio.add_turn('ts-1', 'tt-1')
        tapp = app_with(teacher_store, tstudio)
        g = call_client(tapp, 'GET', '/round2/bookmarks/guidance').json()
        self.assertEqual(g['role'], 'teacher')
        self.assertEqual(set(g['pendingKeys']), {'bookmark.intro', 'teaching.adopt'})
        # 学生专属提示对教师无效
        self.assertEqual(call_client(tapp, 'POST', '/round2/bookmarks/guidance/chat.selection/dismiss').status_code, 422)
        added = call_client(tapp, 'POST', '/round2/bookmarks', json={'targetKind': 'conversation', 'targetId': 'ts-1', 'turnId': 'tt-1', 'title': '函数备课', 'subject': '数学'})
        self.assertEqual(added.status_code, 200)
        # 学生账户看不到教师书签，教师也看不到学生书签
        self.assertEqual(self.get('/round2/bookmarks').json()['total'], 0)
        self.assertEqual(call_client(tapp, 'GET', '/round2/bookmarks').json()['total'], 1)

    def test_studio_absent_still_allows_practice_bookmarks(self):
        app = app_with(self.store, None)
        r = call_client(app, 'POST', '/round2/bookmarks', json={'targetKind': 'practice', 'targetId': 'p-1', 'title': '练习'})
        self.assertEqual(r.status_code, 200)
        self.assertEqual(r.json()['item']['state'], 'active')
        # 会话书签需要验证归属；没有验证源时拒绝写入，不能当作 active 保存。
        r2 = call_client(app, 'POST', '/round2/bookmarks', json={'targetKind': 'conversation', 'targetId': 'ss-x', 'title': '会话'})
        self.assertEqual(r2.status_code, 503)
        listed = call_client(app, 'GET', '/round2/bookmarks').json()
        self.assertEqual(listed['total'], 1)
        self.assertEqual([item['targetKind'] for item in listed['items']], ['practice'])

    def test_existing_bookmark_is_unverified_without_verifier_or_ownership(self):
        added = self.post('/round2/bookmarks', {'targetKind': 'conversation', 'targetId': self.s1,
                                                 'turnId': 'turn-11', 'title': '一次函数'}).json()['item']
        unverifiable = app_with(self.store, None)
        listed = call_client(unverifiable, 'GET', '/round2/bookmarks').json()
        view = [item for item in listed['items'] if item['id'] == added['id']][0]
        self.assertEqual(view['state'], 'unverified')
        self.assertTrue(view['canRetry'])
        self.assertEqual(view['title'], '一次函数')
        self.assertNotIn('preview', view)
        self.assertNotIn('已删除', view['message'])
        self.assertEqual(listed['total'], 1)
        # A response without an owning session id is no proof either.
        self.studio.get_turn = lambda tid: {'id': tid, 'content': 'x'}
        reconsidered = self.get('/round2/bookmarks').json()
        view2 = [item for item in reconsidered['items'] if item['id'] == added['id']][0]
        self.assertEqual(view2['state'], 'unverified')
        refused = self.post('/round2/bookmarks', {'targetKind': 'conversation', 'targetId': self.s2,
                                                  'turnId': 'turn-21', 'title': '光的折射'})
        self.assertEqual(refused.status_code, 503)
        self.assertEqual(self.get('/round2/bookmarks').json()['total'], 1)

    def test_catalog_read_failure_is_retryable_not_deleted(self):
        self.post('/round2/bookmarks', {'targetKind': 'conversation', 'targetId': self.s1,
                                        'turnId': 'turn-11', 'title': '一次函数'})
        original = self.studio.list_sessions
        def fail(*args, **kwargs):
            raise RuntimeError('temporary local service failure')
        self.studio.list_sessions = fail
        r = self.get('/round2/bookmarks')
        self.assertEqual(r.status_code, 503)
        self.assertNotIn('已删除', r.json().get('error', '') or r.text)
        self.assertEqual(self.get('/round2/bookmarks/overview').status_code, 503)
        self.assertEqual(self.get('/round2/bookmarks/guidance').status_code, 200)
        self.studio.list_sessions = original
        self.assertEqual(self.get('/round2/bookmarks').json()['items'][0]['state'], 'active')


class NotebookReadingTests(unittest.TestCase):
    def setUp(self):
        self.root = temp_root(self)
        self.store = make_store(self.root, role='student', username='student')
        self.studio = NotebookFakeStudio()
        self.app = app_with(self.store, self.studio)

    def get(self, path, **params):
        return call_client(self.app, 'GET', path, params=params or None)

    def test_outline_reads_all_pages_and_counts_are_accurate(self):
        r = self.get('/round2/refs/notebook/outline')
        self.assertEqual(r.status_code, 200)
        data = r.json()
        self.assertEqual(data['total'], 130)
        self.assertEqual(data['serverTotal'], 130)
        self.assertEqual(data['pagesScanned'], 2)
        self.assertTrue(data['complete'])
        self.assertEqual(len(data['reading']), 130)
        # 科目计数
        subjects = {c['key']: c['count'] for c in data['counts']['subjects']}
        self.assertEqual(subjects, {'数学': 80, '物理': 30, '英语': 20})
        # 知识点计数合计与总数一致
        self.assertEqual(sum(c['count'] for c in data['counts']['knowledge']), 130)
        self.assertEqual(sum(c['count'] for c in data['counts']['mastery']), 130)
        # 目录按科目 → 知识点，entryIds 恰好覆盖全部 130 条且不重不漏
        dir_subjects = {d['subject']: d['count'] for d in data['directory']}
        self.assertEqual(dir_subjects, subjects)
        ids = []
        for d in data['directory']:
            self.assertEqual(sum(c['count'] for c in d['children']), d['count'])
            for c in d['children']:
                self.assertEqual(c['count'], len(c['entryIds']))
                ids.extend(c['entryIds'])
        self.assertEqual(len(ids), 130)
        self.assertEqual(len(set(ids)), 130)
        self.assertEqual(set(ids), {it['id'] for it in data['reading']})
        # 阅读项：默认正文/科目/知识点在外层，备注/掌握/标签在 extras
        first = data['reading'][0]
        self.assertTrue(first['text'])
        self.assertEqual(first['subject'], '数学')
        self.assertTrue(first['knowledge'])
        self.assertIn('note', first['extras'])
        self.assertIn('masteryLabel', first['extras'])
        self.assertIn('tags', first['extras'])
        # 阅读顺序与目录/筛选顺序一致（sort=subject）
        self.assertEqual([it['subject'] for it in data['reading']], [it['subject'] for it in sorted(data['reading'], key=lambda x: x['subject'])])

    def test_filter_by_subject_uses_same_conditions_for_directory_and_reading(self):
        data = self.get('/round2/refs/notebook/outline', subject='数学').json()
        self.assertEqual(data['total'], 80)
        self.assertEqual(data['filters']['subject'], '数学')
        self.assertEqual([c['key'] for c in data['counts']['subjects']], ['数学'])
        self.assertTrue(all(it['subject'] == '数学' for it in data['reading']))
        self.assertTrue(all(d['subject'] == '数学' for d in data['directory']))
        self.assertEqual(len(data['reading']), 80)
        self.assertEqual(sum(c['count'] for c in data['counts']['knowledge']), 80)
        dir_ids = [i for d in data['directory'] for c in d['children'] for i in c['entryIds']]
        self.assertEqual(len(dir_ids), 80)

    def test_filter_by_mastery_and_tag_and_query(self):
        by_mastery = self.get('/round2/refs/notebook/outline', mastery='understood').json()
        expected = [e for e in self.studio.entries if e['mastery'] == 'understood']
        self.assertEqual(by_mastery['total'], len(expected))
        self.assertEqual(by_mastery['counts']['mastery'][0]['key'], 'understood')
        self.assertEqual(len(by_mastery['reading']), len(expected))
        by_tag = self.get('/round2/refs/notebook/outline', tag='重点').json()
        expected_tag = [e for e in self.studio.entries if any(t['name'] == '重点' for t in e['tags'])]
        self.assertEqual(by_tag['total'], len(expected_tag))
        tag_keys = {c['key'] for c in by_tag['counts']['tags']}
        self.assertIn('重点', tag_keys)
        self.assertTrue(tag_keys <= {'重点', '易错'})
        self.assertTrue(all(c['count'] >= 1 for c in by_tag['counts']['tags']))
        by_query = self.get('/round2/refs/notebook/outline', query='易错点').json()
        expected_query = [e for e in self.studio.entries if '易错点' in e['plainText'] or '易错点' in e['note']]
        self.assertEqual(by_query['total'], len(expected_query))

    def test_time_sort_and_display_order(self):
        data = self.get('/round2/refs/notebook/outline', sort='time').json()
        times = [it['extras']['updatedAt'] for it in data['reading']]
        self.assertEqual(times, sorted(times, reverse=True))
        self.assertEqual([it['order'] for it in data['reading']], list(range(130)))

    def test_invalid_filters_and_teacher_forbidden(self):
        self.assertEqual(self.get('/round2/refs/notebook/outline', mastery='bogus').status_code, 422)
        self.assertEqual(self.get('/round2/refs/notebook/outline', sort='bogus').status_code, 422)
        teacher_store = make_store(self.root, role='teacher', username='teacher')
        tapp = app_with(teacher_store, self.studio)
        self.assertEqual(call_client(tapp, 'GET', '/round2/refs/notebook/outline').status_code, 403)
        self.assertEqual(call_client(tapp, 'GET', '/round2/refs/notebook/entries/nb-1').status_code, 403)

    def test_single_entry_and_missing_entry(self):
        r = self.get('/round2/refs/notebook/entries/nb-1')
        self.assertEqual(r.status_code, 200)
        item = r.json()['item']
        self.assertEqual(item['id'], 'nb-1')
        self.assertTrue(item['text'])
        self.assertIn('blocks', item)
        self.assertEqual(self.get('/round2/refs/notebook/entries/nb-nope').status_code, 404)

    def test_no_studio_source_returns_unavailable(self):
        app = app_with(self.store, None)
        r = call_client(app, 'GET', '/round2/refs/notebook/outline')
        self.assertEqual(r.status_code, 503)


class NotebookFakeStudio:
    """假整理本：130 条摘录，覆盖多页、多科目、多掌握程度与多标签。"""

    def __init__(self):
        self.entries: list[dict] = []
        subjects = [('数学', 80, ['一次函数', '二次函数', '全等三角形', '勾股定理']),
                    ('物理', 30, ['光的折射', '密度', '压强']),
                    ('英语', 20, ['现在完成时', '定语从句'])]
        masteries = ['understood', 'fuzzy', 'unfamiliar', 'unmarked']
        labels = {'unfamiliar': '未掌握', 'fuzzy': '有点模糊', 'understood': '已掌握', 'unmarked': '未标记'}
        index = 0
        for subj, count, topics in subjects:
            for i in range(count):
                index += 1
                eid = f'nb-{index}'
                topic = topics[i % len(topics)]
                mastery = masteries[i % 4]
                tags = []
                if i % 3 == 0:
                    tags.append({'id': 'tg-key', 'name': '重点'})
                if i % 5 == 0:
                    tags.append({'id': 'tg-err', 'name': '易错'})
                day = 1 + (i % 28)
                stamp = f'2026-12-{day:02d}T08:{i % 60:02d}:00'
                self.entries.append({
                    'id': eid,
                    'blocks': [{'type': 'text', 'text': f'{subj}摘录 {index}：{topic}'}],
                    'plainText': f'{subj}摘录 {index}：{topic}，这里记录了易错点与推导。',
                    'note': f'备注 {index}',
                    'subject': subj,
                    'topic': topic,
                    'tags': tags,
                    'mastery': mastery,
                    'masteryLabel': labels[mastery],
                    'source': {'sessionId': f'ss-{index}', 'turnId': f'turn-{index}'},
                    'sourceState': 'active',
                    'createdAt': stamp,
                    'updatedAt': stamp,
                })

    def list_entries(self, params=None):
        params = params or {}
        page = int(params.get('page') or 1)
        size = int(params.get('pageSize') or 20)
        rows = list(self.entries)
        query = (params.get('query') or '').strip().casefold()
        subject = (params.get('subject') or 'all').strip()
        mastery = (params.get('mastery') or 'all').strip()
        tag = (params.get('tag') or 'all').strip()
        filtered = []
        for e in rows:
            if subject != 'all' and e['subject'] != subject:
                continue
            if mastery != 'all' and e['mastery'] != mastery:
                continue
            if tag != 'all' and not any(t['name'] == tag for t in e['tags']):
                continue
            haystack = '\n'.join([e['plainText'], e['note'], e['subject'], e['topic']] + [t['name'] for t in e['tags']]).casefold()
            if query and query not in haystack:
                continue
            filtered.append(e)
        sort = params.get('sort') or 'subject'
        if sort == 'time':
            filtered.sort(key=lambda e: e['updatedAt'], reverse=True)
        elif sort == 'mastery':
            order = {'unfamiliar': 0, 'fuzzy': 1, 'understood': 2, 'unmarked': 3}
            filtered.sort(key=lambda e: order.get(e['mastery'], 9))
        elif sort == 'subject':
            filtered.sort(key=lambda e: e['subject'])
        total = len(filtered)
        start = (page - 1) * size
        return {'items': filtered[start:start + size], 'page': page, 'pageSize': size, 'total': total,
                'hasMore': start + size < total, 'sort': sort,
                'filters': {'tag': tag, 'subject': subject, 'mastery': mastery, 'query': query}}

    def get_entry(self, entry_id):
        for e in self.entries:
            if e['id'] == entry_id:
                return e
        raise KeyError(entry_id)


if __name__ == '__main__':
    unittest.main()
