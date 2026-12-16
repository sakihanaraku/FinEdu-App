# FinEdu 交接文档（多 AI 并行改动指南）

> 面向接手本项目的 AI / 开发者。动手前先读完本文，按「工作区划分」领取互不重叠的文件范围；共享文件保持单一写者。
> 最近更新：2026-12-16 · 对应版本 `0.3.0`（`app-meta.json`）· 当前 HEAD 以 `git log -1 --oneline` 为准

## 0. 30 秒速览

- 产品：**FinEdu**（仓库文件夹仍叫 `FinEdu-App-main`，可执行文件/命名空间/数据目录仍是 `FinEduApp`，这是有意的兼容决定，不要改）。
- 形态：Windows 桌面应用 = WPF（.NET 8，`desktop/`）+ 本机 FastAPI 子进程（Python 3.11+，`backend/`）。Python 子进程只监听 `127.0.0.1` 随机端口，由 WPF 启动并管理生命周期。
- 功能：知识答疑（**多轮对话**：会话记录、对话气泡、追问带 `history`、失败/取消轮次不进入后续上下文、复制对话）/ 备课设计 / 练习生成 / 作业点评（后三种为**独立单次任务**）；对话气泡与单次结果均支持离线 **Markdown + LaTeX 数学公式渲染**；左侧记录支持右键「重命名… / 复制内容 / 删除… / 清空全部历史…」；可并行提交、排队、取消、复制结果；模型列表与思考档位从 DeepSeek `/models` 读取，生成请求不再写死 4096 tokens；思考档位用 Gemini 渐变轨道 + 白色圆钮的滑块浮层选择（参考 dsh-reasoning-effort 浅色主题，C#/WPF 重写，MIT 声明见 `THIRD_PARTY_NOTICES.md`）。
- 密钥：前端密码框 → DPAPI(CurrentUser) 封装 → 后端校验/内存持有；可选再经 DPAPI 写入 `%LOCALAPPDATA%\FinEduApp\key.dpapi`。前端从不读回密钥。
- 当前验证：**28 项离线自动化测试通过**（service 18、framing 5、metadata 5）；构建 0 警告 0 错误。真实 DeepSeek 联机验收独立进行，自动化使用模拟服务与假密钥。
- 构建前查看 `git status` 并关闭正在运行的 `FinEduApp.exe` 实例。

## 1. 路径与快速命令

```powershell
$repo = 'C:\Users\akanexxxx\Documents\Project\FinEdu-App-main'
# 根目录还有一层入口：C:\Users\akanexxxx\Documents\Project\Start.cmd
# （它只做 call "%~dp0FinEdu-App-main\Start.cmd" %*，改启动逻辑请改仓库内的 Start.cmd）
```

```powershell
# 构建（改 desktop/ 或 csproj 后必须手动重建；Start.cmd 只在 exe 缺失时才构建）
Set-Location $repo
dotnet build desktop\FinEduApp.csproj -c Release      # 期望：0 个警告，0 个错误

# 测试（全部离线，不调用付费 API）
.\.venv\Scripts\python.exe -m unittest discover -s tests -v

# 启动（后台、不阻塞当前进程）
$p = Start-Process -FilePath "$repo\desktop\bin\Release\net8.0-windows\FinEduApp.exe" -WorkingDirectory $repo -PassThru

# 关窗口（优先走正常关闭，让后端优雅退出）
Get-Process FinEduApp -ErrorAction SilentlyContinue | ForEach-Object { $_.CloseMainWindow() | Out-Null }
Start-Sleep -Milliseconds 1500
Get-Process FinEduApp -ErrorAction SilentlyContinue
```

环境事实（本机）：Windows 11；`.venv` 为 32 位 Python 3.14（要求 ≥3.11）；全局 .NET SDK 11.0.101 可构建 `net8.0-windows`，运行需要 .NET 8 Desktop Runtime；`Start.cmd` 会优先用 `.tools\sdk\dotnet.exe`（若存在）。详见 `README.md`。

## 2. 代码地图

