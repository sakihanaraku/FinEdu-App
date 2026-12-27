using System.Net.Http;

namespace FinEduApp;

// 学习教练 · 每日学习计划（GET/POST /coach/*）。JSON 字段为 camelCase，由 ReadFromJsonAsync 绑定到 PascalCase。
internal record CoachTask(string Id, string Kind, string Title, int Minutes, string Detail, string Knowledge,
    string[]? MistakeIds = null, string ErrorType = "", string Status = "pending", string[]? RecallKnowledge = null,
    string[]? ForgetKnowledge = null, int Count = 0)
{
    public bool Done => Status == "done";
}

internal record CoachQueuePreview(string Id, string Kind, string Title, string Reason, double Risk, string Due);
internal record CoachHome(string Date, string Greeting, string Headline, int EstimatedMinutes, int RemainingMinutes,
    string Insight, CoachTask[] Tasks, int Done, int Total, bool AllDone, bool HasData, int Streak, int DueCount,
    int WeakCount, int MistakeCount, string NextRetest, bool RetestDue, CoachQueuePreview[]? QueuePreview,
    string UpdatedAt, bool RetestPending = false, string PendingRetestDate = "");
internal record CoachMasteryChange(string Knowledge, double? Before, double After, double Delta, string Level);
internal record CoachReviewResult(string ItemId, string Rating, string RatingLabel, string Knowledge,
    CoachMasteryChange? Mastery, string NextReview, int Interval, int DueCount, bool PlanChanged,
    CoachHome? Home, bool AlreadyReviewed = false);
internal record CoachQueueItem(string Id, string Kind, string? MistakeId, string Title, string Knowledge,
    string Topic, string Question, string MyAnswer, string CorrectAnswer, string ErrorType, string Analysis,
    string Source, int Stage, int Interval, string Due, int Overdue, bool DueToday, bool Upcoming,
    double? Mastery, double Risk, string Reason, int Minutes, double Priority);
internal record CoachQueueCounts(int Total, int Due, int Mistakes, int Knowledge, int HighRisk);
internal record CoachQueue(CoachQueueItem[] Items, CoachQueueCounts Counts, string Date);
internal record CoachVariantItem(string Id, string Type, string Stem, string[]? Options, string Focus,
    string Knowledge, string Reference = "", string Source = "", string TemplateId = "");
internal record CoachVariantSession(string SessionId, string Topic, string Knowledge, string ErrorType,
    string MistakeId, CoachVariantItem[] Items, int Minutes, string Note, string Source = "");
internal record CoachVariantResultItem(string Id, string Type, string Knowledge, string Stem, string[]? Options,
    string YourAnswer, string Answer, string Reference, string Explanation, string Focus, bool Correct,
    string Verdict, double Score, string Method = "");
internal record CoachVariantResult(string SessionId, string Knowledge, string Topic, int Score, int Correct,
    int Total, CoachVariantResultItem[] Results, CoachMasteryChange? Mastery, string Summary, CoachHome? Home);
internal record CoachGradeTool(string Tool, bool Ok, string? Result = null, bool? Verified = null, string? Error = null);
internal record CoachGradeResult(string Verdict, double Score, bool Correct, string Reason, string Source,
    int Rounds = 0, CoachGradeTool[]? Tools = null);
internal record CoachGraphNode(string Id, string Name, string Subject, double? Mastery, string Status,
    string StatusLabel, double Risk, string RiskLevel, string[] Prerequisites, string[] Dependents,
    string Summary, string[] KeyPoints, int MistakeCount, bool HasData, string LastStudied,
    string Stage = "", string Strand = "", string[]? Aliases = null, string[]? Related = null);
internal record CoachGraphEdge(string From, string To);
internal record CoachTraceItem(string Id, string Name, double? Mastery, string Status, string StatusLabel,
    double Risk, string Relation, bool Ready, string MasteryLabel);
internal record CoachGraphSubject(string Name, string Title, string Description, string[] Packs, int Concepts,
    int Edges, string[] Stages, string[] Strands, string Revision, string[]? Sources = null,
    int Learned = 0, int Mistakes = 0);
internal record CoachGraph(CoachGraphNode[] Nodes, CoachGraphEdge[] Edges, string Focus,
    CoachTraceItem[] Trace, string Advice, string Subject = "", CoachGraphSubject[]? Subjects = null);
internal record CoachHistoryPoint(string Date, string At, double Value, string Source, double Delta,
    string Model = "", double? Difficulty = null, double? Quality = null, int Items = 0,
    double Low = 0, double High = 0);
