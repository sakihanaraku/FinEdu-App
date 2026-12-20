using System.IO;
using System.Windows;
using System.Windows.Automation;

namespace FinEduApp;

/// <summary>
/// In-app Markdown + LaTeX document preview used for delivered Markdown files.
/// </summary>
public partial class DocumentWindow : Window
{
    private readonly string path;
    private readonly CancellationTokenSource closing = new();

    internal DocumentWindow(string path)
    {
        InitializeComponent();
        Motion.RevealWindow(this);
        this.path = path;
        Title = "FinEdu 文档预览";
        AutomationProperties.SetName(this, "FinEdu 文档预览");
        TitleText.Text = "文档预览 · " + Path.GetFileName(path);
        MetaText.Text = "正在读取文档…";
        Closed += CancelPreview;
        Loaded += LoadPreview;
    }

    private void CancelPreview(object? sender, EventArgs args) => closing.Cancel();

    private async void LoadPreview(object sender, RoutedEventArgs args)
    {
        Loaded -= LoadPreview;
        var token = closing.Token;
        try
        {
            var (text, bytes) = await Task.Run(async () =>
            {
                var length = new FileInfo(path).Length;
                return (await File.ReadAllTextAsync(path, token), length);
            }, token);
            if (token.IsCancellationRequested) return;
            MetaText.Text = bytes < 1024 ? $"Markdown · {bytes} B" : $"Markdown · {bytes / 1024.0:0.#} KB";
            Document.Text = text;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) MetaText.Text = $"无法读取文档：{ex.Message}";
        }
        finally { Closed -= CancelPreview; closing.Dispose(); }
    }

    private void CloseClick(object sender, RoutedEventArgs e) => Close();

    private void OpenExternalClick(object sender, RoutedEventArgs e)
    {
        try
        {
            DeliveryOpen.External(path);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法打开文件：{ex.Message}", "打开失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