| 路径 | 职责 | 修改注意 |
|---|---|---|
| `app-meta.json` | 程序元数据（`name`/`version`/`codename`/`description`），前端启动时读取 | 仓库根目录副本优先；构建会把根副本拷到 exe 旁；改后**重启生效**，无需重编译 |
| `desktop/AppMeta.cs` | 元数据加载与清洗（根优先→exe 旁回退；缺失/损坏回退默认；codename 白名单式清洗） | 与 `tests/test_metadata.py`、`README.md`「程序元数据」同步 |
| `desktop/MainWindow.xaml` / `.xaml.cs` | 主界面、四种模式（选中标记滑动与文案淡入动画）、会话记录/任务列表、多轮对话与气泡、右键菜单、重命名/复制/删除/清空、轮询、取消、后端断连恢复、窗口适配、`ApplyMeta` | **最热文件**；同一时间只允许一个 AI 改；不要改 `Title`/`AutomationId` 约定（见 §8）；对话/历史规则见 §3、§6 |
| `desktop/MarkdownView.xaml` / `.xaml.cs` | 离线 Markdown + LaTeX 展示控件（用于单次任务 `Answer` 与对话气泡 `Body`）；支持 `Compact`/`InvertSurface`/`IsError`/`PlainMode`、原文同步 `AutomationProperties.Name`、气泡内滚轮转发 | 保持 `Answer`/`Body` 的 `AutomationId` 与 `Name`（原始 Markdown 文本）；复制动作读原始文本而非渲染树 |
| `desktop/MarkdownRenderer.cs` | 基于 `Markdig 1.6.0` 的 WPF `FlowDocument` / `InlineCollection` 渲染器（标题、列表、任务清单、引用、圆角 GFM 表格、带复制按钮的代码块、行内/块级公式） | 不启用下标/上标扩展（防误伤 `5~10`）；禁用远端图片自动拉取；链接仅允许 `http/https` |
| `desktop/LatexRenderer.cs` | LaTeX 预处理（保护代码/货币、转 `\(...\)`/`\[...\]`）、归一化（`aligned`/`cases`/矩阵/常用命令/裸 CJK）与基于 `WpfMath 2.1.0` 的有界缓存矢量渲染（256 条、4000 字符上限） | 保持零反射基线探针与异常降级（回退等宽源码）；勿移除长度与缓存上限 |
| `desktop/RenameWindow.xaml` / `.xaml.cs` | 重命名会话对话框（`NameBox` 最多 80 字符、空名称提示、`NewTitle` 返回） | 由 `MainWindow.MenuRename` 打开；改 UIA 名称同步 §8；`CaptionButtons` 复用；不要改成直接改 `Entry.Title` 的快捷入口（重命名逻辑集中在 `RenameEntry`） |
| `desktop/ModelMenu.xaml` / `.xaml.cs` | 输入区右下的「模型与思考」胶囊与浮层菜单（模型/思考两行入口、模型列表与刷新、思考滑块宿主、恢复默认、主菜单/子视图与 Esc 层级） | 只做展示与事件回调（`ModelPicked`/`EffortPicked`/`ResetRequested`/`RefreshRequested`）；状态与 `/models` 请求在 `MainWindow.xaml.cs`；显式 `none`（关闭）不能被归一成默认档；浮层宽度按视图自适应（主菜单/模型 360、思考滑块 316，`MenuSurfaceWidth`/`EffortSurfaceWidth`）且右对齐胶囊；思考视图内嵌 `EffortSlider`，选档保持打开、选模型关闭；改 UIA id 同步 §8 |
| `desktop/EffortSlider.cs` | 思考等级滑块控件：Gemini 浅色渐变圆角轨道 + 波纹/粒子/光晕/拖拽尾迹 + 白色圆形旋钮；点击/拖动（拖动中实时预览档位与选中刻度，松手吸附提交）、键盘 `←`/`→`/`Home`/`End`；`EffortChosen` 回调；`SetState(options, currentEffort, enabled)` | 布局/视觉常量集中在顶部（当前 `PreferredHeight 82`、`TrackTop 10`、`TrackHeight 26`、`TicksCenterY 56`、`NameTop 66`、`KnobDiameter 28`/`KnobMargin 14`、`KnobCenterY 23` 等）；固定 Gemini 配色（无家族主题/角色精灵/速度线）；改尺寸须同步 `ModelMenu.xaml` 的 `EffortControl.Height`、`ModelMenu.xaml.cs` 的 `EffortSurfaceWidth` 与 §7 轨道几何；参考 `THIRD_PARTY_NOTICES.md`，勿删 MIT 声明；`EffortSlider` 是 Grid，无 AutomationPeer，UIA 只能看到 `EffortName`（§8） |
| `THIRD_PARTY_NOTICES.md` | 第三方来源、许可与修改说明（dsh-reasoning-effort MIT、Markdig BSD-2-Clause、WpfMath/XamlMath.Shared MIT + OFL-1.1） | 必须随仓库保留；新增 NuGet/开源依赖时同步 |
| `desktop/Backend.cs` | 启动/握手/停子进程、HTTP 客户端、模型列表、DPAPI 封装、`Exited` 事件、`Status`/`ModelInfo`/`JobInfo`/`ChatTurn`（`role`/`content`）记录、`Submit(..., history)` | 改接口字段必须同步 `backend/api.py` 与 `MainWindow.xaml.cs`；`history` 为空时不发送该字段 |
| `desktop/SettingsWindow.xaml` / `.xaml.cs` | 设置窗口：左侧功能导航（密钥设置、关于 FinEdu），右侧详细内容；当前仅「密钥设置」有内容，「关于 FinEdu」留空占位 | `Nav` 选中项切换 `Page` 内容；`KeySettings` 状态变化经 `StatusChanged` 回写 `Current`，关闭后由 `MainWindow` 刷新 `KeyState` |
| `desktop/KeySettings.xaml` / `.xaml.cs` | 密钥设置用户控件（PasswordBox/SecureString、记住开关、移除确认、`StatusChanged` 事件） | 不要用 `PasswordBox.Password` 回读密钥；`Remember` 初值来自 `status.Remembered`；`Unloaded` 时清空密码框 |
| `desktop/CaptionButtons.xaml` / `.xaml.cs` | 自绘标题栏按钮 + NativeWindow 命中测试（保证 Snap 布局、最大化可点） | 动窗口边缘/最大化前先读它和 `FitToWorkArea` |
| `desktop/App.xaml` / `.xaml.cs` | 应用入口、共享画刷与按钮样式（`Primary` 等） | — |
| `desktop/FinEduApp.slnx` | 解决方案文件（仅引用 `FinEduApp.csproj`），供 IDE / `dotnet build desktop\FinEduApp.slnx` 使用 | 项目文件增删时同步；发布构建入口仍是 csproj |
| `backend/__main__.py` | 生成 session token、随机端口、stdout 握手、父进程 EOF 退出、uvicorn 配置 | 握手格式与 `Backend.StartAsync` 是契约；`log_level='critical'` 防污染 stdout |
| `backend/api.py` | `create_app()`：鉴权中间件、`/status`、`/credential`、`/jobs` 契约与大小限制、`Submission.history`（`HistoryMessage(role, content)`，最多 24 条、每条 1–8000 字符、与 prompt 合计 ≤28000）、固定中文错误文案 | 错误文案前端会直接展示；不要回传上游错误正文；POST 上限 200000（PUT 4096） |
| `backend/agent.py` | `list_models()`、`ROLES` 角色提示词、`SYSTEM_SUFFIX`/`MULTI_TURN_NOTE`、`generate(..., history=())`、`Job`、`Scheduler`（并发 3 + 等待 12、30 分钟超时、prune） | `messages = [system, *history, user]`；tutor（含无历史首轮）始终追加多轮提示 `MULTI_TURN_NOTE`；不要引入等待点破坏准入原子性；只发固定安全错误 |
| `backend/vault.py` | DPAPI 封装、`valid_key`、`Vault` 原子写、16 KB 文件上限 | 密钥不进日志/异常；写盘走临时文件 + `os.replace` |
| `tests/test_service.py` | 服务契约、模型目录、思考档位、调度、轮换、超时、错误脱敏、DPAPI 往返、多轮 `history` 契约（消息构造/条数与字符上限/单次任务不带 history 等，18 项） | 用 mock transport + 假 key；新增后端行为优先在这里补 |
| `tests/test_framing.py` | 真实 HTTP 分帧/大小限制（chunked 拒绝、POST 200000 字节边界等，5 项） | 改鉴权/大小限制必跑 |
| `tests/test_metadata.py` | `app-meta.json` 契约（5 项） | 改元数据字段/格式时同步；**测试会读仓库根 JSON**，验证改值后要还原 |
| `Start.cmd` | 找 Python → 建/校验 venv → 装依赖 → 缺 exe 时完整构建（输出可见），exe 已存在时每次启动做静默增量构建（`dotnet build -c Release`，SDK 不可用或被运行中的 exe 锁住时回退现有 exe）→ 校验 Runtime → 启动 | ASCII + CRLF；`cmd` 语法，不要用 PowerShell；改动必须做 fresh 副本验证 |
| `README.md` / `CHANGELOG.md` / `HANDOVER.md` | 使用说明 / 变更日志 / 本文 | 每个改动都要追加 CHANGELOG；本文件在重大变更后更新 |
| `FinEdu-preview.png` / `FinEdu-chat.png` / `FinEdu-menu.png` / `FinEdu-effort.png` | README 预览：初始主界面（干净、无密钥）/ 知识答疑多轮对话 / 会话右键菜单 / 思考滑块演示（均 1160×790，干净无其他窗口遮挡；后三张使用 mock 模型名与假密钥状态） | UI 改动后重截替换同名文件；旧名 `FinEduApp-preview.png` 已废弃；截图前关闭其他遮挡窗口/覆盖层；对话/菜单预览用真实鼠标右键截图；`FinEdu-preview.png` 必须是无密钥初始态 |
| `LICENSE` / `.gitignore` / `.gitattributes` | 许可 / 忽略（`.venv`、`.tools`、`bin/obj`、`*.dpapi` 等）/ 行尾（`*.cmd` 强制 CRLF） | 构建产物不提交 |

## 3. 接口契约（改一侧必须同步另一侧 + 测试）

**进程握手**：`python -E -s -m backend` 启动后，stdout 第一行输出 `{"port": <int>, "session": "<token>"}`；之后不再写 stdout。会话令牌只放请求头，不进命令行/URL。

**请求约束**：仅 `127.0.0.1`；所有请求必须带 `X-FinEdu-Session`（常量时间比较）；带 `Origin` 头一律 403；`PUT`/`POST` 必须带十进制 `Content-Length`（`PUT` ≤4096、`POST` ≤200000），`Transfer-Encoding`/缺长度/超限 → 413；默认响应 `Cache-Control: no-store`。

| 方法 | 路径 | 请求 | 成功响应 | 说明 |
|---|---|---|---|---|
| GET | `/status` | — | `{configured, remembered, loadError}` | 无密钥内容 |
| GET | `/models` | — | `{models:[{id,name,levels,defaultLevel,limit,contextWindow}]}` | 读取当前密钥可用的文本模型；换密钥清除目录，需要重新获取 |
| PUT | `/credential?remember=true\|false` | Body = DPAPI 封装后的密钥字节（上限 4096） | 同 `/status` | 格式非法 → 400；解密失败 → 400；保存失败 → 503（保持旧密钥） |
| DELETE | `/credential` | — | 同 `/status` | 移除内存与磁盘密钥 |
| POST | `/jobs` | `{mode, prompt, model, effort, history?}`；`mode ∈ tutor/lesson/quiz/review`；`prompt` 1–8000 字符（trim 后非空）；`history` 可选，`[{role: user\|assistant, content: 1–8000}]`，最多 24 条，`len(prompt)+sum(len(content)) ≤ 28000` | 202 `{id, state, answer, error}` | 未配置密钥或模型不在目录 → 409；思考档位不支持 → 422；`history` 过长 → 422 `对话上下文过长，请新建对话。`；槽位满（15）→ 429；体校验失败统一 → 422 `请检查任务类型、输入长度、对话历史及所选模型参数。` |
| GET | `/jobs/{id}` | — | `{id, state, answer, error}` | 不存在/已清理 → 404 |
| DELETE | `/jobs/{id}` | — | `{id, state, answer, error}` | 取消；已结束任务返回当前视图 |

- 任务状态机：`queued → running → completed | failed | cancelled`；`finished` 后保留约 30 分钟或最近 100 条（`Scheduler.prune`，提交与每 60 秒清理）。
- 并发：最多 3 个生成请求和 12 个等待任务；每个生成任务最长 30 分钟（不含排队）。另预留一个上游连接用于模型目录，目录刷新串行，每次远端请求最长 9 秒。
- 错误文案（`detail`，前端原样显示）：`请先配置 DeepSeek 密钥。`、`任务队列已满，请等待或取消其他任务。`、`任务不存在或已过期。`、`请检查任务类型、输入长度及所选模型参数。`、`请输入有效的 Secret Key，不含空格或换行。`、`密钥解密失败，请重新输入。`、`密钥存储不可用，未更改配置。`、`拒绝访问。`、`请求大小无效。`
- 生成失败文案（写入 `job.error`）为固定中文提示，不透传远端错误正文。`finish_reason == "length"` 时保留部分答案并提示截断；如果没有正文，则提示降低思考等级或缩小范围。
- 上游请求体按界面选择生成：`model` 来自 `/models`，`reasoning_effort` 来自思考滑块当前档位。思考关闭时只发送 `thinking={"type":"disabled"}`，不发送 `reasoning_effort`。存在远端 `max_output_tokens` 时原样作为 `max_tokens`，否则不发送该字段。不自动续写或增加计费请求；答案中若出现明文密钥会被替换为 `[已隐藏]`。
- 多轮对话（仅知识答疑）：`history` 只由前端在当前对话的**已成功完成**轮次中构造（失败的提问/回答、取消的提问、错误气泡与进行中的轮次都不发送），单次任务（lesson/quiz/review）即使带 `history` 也会原样透传（前端不发送）。`agent.generate` 组装 `messages = [system, *history, {user: prompt}]`；tutor 模式在系统提示词末尾始终追加 `MULTI_TURN_NOTE`（`这是多轮对话：请结合上文回答当前问题，不要重复已经讲过的内容。`，含无历史首轮，由 `tests/test_service.py` 固化）；其余模式不追加。前端截断预算：每条 ≤8000（超长截断为 `…（已截断）`，按 UTF-16 代理对安全回退）、合计 ≤20000、最多 24 条，从最新轮次向前取并保持 `user/assistant` 顺序；后端 28000 字符上限仍为最终防线。

