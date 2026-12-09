using System.Text.RegularExpressions;
using FireFly.Core.Models;

namespace FireFly.Core.Quark;

/// <summary>
/// 一次存进夸克的记录，入库后用来删掉网盘里的副本。Owned 是移进「来自：分享」的东西；
/// Episodes 是剧集这次存的集（季, 集），电影为空。
/// </summary>
public sealed class QuarkCleanupItem
{
    public string ShareId { get; set; } = string.Empty;

    public string Folder { get; set; } = string.Empty;

    public MediaQuery Query { get; set; } = new();

    public List<QuarkOwned> Owned { get; set; } = new();

    public List<int[]> Episodes { get; set; } = new();

    public DateTimeOffset SavedAt { get; set; }
}

/// <summary>Emby 里的一集：季、集（多集合一个文件时到 End）、加入媒体库的时间。</summary>
public sealed record EmbyEpisode(int Season, int Episode, int? End, DateTimeOffset? Added);

/// <summary>判断一次存进夸克的内容是否已经在 Emby 里了（AutoOrganizer 下载整理完、Emby 扫描到）。</summary>
public static partial class QuarkCleanup
{
    /// <summary>超过这么久还没在 Emby 里找到就放弃，网盘里的副本保留。</summary>
    public static readonly TimeSpan GiveUpAfter = TimeSpan.FromDays(3);

    /// <summary>Emby 记录的时间和保存时间之间允许的误差（两台机器时钟不完全一致）。</summary>
    private static readonly TimeSpan Slack = TimeSpan.FromMinutes(10);

    /// <summary>从整理后的文件名里取出 (季, 集)：剧名 S01E02.mkv。</summary>
    public static List<int[]> Episodes(IEnumerable<string> paths) =>
        paths.Select(p => EpisodeRegex().Match(Path.GetFileName(p)))
            .Where(m => m.Success)
            .Select(m => new[] { int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value) })
            .DistinctBy(e => (e[0], e[1]))
            .ToList();

    /// <summary>电影：Emby 里有这部片，并且是保存之后才加入的（不是早就在库里的旧版本）。</summary>
    public static bool MovieInEmby(QuarkCleanupItem item, DateTimeOffset? added) =>
        added is not null && added.Value >= item.SavedAt - Slack;

    /// <summary>
    /// 剧集：这次存的每一集 Emby 里都有，并且至少有一集是保存之后才加入的
    /// （全是早就在库里的集，说明这次存的那份还没整理进去，不能删）。
    /// </summary>
    public static bool EpisodesInEmby(QuarkCleanupItem item, IReadOnlyList<EmbyEpisode> emby)
    {
        if (item.Episodes.Count == 0)
        {
            return false;
        }

        var fresh = false;
        foreach (var want in item.Episodes)
        {
            var hit = emby.Where(e => e.Season == want[0] && want[1] >= e.Episode && want[1] <= (e.End ?? e.Episode)).ToList();
            if (hit.Count == 0)
            {
                return false;
            }

            fresh |= hit.Any(e => e.Added is { } a && a >= item.SavedAt - Slack);
        }

        return fresh;
    }

    /// <summary>
    /// 删掉自己移进去的东西后，要一起删掉的空文件夹：tree 是片名文件夹里的全部内容（路径相对片名文件夹），
    /// 返回下面一个文件都没有的文件夹里最上层的那些。
    /// </summary>
    public static IReadOnlyList<QuarkFile> EmptyFolders(IReadOnlyList<QuarkFile> tree)
    {
        var withFiles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in tree.Where(f => !f.IsDir))
        {
            var p = f.Path;
            while (p.LastIndexOf('/') is var i && i > 0)
            {
                p = p[..i];
                withFiles.Add(p);
            }
        }

        var empty = tree.Where(f => f.IsDir && !withFiles.Contains(f.Path)).ToList();
        return empty.Where(f => !empty.Any(o => f.Path.StartsWith(o.Path + "/", StringComparison.Ordinal))).ToList();
    }

    [GeneratedRegex(@"\bS(\d{1,2})E(\d{1,3})\b", RegexOptions.IgnoreCase)]
    private static partial Regex EpisodeRegex();
}
