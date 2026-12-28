"""1B 本地加密回收站。

行为（Plan 1B / Product 回收站）：
- 移入：第二轮自有文档连同快照整体加密保存到回收站（默认保留 30 天，``expiresAt`` 绝对时间，关机跨期仍生效），
  来源位置移除；同源派生副本（检索索引、推荐缓存、版本快照、任务结果等）立即对检索/推荐/上下文不可见。
- 旧库（Studio 会话 / 整理本）：**软删除**。第二轮先提交回收站密文快照与隐藏标记，随后在旧库事务里只写一张
  ``studio_trash`` 标记表（内容、轮次、图片资源、标签、引用全部原样留在原表）；任一步失败都会补偿，无法完整保存
  或无法完整列举时直接拒绝移入且不删除任何旧内容。恢复=撤销软删除标记，回到原会话/整理本、保留稳定 ID、图片与引用，
  可以继续编辑，不生成只读的 ``restored_item`` 副本。
- 恢复：仅当原位置没有新内容时放回；原位置已有新资料时拒绝覆盖（409），回收站副本保留。
  恢复不触发计分/奖励/任务事件，旧内部副本不随恢复复活（按需重建索引即可）。
- 到期清理：列表/操作时顺带清理已到期项；清理在单个事务内完成，失败整体回滚、条目保留并可重试。
- 彻底删除：删除回收站密文、旧库原记录（通过旧库软删除标记定位后再物理删除）、旧库兼容副本、全部已登记/可扫描
  内部副本与索引；留下不可逆的「已彻底删除」标记（仅哈希，无正文），因此残留副本无法让内容复活；
  独立记忆、摘录、归档记录不属于内部副本，不随来源删除。
"""
from __future__ import annotations

import hashlib
from datetime import datetime, timedelta
from typing import Any, Callable

from fastapi import APIRouter, Request

from .contracts import (
    TRASH_RETENTION_DAYS,
    Round2Conflict,
    Round2Error,
    Round2Forbidden,
    Round2Gone,
    Round2Invalid,
    Round2NotFound,
    Round2Unavailable,
    iso,
    new_id,
    parse_iso,
    require_dict,
    require_int,
    require_text,
    utcnow,
)
from .http import read_json
from ..studio_core import StudioConflict, StudioError, StudioNotFound

KIND_ITEM = 'trash_item'
KIND_MARK = 'trash_mark'
KIND_COPY = 'trash_copy'
KIND_PURGED = 'trash_purged'
KIND_AUDIT = 'trash_audit'
KIND_RESTORED = 'restored_item'  # 旧版本遗留集合；新逻辑不再写入只读恢复副本
KIND_SETTINGS = 'trash_settings'

# 需要随来源永久清除的“内部副本”类型；记忆/摘录/归档等独立记录不在其中。
INTERNAL_COPY_KINDS = ('search_index', 'rec_cache', 'outcome_revision', 'task_result',
                       'context_cache', 'draft_copy', 'version_snapshot')
MAX_RETENTION_DAYS = 365
MAX_PAYLOAD_BYTES = 40 * 1024 * 1024
LEGACY_KINDS = ('session', 'notebook')
# 旧会话轮次抓取每页条数（StudioStore 分页上限 100）。测试可调小以覆盖多页/超 50 页场景。
LEGACY_PAGE_SIZE = 100

# 业务模块可注册额外清理钩子（签名 fn(store, source_kind, source_id) -> None）。
_PURGE_HOOKS: dict[str, list[Callable[..., None]]] = {}
# 项目等复合对象没有单一“home”文档，由所属模块在同一回收站事务内按 id 重建。
# 钩子签名 fn(store, item, moment) -> dict；冲突必须在写任何文档之前抛出。
_RESTORE_HOOKS: dict[str, list[Callable[..., dict]]] = {}


def register_purge_hook(source_kind: str, fn: Callable[..., None]) -> None:
    hooks = _PURGE_HOOKS.setdefault(source_kind, [])
    if fn not in hooks:
        hooks.append(fn)


def register_restore_hook(source_kind: str, fn: Callable[..., dict]) -> None:
    hooks = _RESTORE_HOOKS.setdefault(source_kind, [])
    if fn not in hooks:
        hooks.append(fn)


def _hash(text: str) -> str:
    return hashlib.sha256(text.encode('utf-8')).hexdigest()[:32]


def _mark_id(kind: str, source_id: str) -> str:
    return 'tm_' + _hash(kind + '\x00' + source_id)


def _copy_id(source_kind: str, source_id: str, copy_kind: str, copy_id: str) -> str:
    return 'tc_' + _hash('\x00'.join((source_kind, source_id, copy_kind, copy_id)))


def _source_ref(doc: dict | None) -> tuple[str, str] | None:
    if not isinstance(doc, dict):
        return None
    ref = doc.get('sourceRef')
    if isinstance(ref, dict) and isinstance(ref.get('kind'), str) and isinstance(ref.get('id'), str):
        return ref['kind'], ref['id']
    return None


def remember_copy(store, source_kind: str, source_id: str, copy_kind: str, copy_id: str) -> str:
    """登记一份内部副本，使其随来源隐藏、恢复、彻底删除；独立资料不要登记。"""
    cid = _copy_id(source_kind, source_id, copy_kind, copy_id)
    store.put(KIND_COPY, cid, {
        'kind': KIND_COPY, 'id': cid, 'sourceKind': source_kind, 'sourceId': source_id,
        'copyKind': copy_kind, 'copyId': copy_id,
    })
    return cid


