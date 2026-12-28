"""1A 兼容旧库：只读快照导入与旧记录读取。

原则（Plan 1A / Technical）：
- 旧库（Studio 会话库、学习档案、今日学习状态、练习记录、整理本、教学项目、教材原件）保持原样，
  第二轮只**复制**需要的记录到自己的加密库；回退 = 撤销导入批次，旧库一个字节都不改。
- 缺字段的旧记录仍然可读：``missingFields`` 明示缺失项，``source`` 只有在旧记录**显式**带了来源字段时才返回；
  绝不按记录类型反推来源。
- 旧任务不自动重试：导入的 job 记录一律 ``autoRetry=False``，未完成状态视为 ``interrupted``，
  调度器只处理 ``round2_tasks`` 集合里的任务，不会重新发起旧模型请求。
- 供应商元数据按原样保留（包括未知供应商）；切换当前供应商不会改写旧记录。
"""
from __future__ import annotations

from datetime import datetime
from typing import Any, Iterable

from fastapi import APIRouter, Request

from .contracts import (
    ROLE_TEACHER,
    Round2Error,
    Round2Forbidden,
    Round2Invalid,
    Round2NotFound,
    iso,
    new_id,
    require_dict,
    require_list,
    require_text,
    utcnow,
)
from .http import read_json, MAX_BODY_BYTES
from .trash import is_legacy_hidden

KIND_LEGACY = 'legacy'
KIND_BATCH = 'compat_batch'
SNAPSHOT_SCHEMA = 'finedu-legacy-snapshot/1'
MAX_IMPORT_BYTES = 16 * 1024 * 1024
MAX_RECORDS = 5000

# 每种旧记录“应当”存在的字段；缺失只做标注，不补造。
LEGACY_FIELDS: dict[str, tuple[str, ...]] = {
    'session': ('id', 'title', 'meta', 'createdAt', 'updatedAt'),
    'turn': ('id', 'sessionId', 'role', 'text', 'createdAt'),
    'notebook': ('id', 'title', 'blocks', 'tags', 'createdAt'),
    'archive': ('progress', 'mistakes', 'reports', 'updatedAt'),
    'learning': ('week', 'streak', 'tasks', 'mastery'),
    'practice': ('topic', 'score', 'mastery', 'mistakes', 'createdAt'),
    'teaching': ('title', 'subject', 'grade', 'hours', 'background', 'objectives'),
    'textbook': ('name', 'originalName', 'bytes', 'hash', 'createdAt'),
    'memory': ('id', 'kind', 'text', 'createdAt'),
    'job': ('id', 'state', 'provider', 'model', 'createdAt'),
}
_SOURCE_KEYS = ('source', 'origin', 'sourceType')
_UNFINISHED_JOB_STATES = {'running', 'queued', 'pending', 'generating', 'claimed', 'streaming', ''}


def _present_source(data: dict) -> dict | None:
    """只有旧记录显式写了来源字段才返回；不按类型推断。"""
    for key in _SOURCE_KEYS:
        value = data.get(key)
        if isinstance(value, str) and value.strip():
            return {'field': key, 'value': value.strip(), 'inferred': False}
        if isinstance(value, dict) and value:
            return {'field': key, 'value': value, 'inferred': False}
    return None


def _missing(kind: str, data: dict) -> list[str]:
    required = LEGACY_FIELDS.get(kind)
    if not required:
        return []
    return [field for field in required if field not in data or data.get(field) is None]


def _normalize_record(raw: Any, index: int) -> dict:
    raw = require_dict(raw)
    kind = require_text(raw.get('kind'), max_length=40)
    legacy_id = require_text(raw.get('legacyId', raw.get('id', '')), max_length=160)
    data = require_dict(raw.get('data', {}))
    if not legacy_id:
        raise Round2Invalid('旧记录缺少标识，无法导入。')
    return {'kind': kind, 'legacyId': legacy_id, 'data': data, 'index': index}


def _legacy_doc_id(kind: str, legacy_id: str) -> str:
    # 稳定 id：同一旧记录重复导入保持同一文档，不产生重复。
    import hashlib

    digest = hashlib.sha256((kind + '\x00' + legacy_id).encode('utf-8')).hexdigest()[:24]
    return f'lg_{digest}'


