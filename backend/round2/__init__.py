"""FinEdu 第二轮：本地加密业务服务（回收站、任务、引用、背景、版本、证据、成长）。

所有持久化都经 :class:`Round2Store` 以 DPAPI 加密落盘，按账户 + 角色隔离。
路由由 :func:`backend.round2.routes.add_round2_routes` 挂在 api.create_app 的实例上。
"""
from .contracts import Round2Error, Round2Forbidden, Round2Gone, Round2Invalid, Round2NotFound, Round2Conflict, Round2Unavailable
from .store import Round2Store

__all__ = [
    'Round2Store',
    'Round2Error',
    'Round2Forbidden',
    'Round2Gone',
    'Round2Invalid',
    'Round2NotFound',
    'Round2Conflict',
    'Round2Unavailable',
]
