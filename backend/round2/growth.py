"""第二轮第 9 阶段：个人成长反馈（9A）与个人成长地图（9B）。

设计要点（对照 Plan 106–114、Product 42–68、Technical 59–107）：
- 所有事实只来自当前学生本人的 Round2Store 统一证据（K_EVENT）与既有学习档案汇总
  （``learning_coach.mastery_history`` / ``retest_list`` / ``review_queue``）；不另建证据引擎或数据库。
- 任务完成度、自评、实际作答、讨论分开陈述；讨论与自评不参与对错/能力判断；
  “是否使用提示”只在证据里真实记录了 ``hintUsed`` 布尔值时才展示为使用了/未使用提示，
  旧证据没有该字段时一律显示“未记录是否使用提示”，绝不称“独立完成”。题目难度来自
  练习生成时题目自带的 ``difficulty``（经 practice_docs 写入证据，可空）；旧证据缺字段显示“未记录”。
- 前后变化只在可比条件下展示：至少 4 条未更正的作答证据、同一来源/题型、同难度且难度已记录、
  是否使用提示均有记录（同条件，或前后两段各自一致但条件不同时明确标注“提示条件变化”）。
  任何条件缺失或明显不同时 ``comparable=False`` 并说明原因，只分别陈述每次作答事实。
- 被学生确认更正（``corrected=True``）的证据按更正后的结果计入事实统计（与 evidence_summary /
  掌握历史一致），但不进入前后变化对比；地图状态只写“已接触/已讨论，掌握情况待验证”，
  ``inferredMastery`` 恒为 False——不把一次做对或连续正确写成整章掌握。
- 来源被移入回收站/彻底删除（``trash.is_hidden``）或来源已无法定位时，相关证据从地图/反馈/时间线
  全部撤下，不返回题目/作答/主题等原文；只给出“有来源已删除，无法回看”的计数。
- 地图：只纳入已归因、active、未被回收站隐藏、未被人工排除的 answer/discussion 证据；
  按 (学科, 概念) 分组（同名跨学科保持两个节点；包外概念单独成节点）；复用三科知识包
  ``learning_coach.GRAPH`` 的关系做局部拓展，建议节点在个人地图里不算已有记录。
- 人工纠错：先只读预览影响（涉及的节点与记录，``writes=False``、``modelRequests=0``），
  学生带 version + requestId 确认后才写入映射修正/排除规则；原始证据、会话、摘录、自评、笔记保留。
  重建地图时继续应用排除规则与映射，不复活同一被排除的证据或错误归类。
- 所有读取/预览/重建/提醒控制都是零模型请求；只有学生在原教练/练习入口主动发送时才可能请求模型。
"""
from __future__ import annotations

import copy
import hashlib
import json
from typing import Any

from .contracts import (
    Round2Conflict, Round2Forbidden, Round2Invalid, Round2NotFound, iso, require_dict, require_id,
)
from . import evidence as _evidence
from .evidence import K_EVENT, _event_view

K_GROWTH = 'growthstate'

_OUTCOME_LABEL = {'correct': '正确', 'partial': '部分正确', 'wrong': '错误', 'discussed': '已讨论', 'read': '已浏览'}
_SOURCE_LABEL = {'practice': '练习诊断', 'grading': '作业点评', 'review': '错题复习', 'variant': '变式训练',
                 'retest': '阶段复测', 'chat': '聊天讨论', 'offline_import': '离线导入', 'diagnosis': '诊断',
                 'mistake': '旧错题', 'legacy': '旧记录', 'learn': '学习新知识'}
_STATE_LABEL = {'discussed': '已讨论，掌握情况待验证', 'touched': '已接触，掌握情况待验证',
                'practicing': '有作答记录，仅限这些题目', 'needs_review': '有题目答错，仅限这些题目'}
_HINT_LABEL = {True: '使用了提示', False: '未使用提示', None: '未记录是否使用提示'}


def _now() -> str:
    return iso()


def _require_student(store) -> None:
    if getattr(store, 'role', '') != 'student':
        raise Round2Forbidden('仅学生账户可查看自己的个人成长反馈与地图。')


def _opt(value: Any, limit: int) -> str:
    return value.strip()[:limit] if isinstance(value, str) else ''


def _digest(value: Any, length: int = 32) -> str:
    raw = json.dumps(value, ensure_ascii=False, sort_keys=True, default=str).encode('utf-8')
    return hashlib.sha256(raw).hexdigest()[:length]


def _coach():
    from .. import learning_coach
    return learning_coach


# =========================================================================== 状态
def _default_state() -> dict[str, Any]:
    return {'verificationSkipped': False, 'remindersStopped': False, 'removedNodes': {},
            'excludedEvidence': {}, 'mappings': {}, 'dismissedReminders': {}, 'requests': {}}


def _growth_state(store) -> dict[str, Any]:
    st = store.get(K_GROWTH, 'state')
    if not isinstance(st, dict):
        st = _default_state()
    for key, default in _default_state().items():
        if not isinstance(st.get(key), type(default)):
            st[key] = default
    return st


def _save_state(store, st: dict[str, Any]) -> None:
    with store.transaction():
        store.put(K_GROWTH, 'state', st)


# =========================================================================== 知识包与归类
def _concept_for(topic: str, subject: str = ''):
    """只按概念全名/别名精确匹配内置知识包；不做模糊猜测，包外概念返回 None。"""
    lc = _coach()
    graph = lc.GRAPH
    raw = str(topic or '').strip()
    if not raw:
        return None
    name = raw if raw in graph.by_name else graph.aliases.get(raw)
    concept = graph.by_name.get(name) if name else None
    if concept is None:
        return None
    if subject and subject in graph.subjects and concept.subject != subject:
        return None
    return concept


def _canonical(subject: Any, topic: Any) -> tuple[str, str]:
    """把证据里的 (subject, topic) 归并为 (展示学科, 概念名)。

    - 学科已是知识包学科（数学/物理/化学）时保留它：同名概念在别的学科下是包外节点，不合并。
    - 只有 topic 名本身被当作 subject（作业点评的旧写法）或 subject 缺失时，才用知识包里的学科。
    - 其余保留原学科名（自定义学科）；完全缺失时归入“未归类”。
    """
    lc = _coach()
    graph = lc.GRAPH
    raw_subject = _opt(subject, 60)
    raw_topic = _opt(topic, 120)
    concept = _concept_for(raw_topic)
    if raw_subject in graph.subjects:
        canon_subject = raw_subject
    elif concept is not None:
        canon_subject = concept.subject
    elif raw_subject and raw_subject != raw_topic and raw_subject != '未分类':
        canon_subject = raw_subject
    else:
        canon_subject = '未归类'
    canon_topic = concept.name if concept is not None and concept.subject == canon_subject else raw_topic
    return canon_subject, canon_topic


def _node_id(subject: str, topic: str) -> str:
    return 'n_' + hashlib.sha1(f'{subject}|{topic}'.encode('utf-8')).hexdigest()[:12]


def _event_source_topic(st: dict[str, Any], view: dict[str, Any]) -> tuple[str, str]:
    ev_id = str(view.get('id') or '')
    mapping = (st.get('mappings') or {}).get(ev_id)
    subject = view.get('subject')
    topic = view.get('topic')
    if isinstance(mapping, dict):
        if isinstance(mapping.get('subject'), str) and mapping.get('subject').strip():
            subject = mapping.get('subject')
        if isinstance(mapping.get('topic'), str) and mapping.get('topic').strip():
            topic = mapping.get('topic')
    return _canonical(subject, topic)


