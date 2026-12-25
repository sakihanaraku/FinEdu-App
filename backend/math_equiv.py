"""Deterministic mathematical equivalence for grading student answers.

The grader compares meaning instead of strings:

* numbers and fractions (``3`` / ``3.0`` / ``6/2``),
* algebraic expressions (``2x+6`` / ``6+2x`` / ``2(x+3)``), checked symbolically and
  by deterministic numeric sampling when symbolic simplification is unavailable,
* equations through their real solution set (``2x=6`` equals ``x=3``),
* inequalities and interval notation as unions of real intervals
  (``x>5`` equals ``5<x``, ``2<x<5`` equals ``(2,5)``),
* unordered solution lists (``2,3`` / ``x=2或x=3`` / ``x=±2``),
* plain text answers as a last-resort normalised string comparison.

No model is involved: the same input always produces the same verdict.
"""

from __future__ import annotations

import math
import re
from fractions import Fraction

from . import math_tools as mt

_INF = float('inf')
_REL_RE = re.compile(r'<=|>=|!=|<|>')
_SIMPLE_VAR_RE = re.compile(r'^[A-Za-zα-ωΑ-Ω]$')
_FULLWIDTH = {code: code - 0xFEE0 for code in range(0xFF01, 0xFF5F)}
_FULLWIDTH[0x3000] = 0x20

_SAMPLE_BASES = (1.3, -0.7, 2.1, 0.5, -1.7, 3.3, -2.3, 0.9)
_TOL = 1e-9


def _clean(text) -> str:
    if not isinstance(text, str):
        return ''
    value = text.translate(_FULLWIDTH).strip()
    for old, new in (('≥', '>='), ('⩾', '>='), ('≧', '>='), ('≤', '<='), ('⩽', '<='), ('≦', '<='),
                     ('≠', '!='), ('＝', '='), ('＞', '>'), ('＜', '<'), ('∪', '或'),
                     ('−', '-'), ('–', '-'), ('—', '-'), ('×', '*'), ('·', '*'), ('÷', '/'),
                     ('π', 'pi'), ('∞', '∞')):
        value = value.replace(old, new)
    value = re.sub(r'√\s*(\d+(?:\.\d+)?|[A-Za-z]|\([^()]*\))', r'sqrt(\1)', value)
    for old, new in (('；', ','), (';', ','), ('、', ',')):
        value = value.replace(old, new)
    value = value.replace('。', '')
    return value.strip()


def _prep_expr(text: str) -> str | None:
    value = _clean(text).replace('$', '').strip().rstrip('.,;')
    if not value:
        return None
    try:
        return mt._normalize_math(value)
    except Exception:
        return None


def _variables(expr: str) -> list[str]:
    names = re.findall(r'[A-Za-z]+', expr)
    result: list[str] = []
    for name in names:
        if name in mt._FUNC_NAMES or name in mt._CONSTANTS:
            continue
        if name not in result:
            result.append(name)
    return result


def _eval_expr(expr: str, env: dict | None = None) -> float | None:
    try:
        normalized, tree = mt._parse_ast(expr, variable='x', symbolic=True)
        value = mt._eval_node(tree, env or {})
    except Exception:
        return None
    if isinstance(value, complex):
        if abs(value.imag) > 1e-9:
            return None
        value = value.real
    try:
        value = float(value)
    except (TypeError, ValueError, OverflowError):
        return None
    return value if math.isfinite(value) else None


def _num_close(left: float, right: float) -> bool:
    if left == right:
        return True
    return abs(left - right) <= _TOL * max(1.0, abs(left), abs(right))


def _sample_envs(names: list[str]) -> list[dict[str, float]]:
    envs = []
    for row in range(6):
        env = {}
        for index, name in enumerate(names):
            env[name] = _SAMPLE_BASES[(row + index) % len(_SAMPLE_BASES)] + 0.11 * index
        envs.append(env)
    return envs


