using System.IO;
using System.Text;
using System.Text.Json;

namespace FinEduApp;

/// <summary>Local workspace/file permission presets shown on the home composer.</summary>
internal enum WorkspacePermission { Standard = 0, Workspace = 1, Full = 2 }

internal sealed class HomeWorkspaceItem
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string Kind { get; set; } = "custom";
    public int ColorIndex { get; set; }

    public bool IsCustom => Kind == "custom";

    public string Subtitle => Kind switch
    {
        "default" => "当前账户目录（默认）",
        "deliveries" => "练习与导出文件（deliveries）",
        "files" => "备课与学习参考文件",
        "textbook" => "教材项目工作区",
        _ => Path,
    };
}

internal sealed class HomeContextData
{
    public string SelectedWorkspaceId { get; set; } = "default";
    public string Permission { get; set; } = "Standard";
    public List<HomeWorkspaceItem> CustomWorkspaces { get; set; } = new();
}

internal static class HomeContextRules
{
    public static string PermissionLabel(WorkspacePermission permission) => permission switch
    {
        WorkspacePermission.Workspace => "工作区内修改",
        WorkspacePermission.Full => "允许完全存取",
        _ => "标准模式",
    };

    public static string PermissionDetail(WorkspacePermission permission) => permission switch
    {
        WorkspacePermission.Workspace =>
            "可从工作区一键添加参考文件；写入或保存文件到工作区前仍需确认。",
        WorkspacePermission.Full =>
            "可从工作区添加参考文件，并将每轮完成的对话回答自动保存为 Markdown 到所选工作区的「AI 输出」文件夹（仅限此目录）。",
        _ => "只发送你输入的文字和手动添加的附件；保存任何文件到工作区前都会询问。",
    };

    public static WorkspacePermission ParsePermission(string? raw) => raw switch
    {
        "Workspace" => WorkspacePermission.Workspace,
        "Full" => WorkspacePermission.Full,
        _ => WorkspacePermission.Standard,
    };
}

/// <summary>
/// Local persistence for the home workspace selector and workspace permission preset.
/// Stored per account in AccountRoot/home-context.json; folders themselves are never deleted.
/// </summary>
internal sealed class HomeContextStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private readonly string path;

    public HomeContextStore(string accountRoot)
    {
        path = Path.Combine(accountRoot, "home-context.json");
    }

    public HomeContextData Load()
    {
        try
        {
            if (!File.Exists(path)) return new HomeContextData();
            return JsonSerializer.Deserialize<HomeContextData>(File.ReadAllText(path, Encoding.UTF8)) ?? new HomeContextData();
        }
        catch (Exception)
        {
            return new HomeContextData();
        }
    }

    public void Save(HomeContextData data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(data, Options), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    public static List<HomeWorkspaceItem> BuildWorkspaces(string accountRoot, bool teacher, HomeContextData data)
    {
        var list = new List<HomeWorkspaceItem>
        {
            new() { Id = "default", Name = "默认工作区", Path = accountRoot, Kind = "default", ColorIndex = 0 },
            new() { Id = "deliveries", Name = teacher ? "教学产物" : "练习与导出", Path = Path.Combine(accountRoot, "deliveries"), Kind = "deliveries", ColorIndex = 1 },
            new() { Id = "files", Name = "参考资料", Path = Path.Combine(accountRoot, "files"), Kind = "files", ColorIndex = 2 },
        };
        if (teacher)
            list.Add(new HomeWorkspaceItem { Id = "textbook", Name = "教材工作区", Path = Path.Combine(accountRoot, "textbook"), Kind = "textbook", ColorIndex = 3 });

        foreach (var custom in data.CustomWorkspaces)
        {
            if (string.IsNullOrWhiteSpace(custom.Path)) continue;
            if (list.Any(w => string.Equals(Path.GetFullPath(w.Path), Path.GetFullPath(custom.Path), StringComparison.OrdinalIgnoreCase)))
                continue;
            list.Add(new HomeWorkspaceItem
            {
                Id = string.IsNullOrWhiteSpace(custom.Id) ? Guid.NewGuid().ToString("N") : custom.Id,
                Name = string.IsNullOrWhiteSpace(custom.Name) ? FolderLabel(custom.Path) : custom.Name,
                Path = Path.GetFullPath(custom.Path),
                Kind = "custom",
                ColorIndex = custom.ColorIndex,
            });
        }
        return list;
    }

    public static HomeWorkspaceItem Selected(HomeContextData data, List<HomeWorkspaceItem> workspaces) =>
        workspaces.FirstOrDefault(w => w.Id == data.SelectedWorkspaceId) ?? workspaces[0];

    public static HomeWorkspaceItem CreateNamedWorkspace(string accountRoot, string name, HomeContextData data, List<HomeWorkspaceItem> all)
    {
        FileBrowser.ValidateName(name);
        var clean = name.Trim();
        if (all.Any(w => string.Equals(w.Name, clean, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("已存在同名工作区，请换一个名称。");
        var root = Path.Combine(accountRoot, "workspaces");
        Directory.CreateDirectory(root);
        var folder = Path.Combine(root, clean);
        if (Directory.Exists(folder) || File.Exists(folder))
            throw new IOException("同名文件夹已存在，可在下方选择「浏览本地文件夹…」添加。");
        Directory.CreateDirectory(folder);
        var custom = new HomeWorkspaceItem
        {
            Id = Guid.NewGuid().ToString("N"), Name = clean, Path = folder, Kind = "custom",
            ColorIndex = (4 + data.CustomWorkspaces.Count) % 6,
        };
        data.CustomWorkspaces.Add(custom);
        data.SelectedWorkspaceId = custom.Id;
        return custom;
    }

    public static HomeWorkspaceItem AddPickedFolder(string folderPath, HomeContextData data, List<HomeWorkspaceItem> all)
    {
        var full = Path.GetFullPath(folderPath);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException("所选文件夹不存在或已被移除。");
        var existing = all.FirstOrDefault(w => string.Equals(Path.GetFullPath(w.Path), full, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            data.SelectedWorkspaceId = existing.Id;
            return existing;
        }
        var custom = new HomeWorkspaceItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = string.IsNullOrWhiteSpace(Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar))) ? full : FolderLabel(full),
            Path = full, Kind = "custom", ColorIndex = (4 + data.CustomWorkspaces.Count) % 6,
        };
        data.CustomWorkspaces.Add(custom);
        data.SelectedWorkspaceId = custom.Id;
        return custom;
    }

    public static string FolderLabel(string path)
    {
        var name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return name.Length == 0 ? path : name;
    }
}
