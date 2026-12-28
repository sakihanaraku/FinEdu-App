using FinEduApp;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;

namespace Round2Checks
{
    internal static partial class Program
    {
        /// <summary>
        /// Stage 10A: stage-8 correction survives a WHOLE-PROCESS restart.
        /// Process A runs the complete stage-8 real flow (real local backend subprocess + real WPF +
        /// loopback fake model) with a throwaway LOCALAPPDATA shared only through
        /// FINEDU_TEST_PROFILE_DIR, then writes a snapshot of the persisted student state.
        /// Process B is a new OS process with the same throwaway profile and no memory of A:
        /// it logs in again, compares every persisted projection, opens the real WPF evidence
        /// panel, repeats a confirmation and proves nothing was rewritten and no model was called.
        /// </summary>
        private static void RealServiceStage10RestartChecks(string modelBaseUrl)
        {
            Assert(modelBaseUrl.StartsWith("http://127.0.0.1:", StringComparison.Ordinal), "stage-10 restart real check only talks to a loopback model stub");
            var stubLog = Environment.GetEnvironmentVariable("ROUND2_MODEL_STUB_LOG") ?? "";
            Assert(stubLog.Length > 0, "loopback model log is provided");
            var statePath = Environment.GetEnvironmentVariable("ROUND2_STAGE10_STATE") ?? "";
            Assert(statePath.Length > 0 && File.Exists(statePath), "process A wrote the persisted student state snapshot: " + statePath);
            JsonElement expected;
            using (var stateDoc = JsonDocument.Parse(File.ReadAllText(statePath, Encoding.UTF8)))
                expected = stateDoc.RootElement.Clone();
            var service = new Backend();
            MainWindow? main = null;
            try
            {
                T Await<T>(Task<T> task, string what)
                {
                    WaitUntil(() => task.IsCompleted, 90000, what);
                    return task.GetAwaiter().GetResult();
                }
                void Await0(Task task, string what)
                {
                    WaitUntil(() => task.IsCompleted, 90000, what);
                    task.GetAwaiter().GetResult();
                }
                JsonElement J(HttpMethod method, string path, IDictionary<string, object?>? body = null) =>
                    Await(service.Round2Request(method, path, body, CancellationToken.None), "round2 " + method + " " + path);
                JsonElement[] Arr(JsonElement el, string name) =>
                    el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
                        ? v.EnumerateArray().Select(x => x.Clone()).ToArray() : Array.Empty<JsonElement>();
                string Str(JsonElement el, string name) =>
                    el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                int Num(JsonElement el, string name) =>
                    el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : -999;
                bool Flag(JsonElement el, string name) =>
                    el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
                int StubLines()
                {
                    try { return File.ReadAllLines(stubLog, Encoding.UTF8).Count(l => !string.IsNullOrWhiteSpace(l)); }
                    catch (IOException) { return 0; }
                }
                TextBlock CoachText(string id) => AllVisual<TextBlock>(main!.CoachHome).First(t => AutomationProperties.GetAutomationId(t) == id);
                string RichVisualText(DependencyObject root) => string.Join("\n", AllVisual<TextBlock>(root).Select(t =>
                    t.Inlines.Count > 0 ? string.Concat(t.Inlines.OfType<Run>().Select(r => r.Text)) : t.Text));

                var started = Await(service.StartAsync(CancellationToken.None), "real backend starts in the new process");
                Console.WriteLine($"[8R] [10R] process B: fresh backend started authenticated={started.Authenticated}; username-before-login={service.Username ?? "<null>"}");
                var login = Await(service.Login("student", RealSecure("student"), CancellationToken.None), "isolated local student login in the new process");
                Assert(login.Authenticated && service.Username == "student", "process B logs in again as the isolated student");
                Console.WriteLine("[8R] [10R] process B: re-login ok with the persisted isolated account store");

                // ---- every persisted student projection must be byte-for-byte the same (volatile clocks excluded)
                var actual = Stage10Snapshot(service);
                foreach (var key in expected.EnumerateObject().Select(p => p.Name).ToArray())
                {
                    Assert(actual.ContainsKey(key), "snapshot after restart still exposes " + key);
                    Assert(Canonical(actual[key]) == Canonical(expected.GetProperty(key)),
                        "persisted projection changed across the whole-process restart: " + key);
                }
                var summary = actual["round2/evidence/summary"];
                var events = Arr(actual["round2/evidence/events"], "items");
                var corrected = events.Where(e => Flag(e, "corrected")).ToArray();
                Assert(corrected.Length >= 3 && Num(summary, "corrected") == corrected.Length,
                    $"persisted corrected evidence stays corrected after restart: corrected={corrected.Length} summary={Num(summary, "corrected")}");
                Assert(corrected.All(e => Str(e, "outcome") == "correct" && Str(e, "originalOutcome") == "wrong"),
                    "each persisted correction keeps outcome=correct and its original wrong outcome for audit");
                var candidates = Arr(actual["round2/evidence/candidates"], "items");
                Assert(candidates.Any(c => Str(c, "status") == "confirmed") && candidates.All(c => Str(c, "status") != "pending"),
                    "confirmed correction candidates stay closed after restart and none silently reopens");
                Console.WriteLine($"[8R] [10R] snapshot after restart equals snapshot written before exit: events={events.Length} corrected={corrected.Length} candidates={candidates.Length}");

                // ---- real WPF in the new process reads the corrected evidence back
                var status = Await(service.Status(CancellationToken.None), "provider status after restart");
                Assert(status.Provider == "custom" && status.Usable && status.Custom is { Configured: true },
                    "the loopback provider configuration saved by process A is still active for the student after restart");
                main = new MainWindow(service, status);
                var loadedMethod = typeof(MainWindow).GetMethod("OnLoaded", AnyInstance | System.Reflection.BindingFlags.DeclaredOnly)!;
                main.Loaded -= (RoutedEventHandler)loadedMethod.CreateDelegate(typeof(RoutedEventHandler), main);
                main.WindowStartupLocation = WindowStartupLocation.Manual;
                main.Width = 1480; main.Height = 920; main.MinWidth = 950; main.MinHeight = 660;
                main.Left = SystemParameters.VirtualScreenLeft - main.Width - 80;
                main.Top = SystemParameters.VirtualScreenTop - 40;
                main.ShowActivated = main.ShowInTaskbar = false; main.Opacity = 0.02;
                main.Show(); Pump(260);
                SetField(main, "activeAccount", "student");
                main.AccountName.Text = "student"; main.KeyState.Text = "本地服务已就绪";
                InvokePrivate(main, "ApplyAccountModes"); Pump(200);
                if (GetField(main, "selectedModel") == null)
                {
                    InvokePrivate(main, "ShowStatusAsync");
                    WaitUntil(() => GetField(main, "selectedModel") != null, 20000, "real model list loads in the student composer after restart");
                    Pump(200);
                }
                var stubBeforeUi = StubLines();
                var evidenceUi = InvokePrivate(main, "OpenCoachHome");
                WaitUntil(() => main!.CoachHome.IsVisible && CoachText("EvidenceSummary").Text.Contains($"共 {Num(summary, "total")} 条证据"),
                    25000, "the reopened real WPF evidence panel lists the persisted evidence after restart");
                var uiSummary = CoachText("EvidenceSummary").Text;
                var uiPanel = RichVisualText(main!.CoachHome);
                Assert(uiSummary.Contains($"已更正 {corrected.Length} 条"),
                    "reopened WPF evidence summary still reports the corrected events: " + uiSummary);
                Assert(uiPanel.Contains("已更正（原判") && uiPanel.Contains("二次函数"),
                    "reopened WPF evidence row renders the corrected state of the misjudged 二次函数 answer");
                Assert(StubLines() == stubBeforeUi, "reopening the evidence panel after restart issued zero model requests");
                Console.WriteLine("[8R] [10R] reopened WPF evidence summary: " + uiSummary);

                // ---- repeating the same confirmation in the new process is still idempotent
                var target = corrected[0];
                var targetId = Str(target, "id");
                var targetOutcome = Str(target, "outcome");
                var preview = J(HttpMethod.Post, "round2/evidence/corrections/preview",
                    new Dictionary<string, object?> { ["eventId"] = targetId, ["correctOutcome"] = targetOutcome, ["reason"] = "misjudged" });
                var confirm = J(HttpMethod.Post, "round2/evidence/corrections/confirm",
                    new Dictionary<string, object?>
                    {
                        ["eventId"] = targetId, ["correctOutcome"] = targetOutcome, ["reason"] = "misjudged",
                        ["version"] = Str(preview, "version"), ["requestId"] = "req-s10-restart-0001",
                    });
                Assert(Flag(confirm, "alreadyConfirmed") && !Flag(confirm, "written") && !Flag(confirm, "processing"),
                    "a repeated confirmation in a new process is still alreadyConfirmed and writes nothing");
                Assert(StubLines() == stubBeforeUi, "preview + repeated confirmation in the new process issued zero model requests");
                var after = Stage10Snapshot(service);
                foreach (var key in expected.EnumerateObject().Select(p => p.Name).ToArray())
                    Assert(Canonical(after[key]) == Canonical(actual[key]),
                        "after restart a repeated confirmation must not change the persisted projection: " + key);
                Console.WriteLine($"[8R] [10R] REAL STAGE-10 RESTART CHECKS PASSED: corrected={corrected.Length} events={events.Length} stubRequests={StubLines()}");
            }
            finally
            {
                try { if (main != null) DisposeShell(main); } catch { }
                try { service.Dispose(); } catch { }
            }
        }