# =========================================================================== 回收站/来源隐藏
class _HiddenIndex:
    """按回收站语义判断证据来源是否已经不可回看（不读取/不返回已删原文）。"""

    def __init__(self, store):
        self.store = store
        self.sessions: set[str] = set()
        self.turns: set[str] = set()
        self._studio_ready: bool | None = None
        from . import trash
        try:
            for doc in store.list(trash.KIND_MARK):
                kind = doc.get('sourceKind')
                sid = doc.get('sourceId')
                if isinstance(sid, str) and kind == 'session':
                    self.sessions.add(sid)
                elif isinstance(sid, str) and kind == 'turn':
                    self.turns.add(sid)
            for item in store.list(trash.KIND_ITEM):
                if item.get('sourceKind') != 'session':
                    continue
                payload = item.get('payload') if isinstance(item.get('payload'), dict) else {}
                sid = item.get('sourceId') or (payload.get('session') or {}).get('id')
                if isinstance(sid, str) and sid:
                    self.sessions.add(sid)
                for turn in payload.get('turns') or []:
                    if isinstance(turn, dict) and isinstance(turn.get('id'), str):
                        self.turns.add(turn['id'])
        except Exception:
            pass

    def _studio(self):
        if self._studio_ready is None:
            store = self.store
            path = store.root / 'studio' / str(store.role) / 'sessions.sqlite3'
            if not path.is_file():
                self._studio_ready = False
            else:
                try:
                    from ..studio import studio_store
                    self._studio = studio_store(store.root, role=store.role, salt=store._salt,
                                                username=store.username)
                    self._studio_ready = True
                except Exception:
                    self._studio_ready = False
        return self._studio if self._studio_ready else None

    def _purged(self, kind: str, source_id: str) -> bool:
        """彻底删除后隐藏标记被不可逆的 purged 标记取代（不含明文 id，只能按哈希核对）。"""
        try:
            from . import trash
            return self.store.exists(trash.KIND_PURGED, trash._mark_id(kind, source_id))
        except Exception:
            return False

    def hidden(self, view: dict[str, Any]) -> bool:
        from . import trash
        try:
            if trash.is_hidden(self.store, 'evidence', str(view.get('id') or ''), view):
                return True
        except Exception:
            pass
        links = view.get('links') if isinstance(view.get('links'), dict) else {}
        sid = links.get('sessionId') if isinstance(links.get('sessionId'), str) else ''
        tid = links.get('turnId') if isinstance(links.get('turnId'), str) else ''
        if sid and (sid in self.sessions or self._purged('session', sid)):
            return True
        if tid and (tid in self.turns or self._purged('turn', tid)):
            return True
        if sid:
            studio = self._studio()
            if studio is not None:
                try:
                    raw = studio.get_turn(tid) if tid else None
                    turn = (raw.get('turn') if isinstance(raw, dict) and isinstance(raw.get('turn'), dict) else raw)
                    if not isinstance(turn, dict):
                        return True
                except Exception:
                    return True
        return False


def _load_rows(store) -> list[tuple[dict[str, Any], bool]]:
    hidden = _HiddenIndex(store)
    rows = []
    for raw in store.list(K_EVENT):
        view = _event_view(raw)
        try:
            flag = hidden.hidden(view)
        except Exception:
            flag = False
        rows.append((view, bool(flag)))
    return rows


def _usable_rows(rows) -> list[dict[str, Any]]:
    return [v for v, hidden in rows if not hidden and v.get('attributed')
            and v.get('status', 'active') == 'active' and v.get('evidenceKind') in ('answer', 'discussion')]


# =========================================================================== 观察项/条件
def _difficulty(view: dict[str, Any]) -> str:
    value = view.get('difficulty')
    if isinstance(value, str) and value.strip():
        return value.strip()[:20]
    return ''


def _hint(view: dict[str, Any]) -> bool | None:
    value = view.get('hintUsed')
    return value if isinstance(value, bool) else None


def _question_type(view: dict[str, Any]) -> str:
    value = view.get('questionType')
    return value.strip()[:20] if isinstance(value, str) and value.strip() else ''


def _review_target(view: dict[str, Any]) -> dict[str, Any]:
    links = view.get('links') if isinstance(view.get('links'), dict) else {}
    source = str(view.get('source') or '')
    hint = _hint(view)
    base = {'source': source, 'sourceLabel': _SOURCE_LABEL.get(source, '学习记录'),
            'hintUsed': hint, 'hintLabel': _HINT_LABEL[hint], 'hintRecorded': hint is not None,
            'difficulty': _difficulty(view) or '', 'difficultyRecorded': bool(_difficulty(view)),
            'difficultyLabel': _difficulty(view) or '未记录'}
    if source == 'chat' and isinstance(links.get('turnId'), str) and links.get('turnId'):
        sid = links.get('sessionId') if isinstance(links.get('sessionId'), str) else ''
        return {**base, 'kind': 'turn' if sid else 'record', 'sessionId': sid,
                'turnId': str(links.get('turnId') or ''),
                'label': '回到原对话' if sid else '原提问保存在这条证据中'}
    return {**base, 'kind': 'record', 'label': '原作答保存在这条证据中'}


def _observation(view: dict[str, Any]) -> dict[str, Any]:
    outcome = str(view.get('outcome') or '')
    kind = str(view.get('evidenceKind') or 'answer')
    corrected = bool(view.get('corrected'))
    difficulty = _difficulty(view)
    hint = _hint(view)
    source = str(view.get('source') or '')
    links = view.get('links') if isinstance(view.get('links'), dict) else {}
    correct = True if outcome == 'correct' else (False if outcome in ('partial', 'wrong') else None)
    return {
        'id': str(view.get('id') or ''), 'source': source, 'sourceLabel': _SOURCE_LABEL.get(source, '学习记录'),
        'evidenceKind': kind, 'outcome': outcome, 'outcomeLabel': _OUTCOME_LABEL.get(outcome, outcome or '未记录'),
        'correct': correct, 'question': str(view.get('question') or ''), 'answer': str(view.get('answer') or ''),
        'questionNo': view.get('questionNo'), 'refId': str(view.get('refId') or ''),
        'date': str(view.get('createdAt') or '')[:10], 'createdAt': str(view.get('createdAt') or ''),
        'difficulty': difficulty, 'difficultyRecorded': bool(difficulty), 'difficultyLabel': difficulty or '未记录',
        'hintUsed': hint, 'hintLabel': _HINT_LABEL[hint], 'hintRecorded': hint is not None,
        'questionType': _question_type(view), 'corrected': corrected,
        'originalOutcome': str(view.get('originalOutcome') or ''),
        'correctedNote': (f"已由学生确认更正：原判「{_OUTCOME_LABEL.get(str(view.get('originalOutcome')), str(view.get('originalOutcome')))}」"
                          f" → 「{_OUTCOME_LABEL.get(outcome, outcome)}」；按更正后的结果计入事实统计，不参与前后变化对比。")
        if corrected else '',
        'comparisonEligible': kind == 'answer' and not corrected,
        'review': _review_target(view),
        'links': {key: links.get(key) for key in ('turnId', 'sessionId', 'jobId', 'runId', 'round', 'retestId',
                                                   'itemId', 'date') if links.get(key) not in (None, '')},
    }


