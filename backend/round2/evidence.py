"""第二轮第 8 阶段：统一学习证据、跨库 outbox/重放对账、误判更正。

设计要点（对照 Technical 59–91）：
- 统一证据真实写进当前学生的 Round2Store（``K_EVENT``），来源必须有稳定标识：
  练习/变式/复测按题号（refId=任务 id），作业点评按评分轮 + 题序，聊天按当前回合 id。
- 旧学习档案（study-coach 的 progress.json / mistakes/*.md、learning-coach/state.json、
  learning.sqlite3 的 rounds/reports、学习记忆 sqlite）不能被假定与 Round2Store 同事务。
  因此旧写入前先在 Round2Store 内以 ``pending`` 事件/待应用账本操作登记（SQLite，按学生身份
  DPAPI 加密，题目/答案不另写明文文件），旧档案成功后再 :func:`activate_evidence` 生效并应用
  账本操作。重启或失败后由 :func:`reconcile` 重放：已确认的生效，未完成的一律保留 pending /
  “待核实/处理中”，不按近似题干或日期合并；旧档案已写而证据缺失时，从带稳定来源标识的旧
  记录（错题 origin、rounds、state）安全回填。更正后旧的待办/旧副本重放不覆盖更正结果。
- 错题 Markdown 保存 ``origin``（对应的证据 key）；没有 origin 的旧错题只读登记为
  “来源不完整/待核实”，不强行归因。
- 更正只针对一条证据：先只读预览，返回基于当前数据的版本号（内容哈希）；学生确认时必须
  带 ``version`` 与唯一 ``requestId``，服务器重算版本不一致即 409 要求重新预览；重复请求幂等。
  确认后按随证据一起记录的掌握度账本（masteryledger）从剩余可验证观测重算该知识点的
  掌握度/历史/风险/建议，只作废旧错题与可定位的薄弱点记忆；历史不足或旧记忆无法定位时只
  标记“待核实”，绝不按现值倒推旧分数或整项删除。
"""
from __future__ import annotations

import copy
import hashlib
import json
import re
import sqlite3
from datetime import date, datetime
from pathlib import Path
from typing import Any

from .contracts import (
    Round2Conflict, Round2Forbidden, Round2Invalid, Round2NotFound, iso, new_id,
    require_choice, require_dict, require_id,
)
from .. import mastery_model as mm

K_EVENT = 'evidence'
K_CORRECTION = 'correction'
K_LEDGER = 'masteryledger'
K_CANDIDATE = 'evidencecandidate'
K_REQUEST = 'evidencerequest'

CORRECTIVE = ('misjudged', 'material_insufficient', 'user_query', 'other')
OUTCOMES = ('correct', 'partial', 'wrong', 'discussed', 'read')
EVIDENCE_SOURCES = ('chat', 'practice', 'diagnosis', 'grading', 'mistake', 'review',
                    'variant', 'retest', 'offline_import', 'legacy')
ANSWER_OUTCOMES = ('correct', 'partial', 'wrong')
REQUEST_RE = re.compile(r'^[A-Za-z0-9][A-Za-z0-9_.:-]{7,63}$')
OUTBOX_FILE = 'round2-outbox.json'
_OUTBOX_MAX = 400


def _now() -> str:
    return iso()


def _today() -> str:
    return datetime.now().astimezone().date().isoformat()


def _opt(value: Any, limit: int) -> str:
    return value.strip()[:limit] if isinstance(value, str) else ''


def _require_student(store) -> None:
    if getattr(store, 'role', '') != 'student':
        raise Round2Forbidden('仅学生账户可查看或更正的自己的学习证据。')


def _digest(value: Any, length: int = 64) -> str:
    raw = json.dumps(value, ensure_ascii=False, sort_keys=True, default=str).encode('utf-8')
    return hashlib.sha256(raw).hexdigest()[:length]


def _kind_for(outcome: str, self_report: bool) -> str:
    if self_report:
        return 'self_report'
    if outcome == 'discussed':
        return 'discussion'
    if outcome == 'read':
        return 'view'
    return 'answer'


def _topic_token(topic: str) -> str:
    """知识点在文档 id 中的不可逆短标记：id 是明文列，不能把主题名直接写进去。"""
    return hashlib.sha256(str(topic or '').encode('utf-8')).hexdigest()[:12]


def _fingerprint(source: str, ref_id: str, question_no: Any, explicit: str = '') -> str:
    if explicit:
        return explicit.strip()[:160]
    if source in ('practice', 'diagnosis', 'grading', 'mistake', 'review', 'variant', 'retest') and ref_id:
        if question_no is not None:
            return f'{source}:{ref_id}:{question_no}'
    return ''


# =========================================================================== 事件文档
def make_event(key: str, source: str, outcome: str, *, topic: str = '', subject: str = '',
               ref_id: str = '', question_no: int | None = None, question: str = '', answer: str = '',
               self_report: bool = False, attributed: bool | None = None, source_complete: bool = True,
               missing: list[str] | None = None, links: dict | None = None,
               fingerprint: str = '', evidence_kind: str | None = None, origin: str = '',
               extra: dict | None = None, status: str = 'active') -> dict[str, Any]:
    topic = _opt(topic, 120)
    subject = _opt(subject, 60)
    miss = [str(item)[:40] for item in (missing or []) if isinstance(item, str) and item.strip()]
    if not topic and 'topic' not in miss:
        miss.append('topic')
    if source == 'legacy' and 'legacy_source' not in miss:
        miss.append('legacy_source')
    kind = evidence_kind or _kind_for(outcome, self_report)
    if attributed is None:
        attributed = bool(topic) and source != 'legacy'
    if not topic or source == 'legacy':
        attributed = False
    stamp = _now()
    fp = _fingerprint(source, ref_id, question_no, fingerprint)
    doc: dict[str, Any] = {
        'id': key, 'source': source, 'refId': _opt(ref_id, 96),
        'questionNo': question_no if isinstance(question_no, int) and not isinstance(question_no, bool) else None,
        'fingerprint': fp, 'subject': subject, 'topic': topic, 'outcome': outcome,
        'evidenceKind': kind, 'selfReport': bool(self_report), 'attributed': bool(attributed),
        'attributedBy': 'server' if attributed else '',
        'question': _opt(question, 2000), 'answer': _opt(answer, 2000),
        'originalOutcome': '', 'corrected': False, 'correctionReason': '', 'correctedAt': '',
        'createdAt': stamp, 'updatedAt': stamp,
        'status': status, 'sourceComplete': bool(source_complete and not miss), 'missing': miss,
        'verification': '', 'links': dict(links or {}), 'origin': origin,
    }
    if extra:
        for name, value in extra.items():
            if name not in doc:
                doc[name] = value
    return doc


def _event_view(event: dict[str, Any]) -> dict[str, Any]:
    view = copy.deepcopy(event)
    view.setdefault('status', 'active')
    view.setdefault('sourceComplete', not bool(view.get('missing')))
    view.setdefault('missing', [])
    view.setdefault('verification', '')
    view.setdefault('links', {})
    view['counted'] = (view.get('evidenceKind') == 'answer' and bool(view.get('attributed'))
                       and view.get('status') == 'active')
    return view


def _get_event(store, event_id: Any) -> dict[str, Any]:
    event_id = require_id(event_id, name='eventId')
    event = store.get(K_EVENT, event_id)
    if not isinstance(event, dict):
        raise Round2NotFound('未找到这条学习证据。')
    return event


def upsert_event(store, doc: dict[str, Any]) -> dict[str, Any]:
    """按稳定 id 写入事件；已有同 id 或同显式 fingerprint 时只做安全补全，不覆盖更正结果。"""
    event_id = doc.get('id')
    existing = store.get(K_EVENT, event_id) if isinstance(event_id, str) else None
    if not isinstance(existing, dict) and doc.get('fingerprint'):
        for row in store.list(K_EVENT):
            if row.get('fingerprint') == doc.get('fingerprint'):
                existing = row
                break
    if isinstance(existing, dict):
        return existing
    with store.transaction():
        store.put(K_EVENT, event_id, doc)
    return doc


def merge_event(store, event_id: str, patch: dict[str, Any]) -> dict[str, Any] | None:
    existing = store.get(K_EVENT, event_id)
    if not isinstance(existing, dict):
        return None
    with store.transaction():
        updated = dict(existing)
        updated.update(patch)
        updated['updatedAt'] = _now()
        store.put(K_EVENT, event_id, updated)
    return updated


# =========================================================================== 待处理登记（与证据同库，DPAPI 加密）
# 待写证据和待应用账本操作直接登记在 Round2Store（SQLite，按学生身份 DPAPI 加密），
# 不另写明文文件：题目、答案、评分只以密文页落盘，临时文件也只有密文。
K_PENDING_OP = 'evidenceop'


def _merge_links(base: Any, extra: Any) -> dict[str, Any]:
    merged = dict(base or {})
    for name, value in (extra or {}).items():
        if isinstance(value, list) and isinstance(merged.get(name), list):
            items = list(merged[name])
            for item in value:
                if item not in items:
                    items.append(item)
            merged[name] = items
        elif name not in merged or merged[name] in (None, '', [], {}):
            merged[name] = value
    return merged


def stage_evidence(store, docs: list[dict[str, Any]] | None = None,
                   ops: list[dict[str, Any]] | None = None) -> None:
    """旧档案写入前登记待处理项（原子事务）。

    已存在的同 id（或同显式 fingerprint）证据、同 id 的账本操作绝不覆盖：更正后的结果不会
    被重放的旧待办复活。待办项只以 ``pending`` 状态存在，不计入汇总，也不可用于更正。
    """
    if store is None:
        raise ValueError('Round2Store required')
    _require_student(store)
    with store.transaction():
        fingerprints = {str(e.get('fingerprint')): str(e.get('id')) for e in store.list(K_EVENT)
                        if e.get('fingerprint')}
        for doc in docs or []:
            event_id = doc.get('id')
            if not isinstance(event_id, str) or not event_id:
                continue
            if isinstance(store.get(K_EVENT, event_id), dict):
                continue
            fp = str(doc.get('fingerprint') or '')
            if fp and fp in fingerprints:
                continue
            fresh = copy.deepcopy(doc)
            fresh['status'] = 'pending'
            fresh['updatedAt'] = _now()
            store.put(K_EVENT, event_id, fresh)
            if fp:
                fingerprints[fp] = event_id
        for op in ops or []:
            op_id = str(op.get('id') or '')
            if not op_id:
                continue
            if isinstance(store.get(K_PENDING_OP, op_id), dict):
                continue
            store.put(K_PENDING_OP, op_id, {'id': op_id, 'op': copy.deepcopy(op),
                                          'status': 'pending', 'createdAt': _now()})


def activate_evidence(store, patches: dict[str, dict] | None = None,
                      op_ids: list[str] | None = None) -> dict[str, int]:
    """旧档案写入成功后：pending 事件生效并补 links/记忆引用，再应用对应的账本操作。

    已更正的事件只允许补 links（如 mistakeIds/memoryIds），绝不改 outcome；已存在且已生效的
    事件不会降级。账本操作按 id 幂等，应用成功后删除待办。
    """
    result = {'activated': 0, 'ledger': 0}
    if store is None:
        return result
    _require_student(store)
    for event_id, patch in (patches or {}).items():
        with store.transaction():
            existing = store.get(K_EVENT, event_id)
            if not isinstance(existing, dict):
                continue
            merged = dict(existing)
            if merged.get('status') == 'pending':
                merged['status'] = 'active'
                result['activated'] += 1
            if isinstance(patch, dict):
                for name, value in patch.items():
                    if name == 'links':
                        continue
                    if name in ('outcome', 'originalOutcome', 'corrected', 'correctionReason',
                                'correctedAt', 'status', 'id', 'createdAt', 'source', 'fingerprint'):
                        continue
                    if merged.get('corrected') and name in ('score', 'max', 'questionMeta', 'obsScore'):
                        continue
                    merged[name] = value
                merged['links'] = _merge_links(merged.get('links'), patch.get('links'))
            merged['updatedAt'] = _now()
            store.put(K_EVENT, event_id, merged)
    for op_ref in op_ids or []:
        pending = store.get(K_PENDING_OP, op_ref)
        op = (pending.get('op') if isinstance(pending, dict) else None)
        if not isinstance(op, dict):
            continue
        event_ids = [str(i) for i in op.get('eventIds') or [] if isinstance(i, str)]
        if any(not isinstance(store.get(K_EVENT, eid), dict) for eid in event_ids):
            continue  # 相关证据尚未登记/生效：保留待办，等对账或重试
        if apply_ledger_op(store, op):
            result['ledger'] += 1
        with store.transaction():
            store.delete(K_PENDING_OP, op_ref)