## 4. 红线（任何 AI 都不要做）

1. **密钥安全**：不得让前端读回密钥、不得把密钥写入配置/历史/日志/命令行/错误文案；不得移除 DPAPI 封装或内存清理；测试只用假 key（`sk-test...` 等）与 mock transport，**不要用真实 Key 跑自动化**或发起真实计费请求。
2. **不弱化后端边界**：不开放 `docs/openapi`、不放宽 `X-FinEdu-Session`/`Origin`/大小限制、不开启代理/重定向（`trust_env=False`、`UseProxy=false`、`AllowAutoRedirect=false`）、不把上游错误正文透传给前端、后端仍只绑 `127.0.0.1`、仍单进程（多 worker 会破坏调度器状态）。
3. **不要改**：exe 名 `FinEduApp.exe`、命名空间 `FinEduApp`、数据目录 `%LOCALAPPDATA%\FinEduApp`、`Start.cmd` 文件名；不要重新加回顶部 `deepseek-flash` 胶囊（用户明确要求去掉）；不要提交 `bin/`、`obj/`、`.venv/`、`.tools/`、`*.dpapi`、个人截图/临时调试文件；不要删除用户的 `%LOCALAPPDATA%\FinEduApp\key.dpapi`（除非清理自己测试产生的假密钥并确认）。
4. **不要同时**：两个 AI 同时 `dotnet build` 到同一 `desktop\bin`；同时启动多个 app 实例；一边改 `app-meta.json` 一边跑 `tests/test_metadata.py`（测试读仓库根文件）；同时改同一个共享文件（见 §5）。
5. **UI 文案与交互**：中文界面、固定错误提示、`AutomationId`（`BrandName`、`VersionPillText`、`KeyState`、`Settings`、`Run`、`Stop`、`Copy`、`LengthLabel`、`Question`、`Hint`、`Example`、`Prompt`、`History`、`NoHistory`、`Counter`、`ResultTitle`、`ResultStatus`、`ConversationScroll`、`ConversationList`、`Empty`、`EmptyText`、`Answer`、`ModelPill`、`PillModel`、`PillEffort`、`ModelRow`、`EffortRow`、`ResetDefault`、`ModelsBack`、`RefreshModels`、`ModelOption_<id>`、`EffortBack`、`EffortName`、`EffortHint`、`NoticeText`、`RetryModels`、`ModelsNotice`、`NameBox`；右键菜单项文本 `重命名…`/`复制内容`/`删除…`/`清空全部历史…`；重命名窗口 `重命名会话`、按钮 `保存`/`取消`）被冒烟脚本/UIA 使用，改名前先全仓搜索并同步说明；思考子视图已改为滑块，不再有 `EffortOption_*` 行；`EffortSlider` 为 Grid、无 AutomationPeer；最小窗口 950×660、默认 1160×790。
6. **不要把真实 API Key、学生个人信息写进任何文件/提交/截图**。
7. **第三方许可**：`desktop/EffortSlider.cs` 与 `THIRD_PARTY_NOTICES.md` 中 dsh-reasoning-effort（MIT）的署名、许可全文与修改说明不得删除或含糊化；当前仅做代码与样式移植（Gemini 配色 + 白色圆钮），未再分发原项目角色精灵/图片素材；扩大移植范围或引入外部素材时同步更新声明。
8. **对话历史规则**：不要把失败/取消的提问或回答、错误气泡、进行中轮次送入 `history`；不要放宽后端的 `24 条`/`28000 字符`/`8000 字符单项` 上限；不要在前端把 `history` 持久化；改 `history` 契约必须同步前后端与测试（§3、§6）。

## 5. 多 AI 并行分工（关键）

**总原则**：按目录/文件写域分工，一个文件同一时间只有一个写者（owner）；共享文件由 owner 改或由整合者串行合并；每包独立分支（推荐 `git worktree` 或独立 clone），各自在分支上 commit，最后由整合者审查合并、统一构建/测试/冒烟。

| 工作包 | 建议 owner 写域 | 不要碰 | 适用任务 |
|---|---|---|---|
| **A. 桌面界面/交互** | `desktop/MainWindow.xaml`、`MainWindow.xaml.cs`、`RenameWindow.*`、`ModelMenu.*`、`EffortSlider.cs`、`SettingsWindow.*`、`KeySettings.*`、`CaptionButtons.*`、`App.xaml*` | `backend/*`、`Backend.cs`、`Start.cmd` | 布局/主题/模式/快捷键/会话列表/多轮对话与右键管理/结果区/窗口行为/模型与思考浮层/思考滑块视觉 |
| **B. 桌面服务层** | `desktop/Backend.cs`、`desktop/FinEduApp.csproj`、`app.manifest` | 后端文案/契约（需与 C 对齐）、`MainWindow.xaml.cs` | 启动握手/重启/HTTP 超时/DPAPI 封装/程序集版本 |
| **C. 后端** | `backend/*.py`、`tests/test_service.py`、`tests/test_framing.py` | `desktop/*` | 调度/超时/错误映射/提示词/模型/鉴权/大小限制/多轮 `history` 契约 |
| **D. 启动脚本/环境** | `Start.cmd`（仓库根；根目录 wrapper 仅在必要时） | `.venv`/`.tools` 内容（不提交） | 首次安装、修复 venv、SDK/Runtime 探测、启动提示 |
| **E. 元数据/文档** | `app-meta.json`、`desktop/AppMeta.cs`、`README.md`、`CHANGELOG.md`、`FinEdu-preview.png`、`FinEdu-chat.png`、`FinEdu-menu.png`、`FinEdu-effort.png`、`THIRD_PARTY_NOTICES.md`、`HANDOVER.md` | 业务逻辑文件 | 品牌/版本/代号/元数据字段/文档/预览图/第三方声明 |
| **F. 测试/QA** | 新增测试文件（如 `tests/test_ui_*.py`、`tests/ui_smoke.ps1`）、独立验证报告 | 不改他人测试与源码（发现问题交 owner 修） | 回归矩阵、边界、UIA 冒烟、发布前验收 |

**共享文件清单（必须串行/单一写者）**：`CHANGELOG.md`（各包在顶部 `## [版本]` 下追加自己的条目；合并冲突按版本号排）、`README.md`、`app-meta.json`（E 包 owner）、`desktop/MainWindow.xaml` / `MainWindow.xaml.cs`、`desktop/RenameWindow.*`、`desktop/ModelMenu.*`、`desktop/EffortSlider.cs`（A 包）、`desktop/Backend.cs`（B 包）、`tests/test_service.py` / `tests/test_framing.py`（C 包）、`FinEdu-preview.png` / `FinEdu-chat.png` / `FinEdu-menu.png` / `FinEdu-effort.png`（UI 变更后由 A/E 统一重截）、`THIRD_PARTY_NOTICES.md`（移植范围/许可说明变更时同步）。

**并行操作纪律**
- 构建：先关掉正在运行的 `FinEduApp.exe`；`dotnet build` 串行执行（输出目录文件锁）。构建完再启动 app。
- 启动/关闭：用 `Start-Process` 启动 exe；关闭优先 `CloseMainWindow()`，确认 `FinEduApp` 与 `python` 进程清零；不要留下实例给下一位。
- 运行 `tests/test_metadata.py`、改 `app-meta.json`、截预览图三者不要并发；改完 root JSON 后还原为规范值（见 §9）。
- 每个 AI 的提交应只包含自己写域的改动；不要顺手格式化/重排别人的文件；发现别人文件的问题，写到交接说明里由 owner 处理。
- 合并顺序建议：C（后端契约）→ B（服务层）→ A（界面）→ D（脚本）→ E（元数据/文档）→ F（验收）；契约变更必须先合 C/B 再合 A。

