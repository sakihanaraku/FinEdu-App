# FinEdu 离线授权与 C 端接入

## 部署边界

当前桌面启动的是本机 Python 服务。默认模式用现有 SQLite 账户核验密码，普通本机登录仍可用，授权计时只限制显式的离线会话，不是强制联网许可证。注册、首次登录、授权均不冒充远程身份。独立 C 共享测试服不是在线身份颁发者。

受管部署由本地服务启动时为 `create_app` 注入 `offline_authority`，并使用专用的已预配账户库和数据根。禁止将受管账户库交给非受管入口，适配器缺失应拒绝启动，不能降级到本机模式。设备绑定、签名验证、撤销轮询与在线共享接入见[受管试用清单](unified-pilot.md)。离线只读本机已有的本人资料，不缓存远端共享正文。

## 桌面契约

`POST /auth/login?username=…&mode=…` 沿用进程令牌和当前 Windows 用户的 DPAPI UTF-16LE 口令信封。桌面登录窗口不提供登录方式选择，固定使用 `mode=auto`：先验证本机密码，再对已配置的在线授权服务执行连接测试（未配置在线服务的本机安装直接使用本机登录）。

- 在线服务有响应：正常在线登录并自动刷新离线授权（教师、学生均 30 天，受管部署取远端上限），返回 `offlineExpiresAt`。
- 没有服务端响应（连接测试失败或在线确认时连接中断）：自动切换离线登录，校验本机密码与已保存授权并签发独立离线会话；没有有效离线授权时返回 403 `服务端未响应，且本机未授权离线使用或授权已失效。`
- 服务端明确拒绝（账户/设备撤销或角色不匹配）：返回 403 并撤销本机会话，不自动降级为离线。

显式 `mode` 仍保留给本地接口与回归测试：

| mode | 含义 |
|---|---|
| `auto` | 自动连接测试；在线优先，无响应切换离线（桌面默认） |
| `local`（接口默认） | 普通登录，不自动续期；受管部署必须在线确认 |
| `enable` | 普通登录并明确授权或续期，增加 `offlineExpiresAt`（UTC Unix 秒） |
| `offline` | 校验本机密码和已保存授权，只签发独立的进程内离线令牌；返回 `offline: true` 和原到期时间 |
| `revoke` | 普通登录并撤销此账户的本机授权，保留个人资料 |

桌面切换账户时可带原账户令牌和 `replace=true`，新身份验证成功后撤销原会话、清理未完成上传，并在没有其他该账户普通会话时取消后台任务和释放密钥上下文。
离线令牌可读 `/auth/state`、`/status`、学生本人的 `/workspace`、`/workspace/memories`、`/study/archive` 和本人发布的共享列表与内容，可使用下列本地问答接口，可登出。其余业务请求默认拒绝；切换账户须重新验证口令。离线不读取云端模型凭据或同步远端数据。退出只结束会话，撤销才删除授权。

### 本地问答

开发机准备 Windows x64 MinGW-w64 GCC/G++、CMake 和 Ninja，在仓库根目录运行 `powershell -NoProfile -ExecutionPolicy Bypass -File server\build-local.ps1`。构建脚本直接使用随仓库固定的 llama.cpp b6500 上游源码子集（`server/third_party/llama.cpp/`，提交 `a7a98e0fffed794396b3fbad4dcdbbc184963645`），不再联网克隆或下载源码；CPU worker 已按此方式完成干净构建验证。发布时保留既有 WPF 与 Python 环境，额外按以下相对路径带上文件，不要分发整个构建目录或服务端私钥：

```text
server/build/local/
    finedu-local.exe
    LICENSE-llama.cpp.txt
    model.gguf
```

模型另行选择可信、可再分发、带兼容对话模板、支持至少 4096 上下文的单文件 GGUF 指令模型，同时附上该模型要求的许可和说明。也可以在仓库根目录运行 `llm_setup.bat`：选择已有 GGUF，或从 `ggml-org/Qwen3-1.7B-GGUF` 安装固定版本并校验 SHA256 的 Qwen3-1.7B Q4_K_M，程序会写入 `server/build/local/model.gguf`。批处理只是启动器，实际功能由 C 程序 `llm_setup.exe` 提供（源码 `llm_setup.c`）；缺少 exe 时启动器会调用 `build_llm_setup.bat`，使用 Visual Studio 2017 或更高版本的 MSVC x64 工具链编译（需安装“使用 C++ 的桌面开发”工作负载）。常用命令：

