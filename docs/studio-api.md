# FinEdu Studio · 会话、整理本与本地导出 API

> 范围：独立加密的 `sessions.sqlite3` 与 `notebook.sqlite3`（不修改 `learning.sqlite3` 或账户库表结构）、学生整理本、学生会话三动作、教师课题四入口、本地导出数据。所有 `/studio` 路由要求现有的 `X-FinEdu-Session` 与 `X-FinEdu-Auth`；离线租约可读写 `/studio` 本地数据，但 `/jobs` 仍需在线密钥。角色由现有账户体系决定：`username == "teacher"` 为教师，其余为学生的同时，以账户根目录 + 角色分目录 + DPAPI entropy 隔离演示身份（空 profile）与真实账户。

## 1. 存储与边界

- 路径：`<accountRoot>/studio/<student|teacher>/sessions.sqlite3`（会话、轮次、消息、建议、识别元数据、轮次附件元数据表 `turn_attachments`）与 `<accountRoot>/studio/<student|teacher>/notebook.sqlite3`（仅学生整理本：条目、标签、来源快照、资产元数据），两个库彼此独立、不共享表；图片资产位于 `<accountRoot>/studio/<student|teacher>/assets/<assetId>.dpapi`。账户根目录：演示账户为数据根，其他账户为 `profiles/<profile>`。同根下学生、教师分别使用不同目录与不同 entropy。
- 内容全部加密：会话标题/元数据、用户问题、引用、参考摘要、回答、建议、整理本条目、标签名、来源快照均通过 Windows DPAPI 写入 BLOB；明文仅保留主键、序号、排序时间、状态等检索所需最小元数据。图片为独立文件 `<...>/assets/<assetId>.dpapi`，同样由该账户角色的 DPAPI entropy 保护。
- entropy 至少绑定：固定域字符串 + 账户 salt + username + role。
- 不写入 `learning.sqlite3`；整理本不自动注入学习档案/学习记忆/教练。Studio 生成对学习侧的写入仅限学生三动作的显式 P1 通道（见 §2「AI 生成」：coach 的 `FINEDU_STUDY` 草稿/指令、practice 的 `FINEDU_MEMORY`、review 的 `FINEDU_GRADE`）；`/studio/import` 不写学习侧任何数据。会话删除只清理本模块的会话、轮次、消息、建议、附件元数据与图片资产，不删除学习记忆、学习档案或整理本。

## 2. 会话与轮次

动作映射：

| 角色 | action | 标签 | 旧 `/jobs` mode |
|---|---|---|---|
| student | coach | 学习教练 | coach |
| student | practice | 练习生成 | quiz |
| student | review | 作业点评 | review |
| teacher | discussion | 备课讨论 | tutor |
| teacher | design | 备课设计 | lesson |
| teacher | exercise | 练习生成 | quiz |
| teacher | feedback | 作业点评 | review |

默认标题：学生 `综合 · 未分类`（subject 综合、topic 未分类）；教师 `未分类 · 未设置 · 未命名课题`。创建时传入 `title` 或 `subject/stage/topic` 视为用户明确编辑，首轮回答不再自动改名；未明确编辑时，仅第一次完成的回答可用识别出的字段自动命名一次，此后任何轮次都不自动改名。学生后续识别到新科目时可更新未手改的 `subject`（主科目标签用最近一科）与 `topic`，但不再自动改标题。教师识别字段在首次自动命名时填入，后续不改；手改字段始终以用户为准。隐藏识别缺失/非法时保留上述明确默认值，不中断回答。

### `GET /studio/sessions?page=1&pageSize=20&query=`
返回 `{role, items, page, pageSize, total, hasMore}`，按 `updatedAt` 倒序；`SessionSummary` 字段：`id,title,subject,stage,topic,kind,createdAt,updatedAt,turnCount,messageCount,lastAction,lastActionLabel`。`query` 可匹配标题/科目/主题/知识点。

### `POST /studio/sessions` → 201
Body：`{title?, subject?, stage?, topic?}`（均可选，空串视为未给）。返回 `{session: SessionSummary, turns: []}`。

### `GET /studio/sessions/{sid}`
返回 `{session, turns, turnTotal}`，`turns` 为最新最多 100 轮、按 ordinal 升序；每条 `TurnView` 含 `userMessage` 与可空 `assistantMessage`。

