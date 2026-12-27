import unittest
from datetime import date, timedelta

from backend import forgetting_curve as fc


class RetentionTests(unittest.TestCase):
    def test_retention_decays_with_time_and_stays_in_bounds(self):
        self.assertEqual(fc.retention(4.0, 0), 1.0)
        self.assertGreater(fc.retention(4.0, 1), fc.retention(4.0, 2))
        self.assertLess(fc.retention(4.0, 30), 0.01)
        self.assertEqual(fc.retention(4.0, -2), 1.0)
        self.assertEqual(fc.retention(0, 3), 0.0)

    def test_interval_is_when_retention_reaches_the_threshold(self):
        for stability in (2.0, 4.0, 10.0, 60.0):
            interval = fc.interval_for(stability)
            self.assertGreaterEqual(interval, 1)
            self.assertLessEqual(interval, fc.MAX_INTERVAL)
            # 间隔当天保留率已经降到阈值附近，前一天还明显高于阈值。
            self.assertLessEqual(fc.retention(stability, interval), fc.REVIEW_THRESHOLD + 0.1)
            self.assertGreaterEqual(fc.retention(stability, interval - 1), fc.REVIEW_THRESHOLD - 0.1)
        # 间隔至少 1 天：记忆强度再小也不会当天重做。
        self.assertEqual(fc.interval_for(0.1), 1)
        self.assertEqual(fc.interval_for(1000), fc.MAX_INTERVAL)

    def test_interval_and_stability_round_trip(self):
        for interval in (1, 2, 3, 5, 8, 13, 30, 64):
            self.assertEqual(fc.interval_for(fc.stability_for_interval(interval)), interval)

    def test_risk_level_bands(self):
        self.assertEqual(fc.risk_level(0.0), 'low')
        self.assertEqual(fc.risk_level(fc.RISK_MEDIUM), 'medium')
        self.assertEqual(fc.risk_level(fc.RISK_HIGH), 'high')


class UpdateTests(unittest.TestCase):
    def test_band_names(self):
        self.assertEqual(fc.band(0.0), 'again')
        self.assertEqual(fc.band(0.2), 'again')
        self.assertEqual(fc.band(0.5), 'hard')
        self.assertEqual(fc.band(0.8), 'good')
        self.assertEqual(fc.band(1.0), 'easy')

    def test_success_grows_stability_and_failure_shrinks_it(self):
        memory = fc.new_memory(4.0, date(2026, 12, 20))
        good = fc.review(memory, 0.8, date(2026, 12, 21))
        hard = fc.review(memory, 0.5, date(2026, 12, 21))
        easy = fc.review(memory, 1.0, date(2026, 12, 21))
        again = fc.review(memory, 0.2, date(2026, 12, 21))
        self.assertGreater(hard['stability'], memory['stability'])
        self.assertGreater(good['stability'], hard['stability'])
        self.assertGreater(easy['stability'], good['stability'])
        self.assertLess(again['stability'], memory['stability'])
        self.assertEqual(again['interval'], 1)
        self.assertEqual(again['reps'], 0)
        self.assertEqual(again['lapses'], 1)
        self.assertEqual(good['reps'], 1)
        self.assertEqual(good['lastReview'], '2026-12-21')
        self.assertEqual(good['due'], (date(2026, 12, 21) + timedelta(days=good['interval'])).isoformat())

    def test_spacing_effect(self):
        memory = fc.new_memory(4.0, date(2026, 12, 20))
        soon = fc.review(memory, 0.8, date(2026, 12, 21))
        late = fc.review(memory, 0.8, date(2026, 12, 26))
        self.assertGreater(late['stability'], soon['stability'])
        # 同一天反复复习几乎不涨。
        same_day = fc.review(soon, 0.8, date(2026, 12, 21))
        self.assertLess(same_day['stability'] - soon['stability'], late['stability'] - memory['stability'])

    def test_stability_stays_within_bounds(self):
        memory = fc.new_memory(fc.MAX_STABILITY, date(2026, 1, 1))
        for day in range(1, 40):
            memory = fc.review(memory, 1.0, date(2026, 1, 1) + timedelta(days=day))
        self.assertEqual(memory['stability'], fc.MAX_STABILITY)
        memory = fc.new_memory(1.0, date(2026, 1, 1))
        for day in range(1, 10):
            memory = fc.review(memory, 0.0, date(2026, 1, 1) + timedelta(days=day))
        self.assertEqual(memory['stability'], fc.MIN_STABILITY)
        self.assertEqual(memory['lapses'], 9)

    def test_repeated_successes_expand_the_interval(self):
        memory = fc.new_memory(fc.initial_stability(0.5), date(2026, 12, 24))
        today = date(2026, 12, 24)
        intervals = [memory['interval']]
        for _ in range(10):
            today += timedelta(days=memory['interval'])
            memory = fc.review(memory, 0.8, today)
            intervals.append(memory['interval'])
        self.assertEqual(intervals[:6], [1, 2, 3, 4, 6, 8])
        self.assertTrue(all(b >= a for a, b in zip(intervals, intervals[1:])))
        self.assertGreaterEqual(intervals[-1], 30)


