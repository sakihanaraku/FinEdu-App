"""1B 回收站：本地加密、来源移入、恢复不覆盖、到期清理、彻底删除不复活、独立资料保留。

旧库（Studio 会话/整理本）使用原库软删除与可编辑原位恢复：
>50 页完整抓取、分页异常拒绝删除、旧库失败补偿、兼容副本随回收站隐藏/复活/彻底清除、
到期清理跨库失败整批回滚、原桌面删除入口接入，全部使用真实 StudioStore 隔离验证。
"""
import asyncio
import base64
import hashlib
import sqlite3
import unittest
from datetime import timedelta
from unittest import mock

import httpx
from fastapi import FastAPI
from fastapi.responses import JSONResponse

from round2_support import make_store, route_app, temp_root
from backend.round2 import compat, http as round2_http, routes as round2_routes, trash
from backend.round2.contracts import (Round2Conflict, Round2Gone, Round2NotFound, iso, utcnow,
                                      Round2Unavailable)
from backend.round2.trash import (KIND_AUDIT, KIND_COPY, KIND_ITEM, KIND_MARK, KIND_PURGED,
                                  KIND_RESTORED, cleanup_expired, filter_visible, get_item, is_hidden,
                                  list_restored, list_trash, move_to_trash, purge, register_purge_hook,
                                  remember_copy, restore)
from backend.studio import StudioStore
from backend.studio_core import StudioError, StudioNotFound, StudioUnavailable
from backend.studio_routes import add_studio_routes


