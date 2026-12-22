"""Cross-regression for merged Studio routes and upstream usage accounting.

Uses only local temp storage and httpx.MockTransport with fake credentials.
"""
from __future__ import annotations

import unittest

from test_studio_api import MODEL, StudioFeatureBase


class StudioUsageMergeTests(StudioFeatureBase):
    async def test_studio_job_reports_once_measured_usage_and_context(self):
        await self.login('student')
        sid = await self.new_session()
        started = await self.client.post(f'/studio/sessions/{sid}/turns', json={
            'action': 'coach', 'prompt': '为什么复利越早越好？'})
        self.assertEqual(started.status_code, 201, started.text)
        turn = started.json()['turn']
        self.provider_usage = {
            'prompt_tokens': 70, 'completion_tokens': 15, 'total_tokens': 85,
            'prompt_cache_hit_tokens': 40, 'prompt_cache_miss_tokens': 30,
            'completion_tokens_details': {'reasoning_tokens': 4},
        }
        submitted = await self.client.post('/jobs', json={
            'model': MODEL, 'effort': 'none', 'mode': 'coach',
            'prompt': '为什么复利越早越好？', 'confirmSend': True,
            'studio': {'sessionId': sid, 'turnId': turn['id']}})
        self.assertEqual(submitted.status_code, 202, submitted.text)
        done = await self.wait_job(submitted.json()['id'])
        self.assertEqual(done['state'], 'completed', done)
        self.assertTrue(done['studio']['saved'], done)
        self.assertEqual(done['usage'], {
            'steps': 1, 'promptTokens': 70, 'completionTokens': 15, 'totalTokens': 85,
            'cacheHitTokens': 40, 'cacheMissTokens': 30, 'cacheReported': True,
            'reasoningTokens': 4, 'lastPromptTokens': 70, 'contextWindow': 128000,
        })
        self.assertEqual(len(self.requests), 1, 'Studio submission must make one model call')
        stored = (await self.client.get(f'/studio/turns/{turn["id"]}')).json()['turn']
        self.assertEqual(stored['assistantMessage']['content'], self.reply)
        self.assertEqual(stored['state'], 'completed')


if __name__ == '__main__':
    unittest.main()
