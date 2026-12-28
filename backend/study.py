"""学习教练：学习方法论 Skill、学习档案工作区文件读写与隐藏指令协议。

Study archives are real workspace files under ``<workspace root>/workspaces/student/study-coach``.
The coach model may return hidden ``FINEDU_STUDY: {...}`` lines after its answer; the caller
strips those lines from every answer and applies them only for the ``coach`` mode.
"""

from __future__ import annotations

import csv
import io
import json
import logging
import os
import re
import tempfile
import threading
from dataclasses import dataclass
from datetime import datetime, timedelta
from pathlib import Path

logger = logging.getLogger(__name__)

STUDY_DIR = 'study-coach'
SKILL_NAME = 'study-coach'
DEFAULT_SKILL_PATH = Path(__file__).resolve().parent / 'skills' / 'study-coach' / 'SKILL.md'

MAX_OPS = 20
MAX_PROFILE = 20_000
MAX_PLAN = 20_000
MAX_REPORT = 20_000
MAX_REPORTS = 12
MAX_TASKS = 400
MAX_MASTERY = 200
MAX_MISTAKES = 500
MAX_STREAK = 10_000

MAX_SUBJECT = 80
MAX_QUESTION = 500
MAX_ANSWER = 500
MAX_ERROR_TYPE = 40
MAX_ANALYSIS = 4_000
MAX_SOURCE = 80
MAX_TASK_TOPIC = 80
PRACTICE_SOURCE = '练习诊断'
# A new observation counts for 60% of the stored mastery; the previous value keeps 40%.
PRACTICE_MASTERY_WEIGHT = 0.6
MAX_MASTERY_KEY = 40

PROMPT_PROFILE = 6_000
PROMPT_PLAN = 6_000
PROMPT_PROGRESS = 4_000
PROMPT_MISTAKES = 6_000
TRUNCATED = '…（内容过长，已截断）'

ERR_SKILL = '学习方法论文件不可用，请重新安装应用。'
ERR_READ = '无法读取学习档案，请检查本地数据。'
ERR_WRITE = '学习档案写入失败，请检查本地数据。'

DATE_RE = re.compile(r'^\d{4}-\d{2}-\d{2}$')
WEEK_RE = re.compile(r'^\d{4}-W\d{2}$')
ID_RE = re.compile(r'^[A-Za-z0-9_-]{1,16}$')
MARKER_RE = re.compile(r'^[ \t]*FINEDU_STUDY:[ \t]*(.*)$')

TASK_STATUSES = ('todo', 'doing', 'done', 'skipped')
ERROR_TYPES = ('概念理解', '计算失误', '审题偏差', '记忆遗忘', '迁移困难')

MISTAKE_FIELDS = ('id', 'date', 'topic', 'question', 'my_answer', 'correct_answer',
                  'error_type', 'stage', 'next_review', 'source', 'analysis',
                  'origin', 'voided', 'correctedOutcome', 'correctedAt', 'correctionId')
LEGACY_MISTAKE_FIELDS = MISTAKE_FIELDS[:9]
_MISTAKE_FIXED = ('date', 'topic', 'question', 'my_answer', 'correct_answer',
                  'error_type', 'stage', 'next_review')

_REQUIRED_SKILL_SECTIONS = ('## 角色', '## 七步流程', '## 提问策略', '## 批改 Rubric', '## 文件更新规则')

STUDY_POLICY = """隐藏的学习档案协议（只在回答正文之后输出指令行；不要向学生展示、复述或提及指令格式与 JSON）：
若本轮需要更新学习档案，在回答正文之后另起一行，每行输出一条指令，格式为：
FINEDU_STUDY: {"op": "..."}
可用指令（只能修改 study-coach 学习档案，不支持其它文件或路径）：
1. profile：{"op":"profile","markdown":"完整的新版 profile.md 内容"}（1–20000 字；同一天重复诊断时覆盖旧画像）
2. plan：{"op":"plan","markdown":"完整的新版 plan/plan.md 内容"}（1–20000 字；先给草案、学生确认后再写入）
3. progress：{"op":"progress","week":"YYYY-Www","streak":3,"tasks":[{"date":"YYYY-MM-DD","topic":"知识点","status":"todo|doing|done|skipped","score":80}],"mastery":{"知识点":0.72}}（可只带需要更新的字段；tasks 按 (date, topic) 覆盖或追加；mastery 合并；streak 为 0–10000 的整数）
4. mistake：{"op":"mistake","entry":{"id":"001","date":"YYYY-MM-DD","topic":"知识点","question":"题干","my_answer":"学生的真实作答","correct_answer":"正确答案","error_type":"概念理解|计算失误|审题偏差|记忆遗忘|迁移困难","stage":1,"next_review":"YYYY-MM-DD","analysis":"AI 对该错题的解题思路、错因与订正解析"}}（id 可省略以自动编号；同 id 覆盖该错题的 mistakes/<id>.md；最多 500 道；stage 取 0–8；analysis 可省略）
5. review：{"op":"review","id":"001","stage":2,"next_review":"YYYY-MM-DD"}（更新已有错题的复习阶段与下次复习日期；stage 取 0–8；id 必须已存在）
6. report：{"op":"report","week":"YYYY-Www","markdown":"完整周报 markdown"}（1–20000 字；最多保留 12 份周报，超出时保留最新周次）
规则：每条指令必须是一行合法 JSON；单轮最多应用 20 条指令；不要输出任何其它文件路径；不要写入真实姓名、联系方式、学校等个人信息或密钥/凭据；不需要更新档案时就完全不输出 FINEDU_STUDY 行。画像、计划、周报是待审批草案，用户必须在应用内确认后才能写入，即使用户已在对话中同意也不得声称已保存。正文简述拟议变更，不显示指令本身。错题本每道错题保存在独立的 mistakes/<id>.md 中；作业点评的 AI 解析由应用自动归档，不需要另发 mistake 指令。"""


