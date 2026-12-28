"""2A/2B 统一后台任务：变式生成授权、幂等提交、可见排队、取消、结果先存后通知。

行为（Plan 2A/2B、Product「错题变式」「后台任务」、Technical「任务调度」）：
- 发送前预览（不调用模型）：列出实际接收方（服务商 / 模型 / 接口地址）、将发送的资料字段、
  最多两次请求与可能费用；本地模板路径（非数学）不调用模型、无需授权。
- 授权只覆盖一次生成：确认需要 ``confirm=true`` 且回传预览指纹；内容 / 接收方 / 次数 / 模型任一变化
  都会使指纹失效。一次授权最多两次模型请求；首次未解析出候选题时自动重试一次（同一接收方同一范围），
  仍失败或题量不足由本地模板补足；重试不换接收方、不扩大资料范围、不超授权次数。未授权不发送。
- 幂等：同 ``submissionId`` 重放返回原任务；同来源同操作同输入版本的有结果 / 在途任务被重复提交时复用；
  ``newVersion=true`` 才创建新版本并分配新标识，必须使用未被使用过的新授权。旧任务晚到只标记被取代，
  不覆盖新版本结果、不改变采用标记；只有最新已完成任务可被采用。
- 调度：复用上游 ``Scheduler``（默认并行 3、运行+等待 15）；排队可见队列位置，取消排队任务不发送请求，
  取消运行中任务不再重试；提交时队列已满不留半成品任务，前端保留输入。
- 结果先保存在任务文档中再完成并可轻提示；通知确认幂等，至多提示一次；查询失败不改变任务状态、不触发重试。
"""
from __future__ import annotations

import asyncio
import base64
import hashlib
import json
import logging
import threading
from datetime import datetime
from typing import Any
from uuid import uuid4

import httpx
from fastapi import APIRouter, Request
from starlette.responses import JSONResponse

from .contracts import (
    Round2Conflict,
    Round2Error,
    Round2Forbidden,
    Round2Invalid,
    Round2NotFound,
    Round2Unavailable,
    iso,
    new_id,
    parse_iso,
    require_bool,
    require_id,
    require_text,
    utcnow,
    valid_id,
)
from .http import read_json
from .. import learning_coach as coach_loop
from .. import variant_ai
from ..agent import EMPTY_ANSWER_ERROR, AgentError, Generation, PracticeJob, generate
from ..learning_coach import CoachError
from ..providers import Provider
from ..workspace import Workspace

logger = logging.getLogger(__name__)

KIND_TASK = 'r2_task'
KIND_AUTH = 'r2_authorization'
KIND_FOCUS = 'r2_task_focus'
KIND_WAITER = 'r2_task_waiter'

OPERATION_VARIANT = 'variant'
MAX_ATTEMPTS = 2
AUTH_TTL_SECONDS = 600
ACTIVE_STATES = ('queued', 'running')
TERMINAL_STATES = ('completed', 'failed', 'cancelled')
MAX_SUBMISSION_ID = 96
MAX_WAITER_NOTE = 200
WAITER_STATES = ('waiting', 'released', 'paused', 'cancelled')
WAITER_PENDING = ('waiting', 'paused')
_WAITER_LOCK = threading.Lock()

# 发送前说明里的固定提示文案。
NOTICE_LOCAL = '本题型使用本地模板生成，不调用模型，不产生费用。'
NOTICE_COST = '本次生成最多向该接收方发送 2 次模型请求，两次均可能产生费用。'
NOTICE_RETRY = '仅当首次未解析出候选题时自动重试一次：仍发给同一接收方、使用相同资料范围，无需再次确认，不增加请求次数上限。'
NOTICE_DATA = '只发送上方列出的资料；不发送本地学习档案、其他错题、图片、账户信息或密钥。'
NOTICE_FALLBACK = '重试后仍失败或题量不足时，由本地模板补足；未解析出候选题时自动重试不额外计费提示。'
MESSAGE_AUTH_REQUIRED = '本次生成尚未获得授权，请先查看发送说明并确认授权。'
MESSAGE_AUTH_MISMATCH = '本次授权对应的资料、接收方或数量已变化，请重新查看发送说明并授权。'
MESSAGE_AUTH_EXPIRED = '本次授权已失效，请重新查看发送说明并授权。'
MESSAGE_AUTH_USED = '本次授权已用于其他生成；生成新版请重新确认授权。'
MESSAGE_QUEUE_FULL = '当前生成任务较多，请稍后重试；你的输入已保留。'


# ---------------------------------------------------------------------------
# 来源、范围、指纹
# ---------------------------------------------------------------------------
def _clean_source(body: dict) -> dict:
    source = {}
    for key in ('mistakeId', 'knowledge', 'topic', 'errorType'):
        value = body.get(key, '')
        if value is None:
            value = ''
        if not isinstance(value, str):
            raise Round2Invalid()
        source[key] = value.strip()
    count = body.get('count', coach_loop.VARIANT_COUNT)
    if isinstance(count, bool) or not isinstance(count, int):
        raise Round2Invalid()
    source['count'] = count
    return source


def _brief(runtime: dict, body: dict) -> dict:
    source = _clean_source(body)
    workspace = runtime['workspace']
    try:
        return coach_loop.variant_brief(
            workspace.root, mistake_id=source['mistakeId'], knowledge=source['knowledge'],
            topic=source['topic'], error_type=source['errorType'], count=source['count'])
    except CoachError:
        raise
    except OSError as exc:
        raise Round2Unavailable() from exc


def _source_view(brief: dict) -> dict:
    return {
        'mistakeId': brief.get('mistakeId', ''),
        'knowledge': brief.get('knowledge', ''),
        'topic': brief.get('topic', ''),
        'errorType': brief.get('errorType', ''),
        'subject': brief.get('subject', ''),
        'count': brief.get('count', coach_loop.VARIANT_COUNT),
    }


def _source_key(brief: dict) -> str:
    mistake_id = brief.get('mistakeId', '')
    if mistake_id:
        return 'mistake:' + str(mistake_id)
    raw = '|'.join(str(brief.get(key, '')) for key in ('knowledge', 'topic', 'errorType'))
    return 'concept:' + hashlib.sha256(raw.encode('utf-8')).hexdigest()[:16]


def _input_version(brief: dict) -> str:
    material = {key: brief.get(key, '') for key in
                ('mistakeId', 'knowledge', 'topic', 'errorType', 'count', 'question', 'correctAnswer', 'aiSupported')}
    material['concept'] = brief.get('concept') or {}
    raw = json.dumps(material, ensure_ascii=False, sort_keys=True, separators=(',', ':'))
    return 'iv_' + hashlib.sha256(raw.encode('utf-8')).hexdigest()[:24]


def _dedupe_key(source_key: str, input_version: str) -> str:
    return hashlib.sha256(f'variant|{source_key}|{input_version}'.encode('utf-8')).hexdigest()[:32]


def _focus_id(source_key: str) -> str:
    return 'tf_' + hashlib.sha256(source_key.encode('utf-8')).hexdigest()[:24]


def _scope_fields(brief: dict) -> list[dict]:
    """与 ``variant_ai.build_prompt`` 实际发送内容一一对应。"""
    concept = brief.get('concept') or {}
    knowledge = brief.get('knowledge', '')
    fields = [
        {'key': 'knowledge', 'label': '知识点', 'value': knowledge},
        {'key': 'topic', 'label': '主题', 'value': brief.get('topic', '') or knowledge},
    ]
    if brief.get('errorType'):
        fields.append({'key': 'errorType', 'label': '学生易错类型', 'value': brief['errorType']})
    if concept.get('summary'):
        fields.append({'key': 'conceptSummary', 'label': '知识要点', 'value': concept['summary']})
    if concept.get('keyPoints'):
        fields.append({'key': 'keyPoints', 'label': '关键方法',
                       'value': '；'.join(str(point) for point in concept['keyPoints'][:4])})
    diagnosed = brief.get('origin') == 'diagnosis'
    if brief.get('question'):
        fields.append({'key': 'question', 'label': '诊断题目' if diagnosed else '源错题题干',
                       'value': brief['question']})
        if brief.get('correctAnswer'):
            fields.append({'key': 'correctAnswer', 'label': '诊断参考答案' if diagnosed else '源错题正确答案',
                           'value': brief['correctAnswer']})
    fields.append({'key': 'count', 'label': '题目数量', 'value': str(brief.get('count', coach_loop.VARIANT_COUNT))})
    return fields


def _fingerprint(brief: dict, recipient: dict, effort: str, dependency: dict | None = None) -> str:
    material = {
        'operation': OPERATION_VARIANT,
        'source': _source_view(brief),
        'fields': [(field['key'], field['value']) for field in _scope_fields(brief)],
        'recipient': {'provider': recipient['provider'], 'model': recipient['model'],
                      'endpoint': recipient['endpoint']},
        'requestLimit': MAX_ATTEMPTS,
        'effort': effort,
    }
    if dependency is not None:
        # 跨任务依赖：授权同时绑定“等待哪次诊断 / 哪道题”，不能挪用到其他来源。
        material['dependency'] = dependency
    raw = json.dumps(material, ensure_ascii=False, sort_keys=True, separators=(',', ':'))
    return 'vf_' + hashlib.sha256(raw.encode('utf-8')).hexdigest()


def _preview(runtime: dict, brief: dict, dependency: dict | None = None) -> dict:
    ai_supported = bool(brief.get('aiSupported', True))
    recipient = dict(runtime['recipient'])
    fields = _scope_fields(brief)
    source = _source_view(brief)
    source_key = _source_key(brief)
    input_version = _input_version(brief)
    if ai_supported:
        payload = {
            'operation': OPERATION_VARIANT,
            'source': source,
            'sourceKey': source_key,
            'inputVersion': input_version,
            'aiSupported': True,
            'usesModel': True,
            'requiresAuthorization': True,
            'requiresConfirm': True,
            'recipient': recipient,
            'fields': fields,
            'scope': {'fields': fields, 'count': source['count'],
                      'excluded': ['本地学习档案与其他错题', '图片与其他资料', '账户信息与服务商密钥']},
            'requestLimit': MAX_ATTEMPTS,
            'maxRequests': MAX_ATTEMPTS,
            'costNotice': NOTICE_COST,
            'dataNotice': NOTICE_DATA,
            'retryNotice': NOTICE_RETRY,
            'fallbackNotice': NOTICE_FALLBACK,
            'fingerprint': _fingerprint(brief, recipient, runtime['effort'], dependency),
            'expiresInSeconds': AUTH_TTL_SECONDS,
            'model': runtime['modelId'],
            'effort': runtime['effort'],
        }
    else:
        payload = {
            'operation': OPERATION_VARIANT,
            'source': source,
            'sourceKey': source_key,
            'inputVersion': input_version,
            'aiSupported': False,
            'usesModel': False,
            'requiresAuthorization': False,
            'requiresConfirm': False,
            'recipient': None,
            'fields': [],
            'scope': {'fields': [], 'count': source['count'], 'excluded': []},
            'requestLimit': 0,
            'maxRequests': 0,
            'costNotice': NOTICE_LOCAL,
            'dataNotice': '本题型全部在本地生成，不向任何接收方发送资料。',
            'retryNotice': '',
            'fallbackNotice': '',
            'fingerprint': '',
            'expiresInSeconds': 0,
            'model': runtime['modelId'],
            'effort': runtime['effort'],
        }
    if dependency is not None:
        payload['dependency'] = dependency
    return payload