def expressions_equivalent(left: str, right: str) -> tuple[bool, str]:
    a, b = _prep_expr(left), _prep_expr(right)
    if a is None or b is None:
        return False, 'unparsed'
    if a == b:
        return True, 'identical'
    variables = _variables(a)
    for name in _variables(b):
        if name not in variables:
            variables.append(name)
    if not variables:
        na, nb = _eval_expr(a), _eval_expr(b)
        if na is not None and nb is not None and _num_close(na, nb):
            return True, 'numeric'
        return False, 'number'
    try:
        result = mt.execute_tool('symbolic', {'operation': 'simplify', 'expression': f'({a}) - ({b})'})
        simplified = str(result.get('result') or '').strip()
        if simplified in ('0', '0.0', '-0', '0/1'):
            return True, 'symbolic'
    except Exception:
        pass
    valid = 0
    for env in _sample_envs(variables):
        na, nb = _eval_expr(a, env), _eval_expr(b, env)
        if na is None or nb is None:
            continue
        valid += 1
        if not _num_close(na, nb):
            return False, 'sampled'
    if valid >= 3:
        return True, 'sampled'
    return False, 'unverified'


# --------------------------------------------------------------------------- intervals

def _bounds_close(left: float, right: float) -> bool:
    if left == right:
        return True
    if math.isinf(left) or math.isinf(right):
        return False
    return abs(left - right) <= _TOL * max(1.0, abs(left), abs(right))


def _normalize_intervals(rows: list[tuple]) -> list[tuple]:
    cleaned = []
    for low, low_closed, high, high_closed in rows:
        if low > high and not _bounds_close(low, high):
            continue
        if _bounds_close(low, high):
            if not (low_closed and high_closed):
                continue
            high = low
        cleaned.append((low, bool(low_closed), high, bool(high_closed)))
    cleaned.sort(key=lambda row: (row[0], not row[1], row[2]))
    merged: list[tuple] = []
    for row in cleaned:
        if not merged:
            merged.append(row)
            continue
        low, low_closed, high, high_closed = merged[-1]
        if row[0] < high or (row[0] == high and (low_closed or row[1])):
            if row[2] > high:
                merged[-1] = (low, low_closed, row[2], row[3])
            elif _bounds_close(row[2], high):
                merged[-1] = (low, low_closed, high, high_closed or row[3])
        else:
            merged.append(row)
    return merged


def _intervals_equal(left: list[tuple], right: list[tuple]) -> bool:
    a, b = _normalize_intervals(left), _normalize_intervals(right)
    if len(a) != len(b):
        return False
    for row_a, row_b in zip(a, b):
        if row_a[1] != row_b[1] or row_a[3] != row_b[3]:
            return False
        if not _bounds_close(row_a[0], row_b[0]) or not _bounds_close(row_a[2], row_b[2]):
            return False
    return True


def _parse_bound(text: str) -> float | None:
    value = text.strip().replace(' ', '')
    low = value.lower()
    if low in ('∞', '+∞', 'inf', '+inf', 'infinity', '+infinity', '无穷', '+无穷', '正无穷'):
        return _INF
    if low in ('-∞', '-inf', '-infinity', '-无穷', '负无穷'):
        return -_INF
    expr = _prep_expr(value)
    if expr is None or _variables(expr):
        return None
    return _eval_expr(expr)


def _parse_interval_notation(text: str) -> list[tuple] | None:
    match = re.fullmatch(r'([\[\(])\s*([^,]+?)\s*,\s*([^,]+?)\s*([\]\)])', text.strip())
    if not match:
        return None
    left, low_text, high_text, right = match.groups()
    low, high = _parse_bound(low_text), _parse_bound(high_text)
    if low is None or high is None:
        return None
    if math.isinf(low) and left == '[':
        return None
    if math.isinf(high) and right == ']':
        return None
    return _normalize_intervals([(low, left == '[', high, right == ']')])


def _linear_coefficients(expr: str, variable: str) -> tuple[Fraction, Fraction] | None:
    """Return ``(a, b)`` for ``a*x + b`` when the expression is linear in ``variable``."""
    try:
        _normalized, tree = mt._parse_ast(expr, variable=variable, symbolic=True)
        poly = mt._expr_poly(tree, variable)
        if len(poly) <= 2:
            a = Fraction(poly[1]) if len(poly) > 1 else Fraction(0)
            b = Fraction(poly[0]) if poly else Fraction(0)
            return a, b
        return None
    except Exception:
        pass
    f0, f1, f2 = _eval_expr(expr, {variable: 0}), _eval_expr(expr, {variable: 1}), _eval_expr(expr, {variable: 2})
    if f0 is None or f1 is None or f2 is None:
        return None
    a = f1 - f0
    if not _num_close(f2 - f1, a):
        return None
    return Fraction(a).limit_denominator(10**9), Fraction(f0).limit_denominator(10**9)


