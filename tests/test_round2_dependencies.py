"""2C 跨任务依赖：等待本次诊断 / 等待已有任务版本 / 使用已有版本。

全部经真实路由 + 应用调度器 + 可门控假模型服务验证：
依赖必须由用户显式选择，等待不占用运行位、不提前发送资料、不静默回退旧版本；
释放时只发起一次变式请求，暂停 / 取消后绝不发送。
"""
from __future__ import annotations

import asyncio
import json
import time
import unittest
from datetime import timedelta
from unittest.mock import patch

from backend.round2 import tasks as round2_tasks
from backend.round2.contracts import utcnow
from tests.test_practice import ANSWERS as DIAG_ANSWERS
from tests.test_practice import DIAGNOSIS as DIAGNOSIS_RESULT
from tests.test_practice import QUESTIONS as DIAG_QUESTIONS
from tests.test_round2_tasks import PAYLOAD, PAYLOAD_B, VariantTaskApiBase

DIAG_PAYLOAD = {
    'title': '一次函数巩固', 'subject': '数学', 'questions': DIAG_QUESTIONS,
    'answers': [{'id': key, 'answer': value} for key, value in DIAG_ANSWERS.items()],
    'model': 'mock', 'effort': 'low',
}
DIAG_REPLY = json.dumps(DIAGNOSIS_RESULT, ensure_ascii=False)
MISSING_JOB = '0123456789abcdef0123456789abcdef'
MISSING_TASK = 'rt_' + '0' * 32


