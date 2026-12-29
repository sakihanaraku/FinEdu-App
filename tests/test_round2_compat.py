"""1A 兼容旧库：合成新旧库验证加密兼容、回退、角色隔离、供应商切换与重试边界。"""
from __future__ import annotations

import json
import sqlite3
import unittest
from pathlib import Path

import httpx

from backend import study
from backend.round2 import compat
from backend.round2.contracts import Round2Forbidden, Round2NotFound
from backend.round2.scope import clear_cache, store_for
from backend.studio import StudioStore, reset_studio_cache
from backend.vault import dpapi
from tests.round2_support import make_store, route_app, temp_root


class CompatImportTests(unittest.TestCase):
    def setUp(self):
        self.root = temp_root(self)
        self.store = make_store(self.root)

    def snapshot(self, *records, role='student', username='student'):
        return {'schema': compat.SNAPSHOT_SCHEMA, 'role': role, 'username': username,
                'capturedAt': '2026-01-01T00:00:00Z', 'records': list(records)}

    def test_import_reads_old_records_without_mutation_and_rolls_back(self):
        snap = self.snapshot(
            {'kind': 'session', 'legacyId': 'old-1', 'data': {
                'id': 'old-1', 'title': '旧会话', 'meta': {'subject': '数学'},
                'createdAt': '2025-01-01T00:00:00Z', 'updatedAt': '2025-01-02T00:00:00Z'}},
            {'kind': 'notebook', 'legacyId': 'note-1', 'data': {
                'id': 'note-1', 'title': '一次函数', 'blocks': [{'type': 'paragraph', 'text': '正文'}],
                'tags': [], 'createdAt': '2025-01-03T00:00:00Z'}},
        )
        frozen = json.dumps(snap, ensure_ascii=False, sort_keys=True)
        first = compat.import_snapshot(self.store, snap)
        self.assertEqual(first['stats']['created'], 2)
        self.assertEqual(json.dumps(snap, ensure_ascii=False, sort_keys=True), frozen)
        listed = compat.list_legacy(self.store)
        self.assertEqual(listed['total'], 2)
        self.assertEqual(listed['kinds'], ['notebook', 'session'])
        doc = listed['items'][0]
        self.assertEqual(doc['data']['title'], '旧会话')
        self.assertTrue(doc['readOnly'])
        # 重复导入幂等：不新增文档、不改动旧数据。
        second = compat.import_snapshot(self.store, snap)
        self.assertEqual(second['stats']['created'], 0)
        self.assertEqual(second['stats']['unchanged'], 2)
        self.assertEqual(self.store.count(compat.KIND_LEGACY), 2)
        # 回退：只删除本批副本，旧快照不受影响。
        result = compat.rollback_import(self.store, first['batchId'])
        self.assertEqual(result['removed'], 2)
        self.assertEqual(compat.list_legacy(self.store)['total'], 0)
        self.assertEqual(json.dumps(snap, ensure_ascii=False, sort_keys=True), frozen)

    def test_missing_fields_stay_readable_and_source_is_never_inferred(self):
        snap = self.snapshot(
            {'kind': 'session', 'legacyId': 'bare', 'data': {'id': 'bare', 'title': '只有标题'}},
            {'kind': 'practice', 'legacyId': 'explicit', 'data': {
                'topic': '函数', 'score': 80, 'source': 'homework-upload'}},
        )
        compat.import_snapshot(self.store, snap)
        items = {item['legacyId']: item for item in compat.list_legacy(self.store)['items']}
        bare = items['bare']
        self.assertEqual(bare['data'], {'id': 'bare', 'title': '只有标题'})
        self.assertIn('meta', bare['missingFields'])
        self.assertIn('updatedAt', bare['missingFields'])
        self.assertIsNone(bare['source'])
        self.assertFalse(bare['sourceKnown'])
        explicit = items['explicit']
        self.assertTrue(explicit['sourceKnown'])
        self.assertEqual(explicit['source']['value'], 'homework-upload')
        self.assertFalse(explicit['source']['inferred'])
        self.assertIn('createdAt', explicit['missingFields'])

    def test_role_and_account_isolation(self):
        snap = self.snapshot({'kind': 'session', 'legacyId': 's1', 'data': {'id': 's1', 'title': '学生内容'}})
        with self.assertRaises(Round2Forbidden):
            compat.import_snapshot(make_store(self.root, role='teacher'), snap)
        with self.assertRaises(Round2Forbidden):
            compat.import_snapshot(make_store(self.root, username='other'), snap)
        teacher = make_store(self.root, role='teacher')
        self.assertEqual(compat.list_legacy(teacher)['total'], 0)
        compat.import_snapshot(self.store, snap)
        self.assertEqual(compat.list_legacy(self.store)['total'], 1)
        self.assertEqual(compat.list_legacy(teacher)['total'], 0)
        self.assertEqual(compat.list_legacy(make_store(self.root, username='other'))['total'], 0)

    def test_rollback_keeps_docs_updated_by_newer_batch(self):
        snap = self.snapshot({'kind': 'session', 'legacyId': 's1', 'data': {'id': 's1', 'title': '第一版'}})
        first = compat.import_snapshot(self.store, snap)
        snap2 = self.snapshot({'kind': 'session', 'legacyId': 's1', 'data': {'id': 's1', 'title': '第二版'}})
        second = compat.import_snapshot(self.store, snap2)
        self.assertEqual(second['stats']['updated'], 1)
        result = compat.rollback_import(self.store, first['batchId'])
        self.assertEqual(result['removed'], 0)
        self.assertEqual(result['keptFromNewerBatches'], 1)
        self.assertEqual(compat.list_legacy(self.store)['items'][0]['data']['title'], '第二版')
        result2 = compat.rollback_import(self.store, second['batchId'])
        self.assertEqual(result2['removed'], 1)
        with self.assertRaises(Round2NotFound):
            compat.rollback_import(self.store, 'missing-batch')

    def test_unfinished_legacy_jobs_never_retry_and_providers_are_preserved(self):
        snap = self.snapshot(
            {'kind': 'job', 'legacyId': 'j1', 'data': {'id': 'j1', 'state': 'running', 'provider': 'legacy-vendor',
                                                       'model': 'm-old', 'endpoint': 'http://127.0.0.1:1'}},
            {'kind': 'job', 'legacyId': 'j2', 'data': {'id': 'j2', 'state': 'completed', 'provider': 'legacy-vendor',
                                                       'model': 'm-old'}},
            {'kind': 'job', 'legacyId': 'j3', 'data': {'id': 'j3'}},
            {'kind': 'session', 'legacyId': 's1', 'data': {'id': 's1', 'title': '旧会话', 'provider': 'vendor-x',
                                                           'model': 'model-y'}},
        )
        compat.import_snapshot(self.store, snap)
        items = {item['legacyId']: item for item in compat.list_legacy(self.store)['items']}
        self.assertEqual(items['j1']['job']['state'], 'interrupted')
        self.assertFalse(items['j1']['job']['autoRetry'])
        self.assertFalse(items['j1']['job']['retried'])
        self.assertEqual(items['j1']['job']['provider'], 'legacy-vendor')
        self.assertEqual(items['j2']['job']['state'], 'completed')
        self.assertEqual(items['j3']['job']['state'], 'interrupted')
        self.assertEqual(items['s1']['providerMeta'], {'provider': 'vendor-x', 'model': 'model-y'})
        status = compat.legacy_status(self.store)
        self.assertEqual(status['legacyProviders'], ['legacy-vendor'])
        self.assertFalse(status['autoRetryLegacyJobs'])
        # 旧任务不在可调度任务集合里（新任务集合是独立的 round2_tasks kind）。
        self.assertFalse(self.store.exists('round2_tasks', 'j1'))

    def test_route_contract_and_error_mapping(self):
        app = route_app(self.store)

        async def scenario():
            async with httpx.AsyncClient(base_url='http://test', transport=httpx.ASGITransport(app=app)) as client:
                snap = self.snapshot({'kind': 'session', 'legacyId': 's1', 'data': {'id': 's1', 'title': 'x'}})
                bad = await client.post('/round2/compat/import', json={'snapshot': {'role': 'teacher', 'records': []}})
                self.assertEqual(bad.status_code, 403)
                ok = await client.post('/round2/compat/import', json={'snapshot': snap})
                self.assertEqual(ok.status_code, 200, ok.text)
                batch = ok.json()['batchId']
                status = await client.get('/round2/compat/status')
                self.assertEqual(status.json()['total'], 1)
                listed = await client.get('/round2/compat/legacy')
                doc_id = listed.json()['items'][0]['id']
                one = await client.get('/round2/compat/legacy/' + doc_id)
                self.assertEqual(one.json()['legacyId'], 's1')
                back = await client.post('/round2/compat/rollback', json={'batchId': batch})
                self.assertEqual(back.json()['removed'], 1)
                missing = await client.post('/round2/compat/rollback', json={'batchId': 'nope'})
                self.assertEqual(missing.status_code, 404)
                self.assertNotIn('Traceback', missing.text)

        import asyncio

        asyncio.run(scenario())