def drop_pending_ops(store, event_ids: list[str]) -> int:
    """更正确认后清掉引用该证据的旧待办账本操作，避免旧观测在重放时复活。"""
    wanted = {str(x) for x in event_ids if x}
    dropped = 0
    for pending in store.list(K_PENDING_OP):
        if not isinstance(pending, dict):
            continue
        op = pending.get('op') if isinstance(pending.get('op'), dict) else {}
        ids = {str(x) for x in op.get('eventIds') or [] if isinstance(x, str)}
        if wanted & ids or pending.get('id') in wanted:
            with store.transaction():
                store.delete(K_PENDING_OP, str(pending.get('id')))
            dropped += 1
    return dropped


# =========================================================================== 掌握度账本
def _get_ledger(store) -> dict[str, Any]:
    doc = store.get(K_LEDGER, 'state')
    if not isinstance(doc, dict):
        doc = {'topics': {}, 'pendingTopics': {}}
    doc.setdefault('topics', {})
    doc.setdefault('pendingTopics', {})
    return doc


def _save_ledger(store, doc: dict[str, Any]) -> None:
    with store.transaction():
        store.put(K_LEDGER, 'state', doc)


def apply_ledger_op(store, op: dict[str, Any]) -> bool:
    """幂等登记一条掌握度观测；同一 topic 的第一次观测的 before 成为基线。"""
    topic = op.get('topic')
    if not isinstance(topic, str) or not topic.strip():
        return False
    with store.transaction():
        doc = _get_ledger(store)
        state = doc['topics'].get(topic)
        if not isinstance(state, dict):
            state = {'baseline': op.get('before'), 'baselineAt': op.get('at') or _now(),
                     'baselineSource': '学习档案', 'ops': []}
            doc['topics'][topic] = state
        ops = state.setdefault('ops', [])
        if any(o.get('id') == op.get('id') for o in ops if isinstance(o, dict)):
            return False
        ops.append(dict(op))
        doc['pendingTopics'].pop(topic, None)
        store.put(K_LEDGER, 'state', doc)
    return True


def ledger_op(topic: str, *, before, score: float, weight: float, first_factor: float, source: str,
              kind: str, event_ids: list[str], date: str = '', at: str = '', op_id: str | None = None) -> dict[str, Any]:
    return {'id': op_id or new_id('lop'), 'topic': topic, 'before': before, 'score': round(float(score), 4),
            'weight': float(weight), 'firstFactor': float(first_factor), 'source': source, 'kind': kind,
            'eventIds': list(event_ids), 'date': date or _today(), 'at': at or _now()}


def _effective_score(event: dict[str, Any], op_kind: str, override: dict | None = None) -> float | None:
    outcome = event.get('outcome')
    if override and event.get('id') == override.get('eventId'):
        outcome = override.get('outcome')
    meta = event.get('questionMeta') if isinstance(event.get('questionMeta'), dict) else {}
    if op_kind == 'practice':
        try:
            top = float(meta.get('max') or 0)
            got = float(meta.get('score') or 0)
        except (TypeError, ValueError):
            return None
        if top <= 0:
            return None
        target = bool(override and event.get('id') == override.get('eventId'))
        if not target:
            # 没被本次更正改判的逐题观测按当时真实记录重放：这与练习诊断写入
            # progress.mastery 的原始算法一致（错误题按评分上限计分，例如满分 10 得 3 分）。
            # 已更正为正确的证据（outcome 已是新结果，score 可能还是旧错误得分）取满分。
            if event.get('outcome') == 'correct':
                return top
            return round(max(0.0, min(got, top)), 4)
        if outcome == 'correct':
            return top
        if outcome == 'wrong':
            return 0.0
        if outcome == 'partial':
            return round(top / 2, 4)
        return got
    value = event.get('obsScore')
    if override and event.get('id') == override.get('eventId'):
        return {'correct': 1.0, 'partial': 0.5, 'wrong': 0.0}.get(outcome or '', value if isinstance(value, (int, float)) else None)
    if isinstance(value, (int, float)):
        return float(value)
    got = event.get('score')
    top = event.get('max') or meta.get('max')
    try:
        if float(top) > 0:
            return float(got) / float(top)
    except (TypeError, ValueError):
        pass
    return None


def _recompute_legacy_topic(topic_state: dict[str, Any], events: dict[str, dict[str, Any]],
                            override: dict | None = None) -> dict[str, Any]:
    """按剩余可验证观测重放该知识点掌握度与历史；缺任一条观测/历史被压缩即视为不可安全重算。"""
    baseline = topic_state.get('baseline')
    ops = sorted([o for o in topic_state.get('ops', []) if isinstance(o, dict)],
                 key=lambda o: (str(o.get('at') or ''), str(o.get('id') or '')))
    value = baseline
    history: list[dict[str, Any]] = []
    if isinstance(baseline, (int, float)):
        history.append({'date': str(topic_state.get('baselineAt') or '')[:10], 'at': str(topic_state.get('baselineAt') or ''),
                        'value': round(float(baseline), 2), 'source': '学习档案', 'delta': 0.0})
    safe = True
    missing: list[str] = []
    for op in ops:
        kind = str(op.get('kind') or '')
        ids = [i for i in op.get('eventIds') or [] if isinstance(i, str)]
        if kind == 'learn' or not ids:
            score = op.get('score')
            if not isinstance(score, (int, float)):
                safe = False
                missing.append(str(op.get('id') or 'op'))
                continue
        else:
            parts = []
            missing_any = False
            for eid in ids:
                ev = events.get(eid)
                if not isinstance(ev, dict):
                    missing_any = True
                    continue
                if ev.get('status', 'active') != 'active':
                    missing_any = True
                    continue
                if ev.get('evidenceKind') != 'answer' and kind != 'practice':
                    continue
                part = _effective_score(ev, kind, override)
                if part is None:
                    missing_any = True
                    continue
                parts.append((part, ev))
            if missing_any or not parts:
                safe = False
                missing.extend(ids)
                continue
            if kind == 'practice':
                top = 0.0
                got = 0.0
                for part, ev in parts:
                    top += float((ev.get('questionMeta') or {}).get('max') or 0)
                    got += float(part)
                if top <= 0:
                    safe = False
                    continue
                score = round(got / top, 4)
            else:
                score = round(sum(float(p) for p, _ in parts) / len(parts), 4)
        try:
            numeric = float(score)
        except (TypeError, ValueError):
            safe = False
            continue
        before_value = value
        if value is None:
            value = round(max(0.0, min(1.0, numeric * float(op.get('firstFactor') or 0.8))), 2)
        else:
            weight = float(op.get('weight') or 0.3)
            value = round(max(0.0, min(1.0, (1 - weight) * float(value) + weight * numeric)), 2)
        history.append({'date': str(op.get('date') or _today()), 'at': str(op.get('at') or ''),
                        'value': value, 'source': str(op.get('source') or ''),
                        'delta': round(value - float(before_value), 2) if isinstance(before_value, (int, float)) else 0.0})
        # 原始操作产生的历史值（即使本次更正没有改变它）也保留下来
        op['_recomputedValue'] = value
    return {'value': round(float(value), 2) if isinstance(value, (int, float)) else None,
            'history': history, 'safe': safe, 'missing': missing[:20],
            'baseline': baseline, 'previousValue': baseline}


def _model_evidence(event: dict[str, Any], kind: str, override: dict | None) -> Any | None:
    """Build the same mastery-model observation that the owning write recorded.

    New evidence carries the immutable observation fields at write time.  Records written by an
    older build fall back to the same score/type/difficulty derivation used by the coach.
    """
    targeted = isinstance(override, dict) and event.get('id') == override.get('eventId')
    corrected = bool(event.get('corrected')) or targeted
    stored = event.get('modelEvidence')
    if isinstance(stored, dict):
        try:
            score = float(stored.get('score') or 0.0)
            quality = float(stored.get('quality') or 0.0)
            difficulty = stored.get('difficulty')
            difficulty = float(difficulty) if isinstance(difficulty, (int, float)) else None
            observed = stored.get('kind')
        except (TypeError, ValueError):
            return None
        if corrected:
            outcome = (override.get('outcome') if targeted else event.get('outcome')) or ''
            if kind == 'review':
                mapped = {'correct': 1.0, 'partial': 0.5, 'wrong': 0.0}.get(str(outcome))
                if mapped is not None:
                    score = mapped
            else:
                effective = _effective_score(event, kind, override if targeted else
                                             {'eventId': event.get('id'), 'outcome': outcome})
                if effective is None:
                    return None
                score = float(effective)
        return mm.Evidence(score=mm.clamp(score), quality=mm.clamp(quality), difficulty=difficulty,
                           kind=observed if observed in (mm.KIND_GRADED, mm.KIND_SELF, mm.KIND_EXTERNAL)
                           else mm.KIND_GRADED)
    if kind == 'review' or event.get('rating'):
        rating = str(event.get('rating') or (event.get('links') or {}).get('rating') or '')
        score = {'again': 0.2, 'hard': 0.5, 'good': 0.8, 'easy': 1.0}.get(rating, event.get('obsScore'))
        return mm.evidence_of(float(score), 'self-rating', None) if isinstance(score, (int, float)) else None
    effective = _effective_score(event, kind, override)
    if effective is None:
        return None
    question_type = str(event.get('questionType') or '')
    method = str(event.get('method') or ('choice' if question_type == 'choice' else 'numeric'))
    if question_type == 'selfcheck':
        method = 'self-rating'
    difficulty = event.get('modelDifficulty')
    if method != 'self-rating' and not isinstance(difficulty, (int, float)):
        difficulty = mm.infer_difficulty({'type': question_type, 'stem': str(event.get('question') or ''),
                                          'answer': str(event.get('correctAnswer') or ''),
                                          'difficulty': str(event.get('difficulty') or '')})
    return mm.evidence_of(float(effective), method, difficulty if method != 'self-rating' else None)


def recompute_topic(topic_state: dict[str, Any], events: dict[str, dict[str, Any]],
                    override: dict | None = None, *, correction_id: str = '',
                    corrected_at: str = '') -> dict[str, Any]:
    """Replay a topic with the upstream logit mastery model after reverting one answer.

    Ordinary observations reuse the exact evidence/quality/difficulty stored with their event,
    so replaying before a correction reproduces the upstream progress value.  Learn tasks only
    re-anchor memory and never create a mastery point.  The corrected observation is re-evaluated
    from the state before it, and later observations are replayed from that corrected state.
    History therefore consists of v2 confidence points that ``mastery_model.replay`` can use.
    """
    baseline = topic_state.get('baseline')
    ops = sorted([o for o in topic_state.get('ops', []) if isinstance(o, dict)],
                 key=lambda o: (str(o.get('at') or ''), str(o.get('id') or '')))
    today = date.fromisoformat(str(_coach()._today(None)))
    value = round(float(baseline), 2) if isinstance(baseline, (int, float)) and not isinstance(baseline, bool) else None
    history: list[dict[str, Any]] = []
    if value is not None:
        baseline_at = str(topic_state.get('baselineAt') or '')
        history.append({'date': str(topic_state.get('baselineDate') or baseline_at or today)[:10],
                        'at': baseline_at, 'value': value, 'source': '学习档案', 'delta': 0.0})
    safe = True
    missing: list[str] = []

    def add_point(after: float, source: str, day: date, at: str, detail: dict, previous,
                  extra: dict | None = None) -> None:
        nonlocal history
        points = history
        at = at or day.isoformat()
        delta = round(after - previous, 2) if isinstance(previous, (int, float)) else 0.0
        if points and points[-1].get('date') == day.isoformat() and points[-1].get('source') == source:
            base = points[-2]['value'] if len(points) > 1 else None
            points[-1].update(value=after, at=at,
                              delta=round(after - base, 2) if isinstance(base, (int, float)) else 0.0)
            points[-1].update(mm.merge_detail(points[-1], detail))
        else:
            points.append({'date': day.isoformat(), 'at': at, 'value': after, 'source': source,
                           'delta': delta, **detail})
        if extra:
            points[-1].update(extra)

    for op in ops:
        kind = str(op.get('kind') or '')
        ids = [i for i in op.get('eventIds') or [] if isinstance(i, str)]
        raw_day = str(op.get('date') or '')[:10]
        try:
            day = date.fromisoformat(raw_day)
        except ValueError:
            day = today
        at = str(op.get('at') or corrected_at or day.isoformat())
        if kind == 'learn':
            continue  # Upstream exposes memory; it deliberately adds no mastery/history evidence.
        corrected_ids = [i for i in ids if isinstance(events.get(i), dict)
                         and (events[i].get('corrected') or (isinstance(override, dict)
                              and override.get('eventId') == i))]
        marker_event = override.get('eventId') if isinstance(override, dict) and override.get('eventId') in ids \
            else (corrected_ids[-1] if corrected_ids else '')
        marker = {'correctionId': correction_id, 'correctedEventId': marker_event} \
            if marker_event and correction_id else ({'correctedEventId': marker_event} if marker_event else None)
        if kind == 'practice':
            parts: list[tuple[float, float, dict[str, Any]]] = []
            bad = False
            for eid in ids:
                ev = events.get(eid)
                if not isinstance(ev, dict) or ev.get('status', 'active') != 'active':
                    bad = True
                    continue
                part = _effective_score(ev, kind, override)
                top = float((ev.get('questionMeta') or {}).get('max') or 0)
                if part is None or top <= 0:
                    bad = True
                    continue
                parts.append((float(part), top, ev))
            if bad or not parts:
                safe = False
                missing.extend(ids)
                continue
            total_top = sum(top for _, top, _ in parts)
            raw_value = round(max(0.0, min(1.0, sum(part for part, _, _ in parts) / total_top)), 2)
            if corrected_ids:
                evidence = []
                for part, top, ev in parts:
                    difficulty = ev.get('modelDifficulty')
                    if not isinstance(difficulty, (int, float)):
                        difficulty = mm.infer_difficulty({'type': ev.get('questionType') or '',
                                                          'stem': str(ev.get('question') or ''),
                                                          'difficulty': str(ev.get('difficulty') or '')})
                    method = 'self-rating' if ev.get('questionType') == 'selfcheck' else (
                        'choice' if ev.get('questionType') == 'choice' else 'numeric')
                    item = mm.evidence_of(part / top, method, None if method == 'self-rating' else difficulty)
                    evidence.append(item)
                if not evidence:
                    continue
                prior = mm.state_for(value, history, day)
                result = mm.update(prior['theta'], prior['info'], evidence)
                after = round(mm.clamp(result['value'], 0.0, 1.0), 2)
                detail = mm.point_detail(evidence, mm.logit(after), result['info'])
                add_point(after, '误判更正', day, str(corrected_at or at), detail, value, marker)
                value = after
            else:
                before = value
                value = raw_value
                if history:
                    prior = mm.state_for(before, history, day)
                    external = mm.evidence_of(value, 'external', None)
                    info = prior['info'] + mm.information(mm.logit(value), [external])
                    detail = mm.point_detail([external], mm.logit(value), info)
                    add_point(value, '学习档案', day, at, detail, before)
                else:
                    history.append({'date': day.isoformat(), 'at': at, 'value': value,
                                    'source': '学习档案', 'delta': 0.0})
            continue
        evidence = []
        if ids:
            bad = False
            for eid in ids:
                ev = events.get(eid)
                if not isinstance(ev, dict) or ev.get('status', 'active') != 'active':
                    bad = True
                    continue
                if ev.get('evidenceKind') != 'answer' and kind != 'practice':
                    continue
                item = _model_evidence(ev, kind, override)
                if item is None:
                    bad = True
                    continue
                if item.quality > 0:
                    evidence.append(item)
            if bad:
                safe = False
                missing.extend(ids)
                continue
        else:
            score = op.get('score')
            if not isinstance(score, (int, float)):
                safe = False
                continue
            evidence.append(mm.evidence_of(float(score), 'external', None))
        if not evidence:
            continue  # all-blank submission: upstream skips mastery and appends no point
        prior = mm.state_for(value, history, day)
        result = mm.update(prior['theta'], prior['info'], evidence)
        after = round(mm.clamp(result['value'], 0.0, 1.0), 2)
        detail = mm.point_detail(evidence, mm.logit(after), result['info'])
        source = '误判更正' if corrected_ids else str(op.get('source') or '')
        add_point(after, source, day, str(corrected_at or at) if corrected_ids else at,
                  detail, value, marker)
        value = after
    if len(history) > _coach().MAX_HISTORY_POINTS:
        history = history[-_coach().MAX_HISTORY_POINTS:]
    return {'value': round(float(value), 2) if isinstance(value, (int, float)) else None,
            'history': history, 'safe': safe, 'missing': missing[:20],
            'baseline': baseline, 'previousValue': baseline}


