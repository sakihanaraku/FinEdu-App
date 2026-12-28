using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using FinEduApp;

namespace Round2Checks;

// 7B 回收站专项：真实 WPF 按钮/下拉/页面切换 + 原回收站页面，仅连本机回环假服务与隔离临时账户。
internal static partial class Program
{
    private static void TeachingRecycleBinIntegrationChecks()
    {
        using var server = new FakePracticeServer();
        var (main, service) = CreateShell(server, teacher: true);
        try
        {
            var desk = main.TeachingDesk;
            void Idle(Func<bool> cond, int timeoutMs, string what) => WaitUntil(() => !desk.OutcomeBusy && cond(), timeoutMs, what);

            T Need<T>(string id) where T : DependencyObject =>
                AllVisual<T>(desk).FirstOrDefault(x => AutomationProperties.GetAutomationId(x) == id)
                ?? throw new Exception($"missing {typeof(T).Name} {id}; status=[{NeedStatus()}]");
            string NeedStatus() => AllVisual<TextBlock>(desk).FirstOrDefault(x => AutomationProperties.GetAutomationId(x) == "TeachingStatus")?.Text ?? "";
            bool Pending() => GetField(desk, "projectDeletePending") is true;
            Button DeleteButton() => AllVisual<Button>(desk).FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == "TeachingDelete")
                ?? throw new Exception("original workbench TeachingDelete button missing");
            bool LocalHas(string id) => new TeachingStore(service.AccountRoot).Load().Any(p => p.Id == id);
            TeachingProject RowByTitle(string title) => desk.ProjectList.Items.Cast<TeachingProject>().FirstOrDefault(p => p.DisplayTitle == title)
                ?? throw new Exception("project row missing: " + title);
            void SelectProject(string title)
            {
                desk.ProjectList.SelectedItem = RowByTitle(title);
                Pump(220);
            }
            void OpenWorkbench()
            {
                InvokePrivate(main, "OpenTeachingStage", "design", null, false);
                Pump(300);
                WaitUntil(() => main.TeachingDesk.IsVisible && desk.ProjectList.Items.Count > 0, 10000, "teaching workbench reopened from local project store");
            }
            void SaveDraftAndConfirm(string projectRound2Id, string text, int expectedCount)
            {
                Need<TextBox>("TeachingOutcomeDraftBox").Text = text;
                Pump(80);
                Idle(() => server.Snapshot(server.OutcomeDrafts).TryGetValue(projectRound2Id, out var d) && ((string?)d["content"] ?? "").Replace("\r\n", "\n") == text, 8000, "draft autosaved before confirm");
                ClickId(desk, "TeachingOutcomeConfirmDraft");
                Idle(() => HasId(desk, "TeachingOutcomeConfirmDraft") && server.Snapshot(server.OutcomeVersions).Count(v => (string?)v["projectId"] == projectRound2Id) == expectedCount, 10000, "draft confirmed into an outcome version");
            }

            main.LessonMode.IsChecked = true;
            Pump(150);
            WaitUntil(() => main.TeachingDesk.IsVisible, 8000, "teaching workbench visible");
            Pump(250);
            const string TITLE_A = "回收站联验·原始课题A";
            const string TITLE_B = "回收站联验·保留课题B";
            const string A1 = "回收站联验正文A1：归档独立正文与检索词甲乙\n第二段保持不变";
            const string A2 = "回收站联验正文A2：仅收藏的原项目练习\n只随项目包保存";
            const string B1 = "回收站联验正文B1：保留课题的成果，不随其他课题删除";
            ReuseCreateProject(desk, TITLE_A);
            var localA = RowByTitle(TITLE_A);
            ClickId(desk, "TeachingOutcomeOpen");
            Idle(() => HasId(desk, "TeachingOutcomeDraftBox") && HasId(desk, "TeachingOutcomeLibrarySearch"), 12000, "project A overlay opens");
            var pidA = desk.OutcomeRound2Id;
            Assert(pidA.Length > 0 && server.Snapshot(server.OutcomeVersions).Count == 0, "fresh project A has stable round2 id and no implicit library entries");
            SaveDraftAndConfirm(pidA, A1, 1);
            SaveDraftAndConfirm(pidA, A2, 2);
            var vidA1 = (string?)server.Snapshot(server.OutcomeVersions).First(v => (string?)v["projectId"] == pidA && (int)v["number"]! == 1)["id"] ?? "";
            var vidA2 = (string?)server.Snapshot(server.OutcomeVersions).First(v => (string?)v["projectId"] == pidA && (int)v["number"]! == 2)["id"] ?? "";
            ClickId(desk, "TeachingOutcomeFavorite_" + vidA2);
            Idle(() => server.Snapshot(server.OutcomeLibraryItems).Any(i => (string?)i["sourceVersionId"] == vidA2 && i.GetValueOrDefault("favorite") is true), 8000, "favorite-only v2 created");
            var favOnlyId = (string?)server.Snapshot(server.OutcomeLibraryItems).First(i => (string?)i["sourceVersionId"] == vidA2)["id"] ?? "";
            ClickId(desk, "TeachingOutcomeFavorite_" + vidA1);
            Idle(() => server.Snapshot(server.OutcomeLibraryItems).Any(i => (string?)i["sourceVersionId"] == vidA1 && i.GetValueOrDefault("favorite") is true), 8000, "favorite v1 created before archive");
            ClickId(desk, "TeachingOutcomeArchive_" + vidA1);
            Idle(() => server.Snapshot(server.OutcomeLibraryItems).Any(i => (string?)i["sourceVersionId"] == vidA1 && i.GetValueOrDefault("archived") is true), 8000, "v1 upgraded to independent archive");
            var archiveId = (string?)server.Snapshot(server.OutcomeLibraryItems).First(i => (string?)i["sourceVersionId"] == vidA1)["id"] ?? "";
            var archiveBefore = JsonSerializer.Serialize(server.Snapshot(server.OutcomeLibraryItems).First(i => (string?)i["id"] == archiveId));
            ClickId(desk, "TeachingOutcomeClose");
            Pump(250);

            ReuseCreateProject(desk, TITLE_B);
            var localB = RowByTitle(TITLE_B);
            ClickId(desk, "TeachingOutcomeOpen");
            Idle(() => HasId(desk, "TeachingOutcomeDraftBox") && HasId(desk, "TeachingOutcomeLibrarySearch"), 12000, "project B overlay opens");
            var pidB = desk.OutcomeRound2Id;
            SaveDraftAndConfirm(pidB, B1, 1);
            var vidB1 = (string?)server.Snapshot(server.OutcomeVersions).First(v => (string?)v["projectId"] == pidB)["id"] ?? "";
            ClickId(desk, "TeachingOutcomeClose");
            Pump(250);
            var jobsBefore = server.JobPosts.Count;
            var storePath = Path.Combine(service.AccountRoot, "teaching-projects.json");
            Assert(File.Exists(storePath) && LocalHas(localA.Id) && LocalHas(localB.Id), "two isolated local projects persisted before delete");

            // 1) 后端移入尚未返回时切到课题 B：迟到的删除完成必须继续写回 A 的移除并保留当前 B，不丢成果。
            SelectProject(TITLE_A);
            Assert(((TeachingProject)GetField(desk, "current")!).Id == localA.Id, "project A is current before delete");
            server.OutcomeProjectTrashGate.Reset();
            var switchDialog = AnswerDeleteDialog("移到回收站");
            ClickButton(DeleteButton());
            switchDialog.Join(8000);
            WaitUntil(() => server.Snapshot(server.R2Log).Any(l => l.Contains("/round2/outcomes/projects/" + pidA + "/trash", StringComparison.Ordinal)), 8000,
                "project trash request is in flight and held by fake service");
            SelectProject(TITLE_B);
            Assert(((TeachingProject)GetField(desk, "current")!).Id == localB.Id, "teacher can switch to project B while A move is in flight");
            server.OutcomeProjectTrashGate.Set();
            WaitUntil(() => !Pending() && !LocalHas(localA.Id) && LocalHas(localB.Id) && server.Snapshot(server.TrashItems).Any(t => t.SourceKind == "outcome_project" && t.SourceId == pidA),
                12000, "late delete completion removes A from local store and keeps B");
            Assert(((TeachingProject)GetField(desk, "current")!).Id == localB.Id, "switch during pending delete keeps the selected project B");
            var switchStatus = NeedStatus();
            Assert(switchStatus.Contains("已将原教学项目") && switchStatus.Contains(TITLE_A) && switchStatus.Contains("当前查看的项目未受影响")
                && switchStatus.Contains("仅收藏的快捷入口失效 1 条") && switchStatus.Contains("独立归档保留 1 条"),
                $"delete completion explains recycle bin, no switch back, and archive preservation: {switchStatus}");
            Assert(server.Snapshot(server.OutcomeVersions).All(v => (string?)v["projectId"] != pidA) && server.Snapshot(server.OutcomeVersions).Any(v => (string?)v["id"] == vidB1),
                "project A outcomes moved out while project B outcome remains");
            Assert(server.Snapshot(server.OutcomeLibraryItems).All(i => (string?)i["id"] != favOnlyId), "invalid favorite-only shortcut is hidden immediately from live library");
            Assert(server.Snapshot(server.OutcomeLibraryItems).Any(i => (string?)i["id"] == archiveId) && JsonSerializer.Serialize(server.Snapshot(server.OutcomeLibraryItems).First(i => (string?)i["id"] == archiveId)) == archiveBefore,
                "independent archive is byte-for-byte unchanged while A is in recycle bin");
            var trashProject = server.Snapshot(server.TrashItems).Single(t => t.SourceKind == "outcome_project");
            Assert(trashProject.ClientPayload is { ValueKind: JsonValueKind.Object } desktopSnapshot && desktopSnapshot.GetProperty("file").GetString() == "teaching-projects.json"
                && trashProject.Payload?.GetValueOrDefault("favoriteItems") is List<Dictionary<string, object?>>,
                "existing recycle bin item stores desktop project snapshot and project bundle including invalidated favorite-only shortcut");
            Assert(server.JobPosts.Count == jobsBefore, "moving a project to recycle bin issues no model request");

            // 2) 原回收站页：恢复成果失败时先撤回本机写入、保留条目；再次恢复整包成功。
            ClickButton(main.TrashButton);
            Pump(250);
            WaitUntil(() => main.Trash.IsVisible && main.Trash.LoadedCount == 1, 9000, "existing recycle bin page lists deleted teaching project");
            var trashText = VisualText(main.Trash);
            Assert(trashText.Contains(TITLE_A) && trashText.Contains("教学项目") && trashText.Contains("独立归档"),
                "recycle bin shows held project, project type label and updated scope wording");
            var projectTrashId = server.Snapshot(server.TrashItems).Single(t => t.SourceKind == "outcome_project").Id;
            server.TrashRestoreFail = true;
            ClickId(main.Trash, "TrashRestore_0");
            WaitUntil(() => main.Trash.LoadedCount == 1 && main.Trash.CurrentMessage.Contains("恢复未完成") && main.Trash.CurrentMessage.Contains("已撤回本次写入的本机项目") && !Pending(),
                12000, "failed backend restore rolls back the local project and keeps trash item");
            Assert(!LocalHas(localA.Id) && LocalHas(localB.Id), "failed project restore leaves no half-restored local A and preserves B");
            Assert(!server.Snapshot(server.OutcomeVersions).Any(v => (string?)v["projectId"] == pidA) && server.Snapshot(server.TrashItems).Any(t => t.Id == projectTrashId),
                "failed restore leaves outcomes in recycle bin snapshot and does not remove trash entry");
            Assert(server.Snapshot(server.OutcomeLibraryItems).Any(i => (string?)i["id"] == archiveId) && server.Snapshot(server.OutcomeLibraryItems).All(i => (string?)i["id"] != favOnlyId),
                "independent archive still live after failed restore; favorite-only still only inside trash snapshot");
            server.TrashRestoreFail = false;
            ClickId(main.Trash, "TrashRestore_0");
            WaitUntil(() => main.Trash.LoadedCount == 0 && server.Snapshot(server.TrashItems).Count == 0 && LocalHas(localA.Id)
                && server.Snapshot(server.OutcomeVersions).Any(v => (string?)v["projectId"] == pidA), 12000, "retry restores local project and backend outcomes together");
            Assert(main.Trash.CurrentMessage.Contains("已恢复教学项目") && main.Trash.CurrentMessage.Contains(TITLE_A),
                $"successful project restore explains project and outcomes: {main.Trash.CurrentMessage}");
            Assert(new[] { vidA1, vidA2 }.All(id => server.Snapshot(server.OutcomeVersions).Any(v => (string?)v["id"] == id)),
                "all original outcome ids restored by stable identity");
            Assert(server.Snapshot(server.OutcomeLibraryItems).Any(i => (string?)i["id"] == favOnlyId && i.GetValueOrDefault("favorite") is true),
                "favorite-only shortcut is re-associated after project restore");
            Assert(JsonSerializer.Serialize(server.Snapshot(server.OutcomeLibraryItems).First(i => (string?)i["id"] == archiveId)) == archiveBefore,
                "archive stays independent and unchanged through trash, failed restore, and successful project restore");
            var restoredLocalA = new TeachingStore(service.AccountRoot).Load().First(p => p.Id == localA.Id);
            var expectedSnapshotA = JsonSerializer.Deserialize<TeachingProject>(
                trashProject.ClientPayload!.Value.GetProperty("project").GetRawText())!;
            Assert(JsonSerializer.Serialize(restoredLocalA) == JsonSerializer.Serialize(expectedSnapshotA),
                "desktop project form and fields restored exactly from the stored project snapshot");
            Assert(restoredLocalA.Title == localA.Title && restoredLocalA.LearnerNote == localA.LearnerNote
                && restoredLocalA.Subject == localA.Subject && restoredLocalA.Grade == localA.Grade,
                "restored local project keeps original title, subject, grade and learner form fields");
            Assert(server.JobPosts.Count == jobsBefore, "recycle bin restore never calls model");

            ClickId(main.Trash, "TrashBack");
            Pump(250);
            WaitUntil(() => main.TaskArea.IsVisible && !main.Trash.IsVisible, 8000, "back from recycle bin returns to task page");
            OpenWorkbench();
            WaitUntil(() => desk.ProjectList.Items.Cast<TeachingProject>().Any(p => p.Id == localA.Id) && desk.ProjectList.Items.Cast<TeachingProject>().Any(p => p.Id == localB.Id),
                8000, "restored project A and kept project B both reappear in workbench list");

            // 3) 切项目不丢之后，再验证本地清单换写失败时能自动撤回后端入站，原项目/成果/归档/收藏全部仍在。
            SelectProject(TITLE_A);
            File.SetAttributes(storePath, File.GetAttributes(storePath) | FileAttributes.ReadOnly);
            var restoresBeforeLocalFail = server.Snapshot(server.TrashRestores).Count;
            try
            {
                var saveFailDialog = AnswerDeleteDialog("移到回收站");
                ClickButton(DeleteButton());
                saveFailDialog.Join(8000);
                WaitUntil(() => server.Snapshot(server.TrashRestores).Count == restoresBeforeLocalFail + 1 && !Pending() && NeedStatus().Contains("删除未完成"), 12000,
                    "local project store failure triggers backend compensation restore");
                var failStatus = NeedStatus();
                Assert(failStatus.Contains("写入本地项目文件失败") && failStatus.Contains("已撤回回收站移入") && failStatus.Contains("仍保留，可稍后重试"),
                    $"disk failure is explained accurately and original retained: {failStatus}");
            }
            finally { File.SetAttributes(storePath, File.GetAttributes(storePath) & ~FileAttributes.ReadOnly); }
            Assert(LocalHas(localA.Id) && LocalHas(localB.Id), "failed local remove keeps both original project files (atomic original file untouched)");
            Assert(server.Snapshot(server.TrashItems).Count == 0 && new[] { vidA1, vidA2 }.All(id => server.Snapshot(server.OutcomeVersions).Any(v => (string?)v["id"] == id)),
                "compensating restore puts all outcome ids back and removes recycle bin entry");
            Assert(server.Snapshot(server.OutcomeLibraryItems).Any(i => (string?)i["id"] == favOnlyId) && JsonSerializer.Serialize(server.Snapshot(server.OutcomeLibraryItems).First(i => (string?)i["id"] == archiveId)) == archiveBefore,
                "failed local save compensation re-associates favorite-only shortcut and leaves archive untouched");
            Assert(desk.ProjectList.Items.Cast<TeachingProject>().Any(p => p.Id == localA.Id) && ((TeachingProject)GetField(desk, "current")!).Id == localA.Id,
                "failed local save keeps in-memory project row and current selection intact");
            Assert(server.JobPosts.Count == jobsBefore, "failed delete and compensation issue no model request");

            // 4) 通过原学习资源区删除独立归档：进入原回收站、可恢复，正文不依赖原课题是否在回收站。
            ClickId(desk, "TeachingOutcomeOpen");
            Idle(() => HasId(desk, "TeachingOutcomeDraftBox") && HasId(desk, "TeachingOutcomeLibrarySearch"), 12000, "A overlay reopens for archive delete");
            ClickId(desk, "TeachingOutcomeDeleteLibrary_" + archiveId);
            Idle(() => !server.Snapshot(server.OutcomeLibraryItems).Any(i => (string?)i["id"] == archiveId), 9000, "independent archive moved out of live library");
            Assert(((string?)GetField(desk, "reuseMessage") ?? "").Contains("独立归档移到回收站") && server.Snapshot(server.OutcomeVersions).Any(v => (string?)v["id"] == vidA1),
                "archive delete message is accurate and original version remains");
            var archiveTrash = server.Snapshot(server.TrashItems).Single(t => t.SourceKind == "library_archive" && t.SourceId == archiveId);
            ClickButton(main.TrashButton);
            Pump(250);
            WaitUntil(() => main.Trash.IsVisible && main.Trash.LoadedCount == 1, 9000, "archive entry listed in original recycle bin page");
            Assert(VisualText(main.Trash).Contains("教学归档") && VisualText(main.Trash).Contains(archiveTrash.Title)
                && ((string?)archiveTrash.Payload?.GetValueOrDefault("content") ?? "").Contains("回收站联验正文A1"),
                "archive kind and title are shown in recycle bin while the encrypted snapshot keeps its full body");
            ClickId(main.Trash, "TrashRestore_0");
            WaitUntil(() => server.Snapshot(server.TrashItems).Count == 0 && server.Snapshot(server.OutcomeLibraryItems).Any(i => (string?)i["id"] == archiveId) && main.Trash.LoadedCount == 0,
                10000, "independent archive restored from original recycle bin page");
            Assert(main.Trash.CurrentMessage.Contains("已恢复独立归档") && main.Trash.CurrentMessage.Contains("原成果版本未被改动"),
                $"archive restore message is specific: {main.Trash.CurrentMessage}");
            Assert(JsonSerializer.Serialize(server.Snapshot(server.OutcomeLibraryItems).First(i => (string?)i["id"] == archiveId)) == archiveBefore,
                "archive restore keeps content, tags, source link and favorite marker identical");
            ClickId(main.Trash, "TrashBack");
            Pump(250);
            WaitUntil(() => main.TaskArea.IsVisible, 6000, "back after archive restore");
            OpenWorkbench();
            WaitUntil(() => desk.ProjectList.Items.Cast<TeachingProject>().Any(p => p.Id == localA.Id), 8000, "project list available after archive restore");
            ClickId(desk, "TeachingOutcomeOpen");
            Idle(() => HasId(desk, "TeachingOutcomeLibrarySearch"), 12000, "library overlay reopens after archive restore");
            WaitUntil(() => HasId(desk, "TeachingOutcomeLibraryItem_" + archiveId) && HasId(desk, "TeachingOutcomeLibraryItem_" + favOnlyId),
                9000, "restored archive and favorite-only entry both visible again in original library UI");
            ClickId(desk, "TeachingOutcomeClose");
            Pump(250);

            // 5) 真正删除 A 并彻底删除：二次确认文案准确、独立归档仍在现行库；不产生模型请求。
            SelectProject(TITLE_A);
            var purgeDialog = AnswerDeleteDialog("移到回收站");
            ClickButton(DeleteButton());
            purgeDialog.Join(8000);
            WaitUntil(() => !Pending() && !LocalHas(localA.Id) && server.Snapshot(server.TrashItems).Any(t => t.SourceKind == "outcome_project" && t.SourceId == pidA),
                12000, "project A moved to recycle bin again for permanent-delete check");
            Assert(NeedStatus().Contains("自动撤回未完成") is false && NeedStatus().Contains("移到回收站"), "successful move reports recycle bin rather than permanent deletion");
            Assert(server.Snapshot(server.OutcomeLibraryItems).Any(i => (string?)i["id"] == archiveId) && JsonSerializer.Serialize(server.Snapshot(server.OutcomeLibraryItems).First(i => (string?)i["id"] == archiveId)) == archiveBefore,
                "independent archive remains identical when original project moves to trash again");
            ClickButton(main.TrashButton);
            Pump(250);
            WaitUntil(() => main.Trash.IsVisible && main.Trash.LoadedCount == 1, 9000, "project listed for purge");
            var projectTrash2 = server.Snapshot(server.TrashItems).Single(t => t.SourceKind == "outcome_project").Id;
            ClickId(main.Trash, "TrashPurge_0");
            WaitUntil(() => main.Trash.LoadedCount == 1 && main.Trash.CurrentMessage.Contains("再次点击") && main.Trash.CurrentMessage.Contains("永久删除教学项目")
                && main.Trash.CurrentMessage.Contains("无法恢复") && main.Trash.CurrentMessage.Contains("独立归档不受影响") && main.Trash.CurrentMessage.Contains("已导出到应用外的副本不受影响"),
                8000, "first purge click arms confirmation with accurate irreversibility and archive/export caveats");
            Assert(server.Snapshot(server.TrashPurges).Count == 0 && server.Snapshot(server.TrashItems).Any(t => t.Id == projectTrash2), "first purge click does not delete");
            ClickId(main.Trash, "TrashPurge_0");
            WaitUntil(() => server.Snapshot(server.TrashItems).Count == 0 && main.Trash.LoadedCount == 0 && server.Snapshot(server.TrashPurges).Contains(projectTrash2), 9000, "second purge click permanently deletes project bundle");
            Assert(main.Trash.CurrentMessage.Contains("已彻底删除教学项目") && main.Trash.CurrentMessage.Contains("独立归档、学习记忆与摘录不受影响"),
                $"project purge completion is accurate: {main.Trash.CurrentMessage}");
            Assert(!LocalHas(localA.Id) && server.Snapshot(server.OutcomeVersions).All(v => (string?)v["projectId"] != pidA) && server.Snapshot(server.OutcomeVersions).Any(v => (string?)v["id"] == vidB1),
                "purging A removes its local file and outcomes without touching kept project B outcome");
            Assert(server.Snapshot(server.OutcomeLibraryItems).Any(i => (string?)i["id"] == archiveId) && JsonSerializer.Serialize(server.Snapshot(server.OutcomeLibraryItems).First(i => (string?)i["id"] == archiveId)) == archiveBefore
                && server.Snapshot(server.OutcomeLibraryItems).All(i => (string?)i["id"] != favOnlyId),
                "project purge leaves independent archive and removes invalid favorite-only shortcut forever");
            Assert(server.JobPosts.Count == jobsBefore, "project permanent delete issues no model request");

            // 6) 原课题已彻底删除，独立归档仍可查看/删除；归档自身的彻底删除只清它自己，不影响保留课题成果。
            ClickId(main.Trash, "TrashBack");
            Pump(250);
            WaitUntil(() => main.TaskArea.IsVisible, 6000, "back after project purge");
            OpenWorkbench();
            // 全量运行时同一隔离临时根还留有其他用例的旧课题；只核验本用例命名空间内的 A/B，不能把前序用例误算成本用例残留。
            bool OnlyOurKeptB() => desk.ProjectList.Items.Cast<TeachingProject>()
                .Where(p => p.Title.StartsWith("回收站联验·", StringComparison.Ordinal))
                .Select(p => p.Id).SequenceEqual(new[] { localB.Id });
            WaitUntil(() => OnlyOurKeptB() && new TeachingStore(service.AccountRoot).Load()
                .Where(p => p.Title.StartsWith("回收站联验·", StringComparison.Ordinal)).Select(p => p.Id).SequenceEqual(new[] { localB.Id }),
                8000, "only kept project B remains among this check's project namespace locally and in UI");
            desk.ProjectList.SelectedItem = desk.ProjectList.Items.Cast<TeachingProject>().First(p => p.Id == localB.Id); Pump(220);
            Assert(((TeachingProject)GetField(desk, "current")!).Id == localB.Id, "the kept project B is explicitly selected before checking the independent archive");
            ClickId(desk, "TeachingOutcomeOpen");
            Idle(() => HasId(desk, "TeachingOutcomeLibrarySearch"), 12000, "B overlay opens with independent archive from purged A");
            WaitUntil(() => HasId(desk, "TeachingOutcomeLibraryItem_" + archiveId), 8000, "archive still independently visible after source project permanent delete");
            ClickId(desk, "TeachingOutcomeDeleteLibrary_" + archiveId);
            Idle(() => !server.Snapshot(server.OutcomeLibraryItems).Any(i => (string?)i["id"] == archiveId), 9000, "orphaned independent archive can itself be moved to recycle bin");
            ClickButton(main.TrashButton);
            Pump(250);
            WaitUntil(() => main.Trash.IsVisible && main.Trash.LoadedCount == 1, 9000, "archive listed for own purge checks");
            var archiveTrash2 = server.Snapshot(server.TrashItems).Single(t => t.SourceKind == "library_archive" && t.SourceId == archiveId).Id;
            ClickId(main.Trash, "TrashPurge_0");
            WaitUntil(() => main.Trash.CurrentMessage.Contains("再次点击") && main.Trash.CurrentMessage.Contains("永久删除独立归档")
                && main.Trash.CurrentMessage.Contains("正文快照、标签与本地索引") && main.Trash.CurrentMessage.Contains("原成果版本与其他归档不受影响")
                && main.Trash.CurrentMessage.Contains("已导出到应用外的副本不受影响"), 8000, "archive purge confirmation explains scope accurately");
            Assert(server.Snapshot(server.TrashItems).Any(t => t.Id == archiveTrash2), "first archive purge click only arms confirmation");
            ClickId(main.Trash, "TrashPurge_0");
            WaitUntil(() => server.Snapshot(server.TrashItems).Count == 0 && main.Trash.LoadedCount == 0 && server.Snapshot(server.TrashPurges).Contains(archiveTrash2), 9000, "archive permanently purged");
            Assert(main.Trash.CurrentMessage.Contains("已彻底删除独立归档") && main.Trash.CurrentMessage.Contains("原成果版本与其他归档不受影响"),
                $"archive purge completion is accurate: {main.Trash.CurrentMessage}");
            Assert(server.Snapshot(server.OutcomeLibraryItems).All(i => (string?)i["id"] != archiveId) && server.Snapshot(server.OutcomeVersions).Any(v => (string?)v["id"] == vidB1) && LocalHas(localB.Id),
                "purging independent archive removes only its snapshot; kept project B and its version remain");
            Assert(server.JobPosts.Count == jobsBefore, "all recycle-bin UI flows issue zero model requests");
            Console.WriteLine("      [7B回收站] switchSafe=true localFailRollback=true restoreFailRetry=true archiveIndependent=true purgeArm=true zeroModel=true");
        }
        finally { DisposeShell(main); }
    }
}
