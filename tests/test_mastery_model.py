from datetime import date, timedelta
import unittest

from backend import mastery_model as mm


class CoreTests(unittest.TestCase):
    def test_logit_and_sigmoid_round_trip(self):
        for value in (0.05, 0.35, 0.5, 0.8, 0.95):
            self.assertAlmostEqual(mm.sigmoid(mm.logit(value)), value, places=9)
        self.assertEqual(mm.logit(0.0), mm.logit(1e-6))
        self.assertAlmostEqual(mm.sigmoid(0.0), 0.5)
        self.assertAlmostEqual(mm.sigmoid(40.0), 1.0)
        self.assertAlmostEqual(mm.sigmoid(-40.0), 0.0)

    def test_clamp_and_difficulty_scale(self):
        self.assertEqual(mm.clamp(1.4), 1.0)
        self.assertEqual(mm.clamp(-0.2), 0.0)
        self.assertAlmostEqual(mm.difficulty_logit(0.5), 0.0)
        self.assertAlmostEqual(mm.difficulty_logit(0.15), -1.05)
        self.assertAlmostEqual(mm.difficulty_logit(0.75), 0.75)
        self.assertEqual(mm.difficulty_logit(None), 0.0)
        self.assertEqual(mm.difficulty_logit(0.0), mm.difficulty_logit(mm.DIFFICULTY_MIN))

    def test_difficulty_bands(self):
        self.assertEqual(mm.difficulty_band(None), 'unknown')
        self.assertEqual(mm.difficulty_band(0.15), 'easy')
        self.assertEqual(mm.difficulty_band(0.35), 'medium')
        self.assertEqual(mm.difficulty_band(0.65), 'medium')
        self.assertEqual(mm.difficulty_band(0.75), 'hard')

    def test_information_is_maximal_at_even_odds(self):
        theta = mm.logit(0.5)
        easy = mm.information(theta, [mm.Evidence(1.0, 0.9, 0.15)])
        medium = mm.information(theta, [mm.Evidence(1.0, 0.9, 0.5)])
        hard = mm.information(theta, [mm.Evidence(1.0, 0.9, 0.85)])
        self.assertGreater(medium, easy)
        self.assertGreater(medium, hard)
        self.assertAlmostEqual(medium, mm.update(theta, 0.0, [mm.Evidence(1.0, 0.9, 0.5)])['info'])

    def test_correct_answer_on_hard_item_gains_more_than_on_easy_item(self):
        theta = mm.logit(0.5)
        easy = mm.update(theta, 0.0, [mm.Evidence(1.0, 0.9, 0.15)])
        hard = mm.update(theta, 0.0, [mm.Evidence(1.0, 0.9, 0.85)])
        self.assertGreater(hard['step'], easy['step'])
        self.assertGreater(hard['value'], easy['value'])

    def test_wrong_answer_on_easy_item_drops_more_than_on_hard_item(self):
        theta = mm.logit(0.5)
        easy = mm.update(theta, 0.0, [mm.Evidence(0.0, 0.9, 0.15)])
        hard = mm.update(theta, 0.0, [mm.Evidence(0.0, 0.9, 0.85)])
        self.assertLess(easy['step'], hard['step'])

    def test_step_grows_with_square_root_of_item_count(self):
        theta = mm.logit(0.35)
        one = mm.update(theta, 0.0, [mm.Evidence(1.0, 0.9, 0.5)])['step']
        four = mm.update(theta, 0.0, [mm.Evidence(1.0, 0.9, 0.5)] * 4)['step']
        self.assertAlmostEqual(four, 2 * one, places=9)

    def test_step_is_capped(self):
        theta = mm.logit(0.5)
        result = mm.update(theta, 0.0, [mm.Evidence(1.0, 0.9, 0.95)] * 50)
        self.assertAlmostEqual(result['step'], mm.MAX_STEP)
        self.assertLessEqual(result['step'], mm.MAX_STEP)

    def test_quality_scales_the_step(self):
        theta = mm.logit(0.35)
        strong = mm.update(theta, 0.0, [mm.Evidence(1.0, 0.9, 0.5)])['step']
        weak = mm.update(theta, 0.0, [mm.Evidence(1.0, 0.3, 0.5)])['step']
        self.assertGreater(strong, weak)

    def test_blank_evidence_changes_nothing(self):
        theta = mm.logit(0.4)
        result = mm.update(theta, 0.5, [mm.Evidence(0.0, 0.0, 0.5)])
        self.assertEqual(result['step'], 0.0)
        self.assertEqual(result['info'], 0.5)
        self.assertAlmostEqual(result['value'], 0.4)

    def test_information_decays_with_half_life(self):
        self.assertAlmostEqual(mm.decay(2.0, 0), 2.0)
        self.assertAlmostEqual(mm.decay(2.0, 45), 1.0)
        self.assertAlmostEqual(mm.decay(2.0, 90), 0.5)
        self.assertAlmostEqual(mm.decay(1.0, -5), 1.0)
        evidence = [mm.Evidence(1.0, 0.9, 0.5)]
        aged = mm.update(mm.PRIOR_THETA, 1.0, evidence, days=45)
        fresh = mm.update(mm.PRIOR_THETA, 1.0, evidence, days=0)
        self.assertLess(aged['info'], fresh['info'])
        self.assertGreater(aged['sigma'], fresh['sigma'])

    def test_sigma_uncertainty_and_confidence_levels(self):
        self.assertAlmostEqual(mm.sigma_of(0.0), mm.PRIOR_SIGMA)
        self.assertAlmostEqual(mm.uncertainty(mm.PRIOR_SIGMA), 1.0)
        self.assertEqual(mm.confidence_level(mm.PRIOR_SIGMA), 'low')
        self.assertEqual(mm.confidence_level(0.8), 'medium')
        self.assertEqual(mm.confidence_level(0.45), 'high')
        self.assertEqual(mm.confidence_level(0.46), 'medium')
        # 约 1 次训练（4 题、势均力敌）到「中」，5 次到「高」。
        theta, info = mm.logit(0.5), 0.0
        evidence = [mm.Evidence(1.0, 0.9, 0.5)] * 4
        info = mm.update(theta, info, evidence)['info']
        self.assertEqual(mm.confidence_level(mm.sigma_of(info)), 'medium')
        for _ in range(4):
            info = mm.update(theta, info, evidence)['info']
        self.assertEqual(mm.confidence_level(mm.sigma_of(info)), 'high')

    def test_interval_brackets_the_estimate(self):
        theta = mm.logit(0.6)
        low, high = mm.interval(theta, 0.5)
        self.assertLess(low, 0.6)
        self.assertGreater(high, 0.6)
        narrow_low, narrow_high = mm.interval(theta, 0.2)
        self.assertGreater(narrow_low, low)
        self.assertLess(narrow_high, high)

    def test_snapshot_reports_value_interval_and_level(self):
        snap = mm.snapshot(mm.logit(0.7), 0.0)
        self.assertAlmostEqual(snap['value'], 0.7)
        self.assertAlmostEqual(snap['sigma'], mm.PRIOR_SIGMA)
        self.assertEqual(snap['confidence'], 'low')
        self.assertAlmostEqual(snap['uncertainty'], 1.0)
        self.assertLess(snap['low'], 0.7)
        self.assertGreater(snap['high'], 0.7)