# =========================================================================== 兼容脚手架 API：手动证据
def add_evidence(store, body: Any) -> dict[str, Any]:
    """POST /round2/evidence/events：手动/离线导入一条统一证据（旧脚手架契约保持兼容）。"""
    _require_student(store)
    body = require_dict(body)
    raw_key = body.get('sourceKey')
    if not isinstance(raw_key, str) or not raw_key or len(raw_key) > 96 or any(c in raw_key for c in '\r\n\t '):
        raise Round2Invalid('证据来源标识格式不正确。')
    source_key = raw_key
    source = require_choice(body.get('source') or 'chat', EVIDENCE_SOURCES)
    outcome = require_choice(body.get('outcome') or 'discussed', OUTCOMES)
    self_report = body.get('selfReport') is True
    subject = _opt(body.get('subject'), 60)
    topic = _opt(body.get('topic'), 120)
    ref_id = _opt(body.get('refId'), 96)
    qno = body.get('questionNo') if isinstance(body.get('questionNo'), int) and not isinstance(body.get('questionNo'), bool) else None
    fp = _fingerprint(source, ref_id, qno, body.get('fingerprint') if isinstance(body.get('fingerprint'), str) else '')
    missing = [str(x)[:40] for x in body.get('missing') or [] if isinstance(x, str) and x.strip()] \
        if isinstance(body.get('missing'), list) else []
    if not topic and 'topic' not in missing:
        missing.append('topic')
    attributed = body.get('attributed') is not False and source != 'legacy' and bool(topic)
    existing = store.get(K_EVENT, source_key)
    if not isinstance(existing, dict):
        existing = None
    if existing is None and fp:
        for e in store.list(K_EVENT):
            if e.get('fingerprint') == fp:
                existing = e
                break
    if existing is not None:
        return {'event': _event_view(existing), 'deduped': True, 'counted': False, 'reason': 'duplicate_source'}
    # 第 9 阶段：离线导入/手动登记可以显式带上真实作答条件；缺失时不猜测（不出现在事件里）。
    condition_extra: dict[str, Any] = {}
    if _opt(body.get('difficulty'), 20):
        condition_extra['difficulty'] = _opt(body.get('difficulty'), 20)
    if isinstance(body.get('hintUsed'), bool):
        condition_extra['hintUsed'] = body['hintUsed']
    if _opt(body.get('questionType'), 20):
        condition_extra['questionType'] = _opt(body.get('questionType'), 20)
    doc = make_event(source_key, source, outcome, topic=topic, subject=subject, ref_id=ref_id, question_no=qno,
                     question=_opt(body.get('question'), 2000), answer=_opt(body.get('answer'), 2000),
                     self_report=self_report, attributed=attributed, source_complete=not missing, missing=missing,
                     fingerprint=fp, origin=str(body.get('origin') or ''), extra=condition_extra or None)
    if isinstance(body.get('verification'), str):
        doc['verification'] = body['verification'][:40]
    if isinstance(body.get('round'), int):
        doc['links']['round'] = body['round']
    existing = upsert_event(store, doc)
    deduped = existing.get('id') != source_key
    counted = existing.get('evidenceKind') == 'answer' and bool(existing.get('attributed')) and existing.get('status') == 'active'
    return {'event': _event_view(existing), 'deduped': deduped, 'counted': counted and not deduped,
            'attributed': bool(existing.get('attributed')), 'evidenceKind': existing.get('evidenceKind')}


def _event_hidden(store, event: Any) -> bool:
    """回收站/已彻底删除的来源（直接证据标记，或 links 指向的会话/回合）在证据列表中同样不可见。"""
    if not isinstance(event, dict):
        return False
    try:
        from .growth import _HiddenIndex
        return bool(_HiddenIndex(store).hidden(event))
    except Exception:
        try:
            from . import trash
            return bool(trash.is_hidden(store, K_EVENT, str(event.get('id') or ''), event))
        except Exception:
            return False


def _visible_events(store, events: list[dict[str, Any]]) -> list[dict[str, Any]]:
    return [e for e in events if not _event_hidden(store, e)]


def list_evidence(store, subject: str = '', topic: str = '', includeUnattributed: str = '1') -> dict[str, Any]:
    _require_student(store)
    try:
        reconcile(store)
    except Exception:
        pass
    items = store.list(K_EVENT)
    if subject:
        items = [e for e in items if e.get('subject') == subject]
    if topic:
        items = [e for e in items if e.get('topic') == topic]
    if includeUnattributed == '0':
        items = [e for e in items if e.get('attributed')]
    items = _visible_events(store, items)
    items.sort(key=lambda e: (str(e.get('createdAt') or ''), str(e.get('id'))), reverse=True)
    return {'items': [_event_view(e) for e in items], 'total': len(items)}


def _topic_stats(events: list[dict[str, Any]], override: dict | None = None) -> dict[str, dict[str, Any]]:
    table: dict[str, dict[str, Any]] = {}

    def ensure(subject: str, topic: str) -> dict[str, Any]:
        key = f'{subject}|{topic}'
        if key not in table:
            table[key] = {'subject': subject, 'topic': topic, 'answers': 0, 'correct': 0, 'partial': 0,
                          'wrong': 0, 'discussions': 0, 'selfReports': 0, 'views': 0, 'lastAt': ''}
        return table[key]

    for e in events:
        if not e.get('attributed') or e.get('status', 'active') != 'active':
            continue
        key = f"{e.get('subject') or ''}|{e.get('topic') or ''}"
        if key not in table:
            ensure(e.get('subject') or '', e.get('topic') or '')
        row = table[key]
        outcome = e.get('outcome')
        if override and e.get('id') == override.get('eventId'):
            outcome = override.get('outcome')
        kind = e.get('evidenceKind')
        if kind == 'self_report':
            row['selfReports'] += 1
        elif kind == 'discussion':
            row['discussions'] += 1
        elif kind == 'view':
            row['views'] += 1
        elif kind == 'answer':
            row['answers'] += 1
            if outcome in ('correct', 'partial', 'wrong'):
                row[outcome] += 1
        if str(e.get('createdAt') or '') > row['lastAt']:
            row['lastAt'] = str(e.get('createdAt') or '')
    return table


def _review_state(row: dict[str, Any]) -> str:
    if row['wrong'] > 0:
        return 'needs_review'
    if row['answers'] >= 3 and row['correct'] == row['answers']:
        return 'stable'
    if row['answers'] > 0:
        return 'practicing'
    return 'touched'


def evidence_summary(store) -> dict[str, Any]:
    _require_student(store)
    try:
        reconcile(store)
    except Exception:
        pass
    events = _visible_events(store, store.list(K_EVENT))
    table = _topic_stats(events)
    kinds = {'answer': 0, 'discussion': 0, 'self_report': 0, 'view': 0}
    for e in events:
        k = e.get('evidenceKind') or 'answer'
        kinds[k] = kinds.get(k, 0) + 1
    pending = sum(1 for e in events if e.get('status') == 'pending')
    incomplete = sum(1 for e in events if not e.get('sourceComplete', True))
    return {'total': len(events), 'attributed': sum(1 for e in events if e.get('attributed')),
            'unattributed': sum(1 for e in events if not e.get('attributed')),
            'kinds': kinds, 'topics': sorted(table.values(), key=lambda r: (r['subject'], r['topic'])),
            'pending': pending, 'incomplete': incomplete,
            'corrected': sum(1 for e in events if e.get('corrected')),
            'needsVerification': sum(1 for e in events if e.get('verification') == 'needs_verification'),
            'modelRequests': 0}


def _refund_topic_effect(store, event: dict[str, Any], new_outcome: str) -> dict[str, Any]:
    if event.get('outcome') == new_outcome:
        before = _topic_stats(store.list(K_EVENT)).get(f"{event.get('subject') or ''}|{event.get('topic') or ''}", {})
        after = before
        b_state = _review_state(before) if before else 'touched'
        a_state = b_state
        noop = True
    else:
        events = store.list(K_EVENT)
        before = _topic_stats(events).get(f"{event.get('subject') or ''}|{event.get('topic') or ''}", {})
        after = _topic_stats(events, {'eventId': event.get('id'), 'outcome': new_outcome}).get(
            f"{event.get('subject') or ''}|{event.get('topic') or ''}", {})
        b_state = _review_state(before) if before else 'touched'
        a_state = _review_state(after) if after else 'touched'
        noop = False
    return {'evidence': {'id': event.get('id'), 'source': event.get('source'), 'subject': event.get('subject') or '',
                         'topic': event.get('topic') or '', 'from': event.get('outcome'), 'to': new_outcome,
                         'question': event.get('question') or '', 'questionNo': event.get('questionNo'),
                         'refId': event.get('refId') or ''},
            'topic': {'subject': event.get('subject') or '', 'topic': event.get('topic') or '',
                      'before': before, 'after': after},
            'reviewQueue': [{'topic': event.get('topic') or '', 'stateBefore': b_state, 'stateAfter': a_state,
                             'changed': b_state != a_state,
                             'note': '只依据该题答案证据重新汇总；其他题目、自评与笔记不变。'}],
            'history': {'kept': True, 'otherEventsUnchanged': True,
                        'note': '更正仅修改这一条作答证据的结果，历史记录与个人笔记保留。'},
            'risk': {'topic': event.get('topic') or '', 'before': b_state, 'after': a_state},
            'suggestions': [{'text': '已按你的确认更正该题证据，并重新汇总该知识点。' if a_state == b_state else
                             f'该知识点复习状态将变为 {a_state}。'}],
            'modelRequests': 0, 'noop': noop}


# =========================================================================== 旧档案读取辅助
def _workspace(store):
    from ..workspace import Workspace
    return Workspace(store.root, getattr(store, '_salt', b''))


