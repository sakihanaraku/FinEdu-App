using System.Net;
using System.Text.Json;

namespace Round2Checks;

// 7A/7B/7C 隔离假服务：只模拟外部契约，供真实 WPF 控件/事件联动检查；核心冲突与持久化规则由 Python 真服务测试验收。
internal static partial class Program
{
    private sealed partial class FakePracticeServer
    {
        public List<Dictionary<string, object?>> OutcomeLibraryItems { get; } = new();
        public List<Dictionary<string, object?>> OutcomeAdaptWork { get; } = new();
        public List<Dictionary<string, object?>> OutcomeExports { get; } = new();
        public List<Dictionary<string, object?>> OutcomeReuseProjects { get; } = new();
        public int OutcomeLibraryPuts { get; set; }
        public bool OutcomeAdaptJobHold { get; set; }
        public bool OutcomeAdaptAiFail { get; set; }
        public bool OutcomeCompanionHold { get; set; }
        public bool OutcomeCompanionFail { get; set; }
        public bool OutcomeClassifyFail { get; set; }
        public bool OutcomeExportFail { get; set; }

        private static string[] ReuseStrArray(JsonElement el, string name)
        {
            if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var arr) && arr.ValueKind == JsonValueKind.Array)
                return arr.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? "").ToArray();
            return Array.Empty<string>();
        }

        private Dictionary<string, object?>? LibraryVersion(string vid) => OutcomeVersions.FirstOrDefault(v => (string?)v["id"] == vid);

        private Dictionary<string, object?> LibraryItemView(Dictionary<string, object?> raw)
        {
            var copy = new Dictionary<string, object?>(raw);
            var archived = raw.GetValueOrDefault("archived") is true;
            if (archived)
            {
                copy["state"] = "archived";
                copy["excerpt"] = ((string?)raw.GetValueOrDefault("content") ?? "").Take(120).Aggregate("", (a, c) => a + c);
            }
            else
            {
                copy["state"] = "favorite";
                copy["content"] = "";
                copy["excerpt"] = "";
            }
            return copy;
        }

        private Dictionary<string, object?>? PickAdopted(string pid, string kind, string classId)
        {
            var rows = OutcomeVersions.Where(v => (string?)v["projectId"] == pid && (string?)v["kind"] == kind && v.GetValueOrDefault("adopted") is true).ToList();
            if (classId.Length > 0)
                return rows.FirstOrDefault(v => (string?)v.GetValueOrDefault("classId") == classId)
                    ?? rows.FirstOrDefault(v => (string?)v.GetValueOrDefault("classId") == "");
            return rows.FirstOrDefault(v => (string?)v.GetValueOrDefault("classId") == "");
        }

        private Dictionary<string, object?>? ReusePairNotice(Dictionary<string, object?>? lesson, Dictionary<string, object?>? exercise)
        {
            if (lesson == null || exercise == null) return null;
            var based = (string?)exercise.GetValueOrDefault("basedOnLessonVersionId") ?? "";
            if (based.Length == 0 || based == (string?)lesson["id"]) return null;
            var ln = (int)lesson["number"]!;
            var bn = (int)exercise.GetValueOrDefault("basedOnLessonNumber")!;
            return new Dictionary<string, object?>
            {
                ["projectId"] = lesson["projectId"], ["kind"] = "paired", ["classId"] = lesson.GetValueOrDefault("classId") ?? "",
                ["requiresModel"] = false, ["lessonNumber"] = ln, ["basedOnLessonNumber"] = bn,
                ["lessonVersionId"] = lesson["id"], ["exerciseVersionId"] = exercise["id"],
                ["title"] = "配套练习所依据的教案版本与当前采用的教案不同",
                ["message"] = $"当前采用教案为第{ln}版，配套练习《{exercise["title"]}》仍基于更早的教案版本（第{bn}版）。可直接按原选择导出，或主动生成新版练习候选。",
            };
        }

        private List<Dictionary<string, object?>> AdaptDiff(string oldText, string curText, string newText)
        {
            var o = oldText.Length == 0 ? new List<string>() : oldText.Split('\n').ToList();
            var c = curText.Length == 0 ? new List<string>() : curText.Split('\n').ToList();
            var n = newText.Length == 0 ? new List<string>() : newText.Split('\n').ToList();
            var result = new List<Dictionary<string, object?>>();
            for (var i = 0; i < Math.Max(Math.Max(o.Count, c.Count), n.Count); i++)
            {
                var ot = i < o.Count ? o[i] : "";
                var ct = i < c.Count ? c[i] : "";
                var nt = i < n.Count ? n[i] : "";
                if (ot == nt) continue;
                var hasOld = i < o.Count; var hasCur = i < c.Count; var hasNew = i < n.Count;
                var local = hasCur ? ct != ot : hasOld;
                var already = hasCur && ct == nt;
                var localDeleted = hasOld && !hasCur && ot.Length > 0;
                var sourceDeleted = hasOld && !hasNew && ot.Length > 0;
                var reason = already ? "already_applied" : localDeleted ? "local_deleted" : sourceDeleted ? "source_deleted" : local ? "both_modified" : "";
                var conflict = !already && reason.Length > 0;
                result.Add(new Dictionary<string, object?>
                {
                    ["index"] = i, ["oldText"] = ot, ["newText"] = nt, ["currentText"] = ct, ["localModified"] = local,
                    ["conflict"] = conflict, ["alreadyApplied"] = already, ["canBatch"] = !conflict && !already,
                    ["reason"] = reason, ["localDeleted"] = localDeleted, ["sourceDeleted"] = sourceDeleted,
                });
            }
            return result;
        }

        internal Dictionary<string, object?> AdaptImpactFor(string sourceId)
        {
            var ns = LibraryVersion(sourceId) ?? throw new KeyNotFoundException();
            var targets = new List<Dictionary<string, object?>>();
            foreach (var work in OutcomeAdaptWork)
            {
                if ((string?)work["projectId"] != (string?)ns["projectId"]) continue;
                var baseId = (string?)work["baseSourceVersionId"] ?? "";
                if (baseId == sourceId) continue;
                var bs = LibraryVersion(baseId);
                if (bs == null || (string?)bs["kind"] != "lesson" || (string?)bs["projectId"] != (string?)ns["projectId"]) continue;
                if ((int)bs["number"]! >= (int)ns["number"]!) continue;
                var items = AdaptDiff((string?)bs["content"] ?? "", (string?)work["content"] ?? "", (string?)ns["content"] ?? "");
                if (items.Count == 0) continue;
                var pending = items.Count(it => !(bool)it["alreadyApplied"]!);
                var aid = (string?)work["adaptationVersionId"] ?? "";
                var ad = LibraryVersion(aid);
                targets.Add(new Dictionary<string, object?>
                {
                    ["adaptationVersionId"] = aid, ["draftId"] = work["id"], ["revision"] = work["revision"],
                    ["classId"] = work["classId"], ["baseSourceVersionId"] = baseId, ["baseVersionNumber"] = bs["number"],
                    ["adopted"] = ad?.GetValueOrDefault("adopted") is true, ["items"] = items,
                    ["conflicts"] = items.Count(it => (bool)it["conflict"]!), ["pending"] = pending,
                    ["complete"] = pending == 0, ["undoAvailable"] = work.GetValueOrDefault("undo") is Dictionary<string, object?>,
                });
            }
            return new Dictionary<string, object?>
            {
                ["sourceVersionId"] = sourceId, ["sourceVersionNumber"] = ns["number"], ["targets"] = targets,
                ["conflictCount"] = targets.Sum(t => (int)t["conflicts"]!), ["pendingCount"] = targets.Sum(t => (int)t["pending"]!),
            };
        }

        private Dictionary<string, object?> AdaptView(Dictionary<string, object?> work)
        {
            var copy = new Dictionary<string, object?>(work);
            copy["undoAvailable"] = work.GetValueOrDefault("undo") is Dictionary<string, object?>;
            copy.Remove("undo");
            return copy;
        }

        private Dictionary<string, object?> LibResolveExport(JsonElement el)
        {
            var title = TTxt(el, "title"); if (title.Length == 0) title = "组合导出";
            var classId = TTxt(el, "classId");
            var chosen = new List<Dictionary<string, object?>>();
            if (el.TryGetProperty("versionIds", out var vids) && vids.ValueKind == JsonValueKind.Array)
            {
                foreach (var ve in vids.EnumerateArray())
                {
                    var v = LibraryVersion(ve.GetString() ?? "");
                    if (v == null) throw new ArgumentException("not_found:未选中的成果版本不存在。");
                    if (v.GetValueOrDefault("adopted") is not true) throw new ArgumentException("conflict:选中的成果已不是当前已采用的正式版本，请重新核对并逐项勾选，系统不会自动替换。");
                    if (classId.Length > 0 && (string?)v.GetValueOrDefault("classId") is { Length: > 0 } vc && vc != classId) throw new ArgumentException("conflict:选中的版本不属于所选班级。");
                    if (classId.Length == 0 && (string?)v.GetValueOrDefault("classId") is { Length: > 0 }) throw new ArgumentException("conflict:通用导出只能勾选通用已采用成果。");
                    var expected = PickAdopted((string?)v["projectId"] ?? "", (string?)v["kind"] ?? "lesson", classId);
                    if (expected == null || (string?)expected["id"] != (string?)v["id"]) throw new ArgumentException("conflict:选中的成果已不是该范围内当前已采用的版本；请重新核对并逐项勾选，系统不会自动替换。");
                    chosen.Add(v);
                }
            }
            else if (el.TryGetProperty("items", out var req) && req.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in req.EnumerateArray())
                {
                    var v = PickAdopted(TTxt(it, "projectId"), TTxt(it, "kind") is { Length: > 0 } k ? k : "lesson", classId);
                    if (v == null) throw new ArgumentException("conflict:所选课题暂无已采用版本，无法导出。");
                    chosen.Add(v);
                }
            }
            else
            {
                foreach (var pid in OutcomeVersions.Where(v => v.GetValueOrDefault("adopted") is true).Select(v => (string?)v["projectId"] ?? "").Distinct())
                    foreach (var kind in new[] { "lesson", "exercise", "review" })
                    {
                        var v = PickAdopted(pid, kind, classId);
                        if (v != null) chosen.Add(v);
                    }
            }
            chosen = chosen.GroupBy(v => (string?)v["id"]).Select(g => g.First()).ToList();
            if (chosen.Count == 0) throw new ArgumentException("conflict:还没有已采用的正式版本，无法导出。");
            var notices = new List<Dictionary<string, object?>>();
            foreach (var pid in chosen.Select(v => (string?)v["projectId"] ?? "").Distinct())
            {
                var lesson = chosen.FirstOrDefault(v => (string?)v["projectId"] == pid && (string?)v["kind"] == "lesson");
                var exercise = chosen.FirstOrDefault(v => (string?)v["projectId"] == pid && (string?)v["kind"] == "exercise");
                var notice = ReusePairNotice(lesson, exercise);
                if (notice != null) notices.Add(notice);
            }
            var items = new List<Dictionary<string, object?>>();
            var fallbacks = new List<Dictionary<string, object?>>();
            foreach (var v in chosen)
            {
                var vc = (string?)v.GetValueOrDefault("classId") ?? "";
                var scope = classId.Length == 0 ? "general" : vc == classId ? "class" : "generalFallback";
                var scopeLabel = scope == "general" ? "通用已采用" : scope == "class" ? "本班已采用" : "通用已采用（本班尚无此类型已采用版，明确回落）";
                var kl = (string?)v["kind"] == "lesson" ? "教案" : (string?)v["kind"] == "exercise" ? "练习" : "复测";
                items.Add(new Dictionary<string, object?>
                {
                    ["versionId"] = v["id"], ["projectId"] = v["projectId"], ["kind"] = v["kind"], ["kindLabel"] = kl,
                    ["number"] = v["number"], ["title"] = v["title"], ["classId"] = vc, ["content"] = v["content"],
                    ["adoptionScope"] = scope, ["adoptionScopeLabel"] = scopeLabel,
                });
                if (scope == "generalFallback")
                    fallbacks.Add(new Dictionary<string, object?>
                    {
                        ["versionId"] = v["id"], ["kind"] = v["kind"], ["kindLabel"] = kl, ["title"] = v["title"], ["number"] = v["number"],
                        ["message"] = $"本班尚无已采用{kl}，本次导出明确回落到通用已采用第{v["number"]}版《{v["title"]}》",
                    });
            }
            var md = new System.Text.StringBuilder();
            md.Append("# ").Append(title).Append("\n\n");
            foreach (var it in items)
                md.Append("## ").Append(it["kindLabel"]).Append(" · ").Append(it["title"]).Append("（第").Append(it["number"]).Append("版）\n\n").Append(it["content"]).Append("\n\n");
            return new Dictionary<string, object?>
            {
                ["title"] = title, ["classId"] = classId, ["items"] = items, ["notices"] = notices,
                ["fallbacks"] = fallbacks, ["fallbackCount"] = fallbacks.Count, ["markdown"] = md.ToString().TrimEnd() + "\n",
            };
        }

        private bool TryRouteRound2Library(string method, string path, string body, ref int status, ref string json)
        {
            var p = path.Split('?')[0];
            const string root = "/round2/library";
            if (!p.StartsWith(root, StringComparison.Ordinal)) return false;
            var sub = p.Substring(root.Length);
            JsonElement el = default;
            if (!string.IsNullOrWhiteSpace(body))
            {
                try { using var doc = JsonDocument.Parse(body); el = doc.RootElement.Clone(); } catch { el = default; }
            }
            var qs = path.Contains('?') ? path[(path.IndexOf('?') + 1)..] : "";
            var query = new Dictionary<string, string>();
            foreach (var part in qs.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = part.IndexOf('=');
                var k = WebUtility.UrlDecode(eq < 0 ? part : part[..eq]);
                var v = WebUtility.UrlDecode(eq < 0 ? "" : part[(eq + 1)..]);
                query[k] = v;
            }
            status = 200;
            if (sub == "/items" && method == "GET")
            {
                query.TryGetValue("query", out var q); query.TryGetValue("subject", out var subject); query.TryGetValue("tag", out var tag);
                query.TryGetValue("kind", out var kind); query.TryGetValue("grade", out var grade);
                var items = new List<Dictionary<string, object?>>();
                foreach (var raw in OutcomeLibraryItems)
                {
                    var view = LibraryItemView(raw);
                    var archived = raw.GetValueOrDefault("archived") is true;
                    if (!archived && raw.GetValueOrDefault("favorite") is not true) continue;
                    if (!string.IsNullOrEmpty(subject) && (string?)view.GetValueOrDefault("subject") != subject) continue;
                    if (!string.IsNullOrEmpty(tag) && !((string[])(raw.GetValueOrDefault("tags") as string[] ?? Array.Empty<string>())).Contains(tag)) continue;
                    if (!string.IsNullOrEmpty(kind) && (string?)view.GetValueOrDefault("kind") != kind) continue;
                    if (!string.IsNullOrEmpty(grade) && (string?)view.GetValueOrDefault("grade") != grade) continue;
                    if (!string.IsNullOrEmpty(q))
                    {
                        var hay = ((string?)view.GetValueOrDefault("title") ?? "") + " " + ((string?)view.GetValueOrDefault("subject") ?? "") + " "
                            + string.Join(" ", (string[])(raw.GetValueOrDefault("tags") as string[] ?? Array.Empty<string>())) + " " + ((string?)raw.GetValueOrDefault("content") ?? "");
                        if (!hay.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
                    }
                    items.Add(view);
                }
                json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["items"] = items, ["total"] = items.Count });
                return true;
            }
            if (sub == "/items" && method == "POST")
            {
                var vid = TTxt(el, "versionId");
                var archived = TBool(el, "archive"); var favorite = TBool(el, "favorite");
                if (!archived && !favorite) { status = 422; json = OutcomeErr("请选择归档或收藏。", "invalid"); return true; }
                var v = LibraryVersion(vid);
                if (v == null) { status = 404; json = OutcomeErr("未找到要收录的成果版本。", "not_found"); return true; }
                var existing = OutcomeLibraryItems.FirstOrDefault(x => (string?)x["sourceVersionId"] == vid);
                if (existing != null)
                {
                    existing["favorite"] = existing.GetValueOrDefault("favorite") is true || favorite;
                    if (archived && existing.GetValueOrDefault("archived") is not true) { existing["archived"] = true; existing["content"] = v["content"]; }
                    if (el.TryGetProperty("tags", out _)) existing["tags"] = ReuseStrArray(el, "tags");
                    existing["updatedAt"] = OutcomeStamp();
                    json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["item"] = LibraryItemView(existing), ["deduped"] = true });
                    return true;
                }
                var item = new Dictionary<string, object?>
                {
                    ["id"] = OutcomeId("lib"), ["title"] = TTxt(el, "title") is { Length: > 0 } t ? t : v["title"], ["kind"] = v["kind"],
                    ["subject"] = v.GetValueOrDefault("subject") ?? "", ["grade"] = v.GetValueOrDefault("grade") ?? "", ["tags"] = ReuseStrArray(el, "tags"),
                    ["archived"] = archived, ["favorite"] = favorite, ["content"] = archived ? (v["content"] ?? "") : "",
                    ["sourceVersionId"] = vid, ["sourceProjectId"] = v["projectId"], ["sourceNumber"] = v["number"], ["originClassId"] = v.GetValueOrDefault("classId") ?? "",
                    ["classId"] = "", ["reusedFrom"] = "", ["createdAt"] = OutcomeStamp(), ["updatedAt"] = OutcomeStamp(),
                };
                OutcomeLibraryItems.Add(item);
                json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["item"] = LibraryItemView(item), ["deduped"] = false });
                return true;
            }
            if (sub.StartsWith("/items/", StringComparison.Ordinal))
            {
                var rest = sub["/items/".Length..];
                var slash = rest.IndexOf('/');
                var iid = slash < 0 ? rest : rest[..slash];
                var tail = slash < 0 ? "" : rest[slash..];
                var item = OutcomeLibraryItems.FirstOrDefault(x => (string?)x["id"] == iid);
                if (item == null) { status = 404; json = OutcomeErr("未找到这条收藏或归档。", "not_found"); return true; }
                if (tail.Length == 0 && method == "PATCH")
                {
                    if (el.TryGetProperty("tags", out _)) item["tags"] = ReuseStrArray(el, "tags");
                    if (el.TryGetProperty("title", out var te) && te.ValueKind == JsonValueKind.String) item["title"] = te.GetString() ?? "";
                    if (el.TryGetProperty("favorite", out var fe)) item["favorite"] = fe.ValueKind == JsonValueKind.True;
                    if (item.GetValueOrDefault("favorite") is not true && item.GetValueOrDefault("archived") is not true)
                    {
                        OutcomeLibraryItems.Remove(item);
                        json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["item"] = (object?)null, ["id"] = iid, ["deleted"] = true, ["removedFavorite"] = true });
                        return true;
                    }
                    item["updatedAt"] = OutcomeStamp();
                    json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["item"] = LibraryItemView(item) });
                    return true;
                }
                if (tail.Length == 0 && method == "DELETE")
                {
                    var archived = item.GetValueOrDefault("archived") is true;
                    var movedAt = DateTime.UtcNow;
                    var moved = new FakeTrashItem
                    {
                        Id = $"tr-{++r2Seq}", Title = (string?)item.GetValueOrDefault("title") ?? "", SourceKind = archived ? "library_archive" : "library_favorite",
                        SourceId = iid, RestoreKind = "library_item", MovedAt = movedAt.ToString("o"),
                        ExpiresAt = movedAt.AddDays(TrashRetentionDays).ToString("o"), DaysRemaining = TrashRetentionDays,
                        ExpiringSoon = false, Payload = CloneFakeMap(item),
                    };
                    TrashItems.Add(moved);
                    OutcomeLibraryItems.Remove(item);
                    json = JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["deleted"] = true, ["id"] = iid, ["trashId"] = moved.Id, ["alreadyTrashed"] = false, ["archived"] = archived,
                    });
                    return true;
                }
                if (tail == "/content" && method == "PUT")
                {
                    if (item.GetValueOrDefault("archived") is not true || ((string?)item.GetValueOrDefault("reusedFrom") ?? "").Length == 0)
                    { status = 409; json = OutcomeErr("仅复用副本可编辑正文；归档原文保持只读。", "conflict"); return true; }
                    item["content"] = TTxt(el, "content"); item["updatedAt"] = OutcomeStamp(); OutcomeLibraryPuts++;
                    json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["item"] = LibraryItemView(item) });
                    return true;
                }
                if (tail == "/reuse" && method == "POST")
                {
                    if (item.GetValueOrDefault("archived") is not true || ((string?)item.GetValueOrDefault("content") ?? "").Length == 0)
                    { status = 409; json = OutcomeErr("仅有收藏入口的内容不能复用；请先归档保存正文快照。", "conflict"); return true; }
                    var copy = new Dictionary<string, object?>(item)
                    {
                        ["id"] = OutcomeId("lib"), ["title"] = ((string?)item["title"] ?? "未命名") + "（复用）", ["favorite"] = true,
                        ["sourceVersionId"] = "", ["sourceProjectId"] = "", ["sourceNumber"] = 0, ["originClassId"] = "", ["classId"] = "",
                        ["reusedFrom"] = iid, ["createdAt"] = OutcomeStamp(), ["updatedAt"] = OutcomeStamp(),
                    };
                    OutcomeLibraryItems.Add(copy);
                    var title = TTxt(el, "targetTitle"); if (title.Length == 0) title = ((string?)item["title"] ?? "未命名") + "（跨年复用）";
                    var project = new Dictionary<string, object?> { ["id"] = OutcomeId("prj"), ["title"] = title, ["subject"] = item.GetValueOrDefault("subject") ?? "", ["grade"] = item.GetValueOrDefault("grade") ?? "", ["classId"] = "", ["background"] = "" };
                    OutcomeReuseProjects.Add(project);
                    var version = OutcomeCreateVersion((string)project["id"]!, (string?)item["kind"] ?? "lesson", (string?)item["title"] ?? "未命名成果", (string?)item["content"] ?? "", "reuse", false);
                    version["subject"] = item.GetValueOrDefault("subject") ?? ""; version["grade"] = item.GetValueOrDefault("grade") ?? "";
                    json = JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["item"] = LibraryItemView(copy), ["project"] = project, ["version"] = version,
                        ["inheritsClassContext"] = false, ["adoptionCopied"] = false, ["backgroundCopied"] = false,
                    });
                    return true;
                }
            }
            if (sub == "/adaptations" && method == "POST")
            {
                var sid = TTxt(el, "sourceVersionId"); var cls = TTxt(el, "classId");
                var source = LibraryVersion(sid);
                if (source == null || (string?)source["kind"] != "lesson" || ((string?)source.GetValueOrDefault("classId") ?? "").Length > 0)
                { status = 409; json = OutcomeErr("只能从通用教案版本生成班级适配稿。", "adaptation_source_invalid"); return true; }
                if (cls.Length == 0 || TeachClasses.All(k => (string?)k["id"] != cls))
                { status = 404; json = OutcomeErr("未找到这个班级档案；请从第5阶段班级档案选择真实班级。", "not_found"); return true; }
                var content = el.TryGetProperty("content", out var ce) && ce.ValueKind == JsonValueKind.String ? ce.GetString() ?? "" : (string?)source["content"] ?? "";
                var version = OutcomeCreateVersion((string?)source["projectId"] ?? "", "lesson", (string?)source["title"] ?? "未命名教案", content, "adapt", false, "", cls, sid);
                var work = new Dictionary<string, object?>
                {
                    ["id"] = OutcomeId("adaptdraft"), ["projectId"] = source["projectId"], ["kind"] = "lesson", ["classId"] = cls,
                    ["adaptationVersionId"] = version["id"], ["baseSourceVersionId"] = sid, ["title"] = source["title"],
                    ["subject"] = source.GetValueOrDefault("subject") ?? "", ["grade"] = source.GetValueOrDefault("grade") ?? "",
                    ["content"] = content, ["revision"] = 1, ["autoSaved"] = false, ["lastConfirmedVersionId"] = version["id"],
                    ["lastConfirmedRevision"] = 1, ["lastConfirmedContent"] = content, ["lastSync"] = null, ["undo"] = null,
                    ["createdAt"] = OutcomeStamp(), ["updatedAt"] = OutcomeStamp(),
                };
                OutcomeAdaptWork.Add(work);
                json = JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["version"] = version, ["draft"] = AdaptView(work), ["adaptedFrom"] = sid, ["classId"] = cls, ["onlyThisClass"] = true,
                });
                return true;
            }
            if (sub == "/adaptations/impact" && method == "GET")
            {
                query.TryGetValue("sourceVersionId", out var sid);
                if (LibraryVersion(sid ?? "") == null) { status = 404; json = OutcomeErr("未找到通用教案版本。", "not_found"); return true; }
                json = JsonSerializer.Serialize(AdaptImpactFor(sid ?? ""));
                return true;
            }
            if (sub == "/adaptations/drafts" && method == "GET")
            {
                query.TryGetValue("projectId", out var pid);
                var rows = OutcomeAdaptWork.Where(w => (string?)w["projectId"] == (pid ?? "")).OrderBy(w => (string?)w["classId"]).Select(AdaptView).ToList();
                json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["items"] = rows, ["total"] = rows.Count, ["projectId"] = pid ?? "" });
                return true;
            }
            if (sub.StartsWith("/adaptations/drafts/", StringComparison.Ordinal))
            {
                var rest = sub["/adaptations/drafts/".Length..];
                var slash = rest.IndexOf('/');
                var did = slash < 0 ? rest : rest[..slash];
                var tail = slash < 0 ? "" : rest[slash..];
                var work = OutcomeAdaptWork.FirstOrDefault(x => (string?)x["id"] == did);
                if (work == null) { status = 404; json = OutcomeErr("未找到这个班级适配工作稿。", "not_found"); return true; }
                if (tail.Length == 0 && method == "GET")
                {
                    json = JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["draft"] = AdaptView(work), ["projectId"] = work["projectId"], ["classId"] = work["classId"], ["baseSourceVersionId"] = work["baseSourceVersionId"],
                    });
                    return true;
                }
                if (tail.Length == 0 && method == "PUT")
                {
                    if (TInt(el, "baseRevision") != (int)work["revision"]!) { status = 409; json = OutcomeErr("班级适配草稿已在别处更新，本次保存未覆盖手改内容。", "adaptation_conflict"); return true; }
                    var content = TTxt(el, "content");
                    if (content != (string?)work["content"]) work["undo"] = null;
                    work["content"] = content; work["revision"] = (int)work["revision"]! + 1; work["autoSaved"] = TBool(el, "autoSaved"); work["updatedAt"] = OutcomeStamp();
                    json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["saved"] = true, ["draft"] = AdaptView(work) });
                    return true;
                }
                if (tail == "/confirm" && method == "POST")
                {
                    if ((int)work.GetValueOrDefault("lastConfirmedRevision")! == (int)work["revision"]! && (string?)work["lastConfirmedContent"] == (string?)work["content"])
                    {
                        json = JsonSerializer.Serialize(new Dictionary<string, object?>
                        {
                            ["created"] = false, ["alreadyConfirmed"] = true, ["version"] = LibraryVersion((string?)work["adaptationVersionId"] ?? ""),
                            ["draft"] = AdaptView(work), ["adoptions"] = OutcomeAdoptionsFor((string?)work["projectId"] ?? ""),
                        });
                        return true;
                    }
                    var stamp = OutcomeStamp();
                    var version = OutcomeCreateVersion((string?)work["projectId"] ?? "", "lesson", (string?)work["title"] ?? "未命名教案", (string?)work["content"] ?? "",
                        "adapt", TBool(el, "adopt"), "", (string?)work["classId"] ?? "", (string?)work["baseSourceVersionId"] ?? "");
                    work["adaptationVersionId"] = version["id"]; work["lastConfirmedVersionId"] = version["id"];
                    work["lastConfirmedRevision"] = work["revision"]; work["lastConfirmedContent"] = work["content"]; work["updatedAt"] = stamp;
                    json = JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["created"] = true, ["alreadyConfirmed"] = false, ["version"] = version, ["draft"] = AdaptView(work),
                        ["adoptions"] = OutcomeAdoptionsFor((string?)work["projectId"] ?? ""),
                    });
                    return true;
                }
                if (tail == "/undo" && method == "POST")
                {
                    if (work.GetValueOrDefault("undo") is not Dictionary<string, object?> undo || (int?)undo.GetValueOrDefault("afterRevision") != (int?)work["revision"])
                    { status = 409; json = OutcomeErr("同步后草稿又有改动，不能撤销覆盖。", "adaptation_undo_blocked"); return true; }
                    work["content"] = undo.GetValueOrDefault("content") ?? ""; work["baseSourceVersionId"] = undo.GetValueOrDefault("baseSourceVersionId") ?? work["baseSourceVersionId"];
                    work["revision"] = (int)work["revision"]! + 1; work["undo"] = null; work["updatedAt"] = OutcomeStamp();
                    json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["undone"] = true, ["draft"] = AdaptView(work) });
                    return true;
                }
            }
            if (sub == "/adaptations/sync" && method == "POST")
            {
                var sid = TTxt(el, "sourceVersionId");
                var ns = LibraryVersion(sid);
                if (ns == null) { status = 404; json = OutcomeErr("未找到通用教案版本。", "not_found"); return true; }
                var impact = AdaptImpactFor(sid);
                var allTargets = ((List<Dictionary<string, object?>>)impact["targets"]!).ToList();
                var newParas = ((string?)ns["content"] ?? "") is { Length: > 0 } nc ? nc.Split('\n').ToList() : new List<string>();
                if (!el.TryGetProperty("targets", out var rawTargets) || rawTargets.ValueKind != JsonValueKind.Array)
                { status = 422; json = OutcomeErr("请选择要同步的段落。", "invalid"); return true; }
                var results = new List<Dictionary<string, object?>>();
                foreach (var t in rawTargets.EnumerateArray())
                {
                    var aid = TTxt(t, "adaptationVersionId");
                    var target = allTargets.FirstOrDefault(x => (string?)x["adaptationVersionId"] == aid);
                    if (target == null) { status = 409; json = OutcomeErr("该班级适配稿不在受影响范围，未做任何同步。", "adaptation_stale"); return true; }
                    var work = OutcomeAdaptWork.First(x => (string?)x["id"] == (string?)target["draftId"]);
                    if (t.TryGetProperty("baseRevision", out var br) && TInt(t, "baseRevision") != (int)work["revision"]!)
                    { status = 409; json = OutcomeErr("班级适配草稿已变化，请重新预览后再同步。", "adaptation_conflict"); return true; }
                    var items = ((List<Dictionary<string, object?>>)target["items"]!).ToList();
                    var chosen = new List<Dictionary<string, object?>>();
                    if (t.TryGetProperty("accept", out var acc) && acc.ValueKind == JsonValueKind.String && acc.GetString() == "all")
                        chosen = items.Where(it => (bool)it["canBatch"]!).ToList();
                    else if (t.TryGetProperty("accept", out var accArr) && accArr.ValueKind == JsonValueKind.Array)
                    {
                        var ids = accArr.EnumerateArray().Select(x => x.GetInt32()).ToHashSet();
                        chosen = items.Where(it => ids.Contains((int)it["index"]!)).ToList();
                        if (chosen.Count != ids.Count) { status = 422; json = OutcomeErr("所选段落不在本次差异范围内。", "invalid"); return true; }
                        if (chosen.Any(it => (bool)it["conflict"]!) && !TBool(t, "confirmConflicts"))
                        { status = 409; json = OutcomeErr("选中的段落包含手改冲突、删除或位置不明，需明确确认覆盖。", "adaptation_conflict"); return true; }
                        if (chosen.Count(it => (bool)it["conflict"]!) > 1)
                        { status = 409; json = OutcomeErr("冲突段落请逐项确认，一次只处理一个。", "adaptation_conflict"); return true; }
                    }
                    else { status = 422; json = OutcomeErr("请选择要同步的段落。", "invalid"); return true; }
                    var oldContent = (string?)work["content"] ?? ""; var oldBase = (string?)work["baseSourceVersionId"] ?? "";
                    var cur = oldContent.Length == 0 ? new List<string>() : oldContent.Split('\n').ToList();
                    var applied = new List<int>(); var skipped = new List<Dictionary<string, object?>>();
                    foreach (var it in chosen.OrderByDescending(x => (int)x["index"]!))
                    {
                        var idx = (int)it["index"]!;
                        if ((bool)it["alreadyApplied"]!) { skipped.Add(new Dictionary<string, object?> { ["index"] = idx, ["reason"] = "already_applied" }); continue; }
                        if (idx < newParas.Count)
                        {
                            while (cur.Count <= idx) cur.Add("");
                            if (cur[idx] == newParas[idx]) { skipped.Add(new Dictionary<string, object?> { ["index"] = idx, ["reason"] = "already_applied" }); continue; }
                            cur[idx] = newParas[idx];
                        }
                        else
                        {
                            if (idx >= cur.Count) { skipped.Add(new Dictionary<string, object?> { ["index"] = idx, ["reason"] = "already_missing" }); continue; }
                            cur.RemoveAt(idx);
                        }
                        applied.Add(idx);
                    }
                    var remaining = AdaptDiff((string?)LibraryVersion(oldBase)?["content"] ?? "", string.Join("\n", cur), (string?)ns["content"] ?? "");
                    var pending = remaining.Where(it => !(bool)it["alreadyApplied"]!).Select(it => (int)it["index"]!).ToList();
                    var complete = pending.Count == 0;
                    if (applied.Count > 0)
                    {
                        var newRev = (int)work["revision"]! + 1;
                        work["content"] = string.Join("\n", cur); work["revision"] = newRev; work["updatedAt"] = OutcomeStamp();
                        work["undo"] = new Dictionary<string, object?> { ["content"] = oldContent, ["baseSourceVersionId"] = oldBase, ["afterRevision"] = newRev, ["sourceVersionId"] = sid };
                        if (complete) work["baseSourceVersionId"] = sid;
                    }
                    results.Add(new Dictionary<string, object?>
                    {
                        ["adaptationVersionId"] = aid, ["draftId"] = work["id"], ["classId"] = target["classId"],
                        ["applied"] = applied.OrderBy(x => x).ToList(), ["skipped"] = skipped, ["pending"] = pending,
                        ["complete"] = complete, ["draft"] = AdaptView(work),
                    });
                }
                json = JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["updated"] = results, ["adoptedVersionsChanged"] = false, ["sourceVersionId"] = sid, ["requiresModel"] = false,
                });
                return true;
            }
            if (sub == "/adoptions" && method == "GET")
            {
                var allItems = new List<Dictionary<string, object?>>();
                foreach (var pid in OutcomeVersions.Where(v => v.GetValueOrDefault("adopted") is true).Select(v => (string?)v["projectId"] ?? "").Distinct())
                {
                    var lesson = OutcomeAdoptedFor(pid, "lesson"); var exercise = OutcomeAdoptedFor(pid, "exercise");
                    var classes = new List<Dictionary<string, object?>>();
                    foreach (var cid in OutcomeVersions.Where(v => (string?)v["projectId"] == pid && ((string?)v.GetValueOrDefault("classId") ?? "").Length > 0).Select(v => (string?)v["classId"] ?? "").Distinct())
                    {
                        var cl = OutcomeVersions.LastOrDefault(v => (string?)v["projectId"] == pid && (string?)v["kind"] == "lesson" && (string?)v.GetValueOrDefault("classId") == cid && v.GetValueOrDefault("adopted") is true);
                        var ce = OutcomeVersions.LastOrDefault(v => (string?)v["projectId"] == pid && (string?)v["kind"] == "exercise" && (string?)v.GetValueOrDefault("classId") == cid && v.GetValueOrDefault("adopted") is true);
                        if (cl == null && ce == null) continue;
                        classes.Add(new Dictionary<string, object?>
                        {
                            ["classId"] = cid, ["lesson"] = cl, ["exercise"] = ce, ["notice"] = ReusePairNotice(PickAdopted(pid, "lesson", cid), PickAdopted(pid, "exercise", cid)),
                        });
                    }
                    allItems.Add(new Dictionary<string, object?>
                    {
                        ["projectId"] = pid, ["title"] = (lesson ?? exercise ?? new Dictionary<string, object?>()).GetValueOrDefault("title") ?? pid,
                        ["lesson"] = lesson, ["exercise"] = exercise, ["notice"] = ReusePairNotice(lesson, exercise), ["classes"] = classes,
                    });
                }
                json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["items"] = allItems, ["total"] = allItems.Count });
                return true;
            }
            if (sub.StartsWith("/exports", StringComparison.Ordinal))
            {
                try
                {
                    if (sub == "/exports/preview" && method == "POST")
                    {
                        json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["preview"] = LibResolveExport(el), ["writes"] = false });
                        return true;
                    }
                    if (sub == "/exports" && method == "POST")
                    {
                        if (OutcomeExportFail) { status = 500; json = OutcomeErr("模拟导出写入失败：原清单与上次导出保持。", "internal"); return true; }
                        var resolved = LibResolveExport(el); var stamp = OutcomeStamp();
                        var doc = new Dictionary<string, object?>
                        {
                            ["id"] = OutcomeId("exp"), ["title"] = resolved["title"], ["classId"] = resolved["classId"], ["items"] = resolved["items"],
                            ["notices"] = resolved["notices"], ["fallbacks"] = resolved["fallbacks"], ["fallbackCount"] = resolved["fallbackCount"],
                            ["createdAt"] = stamp, ["updatedAt"] = stamp,
                        };
                        OutcomeExports.Add(doc);
                        json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["export"] = doc, ["notices"] = resolved["notices"] });
                        return true;
                    }
                    if (sub.StartsWith("/exports/", StringComparison.Ordinal))
                    {
                        var rest = sub["/exports/".Length..]; var slash = rest.IndexOf('/'); var eid = slash < 0 ? rest : rest[..slash]; var tail = slash < 0 ? "" : rest[slash..];
                        var ex = OutcomeExports.FirstOrDefault(x => (string?)x["id"] == eid);
                        if (ex == null) { status = 404; json = OutcomeErr("未找到这份导出记录。", "not_found"); return true; }
                        if (tail.Length == 0 && method == "GET") { json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["export"] = ex }); return true; }
                        if (tail.Length == 0 && method == "DELETE") { OutcomeExports.Remove(ex); json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["deleted"] = true, ["id"] = eid, ["adoptionsChanged"] = false }); return true; }
                        if (tail == "/items" && method == "POST")
                        {
                            var resolved = LibResolveExport(el); ex["items"] = resolved["items"]; ex["notices"] = resolved["notices"]; ex["updatedAt"] = OutcomeStamp();
                            json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["export"] = ex, ["adoptionsChanged"] = false, ["markdown"] = resolved["markdown"] });
                            return true;
                        }
                    }
                }
                catch (ArgumentException ex)
                {
                    status = ex.Message.StartsWith("not_found:", StringComparison.Ordinal) ? 404 : 409;
                    json = OutcomeErr(ex.Message.Contains(':') ? ex.Message[(ex.Message.IndexOf(':') + 1)..] : ex.Message, status == 404 ? "not_found" : "conflict");
                    return true;
                }
            }
            return false;
        }
    }
}
