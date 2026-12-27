"""掌握度模型：纯函数，无 IO、无第三方依赖。

掌握度在 logit 空间更新。记 ``θ = logit(掌握度)``，题目难度 ``b``，证据质量 ``q``，得分 ``s``（0–1）：

* 预期做对概率 ``p = σ(θ − b)``；
* 一次观测（n 道题）的步长 ``Δθ = η · Σ qᵢ(sᵢ − pᵢ) / √(Σ qᵢ)``，单次上限 ``|Δθ| ≤ 1.2``；
* 信息量 ``J ← J · 2^(−Δt / 半衰期) + Σ qᵢ · pᵢ(1 − pᵢ)``；
* 置信度 ``σ = 1 / √(1/σ₀² + J)``，90% 区间 ``[σ(θ − 1.645σ), σ(θ + 1.645σ)]``，不确定度 ``u = σ / σ₀``。

学习教练（``backend/learning_coach.py``）负责读写历史点与学习档案，本模块只做计算。
"""

from __future__ import annotations

from datetime import date
import math
import re
from typing import NamedTuple

# 先验：无证据时的起点与最大不确定度。
PRIOR_MASTERY = 0.35
PRIOR_THETA = math.log(PRIOR_MASTERY / (1 - PRIOR_MASTERY))
PRIOR_SIGMA = 1.2
# 步长与单次上限。
ETA = 0.9
MAX_STEP = 1.2
# 难度刻度：b = (d − 0.5) × DIFFICULTY_SCALE，d ∈ [DIFFICULTY_MIN, DIFFICULTY_MAX]。
DIFFICULTY_SCALE = 3.0
DIFFICULTY_MIN = 0.05
DIFFICULTY_MAX = 0.95
# 信息量随时间衰减的半衰期（天）。
INFO_HALF_LIFE_DAYS = 45.0
# 90% 区间对应的标准差倍数。
Z90 = 1.645
# 置信分档（按 σ）：≤ 0.45 高；≤ 0.8 中；其余低。
CONFIDENCE_HIGH = 0.45
CONFIDENCE_MEDIUM = 0.8
# 难度未知时按中档处理，证据质量打 8 折。
UNKNOWN_DIFFICULTY_FACTOR = 0.8
# 历史点模型版本；缺省（空串）视为旧算法。
MODEL_V2 = 'v2'
# 证据种类：判分题、自评题、外部写入。
KIND_GRADED = 'graded'
KIND_SELF = 'self'
KIND_EXTERNAL = 'external'

_EPSILON = 1e-6


class Evidence(NamedTuple):
    """一条证据：一道题的得分、证据质量与题目难度（None 为未知）。"""

    score: float
    quality: float
    difficulty: float | None = None
    kind: str = KIND_GRADED


def clamp(value: float, low: float = 0.0, high: float = 1.0) -> float:
    return max(low, min(high, value))


def logit(p: float) -> float:
    """logit(p)；p 夹到 [1e-6, 1 − 1e-6]，避免 0 / 1 变成无穷大。"""
    p = clamp(float(p), _EPSILON, 1 - _EPSILON)
    return math.log(p / (1 - p))


def sigmoid(x: float) -> float:
    """σ(x)，对大 |x| 数值稳定。"""
    x = float(x)
    if x >= 0:
        return 1 / (1 + math.exp(-x))
    exp_x = math.exp(x)
    return exp_x / (1 + exp_x)


def sigma_of(info: float) -> float:
    """由信息量算标准差：σ = 1 / √(1/σ₀² + J)。"""
    return 1 / math.sqrt(1 / PRIOR_SIGMA ** 2 + max(0.0, float(info)))


def uncertainty(sigma: float) -> float:
    """不确定度 u = σ / σ₀（1 = 完全没有证据）。"""
    return clamp(float(sigma) / PRIOR_SIGMA, 0.0, 1.0)


