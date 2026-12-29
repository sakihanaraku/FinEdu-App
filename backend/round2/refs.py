"""4B 整理本阅读：可折叠目录、阅读布局与筛选计数（仅学生，经 Studio 只读入口）。

- 目录（按科目 → 知识点）与阅读正文使用**同一组筛选条件**读取**全部页**，并基于完整结果集统计计数；
  不用分页首页的近似值，因此 100 条以上时各分类总数仍准确。
- 阅读项默认信息（正文、科目、知识点）与可展开的扩展信息（备注、掌握、标签、来源状态）分开返回；
  收起目录只影响前端展示，不改变后端的阅读顺序与位置。
- 教师账户无入口；直接请求接口一律 403。
"""
from __future__ import annotations

from typing import Any

from fastapi import APIRouter, Request

from .contracts import (
    ROLE_STUDENT,
    Round2Forbidden,
    Round2Invalid,
    Round2NotFound,
    Round2Unavailable,
    safe_text,
)

MASTERY_FILTERS = ('all', 'unfamiliar', 'fuzzy', 'understood', 'unmarked')
SORTS = ('subject', 'time', 'mastery', 'category')
PAGE_SIZE = 100
MAX_PAGES = 500


def _require_student(store) -> None:
    role = str(getattr(store, 'role', ROLE_STUDENT))
    if role != ROLE_STUDENT:
        raise Round2Forbidden('仅学生账户可访问整理本。')


def _clean(value: Any, limit: int = 100) -> str:
    if value is None:
        return ''
    if not isinstance(value, str):
        raise Round2Invalid('请求内容不符合要求，请检查后重试。')
    return safe_text(value, max_length=limit).strip()


def _collect(studio, *, query: str, subject: str, mastery: str, tag: str, sort: str) -> tuple[list[dict[str, Any]], int, int]:
    items: list[dict[str, Any]] = []
    total = 0
    page = 1
    while page <= MAX_PAGES:
        data = studio.list_entries({
            'page': page,
            'pageSize': PAGE_SIZE,
            'sort': sort,
            'query': query,
            'subject': None if subject == 'all' else subject,
            'mastery': mastery,
            'tag': None if tag == 'all' else tag,
        })
        if not isinstance(data, dict):
            break
        rows = data.get('items') or []
        items.extend([row for row in rows if isinstance(row, dict)])
        try:
            total = int(data.get('total') or 0)
        except (TypeError, ValueError):
            total = len(items)
        if not data.get('hasMore'):
            break
        page += 1
    return items, total, page


def _tag_names(entry: dict[str, Any]) -> list[str]:
    names: list[str] = []
    for tag in entry.get('tags') or []:
        if isinstance(tag, dict):
            name = str(tag.get('name') or '').strip()
        else:
            name = str(tag or '').strip()
        if name and name not in names:
            names.append(name)
    return names


def _knowledge(entry: dict[str, Any], tags: list[str]) -> str:
    topic = str(entry.get('topic') or '').strip()
    if topic:
        return topic
    return tags[0] if tags else '未分类'


def _reading_item(entry: dict[str, Any], order: int) -> dict[str, Any]:
    tags = _tag_names(entry)
    subject = str(entry.get('subject') or '').strip() or '未分类'
    knowledge = _knowledge(entry, tags)
    return {
        'id': entry.get('id') or '',
        'order': order,
        'subject': subject,
        'knowledge': knowledge,
        'text': entry.get('plainText') or '',
        'blocks': entry.get('blocks') or [],
        'extras': {
            'note': entry.get('note') or '',
            'mastery': entry.get('mastery') or 'unmarked',
            'masteryLabel': entry.get('masteryLabel') or '',
            'tags': tags,
            'source': entry.get('source'),
            'sourceState': entry.get('sourceState'),
            'createdAt': entry.get('createdAt') or '',
            'updatedAt': entry.get('updatedAt') or '',
        },
    }


def _sorted_counts(counter: dict[str, int], labels: dict[str, str] | None = None) -> list[dict[str, Any]]:
    rows = []
    for key, count in counter.items():
        row: dict[str, Any] = {'key': key, 'name': (labels or {}).get(key, key), 'count': count}
        rows.append(row)
    rows.sort(key=lambda r: (-r['count'], str(r['name'])))
    return rows