class StudyError(Exception):
    """Only fixed, user-safe messages may cross the API boundary."""


@dataclass(frozen=True)
class Skill:
    name: str
    description: str
    markdown: str


def archive_root(root) -> Path:
    """The study-coach directory inside the student's local workspace."""
    return Path(root) / 'workspaces' / 'student' / STUDY_DIR


def load_skill(path=None) -> Skill:
    """Load and validate the study-coach methodology skill file."""
    target = Path(path) if path is not None else DEFAULT_SKILL_PATH
    try:
        text = target.read_text(encoding='utf-8')
    except (OSError, UnicodeDecodeError) as exc:
        raise StudyError(ERR_SKILL) from exc
    match = re.match(r'^---\s*\n(.*?)\n---\s*\n(.*)$', text, flags=re.S)
    if not match:
        raise StudyError(ERR_SKILL)
    meta = {}
    for line in match.group(1).splitlines():
        if ':' in line:
            key, _, value = line.partition(':')
            meta[key.strip()] = value.strip()
    name = meta.get('name', '')
    description = meta.get('description', '')
    markdown = match.group(2).strip()
    if name != SKILL_NAME or not description or any(section not in markdown for section in _REQUIRED_SKILL_SECTIONS):
        raise StudyError(ERR_SKILL)
    return Skill(name, description, markdown)


def strip_study_markers(answer: str) -> tuple[str, list[dict]]:
    """Remove hidden ``FINEDU_STUDY:`` lines from an answer and collect their JSON objects."""
    kept = []
    ops = []
    matched = False
    for line in answer.splitlines():
        match = MARKER_RE.match(line)
        if not match:
            kept.append(line)
            continue
        matched = True
        payload = match.group(1).strip()
        try:
            value = json.loads(payload)
        except (ValueError, TypeError):
            continue
        if isinstance(value, dict):
            ops.append(value)
    if not matched:
        return answer, []
    return '\n'.join(kept).rstrip(), ops


def _write_atomic(path: Path, text: str):
    path.parent.mkdir(parents=True, exist_ok=True)
    handle, temp = tempfile.mkstemp(prefix=path.name + '.', suffix='.tmp', dir=str(path.parent))
    try:
        with os.fdopen(handle, 'w', encoding='utf-8', newline='') as stream:
            stream.write(text)
        os.replace(temp, path)
    except BaseException:
        try:
            os.unlink(temp)
        except OSError:
            pass
        raise


def _default_progress() -> dict:
    return {'week': '', 'streak': 0, 'tasks': [], 'mastery': {}}


def _check_markdown(value, limit: int):
    if not isinstance(value, str):
        return None
    text = value.strip()
    return text if 1 <= len(text) <= limit else None


def _clean_task(item):
    if not isinstance(item, dict):
        return None
    date = item.get('date')
    topic = item.get('topic')
    status = item.get('status')
    if not isinstance(date, str) or not DATE_RE.fullmatch(date):
        return None
    if not isinstance(topic, str) or not 1 <= len(topic.strip()) <= MAX_TASK_TOPIC:
        return None
    if status not in TASK_STATUSES:
        return None
    task = {'date': date, 'topic': topic.strip(), 'status': status}
    score = item.get('score')
    if score is not None:
        if type(score) not in (int, float) or not 0 <= score <= 100:
            return None
        task['score'] = score
    return task


def _clean_progress(data) -> dict:
    result = _default_progress()
    if not isinstance(data, dict):
        return result
    week = data.get('week')
    if isinstance(week, str) and (not week or WEEK_RE.fullmatch(week)):
        result['week'] = week
    streak = data.get('streak')
    if type(streak) is int and 0 <= streak <= MAX_STREAK:
        result['streak'] = streak
    tasks = data.get('tasks')
    if isinstance(tasks, list):
        for item in tasks:
            task = _clean_task(item)
            if task is not None and len(result['tasks']) < MAX_TASKS:
                result['tasks'].append(task)
    mastery = data.get('mastery')
    if isinstance(mastery, dict):
        for key, value in mastery.items():
            if not isinstance(key, str):
                continue
            name = key.strip()
            if (1 <= len(name) <= MAX_MASTERY_KEY and type(value) in (int, float)
                    and 0 <= value <= 1 and len(result['mastery']) < MAX_MASTERY):
                result['mastery'][name] = value
    return result


