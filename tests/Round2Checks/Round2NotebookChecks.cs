using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using FinEduApp;

namespace Round2Checks;

/// <summary>
/// 4B in-place notebook: collapsible directory + reading layout inside the original 整理本 page.
/// Drives the real WPF notebook against the isolated loopback stub whose notebook dataset (130 entries)
/// feeds both the original studio endpoints and the round2 outline endpoint.
/// </summary>
internal static partial class Program
{
    private static T NbField<T>(MainWindow main, string name) where T : class =>
        (T)(GetField(main, name) ?? throw new Exception("notebook field not found: " + name));

    private static object NbPick(ComboBox box, string value)
    {
        foreach (var item in box.Items)
        {
            var v = item.GetType().GetProperty("Value")?.GetValue(item) as string;
            if (v == value) return item;
        }
        throw new Exception("notebook filter choice not found: " + value);
    }

    private static List<Border> NotebookCards(MainWindow main) =>
        AllVisual<Border>(NbField<Grid>(main, "notebookReadingGrid"))
            .Where(b => AutomationProperties.GetAutomationId(b) == "NotebookReadingCard").ToList();

    private static void NotebookReadingChecks()
    {
        using var server = new FakePracticeServer();
        server.SeedNotebook(130);
        var (main, _) = CreateShell(server, teacher: false);
        try
        {
            Assert(main.NotebookButton.Visibility == Visibility.Visible, "student keeps the original 整理本 entry");
            ClickButton(main.NotebookButton);
            WaitUntil(() => server.NotebookOutlineQueries.Count >= 1, 12000, "the reading view requests the round2 outline");
            WaitUntil(() => VisualText(NbField<Grid>(main, "notebookReadingGrid")).Contains("当前 130 条"), 12000, "the reading count reaches 130");
            Pump(500);
            var grid = NbField<Grid>(main, "notebookReadingGrid");
            var dir = NbField<Border>(main, "notebookReadingDirectoryHost");
            var scroll = NbField<ScrollViewer>(main, "notebookReadingScroll");
            var cardsScroll = NbField<ScrollViewer>(main, "notebookCardsScroll");
            Assert(grid.Visibility == Visibility.Visible && cardsScroll.Visibility == Visibility.Collapsed,
                "the original notebook now defaults to the directory + reading layout while the card list stays available");
            var firstQuery = server.NotebookOutlineQueries[0];
            Assert(firstQuery.Contains("subject=all") && firstQuery.Contains("mastery=all") && firstQuery.Contains("tag=all") && firstQuery.Contains("sort=subject"),
                "directory and reading use the same notebook filter conditions: " + firstQuery);
            var countText = NbField<TextBlock>(main, "notebookReadingCount").Text;
            Assert(countText.Contains("当前 130 条") && countText.Contains("整理本共 130 条") && countText.Contains("扫描 2 页"),
                "counts above 100 are read across all pages: " + countText);
            var cards = NotebookCards(main);
            Assert(cards.Count == 130, "the reading layout lists every entry of the full result set, got " + cards.Count);
            var dirText = VisualText(dir);
            Assert(dirText.Contains("数学") && dirText.Contains("80") && dirText.Contains("物理") && dirText.Contains("30") && dirText.Contains("英语") && dirText.Contains("20"),
                "the directory reports subject counts: " + dirText.Replace("\n", "|"));
            Assert(dirText.Contains("一次函数") && dirText.Contains("二次函数") && dirText.Contains("牛顿定律") && dirText.Contains("时态"),
                "the directory lists knowledge points under subjects");

            // 默认只显示：科目/知识点/正文；备注、掌握、标签默认收起。
            var firstText = VisualText(cards[0]);
            Assert(firstText.Contains("数学") && firstText.Contains("一次函数") && firstText.Contains("第 1 条摘录正文：一次函数要点回顾。"),
                "a reading card shows subject, knowledge and the body text by default: " + firstText.Replace("\n", "|"));
            Assert(!firstText.Contains("1号记录的手写备注") && !firstText.Contains("已掌握") && !firstText.Contains("重点") && !firstText.Contains("易错"),
                "note, mastery and tags stay collapsed by default: " + firstText.Replace("\n", "|"));
            Stage10Shot(main, "03-notebook-directory-reading.png");
            var extrasToggle = AllVisual<Button>(cards[0]).FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == "NotebookExtrasToggle");
            Assert(extrasToggle != null, "each reading card offers an explicit extras toggle");
            ClickButton(extrasToggle!);
            Pump(350);
            var firstExpanded = VisualText(NotebookCards(main)[0]);
            Assert(firstExpanded.Contains("1号记录的手写备注") && firstExpanded.Contains("已掌握") && firstExpanded.Contains("重点") && firstExpanded.Contains("易错"),
                "expanding shows note, mastery and tags on demand: " + firstExpanded.Replace("\n", "|"));
            var secondText = VisualText(NotebookCards(main)[1]);
            Assert(!secondText.Contains("已掌握"), "other cards keep their extras collapsed");

            // 收起目录：不重建阅读列表、不丢阅读位置。
            scroll.ScrollToVerticalOffset(700);
            Pump(350);
            var before = scroll.VerticalOffset;
            Assert(before > 0, "the reading list is scrollable for the position check (offset " + before + ")");
            var listBefore = NbField<StackPanel>(main, "notebookReadingList");
            ClickId(main, "NotebookDirectoryToggle");
            Pump(350);
            Assert(dir.Visibility == Visibility.Collapsed, "收起目录 hides the directory column");
            Assert(ReferenceEquals(listBefore, NbField<StackPanel>(main, "notebookReadingList")) && ReferenceEquals(scroll, NbField<ScrollViewer>(main, "notebookReadingScroll")),
                "collapsing the directory does not rebuild the reading list");
            Assert(Math.Abs(scroll.VerticalOffset - before) < 1.5, $"collapsing the directory keeps the reading position ({before} -> {scroll.VerticalOffset})");
            Assert(NotebookCards(main).Count == 130, "reading items stay rendered after collapsing the directory");
            ClickId(main, "NotebookDirectoryToggle");
            Pump(350);
            Assert(dir.Visibility == Visibility.Visible, "展开目录 shows the directory again");
            Assert(Math.Abs(scroll.VerticalOffset - before) < 1.5, $"expanding the directory keeps the reading position ({before} -> {scroll.VerticalOffset})");

            // 筛选联动：目录与正文按同一条件读取全部页。
            var subjectBox = NbField<ComboBox>(main, "notebookSubject");
            var math = NbPick(subjectBox, "数学");
            subjectBox.SelectedItem = math;
            WaitUntil(() => server.NotebookOutlineQueries.Any(q => q.Contains("subject=" + Uri.EscapeDataString("数学"))), 8000,
                "changing the subject filter re-reads directory and reading with the same condition");
            WaitUntil(() => NotebookCards(main).Count == 80 && NbField<TextBlock>(main, "notebookReadingCount").Text.Contains("当前 80 条"), 8000,
                "the reading list and counts follow the subject filter");
            Pump(300);
            var dirMath = VisualText(dir);
            Assert(dirMath.Contains("数学") && dirMath.Contains("80") && !dirMath.Contains("物理") && !dirMath.Contains("牛顿定律"),
                "the directory is recomputed with the same subject condition: " + dirMath.Replace("\n", "|"));
            Assert(NbField<TextBlock>(main, "notebookReadingCount").Text.Contains("整理本共 80 条"), "the filtered count is consistent with the directory");

            // 搜索 130 条（>100）走全页统计。
            subjectBox.SelectedItem = NbPick(subjectBox, "all-subjects");
            Pump(300);
            var search = NbField<TextBox>(main, "notebookSearch");
            search.Text = "摘录";
            var searchButton = AllVisual<Button>(main).FirstOrDefault(b => b.IsVisible && (b.Content as string) == "搜索");
            Assert(searchButton != null, "the original 搜索 action is still present");
            ClickButton(searchButton!);
            WaitUntil(() => server.NotebookOutlineQueries.Any(q => q.Contains("query=" + Uri.EscapeDataString("摘录"))), 8000,
                "the search term is sent to the outline service");
            WaitUntil(() => NotebookCards(main).Count == 130 && NbField<TextBlock>(main, "notebookReadingCount").Text.Contains("当前 130 条"), 8000,
                "a >100 search result is counted and rendered in full");
            Pump(300);

            // 切回原卡片编辑视图，再切回阅读。
            ClickId(main, "NotebookReadingModeToggle");
            Pump(400);
            Assert(cardsScroll.Visibility == Visibility.Visible && grid.Visibility == Visibility.Collapsed, "卡片编辑 switches back to the original card list");
            ClickId(main, "NotebookReadingModeToggle");
            WaitUntil(() => grid.Visibility == Visibility.Visible && cardsScroll.Visibility == Visibility.Collapsed, 6000, "目录阅读 switches to the reading layout again");
            Pump(200);
        }
        finally
        {
            DisposeShell(main);
        }