def _solve_linear_inequality(lhs: str, operator: str, rhs: str) -> list[tuple] | None:
    left, right = _prep_expr(lhs), _prep_expr(rhs)
    if left is None or right is None:
        return None
    names = _variables(left)
    for name in _variables(right):
        if name not in names:
            names.append(name)
    if len(names) != 1:
        return None
    variable = names[0]
    coeffs = _linear_coefficients(f'({left}) - ({right})', variable)
    if coeffs is None:
        return None
    a, b = coeffs
    if a == 0:
        if operator == '!=':
            return [(-_INF, False, _INF, False)] if b != 0 else []
        truth = {'>': b > 0, '>=': b >= 0, '<': b < 0, '<=': b <= 0}[operator]
        return [(-_INF, False, _INF, False)] if truth else []
    root = float(-b / a)
    if a < 0:
        operator = {'>': '<', '>=': '<=', '<': '>', '<=': '>=', '!=': '!='}[operator]
    if operator == '>':
        return [(root, False, _INF, False)]
    if operator == '>=':
        return [(root, True, _INF, False)]
    if operator == '<':
        return [(-_INF, False, root, False)]
    if operator == '<=':
        return [(-_INF, False, root, True)]
    return [(-_INF, False, root, False), (root, False, _INF, False)]


def _solve_inequality_clause(text: str) -> list[tuple] | None:
    tokens = re.split(r'(<=|>=|!=|<|>)', text)
    if len(tokens) == 5:
        left, op1, middle, op2, right = (token.strip() for token in tokens)
        if _SIMPLE_VAR_RE.fullmatch(middle) and not _REL_RE.search(left) and not _REL_RE.search(right):
            first = _solve_linear_inequality(left, op1, middle)
            second = _solve_linear_inequality(middle, op2, right)
            if first is None or second is None:
                return None
            return _intersect_intervals(first, second)
    match = _REL_RE.search(text)
    if not match:
        return None
    lhs, rhs = text[:match.start()], text[match.end():]
    if not lhs.strip() or not rhs.strip():
        return None
    return _solve_linear_inequality(lhs, match.group(0), rhs)


def _intersect_intervals(left: list[tuple], right: list[tuple]) -> list[tuple]:
    rows = []
    for low_a, low_a_closed, high_a, high_a_closed in _normalize_intervals(left):
        for low_b, low_b_closed, high_b, high_b_closed in _normalize_intervals(right):
            low, low_closed = (low_a, low_a_closed) if low_a > low_b else (low_b, low_b_closed)
            if _bounds_close(low_a, low_b):
                low_closed = low_a_closed and low_b_closed
            high, high_closed = (high_a, high_a_closed) if high_a < high_b else (high_b, high_b_closed)
            if _bounds_close(high_a, high_b):
                high_closed = high_a_closed and high_b_closed
            if low < high or (low == high and low_closed and high_closed):
                rows.append((low, low_closed, high, high_closed))
    return _normalize_intervals(rows)


def _union_intervals(left: list[tuple], right: list[tuple]) -> list[tuple]:
    return _normalize_intervals(list(left) + list(right))


# --------------------------------------------------------------------------- equations & values

