# 掌握度历史（题目难度 · 证据质量 · 置信度）实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 把掌握度从「固定 0.7 × 旧值 + 0.3 × 本次得分」升级为「按题目难度与证据质量在 logit 空间更新、附带 90% 置信区间」的模型，并让置信度参与遗忘风险、今日计划与阶段复测抽题。

**Architecture:** 新增纯函数模块 `backend/mastery_model.py`（logit 更新、信息量老化、难度规则、证据质量、证据聚合、旧点折算、历史重放）。`backend/learning_coach.py` 只负责把逐题证据喂给模型、写 v2 历史点、从历史重放置信状态，并把不确定度接进风险与计划。桌面端原地升级「掌握度」页与风险页，不新增页签。

**Tech Stack:** Python 3.11（仅标准库）、unittest、现有 `/coach/*` JSON 接口（camelCase）、WPF（`desktop/FinEduApp.csproj`，`.\.tools\sdk\dotnet.exe`）。

## Global Constraints

- 全程本地计算，不调用模型。`backend/mastery_model.py` 必须是纯函数模块：无 IO、无第三方依赖、不 import 教练模块。
- 不改学习档案格式：`study-coach/progress.json` 的 `mastery` 仍是唯一事实来源；`STATE_VERSION = 1` 不变，不写迁移脚本；状态压缩只裁剪点数，不动字段。
- 沿用现有约定：固定中文错误文案、`CoachError(status)`、原子写入、`_lock(root)`、camelCase JSON、桌面端任务种类在 `KindLabel` 与 `ShowGuidedTaskAsync` 中登记。
- 参数按设计文档原值：先验 `θ₀ = logit(0.35)`、`σ₀ = 1.2`、`η = 0.9`、难度刻度 `b = (d − 0.5) × 3.0`、证据半衰期 45 天、单次步长上限 1.2、90% 区间 `±1.645σ`、置信分档 `σ ≤ 0.45` 高 / `≤ 0.8` 中 / 其余低、难度未知时质量 ×0.8、风险 `risk = clamp(1 − R + 0.25·u, 0, 1)`、等级阈值不变（≥ 0.65 高、≥ 0.4 中）。
- 遗忘曲线的记忆强度模型不变：仍按本次观测的平均得分更新，不引入难度与质量。
- 产物不放 Desktop / Downloads / home / temp；临时文件放工作区，收尾用顶层 `rm` 清理。
- 只提交本次改动涉及的文件。工作区里其它未提交改动（`CHANGELOG.md`、`HANDOVER.md`、番茄钟、`MainWindow.*`、`tests/TestProfile.cs`、`.box-agent/`、`.workbuddy-ai/` 等）不得带入提交。
- 命令环境：Windows PowerShell 5.1，工作区 `D:\project-fineduapp`，Python 用 `.\.venv\Scripts\python.exe`。不要用 `&&` / `||`，不要用 `Remove-Item`（被本地策略拒绝）。

## 实现决定（设计文档没有写死、这里定下来）

1. **θ 从哪来**：θ = logit(当前掌握度)，当前掌握度取档案值（`_current_mastery`），没有档案值时取最后一个历史点，都没有时用先验 `logit(0.35)`。信息量 J 不单独存字段，一律由历史点重放得到。
2. **难度未知的 ×0.8 统一生效**：自评证据、旧点折算、外部写入都按「难度未知」打 8 折（外部写入质量 0.6 → 0.48）。
3. **旧点里「学习新知识」不产生证据**（质量 0），与新行为一致。
4. **同日同来源的重复提交**并入最后一个历史点：题数相加、信息量相加（当天不老化）、质量与难度按题数加权平均。
5. **记忆强度不受证据规则影响**：`variants_submit` / `retest_submit` / `daily_submit` 仍按该知识点全部题目的平均得分调用 `_observe_knowledge`（空白按 0）；只有掌握度与历史点改为吃逐题证据。
6. **判分方式 → 质量**：确定性判分（`identical` / `numeric` / `symbolic` / `sampled` / `solutions` / `intervals` / `number` / `mismatch` / `unparsed` / `unverified`）与 `choice` 为 0.9；`text` 0.6；`self-rating` 0.5；`external` 0.6；其它未知方式按 0.6。
7. **难度规则的边界**：括号修正只认「ASCII 括号里含数字或未知数」（排除 `（ ）` 这类答题括号与题干提示）；答案类修正（多解、非纯数字）只对非选择题生效；「等号两侧都有未知项」按最后一个 `=` 切分。
8. **阶段复测里 u 的权重**取 0.25（与风险共用常量 `RISK_UNCERTAINTY`）。
9. **风险排序用未取整的精确值**，`risk` 字段仍保留两位小数；这样既不制造并列，也保持现有计划排序。
10. **图谱页**（`/coach/knowledge`）与**复习队列**（`/coach/review-queue`）消费同一个 `_risk_for`，风险值随之含不确定度，接口形状不变。
11. **接口补充**：series 级 `evidence` 增加 `legacy`（旧算法点数）；旧点也输出 `low` / `high`（由重放得到）以便折线图区间带连续，旧点 `model` 输出空串。
12. **字段名冲突（与设计文档的差异）**：`/coach/forgetting` 条目里 `interval` 已经是「复习间隔天数」，置信区间不能同名，改为 `confidenceInterval`（`[low, high]`）。`/coach/mastery/history` 的 series 级 `interval` 没有冲突，保持设计文档原名。

## 行为变化（实现后与现在不同的地方）

- 融合公式不再是 `0.7 × 旧值 + 0.3 × 本次得分`；首次观测从先验 0.35 起算。
- 空白作答不计证据；一次提交全部空白时掌握度与历史点都不更新，会话仍标记为已提交。
- 「学习新知识」不再写 0.45 的观测，只重置记忆锚点。
- 风险值含 `0.25 × u`：证据越少风险越高。**副作用**：复习队列里知识点条目的优先级用新风险，证据少的薄弱知识点可能排到到期错题前面（`tests/test_coach.py` 的 `test_queue_orders_due_mistakes_before_risky_knowledge` 因此改写）。若要保持「到期错题优先」，把 `_queue_items` 里知识点条目的 `row['risk']` 换回 `1 - row['retention']` 即可。
- 图谱页没有数据的节点风险更高（先验不确定度 u = 1）。

## File Structure

| 文件 | 动作 | 职责 |
| --- | --- | --- |
| `backend/mastery_model.py` | 新建 | 纯函数：logit 更新、信息量老化、难度推断、证据质量、证据聚合、旧点折算、历史重放 |
| `tests/test_mastery_model.py` | 新建 | 模型单测：难度单调性、不对称更新、信息量、空白、旧点反解、重放 |
| `backend/learning_coach.py` | 修改 | 逐题证据写入、v2 历史点、外部写入折算、`mastery_history` 输出、风险与复测接入不确定度 |
| `tests/test_coach.py` | 修改 | 历史点新字段、全部空白、外部写入、风险含不确定度、复测抽题、队列排序 |
| `desktop/Backend.Coach.cs` | 修改 | 历史点 / series / 风险条目的 DTO 扩字段 |
| `desktop/CoachHomeView.xaml.cs` | 修改 | 掌握度卡片（区间、置信档、证据构成）、折线图区间带与旧算法空心点、风险页置信标签 |

---

### Task 1: 掌握度模型核心

**Files:**
- Create: `backend/mastery_model.py`
- Test: `tests/test_mastery_model.py`

**Interfaces:**
- Consumes: 无（标准库 `math`、`typing.NamedTuple`）。
- Produces: 常量 `PRIOR_MASTERY` / `PRIOR_THETA` / `PRIOR_SIGMA` / `ETA` / `MAX_STEP` / `DIFFICULTY_SCALE` / `DIFFICULTY_MIN` / `DIFFICULTY_MAX` / `INFO_HALF_LIFE_DAYS` / `Z90` / `CONFIDENCE_HIGH` / `CONFIDENCE_MEDIUM` / `UNKNOWN_DIFFICULTY_FACTOR` / `MODEL_V2` / `KIND_GRADED` / `KIND_SELF` / `KIND_EXTERNAL`；`Evidence(score, quality, difficulty=None, kind=KIND_GRADED)`；函数 `clamp(value, low=0.0, high=1.0)`、`logit(p)`、`sigmoid(x)`、`sigma_of(info)`、`uncertainty(sigma)`、`confidence_level(sigma)`、`interval(theta, sigma) -> (low, high)`、`difficulty_logit(difficulty|None)`、`difficulty_band(difficulty|None)`、`decay(info, days)`、`expected(theta, b)`、`information(theta, evidence) -> float`、`snapshot(theta, info) -> dict`、`update(theta, info, evidence, days=0.0) -> dict`（键 `theta` / `value` / `info` / `sigma` / `low` / `high` / `confidence` / `uncertainty` / `step`）。

- [ ] **Step 1: 写失败测试**

新建 `tests/test_mastery_model.py`：

