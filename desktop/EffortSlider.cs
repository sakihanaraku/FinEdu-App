using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FinEduApp;

/// <summary>One selectable reasoning-effort level, ordered low to high.</summary>
/// <param name="Key">Stable key, e.g. "none", "low", "medium", "high", "max".</param>
/// <param name="Label">User-visible label, e.g. "关闭", "低", "中", "高", "最高".</param>
public sealed record EffortOption(string Key, string Label);

/// <summary>Opaque sRGB triple used by the fixed Gemini light palette.</summary>
internal readonly record struct EffortRgb(byte R, byte G, byte B)
{
    /// <summary>Builds a WPF color with the given alpha.</summary>
    public Color ToColor(byte alpha = 255) => Color.FromArgb(alpha, R, G, B);
}

/// <summary>One stop of a horizontal gradient; <see cref="Offset"/> is 0..1.</summary>
internal readonly record struct EffortStop(double Offset, EffortRgb Color);

/// <summary>
/// WPF port of the reasoning-effort slider visual effect (light theme only): the Gemini track
/// palette with pixel radiation, streaming motes, drag slipstream and a white circular knob.
/// Supports drag/click/keyboard selection and raises <see cref="EffortChosen"/> once per commit.
/// </summary>
public sealed class EffortSlider : Grid
{
    // ---------------------------------------------------------------------
    // Layout metrics (DIP). Track band 26 + ticks + label => 82 tall (a compact, ~0.87x
    // variant of the reference slider so the effort popup stays modest inside the app).
    // ---------------------------------------------------------------------
    private const double PreferredHeight = 82;
    private const double PreferredWidth = 280;
    private const double TrackTop = 10;
    private const double TrackHeight = 26;
    private const double TrackRadius = 13;
    private const double TicksCenterY = 56;
    private const double NameTop = 66;
    private const double HitBottom = 62; // track band + ticks row; the label starts at 66
    private const double KnobDiameter = 28;
    private const double KnobRadius = KnobDiameter * 0.5;
    private const double KnobMargin = 14; // reference non-chibi knob: clamp(14px, progress, 100% - 14px)
    private const double KnobCenterY = TrackTop + TrackHeight * 0.5;

    // ---------------------------------------------------------------------
    // Animation timing (all values ported from the reference light-theme loop).
    // ---------------------------------------------------------------------
    private const double SnapDurationMs = 190;
    private const double TopBreathePeriodMs = 1900;
    private const double MaxFrameStepMs = 50;

    // ---------------------------------------------------------------------
    // App light palette (text/ticks/disabled track).
    // ---------------------------------------------------------------------
    private static readonly Color NameColor = Color.FromRgb(0x5B, 0x72, 0x7B); // app muted
    private static readonly Color TickSelectedColor = Color.FromRgb(0x00, 0x6C, 0x63); // app teal accent
    private static readonly Color TickUnselectedColor = Color.FromRgb(0x8B, 0x9A, 0xA1);
    private static readonly Color DisabledTrackColor = Color.FromRgb(0xF2, 0xF5, 0xF5);
    private static readonly Color DisabledRingColor = Color.FromRgb(0xDC, 0xE5, 0xE6);
    private static readonly Color DisabledShadowColor = Color.FromRgb(0x17, 0x2F, 0x39);

    private static readonly Brush NameBrush = Freeze(new SolidColorBrush(NameColor));
    private static readonly Brush TickSelectedBrush = Freeze(new SolidColorBrush(TickSelectedColor));
    private static readonly Brush TickUnselectedBrush = Freeze(new SolidColorBrush(TickUnselectedColor));
    private static readonly Brush DisabledTrackBrush = Freeze(new SolidColorBrush(DisabledTrackColor));
    private static readonly Brush DisabledRingBrush = Freeze(new SolidColorBrush(DisabledRingColor));
    private static readonly Brush ShadowBlackBrush = Freeze(new SolidColorBrush(Color.FromRgb(0, 0, 0)));
    private static readonly Brush TopHighlightBrush = Freeze(new SolidColorBrush(Color.FromArgb(ToAlpha(0.90), 255, 255, 255)));

    // ---------------------------------------------------------------------
    // Gemini light-theme palette (ported from the reference track-themes.ts and
// runner-trail.ts light values). The slider always uses this Gemini light palette;
    // detection and sprite strips are intentionally not ported.
    // ---------------------------------------------------------------------
    private static readonly EffortRgb GeminiBackground = new(0xF4, 0xF2, 0xFB);
    private static readonly EffortRgb GeminiAccent = new(0x4B, 0x5D, 0xB8);
    private static readonly EffortStop[] GeminiFillStops =
    {
        new(0.00, new EffortRgb(255, 255, 255)),
        new(0.15, new EffortRgb(255, 241, 214)),
        new(0.35, new EffortRgb(200, 245, 214)),
        new(0.55, new EffortRgb(188, 226, 254)),
        new(0.78, new EffortRgb(216, 198, 252)),
        new(1.00, new EffortRgb(253, 188, 213)),
    };
    private static readonly EffortStop[] GeminiPeakStops =
    {
        new(0.00, new EffortRgb(255, 255, 255)),
        new(0.15, new EffortRgb(253, 224, 155)),
        new(0.35, new EffortRgb(134, 227, 182)),
        new(0.55, new EffortRgb(132, 194, 250)),
        new(0.78, new EffortRgb(181, 157, 247)),
        new(1.00, new EffortRgb(245, 148, 181)),
    };
    private static readonly EffortRgb GeminiTrail0 = new(0x64, 0x79, 0xCA);
    private static readonly EffortRgb GeminiTrail1 = new(0x80, 0x54, 0xD6);
    private static readonly EffortRgb GeminiOverlayEnd = new(0x82, 0x47, 0xE5);
    private const double GeminiOverlayWhiteAlpha = 0.50;
    private const double GeminiOverlayEndAlpha = 0.08;
    private static readonly EffortRgb GeminiWaveTint = new(89, 108, 183); // light "89 108 183"
    private const double GeminiWaveOpacity = 0.45;
    private const double GeminiMoteOpacityScale = 0.78;
    private static readonly EffortRgb GeminiMoteTip = new(184, 203, 255);
    private static readonly EffortRgb GeminiGlowTint = GeminiTrail0; // effectColor(gemini, light, 0)

    // Knob shadow tones (reference light-theme .re-effort-knob box-shadow): a blue-tinted
    // ring/glow normally, switching to the Gemini accent ring/glow on [data-top] and while dragging.
    private static readonly Color KnobRingColor = Color.FromRgb(58, 124, 207);
    private static readonly Color KnobGlowColor = Color.FromRgb(48, 118, 207);
    private static readonly Color KnobBorderColor = Color.FromRgb(126, 160, 197);
    private static readonly Color KnobDropColor = Color.FromRgb(39, 77, 119);

    private const string HelpText = "拖动或点击滑块调节思考等级，方向键微调，Esc 返回模型菜单";
    private const string AutomationId = "EffortSlider";
    private const string NameAutomationId = "EffortName";
    private const string DisabledLabel = "无档位";
    private const string NoneLabel = "关闭";

    // ---------------------------------------------------------------------
    // FX raster constants: the main radiation canvas is a 1x bitmap with 4-DIP cells
    // and 1-DIP gaps, drawn with NearestNeighbor and multiplied onto the fill at 84% opacity.
    // ---------------------------------------------------------------------
    private const int FxCell = 4;
    private const int FxCellInner = 3;
    private const double FxOpacity = 0.84;

    // Frozen palette brushes (the Gemini palette is fixed, so they are shared by all instances).
    private static readonly Brush BgBrush;
    private static readonly Brush FillBrush;
    private static readonly Brush PeakBrush;
    private static readonly Brush OverlayWhiteBrush;
    private static readonly Brush OverlayEndBrush;
    private static readonly Brush KnobFillBrush;
    private static readonly Pen KnobBorderPen;

    static EffortSlider()
    {
        BgBrush = Freeze(new SolidColorBrush(GeminiBackground.ToColor()));
        FillBrush = BuildStopsBrush(GeminiFillStops);
        PeakBrush = BuildStopsBrush(GeminiPeakStops);

        var whiteStops = new GradientStopCollection
        {
            new GradientStop(Color.FromArgb(ToAlpha(GeminiOverlayWhiteAlpha), 255, 255, 255), 0.0),
            new GradientStop(Color.FromArgb(0, 255, 255, 255), 1.0),
        };
        OverlayWhiteBrush = Freeze(new LinearGradientBrush(whiteStops, new Point(0, 0), new Point(1, 0)));

        var endStops = new GradientStopCollection
        {
            new GradientStop(GeminiOverlayEnd.ToColor(0), 0.0),
            new GradientStop(GeminiOverlayEnd.ToColor(ToAlpha(GeminiOverlayEndAlpha)), 1.0),
        };
        OverlayEndBrush = Freeze(new LinearGradientBrush(endStops, new Point(0, 0), new Point(1, 0)));

        KnobFillBrush = Freeze(new SolidColorBrush(Colors.White));
        KnobBorderPen = Freeze(new Pen(
            Freeze(new SolidColorBrush(Color.FromArgb(ToAlpha(0.32), KnobBorderColor.R, KnobBorderColor.G, KnobBorderColor.B))),
            1.0));
    }

