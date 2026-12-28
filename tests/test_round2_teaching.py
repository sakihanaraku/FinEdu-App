"""5A/5B/5C：教学模板与课题、班级与长期偏好、实际授课进度（后端契约）。"""
from __future__ import annotations

import hashlib
import json
import sqlite3
import unittest

import httpx
from fastapi import FastAPI

from backend.round2 import teaching
from backend.round2.http import install_error_handler
from backend.round2.routes import add_round2_routes
from tests.round2_support import make_store, temp_root


def app_with(store):
    app = FastAPI()
    install_error_handler(app)

    def scope(request):
        return store

    add_round2_routes(app, scope, studio_scope=lambda r: None)
    return app


class TeachingTestCase(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.root = temp_root(self)
        self.store = make_store(self.root / 'student-1', role='teacher', username='teacher-1')
        self.app = app_with(self.store)
        self.client = httpx.AsyncClient(transport=httpx.ASGITransport(app=self.app), base_url='http://t')

    async def asyncTearDown(self):
        await self.client.aclose()

    async def get(self, path, **kw):
        return await self.client.get('/round2/teaching' + path, **kw)

    async def post(self, path, payload=None):
        if payload is None:
            return await self.client.post('/round2/teaching' + path)
        return await self.client.post('/round2/teaching' + path, json=payload)

    async def patch(self, path, payload):
        return await self.client.patch('/round2/teaching' + path, json=payload)

    async def tpl(self, **over):
        body = {'title': '一次函数图像', 'subject': '数学', 'grade': '八年级', 'durationMin': 45,
                'goals': ['会画一次函数图像'], 'background': '通用学情：已学平面直角坐标系'}
        body.update(over)
        r = await self.post('/templates', body)
        self.assertEqual(r.status_code, 200, r.text)
        return r.json()['template']

    async def project(self, **over):
        r = await self.post('/projects', over)
        return r

    async def cls(self, **over):
        body = {'name': '三班', 'grade': '八年级', 'schoolYear': '2025', 'background': '三班背景：基础较弱'}
        body.update(over)
        r = await self.post('/classes', body)
        self.assertEqual(r.status_code, 200, r.text)
        return r.json()['class']

    def raw_rows(self):
        """直接读库：返回每行 (updated_at, 密文哈希)，用于证明临时要求没有写入任何持久数据。"""
        con = sqlite3.connect(str(self.store.path))
        try:
            rows = con.execute('SELECT kind, id, updated_at, blob FROM docs ORDER BY kind, id').fetchall()
        finally:
            con.close()
        return {f'{kind}:{doc_id}': (updated, hashlib.sha256(bytes(blob)).hexdigest())
                for kind, doc_id, updated, blob in rows}


class TemplateProjectTests(TeachingTestCase):
    async def test_temporary_override_returns_task_snapshot_and_never_persists(self):
        tpl = await self.tpl()
        a = (await self.project(templateId=tpl['id'], title='一次函数图像', subject='数学', grade='八年级')).json()['project']
        b = (await self.project(templateId=tpl['id'], title='一次函数图像', subject='数学', grade='八年级')).json()['project']
        self.assertEqual(a['durationMin'], 45)
        self.assertEqual(a['templateVersion'], 1)
        before = self.raw_rows()
        self.assertTrue(before)

        # 未明确持续：本次调整只返回任务快照，不写库、不改课题/班级/模板/偏好
        r = await self.patch(f"/projects/{a['id']}", {'durationMin': 40, 'background': '本次提高题：侧重图像变换'})
        self.assertEqual(r.status_code, 200, r.text)
        data = r.json()
        self.assertFalse(data['changed'])
        self.assertTrue(data['temporary'])
        self.assertFalse(data['persisted'])
        self.assertFalse(data['needsConfirm'])
        self.assertTrue(data['templateUnchanged'])
        self.assertTrue(data['projectUnchanged'])
        self.assertTrue(data['classUnchanged'])
        self.assertTrue(data['preferenceUnchanged'])
        self.assertEqual(data['project']['durationMin'], 45)
        self.assertEqual(data['project']['background'], tpl['background'])
        self.assertEqual(data['project']['overrides'], {})
        snap = data['taskSnapshot']
        self.assertTrue(snap['id'].startswith('snap_'))
        self.assertEqual(snap['projectId'], a['id'])
        self.assertEqual(snap['mode'], 'temporary')
        self.assertEqual(snap['scope'], '仅本次生成任务')
        self.assertFalse(snap['persisted'])
        self.assertEqual(snap['overrides'], {'durationMin': 40, 'background': '本次提高题：侧重图像变换'})
        self.assertEqual(snap['effective']['durationMin'], 40)
        self.assertEqual(snap['effective']['background'], '本次提高题：侧重图像变换')
        self.assertEqual(snap['effective']['title'], '一次函数图像')
        self.assertEqual(snap['effective']['subject'], '数学')
        self.assertTrue(snap['templateUnchanged'] and snap['classUnchanged']
                        and snap['preferenceUnchanged'] and snap['projectUnchanged'])
        # 最强证据：库里所有行（updated_at + 密文）与请求前逐字节一致；快照 ID 不落库
        self.assertEqual(self.raw_rows(), before)
        con = sqlite3.connect(str(self.store.path))
        try:
            dump = con.execute('SELECT kind, id, blob FROM docs').fetchall()
        finally:
            con.close()
        self.assertFalse(any(snap['id'].encode('utf-8') in bytes(row[2]) for row in dump))

        # 课题仍是原值（45 分钟 + 模板背景）；已确认上下文也不含临时要求
        a_after = (await self.get(f"/projects/{a['id']}")).json()['project']
        self.assertEqual(a_after['durationMin'], 45)
        self.assertEqual(a_after['background'], tpl['background'])
        self.assertEqual(a_after['overrides'], {})
        ctx = (await self.get(f"/projects/{a['id']}/context")).json()
        self.assertEqual(ctx['durationMin'], 45)
        self.assertEqual(ctx['effective']['durationMin'], '45')
        self.assertEqual(ctx['effective']['background'], tpl['background'])
        self.assertEqual(ctx['temporaryRequirements'], [])
        self.assertNotIn('本次提高题', json.dumps(ctx, ensure_ascii=False))
        b_after = (await self.get(f"/projects/{b['id']}")).json()['project']
        self.assertEqual(b_after['durationMin'], 45)
        self.assertEqual(b_after['background'], tpl['background'])
        tpl_after = (await self.get('/templates')).json()['items'][0]
        self.assertEqual(tpl_after['durationMin'], 45)
        self.assertEqual(tpl_after['background'], tpl['background'])
        self.assertEqual(tpl_after['version'], 1)

        # 与当前值相同：不产生快照（下一次生成自然使用原值 45 分钟 + 原背景）
        r = await self.patch(f"/projects/{a['id']}", {'durationMin': 45, 'background': tpl['background']})
        self.assertEqual(r.status_code, 200, r.text)
        self.assertFalse(r.json()['changed'])
        self.assertIsNone(r.json()['taskSnapshot'])

        # 再改模板：只影响之后新套用的课题，不回写已有课题（快照从未写回任何地方）
        r = await self.patch(f"/templates/{tpl['id']}", {'durationMin': 50, 'background': '新版通用学情'})
        self.assertEqual(r.status_code, 200, r.text)
        self.assertEqual(r.json()['template']['version'], 2)
        a_after = (await self.get(f"/projects/{a['id']}")).json()['project']
        self.assertEqual(a_after['durationMin'], 45)
        self.assertEqual(a_after['background'], tpl['background'])
        b_after = (await self.get(f"/projects/{b['id']}")).json()['project']
        self.assertEqual(b_after['durationMin'], 45)
        self.assertEqual(b_after['templateVersion'], 1)

        c = (await self.project(templateId=tpl['id'], title='一次函数图像')).json()['project']
        self.assertEqual(c['durationMin'], 50)
        self.assertEqual(c['templateVersion'], 2)
        self.assertEqual(c['background'], '新版通用学情')

    async def test_temporary_snapshot_never_changes_class_template_or_confirmed_preferences(self):
        tpl = await self.tpl()
        klass = await self.cls(name='三班', schoolYear='2025')
        klass_b = await self.cls(name='四班', schoolYear='2025', background='四班背景：节奏较快')
        r = await self.post('/preferences/observations', {
            'key': 'example', 'value': '基础题为主', 'scope': 'general', 'changeId': 't-1', 'explicit': True})
        self.assertEqual(r.status_code, 200, r.text)
        pref = (await self.get('/preferences')).json()['items'][0]
        r = await self.post(f"/preferences/{pref['id']}/confirm", {})
        self.assertEqual(r.status_code, 200, r.text)
        p = (await self.project(templateId=tpl['id'], title='一次函数图像', subject='数学', grade='八年级',
                                classId=klass['id'], confirmClassMerge=True)).json()['project']
        snapshot_before = {
            'project': (await self.get(f"/projects/{p['id']}")).json(),
            'class': await self._class(klass['id']),
            'class_b': await self._class(klass_b['id']),
            'template': (await self.get('/templates')).json(),
            'prefs': (await self.get('/preferences')).json(),
            'context': (await self.get(f"/projects/{p['id']}/context")).json(),
        }
        before = self.raw_rows()

        r = await self.patch(f"/projects/{p['id']}", {
            'durationMin': 25, 'background': '临时只讲例题', 'subject': '物理', 'grade': '九年级',
            'goals': ['临时目标'], 'title': '临时标题', 'mode': 'temporary'})
        self.assertEqual(r.status_code, 200, r.text)
        data = r.json()
        self.assertTrue(data['temporary'])
        self.assertFalse(data['changed'])
        self.assertEqual(data['taskSnapshot']['overrides'], {
            'title': '临时标题', 'subject': '物理', 'grade': '九年级', 'background': '临时只讲例题',
            'goals': ['临时目标'], 'durationMin': 25})
        self.assertEqual(self.raw_rows(), before)
        # 课题/班级/模板/偏好/上下文全部保持原值
        self.assertEqual((await self.get(f"/projects/{p['id']}")).json(), snapshot_before['project'])
        self.assertEqual(await self._class(klass['id']), snapshot_before['class'])
        self.assertEqual((await self.get('/templates')).json(), snapshot_before['template'])
        self.assertEqual((await self.get('/preferences')).json(), snapshot_before['prefs'])
        self.assertEqual((await self.get(f"/projects/{p['id']}/context")).json(), snapshot_before['context'])
        self.assertEqual((await self.get(f"/projects/{p['id']}/context")).json()['effective']['example'], '基础题为主')

        # 仅临时借用四班生成：快照带 classId=四班（effective），课题绑定仍为三班
        r = await self.patch(f"/projects/{p['id']}", {'classId': klass_b['id'], 'mode': 'temporary'})
        self.assertEqual(r.status_code, 200, r.text)
        snap = r.json()['taskSnapshot']
        self.assertEqual(snap['overrides'], {'classId': klass_b['id']})
        self.assertEqual(snap['effective']['classId'], klass_b['id'])
        self.assertEqual(snap['effective']['durationMin'], 45)
        # 课题创建时已确认把三班背景合并进课题背景：临时快照沿用课题已确认的背景（不改班级/模板）
        self.assertEqual(snap['effective']['background'], '三班背景：基础较弱')
        self.assertEqual(self.raw_rows(), before)
        self.assertEqual((await self.get(f"/projects/{p['id']}")).json()['project']['classId'], klass['id'])

        # 非法的 mode 不得被当作临时或持续而悄悄生效
        r = await self.patch(f"/projects/{p['id']}", {'durationMin': 20, 'mode': 'forever'})
        self.assertGreaterEqual(r.status_code, 400)
        self.assertLess(r.status_code, 500)
        self.assertEqual(self.raw_rows(), before)

    async def _class(self, class_id):
        items = (await self.get('/classes')).json()['items']
        return next(c for c in items if c['id'] == class_id)

    async def test_class_only_patch_binds_and_unbinds_directly(self):
        a = await self.cls(name='三班', schoolYear='2025')
        b = await self.cls(name='四班', schoolYear='2025')
        p = (await self.project(title='一次函数图像', subject='数学', grade='八年级')).json()['project']
        r = await self.patch(f"/projects/{p['id']}", {'classId': a['id']})
        self.assertEqual(r.status_code, 200, r.text)
        self.assertTrue(r.json()['changed'])
        self.assertEqual(r.json()['project']['classId'], a['id'])
        self.assertEqual((await self.get(f"/projects/{p['id']}")).json()['project']['classId'], a['id'])
        r = await self.patch(f"/projects/{p['id']}", {'classId': b['id'], 'mode': 'persistent'})
        self.assertEqual(r.json()['project']['classId'], b['id'])
        r = await self.patch(f"/projects/{p['id']}", {'classId': ''})
        self.assertEqual(r.json()['project']['classId'], '')
        self.assertEqual((await self.get(f"/projects/{p['id']}")).json()['project']['classId'], '')

    async def test_persistent_change_requires_preview_confirm_then_only_that_project(self):
        tpl = await self.tpl()
        a = (await self.project(templateId=tpl['id'], title='一次函数图像', subject='数学', grade='八年级')).json()['project']
        b = (await self.project(templateId=tpl['id'], title='一次函数图像', subject='数学', grade='八年级')).json()['project']

        # 明确持续变更，未确认：预览且不改动
        r = await self.patch(f"/projects/{a['id']}", {'durationMin': 40, 'mode': 'persistent'})
        self.assertEqual(r.status_code, 200, r.text)
        data = r.json()
        self.assertTrue(data['needsConfirm'])
        self.assertFalse(data['changed'])
        self.assertEqual(data['preview']['scope'], '仅该课题')
        self.assertTrue(data['preview']['templateUnaffected'])
        self.assertEqual(data['preview']['fields'][0]['field'], 'durationMin')
        self.assertEqual(data['preview']['fields'][0]['template'], 45)
        self.assertEqual(data['preview']['fields'][0]['proposed'], 40)
        untouched = (await self.get(f"/projects/{a['id']}")).json()['project']
        self.assertEqual(untouched['durationMin'], 45)
        self.assertEqual(untouched['background'], tpl['background'])

        # 明确拒绝（confirm false）保持原值
        r = await self.patch(f"/projects/{a['id']}", {'durationMin': 40, 'mode': 'persistent', 'confirm': False})
        self.assertTrue(r.json()['needsConfirm'])
        self.assertEqual((await self.get(f"/projects/{a['id']}")).json()['project']['durationMin'], 45)

        # 确认后只影响该课题，模板与其他课题不变
        r = await self.patch(f"/projects/{a['id']}", {'durationMin': 40, 'mode': 'persistent', 'confirm': True})
        data = r.json()
        self.assertTrue(data['changed'])
        self.assertFalse(data['persistedToTemplate'])
        self.assertTrue(data['templateUnchanged'])
        self.assertEqual(data['project']['durationMin'], 40)
        self.assertEqual(data['project']['overrides']['durationMin']['mode'], 'persistent')
        self.assertEqual((await self.get(f"/projects/{b['id']}")).json()['project']['durationMin'], 45)
        self.assertEqual((await self.get('/templates')).json()['items'][0]['durationMin'], 45)

    async def test_persistent_change_back_to_template_value_still_requires_confirm(self):
        tpl = await self.tpl()
        a = (await self.project(templateId=tpl['id'], title='一次函数图像', subject='数学', grade='八年级')).json()['project']
        # 先确认持续改到 40 分钟（模板仍 45）
        r = await self.patch(f"/projects/{a['id']}", {'durationMin': 40, 'mode': 'persistent', 'confirm': True})
        self.assertEqual(r.status_code, 200, r.text)
        self.assertTrue(r.json()['changed'])
        self.assertEqual(r.json()['project']['durationMin'], 40)
        self.assertEqual((await self.get('/templates')).json()['items'][0]['durationMin'], 45)
        rows_after_40 = self.raw_rows()

        # 教师要持续改回 45（恰等于模板，但与当前课题 40 不同）：必须照样预览确认，不能跳过
        r = await self.patch(f"/projects/{a['id']}", {'durationMin': 45, 'mode': 'persistent'})
        self.assertEqual(r.status_code, 200, r.text)
        data = r.json()
        self.assertTrue(data['needsConfirm'])
        self.assertFalse(data['changed'])
        preview = data['preview']
        fields = preview['fields']
        self.assertEqual([f['field'] for f in fields], ['durationMin'])
        self.assertEqual(fields[0]['current'], 40)
        self.assertEqual(fields[0]['template'], 45)
        self.assertEqual(fields[0]['proposed'], 45)
        self.assertFalse(fields[0]['differsFromTemplate'])
        self.assertEqual(preview['scope'], '仅该课题')
        self.assertTrue(preview['templateUnaffected'])
        # 未确认：仍是 40；数据库无任何写入；已确认上下文仍 40
        self.assertEqual(self.raw_rows(), rows_after_40)
        self.assertEqual((await self.get(f"/projects/{a['id']}")).json()['project']['durationMin'], 40)
        self.assertEqual((await self.get(f"/projects/{a['id']}/context")).json()['effective']['durationMin'], '40')

        # 拒绝（confirm=false）：保持 40，不改模板
        r = await self.patch(f"/projects/{a['id']}", {'durationMin': 45, 'mode': 'persistent', 'confirm': False})
        data = r.json()
        self.assertTrue(data['needsConfirm'])
        self.assertFalse(data['changed'])
        self.assertEqual(self.raw_rows(), rows_after_40)
        self.assertEqual((await self.get(f"/projects/{a['id']}")).json()['project']['durationMin'], 40)
        self.assertEqual((await self.get('/templates')).json()['items'][0]['durationMin'], 45)

        # 再次发起并确认：只改本课题为 45，模板保持不变
        r = await self.patch(f"/projects/{a['id']}", {'durationMin': 45, 'mode': 'persistent', 'confirm': True})
        data = r.json()
        self.assertTrue(data['changed'])
        self.assertFalse(data['persistedToTemplate'])
        self.assertEqual(data['project']['durationMin'], 45)
        self.assertEqual(data['project']['overrides']['durationMin']['mode'], 'persistent')
        tpl_after = (await self.get('/templates')).json()['items'][0]
        self.assertEqual(tpl_after['durationMin'], 45)
        self.assertEqual(tpl_after['version'], 1)
        self.assertEqual((await self.get(f"/projects/{a['id']}/context")).json()['effective']['durationMin'], '45')

    async def test_persistent_preview_lists_all_changed_fields_and_confirm_applies_only_project(self):
        tpl = await self.tpl()
        a = (await self.project(templateId=tpl['id'], title='一次函数图像', subject='数学', grade='八年级')).json()['project']
        b = (await self.project(templateId=tpl['id'], title='一次函数图像', subject='数学', grade='八年级')).json()['project']
        first = {'durationMin': 40, 'background': '调整后的课题背景',
                 'goals': ['会画一次函数图像', '会看图像说性质']}
        rows = self.raw_rows()
        r = await self.patch(f"/projects/{a['id']}", dict(first, mode='persistent'))
        data = r.json()
        self.assertTrue(data['needsConfirm'])
        self.assertFalse(data['changed'])
        fields = data['preview']['fields']
        # 预览列全所有变化字段（不是只列与模板不同的字段）
        self.assertEqual([f['field'] for f in fields], ['background', 'goals', 'durationMin'])
        by = {f['field']: f for f in fields}
        self.assertEqual((by['durationMin']['current'], by['durationMin']['template'], by['durationMin']['proposed'],
                          by['durationMin']['differsFromTemplate']), (45, 45, 40, True))
        self.assertEqual((by['background']['current'], by['background']['template'], by['background']['proposed'],
                          by['background']['differsFromTemplate']),
                         (tpl['background'], tpl['background'], '调整后的课题背景', True))
        self.assertEqual(by['goals']['current'], ['会画一次函数图像'])
        self.assertEqual(by['goals']['template'], ['会画一次函数图像'])
        self.assertEqual(by['goals']['proposed'], ['会画一次函数图像', '会看图像说性质'])
        self.assertTrue(by['goals']['differsFromTemplate'])
        self.assertEqual(self.raw_rows(), rows)
        self.assertEqual((await self.get(f"/projects/{a['id']}")).json()['project']['durationMin'], 45)
        # 拒绝：全部保持原值
        r = await self.patch(f"/projects/{a['id']}", dict(first, mode='persistent', confirm=False))
        self.assertTrue(r.json()['needsConfirm'])
        self.assertEqual(self.raw_rows(), rows)
        # 确认：三项全部只写入本课题
        r = await self.patch(f"/projects/{a['id']}", dict(first, mode='persistent', confirm=True))
        data = r.json()
        self.assertTrue(data['changed'])
        self.assertFalse(data['persistedToTemplate'])
        self.assertTrue(data['templateUnchanged'])
        proj = data['project']
        self.assertEqual((proj['durationMin'], proj['background'], proj['goals']),
                         (40, '调整后的课题背景', ['会画一次函数图像', '会看图像说性质']))
        self.assertEqual({k: v['mode'] for k, v in proj['overrides'].items()},
                         {'background': 'persistent', 'goals': 'persistent', 'durationMin': 'persistent'})
        # 另一课题与模板不变
        b_after = (await self.get(f"/projects/{b['id']}")).json()['project']
        self.assertEqual((b_after['durationMin'], b_after['background'], b_after['goals']),
                         (45, tpl['background'], ['会画一次函数图像']))
        tpl_after = (await self.get('/templates')).json()['items'][0]
        self.assertEqual((tpl_after['durationMin'], tpl_after['background'], tpl_after['goals'], tpl_after['version']),
                         (45, tpl['background'], ['会画一次函数图像'], 1))
        ctx = (await self.get(f"/projects/{a['id']}/context")).json()
        self.assertEqual(ctx['effective']['durationMin'], '40')
        self.assertEqual(ctx['effective']['background'], '调整后的课题背景')

        # 混合场景：持续把时长改回 45（等于模板）+ 继续调整背景 → 两个变化字段都要列出、都须确认
        mixed = {'durationMin': 45, 'background': '再次调整背景'}
        r = await self.patch(f"/projects/{a['id']}", dict(mixed, mode='persistent'))
        data = r.json()
        self.assertTrue(data['needsConfirm'])
        fields = data['preview']['fields']
        self.assertEqual([f['field'] for f in fields], ['background', 'durationMin'])
        by = {f['field']: f for f in fields}
        self.assertEqual((by['durationMin']['current'], by['durationMin']['template'], by['durationMin']['proposed'],
                          by['durationMin']['differsFromTemplate']), (40, 45, 45, False))
        self.assertTrue(by['background']['differsFromTemplate'])
        self.assertEqual((await self.get(f"/projects/{a['id']}")).json()['project']['durationMin'], 40)
        # 拒绝：保持 40 分钟与已确认背景
        r = await self.patch(f"/projects/{a['id']}", dict(mixed, mode='persistent', confirm=False))
        self.assertTrue(r.json()['needsConfirm'])
        kept = (await self.get(f"/projects/{a['id']}")).json()['project']
        self.assertEqual((kept['durationMin'], kept['background']), (40, '调整后的课题背景'))
        # 确认：只改本课题，模板仍为 v1
        r = await self.patch(f"/projects/{a['id']}", dict(mixed, mode='persistent', confirm=True))
        proj = r.json()['project']
        self.assertEqual((proj['durationMin'], proj['background']), (45, '再次调整背景'))
        self.assertEqual((await self.get('/templates')).json()['items'][0]['version'], 1)

    async def test_class_merge_conflict_preview_then_confirm_keeps_template(self):
        tpl = await self.tpl()
        klass = await self.cls(background='三班背景：基础较弱，需要更多图像练习')
        r = await self.project(templateId=tpl['id'], title='一次函数图像', subject='数学', grade='八年级',
                               classId=klass['id'])
        self.assertEqual(r.status_code, 200, r.text)
        data = r.json()
        self.assertIsNone(data['project'])
        preview = data['classMergePreview']
        self.assertTrue(preview['requiresConfirm'])
        self.assertEqual([c['field'] for c in preview['conflicts']], ['background'])
        projects = (await self.get('/projects')).json()
        self.assertEqual(projects['total'], 0)

        r = await self.project(templateId=tpl['id'], title='一次函数图像', subject='数学', grade='八年级',
                               classId=klass['id'], confirmClassMerge=True)
        data = r.json()
        proj = data['project']
        self.assertEqual(proj['background'], '三班背景：基础较弱，需要更多图像练习')
        self.assertEqual(proj['classId'], klass['id'])
        self.assertEqual(proj['classApplied'], ['background'])
        self.assertEqual((await self.get('/templates')).json()['items'][0]['background'], tpl['background'])

    async def test_no_background_generation_allowed_and_invalid_candidates_rejected(self):
        p = (await self.project(title='无背景课题', subject='物理')).json()['project']
        ctx = (await self.get(f"/projects/{p['id']}/context")).json()
        self.assertTrue(ctx['backgroundMissing'])
        self.assertTrue(ctx['canGenerateWithoutBackground'])
        ok = await self.post(f"/projects/{p['id']}/candidates", {'candidate': {'title': '候选一', 'durationMin': 30, 'goals': ['目标']}})
        self.assertEqual(ok.status_code, 200, ok.text)
        self.assertTrue(ok.json()['accepted'])

        before = len(self.store.list(teaching.K_CANDIDATE))
        for bad in ({'durationMin': 30}, {'title': '非法课时', 'durationMin': 5}, {'title': '非法课时', 'durationMin': 'abc'}, 'not-a-dict'):
            r = await self.post(f"/projects/{p['id']}/candidates", {'candidate': bad})
            self.assertEqual(r.status_code, 422, (bad, r.text))
        self.assertEqual(len(self.store.list(teaching.K_CANDIDATE)), before)
        proj = (await self.get(f"/projects/{p['id']}")).json()['project']
        self.assertEqual(proj['title'], '无背景课题')
        self.assertEqual(proj['durationMin'], 45)
        self.assertNotIn('候选一', str(proj))

    async def test_invalid_template_duration_and_empty_goals_rejected(self):
        r = await self.post('/templates', {'title': '坏模板', 'durationMin': 5})
        self.assertEqual(r.status_code, 422)
        r = await self.post('/templates', {'title': '坏模板', 'durationMin': 999})
        self.assertEqual(r.status_code, 422)
        r = await self.post('/templates', {'title': '', 'durationMin': 45})
        self.assertEqual(r.status_code, 422)
        r = await self.post('/templates', {'title': '坏目标', 'goals': ['']})
        self.assertEqual(r.status_code, 422)


class PreferenceTests(TeachingTestCase):
    async def observe(self, change, **over):
        body = {'key': 'example', 'value': '基础题为主', 'scope': 'general', 'changeId': change}
        body.update(over)
        return await self.post('/preferences/observations', body)

    async def effective(self, **params):
        return (await self.get('/preferences/effective', params=params)).json()['items']

    async def test_single_change_duplicate_save_and_undo_do_not_create_suggestion(self):
        r = await self.observe('chg-1')
        data = r.json()
        self.assertTrue(data['counted'])
        self.assertEqual(data['evidenceCount'], 1)
        self.assertFalse(data['suggestionCreated'])
        self.assertEqual((await self.get('/preferences')).json()['total'], 0)

        # 同一草稿重复保存（同 changeId）不增加计数
        r = await self.observe('chg-1')
        data = r.json()
        self.assertFalse(data['counted'])
        self.assertTrue(data['duplicate'])
        self.assertEqual(data['evidenceCount'], 1)
        self.assertFalse(data['suggestionCreated'])
        self.assertEqual((await self.get('/preferences')).json()['total'], 0)

        # 撤销这次修改：移除证据
        r = await self.observe('chg-1', undoOf='chg-1')
        data = r.json()
        self.assertTrue(data['undone'])
        self.assertEqual(data['evidenceCount'], 0)
        self.assertFalse(data['suggestionCreated'])
        r = await self.observe('chg-2')
        self.assertEqual(r.json()['evidenceCount'], 1)
        self.assertFalse(r.json()['suggestionCreated'])

    async def test_three_consistent_changes_create_only_suggestion_until_confirm(self):
        for i in range(3):
            r = await self.observe(f'chg-{i}')
            data = r.json()
            self.assertEqual(data['evidenceCount'], i + 1)
            self.assertEqual(data['suggestionCreated'], i == 2)
        prefs = (await self.get('/preferences')).json()['items']
        self.assertEqual(len(prefs), 1)
        pref = prefs[0]
        self.assertEqual(pref['status'], 'suggested')
        self.assertFalse(pref['explicit'])
        # 未确认不生效
        self.assertEqual(await self.effective(), [])
        ctx = (await self.project(title='一次函数图像', subject='数学')).json()['project']
        ctx_data = (await self.get(f"/projects/{ctx['id']}/context")).json()
        self.assertEqual(ctx_data['preferences'], [])
        self.assertNotIn('example', ctx_data['effective'])

        r = await self.post(f"/preferences/{pref['id']}/confirm", {})
        self.assertEqual(r.status_code, 200, r.text)
        self.assertFalse(r.json()['superseded'])
        self.assertEqual(r.json()['preference']['status'], 'confirmed')
        self.assertTrue(r.json()['preference']['confirmedAt'])
        eff = await self.effective()
        self.assertEqual([p['key'] for p in eff], ['example'])
        ctx_data = (await self.get(f"/projects/{ctx['id']}/context")).json()
        self.assertEqual(ctx_data['effective']['example'], '基础题为主')

    async def test_explicit_long_term_expression_creates_suggestion_directly(self):
        r = await self.observe('exp-1', key='tone', value='多鼓励', explicit=True)
        data = r.json()
        self.assertTrue(data['suggestionCreated'])
        self.assertTrue(data['explicit'])
        self.assertEqual(data['suggestion']['status'], 'suggested')
        self.assertEqual(await self.effective(), [])
        self.assertEqual(len((await self.get('/preferences?status=suggested')).json()['items']), 1)

    async def test_reject_does_not_activate_and_does_not_block_later_generation(self):
        await self.observe('r-1', explicit=True, key='tone', value='严格')
        pref = (await self.get('/preferences')).json()['items'][0]
        r = await self.post(f"/preferences/{pref['id']}/reject")
        self.assertEqual(r.status_code, 200, r.text)
        self.assertEqual(r.json()['preference']['status'], 'rejected')
        self.assertEqual(await self.effective(), [])
        # 已拒绝的不能确认
        r = await self.post(f"/preferences/{pref['id']}/confirm", {})
        self.assertEqual(r.status_code, 409, r.text)
        # 之后的新一次明确表达可再次形成建议
        await self.observe('r-2', explicit=True, key='tone', value='轻松')
        items = (await self.get('/preferences?status=suggested')).json()['items']
        self.assertEqual(len(items), 1)
        self.assertEqual(items[0]['value'], '轻松')

    async def test_scope_change_to_class_applies_only_to_that_class(self):
        cls_a = await self.cls(name='三班', schoolYear='2025')
        cls_b = await self.cls(name='四班', schoolYear='2025')
        await self.observe('s-1', explicit=True, key='example', value='基础题为主', scope='general')
        pref = (await self.get('/preferences')).json()['items'][0]
        r = await self.post(f"/preferences/{pref['id']}/confirm", {'scope': 'class', 'classId': cls_a['id']})
        self.assertEqual(r.status_code, 200, r.text)
        self.assertEqual(r.json()['preference']['scope'], 'class')
        self.assertEqual(r.json()['preference']['scopeValue'], cls_a['id'])
        self.assertEqual([p['value'] for p in await self.effective(classId=cls_a['id'])], ['基础题为主'])
        self.assertEqual(await self.effective(classId=cls_b['id']), [])
        self.assertEqual(await self.effective(subject='数学'), [])
        self.assertEqual(await self.effective(), [])

        # 只确认对四班的一条独立偏好（同一 key、不同班级）→ 三班不受影响
        await self.observe('s-2', explicit=True, key='example', value='提高题为主', scope='class', classId=cls_b['id'])
        items = (await self.get('/preferences?status=suggested')).json()['items']
        self.assertEqual(len(items), 1)
        r = await self.post(f"/preferences/{items[0]['id']}/confirm", {})
        self.assertEqual(r.status_code, 200, r.text)
        self.assertFalse(r.json()['superseded'])
        self.assertEqual([p['value'] for p in await self.effective(classId=cls_a['id'])], ['基础题为主'])
        self.assertEqual([p['value'] for p in await self.effective(classId=cls_b['id'])], ['提高题为主'])

    async def test_specificity_order_and_temporary_snapshot_wins_over_persisted_context(self):
        cls_a = await self.cls(name='三班', schoolYear='2025')
        await self.observe('p-1', explicit=True, key='tone', value='鼓励')
        await self.observe('p-2', explicit=True, key='tone', value='严谨', scope='subject', scopeValue='数学')
        await self.observe('p-3', explicit=True, key='tone', value='轻松', scope='class', classId=cls_a['id'])
        for pref in (await self.get('/preferences')).json()['items']:
            r = await self.post(f"/preferences/{pref['id']}/confirm", {})
            self.assertEqual(r.status_code, 200, r.text)
        self.assertEqual([p['value'] for p in await self.effective(subject='数学', classId=cls_a['id'])], ['轻松'])
        self.assertEqual([p['value'] for p in await self.effective(subject='数学')], ['严谨'])
        self.assertEqual([p['value'] for p in await self.effective(subject='物理')], ['鼓励'])
        self.assertEqual([p['value'] for p in await self.effective()], ['鼓励'])

        p = (await self.project(title='一次函数图像', subject='数学', grade='八年级', classId=cls_a['id'],
                                background='本次重点：图像变换', confirmClassMerge=True)).json()['project']
        ctx = (await self.get(f"/projects/{p['id']}/context")).json()
        self.assertEqual(ctx['effective']['tone'], '轻松')
        self.assertEqual(ctx['effective']['background'], '本次重点：图像变换')
        # 临时要求只进任务快照：快照里优先于课题背景与已确认偏好；已确认上下文保持不变
        r = await self.patch(f"/projects/{p['id']}", {'background': '本次只讲基础题', 'durationMin': 30})
        self.assertEqual(r.status_code, 200, r.text)
        snap = r.json()['taskSnapshot']
        self.assertEqual(snap['overrides'], {'durationMin': 30, 'background': '本次只讲基础题'})
        self.assertEqual(snap['effective']['durationMin'], 30)
        self.assertEqual(snap['effective']['background'], '本次只讲基础题')
        ctx = (await self.get(f"/projects/{p['id']}/context")).json()
        self.assertEqual(ctx['effective']['background'], '本次重点：图像变换')
        self.assertEqual(ctx['effective']['durationMin'], '45')
        self.assertEqual(ctx['effective']['tone'], '轻松')
        self.assertEqual(ctx['temporaryRequirements'], [])
        # 明确持续变更：无模板须先确认；确认前保持原值，确认后只更新该课题
        r = await self.patch(f"/projects/{p['id']}", {'background': '持续调整：按学情精讲', 'mode': 'persistent'})
        self.assertEqual(r.status_code, 200, r.text)
        self.assertTrue(r.json()['needsConfirm'])
        self.assertFalse(r.json()['changed'])
        self.assertEqual((await self.get(f"/projects/{p['id']}/context")).json()['effective']['background'],
                         '本次重点：图像变换')
        r = await self.patch(f"/projects/{p['id']}", {'background': '持续调整：按学情精讲', 'mode': 'persistent',
                                                       'confirm': True})
        self.assertEqual(r.status_code, 200, r.text)
        self.assertTrue(r.json()['changed'])
        ctx = (await self.get(f"/projects/{p['id']}/context")).json()
        self.assertEqual(ctx['effective']['background'], '持续调整：按学情精讲')
        self.assertEqual(ctx['effective']['tone'], '轻松')
        self.assertEqual(ctx['temporaryRequirements'], [])

    async def test_confirm_same_key_and_scope_replaces_previous_confirmed(self):
        await self.observe('u-1', explicit=True, key='example', value='基础题')
        pref = (await self.get('/preferences')).json()['items'][0]
        await self.post(f"/preferences/{pref['id']}/confirm", {})
        await self.observe('u-2', key='example', value='提高题', explicit=True)
        items = (await self.get('/preferences?status=suggested')).json()['items']
        r = await self.post(f"/preferences/{items[0]['id']}/confirm", {})
        data = r.json()
        self.assertTrue(data['superseded'])
        self.assertEqual(data['preference']['value'], '提高题')
        self.assertEqual([p['value'] for p in await self.effective()], ['提高题'])

    async def test_classes_dedupe_rules_and_different_years_coexist(self):
        await self.cls(name='三班', grade='八年级', schoolYear='2025')
        r = await self.post('/classes', {'name': '三班', 'grade': '八年级', 'schoolYear': '2025', 'background': 'x'})
        self.assertEqual(r.status_code, 409, r.text)
        await self.cls(name='三班', grade='八年级', schoolYear='2026')
        await self.cls(name='三班', grade='九年级', schoolYear='2025')
        items = (await self.get('/classes')).json()['items']
        self.assertEqual(len(items), 3)

    async def test_teacher_accounts_are_isolated(self):
        await self.observe('i-1', explicit=True, key='tone', value='鼓励')
        pref = (await self.get('/preferences')).json()['items'][0]
        await self.post(f"/preferences/{pref['id']}/confirm", {})
        await self.cls(name='三班')
        other = make_store(self.root / 'student-1', role='student', username='student-home')
        tb = make_store(self.root / 'student-1', role='teacher', username='teacher-2')
        app_b = app_with(tb)
        async with httpx.AsyncClient(transport=httpx.ASGITransport(app=app_b), base_url='http://t') as cb:
            self.assertEqual((await cb.get('/round2/teaching/preferences')).json()['total'], 0)
            self.assertEqual((await cb.get('/round2/teaching/preferences/effective')).json()['items'], [])
            self.assertEqual((await cb.get('/round2/teaching/classes')).json()['total'], 0)
            self.assertEqual((await cb.get('/round2/teaching/templates')).json()['total'], 0)
            self.assertEqual((await cb.get('/round2/teaching/projects')).json()['total'], 0)
            # 两个教师各自库里各有一条 confirmed 偏好互不影响
            import asyncio
            _ = asyncio
            r = await cb.post('/round2/teaching/preferences/observations', json={'key': 'tone', 'value': '严格', 'changeId': 'b-1', 'explicit': True})
            pid = r.json()['suggestion']['id']
            await cb.post(f'/round2/teaching/preferences/{pid}/confirm', json={})
            self.assertEqual([p['value'] for p in (await cb.get('/round2/teaching/preferences/effective')).json()['items']], ['严格'])
        self.assertEqual([p['value'] for p in await self.effective()], ['鼓励'])
        # 学生库与教师库分离：学生 store 里没有这些偏好
        self.assertEqual([d for d in other.list(teaching.K_PREF) if isinstance(d, dict)], [])
        self.assertIsNotNone(tb)


class ProgressTests(TeachingTestCase):
    async def make_project(self, **over):
        body = {'title': '一次函数图像', 'subject': '数学', 'grade': '八年级'}
        body.update(over)
        r = await self.project(**body)
        return r.json()['project']

    async def suggest(self, class_id, items, **over):
        body = {'classId': class_id, 'items': items}
        body.update(over)
        r = await self.post('/progress/suggestions', body)
        self.assertEqual(r.status_code, 200, r.text)
        return r.json()['suggestion']

    async def progress(self, class_id):
        return (await self.get(f'/progress/{class_id}')).json()

    async def test_generation_does_not_write_progress_and_confirm_only_touches_its_class(self):
        a = await self.cls(name='三班', schoolYear='2025')
        b = await self.cls(name='四班', schoolYear='2025')
        pa = await self.make_project(classId=a['id'], templateId=None)
        pb = await self.make_project(classId=b['id'])

        # 仅生成/采用教案、候选、偏好等都不写进度
        await self.post(f"/projects/{pa['id']}/candidates", {'candidate': {'title': '候选', 'durationMin': 45}})
        await self.post('/preferences/observations', {'key': 'tone', 'value': '鼓励', 'explicit': True, 'changeId': 'x'})
        await self.tpl()
        self.assertEqual((await self.progress(a['id']))['items'], [])
        self.assertEqual((await self.progress(a['id']))['revision'], 0)

        s_a = await self.suggest(a['id'], [{'topic': '一次函数图像', 'state': 'done'}], projectId=pa['id'])
        self.assertEqual(s_a['status'], 'suggested')
        self.assertEqual(s_a['baseRevision'], 0)
        self.assertEqual((await self.progress(a['id']))['items'], [])
        self.assertEqual((await self.progress(b['id']))['items'], [])

        r = await self.post(f"/progress/suggestions/{s_a['id']}/confirm")
        data = r.json()
        self.assertFalse(data['alreadyConfirmed'])
        self.assertEqual([i['topic'] for i in data['applied']], ['一次函数图像'])
        after_a = await self.progress(a['id'])
        self.assertEqual([(i['topic'], i['state']) for i in after_a['items']], [('一次函数图像', 'done')])
        self.assertEqual(after_a['revision'], 1)
        self.assertEqual((await self.progress(b['id']))['items'], [])

        # 四班已讲完性质；三班建议里「性质」为待讲。确认前进度不变，确认后仅三班显示性质待讲
        s_b = await self.suggest(b['id'], [{'topic': '一次函数性质', 'state': 'done'}], projectId=pb['id'])
        await self.post(f"/progress/suggestions/{s_b['id']}/confirm")
        self.assertEqual([(i['topic'], i['state']) for i in (await self.progress(b['id']))['items']], [('一次函数性质', 'done')])

        s_a2 = await self.suggest(a['id'], [{'topic': '一次函数性质', 'state': 'pending'}], projectId=pa['id'])
        before = await self.progress(a['id'])
        self.assertEqual(len(before['items']), 1)
        await self.post(f"/progress/suggestions/{s_a2['id']}/confirm")
        after = await self.progress(a['id'])
        self.assertEqual(sorted((i['topic'], i['state']) for i in after['items']),
                         [('一次函数图像', 'done'), ('一次函数性质', 'pending')])
        self.assertEqual([(i['topic'], i['state']) for i in (await self.progress(b['id']))['items']], [('一次函数性质', 'done')])

    async def test_edit_cancel_duplicate_confirm_and_stale_suggestion(self):
        a = await self.cls(name='三班')
        s = await self.suggest(a['id'], [{'topic': '一次函数图像', 'state': 'done'}])
        # 修改建议：加一项后确认
        r = await self.patch(f"/progress/suggestions/{s['id']}", {'items': [
            {'topic': '一次函数图像', 'state': 'done'},
            {'topic': '一次函数性质', 'state': 'partial'},
        ], 'description': '已讲完图像，性质讲了一部分'})
        self.assertEqual(r.status_code, 200, r.text)
        self.assertTrue(r.json()['suggestion']['edited'])
        self.assertEqual((await self.progress(a['id']))['items'], [])

        r = await self.post(f"/progress/suggestions/{s['id']}/confirm")
        self.assertEqual(r.status_code, 200, r.text)
        self.assertEqual(sorted((i['topic'], i['state']) for i in (await self.progress(a['id']))['items']),
                         [('一次函数图像', 'done'), ('一次函数性质', 'partial')])
        rev = (await self.progress(a['id']))['revision']
        # 重复确认无副作用
        r = await self.post(f"/progress/suggestions/{s['id']}/confirm")
        self.assertEqual(r.status_code, 200, r.text)
        self.assertTrue(r.json()['alreadyConfirmed'])
        self.assertEqual(r.json()['applied'], [])
        self.assertEqual((await self.progress(a['id']))['revision'], rev)
        # 已确认的不能再改/取消
        self.assertEqual((await self.patch(f"/progress/suggestions/{s['id']}", {'items': [{'topic': 'x', 'state': 'done'}]})).status_code, 409)
        self.assertEqual((await self.post(f"/progress/suggestions/{s['id']}/cancel")).status_code, 409)

        # 取消：不写进度，取消后不能确认
        s2 = await self.suggest(a['id'], [{'topic': '一次函数应用', 'state': 'done'}])
        r = await self.post(f"/progress/suggestions/{s2['id']}/cancel")
        self.assertEqual(r.json()['suggestion']['status'], 'cancelled')
        self.assertEqual((await self.progress(a['id']))['items'], sorted((await self.progress(a['id']))['items'], key=lambda d: d['topic']))
        self.assertEqual(len((await self.progress(a['id']))['items']), 2)
        r = await self.post(f"/progress/suggestions/{s2['id']}/confirm")
        self.assertEqual(r.status_code, 409, r.text)
        self.assertIn('已取消', r.json()['detail'])

        # 旧建议晚到：基于旧 revision 的建议不能覆盖已确认的新进度
        stale = await self.suggest(a['id'], [{'topic': '一次函数应用', 'state': 'done'}])
        fresh = await self.suggest(a['id'], [{'topic': '一次函数应用', 'state': 'done'}, {'topic': '一次函数与方程', 'state': 'done'}])
        r = await self.post(f"/progress/suggestions/{fresh['id']}/confirm")
        self.assertEqual(r.status_code, 200, r.text)
        self.assertEqual((await self.post(f"/progress/suggestions/{stale['id']}/confirm")).status_code, 409)
        self.assertEqual(sorted(i['topic'] for i in (await self.progress(a['id']))['items']),
                         sorted(['一次函数与方程', '一次函数图像', '一次函数性质', '一次函数应用']))

    async def test_unknown_class_and_suggestion_errors(self):
        r = await self.post('/progress/suggestions', {'classId': 'cls-missing', 'items': [{'topic': 'x', 'state': 'done'}]})
        self.assertEqual(r.status_code, 404)
        r = await self.post('/progress/suggestions', {'classId': 'cls-missing', 'items': []})
        self.assertEqual(r.status_code, 404)
        a = await self.cls(name='三班')
        r = await self.get('/progress/cls-missing')
        self.assertEqual(r.status_code, 404)
        r = await self.post('/progress/suggestions', {'classId': a['id'], 'items': [{'topic': 'x', 'state': 'unknown'}]})
        self.assertEqual(r.status_code, 422)
        r = await self.post('/progress/suggestions', {'classId': a['id'], 'items': []})
        self.assertEqual(r.status_code, 422)
        self.assertEqual((await self.post('/progress/suggestions/psg-missing/confirm')).status_code, 404)
        self.assertEqual((await self.get(f"/progress/{a['id']}")).json()['items'], [])


class ProjectContextProgressTests(TeachingTestCase):
    async def suggest(self, class_id, items, **over):
        body = {'classId': class_id, 'items': items}
        body.update(over)
        r = await self.post('/progress/suggestions', body)
        self.assertEqual(r.status_code, 200, r.text)
        return r.json()['suggestion']

    async def test_project_context_carries_only_confirmed_progress_and_class_switch(self):
        a = await self.cls(name='三班')
        b = await self.cls(name='四班')
        pa = (await self.project(title='一次函数图像', subject='数学', grade='八年级', classId=a['id'], desktopId='desk-1')).json()['project']
        self.assertEqual(pa['desktopId'], 'desk-1')
        self.assertEqual((await self.get(f"/projects/{pa['id']}/context")).json()['progress'], [])

        s_a = await self.suggest(a['id'], [{'topic': '一次函数图像', 'state': 'done'}], projectId=pa['id'])
        s_b = await self.suggest(b['id'], [{'topic': '一次函数性质', 'state': 'done'}])
        s_a2 = await self.suggest(a['id'], [{'topic': '一次函数性质', 'state': 'pending'}], projectId=pa['id'])
        # 仅提出建议/未确认：生成上下文不含进度
        self.assertEqual((await self.get(f"/projects/{pa['id']}/context")).json()['progress'], [])
        await self.post(f"/progress/suggestions/{s_a['id']}/confirm")
        await self.post(f"/progress/suggestions/{s_b['id']}/confirm")
        await self.post(f"/progress/suggestions/{s_a2['id']}/cancel")
        ctx = (await self.get(f"/projects/{pa['id']}/context")).json()
        self.assertEqual([(i['topic'], i['state']) for i in ctx['progress']], [('一次函数图像', 'done')])
        self.assertEqual(ctx['progressRevision'], 1)
        self.assertEqual(ctx['effective']['durationMin'], '45')
        # 同一课题切到四班备课：进度随班级切换，不混用
        r = await self.patch(f"/projects/{pa['id']}", {'classId': b['id']})
        self.assertEqual(r.status_code, 200, r.text)
        self.assertEqual(r.json()['project']['classId'], b['id'])
        ctx_b = (await self.get(f"/projects/{pa['id']}/context")).json()
        self.assertEqual([(i['topic'], i['state']) for i in ctx_b['progress']], [('一次函数性质', 'done')])
        self.assertEqual(ctx_b['progressRevision'], 1)
        # 切回无班级 + 非法班级
        r = await self.patch(f"/projects/{pa['id']}", {'classId': ''})
        self.assertEqual(r.status_code, 200, r.text)
        self.assertEqual((await self.get(f"/projects/{pa['id']}/context")).json()['progress'], [])
        self.assertEqual((await self.patch(f"/projects/{pa['id']}", {'classId': 'cls-missing'})).status_code, 404)
        self.assertEqual((await self.get(f"/projects/{pa['id']}/context")).json()['classId'], '')


if __name__ == '__main__':
    unittest.main()
