"""5A/5B/5C 教学背景、班级、长期偏好与实际授课进度。

- 5A：教学模板与课题快照；套入模板的课题独立于模板（临时覆盖只影响该课题；持续变更须先预览再确认；
  拒绝/未确认保持原值；再改模板不回写已有课题）。模板/班级资料冲突先预览。无背景仍可生成，
  非法候选不进入正文也不进入候选历史。教材工作台独立生命周期：本模块从不按同名自动关联任何教材对象。
- 5B：可选班级档案；长期偏好只有「明确长期表达」或「多次一致修改达到阈值」才产生**建议**，教师确认后才生效；
  单次修改、重复保存同一草稿、撤销都不产生建议；范围可改（如通用→指定班级）；确认后按适用范围生效，
  临时要求与课题背景优先；每名教师各自独立的加密库，互不串用。
- 5C：进度建议只读不写；教师确认后仅记录对应班级的全部或部分完成；修改/取消/重复确认/旧建议晚到都不误写。
"""
from __future__ import annotations

import re
import secrets
from typing import Any

from fastapi import APIRouter, Request

from .contracts import (
    Round2Conflict,
    Round2Error,
    Round2Invalid,
    Round2NotFound,
    iso,
    new_id,
    require_bool,
    require_choice,
    require_dict,
    require_id,
    require_list,
    require_text,
    safe_text,
    utcnow,
)
from .http import read_json

K_TEMPLATE = 'template'
K_PROJECT = 'project'
K_CLASS = 'class'
K_PREF = 'preference'
K_OBS = 'pref_observation'
K_PROGRESS = 'progress'
K_SUGGESTION = 'progress_suggestion'
K_REV = 'progress_revision'
K_CANDIDATE = 'candidate'

SCOPES = ('general', 'subject', 'grade', 'class')
PROGRESS_STATES = ('pending', 'partial', 'done')
SUGGESTION_THRESHOLD = 3
DURATION_RANGE = (10, 240)


def _now() -> str:
    return iso(utcnow())


def _opt(value: Any, limit: int) -> str:
    if value is None:
        return ''
    if not isinstance(value, str):
        raise Round2Invalid('请求内容不符合要求，请检查后重试。')
    return safe_text(value, max_length=limit).strip()


def _duration(value: Any, *, allow_zero: bool = False) -> int:
    try:
        number = int(value)
    except (TypeError, ValueError):
        raise Round2Invalid('课时长度需为 10–240 之间的整数分钟。') from None
    if isinstance(value, bool) or number < DURATION_RANGE[0] or number > DURATION_RANGE[1]:
        raise Round2Invalid('课时长度需为 10–240 之间的整数分钟。')
    return number


def _goals(value: Any) -> list[str]:
    if value is None:
        return []
    if isinstance(value, str):
        value = [part.strip() for part in value.splitlines() if part.strip()]
    if not isinstance(value, list):
        raise Round2Invalid('教学目标格式不正确。')
    if len(value) > 30:
        raise Round2Invalid('教学目标最多 30 条。')
    out: list[str] = []
    for item in value:
        text = require_text(item, name='goal', max_length=300).strip()
        if not text:
            raise Round2Invalid('教学目标不能为空。')
        out.append(text)
    return out


def _doc_by_id(store, kind: str, doc_id: str, *, message: str) -> dict[str, Any]:
    doc = store.get(kind, doc_id)
    if not isinstance(doc, dict):
        raise Round2NotFound(message)
    return doc


# ---------------------------------------------------------------- 5A 模板与课题

def create_template(store, body: Any) -> dict[str, Any]:
    body = require_dict(body)
    title = require_text(body.get('title'), name='title', max_length=200).strip()
    stamp = _now()
    doc = {
        'id': new_id('tpl'),
        'title': title,
        'subject': _opt(body.get('subject'), 60),
        'grade': _opt(body.get('grade'), 60),
        'durationMin': _duration(body.get('durationMin', 45)),
        'goals': _goals(body.get('goals')),
        'background': _opt(body.get('background'), 4000),
        'source': _opt(body.get('source'), 200),
        'version': 1,
        'createdAt': stamp,
        'updatedAt': stamp,
    }
    if not doc['title']:
        raise Round2Invalid('模板名称不能为空。')
    with store.transaction():
        store.put(K_TEMPLATE, doc['id'], doc)
    return {'template': doc}


def list_templates(store) -> dict[str, Any]:
    items = sorted([d for d in store.list(K_TEMPLATE) if isinstance(d, dict)], key=lambda d: d.get('updatedAt', ''), reverse=True)
    return {'items': items, 'total': len(items)}


def update_template(store, template_id: str, body: Any) -> dict[str, Any]:
    body = require_dict(body)
    doc = _doc_by_id(store, K_TEMPLATE, require_id(template_id), message='未找到这个教学模板。')
    for field, limit in (('title', 200), ('subject', 60), ('grade', 60), ('background', 4000)):
        if field in body:
            text = _opt(body.get(field), limit)
            if field == 'title' and not text:
                raise Round2Invalid('模板名称不能为空。')
            doc[field] = text
    if 'goals' in body:
        doc['goals'] = _goals(body.get('goals'))
    if 'durationMin' in body:
        doc['durationMin'] = _duration(body.get('durationMin'))
    doc['version'] = int(doc.get('version') or 1) + 1
    doc['updatedAt'] = _now()
    with store.transaction():
        store.put(K_TEMPLATE, doc['id'], doc)
    return {'template': doc}


def _snapshot_from_template(template: dict[str, Any]) -> dict[str, Any]:
    return {
        'title': template.get('title') or '',
        'subject': template.get('subject') or '',
        'grade': template.get('grade') or '',
        'durationMin': template.get('durationMin') or 45,
        'goals': list(template.get('goals') or []),
        'background': template.get('background') or '',
        'templateId': template.get('id'),
        'templateVersion': int(template.get('version') or 1),
    }


def delete_template(store, template_id: str) -> dict[str, Any]:
    """删除模板。已套用该模板的课题保存的是快照，不随模板删除或改写。"""
    doc = _doc_by_id(store, K_TEMPLATE, require_id(template_id), message='未找到这个教学模板。')
    with store.transaction():
        store.delete(K_TEMPLATE, doc['id'])
    return {'deleted': True, 'id': doc['id']}


