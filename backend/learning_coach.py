"""学习教练 · 每日学习计划引擎。

本模块把「今天该学什么」变成可计算、可解释、可执行的计划，全部在本地完成，不调用模型：

* 今日学习任务（今日计划、预计时长、学情洞察）
* 智能复习队列（到期错题 + 高遗忘风险知识点，按优先级排序）
* 错题变式训练（按错题 / 知识点确定性生成同类变式题并自动判分）
* 知识点关联与前置知识追溯（内置知识图谱 + 学习档案里的掌握度）
* 掌握度变化历史（每次练习、复习、变式、复测都留下观测点）
* 遗忘曲线（逐项记忆强度 + 指数衰减，预测今天最可能忘掉什么，见 forgetting_curve.py）
* 今日遗忘复习（按预测自动出题，覆盖保留率最低的知识点）
* 阶段性能力复测（按知识点抽题、判分、对比复测前后的掌握度）

学习档案（``study-coach``）仍然是错题与掌握度的唯一事实来源；本模块只把计划与过程数据放在
``workspaces/student/learning-coach/state.json``，并通过 ``study.apply_study_ops`` 回写掌握度。
"""

from __future__ import annotations

import json
import logging
import math
import os
import random
import re
import secrets
import tempfile
import threading
from datetime import date, datetime, timedelta
from pathlib import Path

from . import forgetting_curve as fc
from . import knowledge_graph as kg
from . import math_equiv, study, variant_ai
from . import mastery_model as mm

logger = logging.getLogger(__name__)

COACH_DIR = 'learning-coach'
STATE_FILE = 'state.json'
STATE_BACKUP_FILE = 'state.bak.json'
STATE_VERSION = 1
MAX_STATE_BYTES = 2_000_000
STATE_RECOVERY_BYTES = MAX_STATE_BYTES * 4
MAX_STATE_ARCHIVES = 3
COMPACT_MAX_LEVEL = 4

ERR_READ = '无法读取学习计划，请检查本地数据。'
ERR_WRITE = '学习计划保存失败，请检查本地数据。'

RATINGS = ('again', 'hard', 'good', 'easy')
RATING_LABELS = {'again': '忘记了', 'hard': '有点模糊', 'good': '记得', 'easy': '很熟练'}
RATING_SCORE = {'again': 0.2, 'hard': 0.5, 'good': 0.8, 'easy': 1.0}
# Round2 evidence ledger writes its own observations with these fixed weights.
MASTERY_NEW_WEIGHT = 0.3
FIRST_OBSERVATION_FACTOR = 0.8

RISK_HIGH = fc.RISK_HIGH
RISK_MEDIUM = fc.RISK_MEDIUM
# 遗忘风险里「不确定度」的权重：risk = 1 − R + RISK_UNCERTAINTY × u。
RISK_UNCERTAINTY = 0.25
RISK_LABELS = {'high': '高', 'medium': '中', 'low': '低'}

DEFAULT_MINUTES = 32
MIN_MINUTES = 15
MAX_MINUTES = 90
MAX_QUEUE_ITEMS = 20
MAX_HISTORY_POINTS = 60
MAX_SESSIONS = 40
MAX_RETESTS = 20
MAX_DAILY = 30
MAX_ANSWER = 2000
MAX_KNOWLEDGE = 40
RETEST_INTERVAL_DAYS = 14
RETEST_COUNT = 5
RETEST_MIN = 3
RETEST_MAX = 8
VARIANT_COUNT = 3
VARIANT_MAX = 5
SELF_RATINGS = {'correct': 1.0, 'partial': 0.5, 'wrong': 0.0}
# 今日遗忘复习：覆盖的知识点数、默认题量与题量范围（每题约 2 分钟）。
DAILY_TARGETS = 3
DAILY_COUNT = 4
DAILY_MIN = 3
DAILY_MAX = 8
DAILY_PER_TARGET = 2
DAILY_SOURCE = '遗忘复习'

# 判断先修是否「已具备」的阈值。
PREREQ_READY = 0.5
MASTERED = 0.8
WEAK = 0.6


class CoachError(Exception):
    """Only fixed, user-safe messages may cross the API boundary."""

    def __init__(self, message: str, status: int = 422):
        super().__init__(message)
        self.message = message
        self.status = status


# --------------------------------------------------------------------------- knowledge graph

# 知识网络来自版本化数据包 backend/data/knowledge/*.json（见 backend/knowledge_graph.py）。
# 新增知识点或学科只需扩展数据包，无需修改本模块。
Concept = kg.Concept
GRAPH = kg.load_graph(allowed_generators=kg.ALLOWED_GENERATORS)
CONCEPTS: tuple[Concept, ...] = GRAPH.concepts
_CONCEPT_ORDER: tuple[str, ...] = GRAPH.order
_CONCEPTS: dict[str, Concept] = GRAPH.by_name
_ALIASES: dict[str, str] = GRAPH.aliases
_GRAPH_EDGES: tuple[dict, ...] = GRAPH.edges
_GRAPH_META = {'revision': GRAPH.revision, 'packs': list(GRAPH.packs),
               'subjects': list(GRAPH.subjects), 'strands': list(GRAPH.strands),
               'stages': list(GRAPH.stages), 'concepts': len(CONCEPTS), 'edges': len(_GRAPH_EDGES)}
_SUBJECT_META: tuple[dict, ...] = tuple(
    {'name': item['name'], 'title': item['title'], 'description': item['description'],
     'packs': list(item['packs']), 'sources': list(item['sources']),
     'concepts': item['concepts'], 'edges': item['edges'],
     'strands': list(item['strands']), 'stages': list(item['stages']),
     'revision': item['revision']}
    for item in GRAPH.subject_meta)
_SUBJECT_FALLBACK = '其他'

# 概念辨析题（选择 / 填空），用于没有数值生成器的知识点与复测抽题。
CONCEPT_BANK: dict[str, list[dict]] = {
    '等式性质': [
        {'type': 'choice', 'stem': '若 a = b，则下列等式一定成立的是（ ）',
         'options': ['a + 3 = b + 3', 'a + 3 = b − 3', '3a = b ÷ 3', 'a − 3 = b + 3'], 'answer': 'A',
         'explanation': '等式两边同时加上 3，等式仍然成立；B、D 两边加的数不同，C 两边运算不同。'},
        {'type': 'choice', 'stem': '由 3x = 12 得到 x = 4，依据是（ ）',
         'options': ['等式两边同时除以 3', '等式两边同时加 3', '等式两边同时乘 3', '移项'], 'answer': 'A',
         'explanation': '等式两边同时除以同一个非零数 3，等式仍成立。'},
    ],
    '移项': [
        {'type': 'choice', 'stem': '解方程 3x + 5 = 2x − 1，移项后正确的是（ ）',
         'options': ['3x − 2x = −1 − 5', '3x − 2x = −1 + 5', '3x + 2x = −1 − 5', '3x − 2x = 1 − 5'], 'answer': 'A',
         'explanation': '2x 移到左边变 −2x，+5 移到右边变 −5，得 3x − 2x = −1 − 5。'},
        {'type': 'choice', 'stem': '解方程 2x − 3 = 5，移项后正确的是（ ）',
         'options': ['2x = 5 − 3', '2x = 5 + 3', '2x = −5 − 3', '2x = 3 − 5'], 'answer': 'B',
         'explanation': '−3 移到等号右边要变号，变成 +3，所以 2x = 5 + 3。'},
    ],
    '负数移项': [
        {'type': 'choice', 'stem': '解方程 2x − 3 = 5 时，移项正确的是（ ）',
         'options': ['2x = 5 − 3', '2x = 5 + 3', '2x = −5 − 3', '2x = 3 − 5'], 'answer': 'B',
         'explanation': '移项要变号：左边的 −3 移到右边变为 +3，得 2x = 5 + 3，x = 4。'},
        {'type': 'choice', 'stem': '解方程 −2x + 7 = 1，移项后正确的是（ ）',
         'options': ['−2x = 1 − 7', '−2x = 1 + 7', '2x = 1 − 7', '−2x = 7 − 1'], 'answer': 'A',
         'explanation': '+7 移到右边变为 −7，得 −2x = 1 − 7，x = 3。'},
    ],
    '去括号': [
        {'type': 'choice', 'stem': '去括号：−(2x − 3) = （ ）',
         'options': ['−2x − 3', '−2x + 3', '2x − 3', '2x + 3'], 'answer': 'B',
         'explanation': '括号前是负号，去括号后括号内每一项都变号：−2x + 3。'},
        {'type': 'choice', 'stem': '解方程 2(x − 3) = 8，去括号后正确的是（ ）',
         'options': ['2x − 3 = 8', '2x − 6 = 8', '2x + 6 = 8', 'x − 6 = 8'], 'answer': 'B',
         'explanation': '括号外的 2 要乘括号内每一项：2x − 6 = 8。'},
    ],
    '合并同类项': [
        {'type': 'choice', 'stem': '合并同类项 3x − 5x 的结果是（ ）',
         'options': ['−2x', '2x', '−2', '8x'], 'answer': 'A',
         'explanation': '同类项合并只把系数相加：3 − 5 = −2，结果是 −2x。'},
        {'type': 'choice', 'stem': '下列各组中是同类项的是（ ）',
         'options': ['3x²y 与 −2xy²', '2ab 与 2a', '5x² 与 −x²', '3m 与 3n'], 'answer': 'C',
         'explanation': '同类项要求所含字母相同，且相同字母的指数也相同；5x² 与 −x² 符合。'},
    ],
    '整式加减': [
        {'type': 'choice', 'stem': '化简 (3x + 2) − (x − 5) 的结果是（ ）',
         'options': ['2x − 3', '2x + 7', '4x − 3', '2x + 3'], 'answer': 'B',
         'explanation': '去括号：3x + 2 − x + 5 = 2x + 7。'},
        {'type': 'choice', 'stem': '化简 2a + 3b − a + b 的结果是（ ）',
         'options': ['a + 4b', 'a + 2b', '3a + 4b', 'a + 3b'], 'answer': 'A',
         'explanation': '合并同类项：(2a − a) + (3b + b) = a + 4b。'},
    ],
    '整式乘法': [
        {'type': 'choice', 'stem': '计算 2x · 3x² 的结果是（ ）',
         'options': ['6x²', '6x³', '5x³', '6x'], 'answer': 'B',
         'explanation': '系数相乘 2×3=6，同底数幂相乘 x·x²=x³，得 6x³。'},
        {'type': 'choice', 'stem': '计算 (x + 2)(x + 3) 的结果是（ ）',
         'options': ['x² + 6', 'x² + 5x + 6', 'x² + 5x + 5', 'x² + 6x + 6'], 'answer': 'B',
         'explanation': '用分配律展开：x² + 3x + 2x + 6 = x² + 5x + 6。'},
    ],
    '乘法公式': [
        {'type': 'choice', 'stem': '计算 (x + 3)(x − 3) 的结果是（ ）',
         'options': ['x² − 9', 'x² + 9', 'x² − 6x + 9', 'x² + 6x + 9'], 'answer': 'A',
         'explanation': '平方差公式 (a+b)(a−b)=a²−b²，得 x² − 9。'},
        {'type': 'choice', 'stem': '计算 (x − 2)² 的结果是（ ）',
         'options': ['x² − 4', 'x² + 4', 'x² − 4x + 4', 'x² − 4x − 4'], 'answer': 'C',
         'explanation': '完全平方公式 (a−b)²=a²−2ab+b²，得 x² − 4x + 4。'},
    ],
    '完全平方公式': [
        {'type': 'choice', 'stem': 'x² + 6x + 9 可以写成（ ）',
         'options': ['(x + 3)²', '(x − 3)²', '(x + 6)²', '(x + 9)²'], 'answer': 'A',
         'explanation': '首平方 x²、尾平方 3²、积的 2 倍 2·x·3=6x，所以是 (x + 3)²。'},
        {'type': 'choice', 'stem': '计算 (2x + 1)² 的结果是（ ）',
         'options': ['4x² + 1', '4x² + 2x + 1', '4x² + 4x + 1', '2x² + 4x + 1'], 'answer': 'C',
         'explanation': '(2x)² + 2·2x·1 + 1² = 4x² + 4x + 1。'},
    ],
    '平方差公式': [
        {'type': 'choice', 'stem': '计算 (2x + 5)(2x − 5) 的结果是（ ）',
         'options': ['4x² − 25', '4x² + 25', '2x² − 25', '4x² − 10x + 25'], 'answer': 'A',
         'explanation': '(2x)² − 5² = 4x² − 25。'},
        {'type': 'choice', 'stem': '下列可以用平方差公式计算的是（ ）',
         'options': ['(a + b)(b + a)', '(a − b)(−a + b)', '(a + b)(a − b)', '(a − b)(−a − b)'], 'answer': 'C',
         'explanation': '(a + b)(a − b) 符合 (a+b)(a−b) 的形式。'},
    ],
    '因式分解': [
        {'type': 'choice', 'stem': '把 x² − 5x + 6 因式分解，结果是（ ）',
         'options': ['(x − 2)(x − 3)', '(x + 2)(x + 3)', '(x − 1)(x − 6)', '(x + 1)(x − 6)'], 'answer': 'A',
         'explanation': '找到两数之积为 6、之和为 −5：−2 与 −3，所以 x² − 5x + 6 = (x − 2)(x − 3)。'},
        {'type': 'choice', 'stem': '把 2x² − 8 因式分解，结果是（ ）',
         'options': ['2(x² − 4)', '2(x − 2)(x + 2)', '(x − 2)(x + 2)', '2(x − 2)²'], 'answer': 'B',
         'explanation': '先提公因式 2，再用平方差公式分解到底：2(x − 2)(x + 2)。'},
    ],
    '平方根': [
        {'type': 'choice', 'stem': '9 的平方根是（ ）',
         'options': ['3', '−3', '±3', '81'], 'answer': 'C',
         'explanation': '因为 (±3)² = 9，所以 9 的平方根是 ±3。'},
        {'type': 'choice', 'stem': '下列各式中，没有意义的是（ ）',
         'options': ['√4', '√0', '√(−9)', '√9'], 'answer': 'C',
         'explanation': '负数没有实数平方根，所以 √(−9) 没有意义。'},
    ],
    '二次根式': [
        {'type': 'choice', 'stem': '化简 √16 的结果是（ ）',
         'options': ['4', '±4', '8', '2'], 'answer': 'A',
         'explanation': '√16 表示 16 的算术平方根，结果为 4。'},
        {'type': 'choice', 'stem': '计算 √8 × √2 的结果是（ ）',
         'options': ['4', '8', '16', '√10'], 'answer': 'A',
         'explanation': '√8 × √2 = √(8×2) = √16 = 4。'},
    ],
    '二元一次方程组': [
        {'type': 'choice', 'stem': '方程组 x + y = 5, x − y = 1 的解是（ ）',
         'options': ['x = 3, y = 2', 'x = 2, y = 3', 'x = 4, y = 1', 'x = 1, y = 4'], 'answer': 'A',
         'explanation': '两式相加得 2x = 6，x = 3；代入得 y = 2。'},
        {'type': 'choice', 'stem': '解二元一次方程组常用的消元方法是（ ）',
         'options': ['代入消元法和加减消元法', '配方法和公式法', '因式分解法', '十字相乘法'], 'answer': 'A',
         'explanation': '二元一次方程组通过代入消元或加减消元转化为一元一次方程。'},
    ],
    '平面直角坐标系': [
        {'type': 'choice', 'stem': '点 P(−2, 3) 在平面直角坐标系的（ ）',
         'options': ['第一象限', '第二象限', '第三象限', '第四象限'], 'answer': 'B',
         'explanation': '横坐标小于 0、纵坐标大于 0，在第二象限。'},
        {'type': 'choice', 'stem': '点 M(0, −4) 在（ ）',
         'options': ['x 轴正半轴', 'y 轴负半轴', '第三象限', '原点'], 'answer': 'B',
         'explanation': '横坐标为 0 的点在 y 轴上，纵坐标为 −4 在 y 轴负半轴。'},
    ],
    '函数概念': [
        {'type': 'choice', 'stem': '下列关系中，y 是 x 的函数的是（ ）',
         'options': ['y² = x', 'y = 2x + 1', '|y| = x', 'x² + y² = 1'], 'answer': 'B',
         'explanation': '对每一个 x，y 都有唯一确定的值与之对应才是函数，只有 y = 2x + 1 满足。'},
        {'type': 'choice', 'stem': '函数 y = √(x − 1) 中，自变量 x 的取值范围是（ ）',
         'options': ['x ≥ 1', 'x > 1', 'x ≤ 1', 'x ≠ 1'], 'answer': 'A',
         'explanation': '被开方数非负：x − 1 ≥ 0，即 x ≥ 1。'},
    ],
    '一次函数': [
        {'type': 'choice', 'stem': '一次函数 y = 2x + 3 的图像不经过（ ）',
         'options': ['第一象限', '第二象限', '第三象限', '第四象限'], 'answer': 'D',
         'explanation': 'k>0、b>0，直线经过第一、二、三象限，不经过第四象限。'},
        {'type': 'choice', 'stem': '一次函数 y = −x + 2 中，y 随 x 的增大而（ ）',
         'options': ['增大', '减小', '不变', '无法确定'], 'answer': 'B',
         'explanation': 'k = −1 < 0，y 随 x 的增大而减小。'},
    ],
    '反比例函数': [
        {'type': 'choice', 'stem': '反比例函数 y = 6/x 的图像在（ ）',
         'options': ['第一、三象限', '第二、四象限', '第一、二象限', '第三、四象限'], 'answer': 'A',
         'explanation': 'k = 6 > 0，图像在第一、三象限。'},
        {'type': 'choice', 'stem': '若点 (2, 3) 在反比例函数 y = k/x 的图像上，则 k =（ ）',
         'options': ['5', '6', '1', '2/3'], 'answer': 'B',
         'explanation': '把 x = 2、y = 3 代入 y = k/x，得 k = xy = 6。'},
    ],
    '二次函数': [
        {'type': 'choice', 'stem': '抛物线 y = x² − 4x + 3 的对称轴是（ ）',
         'options': ['x = 2', 'x = −2', 'x = 4', 'x = −4'], 'answer': 'A',
         'explanation': '对称轴 x = −b/(2a) = 4/2 = 2。'},
        {'type': 'choice', 'stem': '抛物线 y = −x² + 2x + 3 的开口方向是（ ）',
         'options': ['向上', '向下', '向左', '向右'], 'answer': 'B',
         'explanation': 'a = −1 < 0，抛物线开口向下。'},
    ],
    '概率初步': [
        {'type': 'choice', 'stem': '掷一枚质地均匀的骰子，向上一面的点数是偶数的概率是（ ）',
         'options': ['1/6', '1/3', '1/2', '2/3'], 'answer': 'C',
         'explanation': '偶数有 2、4、6 共 3 个，概率为 3/6 = 1/2。'},
        {'type': 'choice', 'stem': '下列事件中，是必然事件的是（ ）',
         'options': ['明天会下雨', '掷一枚硬币正面朝上', '太阳从东方升起', '买一张彩票中奖'], 'answer': 'C',
         'explanation': '在一定条件下必然发生的事件是必然事件，太阳从东方升起是必然事件。'},
    ],
    '统计初步': [
        {'type': 'choice', 'stem': '一组数据 2, 3, 3, 4, 8 的中位数是（ ）',
         'options': ['3', '4', '3.5', '8'], 'answer': 'A',
         'explanation': '数据已从小到大排列，正中间的数是 3。'},
        {'type': 'choice', 'stem': '甲、乙两组数据平均数相同，方差分别为 0.4 和 1.2，则（ ）',
         'options': ['甲组更稳定', '乙组更稳定', '两组一样稳定', '无法比较'], 'answer': 'A',
         'explanation': '方差越小数据波动越小、越稳定，0.4 < 1.2，所以甲组更稳定。'},
    ],
}


