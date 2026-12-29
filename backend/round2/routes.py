"""Round 2 路由装配。

各业务模块暴露 ``add_routes(api, scope, call, *, studio_scope=None)``：
- ``api``：FastAPI 应用；
- ``scope(request)``：返回当前请求身份对应的 ``Round2Store``（在线取账户上下文，离线取租约）；
- ``call(fn, *args, **kwargs)``：在线程池中执行阻塞的存储操作；
- ``studio_scope(request)``：既有 Studio 存储入口（只读复用，用于目录/证据等跨域读取）。
统一任务模块（``tasks``）另外接收 ``hooks``：模型接收方解析与调度器入口由 api.py 注入。
"""
from __future__ import annotations

import importlib

MODULES = (
    'compat',
    'trash',
    'tasks',
    'refs',
    'bookmarks',
    'teaching',
    'learning',
)


def add_round2_routes(api, scope, *, studio_scope=None, hooks=None) -> None:
    from starlette.concurrency import run_in_threadpool

    def call(fn, *args, **kwargs):
        return run_in_threadpool(fn, *args, **kwargs)

    for name in MODULES:
        try:
            module = importlib.import_module(f'{__package__}.{name}')
        except ImportError as exc:  # 开发期容错：模块尚未落地时不阻断其他路由
            if exc.name != f'{__package__}.{name}':
                raise
            continue
        if name == 'tasks':
            module.add_routes(api, scope, call, studio_scope=studio_scope, hooks=hooks)
        else:
            module.add_routes(api, scope, call, studio_scope=studio_scope)
