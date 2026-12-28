"""4A 学生接续：永久书签、近期记录合并去重、可关闭的首次使用提示。

- 书签只保存用户主动标记的**位置**（会话轮次或练习题目）与可选备注，不保存聊天正文副本；
  原会话被删除后只返回失效提示与位置，不返回任何已删正文；会话从回收站恢复后自动重新可定位。
- 近期记录来自 Studio 未删除会话；与书签命中同一位置时只出现一次（以书签优先并标记 alsoRecent）。
- 首次使用提示按账户持久化：关闭后不再出现（幂等），未关闭的提示不会因刷新重新计数。
- 今日计划续做与复测草稿仍由今日学习单独负责，这里只区分「最近会话」与「永久书签」。
"""
from __future__ import annotations

from typing import Any

from fastapi import APIRouter, Request

from .contracts import (
    ROLE_STUDENT,
    ROLE_TEACHER,
    Round2Error,
    Round2Forbidden,
    Round2Invalid,
    Round2NotFound,
    Round2Unavailable,
    iso,
    new_id,
    require_choice,
    require_dict,
    require_id,
    require_text,
    safe_text,
    utcnow,
)
from .http import read_json

KIND_BOOKMARK = 'bookmark'
KIND_GUIDANCE = 'guidance'
KIND_GONE = 'gone_target'
VALID_KINDS = ('conversation', 'practice')

STALE_MESSAGE = '原会话已删除，无法回看正文；书签可手动清除，或从回收站恢复原会话后再定位。'
MISMATCH_MESSAGE = '书签记录的原会话与轮次不匹配，无法定位正文；书签可手动清除。'
UNAVAILABLE_MESSAGE = '暂时无法读取原内容，书签仍保留；请稍后重试。'
PRACTICE_STALE_MESSAGE = '原练习已删除，无法回看内容；书签可手动清除。'
DEDUPE_NOTE = '今日计划续做与复测重做仍由今日学习单独续做，不在此列表中。'

GUIDANCE: dict[str, dict[str, dict[str, str]]] = {
    ROLE_STUDENT: {
        'chat.selection': {
            'title': '选中文字可以追问或摘录',
            'body': '收到回答后，用鼠标选中其中有用的句子，就能直接追问或加入整理本。',
        },
        'bookmark.intro': {
            'title': '把重要的位置记为书签',
            'body': '在回答或练习的更多菜单里点「标记书签」，以后可从欢迎区直接回到这里；它与今日计划续做分开保存。',
        },
    },
    ROLE_TEACHER: {
        'bookmark.intro': {
            'title': '把重要的成果记为书签',
            'body': '在备课结果里点「标记书签」，以后可从欢迎区直接回到这一轮结果。',
        },
        'teaching.adopt': {
            'title': '可标记采用的教案版本',
            'body': '第一次生成教案后，可在结果里把满意的一版标记为「采用」；继续生成新版本不会覆盖已采用的版本。',
        },
    },
}


def _now() -> str:
    return iso(utcnow())


def _opt(value: Any, limit: int) -> str:
    if value is None:
        return ''
    return safe_text(value, max_length=limit).strip()


def _role(store) -> str:
    return str(getattr(store, 'role', ROLE_STUDENT))


def _studio_index(studio) -> dict[str, dict[str, Any]]:
    """只读遍历当前账户未删除会话（全部页），返回 id → 摘要。"""
    index: dict[str, dict[str, Any]] = {}
    if studio is None:
        return index
    page = 1
    try:
        while page <= 200:
            data = studio.list_sessions(page, 100)
            items = data.get('items') if isinstance(data, dict) else None
            if not isinstance(items, list):
                break
            for item in items:
                if isinstance(item, dict) and item.get('id'):
                    index[str(item['id'])] = item
            if not data.get('hasMore'):
                break
            page += 1
    except Round2Error:
        raise
    except Exception:
        # A temporarily unreadable catalog must not look like every conversation
        # was deleted (which would hide content and offer an irrelevant restore).
        raise Round2Unavailable('暂时无法读取原会话列表，书签仍保留；请稍后重试。') from None
    return index


def _gone_targets(store) -> set[tuple[str, str]]:
    result: set[tuple[str, str]] = set()
    for doc in store.list(KIND_GONE):
        if isinstance(doc, dict):
            result.add((str(doc.get('targetKind') or ''), str(doc.get('targetId') or '')))
    return result