**交接报告模板**（每个 AI 完成时必填）
```
## 完成内容
- 文件：<列表>
- 行为变化：<用户可见变化 / 内部变化>
- 不改动声明：<确认未碰其他写域/共享文件>
## 验证
- dotnet build: <0 warnings / 输出>
- unittest: <Ran N tests ... OK>
- 手工/自动化冒烟：<命令 + 结果>
## 风险与遗留
- <未验证路径/已知限制/需要 lead 决策的点>
```

## 6. 常见改动配方

**加一种任务模式**（A + C + C 测试 + E 文档）
1. `backend/agent.py`：`ROLES` 加 `'<mode>': '<中文角色提示词>'`。
2. `backend/api.py`：`Submission.mode` 的 `Literal[...]` 加新值。
3. `desktop/MainWindow.xaml`：`UniformGrid x:Name="Modes"` 加一个 `RadioButton`（`Tag` 用 Segoe MDL2 图标码，`Checked="ModeChanged"`）。选中标记（`ModeAccent`）与切换动画按 `Options` / `Modes.Children` 的索引自动对齐，无需手调坐标；保持两者顺序一致即可。
4. `desktop/MainWindow.xaml.cs`：`Options` 加 `new Mode("<mode>", "<显示名称>", "<问题标题>", "<示例>")`（如 `new("tutor", "知识答疑", "你想弄懂什么？", "例如…")`），顺序须与 XAML 的 RadioButton 顺序一致（`ModeChanged` / `SelectJob` 用索引映射）。
5. 若新模式要支持多轮对话：`Mode` 目前以 `Code == "tutor"` 判断对话型（`Entry.IsConversation`、`UpdateComposer`、`BuildHistory` 路径）；改成模式列表/标志位时须同步 `SelectJob`/`UpdateComposer`/`Submit`/`Render` 与对话测试；不要把 `lesson/quiz/review` 改成对话型。
6. 在 `tests/test_service.py` 的契约测试里补 mode 往返；更新 `README.md`（功能列表）与 `CHANGELOG.md`。

**改对话/历史/右键管理**（A；`history` 契约改动需 C 同步）
- 数据模型：`Entry`（`IsConversation`、`Messages: ObservableCollection<ChatMessage>`、`PendingUser`、`ConversationTitle`、`Title`/`TitleText`、`Label`、`FailedText`）；`ChatMessage`（`Role=user|assistant|error`、`Text`、`State=normal|pending|error`、通知属性 `Failed`）；`SelectJob` 选中对话时清空 `Prompt`（追问框不残留草稿），选中单次任务时载入 `Prompt`。
- 首轮/追问判定：`followUp = mode.Code == "tutor" && Selected is { IsConversation: true }`；首轮追加 user + pending 气泡（`PendingUser`）；追问先把待发提问追加为 `user` 气泡并置 `pending`，拿到 `JobInfo` 后由 `ApplyUpdate` 更新（成功→`normal` 写入回答；失败/取消→错误气泡 + `Failed=true`；取消时 pending 气泡改为「已取消生成。」）。**`Entry.Update` 对非活动条目直接返回**，追问前必须 `BeginTurn()`；`ApplyUpdate` 用 `entry.Info` 更新 pending（不要用调用参数里的旧 info）。
- 历史构造：`BuildHistory(Entry)` 从最新轮次向前挑 `State=="normal" && !Failed && Text.Length>0` 的 `user/assistant`，预算 `MaxHistoryMessages=24` / `MaxHistoryMessageChars=8000` / `MaxHistoryChars=20000`，超长消息截断并回退代理对；`BuildTranscript` 用于复制（跳过失败/错误/进行中）；`BuildSingleTranscript` 用于单次任务复制。失败/取消的提问不入历史，也不得在后续任何路径重新纳入。
- 右键菜单：`History` 的 `ContextMenu` 定义在 ListBox 上（`MenuRename`/`MenuCopy`/`MenuDelete`/`MenuClearAll`）；**不要把带 `Click` 的 `ContextMenu` 放进 `ItemContainerStyle` 的 Setter**（WPF 运行期会抛 `InvalidCastException`，编译期不报错）。`HistoryItemRightClick` 用 `ItemsControl.ContainerFromElement` 记录 `menuEntry`（不改变选中）；`HistoryContextOpening` 在非行区域 `e.Handled=true`（键盘菜单 `e.CursorLeft<0` 回退 `Selected`）；各菜单处理前取 `(menuEntry ?? Selected)` 并清空 `menuEntry`。WPF ListBox 右键行会原生切换选中，这是预期；菜单动作目标仍以被右击行为准。
- 删除/清空：`DeleteEntry` 若需取消活动任务先 `await service.Cancel` 再移除；清空选中/空区/移除后要同步 `History.SelectedItem`、`NoHistory`、`Counter`、`Render`；`MenuDelete` 确认标题「确认删除」文案 `确定删除「<Title>」吗？`；`MenuClearAll` 确认标题「确认清空」文案 `清空全部会话与任务记录？`；均 `MessageBoxButton.YesNo` + `MessageBoxImage.Question` + 标题作为 caption；确认后删除全部条目并取消所有活动任务。
- 重命名：`RenameWindow(string current)`，`NameBox` 最多 80 字符，空名提示「名称不能为空。」；`RenameEntry` 设置 `TitleOverride` 并通知 `Title`/`TitleText`，不改 `Prompt`/消息内容；会话首问标题自动取首问第一行（≤24 字符，超长加 `…`），重命名后固定不再变化。
- 改 `AutomationId`/文案同步 §8 与冒烟脚本；对话模式 UI 改动后重截 `FinEdu-chat.png` / `FinEdu-menu.png`，并回归取消/失败/清空/右键/重命名（§7）。

**改模型名/参数**（C + 文档）
- 模型元数据读取与请求体参数（`thinking`、`reasoning_effort`、可选 `max_tokens`）在 `backend/agent.py`；同步 `tests/test_service.py` 的 mock 断言（若断言了 body）与 `README.md`。改完需真实 Key 实测确认（当前未实测）。

**改模型/思考选择 UI**（A；勿动后端模型目录契约）
- 展示在 `desktop/ModelMenu.xaml` / `.xaml.cs`：胶囊 + 浮层主菜单（模型/思考/恢复默认）、模型子视图与思考子视图（内嵌 `desktop/EffortSlider.cs`）；状态与 `/models` 请求在 `MainWindow.xaml.cs`（`RefreshModelsAsync`/`PickModel`/`PickEffort`/`ResetModelSelection`），由 `ModelMenu.SetState(models, selected, effort, notice, noticeIsError, busy, canRefresh)` 传入，事件 `ModelPicked`/`EffortPicked`/`ResetRequested`/`RefreshRequested` 回传。
- 显式「关闭」=`effort == "none"`：模型无档位或关闭时都要原样保留，不能被 `DefaultEffort` 覆盖；只有 `DefaultLevel` 属于 `Levels` 时才作为默认档。
- 思考滑块：`RenderModelMenu` 构造 `EffortOption`（`none` + 各档位）并调用 `EffortControl.SetState(options, effectiveEffort, !busy)`；滑块内部处理点击/拖动/键盘，松手或按键时经 `EffortChosen` → `EffortPicked` 提交。**选档后浮层保持打开**，不要改回 `Close()`；拖动中 label 与选中刻度实时跟随最近档位（`SelectedIndexFor` 在 `_dragging` 时用 `_display`），松手吸附到目标档提交；拖动中浮层关闭/失活会回滚、不提交。
- 浮层用 `StaysOpen="True"` + 位置计算（放胶囊上方、右对齐；`VerticalOffset="-14"` 含阴影边距，必须让浮层底边高于胶囊顶边，否则透明阴影会挡住胶囊点击）；点外部/移动/缩放/失活/主视图 Esc 关闭，子视图 Esc 先返回主菜单。WPF 会把浮层内鼠标按下同样隧道到主窗 `PreviewMouseDown`，所以关浮层前必须用 `IsWithinMenu(OriginalSource)` 排除浮层内部点击。
- 思考视图的 `Surface.Width` 用 `EffortSurfaceWidth`（316），其它视图用 `MenuSurfaceWidth`（360）；`ShowView` 切视图时同步宽度并重跑 `PositionMenu()`；胶囊模型名 `PillModel MaxWidth` 当前 190。
- 改 `AutomationId`/文案时同步 §8 与冒烟脚本；UI 改动后重截预览图。

