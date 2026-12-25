# 备课设计任务流：设计与接口契约（设计稿，未实现）

> 状态：**设计稿，尚未实现**。日期 2026-12-25。
> 目标：让教师在「备课设计」里输入一句话目标（如「帮我准备下周三初二数学公开课，主题是一次函数，45 分钟，参考工作区里的教材和上次考试情况」），
> 系统给出可执行计划，教师确认后按依赖逐步执行：读材料 → 分析学情 → 写教学设计 → 出练习 → 校验答案与公式 → 整理交付。
> 重点不是再加几个 Agent 角色，而是补上：可恢复的任务状态、工具调用、任务依赖、中间成果预览、人工确认节点、失败重试与局部重做、成果质量检查、交付文件。

## 0. 决策摘要

| 决策 | 结论 |
|---|---|
| 宿主 | 流程直接做进现有「备课设计」工作台（`desktop/TeachingDeskView.xaml(.cs)` 项目流），**不新建顶层入口**；三阶段继续作为人工确认节点 |
| 计划来源 | 模型提出计划（严格 JSON），教师在页内编辑并确认后执行 |
| 编排位置 | 步骤执行器在**桌面端**（`TeachingTaskRunner`，独立类，备课设计是第一个宿主）；服务端只新增「结构化计划 / 结构化步骤」两条路由 |
| 工具 | 工具步骤由桌面端确定性执行（读工作区文件、提取文本、数学校验、排版交付）；模型只产出结构化内容，**不能自造工具** |
| 读文件授权 | 按现有工作区权限模式放行：标准模式不读；工作区内修改可读、写入需确认；允许完全存取可读并可写入「AI 输出」 |
| 交付 | P0 只交付 Markdown + Word（`WorksheetDocx`）；不做 pptx / xlsx |
| 状态持久化 | 桌面端持久化（计划与步骤状态进 `teaching-projects.json`，产物落项目任务目录）；服务端不新增任务存储 |
| 交付目录 | 任务目录内 `<TaskFolder>/delivery/`（已决，见第 11、15 节） |
| 过期步骤 | 已确认下游标 `Stale` 后**只提示**，由教师决定是否重跑（已决，见第 9、15 节） |
| 读文件授权补充 | 明示将被读取的绝对路径，但**不额外要求「本次任务允许读取」勾选**，按权限档位放行（已决，见第 6、15 节） |
| 练习与答案格式 | `generate` 强制按固定小节输出（`## 练习` / `## 参考答案`），`verify` 按小节确定性抽取（已决，见 5.1、5.2） |
| 提示词分学科 | P0 用单一通用 `PLAN_ROLE` / `STEP_ROLE`，分学科版本留 P1（默认，未获明确指示，可推翻） |

## 1. 目标与非目标

**P0 目标**（对应八项能力）：可恢复的任务状态、工具调用、任务依赖关系、中间成果预览、人工确认节点、失败重试与局部重新生成、最终成果质量检查、交付文件。

**P0 非目标**：pptx / xlsx 交付；学生端使用；离线使用；跨设备与共享；写入学习档案 / 学习记忆 / 会话历史；模型自由工具循环；无人值守长跑（确认节点必须有人）；服务端读取工作区文件。

## 2. 现状与复用点

| 能力 | 已有实现（直接复用） | 仍需新增 |
|---|---|---|
| 任务状态持久化 | `TeachingStore`（整库 JSON，临时文件 + 覆盖移动，损坏文件转 `.corrupt`）；`TeachingProject` 各阶段草稿 / 确认 / 修改意见 / 错误 | 计划与步骤状态字段、步骤恢复规则、产物索引 |
| 模型调用 | `Backend.Submit` + `GET/DELETE /jobs/{id}` 轮询与取消、流式预览、`RecordProgress` | 两条严格 JSON 路由（计划 / 步骤），沿用 `/practice/*` 的 `system_override` + 一次重试范式 |
| 依赖关系 | `WorkflowStep.depends_on`（仅子代理单轮委派，内存态、结果截断 1200 字） | 计划 DAG 校验与拓扑调度（可并行、可恢复） |
| 中间成果预览 | `MarkdownView`、`OfficePreview.Render`（docx / xlsx / pptx → Markdown）、`DocumentWindow` | 产物列表与预览入口 |
| 人工确认 | 现有「确认教案，进入配套练习 →」「确认练习，进入作业点评 →」「确认并保存点评报告」+ 修改意见重改 | 计划确认；独立产物的通过 / 驳回 |
| 重试与局部重做 | `RunStageAsync(revise)` 按阶段重改；教材工作台按阶段 / 章节重试 | 步骤级重试与下游 stale 标记 |
| 质量检查 | `POST /local/tools/execute`（`calculator / symbolic / numerical`，带 `verification.passed` 独立复核；在线会话亦可调用） | 练习题与参考答案的对照校验、公式配平检查 |
| 交付文件 | `WorksheetDocx.BuildDoc(brand, title, markdown)`、`DeliveryBuilder`（md / docx / png）、`ExportDocx` | 任务级交付目录 + `manifest.json` |
| 读工作区文件 | `HomeContextStore`（`AccountRoot/home-context.json`：所选工作区 + 权限模式）、`FileBrowser` / `FileDrawer`、`ImportRefFileClick`（仅 txt / md，追加到参考材料并保留末 12000 字） | 多格式提取矩阵、权限复核、路径安全 |

