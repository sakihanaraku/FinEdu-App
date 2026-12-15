using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FinEduApp;

/// <summary>Runner family used by the reasoning-effort slider visual.</summary>
public enum RunnerFamily
{
    DeepSeek = 0,
    OpenAi = 1,
    Claude = 2,
    Gemini = 3,
    Grok = 4,
    Kimi = 5,
    Glm = 6,
    Qwen = 7,
    MiniMax = 8,
}

/// <summary>Opaque sRGB triple (0-255). The slider's light theme palettes are authored in RGB.</summary>
public readonly record struct RunnerRgb(byte R, byte G, byte B)
{
    /// <summary>Builds a WPF color with the given alpha.</summary>
    public Color ToColor(byte alpha = 255) => Color.FromArgb(alpha, R, G, B);
}

/// <summary>One stop of a horizontal CSS-style gradient; <see cref="Offset"/> is 0..1.</summary>
public readonly record struct RunnerStop(double Offset, RunnerRgb Color);

/// <summary>
/// Light-theme track palette for one runner family. Values are ported from the reference
/// <c>track-themes.ts</c> (light track, fill, peak, accent) and <c>runner-trail.ts</c>
/// (light trail colors); the dark-theme branches are intentionally not ported.
/// </summary>
public sealed class RunnerTheme
{
    public RunnerFamily Family { get; init; }
    /// <summary>Asset key: <c>Assets/Runners/{Key}.png</c>.</summary>
    public string Key { get; init; } = "deepseek";
    public string DisplayName { get; init; } = "DeepSeek";

    /// <summary>Track background (light theme <c>--re-track-light</c>).</summary>
    public RunnerRgb Background { get; init; }
    /// <summary>Idle fill gradient (light <c>--re-track-fill</c>), stretched over [0, progress].</summary>
    public IReadOnlyList<RunnerStop> FillStops { get; init; } = Array.Empty<RunnerStop>();
    /// <summary>Top-level fill gradient (light <c>--re-track-peak</c>).</summary>
    public IReadOnlyList<RunnerStop> PeakStops { get; init; } = Array.Empty<RunnerStop>();
    /// <summary>Light accent (<c>accent[1]</c>): glow, ring and shadow tint.</summary>
    public RunnerRgb Accent { get; init; }

    /// <summary>Leading white alpha of the light overlay gradient (<c>::after</c>).</summary>
    public double OverlayWhiteAlpha { get; init; } = 0.48;
    /// <summary>Trailing overlay color: the light accent, or the Gemini violet override.</summary>
    public RunnerRgb OverlayEnd { get; init; }
    public double OverlayEndAlpha { get; init; } = 0.09;

    /// <summary>Light trail color 0 (<c>effectColor(family, false, 0)</c>).</summary>
    public RunnerRgb Trail0 { get; init; }
    /// <summary>Light trail color 1 (<c>effectColor(family, false, 1)</c>).</summary>
    public RunnerRgb Trail1 { get; init; }

    /// <summary>Effect tint for non-DeepSeek families (light <c>effectColor(family, false, 0)</c>); null for DeepSeek.</summary>
    public RunnerRgb? Tint { get; init; }
    /// <summary>Wave/particle tint: Gemini/Grok override, otherwise <see cref="Tint"/>; null for DeepSeek.</summary>
    public RunnerRgb? WaveTint { get; init; }
    /// <summary>Gemini dampens the wave layer opacity to 0.45 in the light theme; everyone else uses 1.</summary>
    public double WaveOpacity { get; init; } = 1.0;

    /// <summary>DeepSeek-only inner radial glow color (light <c>rgba(162,210,255,.48)</c>).</summary>
    public RunnerRgb GlowNear { get; init; } = new RunnerRgb(162, 210, 255);
    /// <summary>DeepSeek-only outer radial glow color (light <c>rgba(37,112,207,.22)</c>).</summary>
    public RunnerRgb GlowFar { get; init; } = new RunnerRgb(37, 112, 207);
}

/// <summary>
/// Family detection, light-theme palettes and sprite-strip lookup for the effort slider's
/// runner visuals. Pure data + resources; all drawing lives in <see cref="EffortSlider"/>.
/// </summary>
public static class RunnerThemes
{
    /// <summary>Number of frames in a runner sprite strip (80x110 each).</summary>
    public const int FrameCount = 16;

