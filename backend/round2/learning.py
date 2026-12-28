"""第二轮 6A–9B：成果版本/草稿/差异审阅、归档检索/班级适配/组合导出、学习证据/更正、成长反馈与知识地图。

单文件五个路由组（outcomes / library / evidence / growth / catalog），全部读写 Round2Store；
只接受虚构数据与本地逻辑，不调用任何模型或外部服务。教师端数据（版本/归档/导出）与学生端数据
（证据/成长/地图）都按账户存储隔离，越权访问返回 403。
"""
from __future__ import annotations

import base64
import hashlib
import io
import zipfile
from typing import Any

from fastapi import APIRouter, Request
from fastapi.responses import Response

from .contracts import (
    Round2Conflict, Round2Forbidden, Round2Invalid, Round2NotFound, iso, new_id, require_bool,
    require_choice, require_dict, require_id, require_int, require_list, require_text,
)
from .http import read_json
from . import trash as trash_store

K_VERSION = 'version'
K_DRAFT = 'draft'
K_PROPOSAL = 'proposal'
K_BINDING = 'outcomebind'
K_STAGE = 'outcomestage'
K_GENTASK = 'outcomegen'
K_ITEM = 'libitem'
K_EXPORT = 'export'
K_ADAPTWORK = 'adaptwork'
K_CLASS = 'class'
PROJECT_TRASH_SOURCE = 'outcome_project'
ARCHIVE_TRASH_SOURCE = 'library_archive'
FAVORITE_TRASH_SOURCE = 'library_favorite'
PROJECT_BUNDLE_KIND = 'outcome-project-bundle-v1'
PROJECT_BUNDLE_KINDS = (K_VERSION, K_DRAFT, K_PROPOSAL, K_BINDING, K_STAGE, K_GENTASK, K_ADAPTWORK)
# 回收站恢复桌面项目时只允许写回这四个固定仓库，绝不接受客户端传入任意路径。
DESKTOP_PROJECT_FILES = ('teaching-projects.json', 'exercise-generators.json',
                         'review-generators.json', 'student-review-generators.json')
K_EVENT = 'evidence'
K_CORRECTION = 'correction'
K_GROWTH = 'growthstate'

KINDS = ('lesson', 'exercise', 'review')
KIND_LABEL = {'lesson': '教案', 'exercise': '练习', 'review': '复测'}
STAGES = ('exercise', 'review')
SOURCES = ('generated', 'manual', 'edit', 'adapt', 'sync', 'reuse')
CORRECTIVE = ('misjudged', 'material_insufficient', 'user_query', 'other')
OUTCOMES = ('correct', 'partial', 'wrong', 'discussed', 'read')
EVIDENCE_SOURCES = ('chat', 'practice', 'diagnosis', 'grading', 'mistake', 'review', 'variant', 'retest', 'offline_import', 'legacy')
SUBJECT_PACK = {
    '数学': ['一次函数', '二次函数', '方程与不等式', '几何证明'],
    '物理': ['力与运动', '电路基础', '光的折射'],
    '英语': ['时态', '定语从句', '完形填空'],
}


def _now() -> str:
    return iso()


def _opt(value: Any, limit: int) -> str:
    return value.strip()[:limit] if isinstance(value, str) else ''


def _require_teacher(store) -> None:
    if getattr(store, 'role', '') != 'teacher':
        raise Round2Forbidden('仅教师账户可使用该功能。')


def _require_student(store) -> None:
    if getattr(store, 'role', '') != 'student':
        raise Round2Forbidden('仅学生账户可使用该功能。')


def _copy(doc: dict[str, Any]) -> dict[str, Any]:
    return {k: (list(v) if isinstance(v, list) else dict(v) if isinstance(v, dict) else v) for k, v in doc.items()}


# =========================================================================== 6A/6B/6C 成果版本
def _versions_for(store, project_id: str, kind: str | None = None, class_id: str | None = None) -> list[dict[str, Any]]:
    out = [v for v in store.list(K_VERSION) if v.get('projectId') == project_id]
    if kind is not None:
        out = [v for v in out if v.get('kind') == kind]
    if class_id is not None:
        out = [v for v in out if (v.get('classId') or '') == class_id]
    return sorted(out, key=lambda v: (KINDS.index(v['kind']) if v.get('kind') in KINDS else 9,
                                       v.get('classId') or '', int(v.get('number') or 0), str(v.get('id'))))


def _next_number(store, project_id: str, kind: str, class_id: str) -> int:
    nums = [int(v.get('number') or 0) for v in _versions_for(store, project_id, kind, class_id)]
    return (max(nums) if nums else 0) + 1


def _pick_adopted(all_versions: list[dict[str, Any]], project_id: str, kind: str, class_id: str = '') -> dict[str, Any] | None:
    rows = [v for v in all_versions if v.get('projectId') == project_id and v.get('kind') == kind and v.get('adopted')]
    if not rows:
        return None
    if class_id:
        for v in rows:
            if (v.get('classId') or '') == class_id:
                return v
        for v in rows:
            if not v.get('classId'):
                return v
        return None  # 只有别的班级适配稿已采用时，不能拿来顶替本班
    for v in rows:
        if not v.get('classId'):
            return v
    # 未指定班级的通用导出不拿某个班的独立适配稿顶替通用版。
    return None


def _notice_for(all_versions: list[dict[str, Any]], project_id: str, class_id: str = '') -> dict[str, Any] | None:
    lesson = _pick_adopted(all_versions, project_id, 'lesson', class_id)
    exercise = _pick_adopted(all_versions, project_id, 'exercise', class_id)
    return _pair_notice(lesson, exercise)


def _pair_notice(lesson: dict[str, Any] | None, exercise: dict[str, Any] | None) -> dict[str, Any] | None:
    if not lesson or not exercise:
        return None
    based = exercise.get('basedOnLessonVersionId') or ''
    if based and based != lesson['id']:
        lesson_no = int(lesson.get('number') or 0)
        based_no = int(exercise.get('basedOnLessonNumber') or 0)
        direction = '更早' if not based_no or based_no < lesson_no else '不同'
        relation = f"仍基于{direction}的教案版本（第{exercise.get('basedOnLessonNumber') or '?'}版）"
        return {
            'projectId': lesson.get('projectId') or exercise.get('projectId') or '', 'kind': 'paired',
            'classId': lesson.get('classId') or exercise.get('classId') or '',
            'requiresModel': False,
            'lessonNumber': lesson_no, 'basedOnLessonNumber': based_no,
            'title': '配套练习所依据的教案版本与当前采用的教案不同',
            'message': f"当前采用教案为第{lesson.get('number')}版，配套练习《{exercise.get('title')}》{relation}。可直接按原选择导出，或主动生成新版练习候选。",
            'lessonVersionId': lesson['id'], 'exerciseVersionId': exercise['id'],
        }
    return None


def create_version(store, body: Any) -> dict[str, Any]:
    _require_teacher(store)
    body = require_dict(body)
    project_id = require_id(body.get('projectId'), name='projectId')
    kind = require_choice(body.get('kind') or 'lesson', KINDS)
    title = require_text(body.get('title'), name='title', max_length=200).strip()
    content = require_text(body.get('content'), name='content', max_length=200_000, allow_empty=True)
    source = require_choice(body.get('source') or 'manual', SOURCES)
    class_id = _opt(body.get('classId'), 96)
    based_on = body.get('basedOnVersionId')
    based_on = require_id(based_on, name='basedOnVersionId') if based_on else ''
    # 2C：在途生成任务的具体标识（原 /jobs 任务 id）。由该任务产出的版本才回填 generatedByTaskId，
    # 阶段等待只锁定这个任务；同号其它任务、手工确认产生的同号版本都不能顶替它。
    gen_task_id = body.get('generatedByTaskId')
    gen_task_id = require_id(gen_task_id, name='generatedByTaskId') if gen_task_id else ''
    # 6A/2C：练习/复测只跟随该阶段已绑定的教案；约定配置等待中时不得先生成，避免抢跑模型任务。
    if kind in STAGES:
        binding = _refresh_bindings(store, project_id)
        rec = (binding.get('stages') or {}).get(kind) or {}
        if rec.get('mode') and not rec.get('boundVersionId'):
            raise Round2Conflict('练习/复测正在等待指定教案版本被采用，尚不能生成；前一步完成后才会发起后续任务。',
                                 code='stage_waiting')
        if rec.get('boundVersionId') and body.get('explicitBasedOn') is not True:
            bound = store.get(K_VERSION, rec['boundVersionId'])
            if isinstance(bound, dict) and bound.get('kind') == 'lesson':
                based_on = bound['id']
    base_lesson_id = ''
    base_lesson_number = 0
    if based_on:
        base = store.get(K_VERSION, based_on)
        if not isinstance(base, dict):
            raise Round2NotFound('所依据的版本不存在。')
        if base.get('kind') == 'lesson' and kind in STAGES:
            base_lesson_id = base['id']
            base_lesson_number = int(base.get('number') or 0)
    stamp = _now()
    doc = {
        'id': new_id('ver'), 'projectId': project_id, 'kind': kind, 'classId': class_id,
        'number': _next_number(store, project_id, kind, class_id), 'title': title, 'content': content,
        'subject': _opt(body.get('subject'), 60), 'grade': _opt(body.get('grade'), 60),
        'source': source, 'basedOnVersionId': based_on, 'basedOnLessonVersionId': base_lesson_id,
        'basedOnLessonNumber': base_lesson_number, 'adopted': False, 'adoptedAt': '',
        'adaptedFrom': '', 'generatedByTaskId': gen_task_id, 'createdAt': stamp, 'updatedAt': stamp,
    }
    with store.transaction():
        store.put(K_VERSION, doc['id'], doc)
        if body.get('adopt') is True:
            _adopt_in_tx(store, doc, stamp)
        if gen_task_id:
            task = store.get(K_GENTASK, gen_task_id)
            if isinstance(task, dict) and task.get('projectId') == project_id:
                task = _copy(task)
                task.update({'state': 'completed', 'versionId': doc['id'], 'updatedAt': stamp})
                store.put(K_GENTASK, gen_task_id, task)
    if kind == 'lesson':
        _refresh_bindings(store, project_id)
    return {'version': _copy(store.get(K_VERSION, doc['id']) or doc)}


def _adopt_in_tx(store, target: dict[str, Any], stamp: str) -> dict[str, Any] | None:
    prev_id = ''
    for v in _versions_for(store, target['projectId'], target['kind']):
        if v['id'] == target['id']:
            continue
        # 7A：通用版、各班适配版各自有独立的采用标记；采用一个班不能取消通用版或其他班。
        if (v.get('classId') or '') != (target.get('classId') or ''):
            continue
        if v.get('adopted'):
            prev_id = v['id']
            v['adopted'] = False
            v['adoptedAt'] = ''
            v['updatedAt'] = stamp
            store.put(K_VERSION, v['id'], v)
    target['adopted'] = True
    target['adoptedAt'] = stamp
    target['updatedAt'] = stamp
    store.put(K_VERSION, target['id'], target)
    return prev_id or None


def list_versions(store, project_id: str) -> dict[str, Any]:
    _require_teacher(store)
    project_id = require_id(project_id, name='projectId')
    rows = _versions_for(store, project_id)
    return {'projectId': project_id, 'items': [_copy(v) for v in rows], 'total': len(rows)}


def adopt_version(store, project_id: str, version_id: str) -> dict[str, Any]:
    _require_teacher(store)
    project_id = require_id(project_id, name='projectId')
    version_id = require_id(version_id, name='versionId')
    target = store.get(K_VERSION, version_id)
    if not isinstance(target, dict) or target.get('projectId') != project_id:
        raise Round2NotFound('未找到这个成果版本。')
    stamp = _now()
    with store.transaction():
        prev = _adopt_in_tx(store, _copy(target), stamp)
    if target.get('kind') == 'lesson':
        _refresh_bindings(store, project_id)
    return {'adopted': _copy(store.get(K_VERSION, version_id) or target), 'previousAdoptedId': prev or '',
            'adoptions': list_adoptions(store, project_id)}


def list_adoptions(store, project_id: str) -> dict[str, Any]:
    _require_teacher(store)
    project_id = require_id(project_id, name='projectId')
    all_v = store.list(K_VERSION)
    lesson = _pick_adopted(all_v, project_id, 'lesson')
    exercise = _pick_adopted(all_v, project_id, 'exercise')
    return {'projectId': project_id,
            'lesson': _copy(lesson) if lesson else None,
            'exercise': _copy(exercise) if exercise else None,
            'review': _copy(_pick_adopted(all_v, project_id, 'review')) if _pick_adopted(all_v, project_id, 'review') else None,
            'notice': _notice_for(all_v, project_id)}


# ---- 6A/2C 教师阶段依赖：练习/复测稳定绑定所选教案版本，阶段确认独立
def _binding_doc(store, project_id: str) -> dict[str, Any]:
    doc = store.get(K_BINDING, project_id)
    if not isinstance(doc, dict):
        return {'projectId': project_id, 'stages': {}}
    doc.setdefault('stages', {})
    return doc


def _refresh_bindings(store, project_id: str) -> dict[str, Any]:
    """只解析尚未绑定的阶段；已绑定记录保持稳定，不因后续采用或生成新版而漂移。

    2C：等待中的阶段锁定一次具体的在途生成任务（waitTaskId）。只有该任务真正产出教案版本
    （版本的 generatedByTaskId 等于它）才就绪；同号的其他任务/手工确认不能顶替。被等任务失败或
    取消时等待进入 paused（带原因），不自动换人、不提交任何下游请求，直到教师显式改选。
    """
    bdoc = _binding_doc(store, project_id)
    all_v = _versions_for(store, project_id)
    lesson = _pick_adopted(all_v, project_id, 'lesson')
    changed = False
    for stage in STAGES:
        rec = bdoc['stages'].setdefault(stage, {})
        if rec.get('boundVersionId'):
            continue
        mode = rec.get('mode') or ''
        target = None
        paused = False
        reason = ''
        if mode == 'adopted':
            target = lesson
        elif mode == 'version':
            task_id = rec.get('waitTaskId') or ''
            task = store.get(K_GENTASK, task_id) if task_id else None
            if not task_id or not isinstance(task, dict) or task.get('projectId') != project_id or task.get('kind') != 'lesson':
                paused = True
                reason = '尚未选定在途的教案生成任务；请选择具体任务后再等待，不会按版本序号自动顶替。'
            elif task.get('state') == 'failed':
                paused = True
                reason = '所选教案生成任务已失败，本次等待已暂停；不会用其它任务的结果替代，请重新选择要等待的任务。'
            elif task.get('state') == 'cancelled':
                paused = True
                reason = '所选教案生成任务已取消，本次等待已暂停；不会用其它任务的结果替代，请重新选择要等待的任务。'
            elif task.get('state') == 'completed':
                target = next((v for v in all_v if v.get('kind') == 'lesson' and v.get('generatedByTaskId') == task_id), None)
                if target is None:
                    paused = True
                    reason = '所选生成任务已结束，但没有产出可绑定的教案版本；本次等待已暂停，请重新选择要等待的任务。'
        if target is not None:
            rec.update({'boundVersionId': target['id'], 'boundVersionNumber': int(target.get('number') or 0),
                        'boundTitle': target.get('title') or '', 'boundAt': _now(), 'updatedAt': _now(),
                        'paused': False, 'pauseReason': ''})
            changed = True
        elif mode == 'version' and (bool(rec.get('paused')) != paused or (rec.get('pauseReason') or '') != reason):
            rec.update({'paused': paused, 'pauseReason': reason, 'updatedAt': _now()})
            changed = True
    if changed:
        with store.transaction():
            store.put(K_BINDING, project_id, bdoc)
    return bdoc