class DifficultyTests(unittest.TestCase):
    def test_ai_difficulty_wins(self):
        self.assertEqual(mm.infer_difficulty({'type': 'fill', 'stem': '解方程：3x = 12', 'answer': '4',
                                              'difficulty': 'hard', 'source': 'ai-verified'}), 0.75)
        self.assertEqual(mm.infer_difficulty({'type': 'fill', 'stem': '解方程：3x = 12', 'answer': '4',
                                              'difficulty': 'EASY'}), 0.3)
        self.assertEqual(mm.infer_difficulty({'type': 'fill', 'stem': '解方程：3x = 12', 'answer': '4',
                                              'difficulty': 'medium'}), 0.5)
        # 模型没给可识别的难度时退回本地规则。
        self.assertEqual(mm.infer_difficulty({'type': 'fill', 'stem': '解方程：3x = 12', 'answer': '4',
                                              'difficulty': '未知'}), 0.2)

    def test_selfcheck_and_broken_items_are_unknown(self):
        self.assertIsNone(mm.infer_difficulty({'type': 'selfcheck', 'stem': '复述要点', 'answer': ''}))
        self.assertIsNone(mm.infer_difficulty({}))
        self.assertIsNone(mm.infer_difficulty('x'))

    def test_base_scores_follow_item_type(self):
        self.assertEqual(mm.infer_difficulty({'type': 'fill', 'stem': '解方程：3x = 6', 'answer': '2'}), 0.15)
        self.assertEqual(mm.infer_difficulty({'type': 'fill', 'stem': '解方程：3x - 5 = 7', 'answer': '4'}), 0.35)
        self.assertEqual(mm.infer_difficulty({'type': 'fill', 'stem': '解不等式：3x - 5 > 7', 'answer': 'x > 4'}), 0.45)
        self.assertEqual(mm.infer_difficulty({'type': 'choice', 'stem': '若 a = b，则下列等式一定成立的是（ ）',
                                              'options': ['a + 3 = b + 3'], 'answer': 'A'}), 0.4)
        self.assertEqual(mm.infer_difficulty({'type': 'fill', 'stem': '解方程 x² - 5x + 6 = 0', 'answer': '2,3'}), 0.65)
        self.assertEqual(mm.infer_difficulty({'type': 'fill', 'stem': '化简：3(x + 2) = ____', 'answer': '3x + 6'}), 0.57)

    def test_modifiers_stack_and_clamp(self):
        # 括号 +0.12、等号两侧都有未知项 +0.12。
        self.assertEqual(mm.infer_difficulty({'type': 'fill', 'stem': '解方程：2(x - 3) = 8', 'answer': '7'}), 0.47)
        self.assertEqual(mm.infer_difficulty({'type': 'fill', 'stem': '解方程：2x + 3 = x - 1', 'answer': '-4'}), 0.47)
        # 负号 2 个 +0.05、3 个以上 +0.10。
        self.assertEqual(mm.infer_difficulty({'type': 'fill', 'stem': '解方程：3x - 5 = -7', 'answer': '-2'}), 0.4)
        self.assertEqual(mm.infer_difficulty({'type': 'fill', 'stem': '解方程：3x - 5 = -7 - x', 'answer': '-2'}), 0.57)
        # 最大数字绝对值 ≥ 10 +0.05。
        self.assertEqual(mm.infer_difficulty({'type': 'fill', 'stem': '解方程：3x = 12', 'answer': '4'}), 0.2)
        # 修正项叠满时夹到 0.95。
        self.assertEqual(mm.infer_difficulty({
            'type': 'fill', 'stem': '解方程：12(x - 3) - 4 = -7x - 5x² - 9', 'answer': '1,2'}), 0.95)

    def test_difficulty_is_monotone_in_complexity(self):
        stems = ['解方程：3x = 6', '解方程：3x - 5 = 7', '解方程：2(x - 3) = 8', '解方程：2x + 3 = x - 1']
        scores = [mm.infer_difficulty({'type': 'fill', 'stem': stem, 'answer': '4'}) for stem in stems]
        self.assertEqual(scores, sorted(scores))
        self.assertLess(scores[0], scores[1])
        self.assertLess(scores[1], scores[2])


