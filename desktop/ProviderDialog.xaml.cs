using System.Security;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace FinEduApp;

/// <summary>
/// Modal editor for a custom OpenAI-compatible provider. Nothing can be saved before the model
/// list has been fetched from the service in this session, and any change to the address or the
/// key discards that list again, so a stale selection can never be stored for another endpoint.
/// </summary>
public partial class ProviderDialog : Window
{
    /// <summary>Everything the caller needs to save the provider; the caller disposes both secrets.</summary>
    internal sealed record ProviderResult(SecureString Password, SecureString? Key, string Name, string BaseUrl,
        IReadOnlyList<CustomModelInfo> Models);

    private sealed class ModelRow
    {
        public required string Id { get; init; }
        public required string Name { get; init; }
        public required CheckBox Enable { get; init; }
        public required CheckBox Image { get; init; }
        public required CheckBox File { get; init; }
    }

    private readonly Backend service;
    private readonly CancellationToken lifetime;
    private readonly CustomModelInfo[] saved;
    private readonly List<ModelRow> rows = new();
    private int generation;
    private bool busy;
    private bool fetched;

    internal ProviderResult? Result { get; private set; }

    internal ProviderDialog(Backend service, CustomProviderStatus? current, CancellationToken lifetime)
    {
        InitializeComponent();
        Motion.RevealWindow(this);
        this.service = service;
        this.lifetime = lifetime;
        saved = current?.Models ?? [];
        // Stay inside the work area: the model list scrolls instead of growing the window.
        MaxHeight = Math.Max(480, SystemParameters.WorkArea.Height - 40);
        Height = Math.Min(Height, MaxHeight);
        NameBox.Text = current?.Name ?? "";
        BaseUrlBox.Text = current?.BaseUrl ?? "";
        KeyBox.VisiblePrefix = 2;
        KeyBox.ClampPrefixToHalf = true;
        KeyBox.Placeholder = current is { Configured: true } ? "留空则沿用已保存的密钥" : "sk-…";
        KeyHint.Text = current is { Configured: true, Masked: { Length: > 0 } masked }
            ? $"已保存的密钥：{masked}。留空则沿用它；接口地址变更时必须重新输入。"
            : "只明文显示开头少量字符，其余以固定长度掩码显示；粘贴会去掉首尾空白。";
        BaseUrlBox.TextChanged += (_, _) => Invalidate();
        KeyBox.ValueChanged += (_, _) => Invalidate();
        SaveButton.IsEnabled = false;
        Loaded += (_, _) => { NameBox.Focus(); NameBox.SelectAll(); };
        Closed += (_, _) => { PasswordBox.Clear(); KeyBox.Clear(); };
    }

    /// <summary>A changed address or key makes every fetched row unusable, including one in flight.</summary>
    private void Invalidate()
    {
        generation++;
        if (!fetched && rows.Count == 0)
        {
            SaveButton.IsEnabled = false;
            return;
        }
        rows.Clear();
        ModelRows.Children.Clear();
        fetched = false;
        EmptyHint.Visibility = Visibility.Visible;
        FetchStatus.Text = "";
        SaveButton.IsEnabled = false;
    }

