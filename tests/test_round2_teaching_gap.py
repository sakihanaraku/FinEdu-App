"""5A/5B/5C 补齐项：模板/班级管理（编辑、删除、快照隔离）、撤销撤回建议、自然语言长期表达与进度提取。"""
from __future__ import annotations

import unittest

from tests.test_round2_teaching import TeachingTestCase


class ManagementTests(TeachingTestCase):
    async def test_template_delete_keeps_project_snapshot_and_class_edit_delete(self):
        tpl = await self.tpl()
        a = (await self.project(templateId=tpl['id'], title='一次函数图像', subject='数学', grade='八年级')).json()['project']
        # 改模板不回写已有课题
        r = await self.patch('/templates/' + tpl['id'], {'durationMin': 40, 'background': '模板新背景'})
        self.assertEqual(r.status_code, 200, r.text)
        self.assertEqual(r.json()['template']['version'], 2)
        pa = (await self.get('/projects/' + a['id'])).json()['project']
        self.assertEqual(pa['durationMin'], 45)
        self.assertEqual(pa['background'], tpl['background'])
        # 删除模板：课题仍是完整快照，且仍可确认本课题持续变更
        r = await self.client.delete('/round2/teaching/templates/' + tpl['id'])
        self.assertEqual(r.status_code, 200, r.text)
        self.assertTrue(r.json()['deleted'])
        self.assertEqual((await self.get('/templates')).json()['total'], 0)
        # 模板已删：持续调整仍须确认，未确认不改
        r = await self.patch('/projects/' + a['id'], {'durationMin': 35, 'mode': 'persistent'})
        self.assertEqual(r.status_code, 200, r.text)
        self.assertTrue(r.json()['needsConfirm'])
        self.assertFalse(r.json()['changed'])
        r = await self.patch('/projects/' + a['id'], {'durationMin': 35, 'mode': 'persistent', 'confirm': False})
        self.assertTrue(r.json()['needsConfirm'])
        self.assertEqual((await self.get('/projects/' + a['id'])).json()['project']['durationMin'], 45)
        r = await self.patch('/projects/' + a['id'], {'durationMin': 35, 'mode': 'persistent', 'confirm': True})
        self.assertTrue(r.json()['changed'])
        pa = (await self.get('/projects/' + a['id'])).json()['project']
        self.assertEqual(pa['durationMin'], 35)
        self.assertEqual(pa['background'], tpl['background'])
        # 独立创建（无模板）的课题：持续调整同样先确认，拒绝保持原值
        solo = (await self.project(templateId=None, title='独立课题', subject='数学', grade='八年级')).json()['project']
        self.assertEqual(solo['durationMin'], 45)
        r = await self.patch('/projects/' + solo['id'], {'durationMin': 40, 'background': '独立课题新背景', 'mode': 'persistent'})
        self.assertTrue(r.json()['needsConfirm'])
        self.assertFalse(r.json()['changed'])
        r = await self.patch('/projects/' + solo['id'], {'durationMin': 40, 'mode': 'persistent', 'confirm': True})
        self.assertTrue(r.json()['changed'])
        self.assertEqual(r.json()['project']['durationMin'], 40)
        # 删除不存在的模板 → 404
        r = await self.client.delete('/round2/teaching/templates/' + tpl['id'])
        self.assertEqual(r.status_code, 404)

        cls = await self.cls()
        r = await self.patch('/classes/' + cls['id'], {'name': '三班（新）', 'grade': '九年级', 'background': '新背景'})
        self.assertEqual(r.status_code, 200, r.text)
        edited = r.json()['class']
        self.assertEqual(edited['name'], '三班（新）')
        self.assertEqual(edited['schoolYear'], '2025')
        # 同名冲突（与另一班）
        other = await self.cls(name='四班', grade='八年级', schoolYear='2025')
        r = await self.patch('/classes/' + other['id'], {'name': '三班（新）', 'grade': '九年级', 'schoolYear': '2025'})
        self.assertEqual(r.status_code, 409, r.text)
        # 改名到不冲突：允许自己保存同名
        r = await self.patch('/classes/' + other['id'], {'name': '四班', 'grade': '八年级'})
        self.assertEqual(r.status_code, 200, r.text)
        # 删除班级保留历史教案/课题与其进度记录（按班读取将 404，但快照字段不回写）
        r = await self.client.delete('/round2/teaching/classes/' + cls['id'])
        self.assertEqual(r.status_code, 200, r.text)
        self.assertEqual((await self.get('/classes')).json()['total'], 1)
        self.assertEqual((await self.get('/classes')).json()['items'][0]['id'], other['id'])
        r = await self.patch('/classes/' + cls['id'], {'name': '已删'})
        self.assertEqual(r.status_code, 404)
        r = await self.get('/projects/' + a['id'])
        self.assertEqual(r.status_code, 200)
        self.assertEqual(r.json()['project']['durationMin'], 35)


