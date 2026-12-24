using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace FinEduApp;

/// <summary>
/// View state for a one-shot generator sub-agent routed from 备课讨论. It links the chat message
/// to the local generator record (ProjectId) and reflects that record's run/delivery status.
/// </summary>
internal sealed class SubagentCard : INotifyPropertyChanged
{
    public string Kind { get; init; } = "";
    public string ProjectId { get; init; } = "";
    public string Title { get; init; } = "";
    public string Reason { get; init; } = "";

    public string KindLabel => SubagentRecords.KindLabel(Kind);
    public string Badge => "一次性子智能体 · " + KindLabel;
    public Visibility ReasonVisibility => Reason.Trim().Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    private string statusKey = "ready";
    public string StatusKey => statusKey;

    public string StatusText => statusKey switch
    {
        "running" => "子智能体运行中…",
        "completed" => "已生成草稿",
        "delivered" => "已交付",
        "delivery-failed" => "已生成，交付文件失败",
        "failed" => "运行失败",
        "cancelled" => "已取消",
        _ => "待运行",
    };

    public bool CanRun => statusKey is "ready" or "failed" or "cancelled";
    public string RunLabel => statusKey == "ready" ? "▶ 运行子智能体" : "↻ 重新运行";
    public Visibility RunVisibility => CanRun ? Visibility.Visible : Visibility.Collapsed;

    public string ChangeLine => statusKey switch
    {
        "ready" => $"已在本机创建{KindLabel}记录「{Title}」",
        "running" => "正在把结果写入本机记录…",
        "completed" => $"已更新本机{KindLabel}记录草稿",
        "delivered" => $"已更新本机记录并交付 {Files.Count} 个文件",
        "delivery-failed" => "草稿已写入本机记录，但交付文件排版失败",
        "failed" => "本次运行失败，可打开生成器查看详情后重试",
        "cancelled" => "已取消本次运行，可在生成器中重新运行",
        _ => "",
    };

    public DeliveryPackage? Delivery { get; private set; }
    public ObservableCollection<DeliveryFile> Files { get; } = [];
    public Visibility FilesVisibility => Files.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FolderVisibility => Delivery is { Folder.Length: > 0 } && Directory.Exists(Delivery.Folder)
        ? Visibility.Visible : Visibility.Collapsed;

    public event PropertyChangedEventHandler? PropertyChanged;

    public void SetStatus(string status, DeliveryPackage? package = null)
    {
        statusKey = status switch
        {
            "running" => "running",
            "completed" => "completed",
            "delivered" => "delivered",
            "delivery-failed" => "delivery-failed",
            "failed" => "failed",
            "cancelled" => "cancelled",
            _ => statusKey,
        };
        if (package != null)
        {
            Delivery = package;
            Files.Clear();
            foreach (var file in package.Files) Files.Add(file);
        }
        foreach (var name in new[]
                 {
                     nameof(StatusKey), nameof(StatusText), nameof(CanRun), nameof(RunLabel), nameof(RunVisibility),
                     nameof(ChangeLine), nameof(FilesVisibility), nameof(FolderVisibility), nameof(Delivery),
                 })
            PropertyChanged?.Invoke(this, new(name));
    }
}

/// <summary>
/// Local record plumbing for 备课讨论-routed sub-agents: each route owns one record in the
/// generator's own store file (备课设计 → teaching-projects.json, 练习生成 → exercise-generators.json,
/// 作业点评 → review-generators.json) keyed by the source Studio turn id.
/// </summary>
internal static class SubagentRecords
{
    internal static string NormalizeKind(string? kind) => (kind ?? "").Trim().ToLowerInvariant() switch
    {
        "design" or "lesson" => "design",
        "exercise" or "quiz" => "exercise",
        "review" or "feedback" => "review",
        _ => "",
    };

    internal static string KindLabel(string kind) => NormalizeKind(kind) switch
    {
        "design" => "备课设计",
        "exercise" => "练习生成",
        "review" => "作业点评",
        _ => "子智能体",
    };

    internal static string StoreFile(string kind) => kind switch
    {
        "exercise" => "exercise-generators.json",
        "review" => "review-generators.json",
        _ => "teaching-projects.json",
    };

    private static string Field(string? value) => (value ?? "").Trim();

