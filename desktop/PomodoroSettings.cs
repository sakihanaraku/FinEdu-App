using System.IO;
using System.Text.Json;

namespace FinEduApp;

/// <summary>
/// Local preference for the in-app Pomodoro floating widget, stored under Backend.DataRoot:
/// %LOCALAPPDATA%\FinEduApp\pomodoro-settings.json (default: floating widget enabled, 25 minutes focus).
/// Only the focus length is user-configurable; short/long breaks and the long-break cadence are derived
/// from it (see PomodoroCycle). Legacy files that still carry ShortBreakMinutes/LongBreakMinutes load
/// fine - those keys are simply ignored.
/// </summary>
internal sealed record PomodoroSettings(bool Enabled = true, int FocusMinutes = 25)
{
    internal const string FileName = "pomodoro-settings.json";
    internal const int MinFocusMinutes = 1;
    internal const int MaxFocusMinutes = 120;

    internal static string FilePath => Path.Combine(Backend.DataRoot, FileName);

    internal static int ClampFocus(int minutes) => Math.Clamp(minutes, MinFocusMinutes, MaxFocusMinutes);

    internal PomodoroSettings Normalize() => this with { FocusMinutes = ClampFocus(FocusMinutes) };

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
            return new PomodoroSettings(enabled, focus).Normalize();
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

/// <summary>
/// Fixed break structure recommended for a focus length. The user only tunes focus minutes; this
/// immutable tier table decides the short break, the long break and how many focuses trigger it.
/// </summary>
internal sealed record PomodoroCycle(int ShortBreakMinutes, int LongBreakMinutes, int FocusesPerLongBreak, string Name, int MinFocusMinutes, int MaxFocusMinutes)
{
    internal static readonly PomodoroCycle[] Tiers =
    [
        new(3, 10, 4, "轻量档", 1, 20),
        new(5, 15, 4, "标准档", 21, 40),
        new(10, 20, 3, "深度档", 41, 70),
        new(15, 30, 2, "长程档", 71, 120)
    ];

    internal static PomodoroCycle ForFocus(int focusMinutes)
    {
        var minutes = PomodoroSettings.ClampFocus(focusMinutes);
        foreach (var tier in Tiers)
            if (minutes >= tier.MinFocusMinutes && minutes <= tier.MaxFocusMinutes) return tier;
        return Tiers[^1];
    }
}