class UndoAndInterpretTests(TeachingTestCase):
    async def asyncSetUp(self):
        await super().asyncSetUp()
        self.cls3 = await self.cls()

    async def obs(self, change_id, value='40', explicit=False, scope='subject', scope_value='数学'):
        return await self.post('/preferences/observations', {
            'key': 'durationMin', 'value': value, 'scope': scope, 'scopeValue': scope_value,
            'changeId': change_id, 'explicit': explicit})

    async def test_undo_below_threshold_withdraws_suggestion_and_keeps_explicit(self):
        for cid in ('c1', 'c2', 'c3'):
            r = await self.obs(cid)
            self.assertEqual(r.status_code, 200, r.text)
        self.assertEqual(r.json()['evidenceCount'], 3)
        self.assertTrue(r.json()['suggestionCreated'])
        self.assertEqual((await self.get('/preferences')).json()['total'], 1)
        # 撤销其中一次 → 计数 2，低于阈值，待确认建议自动撤回
        r = await self.post('/preferences/observations', {'key': 'durationMin', 'value': '40', 'scope': 'subject',
                                                           'scopeValue': '数学', 'changeId': 'undo-1', 'undoOf': 'c3'})
        self.assertEqual(r.status_code, 200, r.text)
        self.assertTrue(r.json()['undone'])
        self.assertEqual(r.json()['evidenceCount'], 2)
        self.assertEqual(len(r.json()['suggestionsWithdrawn']), 1)
        self.assertEqual((await self.get('/preferences')).json()['total'], 0)
        # 重复撤销不再生效
        r = await self.post('/preferences/observations', {'key': 'durationMin', 'value': '40', 'scope': 'subject',
                                                           'scopeValue': '数学', 'changeId': 'undo-2', 'undoOf': 'c3'})
        self.assertFalse(r.json()['undone'])
        # 明确长期表达 → 建议；撤销该证据后建议撤回
        r = await self.obs('e1', explicit=True, scope='general', scope_value='')
        self.assertTrue(r.json()['suggestionCreated'])
        sid = r.json()['suggestion']['id']
        r = await self.post('/preferences/observations', {'key': 'durationMin', 'value': '40', 'scope': 'general',
                                                           'changeId': 'undo-e1', 'undoOf': 'e1'})
        self.assertEqual(r.json()['suggestionsWithdrawn'], [sid])
        self.assertEqual((await self.get('/preferences')).json()['total'], 0)
        # 已确认的建议不因撤销证据被删除
        r = await self.obs('g1', explicit=True, scope='subject', scope_value='数学')
        pid = r.json()['suggestion']['id']
        r = await self.post('/preferences/' + pid + '/confirm', {'scope': 'class', 'classId': self.cls3['id']})
        self.assertEqual(r.status_code, 200, r.text)
        self.assertEqual(r.json()['preference']['scope'], 'class')
        r = await self.obs('g2', value='45', explicit=True, scope='subject', scope_value='数学')
        pid2 = r.json()['suggestion']['id']
        r = await self.post('/preferences/observations', {'key': 'durationMin', 'value': '45', 'scope': 'subject',
                                                           'scopeValue': '数学', 'changeId': 'undo-g2', 'undoOf': 'g2'})
        self.assertEqual(r.json()['suggestionsWithdrawn'], [pid2])
        items = (await self.get('/preferences', params={'status': 'confirmed'})).json()['items']
        self.assertEqual(len(items), 1)
        self.assertEqual(items[0]['id'], pid)
        # 该确认偏好只对三班生效
        eff = (await self.get('/preferences/effective', params={'subject': '数学', 'classId': self.cls3['id']})).json()
        self.assertEqual(eff['total'], 1)
        eff_other = (await self.get('/preferences/effective', params={'subject': '数学'})).json()
        self.assertEqual(eff_other['total'], 0)

    async def test_interpret_progress_from_natural_description_does_not_write(self):
        r = await self.post('/progress/interpret', {'text': '今天讲完了一次函数图像，性质只讲了一半，下次讲一次函数的性质'})
        self.assertEqual(r.status_code, 200, r.text)
        body = r.json()
        self.assertEqual(body['items'], [
            {'topic': '一次函数图像', 'state': 'done'},
            {'topic': '性质', 'state': 'partial'},
            {'topic': '一次函数的性质', 'state': 'pending'},
        ])
        self.assertEqual(body['unrecognized'], [])
        self.assertFalse(body['changed'])
        # 不写进度、也不生成建议
        self.assertEqual((await self.get('/progress/' + self.cls3['id'])).json()['items'], [])
        self.assertEqual((await self.get('/progress/' + self.cls3['id'])).json()['revision'], 0)
        # 无法识别的内容不猜测
        r = await self.post('/progress/interpret', {'text': '今天上了函数，明天继续'})
        self.assertEqual(r.json()['items'], [])
        self.assertEqual(len(r.json()['unrecognized']), 2)
        # 空描述 → 422
        r = await self.post('/progress/interpret', {'text': '   '})
        self.assertEqual(r.status_code, 422)
        # 提取结果提交为建议（仍未写进度），确认后才写入且只影响该班
        sug_items = body['items']
        r = await self.post('/progress/suggestions', {'classId': self.cls3['id'], 'items': sug_items, 'description': '来自自然语言描述'})
        self.assertEqual(r.status_code, 200, r.text)
        sid = r.json()['suggestion']['id']
        self.assertEqual((await self.get('/progress/' + self.cls3['id'])).json()['items'], [])
        r = await self.post('/progress/suggestions/' + sid + '/confirm')
        self.assertEqual(r.status_code, 200, r.text)
        states = {it['topic']: it['state'] for it in r.json()['progress']}
        self.assertEqual(states, {'一次函数图像': 'done', '性质': 'partial', '一次函数的性质': 'pending'})

    async def test_interpret_preference_natural_language_and_scopes(self):
        # 临时性表达 → 不生成长期偏好候选、不落库
        r = await self.post('/preferences/interpret', {'text': '这次先讲快一点，剩下的下次说'})
        self.assertEqual(r.status_code, 200, r.text)
        self.assertFalse(r.json()['longTerm'])
        self.assertEqual(r.json()['proposals'], [])
        # 明确长期表达 → 只返回候选；默认范围：班级 > 学科 > 年级 > 通用
        r = await self.post('/preferences/interpret', {'text': '以后每节课都按 40 分钟准备', 'classId': self.cls3['id'], 'subject': '数学'})
        body = r.json()
        self.assertTrue(body['longTerm'])
        self.assertEqual(body['scope'], 'class')
        self.assertEqual(body['scopeValue'], self.cls3['id'])
        p = body['proposals'][0]
        self.assertEqual((p['key'], p['value']), ('durationMin', '40'))
        r = await self.post('/preferences/interpret', {'text': '以后每节课都按 40 分钟准备', 'subject': '数学', 'grade': '八年级'})
        self.assertEqual((r.json()['scope'], r.json()['scopeValue']), ('subject', '数学'))
        r = await self.post('/preferences/interpret', {'text': '长期使用投影仪和黑板结合', 'grade': '八年级'})
        self.assertEqual((r.json()['scope'], r.json()['scopeValue']), ('grade', '八年级'))
        self.assertEqual(r.json()['proposals'][0]['key'], 'background')
        # 显式改范围：通用 → 指定班级
        r = await self.post('/preferences/interpret', {'text': '以后每节课都按 40 分钟准备', 'scope': 'class', 'classId': self.cls3['id']})
        self.assertEqual(r.json()['scope'], 'class')
        # 非法范围值被拒绝
        r = await self.post('/preferences/interpret', {'text': '以后每节课都按 40 分钟准备', 'scope': 'class', 'classId': 'cls-nope'})
        self.assertEqual(r.status_code, 404, r.text)
        # 解释不落库
        self.assertEqual((await self.get('/preferences')).json()['total'], 0)
        # 教师确认候选 → 记录明确证据生成建议 → 改到指定班级确认 → 仅该班生效
        body = (await self.post('/preferences/interpret', {'text': '以后每节课都按 40 分钟准备', 'subject': '数学'})).json()
        p = body['proposals'][0]
        r = await self.post('/preferences/observations', {'key': p['key'], 'value': p['value'], 'scope': body['scope'],
                                                           'scopeValue': body['scopeValue'], 'changeId': 'nl-1', 'explicit': True})
        self.assertTrue(r.json()['suggestionCreated'])
        pid = r.json()['suggestion']['id']
        r = await self.post('/preferences/' + pid + '/confirm', {'scope': 'class', 'classId': self.cls3['id']})
        self.assertEqual(r.status_code, 200, r.text)
        self.assertEqual((r.json()['preference']['scope'], r.json()['preference']['scopeValue']), ('class', self.cls3['id']))
        eff = (await self.get('/preferences/effective', params={'subject': '数学', 'classId': self.cls3['id']})).json()
        self.assertEqual([i['value'] for i in eff['items']], ['40'])
        self.assertEqual((await self.get('/preferences/effective', params={'subject': '数学'})).json()['total'], 0)


if __name__ == '__main__':
    unittest.main()