def _stage_dependencies_view(store, project_id: str, bdoc: dict[str, Any] | None = None) -> dict[str, Any]:
    bdoc = bdoc if bdoc is not None else _binding_doc(store, project_id)
    all_v = _versions_for(store, project_id)
    adopted = _pick_adopted(all_v, project_id, 'lesson')
    sdoc = store.get(K_STAGE, project_id)
    sdoc = sdoc if isinstance(sdoc, dict) else {'projectId': project_id, 'stages': {}}
    stages: list[dict[str, Any]] = []
    for stage in STAGES:
        rec = (bdoc.get('stages') or {}).get(stage) or {}
        bound_id = rec.get('boundVersionId') or ''
        bound = next((v for v in all_v if v.get('id') == bound_id), None)
        conf = (sdoc.get('stages') or {}).get(stage) or {}
        mode = rec.get('mode') or ''
        stages.append({
            'stage': stage, 'label': KIND_LABEL.get(stage, stage), 'mode': mode,
            'expectedNumber': int(rec.get('expectedNumber') or 0),
            'status': 'ready' if bound else ('paused' if (mode and rec.get('paused')) else ('waiting' if mode else 'unbound')),
            'waitTaskId': rec.get('waitTaskId') or '',
            'pauseReason': (rec.get('pauseReason') or '') if not bound else '',
            'boundVersionId': bound_id,
            'boundVersionNumber': int(bound.get('number') or 0) if bound else 0,
            'boundTitle': (bound.get('title') or '') if bound else '',
            'boundAdopted': bool(bound.get('adopted')) if bound else False,
            'basedOnLessonVersionId': (bound.get('basedOnLessonVersionId') or '') if bound else '',
            'confirmed': bool(conf.get('confirmed')),
            'confirmedAt': conf.get('confirmedAt') or '',
            'confirmedWithVersionId': conf.get('withVersionId') or '',
            'canStart': bool(bound),
            'versions': [_copy(v) for v in all_v if v.get('kind') == stage],
        })
    return {
        'projectId': project_id,
        'lessonVersions': [{'id': v['id'], 'number': int(v.get('number') or 0), 'title': v.get('title') or '',
                            'adopted': bool(v.get('adopted')), 'classId': v.get('classId') or ''}
                           for v in all_v if v.get('kind') == 'lesson'],
        'adoptedLessonVersionId': adopted['id'] if adopted else '',
        'adoptedLessonNumber': int(adopted.get('number') or 0) if adopted else 0,
        'lessonTasks': [{'taskId': t['id'], 'targetNumber': int(t.get('targetNumber') or 0),
                         'state': t.get('state') or 'running', 'versionId': t.get('versionId') or ''}
                        for t in store.list(K_GENTASK)
                        if isinstance(t, dict) and t.get('projectId') == project_id and t.get('kind') == 'lesson'
                        and t.get('state') in ('running', 'completed')],
        'stages': stages,
    }


def get_stage_dependencies(store, project_id: str) -> dict[str, Any]:
    _require_teacher(store)
    project_id = require_id(project_id, name='projectId')
    with store.transaction():
        bdoc = _refresh_bindings(store, project_id)
    return _stage_dependencies_view(store, project_id, bdoc)


def _gen_task_view(task: dict[str, Any]) -> dict[str, Any]:
    return {'taskId': task.get('id') or '', 'projectId': task.get('projectId') or '', 'kind': task.get('kind') or '',
            'state': task.get('state') or 'running', 'targetNumber': int(task.get('targetNumber') or 0),
            'versionId': task.get('versionId') or '', 'reason': task.get('reason') or '',
            'createdAt': task.get('createdAt') or '', 'updatedAt': task.get('updatedAt') or ''}


def register_generation_task(store, project_id: str, body: Any) -> dict[str, Any]:
    """2C：登记一个已经发起的在途生成任务（taskId 为原 /jobs 任务 id），供阶段等待锁定。

    只记录任务身份与它预期产出的版本序号，不创建任何 job、不占运行槽、不调用模型。
    """
    _require_teacher(store)
    project_id = require_id(project_id, name='projectId')
    body = require_dict(body or {})
    task_id = require_id(body.get('taskId'), name='taskId')
    kind = require_choice(body.get('kind') or 'lesson', KINDS)
    existing = store.get(K_GENTASK, task_id)
    if isinstance(existing, dict):
        if existing.get('projectId') != project_id or existing.get('kind') != kind:
            raise Round2Conflict('该任务标识已用于其它成果生成，请重新提交。', code='submission_reused')
        return {'task': _gen_task_view(existing), 'reused': True}
    # 预期序号 = 现有最大序号 + 同项目同类仍在途任务数（先来后到，不保证同号不撞车——撞车时只认任务身份）。
    running = 0
    for t in store.list(K_GENTASK):
        if isinstance(t, dict) and t.get('projectId') == project_id and t.get('kind') == kind and t.get('state') == 'running':
            running += 1
    target = _next_number(store, project_id, kind, '') + running
    stamp = _now()
    doc = {'id': task_id, 'projectId': project_id, 'kind': kind, 'state': 'running', 'targetNumber': target,
           'versionId': '', 'reason': '', 'createdAt': stamp, 'updatedAt': stamp}
    with store.transaction():
        store.put(K_GENTASK, task_id, doc)
    return {'task': _gen_task_view(doc), 'reused': False}


def finish_generation_task(store, project_id: str, task_id: str, body: Any) -> dict[str, Any]:
    """2C：在途生成任务失败/取消时如实结束它；等待它的阶段进入 paused，不会发下游请求。"""
    _require_teacher(store)
    project_id = require_id(project_id, name='projectId')
    task_id = require_id(task_id, name='taskId')
    body = require_dict(body or {})
    state = require_choice(body.get('state'), ('failed', 'cancelled'))
    task = store.get(K_GENTASK, task_id)
    if not isinstance(task, dict) or task.get('projectId') != project_id:
        raise Round2NotFound('未找到这个生成任务。')
    if task.get('state') != 'completed':
        task = _copy(task)
        task.update({'state': state, 'reason': _opt(body.get('reason'), 200), 'updatedAt': _now()})
        with store.transaction():
            store.put(K_GENTASK, task_id, task)
    with store.transaction():
        bdoc = _refresh_bindings(store, project_id)
    return {'task': _gen_task_view(task), 'dependencies': _stage_dependencies_view(store, project_id, bdoc)}


def set_stage_dependency(store, project_id: str, stage: str, body: Any) -> dict[str, Any]:
    """教师显式选择依赖：已采用教案，或等待选中的在途教案生成任务。

    已绑定后再次设置默认不改变，需显式 rebind=true，确保第4版不能抢走第2版的稳定绑定。
    2C：mode=version 必须带 taskId（当时选中的在途生成任务，即原 /jobs 任务 id）。
    只给 expectedNumber 会被拒绝——等待不按版本序号匹配，也不占任何运行槽（不提交 job）。
    """
    _require_teacher(store)
    project_id = require_id(project_id, name='projectId')
    stage = require_choice(stage, STAGES)
    body = require_dict(body or {})
    mode = require_choice(body.get('mode'), ('adopted', 'version'))
    rebind = body.get('rebind') is True
    expected = 0
    wait_task_id = ''
    if mode == 'version':
        raw_task = body.get('taskId')
        if not isinstance(raw_task, str) or not raw_task.strip():
            raise Round2Invalid('等待生成中的版本必须先选定一个正在进行的生成任务（taskId）。')
        wait_task_id = require_id(raw_task.strip(), name='taskId')
        task = store.get(K_GENTASK, wait_task_id)
        if not isinstance(task, dict) or task.get('projectId') != project_id or task.get('kind') != 'lesson':
            raise Round2Conflict('所选生成任务已不可用，请重新选择要等待的任务。', code='dependency_unavailable')
        if task.get('state') not in ('running', 'completed'):
            raise Round2Conflict('所选生成任务已结束，请重新选择要等待的任务。', code='dependency_unavailable')
        expected = int(task.get('targetNumber') or 0)
        if expected < 1:
            expected = _next_number(store, project_id, 'lesson', '')
    bdoc = _binding_doc(store, project_id)
    rec = bdoc['stages'].setdefault(stage, {})
    if rec.get('boundVersionId') and not rebind:
        return {'projectId': project_id, 'unchanged': True, 'binding': _copy(_stage_dependencies_view(store, project_id)['stages'][STAGES.index(stage)]),
                'dependencies': _stage_dependencies_view(store, project_id)}
    rec.clear()
    rec.update({'mode': mode, 'expectedNumber': expected, 'boundVersionId': '', 'waitTaskId': wait_task_id,
                'paused': False, 'pauseReason': '', 'updatedAt': _now()})
    with store.transaction():
        store.put(K_BINDING, project_id, bdoc)
        # 阶段确认只针对当时已就绪的依据；改绑到等待/其它版本后旧确认不再有效，
        # 就绪后仍需教师重新确认，且不影响另一阶段与课堂采用。
        sdoc = store.get(K_STAGE, project_id)
        if isinstance(sdoc, dict) and isinstance(sdoc.get('stages'), dict) and stage in sdoc['stages']:
            sdoc = _copy(sdoc)
            sdoc['stages'].pop(stage, None)
            store.put(K_STAGE, project_id, sdoc)
        bdoc = _refresh_bindings(store, project_id)
    deps = _stage_dependencies_view(store, project_id, bdoc)
    return {'projectId': project_id, 'unchanged': False,
            'binding': deps['stages'][STAGES.index(stage)], 'dependencies': deps}


def confirm_stage(store, project_id: str, stage: str, body: Any) -> dict[str, Any]:
    """独立阶段确认：不改教案/练习采用、不绑定其他阶段、不伪造授课进度。"""
    _require_teacher(store)
    project_id = require_id(project_id, name='projectId')
    stage = require_choice(stage, STAGES)
    body = require_dict(body or {})
    confirmed = body.get('confirmed', True)
    if not isinstance(confirmed, bool):
        raise Round2Invalid('confirmed 必须是布尔值。')
    bdoc = _refresh_bindings(store, project_id)
    rec = (bdoc.get('stages') or {}).get(stage) or {}
    if confirmed and not rec.get('boundVersionId'):
        raise Round2Conflict('所选教案版本尚未就绪，不能确认这一阶段。', code='stage_waiting')
    sdoc = store.get(K_STAGE, project_id)
    sdoc = _copy(sdoc) if isinstance(sdoc, dict) else {'projectId': project_id, 'stages': {}}
    sdoc.setdefault('stages', {})[stage] = {
        'confirmed': confirmed, 'confirmedAt': _now() if confirmed else '',
        'withVersionId': rec.get('boundVersionId') or '' if confirmed else '',
    }
    with store.transaction():
        store.put(K_STAGE, project_id, sdoc)
    return _stage_dependencies_view(store, project_id)


def clear_stage_dependency(store, project_id: str, stage: str) -> dict[str, Any]:
    """2C：教师主动取消等待/依据选择。清空后之后才产出的版本（哪怕来自原被等任务）也不会被误绑。"""
    _require_teacher(store)
    project_id = require_id(project_id, name='projectId')
    stage = require_choice(stage, STAGES)
    bdoc = _binding_doc(store, project_id)
    rec = bdoc['stages'].setdefault(stage, {})
    rec.clear()
    rec['updatedAt'] = _now()
    with store.transaction():
        store.put(K_BINDING, project_id, bdoc)
        sdoc = store.get(K_STAGE, project_id)
        if isinstance(sdoc, dict) and isinstance(sdoc.get('stages'), dict) and stage in sdoc['stages']:
            sdoc = _copy(sdoc)
            sdoc['stages'].pop(stage, None)
            store.put(K_STAGE, project_id, sdoc)
    deps = _stage_dependencies_view(store, project_id, bdoc)
    return {'projectId': project_id, 'cleared': True,
            'binding': deps['stages'][STAGES.index(stage)], 'dependencies': deps}


# ---- 6B 草稿
def get_draft(store, project_id: str) -> dict[str, Any]:
    _require_teacher(store)
    project_id = require_id(project_id, name='projectId')
    doc = store.get(K_DRAFT, project_id)
    return {'projectId': project_id, 'draft': _copy(doc) if isinstance(doc, dict) else None, 'exists': isinstance(doc, dict)}


def put_draft(store, project_id: str, body: Any) -> dict[str, Any]:
    _require_teacher(store)
    project_id = require_id(project_id, name='projectId')
    body = require_dict(body)
    content = require_text(body.get('content'), name='content', max_length=200_000, allow_empty=True)
    existing = store.get(K_DRAFT, project_id)
    rev = body.get('baseRevision')
    if isinstance(existing, dict):
        if not isinstance(rev, int) or rev != int(existing.get('revision') or 0):
            raise Round2Conflict('草稿已在别处修改，本次保存未覆盖手改内容。', code='draft_conflict')
        revision = int(existing.get('revision') or 0) + 1
    else:
        if rev not in (None, 0):
            raise Round2Conflict('草稿已在别处修改，本次保存未覆盖手改内容。', code='draft_conflict')
        revision = 1
    stamp = _now()
    doc = _copy(existing) if isinstance(existing, dict) else {
        'id': project_id, 'projectId': project_id, 'baseVersionId': _opt(body.get('baseVersionId'), 96),
        'lastConfirmedVersionId': '', 'lastConfirmedRevision': -1, 'lastConfirmedContent': '', 'createdAt': stamp,
    }
    doc.update({'content': content, 'revision': revision, 'autoSaved': body.get('autoSaved') is True,
                'updatedAt': stamp})
    if body.get('baseVersionId'):
        doc['baseVersionId'] = require_id(body.get('baseVersionId'), name='baseVersionId')
    with store.transaction():
        store.put(K_DRAFT, project_id, doc)
    return {'saved': True, 'draft': _copy(doc)}