def _read_progress(path: Path) -> dict:
    if not path.exists():
        return _default_progress()
    try:
        text = path.read_text(encoding='utf-8')
    except OSError as exc:
        raise StudyError(ERR_READ) from exc
    except UnicodeDecodeError:
        return _default_progress()
    try:
        data = json.loads(text)
    except (ValueError, TypeError):
        return _default_progress()
    return _clean_progress(data)


def _validated_fields(source, *, partial: bool = False) -> dict | None:
    """Validate mistake metadata read from Markdown or supplied by a coach mistake op.

    ``partial=True`` is used for files written by the app's automatic grading hook: those
    entries may not know a separate answer or error category yet and leave those fields blank.
    Coach-supplied mistake ops must stay complete.
    """
    if not isinstance(source, dict):
        return None
    fields = {}
    for key in ('date', 'next_review'):
        value = source.get(key)
        if not isinstance(value, str) or not DATE_RE.fullmatch(value.strip()):
            return None
        fields[key] = value.strip()
    limits = (('topic', 1, MAX_SUBJECT), ('question', 1, MAX_QUESTION),
              ('my_answer', 0, MAX_ANSWER), ('correct_answer', 0 if partial else 1, MAX_ANSWER),
              ('error_type', 0 if partial else 1, MAX_ERROR_TYPE))
    for key, low, high in limits:
        value = source.get(key)
        if not isinstance(value, str):
            return None
        text = value.strip()
        if not low <= len(text) <= high:
            return None
        if key == 'error_type' and text and text not in ERROR_TYPES:
            return None
        fields[key] = text
    stage = source.get('stage')
    if isinstance(stage, str):
        try:
            stage = int(stage.strip())
        except ValueError:
            return None
    if type(stage) is not int or not 0 <= stage <= 8:
        return None
    fields['stage'] = stage
    analysis = source.get('analysis', '')
    if not isinstance(analysis, str):
        return None
    analysis = analysis.strip()
    if len(analysis) > MAX_ANALYSIS:
        return None
    fields['analysis'] = analysis
    label = source.get('source', '')
    if not isinstance(label, str):
        return None
    label = label.strip()
    if len(label) > MAX_SOURCE:
        return None
    fields['source'] = label
    # 第 8 阶段来源关联与更正标记：只作为错题 front matter 的可选元数据，旧文件缺省仍可读。
    origin = source.get('origin', '')
    if not isinstance(origin, str):
        origin = ''
    origin = origin.strip()
    if len(origin) > 120 or any(ch.isspace() for ch in origin):
        return None
    fields['origin'] = origin
    fields['voided'] = source.get('voided') is True
    outcome = source.get('correctedOutcome', '')
    fields['correctedOutcome'] = outcome if isinstance(outcome, str) and len(outcome) <= 20 else ''
    corrected_at = source.get('correctedAt', '')
    fields['correctedAt'] = corrected_at if isinstance(corrected_at, str) and len(corrected_at) <= 40 else ''
    correction_id = source.get('correctionId', '')
    fields['correctionId'] = correction_id if isinstance(correction_id, str) and len(correction_id) <= 96 else ''
    return fields


def _mistake_sort_key(row: dict):
    memory_id = row['id']
    return (0, int(memory_id), '') if memory_id.isdigit() else (1, 0, memory_id)


def _mistake_markdown(row: dict) -> str:
    """Render the human-readable Markdown body of one mistake file."""
    error_type = row.get('error_type') or '待复盘'
    label = row.get('source') or '学习教练'
    lines = [
        f"# 错题 {row['id']}",
        '',
        f"- 日期：{row['date']}",
        f"- 知识点：{row['topic']}",
        f"- 错因：{error_type}",
        f"- 来源：{label}",
        f"- 复习安排：第 {row['stage']} 阶段 · 下次复习 {row['next_review']}",
    ]
    if row.get('voided'):
        lines.append('- 更正：该题经学生确认误判已更正为「正确」，不再计入复习队列；本记录保留可查阅。')
    analysis = row.get('analysis', '')
    if analysis and analysis == row.get('question', ''):
        # Review grading returns each wrong item as one analysed passage. Keep it once and
        # still expose it as both the question (for reminders) and the AI analysis.
        lines += ['', '## 错题与 AI 解析', '', analysis]
    else:
        lines += [
            '', '## 题目', '', row.get('question') or '（未记录）',
            '', '## 我的作答', '', row.get('my_answer') or '（未作答）',
            '', '## 正确答案', '', row.get('correct_answer') or '（见 AI 解析）',
            '', '## AI 解析', '', analysis or '（暂无解析）',
        ]
    return '\n'.join(lines).rstrip() + '\n'


