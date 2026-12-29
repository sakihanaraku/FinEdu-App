using System.Text.Json;

namespace Round2Checks;

// 6A/6B/6C 的隔离假服务：内存保存成果版本、草稿与修改审阅记录。
// 只模拟外部契约（版本编号、采用、草稿修订、预览/应用/撤销），业务规则本身由后端测试覆盖。
internal static partial class Program
{
    private sealed partial class FakePracticeServer
    {
        public List<Dictionary<string, object?>> OutcomeVersions { get; } = new();
        public List<Dictionary<string, object?>> OutcomeProposals { get; } = new();
        public Dictionary<string, Dictionary<string, object?>> OutcomeDrafts { get; } = new();
        public int OutcomeDraftPuts { get; set; }
        public bool OutcomeFailDraftSave { get; set; }
        public bool OutcomeAiGarbage { get; set; }
        public bool OutcomeAiOccurrence { get; set; }
        /// <summary>6C：AI 修改建议任务保持在途，供“等待回复期间手改/切课题”测试后再手动完成。</summary>
        public bool OutcomeAiHold { get; set; }
        public bool OutcomeStageAiFail { get; set; }
        public Dictionary<string, Dictionary<string, object?>> OutcomeBindings { get; } = new();
        public Dictionary<string, Dictionary<string, object?>> OutcomeStageConfirms { get; } = new();
        public Dictionary<string, Dictionary<string, object?>> OutcomeGenTasks { get; } = new();
        public bool OutcomeLessonJobHold { get; set; }

        internal string LatestLessonGenJobId()
        {
            lock (gate)
                return jobs.LastOrDefault(j => j.Kind == "chat" && j.Mode == "lesson" && j.Answer.Contains("模拟新版教案"))?.Id ?? "";
        }

        internal void CompleteOutcomeJob(string id, string? answer = null)
        {
            lock (gate)
            {
                var job = jobs.FirstOrDefault(j => j.Id == id) ?? throw new Exception("Unknown job: " + id);
                job.State = "completed";
                if (!string.IsNullOrEmpty(answer)) job.Answer = answer;
            }
        }

        internal void EndOutcomeJob(string id, string state)
        {
            lock (gate)
            {
                var job = jobs.FirstOrDefault(j => j.Id == id) ?? throw new Exception("Unknown job: " + id);
                job.State = state;
                job.Error = "模拟模型" + state;
            }
        }
        // 6C 假模型返回：一条正确锚点的 replace、一条 insert、一条锚点对不上的 replace（客户端应丢弃后者）。
        private const string OutcomeEditFixture = "{\"edits\":[{\"op\":\"replace\",\"index\":4,\"find\":\"段落五：课堂小结、分层作业与预习任务\",\"text\":\"段落五：课堂小结（含易错提醒）、分层作业与预习任务\"},{\"op\":\"insert\",\"index\":3,\"find\":\"\",\"text\":\"插入：用待定系数法解一道变式题\"},{\"op\":\"replace\",\"index\":5,\"find\":\"不存在的误引段落\",\"text\":\"不应被采用\"}]}";
        // 6C 同文第二处替换：原文第 2、4 段相同，只改第 2 处（occurrence=2）。
        private const string OutcomeOccurrenceFixture = "{\"edits\":[{\"op\":\"replace\",\"index\":3,\"find\":\"同文段落：用待定系数法求二次函数解析式。\",\"text\":\"同文段落（第二处）：先设交点式，再代入已知点求解。\",\"occurrence\":2}]}";
        private int outcomeSeq;

        private string OutcomeId(string prefix) => $"{prefix}-fake-{++outcomeSeq}";
        private string OutcomeStamp() => DateTime.UtcNow.AddSeconds(++outcomeSeq).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

        private static string OutcomeErr(string detail, string code) =>
            JsonSerializer.Serialize(new Dictionary<string, object?> { ["detail"] = detail, ["code"] = code });

        private List<Dictionary<string, object?>> OutcomeVersionsFor(string pid) =>
            OutcomeVersions.Where(v => (string?)v["projectId"] == pid).ToList();

        private Dictionary<string, object?>? OutcomeAdoptedFor(string pid, string kind) =>
            OutcomeVersions.LastOrDefault(v => (string?)v["projectId"] == pid && (string?)v["kind"] == kind
                && (string?)v.GetValueOrDefault("classId") == "" && v.TryGetValue("adopted", out var a) && a is true);

        internal Dictionary<string, object?> OutcomeAdoptionsFor(string pid)
        {
            var lesson = OutcomeAdoptedFor(pid, "lesson");
            var exercise = OutcomeAdoptedFor(pid, "exercise");
            return new Dictionary<string, object?>
            {
                ["projectId"] = pid, ["lesson"] = lesson, ["exercise"] = exercise,
                ["notice"] = ReusePairNotice(lesson, exercise),
            };
        }

