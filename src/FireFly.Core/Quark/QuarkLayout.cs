using System.Text.RegularExpressions;
using FireFly.Core.Library;
using FireFly.Core.Models;
using FireFly.Core.Parsing;
using FireFly.Core.Rules;

namespace FireFly.Core.Quark;

/// <summary>把一个文件移到哪个文件夹（相对于片名文件夹，空 = 片名文件夹本身），改成什么名字（null = 不改名）。</summary>
public sealed record QuarkMove(QuarkFile File, string Folder, string? NewName);

/// <summary>整理计划：要建的子文件夹、要移动 / 改名的文件、最后要删掉的项（无用文件和移空了的文件夹）。</summary>
public sealed record QuarkLayoutPlan(IReadOnlyList<string> Folders, IReadOnlyList<QuarkMove> Moves, IReadOnlyList<QuarkFile> Delete, int KeptVideos)
{
    public static readonly QuarkLayoutPlan Nothing = new(Array.Empty<string>(), Array.Empty<QuarkMove>(), Array.Empty<QuarkFile>(), 0);
}

/// <summary>
/// 把刚存进"来自：分享/片名 (年份)"的那份整理成 Emby 推荐的结构，AutoOrganizer 再按名字识别就不会出错：
/// 电影：片名 (年份)/片名 (年份).mkv（只有一个正片时改名；同名字幕跟着改）；
/// 剧集：剧名 (年份)/Season 01/剧名 S01E01.mkv（认得出集号才改名，季号看文件名、所在文件夹，都没有就用搜索的那一季）。
/// 分享者套的外层文件夹、样片 / 广告和杂项文件、空文件夹（常常是广告名字）都删掉。认不出的保留原名，不乱改。
/// </summary>
public static partial class QuarkLayout
{
    public static QuarkLayoutPlan Plan(MediaQuery q, IReadOnlyList<QuarkFile> tree, RulesDocument rules)
    {
        var files = tree.Where(f => !f.IsDir).ToList();
        var videos = files.Where(f => rules.IsVideo(f.Path) && !QuarkJunk.IsJunk(f.Path, false, f.Size, rules)).ToList();
        if (videos.Count == 0)
        {
            // 一个正片都没认出来：什么都不动，免得把判断错的正片删掉
            return QuarkLayoutPlan.Nothing;
        }

        var subtitles = files.Where(f => rules.IsSubtitle(f.Path) && !QuarkJunk.IsJunk(f.Path, false, f.Size, rules)).ToList();
        var moves = new List<QuarkMove>();
        var taken = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        // 视频按不带扩展名的名字占位（同一集的 .mp4 和 .mkv 不能都叫 S01E01），字幕按完整文件名
        bool Claim(string folder, string name)
        {
            var set = taken.TryGetValue(folder, out var s) ? s : taken[folder] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return set.Add(rules.IsVideo(name) ? "video:" + Path.GetFileNameWithoutExtension(name) : name);
        }

        // 已经在目标位置、名字也对的文件先占住名字（再存一次同一部时不会互相顶掉）
        void Place(QuarkFile f, string folder, string? wanted)
        {
            var name = Name(f.Path);
            if (wanted is not null && Claim(folder, wanted))
            {
                moves.Add(new QuarkMove(f, folder, wanted == name ? null : wanted));
            }
            else if (Claim(folder, name))
            {
                moves.Add(new QuarkMove(f, folder, null));
            }

            // 两个都被占了：留在原处
        }

        var safeTitle = QuarkClient.FolderSafe(LibraryNamer.SafeName(q.Title));
        if (q.Kind == MediaKind.Series)
        {
            // 之前已经整理好的（在 Season NN 里）先占名字
            foreach (var v in videos.OrderBy(v => FolderSeason().IsMatch(Parent(v.Path)) && !Parent(v.Path).Contains('/') ? 0 : 1).ThenBy(v => v.Path, StringComparer.Ordinal))
            {
                var (season, episode) = Episode(v.Path, q.Season ?? 1);
                var folder = SeasonFolder(season);
                Place(v, folder, episode is int e ? $"{safeTitle} S{season:00}E{e:00}{Ext(v.Path)}" : null);
                PlaceSubtitles(v, folder, moves, subtitles, Place);
            }

            var fallback = SeasonFolder(q.Season ?? 1);
            foreach (var s in subtitles.Where(s => moves.All(m => m.File.Fid != s.Fid)))
            {
                Place(s, fallback, null);
            }
        }
        else
        {
            var folderName = QuarkClient.FolderSafe(LibraryNamer.FolderName(q));
            foreach (var v in videos.OrderBy(v => Parent(v.Path).Length == 0 ? 0 : 1).ThenByDescending(v => v.Size))
            {
                Place(v, string.Empty, videos.Count == 1 ? folderName + Ext(v.Path) : null);
                PlaceSubtitles(v, string.Empty, moves, subtitles, Place);
            }

            foreach (var s in subtitles.Where(s => moves.All(m => m.File.Fid != s.Fid)))
            {
                Place(s, string.Empty, null);
            }
        }

        // 移动完以后每个留下的文件在哪；不在其中任何一个文件所在路径上的文件夹都删掉（套的外层、样片、空的广告文件夹）
        var finalDirs = moves.Select(m => m.Folder)
            .Concat(videos.Concat(subtitles).Where(f => moves.All(m => m.File.Fid != f.Fid)).Select(f => Parent(f.Path)))
            .ToHashSet(StringComparer.Ordinal);
        var targets = moves.Select(m => m.Folder).Where(f => f.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        var keepDirs = finalDirs.SelectMany(Ancestors).ToHashSet(StringComparer.Ordinal);
        var deadDirs = tree.Where(f => f.IsDir && !keepDirs.Contains(f.Path)).ToList();
        var keptFiles = moves.Select(m => m.File.Fid).Concat(videos.Concat(subtitles).Select(f => f.Fid)).ToHashSet(StringComparer.Ordinal);
        var deadFiles = files.Where(f => !keptFiles.Contains(f.Fid));
        var delete = deadDirs.Concat(deadFiles).ToList();
        var dirPrefixes = deadDirs.Select(d => d.Path + "/").ToList();
        var topMost = delete.Where(d => !dirPrefixes.Any(p => d.Path.StartsWith(p, StringComparison.Ordinal))).ToList();

        // 已经在目标位置、名字也不用改的不算移动
        var real = moves.Where(m => Parent(m.File.Path) != m.Folder || m.NewName is not null).ToList();
        return new QuarkLayoutPlan(targets, real, topMost, videos.Count);
    }

    /// <summary>同目录、以视频文件名开头的字幕跟视频走，改成同样的新名字（保留 .chs.ass 之类的后缀）。</summary>
    private static void PlaceSubtitles(QuarkFile video, string folder, List<QuarkMove> moves, List<QuarkFile> subtitles, Action<QuarkFile, string, string?> place)
    {
        var placed = moves.LastOrDefault(m => m.File.Fid == video.Fid);
        var stem = Path.GetFileNameWithoutExtension(Name(video.Path));
        var newStem = placed?.NewName is { } n ? Path.GetFileNameWithoutExtension(n) : stem;
        foreach (var s in subtitles.Where(s => Parent(s.Path) == Parent(video.Path)
                     && Name(s.Path).StartsWith(stem, StringComparison.OrdinalIgnoreCase)
                     && moves.All(m => m.File.Fid != s.Fid)))
        {
            place(s, placed?.Folder ?? folder, newStem + Name(s.Path)[stem.Length..]);
        }
    }

    /// <summary>季号：文件名里的 S01E02 → 所在文件夹（Season 2 / 第二季 / S02）→ 搜索的那一季。集号：S01E02、E02、第02集、EP02。</summary>
    internal static (int Season, int? Episode) Episode(string path, int defaultSeason)
    {
        var name = Path.GetFileNameWithoutExtension(Name(path));
        var m = SxxExx().Match(name);
        if (m.Success)
        {
            return (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value));
        }

        int? season = null;
        foreach (var dir in Enumerable.Reverse(path.Split('/')[..^1]))
        {
            if (FolderSeason().Match(dir) is { Success: true } fm)
            {
                season = int.Parse(fm.Groups[1].Value);
                break;
            }

            if (ReleaseParser.ParseSeason(dir) is int s)
            {
                season = s;
                break;
            }
        }

        return (season ?? defaultSeason, ReleaseParser.ParseEpisode(name) ?? BareNumber(name));
    }