def confidence_level(sigma: float) -> str:
    """置信分档：σ ≤ 0.45 高；≤ 0.8 中；其余低。"""
    if sigma <= CONFIDENCE_HIGH:
        return 'high'
    if sigma <= CONFIDENCE_MEDIUM:
        return 'medium'
    return 'low'


def interval(theta: float, sigma: float) -> tuple[float, float]:
    """90% 置信区间 [σ(θ − 1.645σ), σ(θ + 1.645σ)]。"""
    return sigmoid(theta - Z90 * sigma), sigmoid(theta + Z90 * sigma)


def difficulty_logit(difficulty: float | None) -> float:
    """难度刻度 b = (d − 0.5) × 3.0；未知按中档（b = 0）。"""
    if difficulty is None:
        return 0.0
    return (clamp(float(difficulty), DIFFICULTY_MIN, DIFFICULTY_MAX) - 0.5) * DIFFICULTY_SCALE


def difficulty_band(difficulty: float | None) -> str:
    """难度分档：< 0.35 基础；0.35–0.65 中档；> 0.65 挑战；未知 unknown。"""
    if difficulty is None:
        return 'unknown'
    if difficulty < 0.35:
        return 'easy'
    if difficulty <= 0.65:
        return 'medium'
    return 'hard'


def decay(info: float, days: float) -> float:
    """信息量老化：J · 2^(−Δt / 半衰期)。"""
    return max(0.0, float(info)) * 2 ** (-max(0.0, float(days)) / INFO_HALF_LIFE_DAYS)


def expected(theta: float, b: float) -> float:
    """预期做对概率 p = σ(θ − b)。"""
    return sigmoid(theta - b)


def information(theta: float, evidence: list[Evidence]) -> float:
    """一次观测带来的信息量 Σ qᵢ · pᵢ(1 − pᵢ)；质量为 0 的证据（空白作答）不计。"""
    gain = 0.0
    for item in evidence:
        if item.quality <= 0:
            continue
        p = expected(theta, difficulty_logit(item.difficulty))
        gain += item.quality * p * (1 - p)
    return gain


def snapshot(theta: float, info: float) -> dict:
    """给定 θ 与信息量，返回当前的置信状态。"""
    sigma = sigma_of(info)
    low, high = interval(theta, sigma)
    return {'theta': theta, 'value': sigmoid(theta), 'info': info, 'sigma': sigma, 'low': low, 'high': high,
            'confidence': confidence_level(sigma), 'uncertainty': uncertainty(sigma)}


def update(theta: float, info: float, evidence: list[Evidence], days: float = 0.0) -> dict:
    """一次观测（多道题）之后的新状态。

    ``days`` 是距上次观测的天数（先老化信息量）。返回 ``theta`` / ``value`` / ``step`` / ``info`` /
    ``sigma`` / ``low`` / ``high`` / ``confidence`` / ``uncertainty``。质量为 0 的证据既不产生步长、
    也不加信息量。
    """
    info = decay(info, days)
    raw = 0.0
    weight = 0.0
    for item in evidence:
        if item.quality <= 0:
            continue
        p = expected(theta, difficulty_logit(item.difficulty))
        raw += item.quality * (clamp(float(item.score)) - p)
        weight += item.quality
    step = ETA * raw / math.sqrt(weight) if weight > 0 else 0.0
    step = clamp(step, -MAX_STEP, MAX_STEP)
    return {**snapshot(theta + step, info + information(theta, evidence)), 'step': step}


# --------------------------------------------------------------------------- difficulty

AI_DIFFICULTY = {'easy': 0.3, 'medium': 0.5, 'hard': 0.75}
# 题型基础分。
BASE_ONLY_COEFFICIENT = 0.15
BASE_SHIFT = 0.35
BASE_INEQUALITY = 0.40
BASE_CONCEPT = 0.40
BASE_QUADRATIC = 0.55
BASE_OTHER = 0.40
# 修正项（可叠加）。
BONUS_PAREN = 0.12
BONUS_BOTH_SIDES = 0.12
BONUS_MINUS_TWO = 0.05
BONUS_MINUS_THREE = 0.10
BONUS_BIG_NUMBER = 0.05
BONUS_MULTI_ANSWER = 0.05
BONUS_NON_NUMERIC_ANSWER = 0.05