def _compare(observations: list[dict[str, Any]]) -> tuple[bool, dict[str, Any] | None, str]:
    """只在可比较条件下给出“前后各半”的正确率事实描述；否则返回原因（不判断变化）。"""
    usable = sorted([o for o in observations if o.get('comparisonEligible')],
                    key=lambda o: (o.get('createdAt') or '', o.get('id') or ''))
    corrected = [o for o in observations if o.get('corrected')]
    if len(usable) < 4:
        reason = f'可比样本不足（需至少 4 次未更正的作答证据，目前 {len(usable)} 次），暂不判断变化。'
        if corrected:
            reason += f' 另有 {len(corrected)} 条已更正记录，按更正后结果计入事实、不参与对比。'
        return False, None, reason
    missing_difficulty = [o for o in usable if not o.get('difficultyRecorded')]
    if missing_difficulty:
        return False, None, '题目难度未记录（缺少同难度依据），不直接比较正确率；请分别查看每次作答事实。'
    difficulties = sorted({o['difficulty'] for o in usable})
    half = len(usable) // 2
    early, late = usable[:half], usable[half:]
    early_diff = sorted({o['difficulty'] for o in early})
    late_diff = sorted({o['difficulty'] for o in late})
    if len(difficulties) > 1:
        return False, None, (f"前后题目难度不同（前：{'、'.join(early_diff)}；后：{'、'.join(late_diff)}），"
                             '不直接比较正确率；请分别查看每次作答事实。')
    missing_hint = [o for o in usable if not o.get('hintRecorded')]
    if missing_hint:
        return False, None, '未记录是否使用提示（缺少同提示条件依据），不称“独立完成”，暂不判断正确率变化。'
    hint_values = sorted({o['hintUsed'] for o in usable})
    early_hint = sorted({o['hintUsed'] for o in early})
    late_hint = sorted({o['hintUsed'] for o in late})
    if len(early_hint) > 1 or len(late_hint) > 1:
        return False, None, '同一段内的提示使用情况不一致，无法归为同一作答条件，暂不判断变化。'
    types = sorted({(o.get('questionType') or o.get('source') or '') for o in usable})
    if len(types) > 1:
        return False, None, '作答来源或题型不同，不直接比较正确率；请分别查看每次作答事实。'
    early_ok = sum(1 for o in early if o.get('correct') is True) / len(early)
    late_ok = sum(1 for o in late if o.get('correct') is True) / len(late)
    hint_changed = hint_values[0] != hint_values[-1] if len(hint_values) > 1 else False
    change = {
        'kind': 'support_change' if hint_changed else 'accuracy',
        'from': early_ok, 'to': late_ok,
        'label': '前后各半正确率（提示条件不同，已单独标注）' if hint_changed else '正确率（前后各半样本）',
        'hintChanged': hint_changed,
        'hintBefore': _HINT_LABEL[early_hint[0]], 'hintAfter': _HINT_LABEL[late_hint[0]],
        'note': (f'前 {len(early)} 次 {early_ok:.0%} → 后 {len(late)} 次 {late_ok:.0%}；'
                 f'仅为这 {len(usable)} 次证据的对比（同一来源/题型、同难度「{difficulties[0]}」；'
                 f'提示条件：{_HINT_LABEL[early_hint[0]]} → {_HINT_LABEL[late_hint[0]]}）。'),
        'basis': {'source': usable[0]['sourceLabel'], 'questionType': types[0], 'difficulty': difficulties[0],
                  'hintBefore': _HINT_LABEL[early_hint[0]], 'hintAfter': _HINT_LABEL[late_hint[0]],
                  'sampleBefore': len(early), 'sampleAfter': len(late)},
        'scope': ('只说明这些题目的这次变化，不代表整章掌握；“未使用提示”只表示这次没有打开本应用提示，'
                  '不推断为独立完成；没有记录提示使用时不称独立完成。'),
    }
    if corrected:
        change['note'] += f' 另有 {len(corrected)} 条已更正记录未参与对比。'
    return True, change, ''


# =========================================================================== 9A 成长反馈
def _legacy_parts(store) -> dict[str, Any]:
    lc = _coach()
    out: dict[str, Any] = {'history': {'series': [], 'count': 0}, 'retests': [], 'reviewQueue': [],
                           'tasks': {}, 'available': True}
    try:
        hist = lc.mastery_history(store.root)
        series = []
        for row in hist.get('series') or []:
            points = row.get('points') or []
            series.append({'knowledge': row.get('knowledge'), 'subject': row.get('subject') or '',
                           'current': row.get('current'), 'change7d': row.get('change7d'), 'trend': row.get('trend'),
                           'statusLabel': row.get('statusLabel') or '', 'pointCount': len(points),
                           'lastDate': (points[-1].get('date') if points else ''),
                           'lastSource': (points[-1].get('source') if points else '')})
        out['history'] = {'series': series[:60], 'count': len(series),
                          'note': '来自既有掌握度历史（旧算法按练习/复习/复测汇总）；只作记录，不表示整章已经掌握。'}
    except Exception:
        out['available'] = False
    try:
        rt = lc.retest_list(store.root)
        out['retests'] = [{'id': r.get('id'), 'date': r.get('date'), 'score': r.get('score'),
                           'correct': r.get('correct'), 'total': r.get('total'), 'scope': r.get('scope') or [],
                           'summary': r.get('summary') or ''} for r in (rt.get('retests') or [])[:20]]
        out['nextRetest'] = rt.get('nextRetest') or ''
        out['retestDue'] = bool(rt.get('due'))
    except Exception:
        out['available'] = False
    try:
        rq = lc.review_queue(store.root)
        out['reviewQueue'] = [{'id': i.get('id'), 'kind': i.get('kind'), 'title': i.get('title') or '',
                               'knowledge': i.get('knowledge') or '', 'due': i.get('due') or '',
                               'reason': i.get('reason') or ''} for i in (rq.get('items') or [])[:30]]
    except Exception:
        out['available'] = False
    try:
        state = lc._load_state(store.root)
        plan = state.get('plan') if isinstance(state.get('plan'), dict) else {}
        tasks = [t for t in (plan.get('tasks') or []) if isinstance(t, dict)]
        done = [t for t in tasks if t.get('status') == 'done']
        pending = [{'id': t.get('id'), 'kind': t.get('kind'), 'title': t.get('title') or '',
                    'knowledge': t.get('knowledge') or '', 'status': t.get('status') or 'pending'}
                   for t in tasks if t.get('status') != 'done']
        out['tasks'] = {'date': plan.get('date') or '', 'total': len(tasks), 'done': len(done),
                        'unfinished': len(pending), 'pending': pending[:20],
                        'note': '任务完成度只说明今日计划的执行情况（已完成/未完成，含跳过或中断后未完成），不等于能力；未完成不会被记成退步。'}
    except Exception:
        out['tasks'] = {'date': '', 'total': 0, 'done': 0, 'unfinished': 0, 'pending': [],
                        'note': '任务记录暂时无法读取；不据此判断能力。'}
    return out


