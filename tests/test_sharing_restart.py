"""Real-process restart E2E for the durable local `/sharing/v1` store.

Each test launches the actual backend (`python -E -s -m backend`) in a subprocess with an
isolated `LOCALAPPDATA` and no `FINEDU_DEEPSEEK_KEY`, performs the desktop handshake and the
DPAPI login, and drives the sharing API over loopback HTTP. Restarting means stopping that
process (gracefully or abruptly) and launching a brand new one on the same isolated data
directory. No test reads or writes the real user's `%LOCALAPPDATA%\\FinEduApp`.
"""
import hashlib
import json
import os
import queue
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from pathlib import Path

import httpx

from backend.vault import dpapi

REPO_ROOT = Path(__file__).resolve().parent.parent
SHARE = '/sharing/v1'
PART_SIZE = 192_000

MSG_LOGIN = '请先登录。'
MSG_INVALID = '请检查资源信息或文件格式。'
MSG_FORBIDDEN = '当前账户没有执行此操作的权限。'
MSG_NOT_FOUND = '资源不存在或已撤回。'
MSG_STORAGE = '共享文件暂时不可用，请稍后重试。'

HANDSHAKE_TIMEOUT = 40.0
READY_TIMEOUT = 40.0
STOP_TIMEOUT = 10.0
HTTP_TIMEOUT = httpx.Timeout(30.0, connect=5.0)


class BackendProcess:
    """One `python -m backend` child: handshake reader, diagnostics and controlled shutdown."""

    def __init__(self, localappdata: Path):
        self.localappdata = localappdata
        self.proc: subprocess.Popen | None = None
        self.port: int | None = None
        self.session: str | None = None
        self._stdout_lines: list[bytes] = []
        self._stderr_lines: list[bytes] = []
        self._stdout_queue: queue.Queue = queue.Queue()
        self._threads: list[threading.Thread] = []
        self._closed = False

    # -- lifecycle -------------------------------------------------------------

    def start(self):
        env = {key: value for key, value in os.environ.items()
               if key.upper() != 'FINEDU_DEEPSEEK_KEY'}
        env['LOCALAPPDATA'] = str(self.localappdata)
        # Keep any temp-file use of the child inside the directory this test owns.
        temp_dir = self.localappdata / 'tmp'
        temp_dir.mkdir(parents=True, exist_ok=True)
        env['TEMP'] = str(temp_dir)
        env['TMP'] = str(temp_dir)
        self.proc = subprocess.Popen(
            [sys.executable, '-E', '-s', '-m', 'backend'],
            cwd=str(REPO_ROOT), env=env,
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
        )
        self._threads = [
            threading.Thread(target=self._pump_stdout, name='backend-stdout', daemon=True),
            threading.Thread(target=self._pump_stderr, name='backend-stderr', daemon=True),
        ]
        for thread in self._threads:
            thread.start()
        self._read_handshake()
        return self

    def _pump_stdout(self):
        try:
            for line in iter(self.proc.stdout.readline, b''):
                self._stdout_lines.append(line)
                self._stdout_queue.put(line)
        except (OSError, ValueError):
            pass
        finally:
            self._stdout_queue.put(None)

    def _pump_stderr(self):
        try:
            for line in iter(self.proc.stderr.readline, b''):
                self._stderr_lines.append(line)
                if len(self._stderr_lines) > 400:
                    del self._stderr_lines[:100]
        except (OSError, ValueError):
            pass

    def _read_handshake(self):
        try:
            line = self._stdout_queue.get(timeout=HANDSHAKE_TIMEOUT)
        except queue.Empty:
            self.kill()
            raise AssertionError(
                f'backend printed no handshake within {HANDSHAKE_TIMEOUT:.0f}s; '
                f'stderr:\n{self.stderr_text()}') from None
        if line is None:
            self.kill()
            raise AssertionError(
                f'backend exited before the handshake (exit {self.proc.poll()}); '
                f'stderr:\n{self.stderr_text()}')
        try:
            payload = json.loads(line.decode('utf-8'))
        except (UnicodeDecodeError, json.JSONDecodeError):
            self.kill()
            raise AssertionError(
                f'backend handshake is not JSON: {line!r}; stderr:\n{self.stderr_text()}') from None
        if (not isinstance(payload, dict) or set(payload) != {'port', 'session'}
                or type(payload['port']) is not int or not 1 <= payload['port'] <= 65535
                or not isinstance(payload['session'], str) or not payload['session']):
            self.kill()
            raise AssertionError(f'unexpected backend handshake: {payload!r}')
        self.port = payload['port']
        self.session = payload['session']
        return payload

    def alive(self) -> bool:
        return self.proc is not None and self.proc.poll() is None

    def stop(self):
        """Stop the way the desktop does: close stdin, let uvicorn shut down, then escalate."""
        proc = self.proc
        if proc is None:
            return
        if proc.poll() is None:
            try:
                if proc.stdin is not None:
                    proc.stdin.close()
            except OSError:
                pass
            try:
                proc.wait(timeout=STOP_TIMEOUT)
            except subprocess.TimeoutExpired:
                proc.terminate()
                try:
                    proc.wait(timeout=3)
                except subprocess.TimeoutExpired:
                    proc.kill()
                    proc.wait(timeout=5)
        self._close_pipes()

    def kill(self):
        """Abrupt termination, as on a crash or power loss."""
        proc = self.proc
        if proc is not None and proc.poll() is None:
            proc.kill()
            proc.wait(timeout=10)
        self._close_pipes()

    def _close_pipes(self):
        if self._closed:
            return
        self._closed = True
        for thread in self._threads:
            thread.join(timeout=2)
        proc = self.proc
        if proc is None:
            return
        for stream in (proc.stdin, proc.stdout, proc.stderr):
            if stream is not None:
                try:
                    stream.close()
                except OSError:
                    pass

    def stderr_text(self) -> str:
        return b''.join(self._stderr_lines).decode('utf-8', 'replace')[-4000:]