# ---------------------------------------------------------------------------
# 预览与授权
# ---------------------------------------------------------------------------
def preview_variant(runtime: dict, body: dict, scheduler=None) -> dict:
    dep = _clean_dependency(body)
    if dep is None:
        brief = _brief(runtime, body)
        return _preview(runtime, brief)
    if dep['mode'] == 'use':
        store = runtime['store']
        task, _version_id = _resolve_used_version(store, dep)
        return {
            'operation': OPERATION_VARIANT, 'usesModel': False, 'requiresAuthorization': False,
            'requiresConfirm': False, 'alreadyReady': True, 'fingerprint': '',
            'source': task.get('source', {}), 'sourceKey': task.get('sourceKey', ''),
            'inputVersion': task.get('inputVersion', ''), 'recipient': None, 'fields': [],
            'scope': {'fields': [], 'count': int((task.get('source') or {}).get('count') or 0), 'excluded': []},
            'requestLimit': 0, 'maxRequests': 0, 'costNotice': '', 'dataNotice': '', 'retryNotice': '',
            'fallbackNotice': '', 'expiresInSeconds': 0, 'model': runtime.get('modelId', ''),
            'effort': runtime.get('effort', ''), 'dependency': _dep_binding(dep),
            'usedVersion': _used_version_view(store, task),
        }
    if dep['kind'] == 'task':
        store = runtime['store']
        target = store.get(KIND_TASK, dep['taskId'])
        if target is None or target.get('operation') != OPERATION_VARIANT:
            raise Round2Conflict('所选任务已不可用，请重新选择。', code='dependency_unavailable')
        brief = _brief(runtime, body)
        if target.get('sourceKey') != _source_key(brief):
            raise Round2Conflict('所选任务与本次变式来源不同，请重新选择。', code='dependency_mismatch')
        return {
            'operation': OPERATION_VARIANT, 'usesModel': False, 'requiresAuthorization': False,
            'requiresConfirm': False, 'alreadyReady': target.get('state') == 'completed',
            'fingerprint': '', 'source': _source_view(brief), 'sourceKey': _source_key(brief),
            'inputVersion': _input_version(brief), 'recipient': None, 'fields': [],
            'scope': {'fields': [], 'count': brief.get('count', coach_loop.VARIANT_COUNT), 'excluded': []},
            'requestLimit': 0, 'maxRequests': 0, 'costNotice': '', 'dataNotice': '', 'retryNotice': '',
            'fallbackNotice': '', 'expiresInSeconds': 0, 'model': runtime.get('modelId', ''),
            'effort': runtime.get('effort', ''), 'dependency': _dep_binding(dep),
            'waitingFor': {'kind': 'task', 'taskId': target['id'],
                           'version': int(target.get('version') or 1),
                           'state': target.get('state', ''), 'title': target.get('title', '')},
        }
    brief, job, _question, _item = _diagnosis_brief_for(runtime, dep, body, scheduler)
    payload = _preview(runtime, brief, dependency=_dep_binding(dep))
    payload['waitingFor'] = {'kind': 'diagnosis', 'jobId': dep['jobId'], 'itemId': dep['itemId'],
                             'state': getattr(job, 'state', '')}
    return payload


def _auth_view(doc: dict, moment: datetime | None = None) -> dict:
    now = moment or utcnow()
    expires = parse_iso(doc.get('expiresAt'))
    used = int(doc.get('requestsUsed') or 0)
    limit = int(doc.get('maxRequests') or MAX_ATTEMPTS)
    state = doc.get('state', 'granted')
    if state == 'granted' and (expires is None or expires <= now):
        state = 'expired'
    if state == 'granted' and doc.get('taskIds'):
        state = 'used'
    return {
        'authorizationId': doc['id'],
        'operation': doc.get('operation', OPERATION_VARIANT),
        'state': state,
        'sourceKey': doc.get('sourceKey', ''),
        'inputVersion': doc.get('inputVersion', ''),
        'fingerprint': doc.get('fingerprint', ''),
        'recipient': doc.get('recipient'),
        'fields': doc.get('fields', []),
        'requestLimit': limit,
        'requestsUsed': used,
        'remaining': max(0, limit - used),
        'taskIds': list(doc.get('taskIds') or []),
        'createdAt': doc.get('createdAt', ''),
        'expiresAt': doc.get('expiresAt', ''),
        'costNotice': doc.get('costNotice', ''),
        'dataNotice': doc.get('dataNotice', ''),
    }


def authorize_variant(runtime: dict, body: dict, moment: datetime | None = None, scheduler=None) -> dict:
    now = moment or utcnow()
    dep = _clean_dependency(body)
    dependency = None
    if dep is None:
        brief = _brief(runtime, body)
    elif dep['mode'] == 'wait' and dep['kind'] == 'diagnosis':
        # 仅“等待本次诊断”的变式生成会在诊断完成后自动发起一次模型请求，需要预先授权；
        # 授权指纹同时绑定诊断任务与题目，等待本身不发送任何资料。
        brief, _job, _question, _item = _diagnosis_brief_for(runtime, dep, body, scheduler)
        dependency = _dep_binding(dep)
    else:
        raise Round2Conflict('该请求使用已有结果或只等待已有任务，无需重新发送或授权。',
                             code='authorization_not_required')
    preview = _preview(runtime, brief, dependency=dependency)
    if dependency is not None:
        # 与预览接口保持一致：授权确认页同样需要展示所等待诊断作业的当前状态。
        preview['waitingFor'] = {'kind': 'diagnosis', 'jobId': dep['jobId'], 'itemId': dep['itemId'],
                                 'state': getattr(_job, 'state', '')}
    store = runtime['store']
    if not preview['requiresAuthorization']:
        return {'authorized': False, 'requiresAuthorization': False, 'authorizationId': None,
                'message': NOTICE_LOCAL, 'preview': preview}
    if body.get('confirm') is not True:
        raise Round2Conflict('尚未确认本次生成授权；未创建授权，也不会发送任何资料。', code='confirmation_required')
    fingerprint = body.get('fingerprint')
    if not isinstance(fingerprint, str) or not fingerprint:
        raise Round2Invalid()
    if fingerprint != preview['fingerprint']:
        raise Round2Conflict('授权内容与当前资料、接收方或数量不一致，请重新查看发送说明。', code='fingerprint_mismatch')
    doc = {
        'id': new_id('ra'),
        'operation': OPERATION_VARIANT,
        'state': 'granted',
        'owner': {'username': store.username, 'role': store.role},
        'sourceKey': preview['sourceKey'],
        'inputVersion': preview['inputVersion'],
        'fingerprint': preview['fingerprint'],
        'recipient': preview['recipient'],
        'fields': preview['fields'],
        'costNotice': preview['costNotice'],
        'dataNotice': preview['dataNotice'],
        'retryNotice': preview['retryNotice'],
        'maxRequests': MAX_ATTEMPTS,
        'requestsUsed': 0,
        'taskIds': [],
        'createdAt': iso(now),
        'updatedAt': iso(now),
        'expiresAt': iso(now.replace(microsecond=0) + _seconds(AUTH_TTL_SECONDS)),
        'confirmedAt': iso(now),
    }
    if dependency is not None:
        doc['dependency'] = dependency
    with store.transaction():
        store.put(KIND_AUTH, doc['id'], doc)
    response = {
        'authorized': True,
        'requiresAuthorization': True,
        'authorizationId': doc['id'],
        'operation': OPERATION_VARIANT,
        'recipient': doc['recipient'],
        'fields': doc['fields'],
        'requestLimit': MAX_ATTEMPTS,
        'requestsUsed': 0,
        'costNotice': doc['costNotice'],
        'dataNotice': doc['dataNotice'],
        'retryNotice': doc['retryNotice'],
        'preview': preview,
        'expiresAt': doc['expiresAt'],
    }
    if dependency is not None:
        response['dependency'] = dependency
    return response


def _seconds(seconds: int):
    from datetime import timedelta
    return timedelta(seconds=seconds)


# ---------------------------------------------------------------------------
# 任务文档 / 视图
# ---------------------------------------------------------------------------
def _queue_info(scheduler, job) -> tuple[int, bool]:
    if scheduler is None or job is None or job.finished is not None or job.state != 'queued':
        return 0, False
    queued = [item for item in scheduler.jobs.values() if item.finished is None and item.state == 'queued']
    try:
        return queued.index(job) + 1, True
    except ValueError:
        return 0, False


def _task_view(store, task: dict, scheduler=None, focus: dict | None = None, *, include_stale_result: bool = True) -> dict:
    task = dict(task)
    source_key = task.get('sourceKey', '')
    if focus is None:
        focus = store.get(KIND_FOCUS, _focus_id(source_key)) or {}
    job = None
    if scheduler is not None and task.get('jobId'):
        job = scheduler.jobs.get(task['jobId'])
    state = task.get('state', 'queued')
    if (job is not None and job.finished is None and job.state in ACTIVE_STATES
            and state in ACTIVE_STATES):
        # 只要任务控制器已把终态（完成 / 失败 / 取消）写入存储，就以存储为准；
        # 调度器的内存状态可能稍后才收尾，不能把刚落盘的终态短暂显示成“运行中”。
        state = job.state
    queue_position, waiting = _queue_info(scheduler, job)
    is_current = focus.get('latestTaskId') == task['id']
    stale = bool(task.get('stale')) or (state in TERMINAL_STATES and not is_current)
    attempts = list(task.get('attempts') or [])
    model_calls = sum(1 for item in attempts if item.get('startedAt'))
    view = {
        'id': task['id'],
        'operation': task.get('operation', OPERATION_VARIANT),
        'title': task.get('title', ''),
        'state': state,
        'source': task.get('source', {}),
        'sourceKey': source_key,
        'inputVersion': task.get('inputVersion', ''),
        'version': int(task.get('version') or 1),
        'submissionId': task.get('submissionId', ''),
        'jobId': task.get('jobId', ''),
        'authorizationId': task.get('authorizationId', ''),
        'provider': task.get('provider'),
        'requestLimit': int(task.get('requestLimit') or 0),
        'attempts': attempts,
        'modelCalls': model_calls,
        'error': task.get('error', '') if state == 'failed' else '',
        'queuePosition': queue_position,
        'waiting': waiting,
        'current': is_current,
        'stale': stale,
        'supersededBy': task.get('supersededBy', '') if stale else '',
        'adoptable': state == 'completed' and is_current and not stale,
        'adopted': focus.get('adoptedTaskId') == task['id'],
        'adoptedVersion': focus.get('adoptedVersion') if focus.get('adoptedTaskId') == task['id'] else 0,
        'notified': bool(task.get('notified')),
        'notifiedAt': task.get('notifiedAt', ''),
        'notifyCount': int(task.get('notifyCount') or 0),
        'createdAt': task.get('createdAt', ''),
        'updatedAt': task.get('updatedAt', ''),
        'finishedAt': task.get('finishedAt', ''),
        'startedAt': task.get('startedAt', ''),
        'variantSessionId': task.get('variantSessionId', ''),
        'dependency': task.get('dependency') or None,
        'waiterId': task.get('waiterId', ''),
    }
    result = task.get('result') if state == 'completed' and isinstance(task.get('result'), dict) else None
    result_current = state == 'completed' and not stale and focus.get('latestResultTaskId') == task['id']
    view['resultCurrent'] = result_current
    if result is not None and (include_stale_result or result_current):
        view['result'] = result
    return view


def _focus_view(focus: dict) -> dict:
    return {
        'id': focus.get('id', ''),
        'sourceKey': focus.get('sourceKey', ''),
        'operation': focus.get('operation', OPERATION_VARIANT),
        'latestTaskId': focus.get('latestTaskId', ''),
        'latestVersion': int(focus.get('latestVersion') or 0),
        'latestResultTaskId': focus.get('latestResultTaskId', ''),
        'latestResultVersion': int(focus.get('latestResultVersion') or 0),
        'previousResultTaskId': focus.get('previousResultTaskId', ''),
        'adoptedTaskId': focus.get('adoptedTaskId', ''),
        'adoptedVersion': int(focus.get('adoptedVersion') or 0),
        'updatedAt': focus.get('updatedAt', ''),
    }