def create_project(store, body: Any) -> dict[str, Any]:
    body = require_dict(body)
    template = None
    if body.get('templateId'):
        template = _doc_by_id(store, K_TEMPLATE, require_id(body.get('templateId')), message='未找到要套用的教学模板。')
    base: dict[str, Any] = {'durationMin': 45, 'goals': [], 'background': '', 'subject': '', 'grade': '', 'title': ''}
    if template is not None:
        base = _snapshot_from_template(template)
    for field, limit in (('title', 200), ('subject', 60), ('grade', 60), ('background', 4000)):
        if field in body and body.get(field) is not None:
            base[field] = _opt(body.get(field), limit)
    if 'goals' in body:
        base['goals'] = _goals(body.get('goals'))
    if 'durationMin' in body and body.get('durationMin') is not None:
        base['durationMin'] = _duration(body.get('durationMin'))
    title = str(base.get('title') or '').strip()
    if not title:
        raise Round2Invalid('课题名称不能为空。')
    stamp = _now()
    doc: dict[str, Any] = {
        'id': new_id('prj'),
        'title': title,
        'subject': base.get('subject') or '',
        'grade': base.get('grade') or '',
        'durationMin': base.get('durationMin') or 45,
        'goals': list(base.get('goals') or []),
        'background': base.get('background') or '',
        'templateId': base.get('templateId'),
        'templateVersion': base.get('templateVersion'),
        'overrides': {},
        'classId': '',
        'desktopId': _opt(body.get('desktopId'), 96),
        'createdAt': stamp,
        'updatedAt': stamp,
    }

    class_merge = None
    class_id = _opt(body.get('classId'), 96)
    if class_id:
        klass = _doc_by_id(store, K_CLASS, class_id, message='未找到这个班级档案。')
        doc['classId'] = class_id
        conflicts = []
        base_bg = str(doc.get('background') or '').strip()
        cls_bg = str(klass.get('background') or '').strip()
        request_bg = body.get('background') is not None
        request_duration = body.get('durationMin') is not None
        # 本次明确提出的要求优先：请求已显式给出的字段不参与班级资料冲突，也不会被班级资料覆盖。
        if not request_bg and base_bg and cls_bg and base_bg != cls_bg:
            conflicts.append({'field': 'background', 'current': base_bg, 'incoming': cls_bg, 'source': '班级资料'})
        if (not request_duration and klass.get('defaultDurationMin')
                and int(klass['defaultDurationMin']) != int(doc['durationMin'])):
            conflicts.append({'field': 'durationMin', 'current': doc['durationMin'], 'incoming': klass['defaultDurationMin'], 'source': '班级资料'})
        if conflicts:
            if body.get('confirmClassMerge') is not True:
                class_merge = {'conflicts': conflicts, 'requiresConfirm': True,
                               'hint': '班级资料与模板/本次设置不一致：确认后仅本次课题采用班级资料，模板不变。'}
                # 未确认冲突时：不落库，不套用班级冲突字段
                return {'project': None, 'classMergePreview': class_merge}
            for item in conflicts:
                if item['field'] == 'durationMin':
                    doc['durationMin'] = int(item['incoming'])
                else:
                    doc[item['field']] = item['incoming']
            doc['classApplied'] = [c['field'] for c in conflicts]
        else:
            # 无冲突：班级资料中课题缺失的背景可补齐
            if not request_bg and not base_bg and cls_bg:
                doc['background'] = cls_bg
                doc['classApplied'] = ['background']
    with store.transaction():
        store.put(K_PROJECT, doc['id'], doc)
    out: dict[str, Any] = {'project': doc}
    if class_merge:
        out['classMergePreview'] = class_merge
    return out


def list_projects(store) -> dict[str, Any]:
    items = sorted([d for d in store.list(K_PROJECT) if isinstance(d, dict)], key=lambda d: d.get('updatedAt', ''), reverse=True)
    return {'items': items, 'total': len(items)}


def get_project(store, project_id: str) -> dict[str, Any]:
    return {'project': _doc_by_id(store, K_PROJECT, require_id(project_id), message='未找到这个课题。')}


