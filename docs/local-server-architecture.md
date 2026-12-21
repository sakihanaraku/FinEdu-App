# 本地服务端与远端业务边界

当前整合方式保留 Python FastAPI 业务后端，职责拆成三层：

```text
WPF
  └─ Python FastAPI（课程、工作区、共享适配、API 兼容）
       ├─ 本地 C worker：llama.cpp 推理（私有 stdin/stdout 管道）
       ├─ 本地 C auth：账户库只读密码校验（私有外部运行包）
       └─ 远端 C：在线授权、设备/组织管理、共享平台
```

本地 C 组件不监听 TCP/HTTP 端口，也不接受远端请求。远端统一服务端
`finedu_server_c.exe` 不链接 llama.cpp、不携带模型，也不提供 `/local/*` 路由，
因此远端永远不承担推理责任。

账户隔离仍以现有 SQLite 账户库、用户名哈希目录和 DPAPI 离线授权文件为
边界；离线令牌使用 `offline.` 前缀，与在线 bearer token 分开。远端签发
的受管授权仍须经过本地账户、设备绑定和有效期复核，用户名相同不会自动
映射为同一远端主体。

## 构建与开关

`server-c/build.ps1` 只构建远端 `finedu_server_c.exe`，不会编译或打包本地问答组件。
负责离线推理的自研 worker 源码（`server-c/local-ai/`）与固定版本的 llama.cpp 上游源码
子集（`server-c/third_party/llama.cpp/`，MIT）随仓库保存，供桌面端单独运行
`server-c/build-local.ps1` 构建为 `finedu-local.exe`，不进入远端发布包。本地 C auth
校验器、已编译的 worker、模型权重及可选的 Vulkan/CUDA 运行库仍是评委机/桌面端的外部
运行资产，也不进入远端服务端发布包；模型和运行库的许可边界见
[第三方声明](../THIRD_PARTY_NOTICES.md#llamacpp)。

Python 默认保留原生校验作为兼容回退。要在联调机启用 C 密码校验，设置：

```powershell
$env:FINEDU_LOCAL_C_AUTH = '1'
```

该开关只切换本地密码校验实现，不改变账户库格式、DPAPI 格式、
远端共享协议或 Python 业务接口。若本地 C 组件缺失，生产启动不会静默
扩大权限；启用开关时组件不可用会返回账户服务不可用。
