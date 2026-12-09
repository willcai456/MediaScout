using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using FireFly.Core.Models;
using FireFly.Core.Parsing;

namespace FireFly.Core.Quark;

/// <summary>一条夸克分享链接（搜索结果）。</summary>
public sealed record QuarkLink(string ShareId, string Url, string Passcode, string Title, DateTimeOffset? PostedAt, string Source)
{
    public ReleaseTraits Traits { get; init; } = new();

    /// <summary>标题里的片名被打乱了（夹了字母、少了字，如"FK动z物z城"），只是大致匹配。</summary>
    public bool Loose { get; init; }
}

/// <summary>
/// 用 PanSou（随 App 一起运行在本机的网盘搜索服务）找夸克分享链接，再按片名、季、年份过滤。
/// 结果按分享 ID 记在内存里：前端只拿 ID，预览和保存时由服务端找回链接和提取码。
/// </summary>
public sealed class QuarkSearch
{
    private readonly HttpClient _http;
    private readonly Func<Uri?> _panSou;
    private readonly ConcurrentDictionary<string, QuarkLink> _seen = new(StringComparer.Ordinal);

    public QuarkSearch(HttpClient http, Func<Uri?> panSou)
    {
        _http = http;
        _panSou = panSou;
    }

    /// <summary>搜索过的链接（预览、保存时用）。</summary>
    public QuarkLink? Find(string shareId) => _seen.TryGetValue(shareId, out var link) ? link : null;

    public async Task<IReadOnlyList<QuarkLink>> SearchAsync(MediaQuery query, bool refresh, CancellationToken ct)
    {
        var names = Names(query);
        var found = new Dictionary<string, QuarkLink>(StringComparer.Ordinal);
        // 先用主片名搜；结果太少再用原名 / 别名补
        foreach (var keyword in names.Take(3))
        {
            foreach (var link in await RawAsync(keyword, refresh, ct).ConfigureAwait(false))
            {
                var match = found.ContainsKey(link.ShareId) ? 0 : Match(query, names, link.Title);
                if (match > 0)
                {
                    found[link.ShareId] = link with { Traits = ReleaseParser.Parse(link.Title), Loose = match == 1 };
                }
            }

            if (found.Count >= 8)
            {
                break;
            }
        }

        foreach (var link in found.Values)
        {
            _seen[link.ShareId] = link;
        }

        // 同一份资源常被转发很多次、标题一字不差：只留最新的一条
        return found.Values
            .OrderBy(l => l.Loose)
            .ThenByDescending(l => SeasonExact(query, l.Title))
            .ThenByDescending(l => l.PostedAt ?? DateTimeOffset.MinValue)
            .DistinctBy(l => Flatten(l.Title))
            .ToList();
    }

    /// <summary>PanSou 原始结果：只要夸克链接，同一分享只留一条。</summary>
    internal async Task<IReadOnlyList<QuarkLink>> RawAsync(string keyword, bool refresh, CancellationToken ct)
    {
        var baseUrl = _panSou() ?? throw new QuarkException("网盘搜索服务（PanSou）没有在运行");
        HttpResponseMessage resp;
        try
        {
            resp = await _http.PostAsJsonAsync(new Uri(baseUrl, "api/search"), new
            {
                kw = keyword,
                cloud_types = new[] { "quark" },
                res = "merge",
                refresh,
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new QuarkException("网盘搜索服务（PanSou）没有响应：" + ex.Message);
        }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
            {
                throw new QuarkException($"网盘搜索服务（PanSou）出错：HTTP {(int)resp.StatusCode}");
            }

            var json = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var data = json?["data"] is JsonObject d ? d : json;
            var items = data?["merged_by_type"]?["quark"]?.AsArray() ?? new JsonArray();
            var links = new List<QuarkLink>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in items)
            {
                var url = item?["url"]?.GetValue<string>();
                if (!QuarkClient.TryParseLink(url, out var id, out var linkCode) || !ids.Add(id))
                {
                    continue;
                }

                var code = item!["password"]?.GetValue<string>();
                links.Add(new QuarkLink(
                    id,
                    url!,
                    string.IsNullOrWhiteSpace(code) ? linkCode : code.Trim(),
                    Clean(item["note"]?.GetValue<string>() ?? string.Empty),
                    ParseDate(item["datetime"]?.GetValue<string>()),
                    item["source"]?.GetValue<string>() ?? string.Empty));
            }

            return links;
        }
    }

    internal static IReadOnlyList<string> Names(MediaQuery q) =>
        new[] { q.Title, q.OriginalTitle }.Concat(q.AlternateTitles)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    internal static bool Matches(MediaQuery q, IReadOnlyList<string> names, string title) => Match(q, names, title) > 0;

