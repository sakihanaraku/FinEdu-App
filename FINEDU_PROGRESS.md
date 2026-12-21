# FinEdu 增量开发临时进度（供只读复核）

> 分支：`feat/finedu-six-phases`（基于开始时的当前版本，未提交、未推送、未发布）
> 工作目录：`F:/project/dsh/FinEduApp`
> 说明：这是过程记录；最终交付与验收边界以 `docs/studio-api.md`、`docs/finedu-studio-guide.md` 为准。
> 最近更新：2026-12-20 16:07（六阶段与第二轮已实现并完成最终实测；第①–⑥节及后端第二轮中“剩余缺口/待…”均为阶段当时的过程快照，**最终结论统一以文末「最终收尾状态」为准**）。

## ① 独立加密会话库 + 学生三动作 + 流式安全

已改文件：
- 新增 `backend/studio_core.py`：Windows DPAPI 加密封装（复用 `backend/vault.py` 的 DPAPI，不新增密钥存储）、协议清洗（`clean_studio_answer` / `strip_studio_meta` / 教师无建议）、`StudioStreamSanitizer` 流式任意切片清洗、校验与错误类型。
- 新增 `backend/studio.py`：`StudioStore`，使用独立的 `<accountRoot>/studio/<role>/sessions.sqlite3`（会话、轮次、消息、建议、识别元数据）与 `notebook.sqlite3`；不修改 `learning.sqlite3` 与账户库表结构。
- 新增 `backend/studio_routes.py`：`/studio` 路由（会话 CRUD、分页轮次、发起/失败/查询轮次、导出、整理本与资产），待 `api.py` 挂载（见剩余缺口）。
- 修改 `backend/agent.py`：`StudioJob`、流式清洗、仅对学生保存建议、完成后落库；教师无建议；`Job.view()` 增加 `meta`、`studio`、`studioError`。
- 新增 `desktop/StudioApi.cs`、`StudioExcerpt.cs`：客户端 API 与安全摘要/清洗辅助。
- 新增 `desktop/StudioWindow.xaml`、`StudioWindow.xaml.cs`、`StudioWindow.Sessions.cs`、`StudioWindow.Conversation.cs`：统一学习空间窗口；左栏按学生三动作 / 教师四入口分组与定位、继续会话、引用、建议、自动分类、按需携带上下文、删除会话保留学习记忆与整理本摘录。
- 修改 `desktop/Backend.cs`：`StudioSend<T>` 等 HTTP 支持，沿用既有会话与认证头。
- 修改 `desktop/MarkdownView.xaml.cs`：连续流式/分段渲染时隐藏协议与思考不外显。

验证结果（已实测）：
- `dotnet build desktop\FinEduApp.csproj -c Debug`：成功 0 错误（有少量旧警告）。
- `python -c "import backend.studio"`：成功；`backend.studio_core` 可导入。
- 导出/清洗相关 C# 检查见阶段⑤。

剩余缺口：
- `backend/api.py` 尚未挂载 `/studio` 路由与离线 allowlist；前后端端到端测试尚未运行（后端代理正在收尾）。
- 流式任意 1/2/3 字符与随机切片测试、真实 `/jobs` 落库、离线读写 `/studio` 的测试尚未见结果。
- 主界面原入口接线刚完成 Debug 构建，需在挂载后进行真实发送/历史持久化联调。

## ② 学生三动作同一会话、定位、引用、建议、自动分类、相关上下文

已改文件：
- `backend/studio.py`：`plan_generation()` 仅使用服务端保存的本轮 context（教练仅 `profile`、练习仅 `memory`，其他动作/教师为空），会话历史按角色/动作受限窗口；不携带全量档案/全量记忆；教师无学生画像/记忆/建议；`delete_session()` 仅删会话库与其附件，不触碰学习记忆/档案/整理本。
- `desktop/StudioWindow.Conversation.cs`：
  - 三动作（`coach` 学习教练、`practice` 练习生成、`review` 作业点评）同一会话内可切换；教师四入口（`discussion` 备课讨论、`design` 备课设计、`exercise` 练习生成、`feedback` 作业点评）。
  - 左栏会话按动作与更新时间列出，可定位到历史轮次/消息；发新消息可刷新并保持当前会话。
  - 引用：用户选中文本后可引用随下一轮发送（一次一个，切会话清空），`quote` 独立保存不混入正文/档案/记忆/整理本。
  - 建议：仅学生助手消息展示；教师永不生成/保存/显示。
  - 自动分类：展示服务端校验后的 `meta`（学生科目/主题，教师科目/学段/主题），缺失或非法回退默认值。
  - 上下文：默认不勾选；用户主动勾选后按需读取 `StudyArchiveAsync`（教练，摘要 ≤900 字）或 `MemoriesAsync`（练习，相关记忆至多 4 条/1000 字），随本轮发送；不由服务端自动注入全量数据。
