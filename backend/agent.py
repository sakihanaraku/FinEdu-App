import asyncio
import re
from collections.abc import Mapping, Sequence
from dataclasses import dataclass, field
from time import monotonic
from uuid import uuid4

import httpx

ROLES = {
    'tutor': '你是耐心的学科导师。先提炼关键概念，再用例子分步解释，指出易错点，最后给一个自测问题。',
    'lesson': '你是课程设计师。给出教学目标、重点难点、分段时间安排、课堂互动和课后评价，确保时间总和一致。',
    'quiz': '你是命题老师。按指定学段和难度出题，先给全部题目，随后单独列出参考答案、解析和对应知识点。',
    'review': '你是学习反馈教练。根据所给原题和作答逐步检查，指出正确之处和首个错误，给出改进提示；缺少信息时先询问。',
}
SYSTEM_SUFFIX = '优先用清晰的中文 Markdown（小标题、列表、表格、代码块）作答，数学公式使用 LaTeX（行内用 $...$，独立公式用 $$...$$）。对不确定的信息明确说明。'
MULTI_TURN_NOTE = '这是多轮对话：请结合上文回答当前问题，不要重复已经讲过的内容。'


class AgentError(Exception):
    """Only fixed, user-safe messages may cross the API boundary."""


@dataclass(frozen=True)
class Model:
    id: str
    name: str
    levels: tuple[str, ...]
    default_level: str | None
    limit: int | None
    context_window: int | None


@dataclass(frozen=True)
class Generation:
    model: str
    effort: str
    max_tokens: int | None


def check_response(response: httpx.Response):
    if not response.is_success:
        message = {401: '密钥无效，请重新配置。', 402: 'DeepSeek 账户余额不足。',
                   400: '请检查所选模型、思考等级和输出上限。', 422: '模型不支持当前参数，请调整后重试。',
                   429: 'DeepSeek 请求频繁，请稍后再试。'}.get(response.status_code)
        raise AgentError(message or 'DeepSeek 暂时无法处理该请求，请稍后重试。')


async def list_models(client: httpx.AsyncClient, key: bytes) -> dict[str, Model]:
    response = await client.get('https://api.deepseek.com/models',
                                headers={b'Authorization': b'Bearer ' + key}, timeout=8)
    check_response(response)
    payload = response.json()
    if not isinstance(payload, dict) or not isinstance(payload.get('data'), list):
        raise AgentError('模型列表格式异常，请刷新重试。')
    secret = key.decode('ascii')

    def valid_id(value):
        return (isinstance(value, str) and secret not in value
                and re.fullmatch(r'[A-Za-z0-9][A-Za-z0-9._:/-]{0,127}', value))

    models = {}
    for item in payload['data']:
        if not isinstance(item, dict) or not valid_id(item.get('id')):
            continue
        if any('text' not in item[field] for field in ('input_modalities', 'output_modalities')
               if isinstance(item.get(field), list)):
            continue
        model_id = item['id']
        name = item.get('name')
        if not isinstance(name, str) or not name.strip() or not name.isprintable() or secret in name or len(name) > 128:
            name = model_id
        # Never advertise levels the current account's catalog did not supply.
        effort = item.get('effort')
        levels = effort.get('supported_levels') if isinstance(effort, dict) else []
        if not isinstance(levels, list):
            levels = []
        supported = tuple(dict.fromkeys(x for x in levels if valid_id(x) and x != 'none'))
        limit = item.get('max_output_tokens')
        if type(limit) is not int or not 0 < limit <= 2_147_483_647:
            limit = None
        default = effort.get('default_level') if isinstance(effort, dict) else None
        if default not in supported:
            default = None
        context = item.get('context_window')
        if type(context) is not int or not 0 < context <= 2_147_483_647:
            context = None
        models.setdefault(model_id, Model(model_id, name.strip(), supported, default, limit, context))
    if not models:
        raise AgentError('未找到可用的文本模型，请刷新重试。')
    return models


async def generate(client: httpx.AsyncClient, key: bytes, mode: str, prompt: str, options: Generation,
                   history: Sequence[Mapping[str, str]] = ()) -> str:
    thinking = options.effort != 'none'
    system = ROLES[mode] + SYSTEM_SUFFIX
    if mode == 'tutor':
        system += MULTI_TURN_NOTE
    messages = [{'role': 'system', 'content': system}]
    messages.extend({'role': item['role'], 'content': item['content']} for item in history)
    messages.append({'role': 'user', 'content': prompt})
    body = {'model': options.model, 'thinking': {'type': 'enabled' if thinking else 'disabled'},
            'messages': messages}
    if options.max_tokens is not None:
        body['max_tokens'] = options.max_tokens
    if thinking:
        body['reasoning_effort'] = options.effort
    response = await client.post('https://api.deepseek.com/chat/completions',
                                 headers={b'Authorization': b'Bearer ' + key}, json=body)
    check_response(response)
    choice = response.json()['choices'][0]
    answer = choice['message']['content']
    if choice.get('finish_reason') == 'length' and not answer:
        raise AgentError('已达到模型输出上限，请降低思考等级或缩小问题范围。')
    if not isinstance(answer, str) or not answer.strip():
        raise AgentError('模型未返回有效答案，请调整问题后重试。')
    if choice.get('finish_reason') == 'length':
        answer += '\n\n（已达到模型输出上限，请缩小问题范围。）'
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

    def __init__(self, client: httpx.AsyncClient, parallel=3, waiting=12, timeout=1800):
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

    def submit(self, key: bytes, mode: str, prompt: str, options: Generation,
               history: Sequence[Mapping[str, str]] = ()) -> Job:
        self.prune()
        if sum(j.finished is None for j in self.jobs.values()) >= self.capacity:
            raise asyncio.QueueFull
        job = Job()
        self.jobs[job.id] = job
        job.task = asyncio.create_task(self._run(job, key, mode, prompt, options, history))
        return job

    async def _run(self, job: Job, key: bytes, mode: str, prompt: str, options: Generation,
                   history: Sequence[Mapping[str, str]] = ()):
        try:
            async with self.slots:
                job.state = 'running'
                async with asyncio.timeout(self.timeout):
                    answer = await generate(self.client, key, mode, prompt, options, history)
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