def capture_legacy(studio=None, *, archive: dict | None = None, practice_snapshot: dict | None = None,
                   extra: Iterable[dict] | None = None, role: str | None = None,
                   username: str | None = None, now: datetime | None = None) -> dict:
    """从现有只读数据源采集一份旧库快照（不写入、不修改任何旧数据）。"""
    records: list[dict] = []
    warnings: list[str] = []

    def add(kind: str, legacy_id: str, data: dict) -> None:
        records.append({'kind': kind, 'legacyId': legacy_id, 'data': data})

    if studio is not None:
        role = role or studio.role
        username = username or studio.username
        page = 1
        while True:
            listing = studio.list_sessions(page=page, page_size=100)
            for item in listing.get('items', []):
                # 会话列表项字段因版本不同而异；原样保留，缺失字段仅标注。
                add('session', str(item.get('id')), dict(item))
                sid = item.get('id')
                if sid:
                    turn_page = 1
                    while True:
                        turns = studio.session_turns(sid, page=turn_page, page_size=100)
                        for turn in turns.get('items', []):
                            add('turn', str(turn.get('id')), dict(turn))
                        if not turns.get('hasMore'):
                            break
                        turn_page += 1
                        if turn_page > 50:
                            warnings.append('turn listing truncated at 5000 items')
                            break
            if not listing.get('hasMore') or page >= 50:
                break
            page += 1
        try:
            entry_page = 1
            while True:
                entries = studio.list_entries({'page': entry_page, 'pageSize': 100})
                for entry in entries.get('items', []):
                    add('notebook', str(entry.get('id')), dict(entry))
                if not entries.get('hasMore'):
                    break
                entry_page += 1
                if entry_page > 50:
                    break
        except Round2Error:
            warnings.append('notebook not available')
        except Exception:
            warnings.append('notebook capture skipped')
    if archive is not None:
        progress = archive.get('progress') or {}
        if isinstance(progress, dict) and progress:
            add('learning', 'archive:progress', dict(progress))
        add('archive', 'archive:main', {
            'progress': archive.get('progress') or {},
            'mistakes': archive.get('mistakes') or [],
            'reports': archive.get('reports') or [],
            'updatedAt': archive.get('updatedAt') or '',
        })
        for mistake in archive.get('mistakes') or []:
            if isinstance(mistake, dict) and mistake.get('id'):
                add('memory', 'mistake:' + str(mistake['id']), dict(mistake))
    if practice_snapshot is not None:
        rounds = practice_snapshot.get('rounds') if isinstance(practice_snapshot, dict) else None
        for round_item in rounds or []:
            if not isinstance(round_item, dict):
                continue
            rid = round_item.get('id') or round_item.get('round') or new_id('r')
            add('practice', 'round:' + str(rid), dict(round_item))
        memories = practice_snapshot.get('memories') if isinstance(practice_snapshot, dict) else None
        for memory in memories or []:
            if isinstance(memory, dict):
                add('memory', str(memory.get('id') or new_id('m')), dict(memory))
    for item in extra or []:
        if isinstance(item, dict):
            add(require_text(item.get('kind'), max_length=40),
                require_text(item.get('legacyId', item.get('id')), max_length=160),
                dict(item.get('data', {})))
    return {
        'schema': SNAPSHOT_SCHEMA, 'role': role or '', 'username': username or '',
        'capturedAt': iso(now), 'records': records, 'warnings': warnings,
    }