def notebook_outline(store, studio, *, query: str = '', subject: str = 'all', mastery: str = 'all', tag: str = 'all', sort: str = 'subject') -> dict[str, Any]:
    _require_student(store)
    if studio is None:
        raise Round2Unavailable('整理本暂时无法读取，请稍后重试。')
    if mastery not in MASTERY_FILTERS:
        raise Round2Invalid('掌握程度筛选不正确。')
    if sort not in SORTS:
        raise Round2Invalid('排序方式不正确。')
    query = _clean(query, 100)
    subject = _clean(subject, 60) or 'all'
    tag = _clean(tag, 80) or 'all'
    items, total, pages = _collect(studio, query=query, subject=subject, mastery=mastery, tag=tag, sort=sort)

    subject_counts: dict[str, int] = {}
    knowledge_counts: dict[str, int] = {}
    mastery_counts: dict[str, int] = {}
    tag_counts: dict[str, int] = {}
    mastery_labels: dict[str, str] = {}
    groups: dict[str, dict[str, list[str]]] = {}
    reading: list[dict[str, Any]] = []
    for index, entry in enumerate(items):
        tags = _tag_names(entry)
        subj = str(entry.get('subject') or '').strip() or '未分类'
        knowledge = _knowledge(entry, tags)
        subject_counts[subj] = subject_counts.get(subj, 0) + 1
        knowledge_counts[knowledge] = knowledge_counts.get(knowledge, 0) + 1
        mkey = str(entry.get('mastery') or 'unmarked')
        mastery_counts[mkey] = mastery_counts.get(mkey, 0) + 1
        label = str(entry.get('masteryLabel') or '')
        if label:
            mastery_labels[mkey] = label
        for name in tags:
            tag_counts[name] = tag_counts.get(name, 0) + 1
        groups.setdefault(subj, {}).setdefault(knowledge, []).append(str(entry.get('id') or ''))
        reading.append(_reading_item(entry, index))

    directory = []
    for subj in sorted(groups, key=lambda s: (-subject_counts.get(s, 0), s)):
        children = []
        for knowledge in sorted(groups[subj], key=lambda k: (-len(groups[subj][k]), k)):
            children.append({'knowledge': knowledge, 'count': len(groups[subj][knowledge]), 'entryIds': groups[subj][knowledge]})
        directory.append({'subject': subj, 'count': subject_counts.get(subj, 0), 'children': children})

    return {
        'role': str(getattr(store, 'role', ROLE_STUDENT)),
        'filters': {'query': query, 'subject': subject, 'mastery': mastery, 'tag': tag, 'sort': sort},
        'total': len(items),
        'serverTotal': total,
        'complete': True,
        'pagesScanned': pages,
        'counts': {
            'subjects': _sorted_counts(subject_counts),
            'knowledge': _sorted_counts(knowledge_counts),
            'mastery': _sorted_counts(mastery_counts, mastery_labels),
            'tags': _sorted_counts(tag_counts),
        },
        'directory': directory,
        'reading': reading,
    }


def notebook_entry(store, studio, entry_id: str) -> dict[str, Any]:
    _require_student(store)
    if studio is None:
        raise Round2Unavailable('整理本暂时无法读取，请稍后重试。')
    try:
        entry = studio.get_entry(entry_id)
    except Exception:
        raise Round2NotFound('未找到这条整理本条目，可能已被删除。') from None
    if not isinstance(entry, dict):
        raise Round2NotFound('未找到这条整理本条目，可能已被删除。')
    return {'item': _reading_item(entry, 0)}


def add_routes(api, scope, call, *, studio_scope=None) -> None:
    router = APIRouter(prefix='/round2/refs', tags=['round2-refs'])

    def _studio(request):
        if studio_scope is None:
            return None
        try:
            return studio_scope(request)
        except Exception:
            return None

    @router.get('/notebook/outline')
    async def refs_notebook_outline(
        request: Request,
        query: str = '',
        subject: str = 'all',
        mastery: str = 'all',
        tag: str = 'all',
        sort: str = 'subject',
    ):
        store = scope(request)
        return await call(
            notebook_outline, store, _studio(request),
            query=query, subject=subject, mastery=mastery, tag=tag, sort=sort,
        )

    @router.get('/notebook/entries/{entry_id}')
    async def refs_notebook_entry(request: Request, entry_id: str):
        store = scope(request)
        return await call(notebook_entry, store, _studio(request), entry_id)

    api.include_router(router)