### `GET /studio/sessions/{sid}/turns?page=1&pageSize=50`
`page=1` 为最新一页；页内按 ordinal 升序。返回 `{items, page, pageSize, total, hasMore}`。

### `PATCH /studio/sessions/{sid}`
Body 可含 `title,subject,stage,topic` 的任意子集；非空、trim、长度上限 title 80 / 其他 40；返回 `{session}`。学期/学段字段按角色允许，不适用字段忽略。用户修改字段后标记为手改。

### `DELETE /studio/sessions/{sid}`
默认桌面后端通过删除钩子将会话移入本地回收站，保留原始 ID 和轮次以便恢复。返回值包含 `deleted`、`id`、`alreadyTrashed`。独立嵌入 Studio 路由而不提供删除钩子时会调用底层直接删除方法。

### 对象结构
`TurnView`：`{id, sessionId, ordinal, action, actionLabel, state: queued|running|completed|failed|cancelled, isFollowUp, targetTurnId, createdAt, completedAt?, error?, userMessage, assistantMessage, attachments:[{name,kind,size}]}`。`attachments` 为用户本轮附件的名称/类型/大小（仅名称元数据，见下），无附件时为 `[]`。
`MessageView`：`{id, turnId, sessionId, ordinal, role: user|assistant, action, actionLabel, content, quote?, contextSources?: [{kind,label}], suggestion?, createdAt}`；用户消息另含 `attachments:[{name,kind,size}]`。用户消息的 `content` 为当前问题正文；引用文本单独在 `quote`，参考材料仅保留来源标签与标签（不把参考摘要原文再写入消息正文）；助手消息 `content` 仅可见正文，不含任何隐藏标记/思考过程。学生助手消息可带 `suggestion`；教师永不为建议生成或保存建议。

### `POST /studio/sessions/{sid}/turns` → 201
开始一轮（先保存用户消息，再单独提交 `/jobs`）。Body：
```
{ action, prompt(1..8000), quote?(<=2000), context?: [{kind,label,excerpt}],
  followUp?: bool=false, targetTurnId?: string|null, attachmentIds?: [string] }
```
- action 必须属于会话角色。`context` 最多 5 项，excerpt 1..1200 字、总长 ≤4000 字；仅允许：学生 coach 用 `profile`，学生 practice 用 `memory`；其他情况 `context` 必须为空。教师不得携带学生画像/记忆。`quote` 为纯文本，随问题保存，一次一个，切换会话由前端清空；不进入学习档案/记忆/整理本。
- `attachmentIds`：可选，最多 4 个、不可重复，来自现有在线 `POST /attachments` 返回的 `id`；服务端用 `AttachmentStore.select(owner, ids)` 校验归属与未过期（失效/不属于本人 → 409 `附件已失效，请重新上传。`；离线租约或非法结构 → 422/409）。Studio 只把 `id/name/kind/size/mediaType` 存入独立库 `turn_attachments`（名称 DPAPI 加密；不存原图/base64/正文），`turn.attachments` / `turn.userMessage.attachments` 仅返回 `[{name,kind,size}]`，历史与导出同样只含名称。未带 `attachmentIds` 等同于无附件。
- `followUp=true`：必须指向一条已完成、有可见回答的结果。教师一次性动作（design/exercise/feedback）追问时：若给 `targetTurnId` 则校验其为本会话已完成结果；未给且本会话只有一个已完成一次性结果则取它，多个则 409 `同一课题有多个结果，请指定要追问的结果。`，没有则 409。学生追问默认取同 action 最近一条已完成结果。`targetTurnId` 不可指向 pending/failed。
- 新建轮次时清理本会话先前所有建议（`suggestion=null`）。
- 返回 `{turn: TurnView(含 userMessage, assistantMessage:null, state:"queued"), session}`。

### `GET /studio/turns/{tid}` → `{turn: TurnView}`

### `POST /studio/turns/{tid}/fail`
Body `{error? (<=200), state? ("failed"|"cancelled")}`；仅当轮次仍为 queued/running 时更新；返回 `{turn}`。用于 `/jobs` 提交前失败（无密钥/离线等）或用户取消后的状态落库。