def _memory_entries(store) -> list[dict[str, Any]]:
    try:
        return [dict(e) for e in _workspace(store).load_memories()]
    except Exception:
        return []


def _coach( ):
    from .. import learning_coach
    return learning_coach


def _study():
    from .. import study
    return study


def _read_archive(store):
    st = _study()
    lc = _coach()
    try:
        data = st._read_archive_data(store.root)
        progress = data.get('progress') if isinstance(data.get('progress'), dict) else st._default_progress()
        mistakes = [m for m in data.get('mistakes', []) if isinstance(m, dict) and m.get('id')]
    except Exception:
        progress, mistakes = st._default_progress(), []
    try:
        state = lc._load_state(store.root)
    except Exception:
        state = lc._default_state()
    return progress, mistakes, state


def _active(rows: list[dict[str, Any]]) -> list[dict[str, Any]]:
    return [m for m in rows if not m.get('voided')]


# =========================================================================== 更正的预览 / 确认 / 拒绝
def _summary_text(event: dict[str, Any], new_outcome: str, mastery_after, safe: bool) -> list[dict[str, str]]:
    label = {'correct': '正确', 'partial': '部分正确', 'wrong': '错误'}
    bits = [f"原判断为「{label.get(event.get('outcome'), event.get('outcome'))}」，拟更正为「{label.get(new_outcome, new_outcome)}」。",
            '只更正这一次作答的证据；其他题目、自评、整理本笔记、原报告与已导出文件保持不变。']
    if not safe:
        bits.append('这条证据来自旧记录或历史已被压缩，无法安全重算掌握度：仅作标注待核实，不会按现值倒推旧分数。')
    return [{'text': ' '.join(bits)}]


def _memory_affected(store, event: dict[str, Any]) -> dict[str, Any]:
    entries = _memory_entries(store)
    event_id = str(event.get('id'))
    linked_found: list[dict[str, Any]] = []
    legacy_unknown: list[dict[str, Any]] = []
    remaining: list[dict[str, Any]] = []
    topic = str(event.get('topic') or '')
    for entry in entries:
        refs = entry.get('refs') if isinstance(entry.get('refs'), list) else []
        if event_id in refs:
            after_refs = [r for r in refs if r != event_id]
            linked_found.append({'id': entry.get('id'), 'content': entry.get('content'),
                                 'subject': entry.get('subject'), 'source': entry.get('source'),
                                 'before': '计入此证据', 'after': '保留（还有其他证据）' if after_refs else '移除',
                                 'remainingRefs': len(after_refs)})
            if after_refs:
                remaining.append({**entry, 'refs': after_refs})
        elif (not refs and entry.get('kind') == 'weakness' and topic
              and (entry.get('subject') == topic or topic in str(entry.get('content') or ''))):
            legacy_unknown.append({'id': entry.get('id'), 'content': entry.get('content'),
                                   'subject': entry.get('subject'),
                                   'note': '旧薄弱点记忆没有来源标识，无法确认是否只来自这次作答；保留原记录待核实。'})
    return {'linked': linked_found, 'removed': [e for e in linked_found if e['after'] == '移除'],
            'kept': remaining, 'legacyUnknown': legacy_unknown,
            'pendingVerification': [legacy_unknown[0]['note']] if legacy_unknown else []}


def _snapshot(store, event: dict[str, Any]) -> str:
    event_id = str(event.get('id'))
    ledger = _get_ledger(store)
    topic_state = ledger['topics'].get(str(event.get('topic') or ''))
    progress, mistakes, state = _read_archive(store)
    topic = str(event.get('topic') or '')
    linked_ids = [str(x) for x in ((event.get('links') or {}).get('mistakeIds') or [])]
    rows = [m for m in mistakes if m.get('id') in linked_ids]
    entries = []
    for entry in _memory_entries(store):
        refs = entry.get('refs') if isinstance(entry.get('refs'), list) else []
        if event_id in refs:
            entries.append([entry.get('id'), entry.get('updatedAt'), entry.get('content')])
    topic_events = sorted(([e.get('id'), e.get('outcome'), e.get('corrected'), e.get('updatedAt')]
                           for e in store.list(K_EVENT)
                           if e.get('topic') == topic and e.get('subject') == event.get('subject')))
    return _digest({
        'event': [event.get('outcome'), event.get('corrected'), event.get('updatedAt'), event.get('links')],
        'ledger': topic_state, 'progress': (progress.get('mastery') or {}).get(topic),
        'history': (state.get('masteryHistory') or {}).get(topic),
        'reviews': {k: v for k, v in (state.get('reviews') or {}).items() if k in linked_ids},
        'mistakes': [[r.get('id'), r.get('stage'), r.get('next_review'), r.get('voided'), r.get('origin')] for r in rows],
        'memory': entries, 'topicEvents': topic_events,
        'corrections': [[c.get('id'), c.get('status'), c.get('to')] for c in store.list(K_CORRECTION)
                        if c.get('eventId') == event_id],
    })


def preview_correction(store, body: Any) -> dict[str, Any]:
    """只读预览受影响记录：不写任何档案、不调用模型，返回基于当前数据的 version 供确认校验。"""
    _require_student(store)
    body = require_dict(body)
    event = _get_event(store, body.get('eventId'))
    if _event_hidden(store, event):
        raise Round2NotFound('未找到这条学习证据。')
    new_outcome = require_choice(body.get('correctOutcome') or body.get('correctedOutcome'), ANSWER_OUTCOMES)
    reason = require_choice(body.get('reason') or 'misjudged', CORRECTIVE)
    override = body.get('override') is True
    if event.get('evidenceKind') != 'answer':
        raise Round2Invalid('只有作答类证据可以更正对错；讨论、浏览与自评不参与对错汇总。')
    if event.get('status') == 'pending':
        effect = _refund_topic_effect(store, event, new_outcome)
        effect.update({'verification': ['这条证据的旧记录写入尚未确认（处理中），暂不能更正；请先重试/对账。'],
                       'mastery': None, 'mistakes': [], 'weaknesses': {'linked': [], 'legacyUnknown': []}})
        return {'preview': effect, 'writes': False, 'reason': reason, 'override': override,
                'version': _snapshot(store, event), 'modelRequests': 0}
    effect = _refund_topic_effect(store, event, new_outcome)
    noop = bool(effect.get('noop'))
    topic = str(event.get('topic') or '')
    ledger = _get_ledger(store)
    topic_state = ledger['topics'].get(topic)
    progress, mistakes, state = _read_archive(store)
    lc = _coach()
    today = lc._today(None)
    verification: list[str] = []
    # ---- 错题档案
    linked_ids = [str(x) for x in ((event.get('links') or {}).get('mistakeIds') or [])]
    linked_rows = [m for m in mistakes if m.get('id') in linked_ids]
    mistake_effects = []
    removed_mistake_ids = set()
    for row in linked_rows:
        will_void = new_outcome == 'correct'
        mistake_effects.append({'id': row.get('id'), 'title': (row.get('topic') or '')[:60], 'topic': row.get('topic') or '',
                                'question': (row.get('question') or '')[:120],
                                'action': 'exclude' if will_void else 'keep',
                                'statusBefore': '已作废' if row.get('voided') else '在错题本/复习队列',
                                'statusAfter': '已作废（保留原记录可读，不再计入复习队列）' if will_void else '保持原样'})
        if will_void and not row.get('voided'):
            removed_mistake_ids.add(str(row.get('id')))
    # ---- 掌握度账本重算（只读模拟）
    mastery_before = (progress.get('mastery') or {}).get(topic)
    mastery_after = mastery_before
    history_before = [dict(p) for p in lc._history(state, topic)]
    history_after = history_before
    safe = False
    if topic_state is not None:
        events_map = {str(e.get('id')): e for e in store.list(K_EVENT)}
        override_arg = None if noop else {'eventId': str(event.get('id')), 'outcome': new_outcome}
        state_before = lc._load_state(store.root)
        recomputed_before = recompute_topic(copy.deepcopy(topic_state), events_map)
        current_value = (progress.get('mastery') or {}).get(topic)
        # 账本完整时 current 应与重放一致；不一致说明档案被外部改过/历史被压缩 → 不可安全重算
        safe = bool(recomputed_before.get('safe')) and (
            current_value is None and recomputed_before.get('value') is None
            or (isinstance(current_value, (int, float)) and isinstance(recomputed_before.get('value'), (int, float))
                and abs(float(current_value) - float(recomputed_before['value'])) <= 0.011))
        if not safe:
            verification.append('掌握度历史/账本不完整（可能已压缩或被外部修改），不会按现值倒推旧分数，只标记待核实。')
        elif not noop:
            after = recompute_topic(copy.deepcopy(topic_state), events_map, override_arg)
            mastery_after = after.get('value')
            history_after = after.get('history') or []
            if not after.get('safe'):
                safe = False
                verification.append('剩余可验证观测不足，掌握度保留待核实。')
    elif not event.get('corrected'):
        verification.append('该证据来自已压缩/旧记录，缺少逐条掌握度观测；不重算旧分数，只标记待核实。')
    # ---- 复习队列 / 风险 / 建议模拟
    progress_after = copy.deepcopy(progress)
    state_after = copy.deepcopy(state)
    if isinstance(mastery_after, (int, float)):
        progress_after.setdefault('mastery', {})[topic] = mastery_after
    elif safe:
        (progress_after.get('mastery') or {}).pop(topic, None)
    if safe and history_after is not None and topic:
        if history_after:
            state_after.setdefault('masteryHistory', {})[topic] = history_after
        else:
            (state_after.get('masteryHistory') or {}).pop(topic, None)
        # The corrected progress value is authoritative; update the synced memory anchor so the
        # next read does not mistake our own correction for a second external observation.
        memory = (state_after.get('knowledge') or {}).get(topic)
        if isinstance(memory, dict) and isinstance(mastery_after, (int, float)):
            memory['lastMastery'] = mastery_after
    if isinstance(state_after.get('reviews'), dict):
        for mid in removed_mistake_ids:
            state_after['reviews'].pop(mid, None)
    mistakes_after = []
    for row in mistakes:
        if row.get('id') in removed_mistake_ids:
            continue
        mistakes_after.append(row)
    queue_before = lc.review_queue_from(state, progress, mistakes, today).get('items', [])
    queue_after = lc.review_queue_from(state_after, progress_after, _active(mistakes_after), today).get('items', [])
    before_ids = {i.get('id') for i in queue_before}
    after_ids = {i.get('id') for i in queue_after}
    try:
        risk_before_rows = lc._risk_rows(progress, state, mistakes, today)
        risk_after_rows = lc._risk_rows(progress_after, state_after, _active(mistakes_after), today)
        rb = next((r for r in risk_before_rows if r.get('knowledge') == topic), None)
        ra = next((r for r in risk_after_rows if r.get('knowledge') == topic), None)
        insight_before = lc._insight(progress, state, mistakes, today)
        insight_after = lc._insight(progress_after, state_after, _active(mistakes_after), today)
    except Exception:
        rb = ra = None
        insight_before = insight_after = ''
    memory = _memory_affected(store, event)
    verification.extend(memory.get('pendingVerification') or [])
    effect.update({
        'noop': noop,
        'mastery': {'topic': topic, 'before': mastery_before, 'after': mastery_after, 'safe': bool(safe),
                    'note': '按剩余可验证观测重放；不是按现值倒推。' if safe else '待核实'},
        'history': {**effect.get('history', {}),
                    'topic': topic, 'before': history_before, 'after': history_after, 'recomputed': bool(safe),
                    'safe': bool(safe), 'otherEventsUnchanged': True, 'kept': True,
                    'note': '只重算该知识点的掌握度历史；其他知识点历史保持原样。'
                            if safe else '历史不足，只标记待核实，不重写旧历史。'},
        'mistakes': mistake_effects,
        'weaknesses': memory,
        'realReviewQueue': {
            'removed': [{'id': i.get('id'), 'title': i.get('title'), 'kind': i.get('kind'),
                         'reason': '该题的错题记录已作废，不再计入复习队列'} for i in queue_before
                        if i.get('id') not in after_ids],
            'changed': [{'id': i.get('id'), 'title': i.get('title'),
                         'before': next((b for b in queue_before if b.get('id') == i.get('id')), {}),
                         'after': i} for i in queue_after if i.get('id') in before_ids],
            'added': [{'id': i.get('id'), 'title': i.get('title')} for i in queue_after if i.get('id') not in before_ids],
        },
        'risk': {**effect.get('risk', {}),
                 'scoreBefore': (rb or {}).get('risk'), 'scoreAfter': (ra or {}).get('risk'),
                 'levelBefore': (rb or {}).get('level'), 'levelAfter': (ra or {}).get('level'),
                 'retentionBefore': (rb or {}).get('retention'), 'retentionAfter': (ra or {}).get('retention'),
                 'reasonBefore': (rb or {}).get('reason') or '', 'reasonAfter': (ra or {}).get('reason') or ''},
        'suggestions': _summary_text(event, new_outcome, mastery_after, safe) + [
            {'text': f"学习教练洞察将变为：{insight_after}"}] if insight_after else _summary_text(event, new_outcome, mastery_after, safe),
        'insight': {'before': insight_before, 'after': insight_after},
        'verification': verification,
        'version': _snapshot(store, event),
        'modelRequests': 0,
    })
    return {'preview': effect, 'writes': False, 'reason': reason, 'override': override,
            'version': _snapshot(store, event), 'modelRequests': 0}


