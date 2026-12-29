using System.Collections;
using System.Text.Json;

namespace Round2Checks;

// 7B 回收站联动的隔离假服务：只模拟外部契约（加密、事务由 Python 真实服务单测证明），
// 让真实 WPF 删除/恢复/彻底删除入口可以覆盖双存储补偿与界面文案。
internal static partial class Program
{
    private sealed partial class FakePracticeServer
    {
        public bool TrashRestoreFail { get; set; }
        public ManualResetEventSlim OutcomeProjectTrashGate { get; } = new(true);

        // 路由在后台线程持 gate 改状态；测试轮询时在同一把锁下取快照，避免枚举到一半的集合。
        public List<T> Snapshot<T>(List<T> items) { lock (gate) return items.ToList(); }
        public Dictionary<string, Dictionary<string, object?>> Snapshot(Dictionary<string, Dictionary<string, object?>> items)
        {
            lock (gate) return items.ToDictionary(kv => kv.Key, kv => new Dictionary<string, object?>(kv.Value));
        }

        private static Dictionary<string, object?> CloneFakeMap(Dictionary<string, object?> source) =>
            source.ToDictionary(kv => kv.Key, kv => CloneFakeValue(kv.Value));

        private static object? CloneFakeValue(object? value)
        {
            if (value is Dictionary<string, object?> map) return CloneFakeMap(map);
            if (value is string[] strings) return strings.ToArray();
            if (value is string or null or bool or int or long or double or decimal or float) return value;
            if (value is IEnumerable sequence)
                return sequence.Cast<object?>().Select(CloneFakeValue).ToArray();
            return value;
        }

        private static List<Dictionary<string, object?>> CloneFakeMaps(IEnumerable<Dictionary<string, object?>> rows) =>
            rows.Select(CloneFakeMap).ToList();

        private Dictionary<string, object?> TrashItemView(FakeTrashItem t)
        {
            var view = new Dictionary<string, object?>
            {
                ["id"] = t.Id, ["sourceKind"] = t.SourceKind, ["sourceId"] = t.SourceId, ["title"] = t.Title,
                ["movedAt"] = t.MovedAt, ["expiresAt"] = t.ExpiresAt, ["retentionDays"] = TrashRetentionDays,
                ["daysRemaining"] = t.DaysRemaining, ["expiringSoon"] = t.ExpiringSoon,
                ["restoreKind"] = string.IsNullOrEmpty(t.RestoreKind) ? t.SourceKind : t.RestoreKind,
                ["legacy"] = false, ["approxBytes"] = 120, ["state"] = "active", ["independentItemsUntouched"] = true,
            };
            if (t.ClientPayload is { ValueKind: JsonValueKind.Object } client)
            {
                view["hasClientPayload"] = true;
                view["clientKind"] = client.TryGetProperty("kind", out var ck) && ck.ValueKind == JsonValueKind.String ? ck.GetString() ?? "" : "";
                if (view["clientKind"] as string == "desktop-project-v1")
                {
                    view["desktopFile"] = client.TryGetProperty("file", out var file) && file.ValueKind == JsonValueKind.String ? file.GetString() ?? "" : "";
                    if (client.TryGetProperty("project", out var project) && project.ValueKind == JsonValueKind.Object)
                    {
                        if ((project.TryGetProperty("Id", out var pid) && pid.ValueKind == JsonValueKind.String) ||
                            (project.TryGetProperty("id", out pid) && pid.ValueKind == JsonValueKind.String))
                            view["desktopProjectId"] = pid.GetString() ?? "";
                    }
                }
            }
            return view;
        }