### 导入旧路径/离线已完成结果
`POST /studio/sessions/{sid}/import`，或 `POST /studio/import`（Body 可带 `sessionId`；不带或为空时在导入成功后由服务端自动新建会话，返回新 `session`）。
Body：`{action, prompt, answer, suggestion?, attachments?: [{name, kind?, size?}], meta?}`。
- 仅生成 `completed` 轮次，不调用模型、不写 `learning.sqlite3`、不写学习记忆/档案/整理本；离线租约可用（`/studio` 允许，`/jobs` 仍 403）。
- 按角色校验 `action`；`prompt`/`answer` 非空且长度受限（`answer` 原始 ≤100000 字）；`answer` 先用 `clean_studio_answer` 清洗所有隐藏协议与思考块，清洗后为空 → 422。`meta` 为可选补充（仅识别字段 `subject/stage/topic`，同样校验），未给时仅采用 `answer` 中合法 `FINEDU_STUDIO_META`。
- `suggestion`：仅学生；显式传入优先（需符合现有建议校验：纯文本、1..60 字、无敏感/结构化字符），否则采用 `answer` 中合法 `FINEDU_SUGGESTION`；教师强制 `None`。导入视为新轮次，会清除本会话先前所有建议。
- `attachments`：仅名称/类型/大小（`kind` 默认 `file`，取 `image|file`，`size` 默认 0），不存原图/正文；返回与历史/导出含名称。
- 自动标题/主科目/识别字段规则与正常完成轮次一致（首轮自动命名一次、学生主科目更新、教师首次识别字段）；无有效识别时回退默认标题（学生 `综合 · 未分类`、教师 `未分类 · 未设置 · 未命名课题`）。
- 返回 `200 {turn: TurnView, session: SessionSummary}`（`turn.state="completed"`，含 `userMessage`/`assistantMessage`/`attachments`）。

### AI 生成
沿用 `POST /jobs`，`Submission` 新增可选 `studio: {sessionId, turnId}`；带 `studio` 时：
- 必填 `mode` 与 action 映射一致；`history=[]`、`workflow=false`；`confirmSend=true`（本端点仍要求）。`attachments` 可选：必须是该轮 `turn_attachments` 保存的附件 id 集合（可省略为空集当且仅当该轮无附件；缺漏/多余/不一致 → 422 `附件与已保存的轮次不一致，请重新选择附件。`），经 `AttachmentStore.select(owner, ids)` 复核后把 drafts 传给 `generate(..., attachments=drafts)`，并校验模型能力（不支持图片/文件 → 422）；提交成功后 `AttachmentStore.remove(owner, ids)` 消费待发送附件，之后名称仍保留在 Studio 历史；原始附件过期/重启后名称仍可读。
- 服务器从已保存轮次构建上下文，拒绝额外/冲突输入。按角色+动作使用独立系统提示；`plan_generation` 仍只使用服务端保存的本轮 `context`（不新增全量自动注入、不读取整理本）。教师绝不生成/保存建议，也不附加学生建议逻辑。
- 学生：coach 用「系统按当前学生任务自动筛选的必要摘要」中的 profile 摘要 + 同 action 最近相关对话；practice 用「系统按当前学生任务自动筛选的必要摘要」中的 memory 摘要；review 用当前问题/引用/显式追问对象。教师：discussion 多轮 + 可选引用；design/exercise/feedback 一次性产出，不自动带入历史/不自动串联结果；仅 `followUp=true` 时带上目标结果（及针对它的先前追问），并逐项标明来源。任何动作最多带必要摘要（目标结果正文截断至 6000 字、相关历史 ≤8000 字、参考材料 ≤4000 字），禁止全量数据。参考材料标题/来源文案统一为「系统按当前学生任务自动筛选的必要摘要」（摘要原文仅来自本轮 `context`）；`quote` 仍为「用户主动选择」。进入历史/追问的旧用户消息附有 `[附件：name（图片/文件）]` 名称行，不带原图/base64。
- 追加隐藏识别行协议：`FINEDU_STUDIO_META: {"subject":"...","topic":"..."}`（学生）或 `{"subject":"...","stage":"...","topic":"..."}`（教师）。模型一次回答；服务端剥离全部含 `FINEDU_STUDIO_META` 的行/标记并校验字段（1..20 个可见字符），非法/缺失则 meta 为空并使用明确默认值。建议策略只对学生启用；教师强制 `suggestion=None`。其他隐藏协议行（SUGGESTION/MEMORY/STUDY/GRADE/DELEGATE）在存储前清除。不额外调用模型。
- P1 学习侧协议（仅在线学生、且有 workspace 时生效；无 workspace/失败不影响可见回答与落库）：`FINEDU_STUDY`、`FINEDU_MEMORY`、`FINEDU_GRADE` 在任意流式切片下都由 `StudioStreamSanitizer.finish_details()` 捕获并完全剥离，不进入预览、`job.answer`、历史或导出；`job.reasoning` 对 Studio 任务恒为空字符串，不持久化思考内容。
  - student `coach`：系统提示追加旧 `STUDY_POLICY`（含 `FINEDU_STUDY` 指令格式）。`_run_studio` 调 `stage_study_ops(workspace.root, ops)`：`profile`/`plan`/`report` 成为待确认草稿，写入 `job.drafts`（`Job.view()` 的 `drafts:[{kind,week,text}]`，仅 completed 时出现）；`progress`/`mistake`/`review` 按旧规则即时校验应用（失败忽略）。草稿由现有 `POST /jobs/{id}/archive/approve` 确认写入或 `/reject` 拒绝丢弃（owner 校验、原子清空、重复确认 409 `没有待确认的档案变更。`）；确认前不写 profile/plan/report，拒绝不落。
  - student `practice`：系统提示追加 `MEMORY_POLICY`；捕获的合法 `FINEDU_MEMORY` 条目（类型/长度校验、最多 5 条）在完成前经 `record_model_memories(workspace, entries)` 写入学习记忆（best-effort；非法/拒绝条目静默忽略，不改变回答）。
  - student `review`：系统提示追加 `GRADE_NOTE`；合法 `FINEDU_GRADE` 经 `split_grade` 校验后 `workspace.append` 记成绩并在可见回答前置 `**本次成绩：{score} / 100**`，错题经 `record_weaknesses` 记录；缺评分/非法评分只追加 `未记录成绩：没有完整有效的评分，请核对原题和作答。`，保存失败只追加 `成绩保存失败，请检查本地工作区。`，均不影响回答完成与 Studio 落库（追加的提示属于可见正文，随回答保存/导出）。
