using System.Text.Json;

namespace Round2Checks
{
    internal static partial class Program
    {
        /// <summary>
        /// 4A welcome-area fake: bookmark overview / create / delete, practice-question bookmarks,
        /// target invalidation and per-hint guidance dismissal. Mirrors the fields the real
        /// /round2/bookmarks service returns so the real WPF page can be driven end to end.
        /// </summary>
        private sealed partial class FakePracticeServer
        {
            public List<string> BookmarkBodies { get; } = new();
            public List<string> BookmarkDeletes { get; } = new();
            public List<string> GuidanceDismisses { get; } = new();
            public List<string> TargetDeletes { get; } = new();
            public bool BookmarkCreateFails;
            /// <summary>Simulates switching to another account: that account's server-side bookmarks are empty.</summary>
            public bool SwitchHomeEmpty;

            private readonly HashSet<string> homeDismissed = new();
            private readonly List<Dictionary<string, object?>> homeBookmarks = new();
            private int homeBookmarkSeq;
            private const string StalePracticeMessage = "原练习已删除，无法回看内容；书签可手动清除。";

            private static string HStr(Dictionary<string, object?> b, string key) =>
                b.TryGetValue(key, out var v) && v is string s ? s : "";

            private static object? HVal(Dictionary<string, object?> b, string key) =>
                b.TryGetValue(key, out var v) ? v : null;

            private static Dictionary<string, object?> HomeView(Dictionary<string, object?> b)
            {
                var gone = b.TryGetValue("gone", out var g) && g is true;
                if (gone)
                {
                    // A stale bookmark never carries the deleted body or its title/subject.
                    return new Dictionary<string, object?>
                    {
                        ["id"] = HStr(b, "id"), ["targetKind"] = HStr(b, "targetKind"), ["targetId"] = HStr(b, "targetId"),
                        ["turnId"] = "", ["questionNo"] = HVal(b, "questionNo") ?? 0, ["positionLabel"] = HStr(b, "positionLabel"),
                        ["state"] = "stale", ["stale"] = true, ["bookmarked"] = true, ["alsoRecent"] = false,
                        ["message"] = StalePracticeMessage, ["createdAt"] = HStr(b, "createdAt"), ["updatedAt"] = HStr(b, "updatedAt"),
                    };
                }
                var view = new Dictionary<string, object?>(b);
                view.Remove("gone");
                view["bookmarked"] = true;
                view["stale"] = false;
                view["state"] = "active";
                view["alsoRecent"] = false;
                view["title"] = HStr(b, "title");
                view["subject"] = HStr(b, "subject");
                view["topic"] = HStr(b, "topic");
                view["preview"] = HStr(b, "preview");
                view["note"] = HStr(b, "note");
                return view;
            }

