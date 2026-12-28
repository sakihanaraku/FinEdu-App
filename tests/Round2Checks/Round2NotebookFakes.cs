using System.Text.Json;

namespace Round2Checks
{
    internal static partial class Program
    {
        /// <summary>
        /// 4B fake: isolated notebook data used by the original notebook page (studio/notebook/meta + entries)
        /// and the round2 reading service (round2/refs/notebook/outline). Both read the same in-memory dataset.
        /// Round-2 additions: mutable tags / entry overrides, delayed page/save responses and injected failures,
        /// so the real WPF notebook can be driven through paging races, tag rename/delete and save failure.
        /// </summary>
        private sealed partial class FakePracticeServer
        {
            public List<string> NotebookOutlineQueries { get; } = new();
            public List<string> NotebookEntryQueries { get; } = new();
            private bool notebookSeeded;

            public void SeedNotebook(int count)
            {
                lock (gate)
                {
                    notebookSeeded = true;
                    nbTotal = count;
                }
            }

            private int nbTotal = 130;

            // ---- mutable notebook state ----------------------------------------------------
            private sealed class NbTagState
            {
                public NbTagState(string id, string name) { Id = id; Name = name; }
                public string Id;
                public string Name;
            }

            private sealed class NbEntryOverride
            {
                public string? Text;
                public string? Note;
                public string? Subject;
                public string? Knowledge;
                public string? Mastery;
                public string[]? Tags;
            }

            private readonly List<NbTagState> nbTags = new() { new NbTagState("tag-focus", "重点"), new NbTagState("tag-easy", "易错") };
            private readonly Dictionary<string, NbEntryOverride> nbEntryOverrides = new(StringComparer.Ordinal);
            private int nbCustomTagSeq;
            private int nbEntryPatchSeq;

            /// <summary>Pages whose GET /studio/notebook/entries answer with a 503 (the attempt is still logged).</summary>
            public HashSet<int> NotebookFailPages { get; } = new();
            /// <summary>Number of upcoming PATCH /studio/notebook/entries/{id} calls to reject with 503.</summary>
            public int NotebookEntryPatchFailuresRemaining { get; set; }
            public int NotebookEntryPatchRequests { get; private set; }
            public int NotebookEntryPatchApplied { get; private set; }
            public List<string> NotebookEntryPatchBodies { get; } = new();
            /// <summary>Pages that wait for NotebookPageGate before answering (the server lock is released while waiting).</summary>
            public HashSet<int> NotebookGatedPages { get; } = new();
            public ManualResetEventSlim? NotebookPageGate { get; set; }
            public int NotebookGatedPageArrivals { get; private set; }
            /// <summary>While set, PATCH /studio/notebook/entries/{id} waits for the gate before applying/answering.</summary>
            public ManualResetEventSlim? NotebookSaveGate { get; set; }
            public int NotebookSaveArrivals { get; private set; }

            public string[] NotebookTagNames()
            {
                lock (gate) return nbTags.Select(t => t.Name).ToArray();
            }

            private string NbTagName(string id) => nbTags.FirstOrDefault(t => t.Id == id)?.Name ?? id;

            private static string NbError(string detail) =>
                JsonSerializer.Serialize(new Dictionary<string, object?> { ["detail"] = detail });

            private sealed record NbRow(int Index, string Id, string Subject, string Knowledge, string Mastery, string MasteryLabel, string[] Tags, string Note, string Text, string UpdatedAt);

            private static readonly (string Code, string Label)[] NbMastery =
            {
                ("understood", "已掌握"), ("fuzzy", "有点模糊"), ("unfamiliar", "未掌握"), ("unmarked", "未标记"),
            };

            private List<NbRow> NbDataset()
            {
                var rows = new List<NbRow>();
                for (var i = 0; i < nbTotal; i++)
                {
                    string subject, knowledge;
                    if (i < 80) { subject = "数学"; knowledge = i < 40 ? "一次函数" : "二次函数"; }
                    else if (i < 110) { subject = "物理"; knowledge = "牛顿定律"; }
                    else { subject = "英语"; knowledge = "时态"; }
                    var m = NbMastery[i % NbMastery.Length];
                    var tags = new List<string>();
                    if (i % 2 == 0 && nbTags.Any(t => t.Id == "tag-focus")) tags.Add("tag-focus");
                    if (i % 3 == 0 && nbTags.Any(t => t.Id == "tag-easy")) tags.Add("tag-easy");
                    var note = i % 5 == 0 ? $"{i + 1}号记录的手写备注" : "";
                    var text = $"第 {i + 1} 条摘录正文：{knowledge}要点回顾。";
                    var id = $"nb-{i + 1:000}";
                    if (nbEntryOverrides.TryGetValue(id, out var o))
                    {
                        if (o.Text != null) text = o.Text;
                        if (o.Note != null) note = o.Note;
                        if (o.Subject != null) subject = o.Subject;
                        if (o.Knowledge != null) knowledge = o.Knowledge;
                        if (o.Mastery != null && NbMastery.Any(x => x.Code == o.Mastery))
                            m = NbMastery.First(x => x.Code == o.Mastery);
                        if (o.Tags != null) tags = o.Tags.Where(t => nbTags.Any(x => x.Id == t)).ToList();
                    }
                    rows.Add(new NbRow(i, id, subject, knowledge, m.Code, m.Label, tags.ToArray(), note, text, "2026-12-" + ((i % 27) + 1).ToString("00") + "T10:00:00+08:00"));
                }
                return rows;
            }