def update_project(store, project_id: str, body: Any) -> dict[str, Any]:
    """修改课题。本次临时要求只生成任务快照、绝不落库；明确持续变更须先预览确认；绝不回写模板。"""
    body = require_dict(body)
    doc = _doc_by_id(store, K_PROJECT, require_id(project_id), message='未找到这个课题。')
    confirm = bool(body.get('confirm') is True)
    raw_mode = body.get('mode')
    if raw_mode is not None and raw_mode not in ('temporary', 'persistent'):
        raise Round2Invalid('mode 只能是 temporary 或 persistent。')
    mode = raw_mode or ''
    template = store.get(K_TEMPLATE, doc['templateId']) if doc.get('templateId') else None
    if not isinstance(template, dict):
        template = None
    changes: dict[str, Any] = {}
    for field, limit in (('title', 200), ('subject', 60), ('grade', 60), ('background', 4000)):
        if field in body and body.get(field) is not None:
            text = _opt(body.get(field), limit)
            if field == 'title' and not text:
                raise Round2Invalid('课题名称不能为空。')
            if text != str(doc.get(field) or ''):
                changes[field] = text
    if 'goals' in body:
        goals = _goals(body.get('goals'))
        if goals != list(doc.get('goals') or []):
            changes['goals'] = goals
    if 'durationMin' in body and body.get('durationMin') is not None:
        value = _duration(body.get('durationMin'))
        if value != int(doc.get('durationMin') or 0):
            changes['durationMin'] = value

    class_change: str | None = None
    if 'classId' in body and body.get('classId') is not None:
        wanted = _opt(body.get('classId'), 96)
        if wanted:
            _doc_by_id(store, K_CLASS, require_id(wanted), message='未找到这个班级档案。')
        if wanted != str(doc.get('classId') or ''):
            class_change = wanted

    persistent = mode == 'persistent'
    if not changes and class_change is None:
        return {'project': doc, 'changed': False, 'temporary': not persistent,
                'persisted': False, 'taskSnapshot': None}

    # 仅绑定/解绑班级（未明确 mode=temporary）是独立的结构操作：直接生效，不产生内容快照。
    # 明确 mode=temporary 的班级改动只进入任务快照（仅本次生成用该班），不改课题绑定。
    if not changes and class_change is not None and mode != 'temporary':
        doc['classId'] = class_change
        doc['updatedAt'] = _now()
        with store.transaction():
            store.put(K_PROJECT, doc['id'], doc)
        return {'project': doc, 'changed': True, 'needsConfirm': False, 'persisted': True,
                'temporary': False, 'taskSnapshot': None, 'binding': True, 'templateUnchanged': True}

    if not persistent:
        # 本次临时要求：只进入当前生成任务快照（返回值，由客户端仅保存在内存并随下一次生成提交），
        # 不改课题、班级、模板或偏好，也不写入任何存储。
        snapshot = _build_task_snapshot(doc, changes, class_change)
        return {
            'project': doc,
            'changed': False,
            'temporary': True,
            'persisted': False,
            'needsConfirm': False,
            'taskSnapshot': snapshot,
            'templateUnchanged': True,
            'classUnchanged': True,
            'preferenceUnchanged': True,
            'projectUnchanged': True,
            'message': '仅本次生成任务生效；课题、班级、模板与偏好均未改动。',
        }

    # 明确持续变更：任何实际内容变更都先对照「当前课题」预览确认——即使新值恰好等于模板值
    # （例如课题已确认 40 分钟、模板 45 分钟，教师要持续改回 45 分钟）也不能跳过确认。
    # 预览列全所有变化字段（当前课题值、模板参考值、拟改值）；未确认不改任何字段，拒绝保持原值。
    if persistent and not confirm:
        fields = []
        for field, value in changes.items():
            entry: dict[str, Any] = {
                'field': field,
                'current': doc.get(field),
                'template': template.get(field) if template is not None else None,
                'proposed': value,
            }
            if template is not None:
                entry['differsFromTemplate'] = template.get(field) != value
            fields.append(entry)
        hint = ('确认后只更新本课题，不会改写模板或其他课题。' if template is not None
                else '确认后只更新本课题的后续生成；拒绝则保持原值。')
        preview = {
            'fields': fields,
            'scope': '仅该课题',
            'templateUnaffected': True,
            'hint': hint,
        }
        if class_change is not None:
            preview['classChange'] = {'from': str(doc.get('classId') or ''), 'to': class_change}
        return {
            'project': doc,
            'changed': False,
            'needsConfirm': True,
            'preview': preview,
        }

    if class_change is not None:
        doc['classId'] = class_change
    for field, value in changes.items():
        doc[field] = value
        overrides = doc.setdefault('overrides', {})
        overrides[field] = {'mode': 'persistent', 'at': _now()}
    doc['updatedAt'] = _now()
    with store.transaction():
        store.put(K_PROJECT, doc['id'], doc)
    return {'project': doc, 'changed': True, 'needsConfirm': False,
            'persistedToTemplate': False, 'templateUnchanged': True}


def _build_task_snapshot(doc: dict[str, Any], changes: dict[str, Any], class_change: str | None) -> dict[str, Any]:
    """一次性生成任务快照：仅本次生成有效，不写入任何存储（不在 store 中登记）。"""
    overrides = dict(changes)
    if class_change is not None:
        overrides['classId'] = class_change
    effective = {field: doc.get(field) for field in
                 ('title', 'subject', 'grade', 'durationMin', 'goals', 'background', 'classId')}
    effective.update(overrides)
    return {
        'id': 'snap_' + secrets.token_hex(8),
        'projectId': doc['id'],
        'mode': 'temporary',
        'scope': '仅本次生成任务',
        'persisted': False,
        'createdAt': _now(),
        'overrides': overrides,
        'effective': effective,
        'templateId': doc.get('templateId'),
        'templateUnchanged': True,
        'classUnchanged': True,
        'preferenceUnchanged': True,
        'projectUnchanged': True,
    }


def validate_candidate(candidate: Any) -> dict[str, Any]:
    """校验 AI 候选；非法候选不得进入正文或候选历史。"""
    if not isinstance(candidate, dict):
        raise Round2Invalid('候选内容格式不正确，未采用。')
    title = require_text(candidate.get('title'), name='title', max_length=200).strip()
    if not title:
        raise Round2Invalid('候选内容缺少标题，未采用。')
    duration = _duration(candidate.get('durationMin', 45))
    goals = _goals(candidate.get('goals'))
    return {'title': title, 'durationMin': duration, 'goals': goals,
            'summary': _opt(candidate.get('summary'), 2000)}


def add_candidate(store, project_id: str, body: Any) -> dict[str, Any]:
    body = require_dict(body)
    project = _doc_by_id(store, K_PROJECT, require_id(project_id), message='未找到这个课题。')
    clean = validate_candidate(body.get('candidate'))  # 非法直接 422，不写任何集合
    doc = {'id': new_id('cand'), 'projectId': project['id'], **clean, 'createdAt': _now()}
    with store.transaction():
        store.put(K_CANDIDATE, doc['id'], doc)
    return {'accepted': True, 'candidate': doc}


# ---------------------------------------------------------------- 5B 班级与偏好

def create_class(store, body: Any) -> dict[str, Any]:
    body = require_dict(body)
    name = require_text(body.get('name'), name='name', max_length=120).strip()
    if not name:
        raise Round2Invalid('班级名称不能为空。')
    grade = _opt(body.get('grade'), 60)
    school_year = _opt(body.get('schoolYear'), 40)
    for existing in store.list(K_CLASS):
        if not isinstance(existing, dict):
            continue
        if existing.get('name') == name and (existing.get('grade') or '') == grade and (existing.get('schoolYear') or '') == school_year:
            raise Round2Conflict('同学年、同年级下已有同名班级，请换一个名称或年份。')
    stamp = _now()
    doc = {
        'id': new_id('cls'),
        'name': name,
        'grade': grade,
        'schoolYear': school_year,
        'subject': _opt(body.get('subject'), 60),
        'studentCount': int(body.get('studentCount') or 0) if str(body.get('studentCount') or '0').isdigit() else 0,
        'background': _opt(body.get('background'), 4000),
        'defaultDurationMin': _duration(body['defaultDurationMin']) if body.get('defaultDurationMin') is not None else None,
        'createdAt': stamp,
        'updatedAt': stamp,
    }
    with store.transaction():
        store.put(K_CLASS, doc['id'], doc)
    return {'class': doc}