_ONLY_COEFFICIENT = re.compile(r'^解方程[:：]?-?\d*[xX]=-?\d+$')
_PAREN_WITH_TERM = re.compile(r'\([^()]*[0-9xX][^()]*\)')
_NUMBER = re.compile(r'-?\d+')
_NUMERIC_ANSWER = re.compile(r'-?\d+(?:\.\d+)?')
_INEQUALITY_SIGNS = ('<', '>', '≤', '≥', '≦', '≧')


def _base_difficulty(text: str, is_choice: bool) -> float:
    """题型基础分。``text`` 是去掉空格后的题干。"""
    if is_choice:
        return BASE_CONCEPT
    lowered = text.lower()
    if 'x²' in text or 'x^2' in lowered or 'x**2' in lowered:
        return BASE_QUADRATIC
    if any(sign in text for sign in _INEQUALITY_SIGNS):
        return BASE_INEQUALITY
    if text.startswith('解方程'):
        if _ONLY_COEFFICIENT.match(text):
            return BASE_ONLY_COEFFICIENT
        if 'x' in lowered and '=' in text:
            return BASE_SHIFT
    return BASE_OTHER


def infer_difficulty(item: dict) -> float | None:
    """只看题目本身，返回 0.05–0.95 的难度分；自评题与无法识别的题目返回 None（未知）。"""
    if not isinstance(item, dict) or item.get('type') == 'selfcheck':
        return None
    if not str(item.get('type') or '').strip() or not str(item.get('stem') or '').strip():
        return None
    given = str(item.get('difficulty') or '').strip().lower()
    if given in AI_DIFFICULTY:
        return AI_DIFFICULTY[given]
    stem = str(item.get('stem') or '')
    answer = str(item.get('answer') or '')
    is_choice = item.get('type') == 'choice'
    text = stem.replace(' ', '')
    score = _base_difficulty(text, is_choice)
    if _PAREN_WITH_TERM.search(stem):
        score += BONUS_PAREN
    if '=' in text and 'x' in text.lower():
        left, _, right = text.rpartition('=')
        if 'x' in left.lower() and 'x' in right.lower():
            score += BONUS_BOTH_SIDES
    minus = stem.count('-') + stem.count('−')
    if minus >= 3:
        score += BONUS_MINUS_THREE
    elif minus == 2:
        score += BONUS_MINUS_TWO
    numbers = [abs(int(value)) for value in _NUMBER.findall(stem)]
    if numbers and max(numbers) >= 10:
        score += BONUS_BIG_NUMBER
    if not is_choice:
        if ',' in answer or '，' in answer:
            score += BONUS_MULTI_ANSWER
        if not _NUMERIC_ANSWER.fullmatch(answer.strip()):
            score += BONUS_NON_NUMERIC_ANSWER
    return round(clamp(score, DIFFICULTY_MIN, DIFFICULTY_MAX), 2)


# --------------------------------------------------------------------------- evidence quality

QUALITY_DETERMINISTIC = 0.9
QUALITY_TEXT = 0.6
QUALITY_SELF = 0.5
QUALITY_EXTERNAL = 0.6
DETERMINISTIC_METHODS = frozenset({'identical', 'numeric', 'symbolic', 'sampled', 'solutions', 'intervals',
                                   'number', 'mismatch', 'unparsed', 'unverified', 'choice'})


def evidence_quality(method: str) -> float:
    """判分方式 → 证据质量：确定性判分与选择题 0.9，文本匹配 0.6，自评 0.5，外部写入 0.6。"""
    if method == 'self-rating':
        return QUALITY_SELF
    if method == 'external':
        return QUALITY_EXTERNAL
    if method in DETERMINISTIC_METHODS:
        return QUALITY_DETERMINISTIC
    return QUALITY_TEXT