class TrashCoreTests(unittest.TestCase):
    def setUp(self):
        self.root = temp_root(self)
        self.store = make_store(self.root)
        self.now = utcnow()

    def tearDown(self):
        pass

    def _seed(self, kind='artifact', sid='art_1', title='函数的概念', **extra):
        payload = {'id': sid, 'title': title, 'kind': kind, 'body': '一次函数 y=kx+b 的图象', **extra}
        self.store.put(kind, sid, payload)
        return payload

    def test_move_encrypts_and_hides_source(self):
        self._seed()
        idx = {'id': 'ix_1', 'kind': 'search_index', 'text': '一次函数', 'sourceRef': {'kind': 'artifact', 'id': 'art_1'}}
        self.store.put('search_index', 'ix_1', idx)
        cache = {'id': 'rc_1', 'text': '推荐：函数', 'sourceRef': {'kind': 'artifact', 'id': 'art_1'}}
        self.store.put('rec_cache', 'rc_1', cache)
        remember_copy(self.store, 'artifact', 'art_1', 'version_snapshot', 'vs_1')
        self.store.put('version_snapshot', 'vs_1', {'id': 'vs_1', 'sourceRef': {'kind': 'artifact', 'id': 'art_1'}, 'body': '旧版本'})
        out = move_to_trash(self.store, source_kind='artifact', source_id='art_1', now=self.now)
        item = out['item']
        self.assertEqual(item['sourceKind'], 'artifact')
        self.assertEqual(item['sourceId'], 'art_1')
        self.assertEqual(item['title'], '函数的概念')
        self.assertEqual(item['retentionDays'], 30)
        self.assertIn(f'expiresAt', item)
        # 来源已不在原位
        self.assertIsNone(self.store.get('artifact', 'art_1'))
        # 回收站是加密落盘：原 SQLite 字节里查不到明文标题/正文
        with open(self.store.path, 'rb') as fh:
            raw = fh.read()
        self.assertNotIn('函数的概念'.encode('utf-8'), raw)
        self.assertNotIn('一次函数'.encode('utf-8'), raw)
        # 索引/推荐/快照全部对检索、推荐、上下文不可见
        hidden_idx = filter_visible(self.store, 'search_index', [idx])
        self.assertEqual(hidden_idx, [])
        self.assertEqual(filter_visible(self.store, 'rec_cache', [cache]), [])
        self.assertTrue(is_hidden(self.store, 'search_index', 'ix_1', idx))
        self.assertTrue(is_hidden(self.store, 'rec_cache', 'rc_1', cache))
        self.assertTrue(is_hidden(self.store, 'version_snapshot', 'vs_1', self.store.get('version_snapshot', 'vs_1')))
        # 另一条不相关的检索仍可见
        other = {'id': 'ix_2', 'text': '其它', 'sourceRef': {'kind': 'artifact', 'id': 'art_2'}}
        self.store.put('search_index', 'ix_2', other)
        self.assertEqual([d['id'] for d in filter_visible(self.store, 'search_index', [idx, other])], ['ix_2'])
        # 幂等
        again = move_to_trash(self.store, source_kind='artifact', source_id='art_1', now=self.now)
        self.assertTrue(again['alreadyTrashed'])

    def test_restore_puts_back_and_does_not_resurrect_copies(self):
        self._seed()
        idx = {'id': 'ix_1', 'kind': 'search_index', 'text': '一次函数', 'sourceRef': {'kind': 'artifact', 'id': 'art_1'}}
        self.store.put('search_index', 'ix_1', idx)
        remember_copy(self.store, 'artifact', 'art_1', 'outcome_revision', 'or_1')
        self.store.put('outcome_revision', 'or_1', {'id': 'or_1', 'sourceRef': {'kind': 'artifact', 'id': 'art_1'}, 'score': 88})
        moved = move_to_trash(self.store, source_kind='artifact', source_id='art_1', now=self.now)
        result = restore(self.store, moved['item']['id'], now=self.now + timedelta(hours=1))
        self.assertTrue(result['restored'])
        self.assertFalse(result['scored'])
        self.assertEqual(result['copiesRevived'], 0)
        back = self.store.get('artifact', 'art_1')
        self.assertEqual(back['title'], '函数的概念')
        self.assertFalse(is_hidden(self.store, 'artifact', 'art_1', back))
        self.assertEqual(filter_visible(self.store, 'artifact', [back]), [back])
        # 旧副本没有复活
        self.assertIsNone(self.store.get('search_index', 'ix_1'))
        self.assertIsNone(self.store.get('outcome_revision', 'or_1'))
        self.assertEqual(self.store.list(KIND_ITEM), [])
        self.assertEqual(self.store.list(KIND_MARK), [])

    def test_restore_never_overwrites_new_content(self):
        self._seed()
        moved = move_to_trash(self.store, source_kind='artifact', source_id='art_1', now=self.now)
        # 原位置出现新资料
        fresh = {'id': 'art_1', 'title': '新资料：二次函数', 'kind': 'artifact', 'body': '新正文'}
        self.store.put('artifact', 'art_1', fresh)
        with self.assertRaises(Round2Conflict) as ctx:
            restore(self.store, moved['item']['id'], now=self.now + timedelta(minutes=5))
        self.assertIn('未覆盖', ctx.exception.message)
        self.assertEqual(self.store.get('artifact', 'art_1')['title'], '新资料：二次函数')
        # 回收站副本仍在，仍可查看/彻底删除
        still = get_item(self.store, moved['item']['id'], now=self.now + timedelta(minutes=5))
        self.assertEqual(still['item']['sourceKind'], 'artifact')
        self.assertEqual(len(list_trash(self.store, now=self.now + timedelta(minutes=5))['items']), 1)

    def test_restore_is_idempotent_after_success(self):
        self._seed()
        moved = move_to_trash(self.store, source_kind='artifact', source_id='art_1', now=self.now)
        restore(self.store, moved['item']['id'], now=self.now)
        with self.assertRaises(Round2NotFound):
            restore(self.store, moved['item']['id'], now=self.now)

    def test_default_30_days_and_expiry_across_downtime(self):
        self._seed()
        moved = move_to_trash(self.store, source_kind='artifact', source_id='art_1', now=self.now)
        item = moved['item']
        self.assertEqual(item['retentionDays'], 30)
        exp = item['expiresAt']
        self.assertEqual(exp, iso(self.now + timedelta(days=30)))
        # 第 29 天仍在
        listing = list_trash(self.store, now=self.now + timedelta(days=29))
        self.assertEqual(listing['total'], 1)
        self.assertTrue(listing['items'][0]['expiringSoon'])
        # 模拟关机 31 天后重启：第一次列表清理即彻底删除
        listing = list_trash(self.store, now=self.now + timedelta(days=31))
        self.assertEqual(listing['items'], [])
        self.assertEqual(len(listing['expiredNow']), 1)
        self.assertIsNone(self.store.get('artifact', 'art_1'))
        self.assertEqual(self.store.list(KIND_ITEM), [])
        self.assertEqual(self.store.count(KIND_PURGED), 1)
        # 条目已彻底删除且无法恢复
        with self.assertRaises(Round2NotFound):
            restore(self.store, moved['item']['id'], now=self.now + timedelta(days=31))

    def test_get_item_purges_expired(self):
        self._seed()
        moved = move_to_trash(self.store, source_kind='artifact', source_id='art_1', now=self.now, retention_days=1)
        with self.assertRaises(Round2Gone):
            get_item(self.store, moved['item']['id'], now=self.now + timedelta(days=2))
        self.assertEqual(self.store.list(KIND_ITEM), [])
        self.assertEqual(self.store.count(KIND_PURGED), 1)

    def test_custom_retention_bounded(self):
        self._seed()
        moved = move_to_trash(self.store, source_kind='artifact', source_id='art_1', now=self.now, retention_days=7)
        self.assertEqual(moved['item']['expiresAt'], iso(self.now + timedelta(days=7)))
        trash.set_retention(self.store, 14)
        self.assertEqual(list_trash(self.store, now=self.now)['retentionDays'], 14)
        with self.assertRaises(Exception):
            trash.set_retention(self.store, 0)
        with self.assertRaises(Exception):
            trash.set_retention(self.store, 400)

    def test_purge_removes_all_copies_and_cannot_resurrect(self):
        self._seed()
        # 内部副本：检索索引、推荐缓存、版本快照、任务结果、上下文缓存、草稿副本
        self.store.put('search_index', 'ix_1', {'id': 'ix_1', 'sourceRef': {'kind': 'artifact', 'id': 'art_1'}, 'text': '一次函数'})
        self.store.put('rec_cache', 'rc_1', {'id': 'rc_1', 'sourceRef': {'kind': 'artifact', 'id': 'art_1'}, 'text': '一次函数'})
        remember_copy(self.store, 'artifact', 'art_1', 'outcome_revision', 'or_1')
        self.store.put('outcome_revision', 'or_1', {'id': 'or_1', 'sourceRef': {'kind': 'artifact', 'id': 'art_1'}, 'score': 90})
        remember_copy(self.store, 'artifact', 'art_1', 'task_result', 'tr_1')
        self.store.put('task_result', 'tr_1', {'id': 'tr_1', 'sourceRef': {'kind': 'artifact', 'id': 'art_1'}, 'result': '旧任务'})
        self.store.put('context_cache', 'cc_1', {'id': 'cc_1', 'sourceRef': {'kind': 'artifact', 'id': 'art_1'}, 'summary': '旧上下文'})
        self.store.put('version_snapshot', 'vs_1', {'id': 'vs_1', 'sourceRef': {'kind': 'artifact', 'id': 'art_1'}, 'body': '旧版本'})
        self.store.put('draft_copy', 'dc_1', {'id': 'dc_1', 'sourceRef': {'kind': 'artifact', 'id': 'art_1'}, 'body': '草稿'})
        # 独立资料：记忆、摘录、归档——不随来源清除
        self.store.put('memory', 'mem_1', {'id': 'mem_1', 'sourceRef': {'kind': 'artifact', 'id': 'art_1'}, 'text': '我记住了函数'})
        self.store.put('excerpt', 'ex_1', {'id': 'ex_1', 'sourceRef': {'kind': 'artifact', 'id': 'art_1'}, 'quote': '摘录'})
        self.store.put('archive', 'ar_1', {'id': 'ar_1', 'sourceRef': {'kind': 'artifact', 'id': 'art_1'}, 'path': 'archive/x.md'})
        # 未登记的旧版本快照也属于内部副本（按 sourceRef 扫描）
        self.store.put('version_snapshot', 'vs_2', {'id': 'vs_2', 'sourceRef': {'kind': 'artifact', 'id': 'art_1'}, 'body': '更旧'})
        moved = move_to_trash(self.store, source_kind='artifact', source_id='art_1', now=self.now)
        result = purge(self.store, moved['item']['id'], now=self.now + timedelta(days=1))
        self.assertTrue(result['purged'])
        self.assertEqual(self.store.list(KIND_ITEM), [])
        self.assertEqual(self.store.list(KIND_MARK), [])
        for kind in ('search_index', 'rec_cache', 'outcome_revision', 'task_result', 'context_cache',
                     'version_snapshot', 'draft_copy'):
            self.assertEqual(self.store.list(kind), [], kind)
        self.assertEqual(self.store.list(KIND_COPY), [])
        # 独立资料保留且可访问
        self.assertEqual(self.store.get('memory', 'mem_1')['text'], '我记住了函数')
        self.assertEqual(self.store.get('excerpt', 'ex_1')['quote'], '摘录')
        self.assertIsNotNone(self.store.get('archive', 'ar_1'))
        # 彻底删除后留下不可逆标记；即使有残留副本也视为隐藏、不能复活
        with open(self.store.path, 'rb') as fh:
            raw = fh.read()
        self.assertNotIn('一次函数 y=kx+b'.encode('utf-8'), raw)
        self.assertNotIn('函数的概念'.encode('utf-8'), raw)
        self.assertNotIn('更旧'.encode('utf-8'), raw)
        with self.assertRaises(Round2NotFound):
            restore(self.store, moved['item']['id'], now=self.now + timedelta(days=2))
        # 旧来源 id 再次出现也不会被回收站恢复
        self.assertTrue(is_hidden(self.store, 'artifact', 'art_1'))
        # 审计无标题/正文
        audit_text = repr(self.store.list(KIND_AUDIT))
        self.assertNotIn('函数的概念', audit_text)
        self.assertNotIn('一次函数', audit_text)
        self.assertIn('purge', audit_text)

    def test_purge_failure_rolls_back_and_can_retry(self):
        self._seed()
        self.store.put('search_index', 'ix_1', {'id': 'ix_1', 'sourceRef': {'kind': 'artifact', 'id': 'art_1'}})
        moved = move_to_trash(self.store, source_kind='artifact', source_id='art_1', now=self.now)

        def boom(store, kind, sid):
            raise RuntimeError('disk full')

        register_purge_hook('artifact', boom)
        try:
            with self.assertRaises(RuntimeError):
                purge(self.store, moved['item']['id'], now=self.now)
            # 事务回滚：条目、标记、副本都还在（不会半清理）
            self.assertIsNotNone(self.store.get(KIND_ITEM, moved['item']['id']))
            self.assertIsNotNone(self.store.get('search_index', 'ix_1'))
            self.assertEqual(self.store.count(KIND_PURGED), 0)
            # 清理到期同样失败保留
            with self.assertRaises(RuntimeError):
                cleanup_expired(self.store, now=self.now + timedelta(days=40))
            self.assertIsNotNone(self.store.get(KIND_ITEM, moved['item']['id']))
        finally:
            trash._PURGE_HOOKS['artifact'].remove(boom)
        # 重试成功
        retry = purge(self.store, moved['item']['id'], now=self.now + timedelta(days=1))
        self.assertTrue(retry['purged'])
        self.assertEqual(self.store.list('search_index'), [])
        self.assertIsNone(self.store.get(KIND_ITEM, moved['item']['id']))

    def test_independent_content_survives_move_and_restore(self):
        self._seed()
        self.store.put('memory', 'mem_1', {'id': 'mem_1', 'text': '记忆'})
        self.store.put('excerpt', 'ex_1', {'id': 'ex_1', 'text': '摘录'})
        self.store.put('archive', 'ar_1', {'id': 'ar_1', 'text': '归档'})
        moved = move_to_trash(self.store, source_kind='artifact', source_id='art_1', now=self.now)
        self.assertEqual(len(filter_visible(self.store, 'memory', self.store.list('memory'))), 1)
        self.assertEqual(len(filter_visible(self.store, 'excerpt', self.store.list('excerpt'))), 1)
        restore(self.store, moved['item']['id'], now=self.now)
        self.assertEqual(self.store.get('memory', 'mem_1')['text'], '记忆')
        self.assertEqual(self.store.get('excerpt', 'ex_1')['text'], '摘录')
        self.assertEqual(self.store.get('archive', 'ar_1')['text'], '归档')

    def test_move_requires_existing_source_and_valid_input(self):
        with self.assertRaises(Round2NotFound):
            move_to_trash(self.store, source_kind='artifact', source_id='nope', now=self.now)
        with self.assertRaises(Exception):
            move_to_trash(self.store, source_kind='artifact', source_id='', now=self.now)

    def test_restored_view_does_not_score_or_notify(self):
        self._seed()
        self.store.put('score', 'score_1', {'id': 'score_1', 'points': 10})
        before = self.store.get('score', 'score_1')
        moved = move_to_trash(self.store, source_kind='artifact', source_id='art_1', now=self.now)
        out = restore(self.store, moved['item']['id'], now=self.now + timedelta(hours=1))
        self.assertFalse(out['scored'])
        self.assertFalse(out['notified'])
        events = [d for k in ('score', 'event', 'notification', 'task_event') for d in self.store.list(k)]
        self.assertEqual(events, [before])