    private readonly FlareLayer _flareLayer;
    private readonly KnobLayer _knobLayer;
    private readonly TextBlock _nameBlock;
    private readonly Stopwatch _clock = new();

    // State set by SetState.
    private EffortOption[] _options = Array.Empty<EffortOption>();
    private bool _enabled;
    private string _label = DisabledLabel;
    private int _committedIndex;
    private double _display; // rendered index; continuous while dragging, "from" while snapping

    // Interaction state.
    private bool _dragging;
    private SnapState? _snap;

    // Animation state.
    private bool _loopAttached;
    private bool _reducedMotion;
    private double _lastFrameMs;
    private double _time;
    private double _waveTime;
    private double _particleDistance;
    private double _dragAmount;
    private double _topElapsed;

    // FX raster buffers (track-local coordinates; 1 bitmap pixel per DIP).
    private double[] _fxR = Array.Empty<double>();
    private double[] _fxG = Array.Empty<double>();
    private double[] _fxB = Array.Empty<double>();
    private double[] _fxA = Array.Empty<double>();
    private byte[] _fxBytes = Array.Empty<byte>();
    private WriteableBitmap? _fxBitmap;
    private int _fxW;
    private int _fxH;
    private double _fxClipX1;

    // Flare raster buffers (the light-theme "hot tip" glow is screen-blended in CSS; rasterized at
    // 1 bitmap pixel per DIP and composited with screen math against the fill/radiation under it).
    private double[] _flR = Array.Empty<double>();
    private double[] _flG = Array.Empty<double>();
    private double[] _flB = Array.Empty<double>();
    private double[] _flA = Array.Empty<double>();
    private byte[] _flBytes = Array.Empty<byte>();
    private WriteableBitmap? _flBitmap;
    private int _flW;
    private int _flH;

    /// <summary>Creates the slider in the disabled "无档位" state until <see cref="SetState"/> is called.</summary>
    public EffortSlider()
    {
        _reducedMotion = !SystemParameters.ClientAreaAnimation;

        Focusable = true;
        Background = Brushes.Transparent;
        Cursor = Cursors.Hand;
        ClipToBounds = false;
        FocusVisualStyle = null;
        SnapsToDevicePixels = false;
        UseLayoutRounding = false;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);

        _flareLayer = new FlareLayer(this);
        RenderOptions.SetBitmapScalingMode(_flareLayer, BitmapScalingMode.HighQuality);
        _knobLayer = new KnobLayer(this);
        RenderOptions.SetBitmapScalingMode(_knobLayer, BitmapScalingMode.HighQuality);

        _nameBlock = new TextBlock
        {
            Text = _label,
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            FontSize = 11.5,
            Foreground = NameBrush,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, NameTop, 0, 0),
            IsHitTestVisible = false,
            Focusable = false,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        AutomationProperties.SetAutomationId(_nameBlock, NameAutomationId);
        AutomationProperties.SetLiveSetting(_nameBlock, AutomationLiveSetting.Polite);

        Children.Add(_flareLayer);
        Children.Add(_knobLayer);
        Children.Add(_nameBlock);

        AutomationProperties.SetAutomationId(this, AutomationId);
        AutomationProperties.SetHelpText(this, HelpText);
        AutomationProperties.SetName(this, BuildAutomationName(_label));