def list_classes(store) -> dict[str, Any]:
    items = sorted([d for d in store.list(K_CLASS) if isinstance(d, dict)], key=lambda d: (d.get('schoolYear') or '', d.get('name') or ''))
    return {'items': items, 'total': len(items)}


def _class_name_taken(store, name: str, grade: str, school_year: str, *, exclude_id: str = '') -> bool:
    for existing in store.list(K_CLASS):
        if not isinstance(existing, dict) or existing.get('id') == exclude_id:
            continue
        if existing.get('name') == name and (existing.get('grade') or '') == grade and (existing.get('schoolYear') or '') == school_year:
            return True
    return False


def update_class(store, class_id: str, body: Any) -> dict[str, Any]:
    """编辑班级档案。只影响之后读取该档案的课题；已保存的课题/教案快照与历史进度不被回写。"""
    body = require_dict(body)
    doc = _doc_by_id(store, K_CLASS, require_id(class_id), message='未找到这个班级档案。')
    name = doc.get('name') or ''
    grade = doc.get('grade') or ''
    school_year = doc.get('schoolYear') or ''
    if 'name' in body:
        name = require_text(body.get('name'), name='name', max_length=120).strip()
        if not name:
            raise Round2Invalid('班级名称不能为空。')
    if 'grade' in body:
        grade = _opt(body.get('grade'), 60)
    if 'schoolYear' in body:
        school_year = _opt(body.get('schoolYear'), 40)
    if _class_name_taken(store, name, grade, school_year, exclude_id=doc['id']):
        raise Round2Conflict('同学年、同年级下已有同名班级，请换一个名称或年份。')
    doc['name'] = name
    doc['grade'] = grade
    doc['schoolYear'] = school_year
    for field, limit in (('subject', 60), ('background', 4000)):
        if field in body:
            doc[field] = _opt(body.get(field), limit)
    if 'defaultDurationMin' in body:
        raw = body.get('defaultDurationMin')
        doc['defaultDurationMin'] = None if raw in (None, '') else _duration(raw)
    if 'studentCount' in body:
        raw_count = str(body.get('studentCount') or '0')
        doc['studentCount'] = int(raw_count) if raw_count.isdigit() else 0
    doc['updatedAt'] = _now()
    with store.transaction():
        store.put(K_CLASS, doc['id'], doc)
    return {'class': doc}


def delete_class(store, class_id: str) -> dict[str, Any]:
    """删除班级档案。历史教案与课题中已保存的快照不回写；此后不再按该班提供进度/偏好。"""
    doc = _doc_by_id(store, K_CLASS, require_id(class_id), message='未找到这个班级档案。')
    with store.transaction():
        store.delete(K_CLASS, doc['id'])
    return {'deleted': True, 'id': doc['id']}


def _scope_value(store, scope: str, value: Any) -> str:
    if scope == 'general':
        return ''
    if scope == 'subject':
        subj = _opt(value, 60)
        if not subj:
            raise Round2Invalid('学科范围需要指定学科。')
        return subj
    if scope == 'grade':
        grade = _opt(value, 60)
        if not grade:
            raise Round2Invalid('年级范围需要指定年级。')
        return grade
    class_id = require_id(value, name='scopeValue')
    if not isinstance(store.get(K_CLASS, class_id), dict):
        raise Round2NotFound('未找到这个班级档案。')
    return class_id


def _obs_id(key: str, value: str, scope_tag: str, change_id: str) -> str:
    return 'obs:' + '|'.join([key, value, scope_tag, change_id])


def _make_suggestion(store, key: str, value: str, scope: str, scope_value: str, explicit: bool, count: int) -> dict[str, Any]:
    for pref in store.list(K_PREF):
        if not isinstance(pref, dict):
            continue
        if pref.get('key') == key and pref.get('value') == value and pref.get('scope') == scope and (pref.get('scopeValue') or '') == scope_value and pref.get('status') == 'suggested':
            pref['evidenceCount'] = count
            pref['updatedAt'] = _now()
            with store.transaction():
                store.put(K_PREF, pref['id'], pref)
            return pref
    stamp = _now()
    pref = {
        'id': new_id('pref'),
        'key': key,
        'value': value,
        'scope': scope,
        'scopeValue': scope_value,
        'status': 'suggested',
        'explicit': explicit,
        'evidenceCount': count,
        'createdAt': stamp,
        'updatedAt': stamp,
        'confirmedAt': '',
        'rejectedAt': '',
    }
    with store.transaction():
        store.put(K_PREF, pref['id'], pref)
    return pref


def observe_preference(store, body: Any) -> dict[str, Any]:
    """记录一次修改观察。同一 changeId 重复保存只计一次；撤销会移除该证据；仅产生建议，不生效。"""
    body = require_dict(body)
    key = require_text(body.get('key'), name='key', max_length=120).strip()
    value = require_text(body.get('value'), name='value', max_length=500).strip()
    scope = require_choice(body.get('scope', 'general'), SCOPES)
    raw_scope = body.get('scopeValue') if scope != 'class' else body.get('classId', body.get('scopeValue'))
    scope_value = _scope_value(store, scope, raw_scope)
    change_id = require_id(body.get('changeId'), name='changeId')
    explicit = bool(body.get('explicit') is True)

    undo_of = body.get('undoOf')
    if undo_of:
        target = store.get(K_OBS, _obs_id(key, value, scope + '|' + scope_value, require_id(undo_of, name='undoOf')))
        removed = False
        if isinstance(target, dict):
            with store.transaction():
                store.delete(K_OBS, target['id'])
            removed = True
        count = _evidence_count(store, key, value, scope, scope_value)
        # 撤销后既没有「明确长期表达」证据、一致次数又低于阈值：此前由此产生的待确认建议一并撤回，
        # 避免「撤销」后仍留下长期记忆建议；已确认/已拒绝的建议不受影响。
        remaining_explicit = any(
            isinstance(o, dict) and o.get('explicit') and o.get('key') == key and o.get('value') == value
            and o.get('scope') == scope and (o.get('scopeValue') or '') == scope_value
            for o in store.list(K_OBS)
        )
        withdrawn: list[str] = []
        if removed and not remaining_explicit and count < SUGGESTION_THRESHOLD:
            for pref in store.list(K_PREF):
                if (isinstance(pref, dict) and pref.get('status') == 'suggested' and pref.get('key') == key
                        and pref.get('value') == value and pref.get('scope') == scope
                        and (pref.get('scopeValue') or '') == scope_value):
                    with store.transaction():
                        store.delete(K_PREF, pref['id'])
                    withdrawn.append(pref['id'])
        return {'counted': False, 'undone': removed, 'evidenceCount': count, 'suggestionCreated': False,
                'suggestionsWithdrawn': withdrawn}

    obs_id = _obs_id(key, value, scope + '|' + scope_value, change_id)
    if isinstance(store.get(K_OBS, obs_id), dict):
        count = _evidence_count(store, key, value, scope, scope_value)
        return {'counted': False, 'duplicate': True, 'evidenceCount': count, 'suggestionCreated': False}

    obs = {'id': obs_id, 'key': key, 'value': value, 'scope': scope, 'scopeValue': scope_value,
           'changeId': change_id, 'explicit': explicit, 'createdAt': _now()}
    with store.transaction():
        store.put(K_OBS, obs_id, obs)
    count = _evidence_count(store, key, value, scope, scope_value)
    explicit_seen = explicit or any(
        isinstance(o, dict) and o.get('explicit') and o.get('key') == key and o.get('value') == value
        and o.get('scope') == scope and (o.get('scopeValue') or '') == scope_value
        for o in store.list(K_OBS)
    )
    suggestion = None
    if explicit_seen or count >= SUGGESTION_THRESHOLD:
        suggestion = _make_suggestion(store, key, value, scope, scope_value, explicit_seen, count)
    return {
        'counted': True,
        'evidenceCount': count,
        'threshold': SUGGESTION_THRESHOLD,
        'explicit': explicit_seen,
        'suggestionCreated': suggestion is not None,
        'suggestion': suggestion,
    }


