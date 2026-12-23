using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace FinEduApp;

internal sealed class TextbookStageItem
{
    public string Key { get; init; } = "";
    public string Number { get; init; } = "";
    public string Title { get; init; } = "";
    public string StateText { get; init; } = "";
    public bool Selected { get; init; }
    public bool Busy { get; init; }
}

public partial class TextbookView : UserControl
{
    private static readonly Brush Ink = Freeze(23, 47, 57);
    private static readonly Brush Muted = Freeze(91, 114, 123);
    private static readonly Brush Teal = Freeze(0, 108, 99);
    private static readonly Brush Line = Freeze(220, 229, 230);
    private static readonly Brush PaleTeal = Freeze(231, 245, 241);
    private static readonly Brush Mist = Freeze(244, 248, 248);
    private static readonly Brush Amber = Freeze(150, 92, 16);
    private static readonly Brush PaleAmber = Freeze(255, 243, 220);
    private static readonly Brush Danger = Freeze(168, 71, 37);
    private static readonly Brush PaleDanger = Freeze(253, 235, 228);

    private Backend? backend;
    private CancellationTokenSource? linked;
    private CancellationToken token;
    private List<TextbookProject> projects = [];
    private ModelInfo[] models = [];
    private ModelInfo? selectedModel;
    private string selectedEffort = "none";
    private string modelNotice = "";
    private bool modelNoticeIsError;
    private bool modelBusy;
    private bool modelCanRefresh;
    private int modelLoad;
    private TextbookProject? current;
    private string selectedStage = "";
    private string selectedChapterId = "";
    private string preferredModelId = "";
    private string preferredEffort = "none";
    private string serverSignature = "";
    private string? pollingId;
    private bool bindingProjects;
    private bool creating;
    private bool acting;
    private readonly Dictionary<string, string> notes = [];

    public event Action? Back;

    public TextbookView()
    {
        InitializeComponent();
        ModelSelector.ModelPicked += PickModel;
        ModelSelector.EffortPicked += PickEffort;
        ModelSelector.ResetRequested += ResetModelSelection;
        ModelSelector.RefreshRequested += ReloadModelsAsync;
    }