def _position_label(doc: dict[str, Any]) -> str:
    stored = str(doc.get('positionLabel') or '').strip()
    if stored:
        return stored
    kind = doc.get('targetKind')
    if kind == 'practice':
        no = int(doc.get('questionNo') or 0)
        return f'练习第 {no} 题' if no else '整份练习'
    ordinal = int(doc.get('turnOrdinal') or 0)
    return f'第 {ordinal} 轮' if ordinal else '对话末尾'


def _missing_turn_error(exc: Exception) -> bool:
    """只把明确的“不存在”视为失效；临时读取异常不能伪装成已删除。"""
    return isinstance(exc, KeyError) or type(exc).__name__ in ('StudioNotFound', 'Round2NotFound')


def _turn_session_id(result: Any) -> str:
    """兼容真实 Studio 的 {'turn': view} 与测试假实现的直接 view。"""
    turn = result.get('turn') if isinstance(result, dict) and isinstance(result.get('turn'), dict) else result
    if not isinstance(turn, dict):
        return ''
    return str(turn.get('sessionId') or turn.get('session_id') or '')


def _bookmark_view(doc: dict[str, Any], sessions: dict[str, dict[str, Any]], studio, gone: set[tuple[str, str]]) -> dict[str, Any]:
    kind = str(doc.get('targetKind') or '')
    target_id = str(doc.get('targetId') or '')
    base: dict[str, Any] = {
        'id': doc.get('id', ''),
        'targetKind': kind,
        'targetId': target_id,
        'turnId': doc.get('turnId') or '',
        'questionNo': int(doc.get('questionNo') or 0),
        'positionLabel': _position_label(doc),
        'createdAt': doc.get('createdAt') or '',
        'updatedAt': doc.get('updatedAt') or '',
        'bookmarked': True,
    }
    if kind == 'conversation':
        alive = True
        mismatch = False
        unavailable = False
        if studio is None:
            # No verifier means we cannot prove the location is still active. Keep the
            # bookmark, but fail closed: never show a possibly wrong target as valid.
            unavailable = True
        elif target_id not in sessions:
            alive = False
        elif doc.get('turnId'):
            try:
                turn_session = _turn_session_id(studio.get_turn(doc['turnId']))
                if not turn_session:
                    # A successful response without ownership information is not proof.
                    unavailable = True
                else:
                    mismatch = turn_session != target_id
                    alive = not mismatch
            except Exception as exc:
                if _missing_turn_error(exc):
                    alive = False
                else:
                    # 读取暂时失败：保留书签和已保存的展示信息，不误报删除，也不泄露额外正文。
                    unavailable = True
        if unavailable:
            base.update({
                'state': 'unverified',
                'title': doc.get('title') or '',
                'subject': doc.get('subject') or '',
                'topic': doc.get('topic') or '',
                'note': doc.get('note') or '',
                'message': UNAVAILABLE_MESSAGE,
                'canRetry': True,
            })
            return base
        if mismatch:
            base.update({'state': 'stale', 'message': MISMATCH_MESSAGE, 'canRestoreFromTrash': False})
            return base
        if not alive:
            base.update({'state': 'stale', 'message': STALE_MESSAGE, 'canRestoreFromTrash': True})
            return base
        session = sessions.get(target_id) or {}
        base.update({
            'state': 'active',
            'title': doc.get('title') or session.get('title') or '新会话',
            'subject': doc.get('subject') or session.get('subject') or '',
            'topic': doc.get('topic') or session.get('topic') or '',
            'preview': doc.get('preview') or '',
            'note': doc.get('note') or '',
            'alsoRecent': True,
            'updatedAt': doc.get('updatedAt') or session.get('updatedAt') or '',
        })
        return base
    if (kind, target_id) in gone or doc.get('gone'):
        base.update({'state': 'stale', 'message': PRACTICE_STALE_MESSAGE, 'canRestoreFromTrash': False})
        return base
    base.update({
        'state': 'active',
        'title': doc.get('title') or '练习',
        'subject': doc.get('subject') or '',
        'topic': doc.get('topic') or '',
        'preview': doc.get('preview') or '',
        'note': doc.get('note') or '',
    })
    return base