class EvidenceTests(unittest.TestCase):
    def test_quality_by_grading_method(self):
        for method in ('identical', 'numeric', 'symbolic', 'sampled', 'solutions', 'intervals', 'choice'):
            self.assertEqual(mm.evidence_quality(method), 0.9)
        self.assertEqual(mm.evidence_quality('text'), 0.6)
        self.assertEqual(mm.evidence_quality('self-rating'), 0.5)
        self.assertEqual(mm.evidence_quality('external'), 0.6)
        self.assertEqual(mm.evidence_quality('mystery'), 0.6)

    def test_evidence_of_applies_unknown_difficulty_factor(self):
        graded = mm.evidence_of(1.0, 'numeric', 0.5)
        self.assertEqual(graded.kind, mm.KIND_GRADED)
        self.assertEqual(graded.quality, 0.9)
        self.assertEqual(graded.difficulty, 0.5)
        self.assertAlmostEqual(mm.evidence_of(1.0, 'numeric', None).quality, 0.72)
        self_rated = mm.evidence_of(0.5, 'self-rating', None)
        self.assertEqual(self_rated.kind, mm.KIND_SELF)
        self.assertAlmostEqual(self_rated.quality, 0.4)
        external = mm.evidence_of(0.9, 'external', None)
        self.assertEqual(external.kind, mm.KIND_EXTERNAL)
        self.assertAlmostEqual(external.quality, 0.48)
        self.assertEqual(mm.evidence_of(1.7, 'numeric', 0.5).score, 1.0)

    def test_summarize_counts_graded_self_and_bands(self):
        evidence = [
            mm.Evidence(1.0, 0.9, 0.15),
            mm.Evidence(0.0, 0.9, 0.5),
            mm.Evidence(1.0, 0.9, 0.8),
            mm.Evidence(0.8, 0.4, None, mm.KIND_SELF),
            mm.Evidence(0.9, 0.48, None, mm.KIND_EXTERNAL),
        ]
        summary = mm.summarize(evidence)
        self.assertEqual(summary['items'], 3)
        self.assertEqual(summary['selfItems'], 1)
        self.assertEqual(summary['bands'], {'easy': 1, 'medium': 1, 'hard': 1, 'unknown': 0})
        self.assertAlmostEqual(summary['difficulty'], round((0.15 + 0.5 + 0.8) / 3, 2))
        self.assertAlmostEqual(summary['quality'], round((0.9 + 0.9 + 0.9 + 0.4 + 0.48) / 5, 2))
        # 难度分档只统计判分题：easy + medium + hard + unknown = items。
        self.assertEqual(sum(summary['bands'].values()), summary['items'])

    def test_merge_detail_accumulates_same_day_evidence(self):
        old = {'model': 'v2', 'items': 2, 'selfItems': 0, 'quality': 0.9, 'difficulty': 0.4,
               'bands': {'easy': 1, 'medium': 1, 'hard': 0, 'unknown': 0},
               'info': 0.5, 'sigma': 0.9, 'low': 0.2, 'high': 0.6}
        new = mm.point_detail([mm.Evidence(0.0, 0.6, 0.8)], mm.logit(0.5), 0.8)
        merged = mm.merge_detail(old, new)
        self.assertEqual(merged['model'], 'v2')
        self.assertEqual(merged['items'], 3)
        self.assertEqual(merged['selfItems'], 0)
        self.assertEqual(merged['bands'], {'easy': 1, 'medium': 1, 'hard': 1, 'unknown': 0})
        self.assertAlmostEqual(merged['quality'], round((0.9 * 2 + 0.6) / 3, 2))
        self.assertAlmostEqual(merged['difficulty'], round((0.4 * 2 + 0.8) / 3, 2))
        # 信息量与区间以新点为准：调用方已经把旧点的信息量算进新点。
        self.assertEqual(merged['info'], new['info'])
        self.assertEqual(merged['low'], new['low'])
        self.assertEqual(merged['high'], new['high'])

    def test_merge_detail_with_legacy_point_keeps_new_information(self):
        legacy = {'date': '2026-12-25', 'value': 0.4, 'source': '错题复习', 'delta': 0.05}
        new = mm.point_detail([mm.Evidence(1.0, 0.9, 0.5)], mm.logit(0.5), 0.7)
        merged = mm.merge_detail(legacy, new)
        self.assertEqual(merged['model'], 'v2')
        self.assertEqual(merged['items'], 1)
        self.assertEqual(merged['info'], new['info'])
        self.assertAlmostEqual(merged['quality'], new['quality'])


