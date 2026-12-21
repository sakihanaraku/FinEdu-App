import asyncio
import json
import unittest

import httpx

from backend.agent import DELEGATION_MARKER, Generation, Scheduler, Usage, generate


class UsageTests(unittest.IsolatedAsyncioTestCase):
    async def test_stream_usage_chunk_without_choices(self):
        bodies = []

        def provider(request):
            bodies.append(json.loads(request.content))
            events = [
                {'choices': [{'delta': {'content': '答'}}]},
                {'choices': [{'delta': {'content': '案'}, 'finish_reason': 'stop'}]},
                {'choices': [], 'usage': {
                    'prompt_tokens': 100, 'completion_tokens': 20, 'total_tokens': 120,
                    'prompt_cache_hit_tokens': 80, 'prompt_cache_miss_tokens': 20,
                    'completion_tokens_details': {'reasoning_tokens': 5},
                }},
            ]
            content = ''.join(f'data: {json.dumps(event)}\n\n' for event in events) + 'data: [DONE]\n\n'
            return httpx.Response(200, headers={'content-type': 'text/event-stream'}, content=content)

        async with httpx.AsyncClient(transport=httpx.MockTransport(provider)) as client:
            usage = Usage()
            answer, _ = await generate(client, b'sk-usage-test', 'tutor', '问题',
                                       Generation('mock', 'none', None, 128000), usage=usage)
        self.assertEqual(answer, '答案')
        self.assertEqual(bodies[0]['stream_options'], {'include_usage': True})
        self.assertEqual(usage.view(), {
            'steps': 1, 'promptTokens': 100, 'completionTokens': 20, 'totalTokens': 120,
            'cacheHitTokens': 80, 'cacheMissTokens': 20, 'cacheReported': True,
            'reasoningTokens': 5, 'lastPromptTokens': 100, 'contextWindow': 128000,
        })

    async def test_generic_cached_token_details_are_supported(self):
        def provider(request):
            return httpx.Response(200, json={
                'choices': [{'message': {'content': '答案'}, 'finish_reason': 'stop'}],
                'usage': {'prompt_tokens': 50, 'completion_tokens': 7,
                          'prompt_tokens_details': {'cached_tokens': 30}},
            })

        async with httpx.AsyncClient(transport=httpx.MockTransport(provider)) as client:
            usage = Usage()
            await generate(client, b'sk-usage-test', 'tutor', '问题',
                           Generation('mock', 'none', None), usage=usage)
        self.assertEqual(usage.cache_hit_tokens, 30)
        self.assertEqual(usage.cache_miss_tokens, 20)
        self.assertEqual(usage.total_tokens, 57)
        self.assertTrue(usage.cache_reported)

    async def test_workflow_aggregates_all_model_calls(self):
        async def provider(request):
            messages = json.loads(request.content)['messages']
            system, prompt = messages[0]['content'], messages[-1]['content']
            if '只读子代理' in system:
                text, numbers = '子代理建议', (30, 5, 25, 5)
            elif DELEGATION_MARKER in system:
                text = DELEGATION_MARKER + json.dumps([
                    {'role': '分析', 'task': '任务一', 'dependsOn': []},
                    {'role': '复核', 'task': '任务二', 'dependsOn': []},
                ])
                numbers = (50, 10, 40, 10)
            else:
                text, numbers = '汇总完成', (100, 20, 90, 10)
            prompt_tokens, completion_tokens, hit, miss = numbers
            return httpx.Response(200, json={
                'choices': [{'message': {'content': text}, 'finish_reason': 'stop'}],
                'usage': {
                    'prompt_tokens': prompt_tokens, 'completion_tokens': completion_tokens,
                    'total_tokens': prompt_tokens + completion_tokens,
                    'prompt_cache_hit_tokens': hit, 'prompt_cache_miss_tokens': miss,
                },
            })

        async with httpx.AsyncClient(transport=httpx.MockTransport(provider)) as client:
            scheduler = Scheduler(client, timeout=5)
            try:
                job = scheduler.submit(b'sk-usage-test', 'tutor', '问题',
                                       Generation('mock', 'none', None, 128000), workflow=True)
                await asyncio.wait_for(job.task, 3)
            finally:
                await scheduler.cancel_all()
        self.assertEqual(job.state, 'completed')
        self.assertEqual(job.view()['usage'], {
            'steps': 4, 'promptTokens': 210, 'completionTokens': 40, 'totalTokens': 250,
            'cacheHitTokens': 180, 'cacheMissTokens': 30, 'cacheReported': True,
            'reasoningTokens': 0, 'lastPromptTokens': 100, 'contextWindow': 128000,
        })


if __name__ == '__main__':
    unittest.main()
