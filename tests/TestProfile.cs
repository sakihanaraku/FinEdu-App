using System.IO;
using System.Text.Json;

namespace FinEduTests;

// Install before constructing any windows. Never enumerate or copy the user's profile.
internal sealed class TestProfile : IDisposable
{
    private readonly string? previous = Environment.GetEnvironmentVariable("LOCALAPPDATA");
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("FinEdu-checks-");
    public string DataRoot => Path.Combine(root.FullName, "FinEduApp");

    public TestProfile()
    {
        Directory.CreateDirectory(DataRoot);
        var today = DateOnly.FromDateTime(DateTime.Now);
        Write("student-reminders.json", new { Enabled = true, DailyRead = today.AddDays(-1), WeeklyRead = today.AddDays(-(int)today.DayOfWeek) });
        Write("suggestion-settings.json", new { Enabled = true });
        // Existing UI checks opt out of the floating card so it never covers their screenshots or hit targets.
        // Production defaults to Enabled=true; PomodoroChecks explicitly enables it.
        Write("pomodoro-settings.json", new { Enabled = false, FocusMinutes = 25, ShortBreakMinutes = 5, LongBreakMinutes = 15 });
        Write("login-history.json", Array.Empty<string>());
        Write("login-settings.json", new { Remember = false, AutoLogin = false, Username = "", Password = "" });
        Environment.SetEnvironmentVariable("LOCALAPPDATA", root.FullName);
        Console.WriteLine($"SANDBOX {DataRoot}");
    }

    private void Write(string name, object value) =>
        File.WriteAllText(Path.Combine(DataRoot, name), JsonSerializer.Serialize(value));

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("LOCALAPPDATA", previous);
        try { root.Delete(recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"Temporary profile still in use: {root.FullName}");
        }
    }
}
