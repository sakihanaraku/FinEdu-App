"""遗忘曲线记忆模型：纯函数，无 IO、无第三方依赖。

每个记忆条目（一个知识点或一道错题）只保存一个记忆强度 ``stability``（单位：天）：

* 保留率 ``R(t) = exp(-t / S)``，``t`` 是距上次复习的天数，遗忘风险 = ``1 - R``；
* 保留率降到 :data:`REVIEW_THRESHOLD` 就该复习，下一次间隔由 ``S`` 直接算出；
* 每次观测（自评或判分）按四档结果更新 ``S``，隔得越久才复习、强度涨得越多（间隔效应）。

学习教练（``backend/learning_coach.py``）负责读写条目、挑选每日内容并落盘，本模块只做计算。
"""

from __future__ import annotations

import math
from datetime import date, timedelta

# 保留率降到这个水平就该复习了。
REVIEW_THRESHOLD = 0.7
MIN_STABILITY = 0.8
MAX_STABILITY = 180.0
MAX_INTERVAL = 120
# 没有掌握度记录时按这个值起算。
DEFAULT_MASTERY = 0.35
# 只有掌握度、没有任何时间证据时，按「这么多天没复习」起算。
COLD_START_DAYS = 3

RISK_HIGH = 0.65
RISK_MEDIUM = 0.4

# 得分低于这个值算「忘记」：强度回退，间隔固定为 1 天。
LAPSE_BELOW = 0.5
LAPSE_FACTOR = 0.4
LAPSE_INTERVAL = 1
# (最低得分, 档位, 强度增长系数, 固定加成)；S' = S · (1 + 系数 · (1 − R) + 加成)。
BANDS = (
    (1.0, 'easy', 1.3, 0.3),
    (0.8, 'good', 0.9, 0.15),
    (0.5, 'hard', 0.35, 0.0),
)
_LN = math.log(1 / REVIEW_THRESHOLD)


def _is_number(value) -> bool:
    return isinstance(value, (int, float)) and not isinstance(value, bool)


def _is_int(value) -> bool:
    return isinstance(value, int) and not isinstance(value, bool)


def _int(value, default: int = 0) -> int:
    return value if _is_int(value) and value >= 0 else default


def clamp(value: float, low: float, high: float) -> float:
    return max(low, min(high, value))


def parse_date(value) -> date | None:
    """Read the leading ``YYYY-MM-DD`` of a string; anything else is ``None``."""
    if not isinstance(value, str):
        return None
    try:
        return date.fromisoformat(value[:10])
    except ValueError:
        return None


def retention(stability: float, days: float) -> float:
    """保留率 R(t) = exp(−t / S)."""
    if not _is_number(stability) or stability <= 0:
        return 0.0
    return math.exp(-max(0.0, float(days)) / float(stability))


def risk_level(risk: float) -> str:
    if risk >= RISK_HIGH:
        return 'high'
    if risk >= RISK_MEDIUM:
        return 'medium'
    return 'low'


def interval_for(stability: float) -> int:
    """距离保留率降到复习阈值还有几天（四舍五入，至少 1 天）。"""
    return max(1, min(MAX_INTERVAL, int(float(stability) * _LN + 0.5)))


def stability_for_interval(interval) -> float:
    """由复习间隔反算记忆强度（换算旧条目用）。"""
    days = float(interval) if _is_number(interval) and interval > 0 else 1.0
    return clamp(days / _LN, MIN_STABILITY, MAX_STABILITY)


def stability_for_stage(stage) -> float:
    """由学习档案里的错题复习阶段推算记忆强度（stage 1 即间隔 1 天）。"""
    return stability_for_interval(min(MAX_INTERVAL, max(1, 2 ** max(0, _int(stage, 1) - 1))))


def initial_stability(mastery) -> float:
    """冷启动：掌握度越高，初始记忆强度越大。"""
    value = clamp(float(mastery), 0.0, 1.0) if _is_number(mastery) else DEFAULT_MASTERY
    return clamp(1 + 6 * value, MIN_STABILITY, MAX_STABILITY)


