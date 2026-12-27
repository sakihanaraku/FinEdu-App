using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

namespace FinEduApp;

public partial class SharingView : UserControl
{
    private IReadOnlyList<SharedResource> resources = [];
    private CancellationTokenSource? session, browse;
    private int browseVersion;
    private ISharingService? api;
    private string? next, selectedPath;
    private string query = "", loadedKind = "";
    private SharedResource? pending;
    private bool offline, loadedMine;
    internal event Action? Back;

    public SharingView()
    {
        InitializeComponent();
        ShareList.ItemsSource = resources;
        Motion.ObserveText(SharingStatus, _ => Acknowledge(SharingStatus));
        Motion.ObserveText(ShareEmpty, _ => Acknowledge(ShareEmpty));
    }

    /// <summary>Loading/save/error copy settles in with a short fade instead of hard-cutting.</summary>
    private void Acknowledge(TextBlock text)
    {
        if (text.Text.Length == 0 || !IsLoaded || !text.IsVisible || !Motion.Enabled) return;
        Motion.Enter(text, 3, Motion.Reveal);
    }

    internal void Open(ISharingService service, CancellationToken lifetime)
    {
        Close();
        offline = service is Backend { Offline: true };
        // Online students' home page is 今日学习; teachers and offline sessions go back to the chat workspace.
        var studentHome = service is Backend { Offline: false, IsStudent: true };
        SharingBack.Content = studentHome ? "返回今日学习" : "返回工作台";
        System.Windows.Automation.AutomationProperties.SetName(SharingBack, (string)SharingBack.Content);
        LibraryTitle.Text = offline ? "我的资源" : "共享平台";
        LibraryHint.Text = offline ? "离线模式 · 仅可查看和下载自己在本机发布的文件。"
            : service is Backend { RemoteSharing: true } ? "在线共享 · 发布的文件将上传至服务器，同一组织的师生均可下载。"
            : "查找师生分享的学习资料、教学文档和技能。";
        ShareNew.Visibility = ShareMine.Visibility = offline ? Visibility.Collapsed : Visibility.Visible;
        api = service;
        session = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        ContentArea.IsEnabled = true;
        ShareNew.IsEnabled = false;
        ShareMore.Visibility = Visibility.Collapsed;
        Blank.Visibility = Visibility.Visible;
        ShareEmpty.Text = "正在加载…";
        ShareHint.Text = "";
        // MainWindow.EnterPage reveals the page so it can run the shared entrance transition.
        ReloadList();
    }

    internal void Close()
    {
        if (session == null) return;
        Visibility = Visibility.Collapsed;
        StopBrowsing();
        session.Cancel();
        session.Dispose();
        session = null;
        api = null;
        ShowResources([]);
        ShareQuery.Clear();
        query = "";
        loadedKind = "";
        loadedMine = false;
        next = null;
        ShareAll.IsChecked = true;
        ShareMine.IsChecked = false;
        ResetEditor();
        HideWithdraw();
        SharingStatus.Text = "";
    }

    private void Return(object sender, RoutedEventArgs e) => Back?.Invoke();

