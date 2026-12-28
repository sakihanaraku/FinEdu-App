"""2A 授权与调度 / 2B 后台任务：用假模型服务验证变式生成的授权、排队、重试、取消与版本保护。"""
from __future__ import annotations

import asyncio
import base64
import json
import os
import tempfile
import time
import unittest
from datetime import timedelta
from pathlib import Path
from unittest.mock import patch

import httpx

from backend import learning_coach as lc
from backend.accounts import AccountStore
from backend.agent import Generation, Scheduler
from backend.api import SECRET_ENV, create_app
from backend.providers import deepseek
from backend.round2 import tasks as round2_tasks
from backend.round2.contracts import Round2Conflict, iso, utcnow
from backend.vault import Vault, dpapi
from backend.workspace import Workspace
from round2_support import make_store
from tests.test_coach import _seed
from tests.test_variant_ai import GOOD

PAYLOAD = {'mistakeId': '001', 'count': 3, 'model': 'mock', 'effort': 'low'}
PAYLOAD_B = {'mistakeId': '002', 'count': 3, 'model': 'mock', 'effort': 'low'}
BAD_CANDIDATE = {'type': 'fill', 'kind': 'equation', 'expression': '2x+5=11',
                 'stem': '解方程：2x+5=11', 'answer': 'x=4', 'explanation': '错误答案', 'focus': '移项'}
MATH_CONCEPTS = ['负数移项', '判别式', '配方法', '等式性质', '因式分解']

KIND_TASK = round2_tasks.KIND_TASK
KIND_AUTH = round2_tasks.KIND_AUTH
KIND_FOCUS = round2_tasks.KIND_FOCUS


class MockProvider:
    """可门控的假服务：记录每次请求，按放行顺序返回预设内容。"""

    def __init__(self):
        self.calls: list = []
        self.replies: list[str] = []
        self.gates: dict[int, asyncio.Event] = {}
        self.entered: dict[int, asyncio.Event] = {}
        self.default = json.dumps({'questions': GOOD[:3]}, ensure_ascii=False)

    async def handler(self, request):
        if request.url.path == '/models':
            return httpx.Response(200, json={'data': [
                {'id': 'mock', 'input_modalities': ['text'], 'output_modalities': ['text'],
                 'effort': {'supported_levels': ['low', 'high'], 'default_level': 'low'}},
                {'id': 'mock2', 'input_modalities': ['text'], 'output_modalities': ['text'],
                 'effort': {'supported_levels': ['low'], 'default_level': 'low'}},
            ]})
        index = len(self.calls) + 1
        self.calls.append(json.loads(request.content)['messages'])
        entered = self.entered.get(index)
        if entered is not None:
            entered.set()
        gate = self.gates.get(index)
        if gate is not None:
            await gate.wait()
        reply = self.replies.pop(0) if self.replies else self.default
        if reply == '__ERROR__':
            return httpx.Response(500, json={'error': {'message': 'fake upstream failure'}})
        return httpx.Response(200, json={'choices': [{'finish_reason': 'stop',
                                                      'message': {'content': reply}}]})


class VariantTaskApiBase(unittest.IsolatedAsyncioTestCase):
    """共享夹具：真实路由 + 应用调度器 + 可门控假模型服务。"""

    async def asyncSetUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        self.provider_fake = MockProvider()
        self.calls = self.provider_fake.calls
        self.replies = self.provider_fake.replies
        self.gates = self.provider_fake.gates
        self.entered = self.provider_fake.entered
        api = create_app('test', Vault(self.root / 'test.dpapi'), httpx.MockTransport(self.provider_fake.handler),
                         AccountStore(self.root / 'account.sqlite3'))
        self.lifespan = api.router.lifespan_context(api)
        await self.lifespan.__aenter__()
        self.client = httpx.AsyncClient(base_url='http://test', transport=httpx.ASGITransport(app=api),
                                        headers={'X-FinEdu-Session': 'test'})
        await self.login('student')
        # 第二个学生账户：注册后可用同名口令登录，用于验证账户隔离。
        registration = await self.client.post('/auth/register', json={
            'username': 'student2', 'email': 'student2@example.org',
            'password': base64.b64encode(dpapi('student2'.encode('utf-16-le'), decrypt=False)).decode(),
        })
        self.assertEqual(registration.status_code, 201, registration.text)
        self.assertEqual((await self.client.get('/models')).status_code, 200)
        _seed(self.root)

    async def asyncTearDown(self):
        try:
            await self.client.aclose()
        finally:
            await self.lifespan.__aexit__(None, None, None)

    async def login(self, name):
        with patch.dict(os.environ, {SECRET_ENV: 'sk-unit-test-only'}):
            response = await self.client.post('/auth/login?username=' + name,
                                              content=dpapi(name.encode('utf-16-le'), decrypt=False))
        self.assertEqual(response.status_code, 200, response.text)
        self.client.headers['X-FinEdu-Auth'] = response.json()['token']

    # -- helpers ----------------------------------------------------------
    async def preview(self, payload=None, *, status=200):
        response = await self.client.post('/round2/tasks/variant/preview', json=payload or PAYLOAD)
        self.assertEqual(response.status_code, status, response.text)
        return response.json()

    async def authorize(self, payload=None, *, preview=None):
        payload = payload or PAYLOAD
        preview = preview or await self.preview(payload)
        response = await self.client.post('/round2/tasks/variant/authorize',
                                          json=dict(payload, confirm=True, fingerprint=preview['fingerprint']))
        self.assertEqual(response.status_code, 200, response.text)
        return response.json()

    async def submit_ok(self, payload=None, *, submission_id='', new_version=False, auth_id=None, status=202):
        payload = payload or PAYLOAD
        if auth_id is None:
            auth = await self.authorize(payload)
            auth_id = auth['authorizationId']
        body = dict(payload, authorizationId=auth_id)
        if submission_id:
            body['submissionId'] = submission_id
        if new_version:
            body['newVersion'] = True
        response = await self.client.post('/round2/tasks/variant', json=body)
        self.assertEqual(response.status_code, status, response.text)
        return response.json()

    async def get(self, path):
        response = await self.client.get(path)
        self.assertEqual(response.status_code, 200, response.text)
        return response.json()

    async def wait_task(self, task_id, states=('completed',), timeout=10.0):
        deadline = time.monotonic() + timeout
        last = None
        while time.monotonic() < deadline:
            last = await self.get(f'/round2/tasks/{task_id}')
            if last['state'] in states:
                return last
            await asyncio.sleep(0.03)
        self.fail(f'task {task_id} did not reach {states}; last={last}')