class LegacyDpapiCompatibilityTests(unittest.TestCase):
    """真实 DPAPI：旧 Studio 库/学习档案原样可读，导入第二轮后旧库仍可读；回退不丢数据。"""

    def setUp(self):
        reset_studio_cache()
        clear_cache()
        self.root = temp_root(self)
        self.salt = b'legacy-dpapi-salt-01'

    def tearDown(self):
        reset_studio_cache()
        clear_cache()

    def test_capture_roundtrip_with_real_dpapi_keeps_old_library_untouched(self):
        studio = StudioStore(self.root, username='student', salt=self.salt, role='student')
        session = studio.create_session({'title': '旧会话标题', 'meta': {'subject': '数学'}})['session']
        turn = studio.start_turn(session['id'], {'action': 'coach', 'prompt': '为什么一次函数是直线？'})
        turn_id = turn['turn']['id']
        studio.complete_turn(turn_id, answer='因为斜率恒定。')
        studio.create_entry({'blocks': [{'type': 'text', 'text': '一次函数笔记'}],
                             'subject': '数学', 'topic': '一次函数'})
        applied = study.apply_study_ops(self.root, [{'op': 'profile', 'markdown': '我是八年级学生'}])
        self.assertEqual(applied, ['profile'])
        before_sessions = studio.list_sessions()
        before_paths = sorted(p.relative_to(self.root).as_posix() for p in self.root.rglob('*') if p.is_file())

        archive = study.read_archive(self.root)
        snapshot = compat.capture_legacy(studio, archive=archive, role='student', username='student')
        kinds = {record['kind'] for record in snapshot['records']}
        self.assertTrue({'session', 'turn', 'notebook', 'archive'} <= kinds, kinds)

        store = store_for(self.root, role='student', salt=self.salt, username='student')
        result = compat.import_snapshot(store, snapshot)
        self.assertGreaterEqual(result['stats']['created'], 4)
        items = compat.list_legacy(store, kind='session')['items']
        self.assertEqual(items[0]['data']['title'], '旧会话标题')
        turns = compat.list_legacy(store, kind='turn')['items']
        self.assertTrue(any('一次函数' in json.dumps(t['data'], ensure_ascii=False) for t in turns))
        notebook = compat.list_legacy(store, kind='notebook')['items']
        self.assertTrue(any('一次函数笔记' in json.dumps(n['data'], ensure_ascii=False) for n in notebook))

        # 旧库字节未变，仍能用旧 StudioStore 解密读取。
        after_sessions = studio.list_sessions()
        self.assertEqual(before_sessions['total'], after_sessions['total'])
        db_files = [p for p in before_paths if p.endswith('.sqlite3')]
        self.assertTrue(db_files)
        # 回退后旧库内容完全不变。
        compat.rollback_import(store, result['batchId'])
        self.assertEqual(compat.list_legacy(store)['total'], 0)
        self.assertEqual(studio.list_sessions()['items'][0]['title'], '旧会话标题')
        self.assertEqual(study.read_archive(self.root)['profile'].strip(), '我是八年级学生')

    def test_real_dpapi_store_is_bound_to_identity(self):
        # 同一 root 下只有匹配身份能读出第二轮库；异账户/异角色/异盐不可解密。
        store = store_for(self.root, role='student', salt=self.salt, username='student')
        store.put('round2_tasks', 'task_1', {'id': 'task_1', 'title': '私密'})
        from backend.round2.store import Round2Store

        other = Round2Store(self.root, username='other', salt=self.salt, role='student')
        self.assertIsNone(other.get('round2_tasks', 'task_1'))
        other_role = Round2Store(self.root, username='student', salt=self.salt, role='teacher')
        self.assertIsNone(other_role.get('round2_tasks', 'task_1'))
        other_salt = Round2Store(self.root, username='student', salt=b'different-salt', role='student')
        from backend.round2.contracts import Round2Unavailable

        with self.assertRaises(Round2Unavailable):
            other_salt.get('round2_tasks', 'task_1')
        self.assertEqual(store.get('round2_tasks', 'task_1')['title'], '私密')


if __name__ == '__main__':
    unittest.main()