def import_snapshot(store, snapshot: Any, *, now: datetime | None = None) -> dict:
    """把一份旧库快照复制进当前账户的第二轮库；幂等、可回退、绝不改动旧库。"""
    data = require_dict(snapshot)
    snapshot_role = data.get('role')
    if snapshot_role and snapshot_role != store.role:
        raise Round2Forbidden('旧库快照与当前账户身份不一致，无法导入。')
    snapshot_user = data.get('username')
    if snapshot_user and snapshot_user != store.username:
        raise Round2Forbidden('旧库快照与当前账户身份不一致，无法导入。')
    records = require_list(data.get('records', []), max_items=MAX_RECORDS)
    normalized = [_normalize_record(item, i) for i, item in enumerate(records)]
    stamp = iso(now or utcnow())
    batch_id = new_id('cb')
    stats = {'created': 0, 'updated': 0, 'unchanged': 0, 'duplicates': 0}
    seen: set[str] = set()
    created_at_by_id: dict[str, str] = {}
    with store.transaction():
        for item in normalized:
            doc_id = _legacy_doc_id(item['kind'], item['legacyId'])
            if doc_id in seen:
                stats['duplicates'] += 1
                continue
            seen.add(doc_id)
            row = {
                'kind': KIND_LEGACY,
                'id': doc_id,
                'legacyKind': item['kind'],
                'legacyId': item['legacyId'],
                'data': item['data'],
                'missingFields': _missing(item['kind'], item['data']),
                'attribution': _present_source(item['data']),
                'readOnly': True,
                'importedAt': stamp,
                'importBatch': batch_id,
            }
            existing = store.get(KIND_LEGACY, doc_id)
            if existing is None:
                store.put(KIND_LEGACY, doc_id, row)
                created_at_by_id[doc_id] = stamp
                stats['created'] += 1
                continue
            comparably_old = {k: v for k, v in existing.items() if k not in ('importedAt', 'importBatch')}
            comparably_new = {k: v for k, v in row.items() if k not in ('importedAt', 'importBatch')}
            created_at_by_id[doc_id] = existing.get('importedAt', stamp)
            if comparably_old == comparably_new:
                stats['unchanged'] += 1
                continue
            row['importedAt'] = existing.get('importedAt', stamp)
            row['firstBatch'] = existing.get('firstBatch', existing.get('importBatch', batch_id))
            store.put(KIND_LEGACY, doc_id, row)
            stats['updated'] += 1
        batch = {
            'kind': KIND_BATCH, 'id': batch_id, 'role': store.role, 'at': stamp,
            'snapshotSchema': data.get('schema') or 'unknown',
            'recordCount': len(normalized), 'docIds': sorted(seen), 'stats': stats,
        }
        store.put(KIND_BATCH, batch_id, batch)
    return {'batchId': batch_id, 'importedAt': stamp, 'stats': stats,
            'totalLegacy': store.count(KIND_LEGACY), 'imported': len(seen)}


def rollback_import(store, batch_id: Any, *, now: datetime | None = None) -> dict:
    """撤销一次导入：仅移除该批新建且之后未被其它批次引用的旧库副本；旧库本身不受影响。"""
    batch_id = require_text(batch_id, max_length=96)
    batch = store.get(KIND_BATCH, batch_id)
    if batch is None or batch.get('role') != store.role:
        raise Round2NotFound('未找到这次旧库导入记录。')
    removed = 0
    kept = 0
    with store.transaction():
        for doc_id in batch.get('docIds', []):
            doc = store.get(KIND_LEGACY, doc_id)
            if doc is None:
                continue
            if doc.get('importBatch') == batch_id:
                store.delete(KIND_LEGACY, doc_id)
                removed += 1
            else:
                # 之后的批次更新过它：保留更新后的副本，回退不丢新数据。
                kept += 1
        batch = dict(batch)
        batch['rolledBackAt'] = iso(now or utcnow())
        batch['removed'] = removed
        store.put(KIND_BATCH, batch_id, batch)
    return {'batchId': batch_id, 'removed': removed, 'keptFromNewerBatches': kept,
            'totalLegacy': store.count(KIND_LEGACY)}


def _public_legacy(doc: dict) -> dict:
    data = doc.get('data') or {}
    attribution = doc.get('attribution')
    out = {
        'id': doc['id'], 'kind': doc.get('legacyKind'), 'legacyId': doc.get('legacyId'),
        'data': data, 'missingFields': list(doc.get('missingFields') or []),
        'source': attribution, 'sourceKnown': bool(attribution),
        'readOnly': True, 'importedAt': doc.get('importedAt'),
    }
    if doc.get('legacyKind') == 'job':
        raw_state = data.get('state')
        unfinished = (not isinstance(raw_state, str)) or raw_state.strip().lower() in _UNFINISHED_JOB_STATES
        out['job'] = {
            'rawState': raw_state if isinstance(raw_state, str) else None,
            'state': 'interrupted' if unfinished else raw_state,
            'autoRetry': False, 'retried': False,
            'provider': data.get('provider') if isinstance(data.get('provider'), str) else None,
            'model': data.get('model') if isinstance(data.get('model'), str) else None,
        }
    if doc.get('legacyKind') == 'session':
        # 仅回显旧记录本身带有的供应商信息；没有就是不知道。
        out['providerMeta'] = {k: data[k] for k in ('provider', 'model', 'endpoint') if k in data}
    return out


