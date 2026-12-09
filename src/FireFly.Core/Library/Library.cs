using FireFly.Core.Models;
using FireFly.Core.Parsing;
using FireFly.Core.Rules;

namespace FireFly.Core.Library;

/// <summary>宿主（Jellyfin / 以后的 Emby）需要提供的能力。</summary>
public interface IMediaHost
{
    LibraryPaths GetLibraryPaths();

    void RequestRefresh();

    /// <summary>库里对应条目的 id，不在库时为 null；详情页"已在库"按钮靠它跳过去。</summary>
    string? FindItemId(MediaQuery query);
}

/// <summary>按 Jellyfin / Emby / Plex 通用的命名规范生成落点。</summary>
public static class LibraryNamer
{
    private static readonly char[] Invalid = Path.GetInvalidFileNameChars().Concat(new[] { ':', '/', '\\', '?', '*', '"', '<', '>', '|' }).Distinct().ToArray();

    public static string SafeName(string name)
    {
        var cleaned = new string(name.Select(c => Invalid.Contains(c) ? ' ' : c).ToArray());
        cleaned = string.Join(' ', cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim().TrimEnd('.');
        return cleaned.Length == 0 ? "Unknown" : cleaned;
    }

    public static string FolderName(MediaQuery q) =>
        q.Year is int y ? $"{SafeName(q.Title)} ({y})" : SafeName(q.Title);

    /// <summary>电影：&lt;库&gt;/片名 (年份)/片名 (年份).ext</summary>
    public static string MovieTarget(string root, MediaQuery q, string sourceFile)
    {
        var folder = FolderName(q);
        return Path.Combine(root, folder, folder + Path.GetExtension(sourceFile).ToLowerInvariant());
    }

    /// <summary>剧集：&lt;库&gt;/剧名 (年份)/Season NN/剧名 SNNEMM.ext；认不出集号时保留原文件名。</summary>
    public static string EpisodeTarget(string root, MediaQuery q, string sourceFile)
    {
        var season = q.Season ?? 1;
        var dir = Path.Combine(root, FolderName(q), $"Season {season:00}");
        var episode = ReleaseParser.ParseEpisode(Path.GetFileNameWithoutExtension(sourceFile));
        var fileName = episode is int e
            ? $"{SafeName(q.Title)} S{season:00}E{e:00}{Path.GetExtension(sourceFile).ToLowerInvariant()}"
            : Path.GetFileName(sourceFile);
        return Path.Combine(dir, fileName);
    }
}

/// <summary>下载完成后：规范命名 → 移入媒体库（同盘是原子改名）→ 刷新库。</summary>
public sealed class Archiver
{
    private readonly IMediaHost _host;
    private readonly Func<RulesDocument> _rules;

    public Archiver(IMediaHost host, Func<RulesDocument> rules)
    {
        _host = host;
        _rules = rules;
    }

    /// <param name="videoFiles">已经下载完成的视频文件绝对路径。</param>
    public IReadOnlyList<string> Archive(MediaQuery query, IReadOnlyList<string> videoFiles)
    {
        var paths = _host.GetLibraryPaths();
        var root = query.Kind == MediaKind.Movie ? paths.MovieRoot : paths.SeriesRoot;
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new InvalidOperationException(query.Kind == MediaKind.Movie ? "没有配置电影库目录" : "没有配置剧集库目录");
        }

        var rules = _rules();
        var moved = new List<string>();

        // 电影只取最大的那个视频（其余多为花絮/样片）；剧集全部移动
        var sources = query.Kind == MediaKind.Movie
            ? videoFiles.OrderByDescending(f => new FileInfo(f).Length).Take(1).ToList()
            : videoFiles.ToList();

        foreach (var source in sources)
        {
            var target = query.Kind == MediaKind.Movie
                ? LibraryNamer.MovieTarget(root, query, source)
                : LibraryNamer.EpisodeTarget(root, query, source);
            target = Unique(target);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Move(source, target);
            moved.Add(target);

            foreach (var sub in SidecarSubtitles(source, rules))
            {
                var subTarget = Unique(Path.ChangeExtension(target, null) + SubtitleSuffix(source, sub));
                File.Move(sub, subTarget);
                moved.Add(subTarget);
            }
        }