def _render_mistake_file(row: dict) -> str:
    """One mistake = one Markdown file with JSON-encoded front matter and readable body."""
    lines = ['---']
    # 第 8 阶段新增的可选元数据只在有值时写出：旧错题文件的既有 front matter 格式完全不变。
    optional_defaults = {'origin': '', 'voided': False, 'correctedOutcome': '', 'correctedAt': '', 'correctionId': ''}
    for key in MISTAKE_FIELDS:
        value = row.get(key, '')
        if key in optional_defaults and value == optional_defaults[key]:
            continue
        lines.append(f"{key}: {json.dumps(value, ensure_ascii=False)}")
    lines += ['---', '', _mistake_markdown(row)]
    return '\n'.join(lines)


def _parse_mistake_file(text: str, memory_id: str) -> dict | None:
    lines = text.replace('\r\n', '\n').replace('\r', '\n').split('\n')
    if not lines or lines[0].strip() != '---':
        return None
    try:
        end = next(index for index in range(1, len(lines)) if lines[index].strip() == '---')
    except StopIteration:
        return None
    meta = {}
    for line in lines[1:end]:
        if not line.strip():
            continue
        key, marker, raw = line.partition(':')
        if not marker:
            return None
        try:
            meta[key.strip()] = json.loads(raw.strip())
        except (ValueError, TypeError):
            return None
    if meta.get('id', memory_id) != memory_id:
        return None
    fields = _validated_fields(meta, partial=True)
    if fields is None:
        return None
    body = '\n'.join(lines[end + 1:]).strip()
    return {'id': memory_id, **fields, 'markdown': body + '\n' if body else ''}


def _read_legacy_csv(path: Path) -> list[dict]:
    """Read old mistakes.csv files for continuity; new writes are always per-mistake .md."""
    if not path.exists():
        return []
    try:
        text = path.read_text(encoding='utf-8-sig')
    except (OSError, UnicodeDecodeError) as exc:
        raise StudyError(ERR_READ) from exc
    rows = []
    try:
        reader = csv.DictReader(io.StringIO(text))
        for raw in reader:
            if not isinstance(raw, dict):
                continue
            memory_id = raw.get('id')
            if not isinstance(memory_id, str) or not ID_RE.fullmatch(memory_id):
                continue
            fields = _validated_fields(raw, partial=True)
            if fields is None:
                continue
            fields['source'] = fields['source'] or '旧版 CSV'
            row = {'id': memory_id, **fields, 'markdown': _mistake_markdown({'id': memory_id, **fields})}
            for index, existing in enumerate(rows):
                if existing['id'] == memory_id:
                    rows[index] = row
                    break
            else:
                rows.append(row)
            if len(rows) >= MAX_MISTAKES:
                break
    except csv.Error:
        pass
    return rows


def _read_mistakes(directory: Path) -> list[dict]:
    """Read one Markdown file per mistake, plus legacy CSV rows not yet present as Markdown."""
    if not directory.is_dir():
        return []
    try:
        paths = [path for path in directory.iterdir()
                 if path.is_file() and path.suffix.lower() == '.md' and ID_RE.fullmatch(path.stem)]
    except OSError as exc:
        raise StudyError(ERR_READ) from exc
    rows: dict[str, dict] = {}
    for path in sorted(paths, key=lambda item: item.name):
        try:
            text = path.read_text(encoding='utf-8-sig')
        except (OSError, UnicodeDecodeError) as exc:
            raise StudyError(ERR_READ) from exc
        parsed = _parse_mistake_file(text, path.stem)
        if parsed is not None:
            rows[parsed['id']] = parsed
    for legacy in _read_legacy_csv(directory / 'mistakes.csv'):
        rows.setdefault(legacy['id'], legacy)
    return sorted(rows.values(), key=_mistake_sort_key)[:MAX_MISTAKES]


def _write_mistake(directory: Path, row: dict):
    _write_atomic(directory / f"{row['id']}.md", _render_mistake_file(row))


def _apply_progress_op(op: dict, current: dict) -> dict | None:
    if not any(key in op for key in ('week', 'streak', 'tasks', 'mastery')):
        return None
    result = {'week': current.get('week', ''), 'streak': current.get('streak', 0),
              'tasks': [dict(item) for item in current.get('tasks', [])],
              'mastery': dict(current.get('mastery', {}))}
    if 'week' in op:
        week = op.get('week')
        if not isinstance(week, str) or (week and not WEEK_RE.fullmatch(week)):
            return None
        result['week'] = week
    if 'streak' in op:
        streak = op.get('streak')
        if type(streak) is not int or not 0 <= streak <= MAX_STREAK:
            return None
        result['streak'] = streak
    if 'tasks' in op:
        tasks = op.get('tasks')
        if not isinstance(tasks, list):
            return None
        merged = result['tasks']
        for item in tasks:
            task = _clean_task(item)
            if task is None:
                return None
            for index, existing in enumerate(merged):
                if existing['date'] == task['date'] and existing['topic'] == task['topic']:
                    merged[index] = task
                    break
            else:
                merged.append(task)
        if len(merged) > MAX_TASKS:
            return None
        result['tasks'] = merged
    if 'mastery' in op:
        mastery = op.get('mastery')
        if not isinstance(mastery, dict):
            return None
        merged = result['mastery']
        for key, value in mastery.items():
            if not isinstance(key, str):
                return None
            name = key.strip()
            if not 1 <= len(name) <= MAX_MASTERY_KEY:
                return None
            if type(value) not in (int, float) or not 0 <= value <= 1:
                return None
            merged[name] = value
        if len(merged) > MAX_MASTERY:
            return None
        result['mastery'] = merged
    return result


