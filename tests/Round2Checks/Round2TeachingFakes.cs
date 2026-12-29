using System.Text.Json;

namespace Round2Checks;

// 5A/5B/5C 的隔离假服务：内存保存模板、班级、偏好、教学课题、进度建议与已确认进度。
// 只模拟外部契约，不复制后端业务规则；桌面端是否真正读写这些资源由检查断言。
internal static partial class Program
{
    private sealed partial class FakePracticeServer
    {

        // 5C 假模型（虚构数据）：收到进度提取任务时直接返回固定 JSON，不调用真实模型。
        private const string ProgressExtractFixture = "{\"items\":[{\"topic\":\"一次函数图像\",\"state\":\"done\"},{\"topic\":\"一次函数性质\",\"state\":\"pending\"}]}";

        public List<Dictionary<string, object?>> TeachTemplates { get; } = new();
        public List<Dictionary<string, object?>> TeachClasses { get; } = new();
        public List<Dictionary<string, object?>> TeachPrefs { get; } = new();
        public List<Dictionary<string, object?>> TeachProjects { get; } = new();
        public List<Dictionary<string, object?>> TeachObs { get; } = new();
        public List<Dictionary<string, object?>> TeachSuggestions { get; } = new();
        // 每次 PATCH /projects/{id} 的原始请求摘要（供检查断言「确实发给了服务」的临时/预览/确认调用）。
        public List<Dictionary<string, object?>> TeachPatches { get; } = new();
        public Dictionary<string, List<Dictionary<string, object?>>> TeachProgress { get; } = new();
        public int TeachRev { get; set; }
        private int teachSeq;

        private string TeachId(string prefix) => $"{prefix}-fake-{++teachSeq}";
        private string TeachStamp() => DateTime.UtcNow.AddSeconds(++teachSeq).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

        private static string TTxt(JsonElement el, string name) =>
            el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v)
                ? (v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.GetRawText())
                : "";

        private static bool TBool(JsonElement el, string name) =>
            el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

        private static int TInt(JsonElement el, string name) =>
            el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : 0;