- `desktop/MainWindow.xaml.cs`：主界面原入口接线（在线纯文本主发送移交 Studio 持久化；离线保留经典本地问答；侧栏 Studio/整理本离线只读；模式入口本地模式不再被 Studio 接管）。
- 新增 `desktop/StudyBrief.cs`：画像/方法论/学习摘要简化展示，详情可展开，不改变服务端存储格式。

验证结果：
- `dotnet run --project tests\StudyBriefChecks\StudyBriefChecks.csproj -c Release --no-restore`：通过（阶段⑤/②共用）。
- Debug 构建成功。

剩余缺口：
- 端到端真实 `/jobs` + `studio` 保存、建议/自动分类/追问历史注入/删除保留学习记忆与摘录尚待后端挂载后实测。
- 主界面原入口真实发送与离线只读需 UIA/API 联调确认。

## ③ 完整学生整理本

已改文件：
- 新增 `desktop/NotebookWindow.xaml(.cs)`：学生整理本主界面（列表、搜索、科目/掌握度/标签/排序筛选、来源有效性提示与回跳、新建/编辑/删除/掌握度切换、复习入口）。
- 新增 `desktop/EntryEditorWindow.xaml(.cs)`：有序多块富文本编辑器（标题/正文/要点/引用/公式/提示等块、上移下移增删）、独立加密图片插入/删除/预览、标签、科目/主题、备注、掌握度、来源快照只读。
- 新增 `desktop/NotebookTagsWindow.xaml(.cs)`：标签新建/重命名/删除，删除标签保留条目。
- 新增 `tests/StudyBriefChecks/`（含画像/整理本摘要纯逻辑/专项检查）。
- 后端 `studio.py` / `studio_routes.py`：整理本表、图片资产独立 DPAPI 文件、来源回跳校验、复习掌握度与标签筛选；教师访问 `/studio/notebook*` 一律 403。
- 修改 `desktop/StudyArchiveView.xaml(.cs)`：教师不显示学生整理本入口；学生侧栏入口接入。

验证结果：
- WPF Debug 构建通过（XAML 资源与事件绑定编译通过）。
- `StudyBriefChecks` 通过（含整理本摘要/来源/图片引用相关纯逻辑；最终数量见阶段⑥回归日志）。

剩余缺口：
- 需在后端完成后实测整理本全链路（多块富文本、图片独立加密文件、来源回跳、掌握度、标签、教师 403、跨账户隔离）。
- 需 UIA 冒烟确认窗口可打开与基本交互。

## ④ 教师独立课题四入口

已改文件：
- `backend/studio.py`：教师动作集 `discussion/design/exercise/feedback`，独立系统提示与独立会话空间，历史仅教师本人本会话，绝不注入学生画像/记忆/整理本；`suggestion` 强制为空。
- `desktop/StudioWindow.Conversation.cs`：教师四入口分组、教师追问标记、无建议面板；教师页面不显示学生三动作。
- `desktop/StudioWindow.xaml(.cs)`：按账户角色切换入口与文案；教师不出现整理本按钮。
- `desktop/MainWindow.xaml.cs`：教师原模式按钮（备课讨论/备课设计/练习生成/作业点评）映射到教师 Studio 入口。

验证结果：
- Debug 构建通过；角色路由与动作映射已在 `StudioApi.ModeForAction` 中实现。

剩余缺口：
- 教师四入口端到端生成、定向追问、无建议、无学生逻辑的集成测试待 `/studio` 挂载后实测。

## ⑤ 本地 Word/Markdown 导出、画像和方法论简化