# ---------------------------------------------------------------------------
# 跨任务依赖：等待本次诊断 / 等待指定任务版本 / 使用已有版本
# ---------------------------------------------------------------------------
def _clean_dependency(body: dict) -> dict | None:
    """校验并归一化 ``dependency``（兼容旧名 ``dependsOn``）；缺省表示普通生成。"""
    raw = body.get('dependency')
    if raw is None:
        raw = body.get('dependsOn')
    if raw is None:
        return None
    if not isinstance(raw, dict):
        raise Round2Invalid()
    mode = raw.get('mode', '')
    if mode == 'use':
        kind = raw.get('kind', 'version')
        if kind != 'version':
            raise Round2Invalid()
        task_id = raw.get('taskId', '')
        if not isinstance(task_id, str) or not valid_id(task_id):
            raise Round2Invalid()
        version_id = raw.get('versionId', '')
        if version_id is None:
            version_id = ''
        if not isinstance(version_id, str) or (version_id.strip() and not valid_id(version_id.strip())):
            raise Round2Invalid()
        return {'mode': 'use', 'kind': 'version', 'taskId': task_id, 'versionId': version_id.strip()}
    if mode == 'wait':
        kind = raw.get('kind', '')
        if kind == 'diagnosis':
            job_id = raw.get('jobId', '')
            item_id = raw.get('itemId')
            if not isinstance(job_id, str) or not valid_id(job_id):
                raise Round2Invalid()
            if isinstance(item_id, bool) or not isinstance(item_id, int) or not 0 <= item_id <= 100000:
                raise Round2Invalid()
            return {'mode': 'wait', 'kind': 'diagnosis', 'jobId': job_id, 'itemId': item_id}
        if kind == 'task':
            task_id = raw.get('taskId', '')
            if not isinstance(task_id, str) or not valid_id(task_id):
                raise Round2Invalid()
            return {'mode': 'wait', 'kind': 'task', 'taskId': task_id}
        raise Round2Invalid()
    raise Round2Invalid()


def _dep_binding(dep: dict) -> dict:
    """写入指纹 / 任务 / waiter 的紧凑依赖绑定（参与授权指纹）。"""
    if dep['mode'] == 'use':
        return {'mode': 'use', 'kind': 'version', 'taskId': dep['taskId'], 'versionId': dep.get('versionId', '')}
    if dep['kind'] == 'diagnosis':
        return {'mode': 'wait', 'kind': 'diagnosis', 'jobId': dep['jobId'], 'itemId': dep['itemId']}
    return {'mode': 'wait', 'kind': 'task', 'taskId': dep['taskId']}


def _clean_submission(body: dict) -> tuple[str, bool]:
    submission_id = body.get('submissionId', '')
    if submission_id is None:
        submission_id = ''
    if not isinstance(submission_id, str):
        raise Round2Invalid()
    submission_id = submission_id.strip()
    if submission_id and not valid_id(submission_id):
        raise Round2Invalid()
    new_version = body.get('newVersion', False)
    if new_version is None:
        new_version = False
    if not isinstance(new_version, bool):
        raise Round2Invalid()
    return submission_id, new_version


def _diagnosis_job(scheduler, job_id: str, username: str | None = None):
    """只有当前账户的“诊断”练习作业可以作为依赖来源。"""
    if scheduler is None or not job_id:
        return None
    jobs = getattr(scheduler, 'jobs', None) or {}
    job = jobs.get(job_id)
    if job is None:
        return None
    practice = getattr(job, 'practice', None)
    if practice is None or getattr(practice, 'kind', '') != 'diagnose':
        return None
    owner = getattr(job, 'owner', None)
    if username is not None and owner and owner != username:
        return None
    return job


def _diagnosis_question(job, item_id: int) -> dict | None:
    practice = getattr(job, 'practice', None)
    payload = getattr(practice, 'payload', None) or {}
    questions = payload.get('questions') or []
    for question in questions:
        if isinstance(question, dict) and question.get('id') == item_id:
            return question
    return None


def _diagnosis_check(job, item_id: int) -> str:
    """返回 ``pending`` 或 ``ready``；诊断失败 / 题号无效 / 该题正确时抛出固定冲突。"""
    state = getattr(job, 'state', '')
    if state in ACTIVE_STATES:
        return 'pending'
    if state == 'completed':
        result = getattr(getattr(job, 'practice', None), 'result', None)
        items = result.get('items') if isinstance(result, dict) else None
        item = next((it for it in (items or []) if isinstance(it, dict) and it.get('id') == item_id), None)
        if item is None:
            raise Round2Conflict('本次诊断未包含所选题目，请重新选择。', code='dependency_invalid')
        if item.get('verdict') == 'correct':
            raise Round2Conflict('本次诊断该题作答正确，无需变式训练。', code='diagnosis_item_correct')
        return 'ready'
    raise Round2Conflict('本次诊断未完成，未发起变式生成；请重新选择。', code='dependency_failed')


def _diagnosis_brief_for(runtime: dict, dep: dict, body: dict, scheduler) -> tuple[dict, Any, dict, dict | None]:
    """由诊断作业中已保存的题目构造变式 brief；材料范围只含题目/知识点/参考答案。"""
    count = _clean_source(body)['count']
    job = _diagnosis_job(scheduler, dep['jobId'], runtime.get('username'))
    if job is None:
        raise Round2Conflict('本次诊断已不可用，请重新选择。', code='dependency_unavailable')
    question = _diagnosis_question(job, dep['itemId'])
    if question is None:
        raise Round2Conflict('本次诊断未包含所选题目，请重新选择。', code='dependency_invalid')
    _state = _diagnosis_check(job, dep['itemId'])
    try:
        brief = coach_loop.diagnosis_variant_brief(question, count)
    except CoachError as exc:
        raise Round2Invalid(str(exc)) from exc
    return brief, job, question, None


def _version_usable(store, task: dict) -> bool:
    """已有版本可被使用：已采用，或仍是当前最新有效结果。"""
    if task.get('state') != 'completed' or not isinstance(task.get('result'), dict):
        return False
    focus = store.get(KIND_FOCUS, _focus_id(task.get('sourceKey', ''))) or {}
    if focus.get('adoptedTaskId') == task['id']:
        return True
    return bool(not task.get('stale') and focus.get('latestResultTaskId') == task['id'])


def _used_version_view(store, task: dict) -> dict:
    focus = store.get(KIND_FOCUS, _focus_id(task.get('sourceKey', ''))) or {}
    version = int(task.get('version') or 1)
    return {
        'taskId': task['id'],
        'version': version,
        'versionId': f'v:{task["id"]}:{version}',
        'adopted': focus.get('adoptedTaskId') == task['id'],
        'current': bool(not task.get('stale') and focus.get('latestResultTaskId') == task['id']),
        'finishedAt': task.get('finishedAt', ''),
    }


def _resolve_used_version(store, dep: dict) -> tuple[dict, str]:
    task = store.get(KIND_TASK, dep['taskId'])
    if task is None or task.get('operation') != OPERATION_VARIANT:
        raise Round2Conflict('所选版本已不可用，请重新选择。', code='dependency_invalid')
    version_id = f'v:{task["id"]}:{int(task.get("version") or 1)}'
    if dep.get('versionId') and dep['versionId'] != version_id:
        raise Round2Conflict('所选版本已变化，请重新选择要使用的版本。', code='dependency_invalid')
    if task.get('state') != 'completed' or not isinstance(task.get('result'), dict):
        raise Round2Conflict('所选版本尚未生成完成，请选择等待它或使用其他版本。', code='dependency_not_ready')
    if not _version_usable(store, task):
        raise Round2Conflict('所选版本已被更新版本取代，请重新选择要使用的版本。', code='dependency_invalid')
    return task, version_id


def _use_version_result(runtime: dict, dep: dict) -> dict:
    store = runtime['store']
    task, version_id = _resolve_used_version(store, dep)
    return {
        'task': _task_view(store, task, None), 'job': None, 'reused': True, 'waiting': False,
        'usedVersion': _used_version_view(store, task),
        'dependency': {'mode': 'use', 'kind': 'version', 'taskId': task['id'], 'versionId': version_id},
    }


def _wait_task_source(runtime: dict, dep: dict, body: dict) -> tuple[dict, dict]:
    store = runtime['store']
    target = store.get(KIND_TASK, dep['taskId'])
    if target is None or target.get('operation') != OPERATION_VARIANT:
        raise Round2Conflict('所选任务已不可用，请重新选择。', code='dependency_unavailable')
    brief = _brief(runtime, body)
    if target.get('sourceKey') != _source_key(brief):
        raise Round2Conflict('所选任务与本次变式来源不同，请重新选择。', code='dependency_mismatch')
    return target, brief


def _encode_runtime(runtime: dict) -> dict:
    """等待期间暂存发起上下文（加密存储）；释放或终止后立即清空，不长期保留密钥。"""
    provider = runtime['provider']
    options = runtime['options']
    return {
        'provider': {'kind': provider.kind,
                     'key': base64.b64encode(bytes(provider.key)).decode('ascii'),
                     'base_url': provider.base_url},
        'options': {'model': options.model, 'effort': options.effort,
                    'max_tokens': options.max_tokens, 'context_window': options.context_window},
        'modelId': runtime['modelId'], 'effort': runtime['effort'],
        'recipient': dict(runtime['recipient']),
        'username': runtime.get('username') or '',
    }


def _decode_runtime(store, waiter: dict) -> dict:
    data = waiter.get('runtime') or {}
    raw_provider = data.get('provider') or {}
    key = base64.b64decode(raw_provider.get('key', '').encode('ascii')) if raw_provider.get('key') else b''
    provider = Provider(kind=raw_provider.get('kind', ''), key=key, base_url=raw_provider.get('base_url', ''))
    opts = data.get('options') or {}
    options = Generation(opts.get('model', ''), opts.get('effort', ''), opts.get('max_tokens'),
                         opts.get('context_window'))
    workspace = Workspace(store.root, getattr(store, '_salt'))
    return {
        'provider': provider, 'options': options, 'workspace': workspace,
        'recipient': dict(data.get('recipient') or {}), 'modelId': data.get('modelId', ''),
        'effort': data.get('effort', ''), 'username': data.get('username') or store.username,
    }


def _waiter_view(store, waiter: dict, scheduler=None) -> dict:
    task_id = waiter.get('taskId', '')
    task = store.get(KIND_TASK, task_id) if task_id else None
    ready = bool(task is not None and task.get('state') == 'completed' and isinstance(task.get('result'), dict))
    adopted = current = False
    if task is not None:
        focus = store.get(KIND_FOCUS, _focus_id(task.get('sourceKey', ''))) or {}
        adopted = focus.get('adoptedTaskId') == task['id']
        current = bool(task.get('state') == 'completed' and not task.get('stale')
                       and focus.get('latestResultTaskId') == task['id'])
    return {
        'id': waiter['id'],
        'operation': waiter.get('operation', OPERATION_VARIANT),
        'state': waiter.get('state', 'waiting'),
        'mode': waiter.get('mode', 'wait'),
        'target': dict(waiter.get('target') or {}),
        'title': waiter.get('title', ''),
        'source': waiter.get('source', {}),
        'sourceKey': waiter.get('sourceKey', ''),
        'count': int(waiter.get('count') or 0),
        'newVersion': bool(waiter.get('newVersion')),
        'reason': waiter.get('reason', ''),
        'authorizationId': waiter.get('authorizationId', ''),
        'taskId': task_id,
        'version': int(waiter.get('version') or 0),
        'versionId': waiter.get('versionId', ''),
        'resultReady': ready,
        'resultCurrent': current,
        'adopted': adopted,
        'createdAt': waiter.get('createdAt', ''),
        'updatedAt': waiter.get('updatedAt', ''),
        'releasedAt': waiter.get('releasedAt', ''),
        'cancelledAt': waiter.get('cancelledAt', ''),
        'lastAttemptAt': waiter.get('lastAttemptAt', ''),
    }


def _waiter_response(store, waiter: dict, scheduler, *, reused: bool) -> dict:
    target = dict(waiter.get('target') or {})
    return {
        'task': None, 'job': None, 'reused': bool(reused), 'waiting': True,
        'waiter': _waiter_view(store, waiter, scheduler),
        'dependency': dict(target, mode='wait'),
    }