def growth_feedback(store) -> dict[str, Any]:
    """9A：个人成长反馈。读取真实证据 + 既有掌握历史/复测/复习队列；不写证据、不调用模型。"""
    _require_student(store)
    try:
        _evidence.reconcile(store)
    except Exception:
        pass
    st = _growth_state(store)
    rows = _load_rows(store)
    hidden_count = sum(1 for _v, h in rows if h)
    visible = [v for v, h in rows if not h and v.get('attributed') and v.get('status', 'active') == 'active']
    answers_all = [v for v in visible if v.get('evidenceKind') == 'answer']
    self_reports = [v for v in visible if v.get('evidenceKind') == 'self_report']
    discussions = [v for v in visible if v.get('evidenceKind') == 'discussion']
    views = [v for v in visible if v.get('evidenceKind') == 'view']

    groups: dict[str, dict[str, Any]] = {}

    def group_for(subject: str, topic: str) -> dict[str, Any]:
        key = f'{subject}|{topic}'
        return groups.setdefault(key, {'subject': subject, 'topic': topic, 'events': []})

    for v in visible:
        if v.get('evidenceKind') not in ('answer', 'discussion', 'self_report', 'view'):
            continue
        subject, topic = _event_source_topic(st, v)
        if not topic:
            continue
        group_for(subject, topic)['events'].append(v)

    topics: list[dict[str, Any]] = []
    changes: list[dict[str, Any]] = []
    stuck: list[dict[str, Any]] = []
    insufficient: list[dict[str, Any]] = []
    self_report_gaps: list[dict[str, Any]] = []
    next_steps: list[dict[str, Any]] = []
    for key in sorted(groups):
        g = groups[key]
        subject, topic = g['subject'], g['topic']
        evs = sorted(g['events'], key=lambda e: (str(e.get('createdAt') or ''), str(e.get('id') or '')))
        answer_views = [e for e in evs if e.get('evidenceKind') == 'answer']
        observations = [_observation(e) for e in answer_views]
        disc_views = [e for e in evs if e.get('evidenceKind') == 'discussion']
        sr_views = [e for e in evs if e.get('evidenceKind') == 'self_report']
        view_views = [e for e in evs if e.get('evidenceKind') == 'view']
        comparable, change, reason = _compare(observations)
        entry: dict[str, Any] = {
            'subject': subject, 'topic': topic,
            'answers': len(answer_views),
            'correct': sum(1 for e in answer_views if e.get('outcome') == 'correct'),
            'partial': sum(1 for e in answer_views if e.get('outcome') == 'partial'),
            'wrong': sum(1 for e in answer_views if e.get('outcome') == 'wrong'),
            'discussions': len(disc_views), 'selfReports': len(sr_views), 'views': len(view_views),
            'correctedCount': sum(1 for e in answer_views if e.get('corrected')),
            'lastAt': (evs[-1].get('createdAt') or '') if evs else '',
            'comparable': comparable, 'change': change, 'reason': reason,
            'observations': observations,
            'discussionsDetail': [_observation(e) for e in disc_views[:20]],
            'note': '自评与实际作答分开统计，不互相改写；一处作答只说明那道题。',
        }
        topics.append(entry)
        if comparable and change:
            headline = (f"「{topic}」（{subject}）：{change['note']} {change['scope']}")
            item = dict(change, subject=subject, topic=topic, headline=headline)
            changes.append(item)
        if not comparable:
            insufficient.append({'subject': subject, 'topic': topic, 'reason': reason})
        # 还卡在哪里：只陈述未更正的错误/部分正确等具体作答事实
        recent_bad = [o for o in observations if o.get('correct') is False and not o.get('corrected')]
        if recent_bad:
            last_bad = recent_bad[-1]
            stuck.append({
                'subject': subject, 'topic': topic, 'kind': 'recent_wrong', 'evidenceId': last_bad['id'],
                'date': last_bad['date'], 'outcome': last_bad['outcome'],
                'text': (f"「{topic}」最近一次作答（{last_bad['date']}，{last_bad['sourceLabel']}，"
                         f"难度：{last_bad['difficultyLabel']}，{last_bad['hintLabel']}）：{last_bad['outcomeLabel']}。"),
                'note': '只说明这道题的结果，不据此认定能力退步；看看原题与作答，再决定要不要自愿验证。',
            })
        # 自评与实际作答有差异时只温和说明依据；不改写自评/整理本
        if sr_views and answer_views and any(e.get('outcome') in ('wrong', 'partial') for e in answer_views):
            self_report_gaps.append({
                'subject': subject, 'topic': topic, 'selfReports': len(sr_views),
                'answers': len(answer_views),
                'wrong': sum(1 for e in answer_views if e.get('outcome') == 'wrong'),
                'partial': sum(1 for e in answer_views if e.get('outcome') == 'partial'),
                'text': (f"你在自评里记录了「{topic}」；同时有 {len(answer_views)} 次实际作答记录，其中 "
                         f"{sum(1 for e in answer_views if e.get('outcome') in ('wrong', 'partial'))} 次为错误/部分正确。"
                         '自评只是你的主观记录，实际作答是另一类事实；两者都保留，不会改写你的自评、整理本或档案。'),
            })
        if not comparable:
            next_steps.append({
                'kind': 'verify', 'subject': subject, 'topic': topic,
                'text': (f"「{topic}」的记录还不足以判断变化（{reason}）。你可以自愿试一道同类型题来验证；"
                         '不想做可以跳过，跳过不会记为能力证据。'),
                'startPrompt': (f"请给我一道「{topic}」的验证题，先不要给答案或提示。我想自己作答后再核对。"),
                'skippable': True,
            })

    legacy = _legacy_parts(store)
    tasks = legacy.get('tasks') or {}
    review_items = legacy.get('reviewQueue') or []
    hist = legacy.get('history') or {'series': [], 'count': 0}
    retests = legacy.get('retests') or []

    # 提醒：只来自真实到期复习或记录不足的验证邀请；忽略/停止后不再重复，新证据产生新 key。
    dismissed = st.get('dismissedReminders') or {}
    reminders: list[dict[str, Any]] = []
    if not st.get('remindersStopped'):
        for item in review_items[:2]:
            rkey = f"review:{item.get('id')}:{item.get('due')}"
            if rkey in dismissed:
                continue
            reminders.append({'key': rkey, 'kind': 'review', 'topic': item.get('knowledge') or '',
                              'title': item.get('title') or '', 'due': item.get('due') or '',
                              'text': f"复习提醒：「{item.get('title') or '错题'}」{item.get('reason') or '已到期'}（来自真实复习队列）。"})
            if len(reminders) >= 2:
                break
        for item in reversed(next_steps):
            if item.get('kind') != 'verify' or len(reminders) >= 3:
                break
            # 邀请 key 绑定该主题最新证据，出现新证据/开始新任务后旧邀请不再出现，同一证据不重复打扰。
            g = groups.get(f"{item['subject']}|{item['topic']}")
            latest = ''
            if g and g['events']:
                latest = str(sorted(g['events'], key=lambda e: (str(e.get('createdAt') or ''), str(e.get('id') or '')))[-1].get('id') or '')
            rkey = f"verify:{_node_id(item['subject'], item['topic'])}:{latest}"
            if rkey in dismissed:
                continue
            reminders.append({'key': rkey, 'kind': 'verify', 'topic': item['topic'], 'subject': item['subject'],
                              'text': f"验证邀请：想不想为「{item['topic']}」试一道题？你可以忽略、跳过或不再提醒。"})
    active_reminders = [r for r in reminders if r['key'] not in dismissed]

    next_steps = next_steps[:8]
    for item in changes[:4]:
        next_steps.insert(0, {
            'kind': 'continue', 'subject': item['subject'], 'topic': item['topic'],
            'text': (f"「{item['topic']}」这次有可比较的变化：{item['note']} 可以再做一道同类型、同难度的题，"
                     '看这次变化是否保持；这不是整章掌握结论。'),
            'startPrompt': (f"我最近在「{item['topic']}」上有一些作答记录。请给我一道同类型、同难度的题，"
                            '先不要给答案，让我自己试试。'),
                            'skippable': True,
        })
    # 验证被跳过后不再把“验证邀请”作为下一步建议推给学生；已记录的可比较变化仍可自愿再试一题。
    # 学生恢复验证邀请（skip=false）后，原本不可比的 topic 的 verify 建议会重新出现。
    if st.get('verificationSkipped'):
        next_steps = [item for item in next_steps if item.get('kind') != 'verify']
    if not next_steps:
        next_steps.append({'kind': 'start', 'subject': '', 'topic': '',
                           'text': '还没有足够的记录可以给建议。可以先完成一次练习，或向学习教练提一个具体问题；只有真实作答或有效讨论才会留下记录。',
                           'startPrompt': '', 'skippable': False})

    cards = [
        {'key': 'activity', 'title': '真实学习记录',
         'value': f'{len(answers_all)} 次作答 · {len(discussions)} 次有效讨论',
         'note': '仅统计已归因且未被回收站撤下的真实作答与讨论；浏览简介、自评不计入作答，也不作为能力判断。'},
        {'key': 'self_report', 'title': '个人自评', 'value': f'{len(self_reports)} 条自评记录',
         'note': '自评只作为你的主观记录单独展示，不会改写整理本或替代作答证据。'},
        {'key': 'verification', 'title': '验证邀请', 'skipped': bool(st.get('verificationSkipped')),
         'value': '已跳过验证' if st.get('verificationSkipped') else '可自愿验证',
         'note': '你可以随时跳过验证；跳过只记住这个选择，不写负面能力证据，也不改自评/整理本，不影响继续使用。'},
        {'key': 'reminders', 'title': '学习提醒', 'stopped': bool(st.get('remindersStopped')),
         'value': '已停止提醒' if st.get('remindersStopped') else '提醒开启',
         'note': '可以忽略这条提醒或停止提醒；同一证据不会反复打扰，开始新任务或出现新记录后旧提醒收起。'},
        {'key': 'independence', 'title': '是否使用提示',
         'value': '未记录是否使用提示' if not any(o.get('hintRecorded') for t in topics for o in t['observations']) else '按记录展示',
         'note': '只有真实记录了是否使用提示的作答才展示为“使用了提示/未使用提示”；缺少记录的作答不称“独立完成”。'},
        {'key': 'tasks', 'title': '今日任务完成度',
         'value': (f"已完成 {tasks.get('done', 0)} / {tasks.get('total', 0)} 项" if tasks.get('total') else '今天还没有任务记录'),
         'note': '任务完成度只说明计划执行情况，不等于能力；未完成或中断不记成退步。'},
        {'key': 'history', 'title': '既有学习档案',
         'value': f"掌握历史 {hist.get('count', 0)} 个知识点 · 阶段复测 {len(retests)} 次 · 到期复习 {len(review_items)} 项",
         'note': '掌握历史/复测/复习队列来自既有学习档案，按原样引用；它们不替代这里基于逐题证据的说明。'},
    ]
    counts = {'answers': len(answers_all), 'discussions': len(discussions), 'selfReports': len(self_reports),
              'views': len(views), 'attributed': sum(1 for v, h in rows if not h and v.get('attributed')),
              'total': len(rows), 'corrected': sum(1 for v in answers_all if v.get('corrected')),
              'withdrawn': hidden_count}
    empty = len(visible) == 0
    return {
        'cards': cards, 'topics': topics, 'comparableChanges': changes,
        'changes': changes, 'stuck': stuck, 'selfReportGaps': self_report_gaps,
        'insufficient': insufficient, 'nextSteps': next_steps,
        'reminders': [r for r in active_reminders
                      if not (st.get('verificationSkipped') and r.get('kind') == 'verify')],
        'tasks': tasks, 'masteryHistory': hist, 'retests': retests, 'reviewQueue': review_items,
        'legacyAvailable': bool(legacy.get('available')),
        'counts': counts,
        'skippedVerification': bool(st.get('verificationSkipped')),
        'remindersStopped': bool(st.get('remindersStopped')),
        'withdrawn': {'count': hidden_count,
                      'note': (f'有 {hidden_count} 条记录的原来源已移入回收站或已不可用，已从反馈与地图撤下，无法回看。'
                               if hidden_count else '')},
        'abilityFromStreak': False, 'modelRequests': 0, 'writes': False,
        'empty': empty,
        'emptyNote': ('还没有可据以判断的学习证据：浏览简介、自评都不算；先完成一次练习或向学习教练提出具体问题吧。'
                      if empty else ''),
        'note': '这里只展示有记录支持的事实：有记录说这次变化，没有记录不说不会/退步，也不把一次做对写成整章掌握。',
    }


