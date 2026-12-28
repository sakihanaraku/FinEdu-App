"""6A/6C 补充：指定版本等待绑定稳定、确认独立、同文第二处与逐项决定。

全部为内存虚构数据，不调用模型或网络。
"""
from __future__ import annotations

import unittest

from tests.test_round2_learning import Base


class StageBindingTests(Base):
    """6A/2C：阶段依据稳定绑定；等待锁定选中的在途生成任务（taskId），不按版本序号认领。"""

    def stages(self, s, pid='p1'):
        return self.ok(s, 'GET', f'/round2/outcomes/projects/{pid}/stages')

    def bind(self, s, stage, payload, pid='p1'):
        return self.ok(s, 'POST', f'/round2/outcomes/projects/{pid}/stages/{stage}/binding', json=payload)

    def bind_err(self, s, stage, payload, expect=422, pid='p1'):
        return self.err(s, 'POST', f'/round2/outcomes/projects/{pid}/stages/{stage}/binding', json=payload, expect=expect)

    def confirm(self, s, stage, confirmed=True, pid='p1'):
        return self.ok(s, 'POST', f'/round2/outcomes/projects/{pid}/stages/{stage}/confirm', json={'confirmed': confirmed})

    def register(self, s, task_id, kind='lesson', pid='p1'):
        return self.ok(s, 'POST', f'/round2/outcomes/projects/{pid}/gen-tasks',
                       json={'taskId': task_id, 'kind': kind})['task']

    def finish(self, s, task_id, state, pid='p1'):
        return self.ok(s, 'POST', f'/round2/outcomes/projects/{pid}/gen-tasks/{task_id}/finish', json={'state': state})

    def row(self, s, stage, pid='p1'):
        return next(x for x in self.stages(s, pid)['stages'] if x['stage'] == stage)

    def test_wait_locks_selected_task_and_same_number_other_task_cannot_substitute(self):
        s = self.store()
        v1 = self.v(s, 'p1', 'lesson', '第一版', '第1版教案')
        v2 = self.v(s, 'p1', 'lesson', '第二版', '第2版教案')
        self.adopt(s, 'p1', v2['id'])

        # 只给 expectedNumber、不锁定具体在途任务：服务端拒绝，不落等待记录。
        plain = self.bind_err(s, 'exercise', {'mode': 'version', 'expectedNumber': 3})
        self.assertEqual(plain.get('code'), 'invalid')
        self.assertEqual(self.row(s, 'exercise')['status'], 'unbound')
        self.assertEqual(self.row(s, 'exercise')['mode'], '')
        missing = self.bind_err(s, 'exercise', {'mode': 'version', 'taskId': 'job-does-not-exist'}, expect=409)
        self.assertEqual(missing.get('code'), 'dependency_unavailable')

        t1 = self.register(s, 'job-wait-a')
        self.assertEqual((t1['state'], t1['targetNumber'], t1['kind']), ('running', 3, 'lesson'))
        t2 = self.register(s, 'job-wait-b')
        self.assertEqual((t2['state'], t2['targetNumber']), ('running', 4))
        before = self.bind(s, 'exercise', {'mode': 'version', 'taskId': 'job-wait-a'})
        b = before['binding']
        self.assertEqual(b['status'], 'waiting')
        self.assertEqual(b['waitTaskId'], 'job-wait-a')
        self.assertEqual(b['expectedNumber'], 3)
        self.assertFalse(b['canStart'])
        listed = [(t['taskId'], t['targetNumber'], t['state']) for t in self.stages(s)['lessonTasks']]
        self.assertEqual(listed, [('job-wait-a', 3, 'running'), ('job-wait-b', 4, 'running')])
        # 等待只是记录：不形成版本、不产生下游任务。
        self.assertEqual(len(self.ok(s, 'GET', '/round2/outcomes/projects/p1/versions')['items']), 2)

        # 等待期间不能确认该阶段，也不能抢先生成练习版本。
        waiting = self.err(s, 'POST', '/round2/outcomes/projects/p1/stages/exercise/confirm',
                           json={'confirmed': True}, expect=409)
        self.assertEqual(waiting.get('code'), 'stage_waiting')
        blocked = self.err(s, 'POST', '/round2/outcomes/projects/p1/versions',
                           json={'kind': 'exercise', 'title': '练习', 'content': '不应形成'}, expect=409)
        self.assertEqual(blocked.get('code'), 'stage_waiting')
        self.assertFalse(self.row(s, 'exercise')['confirmed'])

        # 同号的其它任务：T2 产出了编号 3 的教案版本，但它不是被选中的 T1，不能顶替本次等待。
        other_v3 = self.v(s, 'p1', 'lesson', '第三版（另一任务）', '另一任务产出的第3版', generatedByTaskId='job-wait-b')
        self.assertEqual(other_v3['number'], 3)
        self.assertEqual(other_v3['generatedByTaskId'], 'job-wait-b')
        still = self.row(s, 'exercise')
        self.assertEqual(still['status'], 'waiting')
        self.assertEqual(still['boundVersionId'], '')
        self.assertEqual(still['waitTaskId'], 'job-wait-a')
        self.assertEqual(self.stages(s)['adoptedLessonVersionId'], v2['id'])

        # 被选中的 T1 真正产出自己的版本（即使编号变成 4）才就绪，且不要求被采用。
        own = self.v(s, 'p1', 'lesson', '第三版（被选任务）', 'T1 产出的教案', generatedByTaskId='job-wait-a')
        self.assertEqual(own['number'], 4)
        after = self.row(s, 'exercise')
        self.assertEqual(after['status'], 'ready')
        self.assertEqual(after['boundVersionId'], own['id'])
        self.assertEqual(after['boundVersionNumber'], 4)
        self.assertEqual(after['expectedNumber'], 3)  # expectedNumber 仍是登记时的目标；以 waitTaskId 为准
        self.assertFalse(after['boundAdopted'])
        self.assertEqual(after['waitTaskId'], 'job-wait-a')
        self.assertEqual(self.stages(s)['adoptedLessonVersionId'], v2['id'])
        self.assertEqual([t['taskId'] for t in self.stages(s)['lessonTasks']], ['job-wait-a', 'job-wait-b'])

        # 之后的手工第 5 版、采用第 5 版都不抢走已稳定的 T1 绑定，也不改变采用。
        v5 = self.v(s, 'p1', 'lesson', '第五版', '第5版教案')
        self.assertEqual(v5['number'], 5)
        self.adopt(s, 'p1', v5['id'])
        later = self.row(s, 'exercise')
        self.assertEqual(later['status'], 'ready')
        self.assertEqual(later['boundVersionId'], own['id'])
        self.assertEqual(self.stages(s)['adoptedLessonNumber'], 5)
        self.assertEqual(self.stages(s)['adoptedLessonVersionId'], v5['id'])

        # 确认阶段独立：只改 exercise 确认，不改采用与绑定，不伪造复测确认。
        done = self.confirm(s, 'exercise')
        done_ex = next(x for x in done['stages'] if x['stage'] == 'exercise')
        self.assertTrue(done_ex['confirmed'])
        self.assertEqual(done_ex['confirmedWithVersionId'], own['id'])
        final = self.stages(s)
        ex3 = next(x for x in final['stages'] if x['stage'] == 'exercise')
        rv = next(x for x in final['stages'] if x['stage'] == 'review')
        self.assertTrue(ex3['confirmed'])
        self.assertEqual(ex3['boundVersionId'], own['id'])
        self.assertFalse(rv['confirmed'])
        self.assertEqual(rv['status'], 'unbound')
        self.assertEqual(final['adoptedLessonVersionId'], v5['id'])

        # 练习版本以绑定的 T1 版本为来源，而不是当前采用第 5 版或同号 T2 版本。
        exv = self.v(s, 'p1', 'exercise', '配套练习', '练习正文')
        self.assertEqual(exv['basedOnLessonVersionId'], own['id'])
        self.assertEqual(exv['basedOnLessonNumber'], 4)
        self.assertEqual(exv['number'], 1)

    def test_adopted_mode_can_be_selected_for_review_and_same_old_binding_is_not_robbed(self):
        s = self.store()
        v1 = self.v(s, 'p1', 'lesson', '第一版', '第1版教案')
        v2 = self.v(s, 'p1', 'lesson', '第二版', '第2版教案', adopt=True)
        self.assertEqual(v2['number'], 2)
        self.register(s, 'job-r1')
        first = self.bind(s, 'exercise', {'mode': 'version', 'taskId': 'job-r1'})
        self.assertEqual(first['binding']['expectedNumber'], 3)
        self.assertEqual(first['binding']['status'], 'waiting')
        self.assertEqual(first['binding']['waitTaskId'], 'job-r1')
        review = self.bind(s, 'review', {'mode': 'adopted'})
        self.assertEqual(review['binding']['status'], 'ready')
        self.assertEqual(review['binding']['boundVersionNumber'], 2)
        self.assertTrue(review['binding']['boundAdopted'])
        v3 = self.v(s, 'p1', 'lesson', '第三版', '第3版教案', generatedByTaskId='job-r1')
        self.adopt(s, 'p1', v3['id'])
        again = self.stages(s)['stages']
        ex = next(x for x in again if x['stage'] == 'exercise')
        review2 = next(x for x in again if x['stage'] == 'review')
        self.assertEqual(ex['boundVersionId'], v3['id'])
        self.assertEqual(ex['boundVersionNumber'], 3)
        self.assertEqual(review2['boundVersionNumber'], 2)
        # 已绑定后再次选择默认不漂移；显式 rebind 才会重新解析。
        noop = self.bind(s, 'review', {'mode': 'adopted'})
        self.assertTrue(noop['unchanged'])
        self.assertEqual(noop['binding']['boundVersionNumber'], 2)
        moved = self.bind(s, 'review', {'mode': 'adopted', 'rebind': True})
        self.assertEqual(moved['binding']['boundVersionNumber'], 3)
        self.assertEqual(next(x for x in self.stages(s)['stages'] if x['stage'] == 'exercise')['boundVersionNumber'], 3)
        # 改绑前旧确认只属于旧依据；改绑到等待新任务后须由教师重新确认，另一阶段确认不受影响。
        self.confirm(s, 'exercise')
        self.confirm(s, 'review')
        t9 = self.register(s, 'job-r9')
        self.assertEqual(t9['targetNumber'], 4)
        waiting = self.bind(s, 'review', {'mode': 'version', 'taskId': 'job-r9', 'rebind': True})
        self.assertEqual(waiting['binding']['status'], 'waiting')
        self.assertEqual(waiting['binding']['waitTaskId'], 'job-r9')
        self.assertFalse(waiting['binding']['confirmed'])
        current = self.stages(s)['stages']
        self.assertFalse(next(x for x in current if x['stage'] == 'review')['confirmed'])
        self.assertTrue(next(x for x in current if x['stage'] == 'exercise')['confirmed'])
        # 已采用第 3 版不因复测改绑或等待而改变。
        self.assertEqual(self.stages(s)['adoptedLessonVersionId'], v3['id'])

    def test_exercise_version_is_blocked_until_bound_and_cannot_be_silently_rebound(self):
        s = self.store()
        v1 = self.v(s, 'p1', 'lesson', '第一版', '第1版教案', adopt=True)
        self.register(s, 'job-x1')
        self.bind(s, 'exercise', {'mode': 'version', 'taskId': 'job-x1'})
        blocked = self.err(s, 'POST', '/round2/outcomes/projects/p1/versions',
                           json={'kind': 'exercise', 'title': '练习', 'content': '正文'}, expect=409)
        self.assertEqual(blocked.get('code'), 'stage_waiting')
        blocker = self.err(s, 'POST', '/round2/outcomes/projects/p1/stages/exercise/confirm',
                           json={'confirmed': True}, expect=409)
        self.assertEqual(blocker.get('code'), 'stage_waiting')
        v2 = self.v(s, 'p1', 'lesson', '第二版', '第2版教案', generatedByTaskId='job-x1')
        self.assertEqual(v2['number'], 2)
        self.assertFalse(v2['adopted'])
        ex = self.v(s, 'p1', 'exercise', '配套练习', '练习正文', basedOnLessonVersionId=v1['id'])
        self.assertEqual(ex['basedOnLessonVersionId'], v2['id'])
        self.assertEqual(ex['basedOnLessonNumber'], 2)
        self.assertEqual(self.stages(s)['adoptedLessonVersionId'], v1['id'])

    def test_task_failure_or_cancel_pauses_without_downstream_and_rebind_is_explicit(self):
        s = self.store()
        v1 = self.v(s, 'p1', 'lesson', '第一版', '第1版教案', adopt=True)
        self.register(s, 'job-f1')
        self.register(s, 'job-f2')
        self.register(s, 'job-f3')
        self.bind(s, 'exercise', {'mode': 'version', 'taskId': 'job-f1'})
        self.bind(s, 'review', {'mode': 'version', 'taskId': 'job-f2'})
        self.assertEqual(self.row(s, 'exercise')['status'], 'waiting')
        self.assertEqual(self.row(s, 'review')['status'], 'waiting')

        # 复测等待的任务被取消：等待 paused，不自动换任务；确认与生成都被 409 拒绝。
        cancelled = self.finish(s, 'job-f2', 'cancelled')
        self.assertEqual(cancelled['task']['state'], 'cancelled')
        rv = self.row(s, 'review')
        self.assertEqual(rv['status'], 'paused')
        self.assertIn('已取消', rv['pauseReason'])
        self.assertFalse(rv['canStart'])
        self.assertEqual(rv['waitTaskId'], 'job-f2')
        self.assertEqual(self.row(s, 'exercise')['status'], 'waiting')
        blocker = self.err(s, 'POST', '/round2/outcomes/projects/p1/stages/review/confirm',
                           json={'confirmed': True}, expect=409)
        self.assertEqual(blocker.get('code'), 'stage_waiting')
        blocked = self.err(s, 'POST', '/round2/outcomes/projects/p1/versions',
                           json={'kind': 'review', 'title': '复测', 'content': '不应形成'}, expect=409)
        self.assertEqual(blocked.get('code'), 'stage_waiting')

        # 练习等待的任务失败：同样 paused 并给出原因，不能确认/生成。
        failed = self.finish(s, 'job-f1', 'failed')
        self.assertEqual(failed['task']['state'], 'failed')
        ex = self.row(s, 'exercise')
        self.assertEqual(ex['status'], 'paused')
        self.assertIn('已失败', ex['pauseReason'])
        self.assertFalse(ex['canStart'])
        self.assertEqual(ex['boundVersionId'], '')
        for path, payload in (('/round2/outcomes/projects/p1/stages/exercise/confirm', {'confirmed': True}),
                              ('/round2/outcomes/projects/p1/versions',
                               {'kind': 'exercise', 'title': '练习', 'content': '不应形成'})):
            r = self.err(s, 'POST', path, json=payload, expect=409)
            self.assertEqual(r.get('code'), 'stage_waiting')
        # 失败/取消的任务不能再被选为等待目标。
        gone = self.bind_err(s, 'review', {'mode': 'version', 'taskId': 'job-f2', 'rebind': True}, expect=409)
        self.assertEqual(gone.get('code'), 'dependency_unavailable')

        # 同号其它任务不能顶替：T3 完成并产出编号 2 的教案（与 T1 登记时等待的第 2 号相同）。
        other = self.v(s, 'p1', 'lesson', '第二版（T3产出）', 'T3 产出的第2版', generatedByTaskId='job-f3')
        self.assertEqual(other['number'], 2)
        self.assertEqual(other['generatedByTaskId'], 'job-f3')
        ex2 = self.row(s, 'exercise')
        self.assertEqual(ex2['status'], 'paused')
        self.assertEqual(ex2['boundVersionId'], '')
        self.assertEqual(ex2['waitTaskId'], 'job-f1')
        self.assertEqual(self.row(s, 'review')['status'], 'paused')
        self.assertEqual(self.stages(s)['adoptedLessonVersionId'], v1['id'])
        # 任务列表只提供可等待/可改选的具体任务：完成态仍可作为“选用其后已产出的结果”。
        self.assertEqual([(t['taskId'], t['state']) for t in self.stages(s)['lessonTasks']],
                         [('job-f3', 'completed')])

        # 教师显式重新选择新在途任务 T4（此时编号目标为 3）；旧暂停不残留。
        t4 = self.register(s, 'job-f4')
        self.assertEqual((t4['state'], t4['targetNumber']), ('running', 3))
        reb = self.bind(s, 'exercise', {'mode': 'version', 'taskId': 'job-f4', 'rebind': True})
        self.assertEqual(reb['binding']['status'], 'waiting')
        self.assertEqual(reb['binding']['waitTaskId'], 'job-f4')
        self.assertEqual(reb['binding']['pauseReason'], '')
        v3 = self.v(s, 'p1', 'lesson', '第三版（T4产出）', 'T4 产出的第3版', generatedByTaskId='job-f4')
        self.assertEqual(v3['number'], 3)
        self.assertEqual(self.row(s, 'exercise')['boundVersionId'], v3['id'])
        self.assertEqual(self.row(s, 'exercise')['status'], 'ready')
        self.assertEqual(self.row(s, 'review')['status'], 'paused')

        # 复测可显式改绑到已完成任务 T3，只认 T3 产出的编号 2 版本，不误绑 T4 的编号 3。
        review_back = self.bind(s, 'review', {'mode': 'version', 'taskId': 'job-f3', 'rebind': True})
        self.assertEqual(review_back['binding']['status'], 'ready')
        self.assertEqual(review_back['binding']['boundVersionId'], other['id'])
        self.assertEqual(review_back['binding']['boundVersionNumber'], 2)
        self.assertEqual(self.row(s, 'exercise')['boundVersionId'], v3['id'])
        self.assertEqual(self.stages(s)['adoptedLessonVersionId'], v1['id'])

    def test_wait_task_registration_validation_and_reuse(self):
        s = self.store()
        v1 = self.v(s, 'p1', 'lesson', '第一版', '第1版教案', adopt=True)
        # 仅有 expectedNumber / taskId 为空 / 非法 taskId 都是 422。
        for payload in ({'mode': 'version', 'expectedNumber': 3}, {'mode': 'version'}, {'mode': 'version', 'taskId': '  '}):
            r = self.bind_err(s, 'exercise', payload)
            self.assertEqual(r.get('code'), 'invalid')
        self.assertEqual(self.row(s, 'exercise')['status'], 'unbound')
        # 未登记的任务、非教案任务、其它课题的任务都不能作为等待目标。
        r = self.bind_err(s, 'exercise', {'mode': 'version', 'taskId': 'job-unknown'}, expect=409)
        self.assertEqual(r.get('code'), 'dependency_unavailable')
        ex_task = self.register(s, 'job-ex-kind', kind='exercise')
        self.assertEqual(ex_task['kind'], 'exercise')
        r = self.bind_err(s, 'exercise', {'mode': 'version', 'taskId': 'job-ex-kind'}, expect=409)
        self.assertEqual(r.get('code'), 'dependency_unavailable')
        other = self.register(s, 'job-p2-task', pid='p2')
        self.assertEqual(other['projectId'], 'p2')
        r = self.bind_err(s, 'exercise', {'mode': 'version', 'taskId': 'job-p2-task'}, expect=409)
        self.assertEqual(r.get('code'), 'dependency_unavailable')
        # 合法登记：同 id 重复登记幂等复用，不产生第二个任务、不改目标序号。
        once = self.register(s, 'job-v1')
        twice = self.ok(s, 'POST', '/round2/outcomes/projects/p1/gen-tasks', json={'taskId': 'job-v1', 'kind': 'lesson'})
        self.assertTrue(twice['reused'])
        self.assertEqual(twice['task'], once)
        self.assertEqual(len(twice['task']), len(once))
        conflict = self.err(s, 'POST', '/round2/outcomes/projects/p1/gen-tasks',
                            json={'taskId': 'job-v1', 'kind': 'exercise'}, expect=409)
        self.assertEqual(conflict.get('code'), 'submission_reused')
        # finish 的输入校验：未知任务 404，非法状态 422，已完成任务不被降级。
        self.assertEqual(self.err(s, 'POST', '/round2/outcomes/projects/p1/gen-tasks/job-nope/finish',
                                  json={'state': 'failed'}, expect=404).get('code'), 'not_found')
        self.assertEqual(self.err(s, 'POST', '/round2/outcomes/projects/p1/gen-tasks/job-v1/finish',
                                  json={'state': 'running'}, expect=422).get('code'), 'invalid')
        v2 = self.v(s, 'p1', 'lesson', '第二版', '第2版教案', generatedByTaskId='job-v1')
        self.assertEqual(v2['number'], 2)
        self.assertEqual(self.row(s, 'exercise')['status'], 'unbound')
       # 完成的任务不能再被 finish 改成失败/取消，也不能被选为新的等待目标吗？——选“已完成任务”用于立即就绪是允许的。
        late = self.finish(s, 'job-v1', 'failed')
        self.assertEqual(late['task']['state'], 'completed')
        ok_bind = self.bind(s, 'review', {'mode': 'version', 'taskId': 'job-v1'})
        self.assertEqual(ok_bind['binding']['status'], 'ready')
        self.assertEqual(ok_bind['binding']['boundVersionId'], v2['id'])

    def test_cancel_wait_then_late_task_completion_does_not_misbind(self):
        s = self.store()
        v1 = self.v(s, 'p1', 'lesson', '第一版', '第1版教案', adopt=True)
        self.register(s, 'job-c1')
        self.bind(s, 'exercise', {'mode': 'version', 'taskId': 'job-c1'})
        self.assertEqual(self.row(s, 'exercise')['status'], 'waiting')
        # 教师主动取消等待：清空依据与阶段确认，不生成任何下游任务。
        cleared = self.ok(s, 'DELETE', '/round2/outcomes/projects/p1/stages/exercise/binding')
        self.assertTrue(cleared['cleared'])
        self.assertEqual(cleared['binding']['status'], 'unbound')
        self.assertEqual(cleared['binding']['waitTaskId'], '')
        self.assertEqual(cleared['binding']['mode'], '')
        # 被取消等待的任务之后才完成并产出版本：不得被误绑回已经取消等待的阶段。
        late = self.v(s, 'p1', 'lesson', '第二版', '任务迟到产出的第2版', generatedByTaskId='job-c1')
        self.assertEqual(late['number'], 2)
        row = self.row(s, 'exercise')
        self.assertEqual(row['status'], 'unbound')
        self.assertEqual(row['boundVersionId'], '')
        self.assertEqual(self.stages(s)['adoptedLessonVersionId'], v1['id'])
        # 取消等待后可显式改回已采用版本；之后才完成的任务产出仍然不能抢走绑定。
        self.register(s, 'job-c2')
        self.bind(s, 'exercise', {'mode': 'adopted'})
        self.assertEqual(self.row(s, 'exercise')['boundVersionId'], v1['id'])
        later = self.v(s, 'p1', 'lesson', '第三版', '另一个任务迟到的第3版', generatedByTaskId='job-c2')
        self.assertEqual(later['number'], 3)
        self.assertEqual(self.row(s, 'exercise')['boundVersionId'], v1['id'])
        self.assertEqual(self.row(s, 'exercise')['status'], 'ready')
        # 清空另一阶段不影响已绑定的练习；非法阶段名 422。
        self.bind(s, 'review', {'mode': 'version', 'taskId': 'job-c1'})
        self.assertEqual(self.row(s, 'review')['status'], 'ready')
        self.ok(s, 'DELETE', '/round2/outcomes/projects/p1/stages/review/binding')
        self.assertEqual(self.row(s, 'review')['status'], 'unbound')
        self.assertEqual(self.row(s, 'exercise')['boundVersionId'], v1['id'])
        self.err(s, 'DELETE', '/round2/outcomes/projects/p1/stages/nope/binding', expect=422)
        # 确认后取消等待会同时撤掉该阶段确认，且不改变采用。
        self.confirm(s, 'exercise')
        self.assertTrue(self.row(s, 'exercise')['confirmed'])
        self.ok(s, 'DELETE', '/round2/outcomes/projects/p1/stages/exercise/binding')
        self.assertFalse(self.row(s, 'exercise')['confirmed'])
        self.assertEqual(self.stages(s)['adoptedLessonVersionId'], v1['id'])


