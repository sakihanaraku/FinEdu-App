# 更新日志

本项目的重要变更记录在此，日期使用 `YYYY-MM-DD`。

## [未发布]

### 学生

- 从近期记录、书签和成长地图回到原会话。首页支持展开全部书签。
- 练习、作业点评和整理本支持回看来源。整理本可按标签和掌握状态筛选，连续加载更多时按顺序显示各页。
- 生成变式练习时可以切到其他页面。再次进入整理本编辑页时，当前编辑内容可以继续修改。

### 教师

- 备课设计支持按课题维护教学背景与进度、编辑草稿、查看成果版本及导出。项目专用按钮仅在选中教学项目后出现。
- 修复快速切换成果面板后一直加载的问题。自动保存失败时保留编辑文字，支持重试。

### 会话、文件与数据

- 新增分类筛选和更早会话加载。筛选隐藏当前记录时保留输入，清除条件后可以回到原会话。
- 可以关闭最后一个文件标签页。切回已有标签页时恢复预览，收起文件栏不删除文件。
- 会话、整理本条目、教学项目和独立归档可移入回收站，默认保留 30 天。清空历史会先确认范围，保留未入库的内容。
- 改进窄窗口中的模式选择、备课步骤和作业点评布局。首页时间按本地时区显示。

### 其他更新

- **番茄时钟与今日学习补齐动效**：为最近新增、此前未接入 Motion 的两个界面补齐与全应用一致的轻量动效，并全部受 Windows「显示动画」设置约束（关闭时直接到位）。番茄时钟（`desktop/PomodoroWidget.xaml.cs`）：重新显示卡片时按 `Motion.Enter(..., 9, Motion.Page)` 上浮淡入；收起时紧凑读数淡入（`Motion.Reveal`）、展开时内容区上浮淡入（`Motion.Page`）；新的反馈文案淡入且不随 200 ms 计时刷新重播；阶段切换时当前时间与阶段标签入场、推荐档位变化时推荐行淡入；进度条由 `Motion.Move` 在计时刷新间平滑过渡。今日学习（`desktop/CoachHomeView.xaml.cs`）：加载/错误/正文状态切换走 `Motion.Enter`；切换页签时新页面以 8px/240ms 入场（同一页签或空会话不重复播放）；引导会话面板入场，后续换题/结果/完成页在布局完成后让正文上浮淡入（首次由面板入场覆盖，连续清空自动合并）；知识图谱切换学科/聚焦节点时列表、详情与学科说明行入场；今日进度条平滑更新。测试：`tests/PomodoroChecks` 新增第 8 项「widget animations honour motion and snap when animations are off」（卡片显示、收起/展开、反馈、进度、阶段切换、档位提示动画，以及减少动画时的快照断言）；`tests/MotionChecks` 新增 `coach home tabs, states and session updates enter through Motion and snap when animations are off`（同时支持 `--coach-home` 单独运行）。验证：`dotnet build desktop\FinEduApp.csproj -c Release` 0 警告 0 错误；`PomodoroChecks` 8/8 通过；`MotionChecks` 50 passed / 1 failed（唯一失败为既有的 `usage sits inside the coach composer and below other composers`，与本次改动无关）；`TeachingChecks` 8/8、`DrawerChecks` 7/7 通过。
- **番茄时钟改版：只调专注时长，休息周期自动推荐**：移除卡片上的「专注 / 短休息 / 长休息」手动切换按钮，阶段只能从「专注」开始并自动流转；`−/＋`、输入框与 4 个预设（15 / 25 / 45 / 90 分）只调整专注分钟（1–120），短休息、长休息与长休节奏由 `PomodoroCycle` 固定四档随专注时长自动推荐（1–20 分→短休 3 / 长休 10 / 每 4 个；21–40→5 / 15 / 每 4；41–70→10 / 20 / 每 3；71–120→15 / 30 / 每 2），卡片新增「推荐休息（档位）：短休 X 分 · 每 N 个专注后长休 Y 分」提示行；运行中时长控件全部禁用，仅在未开始或暂停时可改，修改后按新档重置当前阶段计时并保存；「重置」改为回到暂停的专注阶段并保留已完成番茄数；`pomodoro-settings.json` 只保存 `Enabled` 与 `FocusMinutes`（旧文件的 `ShortBreakMinutes/LongBreakMinutes` 读取时忽略）。`tests/PomodoroChecks` 重写为 7 项并全部通过，Release 构建 0 警告 0 错误。
- **新增「番茄时钟」应用内悬浮窗**：在主窗口根层新增透明点击穿透的悬浮层 `PomodoroLayer`（`MainWindow.xaml`）与卡片控件 `PomodoroWidget`（`desktop/PomodoroWidget.xaml(.cs)`），不是独立系统窗口，支持按住标题栏即可在窗口内拖动（自动避开 40px 顶栏与边缘；鼠标捕获固定在 `DragHeader` 上，松开左键、捕获丢失、窗口失焦或隐藏悬浮窗均统一走 `CancelDrag` 释放捕获与状态，不会残留捕获导致全窗口控件无法点击）与收起为紧凑读数。卡片支持「专注 / 短休息 / 长休息」切换、开始/暂停/继续、重置、`-`/`+` 步进、直接输入分钟数（Enter 或失焦生效，非法输入回退提示）及 4 个快捷预设；专注默认 25 分钟（可调 1–120），短休息 5 分钟、长休息 15 分钟（均 1–60），调整时长会重置当前阶段计时。倒计时按真实时间间隔推进，开启自动循环：专注归零后自动进入短休息（每完成 4 个专注进入长休息）并播放提示音、显示「专注完成，已自动开始休息」提醒文案，休息归零后自动开始下一轮专注并给出开始提醒（两种场景使用不同系统提示音）；跨阶段按真实时间差连续结转（休眠/离开较久一次跨过多个阶段也不会停表或时间漂移）。用户设好时长点一次「开始」即可持续循环，运行中调整当前时长或手动切换模式后保持计时继续。显隐配置 `PomodoroSettings`（`desktop/PomodoroSettings.cs`，原子写入 `%LOCALAPPDATA%\FinEduApp\pomodoro-settings.json`，默认 `Enabled=true`）同时保存三个阶段时长；卡片右上角「×」与「设置 → 通用设置 → 番茄时钟悬浮窗」（`PomodoroToggle`）或顶部「应用 → 番茄时钟悬浮窗」菜单项保持同步（保存失败回滚并提示），关闭悬浮窗时暂停计时、重新开启保留剩余时间。「通用设置」原有五页导航顺序不变。测试新增 `tests/PomodoroChecks`（6 项全部通过，含按住即拖与各退出路径鼠标捕获释放回归，输出展开/收起预览图至 `.runtime/PomodoroChecks/`），`TestProfile` 预置关闭配置以隔离既有 UI 测试，并为 `MotionChecks` 补齐此前缺失的 `FinEdu.ico` 资源；`DrawerChecks` 7/7、`TeachingChecks` 8/8 通过，`MotionChecks` 48/50（余下 2 项为测试工程既有临时目录删除权限与旧模式索引断言问题）。注：本机安全策略会短暂拦截新编译产物的删除，dotnet 增量构建首次报 MSB3061/MSB4018 删除拒绝后重试一次即可通过。