def _copies_of(store, source_kind: str, source_id: str) -> list[dict]:
    out = []
    for doc in store.list(KIND_COPY):
        if doc.get('sourceKind') == source_kind and doc.get('sourceId') == source_id:
            out.append(doc)
    for copy_kind in INTERNAL_COPY_KINDS:
        for doc in store.list(copy_kind):
            ref = _source_ref(doc)
            if ref == (source_kind, source_id) and doc.get('id'):
                out.append({'copyKind': copy_kind, 'copyId': doc['id'], 'scanned': True})
    return out


def is_hidden(store, kind: str, doc_id: str, doc: dict | None = None) -> bool:
    """该记录是否因回收站/彻底删除而不可用于列表、检索、推荐或模型上下文。"""
    if store.exists(KIND_MARK, _mark_id(kind, doc_id)):
        return True
    if store.exists(KIND_PURGED, _mark_id(kind, doc_id)):
        return True
    ref = _source_ref(doc)
    if ref is not None and store.exists(KIND_MARK, _mark_id(ref[0], ref[1])):
        return True
    if ref is not None and store.exists(KIND_PURGED, _mark_id(ref[0], ref[1])):
        return True
    return False


def is_legacy_hidden(store, doc: dict) -> bool:
    """兼容旧库副本是否因原会话/整理本在回收站或已彻底删除而不可见。

    会话/轮次随 ``session`` 标记隐藏；整理本随 ``notebook`` 标记隐藏。恢复撤销标记后副本
    按原批次重新可用；彻底删除后副本被物理清除，不会从内部快照复活已删正文。
    """
    if not isinstance(doc, dict):
        return False
    lk = doc.get('legacyKind')
    lid = doc.get('legacyId')
    data = doc.get('data') if isinstance(doc.get('data'), dict) else {}
    keys: list[tuple[str, str]] = []
    if lk == 'session' and isinstance(lid, str):
        keys.append(('session', lid))
    elif lk == 'turn':
        sid = data.get('sessionId')
        if isinstance(sid, str) and sid:
            keys.append(('session', sid))
        if isinstance(lid, str):
            keys.append(('turn', lid))
    elif lk in ('notebook', 'entry') and isinstance(lid, str):
        keys.append(('notebook', lid))
    for sk, si in keys:
        if store.exists(KIND_MARK, _mark_id(sk, si)) or store.exists(KIND_PURGED, _mark_id(sk, si)):
            return True
    return False


def filter_visible(store, kind: str, docs: list[dict]) -> list[dict]:
    """过滤掉已移入回收站、已彻底删除或源自这些记录的文档。"""
    out = []
    for doc in docs:
        doc_id = doc.get('id') if isinstance(doc, dict) else None
        if not isinstance(doc_id, str) or is_hidden(store, kind, doc_id, doc):
            continue
        out.append(doc)
    return out


def assert_visible(store, kind: str, doc_id: str, doc: dict | None = None) -> None:
    if is_hidden(store, kind, doc_id, doc):
        raise Round2NotFound()


def _clean_title(value: Any, fallback: str = '未命名内容') -> str:
    text = require_text(value, max_length=200, allow_empty=True)
    return text or fallback


def _retention_days(value: Any) -> int:
    if value is None:
        return TRASH_RETENTION_DAYS
    days = require_int(value, minimum=1, maximum=MAX_RETENTION_DAYS)
    return days


def _audit(store, action: str, source_kind: str, source_id: str, at: datetime) -> None:
    aid = new_id('ta')
    # 审计只留不可逆哈希，不留标题/正文；move/restore 亦然，避免彻底删除后残留可读内容。
    store.put(KIND_AUDIT, aid, {'kind': KIND_AUDIT, 'id': aid, 'action': action,
                                'sourceKind': source_kind, 'sourceHash': _hash(source_kind + '\x00' + source_id),
                                'at': iso(at)})


def _now(now: datetime | None) -> datetime:
    return now or utcnow()


def _settings(store) -> dict:
    doc = store.get(KIND_SETTINGS, 'default') or {}
    return {'retentionDays': int(doc.get('retentionDays') or TRASH_RETENTION_DAYS),
            'expiringSoonDays': int(doc.get('expiringSoonDays') or 3)}


def set_retention(store, days: Any) -> dict:
    days = require_int(days, minimum=1, maximum=MAX_RETENTION_DAYS)
    store.put(KIND_SETTINGS, 'default', {'kind': KIND_SETTINGS, 'id': 'default', 'retentionDays': days})
    return _settings(store)


