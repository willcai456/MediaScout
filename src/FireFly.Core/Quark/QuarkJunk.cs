using FireFly.Core.Library;
using FireFly.Core.Models;
using FireFly.Core.Parsing;
using FireFly.Core.Rules;

namespace FireFly.Core.Quark;

/// <summary>
/// 夸克分享里的无用文件，规则和磁力移交时一样：样片 / 预告 / 广告视频、小于最小视频大小的视频，
/// 以及字幕以外的非视频文件（txt、url、图片、nfo、种子、安装包……）。Sample / 样片 之类的文件夹整个算无用。
/// </summary>
public static class QuarkJunk
{
    /// <summary>path：从分享第一层开始的相对路径（用 / 分隔），最后一段是这一项自己的名字。</summary>
    public static bool IsJunk(string path, bool isDir, long size, RulesDocument rules)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return false;
        }

        if (parts[..^1].Any(Archiver.IsJunkFolder))
        {
            return true;
        }

        var name = parts[^1];
        if (isDir)
        {
            return Archiver.IsJunkFolder(name);
        }

        if (rules.IsSubtitle(name))
        {
            return false;
        }

        if (!rules.IsVideo(name))
        {
            return true;
        }

        return size < rules.MinVideoBytes || Archiver.IsSample(string.Join(Path.DirectorySeparatorChar, parts));
    }

    /// <summary>
    /// 刚存进网盘的那份里要删掉的项（只给最外层：删了文件夹就不再单列里面的文件）和留下的正片数。
    /// 一个正片都不剩时什么都不删，免得把规则判断错的正片也删掉。
    /// </summary>
    public static (IReadOnlyList<QuarkFile> Delete, int KeptVideos) Plan(IReadOnlyList<QuarkFile> tree, RulesDocument rules)
    {
        var junk = tree.Where(f => IsJunk(f.Path, f.IsDir, f.Size, rules)).ToList();
        var junkDirs = junk.Where(f => f.IsDir).Select(f => f.Path + "/").ToList();
        var top = junk.Where(f => !junkDirs.Any(d => f.Path.StartsWith(d, StringComparison.Ordinal))).ToList();
        var kept = tree.Count(f => !f.IsDir && rules.IsVideo(f.Path) && !IsJunk(f.Path, false, f.Size, rules));
        return kept == 0 ? (Array.Empty<QuarkFile>(), 0) : (top, kept);
    }
}

/// <summary>夸克结果的展示名和存进网盘时用的文件夹名。</summary>
public static partial class QuarkNames
{
    /// <summary>
    /// 存进夸克的文件夹名，AutoOrganizer 靠它识别和分类：
    /// · Emby 里已有这部片 / 剧：沿用媒体库里的文件夹名（如 黑镜 (2011)），它才会认成同一部、放回原处；
    /// · 外语片 / 剧：英文名 (年份)，媒体库里也就是英文文件夹名；
    /// · 华语片 / 剧：中文名 (年份)；
    /// 年份后面再加分类提示（见 Hint）。提示在年份之后，不会变成片名的一部分。
    /// </summary>
    public static string Folder(MediaQuery q)
    {
        if (!string.IsNullOrWhiteSpace(q.LibraryFolder))
        {
            return QuarkClient.FolderSafe(q.LibraryFolder);
        }

        var hint = Hint(q);
        return QuarkClient.FolderSafe(LibraryNamer.FolderName(Layout(q)) + (hint is null ? string.Empty : " " + hint));
    }

    /// <summary>整理文件时用的名字（剧名 S01E01、片名 (年份).mkv）：和文件夹同一个片名，不带提示。</summary>
    public static MediaQuery Layout(MediaQuery q)
    {
        if (!string.IsNullOrWhiteSpace(q.LibraryFolder))
        {
            var title = YearSuffix().Replace(q.LibraryFolder.Trim(), string.Empty).Trim();
            return title.Length == 0 ? q : q with { Title = title };
        }

        return IsForeign(q) && !string.IsNullOrWhiteSpace(q.EnglishTitle) ? q with { Title = q.EnglishTitle.Trim() } : q;
    }

    /// <summary>华语：TMDb 原始语言是中文或粤语。</summary>
    public static bool IsChinese(MediaQuery q) => q.OriginalLanguage?.ToLowerInvariant() is "zh" or "cn";

    /// <summary>外语：知道原始语言，并且不是中文 / 粤语。</summary>
    public static bool IsForeign(MediaQuery q) => !string.IsNullOrWhiteSpace(q.OriginalLanguage) && !IsChinese(q);

    /// <summary>
    /// 年份后面给 AutoOrganizer 的分类提示。
    /// 电影用它本来就认得的词：儿童电影、华语电影；外语片用英文名就够了，没有英文名时写"某语原声"。
    /// 剧集：儿童、华语、外语（AutoOrganizer 读文件夹名年份后面的这个词来分类）。
    /// </summary>
    public static string? Hint(MediaQuery q)
    {
        if (q.Kind == MediaKind.Series)
        {
            return q.Kids == true ? "儿童" : IsChinese(q) ? "华语" : IsForeign(q) ? "外语" : null;
        }

        if (q.Kids == true)
        {
            return "儿童电影";
        }

        if (IsChinese(q))
        {
            return "华语电影";
        }

        return !string.IsNullOrWhiteSpace(q.EnglishTitle) ? null : q.OriginalLanguage?.ToLowerInvariant() switch
        {
            "en" => "英语原声",
            "ja" => "日语原声",
            "ko" => "韩语原声",
            "fr" => "法语原声",
            "de" => "德语原声",
            _ => null,
        };
    }

    /// <summary>给用户看的保存位置：电影 片名 (年份)，剧集 剧名 (年份)/Season 01。</summary>
    public static string Target(MediaQuery q) =>
        q.Kind == MediaKind.Series ? Folder(q) + "/" + QuarkLayout.SeasonFolder(q.Season ?? 1) : Folder(q);

    /// <summary>和磁力结果一样的干净名称：片名、季、集数范围。</summary>
    public static string Display(MediaQuery q, QuarkLink link) =>
        ReleaseDisplay.Name(q, new Release { Name = link.Title, Traits = link.Traits });

    [System.Text.RegularExpressions.GeneratedRegex(@"\s*\(\d{4}\)\s*$")]
    private static partial System.Text.RegularExpressions.Regex YearSuffix();
}