- **学生主页回归「今日学习」，「学习教练」改为进入式对话模式**：今日学习底栏按钮（`CoachHomeClose`）由「返回学习教练」改为「进入学习教练」，点击后进入学习教练对话；所有学生端「返回主页」按钮统一改回今日学习——学习档案 `StudyArchiveClose`、学生工作区 `BackToTasks`、练习闭环 `PracticeClose`、学生版作业点评 `TeachingClose` 文案改为「返回今日学习」，共享平台 `SharingBack` 在线学生显示「返回今日学习」（教师与离线仍为「返回工作台」），离线会话（今日学习不可用）的学习档案/学生工作区按钮显示「返回对话」并回到对话区；`MainWindow.ReturnHome()` 统一处理在线学生回今日学习、教师/离线回对话区。`tests/ui_login.ps1`、`tests/ui_suggestion.ps1` 同步更新。
- **顶栏在所有页面与账户类型下常驻保留**：把 40px 顶栏（`TopBar`：应用 / 编辑菜单 + 模式下拉选择器 `ModeSelectorButton`）从对话页 `TaskArea` 内上移到公共容器 `WorkspaceHost` 的第 0 行（`Margin="30,0,148,0"`，与右上角窗口控制按钮保持原位置与高度 40px 对齐；模式下拉浮层 `ModeDropdownPopup` 一并移到 `WorkspaceHost`），各工作区页面（对话 `TaskArea`、今日学习 `CoachHome`、学习档案 `Archive`/`Study`、共享平台 `Sharing`、教材工作台 `Textbook`、备课/练习/点评工作台 `TeachingDesk`/`ExerciseGenerator`/`ReviewGenerator`、学生练习 `PracticeLoop`、整理本 `NotebookHost`）统一放在第 1 行并改为 `Margin="30,12,30,20"`，不再因切换页面或教师/学生账户而隐藏顶栏。顶部模式下拉在任意页面都能切换模式并进入对应视图：切换按钮已选中项时也触发 `ModeItemClick`（如学生在「今日学习」直接点「学习教练」即进入教练对话），非对话页选到对话类模式（`coach`/`tutor`）时自动 `ShowTasks()` 回到对话页。测试：为 `TeachingChecks` / `DrawerChecks` 补上此前缺失的 `Assets/FinEdu.ico` 资源链接以恢复其加载 `MainWindow`，更新 `TeachingChecks` 中过期的「学生练习/点评留在对话时间线」断言并新增顶栏跨页面常驻与跨页模式切换断言；`tests/ui_login.ps1` 备课工作台断言改为顶栏模式下拉仍可见。验证：`TeachingChecks` 8 项全通过、`DrawerChecks` 7 项全通过。
- **「今日学习」今日页改为紧凑首页布局**：按参考图重排 `CoachHomeView` 的今日页（其余五个页签、左侧导航与底部「返回学习教练」不变）：标题改为单句「{问候}，今天还有 N 分钟的学习任务。」（全部完成时沿用后端完成文案）；新增「今日进度」进度条与百分比（按已完成任务数计算）；任务由大卡改为紧凑单行列表（`✓` 已完成 / `▶` 下一项 / `○` 待完成 + 标题 + 右侧分钟数，悬停显示任务详情，点击整行即进入该任务，AutomationId 仍为 `CoachTask_<id>`，已完成行同样保留该 id）；操作按钮改为「开始今日学习 / 继续学习 / 再复习一轮」（`CoachStartToday`）、「调整计划」（`CoachRefreshPlan`，复用原计划重排）、「换一组题」（新增 `CoachNewSet`：取当前未完成变式任务的知识点与错题直接开一组新变式题，无变式任务时回退到薄弱点或重新规划）；返回对话统一由底栏「返回学习教练」（`CoachHomeClose`）负责，移除了原今日页里行为与之重复的「自由提问」按钮（`CoachAsk` 与 `AskClick` 一并删除；引导会话内的「不懂，去问教练」`CoachLearnAsk` 和完成页预填总结问题的 `CoachCompletionAsk` 保留，因为它们会预填具体问题而非纯返回）；保留学习洞察与统计提示（`CoachInsight`/`CoachStats`），底部以分隔线引出「本周重点」（2 个重点知识点及掌握度细条，`TodayFocusList`）与「近期学习趋势」（2 个知识点最近 7 次观测的小柱状图，`TodayTrendList`）两栏。学习仍用应用原有浅色主题，未照搬截图的深色配色；纯桌面改动，后端接口未变；`tests/ui_login.ps1` 标题断言改为匹配 `*32 分钟*` 并补 `CoachNewSet` 可见性断言，HANDOVER §8 已同步。
- **学生端默认首页改为「今日学习」**：在线学生登录或切换账户后直接落在主窗口内嵌的「今日学习」页（`CoachHomeView`，不是独立窗口），不再先进入对话欢迎区；教师、离线学生与未登录状态仍进入原对话工作区，「新建任务」/「返回学习教练」/「自由提问」仍回到学习教练对话，欢迎区的「今日学习」入口保留。`MainWindow.ApplyAccountModes` 只在账户切换时落到今日学习；`CoachHomeView.UpdateModel` 在模型目录异步加载完成或用户切换模型/思考档位后同步页面使用的模型，避免启动时页面先打开而拿不到模型而总是回退模板变式。`tests/ui_login.ps1` 新增 `Dismiss-TodayLanding`，在线学生登录处先确认落在今日学习再返回对话继续原断言，离线学生与教师不受影响。本轮未实现可用时间档位、学习强度、跳过/换题、考试目标等后续 UI 功能。
- **知识图谱多学科可选与学科知识包格式（图谱与程序逻辑解耦）**：知识图谱不再扩充为代码内常量，而是由 `backend/knowledge_graph.py`（引擎：加载、校验、索引、查询）与 `backend/data/knowledge/*.json`（数据：学科知识包）组成，知识点是结构化对象（`name/summary/keyPoints/aliases/strand/stage/generator` + 由边推导的 `prereqs/related`）。数据包新增 `order`（学科排序）、`description`、`strands`/`stages`（声明后概念的领域/学段必须落在其中）、`source`（`builtin`/`course`）字段，`Graph.subject_meta` 给出每学科的 `title/description/packs/sources/concepts/edges/strands/stages/revision`；`load_graph(..., extra_dirs=[…])` 支持合并课程专属数据包（缺失目录跳过、重复包 id 拒绝），`validate_graph(..., extra_dirs=…)` 与 `python -m backend.knowledge_graph` 命令行可离线校验数据包，格式说明见 `docs/knowledge-pack.md`。内置数据包扩充为三个学科：`math-junior.json`（数学 47 概念）、新增 `physics-junior.json`（物理 42 概念、43 先修边 + 6 相关边，力学/声与光/热学/电与磁/能源与可持续发展）、新增 `chemistry-junior.json`（化学 29 概念、41 先修边 + 6 相关边，科学探究与化学实验/身边的化学物质/物质构成的奥秘/物质的化学变化/化学与社会发展），共 118 概念、163 条边，加载时校验名称/别名唯一、端点存在、无自环、生成器白名单、领域/学段声明与先修无环。`GET /coach/knowledge` 新增 `subject` 参数（未知学科 422 `未知学科，请重新选择。`，超长 422），响应新增 `subject` 与 `subjects`（含 `learned`/`mistakes` 与 `sources`），`meta` 新增 `subjectMeta`；`graph_view` 按学科过滤节点与边，聚焦其他学科节点时不泄露该节点。桌面端知识图谱页新增学科切换条（`CoachSubject_all`/`CoachSubject_数学`/`CoachSubject_物理`/`CoachSubject_化学`）与学科说明行（标题、知识点数、已学、错题、含课程专属内容标注），全部视图在知识点前显示学科名，详情显示「学科 · 学段 · 领域」。非数学学科没有数学验证闸门：`variant_brief` 标记 `aiSupported=false`，`POST /coach/variants/ai-generate` 不调用模型，直接由概念要点生成多道无提示回忆自评题（概念无题库/数值生成器时按 `keyPoints` 逐条生成）。`tests/test_knowledge_graph.py` 扩至 8 项（内置三学科校验、学科筛选与未知学科、课程包 `extra_dirs` 合并与 `source` 溯源、领域/学段/来源非法包拒绝），`tests/test_coach_ai.py` 扩至 6 项（学科筛选接口、非数学变式不调模型），共 109 项相关回归通过。
- **P0 数学判分：确定性判分引擎 `backend/math_equiv.py` + 可选 AI 工具复核（分层混合路径）**：新增 `backend/math_equiv.py`（纯本地、确定性、复用 `backend/math_tools.py`，不调用模型），把「字符串比较」升级为「数学含义等价」：数值/分数、代数式（符号化简优先，失败时用命名变量随机采样 ≥3 个点兜底）、方程（按实根集合，如 `2x=6` ≡ `x=3`、`x^2-4=0` ≡ `2,-2`）、不等式与区间记号（`x>5` ≡ `5<x`，`2<x<5` ≡ `(2,5)`，`x>=3或x<=1` 与 `x>=1且x<=3` 区分开闭与并交）、多解无序集合（`x=2或x=3` ≡ `2,3`，`x=±2` 展开）、`Δ=-15` 等希腊字母赋值前缀；链式等号（`x=4=3`、`x=3=3`）与多变量赋值（`x=3, y=3` 对 `3`）仍判错，自由文本退化为规范化字符串比较。`learning_coach._fill_matches`/`_grade_item` 改为委托该模块，判分结果新增 `method`（`solutions/intervals/symbolic/sampled/numeric/text/...`）。第二层复核新增 `backend/grader.py` 与 `POST /coach/grade/review`（202 异步任务，`PracticeJob(kind='grade')`）：仅当确定性判分为自由文本不一致（`method=text`）或请求显式 `force` 时调用模型；协议为「模型接收输入 → 模型输出 `<tool_call>` 请求工具 → **服务端**经 `math_tools.execute_tool` 实际执行并回传 `[TOOL_RESULTS]`（最多 2 轮、每轮 3 个调用）→ 模型输出 `{"verdict":"correct|partial|wrong","reason":...}`」，分值由服务端按 verdict 推导、模型不能自定分数；模型不可用、超时、输出无效或工具预算耗尽时保留确定性判分（fail closed）。桌面端变式/复测结果卡对「判错且为非空自由文本」的填空题提供「AI 复核这道题」按钮（`CoachAiReview` / `CoachAiReviewResult`），显示复核意见或「已保留确定性判分」。新增 `tests/test_math_equiv.py`（10 项：65 组黄金样例 + 复核协议）与 `tests/test_coach_ai.py`（4 项接口测试）。
- **P0 错题变式：规则模板 + AI 生成 + 服务端数学验证闸门**：新增 `backend/variant_ai.py`（提示词、严格 JSON 解析、验证闸门）与 `learning_coach.variants_import`/`variant_brief`，以及 `POST /coach/variants/ai-generate`（202 异步任务，`PracticeJob(kind='variant')`，需选择模型与思考档位）。模型只负责出题：每道候选题必须带机器可读的 `kind`（`equation/inequality/simplify/expand/evaluate`）与 `expression`，服务端独立求解（符号求解/化简展开/区间求解/计算器）后与模型给出的 `answer` 比对，并校验题干原样包含表达式、答案未泄露、选项不重复且包含答案、与源错题及同批题目不重复、不支持的题型/无法解析的表达式一律丢弃；通过者标记 `source=ai-verified`、`templateId=ai-<kind>` 并记录验证信息（`verify` 不入公开题目），不足数量由本地规则模板补足（`source=template`），会话 `source` 为 `ai/hybrid/template` 并返回说明 `note`；模型不可用或返回无效 JSON 时重试一次后全部回退模板，任务仍成功。公开题目 `_public_item` 新增 `source`/`templateId`，仍不泄露 `answer`/`explanation`/`verify`。桌面端「今日学习」打开时把当前模型与思考档位传入 `CoachHomeView.Open(service, lifetime, modelId, effort)`，变式训练在线且有模型时优先调用 AI 接口（`CoachVariantsAi` 轮询 `practice.variant`），失败/离线/无模型静默回退 `/coach/variants/generate`，作答页进度行标注「AI 生成 · 已验证 / AI + 模板 · 已验证」。新增 `tests/test_variant_ai.py`（7 项）与 `tests/test_coach_ai.py` 中的接口/回退测试。
- **P0 知识图谱：26 个固定概念 → 可扩展、版本化的学科知识网络**：新增 `backend/knowledge_graph.py`（数据包加载器、校验器与别名解析）与 `backend/data/knowledge/math-junior.json`（`version: 2` 数据包，47 个概念、62 条 `prerequisite` 先修边 + 5 条 `related` 相关边，覆盖「数与代数 / 图形与几何 / 统计与概率」三条主线与七至九年级六个学段）。加载时校验字段完整、名称唯一、别名不冲突（别名不得与概念名或其它别名冲突）、边两端存在、无自环、未知边类型/未知生成器/不支持的版本被拒绝、先修关系无环（报错给出环路径）；支持多数据包合并（可扩展新学科，允许跨包先修边）。`learning_coach.CONCEPTS/_CONCEPTS/_ALIASES/_CONCEPT_ORDER` 改为由数据包生成（保留 `resolve_concept` 行为并新增 `match_concept` 返回置信度：精确 1.0 / 别名 0.95 / 子串 0.8），`graph_view` 节点新增 `stage/strand/aliases/related`，边新增 `type`，顶层新增 `meta`（数据包列表、修订号、学科/主线/学段、节点与边数）；桌面端知识图谱详情显示学段与主线。`tests/test_knowledge_graph.py`（6 项）覆盖数据包校验、别名解析与置信度、图谱视图新字段、追加新学科数据包无需改代码，以及环/缺失边/别名冲突/版本/生成器/自环/未知边类型的错误拒绝。

- **今日学习状态文件存储加固（备份、超限压缩与异常恢复）**：`backend/learning_coach.py` 此前读取到超过 2,000,000 字节的状态文件会直接返回默认空状态，而保存没有大小防护，下一次写入会把旧记录永久覆盖。现在保存前先把上一份可读状态轮换为 `state.bak.json`（上一份损坏或超限时改为隔离归档，不拿坏数据覆盖可用备份）；序列化后若超过读取上限，按 4 级策略压缩旧记录（变式会话 20→10→4→1、阶段复测 10→5→3→1 且始终保留未提交草稿、每个知识点掌握度历史 30→10→4→1，较旧已完成记录只保留摘要字段），压缩到上限内才写入，仍超限则返回 503 且不触碰原文件；读取到超限但不超过恢复上限（4×上限）的状态文件会先解析、压缩写回并把原始文件归档为 `state.overlimit-*.json`，无法解析的损坏文件归档为 `state.corrupt-*.json` 后自动从备份恢复主文件，主文件缺失时也从备份恢复，只有都不可用时才以空状态继续（隔离文件各保留最新 3 份）。`tests/test_coach.py` 新增 4 项回归（共 34 项全部通过），覆盖保存超限压缩保留最新记录与未提交复测、磁盘超限文件压缩而非重置、损坏归档并从备份恢复、坏主文件不覆盖好备份。
- **今日学习自评题参考答案展示修复**：自评题（`selfcheck`，如阅读理解类错题与概念自述题）此前无法在作答页看到参考答案——出题接口公开题目 `_public_item` 不返回 `reference`，前端「查看参考答案并自评」按钮也只把新建的空面板设为可见。现在 `_public_item` 仅对 `selfcheck` 题额外返回 `reference`（`answer`/`explanation` 仍只在提交后的判分结果中出现），桌面 `CoachVariantItem` 增加可选 `Reference` 字段，作答页点击「查看参考答案并自评」后展开带「参考答案」标题的卡片显示真实内容并收起按钮，随后可自评「做对了 / 部分正确 / 没做对」并提交；变式训练与阶段复测共用同一渲染逻辑。`tests/test_coach.py` 新增 1 项回归（30 项全部通过），隔离 UIA 探针验证展开前参考答案隐藏、点击后显示「概括出人物、事件与作者态度」、自评「部分正确」提交后结果页显示参考答案与自评结论；Release 构建 0 错误。
- **今日学习复测到期日修复（未提交复测不再顺延）**：复测到期日只由已提交（`status=done`）的复测记录决定，打开复测但未提交的草稿不再参与计算——12 月 1 日完成复测、应在 12 月 15 日复测的学生，15 日打开未提交，在 15/16/17 日查询时下次复测都保持 12 月 15 日（此前会被算成 12 月 29/30/31 日）。未提交草稿不再计入复测历史成绩；`/coach/retests` 新增 `pending` 与 `pendingRetest`（id、date、scope、total、createdAt），`/coach/home` 新增 `retestPending` 与 `pendingRetestDate`；复测页在保留原计划日期提示的同时显示「有一份 X 月 X 日开始的未完成复测，可继续作答」，按钮变为「继续未完成的复测」；`/coach/retest/generate` 在无指定范围且存在未提交复测时返回同一份复测继续作答，不新开记录、不移动日期；新生成复测会把旧草稿标为 `superseded`（旧草稿提交返回 409），提交后其他草稿同样失效。`tests/test_coach.py` 新增 1 项回归（29 项全部通过），隔离 UIA 探针验证复测页提示、按钮与续做会话标题/题量；Release 构建 0 错误。
- **今日学习判分修复（不等式与链式等号误判、线性表达式顺序）**：`backend/learning_coach.py` 的答案归一化不再把所有含 `=` 的输入截成最后一个等号右侧，修复三类实际误判——`x=3` 标准答案下 `x>=3` 被判对、`x=4=3` 被判对、`2x+6` 与 `6+2x` 被判不同。现在仅在单个等号且一侧为简单变量（如 `x=3`、`3=x`、`Δ=4`）时剥离赋值前缀，`>=`/`<=`/`≠` 等关系符与链式等号原样保留；不等式按「变量 + 方向 + 数值」比较（支持 `5<x` 与 `x>5` 等价、`x≥3` 与 `x>=3` 等价，方向或等号不同判错）；线性表达式按合并同类项后的系数与常数比较（顺序、`*`、小数等价，`2x+6` 与 `2x-6` 不等）；多解逐项等价匹配、顺序无关，缺解多解判错。`tests/test_coach.py` 新增 2 项回归（归一化边界样例与端到端变式提交不得分/得分对照），28 项全部通过。
- **今日学习（学习教练内的今日任务视图）**：学生在线进入「学习教练」后，欢迎区新增「今日学习」入口（仅在线学生可见，离线学生与教师不显示），打开主窗口内嵌的 `CoachHomeView`（不是独立窗口），提供六个页签与引导式学习，学生仍可自由对话，不必每天自己决定该问 AI 什么：
  - **今日学习任务**：按掌握度、错题与复习到期日确定性生成当天 4 项任务（默认 32 分钟：5 分钟复习到期错题 → 12 分钟针对薄弱点的变式训练 → 10 分钟学习新知 → 5 分钟无提示回忆；总时长可在 15–90 分钟间调整），带时段问候、学习洞察句（掌握不错的知识点 + 反复出错的错题点）与完成进度；可手动刷新，同日稳定、跨日滚动，完成任务后更新进度与连续学习天数。
  - **智能复习队列**：汇总到期错题（`mistake:<id>`）与到期知识点（`kp:<知识点>`），按遗忘风险与到期时间排序；复习先自己回忆再显示答案，四档评分（again/hard/good/easy）按 SM-2 风格推进 `next_review` 与 `stage`，同日重复提交不重复推进，并同步写回学习档案 `progress.json`。
  - **错题变式训练**：按错题或知识点生成同类变式题（一元一次方程移项、去括号/分配律、不等式含括号与移项、判别式、配方法、因式分解、公式法与概念辨析），填空题、选择题与自评题逐题作答即时判分；答案与解析不出现在出题接口返回中；全角字符、`x=` 前缀、多解顺序与数值容差均归一化判分；提交后回写知识点掌握度并记录变式会话。
  - **知识点关联与前置知识追溯**：内置 26 个概念的知识图谱（别名解析、前置链根在前、环安全），展示每个知识点的掌握度、错题数、前置与后继，可从任一节点直接发起变式训练或无提示回忆。
  - **掌握度变化历史**：每次观测按 30% 新值 + 70% 旧值平滑（首次 ×0.8），记录时间序列、7 天变化与趋势。
  - **遗忘风险评估**：按稳定度与保持率计算 0–1 风险及高/中/低等级，列出高风险错题与知识点，并可直接复习或变式训练。
  - **阶段性能力复测**：默认每 14 天到期，按薄弱、到期与错题加权抽取 3–8 题（默认 5 题），提交后按知识点聚合回写掌握度并给出前后对比与总结；空档案时作为入门诊断。
  - 引导式学习按今日任务顺序串联复习、变式、学习新知与无提示回忆，完成后显示完成页，可返回今日页、回到学习教练或「自由提问」（把问题预填进教练输入框，不自动发送）。
  - 后端新增 `backend/learning_coach.py` 与 13 条 `/coach/*` 路由（`/coach/home`、`/coach/today/refresh`、`/coach/today/complete`、`/coach/review-queue`、`/coach/review/complete`、`/coach/variants/generate`、`/coach/variants/submit`、`/coach/knowledge`、`/coach/mastery/history`、`/coach/forgetting`、`/coach/retests`、`/coach/retest/generate`、`/coach/retest/submit`），仅学生在线可用（教师 403；`/coach/*` 不在离线只读白名单）；状态原子写入当前账户 `workspaces\student\learning-coach\state.json`，掌握度事实来源仍为学习档案 `progress.json` 的 `mastery`，复习结果同步 `review` 操作。桌面新增 `desktop/CoachHomeView.xaml(.cs)` 与 `desktop/Backend.Coach.cs`。新增 `tests/test_coach.py`（26 项），`tests/ui_login.ps1` 增补「今日学习」冒烟段。