**改思考滑块视觉/尺寸**（A；勿动 `/models` 契约与许可声明）
- 布局与视觉常量集中在 `desktop/EffortSlider.cs` 顶部与绘制函数（`PreferredHeight/PreferredWidth`、`TrackTop/TrackHeight/TrackRadius`、`TicksCenterY/NameTop/HitBottom`、`KnobDiameter/KnobMargin/KnobCenterY`、`DrawRadiationFx` 的 Gemini 波纹/粒子/光晕/拖尾、`DrawKnob` 的白圆/光环/脚影）；固定 Gemini 浅色配色（`GeminiBackground/GeminiAccent/FillStops/PeakStops` 等），无家族主题、无角色精灵、无速度线；参考实现来自 dsh-reasoning-effort（见 `THIRD_PARTY_NOTICES.md`，仓库不保存原项目源码，勿未经声明复制外部素材/源码）。
- 改浮层尺寸须同步三处：`EffortSlider` 常量、`ModelMenu.xaml` 的 `EffortControl.Height`、`ModelMenu.xaml.cs` 的 `EffortSurfaceWidth`（当前 316；轨道宽 302）；并用 §7 的 `EffortName` 几何回归（`trackX = EffortName.X`、`trackCenterY = EffortName.Y - 43`；若改 `NameTop`/`KnobCenterY`，同步该差值）。
- 视觉回归：真实鼠标点击/拖动后核对 label、选中刻度、白色圆钮位置与光环（最高档/拖动时强调色光环）、浮层保持打开；键盘 `←/→/Home/End` 直接提交；`EffortChosen` 只在松手/按键时触发一次（拖动中 `ModelPill` 不变）；更新 `FinEdu-effort.png`（1160×790、无遮挡），并同步 `THIRD_PARTY_NOTICES.md` 的修改说明。

**改品牌/版本/代号**（E）
- 只改 `app-meta.json`（`name`/`version`/`codename`/`description`）；重启应用即生效。
- 发版时同步 `desktop/FinEduApp.csproj`（`<Version>`、`AssemblyTitle`/`Product`/`Description`）与 `desktop/app.manifest`（`assemblyIdentity`），以及 `README.md`、`CHANGELOG.md`、`tests/test_metadata.py` 约束（`version` 为 `x.y.z`、`codename ∈ {alpha, beta}`）。
- UI 改动后重截 `FinEdu-preview.png`（见 §8）。

**加元数据字段**（E + 测试）
- `desktop/AppMeta.cs` 加属性 + `Clean` + 默认值（缺省/非法要有回退）；在 `ApplyMeta()` 或相应 UI 使用；`tests/test_metadata.py` 加断言；`README.md`「程序元数据」加说明；`app-meta.json` 加字段；注意根文件为 compact JSON + 末尾 LF、UTF-8 无 BOM。

**改窗口/布局**（A）
- 先读 `MainWindow.xaml` 的 `WindowChrome`、`CaptionButtons` 与 `FitToWorkArea`（初始尺寸按 `SystemParameters.WorkArea` 收缩，保证小屏 1366×768@125% 下标题栏可见）。
- 标题区顶部为 `CaptionHeight=60` 的拖拽区，右上角 `CaptionButtons` 占约 138 DIP×40 DIP，内容区不要压到那里；最大化/还原、双击标题、边缘缩放、Win11 贴靠都要保留。
- 切到最大化时注意 `WindowChrome` 边框内缩（内容按最大化后的客户区排布）；验证方法见 §7。

**改启动/依赖**（D）
- 只改 `Start.cmd`（ASCII/CRLF；`%~dp0` 定位；不要依赖当前目录）。保留 `python` 优先、`py -3` 回退、`.venv` 版本校验与重建、`.tools\sdk\dotnet.exe` 优先、Runtime 校验、错误时 `pause` 并 `exit /b 1`。
- 必须用**干净副本**验证：把仓库复制到临时目录但排除 `.venv`、`.tools`、`desktop\bin`、`desktop\obj`、`__pycache__`，在该副本里跑 `cmd /c Start.cmd`（网络可用时装依赖；本机 pip 缓存通常足够）；再测 `.venv` 损坏/缺失、`py -3` 分支（如可模拟）等。
- 注意：在捕获 stdout 的后台 job 里直接跑 `Start.cmd` 会因 app 继承管道句柄而让 job 一直不结束；要么 `Start-Process cmd -ArgumentList '/c','Start.cmd'`，要么重定向输出后另起 app 进程；测试后关闭 app 并清理临时目录。

**改 `Backend.cs` / 断连恢复**（B）
- `HttpClient.BaseAddress` 在首次请求后不可修改；后端重启会换端口，所以必须继续用 `origin` 字段 + `new Uri(origin, path)`，不要把 BaseAddress 改回去。
- 启动失败/超时须 `StopChild(1500)` 清理半启动子进程；`Exited` 事件要只在非主动释放时触发；`Dispose` 先 `disposed=true` 再关子进程。
- 状态/模型/任务字段变动同步 `Status`/`ModelInfo`/`JobInfo` record、`MainWindow.xaml.cs` 与 `backend/api.py` 的 JSON 字段名。

**错误/状态展示**（A）
- 轮询状态：`sending → 提交中`、`queued → 排队中`、`running → 生成中`、`completed → 已完成`、`failed → 失败`、`cancelled → 已取消`（`Entry.Label`）；轮询每 ~750 ms，失败重试 3 次，最终失败前尽力 `DELETE /jobs/{id}`；`sending` 期间不可取消。
- 不要修改后端固定错误文案来"美化"错误（如需变化，改 `backend/agent.py`/`api.py` 并同步测试与 UI 预期）。

## 7. 验证手册

**自动化测试**
```powershell
Set-Location 'C:\Users\akanexxxx\Documents\Project\FinEdu-App-main'
.\.venv\Scripts\python.exe -m unittest discover -s tests -v
# 也可只跑某一组：.\.venv\Scripts\python.exe -m unittest tests.test_service -v
```
测试全部走 ASGI/mock transport 与临时 `%LOCALAPPDATA%` 替身；不要为测试写入真实密钥文件。`tests/test_metadata.py` 从仓库根读 `app-meta.json`，临时改动后务必还原。

**UI 冒烟（UIA + 截图）**（F 包/任何 UI 改动）
- 用 .NET `UIAutomationClient`：`AutomationElement.FromHandle((Get-Process FinEduApp).MainWindowHandle)`；窗口标题取 `Root.Current.Name`。
- 关键点：`BrandName` 文本 = JSON `name`；`VersionPillText` = 大写 codename（隐藏时 UIA 仍可能返回元素但 `BoundingRectangle` 为 `Infinity`/`-Infinity`，判定"可见"必须要求正面积；隐藏时不要只按 Name 判断）；`KeyState` 显示配置态；`Settings`/`Run`/`Stop`/`Copy` 的 `IsEnabled`；`History` 条目数；切换模式后 `Question` 文案变化。
- 截图：`PrintWindow(hwnd, hdc, 2)` 到 1160×790 位图（窗口本体）；不要用全屏截图做预览（桌面有其他窗口/覆盖层）。UIA 的 `BoundingRectangle` 是屏幕坐标，像素采样要减去窗口 origin（`GetWindowRect`）。
- 模式切换动画：选中按钮下方应有 36×3 的 Teal（`#006C63`）圆角标记，切换后约 200ms 滑到目标按钮下方居中（位置 = 目标按钮中心 − 18），快速连点后停在最后选中项；最大化/还原后仍对齐（`ModesResized` 重新定位）；关闭系统动画效果时直接切换、不播放动画。
- 模型与思考浮层：`ModelPill` 的 UIA Name 为 `模型与思考设置：<当前摘要>`；点/Invoke 胶囊后主菜单含 `ModelRow`/`EffortRow`/`ResetDefault`。`ModelRow`→模型子视图（`ModelsBack`/`RefreshModels`/`ModelOption_<id>`/`ModelsNotice`），选中模型后浮层关闭并应用默认档；`EffortRow`→思考子视图（`EffortBack`/`EffortName`/`EffortHint` + `EffortSlider` 滑块，无 `EffortOption_*` 行），选档/拖动松手/键盘提交后**浮层保持打开**；`ResetDefault` 回到首个模型 + 默认档并关闭；刷新后停留在模型子视图。鼠标点击浮层行/按钮必须用真实鼠标或 UIA `InvokePattern`（Invoke 不触发主窗 `PreviewMouseDown`），两者都应保持浮层打开或按预期切换。Esc：主视图关闭、子视图返回主菜单；点外部、移动/缩放窗口自动关闭。无密钥时 `ModelRow` 可用但子视图仅提示 `配置密钥后加载模型`；模型加载失败时 `ModelPill` 名称为 `模型与思考设置：模型列表不可用`，浮层出现 `NoticeText` 与 `RetryModels`；`Run` 在未配置密钥/未选模型/空输入时禁用。
- 对话/历史/右键：首轮提交后 `ResultTitle=对话`、`ConversationList` 内出现 2 个气泡（`Body` 文本分别为提问与回答）、`ResultStatus=已完成`、`Copy` 文本为「复制对话」、输入区 `Question=你想继续追问什么？`、`Run=发送追问   ↗`、`Prompt` 已清空；追问成功后气泡 +2、`ConversationScroll` 自动滚到底部；mock 请求的 `messages` 应为 `[system, 历史 user/assistant…, 当前 user]` 且 tutor 各轮（含无历史首轮）系统提示词均带多轮提示。取消（`Stop`）→ 状态 `已取消`、出现「已取消生成。」气泡、用户气泡变淡（`Opacity 0.55`）；mock 不可用/报错 → 状态 `失败`、红色错误气泡；恢复后再追问，失败/取消轮次不得出现在 `messages` 里。新建对话（`+ 新建任务`）→ 新的 `Entry`、结果区清空、`Question=你想弄懂什么？`、`Run=提交任务   ↗`；切换模式或点「新建任务」会取消旧条目选中；右上「填入示例」只在首问显示；切换回已完成的对话显示其气泡并恢复追问框。右键历史行：`重命名…` 打开 Window「重命名会话」（`NameBox` 预填当前标题，最多 80 字符，空名提示「名称不能为空。」，`保存`/`取消`）；`复制内容` 对话格式为 `你：…\n\nAI：…`（跳过失败/取消轮次）、单次任务为 `问题：…\n\n回答：…`；`删除…` 弹「确认删除」MessageBox（按钮是原生对话框，不在主窗 UIA 树，用坐标或回车确认）；`清空全部历史…` 弹「确认清空」，确认后 `NoHistory` 可见、`Counter` 空、活动任务被取消；右键空白区不弹菜单。注意：WPF ListBox 右键点击行会原生改变选中，这是预期行为。
- 思考滑块：进入思考视图后 `EffortName` 文本为当前档位（`关闭/低/中/高/最高`），`trackX = EffortName.X`、`trackCenterY = EffortName.Y - 43`（宽 302 = Surface 316 − 2×6 边距 − 2）。真实鼠标点轨道 `x = trackX + i/(count-1)*trackWidth` 应选中第 i 档，label 与胶囊（`PillEffort`）同步、浮层保持打开；拖动时 label 与选中刻度实时跟随最近档位、胶囊在松手后才更新；键盘 `←/→` 切一档、`Home/End` 到两端并直接提交；拖动中按 Esc/点外部/失活会回滚、不提交。无档位模型（如 `mock-chat`）`EffortRow` 禁用、`PillEffort` 隐藏、`EffortName` 显示 `无档位`；模型切换后回到新模型默认档；滑块固定使用 Gemini 浅色配色与白色圆钮（无 runner 家族/角色精灵），`deepseek-chat` 无档位时只显示静态胶囊。
- 关闭：优先 UIA `WindowPattern.Close()` 或 `CloseMainWindow()`；确认 `FinEduApp` 与 `python` 进程均退出。
- 后端起停：应用运行期应有 2 个 `python.exe`（`-m backend` 的 launcher + uvicorn 子进程）；关闭窗口后应为 0。直接单独调试后端时，`python -m backend` 需要按 §3 的握手读取首行并保持 stdin 打开；更简单是复用 `tests/test_service.py` 里的 `create_app(..., transport=...)` 模式。

