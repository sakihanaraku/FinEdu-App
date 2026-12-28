using System.Text.Json;

namespace Round2Checks
{
    internal static partial class Program
    {
        /// <summary>
        /// Fake round2 endpoints for the two desktop gaps: variant authorization
        /// (preview → confirm → authorize → submit → poll/cancel/wait/use) and recycle bin.
        /// </summary>
        private sealed partial class FakePracticeServer
        {
            private int r2Seq;

            // ---- knobs ----
            /// <summary>"ai" (default, needs authorization), "local" (template declared by server) or "error".</summary>
            public string VariantMode = "ai";
            public string VariantChoicesJson = "{\"dependencyRequired\":false,\"reason\":\"\",\"options\":[]}";
            public bool AutoCompleteVariant;
            public string VariantResultTitle = "变式第 1 题：下列函数中，y 是 x 的一次函数的是（　）";

            // ---- observations ----
            public List<string> VariantPreviewBodies { get; } = new();
            public List<string> VariantAuthorizeBodies { get; } = new();
            public List<string> VariantSubmitBodies { get; } = new();
            public List<string> WaiterCancelCalls { get; } = new();
            public List<string> TaskCancelCalls { get; } = new();
            public List<string> R2Log { get; } = new();
            public int TemplateVariantCalls => CountLog(l => l == "POST /coach/variants/generate");
            public int VariantPreviewCount => CountLog(l => l == "POST /round2/tasks/variant/preview");
            public int VariantAuthorizeCount => CountLog(l => l == "POST /round2/tasks/variant/authorize");
            public int VariantSubmitCount => CountLog(l => l == "POST /round2/tasks/variant" && !l.Contains("preview") && !l.Contains("authorize"));
            public List<FakeR2Task> R2Tasks { get; } = new();
            public List<FakeR2Waiter> R2Waiters { get; } = new();
            public List<FakeTrashItem> TrashItems { get; } = new();
            public int TrashRetentionDays = 30;
            public List<string> TrashRestores { get; } = new();
            public List<string> TrashPurges { get; } = new();
            public int TrashCleanupCalls => CountLog(l => l == "POST /round2/trash/cleanup");

            public sealed class FakeR2Task
            {
                public string Id = "", State = "running", Title = "变式训练", SourceKey = "src-variant-1", Error = "", ResultJson = "";
                public int Version = 1, ModelCalls;
                public bool Waiting;
                public string WaiterId = "";
            }

            public sealed class FakeR2Waiter
            {
                public string Id = "", State = "waiting", Mode = "wait", Kind = "task", TaskId = "", Reason = "", SourceKey = "src-variant-1";
                public string VersionId = "";
                public int Version = 1;
            }

            public sealed class FakeTrashItem
            {
                public string Id = "", Title = "", SourceKind = "studio_session", SourceId = "", State = "active";
                public string RestoreKind = "";
                public string MovedAt = "", ExpiresAt = "";
                public double DaysRemaining = 12;
                public bool ExpiringSoon;
                public bool Expired;
                public bool ExpireOnCleanup;
                public Dictionary<string, object?>? Payload;
                public JsonElement? ClientPayload;
            }

            // ---- helpers for checks ----

            public void SeedTrash(string title, string kind = "studio_session", double daysRemaining = 12,
                bool expiringSoon = false, bool expired = false, bool expireOnCleanup = false)
            {
                lock (gate)
                {
                    var id = $"tr-{++r2Seq}";
                    TrashItems.Add(new FakeTrashItem
                    {
                        Id = id, Title = title, SourceKind = kind, SourceId = "src-" + id,
                        MovedAt = "2026-12-20T10:00:00+08:00", ExpiresAt = "2027-01-19T10:00:00+08:00",
                        DaysRemaining = daysRemaining, ExpiringSoon = expiringSoon, Expired = expired, ExpireOnCleanup = expireOnCleanup,
                    });
                }
            }