- **备课设计任务流设计稿（未实现）**：新增 `docs/teaching-task-flow.md`，把「AI 从回答问题过渡到完成教学任务」落成设计与接口契约，**尚未写任何实现代码**。宿主为现有「备课设计」工作台（`desktop/TeachingDeskView.xaml(.cs)` 项目流），不新建顶层入口，三阶段继续作为人工确认节点；模型提出严格 JSON 计划（1–12 步、依赖无环、步骤类型白名单 `ReadFiles/Analyze/Generate/Verify/Assemble`），教师在页内只能删除步骤、切换确认点、改标题与目的、选择文件，确认后按依赖执行。步骤执行器放在桌面端（`TeachingTaskRunner`），服务端只计划新增 `POST /teaching/plan`、`POST /teaching/step`、`POST /files/extract`，复用 `GET|DELETE /jobs/{id}`、`POST /local/tools/execute` 与 `POST /attachments`，仅 `teacher` 在线可用。文档覆盖八项能力：可恢复的任务状态（计划/步骤/产物索引进 `teaching-projects.json`，产物落账户目录 `teaching/<projectId>/artifacts/<stepId>/`，中断步骤标为可重试而不自动重发）、工具调用、任务依赖、中间成果预览、人工确认节点、失败重试与局部重新生成（只重跑该步，下游未确认回 `Pending`、已确认标 `Stale` 只提示）、`verify` 确定性质量检查（不自动改写内容）、交付文件。P0 只交付 Markdown + Word（`教学设计.docx`、`学生练习卷.docx`、`教师参考答案.docx`、`课堂活动设计.md`、`教学准备清单.md` 与 `manifest.json`），不做 pptx/xlsx。读工作区文件按现有权限模式放行：标准模式不读、工作区内修改可读且写入需确认、允许完全存取可读并只能写「AI 输出」，路径限制在工作区根内，单文件 ≤ 8 MiB、每步 ≤ 8 个、提取文本 ≤ 200,000 字符。文档第 15 节记录 4 项已决事项（交付目录、过期步骤只提示、读文件不额外勾选、练习与答案强制固定小节）与 1 项默认处理（提示词 P0 用通用版）。
- **学生端「练习生成」「作业点评」改为与教师端同款工作台**：「练习生成」成为一站式闭环工作台（`desktop/StudentPracticeView.xaml(.cs)`）：01 生成练习 → 02 提交作答 → 03 诊断结果（本次得分、作答分布饼状图、掌握程度排行、一句模型诊断语与逐题结果）→ 04 教练记忆分析（自动归档错题、掌握度、薄弱点记忆与学习任务，再由学习教练读取档案给出分析），记录保存在本机账户目录的 `practice-loops.json`。「作业点评」学生端复用教师端 `TeachingDeskView` 独立生成器（同一页面与交互，独立存储 `student-review-generators.json`、学生向文案与提示词，成绩、薄弱点记忆与错题归档仍走后端既有 review 流程）。后端新增 `backend/practice.py` 与 `POST /practice/generate`、`POST /practice/diagnose`、`POST /practice/coach`（仅学生账户，教师 403；空作答或无效诊断 422；结构化解析失败严格重试一次），得分、分布与掌握度排行由后端按逐题判定重算，模型只给判定、分数与诊断语，隐藏指令不进入可见答案。学生端这两个模式不再走主窗口单次任务输入框，点击模式即打开工作台，返回时回落到「学习教练」，离线学生不可见。新增 `tests/test_practice.py`（11 项）并通过既有回归。
- **对话气泡**：移除用户气泡内重复的动作标签，提问文字和附件名居中显示。助手气泡保留标签、时间和复制按钮。
- **桌面测试隔离**：`DesktopChecks`、`QuoteChecks` 和四个 UI 冒烟脚本使用独立的系统临时目录，预置必要的偏好文件，不依赖真实账户目录。引用工具条测试改为限时等待入场动画，不再把选区处理耗时算入动画时长。
- **待发送引用改为输入框内的单行胶囊**：从回答中加入对话的引用由输入框上方的独立卡片改为输入框左上角的紧凑中性灰胶囊，带 T 图标和选中原文的单行摘录；空白和换行折叠为单个空格，过长时以省略号截断，悬停可看完整原文。光标和后续输入从胶囊右侧开始，胶囊不占用或改写草稿；空输入提示与输入建议不再与胶囊重叠。引用仍以选中原文单独发送，完整原文与换行不变；点击整个胶囊移除引用并保留已输入草稿，输入框恢复全宽。新增 `tests/QuoteChecks` 的 `InlineQuoteChip` 回归，覆盖内联位置、单行省略、草稿并存与取消后的宽度恢复，并同步 `docs/finedu-studio-guide.md` 的说明与预览。
- **教材工作台交互统一**：顶部模型选择改复用主界面的「模型与思考」胶囊浮层（模型列表、思考档位、刷新/恢复默认、错误与空态均沿用现有 `ModelMenu`），移除教材页独立下拉，不改变主界面当前选择。欢迎、新建、项目视图切换复用主界面 `Motion.Enter(panel, 10, Motion.Page)` 的入场动效，并遵守系统「减少动画」设置。
- **新增教材工作台（教师专属在线 MVP）**：主窗口为内置 `teacher` 增加独立「教材工作台」入口，不挤占「练习生成」「学习教练」等模式。教师可新建教材项目并导入 Markdown、TXT、可提取文本的 PDF 材料，依次完成「材料导入 → 内容分析 → 大纲确认 → 样章确认 → 按章生成与修改 → Markdown 导出」；每个阶段展示结果并等待确认，驳回只重做当前阶段，逐章生成可单独重试并填写修改意见。后端 `TextbookService` 按账户隔离保存项目、源材料、解析稿、章节草稿、审批记录与导出，使用原子写入与中断标记，关闭应用后重启可恢复已确认内容，遗留生成标为可重试而不会自动重发；任务仅使用专用教材提示词和受限 JSON 校验，不写普通会话、学习档案、学习记忆或共享平台。界面采用内嵌 WPF 视图（项目列表、六阶段卡片、章节清单、草稿预览、确认/驳回与导出），仅教师在线会话可进入，离线仅隐藏入口且接口独立拒绝。新增 `backend/textbook.py`、`backend/textbook_routes.py`、`desktop/TextbookView.xaml(.cs)` 和 8 项离线回归（阶段草稿/审批/驳回重做/逐章重试、原子保存与重启恢复、材料解析与限额、账户隔离、仅教师在线 HTTP 接口）；文档补充 `README.md` 与 `HANDOVER.md` 的接口契约、限制及 UIA 标识。
- **作业点评错题自动落盘与离线学习档案**：作业点评成功保存有效评分后，后端把 AI 返回的每道错题连同解析逐题原子写入本机账户学习档案的 `mistakes\<id>.md`（YAML front matter + 可读 Markdown，含来源、题目、作答、正确答案、错因、复习安排与 AI 解析）；同一轮不重复，空解析或超长解析跳过，写失败只记日志，不影响评分、成绩和任务完成。错题本读取改为每道错题一个 Markdown 文件，兼容旧版 `mistakes.csv` 只读；「学习档案 → 错题」卡片渲染来源与 AI 解析。学生离线进入「本地问答」时也显示主窗口「学习档案」按钮，可只读查看本机档案、内嵌预览周报与导出，不联网、不写入；离线授权到期后入口隐藏。新增 2 项后端回归，扩展 `tests/ui_login.ps1 -OfflineCheck` 离线冒烟。
- **统一服务端目录更名**：正式 C 服务端目录 `server-c/` → `server/`（含 `server/authority/`、`server/sharing/`、`server/local-ai/`、`server/third_party/llama.cpp/` 等子目录，以及构建/发布/启动脚本、`.gitignore`、后端与测试路径、README 和文档）。可执行文件名 `finedu_server_c.exe`、协议、配置键与数据布局不变；独立共享测试入口 `tests/sharing_test_server_c/` 保留。以下历史条目中的旧目录名反映当时的布局。
- **授权服务目录更名**：Python 在线授权参考实现 `authority/` → `authority_py/`（后端与测试以 `from authority_py...` 导入，命令行改为 `python -m authority_py`）；C / MSVC 独立授权入口 `authority-c/` → `authority/`（构建输出 `authority/build/finedu_authority_c.exe`）。`server/authority/` 核心源码、可执行文件名、协议与配置键不变；构建路径、`.gitignore`、文档与注释同步更新。以下历史条目中的旧目录名反映当时的布局。

- 正式在线服务端统一由 `server-c` 构建和发布；独立授权与共享测试入口复用同一套 C 源码。新增 Windows x64 运行包，不包含本机数据或签名密钥。

- **受管桌面与统一 C 服务端联调**：签名部署策略 `sharing: "unified-v1"` 启用组织共享。本机后端验证并按会话使用短期 `accessToken`，不转发本机令牌；桌面明确提示组织可见，上传遇到明确的授权过期可在原会话重传一次。默认本机模式不变，离线不镜像云端文件。见[试用清单](docs/unified-pilot.md)。
- **公网传输边界改为 TLS + HTTP/1.1**：不改现有授权、共享和上传路由；公网 TLS 在反向代理终止，C 整合服务端继续提供回环 HTTP/1.1。`server-c` 默认拒绝非回环明文绑定，只有显式 `--allow-insecure-http` 才可用于隔离测试。新增 [TLS + HTTP/1.1 公网部署说明](docs/tls-http11-deployment.md) 与反向代理验收清单。

