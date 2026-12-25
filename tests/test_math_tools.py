"""Unit, multi-round orchestration and API tests for offline math tools."""
import asyncio
import copy
import json
import os
from pathlib import Path
from types import SimpleNamespace
import unittest
from unittest.mock import patch
from uuid import uuid4

import httpx

from backend.accounts import AccountStore
from backend.agent import Job
from backend.api import create_app
from backend.local_ai import LocalAI, MAX_MODEL_ITEMS
from backend.math_tools import (TOOL_NAMES, error_envelope, execute_tool, parse_tool_calls,
                               tool_catalog)
from backend.offline import OfflineSessions
from backend.vault import Vault, dpapi


class MathToolTests(unittest.TestCase):
    def ok(self, tool, arguments, request_id=None):
        result = execute_tool(tool, arguments, request_id)
        self.assertTrue(result['ok'], result)
        self.assertTrue(result['verification']['passed'], result)
        return result

    def expect_fail(self, tool, arguments, code=None):
        result = execute_tool(tool, arguments)
        self.assertFalse(result['ok'], result)
        self.assertFalse(result['verification']['passed'])
        self.assertTrue(result['error']['code'])
        if code:
            self.assertEqual(result['error']['code'], code, result)
        return result

    def test_calculator_exact_fractions_float_cross_check_and_batch(self):
        item = self.ok('calculator', {'expression': '(1/3 + 2/5) * 15'})
        self.assertEqual(item['result'], 11)
        self.assertEqual(item['exact'], '11')
        self.assertTrue(item['verification']['independent'])

        decimal = self.ok('calculator', {'expression': '0.1 + 0.2'})
        self.assertEqual(decimal['result'], 0.3)
        self.assertEqual(decimal['exact'], '3/10')

        recurring = self.ok('calculator', {'expression': '1/3'})
        self.assertEqual(recurring['exact'], '1/3')
        self.assertTrue(recurring['decimal'].startswith('0.3333333333'))

        trig = self.ok('calculator', {'expression': 'sin(30)', 'angle_unit': 'deg'}, 'req-deg-1')
        self.assertEqual(trig['request_id'], 'req-deg-1')
        self.assertAlmostEqual(trig['result'], 0.5)
        self.assertTrue(trig['verification']['independent'])

        implicit = self.ok('calculator', {'expression': '2(3 + 4)^2'})
        self.assertEqual(implicit['result'], 98)
        latex = self.ok('calculator', {'expression': r'\sin(30°) + \frac{1}{2}'})
        self.assertAlmostEqual(latex['result'], 1.0)
        self.assertTrue(latex['verification']['independent'])
        percent = self.ok('calculator', {'expression': '50% + 25%'})
        self.assertEqual(percent['result'], 0.75)
        fact = self.ok('calculator', {'expression': 'comb(10,3) + gcd(18,27)'})
        self.assertEqual(fact['result'], 129)

        batch = self.ok('calculator', {'expressions': ['2+2', '3*7', 'sqrt(16)']})
        self.assertEqual([item['value'] for item in batch['result']], [4, 21, 4])
        self.assertTrue(batch['verification']['all_items_passed'])

    def test_calculator_security_domain_and_resource_limits(self):
        self.expect_fail('calculator', {'expression': "__import__('os').system('whoami')"}, 'unsafe_expression')
        self.expect_fail('calculator', {'expression': '(1).__class__'}, 'unsafe_expression')
        self.expect_fail('calculator', {'expression': "round(1, __import__('os').getpid())"}, 'unsafe_expression')
        self.expect_fail('calculator', {'expression': 'x + 1'}, 'unknown_variable')
        self.expect_fail('calculator', {'expression': '1 / 0'}, 'domain_error')
        self.expect_fail('calculator', {'expression': 'sqrt(-4)'}, 'domain_error')
        self.expect_fail('calculator', {'expression': 'ln(0)'}, 'domain_error')
        self.expect_fail('calculator', {'expression': 'tan(90)', 'angle_unit': 'deg'}, 'domain_error')
        self.expect_fail('calculator', {'expression': '9^99999999'}, 'result_too_large')
        self.expect_fail('calculator', {'expression': 'factorial(5000)'}, 'result_too_large')
        self.expect_fail('calculator', {'expression': '(' * 60 + '1' + ')' * 60}, 'unsafe_expression')
        self.expect_fail('calculator', {'expression': '+'.join(['1'] * 200)}, 'unsafe_expression')
        self.expect_fail('calculator', {'expressions': [str(i) for i in range(11)]}, 'invalid_arguments')

    def test_symbolic_polynomial_operations_and_checks(self):
        expanded = self.ok('symbolic', {'operation': 'expand', 'expression': '(x-1)(x+2)^2'})
        self.assertEqual(expanded['result'], 'x^3 + 3*x^2 - 4')
        simplified = self.ok('symbolic', {'operation': 'simplify', 'expression': '0*x + 1*(x^2 + 2*x) - 0'})
        self.assertEqual(simplified['result'], 'x^2 + 2*x')

        factored = self.ok('symbolic', {'operation': 'factor', 'expression': 'x^3 - 6*x^2 + 11*x - 6'})
        self.assertEqual(factored['result'], '(x - 1)*(x - 2)*(x - 3)')
        self.assertTrue(factored['fully_factored_over_rationals'])
        scaled = self.ok('symbolic', {'operation': 'factor', 'expression': '2x - 1'})
        self.assertEqual(scaled['result'], '2*(x - 1/2)')
        residual = self.ok('symbolic', {'operation': 'factor', 'expression': 'x^4 + 1'})
        self.assertFalse(residual['fully_factored_over_rationals'])
        self.assertTrue(residual['verification']['passed'])

        derivative = self.ok('symbolic', {'operation': 'differentiate', 'expression': 'x^4 - 3*x^2', 'order': 2})
        self.assertEqual(derivative['result'], '12*x^2 - 6')
        trig_deriv = self.ok('symbolic', {'operation': 'differentiate', 'expression': 'sin(x^2) + ln(x)'})
        self.assertTrue(trig_deriv['verification']['independent'])
        self.assertIn('cos', trig_deriv['result'])

        integral = self.ok('symbolic', {'operation': 'integrate', 'expression': '3*x^2 - 2*x + 1'})
        self.assertEqual(integral['result'], 'x^3 - x^2 + x + C')
        unsupported = self.expect_fail('symbolic', {'operation': 'integrate', 'expression': 'sin(x)'}, 'unsupported_operation')
        self.assertTrue(unsupported['error']['retryable'])

    def test_symbolic_equations_exact_and_complex_roots(self):
        linear = self.ok('symbolic', {'operation': 'solve', 'expression': '2*x + 3 = 7'})
        self.assertEqual(linear['exact_rational_roots'], ['2'])
        quad = self.ok('symbolic', {'operation': 'solve', 'expression': '2*x^2 - 5*x = 3'})
        self.assertEqual(quad['real_roots'], [-0.5, 3.0])
        self.assertEqual(quad['exact_rational_roots'], ['-1/2', '3'])
        irrational = self.ok('symbolic', {'operation': 'solve', 'expression': 'x^2 - 2'})
        self.assertEqual(len(irrational['real_roots']), 2)
        self.assertIn('sqrt', irrational['exact_radical_form'])
        complex_q = self.ok('symbolic', {'operation': 'solve', 'expression': 'x^2 + 1 = 0'})
        self.assertEqual(complex_q['real_roots'], [])
        self.assertEqual(len(complex_q['complex_roots']), 2)
        self.assertIsNone(complex_q['exact_radical_form'])
        quartic = self.ok('symbolic', {'operation': 'solve', 'expression': 'x^4 - 5*x^2 + 4'})
        self.assertEqual(quartic['real_roots'], [-2.0, -1.0, 1.0, 2.0])
        nonpoly = self.expect_fail('symbolic', {'operation': 'solve', 'expression': 'sin(x) = 0'}, 'unsupported_operation')
        self.assertIn('numerical', nonpoly['error']['message'])
        identity = self.ok('symbolic', {'operation': 'solve', 'expression': 'x + 1 = x + 1'})
        self.assertEqual(identity['solution_set'], 'all_real_numbers')

    def test_numerical_roots_reject_poles_and_verify_quadrature(self):
        root = self.ok('numerical', {'operation': 'solve', 'function': 'x - cos(x)', 'lower': 0, 'upper': 1})
        self.assertAlmostEqual(root['root'], 0.7390851332, places=8)
        tangent = self.ok('numerical', {'operation': 'solve', 'function': '(x-1)^2', 'lower': 0, 'upper': 2})
        self.assertAlmostEqual(tangent['root'], 1.0, places=7)
        pole = self.expect_fail('numerical', {'operation': 'solve', 'function': '1/(x-1)', 'lower': 0, 'upper': 2})
        self.assertIn(pole['error']['code'], ('non_convergent', 'domain_error'))
        bad_interval = self.expect_fail('numerical', {'operation': 'solve', 'function': 'x-1', 'lower': 2, 'upper': 1}, 'invalid_arguments')

        integral = self.ok('numerical', {'operation': 'integrate', 'function': 'exp(-x^2)', 'lower': 0, 'upper': 1})
        self.assertAlmostEqual(integral['integral'], 0.746824132812427, places=10)
        self.assertTrue(integral['verification']['independent'])
        singular = self.expect_fail('numerical', {'operation': 'integrate', 'function': '1/(x-0.5)', 'lower': 0, 'upper': 1})
        self.assertIn(singular['error']['code'], ('domain_error', 'verification_failed', 'non_convergent'))

    def test_numerical_optimization_and_linear_system(self):
        optimum = self.ok('numerical', {'operation': 'minimize', 'function': '(x-2)^2 + 1', 'lower': -5, 'upper': 10})
        self.assertAlmostEqual(optimum['x'], 2.0, places=4)
        self.assertAlmostEqual(optimum['optimum'], 1.0, places=7)
        maximum = self.ok('numerical', {'operation': 'minimize', 'function': '-(x-3)^2 + 5', 'lower': -2, 'upper': 8, 'goal': 'max'})
        self.assertAlmostEqual(maximum['x'], 3.0, places=4)
        self.assertAlmostEqual(maximum['optimum'], 5.0, places=6)

        system = self.ok('numerical', {'operation': 'linear_system', 'matrix': [[2, 1], [1, 3]], 'vector': [5, 10]})
        self.assertAlmostEqual(system['solution'][0], 1.0, places=12)
        self.assertAlmostEqual(system['solution'][1], 3.0, places=12)
        self.assertLess(system['verification']['max_residual'], 1e-12)
        self.expect_fail('numerical', {'operation': 'linear_system', 'matrix': [[1, 2], [2, 4]], 'vector': [3, 6]}, 'singular_matrix')
        self.expect_fail('numerical', {'operation': 'linear_system', 'matrix': [[1, 2]], 'vector': [1]}, 'invalid_arguments')

    def test_envelope_catalog_and_alias_contract(self):
        unknown = execute_tool('not-a-tool', {}, 'bad-id')
        self.assertFalse(unknown['ok'])
        self.assertEqual(unknown['error']['code'], 'unknown_tool')
        alias = self.ok('calc', {'query': '6*7'})
        self.assertEqual(alias['tool'], 'calculator')
        self.assertEqual(alias['result'], 42)
        self.assertEqual(len(alias['request_id']), 16)
        self.expect_fail('calculator', {'expression': '1+1', 'unexpected': 1}, 'invalid_arguments')

        catalog = tool_catalog()
        self.assertTrue(catalog['offline'])
        self.assertEqual([t['name'] for t in catalog['tools']], list(TOOL_NAMES))
        json.dumps(catalog, ensure_ascii=False, allow_nan=False)
        for tool in catalog['tools']:
            self.assertTrue(tool['scenarios'] and tool['not_for'] and tool['input_schema'])
            for example in tool['examples']:
                self.ok(example['tool'], example['arguments'])

    def test_tool_call_parser_formats_and_non_interference(self):
        one = parse_tool_calls('<tool_call>{"name":"calculator","arguments":{"expression":"2+2"}}</tool_call>')
        self.assertTrue(one['had_syntax'])
        self.assertFalse(one['errors'])
        self.assertEqual(one['calls'][0]['name'], 'calculator')

        multi = parse_tool_calls(
            '<think>先算两项</think>\n'
            '<tool_call>{"name":"calculator","arguments":"{\\"expression\\":\\"1+1\\"}"}</tool_call>\n'
            '<tool_call>{"tool":"numerical","lower":0,"upper":1,"function":"x^2"}</tool_call>')
        self.assertEqual(len(multi['calls']), 2)
        self.assertEqual(multi['calls'][1]['arguments']['lower'], 0)

        fenced = parse_tool_calls('我先算一下：\n```json\n{"name":"symbolic","arguments":{"operation":"solve","expression":"x=1"}}\n```')
        self.assertTrue(fenced['had_syntax'])
        self.assertEqual(fenced['calls'][0]['name'], 'symbolic')
        marker = parse_tool_calls('FINEDU_TOOL: {"name":"calculator","arguments":{"expression":"3*3"}}\n')
        self.assertTrue(marker['had_syntax'])
        self.assertEqual(len(marker['calls']), 1)

        ordinary = parse_tool_calls('这是配置示例：{"name":"张三","age":18}，以及 $x+1$。')
        self.assertFalse(ordinary['had_syntax'])
        broken = parse_tool_calls('<tool_call>{"name":"calculator", broken</tool_call>')
        self.assertTrue(broken['had_syntax'])
        self.assertTrue(broken['errors'])
        unknown = parse_tool_calls('<tool_call>{"name":"shell","arguments":{}}</tool_call>')
        self.assertTrue(unknown['had_syntax'])
        self.assertEqual(execute_tool(unknown['calls'][0]['name'], {})['error']['code'], 'unknown_tool')