**元数据/品牌回归**（E/F）
- 临时改 root `app-meta.json`（alpha/beta、改 version、改 name）→ 重启 → 核对标题、品牌、胶囊文案/颜色（alpha 背景 `#453523`、beta 背景 `#1E4543`、其他合法代号中性 `#244247`、空/非法隐藏）；再测 malformed JSON（`{bad`）、root 缺失（回退 bin 副本）、双缺失（默认值：`FinEdu`、无胶囊、标题 `FinEdu · AI 教育工作台`）。
- 收尾必须还原 root 与 bin 副本为当前规范值（§9），再跑 `unittest`。

**构建与发布检查清单**
- [ ] `dotnet build desktop\FinEduApp.csproj -c Release`：0 警告 0 错误
- [ ] `unittest discover -s tests`：全部通过
- [ ] 启动冒烟：标题/品牌/胶囊/密钥态正常；提交空输入不可点；关闭后无残留进程
- [ ] 对话冒烟：首轮→追问→气泡与历史请求正确；取消/失败轮次不入历史且气泡变淡/报错；`Stop` 可用；右键重命名/复制/删除/清空全部；切换模式取消旧选中；`NoHistory`/`Counter` 同步
- [ ] 后端断连恢复：任务运行中杀掉 `python.exe` → 界面提示断开、任务失败；点「设置」→ 密钥设置后重启并重试可用
- [ ] 改动涉及 UI：`FinEdu-preview.png` 已重截且无其他窗口/覆盖层
- [ ] 改动涉及对话/菜单：`FinEdu-chat.png`（多轮对话）与 `FinEdu-menu.png`（右键菜单）已重截；`FinEdu-preview.png` 为无密钥初始态
- [ ] 改动涉及滑块：`FinEdu-effort.png` 已重截（1160×790、无遮挡）；`THIRD_PARTY_NOTICES.md` 已同步
- [ ] `CHANGELOG.md` 已更新；`README.md` 与实际行为一致；`HANDOVER.md` 如有流程变化已更新
- [ ] `git status` 干净；无构建产物/临时文件/真实密钥被提交

## 8. 自动化接口速查（UIA）