@unittest.skipUnless(sys.platform == 'win32', 'real-process restart E2E needs Windows DPAPI')
class SharingRestartE2ETests(unittest.TestCase):
    maxDiff = None

    @classmethod
    def setUpClass(cls):
        try:
            sealed = dpapi(b'dpapi-probe', decrypt=False)
            if dpapi(sealed, decrypt=True) != b'dpapi-probe':
                raise OSError('DPAPI round-trip returned different bytes')
        except OSError as exc:
            raise unittest.SkipTest(f'Windows DPAPI is unavailable in this environment: {exc}') from None
        try:
            probe = subprocess.run(
                [sys.executable, '-E', '-s', '-c', 'import uvicorn, fastapi, httpx, backend.api'],
                cwd=str(REPO_ROOT), capture_output=True, timeout=60)
        except (OSError, subprocess.TimeoutExpired) as exc:
            raise unittest.SkipTest(
                f'backend subprocess cannot start in this environment: {exc}') from None
        if probe.returncode != 0:
            tail = probe.stderr.decode('utf-8', 'replace').strip().splitlines()
            detail = tail[-1] if tail else f'probe exited with {probe.returncode}'
            raise unittest.SkipTest(
                f'backend subprocess cannot start in this environment: {detail}')

    def setUp(self):
        self.temp = Path(tempfile.mkdtemp(prefix='finedu-restart-'))
        temp_root = Path(tempfile.gettempdir()).resolve()
        self.assertEqual(self.temp.parent.resolve(), temp_root,
                         'isolated LOCALAPPDATA must be a fresh folder under the system temp dir')
        real_local = os.environ.get('LOCALAPPDATA')
        self.real_app_dir = (Path(real_local) / 'FinEduApp').resolve() if real_local else None
        if self.real_app_dir is not None:
            resolved = self.temp.resolve()
            self.assertNotEqual(resolved, self.real_app_dir)
            self.assertNotIn(self.real_app_dir, resolved.parents,
                             'isolated LOCALAPPDATA must not live inside the real FinEduApp data dir')
        self.addCleanup(self._cleanup_temp)
        self.backends: list[BackendProcess] = []
        self.secrets: list[tuple[str, str]] = []

    def _cleanup_temp(self):
        root = getattr(self, 'temp', None)
        if root is None:
            return
        resolved = root.resolve()
        # Safety net: only ever remove our own mkdtemp folder directly under the system temp dir.
        if (resolved.parent != Path(tempfile.gettempdir()).resolve()
                or not resolved.name.startswith('finedu-restart-')):
            raise AssertionError(f'refusing to remove unexpected temp path: {resolved}')
        if self.real_app_dir is not None and (
                resolved == self.real_app_dir or self.real_app_dir in resolved.parents):
            raise AssertionError(
                f'refusing to remove a path inside the real user FinEduApp data dir: {resolved}')
        for attempt in range(20):
            try:
                shutil.rmtree(resolved)
                return
            except FileNotFoundError:
                return
            except OSError:
                if attempt == 19:
                    raise
                time.sleep(0.25)

    # -- process / HTTP helpers -------------------------------------------------

    def _start(self) -> BackendProcess:
        backend = BackendProcess(self.temp)
        self.backends.append(backend)
        self.addCleanup(backend.stop)
        backend.start()
        self.assertIsInstance(backend.session, str)
        self.secrets.append(('handshake session token', backend.session))
        return backend

    def _client(self, backend: BackendProcess) -> httpx.Client:
        client = httpx.Client(
            base_url=f'http://127.0.0.1:{backend.port}',
            headers={'X-FinEdu-Session': backend.session},
            trust_env=False, timeout=HTTP_TIMEOUT)
        self.addCleanup(client.close)
        return client

    def _wait_ready(self, backend: BackendProcess, client: httpx.Client):
        deadline = time.monotonic() + READY_TIMEOUT
        last = None
        while time.monotonic() < deadline:
            code = backend.proc.poll()
            if code is not None:
                self.fail(
                    f'backend exited during startup (exit {code}); stderr:\n{backend.stderr_text()}')
            try:
                response = client.get('/auth/state')
            except (httpx.HTTPError, OSError) as exc:
                last = repr(exc)
                time.sleep(0.05)
                continue
            if response.status_code == 200:
                return
            last = f'{response.status_code} {response.text}'
            time.sleep(0.05)
        self.fail(f'backend did not become ready within {READY_TIMEOUT:.0f}s '
                  f'(last: {last}); stderr:\n{backend.stderr_text()}')

    def _session(self, backend: BackendProcess, username: str) -> httpx.Client:
        """Log in as a demo account over the real DPAPI envelope; return an authenticated client."""
        client = self._client(backend)
        self._wait_ready(backend, client)
        envelope = dpapi(username.encode('utf-16-le'), decrypt=False)
        response = client.post(f'/auth/login?username={username}', content=envelope)
        self.assertEqual(response.status_code, 200,
                         f'login as {username} failed: {response.status_code} {response.text}')
        payload = response.json()
        self.assertEqual(payload.get('username'), username)
        token = payload['token']
        self.assertIsInstance(token, str)
        self.assertTrue(token)
        client.headers['X-FinEdu-Auth'] = token
        self.secrets.append((f'login token for {username}', token))
        return client

    # -- API / assertion helpers ------------------------------------------------

    def _assert_error(self, response: httpx.Response, status: int, message: str):
        self.assertEqual(response.status_code, status,
                         f'expected HTTP {status}, got {response.status_code}: {response.text}')
        self.assertEqual(response.json(), {'detail': message})

    def _resources(self, client: httpx.Client, **params) -> dict:
        response = client.get(f'{SHARE}/resources', params=params or None)
        self.assertEqual(response.status_code, 200,
                         f'list resources failed: {response.status_code} {response.text}')
        return response.json()

    def _publish(self, client: httpx.Client, content: bytes, file_name: str = 'note.md',
                 kind: str = 'document', title: str = 'Notes', description: str = '') -> dict:
        meta = {
            'kind': kind, 'title': title, 'description': description,
            'fileName': file_name, 'size': len(content),
            'sha256': hashlib.sha256(content).hexdigest(),
        }
        created = client.post(f'{SHARE}/uploads', json=meta)
        self.assertEqual(created.status_code, 201,
                         f'create upload failed: {created.status_code} {created.text}')
        upload_id = created.json()['uploadId']
        self.assertRegex(upload_id, r'^[A-Za-z0-9_-]{1,80}$')
        for index, offset in enumerate(range(0, len(content), PART_SIZE)):
            part = client.post(
                f'{SHARE}/uploads/{upload_id}/parts/{index}',
                content=content[offset:offset + PART_SIZE],
                headers={'Content-Type': 'application/octet-stream'})
            self.assertEqual(part.status_code, 204,
                             f'part {index} failed: {part.status_code} {part.text}')
        done = client.post(f'{SHARE}/uploads/{upload_id}/complete', content=b'')
        self.assertEqual(done.status_code, 204,
                         f'complete failed: {done.status_code} {done.text}')
        items = self._resources(client, limit=100)['items']
        matches = [item for item in items if item['title'] == title]
        self.assertEqual(len(matches), 1, f'published resource {title!r} is not listed exactly once')
        return matches[0]

    def _assert_download(self, client: httpx.Client, item: dict, content: bytes):
        response = client.get(f"{SHARE}/resources/{item['id']}/content")
        self.assertEqual(response.status_code, 200,
                         f'download {item["id"]} failed: {response.status_code} {response.text}')
        self.assertEqual(response.headers['content-type'], 'application/octet-stream')
        self.assertEqual(int(response.headers['content-length']), len(content))
        self.assertEqual(response.content, content)
        self.assertEqual(hashlib.sha256(response.content).hexdigest(), item['sha256'])

    # -- on-disk layout helpers -------------------------------------------------

    @property
    def app_data(self) -> Path:
        return self.temp / 'FinEduApp'

    @property
    def sharing_root(self) -> Path:
        return self.app_data / 'sharing'

    def _data_files(self) -> list[str]:
        app_dir = self.app_data
        if not app_dir.is_dir():
            return []
        return sorted(path.relative_to(app_dir).as_posix()
                      for path in app_dir.rglob('*') if path.is_file())

    def _tmp_files(self) -> list[Path]:
        tmp = self.sharing_root / 'tmp'
        if not tmp.is_dir():
            return []
        return sorted(path for path in tmp.rglob('*') if path.is_file())

    def _assert_stored(self, item: dict, content: bytes):
        resources = self.sharing_root / 'resources'
        blob = resources / f"{item['id']}.bin"
        metadata = resources / f"{item['id']}.json"
        self.assertTrue(blob.is_file(), f'missing stored blob {blob}')
        self.assertEqual(blob.read_bytes(), content,
                         f'stored blob {blob.name} differs from the uploaded bytes')
        self.assertTrue(metadata.is_file(), f'missing stored metadata {metadata}')
        try:
            payload = json.loads(metadata.read_text(encoding='utf-8'))
        except (OSError, UnicodeDecodeError, json.JSONDecodeError) as exc:
            self.fail(f'stored metadata {metadata.name} is not readable JSON: {exc}')
        self.assertIsInstance(payload, dict)
        self.assertEqual(payload.get('id'), item['id'])
        self.assertEqual(payload.get('sha256'), item['sha256'])

    def _assert_no_orphan_bins(self):
        resources = self.sharing_root / 'resources'
        if not resources.is_dir():
            return
        bins = sorted(resources.glob('*.bin'))
        orphans = [path.name for path in bins
                   if not (resources / (path.stem + '.json')).is_file()]
        self.assertEqual(orphans, [], f'orphan resource blobs without metadata: {orphans}')

    def _scan_data_dir(self) -> list[str]:
        """Every file under the isolated data dir is checked for credentials/headers."""
        app_dir = self.app_data
        self.assertTrue(app_dir.is_dir(), f'missing backend data dir {app_dir}')
        files = sorted(path for path in app_dir.rglob('*') if path.is_file())
        self.assertTrue(files, f'backend wrote no data files under {app_dir}')
        checked = []
        for path in files:
            raw = path.read_bytes()
            relative = path.relative_to(app_dir).as_posix()
            checked.append(relative)
            relative_bytes = relative.encode('utf-8')
            for label, value in self.secrets:
                encoded = value.encode('utf-8')
                self.assertNotIn(encoded, raw, f'{label} leaked into data file {relative}')
                self.assertNotIn(encoded, relative_bytes,
                                 f'{label} leaked into data path {relative}')
            self.assertNotIn(b'X-FinEdu', raw, f'request header name written to {relative}')
            self.assertNotIn(b'X-FinEdu', relative_bytes,
                             f'request header name written to path {relative}')
        self.assertFalse((app_dir / 'secret.dpapi').exists(),
                         'no DeepSeek key was configured, so no secret blob should be stored')
        print(f'[restart-e2e] secret-scanned data files: {checked}')
        return checked

    # -- tests ------------------------------------------------------------------

    def test_resources_survive_real_process_restart(self):
        skill = ('# Restart skill\n\nPublished before a real backend restart.\n').encode('utf-8')
        document = (b'FinEdu durable sharing restart document line.\n' * 5000)[:PART_SIZE + 1]
        self.assertEqual(len(document), PART_SIZE + 1)
        skill_sha = hashlib.sha256(skill).hexdigest()
        doc_sha = hashlib.sha256(document).hexdigest()

        # --- first process: publish a small skill and a two-part document -----------
        first = self._start()
        teacher = self._session(first, 'teacher')
        self._publish(teacher, skill, 'restart-skill.md', 'skill', 'Restart skill',
                      'survives restart')
        self._publish(teacher, document, 'restart-document.txt', 'document', 'Restart document',
                      'two parts')
        teacher_token = teacher.headers['X-FinEdu-Auth']
        items = self._resources(teacher)['items']
        self.assertEqual([item['title'] for item in items], ['Restart document', 'Restart skill'])
        self.assertEqual([item['mine'] for item in items], [True, True])
        doc_item, skill_item = items
        self.assertEqual(
            (doc_item['kind'], doc_item['fileName'], doc_item['size'], doc_item['sha256']),
            ('document', 'restart-document.txt', len(document), doc_sha))
        self.assertEqual(
            (skill_item['kind'], skill_item['fileName'], skill_item['size'], skill_item['sha256']),
            ('skill', 'restart-skill.md', len(skill), skill_sha))
        self.assertEqual((doc_item['author'], doc_item['role']), ('teacher', 'teacher'))

        # Data root is <isolated LOCALAPPDATA>/FinEduApp/sharing, with raw + metadata files.
        self.assertTrue((self.sharing_root / 'resources').is_dir(),
                        f'missing sharing/resources under isolated LOCALAPPDATA: {self.sharing_root}')
        print(f'[restart-e2e] layout after publish: {self._data_files()}')
        for item, content in ((doc_item, document), (skill_item, skill)):
            self._assert_stored(item, content)
        self._assert_no_orphan_bins()
        self.assertEqual(self._tmp_files(), [], 'completed uploads should leave no files in tmp')

        # --- stop process 1 gracefully, start process 2 on the same data dir --------
        first.stop()
        self.assertIsNotNone(first.proc.poll(), 'backend process 1 did not exit')
        self.assertEqual(first.proc.returncode, 0,
                         f'graceful stdin shutdown should exit 0; stderr:\n{first.stderr_text()}')
        second = self._start()
        self.assertNotEqual(second.session, first.session,
                            'a restarted backend must issue a fresh handshake session')
        teacher2 = self._session(second, 'teacher')
        student2 = self._session(second, 'student')

        # The previous process' account token is not valid in the new process.
        stale = self._client(second)
        stale.headers['X-FinEdu-Auth'] = teacher_token
        self._assert_error(stale.get(f'{SHARE}/resources'), 401, MSG_LOGIN)

        # Same resources, same order (newest first), same ids/timestamps/ownership.
        persisted = self._resources(teacher2)['items']
        self.assertEqual([item['id'] for item in persisted],
                         [doc_item['id'], skill_item['id']])
        self.assertEqual([item['title'] for item in persisted],
                         ['Restart document', 'Restart skill'])
        self.assertEqual([item['mine'] for item in persisted], [True, True])
        self.assertEqual([item['createdAt'] for item in persisted],
                         [doc_item['createdAt'], skill_item['createdAt']])
        self.assertEqual([item['sha256'] for item in persisted], [doc_sha, skill_sha])
        self.assertEqual([item['size'] for item in persisted], [len(document), len(skill)])
        self.assertEqual([item['author'] for item in persisted], ['teacher', 'teacher'])
        self.assertEqual([item['role'] for item in persisted], ['teacher', 'teacher'])
        for item, content in ((persisted[0], document), (persisted[1], skill)):
            self._assert_download(teacher2, item, content)

        # Student sees the same items as not-mine, can download, but cannot withdraw.
        shared = self._resources(student2)['items']
        self.assertEqual([item['id'] for item in shared],
                         [doc_item['id'], skill_item['id']])
        for item in shared:
            self.assertEqual((item['author'], item['role'], item['mine']),
                             ('teacher', 'teacher', False))
        self._assert_download(student2, shared[0], document)
        self._assert_download(student2, shared[1], skill)
        self._assert_error(student2.delete(f"{SHARE}/resources/{doc_item['id']}"),
                           403, MSG_FORBIDDEN)
        still_listed = self._resources(teacher2)['items']
        self.assertEqual([item['id'] for item in still_listed],
                         [doc_item['id'], skill_item['id']])

        # Logout does not drop resources either.
        logout = teacher2.delete('/auth/logout')
        self.assertEqual(logout.status_code, 200, logout.text)
        self._assert_error(teacher2.get(f'{SHARE}/resources'), 401, MSG_LOGIN)
        teacher2 = self._session(second, 'teacher')
        after_logout = self._resources(teacher2)['items']
        self.assertEqual([item['id'] for item in after_logout],
                         [doc_item['id'], skill_item['id']])

        # The publisher withdraws one resource; both the listing and the disk files go away.
        delete = teacher2.delete(f"{SHARE}/resources/{doc_item['id']}")
        self.assertEqual(delete.status_code, 204, delete.text)
        self._assert_error(teacher2.get(f"{SHARE}/resources/{doc_item['id']}/content"),
                           404, MSG_NOT_FOUND)
        self._assert_error(teacher2.delete(f"{SHARE}/resources/{doc_item['id']}"),
                           404, MSG_NOT_FOUND)
        after_withdraw = self._resources(teacher2)['items']
        self.assertEqual([item['id'] for item in after_withdraw], [skill_item['id']])
        self.assertFalse((self.sharing_root / 'resources' / f"{doc_item['id']}.bin").exists(),
                         'withdrawn blob must be removed from disk')
        self.assertFalse((self.sharing_root / 'resources' / f"{doc_item['id']}.json").exists(),
                         'withdrawn metadata must be removed from disk')
        self._assert_stored(skill_item, skill)

        # --- stop process 2 gracefully, start process 3: withdrawal survives --------
        second.stop()
        self.assertEqual(second.proc.returncode, 0,
                         f'graceful stdin shutdown should exit 0; stderr:\n{second.stderr_text()}')
        third = self._start()
        self.assertNotEqual(third.session, second.session)
        teacher3 = self._session(third, 'teacher')
        student3 = self._session(third, 'student')

        final = self._resources(teacher3)
        self.assertEqual([item['id'] for item in final['items']], [skill_item['id']])
        self.assertIsNone(final['nextCursor'])
        remaining = final['items'][0]
        self.assertEqual(remaining['title'], 'Restart skill')
        self.assertEqual((remaining['mine'], remaining['author'], remaining['role']),
                         (True, 'teacher', 'teacher'))
        self._assert_download(teacher3, remaining, skill)
        self._assert_error(teacher3.get(f"{SHARE}/resources/{doc_item['id']}/content"),
                           404, MSG_NOT_FOUND)
        self._assert_error(teacher3.delete(f"{SHARE}/resources/{doc_item['id']}"),
                           404, MSG_NOT_FOUND)
        self.assertEqual([item['id'] for item in self._resources(student3)['items']],
                         [skill_item['id']])
        self._assert_stored(remaining, skill)
        self.assertFalse((self.sharing_root / 'resources' / f"{doc_item['id']}.bin").exists())
        self.assertFalse((self.sharing_root / 'resources' / f"{doc_item['id']}.json").exists())
        self._assert_no_orphan_bins()
        self.assertEqual(self._tmp_files(), [], 'no temp files should remain without pending uploads')
        print(f'[restart-e2e] final layout: {self._data_files()}')
        self._scan_data_dir()

    def test_abandoned_upload_cleaned_after_restart(self):
        content = (b'abandoned upload line for restart cleanup\n' * 5000)[:PART_SIZE + 1]
        self.assertEqual(len(content), PART_SIZE + 1)

        first = self._start()
        teacher = self._session(first, 'teacher')
        created = teacher.post(f'{SHARE}/uploads', json={
            'kind': 'document', 'title': 'Abandoned upload', 'description': 'never completed',
            'fileName': 'abandoned.txt', 'size': len(content),
            'sha256': hashlib.sha256(content).hexdigest(),
        })
        self.assertEqual(created.status_code, 201, created.text)
        upload_id = created.json()['uploadId']
        self.assertRegex(upload_id, r'^[A-Za-z0-9_-]{1,80}$')
        for index, chunk in enumerate((content[:PART_SIZE], content[PART_SIZE:])):
            part = teacher.post(f'{SHARE}/uploads/{upload_id}/parts/{index}', content=chunk,
                                headers={'Content-Type': 'application/octet-stream'})
            self.assertEqual(part.status_code, 204, f'part {index}: {part.status_code} {part.text}')

        # Pending parts are real files under sharing/tmp while the process is alive.
        tmp = self.sharing_root / 'tmp'
        pending = self._tmp_files()
        relative_pending = [path.relative_to(self.sharing_root).as_posix() for path in pending]
        print(f'[restart-e2e] pending upload files: {relative_pending}')
        self.assertTrue((tmp / upload_id).is_dir(), f'expected pending upload dir under {tmp}')
        self.assertEqual(len(pending), 2,
                         f'expected two part files under sharing/tmp, saw {relative_pending}')
        self.assertEqual([path.name for path in pending], ['part-0', 'part-1'])
        self.assertEqual((tmp / upload_id / 'part-0').read_bytes(), content[:PART_SIZE])
        self.assertEqual((tmp / upload_id / 'part-1').read_bytes(), content[PART_SIZE:])
        self._scan_data_dir()  # pending temp data must not carry credentials
        self.assertEqual(self._resources(teacher)['items'], [],
                         'an incomplete upload must not be listed')

        # Abrupt kill: the leftovers stay on disk until the next process starts.
        first.kill()
        self.assertFalse(first.alive(), 'backend process should be dead after kill()')
        self.assertEqual(
            [path.relative_to(self.sharing_root).as_posix() for path in self._tmp_files()],
            relative_pending, 'abrupt kill should leave temp parts behind for startup cleanup')

        second = self._start()
        teacher2 = self._session(second, 'teacher')
        for index, chunk in enumerate((content[:PART_SIZE], content[PART_SIZE:])):
            part = teacher2.post(f'{SHARE}/uploads/{upload_id}/parts/{index}', content=chunk,
                                 headers={'Content-Type': 'application/octet-stream'})
            self._assert_error(part, 404, MSG_NOT_FOUND)
        self._assert_error(teacher2.post(f'{SHARE}/uploads/{upload_id}/complete', content=b''),
                           404, MSG_NOT_FOUND)

        # Startup cleared tmp, published nothing and left no orphan blobs/metadata.
        tmp_dir = self.sharing_root / 'tmp'
        tmp_entries = ([path.relative_to(self.sharing_root).as_posix()
                        for path in tmp_dir.rglob('*')] if tmp_dir.exists() else [])
        self.assertEqual(tmp_entries, [], f'sharing/tmp was not cleared at startup: {tmp_entries}')
        self.assertEqual(self._resources(teacher2), {'items': [], 'nextCursor': None})
        resources = self.sharing_root / 'resources'
        self.assertTrue(resources.is_dir(), f'missing sharing/resources: {resources}')
        resource_entries = sorted(path.name for path in resources.iterdir())
        self.assertEqual(resource_entries, [],
                         f'unexpected files left in resources after abandoned upload: {resource_entries}')
        self._assert_no_orphan_bins()
        print(f'[restart-e2e] layout after abandoned-upload restart: {self._data_files()}')
        self._scan_data_dir()

    def test_cursor_from_previous_process_rejected(self):
        first = self._start()
        teacher = self._session(first, 'teacher')
        for index, title in enumerate(('Item one', 'Item two', 'Item three')):
            self._publish(teacher, f'# {title}\n'.encode('utf-8'), f'item-{index}.md',
                          'document', title)
        newest_first = ['Item three', 'Item two', 'Item one']
        items = self._resources(teacher)['items']
        self.assertEqual([item['title'] for item in items], newest_first)
        ids = [item['id'] for item in items]

        page = self._resources(teacher, limit=1)
        self.assertEqual([item['id'] for item in page['items']], [ids[0]])
        old_cursor = page['nextCursor']
        self.assertIsInstance(old_cursor, str)
        self.assertLessEqual(len(old_cursor), 512)
        self.assertNotIn(teacher.headers['X-FinEdu-Auth'], old_cursor)

        first.stop()
        self.assertEqual(first.proc.returncode, 0,
                         f'graceful stdin shutdown should exit 0; stderr:\n{first.stderr_text()}')
        second = self._start()
        teacher2 = self._session(second, 'teacher')

        # A cursor signed by the previous process is rejected with the fixed 422 message.
        stale = teacher2.get(f'{SHARE}/resources', params={'cursor': old_cursor})
        self._assert_error(stale, 422, MSG_INVALID)
        stale_limited = teacher2.get(f'{SHARE}/resources',
                                     params={'limit': 1, 'cursor': old_cursor})
        self._assert_error(stale_limited, 422, MSG_INVALID)

        # Without a cursor the full list is still served, newest first.
        listing = self._resources(teacher2)
        self.assertEqual([item['id'] for item in listing['items']], ids)
        self.assertEqual([item['title'] for item in listing['items']], newest_first)
        self.assertIsNone(listing['nextCursor'])

        # Fresh cursors from the new process paginate correctly.
        page1 = self._resources(teacher2, limit=1)
        self.assertEqual([item['id'] for item in page1['items']], [ids[0]])
        fresh_cursor = page1['nextCursor']
        self.assertIsInstance(fresh_cursor, str)
        self.assertNotEqual(fresh_cursor, old_cursor)
        page2 = self._resources(teacher2, limit=1, cursor=fresh_cursor)
        self.assertEqual([item['id'] for item in page2['items']], [ids[1]])
        self.assertIsInstance(page2['nextCursor'], str)
        page3 = self._resources(teacher2, limit=1, cursor=page2['nextCursor'])
        self.assertEqual([item['id'] for item in page3['items']], [ids[2]])
        self.assertIsNone(page3['nextCursor'])

    def test_unavailable_storage_returns_503_but_app_still_starts(self):
        sharing_root = self.sharing_root
        sharing_root.mkdir(parents=True, exist_ok=True)
        blocker = sharing_root / 'resources'
        blocker.write_bytes(b'this regular file blocks the resources directory')

        first = self._start()
        teacher = self._session(first, 'teacher')

        # Login and non-sharing routes keep working; every sharing route answers 503.
        self._assert_error(teacher.get(f'{SHARE}/resources'), 503, MSG_STORAGE)
        self._assert_error(teacher.get(f'{SHARE}/resources', params={'limit': 1}),
                           503, MSG_STORAGE)
        status = teacher.get('/status')
        self.assertEqual(status.status_code, 200, status.text)
        self.assertEqual(set(status.json()), {'configured', 'loadError', 'stored', 'masked',
                                              'source', 'updatedAt', 'demo', 'active', 'custom'})
        state = teacher.get('/auth/state')
        self.assertEqual(state.status_code, 200, state.text)
        self.assertTrue(state.json()['initialized'])
        self.assertTrue(state.json()['authenticated'])
        meta = {
            'kind': 'document', 'title': 'Blocked', 'description': '',
            'fileName': 'blocked.txt', 'size': 3,
            'sha256': hashlib.sha256(b'abc').hexdigest(),
        }
        self._assert_error(teacher.post(f'{SHARE}/uploads', json=meta), 503, MSG_STORAGE)
        self._assert_error(
            teacher.post(f'{SHARE}/uploads/up_missing/parts/0', content=b'abc',
                         headers={'Content-Type': 'application/octet-stream'}),
            503, MSG_STORAGE)
        self._assert_error(teacher.post(f'{SHARE}/uploads/up_missing/complete', content=b''),
                           503, MSG_STORAGE)
        self._assert_error(teacher.get(f'{SHARE}/resources/res_missing/content'),
                           503, MSG_STORAGE)
        self._assert_error(teacher.delete(f'{SHARE}/resources/res_missing'), 503, MSG_STORAGE)
        self.assertTrue(blocker.is_file(), 'the blocking path must not be removed by the backend')
        self.assertEqual(self._tmp_files(), [],
                         'unavailable storage must not leave temp files behind')
        self._scan_data_dir()

        # Remove the blocker, restart: storage recovers and normal publishing works again.
        first.stop()
        self.assertEqual(first.proc.returncode, 0,
                         f'graceful stdin shutdown should exit 0; stderr:\n{first.stderr_text()}')
        blocker.unlink(missing_ok=True)
        second = self._start()
        teacher2 = self._session(second, 'teacher')
        self.assertEqual(self._resources(teacher2), {'items': [], 'nextCursor': None})
        content = b'# Recovered\n'
        item = self._publish(teacher2, content, 'recovered.md', 'document', 'Recovered')
        self._assert_download(teacher2, item, content)
        self._assert_stored(item, content)
        self._assert_no_orphan_bins()
        self.assertEqual(self._tmp_files(), [])
        self._scan_data_dir()


if __name__ == '__main__':
    unittest.main()
