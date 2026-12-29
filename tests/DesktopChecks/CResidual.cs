using System.Collections;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using FinEduApp;

namespace DesktopChecks;

// C-stage residual checks. Everything here drives the real MainWindow against a loopback fake API
// and synthetic entries. No user data, external network, clipboard or system dialogs are touched.
internal static partial class Program
{
    private static void WaitTask(Task task, string what)
    {
        for (var i = 0; i < 1500 && !task.IsCompleted; i++) Pump(10);
        if (!task.IsCompleted) throw new TimeoutException(what + " timed out");
        task.GetAwaiter().GetResult();
    }

    private static IList StartIsolatedHistory(UiSession s)
    {
        var main = s.Main;
        var epoch = (int)GetField(main, "chatHistoryEpoch")!;
        SetField(main, "chatHistoryEpoch", epoch + 1);
        SetField(main, "chatHistoryLoadedKey", null);
        SetField(main, "chatHistoryLoading", false);
        SetField(main, "taskSidebarPendingOwner", "");
        ((IList)GetField(main, "entries")!).Clear();
        ((IList)GetField(main, "taskSidebarPendingSessions")!).Clear();
        var links = GetField(main, "chatEntryLinks")!;
        links.GetType().GetMethod("Clear")!.Invoke(links, null);
        var method = typeof(MainWindow).GetMethod("ChatEnsureHistoryLoadedAsync", AnyInstance)
                     ?? throw new Exception("history loader missing");
        var task = (Task)method.Invoke(main, null)!;
        WaitTask(task, "isolated sidebar history");
        Pump(80);
        return (IList)GetField(main, "entries")!;
    }

    private static IList NoteEntries(UiSession s) => (IList)GetField(s.Main, "notebookEntries")!;
    private static StackPanel NoteCards(UiSession s) => (StackPanel)GetField(s.Main, "notebookCards")!;
    private static string NoteStatus(UiSession s) => (string)GetField(s.Main, "notebookStatus")!;

    // Round2's 4B reading layout is the default notebook view (plain-text reading cards built from
    // /round2/refs/notebook/outline). These legacy checks exercise the original card editor
    // (markdown excerpt, masking, quick mastery, inline edit); select the built-in 卡片编辑 view
    // toggle that production keeps for that workflow instead of weakening the checks.
    private static void SwitchNotebookToCardEditing(MainWindow main)
    {
        var toggle = GetField(main, "notebookReadingModeButton") as Button;
        Assert(toggle != null, "notebook view toggle missing");
        if (toggle!.Content?.ToString() == "卡片编辑")
        {
            Click(toggle);
            WaitFor(() => GetField(main, "notebookReadingMode") is false, "notebook did not switch to the built-in card editing view");
            Pump(120);
        }
        Assert(toggle.Content?.ToString() == "目录阅读", "card editing view must offer the way back to the reading layout");
    }

    private static string PhaseLinkSession(MainWindow main, object entry)
    {
        var links = GetField(main, "chatEntryLinks")!;
        var args = new object?[] { entry, null };
        var found = (bool)links.GetType().GetMethod("TryGetValue")!.Invoke(links, args)!;
        if (!found || args[1] == null) throw new Exception("entry has no session link");
        return (string)GetField(args[1]!, "SessionId")!;
    }

    private static void OpenNotebook(UiSession s, int expected)
    {
        var button = (Button)s.Main.FindName("NotebookButton")!;
        Click(button);
        WaitFor(() => ((FrameworkElement)s.Main.FindName("NotebookHost")!).Visibility == Visibility.Visible &&
                      NoteEntries(s).Count == expected && !(bool)GetField(s.Main, "notebookBusy")! && NoteCards(s).Children.Count == expected,
            $"embedded notebook did not load {expected} fixture entries (status: {NoteStatus(s)})");
        SwitchNotebookToCardEditing(s.Main);
        s.Main.UpdateLayout();
    }

    private static Button NoteCardButton(UiSession s, int card, string text) =>
        Descendants<Button>((DependencyObject)NoteCards(s).Children[card]).Single(b => b.Content?.ToString() == text);

