"""Phase 3A：Studio 引用字段的精确存储、回显、边界拒绝与隔离回归。"""
from __future__ import annotations

import unittest
from unittest import mock

from backend.studio_core import MAX_QUOTE, VALIDATION_MESSAGE, StudioInvalid

from tests.test_studio_store import StudioBase, finish_turn, make_store, start_turn


class StudioQuoteTests(StudioBase):
    def test_quote_is_separate_exact_and_survives_restart(self) -> None:
        learning = self.root / 'learning.sqlite3'
        account = self.root / 'account.sqlite3'
        learning.write_bytes(b'LEARNING-SENTINEL-PHASE3')
        account.write_bytes(b'ACCOUNT-SENTINEL-PHASE3')
        notebook_before = self.student.notebook_meta()

        quote = '•\t第一年利息是 30 元。\n•\t每年结算一次。\n\n复利是把前一期的利息也计入本金。'
        prompt = '请只根据我选中的两条，说明复利与单利的不同。'
        sid = self.student.create_session({'title': '引用回归'})['session']['id']
        tid = start_turn(self.student, sid, 'coach', prompt, quote=quote)

        queued = self.student.get_turn(tid)['turn']
        self.assertEqual(queued['state'], 'queued')
        self.assertEqual(queued['userMessage']['quote'], quote)
        self.assertEqual(queued['userMessage']['content'], prompt)
        self.assertNotIn(quote, queued['userMessage']['content'])

        # 提问与引用同时进入生成计划，但分区出现且引用保持完整、仅出现一次。
        plan = self.student.plan_generation(sid, tid)
        self.assertIn(f'【当前问题｜来源：本轮学生提问】\n{prompt}', plan['prompt'])
        self.assertIn(
            f'【引用文本｜来源：本轮提问中引用的文本（用户主动选择，共 1 项）】\n{quote}',
            plan['prompt'],
        )
        self.assertEqual(plan['prompt'].count(quote), 1)

        finish_turn(self.student, sid, tid, '复利会把已产生的利息计入下一期本金。')
        done = self.student.get_turn(tid)['turn']
        self.assertEqual(done['userMessage']['quote'], quote)
        self.assertEqual(done['userMessage']['content'], prompt)
        self.assertEqual(done['assistantMessage']['content'], '复利会把已产生的利息计入下一期本金。')

        # 发送失败只改变轮次状态，引用与问题原样保留，供重试恢复。
        failed_quote = '一次函数 y = 2x + 1 的斜率是 2。\n截距是 (0, 1)。'
        failed_prompt = '请点评我的思路。'
        failed_tid = start_turn(self.student, sid, 'practice', failed_prompt, quote=failed_quote)
        self.student.fail_turn(failed_tid, {'state': 'failed', 'error': '网络中断'})
        failed = self.student.get_turn(failed_tid)['turn']
        self.assertEqual(failed['state'], 'failed')
        self.assertEqual(failed['userMessage']['quote'], failed_quote)
        self.assertEqual(failed['userMessage']['content'], failed_prompt)

        # 教师端同样独立保存引用，生成计划使用教师任务分区。
        teacher_quote = '【教师用】请学生比较一次函数与正比例函数的区别。\n注意：不直接给出答案。'
        teacher_prompt = '围绕一次函数设计 5 分钟课堂提问。'
        teacher_sid = self.teacher.create_session({})['session']['id']
        teacher_tid = start_turn(self.teacher, teacher_sid, 'design', teacher_prompt, quote=teacher_quote)
        teacher_plan = self.teacher.plan_generation(teacher_sid, teacher_tid)
        self.assertIn(f'【当前任务｜来源：本轮教师输入】\n{teacher_prompt}', teacher_plan['prompt'])
        self.assertIn(
            f'【引用文本｜来源：本轮提问中引用的文本（用户主动选择，共 1 项）】\n{teacher_quote}',
            teacher_plan['prompt'],
        )
        finish_turn(self.teacher, teacher_sid, teacher_tid, '可先让学生口述两者图象差异。')

        # 新 Store 实例模拟重启：按轮次原样回显学生/教师引用，包括失败轮次。
        restarted_student = make_store(self.root, 'student')
        restarted_teacher = make_store(self.root, 'teacher')
        student_turns = {t['id']: t for t in restarted_student.session_turns(sid, 1, 20)['items']}
        self.assertEqual(student_turns[tid]['userMessage']['quote'], quote)
        self.assertEqual(student_turns[tid]['userMessage']['content'], prompt)
        self.assertEqual(student_turns[failed_tid]['userMessage']['quote'], failed_quote)
        self.assertEqual(student_turns[failed_tid]['userMessage']['content'], failed_prompt)
        self.assertEqual(student_turns[tid]['assistantMessage']['content'], '复利会把已产生的利息计入下一期本金。')
        teacher_turn = restarted_teacher.get_turn(teacher_tid)['turn']
        self.assertEqual(teacher_turn['userMessage']['quote'], teacher_quote)
        self.assertEqual(teacher_turn['userMessage']['content'], teacher_prompt)

        # 引用只属于 Studio 对话：不写学习档案/账号库，也不产生整理本条目或标签。
        self.assertEqual(learning.read_bytes(), b'LEARNING-SENTINEL-PHASE3')
        self.assertEqual(account.read_bytes(), b'ACCOUNT-SENTINEL-PHASE3')
        self.assertEqual(self.student.notebook_meta(), notebook_before)
        self.assertEqual(self.student.notebook_meta()['total'], 0)

    def test_quote_limit_is_rejected_not_truncated(self) -> None:
        sid = self.student.create_session({})['session']['id']
        over = '引' * (MAX_QUOTE + 1)

        # 提问、开始轮次和导入都拒绝超限引用，且不产生任何半成品数据。
        with self.assertRaises(StudioInvalid) as ctx:
            start_turn(self.student, sid, 'coach', '超限提问', quote=over)
        self.assertEqual(str(ctx.exception), VALIDATION_MESSAGE)
        self.assertEqual(self.student.session_turns(sid, 1, 20)['total'], 0)
        with self.assertRaises(StudioInvalid):
            start_turn(self.student, sid, 'coach', '非字符串引用', quote=123)  # type: ignore[arg-type]
        self.assertEqual(self.student.session_turns(sid, 1, 20)['total'], 0)

        before_sessions = self.student.list_sessions(1, 50)['total']
        with self.assertRaises(StudioInvalid):
            self.student.import_turn(sid, {'action': 'coach', 'prompt': '导入', 'quote': over, 'answer': '回答'})
        with self.assertRaises(StudioInvalid):
            self.student.import_any({'sessionId': sid, 'action': 'coach', 'prompt': '导入', 'quote': over, 'answer': '回答'})
        with self.assertRaises(StudioInvalid):
            self.student.import_any({'action': 'coach', 'prompt': '新建导入', 'quote': over, 'answer': '回答'})
        self.assertEqual(self.student.session_turns(sid, 1, 20)['total'], 0)
        self.assertEqual(self.student.list_sessions(1, 50)['total'], before_sessions)

        # 正好达到上限的引用完整保留并完整进入计划，不丢失任何字符。
        exact = ('复利\n' * 666) + '本。'
        self.assertEqual(len(exact), MAX_QUOTE)
        tid = start_turn(self.student, sid, 'coach', '边界引用', quote=exact)
        self.assertEqual(self.student.get_turn(tid)['turn']['userMessage']['quote'], exact)
        plan = self.student.plan_generation(sid, tid)
        self.assertIn(exact, plan['prompt'])
        self.assertGreater(len(plan['prompt']), MAX_QUOTE)

        # 模拟旧数据中遗留的超长引用：认领阶段先拒绝且不转 running，计划阶段也不截断。
        legacy_quote = '旧' * 20
        legacy_tid = start_turn(self.student, sid, 'coach', '旧数据轮次', quote=legacy_quote)
        with mock.patch('backend.studio.MAX_QUOTE', 10):
            with self.assertRaises(StudioInvalid) as claim_ctx:
                self.student.claim_generation(sid, legacy_tid)
            self.assertIn('未截断', str(claim_ctx.exception))
            self.assertEqual(self.student.get_turn(legacy_tid)['turn']['state'], 'queued')
            with self.assertRaises(StudioInvalid) as plan_ctx:
                self.student.plan_generation(sid, legacy_tid)
            self.assertIn('未截断', str(plan_ctx.exception))
            self.assertEqual(self.student.get_turn(legacy_tid)['turn']['state'], 'queued')
        # 恢复正常上限后旧轮次仍可认领，引用未被改写。
        finish_turn(self.student, sid, legacy_tid, '恢复后的回答')
        self.assertEqual(self.student.get_turn(legacy_tid)['turn']['userMessage']['quote'], legacy_quote)

    def test_import_paths_preserve_quote_and_history(self) -> None:
        sid = self.student.create_session({})['session']['id']
        quote = '“先验算，再下结论。”\n•\t第一步：去括号\n•\t第二步：移项'

        imported = self.student.import_turn(
            sid,
            {'action': 'coach', 'prompt': '旧路径学生提问', 'quote': quote, 'answer': '旧路径学生回答'},
        )['turn']
        self.assertEqual(imported['userMessage']['quote'], quote)
        self.assertEqual(imported['userMessage']['content'], '旧路径学生提问')
        self.assertEqual(imported['state'], 'completed')

        fresh = self.student.import_any(
            {'action': 'review', 'prompt': '自动建会话的导入', 'quote': quote, 'answer': '自动建会话回答'}
        )['turn']
        merged = self.student.import_any(
            {'sessionId': sid, 'action': 'practice', 'prompt': '并入既有会话', 'quote': quote, 'answer': '并入回答'}
        )['turn']
        self.assertEqual(fresh['userMessage']['quote'], quote)
        self.assertEqual(merged['userMessage']['quote'], quote)

        restarted = make_store(self.root, 'student')
        turns = {t['id']: t for t in restarted.session_turns(sid, 1, 20)['items']}
        self.assertEqual(turns[imported['id']]['userMessage']['quote'], quote)
        self.assertEqual(turns[merged['id']]['userMessage']['quote'], quote)
        self.assertEqual(restarted.get_turn(fresh['id'])['turn']['userMessage']['quote'], quote)

        # 导入后仍保留原动作，引用不并入提问正文。
        self.assertEqual(imported['action'], 'coach')
        self.assertEqual(fresh['action'], 'review')
        self.assertEqual(merged['action'], 'practice')
        self.assertEqual(imported['userMessage']['content'], '旧路径学生提问')


if __name__ == '__main__':
    unittest.main()