## 3. 数据模型（桌面端）

### 3.1 `TeachingProject` 新增字段

| 字段 | 类型 | 说明 |
|---|---|---|
| `TaskGoal` | string ≤ 600 | 教师输入的任务目标；空表示未启用任务流 |
| `TaskState` | enum | `None / Planning / PlanReview / Running / Waiting / Done / Failed / Cancelled` |
| `TaskWorkspaceId` / `TaskPermission` | string | 创建任务时从 `home-context.json` 快照；每次读文件前复核当前值 |
| `TaskFolder` | string | 项目任务目录（默认 `<AccountRoot>/teaching/<projectId>/`） |
| `Plan` | `TeachingTaskPlan?` | `{Version, ProposedAt, Model, Effort, Summary, Steps[], Approved, ApprovedAt}` |
| `Artifacts` | `List<TeachingArtifact>` | 产物索引（内容在文件，不在 JSON 里） |
| `TaskUsage` | `JobUsage?` | 各步骤用量汇总 |

### 3.2 `TeachingTaskStep`

| 字段 | 类型 | 说明 |
|---|---|---|
| `Id` | `s1..s12` | 计划内唯一 |
| `Kind` | enum | `ReadFiles / Analyze / Generate / Verify / Assemble`（白名单） |
| `Title` / `Purpose` | string ≤ 40 / ≤ 200 | 展示与提示词用 |
| `DependsOn` | string[] | 依赖步骤 id，必须无环 |
| `Gate` | bool | 是否需要人工确认（默认规则见 4.3） |
| `Target` | enum? | `Generate` 专用：`Design / Exercise / Review / Activity / Checklist / AnswerKey` |
| `State` | enum | `Pending / Running / Review / Approved / Rejected / Error / Skipped / Cancelled / Stale` |
| `Attempts` | int | 已执行次数 |
| `Inputs` / `Outputs` | string[] | 产物 id |
| `Feedback` | string ≤ 2000 | 驳回 / 重做意见 |
| `Error` | string | 固定中文文案 |
| `StartedAt / FinishedAt` | string | ISO 时间 |
| `Usage` | `JobUsage?` | 该步用量 |

### 3.3 `TeachingArtifact`

`{Id, StepId, Name, Kind(markdown|docx|report|excerpt), RelativePath, Bytes, Sha256, CreatedAt, Approved}`。
产物文件落 `<TaskFolder>/artifacts/<stepId>/<Name>`；单文件 ≤ 2 MiB。

### 3.4 存储与恢复

- 计划、步骤状态、产物索引随 `TeachingStore.Save` 原子写；产物文件先写临时文件再替换。
- 体积：project JSON 中任务相关部分 ≤ 256 KB，超限只保留元数据与路径。
- **恢复规则**：打开项目时 `Running` 步骤一律置 `Error`，文案「应用上次退出时任务已中断，请重试。」，**不自动重发**；`Review` 步骤保持等待确认；`Pending` 不动。
- **唯一来源**：步骤产物是内容的唯一来源；阶段草稿（`DesignDraft / ExerciseDraft / ReviewDraft`）在步骤完成时由产物写入，重跑会覆盖草稿并把该阶段 `*Confirmed` 置回 `false`（与现有 `RunStageAsync` 完成时一致）。

### 3.5 状态机