| `AutomationId` / 标题 | 含义 | 备注 |
|---|---|---|
| 窗口 `Root.Current.Name` | `FinEdu v<version> · <description>`（无 version 时 `FinEdu · <description>`） | 来自 `ApplyMeta()` |
| `BrandName` | 侧栏品牌文本 | 默认 `FinEdu`；侧栏收起时隐藏 |
| `NewTaskButton` | 新建任务按钮 | 展开时 `＋   新建任务`，收起时仅 `＋`；无障碍名称 `新建任务` |
| `VersionPillText` | 胶囊文本（`ALPHA`/`BETA`/其他大写） | 隐藏时 offscreen，需过滤 |
| `KeyState` | `尚未配置密钥` / `已配置 · 仅本次使用` / `已配置 · 当前用户加密保存` / 断开/读取失败提示 | 文本随后端/密钥状态变化 |
| `Settings` / `Run` / `Stop` / `Copy` | 设置（打开设置窗口）/ 提交 / 取消 / 复制按钮 | `Run` 需配置密钥、选好模型且输入非空 |
| `SidebarToggle` | 侧栏与内容区颜色分界处的浅灰竖向把手，位于窗口自上而下约 1/3 高度 | 无障碍名称随状态为 `收起侧栏`/`展开侧栏`；收起后侧栏宽 76（展开 258），隐藏品牌文字、会话记录区与 DeepSeek API 状态区，仅保留 Logo 图标、`NewTaskButton`（44×44，仅 `＋`）与 `Settings`（44×44，齿轮图标） |
| `ModelPill` / `PillModel` / `PillEffort` | 输入区右下的模型与思考胶囊；`ModelPill` 为无障碍名称（`模型与思考设置：…`）与悬停提示，`PillModel`/`PillEffort` 为显示文本 | 无密钥时显示 `选择模型`；加载失败时显示 `模型列表不可用`；模型无档位时 `PillEffort` 隐藏；`PillModel.MaxWidth=190` |
| `ModelRow` / `ModelValue` / `EffortRow` / `EffortValue` | 浮层主菜单两行入口；`ModelRow` 打开模型子视图，`EffortRow` 打开思考子视图（无档位时禁用） | 主视图 Esc 关闭浮层，子视图 Esc 返回主菜单；选模型后浮层关闭，滑块提交后保持打开 |
| `ModelsBack` / `RefreshModels` / `ModelOption_<id>` / `ModelsNotice` | 模型子视图：返回、刷新目录、`模型：<Name>` 行（Help 区分 `已选中`/`选择模型`）、提示或错误文案 | 刷新后停留在模型子视图；选中后浮层关闭；`RefreshModels` 在加载中/未配置时禁用 |
| `EffortBack` / `EffortName` / `EffortHint` | 思考子视图：返回、当前档位文本（`关闭/低/中/高/最高`，拖动中实时变化）、说明文本 | 滑块无 `AutomationId` 行；`EffortName` 是唯一可读档位文本；无档位模型显示 `无档位` 且 `EffortRow` 禁用 |
| `EffortSlider`（自绘 Grid，非 UIA 元素） | 思考滑块本体：Gemini 渐变轨道 + 辐射波/粒子/光晕/拖尾 + 白色圆钮 + 刻度 + 档位名 | 无 AutomationPeer，不出现在 UIA 树；交互用真实鼠标坐标（`EffortName` 几何推导轨道）或键盘，`InvokePattern` 不可用；提交入口为鼠标松开或键盘，`EffortChosen` 只触发一次；拖动中关闭/失活回滚不提交 |
| 滑块视觉 | 固定 Gemini 浅色配色与白色圆形旋钮（全部自绘，无外部图片素材）：主色 `#4b5db8`，填充 `0:#fff 15:#fff1d6 35:#c8f5d6 55:#bce2fe 78:#d8c6fc 100:#fdbcd5`，峰值 `0:#fff 15:#fde09b 35:#86e3b6 55:#84c2fa 78:#b59df7 100:#f594b5`；白圆 28×28、左右边距 14、普通/最高/拖动/焦点阴影见 `DrawKnob` | 改配色/尺寸同步 `EffortSlider.cs` 顶部常量、`FinEdu-effort.png`、README 与 `THIRD_PARTY_NOTICES.md`；MIT 来源为代码与样式移植，不含角色精灵 |
| `ResetDefault` / `RetryModels` / `NoticeText` | 恢复默认（默认模型 + 默认档位并关闭）、重试读取模型目录、错误/提示文本 | 无密钥或加载中时禁用；加载失败时 `RetryModels` 可见可用 |
| 浮层关闭行为 | 点胶囊切换；点浮层外、移动/缩放窗口、应用失去前台、主视图 Esc 关闭；Popup 位于胶囊上方右对齐并随窗口宽度调整 | 思考视图 `Surface.Width=316`、其它视图 `360`；真实鼠标点在浮层行/滑块上会被主窗 `PreviewMouseDown` 隧道，代码用 `IsWithinMenu` 放行；owned 窗口不出现在顶层窗口枚举，需从主窗口 UIA 后代查 |
| `Prompt` / `Answer` / `History` / `Modes` 子项 | 输入 / 单次任务结果（`MarkdownView`）/ 会话记录列表 / 四个模式 RadioButton | `Answer` 现为 `MarkdownView`（`AutomationProperties.Name` 同步为原始 Markdown/错误文本）；RadioButton 用 `SelectionItemPattern`，`InvokePattern` 不支持；`History` 条目文本为 `Title`（首问/重命名标题），行模板还含模式/时间 `Caption` 与状态 `Label`；**不要**假设条目 UIA Name 是整段内容 |
| `NoHistory` / `Counter` / `ResultTitle` / `ResultStatus` / `Empty` / `EmptyText` | 空历史提示 / 「N 个进行中」/ 结果区标题（`对话` 或 `生成结果`）/ 状态文本 / 空态栈 / 空态文案 | `Counter` 无进行中任务时为空串；`NoHistory` 仅无记录时可见；空态文案随模式与选中变化（`输入问题，开始一段对话`、`输入问题，或从示例开始`、`追问将显示在这里` 等） |
| `ConversationScroll` / `ConversationList` / 气泡 `Body` | 对话滚动容器 / 气泡条目 / 每个气泡 `MarkdownView` | `Body` 现为 `MarkdownView`（`Compact=True`，`AutomationProperties.Name` 同步为原始文本；用户气泡设 `InvertSurface=True` 渲染反色白字公式，pending/error 设 `PlainMode=True`）；块级气泡内滚轮事件自动转发至 `ConversationScroll` |
| 历史右键菜单（`Menu`/`MenuItem`） | 项：`重命名…`、`复制内容`、`删除…`、`清空全部历史…` | 原生 WPF ContextMenu，出现在主窗口 UIA 后代里（`MenuItem` 类型）；用真实右键或 `InvokePattern` 打开；右键行会原生改变 `History` 选中（预期）；右键空白区不弹；删除/清空确认是原生 MessageBox（`Window` 名称 `确认删除`/`确认清空`，按钮 `是(Y)`/`否(N)` 不在主窗树，需坐标或回车） |
| 重命名窗口 | Window 标题 `重命名会话`；`Edit` `NameBox`（`AutomationProperties.Name=会话名称`）；`保存`/`取消`；`Error` 文本（空名时「名称不能为空。」） | `RenameWindow` 为独立 Window（`ShowInTaskbar=False`、`WindowStartupLocation=CenterOwner`）；预填当前标题，`NameBox` 最多 80 字符；保存后 `History` 条目文本与 `Entry.Title` 同步 |
| 设置窗口 | `Window` 标题 `设置`；左侧 `Nav` 列表项 `密钥设置`/`关于 FinEdu`；右侧 `PageTitle` 与 `Page`（仅密钥设置页有内容）；密钥页按钮 `应用密钥`、`移除密钥`；复选框 `在当前 Windows 账户下加密记住密钥`；密码框 `DeepSeek Secret Key` | 用 UIA `ValuePattern` 填入**假 key**即可做自动化；不要用真实 key；`ShowInTaskbar=False`、`CenterOwner` |

## 9. 当前快照与已知限制

**快照（2026-12-16）**
- 远端：`origin` = `https://github.com/sakihanaraku/FinEdu-App`，默认分支 `main`（推拉凭据不要写进仓库或文档）；本地 `main` 跟踪 `origin/main`。
- 历史：`git log --oneline -10` 查看。本次交接相关提交（新→旧）：`feat: add conversation mode and session context menu for tutor (v0.3.0)`（知识答疑改多轮对话 + 会话右键管理 + 历史预算 + 版本/测试/文档/预览）、`refactor: replace runner sprites with Gemini track and white knob`（移除角色精灵/家族主题，固定 Gemini 渐变 + 白色圆钮 + 文档/预览）、`feat: add Codex-style reasoning-effort slider ported from dsh-reasoning-effort`（思考滑块 + 第三方声明 + 文档/预览；其 runner 主题/精灵已被上一条移除）、`feat: load models via DeepSeek API and add pill-style model/effort menu`（模型目录/思考档位契约 + 胶囊浮层选择 UI + 预览图/文档）、`feat: animate mode switch and fix caption button accessibility binding`（模式切换动画 + 标题栏无障碍绑定修复 + 提示文案 + slnx + 预览图）、`docs: add multi-AI handover guide and collaboration boundaries`、`refactor: remove model-name badge from the header`、`feat: rebrand to FinEdu with app-meta.json metadata and version codename pill (v0.2.0)`、`fix: harden startup, backend recovery, and UI edge cases for v0.1.1`；更早为远端原始历史 4 个提交（`Build FinEduApp...`、`Use custom title bars...`、`Add project changelog`、`Initial commit`；前三个的 hash 已随身份重写变化，以 `git log` 为准）。本地旧基线（`ceda13f`）在变基时丢弃，内容差异仅 `.gitattributes`，已单独补回。
- 提交身份：除 `Initial commit`（`7de89e1`，保留 GitHub 网页签名/committer）外，其他提交的作者与提交者均已统一为 `✿あかね✿ ~ <karaku77@outlook.jp>`；本地 `git config user.name/email` 同此身份。重写历史后已 force-push 到 `origin/main`；本地备份分支 `backup/pre-initial-identity` 指向重写前的旧 main（不推送）。
- `app-meta.json` 规范值（90 字节，UTF-8 无 BOM，compact + 末尾 LF；版本 0.3.0 的 SHA-256 为 `502F9A7218E69541E3617BED19C93D44E0B72931726E798BC004A83A7FDC82BD`，版本号变更后 hash 会变，以文件内容为准）：
  ```json
  {"name":"FinEdu","version":"0.3.0","codename":"alpha","description":"AI 教育工作台"}
  ```
  构建产物 `desktop\bin\Release\net8.0-windows\app-meta.json` 与根副本保持一致（`dotnet build` 自动从根拷贝；改 bin 副本无效）。
- 测试：`Ran 28 tests`，其中 metadata 5、framing 5、service 18。
- 模型/思考选择：模型目录来自 `GET /models`（换密钥或后端重连后需重新加载）；当前模型与思考档位只保存在 `MainWindow.xaml.cs` 的 `selectedModel`/`selectedEffort`，不持久化；显式「关闭」（`none`）与无档位模型都原样保留在胶囊上。
- 思考滑块：`desktop/EffortSlider.cs`（自绘 Grid，`PreferredWidth=280`/`PreferredHeight=82`，轨道 302×26、圆角 13，白色圆钮 28×28，固定 Gemini 浅色渐变）；`EffortSlider.SetState(options, currentEffort, enabled)`，`EffortChosen` 只在提交时触发；`ModelMenu.EffortView` 的 `EffortSurfaceWidth=316`；无角色精灵/图片素材（MIT 代码移植见 `THIRD_PARTY_NOTICES.md`）；`FinEdu-effort.png` 为 README 滑块预览（1160×790，mock 模型名 `DeepSeek Reasoner`/`DeepSeek Chat`，仅用于截图）。
- 对话与右键管理：`知识答疑`（`mode.Code == "tutor"`）为多轮对话（`Entry.Messages` 气泡列表，`ChatMessage` 支持 `Role`/`State`/`Failed` 通知），其余三种模式仍为单次结果 `Answer`；`Entry.CustomTitle` 支持重命名（内存态）；`MainWindow.xaml` 的 `History` ListBox 带原生 `ContextMenu`（重命名…/复制内容/删除…/清空全部历史…），`RenameWindow` 为独立对话框；删除/清空会取消进行中任务；`FinEdu-chat.png`（多轮对话）与 `FinEdu-menu.png`（右键菜单）为对应预览，`FinEdu-preview.png` 为无密钥初始态（1160×790）。