    /// <summary>Finds the record created for this Studio turn, or creates one prefilled from the route payload.</summary>
    internal static TeachingProject? Build(string accountRoot, string kind, StudioSubagent subagent,
        string turnId, string sessionId)
    {
        kind = NormalizeKind(kind);
        if (kind.Length == 0 || string.IsNullOrWhiteSpace(accountRoot)) return null;
        try
        {
            var store = new TeachingStore(accountRoot, StoreFile(kind));
            var projects = store.Load();
            if (turnId.Length > 0)
            {
                var existing = projects.FirstOrDefault(p => p.SourceTurnId.Length > 0 && p.SourceTurnId == turnId);
                if (existing != null) return existing;
            }
            var topic = Field(subagent.Topic);
            var title = Field(subagent.Title);
            if (title.Length == 0) title = topic.Length > 0 ? topic : KindLabel(kind) + "任务";
            if (topic.Length == 0) topic = title;
            var project = new TeachingProject
            {
                Title = title, Topic = topic,
                Subject = Field(subagent.Subject), Grade = Field(subagent.Grade),
                GeneratorKind = kind, SourceTurnId = turnId, SourceSessionId = sessionId,
                ExerciseScope = topic,
            };
            var brief = Field(subagent.Brief);
            switch (kind)
            {
                case "design":
                    project.DesignGoal = brief;
                    break;
                case "exercise":
                    project.DesignRef = brief;
                    break;
                default:
                    project.ReviewQuestion = Field(subagent.Question);
                    project.StudentWork = Field(subagent.Work);
                    if (brief.Length > 0) project.ReviewNotes = brief;
                    break;
            }
            project.Touch();
            projects.Insert(0, project);
            store.Save(projects);
            return project;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Restores the card status from the persisted record (draft or delivered worksheet files).</summary>
    internal static void ApplyState(SubagentCard card, TeachingProject record)
    {
        if (card.Kind == "exercise" && record.ExerciseDeliveryFolder.Length > 0)
        {
            var package = TeachingDeskView.LoadDeliveryPackage(record.ExerciseDeliveryFolder);
            if (package is { Files.Count: > 0 })
            {
                card.SetStatus("delivered", package);
                return;
            }
        }
        var draft = card.Kind switch
        {
            "exercise" => record.ExerciseDraft,
            "review" => record.ReviewDraft,
            _ => record.DesignDraft,
        };
        card.SetStatus(draft.Trim().Length > 0 ? "completed" : "ready");
    }
}

public partial class MainWindow
{
    /// <summary>Called when a 备课讨论 turn completes with a routed FINEDU_SUBAGENT instruction.</summary>
    private void AttachSubagentRoute(Entry entry, ChatMessage message, StudioSubagent subagent, string sessionId)
    {
        if (!AccountCurrent || entry.Owner != "teacher" || entry.Owner != activeAccount || entry.Dropped) return;
        var kind = SubagentRecords.NormalizeKind(subagent.Kind);
        if (kind.Length == 0) return;
        var card = BuildSubagentCard(kind, subagent, message.TurnId, sessionId);
        if (card != null) message.Subagent = card;
    }

    /// <summary>Called when a saved 备课讨论 turn is restored from Studio history.</summary>
    private void RestoreSubagentCard(ChatMessage message, StudioSubagent subagent, string sessionId)
    {
        if (!AccountCurrent || activeAccount != "teacher") return;
        var kind = SubagentRecords.NormalizeKind(subagent.Kind);
        if (kind.Length == 0) return;
        var card = BuildSubagentCard(kind, subagent, message.TurnId, sessionId);
        if (card != null) message.Subagent = card;
    }

    private SubagentCard? BuildSubagentCard(string kind, StudioSubagent subagent, string turnId, string sessionId)
    {
        var record = SubagentRecords.Build(service.AccountRoot, kind, subagent, turnId, sessionId);
        if (record == null) return null;
        var card = new SubagentCard
        {
            Kind = kind, ProjectId = record.Id, Title = record.DisplayTitle,
            Reason = (subagent.Reason ?? "").Trim(),
        };
        SubagentRecords.ApplyState(card, record);
        return card;
    }

    /// <summary>Generator progress events update every chat card bound to the same local record.</summary>
    private void OnSubagentProgress(string stageKey, string recordId, string status, DeliveryPackage? package)
    {
        var kind = SubagentRecords.NormalizeKind(stageKey);
        if (kind.Length == 0 || recordId.Length == 0) return;
        foreach (var entry in entries)
        foreach (var message in entry.Messages)
        {
            var card = message.Subagent;
            if (card == null || card.Kind != kind || card.ProjectId != recordId) continue;
            card.SetStatus(status, package);
        }
    }

    private void OpenSubagentGenerator(SubagentCard card, bool run)
    {
        if (!AccountCurrent || !teacher || service.Offline) return;
        var stage = SubagentRecords.NormalizeKind(card.Kind);
        if (stage.Length == 0) return;
        OpenTeachingStage(stage, card.ProjectId, run);
        TeachingStageSelected(stage);
    }

    private void SubagentOpenClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ChatMessage { Subagent: { } card } })
            OpenSubagentGenerator(card, run: false);
    }

    private void SubagentRunClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ChatMessage { Subagent: { } card } })
            OpenSubagentGenerator(card, run: true);
    }

    private void SubagentFileClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: DeliveryFile file }) return;
        try
        {
            if (file.InApp && OpenFileDrawerPreview(file.Path, "交付预览")) return;
            if (file.InApp) new DocumentWindow(file.Path) { Owner = this }.ShowDialog();
            else DeliveryOpen.External(file.Path);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法打开文件：{ex.Message}", "打开失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void SubagentFolderClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ChatMessage { Subagent: { Delivery: { Folder: { Length: > 0 } folder } } } }) return;
        try { DeliveryOpen.Reveal(folder); }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法打开文件夹：{ex.Message}", "打开失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