已改文件：
- 新增 `desktop/StudioExport.cs`（零新增依赖，BCL 生成标准 OOXML `.docx` + Markdown；仅可见正文/引用，过滤隐藏协议/思考；可开关生成结果；隐私提醒；安全文件名；不调用模型）。
- 新增 `desktop/StudioWindow.Export.cs`：从服务端已保存的导出数据生成导出文档、保存对话框（Word 主格式 + Markdown）、`IncludeResults` 开关、隐私提示。
- `desktop/StudyBrief.cs`：画像与方法论摘要简化（关键项抽取/截断、来源/更新时间展示边界）。
- `docs/studio-api.md`：新增 Studio API、独立库、权限、导出契约。

验证结果（已实测）：
- `dotnet run --project tests\StudioChecks\StudioChecks.csproj -c Release --no-restore`：**PASS，共 1066 项检查全部通过**；涵盖 Markdown、Word OOXML、OpenXML SDK 结构校验、结果开关、隐藏协议过滤、教师/转义、长文本/空文档、文件名、保存边界、公式变体。
- `StudyBriefChecks` 通过。

剩余缺口：
- 导出全链路（服务端 `/studio/sessions/{sid}/export` → 客户端 Word/Markdown 保存）待后端挂载后联调。
- 导出 UI 对话框与隐私提示需 UIA 冒烟（或静态/单元自测）。

## ⑥ 测试、集成回归、Release 构建、说明文档

已改/新增：
- `tests/StudioChecks/`（导出模块 1066 项）、`tests/StudyBriefChecks/`（画像/摘要/整理本简要逻辑）。
- `docs/studio-api.md`。
- `docs/finedu-studio-guide.md`（交付前写入使用/验收/测试说明）。
- `FINEDU_PROGRESS.md`（本文件）。
- 基线记录：进入开发前保存 `.tmp-baseline-tests.log`（仅作对照，不提交；当前工作区未提交任何内容）。

验证结果（截至本次更新）：
- 阶段相关 C# 构建/导出/StudyBrief 已通过（见上）。
- 全量 Python 基线测试、Studio 后端集成测试、离线回归与 Release 构建待后端挂载后执行；不会把未运行项目写成通过。

剩余缺口：
- `backend/api.py` 挂载 `/studio` 与离线 allowlist；
- 后端单元/集成测试（角色+profile 隔离、DPAPI 静态密文、>100 条分页不丢、手动长期删除仅删目标、整理本、教师 403、离线读写、流式任意切片、无建议教师、上下文最小化、删除会话保留独立学习记忆/整理本）；
- 主界面原入口 + Studio/整理本窗口 UIA 冒烟；
- 最终完整回归、Release 构建、说明文档与进度收尾。

## 约束自检

- 仅操作 `F:/project/dsh/FinEduApp`；需求只读 `F:/project/dsh/FinEduApp-notes/FinEdu设计需求-AI阅读版.md`。
- 未修改 `learning.sqlite3` 表结构；未调用真实付费模型；未读取密钥或真实用户数据；未推送、未提交、未发布；未改系统设置；保留现有改动、动画与未跟踪目录（`benchmark/`、`.runtime/`）。
- 未覆盖他人文件：新模块为主；已有文件为最小侵入修改（`Backend.cs`、`MainWindow.*`、`MarkdownView.xaml.cs`、`StudyArchiveView.*`、`agent.py`、`api.py`）。

## 后端 Studio 第二轮状态（负责人：backend-studio，2026-12-20）