            public FakeR2Task? FindR2Task(string id)
            {
                lock (gate) return R2Tasks.FirstOrDefault(t => t.Id == id);
            }

            public FakeR2Task? LatestR2Task()
            {
                lock (gate) return R2Tasks.LastOrDefault();
            }

            /// <summary>Marks the newest (or given) variant task as completed with an AI-verified result.</summary>
            public void CompleteVariantTask(string? taskId = null)
            {
                lock (gate)
                {
                    var task = taskId == null ? R2Tasks.LastOrDefault() : R2Tasks.FirstOrDefault(t => t.Id == taskId);
                    if (task == null) throw new Exception("No round2 task to complete.");
                    task.State = "completed";
                    task.ResultJson = VariantResultJson(VariantResultTitle);
                    task.Error = "";
                }
            }

            public void FailVariantTask(string error, string? taskId = null)
            {
                lock (gate)
                {
                    var task = taskId == null ? R2Tasks.LastOrDefault() : R2Tasks.FirstOrDefault(t => t.Id == taskId);
                    if (task == null) throw new Exception("No round2 task to fail.");
                    task.State = "failed";
                    task.Error = error;
                }
            }

            /// <summary>Releases a waiting variant task: the waiter gets a finished task with a ready result.</summary>
            public string ReleaseWaiterWithResult(string waiterId)
            {
                lock (gate)
                {
                    var waiter = R2Waiters.FirstOrDefault(w => w.Id == waiterId) ?? throw new Exception("Unknown waiter " + waiterId);
                    var task = new FakeR2Task
                    {
                        Id = $"r2t-{++r2Seq}", Title = "变式训练", SourceKey = waiter.SourceKey, State = "completed",
                        Version = 2, ResultJson = VariantResultJson("等待后生成的变式第 1 题：下列函数中，y 是 x 的一次函数的是（　）"),
                    };
                    R2Tasks.Add(task);
                    waiter.State = "released";
                    waiter.TaskId = task.Id;
                    return task.Id;
                }
            }

            public void PauseWaiter(string waiterId, string reason)
            {
                lock (gate)
                {
                    var waiter = R2Waiters.FirstOrDefault(w => w.Id == waiterId) ?? throw new Exception("Unknown waiter " + waiterId);
                    waiter.State = "paused";
                    waiter.Reason = reason;
                }
            }

            private string VariantResultJson(string title)
            {
                var result = new Dictionary<string, object?>
                {
                    ["sessionId"] = "vs-" + r2Seq, ["topic"] = "一次函数", ["knowledge"] = "一次函数定义",
                    ["errorType"] = "概念混淆", ["mistakeId"] = "m-1", ["minutes"] = 6, ["note"] = "", ["source"] = "ai",
                    ["items"] = new object[]
                    {
                        new Dictionary<string, object?>
                        {
                            ["id"] = "v1", ["type"] = "choice", ["stem"] = title,
                            ["options"] = new[] { "y = x²", "y = 2x + 1", "y = 1/x", "y = √x" },
                            ["focus"] = "一次函数的定义", ["knowledge"] = "一次函数定义", ["reference"] = "", ["source"] = "ai", ["templateId"] = "",
                        },
                    },
                };
                return JsonSerializer.Serialize(result);
            }

            private Dictionary<string, object?> R2Recipient() => new()
            {
                ["provider"] = "deepseek", ["providerName"] = "DeepSeek 官方", ["model"] = "deepseek-chat",
                ["modelName"] = "DeepSeek-V3.2", ["endpoint"] = "https://api.deepseek.com/v1", ["custom"] = false,
            };

            private string R2Fingerprint(string body)
            {
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("dependency", out var dep) && dep.ValueKind == JsonValueKind.Object)
                        return "vf-dep-1";
                }
                catch { }
                return VariantMode == "ai" ? "vf-ai-1" : "vf-local";
            }

