using System.Text.Json;

namespace Airlite.Core;

/// <summary>按随机 ID 存放配置；显示名永远不用于拼接路径。</summary>
public sealed class ProfileStore
{
    /// <summary>本地只保存非敏感的配置元数据。</summary>
    public sealed record Profile(Guid Id, string Name, bool ApiDefault = false);

    private readonly string _root;

    /// <summary>创建或使用隔离的配置根目录。</summary>
    /// <param name="root">应用控制的绝对数据目录。</param>
    public ProfileStore(string root)
    {
        if (!Path.IsPathFullyQualified(root)) throw new ArgumentException("数据目录必须是绝对路径。");
        _root = Path.GetFullPath(root);
        EnsureNoReparseAncestors(_root);
        Directory.CreateDirectory(_root);
        EnsureNoReparseAncestors(_root);
    }

    /// <summary>新建配置，不碰任何已有浏览数据。</summary>
    /// <param name="name">展示名称。</param>
    /// <returns>已落盘的配置。</returns>
    public Profile Create(string name)
    {
        name = name.Trim();
        if (name.Length is < 1 or > 60 || name.Any(char.IsControl))
            throw new ArgumentException("配置名称须为 1–60 个非控制字符。");

        var profile = new Profile(Guid.NewGuid(), name);
        var folder = ProfileDirectory(profile.Id);
        EnsureNoReparseAncestors(folder);
        Directory.CreateDirectory(folder);
        EnsureNoReparseAncestors(folder);
        using var file = new FileStream(Path.Combine(folder, "profile.json"), FileMode.CreateNew);
        JsonSerializer.Serialize(file, profile);
        return profile;
    }

    /// <summary>读取每个配置的少量元数据，不读取浏览器缓存或凭据。</summary>
    /// <returns>当前配置列表。</returns>
    public IReadOnlyList<Profile> List()
    {
        EnsureNoReparseAncestors(_root);
        var profiles = new List<Profile>();
        foreach (var folder in Directory.EnumerateDirectories(_root))
        {
            if (!Guid.TryParseExact(Path.GetFileName(folder), "N", out var id)) continue;
            var path = Path.Combine(folder, "profile.json");
            EnsureNoReparseAncestors(path);
            if (!File.Exists(path)) continue;
            using var file = File.OpenRead(path);
            if (file.Length > 16_384) throw new InvalidDataException("配置元数据异常。");
            var profile = JsonSerializer.Deserialize<Profile>(file);
            if (profile is null || profile.Id != id || profile.ApiDefault ||
                profile.Name is not { Length: >= 1 and <= 60 } || profile.Name.Any(char.IsControl))
                throw new InvalidDataException("配置元数据异常，拒绝加载。");
            profiles.Add(profile);
        }

        return profiles.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    /// <summary>返回独立浏览目录，不启动浏览器。</summary>
    /// <param name="id">已存在的配置 ID。</param>
    /// <returns>配置专用 WebView2 数据目录。</returns>
    public string BrowserData(Guid id) => DataDirectory(id, "browser");

    /// <summary>返回配置专用下载目录，不回退到共享 Downloads。</summary>
    /// <param name="id">已存在的配置 ID。</param>
    /// <returns>与浏览目录同属一个配置的独立目录。</returns>
    public string DownloadData(Guid id) => DataDirectory(id, "downloads");

    /// <summary>删除已关闭的配置及其浏览和下载数据；调用方必须先结束所有使用该目录的进程。</summary>
    /// <param name="id">要删除的配置 ID。</param>
    public void Delete(Guid id)
    {
        // 只删除本仓储中有匹配元数据的配置，不能通过任意路径调用。
        var folder = ProfileDirectory(id);
        var metadata = Path.Combine(folder, "profile.json");
        EnsureNoReparseAncestors(metadata);
        using (var file = File.OpenRead(metadata))
        {
            if (file.Length > 16_384 || JsonSerializer.Deserialize<Profile>(file)?.Id != id)
            {
                throw new InvalidDataException("配置元数据与要删除的 ID 不符。");
            }
        }

        // 先核验整个树，遇到链接则一项也不删除；不抵抗同权限进程并发替换目录。
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(folder));
        while (pending.TryPop(out var directory))
        {
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new IOException("配置内存在重解析点，拒绝删除。");
                }

                if (entry is DirectoryInfo child)
                {
                    pending.Push(child);
                }
            }
        }

        Directory.Delete(folder, recursive: true);
    }

    /// <summary>定位配置内固定用途的目录，并拒绝经过重解析点。</summary>
    /// <param name="id">已存在的配置 ID。</param>
    /// <param name="name">内部固定目录名。</param>
    /// <returns>尚未创建或已存在的本地路径。</returns>
    private string DataDirectory(Guid id, string name)
    {
        var directory = ProfileDirectory(id);
        var metadata = Path.Combine(directory, "profile.json");
        EnsureNoReparseAncestors(metadata);
        if (!File.Exists(metadata)) throw new KeyNotFoundException("配置不存在。");
        var data = Path.Combine(directory, name);
        EnsureNoReparseAncestors(data);
        return data;
    }

    /// <summary>通过内部 ID 计算配置路径。</summary>
    private string ProfileDirectory(Guid id) => Path.Combine(_root, id.ToString("N"));

    /// <summary>拒绝符号链接、目录联接和其他重解析点。</summary>
    internal static void EnsureNoReparseAncestors(string path)
    {
        // 自根向叶检查；不要先访问可能被祖先联接转发的路径。
        var ancestors = new Stack<string>();
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            ancestors.Push(current);
        }

        foreach (var current in ancestors)
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new IOException("数据路径包含重解析点，拒绝访问。");
                }
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
}