def _task_and_job(store, scheduler, task: dict, *, reused: bool, **extra) -> dict:
    job = scheduler.jobs.get(task.get('jobId', '')) if (
        scheduler is not None and task.get('jobId')) else None
    if reused and job is not None and job.finished is None:
        fresh = store.get(KIND_TASK, task['id'])
        if fresh is not None:
            task = fresh
    payload = {'task': _task_view(store, task, scheduler),
               'job': job.view() if job is not None else None,
               'reused': bool(reused), 'waiting': False}
    payload.update(extra)
    return payload


def _resume_waiter(store, scheduler, waiter: dict) -> dict | None:
    state = waiter.get('state', 'waiting')
    if state == 'released':
        task = store.get(KIND_TASK, waiter.get('taskId', '')) if waiter.get('taskId') else None
        if task is None:
            return None
        return _task_and_job(store, scheduler, task, reused=True,
                             waiter=_waiter_view(store, waiter, scheduler))
    if state == 'cancelled':
        return {'task': None, 'job': None, 'reused': True, 'waiting': False,
                'waiter': _waiter_view(store, waiter, scheduler), 'cancelled': True}
    return _waiter_response(store, waiter, scheduler, reused=True)


def _unbind_waiter_auth(store, waiter: dict, now_iso: str) -> None:
    """解绑等待占用的授权：授权回到未使用（或过期）状态，不消耗请求次数。"""
    auth_id = waiter.get('authorizationId', '')
    if not auth_id:
        return
    with store.transaction():
        auth = store.get(KIND_AUTH, auth_id)
        if auth is None:
            return
        if list(auth.get('taskIds') or []) != [waiter['id']] and auth.get('waiterId') != waiter['id']:
            return
        updated = dict(auth)
        if list(updated.get('taskIds') or []) == [waiter['id']]:
            updated['taskIds'] = []
        if updated.get('waiterId') == waiter['id']:
            updated['waiterId'] = ''
        updated['updatedAt'] = now_iso
        store.put(KIND_AUTH, auth_id, updated)


def _waiter_auth_error(auth: dict | None, preview: dict, waiter_id: str, now: datetime) -> str:
    """校验等待中的授权仍可用于这次生成；返回空串表示可用，否则返回可展示原因。"""
    if auth is None:
        return '本次变式生成的授权已失效，未发送模型请求；请重新选择并授权。'
    expires = parse_iso(auth.get('expiresAt'))
    recipient = preview.get('recipient') or {}
    stored = auth.get('recipient') or {}
    if (auth.get('state') != 'granted' or expires is None or expires <= now
            or auth.get('fingerprint') != preview.get('fingerprint')
            or auth.get('inputVersion') != preview.get('inputVersion')
            or auth.get('sourceKey') != preview.get('sourceKey')
            or stored.get('provider') != recipient.get('provider')
            or stored.get('model') != recipient.get('model')
            or stored.get('endpoint') != recipient.get('endpoint')):
        return '本次变式生成的授权已失效，未发送模型请求；请重新选择并授权。'
    if list(auth.get('taskIds') or []) != [waiter_id]:
        return '本次授权已用于其他生成，未发送模型请求；请重新选择并授权。'
    if int(auth.get('requestsUsed') or 0) >= int(auth.get('maxRequests') or MAX_ATTEMPTS):
        return '本次授权的请求次数已用完，未发送模型请求；请重新选择并授权。'
    return ''


def _pause_waiter(store, waiter: dict, reason: str, now_iso: str, **extra) -> dict:
    with store.transaction():
        current = store.get(KIND_WAITER, waiter['id']) or waiter
        if current.get('state') != 'waiting':
            return current
        updated = dict(current)
        updated.update({'state': 'paused',
                        'reason': (str(reason) or '无法继续等待，请重新选择。')[:MAX_WAITER_NOTE],
                        'runtime': None, 'updatedAt': now_iso, 'lastAttemptAt': now_iso})
        updated.update(extra)
        store.put(KIND_WAITER, waiter['id'], updated)
        _unbind_waiter_auth(store, updated, now_iso)
        return updated


def _waiter_title(dep: dict, brief: dict, target: dict | None = None) -> str:
    if dep['kind'] == 'diagnosis':
        return f"{brief.get('knowledge') or '诊断题目'} · 等待本次诊断后生成变式"[:120]
    version = int((target or {}).get('version') or 1)
    return f"等待第 {version} 版：{(target or {}).get('title') or '变式任务'}"[:120]


def _submit_wait(runtime: dict, body: dict, dep: dict, brief: dict, preview: dict | None,
                 scheduler, *, target: dict | None = None) -> dict:
    """创建（或复用）等待记录；诊断等待在此占用本次授权，但不会发送任何资料。"""
    store = runtime['store']
    submission_id, new_version = _clean_submission(body)
    source = _source_view(brief)
    source_key = _source_key(brief)
    input_version = _input_version(brief)
    count = int(brief.get('count') or 0)
    now = utcnow()
    now_iso = iso(now)
    if dep['kind'] == 'diagnosis':
        target_doc = {'kind': 'diagnosis', 'jobId': dep['jobId'], 'itemId': dep['itemId']}
    else:
        target_doc = {'kind': 'task', 'taskId': dep['taskId'], 'version': int((target or {}).get('version') or 1)}
    dedupe_raw = json.dumps({'operation': OPERATION_VARIANT, 'mode': 'wait', 'target': target_doc,
                             'sourceKey': source_key, 'count': count, 'newVersion': new_version},
                            ensure_ascii=False, sort_keys=True, separators=(',', ':'))
    dedupe = 'wd_' + hashlib.sha256(dedupe_raw.encode('utf-8')).hexdigest()[:32]
    with _WAITER_LOCK:
        with store.transaction():
            waiters = store.list(KIND_WAITER)
            if submission_id:
                existing = next((item for item in waiters if item.get('submissionId') == submission_id), None)
                if existing is not None:
                    if existing.get('dedupeKey') != dedupe:
                        raise Round2Conflict('提交编号已用于其他任务，请重新提交。', code='submission_reused')
                    resumed = _resume_waiter(store, scheduler, existing)
                    if resumed is not None:
                        return resumed
            if not new_version:
                existing = next((item for item in waiters if item.get('dedupeKey') == dedupe
                                 and item.get('state') in WAITER_PENDING), None)
                if existing is not None:
                    return _waiter_response(store, existing, scheduler, reused=True)
            ai_supported = bool(preview and preview.get('requiresAuthorization'))
            auth_id = ''
            auth_doc = None
            if dep['kind'] == 'diagnosis' and ai_supported:
                raw_auth = body.get('authorizationId', '') or ''
                if not isinstance(raw_auth, str) or (raw_auth and not valid_id(raw_auth)):
                    raise Round2Invalid()
                auth_id = raw_auth
                if not auth_id:
                    raise Round2Conflict(MESSAGE_AUTH_REQUIRED, code='authorization_required')
                auth_doc = store.get(KIND_AUTH, auth_id)
                if auth_doc is None:
                    raise Round2Conflict('授权无效或不属于当前账户，请重新查看发送说明。', code='authorization_invalid')
                expires = parse_iso(auth_doc.get('expiresAt'))
                if auth_doc.get('state') != 'granted' or expires is None or expires <= now:
                    raise Round2Conflict(MESSAGE_AUTH_EXPIRED, code='authorization_expired')
                recipient = preview.get('recipient') or {}
                stored = auth_doc.get('recipient') or {}
                if (auth_doc.get('fingerprint') != preview.get('fingerprint')
                        or auth_doc.get('inputVersion') != preview.get('inputVersion')
                        or auth_doc.get('sourceKey') != preview.get('sourceKey')
                        or stored.get('provider') != recipient.get('provider')
                        or stored.get('model') != recipient.get('model')
                        or stored.get('endpoint') != recipient.get('endpoint')):
                    raise Round2Conflict(MESSAGE_AUTH_MISMATCH, code='authorization_mismatch')
                if auth_doc.get('taskIds'):
                    raise Round2Conflict(MESSAGE_AUTH_USED, code='authorization_used')
                if int(auth_doc.get('requestsUsed') or 0) >= int(auth_doc.get('maxRequests') or MAX_ATTEMPTS):
                    raise Round2Conflict('本次授权的请求次数已用完，请重新授权。', code='authorization_exhausted')
            waiter_id = new_id('rw')
            encoded = _encode_runtime(runtime) if (dep['kind'] == 'diagnosis' and ai_supported) else None
            waiter = {
                'id': waiter_id, 'operation': OPERATION_VARIANT, 'mode': 'wait',
                'owner': {'username': store.username, 'role': store.role},
                'username': runtime.get('username') or '',
                'state': 'waiting', 'reason': '',
                'target': target_doc,
                'title': _waiter_title(dep, brief, target),
                'source': source, 'sourceKey': source_key, 'inputVersion': input_version,
                'count': count, 'newVersion': bool(new_version),
                'submissionId': submission_id, 'dedupeKey': dedupe,
                'aiSupported': ai_supported,
                'authorizationId': auth_id,
                'modelId': runtime.get('modelId', ''), 'effort': runtime.get('effort', ''),
                'fingerprint': (preview or {}).get('fingerprint', ''),
                'recipient': (preview or {}).get('recipient') if ai_supported else None,
                'fields': (preview or {}).get('fields', []) if ai_supported else [],
                'runtime': encoded,
                'taskId': '', 'version': 0, 'versionId': '',
                'attempts': 0,
                'createdAt': now_iso, 'updatedAt': now_iso,
                'releasedAt': '', 'cancelledAt': '', 'lastAttemptAt': '',
            }
            store.put(KIND_WAITER, waiter_id, waiter)
            if auth_doc is not None:
                bound = dict(auth_doc)
                bound['taskIds'] = [waiter_id]
                bound['waiterId'] = waiter_id
                bound['updatedAt'] = now_iso
                store.put(KIND_AUTH, auth_id, bound)
            return _waiter_response(store, waiter, scheduler, reused=False)


def _replay_existing_waiter(store, body: dict, dep: dict, scheduler) -> dict | None:
    """诊断已不可用或不再适用时，同一提交编号 / 同一等待需求仍按幂等重放既有等待（不会自动发送）。"""
    submission_id, new_version = _clean_submission(body)
    target_doc = {'kind': 'diagnosis', 'jobId': dep['jobId'], 'itemId': dep['itemId']}
    count = _clean_source(body)['count']
    with _WAITER_LOCK:
        waiters = store.list(KIND_WAITER)
        if submission_id:
            existing = next((item for item in waiters if item.get('submissionId') == submission_id), None)
            if existing is not None:
                if existing.get('target') != target_doc:
                    raise Round2Conflict('提交编号已用于其他任务，请重新提交。', code='submission_reused')
                resumed = _resume_waiter(store, scheduler, existing)
                if resumed is not None:
                    return resumed
        if not new_version:
            existing = next((item for item in waiters
                             if item.get('target') == target_doc and item.get('mode') == 'wait'
                             and item.get('state') in WAITER_PENDING
                             and int(item.get('count') or 0) == count
                             and bool(item.get('newVersion')) == bool(new_version)), None)
            if existing is not None:
                return _waiter_response(store, existing, scheduler, reused=True)
    return None


def _release_task_waiter(store, scheduler, waiter: dict) -> None:
    target_id = (waiter.get('target') or {}).get('taskId', '')
    target = store.get(KIND_TASK, target_id)
    now_iso = iso()
    if target is None:
        _pause_waiter(store, waiter, '前置任务已不可用，请重新选择。', now_iso)
        return
    state = target.get('state', '')
    if state in ACTIVE_STATES:
        return
    if state == 'completed':
        if not isinstance(target.get('result'), dict) or not _version_usable(store, target):
            _pause_waiter(store, waiter, '该版本已被更新版本取代，请重新选择。', now_iso)
            return
        version = int(target.get('version') or 1)
        with store.transaction():
            updated = dict(waiter)
            updated.update({'state': 'released', 'reason': '', 'taskId': target['id'], 'version': version,
                            'versionId': f'v:{target["id"]}:{version}', 'releasedAt': now_iso,
                            'updatedAt': now_iso, 'runtime': None, 'lastAttemptAt': now_iso})
            store.put(KIND_WAITER, waiter['id'], updated)
        return
    if state == 'failed':
        _pause_waiter(store, waiter, '前置任务失败，未生成后续内容；请重新选择。', now_iso)
        return
    if state == 'cancelled':
        _pause_waiter(store, waiter, '前置任务已取消，未生成后续内容；请重新选择。', now_iso)
        return
    _pause_waiter(store, waiter, '前置任务状态异常，请重新选择。', now_iso)