def _evidence_count(store, key: str, value: str, scope: str, scope_value: str) -> int:
    return sum(
        1 for o in store.list(K_OBS)
        if isinstance(o, dict) and o.get('key') == key and o.get('value') == value
        and o.get('scope') == scope and (o.get('scopeValue') or '') == scope_value
    )


def list_preferences(store, *, status: str = '') -> dict[str, Any]:
    items = [d for d in store.list(K_PREF) if isinstance(d, dict)]
    if status:
        if status not in ('suggested', 'confirmed', 'rejected'):
            raise Round2Invalid('偏好状态筛选不正确。')
        items = [p for p in items if p.get('status') == status]
    items.sort(key=lambda p: p.get('updatedAt', ''), reverse=True)
    return {'items': items, 'total': len(items)}


def confirm_preference(store, pref_id: str, body: Any) -> dict[str, Any]:
    body = require_dict(body or {})
    pref = _doc_by_id(store, K_PREF, require_id(pref_id), message='未找到这条偏好建议。')
    if pref.get('status') == 'rejected':
        raise Round2Conflict('这条建议已被拒绝，请重新提出后再确认。')
    scope = pref.get('scope') or 'general'
    scope_value = pref.get('scopeValue') or ''
    if 'scope' in body and body.get('scope') is not None:
        scope = require_choice(body.get('scope'), SCOPES)
        raw = body.get('scopeValue') if scope != 'class' else body.get('classId', body.get('scopeValue'))
        scope_value = _scope_value(store, scope, raw)
    stamp = _now()
    # 同一 (key, scope, scopeValue) 已有确认项则替换其值（保持每条偏好唯一生效）
    for other in store.list(K_PREF):
        if not isinstance(other, dict) or other.get('id') == pref.get('id'):
            continue
        if (other.get('key') == pref.get('key') and other.get('status') == 'confirmed'
                and other.get('scope') == scope and (other.get('scopeValue') or '') == scope_value):
            other['value'] = pref.get('value')
            other['updatedAt'] = stamp
            with store.transaction():
                store.put(K_PREF, other['id'], other)
            pref['status'] = 'superseded'
            pref['updatedAt'] = stamp
            with store.transaction():
                store.put(K_PREF, pref['id'], pref)
            return {'preference': other, 'superseded': True}
    pref['scope'] = scope
    pref['scopeValue'] = scope_value
    pref['status'] = 'confirmed'
    pref['confirmedAt'] = stamp
    pref['updatedAt'] = stamp
    with store.transaction():
        store.put(K_PREF, pref['id'], pref)
    return {'preference': pref, 'superseded': False}


def reject_preference(store, pref_id: str) -> dict[str, Any]:
    pref = _doc_by_id(store, K_PREF, require_id(pref_id), message='未找到这条偏好建议。')
    if pref.get('status') == 'confirmed':
        raise Round2Conflict('已确认的偏好不能直接拒绝。')
    if pref.get('status') == 'suggested':
        pref['status'] = 'rejected'
        pref['rejectedAt'] = _now()
        pref['updatedAt'] = pref['rejectedAt']
        with store.transaction():
            store.put(K_PREF, pref['id'], pref)
    return {'preference': pref}


def effective_preferences(store, *, subject: str = '', grade: str = '', class_id: str = '') -> dict[str, Any]:
    """按适用范围解析已确认偏好：班级 > 年级 > 学科 > 通用；不同范围的同 key 叠加。"""
    rank = {'class': 4, 'grade': 3, 'subject': 2, 'general': 1}
    matched: dict[str, dict[str, Any]] = {}
    for pref in store.list(K_PREF):
        if not isinstance(pref, dict) or pref.get('status') != 'confirmed':
            continue
        scope = pref.get('scope') or 'general'
        value = pref.get('scopeValue') or ''
        if scope == 'subject' and (not subject or value != subject):
            continue
        if scope == 'grade' and (not grade or value != grade):
            continue
        if scope == 'class' and (not class_id or value != class_id):
            continue
        key = pref.get('key') or ''
        if key not in matched or rank[scope] > rank[matched[key].get('scope') or 'general'] or (
                rank[scope] == rank[matched[key].get('scope') or 'general'] and pref.get('updatedAt', '') > matched[key].get('updatedAt', '')):
            matched[key] = pref
    items = sorted(matched.values(), key=lambda p: (-rank[p.get('scope') or 'general'], p.get('key') or ''))
    return {'items': items, 'total': len(items), 'context': {'subject': subject, 'grade': grade, 'classId': class_id}}


