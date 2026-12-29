using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace FinEduApp;

/// <summary>
/// The ambient loops behind the login brand panel: drifting ASCII glyphs, twinkling stars and
/// breathing rings. All of it is decoration drawn under the brand block and the book, it only
/// ever moves opacity and a translate transform (never layout), and it leaves nothing behind when
/// Windows animations are off, so the panel then matches the static design exactly.
/// </summary>
internal sealed class BrandAmbient
{
    // Printable ASCII that reads as data and code rather than as a word.
    private const string Pool = "0123456789$%+-*/=<>#@&~^|{}[]();:.,_\\\"'?!";

    private const int Columns = 6, Rows = 3, Samples = 24, Seed = 20261220;
    private const double DesignWidth = 288, DesignHeight = 468;

    // The brand block (logo, name, description) owns the top of the panel, so a glyph path never
    // ends above ClearTop; glyphs are born between TopMargin and the bottom margin.
    private const double ClearTop = 175, TopMargin = 232, BottomMargin = 60;
    private const double MinTravel = 30, MaxTravel = 240;
    // Slow drifting decoration does not need 60 compositor frames a second; 20 fps keeps the
    // motion fluid while cutting the idle repaint cost of the login panel to a third.
    private const int AmbientFps = 20;
    // The book bobs a few DIPs over a slow cycle: enough to feel alive, never enough to distract.
    internal const double FloatAmplitude = 3.5;
    private const double FloatHalfSeconds = 3;

    private static readonly Brush Mint = Frozen(0x96, 0xE6, 0xCC);
    private static readonly Brush Soft = Frozen(0xC3, 0xE7, 0xDF);
    private static readonly Brush Warm = Frozen(0xFF, 0xD0, 0x8B);

    private readonly Canvas layer;
    private readonly FrameworkElement[] stars;
    private readonly FrameworkElement[] rings;
    private readonly FrameworkElement? floater;
    private readonly List<Glyph> glyphs = new();
    private TranslateTransform? floatOffset;
    private bool running;

    public BrandAmbient(Canvas layer, FrameworkElement[] stars, FrameworkElement[] rings, FrameworkElement? floater = null)
    {
        this.layer = layer;
        this.stars = stars;
        this.rings = rings;
        this.floater = floater;
    }

    private sealed class Glyph
    {
        public required TextBlock Text { get; init; }
        public required TranslateTransform Offset { get; init; }
        public required double Left { get; init; }
        public required double Depth { get; init; }
        public required double Travel { get; init; }
        public required double Seconds { get; init; }
        public required double Phase { get; init; }
        public required double Peak { get; init; }
    }

    /// <summary>Follow the motion setting and the panel's visibility: run, or leave nothing behind.</summary>
    public void Sync()
    {
        if (Motion.Enabled && layer.IsVisible) Start();
        else Stop();
    }

    /// <summary>Start every loop. Glyphs are built once; the clocks always restart from the same phase.</summary>
    public void Start()
    {
        if (running) return;
        running = true;
        if (glyphs.Count == 0) Build();
        Relayout();
        foreach (var glyph in glyphs)
        {
            if (glyph.Text.Parent == null) layer.Children.Add(glyph.Text);
            glyph.Offset.BeginAnimation(TranslateTransform.YProperty, Throttled(Loop(glyph.Seconds, glyph.Phase, u => -glyph.Travel * u)));
            glyph.Text.BeginAnimation(UIElement.OpacityProperty, Throttled(Loop(glyph.Seconds, glyph.Phase, u => glyph.Peak * Fade(u))));
        }
        for (var i = 0; i < stars.Length; i++) Breathe(stars[i], .34, 1.5 + i * .45, i * .37);
        for (var i = 0; i < rings.Length; i++) Breathe(rings[i], .4, 3.4 + i * 1.1, i * .5);
        StartFloat();
    }

    /// <summary>
    /// The book's own motion: a slow vertical bob that starts and ends at its resting position,
    /// so the illustration never jumps when the loops start or stop.
    /// </summary>
    private void StartFloat()
    {
        if (floater == null) return;
        if (floater.RenderTransform is not TranslateTransform { IsFrozen: false } offset)
        {
            offset = new TranslateTransform();
            floater.RenderTransform = offset;
        }
        floatOffset = offset;
        offset.BeginAnimation(TranslateTransform.YProperty, Throttled(new DoubleAnimation
        {
            From = 0,
            To = -FloatAmplitude,
            Duration = new Duration(TimeSpan.FromSeconds(FloatHalfSeconds)),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        }));
    }

    /// <summary>Detach every clock and remove the decoration; the panel returns to its static design.</summary>
    public void Stop()
    {
        running = false;
        foreach (var glyph in glyphs)
        {
            glyph.Text.BeginAnimation(UIElement.OpacityProperty, null);
            glyph.Offset.BeginAnimation(TranslateTransform.YProperty, null);
            glyph.Offset.Y = 0;
            glyph.Text.Opacity = 0;
        }
        layer.Children.Clear();
        foreach (var element in stars) Settle(element);
        foreach (var element in rings) Settle(element);
        if (floatOffset != null)
        {
            floatOffset.BeginAnimation(TranslateTransform.YProperty, null);
            floatOffset.Y = 0;
        }
    }