            private bool TryRouteRound2Home(string method, string path, string body, ref int status, ref string json)
            {
                var p = path.Split('?')[0];
                if (!p.StartsWith("/round2/bookmarks", StringComparison.Ordinal)) return false;

                if (method == "GET" && p == "/round2/bookmarks/overview")
                {
                    var items = new List<Dictionary<string, object?>>();
                    if (SwitchHomeEmpty)
                    {
                        json = JsonSerializer.Serialize(new Dictionary<string, object?>
                        {
                            ["role"] = "student", ["items"] = items, ["total"] = 0, ["limit"] = 4, ["note"] = "",
                        });
                        return true;
                    }
                    // 与真实书签服务一致：最近会话来自学生的真实工作室会话；书签若指向其中一条，
                    // 合并为一行并标记 alsoRecent=true，不再重复列一条最近会话。
                    var studentSessions = StudioSessions.Where(s => s.Kind == "student" && s.Id.Length > 0)
                        .OrderByDescending(s => s.UpdatedAt).ToList();
                    var recentIds = new HashSet<string>(studentSessions.Select(s => s.Id)) { "sess-recent-1" };
                    foreach (var b in Enumerable.Reverse(homeBookmarks))
                    {
                        var view = HomeView(b);
                        view["alsoRecent"] = HStr(b, "targetKind") == "conversation" && recentIds.Contains(HStr(b, "targetId"));
                        items.Add(view);
                    }
                    foreach (var s in studentSessions)
                    {
                        if (items.Any(i => HStr(i, "targetKind") == "conversation" && HStr(i, "targetId") == s.Id)) continue;
                        items.Add(new Dictionary<string, object?>
                        {
                            ["id"] = "recent:" + s.Id, ["targetKind"] = "conversation", ["targetId"] = s.Id, ["turnId"] = "",
                            ["positionLabel"] = "", ["createdAt"] = s.CreatedAt, ["updatedAt"] = s.UpdatedAt,
                            ["bookmarked"] = false, ["state"] = "active", ["stale"] = false,
                            ["title"] = s.Title.Length > 0 ? s.Title : "未命名会话", ["subject"] = s.Subject, ["topic"] = s.Topic,
                            ["preview"] = "", ["note"] = "", ["alsoRecent"] = false,
                        });
                    }
                    if (!items.Any(i => HStr(i, "targetId") == "sess-recent-1"))
                    {
                        items.Add(new Dictionary<string, object?>
                        {
                            ["id"] = "recent:sess-recent-1", ["targetKind"] = "conversation", ["targetId"] = "sess-recent-1", ["turnId"] = "",
                            ["positionLabel"] = "", ["createdAt"] = "2026-12-27T02:00:00+08:00", ["updatedAt"] = "2026-12-27T02:10:00+08:00",
                            ["bookmarked"] = false, ["state"] = "active", ["title"] = "最近一次数学会话", ["subject"] = "数学", ["topic"] = "一次函数",
                            ["preview"] = "一次函数", ["note"] = "", ["alsoRecent"] = false,
                        });
                    }
                    var allItems = items.OrderByDescending(i => HStr(i, "state") == "active")
                        .ThenByDescending(i => HStr(i, "updatedAt"), StringComparer.Ordinal).ToList();
                    var limit = 4;
                    var query = path.Contains("limit=", StringComparison.Ordinal) ? path[(path.IndexOf("limit=", StringComparison.Ordinal) + 6)..] : "";
                    if (query.Length > 0) int.TryParse(query.Split('&')[0], out limit);
                    limit = Math.Max(1, Math.Min(30, limit));
                    json = JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["role"] = "student", ["items"] = allItems.Take(limit).ToList(), ["total"] = allItems.Count, ["limit"] = limit, ["note"] = "",
                        ["counts"] = new Dictionary<string, object?>
                        {
                            ["bookmarks"] = allItems.Count(i => i.TryGetValue("bookmarked", out var bm) && bm is true),
                            ["recent"] = allItems.Count(i => !(i.TryGetValue("bookmarked", out var bm2) && bm2 is true)),
                        },
                    });
                    return true;
                }