任务：`None → Planning → PlanReview → Running ⇄ Waiting → Done`；任意运行态可 `→ Cancelled`；`PlanReview → Planning`（改目标重出计划）。

步骤：

| 当前 | 触发 | 下一状态 | 副作用 |
|---|---|---|---|
| `Pending` | 依赖全部 `Approved` 且调度器取到 | `Running` | 落盘、提交作业 |
| `Running` | 模型 / 工具成功，`Gate=true` | `Review` | 落盘产物、写入阶段草稿 |
| `Running` | 成功，`Gate=false` | `Approved` | 同上，并解锁下游 |
| `Review` | 通过 | `Approved` | 解锁下游 |
| `Review` | 驳回（带意见） | `Rejected` | 保留产物与意见 |
| `Rejected / Error / Stale` | 重试 | `Pending` | `Attempts+1`，意见进入提示词 |
| `Running` | 取消 / 应用退出 | `Cancelled / Error` | 取消作业；下游 `Skipped` |
| 任意 | 上游重跑导致输入变化 | `Stale` | 已确认下游保持内容但标记过期并提示 |

## 4. 计划协议

### 4.1 提出计划（模型）

`POST /teaching/plan` → 202 → 轮询 `GET /jobs/{id}` → `result.plan`：

```json
{
  "summary": "一次函数公开课：读教材与上次考试 → 学情分析 → 教学设计 → 课堂练习 → 答案校验 → 交付",
  "steps": [
    {"id": "s1", "kind": "read_files", "title": "读取教材与考试材料", "purpose": "提取一次函数章节要点与上次考试错题分布",
     "dependsOn": [], "gate": false},
    {"id": "s2", "kind": "analyze", "title": "分析学情与重难点", "purpose": "由材料得出教学重点、难点与易错点",
     "dependsOn": ["s1"], "gate": false},
    {"id": "s3", "kind": "generate", "target": "design", "title": "编写教学设计", "purpose": "45 分钟公开课教案",
     "dependsOn": ["s2"], "gate": true},
    {"id": "s4", "kind": "generate", "target": "exercise", "title": "生成课堂练习", "purpose": "配套练习与参考答案",
     "dependsOn": ["s3"], "gate": true},
    {"id": "s5", "kind": "verify", "title": "检查答案与公式", "purpose": "确定性校验参考答案与公式配平",
     "dependsOn": ["s4"], "gate": false},
    {"id": "s6", "kind": "assemble", "title": "整理交付文件", "purpose": "生成交付目录与清单",
     "dependsOn": ["s3", "s4", "s5"], "gate": true}
  ]
}
```

校验：`1 ≤ steps ≤ 12`；id 唯一且形如 `s1..s12`；`dependsOn` 必须存在且无环（拓扑排序失败即整体无效）；`kind` ∈ 白名单；`target` 仅 `generate` 可用；解析失败用 `RETRY_HINT` 严格重试一次，仍失败则任务失败。

### 4.2 教师编辑与确认

P0 允许：**删除步骤、切换 `gate`、改标题与目的、选择要读取的文件**。不允许新增任意 `kind`（P1 再放开为「从白名单添加」）。确认后 `Plan.Approved = true`，进入 `Running`。

### 4.3 gate 默认规则

`gate=true`：`generate`（教学设计 / 练习 / 点评 / 活动设计 / 准备清单 / 参考答案）与 `assemble`；`gate=false`：`read_files`、`analyze`、`verify`。教师可逐项改。

**确认不重复**：阶段类产物（`target = design / exercise / review`）的通过动作就是现有阶段按钮（「确认教案，进入配套练习 →」等），不新增第二套确认；独立产物（活动设计 / 准备清单 / 参考答案 / 交付目录）用任务卡上的通过 / 驳回。

## 5. 步骤类型与工具（桌面端执行）