        _host.RequestRefresh();
        return moved;
    }

    /// <summary>
    /// 归档成功后删除本次下载在下载根目录下留下的发布目录。
    /// 只删下载根目录的直接子目录，且目录里不能还有达到阈值的视频，避免误删其他任务或下载根本身。
    /// </summary>
    public IReadOnlyList<string> CleanupSources(IReadOnlyList<string> videoFiles, string downloadRoot)
    {
        if (string.IsNullOrWhiteSpace(downloadRoot))
        {
            return Array.Empty<string>();
        }

        var fullRoot = Path.GetFullPath(downloadRoot);
        var root = fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (root.Length == 0)
        {
            root = fullRoot;
        }

        var rules = _rules();
        var dirs = videoFiles
            .Select(file => TopLevelDirectory(root, file))
            .Where(dir => dir is not null)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var removed = new List<string>();
        foreach (var dir in dirs)
        {
            if (dir is null || !Directory.Exists(dir) || new DirectoryInfo(dir).LinkTarget is not null)
            {
                continue;
            }

            var hasRemainingVideo = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                .Any(file => rules.IsVideo(file) && new FileInfo(file).Length >= rules.MinVideoBytes);
            if (hasRemainingVideo)
            {
                continue;
            }

            Directory.Delete(dir, recursive: true);
            removed.Add(dir);
        }

        return removed;
    }

    /// <summary>
    /// 移交模式：不改名、不进媒体库，把整个下载（下载根目录下的发布文件夹，或者散放的视频连同字幕）
    /// 原名移进整理目录，交给另一个整理程序（例如 AutoOrganizer）按原始文件名判断分类再入库。
    /// 先移进整理目录里的隐藏文件夹 .firefly-incoming，再改名到位：跨磁盘时复制到一半的文件不会被整理程序看到。
    /// </summary>
    /// <exception cref="HandoffNotReadyException">同一个下载里还有迅雷的临时文件（其他文件还没下完）。</exception>
    public HandoffResult Handoff(IReadOnlyList<string> videoFiles, string downloadRoot, string inbox, MediaQuery? query = null)
    {
        if (string.IsNullOrWhiteSpace(inbox))
        {
            throw new InvalidOperationException("没有设置整理目录");
        }

        var root = Path.GetFullPath(downloadRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var target = Path.GetFullPath(inbox).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (IsSameOrInside(target, root) || IsSameOrInside(root, target))
        {
            throw new InvalidOperationException("整理目录不能和迅雷下载目录相同，也不能互相包含");
        }

        var rules = _rules();
        var items = new List<string>();
        foreach (var file in videoFiles)
        {
            var full = Path.GetFullPath(file);
            var top = TopLevelDirectory(root, full);
            if (top is not null)
            {
                if (!items.Contains(top, StringComparer.Ordinal))
                {
                    items.Add(top);
                }

                continue;
            }

            if (!string.Equals(Path.GetDirectoryName(full), root, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"文件不在迅雷下载目录里：{full}");
            }

            // 直接放在下载根目录的单个视频：连同同名字幕一起移
            foreach (var path in new[] { full }.Concat(SidecarSubtitles(full, rules)))
            {
                if (!items.Contains(path, StringComparer.Ordinal))
                {
                    items.Add(path);
                }
            }
        }

        foreach (var file in items.Where(File.Exists))
        {
            if (File.Exists(Path.Combine(Path.GetDirectoryName(file)!, Downloads.ThunderTaskFolder.ProgressMarkerFor(Path.GetFileName(file)))))
            {
                throw new HandoffNotReadyException($"迅雷还在下载：{Path.GetFileName(file)}");
            }
        }

        // 文件夹里还有迅雷临时文件 = 这个下载还没完全结束，先不动，下次检查再试
        foreach (var dir in items.Where(Directory.Exists))
        {
            if (new DirectoryInfo(dir).LinkTarget is not null)
            {
                throw new InvalidOperationException($"下载文件夹是符号链接，不移动：{dir}");
            }

            var pending = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                .FirstOrDefault(f => rules.Thunder.TempSuffixes.Any(s => f.EndsWith(s, StringComparison.OrdinalIgnoreCase))
                    || Downloads.ThunderTaskFolder.IsProgressMarker(Path.GetFileName(f)));
            if (pending is not null)
            {
                throw new HandoffNotReadyException($"等迅雷下完同一个下载里的其他文件：{Path.GetFileName(pending)}");
            }
        }

        // 先算好每个文件夹里要留下的文件（正片 + 同名字幕 / nfo）；有文件夹一个正片都没有就整个不动
        var keep = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var dir in items.Where(Directory.Exists))
        {
            var kept = KeptFiles(dir, rules);
            if (kept.Count == 0)
            {
                throw new InvalidOperationException($"{Path.GetFileName(dir)} 里没有找到正片（都是样片、广告或小于 {rules.MinVideoBytes / 1024 / 1024} MB 的视频）");
            }

            keep[dir] = kept;
        }

        Directory.CreateDirectory(target);
        var staging = Path.Combine(target, ".firefly-incoming");
        Directory.CreateDirectory(staging);
        var moved = new List<string>();
        var removed = 0;
        if (query is not null && !string.IsNullOrWhiteSpace(query.Title))
        {
            // 知道是哪一部：和夸克一样改成"片名 (年份) 分类"，里面按 Emby 结构改名，整理程序不用再猜资源站起的名字
            moved.Add(HandoffNamed(items, keep, staging, target, query, rules, ref removed));
            items.Clear();
        }

        foreach (var item in items)
        {
            var name = Path.GetFileName(item);
            var stage = Path.Combine(staging, Guid.NewGuid().ToString("N"));
            var final = UniqueEntry(Path.Combine(target, name));
            if (Directory.Exists(item))
            {
                MoveDirectory(item, stage);
                // 在隐藏的暂存目录里删掉样片、广告、种子和迅雷的隐藏文件，整理程序只会看到正片和字幕
                removed += Prune(stage, keep[item]);
                Directory.Move(stage, final);
            }
            else
            {
                File.Move(item, stage);
                File.Move(stage, final);
            }

            moved.Add(final);
        }

        try
        {
            if (!Directory.EnumerateFileSystemEntries(staging).Any())
            {
                Directory.Delete(staging);
            }
        }
        catch (IOException)
        {
            // 清不掉的空暂存目录不影响结果
        }

        return new HandoffResult(moved, removed);
    }