def _public_item(store, doc: dict, now: datetime, soon_days: int) -> dict:
    expires = parse_iso(doc.get('expiresAt'))
    remaining = None
    if expires is not None:
        remaining = max(0.0, (expires - now).total_seconds() / 86400.0)
    payload = doc.get('payload')
    client = doc.get('clientPayload')
    size = (len(str(payload)) if payload is not None else 0) + (len(str(client)) if client is not None else 0)
    public = {
        'id': doc['id'], 'sourceKind': doc.get('sourceKind'), 'sourceId': doc.get('sourceId'),
        'title': doc.get('title'), 'movedAt': doc.get('movedAt'), 'expiresAt': doc.get('expiresAt'),
        'retentionDays': doc.get('retentionDays'), 'daysRemaining': None if remaining is None else round(remaining, 2),
        'expiringSoon': remaining is not None and remaining <= soon_days,
        'restoreKind': doc.get('restoreKind') or doc.get('sourceKind'),
        'legacy': bool(doc.get('legacy')), 'approxBytes': size, 'state': 'active',
        'independentItemsUntouched': True,
    }
    if isinstance(client, dict):
        # 只暴露列表所需的定位信息；完整客户端快照只在 get_item 中向本人返回。
        public['hasClientPayload'] = True
        public['clientKind'] = client.get('kind') if isinstance(client.get('kind'), str) else ''
        if client.get('kind') == 'desktop-project-v1':
            public['desktopFile'] = client.get('file') if isinstance(client.get('file'), str) else ''
            project = client.get('project')
            public['desktopProjectId'] = (project.get('Id') or project.get('id')) if isinstance(project, dict) else ''
    return public


def move_to_trash(store, *, source_kind: Any, source_id: Any, title: Any = '', payload: Any = None,
                  copies: Any = None, restore_kind: str | None = None, legacy: bool = False,
                  retention_days: Any = None, now: datetime | None = None, restored_payload: Any = None,
                  detail: Any = None, client_payload: Any = None, home_kind: str | None = None) -> dict:
    """把一份第二轮自有文档整体移入回收站（先写回收站副本，再移除来源，同一事务）。"""
    source_kind = require_text(source_kind, max_length=60)
    source_id = require_text(source_id, max_length=96)
    moment = _now(now)
    settings = _settings(store)
    days = _retention_days(retention_days) if retention_days is not None else settings['retentionDays']
    home_kind = home_kind or source_kind
    with store.transaction():
        _cleanup_expired_locked(store, moment)
        existing = store.get(KIND_MARK, _mark_id(source_kind, source_id))
        if existing is not None:
            item = store.get(KIND_ITEM, existing.get('trashId'))
            if item is not None:
                return {'item': _public_item(store, item, moment, settings['expiringSoonDays']),
                        'alreadyTrashed': True}
        home = store.get(home_kind, source_id)
        if payload is None:
            if home is None:
                raise Round2NotFound('未找到要移入回收站的内容。')
            payload = home
        else:
            payload = require_dict(payload)
        title_text = _clean_title(title if title not in (None, '') else
                                  (payload.get('title') if isinstance(payload, dict) else '') or '')
        trash_id = new_id('tr')
        expires = moment + timedelta(days=days)
        item = {
            'kind': KIND_ITEM, 'id': trash_id, 'sourceKind': source_kind, 'sourceId': source_id,
            'restoreKind': restore_kind or source_kind, 'title': title_text,
            'payload': payload, 'restoredPayload': restored_payload, 'detail': detail,
            'legacy': bool(legacy), 'movedAt': iso(moment), 'expiresAt': iso(expires),
            'retentionDays': days,
        }
        if client_payload is not None:
            item['clientPayload'] = client_payload
        store.put(KIND_ITEM, trash_id, item)
        store.put(KIND_MARK, _mark_id(source_kind, source_id), {
            'kind': KIND_MARK, 'id': _mark_id(source_kind, source_id), 'sourceKind': source_kind,
            'sourceId': source_id, 'trashId': trash_id, 'at': iso(moment),
        })
        for copy in copies or []:
            if isinstance(copy, dict) and isinstance(copy.get('kind'), str) and isinstance(copy.get('id'), str):
                remember_copy(store, source_kind, source_id, copy['kind'], copy['id'])
        if home is not None and not legacy:
            store.delete(home_kind, source_id)
        _audit(store, 'move', source_kind, source_id, moment)
    return {'item': _public_item(store, item, moment, settings['expiringSoonDays']), 'alreadyTrashed': False}


def list_trash(store, *, now: datetime | None = None, cleanup: bool = True, studio=None) -> dict:
    moment = _now(now)
    removed = cleanup_expired(store, now=moment, studio=studio) if cleanup else []
    settings = _settings(store)
    items = []
    for doc in store.list(KIND_ITEM):
        expires = parse_iso(doc.get('expiresAt'))
        if expires is not None and expires <= moment:
            continue
        items.append(_public_item(store, doc, moment, settings['expiringSoonDays']))
    items.sort(key=lambda item: item['movedAt'] or '', reverse=True)
    return {'items': items, 'total': len(items), 'expiredNow': removed,
            'settings': settings, 'retentionDays': settings['retentionDays'],
            'note': '回收站默认保留 30 天；到期自动彻底删除。已导出的副本不受影响。'}


def get_item(store, trash_id: Any, *, now: datetime | None = None, studio=None) -> dict:
    trash_id = require_text(trash_id, max_length=96)
    moment = _now(now)
    item = store.get(KIND_ITEM, trash_id)
    if item is None:
        raise Round2NotFound('未找到这个回收站条目，可能已恢复或已彻底删除。')
    expires = parse_iso(item.get('expiresAt'))
    if expires is not None and expires <= moment:
        with store.transaction():
            _purge_locked(store, item, moment, reason='expired', studio=studio)
        raise Round2Gone()
    out = {'item': _public_item(store, item, moment, _settings(store)['expiringSoonDays'])}
    if item.get('clientPayload') is not None:
        out['clientPayload'] = item['clientPayload']
    return out