        private static JsonElement Stage10RequestOnce(Backend service, string path)
        {
            var task = service.Round2Request(HttpMethod.Get, path, null, CancellationToken.None);
            WaitUntil(() => task.IsCompleted, 90000, "round2 " + path);
            var el = task.GetAwaiter().GetResult();
            return el.Clone();
        }

        private static Dictionary<string, JsonElement> Stage10Snapshot(Backend service)
        {
            var snap = new Dictionary<string, JsonElement>();
            foreach (var path in new[]
                     {
                         "round2/evidence/events", "round2/evidence/candidates", "round2/evidence/summary",
                         "coach/mastery/history", "coach/review-queue", "workspace/memories", "study/archive",
                     })
                snap[path] = Stage10RequestOnce(service, path);
            return snap;
        }

        /// <summary>Called at the very end of the stage-8 real flow (process A) when the driver asks for a restart snapshot.</summary>
        private static void Stage10WriteRestartState(Backend service)
        {
            var path = Environment.GetEnvironmentVariable("ROUND2_STAGE10_STATE") ?? "";
            if (string.IsNullOrWhiteSpace(path)) return;
            var snap = Stage10Snapshot(service);
            File.WriteAllText(path, JsonSerializer.Serialize(snap, new JsonSerializerOptions { WriteIndented = false }), new UTF8Encoding(false));
            Console.WriteLine("[8R] [10R] wrote persisted student state snapshot for the next process: " + path);
        }

        // Deterministic JSON text for equality: object keys sorted; wall-clock fields excluded.
        private static string Canonical(JsonElement el)
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                WriteCanonical(w, el);
                w.Flush();
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        private static void WriteCanonical(Utf8JsonWriter w, JsonElement el)
        {
            switch (el.ValueKind)
            {
                case JsonValueKind.Object:
                    w.WriteStartObject();
                    foreach (var p in el.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                    {
                        if (p.Name is "updatedAt" or "generatedAt" or "now" or "at") continue;
                        w.WritePropertyName(p.Name);
                        WriteCanonical(w, p.Value);
                    }
                    w.WriteEndObject();
                    break;
                case JsonValueKind.Array:
                    w.WriteStartArray();
                    foreach (var item in el.EnumerateArray()) WriteCanonical(w, item);
                    w.WriteEndArray();
                    break;
                default:
                    el.WriteTo(w);
                    break;
            }
        }
    }
}