- 完成后服务器自动保存助手消息、可见建议与识别字段；`Job.view()` 对 studio 任务增加 `meta`、`studio:{sessionId,turnId,saved:boolean}`，保存失败给 `studioError`（不改写可见回答）。失败/取消由调度器回调落库为 failed/cancelled，错误信息安全且长度有限。重启后遗留 queued/running 轮次在下次打开时标记为 failed（`上次生成已中断，请重新发送。`），不会卡在生成中。
- 旧 `/jobs` 行为与响应完全兼容；无 `studio` 字段走原逻辑。

### 实际用量与上下文窗口
`POST /jobs`、`GET /jobs/{job_id}` 及取消/确认草稿的响应都带 `usage`；它来自供应商响应中的实际计量，不是按字数估算，也不会为显示用量额外请求模型。字段为：
`{steps, promptTokens, completionTokens, totalTokens, cacheHitTokens, cacheMissTokens, cacheReported, reasoningTokens, lastPromptTokens, contextWindow}`。
- `steps` 是服务端为一个任务启动的模型调用步数（`Usage.begin`），`promptTokens/completionTokens/totalTokens` 是所有已回报调用的累计值；`totalTokens` 优先用供应商的 `total_tokens`，缺失时用输入加输出。`reasoningTokens` 若存在是输出用量的明细，不重复加到总 token。
- `cacheHitTokens/cacheMissTokens` 只在供应商标明缓存计量时累加；`cacheReported=false` 时不能把零当成真实缓存命中率。`lastPromptTokens` 是最近一次回报的输入 token，`contextWindow` 优先取本任务所用模型配置的正整数上下文窗口，未知为 `null`；两者只用于估算最近一次上下文占比。
- `studio` 任务同样返回这些字段；服务端会按实际模型调用聚合，不因带 `meta`/建议/流式输出而重复调用或重复计量。当前加密的 Studio 会话/轮次视图与导出不持久化、不返回 `usage`；任务记录过期或应用重启后不显示旧任务数量，不能将内存统计当作历史账单。