def list_bookmarks(store, studio) -> dict[str, Any]:
    sessions = _studio_index(studio)
    gone = _gone_targets(store)
    docs = [d for d in store.list(KIND_BOOKMARK) if isinstance(d, dict)]
    docs.sort(key=lambda d: (str(d.get('updatedAt') or ''), str(d.get('id') or '')), reverse=True)
    items = [_bookmark_view(d, sessions, studio, gone) for d in docs]
    return {'role': _role(store), 'items': items, 'total': len(items)}


def add_bookmark(store, studio, body: Any) -> dict[str, Any]:
    body = require_dict(body)
    target_kind = require_choice(body.get('targetKind'), VALID_KINDS)
    target_id = require_id(body.get('targetId'), name='targetId')
    turn_id = ''
    if body.get('turnId'):
        turn_id = require_id(body.get('turnId'), name='turnId')
    question_no = 0
    if body.get('questionNo') is not None:
        try:
            question_no = int(body.get('questionNo'))
        except (TypeError, ValueError):
            raise Round2Invalid('题目序号不正确。') from None
        if question_no < 0 or question_no > 1000:
            raise Round2Invalid('题目序号不正确。')
    title = require_text(body.get('title'), name='title', max_length=200).strip()
    if not title:
        raise Round2Invalid('书签标题不能为空。')
    subject = _opt(body.get('subject'), 60)
    topic = _opt(body.get('topic'), 120)
    preview = _opt(body.get('preview'), 120)
    note = _opt(body.get('note'), 300)
    position_label = _opt(body.get('positionLabel'), 80)
    try:
        turn_ordinal = int(body.get('turnOrdinal') or 0)
    except (TypeError, ValueError):
        turn_ordinal = 0

    if target_kind == 'conversation':
        if studio is None:
            raise Round2Unavailable('暂时无法核对原会话，书签未保存；请稍后重试。')
        sessions = _studio_index(studio)
        if target_id not in sessions:
            raise Round2NotFound('原会话不存在或已删除，无法添加书签。')
        if turn_id:
            try:
                turn_session = _turn_session_id(studio.get_turn(turn_id))
            except Exception as exc:
                if _missing_turn_error(exc):
                    raise Round2NotFound('原会话轮次不存在或已删除，无法添加书签。') from None
                raise Round2Unavailable('暂时无法核对原会话轮次，书签未保存；请稍后重试。') from None
            if not turn_session:
                raise Round2Unavailable('暂时无法核对原会话轮次，书签未保存；请稍后重试。')
            if turn_session != target_id:
                raise Round2NotFound('所选轮次不属于原会话，无法添加书签。')

    existing = None
    for doc in store.list(KIND_BOOKMARK):
        if not isinstance(doc, dict):
            continue
        if (doc.get('targetKind') == target_kind and doc.get('targetId') == target_id
                and (doc.get('turnId') or '') == turn_id and int(doc.get('questionNo') or 0) == question_no):
            existing = doc
            break
    stamp = _now()
    if existing is not None:
        changed = False
        if note and existing.get('note') != note:
            existing['note'] = note
            changed = True
        if changed:
            existing['updatedAt'] = stamp
            with store.transaction():
                store.put(KIND_BOOKMARK, existing['id'], existing)
        sessions = _studio_index(studio)
        return {'item': _bookmark_view(existing, sessions, studio, _gone_targets(store)), 'deduped': True}

    doc = {
        'id': new_id('bm'),
        'targetKind': target_kind,
        'targetId': target_id,
        'turnId': turn_id,
        'questionNo': question_no,
        'turnOrdinal': turn_ordinal,
        'title': title,
        'subject': subject,
        'topic': topic,
        'preview': preview,
        'note': note,
        'positionLabel': position_label,
        'createdAt': stamp,
        'updatedAt': stamp,
    }
    with store.transaction():
        store.put(KIND_BOOKMARK, doc['id'], doc)
    sessions = _studio_index(studio)
    return {'item': _bookmark_view(doc, sessions, studio, _gone_targets(store)), 'deduped': False}


def _require_bookmark(store, bookmark_id: str) -> dict[str, Any]:
    doc = store.get(KIND_BOOKMARK, bookmark_id)
    if not isinstance(doc, dict):
        raise Round2NotFound('未找到这个书签，可能已被清除。')
    return doc