    /// <summary>
    /// 整个下载（文件夹，或散放的视频连同字幕）放进一个暂存文件夹，按 Emby 结构整理（同夸克的规则），
    /// 再改名成 QuarkNames.Folder 的名字移进整理目录。剧集同名文件夹已经在整理目录里（整理程序还没拿走）时合并进去。
    /// </summary>
    private static string HandoffNamed(List<string> items, Dictionary<string, HashSet<string>> keep, string staging, string target, MediaQuery query, RulesDocument rules, ref int removed)
    {
        var stage = Path.Combine(staging, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        foreach (var item in items)
        {
            var inside = Path.Combine(stage, Path.GetFileName(item));
            if (Directory.Exists(item))
            {
                MoveDirectory(item, inside);
                removed += Prune(inside, keep[item]);
            }
            else
            {
                File.Move(item, inside);
            }
        }

        Arrange(stage, query, rules);
        var final = Path.Combine(target, Quark.QuarkNames.Folder(query));
        if (query.Kind == MediaKind.Series && Directory.Exists(final) && new DirectoryInfo(final).LinkTarget is null)
        {
            foreach (var file in Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories).ToList())
            {
                var dest = Path.Combine(final, Path.GetRelativePath(stage, file));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Move(file, UniqueEntry(dest));
            }

            Directory.Delete(stage, true);
            return final;
        }

        final = UniqueEntry(final);
        Directory.Move(stage, final);
        return final;
    }

