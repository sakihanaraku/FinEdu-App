import json
import tempfile
import unittest
from datetime import datetime, timedelta, timezone
from pathlib import Path

from backend import learning_coach as lc
from backend import variant_ai as va
from tests.test_coach import _seed


def _dt(day: str, hour: int = 9) -> datetime:
    year, month, date_ = (int(part) for part in day.split('-'))
    return datetime(year, month, date_, hour, 0, tzinfo=timezone(timedelta(hours=8)))


GOOD = [
    {'type': 'fill', 'kind': 'equation', 'expression': '2x+5=11', 'stem': '解方程：2x+5=11',
     'answer': 'x=3', 'accept': ['3'], 'explanation': '两边减5得2x=6，再除以2得x=3。',
     'focus': '移项', 'difficulty': 'easy'},
    {'type': 'fill', 'kind': 'inequality', 'expression': '2x-4>0', 'stem': '解不等式：2x-4>0',
     'answer': 'x>2', 'accept': [], 'explanation': '移项得2x>4，系数化为1得x>2。', 'focus': '解不等式'},
    {'type': 'choice', 'kind': 'simplify', 'expression': '2(x+3)-4', 'stem': '化简：2(x+3)-4 的结果是',
     'answer': '2x+2', 'accept': ['2+2x'], 'options': ['2x+2', '2x+10', '2x-1', '2x+6'],
     'explanation': '去括号得2x+6-4，合并得2x+2。', 'focus': '去括号'},
    {'type': 'fill', 'kind': 'evaluate', 'expression': '(-3)^2-4*2*1', 'stem': '计算：(-3)^2-4*2*1',
     'answer': '1', 'accept': [], 'explanation': '9-8=1。', 'focus': '有理数运算'},
]


class VariantGateTests(unittest.TestCase):
    def test_verified_candidates_cover_all_four_math_kinds(self):
        items, rejected = va.verify_candidates(GOOD, '一元一次方程', 5)
        self.assertEqual(rejected, [])
        self.assertEqual([item['kind'] for item in items], ['equation', 'inequality', 'simplify', 'evaluate'])
        self.assertEqual([item['source'] for item in items], ['ai-verified'] * 4)
        for item in items:
            self.assertEqual(item['templateId'], 'ai-' + item['kind'])
            self.assertTrue(item['verify']['expected'])
            public = lc._public_item({**item, 'id': 'q1'})
            self.assertNotIn('answer', public)
            self.assertNotIn('verify', public)
            self.assertNotIn('expression', public)
            self.assertEqual(public['source'], 'ai-verified')
        # 等价写法保留，错误写法被过滤掉。
        self.assertEqual(items[0]['accept'], ['x=3', '3'])
        self.assertEqual(items[2]['accept'], ['2x+2', '2+2x'])

    def test_bad_candidates_are_rejected_with_reasons(self):
        bad = [
            {'type': 'fill', 'kind': 'equation', 'expression': '2x+5=11', 'stem': '解方程：2x+5=11',
             'answer': 'x=4', 'explanation': '错解', 'focus': '移项'},
            {'type': 'fill', 'kind': 'equation', 'expression': '2x+5=11', 'stem': '解一个一元一次方程',
             'answer': 'x=3', 'explanation': '题干没写表达式', 'focus': '移项'},
            {'type': 'fill', 'kind': 'equation', 'expression': '2x+5=11', 'stem': '解方程：2x+5=11',
             'answer': '2x+5=11', 'explanation': '没有求解', 'focus': '移项'},
            {'type': 'choice', 'kind': 'equation', 'expression': '2x+5=11', 'stem': '解方程：2x+5=11',
             'answer': 'x=3', 'options': ['x=1', 'x=2'], 'explanation': '答案不在选项里', 'focus': '移项'},
            {'type': 'fill', 'kind': 'proof', 'expression': 'x=3', 'stem': '证明：x=3 是方程的解',
             'answer': 'x=3', 'explanation': '不支持的题型', 'focus': '证明'},
            {'type': 'fill', 'kind': 'simplify', 'expression': '((', 'stem': '化简下面的代数式：(((',
             'answer': '2', 'explanation': '表达式无法解析', 'focus': '化简'},
            {'type': 'choice', 'kind': 'equation', 'expression': '2x+5=11', 'stem': '解方程：2x+5=11',
             'answer': 'x=3', 'options': ['x=3', 'x=3', 'x=1', 'x=2'], 'explanation': '选项重复',
             'focus': '移项'},
        ]
        items, rejected = va.verify_candidates(bad, '一元一次方程', 5)
        self.assertEqual(items, [])
        self.assertTrue(any(reason.startswith('answer-mismatch') for reason in rejected))
        for expected in ('stem-expression-mismatch', 'answer-is-question', 'answer-not-in-options',
                         'kind', 'unverifiable', 'options-duplicate'):
            self.assertIn(expected, rejected)

    def test_duplicate_stems_and_source_copy_are_rejected(self):
        first = dict(GOOD[0])
        copy = dict(GOOD[0])
        items, rejected = va.verify_candidates([first, copy], '一元一次方程', 5)
        self.assertEqual(len(items), 1)
        self.assertEqual(rejected, ['duplicate'])
        # 照抄源错题题干（即使数学正确）被拒绝。
        source = '解方程：2x+5=11'
        items, rejected = va.verify_candidates([GOOD[0]], '一元一次方程', 5, source_question=source)
        self.assertEqual((items, rejected), ([], ['duplicate-source']))

    def test_parse_candidates_tolerates_fences_prose_and_retry_hint(self):
        raw = ('好的，以下是题目：\n```json\n' + json.dumps({'questions': GOOD[:2]}, ensure_ascii=False)
               + '\n```\n希望有帮助。')
        self.assertEqual(len(va.parse_candidates(raw)), 2)
        self.assertEqual(va.parse_candidates('{"questions":[{"stem":"只有一个"}]}')[0]['stem'], '只有一个')
        self.assertEqual(va.parse_candidates('不是 JSON'), [])
        self.assertEqual(va.parse_candidates('{"questions": []}'), [])
        self.assertIn('expression', va.RETRY_HINT)


