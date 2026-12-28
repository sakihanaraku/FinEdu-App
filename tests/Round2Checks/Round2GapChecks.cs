using FinEduApp;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace Round2Checks
{
    internal static partial class Program
    {
        private const string WaitDiagnosisChoicesJson = """
            {"dependencyRequired":true,"reason":"这道题的诊断还在进行","options":[{"id":"opt-wait-diagnosis","mode":"wait","kind":"diagnosis","jobId":"pj-9","itemId":2,"state":"running","title":"这道题的诊断","label":"等待这道题的诊断完成"}],"noVersionAvailable":true}
            """;

        private const string UseVersionChoicesJson = """
            {"dependencyRequired":true,"reason":"已有生成的变式版本","options":[{"id":"opt-use-1","mode":"use","kind":"version","taskId":"r2t-old","versionId":"v-2","version":2,"state":"completed","title":"第 2 版变式训练","label":"使用已有版本：第 2 版变式训练"}],"noVersionAvailable":false}
            """;

        /// <summary>Request bodies are serialized with escaped CJK; re-render them as plain JSON for readable assertions.</summary>
        private static string Plain(string json)
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            return System.Text.Json.JsonSerializer.Serialize(doc.RootElement,
                new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }

        private static T FindId<T>(DependencyObject root, string automationId) where T : FrameworkElement =>
            AllVisual<T>(root).FirstOrDefault(e => AutomationProperties.GetAutomationId(e) == automationId)
            ?? throw new Exception($"{typeof(T).Name} AutomationId not found: {automationId}");

        private static string VisualText(DependencyObject root)
        {
            var parts = AllVisual<TextBlock>(root).Select(t => t.Text);
            var box = AllVisual<TextBox>(root).Select(t => t.Text);
            return string.Join("\n", parts.Concat(box));
        }

        private static Button? FindButton(DependencyObject root, string automationId) =>
            AllVisual<Button>(root).FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == automationId);

        private static void OpenCoachForVariant(MainWindow main)
        {
            InvokePrivate(main, "OpenCoachHome");
            Pump(250);
            Assert(main.CoachHome.IsVisible, "coach home is visible");
        }

        private static void StartVariant(CoachHomeView coach)
        {
            _ = InvokePrivate(coach, "StartVariantAsync", "m-1", "一次函数定义", "一次函数", "概念混淆", false);
        }

        private static void VariantAuthorizationChecks()
        {
            using var server = new FakePracticeServer();
            var (main, _) = CreateShell(server, teacher: false);
            try
            {
                OpenCoachForVariant(main);
                var coach = main.CoachHome;
                Assert(server.VariantPreviewCount == 0 && server.TemplateVariantCalls == 0, "opening today's study sends no variant request");

                StartVariant(coach);
                WaitUntil(() => coach.VariantPhase == "confirm", 8000, "variant preview shows the confirmation page");
                Assert(server.VariantPreviewCount == 1 && server.VariantAuthorizeCount == 0 && server.VariantSubmitCount == 0,
                    "preview neither authorizes nor submits");
                Assert(server.TemplateVariantCalls == 0, "preview is never silently replaced by the local template");
                var previewBody = Plain(server.VariantPreviewBodies.Last());
                Assert(previewBody.Contains("一次函数定义") && previewBody.Contains("概念混淆"), "preview request carries the source fields");
                Assert(previewBody.Contains("\"model\":\"deepseek-chat\"") && previewBody.Contains("\"effort\":\"none\""), "preview request carries the chosen model and effort");

                var text = VisualText(coach);
                Assert(text.Contains("模型生成前，请确认接收方、资料范围与费用"), "preview headline present");
                Assert(text.Contains("接收方：DeepSeek 官方（DeepSeek-V3.2 · deepseek-chat）"), "preview shows the recipient");
                Assert(text.Contains("接口地址：https://api.deepseek.com/v1"), "preview shows the recipient endpoint");
                Assert(text.Contains("发送次数上限：2 次") && text.Contains("本次授权有效 600 秒"), "preview shows the request limit and validity window");
                Assert(text.Contains("将发送的资料") && text.Contains("知识点") && text.Contains("一次函数定义") && text.Contains("题目数量") && text.Contains("3 道"), "preview lists exactly which fields will be sent");
                Assert(text.Contains("可能产生模型调用费用"), "cost notice shown");
                Assert(text.Contains("不发送学习档案、图片或账户信息"), "data notice shown");
                Assert(text.Contains("最多自动重试 1 次"), "retry notice shown");
                Assert(text.Contains("本地模板补足并明确标注"), "fallback notice shown");
                Assert(FindButton(coach, "CoachVariantConfirm")?.IsVisible == true, "confirm button visible");
                Assert(FindButton(coach, "CoachVariantPreviewCancel")?.IsVisible == true, "preview cancel visible");

                // 取消确认页：不创建授权、不提交、不调用模型、也不悄悄改用模板。
                ClickId(coach, "CoachVariantPreviewCancel");
                Pump(200);
                Assert(coach.VariantPhase == "", $"cancelling the preview closes the session without side effects (phase={coach.VariantPhase})");
                Assert(server.VariantAuthorizeCount == 0 && server.VariantSubmitCount == 0 && server.TemplateVariantCalls == 0, "preview cancel sends no authorization or generation");

                // 重新进入并确认授权。
                StartVariant(coach);
                WaitUntil(() => coach.VariantPhase == "confirm", 8000, "preview again after cancel");
                ClickId(coach, "CoachVariantConfirm");
                WaitUntil(() => coach.VariantPhase == "running", 8000, "confirmed variant enters the running phase");
                Assert(server.VariantAuthorizeCount == 1 && server.VariantSubmitCount == 1, "confirm authorizes once and submits once");
                var authBody = Plain(server.VariantAuthorizeBodies.Last());
                Assert(authBody.Contains("\"confirm\":true") && authBody.Contains("\"fingerprint\":\"vf-ai-1\""), "authorize body carries confirm and the preview fingerprint");
                var submitBody = Plain(server.VariantSubmitBodies.Last());
                Assert(submitBody.Contains("\"authorizationId\":\"ra-1\""), "submit carries the authorization id returned by the server");
                var task = server.LatestR2Task() ?? throw new Exception("variant task was not created");
                Assert(task.State == "running", "task is running on the service");
                Assert(coach.VariantTaskId == task.Id, "the view tracks the submitted task id");
                Assert(server.TemplateVariantCalls == 0, "running task never falls back to the template");
                var runningText = VisualText(coach);
                Assert(runningText.Contains("正在调用模型生成并验证变式题"), "running state is shown");
                Assert(runningText.Contains("取消本次生成"), "running state offers cancel");

                // 取消：显式取消服务端任务，不重试、不改用模板。
                ClickId(coach, "CoachVariantCancelTask");
                WaitUntil(() => coach.VariantPhase == "cancelled", 8000, "cancelling the task shows the cancelled state");
                Assert(server.TaskCancelCalls.Contains(task.Id), "cancel request posted for the running task");
                Assert(server.TemplateVariantCalls == 0 && server.VariantSubmitCount == 1, "cancel does not retry or fall back to the local template");
                Assert(coach.SessionStatus.Text.Contains("已取消生成") && coach.SessionStatus.Text.Contains("不会自动改用本地模板"),
                    $"cancelled hint explains the consequence: {coach.SessionStatus.Text}");
                Assert(coach.VariantTaskId == "", "cancelled task id is cleared");
                Assert(VisualText(coach).Contains("重新查看发送说明"), "cancelled state offers a way to review the send notice again");
            }
            finally
            {
                DisposeShell(main);
            }
        }

        private static void VariantCancelFailureAndLocalChecks()
        {
            using var server = new FakePracticeServer();
            var (main, _) = CreateShell(server, teacher: false);
            try
            {
                OpenCoachForVariant(main);
                var coach = main.CoachHome;

                // 1) 模型失败：显示真实错误，不静默回退到模板。
                StartVariant(coach);
                WaitUntil(() => coach.VariantPhase == "confirm", 8000, "preview before failure test");
                ClickId(coach, "CoachVariantConfirm");
                WaitUntil(() => coach.VariantPhase == "running", 8000, "running before failure");
                server.FailVariantTask("模型调用失败：配额不足，未生成变式题。");
                WaitUntil(() => coach.VariantPhase == "error", 10000, "failed task shows the error state");
                Assert(coach.SessionStatus.Text == "模型调用失败：配额不足，未生成变式题。", $"error message shown verbatim: {coach.SessionStatus.Text}");
                Assert(server.TemplateVariantCalls == 0, "a failed AI task does not silently fall back to the template");
                Assert(server.VariantSubmitCount == 1, "a failed task is not resubmitted automatically");
                Assert(FindButton(coach, "CoachVariantRetryPreview")?.IsVisible == true, "error state offers to review the send notice again");
                Assert(HasId(coach, "CoachVariantErrorBack"), "error state offers back");

                // 2) 重试：重新预览→确认→提交→完成，结果来自 AI 并明确标注。
                ClickId(coach, "CoachVariantRetryPreview");
                WaitUntil(() => coach.VariantPhase == "confirm", 8000, "retry shows the preview again");
                Assert(server.VariantPreviewCount == 2, "retry re-reads the send notice");
                ClickId(coach, "CoachVariantConfirm");
                WaitUntil(() => coach.VariantPhase == "running", 8000, "retry enters running");
                Assert(server.VariantSubmitCount == 2 && server.VariantAuthorizeCount == 2, "retry authorizes and submits exactly once more");
                server.CompleteVariantTask();
                WaitUntil(() => coach.VariantPhase == "question", 10000, "completed task renders the generated question");
                Assert(coach.SessionProgress.Text.Contains("一次函数定义") && coach.SessionProgress.Text.Contains("AI 生成 · 已验证"),
                    $"AI result is labelled as AI-generated and verified: {coach.SessionProgress.Text}");
                Assert(VisualText(coach).Contains("变式第 1 题"), $"generated question stem is rendered: {VisualText(coach).Replace("\n", " / ")}");
                Assert(HasId(coach, "CoachVariantSubmit"), "generated question is answerable");
                Assert(server.TemplateVariantCalls == 0, "completed AI result is not replaced by the template");
            }
            finally
            {
                DisposeShell(main);
            }

            // The local-template declaration is exercised on a fresh shell so the previous question
            // state cannot mask a stale notice.
            using var localServer = new FakePracticeServer { VariantMode = "local" };
            var (localMain, _) = CreateShell(localServer, teacher: false);
            try
            {
                OpenCoachForVariant(localMain);
                var coach = localMain.CoachHome;
                StartVariant(coach);
                WaitUntil(() => coach.VariantPhase == "question", 10000, "server-declared local template renders the question");
                Assert(localServer.VariantPreviewCount == 1, "local-template decision comes from the preview");
                Assert(localServer.VariantAuthorizeCount == 0 && localServer.VariantSubmitCount == 0, "local template path never authorizes or submits");
                Assert(localServer.TemplateVariantCalls == 1, "local template endpoint called exactly once");
                Assert(coach.SessionProgress.Text.Contains("本地模板，不调用模型、不产生费用"), $"local template is labelled: {coach.SessionProgress.Text}");
                Assert(VisualText(coach).Contains("模板题：下列函数中是一次函数的是（　）"), "template question rendered");
            }
            finally
            {
                DisposeShell(localMain);
            }
        }

        private static void VariantDependencyChecks()
        {
            using var server = new FakePracticeServer { VariantChoicesJson = WaitDiagnosisChoicesJson };
            var (main, _) = CreateShell(server, teacher: false);
            try
            {
                OpenCoachForVariant(main);
                var coach = main.CoachHome;

                // 1) 等待诊断：重新预览（指纹绑定依赖）→确认授权→登记等待→取消等待。
                StartVariant(coach);
                WaitUntil(() => coach.VariantPhase == "confirm", 8000, "preview with dependency choices");
                var optionsText = VisualText(coach);
                Assert(optionsText.Contains("相关任务与已有版本"), "dependency section is shown");
                Assert(optionsText.Contains("这道题的诊断还在进行"), "dependency reason is shown");
                var waitOption = FindButton(coach, "CoachVariantOption_0") ?? throw new Exception("wait option button missing");
                Assert(((waitOption.Content as string) ?? "").Contains("等待这道题的诊断完成"), $"wait option label: {waitOption.Content}");
                Assert(FindButton(coach, "CoachVariantOptionDirect") != null, "direct generation stays available as a choice");
                ClickButton(waitOption);
                Pump(150);
                var primary = FindButton(coach, "CoachVariantConfirm") ?? throw new Exception("confirm button missing after option select");
                Assert(((primary.Content as string) ?? "").Contains("确认授权并等待本次诊断"), $"primary action label follows the selected option: {primary.Content}");
                ClickButton(primary);
                WaitUntil(() => coach.VariantPhase == "waiting", 8000, "waiting for the diagnosis is shown");
                var waiter = server.R2Waiters.Last();
                Assert(waiter.Mode == "wait" && waiter.Kind == "diagnosis", "wait registered for the diagnosis");
                Assert(server.VariantAuthorizeCount == 1, "waiting for the diagnosis re-confirms the authorization");
                Assert(server.VariantPreviewCount == 2, "the fingerprint is re-read against the dependency before authorizing");
                var waitSubmit = Plain(server.VariantSubmitBodies.Last());
                Assert(waitSubmit.Contains("\"mode\":\"wait\"") && waitSubmit.Contains("\"kind\":\"diagnosis\""), "submit carries the wait dependency");
                Assert(waitSubmit.Contains("\"jobId\":\"pj-9\"") && waitSubmit.Contains("\"itemId\":2"), $"submit names the exact diagnosis job and item: {waitSubmit}");
                Assert(waitSubmit.Contains("\"authorizationId\":\"ra-1\""), "submit carries the authorization issued for the dependency preview");
                Assert(server.R2Tasks.Count == 0, "waiting does not create a generation task");
                var waitingText = VisualText(coach);
                Assert(waitingText.Contains("等待中：变式训练"), "waiting title shown");
                Assert(waitingText.Contains("等待不会占用生成队列"), "waiting explanation shown");
                Assert(FindButton(coach, "CoachVariantCancelWait")?.IsVisible == true, "waiting can be cancelled");
                ClickId(coach, "CoachVariantCancelWait");
                WaitUntil(() => coach.VariantPhase == "cancelled", 8000, "cancelling the wait shows the cancelled state");
                Assert(server.WaiterCancelCalls.Contains(waiter.Id), "cancel-wait posted for the waiter");
                Assert(server.VariantSubmitCount == 1 && server.TemplateVariantCalls == 0, "cancelling the wait submits nothing and never falls back");

                // 2) 前置完成：等待被释放后自动读取结果并进入答题，不重新授权或提交。
                StartVariant(coach);
                WaitUntil(() => coach.VariantPhase == "confirm", 8000, "preview again for the released-waiter flow");
                ClickId(coach, "CoachVariantOption_0");
                Pump(150);
                ClickId(coach, "CoachVariantConfirm");
                WaitUntil(() => coach.VariantPhase == "waiting", 8000, "second wait registered");
                var waiter2 = server.R2Waiters.Last();
                Assert(waiter2.Id != waiter.Id, "a new waiter is registered for the new attempt");
                var releasedTaskId = server.ReleaseWaiterWithResult(waiter2.Id);
                WaitUntil(() => coach.VariantPhase == "question", 12000, "released waiter continues to the generated question");
                Assert(coach.SessionProgress.Text.Contains("AI 生成 · 已验证"), $"released result is labelled and shown: {coach.SessionProgress.Text}");
                Assert(VisualText(coach).Contains("等待后生成的变式第 1 题"), "the question comes from the released task's result");
                Assert(server.TemplateVariantCalls == 0, "the released result is never replaced by the template");

                // 3) 使用已有版本：不请求新授权、不调用模型，直接展示已有结果。
                server.VariantChoicesJson = UseVersionChoicesJson;
                StartVariant(coach);
                WaitUntil(() => coach.VariantPhase == "confirm", 8000, "preview with an existing version option");
                Assert(VisualText(coach).Contains("使用已有版本：第 2 版变式训练"), "existing version option is shown");
                var authBefore = server.VariantAuthorizeCount;
                ClickId(coach, "CoachVariantOption_0");
                Pump(150);
                var usePrimary = FindButton(coach, "CoachVariantConfirm") ?? throw new Exception("confirm button missing for use option");
                Assert(((usePrimary.Content as string) ?? "").Contains("使用这个已有版本"), $"primary label switches to using the existing version: {usePrimary.Content}");
                ClickButton(usePrimary);
                WaitUntil(() => coach.VariantPhase == "question", 8000, "using the existing version shows its result");
                Assert(server.VariantAuthorizeCount == authBefore, "using an existing version does not create a new authorization");
                var useSubmit = Plain(server.VariantSubmitBodies.Last());
                Assert(useSubmit.Contains("\"mode\":\"use\"") && useSubmit.Contains("\"kind\":\"version\"") && useSubmit.Contains("\"versionId\":\"v-2\""),
                    "use request names the exact existing version");
                Assert(server.TemplateVariantCalls == 0, "existing version result is not replaced by the template");
                Assert(HasId(coach, "CoachVariantNext") || HasId(coach, "CoachVariantSubmit"), "reused result is answerable");
            }
            finally
            {
                DisposeShell(main);
            }
        }

        private static void TrashViewChecks()
        {
            using var server = new FakePracticeServer();
            server.SeedTrash("一次函数复习会话", daysRemaining: 12);
            server.SeedTrash("二次函数整理摘录", kind: "notebook_entry", daysRemaining: 2, expiringSoon: true);
            var (main, _) = CreateShell(server, teacher: false);
            try
            {
                ClickButton(main.TrashButton);
                Pump(250);
                WaitUntil(() => main.Trash.IsVisible && main.Trash.LoadedCount == 2, 8000, "recycle bin list loaded in the original window");
                Assert(!main.TaskArea.IsVisible, "recycle bin replaces the task page");
                Assert(server.Log.Any(l => l == "GET /round2/trash"), "list requested from the recycle bin service");
                var text = VisualText(main.Trash);
                Assert(text.Contains("一次函数复习会话") && text.Contains("二次函数整理摘录"), "deleted titles listed");
                Assert(text.Contains("即将到期"), "expiring-soon badge shown");
                Assert(text.Contains("剩余约 12 天"), "remaining days shown");
                Assert(text.Contains("类型：会话") && text.Contains("类型：整理本摘录"), "source kind shown");
                Assert(text.Contains("到期时间："), "expiry time shown");
                Assert(FindButton(main.Trash, "TrashRestore_0")?.IsEnabled == true && FindButton(main.Trash, "TrashPurge_0")?.IsEnabled == true,
                    "restore and permanent delete actions present for the first row");
                Assert(FindButton(main.Trash, "TrashRestore_1")?.IsEnabled == true, "second row has restore action");

                // 恢复第一条：提示并刷新列表。
                ClickId(main.Trash, "TrashRestore_0");
                WaitUntil(() => server.TrashRestores.Count == 1 && main.Trash.LoadedCount == 1, 8000, "restore refreshes the list");
                Assert(main.Trash.CurrentMessage.Contains("已恢复") && main.Trash.CurrentMessage.Contains("一次函数复习会话"),
                    $"restore result is explained: {main.Trash.CurrentMessage}");
                var restoredText = VisualText(main.Trash);
                Assert(!restoredText.Contains("类型：会话") && restoredText.Contains("二次函数整理摘录"), "restored item leaves the bin");

                // 保留天数设置：先非法值提示、再合法值保存并刷新。
                var box = FindId<TextBox>(main.Trash, "TrashRetentionBox");
                box.Text = "0";
                ClickId(main.Trash, "TrashRetentionSave");
                Pump(250);
                Assert(main.Trash.CurrentMessage.Contains("保留天数需为 1 到 365 之间的整数"), $"invalid retention is rejected locally: {main.Trash.CurrentMessage}");
                Assert(server.TrashRetentionDays == 30, "invalid retention never reaches the service");
                box.Text = "45";
                ClickId(main.Trash, "TrashRetentionSave");
                WaitUntil(() => server.TrashRetentionDays == 45 && main.Trash.CurrentMessage.Contains("已保存"), 8000, "valid retention saved");
                Assert(main.Trash.CurrentMessage.Contains("回收站保留 45 天"), $"retention message: {main.Trash.CurrentMessage}");
                Assert(FindId<TextBox>(main.Trash, "TrashRetentionBox").Text == "45", "retention box reflects the saved value");

                // 彻底删除：第一次点击只进入确认态，第二次才真正调用。
                var purgeBefore = server.TrashPurges.Count;
                ClickId(main.Trash, "TrashPurge_0");
                WaitUntil(() => main.Trash.CurrentMessage.Contains("再次点击"), 8000, "first permanent-delete click asks for a second confirmation");
                Assert(server.TrashPurges.Count == purgeBefore, "first click does not purge");
                Assert(main.Trash.LoadedCount == 1, "item remains listed while awaiting confirmation");
                var armed = FindButton(main.Trash, "TrashPurge_0") ?? throw new Exception("armed purge button missing");
                Assert(((armed.Content as string) ?? "").Contains("确认彻底删除"), $"armed button is relabelled: {armed.Content}");
                ClickButton(armed);
                WaitUntil(() => server.TrashPurges.Count == purgeBefore + 1 && main.Trash.LoadedCount == 0, 8000, "second click permanently deletes the item");
                Assert(main.Trash.CurrentMessage.Contains("已彻底删除") && main.Trash.CurrentMessage.Contains("独立的学习记忆、摘录与归档不受影响"),
                    $"purge result explained: {main.Trash.CurrentMessage}");
                Assert(HasId(main.Trash, "TrashEmpty"), "empty state shown after the bin is emptied");
                Assert(VisualText(main.Trash).Contains("共 0 条"), "summary shows the empty count");

                // 返回原任务页。
                ClickId(main.Trash, "TrashBack");
                Pump(250);
                WaitUntil(() => main.TaskArea.IsVisible && !main.Trash.IsVisible, 6000, "back from the recycle bin restores the task page");
            }
            finally
            {
                DisposeShell(main);
            }
        }

        private static void TrashExpiryAndIsolationChecks()
        {
            using var server = new FakePracticeServer();
            server.SeedTrash("过期会话", expired: true, daysRemaining: 0);
            server.SeedTrash("到期清理会话", expireOnCleanup: true, daysRemaining: 0);
            server.SeedTrash("保留会话", daysRemaining: 10);
            var (student, _) = CreateShell(server, teacher: false);
            try
            {
                ClickButton(student.TrashButton);
                Pump(250);
                WaitUntil(() => student.Trash.IsVisible && student.Trash.LoadedCount == 2, 8000, "expired entry is purged while listing");
                var text = VisualText(student.Trash);
                Assert(!text.Contains("过期会话"), "expired entry no longer listed");
                Assert(text.Contains("到期清理会话") && text.Contains("保留会话"), "remaining entries listed");
                var before = server.TrashItems.Count;
                Assert(before == 2, $"server removed the expired entry: {before}");

                ClickId(student.Trash, "TrashCleanup");
                WaitUntil(() => server.TrashItems.Count == 1 && student.Trash.LoadedCount == 1, 8000, "cleanup removes the entry expiring now");
                Assert(server.TrashCleanupCalls == 1, "cleanup requested once");
                Assert(student.Trash.CurrentMessage.Contains("已彻底删除 1 个到期条目"), $"cleanup result explained: {student.Trash.CurrentMessage}");
                var afterCleanup = VisualText(student.Trash);
                Assert(afterCleanup.Contains("保留会话") && !afterCleanup.Contains("到期清理会话"), "only the unexpired entry remains");

                // 清理失败（条目在读取前被移除）不应破坏列表：服务端返回剩余条目。
                ClickId(student.Trash, "TrashCleanup");
                WaitUntil(() => server.TrashCleanupCalls == 2, 8000, "second cleanup runs");
                Pump(250);
                Assert(student.Trash.CurrentMessage.Contains("没有到期的回收站条目"), $"empty cleanup is explained: {student.Trash.CurrentMessage}");
                Assert(student.Trash.LoadedCount == 1 && VisualText(student.Trash).Contains("保留会话"), "failed cleanup leaves the remaining entry intact");
            }
            finally
            {
                DisposeShell(student);
            }

            // 教师账户进入同一回收站页面：只显示本账户服务端返回的条目，可恢复。
            server.TrashItems.Clear();
            server.SeedTrash("教师归档会话", kind: "studio_session", daysRemaining: 5);
            var teacherItemId = server.TrashItems.Single().Id;
            var (teacher, _) = CreateShell(server, teacher: true);
            try
            {
                ClickButton(teacher.TrashButton);
                Pump(250);
                WaitUntil(() => teacher.Trash.IsVisible && teacher.Trash.LoadedCount == 1, 8000, "teacher recycle bin lists the teacher entry");
                var teacherText = VisualText(teacher.Trash);
                Assert(teacherText.Contains("教师归档会话"), "teacher sees their own deleted entry");
                ClickId(teacher.Trash, "TrashRestore_0");
                WaitUntil(() => server.TrashRestores.Count == 1 && teacher.Trash.LoadedCount == 0, 8000, "teacher restores the entry");
                Assert(server.TrashRestores.Last() == teacherItemId, "restore request posted for the teacher's entry");
                Assert(teacher.Trash.CurrentMessage.Contains("已恢复") && teacher.Trash.CurrentMessage.Contains("教师归档会话"),
                    $"teacher restore explained: {teacher.Trash.CurrentMessage}");
            }
            finally
            {
                DisposeShell(teacher);
            }
        }
    }
}
