"""Isolated UI test launcher. Never installed in the application backend."""
import os
from pathlib import Path
import sys
import json

root = Path(os.environ["FINEDU_TEST_ROOT"])
sys.path.insert(0, str(root / ".venv" / "Lib" / "site-packages"))
import backend
backend.__path__ = [str(root / "backend")]

import httpx
from backend import __main__ as server
from backend.api import create_app


async def provider(request):
    if request.url.path == "/models":
        model = dict(id="mock", input_modalities=["text"], output_modalities=["text"])
        return httpx.Response(200, json={"data": [model]})
    plan = """一次函数复习计划 · 每天 20 分钟

周一　画出 y = 2x + 1 和 y = 2x − 1，比较截距。
周二　把斜率从 2 改为 −2，观察直线的方向。
周三　用两点求斜率，再代入求截距。
周四　联立两个一次函数，画图核对交点。
周五　用一次函数比较两种计费方案。
周六　重做本周错题，用一句话解释错因。
周日　限时自测 15 分钟，留 5 分钟订正。"""
    answer = "这一周先看图像，再练计算，最后用计费问题检验理解。每天 20 分钟，周日留 5 分钟订正。"
    answer += "\nFINEDU_STUDY: " + json.dumps(dict(op="plan", markdown=plan), ensure_ascii=False)
    return httpx.Response(200, json={"choices": [{"message": {"content": answer}, "finish_reason": "stop"}]})


def sharing_fixture(token, vault):
    from unittest.mock import patch
    from fastapi import HTTPException, Request
    from backend.accounts import Auth, AccountStore

    auth = Auth(AccountStore())
    with patch("backend.api.Auth", return_value=auth):
        app = create_app(token, vault, httpx.MockTransport(provider))
    rows = [
        ("lesson", "document", "一次函数 · 从图像认识斜率", "含课堂活动、例题和课后练习，适合八年级使用。", "teacher", "一次函数.pdf"),
        ("recall", "skill", "主动回忆练习", "根据本周的学习内容设计提问，先尝试作答，再对照提示。", "teacher", "SKILL.md"),
        ("notes", "document", "物理实验笔记：探究浮力", "整理了实验步骤、记录表和常见误差。", "student", "实验笔记.docx"),
    ]

    @app.get("/sharing/v1/resources")
    async def browse(request: Request, mine: bool, q: str, limit: int, kind: str = ""):
        user = auth.username(request.headers["X-FinEdu-Auth"])
        assert user and limit == 20
        return {"items": [dict(id=i, kind=k, title=t, description=d, fileName=f, size=4096, sha256="a" * 64,
                               author=a, role=a, mine=user == a, createdAt="2026-12-17T08:00:00Z")
                          for i, k, t, d, a, f in rows
                          if (not mine or user == a) and (not kind or k == kind) and q in t + d + a],
                "nextCursor": None}

    @app.delete("/sharing/v1/resources/{resource_id}", status_code=204)
    async def withdraw(resource_id: str, request: Request):
        user = auth.username(request.headers["X-FinEdu-Auth"])
        for row in rows:
            if row[0] == resource_id and row[4] == user:
                rows.remove(row)
                return
        raise HTTPException(403)

    # The real /sharing/v1 routes are registered by create_app first and would shadow the
    # fixture routes above (Starlette matches in registration order), so put the fixture in front.
    fixture = [route for route in app.router.routes
               if route.path.startswith("/sharing/v1/") and route.endpoint in (browse, withdraw)]
    app.router.routes[:] = fixture + [route for route in app.router.routes if route not in fixture]
    app.openapi_schema = None

    return app


server.create_app = (sharing_fixture if os.environ.get("FINEDU_TEST_SHARING") == "1"
                     else lambda token, vault: create_app(token, vault, httpx.MockTransport(provider)))
server.main()