```python
import unittest

from backend import mastery_model as mm


class CoreTests(unittest.TestCase):
    def test_logit_and_sigmoid_round_trip(self):
        for value in (0.05, 0.35, 0.5, 0.8, 0.95):
            self.assertAlmostEqual(mm.sigmoid(mm.logit(value)), value, places=9)
        self.assertEqual(mm.logit(0.0), mm.logit(1e-6))
        self.assertAlmostEqual(mm.sigmoid(0.0), 0.5)
        self.assertAlmostEqual(mm.sigmoid(40.0), 1.0)
        self.assertAlmostEqual(mm.sigmoid(-40.0), 0.0)

    def test_clamp_and_difficulty_scale(self):
        self.assertEqual(mm.clamp(1.4), 1.0)
        self.assertEqual(mm.clamp(-0.2), 0.0)
        self.assertAlmostEqual(mm.difficulty_logit(0.5), 0.0)
        self.assertAlmostEqual(mm.difficulty_logit(0.15), -1.05)
        self.assertAlmostEqual(mm.difficulty_logit(0.75), 0.75)
        self.assertEqual(mm.difficulty_logit(None), 0.0)
        self.assertEqual(mm.difficulty_logit(0.0), mm.difficulty_logit(mm.DIFFICULTY_MIN))

    def test_difficulty_bands(self):
        self.assertEqual(mm.difficulty_band(None), 'unknown')
        self.assertEqual(mm.difficulty_band(0.15), 'easy')
        self.assertEqual(mm.difficulty_band(0.35), 'medium')
        self.assertEqual(mm.difficulty_band(0.65), 'medium')
        self.assertEqual(mm.difficulty_band(0.75), 'hard')

    def test_information_is_maximal_at_even_odds(self):
        theta = mm.logit(0.5)
        easy = mm.information(theta, [mm.Evidence(1.0, 0.9, 0.15)])
        medium = mm.information(theta, [mm.Evidence(1.0, 0.9, 0.5)])
        hard = mm.information(theta, [mm.Evidence(1.0, 0.9, 0.85)])
        self.assertGreater(medium, easy)
        self.assertGreater(medium, hard)
        self.assertAlmostEqual(medium, mm.update(theta, 0.0, [mm.Evidence(1.0, 0.9, 0.5)])['info'])

    def test_correct_answer_on_hard_item_gains_more_than_on_easy_item(self):
        theta = mm.logit(0.5)
        easy = mm.update(theta, 0.0, [mm.Evidence(1.0, 0.9, 0.15)])
        hard = mm.update(theta, 0.0, [mm.Evidence(1.0, 0.9, 0.85)])
        self.assertGreater(hard['step'], easy['step'])
        self.assertGreater(hard['value'], easy['value'])

    def test_wrong_answer_on_easy_item_drops_more_than_on_hard_item(self):
        theta = mm.logit(0.5)
        easy = mm.update(theta, 0.0, [mm.Evidence(0.0, 0.9, 0.15)])
        hard = mm.update(theta, 0.0, [mm.Evidence(0.0, 0.9, 0.85)])
        self.assertLess(easy['step'], hard['step'])

    def test_step_grows_with_square_root_of_item_count(self):
        theta = mm.logit(0.35)
        one = mm.update(theta, 0.0, [mm.Evidence(1.0, 0.9, 0.5)])['step']
        four = mm.update(theta, 0.0, [mm.Evidence(1.0, 0.9, 0.5)] * 4)['step']
        self.assertAlmostEqual(four, 2 * one, places=9)

    def test_step_is_capped(self):
        theta = mm.logit(0.5)
        result = mm.update(theta, 0.0, [mm.Evidence(1.0, 0.9, 0.95)] * 50)
        self.assertAlmostEqual(result['step'], mm.MAX_STEP)
        self.assertLessEqual(result['step'], mm.MAX_STEP)

    def test_quality_scales_the_step(self):
        theta = mm.logit(0.35)
        strong = mm.update(theta, 0.0, [mm.Evidence(1.0, 0.9, 0.5)])['step']
        weak = mm.update(theta, 0.0, [mm.Evidence(1.0, 0.3, 0.5)])['step']
        self.assertGreater(strong, weak)

    def test_blank_evidence_changes_nothing(self):
        theta = mm.logit(0.4)
        result = mm.update(theta, 0.5, [mm.Evidence(0.0, 0.0, 0.5)])
        self.assertEqual(result['step'], 0.0)
        self.assertEqual(result['info'], 0.5)
        self.assertAlmostEqual(result['value'], 0.4)

    def test_information_decays_with_half_life(self):
        self.assertAlmostEqual(mm.decay(2.0, 0), 2.0)
        self.assertAlmostEqual(mm.decay(2.0, 45), 1.0)
        self.assertAlmostEqual(mm.decay(2.0, 90), 0.5)
        self.assertAlmostEqual(mm.decay(1.0, -5), 1.0)
        evidence = [mm.Evidence(1.0, 0.9, 0.5)]
        aged = mm.update(mm.PRIOR_THETA, 1.0, evidence, days=45)
        fresh = mm.update(mm.PRIOR_THETA, 1.0, evidence, days=0)
        self.assertLess(aged['info'], fresh['info'])
        self.assertGreater(aged['sigma'], fresh['sigma'])

    def test_sigma_uncertainty_and_confidence_levels(self):
        self.assertAlmostEqual(mm.sigma_of(0.0), mm.PRIOR_SIGMA)
        self.assertAlmostEqual(mm.uncertainty(mm.PRIOR_SIGMA), 1.0)
        self.assertEqual(mm.confidence_level(mm.PRIOR_SIGMA), 'low')
        self.assertEqual(mm.confidence_level(0.8), 'medium')
        self.assertEqual(mm.confidence_level(0.45), 'high')
        self.assertEqual(mm.confidence_level(0.46), 'medium')
        # 约 1 次训练（4 题、势均力敌）到「中」，5 次到「高」。
        theta, info = mm.logit(0.5), 0.0
        evidence = [mm.Evidence(1.0, 0.9, 0.5)] * 4
        info = mm.update(theta, info, evidence)['info']
        self.assertEqual(mm.confidence_level(mm.sigma_of(info)), 'medium')
        for _ in range(4):
            info = mm.update(theta, info, evidence)['info']
        self.assertEqual(mm.confidence_level(mm.sigma_of(info)), 'high')

    def test_interval_brackets_the_estimate(self):
        theta = mm.logit(0.6)
        low, high = mm.interval(theta, 0.5)
        self.assertLess(low, 0.6)
        self.assertGreater(high, 0.6)
        narrow_low, narrow_high = mm.interval(theta, 0.2)
        self.assertGreater(narrow_low, low)
        self.assertLess(narrow_high, high)

    def test_snapshot_reports_value_interval_and_level(self):
        snap = mm.snapshot(mm.logit(0.7), 0.0)
        self.assertAlmostEqual(snap['value'], 0.7)
        self.assertAlmostEqual(snap['sigma'], mm.PRIOR_SIGMA)
        self.assertEqual(snap['confidence'], 'low')
        self.assertAlmostEqual(snap['uncertainty'], 1.0)
        self.assertLess(snap['low'], 0.7)
        self.assertGreater(snap['high'], 0.7)
```

- [ ] **Step 2: 运行测试确认失败**

```powershell
.\.venv\Scripts\python.exe -m unittest tests.test_mastery_model -v
```

预期：ERROR，`ModuleNotFoundError: No module named 'backend.mastery_model'`。

- [ ] **Step 3: 写实现**

新建 `backend/mastery_model.py`：

```python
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
```

- [ ] **Step 4: 运行测试确认通过**

```powershell
.\.venv\Scripts\python.exe -m unittest tests.test_mastery_model -v
```

预期：`Ran 14 tests ... OK`。

- [ ] **Step 5: 提交**

```powershell
git add -- backend/mastery_model.py tests/test_mastery_model.py
git commit -m 'feat: add mastery model core in logit space'
```

---

### Task 2: 难度推断与证据质量

**Files:**
- Modify: `backend/mastery_model.py`（在文件末尾追加；顶部 import 区加 `import re`）
- Test: `tests/test_mastery_model.py`（追加两个测试类）

**Interfaces:**
- Consumes: Task 1 的 `clamp` / `difficulty_band` / `snapshot` / `MODEL_V2` / `KIND_*` / `UNKNOWN_DIFFICULTY_FACTOR` / `DIFFICULTY_MIN` / `DIFFICULTY_MAX`。
- Produces: `infer_difficulty(item: dict) -> float | None`；`evidence_quality(method: str) -> float`；`evidence_of(score, method, difficulty) -> Evidence`；`summarize(evidence) -> dict`（键 `items` / `selfItems` / `quality` / `difficulty` / `bands`）；`point_fields(theta, info) -> dict`（键 `info` / `sigma` / `low` / `high`）；`point_detail(evidence, theta, info) -> dict`（v2 历史点字段）；`merge_detail(old: dict, new: dict) -> dict`。

- [ ] **Step 1: 写失败测试**

在 `tests/test_mastery_model.py` 末尾追加：