def _release_diagnosis_waiter(store, scheduler, waiter: dict) -> None:
    """诊断完成且该题需要巩固时，恰好发起一次变式生成；其余结果只暂停并说明原因。"""
    target = waiter.get('target') or {}
    job_id, item_id = target.get('jobId', ''), target.get('itemId')
    now = utcnow()
    now_iso = iso(now)
    job = _diagnosis_job(scheduler, job_id, waiter.get('username') or None)
    if job is None:
        _pause_waiter(store, waiter, '本次诊断已不可用，请重新选择。', now_iso)
        return
    state = getattr(job, 'state', '')
    if state in ACTIVE_STATES:
        return
    if state != 'completed':
        _pause_waiter(store, waiter, '本次诊断未完成，未发起变式生成；请重新选择。', now_iso)
        return
    try:
        _diagnosis_check(job, item_id)
    except Round2Error as exc:
        _pause_waiter(store, waiter, str(exc) or '本次诊断结果不适用，请重新选择。', now_iso)
        return
    question = _diagnosis_question(job, item_id)
    if question is None:
        _pause_waiter(store, waiter, '本次诊断未包含所选题目，请重新选择。', now_iso)
        return
    try:
        brief = coach_loop.diagnosis_variant_brief(question, int(waiter.get('count') or coach_loop.VARIANT_COUNT))
    except CoachError as exc:
        _pause_waiter(store, waiter, str(exc) or '本次诊断结果不适用，请重新选择。', now_iso)
        return
    binding = {'mode': 'wait', 'kind': 'diagnosis', 'jobId': job_id, 'itemId': item_id}
    preview_runtime = {'recipient': waiter.get('recipient') or {}, 'effort': waiter.get('effort', ''),
                       'modelId': waiter.get('modelId', '')}
    preview = _preview(preview_runtime, brief, dependency=binding)
    if waiter.get('aiSupported'):
        auth = store.get(KIND_AUTH, waiter.get('authorizationId', '')) if waiter.get('authorizationId') else None
        if preview.get('fingerprint') != waiter.get('fingerprint'):
            _pause_waiter(store, waiter, '本次变式生成的资料范围已变化，未发送模型请求；请重新选择并授权。', now_iso)
            return
        error = _waiter_auth_error(auth, preview, waiter['id'], now)
        if error:
            _pause_waiter(store, waiter, error, now_iso)
            return
    release_body = {'authorizationId': waiter.get('authorizationId', ''),
                    'submissionId': waiter.get('submissionId', ''),
                    'newVersion': bool(waiter.get('newVersion'))}
    try:
        decision = _reserve_task(store, preview, release_body, now, waiter=waiter, dependency=binding)
    except Round2Error as exc:
        _pause_waiter(store, waiter, str(exc) or '无法继续等待，请重新选择。', now_iso)
        return
    if decision['reused']:
        existing = decision['task']
        if existing.get('state') == 'completed' and not _version_usable(store, existing):
            _pause_waiter(store, waiter, '已有更新的版本，请重新选择。', now_iso)
            return
        # 已有同源任务：无需新的模型请求，解绑等待占用的授权并直接指向该任务。
        with store.transaction():
            _unbind_waiter_auth(store, waiter, now_iso)
            version = int(existing.get('version') or 1)
            updated = dict(waiter)
            updated.update({'state': 'released', 'reason': '', 'taskId': existing['id'], 'version': version,
                            'versionId': f'v:{existing["id"]}:{version}', 'releasedAt': now_iso,
                            'updatedAt': now_iso, 'runtime': None, 'lastAttemptAt': now_iso,
                            'attempts': int(waiter.get('attempts') or 0) + 1})
            store.put(KIND_WAITER, waiter['id'], updated)
        return
    task = decision['task']
    runtime = _decode_runtime(store, waiter)
    try:
        control = VariantRun(store, task, workspace=runtime['workspace'], brief=brief,
                             client=scheduler.client, model_id=runtime['modelId'],
                             recipient=runtime['recipient'], effort=runtime['effort'])
        practice = PracticeJob('variant', brief, runtime['workspace'], control=control)
        scheduler.submit(runtime['provider'], 'practice', '', runtime['options'],
                         owner=waiter.get('username') or None, workspace=None,
                         practice=practice, job_id=task['jobId'])
    except asyncio.QueueFull:
        # 队列已满：撤销预留（授权回到等待占用），保留等待需求，下次轮询再试。
        _discard_reservation(store, task, now)
        with store.transaction():
            current = store.get(KIND_WAITER, waiter['id']) or waiter
            updated = dict(current)
            updated.update({'reason': MESSAGE_QUEUE_FULL, 'lastAttemptAt': now_iso, 'updatedAt': now_iso,
                            'attempts': int(current.get('attempts') or 0) + 1})
            store.put(KIND_WAITER, waiter['id'], updated)
        return
    except Exception:
        logger.exception('Round2 diagnosis-aware variant launch failed.')
        try:
            _discard_reservation(store, task, now)
        except Exception:
            logger.exception('Round2 reservation rollback failed.')
        _pause_waiter(store, waiter, '无法启动生成任务，请稍后重试；你的输入已保留。', now_iso)
        return
    version = int(task.get('version') or 1)
    with store.transaction():
        updated = dict(waiter)
        updated.update({'state': 'released', 'reason': '', 'taskId': task['id'], 'version': version,
                        'versionId': f'v:{task["id"]}:{version}', 'releasedAt': now_iso,
                        'updatedAt': now_iso, 'runtime': None, 'lastAttemptAt': now_iso,
                        'attempts': int(waiter.get('attempts') or 0) + 1})
        store.put(KIND_WAITER, waiter['id'], updated)


def _release_waiters(store, scheduler) -> None:
    """按最新诊断 / 任务状态释放等待（只在事件循环线程调用，才能创建调度任务）。"""
    if scheduler is None:
        return
    try:
        asyncio.get_running_loop()
    except RuntimeError:
        # 路由会在进入线程池前先在事件循环上触发释放；线程池内不再尝试创建调度任务。
        return
    with _WAITER_LOCK:
        waiters = [item for item in store.list(KIND_WAITER) if item.get('state') == 'waiting']
        for waiter in sorted(waiters, key=lambda item: item.get('createdAt', '')):
            try:
                kind = (waiter.get('target') or {}).get('kind')
                if kind == 'diagnosis':
                    _release_diagnosis_waiter(store, scheduler, waiter)
                elif kind == 'task':
                    _release_task_waiter(store, scheduler, waiter)
            except Exception:
                logger.exception('Round2 waiter release failed: %s', waiter.get('id'))


def list_dependencies(store, scheduler=None, *, source_key: str = '', operation: str = '') -> dict:
    waiters = store.list(KIND_WAITER)
    if source_key:
        waiters = [item for item in waiters if item.get('sourceKey') == source_key]
    if operation:
        waiters = [item for item in waiters if item.get('operation') == operation]
    waiters = sorted(waiters, key=lambda item: item.get('createdAt', ''), reverse=True)
    counts = {state: 0 for state in WAITER_STATES}
    for item in waiters:
        key = item.get('state', 'waiting')
        counts[key] = counts.get(key, 0) + 1
    return {'items': [_waiter_view(store, item, scheduler) for item in waiters], 'counts': counts}


def _version_choices(store, source_key: str, scheduler=None) -> tuple[list[dict], list[dict]]:
    tasks = [task for task in store.list(KIND_TASK)
             if task.get('sourceKey') == source_key and task.get('operation') == OPERATION_VARIANT]
    focus = store.get(KIND_FOCUS, _focus_id(source_key)) or {}
    waits: list[dict] = []
    uses: list[dict] = []
    for task in sorted(tasks, key=lambda item: (int(item.get('version') or 1), item.get('createdAt', ''))):
        view = _task_view(store, task, scheduler, focus, include_stale_result=False)
        version = view['version']
        state = view['state']
        if state in ACTIVE_STATES and not view['stale']:
            waits.append({'id': 'wait:' + task['id'], 'mode': 'wait', 'kind': 'task', 'taskId': task['id'],
                          'version': version, 'state': state, 'title': view['title'],
                          'label': f"等待第 {version} 版：{view['title']}"})
        elif state == 'completed' and isinstance(task.get('result'), dict):
            adopted = focus.get('adoptedTaskId') == task['id']
            current = bool(not task.get('stale') and focus.get('latestResultTaskId') == task['id'])
            if adopted or current:
                suffix = '已采用' if adopted else '当前结果'
                uses.append({'id': 'use:' + task['id'], 'mode': 'use', 'kind': 'version',
                             'taskId': task['id'], 'version': version,
                             'versionId': f'v:{task["id"]}:{version}', 'adopted': adopted,
                             'current': current, 'state': state, 'title': view['title'],
                             'label': f"使用第 {version} 版（{suffix}）"})
    return waits, uses


def dependency_choices(runtime: dict, body: dict, scheduler=None) -> dict:
    """列出跨任务依赖的可选项：等待正在生成的任务 / 使用已有版本 / 等待本次诊断。"""
    store = runtime['store']
    dep = _clean_dependency(body)
    base = {'dependencyRequired': False, 'reason': '', 'options': [], 'noVersionAvailable': True}
    diag_job_id, diag_item_id = '', None
    if dep is not None and dep['mode'] == 'wait' and dep['kind'] == 'diagnosis':
        diag_job_id, diag_item_id = dep['jobId'], dep['itemId']
    elif dep is None:
        raw_job = body.get('diagnosisJobId', '')
        raw_item = body.get('diagnosisItemId')
        if raw_job not in (None, ''):
            if not isinstance(raw_job, str) or not valid_id(raw_job):
                raise Round2Invalid()
            if isinstance(raw_item, bool) or not isinstance(raw_item, int):
                raise Round2Invalid()
            diag_job_id, diag_item_id = raw_job, raw_item
    if diag_job_id:
        job = _diagnosis_job(scheduler, diag_job_id, runtime.get('username'))
        if job is None:
            return dict(base, reason='本次诊断已不可用，请重新选择。')
        question = _diagnosis_question(job, diag_item_id)
        if question is None:
            return dict(base, reason='本次诊断未包含所选题目，请重新选择。')
        state = getattr(job, 'state', '')
        if state in ACTIVE_STATES:
            try:
                brief = coach_loop.diagnosis_variant_brief(question, _clean_source(body)['count'])
            except CoachError as exc:
                raise Round2Invalid(str(exc)) from exc
            waits, uses = _version_choices(store, _source_key(brief), scheduler)
            options = [{'id': 'wait:diagnosis', 'mode': 'wait', 'kind': 'diagnosis',
                        'jobId': diag_job_id, 'itemId': diag_item_id, 'state': state,
                        'label': f'等待本次诊断完成后再生成变式（第 {diag_item_id} 题）'}] + waits + uses
            return {'dependencyRequired': True,
                    'reason': '本次诊断仍在进行中：可以先等待本次诊断，诊断完成后只会针对答错的题目生成变式；等待本身不占用生成队列。',
                    'options': options, 'noVersionAvailable': not uses}
        if state == 'completed':
            try:
                verdict_state = _diagnosis_check(job, diag_item_id)
            except Round2Error as exc:
                return dict(base, reason=str(exc) or '本次诊断结果不适用，请重新选择。')
            try:
                brief = coach_loop.diagnosis_variant_brief(question, _clean_source(body)['count'])
            except CoachError as exc:
                raise Round2Invalid(str(exc)) from exc
            waits, uses = _version_choices(store, _source_key(brief), scheduler)
            if verdict_state == 'ready':
                options = [{'id': 'diagnosis:current', 'mode': 'wait', 'kind': 'diagnosis',
                            'jobId': diag_job_id, 'itemId': diag_item_id, 'state': state,
                            'label': f'使用本次诊断结果（第 {diag_item_id} 题）'}] + waits + uses
                return {'dependencyRequired': True,
                        'reason': '本次诊断已完成且该题需要巩固：可以基于本次诊断结果生成变式，或使用已有版本。',
                        'options': options, 'noVersionAvailable': not uses}
        return dict(base, reason='本次诊断未完成，未发起变式生成；请重新选择。')
    if dep is not None and dep['mode'] == 'use':
        target = store.get(KIND_TASK, dep['taskId'])
        if target is None:
            return dict(base, reason='所选版本已不可用，请重新选择。')
        source_key = target.get('sourceKey', '')
    else:
        brief = _brief(runtime, body)
        source_key = _source_key(brief)
    waits, uses = _version_choices(store, source_key, scheduler)
    options = waits + uses
    if waits and uses:
        reason = '当前有正在生成的新版本；可以等待它完成，或直接使用已有版本。'
    elif waits:
        reason = '当前有正在生成的新版本，可以等待它完成；暂无可用版本。'
    elif uses:
        reason = '已有可用版本，可直接使用，无需重新生成。'
    else:
        reason = '当前没有可用版本，可直接生成。'
    return {'dependencyRequired': bool(waits), 'reason': reason, 'options': options,
            'noVersionAvailable': not uses}