    // Duplicate titles must remain two independent entries keyed by session id; paging remains usable.
    private static void SidebarDuplicatesAndLoadMore()
    {
        using var server = new FakeStudio { SessionCount = 125 };
        using var s = new UiSession(false);
        s.UseServer(server);
        var entries = StartIsolatedHistory(s);
        Assert(entries.Count == 100 && server.SessionCount == 125,
            "first history page group must hydrate at most 100 entries, not all 125");
        var first = entries[0]!;
        var second = entries[1]!;
        Assert(!ReferenceEquals(first, second) &&
               (string)GetProp(first, "SidebarTitle")! == (string)GetProp(second, "SidebarTitle")!,
            "duplicate historical titles must remain separate hydrated entry objects");
        var firstSession = PhaseLinkSession(s.Main, first);
        var secondSession = PhaseLinkSession(s.Main, second);
        Assert(firstSession != secondSession && firstSession.StartsWith("sess-") && secondSession.StartsWith("sess-"),
            "same-title conversations must stay distinct by real session id");

        var history = (ListBox)s.Main.FindName("History")!;
        history.SelectedItem = second;
        Pump(100);
        Assert(ReferenceEquals(history.SelectedItem, second), "selecting the second duplicate-title entry must keep exact identity");

        var loadMore = (Button)s.Main.FindName("TaskSidebarLoadMoreButton")!;
        Assert(loadMore.Visibility == Visibility.Visible && ((string)loadMore.Content!).Contains("还有 25 条"),
            "sidebar must advertise exactly the remaining 25 conversations");
        Click(loadMore);
        WaitFor(() => entries.Count == 125 && !(bool)GetField(s.Main, "notebookBusy")!, "loading conversations beyond 100 did not reach 125");
        Pump(120);
        Assert(((IList)GetField(s.Main, "taskSidebarPendingSessions")!).Count == 0 && loadMore.Visibility != Visibility.Visible,
            "after paging all 125 conversations the load-more action must be hidden with no pending items");
        Assert(entries.Cast<object>().Select(e => PhaseLinkSession(s.Main, e)).Distinct().Count() == 125,
            "paged sidebar must contain 125 distinct session ids without replacement or duplication");
        Assert(ReferenceEquals(history.SelectedItem, second), "loading older pages must keep the selected duplicate-title conversation");
    }