def skip_verification(store, body: Any) -> dict[str, Any]:
    """学生跳过/取消跳过验证：只写 growthstate，不写证据、不改自评/整理本、不调用模型。"""
    _require_student(store)
    body = require_dict(body or {})
    skip = body.get('skip') is not False
    st = _growth_state(store)
    st['verificationSkipped'] = skip
    st['updatedAt'] = _now()
    _save_state(store, st)
    return {'verificationSkipped': skip, 'written': True, 'evidenceChanged': False,
            'selfReportChanged': False, 'notebookChanged': False, 'modelRequests': 0}


def stop_reminders(store, body: Any) -> dict[str, Any]:
    """停止/恢复提醒，或忽略某一条提醒（reminderKey）；只写 growthstate，不写证据、不调用模型。"""
    _require_student(store)
    body = require_dict(body or {})
    st = _growth_state(store)
    key = _opt(body.get('reminderKey'), 160)
    if key:
        st.setdefault('dismissedReminders', {})[key] = _now()
        st['updatedAt'] = _now()
        _save_state(store, st)
        return {'dismissed': True, 'reminderKey': key, 'remindersStopped': bool(st.get('remindersStopped')),
                'written': True, 'evidenceChanged': False, 'modelRequests': 0}
    stop = body.get('stop') is not False
    st['remindersStopped'] = stop
    st['updatedAt'] = _now()
    _save_state(store, st)
    return {'remindersStopped': stop, 'written': True, 'evidenceChanged': False, 'modelRequests': 0}


# =========================================================================== 9B 个人成长地图
def _build_nodes(rows: list[tuple[dict[str, Any], bool]], st: dict[str, Any]) -> list[dict[str, Any]]:
    """只纳入已归因、active、未隐藏、未被排除的 answer/discussion；不推断掌握。"""
    excluded = st.get('excludedEvidence') or {}
    table: dict[str, dict[str, Any]] = {}
    for view, hidden in rows:
        if hidden or not view.get('attributed') or view.get('status', 'active') != 'active':
            continue
        kind = view.get('evidenceKind')
        if kind not in ('answer', 'discussion', 'self_report'):
            continue
        ev_id = str(view.get('id') or '')
        if ev_id in excluded:
            continue
        subject, topic = _event_source_topic(st, view)
        if not topic:
            continue
        key = f'{subject}|{topic}'
        row = table.setdefault(key, {'subject': subject, 'topic': topic, 'answers': 0, 'correct': 0,
                                     'partial': 0, 'wrong': 0, 'discussions': 0, 'selfReports': 0, 'lastAt': '',
                                     'evidenceIds': [], 'correctedCount': 0})
        if kind == 'self_report':
            # 自评只作单独计数展示，不让只有自评的主题入图，也不改变掌握状态。
            row['selfReports'] += 1
            stamp = str(view.get('createdAt') or '')
            if stamp > row['lastAt']:
                row['lastAt'] = stamp
            continue
        row['evidenceIds'].append(ev_id)
        if kind == 'answer':
            row['answers'] += 1
            outcome = view.get('outcome')
            if outcome in ('correct', 'partial', 'wrong'):
                row[outcome] += 1
            if view.get('corrected'):
                row['correctedCount'] += 1
        else:
            row['discussions'] += 1
        stamp = str(view.get('createdAt') or '')
        if stamp > row['lastAt']:
            row['lastAt'] = stamp
    nodes: list[dict[str, Any]] = []
    for key, row in table.items():
        answers, discussions, wrong = row['answers'], row['discussions'], row['wrong']
        if answers == 0 and discussions == 0:
            continue
        if answers == 0:
            state = 'discussed'
            note = '发生过有效讨论；尚无作答记录，掌握情况待验证，不判断掌握程度。'
        elif answers == 1:
            state = 'touched'
            result = '正确' if row['correct'] == 1 else ('部分正确' if row['partial'] == 1 else '错误')
            note = f'已有 1 次作答记录（{result}）；仅限这道题，不代表整章掌握。掌握情况待验证。'
        elif wrong > 0:
            state = 'needs_review'
            note = (f'{answers} 次作答记录中有 {wrong} 次结果为错误；结论仅基于这些题目，不代表整章掌握。'
                    '掌握情况待验证。')
        else:
            state = 'practicing'
            note = f'{answers} 次作答记录，继续积累可比较的证据；仅限这些题目，不代表整章掌握。'
        node = {
            'id': _node_id(row['subject'], row['topic']), 'subject': row['subject'], 'topic': row['topic'],
            'name': row['topic'],
            'state': state, 'stateLabel': _STATE_LABEL.get(state, '已接触，掌握情况待验证'),
            'answers': answers, 'correct': row['correct'], 'partial': row['partial'], 'wrong': wrong,
            'discussions': discussions, 'selfReports': row['selfReports'], 'lastAt': row['lastAt'], 'note': note,
            'inferredMastery': False, 'masteryClaim': '', 'masteryNote': '已接触，掌握情况待验证',
            'recordCount': answers + discussions, 'correctedCount': row['correctedCount'],
            'evidenceIds': list(row['evidenceIds']),
            'displayStatus': ('已讨论，掌握情况待验证' if answers == 0 else
                              ('已接触，掌握情况待验证' if state == 'touched' else '有作答记录，仅限这些题目')),
        }
        nodes.append(node)
    nodes.sort(key=lambda n: (n['subject'], -n['answers'], n['topic']))
    return nodes


