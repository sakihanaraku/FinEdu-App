"""AI 变式题生成：提示词、严格 JSON 解析与确定性数学验证闸门。

模型只负责「出题」，不负责「定对错」：每道候选题必须带一个机器可读的
``expression``（方程 / 不等式 / 待化简或展开的代数式 / 待求值的算式），
服务端用 :mod:`backend.math_tools` 与 :mod:`backend.math_equiv` 独立求解，
再与模型给出的 ``answer`` 比对；不一致、题干与表达式对不上、答案泄露在题干里、
与源错题重复的候选题一律丢弃，由规则模板补足数量。
"""

from __future__ import annotations

import json
import re

from . import math_equiv
from . import math_tools as mt

MAX_STEM = 300
MAX_ANSWER = 120
MAX_EXPLANATION = 300
MAX_OPTIONS = 4
MAX_ACCEPT = 6
MAX_CANDIDATES = 12
KINDS = ('equation', 'inequality', 'simplify', 'expand', 'evaluate')
DIFFICULTIES = ('easy', 'medium', 'hard')
RETRY_HINT = ('上一次输出无法通过校验。请只输出一个 JSON 对象，不要输出解释或代码围栏；'
              '每道题都必须包含 type、kind、expression、stem、answer、explanation、focus；'
              'stem 中必须原样包含 expression；answer 必须由你独立求解得到。')

ROLE = (
    '你是初中数学教研员，负责根据学生的错题或薄弱知识点出同类变式题。\n'
    '硬性要求：\n'
    '1. 只输出一个 JSON 对象，不要输出其他文字或代码围栏，格式：\n'
    '{"questions":[{"type":"fill","kind":"equation","expression":"2x+5=11","stem":"解方程：2x+5=11",'
    '"answer":"x=3","accept":["3"],"options":[],"explanation":"两边减5得2x=6，再除以2得x=3。",'
    '"focus":"移项与系数化为1","difficulty":"easy"}]}\n'
    '2. type 取 fill 或 choice；choice 必须给出 4 个互不相同的 options，answer 必须与其中一个选项完全相同。\n'
    '3. kind 只能是 equation、inequality、simplify、expand、evaluate 之一：\n'
    '   - equation：expression 是一元一次或一元二次方程（只含一个等号，如 "2x+5=11" 或 "x^2-4=0"），answer 写解集，如 "x=3" 或 "x=2或x=-2"；\n'
    '   - inequality：expression 是一元一次不等式（如 "2x-4>0"），answer 写解集，如 "x>2"；\n'
    '   - simplify / expand：expression 是待化简或展开的代数式（如 "2(x+3)-4"），answer 写最简结果；\n'
    '   - evaluate：expression 是纯数值算式（如 "(-3)^2-4*2*1"），answer 写数值结果。\n'
    '4. stem 是给学生看的题干，必须原样包含 expression，不能出现答案，不能照抄源错题。\n'
    '5. answer 必须是你独立解出的正确答案；accept 可以列出 0-3 个等价写法（如 "3" 与 "x=3"），不能包含错误答案。\n'
    '6. 题目数量严格等于要求数量；难度与源题相当，focus 写一句本题考查点（不超过 30 字）。\n'
)


def _fullwidth(text: str) -> str:
    table = {code: code - 0xFEE0 for code in range(0xFF01, 0xFF5F)}
    table[0x3000] = 0x20
    return text.translate(table)


_SUPERSCRIPT = {'²': '^2', '³': '^3', '⁴': '^4', '¹': '^1'}


def _squash(text) -> str:
    value = _fullwidth(str(text or ''))
    for old, new in (('−', '-'), ('–', '-'), ('—', '-'), ('×', '*'), ('·', '*'), ('÷', '/'),
                     ('≥', '>='), ('≤', '<='), ('≠', '!='), ('（', '('), ('）', ')'), ('，', ','),
                     ('；', ';'), ('＝', '='), ('＞', '>'), ('＜', '<')):
        value = value.replace(old, new)
    for old, new in _SUPERSCRIPT.items():
        value = value.replace(old, new)
    return re.sub(r'\s+', '', value).lower()


def _squash_loose(text) -> str:
    """Squash and drop multiplication stars so ``2*x+5`` matches ``2x+5``."""
    return _squash(text).replace('*', '')