    // Notebook pagination, local duplicate-name rejection and successful inline new tag.
    private static void NotebookPaginationAndDuplicateTags()
    {
        using var server = new FakeStudio { NotebookPageCount = 125 };
        using var s = new UiSession(false);
        s.UseServer(server);
        OpenNotebook(s, 50);
        var cards = NoteCards(s);
        WaitFor(() => Descendants<MarkdownView>((DependencyObject)cards.Children[0]!).Any(v => Descendants<FlowDocumentScrollViewer>(v).Any(d => ContentText(d).Contains("整理本第 001 条", StringComparison.Ordinal))),
            "first notebook page must show its first entry");
        var loadMore = (Button)GetField(s.Main, "notebookLoadMore")!;
        Assert(loadMore.Visibility == Visibility.Visible && (int)GetField(s.Main, "notebookTotal")! == 125,
            "notebook must expose load-more for 125 entries after page one");
        Click(loadMore);
        WaitFor(() => NoteEntries(s).Count == 100 && !(bool)GetField(s.Main, "notebookBusy")!, "notebook second page did not append to 100");
        Assert(loadMore.Visibility == Visibility.Visible, "notebook load-more must stay visible while the third page remains");
        Click(loadMore);
        WaitFor(() => NoteEntries(s).Count == 125 && !(bool)GetField(s.Main, "notebookBusy")!, "notebook third page did not append to 125");
        Assert(loadMore.Visibility != Visibility.Visible &&
               server.Requests().Count(r => r.Method == "GET" && r.Path.Contains("/studio/notebook/entries?", StringComparison.Ordinal) && r.Path.Contains("pageSize=50", StringComparison.Ordinal)) >= 3 &&
               server.Requests().Any(r => r.Path.Contains("page=2&", StringComparison.Ordinal)) &&
               server.Requests().Any(r => r.Path.Contains("page=3&", StringComparison.Ordinal)),
            "notebook must load three distinct 50-entry pages and hide load-more at the end");
        Assert(NoteEntries(s).Cast<object>().Select(e => (string)GetProp(e, "Id")!).Distinct().Count() == 125,
            "paged notebook entries must stay distinct");

        var rows = (StackPanel)GetField(s.Main, "notebookTagRows")!;
        WaitFor(() => rows.Children.Count >= 2, "tag manager rows were not built from metadata");
        var firstRow = (WrapPanel)rows.Children[0];
        var renameBox = firstRow.Children.OfType<TextBox>().Single();
        var rename = firstRow.Children.OfType<Button>().Single(b => b.Content?.ToString() == "重命名");
        renameBox.Text = "易错";
        Click(rename);
        WaitFor(() => !(bool)GetField(s.Main, "notebookBusy")! && NoteStatus(s).Contains("重命名失败", StringComparison.Ordinal),
            "duplicate tag rename must show a failure, not claim success");
        var renameRequest = server.Requests().LastOrDefault(r => r.Method == "PATCH" && r.Path.EndsWith("/studio/notebook/tags/tag-1", StringComparison.Ordinal));
        Assert(renameRequest != null && JsonDocument.Parse(renameRequest.Body).RootElement.GetProperty("name").GetString() == "易错",
            "duplicate tag rename must go to the local API for rejection");
        Assert(((TextBox)firstRow.Children[0]).Text == "易错" && rows.Children.Count == 2,
            "failed rename must not create or silently replace another tag");

        var tagBody = (StackPanel)rows.Parent!;
        var newRow = tagBody.Children.OfType<StackPanel>().First();
        var newBox = newRow.Children.OfType<TextBox>().Single();
        var add = newRow.Children.OfType<Button>().Single(b => b.Content?.ToString() == "新建标签");
        newBox.Text = "方法";
        Click(add);
        WaitFor(() => !(bool)GetField(s.Main, "notebookBusy")! && NoteStatus(s).Contains("新建标签失败", StringComparison.Ordinal),
            "duplicate tag creation must be rejected with visible feedback");
        Assert(rows.Children.Count == 2, "rejected duplicate tag must not appear in the manager");

        newBox.Text = "错题本";
        Click(add);
        WaitFor(() => !(bool)GetField(s.Main, "notebookBusy")! && NoteStatus(s).Contains("已新建标签", StringComparison.Ordinal) && rows.Children.Count == 3,
            "valid new tag was not created and refreshed in the inline manager");
        var createRequest = server.Requests().LastOrDefault(r => r.Method == "POST" && r.Path.EndsWith("/studio/notebook/tags", StringComparison.Ordinal));
        Assert(createRequest != null && JsonDocument.Parse(createRequest.Body).RootElement.GetProperty("name").GetString() == "错题本",
            "valid new tag must use the local notebook tag endpoint");
    }

