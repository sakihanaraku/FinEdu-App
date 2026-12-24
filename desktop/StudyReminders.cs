using System.Globalization;
using System.IO;
using System.Text.Json;

namespace FinEduApp;

// Only preferences and acknowledged calendar dates are persisted, never lesson content.
internal sealed record StudyReminders(bool Enabled, DateOnly DailyRead, DateOnly WeeklyRead)
{
    private static string FileName(string? accountRoot) => Path.Combine(accountRoot ?? Path.Combine(
        Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FinEduApp"), "student-reminders.json");

    /// <summary>The settings file of an account, so a failure can name the file it could not use.</summary>
    internal static string SettingsPath(string? accountRoot = null) => FileName(accountRoot);

    internal static StudyReminders Load(DateTime now, string? accountRoot = null)
    {
        var path = FileName(accountRoot);
        if (File.Exists(path))
            return JsonSerializer.Deserialize<StudyReminders>(File.ReadAllText(path)) ?? throw new InvalidDataException();
        // A new installation starts today, without a fictitious backlog.
        var yesterday = DateOnly.FromDateTime(now).AddDays(-1);
        var initial = new StudyReminders(true, yesterday, yesterday);
        initial.Save(accountRoot);
        return initial;
    }

    internal void Save(string? accountRoot = null)
    {
        var path = FileName(accountRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(this));
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    internal (DateOnly Daily, DateOnly Weekly) Due(DateTime local)
    {
        var day = DateOnly.FromDateTime(local).AddDays(local.Hour < 20 ? -1 : 0);
        var sunday = day.AddDays(-(int)day.DayOfWeek);
        return (Enabled && day > DailyRead ? day : default, Enabled && sunday > WeeklyRead ? sunday : default);
    }

    internal static string Review(StudyArchiveSnapshot archive, DateOnly date)
    {
        var due = archive.Mistakes.Where(m => DateOnly.TryParseExact(m.NextReview, "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var next) && next <= date)
            .OrderBy(m => m.NextReview, StringComparer.Ordinal).ToArray();
        if (due.Length == 0) return "暂时没有到期错题。试着合上课本，用自己的话复述今天学到的一个概念。";
        return $"共 {due.Length} 道到期错题。先回忆解法，再核对答案。\n\n" +
            string.Join("\n\n", due.Select(m => $"#{m.Id} · {m.Topic} · {m.NextReview}\n{m.Question}"));
    }

    internal static string Week(DateOnly sunday)
    {
        var date = sunday.ToDateTime(TimeOnly.MinValue);
        return $"{ISOWeek.GetYear(date):0000}-W{ISOWeek.GetWeekOfYear(date):00}";
    }

    internal static string Weekly(StudyArchiveSnapshot archive, DateOnly sunday)
    {
        var week = Week(sunday);
        var report = archive.Reports.FirstOrDefault(r => r.Week == week);
        if (report != null) return report.Markdown;
        bool InWeek(string value) => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var d) && d >= sunday.AddDays(-6) && d <= sunday;
        var tasks = archive.Progress.Tasks?.Where(t => InWeek(t.Date)).ToArray() ?? [];
        var mistakes = archive.Mistakes.Where(m => InWeek(m.Date)).ToArray();
        var scores = tasks.Where(t => t.Score.HasValue).Select(t => t.Score!.Value).ToArray();
        var topics = mistakes.GroupBy(m => m.Topic).OrderByDescending(g => g.Count()).Take(5)
            .Select(g => $"{g.Key}（{g.Count()} 道）");
        return $"{week} · 本机周报摘要（尚未归档）\n\n" +
            $"任务完成：{tasks.Count(t => t.Status == "done")} / {tasks.Length}\n" +
            (scores.Length > 0 ? $"有评分任务均分：{scores.Average():0.#} 分\n" : "暂无任务评分\n") +
            $"本周错题：{mistakes.Length} 道\n" +
            (mistakes.Length > 0 ? "建议复习：" + string.Join("、", topics) : "") +
            "\n\n可与教练复盘后，确认保存正式周报。";
    }
}