### 改进
- **状态栏精简与上下文用量浮层**：输入框下方的状态行改为「左侧指标 + 右侧提示」两段——左侧保留「N 轮 · M 步」与「Token 总量 · 缓存命中」，右侧以 11px 小字右对齐显示 AIGC 提示「内容由 AI 生成，请核对关键知识点。提交前请移除学生姓名、联系方式等个人信息。」（原为结果区底部 12px 居中提示，窄窗口会换行）。「上下文」不再占用状态行，改为模型选择胶囊左侧的圆环按钮（`UsageTrigger`，环上按占用比例绘制 `UsageContextArc`）：悬停弹出、点击可固定、再次点击释放的两行白色浮层（`UsagePopup` / `UsageSurface`，`Placement="Top"`），只显示「上下文窗口」与「缓存命中率」两项数值；没有用量数据时圆环与指标一起隐藏，提示仍留在状态行右侧。`tests/MotionChecks` 的状态栏用例同步验收浮层开合、圆环位置与空态。
- **关于 FinEdu 页补充 llama.cpp 声明与许可证全文**：「第三方许可」卡片新增 llama.cpp 声明（上游 b6500，MIT License，Copyright (c) 2023-2024 The ggml authors；自研离线问答 worker `server-c/local-ai/main.c` 通过私有管道调用并静态链接随仓源码 `server-c/third_party/llama.cpp`；模型权重与引擎资产另行许可），并新增「许可证全文」可折叠列表，逐项展示 FinEdu（本程序，MIT）、Markdig 1.6.0（BSD-2-Clause）、WpfMath 2.1.0 / XamlMath.Shared（MIT，含字体许可说明）、llama.cpp（MIT）与 .NET 8 / WPF（MIT）的原文，支持选中复制；新增 `desktop/Licenses.cs` 存放许可文本，`SettingsWindow.xaml` 新增 `LicenseExpander` 样式。同步修正 `THIRD_PARTY_NOTICES.md` 中 Markdig 版本（1.5.0 → 1.6.0）与 WpfMath 字体许可说明。
- **账户菜单合并设置与退出登录**：侧栏底部不再单独显示「设置」按钮；点击左下角账户按钮弹出账户菜单，含「设置」（右侧提示 `Ctrl + ,`，窗口内按 `Ctrl + ,` 也可直接打开设置）与「退出登录」。选择「退出登录」会取消进行中的任务、清理该会话未完成的共享上传、清除本次运行的密钥状态并重新打开登录页（原切换账户对话框中的退出行为）；未登录、登录失效或本地服务断开时，点击账户按钮仍直接重连并重新打开登录页。新增 `desktop/AccountMenu.xaml(.cs)`（`AccountMenuSettings` / `AccountMenuLogout`）；`tests/ui_login.ps1`、`ui_key.ps1`、`ui_suggestion.ps1` 同步改为经账户菜单打开设置或退出登录。
- **登录方式自动判定**：登录窗口移除登录方式下拉选择，固定以 `mode=auto` 登录；本机密码验证后对在线授权服务执行连接测试（`RemoteAuthority.reachable`），服务有响应则在线登录并刷新离线授权，无响应或确认时断线自动切换为离线登录（只读本机个人资料），均无本机有效离线授权时提示服务未响应且未授权。服务端明确撤销/拒绝不降级离线。显式登录模式保留在本地接口供兼容与回归测试。UI 回归改用受管离线夹具覆盖自动切换。
- **离线登录学生端标签**：离线登录模式下学生端的「学习教练」标签显示为「基本问答」，登录在线后恢复「学习教练」；仅调整标签文案，模式与权限不变。
- **学习提醒弹窗改版**：每日错题复习与周日周报提醒由系统标题栏 + 纯文本原文改为应用内风格弹窗（自绘标题栏、页头图标与来源标签、正文卡片、页脚提示与「标为已读」/「去讨论」按钮）；本机统计摘要与到期错题按条目卡片、事实行与提示框排版，已归档周报按 Markdown 渲染，Esc 关闭不写已读。

### 新增
- **备课设计输出划词引用**：在「备课设计」生成结果里用鼠标左键拖选任意文字，松开即在指针下方弹出「加入对话」「引用这句话」两个按钮；前者把选中文本原样追加到输入框，后者按引用块（每行加 `> `）追加，输入框已有草稿会保留，超出 8000 字符上限时截断并在结果区提示，点击浮条外、切换模式、新建任务或窗口失活即关闭；其余模式与流式/失败态（纯文本块不可选中）不出现浮条。新增 `MarkdownView.SelectionSettled` 事件与主窗 `QuoteBar` 浮条（`QuoteAdd` / `QuoteCite`），`tests/MotionChecks` 新增 `--quote` 回归用例。
- **本地推理组件源码随仓**：将 FinEdu 自研的离线问答 worker（`server-c/local-ai/`）与固定上游标签 b6500（提交 `a7a98e0fffed794396b3fbad4dcdbbc184963645`）的 llama.cpp 源码子集（`server-c/third_party/llama.cpp/`，保留上游 MIT `LICENSE`、`AUTHORS` 与 `licenses/`）纳入仓库；`server-c/build-local.ps1` 改为直接使用随仓源码，不再克隆 llama.cpp。模型权重、已编译的 worker 与 CUDA 缓存仍不提交，远端 `finedu_server_c.exe` 不链接 llama.cpp。README、第三方声明、离线问答/服务端架构文档补充署名、构建方式与分发边界。
- **历史账户选择**：登录页记录本机成功登录过的全部账户名（`%LOCALAPPDATA%\FinEduApp\login-history.json`，仅用户名、不保存密码，最近优先并大小写不敏感去重）；账户名输入框可点击右侧下拉按钮或按 Down 选择历史账户，选择后自动填入账户名并清空密码，仍需重新输入密码才能登录。
- **记住登录信息与自动登录**：登录页新增「记住登录信息」「自动登录」两个复选项。勾选记住后，账户名和密码使用当前 Windows 账户的 DPAPI 加密保存到 `%LOCALAPPDATA%\FinEduApp\login-settings.json`，下次启动自动回填；再勾选自动登录则在本地服务连接成功后自动登录并打开主窗口，失败时关闭自动登录并回到登录页。登录后可在「设置 → 通用设置」关闭自动登录（保留已保存的账户名和密码）；设置页新增「通用设置」导航项与 `GeneralAutoLogin` 开关。注册和切换账户对话框不显示这些选项，也不改动已保存的登录信息；`tests/MotionChecks` 同步设置导航项验收。
- **聊天输入框在线多模态（图片识别 / 文件上传）**：输入框「＋」菜单新增「上传图片…」「上传文件…」，附件条展示所选图片/文件并可移除，发送后随本轮问题一起提交并在气泡中标注附件名称。模型目录新增 `capabilities.images/files`，完全以 DeepSeek `GET /models` 回报的输入模态/能力为准（声明 `image` 才可识别图片，声明 `file`/`document` 或 `api_capabilities` 文件能力才可上传文件），提交时后端再次校验。新增 `POST /attachments`、`DELETE /attachments/{id}`、`GET /multimodal`：图片校验魔数后内联为 `image_url` content block，PDF/Word/PPT/Excel/EPUB/文本先上传 API Files API（按格式选 `user_data` / `text_recognition`）再以 `file_id` 引用；单附件 ≤ 8 MB、每条消息 ≤ 4 个、仅在登录会话内存保存并在发送后一次性消费，日志与错误映射不泄露密钥或文件内容。离线会话禁用多模态（菜单禁用并提示，上传接口 403，`GET /multimodal` 返回离线占位状态），后端 `MultimodalProvider` 与桌面 `IMultimodalGateway` 预留后续离线本地大模型接入点。新增 `tests/test_multimodal.py`（13 项：能力解析、附件校验/配额/TTL、图片与文件内容块、Files API 失败映射、账户隔离、离线拒绝）与 `tests/multimodal_mock.py`、`tests/ui_multimodal.ps1` UIA 冒烟（在线能力可用并经真实文件对话框上传发送、API 仅回报文本能力时菜单禁用并提示）。
- **整合服务端安全加固（P2-01 / P2-02 / P2-03）**：在线访问令牌（`typ=finedu.access`，默认 900 秒，`--access-ttl` 可调）与离线许可证（`exp` 短期在线窗口、`offlineUntil` 独立 7/30 天上限）分离，共享接口只接受访问令牌并逐请求复核设备/用户状态（撤销与禁用立即生效，离线许可证 401）；
  授权库 `users` 增加 `org`（自动迁移旧库，缺省 `default`→`local` 空间，其它 `org-<id>`），共享列表/下载/上传/完成/撤回与游标按组织空间隔离（跨组织 404/422，重启后复核归属）；新增容量与并发限额：活动连接上限（默认 64，超限 503 并优雅关闭）、单空间已发布容量（默认 2 GiB，超限 429）、全局待上传容量（默认 512 MiB，超限 429）、磁盘保留余量（默认 64 MiB，不足 503）。
  Python 参考实现与令牌校验同步支持访问令牌与 `org`。整合测试增至 16 项（新增令牌到期/禁用复核、跨组织隔离、容量与真实并发/连接上限用例），见 [server-c/README.md](server-c/README.md)。
- **整合服务端安全修复（P1-01 / P1-02）**：共享加载在整合模式下改用授权库身份规则——角色与登录名不再按演示账户名推断，而是校验登录名语法（1–64 个可打印字符）并通过授权库确认 owner/role；无法核验归属（如授权库缺少该用户）时保留磁盘原件、不对外提供并记录 warning，恢复后可重新核验，仅确认为损坏的数据才会在启动清理中移除。管理令牌改为以数据库加盐哈希为唯一鉴权依据：环境变量只在库中无哈希时用于首次初始化，已有哈希时普通启动忽略该变量、不再覆盖或恢复旧令牌；`--admin` 通过 `admin-token` 命令显式写入新哈希，旧令牌立即失效；变更写入 `audit` 表记录时间、来源与结果（不含令牌明文）。新增对应回归测试（整合套件 13 项）。
- **统一服务端（授权 + 共享平台）**：新增 `server-c/`，用一个 C 进程与一个端口同时提供线上授权服务（`/health`、`/admin/*`、`/v1/*`，复用 `authority-c/`）与共享平台服务端（六条 `/sharing/v1/*` 路由，复用 `tests/sharing_test_server_c/` 的存储与 HTTP 实现）；共享路由验证 `Authorization: Bearer <accessToken>` 的签名、签发方、时间窗口与设备和用户状态，按组织区分共享空间。提供 `start-server.bat` / `Start-Server.bat` 批处理启动器、`tests/test_unified_server.py` 与 `server-c/README.md`。