    /// <summary>
    /// 2 = 标题里有完整片名；1 = 片名被打乱但大致对得上（见 LooseScore）；0 = 不要。
    /// 剧集标明了别的季（又不是合集）、电影标明的年份差太多、成人内容，都不要。
    /// </summary>
    internal static int Match(MediaQuery q, IReadOnlyList<string> names, string title)
    {
        if (string.IsNullOrWhiteSpace(title) || ReleaseParser.IsAdult(title))
        {
            return 0;
        }

        var flat = Flatten(title);
        var flatNames = names.Select(Flatten).Where(f => f.Length > 0).ToList();
        var result = flatNames.Any(f => flat.Contains(f, StringComparison.Ordinal)) ? 2
            : flatNames.Any(f => IsLooseMatch(flat, f)) ? 1
            : 0;
        if (result == 0)
        {
            return 0;
        }

        // 片名后面紧跟的数字是续集 / 第几季："疯狂动物城2"不是《疯狂动物城》，"庆余年2"是第二季（年份 2016 不算）
        if (result == 2 && names.Where(n => flat.Contains(Flatten(n), StringComparison.Ordinal)).Select(n => SequelNumber(title, n)).ToList() is var numbers
            && numbers.All(n => n is not null)
            && numbers.All(n => q.Kind == MediaKind.Movie || n != (q.Season ?? 1)))
        {
            return 0;
        }

        if (q.Kind == MediaKind.Series)
        {
            var season = ReleaseParser.ParseSeason(title);
            if (season is not null && season != (q.Season ?? 1) && !IsCollection(title))
            {
                return 0;
            }
        }
        else if (q.Year is { } year && ReleaseParser.ParseYear(title) is { } y && Math.Abs(y - year) > 1)
        {
            return 0;
        }

        return result;
    }

    /// <summary>片名后面紧跟的 1–2 位数字（续集号 / 季号），中间最多隔一个空格或符号；4 位数字是年份，不算。</summary>
    internal static int? SequelNumber(string title, string name)
    {
        var t = Spaced(title);
        var n = Spaced(name);
        var i = t.IndexOf(n, StringComparison.Ordinal);
        if (n.Length == 0 || i < 0)
        {
            return null;
        }

        var at = i + n.Length;
        if (at < t.Length && t[at] == ' ')
        {
            at++;
        }

        var end = at;
        while (end < t.Length && char.IsAsciiDigit(t[end]))
        {
            end++;
        }

        return end - at is 1 or 2 && int.TryParse(t[at..end], out var num) && num > 1 ? num : null;
    }

    /// <summary>和 Flatten 一样只留字母数字，但把中间的符号和空格换成一个空格，用来看片名后面紧跟着什么。</summary>
    private static string Spaced(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s.Normalize(NormalizationForm.FormKC))
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
            else if (sb.Length > 0 && sb[^1] != ' ')
            {
                sb.Append(' ');
            }
        }

        return sb.ToString().Trim();
    }

    /// <summary>
    /// 分享者为了躲审核常把片名打乱："FK动z物z城"（疯狂动物城）、"漫·长·的·季·节"。
    /// 片名至少 3 个字，按顺序在标题里找到其中至少 3 个、且不少于六成的字，相邻两个字之间最多夹 2 个别的字，就算大致匹配。
    /// </summary>
    internal static bool IsLooseMatch(string flatTitle, string flatName)
    {
        if (flatName.Length < 3)
        {
            return false;
        }

        var need = Math.Max(3, (int)Math.Ceiling(flatName.Length * 0.6));
        return LooseScore(flatTitle, flatName) >= need;
    }

    /// <summary>从片名的任意一个字开始，按顺序（间隔不超过 2 个字）能在标题里找到几个字；找不到的字跳过。</summary>
    internal static int LooseScore(string t, string n)
    {
        var best = 0;
        for (var k = 0; k < n.Length; k++)
        {
            for (var i = 0; i < t.Length; i++)
            {
                if (t[i] != n[k])
                {
                    continue;
                }

                int matched = 1, pos = i;
                for (var j = k + 1; j < n.Length; j++)
                {
                    for (var p = pos + 1; p <= Math.Min(t.Length - 1, pos + 3); p++)
                    {
                        if (t[p] == n[j])
                        {
                            matched++;
                            pos = p;
                            break;
                        }
                    }
                }

                best = Math.Max(best, matched);
            }
        }

        return best;
    }

    private static int SeasonExact(MediaQuery q, string title) =>
        q.Kind == MediaKind.Series && ReleaseParser.ParseSeason(title) == (q.Season ?? 1) ? 1 : 0;

    private static bool IsCollection(string title) =>
        title.Contains("合集", StringComparison.Ordinal) || title.Contains("全季", StringComparison.Ordinal) || title.Contains("系列", StringComparison.Ordinal);

    /// <summary>比较片名时去掉空格、标点和大小写差别。</summary>
    internal static string Flatten(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s.Normalize(NormalizationForm.FormKC))
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
        }

        return sb.ToString();
    }

    /// <summary>频道消息里常带"名称："之类前缀和换行，展示时只留一行。</summary>
    private static string Clean(string note)
    {
        var line = note.Replace('\n', ' ').Replace('\r', ' ').Trim();
        foreach (var prefix in new[] { "【标题】：", "名称：", "资源名称：", "标题：" })
        {
            if (line.StartsWith(prefix, StringComparison.Ordinal))
            {
                line = line[prefix.Length..].Trim();
            }
        }

        while (line.Length > 0 && !char.IsLetterOrDigit(line[0]) && line[0] is not ('【' or '[' or '('))
        {
            line = line[1..];
        }

        return line.Length > 200 ? line[..200] : line;
    }

    private static DateTimeOffset? ParseDate(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) && d.Year > 2000 ? d : null;
}