def resolve_concept(name: str) -> str:
    """Map a free-form knowledge name to a graph concept when possible."""
    return kg.find_concept(GRAPH, name, MAX_KNOWLEDGE)


def match_concept(name: str) -> dict:
    """Resolve a free-form name with a confidence score (exact 1.0 / alias 0.95 / substring 0.8)."""
    return kg.match_concept(GRAPH, name, MAX_KNOWLEDGE)


def graph_meta() -> dict:
    """Describe the loaded graph packs (revision, subjects, strands, stages, counts, subject meta)."""
    return {**_GRAPH_META, 'subjectMeta': [dict(item) for item in _SUBJECT_META]}


def _ancestors(name: str) -> list[str]:
    """Transitive prerequisites of ``name`` ordered root-first (cycle-safe)."""
    seen: set[str] = set()
    order: list[str] = []

    def visit(current: str):
        concept = _CONCEPTS.get(current)
        if concept is None:
            return
        for prereq in concept.prereqs:
            if prereq in seen:
                continue
            seen.add(prereq)
            visit(prereq)
            if prereq not in order:
                order.append(prereq)

    visit(name)
    return order


def _dependents(name: str) -> list[str]:
    return [c.name for c in CONCEPTS if name in c.prereqs]


# --------------------------------------------------------------------------- date helpers

def _local_now(now: datetime | None = None) -> datetime:
    return now if now is not None else datetime.now().astimezone()


def _today(now: datetime | None = None) -> date:
    return _local_now(now).date()


def _stamp(now: datetime | None = None) -> str:
    return _local_now(now).strftime('%Y-%m-%dT%H:%M:%S')


def _parse_date(value) -> date | None:
    if not isinstance(value, str):
        return None
    try:
        return datetime.strptime(value[:10], '%Y-%m-%d').date()
    except ValueError:
        return None


_CN_NUMBERS = {1: '一', 2: '两', 3: '三', 4: '四', 5: '五', 6: '六', 7: '七', 8: '八', 9: '九', 10: '十'}


def _cn_count(n: int) -> str:
    return _CN_NUMBERS.get(n, str(n))


def _clamp(value: float, low: float, high: float) -> float:
    return max(low, min(high, value))


def _status_of(mastery: float | None) -> str:
    if mastery is None:
        return 'new'
    if mastery >= MASTERED:
        return 'mastered'
    if mastery >= WEAK:
        return 'learning'
    return 'weak'


STATUS_LABELS = {'new': '未学', 'weak': '薄弱', 'learning': '巩固中', 'mastered': '已掌握'}


# --------------------------------------------------------------------------- storage

def coach_root(root) -> Path:
    return Path(root) / 'workspaces' / 'student' / COACH_DIR


def _state_path(root) -> Path:
    return coach_root(root) / STATE_FILE


_LOCKS: dict[str, threading.Lock] = {}
_LOCKS_GUARD = threading.Lock()


def _lock(root) -> threading.Lock:
    key = os.path.normcase(os.path.realpath(os.path.abspath(str(coach_root(root)))))
    with _LOCKS_GUARD:
        return _LOCKS.setdefault(key, threading.RLock())


def _default_state() -> dict:
    return {
        'version': STATE_VERSION,
        'updatedAt': '',
        'masteryHistory': {},
        'reviews': {},
        'knowledge': {},
        'variantSessions': [],
        'retests': [],
        'dailySessions': [],
        'plan': None,
    }


def _normalize_state(raw) -> dict:
    state = _default_state()
    if not isinstance(raw, dict):
        return state
    if isinstance(raw.get('updatedAt'), str):
        state['updatedAt'] = raw['updatedAt'][:32]
    for key in ('masteryHistory', 'reviews', 'knowledge'):
        if isinstance(raw.get(key), dict):
            state[key] = raw[key]
    for key in ('variantSessions', 'retests', 'dailySessions'):
        if isinstance(raw.get(key), list):
            state[key] = raw[key]
    if isinstance(raw.get('plan'), dict):
        state['plan'] = raw['plan']
    return state


def _state_backup_path(root) -> Path:
    return coach_root(root) / STATE_BACKUP_FILE


def _archive_state_file(root, path: Path, kind: str) -> Path | None:
    """Move an unreadable or oversized state file aside so it is never silently overwritten."""
    try:
        target = coach_root(root) / f'state.{kind}-{secrets.token_hex(4)}.json'
        os.replace(path, target)
    except OSError:
        return None
    try:
        rows = sorted(path.parent.glob(f'state.{kind}-*.json'),
                      key=lambda item: item.stat().st_mtime, reverse=True)
        for stale in rows[MAX_STATE_ARCHIVES:]:
            try:
                stale.unlink()
            except OSError:
                pass
    except OSError:
        pass
    return target


def _read_state_file(path: Path, limit: int) -> tuple[dict | None, str]:
    """Return ``(raw, problem)``; problem is '' on success, else missing/oversize/corrupt/unreadable."""
    try:
        size = path.stat().st_size
    except FileNotFoundError:
        return None, 'missing'
    except OSError:
        return None, 'unreadable'
    if size > limit:
        return None, 'oversize'
    try:
        raw = json.loads(path.read_text(encoding='utf-8'))
    except (OSError, UnicodeDecodeError, ValueError):
        return None, 'corrupt'
    if not isinstance(raw, dict):
        return None, 'corrupt'
    return raw, ''


def _restore_state_file(source: Path, target: Path):
    payload = source.read_bytes()
    target.parent.mkdir(parents=True, exist_ok=True)
    handle, temp = tempfile.mkstemp(prefix=target.name + '.', suffix='.tmp', dir=str(target.parent))
    try:
        with os.fdopen(handle, 'wb') as stream:
            stream.write(payload)
        os.replace(temp, target)
    except BaseException:
        try:
            os.unlink(temp)
        except OSError:
            pass
        raise


def _preserve_previous_state(root, path: Path) -> bool:
    """Rotate a readable state into the backup; archive an invalid one before overwriting it.

    Returns ``False`` when an unreadable or oversized previous file could not be archived,
    in which case the caller must not overwrite it.
    """
    backup = path.with_name(STATE_BACKUP_FILE)
    try:
        if not path.exists():
            return True
        size = path.stat().st_size
    except OSError:
        return False
    if size > MAX_STATE_BYTES:
        return _archive_state_file(root, path, 'overlimit') is not None
    try:
        payload = path.read_bytes()
        raw = json.loads(payload.decode('utf-8'))
    except (OSError, UnicodeDecodeError, ValueError):
        return _archive_state_file(root, path, 'corrupt') is not None
    if not isinstance(raw, dict):
        return _archive_state_file(root, path, 'corrupt') is not None
    try:
        handle, temp = tempfile.mkstemp(prefix=backup.name + '.', suffix='.tmp', dir=str(path.parent))
        try:
            with os.fdopen(handle, 'wb') as stream:
                stream.write(payload)
            os.replace(temp, backup)
        except BaseException:
            try:
                os.unlink(temp)
            except OSError:
                pass
            raise
    except OSError:
        # 备份写不进去时仍允许保存主文件，但不能让旧备份被坏数据覆盖。
        pass
    return True


def _serialize_state_fitted(state: dict) -> str:
    """Serialise the state, compacting old records if the payload would exceed the read limit."""
    data = json.dumps(state, ensure_ascii=False, indent=2)
    if len(data.encode('utf-8')) <= MAX_STATE_BYTES:
        return data
    for level in range(1, COMPACT_MAX_LEVEL + 1):
        _compact_state(state, level)
        data = json.dumps(state, ensure_ascii=False, indent=2)
        if len(data.encode('utf-8')) <= MAX_STATE_BYTES:
            logger.warning('Learning coach state exceeded %d bytes; compacted at level %d.',
                           MAX_STATE_BYTES, level)
            return data
    raise CoachError(ERR_WRITE, 503)


def _load_state(root) -> dict:
    path = _state_path(root)
    backup = _state_backup_path(root)
    with _lock(root):
        raw, problem = _read_state_file(path, MAX_STATE_BYTES)
        if raw is not None:
            return _normalize_state(raw)
        if problem == 'oversize':
            # 超过读取上限时不再直接丢弃旧记录：先在恢复上限内解析并立即压缩写回。
            raw, _ = _read_state_file(path, STATE_RECOVERY_BYTES)
            if raw is not None:
                state = _normalize_state(raw)
                _prune(state)
                try:
                    _save_state(root, state)
                    logger.warning('Learning coach state exceeded %d bytes; compacted and kept old records.',
                                   MAX_STATE_BYTES)
                except CoachError:
                    logger.warning('Learning coach state exceeded %d bytes and could not be compacted.',
                                   MAX_STATE_BYTES)
                return state
            archived = _archive_state_file(root, path, 'overlimit')
            logger.warning('Learning coach state is too large and unreadable; archived to %s.', archived)
        elif problem == 'corrupt':
            archived = _archive_state_file(root, path, 'corrupt')
            logger.warning('Could not read the learning coach state file; archived to %s.', archived)
        backup_raw, _ = _read_state_file(backup, MAX_STATE_BYTES)
        if backup_raw is not None:
            state = _normalize_state(backup_raw)
            try:
                _restore_state_file(backup, path)
                logger.warning('Restored learning coach state from backup.')
            except OSError:
                logger.warning('Could not restore learning coach state from backup.')
            return state
        return _default_state()


def _save_state(root, state: dict, now: datetime | None = None):
    state['updatedAt'] = _stamp(now)
    state['version'] = STATE_VERSION
    path = _state_path(root)
    with _lock(root):
        payload = _serialize_state_fitted(state)
        try:
            path.parent.mkdir(parents=True, exist_ok=True)
            if not _preserve_previous_state(root, path):
                raise CoachError(ERR_WRITE, 503)
            handle, temp = tempfile.mkstemp(prefix=path.name + '.', suffix='.tmp', dir=str(path.parent))
            try:
                with os.fdopen(handle, 'w', encoding='utf-8', newline='') as stream:
                    stream.write(payload)
                os.replace(temp, path)
            except BaseException:
                try:
                    os.unlink(temp)
                except OSError:
                    pass
                raise
        except OSError as exc:
            raise CoachError(ERR_WRITE, 503) from exc


def _read_study(root) -> tuple[dict, list[dict]]:
    """Read progress and mistakes from the study archive, tolerating a missing archive."""
    try:
        data = study._read_archive_data(root)
        progress = data['progress'] if isinstance(data.get('progress'), dict) else study._default_progress()
        # 第 8 阶段：学生确认误判后作废的错题保留可查阅，但不再进入复习队列、风险、计划与
        # 薄弱点建议；旧文件没有 voided 字段时视为有效。
        mistakes = [m for m in data.get('mistakes', [])
                    if isinstance(m, dict) and m.get('id') and not m.get('voided')]
        return progress, mistakes
    except (study.StudyError, OSError) as exc:
        logger.warning('Study archive unreadable while planning: %s', type(exc).__name__)
        return study._default_progress(), []


# --------------------------------------------------------------------------- mastery & history

def _history(state: dict, knowledge: str) -> list[dict]:
    points = state['masteryHistory'].get(knowledge)
    return [p for p in points if isinstance(p, dict) and isinstance(p.get('value'), (int, float))] \
        if isinstance(points, list) else []


def _current_mastery(progress: dict, state: dict, knowledge: str) -> float | None:
    value = progress.get('mastery', {}).get(knowledge)
    if isinstance(value, (int, float)):
        return round(float(value), 2)
    points = _history(state, knowledge)
    if points:
        return round(float(points[-1]['value']), 2)
    return None


def _mastery_map(progress: dict, state: dict) -> dict[str, float]:
    names = set(progress.get('mastery', {})) | set(state.get('masteryHistory', {}))
    result = {}
    for name in names:
        value = _current_mastery(progress, state, name)
        if value is not None:
            result[name] = value
    return result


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


def _seed_history(state: dict, progress: dict, today: date) -> bool:
    """Give existing archive mastery a first observation point so the history view is not empty."""
    changed = False
    for name, value in progress.get('mastery', {}).items():
        if not isinstance(value, (int, float)) or name in state['masteryHistory']:
            continue
        state['masteryHistory'][name] = [{
            'date': today.isoformat(), 'at': _stamp(), 'value': round(float(value), 2),
            'source': '学习档案', 'delta': 0.0,
        }]
        changed = True
    return changed


def _prepare_state(root, progress: dict, mistakes: list[dict], today: date) -> dict:
    """Load state, seed the mastery history and bring memory records in line with the archive.

    Callers hold the lock and save, so anything created here is persisted.
    """
    state = _load_state(root)
    _seed_history(state, progress, today)
    _sync_memories(state, progress, mistakes, today)
    return state


def _state_for(root, progress: dict, mistakes: list[dict], today: date,
               now: datetime | None = None) -> dict:
    """Prepared state for read-only views; a first sight of the archive is persisted so it ages."""
    with _lock(root):
        state = _load_state(root)
        changed = _seed_history(state, progress, today)
        changed = _sync_memories(state, progress, mistakes, today) or changed
        if changed:
            try:
                _save_state(root, state, now)
            except CoachError:
                logger.warning('Could not persist the seeded mastery history.')
        return state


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



def _sync_memories(state: dict, progress: dict, mistakes: list[dict], today: date) -> bool:
    """Give every knowledge point and mistake a memory record and fold in outside observations.

    A knowledge point the coach has not seen gets a cold-start record (strength from mastery,
    anchored on the latest real observation). A mastery value that changed in the study archive
    behind the coach's back (practice loop, study-coach conversation) counts as one observation.
    """
    changed = False
    mastery = progress.get('mastery') if isinstance(progress.get('mastery'), dict) else {}
    by_kp = _kp_mistakes(mistakes)
    task_dates: dict[str, list[date]] = {}
    latest_task: date | None = None
    tasks = progress.get('tasks') if isinstance(progress.get('tasks'), list) else []
    for task in tasks:
        if not isinstance(task, dict):
            continue
        parsed = _parse_date(task.get('date'))
        if parsed is None or parsed > today:
            continue
        latest_task = parsed if latest_task is None or parsed > latest_task else latest_task
        name = resolve_concept(str(task.get('topic') or ''))
        if name:
            task_dates.setdefault(name, []).append(parsed)
    for name in _all_knowledge(progress, state, mistakes):
        value = mastery.get(name)
        value = float(value) if isinstance(value, (int, float)) and not isinstance(value, bool) else None
        dates = [_parse_date(point.get('date')) for point in _history(state, name)
                 if point.get('source') != '学习档案']
        dates += [_parse_date(row.get('date')) for row in by_kp.get(name, [])]
        dates += task_dates.get(name, [])
        dates = [parsed for parsed in dates if parsed is not None and parsed <= today]
        if dates:
            anchor = max(dates)
        elif latest_task is not None:
            anchor = latest_task
        else:
            anchor = today - timedelta(days=fc.COLD_START_DAYS)
        entry = state['knowledge'].get(name)
        record = fc.ensure(entry, stability=fc.initial_stability(value), last_review=anchor)
        if record is not entry:
            record['knowledge'] = name
            record['lastMastery'] = value
            state['knowledge'][name] = record
            changed = True
            continue
        previous = record.get('lastMastery')
        if value is not None and (not isinstance(previous, (int, float)) or isinstance(previous, bool)
                                  or abs(float(previous) - value) > 0.005):
            # 练习闭环或学习教练对话改了掌握度：当作一次外部观测。
            record = fc.review(record, value, today)
            record['knowledge'] = name
            record['lastMastery'] = value
            state['knowledge'][name] = record
            _record_external_mastery(state, name, value, today)
            changed = True
    for row in mistakes:
        entry = state['reviews'].get(row['id'])
        if fc.is_memory(entry):
            continue
        record = fc.ensure(entry, stability=fc.stability_for_stage(row.get('stage')),
                           last_review=_parse_date(row.get('date')) or today,
                           due=_parse_date(row.get('next_review')))
        record['mistakeId'] = row['id']
        record['knowledge'] = resolve_concept(row.get('topic') or '') or '未分类'
        state['reviews'][row['id']] = record
        changed = True
    return changed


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


# --------------------------------------------------------------------------- risk & queue

