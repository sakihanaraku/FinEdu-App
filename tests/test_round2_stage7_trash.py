"""第 7 阶段回收站联动：项目/归档删除先入加密回收站，可恢复、冲突保护、到期/彻底删除。

仅使用隔离临时目录、虚构课题与测试替身加密器，不访问真实账户或模型。
"""
from __future__ import annotations

from datetime import timedelta

from test_round2_learning import Base
from round2_support import make_store

from backend.round2 import trash
from backend.round2.contracts import parse_iso
from backend.round2.learning import (K_ADAPTWORK, K_BINDING, K_DRAFT, K_GENTASK, K_ITEM,
                                     K_PROPOSAL, K_STAGE, K_VERSION)


class ProjectTrashTests(Base):
    def desktop(self, secret="桌面快照保密词·仅存于加密回收站"):
        return {'kind': 'desktop-project-v1', 'file': 'teaching-projects.json',
                'project': {'Id': 'desk-project-stage7', 'Title': secret, 'Subject': '数学',
                            'DesignDraft': '仅本机的教材分析', 'DesignConfirmed': False}}

    def move_project(self, store, body=None):
        return self.ok(store, 'POST', '/round2/outcomes/projects/p1/trash', json=body or {})

    def seed_project(self):
        s = self.store()
        v1 = self.v(s, 'p1', 'lesson', '函数教案（回收站专项）', '归档可见正文：真假判断甲乙', adopt=True)
        v2 = self.v(s, 'p1', 'exercise', '配套练习（回收站专项）', '练习正文：只由原项目保存')
        self.adopt(s, 'p1', v2['id'])
        self.draft(s, 'p1', '手改草稿第一行\n保留原段', 0)
        archive = self.ok(s, 'POST', '/round2/library/items',
                          json={'versionId': v1['id'], 'archive': True, 'favorite': True, 'tags': ['归档标签']})['item']
        favorite = self.ok(s, 'POST', '/round2/library/items',
                           json={'versionId': v2['id'], 'favorite': True})['item']
        # 让同一项目包还覆盖差异审阅、阶段绑定/确认、历史任务与适配工作稿；测试数据只落在临时库。
        s.put(K_PROPOSAL, 'proposal-p1', {'id': 'proposal-p1', 'projectId': 'p1', 'status': 'preview'})
        s.put(K_BINDING, 'p1', {'id': 'p1', 'projectId': 'p1', 'stages': {'exercise': {'mode': 'adopted'}}})
        s.put(K_STAGE, 'p1', {'id': 'p1', 'projectId': 'p1', 'stages': {'exercise': {'confirmed': True}}})
        s.put(K_GENTASK, 'task-p1-done', {'id': 'task-p1-done', 'projectId': 'p1', 'kind': 'lesson',
                                         'state': 'completed', 'versionId': v1['id'], 'targetNumber': 1})
        s.put(K_ADAPTWORK, 'adapt-p1', {'id': 'adapt-p1', 'projectId': 'p1', 'classId': 'c4',
                                       'content': '适配工作稿正文', 'revision': 3})
        return s, v1, v2, archive, favorite

    def test_project_bundle_move_hides_all_derived_content_and_preserves_archive(self):
        s, v1, v2, archive, favorite = self.seed_project()
        raw_archive = s.get(K_ITEM, archive['id'])
        desktop = self.desktop()
        moved = self.move_project(s, {'title': '函数教案（回收站专项）', 'desktopProject': desktop})
        self.assertFalse(moved['alreadyTrashed'])
        self.assertTrue(moved['trashId'].startswith('tr_'))
        self.assertEqual(moved['removedFavorites'], 1)
        self.assertEqual(moved['preservedArchives'], 1)
        self.assertEqual(moved['projectId'], 'p1')
        # 现行库不再有任何原项目内容；仅收藏入口已从索引与列表清理。
        self.assertEqual(self.ok(s, 'GET', '/round2/outcomes/projects/p1/versions')['total'], 0)
        self.assertEqual(self.ok(s, 'GET', '/round2/outcomes/projects/p1/draft')['exists'], False)
        self.assertEqual(self.ok(s, 'GET', '/round2/outcomes/projects/p1/adoptions')['lesson'], None)
        listed = self.ok(s, 'GET', '/round2/library/items?query=真假判断甲乙')
        self.assertEqual([i['id'] for i in listed['items']], [archive['id']])
        self.assertEqual(self.ok(s, 'GET', '/round2/library/items?query=练习正文')['total'], 0)
        self.assertNotIn(favorite['id'], str(self.ok(s, 'GET', '/round2/library/items')))
        self.err(s, 'POST', f"/round2/library/items/{favorite['id']}/reuse", 404)
        self.assertEqual(s.get(K_ITEM, favorite['id']), None)
        self.assertEqual(s.get(K_VERSION, v2['id']), None)
        for kind, doc_id in ((K_VERSION, v1['id']), (K_DRAFT, 'p1'), (K_PROPOSAL, 'proposal-p1'),
                             (K_BINDING, 'p1'), (K_STAGE, 'p1'), (K_GENTASK, 'task-p1-done'),
                             (K_ADAPTWORK, 'adapt-p1')):
            self.assertIsNone(s.get(kind, doc_id), f'{kind} must be hidden immediately')
        # 独立归档原文、标签、索引、收藏标记与关联字段全部保持原样。
        self.assertEqual(s.get(K_ITEM, archive['id']), raw_archive)
        self.assertIs(s.get(K_ITEM, archive['id']).get('favorite'), True)
        self.assertEqual(s.get(K_ITEM, archive['id']).get('sourceVersionId'), v1['id'])
        # 列表只返回定位字段，不返回客户端项目正文；只有原账户读取单条时才可取得快照。
        trash_list = self.ok(s, 'GET', '/round2/trash')
        self.assertEqual([i['id'] for i in trash_list['items']], [moved['trashId']])
        row = trash_list['items'][0]
        self.assertEqual(row['sourceKind'], 'outcome_project')
        self.assertTrue(row['hasClientPayload'])
        self.assertEqual(row['desktopFile'], 'teaching-projects.json')
        self.assertEqual(row['desktopProjectId'], 'desk-project-stage7')
        self.assertNotIn('桌面快照保密词', str(trash_list))
        self.assertNotIn('clientPayload', row)
        got = self.ok(s, 'GET', f"/round2/trash/{moved['trashId']}")
        self.assertEqual(got['clientPayload']['project']['Title'], '桌面快照保密词·仅存于加密回收站')
        # 重试幂等同一条目，不新增第二份、不重复删除。
        again = self.move_project(s, {'desktopProject': desktop})
        self.assertTrue(again['alreadyTrashed'])
        self.assertEqual(again['trashId'], moved['trashId'])
        self.assertEqual(again['removedFavorites'], 1)
        self.assertEqual(len(self.ok(s, 'GET', '/round2/trash')['items']), 1)
        # 回收站落盘内容为密文，不能从 SQLite 原文件读出正文或桌面快照。
        s.close()
        raw_db = b''.join(p.read_bytes() for p in s.path.parent.glob(s.path.name + '*'))
        for secret in ('真假判断甲乙', '手改草稿第一行', '桌面快照保密词', '适配工作稿正文'):
            self.assertNotIn(secret.encode('utf-8'), raw_db)

    def test_project_restore_same_ids_conflicts_are_non_destructive_and_idempotent(self):
        s, v1, v2, archive, favorite = self.seed_project()
        raw_archive = s.get(K_ITEM, archive['id'])
        desktop = self.desktop()
        moved = self.move_project(s, {'desktopProject': desktop})
        tid = moved['trashId']
        # 项目入站后若原地址又产生了新成果，整包恢复必须拒绝且不动新数据、不丢回收站副本。
        new = self.v(s, 'p1', 'review', '删除后新写的复测', '新内容不应被旧快照覆盖', adopt=True)
        conflict = self.err(s, 'POST', f'/round2/trash/{tid}/restore', 409)
        self.assertIn('新内容', conflict.get('detail', ''))
        self.assertEqual([v['id'] for v in self.ok(s, 'GET', '/round2/outcomes/projects/p1/versions')['items']],
                         [new['id']])
        self.assertEqual(len(self.ok(s, 'GET', '/round2/trash')['items']), 1)
        self.assertIn('新内容不应被', self.ok(s, 'GET', '/round2/outcomes/projects/p1/versions')['items'][0]['content'])
        s.delete(K_VERSION, new['id'])
        restored = self.ok(s, 'POST', f'/round2/trash/{tid}/restore')
        self.assertTrue(restored['restored'])
        self.assertEqual(restored['sourceKind'], 'outcome_project')
        self.assertEqual(restored['restoredProjectId'], 'p1')
        self.assertEqual(restored['restoredFavorites'], 1)
        self.assertEqual(self.ok(s, 'GET', '/round2/trash')['items'], [])
        versions = {v['id']: v for v in self.ok(s, 'GET', '/round2/outcomes/projects/p1/versions')['items']}
        self.assertEqual(set(versions), {v1['id'], v2['id']})
        self.assertEqual(versions[v1['id']]['content'], v1['content'])
        self.assertTrue(versions[v1['id']]['adopted'])
        self.assertTrue(versions[v2['id']]['adopted'])
        self.assertEqual(self.ok(s, 'GET', '/round2/outcomes/projects/p1/draft')['draft']['content'],
                         '手改草稿第一行\n保留原段')
        self.assertEqual(s.get(K_PROPOSAL, 'proposal-p1')['status'], 'preview')
        self.assertTrue(s.get(K_STAGE, 'p1')['stages']['exercise']['confirmed'])
        self.assertEqual(s.get(K_GENTASK, 'task-p1-done')['state'], 'completed')
        self.assertEqual(s.get(K_ADAPTWORK, 'adapt-p1')['content'], '适配工作稿正文')
        lib = {i['id']: i for i in self.ok(s, 'GET', '/round2/library/items')['items']}
        self.assertEqual(set(lib), {archive['id'], favorite['id']})
        self.assertEqual(lib[favorite['id']]['state'], 'favorite')
        self.assertEqual(lib[favorite['id']]['content'], '')
        self.assertEqual(self.ok(s, 'GET', '/round2/library/items?query=练习正文')['total'], 0)
        self.assertEqual(s.get(K_ITEM, archive['id']), raw_archive)
        self.err(s, 'POST', f'/round2/trash/{tid}/restore', 404)

    def test_project_expiry_and_purge_never_touch_independent_archives_or_desktop_snapshot(self):
        s, v1, v2, archive, favorite = self.seed_project()
        moved = self.move_project(s, {'desktopProject': self.desktop()})
        tid = moved['trashId']
        expires = parse_iso(moved['item']['expiresAt'])
        cleaned = trash.cleanup_expired(s, now=expires + timedelta(seconds=1))
        self.assertEqual([c['trashId'] for c in cleaned], [tid])
        self.assertEqual(s.get(K_VERSION, v1['id']), None)
        self.assertEqual(s.get(K_DRAFT, 'p1'), None)
        self.err(s, 'POST', f'/round2/trash/{tid}/restore', 404)
        self.assertEqual(self.ok(s, 'GET', '/round2/trash')['items'], [])
        self.assertEqual([i['id'] for i in self.ok(s, 'GET', '/round2/library/items')['items']], [archive['id']])
        self.assertEqual(self.ok(s, 'GET', '/round2/library/items?query=真假判断甲乙')['total'], 1)
        # 到期彻底删除后同一原地址可重新开始，不因旧快照/收藏残留复活正文。
        fresh = self.v(s, 'p1', 'lesson', '重新开始的新教案', '新正文')
        self.v(s, 'p1', 'exercise', '重新开始的新练习', '新练习正文')
        self.assertEqual(len(self.ok(s, 'GET', '/round2/outcomes/projects/p1/versions')['items']), 2)
        # 独立归档再次进入回收站并立即彻底删除，只影响归档自身。
        deleted = self.ok(s, 'DELETE', f"/round2/library/items/{archive['id']}")
        self.assertTrue(deleted['deleted'])
        self.assertEqual(deleted['id'], archive['id'])
        self.assertTrue(deleted['trashId'].startswith('tr_'))
        self.err(s, 'POST', '/round2/library/items', 404,
                 json={'versionId': v1['id'], 'archive': True})  # v1 仍已被彻底删除，不能被归档复活
        purged = self.ok(s, 'POST', f"/round2/trash/{deleted['trashId']}/purge")
        self.assertTrue(purged['purged'])
        self.assertEqual(self.ok(s, 'GET', '/round2/library/items')['total'], 0)
        self.err(s, 'POST', f"/round2/trash/{deleted['trashId']}/restore", 404)
        self.assertEqual(self.ok(s, 'GET', f"/round2/outcomes/projects/p1/versions")['total'], 2)
        self.assertEqual(fresh['id'], self.ok(s, 'GET', '/round2/outcomes/projects/p1/versions')['items'][0]['id'])

    def test_cross_account_isolation_and_old_delete_alias_use_same_trash(self):
        s, v1, v2, archive, favorite = self.seed_project()
        other = self.store()
        moved = self.ok(s, 'DELETE', '/round2/outcomes/projects/p1')
        self.assertTrue(moved['trashId'].startswith('tr_'))
        self.assertEqual(moved['removedFavorites'], 1)
        self.assertEqual(moved['preservedArchives'], 1)
        self.assertEqual(self.ok(other, 'GET', '/round2/trash')['items'], [])
        self.assertEqual(self.ok(other, 'GET', '/round2/library/items')['total'], 0)
        self.err(other, 'POST', f"/round2/trash/{moved['trashId']}/restore", 404)
        self.assertEqual(self.ok(s, 'GET', '/round2/trash')['items'][0]['sourceKind'], 'outcome_project')

    def test_inflight_generation_is_stopped_not_revived_but_finished_history_survives(self):
        s = self.store()
        v1 = self.v(s, 'p1', 'lesson', '失败任务历史', '正文甲')
        for tid, state in (('task-running', 'running'), ('task-cancelled', 'cancelled'),
                           ('task-failed', 'failed'), ('task-completed', 'completed')):
            s.put(K_GENTASK, tid, {'id': tid, 'projectId': 'p1', 'kind': 'lesson', 'state': state,
                                   'versionId': v1['id'] if state == 'completed' else ''})
        moved = self.move_project(s, {'desktopProject': self.desktop()})
        for tid in ('task-running', 'task-cancelled', 'task-failed', 'task-completed'):
            self.assertIsNone(s.get(K_GENTASK, tid))
        self.ok(s, 'POST', f"/round2/trash/{moved['trashId']}/restore")
        self.assertIsNone(s.get(K_GENTASK, 'task-running'))
        self.assertIsNone(s.get(K_GENTASK, 'task-cancelled'))
        self.assertIsNone(s.get(K_GENTASK, 'task-failed'))
        self.assertEqual(s.get(K_GENTASK, 'task-completed')['state'], 'completed')
        self.assertEqual(self.ok(s, 'GET', '/round2/outcomes/projects/p1/versions')['items'][0]['id'], v1['id'])