        Loaded += OnLoadedHandler;
        Unloaded += OnUnloadedHandler;
        IsVisibleChanged += OnIsVisibleChangedHandler;
    }

    /// <summary>
    /// Raised once per user commit (mouse release, click on a tick, or a mapped key), carrying
    /// the committed <see cref="EffortOption.Key"/>. Never raised from <see cref="SetState"/>.
    /// </summary>
    public event Action<string>? EffortChosen;

    /// <summary>
    /// Updates the slider from the caller's state. Options are ordered low to high; when the
    /// model supports effort this is <c>[none, low, ...]</c> with at least two entries.
    /// </summary>
    /// <param name="options">Ordered effort levels; fewer than two options disables the control.</param>
    /// <param name="currentEffort">Committed option key; unknown keys fall back to index 0.</param>
    /// <param name="enabled">False renders the static "无档位" track and ignores input.</param>
    public void SetState(IReadOnlyList<EffortOption> options, string currentEffort, bool enabled = true)
    {
        EffortOption[] list = options is null
            ? Array.Empty<EffortOption>()
            : options.Where(option => option is not null).ToArray();

        bool enabledNow = enabled && list.Length >= 2;

        int newIndex = 0;
        if (enabledNow)
        {
            for (int i = 0; i < list.Length; i++)
            {
                if (string.Equals(list[i].Key, currentEffort, StringComparison.Ordinal))
                {
                    newIndex = i;
                    break;
                }
            }
        }

        bool optionsChanged = !OptionsEqual(_options, list);

        string newLabel;
        if (enabledNow)
        {
            string label = list[newIndex].Label;
            newLabel = string.IsNullOrWhiteSpace(label) ? list[newIndex].Key : label;
        }
        else if (list.Length == 1 && string.Equals(list[0].Key, "none", StringComparison.Ordinal))
        {
            string label = list[0].Label;
            newLabel = string.IsNullOrWhiteSpace(label) ? NoneLabel : label;
        }
        else
        {
            newLabel = DisabledLabel;
        }

        double now = _clock.Elapsed.TotalMilliseconds;
        _options = list;
        _enabled = enabledNow;
        _label = newLabel;
        _committedIndex = newIndex;

        if (!enabledNow)
        {
            CancelDrag();
            _snap = null;
            _display = 0;
        }
        else if (_dragging)
        {
            if (optionsChanged)
            {
                // The list changed under a live drag: roll back to the caller's committed index.
                CancelDrag();
                _snap = null;
                _display = newIndex;
            }
            else
            {
                // Keep the preview while the caller echoes state (e.g. our own commit round-trip).
                _display = Math.Clamp(_display, 0.0, list.Length - 1);
            }
        }
        else if (_snap is { } snap)
        {
            if (snap.To == newIndex)
            {
                // A snap animation to the new committed index is already in flight: let it finish.
            }
            else
            {
                // Retarget smoothly from wherever the in-flight animation currently is.
                double from = EvalSnap(snap, now);
                _snap = null;
                _display = from;
                StartSnap(from, newIndex);
            }
        }
        else
        {
            // Fresh open / model change: jump without animating.
            _snap = null;
            _display = newIndex;
        }

        _nameBlock.Text = CurrentLabel();
        AutomationProperties.SetName(this, BuildAutomationName(_nameBlock.Text));

        UpdateLoopAttachment();
        InvalidateEverything();
    }

    // =====================================================================
    // Layout
    // =====================================================================

    /// <inheritdoc />
    protected override Size MeasureOverride(Size constraint)
    {
        base.MeasureOverride(constraint);
        double width = double.IsInfinity(constraint.Width)
            ? PreferredWidth
            : Math.Min(PreferredWidth, Math.Max(0.0, constraint.Width));
        return new Size(width, PreferredHeight);
    }

    // =====================================================================
    // Rendering: track, fill, overlay, effects, ticks (knob + name are children).
    // =====================================================================

    /// <inheritdoc />
    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth;
        if (double.IsNaN(w) || w <= 0.5) return;

        var trackRect = new Rect(0, TrackTop, w, TrackHeight);
        bool enabled = _enabled && _options.Length >= 2;
        double display = CurrentDisplay();
        int count = _options.Length;

        if (!enabled)
        {
            DrawDisabledTrack(dc, trackRect);
            return;
        }

        int selectedIndex = SelectedIndexFor();
        bool isTop = selectedIndex == count - 1;
        double progress = Math.Clamp(display / (count - 1), 0.0, 1.0);
        double origin = progress * w;

        // data-top breathing: 0%/100% base shadow, 50% glow; disabled under reduced motion.
        double topMix = isTop && !_reducedMotion
            ? 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * (_topElapsed % TopBreathePeriodMs) / TopBreathePeriodMs)
            : 0.0;

        // Outer shadow: light track `0 3px 10px accent 13%` -> top keyframe `0 0 19px accent 24%`.
        Color accent = GeminiAccent.ToColor();
        DrawSoftShadow(dc, trackRect, TrackRadius, accent, 10 + 9 * topMix, 0.13 + 0.11 * topMix, 3 * (1 - topMix));

        dc.PushClip(new RectangleGeometry(trackRect, TrackRadius, TrackRadius));

        // Track background, inset accent ring and inset top highlight, in CSS box-shadow paint order:
        // the ring is listed first (drawn below the highlight); both sit under the fill/overlay children.
        dc.DrawRectangle(BgBrush, null, trackRect);
        Pen ringPen = BuildRingPen(0.16 + 0.06 * topMix);
        dc.DrawRoundedRectangle(null, ringPen, new Rect(0.5, TrackTop + 0.5, w - 1, TrackHeight - 1), TrackRadius - 0.5, TrackRadius - 0.5);
        dc.DrawRectangle(TopHighlightBrush, null, new Rect(0, TrackTop, w, 1.0));

        // Fill (::before) is compressed into [0, origin]; overlay (::after) spans the full track.
        if (origin > 0.35)
        {
            dc.DrawRectangle(isTop ? PeakBrush : FillBrush, null, new Rect(0, TrackTop, origin, TrackHeight));
        }
        dc.DrawRectangle(OverlayWhiteBrush, null, new Rect(0, TrackTop, w * 0.34, TrackHeight));
        dc.DrawRectangle(OverlayEndBrush, null, new Rect(w * 0.34, TrackTop, w * 0.66, TrackHeight));

        // Multiply-approximated radiation bitmap. The screen-blended hot-tip flare and the white
        // knob are drawn by child layers above the track (flare then knob, matching the reference).
        if (origin > 0.35)
        {
            DrawRadiationFx(dc, w, origin, isTop);
        }

        dc.Pop(); // pill clip

        DrawTicks(dc, w, count, selectedIndex);
    }

    private void DrawDisabledTrack(DrawingContext dc, Rect trackRect)
    {
        double w = trackRect.Width;
        DrawSoftShadow(dc, trackRect, TrackRadius, DisabledShadowColor, 8, 0.07, 2);
        dc.PushClip(new RectangleGeometry(trackRect, TrackRadius, TrackRadius));
        dc.DrawRectangle(DisabledTrackBrush, null, trackRect);
        Pen ring = Freeze(new Pen(DisabledRingBrush, 1.0) { LineJoin = PenLineJoin.Round });
        dc.DrawRoundedRectangle(null, ring, new Rect(0.5, TrackTop + 0.5, w - 1, TrackHeight - 1), TrackRadius - 0.5, TrackRadius - 0.5);
        dc.DrawRectangle(TopHighlightBrush, null, new Rect(0, TrackTop, w, 1.0));
        dc.Pop();
    }

    private void DrawTicks(DrawingContext dc, double w, int count, int selectedIndex)
    {
        if (count < 2) return;
        for (int i = 0; i < count; i++)
        {
            double x = w * i / (count - 1);
            bool selected = i == selectedIndex;
            // Reference screenshot: selected "·" ~4.0 DIP across, unselected ~3.1 DIP (scaled with the control).
            double radius = selected ? 1.8 : 1.35;
            dc.DrawEllipse(selected ? TickSelectedBrush : TickUnselectedBrush, null, new Point(x, TicksCenterY), radius, radius);
        }
    }

    /// <summary>
    /// Approximates a CSS box-shadow with stacked translucent rounded rects whose layer alphas
    /// follow the Gaussian coverage profile of a CSS blur (sigma = blur / 2): the combined
    /// shadow equals <c>alpha</c> inside the offset shadow rect and
    /// <c>alpha * (1 - Phi(d / sigma))</c> at distance <c>d</c> outside it.
    /// </summary>
    private static void DrawSoftShadow(DrawingContext dc, Rect rect, double radius, Color color, double blur, double alpha, double offsetY)
    {
        if (alpha <= 0.001 || blur <= 0.01) return;
        // z = grow / sigma; layer i covers the shadow rect grown by z[i] * sigma (negative = inset).
        double[] zs = { -2.5, -2.0, -1.5, -1.0, -0.5, 0.0, 0.5, 1.0, 1.5, 2.0, 2.5 };
        // Standard normal CDF at the layer boundaries; Phi(2.5) ~= 0.9938, 1 beyond the last layer.
        double[] phi = { 0.0062, 0.0228, 0.0668, 0.1587, 0.3085, 0.5000, 0.6915, 0.8413, 0.9332, 0.9772, 0.9938, 1.0000 };
        double sigma = blur * 0.5;
        // Inset layers cannot collapse the shadow rect below zero (large blurs on the 30 DIP track).
        double maxInset = Math.Max(0.0, Math.Min(rect.Width, rect.Height) * 0.5 - 0.25);
        for (int i = 0; i < zs.Length; i++)
        {
            // Consecutive layers multiply to Phi(z[i]) / Phi(z[i + 1]) of remaining transparency.
            double layerAlpha = alpha * (1.0 - phi[i] / phi[i + 1]);
            byte a = ToAlpha(layerAlpha);
            if (a == 0) continue;
            double grow = Math.Max(zs[i] * sigma, -maxInset);
            double layerW = rect.Width + 2 * grow;
            double layerH = rect.Height + 2 * grow;
            if (layerW <= 0.01 || layerH <= 0.01) continue;
            var layerRect = new Rect(rect.X - grow, rect.Y - grow + offsetY, layerW, layerH);
            double layerRadius = Math.Max(0.0, Math.Min(radius + grow, Math.Min(layerW, layerH) * 0.5));
            var brush = Freeze(new SolidColorBrush(Color.FromArgb(a, color.R, color.G, color.B)));
            dc.DrawRoundedRectangle(brush, null, layerRect, layerRadius, layerRadius);
        }
    }

    private Pen BuildRingPen(double alpha)
    {
        var brush = Freeze(new SolidColorBrush(GeminiAccent.ToColor(ToAlpha(alpha))));
        return Freeze(new Pen(brush, 1.0) { LineJoin = PenLineJoin.Round });
    }

    // =====================================================================
    // Main multiply-approximated radiation layer (drawRadiation light branches).
    // The canvas is rasterized at 1 bitmap pixel per DIP into a premultiplied buffer, then
    // multiplied by the fill/overlay color under each pixel and drawn as normal alpha.
    // =====================================================================

    private void DrawRadiationFx(DrawingContext dc, double w, double origin, bool isTop)
    {
        int bw = Math.Max(1, (int)Math.Ceiling(w));
        int bh = (int)Math.Round(TrackHeight);
        EnsureFxBuffers(bw, bh);
        Array.Clear(_fxR, 0, _fxR.Length);
        Array.Clear(_fxG, 0, _fxG.Length);
        Array.Clear(_fxB, 0, _fxB.Length);
        Array.Clear(_fxA, 0, _fxA.Length);
        _fxClipX1 = Math.Clamp(origin, 0.0, bw);

        double H = TrackHeight;
        EffortRgb waveTint = GeminiWaveTint;
        const double waveOpacity = GeminiWaveOpacity;

        // ---- Column + pixel radiation ----
        for (double x = 0; x < origin; x += FxCell)
        {
            double delta = x + FxCell * 0.5 - origin;
            double distance = Math.Abs(delta);
            double phaseA = distance / 10.0 - _waveTime * 0.0074;
            double phaseB = distance / 23.0 - _waveTime * 0.0041 + 1.7;
            double phaseC = distance / 40.0 - _waveTime * 0.0022 + 3.4;
            double sinA = Math.Max(0.0, Math.Sin(phaseA));
            double sinB = Math.Max(0.0, Math.Sin(phaseB));
            double sinC = Math.Max(0.0, Math.Sin(phaseC));
            double waveA = Math.Pow(sinA, 2.6);
            double waveB = Math.Pow(sinB, 3.2);
            double waveC = Math.Pow(sinC, 4.0);
            double crest = Math.Pow(sinA, 15.0) + Math.Pow(sinB, 18.0) * 0.78;
            double wave = Math.Min(1.0, waveA * 0.76 + waveB * 0.58 + waveC * 0.32);
            double trail = 0.38 + 0.62 * Math.Exp(-distance / Math.Max(55.0, w * 0.72));
            double pillar = Math.Pow(Math.Max(0.0, Math.Sin(x / 20.0 + _time * 0.0016)), 3.0) * 0.27;
            double columnEnergy = trail * (wave * 1.04 + pillar + crest * 0.32);

            if (columnEnergy > 0.012)
            {
                double alpha = Math.Min(0.62, columnEnergy * 0.54) * waveOpacity;
                FxAdd(x, 0, x + FxCellInner, H, waveTint.R, waveTint.G, waveTint.B, alpha);
            }

            for (double y = 0; y < H; y += FxCell)
            {
                double deltaY = y + FxCell * 0.5 - H * 0.5;
                double radial = Math.Sqrt((delta / 38.0) * (delta / 38.0) + (deltaY / 11.0) * (deltaY / 11.0));
                double halo = Math.Exp(-radial * 0.96) * 1.08;
                double verticalShape = 0.58 + 0.42 * Math.Cos((deltaY / H) * Math.PI);
                double grain = 0.72 + 0.28 * Math.Sin(x * 0.73 + y * 1.31 + _time * 0.006);
                double alpha = Math.Min(0.96, (columnEnergy * 0.88 + halo + crest * 0.19) * verticalShape * grain);
                if (alpha < 0.035) continue;

                FxAdd(x, y, x + FxCellInner, y + FxCellInner, waveTint.R, waveTint.G, waveTint.B, alpha * waveOpacity * 0.72);
            }
        }

        // ---- 16 motes streaming out of the fill edge ----
        for (int i = 0; i < 16; i++)
        {
            double travel = (_particleDistance * (0.9 + (i % 5) * 0.11) + i * 21) % Math.Max(30.0, origin + 68.0);
            double particleX = origin - travel;
            if (particleX < -36 || particleX > w + 16) continue;
            double particleY = 3.0 + ((i * 13 + Math.Sin(_time * 0.003 + i) * 4.5) % Math.Max(7.0, H - 6.0));
            double length = 14.0 + (i % 4) * 7.0 + _dragAmount * 14.0;
            double baseOpacity = 0.56 + (i % 5) * 0.095;
            double height = i % 3 == 0 ? 2.0 : 1.0;
            double opacity = Math.Min(0.98, baseOpacity * GeminiMoteOpacityScale);
            FxStreak(particleX, particleX + length, particleY, height, i, opacity);
        }

        // ---- Radial glow at the fill edge ----
        var glowStops = new[]
        {
            new FxStop(0.0, 255, 255, 255, 0.88),
            new FxStop(0.14, GeminiGlowTint.R, GeminiGlowTint.G, GeminiGlowTint.B, 0.54),
            new FxStop(0.44, GeminiGlowTint.R, GeminiGlowTint.G, GeminiGlowTint.B, 0.28),
            new FxStop(1.0, 255, 255, 255, 0.0),
        };
        FxAddRadialGlow(origin, H * 0.5, 24.0, glowStops);

        // ---- Five-row slipstream trail anchored behind the clamped knob (drag only, no runner) ----
        double knobX = KnobX(origin, w);
        DrawDragTrail(knobX - 6.0, H, _dragAmount);

        // ---- Multiply by the fill/overlay color under each pixel and emit the PBGRA bitmap ----
        for (int py = 0; py < bh; py++)
        {
            for (int px = 0; px < bw; px++)
            {
                int index = py * bw + px;
                int offset = index * 4;
                double sourceAlpha = _fxA[index];
                if (sourceAlpha <= 0.0008)
                {
                    _fxBytes[offset] = 0;
                    _fxBytes[offset + 1] = 0;
                    _fxBytes[offset + 2] = 0;
                    _fxBytes[offset + 3] = 0;
                    continue;
                }

                (double ur, double ug, double ub) = UnderColor(px + 0.5, w, origin, isTop);
                int alphaByte = ToAlpha(Math.Min(1.0, sourceAlpha * FxOpacity));
                int rByte = ToByte(_fxR[index] * FxOpacity * ur / 255.0);
                int gByte = ToByte(_fxG[index] * FxOpacity * ug / 255.0);
                int bByte = ToByte(_fxB[index] * FxOpacity * ub / 255.0);
                if (rByte > alphaByte) rByte = alphaByte;
                if (gByte > alphaByte) gByte = alphaByte;
                if (bByte > alphaByte) bByte = alphaByte;
                _fxBytes[offset] = (byte)bByte;
                _fxBytes[offset + 1] = (byte)gByte;
                _fxBytes[offset + 2] = (byte)rByte;
                _fxBytes[offset + 3] = (byte)alphaByte;
            }
        }

        _fxBitmap!.WritePixels(new Int32Rect(0, 0, bw, bh), _fxBytes, bw * 4, 0);
        dc.DrawImage(_fxBitmap, new Rect(0, TrackTop, w, TrackHeight));
    }

    private void EnsureFxBuffers(int w, int h)
    {
        if (_fxBitmap is not null && _fxW == w && _fxH == h) return;
        _fxW = w;
        _fxH = h;
        int count = w * h;
        _fxR = new double[count];
        _fxG = new double[count];
        _fxB = new double[count];
        _fxA = new double[count];
        _fxBytes = new byte[count * 4];
        _fxBitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Pbgra32, null);
    }

    private void FxStreak(double start, double end, double y, double height, int colorIndex, double opacity)
    {
        EffortRgb color = colorIndex % 2 == 0 ? GeminiTrail0 : GeminiTrail1;
        EffortRgb tip = GeminiMoteTip;
        var stops = new[]
        {
            new FxStop(0.0, color.R, color.G, color.B, 0.0),
            new FxStop(0.65, color.R, color.G, color.B, opacity * 0.65),
            new FxStop(0.94, color.R, color.G, color.B, opacity),
            new FxStop(1.0, tip.R, tip.G, tip.B, opacity),
        };
        FxAddGradient(start, y, end, y + height, stops);
    }

    private void DrawDragTrail(double head, double height, double amount)
    {
        if (amount <= 0 || head <= 0) return;
        double clamped = Math.Clamp(amount, 0.0, 1.0);
        double opacity = Math.Sqrt(clamped);
        double length = 34.0 + clamped * 68.0;
        double[] rows = { 0.53, 0.36, 0.73, 0.25, 0.62 };
        for (int i = 0; i < rows.Length; i++)
        {
            double drift = i == 0 ? 0.0 : (_particleDistance * (0.85 + i * 0.14) + i * 13) % 40.0;
            double end = head - drift;
            if (end <= 0) continue;
            double start = end - length * (1.0 - i * 0.11);
            double h = i == 0 ? 3.0 : 2.0;
            double op = opacity * (i == 0 ? 0.98 : 0.86);
            FxStreak(start, end, height * rows[i], h, i, op);
        }
    }


    // ---- FX raster primitives (source-over accumulation into premultiplied buffers) ----

    private void FxAdd(double x0, double y0, double x1, double y1, double r255, double g255, double b255, double alpha)
    {
        if (alpha <= 0) return;
        double rx0 = Math.Max(0.0, x0);
        double rx1 = Math.Min(_fxClipX1, Math.Min(x1, _fxW));
        double ry0 = Math.Max(0.0, y0);
        double ry1 = Math.Min(_fxH, y1);
        if (rx1 <= rx0 || ry1 <= ry0) return;

        double sr = Math.Clamp(r255, 0.0, 255.0) / 255.0 * alpha;
        double sg = Math.Clamp(g255, 0.0, 255.0) / 255.0 * alpha;
        double sb = Math.Clamp(b255, 0.0, 255.0) / 255.0 * alpha;
        int ix0 = Math.Max(0, (int)Math.Floor(rx0));
        int ix1 = Math.Min(_fxW, (int)Math.Ceiling(rx1));
        int iy0 = Math.Max(0, (int)Math.Floor(ry0));
        int iy1 = Math.Min(_fxH, (int)Math.Ceiling(ry1));

        for (int py = iy0; py < iy1; py++)
        {
            double covY = Math.Min(ry1, py + 1.0) - Math.Max(ry0, py);
            if (covY <= 0) continue;
            for (int px = ix0; px < ix1; px++)
            {
                double covX = Math.Min(rx1, px + 1.0) - Math.Max(rx0, px);
                if (covX <= 0) continue;
                double cov = covX * covY;
                double sa = alpha * cov;
                int index = py * _fxW + px;
                double inv = 1.0 - sa;
                _fxR[index] = sr * cov + _fxR[index] * inv;
                _fxG[index] = sg * cov + _fxG[index] * inv;
                _fxB[index] = sb * cov + _fxB[index] * inv;
                _fxA[index] = sa + _fxA[index] * inv;
            }
        }
    }

    private void FxAddGradient(double x0, double y0, double x1, double y1, FxStop[] stops)
    {
        if (x1 <= x0 || y1 <= y0) return;
        double rx0 = Math.Max(0.0, x0);
        double rx1 = Math.Min(_fxClipX1, Math.Min(x1, _fxW));
        double ry0 = Math.Max(0.0, y0);
        double ry1 = Math.Min(_fxH, y1);
        if (rx1 <= rx0 || ry1 <= ry0) return;

        int ix0 = Math.Max(0, (int)Math.Floor(rx0));
        int ix1 = Math.Min(_fxW, (int)Math.Ceiling(rx1));
        int iy0 = Math.Max(0, (int)Math.Floor(ry0));
        int iy1 = Math.Min(_fxH, (int)Math.Ceiling(ry1));
        double span = x1 - x0;

        for (int py = iy0; py < iy1; py++)
        {
            double covY = Math.Min(ry1, py + 1.0) - Math.Max(ry0, py);
            if (covY <= 0) continue;
            for (int px = ix0; px < ix1; px++)
            {
                double covX = Math.Min(rx1, px + 1.0) - Math.Max(rx0, px);
                if (covX <= 0) continue;
                double cov = covX * covY;
                double pos = Math.Clamp(((px + 0.5) - x0) / span, 0.0, 1.0);
                FxSampleStops(stops, pos, out double pr, out double pg, out double pb, out double pa);
                double sa = pa * cov;
                int index = py * _fxW + px;
                double inv = 1.0 - sa;
                _fxR[index] = pr * cov + _fxR[index] * inv;
                _fxG[index] = pg * cov + _fxG[index] * inv;
                _fxB[index] = pb * cov + _fxB[index] * inv;
                _fxA[index] = sa + _fxA[index] * inv;
            }
        }
    }

    private void FxAddRadialGlow(double cx, double cy, double radius, FxStop[] stops)
    {
        double xmin = Math.Max(0.0, cx - radius - 2.0);
        double xmax = Math.Min(_fxW, Math.Min(cx + radius + 2.0, _fxClipX1));
        if (xmax <= xmin) return;
        int ix0 = Math.Max(0, (int)Math.Floor(xmin));
        int ix1 = Math.Min(_fxW, (int)Math.Ceiling(xmax));

        for (int px = ix0; px < ix1; px++)
        {
            double covX = Math.Min(xmax, px + 1.0) - Math.Max(xmin, px);
            if (covX <= 0) continue;
            for (int py = 0; py < _fxH; py++)
            {
                double dx = px + 0.5 - cx;
                double dy = py + 0.5 - cy;
                double distance = Math.Sqrt(dx * dx + dy * dy);
                double t = distance / radius;
                if (t >= 1.0) continue;
                FxSampleStops(stops, t, out double pr, out double pg, out double pb, out double pa);
                if (pa <= 0) continue;
                double sa = pa * covX;
                int index = py * _fxW + px;
                double inv = 1.0 - sa;
                _fxR[index] = pr * covX + _fxR[index] * inv;
                _fxG[index] = pg * covX + _fxG[index] * inv;
                _fxB[index] = pb * covX + _fxB[index] * inv;
                _fxA[index] = sa + _fxA[index] * inv;
            }
        }
    }

    private static void FxSampleStops(FxStop[] stops, double pos, out double pr, out double pg, out double pb, out double pa)
    {
        pr = 0;
        pg = 0;
        pb = 0;
        pa = 0;
        if (stops.Length == 0) return;

        int upper = stops.Length - 1;
        for (int i = 0; i < stops.Length; i++)
        {
            if (pos <= stops[i].Offset)
            {
                upper = i;
                break;
            }
        }

        if (upper == 0)
        {
            FxStop s = stops[0];
            pa = s.Alpha;
            pr = s.R / 255.0 * pa;
            pg = s.G / 255.0 * pa;
            pb = s.B / 255.0 * pa;
            return;
        }

        FxStop a = stops[upper - 1];
        FxStop b = stops[upper];
        double span = b.Offset - a.Offset;
        double u = span <= 1e-9 ? 0.0 : Math.Clamp((pos - a.Offset) / span, 0.0, 1.0);
        double a0 = a.Alpha;
        double a1 = b.Alpha;
        pa = a0 + (a1 - a0) * u;
        pr = a.R / 255.0 * a0 + (b.R / 255.0 * a1 - a.R / 255.0 * a0) * u;
        pg = a.G / 255.0 * a0 + (b.G / 255.0 * a1 - a.G / 255.0 * a0) * u;
        pb = a.B / 255.0 * a0 + (b.B / 255.0 * a1 - a.B / 255.0 * a0) * u;
    }

    /// <summary>Color under the FX layer at track-local x (background or fill, then light overlay).</summary>
    private (double R, double G, double B) UnderColor(double x, double w, double origin, bool isTop)
    {
        double r;
        double g;
        double b;
        if (origin > 0.35 && x <= origin + 0.001)
        {
            EffortRgb fill = SampleStops(isTop ? GeminiPeakStops : GeminiFillStops, Math.Clamp(x / origin, 0.0, 1.0));
            r = fill.R;
            g = fill.G;
            b = fill.B;
        }
        else
        {
            r = GeminiBackground.R;
            g = GeminiBackground.G;
            b = GeminiBackground.B;
        }

        double t = w > 0.001 ? Math.Clamp(x / w, 0.0, 1.0) : 0.0;
        if (t < 0.34)
        {
            double whiteAlpha = GeminiOverlayWhiteAlpha * (1.0 - t / 0.34);
            if (whiteAlpha > 0)
            {
                r += (255.0 - r) * whiteAlpha;
                g += (255.0 - g) * whiteAlpha;
                b += (255.0 - b) * whiteAlpha;
            }
        }
        else
        {
            double endAlpha = GeminiOverlayEndAlpha * ((t - 0.34) / 0.66);
            if (endAlpha > 0)
            {
                r += (GeminiOverlayEnd.R - r) * endAlpha;
                g += (GeminiOverlayEnd.G - g) * endAlpha;
                b += (GeminiOverlayEnd.B - b) * endAlpha;
            }
        }
        return (r, g, b);
    }

    private static EffortRgb SampleStops(IReadOnlyList<EffortStop> stops, double t)
    {
        if (stops.Count == 0) return default;
        if (t <= stops[0].Offset) return stops[0].Color;
        for (int i = 1; i < stops.Count; i++)
        {
            if (t <= stops[i].Offset)
            {
                EffortStop a = stops[i - 1];
                EffortStop b = stops[i];
                double span = b.Offset - a.Offset;
                double u = span <= 1e-9 ? 0.0 : Math.Clamp((t - a.Offset) / span, 0.0, 1.0);
                return new EffortRgb(
                    (byte)Math.Round(a.Color.R + (b.Color.R - a.Color.R) * u),
                    (byte)Math.Round(a.Color.G + (b.Color.G - a.Color.G) * u),
                    (byte)Math.Round(a.Color.B + (b.Color.B - a.Color.B) * u));
            }
        }
        return stops[^1].Color;
    }


    // =====================================================================
    // Hot-tip flare: the reference light theme draws the flare group with `mix-blend-mode: screen`
    // (plus blur(2px)), so its accent parts lighten the track instead of darkening it. We rasterize
    // the group (radial + beams + beam-shadow bloom) into a bitmap and composite it with screen
    // math against the fill/radiation under-color; it is drawn by the FlareLayer child above the
    // track FX and below the white knob. Rendered at 1 bitmap pixel per DIP and upscaled smoothly.
    // =====================================================================

    private void DrawFlareFx(DrawingContext dc)
    {
        double w = ActualWidth;
        if (double.IsNaN(w) || w <= 1 || !CanInteract) return;
        int count = _options.Length;
        double display = CurrentDisplay();
        double progress = Math.Clamp(display / (count - 1), 0.0, 1.0);
        double origin = progress * w;
        if (origin <= 0.5) return;

        int bw = Math.Max(1, (int)Math.Ceiling(w));
        int bh = Math.Max(1, (int)Math.Round(TrackHeight));
        EnsureFlareBuffers(bw, bh);
        Array.Clear(_flR, 0, _flR.Length);
        Array.Clear(_flG, 0, _flG.Length);
        Array.Clear(_flB, 0, _flB.Length);
        Array.Clear(_flA, 0, _flA.Length);

        EffortRgb accent = GeminiAccent;
        bool isTop = SelectedIndexFor() == count - 1;
        double cy = TrackHeight * 0.5;
        double halfH = TrackHeight * 0.5;

        // 1) Radial hot tip: CSS `radial-gradient(ellipse at 100% 50%, ...)` in a 78x46 box whose
        //    right edge sits on the fill edge; farthest-corner sizing -> rx = 78*sqrt(2), ry = 23*sqrt(2).
        Color c13 = Mix(accent.ToColor(), Colors.White, 0.70);
        FxStop[] radialStops =
        {
            new FxStop(0.00, 255, 255, 255, 0.98),
            new FxStop(0.05, 255, 255, 255, 0.98),
            new FxStop(0.13, c13.R, c13.G, c13.B, 1.0),
            new FxStop(0.31, accent.R, accent.G, accent.B, 0.48),
            new FxStop(0.53, accent.R, accent.G, accent.B, 0.16),
            new FxStop(0.75, accent.R, accent.G, accent.B, 0.0),
        };
        const double flareRx = 110.31;
        const double flareRy = 32.53;
        int rx0 = Math.Max(0, (int)Math.Floor(origin - 78.0));
        int rx1 = Math.Min(bw, (int)Math.Ceiling(origin));
        for (int px = rx0; px < rx1; px++)
        {
            double dx = (px + 0.5) - origin;
            for (int py = 0; py < bh; py++)
            {
                double dy = (py + 0.5) - cy;
                if (Math.Abs(dy) > halfH) continue;
                double t = Math.Sqrt((dx / flareRx) * (dx / flareRx) + (dy / flareRy) * (dy / flareRy));
                if (t >= 0.75) continue;
                FxSampleStops(radialStops, t, out double pr, out double pg, out double pb, out double pa);
                if (pa > 0) FlareBlend(px, py, pr, pg, pb, pa);
            }
        }

        // 2) Soft accent bloom approximating the beams' `box-shadow: 0 0 7px accent` glows. Screen
        //    blending over the light background only lightens it faintly; over the fill it warms
        //    the area around the hot tip.
        int bx0 = Math.Max(0, (int)Math.Floor(origin - 40.0));
        int bx1 = Math.Min(bw, (int)Math.Ceiling(origin + 40.0));
        for (int px = bx0; px < bx1; px++)
        {
            double dx = (px + 0.5) - origin;
            double dxH = dx / 30.0;
            double dxV = dx / 6.0;
            for (int py = 0; py < bh; py++)
            {
                double dy = (py + 0.5) - cy;
                double aH = 0.40 * Math.Exp(-dxH * dxH - (dy / 8.0) * (dy / 8.0));
                double aV = 0.30 * Math.Exp(-dxV * dxV - (dy / 15.0) * (dy / 15.0));
                double a = Math.Min(0.65, aH + aV);
                if (a < 0.008) continue;
                FlareBlend(px, py, accent.R / 255.0 * a, accent.G / 255.0 * a, accent.B / 255.0 * a, a);
            }
        }

        // 3) Horizontal beam (::before): 52x1 centered on the fill edge, five evenly spaced stops.
        FxStop[] beamHStops =
        {
            new FxStop(0.00, accent.R, accent.G, accent.B, 0.0),
            new FxStop(0.25, accent.R, accent.G, accent.B, 0.34),
            new FxStop(0.50, 255, 255, 255, 1.0),
            new FxStop(0.75, accent.R, accent.G, accent.B, 0.58),
            new FxStop(1.00, accent.R, accent.G, accent.B, 0.0),
        };
        AddFlareBeamH(origin - 26.0, origin + 26.0, cy - 0.5, cy + 0.5, beamHStops);

        // 4) Vertical beam (::after): 1x20 centered on the fill edge.
        FxStop[] beamVStops =
        {
            new FxStop(0.00, 255, 255, 255, 0.0),
            new FxStop(0.50, 255, 255, 255, 0.94),
            new FxStop(1.00, 255, 255, 255, 0.0),
        };
        AddFlareBeamV(origin - 0.5, origin + 0.5, cy - 10.0, cy + 10.0, beamVStops);

        // Screen composite. For a flare pixel with premultiplied color S (0..255) and alpha a over
        // under-color B, CSS `mix-blend-mode: screen` with opacity gives C = B + S*(1 - B/255).
        // We emit premultiplied P = a*B + S*(1 - B/255), A = a so ordinary alpha blending over the
        // same B reproduces C exactly. The track's radiation layer (multiply) is folded into B.
        bool fxReady = _fxR.Length == bw * bh && _fxA.Length == bw * bh;
        for (int py = 0; py < bh; py++)
        {
            for (int px = 0; px < bw; px++)
            {
                int index = py * bw + px;
                int offset = index * 4;
                double a = Math.Min(1.0, _flA[index]);
                if (a <= 0.002)
                {
                    _flBytes[offset] = 0;
                    _flBytes[offset + 1] = 0;
                    _flBytes[offset + 2] = 0;
                    _flBytes[offset + 3] = 0;
                    continue;
                }

                (double br, double bg, double bb) = UnderColor(px + 0.5, w, origin, isTop);
                if (fxReady)
                {
                    double radA = _fxA[index];
                    if (radA > 0)
                    {
                        double fr = 1.0 - FxOpacity * radA + FxOpacity * _fxR[index] / 255.0;
                        double fg = 1.0 - FxOpacity * radA + FxOpacity * _fxG[index] / 255.0;
                        double fb = 1.0 - FxOpacity * radA + FxOpacity * _fxB[index] / 255.0;
                        br *= fr;
                        bg *= fg;
                        bb *= fb;
                    }
                }

                double pr = a * br + _flR[index] * (1.0 - br / 255.0);
                double pg = a * bg + _flG[index] * (1.0 - bg / 255.0);
                double pb = a * bb + _flB[index] * (1.0 - bb / 255.0);
                double lim = a * 255.0;
                _flBytes[offset] = ToByte(Math.Min(pb, lim) / 255.0);
                _flBytes[offset + 1] = ToByte(Math.Min(pg, lim) / 255.0);
                _flBytes[offset + 2] = ToByte(Math.Min(pr, lim) / 255.0);
                _flBytes[offset + 3] = ToAlpha(a);
            }
        }

        _flBitmap!.WritePixels(new Int32Rect(0, 0, bw, bh), _flBytes, bw * 4, 0);
        dc.PushClip(new RectangleGeometry(new Rect(0, TrackTop, w, TrackHeight), TrackRadius, TrackRadius));
        dc.DrawImage(_flBitmap, new Rect(0, TrackTop, w, TrackHeight));
        dc.Pop();
    }

    private void EnsureFlareBuffers(int w, int h)
    {
        if (_flBitmap is not null && _flW == w && _flH == h) return;
        _flW = w;
        _flH = h;
        int count = w * h;
        _flR = new double[count];
        _flG = new double[count];
        _flB = new double[count];
        _flA = new double[count];
        _flBytes = new byte[count * 4];
        _flBitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Pbgra32, null);
    }

    /// <summary>Source-over adds one premultiplied sample (color in 0..255 units) to the flare group buffer.</summary>
    private void FlareBlend(int px, int py, double pr, double pg, double pb, double pa)
    {
        if (pa <= 0) return;
        int index = py * _flW + px;
        double inv = 1.0 - pa;
        _flR[index] = pr + _flR[index] * inv;
        _flG[index] = pg + _flG[index] * inv;
        _flB[index] = pb + _flB[index] * inv;
        _flA[index] = pa + _flA[index] * inv;
    }

    private void AddFlareBeamH(double x0, double x1, double y0, double y1, FxStop[] stops)
    {
        double span = x1 - x0;
        if (span <= 0) return;
        int ix0 = Math.Max(0, (int)Math.Floor(x0));
        int ix1 = Math.Min(_flW, (int)Math.Ceiling(x1));
        int iy0 = Math.Max(0, (int)Math.Floor(y0));
        int iy1 = Math.Min(_flH, (int)Math.Ceiling(y1));
        for (int py = iy0; py < iy1; py++)
        {
            double covY = Math.Min(y1, py + 1.0) - Math.Max(y0, py);
            if (covY <= 0) continue;
            for (int px = ix0; px < ix1; px++)
            {
                double covX = Math.Min(x1, px + 1.0) - Math.Max(x0, px);
                if (covX <= 0) continue;
                double pos = Math.Clamp((px + 0.5 - x0) / span, 0.0, 1.0);
                FxSampleStops(stops, pos, out double pr, out double pg, out double pb, out double pa);
                if (pa <= 0) continue;
                double cov = covX * covY;
                FlareBlend(px, py, pr * cov, pg * cov, pb * cov, pa * cov);
            }
        }
    }

    private void AddFlareBeamV(double x0, double x1, double y0, double y1, FxStop[] stops)
    {
        double span = y1 - y0;
        if (span <= 0) return;
        int ix0 = Math.Max(0, (int)Math.Floor(x0));
        int ix1 = Math.Min(_flW, (int)Math.Ceiling(x1));
        int iy0 = Math.Max(0, (int)Math.Floor(y0));
        int iy1 = Math.Min(_flH, (int)Math.Ceiling(y1));
        for (int py = iy0; py < iy1; py++)
        {
            double covY = Math.Min(y1, py + 1.0) - Math.Max(y0, py);
            if (covY <= 0) continue;
            double pos = Math.Clamp((py + 0.5 - y0) / span, 0.0, 1.0);
            FxSampleStops(stops, pos, out double pr, out double pg, out double pb, out double pa);
            if (pa <= 0) continue;
            for (int px = ix0; px < ix1; px++)
            {
                double covX = Math.Min(x1, px + 1.0) - Math.Max(x0, px);
                if (covX <= 0) continue;
                double cov = covX * covY;
                FlareBlend(px, py, pr * cov, pg * cov, pb * cov, pa * cov);
            }
        }
    }

    private static Color Mix(Color from, Color to, double amountOfTo)
    {
        double t = Math.Clamp(amountOfTo, 0.0, 1.0);
        return Color.FromArgb(
            from.A,
            (byte)Math.Round(from.R + (to.R - from.R) * t),
            (byte)Math.Round(from.G + (to.G - from.G) * t),
            (byte)Math.Round(from.B + (to.B - from.B) * t));
    }

    // =====================================================================
    // White circular knob (drawn by the KnobLayer child above the flare and track FX)
    // =====================================================================

    private void DrawKnob(DrawingContext dc)
    {
        double w = ActualWidth;
        if (double.IsNaN(w) || w <= 1 || !CanInteract) return;

        int count = _options.Length;
        double display = CurrentDisplay();
        double progress = Math.Clamp(display / (count - 1), 0.0, 1.0);
        double x = KnobX(progress * w, w);
        double y = KnobCenterY;
        double r = KnobRadius;
        bool strong = IsTopNow() || _dragging;

        // CSS box-shadow layers, bottom-up: drop shadow, outer glow, ring.
        DrawKnobDropShadow(dc, x, y);
        if (strong)
        {
            DrawKnobGlow(dc, x, y, GeminiAccent.ToColor(), 0.42, 18.0);
            DrawKnobRing(dc, x, y, r + 3.0, GeminiAccent.ToColor(), 0.18);
        }
        else
        {
            DrawKnobGlow(dc, x, y, KnobGlowColor, 0.30, 13.0);
            DrawKnobRing(dc, x, y, r + 2.0, KnobRingColor, 0.09);
        }

        // Keyboard focus ring (:focus-visible -> 0 0 0 3px accent 20%).
        if (IsKeyboardFocused && !_dragging)
        {
            DrawKnobRing(dc, x, y, r + 3.0, GeminiAccent.ToColor(), 0.20);
        }

        dc.DrawEllipse(KnobFillBrush, KnobBorderPen, new Point(x, y), r, r);
    }

    /// <summary>Approximates <c>0 3px 8px rgba(39,77,119,.18)</c> with a soft radial ellipse.</summary>
    private static void DrawKnobDropShadow(DrawingContext dc, double x, double y)
    {
        var brush = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            GradientStops = new GradientStopCollection
            {
                new GradientStop(Color.FromArgb(ToAlpha(0.20), KnobDropColor.R, KnobDropColor.G, KnobDropColor.B), 0.0),
                new GradientStop(Color.FromArgb(ToAlpha(0.18), KnobDropColor.R, KnobDropColor.G, KnobDropColor.B), 0.66),
                new GradientStop(Color.FromArgb(ToAlpha(0.07), KnobDropColor.R, KnobDropColor.G, KnobDropColor.B), 0.84),
                new GradientStop(Color.FromArgb(0, KnobDropColor.R, KnobDropColor.G, KnobDropColor.B), 1.0),
            },
        };
        brush.Freeze();
        double outer = KnobRadius + 9.0;
        dc.DrawEllipse(brush, null, new Point(x, y + 3.0), outer, outer);
    }

    /// <summary>Approximates <c>0 0 Npx color</c> with a soft radial glow around the knob body.</summary>
    private static void DrawKnobGlow(DrawingContext dc, double x, double y, Color color, double alpha, double extent)
    {
        var brush = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            GradientStops = new GradientStopCollection
            {
                new GradientStop(Color.FromArgb(ToAlpha(alpha), color.R, color.G, color.B), 0.0),
                new GradientStop(Color.FromArgb(ToAlpha(alpha), color.R, color.G, color.B), 0.52),
                new GradientStop(Color.FromArgb(ToAlpha(alpha * 0.52), color.R, color.G, color.B), 0.72),
                new GradientStop(Color.FromArgb(ToAlpha(alpha * 0.18), color.R, color.G, color.B), 0.88),
                new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 1.0),
            },
        };
        brush.Freeze();
        double radius = KnobRadius + extent;
        dc.DrawEllipse(brush, null, new Point(x, y), radius, radius);
    }

    private static void DrawKnobRing(DrawingContext dc, double x, double y, double radius, Color color, double alpha)
    {
        var brush = Freeze(new SolidColorBrush(Color.FromArgb(ToAlpha(alpha), color.R, color.G, color.B)));
        dc.DrawEllipse(brush, null, new Point(x, y), radius, radius);
    }


    // =====================================================================
    // State helpers
    // =====================================================================

    private bool CanInteract => _enabled && _options.Length >= 2;

    private static string BuildAutomationName(string label) => $"思考等级：{label}";

    private static bool OptionsEqual(EffortOption[] a, EffortOption[] b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (!string.Equals(a[i].Key, b[i].Key, StringComparison.Ordinal)) return false;
            if (!string.Equals(a[i].Label, b[i].Label, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static Brush BuildStopsBrush(IReadOnlyList<EffortStop> stops)
    {
        var collection = new GradientStopCollection(stops.Count);
        for (int i = 0; i < stops.Count; i++)
        {
            collection.Add(new GradientStop(stops[i].Color.ToColor(), stops[i].Offset));
        }
        return Freeze(new LinearGradientBrush(collection, new Point(0, 0), new Point(1, 0)));
    }

    private int RoundToIndex(double value) => (int)Math.Floor(value + 0.5);

    private static double KnobX(double origin, double trackWidth)
    {
        if (trackWidth <= KnobMargin * 2) return trackWidth * 0.5;
        return Math.Clamp(origin, KnobMargin, trackWidth - KnobMargin);
    }

    private double CurrentDisplay()
    {
        if (_dragging) return _display;
        if (_snap is { } snap) return EvalSnap(snap, _clock.Elapsed.TotalMilliseconds);
        return _display;
    }

    /// <summary>
    /// The "selected" level: ticks, the name, data-top and the knob's strong shadow follow the
    /// committed index (reference: <c>selectedIndex = effortIndex(effort)</c>), while the fill,
    /// knob position and radiation follow the preview / snap display value. While dragging the
    /// reference updates the previewed effort to the nearest level, so the label and selected tick
    /// follow the snapped preview and only commit on release.
    /// </summary>
    private int SelectedIndexFor()
    {
        int count = _options.Length;
        if (count < 2) return 0;
        if (_dragging) return Math.Clamp(RoundToIndex(Math.Clamp(_display, 0.0, count - 1)), 0, count - 1);
        return Math.Clamp(_committedIndex, 0, count - 1);
    }

    /// <summary>The label for the currently selected (or drag-previewed) level.</summary>
    private string CurrentLabel()
    {
        if (!_enabled || _options.Length < 2) return _label;
        int index = SelectedIndexFor();
        string label = _options[index].Label;
        return string.IsNullOrWhiteSpace(label) ? _options[index].Key : label;
    }

    /// <summary>Updates the status label / automation name to match the current selection preview.</summary>
    private void SyncLabelToSelection()
    {
        string label = CurrentLabel();
        if (string.Equals(_nameBlock.Text, label, StringComparison.Ordinal)) return;
        _nameBlock.Text = label;
        AutomationProperties.SetName(this, BuildAutomationName(label));
    }

    private bool IsTopNow()
    {
        if (!_enabled || _options.Length < 2) return false;
        return SelectedIndexFor() == _options.Length - 1;
    }

    private static double EvalSnap(SnapState snap, double nowMs)
    {
        double progress = snap.Duration <= 0 ? 1.0 : Math.Clamp((nowMs - snap.Start) / snap.Duration, 0.0, 1.0);
        return snap.From + (snap.To - snap.From) * SnapEase(progress);
    }

    /// <summary>Cubic-bezier(.22, 1, .36, 1) easing used by the 190 ms commit snap.</summary>
    private static double SnapEase(double progress)
    {
        if (progress <= 0) return 0.0;
        if (progress >= 1) return 1.0;
        const double x1 = 0.22, y1 = 1.0, x2 = 0.36, y2 = 1.0;
        double lo = 0.0;
        double hi = 1.0;
        for (int i = 0; i < 24; i++)
        {
            double mid = (lo + hi) * 0.5;
            if (CubicBezier(mid, x1, x2) < progress) lo = mid;
            else hi = mid;
        }
        return CubicBezier((lo + hi) * 0.5, y1, y2);
    }

    private static double CubicBezier(double t, double p1, double p2)
    {
        double u = 1.0 - t;
        return 3.0 * u * u * t * p1 + 3.0 * u * t * t * p2 + t * t * t;
    }

    private void StartSnap(double from, int to)
    {
        if (_options.Length < 2)
        {
            _snap = null;
            _display = 0;
            return;
        }
        to = Math.Clamp(to, 0, _options.Length - 1);
        if (Math.Abs(from - to) < 0.0005 || _reducedMotion || !IsLoaded || !IsVisible)
        {
            _snap = null;
            _display = to;
            return;
        }
        _display = from;
        UpdateLoopAttachment();
        if (!_loopAttached)
        {
            _snap = null;
            _display = to;
            return;
        }
        _snap = new SnapState(from, to, _clock.Elapsed.TotalMilliseconds, SnapDurationMs);
    }

    private void InvalidateEverything()
    {
        InvalidateVisual();
        _flareLayer.InvalidateVisual();
        _knobLayer.InvalidateVisual();
    }

    // =====================================================================
    // Animation loop
    // =====================================================================

    private bool ShouldAnimate => _enabled && _options.Length >= 2 && IsLoaded && IsVisible && !_reducedMotion;

    private void UpdateLoopAttachment()
    {
        bool want = ShouldAnimate;
        if (want == _loopAttached) return;
        if (want)
        {
            _clock.Start();
            _lastFrameMs = _clock.Elapsed.TotalMilliseconds;
            CompositionTarget.Rendering += OnRendering;
            _loopAttached = true;
        }
        else
        {
            _loopAttached = false;
            CompositionTarget.Rendering -= OnRendering;
            _clock.Stop();
        }
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (!_loopAttached) return;
        double now = _clock.Elapsed.TotalMilliseconds;
        double dt = now - _lastFrameMs;
        if (dt < 0) dt = 0;
        if (dt > MaxFrameStepMs) dt = MaxFrameStepMs;
        _lastFrameMs = now;

        if (_snap is { } snap)
        {
            if (snap.Duration <= 0 || now - snap.Start >= snap.Duration)
            {
                _display = snap.To;
                _snap = null;
            }
        }

        if (dt > 0) Advance(dt);
        InvalidateEverything();
    }

    private void Advance(double elapsed)
    {
        bool dragging = _dragging;

        // Reference loop: dragAmount ramps up in 75 ms and decays in 220 ms.
        double change = dragging ? elapsed / 75.0 : -elapsed / 220.0;
        double nextDrag = Math.Clamp(_dragAmount + change, 0.0, 1.0);
        double average = (_dragAmount + nextDrag) * 0.5;
        _dragAmount = nextDrag;

        _time += elapsed;
        _waveTime += elapsed * (1.16 + 2.0 * average);
        _particleDistance += elapsed * (0.092 + 0.12 * average);

        if (IsTopNow())
        {
            _topElapsed += elapsed;
            if (_topElapsed >= TopBreathePeriodMs) _topElapsed %= TopBreathePeriodMs;
        }
        else
        {
            _topElapsed = 0;
        }
    }

    private void OnLoadedHandler(object sender, RoutedEventArgs e)
    {
        _reducedMotion = !SystemParameters.ClientAreaAnimation;
        SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
        SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
        if (_reducedMotion)
        {
            _dragAmount = 0;
            _topElapsed = 0;
        }
        UpdateLoopAttachment();
        InvalidateEverything();
    }

    private void OnUnloadedHandler(object sender, RoutedEventArgs e)
    {
        SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
        if (_dragging)
        {
            _dragging = false;
            if (IsMouseCaptured) ReleaseMouseCapture();
        }
        _snap = null;
        _display = _committedIndex;
        SyncLabelToSelection();
        UpdateLoopAttachment();
        InvalidateEverything();
    }

    private void OnIsVisibleChangedHandler(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible && _dragging)
        {
            _dragging = false;
            if (IsMouseCaptured) ReleaseMouseCapture();
            _snap = null;
            _display = _committedIndex;
            SyncLabelToSelection();
        }
        UpdateLoopAttachment();
        InvalidateEverything();
    }

    private void OnSystemParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SystemParameters.ClientAreaAnimation)) return;
        bool reduced = !SystemParameters.ClientAreaAnimation;
        if (reduced == _reducedMotion) return;
        _reducedMotion = reduced;
        if (reduced)
        {
            _dragAmount = 0;
            _topElapsed = 0;
            if (_snap is { } snap)
            {
                _display = snap.To;
                _snap = null;
            }
        }
        UpdateLoopAttachment();
        InvalidateEverything();
    }

    // =====================================================================
    // Pointer interaction
    // =====================================================================

    private double RawFromX(double x)
    {
        int count = _options.Length;
        double w = ActualWidth;
        if (w <= 0.001 || count < 2) return CurrentDisplay();
        return Math.Clamp(x / w * (count - 1), 0.0, count - 1);
    }

    /// <inheritdoc />
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (!CanInteract) return;
        Point position = e.GetPosition(this);
        if (position.X < 0 || position.X > ActualWidth || position.Y < 0 || position.Y > HitBottom)
        {
            // Label area: leave the click for the parent (outside-click handling), never change the value.
            return;
        }
        BeginDrag(position.X);
        Focus();
        e.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_dragging) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _display = RawFromX(e.GetPosition(this).X);
            EndDragCommit();
            return;
        }
        _display = RawFromX(e.GetPosition(this).X);
        SyncLabelToSelection();
        InvalidateEverything();
        e.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!_dragging) return;
        _display = RawFromX(e.GetPosition(this).X);
        EndDragCommit();
        e.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (!_dragging) return;
        // Capture lost mid-drag (popup dismissed, window deactivated, another capture): roll back, never raise.
        _dragging = false;
        _snap = null;
        _display = _committedIndex;
        SyncLabelToSelection();
        UpdateLoopAttachment();
        InvalidateEverything();
    }

    private void BeginDrag(double x)
    {
        _snap = null;
        _dragging = true;
        _display = RawFromX(x);
        SyncLabelToSelection();
        if (!IsMouseCaptured) CaptureMouse();
        UpdateLoopAttachment();
        InvalidateEverything();
    }

    private void EndDragCommit()
    {
        if (!_dragging) return;
        double raw = Math.Clamp(_display, 0.0, _options.Length - 1);
        int target = Math.Clamp(RoundToIndex(raw), 0, _options.Length - 1);

        _dragging = false;
        if (IsMouseCaptured) ReleaseMouseCapture(); // LostMouseCapture sees _dragging == false and ignores
        _committedIndex = target;
        SyncLabelToSelection();
        StartSnap(raw, target);
        InvalidateEverything();

        if (target >= 0 && target < _options.Length)
        {
            EffortChosen?.Invoke(_options[target].Key);
        }
    }

    private void CancelDrag()
    {
        if (!_dragging) return;
        _dragging = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
        SyncLabelToSelection();
    }

    // =====================================================================
    // Keyboard interaction (PreviewKeyDown; Escape is intentionally NOT handled here)
    // =====================================================================

    /// <inheritdoc />
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled || !CanInteract) return;

        int? target = KeyTarget(e.Key);
        if (target is null) return;

        e.Handled = true;
        CommitToIndex(target.Value);
    }

    private int? KeyTarget(Key key)
    {
        int count = _options.Length;
        if (count < 2) return null;

        int current;
        if (_dragging) current = RoundToIndex(Math.Clamp(_display, 0.0, count - 1));
        else if (_snap is { } snap) current = snap.To;
        else current = _committedIndex;
        current = Math.Clamp(current, 0, count - 1);

        switch (key)
        {
            case Key.Left:
            case Key.Down:
            case Key.PageDown:
                return Math.Max(0, current - 1);
            case Key.Right:
            case Key.Up:
            case Key.PageUp:
                return Math.Min(count - 1, current + 1);
            case Key.Home:
                return 0;
            case Key.End:
                return count - 1;
            default:
                return null;
        }
    }

    private void CommitToIndex(int index)
    {
        if (!CanInteract) return;
        int count = _options.Length;
        index = Math.Clamp(index, 0, count - 1);

        bool keepSnap = false;
        double from;
        if (_dragging)
        {
            from = Math.Clamp(_display, 0.0, count - 1);
            _dragging = false;
            if (IsMouseCaptured) ReleaseMouseCapture();
        }
        else if (_snap is { } existing)
        {
            double now = _clock.Elapsed.TotalMilliseconds;
            from = EvalSnap(existing, now);
            keepSnap = existing.To == index;
        }
        else
        {
            from = _display;
        }

        _committedIndex = index;
        SyncLabelToSelection();
        if (!keepSnap) StartSnap(from, index);
        InvalidateEverything();

        EffortChosen?.Invoke(_options[index].Key);
    }

    // =====================================================================
    // Small numeric / brush helpers
    // =====================================================================

    private static byte ToAlpha(double alpha) => (byte)Math.Clamp((int)Math.Round(Math.Clamp(alpha, 0.0, 1.0) * 255.0), 0, 255);

    private static byte ToByte(double value) => (byte)Math.Clamp((int)Math.Round(Math.Clamp(value, 0.0, 1.0) * 255.0), 0, 255);

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    private readonly record struct SnapState(double From, int To, double Start, double Duration);

    private readonly record struct FxStop(double Offset, byte R, byte G, byte B, double Alpha);

    /// <summary>Child visual that draws the software screen-blended hot-tip flare above the track FX.</summary>
    private sealed class FlareLayer : FrameworkElement
    {
        private readonly EffortSlider _owner;

        public FlareLayer(EffortSlider owner)
        {
            _owner = owner;
            IsHitTestVisible = false;
            Focusable = false;
            ClipToBounds = false;
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            base.OnRender(drawingContext);
            _owner.DrawFlareFx(drawingContext);
        }
    }

    /// <summary>Child visual that draws the white circular knob above the flare and track FX.</summary>
    private sealed class KnobLayer : FrameworkElement
    {
        private readonly EffortSlider _owner;

        public KnobLayer(EffortSlider owner)
        {
            _owner = owner;
            IsHitTestVisible = false;
            Focusable = false;
            ClipToBounds = false;
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            base.OnRender(drawingContext);
            _owner.DrawKnob(drawingContext);
        }
    }
}