class TaskDependencyTests(VariantTaskApiBase):
    """2C：依赖只能显式选择，不占运行位、不静默回退、不重复消耗请求。"""

    def arm(self, index):
        gate = asyncio.Event()
        entered = asyncio.Event()
        self.gates[index] = gate
        self.entered[index] = entered
        return gate, entered

    async def start_diagnosis(self):
        response = await self.client.post('/practice/diagnose', json=DIAG_PAYLOAD)
        self.assertEqual(response.status_code, 202, response.text)
        return response.json()

    async def wait_job(self, job_id, states=('completed',), timeout=10.0):
        deadline = time.monotonic() + timeout
        last = None
        while time.monotonic() < deadline:
            last = await self.get('/jobs/' + job_id)
            if last['state'] in states:
                return last
            await asyncio.sleep(0.03)
        self.fail(f'job {job_id} did not reach {states}; last={last}')

    async def wait_waiter(self, waiter_id, states=('released', 'paused', 'cancelled'), timeout=10.0):
        deadline = time.monotonic() + timeout
        last = None
        while time.monotonic() < deadline:
            listing = await self.get('/round2/tasks/dependencies')
            last = next((item for item in listing['items'] if item['id'] == waiter_id), None)
            if last is not None and last['state'] in states:
                return last
            await asyncio.sleep(0.03)
        self.fail(f'waiter {waiter_id} did not reach {states}; last={last}')

    async def choices(self, payload, *, status=200):
        response = await self.client.post('/round2/tasks/dependencies/choices', json=payload)
        self.assertEqual(response.status_code, status, response.text)
        return response.json()

    async def expect_error(self, method, path, payload=None, *, status, code=None, detail=None):
        if method == 'POST':
            response = await self.client.post(path, json=payload if payload is not None else {})
        elif method == 'DELETE':
            response = await self.client.delete(path)
        else:  # pragma: no cover - 测试辅助内部约束
            raise AssertionError(method)
        self.assertEqual(response.status_code, status, response.text)
        body = response.json()
        if code is not None:
            self.assertEqual(body.get('code'), code, response.text)
        if detail is not None:
            self.assertEqual(body.get('detail'), detail, response.text)
        return body

    async def create_diagnosis_waiter(self, job_id, item_id=2, submission_id=''):
        """预览 → 授权 → 提交“等待本次诊断”；返回 (payload, auth, waiter_id, 提交体)。"""
        dependency = {'mode': 'wait', 'kind': 'diagnosis', 'jobId': job_id, 'itemId': item_id}
        payload = dict(PAYLOAD, dependency=dependency)
        auth = await self.authorize(payload)
        body = dict(payload, authorizationId=auth['authorizationId'], submissionId=submission_id)
        response = await self.client.post('/round2/tasks/variant', json=body)
        self.assertEqual(response.status_code, 202, response.text)
        data = response.json()
        self.assertTrue(data['waiting'])
        self.assertIsNone(data['task'])
        return payload, auth, data['waiter']['id'], body

    # -- 1. 等待诊断：须先授权；等待不占运行位、不提前发送；取消后绝不发送 --------
    async def test_waiting_for_diagnosis_requires_authorization_and_does_not_consume_slot(self):
        gate, entered = self.arm(1)
        job = await self.start_diagnosis()
        job_id = job['id']
        self.assertEqual(job['practice']['kind'], 'diagnose')
        await asyncio.wait_for(entered.wait(), 5)

        dependency = {'mode': 'wait', 'kind': 'diagnosis', 'jobId': job_id, 'itemId': 2}
        payload = dict(PAYLOAD, dependency=dependency)
        preview = await self.preview(payload)
        self.assertTrue(preview['usesModel'])
        self.assertTrue(preview['requiresAuthorization'])
        self.assertEqual(preview['dependency'], dependency)
        self.assertEqual(preview['waitingFor'], {'kind': 'diagnosis', 'jobId': job_id, 'itemId': 2,
                                                 'state': 'running'})
        # 发送范围来自本次诊断题目，而不是旧错题。
        self.assertEqual({field['key'] for field in preview['fields']},
                         {'knowledge', 'topic', 'question', 'correctAnswer', 'count'})
        self.assertEqual(next(f for f in preview['fields'] if f['key'] == 'question'),
                         {'key': 'question', 'label': '诊断题目', 'value': DIAG_QUESTIONS[1]['stem']})
        self.assertEqual(next(f for f in preview['fields'] if f['key'] == 'correctAnswer'),
                         {'key': 'correctAnswer', 'label': '诊断参考答案', 'value': DIAG_QUESTIONS[1]['answer']})

        # 未授权：不建立等待、不占用运行位、不发送变式请求（仅已有的一次诊断请求）。
        response = await self.client.post('/round2/tasks/variant', json=payload)
        self.assertEqual(response.status_code, 409, response.text)
        self.assertEqual(response.json()['code'], 'authorization_required')
        listing = await self.get('/round2/tasks')
        self.assertEqual((listing['items'], listing['waiters'], listing['waitingCount']), ([], [], 0))
        self.assertEqual((await self.get('/round2/tasks/dependencies'))['items'], [])
        self.assertEqual(len(self.calls), 1)

        auth = await self.authorize(payload)
        self.assertEqual(auth['dependency'], dependency)
        self.assertEqual(auth['preview']['waitingFor']['state'], 'running')
        body = dict(payload, authorizationId=auth['authorizationId'], submissionId='wait-diag-1')
        response = await self.client.post('/round2/tasks/variant', json=body)
        self.assertEqual(response.status_code, 202, response.text)
        created = response.json()
        self.assertEqual((created['task'], created['job'], created['reused']), (None, None, False))
        self.assertTrue(created['waiting'])
        waiter = created['waiter']
        waiter_id = waiter['id']
        self.assertTrue(waiter_id.startswith('rw_'))
        self.assertEqual(waiter['state'], 'waiting')
        self.assertEqual(waiter['mode'], 'wait')
        self.assertEqual(waiter['target'], {'kind': 'diagnosis', 'jobId': job_id, 'itemId': 2})
        self.assertEqual(waiter['count'], 3)
        self.assertEqual(waiter['authorizationId'], auth['authorizationId'])
        self.assertEqual(len(self.calls), 1)

        # 等待诊断期间仍可独立生成其它来源的变式：等待不占用运行位。
        independent = await self.submit_ok(PAYLOAD_B, submission_id='independent-1')
        done = await self.wait_task(independent['task']['id'])
        self.assertEqual(done['state'], 'completed')
        self.assertEqual(len(self.calls), 2)

        listing = await self.get('/round2/tasks')
        self.assertEqual([item['id'] for item in listing['items']], [independent['task']['id']])
        self.assertEqual(listing['waitingCount'], 1)
        self.assertEqual([(w['id'], w['state']) for w in listing['waiters']], [(waiter_id, 'waiting')])

        # 同一份授权不能被第二次生成复用（换一个提交编号、要求新版本也拒绝）。
        response = await self.client.post('/round2/tasks/variant',
                                          json=dict(payload, authorizationId=auth['authorizationId'],
                                                    newVersion=True))
        self.assertEqual(response.status_code, 409, response.text)
        self.assertEqual(response.json()['code'], 'authorization_used')

        # 同一提交重放：返回同一等待记录，不新建。
        replay = await self.submit_ok(payload, submission_id='wait-diag-1',
                                      auth_id=auth['authorizationId'], status=200)
        self.assertTrue(replay['reused'])
        self.assertTrue(replay['waiting'])
        self.assertIsNone(replay['task'])
        self.assertEqual(replay['waiter']['id'], waiter_id)
        self.assertEqual(len((await self.get('/round2/tasks'))['waiters']), 1)

        # 取消等待：立即生效；随后诊断完成也不会发起变式。
        response = await self.client.post(f'/round2/tasks/waiters/{waiter_id}/cancel', json={})
        self.assertEqual(response.status_code, 200, response.text)
        self.assertTrue(response.json()['cancelled'])
        self.assertEqual(response.json()['waiter']['state'], 'cancelled')
        # 独立任务用掉了默认回复；现在才给诊断请求放行并指定诊断结果。
        self.replies.append(DIAG_REPLY)
        gate.set()
        finished = await self.wait_job(job_id)
        self.assertEqual(finished['state'], 'completed')
        await asyncio.sleep(0.2)
        self.assertEqual(len(self.calls), 2)
        listing = await self.get('/round2/tasks')
        self.assertEqual([item['id'] for item in listing['items']], [independent['task']['id']])
        self.assertEqual([(w['id'], w['state']) for w in listing['waiters']], [(waiter_id, 'cancelled')])
        self.assertEqual(len(self.calls[0]), 2)
        self.assertIn('解方程 $2(x-3)=8$。', self.calls[0][1]['content'])
        self.assertIn('我的作答：2x-3=8，x=5.5', self.calls[0][1]['content'])

    # -- 2. 诊断完成后只为错题 / 部分对题各释放一次，且材料来自诊断题目本身 ----------
    async def test_diagnosis_waiters_generate_only_after_diagnosis_from_diagnosed_questions(self):
        gate, entered = self.arm(1)
        self.replies.append(DIAG_REPLY)
        job = await self.start_diagnosis()
        job_id = job['id']
        await asyncio.wait_for(entered.wait(), 5)

        waits = {}
        for item_id in (2, 3, 1):
            waits[item_id] = await self.create_diagnosis_waiter(job_id, item_id, f'wait-diag-{item_id}')
        self.assertEqual(len(self.calls), 1)
        listing = await self.get('/round2/tasks')
        self.assertEqual(listing['items'], [])
        self.assertEqual(listing['waitingCount'], 3)
        self.assertEqual([w['state'] for w in listing['waiters']], ['waiting'] * 3)

        gate.set()
        finished = await self.wait_job(job_id)
        self.assertEqual(finished['state'], 'completed')
        # 仅轮询诊断作业不会触发变式；释放发生在读取任务 / 依赖时。
        self.assertEqual(len(self.calls), 1)

        dependencies = await self.get('/round2/tasks/dependencies')
        self.assertEqual(dependencies['counts'], {'waiting': 0, 'released': 2, 'paused': 1, 'cancelled': 0})
        by_item = {item['target']['itemId']: item for item in dependencies['items']}
        self.assertEqual(set(by_item), {1, 2, 3})
        # 正确题：暂停并说明原因，不创建任务。
        correct = by_item[1]
        self.assertEqual(correct['state'], 'paused')
        self.assertEqual(correct['reason'], '本次诊断该题作答正确，无需变式训练。')
        self.assertEqual((correct['taskId'], correct['versionId']), ('', ''))
        # 错题 / 部分对题：各释放为一个新任务，版本从 1 开始，授权被转绑。
        released = {}
        for item_id in (2, 3):
            waiter = by_item[item_id]
            self.assertEqual(waiter['state'], 'released')
            self.assertEqual(waiter['reason'], '')
            self.assertEqual(waiter['version'], 1)
            self.assertTrue(waiter['taskId'])
            self.assertEqual(waiter['versionId'], f"v:{waiter['taskId']}:1")
            self.assertEqual(waiter['authorizationId'], waits[item_id][1]['authorizationId'])
            self.assertTrue(waiter['releasedAt'])
            released[item_id] = waiter

        done = {}
        for item_id in (2, 3):
            done[item_id] = await self.wait_task(released[item_id]['taskId'])
        self.assertEqual(len(self.calls), 3)  # 1 次诊断 + 2 次变式
        shared = dict(mode='wait', kind='diagnosis', jobId=job_id)
        # 第 2 题知识点“分配律”不属于内置概念 → 按原词发送；第 3 题“一次函数图像”映射到概念“一次函数”。
        expected_source = {
            2: {'knowledge': '分配律', 'topic': '分配律', 'subject': '', 'stem': '解方程 $2(x-3)=8$。',
                'answer': 'x=7'},
            3: {'knowledge': '一次函数', 'topic': '一次函数图像', 'subject': '数学',
                'stem': '一次函数 $y=kx+b$ 中，$b$ 叫____。', 'answer': '截距'},
        }
        for item_id in (2, 3):
            view = done[item_id]
            expected = expected_source[item_id]
            self.assertEqual(view['state'], 'completed')
            self.assertEqual(view['result']['source'], 'ai')
            self.assertEqual(len(view['result']['items']), 3)
            self.assertEqual(view['modelCalls'], 1)
            self.assertEqual(view['dependency'], dict(shared, itemId=item_id))
            self.assertEqual(view['waiterId'], released[item_id]['id'])
            self.assertEqual(view['source']['knowledge'], expected['knowledge'])
            self.assertEqual(view['source']['topic'], expected['topic'])
            self.assertEqual(view['source']['subject'], expected['subject'])
            self.assertEqual(view['source']['mistakeId'], '')
            self.assertEqual(view['version'], 1)
            prompt = self.calls[1 + (item_id - 2)][-1]['content']
            self.assertIn('诊断题目', prompt)
            self.assertIn(expected['stem'], prompt)
            self.assertIn(expected['answer'], prompt)
            self.assertIn('知识点：' + expected['knowledge'], prompt)
            self.assertIn('主题：' + expected['topic'], prompt)
            # 绝不夹带旧错题、旧错因或上次会话内容。
            for leaked in ('2x - 3 = 5', '负数移项', '计算失误', '源错题', '再次出题错误'):
                self.assertNotIn(leaked, prompt)

        # 同一提交重放：返回已释放的同一任务，不新增请求。
        payload2, auth2, waiter2, _body2 = waits[2]
        replay = await self.submit_ok(payload2, submission_id='wait-diag-2',
                                      auth_id=auth2['authorizationId'], status=200)
        self.assertEqual(replay['task']['id'], released[2]['taskId'])
        self.assertTrue(replay['reused'])
        self.assertFalse(replay['waiting'])
        self.assertEqual(replay['dependency'], dict(shared, itemId=2))
        self.assertEqual(len(self.calls), 3)

        # 正确题：预览、授权、新提交都明确拒绝，不产生任务或等待。
        correct_payload = waits[1][0]
        response = await self.client.post('/round2/tasks/variant/preview', json=correct_payload)
        self.assertEqual(response.status_code, 409, response.text)
        self.assertEqual(response.json()['code'], 'diagnosis_item_correct')
        response = await self.client.post('/round2/tasks/variant/authorize',
                                          json=dict(correct_payload, confirm=True, fingerprint='vf_x'))
        self.assertEqual(response.status_code, 409, response.text)
        self.assertEqual(response.json()['code'], 'diagnosis_item_correct')
        response = await self.client.post('/round2/tasks/variant',
                                          json=dict(correct_payload, authorizationId='',
                                                    submissionId='fresh-correct', newVersion=True))
        self.assertEqual(response.status_code, 409, response.text)
        self.assertEqual(response.json()['code'], 'diagnosis_item_correct')
        # 既有等待按提交编号幂等重放：仍是暂停记录，不发送请求。
        replay = await self.submit_ok(correct_payload, submission_id='wait-diag-1', auth_id='', status=200)
        self.assertTrue(replay['reused'])
        self.assertEqual(replay['waiter']['id'], waits[1][2])
        self.assertEqual(replay['waiter']['state'], 'paused')
        self.assertEqual(len(self.calls), 3)

    # -- 3. 诊断失败：等待暂停、不发送；之后重放不误发 ---------------------------
    async def test_failed_diagnosis_pauses_waiting_without_sending(self):
        gate, entered = self.arm(1)
        self.replies.append('__ERROR__')
        job = await self.start_diagnosis()
        job_id = job['id']
        await asyncio.wait_for(entered.wait(), 5)
        payload, auth, waiter_id, body = await self.create_diagnosis_waiter(job_id, 2, 'wait-fail')
        self.assertEqual(len(self.calls), 1)

        # 放行诊断请求：上游返回错误，诊断作业失败。
        gate.set()
        failed = await self.wait_job(job_id, states=('failed',))
        self.assertEqual(failed['state'], 'failed')
        waiter = await self.wait_waiter(waiter_id)
        self.assertEqual(waiter['state'], 'paused')
        self.assertEqual(waiter['reason'], '本次诊断未完成，未发起变式生成；请重新选择。')
        self.assertEqual((waiter['taskId'], waiter['versionId']), ('', ''))
        self.assertEqual(len(self.calls), 1)
        listing = await self.get('/round2/tasks')
        self.assertEqual(listing['items'], [])
        self.assertEqual(listing['waitingCount'], 1)
        self.assertEqual([(w['id'], w['state']) for w in listing['waiters']], [(waiter_id, 'paused')])

        # 同一提交重放：返回暂停记录，不发送。
        replay = await self.submit_ok(payload, submission_id='wait-fail',
                                      auth_id=auth['authorizationId'], status=200)
        self.assertTrue(replay['reused'])
        self.assertTrue(replay['waiting'])
        self.assertEqual(replay['waiter']['id'], waiter_id)
        self.assertEqual(replay['waiter']['state'], 'paused')
        # 不带提交编号重提交：复用同一等待需求，仍不发送。
        replay = await self.submit_ok(payload, auth_id=auth['authorizationId'], status=200)
        self.assertTrue(replay['reused'])
        self.assertEqual(replay['waiter']['id'], waiter_id)
        self.assertEqual(replay['waiter']['state'], 'paused')

        # 新的提交编号 / 重新授权都明确失败：不能基于已失败的诊断生成。
        response = await self.client.post('/round2/tasks/variant/preview',
                                          json=dict(payload, submissionId='wait-fail-new'))
        self.assertEqual(response.status_code, 409, response.text)
        self.assertEqual(response.json()['code'], 'dependency_failed')
        response = await self.client.post('/round2/tasks/variant/authorize',
                                          json=dict(payload, confirm=True,
                                                    fingerprint=auth['preview']['fingerprint']))
        self.assertEqual(response.status_code, 409, response.text)
        self.assertEqual(response.json()['code'], 'dependency_failed')
        response = await self.client.post('/round2/tasks/variant',
                                          json=dict(payload, submissionId='wait-fail-new', newVersion=True))
        self.assertEqual(response.status_code, 409, response.text)
        self.assertEqual(response.json()['code'], 'dependency_failed')
        self.assertEqual(len(self.calls), 1)
        self.assertEqual((await self.get('/round2/tasks'))['items'], [])

    # -- 4. 诊断被取消：等待暂停、不发送 -----------------------------------------
    async def test_cancelled_diagnosis_pauses_waiting_without_sending(self):
        gate, entered = self.arm(1)
        job = await self.start_diagnosis()
        job_id = job['id']
        await asyncio.wait_for(entered.wait(), 5)
        payload, auth, waiter_id, body = await self.create_diagnosis_waiter(job_id, 3, 'wait-cancelled')
        self.assertEqual(len(self.calls), 1)

        response = await self.client.delete('/jobs/' + job_id)
        self.assertEqual(response.status_code, 200, response.text)
        cancelled = await self.wait_job(job_id, states=('cancelled',))
        self.assertEqual(cancelled['state'], 'cancelled')
        waiter = await self.wait_waiter(waiter_id)
        self.assertEqual(waiter['state'], 'paused')
        self.assertEqual(waiter['reason'], '本次诊断未完成，未发起变式生成；请重新选择。')
        self.assertEqual(len(self.calls), 1)
        self.assertEqual((await self.get('/round2/tasks'))['items'], [])

    # -- 5. 取消等待：释放授权但不消耗次数；之后仍可正式发起一次生成 -------------
    async def test_cancelling_waiter_releases_authorization_without_sending(self):
        gate, entered = self.arm(1)
        self.replies.append(DIAG_REPLY)
        job = await self.start_diagnosis()
        job_id = job['id']
        await asyncio.wait_for(entered.wait(), 5)
        payload, auth, waiter_id, body = await self.create_diagnosis_waiter(job_id, 2, 'cancel-wait')

        response = await self.client.post(f'/round2/tasks/waiters/{waiter_id}/cancel', json={})
        self.assertEqual(response.status_code, 200, response.text)
        data = response.json()
        self.assertTrue(data['cancelled'])
        self.assertEqual(data['waiter']['state'], 'cancelled')
        self.assertEqual(data['waiter']['reason'], '已取消等待。')
        self.assertTrue(data['waiter']['cancelledAt'])
        # 幂等：再次取消仍成功，不报错。
        again = await self.client.post(f'/round2/tasks/waiters/{waiter_id}/cancel', json={})
        self.assertEqual(again.status_code, 200, again.text)
        self.assertTrue(again.json()['cancelled'])

        gate.set()
        finished = await self.wait_job(job_id)
        self.assertEqual(finished['state'], 'completed')
        dependencies = await self.get('/round2/tasks/dependencies')
        self.assertEqual(dependencies['counts'], {'waiting': 0, 'released': 0, 'paused': 0, 'cancelled': 1})
        self.assertEqual([(item['id'], item['state']) for item in dependencies['items']],
                         [(waiter_id, 'cancelled')])
        self.assertEqual(len(self.calls), 1)
        self.assertEqual((await self.get('/round2/tasks'))['items'], [])

        # 取消后重新发起：原授权可再次使用，只生成一次、只消耗 1 次请求。
        done = await self.submit_ok(dict(payload, newVersion=True), submission_id='after-cancel',
                                    auth_id=auth['authorizationId'])
        view = await self.wait_task(done['task']['id'])
        self.assertEqual(view['state'], 'completed')
        self.assertEqual(view['result']['source'], 'ai')
        self.assertEqual(len(view['result']['items']), 3)
        self.assertEqual(view['dependency'], {'mode': 'wait', 'kind': 'diagnosis', 'jobId': job_id, 'itemId': 2})
        self.assertEqual(len(self.calls), 2)
        prompt = self.calls[1][-1]['content']
        self.assertEqual(prompt.count('解方程 $2(x-3)=8$。'), 1)
        self.assertNotIn('2x - 3 = 5', prompt)

    # -- 6. 等待期间授权过期：暂停、不发送 ---------------------------------------
    async def test_expired_authorization_while_waiting_pauses_without_sending(self):
        gate, entered = self.arm(1)
        self.replies.append(DIAG_REPLY)
        job = await self.start_diagnosis()
        job_id = job['id']
        await asyncio.wait_for(entered.wait(), 5)
        payload, auth, waiter_id, body = await self.create_diagnosis_waiter(job_id, 2, 'expire-wait')

        gate.set()
        with patch.object(round2_tasks, 'utcnow', lambda: utcnow() + timedelta(seconds=601)):
            finished = await self.wait_job(job_id)
            self.assertEqual(finished['state'], 'completed')
            # 在授权已过期的时刻触发释放：绝不能发送变式请求。
            listing = await self.get('/round2/tasks/dependencies')
        self.assertEqual([(item['id'], item['state']) for item in listing['items']], [(waiter_id, 'paused')])
        waiter = listing['items'][0]
        self.assertEqual(waiter['reason'], '本次变式生成的授权已失效，未发送模型请求；请重新选择并授权。')
        self.assertEqual((waiter['taskId'], waiter['versionId']), ('', ''))
        await asyncio.sleep(0.2)
        self.assertEqual(len(self.calls), 1)
        self.assertEqual((await self.get('/round2/tasks'))['items'], [])

    # -- 7. 等待运行中的任务：不占位、不发新请求，完成后指向同一版本 -------------
    async def test_waiting_for_running_task_releases_to_existing_version_without_extra_request(self):
        gate, entered = self.arm(1)
        first = await self.submit_ok(PAYLOAD, submission_id='wait-target-1')
        target_id = first['task']['id']
        await asyncio.wait_for(entered.wait(), 5)
        target_view = await self.get('/round2/tasks/' + target_id)

        dependency = {'mode': 'wait', 'kind': 'task', 'taskId': target_id}
        payload = dict(PAYLOAD, dependency=dependency)
        preview = await self.preview(payload)
        self.assertFalse(preview['usesModel'])
        self.assertFalse(preview['requiresAuthorization'])
        self.assertFalse(preview['alreadyReady'])
        self.assertEqual(preview['dependency'], dependency)
        self.assertEqual(preview['requestLimit'], 0)
        self.assertEqual(preview['fields'], [])
        self.assertEqual(preview['waitingFor'], {'kind': 'task', 'taskId': target_id, 'version': 1,
                                                 'state': 'running', 'title': target_view['title']})

        created = await self.submit_ok(payload, submission_id='wait-task-1', auth_id='')
        self.assertTrue(created['waiting'])
        self.assertEqual((created['task'], created['job'], created['reused']), (None, None, False))
        waiter = created['waiter']
        waiter_id = waiter['id']
        self.assertEqual(waiter['target'], {'kind': 'task', 'taskId': target_id, 'version': 1})
        self.assertEqual(waiter['authorizationId'], '')
        self.assertEqual(waiter['state'], 'waiting')
        self.assertEqual(len(self.calls), 1)
        listing = await self.get('/round2/tasks')
        self.assertEqual([item['id'] for item in listing['items']], [target_id])
        self.assertEqual(listing['waitingCount'], 1)

        gate.set()
        done = await self.wait_task(target_id)
        self.assertEqual(done['state'], 'completed')
        view = await self.wait_waiter(waiter_id)
        self.assertEqual(view['state'], 'released')
        self.assertEqual(view['reason'], '')
        self.assertEqual(view['taskId'], target_id)
        self.assertEqual(view['version'], 1)
        self.assertEqual(view['versionId'], f'v:{target_id}:1')
        self.assertTrue(view['resultReady'])
        self.assertTrue(view['resultCurrent'])
        self.assertFalse(view['adopted'])
        self.assertTrue(view['releasedAt'])
        self.assertEqual(len(self.calls), 1)
        self.assertEqual([item['id'] for item in (await self.get('/round2/tasks'))['items']], [target_id])

        # 同提交重放：返回已释放任务，不新建、不请求。
        replay = await self.submit_ok(payload, submission_id='wait-task-1', auth_id='', status=200)
        self.assertEqual(replay['task']['id'], target_id)
        self.assertTrue(replay['reused'])
        self.assertFalse(replay['waiting'])
        self.assertEqual(replay['waiter']['state'], 'released')
        self.assertEqual(len(self.calls), 1)

    # -- 8. 等待的任务被新版本取代：暂停、不发送、不回退旧版本 --------------------
    async def test_waiting_for_superseded_task_pauses_without_sending(self):
        gate, entered = self.arm(1)
        first = await self.submit_ok(PAYLOAD, submission_id='superseded-a')
        first_id = first['task']['id']
        await asyncio.wait_for(entered.wait(), 5)
        dependency = {'mode': 'wait', 'kind': 'task', 'taskId': first_id}
        created = await self.submit_ok(dict(PAYLOAD, dependency=dependency), submission_id='wait-superseded',
                                       auth_id='')
        waiter_id = created['waiter']['id']

        # 等待期间发起新版本：新版本先完成并成为当前有效结果。
        second = await self.submit_ok(dict(PAYLOAD, newVersion=True), submission_id='superseded-b')
        second_id = second['task']['id']
        self.assertEqual(second['task']['version'], 2)
        done2 = await self.wait_task(second_id)
        self.assertEqual(done2['state'], 'completed')
        self.assertEqual(len(self.calls), 2)

        listing = await self.get('/round2/tasks')
        by_id = {item['id']: item for item in listing['items']}
        self.assertEqual(set(by_id), {first_id, second_id})
        self.assertTrue(by_id[first_id]['stale'])
        self.assertEqual(by_id[first_id]['supersededBy'], second_id)
        self.assertEqual(by_id[first_id]['state'], 'running')
        self.assertEqual([(w['id'], w['state']) for w in listing['waiters']], [(waiter_id, 'waiting')])

        # 旧任务晚到：仍是完成态，但不能成为有效结果、不能采用、也不能被等待使用。
        gate.set()
        old = await self.wait_task(first_id)
        self.assertEqual(old['state'], 'completed')
        self.assertTrue(old['stale'])
        self.assertFalse(old['resultCurrent'])
        self.assertFalse(old['adoptable'])
        self.assertEqual(len(self.calls), 2)
        waiter = await self.wait_waiter(waiter_id)
        self.assertEqual(waiter['state'], 'paused')
        self.assertEqual(waiter['reason'], '该版本已被更新版本取代，请重新选择。')
        self.assertEqual((waiter['taskId'], waiter['versionId']), ('', ''))
        self.assertEqual(len(self.calls), 2)
        self.assertEqual(sorted(item['id'] for item in (await self.get('/round2/tasks'))['items']),
                         sorted([first_id, second_id]))

        # 旧版本不能被“使用已有版本”悄悄回退。
        response = await self.client.post('/round2/tasks/variant/preview',
                                          json=dict(PAYLOAD, dependency={'mode': 'use', 'kind': 'version',
                                                                         'taskId': first_id,
                                                                         'versionId': f'v:{first_id}:1'}))
        self.assertEqual(response.status_code, 409, response.text)
        self.assertEqual(response.json()['code'], 'dependency_invalid')
        self.assertEqual(response.json()['detail'], '所选版本已被更新版本取代，请重新选择要使用的版本。')

        choices = await self.choices(PAYLOAD)
        self.assertFalse(choices['dependencyRequired'])
        self.assertFalse(choices['noVersionAvailable'])
        self.assertEqual(choices['reason'], '已有可用版本，可直接使用，无需重新生成。')
        self.assertEqual(choices['options'], [{
            'id': 'use:' + second_id, 'mode': 'use', 'kind': 'version', 'taskId': second_id, 'version': 2,
            'versionId': f'v:{second_id}:2', 'adopted': False, 'current': True, 'state': 'completed',
            'title': done2['title'], 'label': '使用第 2 版（当前结果）'}])

    # -- 9. 等待的任务被取消：暂停、不发送 ---------------------------------------
    async def test_waiting_for_cancelled_task_pauses_without_sending(self):
        gate, entered = self.arm(1)
        first = await self.submit_ok(PAYLOAD, submission_id='cancel-target')
        target_id = first['task']['id']
        await asyncio.wait_for(entered.wait(), 5)
        dependency = {'mode': 'wait', 'kind': 'task', 'taskId': target_id}
        created = await self.submit_ok(dict(PAYLOAD, dependency=dependency), submission_id='wait-cancelled',
                                       auth_id='')
        waiter_id = created['waiter']['id']

        response = await self.client.post(f'/round2/tasks/{target_id}/cancel', json={})
        self.assertEqual(response.status_code, 200, response.text)
        self.assertTrue(response.json()['cancelled'])
        self.assertEqual(response.json()['task']['state'], 'cancelled')

        waiter = await self.wait_waiter(waiter_id)
        self.assertEqual(waiter['state'], 'paused')
        self.assertEqual(waiter['reason'], '前置任务已取消，未生成后续内容；请重新选择。')
        self.assertEqual(len(self.calls), 1)
        self.assertEqual([item['id'] for item in (await self.get('/round2/tasks'))['items']], [target_id])

    # -- 10. 使用已有版本：不调用模型、不新建任务、不要求授权 ---------------------
    async def test_using_existing_version_reuses_result_without_model_request(self):
        created = await self.submit_ok(PAYLOAD, submission_id='use-base')
        task_id = created['task']['id']
        done = await self.wait_task(task_id)
        self.assertEqual(done['state'], 'completed')
        self.assertEqual(len(self.calls), 1)
        version_id = f'v:{task_id}:1'
        dependency = {'mode': 'use', 'kind': 'version', 'taskId': task_id, 'versionId': version_id}
        payload = dict(PAYLOAD, dependency=dependency)

        preview = await self.preview(payload)
        self.assertFalse(preview['usesModel'])
        self.assertFalse(preview['requiresAuthorization'])
        self.assertFalse(preview['requiresConfirm'])
        self.assertTrue(preview['alreadyReady'])
        self.assertEqual(preview['fingerprint'], '')
        self.assertEqual(preview['requestLimit'], 0)
        self.assertEqual(preview['maxRequests'], 0)
        self.assertEqual(preview['dependency'], dependency)
        self.assertEqual(preview['usedVersion']['taskId'], task_id)
        self.assertEqual(preview['usedVersion']['version'], 1)
        self.assertEqual(preview['usedVersion']['versionId'], version_id)
        self.assertTrue(preview['usedVersion']['current'])
        self.assertFalse(preview['usedVersion']['adopted'])

        # 选用已有版本不发送资料，不需要也不产生授权。
        response = await self.client.post('/round2/tasks/variant/authorize',
                                          json=dict(payload, confirm=True, fingerprint='vf_x'))
        self.assertEqual(response.status_code, 409, response.text)
        self.assertEqual(response.json()['code'], 'authorization_not_required')

        reused = await self.submit_ok(payload, auth_id='', status=200)
        self.assertTrue(reused['reused'])
        self.assertFalse(reused['waiting'])
        self.assertIsNone(reused['job'])
        self.assertEqual(reused['task']['id'], task_id)
        self.assertEqual(reused['task']['state'], 'completed')
        self.assertEqual(reused['task']['result']['source'], 'ai')
        self.assertEqual(reused['dependency'], dependency)
        self.assertEqual(reused['usedVersion']['taskId'], task_id)
        self.assertEqual(reused['usedVersion']['versionId'], version_id)
        self.assertEqual(len(self.calls), 1)
        listing = await self.get('/round2/tasks')
        self.assertEqual([item['id'] for item in listing['items']], [task_id])
        self.assertEqual(listing['waiters'], [])

        # versionId 省略时绑定到该任务当前版本；写错版本号明确拒绝。
        loose = await self.preview(dict(PAYLOAD, dependency={'mode': 'use', 'kind': 'version',
                                                              'taskId': task_id}))
        self.assertEqual(loose['usedVersion']['versionId'], version_id)
        response = await self.client.post('/round2/tasks/variant/preview',
                                          json=dict(PAYLOAD, dependency={'mode': 'use', 'kind': 'version',
                                                                         'taskId': task_id,
                                                                         'versionId': f'v:{task_id}:9'}))
        self.assertEqual(response.status_code, 409, response.text)
        self.assertEqual(response.json()['code'], 'dependency_invalid')
        self.assertEqual(response.json()['detail'], '所选版本已变化，请重新选择要使用的版本。')
        response = await self.client.post('/round2/tasks/variant',
                                          json=dict(PAYLOAD, dependency={'mode': 'use', 'kind': 'version',
                                                                         'taskId': MISSING_TASK}))
        self.assertEqual(response.status_code, 409, response.text)
        self.assertEqual(response.json()['code'], 'dependency_invalid')
        self.assertEqual(response.json()['detail'], '所选版本已不可用，请重新选择。')

        # 可选列表：等待当前在途任务 / 使用已完成版本，并随采用状态更新。
        choices = await self.choices(PAYLOAD)
        self.assertFalse(choices['dependencyRequired'])
        self.assertFalse(choices['noVersionAvailable'])
        self.assertEqual(choices['reason'], '已有可用版本，可直接使用，无需重新生成。')
        self.assertEqual(choices['options'], [{
            'id': 'use:' + task_id, 'mode': 'use', 'kind': 'version', 'taskId': task_id, 'version': 1,
            'versionId': version_id, 'adopted': False, 'current': True, 'state': 'completed',
            'title': done['title'], 'label': '使用第 1 版（当前结果）'}])

        response = await self.client.post(f'/round2/tasks/{task_id}/adopt', json={})
        self.assertEqual(response.status_code, 200, response.text)
        choices = await self.choices(PAYLOAD)
        self.assertEqual(len(choices['options']), 1)
        self.assertTrue(choices['options'][0]['adopted'])
        self.assertEqual(choices['options'][0]['label'], '使用第 1 版（已采用）')

        adopted_payload = dict(payload, auth_id='')
        reused = await self.submit_ok(payload, auth_id='', status=200)
        self.assertEqual(reused['task']['id'], task_id)
        self.assertTrue(reused['usedVersion']['adopted'])
        self.assertEqual(len(self.calls), 1)

        # dependsOn 为兼容别名，效果相同。
        alias = await self.preview(dict(PAYLOAD, dependsOn=dependency))
        self.assertEqual(alias['usedVersion']['taskId'], task_id)
        self.assertEqual(alias['dependency'], dependency)

    # -- 11. 可选依赖列表：普通来源与诊断场景的文案 / 选项 -----------------------
    async def test_dependency_choices_for_diagnosis_and_normal_sources(self):
        empty = await self.choices(PAYLOAD)
        self.assertFalse(empty['dependencyRequired'])
        self.assertTrue(empty['noVersionAvailable'])
        self.assertEqual(empty['options'], [])
        self.assertEqual(empty['reason'], '当前没有可用版本，可直接生成。')

        # 普通来源有在途新版本：只能等待它（暂无可用版本）。
        gate, entered = self.arm(1)
        running = await self.submit_ok(PAYLOAD, submission_id='choice-target')
        target_id = running['task']['id']
        await asyncio.wait_for(entered.wait(), 5)
        waiting = await self.choices(PAYLOAD)
        self.assertTrue(waiting['dependencyRequired'])
        self.assertTrue(waiting['noVersionAvailable'])
        self.assertEqual(waiting['reason'], '当前有正在生成的新版本，可以等待它完成；暂无可用版本。')
        self.assertEqual(waiting['options'], [{
            'id': 'wait:' + target_id, 'mode': 'wait', 'kind': 'task', 'taskId': target_id, 'version': 1,
            'state': 'running', 'title': running['task']['title'],
            'label': '等待第 1 版：' + running['task']['title']}])
        gate.set()
        done = await self.wait_task(target_id)
        self.assertEqual(done['state'], 'completed')

        # 诊断进行中：只能等待本次诊断（该题尚无版本）。
        gate_d, entered_d = self.arm(2)
        self.replies.append(DIAG_REPLY)
        job = await self.start_diagnosis()
        job_id = job['id']
        await asyncio.wait_for(entered_d.wait(), 5)
        body = dict(PAYLOAD, diagnosisJobId=job_id, diagnosisItemId=2)
        options = await self.choices(body)
        self.assertTrue(options['dependencyRequired'])
        self.assertTrue(options['noVersionAvailable'])
        self.assertTrue(options['reason'].startswith('本次诊断仍在进行中'))
        self.assertEqual(options['options'], [{
            'id': 'wait:diagnosis', 'mode': 'wait', 'kind': 'diagnosis', 'jobId': job_id, 'itemId': 2,
            'state': 'running', 'label': '等待本次诊断完成后再生成变式（第 2 题）'}])

        # 诊断完成且该题需要巩固：可直接使用本次诊断结果。
        gate_d.set()
        finished = await self.wait_job(job_id)
        self.assertEqual(finished['state'], 'completed')
        ready = await self.choices(body)
        self.assertTrue(ready['dependencyRequired'])
        self.assertTrue(ready['noVersionAvailable'])
        self.assertEqual(ready['reason'], '本次诊断已完成且该题需要巩固：可以基于本次诊断结果生成变式，或使用已有版本。')
        self.assertEqual(ready['options'], [{
            'id': 'diagnosis:current', 'mode': 'wait', 'kind': 'diagnosis', 'jobId': job_id, 'itemId': 2,
            'state': 'completed', 'label': '使用本次诊断结果（第 2 题）'}])
        # 用 dependency 形式询问与 diagnosisJobId / diagnosisItemId 等价。
        same = await self.choices(dict(PAYLOAD, dependency={'mode': 'wait', 'kind': 'diagnosis',
                                                            'jobId': job_id, 'itemId': 2}))
        self.assertEqual(same['options'], ready['options'])

        correct = await self.choices(dict(PAYLOAD, diagnosisJobId=job_id, diagnosisItemId=1))
        self.assertFalse(correct['dependencyRequired'])
        self.assertEqual(correct['options'], [])
        self.assertEqual(correct['reason'], '本次诊断该题作答正确，无需变式训练。')

        missing = await self.choices(dict(PAYLOAD, diagnosisJobId=MISSING_JOB, diagnosisItemId=2))
        self.assertEqual(missing['options'], [])
        self.assertEqual(missing['reason'], '本次诊断已不可用，请重新选择。')
        unknown = await self.choices(dict(PAYLOAD, diagnosisJobId=job_id, diagnosisItemId=99))
        self.assertEqual(unknown['options'], [])
        self.assertEqual(unknown['reason'], '本次诊断未包含所选题目，请重新选择。')

    # -- 12. 参数校验与账户隔离 -------------------------------------------------
    async def test_dependency_validation_and_account_isolation(self):
        bad_shapes = [
            'diagnosis:1',
            {'mode': 'unknown'},
            {'mode': 'use', 'kind': 'version', 'taskId': '../bad'},
            {'mode': 'use', 'kind': 'task', 'taskId': MISSING_TASK},
            {'mode': 'wait', 'kind': 'diagnosis', 'jobId': 'not valid', 'itemId': 2},
            {'mode': 'wait', 'kind': 'diagnosis', 'jobId': MISSING_JOB, 'itemId': '2'},
            {'mode': 'wait', 'kind': 'diagnosis', 'jobId': MISSING_JOB, 'itemId': True},
            {'mode': 'wait', 'kind': 'task', 'taskId': ''},
            {'mode': 'wait', 'kind': 'mystery', 'taskId': MISSING_TASK},
        ]
        for dep in bad_shapes:
            response = await self.client.post('/round2/tasks/variant/preview',
                                              json=dict(PAYLOAD, dependency=dep))
            self.assertEqual(response.status_code, 422, '%r -> %s' % (dep, response.text))
        for dep in bad_shapes[:4]:
            response = await self.client.post('/round2/tasks/variant', json=dict(PAYLOAD, dependency=dep))
            self.assertEqual(response.status_code, 422, '%r -> %s' % (dep, response.text))
        self.assertEqual((await self.get('/round2/tasks'))['waiters'], [])
        self.assertEqual(len(self.calls), 0)

        # 当前账户：一个运行中的任务，以及等待它的记录。
        gate, entered = self.arm(1)
        first = await self.submit_ok(PAYLOAD, submission_id='iso-base')
        task_id = first['task']['id']
        await asyncio.wait_for(entered.wait(), 5)
        dep_wait = {'mode': 'wait', 'kind': 'task', 'taskId': task_id}
        submitted = await self.submit_ok(dict(PAYLOAD, dependency=dep_wait), submission_id='iso-wait',
                                         auth_id='')
        waiter_id = submitted['waiter']['id']

        # 另一账户：不能选用 / 等待 / 取消当前账户的任务、等待或授权。
        await self.login('student2')
        use_dep = {'mode': 'use', 'kind': 'version', 'taskId': task_id, 'versionId': f'v:{task_id}:1'}
        for path in ('/round2/tasks/variant/preview', '/round2/tasks/variant'):
            response = await self.client.post(path, json=dict(PAYLOAD, dependency=use_dep))
            self.assertEqual(response.status_code, 409, response.text)
            self.assertEqual(response.json()['code'], 'dependency_invalid')
        response = await self.client.post('/round2/tasks/variant/preview',
                                          json=dict(PAYLOAD, dependency=dep_wait))
        self.assertEqual(response.status_code, 409, response.text)
        self.assertEqual(response.json()['code'], 'dependency_unavailable')
        response = await self.client.post(f'/round2/tasks/waiters/{waiter_id}/cancel', json={})
        self.assertEqual(response.status_code, 404, response.text)
        self.assertEqual((await self.get('/round2/tasks/dependencies'))['items'], [])
        self.assertEqual((await self.get('/round2/tasks'))['items'], [])
        self.assertEqual(len(self.calls), 1)

        # 原账户的等待未被另一账户影响。
        await self.login('student')
        waiting = await self.get('/round2/tasks/dependencies')
        self.assertEqual([(item['id'], item['state']) for item in waiting['items']], [(waiter_id, 'waiting')])
        self.assertEqual(len(self.calls), 1)

        # 当前账户发起诊断（运行中）：其它账户不能把它当作依赖，也不能询问其结果。
        gate_d, entered_d = self.arm(2)
        self.replies.append(DIAG_REPLY)
        job = await self.start_diagnosis()
        job_id = job['id']
        await asyncio.wait_for(entered_d.wait(), 5)
        diag_dep = {'mode': 'wait', 'kind': 'diagnosis', 'jobId': job_id, 'itemId': 2}
        await self.login('student2')
        response = await self.client.post('/round2/tasks/variant/preview',
                                          json=dict(PAYLOAD, dependency=diag_dep))
        self.assertEqual(response.status_code, 409, response.text)
        self.assertEqual(response.json()['code'], 'dependency_unavailable')
        other_choices = await self.choices(dict(PAYLOAD, diagnosisJobId=job_id, diagnosisItemId=2))
        self.assertEqual(other_choices['options'], [])
        self.assertEqual(other_choices['reason'], '本次诊断已不可用，请重新选择。')
        await self.login('student')
        own_choices = await self.choices(dict(PAYLOAD, diagnosisJobId=job_id, diagnosisItemId=2))
        self.assertEqual(own_choices['options'][0]['id'], 'wait:diagnosis')

        # 收尾：先放行诊断（取走诊断回复），再放行变式任务（取默认有效回复）。
        gate_d.set()
        self.assertEqual((await self.wait_job(job_id))['state'], 'completed')
        gate.set()
        done = await self.wait_task(task_id)
        self.assertEqual(done['state'], 'completed')
        self.assertEqual(done['result']['source'], 'ai')
        view = await self.wait_waiter(waiter_id)
        self.assertEqual(view['state'], 'released')
        self.assertEqual(view['taskId'], task_id)
        self.assertEqual(len(self.calls), 2)


if __name__ == '__main__':
    unittest.main()