def band(score: float) -> str:
    """观测得分落在哪一档：again / hard / good / easy。"""
    if score < LAPSE_BELOW:
        return 'again'
    return next(name for bound, name, _growth, _bonus in BANDS if score >= bound)


def new_memory(stability: float, last_review: date, due: date | None = None) -> dict:
    """建一条记忆条目；``due`` 是外部（学习档案）给出的下次复习日期，给了就以它为准。"""
    interval = interval_for(stability)
    if due is None:
        due = last_review + timedelta(days=interval)
    else:
        interval = max(1, (due - last_review).days)
    return {'stability': round(float(stability), 2), 'reps': 0, 'lapses': 0,
            'lastReview': last_review.isoformat(), 'lastResult': '', 'due': due.isoformat(),
            'interval': interval}


def is_memory(entry) -> bool:
    """条目是否已经是记忆条目（带记忆强度和上次复习日期）。"""
    return (isinstance(entry, dict) and _is_number(entry.get('stability'))
            and parse_date(entry.get('lastReview')) is not None)


def ensure(entry, *, stability: float, last_review: date, due: date | None = None) -> dict:
    """返回 ``entry`` 对应的记忆条目。

    已是记忆条目的原样返回；旧格式（interval / ease，没有 stability）按其间隔换算；
    其余按 ``stability`` 与 ``last_review`` 新建。``due`` 是学习档案记录的下次复习日期，
    给了就以它为准。
    """
    if is_memory(entry):
        return entry
    reps = lapses = 0
    last_result = ''
    last = last_review
    if isinstance(entry, dict):
        interval = entry.get('interval')
        if _is_int(interval) and interval > 0:
            stability = stability_for_interval(interval)
        last = parse_date(entry.get('lastReview')) or last_review
        if due is None:
            due = parse_date(entry.get('due'))
        reps = _int(entry.get('reps'))
        lapses = _int(entry.get('lapses'))
        last_result = str(entry.get('lastResult') or '')[:16]
    record = new_memory(stability, last, due)
    record.update(reps=reps, lapses=lapses, lastResult=last_result)
    return record


def review(memory: dict, score: float, today: date) -> dict:
    """记一次观测（得分 0–1），返回更新后的记忆条目。"""
    stability = float(memory.get('stability') or MIN_STABILITY)
    last = parse_date(memory.get('lastReview')) or today
    now = retention(stability, (today - last).days)
    q = clamp(float(score), 0.0, 1.0) if _is_number(score) else 0.0
    lapses = _int(memory.get('lapses'))
    if q < LAPSE_BELOW:
        stability = max(MIN_STABILITY, stability * LAPSE_FACTOR)
        reps = 0
        lapses += 1
        interval = LAPSE_INTERVAL
    else:
        _bound, _name, growth, bonus = next(item for item in BANDS if q >= item[0])
        stability = clamp(stability * (1 + growth * (1 - now) + bonus), MIN_STABILITY, MAX_STABILITY)
        reps = _int(memory.get('reps')) + 1
        interval = interval_for(stability)
    return {'stability': round(stability, 2), 'reps': reps, 'lapses': lapses,
            'lastReview': today.isoformat(), 'lastResult': band(q),
            'due': (today + timedelta(days=interval)).isoformat(), 'interval': interval}


def predict(memory: dict, today: date) -> dict:
    """今天这个条目还记得多少：保留率、遗忘风险、是否到期。"""
    stability = float(memory.get('stability') or MIN_STABILITY)
    last = parse_date(memory.get('lastReview'))
    days = max(0, (today - last).days) if last is not None else 0
    now = retention(stability, days)
    risk = 1 - now
    due = parse_date(memory.get('due'))
    if due is None:
        due = (last or today) + timedelta(days=interval_for(stability))
    overdue = (today - due).days
    return {'retention': round(now, 2), 'risk': round(risk, 2), 'level': risk_level(risk),
            'daysSince': days, 'stability': round(stability, 1), 'due': due.isoformat(),
            'interval': _int(memory.get('interval'), interval_for(stability)),
            'overdue': overdue, 'dueToday': overdue >= 0}