def _kp_memory(state: dict, knowledge: str, today: date, mastery: float | None = None) -> dict:
    """Memory record of a knowledge point; after syncing it always exists (fallback is not saved)."""
    entry = state['knowledge'].get(knowledge)
    if fc.is_memory(entry):
        return entry
    return fc.new_memory(fc.initial_stability(mastery), today - timedelta(days=fc.COLD_START_DAYS))


def _mistake_memory(state: dict, row: dict, today: date) -> dict:
    """Memory record of a mistake; after syncing it always exists (fallback is not saved)."""
    entry = state['reviews'].get(row['id'])
    if fc.is_memory(entry):
        return entry
    return fc.ensure(entry, stability=fc.stability_for_stage(row.get('stage')),
                     last_review=_parse_date(row.get('date')) or today,
                     due=_parse_date(row.get('next_review')))


def _mistake_memories(state: dict, mistakes: list[dict], today: date) -> dict[str, dict]:
    return {row['id']: _mistake_memory(state, row, today) for row in mistakes}


def _due_count(state: dict, mistakes: list[dict], today: date) -> int:
    return sum(1 for row in mistakes if _mistake_memory(state, row, today)['due'] <= today.isoformat())


def _observe_knowledge(state: dict, knowledge: str, score: float, today: date,
                        mastery: float | None = None) -> dict:
    """Fold one scored observation into a knowledge point's memory (caller saves)."""
    memory = fc.review(_kp_memory(state, knowledge, today, mastery), score, today)
    memory['knowledge'] = knowledge
    state['knowledge'][knowledge] = memory
    return memory


def _expose_knowledge(state: dict, knowledge: str, mastery: float | None, today: date) -> dict:
    """Learning something new: re-anchor the memory on today without counting a recall outcome."""
    previous = state['knowledge'].get(knowledge)
    stability = fc.initial_stability(mastery)
    if fc.is_memory(previous):
        stability = max(float(previous['stability']), stability)
        interval = fc.interval_for(stability)
        memory = {**previous, 'stability': round(stability, 2), 'lastReview': today.isoformat(),
                  'interval': interval, 'due': (today + timedelta(days=interval)).isoformat()}
    else:
        memory = fc.new_memory(stability, today)
    memory['knowledge'] = knowledge
    if mastery is not None:
        memory['lastMastery'] = mastery
    state['knowledge'][knowledge] = memory
    return memory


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


def _kp_mistakes(mistakes: list[dict]) -> dict[str, list[dict]]:
    grouped: dict[str, list[dict]] = {}
    for row in mistakes:
        kp = resolve_concept(row.get('topic') or '')
        if kp:
            grouped.setdefault(kp, []).append(row)
    return grouped


def _all_knowledge(progress: dict, state: dict, mistakes: list[dict]) -> list[str]:
    names: list[str] = []
    for source in (progress.get('mastery', {}), state.get('masteryHistory', {}), _kp_mistakes(mistakes)):
        for name in source:
            name = str(name).strip()
            if name and name not in names:
                names.append(name)
    return names


def _risk_rows(progress: dict, state: dict, mistakes: list[dict], today: date) -> list[dict]:
    """Knowledge points ordered by how likely they are forgotten today (most at risk first)."""
    by_kp = _kp_mistakes(mistakes)
    memories = _mistake_memories(state, mistakes, today)
    ranked = []
    for knowledge in _all_knowledge(progress, state, mistakes):
        mastery = _current_mastery(progress, state, knowledge)
        hist = _history(state, knowledge)
        kp_mistakes = by_kp.get(knowledge, [])
        memory = _kp_memory(state, knowledge, today, mastery)
        confidence = _confidence(state, knowledge, today, mastery)
        info = _risk_for(mastery, kp_mistakes, memory, today, confidence['uncertainty'])
        exact = (1 - fc.retention(memory['stability'], info['daysSince'])
                 + RISK_UNCERTAINTY * confidence['uncertainty'])
        ranked.append((exact, {
            'id': f'kp:{knowledge}', 'kind': 'knowledge', 'title': knowledge, 'knowledge': knowledge,
            'mastery': mastery, 'status': _status_of(mastery), 'statusLabel': STATUS_LABELS[_status_of(mastery)],
            'mistakeCount': len(kp_mistakes),
            'dueMistakes': sum(1 for m in kp_mistakes if memories[m['id']]['due'] <= today.isoformat()),
            'nextReview': memory['due'], 'lastStudied': (hist[-1]['date'] if hist else ''),
            'subject': _CONCEPTS[knowledge].subject if knowledge in _CONCEPTS else _SUBJECT_FALLBACK,
            **info,
            'confidence': confidence['confidence'],
            'confidenceInterval': [confidence['low'], confidence['high']],
        }))
    ranked.sort(key=lambda item: (-item[0], item[1]['knowledge']))
    return [row for _exact, row in ranked]


def forgetting_view(root, now: datetime | None = None) -> dict:
    today = _today(now)
    progress, mistakes = _read_study(root)
    state = _state_for(root, progress, mistakes, today, now)
    rows = _risk_rows(progress, state, mistakes, today)
    return {
        'items': rows[:60],
        'summary': {
            'high': sum(1 for r in rows if r['level'] == 'high'),
            'medium': sum(1 for r in rows if r['level'] == 'medium'),
            'low': sum(1 for r in rows if r['level'] == 'low'),
        },
        'updatedAt': state.get('updatedAt', ''),
    }


def _queue_items(state: dict, progress: dict, mistakes: list[dict], today: date) -> list[dict]:
    """Due mistakes and knowledge points the curve flags, most urgent first."""
    by_kp = _kp_mistakes(mistakes)
    memories = _mistake_memories(state, mistakes, today)
    items: list[dict] = []
    horizon = (today + timedelta(days=2)).isoformat()
    for row in mistakes:
        memory = memories[row['id']]
        if memory['due'] > horizon:
            continue
        info = fc.predict(memory, today)
        knowledge = resolve_concept(row.get('topic') or '') or '未分类'
        mastery = _current_mastery(progress, state, knowledge)
        overdue = info['overdue']
        question = (row.get('question') or '').strip()
        title = (row.get('topic') or '').strip() or question[:24] or '错题'
        reason_bits = []
        if overdue > 0:
            reason_bits.append(f'已逾期 {overdue} 天')
        elif overdue == 0:
            reason_bits.append('今天到期')
        else:
            reason_bits.append(f'{-overdue} 天后到期')
        reason_bits.append(f"保留率 {round(info['retention'] * 100)}%")
        if row.get('error_type'):
            reason_bits.append(row['error_type'])
        if mastery is not None:
            reason_bits.append(f'掌握度 {round(mastery * 100)}%')
        priority = 0.6 * info['risk'] + 0.4 * (1 - (mastery if mastery is not None else 0.35))
        priority += 0.05 * min(len(by_kp.get(knowledge, [])), 3)
        items.append({
            'id': f"mistake:{row['id']}", 'kind': 'mistake', 'mistakeId': row['id'],
            'title': title[:60], 'knowledge': knowledge, 'topic': row.get('topic') or '',
            'question': question, 'myAnswer': row.get('my_answer') or '',
            'correctAnswer': row.get('correct_answer') or '', 'errorType': row.get('error_type') or '',
            'analysis': row.get('analysis') or '', 'source': row.get('source') or '',
            'stage': row.get('stage', 1), 'interval': memory['interval'],
            'due': memory['due'], 'overdue': overdue, 'dueToday': info['dueToday'],
            'upcoming': not info['dueToday'], 'mastery': mastery, 'risk': info['risk'],
            'reason': '，'.join(reason_bits), 'minutes': 2, 'priority': round(priority, 3),
        })
    for row in _risk_rows(progress, state, mistakes, today):
        if row['mastery'] is None and row['mistakeCount'] == 0 and not row['lastStudied']:
            continue
        weak = row['mastery'] is not None and row['mastery'] < WEAK
        if not (row['dueToday'] or weak or row['risk'] >= 0.5 or row['dueMistakes'] > 0):
            continue
        priority = 0.6 * row['risk'] + 0.4 * (1 - (row['mastery'] if row['mastery'] is not None else 0.35))
        if row['dueMistakes']:
            priority += 0.08
        due_today = row['dueToday'] or weak or bool(row['dueMistakes'])
        items.append({
            'id': row['id'], 'kind': 'knowledge', 'mistakeId': '', 'title': row['knowledge'],
            'knowledge': row['knowledge'], 'topic': row['knowledge'], 'question': '', 'myAnswer': '',
            'correctAnswer': '', 'errorType': '', 'analysis': '', 'source': '', 'stage': 0,
            'interval': row['interval'], 'due': row['due'], 'overdue': row['overdue'],
            'dueToday': due_today, 'upcoming': not due_today, 'mastery': row['mastery'],
            'risk': row['risk'], 'reason': row['reason'], 'minutes': 3, 'priority': round(priority, 3),
        })
    items.sort(key=lambda item: (-item['priority'], item['due'], item['id']))
    return items[:MAX_QUEUE_ITEMS]


_QUEUE_PREVIEW_KEYS = ('id', 'kind', 'title', 'knowledge', 'due', 'overdue', 'dueToday', 'mastery',
                       'risk', 'reason', 'priority')


def review_queue(root, now: datetime | None = None) -> dict:
    today = _today(now)
    progress, mistakes = _read_study(root)
    state = _state_for(root, progress, mistakes, today, now)
    items = _queue_items(state, progress, mistakes, today)
    return {
        'items': items,
        'counts': {
            'total': len(items),
            'due': sum(1 for item in items if item['dueToday']),
            'mistakes': sum(1 for item in items if item['kind'] == 'mistake'),
            'knowledge': sum(1 for item in items if item['kind'] == 'knowledge'),
            'highRisk': sum(1 for item in items if item['risk'] >= RISK_HIGH),
        },
        'date': today.isoformat(),
    }


# --------------------------------------------------------------------------- review completion

def _schedule_next(previous: dict, rating: str, today: date) -> dict:
    ease = float(previous.get('ease', 2.5) or 2.5)
    interval = int(previous.get('interval', 1) or 1)
    reps = int(previous.get('reps', 0) or 0)
    lapses = int(previous.get('lapses', 0) or 0)
    if rating == 'again':
        interval, reps, lapses = 1, 0, lapses + 1
        ease = max(1.3, ease - 0.2)
    elif rating == 'hard':
        interval, reps = max(1, round(interval * 1.2)), reps + 1
        ease = max(1.3, ease - 0.15)
    elif rating == 'good':
        interval = 1 if reps == 0 else max(1, round(interval * ease))
        reps += 1
    else:  # easy
        interval = max(2, round(max(1, interval) * ease * 1.3) + 1) if reps else 3
        reps += 1
        ease = min(3.2, ease + 0.15)
    interval = min(interval, 120)
    due = today + timedelta(days=interval)
    return {'due': due.isoformat(), 'interval': interval, 'ease': round(ease, 2), 'reps': reps,
            'lapses': lapses, 'lastReview': today.isoformat(), 'lastResult': rating}


def _evidence_module():
    try:
        from .round2 import evidence
        return evidence
    except Exception:
        return None


def _evidence_subject(knowledge: str) -> str:
    try:
        concept = _CONCEPTS.get(resolve_concept(knowledge) or knowledge)
        return concept.subject if concept is not None else ''
    except Exception:
        return ''


def _durable_hooks_disabled() -> bool:
    """测试/故障注入：让证据登记或生效失败而不影响旧业务返回（由对账恢复）。"""
    return False


def complete_review(root, item_id: str, rating: str, now: datetime | None = None, round2_store=None) -> dict:
    if not isinstance(item_id, str) or not item_id.strip() or len(item_id) > 100:
        raise CoachError('复习条目无效，请刷新后重试。')
    if rating not in RATINGS:
        raise CoachError('复习反馈无效，请选择「忘记了」「有点模糊」「记得」或「很熟练」。')
    item_id = item_id.strip()
    today = _today(now)
    progress, mistakes = _read_study(root)
    with _lock(root):
        state = _prepare_state(root, progress, mistakes, today)
        score = RATING_SCORE[rating]

        def already_reviewed(knowledge: str, memory: dict) -> dict:
            # 同一天重复点击不重复推进间隔，也不重复计入掌握度。
            plan, plan_changed = _sync_plan(root, state, progress, mistakes, today, now, save=False)
            _save_state(root, state, now)
            current = _current_mastery(progress, state, knowledge)
            return {
                'itemId': item_id, 'rating': rating, 'ratingLabel': RATING_LABELS[rating],
                'knowledge': knowledge,
                'mastery': {'knowledge': knowledge, 'before': current, 'after': current, 'delta': 0.0,
                            'level': _status_of(current)},
                'nextReview': memory.get('due', ''), 'interval': memory.get('interval', 1),
                'dueCount': _due_count(state, mistakes, today), 'planChanged': plan_changed,
                'alreadyReviewed': True, 'home': _home_payload(state, progress, mistakes, plan, today, now),
            }

        if item_id.startswith('mistake:'):
            mistake_id = item_id.split(':', 1)[1]
            row = next((m for m in mistakes if m['id'] == mistake_id), None)
            if row is None:
                raise CoachError('未找到这道错题，可能已删除。', 404)
            knowledge = resolve_concept(row.get('topic') or '') or '未分类'
            previous = _mistake_memory(state, row, today)
            # Newly synced archive/practice entries are anchored today with lastResult == ''.
            # They have not been reviewed yet; only a real review result makes same-day retry a no-op.
            if previous.get('lastReview') == today.isoformat() and previous.get('lastResult') in RATINGS:
                return already_reviewed(knowledge, previous)
            updated = fc.review(previous, score, today)
            updated['mistakeId'] = mistake_id
            updated['knowledge'] = knowledge
            state['reviews'][mistake_id] = updated
            # 复习这道错题也是复习它所在的知识点。
            _observe_knowledge(state, knowledge, score, today, _current_mastery(progress, state, knowledge))
            # 同步错题的复习阶段与下次复习日期到学习档案（Markdown front matter）。
            old_stage = row.get('stage', 1) if isinstance(row.get('stage'), int) else 1
            if rating in ('good', 'easy'):
                stage = min(8, old_stage + 1)
            elif rating == 'hard':
                stage = max(1, old_stage - 1)
            else:
                stage = 1
            try:
                study.apply_study_ops(root, [{'op': 'review', 'id': mistake_id, 'stage': stage,
                                              'next_review': updated['due']}])
                row['stage'], row['next_review'] = stage, updated['due']
            except (study.StudyError, OSError) as exc:
                logger.warning('Could not update the mistake review schedule: %s', type(exc).__name__)
            source = '错题复习'
        elif item_id.startswith('kp:'):
            knowledge = item_id.split(':', 1)[1].strip()[:MAX_KNOWLEDGE]
            if not knowledge:
                raise CoachError('复习条目无效，请刷新后重试。')
            previous = _kp_memory(state, knowledge, today, _current_mastery(progress, state, knowledge))
            if previous.get('lastReview') == today.isoformat() and previous.get('lastResult') in RATINGS:
                return already_reviewed(knowledge, previous)
            updated = _observe_knowledge(state, knowledge, score, today,
                                         _current_mastery(progress, state, knowledge))
            source = '无提示回忆'
        else:
            raise CoachError('复习条目无效，请刷新后重试。')
        evidence = [mm.evidence_of(score, 'self-rating', None)]
        # 第 8 阶段：旧写入前先把本次复习的证据与掌握度观测以 pending 登记（DPAPI 加密），
        # 旧状态保存成功后再 activate 生效；失败/中断由对账按 state.reviews/knowledge 确认。
        before_value = _current_mastery(progress, state, knowledge)
        ev = _evidence_module()
        ev_doc = ev_op = None
        staged = False
        if ev is not None and round2_store is not None:
            try:
                ev_doc, ev_op = ev.review_event(
                    item_id, rating, knowledge, _evidence_subject(knowledge), today.isoformat(),
                    mastery_before=before_value, score=score,
                    mistake_id=item_id.split(':', 1)[1] if item_id.startswith('mistake:') else '')
                ev.stage_evidence(round2_store, [ev_doc], [ev_op])
                staged = True
            except Exception:
                logger.warning('Review evidence could not be staged; it will replay on reconcile.')
                staged = False
        report = _apply_mastery(root, state, progress, {knowledge: (evidence, source)}, today, now)
        plan, plan_changed = _sync_plan(root, state, progress, mistakes, today, now, save=False)
        _save_state(root, state, now)
        if staged and ev is not None and ev_doc is not None and ev_op is not None:
            try:
                ev.activate_evidence(round2_store, {ev_doc['id']: {}}, [ev_op['id']])
            except Exception:
                logger.warning('Review evidence activation could not finish; it will replay later.')
        return {
            'itemId': item_id, 'rating': rating, 'ratingLabel': RATING_LABELS[rating],
            'knowledge': knowledge, 'mastery': report.get(knowledge),
            'nextReview': updated['due'], 'interval': updated['interval'],
            'dueCount': _due_count(state, mistakes, today), 'planChanged': plan_changed,
            'home': _home_payload(state, progress, mistakes, plan, today, now),
        }