        private bool FakeMoveOutcomeProjectToTrash(string pid, JsonElement rootEl, ref int status, ref string json)
        {
            if (!OutcomeProjectTrashGate.IsSet) OutcomeProjectTrashGate.Wait(6000);
            var existing = TrashItems.FirstOrDefault(t => t.SourceKind == "outcome_project" && t.SourceId == pid);
            if (existing != null)
            {
                json = JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["deleted"] = existing.Payload?.GetValueOrDefault("deleted") ?? 0, ["projectId"] = pid,
                    ["removedFavorites"] = existing.Payload?.GetValueOrDefault("removedFavorites") ?? 0,
                    ["preservedArchives"] = existing.Payload?.GetValueOrDefault("preservedArchives") ?? 0,
                    ["trashId"] = existing.Id, ["alreadyTrashed"] = true, ["item"] = TrashItemView(existing),
                });
                return true;
            }
            var versions = CloneFakeMaps(OutcomeVersions.Where(v => (string?)v["projectId"] == pid));
            var removedIds = versions.Select(v => (string?)v["id"] ?? "").ToHashSet();
            OutcomeVersions.RemoveAll(v => (string?)v["projectId"] == pid);
            var hasDraft = OutcomeDrafts.TryGetValue(pid, out var draft);
            Dictionary<string, object?>? draftCopy = hasDraft && draft != null ? CloneFakeMap(draft) : null;
            OutcomeDrafts.Remove(pid);
            var works = CloneFakeMaps(OutcomeAdaptWork.Where(w => (string?)w["projectId"] == pid));
            OutcomeAdaptWork.RemoveAll(w => (string?)w["projectId"] == pid);
            var favorites = new List<Dictionary<string, object?>>();
            var preserved = 0;
            foreach (var libraryItem in OutcomeLibraryItems.ToList())
            {
                if (!removedIds.Contains((string?)libraryItem.GetValueOrDefault("sourceVersionId") ?? "")) continue;
                if (libraryItem.GetValueOrDefault("archived") is true) { preserved++; continue; }
                favorites.Add(CloneFakeMap(libraryItem));
                OutcomeLibraryItems.Remove(libraryItem);
            }
            var title = TTxt(rootEl, "title");
            if (title.Length == 0) title = (string?)(versions.FirstOrDefault()?.GetValueOrDefault("title")) ?? "未命名教学项目";
            var payload = new Dictionary<string, object?>
            {
                ["kind"] = "outcome-project-bundle-v1", ["projectId"] = pid, ["versions"] = versions,
                ["draft"] = draftCopy, ["adaptWorks"] = works, ["favoriteItems"] = favorites,
                ["deleted"] = versions.Count + (hasDraft ? 1 : 0) + works.Count + favorites.Count,
                ["removedFavorites"] = favorites.Count, ["preservedArchives"] = preserved,
            };
            JsonElement? desktop = null;
            if (rootEl.ValueKind == JsonValueKind.Object && rootEl.TryGetProperty("desktopProject", out var dp) &&
                dp.ValueKind == JsonValueKind.Object) desktop = dp.Clone();
            var movedAt = DateTime.UtcNow;
            var trashItem = new FakeTrashItem
            {
                Id = $"tr-{++r2Seq}", Title = title, SourceKind = "outcome_project", SourceId = pid,
                RestoreKind = "outcome_project", MovedAt = movedAt.ToString("o"), ExpiresAt = movedAt.AddDays(30).ToString("o"),
                DaysRemaining = 30, ExpiringSoon = false, Payload = payload, ClientPayload = desktop,
            };
            TrashItems.Add(trashItem);
            json = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["deleted"] = payload["deleted"], ["deletedDocuments"] = payload["deleted"], ["projectId"] = pid,
                ["removedFavorites"] = favorites.Count, ["preservedArchives"] = preserved,
                ["trashId"] = trashItem.Id, ["alreadyTrashed"] = false, ["item"] = TrashItemView(trashItem),
            });
            return true;
        }

        private bool RestoreTrashItem(FakeTrashItem item, ref int status, ref string json)
        {
            if (TrashRestoreFail)
            {
                status = 500;
                json = OutcomeErr("模拟回收站恢复失败：原条目仍保留。", "internal");
                return true;
            }
            if (item.SourceKind == "outcome_project")
            {
                var p = item.Payload;
                if (p == null) { status = 422; json = OutcomeErr("回收站中的项目快照不完整。", "invalid"); return true; }
                var pid = item.SourceId;
                var versions = p.GetValueOrDefault("versions") as List<Dictionary<string, object?>> ?? new();
                var favorites = p.GetValueOrDefault("favoriteItems") as List<Dictionary<string, object?>> ?? new();
                var works = p.GetValueOrDefault("adaptWorks") as List<Dictionary<string, object?>> ?? new();
                var draft = p.GetValueOrDefault("draft") as Dictionary<string, object?>;
                var conflict = OutcomeVersions.Any(v => (string?)v["projectId"] == pid) ||
                               OutcomeAdaptWork.Any(w => (string?)w["projectId"] == pid) ||
                               OutcomeDrafts.ContainsKey(pid) ||
                               favorites.Any(f => OutcomeLibraryItems.Any(x => (string?)x["id"] == (string?)f["id"]));
                if (conflict) { status = 409; json = OutcomeErr("原位置已有该课题的新内容或成果，未恢复；回收站副本仍保留。", "restore_conflict"); return true; }
                OutcomeVersions.AddRange(CloneFakeMaps(versions));
                if (draft != null) OutcomeDrafts[pid] = CloneFakeMap(draft);
                OutcomeAdaptWork.AddRange(CloneFakeMaps(works));
                OutcomeLibraryItems.AddRange(CloneFakeMaps(favorites));
                TrashItems.Remove(item);
                json = JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["restored"] = true, ["trashId"] = item.Id, ["sourceKind"] = item.SourceKind, ["sourceId"] = item.SourceId,
                    ["restoreKind"] = item.SourceKind, ["restoredId"] = item.SourceId, ["restoredProjectId"] = pid,
                    ["restoredDocuments"] = versions.Count + (draft != null ? 1 : 0) + works.Count,
                    ["restoredFavorites"] = favorites.Count, ["scored"] = false, ["notified"] = false, ["copiesRevived"] = 0,
                });
                return true;
            }
            if (item.RestoreKind == "library_item")
            {
                var payload = item.Payload;
                if (payload == null) { status = 422; json = OutcomeErr("回收站中的归档快照不完整。", "invalid"); return true; }
                var id = (string?)payload.GetValueOrDefault("id") ?? item.SourceId;
                if (OutcomeLibraryItems.Any(x => (string?)x["id"] == id))
                {
                    status = 409;
                    json = OutcomeErr("原位置已有同标识的收藏或归档，未覆盖；回收站副本仍保留。", "restore_conflict");
                    return true;
                }
                OutcomeLibraryItems.Add(CloneFakeMap(payload));
                TrashItems.Remove(item);
                json = JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["restored"] = true, ["trashId"] = item.Id, ["sourceKind"] = item.SourceKind, ["sourceId"] = item.SourceId,
                    ["restoreKind"] = "libitem", ["restoredId"] = id, ["scored"] = false, ["notified"] = false, ["copiesRevived"] = 0,
                });
                return true;
            }
            TrashItems.Remove(item);
            json = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["restored"] = true, ["trashId"] = item.Id, ["sourceKind"] = item.SourceKind, ["sourceId"] = item.SourceId,
                ["restoreKind"] = item.SourceKind, ["restoredId"] = item.SourceId, ["restoredTo"] = "studio",
                ["editable"] = true, ["scored"] = false, ["notified"] = false, ["copiesRevived"] = 0,
            });
            return true;
        }
    }
}