class LegacyTests(unittest.TestCase):
    def test_legacy_score_inverts_the_old_blend(self):
        # 旧算法：value = 0.7 × before + 0.3 × s，before = value − delta。
        self.assertAlmostEqual(mm.legacy_score(0.5, 0.1), (0.5 - 0.7 * 0.4) / 0.3)
        self.assertAlmostEqual(mm.legacy_score(0.35, 0.0), 0.35)
        self.assertEqual(mm.legacy_score(0.0, 0.0), 0.0)
        self.assertEqual(mm.legacy_score(1.0, 0.5), 1.0)

    def test_legacy_quality_by_source(self):
        self.assertEqual(mm.legacy_quality('错题复习'), 0.5)
        self.assertEqual(mm.legacy_quality('无提示回忆'), 0.5)
        self.assertEqual(mm.legacy_quality('变式训练'), 0.9)
        self.assertEqual(mm.legacy_quality('阶段复测'), 0.9)
        self.assertEqual(mm.legacy_quality('遗忘复习'), 0.9)
        self.assertEqual(mm.legacy_quality('学习档案'), 0.6)
        self.assertEqual(mm.legacy_quality('学习新知识'), 0.0)
        self.assertEqual(mm.legacy_quality('s59'), 0.0)

    def test_legacy_info_uses_unknown_difficulty_and_prior_mastery(self):
        point = {'date': '2026-12-01', 'value': 0.6, 'source': '错题复习', 'delta': 0.1}
        # 质量 0.5 × 0.8 = 0.4，p 取更新前的掌握度 0.5。
        self.assertAlmostEqual(mm.legacy_info(point), 0.4 * 0.5 * 0.5)
        self.assertEqual(mm.legacy_info({'value': 0.6, 'source': '学习新知识', 'delta': 0.1}), 0.0)