def list_legacy(store, *, kind: str | None = None) -> dict:
    # 原会话/整理本在回收站或已彻底删除时，其兼容副本不可见（恢复后按原批次重新可见）。
    docs = [doc for doc in store.list(KIND_LEGACY) if not is_legacy_hidden(store, doc)]
    items = [_public_legacy(doc) for doc in docs]
    if kind:
        items = [item for item in items if item['kind'] == kind]
    return {'items': items, 'total': len(items), 'kinds': sorted({str(i['kind']) for i in items})}


def get_legacy(store, doc_id: Any) -> dict:
    doc_id = require_text(doc_id, max_length=96)
    doc = store.get(KIND_LEGACY, doc_id)
    if doc is None or is_legacy_hidden(store, doc):
        raise Round2NotFound('未找到这条旧库记录。')
    return _public_legacy(doc)


def purge_legacy_for_source(store, source_kind: str, source_id: str) -> int:
    """彻底删除旧会话/整理本时，同步清除其只读兼容副本（轮次按 sessionId 归属会话）。

    仅由回收站彻底删除/到期清理在事务内调用；返回删除的副本数。恢复不会调用它。
    """
    removed = 0
    for doc in store.list(KIND_LEGACY):
        lk = doc.get('legacyKind')
        lid = doc.get('legacyId')
        data = doc.get('data') if isinstance(doc.get('data'), dict) else {}
        hit = False
        if source_kind == 'session':
            hit = (lk == 'session' and lid == source_id) or (lk == 'turn' and data.get('sessionId') == source_id)
        elif source_kind == 'notebook':
            hit = (lk in ('notebook', 'entry') and lid == source_id)
        if hit and store.delete(KIND_LEGACY, doc['id']):
            removed += 1
    return removed

def legacy_status(store) -> dict:
    batches = store.list(KIND_BATCH)
    docs = [doc for doc in store.list(KIND_LEGACY) if not is_legacy_hidden(store, doc)]
    by_kind: dict[str, int] = {}
    for doc in docs:
        key = str(doc.get('legacyKind'))
        by_kind[key] = by_kind.get(key, 0) + 1
    providers = sorted({str(item['data'].get('provider')) for item in docs
                        if item.get('legacyKind') == 'job'
                        and isinstance(item.get('data', {}).get('provider'), str)
                        and item['data'].get('provider')})
    return {
        'role': store.role, 'total': len(docs), 'byKind': by_kind,
        'batches': [{'id': b['id'], 'at': b.get('at'), 'stats': b.get('stats'),
                     'rolledBackAt': b.get('rolledBackAt')} for b in batches],
        'legacyProviders': providers, 'autoRetryLegacyJobs': False,
        'readOnly': True, 'attributionRule': 'explicit-only',
    }


def add_routes(api, scope, call, *, studio_scope=None) -> None:
    router = APIRouter(prefix='/round2/compat', tags=['round2-compat'])

    @router.get('/status')
    async def compat_status(request: Request):
        store = scope(request)
        return await call(legacy_status, store)

    @router.get('/legacy')
    async def compat_list(request: Request, kind: str | None = None):
        store = scope(request)
        return await call(list_legacy, store, kind=kind)

    @router.get('/legacy/{doc_id}')
    async def compat_get(request: Request, doc_id: str):
        store = scope(request)
        return await call(get_legacy, store, doc_id)

    @router.post('/capture')
    async def compat_capture(request: Request):
        """从当前账户的既有只读数据源采集并导入（不修改旧数据）。"""
        store = scope(request)
        studio = studio_scope(request) if studio_scope is not None else None

        def work():
            archive = None
            try:
                from .. import study

                archive = study.read_archive(studio.root if studio is not None else store.root)
            except Exception:
                archive = None
            snapshot = capture_legacy(studio, archive=archive, role=store.role, username=store.username)
            return import_snapshot(store, snapshot)

        return await call(work)

    @router.post('/import')
    async def compat_import(request: Request):
        store = scope(request)
        body = await read_json(request, max_bytes=MAX_IMPORT_BYTES)
        snapshot = body.get('snapshot')
        return await call(import_snapshot, store, snapshot)

    @router.post('/rollback')
    async def compat_rollback(request: Request):
        store = scope(request)
        body = await read_json(request)
        return await call(rollback_import, store, body.get('batchId'))

    api.include_router(router)