class _FakeProcess:
    returncode = None
    active_exe = None

    def kill(self):
        pass

    async def communicate(self):
        return b'', b''

    async def wait(self):
        return 0


class LocalAIToolLoopTests(unittest.IsolatedAsyncioTestCase):
    async def run_script(self, script, *, prompt='请精确计算这个数学问题', enable_tools=True, history=None):
        sessions = SimpleNamespace(get=lambda token: token if token == 'tok' else None)
        ai = LocalAI(sessions)
        ai.worker = _FakeProcess()
        ai.owner = 'tok'
        ai.preference = 'cpu'
        ai.active_exe = ai.exe
        job = Job(state='running')
        job.usage.begin()
        ai.jobs[job.id] = ('tok', job)
        ai.traces[job.id] = []
        requests = []
        remaining = list(script)
        header = (8192, 2048, 4, 0, 0)

        async def fake_start(_self, proc, turns):
            clean = copy.deepcopy(turns)
            self.assertLessEqual(len(clean), MAX_MODEL_ITEMS)
            self.assertEqual(len(clean) % 2, 1, 'model input must be alternating pairs plus current user turn')
            self.assertTrue(all(clean))
            requests.append(clean)
            return header

        async def fake_finish(_self, proc, job_arg=None, *, stream=False):
            self.assertTrue(remaining, 'model output script exhausted')
            text = remaining.pop(0)
            if stream and job_arg is not None:
                job_arg.answer += text
            return text

        with patch.object(LocalAI, '_start_exchange', new=fake_start), \
                patch.object(LocalAI, '_finish_exchange', new=fake_finish):
            await ai.generate(job, 'tok', list(history or []) + [prompt], 'cpu', enable_tools)
        return ai, job, requests, remaining

    async def test_single_tool_delegation_hides_protocol_and_exposes_trace(self):
        call = '<tool_call>{"name":"calculator","arguments":{"expression":"123456789*987654321"}}</tool_call>'
        final = '精确乘积为 $121932631112635269$。'
        ai, job, requests, left = await self.run_script([call, final])
        self.assertEqual(left, [])
        self.assertEqual(job.state, 'completed', job.error)
        self.assertEqual(job.answer, final)
        self.assertEqual(len(requests), 2)
        self.assertIn('[离线计算工具规则]', requests[0][-1])
        self.assertIn('123456789*987654321', requests[1][-2])
        self.assertIn('[TOOL_RESULTS]', requests[1][-1])
        self.assertIn('121932631112635269', requests[1][-1])
        view = ai.lookup('tok', job.id)
        self.assertEqual(len(view['toolCalls']), 1)
        trace = view['toolCalls'][0]
        self.assertEqual(trace['tool'], 'calculator')
        self.assertTrue(trace['ok'] and trace['verified'])
        self.assertEqual(view['localProfile']['toolRounds'], 1)
        self.assertEqual(view['usage']['steps'], 2)

    async def test_sequential_dependent_rounds_and_long_history_compaction(self):
        script = [
            '<tool_call>{"name":"calculator","arguments":{"expression":"20+22"}}</tool_call>',
            '<tool_call>{"name":"calculator","arguments":{"expression":"42*3"}}</tool_call>',
            '两轮结果依次为 42 和 126。',
        ]
        history = [m for i in range(1, 12) for m in (f'第{i}问', f'第{i}答')]
        ai, job, requests, _ = await self.run_script(script, history=history)
        self.assertEqual(job.state, 'completed', job.error)
        self.assertEqual(job.answer, '两轮结果依次为 42 和 126。')
        self.assertEqual(len(requests), 3)
        for req in requests:
            self.assertLessEqual(len(req), MAX_MODEL_ITEMS)
        self.assertIn('126', requests[2][-1])
        self.assertTrue(any('42' in message for req in requests for message in req))
        self.assertEqual(ai.profiles[job.id]['toolRounds'], 2)

    async def test_malformed_json_and_math_domain_error_are_corrected(self):
        script = [
            '<tool_call>{"name":"calculator","arguments": broken</tool_call>',
            '<tool_call>{"name":"calculator","arguments":{"expression":"sqrt(-1)"}}</tool_call>',
            '<tool_call>{"name":"calculator","arguments":{"expression":"sqrt(81)"}}</tool_call>',
            '修正后算术平方根是 9。',
        ]
        ai, job, requests, _ = await self.run_script(script)
        self.assertEqual(job.state, 'completed', job.error)
        self.assertEqual(job.answer, '修正后算术平方根是 9。')
        trace = ai.lookup('tok', job.id)['toolCalls']
        self.assertEqual(len(trace), 3)  # protocol error + failed domain call + corrected verified call
        self.assertEqual(trace[0]['errorCode'], 'invalid_tool_call')
        self.assertEqual(trace[1]['errorCode'], 'domain_error')
        self.assertTrue(trace[2]['verified'])
        self.assertIn('invalid_tool_call', requests[1][-1])
        self.assertIn('domain_error', requests[2][-1])
        self.assertNotIn('<tool_call>', job.answer)

    async def test_budget_exhaustion_forces_final_answer_without_tools(self):
        call = '<tool_call>{"name":"calculator","arguments":{"expression":"1+1"}}</tool_call>'
        script = [call] * 5 + ['预算内已知 1+1=2，其余未验证计算不再继续。']
        ai, job, requests, left = await self.run_script(script)
        self.assertEqual(left, [])
        self.assertEqual(job.state, 'completed', job.error)
        self.assertEqual(job.answer, '预算内已知 1+1=2，其余未验证计算不再继续。')
        self.assertEqual(len(requests), 6)  # initial + 4 tool rounds + forced synthesis
        self.assertIn('预算已用完', requests[-1][-1])
        self.assertEqual(len(ai.lookup('tok', job.id)['toolCalls']), 4)

    async def test_still_emitting_tools_after_budget_fails_cleanly(self):
        call = '<tool_call>{"name":"calculator","arguments":{"expression":"1+1"}}</tool_call>'
        _, job, _, _ = await self.run_script([call] * 6)
        self.assertEqual(job.state, 'failed')
        self.assertIn('工具调用预算', job.error)
        self.assertNotIn('<tool_call>', job.answer)

    async def test_enable_tools_false_keeps_single_round_streaming(self):
        text = '普通回答，不需要工具。'
        ai, job, requests, _ = await self.run_script([text], enable_tools=False)
        self.assertEqual(job.state, 'completed', job.error)
        self.assertEqual(job.answer, text)
        self.assertEqual(len(requests), 1)
        self.assertNotIn('[离线计算工具规则]', requests[0][-1])
        self.assertEqual(ai.lookup('tok', job.id)['toolCalls'], [])

    async def test_real_subprocess_pipe_framing_across_tool_rounds(self):
        import sys
        worker_script = r'''
import struct, sys
stdin, stdout = sys.stdin.buffer, sys.stdout.buffer
req = 0
while True:
    raw_len = stdin.read(4)
    if not raw_len:
        break
    size = struct.unpack('<I', raw_len)[0]
    payload = stdin.read(size)
    items = [part.decode('utf-8') for part in payload[:-1].split(b'\x00')]
    assert len(items) % 2 == 1 and items[-1]
    req += 1
    stdout.write(struct.pack('<5I', 8192, 2048, 4, req * 7, 0))
    if req == 1:
        text = '<tool_call>{"name":"calculator","arguments":{"expression":"6*7"}}</tool_call>'
    else:
        assert items[-2].startswith('<tool_call>')
        assert '[TOOL_RESULTS]' in items[-1] and '"42"' in items[-1]
        text = '工具核验后的乘积是 42。'
    data = text.encode('utf-8')
    mid = len(data) // 2
    for piece in (data[:mid], data[mid:]):
        stdout.write(struct.pack('<I', len(piece)) + piece)
    stdout.write(struct.pack('<I', 0))
    stdout.flush()
'''
        sessions = SimpleNamespace(get=lambda token: token)
        ai = LocalAI(sessions)
        ai.worker = await asyncio.create_subprocess_exec(
            sys.executable, '-u', '-c', worker_script,
            stdin=asyncio.subprocess.PIPE, stdout=asyncio.subprocess.PIPE, stderr=asyncio.subprocess.PIPE)
        ai.owner = 'tok'
        ai.preference = 'cpu'
        ai.active_exe = ai.exe
        job = Job(state='running')
        job.usage.begin()
        ai.jobs[job.id] = ('tok', job)
        ai.traces[job.id] = []
        try:
            async with asyncio.timeout(30):
                await ai.generate(job, 'tok', ['计算 6*7'], 'cpu', True)
            self.assertEqual(job.state, 'completed', job.error)
            self.assertEqual(job.answer, '工具核验后的乘积是 42。')
            self.assertEqual(job.usage.steps, 2)
            self.assertTrue(ai.traces[job.id][0]['verified'])
        finally:
            await ai.release()