def update_bookmark(store, studio, bookmark_id: str, body: Any) -> dict[str, Any]:
    body = require_dict(body)
    doc = _require_bookmark(store, require_id(bookmark_id, name='bookmarkId'))
    changed = False
    if 'note' in body:
        doc['note'] = _opt(body.get('note'), 300)
        changed = True
    if 'subject' in body:
        doc['subject'] = _opt(body.get('subject'), 60)
        changed = True
    if 'topic' in body:
        doc['topic'] = _opt(body.get('topic'), 120)
        changed = True
    if changed:
        doc['updatedAt'] = _now()
        with store.transaction():
            store.put(KIND_BOOKMARK, doc['id'], doc)
    sessions = _studio_index(studio)
    return {'item': _bookmark_view(doc, sessions, studio, _gone_targets(store))}


def delete_bookmark(store, bookmark_id: str) -> dict[str, Any]:
    doc = _require_bookmark(store, require_id(bookmark_id, name='bookmarkId'))
    with store.transaction():
        store.delete(KIND_BOOKMARK, doc['id'])
    return {'deleted': True, 'id': doc['id']}


def overview(store, studio, *, limit: int = 8) -> dict[str, Any]:
    """欢迎区：永久书签 + 最近会话，同一位置只出现一次。"""
    try:
        limit = max(1, min(30, int(limit)))
    except (TypeError, ValueError):
        limit = 8
    sessions = _studio_index(studio)
    gone = _gone_targets(store)
    docs = [d for d in store.list(KIND_BOOKMARK) if isinstance(d, dict)]
    docs.sort(key=lambda d: (str(d.get('updatedAt') or ''), str(d.get('id') or '')), reverse=True)

    entries: list[dict[str, Any]] = []
    seen_recent: set[str] = set()
    bookmarked_sessions: set[str] = set()
    for doc in docs:
        view = _bookmark_view(doc, sessions, studio, gone)
        entries.append(view)
        if view['state'] == 'active' and view['targetKind'] == 'conversation':
            bookmarked_sessions.add(view['targetId'])
            seen_recent.add(view['targetId'])

    recent: list[dict[str, Any]] = []
    for sid, session in sorted(sessions.items(), key=lambda kv: (str(kv[1].get('updatedAt') or ''), kv[0]), reverse=True):
        if sid in seen_recent:
            continue
        recent.append({
            'id': f'recent:{sid}',
            'state': 'active',
            'targetKind': 'conversation',
            'targetId': sid,
            'turnId': '',
            'questionNo': 0,
            'positionLabel': '最近会话',
            'title': session.get('title') or '新会话',
            'subject': session.get('subject') or '',
            'topic': session.get('topic') or '',
            'preview': '',
            'note': '',
            'createdAt': session.get('createdAt') or '',
            'updatedAt': session.get('updatedAt') or '',
            'bookmarked': False,
            'alsoRecent': False,
            'recent': True,
        })
    recent.sort(key=lambda e: (str(e.get('updatedAt') or ''), str(e.get('targetId') or '')), reverse=True)

    merged = entries + recent
    # 活跃项按更新时间倒序在前；失效书签排最后。
    active = sorted([e for e in merged if e.get('state') == 'active'], key=lambda e: (str(e.get('updatedAt') or ''), str(e.get('id') or '')), reverse=True)
    stale = [e for e in merged if e.get('state') != 'active']
    ordered = active + stale
    return {
        'role': _role(store),
        'items': ordered[:limit],
        'total': len(ordered),
        'limit': limit,
        'note': DEDUPE_NOTE,
        'counts': {'bookmarks': len(entries), 'recent': len(recent)},
    }


def guidance(store) -> dict[str, Any]:
    role = _role(store)
    hints = GUIDANCE.get(role, {})
    out: list[dict[str, Any]] = []
    for key, meta in hints.items():
        doc = store.get(KIND_GUIDANCE, key)
        dismissed = isinstance(doc, dict)
        out.append({
            'key': key,
            'title': meta['title'],
            'body': meta['body'],
            'dismissed': dismissed,
            'dismissedAt': (doc or {}).get('dismissedAt', '') if dismissed else '',
        })
    pending = [h for h in out if not h['dismissed']]
    return {'role': role, 'hints': out, 'pending': pending, 'pendingKeys': [h['key'] for h in pending]}