def complete_task(root, task_id: str, now: datetime | None = None, round2_store=None) -> dict:
    if not isinstance(task_id, str) or not task_id.strip():
        raise CoachError('任务无效，请刷新后重试。')
    today = _today(now)
    progress, mistakes = _read_study(root)
    with _lock(root):
        state = _prepare_state(root, progress, mistakes, today)
        plan, _ = _sync_plan(root, state, progress, mistakes, today, now, save=False)
        task = next((t for t in plan['tasks'] if t.get('id') == task_id), None)
        if task is None:
            raise CoachError('未找到这个今日任务，请刷新后重试。', 404)
        ev = _evidence_module()
        learn_op = None
        staged = False
        if task.get('status') != 'done':
            task['status'] = 'done'
            if task.get('kind') == 'learn' and task.get('knowledge'):
                knowledge = str(task['knowledge'])
                # 第 8 阶段：学习新知识的掌握度观测也进入可重放账本（无逐题证据，按旧状态确认）。
                # 上游掌握度模型仍按「学习新知识不产生掌握度证据」处理：只重锚记忆，
                # 不写 progress.mastery、不追加 masteryHistory；Round2 账本独立记录该学习操作。
                if ev is not None and round2_store is not None:
                    try:
                        learn_op = ev.ledger_op(
                            knowledge, before=_current_mastery(progress, state, knowledge), score=0.45,
                            weight=MASTERY_NEW_WEIGHT, first_factor=FIRST_OBSERVATION_FACTOR,
                            source='学习新知识', kind='learn', event_ids=[], date=today.isoformat(),
                            op_id=f'op:learn:{today.isoformat()}:{ev._topic_token(knowledge)}'[:96])
                        ev.stage_evidence(round2_store, [], [learn_op])
                        staged = True
                    except Exception:
                        logger.warning('Learn-task evidence could not be staged; it will replay on reconcile.')
                        learn_op, staged = None, False
                _expose_knowledge(state, knowledge, _current_mastery(progress, state, knowledge), today)
        _save_state(root, state, now)
        if staged and ev is not None and learn_op is not None:
            try:
                ev.activate_evidence(round2_store, {}, [str(learn_op.get('id'))])
            except Exception:
                logger.warning('Learn-task evidence activation could not finish; it will replay later.')
        return _home_payload(state, progress, mistakes, plan, today, now)


# --------------------------------------------------------------------------- plan & insight

def _variant_label(knowledge: str) -> str:
    return '移项符号' if knowledge == '负数移项' else knowledge


def _error_pattern(state: dict, mistakes: list[dict], today: date) -> dict | None:
    window_start = today - timedelta(days=14)
    recent = []
    for row in mistakes:
        parsed = _parse_date(row.get('date'))
        if parsed and window_start <= parsed <= today:
            recent.append((row, parsed))
    if not recent:
        return None
    groups: dict[tuple[str, str], dict] = {}
    for row, parsed in recent:
        knowledge = resolve_concept(row.get('topic') or '') or '未分类'
        error_type = (row.get('error_type') or '').strip() or '未注明错因'
        group = groups.setdefault((knowledge, error_type), {
            'knowledge': knowledge, 'errorType': error_type, 'mistakes': [], 'latest': parsed})
        group['mistakes'].append(row)
        if parsed > group['latest']:
            group['latest'] = parsed
    best = sorted(groups.values(), key=lambda g: (-len(g['mistakes']), -g['latest'].toordinal(), g['knowledge']))[0]
    ordered = sorted(best['mistakes'], key=lambda m: (m.get('date', ''), m['id']), reverse=True)
    return {
        'knowledge': best['knowledge'], 'errorType': best['errorType'], 'count': len(best['mistakes']),
        'mistakeIds': [m['id'] for m in ordered], 'label': _variant_label(best['knowledge']),
    }


def _weak_knowledge(progress: dict, state: dict) -> list[tuple[str, float]]:
    mastery = _mastery_map(progress, state)
    rows = [(name, value) for name, value in mastery.items() if value < WEAK]
    rows.sort(key=lambda item: (item[1], item[0]))
    return rows


def _next_learning_target(progress: dict, state: dict, pattern: dict | None,
                          weak: list[tuple[str, float]]) -> str | None:
    mastery = _mastery_map(progress, state)
    targets: list[str] = []
    if pattern and pattern.get('knowledge') and pattern['knowledge'] != '未分类':
        targets.append(pattern['knowledge'])
    for name, _ in weak:
        if name not in targets:
            targets.append(name)
    # 1) 目标知识点明确薄弱（有掌握度且低于阈值）的先修，从最根的缺漏开始补。
    for target in targets:
        for prereq in _ancestors(target):
            value = mastery.get(prereq)
            if value is not None and value < PREREQ_READY:
                return prereq
    # 2) 选择「先修没有明确薄弱、尚未掌握」的知识点；优先继续已学得较深的路径，其次定义顺序。
    def pick(exclude_targets: bool) -> str | None:
        candidates = []
        for index, name in enumerate(_CONCEPT_ORDER):
            if mastery.get(name, 0.0) >= MASTERED:
                continue
            if exclude_targets and name in targets:
                continue
            prereqs = _CONCEPTS[name].prereqs
            if any((mastery.get(p) is not None and mastery.get(p, 0.0) < PREREQ_READY) for p in prereqs):
                continue
            relevant = 1 if name in targets else 0
            mastered_prereqs = sum(1 for p in prereqs if mastery.get(p, 0.0) >= PREREQ_READY)
            candidates.append((-relevant, -mastered_prereqs, index, name))
        candidates.sort()
        return candidates[0][3] if candidates else None

    choice = pick(True)
    if choice:
        return choice
    choice = pick(False)
    if choice:
        return choice
    # 3) 内置知识点都掌握了：回到最薄弱的知识点巩固。
    return weak[0][0] if weak else None


def _context_topic(progress: dict, today: date) -> tuple[str, str]:
    """Return (phrase, topic) of the most recent practice task, preferring yesterday."""
    tasks = [t for t in progress.get('tasks', []) if isinstance(t, dict) and t.get('topic')]
    yesterday = (today - timedelta(days=1)).isoformat()
    for task in sorted(tasks, key=lambda t: t.get('date', ''), reverse=True):
        if task.get('date') == yesterday:
            topic = str(task['topic']).strip()[:24]
            return f"昨天的「{topic}」练习中", topic
    recent = [t for t in tasks if isinstance(_parse_date(t.get('date')), date)
              and 0 <= (today - _parse_date(t['date'])).days <= 7]
    if recent:
        task = max(recent, key=lambda t: t['date'])
        topic = str(task['topic']).strip()[:24]
        return f"最近的「{topic}」练习中", topic
    return '', ''


def _insight(progress: dict, state: dict, mistakes: list[dict], today: date) -> str:
    pattern = _error_pattern(state, mistakes, today)
    mastery = _mastery_map(progress, state)
    # 越具体的强项越值得点名（前置链越深越具体），其次看掌握度高低。
    strong = sorted(((k, v) for k, v in mastery.items() if v >= 0.75),
                    key=lambda item: (-len(_ancestors(item[0])), -item[1], item[0]))
    context, context_topic = _context_topic(progress, today)
    if pattern:
        prefix = f"{context}，" if context else ''
        # 不把练习主题本身当成「强项」，优先点名同一主题下更具体的知识点。
        related = [name for name, _ in strong if name != context_topic and name != pattern['knowledge']]
        chosen = related[0] if related else (strong[0][0] if strong else '')
        strong_text = f"你对{chosen}掌握得不错" if chosen else ''
        kp = pattern['knowledge']
        error_type = pattern['errorType']
        if pattern['count'] >= 2:
            weak_text = f"但在{kp}上出现了{_cn_count(pattern['count'])}次相似错误"
        else:
            weak_text = f"但在{kp}上出现了错误"
        if error_type and error_type != '未注明错因':
            weak_text += f"（{error_type}）"
        if strong_text:
            return f"{prefix}{strong_text}，{weak_text}。"
        return f"{prefix}{weak_text[1:] if weak_text.startswith('但') else weak_text}。"
    weak = _weak_knowledge(progress, state)
    if weak:
        name, value = weak[0]
        return f"「{name}」目前掌握度 {round(value * 100)}%，今天先把它练稳。"
    if mistakes:
        latest = max(mistakes, key=lambda m: (m.get('date', ''), m['id']))
        kp = resolve_concept(latest.get('topic') or '') or '最近的内容'
        return f"最近在{kp}上出现过错误，今天安排一次变式训练把它巩固下来。"
    return '先完成一次入门诊断，我会根据结果为你安排今天的学习。'


def _daily_count(minutes_budget: int) -> int:
    """今日遗忘复习的题量：预算宽裕就多出几道，预算紧就少出几道。"""
    if minutes_budget >= 45:
        return 6
    if minutes_budget <= 20:
        return DAILY_MIN
    return DAILY_COUNT


def _common_error_type(mistakes: list[dict]) -> str:
    """错题里出现最多的错因（并列时取最近一道的）。"""
    counts: dict[str, tuple[int, str]] = {}
    for row in sorted(mistakes, key=lambda m: (m.get('date', ''), m['id'])):
        error_type = (row.get('error_type') or '').strip()
        if error_type:
            count, _latest = counts.get(error_type, (0, ''))
            counts[error_type] = (count + 1, row.get('date', ''))
    if not counts:
        return ''
    return max(counts, key=lambda name: (counts[name][0], counts[name][1]))


# 预算不够时先删优先级最低的任务（数字越大越先删）。
_PLAN_PRIORITY = {'diagnostic': 0, 'review': 1, 'forget': 2, 'variant': 3, 'recall': 4, 'learn': 5}


def _generate_plan(state: dict, progress: dict, mistakes: list[dict], today: date,
                   minutes_budget: int = DEFAULT_MINUTES) -> dict:
    """今天的任务：先按遗忘曲线复习该复习的，再学新的；超出预算时从低优先级删。"""
    yesterday = (today - timedelta(days=1)).isoformat()
    rows = _risk_rows(progress, state, mistakes, today)
    by_kp = _kp_mistakes(mistakes)
    memories = _mistake_memories(state, mistakes, today)
    pattern = _error_pattern(state, mistakes, today)
    weak = _weak_knowledge(progress, state)
    mastery = _mastery_map(progress, state)
    tasks: list[dict] = []

    # 1) 到期或两天内到期的错题，按遗忘风险从高到低。
    horizon = (today + timedelta(days=2)).isoformat()
    pool = []
    for row in mistakes:
        memory = memories[row['id']]
        if memory['due'] <= horizon:
            pool.append((fc.predict(memory, today)['risk'], memory['due'], row))
    pool.sort(key=lambda item: (-item[0], item[1], item[2]['id']))
    if pool:
        picked = [row for _risk, _due, row in pool[:3]]
        ids = [m['id'] for m in picked]
        all_yesterday = all(m.get('date') == yesterday for m in picked)
        title = f"复习{'昨天' if all_yesterday else '到期'}的{_cn_count(len(ids))}道错题"
        topics = list(dict.fromkeys((m.get('topic') or '').strip() for m in picked if (m.get('topic') or '').strip()))
        detail = '、'.join(topics)[:60] or '逐题回忆思路，再对照正确答案'
        tasks.append({'id': 'review', 'kind': 'review', 'title': title, 'minutes': 5, 'detail': detail,
                      'knowledge': resolve_concept(picked[0].get('topic') or '') or '',
                      'mistakeIds': ids, 'errorType': '', 'status': 'pending'})

    # 2) 今日遗忘复习：保留率最低、今天还没复习过的知识点。
    forget_rows = [row for row in rows if row['daysSince'] > 0][:DAILY_TARGETS]
    if forget_rows:
        names = [row['knowledge'] for row in forget_rows]
        count = _daily_count(minutes_budget)
        bits = '、'.join(f"{row['knowledge']}（保留率 {round(row['retention'] * 100)}%）" for row in forget_rows)
        tasks.append({'id': 'forget', 'kind': 'forget', 'title': '今日遗忘复习', 'minutes': 2 * count,
                      'detail': ('按遗忘曲线，今天最容易忘掉：' + bits)[:160], 'knowledge': names[0],
                      'forgetKnowledge': names, 'count': count, 'mistakeIds': [], 'errorType': '',
                      'status': 'pending'})

    # 3) 变式训练：有错题且风险最高的知识点；都没有错题时退到风险最高的知识点。
    with_mistakes = sorted((row for row in rows if row['mistakeCount'] > 0),
                           key=lambda row: (-row['risk'], -row['mistakeCount'], row['knowledge']))
    if with_mistakes:
        kp = with_mistakes[0]['knowledge']
        kp_mistakes = sorted(by_kp.get(kp, []), key=lambda m: (m.get('date', ''), m['id']), reverse=True)
        error_type = pattern['errorType'] if pattern and pattern['knowledge'] == kp else _common_error_type(kp_mistakes)
        if error_type == '未注明错因':
            error_type = ''
        detail = (f"从错题生成同类变式，重点纠正「{error_type}」" if error_type
                  else '从错题生成同类变式，把易错步骤练熟')
        tasks.append({'id': 'variant', 'kind': 'variant', 'title': f"针对{_variant_label(kp)}的变式训练",
                      'minutes': 8, 'detail': detail, 'knowledge': kp,
                      'mistakeIds': [m['id'] for m in kp_mistakes[:3]], 'errorType': error_type,
                      'status': 'pending'})
    elif rows:
        kp = rows[0]['knowledge']
        tasks.append({'id': 'variant', 'kind': 'variant', 'title': f"针对{_variant_label(kp)}的变式训练",
                      'minutes': 8, 'detail': '按遗忘曲线，这个知识点今天最容易忘，出几道同类题巩固',
                      'knowledge': kp, 'mistakeIds': [], 'errorType': '', 'status': 'pending'})

    # 4) 无提示回忆：今日遗忘复习之外、保留率最低的几个知识点。
    forget_names = {row['knowledge'] for row in forget_rows}
    recall_kps = [row['knowledge'] for row in rows if row['knowledge'] not in forget_names][:3]
    if len(recall_kps) < 2:
        for row in rows:
            if row['knowledge'] not in recall_kps:
                recall_kps.append(row['knowledge'])
            if len(recall_kps) >= 2:
                break
    if not recall_kps:
        recall_kps = ['等式性质']

    # 5) 学习新知识：先修没问题的下一个知识点。
    learn_kp = _next_learning_target(progress, state, pattern, weak)
    if learn_kp:
        concept = _CONCEPTS.get(learn_kp)
        if concept and concept.prereqs:
            prereq_bits = []
            for p in concept.prereqs:
                value = mastery.get(p)
                state_text = '未学' if value is None else f'{round(value * 100)}%'
                prereq_bits.append(f'{p}（{state_text}）')
            detail = '先修：' + '、'.join(prereq_bits) + '。' + concept.summary
        elif concept:
            detail = concept.summary
        else:
            detail = '跟着教练把这个知识点弄清楚，再做两道小练习。'
        tasks.append({'id': 'learn', 'kind': 'learn', 'title': f"学习{learn_kp}", 'minutes': 8,
                      'detail': detail[:160], 'knowledge': learn_kp, 'mistakeIds': [], 'errorType': '',
                      'status': 'pending'})

    tasks.append({'id': 'recall', 'kind': 'recall', 'title': '无提示回忆测试', 'minutes': 3,
                  'detail': '合上笔记，回忆：' + '、'.join(recall_kps[:3]),
                  'knowledge': ', '.join(recall_kps[:3]), 'recallKnowledge': recall_kps[:3],
                  'mistakeIds': [], 'errorType': '', 'status': 'pending'})

    if not mistakes and not mastery:
        tasks.insert(0, {'id': 'diagnostic', 'kind': 'diagnostic', 'title': '入门诊断：摸清起点',
                         'minutes': 10, 'detail': '用几道题测出你已经掌握和还不确定的知识点，作为计划的起点。',
                         'knowledge': '', 'mistakeIds': [], 'errorType': '', 'status': 'pending'})

    # 预算控制：超出时删掉优先级最低的任务，至少保留一项。
    while len(tasks) > 1 and sum(t['minutes'] for t in tasks) > minutes_budget:
        tasks.remove(max(tasks, key=lambda t: _PLAN_PRIORITY.get(t['kind'], 9)))
    return {'date': today.isoformat(), 'minutes': minutes_budget,
            'generatedAt': _stamp(), 'tasks': tasks}


def _reviewed_today(state: dict, item_id: str, today: date) -> bool:
    today_str = today.isoformat()
    if item_id.startswith('mistake:'):
        entry = state['reviews'].get(item_id.split(':', 1)[1])
    else:
        entry = state['knowledge'].get(item_id.split(':', 1)[1])
    return isinstance(entry, dict) and entry.get('lastReview') == today_str


def _sync_plan(root, state: dict, progress: dict, mistakes: list[dict], today: date,
               now: datetime | None, *, save: bool = True, minutes: int | None = None) -> tuple[dict, bool]:
    plan = state.get('plan')
    changed = False
    if not isinstance(plan, dict) or plan.get('date') != today.isoformat() or not isinstance(plan.get('tasks'), list):
        budget = minutes or DEFAULT_MINUTES
        plan = _generate_plan(state, progress, mistakes, today, budget)
        state['plan'] = plan
        changed = True
    elif minutes is not None and minutes != plan.get('minutes'):
        plan = _generate_plan(state, progress, mistakes, today, minutes)
        state['plan'] = plan
        changed = True
    for task in plan['tasks']:
        if task.get('status') == 'done':
            continue
        kind = task.get('kind')
        if kind == 'review':
            ids = task.get('mistakeIds') or []
            if ids and all(_reviewed_today(state, f'mistake:{mid}', today) for mid in ids):
                task['status'] = 'done'
                changed = True
        elif kind == 'variant':
            knowledge = task.get('knowledge')
            if any(s.get('date') == today.isoformat() and s.get('status') == 'done'
                   and s.get('knowledge') == knowledge for s in state['variantSessions']):
                task['status'] = 'done'
                changed = True
        elif kind == 'forget':
            if any(s.get('date') == today.isoformat() and s.get('status') == 'done'
                   for s in state['dailySessions']):
                task['status'] = 'done'
                changed = True
        elif kind == 'recall':
            names = task.get('recallKnowledge') or []
            if any(_reviewed_today(state, f'kp:{name}', today) for name in names):
                task['status'] = 'done'
                changed = True
    if changed and save:
        _save_state(root, state, now)
    return plan, changed


def _greeting(hour: int) -> str:
    if hour < 5:
        return '夜深了'
    if hour < 9:
        return '早上好'
    if hour < 12:
        return '上午好'
    if hour < 14:
        return '中午好'
    if hour < 18:
        return '下午好'
    return '晚上好'