def project_context(store, project_id: str) -> dict[str, Any]:
    """已确认的课题生成上下文：课题背景 > 长期偏好；模板与班级资料冲突不静默覆盖。

    临时要求不落库、不进入这里的 effective；它只随 update_project(temporary) 返回的任务快照
    由客户端合并进「下一次」生成请求（temporaryRequirements 仅为兼容保留，恒为空）。
    """
    project = _doc_by_id(store, K_PROJECT, require_id(project_id), message='未找到这个课题。')
    class_id = project.get('classId') or ''
    subject = project.get('subject') or ''
    grade = project.get('grade') or ''
    prefs = effective_preferences(store, subject=subject, grade=grade, class_id=class_id)['items']
    temporary = []
    effective = {p['key']: p['value'] for p in prefs}
    # 课题背景（比长期偏好更具体）优先于长期偏好
    if str(project.get('background') or '').strip():
        effective['background'] = str(project.get('background'))
    if project.get('durationMin') is not None:
        effective['durationMin'] = str(project.get('durationMin'))
    out: dict[str, Any] = {
        'projectId': project['id'],
        'title': project.get('title') or '',
        'subject': subject,
        'grade': grade,
        'classId': class_id,
        'durationMin': project.get('durationMin'),
        'goals': project.get('goals') or [],
        'background': project.get('background') or '',
        'temporaryRequirements': temporary,
        'preferences': prefs,
        'effective': effective,
        'templateId': project.get('templateId'),
    }
    if class_id:
        klass = store.get(K_CLASS, class_id)
        if isinstance(klass, dict):
            out['class'] = {'id': klass['id'], 'name': klass['name'], 'grade': klass.get('grade') or '',
                            'schoolYear': klass.get('schoolYear') or '', 'background': klass.get('background') or ''}
        # 5C：只有教师确认后的实际进度才进入生成上下文（建议/取消/仅生成均不写入）
        out['progress'] = _progress_items(store, class_id)
        out['progressRevision'] = _rev(store, class_id)
    else:
        out['progress'] = []
        out['progressRevision'] = 0
    out['backgroundMissing'] = not str(project.get('background') or '').strip()
    out['canGenerateWithoutBackground'] = True
    return out


# ---------------------------------------------------------------- 5C 实际授课

def _next_rev(store, class_id: str) -> int:
    doc = store.get(K_REV, class_id)
    return int((doc or {}).get('rev') or 0) + 1 if isinstance(doc, dict) else 1


def _rev(store, class_id: str) -> int:
    doc = store.get(K_REV, class_id)
    return int(doc.get('rev') or 0) if isinstance(doc, dict) else 0


def _progress_items(store, class_id: str) -> list[dict[str, Any]]:
    items = [d for d in store.list(K_PROGRESS) if isinstance(d, dict) and d.get('classId') == class_id]
    items.sort(key=lambda d: (d.get('topic') or ''))
    return items


def suggest_progress(store, body: Any) -> dict[str, Any]:
    body = require_dict(body)
    class_id = require_id(body.get('classId'), name='classId')
    if not isinstance(store.get(K_CLASS, class_id), dict):
        raise Round2NotFound('未找到这个班级档案。')
    raw_items = require_list(body.get('items'), max_items=100)
    items = []
    for raw in raw_items:
        if not isinstance(raw, dict):
            raise Round2Invalid('进度建议条目格式不正确。')
        topic = require_text(raw.get('topic'), name='topic', max_length=120).strip()
        state = require_choice(raw.get('state', 'pending'), PROGRESS_STATES)
        if not topic:
            raise Round2Invalid('进度建议缺少课题内容。')
        items.append({'topic': topic, 'state': state})
    if not items:
        raise Round2Invalid('进度建议不能为空。')
    stamp = _now()
    doc = {
        'id': new_id('psg'),
        'classId': class_id,
        'projectId': _opt(body.get('projectId'), 96),
        'items': items,
        'description': _opt(body.get('description'), 1000),
        'status': 'suggested',
        'edited': False,
        'baseRevision': _rev(store, class_id),
        'createdAt': stamp,
        'updatedAt': stamp,
    }
    with store.transaction():
        store.put(K_SUGGESTION, doc['id'], doc)
    return {'suggestion': doc, 'progress': _progress_items(store, class_id), 'changed': False}


def update_progress_suggestion(store, suggestion_id: str, body: Any) -> dict[str, Any]:
    body = require_dict(body)
    doc = _doc_by_id(store, K_SUGGESTION, require_id(suggestion_id), message='未找到这条进度建议。')
    if doc.get('status') != 'suggested':
        raise Round2Conflict('这条建议已处理，不能再修改。')
    if 'items' in body:
        raw_items = require_list(body.get('items'), max_items=100)
        items = []
        for raw in raw_items:
            if not isinstance(raw, dict):
                raise Round2Invalid('进度建议条目格式不正确。')
            topic = require_text(raw.get('topic'), name='topic', max_length=120).strip()
            state = require_choice(raw.get('state', 'pending'), PROGRESS_STATES)
            if not topic:
                raise Round2Invalid('进度建议缺少课题内容。')
            items.append({'topic': topic, 'state': state})
        if not items:
            raise Round2Invalid('进度建议不能为空。')
        doc['items'] = items
        doc['edited'] = True
    if 'description' in body:
        doc['description'] = _opt(body.get('description'), 1000)
    doc['updatedAt'] = _now()
    with store.transaction():
        store.put(K_SUGGESTION, doc['id'], doc)
    return {'suggestion': doc, 'progress': _progress_items(store, doc['classId']), 'changed': False}