class ProposalOccurrenceTests(Base):
    def _draft(self, s, pid='p1'):
        text = '同一段原句\n中间段\n同一段原句'
        self.draft(s, pid, text, 0)
        return text

    def test_second_occurrence_replaces_only_second_and_mismatched_index_is_rejected(self):
        s = self.store()
        draft = self._draft(s)
        # 明示位置指向第一处却声称第二处：拒绝，不猜测。
        bad = self.err(s, 'POST', '/round2/outcomes/projects/p1/proposals',
                       json={'baseRevision': 1, 'edits': [
                           {'op': 'replace', 'index': 0, 'find': '同一段原句', 'text': '错改', 'occurrence': 2}]},
                       expect=409)
        self.assertEqual(bad.get('code'), 'anchor_mismatch')
        self.assertEqual(self.ok(s, 'GET', '/round2/outcomes/projects/p1/draft')['draft']['content'], draft)

        # 省略位置、仅给同文出现次数：定位第二处；预览不改稿。
        created = self.ok(s, 'POST', '/round2/outcomes/projects/p1/proposals',
                          json={'baseRevision': 1, 'edits': [
                              {'id': 'second', 'op': 'replace', 'find': '同一段原句', 'text': '只改第二处', 'occurrence': 2}]})
        prop = created['proposal']
        self.assertEqual(prop['status'], 'preview')
        self.assertEqual(prop['edits'][0]['index'], 2)
        self.assertEqual(prop['edits'][0]['occurrence'], 2)
        self.assertEqual(created['draft']['content'], draft)
        applied = self.ok(s, 'POST', f"/round2/outcomes/proposals/{prop['id']}/apply",
                          json={'accept': ['second'], 'ignore': []})
        self.assertTrue(applied['applied'])
        self.assertEqual(applied['draft']['content'], '同一段原句\n中间段\n只改第二处')
        again = self.ok(s, 'POST', f"/round2/outcomes/proposals/{prop['id']}/apply",
                        json={'accept': ['second'], 'ignore': []})
        self.assertTrue(again['alreadyApplied'])
        self.assertEqual(again['draft']['content'], applied['draft']['content'])
        self.assertEqual(self.ok(s, 'GET', '/round2/outcomes/projects/p1/draft')['draft']['content'],
                         '同一段原句\n中间段\n只改第二处')

    def test_decide_individual_then_remaining_ignore_and_all_accept_idempotent(self):
        s = self.store()
        self._draft(s)
        edits = [
            {'id': 'e1', 'op': 'replace', 'index': 0, 'find': '同一段原句', 'text': '首段改', 'occurrence': 1},
            {'id': 'e2', 'op': 'insert', 'index': 1, 'text': '插入说明'},
            {'id': 'e3', 'op': 'delete', 'index': 2, 'find': '同一段原句', 'occurrence': 2},
        ]
        p = self.ok(s, 'POST', '/round2/outcomes/projects/p1/proposals', json={'baseRevision': 1, 'edits': edits})['proposal']
        one = self.ok(s, 'POST', f"/round2/outcomes/proposals/{p['id']}/decide",
                      json={'id': 'e1', 'decision': 'accept', 'baseRevision': 1})
        self.assertEqual(one['proposal']['status'], 'preview')
        self.assertEqual(one['draft']['content'], self._draft_text)
        self.assertIn('首段改', one.get('previewContent') or '')
        second = self.ok(s, 'POST', f"/round2/outcomes/proposals/{p['id']}/decide",
                         json={'id': 'e2', 'decision': 'ignore', 'baseRevision': 1})
        self.assertEqual(second['proposal']['status'], 'preview')
        last = self.ok(s, 'POST', f"/round2/outcomes/proposals/{p['id']}/decide",
                       json={'id': 'e3', 'decision': 'ignore', 'baseRevision': 1})
        self.assertEqual(last['proposal']['status'], 'applied')
        self.assertEqual(last['draft']['content'], '首段改\n中间段\n同一段原句')
        rev = last['draft']['revision']
        again = self.ok(s, 'POST', f"/round2/outcomes/proposals/{p['id']}/apply", json={'accept': ['e1']})
        self.assertTrue(again['alreadyApplied'])
        self.assertEqual(again['draft']['revision'], rev)

        # 另起一条：先忽略一处，再接受剩余两处，原文保留且只应用一次。
        edits2 = [
            {'id': 'a1', 'op': 'insert', 'index': 0, 'text': '插入的提醒'},
            {'id': 'a2', 'op': 'replace', 'index': 1, 'find': '中间段', 'text': '中间段改写'},
            {'id': 'a3', 'op': 'delete', 'index': 2, 'find': '同一段原句', 'occurrence': 1},
        ]
        p2 = self.ok(s, 'POST', '/round2/outcomes/projects/p1/proposals',
                     json={'baseRevision': rev, 'edits': edits2})['proposal']
        ignore = self.ok(s, 'POST', f"/round2/outcomes/proposals/{p2['id']}/decide",
                         json={'id': 'a1', 'decision': 'ignore', 'baseRevision': rev})
        self.assertTrue(ignore['partial'])
        self.assertEqual(ignore['proposal']['status'], 'preview')
        self.assertEqual(ignore['draft']['content'], '首段改\n中间段\n同一段原句')
        rest = self.ok(s, 'POST', f"/round2/outcomes/proposals/{p2['id']}/apply",
                       json={'accept': ['a2', 'a3'], 'ignore': ['a1']})
        self.assertTrue(rest['applied'])
        self.assertFalse(rest['alreadyApplied'])
        self.assertEqual(rest['draft']['content'], '首段改\n中间段改写')
        self.assertEqual(rest['proposal']['appliedIds'], ['a2', 'a3'])
        self.assertEqual(rest['proposal']['ignoredIds'], ['a1'])
        self.assertIn('同一段原句', self._draft_text)
        self.assertEqual(self.ok(s, 'GET', '/round2/outcomes/projects/p1/draft')['draft']['content'],
                         '首段改\n中间段改写')
        self.assertNotEqual(self._draft_text, rest['draft']['content'])

    _draft_text = '同一段原句\n中间段\n同一段原句'


if __name__ == '__main__':
    unittest.main()