def _studio_restore_kind(kind: str) -> str:
    return 'session' if kind == 'session' else 'notebook'


def _legacy_remove_copies(store, source_kind: str, source_id: str) -> None:
    for copy in _copies_of(store, source_kind, source_id):
        ck, ci = copy['copyKind'], copy['copyId']
        if ck not in ('memory', 'excerpt', 'archive'):
            if copy.get('scanned'):
                store.delete(ck, ci)
            else:
                store.delete(KIND_COPY, _copy_id(source_kind, source_id, ck, ci))
        else:
            store.delete(KIND_COPY, _copy_id(source_kind, source_id, ck, ci))


def restore(store, trash_id: Any, *, studio=None, now: datetime | None = None,
            force_new_id: bool = False) -> dict:
    """从回收站恢复；旧库记录撤销软删除回到原位（保留 ID/图片/引用，可继续编辑）。

    不覆盖原位置已有新内容，不触发计分/通知，不复活内部旧副本。
    """
    trash_id = require_text(trash_id, max_length=96)
    moment = _now(now)
    with store.transaction():
        item = store.get(KIND_ITEM, trash_id)
        if item is None:
            raise Round2NotFound('未找到这个回收站条目，可能已恢复或已彻底删除。')
        expires = parse_iso(item.get('expiresAt'))
        if expires is not None and expires <= moment:
            _purge_locked(store, item, moment, reason='expired', studio=studio)
            raise Round2Gone()
        source_kind = item['sourceKind']
        source_id = item['sourceId']
        hooks = _RESTORE_HOOKS.get(source_kind)
        if hooks:
            # 复合条目：钩子只负责校验冲突并重建业务文档；回收站条目、标记与审计在本事务
            # 内收尾，任何异常整体回滚，绝不会出现“条目已删、业务只恢复一半”。
            extra: dict = {}
            for hook in list(hooks):
                extra.update(hook(store, item, moment) or {})
            store.delete(KIND_ITEM, trash_id)
            store.delete(KIND_MARK, _mark_id(source_kind, source_id))
            store.delete(KIND_MARK, _mark_id(item.get('restoreKind') or source_kind, source_id))
            _audit(store, 'restore', source_kind, source_id, moment)
            result = {'restored': True, 'trashId': trash_id, 'sourceKind': source_kind,
                      'sourceId': source_id, 'restoreKind': item.get('restoreKind') or source_kind,
                      'restoredId': source_id, 'scored': False, 'notified': False, 'copiesRevived': 0}
            result.update(extra)
            return result
        if item.get('legacy'):
            if source_kind not in LEGACY_KINDS:
                raise Round2Invalid('回收站条目来源类型无效，无法恢复。')
            if studio is None:
                raise Round2Unavailable('旧库连接不可用，暂时无法恢复；回收站条目仍保留。')
            try:
                state = studio.legacy_state(source_kind, source_id)
                if state.get('trashed'):
                    if state.get('trashId') not in (None, trash_id):
                        raise Round2Conflict('回收站记录与原旧库内容不匹配，未恢复。')
                    if source_kind == 'session':
                        studio.restore_session(source_id, trash_id=trash_id)
                    else:
                        studio.restore_entry(source_id, trash_id=trash_id)
                elif not state.get('exists'):
                    raise Round2Gone('旧库原内容已不存在，无法恢复。')
                # 旧库内容仍在且未被软删除（例如上次恢复在跨库提交前中断）：直接完成回收站收尾。
            except StudioNotFound as exc:
                raise Round2Unavailable('旧库原内容无法恢复；回收站条目仍保留。') from exc
            except StudioConflict as exc:
                raise Round2Conflict(str(exc) or '回收站记录与原旧库内容不匹配，未恢复。') from exc
            except StudioError as exc:
                raise Round2Unavailable('旧库恢复失败，回收站条目仍保留，请稍后重试。') from exc
            _legacy_remove_copies(store, source_kind, source_id)
            store.delete(KIND_ITEM, trash_id)
            store.delete(KIND_MARK, _mark_id(source_kind, source_id))
            _audit(store, 'restore', source_kind, source_id, moment)
            return {'restored': True, 'trashId': trash_id, 'sourceKind': source_kind,
                    'sourceId': source_id, 'restoreKind': source_kind, 'restoredId': source_id,
                    'restoredTo': 'studio', 'editable': True, 'scored': False, 'notified': False,
                    'copiesRevived': 0}
        restore_kind = item.get('restoreKind') or source_kind
        target_id = source_id
        if store.exists(restore_kind, target_id):
            raise Round2Conflict('原位置已有新内容；未覆盖，回收站副本仍保留。')
        payload = item.get('payload')
        if not isinstance(payload, dict):
            raise Round2Invalid('回收站条目内容不完整，无法恢复。')
        restored = dict(payload)
        restored_id = target_id
        restored['updatedAt'] = iso(moment)
        store.put(restore_kind, restored_id, restored)
        store.delete(KIND_ITEM, trash_id)
        store.delete(KIND_MARK, _mark_id(source_kind, source_id))
        store.delete(KIND_MARK, _mark_id(restore_kind, source_id))
        _legacy_remove_copies(store, source_kind, source_id)
        _audit(store, 'restore', source_kind, source_id, moment)
    return {'restored': True, 'trashId': trash_id, 'sourceKind': source_kind,
            'sourceId': source_id, 'restoreKind': restore_kind, 'restoredId': restored_id,
            'scored': False, 'notified': False, 'copiesRevived': 0}


