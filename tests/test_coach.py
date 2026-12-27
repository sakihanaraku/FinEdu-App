import json
import os
import tempfile
import unittest
from datetime import datetime, timedelta, timezone
from pathlib import Path
from unittest.mock import patch
from urllib.parse import quote

import httpx

from backend import learning_coach as lc
from backend import study
from backend.accounts import AccountStore
from backend.api import SECRET_ENV, create_app
from backend.vault import Vault, dpapi


def _dt(day: str, hour: int = 15) -> datetime:
    year, month, date_ = (int(part) for part in day.split('-'))
    return datetime(year, month, date_, hour, 0, tzinfo=timezone(timedelta(hours=8)))


def _seed(root: Path, day: str = '2026-12-24'):
    """A student who practised 一元二次方程 yesterday: strong at 配方法, weak at 负数移项."""
    study.apply_study_ops(root, [
        {'op': 'progress', 'week': '2026-W52', 'streak': 4, 'tasks': [
            {'date': day, 'topic': '一元二次方程', 'status': 'done', 'score': 72}],
         'mastery': {'配方法': 0.85, '负数移项': 0.35, '等式性质': 0.9, '移项': 0.8, '完全平方公式': 0.9,
                     '一元一次方程': 0.9, '因式分解': 0.8, '公式法': 0.7, '一元二次方程': 0.82}},
        {'op': 'mistake', 'entry': {
            'id': '001', 'date': day, 'topic': '负数移项', 'question': '解方程 2x - 3 = 5',
            'my_answer': '2x = 5 - 3', 'correct_answer': 'x = 4', 'error_type': '计算失误',
            'stage': 1, 'next_review': '2026-12-25'}},
        {'op': 'mistake', 'entry': {
            'id': '002', 'date': day, 'topic': '负数移项', 'question': '解方程 -2x + 7 = 1',
            'my_answer': '-2x = 1 + 7', 'correct_answer': 'x = 3', 'error_type': '计算失误',
            'stage': 1, 'next_review': '2026-12-25'}},
    ])