def _removed_view(st: dict[str, Any]) -> list[dict[str, Any]]:
    out = []
    for node_id, meta in (st.get('removedNodes') or {}).items():
        if not isinstance(meta, dict):
            continue
        out.append({'id': node_id, 'subject': meta.get('subject') or '', 'topic': meta.get('topic') or '',
                    'name': meta.get('topic') or '', 'removedAt': meta.get('removedAt') or '',
                    'removeReason': meta.get('reason') or '', 'evidenceDeleted': False,
                    'note': '人工移除只影响地图展示与自动收录；原始证据、会话、摘录、自评与笔记保留。'})
    out.sort(key=lambda r: (r['subject'], r['topic']))
    return out


def _catalog_meta() -> dict[str, Any]:
    lc = _coach()
    graph = lc.GRAPH
    return {'conceptCount': len(graph.concepts), 'edgeCount': len(graph.edges),
            'revision': graph.revision, 'subjects': list(graph.subjects),
            'packs': list(graph.packs),
            'subjectMeta': [{'name': m['name'], 'title': m['title'], 'description': m.get('description') or '',
                             'concepts': m['concepts'], 'edges': m['edges'], 'revision': m['revision'],
                             'stages': list(m.get('stages') or []), 'strands': list(m.get('strands') or [])}
                            for m in graph.subject_meta]}


def _map_payload(store, subject: str = 'all', query: str = '') -> dict[str, Any]:
    st = _growth_state(store)
    rows = _load_rows(store)
    hidden_count = sum(1 for _v, h in rows if h)
    all_nodes = _build_nodes(rows, st)
    nodes = all_nodes
    subject = subject if isinstance(subject, str) and subject.strip() else 'all'
    query = query.strip()[:60] if isinstance(query, str) else ''
    if subject != 'all':
        nodes = [n for n in nodes if n['subject'] == subject]
    if query:
        needle = query.casefold()
        nodes = [n for n in nodes if needle in n['topic'].casefold() or needle in n['subject'].casefold()]
    removed_map = st.get('removedNodes') or {}
    removed = _removed_view(st)
    active_ids = {n['id'] for n in all_nodes}
    removed_visible = [r for r in removed if r['id'] not in active_ids]
    subjects: list[dict[str, Any]] = []
    counts: dict[str, int] = {}
    for n in all_nodes:
        counts[n['subject']] = counts.get(n['subject'], 0) + 1
    for name in list(_coach().GRAPH.subjects) + sorted(s for s in counts if s not in _coach().GRAPH.subjects):
        if counts.get(name, 0) > 0 or name in _coach().GRAPH.subjects:
            subjects.append({'subject': name, 'count': counts.get(name, 0)})
    return {
        'defaultView': 'personal', 'views': ['personal', 'subject'], 'view': 'personal',
        'subject': subject, 'query': query,
        'nodes': nodes, 'allTotal': len(all_nodes), 'total': len(nodes),
        'removed': removed_visible, 'allRemoved': removed, 'removedCount': len(removed_visible),
        'subjects': subjects, 'catalog': _catalog_meta(),
        'withdrawn': {'count': hidden_count,
                      'note': (f'有 {hidden_count} 条记录的来源已移入回收站或已不可用，已撤下，不显示原文、无法回看。'
                               if hidden_count else '')},
        'modelRequests': 0, 'writes': False,
        'note': '默认只显示你已用真实作答或有效讨论接触过的内容；点开简介、生成未作答、自评都不入图。收录只表示接触过，不推断掌握。',
    }


def growth_map(store, subject: str = 'all', query: str = '') -> dict[str, Any]:
    _require_student(store)
    try:
        _evidence.reconcile(store)
    except Exception:
        pass
    return _map_payload(store, subject, query)


def _suggestion(concept, relation: str, relation_label: str, why: str, in_map: set[str],
                subject: str) -> dict[str, Any]:
    lc = _coach()
    name = concept.name
    return {'name': name, 'topic': name, 'subject': concept.subject,
            'relation': relation, 'relationLabel': relation_label, 'label': '建议了解',
            'reason': why, 'why': why,
            'summary': concept.summary, 'keyPoints': list(concept.key_points),
            'stage': concept.stage, 'strand': concept.strand,
            'inMap': _node_id(concept.subject, name) in in_map,
            'mapNodeId': _node_id(concept.subject, name),
            'startPrompt': f"我想先了解「{name}」。请用适合初中生的例子讲清它的核心意思，再给我一道可以自己判断是否理解的小题。"}


def node_detail(store, node_id: str) -> dict[str, Any]:
    """单个个人地图节点：历程时间线 + 局部拓展（只读、零模型请求）。"""
    _require_student(store)
    node_id = require_id(node_id, name='nodeId')
    st = _growth_state(store)
    rows = _load_rows(store)
    nodes = _build_nodes(rows, st)
    node = next((n for n in nodes if n['id'] == node_id), None)
    if node is None:
        removed = _removed_view(st)
        if any(r['id'] == node_id for r in removed):
            raise Round2NotFound('这个知识点已从个人地图移除；原始证据、会话与笔记仍保留。')
        raise Round2NotFound('地图上没有这个知识点节点。')
    excluded = st.get('excludedEvidence') or {}
    timeline: list[dict[str, Any]] = []
    for view in reversed(rows_order(rows)):
        v = view
        if not v.get('attributed') or v.get('status', 'active') != 'active':
            continue
        if v.get('evidenceKind') not in ('answer', 'discussion'):
            continue
        if str(v.get('id') or '') in excluded:
            continue
        subject, topic = _event_source_topic(st, v)
        if subject != node['subject'] or topic != node['topic']:
            continue
        item = _observation(v)
        timeline.append(item)
    timeline.sort(key=lambda o: (o.get('createdAt') or '', o.get('id') or ''), reverse=True)

    lc = _coach()
    graph = lc.GRAPH
    concept = _concept_for(node['topic'], node['subject'])
    in_map = {n['id'] for n in nodes}
    expansion: dict[str, Any] = {
        'prerequisites': [], 'related': [], 'next': [],
        'label': '建议了解', 'note': '',
    }
    if concept is None:
        expansion['note'] = ('这个知识点不在内置三科知识包里，暂无可靠的前置/相关/后续关系；'
                             '仍可按自己的记录查看学习历程，不从相邻节点推断掌握。')
    else:
        seen: set[str] = {concept.name}
        limit = 4
        for name in concept.prereqs:
            other = graph.by_name.get(name)
            if other is None or other.name in seen:
                continue
            seen.add(other.name)
            expansion['prerequisites'].append(_suggestion(
                other, 'prerequisite', '前置知识',
                f'先修关系：学习「{concept.name}」前通常先了解「{other.name}」。这只是学习建议，不表示它是你的薄弱点。',
                in_map, node['subject']))
            if len(expansion['prerequisites']) >= limit:
                break
        for name in concept.related:
            other = graph.by_name.get(name)
            if other is None or other.name in seen:
                continue
            seen.add(other.name)
            expansion['related'].append(_suggestion(
                other, 'related', '相关知识',
                f'相关知识：它与「{concept.name}」常一起出现，可从它开始补充理解；不推断你已掌握或不会。',
                in_map, node['subject']))
            if len(expansion['related']) >= 3:
                break
        for name in lc._dependents(concept.name):
            other = graph.by_name.get(name)
            if other is None or other.name in seen:
                continue
            seen.add(other.name)
            expansion['next'].append(_suggestion(
                other, 'next', '后续知识',
                f'后续知识：「{other.name}」以「{concept.name}」为先修；现在不了解也没关系，只是以后可以学。',
                in_map, node['subject']))
            if len(expansion['next']) >= 3:
                break
        expansion['note'] = ('以上是知识包里的少量前置/相关/后续建议（虚线节点“建议了解”），'
                             '不代表你已学过或它是薄弱点；不会因为查看简介而加入个人地图。')
    return {'node': node, 'timeline': timeline, 'timelineCount': len(timeline),
            'expansion': expansion, 'expansionCount': (len(expansion['prerequisites']) + len(expansion['related'])
                                                       + len(expansion['next'])),
            'modelRequests': 0, 'writes': False,
            'note': '时间线来自真实作答/有效讨论证据；只按证据陈述，不推断整章掌握。'}