| kind | 输入 | 动作 | 产物 | 调模型 | 权限 |
|---|---|---|---|---|---|
| `read_files` | 教师选中的工作区文件 | 提取文本：`.md/.txt` 直接读；`.csv/.tsv` → `OfficePreview.DelimitedToMarkdown`；`.docx/.xlsx/.pptx` → `OfficePreview.Render`；`.pdf` → `POST /files/extract`（后端 `pypdf`）；图片 → 附件上传 | `excerpt`（Markdown，带来源文件名与截断标记） | 否 | 按第 6 节 |
| `analyze` | 上游 excerpt + 目标 | `POST /teaching/step`（kind=analyze） | `report`（学情 / 重难点） | 是 | — |
| `generate` | 上游产物 + 阶段参数 | `POST /teaching/step`（kind=generate, target）；`exercise` / `answer_key` 须合 5.1 固定小节 | Markdown；阶段类写入对应草稿 | 是 | — |
| `verify` | 练习与参考答案产物 | 按 5.1 抽取题目与答案 → 按 5.2 提交 `POST /local/tools/execute`；检查 `$ / $$` 配平、题号一一对应、题量与答案数一致 | `report`（逐题 通过 / 不通过 / 无法判定 + 工具回执摘要） | 否 | — |
| `assemble` | 已确认产物 | `.md` 原样 + `WorksheetDocx.BuildDoc` 排版 + `manifest.json` | 交付目录 | 否 | 同步到工作区按第 6 节 |

提示词预算：每个模型步骤的提示词按「目标 + 上游产物摘录」组装，摘录按预算裁剪并标注（沿用教材工作台 `_prompt_budget` 思路）；隐藏协议行（`FINEDU_*`）在写入产物前剥离。

### 5.1 练习与参考答案的固定小节（强制，已决）

`generate` 的 `target = exercise` 产物必须包含两个二级小节，标题逐字为 `## 练习` 与 `## 参考答案`；题号用三级标题 `### 第 N 题`，从 1 连续编号，两处题号一一对应：

```markdown
## 练习

### 第 1 题
（题干，可含 $...$ / $$...$$ 公式）

### 第 2 题
（题干）

## 参考答案

### 第 1 题
答案：x = 2
解析：（可省略）

### 第 2 题
答案：12
```

规则：

- 每题答案**独占一行**，以 `答案：` 开头；解析、评分标准等写在其后其它行，不参与抽取。
- 答案行内容是**可判定表达式**时写成纯算式或单等式（如 `12`、`3/4`、`2^3 + 1`、`x = 2`、`2x + 1`）；文字答案、证明、作图题照常写文字，校验时归入「无法判定」。
- 若计划另有 `target = answer_key` 步骤，其产物只需 `## 参考答案` 小节，题号与练习产物一致；`verify` 以「练习产物 + 参考答案产物（若有）」为输入。
- **不合规即失败**：`generate` 完成时按上述规则校验结构，不合规用 `RETRY_HINT` 严格重试一次；仍不合规则该步 `Error`（文案见第 12 节），不产出半成品，也不放宽为「尽力抽取」。
- 范围仅限任务流内的 `generate` / `verify` 步骤：任务流里 `target = exercise` 写入的阶段草稿同样带这两个小节（教师在阶段页看到的就是产物原文）；`TaskState == None` 时现有练习生成与三阶段流程的输出格式不变（回归要求见第 13 节）。

### 5.2 表达式抽取与工具映射（`verify`）

抽取：按 5.1 定位 `## 参考答案` 下每个 `### 第 N 题` 的首个 `答案：` 行；剥掉 `$$` / `$` / `\(...\)` / `\[...\]` 包裹与首尾空白后**原样**作为表达式，不做代数改写、不替模型补括号。`backend/math_tools._normalize_math` 已负责 `\frac` / `\sqrt` / `\cdot` / `°` / `^` / 全角括号等归一化；残留其它 LaTeX 命令会得到 `parse_error`，归入「无法判定」并在报告里回显工具原文。

工具映射（入参以 `GET /local/tools` 的 `tool_catalog()` 为准）：

| 答案形态 | 工具 | 入参 |
|---|---|---|
| 纯数值 / 算式（`12`、`3/4`、`2^3 + 1`、`sin(30°)`） | `calculator` | `expressions` 批量（每批 ≤ 10）或 `expression`；`angle_unit` 按题面（默认 `rad`） |
| 含未知数的等式、化简、展开、因式分解、求导 / 积分 | `symbolic` | `operation` ∈ `simplify / expand / factor / differentiate / integrate / solve`；`solve` 可直接传 `a = b` |
| 非线性求根、定积分、极值、线性方程组 | `numerical` | `operation` ∈ `solve / integrate / minimize / linear_system` |

