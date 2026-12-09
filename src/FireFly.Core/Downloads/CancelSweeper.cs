using FireFly.Core.Models;
using FireFly.Core.Storage;

namespace FireFly.Core.Downloads;

/// <summary>
/// 删除被取消的下载在迅雷下载目录里留下的文件。迅雷没有可调用的接口删除任务，
/// 但任务文件被删后它会停在"资源连接中"、不再下载；刚删完时它会重建一次空壳，所以要反复清理一段时间。
/// 只删下载目录第一层里能确认属于这个任务的东西：带 ".{哈希}.js" 的文件夹、
/// 名字对得上且有迅雷标记文件的文件夹、根目录下名字对得上的单个文件。
/// </summary>
public static class CancelSweeper
{
    /// <summary>清理所有已取消的下载；过了期限的记录丢掉。返回这次删掉的条目数。</summary>
    public static int SweepAll(JsonStore<TaskList> store, string downloadDir, DateTimeOffset now, TimeSpan window)
    {
        var list = store.Read(l => l.Cancelled.ToList());
        if (list.Count == 0)
        {
            return 0;
        }

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in list)
        {
            counts[c.InfoHash] = Sweep(downloadDir, c);
        }

        store.Update(l =>
        {
            foreach (var c in l.Cancelled)
            {
                c.RemovedCount += counts.GetValueOrDefault(c.InfoHash);
            }

            return l.Cancelled.RemoveAll(c => now - c.CancelledAt > window);
        });
        return counts.Values.Sum();
    }

    /// <summary>删除一个已取消下载的文件，返回删掉的条目数。</summary>
    public static int Sweep(string downloadDir, CancelledDownload c)
    {
        if (string.IsNullOrWhiteSpace(downloadDir) || !Directory.Exists(downloadDir) || string.IsNullOrWhiteSpace(c.InfoHash))
        {
            return 0;
        }

        var root = Path.GetFullPath(downloadDir);
        var removed = 0;
        try
        {
            var folders = new HashSet<string>(StringComparer.Ordinal);
            for (var found = ThunderTaskFolder.Find(root, c.InfoHash); found is not null && folders.Add(found); found = ThunderTaskFolder.Find(root, c.InfoHash))
            {
                removed += DeleteFolder(root, found);
            }

            foreach (var name in c.Names.Where(IsPlainName).Distinct(StringComparer.Ordinal))
            {
                var folder = Path.Combine(root, name);
                if (Directory.Exists(folder) && HasThunderMarker(folder))
                {
                    removed += DeleteFolder(root, folder);
                }
            }

            var marker = "." + c.InfoHash.Trim() + ".js";
            foreach (var name in c.LooseFiles.Where(IsPlainName).Append(marker).Distinct(StringComparer.Ordinal))
            {
                removed += DeleteFile(root, Path.Combine(root, name));
                removed += DeleteFile(root, Path.Combine(root, "." + name + ".js"));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 下次再试
        }

        return removed;
    }

    internal static CancelledDownload From(Release release)
    {
        var names = new List<string> { release.Name };
        if (!string.IsNullOrWhiteSpace(release.DisplayName))
        {
            names.Add(release.DisplayName!);
        }

        names.AddRange(release.Files.Select(f => f.Path.Replace('\\', '/')).Where(p => p.Contains('/')).Select(p => p[..p.IndexOf('/')]));
        return new CancelledDownload
        {
            InfoHash = release.InfoHash.Trim(),
            Names = names.Where(IsPlainName).Distinct(StringComparer.Ordinal).ToList(),
            LooseFiles = release.Files.Select(f => f.Path.Replace('\\', '/')).Where(p => !p.Contains('/')).Where(IsPlainName).Distinct(StringComparer.Ordinal).ToList(),
        };
    }

    /// <summary>只接受单层、非隐藏的普通名字，防止 ".."、"/" 之类跳出下载目录。</summary>
    private static bool IsPlainName(string? name) =>
        !string.IsNullOrWhiteSpace(name)
        && name.Trim() == name
        && name != "." && name != ".."
        && name.IndexOfAny(new[] { '/', '\\', '\0' }) < 0;

    private static bool HasThunderMarker(string folder) =>
        Directory.EnumerateFiles(folder, ".*.js").Any() || Directory.EnumerateFiles(folder, ".magent_*.torrent").Any();

    private static bool IsDirectChild(string root, string path) =>
        string.Equals(Path.GetDirectoryName(Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar)), root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal);

    private static int DeleteFolder(string root, string folder)
    {
        var info = new DirectoryInfo(folder);
        if (!info.Exists || info.LinkTarget is not null || !IsDirectChild(root, folder))
        {
            return 0;
        }

        info.Delete(recursive: true);
        return 1;
    }

    private static int DeleteFile(string root, string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || !IsDirectChild(root, path))
        {
            return 0;
        }

        info.Delete();
        return 1;
    }
}