def confirm_progress(store, suggestion_id: str) -> dict[str, Any]:
    doc = _doc_by_id(store, K_SUGGESTION, require_id(suggestion_id), message='未找到这条进度建议。')
    class_id = doc['classId']
    if doc.get('status') == 'confirmed':
        return {'suggestion': doc, 'alreadyConfirmed': True, 'applied': [], 'progress': _progress_items(store, class_id)}
    if doc.get('status') == 'cancelled':
        raise Round2Conflict('这条进度建议已取消，请重新查看后再确认。')
    if int(doc.get('baseRevision') or 0) != _rev(store, class_id):
        raise Round2Conflict('班级进度已变化，这条旧建议已过期，请重新生成建议。')
    stamp = _now()
    applied = []
    with store.transaction():
        for item in doc.get('items') or []:
            topic = item['topic']
            state = item['state']
            pid = f'{class_id}:{topic}'
            existing = store.get(K_PROGRESS, pid)
            if state == 'pending' and isinstance(existing, dict) and existing.get('state') in ('done', 'partial'):
                # 已确认完成/部分完成的课题不会因后续建议未列出而被降级为待讲
                continue
            record = {'id': pid, 'classId': class_id, 'topic': topic, 'state': state,
                      'source': 'suggestion', 'suggestionId': doc['id'],
                      'updatedAt': stamp, 'createdAt': (existing or {}).get('createdAt', stamp) if isinstance(existing, dict) else stamp}
            store.put(K_PROGRESS, pid, record)
            applied.append(record)
        rev = _next_rev(store, class_id)
        store.put(K_REV, class_id, {'classId': class_id, 'rev': rev, 'updatedAt': stamp})
    doc['status'] = 'confirmed'
    doc['confirmedAt'] = stamp
    doc['updatedAt'] = stamp
    with store.transaction():
        store.put(K_SUGGESTION, doc['id'], doc)
    return {'suggestion': doc, 'alreadyConfirmed': False, 'applied': applied, 'progress': _progress_items(store, class_id)}


def cancel_progress(store, suggestion_id: str) -> dict[str, Any]:
    doc = _doc_by_id(store, K_SUGGESTION, require_id(suggestion_id), message='未找到这条进度建议。')
    if doc.get('status') == 'confirmed':
        raise Round2Conflict('已确认的进度建议不能取消。')
    if doc.get('status') == 'suggested':
        doc['status'] = 'cancelled'
        doc['updatedAt'] = _now()
        with store.transaction():
            store.put(K_SUGGESTION, doc['id'], doc)
    return {'suggestion': doc, 'changed': False, 'progress': _progress_items(store, doc['classId'])}


def get_progress(store, class_id: str) -> dict[str, Any]:
    class_id = require_id(class_id, name='classId')
    if not isinstance(store.get(K_CLASS, class_id), dict):
        raise Round2NotFound('未找到这个班级档案。')
    return {'classId': class_id, 'items': _progress_items(store, class_id), 'revision': _rev(store, class_id)}


# ---------------------------------------------------------------- 自然语言辅助（本地规则，不调用模型）

LONG_TERM_CUES = ('以后', '今后', '之后都', '之后每', '长期', '每次', '每节', '每一节', '一直', '始终', '将来', '往后', '固定', '一律')
_STATE_WORDS = (
    ('pending', ('还没讲', '没讲完', '没讲', '未讲', '待讲', '下次讲', '下次再讲', '留到下次', '没上完', '未完成', '待完成')),
    ('partial', ('只讲了一半', '讲了一半', '只讲了一部分', '讲了一部分', '部分完成', '部分')),
    ('done', ('讲完了', '讲完', '讲过了', '已讲完', '已讲', '上完了', '上完', '已完成', '完成', '学完了', '学完')),
)
_FILLER_WORDS = ('今天上课', '今天', '昨天', '刚才', '这次', '这节课', '我们', '已经', '把', '我想', '然后', '还有', '另外', '其中', '对于', '关于')


def _clean_topic(clause: str, state_words: tuple[str, ...]) -> str:
    text = clause
    for word in state_words + _FILLER_WORDS:
        text = text.replace(word, '')
    return text.strip(' \t的了：:、，,。.;；')


def interpret_progress(store, body: Any) -> dict[str, Any]:
    """把教师的自然语言描述解析成可编辑的进度建议条目（只读、不写任何进度或建议记录）。

    本地确定性规则解析：识别「讲完/部分/待讲」等线索并去掉口语词；无法识别的片段不猜测、写入 unrecognized。
    教师核对、修改并确认后才会写入进度（确认仍走 /progress/suggestions + confirm）。
    """
    body = require_dict(body)
    text = _opt(body.get('text'), 2000)
    if not text:
        raise Round2Invalid('请先描述一下今天讲到哪了。')
    items: list[dict[str, Any]] = []
    problems: list[str] = []
    seen: set[str] = set()
    for raw in re.split(r'[，,；;。.\n！!？?]+', text):
        clause = raw.strip()
        if not clause:
            continue
        state = ''
        words: tuple[str, ...] = ()
        for key, candidates in _STATE_WORDS:
            if any(word in clause for word in candidates):
                state = key
                words = candidates
                break
        if not state:
            problems.append(clause)
            continue
        topic = _clean_topic(clause, words)
        if not topic:
            problems.append(clause)
            continue
        if topic in seen:
            continue
        seen.add(topic)
        items.append({'topic': topic[:120], 'state': state})
    hint = ('请用自然语言说清「讲完了什么、什么只讲了一部分、下次讲什么」，例如：今天讲完了一次函数图像，性质只讲了一半，下次讲性质。'
            if not items else '已从描述中提取条目；请逐项核对、修改后再确认，确认前不会写入进度。')
    return {'items': items, 'unrecognized': problems, 'hint': hint, 'source': 'local-rules', 'changed': False}


def _preference_proposals(text: str, scope: str, scope_value: str) -> list[dict[str, Any]]:
    out: list[dict[str, Any]] = []
    match = re.search(r'(\d{1,3})\s*(?:分钟|min)', text)
    if match:
        minutes = int(match.group(1))
        if DURATION_RANGE[0] <= minutes <= DURATION_RANGE[1]:
            out.append({'key': 'durationMin', 'value': str(minutes), 'label': f'课时 {minutes} 分钟',
                        'scope': scope, 'scopeValue': scope_value})
    if any(word in text for word in ('目标', '学会', '掌握')):
        out.append({'key': 'goals', 'value': text, 'label': '教学目标：' + text[:40],
                    'scope': scope, 'scopeValue': scope_value})
    elif any(word in text for word in ('背景', '学情', '基础', '设备', '投影', '板书', '教室', '班')):
        out.append({'key': 'background', 'value': text, 'label': '背景/学情：' + text[:40],
                    'scope': scope, 'scopeValue': scope_value})
    elif not out:
        out.append({'key': 'background', 'value': text, 'label': '背景/学情：' + text[:40],
                    'scope': scope, 'scopeValue': scope_value})
    return out