判定：以回执 `ok` 与 `verification.passed` 为准（批量看 `verification.all_items_passed` 与 `items[]`），`error.code` 决定结论分类（见第 10 节）。既有上限：表达式 1–1000 字符、AST ≤ 256 节点、括号嵌套 ≤ 40 层、单批 ≤ 10 条、工具请求体 ≤ 12,000 字节；超限不重试，直接「无法判定」。

## 6. 权限与文件安全

权限来源：`AccountRoot/home-context.json`（桌面已有，`HomeContextData.Permission` + `SelectedWorkspaceId`）。任务创建时快照，**每次读文件前按当前权限复核**；权限被下调则 `read_files` 失败并提示，不静默缩小范围。

| 模式 | 读工作区 | 写工作区 |
|---|---|---|
| 标准模式 | 不读；`read_files` 置 `Skipped` 并提示「当前为标准模式，未读取工作区文件；可切换到「工作区内修改」后重试。」 | 不写；产物只在任务目录 |
| 工作区内修改 | 可读所选工作区内文件（只读） | 需二次确认后才同步到工作区（沿用现有文案） |
| 允许完全存取 | 可读 | 可同步到所选工作区的「AI 输出」目录（仅此目录，沿用现有文案） |

**读取范围明示（已决）**：计划确认页与每个 `read_files` 步骤都显示将被读取的文件名与**绝对路径**（可见文本），教师可据此取消选择；**不额外要求「本次任务允许读取」勾选**——是否可读完全由上表权限档位决定，标准模式仍不读。自定义工作区（任意本地文件夹）按同一规则处理，不因目录不在默认位置而追加授权步骤。

路径安全：只允许所选工作区根内的常规文件；拒绝 `..` 穿越、符号链接 / 目录联接逃逸；单文件 ≤ 8 MiB、每步 ≤ 8 个文件、提取文本合计 ≤ 200,000 字符（超限裁剪并标注）；不写日志正文、不上传第三方。账户隔离：任务目录与产物都在当前账户根内。

## 7. 后端接口契约（P0 新增最小集）

仅 `teacher` 在线可用；学生 403 `仅教师账户可使用备课任务流。`；离线令牌被中间件拦为 403 `离线模式仅允许查看个人资料。`；请求体上限 `TEACHING_BODY_LIMIT = 400_000` 字节（与练习闭环一致）；轮询 / 取消复用 `GET /jobs/{id}`、`DELETE /jobs/{id}`。

| 方法与路径 | 请求 | 成功 / 要点 |
|---|---|---|
| `POST /teaching/plan` | `{goal(1–600), subject≤60, grade≤60, topic≤200, duration≤30, files:[{name≤120, kind, chars≤200000}], model, effort}` | 202；`result:{plan:{summary≤300, steps:[…]}}`；计划无效 422 `任务计划无效，请调整目标后重试。` |
| `POST /teaching/step` | `{kind:'analyze'|'generate', target, goal, title≤40, purpose≤200, inputs:[{name, text≤60000}], feedback≤2000, model, effort}` | 202；`result:{markdown}`；解析失败严格重试一次；空结果 502 `模型未返回有效内容，请重试。` |
| `POST /files/extract` | `{name, data(base64) ≤ 8 MiB}`，扩展名 `.pdf / .txt / .md` | 200 `{text, pages, truncated}`；不支持 415 `暂不支持该文件格式。`；损坏 / 加密 422 `文件无法读取，请检查后重试。` |

复用：`POST /local/tools/execute`（`calculator / symbolic / numerical`，回执 `{ok, result, verification:{passed, independent, method}, error:{code, message, retryable}}`）、`POST /attachments`（图片 / PDF 作为附件）。

实现范式沿用 `backend/practice.py` + `Scheduler.submit(..., practice=…)` / `_run_practice`：独立系统提示（`system_override`）、严格 JSON、一次重试，不经过旧评分 / 记忆标记 / 教练隐藏指令解析。

## 8. 桌面端界面与 UIA 契约

位置：备课设计阶段页顶部新增「任务目标」卡（阶段条、阶段页脚、左侧项目列表不变）。