def _next_mistake_id(existing_ids) -> str:
    numbers = [int(item) for item in existing_ids if item.isdigit()]
    return f'{max(numbers) + 1 if numbers else 1:03d}'


def _apply_mistake_op(op: dict, rows: list[dict]) -> tuple[list[dict], dict] | None:
    entry = op.get('entry')
    fields = _validated_fields(entry)
    if fields is None:
        return None
    raw_id = entry.get('id')
    if raw_id is None or raw_id == '':
        memory_id = _next_mistake_id([row['id'] for row in rows])
    elif isinstance(raw_id, str) and ID_RE.fullmatch(raw_id):
        memory_id = raw_id
    else:
        return None
    fields['source'] = '学习教练'
    row = {'id': memory_id, **fields}
    updated = [dict(item) for item in rows]
    for index, item in enumerate(updated):
        if item['id'] == memory_id:
            updated[index] = row
            return updated, row
    if len(updated) >= MAX_MISTAKES:
        return None
    updated.append(row)
    return updated, row


def _apply_review_op(op: dict, rows: list[dict]) -> tuple[list[dict], dict] | None:
    memory_id = op.get('id')
    stage = op.get('stage')
    next_review = op.get('next_review')
    if not isinstance(memory_id, str) or not ID_RE.fullmatch(memory_id):
        return None
    if type(stage) is not int or not 0 <= stage <= 8:
        return None
    if not isinstance(next_review, str) or not DATE_RE.fullmatch(next_review):
        return None
    updated = [dict(item) for item in rows]
    for item in updated:
        if item['id'] == memory_id:
            item['stage'] = stage
            item['next_review'] = next_review
            return updated, item
    return None


def record_grade_mistakes(root, round_number: int, grade, *, when: datetime | None = None) -> list[str]:
    """Archive every wrong item returned by one successful AI review as its own Markdown file.

    The review grade already carries the question gist, mistake and correction per item.
    This hook does not depend on the coach's hidden mistake op and runs at most once per saved
    round (the caller only invokes it when ``Workspace.append`` inserts a new round).
    """
    if type(round_number) is not int or round_number < 1:
        return []
    texts = getattr(grade, 'mistakes', None) or []
    topics = getattr(grade, 'topics', None) or []
    topic = '、'.join(item.strip() for item in topics if isinstance(item, str) and item.strip())
    topic = topic[:MAX_SUBJECT] or '作业点评'
    today = (when or datetime.now().astimezone()).date()
    created: list[str] = []
    with _archive_write_lock(root):
        directory = archive_root(root) / 'mistakes'
        rows = _read_mistakes(directory)
        used = {row['id'] for row in rows}
        # 同一评分轮 + 题序（origin）只归档一次：重复回调/对账重放不重复写错题。
        known_origins = {str(row.get('origin')) for row in rows if row.get('origin')}
        index = 0
        for raw in texts:
            if not isinstance(raw, str):
                continue
            analysis = raw.strip()
            if not analysis or len(analysis) > MAX_ANALYSIS:
                continue
            index += 1
            origin = f'grading:{round_number}:item:{index}'
            if origin in known_origins:
                continue
            if len(used) >= MAX_MISTAKES:
                break
            memory_id = _next_mistake_id(used)
            row = {
                'id': memory_id,
                'date': today.isoformat(),
                'topic': topic,
                'question': analysis[:MAX_QUESTION],
                'my_answer': '',
                'correct_answer': '',
                'error_type': '',
                'stage': 1,
                'next_review': (today + timedelta(days=1)).isoformat(),
                'source': '作业点评',
                'analysis': analysis,
                # 与统一证据 evidence key（grading:{轮次}:item:{序号}）一一对应，同一评分轮重放不会重复。
                'origin': origin,
            }
            _write_mistake(directory, row)
            known_origins.add(origin)
            used.add(memory_id)
            created.append(memory_id)
    return created


