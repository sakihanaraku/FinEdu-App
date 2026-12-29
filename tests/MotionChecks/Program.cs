using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using FinEduApp;
using WpfList = System.Windows.Documents.List;

namespace MotionChecks;

/// <summary>
/// Isolated, offline motion checks. The harness only creates the WPF Application resource
/// dictionary, an off-screen window and individual controls; it never opens a backend, a
/// runtime folder, a login window or a real account.
/// </summary>
internal static class Program
{
    private const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly Type MotionType = typeof(MarkdownView).Assembly.GetType("FinEduApp.Motion", throwOnError: true)!;
    private static Window window = null!;
    private static Grid host = null!;
    private static int passed;
    private static readonly List<string> failed = new();
    private static string currentTest = "";

    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
            // Production installs the shared handlers in App.OnStartup, before any Window or
            // Button exists; mirror that ordering here.
            MotionInstall();
            // Load only the production resource dictionary. Instantiating FinEduApp.App would
            // schedule its OnStartup, which creates the backend and opens the real login dialog.
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Resources = LoadAppResources();
            host = new Grid { Background = Brushes.White };
            window = new Window
            {
                Width = 1000,
                Height = 760,
                // A fully off-screen window stops receiving regular render/loaded ticks, which
                // makes animation timing meaningless. Keep a tiny, nearly transparent sliver
                // on screen, never activate it and never show it in the taskbar.
                Left = SystemParameters.WorkArea.Right - 8,
                Top = SystemParameters.WorkArea.Bottom - 8,
                Opacity = 0.02,
                WindowStyle = WindowStyle.None,
                ShowInTaskbar = false,
                ShowActivated = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                ResizeMode = ResizeMode.NoResize,
                Background = Brushes.White,
                Content = host,
            };
            window.Show();
            Pump(150);
            SetAnimation(true);
            Pump(40);
            WarmUp();

            if (args.Contains("--profile")) Test("workspace, articles, sidebar, rapid changes and delivery", ProfileWorkspace);
            else if (args.Contains("--usage")) Test("usage sits inside the coach composer and below other composers", InlineUsageFollowsComposer);
            else if (args.Contains("--model-position")) Test("model popup follows the pill", ModelPopupPosition);
            else if (args.Contains("--welcome")) Test("welcome book floats gently and honours reduced motion", WelcomeBookFloats);
            else if (args.Contains("--coach-home")) Test("coach home tabs, states and session updates enter through Motion and snap when animations are off", CoachHomeAnimations);
            else if (args.Contains("--quote")) Test("assistant selection toolbar rises through Motion and dismisses on wheel", LessonQuoteBar);
            else RunAll();