```python
class DifficultyTests(unittest.TestCase):
    def test_ai_difficulty_wins(self):
        self.assertEqual(mm.infer_difficulty({'type': 'fill', 'stem': '解方程：3x = 12', 'answer': '4',
                                              'difficulty': 'hard', 'source': 'ai-verified'}), 0.75)
        self.assertEqual(mm.infer_difficulty({'type': 'fill', 'stem': '解方程：3x = 12', 'answer': '4',
                                              'difficulty': 'EASY'}), 0.3)
        self.assertEqual(mm.infer_difficulty({'type': 'fill', 'stem': '解方程：3x = 12', 'answer': '4',
                                              'difficulty': 'medium'}), 0.5)
        # 模型没给可识别的难度时退回本地规则。
        self.assertEqual(mm.infer_difficulty({'type': 'fill', 'stem': '解方程：3x = 12', 'answer': '4',
                                              'difficulty': '未知'}), 0.2)

    def test_selfcheck_and_broken_items_are_unknown(self):
        self.assertIsNone(mm.infer_difficulty({'type': 'selfcheck', 'stem': '复述要点', 'answer': ''}))
        self.assertIsNone(mm.infer_difficulty({}))
        self.assertIsNone(mm.infer_difficulty('x'))

    def test_base_scores_follow_item_type(self):
        self.assertEqual(mm.infer_difficulty({'type': 'fill', 'stem': '解方程：3x = 6', 'answer': '2'}), 0.15)
        self.assertEqual(mm.infer_difficulty({'type': 'fill', 'stem': '解方程：3x - 5 = 7', 'answer': '4'}), 0.35)
        self.assertEqual(mm.infer_difficulty({'type': 'fill', 'stem': '解不等式：3x - 5 > 7', 'answer': 'x > 4'}), 0.45)
        self.assertEqual(mm.infer_difficulty({'type': 'choice', 'stem': '若 a = b，则下列等式一定成立的是（ ）',
                                              'options': ['a + 3 = b + 3'], 'answer': 'A'}), 0.4)
        self.assertEqual(mm.infer_difficulty({'type': 'fill', 'stem': '解方程 x² - 5x + 6 = 0', 'answer': '2,3'}), 0.65)
        self.assertEqual(mm.infer_difficulty({'type': 'fill', 'stem': '化简：3(x + 2) = ____', 'answer': '3x + 6'}), 0.57)

    def test_modifiers_stack_and_clamp(self):
        # 括号 +0.12、等号两侧都有未知项 +0.12。
        self.assertEqual(mm.infer_difficulty({'type': 'fill', 'stem': '解方程：2(x - 3) = 8', 'answer': '7'}), 0.47)
        self.assertEqual(mm.infer_difficulty({'type': 'fill', 'stem': '解方程：2x + 3 = x - 1', 'answer': '-4'}), 0.47)
        # 负号 2 个 +0.05、3 个以上 +0.10。
        self.assertEqual(mm.infer_difficulty({'type': 'fill', 'stem': '解方程：3x - 5 = -7', 'answer': '-2'}), 0.4)
        self.assertEqual(mm.infer_difficulty({'type': 'fill', 'stem': '解方程：3x - 5 = -7 - x', 'answer': '-2'}), 0.57)
        # 最大数字绝对值 ≥ 10 +0.05。
        self.assertEqual(mm.infer_difficulty({'type': 'fill', 'stem': '解方程：3x = 12', 'answer': '4'}), 0.2)
        # 修正项叠满时夹到 0.95。
        self.assertEqual(mm.infer_difficulty({
            'type': 'fill', 'stem': '解方程：12(x - 3) - 4 = -7x - 5x² - 9', 'answer': '1,2'}), 0.95)

    def test_difficulty_is_monotone_in_complexity(self):
        stems = ['解方程：3x = 6', '解方程：3x - 5 = 7', '解方程：2(x - 3) = 8', '解方程：2x + 3 = x - 1']
        scores = [mm.infer_difficulty({'type': 'fill', 'stem': stem, 'answer': '4'}) for stem in stems]
        self.assertEqual(scores, sorted(scores))
        self.assertLess(scores[0], scores[1])
        self.assertLess(scores[1], scores[2])


class EvidenceTests(unittest.TestCase):
    def test_quality_by_grading_method(self):
        for method in ('identical', 'numeric', 'symbolic', 'sampled', 'solutions', 'intervals', 'choice'):
            self.assertEqual(mm.evidence_quality(method), 0.9)
        self.assertEqual(mm.evidence_quality('text'), 0.6)
        self.assertEqual(mm.evidence_quality('self-rating'), 0.5)
        self.assertEqual(mm.evidence_quality('external'), 0.6)
        self.assertEqual(mm.evidence_quality('mystery'), 0.6)

    def test_evidence_of_applies_unknown_difficulty_factor(self):
        graded = mm.evidence_of(1.0, 'numeric', 0.5)
        self.assertEqual(graded.kind, mm.KIND_GRADED)
        self.assertEqual(graded.quality, 0.9)
        self.assertEqual(graded.difficulty, 0.5)
        self.assertAlmostEqual(mm.evidence_of(1.0, 'numeric', None).quality, 0.72)
        self_rated = mm.evidence_of(0.5, 'self-rating', None)
        self.assertEqual(self_rated.kind, mm.KIND_SELF)
        self.assertAlmostEqual(self_rated.quality, 0.4)
        external = mm.evidence_of(0.9, 'external', None)
        self.assertEqual(external.kind, mm.KIND_EXTERNAL)
        self.assertAlmostEqual(external.quality, 0.48)
        self.assertEqual(mm.evidence_of(1.7, 'numeric', 0.5).score, 1.0)

    def test_summarize_counts_graded_self_and_bands(self):
        evidence = [
            mm.Evidence(1.0, 0.9, 0.15),
            mm.Evidence(0.0, 0.9, 0.5),
            mm.Evidence(1.0, 0.9, 0.8),
            mm.Evidence(0.8, 0.4, None, mm.KIND_SELF),
            mm.Evidence(0.9, 0.48, None, mm.KIND_EXTERNAL),
        ]
        summary = mm.summarize(evidence)
        self.assertEqual(summary['items'], 3)
        self.assertEqual(summary['selfItems'], 1)
        self.assertEqual(summary['bands'], {'easy': 1, 'medium': 1, 'hard': 1, 'unknown': 0})
        self.assertAlmostEqual(summary['difficulty'], round((0.15 + 0.5 + 0.8) / 3, 2))
        self.assertAlmostEqual(summary['quality'], round((0.9 + 0.9 + 0.9 + 0.4 + 0.48) / 5, 2))
        # 难度分档只统计判分题：easy + medium + hard + unknown = items。
        self.assertEqual(sum(summary['bands'].values()), summary['items'])

    def test_merge_detail_accumulates_same_day_evidence(self):
        old = {'model': 'v2', 'items': 2, 'selfItems': 0, 'quality': 0.9, 'difficulty': 0.4,
               'bands': {'easy': 1, 'medium': 1, 'hard': 0, 'unknown': 0},
               'info': 0.5, 'sigma': 0.9, 'low': 0.2, 'high': 0.6}
        new = mm.point_detail([mm.Evidence(0.0, 0.6, 0.8)], mm.logit(0.5), 0.8)
        merged = mm.merge_detail(old, new)
        self.assertEqual(merged['model'], 'v2')
        self.assertEqual(merged['items'], 3)
        self.assertEqual(merged['selfItems'], 0)
        self.assertEqual(merged['bands'], {'easy': 1, 'medium': 1, 'hard': 1, 'unknown': 0})
        self.assertAlmostEqual(merged['quality'], round((0.9 * 2 + 0.6) / 3, 2))
        self.assertAlmostEqual(merged['difficulty'], round((0.4 * 2 + 0.8) / 3, 2))
        # 信息量与区间以新点为准：调用方已经把旧点的信息量算进新点。
        self.assertEqual(merged['info'], new['info'])
        self.assertEqual(merged['low'], new['low'])
        self.assertEqual(merged['high'], new['high'])

    def test_merge_detail_with_legacy_point_keeps_new_information(self):
        legacy = {'date': '2026-12-25', 'value': 0.4, 'source': '错题复习', 'delta': 0.05}
        new = mm.point_detail([mm.Evidence(1.0, 0.9, 0.5)], mm.logit(0.5), 0.7)
        merged = mm.merge_detail(legacy, new)
        self.assertEqual(merged['model'], 'v2')
        self.assertEqual(merged['items'], 1)
        self.assertEqual(merged['info'], new['info'])
        self.assertAlmostEqual(merged['quality'], new['quality'])
```

- [ ] **Step 2: 运行测试确认失败**

```powershell
.\.venv\Scripts\python.exe -m unittest tests.test_mastery_model -v
```

预期：`AttributeError: module 'backend.mastery_model' has no attribute 'infer_difficulty'`（以及 `evidence_quality` 等）。

- [ ] **Step 3: 写实现**

在 `backend/mastery_model.py` 顶部 import 区加一行 `import re`（放在 `import math` 之后），然后在文件末尾追加：

```python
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
```

- [ ] **Step 4: 运行测试确认通过**

```powershell
.\.venv\Scripts\python.exe -m unittest tests.test_mastery_model -v
```

预期：`Ran 24 tests ... OK`。

- [ ] **Step 5: 提交**

```powershell
git add -- backend/mastery_model.py tests/test_mastery_model.py
git commit -m 'feat: infer item difficulty and evidence quality'
```

---

### Task 3: 旧点折算与历史重放

**Files:**
- Modify: `backend/mastery_model.py`（顶部 import 区加 `from datetime import date`；末尾追加）
- Test: `tests/test_mastery_model.py`（顶部加 `from datetime import date, timedelta`；末尾追加两个测试类）

**Interfaces:**
- Consumes: Task 1 的 `clamp` / `decay` / `snapshot` / `PRIOR_THETA` / `MODEL_V2` / `UNKNOWN_DIFFICULTY_FACTOR`。
- Produces: `legacy_score(value, delta) -> float`；`legacy_quality(source) -> float`；`legacy_info(point) -> float`；`replay(points, today) -> dict`（键 `info` 与 `trace`，`trace` 与输入等长）；`state_for(value, points, today) -> dict`（`snapshot` 的键 + `trace`）。

- [ ] **Step 1: 写失败测试**

在 `tests/test_mastery_model.py` 顶部 import 区加一行 `from datetime import date, timedelta`，然后在末尾追加：

```python
class LegacyTests(unittest.TestCase):
    def test_legacy_score_inverts_the_old_blend(self):
        # 旧算法：value = 0.7 × before + 0.3 × s，before = value − delta。
        self.assertAlmostEqual(mm.legacy_score(0.5, 0.1), (0.5 - 0.7 * 0.4) / 0.3)
        self.assertAlmostEqual(mm.legacy_score(0.35, 0.0), 0.35)
        self.assertEqual(mm.legacy_score(0.0, 0.0), 0.0)
        self.assertEqual(mm.legacy_score(1.0, 0.5), 1.0)

    def test_legacy_quality_by_source(self):
        self.assertEqual(mm.legacy_quality('错题复习'), 0.5)
        self.assertEqual(mm.legacy_quality('无提示回忆'), 0.5)
        self.assertEqual(mm.legacy_quality('变式训练'), 0.9)
        self.assertEqual(mm.legacy_quality('阶段复测'), 0.9)
        self.assertEqual(mm.legacy_quality('遗忘复习'), 0.9)
        self.assertEqual(mm.legacy_quality('学习档案'), 0.6)
        self.assertEqual(mm.legacy_quality('学习新知识'), 0.0)
        self.assertEqual(mm.legacy_quality('s59'), 0.0)

    def test_legacy_info_uses_unknown_difficulty_and_prior_mastery(self):
        point = {'date': '2026-12-01', 'value': 0.6, 'source': '错题复习', 'delta': 0.1}
        # 质量 0.5 × 0.8 = 0.4，p 取更新前的掌握度 0.5。
        self.assertAlmostEqual(mm.legacy_info(point), 0.4 * 0.5 * 0.5)
        self.assertEqual(mm.legacy_info({'value': 0.6, 'source': '学习新知识', 'delta': 0.1}), 0.0)


class ReplayTests(unittest.TestCase):
    def test_replay_accumulates_and_ages(self):
        points = [
            {'date': '2026-12-01', 'value': 0.5, 'source': '学习档案', 'delta': 0.0},
            {'date': '2026-12-11', 'value': 0.6, 'source': '错题复习', 'delta': 0.1},
        ]
        result = mm.replay(points, date(2026, 12, 11))
        first = 0.48 * 0.5 * 0.5
        second = mm.decay(first, 10) + 0.4 * 0.5 * 0.5
        self.assertAlmostEqual(result['trace'][0], first)
        self.assertAlmostEqual(result['trace'][1], second)
        self.assertAlmostEqual(result['info'], second)

    def test_replay_prefers_stored_v2_information(self):
        points = [
            {'date': '2026-12-01', 'value': 0.5, 'source': '学习档案', 'delta': 0.0},
            {'date': '2026-12-02', 'value': 0.55, 'source': '变式训练', 'delta': 0.05,
             'model': 'v2', 'info': 1.25},
        ]
        same_day = mm.replay(points, date(2026, 12, 2))
        self.assertAlmostEqual(same_day['trace'][1], 1.25)
        self.assertAlmostEqual(same_day['info'], 1.25)
        later = mm.replay(points, date(2026, 12, 2) + timedelta(days=45))
        self.assertAlmostEqual(later['info'], 1.25 / 2)

    def test_replay_ignores_broken_points(self):
        points = [None, 'x', {'value': 'oops'},
                  {'date': 'not-a-date', 'value': 0.5, 'source': '学习档案', 'delta': 0}]
        result = mm.replay(points, date(2026, 12, 27))
        self.assertEqual(len(result['trace']), 4)
        self.assertGreaterEqual(result['info'], 0.0)

    def test_state_for_uses_prior_without_evidence(self):
        empty = mm.state_for(None, [], date(2026, 12, 27))
        self.assertAlmostEqual(empty['theta'], mm.PRIOR_THETA)
        self.assertAlmostEqual(empty['sigma'], mm.PRIOR_SIGMA)
        self.assertAlmostEqual(empty['uncertainty'], 1.0)
        self.assertEqual(empty['confidence'], 'low')
        self.assertEqual(empty['trace'], [])
        known = mm.state_for(0.8, [], date(2026, 12, 27))
        self.assertAlmostEqual(known['value'], 0.8)
        self.assertLess(known['low'], 0.8)
        self.assertGreater(known['high'], 0.8)
```