def record_practice_result(root, *, topic: str, score: float, mistakes, mastery, when: datetime | None = None) -> dict:
    """Archive one finished practice loop: wrong items as Markdown mistakes plus progress/mastery.

    Deterministic: nothing here comes from a model instruction. A mistake whose question was
    already archived from an earlier hand-off on the same day is skipped, so a repeated click
    cannot duplicate the notebook. Mastery blends the new observation with the stored value so
    one short practice cannot erase a longer history. Returns what was written.
    """
    today = (when or datetime.now().astimezone()).date()
    created: list[str] = []
    skipped = 0
    dropped = 0
    origins: dict[str, str] = {}
    with _archive_write_lock(root):
        base = archive_root(root)
        directory = base / 'mistakes'
        rows = _read_mistakes(directory)
        by_origin = {str(row.get('origin')): row.get('id') for row in rows if row.get('origin')}
        seen = {(row['question'], row['date']) for row in rows if row.get('source') == PRACTICE_SOURCE}
        used = {row['id'] for row in rows}
        for entry in list(mistakes)[:MAX_OPS]:
            fields = _validated_fields(entry)
            if fields is None:
                dropped += 1
                continue
            origin = fields.get('origin') or ''
            if origin and origin in by_origin:
                # 同一证据 key 的重放直接复用原错题，绝不重复写一份。
                skipped += 1
                origins[origin] = str(by_origin[origin])
                continue
            if not origin and (fields['question'], fields['date']) in seen:
                skipped += 1
                continue
            if len(used) >= MAX_MISTAKES:
                dropped += 1
                continue
            memory_id = _next_mistake_id(used)
            _write_mistake(directory, {'id': memory_id, **fields})
            used.add(memory_id)
            seen.add((fields['question'], fields['date']))
            if origin:
                by_origin[origin] = memory_id
                origins[origin] = memory_id
            created.append(memory_id)
        current = _read_progress(base / 'progress' / 'progress.json')
        blended = {}
        for key, value in dict(mastery).items():
            name = str(key).strip()[:MAX_MASTERY_KEY]
            if not name or type(value) not in (int, float) or not 0 <= value <= 1:
                continue
            old = current['mastery'].get(name)
            blended[name] = round(value if old is None else
                                  PRACTICE_MASTERY_WEIGHT * value + (1 - PRACTICE_MASTERY_WEIGHT) * old, 2)
        task = {'date': today.isoformat(), 'topic': str(topic).strip()[:MAX_TASK_TOPIC] or '练习',
                'status': 'done', 'score': min(100, max(0, round(float(score))))}
        updated = _apply_progress_op({'tasks': [task], 'mastery': blended}, current)
        if updated is not None:
            _write_atomic(base / 'progress' / 'progress.json',
                          json.dumps(updated, ensure_ascii=False, indent=2) + '\n')
    return {'mistakes': created, 'skipped': skipped, 'dropped': dropped,
            'mastery': len(blended) if updated is not None else 0, 'task': updated is not None,
            'origins': origins}


def read_coach_brief(root) -> dict:
    """Small read-only digest of the coach archive used to steer practice generation."""
    try:
        data = _read_archive_data(root)
    except (StudyError, OSError):
        return {'weakTopics': [], 'dueMistakes': 0, 'mistakes': 0, 'streak': 0, 'tasks': 0}
    today = datetime.now().astimezone().date().isoformat()
    progress = data['progress']
    weak = sorted((name for name, value in progress['mastery'].items() if value < 0.6),
                  key=lambda name: (progress['mastery'][name], name))
    mistakes = data['mistakes']
    return {'weakTopics': weak[:8], 'dueMistakes': sum(1 for row in mistakes if row['next_review'] <= today),
            'mistakes': len(mistakes), 'streak': progress['streak'], 'tasks': len(progress['tasks'])}


def _prune_reports(directory: Path):
    weeks = sorted(path.stem for path in directory.glob('*.md') if WEEK_RE.fullmatch(path.stem))
    while len(weeks) > MAX_REPORTS:
        oldest = weeks.pop(0)
        try:
            (directory / f'{oldest}.md').unlink()
        except OSError:
            logger.warning('Could not prune an old study report file.')


_ARCHIVE_LOCKS: dict[str, threading.Lock] = {}
_ARCHIVE_LOCKS_GUARD = threading.Lock()


def _archive_write_lock(root) -> threading.Lock:
    """Return the lock that serializes study archive writes for one student workspace.

    The backend is a single process, so a per-workspace threading lock is enough. A future
    multi-process backend would need a file lock or transactional storage instead.
    """
    key = os.path.normcase(os.path.realpath(os.path.abspath(str(archive_root(root)))))
    with _ARCHIVE_LOCKS_GUARD:
        return _ARCHIVE_LOCKS.setdefault(key, threading.Lock())


def stage_study_ops(root, ops):
    """Keep only normalized, whitelisted critical drafts. No paths or executable ops come from UI."""
    ordinary, pending = [], {}
    for op in ops[:MAX_OPS]:
        kind = op.get('op')
        if kind not in ('profile', 'plan', 'report'):
            ordinary.append(op)
            continue
        week = op.get('week') if kind == 'report' else ''
        text = _check_markdown(op.get('markdown'), {'profile': MAX_PROFILE, 'plan': MAX_PLAN,
                                                    'report': MAX_REPORT}[kind])
        if not text or (kind == 'report' and (not isinstance(week, str) or not WEEK_RE.fullmatch(week))):
            logger.warning('Skipped an invalid study draft.')
            continue
        pending[kind, week] = dict(op=kind, week=week, markdown=text)
    if ordinary:
        apply_study_ops(root, ordinary)
    return list(pending.values())


def apply_study_ops(root, ops) -> list[str]:
    """Validate and apply hidden study ops to the workspace files (best effort, never raises).

    The whole read-merge-write sequence is serialized per workspace so concurrent coach jobs
    cannot overwrite each other's updates to progress.json or one mistake's Markdown file.
    """
    with _archive_write_lock(root):
        return _apply_study_ops(archive_root(root), ops)


