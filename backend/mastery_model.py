"""掌握度模型：纯函数，无 IO、无第三方依赖。

掌握度在 logit 空间更新。记 ``θ = logit(掌握度)``，题目难度 ``b``，证据质量 ``q``，得分 ``s``（0–1）：

* 预期做对概率 ``p = σ(θ − b)``；
* 一次观测（n 道题）的步长 ``Δθ = η · Σ qᵢ(sᵢ − pᵢ) / √(Σ qᵢ)``，单次上限 ``|Δθ| ≤ 1.2``；
* 信息量 ``J ← J · 2^(−Δt / 半衰期) + Σ qᵢ · pᵢ(1 − pᵢ)``；
* 置信度 ``σ = 1 / √(1/σ₀² + J)``，90% 区间 ``[σ(θ − 1.645σ), σ(θ + 1.645σ)]``，不确定度 ``u = σ / σ₀``。

学习教练（``backend/learning_coach.py``）负责读写历史点与学习档案，本模块只做计算。
"""

from __future__ import annotations

import math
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