```text
llm_setup.bat                             # 交互菜单
llm_setup.bat --model "D:\models\model.gguf"
llm_setup.bat --qwen                      # 下载并校验 Qwen3-1.7B Q4_K_M
llm_setup.bat --check-mirror
llm_setup.bat --status
```

下载默认使用 `hf-mirror.com` 镜像，可通过环境变量 `HF_ENDPOINT` 覆盖，例如设为 `https://huggingface.co`；`--check-mirror` 可检测下载源是否可达，安装 Qwen 前也会自动检测。Qwen 下载支持断点续传，完成后校验文件和 SHA256。构建脚本不下载权重；`llm_setup.bat` 只配置模型，推理组件仍需按上文构建。目标机无需安装 llama.cpp、Ollama 或编译器；CPU 要兼容构建时启用的指令集。模型列表只检查文件存在，不能证明模型可加载。随仓 llama.cpp 的版本、MIT 许可、上游署名与分发边界见[第三方声明](../THIRD_PARTY_NOTICES.md#llamacpp)，源码及许可位于 `server/third_party/llama.cpp/`。

离线启动入口 `start_offline.cmd` 会在缺少本地模型时直接显示模型设置菜单，可安装 Qwen、配置已有 GGUF，或选择“不安装，直接启动”。使用 `start_offline.cmd --no-install`（或 `--skip-setup`）可跳过模型检查和安装。跳过安装后应用仍可启动，但在配置模型前“本地问答”不可用；需要单独重新配置模型时可运行 `llm_setup.bat`。

离线登录后，桌面端调用本机 FastAPI 的 `GET /local/models`、`POST /local/jobs`（`prompt`、可选 `history`/`backend`，以及默认开启外部计算工具委派的 `enable_tools`）、`GET /local/jobs/{id}` 与 `DELETE /local/jobs/{id}`。离线令牌还可使用 `GET /local/tools` 与 `POST /local/tools/execute` 直接查询或调用本地确定性计算工具；工具的适用场景、LLM 多轮交互协议与结果校验规则见[离线数学计算工具](offline-math-tools.md)。沿用进程会话和离线账户令牌，任务按令牌隔离。现有在线 `/jobs` 不对离线会话开放。推理在独立的 C 进程中完成，静态链接 llama.cpp，经私有管道返回文本，不需要运行授权服务器或开放新端口。

每个后端同时运行一个推理任务。首次提问按逻辑处理器数量选择 1～8 个线程，根据模型原生窗口、KV 缓存估算及可用物理内存和提交余量选择上下文（最高 32768），预留四分之一供输出（最高 8192）。轮询响应 `localProfile` 提供实际窗口、输出预算、线程数、前缀复用量与 GPU 卸载设置。初始化和首段输出分别限时 120 秒，后续片段停滞限时 60 秒。

同一离线令牌下复用模型，仅复用与本轮输入完全匹配的 token 前缀；模型空闲时按系统可用内存分档驻留 5、15 或 30 分钟，低于 1.5 GiB 时回收空闲进程。取消、授权失效、换令牌或正常关闭时释放。只做临时文字问答与本机纯函数数学工具计算，不使用附件、学习记忆、档案写入或自动云端回退。本地问答开启工具模式时，模型可把算术、符号代数和数值求解委派给本机计算模块，经独立结果复核后再整理为最终回答；详见[离线数学计算工具](offline-math-tools.md)。离线授权限制的是应用内入口，并非对分发的模型文件做访问控制。

默认构建为 CPU 版，请始终保留 `finedu-local.exe`。无 SDK 时可用官方 b6500 Windows x64 Vulkan 包运行 `powershell -NoProfile -ExecutionPolicy Bypass -File server\build-local.ps1 -VulkanZip <压缩包路径>`。脚本核对 SHA256，随包额外分发 `finedu-vulkan.exe`、`ggml-vulkan.dll`、`ggml-base.dll`，目标机需有支持 Vulkan 的显卡驱动。具备 Vulkan SDK 的开发机也可改用 `-Vulkan` 从源码构建。

CUDA 版额外构建：`powershell -NoProfile -ExecutionPolicy Bypass -File server\build-local.ps1 -CudaZip <llama-b6500-bin-win-cuda-12.4-x64.zip路径> -CudaRuntime <可信CUDA12运行库目录>`。额外携带 `finedu-cuda.exe` 及其同级 `cuda/` 子目录（`ggml-cuda.dll`、`ggml-base.dll`、`cudart64_12.dll`、`cublas64_12.dll`、`cublasLt64_12.dll`）。校验覆盖官方插件压缩包，不覆盖另行提供的运行库。分发前核对运行库许可和目标机 NVIDIA 驱动。首次运行或 `%TEMP%\FinEdu-CUDA` 缓存被清理后可能需等待数十秒，演示前可先在目标机完成一次本地提问。

「设置 → 推理设置」按账户保存在本机，下次提问生效。`POST /local/jobs` 可选 `backend` 字段：`auto`（默认，CUDA → Vulkan → CPU）、`cuda`、`vulkan`、`cpu`。指定引擎不可用时提示失败，不自动换引擎。GPU 可用显存超过权重大小加 4 GiB 时请求全层卸载。`localProfile.backend` 和 `gpuLayers` 表示实际后端与 llama.cpp 报告的卸载层数。使用 `FINEDU_TEST_LOCAL_AI=1`、`FINEDU_REQUIRE_GPU=1` 和 `FINEDU_TEST_ENGINE=cuda` 运行 `tests.test_offline.OfflineTests.test_local_ai` 可强制验证两轮 CUDA，不接受回退。

## 计时与存储

- 本机教师、学生上限均为 30 天，从授权时刻计算，不按日历日清零。每次离线重登复用绝对到期时间。运行中也检查单调时钟，当前时间比已记录时间早超过 120 秒时拒绝离线使用。每分钟和正常退出时保存时间进度，离线校验失败不删除学习数据。
- `offline/local/`、`offline/managed/` 分开保存授权；文件名是用户名哈希，内容为 DPAPI 密封的到期时间与已见时间，额外绑定用户名、密码派生材料、账户盐及受管身份。通过同目录临时文件原子替换，不落盘令牌或明文口令。不改变原 profile、学习库解密材料、共享 v1 文件格式。
- 后端请求前和返回前复核会话；桌面每秒显示剩余时间、每 15 秒复核会话，到期或无法确认时锁定主视图。不能防止有系统权限者恢复旧磁盘快照、篡改程序或直接查看未加密的共享文件和档案；这不是 Windows 文件系统级的多用户隔离。

## 远程 C 服务接入

`backend/offline.py` 中的 `OfflineAuthority` 是本地受信适配器接口，不是接收客户端自报授权的 HTTP 路由。

1. `subject(username, salt)` 只查经过可信预配的本地绑定，返回稳定的签发方、设备 ID 和永久用户 ID 组成的唯一标识。禁止按同名合并，禁止接受桌面传入的角色、时限或用户 ID。离线调用不得联网。远程角色与本地账户权限必须在预配时核对；当前只有内置 `teacher` 具备教师权限。
2. `confirm(subject)` 由适配器验证当前在线认证结果及设备授权，返回可信的绝对过期秒数。本机取它与角色上限的较早者。桌面自动登录在在线确认成功后落盘或续期离线授权，离线回退只读取已保存授权，不会在服务不可用时延长到期时间。不能把本机 DPAPI 信封、进程令牌或本地 bearer 当成远程凭证。
3. 暂时不可用抛 `AuthorityUnavailable`，返回 503，保留原授权且不自动回退；明确封禁或撤销抛 `AuthorityDenied`，返回 403 并作废对应授权和会话。断网时不能实时获知远程撤销。存储异常返回 503，不能显示为密码错误。

## 回归

在仓库根目录运行，使用 Windows DPAPI、临时数据目录和模拟身份适配器，无真实密钥：

```powershell
.\.venv\Scripts\python.exe -m unittest tests.test_offline tests.test_auth -v
dotnet build desktop\FinEduApp.csproj -c Release --no-restore
powershell -NoProfile -ExecutionPolicy Bypass -File .\tests\ui_login.ps1 -OfflineCheck
```

界面测试要求先关闭本仓库的 FinEdu 实例。测试只缩短沙箱授权，不调整系统时钟。