- **线上授权服务 C / MSVC 实现**：新增 `authority-c/`，用 C 语言（MSVC x64 工具集构建）实现与 `authority/` 相同的在线授权服务与 SQLite 云数据库：一次性授权码绑定设备、Ed25519（自包含实现，RFC 8032 自检）签名 binding/license 令牌、设备凭证鉴权、管理端预配/撤销、撤销 epoch、`/health` 与设备状态接口；纯 Winsock HTTP 服务（每连接一线程、常量时间比较、响应后半关闭）；`build.ps1` 直接定位磁盘上的 MSVC 工具集与 Windows SDK 并选用 64 位 `sqlite3.dll`（不依赖 vcvars/reg）。两份实现共用同一数据库结构与令牌格式，可互换部署与双向读写。新增 `tests/test_online_authority_c.py`（19 项，含 `RemoteAuthority` 联调与受管登录撤销轮询）与 `authority-c/README.md`，见 [线上授权与交付边界](docs/online-authority.md)。
- **线上授权服务与受管部署**：新增 `authority/` 在线授权服务（一次性授权码绑定设备、设备凭证换取 Ed25519 签名许可证、撤销 epoch、SQLite 参考云数据库、管理端预配/撤销接口）与 `backend/remote_authority.py` 受管适配器（绑定、在线确认、撤销查询与 60 秒后台轮询）；受管发行版通过签名部署策略 + 固定信任锚强制在线激活，缺失或校验失败时拒绝启动、不降级本机模式；默认本机安装仍为未受管的演示模式。隔离采用“一人一个 Windows 账户/设备（OS 级）+ 应用账户 ACL/DPAPI（同账户内）”的分层方案，并如实记录剩余风险与静态加密路线。见 [线上授权与交付边界](docs/online-authority.md)。
- **账户隔离与离线计时**：登录页可为本机账户授权、离线登录和撤销。教师 7 天、学生 30 天，离线不续期；侧栏显示倒计时，到期锁定。离线只读本人学习数据和本机本人发布的资源，不读取模型密钥。见 [离线授权](docs/offline-auth.md)。
- **共享平台联调**：Windows 下运行 `.\.venv\Scripts\python.exe tests\sharing_interop.py`，用桌面端原有登录与共享代码访问独立 Python 测试服；可加 `--server <exe 路径>` 复用同一套检查。临时账户库与共享目录随测试清理。覆盖注册学生 `profile`、分片发布、分页、下载校验、重启恢复与撤回权限，不改变正式桌面端连接方式。
- **本地账户数据库**：后端每次登录从 SQLite 查询账户并校验口令，不再缓存账户表。首次升级将旧双账户的盐、哈希和迭代次数原样导入，保留原文件。已有数据库损坏时拒绝登录，不用默认密码兜底。
- **本机账户注册与隔离**：登录窗口内可切换注册，使用用户名、邮箱、密码和确认密码创建账户；注册不会自动登录或回显邮箱，注册账户按账户 profile 独立保存工作区、学习档案、提醒和密钥封装。注册学生同样可以使用共享平台，资源作者保留实际用户名。
- 师生共用的主窗口「共享平台」：新增搜索、分类、本人发布、分片上传、下载校验和撤回确认。复用本机登录，未接入时显示明确提示，见 [API v1](docs/sharing-api.md)。本机 `create_app` 已挂载 `/sharing/v1` 六个接口，新增 `tests/test_sharing.py` 覆盖鉴权、筛选分页、分片上传、内容校验与撤回。
- **共享平台本机持久化**：`/sharing/v1` 的已发布资源从进程内存改为文件存储，不再因重启应用、重新登录或重启后端而丢失；内置 `teacher` 与全部注册学生账户均可共享，注册学生的作者/所有者保留实际用户名，`mine` 与撤回按实际用户名隔离。受管在线共享使用独立的服务端存储，见 [API v1](docs/sharing-api.md)。
  - 数据目录：`<账户存储目录>/sharing`（桌面 `%LOCALAPPDATA%\FinEduApp\sharing\`，无环境变量覆盖，测试/临时账户路径各自隔离）：`resources/<id>.bin` 文件字节、`resources/<id>.json` v=1 元数据（`v`/`id`/`space`/`owner`/`role`/`kind`/`title`/`description`/`fileName`/`size`/`sha256`/`createdNs`/`createdAt`，不含令牌、密钥、请求头或绝对路径）、`tmp/<uploadId>/part-<index>` 未完成分片；资源为明文，可停后端后查看或删除。
  - 持久化语义：已发布资源在重启应用、重新登录、重启后端后仍可列出（发布时间倒序、同值按 id、新资源在前）、搜索/筛选/只看我的、按原字节校验下载与撤回（仅发布者、撤回后 404）；发布原子（临时文件 + `os.replace`，先 `.bin` 后 `.json`），撤回先删元数据再删文件；下载在锁内复核大小与 SHA-256，缺失/损坏时自愈移除并返回 503 `共享文件暂时不可用，请稍后重试。`，不回传错配字节。
  - 启动与降级：启动时建 `resources\`、清空 `tmp\`、逐个校验资源（严格元数据 + 大小 + SHA-256），移除损坏/孤立/未知/临时文件（只读条目先清除只读属性），健康资源保留，单个损坏不影响启动；元数据 `createdNs` 距平台上限不足 1 秒视为非法并在启动时移除；`sharing` 根或 `resources` 目录本身为符号链接/目录联接时视为存储不可用（不跟随、不触碰外部）；存储根无法准备/扫描时 `create_app` 不崩溃，登录与其他功能正常，六条路由在身份校验后返回 503（桌面显示 `共享服务暂不可用（503）。`）；发布取不到安全时间戳（距上限不足 1 秒）时返回 503 `共享文件暂时不可用，请稍后重试。`，票据保持未完成可重试、不写出资源。
  - 会话与游标：上传票据与临时分片仍绑定会话、不跨重启续传（旧 `uploadId` 返回 404），重启、退出登录、30 分钟过期、长度/哈希/内容校验失败、完成与撤回时清理；配额（32 个/128 MiB）、分片大小与错误文案不变。分页游标绑定 space+user+筛选，签名密钥每进程随机生成、不持久化，重启前签发的游标返回 422 `请检查资源信息或文件格式。`；桌面端每次进入共享平台都会重新加载列表（`Open` 时 `Close()`+`ReloadList()`），无需改动；同一共享数据目录只支持一个后端进程。
  - 测试：新增 `tests/test_sharing_persistence.py`（16 项）与 `tests/test_sharing_restart.py`（4 项），覆盖重启后资源保留/排序/分页、撤回持久化、旧 `uploadId` 404、启动清理损坏/孤立/未知项、下载自愈、存储根不可用 503、写入失败、登出与过期清理、数据目录隔离、无密钥落盘与真实后端进程重启，以及 `sharing` 根/`resources` 为符号链接或目录联接时拒绝并 503（不触碰外部）、只读残留清理、极大 `createdNs` 拒绝，与安全时间戳 503 回归（`test_publish_without_safe_timestamp_returns_503_and_keeps_data`：种子接近上限时发布 503 且不写出资源、票据/分片保留、重试仍 503、重启保留种子、移除种子后恢复发布）；`tests/test_sharing.py` 11 项（含注册学生实际用户名共享）。全量测试 104 → 135。

- **学习提醒与周报**：学生侧栏每天 20:00 提醒复习，周日另推送周报或本地统计摘要；支持关闭、已读去重、下次登录补发，不后台调用模型。
- **档案导出**：周报新增 PPT，进度新增 Excel，保留 Word。覆盖已有文件需确认，写入成功后才替换。
- **学生对话合并**：学习教练成为默认且唯一的学生对话入口，直接答疑与学习跟踪共用当前对话；练习生成和作业点评仍独立，教师端不变。
- **学习教练审批**：主窗口内嵌发送和档案审批卡片，可稍后处理、预览和拒绝写入。输入框左下角提供「每次询问」（默认）、「完全允许」和「自定义」；授权仅用于本对话后续发送和档案写入，仅所属学生可处理原任务草案。

- 教师端「知识答疑」改为「备课讨论」，更新欢迎语、快捷示例、会话标签与教师讨论提示词。保留多轮追问、子代理和独立的「备课设计」；学生端仍为「知识答疑」。

- **教师备课自动委派**：`teacher` 在「备课设计」可开启同一套并行工作流，查看进度或停止整轮。主对话最终整合为一份教案，不携带对话历史、学习档案或记忆。学生调用备课委派接口返回 403。

- **主对话自动委派 · 子代理工作流**：在模型菜单的「思考」下方开启「子代理」。主对话可直接回答，也可动态定义子代理的功能、数量和顺序，单轮最多 8 个，不限固定角色，同名任务分别保留结果。提交后侧栏自动显示进度与建议，可停止整轮，收起后从模型菜单重新查看。默认关闭，含决策和汇总每轮最多 10 次模型请求；仅最终回答可按原模式更新记忆或档案。增加离线工作流与侧栏回归测试。

- **学习教练 + 学习方法论 Skill + 学习档案（仅学生）**：学生端新增第 5 个模式「学习教练」（仅 `student` 可见；`teacher` 提交 `mode=coach` 返回 403 `仅学生账户可使用学习教练。`），按 `backend/skills/study-coach/SKILL.md` 的「学习方法论 Skill」组织七步学习闭环（目标诊断 → 周计划 → 每日学习 → 主动回忆 → 批改归档 → 间隔复习 → 周复盘），支持多轮追问、教练欢迎区、六个快捷示例与「学习档案」入口。
  - 新增 `backend/study.py`：`load_skill` 加载并校验 Skill（frontmatter `name: study-coach` + `## 角色`/`## 七步流程`/`## 提问策略`/`## 批改 Rubric`/`## 文件更新规则` 五节）；`build_coach_prompt` 组装「Skill + `STUDY_POLICY` + 当前学习档案快照」注入教练系统提示词（画像/周计划各 ≤6000 字、进度 ≤4000 字、错题本 ≤6000 字，超出截断并追加 `…（内容过长，已截断）`；周报只列周次；空项 `（尚无）`；读取失败降级不阻塞回答）；`strip_study_markers` 在任何模式下剥离隐藏 `FINEDU_STUDY:` 行；`apply_study_ops` 只接受前 20 条指令，六种 op（`profile`/`plan`/`progress`/`mistake`/`review`/`report`）校验后写入白名单档案文件；`read_archive` 供 `GET /study/archive` 返回档案快照。
  - 学习档案由 AI 自动读写，位于 `%LOCALAPPDATA%\FinEduApp\workspaces\student\study-coach\`：`profile.md`、`plan/plan.md`、`progress/progress.json`、`mistakes/mistakes.csv`（UTF-8 BOM，Excel 友好）、`reports/<YYYY-Www>.md`（按周次倒序保留最新 12 份；导出的 `.docx` 不参与裁剪）。无手动编辑入口；周计划/周报先由教练给草案、经确认后写入；单份画像/周计划/周报 ≤20000 字，错题 500 条、任务 400 条、知识点掌握度 200 项；写入失败只记日志，不影响回答与任务状态。
  - 隐藏指令 `FINEDU_STUDY: {json}`：六种 op 的字段校验、上限、幂等与跳过规则见 HANDOVER §3；任何模式（含 `progress` 报告）均剥离，不出现在正文、复制、对话记录、`history`、报告与导出文档中；仅 `coach` 且在任务置 `completed` 前经 `asyncio.to_thread` 尽力应用；`FINEDU_STUDY:` 协议原文与标记行不得向用户展示。
  - 新增主窗口内学习档案视图 `desktop/StudyArchiveView.xaml`（`.cs`）：在学习教练模式下点「学习档案」按钮切到主窗口内容区的只读视图（不另开窗口；仅 `student` 且仅教练模式可见），`StudyArchiveClose`（无障碍名「返回学习教练」）返回教练视图；只读查看学习方法论、学习者画像、周计划、进度、错题本、周报；周报「查看」在视图内嵌预览（`ArchiveReportPreview`，`ArchiveReportTitle`=`周报 · <周次>`、`ArchiveReportBody`、`ArchiveReportBack`=「返回周报列表」），不再打开 `DocumentWindow`；「导出 Word」仍用 `WorksheetDocx.BuildReport`（页眉 `FinEdu · 学习教练 · 周报`，写入 `reports\<周次>.docx`）；支持「刷新」「打开档案文件夹」「重试」；默认页签按「有周报 → 周报；否则有周计划 → 周计划；否则学习者画像」选择。
  - 新增 `GET /study/archive`（仅 `student`：未登录 401 `请先登录。`、`teacher` 403 `仅学生账户可访问学习工作区。`、读取/校验失败 503 `无法读取学习档案，请检查本地数据。`）；`POST /jobs` 接受 `mode=coach`；`agent.py` 为教练拼接 Skill+档案提示词、不注入学习记忆、不评分、不写自动薄弱点；`coach` 不读写 `learning.sqlite3`，学习档案也不参与记忆注入。
  - 新增 `tests/test_study.py`（12 项 = `StudyStoreTests` 8 + `StudyApiTests` 4），扩充 `tests/study_fixture.py`（画像/周计划/进度/两条错题/周报夹具）；测试总数 67 → 79（service 23、framing 5、metadata 5、auth 10、workspace 6、memory 18、study 12）；`tests/ui_login.ps1` 同步学习教练与学习档案 UIA 冒烟及 `images/FinEdu-coach.png` 预览（见「变更」）。
- **内嵌 MCP 学习记忆（AI 自动决定并记录）**：学生工作区「最近状态」里的「学习记忆」由旧的 500 字单条手填 note 改为记忆列表（偏好 / 薄弱点 / 目标 / 笔记）；不再提供手动输入框、添加按钮或 `POST /workspace/memories`（返回 405），记忆由 AI 在答疑与练习中自动记录，可查看与逐条删除；旧版 500 字学习记忆首次打开时自动迁移为一条 `kind=note`、`source=旧版学习记忆` 的笔记。
  - 新增 `backend/memory.py`：`MemoryStore` 将记忆逐条用 DPAPI 加密写入账户库 `workspaces\student\learning.sqlite3` 的 `memories` 表（`meta` 记录 `memory_schema`）；上限 200 条，内容 1–1000 字、学科/知识点 ≤60 字、标签 ≤10 个、依据 ≤500 字；按 `kind + subject + 归一化内容` 去重合并；`SOURCES`/`TOOL_SOURCES` 增加 `模型记忆`，`remember` 的 `source` 接受 `学习记忆`（默认）、`模型记忆`、`作业点评`。
  - 新增 `MEMORY_POLICY` 隐藏指令协议：student 的 `tutor`/`quiz` 生成时在系统提示词末尾追加该指令，模型若判断本轮出现值得长期记住的学习偏好/目标/薄弱点/笔记，可在回答末尾另起独立行输出 `FINEDU_MEMORY:{单行 JSON}`（`kind`、`content` 必填，可选 `subject`/`tags`/`evidence`，各有长度与数量上限）；`strip_memory_markers` 在任何模式下剥离这些行并解析条目（仅 `tutor`/`quiz` 记录），非法条目静默丢弃，单次最多记录 5 条；`job.answer`、复制与交付只含剥离后的正文；`record_model_memories` 经 MCP `remember(..., source='模型记忆')` 尽力写入，失败只记 warning、不影响答案、成绩与报告；标记内容入库前已由 `generate()` 做密钥脱敏。
  - 进程内 MCP 记忆服务（行式 JSON-RPC 2.0，不监听端口、不联网、不接外部 MCP、不新增依赖）：`initialize`、`notifications/initialized`、`ping`、`tools/list`、`tools/call`；工具 `remember {kind, content, subject?, tags?, evidence?, source?, id?}`、`recall {query?, kind?, subject?, limit?}`（`limit` 1–200，默认 50）、`forget {id}`、`overview {}`。`remember` 传 `id` 可更新已有条目。
  - 答疑与练习（`tutor`/`quiz`）生成前经同一 MCP 客户端 `recall` 取记忆并注入提示词：`学习记忆：{"记忆条目":[...],"最近评价":...,"有错题轮次的知识点":...}`（类型顺序 偏好→目标→薄弱点→笔记，最多 20 条、单条内容 ≤300 字、JSON 总长 ≤4000 字符；记忆条目、最近评价与错题知识点全为空时不注入）；作业点评与备课设计不注入。
  - 作业点评有效评分且含错题时，仍把每个错题知识点自动 `remember` 为 `kind=weakness`、`source=作业点评`、`tags=['错题']` 的薄弱点（不记录回答中的隐藏标记）；写入失败只记日志，不影响成绩保存与返回。
  - 新增 `GET /workspace/memories`（全部条目与 `total`/`byKind`/`byKindLabels`/`bySubject`）与 `DELETE /workspace/memories/{id}`，仅 `student` 可用（`teacher` 403，未登录 401）；`POST /workspace/memories` 已删除（FastAPI 返回 405）；`GET /workspace` 不再返回 `note`，旧 `POST /workspace/note` 与 `StudyNote`/`SaveNote` 已删除。
  - 桌面端记忆区去掉手动添加表单（`MemoryKind`/`MemorySubject`/`MemoryInput`/`SaveMemory`），改为固定提示条 `MemoryHint`、只读记忆列表与每条删除按钮；`MemoryStatus` 只显示短状态（`尚未记录`/`已自动记录`/`已删除`，加载失败 `未能加载学习记忆，请检查本地数据。`、删除失败 `未能删除，请检查本地数据后重试。`），完整提示句统一由 `MemoryHint` 展示一次；`desktop/Backend.cs` 删除 `AddMemory`/`MemorySaveResult`，保留 `Memories`/`DeleteMemory`。
  - 新增 `tests/test_memory.py`（18 项：`MemoryStoreTests` 13 项覆盖存储/旧 note 迁移与损坏重试/MCP 协议/注入选条/自动薄弱点/隐藏标记解析、记录与失败隔离，`MemoryApiTests` 5 项覆盖 `GET`/`DELETE` 记忆接口、无手动 `POST`（405）、自动写入与注入、失败隔离/503、记忆读取失败不阻塞答疑与练习），扩充 `tests/test_workspace.py`（6 项，含记忆接口、答疑与练习注入、自动写入、自动薄弱点、teacher 403）与 `tests/ui_login.ps1`（空态无手动控件 → 加载夹具 → 删除 → 重启保留 → 错题切换 UIA 冒烟）；测试总数 49 → 67。
- 学生侧「最近状态」固定工作区：逐轮保存有效作业评分、知识点、错题和点评，折线图支持点击分数、翻页回看。学习目标、近期评价和易错轮次的知识点用于答疑和练习。
- 每满 5 次成绩额外请求一次 AI 阶段评价。新评价成功保存前一直显示上一份；失败、中断、重启和清空会话均不清空旧评价。工作区内容使用 DPAPI 保护，后端按账户限制访问和任务查询、取消。新增离线服务测试和桌面重启、错题、记忆回归。
- 回复中展示 **思考过程（reasoning）**，可点击表头展开/收起：
  - 后端读取上游 `message.reasoning_content`，先做密钥脱敏再截断到 12000 字符（`REASONING_LIMIT`/`REASONING_CLIPPED`），随 `GET /jobs` 的 `reasoning` 字段下发；上游未返回或思考被关闭时为空字符串。
  - 新增 `desktop/ThinkingPanel.xaml`（`.cs`）：折叠条显示「思考过程 · N 字 · 已收起/已展开」，正文限高 220px 内滚动，内层滚到头时把滚轮转发给外层；文本为空时整条隐藏，调用方直接绑定可空字符串即可。
  - 单次任务在结果区顶部显示一个共享面板（切换任务或进入对话时清空，避免残留上一任务的思考）；知识答疑给每个 AI 气泡各配一个独立面板，展开互不影响。面板内容变化时自动收起，同一内容的轮询重渲染保持用户当前的展开状态。
  - 思考内容不进入「复制结果」「复制对话」，不进入多轮 `history`，也不写入会话记录。
- 侧栏把手（`SidebarToggle`）固定在分界线垂直正中。展开与收起时宽度在 258 和 76 之间平滑过渡，文字与图标渐隐渐显，可中途反向切换。收起后保留 Logo、新建任务、账户和设置。侧栏入场、按钮悬停与选中会话加入轻量动效，遵循 Windows 动画设置。
- **练习生成结果改为「文本 + 文件交付」**：练习生成完成后，结果区在「文本」正文下方显示「文件交付」，自动在 `%LOCALAPPDATA%\FinEduApp\deliveries\<标题>_<任务 ID 前 8 位>\` 生成 Markdown（`.md`）、Word（`.docx`）和 A4 分页 PNG 文件，卡片显示格式、文件名与大小；「打开文件夹」定位输出目录。
  - 新增 `desktop/Delivery.cs`（`DeliveryBuilder`/`DeliveryOpen`）、`desktop/WorksheetDocx.cs`（独立 Word 排版，手写 OOXML，无新增依赖）、`desktop/LatexOmml.cs`（LaTeX → Word 原生公式对象 OMML，无新增依赖）、`desktop/LatexText.cs`（公式无法转 OMML 时的 Unicode 线性文本回退）、`desktop/PngDocumentRenderer.cs`（复用本地 Markdown+LaTeX 渲染器分页，A4 794×1123 DIP、192 DPI、最多 20 页）与 `desktop/DocumentWindow.xaml`（`.cs`）（应用内 Markdown+LaTeX 文档预览窗）。
  - **Word 文档改为独立 Word 排版**：不再复用 Markdown 结构解析（原 `desktop/MarkdownDocx.cs` 移除），自有内容扫描器与版式（题头、姓名/班级/日期行、深青小节条带、选择题/选项/引用/列表/表格/代码块、参考答案另起页、页眉页码与页脚提示）；公式转为 Word 原生公式对象（OMML），可在 Word 中双击编辑；解析异常或空公式整条回退为可读线性文本。`.md` 仍保留原始 Markdown 与 LaTeX，不做改动。
  - Markdown 文档在应用内 `DocumentWindow` 打开（「用系统程序打开」可交给系统默认程序），Word 与图片通过系统默认程序外部打开；仅「练习生成」生成文件交付，其他模式与知识答疑不生成；生成失败时在交付区显示错误，不影响文本结果与复制行为。
  - 交付文件写入本机数据目录 `deliveries\`，不进入会话记录、不自动清理；不引入新依赖。
- 结果区与知识答疑对话气泡加入本地离线 **Markdown 与 LaTeX 数学公式渲染**：
  - 新增 `desktop/MarkdownView.xaml`（`.cs`）、`desktop/MarkdownRenderer.cs`、`desktop/LatexRenderer.cs`，引入 NuGet 依赖 `Markdig 1.6.0` 与 `WpfMath 2.1.0`。
  - 支持标题（H1–H6）、加粗/斜体/删除线、行内代码胶囊、有序/无序与任务列表、引用块、圆角 GFM 表格（支持列对齐与横向滚动）、带语言标头与「复制」按钮的代码块、分割线。
  - 支持行内（`$...$`、`\(...\)`）与独立块级（`$$...$$`、`\[...\]`）LaTeX 公式矢量渲染；预处理自动保护代码块与货币金额（如 `$100`）；归一化兼容 `aligned`/`align*`/`cases`/`bmatrix`/`vmatrix`/`Bmatrix`/`matrix`/`array`、`\dfrac`/`\mathbb`/`\mathbf`/`\operatorname`/`\implies`/`\iff`/`\overrightarrow` 及公式内中文；行内公式按数学轴对齐基线；独立公式支持横向滚动与右键复制 LaTeX 源码；超长或语法异常公式优雅降级为等宽源码。
  - 适配浅色 AI 气泡/结果区、深青用户气泡（反色白字公式）与错误红字纯文本三种主题；单行简单气泡自动收缩宽度，复杂块级气泡将垂直滚轮转发给外层对话滚动区；「复制结果」「复制对话」保持输出原始 Markdown 与 LaTeX 源码。
  - 安全边界：禁用 Markdown 远端图片自动拉取（占位文本），链接仅允许 `http://`/`https://`。