    /// <summary>按夸克同样的计划在本地整理：电影 片名 (年份).ext，剧集 Season NN/剧名 SNNEMM.ext；套的外层文件夹移空后删掉。</summary>
    internal static void Arrange(string dir, MediaQuery query, RulesDocument rules)
    {
        var tree = Directory.EnumerateFileSystemEntries(dir, "*", SearchOption.AllDirectories)
            .Select(p =>
            {
                var rel = Path.GetRelativePath(dir, p).Replace(Path.DirectorySeparatorChar, '/');
                var isDir = Directory.Exists(p);
                return new Quark.QuarkFile(rel, rel, isDir, isDir ? 0 : new FileInfo(p).Length);
            })
            .ToList();
        var plan = Quark.QuarkLayout.Plan(Quark.QuarkNames.Layout(query), tree, rules);
        foreach (var move in plan.Moves)
        {
            var source = Path.Combine(dir, move.File.Path);
            var folder = move.Folder.Length == 0 ? dir : Path.Combine(dir, move.Folder);
            var dest = Path.Combine(folder, move.NewName ?? Path.GetFileName(source));
            if (!File.Exists(source) || string.Equals(source, dest, StringComparison.Ordinal) || File.Exists(dest) || Directory.Exists(dest))
            {
                continue;
            }

            Directory.CreateDirectory(folder);
            File.Move(source, dest);
        }

        foreach (var d in Directory.EnumerateDirectories(dir, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length).ToList())
        {
            if (!Directory.EnumerateFileSystemEntries(d).Any())
            {
                Directory.Delete(d);
            }
        }
    }

    /// <summary>
    /// 文件夹里要交出去的文件（相对路径）：达到大小阈值、不是样片 / 预告 / 广告的视频，加上和这些视频同目录、同名开头的字幕。
    /// 其余（样片、广告视频、nfo、txt / url / 图片 / 种子、迅雷的隐藏文件）都不交：nfo 由整理程序和 Emby 重新生成。
    /// </summary>
    internal static HashSet<string> KeptFiles(string dir, RulesDocument rules)
    {
        var all = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).ToList();
        var videos = all.Where(f => !Path.GetFileName(f).StartsWith('.')
                && rules.IsVideo(f)
                && new FileInfo(f).Length >= rules.MinVideoBytes
                && !IsSample(Path.GetRelativePath(dir, f)))
            .ToList();
        var kept = new HashSet<string>(videos.Select(v => Path.GetRelativePath(dir, v)), StringComparer.Ordinal);
        foreach (var video in videos)
        {
            var folder = Path.GetDirectoryName(video);
            var stem = Path.GetFileNameWithoutExtension(video);
            foreach (var f in all)
            {
                var name = Path.GetFileName(f);
                if (Path.GetDirectoryName(f) == folder
                    && name.StartsWith(stem, StringComparison.OrdinalIgnoreCase)
                    && rules.IsSubtitle(f))
                {
                    kept.Add(Path.GetRelativePath(dir, f));
                }
            }
        }