        internal Dictionary<string, object?> OutcomeCreateVersion(string pid, string kind, string title, string content, string source, bool adopt,
            string genTaskId = "", string classId = "", string adaptedFrom = "", string explicitBasedOn = "")
        {
            var number = OutcomeVersions.Count(v => (string?)v["projectId"] == pid && (string?)v["kind"] == kind
                && (string?)v.GetValueOrDefault("classId") == classId) + 1;
            // 6A：练习/复测成果记录生成时已绑定的教案版本；之后教案再出新版不改写此来源。
            var boundLessonId = "";
            var boundLessonNumber = 0;
            var boundLessonTitle = "";
            if (explicitBasedOn.Length > 0)
            {
                var explicitLesson = OutcomeVersions.FirstOrDefault(v => (string?)v["id"] == explicitBasedOn && (string?)v["kind"] == "lesson");
                if (explicitLesson != null)
                {
                    boundLessonId = explicitBasedOn;
                    boundLessonNumber = (int)explicitLesson["number"]!;
                    boundLessonTitle = (string?)explicitLesson["title"] ?? "";
                }
            }
            else if (kind is "exercise" or "review")
            {
                OutcomeRefreshBindings(pid);
                var bdoc = OutcomeBindingDoc(pid);
                if (bdoc["stages"] is Dictionary<string, object?> bstages &&
                    bstages.TryGetValue(kind, out var braw) && braw is Dictionary<string, object?> brec &&
                    !string.IsNullOrEmpty((string?)brec.GetValueOrDefault("boundVersionId")))
                {
                    var lesson = OutcomeVersions.FirstOrDefault(v => (string?)v["id"] == (string?)brec["boundVersionId"] && (string?)v["kind"] == "lesson");
                    if (lesson != null)
                    {
                        boundLessonId = (string?)lesson["id"] ?? "";
                        boundLessonNumber = (int)lesson["number"]!;
                        boundLessonTitle = (string?)lesson["title"] ?? "";
                    }
                }
            }
            var doc = new Dictionary<string, object?>
            {
                ["id"] = OutcomeId("ver"), ["projectId"] = pid, ["kind"] = kind, ["classId"] = classId, ["number"] = number,
                ["title"] = title, ["content"] = content, ["subject"] = "", ["grade"] = "",
                ["source"] = source, ["basedOnVersionId"] = boundLessonId, ["basedOnLessonVersionId"] = boundLessonId,
                ["basedOnLessonNumber"] = boundLessonNumber, ["basedOnLessonTitle"] = boundLessonTitle,
                ["adopted"] = false, ["adoptedAt"] = "", ["adaptedFrom"] = adaptedFrom, ["generatedByTaskId"] = genTaskId,
                ["createdAt"] = OutcomeStamp(), ["updatedAt"] = OutcomeStamp(),
            };
            OutcomeVersions.Add(doc);
            if (adopt) OutcomeAdoptVersion(doc);
            if (genTaskId.Length > 0 && OutcomeGenTasks.TryGetValue(genTaskId, out var genTask) && (string?)genTask["projectId"] == pid)
            {
                genTask["state"] = "completed";
                genTask["versionId"] = doc["id"];
            }
            OutcomeRefreshBindings(pid);
            return doc;
        }

        private Dictionary<string, object?> OutcomeAdoptVersion(Dictionary<string, object?> target)
        {
            var pid = (string?)target["projectId"] ?? "";
            var kind = (string?)target["kind"] ?? "";
            var previous = "";
            foreach (var v in OutcomeVersions)
            {
                if ((string?)v["projectId"] != pid || (string?)v["kind"] != kind) continue;
                if ((string?)v.GetValueOrDefault("classId") != (string?)target.GetValueOrDefault("classId")) continue;
                if (ReferenceEquals(v, target)) continue;
                if (v.TryGetValue("adopted", out var a) && a is true) previous = (string?)v["id"] ?? "";
                v["adopted"] = false;
                v["adoptedAt"] = "";
            }
            target["adopted"] = true;
            target["adoptedAt"] = OutcomeStamp();
            OutcomeRefreshBindings(pid);
            return new Dictionary<string, object?> { ["adopted"] = target, ["previousAdoptedId"] = previous, ["adoptions"] = OutcomeAdoptionsFor(pid) };
        }

        private Dictionary<string, object?> OutcomeBindingDoc(string pid)
        {
            if (!OutcomeBindings.TryGetValue(pid, out var doc))
            {
                doc = new Dictionary<string, object?> { ["projectId"] = pid, ["stages"] = new Dictionary<string, object?>() };
                OutcomeBindings[pid] = doc;
            }
            return doc;
        }

        private void OutcomeRefreshBindings(string pid)
        {
            var doc = OutcomeBindingDoc(pid);
            if ((doc["stages"] is not Dictionary<string, object?> stages)) return;
            foreach (var stage in new[] { "exercise", "review" })
            {
                if (!stages.TryGetValue(stage, out var raw) || raw is not Dictionary<string, object?> rec) continue;
                if (!string.IsNullOrEmpty((string?)rec.GetValueOrDefault("boundVersionId"))) continue;
                var mode = (string?)rec.GetValueOrDefault("mode") ?? "";
                Dictionary<string, object?>? target = null;
                if (mode == "adopted") target = OutcomeAdoptedFor(pid, "lesson");
                else if (mode == "version")
                {
                    // 2C：只认被选中的在途任务自己的产出（generatedByTaskId），不按版本序号认领。
                    var tid = rec.GetValueOrDefault("waitTaskId") as string ?? "";
                    var paused = false;
                    var reason = "";
                    if (tid.Length == 0 || !OutcomeGenTasks.TryGetValue(tid, out var task) || (string?)task["projectId"] != pid || (string?)task["kind"] != "lesson")
                    {
                        paused = true; reason = "尚未选定在途的教案生成任务；不会按版本序号自动顶替。";
                    }
                    else
                    {
                        var tstate = (string?)task["state"] ?? "";
                        if (tstate == "failed") { paused = true; reason = "所选教案生成任务已失败，本次等待已暂停；不会用其它任务的结果替代，请重新选择要等待的任务。"; }
                        else if (tstate == "cancelled") { paused = true; reason = "所选教案生成任务已取消，本次等待已暂停；不会用其它任务的结果替代，请重新选择要等待的任务。"; }
                        else if (tstate == "completed")
                        {
                            target = OutcomeVersions.FirstOrDefault(v => (string?)v["projectId"] == pid && (string?)v["kind"] == "lesson" && (string?)v.GetValueOrDefault("generatedByTaskId") == tid);
                            if (target == null) { paused = true; reason = "所选生成任务已结束，但没有产出可绑定的教案版本；本次等待已暂停，请重新选择要等待的任务。"; }
                        }
                    }
                    rec["paused"] = paused;
                    rec["pauseReason"] = reason;
                }
                if (target == null) continue;
                rec["mode"] = mode;
                rec["boundVersionId"] = target["id"];
                rec["boundVersionNumber"] = target["number"];
                rec["boundTitle"] = target["title"];
                rec["boundAdopted"] = target["adopted"] is true;
                rec["boundAt"] = OutcomeStamp();
                rec["updatedAt"] = OutcomeStamp();
            }
        }