def confirm_draft(store, project_id: str, body: Any) -> dict[str, Any]:
    """手动确认才形成新版；同一草稿重复确认幂等；原版与采用标记不变（除非显式 adopt）。"""
    _require_teacher(store)
    project_id = require_id(project_id, name='projectId')
    body = require_dict(body or {})
    draft = store.get(K_DRAFT, project_id)
    if not isinstance(draft, dict):
        raise Round2NotFound('还没有可确认的草稿。')
    last_id = draft.get('lastConfirmedVersionId') or ''
    if last_id and draft.get('lastConfirmedRevision') == draft.get('revision') and \
            draft.get('lastConfirmedContent') == draft.get('content'):
        existing = store.get(K_VERSION, last_id)
        if isinstance(existing, dict):
            return {'created': False, 'alreadyConfirmed': True, 'version': _copy(existing),
                    'draft': _copy(draft), 'adoptions': list_adoptions(store, project_id)}
    kind = require_choice(body.get('kind') or 'lesson', KINDS)
    title = _opt(body.get('title'), 200)
    base_version = store.get(K_VERSION, draft.get('baseVersionId') or '') if draft.get('baseVersionId') else None
    bound_lesson = None
    if kind in STAGES:
        bdoc = _refresh_bindings(store, project_id)
        rec = (bdoc.get('stages') or {}).get(kind) or {}
        if rec.get('mode') and not rec.get('boundVersionId'):
            raise Round2Conflict('练习/复测正在等待指定教案版本被采用，尚不能确认生成；前一步完成后才会继续。',
                                 code='stage_waiting')
        if rec.get('boundVersionId'):
            candidate = store.get(K_VERSION, rec['boundVersionId'])
            if isinstance(candidate, dict) and candidate.get('kind') == 'lesson':
                bound_lesson = candidate
    if not title:
        title = _opt((base_version or {}).get('title'), 200) or '未命名成果'
    class_id = _opt((base_version or {}).get('classId') or body.get('classId'), 96)
    stamp = _now()
    doc = {
        'id': new_id('ver'), 'projectId': project_id, 'kind': kind, 'classId': class_id,
        'number': _next_number(store, project_id, kind, class_id), 'title': title,
        'content': draft.get('content') or '', 'source': 'edit',
        'subject': _opt((base_version or {}).get('subject'), 60),
        'grade': _opt((base_version or {}).get('grade'), 60),
        'basedOnVersionId': draft.get('baseVersionId') or '', 'basedOnLessonVersionId': '',
        'basedOnLessonNumber': 0, 'adopted': False, 'adoptedAt': '', 'adaptedFrom': '',
        'createdAt': stamp, 'updatedAt': stamp,
    }
    if kind in STAGES and bound_lesson is not None:
        doc['basedOnLessonVersionId'] = bound_lesson['id']
        doc['basedOnLessonNumber'] = int(bound_lesson.get('number') or 0)
    with store.transaction():
        store.put(K_VERSION, doc['id'], doc)
        draft['revision'] = int(draft.get('revision') or 0) + 1
        draft['lastConfirmedVersionId'] = doc['id']
        draft['lastConfirmedRevision'] = draft['revision']
        draft['lastConfirmedContent'] = draft.get('content') or ''
        draft['updatedAt'] = stamp
        store.put(K_DRAFT, project_id, draft)
        if body.get('adopt') is True:
            _adopt_in_tx(store, _copy(doc), stamp)
    if kind == 'lesson':
        _refresh_bindings(store, project_id)
    return {'created': True, 'alreadyConfirmed': False, 'version': _copy(store.get(K_VERSION, doc['id']) or doc),
            'draft': _copy(store.get(K_DRAFT, project_id) or draft), 'adoptions': list_adoptions(store, project_id)}


def revert_draft(store, project_id: str, body: Any) -> dict[str, Any]:
    """把草稿内容切回某个已有版本（如已采用第2版），不改变版本与采用标记。"""
    _require_teacher(store)
    project_id = require_id(project_id, name='projectId')
    body = require_dict(body or {})
    version_id = require_id(body.get('versionId'), name='versionId')
    version = store.get(K_VERSION, version_id)
    if not isinstance(version, dict) or version.get('projectId') != project_id:
        raise Round2NotFound('未找到这个成果版本。')
    draft = store.get(K_DRAFT, project_id)
    stamp = _now()
    doc = _copy(draft) if isinstance(draft, dict) else {
        'id': project_id, 'projectId': project_id, 'lastConfirmedVersionId': '', 'lastConfirmedRevision': -1,
        'lastConfirmedContent': '', 'createdAt': stamp,
    }
    doc.update({'content': version.get('content') or '', 'revision': int(doc.get('revision') or 0) + 1,
                'baseVersionId': version_id, 'autoSaved': False, 'updatedAt': stamp})
    with store.transaction():
        store.put(K_DRAFT, project_id, doc)
    return {'draft': _copy(doc), 'baseVersion': _copy(version)}


def _draft_paragraphs(draft: dict[str, Any]) -> list[str]:
    text = draft.get('content') or ''
    return text.split('\n') if text != '' else []


def _edit_view(e: dict[str, Any], i: int) -> dict[str, Any]:
    return {'id': e.get('id') or f'e{i}', 'op': e['op'], 'index': int(e.get('index', 0)),
            'find': e.get('find', ''), 'text': e.get('text', ''), 'occurrence': int(e.get('occurrence', 0) or 0)}


def _proposal_view(doc: dict[str, Any]) -> dict[str, Any]:
    out = _copy(doc)
    decisions = out.get('decisions') if isinstance(out.get('decisions'), dict) else {}
    out['decisions'] = decisions
    pending = out.get('pendingIds')
    if not isinstance(pending, list):
        pending = [e['id'] for e in out.get('edits') or [] if e['id'] not in decisions] if out.get('status') == 'preview' else []
    out['pendingIds'] = pending
    out['acceptedIds'] = out.get('acceptedIds') or [e['id'] for e in out.get('edits') or [] if decisions.get(e['id']) == 'accept']
    out['ignoredIds'] = out.get('ignoredIds') or [e['id'] for e in out.get('edits') or [] if decisions.get(e['id']) == 'ignore']
    return out


def create_proposal(store, project_id: str, body: Any) -> dict[str, Any]:
    """6C：生成局部/整篇差异预览。只保存预览，不改草稿。"""
    _require_teacher(store)
    project_id = require_id(project_id, name='projectId')
    body = require_dict(body)
    draft = store.get(K_DRAFT, project_id)
    if not isinstance(draft, dict):
        raise Round2NotFound('还没有草稿，无法生成修改预览。')
    base_rev = body.get('baseRevision')
    if isinstance(base_rev, int) and base_rev != int(draft.get('revision') or 0):
        raise Round2Conflict('草稿在预览生成前已被修改，请重新生成差异预览。', code='proposal_stale')
    paras = _draft_paragraphs(draft)
    raw_edits = require_list(body.get('edits'), max_items=50)
    if not raw_edits:
        raise Round2Invalid('修改建议不能为空。')
    edits: list[dict[str, Any]] = []
    for i, raw in enumerate(raw_edits):
        e = require_dict(raw)
        op = require_choice(e.get('op'), ('replace', 'insert', 'delete'))
        index = require_int(e.get('index', -1), minimum=-1, maximum=100_000)
        text = _opt(e.get('text'), 50_000)
        find = _opt(e.get('find'), 50_000)
        occurrence = e.get('occurrence')
        occurrence = require_int(occurrence, minimum=0, maximum=10_000) if occurrence not in (None, '') else 0
        if op == 'insert':
            if index < -1 or index >= len(paras):
                raise Round2Invalid('插入位置不在草稿范围内。')
            if not text.strip():
                raise Round2Invalid('插入内容不能为空。')
        else:
            if occurrence >= 1:
                # 6C 同段多处：按“同文第 N 处（从 1 开始）”定位，绝不默认替换第一处。
                if not find:
                    raise Round2Invalid('按出现次数定位时，原段落文字不能为空。')
                hits = [j for j, p in enumerate(paras) if p == find]
                if len(hits) < occurrence:
                    raise Round2Conflict('预览所依据的原段落已变化或该处原文不存在，请重新生成差异预览。', code='anchor_mismatch')
                if index >= 0 and index != hits[occurrence - 1]:
                    # 位置与次数同时给出但不一致：以显式次数为准仅当位置也指向同文，否则拒绝猜测。
                    raise Round2Conflict('建议的位置与同文出现次数不一致，请核对原文后重新生成预览。', code='anchor_mismatch')
                index = hits[occurrence - 1]
            if index < 0 or index >= len(paras) or paras[index] != find:
                raise Round2Conflict('预览所依据的原段落已变化，请重新生成差异预览。', code='anchor_mismatch')
            if op == 'replace' and not text.strip():
                raise Round2Invalid('替换内容不能为空。')
        edits.append({'id': _opt(e.get('id'), 64) or f'e{i + 1}', 'op': op, 'index': index, 'find': find, 'text': text,
                      'occurrence': occurrence})
    ids = [e['id'] for e in edits]
    if len(set(ids)) != len(ids):
        raise Round2Invalid('修改项标识重复。')
    # insert 是“插入到某段之后”，与同一段的 replace/delete 不重叠；但同类操作在同一位置仍须去重。
    for op_group in (('replace', 'delete'), ('insert',)):
        indexes = [int(e['index']) for e in edits if e['op'] in op_group]
        if len(set(indexes)) != len(indexes):
            raise Round2Invalid('修改建议位置重叠：同一段只能有一条替换/删除建议，也最多插入一段；请合并后再预览。')
    stamp = _now()
    doc = {'id': new_id('prop'), 'projectId': project_id, 'mode': 'whole' if len(edits) > 1 else 'local',
           'draftRevision': int(draft.get('revision') or 0), 'baseDraft': draft.get('content') or '',
           'edits': edits, 'appliedIds': [], 'ignoredIds': [], 'status': 'preview',
           'decisions': {}, 'pendingIds': ids, 'acceptedIds': [],
           'undo': None, 'createdAt': stamp, 'updatedAt': stamp}
    with store.transaction():
        store.put(K_PROPOSAL, doc['id'], doc)
    return {'proposal': _proposal_view(doc), 'draft': _copy(draft)}


def _get_proposal(store, proposal_id: str) -> dict[str, Any]:
    doc = store.get(K_PROPOSAL, require_id(proposal_id, name='proposalId'))
    if not isinstance(doc, dict):
        raise Round2NotFound('未找到这条修改建议。')
    return doc


def get_proposal(store, proposal_id: str) -> dict[str, Any]:
    _require_teacher(store)
    doc = _get_proposal(store, proposal_id)
    draft = store.get(K_DRAFT, doc['projectId'])
    return {'proposal': _proposal_view(doc), 'draft': _copy(draft) if isinstance(draft, dict) else None}


def _apply_edits(paras: list[str], edits: list[dict[str, Any]]) -> list[str]:
    """按原段落下标应用编辑：insert 插在 index 段之后（index=-1 为最前），replace/delete 作用于 index 段。"""
    by_index: dict[int, list[dict[str, Any]]] = {}
    for e in edits:
        by_index.setdefault(int(e['index']), []).append(e)
    out: list[str] = []
    for i in range(-1, len(paras)):
        if i >= 0:
            done = False
            for e in by_index.get(i, []):
                if e['op'] == 'replace':
                    out.append(e['text'])
                    done = True
                elif e['op'] == 'delete':
                    done = True
            if not done:
                out.append(paras[i])
        for e in by_index.get(i, []):
            if e['op'] == 'insert':
                out.append(e['text'])
    return out


def apply_proposal(store, proposal_id: str, body: Any) -> dict[str, Any]:
    """确认后应用：全部接受 / 部分接受 / 忽略；冲突时整批不落地；重复确认幂等；记录可撤销快照。"""
    _require_teacher(store)
    doc = _get_proposal(store, proposal_id)
    body = require_dict(body or {})
    draft = store.get(K_DRAFT, doc['projectId'])
    if not isinstance(draft, dict):
        raise Round2NotFound('草稿不存在。')
    if doc.get('status') == 'applied':
        return {'applied': False, 'alreadyApplied': True, 'proposal': _proposal_view(doc), 'draft': _copy(draft),
                'appliedIds': doc.get('appliedIds') or [], 'ignoredIds': doc.get('ignoredIds') or [], 'conflicts': []}
    if doc.get('status') in ('cancelled', 'undone'):
        raise Round2Conflict('这条修改建议已取消或已撤销，请重新生成预览。')
    accept = body.get('accept', 'all')
    ignore = body.get('ignore') or []
    ignore_ids = [str(x) for x in require_list(ignore, max_items=50)] if isinstance(ignore, list) else []
    if accept == 'all':
        chosen = [e for e in doc['edits'] if e['id'] not in ignore_ids]
    elif isinstance(accept, list):
        chosen = [e for e in doc['edits'] if e['id'] in {str(x) for x in accept} and e['id'] not in ignore_ids]
    else:
        raise Round2Invalid('请选择要接受或忽略的修改项。')
    if not chosen:
        raise Round2Invalid('没有可应用的修改项。')
    current = draft.get('content') or ''
    if current != doc.get('baseDraft'):
        raise Round2Conflict('草稿在预览后已被手动修改，为避免覆盖手改，本条修改未应用；请重新生成预览。', code='proposal_conflict')
    paras = current.split('\n') if current != '' else []
    # 锚点复核：任何 replace/delete 的原段落必须仍等于预览时的原文。
    conflict_ids: list[str] = []
    for e in chosen:
        idx = int(e['index'])
        if e['op'] in ('replace', 'delete') and (idx < 0 or idx >= len(paras) or paras[idx] != e.get('find', '')):
            conflict_ids.append(e['id'])
    if conflict_ids:
        raise Round2Conflict('修改所依据的原段落已变化，本条修改未应用；草稿保持不变。', code='proposal_conflict')
    new_paras = _apply_edits(paras, chosen)
    chosen_ids = [e['id'] for e in chosen]
    stamp = _now()
    undo = {'content': current, 'revisionBefore': int(draft.get('revision') or 0)}
    with store.transaction():
        draft['content'] = '\n'.join(new_paras)
        draft['revision'] = int(draft.get('revision') or 0) + 1
        draft['updatedAt'] = stamp
        draft['autoSaved'] = False
        store.put(K_DRAFT, doc['projectId'], draft)
        doc['status'] = 'applied'
        doc['appliedIds'] = chosen_ids
        doc['ignoredIds'] = [e['id'] for e in doc['edits'] if e['id'] not in chosen_ids]
        doc['appliedAt'] = stamp
        doc['updatedAt'] = stamp
        doc['undo'] = dict(undo, reportRevision=int(draft.get('revision') or 0))
        store.put(K_PROPOSAL, doc['id'], doc)
    return {'applied': True, 'alreadyApplied': False, 'proposal': _proposal_view(doc), 'draft': _copy(draft),
            'appliedIds': chosen_ids, 'ignoredIds': doc['ignoredIds'], 'conflicts': []}