- [ ] **Step 2: 运行测试确认失败**

```powershell
.\.venv\Scripts\python.exe -m unittest tests.test_mastery_model -v
```

预期：`AttributeError: module 'backend.mastery_model' has no attribute 'legacy_score'`。

- [ ] **Step 3: 写实现**

在 `backend/mastery_model.py` 顶部 import 区加一行 `from datetime import date`（放在 `from __future__ import annotations` 之后），然后在文件末尾追加：

```python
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
```

- [ ] **Step 4: 运行测试确认通过**

```powershell
.\.venv\Scripts\python.exe -m unittest tests.test_mastery_model -v
```

预期：`Ran 31 tests ... OK`。

- [ ] **Step 5: 提交**

```powershell
git add -- backend/mastery_model.py tests/test_mastery_model.py
git commit -m 'feat: replay mastery history into confidence'
```

---

### Task 4: 教练写入点改造（逐题证据 + v2 历史点）

**Files:**
- Modify: `backend/learning_coach.py`（import 区、常量区、`_mastery_map` 之后、`_append_history`、`_apply_mastery`、`complete_review`、`complete_task`、`variants_submit`、`retest_submit`、`daily_submit`）
- Test: `tests/test_coach.py`（改写 `CoachTaskTests::test_complete_learn_task_records_low_confidence_mastery`；新增 `CoachMasteryEvidenceTests`）

**Interfaces:**
- Consumes: Task 1–3 的 `mm.Evidence` / `mm.evidence_of` / `mm.infer_difficulty` / `mm.point_detail` / `mm.merge_detail` / `mm.state_for` / `mm.update` / `mm.logit` / `mm.KIND_SELF` / `mm.KIND_GRADED`。
- Produces: `_confidence(state, knowledge, today, value) -> dict`（键 `theta` / `value` / `info` / `sigma` / `low` / `high` / `confidence` / `uncertainty` / `trace`，数值已取整）；`_evidence_for(item, result, answer, self_rating) -> mm.Evidence`；`_append_history(state, knowledge, value, source, today, at, previous, detail=None)`（`detail` 为 v2 字段）；`_apply_mastery(root, state, progress, updates, today, now)`，其中 `updates: dict[str, tuple[list[mm.Evidence], str]]`（知识点 → 逐题证据 + 来源）。后续任务依赖：历史点带 `model` / `items` / `selfItems` / `quality` / `difficulty` / `bands` / `info` / `sigma` / `low` / `high`。

- [ ] **Step 1: 写失败测试**

把 `tests/test_coach.py` 里 `CoachTaskTests` 的 `test_complete_learn_task_records_low_confidence_mastery` 整个替换为：

```python
    def test_complete_learn_task_only_reanchors_memory(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            self.assertNotIn('判别式', study.read_archive(root)['progress']['mastery'])
            home = lc.complete_task(root, 'learn', now=_dt('2026-12-25', 10))
            learn = next(t for t in home['tasks'] if t['kind'] == 'learn')
            self.assertEqual(learn['knowledge'], '判别式')
            self.assertEqual(learn['status'], 'done')
            # 「学习新知识」不产生证据：不写掌握度、不留历史点，只把记忆锚点挪到今天。
            self.assertNotIn('判别式', study.read_archive(root)['progress']['mastery'])
            history = lc.mastery_history(root, now=_dt('2026-12-25', 10))
            self.assertNotIn('判别式', [s['knowledge'] for s in history['series']])
            record = lc._load_state(root)['knowledge']['判别式']
            self.assertEqual(record['lastReview'], '2026-12-25')
            with self.assertRaises(lc.CoachError) as caught:
                lc.complete_task(root, 'missing')
            self.assertEqual(caught.exception.status, 404)
```

在 `tests/test_coach.py` 末尾追加：

```python
class CoachMasteryEvidenceTests(unittest.TestCase):
    def test_variant_history_point_carries_evidence_fields(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            generated = lc.variants_generate(root, knowledge='负数移项', count=3, now=_dt('2026-12-25', 9))
            session = lc._load_state(root)['variantSessions'][-1]
            answers = [{'id': item['id'], 'answer': item['answer']} for item in session['items']]
            result = lc.variants_submit(root, generated['sessionId'], answers, now=_dt('2026-12-25', 9))
            self.assertEqual(result['total'], 3)
            point = lc._load_state(root)['masteryHistory']['负数移项'][-1]
            self.assertEqual(point['source'], '变式训练')
            self.assertEqual(point['model'], 'v2')
            self.assertEqual(point['items'], 3)
            self.assertEqual(point['selfItems'], 0)
            self.assertGreater(point['quality'], 0.0)
            self.assertIsNotNone(point['difficulty'])
            self.assertEqual(sum(point['bands'].values()), point['items'])
            self.assertGreater(point['info'], 0.0)
            self.assertLessEqual(point['low'], point['value'])
            self.assertGreaterEqual(point['high'], point['value'])
            self.assertGreater(point['value'], 0.35)

    def test_self_rating_review_is_unknown_difficulty_evidence(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            lc.complete_review(root, 'kp:负数移项', 'good', now=_dt('2026-12-25', 10))
            point = lc._load_state(root)['masteryHistory']['负数移项'][-1]
            self.assertEqual(point['source'], '无提示回忆')
            self.assertEqual(point['model'], 'v2')
            self.assertEqual(point['items'], 0)
            self.assertEqual(point['selfItems'], 1)
            self.assertIsNone(point['difficulty'])
            self.assertAlmostEqual(point['quality'], 0.4)
            self.assertEqual(point['bands'], {'easy': 0, 'medium': 0, 'hard': 0, 'unknown': 0})

    def test_all_blank_submission_updates_nothing_but_is_recorded(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            generated = lc.variants_generate(root, knowledge='负数移项', count=3, now=_dt('2026-12-25', 9))
            items = lc._load_state(root)['variantSessions'][-1]['items']
            before = len(lc._load_state(root)['masteryHistory']['负数移项'])
            result = lc.variants_submit(root, generated['sessionId'],
                                        [{'id': item['id'], 'answer': '   '} for item in items],
                                        now=_dt('2026-12-25', 9))
            self.assertEqual(result['total'], 3)
            self.assertIsNone(result['mastery'])
            self.assertEqual(lc._load_state(root)['variantSessions'][-1]['status'], 'done')
            self.assertEqual(len(lc._load_state(root)['masteryHistory']['负数移项']), before)
            self.assertAlmostEqual(study.read_archive(root)['progress']['mastery']['负数移项'], 0.35)

    def test_blank_daily_review_is_marked_done_without_mastery_change(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            daily = lc.daily_generate(root, now=_dt('2026-12-25', 9))
            before = study.read_archive(root)['progress']['mastery']
            result = lc.daily_submit(root, daily['sessionId'], [], now=_dt('2026-12-25', 10))
            self.assertEqual(result['total'], daily['total'])
            self.assertEqual(result['mastery'], [])
            self.assertEqual(study.read_archive(root)['progress']['mastery'], before)
            home = lc.home_view(root, now=_dt('2026-12-25', 10))
            self.assertEqual(next(t for t in home['tasks'] if t['kind'] == 'forget')['status'], 'done')

    def test_same_day_same_source_merges_into_one_point(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            for hour in (9, 10):
                generated = lc.variants_generate(root, knowledge='负数移项', count=3, now=_dt('2026-12-25', hour))
                session = lc._load_state(root)['variantSessions'][-1]
                lc.variants_submit(root, generated['sessionId'],
                                   [{'id': item['id'], 'answer': item['answer']} for item in session['items']],
                                   now=_dt('2026-12-25', hour))
            points = lc._load_state(root)['masteryHistory']['负数移项']
            same_day = [point for point in points if point['source'] == '变式训练']
            self.assertEqual(len(same_day), 1)
            self.assertEqual(same_day[0]['items'], 6)
            self.assertEqual(sum(same_day[0]['bands'].values()), 6)
            self.assertGreater(same_day[0]['info'], 0.0)
```

- [ ] **Step 2: 运行测试确认失败**

```powershell
.\.venv\Scripts\python.exe -m unittest tests.test_coach -v
```

预期：新增/改写的 6 个测试失败（`KeyError: 'model'`、`KeyError: '判别式'`、`AssertionError` 等），其余测试仍通过。

- [ ] **Step 3: 写实现**

3a. `backend/learning_coach.py` 的 import 区，在 `from . import math_equiv, study, variant_ai` 之后加一行：

```python
from . import mastery_model as mm
```

3b. 删除这两行常量及其上方注释（改完后已无人引用）：

```python
# 掌握度观测的融合权重：新观测 30%，旧值 70%；首次观测按 80% 折减。
MASTERY_NEW_WEIGHT = 0.3
FIRST_OBSERVATION_FACTOR = 0.8
```

3c. 在 `_mastery_map` 定义之后插入：

```python
def _confidence(state: dict, knowledge: str, today: date, value: float | None) -> dict:
    """一个知识点当前的置信状态：θ 取当前掌握度，信息量由历史点重放得到。"""
    snap = mm.state_for(value, _history(state, knowledge), today)
    return {**snap, 'info': round(snap['info'], 4), 'sigma': round(snap['sigma'], 4),
            'low': round(snap['low'], 3), 'high': round(snap['high'], 3)}


def _evidence_for(item: dict, result: dict, answer: str, self_rating: str) -> mm.Evidence:
    """一道题的一条证据：空白作答质量为 0（不计证据），自评题难度未知。"""
    method = str(result.get('method') or '')
    if not str(answer or '').strip() and not str(self_rating or '').strip():
        return mm.Evidence(score=0.0, quality=0.0, difficulty=None,
                           kind=mm.KIND_SELF if method == 'self-rating' else mm.KIND_GRADED)
    difficulty = None if method == 'self-rating' else mm.infer_difficulty(item)
    return mm.evidence_of(float(result.get('score') or 0.0), method, difficulty)
```

3d. 把 `_append_history` 整个替换为：

