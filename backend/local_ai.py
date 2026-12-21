"""Offline-only, lease-bound jobs for the statically linked C worker."""
import asyncio
import codecs
import os
import subprocess
import struct
import time
import tempfile
import ctypes
from contextlib import suppress
from pathlib import Path

from fastapi import HTTPException

from .agent import Job


class LocalAI:
    def __init__(self, sessions):
        self.sessions = sessions
        self.root = Path(__file__).resolve().parents[1] / 'server-c' / 'build' / 'local'
        self.exe = self.root / 'finedu-local.exe'
        self.jobs = {}
        self.running = None
        self.worker = self.owner = None
        self.last_used = 0
        self.profiles = {}

    async def release(self):
        proc, self.worker, self.owner = self.worker, None, None
        if proc:
            if proc.returncode is None:
                with suppress(ProcessLookupError):
                    proc.kill()
            with suppress(BrokenPipeError, ConnectionResetError):
                await proc.communicate()
            await proc.wait()

    def idle_limit(self):
        # MEMORYSTATUSEX: length, load percentage, then seven uint64 fields.
        info = (ctypes.c_uint64 * 8)(64)
        if not ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(info)):
            return 300
        available = info[2] >> 20
        return 0 if available < 1536 else 300 if available < 4096 else 900 if available < 8192 else 1800

    def check(self):
        if not self.exe.is_file():
            raise HTTPException(503, '未安装本地推理组件，请补齐离线资源包。')
        if not (self.root / 'model.gguf').is_file():
            raise HTTPException(503, '未找到本地模型 model.gguf，请补齐离线资源包。')

    def collect(self):
        for ident, (token, job) in list(self.jobs.items()):
            if not self.sessions.get(token):
                if job.task and not job.task.done() and not job.task.cancelling():
                    job.task.cancel()
                del self.jobs[ident]
                self.profiles.pop(ident, None)

    async def monitor(self):
        while True:
            await asyncio.sleep(.25)
            if self.jobs:
                self.collect()
            if self.worker and (not self.running or self.running.done()):
                if not self.sessions.get(self.owner) or time.monotonic() - self.last_used >= self.idle_limit():
                    await self.release()

    async def close(self):
        if self.running and not self.running.done():
            if not self.running.cancelling():
                self.running.cancel()
            with suppress(asyncio.CancelledError):
                await self.running
        await self.release()
        self.jobs.clear()
        self.profiles.clear()

    def submit(self, token, data):
        self.collect()
        if not self.sessions.get(token):
            raise HTTPException(401, '离线授权已失效。')
        self.check()
        if self.running and not self.running.done():
            raise HTTPException(409, '本机正在推理，请等待完成或先取消。')
        history = data.history
        if history and history[0].role == 'assistant':
            history = history[1:]  # desktop history may start mid-pair after clipping
        if len(history) % 2 or any(m.role != ('assistant' if i % 2 else 'user')
                                 for i, m in enumerate(history)):
            raise HTTPException(400, '本地问答历史不完整，请新建对话。')
        texts = [m.content for m in history] + [data.prompt]
        if any('\0' in text for text in texts):
            raise HTTPException(400, '问题中包含无效字符。')
        payload = ('\0'.join(texts) + '\0').encode()
        if len(payload) > 200000:
            raise HTTPException(413, '对话过长，请新建对话。')
        while len(self.jobs) >= 32:
            oldest = next(iter(self.jobs))
            self.jobs.pop(oldest)
            self.profiles.pop(oldest, None)
        job = Job(state='running')
        job.usage.begin()
        self.jobs[job.id] = token, job
        self.running = job.task = asyncio.create_task(self.generate(job, token, payload, data.backend))
        return job.view()

    def lookup(self, token, ident, cancel=False):
        owner, job = self.jobs.get(ident, (None, None))
        if not job or owner != token:
            raise HTTPException(404, '未找到本机会话任务。')
        if cancel and job.state == 'running':
            job.state = 'cancelled'
            job.task.cancel()
        return job.view() | {'localProfile': self.profiles.get(ident)}

    async def generate(self, job, token, payload, preference):
        try:
            if self.owner != token or (self.worker and (
                    self.worker.returncode is not None or self.preference != preference)):
                await self.release()
            engines = {'cuda': self.root / 'finedu-cuda.exe',
                       'vulkan': self.root / 'finedu-vulkan.exe', 'cpu': self.exe}
            for name in (engines if preference == 'auto' else [preference]):
                executable = engines[name]
                if not self.worker and not executable.is_file():
                    if preference != 'auto':
                        job.state, job.error = 'failed', f'未安装 {name.upper()} 组件，请在推理设置中选择自动。'
                        return
                    continue
                if self.worker and self.active_exe != executable:
                    continue
                try:
                    if not self.worker:
                        env = {k: v for k, v in os.environ.items()
                               if k.upper() in {'SYSTEMROOT', 'WINDIR', 'TEMP', 'TMP'}}
                        if name == 'cuda':
                            with suppress(OSError):
                                cache = Path(tempfile.gettempdir()) / 'FinEdu-CUDA'
                                cache.mkdir(exist_ok=True)
                                env.update(CUDA_CACHE_PATH=str(cache), CUDA_CACHE_MAXSIZE='1073741824')
                        self.worker = await asyncio.create_subprocess_exec(
                            str(executable), cwd=self.root, creationflags=subprocess.CREATE_NO_WINDOW,
                            env=env,
                            stdin=asyncio.subprocess.PIPE, stdout=asyncio.subprocess.PIPE,
                            stderr=asyncio.subprocess.DEVNULL)
                        self.owner, self.active_exe = token, executable
                        self.preference = preference
                    proc = self.worker
                    async with asyncio.timeout(120):
                        proc.stdin.write(struct.pack('<I', len(payload)) + payload)
                        await proc.stdin.drain()
                        header = await proc.stdout.readexactly(20)
                    if name != 'cpu' and not struct.unpack('<5I', header)[4]:
                        raise OSError()
                    break
                except (OSError, asyncio.IncompleteReadError) as exc:
                    if executable == self.exe:
                        raise
                    if isinstance(exc, asyncio.IncompleteReadError) and await self.worker.wait() in (3, 4, 5):
                        raise
                    await self.release()
                    if preference != 'auto':
                        job.state, job.error = 'failed', f'{name.upper()} 不可用，请检查驱动、运行库和可用显存，或改用自动。'
                        return
            else:
                raise OSError()
            fields = ('context', 'maxOutput', 'threads', 'cachedTokens', 'gpuLayers')
            self.profiles[job.id] = dict(zip(fields, struct.unpack('<5I', header)))
            job.usage.context_window = self.profiles[job.id]['context']
            self.profiles[job.id]['backend'] = name
            decoder = codecs.getincrementaldecoder('utf8')('replace')
            while True:
                async with asyncio.timeout(60 if job.answer else 120):
                    size, = struct.unpack('<I', await proc.stdout.readexactly(4))
                    if not size:
                        break
                    if size > 8192:
                        raise ValueError()
                    job.answer += decoder.decode(await proc.stdout.readexactly(size))
                    if len(job.answer) > 64000:
                        raise ValueError()
            job.answer += decoder.decode(b'', final=True)
            if not job.answer.strip():
                raise ValueError()
            self.last_used = time.monotonic()
            job.state = 'completed'
        except asyncio.IncompleteReadError:
            code = await self.worker.wait()
            job.state = 'failed'
            job.error = {
                3: '无法加载本地 GGUF 模型，请检查文件和可用内存。',
                4: '本地模型缺少兼容的对话模板。',
                5: '问题超过本地模型上下文，请缩短后重试。',
                7: '回答达到本地生成上限，请拆分问题。',
            }.get(code, '本地推理未能完成，请检查离线资源包。')
        except asyncio.CancelledError:
            job.state = 'cancelled'
            raise
        except TimeoutError:
            job.state, job.error = 'failed', '本地推理超时，请缩短问题。'
        except Exception:
            job.state, job.error = 'failed', '本地推理组件运行失败，请检查离线资源包。'
        finally:
            if job.state != 'completed':
                await self.release()