def dismiss_guidance(store, key: str) -> dict[str, Any]:
    key = require_id(key, name='key')
    if key not in GUIDANCE.get(_role(store), {}):
        raise Round2Invalid('未找到这个引导提示。')
    existing = store.get(KIND_GUIDANCE, key)
    if isinstance(existing, dict):
        return {'key': key, 'dismissed': True, 'alreadyDismissed': True, 'dismissedAt': existing.get('dismissedAt', '')}
    stamp = _now()
    with store.transaction():
        store.put(KIND_GUIDANCE, key, {'key': key, 'dismissedAt': stamp})
    return {'key': key, 'dismissed': True, 'alreadyDismissed': False, 'dismissedAt': stamp}


def mark_target_deleted(store, body: Any) -> dict[str, Any]:
    """本地删除练习记录等桌面维护的目标后调用：书签立即失效，不保留正文。"""
    body = require_dict(body)
    target_kind = require_choice(body.get('targetKind'), VALID_KINDS)
    target_id = require_id(body.get('targetId'), name='targetId')
    key = f'{target_kind}:{target_id}'
    with store.transaction():
        store.put(KIND_GONE, key, {'targetKind': target_kind, 'targetId': target_id, 'markedAt': _now()})
    cleared = 0
    docs = [d for d in store.list(KIND_BOOKMARK) if isinstance(d, dict)]
    for doc in docs:
        if doc.get('targetKind') == target_kind and doc.get('targetId') == target_id:
            doc['gone'] = True
            doc['updatedAt'] = _now()
            with store.transaction():
                store.put(KIND_BOOKMARK, doc['id'], doc)
            cleared += 1
    return {'marked': True, 'targetKind': target_kind, 'targetId': target_id, 'staleBookmarks': cleared}


def mark_target_restored(store, body: Any) -> dict[str, Any]:
    body = require_dict(body)
    target_kind = require_choice(body.get('targetKind'), VALID_KINDS)
    target_id = require_id(body.get('targetId'), name='targetId')
    key = f'{target_kind}:{target_id}'
    with store.transaction():
        store.delete(KIND_GONE, key)
    docs = [d for d in store.list(KIND_BOOKMARK) if isinstance(d, dict)]
    for doc in docs:
        if doc.get('targetKind') == target_kind and doc.get('targetId') == target_id and doc.get('gone'):
            doc.pop('gone', None)
            doc['updatedAt'] = _now()
            with store.transaction():
                store.put(KIND_BOOKMARK, doc['id'], doc)
    return {'restored': True, 'targetKind': target_kind, 'targetId': target_id}


def add_routes(api, scope, call, *, studio_scope=None) -> None:
    router = APIRouter(prefix='/round2/bookmarks', tags=['round2-bookmarks'])

    def _studio(request):
        if studio_scope is None:
            return None
        try:
            return studio_scope(request)
        except Round2Error:
            raise
        except Exception:
            raise Round2Unavailable('暂时无法读取原会话数据，书签仍保留；请稍后重试。') from None

    @router.get('')
    async def bookmarks_list(request: Request):
        store = scope(request)
        return await call(list_bookmarks, store, _studio(request))

    @router.post('')
    async def bookmarks_add(request: Request):
        store = scope(request)
        body = await read_json(request)
        return await call(add_bookmark, store, _studio(request), body)

    @router.get('/overview')
    async def bookmarks_overview(request: Request, limit: int = 8):
        store = scope(request)
        return await call(overview, store, _studio(request), limit=limit)

    @router.get('/guidance')
    async def bookmarks_guidance(request: Request):
        store = scope(request)
        return await call(guidance, store)

    @router.post('/guidance/{key}/dismiss')
    async def bookmarks_guidance_dismiss(request: Request, key: str):
        store = scope(request)
        return await call(dismiss_guidance, store, key)

    @router.post('/targets/delete')
    async def bookmarks_target_delete(request: Request):
        store = scope(request)
        body = await read_json(request)
        return await call(mark_target_deleted, store, body)

    @router.post('/targets/restore')
    async def bookmarks_target_restore(request: Request):
        store = scope(request)
        body = await read_json(request)
        return await call(mark_target_restored, store, body)

    @router.patch('/{bookmark_id}')
    async def bookmarks_update(request: Request, bookmark_id: str):
        store = scope(request)
        body = await read_json(request)
        return await call(update_bookmark, store, _studio(request), bookmark_id, body)

    @router.delete('/{bookmark_id}')
    async def bookmarks_delete(request: Request, bookmark_id: str):
        store = scope(request)
        return await call(delete_bookmark, store, bookmark_id)

    api.include_router(router)