class ReplayTests(unittest.TestCase):
    def test_replay_accumulates_and_ages(self):
        points = [
            {'date': '2026-12-01', 'value': 0.5, 'source': '学习档案', 'delta': 0.0},
            {'date': '2026-12-11', 'value': 0.6, 'source': '错题复习', 'delta': 0.1},
        ]
        result = mm.replay(points, date(2026, 12, 11))
        first = 0.48 * 0.5 * 0.5
        second = mm.decay(first, 10) + 0.4 * 0.5 * 0.5
        self.assertAlmostEqual(result['trace'][0], first)
        self.assertAlmostEqual(result['trace'][1], second)
        self.assertAlmostEqual(result['info'], second)

    def test_replay_prefers_stored_v2_information(self):
        points = [
            {'date': '2026-12-01', 'value': 0.5, 'source': '学习档案', 'delta': 0.0},
            {'date': '2026-12-02', 'value': 0.55, 'source': '变式训练', 'delta': 0.05,
             'model': 'v2', 'info': 1.25},
        ]
        same_day = mm.replay(points, date(2026, 12, 2))
        self.assertAlmostEqual(same_day['trace'][1], 1.25)
        self.assertAlmostEqual(same_day['info'], 1.25)
        later = mm.replay(points, date(2026, 12, 2) + timedelta(days=45))
        self.assertAlmostEqual(later['info'], 1.25 / 2)

    def test_replay_ignores_broken_points(self):
        points = [None, 'x', {'value': 'oops'},
                  {'date': 'not-a-date', 'value': 0.5, 'source': '学习档案', 'delta': 0}]
        result = mm.replay(points, date(2026, 12, 27))
        self.assertEqual(len(result['trace']), 4)
        self.assertGreaterEqual(result['info'], 0.0)

    def test_state_for_uses_prior_without_evidence(self):
        empty = mm.state_for(None, [], date(2026, 12, 27))
        self.assertAlmostEqual(empty['theta'], mm.PRIOR_THETA)
        self.assertAlmostEqual(empty['sigma'], mm.PRIOR_SIGMA)
        self.assertAlmostEqual(empty['uncertainty'], 1.0)
        self.assertEqual(empty['confidence'], 'low')
        self.assertEqual(empty['trace'], [])
        known = mm.state_for(0.8, [], date(2026, 12, 27))
        self.assertAlmostEqual(known['value'], 0.8)
        self.assertLess(known['low'], 0.8)
        self.assertGreater(known['high'], 0.8)