def _save_correction(store, corr: dict[str, Any]) -> None:
    with store.transaction():
        store.put(K_CORRECTION, corr['id'], corr)


def _apply_correction_steps(store, corr: dict[str, Any]) -> list[str]:
    """按固定步骤补齐更正；每步幂等，可从中断处继续。返回仍失败的步骤。"""
    from .. import study
    lc = _coach()
    root = store.root
    event_id = corr['eventId']
    event = store.get(K_EVENT, event_id)
    if not isinstance(event, dict):
        return ['event']
    new_outcome = corr['to']
    steps: list[str] = []
    # 1. 证据本身
    try:
        if not (event.get('corrected') and event.get('outcome') == new_outcome):
            with store.transaction():
                fresh = store.get(K_EVENT, event_id) or event
                fresh = dict(fresh)
                if not fresh.get('corrected'):
                    fresh['originalOutcome'] = fresh.get('outcome') or ''
                fresh['outcome'] = new_outcome
                fresh['corrected'] = True
                fresh['correctionReason'] = corr.get('reason') or 'misjudged'
                fresh['correctedAt'] = corr.get('confirmedAt') or _now()
                fresh['updatedAt'] = _now()
                store.put(K_EVENT, event_id, fresh)
            event = store.get(K_EVENT, event_id) or event
        corr.setdefault('appliedSteps', []).append('event') if 'event' not in corr.setdefault('appliedSteps', []) else None
    except Exception:
        steps.append('event')
    # 2. 错题档案：仅把选定且新的结果为正确的错题作废（保留原文可读）
    try:
        linked_ids = [str(x) for x in ((event.get('links') or {}).get('mistakeIds') or [])]
        if new_outcome == 'correct':
            for mid in linked_ids:
                study.void_mistake(root, mid, event_id, corr['id'], corr.get('confirmedAt') or _now())
        if 'mistakes' not in corr.setdefault('appliedSteps', []):
            corr['appliedSteps'].append('mistakes')
    except Exception:
        steps.append('mistakes')
    # 3. 掌握度 + 历史 + 复习安排 + 计划（同一 state.json 原子写）
    try:
        topic = str(event.get('topic') or '')
        ledger = _get_ledger(store)
        topic_state = ledger['topics'].get(topic)
        events_map = {str(e.get('id')): e for e in store.list(K_EVENT)}
        progress, mistakes, state = _read_archive(store)
        value_after = None
        history_after = None
        safe = False
        if topic_state is not None:
            after = recompute_topic(copy.deepcopy(topic_state), events_map,
                                    correction_id=corr.get('id') or '',
                                    corrected_at=corr.get('confirmedAt') or '')
            if after.get('safe'):
                safe = True
                value_after = after.get('value')
                history_after = after.get('history') or []
        if safe:
            # The corrected observation in the replayed upstream history already carries the
            # audit marker (correctionId/correctedEventId); do not append a second legacy point
            # here, which would overwrite the model's cumulative confidence on replay.
            study.apply_mastery_recompute(root, {topic: value_after})
            if history_after:
                state.setdefault('masteryHistory', {})[topic] = history_after
            else:
                (state.get('masteryHistory') or {}).pop(topic, None)
            memory = (state.get('knowledge') or {}).get(topic)
            if isinstance(memory, dict) and isinstance(value_after, (int, float)):
                memory['lastMastery'] = value_after
            if isinstance(state.get('reviews'), dict):
                for mid in [str(x) for x in ((event.get('links') or {}).get('mistakeIds') or [])]:
                    if new_outcome == 'correct':
                        state['reviews'].pop(mid, None)
            # 计划/建议：若当天计划引用了该错题或该知识点，则按剩余证据重算当天计划（保留已完成的同 id 任务状态）
            plan = state.get('plan')
            affected = False
            if isinstance(plan, dict) and isinstance(plan.get('tasks'), list):
                for task in plan['tasks']:
                    if topic and (task.get('knowledge') == topic or any(
                            str(x) in {str(y) for y in ((event.get('links') or {}).get('mistakeIds') or [])}
                            for x in task.get('mistakeIds') or [])):
                        affected = True
            if affected:
                done_ids = {t.get('id') for t in plan.get('tasks', []) if t.get('status') == 'done'}
                fresh_plan = lc._generate_plan(state, progress, _active(mistakes), lc._today(None),
                                               plan.get('minutes') or lc.DEFAULT_MINUTES)
                for task in fresh_plan.get('tasks', []):
                    if task.get('id') in done_ids:
                        task['status'] = 'done'
                state['plan'] = fresh_plan
            lc._save_state(root, state, None)
            if 'mastery' not in corr.setdefault('appliedSteps', []):
                corr['appliedSteps'].append('mastery')
            corr['masteryAfter'] = value_after
            corr['pendingVerification'] = []
        else:
            # 不能安全重算：只登记待核实，不动掌握度/历史
            with store.transaction():
                doc = _get_ledger(store)
                doc['pendingTopics'][topic or '未分类'] = {
                    'eventId': event_id, 'correctionId': corr['id'], 'at': _now(),
                    'reason': '历史已被压缩或缺少可验证的逐条观测，不按现值倒推旧分数。'}
                store.put(K_LEDGER, 'state', doc)
            corr['pendingVerification'] = ['掌握度历史不足，已标记待核实（未改动旧掌握度/历史）。']
            if 'verification' not in corr.setdefault('appliedSteps', []):
                corr['appliedSteps'].append('verification')
    except Exception:
        steps.append('mastery')
    # 4. 可定位的学习记忆：从 refs 移除该证据；无剩余证据且为本系统自动生成的薄弱点才移除
    try:
        ws = _workspace(store)
        for entry in list(ws.load_memories()):
            refs = entry.get('refs') if isinstance(entry.get('refs'), list) else []
            if event_id not in refs:
                continue
            after_refs = [r for r in refs if r != event_id]
            if after_refs:
                updated = dict(entry)
                updated['refs'] = after_refs
                updated['updatedAt'] = _now()
                ws.update_memory(updated)
            elif entry.get('source') in ('作业点评', '练习诊断') and entry.get('kind') == 'weakness':
                ws.delete_memory(entry['id'])
        if 'memory' not in corr.setdefault('appliedSteps', []):
            corr['appliedSteps'].append('memory')
    except Exception as err:
        corr.setdefault('errors', {})['memory'] = type(err).__name__
        steps.append('memory')
    for name in ('errors',):
        if not corr.get(name):
            corr.pop(name, None)
    return steps


def confirm_correction(store, body: Any) -> dict[str, Any]:
    """学生确认更正：校验本人、版本、唯一 requestId，只改选定证据，幂等且可从中断处恢复。"""
    _require_student(store)
    body = require_dict(body)
    event_id = require_id(body.get('eventId'), name='eventId')
    new_outcome = require_choice(body.get('correctOutcome') or body.get('correctedOutcome'), ANSWER_OUTCOMES)
    reason = require_choice(body.get('reason') or 'misjudged', CORRECTIVE)
    note = _opt(body.get('note'), 500)
    request_id = body.get('requestId')
    if not isinstance(request_id, str) or not REQUEST_RE.match(request_id):
        raise Round2Invalid('缺少本次确认的唯一请求标识（requestId）。')
    version = body.get('version')
    if not isinstance(version, str) or len(version) < 16:
        raise Round2Invalid('请先查看受影响记录预览，再确认更正。')
    req_key = 'req:' + request_id
    previous_req = store.get(K_REQUEST, req_key)
    if isinstance(previous_req, dict):
        if previous_req.get('eventId') != event_id or previous_req.get('to') != new_outcome:
            raise Round2Conflict('这个请求标识已用于另一次更正，请重新预览后再确认。')
        saved = previous_req.get('response') if isinstance(previous_req.get('response'), dict) else {}
        out = dict(saved)
        out['alreadyConfirmed'] = True
        out['written'] = False
        out['replayed'] = True
        return out
    event = _get_event(store, event_id)
    if event.get('evidenceKind') != 'answer':
        raise Round2Invalid('只有作答类证据可以更正对错。')
    if event.get('status') == 'pending':
        raise Round2Conflict('这条证据的旧记录写入尚未确认，暂时不能更正。')
    for c in store.list(K_CORRECTION):
        if c.get('eventId') == event_id and c.get('status') == 'confirmed' and c.get('to') == new_outcome \
                and isinstance(c.get('id'), str) and c['id'].startswith('corr_'):
            duplicate = {'correction': copy.deepcopy(c), 'event': _event_view(event), 'alreadyConfirmed': True,
                         'written': False, 'applied': [], 'modelRequests': 0}
            return duplicate
    if event.get('outcome') == new_outcome and not event.get('corrected'):
        return {'correction': None, 'event': _event_view(event), 'alreadyConfirmed': True, 'written': False,
                'applied': [], 'noop': True, 'modelRequests': 0}
    current_version = _snapshot(store, event)
    if version != current_version:
        raise Round2Conflict('预览后学习记录已经变化，请重新查看受影响记录再确认。')
    # 这条证据已被学生确认更正：引用它的旧待办账本操作立即作废，之后的重放/对账不能复活旧观测
    try:
        drop_pending_ops(store, [event_id])
    except Exception:
        pass
    # 已有同一证据的未完成更正：继续它（重试 requestId 即使不同也复用，防止重复）
    pending = next((c for c in store.list(K_CORRECTION)
                    if c.get('eventId') == event_id and c.get('to') == new_outcome
                    and c.get('status') == 'pending' and str(c.get('id', '')).startswith('corr_')), None)
    stamp = _now()
    if pending is not None:
        corr = pending
    else:
        corr = {'id': new_id('corr'), 'eventId': event_id, 'reason': reason, 'note': note,
                'from': event.get('outcome'), 'to': new_outcome, 'status': 'pending',
                'requestId': request_id, 'version': version,
                'effect': {}, 'appliedSteps': [], 'createdAt': stamp, 'confirmedAt': stamp}
    if 'effect' not in corr or not corr.get('effect'):
        try:
            corr['effect'] = preview_correction(store, {'eventId': event_id, 'correctOutcome': new_outcome,
                                                         'reason': reason}).get('preview', {})
        except Exception:
            corr['effect'] = {}
    _save_correction(store, corr)
    failed = _apply_correction_steps(store, corr)
    corr['pendingSteps'] = failed
    corr['status'] = 'confirmed' if not failed else 'pending'
    corr['updatedAt'] = _now()
    _save_correction(store, corr)
    fresh = store.get(K_EVENT, event_id) or event
    response: dict[str, Any] = {
        'correction': copy.deepcopy(corr), 'event': _event_view(fresh),
        'alreadyConfirmed': False, 'written': len(corr.get('appliedSteps') or []) > 0,
        'applied': [{'eventId': event_id, 'from': corr.get('from'), 'to': new_outcome}],
        'effect': corr.get('effect') or {},
        'onlyAffectedEvent': True, 'modelRequests': 0,
        'processing': bool(failed), 'pendingSteps': failed,
        'pendingVerification': corr.get('pendingVerification') or [],
        'masteryAfter': corr.get('masteryAfter'),
    }
    if failed:
        response['message'] = '更正处理中：其它记录已确认，剩余步骤会在重试或下次对账时继续完成。'
    with store.transaction():
        store.put(K_REQUEST, req_key, {'eventId': event_id, 'to': new_outcome, 'requestId': request_id,
                                       'status': corr['status'], 'at': _now(), 'response': response})
    return response


def reject_correction(store, body: Any) -> dict[str, Any]:
    """学生选择「暂时保留」：不写任何数据、不改变任何证据。"""
    _require_student(store)
    body = require_dict(body)
    event = _get_event(store, body.get('eventId'))
    return {'rejected': True, 'written': False, 'event': _event_view(event), 'evidenceChanged': False,
            'modelRequests': 0}


def resume_corrections(store) -> int:
    done = 0
    for corr in store.list(K_CORRECTION):
        if not isinstance(corr, dict) or corr.get('status') != 'pending':
            continue
        if not str(corr.get('id') or '').startswith('corr_'):
            continue
        try:
            failed = _apply_correction_steps(store, corr)
            corr['pendingSteps'] = failed
            corr['status'] = 'confirmed' if not failed else 'pending'
            corr['updatedAt'] = _now()
            _save_correction(store, corr)
            if not failed:
                done += 1
        except Exception:
            continue
    return done


# =========================================================================== 对账（重启/失败恢复）
def _round_exists(root, number: Any) -> bool:
    if not isinstance(number, int):
        return False
    path = Path(root) / 'workspaces' / 'student' / 'learning.sqlite3'
    if not path.exists():
        return False
    try:
        with sqlite3.connect(str(path)) as db:
            return db.execute('SELECT 1 FROM rounds WHERE n=?', (number,)).fetchone() is not None
    except sqlite3.Error:
        return False