    private async void FetchModels(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        var baseUrl = BaseUrlBox.Text.Trim();
        if (baseUrl.Length == 0)
        {
            ShowError("请先填写接口地址。");
            BaseUrlBox.Focus();
            return;
        }
        var token = ++generation;
        SetBusy(true);
        Error.Text = "";
        FetchStatus.Text = "正在获取模型列表…";
        try
        {
            using var key = KeyBox.HasValue ? KeyBox.Value : (SecureString?)null;
            var list = await service.CustomModels(baseUrl, key, lifetime);
            if (token != generation)
            {
                // The address or the key changed while the request was in flight.
                return;
            }
            if (!list.Ok || list.Models is not { Length: > 0 } models)
            {
                FetchStatus.Text = "";
                ShowError(string.IsNullOrWhiteSpace(list.Message) ? "未获取到模型列表。" : list.Message);
                return;
            }
            BuildRows(models);
            fetched = true;
            EmptyHint.Visibility = Visibility.Collapsed;
            FetchStatus.Text = list.Message;
            SaveButton.IsEnabled = true;
        }
        catch (Exception ex)
        {
            if (token == generation)
            {
                FetchStatus.Text = "";
                ShowError(ex is ServiceError ? ex.Message : "无法获取模型列表，请检查本地服务。");
            }
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void BuildRows(CustomModelInfo[] models)
    {
        rows.Clear();
        ModelRows.Children.Clear();
        foreach (var model in models)
        {
            var previous = saved.FirstOrDefault(item => item.Id == model.Id);
            rows.Add(AddRow(model, previous != null,
                previous?.Input?.Contains("image") == true,
                previous?.Input?.Contains("file") == true));
        }
    }

    private ModelRow AddRow(CustomModelInfo model, bool enabled, bool image, bool file)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 2) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });

        var enable = Cell("启用", model, "Enable");
        enable.IsChecked = enabled;
        Grid.SetColumn(enable, 0);
        grid.Children.Add(enable);

        var label = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 3, 0, 3) };
        label.Children.Add(new TextBlock
        {
            Text = model.Name, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis
        });
        if (!string.Equals(model.Name, model.Id, StringComparison.Ordinal))
            label.Children.Add(new TextBlock
            {
                Text = model.Id, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = (Brush)FindResource("Muted")
            });
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);

        // Text input is never optional: the application can only read and write text.
        var text = Cell("文本", model, "Text");
        text.IsChecked = true;
        text.IsEnabled = false;
        text.ToolTip = "文本输入必选";
        Grid.SetColumn(text, 2);
        grid.Children.Add(text);

        var imageBox = Cell("图片", model, "Image");
        imageBox.IsChecked = image;
        Grid.SetColumn(imageBox, 3);
        grid.Children.Add(imageBox);

        var fileBox = Cell("文件", model, "File");
        fileBox.IsChecked = file;
        Grid.SetColumn(fileBox, 4);
        grid.Children.Add(fileBox);

        var row = new ModelRow
        {
            Id = model.Id, Name = model.Name, Enable = enable, Image = imageBox, File = fileBox
        };
        enable.Checked += (_, _) => SetRowEnabled(row, true);
        enable.Unchecked += (_, _) => SetRowEnabled(row, false);
        SetRowEnabled(row, enabled);
        ModelRows.Children.Add(grid);
        return row;
    }

    private CheckBox Cell(string kind, CustomModelInfo model, string suffix)
    {
        var box = new CheckBox
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAutomationId(box, $"Model{suffix}:{model.Id}");
        AutomationProperties.SetName(box, $"{kind} {model.Name}");
        return box;
    }

    private static void SetRowEnabled(ModelRow row, bool enabled)
    {
        row.Image.IsEnabled = enabled;
        row.File.IsEnabled = enabled;
    }

    private static string[] Modalities(ModelRow row)
    {
        var input = new List<string> { "text" };
        if (row.Image.IsChecked == true) input.Add("image");
        if (row.File.IsChecked == true) input.Add("file");
        return input.ToArray();
    }

    private void Save(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        Error.Text = "";
        var name = NameBox.Text.Trim();
        if (name.Length == 0)
        {
            ShowError("请填写显示名称。");
            NameBox.Focus();
            return;
        }
        var baseUrl = BaseUrlBox.Text.Trim();
        if (baseUrl.Length == 0)
        {
            ShowError("请填写接口地址。");
            BaseUrlBox.Focus();
            return;
        }
        if (!fetched)
        {
            ShowError("请先获取模型列表，再勾选要启用的模型。");
            return;
        }
        var models = rows.Where(row => row.Enable.IsChecked == true)
            .Select(row => new CustomModelInfo(row.Id, row.Name, Modalities(row)))
            .ToList();
        if (models.Count == 0)
        {
            ShowError("请至少启用一个模型。");
            return;
        }
        if (PasswordBox.SecurePassword.Length == 0)
        {
            ShowError("请输入当前登录密码。");
            PasswordBox.Focus();
            return;
        }
        Result = new ProviderResult(PasswordBox.SecurePassword,
            KeyBox.HasValue ? KeyBox.Value : null, name, baseUrl, models);
        DialogResult = true;
    }

    private void SetBusy(bool value)
    {
        busy = value;
        IsEnabled = !value;
    }

    private void ShowError(string message)
    {
        Error.Text = message;
        Motion.Enter(Error, 3, Motion.Reveal);
    }
}