def _purge_locked(store, item: dict, moment: datetime, *, reason: str, studio=None,
                  defer_legacy_studio: bool = False) -> dict:
    """在已开启的事务中彻底删除；任何一步失败整体回滚，条目保留以便重试。

    defer_legacy_studio 仅供到期批清理使用：旧库物理删除推迟到 round2 侧全部准备完成之后，
    由 ``cleanup_expired`` 在旧库同一事务内批量执行；任一步异常时两边一起回滚。
    """
    trash_id = item['id']
    source_kind = item['sourceKind']
    source_id = item['sourceId']
    removed_legacy_copies = 0
    legacy_op = None
    if item.get('legacy'):
        if source_kind not in LEGACY_KINDS:
            raise Round2Invalid('回收站条目来源类型无效，无法彻底删除。')
        if studio is None:
            raise Round2Unavailable('旧库连接不可用，暂时无法彻底删除；回收站条目仍保留。')
        try:
            state = studio.legacy_state(source_kind, source_id)
            if state.get('trashed'):
                if state.get('trashId') not in (None, trash_id):
                    raise Round2Conflict('回收站记录与原旧库内容不匹配，未彻底删除。')
                legacy_op = {'kind': source_kind, 'id': source_id, 'trashId': trash_id}
                if not defer_legacy_studio:
                    if source_kind == 'session':
                        studio.purge_session(source_id, trash_id=trash_id)
                    else:
                        studio.purge_entry(source_id, trash_id=trash_id)
            elif state.get('exists'):
                # 旧库记录仍在使用（不在回收站中）：拒绝跨库直接物理删除，避免误删在用资料。
                raise Round2Conflict('旧库内容未处于回收站状态，拒绝彻底删除。')
            # 旧库记录已不存在且软删除标记已清（上次清理中断）：继续清理回收站与兼容副本即可。
        except StudioNotFound as exc:
            raise Round2Unavailable('旧库内容清理未完成，回收站条目仍保留，请稍后重试。') from exc
        except StudioConflict as exc:
            raise Round2Conflict(str(exc) or '旧库内容未处于回收站状态，拒绝彻底删除。') from exc
        except StudioError as exc:
            raise Round2Unavailable('旧库内容清理未完成，回收站条目仍保留，请稍后重试。') from exc
        from .compat import purge_legacy_for_source

        removed_legacy_copies = purge_legacy_for_source(store, source_kind, source_id)
    copies = _copies_of(store, source_kind, source_id)
    removed_copies = 0
    for copy in copies:
        ck, ci = copy['copyKind'], copy['copyId']
        if ck in ('memory', 'excerpt', 'archive'):
            continue  # 独立资料绝不随来源彻底删除
        if store.delete(ck, ci):
            removed_copies += 1
        if not copy.get('scanned'):
            store.delete(KIND_COPY, _copy_id(source_kind, source_id, ck, ci))
    # 其它登记但未出现在扫描/登记列表里的副本记录也清理掉。
    for doc in store.list(KIND_COPY):
        if doc.get('sourceKind') == source_kind and doc.get('sourceId') == source_id:
            store.delete(KIND_COPY, doc['id'])
    for hook in list(_PURGE_HOOKS.get(source_kind, ())):
        hook(store, source_kind, source_id)
    # 彻底删除：密文条目、隐藏标记全部移除；只写入不可逆哈希标记，确保残留副本不能复活内容。
    store.delete(KIND_ITEM, trash_id)
    store.delete(KIND_MARK, _mark_id(source_kind, source_id))
    store.delete(KIND_MARK, _mark_id(item.get('restoreKind') or source_kind, source_id))
    purged_id = _mark_id(source_kind, source_id)
    store.put(KIND_PURGED, purged_id, {'kind': KIND_PURGED, 'id': purged_id,
                                       'sourceHash': _hash(source_kind + '\x00' + source_id),
                                       'at': iso(moment), 'reason': reason})
    _audit(store, 'purge', source_kind, source_id, moment)
    return {'trashId': trash_id, 'purged': True, 'removedCopies': removed_copies,
            'removedLegacyCopies': removed_legacy_copies, 'reason': reason,
            'legacyOp': legacy_op}


def purge(store, trash_id: Any, *, now: datetime | None = None, studio=None) -> dict:
    """立即彻底删除；不可恢复。返回后内容不能通过旧库、兼容副本、内部副本、索引、版本快照复活。"""
    trash_id = require_text(trash_id, max_length=96)
    moment = _now(now)
    with store.transaction():
        item = store.get(KIND_ITEM, trash_id)
        if item is None:
            raise Round2NotFound('未找到这个回收站条目，可能已恢复或已彻底删除。')
        result = _purge_locked(store, item, moment, reason='manual', studio=studio)
    return result


