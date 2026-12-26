using System.Collections;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FinEduApp;
using FinEduTests;

namespace TeachingChecks;

internal static class Program
{
    private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly string RepoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
    private static string ShotDir => Environment.GetEnvironmentVariable("FINEDU_TEACHING_SHOTS")
        is { Length: > 0 } custom ? custom : Path.Combine(RepoRoot, "teaching-desk-shots");

    private static Window shell = null!;
    private static readonly List<string> failures = new();
    private static int passed;

    private const string LessonAnswer = """
# 《一次函数的概念》教学设计

## 一、教学目标
1. 结合出租车计费、弹簧伸长等生活情境，理解一次函数 $y=kx+b$（$k\neq 0$）的概念。
2. 能根据实际问题写出一次函数解析式，准确区分一次函数与正比例函数。
3. 经历“情境—列表—解析式”的抽象过程，发展数学建模观念。

## 二、教学重点与难点
- **教学重点**：一次函数的概念及解析式结构特征。
- **教学难点**：从具体情境中抽象出 $k$ 与 $b$ 的实际意义。

## 三、分环节教学流程（45 分钟）
| 环节 | 时长 | 教师活动 | 学生活动 |
| --- | --- | --- | --- |
| 情境导入 | 5 分钟 | 出示出租车起步价与里程计费表 | 观察数据并试算费用 |
| 探究归纳 | 15 分钟 | 引导比较三组函数关系式 | 小组讨论 $y=kx+b$ 的共同结构 |
| 例题精讲 | 12 分钟 | 示范由表格与文字求解析式 | 独立列式并同桌互评 |
| 巩固反馈 | 10 分钟 | 发布分层随堂练习 3 题 | 当堂作答、核对解析 |
| 课堂小结 | 3 分钟 | 梳理一次函数与正比例函数关系 | 完成一句话总结 |

## 四、课堂评价与课后作业
采用“课堂观察 + 随堂练习正确率 + 小组互评”三维评价；课后完成分层作业 A/B 组。
""";

    private const string ExerciseAnswer = """
# 一次函数配套练习卷

1.（基础）下列函数中，是一次函数的是（　） A. $y=\frac{1}{x}$ B. $y=2x-3$ C. $y=x^2$ D. $y=\sqrt{x}$
2.（基础）已知一次函数 $y=kx+5$ 的图象经过点 $(2,11)$，则 $k=$ ______。
3.（基础）正比例函数 $y=-3x$ 中，$y$ 随 $x$ 的增大而 ______。
4.（应用）某市出租车起步价 10 元（3 千米内），超过部分每千米 2.4 元，写出车费 $y$ 与里程 $x$（$x\ge 3$）的函数关系式，并求行驶 8 千米的车费。
5.（提升）直线 $l_1: y=2x+1$ 与直线 $l_2: y=-x+7$ 的交点坐标为 ______。

## 参考答案与解析
1. **B**。形如 $y=kx+b$（$k\neq 0$）为一次函数。【知识点：一次函数定义】
2. **3**。代入 $(2,11)$ 得 $2k+5=11$。【知识点：待定系数法】
3. **减小**。$k=-3<0$。【知识点：一次函数增减性】
4. **$y=2.4x+2.8$（$x\ge 3$）；22 元**。$10+2.4\times5=22$。【知识点：分段计费建模】
5. **$(2,5)$**。联立 $2x+1=-x+7$ 解得 $x=2$。【知识点：两直线交点】
""";

    private const string ReviewAnswer = """
# 作业批改报告：一次函数配套练习

## 一、逐题批改结论与得分建议
- 第 1 题：回答正确，准确识别一次函数结构。
- 第 2 题：**计算有误**。列出 $2k+5=11$ 正确，但移项后误写为 $2k=16$，得出 $k=8$。
- 第 4 题：关系式列写正确，但代入数值时遗漏已包含在起步价内的里程。

## 二、关键错误步骤与错因归因
首个错误出现在第 2 题移项：$11-5$ 误算为 $16$，属于**运算失误**而非概念不清；第 4 题属于**审题偏差**，忽略分段边界条件。

## 三、给学生的具体订正建议
1. 重新独立解 $2k+5=11$，写出“等号两边同时减 5”的检查批注。
2. 画出 $0\sim3$ km 与 $3$ km 以上的分段数轴后再列计费式。

## 四、需要回补的教学环节与易错点小结
课堂回补 5 分钟“一元一次方程移项”微练习，并针对“分段边界取值”补充 2 道辨析题。
""";