            private Dictionary<string, object?> R2Preview(string body)
            {
                var model = "deepseek-chat";
                var effort = "none";
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("model", out var m)) model = m.GetString() ?? model;
                    if (doc.RootElement.TryGetProperty("effort", out var e)) effort = e.GetString() ?? effort;
                }
                catch { }
                if (VariantMode == "local")
                {
                    return new Dictionary<string, object?>
                    {
                        ["operation"] = "variant", ["sourceKey"] = "variant:src-1", ["inputVersion"] = "v0", ["aiSupported"] = false,
                        ["usesModel"] = false, ["requiresAuthorization"] = false, ["requiresConfirm"] = false, ["recipient"] = null,
                        ["fields"] = Array.Empty<object>(), ["requestLimit"] = 0, ["maxRequests"] = 0,
                        ["costNotice"] = "本题型使用本地模板生成，不调用模型，不产生费用。",
                        ["dataNotice"] = "本题型全部在本地生成，不向任何接收方发送资料。",
                        ["retryNotice"] = "", ["fallbackNotice"] = "",
                        ["fingerprint"] = "", ["expiresInSeconds"] = 0, ["model"] = model, ["effort"] = effort,
                    };
                }
                var preview = new Dictionary<string, object?>
                {
                    ["operation"] = "variant", ["sourceKey"] = "variant:src-1", ["inputVersion"] = "v0", ["aiSupported"] = true,
                    ["usesModel"] = true, ["requiresAuthorization"] = true, ["requiresConfirm"] = true, ["recipient"] = R2Recipient(),
                    ["fields"] = new object[]
                    {
                        new Dictionary<string, object?> { ["key"] = "knowledge", ["label"] = "知识点", ["value"] = "一次函数定义" },
                        new Dictionary<string, object?> { ["key"] = "topic", ["label"] = "课题", ["value"] = "一次函数" },
                        new Dictionary<string, object?> { ["key"] = "errorType", ["label"] = "错因", ["value"] = "概念混淆" },
                        new Dictionary<string, object?> { ["key"] = "count", ["label"] = "题目数量", ["value"] = "3 道" },
                    },
                    ["scope"] = new Dictionary<string, object?>
                    {
                        ["fields"] = new[] { "knowledge", "topic", "errorType", "count" }, ["count"] = 3,
                        ["excluded"] = new[] { "本地学习档案与其他错题", "图片与其他资料", "账户信息与服务商密钥" },
                    },
                    ["requestLimit"] = 2, ["maxRequests"] = 2,
                    ["costNotice"] = "将调用模型生成变式题，最多发送 2 次，可能产生模型调用费用。",
                    ["dataNotice"] = "只发送上方列出的题目信息，不发送学习档案、图片或账户信息。",
                    ["retryNotice"] = "若生成失败，最多自动重试 1 次。",
                    ["fallbackNotice"] = "若模型结果未通过数学验证，会用本地模板补足并明确标注。",
                    ["fingerprint"] = R2Fingerprint(body), ["expiresInSeconds"] = 600, ["model"] = model, ["effort"] = effort,
                };
                if (R2Fingerprint(body) == "vf-dep-1")
                    preview["waitingFor"] = new Dictionary<string, object?>
                    {
                        ["kind"] = "diagnosis", ["jobId"] = "pj-9", ["itemId"] = 2, ["state"] = "running", ["title"] = "这道题的诊断",
                    };
                return preview;
            }

            private Dictionary<string, object?> TaskViewJson(FakeR2Task t)
            {
                var dto = new Dictionary<string, object?>
                {
                    ["id"] = t.Id, ["operation"] = "variant", ["title"] = t.Title, ["state"] = t.State, ["source"] = "variant",
                    ["sourceKey"] = t.SourceKey, ["inputVersion"] = "v0", ["version"] = t.Version, ["submissionId"] = "sub-" + t.Id,
                    ["jobId"] = "r2j-" + t.Id, ["authorizationId"] = "ra-1", ["provider"] = "deepseek", ["requestLimit"] = 2,
                    ["attempts"] = new object[] { new Dictionary<string, object?> { ["attempt"] = 1, ["state"] = t.State } },
                    ["modelCalls"] = t.State == "completed" ? 1 : 0, ["error"] = t.Error.Length > 0 ? t.Error : null,
                    ["queuePosition"] = 0, ["waiting"] = t.Waiting, ["current"] = true, ["stale"] = false,
                    ["supersededBy"] = "", ["adoptable"] = t.State == "completed", ["adopted"] = false, ["adoptedVersion"] = 0,
                    ["createdAt"] = "2026-12-27T02:00:00+08:00", ["updatedAt"] = "2026-12-27T02:00:01+08:00",
                    ["finishedAt"] = t.State is "completed" or "failed" or "cancelled" ? "2026-12-27T02:00:02+08:00" : "",
                    ["startedAt"] = "2026-12-27T02:00:00+08:00", ["variantSessionId"] = "vs-1", ["waiterId"] = t.WaiterId,
                    ["resultCurrent"] = true, ["notified"] = false, ["notifyCount"] = 0,
                    ["dependency"] = null,
                };
                if (t.State == "completed" && t.ResultJson.Length > 0)
                    dto["result"] = JsonSerializer.Deserialize<JsonElement>(t.ResultJson);
                return dto;
            }

            private Dictionary<string, object?> WaiterViewJson(FakeR2Waiter w) => new()
            {
                ["id"] = w.Id, ["operation"] = "variant", ["state"] = w.State, ["mode"] = w.Mode, ["target"] = w.Kind,
                ["title"] = "变式训练", ["source"] = "variant", ["sourceKey"] = w.SourceKey, ["count"] = 3, ["newVersion"] = false,
                ["reason"] = w.Reason, ["authorizationId"] = null, ["taskId"] = w.TaskId.Length > 0 ? w.TaskId : null,
                ["version"] = w.Version, ["versionId"] = w.VersionId.Length > 0 ? w.VersionId : null, ["resultReady"] = w.State == "released",
                ["resultCurrent"] = true, ["adopted"] = false,
                ["createdAt"] = "2026-12-27T02:00:00+08:00", ["updatedAt"] = "2026-12-27T02:00:00+08:00",
                ["releasedAt"] = w.State == "released" ? "2026-12-27T02:00:05+08:00" : null,
                ["cancelledAt"] = w.State == "cancelled" ? "2026-12-27T02:00:05+08:00" : null,
            };

            private static string GetPath(string path) => path.Split('?')[0];

            private static Dictionary<string, object?>? DependencyOf(string body)
            {
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("dependency", out var dep) && dep.ValueKind == JsonValueKind.Object)
                    {
                        var map = new Dictionary<string, object?>();
                        foreach (var p in dep.EnumerateObject()) map[p.Name] = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.GetRawText();
                        return map;
                    }
                }
                catch { }
                return null;
            }

            /// <summary>Returns true when the request belongs to round2 / variant template endpoints.</summary>
            private bool TryRouteRound2(string method, string path, string body, out int status, out string json)
            {
                status = 200;
                json = "{}";
                if (!path.StartsWith("/round2/", StringComparison.Ordinal) && path != "/coach/variants/generate")
                    return false;
                R2Log.Add($"{method} {path}");
                if (TryRouteRound2Home(method, path, body, ref status, ref json)) return true;
                if (TryRouteRound2Notebook(method, path, body, ref status, ref json)) return true;
                if (TryRouteRound2Teaching(method, path, body, ref status, ref json)) return true;
                if (TryRouteRound2Library(method, path, body, ref status, ref json)) return true;
                if (TryRouteRound2Outcomes(method, path, body, ref status, ref json)) return true;

                // ---------------- template (legacy local) generation ----------------
                if (method == "POST" && path == "/coach/variants/generate")
                {
                    json = JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["sessionId"] = "vs-template-1", ["topic"] = "一次函数", ["knowledge"] = "一次函数定义",
                        ["errorType"] = "概念混淆", ["mistakeId"] = "m-1", ["minutes"] = 6, ["note"] = "", ["source"] = "template",
                        ["items"] = new object[]
                        {
                            new Dictionary<string, object?>
                            {
                                ["id"] = "tpl-1", ["type"] = "choice", ["stem"] = "模板题：下列函数中是一次函数的是（　）",
                                ["options"] = new[] { "y = x²", "y = 2x + 1", "y = 1/x", "y = √x" },
                                ["focus"] = "一次函数的定义", ["knowledge"] = "一次函数定义", ["reference"] = "", ["source"] = "template", ["templateId"] = "tpl-1",
                            },
                        },
                    });
                    return true;
                }

                // ---------------- variant authorization flow ----------------
                if (method == "POST" && path == "/round2/tasks/variant/preview")
                {
                    VariantPreviewBodies.Add(body);
                    if (VariantMode == "error")
                    {
                        status = 503;
                        json = "{\"detail\":\"模型服务暂时不可用，请稍后重试。\"}";
                        return true;
                    }
                    json = JsonSerializer.Serialize(R2Preview(body));
                    return true;
                }
                if (method == "POST" && path == "/round2/tasks/dependencies/choices")
                {
                    json = VariantChoicesJson;
                    return true;
                }
                if (method == "POST" && path == "/round2/tasks/variant/authorize")
                {
                    VariantAuthorizeBodies.Add(body);
                    var confirm = false;
                    var fingerprint = "";
                    try
                    {
                        using var doc = JsonDocument.Parse(body);
                        confirm = doc.RootElement.TryGetProperty("confirm", out var c) && c.ValueKind == JsonValueKind.True;
                        fingerprint = doc.RootElement.TryGetProperty("fingerprint", out var f) ? f.GetString() ?? "" : "";
                    }
                    catch { }
                    if (!confirm)
                    {
                        status = 409;
                        json = "{\"detail\":\"尚未确认本次生成授权；未创建授权，也不会发送任何资料。\",\"code\":\"confirmation_required\"}";
                        return true;
                    }
                    if (fingerprint != R2Fingerprint(body))
                    {
                        status = 409;
                        json = "{\"detail\":\"授权内容与当前资料、接收方或数量不一致，请重新查看发送说明。\",\"code\":\"fingerprint_mismatch\"}";
                        return true;
                    }
                    json = JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["authorized"] = true, ["requiresAuthorization"] = true, ["authorizationId"] = "ra-" + (VariantAuthorizeBodies.Count),
                        ["operation"] = "variant", ["recipient"] = R2Recipient(), ["fields"] = R2Preview(body)["fields"],
                        ["requestLimit"] = 2, ["requestsUsed"] = 0,
                        ["costNotice"] = "将调用模型生成变式题，最多发送 2 次，可能产生模型调用费用。",
                        ["dataNotice"] = "只发送上方列出的题目信息，不发送学习档案、图片或账户信息。",
                        ["retryNotice"] = "若生成失败，最多自动重试 1 次。",
                        ["expiresAt"] = "2026-12-27T02:10:00+08:00", ["message"] = "",
                        ["preview"] = R2Preview(body),
                    });
                    return true;
                }
                if (method == "POST" && path == "/round2/tasks/variant")
                {
                    VariantSubmitBodies.Add(body);
                    var dep = DependencyOf(body);
                    var mode = dep?.GetValueOrDefault("mode") as string ?? "";
                    var kind = dep?.GetValueOrDefault("kind") as string ?? "";
                    var title = "变式训练";
                    if (mode == "wait")
                    {
                        var waiter = new FakeR2Waiter
                        {
                            Id = $"rw-{++r2Seq}", State = "waiting", Mode = "wait", Kind = kind,
                            TaskId = mode == "wait" && kind == "task" ? (dep?.GetValueOrDefault("taskId") as string ?? "") : "",
                            VersionId = dep?.GetValueOrDefault("versionId") as string ?? "",
                            Version = 1,
                        };
                        R2Waiters.Add(waiter);
                        json = JsonSerializer.Serialize(new Dictionary<string, object?>
                        {
                            ["task"] = null, ["job"] = null, ["reused"] = false, ["waiting"] = true,
                            ["waiter"] = WaiterViewJson(waiter),
                            ["dependency"] = new Dictionary<string, object?> { ["mode"] = "wait", ["kind"] = kind },
                        });
                        return true;
                    }
                    var task = new FakeR2Task
                    {
                        Id = $"r2t-{++r2Seq}", Title = title, State = mode == "use" || AutoCompleteVariant ? "completed" : "running",
                        SourceKey = "src-variant-1", Version = mode == "use" ? 1 : 2,
                    };
                    if (task.State == "completed") task.ResultJson = VariantResultJson(VariantResultTitle);
                    R2Tasks.Add(task);
                    json = JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["task"] = TaskViewJson(task), ["job"] = new Dictionary<string, object?> { ["id"] = "r2j-" + task.Id, ["state"] = task.State },
                        ["reused"] = false, ["waiting"] = false,
                    });
                    return true;
                }
                if (method == "GET" && GetPath(path) == "/round2/tasks/dependencies")
                {
                    var items = R2Waiters.Select(WaiterViewJson).ToList();
                    json = JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["items"] = items, ["counts"] = new Dictionary<string, object?> { ["waiting"] = R2Waiters.Count(w => w.State == "waiting") },
                    });
                    return true;
                }
                if (method == "GET" && path.StartsWith("/round2/tasks/", StringComparison.Ordinal))
                {
                    var id = GetPath(path)["/round2/tasks/".Length..];
                    var task = R2Tasks.FirstOrDefault(t => t.Id == id);
                    if (task == null)
                    {
                        status = 404;
                        json = "{\"detail\":\"未找到这个任务。\"}";
                        return true;
                    }
                    json = JsonSerializer.Serialize(TaskViewJson(task));
                    return true;
                }
                if (method == "POST" && path.StartsWith("/round2/tasks/waiters/", StringComparison.Ordinal) && path.EndsWith("/cancel", StringComparison.Ordinal))
                {
                    var id = GetPath(path)["/round2/tasks/waiters/".Length..^"/cancel".Length];
                    WaiterCancelCalls.Add(id);
                    var waiter = R2Waiters.FirstOrDefault(w => w.Id == id);
                    if (waiter == null)
                    {
                        status = 404;
                        json = "{\"detail\":\"未找到这个等待记录。\"}";
                        return true;
                    }
                    if (waiter.State == "released")
                    {
                        status = 409;
                        json = "{\"detail\":\"等待已完成，对应任务已提交；如需停止请取消该任务。\"}";
                        return true;
                    }
                    waiter.State = "cancelled";
                    json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["waiter"] = WaiterViewJson(waiter), ["cancelled"] = true });
                    return true;
                }
                if (method == "POST" && path.StartsWith("/round2/tasks/", StringComparison.Ordinal) && path.EndsWith("/cancel", StringComparison.Ordinal))
                {
                    var id = GetPath(path)["/round2/tasks/".Length..^"/cancel".Length];
                    TaskCancelCalls.Add(id);
                    var task = R2Tasks.FirstOrDefault(t => t.Id == id);
                    if (task == null)
                    {
                        status = 404;
                        json = "{\"detail\":\"未找到这个任务。\"}";
                        return true;
                    }
                    if (task.State is "completed" or "failed")
                    {
                        status = 409;
                        json = "{\"detail\":\"任务已完成，无法取消。\"}";
                        return true;
                    }
                    task.State = "cancelled";
                    json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["task"] = TaskViewJson(task), ["cancelled"] = true });
                    return true;
                }

                // ---------------- recycle bin ----------------
                if (method == "GET" && path == "/round2/trash")
                {
                    // 到期条目在读取时自动彻底删除。
                    var expired = TrashItems.Where(t => t.Expired).ToList();
                    foreach (var e in expired) TrashItems.Remove(e);
                    var items = TrashItems.Select(TrashItemView).ToList();
                    json = JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["items"] = items, ["total"] = items.Count, ["expiredNow"] = expired.Select(e => new Dictionary<string, object?> { ["trashId"] = e.Id, ["purged"] = true }).ToList(),
                        ["settings"] = new Dictionary<string, object?> { ["retentionDays"] = TrashRetentionDays, ["expiringSoonDays"] = 3 },
                        ["retentionDays"] = TrashRetentionDays,
                        ["note"] = "回收站默认保留 30 天；到期自动彻底删除。已导出的副本不受影响。",
                    });
                    return true;
                }
                if (method == "POST" && path == "/round2/trash/cleanup")
                {
                    var targets = TrashItems.Where(t => t.Expired || t.ExpireOnCleanup).ToList();
                    foreach (var t in targets) TrashItems.Remove(t);
                    json = JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["cleaned"] = targets.Select(t => new Dictionary<string, object?> { ["trashId"] = t.Id, ["purged"] = true, ["reason"] = "expired" }).ToList(),
                    });
                    return true;
                }
                if (method == "POST" && path == "/round2/trash/settings")
                {
                    var days = 0;
                    try
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("retentionDays", out var d)) days = d.GetInt32();
                    }
                    catch { }
                    if (days < 1 || days > 365)
                    {
                        status = 422;
                        json = "{\"detail\":\"保留天数需在 1 到 365 之间。\"}";
                        return true;
                    }
                    TrashRetentionDays = days;
                    json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["retentionDays"] = days, ["expiringSoonDays"] = 3 });
                    return true;
                }
                if (method == "POST" && path.StartsWith("/round2/trash/", StringComparison.Ordinal) && path.EndsWith("/restore", StringComparison.Ordinal))
                {
                    var id = GetPath(path)["/round2/trash/".Length..^"/restore".Length];
                    TrashRestores.Add(id);
                    var item = TrashItems.FirstOrDefault(t => t.Id == id);
                    if (item == null)
                    {
                        status = 404;
                        json = "{\"detail\":\"未找到这个回收站条目，可能已恢复或已彻底删除。\"}";
                        return true;
                    }
                    return RestoreTrashItem(item, ref status, ref json);
                }
                if (method == "GET" && path.StartsWith("/round2/trash/", StringComparison.Ordinal))
                {
                    var id = GetPath(path)["/round2/trash/".Length..];
                    var item = TrashItems.FirstOrDefault(t => t.Id == id);
                    if (item == null || item.Expired || item.ExpireOnCleanup)
                    {
                        status = 404;
                        json = OutcomeErr("未找到这个回收站条目，可能已恢复或已彻底删除。", "not_found");
                        return true;
                    }
                    var result = new Dictionary<string, object?> { ["item"] = TrashItemView(item) };
                    if (item.ClientPayload is { } client) result["clientPayload"] = client;
                    json = JsonSerializer.Serialize(result);
                    return true;
                }
                if (method == "POST" && path.StartsWith("/round2/trash/", StringComparison.Ordinal) && path.EndsWith("/purge", StringComparison.Ordinal))
                {
                    var id = GetPath(path)["/round2/trash/".Length..^"/purge".Length];
                    TrashPurges.Add(id);
                    var item = TrashItems.FirstOrDefault(t => t.Id == id);
                    if (item == null)
                    {
                        status = 404;
                        json = "{\"detail\":\"未找到这个回收站条目，可能已恢复或已彻底删除。\"}";
                        return true;
                    }
                    TrashItems.Remove(item);
                    json = JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["trashId"] = id, ["purged"] = true, ["removedCopies"] = 0, ["removedLegacyCopies"] = 0, ["reason"] = "purged",
                    });
                    return true;
                }
                return false;
            }
        }
    }
}