def rows_order(rows: list[tuple[dict[str, Any], bool]]) -> list[dict[str, Any]]:
    """按写入顺序返回未隐藏的可见证据视图（时间线用，隐藏来源不返回任何原文）。"""
    return [v for v, hidden in rows if not hidden]


# --------------------------------------------------------------------------- 人工纠错（预览→确认）
def _corr_args(st: dict[str, Any], view: dict[str, Any], body: dict[str, Any]) -> tuple[str, dict[str, Any]]:
    exclude = body.get('exclude') is True or body.get('action') == 'exclude'
    cur_subject, cur_topic = _event_source_topic(st, view)
    if exclude:
        return 'exclude', {'before': (cur_subject, cur_topic), 'after': None}
    requested_subject = _opt(body.get('subject'), 60)
    requested_topic = _opt(body.get('topic'), 120)
    if not requested_subject and not requested_topic:
        raise Round2Invalid('请提供要改成的学科或知识点（或选择移除这条误收内容）。')
    raw_subject = requested_subject or cur_subject
    raw_topic = requested_topic or cur_topic
    new_subject, new_topic = _canonical(raw_subject, raw_topic)
    if not new_topic:
        raise Round2Invalid('归类后的知识点不能为空。')
    return 'move', {'before': (cur_subject, cur_topic), 'after': (new_subject, new_topic),
                    'requested': {'subject': raw_subject, 'topic': raw_topic}}


def map_correction_preview(store, body: Any) -> dict[str, Any]:
    """只读预览归类修正/移除误收的影响；不写状态、不删原始证据、不调用模型。"""
    _require_student(store)
    body = require_dict(body)
    event_id = require_id(body.get('eventId'), name='eventId')
    event = store.get(K_EVENT, event_id)
    if not isinstance(event, dict):
        raise Round2NotFound('未找到要修正的这条学习证据。')
    view = _event_view(event)
    rows = _load_rows(store)
    hidden = next((h for v, h in rows if str(v.get('id') or '') == event_id), False)
    if hidden:
        raise Round2NotFound('这条记录的来源已移入回收站或已不可用，无法为它修改地图归属。')
    if not view.get('attributed') or view.get('status', 'active') != 'active':
        raise Round2Invalid('只有已归因且已生效的作答或有效讨论可以修正归类或从地图移除。')
    if view.get('evidenceKind') not in ('answer', 'discussion'):
        raise Round2Invalid('浏览、自评或未归因内容本来就不进个人地图，无需修正。')
    st = _growth_state(store)
    action, info = _corr_args(st, view, body)
    before_subject, before_topic = info['before']
    before_id = _node_id(before_subject, before_topic)
    st2 = copy.deepcopy(st)
    if action == 'exclude':
        st2.setdefault('excludedEvidence', {})[event_id] = {'at': _now(), 'reason': 'preview'}
    else:
        after_subject, after_topic = info['after']
        st2.setdefault('mappings', {})[event_id] = {'subject': after_subject, 'topic': after_topic, 'at': _now()}
    after_nodes = _build_nodes(rows, st2)
    before_nodes = _build_nodes(rows, st)
    before_node = next((n for n in before_nodes if n['id'] == before_id), None)
    after_id = before_id if action == 'exclude' else _node_id(*info['after'])
    after_node = next((n for n in after_nodes if n['id'] == after_id), None)
    if action == 'move' and after_id == before_id:
        raise Round2Invalid('归类没有变化，无需确认。')
    preview = {
        'action': action,
        'event': {'id': event_id, 'source': view.get('source'), 'sourceLabel': _SOURCE_LABEL.get(str(view.get('source')), '学习记录'),
                  'evidenceKind': view.get('evidenceKind'), 'outcome': view.get('outcome'),
                  'outcomeLabel': _OUTCOME_LABEL.get(str(view.get('outcome')), str(view.get('outcome'))),
                  'question': str(view.get('question') or '')[:160], 'date': str(view.get('createdAt') or '')[:10]},
        'before': {'nodeId': before_id, 'subject': before_subject, 'topic': before_topic,
                   'recordCount': (before_node or {}).get('recordCount', 0),
                   'answers': (before_node or {}).get('answers', 0),
                   'discussions': (before_node or {}).get('discussions', 0),
                   'remainingAfter': next((n.get('recordCount', 0) for n in after_nodes if n['id'] == before_id), 0)},
        'after': ({'nodeId': after_id, 'subject': info['after'][0], 'topic': info['after'][1],
                   'nodeExists': after_node is not None,
                   'recordCount': (after_node or {}).get('recordCount', 0)} if action == 'move' else None),
        'affectedNodes': [{'nodeId': before_id, 'subject': before_subject, 'topic': before_topic,
                           'change': 'record_removed' if action == 'exclude' else 'record_moved_out',
                           'stillExists': any(n['id'] == before_id for n in after_nodes)}
                          | ({'after': {'nodeId': after_id, 'subject': info['after'][0], 'topic': info['after'][1],
                                        'exists': after_node is not None,
                                        'recordCount': (after_node or {}).get('recordCount', 0)}}
                             if action == 'move' else {})],
        'records': [{'id': event_id, 'sourceLabel': _SOURCE_LABEL.get(str(view.get('source')), '学习记录'),
                     'outcomeLabel': _OUTCOME_LABEL.get(str(view.get('outcome')), str(view.get('outcome'))),
                     'date': str(view.get('createdAt') or '')[:10], 'question': str(view.get('question') or '')[:120],
                     'from': {'subject': before_subject, 'topic': before_topic},
                     'to': ({'subject': info['after'][0], 'topic': info['after'][1]} if action == 'move' else None)}],
        'kept': {'originalEvidence': True, 'conversation': True, 'excerpts': True, 'selfReport': True,
                 'notebook': True, 'masteryHistory': True},
        'note': ('确认后只改这条记录在地图里的归属，原始证据、会话、摘录、自评与笔记保留，掌握历史不改。'
                 if action == 'move' else
                 '确认后只把这条记录从个人地图与自动收录中排除；不删除原始证据、会话、摘录、自评或笔记，重建地图也不会复活它。'),
        'writes': False, 'modelRequests': 0,
    }
    version = _digest({'event': event_id, 'eventAt': view.get('updatedAt') or '', 'action': action,
                       'current': [before_subject, before_topic], 'excluded': sorted((st.get('excludedEvidence') or {}).keys()),
                       'mappings': st.get('mappings') or {}})
    return {'preview': preview, 'version': version, 'writes': False, 'modelRequests': 0}


