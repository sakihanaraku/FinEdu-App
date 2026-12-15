using System.IO;
using System.Text.Json;

namespace FinEduApp;

/// <summary>Program metadata shown in the shell, read from app-meta.json at startup.</summary>
internal sealed class AppMeta
{
    public const string FileName = "app-meta.json";
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    public string Name { get; init; } = "FinEdu";
    public string Version { get; init; } = "";
    public string Codename { get; init; } = "";
    public string Description { get; init; } = "AI 教育工作台";

    public static AppMeta Load()
    {
        try
        {
            var path = FindFile();
            if (path == null) return new AppMeta();
            var parsed = JsonSerializer.Deserialize<AppMeta>(File.ReadAllText(path), Options) ?? new AppMeta();
            return new AppMeta
            {
                Name = Clean(parsed.Name, "FinEdu", 40),
                Version = Clean(parsed.Version, "", 32),
                Codename = CleanCodename(parsed.Codename),
                Description = Clean(parsed.Description, "AI 教育工作台", 80)
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new AppMeta();
        }
    }

    private static string? FindFile()
    {
        // The project root copy wins, so editing app-meta.json takes effect without rebuilding.
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var root = Path.Combine(dir.FullName, FileName);
            if (File.Exists(root) && File.Exists(Path.Combine(dir.FullName, "backend", "__main__.py"))) return root;
        }
        // Fall back to the copy next to the executable produced by the build.
        var local = Path.Combine(AppContext.BaseDirectory, FileName);
        return File.Exists(local) ? local : null;
    }

    private static string Clean(string? value, string fallback, int maxLength)
    {
        var text = (value ?? "").Trim();
        if (text.Length == 0) return fallback;
        return text.Length <= maxLength ? text : text[..maxLength];
    }

    private static string CleanCodename(string? value)
    {
        var code = (value ?? "").Trim().ToLowerInvariant();
        if (code.Length is 0 or > 12) return "";
        foreach (var c in code)
            if (!(char.IsAsciiLetterOrDigit(c) || c == '-')) return "";
        return code;
    }
}