def _apply_study_ops(base: Path, ops) -> list[str]:
    applied: list[str] = []
    for op in list(ops)[:MAX_OPS]:
        if not isinstance(op, dict):
            continue
        name = op.get('op')
        try:
            if name == 'profile':
                text = _check_markdown(op.get('markdown'), MAX_PROFILE)
                if text is None:
                    raise ValueError
                _write_atomic(base / 'profile.md', text + '\n')
            elif name == 'plan':
                text = _check_markdown(op.get('markdown'), MAX_PLAN)
                if text is None:
                    raise ValueError
                _write_atomic(base / 'plan' / 'plan.md', text + '\n')
            elif name == 'progress':
                current = _read_progress(base / 'progress' / 'progress.json')
                updated = _apply_progress_op(op, current)
                if updated is None:
                    raise ValueError
                _write_atomic(base / 'progress' / 'progress.json',
                              json.dumps(updated, ensure_ascii=False, indent=2) + '\n')
            elif name == 'mistake':
                rows = _read_mistakes(base / 'mistakes')
                result = _apply_mistake_op(op, rows)
                if result is None:
                    raise ValueError
                _write_mistake(base / 'mistakes', result[1])
            elif name == 'review':
                rows = _read_mistakes(base / 'mistakes')
                result = _apply_review_op(op, rows)
                if result is None:
                    raise ValueError
                _write_mistake(base / 'mistakes', result[1])
            elif name == 'report':
                week = op.get('week')
                text = _check_markdown(op.get('markdown'), MAX_REPORT)
                if not isinstance(week, str) or not WEEK_RE.fullmatch(week) or text is None:
                    raise ValueError
                directory = base / 'reports'
                _write_atomic(directory / f'{week}.md', text + '\n')
                _prune_reports(directory)
            else:
                raise ValueError
        except (StudyError, OSError, ValueError, TypeError, KeyError):
            logger.warning('Skipped an invalid or unwritable study archive op.')
            continue
        applied.append(name)
    return applied


def _mtime(path: Path):
    try:
        return path.stat().st_mtime
    except OSError:
        return None


def _read_markdown_file(path: Path) -> str:
    if not path.exists():
        return ''
    try:
        return path.read_text(encoding='utf-8')
    except (OSError, UnicodeDecodeError) as exc:
        raise StudyError(ERR_READ) from exc


def _read_reports(directory: Path) -> list[tuple[str, str]]:
    if not directory.is_dir():
        return []
    try:
        files = [path for path in directory.iterdir()
                 if path.is_file() and path.suffix == '.md' and WEEK_RE.fullmatch(path.stem)]
    except OSError as exc:
        raise StudyError(ERR_READ) from exc
    reports = []
    for path in sorted(files, key=lambda item: item.stem, reverse=True)[:MAX_REPORTS]:
        try:
            reports.append((path.stem, path.read_text(encoding='utf-8')))
        except (OSError, UnicodeDecodeError) as exc:
            raise StudyError(ERR_READ) from exc
    return reports


def _read_archive_data(root) -> dict:
    base = archive_root(root)
    profile = _read_markdown_file(base / 'profile.md')
    plan = _read_markdown_file(base / 'plan' / 'plan.md')
    progress = _read_progress(base / 'progress' / 'progress.json')
    mistakes_dir = base / 'mistakes'
    mistakes = _read_mistakes(mistakes_dir)
    reports = _read_reports(base / 'reports')
    try:
        mistake_stamps = [_mtime(path) for path in mistakes_dir.iterdir()
                          if path.is_file() and path.suffix.lower() in ('.md', '.csv')]
    except OSError:
        mistake_stamps = []
    stamps = [stamp for stamp in (
        _mtime(base / 'profile.md'), _mtime(base / 'plan' / 'plan.md'),
        _mtime(base / 'progress' / 'progress.json'), *mistake_stamps,
        *(_mtime(base / 'reports' / f'{week}.md') for week, _ in reports),
    ) if stamp is not None]
    updated = datetime.fromtimestamp(max(stamps)).strftime('%Y-%m-%dT%H:%M:%S') if stamps else ''
    return {'profile': profile, 'plan': plan, 'progress': progress, 'mistakes': mistakes,
            'reports': reports, 'updatedAt': updated}


def read_archive(root) -> dict:
    """Return the visible study archive snapshot for the archive window and tests."""
    skill = load_skill()
    data = _read_archive_data(root)
    return {
        'profile': data['profile'],
        'plan': data['plan'],
        'progress': data['progress'],
        'mistakes': data['mistakes'],
        'reports': [{'week': week, 'markdown': text} for week, text in data['reports']],
        'updatedAt': data['updatedAt'],
        'skill': {'name': skill.name, 'description': skill.description, 'markdown': skill.markdown},
    }


def _clip(text: str, limit: int) -> str:
    return text if len(text) <= limit else text[:limit] + TRUNCATED


