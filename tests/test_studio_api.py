"""Studio P0/P1 集成测试：附件、旧结果导入、自动摘要文案、coach 档案草案、practice 记忆、review 成绩。

全部使用本地临时目录、httpx.MockTransport 与假密钥；不联网、不调用真实模型、不读写真实用户数据。
"""
from __future__ import annotations

import asyncio
import base64
import json
import os
import random
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import httpx

from backend.accounts import AccountStore
from backend.agent import Generation, Job, Scheduler, StudioJob
from backend.api import SECRET_ENV, create_app
from backend.studio import reset_studio_cache
from backend.studio_core import StudioStreamSanitizer, clean_studio_answer
from backend.vault import dpapi

KEY = b'fake-studio-feature-key'
SESSION = {'X-FinEdu-Session': 'studio-feature-session'}
MODEL = 'test-text-model'
VISION_MODEL = 'test-vision-model'
PNG = base64.b64decode(
    'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==')
PNG_B64 = base64.b64encode(PNG).decode('ascii')


class _SseStream(httpx.AsyncByteStream):
    """把回复切成小 delta 逐条输出，用于验证流式预览在任意切片下都不泄露隐藏内容。"""

    def __init__(self, chunks: list[str], thought: str | None = None):
        self.chunks = chunks
        self.thought = thought

    async def __aiter__(self):
        for index, chunk in enumerate(self.chunks):
            delta: dict[str, str] = {'content': chunk}
            if self.thought and index % 2 == 0:
                delta['reasoning_content'] = self.thought
            payload = {'choices': [{'delta': delta}]}
            yield ('data: ' + json.dumps(payload, ensure_ascii=False) + '\n\n').encode('utf-8')
            await asyncio.sleep(0.002)
        yield b'data: [DONE]\n\n'

    async def aclose(self) -> None:
        return None


async def sign_in(client, username, key=KEY):
    envelope = dpapi(username.encode('utf-16-le'), decrypt=False)
    with mock.patch.dict(os.environ):
        os.environ[SECRET_ENV] = key.decode()
        response = await client.post(f'/auth/login?username={username}', content=envelope)
    if response.status_code != 200:
        raise AssertionError(f'sign-in failed: {response.status_code} {response.text}')
    client.headers['X-FinEdu-Auth'] = response.json()['token']
    return response.json()


