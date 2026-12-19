# FinEdu 全量代码审查报告

> 本报告由独立高级代码审查工程师基于当前 `main` 分支实际源代码重写，取代基于旧版本 `23296a5` 的旧报告。
> 本轮只做审查与报告，未修改任何业务代码、测试文件或项目配置。

## 1. 审查信息

- **审查日期**：2026-12-17
- **当前分支**：`main`
- **当前 Commit Hash**：`40862b4`（`40862b490d63d908797e6a226d5582ab465b34ef`，`Merge pull request #3 from wen12one/feat/logout-button`）
- **工作区状态**：`git status --porcelain=v1` 仅 `?? CODE_REVIEW.md`（未跟踪）；无任何已跟踪文件改动，`git diff --name-only` 为空
- **审查范围**：后端 `backend/`（`api.py`、`agent.py`、`study.py`、`memory.py`、`workspace.py`、`accounts.py`、`vault.py`、`sharing.py`、`__main__.py`）、桌面端 `desktop/`（主窗口、权限与审批、学生工作区、学习档案视图、交付与导出、后端进程管理、共享视图与客户端、设置与登录）、测试 `tests/`（11 个 Python 模块 + `tests/StudyChecks` + `tests/ui_login.ps1` + 夹具）、文档 `README.md`/`HANDOVER.md`/`CHANGELOG.md`/`docs/sharing-api.md`
- **审查方法**：
  1. 先读 `HANDOVER.md`、`README.md`、`CHANGELOG.md`、旧 `CODE_REVIEW.md`、`docs/sharing-api.md`，再以源码为准逐条核对；
  2. 主代理 firsthand 通读全部后端模块与桌面端关键链路；
  3. 并行委派 6 个子代理（账户与数据隔离、学习视图与导出、模型调度与子代理工作流、桌面端核心与生命周期、测试覆盖与工程质量、共享平台契约一致性），结论一律由主代理回到源码复核后才写入；
  4. 对每条候选问题追踪调用链、寻找反例、区分「已确认缺陷 / 数据一致性问题 / 未验证风险 / 设计取舍 / 性能建议 / 可维护性建议 / 未计划功能」；
  5. 共享平台模块由主代理 firsthand 通读全部 1034 行后，另派独立 verifier 做契约一致性复核；
  6. 完成后做一次独立反向复核（记录见文末「附录：独立反向复核记录」）。