def decide_proposal(store, proposal_id: str, body: Any) -> dict[str, Any]:
    """6C 逐项接受/忽略：全部项都有决定前不改草稿；最后一项决定时整批落地已接受项。

    被忽略项始终保留原文；审阅中手改或锚点变化时拒绝并保持手改，不部分覆盖。
    """
    _require_teacher(store)
    doc = _get_proposal(store, proposal_id)
    body = require_dict(body or {})
    draft = store.get(K_DRAFT, doc['projectId'])
    if not isinstance(draft, dict):
        raise Round2NotFound('草稿不存在。')
    if doc.get('status') == 'applied':
        return {'applied': False, 'alreadyApplied': True, 'proposal': _proposal_view(doc), 'draft': _copy(draft),
                'appliedIds': doc.get('appliedIds') or [], 'ignoredIds': doc.get('ignoredIds') or [], 'conflicts': []}
    if doc.get('status') in ('cancelled', 'undone', 'ignored'):
        raise Round2Conflict('这条修改建议已取消或已撤销，请重新生成预览。')
    raw = body.get('decisions')
    if raw is None and body.get('id') is not None:
        raw = [{'id': body.get('id'), 'decision': body.get('decision')}]
    raw = require_list(raw, max_items=50)
    if not raw:
        raise Round2Invalid('请为至少一条修改项选择接受或忽略。')
    edit_ids = [e['id'] for e in doc['edits']]
    decisions = dict(doc.get('decisions') or {})
    for item in raw:
        row = require_dict(item)
        eid = require_id(row.get('id'), name='id')
        if eid not in edit_ids:
            raise Round2Invalid('修改项不存在或不属于本条建议。')
        decision = require_choice(row.get('decision'), ('accept', 'ignore'))
        if eid in decisions and decisions[eid] != decision:
            raise Round2Conflict('该修改项已有不同决定，不能重复改写；请重新生成预览。')
        decisions[eid] = decision
    current = draft.get('content') or ''
    if current != doc.get('baseDraft'):
        raise Round2Conflict('草稿在预览后已被手动修改，为避免覆盖手改，本条修改未应用；请重新生成预览。',
                             code='proposal_conflict')
    accepted = [e for e in doc['edits'] if decisions.get(e['id']) == 'accept']
    pending = [e['id'] for e in doc['edits'] if e['id'] not in decisions]
    paras = current.split('\n') if current != '' else []
    new_paras = _apply_edits(paras, accepted)
    stamp = _now()
    doc['decisions'] = decisions
    doc['pendingIds'] = pending
    doc['acceptedIds'] = [e['id'] for e in accepted]
    doc['ignoredIds'] = [e['id'] for e in doc['edits'] if decisions.get(e['id']) == 'ignore']
    if pending:
        doc['updatedAt'] = stamp
        with store.transaction():
            store.put(K_PROPOSAL, doc['id'], doc)
        return {'applied': False, 'partial': True, 'pendingIds': pending,
                'acceptedIds': doc['acceptedIds'], 'ignoredIds': doc['ignoredIds'],
                'proposal': _proposal_view(doc), 'draft': _copy(draft),
                'previewContent': '\n'.join(new_paras)}
    if not accepted:
        doc['status'] = 'ignored'
        doc['ignoredAll'] = True
        doc['updatedAt'] = stamp
        with store.transaction():
            store.put(K_PROPOSAL, doc['id'], doc)
        return {'applied': False, 'ignoredAll': True, 'proposal': _proposal_view(doc), 'draft': _copy(draft),
                'appliedIds': [], 'ignoredIds': doc['ignoredIds'], 'conflicts': []}
    # 最终决定落地：再次复核所有已接受项的锚点，任何不符整批不落地。
    for e in accepted:
        idx = int(e['index'])
        if e['op'] in ('replace', 'delete') and (idx < 0 or idx >= len(paras) or paras[idx] != e.get('find', '')):
            raise Round2Conflict('修改所依据的原段落已变化，本条修改未应用；草稿保持不变。', code='proposal_conflict')
    undo = {'content': current, 'revisionBefore': int(draft.get('revision') or 0)}
    with store.transaction():
        draft['content'] = '\n'.join(new_paras)
        draft['revision'] = int(draft.get('revision') or 0) + 1
        draft['updatedAt'] = stamp
        draft['autoSaved'] = False
        store.put(K_DRAFT, doc['projectId'], draft)
        doc['status'] = 'applied'
        doc['appliedIds'] = [e['id'] for e in accepted]
        doc['appliedAt'] = stamp
        doc['updatedAt'] = stamp
        doc['undo'] = dict(undo, reportRevision=int(draft.get('revision') or 0))
        store.put(K_PROPOSAL, doc['id'], doc)
    return {'applied': True, 'alreadyApplied': False, 'proposal': _proposal_view(doc), 'draft': _copy(draft),
            'appliedIds': doc['appliedIds'], 'ignoredIds': doc['ignoredIds'], 'conflicts': [],
            'previewContent': draft['content']}


def undo_proposal(store, proposal_id: str) -> dict[str, Any]:
    """整批撤销：仅在草稿自应用后未再改动时恢复应用前内容；已采用版本与忽略项不受影响。"""
    _require_teacher(store)
    doc = _get_proposal(store, proposal_id)
    if doc.get('status') != 'applied':
        raise Round2Conflict('只有已应用且未撤销的修改可以撤销。')
    draft = store.get(K_DRAFT, doc['projectId'])
    undo = doc.get('undo') or {}
    if not isinstance(draft, dict) or int(draft.get('revision') or 0) != int(undo.get('reportRevision') or -1):
        raise Round2Conflict('草稿在应用之后又有新修改，不能整批撤销；手改内容已保留。')
    stamp = _now()
    with store.transaction():
        draft['content'] = undo.get('content') or ''
        draft['revision'] = int(draft.get('revision') or 0) + 1
        draft['updatedAt'] = stamp
        store.put(K_DRAFT, doc['projectId'], draft)
        doc['status'] = 'undone'
        doc['undoneAt'] = stamp
        doc['updatedAt'] = stamp
        store.put(K_PROPOSAL, doc['id'], doc)
    return {'undone': True, 'proposal': _proposal_view(doc), 'draft': _copy(draft)}


def cancel_proposal(store, proposal_id: str) -> dict[str, Any]:
    _require_teacher(store)
    doc = _get_proposal(store, proposal_id)
    if doc.get('status') == 'preview':
        doc['status'] = 'cancelled'
        doc['updatedAt'] = _now()
        with store.transaction():
            store.put(K_PROPOSAL, doc['id'], doc)
    elif doc.get('status') == 'applied':
        raise Round2Conflict('已应用的修改请使用撤销。')
    draft = store.get(K_DRAFT, doc['projectId'])
    return {'cancelled': True, 'proposal': _proposal_view(doc), 'draft': _copy(draft) if isinstance(draft, dict) else None}


def _desktop_project_payload(value: Any) -> dict[str, Any] | None:
    """校验桌面端随项目一起交付的本地快照；只允许写回固定项目仓库。"""
    if value is None:
        return None
    payload = require_dict(value)
    if payload.get('kind') != 'desktop-project-v1':
        raise Round2Invalid('项目回收站快照格式不正确。')
    file_name = payload.get('file')
    if not isinstance(file_name, str) or file_name not in DESKTOP_PROJECT_FILES:
        raise Round2Invalid('项目回收站快照的本地仓库无效。')
    project = require_dict(payload.get('project'))
    local_id = project.get('Id') or project.get('id')
    if not isinstance(local_id, str) or not local_id.strip() or len(local_id) > 96:
        raise Round2Invalid('项目回收站快照缺少本机项目标识。')
    return {'kind': 'desktop-project-v1', 'file': file_name, 'project': project}


def _restore_project_bundle(store, item: dict[str, Any], moment) -> dict[str, Any]:
    """在回收站同一事务里恢复整个成果包；先完成全部冲突检查，再按原标识写回。"""
    payload = item.get('payload')
    if not isinstance(payload, dict) or payload.get('kind') != PROJECT_BUNDLE_KIND:
        raise Round2Invalid('回收站中的项目快照不完整，未恢复。')
    project_id = require_id(payload.get('projectId'), name='projectId')
    documents = payload.get('documents')
    favorites = payload.get('favoriteItems')
    if not isinstance(documents, list) or not isinstance(favorites, list):
        raise Round2Invalid('回收站中的项目快照不完整，未恢复。')
    # 原位置只要出现同课题的任一现行成果文档，就拒绝覆盖；分类/班级/导出等独立资料不算冲突。
    for kind in PROJECT_BUNDLE_KINDS:
        if any(d.get('projectId') == project_id for d in store.list(kind)):
            raise Round2Conflict('原位置已有该课题的新内容或成果，未恢复；回收站条目仍保留。',
                                 code='restore_conflict')
    restored_docs: list[tuple[str, dict[str, Any]]] = []
    for rec in documents:
        if not isinstance(rec, dict) or rec.get('kind') not in PROJECT_BUNDLE_KINDS:
            raise Round2Invalid('回收站中的项目快照不完整，未恢复。')
        kind, doc = rec['kind'], rec.get('doc')
        if not isinstance(doc, dict) or doc.get('projectId') != project_id:
            raise Round2Invalid('回收站中的项目快照不完整，未恢复。')
        doc_id = require_text(doc.get('id'), name='id', max_length=96)
        if store.exists(kind, doc_id):
            raise Round2Conflict('原位置已有同标识的成果内容，未恢复；回收站条目仍保留。',
                                 code='restore_conflict')
        restored_docs.append((kind, _copy(doc)))
    restored_favorites: list[dict[str, Any]] = []
    for fav in favorites:
        if not isinstance(fav, dict) or fav.get('archived'):
            raise Round2Invalid('回收站中的项目快照不完整，未恢复。')
        fav_id = require_text(fav.get('id'), name='id', max_length=96)
        if store.exists(K_ITEM, fav_id):
            raise Round2Conflict('原位置已有同标识的收藏记录，未恢复；回收站条目仍保留。',
                                 code='restore_conflict')
        restored_favorites.append(_copy(fav))
    stamp = iso(moment)
    for kind, doc in restored_docs:
        doc['updatedAt'] = stamp
        store.put(kind, doc['id'], doc)
    for fav in restored_favorites:
        fav['updatedAt'] = stamp
        store.put(K_ITEM, fav['id'], fav)
    # 仅完成历史任务随原稿恢复；删除时仍在途、失败或取消的生成不因恢复而重新生效。
    _refresh_bindings(store, project_id)
    return {'restoredProjectId': project_id, 'restoredDocuments': len(restored_docs),
            'restoredFavorites': len(restored_favorites), 'preservedArchives': int(payload.get('preservedArchives') or 0)}


trash_store.register_restore_hook(PROJECT_TRASH_SOURCE, _restore_project_bundle)


def move_project_to_trash(store, project_id: str, body: Any = None) -> dict[str, Any]:
    """把课题的成果、草稿、绑定、审阅、适配稿与失效收藏快照一起移入加密回收站。

    独立归档完全不改；仅收藏的快捷入口从现行库移除但随项目包保存，项目恢复后按原标识重建。
    成果文档的移除与回收站快照写入在同一数据库事务；返回的 deleted/removedFavorites 等字段
    保留旧删除接口的观测口径，另给出 trashId 供恢复与补偿。
    """
    _require_teacher(store)
    project_id = require_id(project_id, name='projectId')
    body = require_dict(body) if body is not None else {}
    desktop = _desktop_project_payload(body.get('desktopProject'))
    stamp = _now()
    with store.transaction():
        documents: list[dict[str, Any]] = []
        removal_refs: list[tuple[str, str]] = []
        removed_ids: set[str] = set()
        removed_count = 0
        for kind in PROJECT_BUNDLE_KINDS:
            for doc in store.list(kind):
                if not isinstance(doc, dict) or doc.get('projectId') != project_id:
                    continue
                removed_count += 1
                removal_refs.append((kind, doc['id']))
                if kind == K_VERSION:
                    removed_ids.add(doc['id'])
                # 在途/失败/取消的生成只做停止清理，不放入可恢复的文档快照。
                if kind == K_GENTASK and doc.get('state') != 'completed':
                    continue
                documents.append({'kind': kind, 'id': doc['id'], 'doc': _copy(doc)})
        favorite_items: list[dict[str, Any]] = []
        preserved = 0
        for doc in store.list(K_ITEM):
            if not isinstance(doc, dict) or doc.get('sourceVersionId') not in removed_ids:
                continue
            if doc.get('archived'):
                # 独立归档连同标签、本地索引与收藏标记保持原样，不随原课题移入或清理。
                preserved += 1
            else:
                favorite_items.append(_copy(doc))
        title = _opt(body.get('title'), 200)
        if not title:
            from .teaching import K_PROJECT
            project = store.get(K_PROJECT, project_id)
            title = _opt((project or {}).get('title'), 200)
        if not title:
            title = next((_opt(rec['doc'].get('title'), 200) for rec in documents if rec['kind'] == K_VERSION), '')
        if not documents and not favorite_items and desktop is None:
            raise Round2NotFound('未找到要移入回收站的教学项目内容。')
        bundle = {'kind': PROJECT_BUNDLE_KIND, 'projectId': project_id, 'documents': documents,
                  'favoriteItems': favorite_items, 'deleted': removed_count,
                  'removedFavorites': len(favorite_items), 'preservedArchives': preserved}
        moved = trash_store.move_to_trash(store, source_kind=PROJECT_TRASH_SOURCE, source_id=project_id,
                                          title=title or '未命名教学项目', payload=bundle,
                                          client_payload=desktop)
        if moved.get('alreadyTrashed'):
            raw_item = store.get(trash_store.KIND_ITEM, moved['item']['id']) or {}
            old = raw_item.get('payload') if isinstance(raw_item.get('payload'), dict) else {}
            return {'deleted': int(old.get('deleted') or 0), 'projectId': project_id,
                    'removedFavorites': int(old.get('removedFavorites') or 0),
                    'preservedArchives': int(old.get('preservedArchives') or 0),
                    'trashId': moved['item']['id'], 'alreadyTrashed': True, 'item': moved['item']}
        for kind, doc_id in removal_refs:
            store.delete(kind, doc_id)
        for doc in favorite_items:
            store.delete(K_ITEM, doc['id'])
        return {'deleted': removed_count, 'deletedDocuments': removed_count, 'projectId': project_id,
                'removedFavorites': len(favorite_items), 'preservedArchives': preserved,
                'trashId': moved['item']['id'], 'alreadyTrashed': False, 'item': moved['item']}