def _leak_worthy(text: str) -> bool:
    """Only wordy answers/options can meaningfully leak into a stem; numbers appear as coefficients."""
    return len(_squash(text)) >= 2 and bool(re.search(r'[\u4e00-\u9fff]', text))


def _clean_text(text, limit: int) -> str:
    return re.sub(r'\s+', ' ', str(text or '')).strip()[:limit]


def build_prompt(payload: dict) -> str:
    concept = payload.get('concept') or {}
    lines = [
        f'知识点：{payload.get("knowledge", "")}',
        f'主题：{payload.get("topic", "") or payload.get("knowledge", "")}',
    ]
    if payload.get('errorType'):
        lines.append(f'学生易错类型：{payload["errorType"]}')
    if concept.get('summary'):
        lines.append(f'知识要点：{concept["summary"]}')
    if concept.get('keyPoints'):
        lines.append('关键方法：' + '；'.join(str(point) for point in concept['keyPoints'][:4]))
    if payload.get('question'):
        label = '诊断题目' if payload.get('origin') == 'diagnosis' else '源错题'
        lines.append(f'{label}（不要照抄，只作为难度与题型参考）：')
        lines.append(f'题目：{_clean_text(payload["question"], 400)}')
        if payload.get('correctAnswer'):
            lines.append(f'正确答案：{_clean_text(payload["correctAnswer"], 200)}')
    lines.append(f'请出 {payload.get("count", 3)} 道同类变式题，只输出 JSON。')
    return '\n'.join(lines)


def parse_candidates(raw: str, limit: int = MAX_CANDIDATES) -> list[dict]:
    """Extract candidate questions from a model reply; returns ``[]`` when unreadable."""
    text = mt.strip_think_blocks(raw or '')
    candidates: list[str] = [text]
    for match in re.finditer(r'```(?:json)?\s*\n?(.*?)```', text, flags=re.DOTALL):
        candidates.append(match.group(1).strip())
    start, end = text.find('{'), text.rfind('}')
    if start >= 0 and end > start:
        candidates.append(text[start:end + 1])
    for candidate in candidates:
        candidate = candidate.strip()
        if not candidate.startswith('{'):
            continue
        try:
            obj = json.loads(candidate)
        except (json.JSONDecodeError, RecursionError):
            continue
        if not isinstance(obj, dict):
            continue
        rows = obj.get('questions')
        if not isinstance(rows, list):
            rows = obj.get('items') if isinstance(obj.get('items'), list) else None
        if rows is None and ('stem' in obj or 'expression' in obj):
            rows = [obj]
        if not isinstance(rows, list):
            continue
        return [row for row in rows if isinstance(row, dict)][:limit]
    return []


def _verify_expected(kind: str, expression: str) -> tuple[str, str] | None:
    """Recompute the correct answer of ``expression``; returns ``(expected, method)``."""
    if kind == 'equation':
        if expression.count('=') != 1 or re.search(r'[<>!]', expression):
            return None
        if not math_equiv._parse_domain(expression):
            return None
        return expression, 'symbolic-solve'
    if kind == 'inequality':
        if not re.search(r'<=|>=|!=|<|>', expression):
            return None
        parsed = math_equiv._parse_domain(expression)
        if not parsed or parsed.get('kind') != 'intervals':
            return None
        return expression, 'interval-solve'
    if kind in ('simplify', 'expand'):
        result = mt.execute_tool('symbolic', {'operation': kind, 'expression': expression})
        if not result.get('ok') or not result.get('result'):
            return None
        return str(result['result']), f'symbolic-{kind}'
    if kind == 'evaluate':
        result = mt.execute_tool('calculator', {'expression': expression})
        if not result.get('ok') or result.get('result') in (None, ''):
            return None
        return str(result['result']), 'calculator'
    return None


def _answer_matches(kind: str, answer: str, expected: str) -> tuple[bool, str]:
    if kind in ('simplify', 'expand'):
        return math_equiv.expressions_equivalent(answer, expected)
    return math_equiv.equivalent(answer, expected)


