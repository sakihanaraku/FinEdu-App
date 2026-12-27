using System.IO;
using System.Text.Json;

namespace FinEduApp;

/// <summary>
/// Local preference for the in-app Pomodoro floating widget, stored under Backend.DataRoot:
/// %LOCALAPPDATA%\FinEduApp\pomodoro-settings.json (default: floating widget enabled, 25/5/15 minutes).
/// </summary>
internal sealed record PomodoroSettings(
    bool Enabled = true,
    int FocusMinutes = 25,
    int ShortBreakMinutes = 5,
    int LongBreakMinutes = 15)
{
    internal const string FileName = "pomodoro-settings.json";
    internal const int MinFocusMinutes = 1;
    internal const int MaxFocusMinutes = 120;
    internal const int MinBreakMinutes = 1;
    internal const int MaxBreakMinutes = 60;

    internal static string FilePath => Path.Combine(Backend.DataRoot, FileName);

    internal static int ClampFocus(int minutes) => Math.Clamp(minutes, MinFocusMinutes, MaxFocusMinutes);
    internal static int ClampShortBreak(int minutes) => Math.Clamp(minutes, MinBreakMinutes, MaxBreakMinutes);
    internal static int ClampLongBreak(int minutes) => Math.Clamp(minutes, MinBreakMinutes, MaxBreakMinutes);

    internal PomodoroSettings Normalize() => this with
    {
        FocusMinutes = ClampFocus(FocusMinutes),
        ShortBreakMinutes = ClampShortBreak(ShortBreakMinutes),
        LongBreakMinutes = ClampLongBreak(LongBreakMinutes)
    };

    internal static PomodoroSettings Load()
    {
        try
        {
            var path = FilePath;
            if (!File.Exists(path)) return new PomodoroSettings();
            if (new FileInfo(path).Length > 16_384) return new PomodoroSettings();
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new PomodoroSettings();
            var defaults = new PomodoroSettings();
            var enabled = ReadBool(root, nameof(Enabled)) ?? defaults.Enabled;
            var focus = ReadInt(root, nameof(FocusMinutes)) ?? defaults.FocusMinutes;
            var shortBreak = ReadInt(root, nameof(ShortBreakMinutes)) ?? defaults.ShortBreakMinutes;
            var longBreak = ReadInt(root, nameof(LongBreakMinutes)) ?? defaults.LongBreakMinutes;
            return new PomodoroSettings(enabled, focus, shortBreak, longBreak).Normalize();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Missing or damaged preference files fall back to safe defaults.
            return new PomodoroSettings();
        }
    }

    internal void Save()
    {
        var path = FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(Normalize()));
            File.Move(temp, path, true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static bool? ReadBool(JsonElement root, string name)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            if (property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                return property.Value.GetBoolean();
            return null;
        }
        return null;
    }

    private static int? ReadInt(JsonElement root, string name)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            if (property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt32(out var value))
                return value;
            return null;
        }
        return null;
    }
}