            window.Close();
            app.Shutdown();
        }
        catch (Exception ex)
        {
            Console.WriteLine("HARNESS ERROR: " + ex);
            failed.Add("harness");
        }

        Console.WriteLine();
        Console.WriteLine($"MotionChecks: {passed} passed, {failed.Count} failed");
        if (failed.Count > 0)
        {
            Console.WriteLine("Failed: " + string.Join(", ", failed));
            return 1;
        }
        return 0;
    }

    private static ResourceDictionary LoadAppResources()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "desktop", "App.xaml"))) dir = dir.Parent;
        var appXaml = dir == null ? null : Path.Combine(dir.FullName, "desktop", "App.xaml");
        if (appXaml == null) throw new Exception("desktop/App.xaml not found above the test output folder");
        var xaml = File.ReadAllText(appXaml);
        const string open = "<Application.Resources>";
        const string close = "</Application.Resources>";
        var start = xaml.IndexOf(open, StringComparison.Ordinal);
        var end = xaml.LastIndexOf(close, StringComparison.Ordinal);
        if (start < 0 || end <= start) throw new Exception("could not extract Application.Resources from App.xaml");
        var inner = xaml[(start + open.Length)..end];
        // XamlReader resolves attached properties through public reflection, and Motion is
        // internal. The harness removes only this attribute and applies the same attached
        // property to the template's Surface border in ButtonSurface().
        inner = inner.Replace("local:Motion.SmoothSurface=\"True\"", "");
        var dictionary = "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" " +
                         "xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" " +
                         "xmlns:local=\"clr-namespace:FinEduApp;assembly=FinEduApp\">" + inner + "</ResourceDictionary>";
        return (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(dictionary);
    }

    // ------------------------------------------------------------------ runner / helpers

    /// <summary>Warm up rendering, JIT and the off-screen window before timing assertions.</summary>
    private static void WarmUp()
    {
        var box = AddBox(60, 30);
        MotionEnter(box, 6, 120);
        MotionMove(box, UIElement.OpacityProperty, .5, 100);
        Pump(420);
        var warmButton = AddButton("预热", 120);
        warmButton.ApplyTemplate();
        Pump(120);
        host.Children.Clear();
        Pump(40);
        var panel = AddThinking();
        panel.Text = longText(40);
        Pump(60);
        panel.IsExpanded = true;
        Pump(320);
        panel.IsExpanded = false;
        Pump(280);
        host.Children.Clear();
        Pump(40);
        MotionInstall();
        SetAnimation(true);
    }

    // Exercise the real window and templates without running its account/backend startup.
    // Diagnostics only. Private WPF names can change, so never use these to drive the UI.
    private sealed class UiProbe : IDisposable
    {
        private static readonly FieldInfo? Method = typeof(DispatcherOperation).GetField("_method", InstanceAny);
        private readonly DispatcherHooks hooks;
        private readonly Stack<long> starts = new();
        private readonly List<string> slow = new();
        public int Locks { get; private set; }
        public double MaxLock { get; private set; }

        public UiProbe(Dispatcher dispatcher)
        {
            hooks = dispatcher.Hooks;
            hooks.OperationStarted += Start;
            hooks.OperationCompleted += End;
        }

        private void Start(object? sender, DispatcherHookEventArgs args) => starts.Push(Stopwatch.GetTimestamp());

        private void End(object? sender, DispatcherHookEventArgs args)
        {
            if (!starts.TryPop(out var begin)) return;
            var ms = Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
            if (ms < 18 && args.Operation.Priority != DispatcherPriority.Normal) return;
            if (Method?.GetValue(args.Operation) is not Delegate callback) return;
            var name = $"{callback.Method.DeclaringType?.Name}.{callback.Method.Name}";
            if (name == "TextStore.GrantLockHandler")
            {
                Locks++;
                MaxLock = Math.Max(MaxLock, ms);
            }
            if (ms >= 18) slow.Add($"{name} {ms:F1}ms");
        }

        public string Summary() => string.Join(", ", slow);
        public void Reset() => slow.Clear();
        public void Dispose()
        {
            hooks.OperationStarted -= Start;
            hooks.OperationCompleted -= End;
        }
    }

    private static void ProfileWorkspace()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(window.Dispatcher));
        var assembly = typeof(MainWindow).Assembly;
        var service = Activator.CreateInstance(assembly.GetType("FinEduApp.Backend")!, true)!;
        var status = Activator.CreateInstance(assembly.GetType("FinEduApp.Status")!,
            new object?[] { false, false, false, null, null, null, false, null, null })!;
        var main = (MainWindow)Activator.CreateInstance(typeof(MainWindow), InstanceAny, null,
            new[] { service, status }, null)!;
        main.Loaded -= (RoutedEventHandler)typeof(MainWindow).GetMethod("OnLoaded", InstanceAny | BindingFlags.DeclaredOnly)!
            .CreateDelegate(typeof(RoutedEventHandler), main);
        main.WindowStartupLocation = WindowStartupLocation.Manual;
        main.Left = window.Left;
        main.Top = window.Top;
        main.ShowActivated = main.ShowInTaskbar = false;
        main.Opacity = .02;
        main.Show();
        Pump(400);
        var task = (Grid)main.FindName("TaskArea");
        var archive = (StudyArchiveView)main.FindName("Archive");
        var answer = (MarkdownView)main.FindName("Answer");
        var skill = (MarkdownView)archive.FindName("SkillBody");
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "backend", "skills"))) dir = dir.Parent;
        var skillText = File.ReadAllText(Path.Combine(dir!.FullName, "backend", "skills", "study-coach", "SKILL.md"));
        var quiz = string.Join("\n\n", Enumerable.Range(1, 16).Select(i =>
            $"### 练习 {i}\n\n解方程 $x^2 + {i}x = 0$，写出步骤。\n\n- 提示：提取公因式\n- 检验两个解。"));
        var draws = typeof(MarkdownView).Assembly.GetType("FinEduApp.LatexRenderer")!
            .GetField("DrawCount", BindingFlags.NonPublic | BindingFlags.Static)!;
        int UiDraws() => (int)draws.GetValue(null)!;
        void Timed(string label, Action action, int expected = 16)
        {
            var watch = Stopwatch.StartNew();
            using var probe = new UiProbe(main.Dispatcher);
            int initialDraws = UiDraws();
            var pauses = GC.GetTotalPauseDuration();
            action();
            main.UpdateLayout();
            var sync = watch.Elapsed.TotalMilliseconds;
            var current = task.IsVisible ? answer : skill;
            var rendering = typeof(MarkdownView).GetProperty("Rendering", InstanceAny)!;
            var maxGap = 0d;
            while ((bool)rendering.GetValue(current)! && watch.ElapsedMilliseconds < 8000)
            {
                var before = watch.Elapsed.TotalMilliseconds;
                var startGC = GC.GetTotalPauseDuration();
                Pump(4);
                var gap = watch.Elapsed.TotalMilliseconds - before;
                if (gap >= 28) Console.WriteLine($"  delay={gap:F1}ms GC={(GC.GetTotalPauseDuration()-startGC).TotalMilliseconds:F1}ms {probe.Summary()}");
                probe.Reset();
                maxGap = Math.Max(maxGap, watch.Elapsed.TotalMilliseconds - before);
            }
            var viewer = (FlowDocumentScrollViewer)current.FindName("DocViewer");
            Assert(viewer.Document?.Blocks.Count > 8 && !(bool)rendering.GetValue(current)!, $"incomplete {label}: blocks={viewer.Document?.Blocks.Count} pending={rendering.GetValue(current)}");
            if (current == answer)
                Assert(InlineFormulaContainers(viewer.Document!).Count == expected, "missing equations " + label);
            else
                Assert(DocumentText(viewer.Document!).Contains("文件更新规则"), "methodology truncated");
            Assert(UiDraws() == initialDraws, $"redrew {UiDraws()-initialDraws} formulas on UI: {label}");
            Console.WriteLine($"{label} GC={(GC.GetTotalPauseDuration()-pauses).TotalMilliseconds:F1}ms sync={sync:F1}ms total={watch.ElapsedMilliseconds}ms max pump gap={maxGap:F1}ms");
            Assert(viewer.IsSelectionEnabled && viewer.Selection != null, "missing document selection " + label);
            Pump(340);
            if (probe.Locks > 0 || probe.Summary().Length > 0)
                Console.WriteLine($"locks={probe.Locks} max={probe.MaxLock:F1}ms after={probe.Summary()}");
        }
        void Toggle(string label)
        {
            int resizes = 0;
            SizeChangedEventHandler count = (_, _) => resizes++;
            var page = task.IsVisible ? (FrameworkElement)task : archive;
            page.SizeChanged += count;
            var times = new List<double>();
            var watch = Stopwatch.StartNew();
            EventHandler frame = (_, _) => times.Add(watch.Elapsed.TotalMilliseconds);
            CompositionTarget.Rendering += frame;
            Invoke(main, "ToggleSidebar", main, new RoutedEventArgs());
            Pump(500);
            CompositionTarget.Rendering -= frame;
            page.SizeChanged -= count;
            var active = times.Where(t => t < 320).Prepend(0d).Append(320d).ToList();
            var gap = active.Zip(active.Skip(1), (a,b) => b-a).Max();
            Assert(resizes <= 1, "document reflowed repeatedly during sidebar transition");
            Console.WriteLine($"{label} page resizes={resizes} max frame gap={gap:F1}ms");
        }
        task.Visibility = Visibility.Collapsed;
        archive.Visibility = Visibility.Visible;
        ((UIElement)archive.FindName("ContentScroll")).Visibility = Visibility.Visible;
        Timed("method open", () => { skill.Text = skillText; Invoke(archive, "ShowTab", "skill"); });
        Toggle("method collapse");
        Toggle("method expand");
        archive.Visibility = Visibility.Collapsed;
        task.Visibility = Visibility.Visible;
        ((UIElement)main.FindName("Empty")).Visibility = Visibility.Collapsed;
        answer.Visibility = Visibility.Visible;
        Timed("quiz 1", () => answer.Text = quiz);
        Timed("quiz 2", () => answer.Text = quiz + "\n\n第二份");
        Timed("quiz 1 revisit", () => answer.Text = quiz);
        Toggle("quiz collapse");
        Toggle("quiz expand");
        var dense = string.Join("\n\n", Enumerable.Range(1, 64).Select(i =>
            $"第 {i} 题 $\\frac{{x^{i}+1}}{{\\sqrt{{x+{i}}}}} = {i}$。"));
        Timed("64 fractions", () => answer.Text = dense, 64);
        Timed("64 fractions warm", () => answer.Text = dense + "\n\n答案", 64);
        Timed("64 fractions revisit", () => answer.Text = dense, 64);
        if (Environment.GetCommandLineArgs().Contains("--repeat"))
            for (int pass = 0; pass < 20; pass++)
                Timed("repeat " + pass, () => answer.Text = dense.Replace("x", $"x+{100+pass}"), 64);
        main.Width = main.MinWidth;
        Pump(200);
        Toggle("narrow collapse");
        Toggle("narrow expand");
        Assert(answer.ActualWidth <= task.ActualWidth && answer.ActualWidth > 0, "answer clipped");
        var toggle = (Button)main.FindName("SidebarToggle");
        var origin = toggle.TranslatePoint(new Point(), main).X;
        Invoke(main, "ToggleSidebar", main, new RoutedEventArgs());
        Pump(70);
        Invoke(main, "ToggleSidebar", main, new RoutedEventArgs());
        Pump(400);
        Near(toggle.TranslatePoint(new Point(), main).X, origin, 1.0, "reversed sidebar position");
        var bodyViewer = (FlowDocumentScrollViewer)answer.FindName("DocViewer");
        answer.Text = dense.Replace("x", "w+234");
        var waitForPage = Stopwatch.StartNew();
        while (bodyViewer.Document == null && waitForPage.ElapsedMilliseconds < 3000) Pump(4);
        Assert(!bodyViewer.IsSelectionEnabled, "selection attached during progressive load");
        bodyViewer.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            { RoutedEvent = Mouse.PreviewMouseDownEvent });
        Assert(bodyViewer.IsSelectionEnabled && bodyViewer.Selection != null, "early selection unavailable");
        bodyViewer.Selection!.Select(bodyViewer.Document!.ContentStart, bodyViewer.Document.ContentEnd);
        Assert(bodyViewer.Selection.Text.Contains("第 1 题"), "selected text unavailable");
        answer.Text = dense;
        Assert(bodyViewer.IsSelectionEnabled, "cached page lost selection");
        var bubble = new MarkdownView { Progressive = true, Compact = true };
        var startDraws = UiDraws();
        bubble.Text = dense.Replace("x", "z");
        Pump(12);
        bubble.Text = string.Join(" ", Enumerable.Range(1, 32).Select(i => $"$y^{i}$"));
        var renderFlag = typeof(MarkdownView).GetProperty("Rendering", InstanceAny)!;
        var timeout = Stopwatch.StartNew();
        while ((bool)renderFlag.GetValue(bubble)! && timeout.ElapsedMilliseconds < 5000) Pump(5);
        var inlineText = (TextBlock)bubble.FindName("InlineText");
        Assert(inlineText.Inlines.OfType<InlineUIContainer>().Count() == 32, "compact formulas missing");
        bubble.Text = "# $h^2$\n\n- $u^2$\n\n$$v^2$$\n\n|A|B|\n|---|---|\n|$w^3$|1|";
        while ((bool)renderFlag.GetValue(bubble)! && timeout.ElapsedMilliseconds < 6000) Pump(5);
        Assert(((FlowDocumentScrollViewer)bubble.FindName("DocViewer")).Document?.Blocks.Count >= 4, "mixed document missing");
        Assert(UiDraws() == startDraws, "mixed formulas drawn on UI");
        answer.Text = quiz + "old document";
        answer.Text = "最终短文";
        Pump(240);
        var currentDocument = ((FlowDocumentScrollViewer)answer.FindName("DocViewer")).Document;
        Assert(currentDocument != null && DocumentText(currentDocument) == "最终短文", "stale article returned");
        var delivery = assembly.GetType("FinEduApp.DeliveryBuilder")!;
        var root = Path.Combine(AppContext.BaseDirectory, "profile-output");
        for (var i = 1; i <= 2; i++)
        {
            var watch = Stopwatch.StartNew();
            var export = (Task)delivery.GetMethod("BuildAsync", StaticAny)!.Invoke(null,
                new object[] { "性能测试", quiz, $"profile{i}", root, CancellationToken.None })!;
            var start = watch.Elapsed.TotalMilliseconds;
            int ticks = 0;
            while (!export.IsCompleted && watch.ElapsedMilliseconds < 15000) { Pump(10); ticks++; }
            Assert(export.IsCompleted, "export timeout");
            export.GetAwaiter().GetResult();
            var result = export.GetType().GetProperty("Result")!.GetValue(export)!;
            if (result.GetType().GetProperty("Error")!.GetValue(result) is string error)
                throw new Exception(error);
            Assert(ticks > 1, "export blocked the UI thread");
            var folder = (string)result.GetType().GetProperty("Folder")!.GetValue(result)!;
            foreach (var extension in new[] { "md", "docx", "png" })
                Assert(Directory.EnumerateFiles(folder, "*." + extension).Any(path => new FileInfo(path).Length > 0),
                    $"empty {extension} export");
            Console.WriteLine($"delivery {i} enqueue={start:F1}ms total={watch.ElapsedMilliseconds}ms UI ticks={ticks}");
        }
        main.Close();
    }

    private static void RunAll()
    {
        Test("sidebar dot matrix shimmers gently and settles when animations are off", () =>
        {
            var dots = new SidebarDotMatrix
            {
                Width = 258,
                Height = 400,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
            };
            host.Children.Add(dots);
            Pump(120);
            Assert(dots.DotCount > 500, $"expected a full dot grid, got {dots.DotCount}");
            Assert(dots.IsFlickering, "the shimmer must run when animations are on");
            var before = dots.Snapshot();
            Assert(Observe(() => dots.Snapshot().Where((v, i) => Math.Abs(v - before[i]) > .01).Count() > 20, 4000),
                "no dot changed brightness");
            Assert(dots.Snapshot().All(v => v >= .579f && v <= 1.001f), "a dot left the gentle range");

            SetAnimation(false);
            Pump(80);
            Assert(!dots.IsFlickering, "reduced motion must stop the shimmer");
            Assert(dots.Snapshot().All(v => Math.Abs(v - 1f) < .0001f), "reduced motion must settle the picture");

            SetAnimation(true);
            Pump(80);
            Assert(dots.IsFlickering, "the shimmer must resume when animations are back on");
            dots.Stop();
            Assert(!dots.IsFlickering, "stop must end the shimmer");
        });

        Test("login brand panel ambient loops follow the motion setting", () =>
        {
            var layer = new Canvas
            {
                Width = 288,
                Height = 468,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Background = Brushes.Black,
            };
            var book = new Canvas
            {
                Width = 288,
                Height = 240,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
            };
            var star = new System.Windows.Shapes.Path { Width = 12, Height = 12, Fill = Brushes.Gold };
            var ring = new System.Windows.Shapes.Ellipse { Width = 60, Height = 60, Stroke = Brushes.Teal };
            book.Children.Add(star);
            book.Children.Add(ring);
            host.Children.Add(layer);
            host.Children.Add(book);
            Pump(80);

            var ambient = new BrandAmbient(layer, new FrameworkElement[] { star }, new FrameworkElement[] { ring }, book);
            ambient.Sync();
            Pump(60);
            Assert(layer.Children.Count == 18, $"expected 18 glyphs, got {layer.Children.Count}");
            var glyphs = layer.Children.OfType<TextBlock>().ToArray();
            Assert(glyphs.Length == 18, "glyphs must be text blocks");
            Assert(glyphs.All(g => g.HasAnimatedProperties), "every glyph must run a clock");
            Assert(glyphs.Any(g => g.Opacity > .01), "the first frame must already show glyphs");
            Assert(star.HasAnimatedProperties && ring.HasAnimatedProperties, "stars and rings must breathe");
            foreach (var glyph in glyphs)
                Assert(Canvas.GetTop(glyph) >= 232 - .5, "a glyph was born above the brand block");
            Assert(Observe(() => star.Opacity < .95, 4000), "the star never dipped");
            Assert(Observe(() => glyphs.Any(g => g.RenderTransform is TranslateTransform { Y: < -1 }), 6000),
                "no glyph drifted upward");
            Assert(Observe(() => book.RenderTransform is TranslateTransform { Y: < -1 }, 4000), "the book never floated");
            Assert(book.RenderTransform is TranslateTransform { Y: > -BrandAmbient.FloatAmplitude - .01 }, "the book left its lane");

            SetAnimation(false);
            ambient.Sync();
            Assert(layer.Children.Count == 0, "reduced motion must leave no decoration behind");
            Assert(!star.HasAnimatedProperties && !ring.HasAnimatedProperties, "reduced motion must stop the clocks");
            Near(star.Opacity, 1, .0001, "star resting opacity");
            Near(ring.Opacity, 1, .0001, "ring resting opacity");
            Assert(book.RenderTransform is TranslateTransform { Y: 0 } || book.RenderTransform == Transform.Identity,
                "the book must rest when animations are off");

            SetAnimation(true);
            ambient.Sync();
            Pump(60);
            Assert(layer.Children.Count == 18, "the loops must come back when animations are re-enabled");
            Assert(star.HasAnimatedProperties, "the star must breathe again");

            ambient.Stop();
            Assert(layer.Children.Count == 0, "stop must clear the layer");
        });

        Test("wheel speed, bursts and direction changes on a long Markdown conversation", () =>
        {
            var lines = SystemParameters.WheelScrollLines;
            if (lines <= 0) { Console.WriteLine("Native page/disabled wheel setting"); return; }
            var stack = new StackPanel();
            for (int i = 0; i < 40; i++)
                stack.Children.Add(new MarkdownView
                {
                    Compact = true, FontSize = 15, Margin = new Thickness(8),
                    Text = $"**第 {i + 1} 条回答**\n\n- 先读题，找出已知量。\n- 再比较两种方法。\n\n" + longText(6)
                });
            foreach (var reader in new ScrollViewer[] { new ScrollViewer(), new ReadingScrollViewer() })
            {
                reader.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
                reader.Content = stack;
                host.Children.Add(reader);
                Pump(350);
                Assert(reader.ScrollableHeight > 3000, "expected a long scroll range");
                var step = lines * 32;
                Wheel(reader, -120);
                Pump(100);
                var single = reader.VerticalOffset;
                if (reader is ReadingScrollViewer)
                    Near(single, step, 1, "distance per wheel notch");
                else
                    Assert(single > 0, "the native wheel baseline must scroll");
                for (int i = 0; i < 6; i++) Wheel(reader, -120);
                Pump(180);
                var burst = reader.VerticalOffset - single;
                if (reader is ReadingScrollViewer)
                {
                    Near(burst, 6 * step, 1, "burst dropped wheel packets");
                    Wheel(reader, 60);
                    Wheel(reader, 60);
                    Pump(90);
                    Near(reader.VerticalOffset, 6 * step, 1, "fractional reversal");
                }
                var timings = new List<double>();
                var timer = new Stopwatch();
                reader.ScrollChanged += (_, e) =>
                {
                    if (timer.IsRunning && e.OriginalSource == reader && e.VerticalChange != 0)
                    {
                        timer.Stop();
                        timings.Add(timer.Elapsed.TotalMilliseconds);
                    }
                };
                for (int i = 0; i < 36; i++)
                {
                    timer.Restart();
                    Wheel(reader, i % 12 < 6 ? -120 : 120);
                    Pump(25);
                    Assert(!timer.IsRunning, "wheel offset update missed its sampling window");
                }
                timings.Sort();
                Console.WriteLine($"PERF wheel {reader.GetType().Name}: notch={single}, burst={burst}, n={timings.Count}, p95={timings[34]:F2}ms max={timings[^1]:F2}ms");
                host.Children.Remove(reader);
                reader.Content = null;
                Pump(50);
            }
        });

        Test("wheel over standalone rich results and nested thinking uses the right scroll owner", () =>
        {
            if (SystemParameters.WheelScrollLines <= 0) return;
            var answer = new MarkdownView { Text = "# 标题\n\n" + longText(150) };
            host.Children.Add(answer);
            Pump(220);
            var doc = (FlowDocumentScrollViewer)answer.FindName("DocViewer");
            var viewer = (ScrollViewer)doc.Template.FindName("PART_ContentHost", doc);
            Wheel(doc, -120, true);
            Pump(100);
            Near(viewer.VerticalOffset, 32 * SystemParameters.WheelScrollLines, 1, "standalone answer");
            host.Children.Clear();
            var panel = new ThinkingPanel { Text = longText(80), IsExpanded = true };
            var stack = new StackPanel();
            stack.Children.Add(panel);
            stack.Children.Add(new Border { Height = 4000 });
            var outer = new ReadingScrollViewer { Content = stack };
            host.Children.Add(outer);
            Pump(300);
            var inner = (ScrollViewer)panel.FindName("Scroller");
            Wheel(inner, -120, true);
            Pump(100);
            Assert(inner.VerticalOffset > 0 && outer.VerticalOffset == 0, "inner reader should consume the wheel");
            inner.ScrollToEnd();
            Pump(100);
            Wheel(inner, -120, true);
            Pump(100);
            Assert(outer.VerticalOffset > 0, "wheel at the edge should reach the conversation");
        });

        // Shared timing language.
        Test("motion constants stay within the requested ranges", () =>
        {
            var hover = Const("Hover");
            var press = Const("Press");
            var disabled = Const("Disabled");
            Assert(hover is >= 80 and <= 150, $"Hover={hover}");
            Assert(press is >= 80 and <= 150, $"Press={press}");
            Assert(disabled is >= 80 and <= 150, $"Disabled={disabled}");
            Assert(Const("Menu") is >= 150 and <= 200, $"Menu={Const("Menu")}");
            Assert(Const("Page") is >= 220 and <= 300, $"Page={Const("Page")}");
            Assert(Const("Sidebar") == 280, $"Sidebar={Const("Sidebar")}");
        });

        Test("timeline delay holds the on-screen start value before easing", () =>
        {
            var box = AddBox(100, 40);
            Pump(40);
            MotionMove(box, UIElement.OpacityProperty, .2, 120, 90);
            Pump(35);
            Near(box.Opacity, 1, .03, "opacity during delay hold");
            Pump(210);
            Near(box.Opacity, .2, .02, "opacity after delayed tween");
        });

        Test("interrupted tween restarts from the value on screen (both directions)", () =>
        {
            var box = AddBox(100, 40);
            Pump(40);
            MotionMove(box, UIElement.OpacityProperty, .2, 280);
            Pump(80);
            var down = box.Opacity;
            Assert(down is > .22 and < .99, $"should be mid-flight toward .2, got {down:0.###}");
            MotionMove(box, UIElement.OpacityProperty, 1, 200);
            Pump(35);
            var reversedUp = box.Opacity;
            Assert(reversedUp > down + .02 && reversedUp < 1, $"reverse up jumped: {down:0.###} -> {reversedUp:0.###}");
            MotionMove(box, UIElement.OpacityProperty, .35, 180);
            Pump(30);
            var reversedDown = box.Opacity;
            Assert(reversedDown < reversedUp - .01 && reversedDown > .35, $"reverse down jumped: {reversedUp:0.###} -> {reversedDown:0.###}");
            Pump(280);
            Near(box.Opacity, .35, .02, "settled after double reversal");
        });

        Test("enter rise reverses mid-flight without an opacity or offset jump", () =>
        {
            var box = AddBox(120, 40);
            Pump(40);
            MotionEnter(box, 12, 180);
            Pump(45);
            var opacity = box.Opacity;
            var offset = box.RenderTransform as TranslateTransform;
            Assert(offset != null, "enter should install a TranslateTransform");
            var y = offset!.Y;
            Assert(opacity is > .02 and < .98, $"opacity should be mid-flight, got {opacity:0.###}");
            Assert(y is > .2 and < 11.8, $"offset should be mid-flight, got {y:0.###}");
            MotionEnter(box, 12, 180);
            Pump(20);
            Assert(box.Opacity >= opacity - .02 && box.Opacity < .96,
                $"opacity continuity on re-enter: {opacity:0.###} -> {box.Opacity:0.###}");
            Assert(Math.Abs(offset.Y - y) < 4.5, $"offset continuity on re-enter: {y:0.###} -> {offset.Y:0.###}");
            Pump(260);
            Near(box.Opacity, 1, .01, "settled opacity");
            Near(offset.Y, 0, .05, "settled offset");
        });

        Test("enter and fade snap when animations are disabled", () =>
        {
            SetAnimation(false);
            var box = AddBox(120, 40);
            Pump(40);
            MotionEnter(box, 12, 180);
            Pump(20);
            Near(box.Opacity, 1, .001, "reduced-motion opacity");
            var offset = box.RenderTransform as TranslateTransform;
            if (offset != null) Near(offset.Y, 0, .001, "reduced-motion offset");
            Assert(!box.HasAnimatedProperties, "reduced motion must not install an animation clock");
        });

        // Shared button template.
        Test("button hover, press, release, leave follow 80-150ms and reverse smoothly", () =>
        {
            var button = AddButton("测试按钮", 150);
            var surface = ButtonSurface(button);
            var scale = (ScaleTransform)button.RenderTransform;
            Near(surface.Opacity, 1, .01, "resting opacity");
            Near(scale.ScaleX, 1, .001, "resting scale");

            ButtonState(button, hovered: true, pressed: false, Const("Hover"));
            Assert(Observe(() => surface.Opacity is > .81 and < .995 && scale.ScaleX is > 1.0005 and < 1.0115, 220),
                $"hover should be observed mid-flight, got opacity={surface.Opacity:0.###}, scale={scale.ScaleX:0.####}");
            var hoverOpacity = surface.Opacity;
            var hoverScale = scale.ScaleX;
            Assert(hoverOpacity is > .81 and < .995, $"hover should be mid-flight, got {hoverOpacity:0.###}");
            Assert(hoverScale is > 1.0005 and < 1.0115, $"hover scale should be mid-flight, got {hoverScale:0.####}");
            Pump(170);
            Near(surface.Opacity, .8, .01, "hovered opacity");
            Near(scale.ScaleX, 1.012, .001, "hovered scale");

            ButtonState(button, hovered: true, pressed: true, Const("Press"));
            Assert(Observe(() => surface.Opacity is > .61 and < .79, 200),
                $"press should be observed mid-flight, got opacity={surface.Opacity:0.###}");
            var pressOpacity = surface.Opacity;
            Assert(pressOpacity is > .61 and < .79, $"press should be mid-flight, got {pressOpacity:0.###}");
            Pump(150);
            Near(surface.Opacity, .6, .01, "pressed opacity");
            Near(scale.ScaleX, .972, .001, "pressed scale");

            ButtonState(button, hovered: true, pressed: false, Const("Hover"));
            Pump(160);
            Near(surface.Opacity, .8, .01, "released back to hover opacity");
            Near(scale.ScaleX, 1.012, .001, "released back to hover scale");

            ButtonState(button, hovered: false, pressed: false, Const("Feedback"));
            Pump(160);
            Near(surface.Opacity, 1, .01, "left button opacity");
            Near(scale.ScaleX, 1, .001, "left button scale");
        });

        Test("button hover then press mid-flight reverses opacity from current value", () =>
        {
            var button = AddButton("测试按钮", 150);
            var surface = ButtonSurface(button);
            ButtonState(button, hovered: true, pressed: false, Const("Hover"));
            Assert(Observe(() => surface.Opacity is > .82 and < .99, 200),
                $"hover mid should be observable, got {surface.Opacity:0.###}");
            var mid = surface.Opacity;
            Assert(mid is > .82 and < .99, $"hover mid expected, got {mid:0.###}");
            ButtonState(button, hovered: true, pressed: true, Const("Press"));
            Assert(Observe(() => surface.Opacity > .605 && surface.Opacity < mid - .002, 200),
                $"press should be observed mid-flight from {mid:0.###}, got {surface.Opacity:0.###}");
            var pressed = surface.Opacity;
            Assert(pressed <= mid + .005 && pressed > .6, $"press reversal jumped: {mid:0.###} -> {pressed:0.###}");
            Pump(170);
            Near(surface.Opacity, .6, .01, "pressed target");
        });

        Test("button disabled/re-enabled animates in 120ms and never moves scale while disabled", () =>
        {
            var button = AddButton("禁用测试", 150);
            var surface = ButtonSurface(button);
            var scale = (ScaleTransform)button.RenderTransform;
            button.IsEnabled = false;
            Assert(Observe(() => surface.Opacity is > .46 and < .99, 200),
                $"disable should be observed mid-flight, got {surface.Opacity:0.###}");
            var disabling = surface.Opacity;
            Assert(disabling is > .46 and < .99, $"disable should be mid-flight, got {disabling:0.###}");
            Pump(170);
            Near(surface.Opacity, .45, .01, "disabled opacity");
            Near(scale.ScaleX, 1, .001, "disabled scale");
            button.IsEnabled = true;
            Assert(Observe(() => surface.Opacity > .46 && surface.Opacity < .99, 200),
                $"re-enable should be observed mid-flight, got {surface.Opacity:0.###}");
            var enabling = surface.Opacity;
            Assert(enabling > .46 && enabling < .99, $"re-enable should be mid-flight, got {enabling:0.###}");
            Pump(170);
            Near(surface.Opacity, 1, .01, "re-enabled opacity");
        });

        Test("buttons and disabled state snap when animations are disabled", () =>
        {
            SetAnimation(false);
            var button = AddButton("减少动画", 150);
            var surface = ButtonSurface(button);
            var scale = (ScaleTransform)button.RenderTransform;
            button.IsEnabled = false;
            Pump(25);
            Near(surface.Opacity, .45, .001, "disabled snap opacity");
            Assert(!surface.HasAnimatedProperties, "disabled state should not animate");
            button.IsEnabled = true;
            Pump(20);
            Near(surface.Opacity, 1, .001, "enabled snap opacity");
            ButtonState(button, hovered: true, pressed: false, Const("Hover"));
            Pump(20);
            Near(surface.Opacity, .8, .001, "hover snap opacity");
            Near(scale.ScaleX, 1.012, .001, "hover snap scale");
            Assert(!surface.HasAnimatedProperties && !scale.HasAnimatedProperties, "hover must not animate when disabled");
            ButtonState(button, hovered: false, pressed: false, Const("Feedback"));
            Pump(20);
            Near(surface.Opacity, 1, .001, "leave snap opacity");
            Near(scale.ScaleX, 1, .001, "leave snap scale");
        });

        Test("first hover on an unattached button animates from rest", () =>
        {
            var button = new Button
            {
                Content = "首次悬浮",
                Width = 150,
                Height = 36,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
            };
            host.Children.Add(button);
            Pump(80);
            button.ApplyTemplate();
            var surface = button.Template.FindName("Surface", button) as Border
                          ?? throw new Exception("button Surface not found in the shared template");
            var smooth = (DependencyProperty)MotionType.GetField("SmoothSurfaceProperty", StaticAny)!.GetValue(null)!;
            surface.SetValue(smooth, true);
            Assert(TrackedButtonCount() == 0, "an untouched button should not be tracked yet");

            button.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseEnterEvent });
            Assert(Observe(() =>
            {
                var hoverScale = button.RenderTransform as ScaleTransform;
                return hoverScale != null && surface.Opacity is > .81 and < .995 && hoverScale.ScaleX is > 1.0005 and < 1.0115;
            }, 220), $"first hover should be observable mid-flight, opacity={surface.Opacity:0.###}, scale={(button.RenderTransform as ScaleTransform)?.ScaleX:0.####}");
            var scale = button.RenderTransform as ScaleTransform ?? throw new Exception("first hover did not attach a scale");
            Assert(TrackedButtonCount() == 1, "first MouseEnter should attach the button");
            Assert(surface.Opacity is > .81 and < .995, $"first hover opacity should animate from rest, got {surface.Opacity:0.###}");
            Assert(scale.ScaleX is > 1.0005 and < 1.0115, $"first hover scale should animate from rest, got {scale.ScaleX:0.####}");
            Pump(170);
            Near(surface.Opacity, .8, .01, "first hover target opacity");
            Near(scale.ScaleX, 1.012, .001, "first hover target scale");
        });

        Test("unloading a hovered button resets its surface and scale for re-show", () =>
        {
            var button = AddButton("移出测试", 150);
            var surface = ButtonSurface(button);
            var scale = (ScaleTransform)button.RenderTransform;
            ButtonState(button, hovered: true, pressed: false, Const("Hover"));
            Pump(170);
            Near(surface.Opacity, .8, .01, "hovered before unload");
            Near(scale.ScaleX, 1.012, .001, "hovered scale before unload");
            host.Children.Remove(button);
            Pump(25);
            Near(surface.Opacity, 1, .001, "surface reset after unload");
            Assert(!surface.HasAnimatedProperties, "surface animation clock should be cleared on unload");
            Near(scale.ScaleX, 1, .001, "scale reset after unload");
            Assert(TrackedButtonCount() == 0, "unloaded button should leave the tracked registry");

            host.Children.Add(button);
            Pump(40);
            Near(surface.Opacity, 1, .001, "re-shown button must not stay dim");
            Near(scale.ScaleX, 1, .001, "re-shown button must not stay scaled");
        });

        Test("tracked buttons are released on unload across repeated add/remove cycles", () =>
        {
            var baseline = TrackedButtonCount();
            Assert(baseline == 0, $"tracked button registry should start empty, got {baseline}");
            var peak = baseline;
            for (var i = 0; i < 80; i++)
            {
                var button = new Button
                {
                    Content = $"循环 {i}",
                    Width = 110,
                    Height = 34,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Top,
                };
                host.Children.Add(button);
                Pump(8);
                var enter = new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseEnterEvent };
                // Production can route several enter/focus events before a button is attached;
                // tracking must stay idempotent for the same instance.
                button.RaiseEvent(enter);
                button.RaiseEvent(enter);
                Pump(2);
                Assert(button.ReadLocalValue((DependencyProperty)MotionType.GetField("ButtonWatchedProperty", StaticAny)!.GetValue(null)!) != DependencyProperty.UnsetValue,
                    $"cycle {i}: button never attached on input");
                Assert(TrackedButtonCount() == baseline + 1, $"cycle {i}: duplicate or missing tracking ({TrackedButtonCount()})");
                peak = Math.Max(peak, TrackedButtonCount());
                host.Children.Remove(button);
                Pump(8);
                Assert(TrackedButtonCount() == baseline, $"cycle {i}: unloaded button remained tracked ({TrackedButtonCount()})");
            }
            Assert(peak == baseline + 1, $"tracked registry grew beyond one live button: peak {peak}");
            Assert(TrackedButtonCount() == baseline, "registry did not return to baseline after the cycles");
        });

        Test("turning animations off at runtime settles live buttons, thinking and menu motion", () =>
        {
            var button = AddButton("运行时关闭", 150);
            var surface = ButtonSurface(button);
            var scale = (ScaleTransform)button.RenderTransform;
            ButtonState(button, hovered: true, pressed: false, Const("Hover"));
            Assert(Observe(() => surface.Opacity is > .81 and < .995, 200),
                $"button hover should be observable mid-flight, got {surface.Opacity:0.###}");
            Assert(surface.Opacity is > .81 and < .995, $"button hover should be mid-flight, got {surface.Opacity:0.###}");

            var panel = AddThinking();
            var reveal = Field<Grid>(panel, "RevealHost");
            var arrow = Field<RotateTransform>(panel, "arrow");
            panel.Text = longText(40);
            Pump(50);
            panel.IsExpanded = true;
            Assert(Observe(() => arrow.Angle is > 2 and < 178 && reveal.ActualHeight > 4, 240),
                $"thinking should be observable mid-flight, angle={arrow.Angle:0.#}, height={reveal.ActualHeight:0.#}");
            Assert(arrow.Angle is > 2 and < 178, $"thinking should be mid-flight, angle={arrow.Angle:0.#}");

            var menu = AddModelMenu();
            var menuSurface = Field<Border>(menu, "Surface");
            PillClick(menu);
            Assert(Observe(() => menuSurface.Opacity is > .05 and < .99, 220),
                $"menu open should be observable mid-flight, got opacity={menuSurface.Opacity:0.###}");
            var menuScale = menuSurface.RenderTransform as ScaleTransform
                            ?? throw new Exception("opening menu should own a scale transform");
            Assert(menuSurface.Opacity is > .05 and < .99, $"menu open should be mid-flight, got {menuSurface.Opacity:0.###}");

            SetAnimation(false);
            Pump(25);
            Near(surface.Opacity, 1, .001, "button surface settled after override off");
            Near(scale.ScaleX, 1, .001, "button scale settled after override off");
            Assert(!surface.HasAnimatedProperties, "button surface clock should be released");
            Near(arrow.Angle, 180, .1, "thinking arrow settled after override off");
            Assert(!reveal.HasAnimatedProperties, "thinking height clock should be released");
            Assert(reveal.ActualHeight > 100, $"thinking body should be fully open, got {reveal.ActualHeight:0.#}");
            Near(menuSurface.Opacity, 1, .001, "menu opacity settled after override off");
            Near(menuScale.ScaleX, 1, .001, "menu scale settled after override off");
            Assert(!menuSurface.HasAnimatedProperties, "menu surface clock should be released");
            Assert(Field<Popup>(menu, "Menu").IsOpen, "an open menu should remain open after settling");
        });

        // Thinking chain.
        Test("thinking is hidden when empty and only rotates/expands on request", () =>
        {
            var panel = AddThinking();
            var reveal = Field<Grid>(panel, "RevealHost");
            var arrow = Field<RotateTransform>(panel, "arrow");
            panel.Text = longText(40);
            Pump(50);
            Assert(panel.Visibility == Visibility.Visible, "text should show the thinking header");
            Assert(!panel.IsExpanded, "new reasoning starts collapsed");
            Assert(reveal.Visibility == Visibility.Collapsed, "collapsed body must be hidden");
            Near(arrow.Angle, 0, .01, "collapsed arrow angle");
            panel.Text = "";
            Pump(30);
            Assert(panel.Visibility == Visibility.Collapsed, "empty reasoning must hide the whole panel");
        });

        Test("thinking expand and collapse reverse mid-flight without jumping", () =>
        {
            var panel = AddThinking();
            var reveal = Field<Grid>(panel, "RevealHost");
            var arrow = Field<RotateTransform>(panel, "arrow");
            panel.Text = longText(40);
            Pump(50);
            panel.IsExpanded = true;
            Assert(Observe(() => reveal.ActualHeight is > 4 and < 190 && arrow.Angle is > 2 and < 178, 240),
                $"expand should be observable mid-flight, height={reveal.ActualHeight:0.#}, angle={arrow.Angle:0.#}");
            var h1 = reveal.ActualHeight;
            var a1 = arrow.Angle;
            Assert(h1 > 4 && h1 < 190, $"expand should be mid-flight, height={h1:0.#}");
            Assert(a1 is > 2 and < 178, $"arrow should be rotating, angle={a1:0.#}");
            Pump(280);
            var expandedHeight = reveal.ActualHeight;
            Assert(expandedHeight is > 200 and <= 260, $"expanded height out of bounds: {expandedHeight:0.#}");
            Near(arrow.Angle, 180, .1, "expanded arrow");
            Assert(double.IsNaN(reveal.Height), "completed expand should release the height animation");

            panel.IsExpanded = false;
            Assert(Observe(() => reveal.ActualHeight is > 4 and < 190 && reveal.ActualHeight < expandedHeight - 2, 240),
                $"collapse should be observable mid-flight, height={reveal.ActualHeight:0.#} (expanded {expandedHeight:0.#})");
            var collapsing = reveal.ActualHeight;
            var collapsingAngle = arrow.Angle;
            Assert(collapsing < expandedHeight - 2, $"collapse should have started: {expandedHeight:0.#} -> {collapsing:0.#}");
            panel.IsExpanded = true;
            Assert(Observe(() => reveal.ActualHeight > collapsing + .5, 220),
                $"reversal should move back up from {collapsing:0.#}, latest height={reveal.ActualHeight:0.#}");
            var reversed = reveal.ActualHeight;
            Assert(reversed >= collapsing - 1.5, $"reversal jumped to zero: {collapsing:0.#} -> {reversed:0.#}");
            Assert(reversed <= expandedHeight + 1, $"reversal overshot: {reversed:0.#} > {expandedHeight:0.#}");
            Assert(arrow.Angle >= collapsingAngle - 5, $"arrow reversal jumped: {collapsingAngle:0.#} -> {arrow.Angle:0.#}");
            Pump(300);
            Near(reveal.ActualHeight, expandedHeight, 2, "height restored after reversal");
            Near(arrow.Angle, 180, .1, "arrow restored after reversal");
            Assert(reveal.Visibility == Visibility.Visible, "body stays visible after reversed expand");
        });

        Test("repeated thinking toggles settle on the latest state", () =>
        {
            var panel = AddThinking();
            var reveal = Field<Grid>(panel, "RevealHost");
            var arrow = Field<RotateTransform>(panel, "arrow");
            panel.Text = longText(40);
            Pump(50);
            for (var i = 0; i < 12; i++)
            {
                panel.IsExpanded = !panel.IsExpanded;
                Pump(16);
            }
            panel.IsExpanded = true;
            Pump(320);
            Assert(panel.IsExpanded, "expected expanded");
            Assert(reveal.Visibility == Visibility.Visible, "stale collapse completion hid the body");
            Near(arrow.Angle, 180, .1, "arrow after rapid toggles");
            Assert(reveal.ActualHeight > 100, "body height after rapid toggles");
            Assert(double.IsNaN(reveal.Height), "height should be released after settling");
            panel.IsExpanded = false;
            Pump(320);
            Assert(reveal.Visibility == Visibility.Collapsed, "final collapsed state should hide body");
            Near(arrow.Angle, 0, .1, "final arrow after rapid toggles");
            Assert(double.IsNaN(reveal.Height), "collapsed height should be released");
        });

        Test("replacing reasoning text collapses the body instead of replaying the old chain", () =>
        {
            var panel = AddThinking();
            var reveal = Field<Grid>(panel, "RevealHost");
            var arrow = Field<RotateTransform>(panel, "arrow");
            panel.Text = longText(40);
            Pump(50);
            panel.IsExpanded = true;
            Pump(320);
            Assert(reveal.ActualHeight > 100, "precondition: expanded");
            panel.Text = "完全不同的一段新思考。\n第二行。";
            Assert(!panel.IsExpanded, "a non-append snapshot must not retain the old expanded state");
            Pump(40);
            Assert(reveal.ActualHeight < 200, "replace should be collapsing");
            Pump(300);
            Assert(reveal.Visibility == Visibility.Collapsed, "replaced reasoning should be collapsed");
            Near(arrow.Angle, 0, .1, "replaced reasoning arrow");
        });

        Test("streaming reasoning respects a scrolled-up reader and follows the tail when at the end", () =>
        {
            var panel = AddThinking();
            var scroller = Field<ScrollViewer>(panel, "Scroller");
            panel.Text = longText(70);
            Pump(60);
            panel.IsExpanded = true;
            Pump(340);
            Assert(scroller.ScrollableHeight > 300, $"precondition: body must scroll, scrollable={scroller.ScrollableHeight:0.#}");
            scroller.ScrollToVerticalOffset(40);
            Pump(50);
            var reading = scroller.VerticalOffset;
            Assert(reading > 10, $"precondition: reading offset={reading:0.#}");
            var beforeExtent = scroller.ScrollableHeight;
            panel.Text += "\n" + longText(10, 100);
            Pump(3);
            Assert(panel.IsExpanded, "streaming must keep the body expanded");
            Pump(80);
            Assert(scroller.ScrollableHeight > beforeExtent + 20, "new reasoning should extend the body");
            Near(scroller.VerticalOffset, reading, 2.5, "reading position after append");
            Assert(scroller.VerticalOffset < scroller.ScrollableHeight - 8, "append must not yank to the end");

            scroller.ScrollToEnd();
            Pump(50);
            Assert(scroller.VerticalOffset >= scroller.ScrollableHeight - 4, "precondition: scrolled to end");
            panel.Text += "\n" + longText(8, 300);
            Pump(120);
            Assert(scroller.VerticalOffset >= scroller.ScrollableHeight - 8, "at-end reader should keep following the appended reasoning");
        });

        Test("thinking collapses immediately when animations are off", () =>
        {
            SetAnimation(false);
            var panel = AddThinking();
            var reveal = Field<Grid>(panel, "RevealHost");
            var arrow = Field<RotateTransform>(panel, "arrow");
            panel.Text = longText(40);
            Pump(40);
            panel.IsExpanded = true;
            Pump(30);
            Assert(reveal.Visibility == Visibility.Visible, "reduced motion expand should be visible");
            Near(arrow.Angle, 180, .01, "reduced motion arrow");
            Assert(!reveal.HasAnimatedProperties && !arrow.HasAnimatedProperties, "no reveal timeline when animations are off");
            Assert(double.IsNaN(reveal.Height), "reduced motion should not pin height");
            panel.IsExpanded = false;
            Pump(30);
            Assert(reveal.Visibility == Visibility.Collapsed, "reduced motion collapse should be immediate");
            Near(arrow.Angle, 0, .01, "reduced motion collapsed arrow");
            Assert(!reveal.HasAnimatedProperties && !arrow.HasAnimatedProperties, "no collapse timeline when animations are off");
        });

        // Composer focus border and composer growth rely on shared motion primitives; the visual
        // behaviour is covered by the Storyboard-free Primitive checks above and by the Markdown
        // streaming checks below.

        // Conversation scroll affordance: the jump pill appears only after explicit reader intent.
        Test("jump-to-latest is offered only after the reader leaves the tail", () =>
        {
            var method = typeof(MainWindow).GetMethod("ShouldOfferJumpToLatest", StaticAny)
                         ?? throw new Exception("MainWindow.ShouldOfferJumpToLatest not found");
            bool Offer(bool following, bool follow, bool atEnd) =>
                (bool)method.Invoke(null, new object[] { following, follow, atEnd })!;

            Assert(!Offer(true, true, false), "queued follow during stream growth must not flash the pill");
            Assert(!Offer(true, true, true), "following at the tail hides the pill");
            Assert(Offer(true, false, false), "reader scrolled up away from the tail should see the pill");
            Assert(!Offer(true, false, true), "reader back at the tail hides the pill");
            Assert(!Offer(false, false, false), "non-conversation pages never show the pill");
            Assert(!Offer(false, true, false), "non-conversation pages never show the pill even while following");
        });

        // Markdown streaming.
        Test("plain pending bubble stream fades only appended text and keeps earlier runs", () =>
        {
            var view = AddMarkdown(compact: true);
            view.PlainMode = true;
            Pump(60);
            var inline = Field<TextBlock>(view, "InlineText");
            var doc = Field<FlowDocumentScrollViewer>(view, "DocViewer");
            view.Text = "你好";
            Pump(60);
            Assert(inline.Visibility == Visibility.Visible && doc.Visibility == Visibility.Collapsed, "plain text should use InlineText");
            Assert(PlainText(inline) == "你好", $"inline text={PlainText(inline)}");
            var first = inline.Inlines.FirstInline;
            Assert(first is Run, "first plain run missing");
            view.Text = "你好，世界";
            Pump(60);
            Assert(inline.Inlines.Count == 2, $"expected 2 runs after first append, got {inline.Inlines.Count}");
            Assert(ReferenceEquals(inline.Inlines.FirstInline, first), "existing plain run was rebuilt");
            var appended = inline.Inlines.LastInline as Run;
            Assert(appended != null && appended.Text == "，世界", "appended run text wrong");
            Assert(appended!.Foreground is SolidColorBrush, "appended run should own its fading brush");
            view.Text = "你好，世界！继续";
            Pump(240);
            Assert(inline.Inlines.Count == 3, $"expected 3 runs, got {inline.Inlines.Count}");
            Assert(ReferenceEquals(inline.Inlines.FirstInline, first), "earlier run changed on later append");
            Assert(PlainText(inline) == "你好，世界！继续", "final plain text wrong");
            Pump(200);
            var last = inline.Inlines.LastInline as Run;
            Near(((SolidColorBrush)last!.Foreground).Color.A / 255.0, 1, .02, "new text should reach full opacity");
        });

        Test("pending plain stream stays literal and the final rich render resolves markdown", () =>
        {
            var view = AddMarkdown(compact: true);
            view.PlainMode = true;
            Pump(60);
            var inline = Field<TextBlock>(view, "InlineText");
            var doc = Field<FlowDocumentScrollViewer>(view, "DocViewer");
            var full = "设函数 $f(x) = x^2 + 1$，求导数为 $f'(x) = 2x$。**结论** 稳定。";
            var cursor = 0;
            while (cursor < full.Length)
            {
                cursor = Math.Min(full.Length, cursor + 7);
                view.Text = full[..cursor];
                Pump(3);
            }
            Pump(60);
            Assert(doc.Visibility == Visibility.Collapsed, "pending stream must stay on the plain path");
            Assert(inline.Visibility == Visibility.Visible, "pending plain text should be visible");
            Assert(PlainText(inline) == full, $"pending stream must stay literal, got '{PlainText(inline)}'");
            // Let the completed message take the rich document path so both the text and the
            // formula images can be compared against the original full renderer's output.
            view.Compact = false;
            view.PlainMode = false;
            Pump(160);
            Assert(doc.Visibility == Visibility.Visible, "completed message should switch to the rich document");
            Assert(inline.Visibility == Visibility.Collapsed, "plain view should be hidden after rich render");
            var formulas = InlineFormulaContainers(doc.Document);
            Assert(formulas.Count >= 2, $"expected 2 inline formula images, got {formulas.Count}");
            var text = DocumentText(doc.Document);
            Assert(!text.Contains('$'), $"raw $ leaked into rendered text: {text}");
            Assert(!text.Contains("**"), $"raw bold markers leaked into rendered text: {text}");
            Assert(text.Contains("结论") && text.Contains("稳定"), "bold content missing from rendered text");
        });

        Test("rich markdown always matches a single-shot render across chunk boundaries", () =>
        {
            // Rich markdown is never incrementally parsed: every update rebuilds from the full
            // source. Feeding the same document one character at a time must therefore end in the
            // exact same tree as rendering it once (bold split across chunks, fences, lists, math).
            var full = "## 跨片段\n\n设 $a^2 + b^2$ 为 **粗体结论** 的依据，公式 $x_{i} + y$ 稳定。\n\n" +
                       "**分\n段粗体** 与 `code` 以及列表：\n\n- 列表一：$x$ 的系数\n- 列表二：常数项\n\n" +
                       "$$\\int_0^1 x^2 dx$$\n\n```csharp\nvar a = 1;\nvar b = 2;\n```\n\n结尾 **稳定**。";
            var reference = AddMarkdown(compact: false);
            Pump(50);
            reference.Text = full;
            Pump(180);
            var expectedDoc = Field<FlowDocumentScrollViewer>(reference, "DocViewer").Document;
            var expectedText = DocumentText(expectedDoc);

            var view = AddMarkdown(compact: false);
            Pump(60);
            var doc = Field<FlowDocumentScrollViewer>(view, "DocViewer");
            var cursor = 0;
            while (cursor < full.Length)
            {
                cursor = Math.Min(full.Length, cursor + 5);
                view.Text = full[..cursor];
                Pump(3);
            }
            Pump(160);
            Assert(doc.Visibility == Visibility.Visible, "rich view should be visible");
            var actualDoc = doc.Document;
            Assert(DocumentText(actualDoc) == expectedText, "chunked full renders differed from the single-shot render");
            Assert(!expectedText.Contains("**") && !expectedText.Contains('$'), "markers leaked into the document");
            Assert(InlineFormulaContainers(actualDoc).Count == InlineFormulaContainers(expectedDoc).Count,
                "inline formula count differed from the single-shot render");
            Assert(DisplayFormulaBlocks(actualDoc).Count == DisplayFormulaBlocks(expectedDoc).Count,
                "display formula count differed from the single-shot render");
            Assert(InlineFormulaContainers(actualDoc).Count >= 3, "expected inline formulas after the rich render");
        });

        Test("long pending plain stream keeps the Run list bounded and its text intact", () =>
        {
            var view = AddMarkdown(compact: true);
            view.PlainMode = true;
            Pump(50);
            var inline = Field<TextBlock>(view, "InlineText");
            var full = BuildLongMarkdown(40);
            var maxRuns = 0;
            var cursor = 0;
            while (cursor < full.Length)
            {
                cursor = Math.Min(full.Length, cursor + 17);
                view.Text = full[..cursor];
                Pump(2);
                maxRuns = Math.Max(maxRuns, inline.Inlines.Count);
            }
            Pump(80);
            Assert(PlainText(inline) == full, "bounded plain runs lost or duplicated streamed text");
            Assert(maxRuns <= 12, $"plain Run count should stay bounded at 12, saw {maxRuns}");
            Assert(maxRuns == 12, $"expected the bound to be exercised, saw at most {maxRuns} runs");
        });

        Test("long streamed markdown ends in the same stable document as a single render", () =>
        {
            var full = BuildLongMarkdown(40);
            var reference = AddMarkdown(compact: false);
            Pump(50);
            reference.Text = full;
            Pump(200);
            var expectedDoc = Field<FlowDocumentScrollViewer>(reference, "DocViewer").Document;
            var expectedText = DocumentText(expectedDoc);
            var expectedInline = InlineFormulaContainers(expectedDoc);
            var expectedDisplay = DisplayFormulaBlocks(expectedDoc);
            Assert(expectedInline.Count >= 20, $"reference expected many inline formulas, got {expectedInline.Count}");
            Assert(expectedDisplay.Count >= 1, $"reference expected a display formula, got {expectedDisplay.Count}");

            var view = AddMarkdown(compact: false);
            Pump(60);
            var doc = Field<FlowDocumentScrollViewer>(view, "DocViewer");
            var inline = Field<TextBlock>(view, "InlineText");
            view.PlainMode = true;
            Pump(20);
            var firstCut = full.IndexOf("第 08 段", StringComparison.Ordinal);
            Assert(firstCut > 200, "test fixture cut point missing");
            var cursor = 0;
            while (cursor < firstCut)
            {
                cursor = Math.Min(firstCut, cursor + 23);
                view.Text = full[..cursor];
                Pump(2);
            }
            Pump(80);
            Assert(doc.Visibility == Visibility.Collapsed && inline.Visibility == Visibility.Visible,
                "a pending stream should stay on the plain path");
            while (cursor < full.Length)
            {
                cursor = Math.Min(full.Length, cursor + 23);
                view.Text = full[..cursor];
                Pump(2);
            }
            Pump(80);
            Assert(PlainText(inline) == full, "pending long stream should contain all text literally");
            view.PlainMode = false;
            Pump(220);
            Assert(doc.Visibility == Visibility.Visible && inline.Visibility == Visibility.Collapsed,
                "completed long stream should switch to the rich document");
            var finalDoc = doc.Document;
            var text = DocumentText(finalDoc);
            var finalInline = InlineFormulaContainers(finalDoc);
            var finalDisplay = DisplayFormulaBlocks(finalDoc);
            Assert(text.Contains("第 01 段") && text.Contains("第 40 段"), "long answer is missing paragraphs");
            Assert(!text.Contains("**"), "unfinished bold markers leaked into the final document");
            Assert(!text.Contains('$'), "unfinished math markers leaked into the final document");
            Assert(text == expectedText, "final streamed document differs from the single-shot render");
            Assert(finalInline.Count == expectedInline.Count, "final inline formula count differs from the single-shot render");
            Assert(finalDisplay.Count == expectedDisplay.Count, "final display formula count differs from the single-shot render");
            Assert(finalInline.Count >= 20, $"expected many inline formulas, got {finalInline.Count}");
        });

        Test("streaming markdown does not animate new text when animations are off", () =>
        {
            SetAnimation(false);
            var view = AddMarkdown(compact: true);
            view.PlainMode = true;
            Pump(60);
            var inline = Field<TextBlock>(view, "InlineText");
            view.Text = "减少动画";
            Pump(40);
            view.Text = "减少动画，继续追加";
            Pump(40);
            var runs = inline.Inlines.OfType<Run>().ToList();
            Assert(runs.Count == 2, $"expected 2 runs, got {runs.Count}");
            foreach (var run in runs)
            {
                Assert(run.Foreground is SolidColorBrush brush && !brush.HasAnimatedProperties, "plain run should not carry a color animation");
                Near(((SolidColorBrush)run.Foreground).Color.A / 255.0, 1, .01, "plain run opacity");
            }
            var view2 = AddMarkdown(compact: false);
            Pump(40);
            view2.Text = "公式 $a+b$ 已经完成。";
            Pump(80);
            var doc = Field<FlowDocumentScrollViewer>(view2, "DocViewer");
            foreach (var container in InlineFormulaContainers(doc.Document))
                Assert(container.Child is Image image && !image.HasAnimatedProperties, "formula image should not animate when animations are off");
            Assert(!doc.HasAnimatedProperties, "document viewer should not animate when animations are off");
        });

        // Model menu popup open/close/reverse.
        Test("model popup follows the pill", ModelPopupPosition);
        Test("model menu opens in 160ms and closes before popping out", () =>
        {
            var menu = AddModelMenu();
            var popup = Field<Popup>(menu, "Menu");
            var surface = Field<Border>(menu, "Surface");
            Assert(!popup.IsOpen, "popup should start closed");
            PillClick(menu);
            Assert(Observe(() =>
            {
                var openScale = surface.RenderTransform as ScaleTransform;
                return surface.Opacity is > .02 and < .98 && openScale != null && openScale.ScaleX is > .9655 and < .999;
            }, 220), $"open should be observable mid-flight, opacity={surface.Opacity:0.###}, scale={(surface.RenderTransform as ScaleTransform)?.ScaleX:0.###}");
            Assert(popup.IsOpen, "popup should be open");
            var opening = surface.Opacity;
            var scale = surface.RenderTransform as ScaleTransform;
            Assert(opening is > .02 and < .98, $"open fade should be mid-flight, got {opening:0.###}");
            Assert(scale != null && scale.ScaleX is > .9655 and < .999, $"open scale should be mid-flight, got {scale?.ScaleX:0.###}");
            Pump(200);
            Near(surface.Opacity, 1, .01, "open opacity");
            Assert(scale != null, "open scale missing");
            Near(scale!.ScaleX, 1, .001, "open scale");
            Near(surface.RenderTransformOrigin.X, .85, .001, "scale origin x");
            Near(surface.RenderTransformOrigin.Y, 1, .001, "scale origin y");

            Invoke(menu, "Close", true);
            Assert(Observe(() => popup.IsOpen && surface.Opacity is > .02 and < .98, 200),
                $"close fade should be observable mid-flight, open={popup.IsOpen}, opacity={surface.Opacity:0.###}");
            Assert(popup.IsOpen, "popup must stay open while the 160ms fade runs");
            var closing = surface.Opacity;
            Assert(closing is > .02 and < .98, $"close fade should be mid-flight, got {closing:0.###}");
            Pump(210);
            Assert(!popup.IsOpen, "popup should be closed after the fade");
            Near(surface.Opacity, 1, .01, "closed opacity reset");
            if (surface.RenderTransform is ScaleTransform reset) Near(reset.ScaleX, 1, .001, "closed scale reset");
        });

        Test("model menu close can be reversed while the fade is in flight", () =>
        {
            var menu = AddModelMenu();
            var popup = Field<Popup>(menu, "Menu");
            var surface = Field<Border>(menu, "Surface");
            PillClick(menu);
            Pump(220);
            Assert(popup.IsOpen, "precondition: open");
            Invoke(menu, "Close", true);
            Assert(Observe(() => surface.Opacity is > .02 and < .98, 200),
                $"precondition: closing should be observable mid-flight, opacity={surface.Opacity:0.###}");
            var closing = surface.Opacity;
            Assert(closing is > .02 and < .98, $"precondition: closing mid-flight, got {closing:0.###}");
            PillClick(menu);
            Pump(12);
            Assert(popup.IsOpen, "reopen must keep the popup open");
            var reversed = surface.Opacity;
            Assert(reversed >= closing - .04, $"reopen jumped backwards: {closing:0.###} -> {reversed:0.###}");
            Pump(250);
            Assert(popup.IsOpen, "stale close completion must not close the reopened popup");
            Near(surface.Opacity, 1, .01, "reopened opacity");
            if (surface.RenderTransform is ScaleTransform scale) Near(scale.ScaleX, 1, .001, "reopened scale");
        });

        Test("model menu snaps open and closed when animations are disabled", () =>
        {
            SetAnimation(false);
            var menu = AddModelMenu();
            var popup = Field<Popup>(menu, "Menu");
            var surface = Field<Border>(menu, "Surface");
            PillClick(menu);
            Pump(25);
            Assert(popup.IsOpen, "reduced-motion open should show popup");
            Near(surface.Opacity, 1, .001, "reduced-motion open opacity");
            Assert(!surface.HasAnimatedProperties, "reduced-motion open must not animate");
            if (surface.RenderTransform is ScaleTransform openScale) Near(openScale.ScaleX, 1, .001, "reduced-motion open scale");
            Invoke(menu, "Close", true);
            Pump(20);
            Assert(!popup.IsOpen, "reduced-motion close should be immediate");
            Near(surface.Opacity, 1, .001, "reduced-motion closed opacity");
        });

        // Follow-up: composer height frame, send/stop handoff, jump policy and render cadence.
        Test("composer frame tweens height while native composer and siblings stay put", () =>
        {
            var setup = AddComposerHost();
            var motion = setup.Motion;
            Pump(60);
            Assert(!motion.IsAnimating, "composer frame should start settled");
            Near(motion.FrameHeight, 44, 1.3, "initial frame height");
            Near(motion.NativeHeight, 44, 1.3, "initial native height");
            Near(setup.Below.TranslatePoint(new Point(0, 0), setup.Root).Y, 20 + 44, 1.8, "initial sibling top");

            // 1. Native growth reaches final layout immediately; only the frame's own Height lags.
            setup.Target.Height = 132;
            Assert(Observe(() => motion.IsAnimating && motion.FrameHeight is > 96 and < 130, 150),
                $"height tween should be visible mid-flight: animating={motion.IsAnimating}, frame={motion.FrameHeight:0.#}, native={motion.NativeHeight:0.#}");
            var mid = motion.FrameHeight;
            Assert(mid is > 96 and < 130, $"frame should lag behind native growth, got {mid:0.#}");
            Near(setup.Target.ActualHeight, 132, 1.5, "native height should reach its final value immediately");
            Near(setup.Below.TranslatePoint(new Point(0, 0), setup.Root).Y, 20 + 132, 2.0,
                "following sibling should use native layout, not the frame tween");
            Assert(Math.Abs(Canvas.GetTop(setup.Frame) - 20) < 1.2, "frame top should stay anchored to the composer top");
            Near(motion.TargetRect.Height, 132, 1.5, "target rect should track native height");

            // 2. Mid-flight reversal starts from the frame's visible height, not from 44 or 132.
            var before = motion.FrameHeight;
            setup.Target.Height = 76;
            Pump(18);
            var reversed = motion.FrameHeight;
            Assert(Math.Abs(reversed - before) < 32, $"reversal jumped: {before:0.#} -> {reversed:0.#}");
            Assert(reversed is > 75 and < 132, $"reversed frame should be between old and new height, got {reversed:0.#}");
            Assert(motion.IsAnimating, "frame should still be animating after the reversal");
            Pump(28);
            var later = motion.FrameHeight;
            Assert(later < reversed + .6, $"frame moving toward 76 should not rise after reversal: {reversed:0.#} -> {later:0.#}");
            Pump(230);
            Near(motion.FrameHeight, 76, 1.5, "reversed target height");
            Assert(!motion.IsAnimating, "frame should settle after the reversal");

            // 3. Explicit Snap cancels a growth tween at the native target.
            setup.Target.Height = 132;
            Assert(Observe(() => motion.IsAnimating && motion.FrameHeight is > 60 and < 131, 150),
                $"precondition: growth tween should be in flight, frame={motion.FrameHeight:0.#}");
            motion.Snap();
            Assert(!motion.IsAnimating, "Snap should cancel the height timeline");
            Near(motion.FrameHeight, 132, 1.3, "Snap should land on the native height");
            Near(motion.NativeHeight, 132, 1.3, "native height at snap target");

            // 4. Reduced motion snaps every height change with no animation clock.
            SetAnimation(false);
            setup.Target.Height = 60;
            Pump(45);
            Near(motion.FrameHeight, 60, 1.3, "animations-off height should snap");
            Assert(!motion.IsAnimating, "animations-off height change must not animate");
            Assert(!setup.Frame.HasAnimatedProperties, "animations-off frame must not carry an animation clock");
            SetAnimation(true);

            // 5. Width change: the frame must snap rather than slide sideways or lag vertically.
            var snappedBefore = motion.SnappedChanges;
            setup.Root.Width = 300;
            Pump(60);
            Assert(motion.SnappedChanges > snappedBefore, "width change should take the snap path");
            Near(motion.TargetRect.Width, 300, 1.6, "frame target width should follow the new slot width");
            Near(motion.FrameHeight, 60, 1.3, "width snap keeps the native height");
            Assert(!motion.IsAnimating, "width change must not start a height tween");

            // 6. Slot move (e.g. a permission card appearing): snap Top with the composer.
            setup.Top.Height = 36;
            Pump(60);
            Near(motion.TargetRect.Y, 36, 1.8, "slot move should update the frame top");
            Near(Canvas.GetTop(setup.Frame), 36, 1.8, "frame should snap to the moved slot");
            Near(motion.FrameHeight, 60, 1.3, "slot move should keep the native height");
            Assert(!motion.IsAnimating, "slot move must not slide the frame");
        });

        Test("bottom-anchored composer frame moves top and height together with a fixed bottom", () =>
        {
            // Real chat geometry: a star row above and an Auto row at the bottom holding the
            // composer. Growing moves native Top up and Height up by the same amount, so the
            // bottom edge stays fixed; the outer frame must animate both Top and Height together.
            var setup = AddAnchoredComposerHost();
            var motion = setup.Motion;
            Pump(60);
            Assert(!motion.IsAnimating, "anchored frame should start settled");
            Near(motion.FrameHeight, 44, 1.5, "initial anchored height");
            Near(motion.FrameTop, 264, 2.2, "initial anchored top");
            Near(motion.TargetBottom, 308, 2.2, "initial native bottom");
            Near(motion.FrameBottom, motion.TargetBottom, 1.3, "initial frame bottom should match the fixed native bottom");
            var fixedBottom = setup.Target.TranslatePoint(new Point(0, setup.Target.ActualHeight), setup.Root).Y;
            Near(fixedBottom, 308, 2.2, "native bottom is fixed by the bottom Auto row");

            // 1. Grow 44 → 132: native layout resolves immediately, frame Top and Height tween.
            setup.Target.Height = 132;
            Assert(Observe(() => motion.IsAnimating && motion.AnimatedBottomAnchoredChanges >= 1 && motion.FrameHeight is > 74 and < 126, 160),
                $"bottom-anchored tween should be visible mid-flight: animating={motion.IsAnimating}, top={motion.FrameTop:0.#}, height={motion.FrameHeight:0.#}, bottom={motion.FrameBottom:0.#}, anchored={motion.AnimatedBottomAnchoredChanges}");
            var growTop = motion.FrameTop;
            var growHeight = motion.FrameHeight;
            Assert(growTop is > 176 and < 264, $"frame top should be moving up mid-flight, got {growTop:0.#}");
            Assert(growHeight is > 46 and < 130, $"frame height should be growing mid-flight, got {growHeight:0.#}");
            Near(growTop + growHeight, fixedBottom, 1.0, "frame bottom mid-flight while growing");
            Near(motion.FrameBottom, fixedBottom, 1.0, "FrameBottom mid-flight while growing");
            Near(setup.Target.TranslatePoint(new Point(0, 0), setup.Root).Y, 176, 2.2, "native top should reach its final position immediately");
            Near(setup.Target.TranslatePoint(new Point(0, setup.Target.ActualHeight), setup.Root).Y, fixedBottom, 2.2, "native bottom stays fixed during growth");

            // 2. Reverse while growing: clear the draft mid-tween; Top starts moving down and
            // Height starts shrinking from their on-screen values, with the bottom still pinned.
            setup.Target.Height = 44;
            Pump(22);
            Assert(motion.IsAnimating, "reversing growth mid-flight should remain animated");
            Near(motion.FrameBottom, fixedBottom, 1.1, "frame bottom stays fixed on growth→shrink reversal");
            Assert(motion.FrameTop > growTop - .6, $"top should start moving back down from {growTop:0.#}, got {motion.FrameTop:0.#}");
            Assert(motion.FrameHeight < growHeight + .6, $"height should start shrinking from {growHeight:0.#}, got {motion.FrameHeight:0.#}");
            Pump(250);
            Assert(!motion.IsAnimating, "reversed shrink should settle");
            Near(motion.FrameTop, 264, 2.0, "frame top settles back at 264");
            Near(motion.FrameHeight, 44, 1.5, "frame height settles back at 44");
            Near(motion.FrameBottom, fixedBottom, 1.2, "frame bottom after reversed shrink");

            // 3. Grow fully while tracing every rendered frame: the top edge moves up, the
            // height grows, and the bottom edge must not drift on any intermediate frame.
            setup.Target.Height = 132;
            var growTrace = TraceFrames(motion, 340);
            Assert(!motion.IsAnimating, "full growth should settle");
            Near(motion.FrameTop, 176, 2.0, "frame top after full growth");
            Near(motion.FrameHeight, 132, 1.6, "frame height after full growth");
            Near(motion.FrameBottom, fixedBottom, 1.2, "frame bottom after full growth");
            var growMoving = growTrace.Where(s => s.Height is > 48 and < 128).ToList();
            Assert(growMoving.Count >= 3, $"growth should be observed across several rendered frames, got {growMoving.Count}");
            var growDeviation = growTrace.Max(s => Math.Abs(s.Bottom - fixedBottom));
            Assert(growDeviation <= 1.0, $"bottom edge should stay fixed on every growth frame, max deviation {growDeviation:0.###}");
            for (var i = 1; i < growTrace.Count; i++)
            {
                Assert(growTrace[i].Top <= growTrace[i - 1].Top + .35, $"growth top should never move back down: frame {i} {growTrace[i - 1].Top:0.##}→{growTrace[i].Top:0.##}");
                Assert(growTrace[i].Height >= growTrace[i - 1].Height - .35, $"growth height should never shrink: frame {i} {growTrace[i - 1].Height:0.##}→{growTrace[i].Height:0.##}");
            }

            // 3b. Shrink mid-flight and reverse back to growth, tracing every frame across the
            // reversal; both the shrinking and the resumed growth keep the bottom edge pinned.
            setup.Target.Height = 44;
            Assert(Observe(() => motion.IsAnimating && motion.FrameHeight is > 50 and < 104, 160),
                $"shrink tween should be visible mid-flight, top={motion.FrameTop:0.#}, height={motion.FrameHeight:0.#}");
            var shrinkTop = motion.FrameTop;
            var shrinkHeight = motion.FrameHeight;
            Assert(shrinkTop is > 176 and < 264, $"frame top should be moving down mid-shrink, got {shrinkTop:0.#}");
            Near(shrinkTop + shrinkHeight, fixedBottom, 1.0, "frame bottom mid-flight while shrinking");
            setup.Target.Height = 132;
            Pump(24);
            Assert(motion.IsAnimating, "reversing shrink mid-flight should remain animated");
            Near(motion.FrameBottom, fixedBottom, 1.1, "frame bottom stays fixed on shrink→growth reversal");
            Assert(motion.FrameTop < shrinkTop + .6, $"top should start moving back up from {shrinkTop:0.#}, got {motion.FrameTop:0.#}");
            Assert(motion.FrameHeight > shrinkHeight - .6, $"height should start growing from {shrinkHeight:0.#}, got {motion.FrameHeight:0.#}");
            var reverseTrace = TraceFrames(motion, 140);
            var reverseDeviation = reverseTrace.Max(s => Math.Abs(s.Bottom - fixedBottom));
            Assert(reverseDeviation <= 1.0, $"bottom edge should stay fixed on every reversal frame, max deviation {reverseDeviation:0.###}");
            Assert(reverseTrace[^1].Top < shrinkTop - 2 && reverseTrace[^1].Height > shrinkHeight + 2,
                $"reversed growth should make visible progress: top {shrinkTop:0.#}→{reverseTrace[^1].Top:0.#}, height {shrinkHeight:0.#}→{reverseTrace[^1].Height:0.#}");
            Pump(240);
            Assert(!motion.IsAnimating, "reversed growth should settle");
            Near(motion.FrameTop, 176, 2.0, "frame top after shrink→growth reversal");
            Near(motion.FrameHeight, 132, 1.6, "frame height after shrink→growth reversal");
            Near(motion.FrameBottom, fixedBottom, 1.2, "frame bottom after shrink→growth reversal");

            // 3c. Uninterrupted shrink traced frame by frame: top moves down, height shrinks,
            // bottom never drifts. Then return to 132 for the stop-table check.
            setup.Target.Height = 44;
            var shrinkTrace = TraceFrames(motion, 340);
            Assert(!motion.IsAnimating, "full shrink should settle");
            var shrinkMoving = shrinkTrace.Where(s => s.Height is > 48 and < 128).ToList();
            Assert(shrinkMoving.Count >= 3, $"shrink should be observed across several rendered frames, got {shrinkMoving.Count}");
            var shrinkDeviation = shrinkTrace.Max(s => Math.Abs(s.Bottom - fixedBottom));
            Assert(shrinkDeviation <= 1.0, $"bottom edge should stay fixed on every shrink frame, max deviation {shrinkDeviation:0.###}");
            for (var i = 1; i < shrinkTrace.Count; i++)
            {
                Assert(shrinkTrace[i].Top >= shrinkTrace[i - 1].Top - .35, $"shrink top should never move back up: frame {i} {shrinkTrace[i - 1].Top:0.##}→{shrinkTrace[i].Top:0.##}");
                Assert(shrinkTrace[i].Height <= shrinkTrace[i - 1].Height + .35, $"shrink height should never grow: frame {i} {shrinkTrace[i - 1].Height:0.##}→{shrinkTrace[i].Height:0.##}");
            }
            Near(motion.FrameTop, 264, 2.0, "frame top after full shrink");
            Near(motion.FrameHeight, 44, 1.5, "frame height after full shrink");
            Near(motion.FrameBottom, fixedBottom, 1.2, "frame bottom after full shrink");
            setup.Target.Height = 132;
            Pump(270);
            Assert(!motion.IsAnimating, "regrowth before Snap should settle");

            // 4. Stop/table while bottom-anchored: Snap (what the motion-setting handler calls)
            // cancels both Top and Height timelines and lands on the native bounds, bottom fixed.
            setup.Target.Height = 60;
            Assert(Observe(() => motion.IsAnimating && motion.FrameHeight is > 64 and < 126, 160),
                $"precondition: anchored shrink should be in flight, top={motion.FrameTop:0.#}, height={motion.FrameHeight:0.#}");
            motion.Snap();
            Assert(!motion.IsAnimating, "Snap should stop the bottom-anchored tween");
            Assert(!setup.Frame.HasAnimatedProperties, "Snap should clear both Top and Height clocks");
            Near(motion.FrameTop, 248, 2.0, "Snap should land Top on the native position");
            Near(motion.FrameHeight, 60, 1.5, "Snap should land Height on the native height");
            Near(motion.FrameBottom, fixedBottom, 1.2, "Snap should keep the bottom fixed");

            // 5. Reduced motion: both Top and Height snap with no animation clock.
            SetAnimation(false);
            var anchoredBefore = motion.AnimatedBottomAnchoredChanges;
            setup.Target.Height = 132;
            Pump(50);
            Near(motion.FrameTop, 176, 2.0, "animations-off anchored top should snap");
            Near(motion.FrameHeight, 132, 1.6, "animations-off anchored height should snap");
            Near(motion.FrameBottom, fixedBottom, 1.2, "animations-off anchored bottom");
            Assert(!motion.IsAnimating, "animations-off anchored change must not animate");
            Assert(motion.AnimatedBottomAnchoredChanges == anchoredBefore, "animations-off change must not count an anchored tween");
            Assert(!setup.Frame.HasAnimatedProperties, "animations-off anchored frame must not carry an animation clock");
            Console.WriteLine($"      anchored trace: growth {growTrace.Count} frames max bottom drift {growDeviation:0.###}px; reversal {reverseTrace.Count} frames {reverseDeviation:0.###}px; shrink {shrinkTrace.Count} frames {shrinkDeviation:0.###}px");
            SetAnimation(true);
        });

        Test("switching from chat to task restores automatic width without a send/stop transition", () =>
        {
            var pair = AddHandoff();
            pair.Send.Width = 34;
            pair.Handoff.Sync(false, false);
            pair.Root.UpdateLayout();
            Near(pair.Root.ActualWidth, 34, 1, "chat arrow slot");
            pair.Send.Width = double.NaN;
            pair.Send.Content = "提交任务   ↗";
            pair.Send.Padding = new Thickness(22, 10, 22, 10);
            pair.Handoff.Sync(false, false);
            pair.Root.UpdateLayout();
            Assert(double.IsNaN(pair.Root.Width) && pair.Root.ActualWidth > 86,
                $"task button clipped to {pair.Root.ActualWidth}");
            pair.Send.Width = 34;
            pair.Handoff.Sync(false, false);
            pair.Root.UpdateLayout();
            Near(pair.Root.ActualWidth, 34, 1, "return to chat");
        });

        Test("send/stop handoff makes the incoming action live before the 120ms crossfade", () =>
        {
            var pair = AddHandoff();
            var handoff = pair.Handoff;
            pair.Send.IsEnabled = false; // business enablement stays with RefreshInput
            handoff.Sync(false, false);
            Assert(handoff.SendActive && !handoff.StopActive, "initial state should be send");
            Assert(pair.Send.Visibility == Visibility.Visible && pair.Stop.Visibility == Visibility.Collapsed,
                "initial send should be the only visible action");
            Assert(pair.Send.IsHitTestVisible && !pair.Stop.IsHitTestVisible && !pair.Stop.IsEnabled,
                "hidden stop should be inert and disabled; send should be hittable");
            Assert(!pair.Send.IsEnabled, "handoff must not re-enable the send button");
            Near(pair.Root.Width, 86, 1.5, "initial slot width should be the send action's width");

            handoff.Sync(true, true);
            Assert(!handoff.SendActive && handoff.StopActive, "business state should switch before the fade starts");
            Near(pair.Root.Width, 34, 1.5, "slot should take the stop width on the first frame, not after the fade");
            Assert(pair.Stop.Visibility == Visibility.Visible && pair.Stop.IsEnabled && pair.Stop.IsHitTestVisible,
                "incoming stop should be visible, enabled and hittable immediately");
            Assert(!pair.Send.IsHitTestVisible, "outgoing send must be inert on the first frame");
            Assert(pair.Send.Visibility == Visibility.Visible && pair.Stop.Visibility == Visibility.Visible,
                "both actions should overlap while fading");
            Assert(Observe(() => pair.Send.Opacity is > .03 and < .97 && pair.Stop.Opacity is > .03 and < .97, 150),
                $"crossfade should be observable: send={pair.Send.Opacity:0.###}, stop={pair.Stop.Opacity:0.###}");
            Assert(pair.Stop.IsHitTestVisible && pair.Stop.IsEnabled && !pair.Send.IsHitTestVisible,
                "stop should stay live while its fade-in is in flight");
            Assert(handoff.Transitions == 1, $"expected 1 animated transition, got {handoff.Transitions}");
            Pump(220);
            Assert(pair.Stop.Visibility == Visibility.Visible && pair.Send.Visibility == Visibility.Collapsed,
                "send should collapse after the handoff completes");
            Near(pair.Stop.Opacity, 1, .01, "stop opacity after handoff");
            Near(pair.Send.Opacity, 1, .01, "send resting opacity after handoff");

            // Reverse while the return fade is in flight: stop continues from its on-screen opacity.
            handoff.Sync(false, false);
            Assert(handoff.SendActive && !handoff.StopActive, "return handoff should switch state immediately");
            Near(pair.Root.Width, 86, 1.5, "return handoff should widen the slot immediately");
            Assert(Observe(() => pair.Send.Opacity is > .03 and < .97 && pair.Stop.Opacity is > .03 and < .97, 150),
                $"return fade should be observable: send={pair.Send.Opacity:0.###}, stop={pair.Stop.Opacity:0.###}");
            var stopMid = pair.Stop.Opacity;
            handoff.Sync(true, true);
            Assert(handoff.StopActive && !handoff.SendActive, "reversal target should be stop");
            Pump(22);
            Assert(pair.Stop.Visibility == Visibility.Visible && pair.Send.Visibility == Visibility.Visible,
                "both actions should remain visible during the reversed crossfade");
            Assert(pair.Stop.Opacity >= stopMid - .04,
                $"stop should resume from its screen value {stopMid:0.###}, got {pair.Stop.Opacity:0.###}");
            Assert(pair.Stop.IsHitTestVisible && pair.Stop.IsEnabled && !pair.Send.IsHitTestVisible,
                "reversed target should be live while fading");
            Pump(230);
            Assert(pair.Stop.Visibility == Visibility.Visible && pair.Send.Visibility == Visibility.Collapsed,
                "reversed handoff should settle on stop");
            Near(pair.Stop.Opacity, 1, .01, "reversed stop opacity");
            Assert(handoff.Transitions == 3, $"expected 3 animated transitions, got {handoff.Transitions}");

            var entry = new object();
            var other = new object();
            Assert(handoff.TryBeginStop(entry), "first cancel request for an entry should start");
            Assert(!handoff.TryBeginStop(entry), "a second cancel request for the same entry must be rejected");
            Assert(handoff.TryBeginStop(other), "a different entry should be accepted");
            handoff.EndStop(entry);
            Assert(handoff.TryBeginStop(entry), "an entry can be cancelled again after the first attempt ends");
            handoff.EndStop(entry);
            handoff.EndStop(other);
            Assert(ChatActionHandoff.AcceptsPointerDown(1), "a single click should be accepted");
            Assert(!ChatActionHandoff.AcceptsPointerDown(2), "the second click of a double click must be rejected");
        });

        Test("send/stop handoff snaps and stays inert when animations are off", () =>
        {
            SetAnimation(false);
            var pair = AddHandoff();
            var handoff = pair.Handoff;
            handoff.Sync(false, false);
            handoff.Sync(true, true);
            Assert(handoff.StopActive && !handoff.SendActive, "state should still switch with animations off");
            Assert(pair.Stop.Visibility == Visibility.Visible && pair.Send.Visibility == Visibility.Collapsed,
                "reduced-motion handoff should settle immediately");
            Near(pair.Stop.Opacity, 1, .001, "reduced-motion stop opacity");
            Near(pair.Send.Opacity, 1, .001, "reduced-motion send opacity");
            Assert(!pair.Stop.HasAnimatedProperties && !pair.Send.HasAnimatedProperties,
                "reduced-motion handoff must not install opacity clocks");
            Assert(handoff.Transitions == 0, $"reduced-motion handoff should not animate, got {handoff.Transitions}");
            Assert(pair.Stop.IsEnabled && pair.Stop.IsHitTestVisible && !pair.Send.IsHitTestVisible,
                "reduced-motion handoff should still switch interactivity");
            handoff.Sync(false, false);
            Assert(pair.Send.Visibility == Visibility.Visible && pair.Stop.Visibility == Visibility.Collapsed,
                "reduced-motion return should be immediate");
            Assert(!pair.Stop.IsEnabled && pair.Send.IsHitTestVisible, "hidden stop should be disabled and inert");

            SetAnimation(true);
            handoff.Sync(true, true, animate: false);
            Assert(pair.Stop.Visibility == Visibility.Visible && pair.Send.Visibility == Visibility.Collapsed,
                "animate:false should snap even with motion enabled");
            Assert(handoff.Transitions == 0, "snap path must not count an animated transition");
            Assert(!pair.Stop.HasAnimatedProperties, "snap path must not install an opacity clock");
        });

        Test("jump pill policy hides stale pills on conversation switch and while following", () =>
        {
            Assert(JumpPill(false, following: true, follow: true, atEnd: true) == Visibility.Collapsed,
                "non-conversation render must hide the pill");
            Assert(JumpPill(true, following: true, follow: true, atEnd: true) == Visibility.Collapsed,
                "freshly selected conversation (pinned follow) must not show a stale pill");
            Assert(JumpPill(true, following: true, follow: true, atEnd: false) == Visibility.Collapsed,
                "pinned follow hides the pill even before scroll metrics settle");
            Assert(JumpPill(true, following: true, follow: false, atEnd: false) == Visibility.Visible,
                "user scrolled up away from the end should offer the jump pill");
            Assert(JumpPill(true, following: true, follow: false, atEnd: true) == Visibility.Collapsed,
                "pill should hide once the user returns to the end");
            Assert(JumpPill(true, following: false, follow: false, atEnd: false) == Visibility.Collapsed,
                "a non-following transcript should not offer the pill");
            Assert(JumpPill(true, following: false, follow: true, atEnd: false) == Visibility.Collapsed,
                "without follow mode the pill should stay hidden");
        });

        Test("render cadence during rapid composer and handoff reversals", () =>
        {
            var composer = AddAnchoredComposerHost();
            var pair = AddHandoff();
            pair.Handoff.Sync(false, false);
            Pump(140);
            var stamps = new List<double>();
            EventHandler onRender = (_, e) =>
            {
                var t = ((RenderingEventArgs)e).RenderingTime.TotalMilliseconds;
                if (stamps.Count == 0 || t > stamps[^1] + .01) stamps.Add(t);
            };
            CompositionTarget.Rendering += onRender;
            var sw = Stopwatch.StartNew();
            for (var i = 0; i < 24; i++)
            {
                var active = i % 2 == 0;
                composer.Target.Height = active ? 132 : 44;
                pair.Handoff.Sync(active, active);
                Pump(26);
            }
            Pump(320);
            CompositionTarget.Rendering -= onRender;
            var elapsed = sw.Elapsed.TotalMilliseconds;
            Assert(stamps.Count >= 6, $"render cadence should produce samples, got {stamps.Count} over {elapsed:0}ms");
            var intervals = new List<double>();
            for (var i = 1; i < stamps.Count; i++)
                if (stamps[i] > stamps[i - 1]) intervals.Add(stamps[i] - stamps[i - 1]);
            intervals.Sort();
            double Percentile(double p) => intervals[Math.Min(intervals.Count - 1, Math.Max(0, (int)Math.Ceiling(p * intervals.Count) - 1))];
            var p50 = Percentile(.5);
            var p95 = Percentile(.95);
            var max = intervals[^1];
            Console.WriteLine($"      PERF harness render cadence: {stamps.Count} samples, {intervals.Count} intervals, " +
                              $"p50={p50:0.0}ms p95={p95:0.0}ms max={max:0.0}ms, elapsed={elapsed:0}ms");
            Assert(intervals.All(v => v > 0 && v < 1000 && !double.IsNaN(v)), "render intervals should be finite and positive");
            Assert(!composer.Motion.IsAnimating, "composer should settle after the rapid burst");
            Assert(composer.Motion.AnimatedBottomAnchoredChanges >= 15,
                $"composer should animate most rapid bottom-anchored changes, got {composer.Motion.AnimatedBottomAnchoredChanges}");
            Near(composer.Motion.FrameHeight, 44, 1.5, "composer frame should settle on the final native height");
            Near(composer.Motion.FrameTop, 264, 2.2, "composer frame should settle on the final native top");
            Near(composer.Motion.FrameBottom, composer.Motion.TargetBottom, 1.3, "composer frame should settle on the fixed bottom");
            Assert(pair.Handoff.SendActive && !pair.Handoff.StopActive, "handoff should settle on send after the even burst");
            Assert(pair.Handoff.Transitions >= 20, $"rapid reversals should animate each handoff, got {pair.Handoff.Transitions}");
            Assert(pair.Send.Visibility == Visibility.Visible && pair.Stop.Visibility == Visibility.Collapsed,
                "handoff visuals should settle on send after the burst");
        });

        Test("settings pages share one vertical scroll area and reset to the top", () =>
        {
            var assembly = typeof(MainWindow).Assembly;
            var service = (IDisposable)Activator.CreateInstance(assembly.GetType("FinEduApp.Backend")!, true)!;
            var settings = (SettingsWindow)Activator.CreateInstance(typeof(SettingsWindow), InstanceAny, null,
                new object?[]
                {
                    service,
                    Activator.CreateInstance(assembly.GetType("FinEduApp.Status")!, new object?[]
                    {
                        false, false, false, null, null, null, false, null, null
                    })!,
                    CancellationToken.None
                }, null)!;
            try
            {
                settings.WindowStartupLocation = WindowStartupLocation.Manual;
                settings.Left = window.Left;
                settings.Top = window.Top;
                settings.ShowActivated = settings.ShowInTaskbar = false;
                settings.Opacity = .02;
                settings.Height = settings.MinHeight;
                settings.Show();
                Pump(400);

                var nav = (ListBox)settings.FindName("Nav");
                var scroll = (ScrollViewer?)settings.FindName("PageScroll") ?? throw new Exception("settings have no shared page viewport");
                var page = (ContentControl?)settings.FindName("Page") ?? throw new Exception("settings have no page host");
                Assert(nav.Items.Count == 5, "settings should still list all five pages");
                var keys = (UserControl)page.Content;
                Assert(keys.Content is StackPanel, "key settings should not own a nested page scroll viewer");
                Assert(scroll.ScrollableHeight > 0, "key settings should overflow the short window");
                Wheel(scroll, -120);
                Pump(80);
                Assert(scroll.VerticalOffset > 0, "wheel should scroll the key settings");

                nav.SelectedIndex = 1;
                Pump(380);
                Near(scroll.VerticalOffset, 0, .01, "suggestion page starts at the top");
                nav.SelectedIndex = 2;
                Pump(380);
                Assert(page.Content is StackPanel, "inference settings should use only the shared page viewport");
                Near(scroll.VerticalOffset, 0, .01, "inference page starts at the top");

                nav.SelectedIndex = 3;
                Pump(380);
                Assert(page.Content is StackPanel, "general settings should use only the shared page viewport");
                Near(scroll.VerticalOffset, 0, .01, "general page starts at the top");

                nav.SelectedIndex = 4;
                Pump(380);
                Assert(scroll.ScrollableHeight > 0, "about page should be reachable inside the settings viewport");
                Wheel(scroll, -120);
                Pump(80);
                Assert(scroll.VerticalOffset > 0, "wheel should scroll the about page");
                nav.SelectedIndex = 0;
                Pump(380);
                Near(scroll.VerticalOffset, 0, .01, "returning to key settings resets its scroll position");
            }
            finally
            {
                settings.Close();
                service.Dispose();
                Pump(40);
            }
        });

        Test("sharing page uses the shared entrance motion", () =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(window.Dispatcher));
            var assembly = typeof(MainWindow).Assembly;
            var service = (IDisposable)Activator.CreateInstance(assembly.GetType("FinEduApp.Backend")!, true)!;
            var main = (MainWindow)Activator.CreateInstance(typeof(MainWindow), InstanceAny, null,
                new object?[]
                {
                    service,
                    Activator.CreateInstance(assembly.GetType("FinEduApp.Status")!, new object?[]
                    {
                        false, false, false, null, null, null, false, null, null
                    })!
                }, null)!;
            try
            {
                // Use the real navigation path without starting the login/backend lifecycle.
                main.Loaded -= (RoutedEventHandler)typeof(MainWindow).GetMethod("OnLoaded", InstanceAny | BindingFlags.DeclaredOnly)!
                    .CreateDelegate(typeof(RoutedEventHandler), main);
                typeof(MainWindow).GetField("activeAccount", InstanceAny)!.SetValue(main, "student");
                service.GetType().GetProperty("Username", InstanceAny)!.SetValue(service, "student");
                main.WindowStartupLocation = WindowStartupLocation.Manual;
                main.Left = window.Left;
                main.Top = window.Top;
                main.ShowActivated = main.ShowInTaskbar = false;
                main.Opacity = .02;
                main.Show();
                Pump(400);
                SetAnimation(true);

                var sharing = (SharingView)main.FindName("Sharing");
                Assert(sharing.Visibility != Visibility.Visible, "sharing should start outside the workspace");
                Invoke(main, "ShowSharing", main, new RoutedEventArgs());
                Assert(sharing.Visibility == Visibility.Visible, "sharing should open from the sidebar");
                Assert(sharing.HasAnimatedProperties && sharing.RenderTransform is TranslateTransform,
                    "opening sharing should animate opacity and its own offset");
                Pump(400);
                Near(sharing.Opacity, 1, .001, "sharing entrance opacity");
                Near(((TranslateTransform)sharing.RenderTransform).Y, 0, .01, "sharing entrance offset");
                var contentArea = (FrameworkElement)sharing.FindName("ContentArea");
                Assert(contentArea.IsEnabled, "sharing should finish its initial load without locking the page");
            }
            finally
            {
                main.Close();
                service.Dispose();
                Pump(40);
            }
        });

        Test("study reminder dialog renders the local summary and the archived report", () =>
        {
            void ShowOffscreen(Window dialog)
            {
                dialog.WindowStartupLocation = WindowStartupLocation.Manual;
                dialog.Left = window.Left;
                dialog.Top = window.Top;
                dialog.ShowActivated = dialog.ShowInTaskbar = false;
                dialog.Show();
                Pump(400);
                // The entrance animation sets the opacity to 1 on Loaded; dim the dialog only
                // after it settled so the harness never flashes it on screen.
                dialog.Opacity = .02;
                Pump(20);
            }

            // The local weekly summary is plain text: fact rows and a closing hint.
            var summary = new StudyReviewDialog(window, "2026-W51 学习周报",
                "内容来自本机学习档案。点击「去讨论」仅填入问题，不会自动发送。",
                "2026-W51 · 本机周报摘要（尚未归档）\n\n任务完成：0 / 0\n暂无任务评分\n本周错题：0 道\n\n可与教练复盘后，确认保存正式周报。",
                "去讨论", "标为已读", "本机统计摘要", "\uE8A5");
            try
            {
                ShowOffscreen(summary);
                var plain = (ScrollViewer)summary.FindName("PlainScroll");
                var markdown = (MarkdownView)summary.FindName("MarkdownBody");
                Assert(plain.Visibility == Visibility.Visible, "the local summary should use the structured plain layout");
                Assert(markdown.Visibility == Visibility.Collapsed, "the local summary must not open the markdown renderer");
                var body = (StackPanel)summary.FindName("PlainBody");
                Assert(body.Children.Count >= 3, $"the summary should split into heading, facts and a hint, got {body.Children.Count}");
                Assert(((TextBlock)summary.FindName("TagText")).Text == "本机统计摘要",
                    "the source tag should name where the report came from");
                var accept = (Button)summary.FindName("AcceptButton");
                var decline = (Button)summary.FindName("DeclineButton");
                Assert((string)accept.GetValue(AutomationProperties.AutomationIdProperty) == "StudyReminderAccept",
                    "the discuss button needs its own automation id");
                Assert((string)decline.GetValue(AutomationProperties.AutomationIdProperty) == "StudyReminderDecline",
                    "the read button needs its own automation id");
                Assert((string)accept.Content == "去讨论" && (string)decline.Content == "标为已读",
                    "the reminder actions should keep their labels");
            }
            finally
            {
                summary.Close();
                Pump(40);
            }

            // A mistake line starts with a number sign, but it is not Markdown: it stays in the
            // plain layout as one entry block per mistake.
            var mistakes = new StudyReviewDialog(window, "12/20 复习提醒",
                "内容来自本机学习档案。点击「去讨论」仅填入问题，不会自动发送。",
                "共 2 道到期错题。先回忆解法，再核对答案。\n\n" +
                "#12 · 二次函数 · 2026-12-20\n求 f(x)=x²-4x+3 的顶点坐标。\n\n" +
                "#13 · 数列 · 2026-12-21\n等差数列前 n 项和的通项公式。",
                "去讨论", "标为已读", "错题复习", "\uE7C3");
            try
            {
                ShowOffscreen(mistakes);
                Assert(((ScrollViewer)mistakes.FindName("PlainScroll")).Visibility == Visibility.Visible,
                    "a mistake entry should stay in the plain layout");
                Assert(((MarkdownView)mistakes.FindName("MarkdownBody")).Visibility == Visibility.Collapsed,
                    "a numbered mistake is not a markdown document");
                Assert(((StackPanel)mistakes.FindName("PlainBody")).Children.Count == 3,
                    "the review should render a lead line and one entry block per mistake");
            }
            finally
            {
                mistakes.Close();
                Pump(40);
            }

            // An archived weekly report is Markdown and uses the shared renderer.
            var archived = new StudyReviewDialog(window, "2026-W51 学习周报",
                "内容来自本机学习档案。点击「去讨论」仅填入问题，不会自动发送。",
                "# 2026-W51 学习周报\n\n## 本周概览\n\n- 任务完成：3 / 4\n- 本周错题：2 道\n",
                "去讨论", "标为已读", "已归档周报", "\uE8A5");
            try
            {
                ShowOffscreen(archived);
                var markdown = (MarkdownView)archived.FindName("MarkdownBody");
                Assert(markdown.Visibility == Visibility.Visible, "an archived report should use the markdown renderer");
                Assert(((ScrollViewer)archived.FindName("PlainScroll")).Visibility == Visibility.Collapsed,
                    "the markdown report must not also render the plain layout");
                Assert(markdown.Text.Contains("## 本周概览"), "the archived markdown should reach the renderer");
            }
            finally
            {
                archived.Close();
                Pump(40);
            }
        });

        Test("study reminder dialog dismisses on escape without answering", () =>
        {
            var dialog = new StudyReviewDialog(window, "2026-W51 学习周报", "内容来自本机学习档案。",
                "任务完成：0 / 0", "去讨论", "标为已读", "本机统计摘要", "\uE8A5");
            try
            {
                dialog.WindowStartupLocation = WindowStartupLocation.Manual;
                dialog.Left = window.Left;
                dialog.Top = window.Top;
                dialog.ShowActivated = dialog.ShowInTaskbar = false;
                dialog.Show();
                Pump(200);
                var choice = typeof(StudyReviewDialog).GetField("choice", InstanceAny)!;
                Assert(choice.GetValue(dialog) == null, "a fresh reminder has no answer yet");
                dialog.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(dialog), 0, Key.Escape)
                    { RoutedEvent = UIElement.PreviewKeyDownEvent });
                Pump(60);
                Assert(choice.GetValue(dialog) == null, "escape should dismiss the reminder without an answer");
            }
            finally
            {
                if (dialog.IsVisible) dialog.Close();
                Pump(40);
            }
        });

        Test("inference engine picker has a consistent closed and open style", () =>
        {
            var assembly = typeof(MainWindow).Assembly;
            var service = (IDisposable)Activator.CreateInstance(assembly.GetType("FinEduApp.Backend")!, true)!;
            var temporaryRoot = Path.Combine(AppContext.BaseDirectory, "MotionChecks-engine-" + Guid.NewGuid().ToString("N"));
            var serviceType = service.GetType();
            serviceType.GetProperty("Username", InstanceAny)!.SetValue(service, "student");
            serviceType.GetProperty("AccountRoot", InstanceAny)!.SetValue(service, temporaryRoot);
            var settings = (SettingsWindow)Activator.CreateInstance(typeof(SettingsWindow), InstanceAny, null,
                new object?[]
                {
                    service,
                    Activator.CreateInstance(assembly.GetType("FinEduApp.Status")!, new object?[]
                    {
                        false, false, false, null, null, null, false, null, null
                    })!,
                    CancellationToken.None
                }, null)!;
            try
            {
                settings.WindowStartupLocation = WindowStartupLocation.Manual;
                settings.Left = window.Left;
                settings.Top = window.Top;
                settings.ShowActivated = settings.ShowInTaskbar = false;
                settings.Opacity = .02;
                settings.Show();
                Pump(400);

                var nav = (ListBox)settings.FindName("Nav");
                var page = (ContentControl)settings.FindName("Page");
                nav.SelectedIndex = 2;
                Pump(380);
                var panel = (StackPanel)page.Content;
                var picker = panel.Children.OfType<ComboBox>().Single();
                Assert(ReferenceEquals(picker.Style, settings.FindResource("EnginePicker")),
                    "the engine setting should use the dedicated rounded picker style");
                Assert(AutomationProperties.GetAutomationId(picker) == "InferenceEngine",
                    "styling should preserve the inference picker automation id");
                Assert(AutomationProperties.GetName(picker) == "离线问答引擎",
                    "styling should preserve the inference picker accessible name");
                Assert(picker.Items.Count == 4 && picker.SelectedIndex == 0,
                    "the picker should keep all four engines with the saved engine selected");
                Assert(picker.ActualWidth >= 320 && Math.Abs(picker.ActualHeight - 46) < .1,
                    $"the styled picker should be at least 320 by 46, got {picker.ActualWidth:0.#} by {picker.ActualHeight:0.#}");

                var surface = (Border)picker.Template.FindName("Surface", picker);
                var badge = (Border)picker.Template.FindName("ArrowBadge", picker);
                var chevron = (System.Windows.Shapes.Path)picker.Template.FindName("Chevron", picker);
                var toggle = (ToggleButton)picker.Template.FindName("DropDownToggle", picker);
                var popup = (Popup)picker.Template.FindName("PART_Popup", picker);
                Assert(surface.CornerRadius == new CornerRadius(10) &&
                       ((SolidColorBrush)surface.BorderBrush).Color == Color.FromRgb(0xC9, 0xD8, 0xDA),
                    "the closed picker should have a rounded soft-teal outline");
                Assert(((SolidColorBrush)badge.Background).Color == Color.FromRgb(0xE2, 0xF1, 0xEE) &&
                       ((SolidColorBrush)chevron.Stroke).Color == Color.FromRgb(0, 0x6C, 0x63),
                    "the closed picker should show its teal chevron badge");
                Assert(Math.Abs(((RotateTransform)chevron.RenderTransform).Angle) < .01,
                    "the closed picker chevron should point down");

                toggle.IsChecked = true;
                Pump(140);
                Assert(picker.IsDropDownOpen && popup.IsOpen,
                    "clicking the picker surface should open its dropdown");
                Assert(((SolidColorBrush)surface.Background).Color == Colors.White &&
                       ((SolidColorBrush)surface.BorderBrush).Color == Color.FromRgb(0, 0x6C, 0x63) &&
                       ((SolidColorBrush)badge.Background).Color == Color.FromRgb(0, 0x6C, 0x63) &&
                       ((SolidColorBrush)chevron.Stroke).Color == Colors.White,
                    "the open picker should use the focused white and teal treatment");
                Assert(Math.Abs(((RotateTransform)chevron.RenderTransform).Angle - 180) < .01,
                    "the open picker chevron should point up");

                var first = (ComboBoxItem)picker.ItemContainerGenerator.ContainerFromIndex(0);
                var second = (ComboBoxItem)picker.ItemContainerGenerator.ContainerFromIndex(1);
                Assert(first != null && second != null && ReferenceEquals(first.Style, settings.FindResource("EngineOption")),
                    "the dropdown should generate styled option rows");
                var firstRow = (Border)first!.Template.FindName("Row", first);
                var firstCheck = (System.Windows.Shapes.Path)first.Template.FindName("Check", first);
                var secondRow = (Border)second!.Template.FindName("Row", second);
                var secondCheck = (System.Windows.Shapes.Path)second.Template.FindName("Check", second);
                Assert(first.IsSelected && firstRow.CornerRadius == new CornerRadius(8) &&
                       ((SolidColorBrush)firstRow.Background).Color == Color.FromRgb(0xE2, 0xF2, 0xEE) &&
                       firstCheck.Visibility == Visibility.Visible,
                    "the current engine should be marked with a rounded mint row and check mark");
                Assert(!second.IsSelected && secondCheck.Visibility != Visibility.Visible &&
                       ((SolidColorBrush)secondRow.Background).Color == Colors.Transparent,
                    "unselected engines should remain quiet until hovered or selected");

                toggle.IsChecked = false;
                Pump(100);
                Assert(!picker.IsDropDownOpen && !popup.IsOpen,
                    "clicking the picker again should close its dropdown");
                Assert(Math.Abs(((RotateTransform)chevron.RenderTransform).Angle) < .01 &&
                       ((SolidColorBrush)chevron.Stroke).Color == Color.FromRgb(0, 0x6C, 0x63),
                    "closing the picker should restore its down chevron");

                try
                {
                    picker.SelectedIndex = 3;
                    Pump(40);
                    Assert(picker.SelectedIndex == 3,
                        $"choosing a styled option should stay selected, got index {picker.SelectedIndex}");
                    var engine = (string?)serviceType.GetProperty("Engine", InstanceAny)!.GetValue(service);
                    Assert(engine == "cpu",
                        $"choosing a styled option should still apply the engine immediately, got {engine ?? "null"}");
                    var savedEngine = Path.Combine(temporaryRoot, "inference-student.txt");
                    Assert(File.Exists(savedEngine),
                        "choosing a styled option should still persist the engine to the account directory");
                    Assert(File.ReadAllText(savedEngine) == "cpu",
                        $"the saved engine should be cpu, got {File.ReadAllText(savedEngine)}");
                    var detailText = panel.Children.OfType<TextBlock>().ElementAt(2).Text;
                    Assert(detailText == "仅使用处理器推理，为其他应用保留显存。",
                        $"choosing a styled option should still explain the engine immediately, got {detailText}");
                }
                finally
                {
                    if (Directory.Exists(temporaryRoot)) Directory.Delete(temporaryRoot, true);
                }
            }
            finally
            {
                settings.Close();
                service.Dispose();
                Pump(40);
            }
        });

        Test("chat actions menu uses the rounded FinEdu style and keeps its actions", ChatActionsMenuUsesTheme);
        Test("usage sits inside the coach composer and below other composers", InlineUsageFollowsComposer);
        Test("welcome book floats gently and honours reduced motion", WelcomeBookFloats);
        Test("coach home tabs, states and session updates enter through Motion and snap when animations are off", CoachHomeAnimations);

        Test("sharing filters keep displayed results until their replacement arrives", SharingFiltersDoNotFlash);
    }

    private static void WelcomeBookFloats()
    {
        var windowType = typeof(MainWindow);
        using var service = new Backend();
        var main = new MainWindow(service, new Status(true, false, false));
        try
        {
            main.Loaded -= (RoutedEventHandler)windowType.GetMethod("OnLoaded", InstanceAny | BindingFlags.DeclaredOnly)!
                .CreateDelegate(typeof(RoutedEventHandler), main);
            windowType.GetField("activeAccount", InstanceAny)!.SetValue(main, "student");
            typeof(Backend).GetProperty("Username", InstanceAny)!.SetValue(service, "student");
            Invoke(main, "UpdateComposer");
            main.WindowStartupLocation = WindowStartupLocation.Manual;
            main.Left = window.Left;
            main.Top = window.Top;
            main.ShowActivated = main.ShowInTaskbar = false;
            main.Opacity = .02;
            SetAnimation(true);
            main.Show();
            Pump(140);

            var book = (Canvas)main.FindName("WelcomeBook");
            var caption = (TextBlock)main.FindName("ChatWelcomeTitle");
            var welcome = (StackPanel)main.FindName("ChatWelcome");
            var offset = book.RenderTransform as TranslateTransform;
            Assert(book.IsVisible && welcome.IsVisible && offset != null, "the signed-in welcome book must be visible");
            Assert(offset!.HasAnimatedProperties, "the welcome book should float while visible with animations on");
            var restingTitleY = caption.TranslatePoint(new Point(0, 0), main).Y;
            var restingHeight = book.ActualHeight;
            Assert(offset.Y <= .001 && offset.Y > -.08, "the float must start from the resting position");
            Assert(Observe(() => offset.Y < -1.5, 3200), "the welcome book never drifted upward");
            Assert(offset.Y >= -MainWindow.WelcomeBookFloatAmplitude - .02 &&
                   offset.Y <= -1.5, $"the float is not gentle: Y={offset.Y:F2}");
            Assert(Math.Abs(offset.X) < .0001, "the welcome book must move only vertically");
            Assert(Math.Abs(caption.TranslatePoint(new Point(0, 0), main).Y - restingTitleY) < .01 &&
                   Math.Abs(book.ActualHeight - restingHeight) < .01,
                "floating must not move the caption or reflow the welcome layout");
            Assert(Observe(() => offset.Y > -.15, 4200), "the welcome book never drifted back down");
            Assert(offset.Y <= .02, "the float must not dip below its resting position");

            SetAnimation(false);
            Pump(80);
            Assert(!offset.HasAnimatedProperties && Math.Abs(offset.Y) < .0001,
                "reduced motion must settle the welcome book at rest");
            SetAnimation(true);
            Pump(120);
            Assert(offset.HasAnimatedProperties, "the float must resume when animations come back on");
            welcome.Visibility = Visibility.Collapsed;
            Pump(80);
            Assert(!offset.HasAnimatedProperties && Math.Abs(offset.Y) < .0001,
                "leaving the welcome state must stop the float at rest");
            welcome.Visibility = Visibility.Visible;
            Pump(120);
            Assert(book.IsVisible && offset.HasAnimatedProperties, "returning to the welcome state must resume the float");
        }
        finally
        {
            SetAnimation(true);
            main.Close();
            Pump(40);
        }
    }

    private static void InlineUsageFollowsComposer()
    {
        var windowType = typeof(MainWindow);
        using var service = new Backend();
        var main = new MainWindow(service, new Status(true, false, false));
        try
        {
            main.Loaded -= (RoutedEventHandler)windowType.GetMethod("OnLoaded", InstanceAny | BindingFlags.DeclaredOnly)!
                .CreateDelegate(typeof(RoutedEventHandler), main);
            windowType.GetField("activeAccount", InstanceAny)!.SetValue(main, "student");
            typeof(Backend).GetProperty("Username", InstanceAny)!.SetValue(service, "student");
            main.WindowStartupLocation = WindowStartupLocation.Manual;
            main.Left = window.Left;
            main.Top = window.Top;
            main.ShowActivated = main.ShowInTaskbar = false;
            main.Opacity = .02;
            main.Show();
            Pump(180);

            var composer = (Border)main.FindName("Composer");
            var bar = (Border)main.FindName("UsageBar");
            var area = (Grid)main.FindName("TaskArea");
            var result = (Border)main.FindName("ResultArea");
            var modes = (UniformGrid)main.FindName("Modes");
            var options = (Mode[])windowType.GetField("Options", StaticAny)!.GetValue(null)!;
            var render = windowType.GetMethod("RenderUsage", InstanceAny)!;
            Entry EntryFor(int mode, JobUsage? usage)
            {
                var entry = new Entry(options[mode], "测试", "student");
                if (entry.IsConversation) entry.Messages.Add(new ChatMessage("user", "测试"));
                entry.Update(new JobInfo("test-job", "completed", "完成", "", Usage: usage));
                return entry;
            }
            double Top(FrameworkElement element) => element.TranslatePoint(new Point(), area).Y;
            double Left(FrameworkElement element) => element.TranslatePoint(new Point(), area).X;
            double Right(FrameworkElement element) => Left(element) + element.ActualWidth;
            var prompt = (TextBox)main.FindName("Prompt");
            var activity = (StackPanel)((TextBlock)main.FindName("UsageActivity")).Parent;
            var volume = (StackPanel)((TextBlock)main.FindName("UsageVolume")).Parent;
            var notice = (TextBlock)main.FindName("UsageNotice");
            var activityPanel = (StackPanel)main.FindName("UsageActivityPanel");
            var volumePanel = (StackPanel)main.FindName("UsageVolumePanel");
            var usageSlot = (Grid)main.FindName("UsageSlot");
            var trigger = (Button)main.FindName("UsageTrigger");
            var popup = (Popup)main.FindName("UsagePopup");
            var model = (FrameworkElement)main.FindName("ModelSelector");
            string Text(string name) => ((TextBlock)main.FindName(name)).Text;
            var usage = new JobUsage(2, 1000, 200, 1200, 600, 400, true, 50, 1000, 128000);
            var slot = (Grid)main.FindName("SendStopSlot");
            var selectedItems = (System.Collections.ObjectModel.ObservableCollection<Entry>)windowType
                .GetField("entries", InstanceAny)!.GetValue(main)!;
            Entry? selectedEntry = null;
            // Round2 student workbench: 练习生成 / 作业点评 open their dedicated pages (no chat
            // composer). The shared conversation composer still serves coach and tutor modes, so
            // the inline usage row's geometry is measured across actual mode changes there.
            var headerChecked = false;
            foreach (var mode in new[] { 1, 0, 1, 0 })
            {
                if (selectedEntry != null)
                {
                    main.History.SelectedItem = null;
                    selectedItems.Remove(selectedEntry);
                    selectedEntry = null;
                    Pump(80);
                }
                ((RadioButton)modes.Children[mode]).IsChecked = true;
                render.Invoke(main, new[] { EntryFor(mode, usage) });
                Pump(240);
                Assert(bar.IsVisible && bar.ActualHeight > 0,
                    $"usage is missing after a mode change: mode={mode} checked={((RadioButton)modes.Children[mode]).IsChecked} bar.IsVisible={bar.IsVisible} height={bar.ActualHeight:0.#} parent={bar.Parent?.GetType().Name} grid.row={Grid.GetRow(bar)}");
                Assert(Math.Abs(Left(activity) - Left(prompt)) <= 1 && Math.Abs(Right(notice) - Right(prompt)) <= 1,
                    $"mode {mode}: usage edges {Left(activity)}–{Right(notice)} should match prompt {Left(prompt)}–{Right(prompt)}");
                Assert(Right(activity) < Left(volume) && Right(volume) < Left(notice),
                    $"mode {mode}: metrics and the AI notice must not overlap");
                if (mode == 1 && !headerChecked)
                {
                    headerChecked = true;
                    var title = (TextBlock)main.FindName("ResultTitle");
                    var status = (TextBlock)main.FindName("ResultStatus");
                    var copy = (Button)main.FindName("Copy");
                    var export = (Button)main.FindName("ExportConversation");
                    // The merged shared-conversation layout hides the legacy result header
                    // while no task is selected. Give it a real entry so this still measures
                    // the production header layout at its long-title edge.
                    selectedEntry = EntryFor(mode, usage);
                    selectedItems.Add(selectedEntry);
                    main.History.SelectedItem = selectedEntry;
                    Pump(200);
                    Assert(ResultHeaderVisible(main), "a selected task should show the result header");
                    status.Text = "已完成";
                    main.UpdateLayout();
                    var x = Left(status);
                    title.Text = new string('课', 100);
                    main.UpdateLayout();
                    Assert(status.IsVisible && Math.Abs(Left(status) - x) <= 1 && Right(title) < Left(status) &&
                           Right(status) < Left(copy) &&
                           (export.Visibility != Visibility.Visible ||
                            Right(status) < Left(export) && Right(export) <= Left(copy)),
                        $"long titles should not shift the status away from the result actions; " +
                        $"status={Left(status):0.#}–{Right(status):0.#}, export={Left(export):0.#}–{Right(export):0.#}, " +
                        $"copy={Left(copy):0.#}–{Right(copy):0.#}, title.right={Right(title):0.#}");
                }
                if (mode == 1)
                {
                    Assert(composer.IsAncestorOf(bar) && Top(bar) >= Top(slot) + slot.ActualHeight &&
                           Top(bar) + bar.ActualHeight < Top(composer) + composer.ActualHeight,
                        "coach usage should fit between the toolbar and the inner bottom edge");
                    main.Width = main.MinWidth;
                }
                else
                {
                    var gap = Top(bar) - Top(composer) - composer.ActualHeight;
                    Assert(bar.Parent == area && gap >= 0 && gap <= 8, $"usage should sit under the input, gap={gap}");
                }
                // In the shared conversation layout the composer sits below the timeline and
                // the usage row must stay outside it without overlap.
                Assert(Top(result) + result.ActualHeight <= Top(composer) + 1 &&
                       (!bar.IsAncestorOf(result) || Top(bar) + bar.ActualHeight <= Top(result)),
                    "usage must not overlap the conversation or move the shared composer above it");
                Assert(Text("UsageActivity") == "1 轮 · 2 步" && Text("UsageVolume") == "1.2K tok · 缓存命中 60%" &&
                       Text("UsageContextValue") == "0.8%" && Text("UsageCacheValue") == "60%",
                    "usage metrics do not match the selected entry");
                Assert(usageSlot.IsVisible && Right(trigger) <= Left(model) && !popup.IsOpen,
                    $"the context ring should sit left of the model pill and stay closed until it is used; " +
                    $"slot={usageSlot.IsVisible}/{usageSlot.Visibility}, trigger={Left(trigger):0.#}–{Right(trigger):0.#}, " +
                    $"model={Left(model):0.#}–{Right(model):0.#}, popup={popup.IsOpen}, mode={mode}, " +
                    $"slotParent={usageSlot.Parent?.GetType().Name}, modelParent={model.Parent?.GetType().Name}");
            }
            // Student 练习生成 / 作业点评 open dedicated workbench pages instead of the shared
            // conversation; no chat composer (and no inline usage row) may remain on those pages.
            foreach (var (workbenchMode, pageName) in new[] { (3, "PracticeLoop"), (4, "ReviewGenerator") })
            {
                ((RadioButton)modes.Children[workbenchMode]).IsChecked = true;
                Pump(260);
                var page = main.FindName(pageName) as FrameworkElement;
                Assert(page != null && page.IsVisible && !area.IsVisible && !bar.IsVisible,
                    $"student mode {workbenchMode} must open the dedicated {pageName} page without the chat usage row");
                ((RadioButton)modes.Children[1]).IsChecked = true;
                Pump(260);
                Assert(area.IsVisible && composer.IsAncestorOf(bar) && bar.IsVisible,
                    $"returning from {pageName} to 学习教练 must restore the inline usage row");
            }
            // Hovering opens the two-row readout, clicking pins it and clicking again releases it.
            if (!trigger.IsMouseOver)
            {
                Invoke(main, "UsageTriggerEnter", null, null);
                Pump(40);
                Assert(popup.IsOpen, "hovering the context ring should open the readout");
                Invoke(main, "UsageTriggerLeave", null, null);
                Pump(320);
                Assert(!popup.IsOpen, "leaving the context ring should close the readout");
            }
            Invoke(main, "UsageTriggerClick", null, null);
            Pump(40);
            Assert(popup.IsOpen, "clicking the context ring should pin the readout open");
            Invoke(main, "UsageTriggerClick", null, null);
            Pump(40);
            Assert(!popup.IsOpen, "clicking the context ring again should release the readout");
            render.Invoke(main, new[] { EntryFor(1, null) });
            Assert(Text("UsageVolume") == "Token — · 缓存命中 —" && Text("UsageContextValue") == "—" &&
                   Text("UsageCacheValue") == "—",
                "missing usage must not reuse another task's counts or show a false zero");
            render.Invoke(main, new object?[] { null });
            Pump(240);
            Assert(usageSlot.Visibility == Visibility.Collapsed && !popup.IsOpen && notice.IsVisible &&
                   activityPanel.Visibility == Visibility.Collapsed && volumePanel.Visibility == Visibility.Collapsed,
                "an empty state should hide the metrics and the context ring but keep the AI notice");
        }
        finally
        {
            main.Close();
            Pump(40);
        }
    }

    /// <summary>
    /// The shared inline selection pill is the post-merge successor of the old lesson-only
    /// QuoteBar. Selection is set programmatically and the pointer-up still travels the real
    /// handlers, so the check exercises the actual Motion.Enter path without touching the mouse.
    /// </summary>
    private static void LessonQuoteBar()
    {
        var windowType = typeof(MainWindow);
        using var service = new Backend();
        var main = new MainWindow(service, new Status(false, false, false));
        try
        {
            main.Loaded -= (RoutedEventHandler)windowType.GetMethod("OnLoaded", InstanceAny | BindingFlags.DeclaredOnly)!
                .CreateDelegate(typeof(RoutedEventHandler), main);
            windowType.GetField("activeAccount", InstanceAny)!.SetValue(main, "student");
            typeof(Backend).GetProperty("Username", InstanceAny)!.SetValue(service, "student");
            Invoke(main, "ApplyAccountModes");
            main.WindowStartupLocation = WindowStartupLocation.Manual;
            main.Left = window.Left;
            main.Top = window.Top;
            main.ShowActivated = main.ShowInTaskbar = false;
            main.Opacity = .02;
            main.Show();
            Pump(240);
            Invoke(main, "ShowTasks");
            Pump(80);

            var options = (Mode[])windowType.GetField("Options", StaticAny)!.GetValue(null)!;
            var entries = (System.Collections.ObjectModel.ObservableCollection<Entry>)windowType
                .GetField("entries", InstanceAny)!.GetValue(main)!;
            var modes = (UniformGrid)main.FindName("Modes")!;
            var toolbar = (Border)main.FindName("SelectionToolbar")!;
            var list = (ItemsControl)main.FindName("ConversationList")!;
            var entry = new Entry(options[1], "请解释复利。", "student");
            var question = new ChatMessage("user", "请解释复利。") { TurnId = "motion-quote-1" };
            var reply = new ChatMessage("assistant", "复利是把前一期的利息也计入本金，再计算下一期。") { TurnId = "motion-quote-1" };
            entry.Messages.Add(question);
            entry.Messages.Add(reply);
            entries.Add(entry);
            ((RadioButton)modes.Children[1]).IsChecked = true;
            main.History.SelectedItem = entry;
            Pump(160);

            T? FindInTree<T>(DependencyObject? parent) where T : DependencyObject
            {
                if (parent == null) return null;
                if (parent is T match) return match;
                for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
                    if (FindInTree<T>(VisualTreeHelper.GetChild(parent, i)) is { } child) return child;
                return null;
            }

            MarkdownView? answer = null;
            Assert(Observe(() =>
            {
                list.UpdateLayout();
                main.UpdateLayout();
                var container = list.ItemContainerGenerator.ContainerFromIndex(1) as DependencyObject;
                answer = FindInTree<MarkdownView>(container);
                return answer != null && answer.IsVisible && answer.ActualWidth > 0 && !answer.Rendering;
            }, 8000), "the assistant bubble never finished rendering");
            var viewer = (FlowDocumentScrollViewer)answer!.FindName("DocViewer")!;
            Assert(Observe(() => viewer.Document != null && viewer.IsSelectionEnabled && viewer.IsVisible, 4000),
                "the assistant bubble never became selectable");
            main.UpdateLayout();
            viewer.Selection.Select(viewer.Document!.ContentStart, viewer.Document.ContentEnd);
            Assert(!viewer.Selection.IsEmpty, "selecting the assistant bubble produced no text");
            viewer.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = UIElement.PreviewMouseUpEvent,
            });
            Assert(Observe(() => toolbar.Visibility == Visibility.Visible, 1500),
                "releasing the selection must show the shared toolbar");
            Assert(toolbar.HasAnimatedProperties, "the shared toolbar did not enter through the Motion timeline");
            Assert(Observe(() => toolbar.Opacity > .99, 2000),
                $"the selection toolbar never settled through Motion, opacity={toolbar.Opacity:0.00}");
            Assert(((Button)main.FindName("AddSelectionQuote")!).IsVisible, "the shared toolbar lost its actions");
            Wheel(toolbar, -120, true);
            Pump(80);
            // A wheel event raised on the pill itself is ignored; one routed from the body closes it.
            Assert(toolbar.Visibility == Visibility.Visible, "wheel input inside the pill must not dismiss it");
            Wheel(viewer, -120, true);
            Assert(Observe(() => toolbar.Visibility == Visibility.Collapsed, 800),
                "wheel input over the conversation must dismiss the toolbar");
        }
        finally
        {
            main.Close();
            Pump(40);
        }
    }

    private static bool ResultHeaderVisible(MainWindow main) =>
        ((FrameworkElement)main.FindName("ResultHeader")).Visibility == Visibility.Visible;

    private static void ChatActionsMenuUsesTheme()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(window.Dispatcher));
        var assembly = typeof(MainWindow).Assembly;
        var service = (IDisposable)Activator.CreateInstance(assembly.GetType("FinEduApp.Backend")!, true)!;
        var main = (MainWindow)Activator.CreateInstance(typeof(MainWindow), InstanceAny, null,
            new object?[]
            {
                service,
                Activator.CreateInstance(assembly.GetType("FinEduApp.Status")!, new object?[]
                {
                    false, false, false, null, null, null, false, null, null
                })!
            }, null)!;
        try
        {
            main.Loaded -= (RoutedEventHandler)typeof(MainWindow).GetMethod("OnLoaded", InstanceAny | BindingFlags.DeclaredOnly)!
                .CreateDelegate(typeof(RoutedEventHandler), main);
            typeof(MainWindow).GetField("activeAccount", InstanceAny)!.SetValue(main, "student");
            service.GetType().GetProperty("Username", InstanceAny)!.SetValue(service, "student");
            main.WindowStartupLocation = WindowStartupLocation.Manual;
            main.Left = window.Left;
            main.Top = window.Top;
            main.ShowActivated = main.ShowInTaskbar = false;
            main.Opacity = .02;
            main.Show();
            Pump(400);
            SetAnimation(true);

            var button = (Button)main.FindName("ChatActions");
            var menu = button.ContextMenu ?? throw new Exception("the + button should own its actions menu");
            Assert(!menu.IsOpen && ReferenceEquals(menu.Style, main.FindResource("ChatMenu")),
                "the + menu should use the dedicated ChatMenu style");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump(180);
            Assert(menu.IsOpen && ReferenceEquals(menu.PlacementTarget, button),
                "clicking + should still open its menu above the button");

            var surface = (Border)menu.Template.FindName("Surface", menu);
            Assert(surface.CornerRadius == new CornerRadius(12) &&
                   ((SolidColorBrush)surface.Background).Color == Colors.White &&
                   ((SolidColorBrush)surface.BorderBrush).Color == Color.FromRgb(0xD4, 0xE2, 0xE3),
                "the menu should be a white rounded card with a soft teal outline");
            var shadow = surface.Effect as System.Windows.Media.Effects.DropShadowEffect;
            Assert(shadow != null && shadow.Color == Color.FromRgb(0x0B, 0x2B, 0x30) &&
                   Math.Abs(shadow.BlurRadius - 20) < .01 && Math.Abs(shadow.ShadowDepth - 5) < .01 &&
                   shadow.Direction == 270 && Math.Abs(shadow.Opacity - .18) < .001,
                "the menu card should keep its soft downward shadow");

            var image = (MenuItem)main.FindName("AttachImageItem");
            var file = (MenuItem)main.FindName("AttachFileItem");
            var notice = (MenuItem)main.FindName("AttachNoticeItem");
            var example = menu.Items.OfType<MenuItem>().ElementAt(3);
            var clear = menu.Items.OfType<MenuItem>().ElementAt(4);
            var create = menu.Items.OfType<MenuItem>().ElementAt(5);
            Assert(menu.Items.Count == 8 &&
                   menu.Items.OfType<MenuItem>().Select(item => item.Header?.ToString()).SequenceEqual(new[]
                   {
                       "上传图片…", "上传文件…", "请先配置密钥并加载模型。", "填入示例", "清空输入", "新建对话"
                   }),
                "the restyled menu should retain every command and its dynamic notice");
            Assert(ReferenceEquals(image.Style, main.FindResource("ChatMenuAction")) &&
                   ReferenceEquals(file.Style, main.FindResource("ChatMenuAction")) &&
                   ReferenceEquals(example.Style, main.FindResource("ChatMenuAction")) &&
                   ReferenceEquals(clear.Style, main.FindResource("ChatMenuAction")) &&
                   ReferenceEquals(create.Style, main.FindResource("ChatMenuAction")),
                $"all five actions should use the rounded icon-row style: image={ReferenceEquals(image.Style, main.FindResource("ChatMenuAction"))} file={ReferenceEquals(file.Style, main.FindResource("ChatMenuAction"))} example={ReferenceEquals(example.Style, main.FindResource("ChatMenuAction"))} clear={ReferenceEquals(clear.Style, main.FindResource("ChatMenuAction"))} create={ReferenceEquals(create.Style, main.FindResource("ChatMenuAction"))}");
            Assert((string)image.Tag == "\uE91B" && (string)file.Tag == "\uE8A5" &&
                   (string)example.Tag == "\uE945" && (string)clear.Tag == "\uE894" &&
                   (string)create.Tag == "\uE710",
                "each action should keep its own fluent icon glyph");
            Assert(AutomationProperties.GetAutomationId(image) == "AttachImageItem" &&
                   AutomationProperties.GetName(image) == "上传图片" &&
                   AutomationProperties.GetAutomationId(file) == "AttachFileItem" &&
                   AutomationProperties.GetName(file) == "上传文件" &&
                   AutomationProperties.GetAutomationId(notice) == "AttachNoticeItem" &&
                   AutomationProperties.GetName(notice) == "请先配置密钥并加载模型。",
                "the restyle should preserve attachment automation ids and names");
            Assert(!image.IsEnabled && !file.IsEnabled && notice.Visibility == Visibility.Visible && !notice.IsEnabled,
                "without a loaded model both uploads should stay disabled and explain why");

            var noticeSurface = (Border)notice.Template.FindName("NoticeSurface", notice);
            var noticeBadge = (Border)notice.Template.FindName("NoticeBadge", notice);
            var noticeGlyph = (TextBlock)notice.Template.FindName("NoticeGlyph", notice);
            Assert(noticeSurface.CornerRadius == new CornerRadius(8) && noticeSurface.Opacity > .99 &&
                   ((SolidColorBrush)noticeSurface.Background).Color == Color.FromRgb(0xFF, 0xF7, 0xE8) &&
                   ((SolidColorBrush)noticeSurface.BorderBrush).Color == Color.FromRgb(0xF0, 0xDD, 0xBD) &&
                   ((SolidColorBrush)noticeBadge.Background).Color == Color.FromRgb(0xFF, 0xE9, 0xC7) &&
                   ((SolidColorBrush)noticeGlyph.Foreground).Color == Color.FromRgb(0x9A, 0x64, 0x18) &&
                   noticeGlyph.Text == "\uE946" && (string)notice.Tag == "\uE946",
                "the disabled explanation should be a warm information card rather than a dim grey row");
            Assert(!notice.Focusable && ((SolidColorBrush)notice.Foreground).Color == Color.FromRgb(0x7C, 0x53, 0x1B),
                "the notice should stay non-focusable and readable");

            var separators = menu.Items.OfType<Separator>().ToArray();
            Assert(separators.Length == 2 && separators.All(separator =>
                       ReferenceEquals(separator.Style, main.FindResource("ChatMenuDivider")) &&
                       separator.Margin == new Thickness(8, 4, 8, 4) && !separator.Focusable),
                "both command groups should be separated by the quiet themed dividers");
            Assert(create.IsEnabled && create.FontWeight == FontWeights.SemiBold &&
                   ((SolidColorBrush)create.Foreground).Color == Color.FromRgb(0, 0x6C, 0x63),
                "the primary new-conversation action should remain teal and emphasized");

            var row = (Border)image.Template.FindName("Row", image);
            var tile = (Border)image.Template.FindName("IconTile", image);
            var glyph = (TextBlock)image.Template.FindName("IconGlyph", image);
            Assert(row.CornerRadius == new CornerRadius(8) && tile.Width == 28 && tile.Height == 28 &&
                   tile.CornerRadius == new CornerRadius(8) &&
                   ((SolidColorBrush)tile.Background).Color == Color.FromRgb(0xED, 0xF6, 0xF4),
                "each action should have its rounded icon tile");
            Near(row.Opacity, .42, .002, "disabled upload row opacity");

            // A model that accepts only images should light up that row and keep the file row explained.
            typeof(MainWindow).GetField("selectedModel", InstanceAny)!.SetValue(main,
                new ModelInfo("ui-images", "Images", new[] { "low" }, "low", null, null, new ModelCapabilities(true)));
            Invoke(main, "RefreshAttachmentMenu");
            Pump(40);
            Assert(image.IsEnabled && !file.IsEnabled && notice.Visibility != Visibility.Visible &&
                   image.ToolTip == null && file.ToolTip?.ToString() == "当前模型不支持文件上传（以 API 回报能力为准）。",
                "refreshing the themed menu should still enable supported uploads and explain unsupported ones");
            Near(row.Opacity, 1, .002, "enabled upload row opacity");

            // With both capabilities present the warm notice disappears and the rows are all live.
            typeof(MainWindow).GetField("selectedModel", InstanceAny)!.SetValue(main,
                new ModelInfo("ui-all", "All", new[] { "low" }, "low", null, null, new ModelCapabilities(true, true)));
            Invoke(main, "RefreshAttachmentMenu");
            Pump(40);
            Assert(image.IsEnabled && file.IsEnabled && notice.Visibility != Visibility.Visible,
                "a model with image and file support should enable both upload commands without a warning");

            var highlighted = typeof(MenuItem).GetProperty("IsHighlighted", InstanceAny)
                              ?? throw new Exception("MenuItem.IsHighlighted was not found");
            highlighted.SetValue(image, true);
            Pump(30);
            row = (Border)image.Template.FindName("Row", image);
            tile = (Border)image.Template.FindName("IconTile", image);
            glyph = (TextBlock)image.Template.FindName("IconGlyph", image);
            Assert(((SolidColorBrush)row.Background).Color == Color.FromRgb(0xE8, 0xF5, 0xF1) &&
                   ((SolidColorBrush)tile.Background).Color == Color.FromRgb(0xCD, 0xEB, 0xE3) &&
                   ((SolidColorBrush)glyph.Foreground).Color == Color.FromRgb(0x00, 0x5B, 0x54) &&
                   ((SolidColorBrush)image.Foreground).Color == Color.FromRgb(0, 0x6C, 0x63),
                "hover or keyboard highlighting should tint the row, icon tile, glyph and label");
            highlighted.SetValue(image, false);
            Pump(30);
            Assert(((SolidColorBrush)row.Background).Color == Colors.Transparent &&
                   ((SolidColorBrush)tile.Background).Color == Color.FromRgb(0xED, 0xF6, 0xF4) &&
                   ((SolidColorBrush)glyph.Foreground).Color == Color.FromRgb(0, 0x6C, 0x63),
                "leaving a row should restore its quiet treatment");

            var prompt = (TextBox)main.FindName("Prompt");
            prompt.Text = "尚未发送的草稿";
            clear.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Pump(40);
            Assert(prompt.Text.Length == 0, "the themed clear command should still clear the composer");
        }
        finally
        {
            main.Close();
            service.Dispose();
            Pump(40);
        }
    }

    private static void SharingFiltersDoNotFlash()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(window.Dispatcher));
        var view = new SharingView
        {
            Width = 920,
            Height = 700,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };
        host.Children.Add(view);
        Pump(120);
        var stub = new SharingStub();
        try
        {
            var list = (ItemsControl)view.FindName("ShareList");
            var blank = (Border)view.FindName("Blank");
            var empty = (TextBlock)view.FindName("ShareEmpty");
            var status = (TextBlock)view.FindName("SharingStatus");
            var content = (Grid)view.FindName("ContentArea");
            var more = (Button)view.FindName("ShareMore");
            var refresh = (Button)view.FindName("ShareRefresh");
            var documents = (RadioButton)view.FindName("ShareDocuments");
            var skills = (RadioButton)view.FindName("ShareSkills");
            var mine = (CheckBox)view.FindName("ShareMine");

            view.Open(stub, CancellationToken.None);
            Assert(stub.Requests.Count == 1, "opening sharing should start one browse");
            var opening = stub.Requests[0];
            Assert(opening.Kind == "" && opening.Query == "" && !opening.Mine && opening.Cursor == null,
                "the initial browse should request all resources");
            Assert(blank.Visibility == Visibility.Visible && empty.Text == "正在加载…",
                "only the initial page entry shows its loading card");
            Assert(content.IsEnabled, "opening sharing should not disable its controls");

            stub.Complete(0, "more-documents", Shared("doc-1", "document", "已显示文档"));
            Pump(90);
            var documentsShown = list.ItemsSource;
            Assert(documentsShown != null && list.Items.Count == 1 && IdOf(list) == "doc-1",
                "the first response should render its resource");
            Assert(blank.Visibility == Visibility.Collapsed, "the results should cover the blank card");
            Assert(more.Visibility == Visibility.Visible, "a next cursor should expose load more");
            Assert(content.IsEnabled && refresh.IsEnabled && status.Text.Contains("已显示 1 项"),
                "a completed load should be interactive and report its count");

            documents.IsChecked = true;
            Assert(stub.Requests.Count == 2 && stub.Requests[1] is { Kind: "document", Query: "", Mine: false, Cursor: null },
                "switching to documents should request that tab");
            Assert(ReferenceEquals(list.ItemsSource, documentsShown) && list.Items.Count == 1 && IdOf(list) == "doc-1",
                "switching tabs must keep the current rendered list until its replacement arrives");
            Assert(blank.Visibility == Visibility.Collapsed, "switching tabs must not show the loading card");
            Assert(content.IsEnabled && refresh.IsEnabled && status.Text == "正在加载共享资源…",
                "switching tabs should only report progress in the footer and keep controls enabled");

            skills.IsChecked = true;
            Assert(stub.Requests.Count == 3 && stub.Requests[2] is { Kind: "skill", Query: "", Mine: false, Cursor: null },
                "a newer tab switch should request skills");
            Assert(stub.Requests[1].CancelRequested, "the superseded browse should be canceled");
            Assert(ReferenceEquals(list.ItemsSource, documentsShown) && IdOf(list) == "doc-1" && blank.Visibility == Visibility.Collapsed,
                "a superseded request must not blank the list");

            // The stub deliberately ignores cancellation to exercise the late-result guard too.
            stub.Complete(1, null, Shared("doc-late", "document", "迟到的文档"));
            Pump(80);
            Assert(ReferenceEquals(list.ItemsSource, documentsShown) && list.Items.Count == 1 && IdOf(list) == "doc-1",
                "a late response from an older tab must not replace the displayed resources");
            Assert(blank.Visibility == Visibility.Collapsed, "a canceled response must not show its empty state");

            stub.Complete(2, null, Shared("skill-1", "skill", "已显示技能"));
            Pump(90);
            var skillsShown = list.ItemsSource;
            Assert(!ReferenceEquals(skillsShown, documentsShown) && list.Items.Count == 1 && IdOf(list) == "skill-1",
                "the latest response should replace the list in one update");
            Assert(blank.Visibility == Visibility.Collapsed && more.Visibility == Visibility.Collapsed && status.Text.Contains("已显示 1 项"),
                "the replacement should settle the empty, load-more and status states");

            mine.IsChecked = true;
            Assert(stub.Requests.Count == 4 && stub.Requests[3] is { Kind: "skill", Query: "", Mine: true, Cursor: null },
                "the mine filter should request only my matching resources");
            stub.Fail(3, new ServiceError("共享服务暂不可用（503）。"));
            Pump(90);
            Assert(ReferenceEquals(list.ItemsSource, skillsShown) && IdOf(list) == "skill-1" && blank.Visibility == Visibility.Collapsed,
                "a failed filter request should keep the already displayed results");
            Assert(content.IsEnabled && status.Text == "共享服务暂不可用（503）。",
                "a failed filter request should keep controls enabled and explain the failure");

            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert(stub.Requests.Count == 5 && stub.Requests[4] is { Kind: "skill", Query: "", Mine: true, Cursor: null },
                "refresh should retry the current filter without resetting its cursor first");
            stub.Complete(4, "more-skills", Shared("skill-mine", "skill", "我的技能", mine: true));
            Pump(90);
            Assert(list.Items.Count == 1 && IdOf(list) == "skill-mine" && more.Visibility == Visibility.Visible,
                "a successful retry should show the new page and offer pagination");

            var beforeMore = list.ItemsSource;
            more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert(stub.Requests.Count == 6 &&
                   stub.Requests[5] is { Kind: "skill", Query: "", Mine: true, Cursor: "more-skills" },
                "load more should continue the currently displayed filter from its cursor");
            Assert(ReferenceEquals(list.ItemsSource, beforeMore) && list.Items.Count == 1 && IdOf(list) == "skill-mine",
                "load more should keep existing rows while it waits");
            stub.Complete(5, null, Shared("skill-next", "skill", "下一页技能", mine: true));
            Pump(90);
            Assert(list.Items.Count == 2 && IdOf(list, 0) == "skill-mine" && IdOf(list, 1) == "skill-next",
                "load more should append the next page to the existing rows");
            Assert(!ReferenceEquals(list.ItemsSource, beforeMore) && more.Visibility == Visibility.Collapsed && content.IsEnabled,
                "the appended page should publish a fresh list and settle the controls");
        }
        finally
        {
            view.Close();
            host.Children.Remove(view);
            Pump(40);
        }
    }

    private static string IdOf(ItemsControl list, int index = 0) => ((SharedResource)list.Items[index]).Id;

    private static SharedResource Shared(string id, string kind, string title, bool mine = false) =>
        new(id, kind, title, $"{title}的简介", $"{id}.md", 2048, new string('a', 64),
            mine ? "我" : "同学甲", "student", new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero), mine);

    private sealed class SharingStub : ISharingService
    {
        public List<SharingRequest> Requests { get; } = [];

        public Task<SharedPage> Browse(string kind, string query, bool mine, string? cursor, CancellationToken ct)
        {
            var request = new SharingRequest(kind, query, mine, cursor);
            Requests.Add(request);
            ct.Register(() => request.CancelRequested = true);
            return request.Completion.Task;
        }

        public Task Publish(string kind, string title, string description, string fileName, byte[] data, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<byte[]> Download(SharedResource item, CancellationToken ct) => throw new NotSupportedException();
        public Task Withdraw(string id, CancellationToken ct) => throw new NotSupportedException();

        public void Complete(int index, string? next, params SharedResource[] items) =>
            Requests[index].Completion.TrySetResult(new SharedPage(items, next));

        public void Fail(int index, Exception error) => Requests[index].Completion.TrySetException(error);
    }

    private sealed class SharingRequest(string kind, string query, bool mine, string? cursor)
    {
        public string Kind { get; } = kind;
        public string Query { get; } = query;
        public bool Mine { get; } = mine;
        public string? Cursor { get; } = cursor;
        public bool CancelRequested { get; set; }
        public TaskCompletionSource<SharedPage> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static Visibility JumpPill(bool conversation, bool following, bool follow, bool atEnd)
    {
        var method = typeof(MainWindow).GetMethod("JumpPillVisibility", StaticAny)
                     ?? throw new Exception("JumpPillVisibility not found");
        return (Visibility)method.Invoke(null, new object[] { conversation, following, follow, atEnd })!;
    }

    private static (Grid Root, Border Top, Border Target, Border Below, Canvas Layer, Border Frame, ComposerFrameMotion Motion)
        AddComposerHost()
    {
        var root = new Grid { Width = 420, Height = 300, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        var top = new Border { Height = 20, Background = Brushes.WhiteSmoke };
        var target = new Border { Height = 44, Background = Brushes.Transparent };
        var below = new Border { Height = 30, Background = Brushes.LightGray };
        var stack = new StackPanel();
        stack.Children.Add(top);
        stack.Children.Add(target);
        stack.Children.Add(below);
        var layer = new Canvas { IsHitTestVisible = false };
        var frame = new Border
        {
            Background = Brushes.White,
            BorderBrush = Brushes.Teal,
            BorderThickness = new Thickness(1),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
        };
        layer.Children.Add(frame);
        root.Children.Add(stack);
        root.Children.Add(layer);
        var motion = new ComposerFrameMotion(layer, frame, target);
        host.Children.Add(root);
        Pump(110);
        return (root, top, target, below, layer, frame, motion);
    }

    private static (Grid Root, Border Target, Border Frame, ComposerFrameMotion Motion) AddAnchoredComposerHost()
    {
        // Mirrors chat: a * row above and a bottom Auto row containing the composer.
        var root = new Grid { Width = 420, Height = 320, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var above = new Border
        {
            Background = Brushes.WhiteSmoke,
            Margin = new Thickness(0, 0, 0, 8),
            Child = new TextBlock { Text = "对话记录（上方星号行）", Margin = new Thickness(12) },
        };
        Grid.SetRow(above, 0);
        var target = new Border { Height = 44, Margin = new Thickness(0, 0, 0, 12), Background = Brushes.Transparent };
        Grid.SetRow(target, 1);
        var layer = new Canvas { IsHitTestVisible = false };
        Grid.SetRowSpan(layer, 2);
        var frame = new Border
        {
            Background = Brushes.White,
            BorderBrush = Brushes.Teal,
            BorderThickness = new Thickness(1),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
        };
        layer.Children.Add(frame);
        root.Children.Add(above);
        root.Children.Add(layer);
        root.Children.Add(target);
        var motion = new ComposerFrameMotion(layer, frame, target);
        host.Children.Add(root);
        Pump(120);
        return (root, target, frame, motion);
    }

    private static (Grid Root, Button Send, Button Stop, ChatActionHandoff Handoff) AddHandoff()
    {
        var root = new Grid
        {
            Width = 100,
            Height = 48,
            Margin = new Thickness(0, 330, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };
        var send = new Button { Content = "提交", Width = 86, Height = 40, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        var stop = new Button { Content = "■", Width = 34, Height = 40, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        root.Children.Add(send);
        root.Children.Add(stop);
        host.Children.Add(root);
        Pump(100);
        var handoff = new ChatActionHandoff(send, stop, root);
        return (root, send, stop, handoff);
    }

    private static void Test(string name, Action body)
    {
        currentTest = name;
        ResetHost();
        try
        {
            body();
            passed++;
            Console.WriteLine($"PASS  {name}");
        }
        catch (Exception ex)
        {
            var root = ex is TargetInvocationException { InnerException: not null } tie ? tie.InnerException! : ex;
            failed.Add(name);
            Console.WriteLine($"FAIL  {name}");
            Console.WriteLine($"      {root.GetType().Name}: {root.Message}");
        }
        finally
        {
            host.Children.Clear();
            Pump(12);
            SetAnimation(true);
        }
    }

    private static void ResetHost()
    {
        host.Children.Clear();
        SetAnimation(true);
        Pump(20);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void Near(double actual, double expected, double tolerance, string label)
    {
        if (double.IsNaN(actual) || Math.Abs(actual - expected) > tolerance)
            throw new Exception($"{label}: expected {expected:0.####} ± {tolerance:0.####}, got {actual:0.####}");
    }

    private static void Wheel(UIElement element, int delta, bool preview = false)
    {
        element.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta)
        {
            RoutedEvent = preview ? UIElement.PreviewMouseWheelEvent : UIElement.MouseWheelEvent
        });
    }

    private static void Pump(int ms)
    {
        var frame = new DispatcherFrame();
        // Sample at Render priority: below Normal (so it cannot preempt an animation tick that is
        // already queued) yet above Background/ContextIdle (which continuous Render work can starve
        // for the whole animation). Each tick therefore reflects the latest rendered frame.
        var timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(Math.Max(1, ms)),
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    /// <summary>
    /// Timed, render-aware sampling: poll rendered frames until the predicate is observed or the
    /// timeout expires. Callers still assert on the sampled values; nothing is skipped.
    /// </summary>
    private static bool Observe(Func<bool> predicate, int timeoutMs, int stepMs = 4)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            if (predicate()) return true;
            if (sw.ElapsedMilliseconds >= timeoutMs) return false;
            Pump(stepMs);
        }
    }

    /// <summary>
    /// Collects (Top, Height, Bottom) after each rendered dispatcher slice so a test can assert
    /// invariants across the whole tween, not only at one convenient midpoint.
    /// </summary>
    private static List<(double Top, double Height, double Bottom)> TraceFrames(ComposerFrameMotion motion, int durationMs, int stepMs = 6)
    {
        var samples = new List<(double Top, double Height, double Bottom)>();
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < durationMs)
        {
            Pump(stepMs);
            samples.Add((motion.FrameTop, motion.FrameHeight, motion.FrameBottom));
        }
        return samples;
    }

    private static T Field<T>(object target, string name) where T : class
    {
        var field = target.GetType().GetField(name, InstanceAny)
                    ?? throw new Exception($"field {name} not found on {target.GetType().Name}");
        return (T)(field.GetValue(target) ?? throw new Exception($"field {name} is null"));
    }

    private static void Invoke(object target, string method, params object?[] args)
    {
        var candidates = target.GetType().GetMethods(InstanceAny).Where(m => m.Name == method && m.GetParameters().Length == args.Length).ToArray();
        if (candidates.Length != 1) throw new Exception($"expected one {method}/{args.Length}, found {candidates.Length}");
        candidates[0].Invoke(target, args);
    }

    // ------------------------------------------------------------------ reflection into Motion

    private static void MotionInstall() => MotionType.GetMethod("Install", StaticAny)!.Invoke(null, null);

    private static void SetAnimation(bool? enabled) =>
        MotionType.GetProperty("AnimationOverride", StaticAny)!.SetValue(null, enabled);

    private static int Const(string name) => (int)MotionType.GetField(name, StaticAny)!.GetRawConstantValue()!;

    private static void MotionMove(FrameworkElement target, DependencyProperty property, double end, int ms, int delay = 0)
    {
        var method = MotionType.GetMethods(StaticAny).Single(m =>
            m.Name == "Move" && m.GetParameters().Length == 5 && m.GetParameters()[0].ParameterType == typeof(FrameworkElement));
        method.Invoke(null, new object[] { target, property, end, ms, delay });
    }

    private static void MotionEnter(FrameworkElement target, double distance, int ms)
    {
        var method = MotionType.GetMethods(StaticAny).Single(m => m.Name == "Enter");
        method.Invoke(null, new object[] { target, distance, ms, 0 });
    }

    private static void ButtonState(Button button, bool hovered, bool pressed, int ms)
    {
        var method = MotionType.GetMethod("ApplyButtonState", StaticAny)
                     ?? throw new Exception("ApplyButtonState not found");
        method.Invoke(null, new object[] { button, hovered, pressed, ms });
    }

    private static int TrackedButtonCount()
    {
        var list = (System.Collections.IList)MotionType.GetField("TrackedButtons", StaticAny)!.GetValue(null)!;
        return list.Count;
    }

    // ------------------------------------------------------------------ controls

    private static Border AddBox(double width, double height)
    {
        var box = new Border
        {
            Width = width,
            Height = height,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Background = Brushes.Teal,
        };
        host.Children.Add(box);
        return box;
    }

    private static Button AddButton(string content, double width)
    {
        var button = new Button
        {
            Content = content,
            Width = width,
            Height = 36,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };
        host.Children.Add(button);
        Pump(90);
        return button;
    }

    private static Border ButtonSurface(Button button)
    {
        button.ApplyTemplate();
        var surface = button.Template.FindName("Surface", button) as Border
                      ?? throw new Exception("button Surface not found in the shared template");
        var smooth = (DependencyProperty)MotionType.GetField("SmoothSurfaceProperty", StaticAny)!.GetValue(null)!;
        surface.SetValue(smooth, true);
        // Production attaches buttons lazily on the first routed input event. MouseEnter is the
        // normal path for a pointer user; raising it here also verifies the class handler exists.
        button.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseEnterEvent });
        Pump(20);
        Assert(button.RenderTransform is ScaleTransform, "button should receive a ScaleTransform on attach");
        ButtonState(button, false, false, 0);
        return surface;
    }

    private static ThinkingPanel AddThinking()
    {
        var panel = new ThinkingPanel
        {
            Width = 320,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };
        host.Children.Add(panel);
        Pump(70);
        return panel;
    }

    private static MarkdownView AddMarkdown(bool compact)
    {
        var view = new MarkdownView
        {
            Width = 430,
            Compact = compact,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };
        host.Children.Add(view);
        return view;
    }

    private static void CoachHomeAnimations()
    {
        CoachHomeView? view = null;
        CoachHomeView? quiet = null;
        try
        {
            view = new CoachHomeView();
            host.Children.Add(view);
            var loading = (Grid)view.FindName("LoadingPanel")!;
            var error = (FrameworkElement)view.FindName("ErrorPanel")!;
            var content = (ScrollViewer)view.FindName("ContentScroll")!;
            var today = (FrameworkElement)view.FindName("TodayPage")!;
            var queue = (FrameworkElement)view.FindName("QueuePage")!;
            var session = (Border)view.FindName("SessionPanel")!;
            var body = (StackPanel)view.FindName("SessionBody")!;
            var activeTab = typeof(CoachHomeView).GetField("activeTab", InstanceAny)!;
            Pump(80);

            loading.Visibility = Visibility.Collapsed;
            content.Visibility = Visibility.Visible;
            Pump(30);

            activeTab.SetValue(view, "queue");
            Invoke(view, "ShowActiveTab", true);
            Assert(queue.Visibility == Visibility.Visible && today.Visibility == Visibility.Collapsed,
                "tab switches should update page visibility synchronously");
            Assert(Observe(() => queue.Opacity is > .05 and < .95, 400), "tab switch should fade the incoming page");
            Pump(320);
            Near(queue.Opacity, 1, .01, "tab page settle");

            activeTab.SetValue(view, "today");
            Invoke(view, "ShowActiveTab", false);
            Pump(40);
            Near(today.Opacity, 1, .01, "non-animated tab sync opacity");

            Invoke(view, "ShowError", "读取失败");
            Assert(error.Visibility == Visibility.Visible && Observe(() => error.Opacity is > .05 and < .95, 400),
                "error state should enter through Motion");
            Pump(300);

            Invoke(view, "ShowLoadingState");
            Assert(loading.Visibility == Visibility.Visible && content.Visibility == Visibility.Collapsed &&
                   Observe(() => loading.Opacity is > .05 and < .95, 400), "loading state should enter through Motion");
            Pump(300);

            Invoke(view, "RevealContent");
            Assert(error.Visibility == Visibility.Collapsed && loading.Visibility == Visibility.Collapsed &&
                   content.Visibility == Visibility.Visible, "loaded state should replace the loading panel");
            Assert(Observe(() => content.Opacity is > .05 and < .95, 400), "loaded content should enter through Motion");
            Pump(320);
            Near(content.Opacity, 1, .01, "content settle");

            Invoke(view, "BeginSession");
            Assert(session.Visibility == Visibility.Visible && content.Visibility == Visibility.Collapsed,
                "session should take over the content area");
            Assert(Observe(() => session.Opacity is > .05 and < .95, 400), "session panel should enter through Motion");
            Pump(320);
            Near(session.Opacity, 1, .01, "session panel settle");

            Invoke(view, "ResetSessionBody"); // first render rides on the panel entrance
            Invoke(view, "ResetSessionBody"); // later question changes reveal the body
            body.Children.Add(new Border { Height = 24 });
            Assert(Observe(() => body.Opacity is > .05 and < .95, 400), "session body replacements should rise in through Motion");
            Pump(320);
            Near(body.Opacity, 1, .01, "session body settle");

            Invoke(view, "HideSession");
            view.Close();
            host.Children.Remove(view);
            view = null;

            SetAnimation(false);
            quiet = new CoachHomeView();
            host.Children.Add(quiet);
            var quietLoading = (Grid)quiet.FindName("LoadingPanel")!;
            var quietError = (FrameworkElement)quiet.FindName("ErrorPanel")!;
            var quietContent = (ScrollViewer)quiet.FindName("ContentScroll")!;
            var quietQueue = (FrameworkElement)quiet.FindName("QueuePage")!;
            var quietSession = (Border)quiet.FindName("SessionPanel")!;
            var quietBody = (StackPanel)quiet.FindName("SessionBody")!;
            var quietTab = typeof(CoachHomeView).GetField("activeTab", InstanceAny)!;
            Pump(60);
            quietLoading.Visibility = Visibility.Collapsed;
            quietContent.Visibility = Visibility.Visible;
            Pump(30);

            quietTab.SetValue(quiet, "queue");
            Invoke(quiet, "ShowActiveTab", true);
            Assert(quietQueue.Visibility == Visibility.Visible && !quietQueue.HasAnimatedProperties,
                "reduced motion should switch tabs without animation");
            Near(quietQueue.Opacity, 1, .001, "reduced-motion tab opacity");

            Invoke(quiet, "ShowError", "读取失败");
            Assert(quietError.Visibility == Visibility.Visible && !quietError.HasAnimatedProperties,
                "reduced motion should show errors without animation");
            Near(quietError.Opacity, 1, .001, "reduced-motion error opacity");

            Invoke(quiet, "RevealContent");
            Assert(quietContent.Visibility == Visibility.Visible && !quietContent.HasAnimatedProperties,
                "reduced motion should show content without animation");
            Near(quietContent.Opacity, 1, .001, "reduced-motion content opacity");

            Invoke(quiet, "BeginSession");
            Assert(quietSession.Visibility == Visibility.Visible && !quietSession.HasAnimatedProperties,
                "reduced motion should show the session without animation");
            Near(quietSession.Opacity, 1, .001, "reduced-motion session opacity");

            Invoke(quiet, "ResetSessionBody");
            Invoke(quiet, "ResetSessionBody");
            quietBody.Children.Add(new Border { Height = 20 });
            Pump(40);
            Assert(!quietBody.HasAnimatedProperties && Math.Abs(quietBody.Opacity - 1) < .001,
                "reduced motion should replace session content without animation");
            quiet.Close();
            host.Children.Remove(quiet);
            quiet = null;
        }
        finally
        {
            view?.Close();
            quiet?.Close();
            SetAnimation(true);
        }
    }

    private static void ModelPopupPosition()
    {
        var oldLeft = window.Left;
        var oldTop = window.Top;
        var menu = AddModelMenu();
        var popup = Field<Popup>(menu, "Menu");
        var pill = Field<Button>(menu, "Pill");
        var surface = Field<Border>(menu, "Surface");
        try
        {
            // Keep both popup and anchor inside the work area so screen clamping cannot mask drift.
            window.Left = SystemParameters.WorkArea.Right - 760;
            window.Top = SystemParameters.WorkArea.Bottom - 440;
            menu.Margin = new Thickness(500, 350, 0, 0);
            menu.Width = double.NaN;
            popup.Opacity = 0;
            Pump(120);
            PillClick(menu);
            void CheckPosition()
            {
                Pump(250);
                Assert(popup.IsOpen && surface.ActualWidth > pill.ActualWidth, "expected a narrow model pill");
                var anchor = pill.PointToScreen(new Point(pill.ActualWidth, 0));
                var edge = surface.PointToScreen(new Point(surface.ActualWidth, surface.ActualHeight));
                Near(edge.X, anchor.X, 2, $"model popup right edge (surface {surface.ActualWidth}, gap {anchor.Y - edge.Y}, dpi {VisualTreeHelper.GetDpi(pill).DpiScaleX})");
                Near(anchor.Y - edge.Y, 14 * VisualTreeHelper.GetDpi(pill).DpiScaleY, 2, "model popup gap");
            }
            CheckPosition();
            foreach (var view in new[] { "ModelsView", "EffortView", "MainView" })
            {
                Invoke(menu, "ShowView", Field<FrameworkElement>(menu, view));
                CheckPosition();
            }
        }
        finally
        {
            popup.IsOpen = false;
            window.Left = oldLeft;
            window.Top = oldTop;
        }
    }

    private static ModelMenu AddModelMenu()
    {
        var menu = new ModelMenu
        {
            Width = 360,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };
        host.Children.Add(menu);
        Pump(120);
        return menu;
    }

    private static void PillClick(ModelMenu menu)
    {
        var pill = Field<Button>(menu, "Pill");
        Invoke(menu, "PillClick", pill, new RoutedEventArgs(Button.ClickEvent, pill));
    }

    private static string longText(int lines, int seed = 0)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < lines; i++)
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append($"推理步骤 {seed + i + 1}：先检查已知条件，再整理等式并验证边界情况，最后给出结论。");
        }
        return sb.ToString();
    }

    private static string BuildLongMarkdown(int paragraphs)
    {
        var sb = new StringBuilder();
        sb.Append("## 导数练习\n\n");
        sb.Append("设函数 $f(x) = x^2 + 1$，求导数。\n\n");
        sb.Append("**第一步** 使用幂函数法则：\n\n");
        sb.Append("$$f'(x) = 2x$$\n\n");
        sb.Append("- 列表一：$x$ 的系数\n- 列表二：常数项\n\n");
        sb.Append("```csharp\nvar a = 1;\nvar b = 2;\n```\n\n");
        for (var i = 1; i <= paragraphs; i++)
        {
            sb.Append($"第 {i:00} 段：继续推导 $x_{i} + {i}$，并说明 **结论 {i}** 的稳定性。\n\n");
        }
        return sb.ToString();
    }

    // ------------------------------------------------------------------ FlowDocument inspection

    private static IEnumerable<Block> BlockTree(Block block)
    {
        yield return block;
        switch (block)
        {
            case Section section:
                foreach (var child in section.Blocks) foreach (var nested in BlockTree(child)) yield return nested;
                break;
            case WpfList list:
                foreach (var item in list.ListItems)
                    foreach (var child in item.Blocks)
                        foreach (var nested in BlockTree(child))
                            yield return nested;
                break;
            case Table table:
                foreach (var group in table.RowGroups)
                    foreach (var row in group.Rows)
                        foreach (var cell in row.Cells)
                            foreach (var child in cell.Blocks)
                                foreach (var nested in BlockTree(child))
                                    yield return nested;
                break;
        }
    }

    private static IEnumerable<Inline> InlineTree(Inline inline)
    {
        yield return inline;
        if (inline is Span span)
            foreach (var child in span.Inlines)
                foreach (var nested in InlineTree(child))
                    yield return nested;
    }

    private static IEnumerable<Inline> InlinesOf(Block block)
    {
        switch (block)
        {
            case Paragraph paragraph:
                foreach (var inline in paragraph.Inlines)
                    foreach (var nested in InlineTree(inline))
                        yield return nested;
                break;
            case WpfList list:
                foreach (var item in list.ListItems)
                    foreach (var child in item.Blocks)
                        foreach (var nested in InlinesOf(child))
                            yield return nested;
                break;
            case Section section:
                foreach (var child in section.Blocks)
                    foreach (var nested in InlinesOf(child))
                        yield return nested;
                break;
            case Table table:
                foreach (var group in table.RowGroups)
                    foreach (var row in group.Rows)
                        foreach (var cell in row.Cells)
                            foreach (var child in cell.Blocks)
                                foreach (var nested in InlinesOf(child))
                                    yield return nested;
                break;
        }
    }

    private static List<InlineUIContainer> InlineFormulaContainers(FlowDocument document) =>
        document.Blocks.SelectMany(BlockTree).SelectMany(InlinesOf).OfType<InlineUIContainer>()
            .Where(c => c.Child is Image).ToList();

    private static List<BlockUIContainer> DisplayFormulaBlocks(FlowDocument document) =>
        document.Blocks.SelectMany(BlockTree).OfType<BlockUIContainer>()
            .Where(c => ContainsImage(c.Child)).ToList();

    private static bool ContainsImage(object? node) => node switch
    {
        Image => true,
        Border border => ContainsImage(border.Child),
        ScrollViewer viewer => ContainsImage(viewer.Content),
        ContentControl control => ContainsImage(control.Content),
        Panel panel => panel.Children.Cast<object>().Any(ContainsImage),
        _ => false,
    };

    private static string PlainText(TextBlock block) => string.Concat(block.Inlines.OfType<Run>().Select(r => r.Text));

    private static string DocumentText(FlowDocument document) =>
        string.Concat(document.Blocks.SelectMany(BlockTree).SelectMany(InlinesOf).OfType<Run>().Select(r => r.Text));
}
