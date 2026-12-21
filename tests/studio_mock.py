"""Isolated UI test launcher for the Studio learning space. Never installed in the application backend.

The desktop app starts this module as ``backend.__main__`` in a sandbox, so the real
Studio routes, persistence, DPAPI protection and streaming sanitizer run against a mocked
model transport. No network, no real key, no real user data, no paid model calls.

Environment:
  FINEDU_TEST_ROOT    repository root (required)
  FINEDU_TEST_LOG     optional file receiving one JSON line per model request (for assertions)
"""
from __future__ import annotations

import asyncio
import json
import os
import sys
from pathlib import Path

root = Path(os.environ["FINEDU_TEST_ROOT"])
sys.path.insert(0, str(root / ".venv" / "Lib" / "site-packages"))
import backend

sys.path.insert(1, str(root))  # Real API imports authority.tokens from repository root.
backend.__path__ = [str(root / "backend")]

import httpx
from backend import __main__ as server
from backend.api import create_app


class _SseStream(httpx.AsyncByteStream):
    """Deliver SSE in awkward slices so protocol/reasoning leakage is exercised end to end."""

    def __init__(self, pieces: list[tuple[str, str]]):
        self.pieces = pieces

    async def __aiter__(self):
        for index, piece in enumerate(self.pieces):
            delta: dict[str, str] = {"content": piece}
            if index % 2 == 0:
                delta["reasoning_content"] = "隐藏思考内容不应显示 THINK-SECRET"
            payload = {"choices": [{"delta": delta}]}
            yield ("data: " + json.dumps(payload, ensure_ascii=False) + "\n\n").encode("utf-8")
            await asyncio.sleep(0.035)
        yield b"data: [DONE]\n\n"

    async def aclose(self) -> None:
        return None


def _payload(request) -> dict:
    try:
        value = json.loads(request.content or b"{}")
    except (ValueError, TypeError):
        return {}
    return value if isinstance(value, dict) else {}


def _system(payload: dict) -> str:
    messages = payload.get("messages")
    if not isinstance(messages, list):
        return ""
    for message in messages:
        if isinstance(message, dict) and message.get("role") == "system":
            return message.get("content") if isinstance(message.get("content"), str) else ""
    return ""


def _action(payload: dict) -> tuple[str, str]:
    system = _system(payload)
    if "教师备课助手" in system:
        role = "teacher"
        if "多轮讨论" in system:
            action = "discussion"
        elif "教学设计" in system:
            action = "design"
        elif "命制" in system:
            action = "exercise"
        else:
            action = "feedback"
    else:
        role = "student"
        if "学生学习教练" in system:
            action = "coach"
        elif "练习生成助手" in system:
            action = "practice"
        else:
            action = "review"
    return role, action


ANSWERS = {
    ("student", "coach"): "先把目标说清楚：理解一次函数的图像与斜率，再做两道题检验。",
    ("student", "practice"): "第一题：求 y=2x+1 的截距；第二题：比较两条直线的斜率。",
    ("student", "review"): "你的第二步漏乘了常数项，先自己再算一遍这一步。",
    ("teacher", "discussion"): "这一节可以从生活情境切入，再让学生归纳一次函数的斜率与截距。",
    ("teacher", "design"): "教学目标：理解斜率含义；课堂活动：分组画图比较两条直线。",
    ("teacher", "exercise"): "基础题：求 y=2x+1 的截距；提升题：比较两条直线的斜率。",
    ("teacher", "feedback"): "学生已掌握截距，建议补充斜率符号的针对性练习。",
}

SUGGESTIONS = {
    ("student", "coach"): "给我出两道由易到难的练习题，先不要告诉我答案",
    ("student", "practice"): "把最后一题改成应用题并给出提示",
    ("student", "review"): "先给我一点提示，让我自己再试一次",
}

META = {
    "student": '{"subject":"数学","topic":"一次函数"}',
    "teacher": '{"subject":"数学","stage":"初中","topic":"一次函数"}',
}


async def provider(request):
    if request.url.path.endswith("/models"):
        models = [
            {"id": "mock-studio", "name": "Mock Studio", "input_modalities": ["text"],
             "output_modalities": ["text"]},
            {"id": "mock-vision", "name": "Mock Vision", "input_modalities": ["text", "image", "file"],
             "output_modalities": ["text"]},
        ]
        return httpx.Response(200, json={"data": models})
    payload = _payload(request)
    role, action = _action(payload)
    log = os.environ.get("FINEDU_TEST_LOG", "")
    if log:
        with open(log, "a", encoding="utf-8") as handle:
            handle.write(json.dumps({
                "role": role, "action": action, "model": payload.get("model"),
                "stream": bool(payload.get("stream")),
                "user": [m.get("content") for m in payload.get("messages", [])
                         if isinstance(m, dict) and m.get("role") == "user"],
                "history": [{"role": m.get("role"), "content": m.get("content")}
                            for m in payload.get("messages", [])
                            if isinstance(m, dict) and m.get("role") in ("user", "assistant")],
                "system_has_study": "FINEDU_STUDY" in _system(payload),
            }, ensure_ascii=False) + "\n")
    if request.url.path.endswith("/chat/completions"):
        visible = "【模拟回答】" + ANSWERS[(role, action)]
        hidden = "\nFINEDU_STUDIO_META:" + META[role]
        if (role, action) in SUGGESTIONS:
            hidden += "\nFINEDU_SUGGESTION:" + json.dumps(
                {"text": SUGGESTIONS[(role, action)]}, ensure_ascii=False)
        # Second-round flows are opted in by the UI test so the first-round smoke stays simple.
        # Markers are deliberately hidden protocol lines; none of them may ever reach the UI.
        if os.environ.get("FINEDU_TEST_SECOND_ROUND") == "1":
            if (role, action) == ("student", "coach"):
                hidden += ('\nFINEDU_STUDY: {"op":"profile","markdown":'
                           '"# 学习画像\\n- 函数基础扎实，能主动复盘"}')
                hidden += ('\nFINEDU_STUDY: {"op":"plan","markdown":'
                           '"# 周计划\\n- 周一复习一次函数"}')
            elif (role, action) == ("student", "practice"):
                hidden += '\nFINEDU_MEMORY: {"kind":"note","content":"记忆秘密不应显示在界面"}'
            elif (role, action) == ("student", "review"):
                hidden += '\nFINEDU_GRADE: {"score":88,"topics":["一次函数"],"mistakes":[]}'
        full = visible + hidden
        pieces = [full[i:i + 13] for i in range(0, len(full), 13)]
        return httpx.Response(200, headers={"content-type": "text/event-stream"},
                              stream=_SseStream(pieces))
    return httpx.Response(404, json={"error": "unexpected mock route"})


server.create_app = lambda token, vault, **kwargs: create_app(token, vault, httpx.MockTransport(provider), **kwargs)
server.main()