def _graded_rounds(store) -> list[dict[str, Any]]:
    """安全读取旧学习库中的评分轮（DPAPI，与学习档案同一熵）；读失败返回空，不重建。"""
    path = Path(store.root) / 'workspaces' / 'student' / 'learning.sqlite3'
    if not path.exists():
        return []
    try:
        from ..workspace import Workspace
        ws = Workspace(store.root, store._salt)
        with ws._open() as db:
            rows, _ = ws._rounds(db, 10 ** 9, 5000)
        return [r for r in rows if isinstance(r, dict)]
    except Exception:
        return []


def _topic_subject(lc, topic: str) -> str:
    try:
        name = lc.resolve_concept(topic) or topic
        concept = lc._CONCEPTS.get(name)
        return concept.subject if concept is not None else ''
    except Exception:
        return ''


def _backfill_archive(store) -> dict[str, int]:
    """旧档案已成功、证据却没登记（store 当时不可用/旧副本）时，从带稳定标识的旧记录安全回填。

    只用精确来源：评分轮次号、错题 origin、state 中已完成的变式/复测/复习记录；不按题干或
    日期近似归并。回填的事件不伪造掌握度账本操作（缺失的观测只能让更正标“待核实”）。
    """
    result = {'events': 0, 'ledger': 0}
    try:
        progress, mistakes, state = _read_archive(store)
    except Exception:
        return result
    try:
        lc = _coach()
    except Exception:
        return result
    rows = store.list(K_EVENT)
    existing = {str(e.get('id')) for e in rows if isinstance(e, dict)}
    fingerprints = {str(e.get('fingerprint')) for e in rows if e.get('fingerprint')}
    fresh: list[dict[str, Any]] = []

    def add(doc: dict[str, Any] | None) -> None:
        if not isinstance(doc, dict):
            return
        eid = str(doc.get('id') or '')
        if not eid or eid in existing:
            return
        fp = str(doc.get('fingerprint') or '')
        if fp and fp in fingerprints:
            return
        doc['status'] = 'active'
        fresh.append(doc)
        existing.add(eid)
        if fp:
            fingerprints.add(fp)

    # 1) 评分轮：与 grading_docs 完全相同的来源标识（轮次 + 题序）
    try:
        from types import SimpleNamespace
        for row in _graded_rounds(store):
            number = row.get('number')
            if not isinstance(number, int) or number < 1:
                continue
            grade = SimpleNamespace(score=row.get('score'), topics=list(row.get('topics') or []),
                                    mistakes=list(row.get('mistakes') or []))
            for doc in grading_docs(number, grade):
                add(doc)
    except Exception:
        pass

    # 2) 带 origin 的错题（practice / grading）但证据缺失
    try:
        for row in _active(mistakes):
            origin = str(row.get('origin') or '')
            if not origin or origin in existing:
                continue
            topic = _opt(row.get('topic'), 120)
            question = _opt(row.get('question'), 2000)
            answer = _opt(row.get('my_answer'), 2000)
            match = re.match(r'^practice:(.+):q(\d+)$', origin)
            if match:
                ref, qid = match.group(1), int(match.group(2))
                doc = make_event(origin[:96], 'practice', 'wrong', topic=topic, subject=_topic_subject(lc, topic),
                                 ref_id=ref, question_no=qid, question=question, answer=answer,
                                 source_complete=False, missing=['questionMeta'], evidence_kind='answer',
                                 origin='practice_recovered',
                                 links={'runId': ref, 'questionNo': qid, 'mistakeIds': [row.get('id')],
                                        'recovered': True})
                doc['verification'] = 'needs_verification'
                add(doc)
                continue
            match = re.match(r'^grading:(\d+):(item:(\d+)|round)$', origin)
            if match:
                number = int(match.group(1))
                index = int(match.group(3)) if match.group(3) else None
                parts = [p.strip() for p in re.split(r'[、,，]', topic) if p.strip()]
                known = parts[0] if len(parts) == 1 and (parts[0] in lc._CONCEPTS or lc.resolve_concept(parts[0]) == parts[0]) else ''
                doc = make_event(origin[:96], 'grading', 'wrong', topic=known,
                                 subject=_topic_subject(lc, known), ref_id=str(number), question_no=None,
                                 question=question, answer='', attributed=bool(known),
                                 source_complete=bool(known), missing=[] if known else ['topic'],
                                 evidence_kind='answer', origin='grading_recovered',
                                 links={'round': number, 'itemIndex': index, 'mistakeIds': [row.get('id')],
                                        'recovered': True})
                doc['verification'] = 'needs_verification'
                add(doc)
    except Exception:
        pass

    # 3) state：已完成的变式训练 / 阶段复测 / 今日复习
    try:
        for session in state.get('variantSessions') or []:
            if not isinstance(session, dict) or session.get('status') != 'done':
                continue
            results = session.get('results') if isinstance(session.get('results'), list) else []
            knowledge = str(session.get('knowledge') or '')
            docs, _ = variant_docs(session, results, subject=_topic_subject(lc, knowledge), mastery_before=None,
                                   observation=0.0, day=str(session.get('date') or '')[:10])
            for doc in docs:
                add(doc)
        for retest in state.get('retests') or []:
            if not isinstance(retest, dict) or retest.get('status') != 'done':
                continue
            results = retest.get('results') if isinstance(retest.get('results'), list) else []
            subjects = {str(r.get('knowledge') or ''): _topic_subject(lc, str(r.get('knowledge') or ''))
                        for r in results if isinstance(r, dict)}
            docs, _ = retest_docs(retest, results, knowledge_subjects=subjects, mastery_before={},
                                  day=str(retest.get('date') or '')[:10])
            for doc in docs:
                add(doc)
        for item_id, entry in (state.get('reviews') or {}).items():
            if not isinstance(entry, dict):
                continue
            day = str(entry.get('lastReview') or '')[:10]
            rating = str(entry.get('lastResult') or '')
            if not day or rating not in ('again', 'hard', 'good', 'easy'):
                continue
            knowledge = str(entry.get('knowledge') or '')
            doc, _ = review_event(str(item_id), rating, knowledge, _topic_subject(lc, knowledge), day,
                                  mastery_before=None,
                                  score={'again': 0.2, 'hard': 0.5, 'good': 0.8, 'easy': 1.0}[rating],
                                  mistake_id=str(entry.get('mistakeId') or (item_id if str(item_id).startswith('mistake:') else '')))
            add(doc)
    except Exception:
        pass

    if fresh:
        try:
            with store.transaction():
                for doc in fresh:
                    store.put(K_EVENT, str(doc['id']), doc)
            result['events'] = len(fresh)
        except Exception:
            result['events'] = 0
    return result


def _apply_pending_ops(store) -> int:
    """旧档案已确认（事件 active）的待应用账本操作：幂等应用；引用已更正证据的旧待办直接作废。"""
    applied = 0
    events = {str(e.get('id')): e for e in store.list(K_EVENT) if isinstance(e, dict)}
    for pending in store.list(K_PENDING_OP):
        if not isinstance(pending, dict):
            continue
        op = pending.get('op') if isinstance(pending.get('op'), dict) else None
        if not isinstance(op, dict):
            continue
        ids = [str(i) for i in op.get('eventIds') or [] if isinstance(i, str)]
        if not ids:
            # 无逐题证据的“学习新知识”观测：只有旧 state 的掌握历史里确有本次记录才应用。
            try:
                _progress, _mistakes, archive_state = _read_archive(store)
                points = (archive_state.get('masteryHistory') or {}).get(str(op.get('topic') or '')) or []
                confirmed = any(isinstance(p, dict) and p.get('source') == op.get('source')
                                and p.get('date') == op.get('date') for p in points)
            except Exception:
                confirmed = False
            if not confirmed:
                continue
        evs = [events.get(i) for i in ids]
        if any(not isinstance(ev, dict) or ev.get('status') != 'active' for ev in evs):
            continue
        if any(ev.get('corrected') for ev in evs):
            # 学生已确认更正：旧观测作废，重放/重启/旧副本都不能让它复活
            with store.transaction():
                store.delete(K_PENDING_OP, str(pending.get('id')))
            continue
        try:
            if apply_ledger_op(store, op):
                applied += 1
        except Exception:
            continue
        with store.transaction():
            store.delete(K_PENDING_OP, str(pending.get('id')))
    return applied


def legacy_scan(store) -> int:
    """把旧错题 Markdown 中没有 origin 的记录登记为“来源不完整/待核实”，不归因、不计入统计。"""
    root = store.root
    st = _study()
    try:
        rows = st._read_mistakes(st.archive_root(root) / 'mistakes')
    except Exception:
        return 0
    added = 0
    for row in rows:
        origin = str(row.get('origin') or '')
        if origin:
            # 有来源标识却缺证据：由对账回填负责；这里不重复造事件
            continue
        key = f"mistake-legacy:{row.get('id')}:{row.get('date') or ''}"[:96]
        if store.get(K_EVENT, key) is not None:
            continue
        doc = make_event(key, 'mistake', 'wrong', topic=row.get('topic') or '', question=row.get('question') or '',
                         answer=row.get('my_answer') or '', ref_id=f"mistake:{row.get('id')}",
                         attributed=False, source_complete=False, missing=['origin'],
                         evidence_kind='answer', origin='legacy_mistake',
                         extra={'links': {'mistakeIds': [row.get('id')]}})
        doc['verification'] = 'needs_verification'
        doc['legacy'] = True
        upsert_event(store, doc)
        added += 1
    return added


def reconcile(store) -> dict[str, int]:
    """幂等对账：确认 pending 事件 → 回填带稳定标识的旧记录 → 应用待办账本操作 → 旧错题登记 → 继续更正。"""
    result = {'events': 0, 'pending': 0, 'ledger': 0, 'activated': 0, 'legacy': 0, 'corrections': 0, 'backfilled': 0}
    # pending 事件：检查旧记录是否已落下（只按稳定来源标识确认，不按题干/日期近似）
    try:
        progress, mistakes, state = _read_archive(store)
        origins = {str(m.get('origin')) for m in mistakes if m.get('origin')}
        sessions = {str(s.get('id')): s for s in state.get('variantSessions', []) if isinstance(s, dict)}
        retests = {str(r.get('id')): r for r in state.get('retests', []) if isinstance(r, dict)}
        for event in store.list(K_EVENT):
            if event.get('status') != 'pending':
                continue
            result['pending'] += 1
            confirmed = False
            links = event.get('links') or {}
            source = event.get('source')
            if str(event.get('id')) in origins:
                confirmed = True
            elif source == 'chat':
                # 讨论类证据在回复成功生成后登记：仅“接触”记录，不计入掌握/薄弱；确认它。
                confirmed = True
            elif source == 'review':
                entry = (state.get('reviews') or {}).get(str(links.get('mistakeId') or '')) or \
                        (state.get('knowledge') or {}).get(str(event.get('topic') or ''))
                confirmed = isinstance(entry, dict) and entry.get('lastReview') == str(links.get('date') or event.get('eventDate') or '')
            elif source == 'variant':
                ses = sessions.get(str(event.get('refId') or ''))
                confirmed = isinstance(ses, dict) and ses.get('status') == 'done'
            elif source == 'retest':
                rt = retests.get(str(event.get('refId') or ''))
                confirmed = isinstance(rt, dict) and rt.get('status') == 'done'
            elif source == 'grading':
                confirmed = _round_exists(store.root, links.get('round'))
            if confirmed:
                with store.transaction():
                    fresh = dict(store.get(K_EVENT, event['id']) or event)
                    fresh['status'] = 'active'
                    fresh['updatedAt'] = _now()
                    store.put(K_EVENT, fresh['id'], fresh)
                result['activated'] += 1
    except Exception:
        pass
    try:
        result.update(_backfill_archive(store))
    except Exception:
        pass
    try:
        result['ledger'] = _apply_pending_ops(store)
    except Exception:
        pass
    try:
        result['legacy'] = legacy_scan(store)
    except Exception:
        pass
    try:
        result['corrections'] = resume_corrections(store)
    except Exception:
        pass
    return result


# =========================================================================== 模型追问候选更正（白名单）
_CANDIDATE_FIELDS = {'action', 'questionNo', 'to', 'reason', 'basis'}
_CANDIDATE_ACTIONS = ('correct_evidence',)


def validate_candidate(raw: Any) -> dict[str, Any] | None:
    """只接受白名单操作类型与字段；自由文本指令一律不执行。"""
    if not isinstance(raw, dict):
        return None
    if set(raw.keys()) - _CANDIDATE_FIELDS:
        return None
    if raw.get('action') != 'correct_evidence':
        return None
    qno = raw.get('questionNo')
    if isinstance(qno, bool) or not isinstance(qno, int) or not 1 <= qno <= 200:
        return None
    to = raw.get('to')
    if to not in ANSWER_OUTCOMES:
        return None
    reason = raw.get('reason') or 'misjudged'
    if reason not in CORRECTIVE:
        return None
    basis = raw.get('basis') if isinstance(raw.get('basis'), str) else ''
    basis = basis.strip()[:800]
    if re.search(r'FINEDU_', basis, re.I):
        return None
    return {'action': 'correct_evidence', 'questionNo': qno, 'to': to, 'reason': reason, 'basis': basis}