internal record CoachEvidenceBands(int Easy, int Medium, int Hard, int Unknown);
internal record CoachEvidence(int Total, int Graded, int Self, CoachEvidenceBands? Bands, int Legacy = 0);
internal record CoachHistorySeries(string Knowledge, double Current, string Status, string StatusLabel,
    double Change7d, string Trend, CoachHistoryPoint[] Points, string Subject,
    double[]? Interval = null, string Confidence = "", double Sigma = 0, double Info = 0,
    CoachEvidence? Evidence = null);
internal record CoachHistory(CoachHistorySeries[] Series, string UpdatedAt, string Date);
internal record CoachRiskItem(string Id, string Kind, string Title, string Knowledge, double? Mastery,
    string Status, string StatusLabel, int MistakeCount, int DueMistakes, string NextReview,
    string LastStudied, string Subject, double Risk, string Level, double Retention, int DaysSince,
    double Stability, string Reason, string Due = "", int Interval = 0, string Confidence = "",
    double[]? ConfidenceInterval = null);
internal record CoachRiskSummary(int High, int Medium, int Low);
internal record CoachForgetting(CoachRiskItem[] Items, CoachRiskSummary Summary, string UpdatedAt);
internal record CoachRetestSummary(string Id, string Date, string[] Scope, int Score, int Correct, int Total,
    string Summary, string NextRetest, CoachMasteryChange[]? Mastery);
internal record CoachRetestPending(string Id, string Date, string[] Scope, int Total, string CreatedAt);
internal record CoachRetestList(CoachRetestSummary[] Retests, string NextRetest, bool Due, bool HasData,
    int IntervalDays, bool Pending = false, CoachRetestPending? PendingRetest = null);
internal record CoachRetestSession(string RetestId, string Title, string Date, string[] Scope,
    CoachVariantItem[] Items, int Total, string Note);
internal record CoachRetestResult(string RetestId, int Score, int Correct, int Total,
    CoachVariantResultItem[] Results, CoachMasteryChange[] Mastery, string Summary, string NextRetest,
    CoachHome? Home);
internal record CoachDailySession(string SessionId, string Title, string Date, string[] Scope,
    CoachVariantItem[] Items, int Total, int Minutes, string Note, bool Resumed = false);
internal record CoachDailyScheduleItem(string Knowledge, string Due, int Interval, double Stability);
internal record CoachDailyResult(string SessionId, string Date, string[] Scope, int Score, int Correct, int Total,
    CoachVariantResultItem[] Results, CoachMasteryChange[] Mastery, CoachDailyScheduleItem[] Schedule,
    string Summary, CoachHome? Home);

internal sealed partial class Backend
{
    public Task<CoachHome> CoachHome(CancellationToken ct) =>
        Send<CoachHome>(HttpMethod.Get, "coach/home", null, ct);

    public Task<CoachHome> CoachRefreshToday(int? minutes, CancellationToken ct)
    {
        var payload = new Dictionary<string, object>();
        if (minutes is int value) payload["minutes"] = value;
        return Send<CoachHome>(HttpMethod.Post, "coach/today/refresh", JsonBody(payload), ct);
    }

    public Task<CoachHome> CoachCompleteTask(string taskId, CancellationToken ct) =>
        Send<CoachHome>(HttpMethod.Post, "coach/today/complete",
            JsonBody(new Dictionary<string, object> { ["taskId"] = taskId }), ct);

    public Task<CoachQueue> CoachQueue(CancellationToken ct) =>
        Send<CoachQueue>(HttpMethod.Get, "coach/review-queue", null, ct);

    public Task<CoachReviewResult> CoachReviewDone(string itemId, string rating, CancellationToken ct) =>
        Send<CoachReviewResult>(HttpMethod.Post, "coach/review/complete",
            JsonBody(new Dictionary<string, object> { ["itemId"] = itemId, ["rating"] = rating }), ct);

    public Task<CoachVariantSession> CoachVariants(string? mistakeId, string? knowledge, string? topic,
        string? errorType, int count, CancellationToken ct) =>
        Send<CoachVariantSession>(HttpMethod.Post, "coach/variants/generate",
            JsonBody(new Dictionary<string, object>
            {
                ["mistakeId"] = mistakeId ?? "",
                ["knowledge"] = knowledge ?? "",
                ["topic"] = topic ?? "",
                ["errorType"] = errorType ?? "",
                ["count"] = count,
            }), ct);