def cleanup_expired(store, *, now: datetime | None = None, studio=None) -> list[dict]:
    """清理到期的回收站条目（两阶段批量；失败整体回滚，条目保留可重试）。

    旧库条目需要旧库连接；未提供时跳过（保留条目，不误删）。先在 round2 事务内完成
    校验/屏蔽兼容副本/清除索引等全部准备，再由旧库在自身事务内批量物理删除；
    旧库任一项失败都会整批回滚并触发 round2 事务回滚，不会出现"条目仍在、内容已删"。
    """
    moment = _now(now)
    cleaned: list[dict] = []
    pending_legacy_ops: list[dict] = []
    with store.transaction():
        for item in store.list(KIND_ITEM):
            expires = parse_iso(item.get('expiresAt'))
            if expires is None or expires > moment:
                continue
            if item.get('legacy') and studio is None:
                continue
            if item.get('legacy'):
                result = _purge_locked(store, item, moment, reason='expired', studio=studio,
                                       defer_legacy_studio=True)
                if result.get('legacyOp'):
                    pending_legacy_ops.append(result['legacyOp'])
            else:
                result = _purge_locked(store, item, moment, reason='expired')
            cleaned.append(result)
        if pending_legacy_ops:
            try:
                studio.purge_trash_batch(pending_legacy_ops)
            except StudioConflict as exc:
                raise Round2Conflict(str(exc) or '旧库内容未处于回收站状态，拒绝彻底删除。') from exc
            except (StudioNotFound, StudioError) as exc:
                raise Round2Unavailable('旧库内容清理未完成，回收站条目仍保留，请稍后重试。') from exc
    return cleaned


def _cleanup_expired_locked(store, moment: datetime, studio=None) -> None:
    with store.transaction():
        for item in store.list(KIND_ITEM):
            expires = parse_iso(item.get('expiresAt'))
            if expires is not None and expires <= moment:
                if item.get('legacy') and studio is None:
                    continue
                _purge_locked(store, item, moment, reason='expired', studio=studio)


def list_restored(store) -> dict:
    # 旧版本写入的只读 restored_item 仅作历史回显；恢复不再产生这类副本。
    items = store.list(KIND_RESTORED)
    return {'items': items, 'total': len(items), 'deprecated': True}


def trash_stats(store, *, now: datetime | None = None) -> dict:
    moment = _now(now)
    items = store.list(KIND_ITEM)
    return {'total': len(items), 'restored': store.count(KIND_RESTORED),
            'purged': store.count(KIND_PURGED), 'now': iso(moment),
            'retentionDays': _settings(store)['retentionDays']}


# ---------------------------------------------------------------------------
# 旧 Studio 会话 / 整理本：软删除 + 两阶段跨库保护。
# 绝不把旧内容截断后仍删除：只有完整抓取（含全部轮次）才继续；否则拒绝且旧库一字节不改。
# ---------------------------------------------------------------------------
def _capture_session(studio, source_id: str) -> tuple[dict, list[dict]]:
    payload = studio.get_session(source_id)
    session = payload.get('session') or {}
    turns = payload.get('turns') or []
    turn_total = payload.get('turnTotal')
    if not isinstance(turn_total, int) or isinstance(turn_total, bool) or turn_total < 0:
        raise Round2Unavailable('旧会话记录缺少完整轮次数，已拒绝移入回收站，原内容未删除。')
    page = 1
    collected: list[list[dict]] = []
    seen: set[str] = set()
    size = LEGACY_PAGE_SIZE
    if not isinstance(size, int) or isinstance(size, bool) or size < 1 or size > 100:
        raise Round2Unavailable('旧会话轮次分页配置异常，已拒绝移入回收站，原内容未删除。')
    max_pages = (turn_total + size - 1) // size
    if turn_total == 0:
        return payload, []
    if max_pages <= 0:
        raise Round2Unavailable('旧会话轮次分页异常，已拒绝移入回收站，原内容未删除。')
    while page <= max_pages:
        chunk = studio.session_turns(source_id, page=page, page_size=size)
        if not isinstance(chunk, dict):
            raise Round2Unavailable('旧会话轮次分页异常，已拒绝移入回收站，原内容未删除。')
        items = chunk.get('items')
        reported = chunk.get('total')
        if not isinstance(items, list) or reported != turn_total:
            raise Round2Unavailable('旧会话轮次分页数量不一致，已拒绝移入回收站，原内容未删除。')
        for turn in items:
            if not isinstance(turn, dict) or not isinstance(turn.get('id'), str):
                raise Round2Unavailable('旧会话轮次记录不完整，已拒绝移入回收站，原内容未删除。')
            if turn['id'] in seen:
                raise Round2Unavailable('旧会话轮次记录重复，已拒绝移入回收站，原内容未删除。')
            seen.add(turn['id'])
        collected.append(items)
        more = chunk.get('hasMore')
        if page < max_pages and more is not True:
            raise Round2Unavailable('旧会话轮次列表提前结束，已拒绝移入回收站，原内容未删除。')
        if page == max_pages and more is True:
            raise Round2Unavailable('旧会话轮次列表超出声称的总数，已拒绝移入回收站，原内容未删除。')
        page += 1
    all_turns: list[dict] = []
    for chunk in reversed(collected):  # session_turns 从最新一页倒序分页；反转页序恢复原始顺序
        all_turns.extend(chunk)
    if len(all_turns) != turn_total:
        raise Round2Unavailable('旧会话轮次抓取不完整，已拒绝移入回收站，原内容未删除。')
    return payload, all_turns