class LocalToolAPITests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        # The sandbox runtime denies directory rmdir; keep artifacts under ignored .runtime/ and
        # avoid TemporaryDirectory cleanup while exercising the real FastAPI routes/middleware.
        root = Path('.runtime') / 'test-math-tools' / uuid4().hex
        root.mkdir(parents=True, exist_ok=True)
        self.root = root
        store = AccountStore(root / 'account.sqlite3')
        patcher = patch('backend.accounts.AccountStore.ensure', return_value=None)
        patcher.start()
        self.addCleanup(patcher.stop)
        self.lease = object()
        get_patcher = patch.object(OfflineSessions, 'get',
                                   side_effect=lambda token: self.lease if token == 'offline.test' else None)
        get_patcher.start()
        self.addCleanup(get_patcher.stop)
        api = create_app('sandbox', Vault(root / 'secret.dpapi'), httpx.MockTransport(None), store)
        self.api = api
        self.client = httpx.AsyncClient(
            transport=httpx.ASGITransport(app=api), base_url='http://test',
            headers={'X-FinEdu-Session': 'sandbox', 'X-FinEdu-Auth': 'offline.test'})

    async def asyncTearDown(self):
        await self.client.aclose()

    async def test_catalog_and_direct_execute_routes_work_without_gguf(self):
        with patch.object(LocalAI, 'check', side_effect=AssertionError('direct tools must not need GGUF')):
            catalog = await self.client.get('/local/tools')
            self.assertEqual(catalog.status_code, 200, catalog.text)
            self.assertEqual([t['name'] for t in catalog.json()['tools']], list(TOOL_NAMES))

            response = await self.client.post('/local/tools/execute', json={
                'tool': 'calculator', 'arguments': {'expression': '355/113'}, 'request_id': 'client-call-42'})
            self.assertEqual(response.status_code, 200, response.text)
            data = response.json()
            self.assertTrue(data['ok'])
            self.assertEqual(data['request_id'], 'client-call-42')
            self.assertEqual(data['exact'], '355/113')

            bad_math = await self.client.post('/local/tools/execute', json={
                'tool': 'calculator', 'arguments': {'expression': '1/0'}})
            self.assertEqual(bad_math.status_code, 200)
            self.assertFalse(bad_math.json()['ok'])
            self.assertEqual(bad_math.json()['error']['code'], 'domain_error')

            unknown_field = await self.client.post('/local/tools/execute', json={
                'tool': 'calculator', 'arguments': {'expression': '1+1'}, 'extra': 1})
            self.assertEqual(unknown_field.status_code, 422)

    async def test_local_routes_require_active_offline_lease_and_keep_other_routes_closed(self):
        anonymous = await self.client.get('/local/tools', headers={'X-FinEdu-Auth': ''})
        self.assertEqual(anonymous.status_code, 401)
        expired = await self.client.post('/local/tools/execute',
                                         headers={'X-FinEdu-Auth': 'offline.expired'},
                                         json={'tool': 'calculator', 'arguments': {'expression': '1+1'}})
        self.assertEqual(expired.status_code, 401)

        # A valid offline lease can use only the explicit local tool/jobs routes, not cloud or key APIs.
        self.assertEqual((await self.client.post('/jobs', json={})).status_code, 403)
        self.assertEqual((await self.client.put('/key', json={})).status_code, 403)

    async def test_local_jobs_enable_tools_flag_is_forwarded_and_validated(self):
        captured = {}

        def fake_submit(token, data):
            captured['token'] = token
            captured['enable_tools'] = data.enable_tools
            return {'id': 'a' * 32, 'state': 'running', 'answer': '', 'error': '', 'toolCalls': []}

        with patch.object(LocalAI, 'submit', side_effect=fake_submit):
            default_req = await self.client.post('/local/jobs', json={'prompt': '求 1+1'})
            self.assertEqual(default_req.status_code, 202, default_req.text)
            self.assertTrue(captured['enable_tools'])
            self.assertEqual(captured['token'], 'offline.test')

            disabled = await self.client.post('/local/jobs', json={'prompt': '1+1', 'enable_tools': False})
            self.assertEqual(disabled.status_code, 202)
            self.assertFalse(captured['enable_tools'])

            invalid = await self.client.post('/local/jobs', json={'prompt': '1+1', 'enable_tools': 'maybe'})
            self.assertIn(invalid.status_code, (400, 422))

        # Job views and poll results carry the tool trace field for typed desktop clients.
        ai = LocalAI(SimpleNamespace(get=lambda token: token))
        ai.jobs['b' * 32] = ('tok', Job(state='completed', answer='42'))
        ai.traces['b' * 32] = [{'id': 't1', 'tool': 'calculator', 'ok': True, 'verified': True}]
        view = ai.lookup('tok', 'b' * 32)
        self.assertEqual(view['toolCalls'][0]['tool'], 'calculator')
        error = error_envelope('calculator', 'domain_error', '除数为零', 'r1')
        self.assertFalse(error['verification']['passed'])