def _solve_equation(lhs: str, rhs: str) -> dict | None:
    left, right = _prep_expr(lhs), _prep_expr(rhs)
    if left is None or right is None:
        return None
    names = _variables(left)
    for name in _variables(right):
        if name not in names:
            names.append(name)
    if not names:
        left_value, right_value = _eval_expr(left), _eval_expr(right)
        if left_value is None or right_value is None:
            return None
        if _num_close(left_value, right_value):
            return {'kind': 'all'}
        return {'kind': 'points', 'points': []}
    if len(names) != 1:
        return None
    variable = names[0]
    try:
        result = mt.execute_tool('symbolic', {'operation': 'solve',
                                              'expression': f'({left}) - ({right})',
                                              'variable': variable})
    except Exception:
        return None
    if result.get('solution_set') == 'all_real_numbers':
        return {'kind': 'all'}
    if result.get('solution_set') == 'empty':
        return {'kind': 'points', 'points': []}
    roots = result.get('real_roots')
    if not isinstance(roots, list):
        return None
    points = []
    for root in roots:
        try:
            points.append(float(root))
        except (TypeError, ValueError):
            continue
    return {'kind': 'points', 'points': points}


def _parse_value(text: str) -> dict | None:
    expr = _prep_expr(text)
    if expr is None:
        return None
    if not _variables(expr):
        value = _eval_expr(expr)
        if value is None:
            return None
        return {'kind': 'points', 'points': [value]}
    return {'kind': 'expr', 'expr': expr}


def _parse_atomic(clause: str) -> dict | None:
    text = clause.strip().strip('。')
    if not text:
        return None
    stripped = re.sub(r'^[A-Za-z]\s*(?:∈|in)\s*', '', text)
    if stripped in ('R', '全体实数', '所有实数', '任意实数', '实数集'):
        return {'kind': 'intervals', 'intervals': [(-_INF, False, _INF, False)]}
    if stripped in ('无解', '空集', '∅', '{}', '无实数解', '无实数根'):
        return {'kind': 'points', 'points': []}
    interval = _parse_interval_notation(stripped)
    if interval is not None:
        return {'kind': 'intervals', 'intervals': interval}
    if _REL_RE.search(stripped):
        intervals = _solve_inequality_clause(stripped)
        if intervals is None:
            return None
        return {'kind': 'intervals', 'intervals': intervals}
    if stripped.count('=') > 1:
        # A chained equality (``x=4=3`` or ``x=3=3``) is malformed input, never a plain value.
        return None
    if stripped.count('=') == 1:
        lhs, rhs = (piece.strip() for piece in stripped.split('=', 1))
        if not lhs or not rhs:
            return None
        lhs_vars, rhs_vars = _expr_vars(lhs), _expr_vars(rhs)
        if _SIMPLE_VAR_RE.fullmatch(lhs) and lhs not in rhs_vars:
            parsed = _parse_value(rhs)
            if parsed is not None and parsed['kind'] == 'points':
                parsed['var'] = lhs
            return parsed
        if _SIMPLE_VAR_RE.fullmatch(rhs) and rhs not in lhs_vars:
            parsed = _parse_value(lhs)
            if parsed is not None and parsed['kind'] == 'points':
                parsed['var'] = rhs
            return parsed
        solved = _solve_equation(lhs, rhs)
        if solved is None:
            return None
        if solved['kind'] == 'all':
            return {'kind': 'intervals', 'intervals': [(-_INF, False, _INF, False)]}
        return solved
    return _parse_value(stripped)


def _expr_vars(text: str) -> list[str]:
    expr = _prep_expr(text)
    return _variables(expr) if expr else []


def _split_top(text: str, separators: str) -> list[str]:
    parts, depth, current = [], 0, []
    for ch in text:
        if ch in '([{':
            depth += 1
        elif ch in ')]}':
            depth = max(0, depth - 1)
        if ch in separators and depth == 0:
            parts.append(''.join(current))
            current = []
        else:
            current.append(ch)
    parts.append(''.join(current))
    return [part.strip() for part in parts if part.strip()]


def _expand_pm(text: str) -> list[str]:
    if '±' not in text:
        return [text]
    results = []
    for sign in ('+', '-'):
        candidate = text.replace('±', sign)
        if '±' in candidate:
            return [text]
        results.append(candidate)
    return results