已改/新增（仅限 backend 与 Studio 测试、文档）：
- 新增 `backend/studio.py`、`backend/studio_core.py`、`backend/studio_routes.py`（独立 DPAPI 加密库 `studio/<role>/sessions.sqlite3`、`notebook.sqlite3`、`assets/*.dpapi`；流式安全清洗器 `StudioStreamSanitizer`；会话/轮次/建议/识别/导出/整理本/资产；`/studio` 全部路由）。
- 修改 `backend/agent.py`：`generate` 增加 `system_override`/`append_suggestion`/`attachments`；Studio 作业 `_run_studio` 完全绕开旧学习记忆/教练档案/评分自动读写与隐藏协议写入；`on_delta` 源头做增量安全预览（`job.reasoning` 恒空）；`save_studio_job` 同步落库（完成/失败/取消）；P1 学生协议（coach `FINEDU_STUDY` 草稿→`job.drafts`→现有 approve/reject；practice `FINEDU_MEMORY`→学习记忆；review `FINEDU_GRADE`→成绩/错题）。
- 修改 `backend/api.py`：账户上下文 root/salt；`studio_scope` 在线会话 + 离线租约；离线中间件放行 `/studio` 全部方法（`/jobs` 仍拒绝）；`STUDIO_BODY_LIMIT=24_000_000`；挂载 `/studio` 路由并支持 `attachmentIds` 解析；`/jobs` 带 `studio` 走 `plan_generation`（mode 映射、key/model/effort、附件集合一致、drafts 传递、提交后 `attachments.remove`、失败/取消回调落库）；新增 `/studio/sessions/{id}/import` 与 `/studio/import`。
- 文档：`docs/studio-api.md` 更新自动摘要文案（「系统按当前学生任务自动筛选的必要摘要」）、附件 `attachmentIds`/`turn_attachments`、导入接口、P1 学习侧协议与导出附件名称。
- 测试：`tests/test_studio_store.py`（24 项）、`tests/test_studio_integration.py`（3 项，既有）、`tests/test_studio_api.py`（14 项：附件上传→begin→submit→历史含名称→原图不落盘、导入、自动摘要文案、任一字符/随机切片流式清洗、教师建议清空、P1 STUDY/MEMORY/GRADE 正常/非法/无 workspace/保存失败）。

验证结果（本轮实测）：
- `.\.venv\Scripts\python.exe -m unittest tests.test_studio_store -v`：24 tests OK（约 20s）。
- `.\.venv\Scripts\python.exe -m unittest tests.test_studio_integration -v`：3 tests OK（约 6s）。
- `.\.venv\Scripts\python.exe -m unittest tests.test_studio_api -v`：14 tests OK。

剩余缺口/边界：
- 未跑全量旧套件（按 lead 要求只跑 Studio 相关与必要的旧回归；旧行为兼容性由 `test_studio_integration` 在线/离线闭环与定向旧测试覆盖）。
- Studio 离线租约不提供附件上传与模型生成（`/attachments`、`/jobs` 离线仍不可用）；离线问答结果由调用方用 `/studio/import` 导入历史。
- 桌面侧 Studio 附件选择/上传、导入桥接、P1 动画/草稿确认 UI 属 lead/前端范围，本报告仅覆盖后端接口与测试。

## 最终收尾状态（2026-12-20 16:07，最终实测；取代以上各节的过程性“剩余缺口”）

### 1. 最终交付与改动摘要

- 分支：`feat/finedu-six-phases`；工作目录：`F:/project/dsh/FinEduApp`；未提交、未推送、未发布。
- 已有文件最小侵入修改（8 个，`git diff --stat`：1006 行新增 / 67 行删除）：
  - 后端：`backend/agent.py`、`backend/api.py`。
  - 桌面：`desktop/Backend.cs`、`desktop/MainWindow.xaml`、`desktop/MainWindow.xaml.cs`、`desktop/MarkdownView.xaml.cs`、`desktop/StudyArchiveView.xaml`、`desktop/StudyArchiveView.xaml.cs`。
- 新增模块（新文件为主）：
  - 后端：`backend/studio_core.py`、`backend/studio.py`、`backend/studio_routes.py`。
  - 桌面：`desktop/StudioApi.cs`、`StudioExcerpt.cs`、`StudioExport.cs`、`StudyBrief.cs`、`StudioWindow.xaml` + `StudioWindow.xaml.cs`/`Sessions.cs`/`Conversation.cs`/`Export.cs`/`SecondRound.cs`、`NotebookWindow.xaml(.cs)`、`EntryEditorWindow.xaml(.cs)`、`NotebookTagsWindow.xaml(.cs)`。
  - 测试：`tests/test_studio_store.py`（24 项）、`tests/test_studio_api.py`（14 项）、`tests/test_studio_integration.py`（3 项）、`tests/studio_mock.py`、`tests/ui_studio.ps1`、`tests/StudioChecks/`、`tests/StudyBriefChecks/`。
  - 文档：`docs/studio-api.md`、`docs/finedu-studio-guide.md`（使用/验收/测试/已知边界）、`FINEDU_PROGRESS.md`（本文件）。