class RealModelToolIntegrationTests(unittest.IsolatedAsyncioTestCase):
    @unittest.skipUnless(os.getenv('FINEDU_TEST_LOCAL_AI') == '1' and os.getenv('FINEDU_TEST_MATH_TOOLS') == '1',
                         'requires bundled GGUF and FINEDU_TEST_MATH_TOOLS=1')
    async def test_real_model_delegates_and_uses_verified_tool_result(self):
        import tempfile
        from backend.offline import OfflineGrants  # noqa: F401 - exercised through create_app

        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        root = Path(folder.name)
        api = create_app('sandbox', Vault(root / 'secret.dpapi'), httpx.MockTransport(None),
                         AccountStore(root / 'account.sqlite3'))
        async with api.router.lifespan_context(api):
            async with httpx.AsyncClient(transport=httpx.ASGITransport(app=api), base_url='http://test',
                                         headers={'X-FinEdu-Session': 'sandbox'}) as client:
                body = dpapi('student'.encode('utf-16-le'), decrypt=False)
                params = {'username': 'student', 'mode': 'enable', 'replace': 'true'}
                enabled = await client.post('/auth/login', content=body, params=params)
                self.assertEqual(enabled.status_code, 200, enabled.text)
                offline = await client.post('/auth/login', content=body, params={'username': 'student', 'mode': 'offline', 'replace': 'true'})
                self.assertEqual(offline.status_code, 200, offline.text)
                client.headers['X-FinEdu-Auth'] = offline.json()['token']
                start = await client.post('/local/jobs', json={
                    'prompt': '请调用计算工具精确计算 123456789 × 987654321，并只给出最终乘积与一句简短说明。',
                    'enable_tools': True, 'backend': os.getenv('FINEDU_TEST_ENGINE', 'auto')})
                self.assertEqual(start.status_code, 202, start.text)
                path = '/local/jobs/' + start.json()['id']
                async with asyncio.timeout(360):
                    while True:
                        await asyncio.sleep(0.2)
                        job = (await client.get(path)).json()
                        if job['state'] != 'running':
                            break
                self.assertEqual(job['state'], 'completed', job)
                self.assertTrue(job['toolCalls'], job)
                self.assertTrue(any(t['verified'] for t in job['toolCalls']), job['toolCalls'])
                self.assertNotIn('<tool_call>', job['answer'])
                self.assertIn('121932631112635269', job['answer'])


if __name__ == '__main__':
    unittest.main()