- 新增 **demo 版账户系统（内置 teacher / student 两个 demo 账户，输入式登录）**：
  - 后端新增 `backend/accounts.py`：账户文件 `%LOCALAPPDATA%\FinEduApp\account.json` 只保存两个 demo 账户（`teacher`、`student`）的 **加盐 PBKDF2-HMAC-SHA256 哈希**（各 600000 次迭代、16 字节随机盐），不保存明文或可逆密文；首次启动自动创建，旧版单 `admin` 账户文件自动迁移为这两个 demo 账户；写入走临时文件 + 硬链接/原子替换，文件上限 8 KB，读取失败时标记 `loadError` 并不放行登录。
  - 新增 `/auth` 端点：`GET /auth/state`（返回 `accounts`）、`POST /auth/login?username=teacher|student`、`DELETE /auth/logout`；已移除 `POST /auth/setup`。口令请求体是 DPAPI(CurrentUser) 封装的 UTF-16LE 口令，不在回环套接字上明文传输；登录成功后签发只存在于后端内存、绑定账户名的 bearer 令牌（`X-FinEdu-Auth`），登出或后端重启即失效。
  - 鉴权在后端强制执行：除 `/auth/state`、`/auth/login` 外所有接口都要求 `X-FinEdu-Session` + `X-FinEdu-Auth`；按账户 60 秒内连续 5 次密码错误锁定登录；口令规则 1–128 位且不含控制字符；未知账户与错误密码返回同一文案「账号或密码不正确。」；错误文案固定为中文，不回显口令。
  - 桌面端新增 `desktop/LoginWindow.xaml`（`.cs`）：每次启动显示「FinEdu 账户登录」，在「账户名」输入框输入 `teacher` 或 `student` 并输入密码（输入式账户，无下拉、无首次设置/二次确认）；启动时以模态窗口拦截，未登录不进入主界面，取消登录即退出应用。左下角账户按钮显示内置用户头像与当前账户名（无障碍名称为 `已登录：teacher` / `已登录：student`），已登录时点击可在两个账户间切换或重连后重新登录。
- 新增内置用户头像 `desktop/Assets/UserAvatar.png`（256×256 PNG，`<Resource>` 嵌入）：左下角账户按钮改为圆形头像 + 当前账户名；登录窗口提示不再展示 demo 账户名或口令（凭据说明见 `README.md`）。
- 新增 `tests/test_auth.py`（10 项 = 9 项鉴权 + 1 项并发初始化）覆盖自动创建 teacher/student、密码与账户名一致才通过、未知账户/错误密码、仅存哈希与旧 admin 文件迁移、受保护接口、登出、口令规则 1–128、按账户失败锁定、重启后仍可登录、账户文件损坏。
- **账户切换对话框支持退出登录**：在切换账户对话框中新增「退出登录」（`LogoutButton`；启动登录页与重新登录对话框不显示）。退出会先取消本地进行中的任务并禁用输入区，再调用 `DELETE /auth/logout` 作废令牌、取消服务端任务并清除本次运行的密钥状态，随后停止并重启本地服务、重新打开登录页；取消重新登录则停在未登录主窗口（账户显示「未登录」、模式入口隐藏、输入区禁用），再次点击左下角账户可登录。退出登录保留本次运行已生成的会话记录（未登录时隐藏），不清理交付文件。同步更新 README、HANDOVER 与 `tests/ui_login.ps1` 的 UIA 冒烟；测试辅助函数 `Get-Root` 现在只把带标题的顶层动作窗口（`ControlType.Window`）当作应用窗口，避免与进程同 PID 的输入法状态栏（如搜狗 `SoPY_Status`）干扰窗口识别。

### 变更

- **本地 .NET SDK 环境**：仓库内 `.tools\sdk` 提供 .NET SDK 8.0.428（win-x64，官方包 SHA512 校验；`.tools/` 不纳入版本库）；`Start.cmd` 优先使用它，并把 `DOTNET_CLI_HOME`、NuGet 缓存/暂存、`TEMP`/`TMP` 指向 `.tools` 下的目录，启动应用前恢复原 TEMP；系统没有可用 `python` 时回退使用现有 `.venv\Scripts\python.exe`。桌面工程与 `StudyChecks` 均已通过 Release 构建。

- **子代理混合并行**：主对话可指定前置任务，独立分支并行执行，按原委派顺序汇总。所有对话共享 8 个生成请求名额。侧栏显示并行数、任务编号与等待关系，顶部固定「停止整轮」。失败或取消会终止其他在途分支。

- **桌面滚动条**：统一使用细圆角滑块，悬停加宽、拖动加深，深色会话列表使用浅薄荷色。保留横纵向拖动和轨道翻页，不改思考强度选择器。