    [STAThread]
    private static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        Directory.CreateDirectory(ShotDir);
        try
        {
            using var profile = new TestProfile();
            Motion.Install();
            Motion.AnimationOverride = true;
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            app.Resources = LoadResources();
            shell = new Window
            {
                Width = 8, Height = 8, Left = SystemParameters.WorkArea.Right - 8,
                Top = SystemParameters.WorkArea.Bottom - 8, Opacity = 0.02, WindowStyle = WindowStyle.None,
                ShowInTaskbar = false, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual,
                ResizeMode = ResizeMode.NoResize,
            };
            shell.Show();
            Pump(80);

            Test("TeachingStore round-trip, corrupt backup and 8000-char prompt cap", StoreChecks);
            Test("Branded BuildDoc has clean header and no worksheet name line", DocxBrandChecks);
            Test("Subagent routing records, card states and delivery restore", SubagentChecks);

            using var server = new FakeTeachingServer();
            Test("Teacher top radios route to stage workbench and preserve chat draft",
                () => TeacherRoutingAndFlow(server, profile, out _));
            Test("Student quiz/review radios open dedicated stage pages", () => StudentIsolation(server));
            Test("ChatGPT-style teacher home has workspace and permission controls that work", () => TeacherHomeChecks(server, profile));
            Test("Student coach home keeps legacy permission pill and shares new workspace controls", () => StudentHomeChecks(server, profile));
            Test("Textbook workbench layout screenshot and component alignment check", () => TextbookAlignmentCheck(server));

            shell.Close();
            app.Shutdown();
        }
        catch (Exception ex)
        {
            Console.WriteLine("HARNESS ERROR: " + ex);
            failures.Add("harness");
        }
        Console.WriteLine();
        Console.WriteLine($"TeachingChecks: {passed} passed, {failures.Count} failed");
        if (failures.Count > 0)
        {
            Console.WriteLine("Failed: " + string.Join(", ", failures));
            return 1;
        }
        Console.WriteLine("Screenshots: " + ShotDir);
        return 0;
    }

    // ---------------------------------------------------------------- pure checks

    private static void StoreChecks()
    {
        var root = Path.Combine(Path.GetTempPath(), "teaching-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new TeachingStore(root);
            Assert(store.Load().Count == 0, "empty store should load zero items");
            var older = new TeachingProject { Topic = "旧课题", Subject = "数学", Grade = "初二" };
            older.Touch();
            System.Threading.Thread.Sleep(20);
            var newer = new TeachingProject
            {
                Topic = "一次函数的概念", Subject = "数学", Grade = "高一", LearnerNote = "部分学生分数运算薄弱",
                DesignRef = new string('参', 20000), DesignDraft = new string('稿', 12000), DesignConfirmed = true,
                DesignFeedback = "增加小组讨论", StudentWork = new string('答', 12000), ReviewQuestion = new string('题', 12000),
                ExerciseUseDesign = true, ReviewDraft = new string('评', 9000), ReviewFeedback = new string('改', 9000),
                ExerciseFormat = new string('卷', 9000), ExerciseDifficulty = new string('难', 9000),
            };
            newer.Touch();
            store.Save([older, newer]);
            var loaded = store.Load();
            Assert(loaded.Count == 2 && loaded[0].Topic == "一次函数的概念", "projects must sort by UpdatedAt descending");
            Assert(loaded[0].DesignConfirmed && loaded[0].LearnerNote.Contains("分数运算"), "fields must round-trip");
            Assert(loaded[0].StateLabel("design", false) == "已确认" && loaded[0].StateLabel("exercise", false) == "未开始",
                "stage state labels must reflect draft/confirm state");

            Assert(loaded[0].BuildDesignPrompt(false).Length <= 7800, "design prompt must fit /jobs limit");
            var reviseDesign = loaded[0].BuildDesignPrompt(true);
            Assert(reviseDesign.Length <= 7800 && reviseDesign.Contains("本次修改意见"), "revise design prompt keeps feedback and limit");
            var exPrompt = loaded[0].BuildExercisePrompt(false, LessonAnswer);
            Assert(exPrompt.Length <= 7800 && exPrompt.Contains("配套教学设计"), "exercise prompt must link lesson plan");
            loaded[0].ExerciseUseDesign = false;
            Assert(!loaded[0].BuildExercisePrompt(false, LessonAnswer).Contains("配套教学设计"), "toggle must unlink lesson plan");
            loaded[0].ExerciseUseDesign = true;
            loaded[0].ExerciseWeakRef = "移项符号错误";
            Assert(loaded[0].BuildExercisePrompt(false).Contains("学情薄弱点"), "exercise prompt carries weak points");
            Assert(loaded[0].BuildReviewPrompt(true, true).Length <= 7800, "review revise prompt must fit limit");
            Assert(loaded[0].BuildReviewPrompt(false, false).Contains("二、关键错误步骤与错因归因"), "review structure intact");

            File.WriteAllText(Path.Combine(root, "teaching-projects.json"), "{ broken json", Encoding.UTF8);
            Assert(store.Load().Count == 0 && File.Exists(Path.Combine(root, "teaching-projects.json.corrupt")),
                "corrupted json is backed up and ignored safely");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private static void DocxBrandChecks()
    {
        var bytes = WorksheetDocx.BuildDoc("FinEdu · 备课设计", "一次函数教学设计", LessonAnswer);
        Assert(bytes.Length > 4000, "docx bytes must be non-empty");
        using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        using var entry = archive.GetEntry("word/document.xml")!.Open();
        using var reader = new StreamReader(entry, Encoding.UTF8);
        var xml = reader.ReadToEnd();
        Assert(xml.Contains("FinEdu · 备课设计"), "docx header must use custom brand label");
        Assert(!xml.Contains("FinEdu · 练习生成") && !xml.Contains("姓名"), "lesson plan docx must not use worksheet layout");
    }

    private static void SubagentChecks()
    {
        Assert(SubagentRecords.NormalizeKind("quiz") == "exercise" && SubagentRecords.NormalizeKind("lesson") == "design" &&
               SubagentRecords.NormalizeKind("feedback") == "review" && SubagentRecords.NormalizeKind("other") == "",
            "subagent kind normalisation maps generator actions");
        Assert(SubagentRecords.KindLabel("design") == "备课设计" && SubagentRecords.KindLabel("exercise") == "练习生成" &&
               SubagentRecords.KindLabel("review") == "作业点评", "subagent labels match generator names");
        var root = Path.Combine(Path.GetTempPath(), "finedu-subagent-" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(root, "delivery");
        Directory.CreateDirectory(folder);
        try
        {
            var exercise = SubagentRecords.Build(root, "exercise", new StudioSubagent
            {
                Kind = "exercise", Title = "一次函数练习卷", Subject = "数学", Grade = "初二", Topic = "一次函数",
                Brief = "5 道题，难度递进", Reason = "需要可直接打印的练习卷",
            }, "turn-ex", "sess-1");
            Assert(exercise != null && File.Exists(Path.Combine(root, "exercise-generators.json")),
                "exercise route creates standalone generator record");
            Assert(exercise!.GeneratorKind == "exercise" && exercise.DesignRef == "5 道题，难度递进" &&
                   exercise.ExerciseScope == "一次函数" && exercise.SourceTurnId == "turn-ex",
                "exercise route prefills scope/reference and links source turn");
            var again = SubagentRecords.Build(root, "exercise", new StudioSubagent { Kind = "exercise", Title = "重复" },
                "turn-ex", "sess-1");
            Assert(again != null && again.Id == exercise.Id &&
                   new TeachingStore(root, "exercise-generators.json").Load().Count == 1,
                "same turn restores existing record without duplicates");

            var card = new SubagentCard
            {
                Kind = "exercise", ProjectId = exercise.Id, Title = exercise.DisplayTitle, Reason = "需要可直接打印的练习卷",
            };
            SubagentRecords.ApplyState(card, exercise);
            Assert(card.StatusText == "待运行" && card.CanRun && card.RunVisibility == Visibility.Visible,
                "fresh routed record shows ready card");
            Assert(card.Badge.Contains("练习生成") && card.ChangeLine.Contains("已在本机创建练习生成记录"),
                "card shows generator label and record change");
            card.SetStatus("running");
            Assert(card.StatusText.Contains("运行中") && !card.CanRun && card.RunVisibility == Visibility.Collapsed,
                "running card disables run button");
            card.SetStatus("completed");
            Assert(card.StatusText == "已生成草稿" && card.Files.Count == 0, "completed card shows draft state");

            File.WriteAllText(Path.Combine(folder, "练习卷.md"), "# 练习卷");
            File.WriteAllBytes(Path.Combine(folder, "练习卷.docx"), new byte[] { 1, 2, 3 });
            File.WriteAllBytes(Path.Combine(folder, "page-1.png"), new byte[] { 4, 5, 6 });
            var pkg = TeachingDeskView.LoadDeliveryPackage(folder);
            Assert(pkg != null && pkg.Files.Count == 3 && pkg.Files.Any(f => f.InApp && f.Format == "markdown"),
                "delivery package restores markdown/docx/png");
            card.SetStatus("delivered", pkg);
            Assert(card.StatusText == "已交付" && card.Files.Count == 3 && card.FolderVisibility == Visibility.Visible &&
                   card.ChangeLine.Contains("3 个文件"), "delivered card lists files and folder");
            exercise.ExerciseDraft = "# 练习卷";
            exercise.ExerciseDeliveryFolder = folder;
            var restored = new SubagentCard { Kind = "exercise", ProjectId = exercise.Id, Title = exercise.DisplayTitle };
            SubagentRecords.ApplyState(restored, exercise);
            Assert(restored.StatusText == "已交付" && restored.Files.Count == 3,
                "history restore rebuilds delivered card from folder");

            var design = SubagentRecords.Build(root, "design", new StudioSubagent
            {
                Kind = "design", Title = "一次函数教学设计", Topic = "一次函数", Brief = "情境导入，小组探究",
            }, "turn-de", "sess-1");
            Assert(design != null && File.Exists(Path.Combine(root, "teaching-projects.json")) &&
                   design.DesignGoal == "情境导入，小组探究" && design.GeneratorKind == "design",
                "design route creates workbench project with goal");
            var review = SubagentRecords.Build(root, "review", new StudioSubagent
            {
                Kind = "review", Title = "作业批改", Question = "解方程 2(x-3)=8", Work = "2x-3=8，x=5.5",
                Brief = "指出首个错误步骤",
            }, "turn-re", "sess-1");
            Assert(review != null && File.Exists(Path.Combine(root, "review-generators.json")) &&
                   review.ReviewQuestion.Contains("2(x-3)=8") && review.StudentWork.Contains("5.5") &&
                   review.ReviewNotes == "指出首个错误步骤", "review route prefills question/work/notes");

            design!.DesignDraft = "# 教案草稿";
            var designCard = new SubagentCard { Kind = "design", ProjectId = design.Id, Title = design.DisplayTitle };
            SubagentRecords.ApplyState(designCard, design);
            Assert(designCard.StatusText == "已生成草稿" && designCard.ChangeLine.Contains("备课设计"),
                "design draft restores completed card");
            review!.ReviewDraft = "# 点评报告";
            var reviewCard = new SubagentCard { Kind = "review", ProjectId = review.Id, Title = review.DisplayTitle };
            SubagentRecords.ApplyState(reviewCard, review);
            Assert(reviewCard.StatusText == "已生成草稿" && reviewCard.ChangeLine.Contains("作业点评"),
                "review draft restores completed card");
            card.SetStatus("failed");
            Assert(card.CanRun && card.RunLabel.Contains("重新运行") && card.StatusText == "运行失败",
                "failed card offers rerun");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    // ---------------------------------------------------------------- UI checks

    private static void TeacherRoutingAndFlow(FakeTeachingServer server, TestProfile profile, out MainWindow window)
    {
        var (main, service) = CreateShell(server, teacher: true);
        window = main;
        try
        {
            var desk = main.TeachingDesk;
            Assert(!desk.IsVisible, "workbench starts hidden");

            // Chat draft in 备课讨论 must survive entering a production stage and returning.
            main.Prompt.Text = "还没发出去的备课想法：用打车计费引入一次函数";
            CheckRadio(main.LessonMode);

            Assert(desk.IsVisible && desk.SelectedStage == "design", "备课设计 opens design stage workbench");
            Assert(main.TaskArea.Visibility != Visibility.Visible, "chat timeline hidden while on workbench");
            Assert(main.TopBar.IsVisible && main.AppMenuButton.IsVisible && main.EditMenuButton.IsVisible &&
                   main.ModeSelectorButton.IsVisible, "top bar stays visible on teacher workbench pages");
            Assert(desk.ProjectPanel.Visibility == Visibility.Collapsed && desk.WelcomePanel.Visibility == Visibility.Visible,
                "first run without projects shows welcome page");
            SaveWindowShot(main, "00-welcome.png");
            Pump(400); // let model list load from stub

            // Create project through the real create form.
            ClickButton(desk.NewProjectButton);
            Assert(desk.CreatePanel.Visibility == Visibility.Visible, "new project opens form");
            desk.NewTopicBox.Text = "一次函数的概念";
            desk.NewSubjectBox.Text = "数学";
            desk.NewGradeBox.Text = "高一";
            desk.NewDurationBox.Text = "45 分钟";
            desk.NewLearnerBox.Text = "已学一元一次方程，部分学生移项易错";
            InvokePrivate(desk, "CreateConfirmClick", desk, new RoutedEventArgs());
            Pump(200);
            Assert(desk.ProjectPanel.Visibility == Visibility.Visible && desk.SelectedStage == "design",
                "creating project lands on design stage");

            // Import conclusion from 备课讨论 via StudioApi.
            ClickId(desk, "TeachingImportDiscussion");
            WaitUntil(() => desk.TeachingStatus.Text.Contains("已导入备课讨论"), 6000, "import discussion conclusion");
            var refBox = BoxById(desk, "TeachingDesignRef")!;
            Assert(refBox.Text.Contains("讨论结论") && refBox.Text.Contains("出租车计费"), "discussion summary lands in DesignRef");

            // Generate design via POST /jobs mode=lesson (one-shot, no history).
            SetBox(desk, "TeachingDesignGoal", "理解 y=kx+b，能用待定系数法求解析式");
            ClickId(desk, "TeachingStartDesign");
            WaitUntil(() => HasId(desk, "TeachingDesignApprove"), 12000, "design draft generated");
            Pump(500);
            var lessonJob = server.JobPosts.Last(j => j.Mode == "lesson");
            Assert(!lessonJob.HasHistory && lessonJob.Prompt.Contains("出租车计费") && lessonJob.Prompt.Contains("待定系数法"),
                "lesson job posts mode=lesson without chat history and with reference + goal");
            Assert(!CheckStageCardState(desk, "已确认"), "design draft starts pending confirmation");

            // Unconfirmed draft screenshot with parameters visible.
            SaveWindowShot(main, "01-design-draft.png");

            // Confirm design -> exercise stage + radio sync.
            ClickId(desk, "TeachingDesignApprove");
            Pump(250);
            Assert(desk.SelectedStage == "exercise" && main.QuizMode.IsChecked == true && main.LessonMode.IsChecked != true,
                "confirming lesson advances to exercise stage and syncs top radio");
            Assert(desk.ProjectStageText.Text == "1/3 阶段已确认", "stage badge shows 1/3 confirmed");

            ClickId(desk, "TeachingStartExercise");
            WaitUntil(() => HasId(desk, "TeachingExerciseApprove"), 12000, "exercise draft generated");
            WaitUntil(() => HasId(desk, "TeachingDelivery_docx") || HasId(desk, "TeachingBuildDelivery") == false &&
                HasId(desk, "TeachingDelivery_markdown"), 15000, "exercise local delivery built");
            Pump(700);
            var quizJob = server.JobPosts.Last(j => j.Mode == "quiz");
            Assert(!quizJob.HasHistory && quizJob.Prompt.Contains("配套教学设计") && quizJob.Prompt.Contains("情境导入"),
                "quiz job embeds linked confirmed lesson plan");
            var store = new TeachingStore(service.AccountRoot);
            var saved = store.Load().Single(p => p.Topic == "一次函数的概念");
            Assert(saved.ExerciseDeliveryFolder.Length > 0 && Directory.Exists(saved.ExerciseDeliveryFolder) &&
                Directory.GetFiles(saved.ExerciseDeliveryFolder, "*.docx").Length >= 1 &&
                Directory.GetFiles(saved.ExerciseDeliveryFolder, "*.md").Length >= 1,
                "Word and Markdown deliverables exist on disk");
            SaveWindowShot(main, "02-exercise-linked.png");

            // Confirm exercise -> review stage auto-fills original question.
            ClickId(desk, "TeachingExerciseApprove");
            Pump(250);
            Assert(desk.SelectedStage == "review" && main.ReviewMode.IsChecked == true, "confirming exercise advances to review");
            Assert(desk.ProjectStageText.Text == "2/3 阶段已确认", "stage badge shows 2/3 confirmed");
            var questionBox = BoxById(desk, "TeachingReviewQuestion")!;
            Assert(questionBox.Text.Contains("一次函数配套练习卷"), "exercise draft auto-fills review question");
            // Make the screenshot cleaner: shorten pasted original question to readable stem excerpt (non-destructive to test).
            SetBox(desk, "TeachingReviewQuestion", "一次函数配套练习卷（节选）：\n2. 已知一次函数 y=kx+5 的图象经过点 (2,11)，求 k。\n4. 出租车起步价 10 元（3 千米内），超出每千米 2.4 元，求车费 y 与里程 x 关系式并求 8 千米车费。");
            SetBox(desk, "TeachingStudentWork", "2. 2k+5=11 → 2k=16 → k=8。\n4. y=2.4x+10，当 x=8 时 y=2.4×8+10=29.2 元。");
            ClickId(desk, "TeachingStartReview");
            WaitUntil(() => HasId(desk, "TeachingReviewApprove"), 12000, "review draft generated");
            Pump(500);
            var reviewJob = server.JobPosts.Last(j => j.Mode == "review");
            Assert(!reviewJob.HasHistory && reviewJob.Prompt.Contains("2k=16") && reviewJob.Prompt.Contains("一次函数配套练习卷（节选）"),
                "review job posts mode=review with original question and student work");
            ClickId(desk, "TeachingReviewApprove");
            Pump(200);
            Assert(desk.ProjectStageText.Text == "3/3 阶段已确认", "all three stages confirmed badge updates");
            SaveWindowShot(main, "03-review-report.png");

            // Reinforce loop carries weak points back into exercise.
            ClickId(desk, "TeachingReinforce");
            Pump(250);
            Assert(desk.SelectedStage == "exercise" && main.QuizMode.IsChecked == true, "reinforce jumps back to exercise stage");
            var weakBannerFound = AllVisual<TextBlock>(desk.StageHost).Any(t => t.Text.Contains("已带入作业点评薄弱点"));
            Assert(weakBannerFound, "weak-point banner appears in exercise form");
            ClickId(desk, "TeachingToggleUseDesign");
            Pump(120);
            Assert(AllVisual<TextBlock>(desk.StageHost).Any(t => t.Text.Contains("本次不参考教案")),
                "unlinking lesson plan updates link status text");
            ClickId(desk, "TeachingToggleUseDesign");
            Pump(120);
            Assert(AllVisual<TextBlock>(desk.StageHost).Any(t => t.Text.Contains("已关联已确认的教案")),
                "re-linking lesson plan restores confirmed link status");
            SaveWindowShot(main, "04-reinforce-exercise.png");

            // Top bar switching preserves project state and model selection; returning to 备课讨论 restores draft.
            ClickId(desk, "TeachingViewDesign");
            Pump(200);
            Assert(desk.SelectedStage == "design" && main.LessonMode.IsChecked == true, "stage strip click syncs LessonMode radio");
            Assert(desk.TeachingStatus.Text.Length > 0, "design stage still alive after round trip");
            main.TutorMode.IsChecked = true;
            Pump(250);
            Assert(!desk.IsVisible && main.TaskArea.IsVisible && main.Prompt.Text.Contains("还没发出去的备课想法"),
                "returning to 备课讨论 closes workbench and restores untouched chat draft");

            // Re-enter design: persisted project (3/3 confirmed) is loaded without re-creating.
            CheckRadio(main.LessonMode);
            Pump(350);
            Assert(desk.IsVisible && desk.SelectedStage == "design" && desk.ProjectStageText.Text == "3/3 阶段已确认",
                "reopening stage workbench restores persisted project and confirmations");
            desk.SelectStage("exercise", true);
            Pump(250);
            Assert(HasId(desk, "TeachingDelivery_docx"), "reopening exercise stage restores saved Word/MD deliverables from disk");

            // Original drag-selection popup on workbench Markdown preview: 添加到对话, no student notebook action.
            var previewView = AllVisual<MarkdownView>(desk.StageHost).First();
            var paragraph = previewView.DocViewer.Document.Blocks.OfType<System.Windows.Documents.Paragraph>()
                .First(p => new System.Windows.Documents.TextRange(p.ContentStart, p.ContentEnd).Text.Trim().Length > 6);
            previewView.DocViewer.Focus();
            previewView.DocViewer.Selection.Select(paragraph.ContentStart, paragraph.ContentEnd);
            typeof(MarkdownView).GetMethod("CaptureSelection", AnyInstance)!.Invoke(previewView, null);
            Pump(300);
            var selectedPreviewText = main.CurrentSelectionSnapshot?.Text ?? "";
            Assert(selectedPreviewText.Length > 0, "selection snapshot captured non-empty text");
            Pump(50);
            Assert(main.IsSelectionToolbarVisible, "drag-selecting preview text shows the floating SelectionToolbar");
            Assert(main.AddSelectionQuote.Visibility == Visibility.Visible && main.AddToNotebook.Visibility != Visibility.Visible,
                "teacher workbench selection keeps 添加到对话 option and never shows student-only notebook action");
            if (!main.SelectionToolbar.IsVisible)
            {
                DependencyObject p = main.SelectionToolbar;
                while (p != null)
                {
                    if (p is UIElement ue) Console.WriteLine($"ANCESTOR {ue.GetType().Name} name={(ue is FrameworkElement fe ? fe.Name : "")} vis={ue.Visibility}");
                    p = VisualTreeHelper.GetParent(p) ?? LogicalTreeHelper.GetParent(p);
                }
            }
            Assert(main.SelectionToolbar.IsVisible, "floating SelectionToolbar is effectively visible over workbench");
            SaveWindowShot(main, "05-selection-toolbar.png");
            ClickButton(main.AddSelectionQuote);
            Pump(250);
            Assert(main.TaskArea.IsVisible && !desk.IsVisible && main.TutorMode.IsChecked == true,
                "adding workbench selection quote returns to 备课讨论 chat with quote chip");
            Assert(main.QuoteBar.Visibility == Visibility.Visible && main.CurrentQuoteText == selectedPreviewText,
                "quote chip holds exact selected workbench text");
            Assert(main.Prompt.Text.Contains("还没发出去的备课想法"), "chat text draft is still preserved after adding quote from workbench");

            // Clean close so profile temp directory can be deleted.
            desk.Close();
            main.Close();
        }
        catch
        {
            try { main.Close(); } catch { }
            throw;
        }
    }

    private static void TeacherHomeChecks(FakeTeachingServer server, TestProfile profile)
    {
        var (main, service) = CreateShell(server, teacher: true);
        try
        {
            var root = Path.Combine(profile.DataRoot, "home-teacher-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            SetProperty(service, "AccountRoot", root);
            InvokePrivate(main, "ApplyAccountModes");
            Pump(400);
            main.History.SelectedItem = null;
            InvokePrivate(main, "NewTask", main, new RoutedEventArgs());
            main.TutorMode.IsChecked = true;
            main.Prompt.Text = "";
            Pump(250);

            Assert(main.TaskArea.IsVisible && main.HomeUnderPanel.Visibility == Visibility.Visible, "teacher home shows context bar and suggestions");
            Assert(main.HomeWorkspaceLabel.Text == "默认工作区" && main.HomePermissionLabel.Text.EndsWith("标准模式"), "default workspace and permission labels");
            Assert(main.HomeWorkspaceButton.IsVisible && main.HomePermissionButton.IsVisible, "workspace and permission buttons both visible on home");
            Assert(main.TextbookButton.IsVisible && main.TextbookButton.TranslatePoint(new System.Windows.Point(0, 0), main.HomeUnderPanel).Y < main.HomeUnderPanel.ActualHeight && !main.ModeBar.IsAncestorOf(main.TextbookButton), "教材工作台 moved into home context bar");
            var ctxBtns = new[] { main.HomeWorkspaceButton, main.HomePermissionButton, main.TextbookButton, main.HomeOpenWorkspaceDrawer };
            Assert(ctxBtns.All(b => Math.Abs(b.ActualHeight - ctxBtns[0].ActualHeight) < 0.5), "context bar buttons share identical height");
            Assert(main.ChatExamples.IsVisible && main.TutorExample1.IsVisible, "tutor suggestion rows visible on home");
            Assert(main.ChatActions.IsVisible, "composer + entry visible on teacher home");
            Assert(Math.Abs(main.Composer.MaxWidth - 860) < 0.1 && main.Composer.ActualWidth > 760, "home composer uses generous ChatGPT-like card width");
            Assert(main.PromptRow.MinHeight >= 90 && main.PromptRow.MaxHeight >= 170, "home input area has roomy multiline height");

            double TopInArea(FrameworkElement el) => el.TranslatePoint(new System.Windows.Point(0, 0), main.TaskArea).Y;
            Assert(TopInArea(main.Composer) >= TopInArea(main.Empty) + main.Empty.ActualHeight - 1, "hero sits above the composer card");
            Assert(TopInArea(main.HomeUnderPanel) >= TopInArea(main.UsageBar) + main.UsageBar.ActualHeight - 1, "workspace bar sits below composer and usage bar");
            SaveWindowShot(main, "20-home-teacher.png");
            ClickButton(main.TextbookButton);
            Pump(350);
            Assert(main.Textbook.IsVisible && !main.TaskArea.IsVisible, "教材工作台 button in context bar opens textbook workbench");
            Assert(main.TopBar.IsVisible && main.ModeSelectorButton.IsVisible, "top bar stays visible on textbook page");
            ClickButton(main.ModeSelectorButton);
            Pump(120);
            CheckRadio(main.TutorMode);
            Pump(250);
            Assert(main.TaskArea.IsVisible && !main.Textbook.IsVisible && main.ModeSelectorLabel.Text == "备课讨论",
                "selecting mode from persistent top bar on textbook page returns to chat");
            InvokePrivate(main, "ShowTasks");
            Pump(200);
            Assert(main.TaskArea.IsVisible && main.HomeUnderPanel.Visibility == Visibility.Visible, "returning from textbook restores home context bar");

            ClickButton(main.HomeWorkspaceButton);
            Pump(200);
            Assert(main.WorkspacePopup.IsOpen && main.WorkspaceItemsPanel.Children.Count >= 4, "workspace popup lists built-in workspaces");
            SaveElementShot((FrameworkElement)main.WorkspacePopup.Child, "21-home-workspace-popup.png");

            var newBtn = AllVisual<Button>((DependencyObject)main.WorkspacePopup.Child)
                .First(b => AutomationProperties.GetAutomationId(b) == "HomeWorkspaceNew");
            ClickButton(newBtn);
            Pump(100);
            Assert(main.WorkspaceNewPanel.Visibility == Visibility.Visible, "inline new-workspace form opens");
            main.WorkspaceNameBox.Text = "一次函数备课组";
            var createBtn = AllVisual<Button>(main.WorkspaceNewPanel)
                .First(b => AutomationProperties.GetAutomationId(b) == "HomeWorkspaceCreateConfirm");
            ClickButton(createBtn);
            Pump(250);

            var expectedFolder = Path.Combine(root, "workspaces", "一次函数备课组");
            Assert(Directory.Exists(expectedFolder) && !main.WorkspacePopup.IsOpen, "named workspace folder created and popup closed");
            Assert(main.HomeWorkspaceLabel.Text == "一次函数备课组" && File.Exists(Path.Combine(root, "home-context.json")),
                "selected workspace label and persistence updated");

            ClickButton(main.HomeOpenWorkspaceDrawer);
            Pump(250);
            Assert(main.FileDrawer.IsVisible && main.FileDrawer.ActiveTab!.Folder == expectedFolder, "文件栏 button opens selected workspace in right drawer");
            main.CloseFileDrawer();
            Pump(100);

            ClickButton(main.HomeWorkspaceButton);
            Pump(150);
            var filesBtn = AllVisual<Button>(main.WorkspaceItemsPanel).First(b => (string?)b.Tag == "files");
            ClickButton(filesBtn);
            Pump(200);
            Assert(main.HomeWorkspaceLabel.Text == "参考资料", "switching to 参考资料 workspace updates label");

            ClickButton(main.HomePermissionButton);
            Pump(150);
            Assert(main.HomePermissionPopup.IsOpen && main.HomePermissionItemsPanel.Children.Count == 3, "permission popup shows three workspace presets");
            SaveElementShot((FrameworkElement)main.HomePermissionPopup.Child, "22-home-permission-popup.png");
            ClickPermissionOption(main, "Full");

            var options = (Array)typeof(MainWindow).GetField("Options", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            var entry = new Entry((Mode)options.GetValue(0)!, "一次函数导入讨论", "teacher");
            var answer = "# 讨论结论\n\n可以用出租车计费情境导入一次函数。";
            entry.Update(new JobInfo("homejob123456", "completed", answer, ""));
            InvokePrivate(main, "MaybeSaveHomeWorkspaceResult", entry, answer);
            InvokePrivate(main, "MaybeSaveHomeWorkspaceResult", entry, answer);
            Pump(100);
            var outDirs = Directory.GetDirectories(root, "AI 输出", SearchOption.AllDirectories);
            Assert(outDirs.Length == 1 && Directory.GetFiles(outDirs[0], "*.md").Length == 1, "Full permission auto-saves answer once per job to workspace AI 输出");
            Assert(File.ReadAllText(Directory.GetFiles(outDirs[0], "*.md")[0]).Contains("出租车计费"), "saved Markdown contains answer text");

            ClickButton(main.HomePermissionButton);
            Pump(120);
            ClickPermissionOption(main, "Standard");
            Assert(main.HomePermissionLabel.Text.EndsWith("标准模式"), "switching back to standard mode updates label");
            var entry2 = new Entry((Mode)options.GetValue(0)!, "第二个问题", "teacher");
            entry2.Update(new JobInfo("homejob999999", "completed", "另一个回答", ""));
            InvokePrivate(main, "MaybeSaveHomeWorkspaceResult", entry2, "另一个回答");
            Pump(80);
            Assert(Directory.GetFiles(outDirs[0], "*.md").Length == 1, "standard mode does not auto-save files");

            ClickButton(main.HomeWorkspaceButton);
            Pump(120);
            Assert(main.WorkspacePopup.IsOpen, "popup open before opening conversation");
            var existing = new Entry((Mode)options.GetValue(0)!, "已有对话", "teacher");
            existing.Messages.Add(new ChatMessage("user", "已有对话"));
            var entries = (IList)typeof(MainWindow).GetField("entries", AnyInstance)!.GetValue(main)!;
            entries.Add(existing);
            main.History.SelectedItem = existing;
            Pump(300);
            Assert(main.HomeUnderPanel.Visibility != Visibility.Visible && !main.WorkspacePopup.IsOpen, "conversation view hides home bars and closes home popups");
            Assert(main.Composer.MaxWidth == double.PositiveInfinity, "chat composer restores full width");
            Assert(main.ChatActions.IsVisible, "composer + entry stays available inside a teacher conversation");

            main.Close();
        }
        catch
        {
            try { main.Close(); } catch { }
            throw;
        }
    }

    private static void ClickPermissionOption(MainWindow main, string tag)
    {
        var option = AllVisual<Button>(main.HomePermissionItemsPanel).First(b => (string?)b.Tag == tag);
        ClickButton(option);
        Pump(150);
        Assert(!main.HomePermissionPopup.IsOpen, "choosing permission closes popup");
    }

    private static void StudentHomeChecks(FakeTeachingServer server, TestProfile profile)
    {
        var (main, service) = CreateShell(server, teacher: false);
        try
        {
            var root = Path.Combine(profile.DataRoot, "home-student-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            SetProperty(service, "AccountRoot", root);
            InvokePrivate(main, "ApplyAccountModes");
            main.CoachMode.IsChecked = true;
            Pump(350);

            Assert(main.TaskArea.IsVisible && main.HomeUnderPanel.Visibility == Visibility.Visible, "student coach home shows workspace/permission bar");
            Assert(main.CoachExamples.IsVisible && main.CoachQuestion.IsVisible, "coach suggestion rows visible");
            Assert(main.PermissionPill.Visibility == Visibility.Visible, "existing coach permission pill stays available on home");
            Assert(main.StudyArchiveButton.IsVisible && main.NotebookButton.IsVisible &&
                   main.HomeUnderPanel.IsAncestorOf(main.StudyArchiveButton) && main.HomeUnderPanel.IsAncestorOf(main.NotebookButton) &&
                   main.StudyArchiveButton.TranslatePoint(new System.Windows.Point(0, 0), main.HomeUnderPanel).Y < main.HomeUnderPanel.ActualHeight &&
                   main.NotebookButton.TranslatePoint(new System.Windows.Point(0, 0), main.HomeUnderPanel).Y < main.HomeUnderPanel.ActualHeight,
                "学习档案 and 我的整理本 moved into home context bar like 教材工作台");

            // Top bar: 应用 / 编辑 menus + mode tabs, height matched to the three caption buttons.
            double topY = main.TopBar.TranslatePoint(new System.Windows.Point(0, 0), main).Y;
            double capY = main.WindowCaptionButtons.TranslatePoint(new System.Windows.Point(0, 0), main).Y;
            Assert(Math.Abs(main.TopBar.ActualHeight - main.WindowCaptionButtons.ActualHeight) < 0.5 &&
                   Math.Abs(main.WindowCaptionButtons.ActualHeight - 40) < 0.5 && Math.Abs(topY - capY) < 0.5,
                $"top bar height/top matches caption buttons: {main.TopBar.ActualHeight:0.#}@{topY:0.#} vs {main.WindowCaptionButtons.ActualHeight:0.#}@{capY:0.#}");
            Assert(main.AppMenuButton.IsVisible && main.EditMenuButton.IsVisible && main.TopBar.IsAncestorOf(main.AppMenuButton) &&
                   main.TopBar.IsAncestorOf(main.EditMenuButton) && main.TopBar.IsAncestorOf(main.ModeSelectorButton) &&
                   main.ModeSelectorButton.IsVisible && main.ModeSelectorLabel.Text == "学习教练" && !main.Modes.IsVisible,
                "应用/编辑 menus and selection-style mode picker live in the top bar");
            ClickButton(main.ModeSelectorButton);
            Pump(150);
            Assert(main.ModeDropdownPopup.IsOpen && main.CoachMode.IsChecked == true, "mode dropdown opens listing options");
            SaveElementShot((FrameworkElement)main.ModeDropdownPopup.Child, "24-mode-selector-open.png");
            PressLeftDown(main.ModeSelectorButton);
            Pump(60);
            ClickButton(main.ModeSelectorButton);
            Pump(150);
            Assert(!main.ModeDropdownPopup.IsOpen, "second press on mode selector closes dropdown without reopening");
            ClickButton(main.ModeSelectorButton);
            Pump(150);
            Assert(main.ModeDropdownPopup.IsOpen, "mode dropdown reopens after closing");
            PressLeftDown(main.Prompt);
            Pump(100);
            Assert(!main.ModeDropdownPopup.IsOpen, "pressing anywhere outside closes mode dropdown");
            ClickButton(main.ModeSelectorButton);
            Pump(120);
            CheckRadio(main.QuizMode);
            Pump(200);
            Assert(!main.ModeDropdownPopup.IsOpen && main.QuizMode.IsChecked == true && main.ModeSelectorLabel.Text == "练习生成",
                "selecting 练习生成 updates selector and closes dropdown");
            SaveWindowShot(main, "24-topbar-mode-selector.png");
            ClickButton(main.ModeSelectorButton);
            Pump(120);
            CheckRadio(main.CoachMode);
            Pump(250);
            Assert(!main.ModeDropdownPopup.IsOpen && main.CoachMode.IsChecked == true && main.ModeSelectorLabel.Text == "学习教练" &&
                   main.CoachExamples.IsVisible,
                "selecting 学习教练 from dropdown restores coach mode");
            SaveWindowShot(main, "23-home-student.png");
            Assert(!AllVisual<TextBlock>((DependencyObject)main.TaskArea).Any(t => t.Text == "AI 教育工作台"), "page title AI 教育工作台 removed");
            ClickButton(main.AppMenuButton);
            Pump(150);
            Assert(main.AppMenuButton.ContextMenu.IsOpen, "应用 menu opens from top bar");
            main.AppMenuButton.ContextMenu.IsOpen = false;
            ClickButton(main.EditMenuButton);
            Pump(150);
            Assert(main.EditMenuButton.ContextMenu.IsOpen && main.EditMenuButton.ContextMenu.Items.Count >= 6, "编辑 menu opens with edit commands");
            main.EditMenuButton.ContextMenu.IsOpen = false;
            Pump(60);

            // Regression: pressing the maximize button via the Win32 non-client hook used to throw
            // ResourceReferenceKeyNotFoundException ("CaptionPressed") inside HitTest and crash the app.
            var hwnd = new System.Windows.Interop.WindowInteropHelper(main).Handle;
            var hitTest = typeof(CaptionButtons).GetMethod("HitTest", AnyInstance | BindingFlags.DeclaredOnly, null,
                new[] { typeof(IntPtr), typeof(int), typeof(IntPtr), typeof(IntPtr), typeof(bool).MakeByRefType() }, null)!;
            object[] pressArgs = { hwnd, 0x00A1 /*WM_NCLBUTTONDOWN*/, (IntPtr)9 /*HTMAXBUTTON*/, IntPtr.Zero, false };
            hitTest.Invoke(main.WindowCaptionButtons, pressArgs);
            object[] releaseArgs = { hwnd, 0x001F /*WM_CANCELMODE*/, IntPtr.Zero, IntPtr.Zero, false };
            hitTest.Invoke(main.WindowCaptionButtons, releaseArgs);
            var maxButton = AllVisual<Button>(main.WindowCaptionButtons).First(b => b.Name == "Maximize");
            maxButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Pump(350);
            Assert((bool)pressArgs[4] && main.WindowState == WindowState.Maximized &&
                   Math.Abs(main.TopBar.ActualHeight - main.WindowCaptionButtons.ActualHeight) < 0.5,
                "maximize via caption button press/click enters maximized state with top bar intact");
            maxButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Pump(350);
            Assert(main.WindowState == WindowState.Normal, "restore via caption button click returns to normal state");

            ClickButton(main.HomePermissionButton);
            Pump(150);
            Assert(main.HomePermissionPopup.IsOpen && main.HomeCoachAccessSection.Visibility == Visibility.Visible, "student permission popup also exposes study archive permissions");
            var allowAll = AllVisual<Button>(main.HomeCoachAccessSection).First(b => (string?)b.Tag == "All");
            ClickButton(allowAll);
            Pump(150);
            Assert(main.PermissionLabel.Text == "完全允许" && !main.HomePermissionPopup.IsOpen, "study archive permission updates through home popup");

            ClickButton(main.CoachQuestion);
            Pump(80);
            Assert(main.Prompt.Text.Length > 0, "legacy coach example button still fills prompt");

            main.Close();
        }
        catch
        {
            try { main.Close(); } catch { }
            throw;
        }
    }

    private static void TextbookAlignmentCheck(FakeTeachingServer server)
    {
        var (main, _) = CreateShell(server, teacher: true);
        try
        {
            InvokePrivate(main, "ShowTextbook", main, new RoutedEventArgs());
            Pump(900);
            var tb = main.Textbook;
            Assert(tb.IsVisible && tb.ProjectPanel.Visibility == Visibility.Visible, "textbook workbench opens with a project");
            Pump(300);

            double TopInWin(FrameworkElement el) => el.TranslatePoint(new System.Windows.Point(0, 0), main).Y;
            var leftCard = (Border)((FrameworkElement)tb.ProjectList.Parent!).Parent!; // ListBox -> Grid -> Border
            var stageCard = (Border)tb.StageHost.Parent!;         // StageHost Grid -> Border
            var tbBottomBar = (FrameworkElement)((FrameworkElement)((FrameworkElement)tb.CloseButton.Parent!).Parent!).Parent!;
            Assert(tbBottomBar.IsAncestorOf(tb.ModelSelector) && TopInWin(tb.ModelSelector) > 60,
                "model selector moved out of caption zone into textbook bottom bar");
            SaveWindowShot(main, "30-textbook-page.png");
            SaveElementShot(tbBottomBar, "31-textbook-bottom-bar.png");

            var lc = (FrameworkElement)((FrameworkElement)tb.ProjectList.Parent!).Parent!;
            var sc = (FrameworkElement)tb.StageHost.Parent!;
            Assert(Math.Abs((TopInWin(lc) + lc.ActualHeight) - (TopInWin(sc) + sc.ActualHeight)) < 0.5, "textbook left rail bottom aligns with stage card bottom");
            Assert(Math.Abs(tb.StageStrip.ActualHeight - 62) < 0.5, "textbook stage strip cards stay at uniform 62px height");
            var tbStageHostGridTop = TopInWin(tb.StageHost);
            var tbStripTop = TopInWin(tb.StageStrip);

            InvokePrivate(main, "ShowTasks");
            Pump(200);
            main.LessonMode.IsChecked = true;
            Pump(400);
            var desk = main.TeachingDesk;
            var deskBottomBar = (FrameworkElement)((FrameworkElement)((FrameworkElement)desk.CloseButton.Parent!).Parent!).Parent!;
            Assert(deskBottomBar.IsAncestorOf(desk.ModelSelector) && TopInWin(desk.ModelSelector) > 60, "model selector below caption zone on workbench too");
            Assert(Math.Abs(deskBottomBar.ActualHeight - tbBottomBar.ActualHeight) < 0.5, "bottom bars keep equal height after moving model selector");
            Assert(Math.Abs(tbStageHostGridTop - TopInWin(desk.StageHost)) < 0.5, $"textbook and workbench inner stage host top align: {tbStageHostGridTop:0.#} vs {TopInWin(desk.StageHost):0.#}");
            Assert(Math.Abs(TopInWin(desk.StageStrip) - tbStripTop) < 0.5, $"textbook and workbench stage strips align: {tbStripTop:0.##} vs {TopInWin(desk.StageStrip):0.##}");
            main.Close();
        }
        catch
        {
            try { main.Close(); } catch { }
            throw;
        }
    }

    private static void StudentIsolation(FakeTeachingServer server)
    {
        var (main, _) = CreateShell(server, teacher: false);
        try
        {
            main.QuizMode.IsChecked = true;
            Pump(250);
            Assert(main.PracticeLoop.IsVisible && !main.TaskArea.IsVisible && !main.TeachingDesk.IsVisible,
                "student 练习生成 opens dedicated practice loop page");
            Assert(main.TopBar.IsVisible && main.ModeSelectorButton.IsVisible, "top bar stays visible on practice loop page");
            main.ReviewMode.IsChecked = true;
            Pump(250);
            Assert(main.ReviewGenerator.IsVisible && !main.TaskArea.IsVisible && !main.TeachingDesk.IsVisible,
                "student 作业点评 opens dedicated review workbench page");
            Assert(main.TopBar.IsVisible && main.ModeSelectorButton.IsVisible, "top bar stays visible on review workbench page");
        }
        finally
        {
            main.Close();
        }
    }

    private static (MainWindow Main, Backend Service) CreateShell(FakeTeachingServer server, bool teacher)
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
        Pump(120);
        return (main, service);
    }

    // ---------------------------------------------------------------- test utilities

    private static void Test(string name, Action action)
    {
        try
        {
            action();
            passed++;
            Console.WriteLine("PASS  " + name);
        }
        catch (Exception ex)
        {
            failures.Add(name);
            Console.WriteLine("FAIL  " + name + "\n      " + ex.Message);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception("Assert failed: " + message);
    }

    private static bool CheckStageCardState(TeachingDeskView desk, string label) =>
        AllVisual<TextBlock>(desk.StageStrip).Any(t => t.Text == label);

    private static void CheckRadio(RadioButton radio)
    {
        if (radio.IsChecked == true)
        {
            // Re-clicking an already checked radio still raises Checked only when toggled; toggle away and back if needed.
            radio.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            return;
        }
        radio.IsChecked = true;
    }

    private static void ClickButton(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static void PressLeftDown(DependencyObject target) => ((UIElement)target).RaiseEvent(
        new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
        { RoutedEvent = UIElement.PreviewMouseDownEvent });

    private static void ClickId(DependencyObject root, string automationId)
    {
        var button = AllVisual<Button>(root).FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == automationId)
            ?? throw new Exception("Button AutomationId not found: " + automationId);
        Assert(button.IsEnabled, "button is disabled: " + automationId);
        ClickButton(button);
    }

    private static bool HasId(DependencyObject root, string automationId) =>
        AllVisual<FrameworkElement>(root).Any(e => AutomationProperties.GetAutomationId(e) == automationId);

    private static TextBox? BoxById(DependencyObject root, string automationId) =>
        AllVisual<TextBox>(root).FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == automationId);

    private static void SetBox(DependencyObject root, string automationId, string text)
    {
        var box = BoxById(root, automationId) ?? throw new Exception("TextBox AutomationId not found: " + automationId);
        box.Text = text;
        Pump(20);
    }

    private static List<T> AllVisual<T>(DependencyObject root) where T : DependencyObject
    {
        var list = new List<T>();
        var seen = new HashSet<DependencyObject>();
        void Walk(DependencyObject node)
        {
            if (!seen.Add(node)) return;
            if (node is T match) list.Add(match);
            var count = VisualTreeHelper.GetChildrenCount(node);
            for (var i = 0; i < count; i++) Walk(VisualTreeHelper.GetChild(node, i));
            if (node is FrameworkElement fe)
                foreach (var child in fe.Resources.Values) { }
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
            System.Threading.Thread.Sleep(15);
        } while (Environment.TickCount64 < end);
    }

    private static void SaveWindowShot(MainWindow main, string fileName)
    {
        Pump(350);
        main.Opacity = 1;
        main.UpdateLayout();
        Pump(120);
        var width = (int)Math.Ceiling(main.ActualWidth);
        var height = (int)Math.Ceiling(main.ActualHeight);
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(main);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(ShotDir);
        var path = Path.Combine(ShotDir, fileName);
        using (var stream = File.Create(path)) encoder.Save(stream);
        main.Opacity = 0.02;
        Console.WriteLine("SHOT  " + path + $" ({width}x{height})");
    }

    private static void SetField(object target, string name, object? value) =>
        target.GetType().GetField(name, AnyInstance)!.SetValue(target, value);

    private static void SetProperty(object target, string name, object? value) =>
        target.GetType().GetProperty(name, AnyInstance)!.SetValue(target, value);

    private static object? InvokePrivate(object target, string name, params object?[] args) =>
        target.GetType().GetMethod(name, AnyInstance)!.Invoke(target, args);

    private static void SaveElementShot(FrameworkElement element, string fileName)
    {
        Pump(250);
        var width = Math.Max(1, (int)Math.Ceiling(element.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(element.ActualHeight));
        var visual = new System.Windows.Media.DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var brush = new System.Windows.Media.VisualBrush(element)
            {
                Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top,
            };
            dc.DrawRectangle(brush, null, new Rect(0, 0, width, height));
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        var path = Path.Combine(ShotDir, fileName);
        using (var stream = File.Create(path)) encoder.Save(stream);
        Console.WriteLine("SHOT  " + path + $" ({width}x{height})");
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

    // ---------------------------------------------------------------- fake loopback backend

    private sealed record JobPost(string Mode, string Prompt, bool HasHistory);

    private sealed class FakeTeachingServer : IDisposable
    {
        private readonly TcpListener listener;
        private readonly CancellationTokenSource cts = new();
        private readonly Dictionary<string, (long Tick, string Answer)> jobs = new();
        private int seq;

        public string Origin { get; }
        public List<JobPost> JobPosts { get; } = new();

        public FakeTeachingServer()
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Origin = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/";
            _ = Task.Run(LoopAsync);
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
            var now = "2026-12-23T09:00:00Z";
            if (method == "GET" && path.StartsWith("/models", StringComparison.Ordinal))
                return (200, JsonSerializer.Serialize(new
                {
                    models = new[]
                    {
                        new { id = "deepseek-chat", name = "DeepSeek-V3.2", levels = new[] { "none", "high" }, defaultLevel = "none", limit = 1, contextWindow = 128000,
                            capabilities = new { images = true, files = true } }
                    }
                }));
            if (method == "POST" && path == "/jobs")
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                var mode = root.GetProperty("mode").GetString() ?? "";
                var prompt = root.GetProperty("prompt").GetString() ?? "";
                lock (JobPosts) JobPosts.Add(new JobPost(mode, prompt, root.TryGetProperty("history", out _)));
                var answer = mode switch { "lesson" => LessonAnswer, "quiz" => ExerciseAnswer, _ => ReviewAnswer };
                var id = "job-" + (++seq);
                lock (jobs) jobs[id] = (Environment.TickCount64, answer);
                return (200, JsonSerializer.Serialize(new { id, state = "running", answer = "", error = "" }));
            }
            if (method == "GET" && path.StartsWith("/jobs/", StringComparison.Ordinal))
            {
                var id = path["/jobs/".Length..];
                (long Tick, string Answer) job;
                lock (jobs) job = jobs[id];
                var done = Environment.TickCount64 - job.Tick > 650;
                return (200, JsonSerializer.Serialize(new
                {
                    id, state = done ? "completed" : "running",
                    answer = done ? job.Answer : job.Answer[..Math.Min(120, job.Answer.Length)],
                    error = "",
                }));
            }
            if (method == "DELETE" && path.StartsWith("/jobs/", StringComparison.Ordinal))
                return (200, JsonSerializer.Serialize(new { id = path["/jobs/".Length..], state = "cancelled", answer = "", error = "" }));
            if (method == "POST" && path == "/attachments")
                return (200, JsonSerializer.Serialize(new { id = "att-1", name = "homework.png", kind = "image", size = 128, mediaType = "image/png" }));
            if (method == "GET" && path.Contains("/studio/sessions/", StringComparison.Ordinal) && path.Contains("/turns", StringComparison.Ordinal))
                return (200, JsonSerializer.Serialize(new
                {
                    items = new object[]
                    {
                        new
                        {
                            id = "turn-d1", sessionId = "sess-t1", ordinal = 1, action = "discussion", actionLabel = "备课讨论",
                            state = "completed", isFollowUp = false, createdAt = now, completedAt = now,
                            userMessage = new { id = "m1", sessionId = "sess-t1", turnId = "turn-d1", ordinal = 1, role = "user", action = "discussion", actionLabel = "备课讨论", content = "怎样让学生自己发现一次函数？", createdAt = now },
                            assistantMessage = new { id = "m2", sessionId = "sess-t1", turnId = "turn-d1", ordinal = 2, role = "assistant", action = "discussion", actionLabel = "备课讨论", content = "用出租车计费作情境导入：起步价对应常数项 b，每千米单价对应斜率 k，让学生先算再写关系式。", createdAt = now }
                        }
                    },
                    page = 1, pageSize = 50, total = 1, hasMore = false,
                }));
            if (method == "GET" && path.StartsWith("/studio/sessions", StringComparison.Ordinal))
                return (200, JsonSerializer.Serialize(new
                {
                    role = "teacher",
                    items = new object[]
                    {
                        new { id = "sess-t1", title = "一次函数情境导入讨论", subject = "数学", stage = "高一", topic = "一次函数", kind = "teacher", createdAt = now, updatedAt = now, turnCount = 1, messageCount = 2, lastAction = "discussion", lastActionLabel = "备课讨论" }
                    },
                    page = 1, pageSize = 12, total = 1, hasMore = false,
                }));
            if (method == "GET" && path.StartsWith("/textbook/projects", StringComparison.Ordinal))
            {
                object Project() => new
                {
                    id = "tb-1", title = "高中数学·函数入门", subject = "数学", audience = "高一新生",
                    requirements = "偏情境导入", createdAt = "2026-12-20T10:00:00Z", updatedAt = "2026-12-23T10:00:00Z", stage = "analysis",
                    materials = new object[]
                    {
                        new { id = "m1", name = "函数教材节选.md", kind = "markdown", extension = ".md", size = 2048L, chars = 1200, createdAt = "2026-12-20T10:00:00Z", file = "m1.md", parsed = "" }
                    },
                    analysis = new { state = "review", draft = "## 内容分析\n\n本材料围绕函数概念与一次函数图像展开，适合用生活情境引入。\n\n- 核心概念：变量与对应关系\n- 学情难点：从具体数值过渡到抽象符号", approved = "", feedback = "", error = "" },
                    outline = new { state = "idle", draft = "", approved = "", feedback = "", error = "" },
                    sample = new { state = "idle", draft = "", approved = "", feedback = "", error = "" },
                    chapters = Array.Empty<object>(),
                    approvals = Array.Empty<object>(),
                    exports = Array.Empty<object>(),
                    busy = (object?)null,
                    stages = new object[]
                    {
                        new { key = "materials", title = "材料导入", state = "approved" },
                        new { key = "analysis", title = "内容分析", state = "review" },
                        new { key = "outline", title = "大纲确认", state = "pending" },
                        new { key = "sample", title = "样章确认", state = "pending" },
                        new { key = "chapters", title = "章节编写", state = "pending" },
                        new { key = "export", title = "Markdown 导出", state = "pending" },
                    }
                };
                if (path == "/textbook/projects") return (200, JsonSerializer.Serialize(new { projects = new object[] { Project() } }));
                return (200, JsonSerializer.Serialize(Project()));
            }
            return (200, "{}");
        }

        public void Dispose()
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            cts.Dispose();
        }
    }
}