class VariantTaskApiTests(VariantTaskApiBase):
    """经真实路由 + 应用调度器验收 2A/2B 的 HTTP 行为。"""

    # -- 2A 全流程：AI 优先、保存先于通知、通知至多一次、旧入口映射 -----------
    async def test_full_flow_saves_result_before_notify_and_acknowledges_once(self):
        self.replies.append(json.dumps({'questions': GOOD[:3]}, ensure_ascii=False))
        preview = await self.preview()
        self.assertEqual(preview['operation'], 'variant')
        self.assertEqual(preview['sourceKey'], 'mistake:001')
        self.assertTrue(preview['requiresAuthorization'])
        self.assertEqual(preview['requestLimit'], 2)
        self.assertEqual(preview['maxRequests'], 2)
        self.assertEqual(preview['recipient']['provider'], 'deepseek')
        self.assertEqual(preview['recipient']['providerName'], 'DeepSeek 官方')
        self.assertEqual(preview['recipient']['endpoint'], 'https://api.deepseek.com')
        self.assertIn('2 次', preview['costNotice'])
        self.assertTrue(preview['fingerprint'].startswith('vf_'))
        # 未确认授权：不得创建授权
        response = await self.client.post('/round2/tasks/variant/authorize',
                                          json=dict(PAYLOAD, fingerprint=preview['fingerprint']))
        self.assertEqual(response.status_code, 409, response.text)
        self.assertEqual(response.json()['code'], 'confirmation_required')
        self.assertEqual(len(self.calls), 0)
        # 未授权直接提交：零发送
        response = await self.client.post('/round2/tasks/variant', json=dict(PAYLOAD, submissionId='no-auth'))
        self.assertEqual(response.status_code, 409, response.text)
        self.assertEqual(response.json()['code'], 'authorization_required')
        self.assertEqual(len(self.calls), 0)
        auth = await self.authorize(preview=preview)
        self.assertTrue(auth['authorized'])
        self.assertEqual(auth['requestLimit'], 2)
        self.assertEqual(auth['requestsUsed'], 0)
        submitted = await self.submit_ok(submission_id='flow-1', auth_id=auth['authorizationId'])
        task = submitted['task']
        self.assertEqual(submitted['reused'], False)
        self.assertIn(task['state'], ('queued', 'running'))
        self.assertEqual(task['version'], 1)
        self.assertTrue(task['current'])
        task_id = task['id']
        done = await self.wait_task(task_id)
        # 结果已保存为可继续使用的变式会话（与旧 variants 列表同一数据结构）
        self.assertEqual(done['state'], 'completed')
        self.assertEqual(done['result']['source'], 'ai')
        self.assertEqual(done['modelCalls'], 1)
        self.assertEqual(len(done['attempts']), 1)
        self.assertEqual(done['attempts'][0]['outcome'], 'success')
        self.assertEqual(len(done['result']['items']), 3)
        self.assertTrue(all(item['source'] == 'ai-verified' for item in done['result']['items']))
        self.assertTrue(done['result']['sessionId'])
        state = lc._load_state(self.root)
        sessions = [s for s in state.get('variantSessions') or [] if s.get('id') == done['result']['sessionId']]
        self.assertEqual(len(sessions), 1)
        self.assertEqual(len(sessions[0]['items']), 3)
        self.assertEqual(sessions[0]['knowledge'], done['result']['knowledge'])
        # 结果先保存、尚未确认通知：未确认列表可见，notified 仍为 False
        self.assertFalse(done['notified'])
        self.assertTrue(done['resultCurrent'])
        self.assertTrue(done['adoptable'])
        data = await self.get('/round2/tasks')
        self.assertIn(task_id, data['unnotified'])
        focus = data['latestBySource']['mistake:001']
        self.assertEqual(focus['latestResultTaskId'], task_id)
        self.assertEqual(focus['latestResultVersion'], 1)
        self.assertEqual(data['latestBySource']['mistake:001']['latestTaskId'], task_id)
        self.assertEqual(data['counts']['completed'], 1)
        # 确认只一次：重复到达不重复计数、不触发模型请求
        first = await self.client.post(f'/round2/tasks/{task_id}/acknowledge', json={})
        self.assertEqual(first.status_code, 200, first.text)
        self.assertTrue(first.json()['newlyNotified'])
        self.assertEqual(first.json()['notifyCount'], 1)
        again = await self.client.post(f'/round2/tasks/{task_id}/acknowledge', json={})
        self.assertEqual(again.status_code, 200, again.text)
        self.assertFalse(again.json()['newlyNotified'])
        self.assertEqual(again.json()['notifyCount'], 1)
        self.assertTrue(again.json()['task']['notified'])
        self.assertEqual(len(self.calls), 1)
        data = await self.get('/round2/tasks')
        self.assertEqual(data['unnotified'], [])
        # 显式采用：幂等，版本与任务一致
        adopted = await self.client.post(f'/round2/tasks/{task_id}/adopt', json={})
        self.assertEqual(adopted.status_code, 200, adopted.text)
        self.assertEqual(adopted.json()['adoptedTaskId'], task_id)
        self.assertEqual(adopted.json()['adoptedVersion'], 1)
        again = await self.client.post(f'/round2/tasks/{task_id}/adopt', json={})
        self.assertEqual(again.status_code, 200, again.text)
        self.assertEqual(again.json()['adoptedTaskId'], task_id)
        final = await self.get(f'/round2/tasks/{task_id}')
        self.assertTrue(final['adopted'])
        self.assertEqual(final['adoptedVersion'], 1)
        focus = (await self.get('/round2/tasks?operation=variant&sourceKey=mistake:001'))['focus'][0]
        self.assertEqual(focus['adoptedTaskId'], task_id)
        self.assertEqual(focus['adoptedVersion'], 1)
        # 已完成任务不能再取消
        response = await self.client.post(f'/round2/tasks/{task_id}/cancel', json={})
        self.assertEqual(response.status_code, 409, response.text)
        self.assertEqual(response.json()['code'], 'task_finished')

    # -- 2A 幂等：快速双击 / 响应丢失重放 / 同一来源重复提交 ----------------
    async def test_duplicate_and_replayed_submissions_create_one_task(self):
        self.replies.append(json.dumps({'questions': GOOD[:3]}, ensure_ascii=False))
        auth = await self.authorize()
        auth_id = auth['authorizationId']
        first = await self.client.post('/round2/tasks/variant',
                                       json=dict(PAYLOAD, authorizationId=auth_id, submissionId='double-click'))
        self.assertEqual(first.status_code, 202, first.text)
        # 响应丢失后客户端用同一 submissionId 重放（快速双击的第二下）
        second = await self.client.post('/round2/tasks/variant',
                                        json=dict(PAYLOAD, authorizationId=auth_id, submissionId='double-click'))
        self.assertEqual(second.status_code, 200, second.text)
        self.assertTrue(second.json()['reused'])
        self.assertEqual(second.json()['task']['id'], first.json()['task']['id'])
        # 授权已用于该任务：同一提交编号重放仍可用，但换新版本不得复用同一授权
        replay_new = await self.client.post('/round2/tasks/variant',
                                            json=dict(PAYLOAD, authorizationId=auth_id, submissionId='other',
                                                      newVersion=True))
        self.assertEqual(replay_new.status_code, 409, replay_new.text)
        self.assertEqual(replay_new.json()['code'], 'authorization_used')
        # 同一提交编号换内容：拒绝，不创建第二个任务
        changed = await self.client.post('/round2/tasks/variant',
                                         json=dict(PAYLOAD, count=2, authorizationId=auth_id,
                                                   submissionId='double-click'))
        self.assertEqual(changed.status_code, 409, changed.text)
        self.assertEqual(changed.json()['code'], 'submission_reused')
        undone = await self.wait_task(first.json()['task']['id'])
        self.assertEqual(undone['state'], 'completed')
        self.assertEqual(len(self.calls), 1)
        # 响应丢失的另一场景：没带 submissionId，同输入旧任务已完成 → 复用结果，不再请求模型
        third = await self.client.post('/round2/tasks/variant', json=dict(PAYLOAD, authorizationId=auth_id))
        self.assertEqual(third.status_code, 200, third.text)
        self.assertTrue(third.json()['reused'])
        self.assertEqual(third.json()['task']['id'], first.json()['task']['id'])
        fourth = await self.client.post('/round2/tasks/variant',
                                        json=dict(PAYLOAD, authorizationId=auth_id, submissionId='late-retry'))
        self.assertEqual(fourth.status_code, 200, fourth.text)
        self.assertEqual(fourth.json()['task']['id'], first.json()['task']['id'])
        self.assertEqual(len(self.calls), 1)
        data = await self.get('/round2/tasks')
        self.assertEqual(len(data['items']), 1)

    # -- 2A 新版取代：旧结果晚到不得覆盖新稿或变更采用标记 ----------------
    async def test_new_version_supersedes_and_late_old_result_cannot_override(self):
        for index in (1, 2):
            self.gates[index] = asyncio.Event()
            self.entered[index] = asyncio.Event()
        self.replies.extend([
            json.dumps({'questions': GOOD[1:4]}, ensure_ascii=False),   # 放行第 2 个请求先返回（新版）
            json.dumps({'questions': GOOD[:3]}, ensure_ascii=False),    # 旧版晚到
        ])
        first = await self.submit_ok(submission_id='version-1')
        first_id = first['task']['id']
        await asyncio.wait_for(self.entered[1].wait(), 5)
        preview = await self.preview()
        self.assertEqual(preview['sourceKey'], first['task']['sourceKey'])
        auth2 = await self.authorize(preview=preview)
        second = await self.submit_ok(submission_id='version-2', new_version=True, auth_id=auth2['authorizationId'])
        second_id = second['task']['id']
        self.assertEqual(second['task']['version'], 2)
        self.assertTrue(second['task']['current'])
        await asyncio.wait_for(self.entered[2].wait(), 5)
        stale = await self.get(f'/round2/tasks/{first_id}')
        self.assertTrue(stale['stale'])
        self.assertFalse(stale['current'])
        self.assertEqual(stale['supersededBy'], second_id)
        self.assertFalse(stale['resultCurrent'])
        # 新版先完成
        self.gates[2].set()
        done2 = await self.wait_task(second_id)
        self.assertEqual(done2['result']['source'], 'ai')
        # 旧版随后才到：保存其结果但不得成为当前结果
        self.gates[1].set()
        done1 = await self.wait_task(first_id)
        self.assertEqual(done1['state'], 'completed')
        self.assertEqual(done1['result']['source'], 'ai')
        self.assertTrue(done1['stale'])
        self.assertEqual(done1['supersededBy'], second_id)
        self.assertFalse(done1['resultCurrent'])
        self.assertFalse(done1['adoptable'])
        self.assertNotEqual(done1['variantSessionId'], done2['variantSessionId'])
        data = await self.get('/round2/tasks')
        focus = data['latestBySource']['mistake:001']
        self.assertEqual(focus['latestTaskId'], second_id)
        self.assertEqual(focus['latestVersion'], 2)
        self.assertEqual(focus['latestResultTaskId'], second_id)
        self.assertEqual(focus['latestResultVersion'], 2)
        self.assertEqual(focus['adoptedTaskId'], '')
        self.assertEqual(data['latestBySource']['mistake:001']['latestResultTaskId'], second_id)
        self.assertEqual(data['unnotified'], [second_id])
        listed = {item['id']: item for item in data['items']}
        self.assertNotIn('result', listed[first_id])
        self.assertIn('result', listed[second_id])
        self.assertEqual(listed[second_id]['result']['sessionId'], done2['variantSessionId'])
        # 旧版：采用 / 确认均被拒绝，且不改变采用标记
        response = await self.client.post(f'/round2/tasks/{first_id}/adopt', json={})
        self.assertEqual(response.status_code, 409, response.text)
        self.assertEqual(response.json()['code'], 'task_superseded')
        response = await self.client.post(f'/round2/tasks/{first_id}/acknowledge', json={})
        self.assertEqual(response.status_code, 409, response.text)
        self.assertEqual(response.json()['code'], 'task_superseded')
        focus = (await self.get('/round2/tasks'))['latestBySource']['mistake:001']
        self.assertEqual(focus['adoptedTaskId'], '')
        self.assertEqual(focus['latestResultTaskId'], second_id)
        # 新版可正常采用与确认
        adopted = await self.client.post(f'/round2/tasks/{second_id}/adopt', json={})
        self.assertEqual(adopted.status_code, 200, adopted.text)
        self.assertEqual(adopted.json()['adoptedVersion'], 2)
        ack = await self.client.post(f'/round2/tasks/{second_id}/acknowledge', json={})
        self.assertEqual(ack.status_code, 200, ack.text)
        self.assertTrue(ack.json()['newlyNotified'])
        self.assertEqual(ack.json()['notifyCount'], 1)
        self.assertEqual(len(self.calls), 2)

    # -- 2A 首次解析为空：自动重试一次、无需二次确认、最多两次、随后本地补齐 ----
    async def test_empty_reply_retries_once_without_new_confirmation_then_template(self):
        self.replies.extend(['not json at all', ''])
        auth = await self.authorize()
        submitted = await self.submit_ok(submission_id='empty-1', auth_id=auth['authorizationId'])
        task_id = submitted['task']['id']
        done = await self.wait_task(task_id)
        self.assertEqual(done['state'], 'completed')
        self.assertEqual(done['modelCalls'], 2)
        self.assertEqual(len(done['attempts']), 2)
        self.assertEqual([a['outcome'] for a in done['attempts']], ['empty', 'empty'])
        self.assertEqual(done['result']['source'], 'template')
        self.assertEqual(len(done['result']['items']), 3)
        self.assertTrue(all(item['source'] == 'template' for item in done['result']['items']))
        self.assertEqual(len(self.calls), 2)
        messages = self.calls[1]
        self.assertIn('上一次输出无法通过校验', messages[-1]['content'])
        # 授权次数已用尽：同一授权不能再开新版
        again = await self.client.post('/round2/tasks/variant',
                                       json=dict(PAYLOAD, authorizationId=auth['authorizationId'],
                                                 submissionId='empty-2', newVersion=True))
        self.assertEqual(again.status_code, 409, again.text)
        self.assertIn('授权', again.text)
        # 另一次授权的请求次数未被其他任务重复计费
        fresh = await self.authorize()
        self.assertEqual(fresh['requestsUsed'], 0)
        self.assertEqual(fresh['requestLimit'], 2)

    # -- 2A 验证后数量不足：坏题被拒，本地补足，不额外请求 -----------------
    async def test_bad_candidates_are_rejected_and_template_fills_shortfall(self):
        reply = json.dumps({'questions': GOOD[:2] + [BAD_CANDIDATE]}, ensure_ascii=False)
        self.replies.append(reply)
        submitted = await self.submit_ok(submission_id='hybrid-1')
        done = await self.wait_task(submitted['task']['id'])
        self.assertEqual(done['state'], 'completed')
        self.assertEqual(done['result']['source'], 'hybrid')
        self.assertEqual(done['modelCalls'], 1)
        items = done['result']['items']
        self.assertEqual(len(items), 3)
        self.assertEqual(sum(1 for item in items if item['source'] == 'ai-verified'), 2)
        self.assertEqual(sum(1 for item in items if item['source'] == 'template'), 1)
        self.assertTrue(all(item.get('answer') != 'x=4' for item in items))
        self.assertEqual(len(self.calls), 1)

    # -- 2A 请求失败：不额外重试，回退本地模板，任务仍有可用结果 -----------
    async def test_request_failure_uses_local_template_without_extra_request(self):
        self.replies.append('__ERROR__')
        submitted = await self.submit_ok(submission_id='error-1')
        done = await self.wait_task(submitted['task']['id'])
        self.assertEqual(done['state'], 'completed')
        self.assertEqual(done['result']['source'], 'template')
        self.assertEqual(done['modelCalls'], 1)
        self.assertEqual([a['outcome'] for a in done['attempts']], ['error'])
        self.assertEqual(len(self.calls), 1)
        self.assertEqual(done['error'], '')
        self.assertEqual(len(done['result']['items']), 3)

    # -- 2A 非数学/不支持的概念：本地模板，不走授权、不调用模型 -------------
    async def test_non_math_knowledge_uses_local_template_without_authorization(self):
        payload = {'knowledge': '速度', 'count': 3, 'model': 'mock', 'effort': 'low'}
        preview = await self.preview(payload)
        self.assertFalse(preview['aiSupported'])
        self.assertFalse(preview['usesModel'])
        self.assertFalse(preview['requiresAuthorization'])
        self.assertEqual(preview['requestLimit'], 0)
        self.assertEqual(preview['maxRequests'], 0)
        self.assertEqual(preview['fingerprint'], '')
        auth = await self.authorize(payload, preview=preview)
        self.assertFalse(auth['authorized'])
        self.assertIsNone(auth['authorizationId'])
        response = await self.client.post('/round2/tasks/variant', json=dict(payload, submissionId='local-1'))
        self.assertEqual(response.status_code, 202, response.text)
        task = response.json()['task']
        self.assertIn(task['state'], ('queued', 'running'))
        done = await self.wait_task(task['id'])
        self.assertEqual(done['state'], 'completed')
        self.assertEqual(done['result']['source'], 'template')
        self.assertEqual(done['modelCalls'], 0)
        self.assertEqual(done['attempts'], [])
        self.assertEqual(done['requestLimit'], 0)
        self.assertEqual(len(done['result']['items']), 3)
        self.assertEqual(done['result']['knowledge'], '速度')
        self.assertEqual(len(self.calls), 0)

    # -- 校验、角色与未登录边界 ---------------------------------------------
    async def test_validation_teacher_and_unauthenticated_boundaries(self):
        response = await self.client.post('/round2/tasks/variant/preview',
                                          json={'mistakeId': '001', 'count': 3})
        self.assertEqual(response.status_code, 422, response.text)
        self.assertIn('模型', response.json()['detail'])
        response = await self.client.post('/round2/tasks/variant/preview', json=dict(PAYLOAD, model='nope'))
        self.assertEqual(response.status_code, 409, response.text)
        self.assertEqual(response.json()['detail'], '所选模型不可用，请刷新模型列表。')
        response = await self.client.post('/round2/tasks/variant/preview', json=dict(PAYLOAD, effort='max'))
        self.assertEqual(response.status_code, 422, response.text)
        self.assertEqual(response.json()['detail'], '所选模型不支持该思考等级。')
        response = await self.client.post('/round2/tasks/variant/preview', json=dict(PAYLOAD, mistakeId='nope'))
        self.assertEqual(response.status_code, 404, response.text)
        self.assertEqual(response.json()['detail'], '未找到这道错题，可能已删除。')
        response = await self.client.post('/round2/tasks/variant/preview', json=dict(PAYLOAD, count=99))
        self.assertEqual(response.status_code, 422, response.text)
        self.assertEqual(response.json()['detail'], '变式题数量需为 1–5 道。')
        # 指纹不一致：拒绝授权，且不创建授权
        preview = await self.preview()
        response = await self.client.post('/round2/tasks/variant/authorize',
                                          json=dict(PAYLOAD, confirm=True, fingerprint='vf_tampered'))
        self.assertEqual(response.status_code, 409, response.text)
        self.assertEqual(response.json()['code'], 'fingerprint_mismatch')
        # 教师：直连变式入口一律 403，不创建任务也不请求模型
        await self.login('teacher')
        for path, body in (('/round2/tasks/variant/preview', PAYLOAD),
                           ('/round2/tasks/variant/authorize', dict(PAYLOAD, confirm=True, fingerprint='vf_x')),
                           ('/round2/tasks/variant', dict(PAYLOAD, authorizationId='ra_x'))):
            response = await self.client.post(path, json=body)
            self.assertEqual(response.status_code, 403, f'{path}: {response.text}')
            self.assertEqual(response.json()['detail'], '仅学生账户可使用今日学习。')
        self.assertEqual(len(self.calls), 0)
        # 切回学生：学生自己的任务与列表仍可用
        await self.login('student')
        data = await self.get('/round2/tasks')
        self.assertEqual(data['items'], [])
        submitted = await self.submit_ok(submission_id='after-role-switch')
        await self.wait_task(submitted['task']['id'])
        # 未登录：401
        del self.client.headers['X-FinEdu-Auth']
        response = await self.client.get('/round2/tasks')
        self.assertEqual(response.status_code, 401, response.text)
        response = await self.client.post('/round2/tasks/variant/preview', json=PAYLOAD)
        self.assertEqual(response.status_code, 401, response.text)

    # -- 账户隔离：第二个学生的任务列表、详情与提交互不可见 -----------------
    async def test_student_accounts_are_isolated(self):
        self.replies.append(json.dumps({'questions': GOOD[:3]}, ensure_ascii=False))
        first = await self.submit_ok(submission_id='owner-1')
        first_id = first['task']['id']
        await self.wait_task(first_id)
        await self.login('student2')
        self.assertEqual((await self.get('/round2/tasks'))['items'], [])
        response = await self.client.get(f'/round2/tasks/{first_id}')
        self.assertEqual(response.status_code, 404, response.text)
        response = await self.client.post(f'/round2/tasks/{first_id}/cancel', json={})
        self.assertEqual(response.status_code, 404, response.text)
        response = await self.client.post(f'/round2/tasks/{first_id}/adopt', json={})
        self.assertEqual(response.status_code, 404, response.text)
        # 另一账户用知识点入口也能独立发起本地模板任务，且不与其他账户混用
        payload = {'knowledge': '负数移项', 'count': 2, 'model': 'mock', 'effort': 'low'}
        preview = await self.preview(payload)
        self.assertTrue(preview['sourceKey'].startswith('concept:'))
        self.assertEqual(preview['source']['knowledge'], '负数移项')
        self.assertTrue(preview['requiresAuthorization'])
        auth = await self.authorize(payload, preview=preview)
        submitted = await self.submit_ok(payload, submission_id='other-1', auth_id=auth['authorizationId'])
        self.assertNotEqual(submitted['task']['sourceKey'], first['task']['sourceKey'])
        done = await self.wait_task(submitted['task']['id'])
        self.assertEqual(done['state'], 'completed')
        others = await self.get('/round2/tasks')
        self.assertEqual([item['id'] for item in others['items']], [done['id']])
        # 原账户看不到第二个账户的任务
        await self.login('student')
        data = await self.get('/round2/tasks')
        self.assertEqual([item['id'] for item in data['items']], [first_id])