def delete_project_versions(store, project_id: str) -> dict[str, Any]:
    """兼容旧调用：课题删除现在统一移入回收站，不再永久清理。"""
    return move_project_to_trash(store, project_id, None)


# =========================================================================== 7A/7B/7C 归档、适配、导出
def _item_view(item: dict[str, Any], all_versions: list[dict[str, Any]] | None = None) -> dict[str, Any]:
    out = _copy(item)
    alive = any(v.get('id') == item.get('sourceVersionId') for v in (all_versions or [])) if item.get('sourceVersionId') else True
    if item.get('archived'):
        out['state'] = 'archived'
    elif not alive:
        out['state'] = 'stale'
        out['content'] = ''
        out['excerpt'] = ''
        out['title'] = ''
        out['tags'] = []
        out['subject'] = ''
        out['grade'] = ''
    else:
        out['state'] = 'favorite'
        # 收藏只是快捷入口：绝不保留/回传正文副本或索引摘录。
        out['content'] = ''
        out['excerpt'] = ''
        return out
    out['excerpt'] = (out.get('excerpt') if out.get('state') == 'stale' else (item.get('content') or '')[:120])
    return out


def list_library(store, query: str = '', subject: str = '', tag: str = '', kind: str = '', grade: str = '') -> dict[str, Any]:
    _require_teacher(store)
    all_v = store.list(K_VERSION)
    q = (query or '').strip().lower()
    items = []
    for raw in store.list(K_ITEM):
        view = _item_view(raw, all_v)
        if view.get('state') == 'stale':
            continue
        if not view.get('archived') and not view.get('favorite'):
            continue
        if subject and view.get('subject') != subject:
            continue
        if grade and view.get('grade') != grade:
            continue
        if kind and view.get('kind') != kind:
            continue
        if tag and tag not in (view.get('tags') or []):
            continue
        if q:
            if view['state'] == 'stale':
                continue  # 已失效的仅收藏项不可经检索/残留索引恢复正文
            hay = ' '.join([view.get('title') or '', view.get('subject') or '', ' '.join(view.get('tags') or []),
                            view.get('content') or ''])
            if q not in hay.lower():
                continue
        items.append(view)
    items.sort(key=lambda i: (str(i.get('updatedAt') or ''), str(i.get('id') or '')), reverse=True)
    return {'items': items, 'total': len(items),
            'query': {'query': query, 'subject': subject, 'tag': tag, 'kind': kind, 'grade': grade}}


def create_library_item(store, body: Any) -> dict[str, Any]:
    """手动收录：archive=归档并保存正文快照；favorite=仅快捷入口（不复制正文）。"""
    _require_teacher(store)
    body = require_dict(body)
    version_id = body.get('versionId')
    version = store.get(K_VERSION, require_id(version_id, name='versionId')) if version_id else None
    if version_id and not isinstance(version, dict):
        raise Round2NotFound('未找到要收录的成果版本。')
    archive = body.get('archive') is True
    favorite = body.get('favorite') is True
    if not archive and not favorite:
        raise Round2Invalid('请选择归档或收藏。')
    title = require_text(body.get('title') or (version or {}).get('title'), name='title', max_length=200).strip()
    kind = require_choice(body.get('kind') or (version or {}).get('kind') or 'lesson', KINDS)
    subject = _opt(body.get('subject') or (version or {}).get('subject'), 60)
    grade = _opt(body.get('grade') or (version or {}).get('grade'), 60)
    tags = _tags(body.get('tags'))
    stamp = _now()
    if version is not None:
        for raw in store.list(K_ITEM):
            if raw.get('sourceVersionId') == version['id']:
                raw['favorite'] = raw.get('favorite') or favorite
                if archive and not raw.get('archived'):
                    raw['archived'] = True
                    raw['content'] = version.get('content') or ''
                if not raw.get('archived'):
                    raw['content'] = ''
                if body.get('tags') is not None:
                    raw['tags'] = tags
                if body.get('title') is not None:
                    raw['title'] = title
                raw['updatedAt'] = stamp
                with store.transaction():
                    store.put(K_ITEM, raw['id'], raw)
                return {'item': _item_view(raw, store.list(K_VERSION)), 'deduped': True}
    doc = {
        'id': new_id('lib'), 'title': title, 'kind': kind, 'subject': subject, 'grade': grade, 'tags': tags,
        'archived': archive, 'favorite': favorite,
        'content': (version.get('content') or '') if (archive and version) else '',
        'sourceVersionId': (version or {}).get('id') or '', 'sourceProjectId': (version or {}).get('projectId') or '',
        'sourceNumber': int((version or {}).get('number') or 0), 'originClassId': _opt((version or {}).get('classId'), 96),
        'classId': '', 'reusedFrom': '', 'createdAt': stamp, 'updatedAt': stamp,
    }
    with store.transaction():
        store.put(K_ITEM, doc['id'], doc)
    return {'item': _item_view(doc, store.list(K_VERSION)), 'deduped': False}


def _tags(value: Any) -> list[str]:
    if value is None:
        return []
    raw = require_list(value, max_items=20)
    out = []
    for t in raw:
        if not isinstance(t, str) or not t.strip() or len(t.strip()) > 40:
            raise Round2Invalid('标签格式不正确。')
        if t.strip() not in out:
            out.append(t.strip())
    return out


def update_library_item(store, item_id: str, body: Any) -> dict[str, Any]:
    _require_teacher(store)
    item = store.get(K_ITEM, require_id(item_id, name='itemId'))
    if not isinstance(item, dict):
        raise Round2NotFound('未找到这条收藏或归档。')
    body = require_dict(body)
    if 'tags' in body:
        item['tags'] = _tags(body.get('tags'))
    if 'title' in body and body.get('title') is not None:
        item['title'] = require_text(body.get('title'), name='title', max_length=200).strip()
    if 'favorite' in body:
        item['favorite'] = require_bool(body.get('favorite'))
    if not item.get('favorite') and not item.get('archived'):
        # 取消仅收藏入口：删除索引/快捷入口本身，不影响原成果；归档项则只移除收藏标记。
        with store.transaction():
            store.delete(K_ITEM, item['id'])
        return {'item': None, 'id': item['id'], 'deleted': True, 'removedFavorite': True}
    item['updatedAt'] = _now()
    with store.transaction():
        store.put(K_ITEM, item['id'], item)
    return {'item': _item_view(item, store.list(K_VERSION))}


def delete_library_item(store, item_id: str) -> dict[str, Any]:
    """删除归档或收藏快捷入口时先移入加密回收站，保留原标识，可恢复或彻底清理。"""
    _require_teacher(store)
    item_id = require_id(item_id, name='itemId')
    item = store.get(K_ITEM, item_id)
    if not isinstance(item, dict):
        raise Round2NotFound('未找到这条收藏或归档。')
    archived = bool(item.get('archived'))
    source_kind = ARCHIVE_TRASH_SOURCE if archived else FAVORITE_TRASH_SOURCE
    moved = trash_store.move_to_trash(store, source_kind=source_kind, source_id=item_id,
                                      title=item.get('title') or '', payload=item, restore_kind=K_ITEM,
                                      home_kind=K_ITEM)
    return {'deleted': True, 'id': item_id, 'trashId': moved['item']['id'],
            'alreadyTrashed': bool(moved.get('alreadyTrashed')),
            'archived': archived, 'item': moved['item']}


def reuse_library_item(store, item_id: str, body: Any = None) -> dict[str, Any]:
    """复用归档到独立新课题：复制正文到未采用的新版本，不带原班/背景/进度/采用；库内副本独立可改。"""
    _require_teacher(store)
    item = store.get(K_ITEM, require_id(item_id, name='itemId'))
    if not isinstance(item, dict):
        raise Round2NotFound('未找到这条收藏或归档。')
    if not item.get('archived') or not (item.get('content') or '').strip():
        raise Round2Conflict('仅有收藏入口的内容不能复用；请先归档保存正文快照。')
    body = require_dict(body or {})
    target_project_id = _opt(body.get('targetProjectId'), 96)
    stamp = _now()
    copy = {
        'id': new_id('lib'), 'title': (item.get('title') or '未命名') + '（复用）', 'kind': item.get('kind') or 'lesson',
        'subject': item.get('subject') or '', 'grade': item.get('grade') or '', 'tags': list(item.get('tags') or []),
        'archived': True, 'favorite': True, 'content': item.get('content') or '', 'sourceVersionId': '',
        'sourceProjectId': '', 'sourceNumber': 0, 'originClassId': '', 'classId': '', 'reusedFrom': item['id'],
        'createdAt': stamp, 'updatedAt': stamp,
    }
    with store.transaction():
        store.put(K_ITEM, copy['id'], copy)
        if target_project_id:
            from .teaching import K_PROJECT
            project = store.get(K_PROJECT, require_id(target_project_id, name='targetProjectId'))
            if not isinstance(project, dict):
                raise Round2NotFound('未找到要复用到的新课题。')
        else:
            from . import teaching as _teaching
            made = _teaching.create_project(store, {
                'title': _opt(body.get('targetTitle'), 200) or (item.get('title') or '未命名') + '（跨年复用）',
                'subject': item.get('subject') or '', 'grade': item.get('grade') or '',
                'background': '', 'goals': [],
            })
            project = made.get('project')
            if not isinstance(project, dict):
                raise Round2Conflict('未能创建复用课题。')
        created = create_version(store, {
            'projectId': project['id'], 'kind': item.get('kind') or 'lesson',
            'title': item.get('title') or '未命名成果', 'content': item.get('content') or '',
            'source': 'reuse', 'adopt': False, 'classId': '',
            'subject': item.get('subject') or '', 'grade': item.get('grade') or '',
        })
        version = created['version']
    return {'item': _item_view(copy, store.list(K_VERSION)), 'inheritsClassContext': False, 'adoptionCopied': False,
            'backgroundCopied': False, 'project': _copy(project), 'version': _copy(version)}


def update_library_content(store, item_id: str, body: Any) -> dict[str, Any]:
    """仅允许修改复用副本；归档原文是不可变快照，改写副本不得回写原文。"""
    _require_teacher(store)
    item = store.get(K_ITEM, require_id(item_id, name='itemId'))
    if not isinstance(item, dict):
        raise Round2NotFound('未找到这条收藏或归档。')
    if not item.get('archived') or not item.get('reusedFrom'):
        raise Round2Conflict('仅复用副本可编辑正文；归档原文保持只读。')
    body = require_dict(body)
    item['content'] = require_text(body.get('content'), name='content', max_length=200_000, allow_empty=True)
    item['updatedAt'] = _now()
    with store.transaction():
        store.put(K_ITEM, item['id'], item)
    return {'item': _item_view(item, store.list(K_VERSION))}


def _adapt_lines(text: Any) -> list[str]:
    return (text or '').split('\n') if text else []


def _adapt_work_view(work: dict[str, Any]) -> dict[str, Any]:
    out = _copy(work)
    out['undoAvailable'] = bool(work.get('undo'))
    out.pop('undo', None)
    return out


def _general_lesson_source(store, source_id: str) -> dict[str, Any]:
    source = store.get(K_VERSION, source_id)
    if not isinstance(source, dict):
        raise Round2NotFound('未找到要适配的通用教案版本。')
    if source.get('kind') != 'lesson' or source.get('classId') or source.get('adaptedFrom'):
        raise Round2Conflict('只能从通用教案版本生成或同步班级适配稿。', code='adaptation_source_invalid')
    return source


def _adapt_diff(old_p: list[str], cur_p: list[str], new_p: list[str]) -> list[dict[str, Any]]:
    """按段比较通用底稿/本班工作稿/新通用版；只有双方都未改的段落可进入批量。"""
    items: list[dict[str, Any]] = []
    for i in range(max(len(old_p), len(cur_p), len(new_p))):
        old_t = old_p[i] if i < len(old_p) else ''
        cur_t = cur_p[i] if i < len(cur_p) else ''
        new_t = new_p[i] if i < len(new_p) else ''
        if old_t == new_t:
            continue
        has_old, has_cur, has_new = i < len(old_p), i < len(cur_p), i < len(new_p)
        local_modified = (cur_t != old_t) if has_cur else has_old
        already = has_cur and cur_t == new_t
        reason = ''
        local_deleted = has_old and not has_cur and old_t != ''
        source_deleted = has_old and not has_new and old_t != ''
        if already:
            reason = 'already_applied'
        elif local_deleted:
            reason = 'local_deleted'
        elif source_deleted:
            reason = 'source_deleted'
        elif local_modified:
            reason = 'both_modified'
        conflict = not already and reason != ''
        items.append({'index': i, 'oldText': old_t, 'newText': new_t, 'currentText': cur_t,
                      'localModified': local_modified, 'conflict': conflict, 'alreadyApplied': already,
                      'canBatch': not conflict and not already, 'reason': reason,
                      'localDeleted': local_deleted, 'sourceDeleted': source_deleted})
    return items


def _adapt_pending(items: list[dict[str, Any]]) -> list[int]:
    return [int(it['index']) for it in items if not it.get('alreadyApplied')]