- 学习档案由独立 `StudyArchiveWindow` 弹窗改为主窗口内视图 `StudyArchiveView`（`MainWindow.xaml` 的 `Archive`）：点「学习档案」隐藏任务区/学生工作区并显示只读档案视图，周报「查看」改为视图内嵌预览（`ArchiveReportPreview`/`ArchiveReportTitle`/`ArchiveReportBody`/`ArchiveReportBack`，标题 `周报 · <week>`）；`StudyArchiveClose` 文案/无障碍名改为「返回学习教练」；删除 `DocumentWindow.ForReport` 与 `PreviewLabel`（`DocumentWindow` 仅保留 Markdown 交付预览）；新增预览 `images/FinEdu-archive.png`（1160×790）；`-StudyPreview` 重截 `FinEdu-student/workspace/coach/archive.png`，`-UpdatePreviews` 另重截 `FinEdu-login/preview.png`；离线测试仍 79 项，无后端/接口变更。
- 学生端模式栏新增第 5 个「学习教练」入口（`CoachMode`，仅 `student` 可见；教师/学生各四个可见模式，`coach` 与 `tutor` 共用多轮对话、气泡、追问历史、复制对话与停止生成）；教练欢迎区（「今天想怎么学？」+ 七步闭环副标题）、六个快捷示例（「开始目标诊断」「生成周计划」「今日学习卡」「主动回忆」「帮我批改」「周复盘」，点击填入输入框）与「学习档案」按钮随模式/账户显示（点击后在主窗口内打开学习档案视图，不另开窗口；`StudyArchiveClose`/无障碍名「返回学习教练」回到对话）；教练模式 `Hint` 为「和教练说你的学习目标，或粘贴你的作答…」、空态文案为「告诉教练你的学习目标，或从下面的示例开始」。
- `backend/agent.py` 的 `generate(..., coach='')` 新增教练提示词参数；`ROLES['coach']` 与 `MULTI_TURN_NOTE` 生效，教练任务不注入学习记忆、不记录模型自动记忆、不评分、不写自动薄弱点；`strip_study_markers` 对所有模式的回答剥离 `FINEDU_STUDY:` 行（`progress` 报告同样剥离），仅 `coach` 应用档案指令；档案写入失败不影响回答、任务状态、成绩与报告。
- `tests/study_fixture.py` 增加 2026-W51 学习档案夹具（画像、周计划、进度、两条错题、周报）并保留两条学习记忆；`tests/ui_login.ps1` 补充学习教练/学习档案 UIA 冒烟（教练模式欢迎区、六个示例、主窗口内学习档案视图六页签（默认周报页）、视图内嵌周报预览（`ArchiveReportPreview`/`ArchiveReportTitle`/`ArchiveReportBody`/`ArchiveReportBack`）、导出 Word、刷新与 `StudyArchiveClose` 返回学习教练（不打开独立窗口）；证据 `05-coach-welcome.png`～`16-archive-returned.png`（06–16 为主窗口截图，`16-archive-returned.png` 为从周报预览点「返回学习教练」后的教练欢迎页））并重截 `images/FinEdu-coach.png`、`images/FinEdu-archive.png`（`-StudyPreview` 重截 `images/FinEdu-student.png`、`images/FinEdu-workspace.png`、`images/FinEdu-coach.png`、`images/FinEdu-archive.png`；`-UpdatePreviews` 另含 `images/FinEdu-login.png`、`images/FinEdu-preview.png`；`-EvidenceDir` 另存 16 张流程截图）。
- 学生工作区的「学习记忆」改为 AI 自动记录的记忆列表（仅查看 + 每条删除按钮）：列表展示类型、学科/知识点、`#标签`、来源与时间、正文和可选依据；计数、状态与空态提示同步更新，不提供手动添加或编辑。旧 500 字单条输入框、`StudyNote`/`SaveNote`、`Workspace.memory`/`save_note`、旧 `note` 字段以及 `POST /workspace/memories`、`AddMemory` 已移除，不再回填输入框。
- 旧版学习记忆迁移：首次打开工作区时把旧 `notes` 行内容（超 1000 字截断）幂等写入为一条 `id=mem_legacy0001` 的笔记；旧行保留但不再读取，迁移失败不阻塞打开。
- 学习记忆仅 `student` 可用，继续使用 Windows DPAPI 逐条加密保存于本机 `workspaces\student\learning.sqlite3`，不联网、不写入日志或会话记录；界面提示「学习记忆由 AI 在答疑与练习中自动记录；可删除不想保留的条目，勿填写个人信息。」。
- `tests/test_workspace.py` 与 `tests/study_fixture.py` 同步新契约与夹具（两条固定 id 记忆：`mem_fixture01` 作业点评薄弱点、`mem_fixture02` 模型记忆偏好）；`tests/ui_login.ps1` 每次运行都包含「空态且无手动添加控件 → 加载两条夹具记忆并查看 → 删除一条 → 重启确认删除持久/剩余条目仍在 → 错题切换」，断言 `MemoryStatus` 依次为 `尚未记录` → `已自动记录` → `已删除` → `已自动记录`，`MemoryHint` 始终显示完整提示句；`-StudyPreview` 重截 `images/FinEdu-workspace.png`、`images/FinEdu-student.png`；`-UpdatePreviews` 另重截登录页与主界面预览（`images/FinEdu-login.png`、`images/FinEdu-preview.png`，也重截 `images/FinEdu-student.png`、`images/FinEdu-workspace.png`）。
- 练习生成结果区在正文上方新增「文本」小标题（`AnswerLabel`），原 `Answer` 文本与复制逻辑保持不变；切换模式/会话记录时交付区按当前任务与状态显示或隐藏。
- 学生侧栏收起时，「新建任务」与「最近状态」之间留出 18 DIP，与上方 Logo 的间距保持一致。
- 登录窗改为输入式账户名（不再有首次设置/确认密码/下拉选择）；demo 账户固定为 `teacher`、`student`，密码与账户名相同。
- 知识答疑改为上方连续对话、底部固定输入框。支持单条回答复制、回到最新、快捷示例和生成中停止；四种模式的底部 AI 与隐私提示居中显示。
- 重新设计思考等级滑块：青蓝紫波带随档位改变波幅与流速，点击或按键时星芒圆钮从当前位置滑向目标并轻微回弹。拖动仍实时预览、松手提交；关闭系统动画时直接切档。
- 思考档位和顺序以远端 `effort.supported_levels` 为准，不再额外添加「关闭」。前后端统一校验可选档位，刷新后若原选择失效则使用有效的远端默认档或第一档。
- `Start.cmd` 已存在 exe 时改为每次启动静默执行增量构建（`dotnet build desktop\FinEduApp.csproj -c Release`），SDK 不可用或 exe 被运行中的实例锁住时回退现有 exe，避免改了界面后仍启动旧版本。
- 设置窗口左侧导航项的 UIA 名称改为纯标题文本（`密钥设置` 等），便于自动化读取。
- 主界面左下角新增「设置」按钮，点击打开新的设置窗口（`desktop/SettingsWindow.xaml`/`.cs`）：左侧为功能导航（密钥设置、关于 FinEdu），右侧为详细设置区；新增只读的 `desktop/KeySettings.xaml`/`.cs` 作为「密钥设置」页，展示密钥与账户绑定状态并提供「重新读取状态」，不提供密钥输入或移除（密钥只来自 `FINEDU_DEEPSEEK_KEY` 与账户绑定密文）；「关于 FinEdu」页展示版本、本机数据目录与第三方许可说明；删除旧 `desktop/KeyWindow.xaml`/`.cs`。
- 更新后端系统提示词 `SYSTEM_SUFFIX`（`backend/agent.py` 及对应测试 `tests/test_service.py`），引导模型使用清晰的中文 Markdown（含表格、代码块）与 LaTeX 公式作答。
- 重截多轮对话预览图 `images/FinEdu-chat.png` 以展示 Markdown 代码块、深青气泡内反色 LaTeX 与块级数学公式效果。
- 结果区布局改为「思考面板 / 正文」两行并按内容自适应；新增 2 项离线测试（思考透传与脱敏、长度上限与缺省），测试总数 28 → 30。
- **删除「DeepSeek 密钥设置」窗口**（`desktop/KeyWindow.*`）与后端 `PUT/DELETE /credential`：DeepSeek 密钥不再有界面入口，改为 **账户绑定的加密变量**——后端在登录时从环境变量 `FINEDU_DEEPSEEK_KEY` 读取（存在且有效则重新封装保存），否则解开已保存的密文；密文写入 `%LOCALAPPDATA%\FinEduApp\secret.dpapi`，用 DPAPI 加 **登录密码派生的熵**（PBKDF2，独立上下文）封装，没有正确密码即使同一 Windows 用户也解不开。密钥只在登录期间存在于后端内存，登出或后端重启即清除；环境变量变更需重启应用生效。
- `/status` 去掉 `remembered` 字段，改为返回 `{configured, loadError, stored}`（`stored` 表示密钥已按账户加密保存，仅本次运行时为 false）；密钥来源变化会取消进行中的任务并清空模型目录；`backend/agent.py` 的 401 文案改为「密钥无效，请检查环境变量后重启。」。
- 左下角「密钥设置」按钮改为账户按钮（`AutomationId=Account`）：圆形内置头像 + 当前账户名（无障碍名称为 `已登录：<账户名>`），点击用于重连本地服务、重新登录或在两个 demo 账户间切换；`KeyState` 文案改为「已配置 · 账户绑定加密保存」/「尚未配置密钥（设置环境变量 FINEDU_DEEPSEEK_KEY 后重启）」/「密钥不可用，请检查环境变量 FINEDU_DEEPSEEK_KEY 后重启。」。
- 既有 `tests/test_service.py`、`tests/test_framing.py` 同步到新凭据模型（登录时绑定密钥、移除 `/credential` 用例），新增「环境变量密钥按账户封装」「存储失败不影响本次会话」「解封失败报告 loadError」等用例；测试总数 30 → 42 → 43。

### 修复

- **「学习档案」按钮点不动、标题行把模式栏挤动**：主窗口使用 `WindowChrome CaptionHeight="60"`，标题行落在窗口框架的标题拖拽带内；「学习档案」按钮没有声明 `WindowChrome.IsHitTestVisibleInChrome="True"`，鼠标点击被标题带吞掉（UIA 的 `InvokePattern` 会绕过命中测试，因此自动化冒烟看不出问题，人工点击却毫无反应）。同时按钮原有的 `Margin="16,7,0,0"` 会把标题行撑得比标题高，进入/退出「学习教练」模式时整条模式栏被顶下移约 6px。现在按钮改为 `Margin="16,0,0,0"` + `VerticalAlignment="Center"`（标题行高度只由标题决定，模式栏不再随模式切换位移），并加上 `WindowChrome.IsHitTestVisibleInChrome="True"`（鼠标可正常点击）。
  - `tests/ui_login.ps1` 新增 `Click-Mouse`（真实鼠标点击；UIA 调用绕过命中测试，覆盖不到标题带内的控件）与「进入教练模式时模式栏不得移动」的断言，使这类回归能被自动发现。
- **Python 3.11 下本地服务启动失败**：`backend/sharing.py` 的 `_is_link` 直接调用 Python 3.12 才有的 `Path.is_junction()`，而 README 与 `Start.cmd` 允许使用 Python 3.11；启动时 `sharing.load()` 抛出 `AttributeError`，登录页显示「本地服务启动失败，请检查依赖后重试。」。现在 3.11 下在 Windows 用 `lstat().st_file_attributes` 的 `FILE_ATTRIBUTE_REPARSE_POINT` 兜底识别符号链接和目录联接（3.12+ 仍使用 `Path.is_junction()`），并同步修正 `tests/test_sharing_persistence.py` 的断言；`tests.test_sharing_persistence` 全部 16 项通过。

### 文档