class TrashRouteTests(unittest.TestCase):
    def setUp(self):
        self.root = temp_root(self)
        self.store = make_store(self.root)
        self.app = route_app(self.store)

    def _client(self):
        return httpx.AsyncClient(transport=httpx.ASGITransport(app=self.app), base_url='http://round2.test')

    def test_routes_end_to_end(self):
        async def run():
            self.store.put('artifact', 'art_r', {'id': 'art_r', 'title': '路由回收站', 'body': 'x'})
            async with self._client() as client:
                r = await client.get('/round2/trash')
                self.assertEqual(r.status_code, 200)
                body = r.json()
                self.assertEqual(body['total'], 0)
                self.assertEqual(body['retentionDays'], 30)

                r = await client.post('/round2/trash/move', json={'sourceKind': 'artifact', 'sourceId': 'art_r',
                                                                 'title': '路由回收站', 'copies': [{'kind': 'search_index', 'id': 'ixr'}]})
                self.assertEqual(r.status_code, 200, r.text)
                moved = r.json()['item']
                self.assertEqual(moved['title'], '路由回收站')
                self.assertIsNone(self.store.get('artifact', 'art_r'))

                r = await client.get('/round2/trash')
                self.assertEqual(r.json()['total'], 1)

                # 原位置被新资料占用：409 且保留副本
                self.store.put('artifact', 'art_r', {'id': 'art_r', 'title': '新内容', 'body': 'y'})
                r = await client.post(f"/round2/trash/{moved['id']}/restore")
                self.assertEqual(r.status_code, 409, r.text)
                self.assertEqual(r.json().get('code'), 'conflict')
                self.assertEqual(self.store.get('artifact', 'art_r')['title'], '新内容')
                self.assertEqual(len(self.store.list(KIND_ITEM)), 1)

                # 彻底删除：之后 404，不能恢复
                r = await client.post(f"/round2/trash/{moved['id']}/purge")
                self.assertEqual(r.status_code, 200, r.text)
                self.assertTrue(r.json()['purged'])
                r = await client.post(f"/round2/trash/{moved['id']}/restore")
                self.assertEqual(r.status_code, 404)
                r = await client.get('/round2/trash')
                self.assertEqual(r.json()['total'], 0)

                # 列表查询：带 hash 的条目不存在
                r = await client.get('/round2/trash/nonexistent')
                self.assertEqual(r.status_code, 404)

        asyncio.run(run())

    def test_routes_cleanup_and_settings(self):
        async def run():
            self.store.put('artifact', 'a2', {'id': 'a2', 'title': '到期项'})
            async with self._client() as client:
                r = await client.post('/round2/trash/settings', json={'retentionDays': 1})
                self.assertEqual(r.status_code, 200, r.text)
                self.assertEqual(r.json()['retentionDays'], 1)
                r = await client.post('/round2/trash/move', json={'sourceKind': 'artifact', 'sourceId': 'a2'})
                self.assertEqual(r.status_code, 200, r.text)
                self.assertEqual(r.json()['item']['retentionDays'], 1)
                r = await client.post('/round2/trash/cleanup')
                self.assertEqual(r.status_code, 200)
                self.assertEqual(r.json()['cleaned'], [])
                r = await client.get('/round2/trash/stats')
                self.assertEqual(r.status_code, 200)
                self.assertEqual(r.json()['total'], 1)

        asyncio.run(run())