def evidence_of(score: float, method: str, difficulty: float | None) -> Evidence:
    """把一次判分结果变成一条证据；难度未知时质量打 8 折。"""
    quality = evidence_quality(method)
    if difficulty is None:
        quality *= UNKNOWN_DIFFICULTY_FACTOR
    if method == 'self-rating':
        kind = KIND_SELF
    elif method == 'external':
        kind = KIND_EXTERNAL
    else:
        kind = KIND_GRADED
    return Evidence(score=clamp(float(score)), quality=round(quality, 4), difficulty=difficulty, kind=kind)


def summarize(evidence: list[Evidence]) -> dict:
    """证据聚合：判分题数、自评题数、平均质量、平均难度（只算已知难度）与难度分档。"""
    graded = [item for item in evidence if item.kind == KIND_GRADED]
    self_items = [item for item in evidence if item.kind == KIND_SELF]
    known = [float(item.difficulty) for item in graded if item.difficulty is not None]
    bands = {'easy': 0, 'medium': 0, 'hard': 0, 'unknown': 0}
    for item in graded:
        bands[difficulty_band(item.difficulty)] += 1
    quality = sum(item.quality for item in evidence) / len(evidence) if evidence else 0.0
    return {'items': len(graded), 'selfItems': len(self_items), 'quality': round(quality, 2),
            'difficulty': round(sum(known) / len(known), 2) if known else None, 'bands': bands}


def point_fields(theta: float, info: float) -> dict:
    """历史点里的置信字段：信息量、标准差与 90% 区间端点。"""
    snap = snapshot(theta, info)
    return {'info': round(snap['info'], 4), 'sigma': round(snap['sigma'], 4),
            'low': round(snap['low'], 3), 'high': round(snap['high'], 3)}


def point_detail(evidence: list[Evidence], theta: float, info: float) -> dict:
    """一个 v2 历史点的全部字段：证据聚合 + 这次观测之后的置信状态。"""
    return {'model': MODEL_V2, **summarize(evidence), **point_fields(theta, info)}


def merge_detail(old: dict, new: dict) -> dict:
    """同日同来源的重复提交并入最后一个历史点：题数相加，质量与难度按题数加权平均。

    ``info`` / ``sigma`` / ``low`` / ``high`` 以 ``new`` 为准（调用方已把旧点的信息量算进 ``new``）。
    """
    old = old if isinstance(old, dict) else {}
    new = new if isinstance(new, dict) else {}

    def count(detail: dict) -> int:
        return int(detail.get('items') or 0) + int(detail.get('selfItems') or 0)

    def known(detail: dict) -> int:
        bands = detail.get('bands')
        bands = bands if isinstance(bands, dict) else {}
        return sum(int(bands.get(name) or 0) for name in ('easy', 'medium', 'hard'))

    def number(detail: dict, key: str) -> float:
        value = detail.get(key)
        return float(value) if isinstance(value, (int, float)) and not isinstance(value, bool) else 0.0

    old_count, new_count = count(old), count(new)
    total = old_count + new_count
    old_known, new_known = known(old), known(new)
    old_bands = old.get('bands') if isinstance(old.get('bands'), dict) else {}
    new_bands = new.get('bands') if isinstance(new.get('bands'), dict) else {}
    bands = {name: int(old_bands.get(name) or 0) + int(new_bands.get(name) or 0)
             for name in ('easy', 'medium', 'hard', 'unknown')}
    if total:
        quality = (number(old, 'quality') * old_count + number(new, 'quality') * new_count) / total
    else:
        quality = number(new, 'quality')
    if old_known + new_known:
        difficulty = (number(old, 'difficulty') * old_known + number(new, 'difficulty') * new_known) / (old_known + new_known)
    else:
        difficulty = new.get('difficulty')
    return {'model': MODEL_V2,
            'items': int(old.get('items') or 0) + int(new.get('items') or 0),
            'selfItems': int(old.get('selfItems') or 0) + int(new.get('selfItems') or 0),
            'quality': round(quality, 2),
            'difficulty': round(difficulty, 2) if isinstance(difficulty, (int, float)) else None,
            'bands': bands, 'info': new.get('info'), 'sigma': new.get('sigma'),
            'low': new.get('low'), 'high': new.get('high')}