    // Confirm an inline edit, destroy/reopen the isolated window, and read the same fake account state again.
    private static void NotebookRestartReadback()
    {
        using var server = new FakeStudio();
        using (var s = new UiSession(false))
        {
            s.UseServer(server);
            OpenNotebook(s, 2);
            Click(NoteCardButton(s, 0, "编辑"));
            WaitFor(() => GetField(s.Main, "notebookEditState") != null, "inline editor did not open for restart test");
            ((TextBox)GetField(s.Main, "studyNoteEditContent")!).Text = "重启后仍只读到这一句。";
            ((TextBox)GetField(s.Main, "studyNoteEditNote")!).Text = "重启读回备注";
            ((TextBox)GetField(s.Main, "studyNoteEditSubject")!).Text = "物理";
            ((TextBox)GetField(s.Main, "studyNoteEditTopic")!).Text = "动量守恒";
            var mastery = (ComboBox)GetField(s.Main, "studyNoteEditMastery")!;
            mastery.SelectedItem = mastery.Items.Cast<object>().Single(x => x.ToString() == "模糊");
            var tags = (Panel)GetField(s.Main, "studyNoteEditTags")!;
            var extra = tags.Children.OfType<CheckBox>().Single(x => x.Content?.ToString() == "易错");
            extra.IsChecked = true;
            var patchCount = server.Requests().Count(r => r.Method == "PATCH" && r.Path.EndsWith("/entries/note-1", StringComparison.Ordinal));
            Click((Button)GetField(s.Main, "studyNoteEditSave")!);
            WaitFor(() => !(bool)GetField(s.Main, "notebookBusy")! && GetField(s.Main, "notebookEditState") == null &&
                           server.NoteContent == "重启后仍只读到这一句。" && NoteCards(s).Children.Count == 2, "confirmed inline edit did not finish before restart");
            Assert(server.NoteRemark == "重启读回备注" && server.NoteSubject == "物理" && server.NoteTopic == "动量守恒" && server.NoteMastery == "fuzzy",
                "confirmed inline edit must persist all edited metadata through the notebook API");
            Assert(server.Requests().Count(r => r.Method == "PATCH" && r.Path.EndsWith("/entries/note-1", StringComparison.Ordinal)) == patchCount + 1,
                "confirming one edit must issue exactly one update");
            var payload = server.Requests().Last(r => r.Method == "PATCH" && r.Path.EndsWith("/entries/note-1", StringComparison.Ordinal)).Body;
            using var doc = System.Text.Json.JsonDocument.Parse(payload);
            var ids = doc.RootElement.GetProperty("tags").EnumerateArray().Select(x => x.GetString()).ToHashSet();
            Assert(ids.Contains("tag-1") && ids.Contains("tag-2") && doc.RootElement.GetProperty("mastery").GetString() == "fuzzy",
                "confirmed edit payload must include both selected tag ids and the chosen mastery");
            Assert(Descendants<TextBlock>(NoteCards(s).Children[0]!).Any(t => t.Text.Contains("重启读回备注", StringComparison.Ordinal)),
                "edited note must render immediately after confirmed save");
        }

        using var reopened = new UiSession(false);
        reopened.UseServer(server);
        OpenNotebook(reopened, 2);
        var card = NoteCards(reopened).Children[0]!;
        WaitFor(() => Descendants<TextBlock>(card).Any(t => t.Text.Contains("重启读回备注", StringComparison.Ordinal)) &&
                      Descendants<MarkdownView>(card).Any(v => Descendants<FlowDocumentScrollViewer>(v).Any(d => ContentText(d).Contains("重启后仍只读到这一句。", StringComparison.Ordinal))),
            "reopened isolated window did not read back saved excerpt and note");
        var texts = Descendants<TextBlock>(card).Select(t => t.Text).ToList();
        Assert(texts.Any(t => t == "物理 · 动量守恒") && texts.Any(t => t == "掌握：模糊") &&
               texts.Any(t => t.StartsWith("标签：", StringComparison.Ordinal) && t.Contains("方法") && t.Contains("易错")),
            "reopened notebook card must read back subject, topic, mastery and both tags");
        Assert(server.Requests().Count(r => r.Method == "PATCH" || r.Method == "DELETE") == 1,
            "reopening for readback must not issue extra writes");
    }

