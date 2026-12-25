import asyncio
import unittest

from backend import grader, math_equiv as me

# (student answer, reference answer, expected verdict)
GOLDEN = [
    ('x = 3', 'x = 3', True),
    ('3', 'x = 3', True),
    ('3.0', '3', True),
    ('6/2', '3', True),
    ('x=3=3', 'x=3', False),
    ('x=4=3', 'x=3', False),
    ('x>=3', 'x=3', False),
    ('x≥3', 'x = 3', False),
    ('x<=3', 'x=3', False),
    ('x≠3', 'x=3', False),
    ('3,2', '2,3', True),
    ('x=3，x=2', '2,3', True),
    ('x=2或x=3', '2,3', True),
    ('2.0,3.0', '2,3', True),
    ('2', '2,3', False),
    ('2,3,4', '2,3', False),
    ('x=±2', '2,-2', True),
    ('±2', '2,-2', True),
    ('x=±2', '2,3', False),
    ('x = 3, y = 3', '3', False),
    ('2x+6', '6+2x', True),
    ('2x+6', '2*x+6', True),
    ('2x+6', '2(x+3)', True),
    ('4x-20', '-20+4x', True),
    ('2x-6', 'x+6', False),
    ('x+6', '2x+6', False),
    ('2x=6', 'x=3', True),
    ('3x-9=0', 'x=3', True),
    ('x^2-4=0', '2,-2', True),
    ('x^2-4=0', 'x=2', False),
    ('(x+1)^2', 'x^2+2x+1', True),
    ('(x+1)^2', 'x^2+1', False),
    ('x > 5', 'x>5', True),
    ('5<x', 'x>5', True),
    ('x>5.0', 'x>5', True),
    ('x>=5', 'x>5', False),
    ('x<5', 'x>5', False),
    ('-2 > x', 'x < -2', True),
    ('x < -2', 'x > -2', False),
    ('x>=3', 'x>=3', True),
    ('x≥3', 'x>=3', True),
    ('3<=x', 'x>=3', True),
    ('x>3', 'x>=3', False),
    ('(2,5)', '2<x<5', True),
    ('2<x<5', '2<x<5', True),
    ('5>x>2', '2<x<5', True),
    ('2<=x<=5', '[2,5]', True),
    ('(2,5]', '2<x<=5', True),
    ('[2,5)', '2<=x<5', True),
    ('(2,5)', '[2,5]', False),
    ('x>=3或x<=1', 'x<=1或x>=3', True),
    ('x>=3或x<=1', 'x>=1且x<=3', False),
    ('x∈(2,5)', '2<x<5', True),
    ('x>2且x<5', '2<x<5', True),
    ('全体实数', 'R', True),
    ('无解', '∅', True),
    ('-x>3', 'x<-3', True),
    ('-x>3', 'x>-3', False),
    ('2x>=6', 'x>=3', True),
    ('-2x>=6', 'x<=-3', True),
    ('-2x>=6', 'x>=-3', False),
    ('Δ = -15', '-15', True),
    ('移项要变号', '移项要变号', True),
    ('移项要变号', '移项变号', False),
]


class MathEquivTests(unittest.TestCase):
    def test_golden_cases(self):
        for given, expected, want in GOLDEN:
            with self.subTest(given=given, expected=expected):
                ok, _method = me.equivalent(given, expected)
                self.assertEqual(ok, want)

    def test_methods_are_reported_and_deterministic(self):
        self.assertEqual(me.equivalent('2x+6', '6+2x')[1], 'symbolic')
        self.assertEqual(me.equivalent('3', 'x=3')[1], 'solutions')
        self.assertEqual(me.equivalent('2<x<5', '(2,5)')[1], 'intervals')
        self.assertEqual(me.equivalent('x=2或x=3', '2,3')[1], 'solutions')
        self.assertEqual(me.equivalent('不知道', '移项要变号')[1], 'text')
        first = me.grade('x=3', 'x=3')
        for _ in range(5):
            self.assertEqual(me.grade('x=3', 'x=3'), first)

    def test_empty_and_malformed_inputs_are_rejected(self):
        self.assertEqual(me.equivalent('', 'x=3'), (False, 'empty'))
        self.assertEqual(me.equivalent('x=3', ''), (False, 'empty'))
        self.assertEqual(me.grade('', 'x=3')['correct'], False)
        self.assertEqual(me.grade('x=3', 'x=3')['method'], 'solutions')
        # 文本答案的失败方法标记为 text，供第二层语义复核识别。
        self.assertEqual(me.grade('不知道', '移项要变号')['method'], 'text')

    def test_accept_list_matches_any_variant(self):
        graded = me.grade('5 < x', 'x > 5', ['x>5', '5<x'])
        self.assertTrue(graded['correct'])
        self.assertEqual(graded['accepted'], ['x > 5', 'x>5', '5<x'])
        self.assertFalse(me.grade('x>=5', 'x > 5', ['x>5'])['correct'])