def make_adaptation(store, body: Any) -> dict[str, Any]:
    """7A：为一个目标班建立独立工作稿/适配候选版；不自动采用，不触碰通用/其他班。"""
    _require_teacher(store)
    body = require_dict(body)
    source_id = require_id(body.get('sourceVersionId'), name='sourceVersionId')
    source = _general_lesson_source(store, source_id)
    class_id = require_text(body.get('classId'), name='classId', max_length=96).strip()
    if not isinstance(store.get(K_CLASS, class_id), dict):
        raise Round2NotFound('未找到这个班级档案；请从第5阶段班级档案选择真实班级，不按名称推断资料。')
    content = require_text(body['content'] if body.get('content') is not None else (source.get('content') or ''),
                           name='content', max_length=200_000)
    stamp = _now()
    pid = source.get('projectId') or ''
    doc = {
        'id': new_id('ver'), 'projectId': pid, 'kind': 'lesson', 'classId': class_id,
        'number': _next_number(store, pid, 'lesson', class_id) if pid else 1,
        'title': _opt(body.get('title'), 200) or source.get('title') or '未命名教案', 'content': content,
        'source': 'adapt', 'subject': _opt(source.get('subject'), 60), 'grade': _opt(source.get('grade'), 60),
        'basedOnVersionId': source_id, 'basedOnLessonVersionId': '', 'basedOnLessonNumber': 0,
        'adopted': False, 'adoptedAt': '', 'adaptedFrom': source_id, 'createdAt': stamp, 'updatedAt': stamp,
    }
    work = {
        'id': new_id('adaptdraft'), 'projectId': pid, 'kind': 'lesson', 'classId': class_id,
        'adaptationVersionId': doc['id'], 'baseSourceVersionId': source_id, 'title': doc['title'],
        'subject': doc['subject'], 'grade': doc['grade'], 'content': content, 'revision': 1,
        'autoSaved': False, 'lastConfirmedVersionId': doc['id'], 'lastConfirmedRevision': 1,
        'lastConfirmedContent': content, 'lastSync': None, 'undo': None, 'createdAt': stamp, 'updatedAt': stamp,
    }
    with store.transaction():
        store.put(K_VERSION, doc['id'], doc)
        store.put(K_ADAPTWORK, work['id'], work)
    return {'version': _copy(doc), 'draft': _adapt_work_view(work), 'adaptedFrom': source_id,
            'classId': class_id, 'onlyThisClass': True}


def _adaptations(store) -> list[dict[str, Any]]:
    return [v for v in store.list(K_VERSION) if v.get('source') == 'adapt' and v.get('adaptedFrom')]


def adaptation_impact(store, source_id: str) -> dict[str, Any]:
    """7A：与通用新版的逐段差异；仅未手改且来源/位置明确的改动可批量。"""
    _require_teacher(store)
    source_id = require_id(source_id, name='sourceVersionId')
    new_src = _general_lesson_source(store, source_id)
    all_v = store.list(K_VERSION)
    targets = []
    for work in store.list(K_ADAPTWORK):
        if work.get('projectId') != new_src.get('projectId') or work.get('kind') != 'lesson':
            continue
        base_id = work.get('baseSourceVersionId') or ''
        if base_id == source_id:
            continue
        base = store.get(K_VERSION, base_id)
        if not isinstance(base, dict) or base.get('kind') != 'lesson' or base.get('projectId') != new_src.get('projectId'):
            continue
        if int(base.get('number') or 0) >= int(new_src.get('number') or 0):
            continue
        items = _adapt_diff(_adapt_lines(base.get('content')), _adapt_lines(work.get('content')),
                            _adapt_lines(new_src.get('content')))
        if not items:
            continue
        pending = _adapt_pending(items)
        adopted_version = next((v for v in all_v if v.get('id') == work.get('adaptationVersionId')), None)
        targets.append({
            'adaptationVersionId': work.get('adaptationVersionId') or '', 'draftId': work['id'],
            'revision': int(work.get('revision') or 0), 'classId': work.get('classId') or '',
            'baseSourceVersionId': base_id, 'baseVersionNumber': int(base.get('number') or 0),
            'adopted': bool((adopted_version or {}).get('adopted')), 'items': items,
            'conflicts': sum(1 for it in items if it['conflict']), 'pending': len(pending),
            'complete': len(pending) == 0, 'undoAvailable': bool(work.get('undo')),
        })
    return {'sourceVersionId': source_id, 'sourceVersionNumber': int(new_src.get('number') or 0),
            'targets': targets, 'conflictCount': sum(t['conflicts'] for t in targets),
            'pendingCount': sum(t['pending'] for t in targets),
            'note': '只定位由该通用版派生且尚未完成的班级工作稿；手改冲突、删除或位置不明的段落不进入批量。'}


def _get_adapt_work(store, draft_id: str) -> dict[str, Any]:
    work = store.get(K_ADAPTWORK, require_id(draft_id, name='draftId'))
    if not isinstance(work, dict):
        raise Round2NotFound('未找到这个班级适配工作稿。')
    return work


def get_adaptation_draft(store, draft_id: str) -> dict[str, Any]:
    _require_teacher(store)
    work = _get_adapt_work(store, draft_id)
    return {'draft': _adapt_work_view(work), 'projectId': work.get('projectId') or '',
            'classId': work.get('classId') or '', 'baseSourceVersionId': work.get('baseSourceVersionId') or ''}


def list_adaptation_drafts(store, project_id: str) -> dict[str, Any]:
    _require_teacher(store)
    project_id = require_id(project_id, name='projectId')
    rows = [w for w in store.list(K_ADAPTWORK) if w.get('projectId') == project_id]
    rows.sort(key=lambda w: (str(w.get('classId') or ''), str(w.get('createdAt') or ''), str(w.get('id') or '')))
    return {'items': [_adapt_work_view(w) for w in rows], 'total': len(rows), 'projectId': project_id}


def put_adaptation_draft(store, draft_id: str, body: Any) -> dict[str, Any]:
    _require_teacher(store)
    body = require_dict(body)
    content = require_text(body.get('content'), name='content', max_length=200_000, allow_empty=True)
    with store.transaction():
        work = _get_adapt_work(store, draft_id)
        rev = body.get('baseRevision')
        if isinstance(rev, bool) or not isinstance(rev, int) or rev != int(work.get('revision') or 0):
            raise Round2Conflict('班级适配草稿已在别处更新，本次保存未覆盖手改内容。', code='adaptation_conflict')
        if content != work.get('content'):
            work['undo'] = None
        work['content'] = content
        work['revision'] = int(work.get('revision') or 0) + 1
        work['autoSaved'] = body.get('autoSaved') is True
        work['updatedAt'] = _now()
        store.put(K_ADAPTWORK, work['id'], work)
    return {'saved': True, 'draft': _adapt_work_view(work)}


def confirm_adaptation_draft(store, draft_id: str, body: Any) -> dict[str, Any]:
    """把本班工作稿手动确认为新的适配候选版本；不改采用、通用版或其他班。"""
    _require_teacher(store)
    body = require_dict(body or {})
    with store.transaction():
        work = _get_adapt_work(store, draft_id)
        if work.get('lastConfirmedRevision') == work.get('revision') and \
                work.get('lastConfirmedContent') == work.get('content'):
            existing = store.get(K_VERSION, work.get('lastConfirmedVersionId') or '')
            if isinstance(existing, dict):
                return {'created': False, 'alreadyConfirmed': True, 'version': _copy(existing),
                        'draft': _adapt_work_view(work), 'adoptions': list_adoptions(store, work['projectId'])}
        stamp = _now()
        doc = {
            'id': new_id('ver'), 'projectId': work['projectId'], 'kind': work.get('kind') or 'lesson',
            'classId': work.get('classId') or '', 'number': _next_number(store, work['projectId'], 'lesson', work.get('classId') or ''),
            'title': work.get('title') or '未命名教案', 'content': work.get('content') or '', 'source': 'adapt',
            'subject': work.get('subject') or '', 'grade': work.get('grade') or '',
            'basedOnVersionId': work.get('baseSourceVersionId') or '', 'basedOnLessonVersionId': '',
            'basedOnLessonNumber': 0, 'adopted': False, 'adoptedAt': '',
            'adaptedFrom': work.get('baseSourceVersionId') or '', 'createdAt': stamp, 'updatedAt': stamp,
        }
        store.put(K_VERSION, doc['id'], doc)
        work.update({'adaptationVersionId': doc['id'], 'lastConfirmedVersionId': doc['id'],
                     'lastConfirmedRevision': int(work.get('revision') or 0),
                     'lastConfirmedContent': work.get('content') or '', 'updatedAt': stamp})
        if body.get('adopt') is True:
            _adopt_in_tx(store, _copy(doc), stamp)
        store.put(K_ADAPTWORK, work['id'], work)
    return {'created': True, 'alreadyConfirmed': False, 'version': _copy(store.get(K_VERSION, doc['id']) or doc),
            'draft': _adapt_work_view(work), 'adoptions': list_adoptions(store, work['projectId'])}


def undo_adaptation_sync(store, draft_id: str) -> dict[str, Any]:
    _require_teacher(store)
    with store.transaction():
        work = _get_adapt_work(store, draft_id)
        undo = work.get('undo')
        if not isinstance(undo, dict) or undo.get('afterRevision') != work.get('revision'):
            raise Round2Conflict('同步后草稿又有改动，不能撤销覆盖；请手动检查草稿。', code='adaptation_undo_blocked')
        work['content'] = undo.get('content') or ''
        work['baseSourceVersionId'] = undo.get('baseSourceVersionId') or work.get('baseSourceVersionId') or ''
        work['revision'] = int(work.get('revision') or 0) + 1
        work['undo'] = None
        work['lastSync'] = {'sourceVersionId': undo.get('sourceVersionId') or '', 'applied': [], 'pending': [],
                            'complete': False, 'undone': True, 'at': _now()}
        work['updatedAt'] = _now()
        store.put(K_ADAPTWORK, work['id'], work)
    return {'undone': True, 'draft': _adapt_work_view(work)}


def sync_adaptations(store, body: Any) -> dict[str, Any]:
    """7A：只写选中的班级工作稿段落；冲突需逐项显式确认，允许撤销，不碰正式采用版本。"""
    _require_teacher(store)
    body = require_dict(body)
    source_id = require_id(body.get('sourceVersionId'), name='sourceVersionId')
    new_src = _general_lesson_source(store, source_id)
    raw_targets = require_list(body.get('targets'), max_items=50)
    impact = adaptation_impact(store, source_id)
    by_id = {t['adaptationVersionId']: t for t in impact['targets']}
    new_p = _adapt_lines(new_src.get('content'))
    stamp = _now()
    results = []
    with store.transaction():
        seen_targets: set[str] = set()
        for raw in raw_targets:
            t = require_dict(raw)
            aid = require_id(t.get('adaptationVersionId'), name='adaptationVersionId')
            if aid not in by_id or aid in seen_targets:
                raise Round2Conflict('该班级适配稿不在受影响范围或重复选择，未做任何同步。', code='adaptation_stale')
            seen_targets.add(aid)
            target = by_id[aid]
            work = _get_adapt_work(store, target['draftId'])
            if work.get('adaptationVersionId') != aid:
                raise Round2Conflict('班级适配稿已更新，请重新预览后再同步。', code='adaptation_conflict')
            if 'baseRevision' in t and t.get('baseRevision') is not None:
                rev = t.get('baseRevision')
                if isinstance(rev, bool) or not isinstance(rev, int) or rev != int(work.get('revision') or 0):
                    raise Round2Conflict('班级适配草稿已变化，请重新预览后再同步。', code='adaptation_conflict')
            accept = t.get('accept')
            if accept == 'all':
                chosen = [it for it in target['items'] if it['canBatch']]
            elif accept == 'all-with-conflicts':
                raise Round2Conflict('冲突、删除或位置不明的段落需逐项确认，不进入批量同步。', code='adaptation_conflict')
            elif isinstance(accept, list):
                ids: set[int] = set()
                for x in accept:
                    if isinstance(x, bool) or not isinstance(x, int):
                        raise Round2Invalid('请选择要同步的段落下标。')
                    ids.add(x)
                chosen = [it for it in target['items'] if it['index'] in ids]
                if len(chosen) != len(ids):
                    raise Round2Invalid('所选段落不在本次差异范围内。')
                if any(it['conflict'] for it in chosen) and t.get('confirmConflicts') is not True:
                    raise Round2Conflict('选中的段落包含手改冲突、删除或位置不明，需明确确认覆盖。', code='adaptation_conflict')
                # 明确逐项确认时一次只覆盖一个冲突，避免把多个冲突误作批量操作。
                if sum(1 for it in chosen if it['conflict']) > 1:
                    raise Round2Conflict('冲突段落请逐项确认，一次只处理一个。', code='adaptation_conflict')
            else:
                raise Round2Invalid('请选择要同步的段落。')
            old_content = work.get('content') or ''
            old_base = work.get('baseSourceVersionId') or ''
            cur_p = _adapt_lines(old_content)
            applied: list[int] = []
            skipped: list[dict[str, Any]] = []
            for it in sorted(chosen, key=lambda x: int(x['index']), reverse=True):
                idx = int(it['index'])
                if it['alreadyApplied']:
                    skipped.append({'index': idx, 'reason': 'already_applied'})
                    continue
                if idx < len(new_p):
                    while len(cur_p) <= idx:
                        cur_p.append('')
                    if cur_p[idx] == new_p[idx]:
                        skipped.append({'index': idx, 'reason': 'already_applied'})
                        continue
                    cur_p[idx] = new_p[idx]
                else:
                    if idx >= len(cur_p):
                        skipped.append({'index': idx, 'reason': 'already_missing'})
                        continue
                    del cur_p[idx]
                applied.append(idx)
            remaining = _adapt_diff(_adapt_lines((store.get(K_VERSION, work.get('baseSourceVersionId') or '') or {}).get('content')),
                                    cur_p, new_p)
            pending = _adapt_pending(remaining)
            complete = len(pending) == 0
            if applied:
                new_rev = int(work.get('revision') or 0) + 1
                work['content'] = '\n'.join(cur_p)
                work['revision'] = new_rev
                work['updatedAt'] = stamp
                work['undo'] = {'content': old_content, 'baseSourceVersionId': old_base,
                                'afterRevision': new_rev, 'sourceVersionId': source_id}
                work['lastSync'] = {'sourceVersionId': source_id, 'applied': sorted(applied),
                                    'pending': pending, 'complete': complete, 'at': stamp, 'undone': False}
                if complete:
                    work['baseSourceVersionId'] = source_id
                store.put(K_ADAPTWORK, work['id'], work)
            results.append({'adaptationVersionId': aid, 'draftId': work['id'], 'classId': target['classId'],
                            'applied': sorted(applied), 'skipped': skipped, 'pending': pending,
                            'complete': complete, 'draft': _adapt_work_view(work)})
    return {'updated': results, 'adoptedVersionsChanged': False, 'sourceVersionId': source_id,
            'requiresModel': False, 'note': '同步只写入所选班级工作稿；采用标记、通用版、其他班与未选段落不变。'}