class LegacyTrashTests(unittest.TestCase):
    """真实 StudioStore（独立临时根目录、加密旧库）：1B 复核修订后的旧库回收站行为。"""

    def setUp(self):
        self.root = temp_root(self)
        self.store = make_store(self.root)
        self.studio = StudioStore(self.root, username='student', salt=b'trash-legacy-salt-01', role='student')
        self.now = utcnow()

    def _session(self, title='旧会话：函数复习'):
        return self.studio.create_session({'title': title, 'meta': {'subject': 'math'}})['session']['id']

    def _turn(self, sid, prompt, answer):
        turn = self.studio.start_turn(sid, {'action': 'coach', 'prompt': prompt})['turn']
        self.studio.complete_turn(turn['id'], answer=answer)
        return self.studio.get_turn(turn['id'])['turn']

    def _entry(self, blocks=None, **extra):
        raw = {'blocks': blocks or [{'type': 'text', 'text': '整理本：一次函数笔记'}],
               'subject': '数学', 'topic': '函数'}
        raw.update(extra)
        return self.studio.create_entry(raw)['entry']

    def _asset(self):
        raw = b'\x89PNG\r\n\x1a\n' + b'round2-legacy-image-' + bytes(range(32))
        asset = self.studio.upload_asset({'name': '函数图.png', 'mime': 'image/png',
                                          'data': base64.b64encode(raw).decode('ascii')})
        return asset['assetId'], raw


    def test_legacy_session_and_notebook_move_restore(self):
        sid = self._session('旧会话：函数复习')
        t1 = self._turn(sid, '什么是一次函数？', '一次函数是 y=kx+b（k≠0）。')
        t2 = self._turn(sid, 'k 的几何意义？', 'k 决定直线的倾斜程度。')
        orig_ids = [t1['id'], t2['id']]
        self.store.put('memory', 'mem_keep', {'id': 'mem_keep', 'text': '独立记忆'})
        moved = trash.move_legacy(self.store, self.studio, kind='session', source_id=sid, now=self.now)
        item = moved['item']
        trash_id = item['id']
        raw = self.store.get(KIND_ITEM, trash_id)
        self.assertTrue(moved['deleted'])
        self.assertTrue(item['legacy'])
        self.assertTrue(raw['legacyTrashed'])
        self.assertEqual(item['sourceKind'], 'session')
        self.assertEqual(item['restoreKind'], 'session')
        self.assertEqual(raw['snapshot']['turns'], 2)
        self.assertEqual(raw['snapshot']['turnTotal'], 2)
        self.assertEqual(raw['payload']['session']['id'], sid)
        self.assertEqual([t['id'] for t in raw['payload']['turns']], orig_ids)
        self.assertEqual([t['ordinal'] for t in raw['payload']['turns']], list(range(1, 102))[:2])
        # 软删除：旧库所有读路径不可见
        with self.assertRaises(StudioNotFound):
            self.studio.get_session(sid)
        self.assertEqual(self.studio.list_sessions()['items'], [])
        with self.assertRaises(StudioNotFound):
            self.studio.session_turns(sid)
        with self.assertRaises(StudioNotFound):
            self.studio.start_turn(sid, {'action': 'coach', 'prompt': '还在吗？'})
        state = self.studio.legacy_state('session', sid)
        self.assertTrue(state['exists'])
        self.assertTrue(state['trashed'])
        self.assertEqual(state['trashId'], trash_id)
        # 独立记忆不受影响
        self.assertEqual(self.store.get('memory', 'mem_keep')['text'], '独立记忆')
        # 恢复回到原库原位：稳定 ID、原轮次、可继续编辑
        result = trash.restore(self.store, trash_id, studio=self.studio, now=self.now + timedelta(minutes=1))
        self.assertTrue(result['restored'])
        self.assertEqual(result['restoreKind'], 'session')
        self.assertEqual(result['restoredId'], sid)
        self.assertEqual(result['restoredTo'], 'studio')
        self.assertTrue(result['editable'])
        self.assertFalse(result['scored'])
        self.assertFalse(result['notified'])
        self.assertEqual(list_restored(self.store)['items'], [])
        self.assertIsNone(self.store.get('restored_item', sid))
        session = self.studio.get_session(sid)
        self.assertEqual(session['session']['id'], sid)
        self.assertEqual(session['session']['title'], '旧会话：函数复习')
        self.assertEqual(session['turnTotal'], 2)
        self.assertEqual([t['id'] for t in session['turns']], orig_ids)
        self.assertEqual(session['turns'][0]['userMessage']['content'], '什么是一次函数？')
        self.assertEqual(session['turns'][1]['assistantMessage']['content'], 'k 决定直线的倾斜程度。')
        patched = self.studio.patch_session(sid, {'title': '旧会话：函数复习（已编辑）'})
        self.assertEqual(patched['session']['title'], '旧会话：函数复习（已编辑）')
        t3 = self._turn(sid, '继续提问：k<0 呢？', 'k<0 时直线从左上到右下。')
        page = self.studio.session_turns(sid, page=1, page_size=100)
        self.assertEqual(page['total'], 3)
        self.assertEqual([t['id'] for t in page['items']], orig_ids + [t3['id']])
        # 回收站条目与隐藏标记已清除，二次恢复 404
        self.assertEqual(self.store.list(KIND_ITEM), [])
        self.assertEqual(self.store.list(KIND_MARK), [])
        self.assertFalse(self.studio.legacy_state('session', sid)['trashed'])
        with self.assertRaises(Round2NotFound):
            trash.restore(self.store, trash_id, studio=self.studio, now=self.now + timedelta(minutes=2))
        self.assertEqual(self.store.list(KIND_RESTORED), [])

    def test_legacy_notebook_restore_keeps_id_image_source_tags_and_edits(self):
        sid = self._session('来源会话')
        turn = self._turn(sid, '什么是反比例函数？', 'y=k/x（k≠0）。')
        mid = turn['assistantMessage']['id']
        asset_id, raw_bytes = self._asset()
        tag = self.studio.create_tag({'name': '函数'})['tag']
        image = {'type': 'image', 'assetId': asset_id, 'name': '函数图.png', 'alt': '函数图象'}
        blocks = [{'type': 'text', 'text': '整理本：一次函数笔记'}, image]
        entry = self.studio.create_entry({
            'blocks': blocks, 'subject': '数学', 'topic': '函数', 'note': '初版备注',
            'tags': [tag['id']], 'mastery': 'understood',
            'source': {'sessionId': sid, 'turnId': turn['id'], 'messageId': mid,
                       'question': '什么是反比例函数？', 'at': '2026-12-01T10:00:00Z'},
        })['entry']
        eid = entry['id']
        self.assertEqual(entry['sourceState'], 'valid')
        self.assertEqual([t['id'] for t in entry['tags']], [tag['id']])
        self.assertEqual(base64.b64decode(self.studio.get_asset(asset_id)['data']), raw_bytes)
        moved = trash.move_legacy(self.store, self.studio, kind='notebook', source_id=eid, now=self.now)
        item = moved['item']
        raw = self.store.get(KIND_ITEM, item['id'])
        self.assertEqual(item['sourceKind'], 'notebook')
        self.assertTrue(raw['legacyTrashed'])
        self.assertEqual(raw['snapshot']['blocks'], 2)
        self.assertEqual(raw['payload']['entry']['id'], eid)
        with self.assertRaises(StudioNotFound):
            self.studio.get_entry(eid)
        self.assertEqual(self.studio.list_entries({})['items'], [])
        # 图片资源与引用仍留在旧库（软删除不搬走、不删除）
        self.assertEqual(base64.b64decode(self.studio.get_asset(asset_id)['data']), raw_bytes)
        self.assertEqual(self.studio.asset_usage(asset_id), 1)
        state = self.studio.legacy_state('notebook', eid)
        self.assertTrue(state['exists'])
        self.assertTrue(state['trashed'])
        self.assertEqual(state['trashId'], item['id'])
        result = trash.restore(self.store, item['id'], studio=self.studio, now=self.now + timedelta(minutes=1))
        self.assertEqual(result['restoreKind'], 'notebook')
        self.assertEqual(result['restoredId'], eid)
        self.assertEqual(result['restoredTo'], 'studio')
        self.assertTrue(result['editable'])
        restored = self.studio.get_entry(eid)['entry']
        self.assertEqual(restored['id'], eid)
        self.assertEqual(restored['blocks'][0], {'type': 'text', 'text': '整理本：一次函数笔记'})
        self.assertEqual(restored['blocks'][1]['type'], 'image')
        self.assertEqual(restored['blocks'][1]['assetId'], asset_id)
        self.assertEqual(restored['plainText'], '整理本：一次函数笔记\n\n函数图象')
        self.assertEqual(restored['note'], '初版备注')
        self.assertEqual(restored['topic'], '函数')
        self.assertEqual(restored['mastery'], 'understood')
        self.assertEqual([t['id'] for t in restored['tags']], [tag['id']])
        self.assertEqual(restored['source']['sessionId'], sid)
        self.assertEqual(restored['source']['turnId'], turn['id'])
        self.assertEqual(restored['source']['messageId'], mid)
        self.assertEqual(restored['sourceState'], 'valid')
        self.assertEqual(base64.b64decode(self.studio.get_asset(asset_id)['data']), raw_bytes)
        self.assertEqual(self.studio.asset_usage(asset_id), 1)
        # 恢复后可继续编辑：改备注与正文，图片引用与来源保持不变
        edited = self.studio.patch_entry(eid, {
            'note': '恢复后继续编辑',
            'blocks': [{'type': 'text', 'text': '整理本：一次函数笔记（已编辑）'}, image],
        })['entry']
        self.assertEqual(edited['note'], '恢复后继续编辑')
        self.assertEqual(edited['blocks'][0]['text'], '整理本：一次函数笔记（已编辑）')
        self.assertEqual(edited['blocks'][1]['assetId'], asset_id)
        self.assertEqual(edited['sourceState'], 'valid')
        self.assertEqual(self.studio.asset_usage(asset_id), 1)
        self.assertEqual(self.store.list(KIND_ITEM), [])
        self.assertEqual(self.store.list(KIND_RESTORED), [])

    def test_legacy_more_than_50_pages_captured_without_truncation(self):
        sid = self._session('超长会话：101 轮')
        turns = [self._turn(sid, f'第{i}问：请解释函数性质', f'第{i}答：函数性质说明。') for i in range(1, 102)]
        ids = [t['id'] for t in turns]
        originals = self.studio.session_turns
        pages_requested = []

        def counting(session_id, page=None, page_size=None):
            pages_requested.append((page, page_size))
            return originals(session_id, page=page, page_size=page_size)

        self.studio.session_turns = counting
        try:
            with mock.patch.object(trash, 'LEGACY_PAGE_SIZE', 2):
                moved = trash.move_legacy(self.store, self.studio, kind='session', source_id=sid, now=self.now)
        finally:
            self.studio.session_turns = originals
        # 51 页（101 条 / 每页 2）全部抓取，没有被截断到 50 页
        self.assertEqual(len(pages_requested), 51)
        self.assertEqual([p for p, _ in pages_requested], list(range(1, 52)))
        item = moved['item']
        raw = self.store.get(KIND_ITEM, item['id'])
        self.assertEqual(raw['snapshot']['turns'], 101)
        self.assertEqual(raw['snapshot']['turnTotal'], 101)
        self.assertEqual(len(raw['payload']['turns']), 101)
        self.assertEqual([t['id'] for t in raw['payload']['turns']], ids)
        self.assertEqual([t['ordinal'] for t in raw['payload']['turns']], list(range(1, 102)))
        with self.assertRaises(StudioNotFound):
            self.studio.get_session(sid)
        # 恢复后原顺序完整可读，分页继续可用
        trash.restore(self.store, item['id'], studio=self.studio, now=self.now + timedelta(minutes=1))
        newer = self.studio.session_turns(sid, page=1, page_size=100)
        older = self.studio.session_turns(sid, page=2, page_size=100)
        self.assertEqual(older['total'], 101)
        self.assertTrue(newer['hasMore'])
        self.assertFalse(older['hasMore'])
        self.assertEqual([t['id'] for t in older['items']] + [t['id'] for t in newer['items']], ids)
        self.assertEqual(newer['items'][-1]['assistantMessage']['content'], '第101答：函数性质说明。')
        self.assertEqual(older['items'][0]['userMessage']['content'], '第1问：请解释函数性质')
        # 抓取中途出现异常：绝不删除原会话，回收站不留下半成品
        def explode(session_id, page=None, page_size=None):
            if page == 51:
                raise RuntimeError('legacy paging interrupted')
            return originals(session_id, page=page, page_size=page_size)

        self.studio.session_turns = explode
        try:
            with mock.patch.object(trash, 'LEGACY_PAGE_SIZE', 2):
                with self.assertRaises(RuntimeError):
                    trash.move_legacy(self.store, self.studio, kind='session', source_id=sid, now=self.now)
        finally:
            self.studio.session_turns = originals
        self.assertEqual(self.studio.get_session(sid)['turnTotal'], 101)
        self.assertFalse(self.studio.legacy_state('session', sid)['trashed'])
        self.assertEqual(self.store.list(KIND_ITEM), [])
        self.assertEqual(self.store.list(KIND_MARK), [])

    def test_truncated_or_inconsistent_paging_refuses_move_and_keeps_everything(self):
        sid = self._session('分页异常会话')
        turns = [self._turn(sid, f'第{i}问', f'第{i}答') for i in range(1, 6)]
        ids = [t['id'] for t in turns]
        originals = self.studio.session_turns

        def refused(label, factory, page_size=None):
            wrapper = factory(originals)
            self.studio.session_turns = wrapper
            try:
                ctx_patch = mock.patch.object(trash, 'LEGACY_PAGE_SIZE', page_size) if page_size else mock.patch.object(trash, 'LEGACY_PAGE_SIZE', 100)
                with ctx_patch:
                    with self.assertRaises(Round2Unavailable, msg=label) as ctx:
                        trash.move_legacy(self.store, self.studio, kind='session', source_id=sid, now=self.now)
            finally:
                self.studio.session_turns = originals
            self.assertIn('未删除', ctx.exception.message, label)
            payload = self.studio.get_session(sid)
            self.assertEqual(payload['turnTotal'], 5, label)
            self.assertEqual([t['id'] for t in payload['turns']], ids, label)
            state = self.studio.legacy_state('session', sid)
            self.assertTrue(state['exists'], label)
            self.assertFalse(state['trashed'], label)
            self.assertEqual(self.store.list(KIND_ITEM), [], label)
            self.assertEqual(self.store.list(KIND_MARK), [], label)
            self.assertEqual(self.store.list(KIND_AUDIT), [], label)

        def always_more(orig):
            def wrap(session_id, page=None, page_size=None):
                out = orig(session_id, page=page, page_size=page_size)
                out['hasMore'] = True
                return out
            return wrap

        def early_stop(orig):
            def wrap(session_id, page=None, page_size=None):
                out = orig(session_id, page=page, page_size=page_size)
                if page == 1:
                    out['hasMore'] = False
                return out
            return wrap

        def wrong_total(orig):
            def wrap(session_id, page=None, page_size=None):
                out = orig(session_id, page=page, page_size=page_size)
                out['total'] = 4
                return out
            return wrap

        def duplicate_ids(orig):
            def wrap(session_id, page=None, page_size=None):
                out = orig(session_id, page=page, page_size=page_size)
                if page == 2:
                    out['items'] = [out['items'][0], dict(out['items'][0])]
                return out
            return wrap

        def missing_id(orig):
            def wrap(session_id, page=None, page_size=None):
                out = orig(session_id, page=page, page_size=page_size)
                if page == 1:
                    out['items'] = [{'noId': True}, out['items'][1]]
                return out
            return wrap

        def non_list(orig):
            def wrap(session_id, page=None, page_size=None):
                out = orig(session_id, page=page, page_size=page_size)
                out['items'] = {'not': 'a list'}
                return out
            return wrap

        refused('hasMore 始终为真', always_more)
        refused('下一页提前结束', early_stop, page_size=2)
        refused('分页 total 不一致', wrong_total)
        refused('轮次 id 重复', duplicate_ids, page_size=2)
        refused('轮次缺少 id', missing_id)
        refused('items 非列表', non_list)

    def test_legacy_soft_delete_failure_compensates_and_keeps_source(self):
        sid = self._session('软删除失败会话')
        t1 = self._turn(sid, '问题一', '回答一')
        entry = self._entry()
        eid = entry['id']
        original_session = self.studio.trash_session

        def broken_session(source_id, *, trash_id=None):
            raise StudioUnavailable('旧库忙')

        self.studio.trash_session = broken_session
        try:
            with self.assertRaises(Round2Unavailable) as ctx:
                trash.move_legacy(self.store, self.studio, kind='session', source_id=sid, now=self.now)
        finally:
            self.studio.trash_session = original_session
        self.assertIn('原内容未删除', ctx.exception.message)
        self.assertEqual(self.store.list(KIND_ITEM), [])
        self.assertEqual(self.store.list(KIND_MARK), [])
        state = self.studio.legacy_state('session', sid)
        self.assertTrue(state['exists'])
        self.assertFalse(state['trashed'])
        self.assertEqual(self.studio.get_session(sid)['turnTotal'], 1)
        self.assertEqual(self.studio.get_session(sid)['turns'][0]['id'], t1['id'])

        original_entry = self.studio.trash_entry

        def broken_entry(source_id, *, trash_id=None):
            raise RuntimeError('旧库意外错误')

        self.studio.trash_entry = broken_entry
        try:
            with self.assertRaises(Round2Unavailable) as ctx:
                trash.move_legacy(self.store, self.studio, kind='notebook', source_id=eid, now=self.now)
        finally:
            self.studio.trash_entry = original_entry
        self.assertIn('原内容未删除', ctx.exception.message)
        self.assertEqual(self.store.list(KIND_ITEM), [])
        self.assertEqual(self.store.list(KIND_MARK), [])
        self.assertTrue(self.studio.legacy_state('notebook', eid)['exists'])
        self.assertFalse(self.studio.legacy_state('notebook', eid)['trashed'])
        self.assertEqual(self.studio.get_entry(eid)['entry']['blocks'][0]['text'], '整理本：一次函数笔记')
        self.assertTrue(any(audit.get('action') == 'move_compensated'
                            for audit in self.store.list(KIND_AUDIT)))
        # 补偿后仍可正常移入与恢复
        moved = trash.move_legacy(self.store, self.studio, kind='session', source_id=sid, now=self.now)
        self.assertFalse(moved['alreadyTrashed'])
        self.assertTrue(self.store.get(KIND_ITEM, moved['item']['id'])['legacyTrashed'])
        restored = trash.restore(self.store, moved['item']['id'], studio=self.studio, now=self.now + timedelta(minutes=1))
        self.assertEqual(restored['restoredId'], sid)
        self.assertEqual(self.studio.get_session(sid)['turns'][0]['id'], t1['id'])

    def test_compat_legacy_copies_hidden_while_trashed_revived_on_restore_and_purged_on_purge(self):
        sid = self._session('兼容副本会话')
        self._turn(sid, '问题一', '回答一')
        entry = self._entry()
        eid = entry['id']
        snapshot = compat.capture_legacy(self.studio, role='student', username='student', now=self.now)
        imported = compat.import_snapshot(self.store, snapshot, now=self.now)
        self.assertEqual(imported['stats']['created'], 3)  # session + turn + notebook
        self.store.put('legacy', 'lg_unrelated', {
            'kind': 'legacy', 'id': 'lg_unrelated', 'legacyKind': 'memory', 'legacyId': 'mem_unrelated',
            'data': {'text': '无关旧记忆'}, 'missingFields': [], 'readOnly': True})
        docs = self.store.list('legacy')
        session_doc = next(d for d in docs if d['legacyKind'] == 'session' and d['legacyId'] == sid)
        turn_doc = next(d for d in docs if d['legacyKind'] == 'turn')
        notebook_doc = next(d for d in docs if d['legacyKind'] == 'notebook' and d['legacyId'] == eid)
        keys = {(i['kind'], i['legacyId']) for i in compat.list_legacy(self.store)['items']}
        self.assertIn(('session', sid), keys)
        self.assertIn(('turn', turn_doc['legacyId']), keys)
        self.assertIn(('notebook', eid), keys)

        moved = trash.move_legacy(self.store, self.studio, kind='session', source_id=sid, now=self.now)
        listing = compat.list_legacy(self.store)
        keys = {(i['kind'], i['legacyId']) for i in listing['items']}
        self.assertNotIn(('session', sid), keys)
        self.assertFalse(any(i['kind'] == 'turn' for i in listing['items']))
        self.assertNotIn('session', listing['kinds'])
        self.assertIn(('notebook', eid), keys)
        self.assertIn('memory', listing['kinds'])
        with self.assertRaises(Round2NotFound):
            compat.get_legacy(self.store, session_doc['id'])
        with self.assertRaises(Round2NotFound):
            compat.get_legacy(self.store, turn_doc['id'])
        self.assertNotIn('session', compat.legacy_status(self.store)['byKind'])

        trash.restore(self.store, moved['item']['id'], studio=self.studio, now=self.now + timedelta(minutes=1))
        listing = compat.list_legacy(self.store)
        keys = {(i['kind'], i['legacyId']) for i in listing['items']}
        self.assertIn(('session', sid), keys)
        self.assertIn(('turn', turn_doc['legacyId']), keys)
        self.assertEqual(compat.get_legacy(self.store, session_doc['id'])['legacyId'], sid)
        self.assertEqual(compat.legacy_status(self.store)['byKind'].get('session'), 1)
        self.assertEqual(compat.legacy_status(self.store)['byKind'].get('turn'), 1)

        # 再次移入并彻底删除：旧会话、兼容副本全部物理消失；无关兼容副本保留
        moved = trash.move_legacy(self.store, self.studio, kind='session', source_id=sid, now=self.now + timedelta(minutes=2))
        result = trash.purge(self.store, moved['item']['id'], studio=self.studio, now=self.now + timedelta(minutes=3))
        self.assertTrue(result['purged'])
        self.assertEqual(result['removedLegacyCopies'], 2)
        self.assertIsNone(self.store.get('legacy', session_doc['id']))
        self.assertIsNone(self.store.get('legacy', turn_doc['id']))
        with self.assertRaises(Round2NotFound):
            compat.get_legacy(self.store, session_doc['id'])
        with self.assertRaises(StudioNotFound):
            self.studio.get_session(sid)
        self.assertFalse(self.studio.legacy_state('session', sid)['exists'])
        # 会话与轮次兼容副本物理消失；整理本副本仍随在用整理本保留
        self.assertEqual(sorted(d['id'] for d in self.store.list('legacy')),
                         sorted([notebook_doc['id'], 'lg_unrelated']))

        moved_n = trash.move_legacy(self.store, self.studio, kind='notebook', source_id=eid, now=self.now + timedelta(minutes=4))
        keys = {(i['kind'], i['legacyId']) for i in compat.list_legacy(self.store)['items']}
        self.assertNotIn(('notebook', eid), keys)
        result_n = trash.purge(self.store, moved_n['item']['id'], studio=self.studio,
                               now=self.now + timedelta(minutes=5))
        self.assertEqual(result_n['removedLegacyCopies'], 1)
        self.assertIsNone(self.store.get('legacy', notebook_doc['id']))
        with self.assertRaises(StudioNotFound):
            self.studio.get_entry(eid)
        self.assertEqual([d['id'] for d in self.store.list('legacy')], ['lg_unrelated'])
        self.assertEqual([i['legacyId'] for i in compat.list_legacy(self.store)['items']], ['mem_unrelated'])
        self.assertEqual(list_restored(self.store)['items'], [])

    def test_cleanup_expired_rolls_back_on_studio_failure_and_retries(self):
        s1 = self._session('到期会话一')
        s2 = self._session('到期会话二')
        self._turn(s1, '问题一', '回答一')
        self._turn(s2, '问题二', '回答二')
        entry = self._entry()
        eid = entry['id']
        snapshot = compat.capture_legacy(self.studio, role='student', username='student', now=self.now)
        compat.import_snapshot(self.store, snapshot, now=self.now)
        self.store.put('artifact', 'a_exp', {'id': 'a_exp', 'title': '到期资料', 'body': '第二轮自有资料正文'})
        trash.move_to_trash(self.store, source_kind='artifact', source_id='a_exp', now=self.now)
        moved_s1 = trash.move_legacy(self.store, self.studio, kind='session', source_id=s1, now=self.now)['item']
        moved_s2 = trash.move_legacy(self.store, self.studio, kind='session', source_id=s2, now=self.now)['item']
        moved_n = trash.move_legacy(self.store, self.studio, kind='notebook', source_id=eid, now=self.now)['item']
        all_ids = sorted(i['id'] for i in self.store.list(KIND_ITEM))
        self.assertEqual(len(all_ids), 4)
        legacy_sessions = [i for i in self.store.list(KIND_ITEM)
                           if i.get('legacy') and i['sourceKind'] == 'session']
        self.assertEqual([i['sourceId'] for i in legacy_sessions], [s1, s2])
        # 在旧库会话库上制造“删除第二条会话时失败”，验证整批旧库删除与 round2 清理一起回滚
        sessions_db = self.studio.sessions_path
        conn = sqlite3.connect(str(sessions_db), timeout=10)
        try:
            assert s2.isalnum(), 'session id must be safe to inline in the trigger literal'
            conn.execute(
                "CREATE TRIGGER round2_fail_second BEFORE DELETE ON sessions "
                f"WHEN OLD.id='{s2}' BEGIN SELECT RAISE(ABORT, 'simulated cleanup failure'); END")
            conn.commit()
        finally:
            conn.close()
        later = self.now + timedelta(days=31)
        with self.assertRaises(Round2Unavailable) as ctx:
            trash.cleanup_expired(self.store, now=later, studio=self.studio)
        self.assertEqual(ctx.exception.message, '旧库内容清理未完成，回收站条目仍保留，请稍后重试。')
        # round2 侧完全回滚：条目、标记、兼容副本、旧库内容全部保持清理前状态
        self.assertEqual(sorted(i['id'] for i in self.store.list(KIND_ITEM)), all_ids)
        self.assertEqual(len(self.store.list(KIND_MARK)), 4)
        self.assertEqual(self.store.list(KIND_PURGED), [])
        held_artifacts = [i for i in self.store.list(KIND_ITEM) if i['sourceKind'] == 'artifact']
        self.assertEqual(len(held_artifacts), 1)
        self.assertEqual(held_artifacts[0]['payload']['body'], '第二轮自有资料正文')
        for sid in (s1, s2):
            state = self.studio.legacy_state('session', sid)
            self.assertTrue(state['exists'], sid)
            self.assertTrue(state['trashed'], sid)
            with self.assertRaises(StudioNotFound):
                self.studio.get_session(sid)
            self.assertTrue(self.studio.legacy_state('session', sid)['exists'])
        self.assertTrue(self.studio.legacy_state('notebook', eid)['exists'])
        self.assertTrue(self.studio.legacy_state('notebook', eid)['trashed'])
        self.assertEqual(len([d for d in self.store.list('legacy') if d.get('legacyKind') in ('session', 'turn', 'notebook')]), 5)
        keys = {(i['kind'], i['legacyId']) for i in compat.list_legacy(self.store)['items']}
        self.assertNotIn(('session', s1), keys)
        self.assertNotIn(('session', s2), keys)
        self.assertNotIn(('notebook', eid), keys)
        # 移除故障后重试：一次清理全部成功，旧库原记录、图片/条目与兼容副本都彻底清除
        conn = sqlite3.connect(str(sessions_db), timeout=10)
        try:
            conn.execute('DROP TRIGGER round2_fail_second')
            conn.commit()
        finally:
            conn.close()
        cleaned = trash.cleanup_expired(self.store, now=later, studio=self.studio)
        self.assertEqual(len(cleaned), 4)
        self.assertTrue(all(r['reason'] == 'expired' for r in cleaned))
        self.assertEqual(self.store.list(KIND_ITEM), [])
        self.assertEqual(self.store.list(KIND_MARK), [])
        self.assertEqual([i for i in self.store.list(KIND_ITEM) if i['sourceKind'] == 'artifact'], [])
        for sid in (s1, s2):
            state = self.studio.legacy_state('session', sid)
            self.assertFalse(state['exists'], sid)
            self.assertFalse(state['trashed'], sid)
            with self.assertRaises(StudioNotFound):
                self.studio.get_session(sid)
            self.assertEqual(self.studio.list_sessions()['items'], [])
        state = self.studio.legacy_state('notebook', eid)
        self.assertFalse(state['exists'])
        self.assertFalse(state['trashed'])
        with self.assertRaises(StudioNotFound):
            self.studio.get_entry(eid)
        self.assertEqual([d for d in self.store.list('legacy')], [])
        self.assertEqual(compat.list_legacy(self.store)['items'], [])
        self.assertEqual(trash.list_restored(self.store)['items'] if hasattr(trash, 'list_restored') else [], [])