    private static SolidColorBrush Freeze(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private bool HasModel => selectedModel != null;

    internal void Open(Backend service, CancellationToken lifetimeToken, string? modelId = null, string? effort = null)
    {
        Close();
        backend = service;
        linked = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        token = linked.Token;
        preferredModelId = modelId ?? "";
        preferredEffort = effort ?? "none";
        notes.Clear();
        projects = [];
        models = [];
        selectedModel = null;
        selectedEffort = "none";
        modelNotice = "正在读取 DeepSeek 模型列表…";
        modelNoticeIsError = false;
        modelBusy = true;
        modelCanRefresh = false;
        current = null;
        selectedStage = "";
        selectedChapterId = "";
        creating = false;
        acting = false;
        serverSignature = "";
        pollingId = null;
        SetStatus("正在加载教材项目…");
        ShowWelcome();
        RenderModelMenu();
        _ = LoadInitialAsync();
    }

    public void Close()
    {
        linked?.Cancel();
        linked?.Dispose();
        linked = null;
        backend = null;
        token = CancellationToken.None;
        current = null;
        projects = [];
        models = [];
        selectedModel = null;
        selectedEffort = "none";
        modelLoad++;
        modelNotice = "";
        modelNoticeIsError = false;
        modelBusy = false;
        modelCanRefresh = false;
        selectedStage = "";
        selectedChapterId = "";
        creating = false;
        acting = false;
        serverSignature = "";
        pollingId = null;
        notes.Clear();
        bindingProjects = true;
        ProjectList.ItemsSource = null;
        bindingProjects = false;
        StageStrip.ItemsSource = null;
        StageHost.Children.Clear();
        RenderModelMenu();
        ListEmpty.Visibility = Visibility.Visible;
        ProjectCount.Text = "";
        SetStatus("");
        ShowWelcome();
    }

    private void SetStatus(string text, bool error = false)
    {
        TextbookStatus.Text = text;
        TextbookStatus.Foreground = error ? Danger : Muted;
    }

    private void SetError(Exception ex)
    {
        if (ex is OperationCanceledException) return;
        var message = ex is ServiceError or FileNotFoundException or IOException
            ? ex.Message
            : ex is HttpRequestException ? $"无法连接本地服务：{ex.Message}" : ex.Message;
        SetStatus(message, true);
    }

    private bool IsClear => backend != null && !token.IsCancellationRequested && current != null;

    private async Task LoadInitialAsync()
    {
        try
        {
            var service = backend;
            if (service == null) return;
            var list = await service.TextbookProjects(token);
            if (service != backend || token.IsCancellationRequested) return;
            projects = [.. list];
            BindProjects(null);
            await RefreshModelsAsync();
            if (service != backend || token.IsCancellationRequested) return;
            if (projects.Count > 0)
                await OpenProjectAsync(projects[0].Id);
            else
            {
                ShowWelcome();
                SetStatus("还没有教材项目，点击「新建教材」开始。");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { SetError(ex); }
    }

    private async Task ReloadAsync(bool keepCurrent)
    {
        var service = backend;
        if (service == null) return;
        SetStatus("正在刷新…");
        var keepId = keepCurrent ? current?.Id : null;
        var list = await service.TextbookProjects(token);
        if (service != backend || token.IsCancellationRequested) return;
        projects = [.. list];
        if (keepId != null && projects.All(p => p.Id != keepId)) keepId = null;
        BindProjects(keepId);
        if (keepId != null)
            await OpenProjectAsync(keepId, preserveStage: true);
        else
        {
            current = null;
            serverSignature = "";
            creating = false;
            ShowWelcome();
            SetStatus("还没有教材项目，点击「新建教材」开始。");
        }
    }

    private void RenderModelMenu() =>
        ModelSelector.SetState(models, selectedModel, selectedEffort, modelNotice, modelNoticeIsError, modelBusy, modelCanRefresh);

    private void SetModelState(string notice, bool isError, bool busy, bool canRefresh)
    {
        modelNotice = notice;
        modelNoticeIsError = isError;
        modelBusy = busy;
        modelCanRefresh = canRefresh;
        RenderModelMenu();
        if (current != null && !creating) RenderProject();
    }

    private async void ReloadModelsAsync() => await RefreshModelsAsync();

    private async Task RefreshModelsAsync()
    {
        var service = backend;
        if (service == null || token.IsCancellationRequested) return;
        var previousModelId = selectedModel?.Id ?? preferredModelId;
        var previousEffort = selectedModel != null ? selectedEffort : preferredEffort;
        var request = ++modelLoad;
        models = [];
        selectedModel = null;
        selectedEffort = "none";
        SetModelState("正在读取 DeepSeek 模型列表…", false, true, false);
        try
        {
            var loaded = await service.Models(token);
            if (request != modelLoad || service != backend || token.IsCancellationRequested) return;
            models = loaded ?? [];
            var previous = models.FirstOrDefault(m => m.Id == previousModelId);
            var next = previous ?? models.FirstOrDefault();
            selectedModel = next;
            selectedEffort = next?.ResolveEffort(previous != null ? previousEffort : null) ?? "none";
            var failure = next == null ? "未找到可用的文本模型，请刷新重试。" : "";
            SetModelState(failure, failure.Length > 0, false, true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (request != modelLoad || service != backend || token.IsCancellationRequested) return;
            models = [];
            selectedModel = null;
            selectedEffort = "none";
            SetModelState(ex is ServiceError ? ex.Message : "无法读取模型列表，请刷新重试。", true, false, true);
        }
    }

    private void PickModel(ModelInfo model)
    {
        selectedEffort = model.ResolveEffort(selectedModel?.Id == model.Id ? selectedEffort : null);
        selectedModel = model;
        SetModelState(modelNotice, modelNoticeIsError, modelBusy, modelCanRefresh);
    }

    private void PickEffort(string effort)
    {
        if (selectedModel == null) return;
        selectedEffort = selectedModel.ResolveEffort(effort);
        SetModelState(modelNotice, modelNoticeIsError, modelBusy, modelCanRefresh);
    }

    private void ResetModelSelection()
    {
        var first = models.FirstOrDefault();
        if (first == null) return;
        selectedModel = first;
        selectedEffort = first.ResolveEffort();
        SetModelState(modelNotice, modelNoticeIsError, modelBusy, modelCanRefresh);
    }

    private string ModelId => selectedModel?.Id ?? "";
    private string Effort => selectedModel?.ResolveEffort(selectedEffort) ?? "none";

    private void BindProjects(string? selectedId)
    {
        bindingProjects = true;
        ProjectList.ItemsSource = null;
        ProjectList.ItemsSource = projects;
        ProjectList.SelectedItem = selectedId == null ? null : projects.FirstOrDefault(p => p.Id == selectedId);
        bindingProjects = false;
        ListEmpty.Visibility = projects.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ProjectCount.Text = projects.Count == 0 ? "" : $"{projects.Count} 个";
    }

    private void UpsertProject(TextbookProject project)
    {
        var index = projects.FindIndex(p => p.Id == project.Id);
        if (index >= 0) projects[index] = project;
        else projects.Insert(0, project);
    }

    private void EnterPanel(FrameworkElement panel)
    {
        // Match the main workspace's 240 ms page rhythm. Hide the outgoing panel at once so only
        // the incoming one animates; selecting the already visible panel must not replay it.
        var wasVisible = panel.Visibility == Visibility.Visible;
        foreach (var candidate in new FrameworkElement[] { WelcomePanel, CreatePanel, ProjectPanel })
        {
            if (ReferenceEquals(candidate, panel) || candidate.Visibility != Visibility.Visible) continue;
            candidate.BeginAnimation(UIElement.OpacityProperty, null);
            if (candidate.RenderTransform is TranslateTransform { IsFrozen: false } offset)
            {
                offset.BeginAnimation(TranslateTransform.YProperty, null);
                offset.Y = 0;
            }
            candidate.Visibility = Visibility.Collapsed;
        }
        if (wasVisible) return;
        panel.Visibility = Visibility.Visible;
        if (!IsLoaded || !Motion.Enabled) return;
        Motion.Enter(panel, 10, Motion.Page);
    }

    private void ShowWelcome() => EnterPanel(WelcomePanel);

    private void ShowCreate() => EnterPanel(CreatePanel);

    private void ShowProjectPanel() => EnterPanel(ProjectPanel);

    private void NewProjectClick(object sender, RoutedEventArgs e)
    {
        if (backend == null || token.IsCancellationRequested) return;
        creating = true;
        NewTitleBox.Text = "";
        NewSubjectBox.Text = "";
        NewAudienceBox.Text = "";
        NewRequirementsBox.Text = "";
        NewError.Visibility = Visibility.Collapsed;
        CreateConfirmButton.IsEnabled = true;
        ShowCreate();
        Dispatcher.BeginInvoke(new Action(() => NewTitleBox.Focus()), System.Windows.Threading.DispatcherPriority.Input);
    }

    private void CreateCancelClick(object sender, RoutedEventArgs e)
    {
        creating = false;
        if (current != null) RenderProject();
        else ShowWelcome();
    }

    private async void CreateConfirmClick(object sender, RoutedEventArgs e)
    {
        if (backend == null || token.IsCancellationRequested || acting) return;
        var title = NewTitleBox.Text.Trim();
        var subject = NewSubjectBox.Text.Trim();
        var audience = NewAudienceBox.Text.Trim();
        var requirements = NewRequirementsBox.Text.Trim();
        string? problem = string.IsNullOrEmpty(title) ? "请填写教材名称。" :
            title.Length > 80 ? "教材名称不能超过 80 个字符。" :
            subject.Length > 120 ? "学科不能超过 120 个字符。" :
            audience.Length > 120 ? "适用对象不能超过 120 个字符。" :
            requirements.Length > 2000 ? "教学要求不能超过 2000 个字符。" : null;
        if (problem != null)
        {
            NewErrorText.Text = problem;
            NewError.Visibility = Visibility.Visible;
            return;
        }
        acting = true;
        CreateConfirmButton.IsEnabled = false;
        NewError.Visibility = Visibility.Collapsed;
        SetStatus("正在创建教材项目…");
        try
        {
            var project = await backend.TextbookCreate(title, subject, audience, requirements, token);
            if (token.IsCancellationRequested) return;
            creating = false;
            notes.Clear();
            selectedStage = "materials";
            selectedChapterId = "";
            current = project;
            serverSignature = JsonSerializer.Serialize(project);
            UpsertProject(project);
            BindProjects(project.Id);
            ShowProjectPanel();
            RenderProject();
            SetStatus("教材项目已创建。先导入至少一份材料，再开始内容分析。");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            SetError(ex);
            NewErrorText.Text = ex.Message;
            NewError.Visibility = Visibility.Visible;
        }
        finally
        {
            acting = false;
            CreateConfirmButton.IsEnabled = true;
        }
    }

    private async void RefreshClick(object sender, RoutedEventArgs e)
    {
        if (backend == null || acting) return;
        try { await ReloadAsync(keepCurrent: current != null); if (current != null) SetIdleStatus(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { SetError(ex); }
    }

    private void CloseClick(object sender, RoutedEventArgs e)
    {
        Close();
        Back?.Invoke();
    }

    private async void ProjectSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (bindingProjects || backend == null || token.IsCancellationRequested) return;
        if (ProjectList.SelectedItem is not TextbookProject summary || summary.Id == current?.Id) return;
        try
        {
            await OpenProjectAsync(summary.Id);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { SetError(ex); }
    }

    private async Task OpenProjectAsync(string id, bool preserveStage = false)
    {
        var service = backend;
        if (service == null || token.IsCancellationRequested) return;
        if (current?.Id != id)
        {
            notes.Clear();
            selectedStage = "";
            selectedChapterId = "";
            creating = false;
        }
        var project = await service.TextbookProject(id, token);
        if (service != backend || token.IsCancellationRequested || current?.Id != id && !projects.Any(p => p.Id == id)) return;
        if (current?.Id != id && selectedStage != "" && !preserveStage)
        {
            // Defensive: selecting another project resets the focused stage explicitly.
            selectedStage = "";
        }
        current = project;
        serverSignature = JsonSerializer.Serialize(project);
        if (!preserveStage)
        {
            if (selectedStage == "" || project.Id != id) selectedStage = project.Stage;
            selectedChapterId = "";
        }
        if (!TextbookText.Keys.Contains(selectedStage)) selectedStage = project.Stage;
        UpsertProject(project);
        BindProjects(project.Id);
        RenderProject();
        StartPollIfBusy(project);
        SetIdleStatus();
    }

    private void SetIdleStatus()
    {
        if (current == null) return;
        if (current.Busy != null)
        {
            SetStatus($"正在{TextbookText.Title(current.Busy.Stage)}，请稍候…");
            return;
        }
        if (current.Stage == "export")
            SetStatus("全部章节已确认，可以导出最终 Markdown。");
        else
            SetStatus($"当前阶段：{current.StageText}。每次变更都已保存到本机账户工作区。");
    }

    private void StartPollIfBusy(TextbookProject project)
    {
        if (project.Busy == null || backend == null || token.IsCancellationRequested) return;
        if (pollingId == project.Id) return;
        _ = PollProjectAsync(project.Id);
    }

    private async Task PollProjectAsync(string id)
    {
        pollingId = id;
        try
        {
            while (!token.IsCancellationRequested && current?.Id == id && current.Busy != null && backend != null)
            {
                await Task.Delay(1100, token);
                if (token.IsCancellationRequested || current?.Id != id) break;
                var service = backend;
                if (service == null) break;
                var next = await service.TextbookProject(id, token);
                if (token.IsCancellationRequested || service != backend || current?.Id != id) break;
                var signature = JsonSerializer.Serialize(next);
                var changed = signature != serverSignature;
                current = next;
                serverSignature = signature;
                if (changed)
                {
                    UpsertProject(next);
                    BindProjects(id);
                    RenderProject();
                }
                if (next.Busy == null)
                {
                    pollingId = null;
                    if (!creating && selectedStage == "chapters" && current != null)
                    {
                        var c = current.Chapters.FirstOrDefault(x => x.Id == selectedChapterId);
                        if (c == null || c.State == "pending") EnsureChapterSelection();
                        RenderProject();
                    }
                    SetIdleStatus();
                    break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { SetError(ex); }
        finally
        {
            if (pollingId == id) pollingId = null;
        }
    }

    private void ApplyServerProject(TextbookProject project, string? focusStage = null)
    {
        current = project;
        serverSignature = JsonSerializer.Serialize(project);
        if (focusStage != null) selectedStage = focusStage;
        if (string.IsNullOrEmpty(selectedStage) || !TextbookText.Keys.Contains(selectedStage))
            selectedStage = project.Stage;
        UpsertProject(project);
        BindProjects(project.Id);
        RenderProject();
        StartPollIfBusy(project);
    }

    private void RenderProject()
    {
        if (current == null) return;
        if (!TextbookText.Keys.Contains(selectedStage)) selectedStage = current.Stage;
        ProjectTitle.Text = current.Title;
        var meta = new List<string>();
        if (!string.IsNullOrWhiteSpace(current.Subject)) meta.Add("学科：" + current.Subject);
        if (!string.IsNullOrWhiteSpace(current.Audience)) meta.Add("对象：" + current.Audience);
        meta.Add("更新 " + current.UpdatedShort);
        ProjectMeta.Text = string.Join(" · ", meta);
        var stageState = current.Stages.FirstOrDefault(s => s.Key == current.Stage)?.State ?? current.CurrentStageState ?? "ready";
        ProjectStageText.Text = $"{current.StageText} · {TextbookText.State(stageState)}";
        ApplyBadgeColors(stageState);
        RenderStageStrip();
        if (!creating) ShowProjectPanel();
        RenderStageHost();
    }

    private void ApplyBadgeColors(string state)
    {
        if (state is "approved")
        {
            ProjectStageBadge.Background = PaleTeal;
            ProjectStageText.Foreground = Teal;
        }
        else if (state is "review")
        {
            ProjectStageBadge.Background = PaleAmber;
            ProjectStageText.Foreground = Amber;
        }
        else if (state is "error" or "rejected")
        {
            ProjectStageBadge.Background = PaleDanger;
            ProjectStageText.Foreground = Danger;
        }
        else
        {
            ProjectStageBadge.Background = Mist;
            ProjectStageText.Foreground = Muted;
        }
    }

    private void RenderStageStrip()
    {
        if (current == null) return;
        var items = new List<TextbookStageItem>();
        for (var i = 0; i < TextbookText.Keys.Length; i++)
        {
            var key = TextbookText.Keys[i];
            var state = current.Stages.FirstOrDefault(s => s.Key == key)?.State ?? (key == current.Stage ? "ready" : "pending");
            var label = TextbookText.State(state);
            if (key == "materials" && current.Materials.Length > 0) label = $"已导入 {current.Materials.Length} 份";
            if (key == "export" && current.Exports.Length > 0) label = $"已导出 {current.Exports.Length} 次";
            if (current.Busy?.Stage == key) label = "生成中…";
            items.Add(new TextbookStageItem
            {
                Key = key, Number = $"0{i + 1}", Title = TextbookText.Title(key), StateText = label,
                Selected = key == selectedStage, Busy = current.Busy?.Stage == key,
            });
        }
        StageStrip.ItemsSource = items;
    }

    private void StageClick(object sender, RoutedEventArgs e)
    {
        if (current == null || sender is not Button { Tag: string key } || !TextbookText.Keys.Contains(key)) return;
        selectedStage = key;
        if (key == "chapters") EnsureChapterSelection();
        RenderProject();
    }

    private void EnsureChapterSelection()
    {
        if (current == null) return;
        if (current.Chapters.Length == 0)
        {
            selectedChapterId = "";
            return;
        }
        if (current.Chapters.Any(c => c.Id == selectedChapterId)) return;
        selectedChapterId = (current.Chapters.FirstOrDefault(c => c.State is "review" or "running" or "rejected" or "error")
                             ?? current.Chapters[0]).Id;
    }

    private void RenderStageHost()
    {
        StageHost.Children.Clear();
        if (current == null) return;
        switch (selectedStage)
        {
            case "materials": RenderMaterials(); break;
            case "analysis": RenderDraftStage("analysis", current.Analysis); break;
            case "outline": RenderDraftStage("outline", current.Outline); break;
            case "sample": RenderDraftStage("sample", current.Sample); break;
            case "chapters": RenderChapters(); break;
            case "export": RenderExport(); break;
        }
    }

    private static TextBlock Label(string text, double size = 13, FontWeight? weight = null, Brush? foreground = null, bool wrap = false)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = size,
            FontWeight = weight ?? FontWeights.Normal,
            Foreground = foreground ?? Ink,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
        };
        return block;
    }

    private static Border Notice(string text, Brush? foreground = null, Brush? background = null)
    {
        return new Border
        {
            Background = background ?? PaleTeal,
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 0, 0, 8),
            Child = new TextBlock
            {
                Text = text, Foreground = foreground ?? Teal, FontSize = 12.5, TextWrapping = TextWrapping.Wrap,
                LineHeight = 19,
            },
        };
    }

    private Button ActionButton(string text, bool primary, RoutedEventHandler click, string? automationId = null)
    {
        var button = new Button
        {
            Content = text, Margin = new Thickness(0, 0, 8, 0),
            Style = (Style)FindResource(primary ? "PrimaryCompact" : "SecondaryCompact"),
        };
        AutomationProperties.SetName(button, text);
        if (automationId != null) AutomationProperties.SetAutomationId(button, automationId);
        button.Click += click;
        return button;
    }

    private TextBox NoteBox(string key, string fallback)
    {
        if (!notes.TryGetValue(key, out var initial)) initial = fallback ?? "";
        notes[key] = initial;
        var box = new TextBox
        {
            Text = initial, FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = 13,
            Padding = new Thickness(9, 6, 9, 6), BorderBrush = Line, BorderThickness = new Thickness(1),
            Background = Freeze(251, 253, 253), Foreground = Ink, MaxLength = 2000,
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 58,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        box.SetResourceReference(FrameworkElement.StyleProperty, "FieldTextBox");
        AutomationProperties.SetName(box, "修改意见");
        box.TextChanged += (_, _) => notes[key] = box.Text;
        return box;
    }

    private static Border Preview(string markdown)
    {
        return new Border
        {
            Background = Freeze(250, 252, 252), BorderBrush = Line, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(0),
            Child = new MarkdownView { Text = markdown, FontSize = 14, Margin = new Thickness(14, 12, 10, 12) },
        };
    }

    private static TextBlock StateValue(string state)
    {
        var color = state switch
        {
            "approved" => Teal,
            "review" => Amber,
            "error" or "rejected" => Danger,
            _ => Muted,
        };
        return Label(TextbookText.State(state), 12, FontWeights.SemiBold, color);
    }

    private static string StateSentence(string state) => state switch
    {
        "idle" => "尚未开始",
        "pending" => "等待生成",
        "running" => "正在生成…",
        "review" => "草稿已生成，等待确认",
        "approved" => "已确认",
        "rejected" => "已驳回",
        "error" => "生成失败",
        _ => TextbookText.State(state),
    };

    private void RenderMaterials()
    {
        if (current == null) return;
        var project = current;
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var head = new StackPanel();
        head.Children.Add(Label("材料导入", 17, FontWeights.SemiBold));
            head.Children.Add(Notice(project.Materials.Length == 0
            ? "先导入至少一份材料。支持 Markdown、TXT 和可提取文本的 PDF，单个文件不超过 8 MB，最多 20 份。"
            : "材料只保存在当前教师账户的项目目录中。若已开始后续阶段，材料清单会锁定，不能再添加。",
            Muted, Mist));
        root.Children.Add(head);

            if (project.Materials.Length == 0)
        {
            var empty = new Border
            {
                Background = Freeze(250, 252, 252), BorderBrush = Line, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10), Margin = new Thickness(0, 0, 0, 8),
                Child = new StackPanel
                {
                    VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
                    Children =
                    {
                        Label("还没有材料", 17, FontWeights.SemiBold),
                        Label("点击下方「导入材料」，可以一次选择多个文件。", 12.5, foreground: Muted, wrap: true)
                            .WithMargin(0, 6, 0, 0),
                    },
                },
            };
            Grid.SetRow(empty, 1);
            root.Children.Add(empty);
        }
        else
        {
            var list = new StackPanel();
            foreach (var material in project.Materials)
            {
                var card = new Border
                {
                    Background = Freeze(250, 252, 252), BorderBrush = Line, BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(9), Padding = new Thickness(12, 8, 12, 8),
                    Margin = new Thickness(0, 0, 0, 6),
                    Child = new StackPanel
                    {
                        Children =
                        {
                            Label(material.Name, 13.5, FontWeights.SemiBold),
                            Label($"{material.Detail} · 导入于 {TextbookText.Time(material.CreatedAt)}", 11.5, foreground: Muted)
                                .WithMargin(0, 4, 0, 0),
                        },
                    },
                };
                list.Children.Add(card);
            }
            var scroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = list, Margin = new Thickness(0, 0, 0, 8),
            };
            Grid.SetRow(scroll, 1);
            root.Children.Add(scroll);
        }

        var footer = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        var upload = ActionButton("导入材料…", true, async (_, _) => await UploadMaterialsAsync(), "TextbookUpload");
        upload.IsEnabled = !project.IsBusy;
        footer.Children.Add(upload);
            var canAnalyze = !project.IsBusy && project.Stage == "materials" && project.Materials.Length > 0;
            if (project.Materials.Length > 0)
        {
            var next = ActionButton("开始内容分析", false, (_, _) =>
            {
                selectedStage = "analysis";
                RenderProject();
            }, "TextbookGoAnalysis");
            next.IsEnabled = canAnalyze && project.Analysis.State is "idle";
            if (project.Analysis.State != "idle") next.Visibility = Visibility.Collapsed;
            footer.Children.Add(next);
        }
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);
        StageHost.Children.Add(root);
    }

    private async Task UploadMaterialsAsync()
    {
        if (!IsClear || acting || current == null || backend == null) return;
        if (current.IsBusy) { SetStatus("当前项目有生成任务正在进行，请稍候…", true); return; }
        if (current.Stage != "materials")
        {
            SetStatus("教材已进入后续阶段，不能继续添加材料。", true);
            return;
        }
        var dialog = new OpenFileDialog
        {
            Title = "选择教材材料", Multiselect = true, CheckFileExists = true,
            Filter = "教材材料 (*.md;*.markdown;*.txt;*.pdf)|*.md;*.markdown;*.txt;*.pdf",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        acting = true;
        var id = current.Id;
        var imported = 0;
        var failures = new List<string>();
        try
        {
            foreach (var file in dialog.FileNames)
            {
                if (token.IsCancellationRequested || backend == null || current?.Id != id) break;
                var info = new FileInfo(file);
                var name = info.Name;
                if (!info.Exists) { failures.Add($"{name}：文件不存在"); continue; }
                if (info.Length == 0) { failures.Add($"{name}：材料文件为空"); continue; }
                if (info.Length > 8 * 1024 * 1024) { failures.Add($"{name}：超过 8 MB"); continue; }
                SetStatus($"正在导入 {name}…");
                try
                {
                    var bytes = await File.ReadAllBytesAsync(file, token);
                    var next = await backend.TextbookUpload(id, name, bytes, token);
                    if (token.IsCancellationRequested) return;
                    imported++;
                    current = next;
                    serverSignature = JsonSerializer.Serialize(next);
                    selectedStage = "materials";
                    ApplyServerProject(next, "materials");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (ex is ServiceError or HttpRequestException or IOException)
                {
                    failures.Add($"{name}：{ex.Message}");
                }
            }
            if (imported > 0 && failures.Count == 0)
                SetStatus($"已导入 {imported} 份材料，可以开始内容分析。");
            else if (imported > 0)
                SetStatus($"已导入 {imported} 份材料；{string.Join("；", failures)}", true);
            else if (failures.Count > 0)
                SetStatus(string.Join("；", failures), true);
        }
        finally
        {
            acting = false;
            if (current?.Id == id && !creating) RenderProject();
        }
    }

    private bool PrerequisitesMet(string stage) => current != null && stage switch
    {
                "analysis" => current.Materials.Length > 0,
        "outline" => current.Analysis.State == "approved",
        "sample" => current.Outline.State == "approved",
        _ => true,
    };

    private static string StageIntro(string stage) => stage switch
    {
        "analysis" => "AI 会阅读你导入的全部材料，提炼主题结构、重点难点与编写建议。",
        "outline" => "AI 会基于你确认过的内容分析，生成分章大纲和每章要点。确认大纲后才会创建章节清单。",
        "sample" => "先写出一章样章，确认它作为全书的质量和文风基准。样章确认后才会进入正式章节编写。",
        _ => "",
    };

    private void RenderDraftStage(string stage, TextbookDraft draft)
    {
        if (current == null) return;
        var project = current;
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var top = new StackPanel();
        top.Children.Add(Label(TextbookText.Title(stage), 17, FontWeights.SemiBold));
        var hasPrereq = PrerequisitesMet(stage);
        if (!hasPrereq)
            top.Children.Add(Notice(stage == "analysis" ? "请先在「材料导入」中添加至少一份材料。"
                : stage == "outline" ? "请先回到「内容分析」并确认内容分析稿，才能生成大纲。"
                : "请先回到「大纲确认」并通过大纲，才能生成样章。", Danger, PaleDanger));
        else if (draft.State == "idle")
            top.Children.Add(Notice(StageIntro(stage) + " 生成会保存在后台，离开页面再回来仍可查看。", Muted, Mist));
        else if (draft.State == "running")
            top.Children.Add(Notice($"正在{TextbookText.Title(stage)}，请稍候…生成会在后台继续，离开页面再回来仍可查看进度。", Teal, PaleTeal));
        else if (draft.State == "review")
            top.Children.Add(Notice("草稿已生成，请先阅读下面的预览。只有你点击「通过」后，流程才会进入下一阶段。", Amber, PaleAmber));
        else if (draft.State == "approved")
            top.Children.Add(Notice($"本阶段已确认。下面是归档的确认稿。", Teal, PaleTeal));
        else if (draft.State == "rejected")
            top.Children.Add(Notice(string.IsNullOrWhiteSpace(draft.Feedback)
                ? "本阶段已被驳回。点击下方按钮，让 AI 重做当前阶段；之前的阶段不会重新生成。"
                : $"本阶段已被驳回。修改意见：{draft.Feedback}\n点击下方按钮，AI 会按修改意见重做当前阶段；之前的阶段不会重新生成。", Danger, PaleDanger));
        else if (draft.State == "error")
            top.Children.Add(Notice($"上一次生成失败：{draft.Error ?? "未知错误"}\n可以点击下方按钮重试当前阶段；已确认的前序内容不会丢失。", Danger, PaleDanger));
        else
            top.Children.Add(Notice(StateSentence(draft.State), Muted, Mist));
        root.Children.Add(top);

        var previewText = draft.State == "approved"
            ? FirstNonEmpty(draft.Approved, draft.Draft)
            : draft.State is "idle" or "pending" ? "" : FirstNonEmpty(draft.Draft, draft.Approved);
        if (draft.State == "approved" && draft.Draft.Length > 0 && draft.Draft != draft.Approved)
            previewText = draft.Approved;
        FrameworkElement middle;
        if (!string.IsNullOrWhiteSpace(previewText))
            middle = Preview(previewText);
        else
        {
            middle = new Border
            {
                Background = Freeze(250, 252, 252), BorderBrush = Line, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10), Margin = new Thickness(0, 0, 0, 2),
                Child = new TextBlock
                {
                    Text = draft.State == "running" ? "正在等待模型返回…" :
                        draft.State == "error" ? "还没有可用草稿，请查看上方的错误信息。" : "生成后的草稿预览会显示在这里。",
                    FontSize = 13.5, Foreground = Muted, TextWrapping = TextWrapping.Wrap,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(20),
                },
            };
        }
        Grid.SetRow(middle, 1);
        root.Children.Add(middle);

        var bottom = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        if (draft.State == "review")
        {
            var labelRow = new DockPanel { Margin = new Thickness(0, 0, 0, 4), LastChildFill = false };
            labelRow.Children.Add(Label("驳回意见（可选）", 12.5, FontWeights.SemiBold));
            var counterHint = Label("留空也可以驳回；如果有具体意见，重做时会一并带给 AI。", 11.5, foreground: Muted);
            DockPanel.SetDock(counterHint, Dock.Right);
            labelRow.Children.Add(counterHint);
            bottom.Children.Add(labelRow);
            var box = NoteBox("stage:" + stage, draft.Feedback);
            box.IsEnabled = !project.IsBusy;
            bottom.Children.Add(box);
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
            var approve = ActionButton("通过，进入下一阶段", true,
                async (_, _) => await DecideStageAsync(stage, true, box, null), "TextbookApproveStage");
            approve.IsEnabled = !project.IsBusy && !acting;
            var reject = ActionButton("驳回，重做当前阶段", false,
                async (_, _) => await DecideStageAsync(stage, false, box, null), "TextbookRejectStage");
            reject.IsEnabled = !project.IsBusy && !acting;
            row.Children.Add(approve);
            row.Children.Add(reject);
            bottom.Children.Add(row);
        }
        else if (draft.State is "idle" or "rejected" or "error")
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var label = draft.State == "idle" ? $"开始{TextbookText.Title(stage)}" :
                draft.State == "rejected" ? "按意见重新生成" : "重试生成";
            var start = ActionButton(label, true, async (_, _) => await StartStageAsync(stage, null), "TextbookStartStage");
            start.IsEnabled = !project.IsBusy && HasModel && hasPrereq && !acting;
            row.Children.Add(start);
            if (!HasModel)
                row.Children.Add(Label("请先在上方选择可用模型。", 12, foreground: Muted));
            bottom.Children.Add(row);
        }
        Grid.SetRow(bottom, 2);
        root.Children.Add(bottom);
        StageHost.Children.Add(root);
    }

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "";

    private async Task StartStageAsync(string stage, Button? disable)
    {
        if (!IsClear || acting || current == null || backend == null) return;
        if (!HasModel) { SetStatus("请先在上方选择可用模型。", true); return; }
        acting = true;
        if (disable != null) disable.IsEnabled = false;
        var id = current.Id;
        try
        {
            SetStatus($"正在提交{TextbookText.Title(stage)}任务…");
            var project = await backend.TextbookStartStage(id, stage, ModelId, Effort, token);
            if (token.IsCancellationRequested) return;
            ApplyServerProject(project, stage);
            SetStatus($"已开始{TextbookText.Title(stage)}，正在生成…可以稍等片刻，完成后会自动更新。");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { SetError(ex); if (current?.Id == id && !creating) RenderProject(); }
        finally { acting = false; }
    }

    private async Task DecideStageAsync(string stage, bool approve, TextBox noteBox, Button? disable)
    {
        if (!IsClear || acting || current == null || backend == null) return;
        acting = true;
        if (disable != null) disable.IsEnabled = false;
        var id = current.Id;
        var note = noteBox.Text.Trim();
        try
        {
            SetStatus(approve ? $"正在确认{TextbookText.Title(stage)}…" : $"正在驳回{TextbookText.Title(stage)}…");
            var project = await backend.TextbookDecideStage(id, stage, approve ? "approve" : "reject", note, token);
            if (token.IsCancellationRequested) return;
            if (approve) notes.Remove("stage:" + stage);
            selectedStage = approve ? project.Stage : stage;
            if (selectedStage == "chapters") EnsureChapterSelection();
            ApplyServerProject(project, selectedStage);
            if (approve) SetIdleStatus();
            else SetStatus($"{TextbookText.Title(stage)}已驳回。可以重做当前阶段，已确认的前序内容不会丢失。");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { SetError(ex); if (current?.Id == id && !creating) RenderProject(); }
        finally { acting = false; }
    }

    private void RenderChapters()
    {
        if (current == null) return;
        var project = current;
        EnsureChapterSelection();
        var root = new Grid();
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(210) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var left = new Border
        {
            Background = Freeze(248, 251, 251), BorderBrush = Line, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 10, 10, 8),
        };
        var leftGrid = new Grid();
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            var approvedCount = project.Chapters.Count(c => c.State == "approved");
        var leftHead = new DockPanel { Margin = new Thickness(1, 0, 1, 8), LastChildFill = false };
        leftHead.Children.Add(Label("章节清单", 13.5, FontWeights.SemiBold));
            var count = Label($"{approvedCount}/{project.Chapters.Length} 已确认", 11.5, foreground: Muted);
        DockPanel.SetDock(count, Dock.Right);
        leftHead.Children.Add(count);
        leftGrid.Children.Add(leftHead);

        var pendingIds = project.Chapters.Where(c => c.State is "pending" or "error" or "rejected").ToList();
        if (project.Stage == "chapters" && pendingIds.Count > 0)
        {
            var bulk = ActionButton($"生成待写章节（{pendingIds.Count}）", true,
                async (_, _) => await StartChaptersAsync(null), "TextbookStartChapters");
            bulk.FontSize = 12; bulk.Padding = new Thickness(10, 6, 10, 6); bulk.HorizontalAlignment = HorizontalAlignment.Stretch;
            bulk.Margin = new Thickness(0, 0, 0, 8);
            bulk.IsEnabled = HasModel && !project.IsBusy && !acting;
            Grid.SetRow(bulk, 1);
            leftGrid.Children.Add(bulk);
        }
        else if (project.Stage == "chapters")
        {
            var hint = Label(project.IsBusy ? "正在逐章生成，请稍候…" : "没有等待生成的章节。请查看带「待确认」的章稿。", 11.5, foreground: Muted, wrap: true);
            hint.Margin = new Thickness(2, 0, 2, 8);
            Grid.SetRow(hint, 1);
            leftGrid.Children.Add(hint);
        }
        else if (project.Stage == "export")
        {
            var go = ActionButton("前往导出", false, (_, _) => { selectedStage = "export"; RenderProject(); });
            go.FontSize = 12; go.Padding = new Thickness(10, 6, 10, 6); go.HorizontalAlignment = HorizontalAlignment.Stretch;
            go.Margin = new Thickness(0, 0, 0, 8);
            Grid.SetRow(go, 1);
            leftGrid.Children.Add(go);
        }

        var chapterList = new StackPanel();
            if (project.Chapters.Length == 0)
            chapterList.Children.Add(Label("确认大纲并生成样章后，章节会显示在这里。", 12, foreground: Muted, wrap: true));
        foreach (var chapter in project.Chapters)
        {
            var isSelected = chapter.Id == selectedChapterId;
            var btn = new Button
            {
                HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(8, 7, 8, 7),
                Margin = new Thickness(0, 0, 0, 5), FontSize = 12.5, Foreground = Ink,
            };
            if (isSelected)
            {
                btn.Background = PaleTeal;
                btn.BorderBrush = Freeze(90, 182, 166);
            }
            var stack = new StackPanel();
            var title = Label($"{chapter.Index}. {chapter.Title}", 12.5, FontWeights.SemiBold);
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            title.ToolTip = chapter.Title;
            stack.Children.Add(title);
            stack.Children.Add(StateValue(chapter.State).WithMargin(0, 3, 0, 0));
            btn.Content = stack;
            AutomationProperties.SetName(btn, $"第 {chapter.Index} 章 {chapter.Title} {TextbookText.State(chapter.State)}");
            var id = chapter.Id;
            btn.Click += (_, _) =>
            {
                selectedChapterId = id;
                RenderProject();
            };
            chapterList.Children.Add(btn);
        }
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = chapterList,
        };
        Grid.SetRow(scroll, 2);
        leftGrid.Children.Add(scroll);
        left.Child = leftGrid;
        root.Children.Add(left);

        var right = new Border
        {
            Background = Freeze(250, 252, 252), BorderBrush = Line,
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 12, 14, 12),
        };
        Grid.SetColumn(right, 2);
        right.Child = BuildChapterDetail(project);
        root.Children.Add(right);
        StageHost.Children.Add(root);
    }

    private FrameworkElement BuildChapterDetail(TextbookProject project)
    {
        var chapter = project.Chapters.FirstOrDefault(c => c.Id == selectedChapterId);
        if (chapter == null)
        {
            var empty = new Grid();
            empty.Children.Add(new TextBlock
            {
                Text = project.Chapters.Length == 0 ? "还没有章节。请先确认样章。" : "从左侧章节清单选择一章查看草稿、确认或驳回。",
                FontSize = 13.5, Foreground = Muted, TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(20),
            });
            return empty;
        }
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var top = new StackPanel();
        var head = new DockPanel { LastChildFill = false };
        var title = Label($"第 {chapter.Index} 章 {chapter.Title}", 17, FontWeights.SemiBold);
        title.TextWrapping = TextWrapping.Wrap;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        head.Children.Add(title);
        var state = StateValue(chapter.State);
        DockPanel.SetDock(state, Dock.Right);
        state.VerticalAlignment = VerticalAlignment.Top;
        state.Margin = new Thickness(10, 2, 0, 0);
        head.Children.Add(state);
        top.Children.Add(head);
        if (!string.IsNullOrWhiteSpace(chapter.Summary))
            top.Children.Add(Label(chapter.Summary, 12, foreground: Muted, wrap: true).WithMargin(0, 4, 0, 0));
        if (chapter.State == "pending")
            top.Children.Add(Notice("这一章还没有草稿。生成后会进入「待确认」，不会自动算作已验收。", Muted, Mist).WithMargin(0, 8, 0, 8));
        else if (chapter.State == "running")
            top.Children.Add(Notice("正在生成本章，请稍候…可以切换到其他章节或页面，完成后会自动刷新。", Teal, PaleTeal).WithMargin(0, 8, 0, 8));
        else if (chapter.State == "review")
            top.Children.Add(Notice("草稿已生成，等待你确认。通过后才会写入最终书稿；如不满意，可以驳回并重改本章。", Amber, PaleAmber).WithMargin(0, 8, 0, 8));
        else if (chapter.State == "approved")
            top.Children.Add(Notice("本章已确认。可以继续提出修改意见让 AI 重写本章；新稿确认前，已确认稿会保留。", Teal, PaleTeal).WithMargin(0, 8, 0, 8));
        else if (chapter.State == "rejected")
            top.Children.Add(Notice("本章已被驳回。你可以在下面调整修改意见，再让 AI 只重做这一章。", Danger, PaleDanger).WithMargin(0, 8, 0, 8));
        else if (chapter.State == "error")
            top.Children.Add(Notice($"本章生成失败：{chapter.Error ?? "未知错误"}\n可以调整修改意见后重试本章；其他章节不受影响。", Danger, PaleDanger).WithMargin(0, 8, 0, 8));
        root.Children.Add(top);

        var previewText = chapter.State == "approved"
            ? FirstNonEmpty(chapter.Approved, chapter.Draft)
            : FirstNonEmpty(chapter.Draft, chapter.Approved);
        FrameworkElement middle;
        if (!string.IsNullOrWhiteSpace(previewText))
            middle = Preview(previewText);
        else
        {
            middle = new Border
            {
                Background = Brushes.White, BorderBrush = Line, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Child = new TextBlock
                {
                    Text = chapter.State == "running" ? "正在等待模型返回…" : "草稿预览会显示在这里。",
                    FontSize = 13.5, Foreground = Muted, TextWrapping = TextWrapping.Wrap,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(20),
                },
            };
        }
        Grid.SetRow(middle, 1);
        root.Children.Add(middle);

        var bottom = new StackPanel { Margin = new Thickness(0, 9, 0, 0) };
        var noteKey = "chapter:" + chapter.Id;
        var feedback = NoteBox(noteKey, chapter.Feedback);
        feedback.IsEnabled = !project.IsBusy;
        if (chapter.State == "review")
        {
            bottom.Children.Add(Label("驳回意见（可选）", 12, FontWeights.SemiBold).WithMargin(0, 0, 0, 4));
            bottom.Children.Add(feedback);
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 9, 0, 0) };
            var approve = ActionButton("通过本章", true, async (_, _) => await DecideChapterAsync(chapter.Id, true, feedback), "TextbookApproveChapter");
            approve.IsEnabled = !project.IsBusy && !acting;
            var reject = ActionButton("驳回并重改", false, async (_, _) => await DecideChapterAsync(chapter.Id, false, feedback), "TextbookRejectChapter");
            reject.IsEnabled = !project.IsBusy && !acting;
            row.Children.Add(approve);
            row.Children.Add(reject);
            bottom.Children.Add(row);
        }
        else if (chapter.State == "running")
        {
            bottom.Children.Add(Label("生成完成后可在这里确认、驳回或继续修改。", 12, foreground: Muted, wrap: true));
        }
        else
        {
            var label = chapter.State == "approved" ? "修改意见（可选）" :
                chapter.State == "rejected" ? "修改意见（可调整后重新生成）" : "修改意见（可选）";
            bottom.Children.Add(Label(label, 12, FontWeights.SemiBold).WithMargin(0, 0, 0, 4));
            bottom.Children.Add(feedback);
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 9, 0, 0) };
            var text = chapter.State switch
            {
                "pending" => "生成本章",
                "approved" => "修改此章",
                "rejected" => "按意见重新生成",
                "error" => "重试生成本章",
                _ => "生成本章",
            };
            var start = ActionButton(text, true, async (_, _) => await StartChapterAsync(chapter.Id, feedback), "TextbookStartChapter");
            start.IsEnabled = !project.IsBusy && HasModel && !acting;
            row.Children.Add(start);
            if (!HasModel) row.Children.Add(Label("请先在上方选择可用模型。", 12, foreground: Muted));
            bottom.Children.Add(row);
        }
        Grid.SetRow(bottom, 2);
        root.Children.Add(bottom);
        return root;
    }

    private async Task StartChaptersAsync(Button? disable)
    {
        if (!IsClear || acting || current == null || backend == null) return;
        if (!HasModel) { SetStatus("请先在上方选择可用模型。", true); return; }
        acting = true;
        if (disable != null) disable.IsEnabled = false;
        var id = current.Id;
        try
        {
            SetStatus("正在提交章节生成任务…");
            var project = await backend.TextbookStartChapters(id, ModelId, Effort, token);
            if (token.IsCancellationRequested) return;
            selectedChapterId = project.Chapters.FirstOrDefault(c => c.State == "running")?.Id ?? selectedChapterId;
            ApplyServerProject(project, "chapters");
            SetStatus("正在按章生成待写章节，请稍候…已完成或失败的章节会保存到项目。");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { SetError(ex); if (current?.Id == id && !creating) RenderProject(); }
        finally { acting = false; }
    }

    private async Task StartChapterAsync(string chapterId, TextBox noteBox)
    {
        if (!IsClear || acting || current == null || backend == null) return;
        if (!HasModel) { SetStatus("请先在上方选择可用模型。", true); return; }
        acting = true;
        var id = current.Id;
        var feedback = noteBox.Text.Trim();
        try
        {
            SetStatus("正在提交章节生成任务…");
            var project = await backend.TextbookStartChapter(id, chapterId, ModelId, Effort, feedback, token);
            if (token.IsCancellationRequested) return;
            selectedChapterId = chapterId;
            selectedStage = "chapters";
            ApplyServerProject(project, "chapters");
            SetStatus("已开始生成本章，请稍候…只重做当前章节，其他章节不会受影响。");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { SetError(ex); if (current?.Id == id && !creating) RenderProject(); }
        finally { acting = false; }
    }

    private async Task DecideChapterAsync(string chapterId, bool approve, TextBox noteBox)
    {
        if (!IsClear || acting || current == null || backend == null) return;
        acting = true;
        var id = current.Id;
        var note = noteBox.Text.Trim();
        try
        {
            SetStatus(approve ? "正在确认本章…" : "正在驳回本章…");
            var project = await backend.TextbookDecideChapter(id, chapterId, approve ? "approve" : "reject", note, token);
            if (token.IsCancellationRequested) return;
            if (approve) notes.Remove("chapter:" + chapterId);
            selectedChapterId = chapterId;
            selectedStage = approve ? project.Stage : "chapters";
            ApplyServerProject(project, selectedStage);
            if (approve) SetIdleStatus();
            else SetStatus("本章已驳回。可以调整修改意见后只重做这一章。");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { SetError(ex); if (current?.Id == id && !creating) RenderProject(); }
        finally { acting = false; }
    }

    private void RenderExport()
    {
        if (current == null) return;
        var project = current;
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var top = Label("Markdown 导出", 17, FontWeights.SemiBold);
        root.Children.Add(top);

        var body = new StackPanel();
        if (project.Stage != "export")
        {
            body.Children.Add(Notice("请先确认全部章节。章节都通过后，这里会解锁 Markdown 导出。", Amber, PaleAmber).WithMargin(0, 8, 0, 0));
            var go = ActionButton("查看章节编写", true, (_, _) =>
            {
                selectedStage = "chapters";
                EnsureChapterSelection();
                RenderProject();
            });
            body.Children.Add(go);
        }
        else
        {
            body.Children.Add(Notice("全部章节已确认，可以导出最终 Markdown。导出文件只包含成书内容，不包含内部流程标记。", Teal, PaleTeal).WithMargin(0, 8, 0, 0));
            var approvedChars = project.Chapters.Sum(c => string.IsNullOrEmpty(c.Approved) ? 0 :
                c.Approved.Count(ch => !char.IsWhiteSpace(ch)));
            var stats = new Border
            {
                Background = Freeze(250, 252, 252), BorderBrush = Line, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 0, 0, 8),
                Child = new StackPanel
                {
                    Children =
                    {
                        Label(project.Title, 15.5, FontWeights.SemiBold).WithWrap(),
                Label($"已确认 {project.Chapters.Length} 章 · 正文约 {approvedChars:N0} 字（不含空白）", 12.5, foreground: Muted).WithMargin(0, 5, 0, 0),
                    },
                },
            };
            body.Children.Add(stats);
            var exportButton = ActionButton(project.LastExport == null ? "导出 Markdown 成书稿" : "重新导出 Markdown",
                true, async (_, _) => await ExportAsync(null), "TextbookExport");
            exportButton.IsEnabled = !project.IsBusy && !acting;
            exportButton.Margin = new Thickness(0, 0, 0, 8);
            body.Children.Add(exportButton);
            body.Children.Add(Label("导出会生成带标题、学科、适用对象和导出时间的 Markdown 文件，保存在当前账户的项目目录。", 12, foreground: Muted, wrap: true).WithMargin(0, 0, 0, 8));
            if (project.LastExport is { } export)
            {
                var exportBox = new Border
                {
                    Background = PaleTeal, BorderBrush = Freeze(180, 222, 214), BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(0, 0, 0, 8),
                };
                var exportPanel = new StackPanel();
                exportPanel.Children.Add(Label("上次导出", 12, FontWeights.SemiBold, Teal));
                exportPanel.Children.Add(Label(export.Detail, 12.5, wrap: true).WithMargin(0, 4, 0, 0));
                var exportRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 7, 0, 0) };
                var open = ActionButton("打开 Markdown", false, (_, _) => OpenExportFile(export), "TextbookOpenExport");
                var folder = ActionButton("打开所在文件夹", false, (_, _) => RevealFolder(Path.GetDirectoryName(export.Path) ?? ""));
                open.Padding = new Thickness(11, 5, 11, 5); folder.Padding = new Thickness(11, 5, 11, 5);
                exportRow.Children.Add(open);
                exportRow.Children.Add(folder);
                exportPanel.Children.Add(exportRow);
                exportBox.Child = exportPanel;
                body.Children.Add(exportBox);
            }
        }

            if (project.Approvals.Length > 0)
        {
                body.Children.Add(Label($"审批记录（{project.Approvals.Length}）", 14, FontWeights.SemiBold).WithMargin(0, 8, 0, 6));
            foreach (var approval in project.Approvals.AsEnumerable().Reverse())
                body.Children.Add(ApprovalCard(project, approval));
        }
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = body, Margin = new Thickness(0, 6, 0, 0),
        };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);
        StageHost.Children.Add(root);
    }

    private Border ApprovalCard(TextbookProject project, TextbookApproval approval)
    {
        var decided = approval.Decision == "approve" ? "通过" : "驳回";
        string source;
        if (approval.Stage == "chapter")
        {
            var chapter = project.Chapters.FirstOrDefault(c => c.Id == approval.ChapterId);
            source = chapter == null ? "章节" : $"第 {chapter.Index} 章 {chapter.Title}";
        }
        else source = TextbookText.Title(approval.Stage);
        var stack = new StackPanel();
        var line = new DockPanel { LastChildFill = false };
        line.Children.Add(Label($"{source} · {decided}", 12.5, FontWeights.SemiBold, approval.Decision == "approve" ? Teal : Danger));
        var when = Label(TextbookText.Time(approval.At), 11.5, foreground: Muted);
        DockPanel.SetDock(when, Dock.Right);
        line.Children.Add(when);
        stack.Children.Add(line);
        if (!string.IsNullOrWhiteSpace(approval.Note))
            stack.Children.Add(Label("意见：" + approval.Note, 12, foreground: Muted, wrap: true).WithMargin(0, 4, 0, 0));
        return new Border
        {
            Background = Freeze(250, 252, 252), BorderBrush = Line, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9), Padding = new Thickness(11, 7, 11, 7), Margin = new Thickness(0, 0, 0, 5),
            Child = stack,
        };
    }

    private async Task ExportAsync(Button? disable)
    {
        if (!IsClear || acting || current == null || backend == null) return;
        acting = true;
        if (disable != null) disable.IsEnabled = false;
        var id = current.Id;
        try
        {
            SetStatus("正在导出 Markdown…");
            var project = await backend.TextbookExport(id, token);
            if (token.IsCancellationRequested) return;
            ApplyServerProject(project, "export");
            SetStatus(project.LastExport != null ? $"已导出：{project.LastExport.FileName}" : "Markdown 已导出。");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { SetError(ex); if (current?.Id == id && !creating) RenderProject(); }
        finally { acting = false; }
    }

    private void OpenExportFile(TextbookExport export)
    {
        try
        {
            if (!File.Exists(export.Path)) { SetStatus("导出的文件不存在，可能已被移动或删除。", true); return; }
            var owner = Window.GetWindow(this);
            if (owner == null) { DeliveryOpen.External(export.Path); return; }
            new DocumentWindow(export.Path) { Owner = owner }.ShowDialog();
        }
        catch (Exception ex) { SetError(ex); }
    }

    private void RevealFolder(string folder)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            {
                SetStatus("文件夹不存在，可能尚未生成。", true);
                return;
            }
            DeliveryOpen.Reveal(folder);
        }
        catch (Exception ex) { SetError(ex); }
    }

    private void OpenFolderClick(object sender, RoutedEventArgs e)
    {
        if (backend == null) return;
        var folder = current != null
            ? Path.Combine(backend.AccountRoot, "textbook", "projects", current.Id)
            : Path.Combine(backend.AccountRoot, "textbook", "projects");
        if (!Directory.Exists(folder))
        {
            SetStatus("还没有可打开的教材项目目录，请先新建教材并保存一次。", true);
            return;
        }
        RevealFolder(folder);
    }
}

internal static class TextbookUiExtensions
{
    public static T WithMargin<T>(this T element, double left, double top, double right, double bottom) where T : FrameworkElement
    {
        element.Margin = new Thickness(left, top, right, bottom);
        return element;
    }

    public static TextBlock WithWrap(this TextBlock block)
    {
        block.TextWrapping = TextWrapping.Wrap;
        return block;
    }
}