class TaskControllerTests(unittest.IsolatedAsyncioTestCase):
    """直接驱动调度器与控制器，验证排队后重新校验授权、队列满回滚与取消不重试。"""

    async def asyncSetUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        _seed(self.root)
        self.store = make_store(self.root, role='student')
        self.addCleanup(self.store.close)
        self.workspace = Workspace(self.root, b'round2-test-salt-01')
        self.provider_fake = MockProvider()
        self.calls = self.provider_fake.calls
        self.replies = self.provider_fake.replies
        self.gates = self.provider_fake.gates
        self.entered = self.provider_fake.entered
        self.http = httpx.AsyncClient(transport=httpx.MockTransport(self.provider_fake.handler),
                                      base_url='https://api.deepseek.com')
        self.scheduler = Scheduler(self.http, parallel=1, waiting=1)
        provider = deepseek(b'sk-direct-test-only')
        self.runtime = {
            'store': self.store,
            'workspace': self.workspace,
            'provider': provider,
            'recipient': {'provider': 'deepseek', 'providerName': 'DeepSeek 官方', 'model': 'mock',
                          'modelName': 'Mock', 'endpoint': 'https://api.deepseek.com', 'custom': False},
            'modelId': 'mock',
            'effort': 'low',
            'options': Generation('mock', 'low', 2048, None),
            'username': 'student',
            'role': 'student',
        }

    async def asyncTearDown(self):
        try:
            await self.scheduler.cancel_all()
        finally:
            await self.http.aclose()

    # -- helpers ----------------------------------------------------------
    def arm(self, index: int):
        self.gates[index] = asyncio.Event()
        self.entered[index] = asyncio.Event()
        return self.gates[index], self.entered[index]

    def authorize_direct(self, payload):
        preview = round2_tasks.preview_variant(self.runtime, payload)
        auth = round2_tasks.authorize_variant(self.runtime, dict(payload, confirm=True,
                                                                 fingerprint=preview['fingerprint']))
        return auth

    async def submit_direct(self, payload, *, submission_id='', new_version=False, auth_id=None):
        if auth_id is None:
            auth_id = self.authorize_direct(payload)['authorizationId']
        body = dict(payload, authorizationId=auth_id)
        if submission_id:
            body['submissionId'] = submission_id
        if new_version:
            body['newVersion'] = True
        result = await round2_tasks.submit_variant(self.runtime, body, scheduler=self.scheduler)
        return result['task']

    def doc(self, task_id):
        return self.store.get(KIND_TASK, task_id)

    def auth_doc(self, auth_id):
        return self.store.get(KIND_AUTH, auth_id)

    def view(self, task_id):
        return round2_tasks._task_view(self.store, self.doc(task_id), self.scheduler)

    def mutate_auth(self, auth_id, mutator):
        with self.store.transaction():
            doc = dict(self.auth_doc(auth_id))
            mutator(doc)
            self.store.put(KIND_AUTH, auth_id, doc)

    async def wait_doc(self, task_id, states=('completed',), timeout=8.0):
        deadline = time.monotonic() + timeout
        last = None
        while time.monotonic() < deadline:
            last = self.doc(task_id)
            if last and last.get('state') in states:
                return last
            await asyncio.sleep(0.02)
        self.fail(f'task {task_id} did not reach {states}; last={last}')

    # -- 排队后、请求前重新校验授权：任何变化都在零发送下失败，不触发重试 -----
    async def test_authorization_rechecked_after_queueing_before_any_model_call(self):
        target_payload = dict(PAYLOAD, newVersion=True)
        scenarios = [
            ('revoked', lambda doc: doc.update({'state': 'revoked'}),
             '本次生成授权已失效，未发送模型请求；请重新查看发送说明并授权。'),
            ('expired', lambda doc: doc.update({'expiresAt': iso(utcnow() - timedelta(seconds=30))}),
             '本次生成授权已过期，未发送模型请求；请重新查看发送说明并授权。'),
            ('fingerprint', lambda doc: doc.update({'fingerprint': 'vf_changed'}),
             '本次生成授权与当前接收方或资料不一致，未发送模型请求。'),
            ('recipient', lambda doc: doc.update({'recipient': dict(doc['recipient'], model='other-model')}),
             '本次生成授权与当前接收方或资料不一致，未发送模型请求。'),
            ('exhausted', lambda doc: doc.update({'requestsUsed': 2}),
             '本次生成的模型请求次数已达授权上限，未发送更多请求。'),
        ]
        for loop, (name, mutator, expected) in enumerate(scenarios):
            blocker_index = len(self.calls) + 1
            gate, entered = self.arm(blocker_index)
            blocker_payload = {'mistakeId': '002', 'count': 2, 'model': 'mock', 'effort': 'low',
                               'newVersion': True}
            blocker = await self.submit_direct(blocker_payload, submission_id=f'blocker-{loop}')
            await asyncio.wait_for(entered.wait(), 5)
            self.assertEqual(blocker_index, len(self.calls))
            # 目标任务进入等待，尚未发起请求
            auth = self.authorize_direct(target_payload)
            target = await self.submit_direct(target_payload, submission_id=f'target-{loop}',
                                              auth_id=auth['authorizationId'])
            target_id = target['id']
            self.assertEqual(target['state'], 'queued')
            self.assertEqual(target['queuePosition'], 1)
            self.assertEqual(target['jobId'], self.doc(target_id)['jobId'])
            self.assertEqual(len(self.calls), blocker_index)
            # 排队期间授权被撤销 / 过期 / 篡改 / 次数用尽
            self.mutate_auth(auth['authorizationId'], mutator)
            gate.set()
            await self.wait_doc(blocker['id'], ('completed',))
            failed = await self.wait_doc(target_id, ('failed', 'completed', 'cancelled'))
            self.assertEqual(failed['state'], 'failed', name)
            self.assertEqual(failed['error'], expected, name)
            self.assertIsNone(failed.get('result'), name)
            self.assertEqual(failed['attempts'], [], name)
            self.assertTrue(failed['finishedAt'], name)
            view = self.view(target_id)
            self.assertEqual(view['modelCalls'], 0, name)
            self.assertEqual(view['state'], 'failed', name)
            # 零发送：模型请求数没有因排队任务而变化；授权计数也没被占用
            self.assertEqual(len(self.calls), blocker_index, name)
            auth_after = self.auth_doc(auth['authorizationId'])
            # exhausted 场景是人为把已用次数改成上限 2；其余被撤销/过期/改动场景不应占用次数。
            self.assertEqual(auth_after['requestsUsed'], 2 if name == 'exhausted' else 0, name)
            self.assertEqual(auth_after['taskIds'], [target_id], name)
        # 收尾：确认所有 blocker 都已结束，且没有多发任何请求
        self.assertEqual(len(self.calls), len(scenarios))

    # -- 队列满（默认 3+12 等价的小容量）：回滚预留，保留输入，不抢占其他任务 --
    async def test_queue_full_rolls_back_reservation_and_queued_cancel_never_calls_model(self):
        gate, entered = self.arm(1)
        first = await self.submit_direct(PAYLOAD, submission_id='queue-1')
        first_id = first['id']
        await asyncio.wait_for(entered.wait(), 5)
        second_auth = self.authorize_direct(dict(PAYLOAD, newVersion=True))
        second = await self.submit_direct(dict(PAYLOAD, newVersion=True), submission_id='queue-2',
                                          auth_id=second_auth['authorizationId'])
        second_id = second['id']
        self.assertEqual(second['state'], 'queued')
        self.assertEqual(second['queuePosition'], 1)
        self.assertTrue(self.doc(first_id)['stale'])
        # 第一个运行中已被第二个新版取代；capacity = parallel(1) + waiting(1) = 2
        third_auth = self.authorize_direct(dict(PAYLOAD, newVersion=True))
        with self.assertRaises(Round2Conflict) as caught:
            await self.submit_direct(dict(PAYLOAD, newVersion=True), submission_id='queue-3',
                                     auth_id=third_auth['authorizationId'])
        self.assertEqual(caught.exception.code, 'queue_full')
        focus = self.store.get(KIND_FOCUS, round2_tasks._focus_id('mistake:001'))
        # 预留已回滚：没有第三个任务，授权未被占用，焦点仍指向第二个任务，它不再被标记为被取代
        all_tasks = self.store.list(KIND_TASK)
        self.assertEqual(sorted(t['id'] for t in all_tasks), sorted([first_id, second_id]))
        auth3 = self.auth_doc(third_auth['authorizationId'])
        self.assertEqual(auth3['requestsUsed'], 0)
        self.assertEqual(auth3['taskIds'], [])
        self.assertEqual(focus['latestTaskId'], second_id)
        self.assertEqual(focus['latestVersion'], 2)
        self.assertEqual(focus['latestResultTaskId'], '')
        second_doc = self.doc(second_id)
        self.assertFalse(second_doc['stale'])
        self.assertEqual(second_doc['supersededBy'], '')
        self.assertEqual(self.view(second_id)['current'], True)
        # 取消排队中的任务：不调用模型，不产生结果
        cancelled = await round2_tasks.cancel_task(self.store, second_id, self.scheduler)
        self.assertTrue(cancelled['cancelled'])
        self.assertEqual(cancelled['task']['state'], 'cancelled')
        self.assertIsNone(self.doc(second_id)['result'])
        gate.set()
        await self.wait_doc(first_id, ('completed',))
        await asyncio.sleep(0.2)
        self.assertEqual(len(self.calls), 1)
        self.assertEqual(self.doc(second_id)['state'], 'cancelled')
        self.assertEqual(self.view(second_id)['modelCalls'], 0)
        # 第一个任务完成后已经过期：不能采用、不能补发通知，也不能恢复为当前结果
        first_doc = self.doc(first_id)
        self.assertTrue(first_doc['stale'])
        self.assertEqual(first_doc['supersededBy'], second_id)
        with self.assertRaises(Round2Conflict) as caught:
            round2_tasks.adopt_task(self.store, first_id, self.scheduler)
        self.assertEqual(caught.exception.code, 'task_superseded')
        with self.assertRaises(Round2Conflict) as caught:
            round2_tasks.acknowledge_task(self.store, first_id, self.scheduler)
        self.assertEqual(caught.exception.code, 'task_superseded')
        focus = self.store.get(KIND_FOCUS, round2_tasks._focus_id('mistake:001'))
        self.assertEqual(focus['latestTaskId'], second_id)
        self.assertEqual(focus['latestResultTaskId'], '')
        self.assertEqual(focus['adoptedTaskId'], '')

    # -- 取消运行中的任务：立即停止、不重试、不重复计费；随后可重新授权发起新版 --
    async def test_cancelling_running_task_stops_without_retry_and_allows_new_version(self):
        gate1, entered1 = self.arm(1)
        auth = self.authorize_direct(PAYLOAD)
        first = await self.submit_direct(PAYLOAD, submission_id='cancel-1', auth_id=auth['authorizationId'])
        first_id = first['id']
        await asyncio.wait_for(entered1.wait(), 5)
        cancelled = await round2_tasks.cancel_task(self.store, first_id, self.scheduler)
        self.assertTrue(cancelled['cancelled'])
        self.assertEqual(cancelled['task']['state'], 'cancelled')
        self.assertIsNone(cancelled['task'].get('result'))
        await asyncio.sleep(0.25)
        # 没有重试、没有后续模型请求、没有把结果写入工作台
        self.assertEqual(len(self.calls), 1)
        first_doc = self.doc(first_id)
        self.assertEqual(first_doc['state'], 'cancelled')
        self.assertIsNone(first_doc['result'])
        self.assertEqual(first_doc['error'], '')
        self.assertEqual(len(first_doc['attempts']), 1)
        self.assertEqual(self.view(first_id)['modelCalls'], 1)
        self.assertEqual(self.auth_doc(auth['authorizationId'])['requestsUsed'], 1)
        self.assertEqual([s for s in lc._load_state(self.root).get('variantSessions', [])], [])
        # 幂等：再次取消仍返回已取消，不新增请求
        again = await round2_tasks.cancel_task(self.store, first_id, self.scheduler)
        self.assertTrue(again['cancelled'])
        self.assertEqual(len(self.calls), 1)
        # 取消后重新授权新版：等待队列释放后正常生成一次，旧取消任务保持取消
        gate2, entered2 = self.arm(2)
        auth2 = self.authorize_direct(dict(PAYLOAD, newVersion=True))
        second = await self.submit_direct(dict(PAYLOAD, newVersion=True), submission_id='cancel-2',
                                          auth_id=auth2['authorizationId'])
        second_id = second['id']
        await asyncio.wait_for(entered2.wait(), 5)
        self.assertEqual(len(self.calls), 2)
        gate2.set()
        done = await self.wait_doc(second_id, ('completed',))
        self.assertEqual(done['state'], 'completed')
        self.assertEqual(done['result']['source'], 'ai')
        self.assertEqual(len(done['result']['items']), 3)
        self.assertEqual(len(self.calls), 2)
        self.assertEqual(self.doc(first_id)['state'], 'cancelled')
        self.assertIsNone(self.doc(first_id)['result'])
        # 授权次数结算：第二次授权只消耗 1 次
        self.assertEqual(self.auth_doc(auth2['authorizationId'])['requestsUsed'], 1)
        sessions = lc._load_state(self.root).get('variantSessions', [])
        self.assertEqual(len(sessions), 1)
        self.assertEqual(sessions[0]['id'], done['result']['sessionId'])


if __name__ == '__main__':
    unittest.main()
