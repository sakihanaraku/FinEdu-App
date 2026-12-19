"""Online multimodal attachments: API-reported capabilities, upload, chat blocks, offline stub."""
import asyncio
import base64
import io
import json
import os
import tempfile
import unittest
import zipfile
from pathlib import Path
from unittest import mock

import httpx

from backend.accounts import AccountStore
from backend.api import SECRET_ENV, create_app
from backend.multimodal import (ATTACHMENT_BODY_LIMIT, MAX_FILE_BYTES, MAX_PENDING_PER_USER,
                                OFFLINE_MULTIMODAL, ApiMultimodal, AttachmentError, AttachmentStore,
                                OfflineMultimodal, classify_attachment, model_capabilities)
from backend.vault import Vault, dpapi

KEY = b'fake-unit-test-key'
PASSWORD = 'teacher'
SESSION = {'X-FinEdu-Session': 'test-session'}
PNG = b'\x89PNG\r\n\x1a\n' + b'\x00' * 64
PDF = b'%PDF-1.4\n1 0 obj\n<<>>\nendobj\n'


def docx_bytes():
    buffer = io.BytesIO()
    with zipfile.ZipFile(buffer, 'w') as archive:
        archive.writestr('[Content_Types].xml', '<Types/>')
        archive.writestr('word/document.xml', '<w:document/>')
    return buffer.getvalue()


CATALOG = [
    {'id': 'vision-model', 'name': 'Vision', 'input_modalities': ['text', 'image'],
     'output_modalities': ['text']},
    {'id': 'file-model', 'name': 'File', 'input_modalities': ['text', 'image'],
     'output_modalities': ['text'], 'api_capabilities': {'files': True}},
    {'id': 'doc-model', 'name': 'Doc', 'input_modalities': ['text', 'document'],
     'output_modalities': ['text']},
    {'id': 'text-model', 'name': 'Text', 'input_modalities': ['text'], 'output_modalities': ['text']},
]


class ModelCapabilityTests(unittest.TestCase):
    def test_capabilities_follow_api_metadata_only(self):
        self.assertEqual(model_capabilities({'input_modalities': ['text']}),
                         {'images': False, 'files': False})
        self.assertEqual(model_capabilities({'input_modalities': ['text', 'image']}),
                         {'images': True, 'files': False})
        self.assertEqual(model_capabilities({'input_modalities': ['text', 'file']}),
                         {'images': False, 'files': True})
        self.assertEqual(model_capabilities({'input_modalities': ['text', 'document']}),
                         {'images': False, 'files': True})
        self.assertEqual(model_capabilities({
            'input_modalities': ['text', 'image'], 'api_capabilities': {'files': True}}),
            {'images': True, 'files': True})
        self.assertEqual(model_capabilities({
            'input_modalities': ['text'], 'api_capabilities': {'file_parsing': 'supported'}}),
            {'images': False, 'files': True})
        self.assertEqual(model_capabilities({
            'input_modalities': ['text'], 'capabilities': ['file_upload']}),
            {'images': False, 'files': True})
        # Unsupported/unknown/disabled declarations never enable anything.
        for payload in (
            {}, {'input_modalities': 'image'}, {'input_modalities': ['audio']},
            {'input_modalities': ['text'], 'api_capabilities': {'files': 'disabled'}},
            {'input_modalities': ['text'], 'api_capabilities': {'anthropic_messages': {
                'system_prompt_update': 'in-history', 'tool_update': 'addition-only'}}},
            {'input_modalities': ['text'], 'api_capabilities': {'profile': True}},
            {'input_modalities': ['text'], 'capabilities': {'files': False}},
        ):
            with self.subTest(payload=payload):
                self.assertEqual(model_capabilities(payload), {'images': False, 'files': False})

    def test_provider_interface_and_offline_stub(self):
        self.assertEqual(ApiMultimodal().state().view(), {
            'provider': 'deepseek-api', 'online': True, 'available': True,
            'kinds': ['image', 'file'], 'reason': ''})
        offline = OfflineMultimodal()
        self.assertEqual(offline.state().view(), {
            'provider': 'offline', 'online': False, 'available': False, 'kinds': [],
            'reason': OFFLINE_MULTIMODAL})
        with self.assertRaises(AttachmentError) as caught:
            offline.require_upload()
        self.assertEqual((caught.exception.status, str(caught.exception)), (403, OFFLINE_MULTIMODAL))