```python
def _append_history(state: dict, knowledge: str, value: float, source: str, today: date, at: str,
                    previous: float | None, detail: dict | None = None):
    points = state['masteryHistory'].setdefault(knowledge, [])
    if not isinstance(points, list):
        points = state['masteryHistory'][knowledge] = []
    value = round(_clamp(value, 0.0, 1.0), 2)
    delta = round(value - previous, 2) if previous is not None else 0.0
    if points and points[-1].get('date') == today.isoformat() and points[-1].get('source') == source:
        base = points[-2]['value'] if len(points) > 1 else None
        points[-1].update(value=value, at=at,
                          delta=round(value - base, 2) if isinstance(base, (int, float)) else 0.0)
        if detail:
            points[-1].update(mm.merge_detail(points[-1], detail))
    else:
        point = {'date': today.isoformat(), 'at': at, 'value': value, 'source': source, 'delta': delta}
        if detail:
            point.update(detail)
        points.append(point)
    if len(points) > MAX_HISTORY_POINTS:
        del points[:-MAX_HISTORY_POINTS]
```

3e. 把 `_apply_mastery` 整个替换为：

```python
def _apply_mastery(root, state: dict, progress: dict, updates: dict[str, tuple[list, str]],
                   today: date, now: datetime | None) -> dict[str, dict]:
    """Blend per-item evidence into progress mastery, record history and persist through the archive.

    ``updates`` maps a knowledge point to its per-item evidence and the history source. A knowledge
    point whose evidence is all blank is skipped: no mastery change and no history point.
    """
    at = _stamp(now)
    blended: dict[str, float] = {}
    report: dict[str, dict] = {}
    for knowledge, (evidence, source) in updates.items():
        knowledge = str(knowledge).strip()[:MAX_KNOWLEDGE]
        if not knowledge:
            continue
        evidence = [item for item in evidence if item.quality > 0]
        if not evidence:
            continue
        before = _current_mastery(progress, state, knowledge)
        prior = _confidence(state, knowledge, today, before)
        result = mm.update(prior['theta'], prior['info'], evidence)
        after = round(_clamp(result['value'], 0.0, 1.0), 2)
        detail = mm.point_detail(evidence, mm.logit(after), result['info'])
        _append_history(state, knowledge, after, source, today, at, before, detail)
        blended[knowledge] = after
        report[knowledge] = {'knowledge': knowledge, 'before': before, 'after': after,
                             'delta': round(after - before, 2) if before is not None else 0.0,
                             'level': _status_of(after)}
        entry = state['knowledge'].get(knowledge)
        if isinstance(entry, dict):
            entry['lastMastery'] = after
    if blended:
        try:
            study.apply_study_ops(root, [{'op': 'progress', 'mastery': blended}])
        except (study.StudyError, OSError) as exc:
            logger.warning('Could not persist mastery to the study archive: %s', type(exc).__name__)
        progress.setdefault('mastery', {}).update(blended)
    return report
```

3f. `complete_review`：把

```python
        report = _apply_mastery(root, state, progress, {knowledge: (score, source)}, today, now)
```

替换为

```python
        evidence = [mm.evidence_of(score, 'self-rating', None)]
        report = _apply_mastery(root, state, progress, {knowledge: (evidence, source)}, today, now)
```

3g. `complete_task`：把

```python
            if task.get('kind') == 'learn' and task.get('knowledge'):
                _apply_mastery(root, state, progress, {task['knowledge']: (0.45, '学习新知识')}, today, now)
                _expose_knowledge(state, task['knowledge'],
                                  _current_mastery(progress, state, task['knowledge']), today)
```

替换为

```python
            if task.get('kind') == 'learn' and task.get('knowledge'):
                # 「学习新知识」不产生证据：只把记忆锚点挪到今天，不写掌握度、不留历史点。
                _expose_knowledge(state, task['knowledge'],
                                  _current_mastery(progress, state, task['knowledge']), today)
```

3h. `variants_submit`：把

```python
        results = []
        for item in session.get('items', []):
            given = by_id.get(item['id'], {'answer': '', 'selfRating': ''})
            results.append(_grade_item(item, given['answer'], given['selfRating']))
```

替换为

```python
        results = []
        evidence: list[mm.Evidence] = []
        for item in session.get('items', []):
            given = by_id.get(item['id'], {'answer': '', 'selfRating': ''})
            result = _grade_item(item, given['answer'], given['selfRating'])
            results.append(result)
            evidence.append(_evidence_for(item, result, given['answer'], given['selfRating']))
```

并把

```python
        report = _apply_mastery(root, state, progress, {knowledge: (observation, '变式训练')}, today, now)
```

替换为

```python
        report = _apply_mastery(root, state, progress, {knowledge: (evidence, '变式训练')}, today, now)
```

3i. `retest_submit`：把

```python
        results = []
        for item in retest.get('items', []):
            given = by_id.get(item['id'], {'answer': '', 'selfRating': ''})
            results.append(_grade_item(item, given['answer'], given['selfRating']))
        total = len(results)
        score_points = sum(r['score'] for r in results)
        correct = sum(1 for r in results if r['correct'])
        percent = round(score_points / total * 100) if total else 0
        # 按知识点聚合观测值。
        grouped: dict[str, list[float]] = {}
        for result in results:
            grouped.setdefault(result.get('knowledge') or '未分类', []).append(result['score'])
        updates = {kp: (sum(values) / len(values), '阶段复测') for kp, values in grouped.items() if values}
        for kp, (observation, _source) in updates.items():
            _observe_knowledge(state, kp, observation, today, _current_mastery(progress, state, kp))
        report = _apply_mastery(root, state, progress, updates, today, now)
```

替换为

```python
        results = []
        grouped: dict[str, list[float]] = {}
        evidence_by_kp: dict[str, list[mm.Evidence]] = {}
        for item in retest.get('items', []):
            given = by_id.get(item['id'], {'answer': '', 'selfRating': ''})
            result = _grade_item(item, given['answer'], given['selfRating'])
            results.append(result)
            kp = result.get('knowledge') or '未分类'
            grouped.setdefault(kp, []).append(result['score'])
            evidence_by_kp.setdefault(kp, []).append(
                _evidence_for(item, result, given['answer'], given['selfRating']))
        total = len(results)
        score_points = sum(r['score'] for r in results)
        correct = sum(1 for r in results if r['correct'])
        percent = round(score_points / total * 100) if total else 0
        # 按知识点聚合：记忆强度按全部题目的平均得分更新，掌握度只吃逐题证据。
        observations = {kp: sum(values) / len(values) for kp, values in grouped.items() if values}
        for kp, observation in observations.items():
            _observe_knowledge(state, kp, observation, today, _current_mastery(progress, state, kp))
        report = _apply_mastery(root, state, progress,
                                {kp: (evidence_by_kp[kp], '阶段复测') for kp in observations}, today, now)
```

3j. `daily_submit`：把

```python
        results = []
        for item in session.get('items', []):
            given = by_id.get(item['id'], {'answer': '', 'selfRating': ''})
            results.append(_grade_item(item, given['answer'], given['selfRating']))
        total = len(results)
        score_points = sum(r['score'] for r in results)
        correct = sum(1 for r in results if r['correct'])
        percent = round(score_points / total * 100) if total else 0
        grouped: dict[str, list[float]] = {}
        for result in results:
            grouped.setdefault(result.get('knowledge') or '未分类', []).append(result['score'])
        updates = {kp: (sum(values) / len(values), DAILY_SOURCE) for kp, values in grouped.items() if values}
        for kp, (observation, _source) in updates.items():
            _observe_knowledge(state, kp, observation, today, _current_mastery(progress, state, kp))
        report = _apply_mastery(root, state, progress, updates, today, now)
```

替换为

```python
        results = []
        grouped: dict[str, list[float]] = {}
        evidence_by_kp: dict[str, list[mm.Evidence]] = {}
        for item in session.get('items', []):
            given = by_id.get(item['id'], {'answer': '', 'selfRating': ''})
            result = _grade_item(item, given['answer'], given['selfRating'])
            results.append(result)
            kp = result.get('knowledge') or '未分类'
            grouped.setdefault(kp, []).append(result['score'])
            evidence_by_kp.setdefault(kp, []).append(
                _evidence_for(item, result, given['answer'], given['selfRating']))
        total = len(results)
        score_points = sum(r['score'] for r in results)
        correct = sum(1 for r in results if r['correct'])
        percent = round(score_points / total * 100) if total else 0
        # 记忆强度按全部题目的平均得分更新，掌握度只吃逐题证据。
        observations = {kp: sum(values) / len(values) for kp, values in grouped.items() if values}
        for kp, observation in observations.items():
            _observe_knowledge(state, kp, observation, today, _current_mastery(progress, state, kp))
        report = _apply_mastery(root, state, progress,
                                {kp: (evidence_by_kp[kp], DAILY_SOURCE) for kp in observations}, today, now)
```

- [ ] **Step 4: 运行测试确认通过**

```powershell
.\.venv\Scripts\python.exe -m unittest tests.test_coach tests.test_mastery_model -v
```

预期：全部 OK（`tests.test_coach` 现有断言在新模型下仍成立：计划任务顺序、每日遗忘复习目标、复测分数与下次复测日期都不变）。

- [ ] **Step 5: 提交**

```powershell
git add -- backend/learning_coach.py tests/test_coach.py
git commit -m 'feat: feed per-item evidence into mastery updates'
```

---

### Task 5: 外部写入折算与 `mastery_history` 输出

**Files:**
- Modify: `backend/learning_coach.py`（`_sync_memories` 的外部写入分支、新增 `_record_external_mastery` 与 `_evidence_summary`、`mastery_history`）
- Test: `tests/test_coach.py`（新增 `CoachExternalMasteryTests`、`CoachHistoryOutputTests`）

**Interfaces:**
- Consumes: Task 4 的 `_append_history(..., detail)`、`_confidence`；Task 1–3 的 `mm.replay` / `mm.state_for` / `mm.evidence_of` / `mm.information` / `mm.point_fields` / `mm.sigma_of` / `mm.interval` / `mm.logit` / `mm.MODEL_V2`。
- Produces: `_record_external_mastery(state, knowledge, value, today)`；`_evidence_summary(points) -> dict`（键 `total` / `graded` / `self` / `bands` / `legacy`）；`mastery_history` 的 series 新增 `interval`（`[low, high]`）/ `confidence` / `sigma` / `info` / `evidence`，point 新增 `model` / `difficulty` / `quality` / `items` / `low` / `high`。

- [ ] **Step 1: 写失败测试**

在 `tests/test_coach.py` 末尾追加：