def _parse_domain(text: str) -> dict | None:
    cleaned = _clean(text)
    if not cleaned:
        return None
    variants = _expand_pm(cleaned)
    all_rows: list[tuple] = []
    exprs: list[dict] = []
    assigned_vars: set[str] = set()
    for variant in variants:
        variant_rows: list[tuple] = []
        variant_expr = None
        for union_part in _split_top(variant, ',或'):
            intersection_rows: list[tuple] | None = None
            for and_part in _split_top(union_part, '且和'):
                atomic = _parse_atomic(and_part)
                if atomic is None:
                    return None
                if atomic.get('var'):
                    assigned_vars.add(atomic['var'])
                if atomic['kind'] == 'expr':
                    if variant_expr is not None or len(variants) > 1 or len(_split_top(variant, ',或')) > 1:
                        return None
                    variant_expr = atomic
                    continue
                if atomic['kind'] == 'points':
                    rows = [(value, True, value, True) for value in atomic['points']]
                else:
                    rows = atomic['intervals']
                intersection_rows = rows if intersection_rows is None else _intersect_intervals(intersection_rows, rows)
            if intersection_rows:
                variant_rows.extend(intersection_rows)
        if variant_expr is not None:
            if variant_rows:
                return None
            exprs.append(variant_expr)
        else:
            all_rows.extend(variant_rows)
    if len(assigned_vars) > 1:
        return None
    if exprs:
        if len(exprs) == 1 and not all_rows:
            return exprs[0]
        return None
    if all(row[1] and row[3] and _bounds_close(row[0], row[2]) for row in all_rows):
        unique: list[float] = []
        for row in all_rows:
            if not any(_num_close(row[0], other) for other in unique):
                unique.append(row[0])
        return {'kind': 'points', 'points': unique}
    return {'kind': 'intervals', 'intervals': _normalize_intervals(all_rows)}


def _text_equal(given: str, expected: str) -> bool:
    def fold(value: str) -> str:
        text = _clean(value).lower()
        return re.sub(r'[\s,.;:，。；：、\'"“”‘’()（）]+', '', text)
    left, right = fold(given), fold(expected)
    return bool(left) and left == right


def equivalent(given, expected) -> tuple[bool, str]:
    """Return ``(is_equivalent, method)`` for one student answer and one expected answer."""
    if not isinstance(given, str) or not given.strip():
        return False, 'empty'
    if not isinstance(expected, str) or not expected.strip():
        return False, 'empty'
    g, e = _parse_domain(given), _parse_domain(expected)
    if g is None or e is None:
        return _text_equal(given, expected), 'text'
    if g['kind'] == 'expr' or e['kind'] == 'expr':
        if g['kind'] == 'expr' and e['kind'] == 'expr':
            return expressions_equivalent(g['expr'], e['expr'])
        return False, 'mismatch'
    if g['kind'] == 'points' and e['kind'] == 'points':
        left, right = g['points'], e['points']
        if len(left) != len(right):
            return False, 'solutions'
        remaining = list(right)
        for value in left:
            for index, other in enumerate(remaining):
                if _num_close(value, other):
                    del remaining[index]
                    break
            else:
                return False, 'solutions'
        return True, 'solutions'
    left_rows = g.get('intervals') or [(value, True, value, True) for value in g.get('points', [])]
    right_rows = e.get('intervals') or [(value, True, value, True) for value in e.get('points', [])]
    return _intervals_equal(left_rows, right_rows), 'intervals'


def matches_any(given: str, accepted) -> tuple[bool, str]:
    """Compare ``given`` with a list of accepted answers (first match wins)."""
    if not isinstance(given, str) or not given.strip():
        return False, 'empty'
    candidates = [candidate for candidate in (accepted or [])
                  if isinstance(candidate, str) and candidate.strip()]
    if not candidates:
        return False, 'empty'
    failure = 'mismatch'
    seen = False
    for candidate in candidates:
        ok, method = equivalent(given, candidate)
        if ok:
            return True, method
        if not seen:
            failure, seen = method, True
    return False, failure


def grade(answer, expected, accept=None) -> dict:
    """Grade one fill-in answer against an answer and optional accepted variants."""
    candidates = [item for item in (accept or []) if isinstance(item, str) and item.strip()]
    if isinstance(expected, str) and expected.strip() and expected not in candidates:
        candidates.insert(0, expected)
    ok, method = matches_any(answer, candidates)
    return {'correct': bool(ok), 'method': method, 'accepted': candidates}