        internal Dictionary<string, object?> OutcomeStageDependencies(string pid)
        {
            OutcomeRefreshBindings(pid);
            var doc = OutcomeBindingDoc(pid);
            var stages = doc["stages"] as Dictionary<string, object?> ?? new();
            var all = OutcomeVersionsFor(pid);
            var adopted = OutcomeAdoptedFor(pid, "lesson");
            var rows = new List<Dictionary<string, object?>>();
            foreach (var stage in new[] { "exercise", "review" })
            {
                var rec = stages.TryGetValue(stage, out var r) && r is Dictionary<string, object?> rd ? rd : new Dictionary<string, object?>();
                var mode = (string?)rec.GetValueOrDefault("mode") ?? "";
                var expectedRaw = rec.GetValueOrDefault("expectedNumber");
                var expected = expectedRaw is int ei ? ei : int.TryParse(expectedRaw?.ToString() ?? "0", out var en) ? en : 0;
                var boundId = (string?)rec.GetValueOrDefault("boundVersionId") ?? "";
                var bound = all.FirstOrDefault(v => (string?)v["id"] == boundId && (string?)v["kind"] == "lesson");
                var conf = OutcomeStageConfirms.TryGetValue(pid, out var confs) && confs.TryGetValue(stage, out var c) && c is Dictionary<string, object?> cd ? cd : null;
                var confirmed = conf?["confirmed"] is true;
                rows.Add(new Dictionary<string, object?>
                {
                    ["stage"] = stage, ["label"] = stage == "exercise" ? "练习" : "复测", ["mode"] = mode, ["expectedNumber"] = expected,
                    ["status"] = bound != null ? "ready" : (mode.Length == 0 ? "unbound" : (rec.GetValueOrDefault("paused") is true ? "paused" : "waiting")),
                    ["waitTaskId"] = (string?)rec.GetValueOrDefault("waitTaskId") ?? "",
                    ["pauseReason"] = bound != null ? "" : ((string?)rec.GetValueOrDefault("pauseReason") ?? ""),
                    ["boundVersionId"] = bound == null ? "" : bound["id"], ["boundVersionNumber"] = bound == null ? 0 : bound["number"],
                    ["boundTitle"] = bound == null ? "" : bound["title"], ["boundAdopted"] = bound != null && bound["adopted"] is true,
                    ["basedOnLessonVersionId"] = bound == null ? "" : bound["basedOnLessonVersionId"],
                    ["confirmed"] = confirmed, ["confirmedAt"] = confirmed ? (conf?["confirmedAt"] ?? "") : "",
                    ["confirmedWithVersionId"] = confirmed ? (conf?["withVersionId"] ?? "") : "",
                    ["canStart"] = bound != null,
                    ["versions"] = all.Where(v => (string?)v["kind"] == stage).ToList(),
                });
            }
            return new Dictionary<string, object?>
            {
                ["projectId"] = pid,
                ["lessonVersions"] = all.Where(v => (string?)v["kind"] == "lesson").Select(v => new Dictionary<string, object?>
                {
                    ["id"] = v["id"], ["number"] = v["number"], ["title"] = v["title"], ["adopted"] = v["adopted"] is true, ["classId"] = v["classId"],
                }).ToList(),
                ["adoptedLessonVersionId"] = adopted == null ? "" : adopted["id"],
                ["adoptedLessonNumber"] = adopted == null ? 0 : adopted["number"],
                ["lessonTasks"] = OutcomeGenTasks.Values.Where(t => (string?)t["projectId"] == pid && (string?)t["kind"] == "lesson"
                        && ((string?)t["state"] == "running" || (string?)t["state"] == "completed"))
                    .Select(t => new Dictionary<string, object?>
                    {
                        ["taskId"] = t["taskId"], ["targetNumber"] = t["targetNumber"], ["state"] = t["state"], ["versionId"] = t["versionId"],
                    }).ToList(),
                ["stages"] = rows,
            };
        }

        private static string OutcomeApplyEdits(List<string> paras, List<Dictionary<string, object?>> chosen)
        {
            var byIndex = new Dictionary<int, List<Dictionary<string, object?>>>();
            foreach (var e in chosen)
            {
                var idx = (int)e["index"]!;
                if (!byIndex.TryGetValue(idx, out var list)) { list = new List<Dictionary<string, object?>>(); byIndex[idx] = list; }
                list.Add(e);
            }
            var outp = new List<string>();
            for (var i = -1; i < paras.Count; i++)
            {
                if (i >= 0)
                {
                    var done = false;
                    if (byIndex.TryGetValue(i, out var list))
                    {
                        foreach (var e in list)
                        {
                            var op = (string?)e["op"];
                            if (op == "replace") { outp.Add((string?)e["text"] ?? ""); done = true; }
                            else if (op == "delete") done = true;
                        }
                    }
                    if (!done) outp.Add(paras[i]);
                }
                if (byIndex.TryGetValue(i, out var inserts))
                {
                    foreach (var e in inserts)
                    {
                        if ((string?)e["op"] == "insert") outp.Add((string?)e["text"] ?? "");
                    }
                }
            }
            return string.Join("\n", outp);
        }