def register_candidates(store, *, candidates: list, turn_id: str = '', target_turn_id: str = '',
                        quote: str = '') -> list[dict[str, Any]]:
    """把模型追问回复中的候选更正登记为待学生预览的候选；不修改任何证据。"""
    if not candidates:
        return []
    created: list[dict[str, Any]] = []
    events = store.list(K_EVENT)
    for raw in candidates[:3]:
        cand = validate_candidate(raw)
        if cand is None:
            continue
        # 目标必须是当前学生（本 store 即当前学生）原可信作答：
        # - 有追问指向（target_turn_id）时，只认该回合产生的逐题证据；
        # - 旧入口没有回合指向时，只在该题号恰好对应唯一一条可信作答时才可定位；
        #   多条同题证据时只在提问里明确写了对应评分轮次（“第N轮”）才可缩小范围，否则标歧义。
        pool: list[dict[str, Any]] = []
        for ev in events:
            if ev.get('evidenceKind') != 'answer' or ev.get('status') != 'active':
                continue
            if ev.get('questionNo') != cand['questionNo']:
                continue
            links = ev.get('links') or {}
            turn_ids = [str(x) for x in (links.get('turnIds') or []) if isinstance(x, str)]
            if target_turn_id:
                if target_turn_id in turn_ids:
                    pool.append(ev)
            else:
                pool.append(ev)
        if not target_turn_id and len(pool) > 1 and quote:
            explicit: list[dict[str, Any]] = []
            for ev in pool:
                if ev.get('source') != 'grading':
                    continue
                ref = str(ev.get('refId') or '')
                if ref and re.search(rf'(第\s*{re.escape(ref)}\s*(?:轮|次)|round\s*[:#]\s*{re.escape(ref)}(?!\d))',
                                     quote, re.I):
                    explicit.append(ev)
            if explicit:
                pool = explicit
        unique: list[dict[str, Any]] = []
        for ev in pool:
            if all(ev.get('id') != u.get('id') for u in unique):
                unique.append(ev)
        latest_group = None
        if unique:
            latest_group = max(unique, key=lambda e: (str(e.get('createdAt') or ''), str(e.get('id'))))
        target_id = ''
        if len(unique) == 1:
            target_id = str(unique[0]['id'])
        doc = {'id': new_id('cand'), 'action': cand['action'], 'questionNo': cand['questionNo'],
               'to': cand['to'], 'reason': cand['reason'], 'basis': cand['basis'],
               'turnId': turn_id, 'targetTurnId': target_turn_id, 'quote': quote[:300],
               'eventId': target_id, 'unique': bool(target_id),
               'ambiguous': len(unique) > 1,
               'status': 'pending', 'createdAt': _now(), 'updatedAt': _now(),
               'originalOutcome': (latest_group or {}).get('outcome') if latest_group else '',
               'topic': (latest_group or {}).get('topic') if latest_group else '',
               'modelRequests': 0}
        if target_id:
            # 已有同 target+to 的待确认候选不重复登记
            dup = next((c for c in store.list(K_CANDIDATE)
                        if c.get('eventId') == target_id and c.get('to') == cand['to'] and c.get('status') == 'pending'), None)
            if dup is not None:
                created.append(dup)
                continue
        with store.transaction():
            store.put(K_CANDIDATE, doc['id'], doc)
        created.append(doc)
    return created


def list_candidates(store) -> dict[str, Any]:
    _require_student(store)
    items = [c for c in store.list(K_CANDIDATE) if isinstance(c, dict)]
    items.sort(key=lambda c: (str(c.get('createdAt') or ''), str(c.get('id'))), reverse=True)
    for c in items:
        event = store.get(K_EVENT, c.get('eventId')) if c.get('eventId') else None
        c['eventStillValid'] = isinstance(event, dict) and event.get('outcome') == c.get('originalOutcome') \
            and event.get('evidenceKind') == 'answer' and event.get('status') == 'active'
    return {'items': items, 'total': len(items), 'modelRequests': 0}


def dismiss_candidate(store, candidate_id: Any, *, status: str = 'kept') -> dict[str, Any]:
    _require_student(store)
    candidate_id = require_id(candidate_id, name='candidateId')
    doc = store.get(K_CANDIDATE, candidate_id)
    if not isinstance(doc, dict):
        raise Round2NotFound('未找到这条待确认的更正。')
    if status not in ('kept', 'dismissed'):
        raise Round2Invalid()
    if doc.get('status') == 'pending':
        with store.transaction():
            fresh = dict(doc)
            fresh['status'] = status
            fresh['updatedAt'] = _now()
            store.put(K_CANDIDATE, candidate_id, fresh)
        doc = fresh
    return {'candidate': doc, 'written': False, 'evidenceChanged': False, 'modelRequests': 0}


def candidate_confirm(store, body: Any) -> dict[str, Any]:
    """学生确认候选：要求目标唯一并走同一预览/版本/requestId 校验。"""
    _require_student(store)
    body = require_dict(body)
    candidate_id = require_id(body.get('candidateId'), name='candidateId')
    doc = store.get(K_CANDIDATE, candidate_id)
    if not isinstance(doc, dict):
        raise Round2NotFound('未找到这条待确认的更正。')
    if not doc.get('unique') or not doc.get('eventId'):
        raise Round2Conflict('目标不唯一或无法定位到原可信题项，只能查看原记录与依据，不能自动更正。')
    event = store.get(K_EVENT, doc['eventId'])
    if not isinstance(event, dict):
        raise Round2Conflict('原证据已不存在，无法更正。')
    if event.get('outcome') != doc.get('originalOutcome'):
        raise Round2Conflict('原作答的判断已经变化，请重新查看受影响记录。')
    event_id = event['id']
    # 复用预览与确认（版本仍由 confirm 校验）
    body2 = {'eventId': event_id, 'correctOutcome': doc['to'], 'reason': doc.get('reason') or 'misjudged'}
    if body.get('previewOnly') is True:
        p = preview_correction(store, body2)
        return {'candidate': doc, 'preview': p['preview'], 'version': p['version'], 'writes': False}
    body2.update({'version': body.get('version'), 'requestId': body.get('requestId'), 'note': body.get('note', '')})
    result = confirm_correction(store, body2)
    if not result.get('processing') and (result.get('written') or result.get('alreadyConfirmed')):
        with store.transaction():
            fresh = dict(store.get(K_CANDIDATE, candidate_id) or doc)
            fresh['status'] = 'confirmed' if not result.get('alreadyConfirmed') or result.get('written') else 'dismissed'
            fresh['updatedAt'] = _now()
            store.put(K_CANDIDATE, candidate_id, fresh)
        result['candidate'] = fresh
    return result


# =========================================================================== 旧写入点用的构造器
_SOURCE_LABELS = {'practice': '练习诊断', 'grading': '作业点评', 'review': '错题复习', 'variant': '变式训练',
                  'retest': '阶段复测', 'chat': '聊天讨论', 'learn': '学习新知识'}


def _raw_event_extra(score=None, max_score=None, obs_score=None) -> dict[str, Any]:
    extra: dict[str, Any] = {}
    if isinstance(score, (int, float)) and isinstance(max_score, (int, float)) and max_score > 0:
        extra['questionMeta'] = {'score': float(score), 'max': float(max_score)}
    if isinstance(obs_score, (int, float)):
        extra['obsScore'] = round(float(obs_score), 4)
    return extra


def practice_docs(payload: dict[str, Any], run_id: str) -> tuple[list[dict[str, Any]], list[dict[str, Any]]]:
    """由一次练习诊断/教练交接载荷构造逐题证据与按知识点的掌握度观测（不写任何东西）。"""
    diagnosis = payload.get('diagnosis') or {}
    questions = {q.get('id'): q for q in payload.get('questions') or [] if isinstance(q, dict)}
    raw_answers = payload.get('answers') or []
    if isinstance(raw_answers, dict):
        # 真实练习闭环的 payload 用 {题号: 作答} 映射；hintUsed 由独立的 answerMeta 携带。
        answers = {k: str(v or '') for k, v in raw_answers.items()}
        answer_meta: dict[Any, dict] = {}
    else:
        answers = {a.get('id'): str(a.get('answer') or '') for a in raw_answers if isinstance(a, dict)}
        answer_meta = {a.get('id'): a for a in raw_answers if isinstance(a, dict)}
    # 第 9 阶段：真实练习闭环把逐题提示使用情况放在 answerMeta（只含显式布尔值）；
    # 缺失/旧数据不写入 hintUsed，保持“未记录”。
    for meta in payload.get('answerMeta') or []:
        if not isinstance(meta, dict):
            continue
        meta_id = meta.get('id')
        if meta_id is None:
            continue
        merged = dict(answer_meta.get(meta_id) or {})
        if isinstance(meta.get('hintUsed'), bool):
            merged['hintUsed'] = meta['hintUsed']
        if merged:
            answer_meta[meta_id] = merged
    subject = _opt(payload.get('subject'), 60)
    ref = str(run_id or payload.get('attemptId') or '')
    docs: list[dict[str, Any]] = []
    per_topic: dict[str, list[str]] = {}
    per_topic_points: dict[str, list[float]] = {}
    per_topic_max: dict[str, float] = {}
    for item in diagnosis.get('items') or []:
        if not isinstance(item, dict):
            continue
        qid = item.get('id')
        q = questions.get(qid) or {}
        topic = _opt(item.get('knowledge') or q.get('knowledge'), 120)
        verdict = item.get('verdict') if item.get('verdict') in ANSWER_OUTCOMES else 'partial'
        key = f'practice:{ref}:q{qid}'[:96]
        missing = []
        if not topic:
            missing.append('topic')
        if not str(q.get('stem') or '').strip():
            missing.append('question')
        extra = _raw_event_extra(item.get('score'), item.get('max'))
        # 第 9 阶段：题目难度来自练习生成时题目自带的 difficulty（可空，旧数据不回填猜测）；
        # 只有作答记录里显式给出布尔 hintUsed 时才写入“是否使用提示”。
        if _opt(q.get('difficulty'), 20):
            extra['difficulty'] = _opt(q.get('difficulty'), 20)
        if _opt(q.get('type'), 20):
            extra['questionType'] = _opt(q.get('type'), 20)
        extra['modelDifficulty'] = mm.infer_difficulty(q)
        given_meta = answer_meta.get(qid) or {}
        if isinstance(given_meta.get('hintUsed'), bool):
            extra['hintUsed'] = given_meta['hintUsed']
        doc = make_event(key, 'practice', verdict, topic=topic, subject=subject, ref_id=ref, question_no=qid,
                         question=str(q.get('stem') or ''), answer=answers.get(qid, item.get('answer') or ''),
                         source_complete=not missing, missing=missing, fingerprint=f'practice:{ref}:{qid}',
                         origin='practice', extra=extra,
                         links={'runId': ref, 'questionNo': qid, 'score': item.get('score'), 'max': item.get('max'),
                                'verdict': verdict, 'errorType': item.get('errorType') or ''})
        docs.append(doc)
        if topic:
            per_topic.setdefault(topic, []).append(key)
            try:
                per_topic_points[topic] = per_topic_points.get(topic, []) + [float(item.get('score') or 0)]
                per_topic_max[topic] = per_topic_max.get(topic, 0.0) + float(item.get('max') or 0)
            except (TypeError, ValueError):
                pass
    return docs, [{'topic': t, 'ids': per_topic[t], 'points': per_topic_points.get(t, []),
                   'max': per_topic_max.get(t, 0.0)} for t in per_topic]


def review_event(item_id: str, rating: str, knowledge: str, subject: str, day: str, *,
                 mastery_before, score: float, mistake_id: str = '') -> tuple[dict[str, Any], dict[str, Any]]:
    outcome = {'again': 'wrong', 'hard': 'partial', 'good': 'correct', 'easy': 'correct'}.get(rating, 'partial')
    item_part = item_id
    if item_id.startswith('kp:'):
        item_part = 'kp:' + _topic_token(item_id.split(':', 1)[1])[:12]
    key = f'review:{item_part}:{day}'[:96].replace(' ', '_')
    doc = make_event(
        key, 'review', outcome, topic=knowledge if knowledge != '未分类' else '', subject=subject,
        ref_id=item_id, question='', answer='', source_complete=knowledge not in ('', '未分类'),
        missing=[] if knowledge not in ('', '未分类') else ['topic'], origin='review',
        extra={'obsScore': float(score), 'rating': rating, 'eventDate': day,
               'modelEvidence': {'score': float(score), 'quality': 0.4, 'difficulty': None, 'kind': mm.KIND_SELF}},
        links={'mistakeId': mistake_id, 'date': day, 'rating': rating, 'itemId': item_id})
    op = ledger_op(knowledge or '未分类', before=mastery_before, score=score, weight=0.3, first_factor=0.8,
                   source='错题复习' if item_id.startswith('mistake:') else '无提示回忆', kind='review',
                   event_ids=[key], date=day, op_id=f'op:review:{key}')
    return doc, op