def _home_payload(state: dict, progress: dict, mistakes: list[dict], plan: dict, today: date,
                  now: datetime | None) -> dict:
    tasks = plan['tasks']
    total = sum(int(t.get('minutes', 0)) for t in tasks)
    done = [t for t in tasks if t.get('status') == 'done']
    remaining = sum(int(t.get('minutes', 0)) for t in tasks if t.get('status') != 'done')
    greeting = _greeting(_local_now(now).hour)
    all_done = bool(tasks) and len(done) == len(tasks)
    if all_done:
        headline = f'{greeting}，今天的学习任务已经完成。'
    else:
        headline = f'{greeting}，今天预计学习 {total} 分钟。'
    mastery = _mastery_map(progress, state)
    weak = _weak_knowledge(progress, state)
    retests = _done_retests(state)
    next_retest = ''
    if retests:
        last = max(retests, key=lambda r: (str(r.get('date') or ''), str(r.get('submittedAt') or '')))
        next_retest = last.get('nextRetest') or ''
    elif mastery or mistakes:
        next_retest = today.isoformat()
    pending = _pending_retest(state)
    queue = review_queue_from(state, progress, mistakes, today)
    return {
        'date': today.isoformat(),
        'greeting': greeting,
        'headline': headline,
        'estimatedMinutes': total,
        'remainingMinutes': remaining,
        'insight': _insight(progress, state, mistakes, today),
        'tasks': tasks,
        'done': len(done),
        'total': len(tasks),
        'allDone': all_done,
        'hasData': bool(mastery or mistakes),
        'streak': progress.get('streak', 0) if isinstance(progress.get('streak'), int) else 0,
        'dueCount': _due_count(state, mistakes, today),
        'weakCount': len(weak),
        'mistakeCount': len(mistakes),
        'nextRetest': next_retest,
        'retestDue': bool(next_retest and next_retest <= today.isoformat()),
        'retestPending': pending is not None,
        'pendingRetestDate': str(pending.get('date') or '') if pending else '',
        'queuePreview': [{'id': i['id'], 'kind': i['kind'], 'title': i['title'], 'reason': i['reason'],
                          'risk': i['risk'], 'due': i['due']} for i in queue['items'][:3]],
        'updatedAt': state.get('updatedAt', ''),
    }


def review_queue_from(state: dict, progress: dict, mistakes: list[dict], today: date) -> dict:
    """Queue computation on already-loaded data (avoids re-reading the archive for /coach/home)."""
    items = [{key: item[key] for key in _QUEUE_PREVIEW_KEYS}
             for item in _queue_items(state, progress, mistakes, today)]
    return {'items': items,
            'counts': {'total': len(items), 'due': sum(1 for item in items if item['dueToday'])}}


def home_view(root, now: datetime | None = None) -> dict:
    today = _today(now)
    progress, mistakes = _read_study(root)
    state = _state_for(root, progress, mistakes, today, now)
    with _lock(root):
        plan, changed = _sync_plan(root, state, progress, mistakes, today, now, save=False)
        if changed:
            try:
                _save_state(root, state, now)
            except CoachError:
                logger.warning('Could not persist the daily plan.')
        return _home_payload(state, progress, mistakes, plan, today, now)


def refresh_plan(root, minutes: int | None = None, now: datetime | None = None) -> dict:
    today = _today(now)
    if minutes is not None:
        if type(minutes) is not int or not MIN_MINUTES <= minutes <= MAX_MINUTES:
            raise CoachError(f'学习时长需为 {MIN_MINUTES}–{MAX_MINUTES} 分钟。')
    progress, mistakes = _read_study(root)
    with _lock(root):
        state = _prepare_state(root, progress, mistakes, today)
        budget = minutes if minutes is not None else DEFAULT_MINUTES
        plan = _generate_plan(state, progress, mistakes, today, budget)
        state['plan'] = plan
        _save_state(root, state, now)
        return _home_payload(state, progress, mistakes, plan, today, now)


# --------------------------------------------------------------------------- variant engine

_FULLWIDTH = str.maketrans({
    '－': '-', '−': '-', '–': '-', '—': '-', '＋': '+', '＝': '=', '（': '(', '）': ')',
    '，': ',', '、': ',', '；': ';', '：': ':', '×': '*', '÷': '/', '·': '*', '²': '^2',
    '＞': '>', '＜': '<', '≧': '≥', '≦': '≤', '⩾': '≥', '⩽': '≤',
    '\u00a0': ' ', '　': ' ', '．': '.',
})


def _norm(text) -> str:
    value = str(text or '').translate(_FULLWIDTH).lower()
    value = re.sub(r'\s+', '', value)
    return value


def _coeff(token: str, default: int = 1) -> int:
    if token in ('', '+'):
        return default
    if token == '-':
        return -default
    try:
        return int(token)
    except ValueError:
        return default