        private bool TryRouteRound2Outcomes(string method, string path, string body, ref int status, ref string json)
        {
            var p = path.Split('?')[0];
            const string root = "/round2/outcomes";
            if (!p.StartsWith(root, StringComparison.Ordinal)) return false;
            var sub = p.Substring(root.Length);
            JsonElement rootEl = default;
            if (!string.IsNullOrWhiteSpace(body))
            {
                try { using var doc = JsonDocument.Parse(body); rootEl = doc.RootElement.Clone(); }
                catch { rootEl = default; }
            }
            status = 200;

            if (sub.StartsWith("/projects/", StringComparison.Ordinal))
            {
                var rest = sub["/projects/".Length..];
                var slash = rest.IndexOf('/');
                var pid = slash < 0 ? rest : rest[..slash];
                var tail = slash < 0 ? "" : rest[slash..];

                if ((method == "POST" && tail == "/trash") || (method == "DELETE" && tail.Length == 0))
                    return FakeMoveOutcomeProjectToTrash(pid, rootEl, ref status, ref json);
                if (method == "GET" && tail == "/versions")
                {
                    var list = OutcomeVersionsFor(pid);
                    json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["projectId"] = pid, ["items"] = list, ["total"] = list.Count });
                    return true;
                }
                if (method == "POST" && tail == "/versions")
                {
                    var kind = TTxt(rootEl, "kind"); if (kind.Length == 0) kind = "lesson";
                    var title = TTxt(rootEl, "title"); if (title.Length == 0) title = "未命名成果";
                    var src = TTxt(rootEl, "source"); if (src.Length == 0) src = "manual";
                    var explicitBase = TTxt(rootEl, "basedOnVersionId");
                    var ver = OutcomeCreateVersion(pid, kind, title, TTxt(rootEl, "content"), src, TBool(rootEl, "adopt"),
                        TTxt(rootEl, "generatedByTaskId"), TTxt(rootEl, "classId"), TTxt(rootEl, "adaptedFrom"), explicitBase);
                    json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["version"] = ver });
                    return true;
                }
                if (method == "POST" && tail == "/adopt")
                {
                    var vid = TTxt(rootEl, "versionId");
                    var target = OutcomeVersions.FirstOrDefault(v => (string?)v["id"] == vid && (string?)v["projectId"] == pid);
                    if (target == null) { status = 404; json = OutcomeErr("未找到这个成果版本。", "not_found"); return true; }
                    json = JsonSerializer.Serialize(OutcomeAdoptVersion(target));
                    return true;
                }
                if (method == "GET" && tail == "/adoptions")
                {
                    json = JsonSerializer.Serialize(OutcomeAdoptionsFor(pid));
                    return true;
                }
                if (method == "GET" && tail == "/stages")
                {
                    json = JsonSerializer.Serialize(OutcomeStageDependencies(pid));
                    return true;
                }
                if (method == "POST" && tail == "/gen-tasks")
                {
                    var gtaskId = TTxt(rootEl, "taskId");
                    var gkind = TTxt(rootEl, "kind"); if (gkind.Length == 0) gkind = "lesson";
                    if (gtaskId.Length == 0) { status = 422; json = OutcomeErr("缺少任务标识。", "invalid"); return true; }
                    if (OutcomeGenTasks.TryGetValue(gtaskId, out var existingTask))
                    {
                        if ((string?)existingTask["projectId"] != pid || (string?)existingTask["kind"] != gkind)
                        { status = 409; json = OutcomeErr("该任务标识已用于其它成果生成，请重新提交。", "submission_reused"); return true; }
                        json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["task"] = existingTask, ["reused"] = true });
                        return true;
                    }
                    var runningCount = OutcomeGenTasks.Values.Count(t => (string?)t["projectId"] == pid && (string?)t["kind"] == gkind && (string?)t["state"] == "running");
                    var maxNumber = OutcomeVersions.Where(v => (string?)v["projectId"] == pid && (string?)v["kind"] == gkind
                            && string.IsNullOrEmpty((string?)v["classId"]))
                        .Select(v => (int)v["number"]!).DefaultIfEmpty(0).Max();
                    var gdoc = new Dictionary<string, object?>
                    {
                        ["taskId"] = gtaskId, ["projectId"] = pid, ["kind"] = gkind, ["state"] = "running",
                        ["targetNumber"] = maxNumber + 1 + runningCount, ["versionId"] = "", ["reason"] = "",
                    };
                    OutcomeGenTasks[gtaskId] = gdoc;
                    json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["task"] = gdoc, ["reused"] = false });
                    return true;
                }
                if (method == "POST" && tail.StartsWith("/gen-tasks/", StringComparison.Ordinal) && tail.EndsWith("/finish", StringComparison.Ordinal))
                {
                    var gtaskId = tail["/gen-tasks/".Length..^"/finish".Length];
                    if (!OutcomeGenTasks.TryGetValue(gtaskId, out var gtask) || (string?)gtask["projectId"] != pid)
                    { status = 404; json = OutcomeErr("未找到这个生成任务。", "not_found"); return true; }
                    var gstate = TTxt(rootEl, "state");
                    if (gstate != "failed" && gstate != "cancelled")
                    { status = 422; json = OutcomeErr("任务状态无效。", "invalid"); return true; }
                    if ((string?)gtask["state"] != "completed") { gtask["state"] = gstate; gtask["reason"] = TTxt(rootEl, "reason"); }
                    json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["task"] = gtask, ["dependencies"] = OutcomeStageDependencies(pid) });
                    return true;
                }
                if ((method == "POST" || method == "DELETE") && tail.StartsWith("/stages/", StringComparison.Ordinal))
                {
                    var stageParts = tail["/stages/".Length..].Split('/');
                    if (stageParts.Length == 2 && (stageParts[0] == "exercise" || stageParts[0] == "review"))
                    {
                        var stage = stageParts[0];
                        var doc = OutcomeBindingDoc(pid);
                        var stages = (Dictionary<string, object?>)doc["stages"]!;
                        if (stageParts[1] == "binding")
                        {
                            if (method == "DELETE")
                            {
                                stages[stage] = new Dictionary<string, object?> { ["mode"] = "", ["expectedNumber"] = 0, ["boundVersionId"] = "", ["waitTaskId"] = "", ["paused"] = false, ["pauseReason"] = "" };
                                if (OutcomeStageConfirms.TryGetValue(pid, out var dconfs) && dconfs is Dictionary<string, object?>) dconfs.Remove(stage);
                                var cleared = OutcomeStageDependencies(pid);
                                json = JsonSerializer.Serialize(new Dictionary<string, object?>
                                {
                                    ["projectId"] = pid, ["cleared"] = true, ["dependencies"] = cleared,
                                    ["binding"] = ((List<Dictionary<string, object?>>)cleared["stages"]!).First(x => (string?)x["stage"] == stage),
                                });
                                return true;
                            }
                            var mode = TTxt(rootEl, "mode"); if (mode != "adopted" && mode != "version") { status = 422; json = OutcomeErr("阶段依据方式无效。", "invalid"); return true; }
                            var expected = 0;
                            var waitTaskId = "";
                            if (mode == "version")
                            {
                                waitTaskId = TTxt(rootEl, "taskId");
                                if (waitTaskId.Length == 0) { status = 422; json = OutcomeErr("等待生成中的版本必须先选定一个正在进行的生成任务（taskId）。", "invalid"); return true; }
                                if (!OutcomeGenTasks.TryGetValue(waitTaskId, out var gtask) || (string?)gtask["projectId"] != pid
                                    || (string?)gtask["kind"] != "lesson"
                                    || ((string?)gtask["state"] != "running" && (string?)gtask["state"] != "completed"))
                                { status = 409; json = OutcomeErr("所选生成任务已不可用，请重新选择要等待的任务。", "dependency_unavailable"); return true; }
                                expected = (int)gtask["targetNumber"]!;
                            }
                            if (stages.TryGetValue(stage, out var existing) && existing is Dictionary<string, object?> er && !string.IsNullOrEmpty((string?)er.GetValueOrDefault("boundVersionId")) && !TBool(rootEl, "rebind"))
                            {
                                var unchanged = OutcomeStageDependencies(pid);
                                json = JsonSerializer.Serialize(new Dictionary<string, object?>
                                {
                                    ["projectId"] = pid, ["unchanged"] = true, ["dependencies"] = unchanged,
                                    ["binding"] = ((List<Dictionary<string, object?>>)unchanged["stages"]!).First(x => (string?)x["stage"] == stage),
                                });
                                return true;
                            }
                            stages[stage] = new Dictionary<string, object?>
                            {
                                ["mode"] = mode, ["expectedNumber"] = expected, ["boundVersionId"] = "",
                                ["waitTaskId"] = waitTaskId, ["paused"] = false, ["pauseReason"] = "",
                            };
                            if (OutcomeStageConfirms.TryGetValue(pid, out var confs) && confs is Dictionary<string, object?>) confs.Remove(stage);
                            var deps = OutcomeStageDependencies(pid);
                            json = JsonSerializer.Serialize(new Dictionary<string, object?>
                            {
                                ["projectId"] = pid, ["unchanged"] = false, ["dependencies"] = deps,
                                ["binding"] = ((List<Dictionary<string, object?>>)deps["stages"]!).First(x => (string?)x["stage"] == stage),
                            });
                            return true;
                        }
                        if (stageParts[1] == "confirm")
                        {
                            var deps = OutcomeStageDependencies(pid);
                            var row = ((List<Dictionary<string, object?>>)deps["stages"]!).First(x => (string?)x["stage"] == stage);
                            if (TBool(rootEl, "confirmed") && row["status"] as string != "ready")
                            {
                                status = 409; json = OutcomeErr("所选教案版本尚未就绪，不能确认这一阶段。", "stage_waiting"); return true;
                            }
                            if (!OutcomeStageConfirms.TryGetValue(pid, out var confs)) { confs = new(); OutcomeStageConfirms[pid] = confs; }
                            confs[stage] = new Dictionary<string, object?>
                            {
                                ["confirmed"] = TBool(rootEl, "confirmed"), ["confirmedAt"] = OutcomeStamp(),
                                ["withVersionId"] = TBool(rootEl, "confirmed") ? row["boundVersionId"] : "",
                            };
                            json = JsonSerializer.Serialize(OutcomeStageDependencies(pid));
                            return true;
                        }
                    }
                }
                if (method == "GET" && tail == "/draft")
                {
                    OutcomeDrafts.TryGetValue(pid, out var dr);
                    json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["projectId"] = pid, ["draft"] = dr, ["exists"] = dr != null });
                    return true;
                }
                if (method == "PUT" && tail == "/draft")
                {
                    if (OutcomeFailDraftSave) { status = 500; json = OutcomeErr("模拟自动保存失败，请重试。", "internal"); return true; }
                    OutcomeDrafts.TryGetValue(pid, out var dr);
                    var baseRev = TInt(rootEl, "baseRevision");
                    var curRev = dr == null ? 0 : (int)dr["revision"]!;
                    if (baseRev != curRev)
                    {
                        status = 409; json = OutcomeErr("草稿已在别处更新（修订不一致），请重新载入。", "draft_conflict");
                        return true;
                    }
                    var content = TTxt(rootEl, "content");
                    var doc = dr ?? new Dictionary<string, object?>
                    {
                        ["id"] = pid, ["projectId"] = pid, ["baseVersionId"] = "", ["lastConfirmedVersionId"] = "",
                        ["lastConfirmedRevision"] = -1, ["lastConfirmedContent"] = "", ["createdAt"] = OutcomeStamp(),
                    };
                    doc["content"] = content;
                    doc["revision"] = curRev + 1;
                    doc["autoSaved"] = TBool(rootEl, "autoSaved");
                    var bv = TTxt(rootEl, "baseVersionId"); if (bv.Length > 0) doc["baseVersionId"] = bv;
                    doc["updatedAt"] = OutcomeStamp();
                    OutcomeDrafts[pid] = doc;
                    OutcomeDraftPuts++;
                    json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["saved"] = true, ["draft"] = doc });
                    return true;
                }
                if (method == "POST" && tail == "/draft/confirm")
                {
                    if (!OutcomeDrafts.TryGetValue(pid, out var dr)) { status = 404; json = OutcomeErr("当前课题还没有草稿。", "not_found"); return true; }
                    var kind = TTxt(rootEl, "kind"); if (kind.Length == 0) kind = "lesson";
                    var rev = (int)dr["revision"]!;
                    var content = (string?)dr["content"] ?? "";
                    var lastId = (string?)dr["lastConfirmedVersionId"] ?? "";
                    if (lastId.Length > 0 && (int)dr["lastConfirmedRevision"]! == rev && (string?)dr["lastConfirmedContent"] == content)
                    {
                        var existing = OutcomeVersions.FirstOrDefault(v => (string?)v["id"] == lastId);
                        json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["created"] = false, ["alreadyConfirmed"] = true, ["version"] = existing, ["draft"] = dr, ["adoptions"] = OutcomeAdoptionsFor(pid) });
                        return true;
                    }
                    var title = TTxt(rootEl, "title"); if (title.Length == 0) title = "未命名成果";
                    var ver = OutcomeCreateVersion(pid, kind, title, content, "edit", TBool(rootEl, "adopt"));
                    dr["revision"] = rev + 1;
                    dr["lastConfirmedVersionId"] = ver["id"];
                    dr["lastConfirmedRevision"] = (int)dr["revision"]!;
                    dr["lastConfirmedContent"] = content;
                    dr["autoSaved"] = false;
                    dr["updatedAt"] = OutcomeStamp();
                    OutcomeDrafts[pid] = dr;
                    json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["created"] = true, ["alreadyConfirmed"] = false, ["version"] = ver, ["draft"] = dr, ["adoptions"] = OutcomeAdoptionsFor(pid) });
                    return true;
                }
                if (method == "POST" && tail == "/draft/revert")
                {
                    var vid = TTxt(rootEl, "versionId");
                    var ver = OutcomeVersions.FirstOrDefault(v => (string?)v["id"] == vid && (string?)v["projectId"] == pid);
                    if (ver == null) { status = 404; json = OutcomeErr("未找到这个成果版本。", "not_found"); return true; }
                    OutcomeDrafts.TryGetValue(pid, out var dr);
                    var doc = dr ?? new Dictionary<string, object?>
                    {
                        ["id"] = pid, ["projectId"] = pid, ["revision"] = 0, ["autoSaved"] = false,
                        ["lastConfirmedVersionId"] = "", ["lastConfirmedRevision"] = -1, ["lastConfirmedContent"] = "", ["createdAt"] = OutcomeStamp(),
                    };
                    doc["content"] = (string?)ver["content"] ?? "";
                    doc["revision"] = (dr == null ? 0 : (int)dr["revision"]!) + 1;
                    doc["baseVersionId"] = vid;
                    doc["autoSaved"] = false;
                    doc["updatedAt"] = OutcomeStamp();
                    OutcomeDrafts[pid] = doc;
                    json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["draft"] = doc, ["baseVersion"] = ver });
                    return true;
                }
                if (method == "POST" && tail == "/proposals")
                {
                    if (!OutcomeDrafts.TryGetValue(pid, out var dr)) { status = 404; json = OutcomeErr("当前课题还没有草稿。", "not_found"); return true; }
                    var curRev = (int)dr["revision"]!;
                    if (rootEl.ValueKind == JsonValueKind.Object && rootEl.TryGetProperty("baseRevision", out _) && TInt(rootEl, "baseRevision") != curRev)
                    {
                        status = 409; json = OutcomeErr("草稿已变化，请重新载入后再生成预览。", "proposal_stale"); return true;
                    }
                    var content = (string?)dr["content"] ?? "";
                    var paras = content.Length == 0 ? new List<string>() : content.Split('\n').ToList();
                    var edits = new List<Dictionary<string, object?>>();
                    var ids = new HashSet<string>();
                    var seen = new HashSet<string>();
                    if (rootEl.ValueKind == JsonValueKind.Object && rootEl.TryGetProperty("edits", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        var n = 0;
                        foreach (var e in arr.EnumerateArray())
                        {
                            n++;
                            var id = TTxt(e, "id"); if (id.Length == 0) id = "e" + n;
                            var op = TTxt(e, "op");
                            var index = TInt(e, "index");
                            var find = TTxt(e, "find");
                            var text = TTxt(e, "text");
                            var occurrence = TInt(e, "occurrence");
                            if (op == "insert")
                            {
                                if (index < -1 || index >= paras.Count || text.Length == 0) { status = 422; json = OutcomeErr("插入建议的下标或内容无效。", "invalid_edit"); return true; }
                                if (occurrence != 0) { status = 422; json = OutcomeErr("insert 不支持同文第 N 处。", "invalid_edit"); return true; }
                                if (!seen.Add("insert:" + index)) { status = 409; json = OutcomeErr("同一位置存在重复的插入建议。", "overlapping_edit"); return true; }
                            }
                            else if (op == "replace" || op == "delete")
                            {
                                if (occurrence > 0)
                                {
                                    if (find.Length == 0) { status = 422; json = OutcomeErr("按同文第 N 处定位时原文不能为空。", "invalid_edit"); return true; }
                                    var hits = new List<int>();
                                    for (var j = 0; j < paras.Count; j++) if (paras[j] == find) hits.Add(j);
                                    if (hits.Count < occurrence) { status = 409; json = OutcomeErr("原段落已变化或该处原文不存在；未做任何修改。", "anchor_mismatch"); return true; }
                                    if (index >= 0 && index != hits[occurrence - 1]) { status = 409; json = OutcomeErr("建议的位置与同文出现次数不一致；未做任何修改。", "anchor_mismatch"); return true; }
                                    index = hits[occurrence - 1];
                                }
                                if (index < 0 || index >= paras.Count) { status = 422; json = OutcomeErr("修改建议的段落下标超出范围。", "invalid_edit"); return true; }
                                if (paras[index] != find) { status = 409; json = OutcomeErr("原段落已变化，锚点不匹配；未做任何修改。", "anchor_mismatch"); return true; }
                                if (op == "replace" && text.Length == 0) { status = 422; json = OutcomeErr("替换建议的新文字不能为空。", "invalid_edit"); return true; }
                                if (!seen.Add("modify:" + index)) { status = 409; json = OutcomeErr("同一段落存在重叠或重复的修改建议。", "overlapping_edit"); return true; }
                            }
                            else { status = 422; json = OutcomeErr("不支持的修改操作。", "invalid_edit"); return true; }
                            if (!ids.Add(id)) { status = 422; json = OutcomeErr("修改项编号重复。", "invalid_edit"); return true; }
                            edits.Add(new Dictionary<string, object?> { ["id"] = id, ["op"] = op, ["index"] = index, ["find"] = find, ["text"] = text, ["occurrence"] = occurrence });
                        }
                    }
                    if (edits.Count == 0) { status = 422; json = OutcomeErr("修改建议至少需要一条。", "invalid_edit"); return true; }
                    var prop = new Dictionary<string, object?>
                    {
                        ["id"] = OutcomeId("prop"), ["projectId"] = pid, ["mode"] = edits.Count > 1 ? "whole" : "local",
                        ["draftRevision"] = curRev, ["baseDraft"] = content, ["edits"] = edits,
                        ["appliedIds"] = new List<string>(), ["ignoredIds"] = new List<string>(), ["status"] = "preview", ["undo"] = null,
                        ["decisions"] = new Dictionary<string, object?>(), ["pendingIds"] = edits.Select(e => (string)e["id"]!).ToList(), ["acceptedIds"] = new List<string>(),
                        ["createdAt"] = OutcomeStamp(), ["updatedAt"] = OutcomeStamp(),
                    };
                    OutcomeProposals.Add(prop);
                    json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["proposal"] = prop, ["draft"] = dr });
                    return true;
                }
                return false;
            }

            if (sub.StartsWith("/proposals/", StringComparison.Ordinal))
            {
                var rest = sub["/proposals/".Length..];
                var slash = rest.IndexOf('/');
                var propId = slash < 0 ? rest : rest[..slash];
                var tail = slash < 0 ? "" : rest[slash..];
                var prop = OutcomeProposals.FirstOrDefault(x => (string?)x["id"] == propId);
                if (prop == null) { status = 404; json = OutcomeErr("未找到这条修改建议。", "not_found"); return true; }
                var pid = (string?)prop["projectId"] ?? "";
                OutcomeDrafts.TryGetValue(pid, out var dr);
                if (method == "GET" && tail.Length == 0)
                {
                    json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["proposal"] = prop, ["draft"] = dr });
                    return true;
                }
                if (method == "POST" && tail == "/cancel")
                {
                    var st = (string?)prop["status"];
                    if (st == "applied") { status = 409; json = OutcomeErr("已应用的修改不能取消，请先撤销。", "conflict"); return true; }
                    if (st == "preview") { prop["status"] = "cancelled"; prop["updatedAt"] = OutcomeStamp(); }
                    json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["cancelled"] = true, ["proposal"] = prop, ["draft"] = dr });
                    return true;
                }
                if (method == "POST" && tail == "/decide")
                {
                    if (dr == null) { status = 404; json = OutcomeErr("当前课题还没有草稿。", "not_found"); return true; }
                    var st = (string?)prop["status"];
                    var edits = (List<Dictionary<string, object?>>)prop["edits"]!;
                    var allIds = edits.Select(e => (string)e["id"]!).ToList();
                    if (st == "applied")
                    {
                        json = JsonSerializer.Serialize(new Dictionary<string, object?>
                        {
                            ["applied"] = false, ["alreadyApplied"] = true, ["ignoredAll"] = false, ["proposal"] = prop, ["draft"] = dr,
                            ["appliedIds"] = prop["appliedIds"], ["ignoredIds"] = prop["ignoredIds"],
                        });
                        return true;
                    }
                    if (st == "ignored")
                    {
                        json = JsonSerializer.Serialize(new Dictionary<string, object?>
                        {
                            ["applied"] = false, ["alreadyApplied"] = true, ["ignoredAll"] = true, ["proposal"] = prop, ["draft"] = dr,
                            ["appliedIds"] = new List<string>(), ["ignoredIds"] = prop["ignoredIds"],
                        });
                        return true;
                    }
                    if (st != "preview") { status = 409; json = OutcomeErr("这条修改建议已取消或已撤销，请重新生成预览。", "proposal_closed"); return true; }
                    if (!(prop["decisions"] is Dictionary<string, object?> decisions))
                    {
                        decisions = new Dictionary<string, object?>();
                        prop["decisions"] = decisions;
                    }
                    if (rootEl.ValueKind == JsonValueKind.Object && rootEl.TryGetProperty("decisions", out var list) && list.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in list.EnumerateArray())
                        {
                            var id = TTxt(item, "id");
                            var decision = TTxt(item, "decision");
                            if (!allIds.Contains(id) || (decision != "accept" && decision != "ignore"))
                            {
                                status = 422; json = OutcomeErr("逐项决定包含未知修改项或无效决定。", "invalid_edit"); return true;
                            }
                            decisions[id] = decision;
                        }
                    }
                    var accepted = allIds.Where(id => (string?)decisions.GetValueOrDefault(id) == "accept").ToList();
                    var ignored = allIds.Where(id => (string?)decisions.GetValueOrDefault(id) == "ignore").ToList();
                    var pending = allIds.Where(id => !decisions.ContainsKey(id)).ToList();
                    prop["acceptedIds"] = accepted;
                    prop["ignoredIds"] = ignored;
                    prop["pendingIds"] = pending;
                    prop["updatedAt"] = OutcomeStamp();
                    if (pending.Count > 0)
                    {
                        json = JsonSerializer.Serialize(new Dictionary<string, object?>
                        {
                            ["applied"] = false, ["alreadyApplied"] = false, ["ignoredAll"] = false, ["partial"] = true,
                            ["proposal"] = prop, ["draft"] = dr, ["appliedIds"] = accepted, ["ignoredIds"] = ignored,
                        });
                        return true;
                    }
                    if (accepted.Count == 0)
                    {
                        prop["status"] = "ignored";
                        prop["ignoredIds"] = allIds.ToList();
                        prop["appliedIds"] = new List<string>();
                        json = JsonSerializer.Serialize(new Dictionary<string, object?>
                        {
                            ["applied"] = false, ["alreadyApplied"] = false, ["ignoredAll"] = true,
                            ["proposal"] = prop, ["draft"] = dr, ["appliedIds"] = new List<string>(), ["ignoredIds"] = allIds.ToList(),
                        });
                        return true;
                    }
                    var content = (string?)dr["content"] ?? "";
                    if (content != (string?)prop["baseDraft"])
                    {
                        status = 409; json = OutcomeErr("草稿在预览后已被手动修改，原有预览不再匹配；手改内容已保留，请重新生成预览。", "proposal_conflict");
                        return true;
                    }
                    var paras = content.Length == 0 ? new List<string>() : content.Split('\n').ToList();
                    var chosen = edits.Where(e => accepted.Contains((string)e["id"]!)).ToList();
                    var merged = OutcomeApplyEdits(paras, chosen);
                    var newRev = (int)dr["revision"]! + 1;
                    dr["content"] = merged;
                    dr["revision"] = newRev;
                    dr["autoSaved"] = false;
                    dr["updatedAt"] = OutcomeStamp();
                    OutcomeDrafts[pid] = dr;
                    prop["status"] = "applied";
                    prop["appliedIds"] = accepted;
                    prop["ignoredIds"] = ignored;
                    prop["undo"] = new Dictionary<string, object?> { ["content"] = content, ["revisionBefore"] = newRev - 1, ["reportRevision"] = newRev };
                    prop["updatedAt"] = OutcomeStamp();
                    json = JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["applied"] = true, ["alreadyApplied"] = false, ["ignoredAll"] = false, ["proposal"] = prop, ["draft"] = dr,
                        ["appliedIds"] = accepted, ["ignoredIds"] = ignored, ["conflicts"] = Array.Empty<object>(),
                    });
                    return true;
                }
                if (method == "POST" && tail == "/apply")
                {
                    if (dr == null) { status = 404; json = OutcomeErr("当前课题还没有草稿。", "not_found"); return true; }
                    var st = (string?)prop["status"];
                    var edits = (List<Dictionary<string, object?>>)prop["edits"]!;
                    if (st == "applied")
                    {
                        json = JsonSerializer.Serialize(new Dictionary<string, object?>
                        {
                            ["applied"] = false, ["alreadyApplied"] = true, ["proposal"] = prop, ["draft"] = dr,
                            ["appliedIds"] = prop["appliedIds"], ["ignoredIds"] = prop["ignoredIds"], ["conflicts"] = Array.Empty<object>(),
                        });
                        return true;
                    }
                    if (st != "preview") { status = 409; json = OutcomeErr("这条修改建议已取消或已撤销，请重新生成预览。", "proposal_closed"); return true; }
                    var allIds = edits.Select(e => (string)e["id"]!).ToList();
                    var acceptIds = new List<string>();
                    if (rootEl.ValueKind == JsonValueKind.Object && rootEl.TryGetProperty("accept", out var acc))
                    {
                        if (acc.ValueKind == JsonValueKind.String && acc.GetString() == "all") acceptIds = allIds.ToList();
                        else if (acc.ValueKind == JsonValueKind.Array) acceptIds = acc.EnumerateArray().Select(x => x.GetString() ?? "").ToList();
                    }
                    var ignoreIds = new HashSet<string>();
                    if (rootEl.ValueKind == JsonValueKind.Object && rootEl.TryGetProperty("ignore", out var ign) && ign.ValueKind == JsonValueKind.Array)
                        foreach (var x in ign.EnumerateArray()) ignoreIds.Add(x.GetString() ?? "");
                    acceptIds = acceptIds.Where(id => allIds.Contains(id) && !ignoreIds.Contains(id)).Distinct().OrderBy(id => allIds.IndexOf(id)).ToList();
                    if (acceptIds.Count == 0) { status = 422; json = OutcomeErr("请至少接受一条修改。", "invalid_edit"); return true; }
                    var content = (string?)dr["content"] ?? "";
                    if (content != (string?)prop["baseDraft"])
                    {
                        status = 409; json = OutcomeErr("草稿在预览后已被手动修改，原有预览不再匹配；手改内容已保留，请重新生成预览。", "proposal_conflict");
                        return true;
                    }
                    var paras = content.Length == 0 ? new List<string>() : content.Split('\n').ToList();
                    var chosen = edits.Where(e => acceptIds.Contains((string)e["id"]!)).ToList();
                    var merged = OutcomeApplyEdits(paras, chosen);
                    var ignored = allIds.Where(id => !acceptIds.Contains(id)).ToList();
                    var newRev = (int)dr["revision"]! + 1;
                    dr["content"] = merged;
                    dr["revision"] = newRev;
                    dr["autoSaved"] = false;
                    dr["updatedAt"] = OutcomeStamp();
                    OutcomeDrafts[pid] = dr;
                    prop["status"] = "applied";
                    prop["appliedIds"] = acceptIds;
                    prop["ignoredIds"] = ignored;
                    prop["undo"] = new Dictionary<string, object?> { ["content"] = content, ["revisionBefore"] = newRev - 1, ["reportRevision"] = newRev };
                    prop["updatedAt"] = OutcomeStamp();
                    json = JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["applied"] = true, ["alreadyApplied"] = false, ["proposal"] = prop, ["draft"] = dr,
                        ["appliedIds"] = acceptIds, ["ignoredIds"] = ignored, ["conflicts"] = Array.Empty<object>(),
                    });
                    return true;
                }
                if (method == "POST" && tail == "/undo")
                {
                    if (dr == null) { status = 404; json = OutcomeErr("当前课题还没有草稿。", "not_found"); return true; }
                    if ((string?)prop["status"] != "applied") { status = 409; json = OutcomeErr("只有已应用且未撤销的修改才能撤销。", "conflict"); return true; }
                    var undo = prop["undo"] as Dictionary<string, object?>;
                    var reportRev = undo == null ? -1 : (int)undo["reportRevision"]!;
                    if ((int)dr["revision"]! != reportRev) { status = 409; json = OutcomeErr("草稿在应用后又有新的手改，不能整批撤销；手改内容已保留。", "undo_conflict"); return true; }
                    dr["content"] = undo == null ? dr["content"] : undo["content"];
                    dr["revision"] = (int)dr["revision"]! + 1;
                    dr["autoSaved"] = false;
                    dr["updatedAt"] = OutcomeStamp();
                    OutcomeDrafts[pid] = dr;
                    prop["status"] = "undone";
                    prop["updatedAt"] = OutcomeStamp();
                    json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["undone"] = true, ["proposal"] = prop, ["draft"] = dr });
                    return true;
                }
            }
            return false;
        }
    }
}