| AutomationId | 含义 |
|---|---|
| `TeachingTaskGoal` | 目标输入框（≤ 600 字） |
| `TeachingTaskPlanStart` | 「生成任务计划」 |
| `TeachingTaskPlanList` | 计划步骤列表（Name「任务计划」） |
| `TeachingTaskStep_<id>` | 单步行（序号、标题、目的、依赖、状态徽章） |
| `TeachingTaskGate_<id>` | 该步是否需要确认的开关 |
| `TeachingTaskFiles_<id>` | 该步要读取的工作区文件选择；行内可见文本含文件名与绝对路径（无额外授权勾选） |
| `TeachingTaskPlanApprove` / `TeachingTaskPlanEdit` | 确认计划 / 返回编辑 |
| `TeachingTaskRun` / `TeachingTaskCancel` | 继续执行 / 取消 |
| `TeachingTaskRetry_<id>` | 重试该步 |
| `TeachingTaskApprove_<id>` / `TeachingTaskReject_<id>` / `TeachingTaskFeedback_<id>` | 独立产物的通过 / 驳回 / 意见 |
| `TeachingTaskArtifact_<artifactId>` | 产物预览（Markdown 用 `MarkdownView`，docx 用 `OfficePreview`） |
| `TeachingTaskDeliver` / `TeachingTaskOpenFolder` / `TeachingTaskSyncWorkspace` | 整理交付 / 打开交付目录 / 同步到工作区（按权限） |
| `TeachingTaskStatus` | 状态行（复用 `TeachingStatus` 亦可） |

记录行、步骤产物内容、校验明细无独立 AutomationId，用可见文本读取；与现有约定一致（见 HANDOVER §8）。

## 9. 执行模型

- **拓扑调度**：依赖全部 `Approved` 才可运行；无依赖步骤可并行，并行度 ≤ 2；每步开始前与结束后各落盘一次。
- **取消**：`TeachingTaskCancel` 取消运行中作业（`DELETE /jobs/{id}`），步骤 `Cancelled`、下游 `Skipped`。
- **重试**：只重跑该步；其下游未确认步骤回到 `Pending`，已确认下游标 `Stale` 并**只提示**（已决：不自动重跑，由教师逐项决定是否重跑）。
- **超时**：单步模型调用 10 分钟；任务本身不设超时（可在确认节点跨天等待）。
- **用量**：每步记录 `JobInfo.Usage`，任务卡显示合计。

## 10. 质量检查（P0 范围）

`verify` 只做**确定性**检查：按 5.1 固定小节抽取题目与答案 → 可判定表达式按 5.2 提交 `calculator / symbolic / numerical` 复核（以 `verification.passed` 为准）、`$ / $$` 配平、题号一一对应、题目与答案数量一致、题量与命题要求一致。

逐题结论只有三种：

| 结论 | 判定 |
|---|---|
| 通过 | 工具 `ok=true` 且 `verification.passed=true` |
| 不通过 | `error.code = verification_failed`（工具自检拦截） |
| 无法判定 | 答案为文字 / 证明 / 作图；表达式为空或超 1000 字符；`parse_error` / `invalid_arguments` / `unsupported_operation` / `domain_error` / `unknown_tool`；超出 `MAX_VERIFY_ITEMS` 的部分 |

「无法判定」**不算失败**，但报告必须写明原因与工具原文；`verify` 步骤本身只在结构损坏（抽不到 `## 练习` / `## 参考答案`、题号不对应、缺 `答案：` 行）时置 `Error`。verify 不判断答案与题面是否相符——那属于人工判断。

明确不做：教学目标一致性、难度合理性、事实正确性——这些必须人工判断。

校验不通过时只产出报告，不自动改写内容；教师可据此带意见重跑 `generate`（报告作为反馈进入提示词）。

## 11. 交付（P0）

目录：`<TaskFolder>/delivery/`（已决：放任务目录内，不与练习生成的 `deliveries/` 混放，随任务删除一并清理）。

```text
一次函数公开课/
├── 教学设计.docx
├── 学生练习卷.docx
├── 教师参考答案.docx
├── 课堂活动设计.md
├── 教学准备清单.md
└── manifest.json
```

`manifest.json`：`{version:1, taskId, title, createdAt, model, effort, files:[{name, kind, sourceStep, bytes, sha256}]}`；不含令牌、密钥、绝对路径与提示词正文。docx 由 `WorksheetDocx.BuildDoc` 排版（公式为原生 OMML）；md 原样复制。P0 不生成 pptx / xlsx。

按固定小节拆分（已决）：`学生练习卷.docx` 只含 `## 练习` 小节；`教师参考答案.docx` 含 `## 参考答案` 小节（可附题干）。`assemble` 从练习产物按 5.1 的小节标题切分后再交给 `WorksheetDocx.BuildDoc`，不靠模型重写；切不出两个小节时该步 `Error`，不交付缺答案或带答案的练习卷。