def move_legacy(store, studio, *, kind: Any, source_id: Any, now: datetime | None = None) -> dict:
    """把旧库会话/整理本移入第二轮回收站（跨库两阶段；无法完整保存就拒绝删除）。

    阶段一（round2 事务）：清理到期项、写入完整加密快照与隐藏标记并提交；
    阶段二（旧库事务）：只在 ``studio_trash`` 写软删除标记（内容/图片/引用留在原表）；
    阶段三（round2 事务）：标记旧库已软删除并写审计。阶段二失败时补偿删除阶段一写入，旧库数据不动。
    """
    kind = require_text(kind, max_length=30)
    source_id = require_text(source_id, max_length=96)
    if kind not in LEGACY_KINDS:
        raise Round2Invalid('旧库内容仅支持会话与整理本移入回收站。')
    moment = _now(now)
    settings = _settings(store)
    days = settings['retentionDays']
    mark_id = _mark_id(kind, source_id)

    def _finish_existing(existing_mark: dict) -> dict | None:
        trash_id = existing_mark.get('trashId')
        item = store.get(KIND_ITEM, trash_id)
        try:
            state = studio.legacy_state(kind, source_id)
        except StudioError as exc:
            raise Round2Unavailable('旧库暂不可用，无法确认回收站状态。') from exc
        if state.get('exists') and not state.get('trashed'):
            # 上次移入在旧库软删除前中断并留下标记：补做软删除，仍失败则补偿。
            try:
                if kind == 'session':
                    studio.trash_session(source_id, trash_id=trash_id)
                else:
                    studio.trash_entry(source_id, trash_id=trash_id)
            except StudioError as exc:
                _compensate_failed_move(store, trash_id, mark_id)
                raise Round2Unavailable('旧库软删除失败，已取消移入，原内容未删除。') from exc
            with store.transaction():
                if item is not None and not item.get('legacyTrashed'):
                    item = dict(item)
                    item['legacyTrashed'] = True
                    item['legacyTrashedAt'] = iso(moment)
                    store.put(KIND_ITEM, trash_id, item)
                _audit(store, 'move', kind, source_id, moment)
            state = {'trashed': True}
        elif state.get('trashed'):
            if state.get('trashId') not in (None, trash_id):
                raise Round2Conflict('该旧库内容已在另一回收站条目中。')
            if item is not None and not item.get('legacyTrashed'):
                with store.transaction():
                    item = dict(item)
                    item['legacyTrashed'] = True
                    item['legacyTrashedAt'] = iso(moment)
                    store.put(KIND_ITEM, trash_id, item)
        if item is None:
            # 标记在但条目丢失（异常状态）：清理标记后重新移入，旧库内容仍在。
            store.delete(KIND_MARK, mark_id)
            return None
        return {'deleted': True, 'id': source_id,
                'item': _public_item(store, item, moment, settings['expiringSoonDays']),
                'alreadyTrashed': True}

    with store.transaction():
        _cleanup_expired_locked(store, moment)
        existing = store.get(KIND_MARK, mark_id)
        if existing is not None:
            result = _finish_existing(existing)
            if result is not None:
                return result
        state = None
        try:
            state = studio.legacy_state(kind, source_id)
        except StudioError as exc:
            raise Round2Unavailable('旧库暂不可用，无法移入回收站；原内容未删除。') from exc
        if state.get('trashed'):
            raise Round2Conflict('该旧库内容已在回收站中；请先在回收站中恢复或处理原条目。')
        if not state.get('exists'):
            raise Round2NotFound('未找到要移入回收站的旧库内容。')
        # 完整抓取与校验在事务外完成；任何不完整都直接抛错，旧库与回收站均不改变。
        if kind == 'session':
            payload, all_turns = _capture_session(studio, source_id)
            session = payload.get('session') or {}
            title = session.get('title') or '未命名会话'
            screenshot = {'turns': len(all_turns), 'turnTotal': payload.get('turnTotal')}
            # 快照必须保存全部轮次：旧库 get_session 默认只返回最近一页，不能把截断视图当完整副本。
            payload = dict(payload)
            payload['turns'] = all_turns
            payload['turnTotal'] = len(all_turns)
        else:
            payload = studio.get_entry(source_id)
            entry = payload.get('entry') or {}
            title = (entry.get('title') or str(entry.get('plainText') or '').strip()[:40] or entry.get('topic')
                     or '未命名整理本记录')
            screenshot = {'blocks': len(entry.get('blocks') or [])}

    with store.transaction():
        _cleanup_expired_locked(store, moment)
        existing = store.get(KIND_MARK, mark_id)
        if existing is not None:
            # 并发/重入：另一个请求已完成阶段一。
            item = store.get(KIND_ITEM, existing.get('trashId'))
            if item is not None:
                return {'deleted': True, 'id': source_id,
                        'item': _public_item(store, item, moment, settings['expiringSoonDays']),
                        'alreadyTrashed': True}
        trash_id = new_id('tr')
        item = {
            'kind': KIND_ITEM, 'id': trash_id, 'sourceKind': kind, 'sourceId': source_id,
            'restoreKind': kind, 'title': str(title)[:200], 'payload': payload,
            'restoredPayload': None, 'legacy': True, 'legacyTrashed': False,
            'snapshot': screenshot, 'movedAt': iso(moment),
            'expiresAt': iso(moment + timedelta(days=days)), 'retentionDays': days,
        }
        store.put(KIND_ITEM, trash_id, item)
        store.put(KIND_MARK, mark_id, {
            'kind': KIND_MARK, 'id': mark_id, 'sourceKind': kind,
            'sourceId': source_id, 'trashId': trash_id, 'at': iso(moment)})
        _audit(store, 'move_staged', kind, source_id, moment)

    # 阶段二：旧库事务软删除。失败则补偿阶段一，旧库内容完好。
    try:
        if kind == 'session':
            studio.trash_session(source_id, trash_id=trash_id)
        else:
            studio.trash_entry(source_id, trash_id=trash_id)
    except StudioError as exc:
        _compensate_failed_move(store, trash_id, mark_id)
        if isinstance(exc, StudioNotFound):
            raise Round2Conflict('旧库内容在移入期间发生变化，未移入回收站，原内容未删除。') from exc
        raise Round2Unavailable('旧库软删除失败，已取消移入，原内容未删除。') from exc
    except Exception as exc:  # 非旧库预期异常：同样补偿，绝不留下隐藏但未入站的半状态
        _compensate_failed_move(store, trash_id, mark_id)
        raise Round2Unavailable('旧库软删除失败，已取消移入，原内容未删除。') from exc

    # 阶段三：标记旧库已软删除并写正式审计。若此步失败，重试 move_legacy/restore/purge 会依据旧库实际状态完成。
    try:
        with store.transaction():
            item = dict(item)
            item['legacyTrashed'] = True
            item['legacyTrashedAt'] = iso(moment)
            store.put(KIND_ITEM, trash_id, item)
            _audit(store, 'move', kind, source_id, moment)
    except Exception as exc:
        raise Round2Unavailable('回收站已保存且旧库内容已软删除，但收尾未完成；请重试移入以确认。') from exc
    return {'deleted': True, 'id': source_id,
            'item': _public_item(store, item, moment, settings['expiringSoonDays']),
            'alreadyTrashed': False}


