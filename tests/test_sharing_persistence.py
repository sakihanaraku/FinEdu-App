"""Sharing persistence v1.1: durable resources, restart rules, storage failures and cleanup.

Every test uses its own temporary directory; the sharing root is always derived from the
AccountStore path (``<account dir>/sharing``), so the real LOCALAPPDATA is never touched.
"""
import asyncio
import contextlib
import hashlib
import json
import os
import shutil
import stat
import tempfile
import time
import unittest
from contextlib import suppress
from datetime import datetime
from pathlib import Path
from unittest import mock

import httpx

from backend import sharing as sharing_module
from backend.accounts import AccountStore
from backend.api import create_app
from backend.vault import dpapi

SHARE = '/sharing/v1'
PART_SIZE = 192_000
# Literal contract strings: an implementation with the wrong text must fail these tests.
MSG_LOGIN = '请先登录。'
MSG_FORBIDDEN = '当前账户没有执行此操作的权限。'
MSG_NOT_FOUND = '资源不存在或已撤回。'
MSG_INVALID = '请检查资源信息或文件格式。'
MSG_UPLOAD_INCOMPLETE = '上传尚未完成，请重新开始。'
MSG_HASH = '文件校验未通过，请重新上传。'
MSG_STORAGE = '共享文件暂时不可用，请稍后重试。'
RESOURCE_META_KEYS = frozenset({
    'v', 'id', 'space', 'owner', 'role', 'kind', 'title', 'description',
    'fileName', 'size', 'sha256', 'createdNs', 'createdAt',
})


class EmptyVault:
    def load(self, entropy):
        return None

    def replace(self, key, entropy):
        pass


def secret(text: str) -> bytes:
    return dpapi(text.encode('utf-16-le'), decrypt=False)


def make_dir_link(link: Path, target: Path) -> bool:
    """Create a directory symlink (POSIX) or junction (Windows); False if unsupported here."""
    try:
        if os.name == 'nt':
            import _winapi
            _winapi.CreateJunction(str(target), str(link))
        else:
            os.symlink(target, link, target_is_directory=True)
    except (OSError, ImportError, AttributeError):
        return False
    return True


def remove_dir_link(link: Path) -> None:
    """Remove a directory symlink or junction without touching its target."""
    try:
        os.unlink(link)
    except OSError:
        os.rmdir(link)


def planted_stem(tag: str) -> str:
    """A valid resource id derived from a short tag, for hand-planted metadata pairs."""
    return 'res_' + tag.ljust(24, 'x')[:24]


def write_planted_pair(directory: Path, tag: str, content: bytes, title: str, *,
                       created_ns: int | None = None, owner: str = 'teacher',
                       file_name: str = 'planted.md', kind: str = 'document',
                       sha256: str | None = None, size: int | None = None):
    """Write a contract-shaped metadata pair directly, as an earlier process would have left it."""
    resource_id = planted_stem(tag)
    if created_ns is None:
        created_ns = time.time_ns()
    meta = {
        'v': 1, 'id': resource_id, 'space': 'local', 'owner': owner, 'role': owner,
        'kind': kind, 'title': title, 'description': '',
        'fileName': file_name,
        'size': len(content) if size is None else size,
        'sha256': hashlib.sha256(content).hexdigest() if sha256 is None else sha256,
        'createdNs': created_ns,
        'createdAt': sharing_module._format_time(created_ns),
    }
    (directory / f'{resource_id}.json').write_text(
        json.dumps(meta, ensure_ascii=False), encoding='utf-8')
    (directory / f'{resource_id}.bin').write_bytes(content)
    return resource_id, meta


def tree_snapshot(root: Path) -> dict[str, object]:
    """Every entry below root with its bytes; proves nothing outside the data root changed."""
    snapshot: dict[str, object] = {}
    for current, dirs, files in os.walk(root, followlinks=False):
        current_path = Path(current)
        for name in dirs:
            snapshot[(current_path / name).relative_to(root).as_posix()] = '<dir>'
        for name in files:
            path = current_path / name
            snapshot[path.relative_to(root).as_posix()] = path.read_bytes()
    return snapshot


def make_tree_writable(root) -> None:
    """Clear read-only attributes left by a test so TemporaryDirectory cleanup succeeds."""
    for current, dirs, files in os.walk(root, topdown=False):
        for name in files:
            with suppress(OSError):
                os.chmod(os.path.join(current, name), stat.S_IWRITE | stat.S_IREAD)
        for name in dirs:
            with suppress(OSError):
                os.chmod(os.path.join(current, name),
                         stat.S_IWRITE | stat.S_IREAD | stat.S_IEXEC)
    with suppress(OSError):
        os.chmod(root, stat.S_IWRITE | stat.S_IREAD | stat.S_IEXEC)


class AppProcess:
    """One backend process: a FastAPI app on a fresh lifespan plus its loopback client."""

    def __init__(self, path: Path, session: str):
        self.path = path
        self.session = session
        self.api = None
        self.client = None
        self.tokens: dict[str, str] = {}
        self._stack = None

    async def start(self):
        self.api = create_app(self.session, EmptyVault(), httpx.MockTransport(None),
                              AccountStore(self.path))
        stack = contextlib.AsyncExitStack()
        try:
            await stack.enter_async_context(self.api.router.lifespan_context(self.api))
            self.client = await stack.enter_async_context(httpx.AsyncClient(
                base_url='http://test', transport=httpx.ASGITransport(app=self.api),
                headers={'X-FinEdu-Session': self.session}))
        except BaseException:
            await stack.aclose()
            raise
        self._stack = stack
        return self

    async def stop(self):
        stack, self._stack = self._stack, None
        self.client = None
        if stack is not None:
            await stack.aclose()


class SharingPersistenceTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.folder = tempfile.TemporaryDirectory()
        self.addCleanup(self.folder.cleanup)
        self.addCleanup(make_tree_writable, self.folder.name)
        self.base = Path(self.folder.name)
        self.path = self.base / 'account.json'
        self.root = self.base / 'sharing'
        self._session_counter = 0
        self._secrets: set[str] = set()
        self.instances: list[AppProcess] = []
        self.inst: AppProcess | None = None
        self.inst = await self.open_app()

    async def asyncTearDown(self):
        for inst in reversed(self.instances):
            await inst.stop()
        self.instances.clear()
        self.inst = None

    # -- process lifecycle -----------------------------------------------------

    async def open_app(self, path=None):
        self._session_counter += 1
        session = f'test-session-{self._session_counter}'
        self._secrets.add(session)
        inst = AppProcess(self.path if path is None else Path(path), session)
        await inst.start()
        self.instances.append(inst)
        self.inst = inst
        return inst

    async def stop(self, inst):
        await inst.stop()
        if inst in self.instances:
            self.instances.remove(inst)
        if self.inst is inst:
            self.inst = None

    async def restart(self, before_start=None):
        """Exit the lifespan, optionally plant files, then start a new process on the same path."""
        old = self.inst
        await old.stop()
        self.instances.remove(old)
        self.inst = None
        if before_start is not None:
            before_start()
        return await self.open_app()

    # -- API helpers -----------------------------------------------------------

    async def login(self, inst, username='teacher'):
        r = await inst.client.post(f'/auth/login?username={username}', content=secret(username))
        self.assertEqual(r.status_code, 200, r.text)
        token = r.json()['token']
        inst.tokens[username] = token
        self._secrets.add(token)
        inst.client.headers['X-FinEdu-Auth'] = token
        return token

    def use(self, inst, username):
        inst.client.headers['X-FinEdu-Auth'] = inst.tokens[username]

    async def create_ticket(self, inst, content, file_name='note.md', kind='document',
                            title='Notes', description='', sha=None, size=None):
        meta = {
            'kind': kind, 'title': title, 'description': description,
            'fileName': file_name, 'size': len(content) if size is None else size,
            'sha256': hashlib.sha256(content).hexdigest() if sha is None else sha,
        }
        return await inst.client.post(f'{SHARE}/uploads', json=meta)

    async def put_part(self, inst, upload_id, index, chunk):
        return await inst.client.post(
            f'{SHARE}/uploads/{upload_id}/parts/{index}', content=chunk,
            headers={'Content-Type': 'application/octet-stream'})

    async def complete(self, inst, upload_id):
        return await inst.client.post(f'{SHARE}/uploads/{upload_id}/complete', content=b'')

    async def publish(self, inst, content=b'# Notes\n', file_name='note.md', kind='document',
                      title='Notes', description=''):
        created = await self.create_ticket(inst, content, file_name, kind, title, description)
        self.assertEqual(created.status_code, 201, created.text)
        upload_id = created.json()['uploadId']
        for index, offset in enumerate(range(0, len(content), PART_SIZE)):
            part = await self.put_part(inst, upload_id, index, content[offset:offset + PART_SIZE])
            self.assertEqual(part.status_code, 204, part.text)
        done = await self.complete(inst, upload_id)
        self.assertEqual(done.status_code, 204, done.text)
        listing = await self.items(inst)
        item = listing[0]
        self.assertEqual(item['title'], title)
        self.assertEqual(item['size'], len(content))
        return item

    async def items(self, inst, **params):
        r = await inst.client.get(f'{SHARE}/resources', params=params)
        self.assertEqual(r.status_code, 200, r.text)
        return r.json()['items']

    def tmp_files(self):
        """Every file (or symlink) below root/tmp, relative to the sharing root."""
        tmp = self.root / 'tmp'
        if not tmp.is_dir():
            return []
        return sorted(p.relative_to(self.root).as_posix()
                      for p in tmp.rglob('*') if p.is_file() or p.is_symlink())

    def resource_names(self):
        resources = self.root / 'resources'
        return {p.name for p in resources.iterdir()}

    async def assert_sharing_unavailable(self, inst):
        """All six sharing routes refuse well-formed requests with the fixed 503 message."""
        meta = {'kind': 'document', 'title': 'Blocked', 'description': '',
                'fileName': 'blocked.md', 'size': 3,
                'sha256': hashlib.sha256(b'abc').hexdigest()}
        zero_resource = 'res_' + '0' * 24
        zero_upload = 'up_' + '0' * 24
        calls = [
            ('GET', f'{SHARE}/resources', None, None),
            ('POST', f'{SHARE}/uploads', json.dumps(meta).encode('utf-8'),
             {'Content-Type': 'application/json'}),
            ('POST', f'{SHARE}/uploads/{zero_upload}/parts/0', b'abc',
             {'Content-Type': 'application/octet-stream'}),
            ('POST', f'{SHARE}/uploads/{zero_upload}/complete', b'', None),
            ('GET', f'{SHARE}/resources/{zero_resource}/content', None, None),
            ('DELETE', f'{SHARE}/resources/{zero_resource}', None, None),
        ]
        for method, url, body, headers in calls:
            r = await inst.client.request(method, url, content=body, headers=headers)
            self.assertEqual(r.status_code, 503, (method, url))
            self.assertEqual(r.json()['detail'], MSG_STORAGE, (method, url))

    # -- 1. resources survive a restart ----------------------------------------

    async def test_resources_survive_restart_with_identity_order_and_download(self):
        inst = self.inst
        await self.login(inst, 'teacher')
        t1_content = b'# Teacher Notes\nalpha\n'
        t1 = await self.publish(inst, t1_content, 'notes.md', 'document', 'Teacher Notes', 'alpha')
        # 192001 bytes span two parts; the assembled blob must survive the restart intact.
        big = b'#' + b'a' * 192_000
        t2 = await self.publish(inst, big, 'skill.md', 'skill', 'Big Skill', 'beta')
        self.assertEqual(t2['size'], 192_001)
        await self.login(inst, 'student')
        s1_content = b'# Student Doc\ngamma\n'
        s1 = await self.publish(inst, s1_content, 'doc.txt', 'document', 'Student Doc', 'gamma')
        self.use(inst, 'teacher')
        before = await self.items(inst)
        self.assertEqual([i['id'] for i in before], [s1['id'], t2['id'], t1['id']])
        # The sharing root sits next to the account file, not in LOCALAPPDATA.
        resources = self.root / 'resources'
        self.assertEqual(resources.parent, self.path.parent / 'sharing')
        self.assertTrue((resources / f'{t1["id"]}.bin').is_file())
        self.assertTrue((resources / f'{t1["id"]}.json').is_file())

        old_session = inst.session
        old_teacher_token = inst.tokens['teacher']
        inst = await self.restart()
        # A previous process's app session and account token are dead after the restart.
        r = await inst.client.get(f'{SHARE}/resources',
                                  headers={'X-FinEdu-Session': old_session,
                                           'X-FinEdu-Auth': old_teacher_token})
        self.assertEqual(r.status_code, 403)
        r = await inst.client.get(f'{SHARE}/resources', headers={'X-FinEdu-Auth': old_teacher_token})
        self.assertEqual(r.status_code, 401)
        self.assertEqual(r.json()['detail'], MSG_LOGIN)

        await self.login(inst, 'teacher')
        teacher_items = await self.items(inst)
        self.assertEqual([i['id'] for i in teacher_items], [s1['id'], t2['id'], t1['id']])
        self.assertEqual([i['createdAt'] for i in teacher_items],
                         [i['createdAt'] for i in before])
        expected = {
            s1['id']: {'author': 'student', 'role': 'student', 'mine': False},
            t2['id']: {'author': 'teacher', 'role': 'teacher', 'mine': True},
            t1['id']: {'author': 'teacher', 'role': 'teacher', 'mine': True},
        }
        for item in teacher_items:
            self.assertEqual({key: item[key] for key in ('author', 'role', 'mine')},
                             expected[item['id']], item['title'])
        # Filters still behave the same over the restarted dataset.
        self.assertEqual([i['id'] for i in await self.items(inst, mine='true')],
                         [t2['id'], t1['id']])
        self.assertEqual([i['id'] for i in await self.items(inst, kind='skill')], [t2['id']])
        self.assertEqual([i['id'] for i in await self.items(inst, kind='document')],
                         [s1['id'], t1['id']])
        self.assertEqual([i['id'] for i in await self.items(inst, q='teacher')],
                         [t2['id'], t1['id']])
        self.assertEqual([i['id'] for i in await self.items(inst, q='ALPHA')], [t1['id']])
        # Downloads are byte exact with matching Content-Length and sha256.
        for item, content in ((s1, s1_content), (t2, big), (t1, t1_content)):
            r = await inst.client.get(f'{SHARE}/resources/{item["id"]}/content')
            self.assertEqual(r.status_code, 200, item['title'])
            self.assertEqual(r.headers['content-type'], 'application/octet-stream')
            self.assertEqual(int(r.headers['content-length']), len(content))
            self.assertEqual(r.content, content)
            self.assertEqual(hashlib.sha256(r.content).hexdigest(), item['sha256'])
            self.assertEqual(item['size'], len(content))
            self.assertEqual(item['sha256'], hashlib.sha256(content).hexdigest())

        await self.login(inst, 'student')
        student_items = await self.items(inst)
        self.assertEqual([i['id'] for i in student_items], [s1['id'], t2['id'], t1['id']])
        self.assertEqual([i['mine'] for i in student_items], [True, False, False])
        for item in student_items:
            pair = (item['author'], item['role'])
            self.assertEqual(pair, ('student', 'student') if item['id'] == s1['id']
                             else ('teacher', 'teacher'))
        self.assertEqual([i['id'] for i in await self.items(inst, mine='true')], [s1['id']])
        # Only the publisher may withdraw, before and after the restart.
        r = await inst.client.delete(f'{SHARE}/resources/{t1["id"]}')
        self.assertEqual(r.status_code, 403)
        self.assertEqual(r.json()['detail'], MSG_FORBIDDEN)
        self.use(inst, 'teacher')
        r = await inst.client.delete(f'{SHARE}/resources/{s1["id"]}')
        self.assertEqual(r.status_code, 403)
        self.assertEqual(r.json()['detail'], MSG_FORBIDDEN)
        self.assertEqual([i['id'] for i in await self.items(inst)],
                         [s1['id'], t2['id'], t1['id']])

    # -- 2. withdraw is atomic and persists -------------------------------------

    async def test_withdraw_atomicity_and_persistence_across_restart(self):
        inst = self.inst
        await self.login(inst, 'teacher')
        keep = await self.publish(inst, b'# Keep\n', 'keep.md', 'document', 'Keep')
        drop = await self.publish(inst, b'# Drop\n', 'drop.md', 'document', 'Drop')
        gone = await self.publish(inst, b'# Gone\n', 'gone.md', 'document', 'Gone')
        resources = self.root / 'resources'
        drop_meta = resources / f'{drop["id"]}.json'
        drop_blob = resources / f'{drop["id"]}.bin'
        self.assertTrue(drop_meta.is_file() and drop_blob.is_file())

        # Both the metadata unlink (Path.unlink) and the best-effort blob removal in
        # _remove_entry (os.unlink) go through the os module; fail them by file name.
        real_unlink = os.unlink

        def fail_unlink_for(match):
            def fake(path, *args, **kwargs):
                if match(Path(path)):
                    raise OSError('simulated unlink failure')
                return real_unlink(path, *args, **kwargs)
            return fake

        # Metadata unlink failure: 503 and the resource stays listed, downloadable and intact.
        with mock.patch.object(sharing_module.os, 'unlink',
                               fail_unlink_for(lambda p: p.name == drop_meta.name)):
            r = await inst.client.delete(f'{SHARE}/resources/{drop["id"]}')
        self.assertEqual(r.status_code, 503)
        self.assertEqual(r.json()['detail'], MSG_STORAGE)
        self.assertEqual([i['id'] for i in await self.items(inst)],
                         [gone['id'], drop['id'], keep['id']])
        self.assertTrue(drop_meta.is_file() and drop_blob.is_file())
        r = await inst.client.get(f'{SHARE}/resources/{drop["id"]}/content')
        self.assertEqual(r.status_code, 200)
        self.assertEqual(r.content, b'# Drop\n')

        # Blob unlink failure after the metadata commit: still 204, blob orphaned for startup.
        with mock.patch.object(sharing_module.os, 'unlink',
                               fail_unlink_for(lambda p: p.name == drop_blob.name)):
            r = await inst.client.delete(f'{SHARE}/resources/{drop["id"]}')
        self.assertEqual(r.status_code, 204)
        self.assertFalse(drop_meta.exists())
        self.assertTrue(drop_blob.is_file())
        self.assertEqual([i['id'] for i in await self.items(inst)], [gone['id'], keep['id']])
        r = await inst.client.get(f'{SHARE}/resources/{drop["id"]}/content')
        self.assertEqual(r.status_code, 404)
        self.assertEqual(r.json()['detail'], MSG_NOT_FOUND)

        # A clean withdraw removes both files immediately.
        r = await inst.client.delete(f'{SHARE}/resources/{gone["id"]}')
        self.assertEqual(r.status_code, 204)
        self.assertFalse((resources / f'{gone["id"]}.json').exists())
        self.assertFalse((resources / f'{gone["id"]}.bin').exists())
        self.assertEqual([i['id'] for i in await self.items(inst)], [keep['id']])
        self.assertEqual(self.resource_names(),
                         {drop_blob.name, f'{keep["id"]}.json', f'{keep["id"]}.bin'})

        # Restart: the orphaned blob is cleaned up and withdrawn resources stay withdrawn.
        inst = await self.restart()
        await self.login(inst, 'teacher')
        self.assertEqual([i['id'] for i in await self.items(inst)], [keep['id']])
        self.assertEqual(self.resource_names(), {f'{keep["id"]}.json', f'{keep["id"]}.bin'})
        for item in (drop, gone):
            r = await inst.client.get(f'{SHARE}/resources/{item["id"]}/content')
            self.assertEqual(r.status_code, 404, item['title'])
            self.assertEqual(r.json()['detail'], MSG_NOT_FOUND)
            r = await inst.client.delete(f'{SHARE}/resources/{item["id"]}')
            self.assertEqual(r.status_code, 404, item['title'])
            self.assertEqual(r.json()['detail'], MSG_NOT_FOUND)
        r = await inst.client.get(f'{SHARE}/resources/{keep["id"]}/content')
        self.assertEqual(r.status_code, 200)
        self.assertEqual(r.content, b'# Keep\n')

    # -- 3. ordering and cursors across a restart -------------------------------

    async def test_new_publish_sorts_first_and_cursor_pagination_after_restart(self):
        inst = self.inst
        await self.login(inst, 'teacher')
        a1 = await self.publish(inst, b'# A1\n', 'a1.md', 'document', 'Old One')
        a2 = await self.publish(inst, b'# A2\n', 'a2.md', 'document', 'Old Two')
        page = await inst.client.get(f'{SHARE}/resources', params={'limit': 1})
        self.assertEqual(page.status_code, 200)
        old_body = page.json()
        self.assertEqual([i['id'] for i in old_body['items']], [a2['id']])
        old_cursor = old_body['nextCursor']
        self.assertIsInstance(old_cursor, str)
        old_times = {a1['id']: a1['createdAt'], a2['id']: a2['createdAt']}

        inst = await self.restart()
        await self.login(inst, 'teacher')
        # A cursor signed by the previous process is rejected with the contract message.
        r = await inst.client.get(f'{SHARE}/resources', params={'limit': 2, 'cursor': old_cursor})
        self.assertEqual(r.status_code, 422)
        self.assertEqual(r.json()['detail'], MSG_INVALID)

        b = await self.publish(inst, b'# B\n', 'b.md', 'document', 'New One')
        listing = await self.items(inst)
        self.assertEqual([i['id'] for i in listing], [b['id'], a2['id'], a1['id']])
        self.assertGreater(datetime.fromisoformat(b['createdAt']),
                           datetime.fromisoformat(a2['createdAt']))
        # Existing createdAt values are preserved verbatim; the new resource sorts first.
        self.assertEqual({i['id']: i['createdAt'] for i in listing if i['id'] in old_times},
                         old_times)
        self.assertEqual(datetime.fromisoformat(listing[0]['createdAt']),
                         max(datetime.fromisoformat(i['createdAt']) for i in listing))

        # Fresh cursors paginate the restarted dataset, including the pre-restart records.
        page1 = await inst.client.get(f'{SHARE}/resources', params={'limit': 2})
        body1 = page1.json()
        self.assertEqual([i['id'] for i in body1['items']], [b['id'], a2['id']])
        cursor = body1['nextCursor']
        self.assertIsInstance(cursor, str)
        self.assertLessEqual(len(cursor), 512)
        self.assertNotIn(inst.tokens['teacher'], cursor)
        page2 = await inst.client.get(f'{SHARE}/resources',
                                      params={'limit': 2, 'cursor': cursor})
        body2 = page2.json()
        self.assertEqual([i['id'] for i in body2['items']], [a1['id']])
        self.assertIsNone(body2['nextCursor'])

        # User and filter binding of a fresh cursor still holds after the restart.
        await self.login(inst, 'student')
        r = await inst.client.get(f'{SHARE}/resources',
                                  params={'limit': 2, 'cursor': cursor})
        self.assertEqual(r.status_code, 422)
        self.assertEqual(r.json()['detail'], MSG_INVALID)
        self.use(inst, 'teacher')
        r = await inst.client.get(f'{SHARE}/resources',
                                  params={'limit': 2, 'cursor': cursor, 'kind': 'skill'})
        self.assertEqual(r.status_code, 422)
        self.assertEqual(r.json()['detail'], MSG_INVALID)

    # -- 4. pending uploads do not survive a restart ----------------------------

    async def test_pending_upload_is_not_resumable_after_restart(self):
        inst = self.inst
        await self.login(inst, 'teacher')
        content = b'#' + b'x' * 192_000  # 192001 bytes over two parts
        ticket = await self.create_ticket(inst, content, 'pending.md', 'document', 'Pending')
        self.assertEqual(ticket.status_code, 201)
        upload_id = ticket.json()['uploadId']
        self.assertEqual(
            (await self.put_part(inst, upload_id, 0, content[:PART_SIZE])).status_code, 204)
        self.assertEqual(self.tmp_files(), [f'tmp/{upload_id}/part-0'])
        # Stray files in the temp tree are removed with it at startup.
        (self.root / 'tmp' / 'stray.tmp').write_bytes(b'leftover')
        self.assertEqual(await self.items(inst), [])

        inst = await self.restart()
        await self.login(inst, 'teacher')
        # The old ticket is gone: parts and complete are 404 even for the same owner.
        r = await self.put_part(inst, upload_id, 1, content[PART_SIZE:])
        self.assertEqual(r.status_code, 404)
        self.assertEqual(r.json()['detail'], MSG_NOT_FOUND)
        r = await self.put_part(inst, upload_id, 0, content[:PART_SIZE])
        self.assertEqual(r.status_code, 404)
        r = await self.complete(inst, upload_id)
        self.assertEqual(r.status_code, 404)
        self.assertEqual(r.json()['detail'], MSG_NOT_FOUND)
        # No temp files and no partial resource survive the restart.
        self.assertEqual(self.tmp_files(), [])
        self.assertFalse((self.root / 'tmp' / upload_id).exists())
        self.assertEqual(await self.items(inst), [])
        self.assertEqual(self.resource_names(), set())

    # -- 5. startup scrubs corrupt, orphan and unknown entries ------------------

    async def test_startup_removes_corrupt_orphan_and_unknown_entries(self):
        inst = self.inst
        await self.login(inst, 'teacher')
        h1_content = b'# Healthy one\n'
        h2_content = b'# Healthy two\n'
        h1 = await self.publish(inst, h1_content, 'h1.md', 'document', 'Healthy One')
        h2 = await self.publish(inst, h2_content, 'h2.md', 'document', 'Healthy Two')
        resources = self.root / 'resources'
        self.assertEqual(self.resource_names(),
                         {f'{h1["id"]}.json', f'{h1["id"]}.bin',
                          f'{h2["id"]}.json', f'{h2["id"]}.bin'})
        meta_path = resources / f'{h1["id"]}.json'
        blob_path = resources / f'{h1["id"]}.bin'
        template = json.loads(meta_path.read_text(encoding='utf-8'))
        template_blob = blob_path.read_bytes()

        def stem(tag):
            return 'res_' + tag.ljust(24, 'x')

        def meta(tag, **changes):
            data = dict(template)
            data['id'] = stem(tag)
            data.update(changes)
            return data

        def write_meta(tag, payload):
            text = payload if isinstance(payload, str) else json.dumps(payload, ensure_ascii=False)
            (resources / f'{stem(tag)}.json').write_text(text, encoding='utf-8')

        def write_blob(tag, data):
            (resources / f'{stem(tag)}.bin').write_bytes(data)

        corrupted: list[str] = []

        # Hash mismatch: same length as declared, one byte flipped.
        write_meta('badhash', meta('badhash'))
        write_blob('badhash', bytes([template_blob[0] ^ 0xFF]) + template_blob[1:])
        corrupted.append(stem('badhash'))
        # Truncated blob: stored size no longer matches the declared size.
        write_meta('trunc', meta('trunc'))
        write_blob('trunc', template_blob[:len(template_blob) // 2])
        corrupted.append(stem('trunc'))
        # Invalid JSON metadata next to a blob.
        write_meta('badjson', '{"v":1,"id":')
        write_blob('badjson', template_blob)
        corrupted.append(stem('badjson'))
        # Missing required metadata key.
        missing = meta('missingkey')
        missing.pop('title')
        write_meta('missingkey', missing)
        write_blob('missingkey', template_blob)
        corrupted.append(stem('missingkey'))
        # Unexpected extra metadata key (a data payload must never be accepted).
        write_meta('extrakey', meta('extrakey', data='c2VjcmV0'))
        write_blob('extrakey', template_blob)
        corrupted.append(stem('extrakey'))
        # Wrong metadata version.
        write_meta('wrongver', meta('wrongver', v=2))
        write_blob('wrongver', template_blob)
        corrupted.append(stem('wrongver'))
        # owner/role must be the same teacher or student.
        write_meta('badrole', meta('badrole', owner='teacher', role='student'))
        write_blob('badrole', template_blob)
        corrupted.append(stem('badrole'))
        # Metadata id must equal the file stem.
        (resources / f'{stem("idmismatch")}.json').write_text(
            json.dumps(dict(template), ensure_ascii=False), encoding='utf-8')
        write_blob('idmismatch', template_blob)
        corrupted.append(stem('idmismatch'))
        # Stored title must already be stripped.
        write_meta('badtitle', meta('badtitle', title='  Spaced  '))
        write_blob('badtitle', template_blob)
        corrupted.append(stem('badtitle'))
        # Metadata without a blob.
        write_meta('metaonly', meta('metaonly'))
        corrupted.append(stem('metaonly'))
        # Blob without metadata.
        write_blob('blobonly', template_blob)
        corrupted.append(stem('blobonly'))
        # Unknown names, a leftover atomic-write temp file and a stray directory.
        (resources / 'notes.txt').write_text('not ours', encoding='utf-8')
        (resources / '.write-leftover.tmp').write_bytes(b'partial')
        (resources / 'stray-dir').mkdir()
        (resources / 'stray-dir' / 'part-0').write_bytes(b'junk')
        # Link entries are never trusted and never followed; the pointed-to data must survive.
        # Windows without SeCreateSymbolicLinkPrivilege cannot create file symlinks, so a
        # directory junction is planted there as the equivalent link entry.
        linked_targets: list[Path] = []
        outside_target = self.base / 'outside-target'
        outside_target.mkdir()
        (outside_target / 'keep.txt').write_text('must survive', encoding='utf-8')
        link_stem = stem('link')
        if make_dir_link(resources / f'{link_stem}.bin', outside_target):
            (resources / f'{link_stem}.json').write_text(
                json.dumps(meta('link'), ensure_ascii=False), encoding='utf-8')
            corrupted.append(link_stem)
            linked_targets.append(outside_target)
        # The temp tree itself is a link: startup must remove the link, not the outside data.
        outside_tmp = self.base / 'outside-tmp'
        outside_tmp.mkdir()
        (outside_tmp / 'keep.txt').write_text('must survive', encoding='utf-8')
        tmp_link = self.root / 'tmp'
        shutil.rmtree(tmp_link, ignore_errors=True)
        tmp_link_made = make_dir_link(tmp_link, outside_tmp)
        # Healthy manual records sharing one createdNs exercise the (createdNs, id) tiebreak.
        tie_content = b'# Tie\n'
        ties = []
        for tag in ('tiea', 'tieb'):
            tie_stem = stem(tag)
            tie_meta = meta(tag, title=f'Tie {tag[-1].upper()}', fileName='tie.md',
                            size=len(tie_content),
                            sha256=hashlib.sha256(tie_content).hexdigest())
            (resources / f'{tie_stem}.json').write_text(
                json.dumps(tie_meta, ensure_ascii=False), encoding='utf-8')
            (resources / f'{tie_stem}.bin').write_bytes(tie_content)
            ties.append(tie_stem)

        inst = await self.restart()
        await self.login(inst, 'teacher')
        tie_b, tie_a = stem('tieb'), stem('tiea')
        # h2 is newest; the tie group sorts by id descending; h1 shares the tie createdNs
        # and its random hex id sorts below the manual "res_tie..." ids.
        listing = await self.items(inst)
        self.assertEqual([i['id'] for i in listing],
                         [h2['id'], tie_b, tie_a, h1['id']])
        for item, content in ((h2, h2_content), (h1, h1_content)):
            r = await inst.client.get(f'{SHARE}/resources/{item["id"]}/content')
            self.assertEqual(r.status_code, 200, item['title'])
            self.assertEqual(r.content, content)
        # Every damaged, orphan, unknown and leftover entry was removed.
        expected = {f'{h1["id"]}.json', f'{h1["id"]}.bin',
                    f'{h2["id"]}.json', f'{h2["id"]}.bin',
                    f'{tie_a}.json', f'{tie_a}.bin', f'{tie_b}.json', f'{tie_b}.bin'}
        self.assertEqual(self.resource_names(), expected)
        for s in corrupted:
            self.assertFalse((resources / f'{s}.json').exists(), s)
            self.assertFalse((resources / f'{s}.bin').exists()
                             or (resources / f'{s}.bin').is_symlink(), s)
        self.assertFalse((resources / 'stray-dir').exists())
        self.assertFalse((resources / 'notes.txt').exists())
        self.assertFalse((resources / '.write-leftover.tmp').exists())
        # Link targets were never followed: their contents are intact and nothing was added.
        for target in linked_targets:
            self.assertEqual(sorted(p.name for p in target.iterdir()), ['keep.txt'])
            self.assertEqual((target / 'keep.txt').read_text(encoding='utf-8'), 'must survive')
        if tmp_link_made:
            self.assertFalse(tmp_link.exists() or tmp_link.is_symlink())
            self.assertEqual(sorted(p.name for p in outside_tmp.iterdir()), ['keep.txt'])
            self.assertEqual((outside_tmp / 'keep.txt').read_text(encoding='utf-8'),
                             'must survive')
        # The app keeps working normally after skipping the broken entries.
        after = await self.publish(inst, b'# After cleanup\n', 'after.md', 'document',
                                   'After Cleanup')
        self.assertEqual([i['id'] for i in await self.items(inst)],
                         [after['id'], h2['id'], tie_b, tie_a, h1['id']])
        self.assertTrue((resources / f'{after["id"]}.json').is_file())
        self.assertTrue((resources / f'{after["id"]}.bin').is_file())

    # -- 5b. transient I/O errors during the startup scan never delete healthy pairs ----

    async def test_transient_io_errors_preserve_healthy_resources_across_load(self):
        inst = self.inst
        await self.login(inst, 'teacher')
        victim_content = b'# Victim survives transient I/O errors\n'
        victim = await self.publish(inst, victim_content, 'victim.md', 'document', 'Victim')
        keep_content = b'# Control stays loaded\n'
        keep = await self.publish(inst, keep_content, 'keep.md', 'document', 'Keep')
        await self.stop(inst)

        resources = self.root / 'resources'
        victim_meta = resources / f'{victim["id"]}.json'
        victim_blob = resources / f'{victim["id"]}.bin'
        victim_meta_bytes = victim_meta.read_bytes()
        victim_blob_bytes = victim_blob.read_bytes()
        # A genuinely corrupt pair next to them must still be cleaned during the same scan.
        bad_id, _ = write_planted_pair(resources, 'badtransient', b'# Wrong bytes\n',
                                       'Bad Transient', sha256='0' * 64)

        real_read_bytes = Path.read_bytes
        real_stat = Path.stat

        def faulting_read_bytes(target):
            def fake(self_path, *args, **kwargs):
                if self_path == target:
                    raise PermissionError('simulated transient read failure')
                return real_read_bytes(self_path, *args, **kwargs)
            return fake

        def faulting_stat(target):
            def fake(self_path, *args, **kwargs):
                if self_path == target:
                    raise PermissionError('simulated transient stat failure')
                return real_stat(self_path, *args, **kwargs)
            return fake

        cases = (
            ('.bin read', victim_blob, 'read_bytes'),
            ('.bin stat', victim_blob, 'stat'),
            ('.json read', victim_meta, 'read_bytes'),
            ('.json stat', victim_meta, 'stat'),
        )
        for label, target, method in cases:
            with self.subTest(label=label):
                service = sharing_module.SharingService(self.root)
                if method == 'read_bytes':
                    patch = mock.patch.object(Path, 'read_bytes', faulting_read_bytes(target))
                else:
                    patch = mock.patch.object(Path, 'stat', faulting_stat(target))
                with patch:
                    service.load()
                # The single unreadable resource is skipped, yet the store stays usable.
                self.assertTrue(service.ready, label)
                self.assertEqual(set(service.resources), {keep['id']}, label)
                # Both sides of the healthy pair remain on disk for a later startup retry.
                self.assertTrue(victim_meta.is_file(), label)
                self.assertTrue(victim_blob.is_file(), label)
                self.assertEqual(victim_meta.read_bytes(), victim_meta_bytes, label)
                self.assertEqual(victim_blob.read_bytes(), victim_blob_bytes, label)
                # True corruption is still detected and cleaned in the same scan.
                self.assertFalse((resources / f'{bad_id}.json').exists(), label)
                self.assertFalse((resources / f'{bad_id}.bin').exists(), label)

        # Once the transient failures are gone, the next load recovers the skipped resource.
        service = sharing_module.SharingService(self.root)
        service.load()
        self.assertTrue(service.ready)
        self.assertEqual(set(service.resources), {victim['id'], keep['id']})
        self.assertEqual(service.read_resource(service.resources[victim['id']]), victim_content)
        self.assertEqual(service.read_resource(service.resources[keep['id']]), keep_content)

        # Through a fresh app the recovered resource is listed and downloads byte-exact.
        inst = await self.open_app()
        await self.login(inst, 'teacher')
        listing = await self.items(inst)
        self.assertEqual({item['id'] for item in listing}, {victim['id'], keep['id']})
        r = await inst.client.get(f'{SHARE}/resources/{victim["id"]}/content')
        self.assertEqual(r.status_code, 200)
        self.assertEqual(r.content, victim_content)

    async def test_scan_race_missing_file_does_not_delete_healthy_partner(self):
        inst = self.inst
        await self.login(inst, 'teacher')
        content = b'# Race victim\n'
        victim = await self.publish(inst, content, 'race.md', 'document', 'Race Victim')
        keep_content = b'# Race control\n'
        keep = await self.publish(inst, keep_content, 'racekeep.md', 'document', 'Race Keep')
        await self.stop(inst)

        resources = self.root / 'resources'
        victim_meta = resources / f'{victim["id"]}.json'
        victim_blob = resources / f'{victim["id"]}.bin'
        real_read_bytes = Path.read_bytes
        real_stat = Path.stat

        def raising(target, method, exc_type):
            real = real_read_bytes if method == 'read_bytes' else real_stat

            def fake(self_path, *args, **kwargs):
                if self_path == target:
                    raise exc_type('simulated scan race')
                return real(self_path, *args, **kwargs)
            return fake

        for label, target, method in (
                ('.json vanished before read', victim_meta, 'read_bytes'),
                ('.json vanished before stat', victim_meta, 'stat'),
                ('.bin vanished before read', victim_blob, 'read_bytes'),
                ('.bin vanished before stat', victim_blob, 'stat')):
            with self.subTest(label=label):
                service = sharing_module.SharingService(self.root)
                with mock.patch.object(Path, method, raising(target, method, FileNotFoundError)):
                    service.load()
                self.assertTrue(service.ready, label)
                self.assertEqual(set(service.resources), {keep['id']}, label)
                self.assertNotIn(victim['id'], service.resources, label)
                # The healthy partner is kept too; nothing is deleted on a scan race.
                self.assertTrue(victim_meta.is_file(), label)
                self.assertTrue(victim_blob.is_file(), label)

        service = sharing_module.SharingService(self.root)
        service.load()
        self.assertEqual(set(service.resources), {victim['id'], keep['id']})
        self.assertEqual(service.read_resource(service.resources[victim['id']]), content)
        self.assertEqual(service.read_resource(service.resources[keep['id']]), keep_content)

    # -- 6. runtime corruption self-heals on download ----------------------------

    async def test_runtime_corruption_self_heals_on_download(self):
        inst = self.inst
        await self.login(inst, 'teacher')
        resources = self.root / 'resources'
        same_content = b'# Same length\n'
        same = await self.publish(inst, same_content, 'same.md', 'document', 'Same Length')
        trunc_content = b'# Truncate me\n'
        trunc = await self.publish(inst, trunc_content, 'trunc.md', 'document', 'Truncate Me')
        missing_content = b'# Missing\n'
        missing = await self.publish(inst, missing_content, 'missing.md', 'document',
                                     'Missing Blob')
        keep_content = b'# Keep\n'
        keep = await self.publish(inst, keep_content, 'keep.md', 'document', 'Keep')

        # Corrupt stored bytes while the backend keeps running.
        same_blob = resources / f'{same["id"]}.bin'
        raw = bytearray(same_blob.read_bytes())
        raw[0] ^= 0xFF
        same_blob.write_bytes(bytes(raw))
        trunc_blob = resources / f'{trunc["id"]}.bin'
        trunc_blob.write_bytes(trunc_blob.read_bytes()[:4])
        (resources / f'{missing["id"]}.bin').unlink()

        # Damaged downloads return the fixed 503 message, never the damaged bytes.
        for item, damaged in ((same, bytes(raw)), (trunc, trunc_content),
                              (missing, missing_content)):
            r = await inst.client.get(f'{SHARE}/resources/{item["id"]}/content')
            self.assertEqual(r.status_code, 503, item['title'])
            self.assertEqual(r.json()['detail'], MSG_STORAGE)
            self.assertTrue(r.headers.get('content-type', '').startswith('application/json'))
            self.assertNotEqual(r.content, damaged)

        # Self-healing removed the damaged resources from memory and from disk.
        self.assertEqual([i['id'] for i in await self.items(inst)], [keep['id']])
        for item in (same, trunc, missing):
            self.assertFalse((resources / f'{item["id"]}.json').exists(), item['title'])
            self.assertFalse((resources / f'{item["id"]}.bin').exists(), item['title'])
        self.assertEqual(self.resource_names(),
                         {f'{keep["id"]}.json', f'{keep["id"]}.bin'})
        # The next request for a healed resource is a plain 404.
        for item in (same, trunc, missing):
            r = await inst.client.get(f'{SHARE}/resources/{item["id"]}/content')
            self.assertEqual(r.status_code, 404)
            self.assertEqual(r.json()['detail'], MSG_NOT_FOUND)
        r = await inst.client.get(f'{SHARE}/resources/{keep["id"]}/content')
        self.assertEqual(r.status_code, 200)
        self.assertEqual(r.content, keep_content)

    # -- 7. storage unavailable at startup ---------------------------------------

    async def test_storage_unavailable_blocks_sharing_but_not_the_app_and_recovers(self):
        inst = self.inst
        await self.login(inst, 'teacher')
        keep_content = b'# Kept across outage\n'
        keep = await self.publish(inst, keep_content, 'kept.md', 'document', 'Kept')
        await self.stop(inst)
        resources = self.root / 'resources'
        backup = self.base / 'resources-backup'
        shutil.move(str(resources), str(backup))
        resources.write_bytes(b'not a directory')  # blocks creating the resources directory

        inst = await self.open_app()
        # Login still works while the sharing store is not ready.
        await self.login(inst, 'teacher')
        r = await inst.client.get('/status')
        self.assertEqual(r.status_code, 200)
        self.assertIn('configured', r.json())
        # Identity is checked before readiness.
        r = await inst.client.get(f'{SHARE}/resources', headers={'X-FinEdu-Auth': ''})
        self.assertEqual(r.status_code, 401)
        self.assertEqual(r.json()['detail'], MSG_LOGIN)
        # All six sharing routes return the fixed 503 message with valid requests.
        await self.assert_sharing_unavailable(inst)
        self.assertTrue(resources.is_file())
        await self.stop(inst)

        # Once the blocking file is gone and the original tree is back, a restart recovers.
        resources.unlink()
        shutil.move(str(backup), str(resources))
        inst = await self.open_app()
        await self.login(inst, 'teacher')
        self.assertEqual([i['id'] for i in await self.items(inst)], [keep['id']])
        r = await inst.client.get(f'{SHARE}/resources/{keep["id"]}/content')
        self.assertEqual(r.status_code, 200)
        self.assertEqual(r.content, keep_content)
        after = await self.publish(inst, b'# After outage\n', 'after.md', 'document',
                                   'After Outage')
        self.assertEqual([i['id'] for i in await self.items(inst)],
                         [after['id'], keep['id']])

    # -- 8. runtime write failures are 503 and retryable -------------------------

    async def test_write_failures_return_503_and_retry_publishes_once(self):
        inst = self.inst
        await self.login(inst, 'teacher')
        base = await self.publish(inst, b'# Base\n', 'base.md', 'document', 'Base')
        resources = self.root / 'resources'
        base_files = {f'{base["id"]}.json', f'{base["id"]}.bin'}
        self.assertEqual(self.resource_names(), base_files)

        # -- complete: the blob write fails before anything is committed ------------
        content = b'# Retry after disk failure\n'
        ticket = await self.create_ticket(inst, content, 'retry.md', 'document', 'Retry')
        self.assertEqual(ticket.status_code, 201)
        upload_id = ticket.json()['uploadId']
        self.assertEqual((await self.put_part(inst, upload_id, 0, content)).status_code, 204)
        ticket_dir = self.root / 'tmp' / upload_id
        self.assertTrue((ticket_dir / 'part-0').is_file())

        with mock.patch.object(sharing_module, '_atomic_write',
                               side_effect=OSError('simulated disk failure')):
            r = await self.complete(inst, upload_id)
        self.assertEqual(r.status_code, 503)
        self.assertEqual(r.json()['detail'], MSG_STORAGE)
        self.assertEqual([i['id'] for i in await self.items(inst)], [base['id']])
        self.assertEqual(self.resource_names(), base_files)
        # The ticket stays open with its accepted parts so the same request can be retried.
        self.assertTrue((ticket_dir / 'part-0').is_file())

        # -- complete: the metadata commit fails after the blob was written ---------
        real_atomic_write = sharing_module._atomic_write

        def fail_metadata(path, data, **kwargs):
            if Path(path).suffix == '.json':
                raise OSError('simulated metadata failure')
            return real_atomic_write(path, data, **kwargs)

        with mock.patch.object(sharing_module, '_atomic_write', side_effect=fail_metadata):
            r = await self.complete(inst, upload_id)
        self.assertEqual(r.status_code, 503)
        self.assertEqual(r.json()['detail'], MSG_STORAGE)
        self.assertEqual([i['id'] for i in await self.items(inst)], [base['id']])
        # Nothing was listed and no metadata commit exists; a leftover blob is an orphan.
        self.assertEqual([p.name for p in resources.glob('*.json')], [f'{base["id"]}.json'])
        self.assertTrue((ticket_dir / 'part-0').is_file())

        # After the failure clears, retrying the same ticket publishes exactly one resource.
        self.assertEqual((await self.complete(inst, upload_id)).status_code, 204)
        listing = await self.items(inst)
        self.assertEqual(len(listing), 2)
        retry = listing[0]
        self.assertEqual(listing[1]['id'], base['id'])
        self.assertEqual(retry['title'], 'Retry')
        self.assertEqual(retry['size'], len(content))
        r = await inst.client.get(f'{SHARE}/resources/{retry["id"]}/content')
        self.assertEqual(r.status_code, 200)
        self.assertEqual(r.content, content)
        # A duplicate complete is still idempotent and adds no second resource.
        self.assertEqual((await self.complete(inst, upload_id)).status_code, 204)
        self.assertEqual([i['id'] for i in await self.items(inst)],
                         [retry['id'], base['id']])
        self.assertEqual(self.tmp_files(), [])

        # Restart: exactly one copy of each resource exists and orphans are scrubbed.
        inst = await self.restart()
        await self.login(inst, 'teacher')
        self.assertEqual([i['id'] for i in await self.items(inst)],
                         [retry['id'], base['id']])
        self.assertEqual(self.resource_names(),
                         base_files | {f'{retry["id"]}.json', f'{retry["id"]}.bin'})
        self.assertEqual(self.tmp_files(), [])

        # -- part write failure: 503, ticket unchanged, retrying the same part works -
        part_content = b'# Part write failure\n'
        part_ticket = await self.create_ticket(inst, part_content, 'partfail.md', 'document',
                                               'Part Failure')
        self.assertEqual(part_ticket.status_code, 201)
        part_upload = part_ticket.json()['uploadId']
        part_dir = self.root / 'tmp' / part_upload
        with mock.patch.object(sharing_module, '_atomic_write',
                               side_effect=OSError('simulated part failure')):
            r = await self.put_part(inst, part_upload, 0, part_content)
        self.assertEqual(r.status_code, 503)
        self.assertEqual(r.json()['detail'], MSG_STORAGE)
        self.assertFalse((part_dir / 'part-0').exists())
        # The ticket was not advanced: complete reports an incomplete upload.
        r = await self.complete(inst, part_upload)
        self.assertEqual(r.status_code, 409)
        self.assertEqual(r.json()['detail'], MSG_UPLOAD_INCOMPLETE)
        self.assertEqual([i['id'] for i in await self.items(inst)],
                         [retry['id'], base['id']])
        self.assertEqual((await self.put_part(inst, part_upload, 0, part_content)).status_code,
                         204)
        self.assertEqual((await self.complete(inst, part_upload)).status_code, 204)
        part_item = (await self.items(inst))[0]
        self.assertEqual(part_item['title'], 'Part Failure')
        r = await inst.client.get(f'{SHARE}/resources/{part_item["id"]}/content')
        self.assertEqual(r.status_code, 200)
        self.assertEqual(r.content, part_content)

        # -- create_upload mkdir failure: 503, no ticket left behind ----------------
        tmp_dir = self.root / 'tmp'
        if tmp_dir.is_dir():
            shutil.rmtree(tmp_dir)
        tmp_dir.write_bytes(b'blocked')
        blocked_body = json.dumps({
            'kind': 'document', 'title': 'Mkdir Failure', 'description': '',
            'fileName': 'mkdir.md', 'size': 3,
            'sha256': hashlib.sha256(b'abc').hexdigest(),
        }).encode('utf-8')
        r = await inst.client.post(f'{SHARE}/uploads', content=blocked_body,
                                   headers={'Content-Type': 'application/json'})
        self.assertEqual(r.status_code, 503)
        self.assertEqual(r.json()['detail'], MSG_STORAGE)
        self.assertTrue(tmp_dir.is_file())
        self.assertEqual([i['id'] for i in await self.items(inst)],
                         [part_item['id'], retry['id'], base['id']])
        tmp_dir.unlink()

        # Once the temp tree is usable again a new ticket creates and publishes normally.
        recovered = await self.publish(inst, b'# After mkdir failure\n', 'mkdir.md', 'document',
                                       'Mkdir Recovered')
        self.assertEqual([i['id'] for i in await self.items(inst)],
                         [recovered['id'], part_item['id'], retry['id'], base['id']])
        self.assertEqual(self.tmp_files(), [])

    # -- 9. temp cleanup on logout and TTL expiry --------------------------------

    async def test_temp_cleanup_on_logout_and_ticket_expiry(self):
        inst = self.inst
        await self.login(inst, 'teacher')
        kept_content = b'# Survives logout\n'
        kept = await self.publish(inst, kept_content, 'kept.md', 'document', 'Survives Logout')
        content = b'# Logout cleanup\n'

        ticket = await self.create_ticket(inst, content, 'logout.md', 'document',
                                          'Logout Cleanup')
        self.assertEqual(ticket.status_code, 201)
        upload_id = ticket.json()['uploadId']
        self.assertEqual((await self.put_part(inst, upload_id, 0, content)).status_code, 204)
        ticket_dir = self.root / 'tmp' / upload_id
        self.assertTrue((ticket_dir / 'part-0').is_file())

        # Logout drops the session's pending ticket together with its temporary part.
        self.assertEqual((await inst.client.delete('/auth/logout')).status_code, 200)
        self.assertFalse(ticket_dir.exists())
        self.assertEqual(self.tmp_files(), [])
        await self.login(inst, 'teacher')
        # Published resources survive logout; only the pending upload is dropped.
        self.assertEqual([i['id'] for i in await self.items(inst)], [kept['id']])
        r = await inst.client.get(f'{SHARE}/resources/{kept["id"]}/content')
        self.assertEqual(r.status_code, 200)
        self.assertEqual(r.content, kept_content)
        self.assertEqual((await self.put_part(inst, upload_id, 0, content)).status_code, 404)
        self.assertEqual((await self.complete(inst, upload_id)).status_code, 404)

        # An expired ticket is purged with its temp files when cleanup runs.
        with mock.patch.object(sharing_module, 'TICKET_TTL', 0.4):
            expiring = await self.create_ticket(inst, content, 'ttl.md', 'document',
                                                'TTL Cleanup')
            self.assertEqual(expiring.status_code, 201)
            expiring_id = expiring.json()['uploadId']
            self.assertEqual(
                (await self.put_part(inst, expiring_id, 0, content)).status_code, 204)
            expiring_dir = self.root / 'tmp' / expiring_id
            self.assertTrue((expiring_dir / 'part-0').is_file())
            await asyncio.sleep(0.55)
            # A sharing request triggers ticket cleanup.
            r = await inst.client.get(f'{SHARE}/resources')
            self.assertEqual(r.status_code, 200)
            self.assertFalse(expiring_dir.exists())
            self.assertEqual((await self.put_part(inst, expiring_id, 0, content)).status_code,
                             404)
            r = await self.complete(inst, expiring_id)
            self.assertEqual(r.status_code, 404)
            self.assertEqual(r.json()['detail'], MSG_NOT_FOUND)
        self.assertEqual(self.tmp_files(), [])
        self.assertEqual([i['id'] for i in await self.items(inst)], [kept['id']])

    # -- 10. data roots are isolated / shared per account path --------------------

    async def test_data_roots_are_isolated_and_same_account_path_is_shared(self):
        path_a = self.base / 'isolate-a' / 'account.json'
        path_b = self.base / 'isolate-b' / 'account.json'
        root_a = path_a.parent / 'sharing'
        root_b = path_b.parent / 'sharing'

        a = await self.open_app(path=path_a)
        await self.login(a, 'teacher')
        item_a = await self.publish(a, b'# Root A\n', 'a.md', 'document', 'Root A')
        await self.stop(a)
        self.assertEqual({p.name for p in (root_a / 'resources').iterdir()},
                         {f'{item_a["id"]}.json', f'{item_a["id"]}.bin'})

        b = await self.open_app(path=path_b)
        await self.login(b, 'teacher')
        self.assertEqual(await self.items(b), [])
        item_b = await self.publish(b, b'# Root B\n', 'b.md', 'document', 'Root B')
        await self.stop(b)
        self.assertEqual({p.name for p in (root_b / 'resources').iterdir()},
                         {f'{item_b["id"]}.json', f'{item_b["id"]}.bin'})
        self.assertFalse((root_a / 'resources' / f'{item_b["id"]}.bin').exists())

        # A process on account path A shares A's resources and sees none of B's.
        c = await self.open_app(path=path_a)
        await self.login(c, 'teacher')
        self.assertEqual([i['id'] for i in await self.items(c)], [item_a['id']])
        item_c = await self.publish(c, b'# Root A again\n', 'c.md', 'document', 'Root A Again')
        await self.stop(c)

        # A process on account path B still sees only B's resources (not A's newer one).
        d = await self.open_app(path=path_b)
        await self.login(d, 'teacher')
        self.assertEqual([i['id'] for i in await self.items(d)], [item_b['id']])
        await self.stop(d)

        self.assertEqual({p.name for p in (root_a / 'resources').iterdir()},
                         {f'{item_a["id"]}.json', f'{item_a["id"]}.bin',
                          f'{item_c["id"]}.json', f'{item_c["id"]}.bin'})
        self.assertEqual({p.name for p in (root_b / 'resources').iterdir()},
                         {f'{item_b["id"]}.json', f'{item_b["id"]}.bin'})
        self.assertFalse((root_b / 'resources' / f'{item_a["id"]}.bin').exists())
        self.assertFalse((root_b / 'resources' / f'{item_c["id"]}.bin').exists())

    # -- 11. no secrets on disk; metadata has only the contract keys --------------

    async def test_no_secrets_on_disk_and_metadata_has_only_contract_keys(self):
        inst = self.inst
        await self.login(inst, 'teacher')
        content = b'# Secret Scan\n'
        item = await self.publish(inst, content, 'scan.md', 'document', 'Scan Me', 'desc')
        pending_content = b'# Pending\n'
        ticket = await self.create_ticket(inst, pending_content, 'pending.md', 'document',
                                          'Pending')
        self.assertEqual(ticket.status_code, 201)
        upload_id = ticket.json()['uploadId']
        self.assertEqual((await self.put_part(inst, upload_id, 0, pending_content)).status_code,
                         204)
        await self.login(inst, 'student')

        # Scan every file below the sharing root, including the pending part on disk.
        files = sorted(p for p in self.root.rglob('*') if p.is_file())
        self.assertTrue(files)
        kinds = {p.suffix for p in files}
        self.assertIn('.json', kinds)
        self.assertIn('.bin', kinds)
        self.assertEqual(self.tmp_files(), [f'tmp/{upload_id}/part-0'])
        needles = sorted(self._secrets | {'X-FinEdu-Auth', 'Authorization'})
        self.assertTrue(any(len(n) > 20 for n in needles))  # auth tokens are present in the scan
        for path in files:
            data = path.read_bytes()
            for needle in needles:
                self.assertNotIn(needle.encode('utf-8'), data,
                                 f'{needle!r} leaked into {path.relative_to(self.root)}')
                self.assertNotIn(needle.encode('utf-16-le'), data,
                                 f'{needle!r} leaked as UTF-16 into {path.relative_to(self.root)}')

        meta_files = sorted((self.root / 'resources').glob('*.json'))
        self.assertEqual(meta_files, [self.root / 'resources' / f'{item["id"]}.json'])
        meta = json.loads(meta_files[0].read_text(encoding='utf-8'))
        self.assertEqual(set(meta), RESOURCE_META_KEYS)
        self.assertEqual(meta['v'], 1)
        self.assertEqual(meta['id'], item['id'])
        self.assertEqual(meta['id'], meta_files[0].stem)
        self.assertEqual(meta['space'], 'local')
        self.assertEqual((meta['owner'], meta['role']), ('teacher', 'teacher'))
        self.assertEqual(meta['kind'], 'document')
        self.assertEqual(meta['title'], 'Scan Me')
        self.assertEqual(meta['description'], 'desc')
        self.assertEqual(meta['fileName'], 'scan.md')
        self.assertEqual(meta['size'], len(content))
        self.assertEqual(meta['sha256'], hashlib.sha256(content).hexdigest())
        self.assertIsInstance(meta['createdNs'], int)
        self.assertGreater(meta['createdNs'], 0)
        self.assertEqual(meta['createdAt'], sharing_module._format_time(meta['createdNs']))
        forbidden = [key for key in meta
                     if any(word in key.lower()
                            for word in ('data', 'token', 'secret', 'auth', 'session', 'password'))]
        self.assertEqual(forbidden, [])
        # The stored blob is exactly the published payload and nothing else sits beside it.
        self.assertEqual((self.root / 'resources' / f'{meta["id"]}.bin').read_bytes(), content)
        self.assertEqual(self.resource_names(), {f'{meta["id"]}.json', f'{meta["id"]}.bin'})
        self.assertEqual((self.root / 'tmp' / upload_id / 'part-0').read_bytes(),
                         pending_content)

    # -- 12. failed and duplicate completes never persist extra resources ----------

    async def test_failed_and_duplicate_complete_leave_no_persistent_resource(self):
        inst = self.inst
        await self.login(inst, 'teacher')
        good_content = b'# Good\n'
        good = await self.publish(inst, good_content, 'good.md', 'document', 'Good')
        resources = self.root / 'resources'

        # Hash mismatch fails the ticket, removes temp files and publishes nothing.
        wrong_content = b'# Wrong hash\n'
        bad_hash = await self.create_ticket(inst, wrong_content, 'badhash.md', 'document',
                                            'Bad Hash', sha='0' * 64)
        self.assertEqual(bad_hash.status_code, 201)
        bad_hash_id = bad_hash.json()['uploadId']
        self.assertEqual((await self.put_part(inst, bad_hash_id, 0, wrong_content)).status_code,
                         204)
        bad_hash_dir = self.root / 'tmp' / bad_hash_id
        self.assertTrue((bad_hash_dir / 'part-0').is_file())
        r = await self.complete(inst, bad_hash_id)
        self.assertEqual(r.status_code, 422)
        self.assertEqual(r.json()['detail'], MSG_HASH)
        self.assertFalse(bad_hash_dir.exists())
        self.assertEqual((await self.complete(inst, bad_hash_id)).status_code, 409)

        # Invalid content with a matching hash fails the same way.
        bad_bytes = b'bad\x00content'
        bad_content = await self.create_ticket(inst, bad_bytes, 'badcontent.md', 'document',
                                               'Bad Content')
        self.assertEqual(bad_content.status_code, 201)
        bad_content_id = bad_content.json()['uploadId']
        self.assertEqual((await self.put_part(inst, bad_content_id, 0, bad_bytes)).status_code,
                         204)
        bad_content_dir = self.root / 'tmp' / bad_content_id
        self.assertTrue((bad_content_dir / 'part-0').is_file())
        r = await self.complete(inst, bad_content_id)
        self.assertEqual(r.status_code, 422)
        self.assertEqual(r.json()['detail'], MSG_INVALID)
        self.assertFalse(bad_content_dir.exists())
        self.assertEqual([i['id'] for i in await self.items(inst)], [good['id']])
        self.assertEqual(self.resource_names(),
                         {f'{good["id"]}.json', f'{good["id"]}.bin'})

        # A completed ticket is idempotent: the duplicate complete returns 204 and adds nothing.
        dup_content = b'# Duplicate complete\n'
        created = await self.create_ticket(inst, dup_content, 'dup.md', 'document',
                                           'Duplicate Complete')
        self.assertEqual(created.status_code, 201)
        dup_upload = created.json()['uploadId']
        self.assertEqual((await self.put_part(inst, dup_upload, 0, dup_content)).status_code,
                         204)
        self.assertEqual((await self.complete(inst, dup_upload)).status_code, 204)
        dup = (await self.items(inst))[0]
        self.assertEqual(dup['title'], 'Duplicate Complete')
        self.assertEqual((await self.complete(inst, dup_upload)).status_code, 204)
        self.assertEqual([i['id'] for i in await self.items(inst)],
                         [dup['id'], good['id']])
        self.assertEqual(self.tmp_files(), [])
        self.assertEqual(self.resource_names(),
                         {f'{good["id"]}.json', f'{good["id"]}.bin',
                          f'{dup["id"]}.json', f'{dup["id"]}.bin'})

        # After a restart the failed uploads leave no trace and the duplicate is still one copy.
        inst = await self.restart()
        await self.login(inst, 'teacher')
        self.assertEqual([i['id'] for i in await self.items(inst)],
                         [dup['id'], good['id']])
        self.assertEqual(self.tmp_files(), [])
        self.assertEqual(self.resource_names(),
                         {f'{good["id"]}.json', f'{good["id"]}.bin',
                          f'{dup["id"]}.json', f'{dup["id"]}.bin'})
        for item, content in ((dup, dup_content), (good, good_content)):
            r = await inst.client.get(f'{SHARE}/resources/{item["id"]}/content')
            self.assertEqual(r.status_code, 200, item['title'])
            self.assertEqual(r.content, content)
        r = await inst.client.get(f'{SHARE}/resources/{good["id"]}/content')
        self.assertEqual(r.content, good_content)

    # -- 13. linked storage roots are refused, never followed and never modified --------

    async def test_linked_storage_roots_are_refused_and_never_modified(self):
        await self.stop(self.inst)

        # ---- the sharing root itself is a link (junction on Windows, symlink elsewhere) ----
        outside_root = self.base / 'outside-root'
        (outside_root / 'resources').mkdir(parents=True)
        (outside_root / 'tmp').mkdir()
        (outside_root / 'keep.txt').write_text('outside root sentinel', encoding='utf-8')
        outside_root_content = b'# Outside root resource\n'
        outside_root_id, _ = write_planted_pair(
            outside_root / 'resources', 'outside', outside_root_content, 'Outside Root')
        (outside_root / 'tmp' / 'keep2.txt').write_text('outside tmp sentinel', encoding='utf-8')
        outside_root_snapshot = tree_snapshot(outside_root)

        root_path = self.base / 'linked-root' / 'account.json'
        root_link = root_path.parent / 'sharing'
        root_link.parent.mkdir()
        if not make_dir_link(root_link, outside_root):
            self.skipTest('directory links are not supported on this host')
        inst = await self.open_app(path=root_path)
        await self.login(inst, 'teacher')
        # The app and its account endpoints keep working while sharing refuses to follow the link.
        r = await inst.client.get('/status')
        self.assertEqual(r.status_code, 200)
        await self.assert_sharing_unavailable(inst)
        # Nothing outside the data root was created, rewritten or removed; no second root appeared.
        self.assertEqual(tree_snapshot(outside_root), outside_root_snapshot)
        self.assertEqual(sorted(p.name for p in root_path.parent.iterdir()),
                         ['account.json', 'sharing'])
        self.assertTrue(root_link.is_symlink() or sharing_module._is_link(root_link))
        await self.stop(inst)

        # Removing the link lets a fresh app on the same account path create a healthy empty store.
        remove_dir_link(root_link)
        inst = await self.open_app(path=root_path)
        await self.login(inst, 'teacher')
        self.assertEqual(await self.items(inst), [])
        fresh_root_content = b'# Fresh root\n'
        fresh_root = await self.publish(inst, fresh_root_content, 'fresh.md', 'document',
                                        'Fresh Root')
        self.assertTrue((root_link / 'resources' / f'{fresh_root["id"]}.json').is_file())
        self.assertTrue((root_link / 'resources' / f'{fresh_root["id"]}.bin').is_file())
        self.assertEqual(tree_snapshot(outside_root), outside_root_snapshot)
        await self.stop(inst)

        # ---- the sharing/resources directory is a link: the root itself stays real --------
        outside_res = self.base / 'outside-resources'
        outside_res.mkdir()
        (outside_res / 'keep.txt').write_text('outside resources sentinel', encoding='utf-8')
        outside_res_content = b'# Outside resources resource\n'
        outside_res_id, _ = write_planted_pair(
            outside_res, 'outside2', outside_res_content, 'Outside Resources')
        outside_res_snapshot = tree_snapshot(outside_res)

        res_path = self.base / 'linked-res' / 'account.json'
        res_root = res_path.parent / 'sharing'
        (res_root / 'tmp').mkdir(parents=True)
        (res_root / 'tmp' / 'keep2.txt').write_text('outside tmp sentinel', encoding='utf-8')
        res_tmp_snapshot = tree_snapshot(res_root / 'tmp')
        if not make_dir_link(res_root / 'resources', outside_res):
            self.skipTest('directory links are not supported on this host')
        self.assertEqual(sorted(p.name for p in res_root.iterdir()), ['resources', 'tmp'])

        inst = await self.open_app(path=res_path)
        await self.login(inst, 'teacher')
        r = await inst.client.get('/status')
        self.assertEqual(r.status_code, 200)
        await self.assert_sharing_unavailable(inst)
        # The linked directory and the data root were not touched: not even stale tmp was purged.
        self.assertEqual(tree_snapshot(outside_res), outside_res_snapshot)
        self.assertEqual(tree_snapshot(res_root / 'tmp'), res_tmp_snapshot)
        self.assertEqual(sorted(p.name for p in res_root.iterdir()), ['resources', 'tmp'])
        await self.stop(inst)

        # Unlinking the resources directory restores a healthy store that cleans tmp and publishes.
        remove_dir_link(res_root / 'resources')
        inst = await self.open_app(path=res_path)
        await self.login(inst, 'teacher')
        self.assertEqual(await self.items(inst), [])
        self.assertFalse((res_root / 'tmp').exists())
        self.assertEqual(sorted(p.name for p in res_root.iterdir()), ['resources'])
        fresh_res_content = b'# Fresh resources\n'
        fresh_res = await self.publish(inst, fresh_res_content, 'fresh.md', 'document',
                                       'Fresh Resources')
        self.assertTrue((res_root / 'resources' / f'{fresh_res["id"]}.json').is_file())
        self.assertTrue((res_root / 'resources' / f'{fresh_res["id"]}.bin').is_file())
        self.assertEqual(tree_snapshot(outside_res), outside_res_snapshot)
        await self.stop(inst)

    # -- 14. startup cleanup clears read-only leftovers ----------------------------------

    async def test_startup_scrubs_read_only_leftovers(self):
        inst = self.inst
        await self.login(inst, 'teacher')
        keep_content = b'# Healthy across read-only scrub\n'
        keep = await self.publish(inst, keep_content, 'keep.md', 'document', 'Healthy Kept')
        resources = self.root / 'resources'
        await self.stop(inst)

        # On Windows a read-only attribute makes unlink/rmdir fail once; startup cleanup must
        # clear it and still remove the entry (a plain best-effort unlink would leave these).
        def make_readonly(path):
            os.chmod(path, stat.S_IREAD)

        # Read-only orphan blob: a valid resource id with metadata missing.
        ro_orphan = planted_stem('roorphan')
        (resources / f'{ro_orphan}.bin').write_bytes(b'# Orphan blob\n')
        make_readonly(resources / f'{ro_orphan}.bin')
        # Read-only invalid pair: declared hash does not match the stored bytes.
        ro_invalid, _ = write_planted_pair(resources, 'roinvalid', b'# Wrong hash\n',
                                           'Read-Only Invalid', sha256='0' * 64)
        for suffix in ('.json', '.bin'):
            make_readonly(resources / f'{ro_invalid}{suffix}')
        # Read-only pair whose metadata is not valid JSON.
        ro_bad_json, _ = write_planted_pair(resources, 'robadjson', b'# Bad JSON\n',
                                            'Read-Only Bad JSON')
        (resources / f'{ro_bad_json}.json').write_text('{"v":1,"id":', encoding='utf-8')
        for suffix in ('.json', '.bin'):
            make_readonly(resources / f'{ro_bad_json}{suffix}')
        # Read-only unknown file and a read-only directory tree with a read-only file.
        (resources / 'readonly-unknown.txt').write_text('not ours', encoding='utf-8')
        make_readonly(resources / 'readonly-unknown.txt')
        ro_dir = resources / 'readonly-dir'
        ro_dir.mkdir()
        (ro_dir / 'inner.txt').write_bytes(b'junk')
        make_readonly(ro_dir / 'inner.txt')
        make_readonly(ro_dir)
        # Read-only leftovers under tmp/: a stale ticket directory and an orphan file, with the
        # tmp tree itself read-only so the directory attribute has to be cleared too.
        tmp = self.root / 'tmp'
        tmp.mkdir(parents=True, exist_ok=True)
        ro_ticket = tmp / 'ro-ticket'
        ro_ticket.mkdir()
        (ro_ticket / 'part-0').write_bytes(b'junk')
        make_readonly(ro_ticket / 'part-0')
        make_readonly(ro_ticket)
        (tmp / 'ro-orphan.bin').write_bytes(b'junk')
        make_readonly(tmp / 'ro-orphan.bin')
        make_readonly(tmp)

        inst = await self.open_app()
        await self.login(inst, 'teacher')
        # The healthy resource survives; every read-only leftover is gone.
        self.assertEqual([i['id'] for i in await self.items(inst)], [keep['id']])
        r = await inst.client.get(f'{SHARE}/resources/{keep["id"]}/content')
        self.assertEqual(r.status_code, 200)
        self.assertEqual(r.content, keep_content)
        self.assertEqual(self.resource_names(),
                         {f'{keep["id"]}.json', f'{keep["id"]}.bin'})
        for name in (f'{ro_orphan}.bin', f'{ro_invalid}.json', f'{ro_invalid}.bin',
                     f'{ro_bad_json}.json', f'{ro_bad_json}.bin',
                     'readonly-unknown.txt', 'readonly-dir'):
            self.assertFalse((resources / name).exists(), name)
        self.assertFalse((self.root / 'tmp').exists())
        self.assertEqual(self.tmp_files(), [])
        # The scrubbed store stays fully usable for new publishes.
        after = await self.publish(inst, b'# After read-only scrub\n', 'after.md', 'document',
                                   'After Read-Only Scrub')
        self.assertEqual([i['id'] for i in await self.items(inst)],
                         [after['id'], keep['id']])
        self.assertTrue((resources / f'{after["id"]}.json').is_file())
        self.assertTrue((resources / f'{after["id"]}.bin').is_file())
        self.assertEqual(self.tmp_files(), [])

    # -- 15. createdNs headroom: near-max records are rejected, publishing still works --

    async def test_createdns_headroom_rejects_near_max_records_and_keeps_publishing(self):
        def formats(ns):
            try:
                sharing_module._format_time(ns)
            except (OverflowError, OSError, ValueError):
                return False
            return True

        # Find this host's largest representable createdNs; the contract keeps 1 s of headroom.
        low, high = 1, 10 ** 21
        self.assertTrue(formats(low))
        self.assertFalse(formats(high))
        while low + 1 < high:
            mid = (low + high) // 2
            if formats(mid):
                low = mid
            else:
                high = mid
        max_ns = low
        self.assertTrue(formats(max_ns))
        self.assertFalse(formats(max_ns + 1_000_000_000))
        headroom_ns = max_ns - 2_000_000_000
        self.assertTrue(formats(headroom_ns + 1_000_000_000))

        await self.stop(self.inst)
        resources = self.root / 'resources'
        # A metadata pair at the largest representable createdNs leaves no room for a later
        # publish, so startup must reject it (files removed) even though its own fields format.
        near_id, near_meta = write_planted_pair(resources, 'nearmax', b'# Near max\n',
                                                'Near Max', created_ns=max_ns)
        self.assertEqual(near_meta['createdNs'], max_ns)
        self.assertEqual(near_meta['createdAt'], sharing_module._format_time(max_ns))
        # A pair just below the limit keeps its headroom and must survive startup.
        head_id, head_meta = write_planted_pair(
            resources, 'headroom', b'# Headroom\n', 'Headroom', created_ns=headroom_ns)

        inst = await self.open_app()
        await self.login(inst, 'teacher')
        # The near-max record is rejected and its files are removed; the headroom one loads.
        self.assertEqual([i['id'] for i in await self.items(inst)], [head_id])
        for suffix in ('.json', '.bin'):
            self.assertFalse((resources / f'{near_id}{suffix}').exists(), suffix)
            self.assertTrue((resources / f'{head_id}{suffix}').is_file(), suffix)
        r = await inst.client.get(f'{SHARE}/resources/{head_id}/content')
        self.assertEqual(r.status_code, 200)
        self.assertEqual(r.content, b'# Headroom\n')
        self.assertEqual((await self.items(inst))[0]['createdAt'], head_meta['createdAt'])

        # The next publish must still sort first and succeed instead of failing on overflow.
        fresh_content = b'# Newest after restart\n'
        fresh = await self.publish(inst, fresh_content, 'fresh.md', 'document', 'Newest')
        fresh_meta = json.loads(
            (resources / f'{fresh["id"]}.json').read_text(encoding='utf-8'))
        self.assertGreater(fresh_meta['createdNs'], head_meta['createdNs'])
        listing = await self.items(inst)
        self.assertEqual([i['id'] for i in listing], [fresh['id'], head_id])
        self.assertEqual(listing[1]['createdAt'], head_meta['createdAt'])
        # createdNs increased, so the formatted timestamp (microsecond precision) is later too.
        self.assertGreater(listing[0]['createdAt'], listing[1]['createdAt'])
        r = await inst.client.get(f'{SHARE}/resources/{fresh["id"]}/content')
        self.assertEqual(r.status_code, 200)
        self.assertEqual(r.content, fresh_content)

        # The newly published resource itself stays loadable across another restart.
        inst = await self.restart()
        await self.login(inst, 'teacher')
        listing = await self.items(inst)
        self.assertEqual([i['id'] for i in listing], [fresh['id'], head_id])
        self.assertEqual(listing[0]['createdAt'], fresh_meta['createdAt'])
        r = await inst.client.get(f'{SHARE}/resources/{fresh["id"]}/content')
        self.assertEqual(r.status_code, 200)
        self.assertEqual(r.content, fresh_content)

    # -- 16. a seed without safe-timestamp headroom: publish 503s, nothing is lost -----

    async def test_publish_without_safe_timestamp_returns_503_and_keeps_data(self):
        def formats(ns):
            try:
                sharing_module._format_time(ns)
            except (OverflowError, OSError, ValueError):
                return False
            return True

        low, high = 1, 10 ** 21
        while low + 1 < high:
            mid = (low + high) // 2
            if formats(mid):
                low = mid
            else:
                high = mid
        max_ns = low
        # This seed leaves less than 1 s below the platform maximum: it is valid and loads,
        # but a new publish would get a timestamp rejected by the next startup. Publishing
        # must therefore refuse with 503 and write nothing; the ticket/parts stay retryable.
        seed_ns = max_ns - 1_000_000_000
        self.assertTrue(formats(seed_ns))
        self.assertTrue(formats(seed_ns + 1_000_000_000))
        self.assertFalse(formats(seed_ns + 1_000_000_001))
        await self.stop(self.inst)
        resources = self.root / 'resources'
        seed_content = b'# Dead zone seed\n'
        seed_id, _seed_meta = write_planted_pair(
            resources, 'deadzone', seed_content, 'Dead Zone Seed', created_ns=seed_ns)

        inst = await self.open_app()
        await self.login(inst, 'teacher')
        self.assertEqual([i['id'] for i in await self.items(inst)], [seed_id])
        content = b'# Blocked by timestamp headroom\n'
        created = await self.create_ticket(inst, content, file_name='blocked.md',
                                           title='Blocked')
        self.assertEqual(created.status_code, 201, created.text)
        upload_id = created.json()['uploadId']
        part = await self.put_part(inst, upload_id, 0, content)
        self.assertEqual(part.status_code, 204, part.text)
        files_before = self.resource_names()

        done = await self.complete(inst, upload_id)
        self.assertEqual(done.status_code, 503, done.text)
        self.assertEqual(done.json()['detail'], MSG_STORAGE)
        # Nothing was published or written; the ticket and its parts remain for a retry.
        self.assertEqual(self.resource_names(), files_before)
        self.assertEqual([i['id'] for i in await self.items(inst)], [seed_id])
        self.assertEqual(self.tmp_files(), [f'tmp/{upload_id}/part-0'])
        retry = await self.complete(inst, upload_id)
        self.assertEqual(retry.status_code, 503, retry.text)
        self.assertEqual(self.resource_names(), files_before)

        # The seed itself survives the restart; the blocked resource never existed.
        inst = await self.restart()
        await self.login(inst, 'teacher')
        self.assertEqual([i['id'] for i in await self.items(inst)], [seed_id])
        r = await inst.client.get(f'{SHARE}/resources/{seed_id}/content')
        self.assertEqual(r.status_code, 200)
        self.assertEqual(r.content, seed_content)
        self.assertEqual(self.tmp_files(), [])

        # Once the dead-zone seed is gone, a healthy startup publishes normally again.
        await self.stop(inst)
        (resources / f'{seed_id}.json').unlink()
        (resources / f'{seed_id}.bin').unlink()
        inst = await self.open_app()
        await self.login(inst, 'teacher')
        fresh = await self.publish(inst, b'# Publish after removing dead zone\n',
                                   'after.md', 'document', 'After Dead Zone')
        self.assertTrue((resources / f'{fresh["id"]}.json').is_file())
        self.assertTrue((resources / f'{fresh["id"]}.bin').is_file())
        self.assertEqual([i['id'] for i in await self.items(inst)], [fresh['id']])


if __name__ == '__main__':
    unittest.main()