def _archive_prompt_text(data: dict) -> str:
    profile = data['profile'].strip()
    plan = data['plan'].strip()
    progress = data['progress']
    progress_text = '' if progress == _default_progress() else json.dumps(progress, ensure_ascii=False)
    mistakes = active_mistakes(data['mistakes'])
    mistake_lines = []
    for row in mistakes:
        answer = row['my_answer'] if row['my_answer'] else '（空）'
        mistake_lines.append(
            f"{row['id']} | {row['date']} | {row['topic']} | {row['question']} | 我的作答: {answer} | "
            f"正确答案: {row['correct_answer']} | 错因: {row['error_type']} | stage {row['stage']} | "
            f"下次复习 {row['next_review']}" +
            (f" | AI解析: {row['analysis']}" if row.get('analysis') else ''))
    reports = ', '.join(week for week, _ in data['reports'])
    return '\n'.join((
        '### profile.md',
        _clip(profile, PROMPT_PROFILE) if profile else '（尚无）',
        '### plan/plan.md',
        _clip(plan, PROMPT_PLAN) if plan else '（尚无）',
        '### progress/progress.json',
        _clip(progress_text, PROMPT_PROGRESS) if progress_text else '（尚无）',
        '### mistakes/<id>.md（每道错题）',
        _clip('\n'.join(mistake_lines), PROMPT_MISTAKES) if mistake_lines else '（尚无）',
        '### reports/（周报周次）',
        reports if reports else '（尚无）',
    ))


def build_coach_prompt(root) -> str:
    """System prompt addition for the coach: methodology skill + protocol + archive snapshot."""
    sections = []
    try:
        skill = load_skill()
        sections.append('## 学习方法论 Skill（study-coach）\n'
                        f'名称：{skill.name}\n简介：{skill.description}\n\n{skill.markdown}')
    except StudyError:
        sections.append('## 学习方法论 Skill（study-coach）\n'
                        '（学习方法论暂时不可用；请按通用学习教练原则执行。）')
    sections.append(STUDY_POLICY)
    sections.append(build_archive_prompt(root))
    return '\n\n'.join(sections)


def build_archive_prompt(root) -> str:
    """Archive snapshot section shared by the coach prompt and the practice loop hand-off."""
    try:
        data = _read_archive_data(root)
        return '## 当前学习档案（读取自工作区文件）\n' + _archive_prompt_text(data)
    except (StudyError, OSError):
        return '## 当前学习档案（读取自工作区文件）\n（无法读取学习档案）'


# ---------------------------------------------------------------------------
# 第 8 阶段：来源标记、更正与重算（只被 round2.evidence 的确认步骤调用）
# ---------------------------------------------------------------------------
def active_mistakes(mistakes) -> list[dict]:
    """仍然有效（未被学生确认作废）的错题；作废记录保留在 Markdown 里可查阅。"""
    return [row for row in (mistakes or []) if isinstance(row, dict) and not row.get('voided')]


def find_mistake_by_origin(root, origin: str) -> dict | None:
    if not isinstance(origin, str) or not origin:
        return None
    for row in _read_mistakes(archive_root(root) / 'mistakes'):
        if str(row.get('origin') or '') == origin:
            return row
    return None


def void_mistake(root, mistake_id: str, event_id: str, correction_id: str, when: str = '') -> bool:
    """把选定的一条错题标记为已更正（保留原文可读），不再计入复习队列/风险/计划。"""
    if not isinstance(mistake_id, str) or not ID_RE.fullmatch(mistake_id):
        return False
    directory = archive_root(root) / 'mistakes'
    with _archive_write_lock(root):
        rows = _read_mistakes(directory)
        row = next((item for item in rows if item.get('id') == mistake_id), None)
        if row is None:
            return False
        if row.get('voided'):
            return False
        updated = {key: row.get(key, '') for key in MISTAKE_FIELDS if key != 'id'}
        updated['voided'] = True
        updated['correctedOutcome'] = 'correct'
        updated['correctedAt'] = when or datetime.now().astimezone().isoformat()
        updated['correctionId'] = correction_id[:96]
        _write_mistake(directory, {'id': mistake_id, **updated,
                                   'origin': str(row.get('origin') or '') or event_id})
    return True


def apply_mastery_recompute(root, updates: dict) -> bool:
    """把按剩余可验证观测重算的掌握度写回 progress.json；值为 None 表示该知识点已无有效观测。"""
    if not isinstance(updates, dict) or not updates:
        return False
    with _archive_write_lock(root):
        base = archive_root(root)
        path = base / 'progress' / 'progress.json'
        current = _read_progress(path)
        mastery = dict(current.get('mastery') or {})
        changed = False
        for name, value in updates.items():
            key = str(name).strip()[:MAX_MASTERY_KEY] if isinstance(name, str) else ''
            if not key:
                continue
            if value is None:
                if key in mastery:
                    mastery.pop(key, None)
                    changed = True
                continue
            if type(value) not in (int, float) or not 0 <= float(value) <= 1:
                continue
            rounded = round(float(value), 2)
            if mastery.get(key) != rounded:
                mastery[key] = rounded
                changed = True
        if not changed:
            return True
        current['mastery'] = mastery
        _write_atomic(path, json.dumps(current, ensure_ascii=False, indent=2) + '\n')
    return True