        private static List<Dictionary<string, object?>> TItems(JsonElement el, string name)
        {
            var list = new List<Dictionary<string, object?>>();
            if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array) return list;
            foreach (var it in v.EnumerateArray())
                list.Add(new Dictionary<string, object?> { ["topic"] = TTxt(it, "topic"), ["state"] = TTxt(it, "state") });
            return list;
        }

        private List<Dictionary<string, object?>> TeachConfirmedPrefs(string classId, string subject, string grade)
        {
            var list = new List<Dictionary<string, object?>>();
            foreach (var p in TeachPrefs)
            {
                if ((string?)p["status"] != "confirmed") continue;
                var scope = (string?)p["scope"] ?? "general";
                var scopeValue = (string?)p["scopeValue"] ?? "";
                var applies = scope == "general"
                    || (scope == "subject" && scopeValue == subject)
                    || (scope == "grade" && scopeValue == grade)
                    || (scope == "class" && scopeValue.Length > 0 && scopeValue == classId);
                if (applies) list.Add(p);
            }
            return list;
        }

        /// <summary>按「班级 + 学科 + 年级」返回已确认且适用于该范围的偏好（模拟后端 effective 范围过滤）。</summary>
        public List<Dictionary<string, object?>> TeachApplicablePrefs(string classId, string subject, string grade) =>
            TeachConfirmedPrefs(classId, subject, grade);

        private Dictionary<string, object?>? TeachProject(string id) => TeachProjects.FirstOrDefault(p => (string?)p["id"] == id);

        private Dictionary<string, object?> TeachContext(Dictionary<string, object?> p)
        {
            var classId = (string?)p["classId"] ?? "";
            var klass = TeachClasses.FirstOrDefault(k => (string?)k["id"] == classId);
            var progress = classId.Length > 0 && TeachProgress.TryGetValue(classId, out var items) ? items : new List<Dictionary<string, object?>>();
            return new Dictionary<string, object?>
            {
                ["projectId"] = p["id"], ["title"] = p["title"], ["subject"] = p["subject"], ["grade"] = p["grade"],
                ["durationMin"] = p["durationMin"], ["background"] = p["background"], ["templateId"] = p["templateId"],
                ["templateVersion"] = p["templateVersion"], ["classId"] = classId,
                ["class"] = klass == null ? null : new Dictionary<string, object?>
                {
                    ["id"] = klass["id"], ["name"] = klass["name"], ["grade"] = klass["grade"],
                    ["schoolYear"] = klass["schoolYear"], ["background"] = klass["background"],
                },
                ["preferences"] = TeachConfirmedPrefs(classId, (string?)p["subject"] ?? "", (string?)p["grade"] ?? ""),
                ["progress"] = progress, ["progressRevision"] = TeachRev,
                ["effective"] = new Dictionary<string, object?> { ["durationMin"] = p["durationMin"] },
            };
        }

        private bool TryRouteRound2Teaching(string method, string path, string body, ref int status, ref string json)
        {
            var p = path.Split('?')[0];
            const string root = "/round2/teaching";
            if (!p.StartsWith(root, StringComparison.Ordinal)) return false;
            var sub = p.Substring(root.Length);
            JsonElement rootEl = default;
            if (!string.IsNullOrWhiteSpace(body))
            {
                try { using var doc = JsonDocument.Parse(body); rootEl = doc.RootElement.Clone(); }
                catch { rootEl = default; }
            }
            status = 200;

            if (method == "GET" && sub == "/templates")
            {
                json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["items"] = TeachTemplates, ["total"] = TeachTemplates.Count });
                return true;
            }
            if (method == "POST" && sub == "/templates")
            {
                var tpl = new Dictionary<string, object?>
                {
                    ["id"] = TeachId("tpl"), ["title"] = TTxt(rootEl, "title"), ["subject"] = TTxt(rootEl, "subject"),
                    ["grade"] = TTxt(rootEl, "grade"), ["durationMin"] = TInt(rootEl, "durationMin"), ["goals"] = new List<string>(),
                    ["background"] = TTxt(rootEl, "background"), ["version"] = 1, ["updatedAt"] = TeachStamp(),
                };
                if (rootEl.ValueKind == JsonValueKind.Object && rootEl.TryGetProperty("goals", out var g) && g.ValueKind == JsonValueKind.Array)
                    tpl["goals"] = g.EnumerateArray().Select(x => x.GetString() ?? "").ToList();
                TeachTemplates.Insert(0, tpl);
                json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["template"] = tpl });
                return true;
            }
            if (sub.StartsWith("/templates/", StringComparison.Ordinal) && (method == "PATCH" || method == "DELETE"))
            {
                var tid = sub["/templates/".Length..];
                var tpl = TeachTemplates.FirstOrDefault(t => (string?)t["id"] == tid);
                if (tpl == null) { status = 404; json = "{\"detail\":\"未找到这个模板。\",\"code\":\"not_found\"}"; return true; }
                if (method == "DELETE") { TeachTemplates.Remove(tpl); json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["deleted"] = true, ["id"] = tid }); return true; }
                if (rootEl.ValueKind == JsonValueKind.Object)
                {
                    if (rootEl.TryGetProperty("title", out _)) tpl["title"] = TTxt(rootEl, "title");
                    if (rootEl.TryGetProperty("durationMin", out _)) tpl["durationMin"] = TInt(rootEl, "durationMin");
                    if (rootEl.TryGetProperty("background", out _)) tpl["background"] = TTxt(rootEl, "background");
                    if (rootEl.TryGetProperty("subject", out _)) tpl["subject"] = TTxt(rootEl, "subject");
                    if (rootEl.TryGetProperty("grade", out _)) tpl["grade"] = TTxt(rootEl, "grade");
                }
                tpl["version"] = (int)(tpl["version"] ?? 1) + 1;
                tpl["updatedAt"] = TeachStamp();
                json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["template"] = tpl });
                return true;
            }
            if (method == "GET" && sub == "/classes")
            {
                json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["items"] = TeachClasses, ["total"] = TeachClasses.Count });
                return true;
            }
            if (method == "POST" && sub == "/classes")
            {
                var name = TTxt(rootEl, "name");
                if (name.Length == 0) { status = 422; json = "{\"detail\":\"班级名称不能为空。\",\"code\":\"invalid\"}"; return true; }
                var existing = TeachClasses.FirstOrDefault(k => (string?)k["name"] == name && (string?)k["schoolYear"] == TTxt(rootEl, "schoolYear"));
                if (existing != null)
                {
                    json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["class"] = existing });
                    return true;
                }
                var klass = new Dictionary<string, object?>
                {
                    ["id"] = TeachId("cls"), ["name"] = name, ["grade"] = TTxt(rootEl, "grade"),
                    ["schoolYear"] = TTxt(rootEl, "schoolYear"), ["background"] = TTxt(rootEl, "background"), ["updatedAt"] = TeachStamp(),
                };
                TeachClasses.Add(klass);
                json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["class"] = klass });
                return true;
            }
            if (sub.StartsWith("/classes/", StringComparison.Ordinal) && (method == "PATCH" || method == "DELETE"))
            {
                var cid = sub["/classes/".Length..];
                var klass = TeachClasses.FirstOrDefault(k => (string?)k["id"] == cid);
                if (klass == null) { status = 404; json = "{\"detail\":\"未找到这个班级档案。\",\"code\":\"not_found\"}"; return true; }
                if (method == "DELETE") { TeachClasses.Remove(klass); json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["deleted"] = true, ["id"] = cid }); return true; }
                if (rootEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (var field in new[] { "name", "grade", "schoolYear", "background" })
                        if (rootEl.TryGetProperty(field, out _)) klass[field] = TTxt(rootEl, field);
                }
                klass["updatedAt"] = TeachStamp();
                json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["class"] = klass });
                return true;
            }
            if (method == "GET" && sub == "/preferences")
            {
                json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["items"] = TeachPrefs, ["total"] = TeachPrefs.Count });
                return true;
            }
            if (method == "GET" && sub == "/preferences/effective")
            {
                var q = new Dictionary<string, string>();
                var rawQuery = path.Contains('?') ? path[(path.IndexOf('?') + 1)..] : "";
                foreach (var pair in rawQuery.Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var eq = pair.IndexOf('=');
                    if (eq > 0) q[Uri.UnescapeDataString(pair[..eq])] = Uri.UnescapeDataString(pair[(eq + 1)..]);
                }
                q.TryGetValue("classId", out var cid); q.TryGetValue("subject", out var subject); q.TryGetValue("grade", out var grade);
                var rows = TeachConfirmedPrefs(cid ?? "", subject ?? "", grade ?? "");
                json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["items"] = rows, ["total"] = rows.Count });
                return true;
            }
            if (method == "POST" && sub == "/preferences/interpret")
            {
                var itext = TTxt(rootEl, "text");
                var isubject = TTxt(rootEl, "subject");
                var igrade = TTxt(rootEl, "grade");
                var iclassId = TTxt(rootEl, "classId");
                var keywords = new[] { "以后", "今后", "每次", "每节课", "长期", "一直", "之后都", "往后" };
                var longTerm = keywords.Any(k => itext.Contains(k, StringComparison.Ordinal));
                var key = "background"; var value = itext;
                var m = System.Text.RegularExpressions.Regex.Match(itext, @"(\d{1,3})\s*(分钟|min)");
                if (m.Success) { key = "durationMin"; value = m.Groups[1].Value; }
                var scope = TTxt(rootEl, "scope");
                var scopeValue = "";
                if (scope.Length == 0)
                {
                    if (iclassId.Length > 0) { scope = "class"; scopeValue = iclassId; }
                    else if (isubject.Length > 0) { scope = "subject"; scopeValue = isubject; }
                    else if (igrade.Length > 0) { scope = "grade"; scopeValue = igrade; }
                    else scope = "general";
                }
                else if (scope == "class" && iclassId.Length > 0) scopeValue = iclassId;
                var proposals = longTerm && itext.Length > 0
                    ? new object[] { new Dictionary<string, object?> { ["key"] = key, ["value"] = value } }
                    : Array.Empty<object>();
                json = JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["longTerm"] = longTerm, ["scope"] = scope, ["scopeValue"] = scopeValue, ["proposals"] = proposals,
                });
                return true;
            }
            if (method == "POST" && sub == "/preferences/observations")
            {
                var key = TTxt(rootEl, "key"); var value = TTxt(rootEl, "value");
                var scope = TTxt(rootEl, "scope").Length > 0 ? TTxt(rootEl, "scope") : "general";
                var scopeValue = scope == "class" ? TTxt(rootEl, "classId") : TTxt(rootEl, "scopeValue");
                var undoOf = TTxt(rootEl, "undoOf");
                if (undoOf.Length > 0)
                {
                    var withdrawn = TeachPrefs.Where(x => (string?)x["status"] == "suggested" && (string?)x["key"] == key && (string?)x["value"] == value
                        && (string?)x["scope"] == scope && (string?)x["scopeValue"] == scopeValue).ToList();
                    TeachObs.RemoveAll(o => (string?)o["changeId"] == undoOf);
                    var remaining = TeachObs.Count(o => (string?)o["key"] == key && (string?)o["value"] == value && (string?)o["scope"] == scope && (string?)o["scopeValue"] == scopeValue);
                    var remainingExplicit = TeachObs.Any(o => (string?)o["key"] == key && (string?)o["value"] == value && (string?)o["scope"] == scope && (string?)o["scopeValue"] == scopeValue && (bool)o["explicit"]!);
                    var list = new List<Dictionary<string, object?>>();
                    if (remaining < 3 && !remainingExplicit)
                    {
                        foreach (var pref in withdrawn) { pref["status"] = "withdrawn"; pref["updatedAt"] = TeachStamp(); list.Add(pref); }
                    }
                    json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["counted"] = true, ["undone"] = true, ["evidenceCount"] = remaining, ["suggestionsWithdrawn"] = list });
                    return true;
                }
                var changeId = TTxt(rootEl, "changeId");
                var explicitSeen = TBool(rootEl, "explicit");
                if (changeId.Length > 0 && TeachObs.Any(o => (string?)o["changeId"] == changeId)) changeId = "";
                TeachObs.Add(new Dictionary<string, object?> { ["key"] = key, ["value"] = value, ["scope"] = scope, ["scopeValue"] = scopeValue, ["explicit"] = explicitSeen, ["changeId"] = changeId });
                var count = TeachObs.Count(o => (string?)o["key"] == key && (string?)o["value"] == value && (string?)o["scope"] == scope && (string?)o["scopeValue"] == scopeValue);
                var anyExplicit = TeachObs.Any(o => (string?)o["key"] == key && (string?)o["value"] == value && (string?)o["scope"] == scope && (string?)o["scopeValue"] == scopeValue && (bool)o["explicit"]!);
                Dictionary<string, object?>? suggestion = null;
                if (anyExplicit || count >= 3)
                {
                    suggestion = TeachPrefs.FirstOrDefault(x => (string?)x["status"] == "suggested" && (string?)x["key"] == key && (string?)x["value"] == value
                        && (string?)x["scope"] == scope && (string?)x["scopeValue"] == scopeValue);
                    if (suggestion == null)
                    {
                        suggestion = new Dictionary<string, object?>
                        {
                            ["id"] = TeachId("pref"), ["key"] = key, ["value"] = value, ["scope"] = scope, ["scopeValue"] = scopeValue,
                            ["status"] = "suggested", ["evidenceCount"] = count, ["explicit"] = anyExplicit, ["updatedAt"] = TeachStamp(),
                        };
                        TeachPrefs.Insert(0, suggestion);
                    }
                    else
                    {
                        suggestion["evidenceCount"] = count;
                        suggestion["explicit"] = anyExplicit;
                        suggestion["updatedAt"] = TeachStamp();
                    }
                }
                json = JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["counted"] = true, ["evidenceCount"] = count, ["threshold"] = 3, ["explicit"] = anyExplicit,
                    ["suggestionCreated"] = suggestion != null, ["suggestion"] = suggestion,
                });
                return true;
            }
            if (method == "POST" && sub.StartsWith("/preferences/", StringComparison.Ordinal) && sub.EndsWith("/confirm", StringComparison.Ordinal))
            {
                var id = sub["/preferences/".Length..^"/confirm".Length];
                var pref = TeachPrefs.FirstOrDefault(x => (string?)x["id"] == id);
                if (pref == null) { status = 404; json = "{\"detail\":\"未找到这条偏好建议。\",\"code\":\"not_found\"}"; return true; }
                if (rootEl.ValueKind == JsonValueKind.Object && rootEl.TryGetProperty("scope", out _))
                {
                    var scope = TTxt(rootEl, "scope");
                    pref["scope"] = scope;
                    // 与真实后端 confirm_preference 一致：class 先取 classId，未给时回退 scopeValue（桌面「确认」按钮只发 scopeValue）。
                    pref["scopeValue"] = scope == "class"
                        ? (TTxt(rootEl, "classId").Length > 0 ? TTxt(rootEl, "classId") : TTxt(rootEl, "scopeValue"))
                        : TTxt(rootEl, "scopeValue");
                }
                var superseded = false;
                foreach (var other in TeachPrefs)
                {
                    if (!ReferenceEquals(other, pref) && (string?)other["status"] == "confirmed" && (string?)other["key"] == (string?)pref["key"]
                        && (string?)other["scope"] == (string?)pref["scope"] && (string?)other["scopeValue"] == (string?)pref["scopeValue"])
                    {
                        pref["status"] = "superseded";
                        superseded = true;
                        break;
                    }
                }
                var returned = pref;
                if (!superseded)
                {
                    pref["status"] = "confirmed";
                    pref["confirmedAt"] = TeachStamp();
                }
                json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["preference"] = returned, ["superseded"] = superseded });
                return true;
            }
            if (method == "POST" && sub.StartsWith("/preferences/", StringComparison.Ordinal) && sub.EndsWith("/reject", StringComparison.Ordinal))
            {
                var id = sub["/preferences/".Length..^"/reject".Length];
                var pref = TeachPrefs.FirstOrDefault(x => (string?)x["id"] == id);
                if (pref == null) { status = 404; json = "{\"detail\":\"未找到这条偏好建议。\",\"code\":\"not_found\"}"; return true; }
                pref["status"] = "rejected";
                json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["preference"] = pref });
                return true;
            }
            if (method == "GET" && sub == "/projects")
            {
                var items = TeachProjects.OrderByDescending(x => (string?)x["updatedAt"]).ToList();
                json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["items"] = items, ["total"] = items.Count });
                return true;
            }
            if (method == "POST" && sub == "/projects")
            {
                var templateId = TTxt(rootEl, "templateId");
                var tpl = templateId.Length > 0 ? TeachTemplates.FirstOrDefault(t => (string?)t["id"] == templateId) : null;
                var classId = TTxt(rootEl, "classId");
                var klass = classId.Length > 0 ? TeachClasses.FirstOrDefault(k => (string?)k["id"] == classId) : null;
                var tplBackground = tpl == null ? "" : (string?)tpl["background"] ?? "";
                var clsBackground = klass == null ? "" : (string?)klass["background"] ?? "";
                if (tpl != null && klass != null && tplBackground.Length > 0 && clsBackground.Length > 0 && tplBackground != clsBackground && !TBool(rootEl, "confirmClassMerge"))
                {
                    json = JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["needsConfirm"] = true,
                        ["classMergePreview"] = new Dictionary<string, object?>
                        {
                            ["conflicts"] = new object[]
                            {
                                // 与真实后端 create_project 同方向：current = 模板/本次设置，incoming = 班级资料。
                                new Dictionary<string, object?> { ["field"] = "background", ["current"] = tplBackground, ["incoming"] = clsBackground, ["source"] = "班级资料" },
                            },
                            ["hint"] = "班级资料与模板/本次设置不一致：确认后仅本次课题采用班级资料，模板不变。",
                        },
                    });
                    return true;
                }
                var project = new Dictionary<string, object?>
                {
                    ["id"] = TeachId("prj"), ["desktopId"] = TTxt(rootEl, "desktopId"),
                    ["title"] = tpl != null && TTxt(rootEl, "title").Length == 0 ? tpl["title"] : TTxt(rootEl, "title"),
                    ["subject"] = TTxt(rootEl, "subject").Length > 0 ? TTxt(rootEl, "subject") : (tpl == null ? "" : tpl["subject"]),
                    ["grade"] = TTxt(rootEl, "grade").Length > 0 ? TTxt(rootEl, "grade") : (tpl == null ? "" : tpl["grade"]),
                    ["durationMin"] = tpl != null ? tpl["durationMin"] : (rootEl.ValueKind == JsonValueKind.Object && rootEl.TryGetProperty("durationMin", out _) ? TInt(rootEl, "durationMin") : 45),
                    ["background"] = tpl != null ? (tplBackground.Length > 0 ? tplBackground : clsBackground) : TTxt(rootEl, "background"),
                    ["templateId"] = templateId, ["templateVersion"] = tpl == null ? 0 : (int)tpl["version"]!,
                    ["classId"] = classId, ["overrides"] = new Dictionary<string, object?>(),
                    ["createdAt"] = TeachStamp(), ["updatedAt"] = TeachStamp(),
                };
                if (tpl != null && klass != null && TBool(rootEl, "confirmClassMerge") && clsBackground.Length > 0)
                {
                    project["background"] = clsBackground;
                    project["classMergeConfirmed"] = true;
                }
                TeachProjects.Add(project);
                json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["project"] = project, ["changed"] = true, ["classMergeConfirmed"] = project.ContainsKey("classMergeConfirmed") });
                return true;
            }
            if (sub.StartsWith("/projects/", StringComparison.Ordinal))
            {
                var rest = sub["/projects/".Length..];
                var slash = rest.IndexOf('/');
                var id = slash < 0 ? rest : rest[..slash];
                var tail = slash < 0 ? "" : rest[slash..];
                var project = TeachProject(id);
                if (project == null) { status = 404; json = "{\"detail\":\"未找到这个课题。\",\"code\":\"not_found\"}"; return true; }
                if (method == "GET" && tail == "/context")
                {
                    json = JsonSerializer.Serialize(TeachContext(project));
                    return true;
                }
                if (method == "PATCH" && tail.Length == 0)
                {
                    // 与真实后端 update_project 同语义（镜像契约，便于桌面端检查覆盖真实行为）：
                    // 只把与当前课题不同的字段算作变化；临时模式只准备一次性任务快照、不落库；
                    // 持续调整无确认→只返回预览（列出所有真正变化的字段），确认→写入当前课题（不回写模板）。
                    var mode = TTxt(rootEl, "mode");
                    var confirmed = TBool(rootEl, "confirm");
                    var hasClassProp = rootEl.ValueKind == JsonValueKind.Object && rootEl.TryGetProperty("classId", out _);
                    var wantedClass = hasClassProp ? TTxt(rootEl, "classId") : "";
                    if (wantedClass.Length > 0 && TeachClasses.All(k => (string?)k["id"] != wantedClass))
                    {
                        status = 404; json = "{\"detail\":\"未找到这个班级档案。\",\"code\":\"not_found\"}"; return true;
                    }
                    var currentClass = (string?)project["classId"] ?? "";
                    var classChange = hasClassProp && wantedClass != currentClass
                        ? new Dictionary<string, object?> { ["from"] = currentClass, ["to"] = wantedClass }
                        : null;
                    var hasDur = rootEl.ValueKind == JsonValueKind.Object && rootEl.TryGetProperty("durationMin", out _);
                    var hasBg = rootEl.ValueKind == JsonValueKind.Object && rootEl.TryGetProperty("background", out _);
                    var newDur = hasDur ? TInt(rootEl, "durationMin") : 0;
                    var newBg = hasBg ? TTxt(rootEl, "background") : "";
                    var changedDur = hasDur && newDur != Convert.ToInt32(project["durationMin"]);
                    var changedBg = hasBg && newBg != ((string?)project["background"] ?? "");

                    TeachPatches.Add(new Dictionary<string, object?>
                    {
                        ["projectId"] = id, ["mode"] = mode, ["confirm"] = confirmed,
                        ["hasDuration"] = hasDur, ["durationMin"] = newDur,
                        ["hasBackground"] = hasBg, ["background"] = newBg,
                        ["classId"] = wantedClass,
                        ["raw"] = rootEl.ValueKind == JsonValueKind.Undefined ? "" : rootEl.GetRawText(),
                    });

                    if (!changedDur && !changedBg && classChange == null)
                    {
                        json = JsonSerializer.Serialize(new Dictionary<string, object?>
                        {
                            ["project"] = project, ["changed"] = false, ["temporary"] = mode == "temporary",
                            ["persisted"] = false, ["needsConfirm"] = false, ["taskSnapshot"] = null,
                            ["message"] = "与当前课题已生效的字段一致，没有变化，未写入。",
                        });
                        return true;
                    }
                    if (!changedDur && !changedBg && classChange != null && mode != "temporary")
                    {
                        // 仅绑定/更换班级：直接落库，不涉及会话字段覆盖，也不重置其他字段。
                        project["classId"] = wantedClass;
                        project["updatedAt"] = TeachStamp();
                        json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["project"] = project, ["changed"] = true, ["binding"] = true });
                        return true;
                    }

                    var tplId = (string?)project["templateId"] ?? "";
                    var tpl = tplId.Length > 0 ? TeachTemplates.FirstOrDefault(t => (string?)t["id"] == tplId) : null;

                    if (mode != "persistent")
                    {
                        // 临时覆盖：不写课题/模板/偏好/进度，只返回一次性任务快照（仅本次生成生效）。
                        var effective = new Dictionary<string, object?>
                        {
                            ["title"] = project["title"], ["subject"] = project["subject"], ["grade"] = project["grade"],
                            ["durationMin"] = changedDur ? newDur : project["durationMin"],
                            ["background"] = changedBg ? newBg : project["background"],
                            ["classId"] = classChange != null ? wantedClass : currentClass,
                            ["goals"] = project.TryGetValue("goals", out var gv) ? gv : new List<string>(),
                        };
                        var snapshot = new Dictionary<string, object?>
                        {
                            ["id"] = TeachId("snap"), ["projectId"] = id, ["mode"] = "temporary", ["scope"] = "仅本次生成任务",
                            ["persisted"] = false, ["createdAt"] = TeachStamp(),
                            ["overrides"] = new Dictionary<string, object?> { ["durationMin"] = effective["durationMin"], ["background"] = effective["background"] },
                            ["effective"] = effective,
                            ["templateId"] = tplId,
                            ["templateUnchanged"] = true, ["classUnchanged"] = true, ["preferenceUnchanged"] = true, ["projectUnchanged"] = true,
                        };
                        json = JsonSerializer.Serialize(new Dictionary<string, object?>
                        {
                            ["project"] = project, ["changed"] = false, ["temporary"] = true, ["persisted"] = false,
                            ["needsConfirm"] = false, ["taskSnapshot"] = snapshot, ["templateUnchanged"] = true,
                        });
                        return true;
                    }

                    if (!confirmed)
                    {
                        // 持续调整未确认：只返回预览，不写入任何数据；列出所有真正变化的字段。
                        var fields = new List<Dictionary<string, object?>>();
                        if (changedDur)
                        {
                            var entry = new Dictionary<string, object?>
                            {
                                ["field"] = "durationMin", ["current"] = project["durationMin"],
                                ["template"] = tpl != null && tpl.TryGetValue("durationMin", out var td) ? td : null,
                                ["proposed"] = newDur,
                            };
                            if (tpl != null) entry["differsFromTemplate"] = !Equals(tpl["durationMin"], newDur);
                            fields.Add(entry);
                        }
                        if (changedBg)
                        {
                            var entry = new Dictionary<string, object?>
                            {
                                ["field"] = "background", ["current"] = project["background"],
                                ["template"] = tpl != null && tpl.TryGetValue("background", out var tb) ? tb : null,
                                ["proposed"] = newBg,
                            };
                            if (tpl != null) entry["differsFromTemplate"] = !Equals(tpl["background"], newBg);
                            fields.Add(entry);
                        }
                        var preview = new Dictionary<string, object?>
                        {
                            ["fields"] = fields,
                            ["scope"] = "仅该课题", ["templateUnaffected"] = true,
                            ["hint"] = tpl != null ? "确认后只更新本课题，不会改写模板或其他课题。" : "确认后只更新本课题的后续生成；拒绝则保持原值。",
                        };
                        if (classChange != null) preview["classChange"] = classChange;
                        json = JsonSerializer.Serialize(new Dictionary<string, object?>
                        {
                            ["project"] = project, ["changed"] = false, ["needsConfirm"] = true, ["preview"] = preview,
                            ["templateUnaffected"] = true,
                        });
                        return true;
                    }

                    // 持续调整已确认：写入当前课题（不改模板）。
                    if (changedDur) project["durationMin"] = newDur;
                    if (changedBg) project["background"] = newBg;
                    if (classChange != null) project["classId"] = wantedClass;
                    project["overrideMode"] = "persistent";
                    project["updatedAt"] = TeachStamp();
                    json = JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["project"] = project, ["changed"] = true, ["needsConfirm"] = false, ["persisted"] = true,
                        ["templateUnchanged"] = true,
                    });
                    return true;
                }
            }
            if (method == "POST" && sub == "/progress/interpret")
            {
                var ptext = TTxt(rootEl, "text");
                var norm = ptext.Replace('，', ',').Replace('。', ',').Replace('；', ',').Replace(';', ',').Replace('、', ',').Replace('\n', ',').Replace('！', ',');
                var items = new List<Dictionary<string, object?>>();
                foreach (var raw in norm.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    var frag = raw.Trim();
                    if (frag.Length == 0) continue;
                    string state;
                    if (frag.Contains("还没讲") || frag.Contains("没讲") || frag.Contains("未讲") || frag.Contains("下次讲") || frag.Contains("下次再讲") || frag.Contains("待讲")) state = "pending";
                    else if (frag.Contains("一半") || frag.Contains("部分")) state = "partial";
                    else if (frag.Contains("讲完") || frag.Contains("完成") || frag.Contains("讲过了") || frag.Contains("已经讲")) state = "done";
                    else continue;
                    var topic = frag;
                    var lead = new[] { "今天", "昨天", "本次", "这节课", "刚才", "课上", "我们", "我" };
                    var changed = true;
                    while (changed)
                    {
                        changed = false;
                        foreach (var w in lead) if (topic.StartsWith(w, StringComparison.Ordinal)) { topic = topic[w.Length..]; changed = true; }
                    }
                    var words = new[] { "已经讲完了", "已经讲完", "讲完了", "讲完", "已经完成了", "完成了", "完成", "已经讲了", "讲了", "只讲了一半", "讲了一半", "一半", "还没讲完", "还没讲", "没讲", "未讲", "下次再讲", "下次讲", "待讲", "部分完成", "部分" };
                    var c2 = true;
                    while (c2)
                    {
                        c2 = false;
                        foreach (var w in words) if (topic.Contains(w, StringComparison.Ordinal)) { topic = topic.Replace(w, ""); c2 = true; }
                    }
                    topic = topic.Trim(' ', '了', '的', '，', ',');
                    if (topic.Length > 0) items.Add(new Dictionary<string, object?> { ["topic"] = topic, ["state"] = state });
                }
                json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["items"] = items });
                return true;
            }
            if (method == "GET" && sub.StartsWith("/progress/", StringComparison.Ordinal))
            {
                var classId = sub["/progress/".Length..];
                if (TeachClasses.All(k => (string?)k["id"] != classId)) { status = 404; json = "{\"detail\":\"未找到这个班级档案。\",\"code\":\"not_found\"}"; return true; }
                var items = TeachProgress.TryGetValue(classId, out var list) ? list : new List<Dictionary<string, object?>>();
                json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["classId"] = classId, ["items"] = items, ["revision"] = TeachRev });
                return true;
            }
            if (method == "POST" && sub == "/progress/suggestions")
            {
                var classId = TTxt(rootEl, "classId");
                if (TeachClasses.All(k => (string?)k["id"] != classId)) { status = 404; json = "{\"detail\":\"未找到这个班级档案。\",\"code\":\"not_found\"}"; return true; }
                var items = TItems(rootEl, "items");
                if (items.Count == 0) { status = 422; json = "{\"detail\":\"进度建议至少需要一条课题。\",\"code\":\"invalid\"}"; return true; }
                var sug = new Dictionary<string, object?>
                {
                    ["id"] = TeachId("psg"), ["classId"] = classId, ["projectId"] = TTxt(rootEl, "projectId"),
                    ["items"] = items, ["status"] = "suggested", ["baseRevision"] = TeachRev, ["edited"] = false,
                    ["createdAt"] = TeachStamp(), ["updatedAt"] = TeachStamp(),
                };
                TeachSuggestions.Add(sug);
                json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["suggestion"] = sug });
                return true;
            }
            if (sub.StartsWith("/progress/suggestions/", StringComparison.Ordinal))
            {
                var rest = sub["/progress/suggestions/".Length..];
                var slash = rest.IndexOf('/');
                var id = slash < 0 ? rest : rest[..slash];
                var tail = slash < 0 ? "" : rest[slash..];
                var sug = TeachSuggestions.FirstOrDefault(x => (string?)x["id"] == id);
                if (sug == null) { status = 404; json = "{\"detail\":\"未找到这条进度建议。\",\"code\":\"not_found\"}"; return true; }
                var sugStatus = (string?)sug["status"] ?? "suggested";
                if (method == "PATCH" && tail.Length == 0)
                {
                    if (sugStatus != "suggested") { status = 409; json = "{\"detail\":\"这条进度建议已处理，不能再修改。\",\"code\":\"conflict\"}"; return true; }
                    if (rootEl.ValueKind == JsonValueKind.Object && rootEl.TryGetProperty("items", out _))
                    {
                        var items = TItems(rootEl, "items");
                        if (items.Count == 0) { status = 422; json = "{\"detail\":\"进度建议至少需要一条课题。\",\"code\":\"invalid\"}"; return true; }
                        sug["items"] = items;
                    }
                    sug["edited"] = true;
                    sug["updatedAt"] = TeachStamp();
                    json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["suggestion"] = sug });
                    return true;
                }
                if (method == "POST" && tail == "/cancel")
                {
                    if (sugStatus == "confirmed") { status = 409; json = "{\"detail\":\"已确认的进度建议不能取消。\",\"code\":\"conflict\"}"; return true; }
                    sug["status"] = "cancelled";
                    sug["updatedAt"] = TeachStamp();
                    json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["suggestion"] = sug });
                    return true;
                }
                if (method == "POST" && tail == "/confirm")
                {
                    if (sugStatus == "cancelled") { status = 409; json = "{\"detail\":\"已取消的进度建议不能确认。\",\"code\":\"conflict\"}"; return true; }
                    if (sugStatus == "confirmed")
                    {
                        json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["suggestion"] = sug, ["alreadyConfirmed"] = true, ["applied"] = Array.Empty<object>() });
                        return true;
                    }
                    var classId = (string?)sug["classId"] ?? "";
                    if (!TeachProgress.TryGetValue(classId, out var current)) { current = new List<Dictionary<string, object?>>(); TeachProgress[classId] = current; }
                    var applied = new List<Dictionary<string, object?>>();
                    foreach (var it in (List<Dictionary<string, object?>>)sug["items"]!)
                    {
                        var topic = (string?)it["topic"] ?? "";
                        var state = (string?)it["state"] ?? "pending";
                        var found = current.FirstOrDefault(x => (string?)x["topic"] == topic);
                        if (found != null) { found["state"] = state; found["updatedAt"] = TeachStamp(); applied.Add(found); }
                        else { var row = new Dictionary<string, object?> { ["topic"] = topic, ["state"] = state, ["updatedAt"] = TeachStamp() }; current.Add(row); applied.Add(row); }
                    }
                    TeachRev++;
                    sug["status"] = "confirmed";
                    sug["updatedAt"] = TeachStamp();
                    json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["suggestion"] = sug, ["alreadyConfirmed"] = false, ["applied"] = applied, ["revision"] = TeachRev });
                    return true;
                }
            }
            return false;
        }
    }
}