            private static Dictionary<string, string> NbQuery(string path)
            {
                var map = new Dictionary<string, string>(StringComparer.Ordinal);
                var q = path.IndexOf('?');
                if (q < 0) return map;
                foreach (var part in path[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var eq = part.IndexOf('=');
                    if (eq < 0) { map[Uri.UnescapeDataString(part)] = ""; continue; }
                    map[Uri.UnescapeDataString(part[..eq])] = Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' '));
                }
                return map;
            }

            private List<NbRow> NbFilter(string query, string subject, string mastery, string tag, string sort)
            {
                IEnumerable<NbRow> rows = NbDataset();
                if (!string.IsNullOrEmpty(query))
                    rows = rows.Where(r => r.Text.Contains(query) || r.Note.Contains(query) || r.Subject.Contains(query) || r.Knowledge.Contains(query));
                if (!string.IsNullOrEmpty(subject) && subject != "all")
                    rows = rows.Where(r => r.Subject == subject);
                if (!string.IsNullOrEmpty(mastery) && mastery != "all")
                    rows = rows.Where(r => r.Mastery == mastery);
                if (!string.IsNullOrEmpty(tag) && tag != "all")
                    rows = rows.Where(r => r.Tags.Contains(tag));
                rows = sort switch
                {
                    "time" => rows.OrderByDescending(r => r.UpdatedAt, StringComparer.Ordinal).ThenBy(r => r.Index),
                    "mastery" => rows.OrderBy(r => Array.FindIndex(NbMastery, m => m.Code == r.Mastery)).ThenBy(r => r.Index),
                    "category" => rows.OrderBy(r => r.Knowledge, StringComparer.Ordinal).ThenBy(r => r.Subject, StringComparer.Ordinal).ThenBy(r => r.Index),
                    _ => rows.OrderBy(r => r.Subject, StringComparer.Ordinal).ThenBy(r => r.Knowledge, StringComparer.Ordinal).ThenBy(r => r.Index),
                };
                return rows.ToList();
            }

            private Dictionary<string, object?> NbEntryJson(NbRow r) => new()
            {
                ["id"] = r.Id,
                ["blocks"] = new object[] { new Dictionary<string, object?> { ["type"] = "text", ["text"] = r.Text } },
                ["plainText"] = r.Text,
                ["note"] = r.Note,
                ["subject"] = r.Subject,
                ["topic"] = r.Knowledge,
                ["mastery"] = r.Mastery,
                ["masteryLabel"] = r.MasteryLabel,
                ["tags"] = r.Tags.Select(t => new Dictionary<string, object?> { ["id"] = t, ["name"] = NbTagName(t) }).ToArray(),
                ["source"] = null,
                ["sourceState"] = "none",
                ["createdAt"] = r.UpdatedAt,
                ["updatedAt"] = r.UpdatedAt,
            };

            private Dictionary<string, object?> NbTagJson(NbTagState t) => new()
            {
                ["id"] = t.Id, ["name"] = t.Name, ["builtin"] = false,
            };