def _compensate_failed_move(store, trash_id: str, mark_id: str) -> None:
    """阶段二失败后的补偿：删除阶段一写入的条目与标记（旧库内容未被删除）。"""
    try:
        with store.transaction():
            mark = store.get(KIND_MARK, mark_id)
            item = store.get(KIND_ITEM, trash_id)
            if mark is not None and mark.get('trashId') == trash_id:
                store.delete(KIND_MARK, mark_id)
            if item is not None and item.get('id') == trash_id:
                source_kind = item.get('sourceKind', '')
                source_id = item.get('sourceId', '')
                store.delete(KIND_ITEM, trash_id)
                _audit(store, 'move_compensated', str(source_kind), str(source_id), _now(None))
    except Exception:
        # 补偿也失败时保留条目与标记：旧库内容仍在原表，用户/重试仍可依据旧库实际状态完成移入或恢复。
        pass


def add_routes(api, scope, call, *, studio_scope=None) -> None:
    router = APIRouter(prefix='/round2/trash', tags=['round2-trash'])

    def _studio(request: Request):
        return studio_scope(request) if studio_scope is not None else None

    @router.get('')
    async def trash_list(request: Request):
        store = scope(request)
        return await call(list_trash, store, studio=_studio(request))

    @router.get('/stats')
    async def trash_stats_route(request: Request):
        store = scope(request)
        return await call(trash_stats, store)

    @router.post('/move')
    async def trash_move(request: Request):
        store = scope(request)
        body = await read_json(request, max_bytes=MAX_PAYLOAD_BYTES)
        return await call(
            move_to_trash, store, source_kind=body.get('sourceKind'), source_id=body.get('sourceId'),
            title=body.get('title', ''), payload=body.get('payload'), copies=body.get('copies'),
            restore_kind=body.get('restoreKind'), retention_days=body.get('retentionDays'))

    @router.post('/legacy/move')
    async def trash_move_legacy(request: Request):
        store = scope(request)
        body = await read_json(request)
        studio = _studio(request)
        if studio is None:
            raise Round2Forbidden('当前环境无法读取旧库内容。')
        return await call(move_legacy, store, studio, kind=body.get('kind'), source_id=body.get('id'))

    @router.get('/restored')
    async def trash_restored(request: Request):
        store = scope(request)
        return await call(list_restored, store)

    @router.post('/cleanup')
    async def trash_cleanup(request: Request):
        store = scope(request)
        studio = _studio(request)

        def work():
            return {'cleaned': cleanup_expired(store, studio=studio)}

        return await call(work)

    @router.post('/settings')
    async def trash_settings(request: Request):
        store = scope(request)
        body = await read_json(request)
        return await call(set_retention, store, body.get('retentionDays'))

    @router.post('/{trash_id}/restore')
    async def trash_restore(request: Request, trash_id: str):
        store = scope(request)
        return await call(restore, store, trash_id, studio=_studio(request))

    @router.post('/{trash_id}/purge')
    async def trash_purge(request: Request, trash_id: str):
        store = scope(request)
        return await call(purge, store, trash_id, studio=_studio(request))

    @router.get('/{trash_id}')
    async def trash_get(request: Request, trash_id: str):
        store = scope(request)
        return await call(get_item, store, trash_id, studio=_studio(request))

    api.include_router(router)