    /// <summary>Re-place the glyph origins for the current panel height (registration mode is taller).</summary>
    public void Relayout()
    {
        if (!running) return;
        var height = layer.ActualHeight > 0 ? layer.ActualHeight : DesignHeight;
        var span = Math.Max(0, height - TopMargin - BottomMargin);
        foreach (var glyph in glyphs)
        {
            Canvas.SetLeft(glyph.Text, glyph.Left);
            Canvas.SetTop(glyph.Text, TopMargin + glyph.Depth * span);
        }
    }

    /// <summary>
    /// Build the fleet from a fixed seed, so every launch shows the same composition: a jittered
    /// grid of glyphs, deeper rows travelling further, all of them born behind the book.
    /// </summary>
    private void Build()
    {
        var random = new Random(Seed);
        var width = layer.ActualWidth > 0 ? layer.ActualWidth : DesignWidth;
        var step = (width - 44) / (Columns - 1);
        for (var row = 0; row < Rows; row++)
        for (var column = 0; column < Columns; column++)
        {
            var index = row * Columns + column;
            var depth = (row + random.NextDouble()) / Rows;
            var origin = TopMargin + depth * (DesignHeight - TopMargin - BottomMargin);
            var travel = Math.Clamp(Math.Min(60 + 170 * random.NextDouble(), origin - ClearTop), MinTravel, MaxTravel);
            var offset = new TranslateTransform();
            var text = new TextBlock
            {
                Text = Pool[random.Next(Pool.Length)].ToString(),
                FontFamily = new FontFamily("Consolas"),
                FontSize = 13 + 8 * random.NextDouble(),
                Foreground = index % 6 == 5 ? Warm : index % 2 == 0 ? Mint : Soft,
                IsHitTestVisible = false,
                Opacity = 0,
                RenderTransform = offset,
            };
            // Moving text must not shimmer on subpixel-rendered edges.
            TextOptions.SetTextRenderingMode(text, TextRenderingMode.Grayscale);
            glyphs.Add(new Glyph
            {
                Text = text,
                Offset = offset,
                Left = Math.Clamp(14 + column * step + (random.NextDouble() - .5) * 24, 8, width - 26),
                Depth = depth,
                Travel = travel,
                Seconds = 13 + travel * .055,
                // Golden-ratio phases spread the fleet, so the panel is never empty on the first frame.
                Phase = (index * .6180339887) % 1,
                Peak = .16 + .22 * random.NextDouble(),
            });
        }
    }

    /// <summary>
    /// A seamless loop sampled from a curve over one cycle. Starting at <paramref name="phase"/>
    /// keeps every glyph at a different point of its path without a negative begin time, and the
    /// last key frame lands back on the first value.
    /// </summary>
    private static DoubleAnimationUsingKeyFrames Loop(double seconds, double phase, Func<double, double> curve)
    {
        var animation = new DoubleAnimationUsingKeyFrames
        {
            Duration = new Duration(TimeSpan.FromSeconds(seconds)),
            RepeatBehavior = RepeatBehavior.Forever,
        };
        for (var i = 0; i <= Samples; i++)
        {
            var t = i / (double)Samples;
            var u = i == Samples ? phase : (phase + t) % 1;
            animation.KeyFrames.Add(new LinearDoubleKeyFrame(curve(u), KeyTime.FromPercent(t)));
        }
        return animation;
    }

    /// <summary>
    /// Glyph visibility over one cycle: fully transparent around the wrap, so the reset to the
    /// origin is never seen, then a slow fade in, a hold and a fade out. The transparent window is
    /// wider than one sample step, which is what hides the jump.
    /// </summary>
    private static double Fade(double u) =>
        u <= .05 || u >= .95 ? 0
        : u < .30 ? Smooth((u - .05) / .25)
        : u <= .70 ? 1
        : Smooth((.95 - u) / .25);

    private static double Smooth(double t) => .5 - .5 * Math.Cos(Math.PI * Math.Clamp(t, 0, 1));

    /// <summary>
    /// A slow breath between full opacity and <paramref name="low"/>. It starts and ends at the
    /// element's resting opacity, so the delayed start never snaps.
    /// </summary>
    private static void Breathe(FrameworkElement element, double low, double halfSeconds, double phase)
    {
        element.BeginAnimation(UIElement.OpacityProperty, Throttled(new DoubleAnimation
        {
            From = 1,
            To = low,
            Duration = new Duration(TimeSpan.FromSeconds(halfSeconds)),
            BeginTime = TimeSpan.FromSeconds(halfSeconds * phase),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        }));
    }

    private static T Throttled<T>(T animation) where T : Timeline
    {
        Timeline.SetDesiredFrameRate(animation, AmbientFps);
        return animation;
    }

    private static void Settle(FrameworkElement element)
    {
        element.BeginAnimation(UIElement.OpacityProperty, null);
        element.Opacity = 1;
    }

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
