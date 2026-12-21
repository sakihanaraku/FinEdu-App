using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace FinEduApp;

// Local-only conversation export: explicit role scope, optional independent results, Word + Markdown.
// Nothing here calls a model or uploads anything; files are written only after the user picks a path.
public partial class StudioWindow
{
    private async void ExportClick(object sender, RoutedEventArgs e)
    {
        if (_closed || _busy || _opening || _exportBusy || _current == null) return;
        if (!string.IsNullOrEmpty(_activeJobId))
        {
            ShowNotice("当前有生成任务进行中，请等本轮结束后再导出。", error: true);
            return;
        }

        var sessionId = _current.Id;
        var isStudent = _isStudent;
        var genericPrivacy = StudioExport.PrivacyNotice(new ExportDocument { Role = isStudent ? "student" : "teacher" });
        var options = new StudioExportDialog(this, isStudent, genericPrivacy);
        if (options.ShowDialog() != true) return;

        var includeResults = options.IncludeResults;
        var saveWord = options.IsWord;
        _exportBusy = true;
        UpdateComposerState();
        ShowNotice("正在整理可见对话，准备本地导出…");
        try
        {
            var data = await _api.ExportSessionAsync(sessionId, includeResults, _lifetime.Token);
            var doc = BuildExportDocument(data, isStudent, includeResults);
            if (doc.Dialogue.Count == 0 && doc.Results.Count == 0)
            {
                ShowNotice("当前会话暂无可导出的对话内容。");
                return;
            }

            var extension = saveWord ? ".docx" : ".md";
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "保存本地导出文件",
                Filter = saveWord ? "Word 文档 (*.docx)|*.docx" : "Markdown 文件 (*.md)|*.md",
                DefaultExt = extension,
                AddExtension = true,
                OverwritePrompt = true,
                FileName = StudioExport.SuggestFileName(doc, extension)
            };
            var initial = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (string.IsNullOrWhiteSpace(initial) || !Directory.Exists(initial))
                initial = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (!string.IsNullOrWhiteSpace(initial) && Directory.Exists(initial)) dialog.InitialDirectory = initial;

            if (dialog.ShowDialog(this) != true)
            {
                ShowNotice("已取消保存导出文件。");
                return;
            }

            var path = dialog.FileName;
            await Task.Run(() =>
            {
                if (saveWord) StudioExport.SaveDocx(doc, path);
                else StudioExport.SaveMarkdown(doc, path);
            });
            ShowNotice("已导出到本机：" + Path.GetFileName(path));
            ShowInfoDialog(
                "导出完成。\n\n格式：" + (saveWord ? "Word 文档（.docx）" : "Markdown（.md）") +
                "\n保存位置：" + path +
                "\n\n" + StudioExport.PrivacyNotice(doc),
                "导出完成");
        }
        catch (OperationCanceledException)
        {
            // The window is closing/backing out; no file is written after cancellation.
        }
        catch (ServiceError ex)
        {
            ShowNotice("导出失败：" + ex.Message, error: true);
        }
        catch (UnauthorizedAccessException)
        {
            ShowNotice("没有权限写入所选位置，请换一个文件夹。", error: true);
        }
        catch (IOException ex)
        {
            ShowNotice("写入导出文件失败：" + ex.Message, error: true);
        }
        catch
        {
            ShowNotice("导出失败，请稍后重试。", error: true);
        }
        finally
        {
            _exportBusy = false;
            if (!_closed) UpdateComposerState();
        }
    }

    private static ExportDocument BuildExportDocument(StudioExportData data, bool isStudent, bool includeResults)
    {
        var dialogueSource = data.Dialogue ?? new List<StudioExportTurn>();
        var resultsSource = includeResults ? (data.Results ?? new List<StudioExportTurn>()) : new List<StudioExportTurn>();
        var byId = new Dictionary<string, StudioExportTurn>(StringComparer.Ordinal);
        foreach (var turn in dialogueSource.Concat(resultsSource))
        {
            if (turn == null || string.IsNullOrWhiteSpace(turn.TurnId)) continue;
            if (!byId.ContainsKey(turn.TurnId)) byId[turn.TurnId] = turn;
        }

        ExportTurn MapTurn(StudioExportTurn turn)
        {
            var messages = new List<ExportMessage>();
            foreach (var message in turn.Messages ?? new List<StudioExportMessage>())
            {
                if (message == null) continue;
                messages.Add(new ExportMessage
                {
                    Role = message.Role ?? "",
                    Content = message.Content ?? "",
                    Quote = message.Quote,
                    At = message.At ?? "",
                    Attachments = message.Attachments is { Count: > 0 }
                        ? message.Attachments.Select(AttachmentRefLabel).ToList()
                        : null
                });
            }

            string? targetLabel = null;
            if (!string.IsNullOrWhiteSpace(turn.TargetTurnId) && byId.TryGetValue(turn.TargetTurnId, out var target))
                targetLabel = FirstNonEmpty(target.ActionLabel, target.Action);
            return new ExportTurn
            {
                ActionLabel = FirstNonEmpty(turn.ActionLabel, turn.Action, "对话"),
                IsFollowUp = turn.IsFollowUp,
                At = turn.At ?? "",
                Messages = messages,
                TargetLabel = targetLabel
            };
        }

        return new ExportDocument
        {
            Title = FirstNonEmpty(data.Title, "未命名会话"),
            Role = FirstNonEmpty(data.Role, isStudent ? "student" : "teacher"),
            ExportedAt = FirstNonEmpty(data.ExportedAt, DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm")),
            IncludeResults = includeResults,
            Dialogue = dialogueSource.Where(t => t != null).Select(MapTurn).ToList(),
            Results = resultsSource.Where(t => t != null).Select(MapTurn).ToList()
        };
    }
}