        // Round-2 ledger #18/#19/#20/#23 notebook checks live beside the 4B reading check so
        // the existing "4B" filter runs the whole notebook regression suite.
        NotebookPagingRacesAndRetryChecks();
        NotebookTagRenameDeleteChecks();
        NotebookDraftRetentionAndSaveChecks();
        NotebookReadingCompactLayoutChecks();

        // 教师端：无整理本入口，NotebookActive 为 false。
        using var tserver = new FakePracticeServer();
        tserver.SeedNotebook(130);
        var (teacher, _) = CreateShell(tserver, teacher: true);
        try
        {
            Assert(teacher.NotebookButton.Visibility != Visibility.Visible, "a teacher account has no 整理本 entry");
            var active = typeof(MainWindow).GetProperty("NotebookActive", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.GetValue(teacher);
            Assert(active is false, "the notebook page is not active for a teacher account");
            Assert(tserver.NotebookOutlineQueries.Count == 0, "no reading request is made for a teacher account");
        }
        finally
        {
            DisposeShell(teacher);
        }
    }

    // ---------------------------------------------------------------- round-2 notebook helpers

    private static IList NbEntryList(MainWindow main) =>
        (IList)(GetField(main, "notebookEntries") ?? throw new Exception("notebookEntries not found"));

    private static FrameworkElement NbHost(MainWindow main) =>
        (FrameworkElement)(main.FindName("NotebookHost") ?? throw new Exception("NotebookHost not found"));

    private static string NbValue(object? item, string name)
    {
        if (item == null) return "";
        var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var type = item.GetType();
        var value = type.GetProperty(name, flags)?.GetValue(item) ?? type.GetField(name, flags)?.GetValue(item);
        return value as string ?? "";
    }

    private static int NbInt(MainWindow main, string name) => Convert.ToInt32(GetField(main, name) ?? 0);
    private static bool NbBool(MainWindow main, string name) => GetField(main, name) is bool b && b;

    private static List<(string Id, string Name)> NbTagsOf(object entry)
    {
        var list = new List<(string, string)>();
        if (GetProp(entry, "Tags") is not IEnumerable tags) return list;
        foreach (var tag in tags) list.Add((NbValue(tag, "Id"), NbValue(tag, "Name")));
        return list;
    }