# ---- 7C 导出
def library_adoptions(store) -> dict[str, Any]:
    _require_teacher(store)
    all_v = store.list(K_VERSION)
    pids = sorted({v.get('projectId') for v in all_v if v.get('adopted')})
    items = []
    for pid in pids:
        lesson = _pick_adopted(all_v, pid, 'lesson')
        exercise = _pick_adopted(all_v, pid, 'exercise')
        classes = []
        class_ids = sorted({v.get('classId') or '' for v in all_v if v.get('projectId') == pid and v.get('classId')})
        for cid in class_ids:
            c_rows = [v for v in all_v if v.get('projectId') == pid and v.get('classId') == cid and v.get('adopted')]
            c_lesson = next((v for v in c_rows if v.get('kind') == 'lesson'), None)
            c_exercise = next((v for v in c_rows if v.get('kind') == 'exercise'), None)
            if not c_lesson and not c_exercise:
                continue
            classes.append({'classId': cid, 'lesson': _copy(c_lesson) if c_lesson else None,
                            'exercise': _copy(c_exercise) if c_exercise else None,
                            'notice': _notice_for(all_v, pid, cid)})
        items.append({'projectId': pid, 'title': (lesson or exercise or (classes[0].get('lesson') if classes else {}) or {}).get('title') or pid,
                      'lesson': _copy(lesson) if lesson else None, 'exercise': _copy(exercise) if exercise else None,
                      'notice': _notice_for(all_v, pid), 'classes': classes})
    return {'items': items, 'total': len(items)}


def _resolve_export(store, body: Any) -> dict[str, Any]:
    body = require_dict(body)
    title = require_text(body.get('title') or '组合导出', name='title', max_length=200).strip()
    class_id = _opt(body.get('classId'), 96)
    all_v = store.list(K_VERSION)
    chosen: list[dict[str, Any]] = []
    specific = body.get('versionIds')
    req = body.get('items')
    if specific is not None:
        for vid in require_list(specific, max_items=50):
            v = store.get(K_VERSION, require_id(vid, name='versionId'))
            if not isinstance(v, dict):
                raise Round2NotFound('选中的成果版本不存在。')
            if not v.get('adopted'):
                raise Round2Conflict('选中的成果已不是当前已采用的正式版本（草稿、未采用或已被替换的旧版不会进入导出）；请重新核对并逐项勾选，系统不会自动替换。',
                                     code='export_selection_stale')
            vpid = v.get('projectId') or ''
            vkind = v.get('kind') or 'lesson'
            if class_id:
                if (v.get('classId') or '') not in ('', class_id):
                    raise Round2Conflict('选中的版本不属于所选班级，不能用其他班的适配稿顶替。')
            elif v.get('classId'):
                raise Round2Conflict('通用导出只能勾选通用已采用成果，不包含班级适配成果。')
            expected = _pick_adopted(all_v, vpid, vkind, class_id)
            if not expected or expected.get('id') != v.get('id'):
                raise Round2Conflict('选中的成果已不是该范围内当前已采用的版本（可能已被替换、取消采用或超出范围）；请重新核对并逐项勾选，系统不会自动替换。',
                                     code='export_selection_stale')
            chosen.append(v)
    elif req is not None:
        for raw in require_list(req, max_items=50):
            d = require_dict(raw)
            pid = require_id(d.get('projectId'), name='projectId')
            kind = require_choice(d.get('kind') or 'lesson', KINDS)
            v = _pick_adopted(all_v, pid, kind, class_id)
            if not v:
                raise Round2Conflict('所选课题暂无已采用版本，无法导出。')
            chosen.append(v)
    else:
        for pid in sorted({v.get('projectId') for v in all_v if v.get('adopted')}):
            for kind in KINDS:
                v = _pick_adopted(all_v, pid, kind, class_id)
                if v:
                    chosen.append(v)
    if not chosen:
        raise Round2Conflict('还没有已采用的正式版本，无法导出。')
    seen: set[str] = set()
    uniq = []
    for v in chosen:
        if v['id'] not in seen:
            seen.add(v['id'])
            uniq.append(v)
    notices = []
    for pid in sorted({v.get('projectId') for v in uniq}):
        pair_lesson = next((v for v in uniq if v.get('projectId') == pid and v.get('kind') == 'lesson'), None)
        pair_exercise = next((v for v in uniq if v.get('projectId') == pid and v.get('kind') == 'exercise'), None)
        n = _pair_notice(pair_lesson, pair_exercise)
        if n:
            notices.append(n)
    items = []
    fallbacks = []
    for v in uniq:
        if not class_id:
            scope, scope_label = 'general', '通用已采用'
        elif (v.get('classId') or '') == class_id:
            scope, scope_label = 'class', '本班已采用'
        else:
            scope, scope_label = 'generalFallback', '通用已采用（本班尚无此类型已采用版，明确回落）'
        item = {'versionId': v['id'], 'projectId': v.get('projectId') or '', 'kind': v.get('kind') or 'lesson',
                'kindLabel': KIND_LABEL.get(v.get('kind') or 'lesson', '成果'), 'number': int(v.get('number') or 0),
                'title': v.get('title') or '', 'classId': v.get('classId') or '', 'content': v.get('content') or '',
                'adoptionScope': scope, 'adoptionScopeLabel': scope_label}
        items.append(item)
        if scope == 'generalFallback':
            fallbacks.append({'versionId': v['id'], 'kind': item['kind'], 'kindLabel': item['kindLabel'],
                              'title': item['title'], 'number': item['number'],
                              'message': f"本班尚无已采用{item['kindLabel']}，本次导出明确回落到通用已采用第{item['number']}版《{item['title']}》"})
    return {'title': title, 'classId': class_id, 'items': items, 'notices': notices,
            'fallbacks': fallbacks, 'fallbackCount': len(fallbacks)}


def preview_export(store, body: Any) -> dict[str, Any]:
    _require_teacher(store)
    resolved = _resolve_export(store, body)
    resolved['markdown'] = render_markdown(resolved)
    return {'preview': resolved, 'writes': False}


def render_markdown(resolved: dict[str, Any]) -> str:
    out = [f"# {resolved.get('title') or '组合导出'}", '']
    for it in resolved.get('items') or []:
        out.append(f"## {it['kindLabel']} · {it['title']}（第{it['number']}版）")
        out.append('')
        out.append(it.get('content') or '')
        out.append('')
    return '\n'.join(out).rstrip() + '\n'


def _xml(text: str) -> str:
    return (text.replace('&', '&amp;').replace('<', '&lt;').replace('>', '&gt;')
            .replace('"', '&quot;').replace("'", '&apos;'))


def build_docx(resolved: dict[str, Any]) -> bytes:
    """纯标准库生成最小 OOXML 文档；正文只包含所选标题和已采用版本内容，不含提示/通知/其他课题。"""
    paras: list[tuple[str, bool]] = [(resolved.get('title') or '组合导出', True)]
    for it in resolved.get('items') or []:
        paras.append((f"{it['kindLabel']} · {it['title']}（第{it['number']}版）", True))
        for line in (it.get('content') or '').split('\n'):
            paras.append((line, False))
    body = ''.join(
        f'<w:p><w:r><w:rPr><w:b/></w:rPr><w:t xml:space="preserve">{_xml(t)}</w:t></w:r></w:p>' if bold
        else f'<w:p><w:r><w:t xml:space="preserve">{_xml(t)}</w:t></w:r></w:p>' for t, bold in paras)
    doc = ('<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
           '<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">'
           f'<w:body>{body}<w:sectPr><w:pgSz w:w="11906" w:h="16838"/><w:pgMar w:top="1440" w:right="1440" '
           'w:bottom="1440" w:left="1440"/></w:sectPr></w:body></w:document>')
    ct = ('<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
          '<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">'
          '<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>'
          '<Default Extension="xml" ContentType="application/xml"/>'
          '<Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>'
          '</Types>')
    rels = ('<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
            '<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">'
            '<Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/>'
            '</Relationships>')
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, 'w', zipfile.ZIP_DEFLATED) as z:
        z.writestr('[Content_Types].xml', ct)
        z.writestr('_rels/.rels', rels)
        z.writestr('word/document.xml', doc)
    return buf.getvalue()


def create_export(store, body: Any) -> dict[str, Any]:
    _require_teacher(store)
    resolved = _resolve_export(store, body)
    stamp = _now()
    doc = {'id': new_id('exp'), 'title': resolved['title'], 'classId': resolved['classId'], 'items': resolved['items'],
           'notices': resolved['notices'], 'fallbacks': resolved.get('fallbacks', []),
           'fallbackCount': resolved.get('fallbackCount', 0), 'createdAt': stamp, 'updatedAt': stamp}
    with store.transaction():
        store.put(K_EXPORT, doc['id'], doc)
    return {'export': _copy(doc), 'notices': resolved['notices']}


def _get_export(store, export_id: str) -> dict[str, Any]:
    doc = store.get(K_EXPORT, require_id(export_id, name='exportId'))
    if not isinstance(doc, dict):
        raise Round2NotFound('未找到这份导出记录。')
    return doc


def get_export(store, export_id: str) -> dict[str, Any]:
    _require_teacher(store)
    doc = _get_export(store, export_id)
    return {'export': _copy(doc), 'markdown': render_markdown(doc)}


def list_exports(store) -> dict[str, Any]:
    """教师查看自己做过的导出记录（按更新时间倒序）；不改变任何采用状态。"""
    _require_teacher(store)
    docs = [d for d in store.list(K_EXPORT) if isinstance(d, dict)]
    docs.sort(key=lambda d: (str(d.get('updatedAt') or d.get('createdAt') or ''), str(d.get('id'))), reverse=True)
    items = []
    for d in docs:
        view = _copy(d)
        view['itemCount'] = len(d.get('items') or [])
        view['hasNotice'] = bool(d.get('notices'))
        items.append(view)
    return {'items': items, 'total': len(items)}


def update_export_items(store, export_id: str, body: Any) -> dict[str, Any]:
    """7C 主动更新：只改本导出所选版本（候选切换），不修改采用清单；非法版本不破坏原导出。"""
    _require_teacher(store)
    doc = _get_export(store, export_id)
    body = require_dict(body)
    version_ids = require_list(body.get('versionIds'), max_items=50)
    if not version_ids:
        raise Round2Invalid('请选择要写入导出的版本。')
    all_v = store.list(K_VERSION)
    scope_class = doc.get('classId') or ''
    chosen = []
    for vid in version_ids:
        v = store.get(K_VERSION, require_id(vid, name='versionId'))
        if not isinstance(v, dict):
            raise Round2NotFound('选中的成果版本不存在；导出保持原选择不变。')
        if not v.get('adopted'):
            raise Round2Conflict('只能把已采用的正式版本加入导出；导出保持原选择不变。')
        if scope_class:
            if (v.get('classId') or '') not in ('', scope_class):
                raise Round2Conflict('该导出指定了班级，不能加入其他班或其他范围的成果；导出保持原选择不变。')
        elif v.get('classId'):
            raise Round2Conflict('通用导出不能加入班级适配成果；导出保持原选择不变。')
        expected = _pick_adopted(all_v, v.get('projectId') or '', v.get('kind') or 'lesson', scope_class)
        if not expected or expected.get('id') != v.get('id'):
            raise Round2Conflict('选中的成果已不是该导出范围内当前已采用的版本；导出保持原选择不变。')
        chosen.append(v)
    uniq = []
    seen = set()
    for v in chosen:
        if v['id'] not in seen:
            seen.add(v['id'])
            uniq.append(v)
    notices = []
    for pid in sorted({v.get('projectId') for v in uniq}):
        pair_lesson = next((v for v in uniq if v.get('projectId') == pid and v.get('kind') == 'lesson'), None)
        pair_exercise = next((v for v in uniq if v.get('projectId') == pid and v.get('kind') == 'exercise'), None)
        n = _pair_notice(pair_lesson, pair_exercise)
        if n:
            notices.append(n)
    new_items = []
    fallbacks = []
    for v in uniq:
        if not scope_class:
            scope, scope_label = 'general', '通用已采用'
        elif (v.get('classId') or '') == scope_class:
            scope, scope_label = 'class', '本班已采用'
        else:
            scope, scope_label = 'generalFallback', '通用已采用（本班尚无此类型已采用版，明确回落）'
        item = {'versionId': v['id'], 'projectId': v.get('projectId') or '', 'kind': v.get('kind') or 'lesson',
                'kindLabel': KIND_LABEL.get(v.get('kind') or 'lesson', '成果'), 'number': int(v.get('number') or 0),
                'title': v.get('title') or '', 'classId': v.get('classId') or '', 'content': v.get('content') or '',
                'adoptionScope': scope, 'adoptionScopeLabel': scope_label}
        new_items.append(item)
        if scope == 'generalFallback':
            fallbacks.append({'versionId': v['id'], 'kind': item['kind'], 'kindLabel': item['kindLabel'],
                              'title': item['title'], 'number': item['number'],
                              'message': f"本班尚无已采用{item['kindLabel']}，本次导出明确回落到通用已采用第{item['number']}版《{item['title']}》"})
    stamp = _now()
    with store.transaction():
        doc['items'] = new_items
        doc['notices'] = notices
        doc['fallbacks'] = fallbacks
        doc['fallbackCount'] = len(fallbacks)
        doc['updatedAt'] = stamp
        store.put(K_EXPORT, doc['id'], doc)
    return {'export': _copy(doc), 'adoptionsChanged': False, 'markdown': render_markdown(doc)}


def delete_export(store, export_id: str) -> dict[str, Any]:
    _require_teacher(store)
    doc = _get_export(store, export_id)
    with store.transaction():
        store.delete(K_EXPORT, doc['id'])
    return {'deleted': True, 'id': doc['id'], 'adoptionsChanged': False}


def render_export_bytes(store, export_id: str, fmt: str = 'md') -> dict[str, Any]:
    _require_teacher(store)
    doc = _get_export(store, export_id)
    fmt = (fmt or 'md').lower()
    if fmt in ('md', 'markdown'):
        data = render_markdown(doc).encode('utf-8')
        return {'bytes': data, 'ext': 'md', 'mediaType': 'text/markdown; charset=utf-8'}
    if fmt in ('docx', 'word'):
        return {'bytes': build_docx(doc), 'ext': 'docx',
                'mediaType': 'application/vnd.openxmlformats-officedocument.wordprocessingml.document'}
    raise Round2Invalid('仅支持 Markdown 或 Word(docx) 导出。')


# =========================================================================== 8A/8B 证据与更正
# 统一证据、跨库 outbox/重放对账与误判更正的真实实现位于 backend/round2/evidence.py；
# 路由层保留这些函数名，旧的 /round2/evidence/* 契约由 evidence 模块接管。
from . import evidence as _evidence  # noqa: E402


def add_evidence(store, body):
    return _evidence.add_evidence(store, body)


def list_evidence(store, subject='', topic='', includeUnattributed='1'):
    return _evidence.list_evidence(store, subject, topic, includeUnattributed)


def evidence_summary(store):
    return _evidence.evidence_summary(store)


def preview_correction(store, body):
    return _evidence.preview_correction(store, body)