class StudioFeatureBase(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        reset_studio_cache()
        self.folder = tempfile.TemporaryDirectory()
        self.addCleanup(self.folder.cleanup)
        self.root = Path(self.folder.name)
        self.account_path = self.root / 'account.sqlite3'
        self.requests: list[dict] = []
        self.reply = '正文答案。'
        self.thought = None
        self.sse_chunks: list[str] | None = None
        self.provider_usage: dict | None = None

        async def provider(request: httpx.Request):
            if request.url.path == '/models':
                return httpx.Response(200, json={'object': 'list', 'data': [
                    {'id': MODEL, 'name': 'Test Text', 'input_modalities': ['text'],
                     'output_modalities': ['text'], 'max_output_tokens': 4096, 'context_window': 128000},
                    {'id': VISION_MODEL, 'name': 'Test Vision', 'input_modalities': ['text', 'image'],
                     'output_modalities': ['text'], 'max_output_tokens': 4096, 'context_window': 128000},
                ]})
            self.requests.append(json.loads(request.content.decode('utf-8')))
            if self.sse_chunks is not None:
                return httpx.Response(200, headers={'content-type': 'text/event-stream'},
                                      stream=_SseStream(list(self.sse_chunks), self.thought))
            message = {'content': self.reply}
            if self.thought is not None:
                message['reasoning_content'] = self.thought
            payload = {'choices': [{'message': message}]}
            if self.provider_usage is not None:
                payload['usage'] = self.provider_usage
            return httpx.Response(200, json=payload)

        api = create_app('studio-feature-session', type('V', (), {
            'load': lambda self, entropy: None,
            'replace': lambda self, key, entropy: None,
        })(), httpx.MockTransport(provider), AccountStore(self.account_path))
        await self.enterAsyncContext(api.router.lifespan_context(api))
        self.api = api
        self.client = await self.enterAsyncContext(httpx.AsyncClient(
            base_url='http://test', transport=httpx.ASGITransport(app=api), headers=dict(SESSION)))

    async def login(self, username, client=None):
        client = client or self.client
        info = await sign_in(client, username)
        response = await client.get('/models')
        self.assertEqual(response.status_code, 200, response.text)
        return info

    async def new_session(self, client=None, title='') -> str:
        client = client or self.client
        response = await client.post('/studio/sessions', json=({'title': title} if title else {}))
        self.assertEqual(response.status_code, 201, response.text)
        return response.json()['session']['id']

    async def wait_job(self, job_id, client=None, tries=800):
        client = client or self.client
        for _ in range(tries):
            response = await client.get('/jobs/' + job_id)
            self.assertEqual(response.status_code, 200, response.text)
            payload = response.json()
            if payload['state'] in ('completed', 'failed', 'cancelled'):
                return payload
            await asyncio.sleep(0.005)
        self.fail('job did not finish')

    async def poll_job_snapshots(self, job_id, client=None, tries=3000):
        client = client or self.client
        snapshots = []
        for _ in range(tries):
            response = await client.get('/jobs/' + job_id)
            self.assertEqual(response.status_code, 200, response.text)
            payload = response.json()
            snapshots.append(payload)
            if payload['state'] in ('completed', 'failed', 'cancelled'):
                return snapshots
            await asyncio.sleep(0.002)
        self.fail('job did not finish')

    async def offline_client(self, username='student'):
        """建立离线租约客户端：先在线登录并启用离线，再换取离线租约 token。"""
        offline = httpx.AsyncClient(base_url='http://test', transport=httpx.ASGITransport(app=self.api),
                                    headers=dict(SESSION))
        self.addAsyncCleanup(offline.aclose)
        await self.login(username, offline)
        envelope = dpapi(username.encode('utf-16-le'), decrypt=False)
        enable = await offline.post(f'/auth/login?username={username}&mode=enable&replace=true', content=envelope)
        self.assertEqual(enable.status_code, 200, enable.text)
        offline.headers['X-FinEdu-Auth'] = enable.json()['token']
        lease = await offline.post(f'/auth/login?username={username}&mode=offline&replace=true', content=envelope)
        self.assertEqual(lease.status_code, 200, lease.text)
        self.assertTrue(lease.json()['offline'])
        offline.headers['X-FinEdu-Auth'] = lease.json()['token']
        return offline

    def studio_db_bytes(self) -> list[bytes]:
        files = [path for path in self.root.rglob('*') if path.is_file() and 'studio' in path.parts]
        return [path.read_bytes() for path in files]

    def assert_no_secret_on_disk(self, *secrets: bytes) -> None:
        for blob in self.studio_db_bytes():
            for secret in secrets:
                self.assertNotIn(secret, blob)


class StudioAttachmentApiTests(StudioFeatureBase):
    async def test_attachment_upload_turn_submit_history_and_cleanup(self):
        await self.login('student')
        uploaded = await self.client.post('/attachments', json={'name': '示意.png', 'data': PNG_B64})
        self.assertEqual(uploaded.status_code, 201, uploaded.text)
        attachment = uploaded.json()
        aid = attachment['id']
        self.assertEqual(attachment['kind'], 'image')
        self.assertEqual(attachment['size'], len(PNG))
        expected = [{'name': '示意.png', 'kind': 'image', 'size': len(PNG)}]

        sid = await self.new_session()
        prompt = '请结合示意图说明这个结论。'
        started = await self.client.post(f'/studio/sessions/{sid}/turns', json={
            'action': 'coach', 'prompt': prompt, 'attachmentIds': [aid]})
        self.assertEqual(started.status_code, 201, started.text)
        turn = started.json()['turn']
        tid = turn['id']
        self.assertEqual(turn['attachments'], expected)
        self.assertEqual(turn['userMessage']['attachments'], expected)

        base_job = {'mode': 'coach', 'prompt': prompt, 'effort': 'none', 'confirmSend': True,
                    'studio': {'sessionId': sid, 'turnId': tid}}
        # 附件 id 集合必须与轮次保存的完全一致。
        missing = await self.client.post('/jobs', json={**base_job, 'model': VISION_MODEL})
        self.assertEqual(missing.status_code, 422, missing.text)
        wrong = await self.client.post('/jobs', json={
            **base_job, 'model': VISION_MODEL, 'attachments': [{'id': 'A' * 24}]})
        self.assertEqual(wrong.status_code, 422, wrong.text)
        # 文本模型不接受图片；失败提交不消费附件、不占住轮次（仍可改用视觉模型提交）。
        no_vision = await self.client.post('/jobs', json={
            **base_job, 'model': MODEL, 'attachments': [{'id': aid}]})
        self.assertEqual(no_vision.status_code, 422, no_vision.text)
        self.assertIn('图片', no_vision.text)
        self.assertEqual((await self.client.get(f'/studio/turns/{tid}')).json()['turn']['state'], 'queued')

        self.reply = '图示答案正文。'
        ok = await self.client.post('/jobs', json={
            **base_job, 'model': VISION_MODEL, 'attachments': [{'id': aid}]})
        self.assertEqual(ok.status_code, 202, ok.text)
        job = await self.wait_job(ok.json()['id'])
        self.assertEqual(job['state'], 'completed', job)
        self.assertEqual(job['answer'], '图示答案正文。')
        self.assertTrue(job['studio']['saved'])

        # 实际发给模型的请求携带图片数据（仅本轮），并带有本轮附件名称。
        first_body = self.requests[-1]
        first_flat = json.dumps(first_body, ensure_ascii=False)
        self.assertIn(PNG_B64, first_flat)
        self.assertIn('示意.png', first_flat)

        # 提交成功后附件被消费：同一 id 不能再次用于新轮次。
        expired_turn = await self.client.post(f'/studio/sessions/{sid}/turns', json={
            'action': 'coach', 'prompt': '重复用附件', 'attachmentIds': [aid]})
        self.assertEqual(expired_turn.status_code, 409, expired_turn.text)

        # 历史/轮次视图含名称，不含原图或 base64。
        got = (await self.client.get(f'/studio/turns/{tid}')).json()['turn']
        self.assertEqual(got['state'], 'completed')
        self.assertEqual(got['attachments'], expected)
        self.assertEqual(got['userMessage']['attachments'], expected)
        self.assertEqual(got['assistantMessage']['content'], '图示答案正文。')
        dumped_turn = json.dumps(got, ensure_ascii=False)
        self.assertNotIn(PNG_B64, dumped_turn)
        self.assertNotIn('data:image', dumped_turn)

        exported = (await self.client.get(f'/studio/sessions/{sid}/export')).json()
        dumped_export = json.dumps(exported, ensure_ascii=False)
        self.assertIn('示意.png', dumped_export)
        self.assertNotIn(PNG_B64, dumped_export)
        self.assertEqual(exported['dialogue'][0]['messages'][0]['attachments'], expected)
        self.assertNotIn('data:image', dumped_export)

        # 原图/base64/附件名不落 Studio 库（名称加密保存，SQLite/WAL 无明文）。
        self.assert_no_secret_on_disk(PNG, PNG_B64.encode('ascii'), '示意.png'.encode('utf-8'),
                                      '图示答案正文'.encode('utf-8'))

        # 追问历史只带附件名称，不带原图/base64；本轮无附件。
        follow_prompt = '再说说这个结论的理由'
        follow = await self.client.post(f'/studio/sessions/{sid}/turns', json={
            'action': 'coach', 'prompt': follow_prompt, 'followUp': True, 'targetTurnId': tid})
        self.assertEqual(follow.status_code, 201, follow.text)
        ftid = follow.json()['turn']['id']
        self.assertEqual(follow.json()['turn']['attachments'], [])
        self.reply = '因为结论由示意图直接推出。'
        follow_job = await self.client.post('/jobs', json={
            'mode': 'coach', 'prompt': follow_prompt, 'model': MODEL, 'effort': 'none',
            'confirmSend': True, 'studio': {'sessionId': sid, 'turnId': ftid}})
        self.assertEqual(follow_job.status_code, 202, follow_job.text)
        done_follow = await self.wait_job(follow_job.json()['id'])
        self.assertEqual(done_follow['state'], 'completed', done_follow)
        second_flat = json.dumps(self.requests[-1], ensure_ascii=False)
        self.assertIn('示意.png', second_flat)
        self.assertIn('追问目标结果', second_flat)
        self.assertNotIn(PNG_B64, second_flat)
        self.assertNotIn('data:image', second_flat)

        # 重启（新 store 实例）后附件名称与历史仍可读。
        reset_studio_cache()
        after_restart = (await self.client.get(f'/studio/turns/{tid}')).json()['turn']
        self.assertEqual(after_restart['attachments'], expected)
        self.assertEqual(after_restart['userMessage']['attachments'], expected)
        sessions = (await self.client.get('/studio/sessions')).json()['items']
        self.assertEqual(len(sessions), 1)

    async def test_attachment_ids_validation(self):
        await self.login('student')
        sid = await self.new_session()
        bad_type = await self.client.post(f'/studio/sessions/{sid}/turns', json={
            'action': 'coach', 'prompt': 'x', 'attachmentIds': 'not-a-list'})
        self.assertEqual(bad_type.status_code, 422, bad_type.text)
        too_many = await self.client.post(f'/studio/sessions/{sid}/turns', json={
            'action': 'coach', 'prompt': 'x', 'attachmentIds': ['A' * 24] * 5})
        self.assertEqual(too_many.status_code, 422, too_many.text)
        unknown = await self.client.post(f'/studio/sessions/{sid}/turns', json={
            'action': 'coach', 'prompt': 'x', 'attachmentIds': ['B' * 24]})
        self.assertEqual(unknown.status_code, 409, unknown.text)
        self.assertEqual((await self.client.get(f'/studio/sessions/{sid}/turns')).json()['total'], 0)


class StudioImportApiTests(StudioFeatureBase):
    async def test_import_student_old_answer_cleans_protocols_and_does_not_touch_learning(self):
        await self.login('student')
        sid = await self.new_session()
        raw_answer = ('先复习分配律。\n'
                      'FINEDU_STUDIO_META: {"subject":"数学","topic":"分配律"}\n'
                      'FINEDU_SUGGESTION: {"text":"给我出一道分配律练习"}\n'
                      'FINEDU_GRADE: {"score":90,"topics":["分配律"],"mistakes":[]}\n'
                      'FINEDU_MEMORY: {"kind":"note","content":"旧路径记忆不应写入学习记忆"}')
        response = await self.client.post(f'/studio/sessions/{sid}/import', json={
            'action': 'review', 'prompt': '原题：2(x-3)=8', 'answer': raw_answer,
            'attachments': [{'name': '旧作业.pdf', 'kind': 'file', 'size': 2048}]})
        self.assertEqual(response.status_code, 200, response.text)
        payload = response.json()
        turn = payload['turn']
        session = payload['session']
        self.assertEqual(turn['state'], 'completed', turn)
        self.assertEqual(turn['action'], 'review')
        self.assertEqual(turn['assistantMessage']['content'], '先复习分配律。')
        self.assertEqual(turn['assistantMessage']['suggestion'], '给我出一道分配律练习')
        self.assertEqual(turn['attachments'], [{'name': '旧作业.pdf', 'kind': 'file', 'size': 2048}])
        self.assertEqual(turn['userMessage']['attachments'], turn['attachments'])
        self.assertEqual(session['title'], '数学 · 分配律')
        self.assertEqual(session['subject'], '数学')
        self.assertEqual(session['topic'], '分配律')
        dumped = json.dumps(payload, ensure_ascii=False)
        for forbidden in ('FINEDU', '{"score"', '旧路径记忆不应写入学习记忆', '"op"'):
            self.assertNotIn(forbidden, dumped)

        # 导入不写 learning.sqlite3、不写学习记忆、不调用模型。
        memories = (await self.client.get('/workspace/memories')).json()
        self.assertEqual(memories['entries'], [])
        workspace_view = await self.client.get('/workspace')
        self.assertEqual(workspace_view.status_code, 200, workspace_view.text)
        self.assertNotIn('先复习分配律', json.dumps(workspace_view.json(), ensure_ascii=False))
        # 仅登录/模型目录请求，未发生生成请求。
        self.assertEqual(self.requests, [])
        # 不存在 learning.sqlite3（导入路径未创建工作区数据库）。
        learning = [p for p in self.root.rglob('learning.sqlite3')]
        self.assertEqual(learning, [])

        # 同一会话再次导入：旧建议被清除，新建议保留；显式 suggestion 优先于正文提取。
        second = await self.client.post(f'/studio/sessions/{sid}/import', json={
            'action': 'coach', 'prompt': '函数是什么？',
            'answer': '函数是一种对应关系。\nFINEDU_SUGGESTION: {"text":"正文里的建议不采用"}',
            'suggestion': '请讲讲函数的定义域'})
        self.assertEqual(second.status_code, 200, second.text)
        second_turn = second.json()['turn']
        self.assertEqual(second_turn['assistantMessage']['content'], '函数是一种对应关系。')
        self.assertEqual(second_turn['assistantMessage']['suggestion'], '请讲讲函数的定义域')
        session_view = (await self.client.get(f'/studio/sessions/{sid}')).json()
        turns = {item['id']: item for item in session_view['turns']}
        self.assertEqual(len(turns), 2)
        self.assertNotIn('suggestion', turns[turn['id']]['assistantMessage'])
        self.assertEqual(turns[second_turn['id']]['assistantMessage']['suggestion'], '请讲讲函数的定义域')
        self.assertEqual(session_view['session']['title'], '数学 · 分配律')  # 手改/首轮命名只发生一次

        # /studio/import 不带 sessionId：自动建会话；无识别 meta 时回退默认标题，附件 kind 默认 file。
        auto = await self.client.post('/studio/import', json={
            'action': 'coach', 'prompt': '自动建会话的问题',
            'answer': '没有识别字段的回答。\nFINEDU_STUDIO_META: {"subject":"化学","topic":"摩尔"}',
            'attachments': [{'name': '草稿.txt', 'size': 12}]})
        self.assertEqual(auto.status_code, 200, auto.text)
        auto_payload = auto.json()
        self.assertEqual(auto_payload['session']['title'], '化学 · 摩尔')
        self.assertEqual(auto_payload['turn']['attachments'], [{'name': '草稿.txt', 'kind': 'file', 'size': 12}])
        self.assertIsNone(auto_payload['turn']['assistantMessage'].get('suggestion'))

        fallback = await self.client.post('/studio/import', json={
            'action': 'coach', 'prompt': '无元数据', 'answer': '完全没有隐藏字段的正文。'})
        self.assertEqual(fallback.status_code, 200, fallback.text)
        self.assertEqual(fallback.json()['session']['title'], '综合 · 未分类')

        # 无效输入：空答案、缺问题、非法动作、不存在的会话。
        self.assertEqual((await self.client.post('/studio/import', json={
            'action': 'coach', 'prompt': 'x', 'answer': '   '})).status_code, 422)
        self.assertEqual((await self.client.post('/studio/import', json={
            'action': 'coach', 'answer': '正文'})).status_code, 422)
        self.assertEqual((await self.client.post('/studio/import', json={
            'action': 'design', 'prompt': 'x', 'answer': '正文'})).status_code, 422)
        self.assertEqual((await self.client.post('/studio/sessions/not-a-session/import', json={
            'action': 'coach', 'prompt': 'x', 'answer': '正文'})).status_code, 404)

        # 导出包含导入附件名称，仍无隐藏协议与建议。
        exported = (await self.client.get(f'/studio/sessions/{sid}/export?includeResults=true')).json()
        exported_flat = json.dumps(exported, ensure_ascii=False)
        self.assertIn('旧作业.pdf', exported_flat)
        self.assertNotIn('FINEDU', exported_flat)
        self.assertNotIn('给我出一道分配律练习', exported_flat)
        self.assertNotIn('请讲讲函数的定义域', exported_flat)

    async def test_teacher_import_keeps_suggestion_and_offline_import(self):
        teacher = httpx.AsyncClient(base_url='http://test', transport=httpx.ASGITransport(app=self.api),
                                    headers=dict(SESSION))
        self.addAsyncCleanup(teacher.aclose)
        await self.login('teacher', teacher)
        sid = (await teacher.post('/studio/sessions', json={})).json()['session']['id']
        imported = await teacher.post(f'/studio/sessions/{sid}/import', json={
            'action': 'design', 'prompt': '设计一节课',
            'answer': '教学目标。\nFINEDU_STUDIO_META: {"subject":"数学","stage":"小学三年级","topic":"分数"}'
                      '\nFINEDU_SUGGESTION: {"text":"要不要补充课堂练习？"}',
            'suggestion': '要不要把板书再细化一下？'})
        self.assertEqual(imported.status_code, 200, imported.text)
        payload = imported.json()
        self.assertEqual(payload['turn']['assistantMessage'].get('suggestion'), '要不要把板书再细化一下？')
        self.assertEqual(payload['turn']['assistantMessage']['content'], '教学目标。')
        self.assertEqual(payload['session']['title'], '数学 · 小学三年级 · 分数')
        dumped = json.dumps(payload, ensure_ascii=False)
        self.assertNotIn('FINEDU', dumped)
        self.assertNotIn('要不要补充课堂练习？', dumped)
        # 教师不能导入学生动作；学生不能导入教师动作（上面学生测试已验）。
        wrong = await teacher.post('/studio/import', json={'action': 'coach', 'prompt': 'x', 'answer': '正文'})
        self.assertEqual(wrong.status_code, 422, wrong.text)

        # 离线租约：可导入与读取 Studio 历史，但 /jobs 仍 403。
        await self.login('student')
        offline = await self.offline_client('student')
        imported_off = await offline.post('/studio/import', json={
            'action': 'coach', 'prompt': '离线本地问答的问题',
            'answer': '离线本地问答的回答。\nFINEDU_STUDIO_META: {"subject":"物理","topic":"牛顿定律"}'})
        self.assertEqual(imported_off.status_code, 200, imported_off.text)
        off_payload = imported_off.json()
        self.assertEqual(off_payload['session']['title'], '物理 · 牛顿定律')
        self.assertEqual(off_payload['turn']['state'], 'completed')
        off_sid = off_payload['session']['id']
        listed = await offline.get('/studio/sessions')
        self.assertEqual(listed.status_code, 200, listed.text)
        self.assertIn(off_sid, [item['id'] for item in listed.json()['items']])
        turn_got = await offline.get(f"/studio/turns/{off_payload['turn']['id']}")
        self.assertEqual(turn_got.status_code, 200, turn_got.text)
        self.assertEqual(turn_got.json()['turn']['assistantMessage']['content'], '离线本地问答的回答。')
        denied = await offline.post('/jobs', json={
            'mode': 'coach', 'prompt': 'x', 'model': MODEL, 'effort': 'none', 'confirmSend': True,
            'studio': {'sessionId': off_sid, 'turnId': off_payload['turn']['id']}})
        self.assertEqual(denied.status_code, 403, denied.text)
        # 离线不能给轮次加附件（无在线附件存储）。
        off_turn = (await offline.post(f'/studio/sessions/{off_sid}/turns', json={
            'action': 'coach', 'prompt': '离线带附件', 'attachmentIds': ['C' * 24]}))
        self.assertEqual(off_turn.status_code, 409, off_turn.text)


class StudioAutoContextAndPolicyApiTests(StudioFeatureBase):
    async def test_auto_selected_context_wording_and_minimal_payload(self):
        await self.login('student')
        sid = await self.new_session()
        coach_prompt = '为什么这道题用判别式？'
        started = await self.client.post(f'/studio/sessions/{sid}/turns', json={
            'action': 'coach', 'prompt': coach_prompt,
            'context': [{'kind': 'profile', 'label': '学习档案摘要·函数',
                         'excerpt': '档案摘要：判别式与根的关系需要巩固'}]})
        self.assertEqual(started.status_code, 201, started.text)
        tid = started.json()['turn']['id']
        self.reply = '因为需要判断实根个数。'
        job = await self.client.post('/jobs', json={
            'mode': 'coach', 'prompt': coach_prompt, 'model': MODEL, 'effort': 'none',
            'confirmSend': True, 'studio': {'sessionId': sid, 'turnId': tid}})
        self.assertEqual(job.status_code, 202, job.text)
        self.assertEqual((await self.wait_job(job.json()['id']))['state'], 'completed')
        coach_body = json.dumps(self.requests[-1], ensure_ascii=False)
        self.assertIn('系统按当前学生任务自动筛选的必要摘要', coach_body)
        self.assertIn('来源：学习档案摘要（学习档案摘要·函数）', coach_body)
        self.assertIn('档案摘要：判别式与根的关系需要巩固', coach_body)
        self.assertNotIn('学生主动选择', coach_body)
        self.assertNotIn('学习记忆摘要', coach_body)
        # 仅带本轮选择的摘要，不带本轮教练正文以外的东西：请求消息只有 system + 当前 user。
        messages = self.requests[-1]['messages']
        self.assertEqual([m['role'] for m in messages], ['system', 'user'])
        self.assertIn('系统按当前学生任务自动筛选的必要摘要', messages[0]['content'])

        # 练习：只带自动筛选的 memory 摘要；system 提示记忆写入协议。
        sid2 = await self.new_session()
        practice_prompt = '给我一道配方法练习'
        started2 = await self.client.post(f'/studio/sessions/{sid2}/turns', json={
            'action': 'practice', 'prompt': practice_prompt,
            'context': [{'kind': 'memory', 'label': '学习记忆摘要·配方法',
                         'excerpt': '记忆摘要：配方法容易漏掉常数项'}]})
        self.assertEqual(started2.status_code, 201, started2.text)
        tid2 = started2.json()['turn']['id']
        self.reply = '练习：用配方法解 x^2-4x-5=0。'
        job2 = await self.client.post('/jobs', json={
            'mode': 'quiz', 'prompt': practice_prompt, 'model': MODEL, 'effort': 'none',
            'confirmSend': True, 'studio': {'sessionId': sid2, 'turnId': tid2}})
        self.assertEqual(job2.status_code, 202, job2.text)
        self.assertEqual((await self.wait_job(job2.json()['id']))['state'], 'completed')
        practice_body = json.dumps(self.requests[-1], ensure_ascii=False)
        self.assertIn('系统按当前学生任务自动筛选的必要摘要', practice_body)
        self.assertIn('来源：学习记忆摘要（学习记忆摘要·配方法）', practice_body)
        self.assertIn('记忆摘要：配方法容易漏掉常数项', practice_body)
        self.assertNotIn('学习档案摘要', practice_body)
        self.assertNotIn('学生主动选择', practice_body)
        # 练习 system 追加旧 MEMORY_POLICY（仅提示协议，正文/历史不得泄露）。
        self.assertIn('FINEDU_MEMORY', self.requests[-1]['messages'][0]['content'])
        turn_view = (await self.client.get(f'/studio/turns/{tid2}')).json()['turn']
        self.assertEqual(turn_view['assistantMessage']['content'], '练习：用配方法解 x^2-4x-5=0。')
        self.assertNotIn('FINEDU', json.dumps(turn_view, ensure_ascii=False))


class StudioP1ProtocolTests(StudioFeatureBase):
    async def test_coach_streaming_study_drafts_approve_and_reject(self):
        """流式任意小切片下 FINEDU_STUDY 不进入预览；完成后拆成待确认草稿；确认才落档案，拒绝不落。"""
        await self.login('student')
        sid = await self.new_session()
        reply = ('先看你的函数基础。\n\n'
                 'FINEDU_STUDY: {"op":"profile","markdown":"# 学习画像\\n- 函数基础扎实"}\n'
                 'FINEDU_STUDY: {"op":"plan","markdown":"# 周计划\\n- 周一复习函数"}\n'
                 'FINEDU_STUDY: {"op":"report","week":"2026-W49","markdown":"# 周报\\n- 本周函数进步"}\n'
                 'FINEDU_SUGGESTION: {"text":"请按计划帮我复习函数"}\n'
                 'FINEDU_STUDIO_META: {"subject":"数学","topic":"函数"}\n\n'
                 '最后提醒：先看例题。')
        self.sse_chunks = list(reply)  # 每个字符一个 delta，覆盖所有切分边界。
        self.thought = '教练思考秘密不能出现在预览里'
        prompt = '帮我诊断函数这一章的学习情况'
        started = await self.client.post(f'/studio/sessions/{sid}/turns', json={'action': 'coach', 'prompt': prompt})
        self.assertEqual(started.status_code, 201, started.text)
        tid = started.json()['turn']['id']
        submitted = await self.client.post('/jobs', json={
            'mode': 'coach', 'prompt': prompt, 'model': MODEL, 'effort': 'none',
            'confirmSend': True, 'studio': {'sessionId': sid, 'turnId': tid}})
        self.assertEqual(submitted.status_code, 202, submitted.text)
        job_id = submitted.json()['id']
        snapshots = await self.poll_job_snapshots(job_id)
        self.assertGreater(len(snapshots), 3)
        saw_partial = False
        for snapshot in snapshots:
            preview = snapshot['answer']
            if snapshot['state'] == 'running' and preview:
                saw_partial = True
            self.assertEqual(snapshot['reasoning'], '')
            self.assertNotIn('教练思考秘密', json.dumps(snapshot, ensure_ascii=False))
            for forbidden in ('FINEDU', '{"op"', '学习画像', '函数基础扎实', '周计划', '本周函数进步'):
                self.assertNotIn(forbidden, preview)
            # 预览是最新安全可见正文的前缀（只会落后，不会抢跑或回退）。
            if snapshot['state'] == 'completed':
                self.assertTrue(snapshot['answer'].startswith(preview))
        self.assertTrue(saw_partial, 'expected to observe at least one non-empty running preview')
        done = snapshots[-1]
        self.assertEqual(done['state'], 'completed', done)
        final_answer = done['answer']
        self.assertIn('先看你的函数基础。', final_answer)
        self.assertIn('最后提醒：先看例题。', final_answer)
        self.assertNotIn('FINEDU', final_answer)
        self.assertNotIn('学习画像', final_answer)
        self.assertNotIn('函数基础扎实', final_answer)
        self.assertEqual(done['reasoning'], '')
        self.assertEqual(done['suggestion'], '请按计划帮我复习函数')
        self.assertEqual(done['meta'], {'subject': '数学', 'topic': '函数'})
        self.assertEqual(done['studio']['saved'], True)
        drafts = done['drafts']
        self.assertEqual([item['kind'] for item in drafts], ['profile', 'plan', 'report'])
        self.assertEqual(drafts[0]['text'], '# 学习画像\n- 函数基础扎实')
        self.assertEqual(drafts[1]['text'], '# 周计划\n- 周一复习函数')
        self.assertEqual(drafts[2], {'kind': 'report', 'week': '2026-W49', 'text': '# 周报\n- 本周函数进步'})

        # 草稿只在内存 job 中；确认前学习档案不应出现草案内容。
        before = await self.client.get('/study/archive')
        self.assertEqual(before.status_code, 200, before.text)
        self.assertNotIn('函数基础扎实', json.dumps(before.json(), ensure_ascii=False))

        # 落库轮次/导出均无隐藏协议。
        turn_view = (await self.client.get(f'/studio/turns/{tid}')).json()['turn']
        self.assertEqual(turn_view['assistantMessage']['content'], final_answer)
        self.assertEqual(turn_view['assistantMessage']['suggestion'], '请按计划帮我复习函数')
        self.assertNotIn('FINEDU', json.dumps(turn_view, ensure_ascii=False))
        exported = await self.client.get(f'/studio/sessions/{sid}/export?includeResults=true')
        exported_flat = json.dumps(exported.json(), ensure_ascii=False)
        self.assertNotIn('FINEDU', exported_flat)
        self.assertNotIn('函数基础扎实', exported_flat)
        self.assert_not_secret_disk()

        approved = await self.client.post(f'/jobs/{job_id}/archive/approve')
        self.assertEqual(approved.status_code, 200, approved.text)
        self.assertNotIn('drafts', approved.json())
        archive = (await self.client.get('/study/archive')).json()
        self.assertIn('函数基础扎实', archive['profile'])
        self.assertIn('周一复习函数', archive['plan'])
        self.assertTrue(any('本周函数进步' in item['markdown'] for item in archive['reports']))
        # 重复确认被拒绝。
        again = await self.client.post(f'/jobs/{job_id}/archive/approve')
        self.assertEqual(again.status_code, 409, again.text)

        # 拒绝路径：草稿不落档案，已确认内容保留。
        self.sse_chunks = None
        self.thought = None
        self.reply = ('再看一次。\n'
                      'FINEDU_STUDY: {"op":"profile","markdown":"# 拒绝的画像\\n- 不应写入"}\n'
                      'FINEDU_STUDY: {"op":"plan","markdown":"# 拒绝的计划\\n- 不应写入"}')
        prompt2 = '再帮我更新一次档案'
        turn2 = (await self.client.post(f'/studio/sessions/{sid}/turns', json={
            'action': 'coach', 'prompt': prompt2})).json()['turn']
        job2 = await self.client.post('/jobs', json={
            'mode': 'coach', 'prompt': prompt2, 'model': MODEL, 'effort': 'none', 'confirmSend': True,
            'studio': {'sessionId': sid, 'turnId': turn2['id']}})
        self.assertEqual(job2.status_code, 202, job2.text)
        done2 = await self.wait_job(job2.json()['id'])
        self.assertEqual(done2['state'], 'completed', done2)
        self.assertEqual([item['kind'] for item in done2['drafts']], ['profile', 'plan'])
        self.assertNotIn('FINEDU', done2['answer'])
        rejected = await self.client.post(f"/jobs/{done2['id']}/archive/reject")
        self.assertEqual(rejected.status_code, 200, rejected.text)
        self.assertNotIn('drafts', rejected.json())
        archive2 = json.dumps((await self.client.get('/study/archive')).json(), ensure_ascii=False)
        self.assertNotIn('拒绝的画像', archive2)
        self.assertNotIn('拒绝的计划', archive2)
        self.assertIn('函数基础扎实', archive2)

    def assert_not_secret_disk(self):
        self.assert_no_secret_on_disk('FINEDU_STUDY'.encode('utf-8'), '函数基础扎实'.encode('utf-8'),
                                      '教练思考秘密'.encode('utf-8'))

    async def test_practice_streaming_memory_capture_and_reject_invalid(self):
        await self.login('student')
        sid = await self.new_session()
        reply = ('练习见下。\n\n'
                 'FINEDU_MEMORY: {"kind":"weakness","content":"配方法容易漏掉常数项","subject":"数学",'
                 '"tags":["配方法"],"evidence":"练习作答"}\n'
                 'FINEDU_MEMORY: {"kind":"badkind","content":"非法类型不应写入"}\n'
                 'FINEDU_SUGGESTION: {"text":"再来一道配方法练习"}\n'
                 'FINEDU_STUDIO_META: {"subject":"数学","topic":"配方法"}')
        self.sse_chunks = [reply[i:i + 2] for i in range(0, len(reply), 2)]
        self.thought = '练习思考秘密'
        prompt = '给我一道配方法练习'
        turn = (await self.client.post(f'/studio/sessions/{sid}/turns', json={
            'action': 'practice', 'prompt': prompt})).json()['turn']
        submitted = await self.client.post('/jobs', json={
            'mode': 'quiz', 'prompt': prompt, 'model': MODEL, 'effort': 'none', 'confirmSend': True,
            'studio': {'sessionId': sid, 'turnId': turn['id']}})
        self.assertEqual(submitted.status_code, 202, submitted.text)
        snapshots = await self.poll_job_snapshots(submitted.json()['id'])
        for snapshot in snapshots:
            self.assertEqual(snapshot['reasoning'], '')
            self.assertNotIn('练习思考秘密', json.dumps(snapshot, ensure_ascii=False))
            for forbidden in ('FINEDU', '{"kind"', '配方法容易漏掉常数项', '练习作答', '非法类型不应写入'):
                self.assertNotIn(forbidden, snapshot['answer'])
        done = snapshots[-1]
        self.assertEqual(done['state'], 'completed', done)
        self.assertEqual(done['answer'], '练习见下。')
        self.assertEqual(done['suggestion'], '再来一道配方法练习')
        self.assertNotIn('drafts', done)

        memories = (await self.client.get('/workspace/memories')).json()['entries']
        contents = [entry['content'] for entry in memories]
        self.assertIn('配方法容易漏掉常数项', contents)
        self.assertNotIn('非法类型不应写入', contents)
        weakness = next(entry for entry in memories if entry['content'] == '配方法容易漏掉常数项')
        self.assertEqual(weakness['kind'], 'weakness')
        self.assertEqual(weakness['subject'], '数学')

        turn_view = (await self.client.get(f'/studio/turns/{turn["id"]}')).json()['turn']
        self.assertEqual(turn_view['assistantMessage']['content'], '练习见下。')
        self.assertNotIn('FINEDU_MEMORY', json.dumps(turn_view, ensure_ascii=False))
        exported = await self.client.get(f'/studio/sessions/{sid}/export')
        self.assertNotIn('FINEDU', json.dumps(exported.json(), ensure_ascii=False))

    async def test_review_streaming_grade_recording_and_missing_grade(self):
        await self.login('student')
        sid = await self.new_session()
        reply = ('解题步骤清楚。\n\n'
                 'FINEDU_GRADE: {"score":75,"topics":["分配律"],"mistakes":["第1题 2(x-3)=8：漏乘常数，括号展开应为2x-6。"]}\n'
                 'FINEDU_SUGGESTION: {"text":"讲讲解方程去括号"}\n'
                 'FINEDU_STUDIO_META: {"subject":"数学","topic":"一元一次方程"}')
        self.sse_chunks = list(reply)
        self.thought = '批改思考秘密'
        prompt = '请点评这份作业'
        turn = (await self.client.post(f'/studio/sessions/{sid}/turns', json={
            'action': 'review', 'prompt': prompt})).json()['turn']
        submitted = await self.client.post('/jobs', json={
            'mode': 'review', 'prompt': prompt, 'model': MODEL, 'effort': 'none', 'confirmSend': True,
            'studio': {'sessionId': sid, 'turnId': turn['id']}})
        self.assertEqual(submitted.status_code, 202, submitted.text)
        snapshots = await self.poll_job_snapshots(submitted.json()['id'])
        for snapshot in snapshots:
            self.assertEqual(snapshot['reasoning'], '')
            self.assertNotIn('批改思考秘密', json.dumps(snapshot, ensure_ascii=False))
            for forbidden in ('FINEDU', '"score"', '漏乘常数', '{"score"'):
                self.assertNotIn(forbidden, snapshot['answer'])
        done = snapshots[-1]
        self.assertEqual(done['state'], 'completed', done)
        expected_answer = '**本次成绩：75 / 100**\n\n解题步骤清楚。'
        self.assertEqual(done['answer'], expected_answer)
        self.assertEqual(done['suggestion'], '讲讲解方程去括号')
        self.assertNotIn('FINEDU', done['answer'])

        turn_view = (await self.client.get(f'/studio/turns/{turn["id"]}')).json()['turn']
        self.assertEqual(turn_view['assistantMessage']['content'], expected_answer)
        round_snapshot = (await self.client.get('/workspace')).json()
        self.assertEqual(round_snapshot['total'], 1, round_snapshot)
        rounds_flat = json.dumps(round_snapshot['rounds'], ensure_ascii=False)
        self.assertIn('解题步骤清楚', rounds_flat)
        self.assertIn('75', rounds_flat)
        memories = (await self.client.get('/workspace/memories')).json()['entries']
        self.assertTrue(any('分配律' in json.dumps(entry, ensure_ascii=False) for entry in memories), memories)
        exported = await self.client.get(f'/studio/sessions/{sid}/export?includeResults=true')
        exported_flat = json.dumps(exported.json(), ensure_ascii=False)
        self.assertIn('本次成绩：75 / 100', exported_flat)
        self.assertNotIn('FINEDU', exported_flat)

        # 缺评分：只追加提示、不写成绩/错题、不崩。
        self.sse_chunks = None
        self.thought = None
        self.reply = '只讲讲思路，没有输出成绩协议。'
        prompt2 = '再点评一次没有评分的回答'
        turn2 = (await self.client.post(f'/studio/sessions/{sid}/turns', json={
            'action': 'review', 'prompt': prompt2})).json()['turn']
        job2 = await self.client.post('/jobs', json={
            'mode': 'review', 'prompt': prompt2, 'model': MODEL, 'effort': 'none', 'confirmSend': True,
            'studio': {'sessionId': sid, 'turnId': turn2['id']}})
        self.assertEqual(job2.status_code, 202, job2.text)
        done2 = await self.wait_job(job2.json()['id'])
        self.assertEqual(done2['state'], 'completed', done2)
        self.assertTrue(done2['answer'].endswith('未记录成绩：没有完整有效的评分，请核对原题和作答。'), done2['answer'])
        self.assertNotIn('本次成绩', done2['answer'])
        self.assertEqual((await self.client.get('/workspace')).json()['total'], 1)


class StudioStreamSanitizerSlicingTests(unittest.TestCase):
    """任意切片安全前缀清洗：协议名/JSON/隐藏载荷/思考内容永不出现在任何快照。"""

    HIDDEN_MARKERS = ('FINEDU', '{"', '思考秘密', '内心秘密', '函数基础扎实', '画像秘密', '记忆秘密',
                      'grade秘密', 'profile秘密', '半截画像', '无换行建议', '练习卷秘密')

    RAW_CASES = {
        'all_protocols': (
            '开头正文。\n<think>这是思考秘密XYZ</think>\n中间正文。\n'
            'FINEDU_STUDIO_META: {"subject":"数学","topic":"函数"}\n'
            'FINEDU_SUGGESTION: {"text":"继续讲函数定义域"}\n'
            'FINEDU_STUDY: {"op":"profile","markdown":"# 画像秘密\\n- 函数基础扎实"}\n'
            'FINEDU_STUDY: {"op":"plan","markdown":"# plan\\n- 周一"}'
            'FINEDU_STUDY: {"op":"report","week":"2026-W49","markdown":"# 周报\\n- 内容"}\n'
            'FINEDU_MEMORY: {"kind":"note","content":"记忆秘密"}\n'
            'FINEDU_GRADE: {"score":88,"topics":["函数"],"mistakes":[]}\n'
            '结尾正文。'),
        'suggestion_no_newline': '正文。\nFINEDU_SUGGESTION: {"text":"无换行建议"}',
        'subagent_route': (
            '讨论正文。\nFINEDU_SUBAGENT: {"kind":"exercise","title":"练习卷秘密",'
            '"brief":"5 道一次函数题，难度递进","reason":"需要可直接打印的练习卷"}'),
        'inline_in_body': (
            '正文前半。FINEDU_STUDIO_META: {"subject":"物理","topic":"力学"}后半。\n'
            'FINEDU_GRADE: {"score":60,"topics":["力学"],"mistakes":[]}收尾。'),
        'truncated_json': '正文。\nFINEDU_STUDY: {"op":"profile","markdown":"半截画像',
        'invalid_json_line': '正文甲。\nFINEDU_GRADE: {grade秘密不是 JSON}\n结尾甲。',
        'truncated_token': '正文乙。\nFINEDU_STUDY: {"op":"profile","markdown":"半截画像"}\nFINEDU_',
        'only_marker_prefix': '正文丙提到 FINEDU_ 但不是协议。',
        'think_only': '<think>内心秘密还在思考</think>\n正文丁。\nFINEDU_STUDIO_META: {"subject":"英语","topic":"时态"}',
        'think_truncated': '正文戊。<think>内心秘密没有闭合',
    }

    def chunk_plans(self, text: str):
        yield 'one', [text[i:i + 1] for i in range(len(text))]
        yield 'two', [text[i:i + 2] for i in range(0, len(text), 2)]
        yield 'three', [text[i:i + 3] for i in range(0, len(text), 3)]
        rng = random.Random(20261220)
        chunks, index = [], 0
        while index < len(text):
            size = rng.randint(1, 5)
            chunks.append(text[index:index + size])
            index += size
        yield 'random', chunks
        yield 'whole', [text]

    def assert_safe(self, value: str, label: str):
        for marker in self.HIDDEN_MARKERS:
            self.assertNotIn(marker, value, f'{label}: leaked {marker!r} in {value!r}')

    def test_every_slice_never_leaks_hidden_protocols_or_thoughts(self):
        for case_name, raw in self.RAW_CASES.items():
            expected_clean, expected_suggestion, expected_meta = clean_studio_answer(raw, role='student')
            self.assert_safe(expected_clean, f'{case_name}/one-shot-clean')
            for plan_name, chunks in self.chunk_plans(raw):
                sanitizer = StudioStreamSanitizer(role='student')
                preview = ''
                for index, chunk in enumerate(chunks):
                    delta = sanitizer.feed(chunk)
                    self.assertIsInstance(delta, str)
                    preview += delta
                    self.assert_safe(preview, f'{case_name}/{plan_name}/chunk-{index}')
                    self.assertTrue(expected_clean.startswith(preview.strip()),
                                    f'{case_name}/{plan_name}: preview not prefix of final clean: {preview!r}')
                details = sanitizer.finish_details()
                clean, suggestion, meta = sanitizer.finish()
                self.assert_safe(clean, f'{case_name}/{plan_name}/final')
                self.assertEqual(clean, expected_clean, f'{case_name}/{plan_name}')
                self.assertEqual(details['clean'], expected_clean, f'{case_name}/{plan_name}')
                self.assertEqual(suggestion, expected_suggestion, f'{case_name}/{plan_name}')
                self.assertEqual(meta, expected_meta, f'{case_name}/{plan_name}')
                self.assertEqual(preview, clean, f'{case_name}/{plan_name}: preview != final clean')
        # 具体载荷解析结果抽查。
        details = StudioStreamSanitizer(role='student').finish_details()
        self.assertEqual(details['clean'], '')
        sanitizer = StudioStreamSanitizer(role='student')
        raw = self.RAW_CASES['all_protocols']
        for chunk in [raw[i:i + 1] for i in range(len(raw))]:
            sanitizer.feed(chunk)
        details = sanitizer.finish_details()
        self.assertEqual(details['suggestion'], '继续讲函数定义域')
        self.assertEqual(details['meta'], {'subject': '数学', 'topic': '函数'})
        self.assertEqual(details['grade']['score'], 88)
        self.assertEqual([op['op'] for op in details['study_ops']], ['profile', 'plan', 'report'])
        self.assertEqual(details['study_ops'][0]['markdown'], '# 画像秘密\n- 函数基础扎实')
        self.assertEqual(details['memories'], [{'kind': 'note', 'content': '记忆秘密'}])

    def test_teacher_role_also_parses_suggestion_without_leaking(self):
        raw = self.RAW_CASES['all_protocols']
        expected_clean, expected_suggestion, expected_meta = clean_studio_answer(raw, role='teacher')
        self.assertEqual(expected_suggestion, '继续讲函数定义域')
        for plan_name, chunks in self.chunk_plans(raw):
            sanitizer = StudioStreamSanitizer(role='teacher')
            preview = ''
            for chunk in chunks:
                preview += sanitizer.feed(chunk)
                self.assert_safe(preview, f'teacher/{plan_name}')
                self.assertNotIn('继续讲函数定义域', preview)
            details = sanitizer.finish_details()
            self.assertEqual(details['suggestion'], expected_suggestion)
            self.assertEqual(details['meta'], expected_meta)
            self.assertEqual(details['clean'], expected_clean, plan_name)
            self.assertEqual(preview, expected_clean, plan_name)

    def test_teacher_stream_parses_subagent_without_leaking(self):
        raw = self.RAW_CASES['subagent_route']
        for plan_name, chunks in self.chunk_plans(raw):
            sanitizer = StudioStreamSanitizer(role='teacher')
            preview = ''
            for chunk in chunks:
                preview += sanitizer.feed(chunk)
                self.assert_safe(preview, f'teacher-subagent/{plan_name}')
            details = sanitizer.finish_details()
            self.assertEqual(details['clean'], '讨论正文。', plan_name)
            self.assertEqual(details['subagent']['kind'], 'exercise', plan_name)
            self.assertEqual(details['subagent']['title'], '练习卷秘密', plan_name)
            self.assertEqual(details['subagent']['reason'], '需要可直接打印的练习卷', plan_name)
        # 学生侧即使出现该协议也不会被路由。
        student = StudioStreamSanitizer(role='student')
        student.feed(raw)
        self.assertIsNone(student.finish_details()['subagent'])

    def test_malformed_study_memory_grade_payloads_do_not_crash_or_leak(self):
        cases = [
            '正文。\nFINEDU_STUDY: {"op":"profile","markdown":"半截画像',
            '正文。\nFINEDU_MEMORY: {"kind":"note","content":"记忆秘密"\nFINEDU_GRADE: {"score":',
            '正文。\nFINEDU_GRADE: [1,2,3]\nFINEDU_STUDY: "字符串"\nFINEDU_MEMORY: 123',
        ]
        for raw in cases:
            for plan_name, chunks in self.chunk_plans(raw):
                sanitizer = StudioStreamSanitizer(role='student')
                preview = ''
                for chunk in chunks:
                    preview += sanitizer.feed(chunk)
                    self.assert_safe(preview, f'malformed/{plan_name}')
                details = sanitizer.finish_details()
                self.assert_safe(details['clean'], f'malformed/{plan_name}/final')
                self.assertEqual(preview, details['clean'], f'malformed/{plan_name}')
                self.assertTrue(details['clean'].startswith('正文。'), f'malformed/{plan_name}: {details["clean"]!r}')


class StudioRunStudioWithoutWorkspaceTests(unittest.IsolatedAsyncioTestCase):
    """`_run_studio` 在无 workspace（如测试/离线边界）时对三类 P1 协议不崩、不写、不泄露。"""

    async def test_study_memory_grade_protocols_without_workspace_are_clean(self):
        cases = [
            ('coach', '教练正文。\nFINEDU_STUDY: {"op":"profile","markdown":"# 画像秘密"}'),
            ('practice', '练习正文。\nFINEDU_MEMORY: {"kind":"note","content":"记忆秘密"}'),
            ('review', '点评正文。\nFINEDU_GRADE: {"score":88,"topics":["函数"],"mistakes":[]}'),
            ('review', '点评正文二。'),
        ]
        for action, raw in cases:
            store = mock.MagicMock()
            job = Job(studio=StudioJob(store=store, session_id='sid', turn_id='tid', role='student',
                                       action=action, system='系统', prompt='问题', workspace=None))

            async def fake_generate(*args, **kwargs):
                on_delta = kwargs.get('on_delta')
                if on_delta is not None:
                    on_delta(raw, '思考秘密')
                return raw, '思考秘密'

            with mock.patch('backend.agent.generate', new=fake_generate):
                scheduler = Scheduler(None)
                await scheduler._run_studio(job, b'fake-key', Generation('m', 'none', None))
            self.assertEqual(job.state, 'completed', (action, job.error))
            self.assertEqual(job.reasoning, '')
            self.assertNotIn('FINEDU', job.answer)
            self.assertNotIn('思考秘密', job.answer)
            self.assertNotIn('画像秘密', job.answer)
            self.assertNotIn('记忆秘密', job.answer)
            self.assertEqual(job.drafts, [])
            view = job.view()
            self.assertEqual(view['reasoning'], '')
            self.assertNotIn('drafts', view)
            self.assertEqual(view['answer'], job.answer)
            self.assertNotIn('FINEDU', json.dumps(view, ensure_ascii=False))
            store.complete_turn.assert_not_called()  # 持久化由 on_job_done 负责，此处未挂回调

    async def test_review_grade_save_failure_keeps_visible_answer_completed(self):
        class FailingWorkspace:
            root = Path(tempfile.gettempdir()) / 'finedu-studio-failing-workspace'
            called = False

            def append(self, *args, **kwargs):
                self.called = True
                raise OSError('disk full')

        workspace = FailingWorkspace()
        raw = '点评正文。\nFINEDU_GRADE: {"score":88,"topics":["函数"],"mistakes":[]}'
        job = Job(studio=StudioJob(store=mock.MagicMock(), session_id='sid', turn_id='tid', role='student',
                                   action='review', system='系统', prompt='问题', workspace=workspace))

        async def fake_generate(*args, **kwargs):
            return raw, ''

        with mock.patch('backend.agent.generate', new=fake_generate):
            await Scheduler(None)._run_studio(job, b'fake-key', Generation('m', 'none', None))
        self.assertTrue(workspace.called)
        self.assertEqual(job.state, 'completed', job.error)
        self.assertEqual(job.answer, '点评正文。\n\n成绩保存失败，请检查本地工作区。')
        self.assertNotIn('FINEDU', job.answer)

    async def test_coach_draft_staging_failure_does_not_break_answer(self):
        class BrokenWorkspace:
            root = object()  # stage_study_ops 会因路径类型异常而失败

        raw = '教练正文。\nFINEDU_STUDY: {"op":"profile","markdown":"# 画像秘密"}'
        job = Job(studio=StudioJob(store=mock.MagicMock(), session_id='sid', turn_id='tid', role='student',
                                   action='coach', system='系统', prompt='问题', workspace=BrokenWorkspace()))

        async def fake_generate(*args, **kwargs):
            return raw, ''

        with mock.patch('backend.agent.generate', new=fake_generate), \
                mock.patch('backend.agent.stage_study_ops', side_effect=RuntimeError('staging failed')):
            await Scheduler(None)._run_studio(job, b'fake-key', Generation('m', 'none', None))
        self.assertEqual(job.state, 'completed', job.error)
        self.assertEqual(job.answer, '教练正文。')
        self.assertEqual(job.drafts, [])

    async def test_teacher_discussion_subagent_routes_but_other_actions_do_not(self) -> None:
        raw = ('讨论正文。\nFINEDU_SUBAGENT: {"kind":"exercise","title":"一次函数练习卷","subject":"数学",'
               '"grade":"初二","topic":"一次函数","brief":"5 道题，难度递进","reason":"需要可直接打印的练习卷"}')

        async def fake_generate(*args, **kwargs):
            return raw, ''

        with mock.patch('backend.agent.generate', new=fake_generate):
            discussion = Job(studio=StudioJob(store=mock.MagicMock(), session_id='sid', turn_id='tid',
                                              role='teacher', action='discussion', system='系统', prompt='问题',
                                              workspace=None))
            await Scheduler(None)._run_studio(discussion, b'fake-key', Generation('m', 'none', None))
            self.assertEqual(discussion.state, 'completed', discussion.error)
            self.assertEqual(discussion.answer, '讨论正文。')
            self.assertEqual(discussion.subagent['kind'], 'exercise')
            self.assertEqual(discussion.subagent['title'], '一次函数练习卷')
            self.assertEqual(discussion.subagent['brief'], '5 道题，难度递进')
            self.assertEqual(discussion.view()['subagent']['kind'], 'exercise')
            self.assertNotIn('FINEDU', json.dumps(discussion.view(), ensure_ascii=False))

            design = Job(studio=StudioJob(store=mock.MagicMock(), session_id='sid', turn_id='tid',
                                          role='teacher', action='design', system='系统', prompt='问题',
                                          workspace=None))
            await Scheduler(None)._run_studio(design, b'fake-key', Generation('m', 'none', None))
            self.assertEqual(design.state, 'completed', design.error)
            self.assertIsNone(design.subagent)
            self.assertIsNone(design.view()['subagent'])


if __name__ == '__main__':
    unittest.main()
