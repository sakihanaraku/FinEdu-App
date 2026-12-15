import asyncio
from dataclasses import dataclass, field
from time import monotonic
from uuid import uuid4

import httpx

MODEL = 'deepseek-flash'
ROLES = {
    'tutor': '你是耐心的学科导师。先提炼关键概念，再用例子分步解释，指出易错点，最后给一个自测问题。',
    'lesson': '你是课程设计师。给出教学目标、重点难点、分段时间安排、课堂互动和课后评价，确保时间总和一致。',
    'quiz': '你是命题老师。按指定学段和难度出题，先给全部题目，随后单独列出参考答案、解析和对应知识点。',
    'review': '你是学习反馈教练。根据所给原题和作答逐步检查，指出正确之处和首个错误，给出改进提示；缺少信息时先询问。',
}


class AgentError(Exception):
    """Only fixed, user-safe messages may cross the API boundary."""


async def generate(client: httpx.AsyncClient, key: bytes, mode: str, prompt: str) -> str:
    response = await client.post(
        'https://api.deepseek.com/chat/completions',
        headers={b'Authorization': b'Bearer ' + key},
        json={'model': MODEL, 'thinking': {'type': 'disabled'}, 'max_tokens': 4096,
              'messages': [{'role': 'system', 'content': ROLES[mode] +
                            '优先用中文纯文本和有序小标题作答，不用 Markdown 表格。对不确定的信息明确说明。'},
                           {'role': 'user', 'content': prompt}]},
    )
    if not response.is_success:
        message = {401: '密钥无效，请重新配置。', 402: 'DeepSeek 账户余额不足。',
                   429: 'DeepSeek 请求频繁，请稍后再试。'}.get(response.status_code)
        raise AgentError(message or 'DeepSeek 暂时无法处理该请求，请稍后重试。')
    choice = response.json()['choices'][0]
    answer = choice['message']['content']
    if not isinstance(answer, str) or not answer.strip():
        raise AgentError('模型未返回有效答案，请调整问题后重试。')
    if choice.get('finish_reason') == 'length':
        answer += '\n\n（已达到输出上限，请缩小问题范围。）'
    return answer.replace(key.decode('ascii'), '[已隐藏]')


@dataclass
class Job:
    id: str = field(default_factory=lambda: uuid4().hex)
    state: str = 'queued'
    answer: str = ''
    error: str = ''
    finished: float | None = None
    task: asyncio.Task | None = field(default=None, repr=False)

    def view(self):
        return dict(id=self.id, state=self.state, answer=self.answer, error=self.error)


class Scheduler:
    """State transitions run on one event loop; admission has no await points."""

    def __init__(self, client: httpx.AsyncClient, parallel=3, waiting=12, timeout=120):
        self.client = client
        self.slots = asyncio.Semaphore(parallel)
        self.capacity = parallel + waiting
        self.timeout = timeout
        self.jobs: dict[str, Job] = {}

    def prune(self):
        done = sorted((j for j in self.jobs.values() if j.finished is not None),
                      key=lambda j: j.finished)
        for i, j in enumerate(done):
            if i < len(done) - 100 or monotonic() - j.finished > 1800:
                self.jobs.pop(j.id)

    def submit(self, key: bytes, mode: str, prompt: str) -> Job:
        self.prune()
        if sum(j.finished is None for j in self.jobs.values()) >= self.capacity:
            raise asyncio.QueueFull
        job = Job()
        self.jobs[job.id] = job
        job.task = asyncio.create_task(self._run(job, key, mode, prompt))
        return job

    async def _run(self, job: Job, key: bytes, mode: str, prompt: str):
        try:
            async with self.slots:
                job.state = 'running'
                async with asyncio.timeout(self.timeout):
                    answer = await generate(self.client, key, mode, prompt)
                job.answer, job.state = answer, 'completed'
        except asyncio.CancelledError:
            job.state = 'cancelled'
        except AgentError as exc:
            job.state, job.error = 'failed', str(exc)
        except (TimeoutError, httpx.TimeoutException):
            job.state, job.error = 'failed', '生成超时，请稍后重试。'
        except Exception:
            job.state, job.error = 'failed', '连接服务失败或响应异常，请检查网络并重试。'
        finally:
            job.finished, job.task = monotonic(), None

    async def cancel(self, job: Job):
        if task := job.task:
            task.cancel()
            await asyncio.gather(task, return_exceptions=True)
            # Cancellation before the coroutine's first instruction skips finally.
            if job.finished is None:
                job.state, job.finished, job.task = 'cancelled', monotonic(), None

    async def cancel_all(self):
        await asyncio.gather(*(self.cancel(j) for j in self.jobs.values() if j.task))