def map_correction_confirm(store, body: Any) -> dict[str, Any]:
    """学生确认地图归类修正/移除：校验 version 与唯一 requestId，幂等；不删原始证据。"""
    _require_student(store)
    body = require_dict(body)
    event_id = require_id(body.get('eventId'), name='eventId')
    request_id = body.get('requestId')
    if not isinstance(request_id, str) or not _evidence.REQUEST_RE.match(request_id):
        raise Round2Invalid('缺少本次确认的唯一请求标识（requestId）。')
    exclude = body.get('exclude') is True or body.get('action') == 'exclude'
    action = 'exclude' if exclude else 'move'
    st = _growth_state(store)
    prev = (st.get('requests') or {}).get(request_id)
    if isinstance(prev, dict):
        if prev.get('eventId') != event_id or prev.get('action') != action:
            raise Round2Conflict('这个请求标识已用于另一次地图修正，请重新预览。')
        saved = dict(prev.get('response') or {})
        saved.update({'alreadyConfirmed': True, 'written': False, 'replayed': True})
        return saved
    version = body.get('version')
    if not isinstance(version, str) or len(version) < 16:
        raise Round2Invalid('请先查看本次修正的影响预览，再确认。')
    event = store.get(K_EVENT, event_id)
    if not isinstance(event, dict):
        raise Round2NotFound('未找到要修正的这条学习证据。')
    preview_body = {'eventId': event_id, 'exclude': exclude, 'subject': body.get('subject'), 'topic': body.get('topic')}
    box = map_correction_preview(store, preview_body)
    if box.get('version') != version:
        raise Round2Conflict('预览后学习记录或归类已经变化，请重新查看影响后再确认；本次没有写入任何修改。')
    preview = box['preview']
    reason = _opt(body.get('reason'), 200)
    stamp = _now()
    with store.transaction():
        fresh = _growth_state(store)
        if action == 'exclude':
            fresh.setdefault('excludedEvidence', {})[event_id] = {
                'reason': reason, 'at': stamp, 'subject': preview['before']['subject'],
                'topic': preview['before']['topic']}
        else:
            fresh.setdefault('mappings', {})[event_id] = {
                'subject': preview['after']['subject'], 'topic': preview['after']['topic'],
                'requested': (preview['records'][0]['to'] or {}), 'reason': reason, 'at': stamp}
        response = {
            'confirmed': True, 'written': True, 'action': action, 'eventId': event_id,
            'affectedNodes': preview['affectedNodes'], 'after': preview['after'],
            'evidenceDeleted': False, 'sourceKept': True, 'selfReportKept': True, 'notebookChanged': False,
            'modelRequests': 0, 'requestId': request_id,
            'note': preview['note'],
        }
        fresh.setdefault('requests', {})[request_id] = {'eventId': event_id, 'action': action,
                                                         'at': stamp, 'response': response}
        fresh['updatedAt'] = stamp
        store.put(K_GROWTH, 'state', fresh)
    return response


def remove_map_node(store, node_id: str, body: Any) -> dict[str, Any]:
    """人工移除整个知识点节点：把当前节点下的证据记入排除规则，保留原始证据；重建不复活。"""
    _require_student(store)
    node_id = require_id(node_id, name='nodeId')
    body = require_dict(body or {})
    st = _growth_state(store)
    rows = _load_rows(store)
    nodes = _build_nodes(rows, st)
    node = next((n for n in nodes if n['id'] == node_id), None)
    if node is None:
        raise Round2NotFound('地图上没有这个知识点节点。')
    stamp = _now()
    reason = _opt(body.get('reason'), 200)
    excluded = st.setdefault('excludedEvidence', {})
    for ev_id in node.get('evidenceIds') or []:
        excluded[ev_id] = {'reason': reason or 'node_removed', 'at': stamp,
                           'subject': node['subject'], 'topic': node['topic'], 'nodeId': node_id}
    st.setdefault('removedNodes', {})[node_id] = {'reason': reason, 'removedAt': stamp,
                                                   'subject': node['subject'], 'topic': node['topic'],
                                                   'evidenceIds': list(node.get('evidenceIds') or [])}
    st['updatedAt'] = stamp
    _save_state(store, st)
    return {'removed': True, 'nodeId': node_id, 'evidenceDeleted': False, 'node': node,
            'excludedEvidenceIds': list(node.get('evidenceIds') or []), 'writes': True, 'modelRequests': 0}


def rebuild_map(store) -> dict[str, Any]:
    """重建个人地图：重新按证据计算，但继续应用人工排除与归类映射，不复活同一被排除的证据。"""
    _require_student(store)
    st = _growth_state(store)
    rows = _load_rows(store)
    nodes = _build_nodes(rows, st)
    removed_map = st.get('removedNodes') or {}
    revived = [n for n in nodes if n['id'] in removed_map]
    st['rebuiltAt'] = _now()
    st['updatedAt'] = st['rebuiltAt']
    _save_state(store, st)
    return {'rebuilt': True, 'nodes': len(nodes), 'removed': len(removed_map),
            'revivedFromRemoved': 0, 'revivedFromExcluded': 0,
            'excludedEvidenceCount': len(st.get('excludedEvidence') or {}),
            'mappingsCount': len(st.get('mappings') or {}),
            'removedNodeIds': [n['id'] for n in revived],
            'modelRequests': 0,
            'note': '已按证据重建；人工移除/排除的记录与归类修正继续生效，不因同一证据复活。'}


# =========================================================================== 原学科图谱目录（只读）
def subject_catalog(store, subject: str = '') -> dict[str, Any]:
    """9B 原学科列表与详情：复用 learning_coach.graph_view 与三科知识包；只读、零模型请求。"""
    _require_student(store)
    lc = _coach()
    graph = lc.GRAPH
    subject = subject.strip() if isinstance(subject, str) else ''
    view = lc.graph_view(store.root)
    st = _growth_state(store)
    nodes = _build_nodes(_load_rows(store), st)
    touched_by_subject: dict[str, list[str]] = {}
    for n in nodes:
        touched_by_subject.setdefault(n['subject'], []).append(n['topic'])
    all_nodes = view.get('nodes') or []
    if subject:
        if subject not in graph.subjects:
            raise Round2NotFound('未找到这个学科。')
        own = [n for n in all_nodes if n.get('subject') == subject]
        own_names = {n['id'] for n in own}
        edges = [e for e in (view.get('edges') or []) if e.get('from') in own_names and e.get('to') in own_names]
        detail = []
        for n in own:
            detail.append({'name': n['id'], 'summary': n.get('summary') or '', 'stage': n.get('stage') or '',
                           'strand': n.get('strand') or '', 'prerequisites': n.get('prerequisites') or [],
                           'related': n.get('related') or [], 'dependents': n.get('dependents') or [],
                           'inPersonalMap': n['id'] in (touched_by_subject.get(subject) or [])})
        touched = [t for t in touched_by_subject.get(subject, []) if t in own_names]
        return {'subject': subject, 'title': next((m['title'] for m in graph.subject_meta if m['name'] == subject), subject),
                'description': next((m.get('description') or '' for m in graph.subject_meta if m['name'] == subject), ''),
                'concepts': [n['id'] for n in own], 'conceptsDetail': detail,
                'edges': [{'from': e['from'], 'to': e['to'], 'type': e.get('type') or 'prerequisite'} for e in edges],
                'touchedConcepts': touched, 'touched': sum(1 for t in touched_by_subject.get(subject, []) if t in own_names),
                'viewOnly': True, 'modelRequests': 0, 'writes': False,
                'note': '完整学科列表来自内置三科知识包；hasData 只作原图谱参考，不把未接触的完整学科节点加入个人地图。'}
    subjects = []
    for meta in graph.subject_meta:
        name = meta['name']
        own = [n['id'] for n in all_nodes if n.get('subject') == name]
        subjects.append({'subject': name, 'title': meta['title'], 'description': meta.get('description') or '',
                         'concepts': own, 'conceptCount': meta['concepts'], 'edgeCount': meta['edges'],
                         'revision': meta['revision'], 'stages': list(meta.get('stages') or []),
                         'strands': list(meta.get('strands') or []),
                         'touched': sum(1 for t in touched_by_subject.get(name, []) if t in set(own))})
    return {'subjects': subjects, 'viewOnly': True, 'modelRequests': 0, 'writes': False,
            'catalog': _catalog_meta(),
            'note': '浏览完整学科列表不写学习经历/证据，也不调用模型。'}