    private async void Run(string status, Func<ISharingService, CancellationToken, Task> action)
    {
        if (session == null || api == null || !ContentArea.IsEnabled) return;
        StopBrowsing();
        var ct = session.Token;
        SharingStatus.Text = status;
        ContentArea.IsEnabled = false;
        try { await action(api, ct); }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            ShowFailure(ex);
        }
        finally { if (!ct.IsCancellationRequested) ContentArea.IsEnabled = true; }
    }

    private void ShowFailure(Exception ex)
    {
        if (ex is AuthRequired)
        {
            ResetEditor();
            ShowResources([]);
            HideWithdraw();
            ShareNew.IsEnabled = false;
        }
        var message = ex switch
        {
            ServiceError => ex.Message,
            OperationCanceledException => "请求超时，请刷新确认结果。",
            HttpRequestException => "无法连接本机共享服务，请稍后刷新。",
            IOException or UnauthorizedAccessException => "无法读写本机文件，请检查路径、权限和可用空间。",
            _ => "无法处理共享服务的响应，请刷新重试。"
        };
        SharingStatus.Text = message;
        if (resources.Count == 0 && Editor.Visibility != Visibility.Visible)
        {
            Blank.Visibility = Visibility.Visible;
            ShareEmpty.Text = message;
            ShareHint.Text = message == "共享服务尚未接入"
                ? "服务接入后，你可以在这里分享和下载文档、技能。\n点击「刷新」重新连接。"
                : "请检查服务或账户状态后刷新。";
            SharingStatus.Text = "未加载共享资源";
        }
    }

    private void ShowResources(IReadOnlyList<SharedResource> visible)
    {
        resources = visible;
        ShareList.ItemsSource = visible;
    }

    private void StopBrowsing()
    {
        browseVersion++;
        browse?.Cancel();
        browse = null;
    }

    private void Reload(object sender, RoutedEventArgs e) => ReloadList();
    private void More(object sender, RoutedEventArgs e) => ReloadList(true);
    private void SearchKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        ReloadList();
    }

    /// <summary>
    /// Filters, search and refresh only replace the list after their page arrives. Keeping the
    /// rendered results in place (and leaving the controls enabled) avoids a blank loading card
    /// flashing on every switch; a newer request cancels and supersedes an older one.
    /// </summary>
    private async void ReloadList(bool more = false)
    {
        if (session == null || api == null || !ContentArea.IsEnabled) return;
        StopBrowsing();
        var version = browseVersion;
        var source = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
        browse = source;
        SharingStatus.Text = "正在加载共享资源…";
        try { await LoadPage(api, source.Token, more); }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (version != browseVersion || source.IsCancellationRequested) return;
            ShowFailure(ex);
        }
        finally
        {
            if (ReferenceEquals(browse, source)) browse = null;
            source.Dispose();
        }
    }

    private async Task LoadPage(ISharingService service, CancellationToken ct, bool more = false, string notice = "")
    {
        HideWithdraw();
        var search = ShareQuery.Text.Trim();
        var requestedKind = ShareSkills.IsChecked == true ? "skill" : ShareDocuments.IsChecked == true ? "document" : "";
        var requestedMine = offline || ShareMine.IsChecked == true;
        var append = more && query == search && loadedKind == requestedKind && loadedMine == requestedMine && next != null;
        var cursor = append ? next : null;
        var page = await service.Browse(requestedKind, search, requestedMine, cursor, ct);
        ct.ThrowIfCancellationRequested();
        var visible = new List<SharedResource>();
        foreach (var item in page.Items)
            if (!offline || item.Mine) visible.Add(item with { ReadOnly = offline });
        if (append) visible.InsertRange(0, resources);
        query = search;
        loadedKind = requestedKind;
        loadedMine = requestedMine;
        next = page.NextCursor;
        ShowResources(visible);
        if (!append) ShareScroll.ScrollToTop();
        ShareNew.IsEnabled = !offline;
        ShareMore.Visibility = string.IsNullOrEmpty(next) ? Visibility.Collapsed : Visibility.Visible;
        Blank.Visibility = resources.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShareEmpty.Text = query.Length == 0 ? "暂无共享资源" : "没有找到匹配的资源";
        ShareHint.Text = offline ? "离线时只显示你在本机发布的资源。" : "试试其他筛选条件，或点击「发布资源」分享文件。";
        SharingStatus.Text = $"{notice}已显示 {resources.Count} 项  ·  下载的技能不会自动安装或运行。";
    }

    private void NewShare(object sender, RoutedEventArgs e)
    {
        HideWithdraw();
        PostSkill.IsChecked = ShareSkills.IsChecked == true;
        PostDocument.IsChecked = PostSkill.IsChecked != true;
        FileKindChanged(sender, e);
        Library.Visibility = Visibility.Collapsed;
        Editor.Visibility = Visibility.Visible;
        SharingStatus.Text = "";
    }

    private void ResetEditor()
    {
        selectedPath = null;
        ChosenFile.Text = "";
        ShareTitle.Clear();
        ShareDescription.Clear();
        Editor.Visibility = Visibility.Collapsed;
        Library.Visibility = Visibility.Visible;
    }

    private void CancelPost(object sender, RoutedEventArgs e)
    {
        ResetEditor();
        SharingStatus.Text = "已取消发布。";
    }

    private string PostKind => PostSkill.IsChecked == true ? "skill" : "document";

    private void FileKindChanged(object sender, RoutedEventArgs e)
    {
        if (session == null) return;
        FormatHint.Text = PostKind == "skill" ? "单个 Markdown 技能说明（.md），最大 20 MB。" :
            "支持 PDF、Word、PowerPoint、Excel、Markdown 和纯文本，最大 20 MB。";
        selectedPath = null;
        ChosenFile.Text = "未选择文件";
    }

    private void Pick(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Filter = PostKind == "skill" ? "Markdown 技能|*.md" :
            "共享文档|*.pdf;*.docx;*.pptx;*.xlsx;*.md;*.txt", CheckFileExists = true };
        if (picker.ShowDialog(Window.GetWindow(this)) != true) return;
        if (!Backend.AllowedFile(PostKind, picker.SafeFileName))
        {
            SharingStatus.Text = "不支持该文件名或格式。";
            return;
        }
        selectedPath = picker.FileName;
        ChosenFile.Text = picker.SafeFileName;
        string title = Path.GetFileNameWithoutExtension(selectedPath);
        ShareTitle.Text = title[..Math.Min(title.Length, ShareTitle.MaxLength)];
        SharingStatus.Text = "";
    }

    private void Publish(object sender, RoutedEventArgs e)
    {
        if (selectedPath is not { } path || string.IsNullOrWhiteSpace(ShareTitle.Text))
        {
            SharingStatus.Text = "请选择文件并填写标题。";
            return;
        }
        var kind = PostKind;
        var title = ShareTitle.Text.Trim();
        var description = ShareDescription.Text.Trim();
        Run("正在发布，请勿切换页面…", async (service, ct) =>
        {
            byte[] bytes;
            await using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true))
            {
                if (file.Length is <= 0 or > Backend.ShareLimit) throw new ServiceError("文件为空或超过 20 MB。");
                bytes = new byte[file.Length];
                await file.ReadExactlyAsync(bytes, ct);
            }
            ct.ThrowIfCancellationRequested();
            await service.Publish(kind, title, description, Path.GetFileName(path), bytes, ct);
            ct.ThrowIfCancellationRequested();
            ResetEditor();
            ShareAll.IsChecked = true;
            ShareMine.IsChecked = true;
            ShareQuery.Clear();
            await LoadPage(service, ct, notice: "发布成功。");
        });
    }

    private void Download(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SharedResource item }) return;
        var ext = Path.GetExtension(item.FileName);
        var picker = new SaveFileDialog { FileName = item.FileName, DefaultExt = ext, Filter = $"共享文件|*{ext}", OverwritePrompt = true };
        if (picker.ShowDialog(Window.GetWindow(this)) != true) return;
        if (!string.Equals(Path.GetExtension(picker.FileName), ext, StringComparison.OrdinalIgnoreCase))
        {
            SharingStatus.Text = "请保留原文件扩展名。";
            return;
        }
        Run("正在下载并校验文件…", async (service, ct) =>
        {
            var bytes = await service.Download(item, ct);
            ct.ThrowIfCancellationRequested();
            var temp = Path.Combine(Path.GetDirectoryName(picker.FileName)!, Path.GetRandomFileName());
            bool created = false;
            try
            {
                await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                {
                    created = true;
                    await file.WriteAsync(bytes, ct);
                }
                ct.ThrowIfCancellationRequested();
                File.Move(temp, picker.FileName, overwrite: true);
                created = false;
                SharingStatus.Text = "已保存文件。请确认来源可信后再打开。";
            }
            finally { if (created) File.Delete(temp); }
        });
    }

    private void AskWithdraw(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SharedResource { Mine: true } item }) return;
        pending = item;
        WithdrawText.Text = $"撤回「{item.Title}」？已下载的副本不会删除。";
        WithdrawBox.Visibility = Visibility.Visible;
    }

    private void HideWithdraw()
    {
        pending = null;
        WithdrawText.Text = "";
        WithdrawBox.Visibility = Visibility.Collapsed;
    }

    private void CancelWithdraw(object sender, RoutedEventArgs e) => HideWithdraw();
    private void Withdraw(object sender, RoutedEventArgs e)
    {
        if (pending is not { Mine: true } item) return;
        Run("正在撤回…", async (service, ct) =>
        {
            await service.Withdraw(item.Id, ct);
            ct.ThrowIfCancellationRequested();
            await LoadPage(service, ct, notice: "已撤回。");
        });
    }
}
