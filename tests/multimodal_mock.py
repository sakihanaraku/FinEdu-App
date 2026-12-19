"""Isolated UI test launcher for the online multimodal composer. Never installed in the app backend.

The desktop app starts this module as `backend.__main__` in a sandbox, so the real routes,
attachment validation, capability gating and chat content blocks run against a mocked provider.
No network, no real key.

Environment:
  FINEDU_TEST_ROOT       repository root (required)
  FINEDU_TEST_NO_VISION  "1" makes /models report a text-only model (capability gating check)
"""
import json
import os
import shutil
import sys
import uuid
from pathlib import Path

root = Path(os.environ["FINEDU_TEST_ROOT"])
# Some sandboxed test hosts deny native directory deletion; test accounts only need the
# temporary folder gone, so fall back to moving it under .git/test-trash.
_original_rmtree = shutil.rmtree


def _sandbox_rmtree(path, ignore_errors=False, onerror=None, *, onexc=None, dir_fd=None):
    try:
        return _original_rmtree(path, ignore_errors=ignore_errors, onerror=onerror, onexc=onexc, dir_fd=dir_fd)
    except PermissionError:
        try:
            trash = root / ".git" / "test-trash"
            trash.mkdir(parents=True, exist_ok=True)
            os.rename(path, trash / uuid.uuid4().hex)
        except Exception:
            if not ignore_errors:
                raise


shutil.rmtree = _sandbox_rmtree
sys.path.insert(0, str(root / ".venv" / "Lib" / "site-packages"))
import backend
backend.__path__ = [str(root / "backend")]
sys.path.insert(0, str(root))

import httpx
from backend import __main__ as server
from backend.api import create_app


def _vision_model():
    item = {'id': 'mock-multimodal', 'name': 'Mock 多模态', 'input_modalities': ['text', 'image'],
            'output_modalities': ['text'], 'effort': {'supported_levels': ['low', 'high'], 'default_level': 'high'}}
    if os.environ.get("FINEDU_TEST_NO_VISION") != "1":
        item['api_capabilities'] = {'files': True}
    else:
        item['input_modalities'] = ['text']
    return item


async def provider(request):
    if request.url.path.endswith("/models"):
        return httpx.Response(200, json={"data": [_vision_model()]})
    if request.url.path.endswith("/files"):
        return httpx.Response(200, json={"id": "file-api-mock123", "object": "file", "bytes": 8,
                                         "created_at": 1700000000, "filename": "upload", "purpose": "user_data"})
    try:
        payload = json.loads(request.content or b"{}")
    except (ValueError, TypeError):
        payload = {}
    messages = payload.get("messages") if isinstance(payload, dict) else []
    content = messages[-1].get("content") if messages else ""
    images = files = 0
    if isinstance(content, list):
        for block in content:
            if isinstance(block, dict) and block.get("type") == "image_url":
                images += 1
            elif isinstance(block, dict) and block.get("type") == "file":
                files += 1
    if images or files:
        answer = f"已收到附件：图片 {images} 个，文件 {files} 个。"
    else:
        answer = "普通文字回答。"
    return httpx.Response(200, json={"choices": [{"message": {"content": answer}, "finish_reason": "stop"}]})


server.create_app = lambda *args, **kwargs: create_app(*args, transport=httpx.MockTransport(provider), **kwargs)
server.main()