class LibraryTrashTests(Base):
    def archive(self, store):
        v = self.v(store, 'p1', 'lesson', '归档专项教案', '归档正文唯一词：回收站与跨年检索')
        item = self.ok(store, 'POST', '/round2/library/items',
                       json={'versionId': v['id'], 'archive': True, 'favorite': True, 'tags': ['归档', '专项']})['item']
        return v, item

    def test_archive_delete_restore_keeps_snapshot_and_never_removes_source_version(self):
        s = self.store()
        v, item = self.archive(s)
        before = s.get(K_ITEM, item['id'])
        deleted = self.ok(s, 'DELETE', f"/round2/library/items/{item['id']}")
        self.assertTrue(deleted['deleted'])
        self.assertTrue(deleted['archived'])
        self.assertTrue(deleted['trashId'].startswith('tr_'))
        self.assertEqual(self.ok(s, 'GET', '/round2/library/items')['total'], 0)
        self.assertEqual(self.ok(s, 'GET', '/round2/library/items?query=回收站与跨年检索')['total'], 0)
        self.assertEqual(self.ok(s, 'GET', '/round2/outcomes/projects/p1/versions')['total'], 1)
        self.assertEqual(s.get(K_VERSION, v['id'])['content'], v['content'])
        listed = self.ok(s, 'GET', '/round2/trash')['items']
        self.assertEqual(listed[0]['sourceKind'], 'library_archive')
        self.assertEqual(listed[0]['title'], item['title'])
        restored = self.ok(s, 'POST', f"/round2/trash/{deleted['trashId']}/restore")
        self.assertTrue(restored['restored'])
        self.assertEqual(restored['restoreKind'], K_ITEM)
        after = s.get(K_ITEM, item['id'])
        for field in ('id', 'title', 'kind', 'subject', 'grade', 'tags', 'archived', 'favorite',
                      'content', 'sourceVersionId', 'sourceProjectId', 'sourceNumber', 'originClassId',
                      'reusedFrom', 'createdAt'):
            self.assertEqual(after[field], before[field], field)
        lib = self.ok(s, 'GET', '/round2/library/items?query=回收站与跨年检索')['items']
        self.assertEqual([i['id'] for i in lib], [item['id']])
        self.assertEqual(lib[0]['state'], 'archived')
        self.assertEqual(lib[0]['content'], v['content'])
        self.assertEqual(lib[0]['tags'], ['归档', '专项'])
        self.assertEqual(self.ok(s, 'GET', '/round2/trash')['items'], [])
        self.err(s, 'POST', f"/round2/trash/{deleted['trashId']}/restore", 404)

    def test_archive_restore_conflict_purge_and_restart_persistence(self):
        s = self.store()
        v, item = self.archive(s)
        deleted = self.ok(s, 'DELETE', f"/round2/library/items/{item['id']}")
        tid = deleted['trashId']
        # 新写入同标识记录（模拟原位置已出现新资料），恢复不得覆盖。
        s.put(K_ITEM, item['id'], {'id': item['id'], 'title': '原位置的新归档', 'archived': True,
                                    'favorite': False, 'content': '新内容不能被覆盖', 'tags': ['新']})
        self.err(s, 'POST', f'/round2/trash/{tid}/restore', 409)
        self.assertEqual(s.get(K_ITEM, item['id'])['content'], '新内容不能被覆盖')
        self.assertEqual(len(self.ok(s, 'GET', '/round2/trash')['items']), 1)
        # 彻底删除回收站副本只清理快照，不影响原成果/新归档。
        self.ok(s, 'POST', f'/round2/trash/{tid}/purge')
        self.assertEqual(s.get(K_VERSION, v['id'])['content'], v['content'])
        self.assertEqual(s.get(K_ITEM, item['id'])['content'], '新内容不能被覆盖')
        # 再创建并删除一条独立归档，验证 purged 标记与重启持久化。
        v2 = self.v(s, 'p1', 'exercise', '待彻底删除归档', '彻底删除前正文')
        a2 = self.ok(s, 'POST', '/round2/library/items', json={'versionId': v2['id'], 'archive': True})['item']
        d2 = self.ok(s, 'DELETE', f"/round2/library/items/{a2['id']}")
        self.assertTrue(d2['trashId'] != tid)
        s.close()
        s2 = make_store(s.root, role=s.role, username=s.username)
        self.assertEqual([i['id'] for i in self.ok(s2, 'GET', '/round2/library/items')['items']], [item['id']])
        self.assertEqual([i['id'] for i in self.ok(s2, 'GET', '/round2/trash')['items']], [d2['trashId']])
        self.ok(s2, 'POST', f"/round2/trash/{d2['trashId']}/purge")
        s2.close()
        s3 = make_store(s.root, role=s.role, username=s.username)
        self.assertEqual([i['id'] for i in self.ok(s3, 'GET', '/round2/library/items')['items']], [item['id']])
        self.assertEqual(self.ok(s3, 'GET', '/round2/trash')['items'], [])
        self.assertIn('彻底删除前正文', str(s3.get(K_VERSION, v2['id'])))
        self.assertNotIn('彻底删除前正文', str(self.ok(s3, 'GET', '/round2/library/items')))
        self.err(s3, 'POST', f"/round2/trash/{d2['trashId']}/restore", 404)
        self.err(s3, 'GET', f'/round2/trash/{d2["trashId"]}', 404)

    def test_favorite_only_delete_restore_and_source_missing_stays_non_searchable(self):
        s = self.store()
        v = self.v(s, 'p1', 'lesson', '仅收藏入口专项', '仅收藏不保存的正文')
        f = self.ok(s, 'POST', '/round2/library/items', json={'versionId': v['id'], 'favorite': True})['item']
        self.assertEqual(f['content'], '')
        d = self.ok(s, 'DELETE', f"/round2/library/items/{f['id']}")
        self.assertEqual(self.ok(s, 'GET', '/round2/trash')['items'][0]['sourceKind'], 'library_favorite')
        self.ok(s, 'POST', f"/round2/trash/{d['trashId']}/restore")
        self.assertEqual(self.ok(s, 'GET', '/round2/library/items')['total'], 1)
        self.assertEqual(self.ok(s, 'GET', '/round2/library/items')['items'][0]['content'], '')
        # 原课题被彻底删除后，即使收藏入口的回收站副本仍能恢复，也不可显示、不可检索正文。
        self.ok(s, 'DELETE', '/round2/outcomes/projects/p1')
        s.delete(K_VERSION, v['id'])
        self.assertEqual(self.ok(s, 'GET', '/round2/library/items')['total'], 0)
        self.assertEqual(self.ok(s, 'GET', '/round2/library/items?query=仅收藏不保存的正文')['total'], 0)
