import asyncio
import json
import os
import tempfile
import threading
import time
import unittest
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime
from pathlib import Path
from unittest.mock import patch

import httpx

from backend import agent as agent_module
from backend import api as api_module
from backend import study
from backend.accounts import AccountStore
from backend.api import SECRET_ENV, create_app
from backend.study import (ERR_READ, ERR_SKILL, MISTAKE_FIELDS, PROMPT_PROFILE, TRUNCATED, StudyError,
                           apply_study_ops, archive_root, build_coach_prompt, load_skill, read_archive,
                           record_grade_mistakes, strip_study_markers)
from backend.vault import Vault, dpapi
from backend.workspace import Grade


def mistake_entry(memory_id='001', **overrides):
    entry = {'id': memory_id, 'date': '2026-12-16', 'topic': '分配律', 'question': '展开 2(x − 3)',
             'my_answer': '2x − 3', 'correct_answer': '2x − 6', 'error_type': '计算失误',
             'stage': 1, 'next_review': '2026-12-17'}
    entry.update(overrides)
    return entry


class StudyStoreTests(unittest.TestCase):
    def test_skill_contains_loop_methodology_and_rubric(self):
        skill = load_skill()
        self.assertEqual(skill.name, 'study-coach')
        self.assertIn('学习闭环', skill.description)
        text = skill.markdown
        for section in ('## 角色', '## 七步流程', '## 提问策略', '## 批改 Rubric', '## 文件更新规则'):
            self.assertIn(section, text)
        for step in ('目标诊断', '周计划', '每日学习', '主动回忆', '批改归档', '间隔复习', '周复盘'):
            self.assertIn(step, text)
        for phrase in ('先出题、后答案', '概念理解', '计算失误', '审题偏差', '记忆遗忘', '迁移困难',
                       'stage', 'next_review', 'profile.md', 'plan/plan.md', 'progress/progress.json',
                       'mistakes/<id>.md', 'AI 解析', 'reports/<YYYY-Www>.md', 'FINEDU_STUDY', '【周复盘】'):
            self.assertIn(phrase, text)
        # A missing / malformed skill file yields the fixed, user-safe error.
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / 'SKILL.md'
            with self.assertRaises(StudyError) as caught:
                load_skill(path)
            self.assertEqual(str(caught.exception), ERR_SKILL)
            path.write_text('---\nname: other\ndescription: x\n---\n\n## 角色\n', encoding='utf-8')
            with self.assertRaises(StudyError) as caught:
                load_skill(path)
            self.assertEqual(str(caught.exception), ERR_SKILL)
            path.write_text('---\nname: study-coach\ndescription: 描述\n---\n\n## 角色\n\n缺少其它小节\n',
                            encoding='utf-8')
            with self.assertRaises(StudyError) as caught:
                load_skill(path)
            self.assertEqual(str(caught.exception), ERR_SKILL)

    def test_strip_study_markers_removes_lines_and_keeps_only_dicts(self):
        marker = 'FINEDU_STUDY:'
        answer = ('下面是诊断题。\n\n'
                  + marker + json.dumps({'op': 'profile', 'markdown': '# 画像'}, ensure_ascii=False) + '\n'
                  + '  ' + marker + json.dumps({'op': 'progress', 'streak': 2}, ensure_ascii=False) + '  \n'
                  + marker + '{bad json\n'
                  + marker + '[1, 2]\n'
                  + marker + '"text"\n'
                  + marker + json.dumps({'op': 'report', 'week': '2026-W51', 'markdown': '周报'},
                                        ensure_ascii=False) + '\n'
                  + '正文结束。\n')
        text, ops = strip_study_markers(answer)
        self.assertEqual(text, '下面是诊断题。\n\n正文结束。')
        self.assertEqual(ops, [{'op': 'profile', 'markdown': '# 画像'}, {'op': 'progress', 'streak': 2},
                               {'op': 'report', 'week': '2026-W51', 'markdown': '周报'}])
        # A plain answer is returned untouched, including trailing whitespace.
        plain = '   普通回答\n\n保留空白  '
        self.assertEqual(strip_study_markers(plain), (plain, []))
        # A marker that is not at the start of its line is plain text.
        inline = '正文 FINEDU_STUDY: {"op":"profile","markdown":"x"} 同行'
        self.assertEqual(strip_study_markers(inline), (inline, []))

    def test_profile_and_plan_are_written_atomically_and_validated(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            base = archive_root(root)
            with self.assertLogs('backend.study', level='WARNING') as logs:
                applied = apply_study_ops(root, [
                    {'op': 'profile', 'markdown': '  # 画像\n\n目标：期末 90 分\n  '},
                    {'op': 'plan', 'markdown': '# 第 1 周计划\n\n- 周一：一元一次方程\n'},
                    {'op': 'profile', 'markdown': ''},
                    {'op': 'plan', 'markdown': 12},
                    {'op': 'profile', 'markdown': 'x' * 20_001},
                    {'op': 'unknown', 'markdown': 'x'},
                    'not a dict',
                ])
            self.assertEqual(len(logs.output), 4)
            self.assertEqual(applied, ['profile', 'plan'])
            self.assertEqual((base / 'profile.md').read_text(encoding='utf-8'), '# 画像\n\n目标：期末 90 分\n')
            self.assertEqual((base / 'plan' / 'plan.md').read_text(encoding='utf-8'),
                             '# 第 1 周计划\n\n- 周一：一元一次方程\n')
            # Re-running writes the full new version instead of appending, and leaves no temp files.
            self.assertEqual(apply_study_ops(root, [{'op': 'profile', 'markdown': '新画像'}]), ['profile'])
            self.assertEqual((base / 'profile.md').read_text(encoding='utf-8'), '新画像\n')
            self.assertEqual(sorted(path.name for path in base.rglob('*') if path.is_file()),
                             ['plan.md', 'profile.md'])

    def test_progress_merges_tasks_mastery_streak_and_rejects_bad_values(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            with self.assertLogs('backend.study', level='WARNING') as logs:
                applied = apply_study_ops(root, [
                    {'op': 'progress', 'week': '2026-W51', 'streak': 3,
                     'tasks': [{'date': '2026-12-14', 'topic': '一元一次方程', 'status': 'done', 'score': 85},
                               {'date': '2026-12-15', 'topic': '分配律', 'status': 'todo'}],
                     'mastery': {'一元一次方程': 0.8, '分配律': 0.4}},
                    {'op': 'progress', 'streak': 4,
                     'tasks': [{'date': '2026-12-15', 'topic': '分配律', 'status': 'done', 'score': 92}],
                     'mastery': {'分配律': 0.7}},
                    {'op': 'progress', 'streak': 10_001},
                    {'op': 'progress', 'streak': True},
                    {'op': 'progress', 'week': 'W51'},
                    {'op': 'progress', 'tasks': [{'date': '2026/12/15', 'topic': 'x', 'status': 'todo'}]},
                    {'op': 'progress', 'tasks': [{'date': '2026-12-15', 'topic': 'x', 'status': 'later'}]},
                    {'op': 'progress', 'tasks': [{'date': '2026-12-15', 'topic': 'x', 'status': 'todo',
                                                  'score': 101}]},
                    {'op': 'progress', 'mastery': {'分配律': 1.5}},
                    {'op': 'progress', 'mastery': {'': 0.5}},
                    {'op': 'progress', 'unknown': 1},
                ])
            self.assertEqual(len(logs.output), 9)
            self.assertEqual(applied, ['progress', 'progress'])
            progress_file = archive_root(root) / 'progress' / 'progress.json'
            data = json.loads(progress_file.read_text(encoding='utf-8'))
            self.assertEqual(data['week'], '2026-W51')
            self.assertEqual(data['streak'], 4)
            self.assertEqual(data['tasks'], [
                {'date': '2026-12-14', 'topic': '一元一次方程', 'status': 'done', 'score': 85},
                {'date': '2026-12-15', 'topic': '分配律', 'status': 'done', 'score': 92}])
            self.assertEqual(data['mastery'], {'一元一次方程': 0.8, '分配律': 0.7})
            # Exceeding the 400-task cap rejects the whole op instead of truncating silently.
            too_many = [{'date': '2026-12-01', 'topic': f'主题 {index}', 'status': 'todo'}
                        for index in range(400)]
            with self.assertLogs('backend.study', level='WARNING') as logs:
                self.assertEqual(apply_study_ops(root, [{'op': 'progress', 'tasks': too_many}]), [])
            self.assertEqual(len(logs.output), 1)
            self.assertEqual(len(json.loads(progress_file.read_text(encoding='utf-8'))['tasks']), 2)

    def test_mistakes_auto_ids_overwrite_review_and_markdown_files(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            base = archive_root(root)
            auto = {key: value for key, value in mistake_entry().items() if key != 'id'}
            with self.assertLogs('backend.study', level='WARNING') as logs:
                applied = apply_study_ops(root, [
                    {'op': 'mistake', 'entry': mistake_entry('001', analysis='## 解题思路\n\n移项要变号：`2x − 6`。')},
                    {'op': 'mistake', 'entry': {**auto, 'topic': '一元一次方程', 'question': '解 2x + 4 = 10',
                                                'my_answer': 'x = 2', 'correct_answer': 'x = 3',
                                                'error_type': '审题偏差'}},
                    {'op': 'mistake', 'entry': mistake_entry('bad', error_type='粗心')},
                    {'op': 'mistake', 'entry': mistake_entry('bad', stage=9)},
                    {'op': 'mistake', 'entry': mistake_entry('bad', date='2026/12/16')},
                    {'op': 'mistake', 'entry': mistake_entry('001', my_answer='2x − 6', correct_answer='2x − 6',
                                                             analysis='移项要变号：`2x − 6`。')},
                ])
            self.assertEqual(len(logs.output), 3)
            self.assertEqual(applied, ['mistake', 'mistake', 'mistake'])
            rows = read_archive(root)['mistakes']
            self.assertEqual([row['id'] for row in rows], ['001', '002'])
            self.assertEqual(rows[0]['my_answer'], '2x − 6')
            self.assertEqual((rows[0]['source'], rows[0]['analysis']),
                             ('学习教练', '移项要变号：`2x − 6`。'))
            self.assertEqual((rows[1]['topic'], rows[1]['error_type'], rows[1]['stage']),
                             ('一元一次方程', '审题偏差', 1))
            # review only updates existing rows; its stage/date are validated.
            with self.assertLogs('backend.study', level='WARNING') as logs:
                applied = apply_study_ops(root, [
                    {'op': 'review', 'id': '001', 'stage': 2, 'next_review': '2026-12-19'},
                    {'op': 'review', 'id': '999', 'stage': 2, 'next_review': '2026-12-19'},
                    {'op': 'review', 'id': '002', 'stage': 2, 'next_review': 'bad-date'},
                    {'op': 'review', 'id': '002', 'stage': -1, 'next_review': '2026-12-19'},
                ])
            self.assertEqual(len(logs.output), 3)
            self.assertEqual(applied, ['review'])
            row = read_archive(root)['mistakes'][0]
            self.assertEqual((row['stage'], row['next_review']), (2, '2026-12-19'))
            # Non-numeric ids are allowed and do not disturb the numeric auto-numbering.
            self.assertEqual(apply_study_ops(root, [{'op': 'mistake', 'entry': mistake_entry('keep-1')}]),
                             ['mistake'])
            self.assertEqual(apply_study_ops(root, [{'op': 'mistake', 'entry': auto}]), ['mistake'])
            self.assertEqual([row['id'] for row in read_archive(root)['mistakes']],
                             ['001', '002', '003', 'keep-1'])
            mistake_dir = base / 'mistakes'
            self.assertFalse((mistake_dir / 'mistakes.csv').exists())
            self.assertEqual(sorted(path.name for path in mistake_dir.iterdir()),
                             ['001.md', '002.md', '003.md', 'keep-1.md'])
            text = (mistake_dir / '001.md').read_text(encoding='utf-8')
            self.assertTrue(text.startswith('---\nid: "001"\n'))
            self.assertIn('date: "2026-12-16"\n', text)
            self.assertIn('my_answer: "2x − 6"\n', text)
            self.assertIn('stage: 2\n', text)
            self.assertIn('next_review: "2026-12-19"\n', text)
            self.assertIn('source: "学习教练"\n', text)
            self.assertIn('analysis: "移项要变号：`2x − 6`。"\n---\n\n', text)
            self.assertIn('# 错题 001', text)
            self.assertIn('## 题目\n\n展开 2(x − 3)', text)
            self.assertIn('## 我的作答\n\n2x − 6', text)
            self.assertIn('## 正确答案\n\n2x − 6', text)
            self.assertIn('## AI 解析\n\n移项要变号：`2x − 6`。', text)
            self.assertEqual([path.name for path in mistake_dir.iterdir() if path.suffix == '.tmp'], [])
            # The 500-row cap appends only while there is room.
            entries = [{'op': 'mistake', 'entry': mistake_entry(f'm{index:03d}', topic=f'知识点 {index}')}
                       for index in range(500)]
            with self.assertLogs('backend.study', level='WARNING') as logs:
                for start in range(0, 500, 20):
                    apply_study_ops(root, entries[start:start + 20])
            self.assertEqual(len(logs.output), 4)
            ids = [row['id'] for row in read_archive(root)['mistakes']]
            self.assertEqual(len(ids), 500)
            self.assertIn('m495', ids)
            self.assertNotIn('m496', ids)
            self.assertEqual(len(list(mistake_dir.glob('*.md'))), 500)

    def test_grade_mistakes_are_archived_as_separate_markdown_files(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            grade = Grade(score=82, topics=['一元一次方程', '分配律'],
                          mistakes=['第 1 题：移项没有变号。\n\n订正：2x − 6。', '第 2 题：除以负数未变号。'])
            when = datetime(2026, 12, 22, 10, 30)
            ids = record_grade_mistakes(root, 1, grade, when=when)
            self.assertEqual(ids, ['001', '002'])
            archive = read_archive(root)
            self.assertEqual([row['id'] for row in archive['mistakes']], ['001', '002'])
            first = archive['mistakes'][0]
            self.assertEqual(first['date'], '2026-12-22')
            self.assertEqual(first['next_review'], '2026-12-23')
            self.assertEqual(first['topic'], '一元一次方程、分配律')
            self.assertEqual(first['source'], '作业点评')
            self.assertEqual(first['stage'], 1)
            self.assertEqual(first['question'], grade.mistakes[0])
            self.assertEqual(first['analysis'], grade.mistakes[0])
            self.assertEqual((first['my_answer'], first['correct_answer'], first['error_type']), ('', '', ''))
            self.assertIn('## 错题与 AI 解析\n\n第 1 题：移项没有变号。\n\n订正：2x − 6。', first['markdown'])
            mistake_dir = archive_root(root) / 'mistakes'
            second = (mistake_dir / '002.md').read_text(encoding='utf-8')
            self.assertTrue(second.startswith('---\nid: "002"\n'))
            self.assertIn('source: "作业点评"\n', second)
            self.assertIn('analysis: "第 2 题：除以负数未变号。"\n', second)
            # Each reviewed round gets fresh IDs; no CSV or other file is created.
            more = record_grade_mistakes(root, 2, Grade(score=70, topics=['分配律'], mistakes=['第三题：漏乘括号。']),
                                         when=when)
            self.assertEqual(more, ['003'])
            self.assertEqual([row['id'] for row in read_archive(root)['mistakes']], ['001', '002', '003'])
            self.assertEqual(sorted(path.name for path in mistake_dir.iterdir()),
                             ['001.md', '002.md', '003.md'])
            # Invalid round numbers and empty mistake lists write nothing.
            self.assertEqual(record_grade_mistakes(root, 0, grade, when=when), [])
            self.assertEqual(record_grade_mistakes(root, 3, Grade(score=99, topics=['分配律'], mistakes=[]),
                                                   when=when), [])
            self.assertEqual(len(list(mistake_dir.iterdir())), 3)
            # Auto-numbering continues after the largest existing numeric filename.
            self.assertEqual(record_grade_mistakes(root, 4, grade, when=when), ['004', '005'])

    def test_reports_are_limited_to_twelve_newest_weeks(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            base = archive_root(root)
            ops = [{'op': 'report', 'week': f'2026-W{index:02d}', 'markdown': f'# 周报 {index}\n\n内容 {index}'}
                   for index in range(1, 14)]
            ops.append({'op': 'report', 'week': '2026-51', 'markdown': '坏周次'})
            ops.append({'op': 'report', 'week': '2027-W01', 'markdown': ''})
            with self.assertLogs('backend.study', level='WARNING') as logs:
                applied = apply_study_ops(root, ops)
            self.assertEqual(len(logs.output), 2)
            self.assertEqual(len(applied), 13)
            self.assertEqual(sorted(path.stem for path in (base / 'reports').glob('*.md')),
                             [f'2026-W{index:02d}' for index in range(2, 14)])
            archive = read_archive(root)
            self.assertEqual([item['week'] for item in archive['reports']],
                             [f'2026-W{index:02d}' for index in range(13, 1, -1)])
            self.assertEqual(archive['reports'][0]['markdown'], '# 周报 13\n\n内容 13\n')

    def test_archive_defaults_tolerates_damaged_files_and_reports_errors(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            empty = read_archive(root)
            self.assertEqual((empty['profile'], empty['plan'], empty['updatedAt']), ('', '', ''))
            self.assertEqual(empty['progress'], {'week': '', 'streak': 0, 'tasks': [], 'mastery': {}})
            self.assertEqual((empty['mistakes'], empty['reports']), ([], []))
            self.assertEqual(empty['skill']['name'], 'study-coach')
            base = archive_root(root)
            base.mkdir(parents=True)
            (base / 'profile.md').write_text('# 画像\n', encoding='utf-8')
            (base / 'progress').mkdir()
            (base / 'progress' / 'progress.json').write_text('{broken json', encoding='utf-8')
            (base / 'mistakes').mkdir()
            (base / 'mistakes' / 'mistakes.csv').write_text(
                '\ufeffid,date,topic,question,my_answer,correct_answer,error_type,stage,next_review\n'
                '001,2026-12-16,分配律,题,答,解,计算失误,1,2026-12-17\n'
                'bad,row\n'
                'oops,2026-12-16,缺列\n', encoding='utf-8')
            (base / 'reports').mkdir()
            (base / 'reports' / '2026-W50.md').write_text('周报 50', encoding='utf-8')
            (base / 'reports' / 'notes.md').write_text('忽略', encoding='utf-8')
            archive = read_archive(root)
            self.assertEqual(archive['profile'], '# 画像\n')
            self.assertEqual(archive['progress'], {'week': '', 'streak': 0, 'tasks': [], 'mastery': {}})
            self.assertEqual(len(archive['mistakes']), 1)
            self.assertEqual([item['week'] for item in archive['reports']], ['2026-W50'])
            self.assertRegex(archive['updatedAt'], r'^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}$')
            # Read failures surface as a fixed, user-safe error; a missing skill is reported separately.
            with patch.object(study, '_read_mistakes', side_effect=StudyError(ERR_READ)):
                with self.assertRaises(StudyError) as caught:
                    read_archive(root)
            self.assertEqual(str(caught.exception), ERR_READ)
            with patch.object(study, 'DEFAULT_SKILL_PATH', root / 'missing.md'):
                with self.assertRaises(StudyError) as caught:
                    read_archive(root)
            self.assertEqual(str(caught.exception), ERR_SKILL)

    def test_coach_prompt_contains_skill_protocol_and_archive_snapshot(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            prompt = build_coach_prompt(root)
            self.assertIn('## 学习方法论 Skill（study-coach）', prompt)
            self.assertIn('名称：study-coach', prompt)
            self.assertIn('## 七步流程', prompt)
            self.assertIn('直接答疑优先', prompt)
            self.assertIn('不因提问次数调整掌握度', prompt)
            self.assertIn('隐藏的学习档案协议', prompt)
            self.assertIn('FINEDU_STUDY: {"op": "..."}', prompt)
            self.assertIn('## 当前学习档案（读取自工作区文件）', prompt)
            for heading in ('### profile.md', '### plan/plan.md', '### progress/progress.json',
                            '### mistakes/<id>.md（每道错题）', '### reports/（周报周次）'):
                self.assertIn(heading, prompt)
            self.assertIn('（尚无）', prompt)
            apply_study_ops(root, [
                {'op': 'profile', 'markdown': '# 画像\n目标：90 分'},
                {'op': 'plan', 'markdown': '# 周计划\n周一：方程'},
                {'op': 'progress', 'week': '2026-W51', 'streak': 2,
                 'tasks': [{'date': '2026-12-16', 'topic': '方程', 'status': 'doing'}], 'mastery': {'方程': 0.6}},
                {'op': 'mistake', 'entry': mistake_entry('001', analysis='移项要变号。')},
                {'op': 'report', 'week': '2026-W50', 'markdown': '# 周报 50'},
            ])
            prompt = build_coach_prompt(root)
            for text in ('目标：90 分', '周一：方程', '2026-W51', '方程', '分配律', '展开 2(x − 3)',
                         '我的作答: 2x − 3', '正确答案: 2x − 6', '错因: 计算失误', 'stage 1',
                         '下次复习 2026-12-17', 'AI解析: 移项要变号。', '2026-W50'):
                self.assertIn(text, prompt)
            # Oversized archive text is clipped at the documented limits.
            apply_study_ops(root, [{'op': 'profile', 'markdown': '长' * 20_000}])
            clipped = build_coach_prompt(root)
            self.assertIn(TRUNCATED, clipped)
            self.assertNotIn('长' * (PROMPT_PROFILE + 1), clipped)
            # A broken skill or archive never blocks the coach: fixed fallback lines are used instead.
            with patch.object(study, 'DEFAULT_SKILL_PATH', root / 'missing.md'):
                broken = build_coach_prompt(root)
            self.assertIn('（学习方法论暂时不可用；请按通用学习教练原则执行。）', broken)
            with patch.object(study, '_read_archive_data', side_effect=OSError('disk gone')):
                unreadable = build_coach_prompt(root)
            self.assertIn('（无法读取学习档案）', unreadable)

    def test_concurrent_study_ops_do_not_lose_updates(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            real_write = study._write_atomic
            state_lock = threading.Lock()
            overlap = peak = 0

            def slow_write(path, text):
                nonlocal overlap, peak
                with state_lock:
                    overlap += 1
                    peak = max(peak, overlap)
                try:
                    time.sleep(0.01)
                    real_write(path, text)
                finally:
                    with state_lock:
                        overlap -= 1

            auto_entry = {key: value for key, value in mistake_entry().items() if key != 'id'}

            def coach(index):
                return apply_study_ops(root, [
                    {'op': 'progress', 'streak': index + 1,
                     'tasks': [{'date': '2026-12-16', 'topic': f'知识点 {index}', 'status': 'done'}],
                     'mastery': {f'知识点 {index}': 0.5}},
                    {'op': 'mistake', 'entry': {**auto_entry, 'topic': f'错题 {index}'}},
                    {'op': 'report', 'week': f'2026-W{index + 1:02d}', 'markdown': f'# 周报 {index}'},
                ])

            with patch.object(study, '_write_atomic', side_effect=slow_write):
                with ThreadPoolExecutor(max_workers=6) as pool:
                    results = list(pool.map(coach, range(6)))

            archive = read_archive(root)
            self.assertEqual(peak, 1, 'archive writes overlapped')
            self.assertEqual([len(result) for result in results], [3] * 6)
            self.assertEqual(sorted(task['topic'] for task in archive['progress']['tasks']),
                             sorted(f'知识点 {index}' for index in range(6)))
            self.assertEqual(sorted(archive['progress']['mastery']),
                             sorted(f'知识点 {index}' for index in range(6)))
            self.assertEqual(sorted(row['id'] for row in archive['mistakes']),
                             [f'{index:03d}' for index in range(1, 7)])
            self.assertEqual(sorted(report['week'] for report in archive['reports']),
                             [f'2026-W{index + 1:02d}' for index in range(6)])


class StudyApiTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        self.calls = []
        self.answers = []

        async def provider(request):
            if request.url.path == '/models':
                return httpx.Response(200, json={'data': [{
                    'id': 'mock', 'input_modalities': ['text'], 'output_modalities': ['text']}]})
            self.calls.append(json.loads(request.content))
            text = self.answers.pop(0) if self.answers else '好的'
            return httpx.Response(200, json={'choices': [{'finish_reason': 'stop',
                                                          'message': {'content': text, 'reasoning_content': 'x'}}]})

        api = create_app('test', Vault(self.root / 'test.dpapi'), httpx.MockTransport(provider),
                         AccountStore(self.root / 'account.sqlite3'))
        self.lifespan = api.router.lifespan_context(api)
        await self.lifespan.__aenter__()
        self.client = httpx.AsyncClient(base_url='http://test', transport=httpx.ASGITransport(app=api),
                                        headers={'X-FinEdu-Session': 'test'})

    async def asyncTearDown(self):
        await self.client.aclose()
        await self.lifespan.__aexit__(None, None, None)

    async def login(self, name):
        with patch.dict(os.environ, {SECRET_ENV: 'sk-unit-test-only'}):
            response = await self.client.post('/auth/login?username=' + name,
                                              content=dpapi(name.encode('utf-16-le'), decrypt=False))
        self.client.headers['X-FinEdu-Auth'] = response.json()['token']
        await self.client.get('/models')

    async def run_job(self, mode, *, prompt='问题', answer=None, **extra):
        if answer is not None:
            self.answers.append(answer)
        response = await self.client.post('/jobs', json=dict(
            mode=mode, prompt=prompt, model='mock', effort='none', confirmSend=mode == 'coach', **extra))
        self.assertEqual(response.status_code, 202, response.text)
        path = '/jobs/' + response.json()['id']
        for _ in range(250):
            job = (await self.client.get(path)).json()
            if job['state'] == 'completed':
                return job
            self.assertNotEqual(job['state'], 'failed', job)
            await asyncio.sleep(.01)
        self.fail('Job timeout')

    async def test_history_is_only_accepted_for_multi_turn_modes(self):
        await self.login('student')
        history = [{'role': 'user', 'content': '上一轮内容'},
                   {'role': 'assistant', 'content': '上一轮回答'}]
        for mode in ('lesson', 'quiz', 'review'):
            response = await self.client.post('/jobs', json={
                'mode': mode, 'prompt': '问题', 'model': 'mock', 'effort': 'none', 'history': history})
            self.assertEqual((response.status_code, response.json()['detail']),
                             (422, '请检查任务类型、输入长度、对话历史及所选模型参数。'), mode)
        self.assertEqual(self.calls, [])
        accepted = await self.run_job('quiz', prompt='问题', answer='回答', history=[])
        self.assertEqual(accepted['answer'], '回答')
        for mode in ('tutor', 'coach'):
            job = await self.run_job(mode, prompt='继续', answer='回答', history=history)
            self.assertEqual(job['answer'], '回答')
            messages = self.calls[-1]['messages']
            if mode == 'tutor':
                self.assertIn('耐心的学科导师', messages[0]['content'])
                self.assertNotIn('备课讨论伙伴', messages[0]['content'])
            self.assertEqual([message['content'] for message in messages[1:]],
                             ['上一轮内容', '上一轮回答', '继续'])

    async def test_workflow_sequential_read_only_and_bounded(self):
        await self.login('student')
        self.answers.extend([
            'FINEDU_DELEGATE: [{"role":"diagnose","task":"检查易错点"},{"role":"plan","task":"安排十分钟","dependsOn":[1]},'
            '{"role":"practice","task":"给两道题","dependsOn":[1,2]}]',
            '先验证分配律 sk-unit-test-only\nFINEDU_STUDY: {"op":"profile","markdown":"不能写"}\n'
            'FINEDU_MEMORY: {"kind":"goal","content":"不记忆"}\nFINEDU_GRADE: {}',
            '练习十分钟' + '。' * 1500, '先做两题',
            '教练建议\nFINEDU_STUDY: {"op":"plan","markdown":"确认后的计划"}'])
        history = [{'role': 'user', 'content': '一次方程'}]
        roles = ['diagnose', 'plan', 'practice']
        job = await self.run_job('coach', workflow=True, history=history)
        self.assertEqual(job['answer'], '教练建议')
        self.assertEqual([s['role'] for s in job['steps']], ['main'] + roles + ['summary'])
        self.assertTrue(all(s['state'] == 'completed' for s in job['steps']))
        self.assertEqual(job['steps'][1]['result'], '先验证分配律 [已隐藏]')
        self.assertLess(len(job['steps'][2]['result']), 1250)
        self.assertEqual(job['steps'][-1]['result'], '')
        self.assertEqual(len(self.calls), 5)
        for i, call in enumerate(self.calls):
            messages = call['messages']
            self.assertEqual(messages[1], history[0])
            self.assertEqual(call['model'], 'mock')
            self.assertEqual(call['thinking'], {'type': 'disabled'})
            self.assertNotIn('sk-unit-test-only', str(messages))
            self.assertNotIn('FINEDU_', messages[-1]['content'])
            self.assertEqual('当前学习档案' in messages[0]['content'], i in (0, 4))
            self.assertEqual('FINEDU_DELEGATE:' in messages[0]['content'], i == 0)
            if i in (1, 2, 3):
                self.assertIn(job['steps'][i]['task'], messages[-1]['content'])
            for prior in job['steps'][1:i]:
                self.assertIn(prior['result'], messages[-1]['content'])
        self.assertEqual((await self.client.get('/study/archive')).json()['plan'], '')
        self.assertEqual((await self.client.post(f"/jobs/{job['id']}/archive/approve")).status_code, 200)
        archive = (await self.client.get('/study/archive')).json()
        self.assertEqual((archive['profile'], archive['plan'].strip()), ('', '确认后的计划'))
        self.assertEqual((await self.client.get('/workspace/memories')).json()['total'], 0)
        plain = await self.run_job('coach', answer='普通回答')
        self.assertNotIn('steps', plain)
        self.assertEqual(len(self.calls), 6)
        self.assertEqual(self.calls[-1]['messages'][-1]['content'], '问题')

    async def test_workflow_validation_and_owner(self):
        await self.login('student')
        data = dict(prompt='测试', model='mock', effort='none')
        for mode, roles in [('coach', ['plan']), ('quiz', True), ('lesson', 'true'), ('review', True)]:
            response = await self.client.post('/jobs', json=dict(data, mode=mode, workflow=roles))
            self.assertEqual(response.status_code, 422)
        self.assertEqual(self.calls, [])
        job = await self.run_job('coach', workflow=True)
        self.assertEqual([s['role'] for s in job['steps']], ['main'])
        self.assertEqual(len(self.calls), 1)
        await self.login('teacher')
        path = '/jobs/' + job['id']
        self.assertEqual((await self.client.get(path)).status_code, 404)
        self.assertEqual((await self.client.delete(path)).status_code, 404)
        response = await self.client.post('/jobs', json=dict(data, mode='coach', workflow=True))
        self.assertEqual(response.status_code, 403)
        self.answers.extend(['FINEDU_DELEGATE: [{"role":"practice","task":"设计一道题"}]', '例题', '汇总'])
        tutor = await self.run_job('tutor', workflow=True)
        self.assertEqual(tutor['answer'], '汇总')
        self.assertEqual(tutor['steps'][1]['task'], '设计一道题')
        for call in (self.calls[-3], self.calls[-1]):
            self.assertIn('教师的备课讨论伙伴', call['messages'][0]['content'])
        self.assertNotIn('当前学习档案', str(self.calls[1:]))

    async def test_teacher_lesson_workflow_is_one_shot_and_owner_only(self):
        await self.login('teacher')
        data = dict(mode='lesson', prompt='高一概率，45 分钟', model='mock', effort='none', workflow=True)
        response = await self.client.post('/jobs', json=dict(data, history=[{'role': 'user', 'content': '旧课'}]))
        self.assertEqual(response.status_code, 422)
        self.assertEqual(self.calls, [])
        self.answers.extend([
            'FINEDU_DELEGATE: [{"role":"活动","task":"设计导入"},{"role":"评价","task":"设计出口题"},'
            '{"role":"复核","task":"核对目标","dependsOn":[1,2]}]',
            '抽签活动', '出口题', '目标一致', '完整教案\nFINEDU_STUDY: {}\nFINEDU_MEMORY: {}'])
        job = await self.run_job('lesson', prompt=data['prompt'], workflow=True)
        self.assertEqual(job['answer'], '完整教案')
        self.assertEqual([s['role'] for s in job['steps']], ['main', '活动', '评价', '复核', 'summary'])
        self.assertEqual(job['steps'][3]['dependsOn'], [1, 2])
        self.assertEqual(len(self.calls), 5)
        for call in self.calls:
            system, user = call['messages']
            self.assertIn(data['prompt'], user['content'])
            self.assertNotIn('这是多轮对话', system['content'])
            self.assertNotIn('当前学习档案', system['content'])
            self.assertNotIn('学习记忆规则', system['content'])
        self.assertIn('课程设计师', system['content'])
        self.assertIn('教师备课要求', user['content'])
        self.assertIn('目标一致', user['content'])
        direct = await self.run_job('lesson', workflow=True, answer='简案')
        self.assertEqual([s['role'] for s in direct['steps']], ['main'])
        plain = await self.run_job('lesson', answer='普通教案')
        self.assertNotIn('steps', plain)
        self.assertEqual(len(self.calls), 7)
        await self.login('student')
        self.assertEqual((await self.client.post('/jobs', json=data)).status_code, 403)
        self.assertEqual(len(self.calls), 7)
        path = '/jobs/' + job['id']
        self.assertEqual((await self.client.get(path)).status_code, 404)
        self.assertEqual((await self.client.delete(path)).status_code, 404)

    async def test_eight_dynamic_agents_preserve_same_role_results(self):
        await self.login('student')
        roles = ['反例构造', '反例构造', '几何证明', '代数验证', 'coach', 'review', 'progress', '边界核对']
        assignments = [dict(role=role, task=f'检查第{i}种情况') for i, role in enumerate(roles)]
        results = [f'检验结果{i}' for i in range(8)]
        self.answers.extend(['FINEDU_DELEGATE: ' + json.dumps(assignments), *results, '综合结论'])
        job = await self.run_job('tutor', workflow=True)
        self.assertEqual(job['answer'], '综合结论')
        self.assertEqual(len(self.calls), 10)
        self.assertEqual([s['role'] for s in job['steps']], ['main', *roles, 'summary'])
        self.assertEqual([s['result'] for s in job['steps'][1:-1]], results)
        for call, assignment in zip(self.calls[1:-1], assignments, strict=True):
            messages = call['messages']
            self.assertIn('只读子代理', messages[0]['content'])
            self.assertNotIn('FINEDU_', messages[0]['content'])
            self.assertIn(json.dumps(assignment, ensure_ascii=False), messages[-1]['content'])
        summary = self.calls[-1]['messages'][-1]['content']
        notes = [dict(item, result=result) for item, result in zip(assignments, results, strict=True)]
        self.assertIn(json.dumps(notes, ensure_ascii=False), summary)

    async def test_ninth_agent_rejected_before_any_child_call(self):
        await self.login('student')
        self.answers.append('FINEDU_DELEGATE: ' + json.dumps(
            [dict(role='核对', task=f'任务{i}') for i in range(9)]))
        response = await self.client.post('/jobs', json=dict(mode='coach', prompt='测试', model='mock',
                                                            effort='none', workflow=True, confirmSend=True))
        path = '/jobs/' + response.json()['id']
        async with asyncio.timeout(5):
            while (job := (await self.client.get(path)).json())['state'] in ('queued', 'running'):
                await asyncio.sleep(.01)
        self.assertEqual(job['state'], 'failed')
        self.assertEqual([s['role'] for s in job['steps']], ['main'])
        self.assertEqual(len(self.calls), 1)

    def test_bad_delegations_do_not_start_specialists(self):
        for invalid in ['[]', 'not-json', '[{"role":"main","task":"test"}]',
                        '[{"role":"plan","task":" "}]', '[{"role":"practice","task":"FINEDU_STUDY:"}]',
                        '[{"role":" summary ","task":"a"}]', '[{"role":"  ","task":"a"}]',
                        '[{"role":"FINEDU_MEMORY:","task":"a"}]', '[{"role":"a\\nb","task":"a"}]',
                        json.dumps([dict(role='长' * 33, task='a')]),
                        '[{"role":"diagnose","task":"a","file":"x"}]']:
            with self.assertRaises(agent_module.AgentError):
                agent_module.parse_delegation('FINEDU_DELEGATE: ' + invalid)

    async def test_workflow_failure_stops_following_calls(self):
        await self.login('student')
        self.answers.extend(['FINEDU_DELEGATE: [{"role":"plan","task":"制定计划"},{"role":"diagnose","task":"校验","dependsOn":[1]}]',
                             '建议', 'FINEDU_STUDY: {"op":"profile","markdown":"不能写"}'])
        response = await self.client.post('/jobs', json=dict(mode='coach', prompt='测试', model='mock',
                                          effort='none', workflow=True, confirmSend=True))
        path = '/jobs/' + response.json()['id']
        async with asyncio.timeout(5):
            while (job := (await self.client.get(path)).json())['state'] in ('queued', 'running'):
                await asyncio.sleep(.01)
        self.assertEqual(job['state'], 'failed')
        self.assertEqual([s['state'] for s in job['steps']], ['completed', 'completed', 'failed', 'skipped'])
        self.assertEqual(len(self.calls), 3)
        self.assertNotIn('不能写', str(job))
        self.assertEqual((await self.client.get('/study/archive')).json()['profile'], '')

    async def test_workflow_cancel_and_timeout_share_parent_slot(self):
        started = asyncio.Event()
        async def blocked(request):
            if 'FINEDU_DELEGATE:' in json.loads(request.content)['messages'][0]['content']:
                return httpx.Response(200, json={'choices': [{'message': {'content':
                    'FINEDU_DELEGATE: [{"role":"plan","task":"计划"}]'}}]})
            started.set()
            await asyncio.Event().wait()

        async with httpx.AsyncClient(transport=httpx.MockTransport(blocked)) as client:
            scheduler = agent_module.Scheduler(client, parallel=1, waiting=1, timeout=5)
            def submit():
                return scheduler.submit(b'sk-unit-test-only', 'coach', '测试',
                                        agent_module.Generation('mock', 'none', None),
                                        owner='student', workflow=True)
            active = submit()
            await asyncio.wait_for(started.wait(), 1)
            queued = submit()
            with self.assertRaises(asyncio.QueueFull):
                submit()
            self.assertEqual([s.state for s in active.steps], ['completed', 'running', 'queued'])
            await scheduler.cancel(queued)
            await scheduler.cancel(active)
            for job in (active, queued):
                self.assertEqual(job.state, 'cancelled')
                self.assertTrue(all(s.state in ('completed', 'cancelled') for s in job.steps))
                self.assertEqual(job.steps[-1].state, 'cancelled')
            scheduler.timeout = .03
            expired = submit()
            await asyncio.wait_for(expired.task, 1)
            self.assertEqual([s.state for s in expired.steps], ['completed', 'failed', 'skipped'])
            self.assertIn('超时', expired.error)

    async def test_coach_consent_and_approval_boundaries(self):
        await self.login('student')
        data = dict(mode='coach', prompt='周复盘', model='mock', effort='none')
        self.assertEqual((await self.client.post('/jobs', json=data)).status_code, 409)
        self.assertEqual((await self.client.post('/jobs', json=dict(data, confirmSend='true'))).status_code, 422)
        self.assertFalse(self.calls)
        answer = '请确认\nFINEDU_STUDY: {"op":"report","week":"2026-W51","markdown":"草案"}'
        job = await self.run_job('coach', answer=answer)
        path = f"/jobs/{job['id']}/archive/"
        self.assertEqual(job['drafts'], [dict(kind='report', week='2026-W51', text='草案')])
        await self.login('teacher')
        self.assertEqual((await self.client.post(path + 'approve')).status_code, 403)
        await self.login('student')
        self.assertEqual((await self.client.post(path + 'reject')).status_code, 200)
        self.assertEqual((await self.client.post(path + 'approve')).status_code, 409)
        self.assertEqual((await self.client.get('/study/archive')).json()['reports'], [])
        job = await self.run_job('coach', answer=answer)
        path = f"/jobs/{job['id']}/archive/approve"
        results = await asyncio.gather(self.client.post(path), self.client.post(path))
        self.assertEqual(sorted(r.status_code for r in results), [200, 409])
        self.assertEqual((await self.client.get('/study/archive')).json()['reports'][0]['markdown'].strip(), '草案')

    async def test_coach_job_updates_archive_and_strips_markers(self):
        await self.login('student')
        marker = 'FINEDU_STUDY:'
        answer = ('已建立画像并把第 1 题记入错题本，下次复习 2026-12-18。\n\n'
                  + marker + json.dumps({'op': 'profile', 'markdown': '# 学习画像\n\n目标：期末 90 分'},
                                        ensure_ascii=False) + '\n'
                  + marker + json.dumps({'op': 'plan', 'markdown': '# 第 1 周计划\n\n- 12-17：分配律 3 题'},
                                        ensure_ascii=False) + '\n'
                  + marker + json.dumps({'op': 'progress', 'week': '2026-W51', 'streak': 1,
                                         'tasks': [{'date': '2026-12-17', 'topic': '分配律', 'status': 'todo'}],
                                         'mastery': {'分配律': 0.4}}, ensure_ascii=False) + '\n'
                  + marker + json.dumps({'op': 'mistake', 'entry': mistake_entry('001',
                                                                                 next_review='2026-12-18')},
                                        ensure_ascii=False) + '\n'
                  + marker + json.dumps({'op': 'review', 'id': '001', 'stage': 2,
                                         'next_review': '2026-12-20'}, ensure_ascii=False))
        job = await self.run_job('coach', prompt='【目标诊断】我想提高方程计算', answer=answer)
        self.assertEqual(job['answer'], '已建立画像并把第 1 题记入错题本，下次复习 2026-12-18。')
        self.assertNotIn('FINEDU_STUDY', json.dumps(job, ensure_ascii=False))
        system = self.calls[-1]['messages'][0]['content']
        self.assertIn('学习方法论 Skill（study-coach）', system)
        self.assertIn('隐藏的学习档案协议', system)
        self.assertIn('## 当前学习档案（读取自工作区文件）', system)
        self.assertIn('这是多轮对话', system)
        self.assertNotIn('学习记忆规则', system)
        before = (await self.client.get('/study/archive')).json()
        self.assertEqual((before['profile'], before['plan']), ('', ''))
        self.assertEqual(len(before['mistakes']), 1)
        self.assertEqual((await self.client.post(f"/jobs/{job['id']}/archive/approve")).status_code, 200)
        archive = (await self.client.get('/study/archive')).json()
        self.assertEqual(archive['profile'], '# 学习画像\n\n目标：期末 90 分\n')
        self.assertEqual(archive['plan'], '# 第 1 周计划\n\n- 12-17：分配律 3 题\n')
        self.assertEqual(archive['progress'], {
            'week': '2026-W51', 'streak': 1,
            'tasks': [{'date': '2026-12-17', 'topic': '分配律', 'status': 'todo'}],
            'mastery': {'分配律': 0.4}})
        self.assertEqual(len(archive['mistakes']), 1)
        mistake = archive['mistakes'][0]
        self.assertEqual((mistake['id'], mistake['stage'], mistake['next_review']), ('001', 2, '2026-12-20'))
        self.assertEqual(archive['reports'], [])
        self.assertEqual(archive['skill']['name'], 'study-coach')
        self.assertRegex(archive['updatedAt'], r'^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}$')
        # The archive lands on disk as real workspace files under workspaces/student/study-coach.
        base = archive_root(self.root)
        self.assertTrue((base / 'profile.md').is_file())
        self.assertTrue((base / 'plan' / 'plan.md').is_file())
        self.assertTrue((base / 'progress' / 'progress.json').is_file())
        self.assertTrue((base / 'mistakes' / '001.md').is_file())
        self.assertFalse((base / 'mistakes' / 'mistakes.csv').exists())
        mistake_text = (base / 'mistakes' / '001.md').read_text(encoding='utf-8')
        self.assertIn('# 错题 001', mistake_text)
        self.assertIn('- 复习安排：第 2 阶段 · 下次复习 2026-12-20', mistake_text)
        # The next coach prompt is built from the updated archive.
        await self.run_job('coach', prompt='【周计划】给我第一周计划', answer='继续。')
        system = self.calls[-1]['messages'][0]['content']
        self.assertIn('目标：期末 90 分', system)
        self.assertIn('2026-W51', system)
        self.assertIn('分配律', system)
        self.assertIn('下次复习 2026-12-20', system)

    async def test_ai_review_archives_each_mistake_as_markdown(self):
        await self.login('student')
        grade = {'score': 85, 'topics': ['一元一次方程', '分配律'],
                 'mistakes': ['第 1 题：2x + 4 = 10 移项符号写错，正确应为 x = 3。',
                              '第 2 题：去括号时漏乘，正确应为 2x − 6。']}
        answer = ('**批改完成**\n\n第 1 题移项时变号。第 2 题去括号漏乘。\n'
                  'FINEDU_GRADE: ' + json.dumps(grade, ensure_ascii=False))
        job = await self.run_job('review', prompt='原题和作答', answer=answer)
        self.assertEqual(job['state'], 'completed')
        self.assertNotIn('FINEDU_GRADE', job['answer'])
        archive = (await self.client.get('/study/archive')).json()
        self.assertEqual([row['id'] for row in archive['mistakes']], ['001', '002'])
        for row, text in zip(archive['mistakes'], grade['mistakes'], strict=True):
            self.assertEqual((row['question'], row['analysis'], row['source']), (text, text, '作业点评'))
            self.assertEqual(row['stage'], 1)
            self.assertIn(text, row['markdown'])
            self.assertNotIn('---', row['markdown'])
        base = archive_root(self.root) / 'mistakes'
        self.assertEqual(sorted(path.name for path in base.iterdir()), ['001.md', '002.md'])
        first = (base / '001.md').read_text(encoding='utf-8')
        self.assertTrue(first.startswith('---\nid: "001"\n'))
        self.assertIn('source: "作业点评"\n', first)
        self.assertIn('# 错题 001', first)
        self.assertIn('## 错题与 AI 解析\n\n' + grade['mistakes'][0], first)
        # The next archive read sees the auto-numbering; a non-review mode never archives.
        second_answer = ('批改完成。\nFINEDU_GRADE: ' + json.dumps(
            {'score': 70, 'topics': ['分配律'], 'mistakes': ['第 3 题：符号错误。']}, ensure_ascii=False))
        await self.run_job('tutor', prompt='普通问答', answer=second_answer)
        self.assertEqual(len((await self.client.get('/study/archive')).json()['mistakes']), 2)
        job = await self.run_job('review', prompt='第二轮', answer=second_answer)
        self.assertEqual(job['state'], 'completed')
        archive = (await self.client.get('/study/archive')).json()
        self.assertEqual([row['id'] for row in archive['mistakes']], ['001', '002', '003'])
        self.assertIn('第 3 题：符号错误。', (base / '003.md').read_text(encoding='utf-8'))
        # Archiving is best-effort: a failure does not change the answer, grade or job state.
        third_answer = ('正常回答。\nFINEDU_GRADE: ' + json.dumps(
            {'score': 90, 'topics': ['分配律'], 'mistakes': ['第 4 题：漏项。']}, ensure_ascii=False))
        with patch.object(agent_module, 'record_grade_mistakes', side_effect=OSError('disk gone')):
            with self.assertLogs('backend.agent', level='WARNING') as logs:
                job = await self.run_job('review', prompt='第三轮', answer=third_answer)
        self.assertEqual(job['state'], 'completed')
        self.assertTrue(job['answer'].startswith('**本次成绩：90 / 100**'))
        self.assertTrue(any('Markdown' in line for line in logs.output))
        archive = (await self.client.get('/study/archive')).json()
        self.assertEqual([row['id'] for row in archive['mistakes']], ['001', '002', '003'])

    async def test_coach_is_student_only_and_archive_never_leaks(self):
        await self.login('teacher')
        response = await self.client.get('/study/archive')
        self.assertEqual((response.status_code, response.json()['detail']),
                         (403, '仅学生账户可访问学习工作区。'))
        response = await self.client.post('/jobs', json={'mode': 'coach', 'prompt': '诊断', 'model': 'mock',
                                                         'effort': 'none'})
        self.assertEqual((response.status_code, response.json()['detail']),
                         (403, '仅学生账户可使用学习教练。'))
        # Teacher's normal modes still work and never see the study-coach prompt.
        job = await self.run_job('tutor', prompt='问题', answer='回答')
        self.assertEqual(job['answer'], '回答')
        self.assertNotIn('学习方法论 Skill（study-coach）', self.calls[-1]['messages'][0]['content'])
        self.assertEqual(self.calls[-1]['messages'][-1]['content'], '问题')

    async def test_non_coach_modes_strip_and_ignore_study_ops(self):
        await self.login('student')
        marker = 'FINEDU_STUDY:'
        op = marker + json.dumps({'op': 'profile', 'markdown': '# 不该写入的画像'}, ensure_ascii=False)
        for mode in ('tutor', 'lesson', 'quiz', 'review'):
            before = (await self.client.get('/study/archive')).json()
            if mode == 'review':
                answer = ('批改完成。\nFINEDU_GRADE: {"score": 80, "topics": ["分配律"], "mistakes": []}\n' + op)
            else:
                answer = '正文回答。\n' + op
            job = await self.run_job(mode, prompt='问题', answer=answer)
            self.assertNotIn('FINEDU_STUDY', json.dumps(job, ensure_ascii=False))
            self.assertNotIn('不该写入的画像', job['answer'])
            self.assertIn('批改完成' if mode == 'review' else '正文回答', job['answer'])
            after = (await self.client.get('/study/archive')).json()
            self.assertEqual((after['profile'], after['plan']), (before['profile'], before['plan']))
            system = self.calls[-1]['messages'][0]['content']
            self.assertNotIn('学习方法论 Skill（study-coach）', system)
            self.assertNotIn('隐藏的学习档案协议', system)

    async def test_bad_ops_and_write_failures_never_break_the_job(self):
        await self.login('student')
        marker = 'FINEDU_STUDY:'
        answer = ('正文。\n'
                  + marker + '{bad json\n'
                  + marker + json.dumps({'op': 'profile', 'markdown': ''}, ensure_ascii=False) + '\n'
                  + marker + json.dumps({'op': 'hack', 'path': 'C:/x', 'markdown': 'x'}, ensure_ascii=False) + '\n'
                  + marker + json.dumps({'op': 'mistake', 'entry': {'id': '001', 'date': 'bad'}},
                                        ensure_ascii=False))
        with self.assertLogs('backend.study', level='WARNING') as logs:
            job = await self.run_job('coach', prompt='【目标诊断】', answer=answer)
        self.assertEqual(len(logs.output), 3)
        self.assertEqual((job['state'], job['answer']), ('completed', '正文。'))
        archive = (await self.client.get('/study/archive')).json()
        self.assertEqual((archive['profile'], archive['plan'], archive['mistakes']), ('', '', []))
        # A failing archive write is swallowed: the answer and job state stay intact.
        answer = '正文。\n' + marker + json.dumps({'op': 'profile', 'markdown': '# 画像'}, ensure_ascii=False)
        with patch.object(agent_module, 'stage_study_ops', side_effect=OSError('disk gone')):
            job = await self.run_job('coach', prompt='【目标诊断】', answer=answer)
        self.assertEqual((job['state'], job['answer']), ('completed', '正文。'))
        # A broken coach prompt builder degrades to the base coach role without failing the job.
        with patch.object(agent_module, 'build_coach_prompt', side_effect=OSError('disk gone')):
            job = await self.run_job('coach', prompt='【目标诊断】', answer='先做五道题。')
        self.assertEqual((job['state'], job['answer']), ('completed', '先做五道题。'))
        system = self.calls[-1]['messages'][0]['content']
        self.assertNotIn('学习方法论 Skill（study-coach）', system)
        self.assertIn('学习教练', system)
        # Archive read failure maps to 503 with a fixed message.
        with patch.object(api_module, 'read_archive', side_effect=StudyError(ERR_READ)):
            response = await self.client.get('/study/archive')
        self.assertEqual((response.status_code, response.json()['detail']),
                         (503, '无法读取学习档案，请检查本地数据。'))