## 12. 限制常量与错误文案

| 常量 | 值 |
|---|---|
| `MAX_STEPS` | 12 |
| `MAX_GOAL` | 600 |
| `MAX_TITLE / MAX_PURPOSE / MAX_SUMMARY` | 40 / 200 / 300 |
| `MAX_FEEDBACK` | 2000 |
| `MAX_FILES_PER_STEP` / `MAX_FILE_BYTES` | 8 / 8 MiB |
| `MAX_EXCERPT_CHARS` | 200,000 |
| `MAX_ARTIFACT_BYTES` | 2 MiB |
| `STEP_TIMEOUT` / `MAX_PARALLEL_STEPS` | 600 s / 2 |
| `TEACHING_BODY_LIMIT` | 400,000 |
| `MAX_VERIFY_ITEMS` | 40（单步最多校验的题数，超出部分标「无法判定」并注明） |

固定文案：`仅教师账户可使用备课任务流。` / `离线模式仅允许查看个人资料。` / `任务计划无效，请调整目标后重试。` / `模型未返回有效内容，请重试。` / `应用上次退出时任务已中断，请重试。` / `当前为标准模式，未读取工作区文件；可切换到「工作区内修改」后重试。` / `暂不支持该文件格式。` / `文件无法读取，请检查后重试。` / `练习与参考答案格式不符合要求，请重试。`

## 13. 测试计划

- **后端** `tests/test_tasks.py`：计划 JSON 校验（数量、id、环检测、kind 白名单、gate 默认）、严格重试、步骤结构化解析与空结果、`/files/extract` 限额与错误、固定小节校验（缺小节 / 题号不对应 / 缺 `答案：` 行 → 严格重试一次后失败）、教师 / 学生 / 离线权限。
- **桌面**：计划编辑与确认、依赖调度与并行、取消与重启恢复、局部重试与下游 stale（只提示不自动重跑）、产物预览、交付目录与 manifest、练习卷 / 答案卷按小节拆分、权限三档行为；建议新增 `tests/TaskChecks`（或并入 `TeachingChecks`）+ UIA 冒烟。
- **回归**：`TaskState == None` 时备课设计行为与今天完全一致；现有 `tests.test_*` 与三阶段流程不受影响。

## 14. 分期与验收

| 阶段 | 内容 |
|---|---|
| **P0（本设计范围）** | 计划提出 + 教师编辑确认 + 五类步骤 + 三阶段确认复用 + `verify` + 交付 md/docx + 持久化 / 恢复 / 重试 |
| P1 | 步骤内由模型选择要读的文件（受限工具循环）、pptx 课件、xlsx 成绩分析、产物版本历史与对比、从白名单新增步骤 |
| P2 | 服务端持久化任务（关闭应用后继续跑）、任务模板库（公开课 / 单元复习 / 试卷讲评）、质量评分卡 |

**P0 验收**：给定工作区里的教材 PDF 与上次考试 xlsx，加一句目标 → 生成计划 → 教师确认 → 产出上节五个交付文件与 `manifest.json`；中途关闭应用后重开可从中断处继续；改一步只重跑一步；标准模式下不读取任何工作区文件；练习产物含 `## 练习` / `## 参考答案` 固定小节，答案卷与练习卷题号一致。

## 15. 已决事项与遗留问题

**已决（2026-12-25 教师确认）**

1. 交付目录：任务目录内 `<TaskFolder>/delivery/`，不沿用 `deliveries/`（见第 11 节）。
2. 过期步骤：已确认下游标 `Stale` 后只提示，由教师决定是否重跑，不自动重跑（见第 9 节）。
3. 读文件授权：明示将被读取的绝对路径，但**不额外要求「本次任务允许读取」勾选**，按权限档位放行（见第 6 节）。
4. 练习与答案格式：`generate` 强制按固定小节输出，`verify` 按小节确定性抽取，不合规即失败（见 5.1、5.2、第 10 节）。

**遗留**

5. 计划与步骤的系统提示词（`PLAN_ROLE` / `STEP_ROLE`）是否按学科分版？**默认**：P0 用单一通用提示词，分学科版本留 P1；未获明确指示，按默认执行，随时可推翻。