def parse_linear(text: str) -> dict | None:
    """Recognise common one-variable linear equations embedded in a question stem."""
    t = _norm(text)
    if not t or '^2' in t or 'x^' in t:
        return None
    patterns = (
        ('both', re.compile(r'(-?\d*)x([+-]\d+)=(-?\d*)x([+-]\d+)')),
        ('paren', re.compile(r'(-?\d*)\(x([+-]\d+)\)=(-?\d+)')),
        ('shift', re.compile(r'(-?\d*)x([+-]\d+)=(-?\d+)')),
        ('simple', re.compile(r'(-?\d*)x=(-?\d+)')),
    )
    for kind, pattern in patterns:
        match = pattern.search(t)
        if not match:
            continue
        if kind == 'both':
            a, b, c, d = (_coeff(match.group(1)), int(match.group(2)),
                          _coeff(match.group(3)), int(match.group(4)))
            if a == c or a == 0 or c == 0:
                continue
            return {'kind': kind, 'a': a, 'b': b, 'c': c, 'd': d, 'x': (d - b) / (a - c)}
        if kind == 'paren':
            a, b, c = _coeff(match.group(1)), int(match.group(2)), int(match.group(3))
            if a == 0 or c % a != 0:
                continue
            return {'kind': kind, 'a': a, 'b': b, 'c': c, 'x': c // a - b}
        if kind == 'shift':
            a, b, c = _coeff(match.group(1)), int(match.group(2)), int(match.group(3))
            if a == 0 or (c - b) % a != 0:
                continue
            return {'kind': kind, 'a': a, 'b': b, 'c': c, 'x': (c - b) // a}
        a, c = _coeff(match.group(1)), int(match.group(2))
        if a == 0 or c % a != 0:
            continue
        return {'kind': kind, 'a': a, 'c': c, 'x': c // a}
    return None


def parse_quadratic(text: str) -> dict | None:
    t = _norm(text)
    if '^2' not in t:
        return None
    match = re.search(r'(-?\d*)x\^2((?:[+-]\d*)x)?([+-]\d+)?=0', t)
    if match:
        a = _coeff(match.group(1))
        middle = match.group(2) or ''
        b = _coeff(middle[:-1]) if middle else 0
        c = int(match.group(3)) if match.group(3) else 0
        if a == 0:
            return None
        return {'a': a, 'b': b, 'c': c}
    match = re.search(r'(-?\d*)x\^2=(-?\d+)', t)
    if match:
        a, c = _coeff(match.group(1)), -int(match.group(2))
        if a == 0:
            return None
        return {'a': a, 'b': 0, 'c': c}
    return None


def _lin(a: int, b: int) -> str:
    """Format ``a*x + b`` with tidy signs."""
    if a == 0:
        return str(b)
    lead = '' if a == 1 else ('-' if a == -1 else str(a))
    text = f'{lead}x'
    if b > 0:
        text += f' + {b}'
    elif b < 0:
        text += f' - {-b}'
    return text


def _paren(x: int, b: int) -> str:
    return f'(x + {b})' if b >= 0 else f'(x - {-b})'


def _quad(a: int, b: int, c: int) -> str:
    lead = 'x²' if a == 1 else ('-x²' if a == -1 else f'{a}x²')
    if b != 0:
        if b == 1:
            lead += ' + x'
        elif b == -1:
            lead += ' - x'
        elif b > 0:
            lead += f' + {b}x'
        else:
            lead += f' - {-b}x'
    if c > 0:
        lead += f' + {c}'
    elif c < 0:
        lead += f' - {-c}'
    return lead + ' = 0'


def _roots_text(r1: int, r2: int) -> str:
    return f'{r1}' if r1 == r2 else f'{r1},{r2}'


def _root_accept(r1: int, r2: int) -> list[str]:
    if r1 == r2:
        return [str(r1)]
    return [f'{r1},{r2}', f'{r2},{r1}']


def _fill_item(item_id: str, knowledge: str, stem: str, answer: str, explanation: str, focus: str,
               accept: list[str] | None = None) -> dict:
    return {'id': item_id, 'type': 'fill', 'stem': stem, 'options': [], 'answer': answer,
            'accept': accept or [answer], 'explanation': explanation, 'focus': focus,
            'knowledge': knowledge}


def _choice_item(item_id: str, knowledge: str, stem: str, options: list[str], answer: str,
                 explanation: str, focus: str) -> dict:
    return {'id': item_id, 'type': 'choice', 'stem': stem, 'options': options, 'answer': answer,
            'accept': [answer], 'explanation': explanation, 'focus': focus, 'knowledge': knowledge}


def _selfcheck_item(item_id: str, knowledge: str, stem: str, reference: str, explanation: str,
                    focus: str) -> dict:
    return {'id': item_id, 'type': 'selfcheck', 'stem': stem, 'options': [], 'answer': '',
            'accept': [], 'reference': reference, 'explanation': explanation, 'focus': focus,
            'knowledge': knowledge}


def _gen_linear(rng: random.Random, knowledge: str, count: int, start: int = 1,
                original: str = '', preferred: str = '') -> list[dict]:
    items: list[dict] = []
    kinds = ['shift', 'both', 'paren'] if not preferred else [preferred, 'shift', 'both', 'paren']
    for index in range(count):
        kind = kinds[index % len(kinds)]
        for _ in range(30):
            x = rng.randint(-5, 6)
            if x == 0:
                continue
            if kind == 'shift':
                a = rng.randint(2, 6)
                b = rng.choice([-9, -7, -5, -4, -3, 3, 4, 5, 7])
                c = a * x + b
                # 一半以上让常数项与右边异号，专门练「负数移项」。
                if index % 2 == 0 and not (b > 0 and c < 0):
                    b, c = abs(b), a * x + abs(b)
                    if c >= 0:
                        continue
                stem = f'解方程：{_lin(a, b)} = {c}'
                focus = '移项要变号' if (b > 0 and c < 0) else '移项与合并同类项'
                explanation = (f'移项（注意变号）：{a}x = {c} {"-" if b > 0 else "+"} {abs(b)}；'
                               f'合并同类项：{a}x = {c - b}；系数化为 1：x = {x}。')
                answer = str(x)
            elif kind == 'both':
                a = rng.randint(2, 6)
                c = rng.choice([n for n in range(2, 7) if n != a])
                b = rng.randint(-8, 8)
                d = a * x + b - c * x
                if d == 0:
                    continue
                stem = f'解方程：{_lin(a, b)} = {_lin(c, d)}'
                focus = '两边都有未知项时移项要变号'
                explanation = (f'移项：{a}x {"-" if c > 0 else "+"} {c}x = {d} {"-" if b > 0 else "+"} {abs(b)}；'
                               f'合并同类项：{a - c}x = {d - b}；系数化为 1：x = {x}。')
                answer = str(x)
            elif kind == 'paren':
                a = rng.randint(2, 5)
                b = rng.choice([-6, -5, -4, -3, 3, 4, 5, 6])
                c = a * (x + b)
                stem = f'解方程：{a}{_paren(x=0, b=b)} = {c}'
                focus = '去括号或两边同除，再移项'
                explanation = (f'两边同除以 {a}：{_paren(0, b)} = {c // a}；'
                               f'移项：x = {c // a} {"-" if b > 0 else "+"} {abs(b)} = {x}。')
                answer = str(x)
            else:
                a = rng.randint(2, 6)
                c = a * x
                stem = f'解方程：{a}x = {c}'
                focus = '系数化为 1'
                explanation = f'两边同除以 {a}：x = {x}。'
                answer = str(x)
            if original and _norm(stem) == original:
                continue
            items.append(_fill_item(f'q{start + index}', knowledge, stem, answer, explanation, focus))
            break
        else:
            a, b, x = 2, -3, 4
            stem = f'解方程：{_lin(a, b)} = {a * x + b}'
            items.append(_fill_item(f'q{start + index}', knowledge, stem, str(x),
                                    f'移项得 {a}x = {a * x + b} + 3，x = {x}。', '移项要变号'))
    return items


def _gen_ineq(rng: random.Random, knowledge: str, count: int, start: int = 1,
              original: str = '', preferred: str = '') -> list[dict]:
    """Generate one-variable linear inequalities; the bracket form drills 分配律 / 去括号."""
    items: list[dict] = []
    kinds = ['shift', 'paren'] if preferred == 'shift' else ['paren', 'shift']
    for index in range(count):
        kind = kinds[index % len(kinds)]
        for _ in range(40):
            sign = rng.choice(['>', '<'])
            if kind == 'paren':
                a = rng.randint(2, 5)
                b = rng.choice([-5, -4, -3, -2, 2, 3, 4, 5])
                k = rng.randint(-3, 5)
                c = a * (k + b)
                stem = f'解不等式：{a}{_paren(0, b)} {sign} {c}'
                move = f'- {abs(b)}' if b > 0 else f'+ {abs(b)}'
                explanation = (f'两边同除以正数 {a}（不等号方向不变）：{_paren(0, b)} {sign} {c // a}；'
                               f'移项：x {sign} {c // a} {move}，即 x {sign} {k}。')
                focus = '括号外因数要乘到每一项'
            else:
                a = rng.randint(2, 6)
                b = rng.choice([-8, -7, -6, -5, 4, 5, 6, 7, 8])
                k = rng.randint(-4, 5)
                c = a * k + b
                stem = f'解不等式：{_lin(a, b)} {sign} {c}'
                move = f'- {abs(b)}' if b > 0 else f'+ {abs(b)}'
                explanation = (f'移项（注意变号）：{a}x {sign} {c} {move}，即 {a}x {sign} {a * k}；'
                               f'两边同除以正数 {a}：x {sign} {k}。')
                focus = '移项要变号'
            if original and _norm(stem) == original:
                continue
            answer = f'x {sign} {k}'
            items.append(_fill_item(f'q{start + index}', knowledge, stem, answer, explanation, focus,
                                    accept=[answer, f'x{sign}{k}']))
            break
    return items


def _gen_distribute(rng: random.Random, knowledge: str, count: int, start: int = 1,
                    original: str = '') -> list[dict]:
    """Generate expansion / simplification drills for 分配律 and 去括号."""
    items: list[dict] = []
    for index in range(count):
        for _ in range(40):
            a = rng.randint(2, 6)
            b = rng.choice([-6, -5, -4, -3, 3, 4, 5, 6])
            if index % 2 == 0:
                stem = f'展开并化简：{a}{_paren(0, b)} = ____'
                answer = _lin(a, a * b)
                explanation = (f'括号外的 {a} 要乘到括号里的每一项：{a}·x {"+" if b > 0 else "-"} {a}·{abs(b)}'
                               f' = {answer}。')
                focus = '括号外因数要乘到每一项'
            else:
                d = rng.choice([-5, -4, -3, 3, 4, 5])
                tail = f'+ {d}' if d > 0 else f'- {abs(d)}'
                stem = f'化简：{a}{_paren(0, b)} {tail} = ____'
                answer = _lin(a, a * b + d)
                explanation = (f'先去括号：{a}{_paren(0, b)} = {_lin(a, a * b)}；'
                               f'再合并常数项：{_lin(a, a * b)} {tail} = {answer}。')
                focus = '去括号后再合并同类项'
            if original and _norm(stem) == original:
                continue
            items.append(_fill_item(f'q{start + index}', knowledge, stem, answer, explanation, focus))
            break
    return items


def _gen_delta(rng: random.Random, knowledge: str, count: int, start: int = 1,
               original: str = '') -> list[dict]:
    items = []
    for index in range(count):
        for _ in range(30):
            a = rng.randint(1, 3)
            b = rng.randint(-6, 6)
            c = rng.randint(-6, 6)
            if b == 0 and c == 0:
                continue
            delta = b * b - 4 * a * c
            stem = f'方程 {_quad(a, b, c)} 的判别式 Δ = ____（填数字）'
            if original and _norm(stem) == original:
                continue
            if delta > 0:
                roots = '有两个不相等的实数根'
            elif delta == 0:
                roots = '有两个相等的实数根'
            else:
                roots = '没有实数根'
            explanation = (f'Δ = b² − 4ac = ({b})² − 4×{a}×({c}) = {delta}，'
                           f'因为 Δ {" > " if delta > 0 else (" = " if delta == 0 else " < ")}0，方程{roots}。')
            items.append(_fill_item(f'q{start + index}', knowledge, stem, str(delta), explanation,
                                    '先定 a、b、c 的符号，再算 b²−4ac'))
            break
        else:
            delta = 1 - 4 * 1 * (-2)
            items.append(_fill_item(f'q{start + index}', knowledge, '方程 x² + x - 2 = 0 的判别式 Δ = ____（填数字）',
                                    str(delta), f'Δ = 1² − 4×1×(−2) = {delta}。', '判别式'))
    return items


def _gen_complete(rng: random.Random, knowledge: str, count: int, start: int = 1,
                  original: str = '') -> list[dict]:
    items = []
    for index in range(count):
        for _ in range(30):
            m = rng.randint(-5, 5)
            n = rng.randint(-3, 12)
            if m == 0 or n == 0:
                continue
            b = 2 * m
            c = m * m - n
            stem = f'用配方法解方程 {_quad(1, b, c)}，配方后得到 (x + m)² = n，则 n = ____（填数字）'
            if original and _norm(stem) == original:
                continue
            explanation = (f'移项：x² {"+" if b > 0 else "-"} {abs(b)}x = {n - m * m}；'
                           f'两边加上一次项系数一半的平方 {abs(m)}² = {m * m}，'
                           f'得 {_paren(0, m)}² = {n}，所以 n = {n}。')
            items.append(_fill_item(f'q{start + index}', knowledge, stem, str(n), explanation,
                                    '配方：两边加上一次项系数一半的平方'))
            break
        else:
            items.append(_fill_item(f'q{start + index}', knowledge,
                                    '用配方法解方程 x² + 6x + 5 = 0，配方后得到 (x + 3)² = n，则 n = ____（填数字）',
                                    '4', 'x² + 6x = −5，两边加 9 得 (x + 3)² = 4。', '配方'))
    return items


def _gen_factor(rng: random.Random, knowledge: str, count: int, start: int = 1,
                original: str = '') -> list[dict]:
    items = []
    for index in range(count):
        for _ in range(30):
            r1 = rng.randint(-6, 6)
            r2 = rng.randint(-6, 6)
            if r1 == r2:
                continue
            b = -(r1 + r2)
            c = r1 * r2
            stem = f'解方程 {_quad(1, b, c)}（多个解用逗号隔开，如 1,2）'
            if original and _norm(stem) == original:
                continue
            answer = _roots_text(r1, r2)
            f1 = _paren(0, -r1)
            f2 = _paren(0, -r2)
            explanation = f'因式分解：{f1}{f2} = 0，所以 x = {r1} 或 x = {r2}。'
            items.append(_fill_item(f'q{start + index}', knowledge, stem, answer, explanation,
                                    '十字相乘：找两数之积为 c、之和为 b', _root_accept(r1, r2)))
            break
        else:
            items.append(_fill_item(f'q{start + index}', knowledge, '解方程 x² - 5x + 6 = 0（多个解用逗号隔开，如 1,2）',
                                    '2,3', '(x - 2)(x - 3) = 0，x = 2 或 x = 3。', '因式分解', ['2,3', '3,2']))
    return items


def _gen_formula(rng: random.Random, knowledge: str, count: int, start: int = 1,
                 original: str = '') -> list[dict]:
    items = []
    for index in range(count):
        for _ in range(30):
            a = rng.randint(1, 3)
            r1 = rng.randint(-5, 5)
            r2 = rng.randint(-5, 5)
            if r1 == r2:
                continue
            b = -a * (r1 + r2)
            c = a * r1 * r2
            delta = b * b - 4 * a * c
            root = math.isqrt(delta)
            if root * root != delta:
                continue
            stem = f'用公式法解方程 {_quad(a, b, c)}（多个解用逗号隔开，如 1,2）'
            if original and _norm(stem) == original:
                continue
            answer = _roots_text(r1, r2)
            explanation = (f'a = {a}，b = {b}，c = {c}；Δ = b² − 4ac = {delta}；'
                           f'x = (−b ± √Δ) / (2a) = ({-b} ± {root}) / {2 * a}，所以 x = {r1} 或 x = {r2}。')
            items.append(_fill_item(f'q{start + index}', knowledge, stem, answer, explanation,
                                    '先算 Δ，再代入求根公式', _root_accept(r1, r2)))
            break
        else:
            items.append(_fill_item(f'q{start + index}', knowledge,
                                    '用公式法解方程 x² - 3x + 2 = 0（多个解用逗号隔开，如 1,2）',
                                    '1,2', 'Δ = 9 − 8 = 1，x = (3 ± 1) / 2，x = 1 或 x = 2。',
                                    '求根公式', ['1,2', '2,1']))
    return items


def _gen_bank(rng: random.Random, knowledge: str, count: int, start: int = 1,
              original: str = '') -> list[dict]:
    bank = CONCEPT_BANK.get(knowledge) or []
    items: list[dict] = []
    if not bank:
        return items
    offset = rng.randrange(len(bank))
    for index in range(min(count, len(bank))):
        raw = bank[(offset + index) % len(bank)]
        if raw['type'] == 'choice':
            items.append(_choice_item(f'q{start + index}', knowledge, raw['stem'], list(raw['options']),
                                      raw['answer'], raw['explanation'], f'{knowledge}概念辨析'))
        else:
            items.append(_fill_item(f'q{start + index}', knowledge, raw['stem'], raw['answer'],
                                    raw['explanation'], f'{knowledge}概念辨析'))
    return items


_GENERATORS = {
    'linear': _gen_linear, 'delta': _gen_delta, 'complete': _gen_complete,
    'factor': _gen_factor, 'formula': _gen_formula, 'bank': _gen_bank,
}


def _generator_for(knowledge: str, question: str = '') -> tuple[str, str]:
    """Pick the question generator and focus label for a knowledge point / mistake stem."""
    concept = _CONCEPTS.get(knowledge)
    parsed_quad = parse_quadratic(question) if question else None
    parsed_lin = parse_linear(question) if question else None
    text = f'{knowledge} {question}'
    if parsed_quad is not None:
        if any(word in text for word in ('判别式', 'Δ', '根的情况')):
            return 'delta', 'delta'
        if any(word in text for word in ('配方',)):
            return 'complete', 'complete'
        if any(word in text for word in ('因式分解', '十字')):
            return 'factor', 'factor'
        return 'formula', 'formula'
    # 不等式错题：保留不等号方向，按括号/移项两种形态出同类题。
    if question and re.search(r'[<>≤≥]', _norm(question)) and any(
            word in text for word in ('不等式', '分配律', '去括号', '移项', '解集')):
        return 'ineq', 'paren' if '(' in question else 'shift'
    if parsed_lin is not None:
        return 'linear', parsed_lin['kind']
    if concept is not None and concept.generator:
        return concept.generator, concept.generator
    if any(word in knowledge for word in ('配方',)):
        return 'complete', 'complete'
    if any(word in knowledge for word in ('判别式',)):
        return 'delta', 'delta'
    if any(word in knowledge for word in ('公式法', '求根')):
        return 'formula', 'formula'
    if any(word in knowledge for word in ('因式分解', '十字')):
        return 'factor', 'factor'
    if any(word in knowledge for word in ('分配律', '去括号')):
        return 'distribute', 'distribute'
    if any(word in knowledge for word in ('移项', '一元一次', '方程')):
        return 'linear', 'linear'
    return '', ''


def _generate_questions(knowledge: str, count: int, rng: random.Random, question: str = '',
                        start: int = 1, mistake: dict | None = None) -> list[dict]:
    """Generate ``count`` questions for one knowledge point, falling back to self-check."""
    generator, hint = _generator_for(knowledge, question)
    original = _norm(question) if question else ''
    items: list[dict] = []
    if generator == 'linear':
        preferred = hint if hint in ('shift', 'both', 'paren', 'simple') else ''
        items = _gen_linear(rng, knowledge, count, start, original, preferred)
    elif generator == 'ineq':
        items = _gen_ineq(rng, knowledge, count, start, original, hint)
    elif generator == 'distribute':
        items = _gen_distribute(rng, knowledge, count, start, original)
    elif generator == 'delta':
        items = _gen_delta(rng, knowledge, count, start, original)
    elif generator == 'complete':
        items = _gen_complete(rng, knowledge, count, start, original)
    elif generator == 'factor':
        items = _gen_factor(rng, knowledge, count, start, original)
    elif generator == 'formula':
        items = _gen_formula(rng, knowledge, count, start, original)
    elif generator == 'bank':
        items = _gen_bank(rng, knowledge, count, start, original)
    if items:
        return items[:count]
    # 没有数值 / 题库生成器时，用原错题做「同类题自评」，或给出概念自述题。
    if mistake and (mistake.get('question') or '').strip():
        stem_question = (mistake['question'] or '').strip()[:500]
        reference = (mistake.get('correct_answer') or '').strip()[:500]
        explanation = (mistake.get('analysis') or '').strip()[:1200]
        if not reference and not explanation:
            reference = '对照题目要求，独立写出完整步骤，再与课堂笔记或老师讲解核对。'
        if not explanation:
            explanation = reference
        return [_selfcheck_item(f'q{start}', knowledge,
                                f'请独立完成下面这道同类题，再对照参考答案自评。\n\n{stem_question}',
                                reference, explanation, '独立重做，对照参考答案检查关键步骤')]
    concept = _CONCEPTS.get(knowledge)
    if concept:
        points = list(concept.key_points) or [concept.summary]
        items: list[dict] = []
        for offset in range(max(1, min(count, 20))):
            point = points[offset % len(points)]
            if offset == 0:
                stem = f'不看提示，写出「{knowledge}」的核心概念、一个例子和一个易错点，再对照参考答案自评。'
                reference = '；'.join(points)
            elif offset < len(points):
                stem = f'不看提示，复述「{knowledge}」的要点：{point}。再对照参考答案自评。'
                reference = point
            else:
                stem = f'结合「{knowledge}」的要点「{point}」，举一个例子并说明它怎么用，再对照参考答案自评。'
                reference = f'{point}（参考：{concept.summary}）'
            items.append(_selfcheck_item(f'q{start + offset}', knowledge, stem, reference,
                                         concept.summary, '无提示回忆核心要点'))
        return items
    reference = '能用自己的话准确说出定义，举出一个正确例子，并说明一个常见易错点。'
    explanation = '对照课堂笔记或教材，检查定义、例子和易错点是否都说到。'
    return [_selfcheck_item(f'q{start}', knowledge,
                            f'不看提示，写出「{knowledge}」的核心概念、一个例子和一个易错点，再对照参考答案自评。',
                            reference, explanation, '无提示回忆核心要点')]


_RELATION = re.compile(r'>=|<=|!=|>|<')
_SIMPLE_VAR = re.compile(r'^[a-zδ]$')


def _normalize_answer(text: str) -> str:
    """Normalise an answer while keeping relational signs and malformed chains intact.

    ``x >= 3`` keeps its inequality sign instead of being read as ``x = 3``; only a single
    ``variable = value`` (or ``value = variable``) assignment drops the variable name, and
    ``x=4=3`` is kept verbatim so it never collapses to ``3``.
    """
    value = _norm(text).rstrip('。.;')
    value = (value.replace('≥', '>=').replace('≤', '<=')
             .replace('≠', '!=').replace('或', ',').replace(';', ',')
             .replace('和', ','))
    parts = []
    for raw in value.split(','):
        token = raw.strip().rstrip('。.;')
        if not token:
            continue
        if not _RELATION.search(token) and token.count('=') == 1:
            left, right = (piece.strip() for piece in token.split('='))
            if _SIMPLE_VAR.fullmatch(left):
                token = right
            elif _SIMPLE_VAR.fullmatch(right):
                token = left
        if token:
            parts.append(token)
    return ','.join(parts)


def _fill_grade(item: dict, answer: str) -> dict:
    """Grade a fill-in answer deterministically (numbers, expressions, equations, intervals, text)."""
    accept = [value for value in (item.get('accept') or []) if isinstance(value, str) and value.strip()]
    return math_equiv.grade(str(answer or ''), str(item.get('answer', '') or ''), accept)


def _fill_matches(item: dict, answer: str) -> bool:
    return _fill_grade(item, answer)['correct']


def _grade_item(item: dict, answer: str, self_rating: str = '') -> dict:
    answer = str(answer or '').strip()[:MAX_ANSWER]
    kind = item.get('type')
    method = ''
    if kind == 'selfcheck':
        rating = str(self_rating or '').strip().lower()
        score = SELF_RATINGS.get(rating, 0.0)
        verdict = 'correct' if score >= 1 else ('partial' if score > 0 else 'wrong')
        correct = score >= 1
        method = 'self-rating'
    elif kind == 'choice':
        score = 1.0 if _normalize_answer(answer).upper() == str(item.get('answer', '')).upper() else 0.0
        verdict = 'correct' if score else 'wrong'
        correct = bool(score)
        method = 'choice'
    else:
        graded = _fill_grade(item, answer)
        score = 1.0 if graded['correct'] else 0.0
        verdict = 'correct' if score else 'wrong'
        correct = bool(score)
        method = graded['method']
    return {
        'id': item['id'], 'type': kind, 'knowledge': item.get('knowledge', ''),
        'stem': item.get('stem', ''), 'options': item.get('options', []),
        'yourAnswer': answer, 'answer': item.get('answer', '') or item.get('reference', ''),
        'reference': item.get('reference', '') or item.get('answer', ''),
        'explanation': item.get('explanation', ''), 'focus': item.get('focus', ''),
        'correct': correct, 'verdict': verdict, 'score': score, 'method': method,
    }


def _public_item(item: dict) -> dict:
    public = {'id': item['id'], 'type': item['type'], 'stem': item['stem'],
              'options': item.get('options', []), 'focus': item.get('focus', ''),
              'knowledge': item.get('knowledge', '')}
    if item.get('type') == 'selfcheck':
        # 自评题需要学生先对照参考答案再自评，所以公开题目时返回 reference；
        # answer / explanation 仍然只在提交后的判分结果里出现。
        public['reference'] = str(item.get('reference', '') or '')
    if item.get('source'):
        public['source'] = str(item.get('source') or '')
    if item.get('templateId'):
        public['templateId'] = str(item.get('templateId') or '')
    return public


def _prune(state: dict):
    for key, limit in (('variantSessions', MAX_SESSIONS), ('retests', MAX_RETESTS),
                       ('dailySessions', MAX_DAILY)):
        rows = state.get(key)
        if isinstance(rows, list) and len(rows) > limit:
            rows.sort(key=lambda r: str(r.get('createdAt') or r.get('date') or ''))
            del rows[:-limit]


_COMPACT_LIMITS = {
    1: (20, 10, 30),
    2: (10, 5, 10),
    3: (4, 3, 4),
    4: (1, 1, 1),
}
_COMPACT_RESULT_KEYS = ('id', 'type', 'knowledge', 'verdict', 'score', 'correct')


def _trim_rows_in_place(rows, limit: int, keep_open: bool = False):
    if not isinstance(rows, list) or len(rows) <= limit:
        return
    protected = {id(row) for row in rows if keep_open and _retest_open(row)}
    others = [row for row in rows if id(row) not in protected]
    kept = {id(row) for row in (others[-limit:] if limit > 0 else [])} | protected
    rows[:] = [row for row in rows if id(row) in kept]


def _trim_history_in_place(state: dict, limit: int):
    history = state.get('masteryHistory')
    if not isinstance(history, dict):
        return
    for points in history.values():
        if isinstance(points, list) and len(points) > limit:
            del points[:-limit]


def _strip_row_detail(row: dict):
    row.pop('items', None)
    results = row.get('results')
    if isinstance(results, list):
        row['results'] = [
            {key: item.get(key) for key in _COMPACT_RESULT_KEYS if key in item}
            if isinstance(item, dict) else item
            for item in results
        ]


def _compact_state(state: dict, level: int):
    """Shrink an oversized state while keeping the newest records and any open retest draft."""
    sessions_limit, retests_limit, history_limit = _COMPACT_LIMITS.get(level, _COMPACT_LIMITS[4])
    _trim_rows_in_place(state.get('variantSessions'), sessions_limit)
    _trim_rows_in_place(state.get('retests'), retests_limit, keep_open=True)
    _trim_rows_in_place(state.get('dailySessions'), sessions_limit, keep_open=True)
    _trim_history_in_place(state, history_limit)
    if level < 3:
        return
    keep = 2 if level == 3 else 1
    for key in ('variantSessions', 'retests', 'dailySessions'):
        rows = state.get(key)
        if not isinstance(rows, list):
            continue
        done = [row for row in rows if isinstance(row, dict) and row.get('status') == 'done']
        for row in done[:-keep] if keep else done:
            _strip_row_detail(row)


def _variant_context(root, mistake_id: str, knowledge: str, topic: str, error_type: str):
    """Resolve the mistake / knowledge point / labels shared by template and AI variant sessions."""
    progress, mistakes = _read_study(root)
    mistake = None
    if mistake_id:
        mistake = next((m for m in mistakes if m['id'] == str(mistake_id).strip()), None)
        if mistake is None:
            raise CoachError('未找到这道错题，可能已删除。', 404)
        knowledge = resolve_concept(mistake.get('topic') or '') or '未分类'
        topic = (mistake.get('topic') or '').strip()
        error_type = (mistake.get('error_type') or '').strip()
    else:
        raw_knowledge = str(knowledge or topic or '').strip()[:MAX_KNOWLEDGE]
        if not raw_knowledge:
            raise CoachError('请选择一道错题或知识点再开始变式训练。')
        knowledge = resolve_concept(raw_knowledge) or raw_knowledge
        topic = str(topic or raw_knowledge).strip()[:80]
    return progress, mistakes, mistake, knowledge, topic, error_type


def _save_variant_session(root, progress: dict, mistakes: list[dict], *, mistake: dict | None,
                          knowledge: str, topic: str, error_type: str, items: list[dict], source: str,
                          note: str, today: date, now: datetime | None) -> dict:
    session = {
        'id': 'vs_' + secrets.token_hex(5), 'date': today.isoformat(), 'createdAt': _stamp(now),
        'mistakeId': mistake['id'] if mistake else '', 'topic': topic[:80],
        'knowledge': knowledge, 'errorType': error_type[:40], 'items': items, 'source': source,
        'status': 'open', 'results': [], 'score': 0, 'correct': 0, 'total': len(items),
    }
    with _lock(root):
        state = _prepare_state(root, progress, mistakes, today)
        state['variantSessions'].append(session)
        _prune(state)
        _save_state(root, state, now)
    return {'sessionId': session['id'], 'topic': session['topic'], 'knowledge': knowledge,
            'errorType': session['errorType'], 'mistakeId': session['mistakeId'],
            'items': [_public_item(item) for item in items],
            'minutes': max(3, 2 * len(items) + 4), 'source': source, 'note': note}


def variants_generate(root, *, mistake_id: str = '', knowledge: str = '', topic: str = '',
                      error_type: str = '', count: int = VARIANT_COUNT,
                      now: datetime | None = None) -> dict:
    if type(count) is not int or not 1 <= count <= VARIANT_MAX:
        raise CoachError(f'变式题数量需为 1–{VARIANT_MAX} 道。')
    today = _today(now)
    progress, mistakes, mistake, knowledge, topic, error_type = _variant_context(
        root, mistake_id, knowledge, topic, error_type)
    rng = random.Random()
    question = (mistake or {}).get('question', '')
    items = _generate_questions(knowledge, count, rng, question=question, mistake=mistake)
    generator = _generator_for(knowledge, question)[0]
    for item in items:
        item.setdefault('source', 'template')
        item.setdefault('templateId', generator)
    return _save_variant_session(root, progress, mistakes, mistake=mistake, knowledge=knowledge, topic=topic,
                                 error_type=error_type, items=items, source='template',
                                 note='先独立作答，提交后查看逐题解析与掌握度变化。',
                                 today=today, now=now)


def variants_import(root, *, mistake_id: str = '', knowledge: str = '', topic: str = '',
                    error_type: str = '', candidates=None, count: int = VARIANT_COUNT,
                    now: datetime | None = None) -> dict:
    """Import AI-generated candidates through the deterministic verification gate.

    Every candidate is re-solved with :mod:`backend.math_tools`; rejected items never reach
    the student. Shortfalls are filled with local template questions so the session always
    has ``count`` questions (or the single self-check fallback).
    """
    if type(count) is not int or not 1 <= count <= VARIANT_MAX:
        raise CoachError(f'变式题数量需为 1–{VARIANT_MAX} 道。')
    today = _today(now)
    progress, mistakes, mistake, knowledge, topic, error_type = _variant_context(
        root, mistake_id, knowledge, topic, error_type)
    question = (mistake or {}).get('question', '')
    verified, rejected = variant_ai.verify_candidates(candidates or [], knowledge, count,
                                                      source_question=question)
    items: list[dict] = []
    for index, item in enumerate(verified, start=1):
        item['id'] = f'q{index}'
        item.setdefault('knowledge', knowledge)
        items.append(item)
    if len(items) < count:
        rng = random.Random()
        generated = _generate_questions(knowledge, count - len(items), rng, question=question,
                                        start=len(items) + 1, mistake=mistake)
        generator = _generator_for(knowledge, question)[0]
        for item in generated:
            item.setdefault('source', 'template')
            item.setdefault('templateId', generator)
        items.extend(generated)
    items = items[:count]
    ai_count = sum(1 for item in items if item.get('source') == 'ai-verified')
    if ai_count == 0:
        source = 'template'
        note = '模型候选题未通过数学验证，已改用本地模板生成。先独立作答，提交后查看逐题解析与掌握度变化。'
    elif ai_count < len(items):
        source = 'hybrid'
        note = (f'AI 生成并通过数学验证 {ai_count} 题，本地模板补充 {len(items) - ai_count} 题。'
                '先独立作答，提交后查看逐题解析与掌握度变化。')
    else:
        source = 'ai'
        note = 'AI 生成并通过数学验证。先独立作答，提交后查看逐题解析与掌握度变化。'
    if rejected:
        logger.info('Variant AI gate rejected %d candidate(s): %s', len(rejected), ','.join(rejected[:8]))
    return _save_variant_session(root, progress, mistakes, mistake=mistake, knowledge=knowledge, topic=topic,
                                 error_type=error_type, items=items, source=source, note=note,
                                 today=today, now=now)


def variant_brief(root, *, mistake_id: str = '', knowledge: str = '', topic: str = '',
                  error_type: str = '', count: int = VARIANT_COUNT) -> dict:
    """Validate the request and build the prompt payload for AI variant generation."""
    if type(count) is not int or not 1 <= count <= VARIANT_MAX:
        raise CoachError(f'变式题数量需为 1–{VARIANT_MAX} 道。')
    _progress, _mistakes, mistake, knowledge, topic, error_type = _variant_context(
        root, mistake_id, knowledge, topic, error_type)
    concept = _CONCEPTS.get(knowledge)
    return {
        'mistakeId': (mistake or {}).get('id', ''), 'knowledge': knowledge, 'topic': topic,
        'errorType': error_type, 'count': count,
        'subject': concept.subject if concept else '',
        # AI 变式的验证闸门只覆盖数学数值 / 符号题型；其他学科直接走概念自述型模板题。
        'aiSupported': concept is None or concept.subject == '数学',
        'question': ((mistake or {}).get('question') or '')[:400],
        'correctAnswer': ((mistake or {}).get('correct_answer') or '')[:200],
        'concept': {'summary': concept.summary, 'keyPoints': list(concept.key_points)} if concept else {},
    }


def diagnosis_variant_brief(question: dict, count: int = VARIANT_COUNT) -> dict:
    """Build the AI-variant prompt payload straight from a diagnosed practice question.

    Used when a variant request depends on the current diagnosis: the material scope is the
    question the student just answered (stem, knowledge point, reference answer), never a
    legacy mistake entry. ``errorType`` stays empty because it only exists after grading and is
    not part of the disclosed preview; the prompt then only contains the previewed fields.
    """
    if type(count) is not int or not 1 <= count <= VARIANT_MAX:
        raise CoachError(f'变式题数量需为 1–{VARIANT_MAX} 道。')
    if not isinstance(question, dict):
        raise CoachError('未找到本次诊断的题目，请重新选择。')
    raw = str(question.get('knowledge') or '').strip()[:MAX_KNOWLEDGE]
    knowledge = resolve_concept(raw) or raw or '未分类'
    topic = (raw or knowledge).strip()[:80]
    concept = _CONCEPTS.get(knowledge)
    return {
        'mistakeId': '', 'knowledge': knowledge, 'topic': topic, 'errorType': '', 'count': count,
        'origin': 'diagnosis',
        'subject': concept.subject if concept else '',
        # AI 变式的验证闸门只覆盖数学数值 / 符号题型；其他学科直接走概念自述型模板题。
        'aiSupported': concept is None or concept.subject == '数学',
        'question': str(question.get('stem') or '')[:400],
        'correctAnswer': str(question.get('answer') or '')[:200],
        'concept': {'summary': concept.summary, 'keyPoints': list(concept.key_points)} if concept else {},
    }


def variants_submit(root, session_id: str, answers: list, now: datetime | None = None, round2_store=None) -> dict:
    if not isinstance(session_id, str) or not session_id.strip():
        raise CoachError('请先生成变式训练题。')
    if not isinstance(answers, list) or len(answers) > 20:
        raise CoachError('作答数据无效，请重新提交。')
    today = _today(now)
    progress, mistakes = _read_study(root)
    with _lock(root):
        state = _prepare_state(root, progress, mistakes, today)
        session = next((s for s in state['variantSessions'] if s.get('id') == session_id.strip()), None)
        if session is None:
            raise CoachError('未找到这次变式训练，请重新生成。', 404)
        if session.get('status') == 'done':
            raise CoachError('这次变式训练已经提交过了。', 409)
        by_id: dict[str, dict] = {}
        for raw in answers:
            if not isinstance(raw, dict):
                continue
            item_id = str(raw.get('id') or '').strip()
            if not item_id:
                continue
            by_id[item_id] = {'answer': str(raw.get('answer') or '')[:MAX_ANSWER],
                              'selfRating': str(raw.get('selfRating') or '').strip().lower()}
        results = []
        evidence: list[mm.Evidence] = []
        for item in session.get('items', []):
            given = by_id.get(item['id'], {'answer': '', 'selfRating': ''})
            result = _grade_item(item, given['answer'], given['selfRating'])
            results.append(result)
            evidence.append(_evidence_for(item, result, given['answer'], given['selfRating']))
        total = len(results)
        score_points = sum(r['score'] for r in results)
        correct = sum(1 for r in results if r['correct'])
        percent = round(score_points / total * 100) if total else 0
        knowledge = session.get('knowledge') or '未分类'
        observation = round(score_points / total, 2) if total else 0.0
        _observe_knowledge(state, knowledge, observation, today, _current_mastery(progress, state, knowledge))
        # 第 8 阶段：变式逐题证据 + 掌握度观测在旧写入前 pending 登记，保存成功后才生效。
        ev = _evidence_module()
        ev_docs: list[dict] = []
        ev_ops: list[dict] = []
        staged = False
        if ev is not None and round2_store is not None:
            try:
                ev_docs, ev_ops = ev.variant_docs(
                    session, results, subject=_evidence_subject(session.get('knowledge') or knowledge),
                    mastery_before=_current_mastery(progress, state, knowledge), observation=observation,
                    day=today.isoformat(), model_evidence=evidence)
                if ev_docs:
                    ev.stage_evidence(round2_store, ev_docs, ev_ops)
                    staged = True
            except Exception:
                logger.warning('Variant evidence could not be staged; it will replay on reconcile.')
                ev_docs, ev_ops, staged = [], [], False
        report = _apply_mastery(root, state, progress, {knowledge: (evidence, '变式训练')}, today, now)
        session.update(status='done', results=results, score=percent, correct=correct, total=total,
                       submittedAt=_stamp(now))
        if session.get('mistakeId'):
            row = next((m for m in mistakes if m['id'] == session['mistakeId']), None)
            if row is not None:
                previous = _mistake_memory(state, row, today)
                rating = 'good' if percent >= 80 else ('hard' if percent >= 50 else 'again')
                updated = fc.review(previous, RATING_SCORE[rating], today)
                updated['mistakeId'] = row['id']
                updated['knowledge'] = knowledge
                state['reviews'][row['id']] = updated
                old_stage = row.get('stage', 1) if isinstance(row.get('stage'), int) else 1
                stage = min(8, old_stage + 1) if rating in ('good', 'easy') else (1 if rating == 'again' else old_stage)
                try:
                    study.apply_study_ops(root, [{'op': 'review', 'id': row['id'], 'stage': stage,
                                                  'next_review': updated['due']}])
                    row['stage'], row['next_review'] = stage, updated['due']
                except (study.StudyError, OSError) as exc:
                    logger.warning('Could not update the mistake review schedule: %s', type(exc).__name__)
        plan, _ = _sync_plan(root, state, progress, mistakes, today, now, save=False)
        _save_state(root, state, now)
        if staged and ev is not None and ev_docs:
            try:
                ev.activate_evidence(round2_store, {doc['id']: {} for doc in ev_docs},
                                     [str(op.get('id')) for op in ev_ops])
            except Exception:
                logger.warning('Variant evidence activation could not finish; it will replay later.')
        if percent >= 80:
            summary = f'变式训练完成：{correct}/{total} 题正确（{percent}%），「{knowledge}」掌握度 {round((report.get(knowledge) or {}).get("after", observation) * 100)}%。'
        elif percent >= 50:
            summary = f'变式训练完成：{correct}/{total} 题正确（{percent}%），「{knowledge}」还需要再练一组。'
        else:
            summary = f'变式训练完成：{correct}/{total} 题正确（{percent}%），先回到概念和例题，把「{knowledge}」弄懂再练。'
        return {
            'sessionId': session['id'], 'knowledge': knowledge, 'topic': session.get('topic', ''),
            'score': percent, 'correct': correct, 'total': total,
            'results': results, 'mastery': report.get(knowledge), 'summary': summary,
            'home': _home_payload(state, progress, mistakes, plan, today, now),
        }


# --------------------------------------------------------------------------- knowledge graph & history

def graph_view(root, focus: str = '', subject: str = '', now: datetime | None = None) -> dict:
    if subject is None:
        subject = ''
    if not isinstance(subject, str):
        raise CoachError('学科名称无效。')
    subject = subject.strip()[:30]
    if subject and subject not in GRAPH.subjects:
        raise CoachError('未知学科，请重新选择。')
    today = _today(now)
    progress, mistakes = _read_study(root)
    state = _state_for(root, progress, mistakes, today, now)
    mastery = _mastery_map(progress, state)
    by_kp = _kp_mistakes(mistakes)
    dynamic = [name for name in _all_knowledge(progress, state, mistakes) if name not in _CONCEPTS]
    all_names = list(_CONCEPT_ORDER) + dynamic
    all_nodes = []
    for name in all_names:
        concept = _CONCEPTS.get(name)
        value = mastery.get(name)
        hist = _history(state, name)
        kp_mistakes = by_kp.get(name, [])
        confidence = _confidence(state, name, today, value)
        info = _risk_for(value, kp_mistakes, _kp_memory(state, name, today, value), today,
                         confidence['uncertainty'])
        has_data = value is not None or bool(hist) or bool(kp_mistakes)
        all_nodes.append({
            'id': name, 'name': name, 'subject': concept.subject if concept else _SUBJECT_FALLBACK,
            'mastery': value, 'status': _status_of(value), 'statusLabel': STATUS_LABELS[_status_of(value)],
            'risk': info['risk'], 'riskLevel': info['level'],
            'prerequisites': list(concept.prereqs) if concept else [],
            'dependents': _dependents(name),
            'summary': concept.summary if concept else '',
            'keyPoints': list(concept.key_points) if concept else [],
            'stage': concept.stage if concept else '',
            'strand': concept.strand if concept else '',
            'aliases': list(concept.aliases) if concept else [],
            'related': list(concept.related) if concept else [],
            'mistakeCount': len(kp_mistakes), 'hasData': has_data,
            'lastStudied': hist[-1]['date'] if hist else '',
        })
    subjects = []
    for meta in _SUBJECT_META:
        own = [node for node in all_nodes if node['subject'] == meta['name']]
        subjects.append({**meta, 'learned': sum(1 for node in own if node['hasData']),
                         'mistakes': sum(node['mistakeCount'] for node in own)})
    nodes = [node for node in all_nodes if not subject or node['subject'] == subject]
    names = [node['id'] for node in nodes]
    edges = [{'from': prereq, 'to': node['id'], 'type': 'prerequisite'}
             for node in nodes for prereq in node['prerequisites'] if prereq in names]
    known = set(names)
    for edge in _GRAPH_EDGES:
        if edge['type'] == 'related' and edge['from'] in known and edge['to'] in known:
            edges.append({'from': edge['from'], 'to': edge['to'], 'type': 'related'})
    result = {'nodes': nodes, 'edges': edges, 'focus': '', 'trace': [], 'advice': '',
              'subject': subject, 'subjects': subjects, 'meta': graph_meta()}
    if focus and str(focus).strip():
        target = resolve_concept(str(focus).strip())
        if target not in names:
            result['focus'] = target
            return result
        chain = _ancestors(target) + [target]
        trace = []
        for name in chain:
            node = next(n for n in nodes if n['id'] == name)
            is_target = name == target
            ready = node['mastery'] is not None and node['mastery'] >= PREREQ_READY
            trace.append({
                'id': name, 'name': name, 'mastery': node['mastery'], 'status': node['status'],
                'statusLabel': node['statusLabel'], 'risk': node['risk'],
                'relation': 'target' if is_target else 'prerequisite',
                'ready': ready,
                'masteryLabel': '未学' if node['mastery'] is None else f"{round(node['mastery'] * 100)}%",
            })
        missing = [t['name'] for t in trace if t['relation'] == 'prerequisite' and not t['ready']]
        if missing:
            advice = '先补齐前置：' + '、'.join(missing) + f'，再学「{target}」。'
        elif len(trace) > 1:
            advice = f'前置知识已具备，可以直接学习「{target}」。'
        else:
            advice = f'「{target}」没有前置知识，可以直接开始。'
        result.update(focus=target, trace=trace, advice=advice)
    return result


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


# --------------------------------------------------------------------------- periodic retest

def _retest_done(row) -> bool:
    if not isinstance(row, dict) or not row.get('date'):
        return False
    if row.get('status') == 'done':
        return True
    return not row.get('status') and bool(row.get('nextRetest'))


def _retest_open(row) -> bool:
    return (isinstance(row, dict) and row.get('status') == 'open'
            and bool(row.get('id')) and bool(row.get('date')))


def _done_retests(state: dict) -> list[dict]:
    return [r for r in state.get('retests', []) if _retest_done(r)]


def _pending_retest(state: dict) -> dict | None:
    opens = [r for r in state.get('retests', []) if _retest_open(r)]
    if not opens:
        return None
    return max(opens, key=lambda r: (str(r.get('createdAt') or ''), str(r.get('date') or '')))


def _retest_next(state: dict, today: date) -> str:
    """Only submitted retests move the due date; an open draft keeps the original due date."""
    retests = _done_retests(state)
    if not retests:
        return today.isoformat()
    last = max(retests, key=lambda r: (str(r.get('date') or ''), str(r.get('submittedAt') or '')))
    next_retest = str(last.get('nextRetest') or '')
    if next_retest:
        return next_retest
    base = _parse_date(last.get('date')) or today
    return (base + timedelta(days=RETEST_INTERVAL_DAYS)).isoformat()


def retest_list(root, now: datetime | None = None) -> dict:
    today = _today(now)
    progress, mistakes = _read_study(root)
    state = _state_for(root, progress, mistakes, today, now)
    mastery = _mastery_map(progress, state)
    rows = []
    for retest in sorted(_done_retests(state), key=lambda r: r.get('date', ''), reverse=True):
        rows.append({
            'id': retest.get('id', ''), 'date': retest.get('date', ''),
            'scope': retest.get('scope', []), 'score': retest.get('score', 0),
            'correct': retest.get('correct', 0), 'total': retest.get('total', 0),
            'summary': retest.get('summary', ''), 'nextRetest': retest.get('nextRetest', ''),
            'mastery': retest.get('mastery', []),
        })
    next_retest = _retest_next(state, today)
    has_data = bool(mastery or mistakes)
    pending = _pending_retest(state)
    pending_row = None
    if pending is not None:
        pending_row = {
            'id': pending.get('id', ''), 'date': pending.get('date', ''),
            'scope': pending.get('scope', []), 'total': len(pending.get('items', [])),
            'createdAt': pending.get('createdAt', ''),
        }
    return {'retests': rows, 'nextRetest': next_retest if has_data else '',
            'due': bool(has_data and next_retest <= today.isoformat()),
            'pending': pending_row is not None, 'pendingRetest': pending_row,
            'hasData': has_data, 'intervalDays': RETEST_INTERVAL_DAYS}


def _retest_scope(progress: dict, state: dict, mistakes: list[dict], today: date,
                  requested: list[str] | None, count: int) -> list[str]:
    mastery = _mastery_map(progress, state)
    if requested:
        names = []
        for raw in requested:
            name = resolve_concept(str(raw).strip()[:MAX_KNOWLEDGE])
            if name and name not in names:
                names.append(name)
        return names[:count]
    by_kp = _kp_mistakes(mistakes)
    candidates: list[tuple[float, str]] = []
    for name in set(mastery) | set(by_kp):
        value = mastery.get(name, 0.35)
        uncertainty = _confidence(state, name, today, mastery.get(name))['uncertainty']
        score = (1 - value) + 0.15 * min(len(by_kp.get(name, [])), 3) + RISK_UNCERTAINTY * uncertainty
        if value >= MASTERED:
            score -= 0.25
        candidates.append((score, name))
    candidates.sort(key=lambda item: (-item[0], item[1]))
    names = [name for _, name in candidates[:count]]
    if len(names) < min(RETEST_MIN, count):
        for name in _CONCEPT_ORDER:
            if name not in names:
                names.append(name)
            if len(names) >= min(RETEST_MIN, count):
                break
    return names[:count]


def retest_generate(root, *, knowledge: list | None = None, count: int = RETEST_COUNT,
                    now: datetime | None = None) -> dict:
    if type(count) is not int or not RETEST_MIN <= count <= RETEST_MAX:
        raise CoachError(f'复测题量需为 {RETEST_MIN}–{RETEST_MAX} 道。')
    if knowledge is not None and not isinstance(knowledge, list):
        raise CoachError('复测范围无效，请重新选择。')
    if knowledge is not None and len(knowledge) > RETEST_MAX:
        raise CoachError(f'复测最多选择 {RETEST_MAX} 个知识点。')
    today = _today(now)
    progress, mistakes = _read_study(root)
    with _lock(root):
        state = _prepare_state(root, progress, mistakes, today)
        existing = _pending_retest(state)
        if existing is not None and not knowledge:
            # 继续未提交的复测：沿用原记录与原到期日，不新开一份、也不移动下次复测日期。
            items = existing.get('items', [])
            return {'retestId': existing['id'],
                    'title': f"阶段性能力复测 · {existing.get('date') or today.isoformat()}",
                    'date': existing.get('date') or today.isoformat(),
                    'scope': existing.get('scope', []),
                    'items': [_public_item(item) for item in items], 'total': len(items),
                    'note': '继续未完成的复测，提交后对比复测前后的掌握度。',
                    'resumed': True}
        scope = _retest_scope(progress, state, mistakes, today, knowledge, count)
        if not scope:
            raise CoachError('还没有可复测的知识点，先完成一次练习或诊断。')
        rng = random.Random()
        items: list[dict] = []
        for name in scope:
            kp_mistakes = [m for m in mistakes if resolve_concept(m.get('topic') or '') == name]
            source = sorted(kp_mistakes, key=lambda m: (m.get('date', ''), m['id']), reverse=True)
            generated = _generate_questions(name, 1, rng, start=len(items) + 1,
                                            mistake=source[0] if source else None)
            if generated:
                items.extend(generated[:1])
        if not items:
            raise CoachError('暂时无法生成复测题，请稍后再试。')
        # 新的复测取代旧的未提交草稿，避免遗留多份未完成记录。
        for other in state.get('retests', []):
            if _retest_open(other):
                other['status'] = 'superseded'
        retest = {
            'id': 'rt_' + secrets.token_hex(5), 'date': today.isoformat(), 'createdAt': _stamp(now),
            'scope': scope, 'items': items, 'status': 'open', 'results': [],
            'score': 0, 'correct': 0, 'total': len(items), 'mastery': [],
            'summary': '', 'nextRetest': '',
        }
        state['retests'].append(retest)
        _prune(state)
        _save_state(root, state, now)
    return {'retestId': retest['id'], 'title': f'阶段性能力复测 · {today.isoformat()}',
            'date': today.isoformat(), 'scope': scope,
            'items': [_public_item(item) for item in items], 'total': len(items),
            'note': '覆盖多个知识点的混合复测，提交后对比复测前后的掌握度。'}


def retest_submit(root, retest_id: str, answers: list, now: datetime | None = None, round2_store=None) -> dict:
    if not isinstance(retest_id, str) or not retest_id.strip():
        raise CoachError('请先生成复测题。')
    if not isinstance(answers, list) or len(answers) > 20:
        raise CoachError('作答数据无效，请重新提交。')
    today = _today(now)
    progress, mistakes = _read_study(root)
    with _lock(root):
        state = _prepare_state(root, progress, mistakes, today)
        retest = next((r for r in state['retests'] if r.get('id') == retest_id.strip()), None)
        if retest is None:
            raise CoachError('未找到这次复测，请重新生成。', 404)
        if retest.get('status') == 'done':
            raise CoachError('这次复测已经提交过了。', 409)
        if retest.get('status') == 'superseded':
            raise CoachError('这次复测已被新的复测替代，请重新开始。', 409)
        by_id: dict[str, dict] = {}
        for raw in answers:
            if not isinstance(raw, dict):
                continue
            item_id = str(raw.get('id') or '').strip()
            if item_id:
                by_id[item_id] = {'answer': str(raw.get('answer') or '')[:MAX_ANSWER],
                                  'selfRating': str(raw.get('selfRating') or '').strip().lower()}
        results = []
        evidence: list[mm.Evidence] = []
        for item in retest.get('items', []):
            given = by_id.get(item['id'], {'answer': '', 'selfRating': ''})
            result = _grade_item(item, given['answer'], given['selfRating'])
            results.append(result)
            evidence.append(_evidence_for(item, result, given['answer'], given['selfRating']))
        total = len(results)
        score_points = sum(r['score'] for r in results)
        correct = sum(1 for r in results if r['correct'])
        percent = round(score_points / total * 100) if total else 0
        # 按知识点聚合：记忆强度按全部题目的平均得分更新，掌握度只吃逐题证据。
        grouped: dict[str, list[float]] = {}
        evidence_by_kp: dict[str, list[mm.Evidence]] = {}
        for result, item_evidence in zip(results, evidence):
            kp = result.get('knowledge') or '未分类'
            grouped.setdefault(kp, []).append(result['score'])
            evidence_by_kp.setdefault(kp, []).append(item_evidence)
        observations = {kp: sum(values) / len(values) for kp, values in grouped.items() if values}
        for kp, observation in observations.items():
            _observe_knowledge(state, kp, observation, today, _current_mastery(progress, state, kp))
        # 第 8 阶段：复测逐题证据 + 按知识点的掌握度观测在旧写入前 pending 登记。
        ev = _evidence_module()
        ev_docs: list[dict] = []
        ev_ops: list[dict] = []
        staged = False
        if ev is not None and round2_store is not None:
            try:
                subjects = {str(r.get('knowledge') or ''): _evidence_subject(str(r.get('knowledge') or ''))
                            for r in results if isinstance(r, dict)}
                before_map = {kp: _current_mastery(progress, state, kp) for kp in grouped}
                ev_docs, ev_ops = ev.retest_docs(retest, results, knowledge_subjects=subjects,
                                                 mastery_before=before_map, day=today.isoformat(),
                                                 model_evidence=evidence)
                if ev_docs:
                    ev.stage_evidence(round2_store, ev_docs, ev_ops)
                    staged = True
            except Exception:
                logger.warning('Retest evidence could not be staged; it will replay on reconcile.')
                ev_docs, ev_ops, staged = [], [], False
        report = _apply_mastery(root, state, progress,
                                {kp: (evidence_by_kp[kp], '阶段复测') for kp in observations}, today, now)
        mastery_rows = [report[kp] for kp in grouped if kp in report]
        mastery_rows.sort(key=lambda row: (-(row['delta'] or 0), row['knowledge']))
        retest.update(status='done', results=results, score=percent, correct=correct, total=total,
                      mastery=mastery_rows, submittedAt=_stamp(now),
                      nextRetest=(today + timedelta(days=RETEST_INTERVAL_DAYS)).isoformat())
        for other in state.get('retests', []):
            if other is not retest and _retest_open(other):
                other['status'] = 'superseded'
        improved = [r['knowledge'] for r in mastery_rows if r['delta'] > 0.02]
        declined = [r['knowledge'] for r in mastery_rows if r['delta'] < -0.02]
        bits = [f'本次复测 {correct}/{total}（{percent}%）']
        if improved:
            bits.append('提升明显：' + '、'.join(improved[:3]))
        if declined:
            bits.append('需要巩固：' + '、'.join(declined[:3]))
        if not improved and not declined:
            bits.append('掌握度整体保持稳定')
        retest['summary'] = '；'.join(bits) + f"。建议 {RETEST_INTERVAL_DAYS} 天后再次复测。"
        plan, _ = _sync_plan(root, state, progress, mistakes, today, now, save=False)
        _save_state(root, state, now)
        if staged and ev is not None and ev_docs:
            try:
                ev.activate_evidence(round2_store, {doc['id']: {} for doc in ev_docs},
                                     [str(op.get('id')) for op in ev_ops])
            except Exception:
                logger.warning('Retest evidence activation could not finish; it will replay later.')
        return {
            'retestId': retest['id'], 'score': percent, 'correct': correct, 'total': total,
            'results': results, 'mastery': mastery_rows, 'summary': retest['summary'],
            'nextRetest': retest['nextRetest'],
            'home': _home_payload(state, progress, mistakes, plan, today, now),
        }


# --------------------------------------------------------------------------- daily forgetting review

def _daily_open(row) -> bool:
    return (isinstance(row, dict) and row.get('status') == 'open'
            and bool(row.get('id')) and bool(row.get('date')))


def _daily_targets(rows: list[dict], planned: list[str]) -> list[dict]:
    """知识点按「计划里写好的顺序 → 保留率从低到高」选足；今天已经复习过的不选。"""
    by_name = {row['knowledge']: row for row in rows}
    targets: list[dict] = []
    for name in planned:
        row = by_name.get(name)
        if row is not None and row['daysSince'] > 0 and row not in targets:
            targets.append(row)
    for row in rows:
        if len(targets) >= DAILY_TARGETS:
            break
        if row['daysSince'] > 0 and row not in targets:
            targets.append(row)
    return targets


def _daily_questions(name: str, count: int, rng: random.Random, question: str,
                     mistake: dict | None, start: int) -> list[dict]:
    """一个知识点的本地模板题，并标记题目来源。"""
    generated = _generate_questions(name, count, rng, question=question, start=start + 1, mistake=mistake)
    generator = _generator_for(name, question)[0]
    items = generated[:count]
    for item in items:
        item.setdefault('source', 'template')
        item.setdefault('templateId', generator)
    return items


def daily_generate(root, count: int | None = None, now: datetime | None = None) -> dict:
    """生成今天的遗忘复习题；当天已有没提交的题卷时直接续答。"""
    if count is not None and (type(count) is not int or not DAILY_MIN <= count <= DAILY_MAX):
        raise CoachError(f'遗忘复习题量需为 {DAILY_MIN}–{DAILY_MAX} 道。')
    today = _today(now)
    progress, mistakes = _read_study(root)
    with _lock(root):
        state = _prepare_state(root, progress, mistakes, today)
        existing = next((s for s in state['dailySessions']
                         if _daily_open(s) and s.get('date') == today.isoformat()), None)
        if existing is not None:
            items = existing.get('items', [])
            return {'sessionId': existing['id'], 'title': f"今日遗忘复习 · {existing.get('date')}",
                    'date': existing.get('date', ''), 'scope': existing.get('scope', []),
                    'items': [_public_item(item) for item in items], 'total': len(items),
                    'minutes': 2 * len(items), 'note': '继续今天没做完的遗忘复习。', 'resumed': True}
        rows = _risk_rows(progress, state, mistakes, today)
        plan = state.get('plan')
        planned: list[str] = []
        if isinstance(plan, dict) and plan.get('date') == today.isoformat():
            task = next((t for t in plan.get('tasks', [])
                         if isinstance(t, dict) and t.get('kind') == 'forget'), None)
            if task is not None:
                planned = [name for name in (task.get('forgetKnowledge') or []) if isinstance(name, str)]
                if count is None and type(task.get('count')) is int:
                    count = task['count']
        count = count if count is not None else DAILY_COUNT
        targets = _daily_targets(rows, planned)
        if not targets:
            raise CoachError('今天没有需要复习的内容，先完成一次练习或诊断。')
        by_kp = _kp_mistakes(mistakes)
        sources = []
        for row in targets:
            name = row['knowledge']
            kp_mistakes = sorted(by_kp.get(name, []), key=lambda m: (m.get('date', ''), m['id']), reverse=True)
            mistake = kp_mistakes[0] if kp_mistakes else None
            sources.append((name, (mistake or {}).get('question', ''), mistake))
        rng = random.Random()
        items: list[dict] = []
        base, extra = divmod(count, len(sources))
        for index, (name, question, mistake) in enumerate(sources):
            per = min(DAILY_PER_TARGET, base + (1 if index < extra else 0))
            if per > 0:
                items.extend(_daily_questions(name, per, rng, question, mistake, len(items)))
        attempts = 0
        while len(items) < count and attempts < count * 2:
            name, question, mistake = sources[attempts % len(sources)]
            attempts += 1
            items.extend(_daily_questions(name, 1, rng, question, mistake, len(items)))
        if not items:
            raise CoachError('暂时无法生成遗忘复习题，请稍后再试。')
        session = {'id': 'ds_' + secrets.token_hex(5), 'date': today.isoformat(), 'createdAt': _stamp(now),
                   'scope': [name for name, _question, _mistake in sources], 'items': items, 'status': 'open',
                   'results': [], 'score': 0, 'correct': 0, 'total': len(items), 'mastery': [],
                   'summary': '', 'submittedAt': ''}
        state['dailySessions'].append(session)
        _prune(state)
        _save_state(root, state, now)
    return {'sessionId': session['id'], 'title': f'今日遗忘复习 · {today.isoformat()}',
            'date': today.isoformat(), 'scope': session['scope'],
            'items': [_public_item(item) for item in items], 'total': len(items),
            'minutes': 2 * len(items),
            'note': '按遗忘曲线挑出今天最容易忘掉的知识点，先独立作答，提交后查看解析与记忆强度变化。',
            'resumed': False}


def daily_submit(root, session_id: str, answers: list, now: datetime | None = None) -> dict:
    """批改遗忘复习题：按知识点更新掌握度与记忆强度，并标记今日任务完成。"""
    if not isinstance(session_id, str) or not session_id.strip():
        raise CoachError('请先生成遗忘复习题。')
    if not isinstance(answers, list) or len(answers) > 20:
        raise CoachError('作答数据无效，请重新提交。')
    today = _today(now)
    progress, mistakes = _read_study(root)
    with _lock(root):
        state = _prepare_state(root, progress, mistakes, today)
        session = next((s for s in state['dailySessions'] if s.get('id') == session_id.strip()), None)
        if session is None:
            raise CoachError('未找到这次遗忘复习，请重新生成。', 404)
        if session.get('status') == 'done':
            raise CoachError('这次遗忘复习已经提交过了。', 409)
        by_id: dict[str, dict] = {}
        for raw in answers:
            if not isinstance(raw, dict):
                continue
            item_id = str(raw.get('id') or '').strip()
            if item_id:
                by_id[item_id] = {'answer': str(raw.get('answer') or '')[:MAX_ANSWER],
                                  'selfRating': str(raw.get('selfRating') or '').strip().lower()}
        results = []
        evidence: list[mm.Evidence] = []
        for item in session.get('items', []):
            given = by_id.get(item['id'], {'answer': '', 'selfRating': ''})
            result = _grade_item(item, given['answer'], given['selfRating'])
            results.append(result)
            evidence.append(_evidence_for(item, result, given['answer'], given['selfRating']))
        total = len(results)
        score_points = sum(r['score'] for r in results)
        correct = sum(1 for r in results if r['correct'])
        percent = round(score_points / total * 100) if total else 0
        grouped: dict[str, list[float]] = {}
        evidence_by_kp: dict[str, list[mm.Evidence]] = {}
        for result, item_evidence in zip(results, evidence):
            kp = result.get('knowledge') or '未分类'
            grouped.setdefault(kp, []).append(result['score'])
            evidence_by_kp.setdefault(kp, []).append(item_evidence)
        observations = {kp: sum(values) / len(values) for kp, values in grouped.items() if values}
        for kp, observation in observations.items():
            _observe_knowledge(state, kp, observation, today, _current_mastery(progress, state, kp))
        report = _apply_mastery(root, state, progress,
                                {kp: (evidence_by_kp[kp], DAILY_SOURCE) for kp in observations}, today, now)
        mastery_rows = [report[kp] for kp in grouped if kp in report]
        mastery_rows.sort(key=lambda row: (-(row['delta'] or 0), row['knowledge']))
        schedule = [{'knowledge': kp, 'due': state['knowledge'][kp]['due'],
                     'interval': state['knowledge'][kp]['interval'],
                     'stability': state['knowledge'][kp]['stability']}
                    for kp in grouped if kp in state['knowledge']]
        improved = [row['knowledge'] for row in mastery_rows if row['delta'] > 0.02]
        declined = [row['knowledge'] for row in mastery_rows if row['delta'] < -0.02]
        bits = [f'今日遗忘复习 {correct}/{total}（{percent}%）']
        if improved:
            bits.append('记得牢：' + '、'.join(improved[:3]))
        if declined:
            bits.append('需要再练：' + '、'.join(declined[:3]))
        if not improved and not declined:
            bits.append('记忆强度保持稳定')
        if schedule:
            bits.append('下次复习：' + '、'.join(f"{row['knowledge']} {row['due']}" for row in schedule[:3]))
        summary = '；'.join(bits) + '。'
        session.update(status='done', results=results, score=percent, correct=correct, total=total,
                       mastery=mastery_rows, summary=summary, submittedAt=_stamp(now))
        plan, _ = _sync_plan(root, state, progress, mistakes, today, now, save=False)
        _save_state(root, state, now)
        return {
            'sessionId': session['id'], 'date': session.get('date', today.isoformat()),
            'scope': session.get('scope', []), 'score': percent, 'correct': correct, 'total': total,
            'results': results, 'mastery': mastery_rows, 'schedule': schedule, 'summary': summary,
            'home': _home_payload(state, progress, mistakes, plan, today, now),
        }