class VariantImportTests(unittest.TestCase):
    def test_import_fills_shortfall_with_templates_and_grades_everything(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            session = lc.variants_import(root, mistake_id='001', candidates=GOOD[:1], count=3,
                                         now=_dt('2026-12-25'))
            self.assertEqual(session['source'], 'hybrid')
            self.assertEqual(session['knowledge'], '负数移项')
            self.assertEqual(len(session['items']), 3)
            self.assertEqual([item['source'] for item in session['items']], ['ai-verified', 'template', 'template'])
            self.assertEqual([item['id'] for item in session['items']], ['q1', 'q2', 'q3'])
            self.assertIn('数学验证 1 题', session['note'])
            self.assertTrue(all('answer' not in item and 'verify' not in item for item in session['items']))
            stored = lc._load_state(root)['variantSessions'][-1]
            answers = [{'id': item['id'], 'answer': item['answer']} for item in stored['items']]
            result = lc.variants_submit(root, session['sessionId'], answers, now=_dt('2026-12-25', 10))
            self.assertEqual(result['score'], 100, result['results'])
            self.assertEqual(result['results'][0]['method'], 'solutions')

    def test_all_rejected_or_missing_candidates_fall_back_to_templates(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            session = lc.variants_import(root, knowledge='判别式', candidates=[{'kind': 'equation'}],
                                         count=2, now=_dt('2026-12-25'))
            self.assertEqual(session['source'], 'template')
            self.assertEqual(len(session['items']), 2)
            self.assertIn('未通过数学验证', session['note'])
            self.assertEqual({item['source'] for item in session['items']}, {'template'})
            # 全量 AI 通过时 source 为 ai。
            session = lc.variants_import(root, mistake_id='001', candidates=GOOD[:2], count=2,
                                         now=_dt('2026-12-25'))
            self.assertEqual(session['source'], 'ai')
            self.assertEqual({item['source'] for item in session['items']}, {'ai-verified'})

    def test_variant_brief_validates_request_and_exposes_concept(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            _seed(root)
            brief = lc.variant_brief(root, mistake_id='001', count=3)
            self.assertEqual(brief['knowledge'], '负数移项')
            self.assertIn('2x - 3 = 5', brief['question'])
            self.assertEqual(brief['correctAnswer'], 'x = 4')
            self.assertEqual(brief['concept']['summary'], lc._CONCEPTS['负数移项'].summary)
            self.assertIn('移项', ' '.join(brief['concept']['keyPoints']))
            with self.assertRaises(lc.CoachError) as caught:
                lc.variant_brief(root, mistake_id='404')
            self.assertEqual(caught.exception.status, 404)
            with self.assertRaises(lc.CoachError) as caught:
                lc.variant_brief(root, knowledge='', topic='', count=3)
            self.assertEqual(caught.exception.status, 422)
            with self.assertRaises(lc.CoachError):
                lc.variant_brief(root, knowledge='判别式', count=99)


if __name__ == '__main__':
    unittest.main()
