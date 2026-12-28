using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Threading;
using FinEduApp;
using FinEduTests;

namespace Round2Checks;

/// <summary>
/// Round 2 desktop checks for background tasks: tray icon, close confirmation, one-time in-app
/// notices and resuming the original record. Everything runs against an isolated loopback stub
/// and a throwaway LOCALAPPDATA profile; no real backend, account or model is touched.
/// </summary>
internal static partial class Program
{
    private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly string RepoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
    private static readonly List<string> failures = new();
    private static int passed;

    private const string PracticeResultJson = """
{"title":"一次函数练习","questions":[{"id":1,"type":"choice","stem":"下列函数中，是一次函数的是（　）","options":["A. y=1/x","B. y=2x-3","C. y=x²","D. y=√x"],"knowledge":"一次函数","difficulty":"基础","answer":"B","explanation":"形如 y=kx+b（k≠0）是一次函数。"},{"id":2,"type":"fill","stem":"已知一次函数 y=kx+5 的图象经过点 (2,11)，则 k=____。","options":[],"knowledge":"待定系数法","difficulty":"基础","answer":"3","explanation":"2k+5=11，k=3。"}],"score":0,"correct":0,"partial":0,"wrong":0}
""";

    private const string ThreeQuestionJson = """
{"title":"一次函数练习","questions":[{"id":1,"type":"choice","stem":"下列函数中，是一次函数的是（　）","options":["A. y=1/x","B. y=2x-3","C. y=x²","D. y=√x"],"knowledge":"一次函数","difficulty":"基础","answer":"B","explanation":"形如 y=kx+b（k≠0）是一次函数。"},{"id":2,"type":"fill","stem":"已知一次函数 y=kx+5 的图象经过点 (2,11)，则 k=____。","options":[],"knowledge":"待定系数法","difficulty":"基础","answer":"3","explanation":"2k+5=11，k=3。"},{"id":3,"type":"choice","stem":"若 y=(m-1)x+2 是一次函数，则 m 的取值范围是（　）","options":["A. m≠1","B. m=1","C. m>1","D. m任意"],"knowledge":"一次函数定义","difficulty":"基础","answer":"A","explanation":"一次函数要求 k≠0，即 m-1≠0。"}],"score":0,"correct":0,"partial":0,"wrong":0}
""";