def variant_docs(session: dict[str, Any], results: list[dict[str, Any]], *, subject: str,
                 mastery_before, observation: float, day: str,
                 model_evidence: list[Any] | None = None) -> tuple[list[dict[str, Any]], list[dict[str, Any]]]:
    ref = str(session.get('id') or '')
    knowledge = str(session.get('knowledge') or '未分类')
    docs: list[dict[str, Any]] = []
    ids: list[str] = []
    scores: list[float] = []
    for index, result in enumerate(results, start=1):
        if not isinstance(result, dict):
            continue
        qid = result.get('id', index)
        key = f'variant:{ref}:q{qid}'[:96]
        correct = bool(result.get('correct'))
        total = result.get('max')
        got = result.get('score')
        try:
            obs = float(got) / float(total) if float(total or 0) > 0 else (1.0 if correct else 0.0)
        except (TypeError, ValueError):
            obs = 1.0 if correct else 0.0
        outcome = 'correct' if correct else ('partial' if obs > 0.25 else 'wrong')
        given = result.get('yourAnswer')
        if given is None:
            given = result.get('given')
        if given is None:
            given = ''
        variant_extra: dict[str, Any] = {'obsScore': round(obs, 4), 'correct': correct, 'score': got,
                                         'max': total if isinstance(total, (int, float)) else 1.0}
        if isinstance(result.get('type'), str) and result.get('type').strip():
            variant_extra['questionType'] = result['type'].strip()[:20]
        if _opt(result.get('difficulty'), 20):
            variant_extra['difficulty'] = _opt(result.get('difficulty'), 20)
        if model_evidence is not None and index - 1 < len(model_evidence):
            item_evidence = model_evidence[index - 1]
            if isinstance(item_evidence, mm.Evidence):
                variant_extra['modelEvidence'] = item_evidence._asdict()
        docs.append(make_event(key, 'variant', outcome, topic=knowledge if knowledge != '未分类' else '',
                               subject=subject, ref_id=ref, question_no=qid if isinstance(qid, int) else None,
                               question=str(result.get('stem') or result.get('question') or '')[:2000],
                               answer=str(given)[:2000],
                               origin='variant', extra=variant_extra,
                               links={'sessionId': ref, 'itemId': qid}))
        ids.append(key)
        scores.append(obs)
    topic = knowledge if knowledge != '未分类' else '未分类'
    ops = [ledger_op(topic, before=mastery_before, score=observation, weight=0.3, first_factor=0.8,
                     source='变式训练', kind='variant', event_ids=ids, date=day,
                     op_id=f'op:variant:{ref}')]
    return docs, ops


def retest_docs(retest: dict[str, Any], results: list[dict[str, Any]], *, knowledge_subjects: dict[str, str],
                mastery_before: dict[str, float | None], day: str,
                model_evidence: list[Any] | None = None) -> tuple[list[dict[str, Any]], list[dict[str, Any]]]:
    ref = str(retest.get('id') or '')
    docs: list[dict[str, Any]] = []
    grouped: dict[str, list[str]] = {}
    grouped_scores: dict[str, list[float]] = {}
    for index, result in enumerate(results, start=1):
        if not isinstance(result, dict):
            continue
        qid = result.get('id', index)
        knowledge = str(result.get('knowledge') or '未分类')
        key = f'retest:{ref}:q{qid}'[:96]
        correct = bool(result.get('correct'))
        got = result.get('score')
        top = result.get('max')
        try:
            obs = float(got) / float(top) if float(top or 0) > 0 else (1.0 if correct else 0.0)
        except (TypeError, ValueError):
            obs = 1.0 if correct else 0.0
        outcome = 'correct' if correct else ('partial' if obs > 0.25 else 'wrong')
        given = result.get('yourAnswer')
        if given is None:
            given = result.get('given')
        if given is None:
            given = ''
        retest_extra: dict[str, Any] = {'obsScore': round(obs, 4), 'correct': correct, 'score': got,
                                        'max': top if isinstance(top, (int, float)) else 1.0, 'knowledge': knowledge}
        if isinstance(result.get('type'), str) and result.get('type').strip():
            retest_extra['questionType'] = result['type'].strip()[:20]
        if _opt(result.get('difficulty'), 20):
            retest_extra['difficulty'] = _opt(result.get('difficulty'), 20)
        if model_evidence is not None and index - 1 < len(model_evidence):
            item_evidence = model_evidence[index - 1]
            if isinstance(item_evidence, mm.Evidence):
                retest_extra['modelEvidence'] = item_evidence._asdict()
        docs.append(make_event(key, 'retest', outcome, topic=knowledge if knowledge != '未分类' else '',
                               subject=knowledge_subjects.get(knowledge, ''), ref_id=ref,
                               question_no=qid if isinstance(qid, int) else None,
                               question=str(result.get('stem') or result.get('question') or '')[:2000],
                               answer=str(given)[:2000],
                               origin='retest', extra=retest_extra,
                               links={'retestId': ref, 'itemId': qid, 'knowledge': knowledge}))
        if knowledge and knowledge != '未分类':
            grouped.setdefault(knowledge, []).append(key)
            grouped_scores.setdefault(knowledge, []).append(obs)
    ops = []
    for knowledge, ids in grouped.items():
        values = grouped_scores.get(knowledge) or []
        if not values:
            continue
        ops.append(ledger_op(knowledge, before=mastery_before.get(knowledge),
                             score=sum(values) / len(values), weight=0.3, first_factor=0.8,
                             source='阶段复测', kind='retest', event_ids=ids, date=day,
                             op_id=f'op:retest:{ref}:{_topic_token(knowledge)}'))
    return docs, ops


def grading_docs(round_number: int, grade, turn_id: str = '', job_id: str = '') -> list[dict[str, Any]]:
    """一次作业评分 → 逐错题证据（同一评分轮只计一次）；无法确定的主题/题号明确标缺。"""
    topics = [str(t).strip() for t in (getattr(grade, 'topics', None) or []) if isinstance(t, str) and t.strip()]
    mistakes = [str(m).strip() for m in (getattr(grade, 'mistakes', None) or []) if isinstance(m, str) and m.strip()]
    docs: list[dict[str, Any]] = []
    if not mistakes:
        topic = topics[0] if len(topics) == 1 else ''
        doc = make_event(f'grading:{round_number}:round'[:96], 'grading', 'correct' if float(getattr(grade, 'score', 0)) >= 60 else 'wrong',
                         topic=topic, subject=topic, ref_id=str(round_number), question_no=None,
                         question='', answer='', source_complete=bool(topic),
                         missing=[] if topic else ['topic'],
                         origin='grading', extra={'score': getattr(grade, 'score', None), 'topics': topics},
                         links={'round': round_number, 'turnIds': [turn_id] if turn_id else [],
                                'jobId': job_id, 'listedMistakes': 0, 'score': getattr(grade, 'score', None),
                                'topicList': topics})
        docs.append(doc)
        return docs
    for index, text in enumerate(mistakes, start=1):
        qno = None
        match = re.search(r'第\s*(\d{1,3})\s*题', text)
        if match:
            try:
                qno = int(match.group(1))
            except ValueError:
                qno = None
        candidates = [t for t in topics if t and t in text]
        if len(candidates) == 1:
            topic = candidates[0]
        elif len(topics) == 1:
            topic = topics[0]
        else:
            topic = ''
        missing = []
        if not qno:
            missing.append('questionNo')
        if not topic:
            missing.append('topic')
        key = f'grading:{round_number}:item:{index}'[:96]
        doc = make_event(key, 'grading', 'wrong', topic=topic, subject=topic, ref_id=str(round_number),
                         question_no=qno, question='', answer='', source_complete=not missing,
                         missing=missing, fingerprint=f'grading:{round_number}:item:{index}',
                         origin='grading', extra={'score': getattr(grade, 'score', None),
                                                  'topics': topics, 'feedbackExcerpt': text[:2000]},
                         links={'round': round_number, 'turnIds': [turn_id] if turn_id else [],
                                'jobId': job_id, 'itemIndex': index, 'feedback': text[:2000],
                                'score': getattr(grade, 'score', None), 'topicList': topics})
        docs.append(doc)
    return docs


def chat_docs(*, turn_id: str, prompt: str, action: str, mode: str, job_id: str = '',
              session_id: str = '') -> list[dict[str, Any]]:
    """学生主动提问并得到有效回答 → 只按本轮提问显式出现的知识点记“接触”，不当掌握/薄弱。"""
    topic, subject = detect_topic(prompt)
    if not turn_id:
        turn_id = job_id
    if not turn_id:
        return []
    key = f'chat:{turn_id}'[:96]
    doc = make_event(key, 'chat', 'discussed', topic=topic, subject=subject, ref_id=turn_id, question=prompt[:2000],
                     answer='', attributed=bool(topic), source_complete=bool(topic),
                     missing=[] if topic else ['topic'], evidence_kind='discussion',
                     origin='chat_discussion',
                     extra={'action': action, 'mode': mode, 'roundTopic': topic},
                     links={'turnId': turn_id, 'jobId': job_id, 'action': action,
                            **({'sessionId': session_id[:96]} if isinstance(session_id, str) and session_id else {})})
    return [doc]


def detect_topic(text: Any) -> tuple[str, str]:
    """只从本轮显式文本中识别一个内置知识点（名称/别名最长匹配）；不读会话标题或历史。"""
    if not isinstance(text, str) or not text.strip():
        return '', ''
    try:
        from .. import learning_coach as lc
    except Exception:
        return '', ''
    best_name = ''
    best_subject = ''
    candidates = list(lc._CONCEPTS.keys()) + list(lc._ALIASES.keys())
    for name in candidates:
        if not name or len(name) < 2:
            continue
        if name in text and len(name) > len(best_name):
            concept = lc._CONCEPTS.get(lc.resolve_concept(name))
            best_name = lc.resolve_concept(name) or name
            best_subject = concept.subject if concept else ''
    return best_name, best_subject

# =========================================================================== 聊天/追问证据与候选入口
CORRECTION_MARKER = 'FINEDU_CORRECTION'
_CORRECTION_LINE_RE = re.compile(r'FINEDU[ \t_\-]*CORRECTION', re.I)


def strip_correction_markers(answer: str) -> tuple[str, list[dict[str, Any]]]:
    """旧路径：删除 FINEDU_CORRECTION 行并返回解析出的候选 JSON（只登记候选，不改证据）。

    与其它隐藏协议一致：无论 JSON 是否合法，标记行都不会出现在可见正文中；最多保留 3 条。
    """
    if not isinstance(answer, str) or not _CORRECTION_LINE_RE.search(answer):
        return answer, []
    kept: list[str] = []
    payloads: list[dict[str, Any]] = []
    for line in answer.splitlines(keepends=True):
        match = _CORRECTION_LINE_RE.search(line)
        if match is None:
            kept.append(line)
            continue
        if len(payloads) >= 3:
            continue
        body = line[match.end():].strip().lstrip(':\uff1a').strip().strip('`').strip()
        if len(body) > 16_000:
            continue
        try:
            raw = json.loads(body)
        except ValueError:
            continue
        if isinstance(raw, dict):
            payloads.append(raw)
    text = ''.join(kept)
    text = re.sub(r'\n{3,}', '\n\n', text).strip()
    return text, payloads


def record_chat_evidence(store, *, turn_id: str, prompt: str, action: str, mode: str, job_id: str = '',
                         corrections: list | None = None, target_turn_id: str = '',
                         quote: str = '', session_id: str = '') -> dict[str, int]:
    """聊天成功完成后登记本轮“接触”证据；追问里的更正候选只登记待预览，不改任何作答证据。

    只针对当前学生自己的 Round2Store。讨论类证据 ``evidenceKind='discussion'`` 不计入掌握度、
    薄弱点或对错汇总；话题只取本轮提问中显式出现的知识点，不读取会话标题或旧主题。
    """
    out = {'discussion': 0, 'candidates': 0}
    if store is None or getattr(store, 'role', '') != 'student':
        return out
    try:
        docs = chat_docs(turn_id=turn_id, prompt=prompt, action=action, mode=mode, job_id=job_id,
                         session_id=session_id)
    except Exception:
        docs = []
    try:
        if docs:
            with store.transaction():
                for doc in docs:
                    if isinstance(store.get(K_EVENT, doc['id']), dict):
                        continue
                    doc['status'] = 'active'
                    store.put(K_EVENT, doc['id'], doc)
                    out['discussion'] += 1
    except Exception:
        pass
    if corrections and docs:
        try:
            created = register_candidates(store, candidates=list(corrections), turn_id=turn_id or job_id,
                                          target_turn_id=target_turn_id, quote=quote or prompt)
            out['candidates'] = len(created)
        except Exception:
            pass
    return out
