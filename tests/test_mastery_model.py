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