    private const string SpriteUriTemplate = "pack://application:,,,/Assets/Runners/{0}.png";

    // Detection order matters: first family whose token pattern matches wins, mirroring runners.ts.
    private static readonly (RunnerFamily Family, Regex Pattern)[] FamilyPatterns =
    {
        (RunnerFamily.DeepSeek, new Regex(@"^deepseek\d*$|^深度求索", RegexOptions.Compiled | RegexOptions.CultureInvariant)),
        (RunnerFamily.OpenAi, new Regex(@"^(?:openai|chatgpt|gpt\d*|codex|o[134])$", RegexOptions.Compiled | RegexOptions.CultureInvariant)),
        (RunnerFamily.Claude, new Regex(@"^(?:anthropic|claude\d*)$", RegexOptions.Compiled | RegexOptions.CultureInvariant)),
        (RunnerFamily.Gemini, new Regex(@"^(?:gemini\d*|gemma\d*)$", RegexOptions.Compiled | RegexOptions.CultureInvariant)),
        (RunnerFamily.Grok, new Regex(@"^(?:grok\d*|xai)$", RegexOptions.Compiled | RegexOptions.CultureInvariant)),
        (RunnerFamily.Kimi, new Regex(@"^(?:kimi\d*|moonshot(?:ai)?)$", RegexOptions.Compiled | RegexOptions.CultureInvariant)),
        (RunnerFamily.Glm, new Regex(@"^(?:glm\d*|chatglm\d*|zhipu(?:ai)?)$|^智谱", RegexOptions.Compiled | RegexOptions.CultureInvariant)),
        (RunnerFamily.Qwen, new Regex(@"^(?:qwen\d*|qwq|tongyi)$|^通义千问|^千问", RegexOptions.Compiled | RegexOptions.CultureInvariant)),
        (RunnerFamily.MiniMax, new Regex(@"^(?:minimax|hailuo|abab\d*)$|^海螺", RegexOptions.Compiled | RegexOptions.CultureInvariant)),
    };