    public async Task<CoachVariantSession?> CoachVariantsAi(string? mistakeId, string? knowledge, string? topic,
        string? errorType, int count, string modelId, string effort, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return null;
        var payload = new Dictionary<string, object>
        {
            ["mistakeId"] = mistakeId ?? "",
            ["knowledge"] = knowledge ?? "",
            ["topic"] = topic ?? "",
            ["errorType"] = errorType ?? "",
            ["count"] = count,
            ["model"] = modelId,
            ["effort"] = string.IsNullOrWhiteSpace(effort) ? "none" : effort,
        };
        try
        {
            var job = await PracticeSubmit("coach/variants/ai-generate", payload, ct);
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(450, ct);
                var snapshot = await Poll(job.Id, ct);
                if (snapshot.State == "completed") return snapshot.Practice?.Variant;
                if (snapshot.State is "failed" or "cancelled") return null;
            }
        }
        catch (ServiceError) { return null; }
        catch (HttpRequestException) { return null; }
        return null;
    }

    public Task<CoachVariantResult> CoachVariantSubmit(string sessionId,
        IEnumerable<Dictionary<string, string>> answers, CancellationToken ct) =>
        Send<CoachVariantResult>(HttpMethod.Post, "coach/variants/submit",
            JsonBody(new Dictionary<string, object>
            {
                ["sessionId"] = sessionId,
                ["answers"] = answers.ToArray(),
            }), ct);

    public async Task<CoachGradeResult?> CoachGradeReview(string question, string expected, string[]? accept,
        string answer, string type, string knowledge, string modelId, string effort, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return null;
        var payload = new Dictionary<string, object>
        {
            ["question"] = question ?? "",
            ["expected"] = expected ?? "",
            ["accept"] = accept ?? Array.Empty<string>(),
            ["answer"] = answer ?? "",
            ["type"] = string.IsNullOrWhiteSpace(type) ? "fill" : type,
            ["knowledge"] = knowledge ?? "",
            ["model"] = modelId,
            ["effort"] = string.IsNullOrWhiteSpace(effort) ? "none" : effort,
        };
        var job = await PracticeSubmit("coach/grade/review", payload, ct);
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(450, ct);
            var snapshot = await Poll(job.Id, ct);
            if (snapshot.State == "completed") return snapshot.Practice?.Grade;
            if (snapshot.State is "failed" or "cancelled") return null;
        }
        return null;
    }

    public Task<CoachGraph> CoachGraph(string? focus, string? subject, CancellationToken ct)
    {
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(focus)) query.Add("focus=" + Uri.EscapeDataString(focus));
        if (!string.IsNullOrWhiteSpace(subject)) query.Add("subject=" + Uri.EscapeDataString(subject));
        var path = query.Count == 0 ? "coach/knowledge" : "coach/knowledge?" + string.Join("&", query);
        return Send<CoachGraph>(HttpMethod.Get, path, null, ct);
    }

    public Task<CoachHistory> CoachHistory(CancellationToken ct) =>
        Send<CoachHistory>(HttpMethod.Get, "coach/mastery/history", null, ct);

    public Task<CoachForgetting> CoachForgetting(CancellationToken ct) =>
        Send<CoachForgetting>(HttpMethod.Get, "coach/forgetting", null, ct);

    public Task<CoachRetestList> CoachRetests(CancellationToken ct) =>
        Send<CoachRetestList>(HttpMethod.Get, "coach/retests", null, ct);

    public Task<CoachRetestSession> CoachRetestGenerate(IEnumerable<string>? knowledge, int count,
        CancellationToken ct) =>
        Send<CoachRetestSession>(HttpMethod.Post, "coach/retest/generate",
            JsonBody(new Dictionary<string, object>
            {
                ["knowledge"] = knowledge?.ToArray() ?? Array.Empty<string>(),
                ["count"] = count,
            }), ct);

    public Task<CoachRetestResult> CoachRetestSubmit(string retestId,
        IEnumerable<Dictionary<string, string>> answers, CancellationToken ct) =>
        Send<CoachRetestResult>(HttpMethod.Post, "coach/retest/submit",
            JsonBody(new Dictionary<string, object>
            {
                ["retestId"] = retestId,
                ["answers"] = answers.ToArray(),
            }), ct);

    public Task<CoachDailySession> CoachDailyGenerate(int? count, CancellationToken ct)
    {
        var payload = new Dictionary<string, object>();
        if (count is int value) payload["count"] = value;
        return Send<CoachDailySession>(HttpMethod.Post, "coach/daily/generate", JsonBody(payload), ct);
    }

    public Task<CoachDailyResult> CoachDailySubmit(string sessionId,
        IEnumerable<Dictionary<string, string>> answers, CancellationToken ct) =>
        Send<CoachDailyResult>(HttpMethod.Post, "coach/daily/submit",
            JsonBody(new Dictionary<string, object>
            {
                ["sessionId"] = sessionId,
                ["answers"] = answers.ToArray(),
            }), ct);
}