def cancel_waiter(store, waiter_id: str, scheduler=None, moment: datetime | None = None) -> dict:
    require_id(waiter_id)
    now_iso = iso(moment or utcnow())
    with _WAITER_LOCK:
        with store.transaction():
            waiter = store.get(KIND_WAITER, waiter_id)
            if waiter is None:
                raise Round2NotFound()
            state = waiter.get('state', 'waiting')
            if state == 'cancelled':
                return {'waiter': _waiter_view(store, waiter, scheduler), 'cancelled': True}
            if state == 'released':
                raise Round2Conflict('等待已完成，对应任务已提交；如需停止请取消该任务。', code='waiter_released')
            updated = dict(waiter)
            updated.update({'state': 'cancelled', 'reason': '已取消等待。', 'cancelledAt': now_iso,
                            'updatedAt': now_iso, 'runtime': None})
            store.put(KIND_WAITER, waiter_id, updated)
            _unbind_waiter_auth(store, updated, now_iso)
            return {'waiter': _waiter_view(store, updated, scheduler), 'cancelled': True}


def get_task(store, task_id: str, scheduler=None, *, include_stale_result: bool = True) -> dict:
    require_id(task_id)
    task = store.get(KIND_TASK, task_id)
    if task is None:
        raise Round2NotFound()
    return _task_view(store, task, scheduler, include_stale_result=include_stale_result)


def list_tasks(store, scheduler=None, *, operation: str = '', source_key: str = '') -> dict:
    tasks = store.list(KIND_TASK)
    focus_docs = store.list(KIND_FOCUS)
    focus_by_source = {doc.get('sourceKey', ''): doc for doc in focus_docs}
    if operation:
        tasks = [task for task in tasks if task.get('operation') == operation]
    if source_key:
        tasks = [task for task in tasks if task.get('sourceKey') == source_key]
    items = []
    for task in sorted(tasks, key=lambda doc: doc.get('createdAt', ''), reverse=True):
        focus = focus_by_source.get(task.get('sourceKey', '')) or {}
        items.append(_task_view(store, task, scheduler, focus, include_stale_result=False))
    counts = {state: 0 for state in ACTIVE_STATES + TERMINAL_STATES}
    for task in tasks:
        counts[task.get('state', 'queued')] = counts.get(task.get('state', 'queued'), 0) + 1
    focus_list = [_focus_view(doc) for doc in focus_docs
                  if not source_key or doc.get('sourceKey') == source_key]
    latest_by_source = {doc['sourceKey']: _focus_view(doc) for doc in focus_docs if doc.get('sourceKey')}
    limits = {'parallel': getattr(scheduler, 'parallel', 3) if scheduler is not None else 3,
              'waiting': getattr(scheduler, 'waiting', 12) if scheduler is not None else 12,
              'capacity': getattr(scheduler, 'capacity', 15) if scheduler is not None else 15}
    return {
        'items': items,
        'focus': focus_list,
        'latestBySource': latest_by_source,
        'counts': counts,
        'limits': limits,
        'unnotified': [view['id'] for view in items if view['state'] == 'completed' and not view['notified']
                       and view['resultCurrent']],
        'waiters': [_waiter_view(store, waiter, scheduler) for waiter in sorted(
            [w for w in store.list(KIND_WAITER)
             if (not source_key or w.get('sourceKey') == source_key)
             and (not operation or w.get('operation') == operation)],
            key=lambda doc: doc.get('createdAt', ''), reverse=True)],
        'waitingCount': sum(1 for w in store.list(KIND_WAITER)
                            if w.get('state') in WAITER_PENDING
                            and (not source_key or w.get('sourceKey') == source_key)
                            and (not operation or w.get('operation') == operation)),
    }


# ---------------------------------------------------------------------------
# 预留任务 / 提交
# ---------------------------------------------------------------------------
def _request_auth(task: dict, fingerprint: str) -> None:
    from .contracts import Round2Error as _Error  # noqa: F401  (类型提示用)


def _reserve_task(store, preview: dict, body: dict, moment: datetime | None = None, *,
                  waiter: dict | None = None, dependency: dict | None = None) -> dict:
    """在单个事务内完成幂等检查、授权核验与任务预留。返回 {'reused': bool, 'task': doc}。"""
    now = moment or utcnow()
    now_iso = iso(now)
    submission_id, new_version = _clean_submission(body)
    auth_id = body.get('authorizationId', '')
    if auth_id is None:
        auth_id = ''
    if auth_id and not valid_id(auth_id):
        raise Round2Invalid()

    source = preview['source']
    source_key = preview['sourceKey']
    input_version = preview['inputVersion']
    dedupe = _dedupe_key(source_key, input_version)
    operation = OPERATION_VARIANT
    ai_supported = bool(preview['requiresAuthorization'])

    with store.transaction():
        tasks = store.list(KIND_TASK)
        # ① 同 submissionId 重放：只有一个任务，原样返回。
        if submission_id:
            existing = next((task for task in tasks if task.get('submissionId') == submission_id), None)
            if existing is not None:
                if existing.get('dedupeKey') != dedupe or existing.get('operation') != operation:
                    raise Round2Conflict('提交编号已用于其他任务，请重新提交。', code='submission_reused')
                return {'reused': True, 'task': existing}
        related = [task for task in tasks if task.get('dedupeKey') == dedupe]
        latest_existing = related[-1] if related else None
        # ② 同来源 / 操作 / 输入版本的在途或已完成任务：重复提交复用，不新建、不调用。
        if not new_version and latest_existing is not None and latest_existing.get('state') in ('queued', 'running', 'completed'):
            return {'reused': True, 'task': latest_existing}

        auth = None
        if ai_supported:
            if not auth_id:
                raise Round2Conflict(MESSAGE_AUTH_REQUIRED, code='authorization_required')
            auth = store.get(KIND_AUTH, auth_id)
            if auth is None:
                raise Round2Conflict('授权无效或不属于当前账户，请重新查看发送说明。', code='authorization_invalid')
            expires = parse_iso(auth.get('expiresAt'))
            if auth.get('state') != 'granted':
                raise Round2Conflict(MESSAGE_AUTH_EXPIRED, code='authorization_expired')
            if expires is None or expires <= now:
                raise Round2Conflict(MESSAGE_AUTH_EXPIRED, code='authorization_expired')
            stored_recipient = auth.get('recipient') or {}
            recipient = preview['recipient']
            if (auth.get('fingerprint') != preview['fingerprint']
                    or auth.get('inputVersion') != input_version
                    or auth.get('sourceKey') != source_key
                    or stored_recipient.get('provider') != recipient.get('provider')
                    or stored_recipient.get('model') != recipient.get('model')
                    or stored_recipient.get('endpoint') != recipient.get('endpoint')):
                raise Round2Conflict(MESSAGE_AUTH_MISMATCH, code='authorization_mismatch')
            if auth.get('taskIds'):
                allowed = (waiter is not None
                           and list(auth.get('taskIds') or []) == [waiter['id']]
                           and (not waiter.get('authorizationId') or waiter.get('authorizationId') == auth_id))
                if not allowed:
                    raise Round2Conflict(MESSAGE_AUTH_USED, code='authorization_used')
            if int(auth.get('requestsUsed') or 0) >= int(auth.get('maxRequests') or MAX_ATTEMPTS):
                raise Round2Conflict('本次授权的请求次数已用完，请重新授权。', code='authorization_exhausted')
        elif auth_id:
            # 本地模板路径不发送资料、不需要授权；忽略误传的授权号。
            auth_id = ''

        focus_id = _focus_id(source_key)
        focus = store.get(KIND_FOCUS, focus_id) or {}
        version = int(focus.get('latestVersion') or 0) + 1
        previous_focus = {
            'latestTaskId': focus.get('latestTaskId', ''),
            'latestVersion': int(focus.get('latestVersion') or 0),
            'latestResultTaskId': focus.get('latestResultTaskId', ''),
            'latestResultVersion': int(focus.get('latestResultVersion') or 0),
            'previousResultTaskId': focus.get('previousResultTaskId', ''),
        }
        task_id = new_id('rt')
        job_id = uuid4().hex
        title = f'{source.get("knowledge") or "错题"} · 变式生成'
        task = {
            'id': task_id,
            'operation': operation,
            'title': title,
            'source': source,
            'sourceKey': source_key,
            'inputVersion': input_version,
            'dedupeKey': dedupe,
            'submissionId': submission_id,
            'version': version,
            'state': 'queued',
            'jobId': job_id,
            'authorizationId': auth_id or '',
            'provider': preview['recipient'] if ai_supported else None,
            'requestLimit': int(preview['requestLimit']),
            'attempts': [],
            'error': '',
            'result': None,
            'variantSessionId': '',
            'dependency': dependency,
            'waiterId': (waiter or {}).get('id', ''),
            'stale': False,
            'supersededBy': '',
            'notified': False,
            'notifiedAt': '',
            'notifyCount': 0,
            'previousFocus': previous_focus,
            'createdAt': now_iso,
            'updatedAt': now_iso,
            'startedAt': '',
            'finishedAt': '',
        }
        store.put(KIND_TASK, task_id, task)
        # 新版本取代旧版本：旧任务标记被取代；旧结果不再是最新结果（避免晚到旧结果覆盖新稿 / 被静默回退）。
        for other in tasks:
            if other.get('id') == task_id:
                continue
            if other.get('sourceKey') == source_key and other.get('operation') == operation \
                    and other.get('state') in ('queued', 'running', 'completed'):
                updated = dict(other)
                updated['stale'] = True
                updated['supersededBy'] = task_id
                updated['updatedAt'] = now_iso
                store.put(KIND_TASK, other['id'], updated)
        new_focus = dict(focus)
        new_focus.update({
            'id': focus_id,
            'sourceKey': source_key,
            'operation': operation,
            'latestTaskId': task_id,
            'latestVersion': version,
            'latestResultTaskId': '',
            'latestResultVersion': 0,
            'previousResultTaskId': previous_focus['latestResultTaskId'] or previous_focus['previousResultTaskId'],
            'updatedAt': now_iso,
        })
        new_focus.setdefault('adoptedTaskId', '')
        new_focus.setdefault('adoptedVersion', 0)
        store.put(KIND_FOCUS, focus_id, new_focus)
        if auth is not None:
            updated_auth = dict(auth)
            updated_auth['taskIds'] = [task_id]
            updated_auth['updatedAt'] = now_iso
            store.put(KIND_AUTH, auth['id'], updated_auth)
        return {'reused': False, 'task': task}