def confirm_correction(store, body):
    return _evidence.confirm_correction(store, body)


def reject_correction(store, body):
    return _evidence.reject_correction(store, body)


def list_candidates(store):
    return _evidence.list_candidates(store)


def preview_candidate(store, candidate_id):
    return _evidence.candidate_confirm(store, {'candidateId': candidate_id, 'previewOnly': True})


def confirm_candidate(store, body):
    return _evidence.candidate_confirm(store, body)


def dismiss_candidate(store, candidate_id, body):
    status = 'kept'
    if isinstance(body, dict) and body.get('status') in ('kept', 'dismissed'):
        status = body['status']
    return _evidence.dismiss_candidate(store, candidate_id, status=status)


def reconcile_evidence(store):
    if getattr(store, 'role', '') != 'student':
        from .contracts import Round2Forbidden
        raise Round2Forbidden('仅学生账户可对账自己的学习证据。')
    return _evidence.reconcile(store)


_topic_stats = _evidence._topic_stats
_review_state = _evidence._review_state


# =========================================================================== 9A/9B 成长反馈与知识地图（实现见 round2/growth.py）
from . import growth as _growth

K_GROWTH = _growth.K_GROWTH


def _growth_state(store) -> dict[str, Any]:
    return _growth._growth_state(store)


def _save_state(store, st: dict[str, Any]) -> None:
    _growth._save_state(store, st)


def _node_id(subject: str, topic: str) -> str:
    return _growth._node_id(subject, topic)


def _build_nodes(events: list[dict[str, Any]]) -> list[dict[str, Any]]:
    """向后兼容旧脚手架签名：只纳入有真实作答或有效讨论的已归因证据。"""
    rows = [(e if isinstance(e, dict) else {}, False) for e in events]
    return _growth._build_nodes(rows, _growth._default_state())


def growth_feedback(store) -> dict[str, Any]:
    return _growth.growth_feedback(store)


def skip_verification(store, body: Any) -> dict[str, Any]:
    return _growth.skip_verification(store, body)


def stop_reminders(store, body: Any) -> dict[str, Any]:
    return _growth.stop_reminders(store, body)


def growth_map(store, subject: str = 'all', query: str = '') -> dict[str, Any]:
    return _growth.growth_map(store, subject, query)


def node_detail(store, node_id: str) -> dict[str, Any]:
    return _growth.node_detail(store, node_id)


def map_correction_preview(store, body: Any) -> dict[str, Any]:
    return _growth.map_correction_preview(store, body)


def map_correction_confirm(store, body: Any) -> dict[str, Any]:
    return _growth.map_correction_confirm(store, body)


def remove_map_node(store, node_id: str, body: Any) -> dict[str, Any]:
    return _growth.remove_map_node(store, node_id, body)


def rebuild_map(store) -> dict[str, Any]:
    return _growth.rebuild_map(store)


def subject_catalog(store, subject: str = '') -> dict[str, Any]:
    return _growth.subject_catalog(store, subject)


# =========================================================================== 路由
def add_routes(api, scope, call, *, studio_scope=None) -> None:
    outcomes = APIRouter(prefix='/round2/outcomes')
    library = APIRouter(prefix='/round2/library')
    evidence = APIRouter(prefix='/round2/evidence')
    growth = APIRouter(prefix='/round2/growth')

    # ---------------- outcomes
    @outcomes.post('/projects/{project_id}/versions')
    async def o_create_version(request: Request, project_id: str):
        return await call(create_version, scope(request), {**await read_json(request), 'projectId': project_id})

    @outcomes.get('/projects/{project_id}/versions')
    async def o_list_versions(request: Request, project_id: str):
        return await call(list_versions, scope(request), project_id)

    @outcomes.post('/projects/{project_id}/adopt')
    async def o_adopt(request: Request, project_id: str):
        body = await read_json(request)
        return await call(adopt_version, scope(request), project_id, body.get('versionId'))

    @outcomes.get('/projects/{project_id}/adoptions')
    async def o_adoptions(request: Request, project_id: str):
        return await call(list_adoptions, scope(request), project_id)

    @outcomes.get('/projects/{project_id}/draft')
    async def o_draft_get(request: Request, project_id: str):
        return await call(get_draft, scope(request), project_id)

    @outcomes.put('/projects/{project_id}/draft')
    async def o_draft_put(request: Request, project_id: str):
        return await call(put_draft, scope(request), project_id, await read_json(request))

    @outcomes.post('/projects/{project_id}/draft/confirm')
    async def o_draft_confirm(request: Request, project_id: str):
        return await call(confirm_draft, scope(request), project_id, await read_json(request))

    @outcomes.post('/projects/{project_id}/draft/revert')
    async def o_draft_revert(request: Request, project_id: str):
        return await call(revert_draft, scope(request), project_id, await read_json(request))

    @outcomes.post('/projects/{project_id}/proposals')
    async def o_proposal_create(request: Request, project_id: str):
        return await call(create_proposal, scope(request), project_id, await read_json(request))

    @outcomes.get('/projects/{project_id}/stages')
    async def o_stages(request: Request, project_id: str):
        return await call(get_stage_dependencies, scope(request), project_id)

    @outcomes.post('/projects/{project_id}/stages/{stage}/binding')
    async def o_stage_bind(request: Request, project_id: str, stage: str):
        return await call(set_stage_dependency, scope(request), project_id, stage, await read_json(request))

    @outcomes.post('/projects/{project_id}/stages/{stage}/confirm')
    async def o_stage_confirm(request: Request, project_id: str, stage: str):
        return await call(confirm_stage, scope(request), project_id, stage, await read_json(request))

    @outcomes.delete('/projects/{project_id}/stages/{stage}/binding')
    async def o_stage_bind_clear(request: Request, project_id: str, stage: str):
        return await call(clear_stage_dependency, scope(request), project_id, stage)

    @outcomes.post('/projects/{project_id}/gen-tasks')
    async def o_gen_task_register(request: Request, project_id: str):
        return await call(register_generation_task, scope(request), project_id, await read_json(request))

    @outcomes.post('/projects/{project_id}/gen-tasks/{task_id}/finish')
    async def o_gen_task_finish(request: Request, project_id: str, task_id: str):
        return await call(finish_generation_task, scope(request), project_id, task_id, await read_json(request))

    @outcomes.get('/proposals/{proposal_id}')
    async def o_proposal_get(request: Request, proposal_id: str):
        return await call(get_proposal, scope(request), proposal_id)

    @outcomes.post('/proposals/{proposal_id}/apply')
    async def o_proposal_apply(request: Request, proposal_id: str):
        return await call(apply_proposal, scope(request), proposal_id, await read_json(request))

    @outcomes.post('/proposals/{proposal_id}/decide')
    async def o_proposal_decide(request: Request, proposal_id: str):
        return await call(decide_proposal, scope(request), proposal_id, await read_json(request))

    @outcomes.post('/proposals/{proposal_id}/undo')
    async def o_proposal_undo(request: Request, proposal_id: str):
        return await call(undo_proposal, scope(request), proposal_id)

    @outcomes.post('/proposals/{proposal_id}/cancel')
    async def o_proposal_cancel(request: Request, proposal_id: str):
        return await call(cancel_proposal, scope(request), proposal_id)

    @outcomes.post('/projects/{project_id}/trash')
    async def o_trash_project(request: Request, project_id: str):
        return await call(move_project_to_trash, scope(request), project_id, await read_json(request))

    @outcomes.delete('/projects/{project_id}')
    async def o_delete_project(request: Request, project_id: str):
        return await call(delete_project_versions, scope(request), project_id)

    # ---------------- library
    @library.get('/items')
    async def l_items(request: Request, query: str = '', subject: str = '', tag: str = '', kind: str = '', grade: str = ''):
        return await call(list_library, scope(request), query, subject, tag, kind, grade)

    @library.post('/items')
    async def l_create(request: Request):
        return await call(create_library_item, scope(request), await read_json(request))

    @library.patch('/items/{item_id}')
    async def l_patch(request: Request, item_id: str):
        return await call(update_library_item, scope(request), item_id, await read_json(request))

    @library.delete('/items/{item_id}')
    async def l_delete(request: Request, item_id: str):
        return await call(delete_library_item, scope(request), item_id)

    @library.post('/items/{item_id}/reuse')
    async def l_reuse(request: Request, item_id: str):
        return await call(reuse_library_item, scope(request), item_id, await read_json(request))

    @library.put('/items/{item_id}/content')
    async def l_content(request: Request, item_id: str):
        return await call(update_library_content, scope(request), item_id, await read_json(request))

    @library.post('/adaptations')
    async def l_adapt(request: Request):
        return await call(make_adaptation, scope(request), await read_json(request))

    @library.get('/adaptations/impact')
    async def l_impact(request: Request, sourceVersionId: str):
        return await call(adaptation_impact, scope(request), sourceVersionId)

    @library.post('/adaptations/sync')
    async def l_sync(request: Request):
        return await call(sync_adaptations, scope(request), await read_json(request))

    @library.get('/adaptations/drafts')
    async def l_adapt_drafts(request: Request, projectId: str = ''):
        return await call(list_adaptation_drafts, scope(request), projectId)

    @library.get('/adaptations/drafts/{draft_id}')
    async def l_adapt_draft(request: Request, draft_id: str):
        return await call(get_adaptation_draft, scope(request), draft_id)

    @library.put('/adaptations/drafts/{draft_id}')
    async def l_adapt_draft_put(request: Request, draft_id: str):
        return await call(put_adaptation_draft, scope(request), draft_id, await read_json(request))

    @library.post('/adaptations/drafts/{draft_id}/confirm')
    async def l_adapt_draft_confirm(request: Request, draft_id: str):
        return await call(confirm_adaptation_draft, scope(request), draft_id, await read_json(request))

    @library.post('/adaptations/drafts/{draft_id}/undo')
    async def l_adapt_draft_undo(request: Request, draft_id: str):
        return await call(undo_adaptation_sync, scope(request), draft_id)

    @library.get('/adoptions')
    async def l_adoptions(request: Request):
        return await call(library_adoptions, scope(request))

    @library.post('/exports/preview')
    async def l_export_preview(request: Request):
        return await call(preview_export, scope(request), await read_json(request))

    @library.post('/exports')
    async def l_export_create(request: Request):
        return await call(create_export, scope(request), await read_json(request))

    @library.get('/exports')
    async def l_exports(request: Request):
        return await call(list_exports, scope(request))

    @library.get('/exports/{export_id}')
    async def l_export_get(request: Request, export_id: str):
        return await call(get_export, scope(request), export_id)

    @library.post('/exports/{export_id}/items')
    async def l_export_items(request: Request, export_id: str):
        return await call(update_export_items, scope(request), export_id, await read_json(request))

    @library.delete('/exports/{export_id}')
    async def l_export_delete(request: Request, export_id: str):
        return await call(delete_export, scope(request), export_id)

    @library.get('/exports/{export_id}/download')
    async def l_export_download(request: Request, export_id: str, format: str = 'md'):
        data = await call(render_export_bytes, scope(request), export_id, format)
        return Response(content=data['bytes'], media_type=data['mediaType'],
                        headers={'Content-Disposition': f'attachment; filename="round2-export-{export_id}.{data["ext"]}"'})

    # ---------------- evidence
    @evidence.post('/events')
    async def e_add(request: Request):
        return await call(add_evidence, scope(request), await read_json(request))

    @evidence.get('/events')
    async def e_list(request: Request, subject: str = '', topic: str = '', includeUnattributed: str = '1'):
        return await call(list_evidence, scope(request), subject, topic, includeUnattributed)

    @evidence.get('/summary')
    async def e_summary(request: Request):
        return await call(evidence_summary, scope(request))

    @evidence.post('/corrections/preview')
    async def e_preview(request: Request):
        return await call(preview_correction, scope(request), await read_json(request))

    @evidence.post('/corrections/confirm')
    async def e_confirm(request: Request):
        return await call(confirm_correction, scope(request), await read_json(request))

    @evidence.post('/corrections/reject')
    async def e_reject(request: Request):
        return await call(reject_correction, scope(request), await read_json(request))

    @evidence.get('/candidates')
    async def e_candidates(request: Request):
        return await call(list_candidates, scope(request))

    @evidence.post('/candidates/{candidate_id}/preview')
    async def e_candidate_preview(request: Request, candidate_id: str):
        return await call(preview_candidate, scope(request), candidate_id)

    @evidence.post('/candidates/{candidate_id}/confirm')
    async def e_candidate_confirm(request: Request, candidate_id: str):
        body = await read_json(request)
        if not isinstance(body, dict):
            body = {}
        return await call(confirm_candidate, scope(request), {**body, 'candidateId': candidate_id})

    @evidence.post('/candidates/{candidate_id}/dismiss')
    async def e_candidate_dismiss(request: Request, candidate_id: str):
        try:
            body = await read_json(request)
        except Exception:
            body = {}
        return await call(dismiss_candidate, scope(request), candidate_id, body if isinstance(body, dict) else {})

    @evidence.post('/reconcile')
    async def e_reconcile(request: Request):
        return await call(reconcile_evidence, scope(request))

    # ---------------- growth / catalog
    @growth.get('/feedback')
    async def g_feedback(request: Request):
        return await call(growth_feedback, scope(request))

    @growth.post('/verification/skip')
    async def g_skip(request: Request):
        return await call(skip_verification, scope(request), await read_json(request))

    @growth.post('/reminders/stop')
    async def g_stop(request: Request):
        return await call(stop_reminders, scope(request), await read_json(request))

    @growth.get('/map')
    async def g_map(request: Request, subject: str = 'all', query: str = ''):
        return await call(growth_map, scope(request), subject, query)

    @growth.get('/map/nodes/{node_id}')
    async def g_node(request: Request, node_id: str):
        return await call(node_detail, scope(request), node_id)

    @growth.post('/map/corrections/preview')
    async def g_corr_preview(request: Request):
        return await call(map_correction_preview, scope(request), await read_json(request))

    @growth.post('/map/corrections/confirm')
    async def g_corr_confirm(request: Request):
        return await call(map_correction_confirm, scope(request), await read_json(request))

    @growth.post('/map/nodes/{node_id}/remove')
    async def g_remove(request: Request, node_id: str):
        return await call(remove_map_node, scope(request), node_id, await read_json(request))

    @growth.post('/map/rebuild')
    async def g_rebuild(request: Request):
        return await call(rebuild_map, scope(request))

    @growth.get('/subjects')
    async def g_subjects(request: Request, subject: str = ''):
        return await call(subject_catalog, scope(request), subject)

    for router in (outcomes, library, evidence, growth):
        api.include_router(router)