class AttachmentStoreTests(unittest.TestCase):
    def test_classification_uses_content(self):
        self.assertEqual(classify_attachment('photo.png', PNG), ('image', 'image/png', ''))
        self.assertEqual(classify_attachment('a.jpg', b'\xff\xd8\xff\xe0' + b'0' * 8),
                         ('image', 'image/jpeg', ''))
        self.assertEqual(classify_attachment('a.gif', b'GIF89a' + b'0' * 8), ('image', 'image/gif', ''))
        self.assertEqual(classify_attachment('a.webp', b'RIFF' + b'\0\0\0\0' + b'WEBP' + b'0' * 8),
                         ('image', 'image/webp', ''))
        # Real image bytes named .txt are still an image.
        self.assertEqual(classify_attachment('note.txt', PNG), ('image', 'image/png', ''))
        self.assertEqual(classify_attachment('scan.pdf', PDF), ('file', 'application/pdf', 'text_recognition'))
        self.assertEqual(classify_attachment('essay.docx', docx_bytes())[2], 'text_recognition')
        self.assertEqual(classify_attachment('notes.md', '你好'.encode()), ('file', 'text/plain', 'user_data'))
        for name, data, message in (
            ('fake.png', b'not an image', '不支持该文件类型。'),
            ('evil.exe', b'MZ' + b'\x00' * 64, '不支持该文件类型。'),
            ('broken.docx', b'PK\x03\x04broken', '不支持该文件类型。'),
            ('gbk.txt', '中文'.encode('gbk'), '仅支持 UTF-8 编码的文本文件。'),
            ('empty.txt', b'', '附件内容为空。'),
        ):
            with self.subTest(name=name):
                with self.assertRaises(AttachmentError) as caught:
                    classify_attachment(name, data)
                self.assertEqual(str(caught.exception), message)
        with self.assertRaises(AttachmentError) as caught:
            classify_attachment('big.png', PNG + b'\x00' * MAX_FILE_BYTES)
        self.assertEqual((caught.exception.status, str(caught.exception)), (413, '附件过大，单个附件不能超过 8 MB。'))

    def test_store_names_ttl_limits_and_ownership(self):
        now = [100.0]
        store = AttachmentStore(clock=lambda: now[0], ttl=60, max_pending=2, max_bytes=len(PNG) * 2 + 4)
        draft = store.add('teacher', '..\\..\\我的 图片.png', PNG)
        self.assertEqual((draft.name, draft.kind, draft.owner), ('我的 图片.png', 'image', 'teacher'))
        self.assertEqual(store.public(draft)['kind'], 'image')
        for bad in ('', '   ', '...', 'a' * 121, '\x00'):
            with self.subTest(bad=bad):
                with self.assertRaises(AttachmentError):
                    store.add('teacher', bad, PNG)
        second = store.add('teacher', 'two.png', PNG)
        with self.assertRaises(AttachmentError) as caught:
            store.add('teacher', 'three.png', PNG)
        self.assertEqual((caught.exception.status, str(caught.exception)),
                         (409, '待发送附件过多，请先发送或移除部分附件。'))
        # Another owner cannot select or discard the draft.
        with self.assertRaises(AttachmentError) as caught:
            store.select('student', [draft.id])
        self.assertEqual((caught.exception.status, str(caught.exception)), (409, '附件已失效，请重新上传。'))
        self.assertFalse(store.discard('student', draft.id))
        self.assertEqual([item.id for item in store.select('teacher', [draft.id, second.id])],
                         [draft.id, second.id])
        # Expired attachments are pruned; malformed ids are rejected.
        now[0] += 61
        with self.assertRaises(AttachmentError):
            store.select('teacher', [draft.id])
        self.assertEqual(store.count('teacher'), 0)
        store.add('teacher', 'one.txt', b'hi')
        self.assertEqual(store.count('teacher'), 1)
        with self.assertRaises(AttachmentError):
            store.select('teacher', ['../not-an-id'])
        store.clear('teacher')
        self.assertEqual(store.count('teacher'), 0)
    def test_store_total_byte_limit(self):
        store = AttachmentStore(clock=lambda: 0.0, max_pending=10, max_bytes=30)
        store.add('teacher', 'a.txt', b'1234567890')
        store.add('teacher', 'b.txt', b'1234567890')
        with self.assertRaises(AttachmentError) as caught:
            store.add('teacher', 'c.txt', b'12345678901')
        self.assertEqual((caught.exception.status, str(caught.exception)),
                         (409, '待发送附件总大小过大，请减少附件。'))


class MultimodalApiTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.folder = tempfile.TemporaryDirectory()
        self.addCleanup(self.folder.cleanup)
        self.root = Path(self.folder.name)
        self.chat_requests = []
        self.file_requests = []
        self.events = []
        self.file_status = 200
        self.file_id = 'file-api-test123'
        self.catalog = list(CATALOG)

        async def provider(request):
            if request.url.path == '/models':
                return httpx.Response(200, json={'data': self.catalog})
            if request.url.path == '/files':
                self.events.append('files')
                self.file_requests.append(request)
                if self.file_status != 200:
                    return httpx.Response(self.file_status, json={'error': 'mock'})
                return httpx.Response(200, json={
                    'id': self.file_id, 'object': 'file', 'bytes': len(request.content),
                    'created_at': 1700000000, 'filename': 'upload', 'purpose': 'user_data'})
            self.events.append('chat')
            self.chat_requests.append(json.loads(request.content))
            return httpx.Response(200, json={'choices': [
                {'message': {'content': '已收到附件。'}, 'finish_reason': 'stop'}]})

        self.store = AccountStore(self.root / 'account.sqlite3')
        self.api = create_app('test-session', Vault(self.root / 'secret.dpapi'),
                              httpx.MockTransport(provider), self.store)
        self.lifespan = self.api.router.lifespan_context(self.api)
        await self.lifespan.__aenter__()
        self.addAsyncCleanup(self.lifespan.__aexit__, None, None, None)
        self.transport = httpx.ASGITransport(app=self.api)
        self.client = httpx.AsyncClient(base_url='http://test', transport=self.transport, headers=SESSION)
        self.addAsyncCleanup(self.client.aclose)
        await self.sign_in(self.client, 'teacher')
        self.assertEqual((await self.client.get('/models')).status_code, 200)

    async def sign_in(self, client, username, key=KEY):
        envelope = dpapi(username.encode('utf-16-le'), decrypt=False)
        with mock.patch.dict(os.environ):
            if key is None:
                os.environ.pop(SECRET_ENV, None)
            else:
                os.environ[SECRET_ENV] = key.decode()
            response = await client.post('/auth/login?username=' + username, content=envelope)
        self.assertEqual(response.status_code, 200, response.text)
        client.headers['X-FinEdu-Auth'] = response.json()['token']

    async def upload(self, name, data, *, client=None, expect=201):
        payload = {'name': name, 'data': base64.b64encode(data).decode()}
        response = await (client or self.client).post('/attachments', json=payload)
        self.assertEqual(response.status_code, expect, response.text)
        return response.json()

    async def submit(self, model, attachments=(), **extra):
        body = {'mode': 'tutor', 'prompt': '请看看这个附件。', 'model': model, 'effort': 'none',
                'attachments': [{'id': item} for item in attachments], **extra}
        return await self.client.post('/jobs', json=body)

    async def wait_completed(self, job_id):
        for _ in range(500):
            payload = (await self.client.get('/jobs/' + job_id)).json()
            if payload['state'] in ('completed', 'failed', 'cancelled'):
                return payload
            await asyncio.sleep(0.005)
        self.fail('job did not finish')

    async def test_models_report_capabilities_and_multimodal_state(self):
        models = {item['id']: item for item in (await self.client.get('/models')).json()['models']}
        self.assertEqual(models['vision-model']['capabilities'], {'images': True, 'files': False})
        self.assertEqual(models['file-model']['capabilities'], {'images': True, 'files': True})
        self.assertEqual(models['doc-model']['capabilities'], {'images': False, 'files': True})
        self.assertEqual(models['text-model']['capabilities'], {'images': False, 'files': False})
        self.assertEqual((await self.client.get('/multimodal')).json(), {
            'provider': 'deepseek-api', 'online': True, 'available': True,
            'kinds': ['image', 'file'], 'reason': ''})

    async def test_upload_validation_delete_and_limits(self):
        image = await self.upload('photo.png', PNG)
        self.assertEqual({k: image[k] for k in ('name', 'kind', 'size', 'mediaType')},
                         {'name': 'photo.png', 'kind': 'image', 'size': len(PNG), 'mediaType': 'image/png'})
        pdf = await self.upload('..\\..\\scan.pdf', PDF)
        self.assertEqual((pdf['name'], pdf['kind'], pdf['mediaType']),
                         ('scan.pdf', 'file', 'application/pdf'))
        docx = await self.upload('essay.docx', docx_bytes())
        self.assertEqual((docx['kind'], docx['mediaType']),
                         ('file', 'application/vnd.openxmlformats-officedocument.wordprocessingml.document'))
        text = await self.upload('note.md', '第一行'.encode())
        self.assertEqual((text['kind'], text['mediaType']), ('file', 'text/plain'))

        # Bad envelopes and unsupported payloads.
        cases = [
            ({'name': 'a.png'}, 400, '请检查附件名称和内容。'),
            ({'name': 1, 'data': 'x'}, 400, '请检查附件名称和内容。'),
            ({'name': 'a.png', 'data': '***'}, 400, '附件内容无效。'),
            ({'name': 'a.png', 'data': base64.b64encode(b'MZ1234').decode()}, 400, '不支持该文件类型。'),
            ({'name': 'big.png', 'data': base64.b64encode(PNG + b'\0' * MAX_FILE_BYTES).decode()}, 413,
             '附件过大，单个附件不能超过 8 MB。'),
        ]
        for payload, status, message in cases:
            with self.subTest(message=message):
                response = await self.client.post('/attachments', json=payload)
                self.assertEqual((response.status_code, response.json()['detail']), (status, message))
        raw = await self.client.post('/attachments', content=b'{bad')
        self.assertEqual((raw.status_code, raw.json()['detail']), (400, '请检查附件名称和内容。'))

        # Body cap is checked from Content-Length before reading; chunked bodies are rejected.
        too_big = await self.client.post('/attachments', content=b'x' * (ATTACHMENT_BODY_LIMIT + 1))
        self.assertEqual((too_big.status_code, too_big.json()['detail']), (413, '请求大小无效。'))
        chunked = await self.client.post('/attachments', headers={'Transfer-Encoding': 'chunked'},
                                         content=b'{}')
        self.assertEqual((chunked.status_code, chunked.json()['detail']), (413, '请求大小无效。'))

        # Pending quota per account.
        for index in range(MAX_PENDING_PER_USER - 4):
            await self.upload(f'f{index}.txt', b'hi')
        full = await self.client.post('/attachments', json={
            'name': 'overflow.txt', 'data': base64.b64encode(b'hi').decode()})
        self.assertEqual((full.status_code, full.json()['detail']),
                         (409, '待发送附件过多，请先发送或移除部分附件。'))
        self.assertEqual((await self.client.delete('/attachments/' + image['id'])).json(), {'removed': True})
        self.assertEqual((await self.client.delete('/attachments/' + image['id'])).json(), {'removed': False})
        again = await self.upload('again.png', PNG)
        self.assertNotEqual(again['id'], image['id'])

        anonymous = httpx.AsyncClient(base_url='http://test', transport=self.transport, headers=SESSION)
        self.addAsyncCleanup(anonymous.aclose)
        self.assertEqual((await anonymous.post('/attachments', json={})).status_code, 401)
        bad_origin = await self.client.post('/attachments', headers={'Origin': 'http://evil'}, json={})
        self.assertEqual(bad_origin.status_code, 403)

    async def test_image_blocks_capability_gate_and_single_use(self):
        image = await self.upload('photo.png', PNG)
        denied = await self.submit('text-model', [image['id']])
        self.assertEqual((denied.status_code, denied.json()['detail']), (422, '当前模型不支持图片输入。'))
        self.assertEqual(self.chat_requests, [])
        # A capability rejection does not consume the pending attachment.
        accepted = await self.submit('vision-model', [image['id']], mode='tutor',
                                     history=[{'role': 'user', 'content': '上一轮'},
                                              {'role': 'assistant', 'content': '回答'}])
        self.assertEqual(accepted.status_code, 202, accepted.text)
        result = await self.wait_completed(accepted.json()['id'])
        self.assertEqual((result['state'], result['answer']), ('completed', '已收到附件。'))
        body = self.chat_requests[-1]
        self.assertEqual(body['messages'][1:], [
            {'role': 'user', 'content': '上一轮'},
            {'role': 'assistant', 'content': '回答'},
            {'role': 'user', 'content': [
                {'type': 'text', 'text': '请看看这个附件。'},
                {'type': 'image_url', 'image_url': {
                    'url': 'data:image/png;base64,' + base64.b64encode(PNG).decode()}}]}])
        self.assertEqual(self.file_requests, [])
        # Consumed once: replay is rejected and no second provider call happens.
        replay = await self.submit('vision-model', [image['id']])
        self.assertEqual((replay.status_code, replay.json()['detail']), (409, '附件已失效，请重新上传。'))
        self.assertEqual(len(self.chat_requests), 1)
        unknown = await self.submit('vision-model', ['A' * 24])
        self.assertEqual((unknown.status_code, unknown.json()['detail']), (409, '附件已失效，请重新上传。'))
        duplicate = await self.submit('vision-model', [image['id'], image['id']])
        self.assertEqual((duplicate.status_code, duplicate.json()['detail']), (422, '附件列表无效，请重新选择。'))
        # Without attachments the user message stays a plain string.
        plain = await self.submit('vision-model')
        self.assertEqual(plain.status_code, 202)
        self.assertEqual((await self.wait_completed(plain.json()['id']))['state'], 'completed')
        self.assertEqual(self.chat_requests[-1]['messages'][-1], {'role': 'user', 'content': '请看看这个附件。'})
        self.assertEqual(self.chat_requests[-1]['messages'][0]['role'], 'system')

    async def test_duplicate_ids_and_workflow_rejection_keep_attachment(self):
        image = await self.upload('photo.png', PNG)
        duplicate = await self.submit('vision-model', [image['id'], image['id']])
        self.assertEqual((duplicate.status_code, duplicate.json()['detail']), (422, '附件列表无效，请重新选择。'))
        blocked = await self.client.post('/jobs', json={
            'mode': 'lesson', 'prompt': '设计一节课。', 'model': 'vision-model', 'effort': 'none',
            'workflow': True, 'attachments': [{'id': image['id']}]})
        self.assertEqual((blocked.status_code, blocked.json()['detail']),
                         (422, '使用附件时暂不支持子代理委派，请关闭子代理。'))
        accepted = await self.submit('vision-model', [image['id']])
        self.assertEqual(accepted.status_code, 202)
        self.assertEqual((await self.wait_completed(accepted.json()['id']))['state'], 'completed')

    async def test_file_upload_to_files_api_and_reference(self):
        pdf = await self.upload('scan.pdf', PDF)
        denied = await self.submit('vision-model', [pdf['id']])
        self.assertEqual((denied.status_code, denied.json()['detail']), (422, '当前模型不支持文件上传。'))
        self.assertEqual(self.file_requests, [])
        accepted = await self.submit('file-model', [pdf['id']])
        self.assertEqual(accepted.status_code, 202, accepted.text)
        result = await self.wait_completed(accepted.json()['id'])
        self.assertEqual(result['state'], 'completed')
        self.assertEqual(self.events, ['files', 'chat'])
        upload = self.file_requests[0]
        self.assertEqual(upload.headers['Authorization'], 'Bearer ' + KEY.decode())
        self.assertTrue(upload.headers['content-type'].startswith('multipart/form-data; boundary='))
        multipart = upload.content.decode('latin1')
        purpose_at = multipart.find('name="purpose"')
        file_at = multipart.find('name="file"')
        self.assertTrue(0 <= purpose_at < file_at)
        self.assertIn('text_recognition', multipart[purpose_at:file_at])
        self.assertIn('filename="scan.pdf"', multipart[file_at:])
        self.assertEqual(self.chat_requests[-1]['messages'][-1], {
            'role': 'user', 'content': [
                {'type': 'text', 'text': '请看看这个附件。'},
                {'type': 'file', 'file_id': 'file-api-test123'}]})

        # Text files use purpose=user_data; document-modality models accept them too.
        text = await self.upload('note.txt', b'hello')
        text_job = await self.submit('doc-model', [text['id']])
        self.assertEqual(text_job.status_code, 202)
        self.assertEqual((await self.wait_completed(text_job.json()['id']))['state'], 'completed')
        self.assertEqual(self.events[-2:], ['files', 'chat'])
        upload = self.file_requests[-1]
        self.assertIn('user_data', upload.content.decode('latin1'))

    async def test_files_api_failure_maps_safe_errors(self):
        for status, message in ((400, '附件无法解析或格式不受支持。'), (408, '附件上传超时，请重试。'),
                                (413, '附件超过 API 大小限制。'), (429, '附件上传任务过多，请稍后再试。'),
                                (500, '附件解析结果不完整，请重试。'), (503, '附件服务暂时繁忙，请稍后重试。'),
                                (504, '附件解析超时，请重试。')):
            with self.subTest(status=status):
                self.file_status = status
                pdf = await self.upload(f'fail{status}.pdf', PDF)
                response = await self.submit('file-model', [pdf['id']])
                self.assertEqual(response.status_code, 202)
                result = await self.wait_completed(response.json()['id'])
                self.assertEqual((result['state'], result['error']), ('failed', message))
        self.assertEqual(self.chat_requests, [])
        self.file_status = 200

    async def test_owner_isolation_and_logout_clears_pending(self):
        image = await self.upload('photo.png', PNG)
        student = httpx.AsyncClient(base_url='http://test', transport=self.transport, headers=SESSION)
        self.addAsyncCleanup(student.aclose)
        await self.sign_in(student, 'student')
        stolen = await student.post('/jobs', json={
            'mode': 'tutor', 'prompt': '偷用附件', 'model': 'vision-model', 'effort': 'none',
            'attachments': [{'id': image['id']}]})
        self.assertEqual((stolen.status_code, stolen.json()['detail']), (409, '附件已失效，请重新上传。'))
        self.assertEqual((await student.delete('/attachments/' + image['id'])).json(), {'removed': False})
        ok = await self.submit('vision-model', [image['id']])
        self.assertEqual(ok.status_code, 202)
        await self.wait_completed(ok.json()['id'])
        pending = await self.upload('later.png', PNG)
        self.assertEqual((await self.client.delete('/auth/logout')).status_code, 200)
        self.assertEqual((await self.submit('vision-model', [pending['id']])).status_code, 401)
        await self.sign_in(self.client, 'teacher')
        stale = await self.submit('vision-model', [pending['id']])
        self.assertEqual((stale.status_code, stale.json()['detail']), (409, '附件已失效，请重新上传。'))

    async def test_offline_mode_reports_stub_and_rejects_multimodal(self):
        offline = httpx.AsyncClient(base_url='http://test', transport=self.transport, headers=SESSION)
        self.addAsyncCleanup(offline.aclose)
        await self.sign_in(offline, 'student')
        # Obtain an explicit offline lease with replace so the online session is replaced.
        envelope = dpapi('student'.encode('utf-16-le'), decrypt=False)
        enable = await offline.post('/auth/login?username=student&mode=enable&replace=true', content=envelope)
        self.assertEqual(enable.status_code, 200)
        offline.headers['X-FinEdu-Auth'] = enable.json()['token']
        lease = await offline.post('/auth/login?username=student&mode=offline&replace=true', content=envelope)
        self.assertEqual(lease.status_code, 200)
        self.assertTrue(lease.json()['offline'])
        offline.headers['X-FinEdu-Auth'] = lease.json()['token']
        state = await offline.get('/multimodal')
        self.assertEqual(state.status_code, 200)
        self.assertEqual(state.json(), {
            'provider': 'offline', 'online': False, 'available': False, 'kinds': [],
            'reason': OFFLINE_MULTIMODAL})
        payload = {'name': 'photo.png', 'data': base64.b64encode(PNG).decode()}
        rejected = await offline.post('/attachments', json=payload)
        self.assertEqual((rejected.status_code, rejected.json()['detail']), (403, OFFLINE_MULTIMODAL))
        self.assertEqual((await offline.post('/attachments', content=b'bad')).status_code, 403)
        self.assertEqual((await offline.delete('/attachments/' + 'A' * 24)).status_code, 403)
        self.assertEqual((await offline.post('/jobs', json={
            'mode': 'tutor', 'prompt': '离线图片', 'model': 'vision-model', 'effort': 'none',
            'attachments': [{'id': 'A' * 24}]})).status_code, 403)
        self.assertEqual((await offline.get('/models')).status_code, 403)
        # Back online, multimodal works again.
        relogin = await offline.post('/auth/login?username=student&mode=local&replace=true', content=envelope)
        self.assertEqual(relogin.status_code, 200)
        offline.headers['X-FinEdu-Auth'] = relogin.json()['token']
        restored_state = await offline.get('/multimodal')
        self.assertEqual(restored_state.status_code, 200)
        self.assertEqual(restored_state.json()['provider'], 'deepseek-api')
        restored = await self.upload('photo.png', PNG, client=offline)
        self.assertEqual(restored['kind'], 'image')


if __name__ == '__main__':
    unittest.main()