def _discard_reservation(store, task: dict, moment: datetime | None = None) -> None:
    """调度器拒绝（队列已满）时撤销预留：删除半成品任务，恢复授权与版本焦点。"""
    now = moment or utcnow()
    now_iso = iso(now)
    with store.transaction():
        current = store.get(KIND_TASK, task['id'])
        if current is None:
            return
        store.delete(KIND_TASK, task['id'])
        auth_id = task.get('authorizationId', '')
        waiter_id = task.get('waiterId', '')
        waiter_doc = store.get(KIND_WAITER, waiter_id) if waiter_id else None
        if auth_id:
            auth = store.get(KIND_AUTH, auth_id)
            if auth is not None and list(auth.get('taskIds') or []) == [task['id']]:
                updated_auth = dict(auth)
                # 来自等待任务的预留被撤销：授权回到等待占用，等待记录仍可重试。
                updated_auth['taskIds'] = [waiter_id] if (waiter_id and waiter_doc is not None
                                                         and waiter_doc.get('state') == 'waiting') else []
                updated_auth['updatedAt'] = now_iso
                store.put(KIND_AUTH, auth_id, updated_auth)
        focus_id = _focus_id(task.get('sourceKey', ''))
        focus = store.get(KIND_FOCUS, focus_id)
        if focus is not None and focus.get('latestTaskId') == task['id']:
            previous = dict(task.get('previousFocus') or {})
            restored = dict(focus)
            restored.update(previous)
            restored['updatedAt'] = now_iso
            store.put(KIND_FOCUS, focus_id, restored)
        for other in store.list(KIND_TASK):
            if other.get('sourceKey') == task.get('sourceKey') and other.get('supersededBy') == task['id']:
                updated = dict(other)
                updated['stale'] = False
                updated['supersededBy'] = ''
                updated['updatedAt'] = now_iso
                store.put(KIND_TASK, other['id'], updated)


# ---------------------------------------------------------------------------
# 执行控制器
# ---------------------------------------------------------------------------
class VariantRun:
    """一次 Round2 变式任务：授权计数、最多两次请求、取消、结果先保存。"""

    def __init__(self, store, task: dict, *, workspace, brief: dict, client, model_id: str,
                 recipient: dict, effort: str):
        self.store = store
        self.task_id = task['id']
        self.workspace = workspace
        self.brief = brief
        self.client = client
        self.model_id = model_id
        self.recipient = recipient
        self.effort = effort
        self.ai_supported = bool(brief.get('aiSupported', True))
        self.auth_id = task.get('authorizationId', '')
        self.fingerprint = _fingerprint(brief, recipient, effort, task.get('dependency'))

    # -- 持久化辅助（同步、短事务；由线程池或事件循环直接调用） --
    def mark_running(self) -> None:
        now = iso()
        with self.store.transaction():
            task = self.store.get(KIND_TASK, self.task_id)
            if task is None or task.get('state') not in ACTIVE_STATES:
                return
            task = dict(task)
            task['state'] = 'running'
            task['startedAt'] = task.get('startedAt') or now
            task['updatedAt'] = now
            self.store.put(KIND_TASK, self.task_id, task)

    def _begin_attempt(self, index: int) -> None:
        """在任何模型请求之前：校验授权仍然覆盖本次请求并先计入一次请求。"""
        now = utcnow()
        now_iso = iso(now)
        with self.store.transaction():
            task = self.store.get(KIND_TASK, self.task_id)
            if task is None or task.get('state') in ('cancelled', 'failed', 'completed'):
                raise AgentError('任务已结束，未发送模型请求。')
            if task.get('state') != 'running':
                updated = dict(task)
                updated['state'] = 'running'
                updated['startedAt'] = updated.get('startedAt') or now_iso
                updated['updatedAt'] = now_iso
                self.store.put(KIND_TASK, self.task_id, updated)
                task = updated
            auth = self.store.get(KIND_AUTH, self.auth_id) if self.auth_id else None
            if auth is None or auth.get('state') != 'granted' or auth.get('taskIds') != [self.task_id]:
                raise AgentError('本次生成授权已失效，未发送模型请求；请重新查看发送说明并授权。')
            expires = parse_iso(auth.get('expiresAt'))
            if expires is None or expires <= now:
                raise AgentError('本次生成授权已过期，未发送模型请求；请重新查看发送说明并授权。')
            recipient = auth.get('recipient') or {}
            if (auth.get('fingerprint') != self.fingerprint
                    or recipient.get('provider') != self.recipient.get('provider')
                    or recipient.get('model') != self.recipient.get('model')
                    or recipient.get('endpoint') != self.recipient.get('endpoint')):
                raise AgentError('本次生成授权与当前接收方或资料不一致，未发送模型请求。')
            used = int(auth.get('requestsUsed') or 0)
            limit = int(auth.get('maxRequests') or MAX_ATTEMPTS)
            if used >= limit:
                raise AgentError('本次生成的模型请求次数已达授权上限，未发送更多请求。')
            attempts = [dict(item) for item in (task.get('attempts') or [])]
            if any(item.get('index') == index for item in attempts):
                raise AgentError('本次请求已记录，未重复发送。')
            attempts.append({'index': index, 'startedAt': now_iso, 'finishedAt': '',
                             'outcome': 'running', 'candidateCount': 0})
            updated = dict(task)
            updated['attempts'] = attempts
            updated['updatedAt'] = now_iso
            self.store.put(KIND_TASK, self.task_id, updated)
            new_auth = dict(auth)
            new_auth['requestsUsed'] = used + 1
            new_auth['updatedAt'] = now_iso
            new_auth['lastRequestAt'] = now_iso
            self.store.put(KIND_AUTH, auth['id'], new_auth)

    def _finish_attempt(self, index: int, outcome: str, candidates: int) -> None:
        now_iso = iso()
        with self.store.transaction():
            task = self.store.get(KIND_TASK, self.task_id)
            if task is None:
                return
            attempts = [dict(item) for item in (task.get('attempts') or [])]
            for item in attempts:
                if item.get('index') == index:
                    item['finishedAt'] = now_iso
                    item['outcome'] = outcome
                    item['candidateCount'] = candidates
                    break
            updated = dict(task)
            updated['attempts'] = attempts
            updated['updatedAt'] = now_iso
            self.store.put(KIND_TASK, self.task_id, updated)

    def _complete_task(self, result: dict) -> None:
        now_iso = iso()
        with self.store.transaction():
            task = self.store.get(KIND_TASK, self.task_id)
            if task is None or task.get('state') in ('cancelled', 'failed', 'completed'):
                return
            focus_id = _focus_id(task.get('sourceKey', ''))
            focus = self.store.get(KIND_FOCUS, focus_id) or {}
            updated = dict(task)
            updated.update({'state': 'completed', 'result': result, 'error': '',
                            'variantSessionId': str(result.get('sessionId', '')),
                            'finishedAt': now_iso, 'updatedAt': now_iso})
            if focus.get('latestTaskId') == self.task_id:
                updated['stale'] = False
                updated['supersededBy'] = ''
                new_focus = dict(focus)
                new_focus.update({'id': focus_id, 'latestResultTaskId': self.task_id,
                                  'latestResultVersion': int(task.get('version') or 1),
                                  'updatedAt': now_iso})
                self.store.put(KIND_FOCUS, focus_id, new_focus)
            else:
                updated['stale'] = True
                updated['supersededBy'] = focus.get('latestTaskId', '')
            self.store.put(KIND_TASK, self.task_id, updated)

    def _mark_failed(self, message: str) -> None:
        now_iso = iso()
        with self.store.transaction():
            task = self.store.get(KIND_TASK, self.task_id)
            if task is None or task.get('state') in ('cancelled', 'failed', 'completed'):
                return
            focus = self.store.get(KIND_FOCUS, _focus_id(task.get('sourceKey', ''))) or {}
            updated = dict(task)
            updated.update({'state': 'failed', 'error': message, 'result': None,
                            'finishedAt': now_iso, 'updatedAt': now_iso})
            if focus.get('latestTaskId') != self.task_id:
                updated['stale'] = True
                updated['supersededBy'] = focus.get('latestTaskId', '')
            self.store.put(KIND_TASK, self.task_id, updated)

    def _mark_cancelled(self) -> None:
        now_iso = iso()
        with self.store.transaction():
            task = self.store.get(KIND_TASK, self.task_id)
            if task is None or task.get('state') not in ACTIVE_STATES:
                return
            updated = dict(task)
            updated.update({'state': 'cancelled', 'error': '', 'result': None, 'updatedAt': now_iso})
            if not updated.get('finishedAt'):
                updated['finishedAt'] = now_iso
            self.store.put(KIND_TASK, self.task_id, updated)

    def on_cancelled(self, job=None) -> None:
        self._mark_cancelled()

    # -- 任务主体 --
    async def run_variant(self, job, provider, options) -> dict:
        await asyncio.to_thread(self.mark_running)
        try:
            if not self.ai_supported:
                # 非数学概念题：本地模板，不调用模型，无需授权。
                result = await asyncio.to_thread(
                    coach_loop.variants_generate, self.workspace.root,
                    mistake_id=self.brief.get('mistakeId', ''), knowledge=self.brief.get('knowledge', ''),
                    topic=self.brief.get('topic', ''), error_type=self.brief.get('errorType', ''),
                    count=self.brief.get('count', 3))
                await asyncio.to_thread(self._complete_task, result)
                return result
            prompt = variant_ai.build_prompt(self.brief)
            candidates: list[dict] = []
            for index in (1, 2):
                await asyncio.to_thread(self._begin_attempt, index)
                try:
                    raw, _ = await generate(
                        self.client, provider, 'practice',
                        prompt if index == 1 else prompt + '\n\n' + variant_ai.RETRY_HINT,
                        options, system_override=variant_ai.ROLE, append_suggestion=False, usage=job.usage)
                except asyncio.CancelledError:
                    raise
                except AgentError as exc:
                    if str(exc) == EMPTY_ANSWER_ERROR:
                        # 上游返回了空答复：与“未解析出候选题”同类，按授权自动重试一次。
                        await asyncio.to_thread(self._finish_attempt, index, 'empty', 0)
                        continue
                    await asyncio.to_thread(self._finish_attempt, index, 'error', 0)
                    candidates = []
                    break
                except (TimeoutError, httpx.TimeoutException):
                    await asyncio.to_thread(self._finish_attempt, index, 'error', 0)
                    candidates = []
                    break
                parsed = variant_ai.parse_candidates(raw)
                if parsed:
                    await asyncio.to_thread(self._finish_attempt, index, 'success', len(parsed))
                    candidates = parsed
                    break
                await asyncio.to_thread(self._finish_attempt, index, 'empty', 0)
            try:
                result = await asyncio.to_thread(
                    coach_loop.variants_import, self.workspace.root,
                    mistake_id=self.brief.get('mistakeId', ''), knowledge=self.brief.get('knowledge', ''),
                    topic=self.brief.get('topic', ''), error_type=self.brief.get('errorType', ''),
                    candidates=candidates, count=self.brief.get('count', 3))
            except asyncio.CancelledError:
                raise
            except Exception:
                logger.exception('Round2 variant import failed; falling back to template questions.')
                result = await asyncio.to_thread(
                    coach_loop.variants_generate, self.workspace.root,
                    mistake_id=self.brief.get('mistakeId', ''), knowledge=self.brief.get('knowledge', ''),
                    topic=self.brief.get('topic', ''), error_type=self.brief.get('errorType', ''),
                    count=self.brief.get('count', 3))
            await asyncio.to_thread(self._complete_task, result)
            return result
        except asyncio.CancelledError:
            await asyncio.to_thread(self._mark_cancelled)
            raise
        except AgentError as exc:
            # 授权在排队后被撤销/过期/改动，或请求记录异常：必须落为失败终态，不能永远停在 running。
            message = str(exc) or '生成失败，请稍后重试。'
            await asyncio.to_thread(self._mark_failed, message)
            raise
        except Exception as exc:
            logger.exception('Round2 variant task failed.')
            message = '连接服务失败或响应异常，请检查网络并重试。'
            await asyncio.to_thread(self._mark_failed, message)
            raise AgentError(message) from exc