# --------------------------------------------------------------------------- legacy points & replay

LEGACY_NEW_WEIGHT = 0.3
LEGACY_SOURCES_SELF = frozenset({'错题复习', '无提示回忆'})
LEGACY_SOURCES_GRADED = frozenset({'变式训练', '阶段复测', '遗忘复习'})
LEGACY_SOURCE_ARCHIVE = '学习档案'
LEGACY_QUALITY_SELF = 0.5
LEGACY_QUALITY_GRADED = 0.9
LEGACY_QUALITY_ARCHIVE = 0.6


def legacy_score(value: float, delta: float) -> float:
    """反解旧算法当时的观测得分：s = clamp((value − 0.7 · before) / 0.3)，before = value − delta。"""
    before = float(value) - float(delta or 0.0)
    return clamp((float(value) - (1 - LEGACY_NEW_WEIGHT) * before) / LEGACY_NEW_WEIGHT)


def legacy_quality(source: str) -> float:
    """旧点按来源映射证据质量：自评 0.5、判分 0.9、学习档案 0.6；其余（含「学习新知识」）不产生证据。"""
    if source in LEGACY_SOURCES_SELF:
        return LEGACY_QUALITY_SELF
    if source in LEGACY_SOURCES_GRADED:
        return LEGACY_QUALITY_GRADED
    if source == LEGACY_SOURCE_ARCHIVE:
        return LEGACY_QUALITY_ARCHIVE
    return 0.0


def legacy_info(point: dict) -> float:
    """一个旧历史点贡献的信息量：难度未知（质量 ×0.8），p 取更新前的掌握度。"""
    quality = legacy_quality(str(point.get('source') or '')) * UNKNOWN_DIFFICULTY_FACTOR
    if quality <= 0:
        return 0.0
    value = float(point.get('value'))
    before = clamp(value - float(point.get('delta') or 0.0))
    return quality * before * (1 - before)


def _point_day(point: dict) -> date | None:
    raw = point.get('date')
    if not isinstance(raw, str):
        return None
    try:
        return date.fromisoformat(raw[:10])
    except ValueError:
        return None


def replay(points: list, today: date) -> dict:
    """按时间顺序重放历史点，累计并老化信息量。

    返回 ``info``（今天的 J）与 ``trace``（每个点之后的 J，与输入等长）。v2 点以存下来的 ``info``
    为准；旧点按 :func:`legacy_info` 折算。历史数值不改写。缺日期的点不参与老化。
    """
    info = 0.0
    trace: list[float] = []
    last: date | None = None
    for point in points:
        value = point.get('value') if isinstance(point, dict) else None
        if not isinstance(value, (int, float)) or isinstance(value, bool):
            trace.append(info)
            continue
        day = _point_day(point)
        if last is not None and day is not None:
            info = decay(info, (day - last).days)
        stored = point.get('info')
        if point.get('model') == MODEL_V2 and isinstance(stored, (int, float)) and not isinstance(stored, bool):
            info = max(0.0, float(stored))
        else:
            info += legacy_info(point)
        trace.append(info)
        if day is not None:
            last = day
    if last is not None:
        info = decay(info, (today - last).days)
    return {'info': info, 'trace': trace}


def state_for(value: float | None, points: list, today: date) -> dict:
    """一个知识点当前的置信状态：θ 取当前掌握度，J 由历史点重放得到。

    没有掌握度也没有历史时退回先验（θ₀ = logit(0.35)、J = 0）。``trace`` 是每个点之后的 J。
    """
    replayed = replay(points, today)
    theta = PRIOR_THETA if value is None else logit(value)
    return {**snapshot(theta, replayed['info']), 'trace': replayed['trace']}