**已知限制/未验证项（不要假设已覆盖）**
1. **真实 DeepSeek 联机验收独立进行**：离线测试以 mock 验证模型发现、思考档位、输出上限和错误处理。真实验收可在应用中配置密钥，刷新目录，选模型和思考等级后，用不含个人信息的示例提交一次。不要把密钥交给验收工具或写入脚本。
2. 无会话持久化：关闭应用后会话与任务历史全部清空（仅加密 Key 与本地元数据/模型目录缓存可持久）；无文件解析、无工具调用。多轮上下文只在「知识答疑」当前会话内有效。
3. 单实例未强制：同时打开多个实例会争用同一 `key.dpapi` 与本地服务/密钥轮换；文档建议只开一个。
4. 元数据 codename：运行时其他合法 1–12 位字母/数字/连字符显示中性胶囊；但 `tests/test_metadata.py` 要求 `codename ∈ {alpha, beta}`（若要把其他代号作为正式发布阶段，需同时更新测试与 README）。
5. 元数据 version：运行时只做 trim/非空/≤32 字符；semver 由测试约束；程序集/manifest 版本需与 `app-meta.json` 手动保持一致。
6. 元数据缺失/损坏行为：root 与 bin 都缺失或 root 内容损坏 → 整包默认（不读取 bin 副本）；只有 root 文件**不存在**时才回退 bin 副本。
7. `Start.cmd` 在 exe 缺失时完整构建，已存在时每次启动做静默增量构建（失败或 exe 被运行中的实例锁住时回退现有 exe）；若旧实例仍在运行，新构建无法覆盖 exe，需先关闭旧的 FinEdu 再启动。
8. `FinEduApp.exe` 走 `Start-Process` 时窗口由 exe 自己启动；若走 `Start.cmd` 且 stdout 被父进程捕获，app 会继承句柄导致启动器不退出（测试注意，不是产品 bug）。
9. UI 自动化在无前台焦点时可能受桌面其他窗口影响；截图/点击前建议 `SetForegroundWindow`，用 PrintWindow 取窗口本体；不要依赖全屏截图。
10. PowerShell 的 `Set-Location` 不改变 .NET 进程 CWD：`[System.IO.File]::ReadAllText('相对路径')` 可能读到别处，脚本里一律用绝对路径；`git -C <repo>` 同理。
11. 关闭/重启后端会取消该实例所有运行中任务（`change_key`/`cancel_all` 设计如此）；UI 会轮询到 `cancelled`。这是预期行为，不要当作 bug 修掉。
12. 模型与思考选择不持久化：每次启动、换密钥或恢复连接后重新读取模型目录，模型/档位回到默认；`/models` 获取失败时无法提交任务（`Run` 禁用），需重试或检查密钥/网络。
13. UIA 自动化注意：Popup/SettingsWindow 是 owned 窗口，不出现在顶层窗口枚举里，需从主窗口 UIA 后代查找；`InvokePattern` 点浮层不会触发主窗 `PreviewMouseDown`，真实鼠标则会，两种输入都要按 §7 验证。
14. 滑块未实现参考项目的设置面板：固定 Gemini 浅色配色与白色圆钮，无家族切换、角色精灵、速度线、尺寸调节、winter/夜间变体与设置持久化。参考项目按 `dsh-reasoning-effort` 的 MIT 许可移植代码与样式（Gemini 配色、白色圆钮、波纹/粒子/拖尾与交互），修改说明见 `THIRD_PARTY_NOTICES.md`；未再分发原项目角色精灵/图片素材，未移植参考项目的其他 DSH 集成功能。
15. 滑块无 AutomationPeer：`EffortSlider` 本体不出现在 UIA 树，`EffortName` 是唯一可读档位文本；自动化需用真实鼠标坐标/键盘或直接调用 `SetState`/`EffortChosen`；读屏器无法通过 RangeValue 模式操作滑块（后续可补自定义 Peer）。
16. 滑块动画由 WPF `CompositionTarget.Rendering` 驱动，遵循启动时读取的 `SystemParameters.ClientAreaAnimation`（系统关闭动画效果时不做尾迹/呼吸/吸附动画，不监听运行中的设置变化）；高 DPI 下按 DIP 绘制并在 DPI 变化时重建缓存位图；失焦/隐藏时停止渲染。
17. 滑块无外部图片/精灵素材（全部 WPF 自绘）；参考项目的角色精灵与 9 家族主题已移除，`THIRD_PARTY_NOTICES.md` 仅保留 MIT 代码移植声明；若未来引入外部素材或恢复家族主题，须同步声明、`FinEdu-effort.png` 与 README。
18. 滑块提交路径已用 mock 验证：最高档记录 `reasoning_effort=max`、`thinking={"type":"enabled"}`、`max_tokens=393216`，关闭档记录 `thinking={"type":"disabled"}` 且无 `reasoning_effort`；真实 DeepSeek 各模型档位与 `reasoning_effort` 兼容性仍待真实密钥验收（同限制 1）。
19. 多轮历史范围：仅「知识答疑」发送 `history`；只把成功轮次（`State=="normal"` 且 `Failed==false` 的 user/assistant）带入下一轮；失败/取消/错误气泡仍显示在对话里（用户气泡变淡或错误气泡红底）但不入历史、不参与复制。客户端裁剪为最多 24 条、单条 8000 字符（超长截断并回退代理对后加 `…（已截断）`）、合计 20000 字符；后端再校验 `max_length=24`、单条 `max_length=8000`、合计 28000 字符、POST 体 200000 字节（超限 422 `对话上下文过长，请新建对话。`）。
20. 会话管理为内存态：重命名（`RenameWindow`，最多 80 字符、空名拒绝）、删除、清空全部历史都不写磁盘、不跨重启保留；`History` 列表上限 100 条（超出时移除最旧的非进行中条目）；删除/清空进行中条目会调用后端 cancel；清空全部后 `NoHistory` 显示、`ResultTitle` 按当前模式显示「对话」或「生成结果」、`EmptyText` 回到空态文案。右键菜单是原生 WPF `ContextMenu`（默认 Windows 样式），右键历史行会按系统行为改变选中项；右键空白区不弹出；确认框是原生 MessageBox（删除/清空文案见 §8）。
21. 对话内可随时切换模型/思考档位：新请求按当前选择发送；历史只保存消息文本，不记录每轮使用的模型/档位；后端不校验历史与当前模型是否一致。同一对话进行中时 `Run` 禁用（禁止并发追问），但可点「新建任务」开新对话；对话的模式固定为 `tutor`。
22. 单次任务（备课设计/练习生成/作业点评）与旧行为一致：单个 `Answer`、`Copy` 复制格式 `问题：…\n\n回答：…`；失败/取消文案不变；切到单次任务模式时若选中的是旧模式条目会被取消选中（`ModeChanged` 逻辑），输入副文本/占位文案随之切换。
23. 版本同步：`app-meta.json`（当前 0.3.0）与 `desktop/FinEduApp.csproj` 的 `Version`、`desktop/app.manifest` 的 `assemblyIdentity version` 需手动一致；`tests/test_metadata.py` 只约束 semver 格式，不校验三者相等。发布新版本时同步改这三处并重截包含版本号的预览图。
24. Markdown 与 LaTeX 渲染边界：离线本地渲染（`Markdig 1.6.0` + `WpfMath 2.1.0`），单条公式上限 4000 字符、矢量缓存上限 256 条；不自动加载远端图片（仅显示占位文本），链接仅允许 `http://`/`https://`；不支持的生僻 LaTeX 宏或语法错误会优雅降级为等宽源码显示，不崩溃；「复制结果」「复制对话」始终复制原始 Markdown 与 LaTeX 源码。

## 10. 给接手 AI 的开场模板（可直接粘贴）

```
你在 FinEdu 项目里工作，仓库：C:\Users\akanexxxx\Documents\Project\FinEdu-App-main
先读：HANDOVER.md → README.md → CHANGELOG.md 顶部；再读你要改的文件和相关测试。
本次任务：<一句话需求>
你的写域（只允许改这些）：<文件/目录列表>
不要动：<backend/desktop 其他文件、共享文件、app-meta.json、.venv、desktop/bin 等，按 §5 指定>
约束：遵守 HANDOVER.md §4 红线；不要用真实 API Key；不要提交构建产物；不要改共享文件（若必须改，先在回复里说明并等确认）。
验收：dotnet build 0 警告；unittest 全部通过；按 §7 做对应冒烟；CHANGELOG 追加条目（若允许改）；结束时按 §5 交接报告模板汇报（文件、行为、验证命令与结果、风险/遗留）。
```

## 11. 维护本文

- 每次改接口/启动方式/元数据契约/写域划分/共享文件规则时，同步更新对应章节，并在 `CHANGELOG.md` 记录。
- 本文以仓库根 `FinEdu-App-main/HANDOVER.md` 为唯一权威；项目上级目录的 `HANDOVER.md` 只是入口指针。