- **验证环境**：Windows 11（10.0.26300 x64）、PowerShell 5.1、仓库自带 `.venv`（Python 3.14.7，32 位）、`dotnet` SDK 11.0.101；隔离验证目录为仓库外的 `C:\Users\akanexxxx\Documents\Project\.finedu-review-tmp\`
- **验证限制**（如实记录，未以任何方式绕过）：
  - 未执行 `tests/ui_login.ps1`：任务允许使用无密钥 UI 自动化，但该脚本默认流程会用 `Save-Preview` 覆盖仓库内的正式预览截图（`tests/ui_login.ps1:551`、`:557`、`:603`、`:634`、`:710`、`:821`、`:841`、`:1046` 写入 `images/*.png` 与 `desktop/obj/sidebar-compact.png`），且需要先关闭用户可能正在运行的 FinEdu 实例；这与「只允许修改 `CODE_REVIEW.md`」「不要更新仓库中的正式预览截图」「不要关闭正在由用户使用的应用实例」冲突，故未执行；其结论为静态调用链验证；
  - 未调用真实 DeepSeek 模型、未读取或输出任何真实 API Key、未使用真实用户数据；
  - 未构建或运行 `tests/StudyChecks`（会在仓库内生成 `bin/obj`）；
  - 未在真实 Microsoft Word 中打开导出文件，未验证真实远端共享服务；
  - `HANDOVER.md` §3–§8 未逐字审阅（该文件单行极长，仅定向检索与首尾章节核对）。

## 2. 执行摘要

### 总体结论

当前 `main`（`40862b4`）的构建与离线测试是健康的：Release 构建 0 警告 0 错误，135 项 Python 离线测试全部通过。旧报告的 4 条问题**全部已修复**（第 3 章）。代码整体结构清晰，前后端契约、权限边界、密钥与记忆的加密存储、共享平台的持久化与原子写入都实现了较强的保护。

但本轮仍确认 **28 个问题**（P0 0、P1 0、P2 13、P3 15），集中在四类：

1. **模型输出协议的健壮性**：隐藏协议标记要求「行首」，一旦模型把标记写在行内或输出被截断，协议原文会泄漏进答案、复制内容、会话记录与导出文件，同时对应的档案/记忆/成绩指令被静默丢弃；
2. **异常与并发路径**：取消任务不等待记忆写入线程、档案审批部分失败后草案不可重试、记忆去重与上限判断非原子、单条密文损坏使记忆功能整体不可用且坏条目无法在应用内移除、共享平台启动扫描会把瞬时 I/O 错误当成损坏而永久删除健康资源；
3. **导出与输入边界**：Word 导出不过滤 XML 非法字符、LaTeX→OMML 递归无上限可致整个 WPF 进程崩溃、一次性任务缺少提交门闩可重复提交计费；
4. **测试基础设施**：`tests/ui_login.ps1` 默认流程仍断言已下线的「共享服务尚未接入」文案、`tests/approval_mock.py` 的共享夹具路由被真实路由遮蔽，导致文档记载的 UI 冒烟与 `-SharingPreview` 必然失败。

### 各优先级问题数量

| 优先级 | 数量 | 说明 |
|---|---|---|
| P0 阻断 | 0 | 未发现已确认的数据丢失级阻断问题 |
| P1 高 | 0 | 旧报告的 2 条 P1 均已修复；本轮未发现新的 P1 |
| P2 中 | 13 | 特定条件下触发的功能缺陷、并发问题或异常恢复不足 |
| P3 低 | 15 | 交互与生命周期一致性（9 条）、性能（2 条）、文档一致性（1 条）、测试质量（3 条）、客户端预校验（1 条） |
| 建议（非缺陷） | 见第 6 章 | 架构演进与可维护性建议，不计入问题数量 |

> 说明：P0/P1 为 0 是如实结论，未为凑数提高等级；P2/P3 共 28 条，每条均给出代码位置、触发条件与验证方式。

### 最需要优先处理的问题

1. `[P2-010]` 共享平台启动扫描把瞬时 I/O 错误当成资源损坏，**永久删除健康资源**（已运行验证）；
2. `[P2-001]` 隐藏协议标记不在行首时不剥离也不解析，协议原文泄漏且指令静默丢弃（已运行验证）;
3. `[P2-005]` 单条记忆密文损坏使记忆读写与删除全部 503，坏条目无法在应用内移除（已运行验证）;
4. `[P2-007]` LaTeX→OMML 递归无上限，深层嵌套公式触发 `StackOverflowException` 使整个 WPF 进程崩溃（已离线复现）;
5. `[P2-003]` 取消任务不等待记忆/薄弱点写入线程，且成绩已保存却显示「已取消」。

### 当前版本的主要风险

- **数据可靠性**：共享资源在启动扫描中可能被误删；记忆一旦出现单条密文损坏即整体不可用且无法自助修复；档案审批部分失败后草案不可重试。
- **稳定性**：极端公式输入可使桌面进程整体崩溃（不可捕获的 `StackOverflowException`），未保存的界面状态一并丢失。
- **成本与重复**：一次性任务可被双击或长按 Ctrl+Enter 重复提交，产生重复的付费模型调用。
- **验收可信度**：文档记载的 UI 冒烟脚本与 `-SharingPreview` 预览当前必然失败，UI 层回归实际处于「无人值守」状态。

### 是否存在影响发布的阻断问题

**不存在 P0/P1 级阻断问题**。所有 P2 均为特定条件触发，不影响主干流程在正常输入下的可用性；但 `[P2-010]`（共享资源误删）与 `[P2-007]`（进程崩溃）若在发布前不修复，建议在发布说明中明确已知限制。

## 3. 旧报告复核

旧报告基于 `23296a5`，共 4 条问题。逐条复核结论如下：

| # | 旧问题 | 旧优先级 | 当前状态 | 当前证据（当前版本代码位置） | 结论 |
|---|---|---|---|---|---|
| 1 | 单次任务没有禁止 `history` | P1 | **已经修复** | `backend/api.py:64-70` `Submission.validate_mode_options`：`if self.history and self.mode not in ('tutor','coach'): raise ValueError('History requires a conversation')`，由 `RequestValidationError` 处理器（`backend/api.py:141-143`）统一返回 422；提交路由 `backend/api.py:372-404` 只把 `data.history` 传给 scheduler，无二次绕过路径 | 旧结论已失效。`lesson`/`quiz`/`review` 携带 `history` 现在返回 422，`tutor`/`coach` 仍可用多轮历史 |
| 2 | 学习档案并发写入可能丢失更新 | P1 | **已经修复** | `backend/study.py:423-435` 定义 `_ARCHIVE_LOCKS`/`_ARCHIVE_LOCKS_GUARD`/`_archive_write_lock(root)`（按归档根路径分配每工作区 `threading.Lock`）；`backend/study.py:458-467` `apply_study_ops` 以 `with _archive_write_lock(root):` 包住整个「读-合并-写」序列；`tests/test_study.py:307-342` `test_concurrent_study_ops_do_not_lose_updates` 断言 6 线程并发不丢更新 | 旧结论已失效。**残留限制**：锁仅在单个后端进程内有效（`study.py:427-430` docstring 明确说明），跨进程或运行中手工编辑文件仍不受保护；`HANDOVER.md:426`（§9 第 38 条）仍称「没有并发锁」，已作为文档不一致记入 `[P3-010]` |
| 3 | 学生工作区轮询期间重复加载记忆列表 | P2 | **已经修复** | `desktop/StudentWorkspace.xaml.cs` 的 `Refresh(end, reloadMemories)` 增加 `reloadMemories` 形参，记忆加载移出 `do…while` 轮询循环，仅在首次打开、删除记忆、翻页与成绩刷新时带 `reloadMemories: true`（`ShowNew`、`ApplyUpdate` 的 `Study.Refresh(reloadMemories: true)`）；记忆请求使用可取消的 `CancellationTokenSource`（`BeginMemoryRequest`）与 `memoryRequest`/`session` 双重守卫 | 旧结论已失效。轮询期间不再重复请求 `/workspace/memories` |
| 4 | 模型目录对缺失模态字段校验过宽 | P2 | **已经修复（但引入新风险）** | `backend/agent.py:99-105`：`supports_text` 要求 `input_modalities` 与 `output_modalities` **都**是含 `'text'` 的 list，否则 `continue` 丢弃该条目；`backend/agent.py:129-130`：全部条目被丢弃时抛 `AgentError('未找到可用的文本模型，请刷新重试。')`，由 `/models` 映射为 502 | 旧结论已失效，修复本身正确。**但**上游 DeepSeek 官方文档说明这些字段「可省略」，若上游全部省略则 `/models` 恒 502、核心功能不可用——已作为未确认风险记入第 5 章 R1 |

**旧报告 4 条问题全部失效**（3 条「已经修复」，1 条「已经修复但引入新风险」）。旧报告的「已完成的验证」一节（79 项测试）与当前 135 项不符，已由本报告第 9 章取代。

## 4. 已确认问题

> 本章只收录**已确认**的问题。每条均给出代码位置、触发条件、复现或验证方式与建议修复方案。
> P0、P1 本轮**没有**确认问题（原因见第 2 章与第 3 章）。

### [P2-001] 隐藏协议标记不在行首（或输出被截断）时既不剥离也不解析：协议原文泄漏进正文，档案/记忆/成绩指令被静默丢弃

- **优先级**：P2
- **所属模块**：C 模型调度 / E 学习教练与学习档案（模型输出协议解析）
- **可信度**：高
- **验证方式**：运行验证（隔离脚本 `marker_check.py`）+ 静态调用链验证
- **相关文件及准确行号**：
  - `backend/study.py:58`：`MARKER_RE = re.compile(r'^[ \t]*FINEDU_STUDY:[ \t]*(.*)$')`（要求行首）
  - `backend/study.py:122-140`：`strip_study_markers`（逐行 `MARKER_RE.match`，不匹配即原样保留）
  - `backend/memory.py:682`：`_MARKER_LINE = re.compile(r'^[ \t]*FINEDU_MEMORY:[ \t]*')`（要求行首）
  - `backend/memory.py:726-757`：`strip_memory_markers`（`_MARKER_LINE.match(line)`，不匹配即保留）
  - `backend/workspace.py:43-56`：`split_grade`（`answer.rpartition('\n' + MARKER)`，要求标记前必须有换行）
  - `backend/agent.py:402`、`:404`、`:408`：三个解析调用点；`backend/agent.py:187`：评分输出被截断时 `answer.partition('\nFINEDU_GRADE:')`
  - 提示词侧的要求（模型被要求「另起一行」）：`backend/study.py:80`、`backend/memory.py:65-77`、`backend/workspace.py:23-24`
- **涉及的类和函数**：`strip_study_markers`、`strip_memory_markers`、`split_grade`、`Scheduler._run`、`generate`
- **触发条件**：① 模型把隐藏标记写在行内（例如 `答案。FINEDU_STUDY: {...}`、`…FINEDU_MEMORY:{...}`）；② 评分模式下答案**以** `FINEDU_GRADE:` 开头（`split_grade` 要求标记前必须有换行）；③ 输出被截断导致标记**前缀不完整**（例如正文末尾残留 `FINEDU_GR`、`FINEDU_ST`）。三者都属于模型自由生成行为，不需要恶意输入。
- **实际行为**：
  - 标记不在行首时：`strip_study_markers`/`strip_memory_markers` 的行首正则不匹配 → 协议原文**原样保留**，本应执行的档案指令与记忆条目被**静默丢弃**（无任何提示）；
  - 评分模式答案以 `FINEDU_GRADE:` 开头（无前导换行）时：`split_grade` 的 `rpartition('\n' + MARKER)` 找不到分隔符 → 返回原文、`grade=None`，界面追加「未记录成绩：没有完整有效的评分，请核对原题和作答。」，正文仍带 `FINEDU_GRADE:{...}`；
  - 截断场景需要区分：**前缀完整**的截断行（如 `FINEDU_STUDY: {"op":"pro`）会被行首正则匹配并剥离（`study.py:130-136`、`memory.py:739-747` 对非法 JSON 也照常移除），不会泄漏；**前缀不完整**（如 `FINEDU_GR`、`FINEDU_ST`）不匹配，会泄漏；
  - 泄漏的协议原文会进入答案显示、复制内容（`CopyAnswer`）、会话记录、Word/PNG 交付文件与学习档案的 `feedback` 字段。
- **预期行为**：只要模型输出了协议标记（无论是否行首、是否完整），都应从正文中剥离；只有符合严格格式（行首、前缀完整、单行合法 JSON）的指令才执行，其余应被识别为协议残留并丢弃，而不是泄漏给用户。
- **根本原因**：解析器用「行首正则」作为唯一识别条件，把「协议格式约束」当成了「输入必然满足的前提」；提示词约束（要求另起一行）不能保证模型一定遵守，解析端没有兜底。
- **影响范围**：所有 `tutor`/`quiz`/`review`/`coach` 任务的答案正文与导出文件；学习档案草案可能丢失（模型以为已提交）；成绩可能未被记录；用户会看到 `FINEDU_STUDY:`/`FINEDU_MEMORY:`/`FINEDU_GRADE:` 这类内部协议文本。
- **复现或验证步骤**：
  1. 在隔离目录运行 `marker_check.py`，对 `strip_study_markers`、`strip_memory_markers`、`split_grade` 分别传入「行首标记」「行内标记」「答案以标记开头」「截断半截标记」四种输入；
  2. 观察：行首标记正常剥离并解析；行内标记与不完整前缀**既不剥离也不解析**，原始字符串原样返回（答案以 `FINEDU_GRADE:` 开头时 `split_grade` 同样返回原文且 `grade=None`）。
- **已有保护措施及其不足**：提示词明确要求「另起一行」「单行 JSON」「不要放进代码围栏」（`study.py:80`、`memory.py:65-77`、`workspace.py:23-24`）；`strip_memory_markers` 对**行首**但 JSON 非法的标记会照常剥离（不会泄漏）。不足：没有任何针对「行内标记」「截断标记」的兜底，也没有对应的回归测试。
- **建议修复方案**：
  1. **剥离层**放宽：对「行内出现完整标记前缀」与「不完整前缀（`FINEDU_` 及其后缀残片）」做**只剥离、不执行**的处理，避免协议原文泄漏；
  2. **执行层**保持严格：只执行「行首 + 前缀完整 + 单行合法 JSON」的指令；行内指令一律不执行，避免把用户提问中粘贴的标记或被提示词注入的标记当成指令执行；对 `split_grade` 增加「正文含 `FINEDU_GRADE` 但无法解析」分支，剥离该片段并提示「成绩行无法解析」；
  3. 对截断场景（`finish_reason=length`）在返回前统一清理尾部的不完整标记前缀；
  4. 提示词保留「另起一行」的要求（降低发生概率），但不再依赖它；对被剥离但未执行的指令记录日志，便于统计发生频率。
- **建议补充的回归测试**：
  - `strip_study_markers("答案。FINEDU_STUDY: {...}")` → 正文为 `"答案。"`、**不产生**任何 op（行内指令只剥离不执行）；
  - `strip_memory_markers("答案 FINEDU_MEMORY:{...}")` → 正文不含标记、返回 0 条 entry；
  - `split_grade("正文\nFINEDU_GRADE:{...}")` 正常解析；`split_grade("FINEDU_GRADE:{...}")`（答案以标记开头）→ 正文不含标记、`grade=None` 且给出提示；
  - `answer = "...\nFINEDU_GR"`（前缀不完整）→ 输出中不含 `FINEDU_` 残片；`answer = "...\nFINEDU_STUDY: {\"op\":\"pro"`（前缀完整、JSON 非法）→ 仍被剥离；
  - 保持现有「行首 + 非法 JSON 仍被剥离」的断言不回退。
- **修复可能引入的兼容性风险**：放宽剥离后，正文中**正常讨论**这些标记字符串的场景（例如用户在提问里粘贴了 `FINEDU_STUDY:`）会被剥离，可能改变用户预期；由于执行层保持严格（只执行行首合法指令），不会引入「用户内容被当成指令执行」的注入风险。

### [P2-002] 学习档案审批写入部分失败后，草案已被服务端丢弃且客户端清空草案，用户无法重试且看不到哪些变更已生效

- **优先级**：P2
- **所属模块**：E 学习教练与学习档案 / A 前后端契约
- **可信度**：高
- **验证方式**：静态调用链验证（服务端 `api.py` ↔ 客户端 `SaveDecision`）
- **相关文件及准确行号**：
  - `backend/api.py:417-430`：`decide_archive`；其中 `:422` `drafts, job.drafts = job.drafts, []`（在 `await` 之前认领并清空），`:424-429` 调用 `apply_study_ops` 并在 `len(applied) != len(drafts)` 时抛 503
  - `backend/study.py:458-467`：`apply_study_ops` 为「best effort，逐条跳过失败项」，返回已应用列表（部分成功）
  - `desktop/MainWindow.Permissions.cs:200-220`：`SaveDecision`；其中 `:211` 成功后 `entry.ClearDrafts()`，`:217` `if (ex is ServiceError and not AuthRequired) entry.ClearDrafts();`
  - `desktop/MainWindow.xaml.cs:72`：`ClearDrafts() => info = info with { Drafts = null }`
  - `backend/agent.py:435-443`：草案只在本次运行内暂存于 `job.drafts`
- **涉及的类和函数**：`decide_archive`、`apply_study_ops`、`stage_study_ops`、`SaveDecision`、`Entry.ClearDrafts`
- **触发条件**：用户在教练对话中批准草案时，`apply_study_ops` 因磁盘空间不足、文件被占用、权限不足等原因只应用了部分指令（`applied` 少于 `drafts`）。
- **实际行为**：
  - 服务端在 `await` 前已把 `job.drafts` 置空，返回 503「部分档案未能保存，请核对学习档案后重新生成。」；
  - 客户端收到 503（属于 `ServiceError` 且非 401）后**立即清空草案**，界面不再显示任何草案条目；
  - 用户既无法重试同一批变更，也无法从界面得知哪些指令已写入、哪些失败；已成功写入的部分与失败部分混在同一批中，档案处于「部分应用」状态；
  - 若审批请求因网络超时而失败（客户端拿到的不是 `ServiceError`），草案在客户端保留，但服务端 `job.drafts` 已被清空（且可能已写入），用户再次批准会得到 409「没有待确认的档案变更。」，界面提示与实际已保存状态不一致。
- **预期行为**：写入失败后应保留草案（或至少保留失败项）供用户重试，并明确告知哪些变更已生效、哪些未生效；不应让用户在「部分应用 + 草案消失」的状态下自行比对文件。
- **根本原因**：服务端用「先认领后执行」防止重复提交（这一目的正确），但没有把「执行失败」与「执行成功」区分开；客户端把「服务端返回错误」等同于「草案已失效」而直接清空。
- **影响范围**：仅影响需要审批的草案类指令（`profile`/`plan`/`report`，见 `backend/study.py:437-455` `stage_study_ops`：这三类进入草案，`progress`/`mistake` 属于普通写入，在任务阶段直接应用、不走审批）；用户对「已保存」的判断可能与磁盘实际状态不一致；画像/计划/周报可能缺失而不自知。
- **复现或验证步骤**：
  1. 提交一个 coach 任务并产生草案；
  2. 让 `apply_study_ops` 对其中一条 op 失败（例如临时把目标目录设为只读，或 patch `_write_atomic` 抛 `OSError`）；
  3. `POST /jobs/{id}/archive/approve` → 503，`GET /jobs/{id}` 的 `drafts` 已为空；
  4. 客户端 `SaveDecision` 捕获 503 后 `ClearDrafts()`，界面草案消失。
- **已有保护措施及其不足**：503 文案要求用户「核对学习档案后重新生成」（承认草案不可重试）；`decide_archive` 的认领操作避免了重复应用同一批草案；`apply_study_ops` 单条失败不影响其他条目。不足：没有保留失败项、没有返回「已应用/未应用」明细、客户端无差别清空草案。
- **建议修复方案**：
  1. 服务端在部分失败时把未应用的草案写回 `job.drafts`（或新增 `job.failed_drafts`），并让 `view()` 暴露「已应用/未应用」列表；
  2. 客户端仅在「明确成功」或「明确拒绝」时清空草案；503/网络错误时保留草案并显示服务端明细；
  3. 若坚持「失败即作废」的设计，至少在 503 响应中返回已应用指令清单，并在客户端提示「已保存 X 项、未保存 Y 项」，避免用户误判；
  4. 为网络超时场景增加幂等键（例如 `draftBatchId`），使重试能命中已应用结果而不是 409。
- **建议补充的回归测试**：
  - `approve` 时 patch `apply_study_ops` 返回 `[]` → 503，且 `GET /jobs/{id}` 的 `drafts` 仍保留未应用项；
  - `approve` 部分成功（返回少于 `drafts` 的列表）→ 503 且响应包含已应用明细；
  - `reject` 与 `approve` 并发 → 一个 200、一个 409，不产生重复写入；
  - 客户端单元测试：503 时 `entry.Info.Drafts` 不被清空。
- **修复可能引入的兼容性风险**：保留草案意味着同一批草案可能在用户多次点击后被重复应用，需要配合「已应用明细 + 幂等键」避免重复写入；客户端保留草案后，`RefreshInput` 中「有草案时禁用发送」的规则会继续生效，需同步评估交互。

### [P2-003] 取消任务不等待记忆/薄弱点写入线程：取消返回后仍会写入记忆，且成绩已保存却显示「已取消」

- **优先级**：P2
- **所属模块**：C 模型调度与任务取消 / E 学习记忆
- **可信度**：高
- **验证方式**：静态调用链验证（`Scheduler.cancel` ↔ `_run` 各 `await` 点）
- **相关文件及准确行号**：
  - `backend/agent.py:477-489`：`Scheduler.cancel`；其中 `:480-481` `while job.saving: await asyncio.sleep(.01)`，`:483-484` `task.cancel()` + `await asyncio.gather(...)`
  - `backend/agent.py:412-419`：成绩保存段，`job.saving = True` … `finally: job.saving = False`
  - `backend/agent.py:423-427`：`await asyncio.to_thread(record_model_memories, ...)`（**未**设置 `job.saving`）
  - `backend/agent.py:429-433`：`await asyncio.to_thread(record_weaknesses, ...)`（**未**设置 `job.saving`）
  - `backend/agent.py:445`：`job.answer, job.reasoning, job.state = answer, reasoning, 'completed'`（在记忆写入之后）
  - `backend/memory.py:760-774`：`record_model_memories`；`backend/memory.py:664-680`：`record_weaknesses`
  - `backend/api.py:433-436`：`DELETE /jobs/{job_id}` 取消路由
- **涉及的类和函数**：`Scheduler.cancel`、`Scheduler._run`、`record_model_memories`、`record_weaknesses`、`Job.saving`
- **触发条件**：
  1. `tutor`/`quiz` 任务在 `record_model_memories` 线程执行期间被用户取消；
  2. `review` 任务在成绩已写入（`workspace.append` 完成、`saving=False`）之后、`record_weaknesses` 期间或之前被取消。
- **实际行为**：
  - `asyncio.to_thread` 被取消时**不会**中止工作线程，线程会继续执行并写入记忆；`cancel()` 在 `job.saving=False` 时立即 `task.cancel()`，随后 `job.state='cancelled'` 并返回，界面显示「已取消」，但记忆条目仍会落库；
  - `review` 场景下成绩已在 `saving=True` 期间提交（`cancel` 会等待该段完成），随后任务被取消 → `job.state='cancelled'`，但工作区中已新增一轮成绩，会在下次 `/workspace` 快照中出现，并计入「每 5 轮触发一次阶段评价」（`report_due`，`backend/agent.py:447`）的计数，用户看到的是「已取消」却多了一条成绩。
- **预期行为**：取消返回后不应再产生新的写入；若成绩已保存，界面应显示「已完成（成绩已保存）」而不是「已取消」。
- **根本原因**：`job.saving` 只覆盖了两段数据库写入（成绩 `append`、档案草案 `stage_study_ops`），没有覆盖记忆/薄弱点写入；并且 `job.state` 在所有写入完成之后才置 `completed`，导致「取消」与「已写入」可以同时成立。
- **影响范围**：学习记忆列表（用户取消后仍新增条目）、成绩记录与「每 5 轮阶段评价」的触发计数、`review` 模式的界面一致性。
- **复现或验证步骤**：
  1. 提交 `quiz` 任务并让模型返回 `FINEDU_MEMORY` 行；
  2. 在 `record_model_memories` 执行期间调用 `DELETE /jobs/{id}`；
  3. 观察响应 `state=cancelled`，随后 `GET /workspace/memories` 仍出现新条目；
  4. `review` 场景：让 `workspace.append` 完成后立即取消 → 响应 `cancelled`，但 `GET /workspace` 的 `total` 已 +1。
- **已有保护措施及其不足**：`cancel` 会等待 `job.saving`（成绩与档案草案不会半途而废）；`record_*` 内部捕获 `MemoryFailure`/`STORAGE_ERRORS` 不抛异常。不足：记忆写入不在 `saving` 保护范围内；没有「写入已开始则不可取消」或「取消后回滚」的机制。
- **建议修复方案**：
  1. 把 `record_model_memories`/`record_weaknesses` 也纳入 `job.saving` 保护（取消会等待其完成），或改为「取消时设置 `job.cancelled` 标志，写入前检查并跳过」；
  2. 成绩保存成功后立即把 `job.state` 置为 `completed`（或新增 `job.grade_saved` 标志），使取消接口返回「已完成」而不是「已取消」；
  3. 客户端在 `review` 任务被取消时提示「成绩可能已保存，请在学习工作区核对」。
- **建议补充的回归测试**：
  - `test_cancel_during_memory_write_waits_or_skips`：在 `record_model_memories` 中 `sleep`，并发取消 → 取消返回后记忆列表不变（或写入完成后状态为 `completed`）；
  - `test_cancel_after_grade_saved_reports_completed`：patch `workspace.append` 完成后取消 → 响应 `state` 不为 `cancelled`；
  - 现有 `test_study.py:588`（取消/超时）与 `test_service.py:427`（早期取消）需保持通过。
- **修复可能引入的兼容性风险**：把记忆写入纳入 `saving` 会让取消接口在磁盘慢时多等待（`cancel` 里的 `while job.saving: sleep(.01)` 是忙等，需改为带超时的等待）；「成绩已保存即视为完成」会改变现有取消语义，需同步桌面端文案与测试。

### [P2-004] 记忆写入的「读全量→去重→上限判断→插入」非原子：并发下产生重复条目并可突破 200 条上限

- **优先级**：P2
- **所属模块**：B 数据隔离与存储 / E 学习记忆
- **可信度**：高
- **验证方式**：运行验证（隔离脚本 `mem_race.py`，10/10 轮出现重复）
- **相关文件及准确行号**：
  - `backend/memory.py:442`：`entries = self._load(ERR_SAVE)`（读全量）
  - `backend/memory.py:461-471`：去重循环（`_dedupe_key(existing) != key` → 命中则 `_update` 并返回）
  - `backend/memory.py:473-474`：`if len(entries) >= MAX_ENTRIES: raise MemoryFailure(ERR_LIMIT)`
  - `backend/memory.py:476`：`self._insert(entry)`
  - `backend/memory.py:394-399`：`_load`；`backend/memory.py:401-411`：`_insert`/`_update`（各自独立事务）
  - `backend/workspace.py:149-166`：`load_memories`/`insert_memory`/`update_memory`（每次各自 `sqlite3` 连接与事务）
  - 并发来源：`backend/agent.py:423-433`（并行任务的记忆/薄弱点写入）、`backend/api.py:332-361`（列表与删除）
- **涉及的类和函数**：`MemoryMCPServer._remember`、`_load`、`_insert`、`_update`、`Workspace.load_memories`/`insert_memory`/`update_memory`、`_dedupe_key`
- **触发条件**：两个及以上写入方同时调用 `remember`（例如两个并行 `tutor`/`quiz` 任务同时完成并各带记忆条目，或 `record_weaknesses` 与另一任务的模型记忆同时写入），且内容/学科/类型相同或总条数接近 200。
- **实际行为**：
  - 两个并发 `remember` 都读到「不存在该去重键」的旧快照，于是各自 `_insert`，产生**内容完全相同的重复条目**；
  - 同理，两个并发写入都基于旧 `len(entries)` 判断上限，可能都通过检查，使总条数**超过 `MAX_ENTRIES = 200`**（`backend/memory.py:23`）；
  - 重复条目会同时出现在记忆列表、提示词注入与 `overview` 统计中。
- **预期行为**：同一「类型 + 学科 + 归一化内容」只保留一条；总条数任何时刻都不超过 200。
- **根本原因**：去重与上限判断依赖「先读后写」的快照，且读与写之间没有锁或唯一约束；`memories` 表只对 `id` 有主键，没有针对去重键的唯一索引。
- **影响范围**：学习记忆列表与提示词注入（重复内容占用 20 条/4000 字符配额）、200 条上限语义、`overview` 统计。
- **复现或验证步骤**：
  1. 在隔离目录运行 `mem_race.py`：起 N 个线程同时对同一 `Workspace` 调用 `MemoryClient.remember('note', '同一内容')`；
  2. 观察：10 轮中每一轮都出现 `count > 1` 的重复条目；
  3. 上限场景：先把记忆写满 199 条，再并发写入 2 条相同内容 → 总条数达到 201。
- **已有保护措施及其不足**：`_dedupe_key` 归一化（空白折叠 + casefold）降低了误判；`insert_memory` 使用 `INSERT OR IGNORE`（仅防同 `id` 重复）；写入失败有 `StorageFailure` 兜底。不足：没有任何跨调用互斥或唯一约束。
- **建议修复方案**：
  1. 在 `memories` 表增加去重键列（如 `dedupe_key`）与唯一索引，插入冲突时改为 `UPDATE`（合并标签/依据）；
  2. 或在 `Workspace` 层为记忆写入加进程内锁（与 `study.py` 的 `_archive_write_lock` 同样的按工作区锁），把「读-判断-写」串行化；
  3. 上限判断改为在事务内 `SELECT count(*)` 后写入；
  4. 若未来支持多后端进程，必须使用数据库层唯一约束而非进程内锁。
- **建议补充的回归测试**：
  - `test_concurrent_remember_dedupes`：8 线程并发 `remember` 同一内容 → 最终仅 1 条；
  - `test_concurrent_remember_respects_limit`：199 条 + 并发写入 → 总数 ≤ 200；
  - `test_concurrent_remember_different_content`：并发写入不同内容 → 全部保留且无丢失。
- **修复可能引入的兼容性风险**：新增唯一索引需要迁移脚本，且历史数据中若已存在重复条目，迁移时必须先合并（否则建索引失败）；进程内锁会让并发写入串行化，极端情况下增加任务完成前的等待时间。

### [P2-005] 单条记忆密文损坏使记忆列表、统计、新增与删除全部 503，且坏条目无法在应用内移除

- **优先级**：P2
- **所属模块**：B 数据隔离与存储 / H 文件与数据可靠性
- **可信度**：高
- **验证方式**：运行验证（隔离脚本 `mem_corrupt.py`，破坏一条记录的 DPAPI 密文后调用全部记忆接口）
- **相关文件及准确行号**：
  - `backend/workspace.py:114-117`：`_read(blob)`（`dpapi(..., decrypt=True)` 失败抛 `OSError`，或 `json.loads` 抛 `ValueError`）
  - `backend/workspace.py:149-153`：`load_memories`（`[self._read(row[0]) for row in rows]`，**任一行失败即整体失败**）
  - `backend/workspace.py:168-175`：`delete_memory`（先 `DELETE` 再 `self._read(row[0])`；若读取抛错，事务回滚 → 坏条目**删不掉**）
  - `backend/memory.py:394-399`：`_load`（捕获 `STORAGE_ERRORS` → `StorageFailure`）
  - `backend/memory.py:517-532`：`_forget`（**先** `self._load(ERR_DELETE)` 读全量，坏行导致删除任何条目都失败）
  - `backend/api.py:332-361`：`/workspace/memories` 与 `DELETE /workspace/memories/{id}`（均映射为 503）
  - `backend/agent.py:367-371`：注入失败被吞掉（问答不受影响）
- **涉及的类和函数**：`Workspace.load_memories`、`Workspace.delete_memory`、`Workspace._read`、`MemoryMCPServer._load`/`_forget`、`MemoryClient.recall`/`forget`/`remember`/`overview`
- **触发条件**：`learning.sqlite3` 的 `memories` 表中任意一行的 `data` 密文损坏（磁盘位翻转、拷贝中断、文件被外部工具改写、DPAPI 熵变化等）。
- **实际行为**（隔离验证实测）：
  - `recall` → `StorageFailure`「无法读取学习记忆，请检查本地数据。」；`GET /workspace/memories` 据此映射为 503（`backend/api.py:337-339`，为静态映射，未实测 HTTP 响应）；
  - `overview` → 同样 `StorageFailure`（`overview` 无 HTTP 端点，仅进程内使用）；
  - `forget`（删除**健康**条目）→ `StorageFailure`「学习记忆删除失败，请检查本地数据。」；`DELETE /workspace/memories/{id}` 映射为 503（`backend/api.py:356-357`，静态映射）；
  - `forget`（删除**损坏**条目本身）→ 同样 503，且数据库中两行都还在（坏条目无法移除）；
  - `remember`（新增）→ `StorageFailure`「学习记忆保存失败，请检查本地数据。」（无 HTTP 端点，仅进程内使用，因此模型记忆与薄弱点自动记录也会静默失败）；
  - 学习工作区快照 `/workspace` **不受影响**（`snapshot` 不读记忆表），`tutor`/`quiz` 的记忆注入失败会被吞掉，问答本身仍可用。
- **预期行为**：单条损坏只影响该条；健康记忆仍可列出、新增与删除；坏条目应能被删除（或被自动隔离/清理）。
- **根本原因**：`load_memories` 用「全量解密 + 列表推导」作为所有记忆操作的前置步骤，任何一行失败都会让整个操作失败；`_forget` 在删除前也要先读全量；`delete_memory` 的「先删后读」在读失败时回滚。
- **影响范围**：学习记忆功能整体不可用（列表 503、无法新增、无法删除）；用户只能手工用 SQLite 工具删除坏行，或删除整个 `learning.sqlite3`（会丢失全部记忆与成绩）。若坏行位于 `rounds`/`reports` 表，`/workspace` 快照同样会 503（同一 `_read` 模式，**静态推断，本轮未实测**）。
- **复现或验证步骤**：
  1. 在隔离目录运行 `mem_corrupt.py`：写入两条记忆 → `UPDATE memories SET data = ? WHERE id = ?` 写入 64 字节垃圾 → 依次调用 `recall`/`overview`/`forget(健康行)`/`forget(坏行)`/`remember`；
  2. 观察全部返回 `StorageFailure`，且 `SELECT id FROM memories` 仍为 2 行；`snapshot()` 仍可读。
- **已有保护措施及其不足**：`STORAGE_ERRORS` 兜底使接口返回固定 503 文案而非 500；记忆注入失败被吞掉（`agent.py:367-371`），不阻塞问答；`_read` 有 512 KB 大小上限。不足：没有「跳过坏行」的容错、没有「坏行隔离表」、没有启动自检与用户可见的修复入口。
- **建议修复方案**：
  1. `load_memories` 改为逐行容错：解密失败的行跳过并记入 `logger.warning`，同时在响应中增加 `corrupt` 计数提示用户；
  2. `delete_memory` 改为「先读后删，读失败也允许删除」（删除不需要解密内容），并让 `_forget` 直接按 `id` 删除而不先读全量；
  3. 增加启动自检或「修复记忆」入口：列出损坏条目并允许一键清理；
  4. 对 `rounds`/`reports` 表应用同样的逐行容错，避免单条坏行让整个工作区 503。
- **建议补充的回归测试**：
  - `test_corrupt_memory_row_does_not_block_others`：坏行 + 2 条健康行 → `recall` 返回 2 条；
  - `test_corrupt_memory_row_can_be_deleted`：`forget(坏行 id)` → 成功且行被移除；
  - `test_corrupt_round_row_does_not_break_snapshot`（若采纳第 4 项）。
- **修复可能引入的兼容性风险**：跳过坏行会让「损坏」变得静默，必须同时提供可见计数与日志；删除坏行会丢失该条记忆内容（本就无法解密，属可接受损失）。

### [P2-006] Word 导出未过滤 XML 非法控制字符与孤立代理项，生成的 docx 可能无法被 Word 打开

- **优先级**：P2
- **所属模块**：H 文件、存储与导出 / G 桌面端
- **可信度**：中（代码路径与 XML 1.0 规范已确认；在真实 Word 中的表现未验证，见 R2）
- **验证方式**：静态调用链验证（对照 `StudyOffice.Clean` 的既有过滤）
- **相关文件及准确行号**：
  - `desktop/WorksheetDocx.cs:80`：`CheckCharacters = false`（关闭 `XmlWriter` 的字符校验）
  - `desktop/WorksheetDocx.cs:740-800+`：`WriteRun(XmlWriter w, string text, Fmt fmt)` 直接 `w.WriteString(...)`，未做任何字符清洗
  - `desktop/StudyOffice.cs:33`：`Clean` 使用 `Regex.Replace(value, @"[\x00-\x08\x0b\x0c\x0e-\x1f\ufffe\uffff]", "")`（PPT/Excel 路径**已**过滤）
  - 调用点：`desktop/Delivery.cs:36-110`（`DeliveryBuilder.Build` 生成练习 docx）、`desktop/StudyArchiveView.xaml.cs:528`（周报 docx）、`desktop/WorksheetDocx.cs:356`/`:730`（公式 OMML）
- **涉及的类和函数**：`WorksheetDocx.Serialize`、`WorksheetDocx.WriteRun`、`WorksheetDocx.Build`、`WorksheetDocx.BuildReport`、`DeliveryBuilder.Build`、`StudyOffice.Clean`
- **触发条件**：模型回答、用户粘贴的作答或学习档案周报 Markdown 中包含 XML 1.0 非法字符（`\x00-\x08`、`\x0b`、`\x0c`、`\x0e-\x1f`、`\ufffe`、`\uffff`）。
- **实际行为**：非法字符被原样写入 `document.xml`，生成的 docx 不符合 XML 1.0 规范；同一份内容走 PPT/Excel 导出则被 `StudyOffice.Clean`（`desktop/StudyOffice.cs:33`）过滤，两条导出路径行为不一致。**在真实 Word 中的表现（提示修复 / 打开失败 / 静默截断）本轮未验证**，见 R2。
- **预期行为**：导出前统一清洗非法字符与孤立代理项；无法表示的字符应被替换或剔除，导出文件必须能被 Word 正常打开。
- **根本原因**：`CheckCharacters = false` 是为了容忍某些字符而关闭的，但关闭后没有补上自己的清洗；同时 `StudyOffice` 已有 `Clean` 实现却未复用到 docx 路径。
- **影响范围**：练习生成交付包（`.docx`）与学习档案周报导出（`.docx`）；用户可能认为「导出失败」而反复重试。
- **复现或验证步骤**：
  1. 构造含 `\x0b`、`\x00` 或孤立代理项的答案文本，调用 `WorksheetDocx.Build`/`BuildReport` 生成 docx；
  2. 用 `OpenXmlValidator` 或直接解压检查 `word/document.xml`，可见非法字符；
  3. 在 Word 中打开会提示修复（本轮未执行第 3 步，见「验证限制」）。
- **已有保护措施及其不足**：`StudyOffice.Clean` 已实现同类过滤（PPT/Excel 路径安全）；`WorksheetDocx` 的公式路径在无法转换时会回退为纯文本（`LatexText`）。不足：docx 文本路径无清洗；`Clean` 的字符集不含孤立代理项，也不含 `\x7f`。
- **建议修复方案**：
  1. 把 `StudyOffice.Clean` 提取为公共工具并在 `WriteRun`/`Serialize` 入口统一调用；
  2. 清洗字符集与 `StudyOffice.Clean` 保持一致（`\x00-\x08`、`\x0b`、`\x0c`、`\x0e-\x1f`、`\ufffe`、`\uffff`）；注意 `\x7f`（DEL）在 XML 1.0 中**合法**，不应删除；孤立代理项是否需要处理取决于实际是否出现（本轮未验证，见 R2）；
  3. 保留 `CheckCharacters = false`（避免中途抛异常），但确保清洗后不再有非法字符；
  4. 导出后可选做一次 `OpenXmlValidator` 自检，失败时提示用户。
- **建议补充的回归测试**（`tests/StudyChecks`）：
  - 含 `\x00`/`\x0b`/`\x1f` 的文本 → `Build` 成功、输出不含 XML 1.0 非法字符且 `OpenXmlValidator` 0 错误；
  - 正常中文/emoji/公式文本 → 内容不丢失；
  - 周报 `BuildReport` 同样覆盖。
- **修复可能引入的兼容性风险**：清洗会删除用户原本可见的字符（例如制表符 `\x0b`），需确认 Markdown 渲染依赖的换行/制表语义不被破坏；建议只删除 XML 非法字符，保留 `\t`/`\n`。

### [P2-007] LaTeX→OMML 转换递归无深度与长度上限：深层嵌套公式触发 `StackOverflowException`，整个 WPF 进程崩溃

- **优先级**：P2
- **所属模块**：H 文件、存储与导出 / G 桌面端
- **可信度**：高（崩溃已离线复现；真实触发概率取决于模型输出）
- **验证方式**：运行验证（隔离程序，n=20000 层嵌套崩溃）+ 静态调用链验证
- **相关文件及准确行号**：
  - `desktop/LatexOmml.cs:39-58`：`ParseSafe`（`try { ... } catch { return null; }`，但 `StackOverflowException` 在 .NET 中**不可捕获**）
  - `desktop/LatexOmml.cs:60-70`：`HasContent`（递归）
  - `desktop/LatexOmml.cs:300-380`：`WriteRow`/`WriteNode`/`WriteRowArg`（相互递归，无深度计数）
  - 调用点：`desktop/WorksheetDocx.cs:356`（`BuildDisplay`）、`desktop/WorksheetDocx.cs:730`（`BuildInline`）
- **涉及的类和函数**：`LatexOmml.ParseSafe`、`LatexOmml.Parser`、`LatexOmml.WriteNode`、`LatexOmml.WriteRow`、`WorksheetDocx.WriteMath`
- **触发条件**：模型生成的公式包含极深的嵌套结构（例如连续数千层 `{`、`\frac` 或 `\left(`），或被截断后残留大量未闭合括号。正常使用中概率低，但模型「幻觉式」长公式与截断输出会显著提高概率。
- **实际行为**：解析或写出阶段栈溢出，进程立即终止（无异常提示、无日志），未保存的界面状态（当前输入、草稿、设置窗口）一并丢失；由于在 UI 线程同步执行，用户会看到应用直接消失。
- **预期行为**：对异常深的公式应回退为纯文本（`LatexText`）或截断，而不是让进程崩溃。
- **根本原因**：自定义解析器与写出器都是无界递归；`ParseSafe` 的 `catch` 只能捕获普通异常，无法捕获 `StackOverflowException`。
- **影响范围**：整个桌面应用进程（不仅是当前导出）；用户未保存的输入与正在进行的任务轮询全部中断。
- **复现或验证步骤**：
  1. 在隔离目录编译一个最小程序，调用 `LatexOmml.BuildDisplay` 传入 `"{" * 20000 + "x" + "}" * 20000`（或等价的深层 `\frac` 嵌套）；
  2. 观察进程以栈溢出终止（无 `catch` 生效）。
- **已有保护措施及其不足**：`ParseSafe` 捕获所有普通异常并回退为纯文本（覆盖语法错误）；`WorksheetDocx` 在 `BuildDisplay`/`BuildInline` 返回 `null` 时回退 `LatexText`。不足：没有深度/长度上限，栈溢出不可捕获。
- **建议修复方案**：
  1. 在 `ParseSafe` 入口限制输入长度（例如 >4000 字符直接回退纯文本）；
  2. 为解析器与写出器增加深度计数（超过阈值如 64 层即返回 `null` 回退纯文本）；
  3. 或改为显式栈的迭代实现；
  4. 导出路径整体放入 `try/catch` 并捕获 `OutOfMemoryException` 等（`StackOverflowException` 无法捕获，因此必须靠前置限制）。
- **建议补充的回归测试**（`tests/StudyChecks`）：
  - 1000/5000/20000 层嵌套 → 不崩溃，返回 `null` 或纯文本；
  - 正常公式（分式、矩阵、上下标）→ 仍生成 OMML；
  - 截断公式（大量未闭合括号）→ 回退纯文本。
- **修复可能引入的兼容性风险**：设置深度/长度阈值会让极少数「合法但极深」的公式回退为纯文本（可接受）；阈值需与 `WorksheetDocx` 的分页/排版假设一起评估。

### [P2-008] 一次性任务缺少提交门闩：双击或长按 Ctrl+Enter 会重复提交，产生重复的付费模型调用

- **优先级**：P2
- **所属模块**：G 桌面端交互逻辑
- **可信度**：高
- **验证方式**：静态调用链验证
- **相关文件及准确行号**：
  - `desktop/MainWindow.xaml.cs:1017-1030`：`StartSubmission` 的前置校验（`!AccountCurrent || status?.Configured != true || !Run.IsEnabled || selectedModel is not { } model`），**没有**「正在提交」门闩
  - `desktop/MainWindow.xaml.cs:1003-1008`：`RefreshInput` 计算 `Run.IsEnabled`（仅依赖账户、模型、输入非空、无草案等，不含「提交中」）
  - `desktop/MainWindow.xaml.cs:1010-1013`：`Shortcut`（Ctrl+Enter，`if (Run.IsEnabled) Submit(sender, e);`；键盘自动重复会多次触发）
  - `desktop/MainWindow.xaml.cs:1063-1071`：仅 `entry.IsConversation` 分支调用 `Prompt.Clear()`（一次性任务不清空输入框）
  - `desktop/MainWindow.xaml.cs:1196-1200`：`SelectJob` 对一次性任务把 `Prompt.Text` 回填为 `item.Prompt`（提交后输入框仍有内容）
  - `desktop/MainWindow.xaml.cs:106-107`：`MaxEntries = 100`、`MaxActiveTasks = 15`（仅限制总量，不防重复）
  - `desktop/MainWindow.xaml.cs:1024`：并发上限检查（`>= MaxActiveTasks` 时弹窗）
- **涉及的类和函数**：`StartSubmission`、`Submit`、`Shortcut`、`RefreshInput`、`SelectJob`、`Entry`
- **触发条件**：用户双击「提交任务」按钮，或按住 Ctrl+Enter（键盘自动重复），或提交后立刻再次点击。会话模式（`tutor`/`coach`）因 `if (Conversational && Selected is { IsConversation: true, Active: true }) return;` 与输入框清空而**不受影响**。
- **实际行为**：每次触发都会新建一个 `Entry` 并调用 `service.Submit`，后端创建独立任务并发起模型请求；用户得到多条重复任务与重复计费，且列表被重复条目挤占（最多 15 个并发任务）。
- **预期行为**：提交进行中应忽略后续触发，或至少在提交后禁用按钮/清空输入。
- **根本原因**：一次性任务没有「提交中」状态；提交后输入框保留原文（便于编辑重试），按钮因此保持可用。
- **影响范围**：`lesson`/`quiz`/`review` 三种一次性任务；模型费用、任务列表、并发名额。
- **复现或验证步骤**：
  1. 选择「练习生成」，输入内容，点击「提交任务」后立刻再点一次（或按住 Ctrl+Enter）；
  2. 观察侧栏出现两条相同任务，后端 `/jobs` 收到两次提交。
- **已有保护措施及其不足**：会话模式有 `FollowingActive` 与输入框清空保护；`MaxActiveTasks = 15` 限制总量；`Run.IsEnabled` 在有草案时禁用。不足：一次性任务无门闩。
- **建议修复方案**：
  1. 增加 `submitting` 标志：`StartSubmission` 入口置位、`finally` 复位，期间忽略 `Submit`/`Shortcut`；
  2. 或在提交后立即 `Prompt.Clear()`（保留「已取消，可编辑后重新提交」的能力需另行设计）；
  3. `Shortcut` 增加 `e.IsRepeat` 判断，忽略键盘自动重复。
- **建议补充的回归测试**：UI 自动化层面可加「双击提交只产生一条任务」的断言（`tests/ui_login.ps1` 修复后）；单元层面可测 `StartSubmission` 的重入保护。
- **修复可能引入的兼容性风险**：提交后清空输入框会改变「取消后可编辑重试」的现有交互（`MainWindow.xaml.cs:1290` 提示「已取消，可编辑后重新提交」），需保留从任务条目回填 prompt 的能力。

### [P2-009] 删除或清空进行中的任务时，取消请求失败被静默吞掉，记录仍被移除，后端任务可能继续执行

- **优先级**：P2
- **所属模块**：G 桌面端交互逻辑 / C 任务取消
- **可信度**：高
- **验证方式**：静态调用链验证
- **相关文件及准确行号**：
  - `desktop/MainWindow.xaml.cs:1430-1453`：`MenuClearAll`；其中 `:1442` `entry.Dropped = true;`，`:1445` `try { entry.Update(await service.Cancel(entry.Info.Id, lifetime.Token)); } catch { }`（**空 catch**），随后 `entries.Remove(entry)`
  - `desktop/MainWindow.xaml.cs:1455-1470`：`DropEntryAsync`；其中 `:1458` `entry.Dropped = true;`，`:1461` 同样是空 `catch`
  - `desktop/MainWindow.xaml.cs:1108-1111`：轮询循环末尾对已删除条目的取消同样是 `catch { }`
  - 对照：`desktop/MainWindow.xaml.cs:1292-1302`：`StopJob`（手动取消）会弹窗「未能确认取消，请重试。」
- **涉及的类和函数**：`MenuDelete`、`MenuClearAll`、`DropEntryAsync`、`StopJob`、`service.Cancel`
- **触发条件**：任务仍在进行时用户执行「删除」或「清空全部」，而 `DELETE /jobs/{id}` 因后端繁忙、网络抖动或服务重启而失败。
- **实际行为**：条目被标记 `Dropped` 并从列表移除，用户看到「已删除」，但后端任务可能仍在运行并继续消耗模型额度；用户没有任何提示，也失去了从界面再次取消的入口（条目已消失）。与 `StopJob` 的明确提示形成不一致。
- **预期行为**：取消失败时应提示用户并保留条目（或至少提供「重试取消」入口），不应静默移除。
- **根本原因**：删除路径把「取消」当作尽力而为的副作用，并用空 `catch` 吞掉所有异常；`entry.Dropped = true` 在取消请求之前就已置位，使界面无法回退。
- **影响范围**：模型费用与并发名额占用；用户对「已删除」的误解；后端任务槽位（最多 3 并发 + 12 排队）。
- **复现或验证步骤**：
  1. 提交一个长任务，在后端 `DELETE /jobs/{id}` 上制造失败（例如临时让后端返回 500 或断开连接）；
  2. 在列表中删除该任务 → 条目消失、无任何提示；
  3. 恢复后端后 `GET /jobs/{id}` 仍可见 `running`。
- **已有保护措施及其不足**：`StopJob` 路径有明确提示；轮询循环在连续 3 次失败后也会尝试取消。不足：删除/清空路径无提示、无重试入口。
- **建议修复方案**：
  1. 取消失败时保留条目并提示「未能确认取消，任务可能仍在后台运行」，提供「重试取消」；
  2. 或先取消成功再移除条目（删除前确认取消结果）；
  3. 统一 `catch` 处理：区分 `OperationCanceledException`（窗口关闭）与真实失败。
- **建议补充的回归测试**：UI 自动化中断开后端再删除任务 → 断言出现提示且条目保留；`StopJob` 与删除路径的提示文案一致性检查。
- **修复可能引入的兼容性风险**：「先取消成功再移除」会让删除操作在网络异常时卡住，需要超时与「强制移除」兜底。

### [P2-010] 共享平台启动扫描把瞬时 I/O 错误当成资源损坏，永久删除健康资源

- **优先级**：P2
- **所属模块**：F 共享平台 / H 数据可靠性
- **可信度**：高
- **验证方式**：运行验证（子代理在隔离目录注入 `PermissionError` 后重新 `load()`，健康资源对被删除）
- **相关文件及准确行号**：
  - `backend/sharing.py:501-518`：`SharingService.load`（`:507-509` 链接检查；`:515` `self.ready = True`）
  - `backend/sharing.py:524-547`：`_scan_resources`（`:538-543` `if resource is None: for path in files.values(): self._discard(path)`）
  - `backend/sharing.py:549-564`：`_load_resource`（`:562-563` `except (OSError, ValueError, TypeError, OverflowError): return None`，把 I/O 错误与校验失败合并为 `None`）
  - `backend/sharing.py:566-568`：`_discard` → `_remove_entry`（`backend/sharing.py:351-373`，会清除只读属性后强制删除）
  - 契约：`docs/sharing-api.md:152`（「健康资源保留……单个文件损坏不影响应用启动与其他资源」）
- **涉及的类和函数**：`SharingService.load`、`_scan_resources`、`_load_resource`、`_discard`、`_remove_entry`
- **触发条件**：后端启动执行 `load()` 时，某个健康资源对的 `stat()`/`read_bytes()` 抛出 `OSError`。在 Windows 上，杀毒软件、备份/同步工具、索引器短暂独占文件，或 ACL 暂时不可读，都可能造成瞬时 `PermissionError`。**不需要文件真的损坏。**
- **实际行为**：该资源被判为「损坏」，`.json` 与 `.bin` 两个文件被删除，其他资源正常加载，`ready=True`，共享功能可用但该资源**永久消失**（无法恢复，用户也无从得知）。若发生系统性读错误（整盘抖动），可能批量删除多个健康资源。
- **预期行为**：瞬时/权限类 I/O 失败不应判定为内容损坏；应保留文件、把共享存储视为暂时不可用（503）或跳过该条等待重试；只有「已读取并验证为非法/缺配对/大小或哈希不符」才应删除。
- **根本原因**：`_load_resource` 用同一个 `None` 表示「校验失败（应清理）」与「I/O 不可读（不应清理）」，调用方无法区分；`load()` 顶层的 `except OSError` 只能捕获目录枚举等外层错误，单文件 `OSError` 已被吞掉。
- **影响范围**：本机已发布的共享资源（`%LOCALAPPDATA%\FinEduApp\sharing\resources`）；教师发布的备课资料可能无提示丢失。
- **复现或验证步骤**：
  1. 在隔离根创建 `SharingService` 并 `load()`，`publish_resource` 写入一个健康资源对；
  2. monkeypatch `Path.read_bytes`，仅当路径为该资源 `.bin` 时抛 `PermissionError`；
  3. 新建 `SharingService(root)` 并 `load()`，恢复 patch；
  4. 观察 `ready=True`、`resources` 为空、`.json`/`.bin` 均已被删除。
- **已有保护措施及其不足**：`load()` 顶层 `except OSError` 保证存储不可用时应用仍能启动；`_remove_entry` 不跟随链接并会清除只读属性；现有测试覆盖「真损坏/孤立/未知/只读残留」清理。不足：单文件 `OSError` 在到达顶层前已被转成 `None`，保护不生效；没有「瞬时 I/O 错误」的回归测试。
- **建议修复方案**：
  1. `_load_resource` 区分返回：`OK` / `CORRUPT`（可删除）/ `UNREADABLE`（保留文件）；
  2. `UNREADABLE` 时保留磁盘文件，可选择「整个共享存储 503」或「跳过该条但保留文件」，并在日志中记录；
  3. 对 `FileNotFoundError` 区分「扫描后确实缺配对」与「读取竞态」，避免删除仍存在的另一侧健康文件。
- **建议补充的回归测试**：健康资源对 → patch `Path.stat`/`Path.read_bytes` 对 `.bin` 与 `.json` 分别抛 `PermissionError` → 重启 `load()` → 断言两个文件仍在、服务 503 或跳过该条；解除故障后再次 `load()` → 资源可列出且下载字节一致；保留现有「真损坏仍被清理」的测试。
- **修复可能引入的兼容性风险**：若选择「单个不可读文件 → 整体 503」，一个被锁定的文件会暂时阻断全部共享路由，与「单文件损坏不影响其他资源」的可用性目标存在取舍，需在文档中明确。

### [P2-011] 共享平台运行期不复查链接：`sharing` 根或 `resources` 被替换为符号链接/目录联接后，会在数据根之外读写与删除文件

- **优先级**：P2
- **所属模块**：F 共享平台 / H 数据可靠性
- **可信度**：高
- **验证方式**：运行验证（子代理在隔离目录把 `resources` 替换为目录联接后，`publish_resource`/`read_resource` 仍成功且作用于外部目录）+ 静态调用链验证
- **相关文件及准确行号**：
  - `backend/sharing.py:507-509`：链接检查**仅**在 `load()` 中执行一次（`if _is_link(self.root) or _is_link(self.resources_dir): return`）
  - `backend/sharing.py:572-598`：`prepare_upload`/`write_part`/`read_part`/`drop_upload` 直接使用 `self.tmp_dir`
  - `backend/sharing.py:624-651`：`publish_resource`/`read_resource` 直接使用 `self.resources_dir`
  - `backend/sharing.py:653-669`：`unlink_resource`/`forget_resource`（`unlink_resource` 先 `metadata.unlink()`，会删除链接指向的外部文件）
  - `backend/sharing.py:318-323`：`_is_link`（`is_symlink()` 或 `is_junction()`，`OSError` 时视为链接）
  - 契约：`docs/sharing-api.md:124`、`:135`、`:156`（「符号链接/目录联接不被跟随或改动」，六条路由应返回 503）
  - 现有测试仅覆盖启动前已存在的链接：`tests/test_sharing_persistence.py:1171-1258`
- **涉及的类和函数**：`SharingService.load`、`_is_link`、`publish_resource`、`read_resource`、`unlink_resource`、`forget_resource`、`prepare_upload`、`write_part`、`drop_upload`；六条共享路由
- **触发条件**：后端已成功启动（`ready=True`）后，`resources`、`tmp` 或 `sharing` 根被替换为目录联接/符号链接。触发者可能是用户手工操作、备份/同步工具、外部脚本或同用户下的其他进程。不需要重启后端。
- **实际行为**：所有运行期存储方法直接拼路径并读写，不复查 `_is_link`，`ready` 保持 `True`，六条路由都不会返回 503。**已实测**：`publish_resource` 把新 `.json`/`.bin` 写入外部目录；`read_resource` 能读取外部目录中与内存资源**大小且 SHA-256 匹配**的同名 `.bin`（`read_resource` 会校验大小与哈希，因此只有匹配时才返回外部字节）。**静态推断（未实测）**：`unlink_resource`/`forget_resource` 直接对 `self.resources_dir / f'{id}.json'` 调用 `unlink()`，在 `resources` 为链接时会删除外部目录中的同名文件。
- **预期行为**：按契约，存储根或 `resources` 为链接时，六条路由在身份校验后应返回 503「共享文件暂时不可用，请稍后重试。」，不跟随、不改动外部目标；恢复真实目录后重试成功。
- **根本原因**：链接检查是启动期一次性动作，`ready` 是一次性布尔值，运行期没有重校验；`_remove_entry` 虽有防跟随逻辑，但正常读写路径（`publish_resource`/`read_resource`/`unlink_resource`/`prepare_upload`）没有同类检查。
- **影响范围**：破坏存储根隔离，可能读写或删除应用数据目录之外的文件；契约承诺的 503 与「不跟随链接」在运行期失效。
- **复现或验证步骤**：
  1. 隔离根创建 `SharingService` 并 `load()`（`ready=True`），发布一个资源；
  2. 把 `resources` 重命名为 `resources-old`，在外部目录创建指向原位置的目录联接；
  3. 调用 `publish_resource` → 新 `.json`/`.bin` 落在外部目录（已实测）；在外部目录放入与内存资源 id 同名且大小/哈希匹配的 `.bin` → `read_resource` 返回外部字节（已实测）；`unlink_resource` 删除外部同名文件为静态推断，未实测。
- **已有保护措施及其不足**：启动期检查（`load()`）与 `_remove_entry` 的防跟随逻辑有效；现有测试覆盖启动前链接。不足：运行期无复查；`tmp` 目录在 `load()` 中也未做 `_is_link` 检查（启动时会被 `_remove_entry` 移除链接本身）。
- **建议修复方案**：在每个共享操作进入磁盘读写前（持 `service.lock` 内）统一校验 `root`/`resources_dir`/`tmp_dir` 是否为链接且解析后路径仍位于 `root` 内；发现链接时不写入/不删除外部目标，返回 503；链接移除后下一次请求可恢复（不要把 `ready` 永久置为 `False`，以符合 `docs:135`「恢复存储后重试成功」）。需覆盖 Windows junction、目录符号链接、文件符号链接与父目录链接。
- **建议补充的回归测试**：健康启动并发布资源 → 把 `resources` 换成 junction（保留外部 sentinel 快照）→ 六条路由均 503 且外部快照不变 → 移除 junction 后重试成功；对 `sharing` 根与 `tmp` 各做一次；另加「运行期把 `.bin` 换成指向外部文件的符号链接」的用例。
- **修复可能引入的兼容性风险**：每请求增加少量 `lstat`/路径解析开销；需确认 `is_junction()`/`is_symlink()` 不会对 OneDrive 占位符等重解析点误报；「恢复后无需重启即可重试」的设计必须与 `ready` 语义一起调整。

### [P3-015] 共享平台大文件的读盘、SHA-256、ZIP 解析与 `fsync` 在事件循环线程持全局锁同步执行，阻塞全部 API

- **优先级**：P3
- **所属模块**：F 共享平台 / I 性能与资源消耗
- **可信度**：高
- **验证方式**：运行验证（子代理事件循环心跳基准：20 MiB 下载最大停顿 46.5 ms、完整发布 121.6 ms；现有测试已出现 `asyncio` slow callback 警告 0.123 s）+ 静态调用链验证
- **相关文件及准确行号**：
  - `backend/sharing.py:584-614`：`write_part`/`read_part`/`assemble_parts`（同步读写最多 20 MiB）
  - `backend/sharing.py:624-651`：`publish_resource`（两次 `_atomic_write(durable=True)` + `os.fsync`）、`read_resource`（读 20 MiB + SHA-256）
  - `backend/sharing.py:887-932`：`upload_part` 在 `service.lock` 内同步写分片
  - `backend/sharing.py:934-990`：`complete_upload` 在锁内同步组装、哈希、`_valid_content`（ZIP 解析）、发布
  - `backend/sharing.py:992-1010`：`download_resource` 在锁内同步重读 + 哈希
  - `backend/sharing.py:673-678`：`cleanup`（同步递归删除）
  - 对照：`backend/api.py:92-98`（启动期 `sharing.load` 使用线程池）
  - 客户端超时：`desktop/Backend.cs:67-68`（`HttpClient.Timeout = 12 s`）
  - 轮询失败 3 次即取消任务：`desktop/MainWindow.xaml.cs:1096-1103`
- **涉及的类和函数**：`SharingService.write_part`/`read_part`/`assemble_parts`/`publish_resource`/`read_resource`/`cleanup`、`_atomic_write`、`_valid_content`/`_valid_office`；路由 `upload_part`/`complete_upload`/`download_resource`/`withdraw_resource`
- **触发条件**：正常使用中上传或下载接近上限（20 MiB）的文件，或清理大量临时分片；期间有其他 API 请求并发到达（任务轮询、状态查询、共享列表等）。
- **实际行为**：同步磁盘与 CPU 工作直接写在 `async def` 路由内，且全程持有进程内全局 `service.lock`；单事件循环线程被占住，其他路由的协程无法运行。实测（本机快速存储）：20 MiB 下载导致事件循环最大停顿约 46.5 ms，完整 `complete` 发布约 121.6 ms（空闲底噪约 16 ms）；现有 `test_max_size_publish_and_download` 已触发 `asyncio` slow callback 警告（0.123 s）。在慢盘、被杀毒扫描阻塞或 `fsync` 抖动时，停顿可放大到秒级。
- **预期行为**：大文件读盘、哈希、ZIP 解析、写入/`fsync` 等阻塞操作不应占用事件循环线程；其他路由应保持可响应。
- **根本原因**：仅启动期 `load` 通过 `run_in_executor` 执行；所有运行期共享路由把同步磁盘/CPU 工作直接写在异步函数中，并用全局 `asyncio.Lock` 串行化全部共享操作。
- **影响范围**：服务响应延迟；上传/下载 20 MiB 时所有其他 API（登录状态、任务轮询、共享列表）被延迟 50–120 ms 起；**若停顿超过约 2 秒**（连续 3 次 750 ms 轮询失败），桌面端会判定任务不可观测并**取消正在运行的任务**（`MainWindow.xaml.cs:1096-1103`），同时可能触发客户端 12 秒响应头超时。不影响数据正确性。
- **复现或验证步骤**：
  1. 隔离根发布一个 20 MiB 资源，用最小 FastAPI app 挂载 `add_sharing_routes`；
  2. 启动每 1 ms 让出事件的 ticker 任务记录间隔；发起 `GET /sharing/v1/resources/{id}/content` 与完整 `complete` 上传；
  3. 观察最大间隔（46.5 ms / 121.6 ms）与现有测试的 slow callback 警告。
- **已有保护措施及其不足**：`service.lock` 保证共享状态串行；启动期 `load` 用线程池；客户端有 12/60 秒超时；功能测试覆盖结果正确性。不足：锁只保护共享路由，无法阻止事件循环被同步工作占住；没有并发响应性或慢盘故障注入测试。
- **建议修复方案**：
  1. 用专用 `ThreadPoolExecutor`/`asyncio.to_thread` 执行分片读写、组装、SHA-256、`_valid_office`、`_atomic_write`/`fsync` 与 `cleanup`；
  2. 重新设计锁粒度：`service.lock` 只保护票据/资源字典与提交状态，磁盘 I/O 在锁外执行，并在提交前重新校验（资源仍存在、未撤回、票据未过期/未撤销、代次号匹配）；
  3. `download_resource` 读盘/哈希移出事件循环后仍需拿快照数据返回，防止与撤回竞态。
- **建议补充的回归测试**：monkeypatch `Path.read_bytes`/`_atomic_write` 增加可控 `time.sleep(0.2)`，同时并发 `GET /status`，断言事件循环心跳最大间隔不与同步 I/O 时长同阶；功能回归覆盖 `complete` 与 `withdraw` 竞态、登出/过期清理与上传并发、同票据重试幂等、撤回后不可下载。
- **修复可能引入的兼容性风险**：把 I/O 移出锁后若缺少提交前重校验，会引入「读取中撤回/过期/发布覆盖/重复发布」等竞态，必须设计状态机或代次号；线程池并发写同一票据目录需保持每票据串行；错误到 HTTP 状态码的映射必须保持不变以免影响桌面端。

### [P2-013] `tests/ui_login.ps1` 默认流程仍断言已下线的「共享服务尚未接入」，导致文档记载的 UI 冒烟回归必然失败

- **优先级**：P2
- **所属模块**：J 测试与工程质量
- **可信度**：高
- **验证方式**：静态调用链验证（未执行脚本，见「验证限制」）
- **相关文件及准确行号**：
  - `tests/ui_login.ps1:604-606`：`Click SharingButton` → `$null = Wait-For { (Find-Control ShareEmpty).Current.Name -eq '共享服务尚未接入' } 'sharing not installed'` → `if ((Find-Control ShareNew).Current.IsEnabled) { throw 'Posting available without a sharing server.' }`
  - `backend/api.py:148`：`add_sharing_routes(api, auth, bearer, sharing)`（共享路由已无条件挂载）
  - `backend/sharing.py:782-783`：`GET /sharing/v1/resources` → 空库返回 200 `{"items":[],"nextCursor":null}`
  - `desktop/SharingView.xaml.cs:120-133`：成功加载后 `ShareEmpty.Text = "暂无共享资源"`（或「没有找到匹配的资源」），`ShareNew.IsEnabled = true`
  - `README.md:319`、`:322`：仍把 `tests/ui_login.ps1` 与 `-StudyPreview` 列为回归命令
  - `HANDOVER.md:430`（§9 第 42 条）：已记录「默认流程仍按旧断言检查共享未接入……自 56e2ea1 已过时」，但未修复
- **涉及的类和函数**：`ui_login.ps1` 默认主流程、`SharingView.ReloadList`、`backend.sharing.list_resources`
- **触发条件**：按 README 执行 `powershell -NoProfile -ExecutionPolicy Bypass -File .\tests\ui_login.ps1`（或 `-StudyPreview`/`-UpdatePreviews`，它们都会走到同一段默认流程）。
- **实际行为**：`Wait-For` 等待「共享服务尚未接入」文案，25 秒超时抛错；即使越过该行，`ShareNew.IsEnabled` 现在为 `true` 也会立即抛 `'Posting available without a sharing server.'`。其后的注册后登录、学生工作区/学习记忆、学习教练、学习档案六页签、周报内嵌预览、Word/PPT/Excel 导出、重启持久化、损坏数据库等全部 UI 检查**都无法执行**。
- **预期行为**：默认流程应断言当前已挂载本机共享服务的真实空态（`ShareEmpty` = 「暂无共享资源」、`ShareNew` 可用），随后继续既有检查；或补充真实的本机发布→列表→撤回步骤。
- **根本原因**：共享服务接入并默认挂载 `/sharing/v1` 后，未同步更新 `ui_login.ps1` 默认流程的旧断言；HANDOVER 标为「已知遗留」但未修复，README 仍把它当作正常回归步骤。
- **影响范围**：README 记录的全部非 `-ApprovalPreview`/`-SharingPreview` UI 冒烟验收、预览图重截（`-StudyPreview`/`-UpdatePreviews`）、导出夹具生成验证均不可用；UI 层回归实际处于无人值守状态。
- **复现或验证步骤**：静态对照上述行号即可确认必然失败（无需启动应用）；实际运行会在约 25 秒处超时（未执行，见「验证限制」）。
- **已有保护措施及其不足**：仅 `HANDOVER.md:430` 以文字记录该遗留；README 未提示，命令仍被列为正常回归步骤。
- **建议修复方案**：把 `tests/ui_login.ps1:604-606` 改为当前实现状态断言（空态文案「暂无共享资源」、`ShareNew` 可用），并补充真实本机共享发布→列表→撤回的 UI 步骤；同步更新 `HANDOVER.md:430` 与 README 说明（若仍需覆盖「共享未接入」分支，应使用 `-SharingPreview` 或显式 mock 场景）。
- **建议补充的回归测试**：修复后运行默认 `ui_login.ps1` 与 `-StudyPreview` 各一次；在脚本内新增真实共享空态/发布/撤回断言。
- **修复可能引入的兼容性风险**：若测试环境共享存储不可用（503），脚本应兼容该错误态并给出明确失败信息，避免误判为旧文案问题；改动 UI 文案/控件名时需同步脚本与 HANDOVER §8。

### [P2-014] `tests/approval_mock.py` 的共享夹具路由被 `create_app` 已注册的真实路由遮蔽，`-SharingPreview` 实际不可用

- **优先级**：P2
- **所属模块**：J 测试与工程质量 / F 共享平台
- **可信度**：高
- **验证方式**：运行验证（隔离脚本 `route_shadow.py`，带有效令牌与 `X-FinEdu-Session` 的请求由真实 `list_resources` 处理，夹具未被调用）+ 静态调用链验证
- **相关文件及准确行号**：
  - `tests/approval_mock.py:35-70`：`sharing_fixture(token, vault)`；`:42` `app = create_app(token, vault, httpx.MockTransport(provider))`，`:49` `@app.get("/sharing/v1/resources")`，`:59` `@app.delete("/sharing/v1/resources/{resource_id}", status_code=204)`（在 `create_app` **之后**追加）
  - `backend/api.py:148`：`create_app` 内部已挂载真实共享路由
  - `backend/sharing.py:782`：真实 `GET /sharing/v1/resources`（`list_resources`）先注册
  - `tests/ui_login.ps1:409-451`：`Test-Sharing` 等待 `Download_lesson`/`Withdraw_lesson` 等夹具行
  - `docs/sharing-api.md:137`：声称「`tests/ui_login.ps1 -SharingPreview` 是隔离 UI 演示，仅模拟列表和撤回」
- **涉及的类和函数**：`approval_mock.sharing_fixture`（`browse`/`withdraw`）、Starlette 路由匹配、`SharingView.ReloadList`
- **触发条件**：执行 `powershell -NoProfile -ExecutionPolicy Bypass -File .\tests\ui_login.ps1 -SharingPreview`（`FINEDU_TEST_SHARING=1`）。
- **实际行为**：Starlette 按注册顺序返回第一个完全匹配的路由，`create_app` 注册的真实 `list_resources` 排在夹具之前，因此请求**永远**由真实路由处理：隔离临时共享目录为空库时返回 200 空列表（或存储未就绪时 503），`SharingView` 显示「暂无共享资源」，不显示 `Download_lesson`/`Download_notes`，`Test-Sharing` 在 `Wait-For 'teacher resources'`（`ui_login.ps1:413`）超时失败。隔离验证实测：路由顺序为 `[('list_resources'), ('mock_list')]`，响应 `status=503`、`{"detail":"共享文件暂时不可用，请稍后重试。"}`，`served by the mock fixture: False`。
- **预期行为**：`-SharingPreview` 应展示夹具中的 3 条资源（teacher 拥有 lesson/recall，student 拥有 notes），并验证按角色/`mine` 的显示与撤回。
- **根本原因**：FastAPI/Starlette 不会用同 path+method 的后注册路由覆盖先注册路由；夹具只做了 `@app.get` 追加，没有移除或替换先注册的真实共享路由。
- **影响范围**：共享平台 UI 冒烟必然失败；`docs/sharing-api.md:137` 与 `HANDOVER.md:15` 对「隔离 UI 演示」的描述失真。因该夹具没有被任何 Python unittest 引用，135 项离线测试全部通过，掩盖了该缺陷。
- **复现或验证步骤**：
  1. 在隔离目录运行 `route_shadow.py`：`create_app` 后追加同名 mock 路由，打印路由顺序；
  2. 携带有效 `X-FinEdu-Auth` 与 `X-FinEdu-Session` 请求 `GET /sharing/v1/resources`；
  3. 观察响应来自真实路由（空列表或 503），夹具的 `handler` 字段不存在。
- **已有保护措施及其不足**：夹具的静态代码看起来正确（响应结构、字段、按角色过滤），但从未真正被调用；无任何测试断言夹具路由被命中。
- **建议修复方案**（任选其一）：
  1. 在 `sharing_fixture` 中先从 `app.router.routes` 移除已挂载的 `/sharing/v1` 路由再注册夹具路由；
  2. 为 `create_app` 增加仅测试可用的路由装配钩子/参数，让 `approval_mock` 传入自定义 sharing 路由，不改变生产默认行为；
  3. 用一个独立的最小 FastAPI app 装配认证 + mock 共享路由（需保持与真实客户端路径兼容）。
  同时补充一个最小单元测试断言夹具路由确实被命中。
- **建议补充的回归测试**：纯 ASGI 断言 `GET /sharing/v1/resources` 返回 3 条夹具行、`DELETE /sharing/v1/resources/{id}` 按角色返回 204/403；`FINEDU_TEST_SHARING=1` 时 `server.create_app` 确实是 `sharing_fixture`。
- **修复可能引入的兼容性风险**：移除路由可能影响其它已挂载路由的顺序，应仅在测试夹具内进行；需保证 `X-FinEdu-Auth` 与 fixture 的 `Auth` 实例一致（当前通过 `patch("backend.api.Auth")` 已满足）。

## P3 低优先级

### [P3-001] 切换账户不注销旧令牌：旧账户的上下文、已解密密钥、在途任务与上传票据继续存活

- **优先级**：P3
- **所属模块**：B 账户、登录与数据隔离
- **可信度**：高
- **验证方式**：静态调用链验证
- **相关文件及准确行号**：`backend/accounts.py:287-318`（`login` 只调用 `_issue` 新增令牌；`logout` 只删除传入令牌；`:313-318` `_issue` 在超过 `MAX_TOKENS` 时淘汰最旧令牌）；`backend/api.py:209-217`（`drop_context`/`prune_contexts` 仅清理**无有效令牌**的账户）；`backend/api.py:272-277`（`logout` 会 `sharing.revoke_session` + `auth.logout` + `prune_contexts`）；`desktop/MainWindow.xaml.cs:601-641`（`OpenAccount` 切换账户时不调用 `LogoutAsync`）；`desktop/Backend.cs:202-206`（`Logout` 仅在用户点击「退出登录」时调用）
- **涉及的类和函数**：`Auth.login`/`_issue`/`logout`、`prune_contexts`/`drop_context`、`MainWindow.OpenAccount`、`Backend.Logout`/`Stop`
- **触发条件**：用户通过左下角账户按钮切换到另一个账户（不点「退出登录」）。
- **实际行为**：旧令牌仍留在 `auth.tokens` 中并继续有效；旧账户的 `AccountContext`（含已解密的 DeepSeek 密钥与工作区句柄）因 `prune_contexts` 判定「仍有有效令牌」而保留；旧账户的在途任务继续执行并消耗模型额度；旧上传票据绑定旧令牌摘要，继续占用该用户的 32 个/128 MiB 配额直到 30 分钟过期或令牌被淘汰（淘汰时也不会调用 `sharing.revoke_session`）。
- **预期行为**：切换账户应等价于结束旧会话（撤销旧令牌、取消旧任务、清理票据），或至少在切换时明确提示旧任务会继续运行。
- **根本原因**：`_issue` 只新增不撤销；客户端切换账户只替换请求头；`prune_contexts` 以「是否有有效令牌」而非「是否仍是当前会话」为清理依据。
- **影响范围**：模型额度与并发名额占用；内存中同时保留两个账户的已解密密钥；旧令牌在本机进程内仍可调用受保护 API。**跨账户数据隔离未被突破**（每个请求仍按令牌解析 `owner`），因此不构成越权。
- **复现或验证步骤**：以账户 A 登录并提交一个长任务 → 切换到账户 B → 观察 A 的任务仍在后端运行、`GET /jobs/{id}`（用 A 的令牌）仍返回 `running`；A 的上传票据在 B 登录后仍占用配额。
- **已有保护措施及其不足**：登出路径完整（撤销令牌、清理票据、取消任务）；`OpenAccount` 会先关闭共享页并取消其请求；票据绑定 `owner+space+token_digest`，新令牌访问旧票据返回 404。不足：切换路径不撤销旧令牌；`MAX_TOKENS` 淘汰不清理票据。
- **建议修复方案**：`OpenAccount` 在切换前对旧令牌调用 `DELETE /auth/logout`（或服务端在 `/auth/login` 成功时撤销该账户的上一个令牌）；或在切换时提示「旧账户的在途任务将继续运行」。同时让令牌淘汰路径也调用 `sharing.revoke_session`。
- **建议补充的回归测试**：`test_switching_account_revokes_previous_token`（A 登录 → B 登录 → A 的令牌返回 401）；`test_token_eviction_clears_upload_tickets`。
- **修复可能引入的兼容性风险**：若在登录时自动撤销旧令牌，「同一账户多开窗口/多进程」的场景会失效（当前 `README` 说明只支持单后端进程）；需要明确多窗口是否受支持。

### [P3-002] 后端未限制教师专属模式：学生可通过本机 API 提交 `tutor`/`lesson` 并写入学习记忆

- **优先级**：P3
- **所属模块**：B 角色权限 / C 模型调度
- **可信度**：高
- **验证方式**：静态调用链验证 + 现有测试佐证（`tests/test_workspace.py:120`、`tests/test_memory.py:418` 以 `student` 身份提交 `mode='tutor'` 并断言记忆注入与记录）
- **相关文件及准确行号**：`backend/api.py:379-384`（仅校验 `coach` 需学生工作区、`coach` 需 `confirmSend`、`lesson+workflow` 需 `teacher`；**未**限制 `tutor`/`lesson` 本身）；`backend/agent.py:367-369`、`:386`、`:423`（`mode in ('tutor','quiz')` 时注入并记录学习记忆）；`desktop/MainWindow.xaml.cs:115-117`（`tutor`/`lesson` 标记 `TeacherOnly: true`）、`:387`（`CanShow` 按角色隐藏）；`README.md:40-41`（教师/学生可用模式表）
- **涉及的类和函数**：`submit`、`Submission.validate_mode_options`、`Scheduler._run`、`MainWindow.CanShow`
- **触发条件**：学生账户直接调用 `POST /jobs` 并传入 `mode="tutor"` 或 `mode="lesson"`（绕过桌面 UI 的模式栏）。
- **实际行为**：请求被接受并正常执行；`tutor` 模式会注入该学生的学习记忆并把模型返回的 `FINEDU_MEMORY` 条目写入记忆库（学生本无该入口）；`lesson`（不带 `workflow`）同样可执行。
- **预期行为**：教师专属模式应由后端拒绝（403），与 UI 的 `TeacherOnly` 一致；或明确文档化「`tutor` 对学生开放」。
- **根本原因**：权限边界只做在桌面 UI 层，后端 `submit` 只对 `coach`/`lesson+workflow` 做了角色校验。
- **影响范围**：学生可通过本机回环接口使用教师提示词与记忆注入路径；不涉及跨账户数据，也不涉及密钥（本机回环 + 登录令牌 + `X-FinEdu-Session` 保护），风险有限。
- **复现或验证步骤**：以 `student` 令牌 `POST /jobs {"mode":"tutor", ...}`（需已配置密钥与可用模型）→ 202 并正常生成；`GET /workspace/memories` 可见新增的「模型记忆」条目。
- **已有保护措施及其不足**：中间件校验 `X-FinEdu-Session` + 账户令牌 + 拒绝 `Origin`；UI 层按角色隐藏模式；`lesson+workflow` 已限制为教师。不足：`tutor`/`lesson` 本身无角色校验，且现有测试固化了「学生可用 `tutor`」的行为。
- **建议修复方案**：在 `submit` 增加 `if data.mode in ('tutor','lesson') and owner != 'teacher': raise HTTPException(403, ...)`，并同步调整 `tests/test_workspace.py`/`tests/test_memory.py` 中以 `student` 跑 `tutor` 的用例（改用 `quiz`）；若决定保留现状，则在 README 中明确说明。
- **建议补充的回归测试**：`student` + `tutor` → 403；`student` + `lesson` → 403；`teacher` + `tutor`/`lesson` → 202；`student` + `quiz`/`review`/`coach` 保持可用。
- **修复可能引入的兼容性风险**：会改变现有 API 行为并影响既有测试与可能的外部脚本；需确认是否有历史脚本依赖学生 `tutor`。

### [P3-003] 删除记忆失败时丢弃服务端错误详情（404/422/503 不区分）

- **优先级**：P3
- **所属模块**：G 桌面端交互 / E 学习记忆
- **可信度**：高
- **验证方式**：静态调用链验证
- **相关文件及准确行号**：`desktop/StudentWorkspace.xaml.cs:385-409`（`DeleteMemory`；`catch (Exception) when (version == session && !token.IsCancellationRequested)` 分支只调用 `SetMemoryStatus(MemoryDeleteError)`，随后 `ReloadMemoriesAsync`）；`backend/api.py:351-361`（`remove_memory`：404「未找到这条记忆，可能已删除。」/422 其他参数错误/503「学习记忆删除失败，请检查本地数据。」）
- **涉及的类和函数**：`StudentWorkspace.DeleteMemory`、`SetMemoryStatus`、`Backend.DeleteMemory`、`api.remove_memory`
- **触发条件**：删除记忆时服务端返回 404（已被删除）、422（参数问题）或 503（存储故障）。
- **实际行为**：三种情况都显示同一条固定文案（`MemoryDeleteError`），用户无法判断是「已经删掉了」还是「本地数据坏了」；同时界面会重新加载列表。
- **预期行为**：按错误类型给出可区分的提示（404 可视为成功并提示「已删除」，503 应提示检查本地数据）。
- **根本原因**：客户端用 `catch (Exception)` 统一处理，未读取 `ServiceError.Message`。
- **影响范围**：仅提示准确性与用户判断；不影响数据。
- **复现或验证步骤**：删除一条已被删除的记忆 → 提示「未能删除」而非「已删除」；破坏存储后删除 → 同样提示。
- **已有保护措施及其不足**：`ServiceError` 已携带服务端 `detail` 文案（`Backend.cs:249-262`）；`reloadMemories` 保证列表与后端一致。不足：客户端未使用服务端文案。
- **建议修复方案**：在 `DeleteMemory` 中区分 `ServiceError`（显示 `ex.Message`，404 视为成功）与其它异常（显示通用文案）。
- **建议补充的回归测试**：UI 层可加「删除已不存在条目提示已删除」的断言。
- **修复可能引入的兼容性风险**：无。

### [P3-004] 交付包生成在 UI 线程同步执行，练习生成完成时会阻塞界面

- **优先级**：P3
- **所属模块**：G 桌面端交互 / I 性能
- **可信度**：高
- **验证方式**：静态调用链验证
- **相关文件及准确行号**：`desktop/MainWindow.xaml.cs:1328-1339`（`EnsureDelivery` 同步调用 `DeliveryBuilder.Build(entry.Prompt, entry.Info.Answer, entry.Info.Id, service.AccountRoot)`，异常时 `entry.Delivery = new DeliveryPackage { Error = "文件交付生成失败：" + ex.Message }`）；`desktop/MainWindow.xaml.cs:1145`、`:1194`（`ApplyUpdate`/`SelectJob` 中调用）；`desktop/Delivery.cs:34-110`（`DeliveryBuilder.Build` 生成 md/docx/png）；`desktop/WorksheetDocx.cs`、`desktop/PngDocumentRenderer`（重活）
- **涉及的类和函数**：`MainWindow.EnsureDelivery`、`DeliveryBuilder.Build`、`WorksheetDocx.Build`、`PngDocumentRenderer.RenderPage`
- **触发条件**：练习生成（`quiz`）任务完成，或用户选中一条已完成的一次性任务。
- **实际行为**：Markdown/Word/PNG 三类文件在 UI 线程同步生成（含 PNG 渲染与最多 20 页分页），期间界面无响应；失败时直接把原始异常文本拼进 `DeliveryError`。
- **预期行为**：交付生成应异步执行（`Task.Run` + 取消令牌），界面保持可交互。
- **根本原因**：`EnsureDelivery` 是同步方法，被 `ApplyUpdate`/`SelectJob` 直接调用。
- **影响范围**：界面卡顿（长答案 + 多页 PNG 时可能数秒）；不影响数据正确性。
- **复现或验证步骤**：提交一个长答案的练习生成任务 → 完成后界面短暂无响应，`DeliveryPanel` 出现后恢复。
- **已有保护措施及其不足**：`entry.Delivery != null` 保证只生成一次；异常被捕获并显示为 `DeliveryError`。不足：同步执行、无进度、无取消。
- **建议修复方案**：改为 `async` + `Task.Run(() => DeliveryBuilder.Build(...), ct)`，完成后回到 UI 线程更新 `Delivery`；为每个 `Entry` 记录 `CancellationTokenSource`，条目被删除时取消。
- **建议补充的回归测试**：`DeliveryBuilder.Build` 的离线单元测试（md/docx/png 数量与命名、失败回退）。
- **修复可能引入的兼容性风险**：异步化后需处理「条目已删除/已切换账户」的竞态（现有 `Owns(entry)` 守卫可复用）。

### [P3-005] 后端子进程退出在 UI 线程同步等待（最长约 2.5 秒）

- **优先级**：P3
- **所属模块**：G 桌面端生命周期
- **可信度**：高
- **验证方式**：静态调用链验证
- **相关文件及准确行号**：`desktop/Backend.cs:272-288`（`StopChild(int graceMs)`：关闭 stdin → `WaitForExit(graceMs)` → 超时则 `Kill(entireProcessTree: true)` + `WaitForExit(1000)`）；调用点：`desktop/Backend.cs:135`（启动失败清理）、`:299`（`Stop()`）、`:307`（`Dispose()`）；`desktop/MainWindow.xaml.cs:668`（`LogoutAsync` 中 `service.Stop()`，在 UI 线程）
- **涉及的类和函数**：`Backend.StopChild`、`Backend.Stop`、`Backend.Dispose`、`MainWindow.LogoutAsync`
- **触发条件**：退出登录、关闭应用窗口，或后端启动失败时。
- **实际行为**：UI 线程被同步阻塞，最坏约 1.5 s（优雅退出）+ 1 s（强制终止后等待）≈ 2.5 s；期间界面无响应。
- **预期行为**：退出流程应异步等待或放到后台线程，界面保持可交互（可显示「正在退出…」）。
- **根本原因**：`StopChild` 是同步方法，且在 UI 线程直接调用。
- **影响范围**：退出登录与关闭窗口时的卡顿；不影响数据。
- **复现或验证步骤**：让后端忽略 stdin EOF（例如在调试器中挂起）→ 退出登录 → 界面冻结约 2.5 秒。
- **已有保护措施及其不足**：先关闭 stdin 再等待，正常情况下后端会立即退出；`catch { }` 保证不抛异常。不足：同步阻塞、无进度反馈。
- **建议修复方案**：`StopChildAsync` 使用 `process.WaitForExitAsync(ct)`；窗口关闭时用 `async void Closing` + `e.Cancel` 延迟关闭。
- **建议补充的回归测试**：无（生命周期行为），可由 UI 冒烟覆盖。
- **修复可能引入的兼容性风险**：异步关闭需要处理「用户在等待期间再次操作」的竞态。

### [P3-006] 错误提示未区分网络、服务与本地存储问题，且多处直接展示原始异常文本

- **优先级**：P3
- **所属模块**：G 桌面端交互
- **可信度**：高
- **验证方式**：静态调用链验证
- **相关文件及准确行号**：`desktop/MainWindow.xaml.cs:334`、`:553`、`:639`、`:1104`、`:1116`（`ex is ServiceError ? ex.Message : "……"` 模式：非 `ServiceError` 一律给出通用文案）；`desktop/MainWindow.xaml.cs:872`、`:1338`、`:1352`、`:1362`（直接拼接 `ex.Message`，如「无法打开学习档案：{ex.Message}」「文件交付生成失败：{ex.Message}」「无法打开文件：{ex.Message}」「无法打开文件夹：{ex.Message}」）；`desktop/Backend.cs:236-262`（`Send<T>`：非 2xx → `ServiceError(服务端 detail)`；网络异常如 `HttpRequestException`/`TaskCanceledException` 原样抛出）
- **涉及的类和函数**：`Backend.Send`、`MainWindow` 各 `catch` 分支、`StudyArchiveView` 打开档案、`DeliveryBuilder` 错误路径
- **触发条件**：网络断开、后端未启动、超时、本地文件被占用或权限不足等异常场景。
- **实际行为**：网络/服务类问题显示「无法提交任务，请检查本地服务。」等通用文案（未提示检查网络或重试）；文件与档案类问题直接把 .NET 原始异常文本展示给用户（可能是英文或含本地路径），既不友好也可能暴露本机路径。
- **预期行为**：按「网络 / 服务 / 本地存储 / 权限」分类给出可操作的中文提示；不向用户展示原始异常文本与本机路径。
- **根本原因**：缺少统一的错误分类层，`catch` 分支各自决定文案。
- **影响范围**：用户排障效率；错误提示中可能包含本机路径。
- **复现或验证步骤**：断开后端后提交任务 → 「无法提交任务，请检查本地服务。」；删除 `learning.sqlite3` 后打开学习档案 → 弹窗显示原始异常文本。
- **已有保护措施及其不足**：服务端错误统一返回固定中文 `detail`（不会泄漏内部信息）；`ServiceError` 与 `AuthRequired` 已区分登录失效。不足：客户端未分类、未包装原始异常。
- **建议修复方案**：引入 `UserFacingError` 映射层（`HttpRequestException` → 网络、`TaskCanceledException` → 超时、`IOException`/`UnauthorizedAccessException` → 本地存储/权限），各 `catch` 只显示映射后的文案；`ex.Message` 仅写入日志。
- **建议补充的回归测试**：错误映射的单元测试（每种异常 → 期望文案）。
- **修复可能引入的兼容性风险**：文案变化会影响 UI 自动化脚本中的断言（如 `ui_login.ps1` 里的错误文本匹配）。

### [P3-007] `SettingsWindow` 从不设置 `DialogResult`，`OpenSettings` 的 `Changed` 分支成为死代码

- **优先级**：P3
- **所属模块**：G 桌面端交互 / 可维护性
- **可信度**：高
- **验证方式**：静态调用链验证（全仓库仅 `LoginWindow.xaml.cs:154`、`:223` 与 `RenameWindow.xaml.cs:25` 设置 `DialogResult`）
- **相关文件及准确行号**：`desktop/MainWindow.xaml.cs:678-687`（`OpenSettings`：`if (dialog.ShowDialog() == true && dialog.Changed) { status = dialog.Current; await ShowStatusAsync(); }`）；`desktop/SettingsWindow.xaml.cs`（无任何 `DialogResult` 赋值；`:59` `view.StatusChanged += status => Current = status;`）；`desktop/KeySettings.xaml.cs:36-47`（`ReloadState` 触发 `StatusChanged`）
- **涉及的类和函数**：`MainWindow.OpenSettings`、`SettingsWindow`、`KeySettings.ReloadState`
- **触发条件**：打开设置窗口，点击「重新检查」刷新密钥状态后关闭窗口。
- **实际行为**：`ShowDialog()` 恒返回 `false`，`Changed` 分支永不执行，主窗口的 `status` 不刷新。**实际影响有限**：设置页是只读的（密钥只能来自环境变量与账户 DPAPI 密文，`KeySettings` 明确说明「请设置环境变量后重新登录」），所以用户通常必须重新登录才能让配置生效。
- **预期行为**：要么让 `SettingsWindow` 在关闭时设置 `DialogResult = true`，要么删除这段死代码并明确「设置页不改变主窗口状态」。
- **根本原因**：窗口未实现 `DialogResult` 约定，调用方却按约定写了分支。
- **影响范围**：设置页刷新后的状态不同步；死代码影响可维护性。
- **复现或验证步骤**：打开设置 → 点击「重新检查」→ 关闭 → 主窗口 `KeyState`/`Run.IsEnabled` 仍基于旧 `status`。
- **已有保护措施及其不足**：`KeySettings` 的文案已说明需要重新登录；重新登录会刷新 `status`（`MainWindow.xaml.cs:635`）。不足：死代码 + 状态不同步。
- **建议修复方案**：在 `SettingsWindow` 的关闭按钮/窗口关闭事件中设置 `DialogResult = true`（若 `Changed`），或直接删除 `OpenSettings` 的 `Changed` 分支并加注释说明。
- **建议补充的回归测试**：无（可由 UI 冒烟覆盖）。
- **修复可能引入的兼容性风险**：若让 `DialogResult` 生效，关闭设置窗口会触发一次 `ShowStatusAsync()`（会重新拉取模型列表），需确认不会造成意外刷新。

### [P3-008] 切换账户后旧账户的任务轮询循环继续以 750 ms 周期空转

- **优先级**：P3
- **所属模块**：G 桌面端生命周期 / I 性能
- **可信度**：高
- **验证方式**：静态调用链验证
- **相关文件及准确行号**：`desktop/MainWindow.xaml.cs:1083-1090`（`while (entry.Active && !entry.Dropped && entry.Info.Id == submitted.Id)` 循环内：`await Task.Delay(750, ct);` → `if (!Owns(entry)) continue;`，即非当前账户的条目会一直循环而不发请求）；`desktop/MainWindow.xaml.cs:1108-1111`（循环退出后对 `Dropped` 条目再尝试取消）
- **涉及的类和函数**：`MainWindow.StartSubmission`（轮询循环）、`Owns`、`Entry.Active`
- **触发条件**：账户 A 有在途任务时切换到账户 B（不退出登录）。
- **实际行为**：A 的条目仍为 `Active`，轮询循环每 750 ms 唤醒一次、立即 `continue`，直到任务结束或窗口关闭；不产生 HTTP 请求，但持续占用 UI 线程调度与 `lifetime` 令牌检查。
- **预期行为**：条目不再属于当前账户时应退出轮询（或改为后台低频轮询）。
- **根本原因**：循环条件只看 `entry.Active`，`Owns(entry)` 检查放在循环体内且用 `continue` 继续。
- **影响范围**：极小的 CPU 与调度开销；不影响功能。
- **复现或验证步骤**：A 提交长任务 → 切换到 B → 观察 A 的循环仍在运行（可通过调试器或日志确认）。
- **已有保护措施及其不足**：`continue` 避免了无效请求；`lifetime.Token` 保证窗口关闭时退出。不足：空转。
- **建议修复方案**：在循环条件中加入 `Owns(entry)`，或对非当前账户条目 `break` 并把取消请求交给 `[P3-001]` 的切换流程。
- **建议补充的回归测试**：无。
- **修复可能引入的兼容性风险**：若直接 `break`，旧账户任务完成后界面不会再更新（切换回来时需重新拉取快照）。

### [P3-009] 记忆注入与自动记录每次都全量解密最多 200 条记忆

- **优先级**：P3
- **所属模块**：I 性能 / E 学习记忆
- **可信度**：高
- **验证方式**：静态调用链验证
- **相关文件及准确行号**：`backend/memory.py:640-650`（`build_memory_prompt`：按 4 个 `kind` 各调用一次 `client.recall(kind=..., limit=MAX_LIMIT)`，每次都 `load_memories()` 全量解密）；`backend/memory.py:664-680`（`record_weaknesses`：每个 topic 调一次 `remember`，每次都先 `load_memories()`）；`backend/memory.py:394-399`、`backend/workspace.py:149-153`（`load_memories` 全量 `SELECT` + 逐行 `_read` DPAPI 解密）；`backend/agent.py:367-369`（每次 `tutor`/`quiz` 任务都调用）
- **涉及的类和函数**：`build_memory_prompt`、`record_weaknesses`、`record_model_memories`、`MemoryMCPServer._load`、`Workspace.load_memories`
- **触发条件**：每次 `tutor`/`quiz` 任务（注入）与每次 `review` 评分含错题（按 topic 记录）。
- **实际行为**：一次注入要全量解密 4 次（最多 800 次 DPAPI 解密），一次 `review` 记录要按 topic 数全量解密 N 次；`record_model_memories` 同样逐条全量解密。记忆接近 200 条时开销明显。
- **预期行为**：一次任务内只解密一次（缓存或批量接口），或把解密结果缓存在进程内并在写入后失效。
- **根本原因**：`recall`/`remember` 各自独立 `load_memories()`，没有请求级缓存或批量 API。
- **影响范围**：任务完成前的等待时间（DPAPI 解密约亚毫秒/条，200 条 × 4 次仍在可接受范围，但会放大 `[P2-004]` 的并发窗口）。
- **复现或验证步骤**：写入 200 条记忆后计时 `build_memory_prompt` 与 `record_weaknesses`（本轮未做基准测试）。
- **已有保护措施及其不足**：`to_thread` 保证不阻塞事件循环；`MAX_ENTRIES = 200` 限制了上限。不足：无缓存、无批量。
- **建议修复方案**：为 `MemoryMCPServer` 增加请求级缓存（同一任务内 `load_memories` 只执行一次，写入后失效）；或为 `record_weaknesses` 提供批量 `remember_many` 接口，一次读取、多次写入。
- **建议补充的回归测试**：`test_prompt_memory_reads_store_once`（patch `load_memories` 计数）。
- **修复可能引入的兼容性风险**：缓存会放大 `[P2-004]` 的并发问题（多个任务共享缓存），必须与唯一约束/锁一起设计。

### [P3-010] 文档与实现不一致（5 处）

- **优先级**：P3
- **所属模块**：J 文档一致性
- **可信度**：高
- **验证方式**：静态对照（文档行 vs 代码行）
- **相关文件及准确行号**：
  1. `HANDOVER.md:426`（§9 第 38 条）称学习档案「没有并发锁」↔ `backend/study.py:423-435`、`:458-467` 已有每工作区写锁，且 `tests/test_study.py:307-342` 有并发不丢更新测试；`HANDOVER.md:285` 自身已写明「并发写入」测试（文档内部矛盾）
  2. `README.md:45`「用户名需为 1–32 位字母、数字、下划线或短横线」↔ `backend/accounts.py:221` `re.fullmatch(r'[\w-]{1,32}', username)`（Python `\w` 默认含 Unicode 字母/数字，中文用户名可注册，`tests/test_auth.py:72` 默认注册 `'小林_01'`）
  3. `README.md:263`「答疑与练习每次最多携带 20 条」↔ `README.md:291`「只有练习生成会携带按规则选出的记忆条目……作业点评不携带」（同一文档自相矛盾）；实现为 `backend/agent.py:367-369`、`:386`、`:423` 的 `mode in ('tutor','quiz')`
  4. `CHANGELOG.md:36`（未发布段）仍写「`tests/test_study.py`（12 项）……测试总数 67 → 79（service 23…auth 10…）」↔ 当前为 135 项（`README.md:333`、`HANDOVER.md:15`）；且未发布段未记录学习档案并发写锁
  5. `docs/sharing-api.md:42`（`limit` 仅写「每页上限（桌面固定 20）」）↔ `backend/sharing.py:40`、`:803-808`（默认 20、合法 1–100、非法值 422）与 `:838-850`（超 256 KiB 自动缩页）；`docs/sharing-api.md:104`、`:120`、`:153`（「长度/校验失败会作废票据并删除临时分片」）↔ `backend/sharing.py:921-931`、`:949-954`（单次分片长度错误 422 与未收齐 409 **保留**票据可续传，仅组装/哈希/内容失败才 `fail_upload`）
- **涉及的类和函数**：文档条目 vs `_archive_write_lock`/`apply_study_ops`、`AccountStore.register`、`Scheduler._run`、`list_resources`、`upload_part`/`complete_upload`/`fail_upload`
- **触发条件**：维护者或验收者按文档判断行为；或调用方按 `docs/sharing-api.md` 理解上传重试语义。
- **实际行为**：文档描述与实际行为不符，可能导致误判（例如认为学习档案无锁而重复实现、认为 `limit` 可任意取值、认为分片长度错误后必须重开上传）。
- **预期行为**：文档与实现一致；契约类文档（`docs/sharing-api.md`）应写清边界值与错误语义。
- **根本原因**：实现演进后未同步文档；`HANDOVER.md` 单行极长，局部更新易遗漏。
- **影响范围**：维护与验收效率；未来远端共享实现的互操作性。
- **复现或验证步骤**：逐条对照上表行号。
- **已有保护措施及其不足**：`HANDOVER.md:430` 已记录 UI 冒烟遗留；README 的测试计数（135）与实际一致。不足：其余 5 处未同步。
- **建议修复方案**：按上表逐条修订；`docs/sharing-api.md` 补充 `limit` 范围/默认值/422 与缩页规则，并把票据作废条件改写为「单次分片长度错误与未收齐可续传；组装长度异常、整文件哈希或内容校验失败才作废」。
- **建议补充的回归测试**：可为契约数值（`limit` 边界、票据作废条件）补充文档驱动的契约测试。
- **修复可能引入的兼容性风险**：仅文档改动；若选择让实现对齐文档（例如立即作废票据），会改变已测试的重试语义。

### [P3-011] 桌面客户端 `AllowedFile` 预校验与服务端 `fileName` 规则不一致

- **优先级**：P3
- **所属模块**：F 共享平台 / G 桌面端输入校验
- **可信度**：高
- **验证方式**：静态验证 + 子代理本机 .NET/Python 边界实测
- **相关文件及准确行号**：`desktop/SharingApi.cs:37-45`（`AllowedFile`：手写保留名正则 `^(CON|NUL|PRN|AUX|COM\d|LPT\d)\s*\.` + `Path.GetInvalidFileNameChars()` + Unicode Format 类检查）；`backend/sharing.py:56-60`（`RESERVED_NAMES` 含 `CONIN$`/`CONOUT$/`COM¹²³`/`LPT¹²³`）、`:149-175`（`_valid_file_name`：拒绝 `<32`、`127`、Unicode Cf、末尾空格/点、空 base）；`desktop/SharingView.xaml.cs:181-185`（选择文件时只做客户端预校验）、`:78`（服务端 422 显示通用文案）
- **涉及的类和函数**：`Backend.AllowedFile`、`SharingView` 文件选择、`_valid_file_name`、`_valid_kind_extension`、`create_upload`
- **触发条件**：用户选择文件名为 `CONIN$.md`、`CONOUT$.md`、`COM¹.md`、含 `\x7f` 的文件名、`" .md"`、`"..md"` 等文件并点击发布。
- **实际行为**：客户端预校验放行（`AllowedFile` 返回 `true`），服务端 `create_upload` 返回 422「请检查资源信息或文件格式。」，界面只显示通用文案；用户需自行改名重试。服务端仍是最终权威，无安全绕过。
- **预期行为**：客户端预校验应与服务端规则一致，尽早给出明确提示。
- **根本原因**：客户端手写了简化的 Windows 保留名正则与格式控制符检查，未覆盖 `CONIN$`/`CONOUT$`、上标数字、ASCII DEL（127）与空 base。
- **影响范围**：轻微交互不一致；不影响数据安全。
- **复现或验证步骤**：`AllowedFile("document", "CONIN$.md")` → `true`（客户端）；`_valid_file_name("CONIN$.md")` → `False`（服务端）。
- **已有保护措施及其不足**：服务端 `_valid_file_name` 严格校验；客户端已检查空白、长度、非法字符与部分保留名。不足：覆盖不完整。
- **建议修复方案**：把客户端规则对齐服务端（拒绝 `ord < 32 || ord == 127`、空 base、末尾空格/点、完整保留名集合含 `CONIN$`/`CONOUT$` 与上标变体），可抽取一份共享规则表或单元测试。
- **建议补充的回归测试**：`tests/StudyChecks/SharingChecks.cs` 增加 `AllowedFile` 与服务端拒绝/接受样例的对照断言。
- **修复可能引入的兼容性风险**：客户端变严格后，个别服务端允许的文件名可能被更早拦截，需以服务端规则为准避免过度拒绝。

### [P3-012] `tests/test_framing.py` 未隔离 `FINEDU_DEEPSEEK_KEY`，在已配置密钥的环境中离线测试会失败

- **优先级**：P3
- **所属模块**：J 测试与工程质量
- **可信度**：高
- **验证方式**：运行验证（子代理以占位值 `sk-fake-testing-key-123456` 运行 `tests.test_framing`，`Ran 5 tests … FAILED (failures=1)`，失败在 `tests/test_framing.py:118`）+ 静态调用链验证
- **相关文件及准确行号**：`tests/test_framing.py:36-72`（`EmptyVault` + `FramingTests.setUpClass` 未清理环境变量）、`:118`（`test_plain_request_still_works` 断言 `b'"configured":false'`）；`backend/api.py:190-197`（`read_secret` 读取 `os.environ.get(SECRET_ENV, '')`，非空且 `valid_key` 为真时即视为已配置）；`backend/vault.py:45-46`（`valid_key`：8–512 字节可打印 ASCII）；对照：`tests/test_service.py:36-45` 用 `mock.patch.dict(os.environ)` 隔离、`tests/test_sharing_restart.py` 在子进程环境中过滤该变量
- **涉及的类和函数**：`FramingTests.setUpClass`、`test_plain_request_still_works`、`create_app`/`read_secret`
- **触发条件**：开发机或 CI 已按 README 设置 `FINEDU_DEEPSEEK_KEY`（8–512 字节可打印 ASCII）后在同一环境运行离线测试。
- **实际行为**：`/status` 返回 `{"configured":true,"loadError":false,"stored":true}`，断言失败；`EmptyVault.replace` 为 no-op，因此密钥未落盘、未发起网络请求，但测试进程会把环境中的真实密钥读进内存。
- **预期行为**：离线测试不应依赖外部密钥环境，应在进程内清除/替换该变量。
- **根本原因**：`EmptyVault` 只隔离了 `Vault` 持久化，没有隔离环境变量来源。
- **影响范围**：已配置密钥的环境中 135 项中的 1 项假失败；测试进程会读取真实密钥到内存（未打印、未落盘）。
- **复现或验证步骤**：`$env:FINEDU_DEEPSEEK_KEY='sk-fake-testing-key-123456'; .\.venv\Scripts\python.exe -m unittest tests.test_framing -v` → `FAILED (failures=1)`。
- **已有保护措施及其不足**：其他测试模块使用 `patch.dict` 或子进程环境过滤。不足：`test_framing` 无隔离；`test_framing.py:14` 的 `import httpx` 未使用。
- **建议修复方案**：在 `FramingTests.setUpClass` 用 `unittest.mock.patch.dict(os.environ, {SECRET_ENV: ''})` 并在 `tearDownClass` 停止；顺手移除未使用的 `import httpx`。
- **建议补充的回归测试**：CI 增加「环境变量已设置」的运行矩阵。
- **修复可能引入的兼容性风险**：仅测试改动；注意 `patch.dict` 生命周期需覆盖整个类。

### [P3-013] 测试断言与实现常量同源：用户可见文案、CSV 表头与时间格式的回归不会被拦截

- **优先级**：P3
- **所属模块**：J 测试与工程质量
- **可信度**：高
- **验证方式**：静态调用链验证
- **相关文件及准确行号**：`tests/test_memory.py:15-18`（从 `backend.memory` 导入 `ERR_CONTENT_EMPTY`/`ERR_KIND`/`ERR_NOT_FOUND`/`ERR_READ`/`ERR_SAVE`/`PROMPT_CHARS`/`PROMPT_CONTENT`/`MSG_CREATED` 等）并在 `:41`、`:61`、`:66`、`:68-93`、`:111-119`、`:132-139`、`:172` 直接用作期望值（`ERR_INTERNAL` 导入后未使用）；`tests/test_study.py:19`（导入 `ERR_READ`/`ERR_SKILL`/`MISTAKE_FIELDS`/`PROMPT_PROFILE`/`TRUNCATED`）并在 `:52`、`:56`、`:61`、`:194-195`（`header == ','.join(MISTAKE_FIELDS)`）、`:259`、`:263`、`:297-298` 使用；`tests/test_sharing_persistence.py:97`、`:1080`、`:1340`、`:1368`、`:1415` 使用私有 `sharing_module._format_time`
- **涉及的类和函数**：`backend.memory` 的 `ERR_*`/`PROMPT_*` 常量、`backend.study` 的 `MISTAKE_FIELDS`/`TRUNCATED`/`PROMPT_PROFILE`、`backend.sharing._format_time`
- **触发条件**：开发者修改错误文案、`MISTAKE_FIELDS` 字段顺序、截断标记或 `_format_time` 输出格式后运行测试。
- **实际行为**：期望值随实现常量同步变化，测试继续通过；例如调换 `MISTAKE_FIELDS` 顺序后 `test_study.py:195` 仍绿，但 `mistakes.csv` 表头已变化（手工编辑与既有 Excel 错题本的兼容性被破坏而无人发现）；错误文案被改错时 `test_memory.py` 的断言同样不会报警。
- **预期行为**：面向用户或跨进程的数据契约（错误文案、CSV 表头、时间格式）应在测试中使用独立字面量作为期望。
- **根本原因**：测试直接导入实现常量作为期望值，形成同源断言。
- **影响范围**：数据格式与用户可见文案的回归保护失效。
- **复现或验证步骤**：把 `backend/study.py` 的 `MISTAKE_FIELDS` 顺序调换后运行 `tests.test_study` → 仍通过。
- **已有保护措施及其不足**：API 层少数测试（如 `test_storage_failure_maps_to_503`）使用字面量；`test_sharing.py` 的部分断言使用字面量。不足：覆盖不完整。
- **建议修复方案**：把跨边界契约的期望改为字面量（CSV 表头、错误文案、时间格式），实现常量仅用于被测代码内部；对 `PROMPT_CHARS`/`PROMPT_CONTENT` 这类内部阈值可保留常量断言。
- **建议补充的回归测试**：新增「CSV 表头字面量」「关键错误文案字面量」断言。
- **修复可能引入的兼容性风险**：提高断言严格度后，后续合理文案改动需同时更新测试与文档（预期成本）。

### [P3-014] 测试基础设施卫生问题（仓库内临时文件、lifespan 未关闭、重复夹具、未使用导入、启动器无路径守卫）

- **优先级**：P3
- **所属模块**：J 测试与工程质量
- **可信度**：高
- **验证方式**：静态审查 + AST 未使用导入扫描（子代理）
- **相关文件及准确行号**：
  1. `tests/test_service.py:515`、`:530`：`VaultTests` 在仓库 `tests/` 目录内创建 `<uuid>.dpapi` 临时文件（`addCleanup(path.unlink, missing_ok=True)` 清理，进程被中断时会在仓库内留下文件）；其余模块均使用 `TemporaryDirectory`
  2. `tests/test_auth.py:52-62`：`start()` 多次调用时未关闭旧的 `httpx.AsyncClient` 与旧 lifespan 上下文（`test_auth.py:82`、`:116`、`:145`、`:235`、`:258`、`:273`、`:292`、`:303`、`:309`、`:321` 等重复 `await self.start()`）；对照 `tests/test_sharing_persistence.py` 使用 `AsyncExitStack`、`tests/test_workspace.py:172` 先 `asyncTearDown()` 再 `start()`
  3. 重复夹具：`EmptyVault` 在 `tests/test_framing.py:36`、`tests/test_auth.py:28`、`tests/test_sharing.py:22`、`tests/test_sharing_persistence.py:44` 重复定义；`secret()`/DPAPI 助手与上传 API 助手（`create_ticket`/`put_part`/`complete`/`publish`）在多个文件各写一套
  4. 未使用导入：`tests/test_framing.py:14` `import httpx`；`tests/test_memory.py:15` `ERR_INTERNAL`
  5. `tests/approval_mock.py` 无 `LOCALAPPDATA`/`FINEDU_TEST_ROOT` 守卫（对照 `tests/study_fixture.py` 末尾校验 `folder.parent == gettempdir()` 且以 `FinEdu-login-` 开头），若被手工直接运行会写入真实 `%LOCALAPPDATA%\FinEduApp`
- **涉及的类和函数**：`VaultTests`、`test_auth.start`、`EmptyVault`、`approval_mock`、`study_fixture`
- **触发条件**：测试进程被中断；同一测试内多次 `start()`；手工直接运行 `tests/approval_mock.py`；契约变更需同步修改多个测试文件。
- **实际行为**：仓库内可能残留 `.dpapi` 文件；旧 lifespan/客户端依赖事件循环结束回收；契约变更需改 5–6 个文件；手工运行启动器可能污染真实用户数据目录。
- **预期行为**：测试产物只在系统临时目录；资源用上下文管理器显式关闭；公共夹具集中到共享 helper；启动器自校验隔离环境。
- **根本原因**：测试随功能逐批追加，缺少共享 `tests/helpers.py` 约定与统一的生命周期管理。
- **影响范围**：维护成本、偶发资源告警与文件残留、手工运行可能污染真实数据目录；不影响当前 135 项通过结论。
- **复现或验证步骤**：在 `tests/` 搜索 `class EmptyVault`/`def secret(` 可见重复；AST 扫描可见未使用导入；`test_auth` 中多次 `self.start()` 可见未关闭旧资源。
- **已有保护措施及其不足**：`test_service` 用 `addCleanup` 删除临时文件；`sharing_persistence`/`restart` 对临时目录校验较强；`study_fixture.py` 有路径守卫。不足：如上 5 项。
- **建议修复方案**：`VaultTests` 改用 `tempfile.TemporaryDirectory()`；`test_auth.start()` 用 `AsyncExitStack` 管理或先关闭旧资源；抽取 `tests/helpers.py`；清理未使用导入；`approval_mock.py` 启动前校验 `LOCALAPPDATA` 位于临时目录且 `FINEDU_TEST_ROOT` 已设置。
- **建议补充的回归测试**：CI 增加「运行测试后仓库 `tests/` 无新增文件」的检查。
- **修复可能引入的兼容性风险**：抽取 helper 与调整 `start()` 生命周期时需保持各 `TestCase`/`IsolatedAsyncioTestCase` 的异步清理语义，尤其 `test_auth` 的「旧 token 失效」断言必须仍然成立。

## 5. 尚未确认的潜在风险

> 以下条目**不计入**第 4 章的问题数量。每条说明缺少什么证据、如何进一步验证。

### R1 模型目录的严格模态校验与上游「字段可省略」的契约冲突，可能导致 `/models` 恒 502（核心功能不可用）

- **证据**：`backend/agent.py:99-105` 要求 `input_modalities` 与 `output_modalities` **都**是含 `'text'` 的 list，否则丢弃该模型；`backend/agent.py:129-130` 在全部条目被丢弃时抛 `AgentError('未找到可用的文本模型，请刷新重试。')`，`/models` 映射为 502。DeepSeek 官方文档（`https://api-docs.deepseek.com/api/list-models`，本轮只读公开文档，未调用接口）明确说明 `name`/`context_window`/`max_output_tokens`/`input_modalities`/`output_modalities`/`effort` 均为可选字段（「a metadata field may be omitted when the information is not available for that model」）。
- **缺少的证据**：真实上游在当前账号下是否真的会省略这些字段（本轮禁止调用真实服务与真实密钥）。
- **如何进一步验证**：用真实密钥调用一次 `GET https://api.deepseek.com/models`，检查 `data[].input_modalities`/`output_modalities` 是否存在；若存在则风险不成立，若缺失则 `/models` 必然 502。
- **建议的保守修复**：把「缺失」与「明确非文本」区分开——缺失时按文本模型处理并记录日志，明确声明为 image-only 时才过滤；保留 `if not models` 的兜底但改为返回可读错误。

### R2 Word 导出含非法字符的文件在真实 Word 中的表现未验证

- **证据**：`[P2-006]` 已确认 docx 路径不做字符清洗。
- **缺少的证据**：Word 打开时的具体行为（提示修复 / 直接失败 / 静默截断）。
- **如何进一步验证**：在装有 Microsoft Word 的机器上打开 `[P2-006]` 复现步骤生成的 docx。

### R3 共享平台在断电/强杀后的 rename 持久性未验证

- **证据**：`backend/sharing.py:298-315`（`_atomic_write` 对临时文件 `flush` + `os.fsync`，`durable=True` 时 `fsync`）与 `:624-639`（`publish_resource` 先 `.bin` 后 `.json`，均 `durable=True`），但未对父目录做 `fsync`/Windows 目录 flush。
- **缺少的证据**：突然掉电或内核崩溃后 `os.replace` 的目录项是否保留。现有测试只覆盖进程正常/异常退出与重启（`tests/test_sharing_restart.py`）。
- **如何进一步验证**：故障注入（虚拟机快照 + 强制断电）或评估 `MoveFileEx(MOVEFILE_WRITE_THROUGH)` 语义；若只承诺进程重启持久化，应在文档中明确不含掉电原子性。

### R4 `tests/StudyChecks` 未构建与运行

- **证据**：`tests/StudyChecks/StudyChecks.csproj:10` 仅编译 `Backend.cs;SharingApi.cs;StudyOffice.cs;StudyReminders.cs`；`Program.cs:58-79` 覆盖 `StudyOffice.Slides`/`Progress`、提醒与夹具。
- **缺少的证据**：这些 C# 断言在当前环境是否通过（构建会在仓库内生成 `bin/obj`，本轮只读限制下未执行）。
- **如何进一步验证**：`dotnet run --project tests\StudyChecks\StudyChecks.csproj -c Release`（在允许写入构建产物的环境）。

### R5 `tests/ui_login.ps1` 的实际运行结果未验证

- **证据**：`[P2-013]` 与 `[P2-014]` 基于静态调用链与等价 ASGI 路由实验（已由主代理复现路由遮蔽）。
- **缺少的证据**：脚本实际运行时的失败位置、是否需要先关闭已有实例、DPI/焦点等因素。
- **如何进一步验证**：在允许启动应用实例的环境执行默认流程与 `-SharingPreview`。

### R6 `HANDOVER.md` §3–§8 未逐字审阅

- **证据**：该文件单行极长（约 183 KB），本轮仅读取 §0–§2 开头、§9 第 30–42 条、§10–§11，并对全文做并发/锁/测试/UI 等定向检索。
- **缺少的证据**：§3 的字段契约表（记忆、学习档案 op、共享平台、history 上限等）是否与实现逐项一致。
- **如何进一步验证**：按章节分段读取并与实现逐项核对；优先核对 `[P3-010]` 已发现的 5 处。

### R7 学习档案与共享目录的跨进程并发（锁仅单进程有效）

- **证据**：`backend/study.py:427-430` docstring 明确「后端是单进程，per-workspace threading lock 足够；未来多进程需要文件锁或事务式存储」；`backend/sharing.py:486`、`README.md:333`、`HANDOVER.md:391` 声明同一共享目录只支持一个后端进程；`desktop/App.xaml.cs` 无单实例互斥。
- **缺少的证据**：两个后端进程同时使用同一目录时的实际破坏程度（后启动者的 `_clear_temp()` 会删除前者正在上传的分片；各自内存 `resources` 不共享）。
- **如何进一步验证**：同时启动两个 `python -m backend` 指向同一 `LOCALAPPDATA`，执行上传/发布/撤回并观察数据。
- **说明**：文档已声明为不支持场景，本轮不列为缺陷；建议在 `docs/sharing-api.md` §6 补一句限制，或增加单实例互斥。

### R8 真实 DeepSeek 联机、真实远端共享服务与真实用户数据未验证

- **证据**：本轮全部验证为离线/mock（`httpx.MockTransport`、隔离临时目录、占位密钥）。
- **缺少的证据**：真实模型的协议遵守率（`[P2-001]` 的实际发生频率）、真实网络下的超时与重试表现、真实远端共享服务的互操作性（远端按 `docs/sharing-api.md` 尚未实现）。
- **如何进一步验证**：在隔离测试账号下做一次真实联机验收（记录模型输出的标记行位置分布，用于评估 `[P2-001]` 的优先级）。

### R9 审批请求网络超时后重试会得到 409，用户可能误判为「未保存」

- **证据**：`backend/api.py:422` 在 `await` 前清空 `job.drafts`；`desktop/MainWindow.Permissions.cs:214-218` 在非 `ServiceError`（如超时）时保留客户端草案；再次批准会得到 409「没有待确认的档案变更。」并被客户端清空草案（`MainWindow.Permissions.cs:217`）。
- **缺少的证据**：桌面端 `HttpClient` 的 12 秒超时在 `apply_study_ops` 慢写时是否会被触发；服务端是否已应用。
- **如何进一步验证**：让 `apply_study_ops` 人为变慢（patch `_write_atomic` 睡眠 15 秒）后发起批准，观察客户端提示与档案实际状态。

### R10 共享平台启动清理对极深层未知目录的递归风险

- **证据**：`backend/sharing.py:351-373` `_remove_entry` 对目录递归遍历；`load()` 顶层只捕获 `OSError`。
- **缺少的证据**：极深层目录是否会导致 `RecursionError` 传出 `load()`（本轮未构造）。
- **如何进一步验证**：在隔离目录构造深层目录树后调用 `load()`，或临时降低 `sys.setrecursionlimit` 观察。

## 6. 架构与可维护性建议

> 本章为**非缺陷**建议，不计入问题数量。

1. **把「模型输出协议」做成可容错的解析层**：当前 `FINEDU_STUDY`/`FINEDU_MEMORY`/`FINEDU_GRADE` 三个协议各自实现解析，且都假设标记在行首（`[P2-001]`）。建议抽出统一的 `protocol.py`：提供 `extract(answer, marker) -> (clean_text, payloads, leftovers)`，统一处理行首/行内/截断三种形态，并在提示词侧保留「另起一行」的约束但不再依赖它。
2. **大文件 I/O 统一移出事件循环**：`[P3-015]` 只是共享平台的表现；建议在 `backend/` 建立统一的 `run_blocking()` 约定（`asyncio.to_thread` 或专用线程池），并规定「持锁期间不得执行磁盘 I/O」的编码准则（可加一条 `ruff`/自定义检查）。
3. **交付与导出建立入库自动化测试**：当前 `DeliveryBuilder`/`WorksheetDocx`/`PngDocumentRenderer` 在 `tests/` 中 0 引用（见第 7 章），建议在 `tests/StudyChecks` 中补齐 md/docx 的离线断言（PNG 渲染依赖 UI 线程可单独处理），把「导出可用」变成可回归的结论。
4. **统一错误分类与用户可见文案层**：`[P3-006]` 的根因是缺少映射层。建议在桌面端引入 `UserFacingError.From(Exception)`，把网络/服务/本地存储/权限四类映射为固定中文文案，原始异常只进日志。
5. **把「账户切换」定义为会话边界**：`[P3-001]` 与 `[P3-008]` 都源于切换账户不是会话边界。建议明确产品语义：切换 = 结束旧会话（撤销令牌、取消任务、清理票据、停止轮询），并在 UI 上给出一次性提示。
6. **存储层为未来多进程做准备**：学习档案（`threading.Lock`）与共享平台（`asyncio.Lock`）都是进程内锁。若未来支持多后端进程或多实例，建议提前把「唯一约束 + 事务」作为存储层设计原则（记忆表加去重键唯一索引、学习档案加版本号/文件锁），避免后续大改。
7. **`Start.cmd` 增量构建失败时静默回退旧 exe**：当前行为是「找不到可执行文件时才构建」，构建失败时用户可能运行旧版本而不自知。建议在启动失败或版本号不一致时明确提示（属设计取舍，需产品确认）。
8. **记忆存储的读取缓存**：`[P3-009]` 的根因是每次操作都全量解密。建议在 `MemoryMCPServer` 引入请求级缓存，并配合 `[P2-004]` 的唯一约束一起设计，避免缓存放大并发问题。
9. **文档同步机制**：`[P3-010]` 的 5 处不一致说明文档缺少同步检查。建议为契约型数值（测试计数、`limit` 范围、票据作废条件、CSV 表头）建立「文档即测试」的最小校验（例如一个 `tests/test_docs.py` 断言 README 的测试计数与实际一致）。

## 7. 测试覆盖分析

### 7.1 现有测试规模

- Python 离线测试 **135 项**（与 `README.md:333`、`HANDOVER.md:15` 一致）：`test_service` 24、`test_framing` 5、`test_metadata` 5、`test_auth` 19、`test_workspace` 6、`test_memory` 18、`test_study` 23、`test_parallel_workflow` 4、`test_sharing` 11、`test_sharing_persistence` 16、`test_sharing_restart` 4。
- 本轮实际执行：`python -m unittest discover -s tests` → **Ran 135 tests in 129.022s，OK，退出码 0**。
- C# 检查：`tests/StudyChecks`（`Program.cs` 覆盖 `StudyOffice.Slides`/`Progress`、学习提醒、跨年周次、Office 格式校验；`SharingChecks.cs` 覆盖客户端分片、状态码与下载校验）——**本轮未构建运行**（见「验证限制」）。
- UI 自动化：`tests/ui_login.ps1`（1136 行）——**本轮未执行**，且当前必然失败（`[P2-013]`）。

### 7.2 关键业务路径覆盖矩阵

| 模块 | 覆盖结论 | 代表测试 | 主要缺口 |
|---|---|---|---|
| 登录 / 注册 / 登出 / 切换账户 | 已覆盖（API 层充分） | `test_auth.py`：注册持久化(72)、输入校验与重复(89)、登录校验(178)、登出只删当前令牌(202)、口令策略(210)、失败锁定(222)、重启保留(231)、实时查库(246)、旧哈希与加密记录迁移(280)、并发注册(332)、并发首载(355) | 登出/切换时取消在途任务无直接断言；60 秒失败窗口过期解锁、`MAX_TOKENS` 淘汰未测（见 `[P3-001]`） |
| 任务提交与取消 | 已覆盖 | `test_service.py`：队列与轮换(380)、超时与早期取消(427)、上游错误不回显(395)、思考内容脱敏(403)、思考内容有界(412)；`test_parallel_workflow.py`(65/88/103)；`test_study.py`(588) | `job.saving` 期间取消的等待语义未测（`[P2-003]`）；已完成任务再取消的幂等语义未测 |
| 模型目录 | 已覆盖 | `test_service.py`：目录与生成参数(161)、要求文本输入输出模态(185)、思考档位跟随上游(212)、目录错误与换密钥(370) | `/models` 超时/非 JSON/缺 `data` → 502 未测；模型 id/name 含密钥的脱敏分支未测（与 R1 相关） |
| 学习记忆 | 已覆盖（18 项，深度好） | `test_memory.py`：存储/DPAPI/重开(34)、去重/更新/上限/校验(56)、recall(96)、forget/overview/存储失败(121)、JSON-RPC 协议(142)、提示词优先级与截断(174)、旧 note 迁移与损坏重试(199/227/244)、自动薄弱点(263)、隐藏标记解析(291/311)、模型记忆记录与失败隔离(335)；API 层(418/463/511/525/543) | 并发读写与 200 条上限边界未测（`[P2-004]`）；单条密文损坏未测（`[P2-005]`）；行内/截断标记未测（`[P2-001]`） |
| 学习教练与学习档案 | 已覆盖（23 项，质量高） | `test_study.py`：Skill 校验(34)、标记剥离(63)、profile/plan 原子写与校验(85)、progress 合并(110)、错题自动 id/覆盖/CSV(151)、周报 12 份裁剪(208)、损坏档案容错(227)、教练提示词快照/截断/降级(265)、**并发写入不丢更新(307)**、history 模式(404)、顺序工作流(426)、工作流校验与归属(468)、教师备课工作流(492)、8 个动态子代理/第 9 个拒绝/坏委派/失败/取消超时(528/548/562/572/588)、审批同意拒绝边界(621)、档案写入与脱敏(643)、权限隔离(699/714)、坏指令与写失败不破坏任务(734) | `approve` 写入失败/部分失败（503 且草案已清空）无测试（`[P2-002]`）；`reject` 与 `approve` 并发无测；`read_archive`/`build_coach_prompt` 读取不加锁的行为未评估 |
| 子代理工作流 | 已覆盖 | `test_parallel_workflow.py` 4 项；`test_study.py`(528/548/562/572/588/492) | 委派 24576 字符上限、`finish_reason != stop` 的子代理截断报错路径未直接测 |
| 共享平台 | 已覆盖（31 项，质量很高） | `test_sharing.py` 11 项；`test_sharing_persistence.py` 16 项（重启保留、撤回原子性、旧游标、旧 uploadId、损坏/孤立/链接清理、只读清理、`createdNs` 边界、503、无密钥落盘、数据根隔离）；`test_sharing_restart.py` 4 项真实子进程重启；`StudyChecks/SharingChecks.cs` 客户端分片/哈希/状态码 | **429 配额（32 个/128 MiB）无测试**；PPTX/XLSX 内容校验未测；并发 `complete`/`withdraw` 未测；瞬时 I/O 错误与运行期链接替换未测（`[P2-010]`/`[P2-011]`）；事件循环阻塞未测（`[P3-015]`） |
| 文件交付与导出 | **基本未覆盖** | `tests/StudyChecks/Program.cs:58-79` 仅覆盖 `StudyOffice.Slides`/`Progress`（周报 PPT、进度 Excel）与提醒；`ui_login.ps1` 的 `Assert-ReportDocx` 手工检查周报 Word（当前被 `[P2-013]` 阻断） | `DeliveryBuilder`（练习 md/docx/png）、`WorksheetDocx.Build`/`BuildReport`、`PngDocumentRenderer` 在 `tests/` 中 **0 引用**；非法字符与深层公式无回归（`[P2-006]`/`[P2-007]`） |
| 后端重启恢复 | 共享平台已覆盖；其余部分覆盖 | 真实子进程重启：`test_sharing_restart.py` 4 项；进程内 lifespan 重启：`test_sharing_persistence.py`、`test_auth.py`(231)、`test_workspace.py`(90/172) | 账户/学习工作区/学习档案没有真实子进程重启 E2E（均为同进程 lifespan 重建），可能掩盖模块级全局状态残留 |
| 桌面端交互（重复提交、取消、提示、生命周期） | **未覆盖**（仅 UI 脚本，且脚本当前失效） | `tests/ui_login.ps1` 各段 | 重复提交（`[P2-008]`）、删除时取消失败（`[P2-009]`）、UI 线程阻塞（`[P3-004]`/`[P3-005]`）、错误提示分类（`[P3-006]`）均无自动化断言 |

### 7.3 缺失的回归测试清单（按优先级）

1. `[P2-001]` 标记解析：行首/行内/首行/截断四种形态（`strip_study_markers`、`strip_memory_markers`、`split_grade`）。
2. `[P2-002]` 档案审批：`apply_study_ops` 返回 `[]` 或部分成功 → 503 且草案/明细符合预期；`reject` 与 `approve` 并发。
3. `[P2-003]` 取消语义：记忆写入期间取消、成绩保存后取消。
4. `[P2-004]` 记忆并发：8 线程并发 `remember` 同一内容 → 1 条；199 条 + 并发 → ≤ 200。
5. `[P2-005]` 密文损坏：坏行不影响健康行、坏行可删除。
6. `[P2-006]`/`[P2-007]` 导出：非法字符与孤立代理项清洗、深层公式不崩溃（`tests/StudyChecks`）。
7. `[P2-008]`/`[P2-009]` 桌面端：双击提交只产生一条任务；删除时取消失败有提示（需先修复 `[P2-013]`）。
8. `[P2-010]`/`[P2-011]`/`[P3-015]` 共享平台：瞬时 I/O 错误不删健康资源、运行期链接返回 503、事件循环不被同步 I/O 阻塞。
9. `[P2-013]`/`[P2-014]` 测试基础设施：`ui_login.ps1` 默认流程与 `-SharingPreview` 修复后各跑一次；为 `sharing_fixture` 增加「夹具路由确实被命中」的单元测试。
10. 其他（`[P3-012]`/`[P3-013]`/`[P3-014]`）：环境变量隔离、契约字面量断言、测试卫生（仓库内无新增文件、资源显式关闭）。

## 8. 建议修复路线图

### 第一阶段：阻断性及数据可靠性问题（建议优先）

| 顺序 | 问题 | 理由 | 依赖 |
|---|---|---|---|
| 1 | `[P2-010]` 共享平台启动扫描误删健康资源 | 已确认的**数据丢失**路径，且触发条件（Windows 杀毒/索引器短暂独占）在真实环境常见 | 无，可独立修复 |
| 2 | `[P2-005]` 单条密文损坏使记忆整体不可用且无法删除 | 用户数据进入「不可自助恢复」状态，只能手工改 SQLite | 无，可独立修复 |
| 3 | `[P2-011]` 共享平台运行期链接未复查 | 可能读写/删除数据根之外文件，违反契约 | 无，可独立修复（与 1 同属 `sharing.py` 存储层，建议同一 PR） |
| 4 | `[P2-007]` LaTeX 递归无上限致进程崩溃 | 不可捕获的 `StackOverflowException`，整个应用崩溃 | 无，可独立修复（建议与 `[P2-006]` 同属导出模块，一起做） |
| 5 | `[P2-006]` Word 导出未清洗非法字符 | 导出文件可能无法打开，用户可见 | 无 |

> 第一阶段 5 项互不依赖，**可并行修复**；其中 1/3 同文件、4/5 同模块，建议各合并为一个 PR 以减少冲突。

### 第二阶段：核心业务及并发问题

| 顺序 | 问题 | 依赖与并行性 |
|---|---|---|
| 1 | `[P2-001]` 协议标记行内/截断不剥离 | 建议先抽出统一的 `protocol.py`（第 6 章建议 1），再改三个解析函数；**独立于其他项** |
| 2 | `[P2-003]` 取消不等待记忆/薄弱点写入 | 需与 `[P2-004]` 的写入路径改造同批评审（同为记忆写入路径），但代码上可分开 |
| 3 | `[P2-004]` 记忆去重与上限非原子 | 建议与 `[P3-009]`（读取缓存）一起设计；涉及 `memories` 表结构变更（去重键唯一索引）→ **需迁移脚本**，应早于其他记忆改动 |
| 4 | `[P2-002]` 档案审批部分失败草案丢失 | 需服务端（`decide_archive`）与客户端（`SaveDecision`）同时改；建议与 `[P2-003]` 的「成绩已保存即完成」语义一起评审 |
| 5 | `[P2-008]` 一次性任务重复提交 | 独立（桌面端） |
| 6 | `[P2-009]` 删除/清空时取消失败被吞 | 独立（桌面端），建议与 `[P3-001]` 的会话边界一起定义 |

> 可并行：1、5、6 与 2/3/4 互不冲突；2/3/4 建议同一批（都涉及记忆与档案的写入语义）。

### 第三阶段：性能及异常恢复

| 顺序 | 问题 | 说明 |
|---|---|---|
| 1 | `[P3-009]` 记忆注入/记录全量解密 | 依赖 `[P2-004]` 的唯一约束方案（避免缓存放大并发问题） |
| 2 | `[P3-004]` 交付包生成阻塞 UI 线程 | 独立；建议同时补 `DeliveryBuilder` 的离线测试（第 7 章缺口） |
| 3 | `[P3-005]` 后端子进程退出阻塞 UI 线程 | 独立 |
| 4 | `[P3-008]` 切换账户后旧轮询空转 | 依赖 `[P3-001]` 的会话边界定义 |
| 5 | `[P3-003]` 删除记忆失败丢弃服务端详情 | 独立（小改） |
| 6 | `[P3-006]` 错误提示分类与原始异常文本 | 独立；建议与 `[P3-004]`/`[P3-005]` 的提示文案一起统一 |
| 7 | `[P3-011]` 客户端 `AllowedFile` 与服务端不一致 | 独立 |
| 8 | `[P3-015]` 共享平台大文件阻塞事件循环 | 依赖第一阶段 `[P2-010]`/`[P2-011]` 的存储层改造完成后进行（同一模块，避免重复改锁）；需设计「I/O 在锁外 + 提交前重校验」 |

### 第四阶段：工程质量及体验优化

| 顺序 | 问题 | 说明 |
|---|---|---|
| 1 | `[P2-013]` `ui_login.ps1` 默认流程断言失效 | **应尽早做**（它决定 UI 层回归能否自动化）；与 `[P2-014]` 同批 |
| 2 | `[P2-014]` `approval_mock.py` 夹具路由被遮蔽 | 与 1 同批（同一脚本链路） |
| 3 | `[P3-012]` `test_framing.py` 环境变量隔离 | 独立（小改，建议随 1/2 一起提交） |
| 4 | `[P3-013]` 测试断言与实现常量同源 | 独立；建议与 `[P3-010]` 的文档同步一起做 |
| 5 | `[P3-014]` 测试基础设施卫生 | 独立 |
| 6 | `[P3-010]` 文档与实现不一致（5 处） | 独立；其中 `docs/sharing-api.md` 的票据作废语义需与 `[P2-011]`/`[P3-015]` 的实现改动保持一致 |
| 7 | `[P3-001]` 切换账户不注销旧令牌 | 需产品确认「切换是否等价于登出」；确认后与 `[P3-008]`、`[P2-009]` 一起实现 |
| 8 | `[P3-002]` 学生可经 API 使用 `tutor`/`lesson` | 需产品确认；若禁止，需同步调整 `test_workspace.py`/`test_memory.py` |
| 9 | `[P3-007]` `SettingsWindow` 死代码 | 独立（小改） |

### 依赖关系与并行性总览

- **必须串行**：`[P2-004]`（表结构/唯一索引）→ `[P3-009]`（缓存）；`[P2-010]`/`[P2-011]`（存储层）→ `[P3-015]`（锁与 I/O 改造）；`[P3-001]` → `[P3-008]`/`[P2-009]` 的会话语义。
- **可完全并行**：第一阶段 5 项；第二阶段的 `[P2-001]`、`[P2-008]`；第三阶段除 `[P3-009]` 外的全部；第四阶段除 `[P3-001]`/`[P3-002]`（需产品确认）外的全部。
- **需要产品决策**：`[P3-001]`（切换账户语义）、`[P3-002]`（学生是否可用 `tutor`）、`[P2-002]`（草案失败后是否允许重试）、R1（模态字段缺失时的策略）、第 6 章建议 7（`Start.cmd` 回退旧 exe 是否提示）。

## 9. 已执行的验证

### 9.1 实际执行并成功的验证

| # | 命令 / 操作 | 结果 |
|---|---|---|
| 1 | `git -C <repo> rev-parse --abbrev-ref HEAD; git rev-parse HEAD; git status --porcelain=v1 -b; git log --oneline -25` | 分支 `main`、HEAD `40862b4`、工作区仅 `?? CODE_REVIEW.md` |
| 2 | `cd <repo>; .\.venv\Scripts\python.exe -m unittest discover -s tests` | **Ran 135 tests in 129.022s，OK，退出码 0**（与 `README.md:333` 的 135 项一致） |
| 3 | `cd <repo>; dotnet build desktop\FinEduApp.csproj -c Release --nologo` | **建置成功，0 個警告 0 個錯誤**（构建产物被 `.gitignore` 忽略，`git status` 无新增） |
| 4 | 隔离脚本 `marker_check.py`（`[P2-001]`） | 行首标记正常剥离并解析；**行内标记、首行标记、截断半截标记既不剥离也不解析**，原文原样返回 |
| 5 | 隔离脚本 `mem_race.py`（`[P2-004]`） | 10/10 轮并发 `remember` 同一内容均产生重复条目（`count > 1`） |
| 6 | 隔离脚本 `mem_corrupt.py`（`[P2-005]`） | 破坏一条密文后：`recall`/`overview`/`forget(健康行)`/`forget(坏行)`/`remember` **全部** `StorageFailure`；两行仍在库中（坏条目无法删除）；`snapshot()` 仍可读（`/workspace` 不受影响） |
| 7 | 隔离脚本 `route_shadow.py`（`[P2-014]`） | `create_app` 后追加同名夹具路由 → 路由顺序 `[list_resources, mock_list]`；带有效令牌与会话头的请求由**真实** `list_resources` 处理（`status=503`，`served by the mock fixture: False`） |
| 8 | 隔离程序（`[P2-007]`，LaTeX 深层嵌套） | n=20000 层嵌套 → 进程以栈溢出终止（`ParseSafe` 的 `catch` 无法捕获） |
| 9 | 子代理运行验证（共享平台，隔离目录） | `[P2-010]`：注入 `PermissionError` 后重新 `load()` → `ready=True`、健康 `.json`/`.bin` 均被删除；`[P2-011]`：运行期把 `resources` 换成目录联接 → `publish_resource`/`read_resource` 仍成功且作用于外部目录；`[P3-015]`：20 MiB 下载事件循环最大停顿 46.5 ms、完整发布 121.6 ms |
| 10 | 子代理运行验证（测试基础设施） | `tests.test_sharing` + `test_sharing_persistence` + `test_sharing_restart` → **Ran 31 tests，OK**；`$env:FINEDU_DEEPSEEK_KEY='sk-fake-testing-key-123456'` 下 `tests.test_framing` → **FAILED (failures=1)**（`test_framing.py:118`） |
| 11 | 官方文档只读核对（R1） | `https://api-docs.deepseek.com/api/list-models` 确认 `input_modalities`/`output_modalities` 等为可选字段（**未调用任何付费接口**） |
| 12 | 最终仓库状态复查 | `git status --porcelain=v1` → 仅 `?? CODE_REVIEW.md`；`git diff --name-only` 为空 |

### 9.2 执行中遇到的问题与处理（如实记录）

- **验证脚本的临时目录一度落在仓库内**：`tempfile` 在本 shell 未设置 `TEMP`/`TMP` 时回退到当前目录，产生 `tmp4jm8_bbs/` 与 `finedu-race-cwt8upjn/`。发现后已用受信任回收站命令（`mavis-trash`）移除，并确认 `git status` 恢复为仅 `?? CODE_REVIEW.md`。
- **Python 子进程无法在 `%LOCALAPPDATA%\Temp` 下创建目录**（沙箱限制，`PermissionError`），因此后续验证改用**仓库外、工作区内**的隔离目录 `C:\Users\akanexxxx\Documents\Project\.finedu-review-tmp\`，未污染仓库。
- `route_shadow.py` 首次运行因缺少 `auth.load()` 与 `X-FinEdu-Session` 头而失败（分别返回 `Unavailable` 与 403「拒绝访问。」）；补齐后得到决定性结果（请求由真实路由处理）。

### 9.3 尚未执行的验证（及原因）

| 未执行项 | 原因 | 影响 |
|---|---|---|
| `tests/ui_login.ps1`（默认 / `-StudyPreview` / `-SharingPreview` / `-UpdatePreviews`） | 任务允许无密钥 UI 自动化，但该脚本默认流程会覆盖仓库内正式预览截图（`Save-Preview` 写入 `images/*.png` 与 `desktop/obj/sidebar-compact.png`），并需先关闭用户可能正在运行的实例 | `[P2-013]`/`[P2-014]` 的结论基于静态调用链 + 等价 ASGI 实验，未实测脚本失败位置 |
| `dotnet run --project tests\StudyChecks\StudyChecks.csproj` | 会在仓库内生成 `bin/obj` | C# 断言（`StudyOffice`、`SharingChecks`）是否通过未验证 |
| 真实 DeepSeek 调用（含 `/models`） | 禁止调用付费模型与读取真实密钥 | R1（模态字段是否被省略）、`[P2-001]` 的真实发生频率未验证 |
| 在 Microsoft Word 中打开导出文件 | 会启动外部应用 | `[P2-006]` 的最终表现（提示修复/失败）未验证 |
| 真实远端共享服务 | 远端服务尚未实现 | 互操作性未验证 |
| 真实用户数据目录（`%LOCALAPPDATA%\FinEduApp`）读写 | 禁止使用真实用户数据 | 所有持久化验证均在隔离目录完成 |
| 跨进程并发（两个后端进程）与断电模拟 | 需要多进程/故障注入环境 | R3、R7 未验证 |

## 10. 审查覆盖清单

| 模块 | 状态 | 说明 |
|---|---|---|
| A 整体架构与前后端契约 | **已审查** | `api.py` 全文、路由与中间件、`Backend.cs` 客户端、错误映射、启动/退出/重启；发现 `[P2-002]`、`[P3-006]` |
| B 账户、登录与数据隔离 | **已审查** | `accounts.py`、`vault.py`、`api.py` 登录/登出/上下文、`LoginWindow`、`MainWindow` 切换与登出；发现 `[P2-004]`、`[P2-005]`、`[P3-001]`、`[P3-002]` |
| C AI 模型与任务调度 | **已审查** | `agent.py` 全文（目录、生成、调度、取消、工作流）、模型参数适配；发现 `[P2-001]`、`[P2-003]`、`[P2-008]`、R1 |
| D 子代理 Workflow | **已审查** | `parse_delegation`、`run_specialists`、`MAX_SUBAGENTS`、并行与依赖、失败与取消、工作流侧栏状态；未发现明确缺陷（上限 8、并行执行、失败隔离均有测试覆盖） |
| E 学习教练及学习档案 | **已审查** | `study.py` 全文、教练提示词、草案与审批、并发写锁、档案读取；发现 `[P2-001]`、`[P2-002]`、`[P2-003]` |
| F 共享平台 | **已审查** | `sharing.py` 全文（1034 行）+ `docs/sharing-api.md` 全文 + `SharingApi.cs`/`SharingView`；主代理通读 + 独立子代理契约复核；发现 `[P2-010]`、`[P2-011]`、`[P3-015]`、`[P3-011]`、R3、R7、R10 |
| G WPF 桌面端与交互逻辑 | **部分审查** | 主窗口、权限与审批、学生工作区、学习档案视图、交付、设置、登录、共享视图、`Backend.cs` 均已读；**未审查**：XAML 样式/布局细节、`DocumentWindow`、`RenameWindow`、`ModelSelector` 内部实现、键盘/可访问性（UIAutomation 契约）未逐项核对；未执行 UI 自动化 |
| H 文件、存储及数据可靠性 | **已审查** | `workspace.py`（SQLite + DPAPI）、`study.py` 原子写、`sharing.py` 原子写与启动清理、`Delivery`/`WorksheetDocx`/`StudyOffice`/`LatexOmml` 导出；发现 `[P2-005]`、`[P2-006]`、`[P2-007]`、`[P2-010]`、`[P2-011]`、R3 |
| I 性能与资源消耗 | **部分审查** | 轮询、任务保留（100 条/30 分钟）、记忆解密、共享平台大文件、UI 线程阻塞均已评估；**未做**系统级基准（内存泄漏、长对话、大文件 UI 卡顿的量化测量），仅共享平台事件循环停顿有实测数据 |
| J 测试与工程质量 | **部分审查** | 11 个 Python 测试模块、`StudyChecks`、`approval_mock.py`、`study_fixture.py` 通读；`ui_login.ps1`（1136 行）大部分通读，**中段约 4.2 KB 因输出截断未逐字读取**；文档一致性定向核对；发现 `[P2-013]`、`[P2-014]`、`[P3-010]`、`[P3-012]`、`[P3-013]`、`[P3-014]`、R4、R5、R6 |

**未审查范围汇总**（不以「已全量审查」掩盖）：

1. `HANDOVER.md` §3–§8 未逐字审阅（单行极长，仅定向检索）；`tests/ui_login.ps1` 中段约 4.2 KB 未逐字读取；
2. 桌面端 XAML 样式、`DocumentWindow`/`RenameWindow`/`ModelSelector` 内部实现、UIAutomation 可访问性契约未逐项核对；
3. `tests/StudyChecks` 未构建运行，`tests/ui_login.ps1` 未执行；
4. 未做系统级性能基准（内存泄漏、长对话、UI 卡顿量化）；
5. 未验证真实模型、真实 Word、真实远端服务与真实用户数据；
6. 未审查 `.tools/`、`images/`、`THIRD_PARTY_NOTICES.md` 等非功能资产。

## 附录：独立反向复核记录

报告完成后对全部 P0/P1/P2 重新做了一次反向复核，结论如下：

| 复核项 | 处理 |
|---|---|
| 是否真的能触发？ | `[P2-001]`、`[P2-004]`、`[P2-005]`、`[P2-007]`、`[P2-010]`、`[P2-011]`、`[P3-015]`、`[P2-014]` 有运行验证；`[P2-002]`、`[P2-003]`、`[P2-006]`、`[P2-008]`、`[P2-009]`、`[P2-013]` 为静态调用链验证（已在各条「验证方式」中标明）。**未发现无法触发的条目** |
| 是否遗漏其他层保护？ | 复核后修正了两处：① `[P2-005]` 最初被描述为「工作区快照也 503」，实测 `snapshot()` 不读记忆表，**已删除该表述**并改为「`/workspace` 不受影响、记忆注入失败被吞掉」；② `[P2-001]` 的「首行标记」与「截断半截标记」两个变体已合并为一条，避免重复计数 |
| 是否误解产品设计？ | `[P2-002]` 的 503 文案本身要求「重新生成」，属设计意图，报告中已明确说明「部分应用 + 草案不可重试」是异常恢复不足而非违背设计；`[P2-011]` 的触发需要本机同用户操作，报告中已注明「跨账户隔离未突破」与触发条件；`[P3-001]` 已降级为 P3 并说明「不构成越权」；`[P3-007]` 经复核确认为死代码（设置页只读，密钥变更本就需重新登录），未升级为功能缺陷；`[P2-001]` 复核后修正了变体范围：学习/记忆标记在「答案以标记开头」时**不会**泄漏（行首正则可匹配），只有评分 `split_grade` 需要前导换行；并把修复建议改为「剥离但不执行行内指令」，避免把用户粘贴或被提示词注入的标记当成指令执行 |
| 是否引用失效代码？ | 全部行号在写入前重新核对（`study.py`、`memory.py`、`workspace.py`、`agent.py`、`api.py`、`sharing.py`、`accounts.py`、`vault.py`、`MainWindow*.cs`、`StudentWorkspace.xaml.cs`、`SettingsWindow.xaml.cs`、`KeySettings.xaml.cs`、`Backend.cs`、`WorksheetDocx.cs`、`LatexOmml.cs`、`StudyOffice.cs`、`Delivery.cs`、`SharingApi.cs`、`SharingView.xaml.cs`、`tests/*`、`README.md`、`HANDOVER.md`、`docs/sharing-api.md`）；文档行号以 `grep` 精确确认 |
| 是否存在重复问题？ | 已合并：协议标记三类变体 → `[P2-001]`；UI 线程同步阻塞（交付生成 / 子进程退出）保留为两条（不同类）；文档不一致 5 处 → `[P3-010]`；测试质量 3 类 → `[P3-012]`/`[P3-013]`/`[P3-014]` |
| 是否夸大影响范围？ | 复核后**删除**了 `[P3-015]` 中「停顿约 2 秒会导致任务被误取消」的链路（轮询失败需请求超过 12 秒客户端超时，连续 3 次约 36 秒以上，未实测），并据此把该项由 P2 降为 P3；`[P2-006]` 删除「Word 报文件已损坏」的未验证表述与孤立代理项推断，可信度降为中；`[P2-011]` 区分「已实测的外部目录写入/读取」与「静态推断的外部文件删除」；`[P2-002]` 影响范围收窄为草案类指令（`profile`/`plan`/`report`）；`[P2-005]` 区分「实测的 `StorageFailure`」与「静态映射的 503」；`[P2-003]` 把「每 5 轮生成周报」更正为「每 5 轮触发一次阶段评价」；`[P3-002]` 明确「不涉及跨账户数据与密钥」 |
| 优先级证据是否充分？ | P0/P1 为 0 是如实结论（旧报告 2 条 P1 已修复）；`[P3-015]` 仅凭实测停顿（46–122 ms）定为 P3，不再引用未实测的取消链路；`[P3-001]` 由子代理建议的 P2 降级为 P3（隔离未突破）；`[P2-013]`/`[P2-014]` 虽为测试文件问题，但使文档记载的验收手段必然失败，定为 P2；`[P2-006]` 在「输出违反 XML 1.0 规范」这一已确认事实基础上保留 P2，可信度标为中 |

**最终确认**：除 `CODE_REVIEW.md` 外，未修改任何项目源文件、测试文件、文档或配置；验证过程产生的临时文件全部位于仓库外，仓库内曾出现的两个临时目录已移入回收站并确认 `git status --porcelain=v1` 仅剩 `?? CODE_REVIEW.md`。