    /// <summary>文件名只有集号："01.mp4"、"第01集"之外的 "EP01" 已由 ParseEpisode 处理；这里认纯数字（1–3 位）。</summary>
    private static int? BareNumber(string stem) =>
        BareEpisode().Match(stem) is { Success: true } m ? int.Parse(m.Groups[1].Value) : null;

    public static string SeasonFolder(int season) => $"Season {season:00}";

    private static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static string Parent(string path) => path.LastIndexOf('/') is var i && i >= 0 ? path[..i] : string.Empty;

    private static string Ext(string path) => Path.GetExtension(Name(path)).ToLowerInvariant();

    /// <summary>"a/b/c" → "a/b/c", "a/b", "a", ""。</summary>
    private static IEnumerable<string> Ancestors(string dir)
    {
        var d = dir;
        while (true)
        {
            yield return d;
            if (d.Length == 0)
            {
                yield break;
            }

            d = Parent(d);
        }
    }

    [GeneratedRegex(@"(?i)(?<![a-z0-9])s(\d{1,2})[ ._-]?e(\d{1,3})(?!\d)")]
    private static partial Regex SxxExx();

    [GeneratedRegex(@"(?i)^(?:season|s)[ ._-]?(\d{1,2})$")]
    private static partial Regex FolderSeason();

    [GeneratedRegex(@"^\s*(\d{1,3})\s*$")]
    private static partial Regex BareEpisode();
}