### 导出数据
`GET /studio/sessions/{sid}/export?includeResults=false`：
`{title, role, exportedAt, includeResults, dialogue:[ExportTurn], results:[ExportTurn]}`。`ExportTurn`：`{turnId, action, actionLabel, isFollowUp, targetTurnId, at, messages:[{role, roleLabel, content, at, quote?, attachments?: [{name,kind,size}]}]}`；用户消息有附件时带 `attachments` 名称列表（不含原图/base64）。
- 学生只导出 `coach` 对话；教师只导出 `discussion` 对话；`dialogue` 始终是这些动作的所有轮次（含追问）。`results` 仅在 `includeResults=true` 时包含 practice/review（学生）或 design/exercise/feedback 及针对它们的追问；不混入 dialogue。`exportedAt` 是服务端 UTC 时间戳；导出视图没有 `usage`、`meta`、`suggestion` 或内部加密原文字段。内容只来自已存储可见正文与引用文本；不含建议、隐藏标记、思考过程、内部 ID（`turnId` 仅用于结构/可选附注，不写入正文）。标题/默认文件名不含用户名/学生姓名。桌面端拿到该 JSON 后在本地生成 `.docx` / `.md`，保存为明文文件不再受本地加密保护。

## 3. 学生整理本（教师所有 `/studio/notebook*` → 403）

仅学生可访问。`mastery` 枚举：`unfamiliar` 不熟、`fuzzy` 模糊、`understood` 懂了、`unmarked` 未标记（默认）。内置标签：`易忘`、`积累`，数据库首次初始化时种入一次；之后可改名/删除，不再自动补种。标签名去空白后 1..20 字、不可重名（去重按 casefold）；删除标签只解除关联，不删除条目；无标签条目展示 `未分类`。

`EntryView`：`{id, blocks, plainText, note, subject, topic, tags:[{id,name,builtin}], mastery, masteryLabel, source, sourceState: valid|invalid|cleared|none, createdAt, updatedAt}`。`source`：`{sessionId,turnId,messageId,question,at}` 快照。来源是否可用按当前会话/消息是否仍存在动态计算；原会话/消息已删时 `sourceState="invalid"`，条目保留；`source=null` 时 `cleared`/`none`（从未有来源 none；清除后 cleared）。

富文本块（有序，1..40 块，文本总量 ≤20000 字）：
- `{type:"text", text}`
- `{type:"formula", latex, fallback}`（保留可还原 LaTeX）
- `{type:"table", rows:[[string,...],...], text}`（保留结构 + 文本兜底；行宽一致，1..100 行、1..20 列）
- `{type:"code", language, text}`
- `{type:"list", ordered:boolean, items:[string,...]}`
- `{type:"quote", text}`
- `{type:"image", assetId, name, alt}`（独立加密图片；不依赖原回答附件；不做 OCR）

空文本块拒绝；单个 entry 至少一个有效块。重复检测基于内容块规范签名（文本/公式/表格/代码/列表/引用/图片 assetId+内容摘要），重复时 `POST` 返回 `200 {entry: 已有条目, duplicate:true, message:"整理本中已有相同内容。"}` 不新增；`PATCH` 重复返回 409 `整理本中已有相同内容。`。标签、备注、科目、掌握度、来源不参与内容重复签名。

### 标签
- `GET /studio/notebook/tags` → `{items:[Tag], builtin:["易忘","积累"]}`（内置优先，其后按创建顺序）。
- `POST /studio/notebook/tags` `{name}` → 201 `{tag}`；重复 409 `标签名不可重复。`
- `PATCH /studio/notebook/tags/{id}` `{name}` → `{tag}`；重复/不存在同上/404。
- `DELETE /studio/notebook/tags/{id}` → `{deleted:true,id}`；从所有条目关联中移除，条目保留。

### 条目
- `GET /studio/notebook/entries?page=1&pageSize=20&query=&subject=&mastery=&tag=&sort=subject`
  - `sort`：`subject`（默认；科目升序，同科按创建时间倒序）、`time`（更新时间/创建时间倒序）、`mastery`（不熟→模糊→懂了→未标记，同级按创建时间倒序）、`category`（按标签名；未分类最后；同级按创建时间倒序）。
  - `tag`: `all` 默认；`uncategorized` 或 `未分类` 表示无标签；其余为 tagId。subject/mastery 为空或 `all` 表示不限。`query` 匹配块可见文本、备注、科目、知识点、标签名。
  - 返回 `{items, page, pageSize, total, hasMore, sort, filters:{tag,subject,mastery,query}}`。