class GraderProtocolTests(unittest.TestCase):
    def _review(self, payload, replies):
        deterministic = grader.deterministic_result(payload)
        prompts = []

        async def ask(prompt):
            prompts.append(prompt)
            return replies[len(prompts) - 1]

        result = asyncio.run(grader.review(payload, deterministic, ask))
        return result, prompts, deterministic

    def test_decisive_math_never_calls_the_model(self):
        payload = dict(question='化简', expected='2x+6', accept=['2x+6'], answer='2x-6', type='fill')
        result, prompts, deterministic = self._review(payload, [])
        self.assertEqual(prompts, [])
        self.assertEqual(result['source'], 'deterministic')
        self.assertEqual(result['verdict'], 'wrong')
        self.assertEqual(deterministic['method'], 'sampled')

    def test_model_calls_tools_and_server_executes_them(self):
        payload = dict(question='移项时要注意什么？', expected='移项要变号', accept=['移项要变号'],
                       answer='把一项移到等号另一边时，符号要变成相反数', type='fill')
        replies = [
            '<tool_call>{"name":"symbolic","arguments":{"operation":"simplify","expression":"(2x+6)-(6+2x)"}}</tool_call>',
            '{"verdict":"correct","reason":"学生说移项要变号，与标准答案含义一致。"}',
        ]
        result, prompts, _ = self._review(payload, replies)
        self.assertEqual(result['source'], 'ai-tool')
        self.assertEqual((result['verdict'], result['score'], result['correct']), ('correct', 1.0, True))
        self.assertEqual(len(prompts), 2)
        self.assertIn('[TOOL_RESULTS]', prompts[1])
        self.assertEqual(result['tools'][0]['tool'], 'symbolic')
        self.assertTrue(result['tools'][0]['ok'])
        self.assertEqual(result['tools'][0]['result'], '0')
        self.assertEqual(result['rounds'], 2)

    def test_invalid_reply_and_tool_budget_keep_the_deterministic_verdict(self):
        payload = dict(question='移项时要注意什么？', expected='移项要变号', accept=[],
                       answer='移项不用变号', type='fill')
        result, prompts, _ = self._review(payload, ['我觉得应该算对。', '{"verdict":"maybe"}'])
        self.assertEqual(result['source'], 'deterministic')
        self.assertEqual(result['verdict'], 'wrong')
        self.assertEqual(len(prompts), 2)

        tool_reply = '<tool_call>{"name":"calculator","arguments":{"expression":"1+1"}}</tool_call>'
        result, prompts, _ = self._review(payload, [tool_reply, tool_reply, tool_reply])
        self.assertEqual(result['source'], 'deterministic')
        self.assertEqual(len(prompts), 3)  # 1 initial + 2 tool rounds, then fail closed
        self.assertEqual(len(result['tools']), 2)

    def test_broken_tool_call_is_reported_back_to_the_model(self):
        payload = dict(question='解方程', expected='x=3', accept=[], answer='x=4', type='fill', force=True)
        replies = [
            '<tool_call>{"name":"symbolic","arguments":{"operation":"simplify","expression":"((("}}</tool_call>',
            '{"verdict":"wrong","reason":"代入验算不成立。"}',
        ]
        result, _, _ = self._review(payload, replies)
        self.assertEqual(result['source'], 'ai-tool')
        self.assertEqual(result['tools'][0]['ok'], False)
        self.assertTrue(result['tools'][0].get('error'))
        self.assertEqual(result['verdict'], 'wrong')

    def test_parse_verdict_tolerates_fences_and_synonyms(self):
        self.assertEqual(grader.parse_verdict('```json\n{"verdict":"正确","reason":"等价"}\n```')['verdict'],
                         'correct')
        self.assertEqual(grader.parse_verdict('结论：{"verdict":"partial","reason":"缺一步"}')['verdict'],
                         'partial')
        self.assertIsNone(grader.parse_verdict('没有结论'))
        self.assertIsNone(grader.parse_verdict('{"verdict":"maybe"}'))

    def test_fallback_keeps_deterministic_verdict(self):
        deterministic = grader.deterministic_result(dict(answer='x=3', expected='x=3'))
        fallback = grader.fallback(deterministic, '模型不可用')
        self.assertEqual((fallback['source'], fallback['verdict'], fallback['correct']),
                         ('deterministic', 'correct', True))


if __name__ == '__main__':
    unittest.main()