- 独立 Release 产物：`dist/FinEduApp/`（由 `dotnet build desktop\FinEduApp.csproj -c Release -o dist\FinEduApp -v minimal` 生成；不覆盖旧进程占用的默认 Release 目录）。未把构建目录/运行数据当源码提交。
- 清理：已删除开发期自建的 `.tmp-*` 临时文件与构建目录；基线日志移至 `desktop/obj/studio-ui/baseline-tests.log` 仅作对照。`desktop/obj/studio-ui/` 下保留构建/测试日志与 UIA 证据（位于被忽略的 `obj` 下）；既有 `.runtime/`、`benchmark/` 未触碰。

### 2. 最终实测结果（全部为本轮实际执行）

| 验证项 | 结果 | 证据 |
|---|---|---|
| Release 构建（独立目录 `dist\FinEduApp`） | **成功：0 警告 / 0 错误**；`dist\FinEduApp\FinEduApp.exe` 为最新产物（16:02:47，含收尾修复） | `desktop/obj/studio-ui/release-build.log` |
| C# Studio 导出/清洗等检查 | **PASS：1066 项全部通过** | `desktop/obj/studio-ui/studiochecks.log` |
| C# StudyBrief 画像/摘要检查 | **PASS：59 项全部通过** | `desktop/obj/studio-ui/studybriefchecks.log` |
| Studio 后端专项（store+api+integration） | **Ran 41 tests in 43.273s … OK**（24+14+3，最终修复后复跑） | `desktop/obj/studio-ui/studio-python-tests.log` |
| Python 全量回归 | **Ran 328 tests in 616.241s**；`FAILED (failures=28, errors=30, skipped=1)`；相比基线 `Ran 287 … (failures=28, errors=30, skipped=1)` 新增 41 项全部通过；**失败/错误集合与基线完全一致（new_only=0，old_only=0）**，无新增失败；1 项 skip 为基线已有的 `test_local_ai`（requires bundled GGUF）。该轮在最终前端收尾修复前执行；此后后端未再改动，最终又复跑 Studio 41 项全部通过 | `desktop/obj/studio-ui/full-python-tests.log`、`desktop/obj/studio-ui/baseline-tests.log` |
| Release WPF UIA 全流程（真实 Release exe + 本地 mock 模型 + 隔离沙盒） | **STUDIO_UI_OK**（最终修复后 16:04 复跑）；学生主入口→许可→三动作同会话/引用/建议/草稿确认/交付/左栏定位/导出选择器/流式无隐藏泄漏；教师主入口→四入口/定向追问/新课题/无建议无整理本；同一脚本含离线回看/整理本阶段 | `desktop/obj/studio-ui/ui-studio-release.log`；证据 `desktop/obj/studio-ui/evidence-release/` |
| Release WPF 离线与整理本 UIA（同最终 exe，独立沙盒） | **STUDIO_OFFLINE_UI_OK**（最终修复后复跑）；离线重启回看历史、禁发送提示、整理本多块摘录/保存/来源回跳、关闭重开持久化。注：单独 `-OfflineCheck` 首次尝试在在线 seed 的登录步失败（`账号或密码不正确`，时间 16:06:00，见 `evidence-attempts/`）；清理本轮测试残留进程后未改脚本、未改断言直接重跑即通过（16:07），属一次未能完全定位的测试环境/时序波动，不计为稳定通过 | `desktop/obj/studio-ui/ui-studio-release-offline.log`；证据 `desktop/obj/studio-ui/evidence-release-offline/` |

> 说明：Python 全量中的 28 failures / 30 errors 是基线上已存在的旧 `sharing` / `unified` / C 服务端环境相关测试（本机未满足其运行时/构建前置），本轮没有新增或改变这些失败；本次新增的 Studio 41 项及全量新增 41 项均通过。详细失败名可对照 `desktop/obj/studio-ui/baseline-tests.log` 与 `full-python-tests.log`。

> 收尾审计补修（由新增 UIA 导出步骤与最终需求对照发现）：① 学生导出原先在界面上不可勾选附带练习/点评结果，与“生成结果默认不混入、需要时可选附带”不一致；现两个角色都在「附带内容」提供默认未勾选的复选框，学生导出同样可附带独立结果。②「导出对话」原先用 `_activeJobId != null` 判断生成中，而该字段空闲时为 `""`，导致**任何生成结束后导出都被误拦截**；已改为 `!string.IsNullOrEmpty(_activeJobId)`，UIA 实际点开学生导出选择器验证。③ 清理新增 StudioWindow 的 4 处编译告警（未使用字段/赋值、未观察的 `Dispatcher.BeginInvoke`），Release 构建恢复 0 警告。④ 文档修正教练学习侧写入均需确认、导出范围与已实现的整理本复习遮罩/复制能力说明。