- `GET /studio/notebook/entries/{id}` → `{entry}`。
- `POST /studio/notebook/entries` Body `{blocks, note?,subject?,topic?,tags?:[tagId],mastery?,source?:{sessionId,turnId,messageId,question?,at?}}` → 201 `{entry,duplicate:false}` 或 200 重复响应。`note` ≤2000；subject/topic ≤40，默认 `未分类`；source 校验会话/消息存在时不强制有效（允许保存时来源已失效则记录 invalid）。不允许客户端直接保存图片 token/bytes。
- `PATCH /studio/notebook/entries/{id}` Body 任选 `{blocks,note,subject,topic,tags,mastery,source}`；返回 `{entry}`；替换 blocks 后清理不再被任何条目引用的图片资产；重复/非法 → 409/422/400。
- `DELETE /studio/notebook/entries/{id}` → 默认桌面后端将条目移入回收站。恢复前保留关联图片、来源和标签。未接入删除钩子的独立服务行为不同。
- `PATCH /studio/notebook/entries/{id}/mastery` `{mastery}` → `{entry}`。
- `POST /studio/notebook/entries/{id}/source` `{action:"check"|"clear"}` → `{entry}`；`clear` 永久清除来源快照（sourceState=cleared），保留条目/备注/标签/掌握状态；`check` 仅返回当前有效性。
- `GET /studio/notebook/meta` → `{total, subjects:[...], tags:[Tag], byMastery:{unfamiliar,fuzzy,understood,unmarked}, uncategorized}`，用于筛选器。

### 图片资产
- `POST /studio/notebook/assets` Body `{name,mime,data(base64)}` → 201 `{assetId,name,mime}`。允许 png/jpeg/webp/gif，单图解码 ≤6MB，名称 ≤120 字且仅保存文件名；非法 422。存储独立 DPAPI 文件；不自动 OCR、不访问原附件。
- `GET /studio/notebook/assets/{assetId}` → `{assetId,name,mime,data(base64)}`。
- `DELETE /studio/notebook/assets/{assetId}`：仅未引用资产可删，已引用返回 409；返回 `{deleted:true,id}`。移入回收站时保留关联资产，编辑替换或彻底删除后再清理无引用资产。
- 总请求体上限：`STUDIO_BODY_LIMIT = 24_000_000` 字节，仅用于 `/studio/notebook/assets` 与 `/studio/notebook/entries`（含图片引用时小）；其他请求沿用 200KB/原有限制。图片 data 不写入 SQLite，仅资产文件。

## 4. 错误与持久化
- 输入非法：422（固定中文安全消息）；无权/角色不符：403（如 `教师无权访问学生整理本。`）；找不到：404；重复/状态冲突：409。所有失败不得删除或丢失用户已输入内容（前端保持编辑器状态）。
- SQLite 使用 WAL、外键、事务；分页以稳定唯一排序 + OFFSET/游标实现，超过 100 条会话/条目/轮次不截断、不丢失。同一 store 实例线程安全（锁）；按账户角色缓存 store，测试可创建独立 store。损坏/不可解密单元格：读会话/条目时返回安全错误（503 `本地学习数据暂时无法读取。`），不崩溃、不泄露原文。
- 加密载荷不得在 SQLite 文件或 WAL 中留下明文（测试会扫描文件字节）。

## 回收站与恢复

默认桌面服务以当前账户访问 `GET /round2/trash` 获取回收站列表。使用列表中的回收站条目 ID 调用以下接口。

- `POST /round2/trash/{trash_id}/restore` 尝试恢复。遇到同位置冲突时保留回收站条目，避免覆盖已有内容。
- `POST /round2/trash/{trash_id}/purge` 彻底删除。调用前需在客户端确认。
- `POST /round2/trash/cleanup` 清理到期项。默认保留期为 30 天，列表和操作也可能触发清理。

会话外的学习记忆、独立摘录和已经导出的文件不随会话一并清除。
