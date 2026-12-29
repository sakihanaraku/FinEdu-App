using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using FinEduApp;

namespace Round2Checks;

// Round-2 教师工作台缺陷回归（#03/#13/#14/#15/#23）：
// 独立/学生工作台不露教师成果入口；成果浮层重复打开不锁死、返回即可关闭；
// 草稿保存失败后 Close 不丢手改、重试落盘后重开仍可见；窄宽度下切换紧凑布局，宽屏恢复。
internal static partial class Program
{
    private static void TeacherDeskRoundTwoChecks()
    {
        using var server = new FakePracticeServer();
        var (main, _) = CreateShell(server, teacher: true);
        try
        {
            var desk = main.TeachingDesk;
            Assert(!desk.IsStandalone, "formal teacher desk is not standalone");
            // #03：独立练习/教师批改/学生点评工作台默认都不显示教师“教学背景与进度 / 成果与版本”入口。
            foreach (var (name, standalone) in new[] { ("exercise", main.ExerciseGenerator), ("teacher-review", main.ReviewGenerator) })
            {
                Assert(standalone.IsStandalone, $"{name} desk is standalone");
                Assert(standalone.TeachingContextButton.Visibility == Visibility.Collapsed && standalone.TeachingOutcomeButton.Visibility == Visibility.Collapsed,
                    $"{name}: standalone desk hides teacher context/outcome entries");
            }
            var studentDesk = new TeachingDeskView();
            studentDesk.ConfigureStandalone("review", student: true);
            Assert(studentDesk.TeachingContextButton.Visibility == Visibility.Collapsed && studentDesk.TeachingOutcomeButton.Visibility == Visibility.Collapsed,
                "student homework review hides teacher context/outcome entries");

            main.LessonMode.IsChecked = true;
            Pump(120);
            WaitUntil(() => main.TeachingDesk.IsVisible, 8000, "teaching workbench visible");
            Pump(250);

            ClickButton(desk.NewProjectButton);
            Pump(80);
            desk.NewTopicBox.Text = "二次函数图像";
            desk.NewSubjectBox.Text = "数学";
            desk.NewGradeBox.Text = "九年级";
            desk.NewDurationBox.Text = "45 分钟";
            desk.NewLearnerBox.Text = "通用学情";
            InvokePrivate(desk, "CreateConfirmClick", desk, new RoutedEventArgs());
            Pump(250);
            Assert(desk.ProjectPanel.Visibility == Visibility.Visible, "formal project created");
            Assert(desk.TeachingContextButton.Visibility == Visibility.Visible && desk.TeachingOutcomeButton.Visibility == Visibility.Visible,
                "formal teacher with an opened project sees both working entries");

            T Need<T>(string id) where T : DependencyObject =>
                AllVisual<T>(desk).FirstOrDefault(x => AutomationProperties.GetAutomationId(x) == id)
                ?? throw new Exception($"missing {typeof(T).Name} {id}; msg=[{desk.OutcomeMessage}] busy={desk.OutcomeBusy}");
            TextBox Draft() => Need<TextBox>("TeachingOutcomeDraftBox");

            // #14：成果浮层打开后重复点击入口 / 按钮，不重复发起加载、不永久忙碌；返回立即可用。
            ClickId(desk, "TeachingOutcomeOpen");
            WaitUntil(() => desk.OutcomeVisible && !desk.OutcomeBusy && HasId(desk, "TeachingOutcomeDraftBox"), 8000, "outcome opens and becomes idle");
            var pid = desk.OutcomeRound2Id;
            Assert(pid.Length > 0, "outcome binds the round2 project");
            ClickButton(desk.TeachingOutcomeButton);
            ClickButton(desk.TeachingOutcomeButton);
            Pump(120);
            WaitUntil(() => !desk.OutcomeBusy, 4000, "repeated outcome entry clicks never leave busy stuck");
            Assert(desk.OutcomeVisible && desk.OutcomeRound2Id == pid && HasId(desk, "TeachingOutcomeDraftBox"), "repeated open keeps the same overlay without reloading/resetting");
            ClickId(desk, "TeachingOutcomeClose");
            WaitUntil(() => !desk.OutcomeVisible, 4000, "outcome Back closes immediately");
            WaitUntil(() => !desk.OutcomeBusy, 4000, "outcome Back releases busy");
            ClickButton(desk.TeachingOutcomeButton);
            WaitUntil(() => desk.OutcomeVisible && !desk.OutcomeBusy && HasId(desk, "TeachingOutcomeDraftBox"), 8000, "outcome reopens normally after Back");
            Assert(desk.OutcomeRound2Id == pid, "reopen keeps the same project binding");

            // #15：自动保存失败 → Close 不得静默丢失手改 → 可见重试 → 落盘后关闭重开仍保留。
            server.OutcomeFailDraftSave = true;
            var manual = "二次函数草稿：保留在编辑框中的手改段落";
            Draft().Text = manual;
            WaitUntil(() => desk.OutcomeMessage.Contains("自动保存失败") && HasId(desk, "TeachingOutcomeRetrySave"), 8000, "failed autosave keeps retry entry visible");
            Assert(Draft().Text == manual && desk.HasUnsavedOutcomeDraft, "failed autosave retains the edited text and marks dirty");
            desk.Close();
            Pump(150);
            Assert(desk.OutcomeVisible, "Close() on a dirty draft does not silently discard edits");
            Assert(HasId(desk, "TeachingOutcomeDraftBox") && Draft().Text == manual, "after Close() the unsaved edits are still in the editor");
            server.OutcomeFailDraftSave = false;
            ClickId(desk, "TeachingOutcomeRetrySave");
            WaitUntil(() => !desk.OutcomeBusy && desk.OutcomeMessage.Contains("草稿已保存") && (string?)server.OutcomeDrafts[pid]["content"] == manual, 8000, "visible retry saves the manual draft");
            Assert(!desk.HasUnsavedOutcomeDraft, "dirty flag clears after successful retry");
            ClickId(desk, "TeachingOutcomeClose");
            WaitUntil(() => !desk.OutcomeVisible, 4000, "clean outcome closes after save");
            ClickButton(desk.TeachingOutcomeButton);
            WaitUntil(() => desk.OutcomeVisible && !desk.OutcomeBusy && HasId(desk, "TeachingOutcomeDraftBox") && Draft().Text == manual, 8000, "close+reopen restores saved manual text");
            ClickId(desk, "TeachingOutcomeClose");
            WaitUntil(() => !desk.OutcomeVisible, 4000, "cleanly close before layout checks");

            // #23：窄宽度紧凑布局，项目列表堆叠在工作区上方；宽屏恢复原设计。
            desk.Width = 320;
            Pump(300);
            Assert(desk.ActualWidth > 0 && desk.ActualWidth < 640, $"narrow width actually applied: {desk.ActualWidth}");
            Assert(Grid.GetRow(desk.ProjectListPane) == 0 && Grid.GetRow(desk.WorkPane) == 2 && Grid.GetColumnSpan(desk.WorkPane) == 3,
                "compact: project list sits above the full-width work pane");
            Assert(Math.Abs(desk.ProjectListPane.MaxHeight - 180) < 0.01 && desk.ProjectListPane.Visibility == Visibility.Visible && desk.WorkPane.Visibility == Visibility.Visible,
                "compact: project list capped at 180 with all functions still visible");
            Assert(Grid.GetRow(desk.FooterActions) == 1 && Grid.GetColumnSpan(desk.FooterActions) == 2 && desk.FooterActions is WrapPanel,
                "compact: footer buttons wrap onto their own row");
            Assert(desk.HeaderPanel is WrapPanel && desk.HeaderTitle.TextWrapping == TextWrapping.Wrap && desk.ProjectTitle.TextWrapping == TextWrapping.Wrap,
                "compact: header and project title wrap instead of clipping");
            Assert(desk.WelcomeSteps.Columns == 1 && desk.WelcomeSteps.Rows == 3, "compact: welcome steps stack vertically");
            var compactStrip = desk.StageStrip.ItemsPanel.LoadContent();
            Assert(compactStrip is WrapPanel, "compact: stage strip wraps instead of a one-row ellipsis UniformGrid");
            Assert(desk.StageHostScroll.VerticalScrollBarVisibility == ScrollBarVisibility.Auto, "stage body remains vertically scrollable");

            desk.Width = double.NaN;
            Pump(300);
            Assert(desk.ActualWidth >= 640, $"wide width restored: {desk.ActualWidth}");
            Assert(Grid.GetRow(desk.ProjectListPane) == 0 && Grid.GetColumnSpan(desk.ProjectListPane) == 1 && Grid.GetRow(desk.WorkPane) == 0 && Grid.GetColumn(desk.WorkPane) == 2,
                "wide: project list column + work pane restored");
            Assert(Grid.GetRow(desk.FooterActions) == 0 && Grid.GetColumn(desk.FooterActions) == 1, "wide: footer action row restored");
            Assert(desk.StageStrip.ItemsPanel.LoadContent() is UniformGrid, "wide: single-row stage strip restored");
            Console.WriteLine($"      [r2-teacher] entriesFormal=visible entriesStandalone=collapsed reopenAfterBack=true dirtyKeptOnClose=true retrySaved=true compactWidth={desk.ActualWidth:F0}+restored");
        }
        finally
        {
            DisposeShell(main);
        }
    }
}
