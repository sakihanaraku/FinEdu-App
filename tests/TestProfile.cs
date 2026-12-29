using System.IO;
using System.Text.Json;

namespace FinEduTests;

// Install before constructing any windows. Never enumerate or copy the user's profile.
internal sealed class TestProfile : IDisposable
{
    private readonly string? previous = Environment.GetEnvironmentVariable("LOCALAPPDATA");
    private readonly DirectoryInfo root;
    private readonly bool owned = true;
    public string DataRoot => Path.Combine(root.FullName, "FinEduApp");

    public TestProfile()
    {
        // Stage-10 whole-process restart check: a caller that owns a throwaway profile can ask
        // consecutive processes to reuse the SAME throwaway directory. It is only honoured when
        // it is a fresh directory under the OS temp folder (never a real profile), and the
        // caller deletes it afterwards. Default behaviour stays a private temp profile.
        var shared = Environment.GetEnvironmentVariable("FINEDU_TEST_PROFILE_DIR");
        if (!string.IsNullOrWhiteSpace(shared))
        {
            var full = Path.GetFullPath(shared);
            var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(temp, StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(full).StartsWith("finedu-stage10-restart-", StringComparison.Ordinal))
                throw new InvalidOperationException("FINEDU_TEST_PROFILE_DIR must be a finedu-stage10-restart-* directory under the OS temp folder: " + full);
            root = new DirectoryInfo(full);
            owned = false;
            Directory.CreateDirectory(root.FullName);
            Directory.CreateDirectory(DataRoot);
        }
        else
        {
            root = Directory.CreateTempSubdirectory("FinEdu-checks-");
            Directory.CreateDirectory(DataRoot);
        }
        var today = DateOnly.FromDateTime(DateTime.Now);
        Seed("student-reminders.json", new { Enabled = true, DailyRead = today.AddDays(-1), WeeklyRead = today.AddDays(-(int)today.DayOfWeek) });
        Seed("suggestion-settings.json", new { Enabled = true });
        // Existing UI checks opt out of the floating card so it never covers their screenshots or hit targets.
        // Production defaults to Enabled=true; PomodoroChecks explicitly enables it.
        Seed("pomodoro-settings.json", new { Enabled = false, FocusMinutes = 25, ShortBreakMinutes = 5, LongBreakMinutes = 15 });
        Seed("login-history.json", Array.Empty<string>());
        Seed("login-settings.json", new { Remember = false, AutoLogin = false, Username = "", Password = "" });
        Environment.SetEnvironmentVariable("LOCALAPPDATA", root.FullName);
        Console.WriteLine($"SANDBOX {DataRoot} shared={!owned}");
    }

    private void Seed(string name, object value)
    {
        // A later process in a shared throwaway profile must keep what the earlier one wrote.
        var path = Path.Combine(DataRoot, name);
        if (!File.Exists(path)) File.WriteAllText(path, JsonSerializer.Serialize(value));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("LOCALAPPDATA", previous);
        if (!owned) return;
        try { root.Delete(recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"Temporary profile still in use: {root.FullName}");
        }
    }
}