class CoachGraphTests(unittest.TestCase):
    def test_resolve_concept_aliases_and_unknown(self):
        self.assertEqual(lc.resolve_concept('负数移项'), '负数移项')
        self.assertEqual(lc.resolve_concept('移项要变号'), '移项')
        self.assertEqual(lc.resolve_concept('用配方法解一元二次方程'), '一元二次方程')
        self.assertEqual(lc.resolve_concept('自定义专题'), '自定义专题')
        self.assertEqual(lc.resolve_concept('  '), '')

    def test_graph_contains_prerequisites_and_trace_marks_weak_nodes(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            graph = lc.graph_view(root, '负数移项', now=_dt('2026-12-25'))
            ids = {node['id'] for node in graph['nodes']}
            self.assertIn('配方法', ids)
            self.assertIn('判别式', ids)
            edges = {(edge['from'], edge['to']) for edge in graph['edges']}
            self.assertIn(('移项', '负数移项'), edges)
            self.assertIn(('等式性质', '移项'), edges)
            trace = [(row['name'], row['relation'], row['ready']) for row in graph['trace']]
            self.assertEqual(trace[0][0], '等式性质')
            self.assertEqual(trace[-1][0], '负数移项')
            self.assertEqual(trace[-1][1], 'target')
            self.assertFalse(trace[-1][2])  # 掌握度 0.35 < 0.5
            self.assertIn('前置知识已具备', graph['advice'])
            # 缺失前置时建议先补前置。
            graph = lc.graph_view(root, '判别式', now=_dt('2026-12-25'))
            names = [row['name'] for row in graph['trace']]
            self.assertEqual(names[-1], '判别式')
            self.assertIn('公式法', names)
            self.assertIn('配方法', names)
            self.assertLess(names.index('配方法'), names.index('判别式'))
            self.assertLess(names.index('公式法'), names.index('判别式'))

    def test_empty_student_graph_and_home_are_safe(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            graph = lc.graph_view(root, now=_dt('2026-12-25'))
            self.assertTrue(graph['nodes'])
            self.assertEqual(graph['trace'], [])
            home = lc.home_view(root, now=_dt('2026-12-25'))
            self.assertFalse(home['hasData'])
            self.assertEqual(home['tasks'][0]['kind'], 'diagnostic')
            self.assertIn('入门诊断', home['insight'])
            self.assertIn('今天预计学习', home['headline'])


class CoachPlanTests(unittest.TestCase):
    def test_today_plan_matches_student_story(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            home = lc.home_view(root, now=_dt('2026-12-25', 15))
            self.assertEqual(home['greeting'], '下午好')
            self.assertEqual(home['headline'], '下午好，今天预计学习 32 分钟。')
            self.assertEqual(home['estimatedMinutes'], 32)
            self.assertIn('昨天的「一元二次方程」练习中', home['insight'])
            self.assertIn('你对配方法掌握得不错', home['insight'])
            self.assertIn('在负数移项上出现了两次相似错误', home['insight'])
            kinds = [task['kind'] for task in home['tasks']]
            self.assertEqual(kinds, ['review', 'forget', 'variant', 'learn', 'recall'])
            self.assertEqual([task['minutes'] for task in home['tasks']], [5, 8, 8, 8, 3])
            self.assertEqual(home['tasks'][0]['title'], '复习昨天的两道错题')
            self.assertEqual(home['tasks'][0]['mistakeIds'], ['001', '002'])
            self.assertEqual(home['tasks'][1]['title'], '今日遗忘复习')
            self.assertEqual(home['tasks'][1]['forgetKnowledge'], ['负数移项', '公式法', '因式分解'])
            self.assertIn('保留率 72%', home['tasks'][1]['detail'])
            self.assertEqual(home['tasks'][2]['title'], '针对移项符号的变式训练')
            self.assertEqual(home['tasks'][2]['errorType'], '计算失误')
            self.assertEqual(home['tasks'][3]['title'], '学习判别式')
            self.assertIn('先修：', home['tasks'][3]['detail'])
            self.assertEqual(home['tasks'][4]['title'], '无提示回忆测试')
            self.assertEqual(home['tasks'][4]['recallKnowledge'], ['移项', '一元二次方程', '配方法'])
            self.assertEqual(home['dueCount'], 2)

    def test_plan_is_stable_within_a_day_and_refresh_respects_budget(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            first = lc.home_view(root, now=_dt('2026-12-25', 9))
            second = lc.home_view(root, now=_dt('2026-12-25', 20))
            self.assertEqual([t['id'] for t in first['tasks']], [t['id'] for t in second['tasks']])
            self.assertEqual(second['greeting'], '晚上好')
            short = lc.refresh_plan(root, minutes=20, now=_dt('2026-12-25', 10))
            self.assertLessEqual(short['estimatedMinutes'], 20)
            self.assertTrue(any(t['kind'] == 'review' for t in short['tasks']))
            with self.assertRaises(lc.CoachError):
                lc.refresh_plan(root, minutes=5, now=_dt('2026-12-25', 10))

    def test_next_day_plan_rolls_over(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            first = lc.home_view(root, now=_dt('2026-12-25', 9))
            later = lc.home_view(root, now=_dt('2026-12-26', 9))
            self.assertEqual(first['date'], '2026-12-25')
            self.assertEqual(later['date'], '2026-12-26')
            # 12-25 的到期错题未复习，12-26 仍然到期。
            self.assertTrue(any(t['kind'] == 'review' for t in later['tasks']))


class CoachQueueTests(unittest.TestCase):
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

    def test_complete_review_updates_schedule_archive_and_mastery(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            result = lc.complete_review(root, 'mistake:001', 'good', now=_dt('2026-12-25', 10))
            self.assertEqual(result['knowledge'], '负数移项')
            self.assertEqual(result['nextReview'], '2026-12-26')
            self.assertEqual(result['interval'], 1)
            self.assertGreater(result['mastery']['after'], result['mastery']['before'])
            archive = study.read_archive(root)
            row = next(m for m in archive['mistakes'] if m['id'] == '001')
            self.assertEqual(row['next_review'], '2026-12-26')
            self.assertEqual(row['stage'], 2)
            self.assertAlmostEqual(archive['progress']['mastery']['负数移项'], result['mastery']['after'])
            # 同一天重复提交不会再次推进间隔或掌握度。
            again = lc.complete_review(root, 'mistake:001', 'easy', now=_dt('2026-12-25', 11))
            self.assertTrue(again.get('alreadyReviewed'))
            self.assertEqual(again['nextReview'], '2026-12-26')
            self.assertEqual(again['mastery']['delta'], 0.0)
            # 记住 001 之后，复习任务仍缺 002。
            home = lc.home_view(root, now=_dt('2026-12-25', 11))
            review_task = next(t for t in home['tasks'] if t['kind'] == 'review')
            self.assertEqual(review_task['status'], 'pending')
            lc.complete_review(root, 'mistake:002', 'good', now=_dt('2026-12-25', 12))
            home = lc.home_view(root, now=_dt('2026-12-25', 12))
            review_task = next(t for t in home['tasks'] if t['kind'] == 'review')
            self.assertEqual(review_task['status'], 'done')
            history = lc.mastery_history(root, now=_dt('2026-12-25', 12))
            series = next(s for s in history['series'] if s['knowledge'] == '负数移项')
            sources = [p['source'] for p in series['points']]
            self.assertIn('错题复习', sources)
            self.assertGreater(series['current'], 0.35)

    def test_again_resets_stage_and_keeps_due_tomorrow(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            lc.complete_review(root, 'mistake:001', 'good', now=_dt('2026-12-25', 10))
            result = lc.complete_review(root, 'mistake:001', 'again', now=_dt('2026-12-26', 10))
            self.assertEqual(result['nextReview'], '2026-12-27')
            self.assertEqual(result['interval'], 1)
            archive = study.read_archive(root)
            row = next(m for m in archive['mistakes'] if m['id'] == '001')
            self.assertEqual(row['stage'], 1)
            self.assertLess(result['mastery']['after'], result['mastery']['before'])

    def test_knowledge_recall_completes_recall_task(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            home = lc.home_view(root, now=_dt('2026-12-25', 9))
            recall = next(t for t in home['tasks'] if t['kind'] == 'recall')
            target = recall['recallKnowledge'][0]
            result = lc.complete_review(root, 'kp:' + target, 'hard', now=_dt('2026-12-25', 9))
            self.assertEqual(result['knowledge'], target)
            # 「有点模糊」只小幅延长间隔：保留率 84% 的知识点两天后再复习。
            self.assertEqual(result['nextReview'], '2026-12-27')
            self.assertEqual(result['interval'], 2)
            home = lc.home_view(root, now=_dt('2026-12-25', 9))
            recall = next(t for t in home['tasks'] if t['kind'] == 'recall')
            self.assertEqual(recall['status'], 'done')

    def test_invalid_review_requests(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            with self.assertRaises(lc.CoachError) as caught:
                lc.complete_review(root, 'mistake:001', 'perfect')
            self.assertEqual(caught.exception.status, 422)
            with self.assertRaises(lc.CoachError) as caught:
                lc.complete_review(root, 'mistake:999', 'good')
            self.assertEqual(caught.exception.status, 404)
            with self.assertRaises(lc.CoachError):
                lc.complete_review(root, 'unknown:1', 'good')


class CoachRiskHistoryTests(unittest.TestCase):
    def test_forgetting_risk_grows_with_time_and_drops_after_review(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            before = lc.forgetting_view(root, now=_dt('2026-12-25', 9))
            row = next(r for r in before['items'] if r['title'] == '负数移项')
            # 昨天刚练过：保留率 72%；档案里只有一条种子记录，不确定度接近 1，风险升到「中」。
            self.assertEqual(row['retention'], 0.72)
            self.assertEqual(row['level'], 'medium')
            self.assertEqual(row['confidence'], 'low')
            self.assertEqual(len(row['confidenceInterval']), 2)
            later = lc.forgetting_view(root, now=_dt('2026-12-30', 9))
            later_row = next(r for r in later['items'] if r['title'] == '负数移项')
            self.assertGreater(later_row['risk'], row['risk'])
            self.assertEqual(later_row['level'], 'high')
            self.assertGreater(later_row['daysSince'], row['daysSince'])
            lc.complete_review(root, 'kp:负数移项', 'easy', now=_dt('2026-12-30', 10))
            after = lc.forgetting_view(root, now=_dt('2026-12-30', 10))
            after_row = next(r for r in after['items'] if r['title'] == '负数移项')
            self.assertLess(after_row['risk'], later_row['risk'])
            self.assertIn('今天刚复习过', after_row['reason'])

    def test_mastery_history_keeps_observations_and_reports_trend(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            lc.complete_review(root, 'kp:负数移项', 'good', now=_dt('2026-12-25', 10))
            lc.complete_review(root, 'kp:负数移项', 'easy', now=_dt('2026-12-26', 10))
            history = lc.mastery_history(root, now=_dt('2026-12-27', 10))
            series = next(s for s in history['series'] if s['knowledge'] == '负数移项')
            self.assertGreaterEqual(len(series['points']), 3)
            self.assertEqual(series['points'][0]['source'], '学习档案')
            self.assertIn('无提示回忆', [p['source'] for p in series['points']])
            self.assertGreater(series['current'], 0.35)
            self.assertEqual(series['trend'], 'up')
            self.assertGreater(series['change7d'], 0)

    def test_corrupt_state_file_falls_back_to_defaults(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            path = lc.coach_root(root) / lc.STATE_FILE
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text('{broken', encoding='utf-8')
            home = lc.home_view(root, now=_dt('2026-12-25', 9))
            self.assertTrue(home['tasks'])
            # 下一次写入会恢复成合法 JSON。
            lc.complete_review(root, 'mistake:001', 'good', now=_dt('2026-12-25', 10))
            json.loads(path.read_text(encoding='utf-8'))


class CoachStateStorageTests(unittest.TestCase):
    def test_save_compacts_oversized_state_and_keeps_newest_records(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            state = lc._default_state()
            blob = '大' * 60000
            for index in range(40):
                state['variantSessions'].append({
                    'id': f'vs_{index}', 'date': '2026-12-24', 'createdAt': f'2026-12-24T09:{index:02d}:00',
                    'knowledge': '负数移项', 'status': 'done', 'score': 100, 'correct': 1, 'total': 1,
                    'items': [{'id': 'q1', 'stem': blob, 'answer': '1'}],
                    'results': [{'id': 'q1', 'stem': blob, 'yourAnswer': blob, 'verdict': 'correct'}],
                })
            for index in range(20):
                state['retests'].append({
                    'id': f'rt_{index}', 'date': '2026-12-24', 'createdAt': f'2026-12-24T08:{index:02d}:00',
                    'status': 'done', 'scope': ['负数移项'], 'score': 100, 'correct': 1, 'total': 1,
                    'items': [{'id': 'q1', 'stem': blob}], 'results': [{'id': 'q1', 'stem': blob}],
                    'mastery': [], 'summary': 'ok', 'nextRetest': '2027-01-07',
                })
            state['masteryHistory']['负数移项'] = [
                {'date': '2026-12-24', 'at': '2026-12-24T08:00:00', 'value': 0.5,
                 'source': f's{index}', 'delta': 0} for index in range(60)
            ]
            # 最早的未提交复测必须保留，供学生继续作答。
            state['retests'].append({
                'id': 'rt_open', 'date': '2026-12-20', 'createdAt': '2026-12-20T08:00:00',
                'status': 'open', 'scope': ['负数移项'],
                'items': [{'id': 'q1', 'stem': '保留我', 'answer': '1'}],
                'results': [], 'score': 0, 'correct': 0, 'total': 1, 'mastery': [],
                'summary': '', 'nextRetest': '',
            })
            lc._save_state(root, state, now=_dt('2026-12-25', 9))
            path = lc._state_path(root)
            self.assertLessEqual(path.stat().st_size, lc.MAX_STATE_BYTES)
            saved = lc._load_state(root)
            self.assertLessEqual(len(saved['variantSessions']), 20)
            self.assertEqual(saved['variantSessions'][-1]['id'], 'vs_39')
            self.assertEqual(saved['variantSessions'][-1]['items'][0]['stem'], blob)
            open_row = next(row for row in saved['retests'] if row['id'] == 'rt_open')
            self.assertEqual(open_row['items'][0]['stem'], '保留我')
            self.assertLessEqual(len(saved['masteryHistory']['负数移项']), 30)
            self.assertEqual(saved['masteryHistory']['负数移项'][-1]['source'], 's59')

    def test_oversized_state_file_is_compacted_not_reset(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            path = lc._state_path(root)
            path.parent.mkdir(parents=True, exist_ok=True)
            state = lc._default_state()
            state['masteryHistory']['负数移项'] = [{
                'date': '2026-12-24', 'at': '2026-12-24T08:00:00', 'value': 0.4,
                'source': '错题复习', 'delta': 0,
            }]
            blob = 'x' * 90000
            state['variantSessions'] = [{
                'id': f'vs_{i}', 'date': '2026-12-24', 'createdAt': f'2026-12-24T09:{i:02d}:00',
                'knowledge': '负数移项', 'status': 'done', 'score': 100, 'correct': 1, 'total': 1,
                'items': [{'id': 'q1', 'stem': blob, 'answer': '1'}], 'results': [],
            } for i in range(30)]
            raw = json.dumps(state, ensure_ascii=False, indent=2)
            self.assertGreater(len(raw.encode('utf-8')), lc.MAX_STATE_BYTES)
            path.write_text(raw, encoding='utf-8')
            loaded = lc._load_state(root)
            self.assertIn('负数移项', loaded['masteryHistory'])
            self.assertEqual(loaded['variantSessions'][-1]['id'], 'vs_29')
            self.assertLessEqual(path.stat().st_size, lc.MAX_STATE_BYTES)
            # 压缩后的文件可以再次正常加载，旧记录不会被当成空状态覆盖；原始超限文件保留为隔离副本。
            self.assertEqual(lc._load_state(root)['variantSessions'][-1]['id'], 'vs_29')
            archives = list(path.parent.glob('state.overlimit-*.json'))
            self.assertEqual(len(archives), 1)
            self.assertEqual(archives[0].read_text(encoding='utf-8'), raw)

    def test_corrupt_state_is_archived_and_backup_restored(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            lc.complete_review(root, 'mistake:001', 'good', now=_dt('2026-12-25', 9))
            lc.complete_review(root, 'mistake:002', 'good', now=_dt('2026-12-25', 10))
            path = lc._state_path(root)
            backup = lc._state_backup_path(root)
            self.assertTrue(backup.exists())
            expected = json.loads(backup.read_text(encoding='utf-8'))
            path.write_text('{broken', encoding='utf-8')
            loaded = lc._load_state(root)
            self.assertEqual(loaded['updatedAt'], expected['updatedAt'])
            self.assertEqual(loaded['reviews'], expected['reviews'])
            archived = list(path.parent.glob('state.corrupt-*.json'))
            self.assertEqual(len(archived), 1)
            self.assertEqual(archived[0].read_text(encoding='utf-8'), '{broken')
            restored = json.loads(path.read_text(encoding='utf-8'))
            self.assertEqual(restored['updatedAt'], expected['updatedAt'])

    def test_bad_main_does_not_overwrite_good_backup(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            lc.complete_review(root, 'mistake:001', 'good', now=_dt('2026-12-25', 9))
            lc.complete_review(root, 'mistake:002', 'good', now=_dt('2026-12-25', 10))
            path = lc._state_path(root)
            backup = lc._state_backup_path(root)
            good = backup.read_text(encoding='utf-8')
            path.write_text('{"oversized": "' + ('x' * (lc.MAX_STATE_BYTES + 10)) + '"}', encoding='utf-8')
            fresh = lc._default_state()
            fresh['masteryHistory']['移项'] = [{
                'date': '2026-12-25', 'at': '2026-12-25T11:00:00', 'value': 0.5,
                'source': '错题复习', 'delta': 0,
            }]
            lc._save_state(root, fresh, now=_dt('2026-12-25', 11))
            self.assertEqual(backup.read_text(encoding='utf-8'), good)
            self.assertLessEqual(path.stat().st_size, lc.MAX_STATE_BYTES)


class CoachVariantTests(unittest.TestCase):
    def test_parse_linear_and_quadratic(self):
        self.assertEqual(lc.parse_linear('解方程 2(x - 3) = 8'), {'kind': 'paren', 'a': 2, 'b': -3, 'c': 8, 'x': 7})
        self.assertEqual(lc.parse_linear('3x - 5 = 7')['x'], 4)
        self.assertEqual(lc.parse_linear('2x + 3 = x - 1')['x'], -4)
        self.assertIsNone(lc.parse_linear('x^2 - 5x + 6 = 0'))
        self.assertEqual(lc.parse_quadratic('x² - 5x + 6 = 0'), {'a': 1, 'b': -5, 'c': 6})
        self.assertEqual(lc.parse_quadratic('2x^2 + 3x - 2 = 0'), {'a': 2, 'b': 3, 'c': -2})
        self.assertEqual(lc.parse_quadratic('x^2 - 4 = 0'), {'a': 1, 'b': 0, 'c': -4})

    def test_linear_variants_hide_answers_and_grade_flexible_forms(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            generated = lc.variants_generate(root, mistake_id='001', count=3, now=_dt('2026-12-25', 9))
            self.assertEqual(generated['knowledge'], '负数移项')
            self.assertEqual(len(generated['items']), 3)
            for item in generated['items']:
                self.assertNotIn('answer', item)
                self.assertNotIn('explanation', item)
                self.assertIn('x', item['stem'])
            session = lc._load_state(root)['variantSessions'][-1]
            answers = []
            for item in session['items']:
                value = item['answer']
                answers.append({'id': item['id'], 'answer': f'x = {value}' if item['id'] == 'q1' else value})
            result = lc.variants_submit(root, generated['sessionId'], answers, now=_dt('2026-12-25', 10))
            self.assertEqual(result['score'], 100)
            self.assertEqual(result['correct'], 3)
            self.assertEqual(result['mastery']['knowledge'], '负数移项')
            self.assertGreater(result['mastery']['after'], result['mastery']['before'])
            self.assertTrue(all(row['correct'] and row['explanation'] for row in result['results']))
            with self.assertRaises(lc.CoachError) as caught:
                lc.variants_submit(root, generated['sessionId'], answers, now=_dt('2026-12-25', 10))
            self.assertEqual(caught.exception.status, 409)
            home = lc.home_view(root, now=_dt('2026-12-25', 10))
            variant_task = next(t for t in home['tasks'] if t['kind'] == 'variant')
            self.assertEqual(variant_task['status'], 'done')

    def test_quadratic_generators_and_multi_root_grading(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            # 判别式：数值填空，接受 Δ= 前缀。
            generated = lc.variants_generate(root, knowledge='判别式', count=2, now=_dt('2026-12-25', 9))
            session = lc._load_state(root)['variantSessions'][-1]
            self.assertTrue(all(item['type'] == 'fill' for item in session['items']))
            answers = [{'id': item['id'], 'answer': f"Δ = {item['answer']}"} for item in session['items']]
            result = lc.variants_submit(root, generated['sessionId'], answers, now=_dt('2026-12-25', 9))
            self.assertEqual(result['score'], 100)
            # 公式法 / 因式分解：多解顺序无关，中文逗号与 x= 前缀均可。
            for knowledge in ('公式法', '因式分解'):
                generated = lc.variants_generate(root, knowledge=knowledge, count=2, now=_dt('2026-12-25', 9))
                session = lc._load_state(root)['variantSessions'][-1]
                answers = []
                for item in session['items']:
                    parts = item['answer'].split(',')
                    answers.append({'id': item['id'],
                                    'answer': '，'.join(f'x={p}' for p in reversed(parts))})
                result = lc.variants_submit(root, generated['sessionId'], answers, now=_dt('2026-12-25', 9))
                self.assertEqual(result['score'], 100, (knowledge, result['results']))

    def test_choice_bank_and_selfcheck_fallback(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            generated = lc.variants_generate(root, knowledge='等式性质', count=2, now=_dt('2026-12-25', 9))
            session = lc._load_state(root)['variantSessions'][-1]
            self.assertTrue(all(item['type'] == 'choice' and len(item['options']) == 4 for item in session['items']))
            answers = [{'id': item['id'], 'answer': item['answer'].lower()} for item in session['items']]
            result = lc.variants_submit(root, generated['sessionId'], answers, now=_dt('2026-12-25', 9))
            self.assertEqual(result['score'], 100)
            # 无法解析、没有题库的知识点退回「同类题自评」。
            study.apply_study_ops(root, [{'op': 'mistake', 'entry': {
                'id': '003', 'date': '2026-12-24', 'topic': '阅读理解', 'question': '阅读短文并概括主旨。',
                'my_answer': '只抄了第一句', 'correct_answer': '概括出人物、事件与作者态度',
                'error_type': '审题偏差', 'stage': 1, 'next_review': '2026-12-25'}}])
            generated = lc.variants_generate(root, mistake_id='003', count=2, now=_dt('2026-12-25', 9))
            self.assertEqual(generated['items'][0]['type'], 'selfcheck')
            session = lc._load_state(root)['variantSessions'][-1]
            result = lc.variants_submit(root, generated['sessionId'],
                                        [{'id': session['items'][0]['id'], 'answer': '', 'selfRating': 'partial'}],
                                        now=_dt('2026-12-25', 9))
            self.assertEqual(result['results'][0]['verdict'], 'partial')
            self.assertEqual(result['results'][0]['score'], 0.5)
            self.assertIn('概括出人物', result['results'][0]['reference'])

    def test_selfcheck_public_items_expose_reference_for_self_rating(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            study.apply_study_ops(root, [{'op': 'mistake', 'entry': {
                'id': '003', 'date': '2026-12-24', 'topic': '阅读理解', 'question': '阅读短文并概括主旨。',
                'my_answer': '只抄了第一句', 'correct_answer': '概括出人物、事件与作者态度',
                'error_type': '审题偏差', 'stage': 1, 'next_review': '2026-12-25'}}])
            generated = lc.variants_generate(root, mistake_id='003', count=2, now=_dt('2026-12-25', 9))
            item = generated['items'][0]
            self.assertEqual(item['type'], 'selfcheck')
            self.assertEqual(item['reference'], '概括出人物、事件与作者态度')
            # 公开题目只放行参考答案，答案与解析仍只在提交后返回。
            self.assertNotIn('answer', item)
            self.assertNotIn('explanation', item)
            # 概念自述题同样带核心要点作为参考答案。
            generated = lc.variants_generate(root, knowledge='阅读理解', count=1, now=_dt('2026-12-25', 9))
            concept_item = generated['items'][0]
            self.assertEqual(concept_item['type'], 'selfcheck')
            self.assertIn('定义', concept_item['reference'])
            self.assertNotIn('answer', concept_item)
            # 非自评题不暴露 reference；复测复用的公开题目函数行为一致。
            public = lc._public_item(lc._choice_item('q1', '等式性质', '题干', ['A', 'B'], 'A', '解析', '焦点'))
            self.assertNotIn('reference', public)
            retest_public = lc._public_item(lc._selfcheck_item('q1', '阅读理解', '题干', '参考要点', '解析', '焦点'))
            self.assertEqual(retest_public['reference'], '参考要点')
            self.assertNotIn('answer', retest_public)
            self.assertNotIn('explanation', retest_public)

    def test_inequality_and_distributive_variants(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            study.apply_study_ops(root, [{'op': 'mistake', 'entry': {
                'id': '004', 'date': '2026-12-24', 'topic': '分配律',
                'question': '解不等式：2(x − 3) > 4，并把解集在数轴上表示出来。',
                'my_answer': '2x − 3 > 4，所以 x > 3.5', 'correct_answer': 'x > 5',
                'error_type': '计算失误', 'stage': 1, 'next_review': '2026-12-25'}}])
            generated = lc.variants_generate(root, mistake_id='004', count=3, now=_dt('2026-12-25', 9))
            self.assertEqual(generated['knowledge'], '分配律')
            self.assertEqual(len(generated['items']), 3)
            self.assertTrue(all(item['type'] == 'fill' for item in generated['items']))
            for item in generated['items']:
                self.assertNotIn('answer', item)
                self.assertIn('解不等式', item['stem'])
                self.assertTrue('>' in item['stem'] or '<' in item['stem'])
                self.assertNotEqual(lc._norm(item['stem']), lc._norm('解不等式：2(x − 3) > 4'))
            session = lc._load_state(root)['variantSessions'][-1]
            # 解集写成 x>k 或 x > k 都算对；方向写反判错。
            answers = []
            for index, item in enumerate(session['items']):
                value = item['answer']
                answers.append({'id': item['id'], 'answer': value.replace(' ', '') if index == 0 else value})
            result = lc.variants_submit(root, generated['sessionId'], answers, now=_dt('2026-12-25', 9))
            self.assertEqual(result['score'], 100, result['results'])
            self.assertEqual(result['mastery']['knowledge'], '分配律')
            # 没有题干时，分配律 / 去括号出展开与化简的数值填空。
            generated = lc.variants_generate(root, knowledge='分配律', count=3, now=_dt('2026-12-25', 9))
            session = lc._load_state(root)['variantSessions'][-1]
            self.assertEqual(len(session['items']), 3)
            self.assertTrue(all(item['type'] == 'fill' for item in session['items']))
            self.assertTrue(any(item['stem'].startswith('展开并化简') for item in session['items']))
            answers = [{'id': item['id'], 'answer': item['answer'].replace(' ', '')} for item in session['items']]
            result = lc.variants_submit(root, generated['sessionId'], answers, now=_dt('2026-12-25', 9))
            self.assertEqual(result['score'], 100, result['results'])

    def test_answer_normalization_rejects_inequality_and_chained_equals(self):
        def matches(answer, given, accept=None):
            item = {'answer': answer, 'accept': accept or [answer]}
            return lc._fill_matches(item, given)

        # 赋值前缀只在单个等号且一侧是简单变量时剥离。
        self.assertTrue(matches('x=3', 'x=3'))
        self.assertTrue(matches('x=3', '3'))
        self.assertTrue(matches('x=3', 'x = 3'))
        self.assertTrue(matches('3', 'x=3'))
        self.assertTrue(matches('3', '3=x'))
        self.assertFalse(matches('x=3', 'x>=3'))
        self.assertFalse(matches('3', 'x≥3'))
        self.assertFalse(matches('x=3', 'x=4=3'))
        self.assertFalse(matches('3', 'x=3=3'))
        # 线性表达式按合并同类项后的系数比较，顺序无关。
        self.assertTrue(matches('2x+6', '6+2x'))
        self.assertTrue(matches('2x + 6', '6 + 2x'))
        self.assertTrue(matches('2x+6', '2*x+6'))
        self.assertTrue(matches('4x - 20', '-20 + 4x'))
        self.assertFalse(matches('2x+6', '2x-6'))
        self.assertFalse(matches('2x+6', 'x+6'))
        # 不等式保留方向；两边互换时翻转不等号，但等号与不等号不能混判。
        self.assertTrue(matches('x > 5', 'x>5', ['x > 5', 'x>5']))
        self.assertTrue(matches('x > 5', '5<x', ['x > 5', 'x>5']))
        self.assertTrue(matches('x > 5', 'x>5.0', ['x > 5', 'x>5']))
        self.assertFalse(matches('x > 5', 'x>=5', ['x > 5', 'x>5']))
        self.assertFalse(matches('x > 5', 'x<5', ['x > 5', 'x>5']))
        self.assertTrue(matches('x < -2', '-2 > x', ['x < -2', 'x<-2']))
        # 多解：顺序无关，前缀与中文分隔符均可，缺解多解都判错。
        self.assertTrue(matches('2,3', '3,2', ['2,3', '3,2']))
        self.assertTrue(matches('2,3', 'x=3，x=2', ['2,3', '3,2']))
        self.assertTrue(matches('2,3', 'x=2或x=3', ['2,3', '3,2']))
        self.assertTrue(matches('2,3', '2.0,3.0', ['2,3', '3,2']))
        self.assertFalse(matches('2,3', '2', ['2,3', '3,2']))
        self.assertFalse(matches('2,3', '2,3,4', ['2,3', '3,2']))

    def test_inequality_sign_and_chained_equals_do_not_earn_credit(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            generated = lc.variants_generate(root, mistake_id='001', count=3, now=_dt('2026-12-25', 9))
            session = lc._load_state(root)['variantSessions'][-1]
            wrong = [{'id': item['id'], 'answer': f'x>={item["answer"]}'} for item in session['items']]
            result = lc.variants_submit(root, generated['sessionId'], wrong, now=_dt('2026-12-25', 9))
            self.assertEqual(result['score'], 0)
            self.assertEqual(result['correct'], 0)
            self.assertFalse(any(row['correct'] for row in result['results']))
            # 同一个解写成单个赋值等式才算对。
            generated = lc.variants_generate(root, mistake_id='001', count=3, now=_dt('2026-12-25', 10))
            session = lc._load_state(root)['variantSessions'][-1]
            right = [{'id': item['id'], 'answer': f'x={item["answer"]}'} for item in session['items']]
            result = lc.variants_submit(root, generated['sessionId'], right, now=_dt('2026-12-25', 10))
            self.assertEqual(result['score'], 100)
            self.assertEqual(result['correct'], 3)

    def test_variant_validation_errors(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            with self.assertRaises(lc.CoachError):
                lc.variants_generate(root, mistake_id='999')
            with self.assertRaises(lc.CoachError):
                lc.variants_generate(root, count=99)
            with self.assertRaises(lc.CoachError):
                lc.variants_submit(root, 'vs_missing', [])


class CoachRetestTests(unittest.TestCase):
    def test_retest_generates_mixed_questions_and_updates_mastery(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            listing = lc.retest_list(root, now=_dt('2026-12-25', 9))
            self.assertTrue(listing['due'])
            self.assertEqual(listing['retests'], [])
            generated = lc.retest_generate(root, count=5, now=_dt('2026-12-25', 9))
            self.assertEqual(generated['total'], 5)
            self.assertEqual(len(generated['scope']), 5)
            for item in generated['items']:
                self.assertNotIn('answer', item)
            state = lc._load_state(root)
            retest = state['retests'][-1]
            answers = []
            for index, item in enumerate(retest['items']):
                if index < 3:
                    answers.append({'id': item['id'], 'answer': item['answer']})
                else:
                    answers.append({'id': item['id'], 'answer': '0'})
            result = lc.retest_submit(root, generated['retestId'], answers, now=_dt('2026-12-25', 10))
            self.assertEqual(result['correct'], 3)
            self.assertEqual(result['total'], 5)
            self.assertEqual(result['score'], 60)
            self.assertTrue(result['mastery'])
            self.assertIn('本次复测 3/5（60%）', result['summary'])
            self.assertEqual(result['nextRetest'], '2027-01-08')
            self.assertTrue(all('before' in row and 'after' in row for row in result['mastery']))
            archive = study.read_archive(root)
            for row in result['mastery']:
                self.assertAlmostEqual(archive['progress']['mastery'][row['knowledge']], row['after'])
            history = lc.mastery_history(root, now=_dt('2026-12-25', 10))
            self.assertIn('阶段复测', [p['source'] for s in history['series'] for p in s['points']])
            listing = lc.retest_list(root, now=_dt('2026-12-25', 10))
            self.assertFalse(listing['due'])
            self.assertEqual(listing['nextRetest'], '2027-01-08')
            self.assertEqual(len(listing['retests']), 1)
            with self.assertRaises(lc.CoachError) as caught:
                lc.retest_submit(root, generated['retestId'], answers, now=_dt('2026-12-25', 10))
            self.assertEqual(caught.exception.status, 409)
            due_again = lc.retest_list(root, now=_dt('2027-01-09', 9))
            self.assertTrue(due_again['due'])

    def test_open_retest_keeps_original_due_date_and_can_resume(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            # 12 月 1 日完成复测 → 下次 12 月 15 日。
            generated = lc.retest_generate(root, count=3, now=_dt('2026-12-01', 9))
            retest = lc._load_state(root)['retests'][-1]
            answers = [{'id': item['id'], 'answer': item['answer']} for item in retest['items']]
            done = lc.retest_submit(root, generated['retestId'], answers, now=_dt('2026-12-01', 10))
            self.assertEqual(done['nextRetest'], '2026-12-15')
            # 15 日打开复测但不提交：15/16/17 日查询都应保留原到期日 12 月 15 日。
            opened = lc.retest_generate(root, count=3, now=_dt('2026-12-15', 9))
            self.assertEqual(opened['total'], 3)
            for day in ('2026-12-15', '2026-12-16', '2026-12-17'):
                listing = lc.retest_list(root, now=_dt(day, 9))
                self.assertEqual(listing['nextRetest'], '2026-12-15', day)
                self.assertTrue(listing['due'], day)
                self.assertTrue(listing['pending'], day)
                self.assertEqual(listing['pendingRetest']['id'], opened['retestId'])
                self.assertEqual(listing['pendingRetest']['date'], '2026-12-15')
                self.assertEqual(listing['pendingRetest']['total'], 3)
                # 未提交的草稿不计入历史成绩。
                self.assertEqual(len(listing['retests']), 1, day)
                home = lc.home_view(root, now=_dt(day, 9))
                self.assertEqual(home['nextRetest'], '2026-12-15', day)
                self.assertTrue(home['retestDue'], day)
                self.assertTrue(home['retestPending'], day)
                self.assertEqual(home['pendingRetestDate'], '2026-12-15')
            # 16 日再次进入复测：返回同一份未完成复测，不新开记录、不移动日期。
            resumed = lc.retest_generate(root, count=3, now=_dt('2026-12-16', 9))
            self.assertEqual(resumed['retestId'], opened['retestId'])
            self.assertEqual([i['id'] for i in resumed['items']], [i['id'] for i in opened['items']])
            state = lc._load_state(root)
            self.assertEqual(len([r for r in state['retests'] if r.get('status') == 'open']), 1)
            # 17 日提交后才按提交日重新计算下次复测。
            opened_retest = next(r for r in state['retests'] if r['id'] == opened['retestId'])
            answers = [{'id': item['id'], 'answer': item['answer']} for item in opened_retest['items']]
            result = lc.retest_submit(root, opened['retestId'], answers, now=_dt('2026-12-17', 10))
            self.assertEqual(result['nextRetest'], '2026-12-31')
            listing = lc.retest_list(root, now=_dt('2026-12-17', 11))
            self.assertFalse(listing['due'])
            self.assertFalse(listing['pending'])
            self.assertIsNone(listing['pendingRetest'])
            self.assertEqual(len(listing['retests']), 2)
            # 新复测会取代旧草稿，旧草稿不能再提交。
            old = lc.retest_generate(root, count=3, now=_dt('2027-01-01', 9))
            fresh = lc.retest_generate(root, knowledge=['配方法'], count=3, now=_dt('2027-01-02', 9))
            self.assertNotEqual(fresh['retestId'], old['retestId'])
            state = lc._load_state(root)
            self.assertEqual(next(r for r in state['retests'] if r['id'] == old['retestId'])['status'],
                             'superseded')
            with self.assertRaises(lc.CoachError) as caught:
                lc.retest_submit(root, old['retestId'], [])
            self.assertEqual(caught.exception.status, 409)

    def test_retest_scope_and_validation(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            generated = lc.retest_generate(root, knowledge=['配方法', '判别式'], count=3, now=_dt('2026-12-25', 9))
            self.assertEqual(generated['scope'], ['配方法', '判别式'])
            self.assertEqual(generated['total'], 2)
            with self.assertRaises(lc.CoachError):
                lc.retest_generate(root, count=1, now=_dt('2026-12-25', 9))
            with self.assertRaises(lc.CoachError):
                lc.retest_submit(root, 'rt_missing', [])
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            # 没有任何学习记录时，复测充当入门诊断。
            diagnostic = lc.retest_generate(root, now=_dt('2026-12-25', 9))
            self.assertGreaterEqual(diagnostic['total'], 3)
            self.assertTrue(all(item['knowledge'] for item in diagnostic['items']))


class CoachTaskTests(unittest.TestCase):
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

    def test_all_tasks_done_changes_headline(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            lc.complete_review(root, 'mistake:001', 'good', now=_dt('2026-12-25', 9))
            lc.complete_review(root, 'mistake:002', 'good', now=_dt('2026-12-25', 9))
            generated = lc.variants_generate(root, knowledge='负数移项', count=1, now=_dt('2026-12-25', 9))
            state = lc._load_state(root)
            session = state['variantSessions'][-1]
            lc.variants_submit(root, generated['sessionId'],
                               [{'id': item['id'], 'answer': item['answer']} for item in session['items']],
                               now=_dt('2026-12-25', 9))
            lc.complete_task(root, 'learn', now=_dt('2026-12-25', 9))
            daily = lc.daily_generate(root, now=_dt('2026-12-25', 9))
            lc.daily_submit(root, daily['sessionId'], [], now=_dt('2026-12-25', 9))
            home = lc.home_view(root, now=_dt('2026-12-25', 9))
            recall = next(t for t in home['tasks'] if t['kind'] == 'recall')
            lc.complete_review(root, 'kp:' + recall['recallKnowledge'][0], 'good', now=_dt('2026-12-25', 9))
            home = lc.home_view(root, now=_dt('2026-12-25', 9))
            self.assertTrue(home['allDone'])
            self.assertIn('今天的学习任务已经完成', home['headline'])
            self.assertEqual(home['remainingMinutes'], 0)


class CoachDailyTests(unittest.TestCase):
    def test_daily_set_targets_lowest_retention_and_updates_memory(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            home = lc.home_view(root, now=_dt('2026-12-25', 9))
            task = next(t for t in home['tasks'] if t['kind'] == 'forget')
            self.assertEqual(task['forgetKnowledge'], ['负数移项', '公式法', '因式分解'])
            daily = lc.daily_generate(root, now=_dt('2026-12-25', 9))
            self.assertFalse(daily['resumed'])
            self.assertEqual(daily['scope'], ['负数移项', '公式法', '因式分解'])
            self.assertEqual(daily['total'], 4)
            self.assertEqual(len({item['id'] for item in daily['items']}), 4)
            self.assertNotIn('answer', daily['items'][0])
            state = lc._load_state(root)
            answers = [{'id': item['id'], 'answer': item.get('answer', ''), 'selfRating': 'correct'}
                       for item in state['dailySessions'][-1]['items']]
            result = lc.daily_submit(root, daily['sessionId'], answers, now=_dt('2026-12-25', 9))
            self.assertEqual(result['score'], 100)
            self.assertEqual([row['knowledge'] for row in result['mastery']],
                             ['负数移项', '公式法', '因式分解'])
            schedule = {row['knowledge']: row for row in result['schedule']}
            self.assertEqual(schedule['负数移项']['due'], '2026-12-27')
            self.assertGreater(schedule['负数移项']['stability'], 3.1)
            self.assertEqual(next(t for t in result['home']['tasks'] if t['kind'] == 'forget')['status'], 'done')
            # 复习过的知识点保留率回升：第二天轮到没复习过的。
            later = lc.home_view(root, now=_dt('2026-12-26', 9))
            self.assertEqual(next(t for t in later['tasks'] if t['kind'] == 'forget')['forgetKnowledge'],
                             ['移项', '一元二次方程', '配方法'])

    def test_daily_set_resumes_until_submitted(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            first = lc.daily_generate(root, now=_dt('2026-12-25', 9))
            second = lc.daily_generate(root, now=_dt('2026-12-25', 10))
            self.assertTrue(second['resumed'])
            self.assertEqual(second['sessionId'], first['sessionId'])
            self.assertEqual(second['items'], first['items'])
            lc.daily_submit(root, first['sessionId'], [], now=_dt('2026-12-25', 10))
            with self.assertRaises(lc.CoachError) as caught:
                lc.daily_submit(root, first['sessionId'], [], now=_dt('2026-12-25', 10))
            self.assertEqual(caught.exception.status, 409)

    def test_daily_validation_and_empty_student(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            with self.assertRaises(lc.CoachError):
                lc.daily_generate(root, count=2, now=_dt('2026-12-25', 9))
            with self.assertRaises(lc.CoachError) as caught:
                lc.daily_submit(root, 'ds_missing', [], now=_dt('2026-12-25', 9))
            self.assertEqual(caught.exception.status, 404)
        with tempfile.TemporaryDirectory() as folder:
            with self.assertRaises(lc.CoachError):
                lc.daily_generate(Path(folder), now=_dt('2026-12-25', 9))

    def test_external_mastery_change_counts_as_one_observation(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            before = next(r for r in lc.forgetting_view(root, now=_dt('2026-12-25', 9))['items']
                          if r['title'] == '公式法')
            study.apply_study_ops(root, [{'op': 'progress', 'mastery': {'公式法': 0.9}}])
            after = next(r for r in lc.forgetting_view(root, now=_dt('2026-12-26', 9))['items']
                         if r['title'] == '公式法')
            self.assertEqual(after['daysSince'], 0)
            self.assertIn('今天刚复习过', after['reason'])
            self.assertGreater(after['stability'], before['stability'])
            self.assertEqual(after['retention'], 1.0)

    def test_cold_start_without_dates_ages_from_three_days(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            study.apply_study_ops(root, [{'op': 'progress', 'mastery': {'等式性质': 0.6}}])
            first = lc.forgetting_view(root, now=_dt('2026-12-25', 9))['items'][0]
            self.assertEqual(first['daysSince'], 3)
            self.assertEqual(first['stability'], 4.6)
            second = lc.forgetting_view(root, now=_dt('2026-12-26', 9))['items'][0]
            self.assertEqual(second['daysSince'], 4)
            self.assertGreater(second['risk'], first['risk'])


class CoachApiTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        api = create_app('test', Vault(self.root / 'test.dpapi'), None,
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

    async def test_student_flow_over_http(self):
        await self.login('student')
        today = datetime.now().astimezone().date()
        yesterday = (today - timedelta(days=1)).isoformat()
        study.apply_study_ops(self.root, [
            {'op': 'progress', 'week': '2026-W52', 'streak': 2, 'tasks': [
                {'date': yesterday, 'topic': '一元二次方程', 'status': 'done', 'score': 70}],
             'mastery': {'配方法': 0.85, '负数移项': 0.35, '等式性质': 0.9, '移项': 0.8,
                         '完全平方公式': 0.9, '一元一次方程': 0.9, '因式分解': 0.8, '公式法': 0.7,
                         '一元二次方程': 0.82}},
            {'op': 'mistake', 'entry': {
                'id': '001', 'date': yesterday, 'topic': '负数移项', 'question': '解方程 2x - 3 = 5',
                'my_answer': '2x = 5 - 3', 'correct_answer': 'x = 4', 'error_type': '计算失误',
                'stage': 1, 'next_review': today.isoformat()}},
        ])
        home = (await self.client.get('/coach/home')).json()
        self.assertIn('今天预计学习', home['headline'])
        self.assertEqual([t['kind'] for t in home['tasks']], ['review', 'forget', 'variant', 'learn', 'recall'])
        self.assertIn('昨天', home['tasks'][0]['title'])
        queue = (await self.client.get('/coach/review-queue')).json()
        self.assertTrue(queue['items'])
        graph = (await self.client.get('/coach/knowledge?focus=' + quote('负数移项'))).json()
        self.assertTrue(graph['trace'])
        risk = (await self.client.get('/coach/forgetting')).json()
        self.assertTrue(risk['items'])
        self.assertIn('retention', risk['items'][0])
        daily = (await self.client.post('/coach/daily/generate', json={})).json()
        self.assertGreaterEqual(daily['total'], 3)
        self.assertNotIn('answer', daily['items'][0])
        daily_done = (await self.client.post('/coach/daily/submit', json={
            'sessionId': daily['sessionId'], 'answers': []})).json()
        self.assertEqual(daily_done['total'], daily['total'])
        self.assertEqual(next(t for t in daily_done['home']['tasks'] if t['kind'] == 'forget')['status'], 'done')
        history = (await self.client.get('/coach/mastery/history')).json()
        self.assertTrue(history['series'])
        retests = (await self.client.get('/coach/retests')).json()
        self.assertTrue(retests['due'])
        generated = (await self.client.post('/coach/variants/generate', json={'mistakeId': '001', 'count': 2})).json()
        self.assertEqual(len(generated['items']), 2)
        self.assertNotIn('answer', generated['items'][0])
        submitted = (await self.client.post('/coach/variants/submit', json={
            'sessionId': generated['sessionId'], 'answers': [{'id': 'q1', 'answer': '1'}]})).json()
        self.assertEqual(submitted['total'], 2)
        done = (await self.client.post('/coach/review/complete', json={'itemId': 'mistake:001', 'rating': 'good'})).json()
        self.assertEqual(done['knowledge'], '负数移项')
        recall = next(t for t in done['home']['tasks'] if t['kind'] == 'recall')
        recalled = (await self.client.post('/coach/review/complete', json={
            'itemId': 'kp:' + recall['recallKnowledge'][0], 'rating': 'good'})).json()
        self.assertTrue(recalled['mastery'])
        retest = (await self.client.post('/coach/retest/generate', json={'count': 3})).json()
        self.assertEqual(retest['total'], 3)
        retest_done = (await self.client.post('/coach/retest/submit', json={
            'retestId': retest['retestId'], 'answers': []})).json()
        self.assertEqual(retest_done['total'], 3)
        refreshed = (await self.client.post('/coach/today/refresh', json={'minutes': 20})).json()
        self.assertLessEqual(refreshed['estimatedMinutes'], 20)
        # 未认证访问被拒绝。
        self.client.headers.pop('X-FinEdu-Auth')
        denied = await self.client.get('/coach/home')
        self.assertEqual(denied.status_code, 401)

    async def test_teacher_is_forbidden_and_bad_input_is_safe(self):
        await self.login('teacher')
        for method, path in (('get', '/coach/home'), ('get', '/coach/review-queue'),
                             ('get', '/coach/knowledge'), ('get', '/coach/forgetting'),
                             ('get', '/coach/mastery/history'), ('get', '/coach/retests'),
                             ('post', '/coach/today/complete'), ('post', '/coach/review/complete'),
                             ('post', '/coach/variants/generate'), ('post', '/coach/retest/generate'),
                             ('post', '/coach/daily/generate'), ('post', '/coach/daily/submit')):
            response = await (self.client.post(path, json={}) if method == 'post' else self.client.get(path))
            self.assertEqual(response.status_code, 403, path)
            self.assertEqual(response.json()['detail'], '仅学生账户可使用今日学习。')
        await self.login('student')
        bad = await self.client.post('/coach/review/complete', json={'itemId': 'mistake:001', 'rating': 'nope'})
        self.assertEqual(bad.status_code, 422)
        self.assertEqual(bad.json()['detail'], '复习反馈无效，请选择「忘记了」「有点模糊」「记得」或「很熟练」。')
        missing = await self.client.post('/coach/review/complete', json={'itemId': 'mistake:404', 'rating': 'good'})
        self.assertEqual(missing.status_code, 404)
        self.assertEqual(missing.json()['detail'], '未找到这道错题，可能已删除。')
        bad_variant = await self.client.post('/coach/variants/generate', json={})
        self.assertEqual(bad_variant.status_code, 422)
        self.assertEqual(bad_variant.json()['detail'], '请选择一道错题或知识点再开始变式训练。')
        bad_retest = await self.client.post('/coach/retest/generate', json={'count': 1})
        self.assertEqual(bad_retest.status_code, 422)
        self.assertIn('复测题量需为', bad_retest.json()['detail'])
        bad_daily = await self.client.post('/coach/daily/generate', json={'count': 99})
        self.assertEqual(bad_daily.status_code, 422)
        self.assertIn('遗忘复习题量需为', bad_daily.json()['detail'])
        missing_daily = await self.client.post('/coach/daily/submit', json={'sessionId': 'ds_missing'})
        self.assertEqual(missing_daily.status_code, 404)
        # 离线令牌不能访问学习计划接口（离线只读学习档案）。
        state = (await self.client.get('/auth/state')).json()
        self.assertTrue(state['authenticated'])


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


if __name__ == '__main__':
    unittest.main()
