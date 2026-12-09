using System.Collections.Concurrent;
using System.Text.Json;
using FireFly.Core.Downloads;
using FireFly.Core.Models;
using FireFly.Core.Quark;
using FireFly.Jellyfin;
using FireFly.Standalone.Hosting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace FireFly.Standalone.Api;

public sealed record QuarkSaveRequest(string? Id, MediaQuery? Query);

/// <summary>
/// 夸克网盘：搜分享链接（PanSou）→ 看看里面有什么 → 存进暂存区整理好 → 移进网盘「来自：分享」，再请 AutoOrganizer 马上检查一次。
/// 下载和整理都由 AutoOrganizer 完成；Media Scout 只记一条"已存到夸克"的任务。前端只拿分享 ID，不拿链接和提取码。
/// </summary>
[ApiController]
[Route("FireFly/quark")]
public sealed class QuarkController : ControllerBase
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>打开过的分享（含 stoken），点子文件夹时不用重新打开。</summary>
    private static readonly ConcurrentDictionary<string, (QuarkShare Share, DateTimeOffset At)> Opened = new(StringComparer.Ordinal);

    private readonly FireFlyRuntime _runtime;
    private readonly QuarkSearch _search;
    private readonly QuarkClient _quark;
    private readonly HostSettingsStore _settings;
    private readonly IHttpClientFactory _http;
    private readonly QuarkCleanupService _cleanup;
    private readonly EmbyMediaHost _emby;
    private readonly ILogger<QuarkController> _log;

    public QuarkController(FireFlyRuntime runtime, QuarkSearch search, QuarkClient quark, HostSettingsStore settings, IHttpClientFactory http, QuarkCleanupService cleanup, EmbyMediaHost emby, ILogger<QuarkController> log)
    {
        _runtime = runtime;
        _search = search;
        _quark = quark;
        _settings = settings;
        _http = http;
        _cleanup = cleanup;
        _emby = emby;
        _log = log;
    }

    [HttpPost("search")]
    [Authorize(Policy = Access.Policy)]
    public async Task<IActionResult> Search([FromBody] SearchRequest request, CancellationToken ct)
    {
        var query = FireFlyController.ResolveQuery(request);
        if (string.IsNullOrWhiteSpace(query.Title))
        {
            return Json(new { error = "无法识别要搜索的影片" }, StatusCodes.Status400BadRequest);
        }

        query = await FireFlyController.WithTmdbNamesAsync(_runtime, query, request.Category, ct).ConfigureAwait(false);
        query = query with { LibraryFolder = _emby.LibraryFolderName(query) };
        try
        {
            var links = await _search.SearchAsync(query, request.Refresh, ct).ConfigureAwait(false);
            return Json(new
            {
                query,
                cookieSet = _quark.HasCookie,
                folder = QuarkNames.Target(query),
                links = links.Select(l => new
                {
                    id = l.ShareId,
                    displayName = QuarkNames.Display(query, l),
                    l.Title,
                    l.Loose,
                    l.PostedAt,
                    traits = new { l.Traits.Resolution, l.Traits.Codec, l.Traits.Hdr, l.Traits.MediaSource, l.Traits.Audio, l.Traits.Subtitles },
                }),
            });
        }
        catch (QuarkException ex)
        {
            return Json(new { error = ex.Message }, StatusCodes.Status502BadGateway);
        }
    }

    /// <summary>
    /// 分享里的文件。fid 为空列第一层，否则列那个子文件夹；path 是那个子文件夹从第一层开始的路径（/ 分隔），
    /// 用来判断哪些是无用文件（保存后会删掉）。
    /// </summary>
    [HttpGet("share/{id}")]
    [Authorize(Policy = Access.Policy)]
    public async Task<IActionResult> Share(string id, [FromQuery] string? fid, [FromQuery] string? path, CancellationToken ct)
    {
        try
        {
            var share = await OpenAsync(id, fresh: string.IsNullOrEmpty(fid), ct).ConfigureAwait(false);
            IReadOnlyList<QuarkEntry> entries;
            try
            {
                entries = string.IsNullOrEmpty(fid) ? share.Entries : await _quark.ListAsync(share, fid, ct).ConfigureAwait(false);
            }
            catch (QuarkException) when (!string.IsNullOrEmpty(fid))
            {
                // stoken 过期：重新打开再列一次
                share = await OpenAsync(id, fresh: true, ct).ConfigureAwait(false);
                entries = await _quark.ListAsync(share, fid, ct).ConfigureAwait(false);
            }

            return Json(new
            {
                title = share.Title ?? _search.Find(id)?.Title,
                entries = entries.Select(e => new
                {
                    e.Fid, e.Name, e.IsDir, e.Size, e.Items,
                    junk = QuarkJunk.IsJunk(string.IsNullOrEmpty(path) ? e.Name : path.TrimEnd('/') + "/" + e.Name, e.IsDir, e.Size, _runtime.Rules),
                }),
            });
        }
        catch (QuarkException ex)
        {
            return Json(new { error = ex.Message, cookie = ex.CookieProblem }, StatusCodes.Status502BadGateway);
        }
    }

    [HttpPost("save")]
    [Authorize(Policy = Access.Policy)]
    public async Task<IActionResult> Save([FromBody] QuarkSaveRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Id) || request.Query is null)
        {
            return Json(new { error = "缺少要保存的分享" }, StatusCodes.Status400BadRequest);
        }

        try
        {
            // 文件夹名（英文名 / 媒体库里原有的名字 / 分类提示）在服务端重新算，不信前端发来的：TMDb 有缓存
            var query = await FireFlyController.WithTmdbNamesAsync(_runtime, request.Query with { LibraryFolder = null }, request.Query.Category, ct).ConfigureAwait(false);
            query = query with { LibraryFolder = _emby.LibraryFolderName(query) };
            request = request with { Query = query };
            var share = await OpenAsync(request.Id, fresh: true, ct).ConfigureAwait(false);

            // 先存进暂存区「Media Scout 暂存」整理成 Emby 的结构，再一次移进「来自：分享/片名 (年份)」：
            // AutoOrganizer 每 30 分钟检查一次，不会看到整理到一半的文件夹。分享者打乱的名字不影响整理。
            var staged = await _quark.SaveStagedAsync(share, QuarkNames.Folder(request.Query), ct).ConfigureAwait(false);
            var cleaned = await ArrangeAsync(staged, request.Query, ct).ConfigureAwait(false);
            var episodes = request.Query.Kind == MediaKind.Series
                ? QuarkCleanup.Episodes((await _quark.TreeAsync(staged.FolderFid, ct).ConfigureAwait(false)).Where(f => !f.IsDir && _runtime.Rules.IsVideo(f.Path)).Select(f => f.Path))
                : new List<int[]>();

            var fresh = await _quark.FindSharedFolderAsync(staged.FolderName, ct).ConfigureAwait(false) is null;
            var published = await _quark.PublishAsync(staged, ct).ConfigureAwait(false);
            _cleanup.Track(new QuarkCleanupItem
            {
                ShareId = request.Id,
                Folder = published.Folder,
                Query = request.Query,
                Owned = published.Owned.ToList(),
                Episodes = episodes,
                SavedAt = DateTimeOffset.UtcNow,
            });
            if (published.Skipped > 0)
            {
                cleaned += $"，{published.Skipped} 个文件「来自：分享」里已经有了，保留原来的";
            }

            var link = _search.Find(request.Id);
            var name = staged.FolderName;
            var size = share.Entries.Sum(e => e.Size);
            // 移进去之后再通知 AutoOrganizer（之前先标记：它一收到标记就开始检查，那时文件夹还没移过去）。
            // 文件夹是新的：标成"要下载"（它对库里已有的剧默认跳过，比如之前别处下的第一季）；
            // 标记会让它马上检查，正忙时等手上的事做完再查。文件夹原来就有：它自己会发现里面多了东西，只请它查一次。
            var ao = fresh && await ApproveInAutoOrganizerAsync(staged.FolderName, ct).ConfigureAwait(false)
                ? "已在 AutoOrganizer 标记下载，它会马上检查（正忙时做完手上的事再查），然后下载并整理"
                : await NudgeAutoOrganizerAsync(ct).ConfigureAwait(false);
            var after = _settings.Current.QuarkCleanupAfterEmby ? "；入库 Emby 后会删掉夸克里的这份" : string.Empty;
            var message = "已存到夸克「" + QuarkClient.ShareFolderName + "/" + QuarkNames.Target(request.Query) + "」" + cleaned + "，" + ao + after;
            var task = _runtime.App.AddHandedOff(request.Query, new Release
            {
                InfoHash = request.Id,
                Name = name,
                DisplayName = name,
                Magnet = link?.Url ?? "https://pan.quark.cn/s/" + request.Id,
                SizeBytes = size,
                Source = "quark",
                Traits = link?.Traits ?? new ReleaseTraits(),
            }, Downloaders.Quark, message);
            return Json(new { task = FireFlyController.TaskView(task), message });
        }
        catch (QuarkException ex)
        {
            return Json(new { error = ex.Message, cookie = ex.CookieProblem }, StatusCodes.Status502BadGateway);
        }
    }

    /// <summary>
    /// 把刚存进来的那份整理成 Emby 的结构（见 QuarkLayout）：先移动、改名，再删掉无用文件和移空的文件夹（进夸克回收站）。
    /// 整理失败不影响保存，只在说明里提一句。返回给用户看的说明。
    /// </summary>
    private async Task<string> ArrangeAsync(QuarkSaved saved, MediaQuery query, CancellationToken ct)
    {
        try
        {
            var tree = await _quark.TreeAsync(saved.FolderFid, ct).ConfigureAwait(false);
            var plan = QuarkLayout.Plan(QuarkNames.Layout(query), tree, _runtime.Rules);
            if (plan.KeptVideos == 0)
            {
                return "（没找到达到大小的正片，保持分享原样）";
            }

            var folders = new Dictionary<string, string>(StringComparer.Ordinal) { [string.Empty] = saved.FolderFid };
            foreach (var f in plan.Folders)
            {
                folders[f] = await _quark.FolderAsync(saved.FolderFid, f, ct).ConfigureAwait(false);
            }

            foreach (var group in plan.Moves.Where(m => ParentOf(m.File.Path) != m.Folder).GroupBy(m => m.Folder))
            {
                await _quark.MoveAsync(group.Select(m => m.File.Fid).ToList(), folders[group.Key], ct).ConfigureAwait(false);
            }

            var renameFailed = 0;
            foreach (var m in plan.Moves.Where(m => m.NewName is not null))
            {
                try
                {
                    await _quark.RenameAsync(m.File.Fid, m.NewName!, ct).ConfigureAwait(false);
                }
                catch (QuarkException ex)
                {
                    renameFailed++;
                    _log.LogInformation("夸克：{Name} 改名为 {New} 失败：{Message}", m.File.Path, m.NewName, ex.Message);
                }
            }

            await _quark.DeleteAsync(plan.Delete.Select(d => d.Fid).ToList(), ct).ConfigureAwait(false);
            _log.LogInformation("夸克：整理 {Folder}：移动 / 改名 {Moves} 项，删掉 {Count} 项：{Names}",
                saved.FolderName, plan.Moves.Count, plan.Delete.Count, string.Join(", ", plan.Delete.Select(d => d.Path).Take(20)));
            var notes = new List<string>();
            if (plan.Moves.Count > 0)
            {
                notes.Add("已按 Emby 的结构整理");
            }

            if (plan.Delete.Count > 0)
            {
                notes.Add($"删掉了 {plan.Delete.Count} 个样片 / 广告 / 杂项文件或空文件夹");
            }

            if (renameFailed > 0)
            {
                notes.Add($"{renameFailed} 个文件没能改名");
            }

            return notes.Count == 0 ? string.Empty : "，" + string.Join("，", notes);
        }
        catch (QuarkException ex)
        {
            _log.LogWarning("夸克：整理 {Folder} 失败：{Message}", saved.FolderName, ex.Message);
            return "（整理文件失败：" + ex.Message + "）";
        }
    }

    private static string ParentOf(string path) => path.LastIndexOf('/') is var i && i >= 0 ? path[..i] : string.Empty;

    private async Task<QuarkShare> OpenAsync(string id, bool fresh, CancellationToken ct)
    {
        if (!fresh && Opened.TryGetValue(id, out var hit) && DateTimeOffset.UtcNow - hit.At < TimeSpan.FromMinutes(20))
        {
            return hit.Share;
        }

        var link = _search.Find(id) ?? throw new QuarkException("这个链接的信息已过期，请重新搜索");
        var share = await _quark.OpenAsync(link.Url, link.Passcode, ct).ConfigureAwait(false);
        Opened[id] = (share, DateTimeOffset.UtcNow);
        foreach (var old in Opened.Where(kv => DateTimeOffset.UtcNow - kv.Value.At > TimeSpan.FromHours(1)).Select(kv => kv.Key).ToList())
        {
            Opened.TryRemove(old, out _);
        }

        return share;
    }

    /// <summary>
    /// 在 AutoOrganizer 里把这个文件夹标成"要下载"（和它网页上的"Download anyway"一样）。只管一次：
    /// 它下载后会改记成"已下载"。它收到标记就开始检查一次夸克（正忙时排在后面）。失败返回 false，只记日志。
    /// </summary>
    private async Task<bool> ApproveInAutoOrganizerAsync(string folder, CancellationToken ct)
    {
        try
        {
            var http = _http.CreateClient(QuarkHttp.Name);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            using var body = new StringContent(JsonSerializer.Serialize(new { name = folder, download = true }), System.Text.Encoding.UTF8, "application/json");
            using var resp = await http.PostAsync(new Uri(new Uri(_settings.Current.AutoOrganizerUrl), "api/quark/choice"), body, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _log.LogInformation("AutoOrganizer 没接受「{Folder}」的下载标记：{Status}", folder, (int)resp.StatusCode);
            }

            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException)
        {
            _log.LogInformation("在 AutoOrganizer 里标记「{Folder}」失败：{Message}", folder, ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 请 AutoOrganizer 马上检查一次夸克（它本来每 30 分钟查一次）。它正忙（409）时不排队，
    /// 所以在后台每分钟再请一次，最多 20 分钟。返回给用户看的说明。
    /// </summary>
    private async Task<string> NudgeAutoOrganizerAsync(CancellationToken ct)
    {
        switch (await NudgeOnceAsync(_http, _settings, _log, ct).ConfigureAwait(false))
        {
            case true:
                return "AutoOrganizer 已开始检查，会自动下载并整理";
            case false:
                var http = _http;
                var settings = _settings;
                var log = _log;
                _ = Task.Run(async () =>
                {
                    for (var i = 0; i < 20; i++)
                    {
                        await Task.Delay(TimeSpan.FromMinutes(1)).ConfigureAwait(false);
                        var r = await NudgeOnceAsync(http, settings, log, CancellationToken.None).ConfigureAwait(false);
                        if (r is not false)
                        {
                            log.LogInformation("AutoOrganizer：第 {N} 次重试{Result}", i + 1, r is true ? "后开始检查夸克" : "时连不上，不再重试");
                            return;
                        }
                    }
                });
                return "AutoOrganizer 正忙，忙完后会再请它检查（最晚下一轮 30 分钟的检查），然后下载并整理";
            default:
                return "没能通知 AutoOrganizer，它下一轮检查（最多 30 分钟）会下载并整理";
        }
    }

    /// <summary>true = 开始检查；false = 正忙；null = 连不上。</summary>
    private static async Task<bool?> NudgeOnceAsync(IHttpClientFactory factory, HostSettingsStore settings, ILogger log, CancellationToken ct)
    {
        try
        {
            var http = factory.CreateClient(QuarkHttp.Name);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            using var resp = await http.PostAsync(new Uri(new Uri(settings.Current.AutoOrganizerUrl), "api/quark"), null, cts.Token).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                return true;
            }

            log.LogInformation("AutoOrganizer 没开始检查夸克：{Status}", (int)resp.StatusCode);
            return (int)resp.StatusCode == StatusCodes.Status409Conflict ? false : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException)
        {
            log.LogInformation("通知 AutoOrganizer 失败：{Message}", ex.Message);
            return null;
        }
    }

    private ContentResult Json(object value, int status = StatusCodes.Status200OK) => new()
    {
        Content = JsonSerializer.Serialize(value, Web),
        ContentType = "application/json; charset=utf-8",
        StatusCode = status,
    };
}

/// <summary>夸克、PanSou、AutoOrganizer 通知共用的 HttpClient 名字。</summary>
public static class QuarkHttp
{
    public const string Name = "quark";
}