    // A valid source opens the exact original turn; a stale source reports invalidity and never opens another turn.
    private static void NotebookSourceJumpAndInvalidation()
    {
        using (var server = new FakeStudio { SessionCount = 3, SourceMode = "valid" })
        using (var s = new UiSession(false))
        {
            s.UseServer(server);
            var entries = StartIsolatedHistory(s);
            Assert(entries.Count == 3, "valid-source fixture must load three ordinary conversations first");
            OpenNotebook(s, 2);
            Click(NoteCardButton(s, 0, "回到原对话这一轮"));
            var history = (ListBox)s.Main.FindName("History")!;
            WaitFor(() =>
            {
                var selected = history.SelectedItem;
                if (selected == null) return false;
                if (PhaseLinkSession(s.Main, selected) != "sess-source") return false;
                var messages = ((IEnumerable)GetProp(selected, "Messages")!).Cast<object>().ToList();
                return messages.Any(m => (string)GetProp(m, "TurnId")! == "turn-source-answer" && (bool)GetProp(m, "IsLocated")!);
            }, "valid notebook source did not select and locate the exact original answer turn");
            Assert(((FrameworkElement)s.Main.FindName("NotebookHost")!).Visibility != Visibility.Visible,
                "valid source jump must return from the notebook to the original chat in MainWindow");
            Assert(server.Requests().Any(r => r.Method == "GET" && r.Path.EndsWith("/studio/sessions/sess-source", StringComparison.Ordinal)),
                "source jump must load the real source session through the local API when it is not in the sidebar yet");
            var located = ((IEnumerable)GetProp(history.SelectedItem!, "Messages")!).Cast<object>().ToList();
            var sourceAnswer = located.Single(m => (string)GetProp(m, "TurnId")! == "turn-source-answer" && (string)GetProp(m, "Role")! == "assistant");
            var highlighted = located.Where(m => (bool)GetProp(m, "IsLocated")!).ToList();
            Assert(highlighted.Count == 1 && ReferenceEquals(highlighted[0], sourceAnswer),
                "only the exact source turn's answer may be highlighted; another turn in that session must not be chosen");
            Assert(Descendants<MarkdownView>((DependencyObject)s.Main).Any(v => v.DataContext == sourceAnswer),
                "located source answer must be rendered in the active conversation");
        }

        using (var server = new FakeStudio { SessionCount = 3, SourceMode = "invalid" })
        using (var s = new UiSession(false))
        {
            s.UseServer(server);
            var entries = StartIsolatedHistory(s);
            Assert(entries.Count == 3, "invalid-source fixture must load ordinary conversations first");
            var history = (ListBox)s.Main.FindName("History")!;
            history.SelectedItem = entries[1];
            Pump(100);
            var kept = history.SelectedItem;
            Assert(kept != null && !((IEnumerable)GetProp(kept, "Messages")!).Cast<object>().Any(m => (bool)GetProp(m, "IsLocated")!),
                "precondition: unrelated selected conversation has no located message");
            OpenNotebook(s, 2);
            var sourceCard = (DependencyObject)NoteCards(s).Children[0];
            Assert(sourceCard != null, "source fixture card missing");
            server.SourceMode = "invalid";
            Click(NoteCardButton(s, 0, "回到原对话这一轮"));
            WaitFor(() => !(bool)GetField(s.Main, "notebookBusy")! && NoteStatus(s).Contains("来源已失效", StringComparison.Ordinal),
                "stale source must report that the original answer is unavailable");
            Assert(ReferenceEquals(history.SelectedItem, kept),
                "stale source must not fall back to another conversation or another answer");
            Assert(!((IEnumerable)GetProp(history.SelectedItem!, "Messages")!).Cast<object>().Any(m => (bool)GetProp(m, "IsLocated")!),
                "stale source must leave every unrelated answer unhighlighted");
            Assert(((FrameworkElement)s.Main.FindName("NotebookHost")!).Visibility == Visibility.Visible &&
                   NoteEntries(s).Cast<object>().Any(e => (string)GetProp(e, "SourceState")! == "invalid"),
                "failed source jump must leave the excerpt intact and report invalid provenance");
            Assert(server.Requests().Any(r => r.Method == "POST" && r.Path.EndsWith("/entries/note-1/source", StringComparison.Ordinal) && r.Body.Contains("\"check\"")),
                "invalid source must be rechecked through the local source endpoint");
            Assert(!server.Requests().Any(r => r.Method == "GET" && r.Path.EndsWith("/studio/sessions/sess-source", StringComparison.Ordinal)),
                "known invalid source must not load or redirect to any other session");
        }
    }
}