    // Equivalent of the reference tokenizer: /[a-z0-9]+|\p{Script=Han}+/gu (common CJK block covers the Han names used above).
    private static readonly Regex TokenRegex = new(@"[a-z0-9]+|[\u4e00-\u9fff]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly object SpriteLock = new();
    private static readonly BitmapSource?[,] FrameCache = new BitmapSource?[9, FrameCount];
    private static readonly bool[] StripUnavailable = new bool[9];

    private static readonly RunnerTheme[] Themes =
    {
        Define(
            RunnerFamily.DeepSeek, "deepseek", "DeepSeek",
            background: "#e5f0ff", accent: "#377ec9",
            fill: "0:#fff 20:#e2f0ff 57:#a8d0fb 100:#438fdf",
            peak: "0:#fff 18:#d7eaff 54:#75afea 100:#0751ad",
            trail0: "#246cca", trail1: "#1b5eb8",
            glowNear: "#a2d2ff", glowFar: "#2570cf"),
        Define(
            RunnerFamily.OpenAi, "openai", "OpenAI",
            background: "#f4ecfd", accent: "#9348c8",
            fill: "0:#fff 20:#f6ebff 57:#dab8fb 100:#9d4fe8",
            peak: "0:#fff 18:#edd4ff 54:#bd6fed 100:#7b12d4",
            trail0: "#7a30cf", trail1: "#963ece"),
        Define(
            RunnerFamily.Claude, "claude", "Claude",
            background: "#fdf5ee", accent: "#c56334",
            fill: "0:#fff 20:#fff1e5 57:#fcd0ab 100:#ee742d",
            peak: "0:#fff 18:#fedfc4 54:#f89d58 100:#cc4e08",
            trail0: "#c04815", trail1: "#d46219"),
        Define(
            RunnerFamily.Gemini, "gemini", "Gemini",
            background: "#f4f2fb", accent: "#4b5db8",
            fill: "0:#fff 15:#fff1d6 35:#c8f5d6 55:#bce2fe 78:#d8c6fc 100:#fdbcd5",
            peak: "0:#fff 15:#fde09b 35:#86e3b6 55:#84c2fa 78:#b59df7 100:#f594b5",
            trail0: "#6479ca", trail1: "#8054d6",
            overlayEnd: "#8247e5", overlayEndAlpha: 0.08, overlayWhiteAlpha: 0.50,
            waveTint: "#596cb7", waveOpacity: 0.45),
        Define(
            RunnerFamily.Grok, "grok", "Grok",
            background: "#f7e6ea", accent: "#961e3c",
            fill: "0:#f9e3e7 23:#dda0ab 54:#ae5066 100:#84233e",
            peak: "0:#f4d0d8 20:#c77c91 55:#952c4a 100:#601329",
            trail0: "#c68215", trail1: "#9d610a",
            waveTint: "#852139"),
        Define(
            RunnerFamily.Kimi, "kimi", "Kimi",
            background: "#fdf9ea", accent: "#8a5a00",
            fill: "0:#fff 22:#fff7d6 56:#fce080 85:#e0a418 100:#b57a08",
            peak: "0:#fff 20:#ffefc0 52:#f8cf4e 82:#d19110 100:#946005",
            trail0: "#ac7208", trail1: "#8a5a00"),
        Define(
            RunnerFamily.Glm, "glm", "GLM",
            background: "#eafcf1", accent: "#0f7338",
            fill: "0:#fff 22:#dcfce8 56:#86efad 84:#20c462 100:#12803e",
            peak: "0:#fff 20:#c2fad8 52:#5ce390 82:#14ab52 100:#0c6932",
            trail0: "#10803e", trail1: "#169c4c"),
        Define(
            RunnerFamily.Qwen, "qwen", "Qwen",
            background: "#e8fcff", accent: "#067080",
            fill: "0:#fff 22:#d4fbff 56:#78ecf7 84:#08b8cc 100:#087a8c",
            peak: "0:#fff 20:#baf7ff 52:#4de2f2 82:#06a3b8 100:#066678",
            trail0: "#067a8c", trail1: "#089cb0"),
        Define(
            RunnerFamily.MiniMax, "minimax", "MiniMax",
            background: "#fff0f8", accent: "#ab1664",
            fill: "0:#fff 22:#ffe2f2 56:#ffa8d8 84:#ee469f 100:#b8166c",
            peak: "0:#fff 20:#ffcce9 52:#fa80c3 82:#db2a89 100:#990e58",
            trail0: "#ba186c", trail1: "#9c1058"),
    };

    /// <summary>Returns the light-theme palette for a runner family.</summary>
    public static RunnerTheme GetTheme(RunnerFamily family)
    {
        int index = (int)family;
        if (index < 0 || index >= Themes.Length) return Themes[0];
        return Themes[index];
    }

    /// <summary>
    /// Detects the runner family from a model id and/or display name, mirroring the reference
    /// <c>matchModelFamily</c> order: id tail after the last '/', full id, display name, then the
    /// DeepSeek fallback (normal fish runner, never the winter variant).
    /// </summary>
    public static RunnerFamily DetectFamily(string? modelId, string? modelName)
    {
        return MatchModelText(modelId) ?? MatchModelText(modelName) ?? RunnerFamily.DeepSeek;
    }

    /// <summary>
    /// Returns one 80x110 frame of the family's 16-frame sprite strip as a frozen bitmap, or
    /// <see langword="null"/> when the resource is unavailable (the slider then draws a fallback orb).
    /// Results are cached; failures are remembered and never throw.
    /// </summary>
    public static BitmapSource? GetSpriteFrame(RunnerFamily family, int frame)
    {
        int familyIndex = (int)family;
        if (familyIndex < 0 || familyIndex >= Themes.Length) return null;
        int frameIndex = frame < 0 ? 0 : (frame >= FrameCount ? FrameCount - 1 : frame);

        lock (SpriteLock)
        {
            BitmapSource? cached = FrameCache[familyIndex, frameIndex];
            if (cached is not null) return cached;
            if (StripUnavailable[familyIndex]) return null;

            BitmapSource? strip = LoadStrip(Themes[familyIndex].Key);
            if (strip is null || strip.PixelWidth < FrameCount || strip.PixelHeight <= 0)
            {
                StripUnavailable[familyIndex] = true;
                return null;
            }

            int frameWidth = strip.PixelWidth / FrameCount;
            int frameHeight = strip.PixelHeight;
            bool any = false;
            for (int f = 0; f < FrameCount; f++)
            {
                try
                {
                    var crop = new CroppedBitmap(strip, new Int32Rect(f * frameWidth, 0, frameWidth, frameHeight));
                    crop.Freeze();
                    FrameCache[familyIndex, f] = crop;
                    any = true;
                }
                catch
                {
                    // Leave this frame null; the caller degrades to the fallback orb.
                }
            }

            if (!any) StripUnavailable[familyIndex] = true;
            return FrameCache[familyIndex, frameIndex];
        }
    }

    private static RunnerFamily? MatchModelText(string? modelText)
    {
        if (string.IsNullOrWhiteSpace(modelText)) return null;

        int slash = modelText.LastIndexOf('/');
        if (slash >= 0 && slash + 1 < modelText.Length)
        {
            RunnerFamily? tail = MatchFamily(modelText[(slash + 1)..]);
            if (tail is not null) return tail;
        }
        return MatchFamily(modelText);
    }

    private static RunnerFamily? MatchFamily(string value)
    {
        MatchCollection tokens = TokenRegex.Matches(value.ToLowerInvariant());
        if (tokens.Count == 0) return null;

        foreach ((RunnerFamily family, Regex pattern) in FamilyPatterns)
        {
            for (int i = 0; i < tokens.Count; i++)
            {
                if (pattern.IsMatch(tokens[i].Value)) return family;
            }
        }
        return null;
    }

    private static BitmapSource? LoadStrip(string key)
    {
        try
        {
            var uri = new Uri(string.Format(CultureInfo.InvariantCulture, SpriteUriTemplate, key), UriKind.Absolute);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.UriSource = uri;
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            // Missing resource / no Application / non-pack host: degrade gracefully.
            return null;
        }
    }

    private static RunnerTheme Define(
        RunnerFamily family,
        string key,
        string displayName,
        string background,
        string accent,
        string fill,
        string peak,
        string trail0,
        string trail1,
        string? overlayEnd = null,
        double overlayEndAlpha = 0.09,
        double overlayWhiteAlpha = 0.48,
        string? waveTint = null,
        double waveOpacity = 1.0,
        string? glowNear = null,
        string? glowFar = null)
    {
        RunnerRgb trail0Rgb = ParseRgb(trail0);
        RunnerRgb? tint = family == RunnerFamily.DeepSeek ? null : trail0Rgb;
        RunnerRgb accentRgb = ParseRgb(accent);
        return new RunnerTheme
        {
            Family = family,
            Key = key,
            DisplayName = displayName,
            Background = ParseRgb(background),
            FillStops = ParseStops(fill),
            PeakStops = ParseStops(peak),
            Accent = accentRgb,
            OverlayWhiteAlpha = overlayWhiteAlpha,
            OverlayEnd = overlayEnd is null ? accentRgb : ParseRgb(overlayEnd),
            OverlayEndAlpha = overlayEndAlpha,
            Trail0 = trail0Rgb,
            Trail1 = ParseRgb(trail1),
            Tint = tint,
            WaveTint = waveTint is null ? tint : ParseRgb(waveTint),
            WaveOpacity = waveOpacity,
            GlowNear = ParseRgb(glowNear ?? "a2d2ff"),
            GlowFar = ParseRgb(glowFar ?? "2570cf"),
        };
    }

    private static RunnerRgb ParseRgb(string hex)
    {
        string value = hex.Trim();
        if (value.StartsWith('#')) value = value[1..];
        if (value.Length == 3)
        {
            value = string.Concat(value[0], value[0], value[1], value[1], value[2], value[2]);
        }
        if (value.Length != 6 ||
            !byte.TryParse(value.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r) ||
            !byte.TryParse(value.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g) ||
            !byte.TryParse(value.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
        {
            return new RunnerRgb(0, 0, 0);
        }
        return new RunnerRgb(r, g, b);
    }

    // "0:#fff 20:#e2f0ff 57:#a8d0fb 100:#438fdf" -> stops with offsets 0..1.
    private static RunnerStop[] ParseStops(string spec)
    {
        string[] parts = spec.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var stops = new RunnerStop[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            int colon = parts[i].IndexOf(':');
            double percent = 0;
            string color = parts[i];
            if (colon > 0)
            {
                double.TryParse(parts[i][..colon], NumberStyles.Float, CultureInfo.InvariantCulture, out percent);
                color = parts[i][(colon + 1)..];
            }
            stops[i] = new RunnerStop(percent / 100.0, ParseRgb(color));
        }
        return stops;
    }
}
