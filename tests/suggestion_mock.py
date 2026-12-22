"""Isolated UI test launcher for the smart suggestion preview. Never installed in the application backend.

Mirrors tests/approval_mock.py: the desktop app starts this module as `backend.__main__`, so the real
routes, marker stripping and job view run against a mocked model transport. No network, no real key.

Environment:
  FINEDU_TEST_ROOT        repository root (required)
  FINEDU_TEST_SUGGESTION  "0" disables the suggestion marker (degradation check)
  FINEDU_TEST_SLOW        prompt substring that makes the mocked model answer slowly (cancel check)
"""
import asyncio
import json
import os
import sys
from pathlib import Path

root = Path(os.environ["FINEDU_TEST_ROOT"])
sys.path.insert(0, str(root / ".venv" / "Lib" / "site-packages"))
import backend
sys.path.insert(1, str(root))  # The real API imports authority_py.tokens from the repository root.
backend.__path__ = [str(root / "backend")]

import httpx
from backend import __main__ as server
from backend.api import create_app

# Role phrases from backend/agent.py identify the mode without depending on the prompt layout.
ROLES = (
    ("备课讨论伙伴", "discussion"),
    ("课程设计师", "lesson"),
    ("命题老师", "quiz"),
    ("学习反馈教练", "review"),
    ("学习教练", "coach"),
    ("耐心的学科导师", "tutor"),
)

# Plain single-line suggestions: no markdown, no structural characters, 15-60 characters.
SUGGESTIONS = {
    "discussion": "把刚才的教学思路整理成一份45分钟的课堂教案",
    "tutor": "再出一道同类题，我自己独立做一遍",
    "coach": "给我出三道由易到难的练习题，先不要告诉我答案",
    "lesson": "为这节课补充一个五分钟的课堂导入活动",
    "quiz": "把最后两道题调整为综合应用题",
    "review": "先给我一点提示，让我自己再试一次",
}

ANSWERS = {
    "discussion": "这一节可以先从生活情境切入，再让学生自己归纳一次函数的斜率与截距。",
    "tutor": "先看图像，再练计算，最后用一道应用题检验理解。",
    "coach": "先把目标说清楚：今天弄懂一次函数的图像与斜率，再做两道题检验。",
    "lesson": "教学目标：理解斜率含义。课堂活动：分组画图比较两条直线，结尾用一道应用题收束。",
    "quiz": "第1题 求 y=2x+1 的截距。第2题 比较两条直线的斜率大小。",
    "review": "你的第二步漏乘了常数项，先自己再算一遍这一步。",
}


def _payload(request):
    try:
        body = json.loads(request.content or b"{}")
    except (ValueError, TypeError):
        return {}
    return body if isinstance(body, dict) else {}


def _mode(payload) -> str:
    messages = payload.get("messages")
    if not isinstance(messages, list):
        return "tutor"
    for message in messages:
        if isinstance(message, dict) and message.get("role") == "system":
            content = message.get("content")
            if isinstance(content, str):
                for phrase, mode in ROLES:
                    if phrase in content:
                        return mode
            break
    return "tutor"


def _last_user_text(payload) -> str:
    messages = payload.get("messages")
    if not isinstance(messages, list):
        return ""
    for message in reversed(messages):
        if isinstance(message, dict) and message.get("role") == "user":
            content = message.get("content")
            if isinstance(content, str):
                return content
    return ""


async def provider(request):
    if request.url.path.endswith("/models"):
        model = dict(id="mock", name="mock-chat", input_modalities=["text"], output_modalities=["text"])
        return httpx.Response(200, json={"data": [model]})
    payload = _payload(request)
    slow = os.environ.get("FINEDU_TEST_SLOW", "")
    if slow and slow in _last_user_text(payload):
        # Long enough for the desktop client to cancel the job before it completes.
        await asyncio.sleep(20)
    mode = _mode(payload)
    answer = ANSWERS.get(mode, ANSWERS["tutor"])
    if os.environ.get("FINEDU_TEST_SUGGESTION") != "0":
        answer += "\nFINEDU_SUGGESTION: " + json.dumps(
            {"text": SUGGESTIONS.get(mode, SUGGESTIONS["tutor"])}, ensure_ascii=False)
    return httpx.Response(200, json={"choices": [{"message": {"content": answer}, "finish_reason": "stop"}]})


server.create_app = lambda token, vault, **kwargs: create_app(token, vault, httpx.MockTransport(provider), **kwargs)
server.main()
