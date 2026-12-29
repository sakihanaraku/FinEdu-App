using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace FinEduApp;

/// <summary>
/// A dot matrix across the whole sidebar. Every dot of the rail is drawn on one even grid; the
/// dots that land on the brand book carry its picture and shimmer slowly and irregularly, while
/// every other dot rests as a faint, still background. The book's spine sits at the rail's edge,
/// so the rail shows half of the open book and the rest is cropped away. It is decoration only —
/// it never takes input, never touches layout and repaints in place — and it settles into a still
/// picture when Windows animations are off.
/// </summary>
internal sealed class SidebarDotMatrix : FrameworkElement
{
    // The artwork is the brand book from the login panel. Drawn at this scale, half of the open
    // book fills the expanded rail, so the fold lands at the rail's edge and the other half is cut.
    private const double Scale = 2.3;
    private const double BoxWidth = 288 * Scale, BoxHeight = 240 * Scale;

    // The book's own bounds in the artwork, and the margin of background dots drawn around it.
    private const double ArtLeft = 43, ArtTop = 75, ArtBottom = 191, BookCenterX = 144;
    private const double ArtMargin = 10, SpineInset = 6;

    private const double Pitch = 6.5, Radius = 1.6;
    private const int Levels = 16, TickMs = 150, Seed = 20261220;

    // Deliberately pale: the picture sits behind conversation rows, so it must never compete
    // with their text. Background dots stay fainter still.
    private const double OnAlpha = .34, OffAlpha = .04;
    // Every dot rests somewhere between these, so no dot ever blinks out.
    private const double MinLevel = .58, Ease = .25, RerollChance = .07;

    private readonly Brush[] brushes = new Brush[Levels];
    // The moving picture dots sit on top of the tiled background dot, so their brushes carry the
    // alpha needed to composite over it and land on the same colour as one single ellipse did.
    private readonly Brush[] pictureBrushes = new Brush[Levels];
    private readonly Random random = new(Seed);
    private float[] picture = Array.Empty<float>();
    private float[] value = Array.Empty<float>();
    private float[] target = Array.Empty<float>();
    private int[] animatedDots = Array.Empty<int>();
    private int columns, rows;
    private double gridOriginX, gridOriginY;
    private DispatcherTimer? timer;
    private DrawingBrush? backgroundTile;
    private double backgroundTileX, backgroundTileY;

    public SidebarDotMatrix()
    {
        var alphas = new double[Levels];
        for (var i = 0; i < Levels; i++)
        {
            alphas[i] = Math.Round((OffAlpha + (OnAlpha - OffAlpha) * i / (Levels - 1)) * 255d) / 255d;
            var brush = new SolidColorBrush(Color.FromArgb((byte)Math.Round(alphas[i] * 255), 0x96, 0xE6, 0xCC));
            brush.Freeze();
            brushes[i] = brush;
            var over = i == 0 ? 0 : Math.Clamp((alphas[i] - alphas[0]) / (1 - alphas[0]), 0, 1);
            var layer = new SolidColorBrush(Color.FromArgb((byte)Math.Round(over * 255), 0x96, 0xE6, 0xCC));
            layer.Freeze();
            pictureBrushes[i] = layer;
        }
        Build();
        Loaded += (_, _) =>
        {
            Motion.AnimationSettingChanged += OnMotionSettingChanged;
            Start();
        };
        Unloaded += (_, _) =>
        {
            Motion.AnimationSettingChanged -= OnMotionSettingChanged;
            Stop();
        };
    }

    // Read by the isolated motion checks; nothing in the app depends on them.
    internal int DotCount => picture.Length;
    internal bool IsFlickering => timer?.IsEnabled == true;
    internal float[] Snapshot() => (float[])value.Clone();

    private void OnMotionSettingChanged(object? sender, EventArgs e)
    {
        if (Motion.Enabled) Start();
        else Stop();
    }