# ---------------------------------------------------------------------------
# 提交 / 取消 / 采用 / 通知确认
# ---------------------------------------------------------------------------
def _start_variant_task(runtime: dict, brief: dict, task: dict, scheduler, *,
                        dependency: dict | None = None) -> dict:
    """在事件循环线程上启动已预留的变式任务（调度器需要运行中的事件循环）。"""
    store = runtime['store']
    control = VariantRun(store, task, workspace=runtime['workspace'], brief=brief, client=scheduler.client,
                         model_id=runtime['modelId'], recipient=runtime['recipient'], effort=runtime['effort'])
    practice = PracticeJob('variant', brief, runtime['workspace'], control=control)
    try:
        job = scheduler.submit(runtime['provider'], 'practice', '', runtime['options'],
                               owner=runtime.get('username') or None, workspace=None,
                               practice=practice, job_id=task['jobId'])
    except asyncio.QueueFull:
        _discard_reservation(store, task)
        raise Round2Conflict(MESSAGE_QUEUE_FULL, code='queue_full') from None
    except Exception as exc:
        try:
            _discard_reservation(store, task)
        except Exception:
            logger.exception('Round2 reservation rollback failed.')
        raise Round2Unavailable('无法启动生成任务，请稍后重试；你的输入已保留。') from exc
    payload = {'task': _task_view(store, task, scheduler), 'job': job.view(), 'reused': False, 'waiting': False}
    if dependency is not None:
        payload['dependency'] = dependency
    return payload


def _submit_diagnosis_ready(runtime: dict, body: dict, dep: dict, brief: dict, preview: dict,
                            scheduler) -> dict:
    """诊断已完成且该题需要巩固：基于本次诊断结果预留并启动一次变式生成。"""
    store = runtime['store']
    binding = _dep_binding(dep)
    decision = _reserve_task(store, preview, body, dependency=binding)
    if decision['reused']:
        return _task_and_job(store, scheduler, decision['task'], reused=True, dependency=binding)
    return _start_variant_task(runtime, brief, decision['task'], scheduler, dependency=binding)


async def submit_variant(runtime: dict, body: dict, *, scheduler, lock: asyncio.Lock | None = None) -> dict:
    """提交变式生成。普通提交返回任务；依赖请求可能返回等待记录或直接选用已有版本。"""
    lock = lock or asyncio.Lock()
    async with lock:
        store = runtime['store']
        if scheduler is not None:
            _release_waiters(store, scheduler)
        dep = _clean_dependency(body)
        if dep is not None:
            if dep['mode'] == 'use':
                return await asyncio.to_thread(_use_version_result, runtime, dep)
            if dep['kind'] == 'task':
                target, brief = await asyncio.to_thread(_wait_task_source, runtime, dep, body)
                return await asyncio.to_thread(_submit_wait, runtime, body, dep, brief, None, scheduler,
                                              target=target)
            try:
                brief, job, _question, _extra = await asyncio.to_thread(
                    _diagnosis_brief_for, runtime, dep, body, scheduler)
            except Round2Error:
                # 诊断已失败/取消/该题正确/不可用：既有等待按幂等重放返回（保持暂停/取消状态，不发送）。
                replay = await asyncio.to_thread(_replay_existing_waiter, store, body, dep, scheduler)
                if replay is not None:
                    return replay
                raise
            preview = _preview(runtime, brief, dependency=_dep_binding(dep))
            if getattr(job, 'state', '') in ACTIVE_STATES:
                return await asyncio.to_thread(_submit_wait, runtime, body, dep, brief, preview, scheduler)
            return _submit_diagnosis_ready(runtime, body, dep, brief, preview, scheduler)
        brief = await asyncio.to_thread(_brief, runtime, body)
        preview = _preview(runtime, brief)
        decision = await asyncio.to_thread(_reserve_task, store, preview, body)
        if decision['reused']:
            return await asyncio.to_thread(_task_and_job, store, scheduler, decision['task'], reused=True)
        return _start_variant_task(runtime, brief, decision['task'], scheduler)


async def cancel_task(store, task_id: str, scheduler=None) -> dict:
    require_id(task_id)
    task = store.get(KIND_TASK, task_id)
    if task is None:
        raise Round2NotFound()
    state = task.get('state', 'queued')
    if state == 'completed':
        raise Round2Conflict('任务已完成，无法取消。', code='task_finished')
    if state == 'failed':
        raise Round2Conflict('任务已结束，无法取消。', code='task_finished')
    if state == 'cancelled':
        return {'task': _task_view(store, task, scheduler), 'cancelled': True}
    job = scheduler.jobs.get(task.get('jobId', '')) if scheduler is not None else None
    if job is not None and job.task is not None:
        await scheduler.cancel(job)
    # 无论调度器是否仍持有该任务（例如重启后），都把内存中的活动任务标记为已取消；不会触发重试。
    fresh = store.get(KIND_TASK, task_id) or task
    if fresh.get('state') in ACTIVE_STATES:
        await asyncio.to_thread(_mark_cancelled_store, store, task_id)
        fresh = store.get(KIND_TASK, task_id) or fresh
    return {'task': _task_view(store, fresh, scheduler), 'cancelled': fresh.get('state') == 'cancelled'}


def _mark_cancelled_store(store, task_id: str) -> None:
    now_iso = iso()
    with store.transaction():
        task = store.get(KIND_TASK, task_id)
        if task is None or task.get('state') not in ACTIVE_STATES:
            return
        updated = dict(task)
        updated.update({'state': 'cancelled', 'error': '', 'result': None, 'updatedAt': now_iso})
        updated['finishedAt'] = updated.get('finishedAt') or now_iso
        store.put(KIND_TASK, task_id, updated)


def adopt_task(store, task_id: str, scheduler=None, moment: datetime | None = None) -> dict:
    """显式采用最新已完成任务。旧版本 / 被取代的晚到结果不能改变采用标记。"""
    require_id(task_id)
    now_iso = iso(moment or utcnow())
    with store.transaction():
        task = store.get(KIND_TASK, task_id)
        if task is None:
            raise Round2NotFound()
        if task.get('state') != 'completed':
            raise Round2Conflict('任务尚未完成，无法采用该结果。', code='task_not_completed')
        focus_id = _focus_id(task.get('sourceKey', ''))
        focus = store.get(KIND_FOCUS, focus_id) or {}
        if task.get('stale') or focus.get('latestTaskId') != task_id:
            raise Round2Conflict('该结果已被更新版本取代，请查看并采用最新版本。', code='task_superseded')
        if focus.get('latestResultTaskId') != task_id:
            raise Round2Conflict('该结果不是当前版本的有效结果，请采用最新版本。', code='task_superseded')
        new_focus = dict(focus)
        new_focus.update({'adoptedTaskId': task_id, 'adoptedVersion': int(task.get('version') or 1),
                          'adoptedAt': now_iso, 'updatedAt': now_iso})
        store.put(KIND_FOCUS, focus_id, new_focus)
        view = _task_view(store, task, scheduler, new_focus)
    return {'task': view, 'adoptedTaskId': task_id, 'adoptedVersion': int(task.get('version') or 1)}


def acknowledge_task(store, task_id: str, scheduler=None, moment: datetime | None = None) -> dict:
    """完成轻提示确认：结果已保存才可确认；重复确认幂等，仅首次 ``newlyNotified=True``。"""
    require_id(task_id)
    now_iso = iso(moment or utcnow())
    with store.transaction():
        task = store.get(KIND_TASK, task_id)
        if task is None:
            raise Round2NotFound()
        if task.get('state') != 'completed':
            raise Round2Conflict('任务尚未完成，暂时没有可确认的结果。', code='task_not_completed')
        focus = store.get(KIND_FOCUS, _focus_id(task.get('sourceKey', ''))) or {}
        if task.get('stale') or focus.get('latestResultTaskId') != task_id:
            raise Round2Conflict('该结果已被更新版本取代，无需再提示。', code='task_superseded')
        newly = not bool(task.get('notified'))
        if newly:
            task = dict(task)
            task['notified'] = True
            task['notifiedAt'] = now_iso
            task['notifyCount'] = int(task.get('notifyCount') or 0) + 1
            task['updatedAt'] = now_iso
            store.put(KIND_TASK, task_id, task)
        view = _task_view(store, task, scheduler, focus)
    return {'notified': True, 'newlyNotified': newly, 'notifyCount': int(task.get('notifyCount') or 0),
            'task': view}


# ---------------------------------------------------------------------------
# 路由
# ---------------------------------------------------------------------------
def _require_hooks(hooks: dict) -> tuple:
    runtime = hooks.get('runtime')
    scheduler_getter = hooks.get('scheduler')
    if runtime is None or scheduler_getter is None:
        raise Round2Unavailable('后台任务暂不可用，请稍后重试。')
    return runtime, scheduler_getter


def add_routes(api, scope, call, *, studio_scope=None, hooks=None) -> None:
    hooks = hooks or {}
    router = APIRouter(prefix='/round2/tasks', tags=['round2-tasks'])

    def runtime_for(request: Request, body: dict) -> dict:
        runtime, _ = _require_hooks(hooks)
        return runtime(request, body)

    def scheduler_for() -> object:
        _, scheduler_getter = _require_hooks(hooks)
        return scheduler_getter()

    async def release(store):
        scheduler = scheduler_for()
        _release_waiters(store, scheduler)
        return scheduler

    @router.post('/variant/preview')
    async def variant_preview_route(request: Request):
        body = await read_json(request)
        runtime = runtime_for(request, body)
        return await call(preview_variant, runtime, body, scheduler_for())

    @router.post('/variant/authorize')
    async def variant_authorize_route(request: Request):
        body = await read_json(request)
        runtime = runtime_for(request, body)
        return await call(authorize_variant, runtime, body, None, scheduler_for())

    @router.post('/variant')
    async def variant_submit_route(request: Request):
        body = await read_json(request)
        runtime = runtime_for(request, body)
        _, scheduler_getter = _require_hooks(hooks)
        result = await submit_variant(runtime, body, scheduler=scheduler_getter(), lock=hooks.get('submit_lock'))
        return JSONResponse(result, status_code=200 if result['reused'] else 202)

    @router.post('/dependencies/choices')
    async def dependency_choices_route(request: Request):
        body = await read_json(request)
        runtime = runtime_for(request, body)
        scheduler = scheduler_for()
        _release_waiters(runtime['store'], scheduler)
        return await call(dependency_choices, runtime, body, scheduler)

    @router.get('/dependencies')
    async def dependencies_list_route(request: Request, operation: str = '', sourceKey: str = ''):
        store = scope(request)
        scheduler = await release(store)
        return await call(list_dependencies, store, scheduler, source_key=sourceKey, operation=operation)

    @router.post('/waiters/{waiter_id}/cancel')
    async def waiter_cancel_route(request: Request, waiter_id: str):
        store = scope(request)
        scheduler = scheduler_for()
        return await call(cancel_waiter, store, waiter_id, scheduler)

    @router.get('')
    async def tasks_list_route(request: Request, operation: str = '', sourceKey: str = ''):
        store = scope(request)
        scheduler = await release(store)
        return await call(list_tasks, store, scheduler, operation=operation, source_key=sourceKey)

    @router.get('/{task_id}')
    async def task_get_route(request: Request, task_id: str):
        store = scope(request)
        scheduler = await release(store)
        return await call(get_task, store, task_id, scheduler)

    @router.post('/{task_id}/cancel')
    async def task_cancel_route(request: Request, task_id: str):
        store = scope(request)
        _, scheduler_getter = _require_hooks(hooks)
        try:
            return await cancel_task(store, task_id, scheduler_getter())
        except Round2Error:
            raise
        except Exception as exc:
            raise Round2Unavailable() from exc

    @router.post('/{task_id}/adopt')
    async def task_adopt_route(request: Request, task_id: str):
        store = scope(request)
        _, scheduler_getter = _require_hooks(hooks)
        return await call(adopt_task, store, task_id, scheduler_getter())

    @router.post('/{task_id}/acknowledge')
    async def task_acknowledge_route(request: Request, task_id: str):
        store = scope(request)
        _, scheduler_getter = _require_hooks(hooks)
        return await call(acknowledge_task, store, task_id, scheduler_getter())

    api.include_router(router)