/// <summary>Small local export chooser. It never loads or shows hidden protocols/thinking.</summary>
internal sealed class StudioExportDialog : Window
{
    private readonly RadioButton _word = new();
    private readonly RadioButton _markdown = new();
    private readonly CheckBox _includeResults = new();
    private readonly bool _isStudent;

    public bool IsWord => _word.IsChecked == true;
    public bool IncludeResults => _includeResults.IsChecked == true;

    public StudioExportDialog(Window owner, bool isStudent, string privacyNotice)
    {
        _isStudent = isStudent;
        Owner = owner;
        Title = isStudent ? "导出学习对话" : "导出备课对话";
        Width = 610;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F6FAF9"));
        FontFamily = new FontFamily("Microsoft YaHei UI");

        var root = new StackPanel { Margin = new Thickness(26, 22, 26, 22) };
        root.Children.Add(new TextBlock
        {
            Text = isStudent ? "把这段学习教练对话保存到本机" : "把这段备课讨论保存到本机",
            FontSize = 20,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#18343B")),
            TextWrapping = TextWrapping.Wrap
        });
        root.Children.Add(new TextBlock
        {
            Text = isStudent
                ? "导出默认包含本会话中「学习教练」的可见问答、引用片段和追问标记；如需留存独立生成的结果，可勾选下方选项，将练习生成、作业点评及其追问作为单独分节附带。隐藏协议、思考过程和内部字段不会写入文件。"
                : "导出只包含本会话中「备课讨论」的可见问答、引用片段和追问标记。独立生成的结果（备课设计、练习生成、作业点评）只有勾选下方选项才会附带；隐藏协议、思考过程和内部字段不会写入文件。",
            Margin = new Thickness(0, 10, 0, 14),
            FontSize = 13,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#435D66")),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 21
        });

        root.Children.Add(SectionLabel("文件格式"));
        _word.Content = "Word 文档（.docx，推荐）";
        _word.GroupName = "StudioExportFormat";
        _word.IsChecked = true;
        _word.Margin = new Thickness(0, 6, 0, 4);
        _word.FontSize = 13;
        _word.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#18343B"));
        _markdown.Content = "Markdown 文件（.md）";
        _markdown.GroupName = "StudioExportFormat";
        _markdown.Margin = new Thickness(0, 0, 0, 4);
        _markdown.FontSize = 13;
        _markdown.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#18343B"));
        root.Children.Add(_word);
        root.Children.Add(_markdown);

        root.Children.Add(SectionLabel("附带内容", top: 12));
        _includeResults.Content = isStudent
            ? "同时附带本会话独立生成的结果（练习生成、作业点评；默认不附带）"
            : "同时附带本会话独立生成的结果（备课设计、练习生成、作业点评；默认不附带）";
        _includeResults.Margin = new Thickness(0, 6, 0, 2);
        _includeResults.FontSize = 13;
        _includeResults.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#18343B"));
        _includeResults.IsChecked = false;
        _includeResults.ToolTip = "不勾选时只导出主对话；勾选后，一次性生成结果及其定向追问会作为单独的「生成结果」分节写入，不混入主对话。";
        AutomationProperties.SetAutomationId(_includeResults, "StudioExportIncludeResults");
        root.Children.Add(_includeResults);
        if (isStudent)
        {
            root.Children.Add(new Border
            {
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#EDF6F2")),
                BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#C6DED5")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 9, 12, 9),
                Margin = new Thickness(0, 12, 0, 0),
                Child = new TextBlock
                {
                    Text = "导出范围：学习教练对话（默认仅此）；勾选上方后另附练习/点评结果。独立学习记忆和整理本不会随对话导出；需要留存的知识请另行整理。",
                    FontSize = 12,
                    Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#355B50")),
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 19
                }
            });
        }

        root.Children.Add(SectionLabel("本地保存提醒", top: 14));
        root.Children.Add(new Border
        {
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FFF8ED")),
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#EBD7B5")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 9, 12, 9),
            Margin = new Thickness(0, 6, 0, 0),
            Child = new TextBlock
            {
                Text = privacyNotice + "\n文件只写入你选择的本机位置，不会上传服务器，也不会调用模型。",
                FontSize = 12,
                Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#6B4D26")),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 19
            }
        });

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0)
        };
        var cancel = new Button
        {
            Content = "取消",
            MinWidth = 82,
            Padding = new Thickness(14, 7, 14, 7),
            Margin = new Thickness(0, 0, 10, 0),
            IsCancel = true
        };
        var choose = new Button
        {
            Content = "选择保存位置并导出",
            MinWidth = 170,
            Padding = new Thickness(16, 7, 16, 7),
            IsDefault = true,
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1F7A6B")),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1F7A6B")),
            FontWeight = FontWeights.SemiBold
        };
        choose.Click += (_, _) => { DialogResult = true; };
        buttons.Children.Add(cancel);
        buttons.Children.Add(choose);
        root.Children.Add(buttons);

        Content = root;
    }

    private static TextBlock SectionLabel(string text, double top = 6) => new()
    {
        Text = text,
        Margin = new Thickness(0, top, 0, 0),
        FontSize = 12,
        FontWeight = FontWeights.SemiBold,
        Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#5B727B"))
    };
}