class StudioDeleteEntryRouteTests(unittest.TestCase):
    """原桌面删除入口（DELETE /studio/...）接入回收站：真实 StudioStore + 真实 FastAPI 路由。"""

    def setUp(self):
        self.root = temp_root(self)
        self.store = make_store(self.root)
        self.studio = StudioStore(self.root, username='student', salt=b'trash-route-salt-01', role='student')
        self.app = FastAPI()
        round2_http.install_error_handler(self.app)

        @self.app.exception_handler(StudioError)
        async def _studio_error(request, exc):
            return JSONResponse({'detail': exc.message}, status_code=exc.status,
                                headers={'Cache-Control': 'no-store'})

        round2_routes.add_round2_routes(self.app, lambda request: self.store,
                                        studio_scope=lambda request: self.studio)

        def delete_hook(request, kind, source_id):
            return trash.move_legacy(self.store, self.studio, kind=kind, source_id=source_id)

        add_studio_routes(self.app, lambda request: self.studio, delete_hook=delete_hook)

    def _client(self):
        return httpx.AsyncClient(transport=httpx.ASGITransport(app=self.app), base_url='http://round2.test')

    def test_desktop_session_and_entry_delete_go_through_trash_and_restore_editable(self):
        async def run():
            sid = self.studio.create_session({'title': '桌面旧会话'})['session']['id']
            turn = self.studio.start_turn(sid, {'action': 'coach', 'prompt': '桌面提问'})['turn']
            self.studio.complete_turn(turn['id'], answer='桌面回答')
            entry = self.studio.create_entry({'blocks': [{'type': 'text', 'text': '桌面整理本'}],
                                              'subject': '数学', 'topic': '函数'})['entry']
            eid = entry['id']
            async with self._client() as client:
                r = await client.get('/round2/trash')
                self.assertEqual(r.status_code, 200, r.text)
                self.assertEqual(r.json()['total'], 0)

                # 原桌面会话删除：进入回收站、旧库软删除不可见
                r = await client.delete(f'/studio/sessions/{sid}')
                self.assertEqual(r.status_code, 200, r.text)
                body = r.json()
                self.assertTrue(body['deleted'])
                trash_id = body['item']['id']
                self.assertEqual(body['item']['sourceKind'], 'session')
                self.assertEqual(body['item']['sourceId'], sid)
                self.assertTrue(body['item']['legacy'])
                self.assertTrue(self.store.get(KIND_ITEM, trash_id)['legacyTrashed'])
                self.assertEqual(body['item']['restoreKind'], 'session')
                r = await client.get(f'/studio/sessions/{sid}')
                self.assertEqual(r.status_code, 404, r.text)
                r = await client.get('/studio/sessions')
                self.assertEqual(r.status_code, 200, r.text)
                self.assertEqual(r.json()['items'], [])
                r = await client.get('/round2/trash')
                self.assertEqual(r.json()['total'], 1)
                self.assertEqual(r.json()['items'][0]['id'], trash_id)

                # 回收站恢复：回原库原位、稳定 ID、可继续编辑
                r = await client.post(f'/round2/trash/{trash_id}/restore')
                self.assertEqual(r.status_code, 200, r.text)
                restored = r.json()
                self.assertTrue(restored['restored'])
                self.assertEqual(restored['restoreKind'], 'session')
                self.assertEqual(restored['restoredId'], sid)
                self.assertEqual(restored['restoredTo'], 'studio')
                self.assertTrue(restored['editable'])
                r = await client.get(f'/studio/sessions/{sid}')
                self.assertEqual(r.status_code, 200, r.text)
                self.assertEqual(r.json()['turns'][0]['id'], turn['id'])
                r = await client.patch(f'/studio/sessions/{sid}', json={'title': '恢复后改名'})
                self.assertEqual(r.status_code, 200, r.text)
                self.assertEqual(r.json()['session']['title'], '恢复后改名')

                # 原桌面整理本删除：进入回收站、旧库软删除不可见
                r = await client.delete(f'/studio/notebook/entries/{eid}')
                self.assertEqual(r.status_code, 200, r.text)
                entry_body = r.json()
                self.assertTrue(entry_body['deleted'])
                entry_trash_id = entry_body['item']['id']
                self.assertEqual(entry_body['item']['sourceKind'], 'notebook')
                self.assertEqual(entry_body['item']['sourceId'], eid)
                r = await client.get(f'/studio/notebook/entries/{eid}')
                self.assertEqual(r.status_code, 404, r.text)
                r = await client.get('/round2/trash')
                self.assertEqual(r.json()['total'], 1)
                self.assertEqual(r.json()['items'][0]['sourceKind'], 'notebook')
                r = await client.post(f'/round2/trash/{entry_trash_id}/restore')
                self.assertEqual(r.status_code, 200, r.text)
                self.assertEqual(r.json()['restoredId'], eid)
                self.assertTrue(r.json()['editable'])
                r = await client.get(f'/studio/notebook/entries/{eid}')
                self.assertEqual(r.status_code, 200, r.text)
                self.assertEqual(r.json()['entry']['blocks'][0]['text'], '桌面整理本')
                r = await client.patch(f'/studio/notebook/entries/{eid}',
                                       json={'blocks': [{'type': 'text', 'text': '恢复后继续编辑'}]})
                self.assertEqual(r.status_code, 200, r.text)
                self.assertEqual(r.json()['entry']['blocks'][0]['text'], '恢复后继续编辑')
                r = await client.get('/round2/trash')
                self.assertEqual(r.json()['total'], 0)
                r = await client.get('/round2/trash/restored')
                self.assertEqual(r.status_code, 200, r.text)
                self.assertEqual(r.json()['items'], [])

        asyncio.run(run())

    def test_desktop_entry_delete_survives_purge_and_isolates_accounts(self):
        async def run():
            sid = self.studio.create_session({'title': '将被彻底删除的旧会话'})['session']['id']
            self.studio.start_turn(sid, {'action': 'coach', 'prompt': '会被清除'})
            entry = self.studio.create_entry({'blocks': [{'type': 'text', 'text': '会被清除的整理本'}],
                                              'subject': '数学'})['entry']
            eid = entry['id']
            # 第二账户（独立根目录/独立旧库）不能看到第一账户的任何内容与回收站
            other_root = self.root / 'other-account'
            other_root.mkdir(parents=True, exist_ok=True)
            other_store = make_store(other_root, username='bob', salt=b'trash-other-salt-01')
            other_studio = StudioStore(other_root, username='bob', salt=b'trash-other-salt-01', role='student')
            other_sid = other_studio.create_session({'title': '另一个账户的会话'})['session']['id']
            async with self._client() as client:
                r = await client.delete(f'/studio/sessions/{sid}')
                self.assertEqual(r.status_code, 200, r.text)
                trash_id = r.json()['item']['id']
                r = await client.post(f'/round2/trash/{trash_id}/purge')
                self.assertEqual(r.status_code, 200, r.text)
                self.assertTrue(r.json()['purged'])
                r = await client.get('/round2/trash')
                self.assertEqual(r.json()['total'], 0)
                r = await client.get(f'/studio/sessions/{sid}')
                self.assertEqual(r.status_code, 404)
                self.assertEqual(self.studio.legacy_state('session', sid)['exists'], False)
                r = await client.post(f'/round2/trash/{trash_id}/restore')
                self.assertEqual(r.status_code, 404, r.text)

                r = await client.delete(f'/studio/notebook/entries/{eid}')
                self.assertEqual(r.status_code, 200, r.text)
                entry_trash_id = r.json()['item']['id']
                r = await client.post(f'/round2/trash/{entry_trash_id}/purge')
                self.assertEqual(r.status_code, 200, r.text)
                r = await client.get(f'/studio/notebook/entries/{eid}')
                self.assertEqual(r.status_code, 404)
                r = await client.get('/round2/trash')
                self.assertEqual(r.json()['total'], 0)

                # 第二账户：独立回收站与旧库互不可见
                r = await client.get('/round2/trash')
                self.assertEqual(r.json()['total'], 0)
                self.assertEqual(other_store.list(KIND_ITEM), [])
                self.assertFalse(other_studio.legacy_state('session', other_sid)['trashed'])
                self.assertEqual(other_studio.get_session(other_sid)['session']['title'], '另一个账户的会话')
                with self.assertRaises(StudioNotFound):
                    other_studio.get_session(sid)

        asyncio.run(run())


if __name__ == '__main__':
    unittest.main()