                if (method == "GET" && p == "/round2/bookmarks")
                {
                    var items = new List<Dictionary<string, object?>>();
                    if (SwitchHomeEmpty)
                    {
                        json = JsonSerializer.Serialize(new Dictionary<string, object?>
                        {
                            ["role"] = "student", ["items"] = items, ["total"] = 0,
                        });
                        return true;
                    }
                    foreach (var b in Enumerable.Reverse(homeBookmarks))
                        items.Add(HomeView(b));
                    json = JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["role"] = "student", ["items"] = items, ["total"] = items.Count,
                    });
                    return true;
                }

                if (method == "GET" && p == "/round2/bookmarks/guidance")
                {
                    if (SwitchHomeEmpty)
                    {
                        json = JsonSerializer.Serialize(new Dictionary<string, object?>
                        {
                            ["role"] = "student", ["hints"] = Array.Empty<object>(), ["pending"] = Array.Empty<object>(), ["pendingKeys"] = Array.Empty<string>(),
                        });
                        return true;
                    }
                    var defs = new (string Key, string Title, string Body)[]
                    {
                        ("chat.selection", "划选文字，随时追问", "在回答里选中一段文字，就能把这段话带进下一个问题。"),
                        ("bookmark.intro", "把重要回答收进「近期」", "回答下方的「书签」会把它固定到欢迎区的「近期」，换一天也能找回来。"),
                    };
                    var pending = new List<Dictionary<string, object?>>();
                    var pendingKeys = new List<string>();
                    var hints = new List<Dictionary<string, object?>>();
                    foreach (var d in defs)
                    {
                        var done = homeDismissed.Contains(d.Key);
                        var hint = new Dictionary<string, object?>
                        {
                            ["key"] = d.Key, ["title"] = d.Title, ["body"] = d.Body,
                            ["dismissed"] = done, ["dismissedAt"] = done ? "2026-12-27T03:00:00+08:00" : "",
                        };
                        hints.Add(hint);
                        if (!done) { pending.Add(hint); pendingKeys.Add(d.Key); }
                    }
                    json = JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["role"] = "student", ["hints"] = hints, ["pending"] = pending, ["pendingKeys"] = pendingKeys,
                    });
                    return true;
                }

                if (method == "POST" && p.StartsWith("/round2/bookmarks/guidance/", StringComparison.Ordinal) && p.EndsWith("/dismiss", StringComparison.Ordinal))
                {
                    var key = Uri.UnescapeDataString(p["/round2/bookmarks/guidance/".Length..^"/dismiss".Length]);
                    GuidanceDismisses.Add(key);
                    var first = homeDismissed.Add(key);
                    json = JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["key"] = key, ["dismissed"] = true, ["alreadyDismissed"] = !first, ["dismissedAt"] = "2026-12-27T03:00:00+08:00",
                    });
                    return true;
                }

                if (method == "POST" && p == "/round2/bookmarks/targets/delete")
                {
                    TargetDeletes.Add(body);
                    string F(string name)
                    {
                        try { using var doc = JsonDocument.Parse(body); return doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : ""; }
                        catch { return ""; }
                    }
                    var kind = F("targetKind");
                    var target = F("targetId");
                    var marked = 0;
                    foreach (var b in homeBookmarks)
                    {
                        if ((HStr(b, "targetKind") == "practice" || HStr(b, "targetKind") == "conversation") &&
                            HStr(b, "targetKind") == kind && HStr(b, "targetId") == target)
                        {
                            b["gone"] = true;
                            marked++;
                        }
                    }
                    json = JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["marked"] = true, ["targetKind"] = kind, ["targetId"] = target, ["staleBookmarks"] = marked,
                    });
                    return true;
                }

                if (method == "POST" && p == "/round2/bookmarks")
                {
                    BookmarkBodies.Add(body);
                    if (BookmarkCreateFails)
                    {
                        status = 503;
                        json = "{\"detail\":\"书签服务暂时不可用，请稍后再试。\"}";
                        return true;
                    }
                    string F(string name)
                    {
                        try { using var doc = JsonDocument.Parse(body); return doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : ""; }
                        catch { return ""; }
                    }
                    int N(string name)
                    {
                        try { using var doc = JsonDocument.Parse(body); return doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0; }
                        catch { return 0; }
                    }
                    var doc2 = new Dictionary<string, object?>
                    {
                        ["id"] = $"bm-{++homeBookmarkSeq}", ["targetKind"] = F("targetKind"), ["targetId"] = F("targetId"), ["turnId"] = F("turnId"),
                        ["questionNo"] = N("questionNo"),
                        ["positionLabel"] = F("positionLabel"), ["createdAt"] = "2026-12-27T03:00:00+08:00", ["updatedAt"] = "2026-12-27T03:00:00+08:00",
                        ["title"] = F("title"), ["subject"] = F("subject"), ["topic"] = F("topic"), ["preview"] = F("preview"), ["note"] = F("note"),
                        ["turnOrdinal"] = N("turnOrdinal"), ["gone"] = false,
                    };
                    homeBookmarks.Add(doc2);
                    json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["item"] = HomeView(doc2), ["deduped"] = false });
                    return true;
                }

                if (method == "DELETE" && p.StartsWith("/round2/bookmarks/", StringComparison.Ordinal))
                {
                    var id = Uri.UnescapeDataString(p["/round2/bookmarks/".Length..]);
                    BookmarkDeletes.Add(id);
                    homeBookmarks.RemoveAll(b => HStr(b, "id") == id);
                    json = "{\"deleted\":true}";
                    return true;
                }

                status = 404;
                json = "{\"detail\":\"bookmark route not stubbed\"}";
                return true;
            }
        }
    }
}