    /// <summary>Run the shimmer, or settle into the still picture when animations are off.</summary>
    public void Start()
    {
        if (!Motion.Enabled)
        {
            Settle();
            return;
        }
        if (timer == null)
        {
            timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(TickMs) };
            timer.Tick += OnTick;
        }
        timer.Start();
    }

    public void Stop()
    {
        timer?.Stop();
        Settle();
    }

    /// <summary>Every dot back at its drawn brightness, so the picture is exactly the artwork.</summary>
    private void Settle()
    {
        for (var i = 0; i < value.Length; i++) value[i] = target[i] = 1f;
        InvalidateVisual();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        // A minimized window cannot show the shimmer; skip the model step and the repaint request.
        if (!IsVisible || Window.GetWindow(this) is { WindowState: WindowState.Minimized }) return;
        // A few dots pick a new resting brightness each tick and every dot eases toward its own,
        // so the shimmer is irregular but never harsh: no dot jumps, and none goes dark.
        for (var i = 0; i < value.Length; i++)
        {
            if (random.NextDouble() < RerollChance)
                target[i] = (float)(MinLevel + (1 - MinLevel) * random.NextDouble());
            value[i] += (target[i] - value[i]) * (float)Ease;
        }
        InvalidateVisual();
    }

    /// <summary>
    /// Rasterize the book once and sample it at every dot position: dots that land on the artwork
    /// keep a brightness from its coverage and tone, the rest stay as the faint background grid.
    /// Only the half that can reach the rail is built.
    /// </summary>
    private void Build()
    {
        var pixels = RenderArtwork();
        var width = (int)BoxWidth;
        gridOriginX = (ArtLeft - ArtMargin) * Scale;
        gridOriginY = (ArtTop - ArtMargin) * Scale;
        columns = (int)(((BookCenterX + ArtMargin) * Scale - gridOriginX) / Pitch);
        rows = (int)(((ArtBottom + ArtMargin) * Scale - gridOriginY) / Pitch);
        picture = new float[columns * rows];
        value = new float[columns * rows];
        target = new float[columns * rows];
        for (var row = 0; row < rows; row++)
        for (var column = 0; column < columns; column++)
        {
            var dot = row * columns + column;
            value[dot] = target[dot] = 1f;
            var cx = (int)(gridOriginX + (column + .5) * Pitch);
            var cy = (int)(gridOriginY + (row + .5) * Pitch);
            var covered = 0d;
            var tone = 0d;
            var samples = 0;
            for (var y = cy - 2; y <= cy + 2; y++)
            for (var x = cx - 2; x <= cx + 2; x++)
            {
                if (x < 0 || y < 0 || x >= width || y >= (int)BoxHeight) continue;
                var index = (y * width + x) * 4;
                var alpha = pixels[index + 3] / 255d;
                covered += alpha;
                tone += alpha * (pixels[index] + pixels[index + 1] + pixels[index + 2]) / 765d;
                samples++;
            }
            if (samples == 0) continue;
            var coverage = covered / samples;
            if (coverage < .25) continue; // background dot
            // Pages are near white, the cover is mint and the page lines are darker, so tone is what
            // keeps the book's structure readable once everything is drawn in a single colour.
            var luma = covered > 0 ? tone / covered : 0;
            var t = Math.Clamp((luma - .55) / .43, 0, 1);
            var shaped = t * t * (3 - 2 * t);
            picture[dot] = (float)Math.Clamp((.35 + .65 * shaped) * (.55 + .45 * Math.Min(1, coverage * 1.5)), 0, 1);
        }
        // Only the book's own dots are repainted every tick; the rest are one tiled background.
        var animated = new List<int>();
        for (var i = 0; i < picture.Length; i++)
            if (picture[i] > 0) animated.Add(i);
        animatedDots = animated.ToArray();
    }

    /// <summary>The brand book, drawn at <see cref="Scale"/> into a bitmap.</summary>
    private static byte[] RenderArtwork()
    {
        var group = new DrawingGroup();
        group.Children.Add(Fill("#96E6CC", "M43,96 Q91,85 144,113 Q197,85 245,96 V174 Q196,163 144,191 Q92,163 43,174 Z"));
        group.Children.Add(Fill("#54B69B", "M51,87 Q98,79 144,109 Q190,79 237,87 V165 Q187,158 144,185 Q101,158 51,165 Z"));
        group.Children.Add(Fill("#F1FFFA", "M60,75 Q102,73 144,105 V180 Q103,150 60,151 Z"));
        group.Children.Add(Fill("#C1F2E0", "M228,75 Q186,73 144,105 V180 Q185,150 228,151 Z"));
        group.Children.Add(Stroke("#77B5A9", 3, "M77,98 Q102,101 126,117 M77,113 Q102,116 126,132 M77,128 Q94,130 110,138 " +
                                                 "M163,117 Q186,101 211,98 M163,132 Q186,116 211,113 M163,147 Q176,138 191,134"));
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.PushTransform(new ScaleTransform(Scale, Scale));
            context.DrawDrawing(group);
            context.Pop();
        }
        var width = (int)BoxWidth;
        var height = (int)BoxHeight;
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var pixels = new byte[width * height * 4];
        bitmap.CopyPixels(pixels, width * 4, 0);
        return pixels;
    }

    private static GeometryDrawing Fill(string color, string data) =>
        new(new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)), null, Geometry.Parse(data));

    private static GeometryDrawing Stroke(string color, double thickness, string data) =>
        new(null, new Pen(new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)), thickness), Geometry.Parse(data));

    /// <summary>
    /// The rail's top and bottom in this element's coordinates. The element only occupies the free
    /// middle row, but the matrix is drawn over the whole rail, header and footer included.
    /// </summary>
    private (double Top, double Bottom) RailBounds()
    {
        if (VisualTreeHelper.GetParent(this) is not FrameworkElement rail) return (0, ActualHeight);
        var offset = VisualTreeHelper.GetOffset(this);
        return (-offset.Y, rail.ActualHeight - offset.Y);
    }

    /// <summary>
    /// One faint dot tiled across the rail: the whole static grid becomes a single brush fill
    /// instead of thousands of ellipse draws per frame. Tiles share the picture's grid phase.
    /// </summary>
    private DrawingBrush BackgroundTile(double offsetX, double offsetY, double railTop)
    {
        var phaseX = PositiveModulo(offsetX, Pitch);
        var phaseY = PositiveModulo(offsetY, Pitch);
        var viewportX = phaseX + Math.Floor(-phaseX / Pitch) * Pitch;
        var viewportY = phaseY + Math.Floor((railTop - phaseY) / Pitch) * Pitch;
        if (backgroundTile != null && Math.Abs(viewportX - backgroundTileX) < 0.001 && Math.Abs(viewportY - backgroundTileY) < 0.001)
            return backgroundTile;
        var dot = new GeometryDrawing(brushes[0], null, new EllipseGeometry(new Point(Pitch / 2, Pitch / 2), Radius, Radius));
        var group = new DrawingGroup();
        group.Children.Add(dot);
        group.Freeze();
        var tile = new DrawingBrush(group)
        {
            TileMode = TileMode.Tile,
            ViewboxUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect(0, 0, Pitch, Pitch),
            ViewportUnits = BrushMappingMode.Absolute,
            Viewport = new Rect(viewportX, viewportY, Pitch, Pitch),
            Stretch = Stretch.Fill,
        };
        tile.Freeze();
        backgroundTile = tile;
        backgroundTileX = viewportX;
        backgroundTileY = viewportY;
        return tile;
    }

    private static double PositiveModulo(double value, double period)
    {
        var rest = value % period;
        return rest < 0 ? rest + period : rest;
    }

    protected override void OnRender(DrawingContext context)
    {
        if (picture.Length == 0) return;
        // The spine sits just inside the rail's right edge, so the rail shows the book's left half
        // and the right half is cropped; the picture is centred vertically in the rail's free area.
        var offsetX = ActualWidth - SpineInset - BookCenterX * Scale + gridOriginX;
        var offsetY = (ActualHeight - (ArtBottom - ArtTop) * Scale) / 2 - ArtTop * Scale + gridOriginY;
        var (railTop, railBottom) = RailBounds();
        var railHeight = railBottom - railTop;
        if (railHeight > 0)
            context.DrawRectangle(BackgroundTile(offsetX, offsetY, railTop), null,
                new Rect(0, railTop, ActualWidth, railHeight));
        // Only the book's own dots move; every other dot of the rail is part of the tiled background.
        foreach (var index in animatedDots)
        {
            var column = index % columns;
            var row = index / columns;
            var x = offsetX + (column + .5) * Pitch;
            var y = offsetY + (row + .5) * Pitch;
            if (x < -Radius || x > ActualWidth + Radius || y < railTop - Radius || y > railBottom + Radius) continue;
            var level = (int)Math.Round(Math.Clamp(picture[index] * value[index], 0, 1) * (Levels - 1));
            if (level == 0) continue;
            context.DrawEllipse(pictureBrushes[level], null, new Point(x, y), Radius, Radius);
        }
    }
}