        return kept;
    }

    /// <summary>
    /// 不是正片的视频：
    /// 在 Sample / Samples / Trailers 文件夹里；文件名以 sample 开头或以 sample / trailer 结尾
    /// （Dune.2021.sample.mkv、sample-dune.mkv、Dune.2021.trailer.mp4）；
    /// 或者文件名里有 样片、预告片、广告。只认词的边界，片名里带 Sample 的正片（The.Sample.Collector）不算。
    /// </summary>
    internal static bool IsSample(string relativePath)
    {
        var parts = relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (parts[..^1].Any(p => JunkFolders.Contains(p)))
        {
            return true;
        }

        var stem = Path.GetFileNameWithoutExtension(parts[^1]);
        return JunkWords.Any(w => stem.Contains(w, StringComparison.Ordinal))
            || System.Text.RegularExpressions.Regex.IsMatch(
                stem,
                @"(^sample([\W_]|$))|([\W_](sample|trailer)\d*$)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    private static readonly HashSet<string> JunkFolders = new(StringComparer.OrdinalIgnoreCase) { "sample", "samples", "trailer", "trailers", "样片", "预告片" };

    /// <summary>Sample / Trailers / 样片 之类只放样片、预告的文件夹。</summary>
    internal static bool IsJunkFolder(string name) => JunkFolders.Contains(name);

    private static readonly string[] JunkWords = { "样片", "预告片", "广告" };

    /// <summary>删掉 keep 以外的所有文件和删空的子文件夹，返回删掉的文件数。</summary>
    private static int Prune(string root, HashSet<string> keep)
    {
        var count = 0;
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).ToList())
        {
            if (!keep.Contains(Path.GetRelativePath(root, file)))
            {
                File.Delete(file);
                count++;
            }
        }

        foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length).ToList())
        {
            if (!Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir);
            }
        }

        return count;
    }

    private static bool IsSameOrInside(string path, string parent) =>
        string.Equals(path, parent, StringComparison.Ordinal)
        || path.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    /// <summary>同一块磁盘上是一次改名；跨磁盘时 Directory.Move 会失败，改成复制后删除原文件夹。</summary>
    private static void MoveDirectory(string source, string destination)
    {
        try
        {
            Directory.Move(source, destination);
            return;
        }
        catch (IOException) when (Directory.Exists(source) && !Directory.Exists(destination))
        {
        }

        try
        {
            CopyTree(source, destination);
        }
        catch
        {
            try
            {
                Directory.Delete(destination, recursive: true);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
            }

            throw;
        }

        Directory.Delete(source, recursive: true);
    }

    private static void CopyTree(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }

        foreach (var dir in Directory.EnumerateDirectories(source))
        {
            CopyTree(dir, Path.Combine(destination, Path.GetFileName(dir)));
        }
    }

    /// <summary>整理目录里已有同名文件或文件夹时加 " - 2"、" - 3"…；文件夹名里的点不当扩展名。</summary>
    private static string UniqueEntry(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            return path;
        }

        var isFile = File.Exists(path);
        var dir = Path.GetDirectoryName(path)!;
        var stem = isFile ? Path.GetFileNameWithoutExtension(path) : Path.GetFileName(path);
        var ext = isFile ? Path.GetExtension(path) : string.Empty;
        for (var i = 2; ; i++)
        {
            var candidate = Path.Combine(dir, $"{stem} - {i}{ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>与视频同目录、同名前缀的字幕：movie.srt / movie.chs.ass。</summary>
    internal static IEnumerable<string> SidecarSubtitles(string video, RulesDocument rules)
    {
        var dir = Path.GetDirectoryName(video);
        if (dir is null || !Directory.Exists(dir))
        {
            return Array.Empty<string>();
        }

        var stem = Path.GetFileNameWithoutExtension(video);
        return Directory.EnumerateFiles(dir)
            .Where(f => rules.IsSubtitle(f) && Path.GetFileName(f).StartsWith(stem, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>保留字幕文件名里视频名之后的部分，例如 ".chs.ass"。</summary>
    internal static string SubtitleSuffix(string video, string subtitle)
    {
        var stem = Path.GetFileNameWithoutExtension(video);
        return Path.GetFileName(subtitle)[stem.Length..];
    }

    /// <summary>返回下载根目录下包含该文件的直接子目录；文件直接在根目录时返回 null。</summary>
    private static string? TopLevelDirectory(string root, string file)
    {
        var relative = Path.GetRelativePath(root, Path.GetFullPath(file));
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            return null;
        }

        var segment = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
        return string.IsNullOrEmpty(segment) || relative.Length == segment.Length ? null : Path.Combine(root, segment);
    }

    private static string Unique(string path)
    {
        if (!File.Exists(path))
        {
            return path;
        }

        var dir = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 2; ; i++)
        {
            var candidate = Path.Combine(dir, $"{stem} - {i}{ext}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }
    }
}

/// <summary>移交结果：移进整理目录的文件或文件夹，以及清理掉的非正片文件数。</summary>
public sealed record HandoffResult(IReadOnlyList<string> Moved, int Removed);

/// <summary>移交时同一个下载还没完全结束：任务回到"下载中"，下次检查再试。</summary>
public sealed class HandoffNotReadyException : Exception
{
    public HandoffNotReadyException(string message)
        : base(message)
    {
    }
}