```python
class CoachExternalMasteryTests(unittest.TestCase):
    def test_external_mastery_write_adds_v2_point_and_information(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            lc.forgetting_view(root, now=_dt('2026-12-25', 9))  # 先让教练看见档案
            study.apply_study_ops(root, [{'op': 'progress', 'mastery': {'公式法': 0.9}}])
            lc.forgetting_view(root, now=_dt('2026-12-26', 9))
            points = lc._load_state(root)['masteryHistory']['公式法']
            self.assertEqual(points[-1]['source'], '学习档案')
            self.assertEqual(points[-1]['model'], 'v2')
            self.assertEqual(points[-1]['value'], 0.9)
            self.assertEqual(points[-1]['items'], 0)
            self.assertEqual(points[-1]['selfItems'], 0)
            self.assertIsNone(points[-1]['difficulty'])
            self.assertAlmostEqual(points[-1]['quality'], 0.48)
            self.assertGreater(points[-1]['info'], 0.0)
            self.assertLessEqual(points[-1]['low'], 0.9)
            self.assertGreaterEqual(points[-1]['high'], 0.9)
            # 再读一次不会重复记点。
            lc.forgetting_view(root, now=_dt('2026-12-26', 10))
            self.assertEqual(len(lc._load_state(root)['masteryHistory']['公式法']), len(points))


class CoachHistoryOutputTests(unittest.TestCase):
    def test_history_series_exposes_interval_confidence_and_evidence(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            generated = lc.variants_generate(root, knowledge='负数移项', count=3, now=_dt('2026-12-25', 9))
            session = lc._load_state(root)['variantSessions'][-1]
            lc.variants_submit(root, generated['sessionId'],
                               [{'id': item['id'], 'answer': item['answer']} for item in session['items']],
                               now=_dt('2026-12-25', 9))
            history = lc.mastery_history(root, now=_dt('2026-12-25', 10))
            series = next(s for s in history['series'] if s['knowledge'] == '负数移项')
            self.assertEqual(len(series['interval']), 2)
            self.assertLessEqual(series['interval'][0], series['current'])
            self.assertGreaterEqual(series['interval'][1], series['current'])
            self.assertIn(series['confidence'], ('high', 'medium', 'low'))
            self.assertGreater(series['sigma'], 0.0)
            self.assertGreaterEqual(series['info'], 0.0)
            self.assertEqual(series['evidence']['graded'], 3)
            self.assertEqual(series['evidence']['total'], 3)
            self.assertEqual(series['evidence']['self'], 0)
            self.assertEqual(series['evidence']['legacy'], 1)  # 档案种子点
            self.assertEqual(sum(series['evidence']['bands'].values()), 3)
            last = series['points'][-1]
            self.assertEqual(last['model'], 'v2')
            self.assertIn('difficulty', last)
            self.assertIn('quality', last)
            self.assertIn('items', last)
            self.assertLessEqual(last['low'], last['value'])
            self.assertGreaterEqual(last['high'], last['value'])
            first = series['points'][0]
            self.assertEqual(first['model'], '')
            # 旧点也给出区间端点，折线图的区间带才连续。
            self.assertLessEqual(first['low'], first['value'])
            self.assertGreaterEqual(first['high'], first['value'])
```

- [ ] **Step 2: 运行测试确认失败**

```powershell
.\.venv\Scripts\python.exe -m unittest tests.test_coach -v
```

预期：两个新测试类失败（`KeyError: 'model'`、`KeyError: 'interval'`）。

- [ ] **Step 3: 写实现**

3a. 在 `_sync_memories` 之前插入：

```python
def _record_external_mastery(state: dict, knowledge: str, value: float, today: date) -> None:
    """档案里的掌握度被外部改了：采用新值作为 θ，按「未知难度、质量 0.6」累加一次信息量并刷新锚点日期。"""
    points = _history(state, knowledge)
    theta = mm.logit(value)
    evidence = mm.evidence_of(value, 'external', None)
    info = mm.replay(points, today)['info'] + mm.information(theta, [evidence])
    detail = {'model': mm.MODEL_V2, 'items': 0, 'selfItems': 0, 'quality': round(evidence.quality, 2),
              'difficulty': None, 'bands': {'easy': 0, 'medium': 0, 'hard': 0, 'unknown': 0},
              **mm.point_fields(theta, info)}
    _append_history(state, knowledge, value, '学习档案', today, _stamp(),
                    points[-1]['value'] if points else None, detail)
```

3b. `_sync_memories` 的外部写入分支，把

```python
            record = fc.review(record, value, today)
            record['knowledge'] = name
            record['lastMastery'] = value
            state['knowledge'][name] = record
            changed = True
```

替换为

```python
            record = fc.review(record, value, today)
            record['knowledge'] = name
            record['lastMastery'] = value
            state['knowledge'][name] = record
            _record_external_mastery(state, name, value, today)
            changed = True
```

3c. 在 `mastery_history` 之前插入：

```python
def _evidence_summary(points: list[dict]) -> dict:
    """历史点里的证据构成：总题数、判分题数、自评题数、难度分档与旧算法点数。"""
    graded = self_items = legacy = 0
    bands = {'easy': 0, 'medium': 0, 'hard': 0, 'unknown': 0}
    for point in points:
        if point.get('model') != mm.MODEL_V2:
            legacy += 1
            continue
        graded += int(point.get('items') or 0)
        self_items += int(point.get('selfItems') or 0)
        point_bands = point.get('bands')
        if isinstance(point_bands, dict):
            for name in bands:
                bands[name] += int(point_bands.get(name) or 0)
    return {'total': graded + self_items, 'graded': graded, 'self': self_items, 'bands': bands, 'legacy': legacy}
```

3d. 把 `mastery_history` 整个替换为：

```python
def mastery_history(root, now: datetime | None = None) -> dict:
    today = _today(now)
    progress, mistakes = _read_study(root)
    state = _state_for(root, progress, mistakes, today, now)
    mastery = _mastery_map(progress, state)
    names = sorted(set(mastery) | set(state.get('masteryHistory', {})))
    series = []
    for name in names:
        points = [dict(p) for p in _history(state, name)]
        current = mastery.get(name)
        if current is None:
            current = points[-1]['value'] if points else None
        if current is None:
            continue
        if not points or points[-1]['value'] != current:
            previous = points[-1]['value'] if points else None
            points.append({'date': today.isoformat(), 'at': _stamp(now), 'value': current,
                           'source': '学习档案', 'delta': round(current - previous, 2) if previous is not None else 0.0})
        trace = mm.replay(points, today)['trace']
        points = points[-30:]
        trace = trace[-len(points):]
        cutoff = today - timedelta(days=7)
        base = None
        for point in points:
            parsed = _parse_date(point.get('date'))
            if parsed and parsed <= cutoff:
                base = point['value']
            elif parsed and parsed > cutoff and base is None:
                base = point['value']
        if base is None:
            base = points[0]['value'] if points else current
        change = round(current - base, 2)
        trend = 'up' if change >= 0.03 else ('down' if change <= -0.03 else 'flat')
        confidence = _confidence(state, name, today, current)
        for index, point in enumerate(points):
            point['model'] = str(point.get('model') or '')
            if point['model'] == mm.MODEL_V2 and isinstance(point.get('low'), (int, float)):
                continue
            low, high = mm.interval(mm.logit(point['value']), mm.sigma_of(trace[index]))
            point['low'], point['high'] = round(low, 3), round(high, 3)
        series.append({
            'knowledge': name, 'current': current, 'status': _status_of(current),
            'statusLabel': STATUS_LABELS[_status_of(current)],
            'change7d': change, 'trend': trend, 'points': points,
            'subject': _CONCEPTS[name].subject if name in _CONCEPTS else _SUBJECT_FALLBACK,
            'interval': [confidence['low'], confidence['high']], 'confidence': confidence['confidence'],
            'sigma': confidence['sigma'], 'info': confidence['info'], 'evidence': _evidence_summary(points),
        })
    series.sort(key=lambda row: (-abs(row['change7d']), -row['current'], row['knowledge']))
    return {'series': series, 'updatedAt': state.get('updatedAt', ''), 'date': today.isoformat()}
```

- [ ] **Step 4: 运行测试确认通过**

```powershell
.\.venv\Scripts\python.exe -m unittest tests.test_coach tests.test_mastery_model -v
```

预期：全部 OK。

- [ ] **Step 5: 提交**

```powershell
git add -- backend/learning_coach.py tests/test_coach.py
git commit -m 'feat: fold external mastery writes into confidence and expose history fields'
```

---

### Task 6: 风险与计划接入不确定度

**Files:**
- Modify: `backend/learning_coach.py`（常量区、`_risk_for`、`_risk_rows`、`graph_view`、`_retest_scope`）
- Test: `tests/test_coach.py`（改写 `CoachQueueTests::test_queue_orders_due_mistakes_before_risky_knowledge` 与 `CoachRiskHistoryTests::test_forgetting_risk_grows_with_time_and_drops_after_review`；新增 `CoachRiskConfidenceTests`）

**Interfaces:**
- Consumes: Task 4 的 `_confidence`；`fc.predict` / `fc.retention` / `fc.risk_level`。
- Produces: 常量 `RISK_UNCERTAINTY = 0.25`；`_risk_for(mastery, mistakes, memory, today, uncertainty=0.0) -> dict`（`risk` 含不确定度、`level` 按新风险）；`_risk_rows` 的行新增 `confidence` 与 `confidenceInterval`，排序键改为含不确定度的精确风险；`_retest_scope` 的打分加入 `RISK_UNCERTAINTY × u`。

- [ ] **Step 1: 写失败测试**

把 `tests/test_coach.py` 里 `CoachQueueTests` 的 `test_queue_orders_due_mistakes_before_risky_knowledge` 整个替换为：

```python
    def test_queue_lists_due_mistakes_and_risky_knowledge(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            queue = lc.review_queue(root, now=_dt('2026-12-25', 9))
            self.assertGreaterEqual(len(queue['items']), 3)
            due_mistakes = [item for item in queue['items'] if item['kind'] == 'mistake' and item['dueToday']]
            self.assertEqual(len(due_mistakes), 2)
            self.assertEqual({item['correctAnswer'] for item in due_mistakes}, {'x = 4', 'x = 3'})
            ids = [item['id'] for item in queue['items']]
            self.assertIn('kp:负数移项', ids)
            self.assertIn('mistake:001', ids)
            self.assertIn('mistake:002', ids)
            self.assertTrue(all('reason' in item for item in queue['items']))
            # 队列按优先级降序；知识点条目的风险含不确定度，这里排到了到期错题前面。
            priorities = [item['priority'] for item in queue['items']]
            self.assertEqual(priorities, sorted(priorities, reverse=True))
            self.assertEqual(queue['items'][0]['id'], 'kp:负数移项')
```

把 `CoachRiskHistoryTests::test_forgetting_risk_grows_with_time_and_drops_after_review` 里的这三行

