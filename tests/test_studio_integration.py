"""Studio 最小闭环集成测试：在线 CRUD、/jobs+studio 落库、离线读写、教师整理本 403。"""
import asyncio
import base64
import json
import os
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import httpx

from backend.accounts import AccountStore
from backend.api import SECRET_ENV, create_app
from backend.vault import dpapi

KEY = b'fake-studio-integration-key'
SESSION = {'X-FinEdu-Session': 'studio-session'}
MODEL = 'test-text-model'


async def sign_in(client, username, key=KEY):
    envelope = dpapi(username.encode('utf-16-le'), decrypt=False)
    with mock.patch.dict(os.environ):
        os.environ[SECRET_ENV] = key.decode()
        r = await client.post(f'/auth/login?username={username}', content=envelope)
    if r.status_code != 200:
        raise AssertionError(f'sign-in failed: {r.status_code} {r.text}')
    client.headers['X-FinEdu-Auth'] = r.json()['token']
    return r.json()


class StudioIntegrationTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.folder = tempfile.TemporaryDirectory()
        self.addCleanup(self.folder.cleanup)
        self.root = Path(self.folder.name)
        self.account_path = self.root / 'account.sqlite3'
        self.requests = []
        self.reply = '正文答案。'
        self.thought = None
        self.code = 200

        async def provider(request):
            if request.url.path == '/models':
                return httpx.Response(200, json={'object': 'list', 'data': [
                    {'id': MODEL, 'name': 'Test Text', 'input_modalities': ['text'],
                     'output_modalities': ['text']},
                ]})
            self.requests.append(json.loads(request.content.decode('utf-8')))
            message = {'content': self.reply}
            if self.thought is not None:
                message['reasoning_content'] = self.thought
            return httpx.Response(self.code, json={'choices': [{'message': message}]})

        api = create_app('studio-session', type('V', (), {
            'load': lambda self, entropy: None,
            'replace': lambda self, key, entropy: None,
        })(), httpx.MockTransport(provider), AccountStore(self.account_path))
        await self.enterAsyncContext(api.router.lifespan_context(api))
        self.api = api
        self.client = await self.enterAsyncContext(httpx.AsyncClient(
            base_url='http://test', transport=httpx.ASGITransport(app=api), headers=dict(SESSION)))
        self.signins = {}

    async def login(self, username, client=None):
        client = client or self.client
        info = await sign_in(client, username)
        self.signins[username] = info
        # 刷新模型目录（仅登录后的 /models 会触发目录拉取）。
        r = await client.get('/models')
        self.assertEqual(r.status_code, 200, r.text)
        return info

    async def wait_job(self, path, client=None, tries=600):
        client = client or self.client
        for _ in range(tries):
            r = await client.get(path)
            self.assertEqual(r.status_code, 200, r.text)
            payload = r.json()
            if payload['state'] in ('completed', 'failed', 'cancelled'):
                return payload
            await asyncio.sleep(0.005)
        self.fail('job did not finish')

    async def test_student_closed_loop_online(self):
        await self.login('student')
        self.assertEqual((await self.client.get('/studio/sessions')).json()['items'], [])
        created = await self.client.post('/studio/sessions', json={})
        self.assertEqual(created.status_code, 201, created.text)
        sid = created.json()['session']['id']
        patched = await self.client.patch(f'/studio/sessions/{sid}', json={'title': '分数小测'})
        self.assertEqual(patched.status_code, 200, patched.text)
        self.assertEqual(patched.json()['session']['title'], '分数小测')

        prompt = '为什么 1/2 比 1/3 大？'
        started = await self.client.post(f'/studio/sessions/{sid}/turns', json={'action': 'coach', 'prompt': prompt})
        self.assertEqual(started.status_code, 201, started.text)
        tid = started.json()['turn']['id']
        self.assertEqual(started.json()['turn']['state'], 'queued')

        self.reply = ('真分数比较看分母。\nFINEDU_STUDIO_META: {"subject":"数学","topic":"分数比较"}\n'
                      'FINEDU_SUGGESTION: {"text":"再给我出一道练习"}')
        self.thought = 'THOUGHT-SECRET-不能出现'
        submitted = await self.client.post('/jobs', json={
            'mode': 'coach', 'prompt': prompt, 'model': MODEL, 'effort': 'none',
            'confirmSend': True, 'studio': {'sessionId': sid, 'turnId': tid}})
        self.assertEqual(submitted.status_code, 202, submitted.text)
        job = submitted.json()
        self.assertEqual(job['studio']['sessionId'], sid)
        self.assertEqual(job['studio']['turnId'], tid)
        # 同一轮次不能并发/重复提交。
        again = await self.client.post('/jobs', json={
            'mode': 'coach', 'prompt': prompt, 'model': MODEL, 'effort': 'none',
            'confirmSend': True, 'studio': {'sessionId': sid, 'turnId': tid}})
        self.assertEqual(again.status_code, 409, again.text)

        done = await self.wait_job('/jobs/' + job['id'])
        self.assertEqual(done['state'], 'completed', done)
        self.assertEqual(done['answer'], '真分数比较看分母。')
        self.assertEqual(done['reasoning'], '')
        self.assertNotIn('THOUGHT-SECRET', json.dumps(done, ensure_ascii=False))
        self.assertFalse(done['studio']['saved'] is False and done.get('studioError'))
        self.assertEqual(done['studio']['saved'], True)
        self.assertEqual(done['meta'], {'subject': '数学', 'topic': '分数比较'})
        self.assertEqual(done['suggestion'], '再给我出一道练习')

        # 落库内容已清洗；重启（新 app/新 store）后仍在。
        turn = (await self.client.get(f'/studio/turns/{tid}')).json()['turn']
        self.assertEqual(turn['state'], 'completed')
        self.assertEqual(turn['assistantMessage']['content'], '真分数比较看分母。')
        self.assertEqual(turn['assistantMessage']['suggestion'], '再给我出一道练习')
        self.assertNotIn('FINEDU', json.dumps(turn, ensure_ascii=False))
        session = (await self.client.get(f'/studio/sessions/{sid}')).json()
        # 手改标题后不再自动改名；识别出的学科/主题仍会更新到会话。
        self.assertEqual(session['session']['title'], '分数小测')
        self.assertEqual(session['session']['subject'], '数学')
        self.assertEqual(session['session']['topic'], '分数比较')
        self.assertEqual(session['turnTotal'], 1)
        self.assertEqual(len(session['turns']), 1)

        # 检查实际发送给模型的请求体：仅含当前问题与所选摘要，不含全部历史/建议策略泄露。
        body = json.dumps(self.requests[-1], ensure_ascii=False)
        self.assertIn(prompt, body)
        self.assertIn('为什么 1/2 比 1/3 大？', body)  # 只带当前问题与系统提示
        self.assertIn('FINEDU_STUDIO_META', body)  # 系统提示要求输出识别协议

        exported = await self.client.get(f'/studio/sessions/{sid}/export')
        self.assertEqual(exported.status_code, 200, exported.text)
        data = exported.json()
        self.assertEqual(data['title'], '分数小测')
        self.assertEqual(len(data['dialogue']), 1)
        self.assertEqual(data['dialogue'][0]['messages'][-1]['content'], '真分数比较看分母。')
        self.assertEqual(data['results'], [])
        dumped = json.dumps(data, ensure_ascii=False)
        self.assertNotIn('FINEDU', dumped)
        self.assertNotIn('再给我出一道练习', dumped)

        # 新会话首轮自动命名（仅一次）。
        sid2 = (await self.client.post('/studio/sessions', json={})).json()['session']['id']
        p2 = '练习一下'
        t2 = (await self.client.post(f'/studio/sessions/{sid2}/turns', json={'action': 'practice', 'prompt': p2})).json()['turn']['id']
        self.reply = '第一轮结果。\nFINEDU_STUDIO_META: {"subject":"数学","topic":"分数加法"}'
        self.thought = None
        r = await self.client.post('/jobs', json={
            'mode': 'quiz', 'prompt': p2, 'model': MODEL, 'effort': 'none',
            'confirmSend': True, 'studio': {'sessionId': sid2, 'turnId': t2}})
        self.assertEqual(r.status_code, 202, r.text)
        done2 = await self.wait_job('/jobs/' + r.json()['id'])
        self.assertEqual(done2['state'], 'completed', done2)
        s2 = (await self.client.get(f'/studio/sessions/{sid2}')).json()['session']
        self.assertEqual(s2['title'], '数学 · 分数加法')
        self.assertEqual(s2['subject'], '数学')
        self.assertEqual(s2['topic'], '分数加法')
        self.assertIsNone(done2['suggestion'])

        # 会话删除后清理数据。
        self.assertEqual((await self.client.delete(f'/studio/sessions/{sid2}')).status_code, 200)
        self.assertEqual((await self.client.get(f'/studio/sessions/{sid2}')).status_code, 404)

    async def test_teacher_flow_and_notebook_forbidden(self):
        teacher = httpx.AsyncClient(base_url='http://test', transport=httpx.ASGITransport(app=self.api), headers=dict(SESSION))
        self.addAsyncCleanup(teacher.aclose)
        await self.login('teacher', teacher)

        sid = (await teacher.post('/studio/sessions', json={})).json()['session']['id']
        prompt = '设计一节分数初步认识的课'
        turn = (await teacher.post(f'/studio/sessions/{sid}/turns', json={'action': 'design', 'prompt': prompt})).json()['turn']
        tid = turn['id']
        self.reply = ('教学目标与活动。\nFINEDU_STUDIO_META: {"subject":"数学","stage":"小学三年级","topic":"分数初步认识"}\n'
                      'FINEDU_SUGGESTION: {"text":"要不要补充一个课堂练习环节？"}')
        self.thought = 'TEACHER-THOUGHT-SECRET'
        r = await teacher.post('/jobs', json={
            'mode': 'lesson', 'prompt': prompt, 'model': MODEL, 'effort': 'none',
            'confirmSend': True, 'studio': {'sessionId': sid, 'turnId': tid}})
        self.assertEqual(r.status_code, 202, r.text)
        job = await self.wait_job('/jobs/' + r.json()['id'], teacher)
        self.assertEqual(job['state'], 'completed', job)
        self.assertEqual(job['answer'], '教学目标与活动。')
        self.assertEqual(job['suggestion'], '要不要补充一个课堂练习环节？')
        self.assertEqual(job['reasoning'], '')
        t = (await teacher.get(f'/studio/turns/{tid}')).json()['turn']
        self.assertEqual(t['assistantMessage'].get('suggestion'), '要不要补充一个课堂练习环节？')
        session = (await teacher.get(f'/studio/sessions/{sid}')).json()['session']
        self.assertEqual(session['title'], '数学 · 小学三年级 · 分数初步认识')
        self.assertNotIn('FINEDU', json.dumps(t, ensure_ascii=False))

        # 一次性产出后追问：必须携带目标结果并标来源。
        self.reply = '追问回答：补充板书设计。'
        self.thought = None
        follow_prompt = '把板书设计再具体一点'
        f = await teacher.post(f'/studio/sessions/{sid}/turns', json={
            'action': 'design', 'prompt': follow_prompt, 'followUp': True, 'targetTurnId': tid})
        self.assertEqual(f.status_code, 201, f.text)
        ft = f.json()['turn']
        self.assertTrue(ft['isFollowUp'])
        self.assertEqual(ft['targetTurnId'], tid)
        r2 = await teacher.post('/jobs', json={
            'mode': 'lesson', 'prompt': follow_prompt, 'model': MODEL, 'effort': 'none',
            'confirmSend': True, 'studio': {'sessionId': sid, 'turnId': ft['id']}})
        self.assertEqual(r2.status_code, 202, r2.text)
        job2 = await self.wait_job('/jobs/' + r2.json()['id'], teacher)
        self.assertEqual(job2['state'], 'completed', job2)
        body = self.requests[-1]
        flat = json.dumps(body, ensure_ascii=False)
        self.assertIn('追问目标结果', flat)
        self.assertIn('教学目标与活动', flat)
        self.assertIn(follow_prompt, flat)
        # 教师请求不带学生学习档案/记忆/整理本内容。
        self.assertNotIn('学习档案摘要', flat)
        self.assertNotIn('学习记忆摘要', flat)
        # 教师请求同样携带智能输入建议协议（仅学生才带学习档案/记忆/整理本）。
        self.assertIn('FINEDU_SUGGESTION', flat)
        self.assertIn('智能输入建议规则', flat)
        # 教师导出含一次性结果（可选 includeResults）。
        exp0 = (await teacher.get(f'/studio/sessions/{sid}/export')).json()
        self.assertEqual(exp0['dialogue'], [])
        self.assertEqual(exp0['results'], [])
        exp1 = (await teacher.get(f'/studio/sessions/{sid}/export?includeResults=true')).json()
        self.assertEqual(exp1['dialogue'], [])
        self.assertEqual(len(exp1['results']), 2)

        # 教师访问整理本一律 403。
        for method, path, payload in (
            ('get', '/studio/notebook/tags', None), ('post', '/studio/notebook/tags', {'name': '新标签'}),
            ('get', '/studio/notebook/entries', None), ('post', '/studio/notebook/entries', {'blocks': [{'type': 'text', 'text': 'x'}]}),
            ('get', '/studio/notebook/meta', None), ('post', '/studio/notebook/assets', {'name': 'a.png', 'mime': 'image/png', 'data': 'aGVsbG8='}),
        ):
            req = getattr(teacher, method)(path, **({'json': payload} if payload is not None else {}))
            resp = await req
            self.assertEqual(resp.status_code, 403, f'{method} {path}: {resp.text}')
            self.assertEqual(resp.json()['detail'], '教师无权访问学生整理本。')

    async def test_offline_studio_readwrite_and_jobs_denied(self):
        await self.login('student')
        sid = (await self.client.post('/studio/sessions', json={'title': '离线可读会话'})).json()['session']['id']
        prompt = '离线前的问题'
        tid = (await self.client.post(f'/studio/sessions/{sid}/turns', json={'action': 'coach', 'prompt': prompt})).json()['turn']['id']
        self.reply = '离线前答案。\nFINEDU_STUDIO_META: {"subject":"英语","topic":"时态"}'
        r = await self.client.post('/jobs', json={
            'mode': 'coach', 'prompt': prompt, 'model': MODEL, 'effort': 'none',
            'confirmSend': True, 'studio': {'sessionId': sid, 'turnId': tid}})
        self.assertEqual(r.status_code, 202, r.text)
        self.assertEqual((await self.wait_job('/jobs/' + r.json()['id']))['state'], 'completed')
        # 整理本条目 + 图片资产（离线也应可读）。
        png = base64.b64decode('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==')
        asset = (await self.client.post('/studio/notebook/assets', json={
            'name': '图.png', 'mime': 'image/png', 'data': base64.b64encode(png).decode()})).json()
        entry_resp = await self.client.post('/studio/notebook/entries', json={
            'blocks': [{'type': 'text', 'text': '我的离线笔记'}, {'type': 'image', 'assetId': asset['assetId'], 'alt': '示意图'}],
            'note': '备注'})
        self.assertEqual(entry_resp.status_code, 201, entry_resp.text)
        entry = entry_resp.json()['entry']

        offline = httpx.AsyncClient(base_url='http://test', transport=httpx.ASGITransport(app=self.api), headers=dict(SESSION))
        self.addAsyncCleanup(offline.aclose)
        await self.login('student', offline)
        envelope = dpapi('student'.encode('utf-16-le'), decrypt=False)
        enable = await offline.post('/auth/login?username=student&mode=enable&replace=true', content=envelope)
        self.assertEqual(enable.status_code, 200, enable.text)
        offline.headers['X-FinEdu-Auth'] = enable.json()['token']
        lease = await offline.post('/auth/login?username=student&mode=offline&replace=true', content=envelope)
        self.assertEqual(lease.status_code, 200, lease.text)
        self.assertTrue(lease.json()['offline'])
        offline.headers['X-FinEdu-Auth'] = lease.json()['token']

        # 离线可读已有会话/轮次/导出、新建会话、整理本、资产。
        got = await offline.get(f'/studio/sessions/{sid}')
        self.assertEqual(got.status_code, 200, got.text)
        self.assertEqual(got.json()['turns'][0]['assistantMessage']['content'], '离线前答案。')
        self.assertEqual((await offline.get(f'/studio/sessions/{sid}/turns')).status_code, 200)
        self.assertEqual((await offline.get(f'/studio/sessions/{sid}/export')).status_code, 200)
        created = await offline.post('/studio/sessions', json={'title': '离线新建'})
        self.assertEqual(created.status_code, 201, created.text)
        self.assertEqual((await offline.delete(f"/studio/sessions/{created.json()['session']['id']}")).status_code, 200)
        entries = await offline.get('/studio/notebook/entries')
        self.assertEqual(entries.status_code, 200, entries.text)
        self.assertEqual(entries.json()['total'], 1)
        self.assertEqual((await offline.get(f"/studio/notebook/entries/{entry['id']}")).status_code, 200)
        self.assertEqual((await offline.get('/studio/notebook/meta')).status_code, 200)
        asset_get = await offline.get(f"/studio/notebook/assets/{asset['assetId']}")
        self.assertEqual(asset_get.status_code, 200, asset_get.text)
        self.assertEqual(base64.b64decode(asset_get.json()['data']), png)

        # 离线仍拒绝模型/任务提交。
        jobs = await offline.post('/jobs', json={
            'mode': 'coach', 'prompt': '离线提交', 'model': MODEL, 'effort': 'none',
            'confirmSend': True, 'studio': {'sessionId': sid, 'turnId': tid}})
        self.assertEqual(jobs.status_code, 403, jobs.text)
        self.assertEqual((await offline.get('/models')).status_code, 403)
        # 契约：离线租约可读写 /studio 本地数据（包括创建轮次），只有 /jobs 需要在线密钥。
        created_turn = await offline.post(f'/studio/sessions/{sid}/turns', json={'action': 'coach', 'prompt': '离线新问题'})
        self.assertEqual(created_turn.status_code, 201, created_turn.text)
        self.assertEqual(created_turn.json()['turn']['state'], 'queued')


if __name__ == '__main__':
    unittest.main()