            private bool TryRouteStudioNotebook(string method, string path, string body, out int status, out string json)
            {
                status = 200;
                json = "{}";
                var p = path.Split('?')[0];
                if (method == "GET" && p == "/studio/notebook/meta")
                {
                    var rows = NbDataset();
                    var byMastery = new Dictionary<string, int>();
                    foreach (var m in NbMastery) byMastery[m.Code] = rows.Count(r => r.Mastery == m.Code);
                    json = JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["total"] = rows.Count,
                        ["subjects"] = rows.Select(r => r.Subject).Distinct().OrderBy(s => s, StringComparer.Ordinal).ToArray(),
                        ["tags"] = nbTags.Select(NbTagJson).ToArray(),
                        ["byMastery"] = byMastery,
                        ["uncategorized"] = rows.Count(r => r.Subject == "未分类"),
                    });
                    return true;
                }
                if (method == "GET" && p == "/studio/notebook/entries")
                {
                    NotebookEntryQueries.Add(path);
                    var q = NbQuery(path);
                    var page = int.TryParse(q.GetValueOrDefault("page", "1"), out var pn) ? Math.Max(1, pn) : 1;
                    var pageSize = int.TryParse(q.GetValueOrDefault("pageSize", "50"), out var ps) ? Math.Max(1, ps) : 50;
                    if (NotebookGatedPages.Contains(page) && NotebookPageGate is { } gate)
                    {
                        NotebookGatedPageArrivals++;
                        while (!gate.IsSet) Monitor.Wait(this.gate, 20);
                    }
                    if (NotebookFailPages.Contains(page))
                    {
                        status = 503;
                        json = NbError("模拟分页读取失败");
                        return true;
                    }
                    var rows = NbFilter(q.GetValueOrDefault("query", ""), q.GetValueOrDefault("subject", "all"), q.GetValueOrDefault("mastery", "all"), q.GetValueOrDefault("tag", "all"), q.GetValueOrDefault("sort", "subject"));
                    var slice = rows.Skip((page - 1) * pageSize).Take(pageSize).Select(NbEntryJson).ToArray();
                    json = JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["items"] = slice, ["page"] = page, ["pageSize"] = pageSize, ["total"] = rows.Count,
                        ["hasMore"] = page * pageSize < rows.Count, ["sort"] = q.GetValueOrDefault("sort", "subject"),
                    });
                    return true;
                }
                if (method == "POST" && p == "/studio/notebook/tags")
                {
                    var name = (JsonDocument.Parse(body).RootElement.GetProperty("name").GetString() ?? "").Trim();
                    if (nbTags.Any(t => t.Name == name))
                    {
                        status = 409;
                        json = NbError("标签名已存在。");
                        return true;
                    }
                    var tag = new NbTagState($"tag-custom-{++nbCustomTagSeq}", name);
                    nbTags.Add(tag);
                    json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["tag"] = NbTagJson(tag) });
                    return true;
                }
                if (method == "PATCH" && p.StartsWith("/studio/notebook/tags/", StringComparison.Ordinal))
                {
                    var id = p["/studio/notebook/tags/".Length..];
                    var name = (JsonDocument.Parse(body).RootElement.GetProperty("name").GetString() ?? "").Trim();
                    if (nbTags.Any(t => t.Name == name && t.Id != id))
                    {
                        status = 409;
                        json = NbError("标签名已存在。");
                        return true;
                    }
                    var tag = nbTags.FirstOrDefault(t => t.Id == id);
                    if (tag == null)
                    {
                        status = 404;
                        json = NbError("标签不存在。");
                        return true;
                    }
                    tag.Name = name;
                    json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["tag"] = NbTagJson(tag) });
                    return true;
                }
                if (method == "DELETE" && p.StartsWith("/studio/notebook/tags/", StringComparison.Ordinal))
                {
                    var id = p["/studio/notebook/tags/".Length..];
                    if (nbTags.RemoveAll(t => t.Id == id) == 0)
                    {
                        status = 404;
                        json = NbError("标签不存在。");
                        return true;
                    }
                    json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["deleted"] = true, ["id"] = id });
                    return true;
                }
                if (method == "PATCH" && p.StartsWith("/studio/notebook/entries/", StringComparison.Ordinal))
                {
                    NotebookEntryPatchRequests++;
                    NotebookEntryPatchBodies.Add(body);
                    var id = p["/studio/notebook/entries/".Length..];
                    if (NotebookSaveGate is { } saveGate)
                    {
                        NotebookSaveArrivals++;
                        while (!saveGate.IsSet) Monitor.Wait(this.gate, 20);
                    }
                    if (NotebookEntryPatchFailuresRemaining > 0)
                    {
                        NotebookEntryPatchFailuresRemaining--;
                        status = 503;
                        json = NbError("模拟保存失败");
                        return true;
                    }
                    if (NbDataset().All(r => r.Id != id))
                    {
                        status = 404;
                        json = NbError("摘录不存在。");
                        return true;
                    }
                    var root = JsonDocument.Parse(body).RootElement;
                    var o = nbEntryOverrides.TryGetValue(id, out var existing) ? existing : new NbEntryOverride();
                    if (root.TryGetProperty("blocks", out var blocks) && blocks.ValueKind == JsonValueKind.Array)
                    {
                        var texts = blocks.EnumerateArray()
                            .Where(b => b.TryGetProperty("type", out var t) && t.GetString() == "text")
                            .Select(b => b.TryGetProperty("text", out var tx) ? tx.GetString() ?? "" : "")
                            .Where(s => s.Length > 0).ToList();
                        o.Text = texts.Count > 0 ? string.Join("\n\n", texts) : (o.Text ?? "");
                    }
                    if (root.TryGetProperty("note", out var note)) o.Note = note.GetString() ?? "";
                    if (root.TryGetProperty("subject", out var subj)) o.Subject = subj.GetString() ?? "";
                    if (root.TryGetProperty("topic", out var topic)) o.Knowledge = topic.GetString() ?? "";
                    if (root.TryGetProperty("mastery", out var mastery)) o.Mastery = mastery.GetString() ?? "";
                    if (root.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array)
                        o.Tags = tags.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToArray();
                    nbEntryOverrides[id] = o;
                    NotebookEntryPatchApplied++;
                    var row = NbDataset().First(r => r.Id == id);
                    json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["entry"] = NbEntryJson(row) });
                    return true;
                }
                return false;
            }

            private bool TryRouteRound2Notebook(string method, string path, string body, ref int status, ref string json)
            {
                var p = path.Split('?')[0];
                if (method != "GET" || p != "/round2/refs/notebook/outline") return false;
                var q = NbQuery(path);
                NotebookOutlineQueries.Add(path);
                var rows = NbFilter(q.GetValueOrDefault("query", ""), q.GetValueOrDefault("subject", "all"), q.GetValueOrDefault("mastery", "all"), q.GetValueOrDefault("tag", "all"), q.GetValueOrDefault("sort", "subject"));
                var subjects = rows.GroupBy(r => r.Subject).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g => new Dictionary<string, object?>
                    {
                        ["subject"] = g.Key, ["count"] = g.Count(),
                        ["children"] = g.GroupBy(r => r.Knowledge).OrderByDescending(k => k.Count()).ThenBy(k => k.Key, StringComparer.Ordinal)
                            .Select(k => new Dictionary<string, object?> { ["knowledge"] = k.Key, ["count"] = k.Count(), ["entryIds"] = k.Select(r => r.Id).ToArray() }).ToArray(),
                    }).ToArray();
                var reading = rows.Select((r, idx) => new Dictionary<string, object?>
                {
                    ["id"] = r.Id, ["order"] = idx, ["subject"] = r.Subject, ["knowledge"] = r.Knowledge, ["text"] = r.Text,
                    ["blocks"] = new object[] { new Dictionary<string, object?> { ["type"] = "text", ["text"] = r.Text } },
                    ["extras"] = new Dictionary<string, object?>
                    {
                        ["note"] = r.Note, ["mastery"] = r.Mastery, ["masteryLabel"] = r.MasteryLabel, ["tags"] = r.Tags.Select(NbTagName).ToArray(),
                        ["source"] = null, ["sourceState"] = "none", ["createdAt"] = r.UpdatedAt, ["updatedAt"] = r.UpdatedAt,
                    },
                }).ToArray();
                json = JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["role"] = "student",
                    ["filters"] = new Dictionary<string, object?>
                    {
                        ["query"] = q.GetValueOrDefault("query", ""), ["subject"] = q.GetValueOrDefault("subject", "all"),
                        ["mastery"] = q.GetValueOrDefault("mastery", "all"), ["tag"] = q.GetValueOrDefault("tag", "all"), ["sort"] = q.GetValueOrDefault("sort", "subject"),
                    },
                    ["total"] = rows.Count, ["serverTotal"] = rows.Count, ["complete"] = true,
                    ["pagesScanned"] = Math.Max(1, (rows.Count + 99) / 100),
                    ["counts"] = new Dictionary<string, object?>
                    {
                        ["subjects"] = rows.GroupBy(r => r.Subject).Select(g => new Dictionary<string, object?> { ["key"] = g.Key, ["name"] = g.Key, ["count"] = g.Count() }).ToArray(),
                        ["knowledge"] = rows.GroupBy(r => r.Knowledge).Select(g => new Dictionary<string, object?> { ["key"] = g.Key, ["name"] = g.Key, ["count"] = g.Count() }).ToArray(),
                        ["mastery"] = rows.GroupBy(r => r.Mastery).Select(g => new Dictionary<string, object?> { ["key"] = g.Key, ["name"] = g.First().MasteryLabel, ["count"] = g.Count() }).ToArray(),
                        ["tags"] = rows.SelectMany(r => r.Tags).GroupBy(t => NbTagName(t)).Select(g => new Dictionary<string, object?> { ["key"] = g.Key, ["name"] = g.Key, ["count"] = g.Count() }).ToArray(),
                    },
                    ["directory"] = subjects,
                    ["reading"] = reading,
                });
                return true;
            }
        }
    }
}