```python
            # 昨天刚练过：保留率 72%，风险还低；六天没碰之后才会高。
            self.assertEqual(row['retention'], 0.72)
            self.assertEqual(row['level'], 'low')
```

替换为

```python
            # 昨天刚练过：保留率 72%；档案里只有一条种子记录，不确定度接近 1，风险升到「中」。
            self.assertEqual(row['retention'], 0.72)
            self.assertEqual(row['level'], 'medium')
            self.assertEqual(row['confidence'], 'low')
            self.assertEqual(len(row['confidenceInterval']), 2)
```

在 `tests/test_coach.py` 末尾追加：

```python
class CoachRiskConfidenceTests(unittest.TestCase):
    def test_risk_rows_expose_confidence_interval_and_keep_order(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            view = lc.forgetting_view(root, now=_dt('2026-12-25', 9))
            row = next(r for r in view['items'] if r['title'] == '负数移项')
            self.assertEqual(row['confidence'], 'low')
            self.assertEqual(len(row['confidenceInterval']), 2)
            self.assertLessEqual(row['confidenceInterval'][0], 0.35)
            self.assertGreaterEqual(row['confidenceInterval'][1], 0.35)
            # 风险 = 1 − R + 0.25 × u：只多了一条档案种子点时 u 接近 1。
            self.assertGreater(row['risk'], 1 - row['retention'])
            self.assertLessEqual(row['risk'], 1.0)
            self.assertEqual([r['title'] for r in view['items'][:3]], ['负数移项', '公式法', '因式分解'])

    def test_uncertainty_lifts_risk(self):
        today = _dt('2026-12-25', 9).date()
        memory = lc.fc.new_memory(5.0, _dt('2026-12-24', 9).date())
        sure = lc._risk_for(0.6, [], memory, today, 0.1)
        unsure = lc._risk_for(0.6, [], memory, today, 1.0)
        self.assertGreater(unsure['risk'], sure['risk'])
        self.assertAlmostEqual(unsure['risk'], round(min(1.0, 1 - sure['retention'] + 0.25), 2), delta=0.01)

    def test_retest_scope_prefers_low_confidence_knowledge(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            # 让「公式法」和「移项」掌握度相同、都没有错题，差别只在证据多少。
            study.apply_study_ops(root, [{'op': 'progress', 'mastery': {'公式法': 0.8, '移项': 0.8}}])
            lc.forgetting_view(root, now=_dt('2026-12-25', 9))  # 首次看见档案：建种子点
            progress, mistakes = lc._read_study(root)
            today = _dt('2026-12-25', 9).date()
            point = {'date': '2026-12-25', 'at': '2026-12-25T09:00:00', 'value': 0.8, 'source': '变式训练',
                     'delta': 0.0, 'model': 'v2', 'items': 3, 'selfItems': 0, 'quality': 0.9, 'difficulty': 0.5,
                     'bands': {'easy': 0, 'medium': 3, 'hard': 0, 'unknown': 0},
                     'info': 5.0, 'sigma': 0.42, 'low': 0.5, 'high': 0.85}
            confident = lc._load_state(root)
            confident['masteryHistory']['公式法'] = [dict(point)]
            unsure = lc._load_state(root)
            unsure['masteryHistory']['公式法'] = [dict(point, info=0.0)]
            high = lc._retest_scope(progress, confident, mistakes, today, None, 9)
            low = lc._retest_scope(progress, unsure, mistakes, today, None, 9)
            # 证据多（u 小）的「公式法」排在「移项」后面；抹掉信息量后它排到「移项」前面。
            self.assertGreater(high.index('公式法'), high.index('移项'))
            self.assertLess(low.index('公式法'), low.index('移项'))
```

- [ ] **Step 2: 运行测试确认失败**

```powershell
.\.venv\Scripts\python.exe -m unittest tests.test_coach -v
```

预期：改写与新增的测试失败（`KeyError: 'confidence'`、`AssertionError` 等）。

- [ ] **Step 3: 写实现**

3a. 常量区，把

```python
RISK_HIGH = fc.RISK_HIGH
RISK_MEDIUM = fc.RISK_MEDIUM
```

替换为

```python
RISK_HIGH = fc.RISK_HIGH
RISK_MEDIUM = fc.RISK_MEDIUM
# 遗忘风险里「不确定度」的权重：risk = 1 − R + RISK_UNCERTAINTY × u。
RISK_UNCERTAINTY = 0.25
```

3b. 把 `_risk_for` 整个替换为：

```python
def _risk_for(mastery: float | None, mistakes: list[dict], memory: dict, today: date,
              uncertainty: float = 0.0) -> dict:
    """What the forgetting curve says about one knowledge point today, plus a readable reason.

    ``uncertainty`` is the mastery model's u (1 = no evidence yet). It lifts the risk a little, so
    knowledge we know nothing about is not treated as safely remembered.
    """
    info = fc.predict(memory, today)
    base = 1 - fc.retention(memory['stability'], info['daysSince'])
    risk = round(_clamp(base + RISK_UNCERTAINTY * _clamp(uncertainty, 0.0, 1.0), 0.0, 1.0), 2)
    info = {**info, 'risk': risk, 'level': fc.risk_level(risk)}
    reasons = ['今天刚复习过' if info['daysSince'] == 0 else f"已 {info['daysSince']} 天未复习"]
    reasons.append(f"保留率 {round(info['retention'] * 100)}%")
    reasons.append(f"记忆强度 {info['stability']} 天")
    reasons.append(f'掌握度 {round(mastery * 100)}%' if mastery is not None else '暂无掌握度记录')
    if mistakes:
        reasons.append(f'有 {len(mistakes)} 道相关错题')
    if info['dueToday']:
        reasons.append('已到复习日期')
    return {**info, 'reason': '，'.join(reasons)}
```

3c. `_risk_rows`：把

```python
        memory = _kp_memory(state, knowledge, today, mastery)
        info = _risk_for(mastery, kp_mistakes, memory, today)
        exact = 1 - fc.retention(memory['stability'], info['daysSince'])
        ranked.append((exact, {
```

替换为

```python
        memory = _kp_memory(state, knowledge, today, mastery)
        confidence = _confidence(state, knowledge, today, mastery)
        info = _risk_for(mastery, kp_mistakes, memory, today, confidence['uncertainty'])
        exact = (1 - fc.retention(memory['stability'], info['daysSince'])
                 + RISK_UNCERTAINTY * confidence['uncertainty'])
        ranked.append((exact, {
```

并在同一字典字面量里 `**info,` 之后加两行：

```python
            'confidence': confidence['confidence'],
            'confidenceInterval': [confidence['low'], confidence['high']],
```

3d. `graph_view`：把

```python
        info = _risk_for(value, kp_mistakes, _kp_memory(state, name, today, value), today)
```

替换为

```python
        confidence = _confidence(state, name, today, value)
        info = _risk_for(value, kp_mistakes, _kp_memory(state, name, today, value), today,
                         confidence['uncertainty'])
```

3e. `_retest_scope`：把

```python
    for name in set(mastery) | set(by_kp):
        value = mastery.get(name, 0.35)
        score = (1 - value) + 0.15 * min(len(by_kp.get(name, [])), 3)
```

替换为

```python
    for name in set(mastery) | set(by_kp):
        value = mastery.get(name, 0.35)
        uncertainty = _confidence(state, name, today, mastery.get(name))['uncertainty']
        score = (1 - value) + 0.15 * min(len(by_kp.get(name, [])), 3) + RISK_UNCERTAINTY * uncertainty
```

- [ ] **Step 4: 运行测试确认通过**

```powershell
.\.venv\Scripts\python.exe -m unittest tests.test_coach tests.test_mastery_model tests.test_forgetting_curve tests.test_coach_ai tests.test_knowledge_graph tests.test_study -v
```

预期：全部 OK。

- [ ] **Step 5: 提交**

```powershell
git add -- backend/learning_coach.py tests/test_coach.py
git commit -m 'feat: let uncertainty lift forgetting risk and retest scope'
```

---

### Task 7: 桌面端 DTO 与界面

**Files:**
- Modify: `desktop/Backend.Coach.cs`（`CoachHistoryPoint`、`CoachHistorySeries`、`CoachRiskItem` 三条 record）
- Modify: `desktop/CoachHomeView.xaml.cs`（`MasteryCard`、`Sparkline`、`RiskCard`，新增 `PointTooltip` / `EvidenceLine` / `ConfidenceLabel` / `ConfidenceBg` / `ConfidenceInk` / `DifficultyLabel`）

**Interfaces:**
- Consumes: Task 5 的 `/coach/mastery/history` 新字段、Task 6 的 `/coach/forgetting` 新字段。
- Produces: `CoachEvidenceBands(int Easy, int Medium, int Hard, int Unknown)`、`CoachEvidence(int Total, int Graded, int Self, CoachEvidenceBands? Bands, int Legacy = 0)`；`CoachHistoryPoint` 追加 `Model` / `Difficulty` / `Quality` / `Items` / `Low` / `High`；`CoachHistorySeries` 追加 `Interval`（`double[]?`）/ `Confidence` / `Sigma` / `Info` / `Evidence`；`CoachRiskItem` 追加 `Confidence` / `ConfidenceInterval`（`double[]?`）。

- [ ] **Step 1: 扩 DTO**

`desktop/Backend.Coach.cs`：把

```csharp
internal record CoachHistoryPoint(string Date, string At, double Value, string Source, double Delta);
internal record CoachHistorySeries(string Knowledge, double Current, string Status, string StatusLabel,
    double Change7d, string Trend, CoachHistoryPoint[] Points, string Subject);
```

替换为

```csharp
internal record CoachHistoryPoint(string Date, string At, double Value, string Source, double Delta,
    string Model = "", double? Difficulty = null, double? Quality = null, int Items = 0,
    double Low = 0, double High = 0);
internal record CoachEvidenceBands(int Easy, int Medium, int Hard, int Unknown);
internal record CoachEvidence(int Total, int Graded, int Self, CoachEvidenceBands? Bands, int Legacy = 0);
internal record CoachHistorySeries(string Knowledge, double Current, string Status, string StatusLabel,
    double Change7d, string Trend, CoachHistoryPoint[] Points, string Subject,
    double[]? Interval = null, string Confidence = "", double Sigma = 0, double Info = 0,
    CoachEvidence? Evidence = null);
```

并把 `CoachRiskItem` 的最后一行

```csharp
    double Stability, string Reason, string Due = "", int Interval = 0);
```

替换为

```csharp
    double Stability, string Reason, string Due = "", int Interval = 0, string Confidence = "",
    double[]? ConfidenceInterval = null);
```