> 证据归档：`evidence-release/` 与 `evidence-release-offline/` 只保留最终成功运行的截图/结果 JSON；两次早期失败尝试（学生导出被误拦截、离线 seed 登录波动）的截图已移至 `desktop/obj/studio-ui/evidence-attempts/`；离线失败日志保留在该目录，学生导出首次失败的日志已被后续成功运行覆盖，失败信息摘要记录于此。

### 3. 未通过/未实测与已知边界（如实列示）

1. **默认 Release 目录未覆盖**：构建时 `desktop\bin\Release\net8.0-windows\FinEduApp.exe` 被既有 FinEduApp 进程（PID 20572，13:12 启动）占用；本次未主动结束它，默认构建因此未能覆盖，已改用独立目录 `dist\FinEduApp`。验收请运行 `dist\FinEduApp\FinEduApp.exe`（或先正常退出旧实例再覆盖默认目录）。**状态如实记录**：最终核对（约 15:57）时旧 FinEduApp 进程及其旧后端子进程已不在运行，并非本次显式停止，也未发现应用崩溃事件；无法确认是用户关闭还是其他环境清理，故不声明“旧进程最终仍保留运行”。默认 Release 目录内仍为旧产物。
2. **真实在线模型未实测**：全部端到端使用本地 mock 模型；真实供应商的图像/文件多模态、真实限流/断线/长回答、真实账号服务与真实付费调用未验证（任务明确禁止调用真实付费模型，且未读取密钥/真实用户数据）。
3. **离线本地问答自动导入的 UI 实测边界**：`MainWindow` 的旧经典/离线结果经 `/studio/import` 导入已实现，后端导入契约有测试；当前离线 UIA 聚焦“离线回看 + 禁在线发送 + 整理本”，未在真实界面完整点通“离线本地问答生成→自动导入”整链路。
4. **附件与导出保存对话框的 UI 实测边界**：后端上传/确认/提交/仅留名称/原图不落盘/失败清理均有测试；WPF 附件选择窗口依赖系统文件对话框，未纳入全自动 UIA 全链路。导出选择器已由 UIA 打开并验证可选结果开关与取消；系统「另存为」对话框、真实落盘及整理本复习遮罩/复制/标签管理/多块编辑器全部交互未逐项 UIA，分别由导出引擎 1066 项检查、后端 41 项与代码路径覆盖。真实模型对不支持的多模态输入返回 422 的提示已实现但未用真实模型验证。
5. **流式动画断言边界**：`StudioStreamSanitizer` 已有任意 1/2/3 字符及随机切片、完成自愈测试；UI 在生成中/完成后做无隐藏泄漏检查，但未对逐 token 动画逐帧做独立断言。
6. **Studio 作业点评与旧批量进度报告**：Studio 作业点评不触发旧路径 `end % BATCH == 0` 的批量进度报告；成绩/错题与可见评分按 P1 通道工作。旧路径行为保持兼容，未额外桥接批量报告。
7. **未进行的工作**：未提交、未推送、未发布、未改系统设置、未操作其他项目、未读取密钥或真实用户数据、未调用真实付费模型；未修改 `learning.sqlite3` 表结构；未主动删除或重置既有用户数据/进程（旧进程最终状态见上条，如实披露）。

### 4. 约束自检

- 需求唯一来源为只读的 `F:/project/dsh/FinEduApp-notes/FinEdu设计需求-AI阅读版.md`；实际读写仅在 `F:/project/dsh/FinEduApp`（项目外仅读取该需求）。
- 保留既有登录、离线流程、经典 `/jobs` 接口、原 UI 动画与未跟踪目录；Studio 会话库与整理本库彼此独立、DPAPI 加密、按账户+角色+profile（含空 profile 演示）隔离；教师无学生逻辑/建议/整理本权限。
- 新增测试均在隔离沙盒/临时库内运行；未使用真实密钥、真实用户数据或付费模型。