def interpret_preference(store, body: Any) -> dict[str, Any]:
    """识别教师自然语言里的「明确长期表达」，只返回可确认的偏好候选（不落库、不生效）。

    默认范围：显式 scope（并校验 scopeValue/classId）＞ 当前班级 ＞ 学科 ＞ 年级 ＞ 通用。
    没有长期线索时明确告知只影响本次，不生成候选，避免把一次临时要求误记为长期偏好。
    """
    body = require_dict(body)
    text = _opt(body.get('text'), 500)
    if not text:
        raise Round2Invalid('请先写下你的长期要求。')
    explicit = any(cue in text for cue in LONG_TERM_CUES)
    if not explicit:
        return {'longTerm': False, 'proposals': [], 'text': text,
                'hint': '这更像本次要求：只影响当前任务，不会记为长期偏好。若希望长期沿用，请明确说「以后每节课……」。'}
    if 'scope' in body and body.get('scope'):
        scope = require_choice(body.get('scope'), SCOPES)
        raw = body.get('scopeValue') if scope != 'class' else body.get('classId', body.get('scopeValue'))
    else:
        scope = 'general'
        raw = ''
        if body.get('classId'):
            scope, raw = 'class', body.get('classId')
        elif _opt(body.get('subject'), 60):
            scope, raw = 'subject', _opt(body.get('subject'), 60)
        elif _opt(body.get('grade'), 60):
            scope, raw = 'grade', _opt(body.get('grade'), 60)
    if scope == 'subject' and not _opt(raw, 60):
        raw = _opt(body.get('subject'), 60)
    if scope == 'grade' and not _opt(raw, 60):
        raw = _opt(body.get('grade'), 60)
    scope_value = _scope_value(store, scope, raw)
    proposals = _preference_proposals(text, scope, scope_value)
    return {'longTerm': True, 'proposals': proposals, 'text': text, 'scope': scope, 'scopeValue': scope_value,
            'hint': '仅生成建议，尚未生效；确认前可修改范围（通用/学科/年级/班级）。'}


def add_routes(api, scope, call, *, studio_scope=None) -> None:
    router = APIRouter(prefix='/round2/teaching', tags=['round2-teaching'])

    @router.post('/templates')
    async def tpl_create(request: Request):
        store = scope(request)
        body = await read_json(request)
        return await call(create_template, store, body)

    @router.get('/templates')
    async def tpl_list(request: Request):
        return await call(list_templates, scope(request))

    @router.patch('/templates/{template_id}')
    async def tpl_update(request: Request, template_id: str):
        store = scope(request)
        body = await read_json(request)
        return await call(update_template, store, template_id, body)

    @router.delete('/templates/{template_id}')
    async def tpl_delete(request: Request, template_id: str):
        return await call(delete_template, scope(request), template_id)

    @router.post('/projects')
    async def prj_create(request: Request):
        store = scope(request)
        body = await read_json(request)
        return await call(create_project, store, body)

    @router.get('/projects')
    async def prj_list(request: Request):
        return await call(list_projects, scope(request))

    @router.get('/projects/{project_id}')
    async def prj_get(request: Request, project_id: str):
        return await call(get_project, scope(request), project_id)

    @router.patch('/projects/{project_id}')
    async def prj_update(request: Request, project_id: str):
        store = scope(request)
        body = await read_json(request)
        return await call(update_project, store, project_id, body)

    @router.get('/projects/{project_id}/context')
    async def prj_context(request: Request, project_id: str):
        return await call(project_context, scope(request), project_id)

    @router.post('/projects/{project_id}/candidates')
    async def prj_candidate(request: Request, project_id: str):
        store = scope(request)
        body = await read_json(request)
        return await call(add_candidate, store, project_id, body)

    @router.post('/classes')
    async def cls_create(request: Request):
        store = scope(request)
        body = await read_json(request)
        return await call(create_class, store, body)

    @router.get('/classes')
    async def cls_list(request: Request):
        return await call(list_classes, scope(request))

    @router.patch('/classes/{class_id}')
    async def cls_update(request: Request, class_id: str):
        store = scope(request)
        body = await read_json(request)
        return await call(update_class, store, class_id, body)

    @router.delete('/classes/{class_id}')
    async def cls_delete(request: Request, class_id: str):
        return await call(delete_class, scope(request), class_id)

    @router.post('/preferences/interpret')
    async def pref_interpret(request: Request):
        store = scope(request)
        body = await read_json(request)
        return await call(interpret_preference, store, body)

    @router.post('/preferences/observations')
    async def pref_obs(request: Request):
        store = scope(request)
        body = await read_json(request)
        return await call(observe_preference, store, body)

    @router.get('/preferences')
    async def pref_list(request: Request, status: str = ''):
        return await call(list_preferences, scope(request), status=status)

    @router.get('/preferences/effective')
    async def pref_effective(request: Request, subject: str = '', grade: str = '', classId: str = ''):
        return await call(effective_preferences, scope(request), subject=subject, grade=grade, class_id=classId)

    @router.post('/preferences/{pref_id}/confirm')
    async def pref_confirm(request: Request, pref_id: str):
        store = scope(request)
        body = await read_json(request)
        return await call(confirm_preference, store, pref_id, body)

    @router.post('/preferences/{pref_id}/reject')
    async def pref_reject(request: Request, pref_id: str):
        return await call(reject_preference, scope(request), pref_id)

    @router.post('/progress/suggestions')
    async def psg_create(request: Request):
        store = scope(request)
        body = await read_json(request)
        return await call(suggest_progress, store, body)

    @router.post('/progress/interpret')
    async def psg_interpret(request: Request):
        store = scope(request)
        body = await read_json(request)
        return await call(interpret_progress, store, body)

    @router.patch('/progress/suggestions/{suggestion_id}')
    async def psg_update(request: Request, suggestion_id: str):
        store = scope(request)
        body = await read_json(request)
        return await call(update_progress_suggestion, store, suggestion_id, body)

    @router.post('/progress/suggestions/{suggestion_id}/confirm')
    async def psg_confirm(request: Request, suggestion_id: str):
        return await call(confirm_progress, scope(request), suggestion_id)

    @router.post('/progress/suggestions/{suggestion_id}/cancel')
    async def psg_cancel(request: Request, suggestion_id: str):
        return await call(cancel_progress, scope(request), suggestion_id)

    @router.get('/progress/{class_id}')
    async def progress_get(request: Request, class_id: str):
        return await call(get_progress, scope(request), class_id)

    api.include_router(router)