（`CoachRiskItem` 已有 `int Interval` 表示复习间隔天数，所以置信区间叫 `ConfidenceInterval`，对应后端的 `confidenceInterval`。）

- [ ] **Step 2: 改界面**

`desktop/CoachHomeView.xaml.cs`：

2a. 在 `RiskLevelLabel` 定义之后插入：

```csharp
    private static string ConfidenceLabel(string confidence) => confidence switch
    {
        "high" => "置信 高", "medium" => "置信 中", _ => "置信 低",
    };
    private static string ConfidenceBg(string confidence) => confidence switch
    {
        "high" => "#E8F5EE", "medium" => "#FDF3DE", _ => "#EEF1F2",
    };
    private static string ConfidenceInk(string confidence) => confidence switch
    {
        "high" => "#1F6B45", "medium" => "#8A5A00", _ => "#5B727B",
    };
    private static string DifficultyLabel(double difficulty) =>
        difficulty < 0.35 ? "基础" : difficulty <= 0.65 ? "中档" : "挑战";
```

2b. 把 `MasteryCard` 整个替换为：

```csharp
    private Border MasteryCard(CoachHistorySeries series)
    {
        var card = RowCard();
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(Txt(series.Knowledge, 14, InkBrush, semibold: true));
        left.Children.Add(Chip(series.StatusLabel, StatusBg(series.Status), StatusInk(series.Status), new Thickness(0, 5, 0, 0)));
        grid.Children.Add(left);

        var middle = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0) };
        middle.Children.Add(Sparkline(series.Points));
        var first = series.Points.Length > 0 ? series.Points[0].Date : "";
        var last = series.Points.Length > 0 ? series.Points[^1].Date : "";
        middle.Children.Add(Txt($"{series.Points.Length} 次观测 · {first} → {last}", 11.5, MutedBrush, margin: new Thickness(0, 3, 0, 0)));
        Grid.SetColumn(middle, 1);
        grid.Children.Add(middle);

        var right = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        right.Children.Add(Txt(Math.Round(series.Current * 100) + "%", 20, InkBrush, semibold: true));
        if (series.Interval is { Length: 2 })
            right.Children.Add(Txt($"{Math.Round(series.Interval[0] * 100)}–{Math.Round(series.Interval[1] * 100)}%",
                11.5, MutedBrush, margin: new Thickness(0, 2, 0, 0)));
        right.Children.Add(Chip(ConfidenceLabel(series.Confidence), ConfidenceBg(series.Confidence),
            ConfidenceInk(series.Confidence), new Thickness(0, 4, 0, 0)));
        var (arrow, color, text) = series.Trend switch
        {
            "up" => ("▲", GreenBrush, $"+{Math.Round(series.Change7d * 100)}%"),
            "down" => ("▼", WarnBrush, $"{Math.Round(series.Change7d * 100)}%"),
            _ => ("—", MutedBrush, "持平"),
        };
        var deltaRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        deltaRow.Children.Add(Txt(arrow, 10, color, margin: new Thickness(0, 0, 4, 0)));
        deltaRow.Children.Add(Txt(text + " / 7天", 12, color, semibold: true));
        right.Children.Add(deltaRow);
        Grid.SetColumn(right, 2);
        grid.Children.Add(right);

        var stack = new StackPanel();
        stack.Children.Add(grid);
        var evidence = EvidenceLine(series.Evidence);
        if (evidence.Length > 0)
            stack.Children.Add(Txt(evidence, 12, MutedBrush, wrap: true, margin: new Thickness(0, 6, 0, 0)));
        card.Child = stack;
        return card;
    }
```

2c. 把 `Sparkline` 整个替换为：

```csharp
    private static Canvas Sparkline(CoachHistoryPoint[] points)
    {
        const double width = 220, height = 38, padX = 5, padY = 5;
        var canvas = new Canvas { Width = width, Height = height, Background = Brushes.Transparent, ClipToBounds = false };
        if (points.Length == 0) return canvas;
        double X(int i) => points.Length == 1 ? width / 2 : padX + (width - padX * 2) * i / (points.Length - 1);
        double Y(double value) => height - padY - Math.Clamp(value, 0, 1) * (height - padY * 2);

        // 半透明区间带：上沿 high、下沿 low。
        var bandFill = TealBrush.Clone();
        bandFill.Opacity = 0.18;
        var band = new Polygon { Fill = bandFill };
        for (var i = 0; i < points.Length; i++) band.Points.Add(new Point(X(i), Y(points[i].High)));
        for (var i = points.Length - 1; i >= 0; i--) band.Points.Add(new Point(X(i), Y(points[i].Low)));
        canvas.Children.Add(band);

        var line = new Polyline { Stroke = TealBrush, StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round };
        for (var i = 0; i < points.Length; i++) line.Points.Add(new Point(X(i), Y(points[i].Value)));
        canvas.Children.Add(line);
        for (var i = 0; i < points.Length; i++)
        {
            var legacy = points[i].Model != "v2";
            var last = i == points.Length - 1;
            var dot = new Ellipse
            {
                Width = last ? 7 : 4,
                Height = last ? 7 : 4,
                Fill = legacy ? Brushes.Transparent : (last ? TealBrush : Brushes.White),
                Stroke = TealBrush,
                StrokeThickness = 1.4,
                ToolTip = PointTooltip(points[i]),
            };
            Canvas.SetLeft(dot, X(i) - dot.Width / 2);
            Canvas.SetTop(dot, Y(points[i].Value) - dot.Height / 2);
            canvas.Children.Add(dot);
        }
        return canvas;
    }

    private static string PointTooltip(CoachHistoryPoint point)
    {
        var head = $"{point.Date} · {point.Source} · 掌握度 {Math.Round(point.Value * 100)}%";
        if (point.Model != "v2") return head + " · 旧算法";
        var difficulty = point.Difficulty is double value ? DifficultyLabel(value) : "难度未知";
        var count = point.Items > 0 ? $"{point.Items} 题" : "自评";
        return $"{head} · {difficulty} · {count} · 证据质量 {Math.Round((point.Quality ?? 0) * 100)}%";
    }

    private static string EvidenceLine(CoachEvidence? evidence)
    {
        if (evidence == null) return "";
        var parts = new List<string>();
        if (evidence.Graded > 0)
        {
            var bits = new List<string>();
            if (evidence.Bands != null)
            {
                if (evidence.Bands.Hard > 0) bits.Add($"挑战 {evidence.Bands.Hard}");
                if (evidence.Bands.Medium > 0) bits.Add($"中档 {evidence.Bands.Medium}");
                if (evidence.Bands.Easy > 0) bits.Add($"基础 {evidence.Bands.Easy}");
            }
            parts.Add(bits.Count > 0 ? $"判分 {evidence.Graded} 题（{string.Join(" / ", bits)}）" : $"判分 {evidence.Graded} 题");
        }
        if (evidence.Self > 0) parts.Add($"自评 {evidence.Self} 次");
        if (evidence.Legacy > 0) parts.Add($"旧算法 {evidence.Legacy} 次");
        return string.Join(" · ", parts);
    }
```

2d. `RiskCard`：在 `head.Children.Add(Chip(Math.Round(item.Risk * 100) + "%", "#EEF1F2", "#5B727B", new Thickness(6, 0, 0, 0)));` 之后加一行：

```csharp
        head.Children.Add(Chip(ConfidenceLabel(item.Confidence), ConfidenceBg(item.Confidence), ConfidenceInk(item.Confidence), new Thickness(6, 0, 0, 0)));
```

- [ ] **Step 3: 构建桌面端**

```powershell
.\.tools\sdk\dotnet.exe build desktop\FinEduApp.csproj -c Release
```

预期：`0 错误`（`desktop/MainWindow.Notebook.cs:249` 的两个既有 CS1998 警告与本次改动无关）。若报 `Polygon` / `Point` 未找到，检查文件顶部是否已有 `using System.Windows.Shapes;` 与 `using System.Windows;`。

- [ ] **Step 4: 提交**

```powershell
git status --short
git diff -- desktop/CoachHomeView.xaml.cs
```

若 `desktop/CoachHomeView.xaml.cs` 的改动里混有与本任务无关的既有未提交修改（例如注释行 `进入学习教练（主窗口切到学习教练对话；今日学习是主页，学习教练不是主页）。`），先把该文件复制成工作区内的 `.tmp_coachview.bak`，把无关行还原成 HEAD 版本，`git add` 并提交后再从备份恢复，最后 `rm 'D:\project-fineduapp\.tmp_coachview.bak'`。

```powershell
git add -- desktop/Backend.Coach.cs desktop/CoachHomeView.xaml.cs
git commit -m 'feat: show mastery interval, confidence and evidence on desktop'
```

---

### Task 8: 全量回归、清理与推送

**Files:**
- 无新增代码；若回归发现并修复了问题，把修复单独提交。

**Interfaces:**
- Consumes: Task 1–7 的全部改动。
- Produces: 一次全量回归结论、干净的临时文件、推送到 `origin/main` 的提交。

- [ ] **Step 1: 定向回归**

```powershell
.\.venv\Scripts\python.exe -m unittest tests.test_mastery_model tests.test_coach tests.test_forgetting_curve tests.test_coach_ai tests.test_knowledge_graph tests.test_study
```

预期：`OK`。

- [ ] **Step 2: 全量回归（后台运行并写日志）**

```powershell
.\.venv\Scripts\python.exe -m unittest discover -s tests > .tmp_regression.log 2>&1
```

约 5–6 分钟；用后台任务跑完再读日志（PowerShell 重定向写出 UTF-16，必须按 Unicode 读）：

```powershell
Get-Content .tmp_regression.log -Encoding Unicode -Tail 40
```

预期：只有与本次改动无关的既有失败——`test_online_authority_c`（MSVC 不认 `/std:c11`，C 程序编译失败）与 `test_sharing_runtime_links`（Python 3.11 没有 `Path.is_junction`），即 6 failures + 19 errors；`tests.test_mastery_model`、`tests.test_coach`、`tests.test_forgetting_curve` 全部通过。若出现与本次改动相关的失败，先修再继续。

- [ ] **Step 3: 桌面端再构建一次**

```powershell
.\.tools\sdk\dotnet.exe build desktop\FinEduApp.csproj -c Release
```

预期：`0 错误`。

- [ ] **Step 4: 清理临时文件**

```powershell
rm 'D:\project-fineduapp\.tmp_regression.log'
```

- [ ] **Step 5: 核对提交范围并推送**

```powershell
git status --short
git log --oneline -8
git push origin main
```

预期：推送成功。若仍报 `Failed to connect to github.com:443`，不要反复重试——提交已在本地 `main`（领先 `origin/main`），如实报告「网络恢复后需重推」即可。