    private static List<(string Id, string Name)> NbMetaTags(MainWindow main)
    {
        var list = new List<(string, string)>();
        var meta = GetField(main, "notebookMeta");
        if (meta == null || GetProp(meta, "Tags") is not IEnumerable tags) return list;
        foreach (var tag in tags) list.Add((NbValue(tag, "Id"), NbValue(tag, "Name")));
        return list;
    }

    private static List<string> NbChoiceValues(ComboBox box) =>
        box.Items.OfType<object>().Select(x => x.GetType().GetProperty("Value")?.GetValue(x) as string ?? "").ToList();

    private static List<string> NbChoiceLabels(ComboBox box) =>
        box.Items.OfType<object>().Select(x => x.GetType().GetProperty("Label")?.GetValue(x) as string ?? "").ToList();

    private static string NbChoiceValue(ComboBox box) =>
        box.SelectedItem?.GetType().GetProperty("Value")?.GetValue(box.SelectedItem) as string ?? "";

    private static List<string> NbEntryIds(MainWindow main) =>
        NbEntryList(main).Cast<object>().Select(e => NbValue(e, "Id")).ToList();

    private static void NbClickEditFor(MainWindow main, string entryId)
    {
        var entries = NbEntryList(main);
        var index = -1;
        for (var i = 0; i < entries.Count; i++) if (NbValue(entries[i], "Id") == entryId) { index = i; break; }
        Assert(index >= 0, "entry " + entryId + " is loaded for editing");
        var cards = NbField<StackPanel>(main, "notebookCards");
        var card = (DependencyObject)cards.Children[index]!;
        var edit = AllVisual<Button>(card).FirstOrDefault(b => (b.Content as string) == "编辑");
        Assert(edit != null, "entry " + entryId + " exposes an inline edit button");
        ClickButton(edit!);
    }

    private static void NbOpenPageOne(MainWindow main, int expected, bool cardMode)
    {
        ClickButton(main.NotebookButton);
        WaitUntil(() => NbHost(main).Visibility == Visibility.Visible &&
                        !(bool)(GetField(main, "notebookListRefreshing") ?? false) &&
                        !(bool)(GetField(main, "notebookBusy") ?? false) &&
                        NbEntryList(main).Count == expected, 12000,
            "notebook refresh settles with " + expected + " entries (status: " + GetField(main, "notebookStatus") + ")");
        if (cardMode && (bool)(GetField(main, "notebookReadingMode") ?? false))
        {
            ClickId(main, "NotebookReadingModeToggle");
            Pump(180);
        }
        main.UpdateLayout();
    }

    // Ledger #18: request-local paging, single-flight append with at most one queued click,
    // rollback on failure with a retry on the same page, and stale append/reset isolation.
    private static void NotebookPagingRacesAndRetryChecks()
    {
        // (a) rapid clicks: 130 items, page2 then the single queued page3, no missing middle page.
        using (var server = new FakePracticeServer())
        {
            server.SeedNotebook(130);
            var (main, _) = CreateShell(server, teacher: false);
            try
            {
                NbOpenPageOne(main, 50, cardMode: true);
                var loadMore = NbField<Button>(main, "notebookLoadMore");
                Assert(loadMore.Visibility == Visibility.Visible && (int)GetField(main, "notebookPage")! == 1,
                    "load-more is visible after page one and no page is committed yet");
                ClickButton(loadMore);
                ClickButton(loadMore);
                ClickButton(loadMore); // must not accumulate a third queued page
                WaitUntil(() => NbEntryList(main).Count == 130 && !(bool)(GetField(main, "notebookLoadMoreInFlight") ?? false), 15000,
                    "rapid load-more clicks end with all 130 entries");
                Pump(200);
                var ids = NbEntryIds(main);
                Assert(ids.Count == 130 && ids.Distinct().Count() == 130, "130 unique entries after rapid clicks, got " + ids.Count);
                Assert(ids.Contains("nb-051") && ids.Contains("nb-100") && ids.Contains("nb-130"),
                    "middle page2 and last page3 both present (no missing page)");
                Assert(NbInt(main, "notebookPage") == 3 && !NbBool(main, "notebookHasMore") && NbInt(main, "notebookTotal") == 130,
                    "page/total/hasMore committed from successful responses");
                Assert(loadMore.Visibility != Visibility.Visible, "load-more hides at the end");
                var page2Count = server.NotebookEntryQueries.Count(q => q.Contains("page=2&"));
                Assert(page2Count == 1, "page2 is requested once despite queued clicks: " + page2Count);
            }
            finally { DisposeShell(main); }
        }

        // (b) page2 fails: entries/page/total stay at the page-one snapshot, error + retry same page.
        using (var server = new FakePracticeServer())
        {
            server.SeedNotebook(130);
            server.NotebookFailPages.Add(2);
            var (main, _) = CreateShell(server, teacher: false);
            try
            {
                NbOpenPageOne(main, 50, cardMode: true);
                var loadMore = NbField<Button>(main, "notebookLoadMore");
                ClickButton(loadMore);
                WaitUntil(() => NbBool(main, "notebookLoadMoreFailed") && !NbBool(main, "notebookLoadMoreInFlight"), 10000,
                    "failed page2 is surfaced");
                Assert(NbEntryList(main).Count == 50 && NbInt(main, "notebookPage") == 1 && NbInt(main, "notebookTotal") == 130 && NbBool(main, "notebookHasMore"),
                    "failure rolls entries/page/total/hasMore back to the previous state");
                Assert(loadMore.Visibility == Visibility.Visible && ((loadMore.Content as string) ?? "").Contains("重试"),
                    "a visible retry button stays available: " + loadMore.Content);
                Assert(((GetField(main, "notebookStatus") as string) ?? "").Contains("失败"),
                    "the page failure is visible in the status text");
                server.NotebookFailPages.Remove(2);
                ClickButton(loadMore);
                WaitUntil(() => NbEntryList(main).Count == 100 && !NbBool(main, "notebookLoadMoreFailed") && !NbBool(main, "notebookLoadMoreInFlight"), 10000,
                    "retry loads the same page2");
                var ids = NbEntryIds(main);
                Assert(NbInt(main, "notebookPage") == 2 && ids.Contains("nb-051") && ids.Contains("nb-100") && ids.Distinct().Count() == 100,
                    "retry fetched page2 instead of skipping to page3");
                Assert(server.NotebookEntryQueries.Count(q => q.Contains("page=2&")) >= 2, "page2 was retried");
            }
            finally { DisposeShell(main); }
        }

        // (c) stale page2 response arriving after a filter reset must not mix into the new list.
        using (var server = new FakePracticeServer())
        {
            server.SeedNotebook(130);
            server.NotebookPageGate = new ManualResetEventSlim(false);
            server.NotebookGatedPages.Add(2);
            var (main, _) = CreateShell(server, teacher: false);
            try
            {
                NbOpenPageOne(main, 50, cardMode: true);
                ClickButton(NbField<Button>(main, "notebookLoadMore"));
                WaitUntil(() => server.NotebookGatedPageArrivals > 0, 10000, "page2 request is in flight");
                var subjectBox = NbField<ComboBox>(main, "notebookSubject");
                subjectBox.SelectedItem = NbPick(subjectBox, "数学");
                WaitUntil(() => !NbBool(main, "notebookListRefreshing") && NbInt(main, "notebookPage") == 1 &&
                                NbEntryList(main).Count == 50 &&
                                NbEntryList(main).Cast<object>().All(e => NbValue(e, "Subject") == "数学"), 12000,
                    "filter reset commits the new math page1");
                server.NotebookPageGate.Set();
                Pump(700);
                var entries = NbEntryList(main).Cast<object>().ToList();
                Assert(entries.Count == 50 && entries.All(e => NbValue(e, "Subject") == "数学"),
                    "the late page2 response is dropped and cannot mix other subjects in");
                Assert(NbInt(main, "notebookPage") == 1 && NbInt(main, "notebookTotal") == 80 && NbBool(main, "notebookHasMore"),
                    "the reset list keeps its own page/total/hasMore");
                Assert(NbBool(main, "notebookLoadMoreInFlight") == false, "the invalidated append no longer blocks paging");
            }
            finally
            {
                server.NotebookPageGate?.Set();
                DisposeShell(main);
            }
        }
        Console.WriteLine("  PASS notebook #18 paging: single-flight queue / failure rollback+retry / stale reset isolation");
    }