class RecordTests(unittest.TestCase):
    def test_ensure_keeps_memory_and_converts_legacy_rows(self):
        memory = fc.new_memory(3.0, date(2026, 12, 20))
        self.assertIs(fc.ensure(memory, stability=9.0, last_review=date(2026, 12, 1)), memory)
        legacy = {'due': '2026-12-26', 'interval': 3, 'ease': 2.5, 'reps': 2, 'lapses': 1,
                  'lastReview': '2026-12-23', 'lastResult': 'good'}
        converted = fc.ensure(legacy, stability=9.0, last_review=date(2026, 12, 1))
        self.assertTrue(fc.is_memory(converted))
        self.assertEqual(converted['interval'], 3)
        self.assertEqual(converted['due'], '2026-12-26')
        self.assertEqual(converted['reps'], 2)
        self.assertEqual(converted['lapses'], 1)
        self.assertEqual(converted['lastResult'], 'good')
        self.assertAlmostEqual(converted['stability'], fc.stability_for_interval(3), places=2)

    def test_ensure_uses_archive_due_date_when_given(self):
        record = fc.ensure(None, stability=fc.stability_for_stage(1), last_review=date(2026, 12, 24),
                           due=date(2026, 12, 30))
        self.assertEqual(record['due'], '2026-12-30')
        self.assertEqual(record['interval'], 6)
        derived = fc.ensure(None, stability=fc.stability_for_stage(1), last_review=date(2026, 12, 24))
        self.assertEqual(derived['due'], '2026-12-25')

    def test_predict_reports_retention_risk_and_due(self):
        memory = fc.new_memory(fc.stability_for_stage(1), date(2026, 12, 24))
        today = fc.predict(memory, date(2026, 12, 25))
        self.assertEqual(today['daysSince'], 1)
        self.assertEqual(today['retention'], 0.7)
        self.assertEqual(today['risk'], 0.3)
        self.assertEqual(today['level'], 'low')
        self.assertTrue(today['dueToday'])
        self.assertEqual(today['overdue'], 0)
        later = fc.predict(memory, date(2026, 12, 30))
        self.assertEqual(later['level'], 'high')
        self.assertGreater(later['risk'], today['risk'])
        fresh = fc.predict(fc.review(memory, 0.8, date(2026, 12, 25)), date(2026, 12, 25))
        self.assertEqual(fresh['risk'], 0.0)
        self.assertFalse(fresh['dueToday'])

    def test_initial_stability_stage_and_date_parsing(self):
        self.assertEqual(fc.initial_stability(0.0), 1.0)
        self.assertEqual(fc.initial_stability(0.5), 4.0)
        self.assertEqual(fc.initial_stability(None), fc.initial_stability(fc.DEFAULT_MASTERY))
        self.assertEqual(fc.initial_stability(5), fc.initial_stability(1.0))
        self.assertEqual(fc.initial_stability(-1), fc.initial_stability(0.0))
        self.assertEqual(fc.stability_for_stage(1), fc.stability_for_interval(1))
        self.assertEqual(fc.stability_for_stage('x'), fc.stability_for_interval(1))
        self.assertEqual(fc.stability_for_stage(3), fc.stability_for_interval(4))
        self.assertEqual(fc.parse_date('2026-12-25T10:00:00'), date(2026, 12, 25))
        self.assertIsNone(fc.parse_date('2026-13-01'))
        self.assertIsNone(fc.parse_date(None))


if __name__ == '__main__':
    unittest.main()