- 更新 `README.md` 账户与数据目录说明（注册入口、账户间 profile 隔离、演示账户共用数据），并在登录/注册章节加入登录页与注册页截图（重截 `images/FinEdu-login.png`、新增 `images/FinEdu-register.png`）；同步 `HANDOVER.md` 截图清单、测试计数与文档说明。`tests/ui_login.ps1` 以 UTF-8 BOM 保存并以 `__COMPAT_LAYER=DPIUNAWARE` 启动被测应用，避免 Windows PowerShell 5.1 解析中文失败及高 DPI 下截图/UIA 几何错位，`-UpdatePreviews` 现同时重截注册页。
- 仓库预览截图统一移至 `images/` 目录；`README.md` 图片链接与源码导航、`tests/ui_login.ps1` 重截路径、`HANDOVER.md` 文件表与提交身份哈希、`CHANGELOG.md` 中的截图路径同步更新。
- 更新 `README.md`（学习教练「查看与导出」改为主窗口内学习档案视图与内嵌周报预览、新增 `images/FinEdu-archive.png`、FAQ/数据目录/源码导航/测试命令同步）、`HANDOVER.md`（文件表 `StudyArchiveView`、`DocumentWindow` 仅 Markdown 预览、§3/§4 红线/§5/§6/§7/§8/§9/§10 同步主窗口内视图与内嵌预览、预览表加 `images/FinEdu-archive.png`、红线 16 禁止恢复独立弹窗）与 `CHANGELOG.md`，记录学习档案由独立弹窗改为主窗口内嵌视图。
- 更新 `README.md`（新增「学习教练」章节：七步闭环、学习方法论 Skill、学习档案文件与查看/导出 Word、学习记忆与学习档案分工、本轮不包含的 P1/P2；同步功能表、账户与模式、数据目录、离机数据、使用限制、常见问题、开发与测试说明、源码导航与预览图 `images/FinEdu-coach.png`）、`HANDOVER.md`（文件表、§3 `POST /jobs mode=coach`、`GET /study/archive`、`FINEDU_STUDY:` 六种 op 与上限、Skill 注入与档案快照、写域/共享文件、§7 冒烟清单、§8 教练模式/学习档案窗/周报 UIA 表、§9 快照与限制/红线、§10 模板）与 `CHANGELOG.md`，记录学习教练、学习方法论 Skill 与学习档案。
- 更新 `README.md`（学生工作区「学习记忆」改为 AI 自动决定并记录：说明、数据目录、使用限制、常见问题、源码导航与测试说明）、`HANDOVER.md`（文件表、接口与 MCP 契约、隐藏指令协议、注入选条与自动薄弱点规则、写域、冒烟清单、UIA 表、快照与限制、红线）与 `CHANGELOG.md`，记录内嵌 MCP 学习记忆的自动记录方案。
- 更新 `THIRD_PARTY_NOTICES.md`（补充 Markdig 与 WpfMath / XamlMath.Shared 许可声明）、`README.md` 与 `HANDOVER.md`。
- 补充思考过程的文件清单、`/jobs` 契约与 UIA 约定（`README.md`、`HANDOVER.md`）。
- `README.md` 新增「账户与登录（demo 版）」并改写密钥与数据边界；`HANDOVER.md` 同步 `/auth` 契约、账户文件、`secret.dpapi`、登录窗口 UIA 约定与红线。
- 更新 `README.md`（功能表、练习生成文件交付、数据目录、使用限制、源码导航与常见问题）、`HANDOVER.md`（文件表、写域、冒烟、UIA 与交付边界）与 `CHANGELOG.md`，记录练习生成交付功能。

## [0.3.0] - 2026-12-16

### 新增

- 知识答疑改为多轮对话模式：左侧「会话记录」列出本次运行中的对话与任务，对话以聊天气泡展示提问与回答；首轮完成后输入区切换为「你想继续追问什么？」「发送追问」，连续追问会把当前对话中此前成功完成的轮次作为 `history` 一并发送；支持「停止生成」、失败/取消提示、自动滚动到底部与「复制对话」（完整「你：… / AI：…」文本）。失败或取消的提问不会进入后续上下文。
- 会话与任务管理：左侧记录右键菜单提供「重命名…」「复制内容」「删除…」「清空全部历史…」；新增 `desktop/RenameWindow` 重命名会话窗口（最多 80 字符、空名称校验）；对话与单次任务按各自格式复制内容；删除进行中的条目或清空全部历史会取消对应后台任务；右键空白区域不弹出菜单；WPF 列表在右键行时会按系统行为切换选中，但菜单操作始终以被右击行为准。
- 后端 `POST /jobs` 支持可选 `history`（`user`/`assistant`、每条 1–8000 字符、最多 24 条，与当前提问合计 ≤28000 字符）；多轮请求在原系统提示词后追加「这是多轮对话：请结合上文回答当前问题，不要重复已经讲过的内容。」；`POST` 请求体上限提升到 200000 字节；校验错误文案更新为「请检查任务类型、输入长度、对话历史及所选模型参数。」。
- 新增 8 项离线测试（历史契约与校验、多轮请求体与提示词、历史条数/字符上限与 `对话上下文过长` 错误、单次任务不带 `history`、真实 HTTP 200000 字节上限等），测试总数 20 → 28。
- 新增 `images/FinEdu-chat.png`、`images/FinEdu-menu.png` 预览图并在 README 展示多轮对话与右键菜单。

### 变更

- 左侧栏「本次任务」改为「会话记录」；空态提示「还没有会话」；条目显示名称（首问或重命名标题，过长省略）、模式与时间、状态；对话条目首问完成后保留第一问作为名称。
- 结果区在知识答疑对话模式下标题显示「对话」、空态为「输入问题，开始一段对话」，其它模式仍显示「生成结果」；提交/追问按钮、输入区标题与提示随模式及当前选中条目切换；「填入示例」只在会话首问时显示。
- 选中知识答疑对话时输入框作为新追问输入框并清空草稿；选中单次任务时载入其原始问题；切换任务类型或点击「新建任务」会取消对旧条目的选中。
- 版本号提升至 0.3.0，并同步 `app-meta.json`、程序集与清单文件；README 预览图重截（`images/FinEdu-preview.png`），思考滑块预览同步为带会话记录的新界面（`images/FinEdu-effort.png`）。

### 修复

- 修复追问完成后气泡与状态不更新、误显示生成失败的问题（补 `Entry.BeginTurn()`，`ApplyUpdate` 以条目当前状态更新进行中的用户消息，并在取消时保留「已取消生成。」提示）。
- 修复删除当前条目或切换选中后，追问输入框残留其它任务草稿的问题。
- 修复失败/取消的用户气泡未变淡的问题（`ChatMessage.Failed` 增加属性变更通知）。
- 修复右键菜单依赖当前选中导致操作目标不一致的问题（按点击行定位目标，并在操作前清除记录）。

### 文档

- README 更新功能简介、多轮对话与右键管理操作说明、会话历史截断/后端校验限制与预览图；HANDOVER 更新代码地图、接口契约（`history`）、红线、写域分工、验证手册、UIA 速查与已知限制。

## [0.2.0] - 2026-12-15

### 新增

- 模型与思考等级改为输入区右下方的胶囊式浮层菜单（「模型」与「思考」两行入口、模型/档位列表、右侧勾选、恢复默认；模型列表内可刷新）：应用通过 DeepSeek `/models` 读取当前 API Key 可用模型、上下文窗口、输出上限和支持的思考档位；悬停胶囊可查看当前模型的上下文与输出上限；模型变更与思考档位会随任务请求发送。
- 思考等级改为 Codex 风格的滑块浮层：Gemini 浅色渐变圆角轨道上随档位变化显示像素辐射波纹、脉冲粒子、光晕与拖拽尾迹，滑块为白色圆形旋钮（最高档与拖动时带强调色光环）；支持点击刻度、拖动（拖动中实时预览档位与选中刻度，松手吸附并提交）、键盘 `←`/`→`/`Home`/`End`，选档后浮层保持打开；模型无思考档位时「思考」入口禁用；「关闭」档不发送 `reasoning_effort`。
- 思考滑块视觉仅风格参考 Codex，不参考或移植其他开源项目：新增 `desktop/EffortSlider.cs`（WPF 自绘）与 `THIRD_PARTY_NOTICES.md`；不含角色精灵/图片素材与模型家族切换。
- 切换知识答疑、备课设计、练习生成和作业点评时，选中标记滑向目标栏目，问题标题与示例提示从对应方向淡入。关闭 Windows 动画效果后直接切换。
- 品牌更名为 FinEdu：侧栏品牌区、窗口标题、文档与预览图统一使用 FinEdu；可执行文件、命名空间与数据目录仍保留 `FinEduApp`，以兼容启动脚本、快捷方式与已保存的密钥。
- 新增根目录 `app-meta.json` 作为程序元数据的唯一来源（`name`、`version`、`codename`、`description`），前端启动时读取；仓库根目录副本优先于构建副本，修改后重启即可生效，无需重新编译。
- 侧栏品牌名右侧新增胶囊形版本代号标签：`alpha` 为琥珀色、`beta` 为薄荷绿，其他合法代号为中性色，留空或非法时隐藏；悬停提示显示具体版本号。
- 新增 `tests/test_metadata.py`（5 项测试），校验元数据文件为 UTF-8 JSON 对象、名称与描述非空、版本号符合语义化格式、代号为受支持的发布阶段。

### 变更

- 移除固定的 4096 tokens 输出上限，使用远端公布的单次输出上限；没有元数据时由服务端使用默认值。长任务最长可运行 30 分钟，不含排队。
- 输入区快捷键提示文案改为「按下 Ctrl + Enter 进行提交」。
- 版本号提升至 0.2.0，并同步到程序集、清单文件与窗口标题；预览图更新为带 FinEdu 品牌、版本胶囊与模型/思考胶囊的新界面，思考滑块预览图更新为 Gemini 轨道与白色圆钮效果。
- 移除顶部标题右侧的模型名胶囊标签，标题区只保留「AI 教育工作台」；模型与思考等级不再占用独立栏目，改为输入区右下角的胶囊与浮层选择。
- 模型与思考浮层宽度改为按视图自适应：主菜单/模型列表 360 px、思考滑块 316 px；胶囊中的模型名最大宽度由 112 px 增至 190 px，减少长模型名截断。
- 选择模型后浮层关闭并重置为该模型默认档位；在思考滑块中调整档位后浮层保持打开（不再因选档关闭），可继续调整，按 Esc 返回主菜单或点外部关闭。
- 思考滑块移除角色精灵、9 个模型家族的配色/探测与速度线，固定使用 Gemini 浅色配色与白色圆形旋钮；删除 `desktop/RunnerThemes.cs`、`desktop/Assets/Runners/` 与精灵素材，`EffortSlider.SetState` 简化为 `(options, currentEffort, enabled)`；第三方声明不再包含滑块相关的外部内容。

### 修复

- 修复标题栏最大化按钮初始化时因 `ToolTip` 暂为空而触发的无障碍名称绑定错误。

### 文档

- 新增 `HANDOVER.md`：面向多 AI 并行改动的交接指南，覆盖代码地图、前后端接口契约、安全红线、写域分工与共享文件规则、常见改动配方、UIA/截图/后端验证手册、已知限制和接管开场模板。
- README 增加协作交接入口链接；项目上级目录增加 `HANDOVER.md` 入口指针（不随仓库提交）。
- README 增加「思考等级滑块」小节与 `images/FinEdu-effort.png` 效果图（Gemini 渐变 + 白色圆钮）；HANDOVER 补充滑块代码地图、UIA 定位方式与尺寸调整配方；新增并更新 `THIRD_PARTY_NOTICES.md`（第三方组件声明；滑块为自有设计，仅风格参考 Codex）。

## [0.1.1] - 2026-12-15

### 修复

- 修复密钥设置窗口未回显「记住密钥」状态、重新应用密钥时可能误删本地加密密钥的问题。
- 修复本地后端意外退出后界面无法恢复的问题：检测子进程退出、提示用户并把进行中的任务标记为失败；点击「密钥设置」可重启后端并重新连接（后端重启会分配新端口）。
- 修复启动失败或超时后遗留 Python 子进程的问题；关闭窗口时等待后端退出，超时则强制结束进程树。
- 修复轮询偶发失败会遗留后台任务并锁住任务条目的问题：状态查询最多重试 3 次，最终失败前尽力取消后端任务。
- 修复默认窗口在较小屏幕或较高缩放比例下超出可用工作区的问题。
- 修复 `Start.cmd` 在 `python` 不可用而仅有 `py` 启动器、旧版 `.venv` 失效、缺少全局 .NET SDK、缺少 .NET 8 Desktop Runtime 等场景下的启动与提示问题。

### 安全与稳定

- 后端拒绝携带 `Transfer-Encoding` 的 PUT/POST 请求，避免绕过请求体大小限制；403 与 413 响应同样返回 `Cache-Control: no-store`。
- 读取本地加密密钥文件前限制文件大小，避免异常文件导致后端启动失败。
- 新增真实 HTTP 分帧、密钥轮换存储失败、损坏密钥文件等自动化测试。

### 文档

- 更新 README 的启动方式、任务取消与本地服务断开后的恢复说明，并更新预览图。

## [0.1.0] - 2026-12-15

### 新增

- 构建 FinEduApp AI 教育工作台：WPF（.NET 8）桌面前端与 FastAPI 后端。
- 提供知识答疑、备课设计、练习生成、作业点评四种独立任务，支持示例填入、多任务并行创建、任务切换、取消和结果复制。
- 接入 DeepSeek Chat Completions API，使用 `deepseek-flash` 模型，单次输出上限为 4096 tokens。
- 密钥安全边界：密码框输入、DPAPI（CurrentUser）封装传输、后端管理与可选加密保存；前端仅显示配置状态，不提供密钥读取接口。
- 异步任务调度：后端连接池最多 3 个并发请求、12 个等待任务，支持排队、取消、超时和状态轮询；前端不会阻塞界面线程。
- 自定义标题栏：主窗口与密钥设置窗口使用 WindowChrome 和 DWM 合成，保留拖动、双击最大化/还原、窗口边缘缩放、Windows 11 贴靠布局和 DPI 适配。
- 提供启动脚本、项目文档、预览图和自动化测试。

### 修复

- 修复自定义标题栏最大化按钮无法响应普通 WPF 点击的问题；补充原生鼠标消息捕获，保留贴靠布局并支持移出取消操作。
- 修复最大化时客户区越界，以及标题按钮遮挡顶部缩放边缘的问题。

### 说明

- 首个版本，不包含持久会话库、文件解析或自主工具执行。