    // Ledger #19: rename/delete immediately updates every loaded page + filter labels, keeps the
    // reading outline truthful, falls back from a deleted selected tag exactly once, and keeps
    // other active filters.
    private static void NotebookTagRenameDeleteChecks()
    {
        using var server = new FakePracticeServer();
        server.SeedNotebook(130);
        var (main, _) = CreateShell(server, teacher: false);
        try
        {
            ClickButton(main.NotebookButton);
            WaitUntil(() => server.NotebookOutlineQueries.Count >= 1 && NotebookCards(main).Count == 130, 12000, "reading view loads 130 cards");
            var loadMore = NbField<Button>(main, "notebookLoadMore");
            ClickButton(loadMore);
            WaitUntil(() => NbEntryList(main).Count == 100 && !NbBool(main, "notebookLoadMoreInFlight"), 10000, "entries page2 appended");
            Pump(400);
            ClickButton(loadMore);
            WaitUntil(() => NbEntryList(main).Count == 130 && !NbBool(main, "notebookLoadMoreInFlight"), 10000, "entries page3 appended");
            Pump(600);
            Assert(NotebookCards(main).Count == 130, "reading view is loaded before tag rename");

            // Expand the first card's extras so the reading outline's tag names are visible.
            var firstToggle = AllVisual<Button>(NotebookCards(main)[0]).FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == "NotebookExtrasToggle");
            Assert(firstToggle != null, "first reading card has an extras toggle");
            ClickButton(firstToggle!);
            Pump(300);
            Assert(VisualText(NotebookCards(main)[0]).Contains("重点"), "expanded extras show the original tag name");

            var rows = NbField<StackPanel>(main, "notebookTagRows");
            WaitUntil(() => rows.Children.Count >= 2, 5000, "tag manager rows built");
            var focusRow = rows.Children.OfType<WrapPanel>().FirstOrDefault(r => r.Children.OfType<TextBox>().Any(tb => tb.Text == "重点"));
            Assert(focusRow != null, "tag manager exposes 重点");
            var renameBox = focusRow!.Children.OfType<TextBox>().Single();
            renameBox.Text = "核心";
            ClickButton(focusRow.Children.OfType<Button>().Single(b => (b.Content as string) == "重命名"));
            WaitUntil(() => !NbBool(main, "notebookBusy") && server.NotebookTagNames().Contains("核心") &&
                            NotebookCards(main).Count > 0 && VisualText(NotebookCards(main)[0]).Contains("核心"), 15000,
                "rename reaches every loaded page, filters and the reading extras");
            var nonBusy = !NbBool(main, "notebookBusy");
            Assert(nonBusy, "rename flow finished");
            Assert(NbMetaTags(main).Any(t => t.Id == "tag-focus" && t.Name == "核心") && NbMetaTags(main).All(t => t.Name != "重点"),
                "notebookMeta.Tags carries the new name locally");
            var loaded = NbEntryList(main).Cast<object>().ToList();
            Assert(loaded.Count == 130, "all three pages stay loaded after the authoritative reload, got " + loaded.Count);
            var renamedEntries = loaded.Count(e => NbTagsOf(e).Any(t => t.Id == "tag-focus" && t.Name == "核心"));
            Assert(renamedEntries == 65, "every loaded entry that had 重点 now shows 核心: " + renamedEntries);
            Assert(loaded.All(e => NbTagsOf(e).All(t => t.Name != "重点")), "no loaded entry keeps the old tag name");
            var tagBox = NbField<ComboBox>(main, "notebookTagFilter");
            Assert(NbChoiceValues(tagBox).Contains("tag-focus") && NbChoiceLabels(tagBox).Contains("核心") && !NbChoiceLabels(tagBox).Contains("重点"),
                "tag filter choices are relabelled: " + string.Join(",", NbChoiceLabels(tagBox)));
            var readingText = VisualText(NotebookCards(main)[0]);
            Assert(readingText.Contains("核心") && !readingText.Contains("重点"),
                "expanded reading extras were refreshed and never repaint the stale outline: " + readingText.Replace("\n", "|"));
            // extras toggle must not resurrect the old outline after the local authority change.
            var again = AllVisual<Button>(NotebookCards(main)[0]).First(b => AutomationProperties.GetAutomationId(b) == "NotebookExtrasToggle");
            ClickButton(again);
            Pump(150);
            ClickButton(AllVisual<Button>(NotebookCards(main)[0]).First(b => AutomationProperties.GetAutomationId(b) == "NotebookExtrasToggle"));
            Pump(200);
            Assert(!VisualText(NotebookCards(main)[0]).Contains("重点"), "replaying the extras toggle never shows the old tag name");

            // Active filters: subject 数学 AND tag 易错 (27 matching entries).
            var subjectBox = NbField<ComboBox>(main, "notebookSubject");
            subjectBox.SelectedItem = NbPick(subjectBox, "数学");
            WaitUntil(() => !NbBool(main, "notebookListRefreshing") && NbInt(main, "notebookPage") == 1 && NbEntryList(main).Count == 50 &&
                            NbEntryList(main).Cast<object>().All(e => NbValue(e, "Subject") == "数学"), 12000, "subject filter applies");
            tagBox.SelectedItem = NbPick(tagBox, "tag-easy");
            WaitUntil(() => !NbBool(main, "notebookListRefreshing") && NbEntryList(main).Count == 27 && NbInt(main, "notebookTotal") == 27, 12000,
                "subject + tag filter applies (27 entries)");
            Pump(900);

            int MetaCount() => server.Log.Count(l => l.StartsWith("GET /studio/notebook/meta", StringComparison.Ordinal));
            int EntryCount() => server.Log.Count(l => l.StartsWith("GET /studio/notebook/entries", StringComparison.Ordinal));
            int OutlineCount() => server.NotebookOutlineQueries.Count;
            var metaBefore = MetaCount();
            var entryBefore = EntryCount();
            var outlineBefore = OutlineCount();

            rows = NbField<StackPanel>(main, "notebookTagRows");
            var easyRow = rows.Children.OfType<WrapPanel>().FirstOrDefault(r => r.Children.OfType<TextBox>().Any(tb => tb.Text == "易错"));
            Assert(easyRow != null, "tag manager exposes 易错 before delete");
            var answers = AnswerDeleteDialog("删除标签");
            ClickButton(easyRow!.Children.OfType<Button>().Single(b => (b.Content as string) == "删除"));
            WaitUntil(() => !NbBool(main, "notebookBusy") && server.NotebookTagNames().All(n => n != "易错") &&
                            NbChoiceValue(tagBox) == "all-tags" && NbChoiceValue(subjectBox) == "数学" &&
                            !NbBool(main, "notebookListRefreshing") &&
                            NbEntriesEqualToMathWithoutEasy(main), 15000,
                "deleting the selected tag falls back to all tags, keeps 数学, and reloads the list");
            answers.Join(3000);
            Pump(700);
            Assert(NbChoiceValue(tagBox) == "all-tags", "deleted selected tag falls back to 全部标签: " + NbChoiceValue(tagBox));
            Assert(NbChoiceValue(subjectBox) == "数学", "the other active filter (subject) is preserved");
            Assert(NbInt(main, "notebookTotal") == 80 && NbInt(main, "notebookPage") == 1 && NbEntryList(main).Count == 50,
                "list is reloaded under the preserved filter instead of querying the deleted tag (total 80, 50 loaded)");
            Assert(NbMetaTags(main).All(t => t.Id != "tag-easy" && t.Name != "易错"), "meta tags drop the deleted tag");
            Assert(NbEntryList(main).Cast<object>().All(e => NbTagsOf(e).All(t => t.Id != "tag-easy" && t.Name != "易错")),
                "every loaded entry drops the deleted tag");
            Assert(!NbChoiceLabels(tagBox).Contains("易错") && !NbChoiceValues(tagBox).Any(v => v == "tag-easy"),
                "tag filter choices drop the deleted tag: " + string.Join(",", NbChoiceLabels(tagBox)));
            Assert(NotebookCards(main).Count == 80 && NotebookCards(main).All(c => !VisualText(c).Contains("易错")),
                "reading cards under 数学 no longer contain 易错");
            Assert(MetaCount() - metaBefore == 1, "exactly one meta reload after delete, got " + (MetaCount() - metaBefore));
            Assert(EntryCount() - entryBefore == 1, "exactly one entries reload after delete, got " + (EntryCount() - entryBefore));
            Assert(OutlineCount() - outlineBefore == 1, "exactly one awaited outline reload after delete, got " + (OutlineCount() - outlineBefore));
        }
        finally { DisposeShell(main); }
        Console.WriteLine("  PASS notebook #19 tag rename/delete: loaded pages + labels + reading outline, single reload, filter fallback");
    }

    private static bool NbEntriesEqualToMathWithoutEasy(MainWindow main)
    {
        IList entries = NbEntryList(main);
        return entries.Count > 0 && entries.Cast<object>().All(e =>
            NbValue(e, "Subject") == "数学" && NbTagsOf(e).All(t => t.Id != "tag-easy" && t.Name != "易错"));
    }

    // Global-navigation hook: answers the three-way leave prompt from the dispatcher while the
    // hook is blocked in its modal loop, then returns the hook's navigation decision.
    private static bool NbInvokeLeaveHook(MainWindow main, string buttonProperty)
    {
        var method = typeof(MainWindow).GetMethod("TryPrepareNotebookLeaveAsync", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                     ?? throw new Exception("TryPrepareNotebookLeaveAsync hook missing");
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        var clicked = false;
        timer.Tick += (_, _) =>
        {
            if (clicked) return;
            var dialog = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.GetType().Name == "NotebookLeavePromptWindow" && w.IsVisible);
            if (dialog == null) return;
            var button = dialog.GetType().GetProperty(buttonProperty)?.GetValue(dialog) as Button;
            if (button == null) return;
            clicked = true;
            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        };
        timer.Start();
        try
        {
            var task = (Task)method.Invoke(main, null)!;
            WaitUntil(() => task.IsCompleted, 8000, "notebook leave hook completes after its prompt is answered");
            Assert(clicked, "global leave prompt was shown and answered");
            return (bool)(task.GetType().GetProperty("Result")?.GetValue(task) ?? false);
        }
        finally { timer.Stop(); }
    }

    // Ledger #20/#23: draft survives navigation and rebuilds, live metadata sync, save failure
    // keeps input and retries, cancel is locked during save, a save finishing after navigation
    // still clears the draft and updates the list, plus explicit discard and the compact layout.
    private static void NotebookDraftRetentionAndSaveChecks()
    {
        using var server = new FakePracticeServer();
        server.SeedNotebook(3);
        var (main, _) = CreateShell(server, teacher: false);
        var host = NbHost(main);
        try
        {
            NbOpenPageOne(main, 3, cardMode: true);
            var cards = NbField<StackPanel>(main, "notebookCards");
            NbClickEditFor(main, "nb-001");
            WaitUntil(() => GetField(main, "notebookEditState") != null, 5000, "inline edit opens");
            var content = NbField<TextBox>(main, "studyNoteEditContent");
            var subject = NbField<TextBox>(main, "studyNoteEditSubject");
            var topic = NbField<TextBox>(main, "studyNoteEditTopic");
            var note = NbField<TextBox>(main, "studyNoteEditNote");
            var mastery = NbField<ComboBox>(main, "studyNoteEditMastery");
            var checks = NbField<WrapPanel>(main, "studyNoteEditTags");
            content.Text = "草稿正文（未保存）";
            subject.Text = "数学草稿";
            topic.Text = "函数草稿";
            note.Text = "草稿备注";
            mastery.SelectedItem = NbPick(mastery, "fuzzy");
            var firstCheck = checks.Children.OfType<CheckBox>().First();
            Assert(firstCheck.IsChecked == true, "entry nb-001 starts with tag 重点 checked");
            firstCheck.IsChecked = false;
            var pending = GetField(main, "notebookEditState")!;
            Assert(NbValue(pending, "Content") == "草稿正文（未保存）" && NbValue(pending, "Subject") == "数学草稿" &&
                   NbValue(pending, "Topic") == "函数草稿" && NbValue(pending, "Note") == "草稿备注" && NbValue(pending, "Mastery") == "fuzzy",
                "content/subject/topic/note/mastery are mirrored live into the pending snapshot");
            Assert((GetField(pending, "TagIds") as IEnumerable)?.Cast<string>().Contains("tag-focus") == false,
                "tagIds are mirrored live into the pending snapshot");
            Assert((bool)(GetProp(main, "NotebookHasUnsavedEdit") ?? false) && (bool)(GetProp(main, "NotebookHasPendingEdit") ?? false),
                "dirty/pending properties report the draft");

            // Navigate away via the notebook back button, then reopen: the draft is restored.
            ClickButton(AllVisual<Button>(host).First(b => (b.Content as string)?.Contains("返回对话") == true));
            Assert(host.Visibility != Visibility.Visible, "back leaves the notebook page");
            Assert(GetField(main, "notebookEditState") != null && (bool)(GetProp(main, "NotebookHasUnsavedEdit") ?? false),
                "leaving the notebook keeps the dirty draft");
            ClickButton(main.NotebookButton);
            WaitUntil(() => host.Visibility == Visibility.Visible && !NbBool(main, "notebookListRefreshing"), 10000, "reopened notebook refresh finishes");
            Pump(250);
            content = NbField<TextBox>(main, "studyNoteEditContent");
            Assert(content.Text == "草稿正文（未保存）" && NbField<TextBox>(main, "studyNoteEditSubject").Text == "数学草稿" &&
                   NbField<TextBox>(main, "studyNoteEditTopic").Text == "函数草稿" && NbField<TextBox>(main, "studyNoteEditNote").Text == "草稿备注",
                "the edit card is rebuilt from the retained snapshot after reopen");
            Assert(NbPick(NbField<ComboBox>(main, "studyNoteEditMastery"), "fuzzy") != null &&
                   NbChoiceValue(NbField<ComboBox>(main, "studyNoteEditMastery")) == "fuzzy", "mastery selection is restored");
            Assert(NbField<WrapPanel>(main, "studyNoteEditTags").Children.OfType<CheckBox>().First().IsChecked == false,
                "tag checkbox selection is restored");
            var indicator = NbField<TextBlock>(main, "notebookDraftText");
            Assert(NbField<StackPanel>(main, "notebookDraftBar").Visibility == Visibility.Visible && indicator.Text.Contains("未保存"),
                "a clear dirty indicator is visible after reopen: " + indicator.Text);

            // Save fails once: input + error retained, retry uses the same snapshot.
            server.NotebookEntryPatchFailuresRemaining = 1;
            var requestsBefore = server.NotebookEntryPatchRequests;
            ClickButton(NbField<Button>(main, "studyNoteEditSave"));
            WaitUntil(() => !NbBool(main, "notebookSaveInFlight") && !NbBool(main, "notebookBusy"), 10000, "failed save settles");
            var afterFailure = GetField(main, "notebookEditState");
            Assert(afterFailure != null && NbValue(afterFailure, "Content") == "草稿正文（未保存）" && NbValue(afterFailure, "Note") == "草稿备注",
                "failed save keeps the edited snapshot");
            Assert(NbField<TextBox>(main, "studyNoteEditContent").Text == "草稿正文（未保存）", "failed save keeps the inputs in place");
            var editError = NbField<TextBlock>(main, "studyNoteEditError");
            Assert(editError.Text.Contains("保存失败") && editError.Text.Contains("输入已保留"), "visible save error: " + editError.Text);
            Assert(NbField<Button>(main, "studyNoteEditSave").IsEnabled && NbField<Button>(main, "studyNoteEditCancel").IsEnabled,
                "retry/cancel are enabled after failure");
            Assert(server.NotebookEntryPatchRequests == requestsBefore + 1 && server.NotebookEntryPatchApplied == 0, "exactly one failed PATCH");
            ClickButton(NbField<Button>(main, "studyNoteEditSave"));
            WaitUntil(() => GetField(main, "notebookEditState") == null && !NbBool(main, "notebookBusy") &&
                            !NbBool(main, "notebookListRefreshing") && server.NotebookEntryPatchApplied == 1 &&
                            NbEntryList(main).Cast<object>().Any(e => NbValue(e, "Id") == "nb-001" && NbValue(e, "Note") == "草稿备注"), 15000,
                "retry persists the same draft and refreshes the list");
            Pump(250);
            var savedEntry = NbEntryList(main).Cast<object>().First(e => NbValue(e, "Id") == "nb-001");
            var savedTags = NbTagsOf(savedEntry);
            Assert(NbValue(savedEntry, "Subject") == "数学草稿" && NbValue(savedEntry, "Topic") == "函数草稿" &&
                   NbValue(savedEntry, "Mastery") == "fuzzy" && NbValue(savedEntry, "Note") == "草稿备注" &&
                   savedTags.Count == 1 && savedTags[0].Id == "tag-easy",
                "the server-authoritative saved entry is applied to the list");
            Assert(NbField<StackPanel>(main, "notebookDraftBar").Visibility != Visibility.Visible, "the draft bar hides after a successful save");

            // Save in flight: cancel is locked; navigating away and back keeps the draft/save; the
            // completion is NOT dropped by the page epoch and refreshes the list after reopening.
            Pump(300);
            NbClickEditFor(main, "nb-001");
            WaitUntil(() => GetField(main, "notebookEditState") != null, 5000, "second edit opens");
            NbField<TextBox>(main, "studyNoteEditContent").Text = "导航期间保存的正文";
            Assert(NbValue(GetField(main, "notebookEditState"), "Content") == "导航期间保存的正文",
                "second edit content is live-synced before save");
            server.NotebookSaveGate = new ManualResetEventSlim(false);
            var arrivalsBefore = server.NotebookSaveArrivals;
            ClickButton(NbField<Button>(main, "studyNoteEditSave"));
            WaitUntil(() => server.NotebookSaveArrivals > arrivalsBefore, 8000, "save request is held on the wire");
            Assert((bool)(GetProp(main, "NotebookSaveInFlight") ?? false), "save is reported as in flight");
            var cancelButton = NbField<Button>(main, "studyNoteEditCancel");
            var saveButton = NbField<Button>(main, "studyNoteEditSave");
            Assert(!cancelButton.IsEnabled && !saveButton.IsEnabled && !NbField<Button>(main, "notebookDraftDiscard").IsEnabled,
                "cancel/save/discard are disabled while saving");
            ClickButton(cancelButton);
            Assert(GetField(main, "notebookEditState") != null, "a cancel click during save cannot drop the draft");
            ClickButton(AllVisual<Button>(host).First(b => (b.Content as string)?.Contains("返回对话") == true));
            Assert(host.Visibility != Visibility.Visible, "navigate away during save");
            Assert(GetField(main, "notebookEditState") != null && (bool)(GetProp(main, "NotebookSaveInFlight") ?? false),
                "navigation during save keeps both draft and in-flight save");
            ClickButton(main.NotebookButton);
            WaitUntil(() => host.Visibility == Visibility.Visible && !NbBool(main, "notebookListRefreshing"), 10000, "reopen during save refreshes");
            Pump(250);
            Assert(NbField<TextBox>(main, "studyNoteEditContent").Text == "导航期间保存的正文", "the saving draft is restored on reopen");
            Assert(!NbField<Button>(main, "studyNoteEditSave").IsEnabled && !NbField<Button>(main, "studyNoteEditCancel").IsEnabled,
                "rebuilt edit card stays locked while the save is still in flight");
            server.NotebookSaveGate.Set();
            try
            {
                WaitUntil(() => GetField(main, "notebookEditState") == null && !(bool)(GetProp(main, "NotebookSaveInFlight") ?? false) &&
                                !NbBool(main, "notebookBusy") && !NbBool(main, "notebookListRefreshing") &&
                                server.NotebookEntryPatchApplied == 2 &&
                                NbEntryList(main).Cast<object>().Any(e => NbValue(e, "Id") == "nb-001" && NbValue(e, "Note") == "草稿备注" &&
                                                                         NbValue(e, "PlainText") == "导航期间保存的正文"), 15000,
                    "save completion after navigation clears the draft and updates the list");
            }
            catch (Exception ex)
            {
                var first = NbEntryList(main).Cast<object>().FirstOrDefault(e => NbValue(e, "Id") == "nb-001");
                throw new Exception(ex.Message + " | editState=" + (GetField(main, "notebookEditState") != null) +
                    " inFlight=" + GetField(main, "notebookSaveInFlight") + " busy=" + GetField(main, "notebookBusy") +
                    " refreshing=" + GetField(main, "notebookListRefreshing") + " applied=" + server.NotebookEntryPatchApplied +
                    " entries=" + NbEntryList(main).Count + " text=" + NbValue(first, "PlainText") + " note=" + NbValue(first, "Note") +
                    " status=" + GetField(main, "notebookStatus") +
                    " lastBody=" + (server.NotebookEntryPatchBodies.LastOrDefault() ?? "").Replace("\n", " "));
            }
            Pump(250);
            Assert(NbValue(NbEntryList(main).Cast<object>().First(e => NbValue(e, "Id") == "nb-001"), "PlainText") == "导航期间保存的正文",
                "the navigated-away save is authoritative on return");

            // Explicit discard from the draft bar: clears without a PATCH.
            NbClickEditFor(main, "nb-001");
            WaitUntil(() => GetField(main, "notebookEditState") != null, 5000, "third edit opens");
            NbField<TextBox>(main, "studyNoteEditContent").Text = "要放弃的修改";
            Assert((bool)(GetProp(main, "NotebookHasUnsavedEdit") ?? false), "draft is dirty before discard");
            // Global navigation hook: choosing Continue editing refuses navigation and keeps the draft.
            Assert(!NbInvokeLeaveHook(main, "ContinueButton"), "Continue editing makes TryPrepareNotebookLeaveAsync return false");
            Assert(GetField(main, "notebookEditState") != null, "Continue editing retains the pending draft");
            Assert(NbField<TextBox>(main, "studyNoteEditContent").Text == "要放弃的修改", "Continue editing keeps the typed content");
            var requestsAtDiscard = server.NotebookEntryPatchRequests;
            ClickId(main, "NotebookDraftDiscard");
            Assert(GetField(main, "notebookEditState") == null && (bool)(GetProp(main, "NotebookHasUnsavedEdit") ?? true) == false,
                "explicit discard clears the pending draft");
            Assert(server.NotebookEntryPatchRequests == requestsAtDiscard, "discard writes nothing");
        }
        finally
        {
            server.NotebookSaveGate?.Set();
            DisposeShell(main);
        }
        Console.WriteLine("  PASS notebook #20/#23 draft retention: live snapshot / reopen restore / save failure+retry / navigate-during-save / explicit discard");
    }

    private static void NotebookReadingCompactLayoutChecks()
    {
        using var server = new FakePracticeServer();
        server.SeedNotebook(5);
        var (main, _) = CreateShell(server, teacher: false);
        try
        {
            ClickButton(main.NotebookButton);
            WaitUntil(() => NotebookCards(main).Count == 5 && server.NotebookOutlineQueries.Count >= 1, 12000, "reading view loads five cards");
            Pump(350);
            var grid = NbField<Grid>(main, "notebookReadingGrid");
            var dir = NbField<Border>(main, "notebookReadingDirectoryHost");
            Assert(dir.Visibility == Visibility.Visible, "at wide width the directory is visible");
            grid.Width = 300;
            main.UpdateLayout();
            Pump(300);
            Assert(grid.ActualWidth is > 0 and <= 320, "reading grid constrained to ~300 DIP: " + grid.ActualWidth);
            Assert(dir.Visibility == Visibility.Collapsed, "compact width auto-collapses the fixed 238-DIP directory");
            var toggle = NbField<Button>(main, "notebookDirectoryToggleButton");
            Assert(toggle.Visibility == Visibility.Visible && toggle.IsEnabled && (toggle.Content as string) == "展开目录",
                "the directory toggle stays visible/usable at compact width");
            Assert(NotebookCards(main).Count == 5 && NbField<ScrollViewer>(main, "notebookReadingScroll").ActualWidth > 100,
                "the reading body keeps real width at compact width");
            ClickButton(toggle);
            Pump(200);
            Assert(dir.Visibility == Visibility.Visible && (toggle.Content as string) == "收起目录", "compact view can still expand the directory");
            var column = grid.ColumnDefinitions[0];
            Assert(grid.ActualWidth - column.ActualWidth >= 100, "expanded compact directory still leaves body room: " + column.ActualWidth + "/" + grid.ActualWidth);
            ClickButton(toggle);
            Pump(150);
            Assert(dir.Visibility == Visibility.Collapsed, "compact directory collapses again");
            grid.Width = double.NaN;
            main.UpdateLayout();
            Pump(300);
            Assert(dir.Visibility == Visibility.Visible, "returning to a wide width restores the directory");
            Assert(NotebookCards(main).Count == 5, "the reading list is intact after resizing");
        }
        finally { DisposeShell(main); }
        Console.WriteLine("  PASS notebook #23 compact reading layout: auto-collapse directory at ~300 DIP + expandable toggle");
    }
}