    private const string LessonAnswer = """
# 《一次函数的概念》教学设计

## 一、教学目标
1. 理解一次函数的概念，能从解析式判断一次函数。
2. 会用待定系数法求一次函数解析式。

## 二、教学重难点
重点：一次函数 y=kx+b（k≠0）的概念与解析式的求法。
难点：结合出租车计费情境建立函数模型。

## 三、教学过程
（一）情境导入：出租车计费问题。
（二）概念形成：归纳一次函数的一般形式。
（三）例题精讲：用待定系数法求解析式。
（四）课堂练习与小结。
""";

    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        var only = args.Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray();
        try
        {
            if (!Directory.Exists(Path.Combine(RepoRoot, "desktop")))
                throw new Exception("Repo root not found from " + AppContext.BaseDirectory);
            using var profile = new TestProfile();
            Motion.Install();
            Motion.AnimationOverride = true;
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            app.Resources = LoadResources();
            shell = new Window
            {
                Width = 8, Height = 8,
                Left = SystemParameters.WorkArea.Right - 8, Top = SystemParameters.WorkArea.Bottom - 8,
                Opacity = 0.02, WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false,
                WindowStartupLocation = WindowStartupLocation.Manual, ResizeMode = ResizeMode.NoResize,
            };
            shell.Show();
            Pump(80);

            if (args.Length >= 2 && args[0] == "--real")
            {
                // 真实本地服务 + 真实 WPF 联调（隔离临时数据目录 + 回环假模型）。
                // 默认只跑 5A/5B/5C；第三参数为 6 时只跑第 6 阶段（6A/6B/6C + 2C），两套证据互不覆盖。
                if (args.Length >= 3 && args[2] == "6")
                    Run("6A/6B/6C 真实本地服务+真实WPF联调（阶段依据与只依据绑定版本生成/在途任务锁定等待/成果修改建议审阅/草稿带回聊天，回环假模型）", () => RealServiceStage6Checks(args[1]), Array.Empty<string>());
                else if (args.Length >= 3 && args[2] == "7")
                    Run("7A/7B/7C 真实本地服务+真实WPF联调（真实班级档案适配逐段同步/收藏归档AI分类本地检索跨年复用/重启持久化/逐项导出实际Word与Markdown/主动更新/删除原课题/账号隔离）", () => RealServiceStage7Checks(args[1]), Array.Empty<string>());
                else if (args.Length >= 3 && args[2] == "8")
                    Run("8A/8B 真实本地服务+真实WPF联调（真实练习闭环/旧作业点评/在线教练会话与既有追问/证据面板预览确认拒绝/更正候选/重复确认与陈旧版本/复习队列历史风险建议记忆档案联动/教师隔离，回环假模型）", () => RealServiceStage8Checks(args[1]), Array.Empty<string>());
                else if (args.Length >= 3 && args[2] == "9")
                    Run("9A/9B 真实本地服务+真实WPF联调（真实练习提示记录/同难度可比变化/跳过验证与停止提醒/自评差异只提示/个人成长地图默认与本地筛选/局部拓展不入图/真实讨论入图并可回到原对话/手动纠错移除与重建不复活/学习档案直达同一地图/窄屏/教师隔离，回环假模型）", () => RealServiceStage9Checks(args[1]), Array.Empty<string>());
                else if (args.Length >= 3 && args[2] == "10b")
                    Run("10 全进程重开：新进程读取第 8 阶段学生更正后的持久化投影、真实 WPF 证据面板、重复确认不重写且零模型请求", () => RealServiceStage10RestartChecks(args[1]), Array.Empty<string>());
                else
                    Run("5A/5B/5C 真实本地服务+真实WPF联调（临时快照仅本次/持续确认/偏好建议四范围/进度AI确认取消晚到隔离）", () => RealServiceStage5Checks(args[1]), Array.Empty<string>());
                shell.Close();
                app.Shutdown();
                Console.WriteLine($"Round2Real: {passed} passed, {failures.Count} failed");
                return failures.Count > 0 ? 1 : 0;
            }

            Run("TrayIcon registers, updates tooltip, routes clicks and menu commands", TrayIconChecks, only);
            Run("CloseConfirmWindow lists running tasks and exposes all three choices", CloseDialogContentChecks, only);
            Run("Closing without running tasks exits immediately", IdleCloseChecks, only);
            Run("Cancel in the close prompt keeps the window and the task running", CloseCancelChecks, only);
            Run("Minimize to tray keeps generating, then restores with one in-app notice", TrayFlowChecks, only);
            Run("Stop tasks and exit cancels the running job and closes the window", StopAndExitChecks, only);
            Run("Leaving the practice page keeps generation running and shows a notice on completion", PracticeBackgroundPageSwitchChecks, only);
            Run("Re-entering the practice page resumes the in-flight job without a new request", PracticeResumeChecks, only);
            Run("A failed background generation shows an error notice and keeps the error on the record", PracticeFailureNoticeChecks, only);
            Run("Teacher design keeps running in the background and returns to the project", TeacherBackgroundChecks, only);
            Run("Notices queue one at a time and reset on account switch", NoticeQueueChecks, only);
            Run("今日学习预填保留未发送草稿，填写与丢弃均由用户决定", PrefillKeepsDraftChecks, only);
            Run("普通导航往返保留原稿与未发送问题，不新建会话不自动发送", NavigationKeepsDraftChecks, only);
            Run("学生练习返回学习教练：手动引用可查看、随问题发送并随发送清除", PracticeReferenceRoundTripChecks, only);
            Run("两套练习同题号时先选来源，不猜测", PracticeAmbiguousSourceChecks, only);
            Run("手动选段优先于自动引用，移除后不自动补回", ManualQuoteAndRemovalChecks, only);
            Run("无关问题不携带练习资料，只有直接相关问题才自动引用", UnrelatedQuestionChecks, only);
            Run("教师追问旧版教案引用旧版结果，可切换到其它版本", TeacherOldVersionReferenceChecks, only);
            Run("变式训练走新授权接口：预览→确认→授权→提交→取消，不静默回退模板", VariantAuthorizationChecks, only);
            Run("变式生成失败、本地模板与重试均如实提示，不静默降级", VariantCancelFailureAndLocalChecks, only);
            Run("变式等待诊断、取消等待、等待释放与使用已有版本均按用户选择执行", VariantDependencyChecks, only);
            Run("原版界面内回收站：查看、恢复、彻底删除二次确认、保留天数设置与返回", TrashViewChecks, only);
            Run("回收站到期清理、清理失败保留条目与教师账户可用", TrashExpiryAndIsolationChecks, only);
    Run("4A 欢迎区：近期（书签+最近会话）、引导逐条关闭、回答书签回到原消息", WelcomeHomeChecks, only);
    Run("4B 原位整理本：可折叠目录、阅读布局默认收起备注/掌握/标签、同条件全页计数与收起目录不丢位置", NotebookReadingChecks, only);
    Run("4A 练习书签：逐题标记、历史第125条精确回到原题、删源失效不露正文、换账号不串", PracticeBookmarkChecks, only);
            Run("专项：筛选不丢当前会话与草稿，隐藏状态下追问仍归原会话", FixFilterKeepsConversationChecks, only);
            Run("专项：全部永久书签可访问/取消、UTC 转本地、筛选下精确回到原轮次", FixBookmarksAllAndJumpChecks, only);
            Run("专项：混合清空仅移入库记录，保留本地与首次保存，部分失败和取消均如实反馈", FixClearAllSafetyChecks, only);
        Run("5A–5C 教学背景：模板/班级冲突预览、偏好确认与班级范围、进度建议确认后才进入生成", TeachingContextChecks, only);
        Run("5A/5B 收口：临时覆盖仅本次、持续调整先确认、模板/班级编辑删除不回写快照、自然语言长期/临时与撤销、进度取消", TeachingGapChecks, only);
            Run("5A/5B 编辑收口：真实教师修改多次一致自动建议偏好、范围四种可改并确认、撤销批次与忽略不生效", TeachingEditPrefChecks, only);
        Run("6A–6C 成果版本与采用、草稿自动保存/确认/回退、差异预览部分接受/全部接受/撤销与手改冲突", TeachingOutcomeChecks, only);
        Run("6A 阶段依据与生成：采用第2版、等待第3版、第4版不抢绑、独立阶段确认、只依据绑定版本生成、失败不落版本", TeachingOutcomeStageChecks, only);
        Run("2C 守卫：同名课题切换晚到不串、自动保存失败保留手改并提示、重入防重、取消等待后迟到不误绑", TeachingOutcomeStageIsolationChecks, only);
        Run("2C 守卫：换账号后旧在途任务晚到不写新账号、不刷新已关闭的旧界面", TeachingOutcomeAccountSwitchChecks, only);
        Run("6B 草稿引用：8 分钟草稿带回原聊天追问、切回原版 15 分钟、移除来源后不带引用", TeachingOutcomeReferenceChecks, only);
        Run("6C 修改审阅：四处增删改逐项与合并预览、先忽略后接受、全接受幂等、全忽略、取消、重叠拒绝、预览后手改拒绝、同文第二处、局部选段 AI 替换/插入、等待手改/切同名课题迟到丢弃、撤销重开", TeachingOutcomeEditChecks, only);
        Run("7A 多班级适配：只取目标班资料生成候选、独立草稿/确认/采用、通用新版定位三/四/五班、冲突排除批量、逐项覆盖、部分同步重开、幂等、撤销、预览后手改不覆盖", TeachingOutcomeAdaptChecks, only);
        Run("7B 收藏独立归档：仅收藏不存正文、收藏升级归档、AI显式分类建议不自动写、本地标签检索零模型、取消收藏分类清理、跨年预览取消/确认独立课题与副本编辑", TeachingOutcomeLibraryChecks, only);
        Run("7B 回收站联动：原工作台删项目先入站可恢复、切项目/落盘失败/恢复失败回滚、独立归档原样保留、原回收站恢复与二次确认彻底删除", TeachingRecycleBinIntegrationChecks, only);
        Run("7C 配套提醒与组合导出：轻提示零模型、逐项勾选、通用回落明确标识、预览后重新采用不自动改选、失败保护、主动更新候选/取消/失败/采用解决、独立来源不误报", TeachingOutcomeExportChecks, only);
        Run("R2教师工作台：#03 独立/学生不露教师入口正式可见、#14 重复打开/返回/重开、#15 失败草稿关闭保留重试持久、#23 窄屏紧凑布局与宽屏恢复", TeacherDeskRoundTwoChecks, only);

            shell.Close();
            app.Shutdown();
        }
        catch (Exception ex)
        {
            Console.WriteLine("HARNESS ERROR: " + ex);
            failures.Add("harness");
        }
        Console.WriteLine();
        Console.WriteLine($"Round2Checks: {passed} passed, {failures.Count} failed");
        if (failures.Count > 0)
        {
            Console.WriteLine("Failed: " + string.Join(" | ", failures));
            return 1;
        }
        return 0;
    }

    private static Window shell = null!;

    private static void Run(string name, Action action, string[] only)
    {
        if (only.Length > 0 && !only.Any(o => name.Contains(o, StringComparison.OrdinalIgnoreCase))) return;
        try
        {
            action();
            passed++;
            Console.WriteLine("PASS  " + name);
        }
        catch (Exception ex)
        {
            failures.Add(name);
            Console.WriteLine("FAIL  " + name + "\n      " + ex.Message + "\n" + ex.StackTrace);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception("Assert failed: " + message);
    }

    // ---------------------------------------------------------------- checks

    private static void TrayIconChecks()
    {
        using var tray = new TrayIcon();
        var shows = 0;
        var exits = 0;
        tray.ShowRequested += () => shows++;
        tray.ExitRequested += () => exits++;
        Assert(tray.EnsureVisible("FinEdu · 测试提示") && tray.Visible, "tray icon registers with the notification area");
        Assert(tray.RegisteredCount == 1, "first registration counted");
        Assert(tray.Tooltip == "FinEdu · 测试提示", "tooltip is stored");
        tray.UpdateTooltip("FinEdu · 正在后台生成 2 个任务");
        Assert(tray.Tooltip == "FinEdu · 正在后台生成 2 个任务", "tooltip updates");
        SendMessage(tray.Handle, TrayIcon.CallbackMessage, IntPtr.Zero, new IntPtr(0x0202));
        Pump(40);
        Assert(shows == 1, "left click asks the window to come back");
        SendMessage(tray.Handle, TrayIcon.CallbackMessage, IntPtr.Zero, new IntPtr(0x0203));
        Pump(40);
        Assert(shows == 2, "double click also restores");
        tray.HandleMenuCommand(TrayIcon.MenuShow);
        Assert(shows == 3, "menu 显示主窗口 restores");
        tray.HandleMenuCommand(TrayIcon.MenuExit);
        Assert(exits == 1, "menu 退出 FinEdu requests exit");
        tray.Balloon("FinEdu", "生成练习已完成；点击托盘图标查看。");
        Assert(tray.BalloonsRequested == 1 && tray.LastBalloonText == "生成练习已完成；点击托盘图标查看。", "balloon request recorded");
        tray.Hide();
        Assert(!tray.Visible, "hide removes the icon");
        Assert(tray.EnsureVisible("FinEdu · 再次显示") && tray.Visible, "icon can be added again");
        Assert(tray.RegisteredCount == 2, "re-registration counted");
        if (TrayIcon.TaskbarCreatedId != 0)
        {
            SendMessage(tray.Handle, (int)TrayIcon.TaskbarCreatedId, IntPtr.Zero, IntPtr.Zero);
            Pump(60);
            Assert(tray.Visible, "TaskbarCreated keeps the icon registered even if the shell still holds it");
            tray.Hide(); // the shell forgot the icon after a real explorer restart
            SendMessage(tray.Handle, (int)TrayIcon.TaskbarCreatedId, IntPtr.Zero, IntPtr.Zero);
            Pump(60);
            Assert(tray.Visible && tray.RegisteredCount == 3, "TaskbarCreated re-adds an icon the shell dropped");
        }
        tray.Dispose();
        Assert(!tray.Visible && !tray.EnsureVisible("FinEdu"), "disposed tray stays hidden");
    }

    private static void CloseDialogContentChecks()
    {
        var labels = new[] { "练习 · 一次函数（生成练习）", "教学设计", "练习卷", "作业点评", "第五个" };
        var dlg = new CloseConfirmWindow(labels);
        Assert(dlg.Headline.Text == "还有 5 个 AI 任务正在生成", "headline counts running tasks");
        Assert(dlg.TaskList.Text == "· 练习 · 一次函数（生成练习）\n· 教学设计\n· 练习卷\n· 作业点评\n· 以及另外 1 个任务", "task list caps at four lines");
        Assert(dlg.CancelButton.Content as string == "取消", "cancel choice shown");
        Assert(dlg.StopButton.Content as string == "停止任务并退出", "stop-and-exit choice shown");
        Assert(dlg.MinimizeButton.Content as string == "最小化到托盘继续生成", "minimize-to-tray choice shown");
        Assert(AutomationProperties.GetAutomationId(dlg.CancelButton) == "ClosePromptCancel" &&
               AutomationProperties.GetAutomationId(dlg.StopButton) == "ClosePromptStop" &&
               AutomationProperties.GetAutomationId(dlg.MinimizeButton) == "ClosePromptMinimize", "dialog buttons carry stable automation ids");
        Assert(dlg.MinimizeButton.IsDefault && dlg.CancelButton.IsCancel, "minimize is the default, cancel is the escape choice");
        var single = new CloseConfirmWindow(new[] { "仅一个任务" });
        Assert(single.Headline.Text == "还有 1 个 AI 任务正在生成" && single.TaskList.Text == "· 仅一个任务", "single running task text");
    }

    private static void IdleCloseChecks()
    {
        using var server = new FakePracticeServer();
        var (main, _) = CreateShell(server, teacher: false);
        try
        {
            Assert(main.RunningBackgroundTaskCount == 0, "fresh shell has no running tasks");
            main.Close();
            Pump(120);
            Assert(!main.IsVisible, "idle window closes without a prompt");
            Assert(main.Tray == null, "no tray icon is created for an idle window");
        }
        finally
        {
            DisposeShell(main);
        }
    }

    private static void CloseCancelChecks()
    {
        using var server = new FakePracticeServer();
        var (main, _) = CreateShell(server, teacher: false);
        try
        {
            var jobId = CreatePracticeAndStart(main, server, "关闭取消练习");
            var cap = CloseWithPrompt(main, "cancel");
            Assert(cap.Seen, "close prompt appeared while a task is running");
            Assert(cap.Headline == "还有 1 个 AI 任务正在生成", $"headline: {cap.Headline}");
            Assert(cap.TaskList.Contains("练习 · 关闭取消练习（生成练习）"), $"task label: {cap.TaskList}");
            Assert(cap.CancelText == "取消" && cap.StopText == "停止任务并退出" && cap.MinText == "最小化到托盘继续生成", "three choices captured");
            Assert(cap.CancelId == "ClosePromptCancel" && cap.StopId == "ClosePromptStop" && cap.MinId == "ClosePromptMinimize", "dialog automation ids captured");
            Assert(cap.MinDefault && cap.CancelIsCancel, "dialog default/cancel flags captured");
            Assert(!cap.WatchdogClosed, "cancel button itself dismissed the dialog");
            Assert(main.IsVisible, "window stays open after cancel");
            Assert(main.PracticeLoop.IsGenerating, "task keeps running after cancel");
            Assert(server.Cancels == 0, "cancel did not send a cancel request to the backend");
            Assert(main.Tray == null || !main.Tray.Visible, "cancel does not leave an icon in the tray");
            server.Complete(jobId);
            WaitUntil(() => main.NoticeVisible, 15000, "task finishes while the page is still open");
            Assert(main.ActiveNoticeTitle == "生成练习已完成", "completion notice appears in-app");
            Assert(main.PracticeLoop.IsGenerating == false, "task finished after cancel");
            Assert(server.Generations == 1, "no extra generation request after cancel");
        }
        finally
        {
            DisposeShell(main);
        }
    }

    private static void TrayFlowChecks()
    {
        using var server = new FakePracticeServer();
        var (main, service) = CreateShell(server, teacher: false);
        try
        {
            var jobId = CreatePracticeAndStart(main, server, "托盘继续练习");
            var cap = CloseWithPrompt(main, "min");
            Assert(cap.Seen, "close prompt appeared");
            Assert(cap.Headline == "还有 1 个 AI 任务正在生成", $"headline: {cap.Headline}");
            Assert(cap.MinText == "最小化到托盘继续生成", "minimize choice captured");
            Assert(!cap.WatchdogClosed, "minimize button itself dismissed the dialog");
            WaitUntil(() => !main.IsVisible, 5000, "window hides to the tray");
            Assert(main.Tray is { Visible: true }, "tray icon is visible after minimizing");
            Assert(main.Tray!.Tooltip == "FinEdu · 正在后台生成 1 个任务", $"tray tooltip while running: {main.Tray!.Tooltip}");
            Assert(main.PracticeLoop.IsGenerating, "task keeps running while hidden");
            Assert(main.RunningBackgroundTaskCount == 1, "one background task still running");
            Assert(main.PendingNoticeCount == 0 && !main.NoticeVisible, "nothing is announced before the task finishes");
            server.Complete(jobId);
            WaitUntil(() => main.PendingNoticeCount == 1, 15000, "completion is queued as a pending notice");
            Pump(120);
            Assert(!main.NoticeVisible, "no in-app notice while the window is hidden");
            Assert(main.Tray.Tooltip == "FinEdu · 没有正在生成的任务", $"tray tooltip after completion: {main.Tray.Tooltip}");
            Assert(main.Tray.BalloonsRequested == 1, "one quiet tray balloon is requested");
            Assert(main.Tray.LastBalloonText == "生成练习已完成；点击托盘图标查看。", $"balloon text: {main.Tray.LastBalloonText}");
            Assert(main.PracticeLoop.IsGenerating == false, "task finished while hidden");
            // Clicking the tray icon (same route as the menu's 显示主窗口) brings the window back with the notice.
            main.Tray.HandleMenuCommand(TrayIcon.MenuShow);
            WaitUntil(() => main.IsVisible && main.NoticeVisible, 5000, "window restored with the pending notice");
            Assert(main.ActiveNoticeTitle == "生成练习已完成", $"notice title: {main.ActiveNoticeTitle}");
            Assert(main.BackgroundNoticeTitle.Text == "生成练习已完成", "notice title text");
            Assert(main.BackgroundNoticeDetail.Text == "结果已保存，点「查看结果」回到原任务。", "notice detail text");
            Assert(main.BackgroundNoticeAction.Content as string == "查看结果", "notice action label");
            Assert(main.PendingNoticeCount == 0, "pending notice moved to the visible toast");
            Assert(main.PracticeLoop.IsVisible, "restored window stays on the practice page the user left");
            Assert(server.Generations == 1, "no extra generation request");
            // Take the user back to the exact record.
            ClickButton(main.BackgroundNoticeAction);
            Pump(200);
            WaitUntil(() => main.PracticeLoop.IsVisible, 6000, "notice action opens the practice page");
            Pump(350);
            Assert(!main.NoticeVisible, "notice dismissed after its action");
            Assert(main.PracticeLoop.RecordPanel.Visibility == Visibility.Visible, "practice record panel visible");
            Assert(main.PracticeLoop.RecordTitle.Text.Contains("托盘继续练习"), $"record title: {main.PracticeLoop.RecordTitle.Text}");
            Assert((string?)GetField(main.PracticeLoop, "selectedStage") == "generate", "record reopened on the generate stage");
            Assert(HasId(main.PracticeLoop, "PracticeToSubmit"), "generated questions are shown as ready to answer");
            var storePath = Path.Combine(service.AccountRoot, "practice-loops.json");
            var saved = DecodedStore(storePath);
            Assert(saved.Contains("托盘继续练习") && saved.Contains("下列函数中，是一次函数的是") && saved.Contains("2x-3"), "generated questions were saved to the record store");
            Assert(main.RunningBackgroundTaskCount == 0, "no task left running after completion");
        }
        finally
        {
            DisposeShell(main);
        }
    }

    private static void StopAndExitChecks()
    {
        using var server = new FakePracticeServer();
        var (main, _) = CreateShell(server, teacher: false);
        try
        {
            var jobId = CreatePracticeAndStart(main, server, "停止退出练习");
            var cap = CloseWithPrompt(main, "stop");
            Assert(cap.Seen, "close prompt appeared");
            Assert(cap.StopText == "停止任务并退出", "stop choice captured");
            WaitUntil(() => !main.IsVisible, 8000, "window closes after stopping tasks");
            Pump(150);
            Assert(main.Exiting, "window is in exiting state");
            Assert(server.Cancels >= 1, "a cancel request was sent for the running job");
            var job = server.FindJob(jobId);
            Assert(job != null && job.State == "cancelled", $"backend job cancelled: {job?.State}");
            Assert(main.Tray == null || !main.Tray.Visible, "no tray icon is left behind after exit");
            Assert(main.PracticeLoop.IsGenerating == false, "page no longer reports a running task");
        }
        finally
        {
            DisposeShell(main);
        }
    }

    private static void PracticeBackgroundPageSwitchChecks()
    {
        using var server = new FakePracticeServer();
        var (main, service) = CreateShell(server, teacher: false);
        try
        {
            var jobId = CreatePracticeAndStart(main, server, "后台练习");
            LeavePractice(main);
            Assert(main.PracticeLoop.IsGenerating, "leaving the page does not cancel the task");
            Assert(main.RunningBackgroundTaskCount == 1, "running task is counted in the background");
            Assert(main.RunningBackgroundTaskLabels.Count == 1 && main.RunningBackgroundTaskLabels[0] == "练习 · 后台练习（生成练习）",
                $"running label: {string.Join("|", main.RunningBackgroundTaskLabels)}");
            Assert(server.Generations == 1 && server.Cancels == 0, "no cancel sent when navigating away");
            server.Complete(jobId);
            WaitUntil(() => main.NoticeVisible, 15000, "completion notice shown while on another page");
            Assert(main.ActiveNoticeTitle == "生成练习已完成", $"notice title: {main.ActiveNoticeTitle}");
            Assert(main.BackgroundNoticeDetail.Text == "结果已保存，点「查看结果」回到原任务。", "notice detail");
            Assert(main.BackgroundNoticeAction.Content as string == "查看结果", "notice action");
            Assert(main.RunningBackgroundTaskCount == 0 && !main.PracticeLoop.IsGenerating, "task finished in the background");
            var storePath = Path.Combine(service.AccountRoot, "practice-loops.json");
            WaitUntil(() => File.Exists(storePath) && DecodedStore(storePath).Contains("2x-3"), 5000, "result saved while the page was closed");
            Assert(server.Generations == 1, "single generation request");
            // Action takes me to the page and the record that produced the notice.
            ClickButton(main.BackgroundNoticeAction);
            Pump(200);
            WaitUntil(() => main.PracticeLoop.IsVisible, 6000, "action opens the practice page");
            Pump(350);
            Assert(!main.TaskArea.IsVisible, "task timeline hidden after opening the practice record");
            Assert(!main.NoticeVisible, "notice dismissed");
            Assert(main.PracticeLoop.RecordTitle.Text.Contains("后台练习"), $"record title: {main.PracticeLoop.RecordTitle.Text}");
            Assert((string?)GetField(main.PracticeLoop, "selectedStage") == "generate", "reopened at generate stage");
            Assert(HasId(main.PracticeLoop, "PracticeToSubmit"), "questions ready to answer in the reopened record");
            Assert(server.Generations == 1, "opening the result does not regenerate");
        }
        finally
        {
            DisposeShell(main);
        }
    }

    private static void PracticeResumeChecks()
    {
        using var server = new FakePracticeServer();
        var (main, _) = CreateShell(server, teacher: false);
        try
        {
            var jobId = CreatePracticeAndStart(main, server, "回页续跑练习");
            LeavePractice(main);
            Assert(main.RunningBackgroundTaskCount == 1, "task runs in the background after leaving");
            EnterPractice(main);
            WaitUntil(() => main.PracticeLoop.IsVisible, 5000, "practice page visible again");
            Pump(200);
            Assert(main.PracticeLoop.IsGenerating, "re-entering the page resumes the in-flight job");
            Assert(main.RunningBackgroundTaskCount == 1, "resumed job still counts as running");
            Assert(server.Generations == 1, "resuming does not post a second generation request");
            Assert(HasId(main.PracticeLoop, "PracticeStop"), "in-flight resume shows the stop action");
            server.Complete(jobId);
            WaitUntil(() => main.NoticeVisible, 15000, "completion notice after resuming");
            Assert(main.ActiveNoticeTitle == "生成练习已完成", $"notice title: {main.ActiveNoticeTitle}");
            Assert(main.RunningBackgroundTaskCount == 0 && !main.PracticeLoop.IsGenerating, "resumed task completed");
            Assert(server.Generations == 1, "still a single generation request");
            Assert(HasId(main.PracticeLoop, "PracticeToSubmit"), "result applied to the resumed page");
        }
        finally
        {
            DisposeShell(main);
        }
    }

    private static void PracticeFailureNoticeChecks()
    {
        using var server = new FakePracticeServer();
        var (main, service) = CreateShell(server, teacher: false);
        try
        {
            var jobId = CreatePracticeAndStart(main, server, "失败提醒练习");
            LeavePractice(main);
            server.Fail(jobId, "模型回复格式异常，请重试。");
            WaitUntil(() => main.NoticeVisible, 15000, "failure notice shown");
            Assert(main.ActiveNoticeTitle == "生成练习未完成", $"notice title: {main.ActiveNoticeTitle}");
            Assert(main.BackgroundNoticeDetail.Text == "任务没有完成，点「查看」回到原任务看看原因。", "failure detail");
            Assert(main.BackgroundNoticeAction.Content as string == "查看", "failure action label");
            Assert(main.BackgroundNoticeIcon.Text == "\uE7BA", "failure icon");
            Assert(main.RunningBackgroundTaskCount == 0 && !main.PracticeLoop.IsGenerating, "failed task no longer running");
            var storePath = Path.Combine(service.AccountRoot, "practice-loops.json");
            WaitUntil(() => File.Exists(storePath) && DecodedStore(storePath).Contains("模型回复格式异常"), 5000, "failure saved on the record");
            ClickButton(main.BackgroundNoticeAction);
            Pump(200);
            WaitUntil(() => main.PracticeLoop.IsVisible, 6000, "failure action opens the practice record");
            Pump(350);
            Assert(!main.NoticeVisible, "failure notice dismissed");
            Assert(main.PracticeLoop.RecordTitle.Text.Contains("失败提醒练习"), $"record title: {main.PracticeLoop.RecordTitle.Text}");
            Assert(server.Generations == 1, "failure does not trigger an automatic retry or regeneration");
            Assert(HasId(main.PracticeLoop, "PracticeStartGenerate"), "record still offers to generate again");
        }
        finally
        {
            DisposeShell(main);
        }
    }

    private static void TeacherBackgroundChecks()
    {
        using var server = new FakePracticeServer();
        var (main, service) = CreateShell(server, teacher: true);
        try
        {
            main.LessonMode.IsChecked = true;
            Pump(120);
            WaitUntil(() => main.TeachingDesk.IsVisible, 6000, "teaching workbench visible");
            Pump(300);
            var desk = main.TeachingDesk;
            Assert(desk.SelectedStage == "design", "workbench opens on the design stage");
            ClickButton(desk.NewProjectButton);
            Pump(80);
            Assert(desk.CreatePanel.Visibility == Visibility.Visible, "create form opens");
            desk.NewTopicBox.Text = "一次函数的概念";
            desk.NewSubjectBox.Text = "数学";
            desk.NewGradeBox.Text = "高一";
            desk.NewDurationBox.Text = "45 分钟";
            desk.NewLearnerBox.Text = "已学一元一次方程，部分学生移项易错";
            InvokePrivate(desk, "CreateConfirmClick", desk, new RoutedEventArgs());
            Pump(200);
            Assert(desk.ProjectPanel.Visibility == Visibility.Visible && desk.SelectedStage == "design", "project created on the design stage");
            WaitUntil(() => AllVisual<Button>(desk).Any(b => AutomationProperties.GetAutomationId(b) == "TeachingStartDesign" && b.IsEnabled), 10000, "design start enabled once models load");
            ClickId(desk, "TeachingStartDesign");
            WaitUntil(() => server.JobPosts.Count == 1, 8000, "design job posted");
            WaitUntil(() => desk.IsGenerating, 5000, "design generating");
            var post = server.JobPosts[0];
            Assert(post.Mode == "lesson", $"teacher design mode: {post.Mode}");
            Assert(post.Prompt.Contains("一次函数的概念"), "prompt carries the lesson topic");
            // Leaving the page must keep the design job alive and visible in the background.
            main.TutorMode.IsChecked = true;
            WaitUntil(() => main.TaskArea.IsVisible && !desk.IsVisible, 6000, "back to the chat timeline");
            Assert(desk.IsGenerating, "design keeps generating after leaving the workbench");
            Assert(main.RunningBackgroundTaskCount == 1, "background count includes the design job");
            Assert(main.RunningBackgroundTaskLabels[0] == "教学 · 一次函数的概念（备课设计）", $"running label: {main.RunningBackgroundTaskLabels[0]}");
            Assert(server.JobPosts.Count == 1, "single design job posted");
            var chatJob = server.LatestJob("chat")!;
            server.Complete(chatJob.Id);
            WaitUntil(() => main.NoticeVisible, 15000, "teacher completion notice shown on the chat page");
            Assert(main.ActiveNoticeTitle == "备课设计已完成", $"notice title: {main.ActiveNoticeTitle}");
            Assert(main.BackgroundNoticeDetail.Text == "结果已保存，点「查看结果」回到原任务。", "teacher notice detail");
            Assert(main.BackgroundNoticeAction.Content as string == "查看结果", "teacher notice action");
            Assert(main.RunningBackgroundTaskCount == 0 && !desk.IsGenerating, "design job finished");
            var storePath = Path.Combine(service.AccountRoot, "teaching-projects.json");
            WaitUntil(() => File.Exists(storePath) && DecodedStore(storePath).Contains("一次函数的概念"), 5000, "teaching project saved");
            WaitUntil(() => DecodedStore(storePath).Contains("一次函数"), 5000, "design draft saved in the project store");
            ClickButton(main.BackgroundNoticeAction);
            Pump(200);
            WaitUntil(() => desk.IsVisible, 8000, "action returns to the teaching workbench");
            Pump(350);
            Assert(!main.NoticeVisible, "teacher notice dismissed");
            Assert(desk.SelectedStage == "design", "returned project opens on the design stage");
            Assert(desk.ProjectPanel.Visibility == Visibility.Visible, "returned project panel visible");
            var current = GetField(desk, "current");
            var draft = current == null ? "" : (string?)GetProp(current, "DesignDraft") ?? "";
            Assert(draft.Contains("一次函数"), $"reopened project shows the saved design draft: {draft.Length} chars");
            Assert(HasId(desk, "TeachingDesignApprove"), "reopened draft still offers confirmation");
            Assert(server.JobPosts.Count == 1, "returning to the project does not regenerate");
        }
        finally
        {
            DisposeShell(main);
        }
    }

    private static void NoticeQueueChecks()
    {
        using var server = new FakePracticeServer();
        var (main, _) = CreateShell(server, teacher: false);
        try
        {
            // Two completions raised back-to-back show one toast at a time.
            InvokePrivate(main, "OnBackgroundTaskCompleted", "practice", "生成练习已完成", false, "rec-1", "generate");
            InvokePrivate(main, "OnBackgroundTaskCompleted", "practice", "诊断结果已完成", false, "rec-2", "diagnose");
            Assert(main.NoticeVisible, "first toast visible");
            Assert(main.ActiveNoticeTitle == "生成练习已完成", $"first toast title: {main.ActiveNoticeTitle}");
            ClickButton(main.BackgroundNoticeClose);
            Pump(120);
            Assert(main.NoticeVisible && main.ActiveNoticeTitle == "诊断结果已完成", "second toast surfaces after the first is dismissed");
            ClickButton(main.BackgroundNoticeClose);
            Pump(120);
            Assert(!main.NoticeVisible && main.ActiveNoticeTitle == "", "queue drained after dismissing both");
            // Resetting (account switch / logout) drops everything, including notices completed while hidden.
            main.Hide();
            Pump(80);
            InvokePrivate(main, "OnBackgroundTaskCompleted", "practice", "生成练习已完成", false, "rec-3", "generate");
            Assert(main.PendingNoticeCount == 1, "hidden window queues the notice instead of showing it");
            main.ResetBackgroundNotices();
            Assert(main.PendingNoticeCount == 0, "reset clears pending notices");
            main.Show();
            Pump(150);
            Assert(!main.NoticeVisible && main.ActiveNoticeTitle == "", "a reset notice never surfaces after the window returns");
            Assert(main.RunningBackgroundTaskCount == 0, "no real tasks were started for this check");
        }
        finally
        {
            DisposeShell(main);
        }
    }

    // ---------------------------------------------------------------- app flow helpers

    private static (MainWindow Main, Backend Service) CreateShell(FakePracticeServer server, bool teacher)
    {
        var service = new Backend();
        SetProperty(service, "Username", teacher ? "teacher" : "student");
        SetField(service, "origin", new Uri(server.Origin));
        var status = new Status(true, false, true);
        var main = new MainWindow(service, status);
        var loadedMethod = typeof(MainWindow).GetMethod("OnLoaded", AnyInstance | BindingFlags.DeclaredOnly)!;
        main.Loaded -= (RoutedEventHandler)loadedMethod.CreateDelegate(typeof(RoutedEventHandler), main);
        main.WindowStartupLocation = WindowStartupLocation.Manual;
        main.Width = 1480;
        main.Height = 920;
        main.MinWidth = 950;
        main.MinHeight = 660;
        main.Left = SystemParameters.VirtualScreenLeft - main.Width - 80;
        main.Top = SystemParameters.VirtualScreenTop - 40;
        main.ShowActivated = main.ShowInTaskbar = false;
        main.Opacity = 0.02;
        main.Show();
        Pump(220);
        SetField(main, "activeAccount", teacher ? "teacher" : "student");
        main.AccountName.Text = teacher ? "teacher" : "student";
        main.KeyState.Text = "本地服务已就绪";
        InvokePrivate(main, "ApplyAccountModes");
        Pump(150);
        // The real shell loads the model list from ShowStatusAsync() once its window has loaded;
        // the harness detaches OnLoaded, so load the models explicitly to exercise the live composer.
        if (GetField(main, "selectedModel") == null)
        {
            InvokePrivate(main, "ShowStatusAsync");
            WaitUntil(() => GetField(main, "selectedModel") != null, 10000, "the model list loads for the composer");
            Pump(100);
        }
        return (main, service);
    }

    private static void DisposeShell(MainWindow main)
    {
        try
        {
            try { SetField(main, "exiting", true); } catch { }
            try { main.PracticeLoop.ForceClose(); } catch { }
            try { main.TeachingDesk.ForceClose(); } catch { }
            try { main.ExerciseGenerator.ForceClose(); } catch { }
            try { main.ReviewGenerator.ForceClose(); } catch { }
            try { main.ResetBackgroundNotices(); } catch { }
            try { main.Tray?.Dispose(); } catch { }
            if (main.IsVisible) main.Close();
            Pump(120);
        }
        catch { }
    }

    private static void EnterPractice(MainWindow main)
    {
        if (!main.PracticeLoop.IsVisible)
        {
            main.QuizMode.IsChecked = true;
            Pump(80);
        }
        WaitUntil(() => main.PracticeLoop.IsVisible, 6000, "practice page visible");
        Pump(250);
    }

    private static void LeavePractice(MainWindow main)
    {
        main.CoachMode.IsChecked = true;
        Pump(80);
        WaitUntil(() => main.TaskArea.IsVisible && !main.PracticeLoop.IsVisible, 6000, "practice page closed, chat timeline visible");
        Pump(120);
    }

    private static string CreatePracticeAndStart(MainWindow main, FakePracticeServer server, string title)
    {
        EnterPractice(main);
        var view = main.PracticeLoop;
        WaitUntil(() => view.WelcomePanel.Visibility == Visibility.Visible || view.RecordPanel.Visibility == Visibility.Visible, 8000, "practice page loaded");
        if (view.WelcomePanel.Visibility == Visibility.Visible && view.WelcomeNewButton.IsEnabled)
        {
            ClickButton(view.WelcomeNewButton);
            Pump(100);
        }
        if (view.CreatePanel.Visibility != Visibility.Visible)
        {
            ClickButton(view.NewRecordButton);
            Pump(100);
        }
        view.NewTitleBox.Text = title;
        view.NewSubjectBox.Text = "数学";
        view.NewGradeBox.Text = "八年级";
        ClickButton(view.CreateConfirmButton);
        Pump(150);
        WaitUntil(() => view.RecordPanel.Visibility == Visibility.Visible && HasId(view, "PracticeStartGenerate"), 6000, "practice record created");
        WaitUntil(() => AllVisual<Button>(view).Any(b => AutomationProperties.GetAutomationId(b) == "PracticeStartGenerate" && b.IsEnabled), 10000, "generate button enabled after models load");
        var before = server.Generations;
        ClickId(view, "PracticeStartGenerate");
        WaitUntil(() => server.Generations == before + 1, 8000, "generate request posted");
        WaitUntil(() => view.IsGenerating, 5000, "practice view reports generating");
        return server.LatestJob("generate")!.Id;
    }

    private sealed class PromptCapture
    {
        public bool Seen;
        public bool WatchdogClosed;
        public string Headline = "";
        public string TaskList = "";
        public string CancelText = "";
        public string StopText = "";
        public string MinText = "";
        public string CancelId = "";
        public string StopId = "";
        public string MinId = "";
        public bool MinDefault;
        public bool CancelIsCancel;
    }

    /// <summary>
    /// Calls main.Close() while the workbench has a running task and drives the real modal close
    /// prompt from a dispatcher timer: captures its content, clicks the requested choice once and
    /// closes it as a safety net if the click did not resolve the dialog.
    /// </summary>
    private static PromptCapture CloseWithPrompt(MainWindow main, string choice)
    {
        var cap = new PromptCapture();
        var clickedAt = 0L;
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(50) };
        timer.Tick += (_, _) =>
        {
            var dlg = Application.Current.Windows.OfType<CloseConfirmWindow>().FirstOrDefault(w => w.IsLoaded && w.IsVisible);
            if (dlg == null) return;
            if (cap.Seen)
            {
                if (dialogWatchdog(dlg)) { }
                return;
            }
            cap.Seen = true;
            clickedAt = Environment.TickCount64;
            cap.Headline = dlg.Headline.Text;
            cap.TaskList = dlg.TaskList.Text;
            cap.CancelText = dlg.CancelButton.Content as string ?? "";
            cap.StopText = dlg.StopButton.Content as string ?? "";
            cap.MinText = dlg.MinimizeButton.Content as string ?? "";
            cap.CancelId = AutomationProperties.GetAutomationId(dlg.CancelButton);
            cap.StopId = AutomationProperties.GetAutomationId(dlg.StopButton);
            cap.MinId = AutomationProperties.GetAutomationId(dlg.MinimizeButton);
            cap.MinDefault = dlg.MinimizeButton.IsDefault;
            cap.CancelIsCancel = dlg.CancelButton.IsCancel;
            var button = choice switch
            {
                "cancel" => dlg.CancelButton,
                "stop" => dlg.StopButton,
                _ => dlg.MinimizeButton,
            };
            ClickButton(button);

            bool dialogWatchdog(CloseConfirmWindow open)
            {
                if (Environment.TickCount64 - clickedAt > 2500 && open.IsVisible)
                {
                    cap.WatchdogClosed = true;
                    try { open.Close(); } catch { }
                }
                return false;
            }
        };
        timer.Start();
        try
        {
            main.Close();
        }
        finally
        {
            timer.Stop();
        }
        if (choice == "stop")
        {
            WaitUntil(() => !main.IsVisible, 9000, "window closes after stopping the running job");
        }
        Pump(120);
        if (cap.Seen && cap.WatchdogClosed) throw new Exception("close prompt needed the watchdog; button click did not resolve the dialog (" + choice + ")");
        return cap;
    }

    // ---------------------------------------------------------------- test utilities

    private static void ClickButton(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static void ClickId(DependencyObject root, string automationId)
    {
        var button = AllVisual<Button>(root).FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == automationId)
            ?? throw new Exception("Button AutomationId not found: " + automationId);
        Assert(button.IsEnabled, "button is disabled: " + automationId);
        ClickButton(button);
    }

    private static bool HasId(DependencyObject root, string automationId) =>
        AllVisual<FrameworkElement>(root).Any(e => AutomationProperties.GetAutomationId(e) == automationId);

    private static List<T> AllVisual<T>(DependencyObject root) where T : DependencyObject
    {
        var list = new List<T>();
        var seen = new HashSet<DependencyObject>();
        void Walk(DependencyObject node)
        {
            if (!seen.Add(node)) return;
            if (node is T match) list.Add(match);
            var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(node);
            for (var i = 0; i < count; i++) Walk(System.Windows.Media.VisualTreeHelper.GetChild(node, i));
        }
        Walk(root);
        return list;
    }

    private static void WaitUntil(Func<bool> condition, int timeoutMs, string description)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return;
            Pump(40);
        }
        if (!condition()) throw new Exception("Timed out waiting for: " + description);
    }

    private static void Pump(int milliseconds)
    {
        var end = Environment.TickCount64 + milliseconds;
        do
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            if (Environment.TickCount64 >= end) break;
            Thread.Sleep(15);
        } while (Environment.TickCount64 < end);
    }

    private static void SetField(object target, string name, object? value)
    {
        var field = target.GetType().GetField(name, AnyInstance)
            ?? throw new Exception("Field not found: " + name);
        field.SetValue(target, value);
    }

    private static void SetProperty(object target, string name, object? value)
    {
        var property = target.GetType().GetProperty(name, AnyInstance)
            ?? throw new Exception("Property not found: " + name);
        property.SetValue(target, value);
    }

    private static object? GetField(object target, string name) =>
        target.GetType().GetField(name, AnyInstance)?.GetValue(target);

    private static object? GetProp(object target, string name) =>
        target.GetType().GetProperty(name, AnyInstance)?.GetValue(target);

    private static object? InvokePrivate(object target, string name, params object?[] args) =>
        target.GetType().GetMethod(name, AnyInstance)?.Invoke(target, args);

    /// <summary>All string values of a JSON store file, decoded (System.Text.Json escapes CJK text by default).</summary>
    private static string DecodedStore(string path)
    {
        var builder = new StringBuilder();
        void Walk(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    builder.AppendLine(element.GetString());
                    break;
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject())
                    {
                        builder.AppendLine(property.Name);
                        Walk(property.Value);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray()) Walk(item);
                    break;
                case JsonValueKind.Number:
                case JsonValueKind.True:
                case JsonValueKind.False:
                    builder.AppendLine(element.GetRawText());
                    break;
            }
        }
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        Walk(document.RootElement);
        return builder.ToString();
    }

    private static ResourceDictionary LoadResources()
    {
        var xaml = File.ReadAllText(Path.Combine(RepoRoot, "desktop", "App.xaml"));
        const string open = "<Application.Resources>";
        const string close = "</Application.Resources>";
        var start = xaml.IndexOf(open, StringComparison.Ordinal);
        var end = xaml.LastIndexOf(close, StringComparison.Ordinal);
        if (start < 0 || end <= start) throw new Exception("App.xaml resources not found");
        var inner = xaml[(start + open.Length)..end].Replace("local:Motion.SmoothSurface=\"True\"", "");
        var dictionary = "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" " +
                         "xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" " +
                         "xmlns:local=\"clr-namespace:FinEduApp;assembly=FinEduApp\">" + inner + "</ResourceDictionary>";
        return (ResourceDictionary)XamlReader.Parse(dictionary);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    // ---------------------------------------------------------------- fake loopback backend

    private sealed class FakeJob
    {
        public string Id = "";
        public string Kind = ""; // generate | diagnose | coach | chat
        public string Mode = "";
        public string State = "running";
        public string Error = "";
        public string Answer = "";
        public string StudioSessionId = "";
        public string StudioTurnId = "";
    }

    private sealed class FakeStudioSession
    {
        public string Id = "";
        public string Title = "";
        public string Kind = "student";
        public string Subject = "";
        public string Stage = "";
        public string Topic = "";
        public string CreatedAt = "";
        public string UpdatedAt = "";
    }

    private sealed class FakeStudioTurn
    {
        public string Id = "";
        public string SessionId = "";
        public int Ordinal;
        public string Action = "";
        public string ActionLabel = "";
        public string State = "queued";
        public string Error = "";
        public string Prompt = "";
        public string Quote = "";
        public string Answer = "";
        public bool IsFollowUp;
        public string? TargetTurnId;
        public string RawBody = "";
        public string UserCreatedAt = "";
        public string CompletedAt = "";
    }

    /// <summary>
    /// Minimal loopback stub for the desktop backend: one models list, practice jobs that only
    /// finish when the test says so, and chat jobs for the teaching workbench.
    /// </summary>
    private sealed partial class FakePracticeServer : IDisposable
    {
        private readonly TcpListener listener;
        private readonly CancellationTokenSource cts = new();
        private readonly object gate = new();
        private readonly List<FakeJob> jobs = new();
        private int seq;
        private int studioSeq;

        private const string CoachAnswer = "先看第 3 题：把题目里的条件逐条列出来，再对照一次函数的定义判断。";
        private const string TutorAnswer = "备课讨论结论：导入环节建议用生活情境切入，并让学生先感受两个变量的对应关系。";

        public string Origin { get; }
        public List<(string Path, string Body)> PracticePosts { get; } = new();
        public List<(string Mode, string Prompt)> JobPosts { get; } = new();
        public List<string> JobBodies { get; } = new();
        public List<string> TurnBodies { get; } = new();
        public List<FakeStudioSession> StudioSessions { get; } = new();
        public List<FakeStudioTurn> StudioTurns { get; } = new();
        public List<string> Log { get; } = new();
        public int Generations => CountLog("/practice/generate");
        public int Cancels => CountLog("DELETE /jobs/");
        public int SessionPosts => CountLog(l => l == "POST /studio/sessions" || l.StartsWith("POST /studio/sessions?", StringComparison.Ordinal));
        public int TurnPosts => CountLog(l => l.StartsWith("POST /studio/sessions/", StringComparison.Ordinal) && l.Contains("/turns", StringComparison.Ordinal));
        public int JobPostCount => JobBodies.Count;
        /// <summary>Result payload returned for a completed generate job; tests may swap in a 3-question set.</summary>
        public string GenerateResultJson = PracticeResultJson;

        /// <summary>Two completed design turns in one conversation: an older and a newer lesson version.</summary>
        public void SeedTeacherLessonHistory()
        {
            lock (gate)
            {
                var session = new FakeStudioSession
                {
                    Id = "ss-teacher-1", Title = "一次函数备课", Kind = "teacher", Subject = "数学", Stage = "lesson",
                    Topic = "一次函数", CreatedAt = "2026-12-27T01:00:00+08:00", UpdatedAt = "2026-12-27T01:30:00+08:00",
                };
                StudioSessions.Add(session);
                StudioTurns.Add(new FakeStudioTurn
                {
                    Id = "turn-old", SessionId = session.Id, Ordinal = 1, Action = "design", ActionLabel = "备课设计",
                    State = "completed", Prompt = "为《一次函数》设计一份教案",
                    Answer = "旧版教案正文：用出租车计费情境导入，引导学生归纳一次函数的概念 y=kx+b。",
                    UserCreatedAt = "2026-12-27T01:00:00+08:00", CompletedAt = "2026-12-27T01:01:00+08:00",
                });
                StudioTurns.Add(new FakeStudioTurn
                {
                    Id = "turn-new", SessionId = session.Id, Ordinal = 2, Action = "design", ActionLabel = "备课设计",
                    State = "completed", Prompt = "再设计一版，导入换成抽签游戏",
                    Answer = "新版教案正文：用抽签游戏导入，先让学生感受两个变量的对应关系。",
                    UserCreatedAt = "2026-12-27T01:20:00+08:00", CompletedAt = "2026-12-27T01:21:00+08:00",
                });
            }
        }

        public List<FakeStudioTurn> Turns(string sessionId)
        {
            lock (gate) return StudioTurns.Where(t => t.SessionId == sessionId).OrderBy(t => t.Ordinal).ToList();
        }

        public static string Field(string json, string name)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                return doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            }
            catch { return ""; }
        }

        private static string SessionJson(FakeStudioSession s, List<FakeStudioTurn> turns)
        {
            var last = turns.LastOrDefault();
            return JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["id"] = s.Id, ["title"] = s.Title, ["subject"] = s.Subject, ["stage"] = s.Stage, ["topic"] = s.Topic,
                ["kind"] = s.Kind, ["createdAt"] = s.CreatedAt, ["updatedAt"] = s.UpdatedAt,
                ["turnCount"] = turns.Count, ["messageCount"] = turns.Count * 2,
                ["lastAction"] = last?.Action, ["lastActionLabel"] = last?.ActionLabel ?? "",
            });
        }

        private static Dictionary<string, object?> TurnDto(FakeStudioTurn t)
        {
            var dto = new Dictionary<string, object?>
            {
                ["id"] = t.Id, ["sessionId"] = t.SessionId, ["ordinal"] = t.Ordinal, ["action"] = t.Action,
                ["actionLabel"] = t.ActionLabel, ["state"] = t.State, ["isFollowUp"] = t.IsFollowUp,
                ["targetTurnId"] = t.TargetTurnId, ["quote"] = t.Quote, ["createdAt"] = t.UserCreatedAt,
                ["completedAt"] = t.State == "completed" ? t.CompletedAt : null,
                ["error"] = t.Error.Length > 0 ? t.Error : null,
                ["userMessage"] = new Dictionary<string, object?>
                {
                    ["id"] = "m-" + t.Id + "-u", ["turnId"] = t.Id, ["sessionId"] = t.SessionId, ["ordinal"] = t.Ordinal * 2 - 1,
                    ["role"] = "user", ["action"] = t.Action, ["actionLabel"] = t.ActionLabel, ["content"] = t.Prompt,
                    ["quote"] = t.Quote.Length > 0 ? t.Quote : null, ["createdAt"] = t.UserCreatedAt,
                },
                ["assistantMessage"] = new Dictionary<string, object?>
                {
                    ["id"] = "m-" + t.Id + "-a", ["turnId"] = t.Id, ["sessionId"] = t.SessionId, ["ordinal"] = t.Ordinal * 2,
                    ["role"] = "assistant", ["action"] = t.Action, ["actionLabel"] = t.ActionLabel,
                    ["content"] = t.State == "completed" ? t.Answer : "", ["createdAt"] = t.CompletedAt,
                },
            };
            return dto;
        }

        public FakePracticeServer()
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Origin = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/";
            _ = Task.Run(LoopAsync);
        }

        private int CountLog(string needle)
        {
            lock (gate) return Log.Count(l => l.Contains(needle, StringComparison.Ordinal));
        }

        private int CountLog(Func<string, bool> predicate)
        {
            lock (gate) return Log.Count(predicate);
        }

        public FakeJob? FindJob(string id)
        {
            lock (gate) return jobs.FirstOrDefault(j => j.Id == id);
        }

        public FakeJob? LatestJob(string kind)
        {
            lock (gate) return jobs.LastOrDefault(j => j.Kind == kind);
        }

        public void Complete(string id)
        {
            lock (gate)
            {
                var job = jobs.FirstOrDefault(j => j.Id == id) ?? throw new Exception("Unknown job: " + id);
                job.State = "completed";
                var turn = job.StudioTurnId.Length > 0 ? StudioTurns.FirstOrDefault(t => t.Id == job.StudioTurnId) : null;
                if (turn != null)
                {
                    turn.State = "completed";
                    turn.Answer = job.Answer;
                    turn.CompletedAt = DateTime.UtcNow.ToString("O");
                }
            }
        }

        public void Fail(string id, string error)
        {
            lock (gate)
            {
                var job = jobs.FirstOrDefault(j => j.Id == id) ?? throw new Exception("Unknown job: " + id);
                job.State = "failed";
                job.Error = error;
                var turn = job.StudioTurnId.Length > 0 ? StudioTurns.FirstOrDefault(t => t.Id == job.StudioTurnId) : null;
                if (turn != null)
                {
                    turn.State = "failed";
                    turn.Error = error;
                    turn.CompletedAt = DateTime.UtcNow.ToString("O");
                }
            }
        }

        private async Task LoopAsync()
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(cts.Token); }
                catch { break; }
                _ = Task.Run(() => HandleAsync(client));
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    var buffer = new byte[8192];
                    var headerBytes = new List<byte>();
                    while (headerBytes.Count < 4 || !Encoding.ASCII.GetString(headerBytes.ToArray()).Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        var read = await stream.ReadAsync(buffer.AsMemory(0, 1024));
                        if (read == 0) return;
                        headerBytes.AddRange(buffer.Take(read));
                    }
                    var headerText = Encoding.UTF8.GetString(headerBytes.ToArray());
                    var headerEnd = headerText.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    var lines = headerText[..headerEnd].Split("\r\n");
                    var parts = lines[0].Split(' ');
                    var method = parts[0];
                    var path = parts[1];
                    var contentLength = 0;
                    foreach (var line in lines)
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                            contentLength = int.Parse(line[15..].Trim());
                    var bodyBytes = headerBytes.Skip(headerEnd + 4).Take(contentLength).ToList();
                    while (bodyBytes.Count < contentLength)
                    {
                        var read = await stream.ReadAsync(buffer.AsMemory(0, 8192));
                        if (read == 0) break;
                        bodyBytes.AddRange(buffer.Take(read));
                    }
                    var body = Encoding.UTF8.GetString(bodyBytes.ToArray());
                    var (status, json) = Route(method, path, body);
                    var payload = Encoding.UTF8.GetBytes(json);
                    var header = $"HTTP/1.1 {status} OK\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
                    var headBytes = Encoding.ASCII.GetBytes(header);
                    await stream.WriteAsync(headBytes);
                    await stream.WriteAsync(payload);
                    await stream.FlushAsync();
                }
                catch { }
            }
        }

        private (int Status, string Json) Route(string method, string path, string body)
        {
            lock (gate)
            {
                Log.Add($"{method} {path}");
                if (path.StartsWith("/round2/", StringComparison.Ordinal) || path == "/coach/variants/generate")
                {
                    try
                    {
                        if (TryRouteRound2(method, path, body, out var r2Status, out var r2Json)) return (r2Status, r2Json);
                    }
                    catch (Exception ex)
                    {
                        return (500, JsonSerializer.Serialize(new Dictionary<string, object?> { ["detail"] = "fake round2 error: " + ex }));
                    }
                }
                if (path.StartsWith("/studio/notebook/", StringComparison.Ordinal))
                {
                    try
                    {
                        if (TryRouteStudioNotebook(method, path, body, out var nbStatus, out var nbJson)) return (nbStatus, nbJson);
                    }
                    catch (Exception ex)
                    {
                        return (500, JsonSerializer.Serialize(new Dictionary<string, object?> { ["detail"] = "fake notebook error: " + ex }));
                    }
                }
                if (method == "DELETE" && path.StartsWith("/studio/sessions/", StringComparison.Ordinal))
                {
                    var sid = Uri.UnescapeDataString(path["/studio/sessions/".Length..].Split('?')[0]);
                    if (!StudioSessions.Any(s => s.Id == sid)) return (404, "{\"detail\":\"会话不存在\"}");
                    if (FailStudioDeleteId == sid) return (503, "{\"detail\":\"模拟删除暂时失败\"}");
                    StudioSessions.RemoveAll(s => s.Id == sid);
                    StudioTurns.RemoveAll(t => t.SessionId == sid);
                    StudioTrashIds.Add(sid);
                    return (200, "{\"deleted\":true}");
                }
                if (method == "GET" && path.StartsWith("/models", StringComparison.Ordinal))
                {
                    return (200, JsonSerializer.Serialize(new
                    {
                        models = new[]
                        {
                            new
                            {
                                id = "deepseek-chat", name = "DeepSeek-V3.2", levels = new[] { "none", "high" }, defaultLevel = "none",
                                limit = 1, contextWindow = 128000, capabilities = new { images = true, files = true },
                            },
                        },
                    }));
                }
                if (method == "POST" && (path == "/practice/generate" || path == "/practice/diagnose" || path == "/practice/coach"))
                {
                    var kind = path["/practice/".Length..];
                    var job = NewJob(kind, kind, "");
                    PracticePosts.Add((path, body));
                    return (200, JobJson(job));
                }
                if (method == "POST" && path == "/jobs")
                {
                    var mode = "";
                    var prompt = "";
                    var studioSessionId = "";
                    var studioTurnId = "";
                    try
                    {
                        using var doc = JsonDocument.Parse(body);
                        mode = doc.RootElement.TryGetProperty("mode", out var m) ? m.GetString() ?? "" : "";
                        prompt = doc.RootElement.TryGetProperty("prompt", out var p) ? p.GetString() ?? "" : "";
                        if (doc.RootElement.TryGetProperty("studio", out var studio) && studio.ValueKind == JsonValueKind.Object)
                        {
                            studioSessionId = studio.TryGetProperty("sessionId", out var ss) ? ss.GetString() ?? "" : "";
                            studioTurnId = studio.TryGetProperty("turnId", out var st) ? st.GetString() ?? "" : "";
                        }
                    }
                    catch { }
                    var job = NewJob("chat", mode, prompt);
                    // 6A/2C 假模型：教案新版生成任务；OutcomeLessonJobHold 为真时保持 running，模拟在途任务。
                    if (mode == "lesson" && prompt.Contains("【教案新版生成】"))
                    {
                        job.Answer = "模拟新版教案（AI 依据当前草稿与教师要求生成）\n一、教学目标：理解一次函数图像\n二、分层练习与变式";
                        job.State = OutcomeLessonJobHold ? "running" : "completed";
                    }
                    // 7A：只使用提示中提供的通用版与目标班资料生成适配候选；可保持在途或失败。
                    if (mode == "lesson" && prompt.Contains("【班级适配稿生成｜"))
                    {
                        job.Answer = "模拟班级适配稿（仅依据目标班级资料调整例题）\n共同例题：按本班学情调整讲解\n课堂小结：保留共用结构";
                        job.Error = OutcomeAdaptAiFail ? "模拟模型失败：本次不生成适配稿" : "";
                        job.State = OutcomeAdaptAiFail ? "failed" : OutcomeAdaptJobHold ? "running" : "completed";
                    }
                    // 7B：教师主动发起的分类建议返回虚构 JSON；尚未写回标签，须教师核对保存。
                    if (mode == "lesson" && prompt.Contains("【教学资源分类】"))
                    {
                        job.Answer = "{\"tags\":[\"一次函数\",\"待定系数法\",\"虚构教具\"]}";
                        job.Error = OutcomeClassifyFail ? "模拟分类失败" : "";
                        job.State = OutcomeClassifyFail ? "failed" : "completed";
                    }
                    // 7C：主动更新只返回新的候选练习正文；可保持在途或失败以验证已采用成果不受影响。
                    if (mode == "lesson" && prompt.Contains("【配套练习主动更新】"))
                    {
                        job.Answer = "模拟配套更新练习候选（依据当前采用教案新版）\n1. 依据新版教案描点并说明 k 的影响。\n2. 用待定系数法求解析式。";
                        job.Error = OutcomeCompanionFail ? "模拟模型失败：本次不生成更新候选" : "";
                        job.State = OutcomeCompanionFail ? "failed" : OutcomeCompanionHold ? "running" : "completed";
                    }
                    // 5C 假模型：进度提取任务（提示词含结构化状态格式）立即完成并返回虚构 JSON。
                    if (mode == "lesson" && prompt.Contains("done|partial|pending"))
                    {
                        job.Answer = ProgressExtractFixture;
                        job.State = "completed";
                    }
                    // 6C 假模型：成果修改建议任务返回虚构 JSON（含一条锚点错误的建议，用于验证客户端不猜测）。
                    if (mode == "lesson" && prompt.Contains("【成果修改建议】"))
                    {
                        job.Answer = OutcomeAiGarbage ? "我建议把课堂小结改得更具体一些（这里故意不是 JSON）。"
                            : OutcomeAiOccurrence ? OutcomeOccurrenceFixture : OutcomeEditFixture;
                        job.State = OutcomeAiHold ? "running" : "completed";
                    }
                    // 6A 假模型：只依据提示词里注入的绑定教案版本生成阶段成果；可切换为失败以验证不落版本。
                    if ((mode == "quiz" || mode == "review") && prompt.Contains("【阶段成果生成｜"))
                    {
                        job.Answer = prompt.Contains("【阶段成果生成｜复测｜")
                            ? "模拟复测讲评（AI 依据绑定教案版本生成）\n一、逐题批改\n二、订正建议"
                            : "模拟练习卷（AI 依据绑定教案版本生成）\n1. 基础题：巩固一次函数图像\n2. 提升题：求解析式与变式";
                        job.Error = OutcomeStageAiFail ? "模拟模型失败：本次不生成阶段成果" : "";
                        job.State = OutcomeStageAiFail ? "failed" : "completed";
                    }
                    // 6C 选区假模型：按【局部选段修改】提示词中的目标下标与所选整段原文，返回恰好一条局部建议。
                    if (mode == "lesson" && prompt.Contains("【局部选段修改｜"))
                    {
                        var lines = prompt.Replace("\r\n", "\n").Split('\n');
                        var idxLine = lines.FirstOrDefault(l => l.StartsWith("目标段落下标：", StringComparison.Ordinal)) ?? "";
                        int.TryParse(idxLine["目标段落下标：".Length..].Trim(), out var selIndex);
                        var targetLine = lines.FirstOrDefault(l => l.StartsWith("选中原文（整段）：", StringComparison.Ordinal)) ?? "";
                        var target = targetLine["选中原文（整段）：".Length..];
                        var insert = prompt.Contains("【局部选段修改｜insert】");
                        var answer = insert
                            ? new { edits = new[] { new Dictionary<string, object?> { ["op"] = "insert", ["index"] = selIndex, ["find"] = "", ["text"] = "AI局部插入：用待定系数法解一道变式题" } } }
                            : new { edits = new[] { new Dictionary<string, object?> { ["op"] = "replace", ["index"] = selIndex, ["find"] = target, ["text"] = target + "（AI局部改写）" } } };
                        job.Answer = JsonSerializer.Serialize(answer);
                        job.State = OutcomeAiHold ? "running" : "completed";
                    }
                    JobBodies.Add(body);
                    if (studioTurnId.Length > 0)
                    {
                        job.StudioSessionId = studioSessionId;
                        job.StudioTurnId = studioTurnId;
                        job.Answer = mode switch { "coach" => CoachAnswer, "tutor" => TutorAnswer, _ => LessonAnswer };
                    }
                    JobPosts.Add((mode, prompt));
                    return (200, JobJson(job));
                }
                if (method == "GET" && (path.StartsWith("/studio/sessions?", StringComparison.Ordinal) || path == "/studio/sessions"))
                {
                    var items = StudioSessions.OrderByDescending(s => s.UpdatedAt, StringComparer.Ordinal)
                        .Select(s => JsonSerializer.Deserialize<JsonElement>(SessionJson(s, StudioTurns.Where(t => t.SessionId == s.Id).OrderBy(t => t.Ordinal).ToList())))
                        .ToList();
                    return (200, JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["role"] = "student", ["items"] = items, ["page"] = 1, ["pageSize"] = 50, ["total"] = items.Count, ["hasMore"] = false,
                    }));
                }
                if (method == "POST" && path == "/studio/sessions")
                {
                    var title = Field(body, "title");
                    var session = new FakeStudioSession
                    {
                        Id = $"ss-{++studioSeq}", Title = title.Length > 0 ? title : "新会话", Kind = "student",
                        Subject = Field(body, "subject"), Stage = Field(body, "stage"), Topic = Field(body, "topic"),
                        CreatedAt = DateTime.UtcNow.ToString("O"), UpdatedAt = DateTime.UtcNow.ToString("O"),
                    };
                    StudioSessions.Add(session);
                    return (200, JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["session"] = JsonSerializer.Deserialize<JsonElement>(SessionJson(session, new List<FakeStudioTurn>())),
                        ["turns"] = Array.Empty<object>(), ["turnTotal"] = 0,
                    }));
                }
                if (method == "POST" && path.StartsWith("/studio/sessions/", StringComparison.Ordinal) && path.EndsWith("/turns", StringComparison.Ordinal))
                {
                    var sid = Uri.UnescapeDataString(path["/studio/sessions/".Length..^"/turns".Length]);
                    var session = StudioSessions.FirstOrDefault(s => s.Id == sid);
                    if (session == null) return (404, "{\"detail\":\"会话不存在\"}");
                    string action = "", prompt = "", quote = "", targetTurnId = "";
                    var followUp = false;
                    try
                    {
                        using var doc = JsonDocument.Parse(body);
                        var root = doc.RootElement;
                        action = root.TryGetProperty("action", out var a) ? a.GetString() ?? "" : "";
                        prompt = root.TryGetProperty("prompt", out var p) ? p.GetString() ?? "" : "";
                        quote = root.TryGetProperty("quote", out var q) ? q.GetString() ?? "" : "";
                        followUp = root.TryGetProperty("followUp", out var f) && f.ValueKind == JsonValueKind.True;
                        targetTurnId = root.TryGetProperty("targetTurnId", out var tg) ? tg.GetString() ?? "" : "";
                    }
                    catch { }
                    var ordinal = StudioTurns.Count(t => t.SessionId == sid) + 1;
                    var turn = new FakeStudioTurn
                    {
                        Id = $"turn-{++studioSeq}", SessionId = sid, Ordinal = ordinal, Action = action,
                        ActionLabel = action == "coach" ? "学习教练" : "备课讨论", Prompt = prompt, Quote = quote,
                        IsFollowUp = followUp, TargetTurnId = followUp ? targetTurnId : null, RawBody = body,
                        UserCreatedAt = DateTime.UtcNow.ToString("O"),
                    };
                    StudioTurns.Add(turn);
                    session.UpdatedAt = DateTime.UtcNow.ToString("O");
                    // Real backend derives the conversation subject from the question; keep the fake honest
                    // so the sidebar subject badge reflects the conversation topic.
                    if (session.Subject.Length == 0)
                    {
                        if (prompt.Contains("物理", StringComparison.Ordinal)) session.Subject = "物理";
                        else if (prompt.Contains("数学", StringComparison.Ordinal) || prompt.Contains("一次函数", StringComparison.Ordinal)) session.Subject = "数学";
                    }
                    TurnBodies.Add(body);
                    return (200, JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["turn"] = TurnDto(turn),
                        ["session"] = JsonSerializer.Deserialize<JsonElement>(SessionJson(session, StudioTurns.Where(t => t.SessionId == sid).OrderBy(t => t.Ordinal).ToList())),
                    }));
                }
                if (method == "POST" && path.StartsWith("/studio/turns/", StringComparison.Ordinal) && path.EndsWith("/fail", StringComparison.Ordinal))
                {
                    var tid = Uri.UnescapeDataString(path["/studio/turns/".Length..^"/fail".Length]);
                    var turn = StudioTurns.FirstOrDefault(t => t.Id == tid);
                    if (turn != null)
                    {
                        turn.State = Field(body, "state") == "cancelled" ? "cancelled" : "failed";
                        turn.Error = Field(body, "error");
                        turn.CompletedAt = DateTime.UtcNow.ToString("O");
                    }
                    return (200, "{}");
                }
                if (method == "GET" && path.StartsWith("/studio/turns/", StringComparison.Ordinal))
                {
                    var tid = Uri.UnescapeDataString(path["/studio/turns/".Length..].Split('?')[0]);
                    var turn = StudioTurns.FirstOrDefault(t => t.Id == tid);
                    if (turn == null) return (404, "{\"detail\":\"轮次不存在\"}");
                    var session = StudioSessions.FirstOrDefault(s => s.Id == turn.SessionId);
                    return (200, JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["turn"] = TurnDto(turn),
                        ["session"] = session == null ? null : JsonSerializer.Deserialize<JsonElement>(SessionJson(session, StudioTurns.Where(t => t.SessionId == session.Id).OrderBy(t => t.Ordinal).ToList())),
                    }));
                }
                if (method == "GET" && path.StartsWith("/studio/sessions/", StringComparison.Ordinal) && path.Contains("/turns", StringComparison.Ordinal))
                {
                    var sid = Uri.UnescapeDataString(path["/studio/sessions/".Length..path.IndexOf("/turns", StringComparison.Ordinal)]);
                    var items = StudioTurns.Where(t => t.SessionId == sid).OrderBy(t => t.Ordinal).Select(TurnDto).ToList();
                    return (200, JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["items"] = items, ["page"] = 1, ["pageSize"] = 50, ["total"] = items.Count, ["hasMore"] = false,
                    }));
                }
                if (method == "GET" && path.StartsWith("/studio/sessions/", StringComparison.Ordinal))
                {
                    var sid = Uri.UnescapeDataString(path["/studio/sessions/".Length..].Split('?')[0]);
                    var session = StudioSessions.FirstOrDefault(s => s.Id == sid);
                    if (session == null) return (404, "{\"detail\":\"会话不存在\"}");
                    var turns = StudioTurns.Where(t => t.SessionId == sid).OrderBy(t => t.Ordinal).ToList();
                    return (200, JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["session"] = JsonSerializer.Deserialize<JsonElement>(SessionJson(session, turns)),
                        ["turns"] = turns.Select(TurnDto).ToList(), ["turnTotal"] = turns.Count,
                    }));
                }
                if (method == "GET" && path.StartsWith("/jobs/", StringComparison.Ordinal))
                {
                    var job = jobs.FirstOrDefault(j => j.Id == path["/jobs/".Length..]);
                    return job == null ? (404, "{\"detail\":\"任务不存在\"}") : (200, JobJson(job));
                }
                if (method == "DELETE" && path.StartsWith("/jobs/", StringComparison.Ordinal))
                {
                    var job = jobs.FirstOrDefault(j => j.Id == path["/jobs/".Length..]);
                    if (job == null) return (404, "{\"detail\":\"任务不存在\"}");
                    if (job.State is "running" or "queued") job.State = "cancelled";
                    return (200, JobJson(job));
                }
                if (method == "POST" && path == "/attachments")
                {
                    return (200, "{\"id\":\"att-1\",\"name\":\"homework.png\",\"kind\":\"image\",\"size\":128,\"mediaType\":\"image/png\"}");
                }
                return (200, "{}");
            }
        }

        private FakeJob NewJob(string kind, string mode, string prompt)
        {
            var job = new FakeJob { Id = $"job-{++seq}", Kind = kind, Mode = mode };
            jobs.Add(job);
            return job;
        }

        private string JobJson(FakeJob job)
        {
            if (job.Kind == "chat")
            {
                var answer = job.State == "completed" ? (job.Answer.Length > 0 ? job.Answer : LessonAnswer) : "";
                var payload = new Dictionary<string, object?>
                {
                    ["id"] = job.Id, ["state"] = job.State, ["answer"] = answer, ["error"] = job.Error,
                };
                if (job.StudioTurnId.Length > 0)
                {
                    payload["studio"] = new Dictionary<string, object?>
                    {
                        ["sessionId"] = job.StudioSessionId, ["turnId"] = job.StudioTurnId, ["saved"] = job.State == "completed",
                    };
                    payload["studioError"] = null;
                }
                return JsonSerializer.Serialize(payload);
            }
            if (job.State == "completed" && job.Kind == "generate")
            {
                return "{\"id\":" + JsonSerializer.Serialize(job.Id) +
                       ",\"state\":\"completed\",\"answer\":\"\",\"error\":\"\",\"practice\":{\"kind\":\"generate\",\"result\":" +
                       GenerateResultJson + "}}";
            }
            return "{\"id\":" + JsonSerializer.Serialize(job.Id) + ",\"state\":" + JsonSerializer.Serialize(job.State) +
                   ",\"answer\":\"\",\"error\":" + JsonSerializer.Serialize(job.Error) +
                   ",\"practice\":{\"kind\":" + JsonSerializer.Serialize(job.Kind) + "}}";
        }

        public void Dispose()
        {
            try { cts.Cancel(); } catch { }
            try { listener.Stop(); } catch { }
            try { cts.Dispose(); } catch { }
        }
    }
}