def verify_item(raw: dict, knowledge: str, *, source_question: str = '',
                seen_stems: set[str] | None = None) -> tuple[dict | None, str]:
    """Validate and normalise one AI candidate. Returns ``(item, '')`` or ``(None, reason)``."""
    if not isinstance(raw, dict):
        return None, 'not-object'
    kind = str(raw.get('kind') or '').strip().lower()
    if kind not in KINDS:
        return None, 'kind'
    qtype = str(raw.get('type') or 'fill').strip().lower()
    if qtype not in ('fill', 'choice'):
        return None, 'type'
    expression = _clean_text(raw.get('expression'), MAX_ANSWER)
    stem = _clean_text(raw.get('stem'), MAX_STEM)
    answer = _clean_text(raw.get('answer'), MAX_ANSWER)
    explanation = _clean_text(raw.get('explanation'), MAX_EXPLANATION)
    if not expression or not stem or not answer or not explanation:
        return None, 'missing-field'
    if len(stem) < 8 or len(answer) > MAX_ANSWER:
        return None, 'length'
    # The expression must be present in the student-facing stem so the verified math is the asked math.
    stem_key, expr_key = _squash(stem), _squash(expression)
    if expr_key not in stem_key and _squash_loose(expression) not in _squash_loose(stem):
        return None, 'stem-expression-mismatch'
    if _squash(answer) == expr_key:
        return None, 'answer-is-question'
    verified = _verify_expected(kind, expression)
    if verified is None:
        return None, 'unverifiable'
    expected, method = verified
    ok, compare = _answer_matches(kind, answer, expected)
    if not ok:
        return None, f'answer-mismatch:{compare}'
    if _leak_worthy(answer) and _squash(answer) in stem_key:
        return None, 'answer-leaked'
    accept_raw = raw.get('accept')
    accept: list[str] = [answer]
    if isinstance(accept_raw, list):
        for value in accept_raw[:MAX_ACCEPT]:
            if not isinstance(value, str) or not value.strip():
                continue
            value = _clean_text(value, MAX_ANSWER)
            if value in accept or _squash(value) == expr_key:
                continue
            ok, _method = _answer_matches(kind, value, expected)
            if ok:
                accept.append(value)
    options: list[str] = []
    if qtype == 'choice':
        raw_options = raw.get('options')
        if not isinstance(raw_options, list):
            return None, 'options'
        cleaned = [_clean_text(option, MAX_ANSWER) for option in raw_options[:MAX_OPTIONS + 1]]
        cleaned = [option for option in cleaned if option]
        if len(cleaned) < 2 or len(cleaned) > MAX_OPTIONS:
            return None, 'options-count'
        if len({_squash(option) for option in cleaned}) != len(cleaned):
            return None, 'options-duplicate'
        if answer not in cleaned:
            return None, 'answer-not-in-options'
        if any(_leak_worthy(option) and _squash(option) in stem_key for option in cleaned):
            return None, 'option-leaked'
        options = cleaned
    focus = _clean_text(raw.get('focus'), 40) or knowledge
    difficulty = str(raw.get('difficulty') or 'medium').strip().lower()
    if difficulty not in DIFFICULTIES:
        difficulty = 'medium'
    if source_question and _squash(stem) == _squash(source_question):
        return None, 'duplicate-source'
    if seen_stems is not None:
        key = _squash(stem)
        if key in seen_stems:
            return None, 'duplicate'
        seen_stems.add(key)
    return {
        'type': qtype, 'kind': kind, 'stem': stem, 'options': options,
        'answer': answer, 'accept': accept, 'explanation': explanation,
        'focus': focus, 'knowledge': knowledge, 'difficulty': difficulty,
        'source': 'ai-verified', 'templateId': f'ai-{kind}',
        'expression': expression,
        'verify': {'method': method, 'expected': expected, 'compare': compare},
    }, ''


def verify_candidates(raw_items, knowledge: str, limit: int, *,
                      source_question: str = '') -> tuple[list[dict], list[str]]:
    """Verify up to ``limit`` candidates; returns ``(accepted_items, rejection_reasons)``."""
    if not isinstance(raw_items, list):
        return [], ['not-list']
    accepted: list[dict] = []
    rejected: list[str] = []
    seen: set[str] = set()
    for raw in raw_items[:MAX_CANDIDATES]:
        if len(accepted) >= limit:
            break
        item, reason = verify_item(raw, knowledge, source_question=source_question, seen_stems=seen)
        if item is None:
            rejected.append(reason)
        else:
            accepted.append(item)
    return accepted, rejected
