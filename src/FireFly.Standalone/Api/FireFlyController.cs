using System.Text.Json;
using FireFly.Core;
using FireFly.Core.Metadata;
using FireFly.Core.Models;
using FireFly.Core.Parsing;
using FireFly.Core.Sources;
using FireFly.Core.Storage;
using FireFly.Jellyfin;
using FireFly.Standalone.Hosting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace FireFly.Standalone.Api;

// 独立版的主接口：由插件的 FireFlyController 改写而来，路由和返回格式不变，前端可以原样复用。
// 和插件版的差别：媒体库换成 Emby（EmbyMediaHost），去掉了只有 Jellyfin 详情页才会传的 itemId，
// 前端脚本和样式由 Program.cs 直接提供。

/// <summary>
/// Stage：preferred 先返回优选结果，fallback 追加降级结果；不传则一次做完。
/// Category：按哪种资源类型搜（movie / tv / anime / variety / documentary）；不传时按 TMDb 类型自动判断。
/// </summary>
public sealed record SearchRequest(string? ItemId, string? Title, string? OriginalTitle, int? Year, MediaKind? Kind, int? Season, string? TmdbId, bool Refresh, SearchStage? Stage = null, string? Category = null);

/// <summary>提交下载只带版本 ID（InfoHash），完整版本和磁力由服务端从搜索缓存里找回。</summary>
public sealed record SubmitRequest(MediaQuery Query, string ReleaseId);


[ApiController]
[Route("FireFly")]
public sealed class FireFlyController : ControllerBase
{
    private const string Elevated = "RequiresElevation";
    private readonly FireFlyRuntime _runtime;
    private readonly EmbyMediaHost _emby;

    public FireFlyController(FireFlyRuntime runtime, EmbyMediaHost emby)
    {
        _runtime = runtime;
        _emby = emby;
    }

    private static readonly JsonSerializerOptions ApiJsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// 前端统一按 camelCase 读取字段；Jellyfin 默认的 MVC JSON 配置会保留 PascalCase，
    /// 所以 FireFly 的接口自己序列化，避免 TMDb 卡片、发布版本和下载任务出现 undefined。
    /// </summary>
    private IActionResult ApiJson(object? value, int statusCode = StatusCodes.Status200OK) => new ContentResult
    {
        Content = JsonSerializer.Serialize(value, ApiJsonOptions),
        ContentType = "application/json; charset=utf-8",
        StatusCode = statusCode,
    };

    /// <summary>
    /// TMDb 图片经插件取并缓存到本地。&lt;img&gt; 请求带不上 Jellyfin 的登录头，所以不要求登录；
    /// 只接受 TMDb 的尺寸和文件名，取的也只是配置的图片地址，不能被当成任意转发。
    /// </summary>
    [HttpGet("image/{size}/{file}")]
    [AllowAnonymous]
    public async Task<IActionResult> Image(string size, string file, CancellationToken ct)
    {
        try
        {
            var image = await _runtime.Tmdb.GetImageAsync(size, file, ct).ConfigureAwait(false);
            if (image is null)
            {
                return NotFound();
            }

            // 同一路径的图片不会变，让浏览器长期缓存
            Response.Headers.CacheControl = "public, max-age=2592000, immutable";
            return File(image.Value.Data, image.Value.ContentType);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return StatusCode(StatusCodes.Status502BadGateway);
        }
    }

    /// <summary>清空 TMDb 元数据和图片缓存。</summary>
    [HttpDelete("cache")]
    [Authorize(Policy = Elevated)]
    public IActionResult ClearCache()
    {
        _runtime.MetadataCache.Clear();
        _runtime.ImageCache.Clear();
        return ApiJson(new { metadataCacheBytes = 0, imageCacheBytes = 0 });
    }

    /// <summary>前端界面用的设置：界面文字跟随 TMDb 语言。</summary>
    [HttpGet("ui")]
    [Authorize(Policy = Elevated)]
    public IActionResult Ui() => ApiJson(new { language = _runtime.TmdbLanguage });

    [HttpGet("status")]
    [Authorize(Policy = Elevated)]
    public IActionResult Status()
    {
        var paths = _runtime.Host.GetLibraryPaths();
        var dir = _runtime.DownloadDir;
        return ApiJson(new
        {
            version = typeof(FireFlyController).Assembly.GetName().Version?.ToString(),
            downloadDir = dir,
            downloadDirExists = Directory.Exists(dir),
            movieRoot = paths.MovieRoot,
            seriesRoot = paths.SeriesRoot,
            sameVolumeMovie = SameVolume(dir, paths.MovieRoot),
            sameVolumeSeries = SameVolume(dir, paths.SeriesRoot),
            tmdbConfigured = _runtime.Tmdb.Configured,
            rulesVersion = _runtime.Rules.Version,
            rulesOverride = _runtime.Rules.HasOverride,
            rulesWarnings = _runtime.Rules.Warnings,
            sourceCount = _runtime.SourceCount,
            metadataCacheBytes = _runtime.MetadataCache.SizeBytes(),
            imageCacheBytes = _runtime.ImageCache.SizeBytes(),
            tmdbApiBases = _runtime.Rules.Tmdb.ApiBases,
            tmdbImageBases = _runtime.Rules.Tmdb.ImageBases,
            dataDir = _runtime.DataDir,
            libraries = _emby.AllLocations().Select(l => new { l.Library, l.Type, l.Path }),
            emby = _emby.State,
        });
    }

    /// <summary>榜单页的筛选行。类型来自 TMDb（按配置语言），其余来自规则文件。</summary>
    [HttpGet("discover/filters")]
    [Authorize(Policy = Elevated)]
    public async Task<IActionResult> DiscoverFilters([FromQuery] string? category, CancellationToken ct)
    {
        if (!_runtime.Tmdb.Configured)
        {
            return ApiJson(new { configured = false, rows = Array.Empty<object>() });
        }

        var rule = _runtime.Rules.Discover;
        var cat = DiscoverPlanner.Category(rule, category);
        try
        {
            var genres = await _runtime.Tmdb.GenresAsync(cat.Kind, ct).ConfigureAwait(false);
            return ApiJson(new
            {
                configured = true,
                category = cat.Key,
                genres = genres.ToDictionary(g => g.Value, g => g.Label),
                rows = DiscoverPlanner.Rows(rule, cat, genres, DateTime.Now.Year),
            });
        }
        catch (HttpRequestException ex)
        {
            return TmdbFailed(ex);
        }
    }

    /// <summary>榜单：按筛选项调用 TMDb /discover，一页 20 条。</summary>
    [HttpGet("discover")]
    [Authorize(Policy = Elevated)]
    public async Task<IActionResult> Discover([FromQuery] DiscoverSelection selection, CancellationToken ct)
    {
        if (!_runtime.Tmdb.Configured)
        {
            return ApiJson(new { configured = false, items = Array.Empty<object>() });
        }

        var plan = DiscoverPlanner.Plan(_runtime.Rules.Discover, selection, DateOnly.FromDateTime(DateTime.Now));
        try
        {
            var page = await _runtime.Tmdb.DiscoverAsync(plan, ct).ConfigureAwait(false);
            return ApiJson(new
            {
                configured = true,
                category = plan.Category.Key,
                page = page.Page,
                totalPages = page.TotalPages,
                totalResults = page.TotalResults,
                items = page.Items.Select(i => new
                {
                    i.TmdbId,
                    kind = i.Kind,
                    i.Title,
                    i.OriginalTitle,
                    i.Year,
                    i.Overview,
                    i.PosterUrl,
                    i.Rating,
                    i.GenreIds,
                    inLibrary = InLibrary(i.Kind, i.TmdbId, i.Title, i.Year),
                }),
            });
        }
        catch (HttpRequestException ex)
        {
            return TmdbFailed(ex);
        }
    }

    /// <summary>榜单页右上角的搜索：按片名搜 TMDb 电影和剧集。</summary>
    [HttpGet("discover/search")]
    [Authorize(Policy = Elevated)]
    public async Task<IActionResult> SearchTitles([FromQuery] string? q, [FromQuery] int page = 1, CancellationToken ct = default)
    {
        if (!_runtime.Tmdb.Configured)
        {
            return ApiJson(new { configured = false, items = Array.Empty<object>() });
        }

        if (string.IsNullOrWhiteSpace(q))
        {
            return ApiJson(new { configured = true, page = 1, totalPages = 0, totalResults = 0, items = Array.Empty<object>() });
        }

        try
        {
            var result = await _runtime.Tmdb.SearchAsync(q, page, ct).ConfigureAwait(false);
            return ApiJson(new
            {
                configured = true,
                page = result.Page,
                totalPages = result.TotalPages,
                totalResults = result.TotalResults,
                items = result.Items.Select(i => new
                {
                    i.TmdbId,
                    kind = i.Kind,
                    i.Title,
                    i.OriginalTitle,
                    i.Year,
                    i.Overview,
                    i.PosterUrl,
                    i.Rating,
                    i.GenreIds,
                    inLibrary = InLibrary(i.Kind, i.TmdbId, i.Title, i.Year),
                }),
            });
        }
        catch (HttpRequestException ex)
        {
            return TmdbFailed(ex);
        }
    }

    /// <summary>配置页的 TMDb 自检：接口入口和图片域名是否可达。</summary>
    [HttpGet("selfcheck/tmdb")]
    [Authorize(Policy = Elevated)]
    public async Task<IActionResult> CheckTmdb(CancellationToken ct) =>
        ApiJson(await _runtime.Tmdb.CheckAsync(ct).ConfigureAwait(false));

    /// <summary>资源详情页。kind = movie | tv。</summary>
    [HttpGet("detail/{kind}/{tmdbId}")]
    [Authorize(Policy = Elevated)]
    public async Task<IActionResult> Detail(string kind, string tmdbId, CancellationToken ct)
    {
        if (!_runtime.Tmdb.Configured)
        {
            return ApiJson(new { error = "请先在 设置 里填写 TMDb API Key" }, StatusCodes.Status400BadRequest);
        }

        var mediaKind = ParseKind(kind);
        try
        {
            var detail = await _runtime.Tmdb.FullDetailAsync(mediaKind, tmdbId, _runtime.Rules.Discover.WatchRegions, ct).ConfigureAwait(false);
            if (detail is null)
            {
                return ApiJson(new { error = "TMDb 没有这个条目" }, StatusCodes.Status404NotFound);
            }

            // 同类推荐单独返回，带上"已在库"和类型名，卡片和榜单一个样
            IReadOnlyList<FireFly.Core.Rules.FilterOption> genres;
            try
            {
                genres = await _runtime.Tmdb.GenresAsync(mediaKind, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException)
            {
                genres = Array.Empty<FireFly.Core.Rules.FilterOption>();
            }

            var libraryItemId = LibraryItemId(mediaKind, detail.TmdbId, detail.Title, detail.Year);
            return ApiJson(new
            {
                detail = detail with { Recommendations = null },
                recommendations = (detail.Recommendations ?? Array.Empty<TmdbItem>()).Select(i => new
                {
                    i.TmdbId,
                    kind = i.Kind,
                    i.Title,
                    i.OriginalTitle,
                    i.Year,
                    i.PosterUrl,
                    i.Rating,
                    i.GenreIds,
                    inLibrary = InLibrary(i.Kind, i.TmdbId, i.Title, i.Year),
                }),
                genres = genres.ToDictionary(g => g.Value, g => g.Label),
                libraryItemId,
                libraryItemUrl = _emby.ItemUrl(libraryItemId),
                inLibrary = libraryItemId is not null,
                favorite = _runtime.Favorites.Contains(mediaKind, detail.TmdbId),
                showTrailers = _runtime.ShowTrailers,
                language = _runtime.TmdbLanguage,
            });
        }
        catch (HttpRequestException ex)
        {
            return ex.StatusCode == System.Net.HttpStatusCode.NotFound
                ? ApiJson(new { error = "TMDb 没有这个条目" }, StatusCodes.Status404NotFound)
                : TmdbFailed(ex);
        }
    }

    /// <summary>季卡片底部的"最近一集"。</summary>
    [HttpGet("detail/tv/{tmdbId}/season/{season:int}")]
    [Authorize(Policy = Elevated)]
    public async Task<IActionResult> SeasonLatest(string tmdbId, int season, CancellationToken ct)
    {
        if (!_runtime.Tmdb.Configured)
        {
            return ApiJson(new { error = "未配置 TMDb API Key" }, StatusCodes.Status400BadRequest);
        }

        try
        {
            return ApiJson(new { episode = await _runtime.Tmdb.SeasonLatestEpisodeAsync(tmdbId, season, ct).ConfigureAwait(false) });
        }
        catch (HttpRequestException ex)
        {
            return TmdbFailed(ex);
        }
    }

    /// <summary>
    /// 收藏列表。收藏时存的片名和海报是当时的 TMDb 语言；列表按当前语言重新取（TMDb 有缓存），
    /// 取不到时用收藏时存的。
    /// </summary>
    [HttpGet("favorites")]
    [Authorize(Policy = Elevated)]
    public async Task<IActionResult> FavoriteList(CancellationToken ct)
    {
        var favorites = _runtime.Favorites.List();
        // 首次切换语言时缓存是空的，同时向 TMDb 发的请求限制在几个以内
        using var gate = new SemaphoreSlim(FavoriteLookupConcurrency);
        var current = await Task.WhenAll(favorites.Select(async f =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await CurrentLanguageAsync(f, ct).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);
        return ApiJson(favorites.Select((f, i) => new
        {
            f.TmdbId,
            kind = f.Kind,
            title = current[i]?.Title ?? f.Title,
            originalTitle = current[i]?.OriginalTitle ?? f.OriginalTitle,
            f.Year,
            posterUrl = current[i]?.PosterUrl ?? f.PosterUrl,
            rating = current[i]?.Rating ?? f.Rating,
            f.AddedAt,
            inLibrary = InLibrary(f.Kind, f.TmdbId, f.Title, f.Year),
        }));
    }

    private const int FavoriteLookupConcurrency = 6;

    private async Task<TmdbItem?> CurrentLanguageAsync(FavoriteItem favorite, CancellationToken ct)
    {
        if (!_runtime.Tmdb.Configured)
        {
            return null;
        }

        try
        {
            return await _runtime.Tmdb.DetailAsync(favorite.Kind, favorite.TmdbId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    [HttpPost("favorites")]
    [Authorize(Policy = Elevated)]
    public IActionResult AddFavorite([FromBody] FavoriteItem item)
    {
        try
        {
            _runtime.Favorites.Add(item);
            return ApiJson(new { favorite = true });
        }
        catch (InvalidOperationException ex)
        {
            return ApiJson(new { error = ex.Message }, StatusCodes.Status400BadRequest);
        }
    }

    [HttpDelete("favorites/{kind}/{tmdbId}")]
    [Authorize(Policy = Elevated)]
    public IActionResult RemoveFavorite(string kind, string tmdbId)
    {
        _runtime.Favorites.Remove(ParseKind(kind), tmdbId);
        return ApiJson(new { favorite = false });
    }

    /// <summary>剧集的季数（发现页选季用）。</summary>
    [HttpGet("seasons")]
    [Authorize(Policy = Elevated)]
    public async Task<IActionResult> Seasons([FromQuery] string? itemId, [FromQuery] string? tmdbId, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(tmdbId) && _runtime.Tmdb.Configured)
        {
            var detail = await _runtime.Tmdb.DetailAsync(MediaKind.Series, tmdbId, ct).ConfigureAwait(false);
            var count = Math.Max(1, detail?.SeasonCount ?? 1);
            return ApiJson(new { seasons = Enumerable.Range(1, count) });
        }

        return ApiJson(new { seasons = new[] { 1 } });
    }

    [HttpPost("search")]
    [Authorize(Policy = Elevated)]
    public async Task<IActionResult> Search([FromBody] SearchRequest request, CancellationToken ct)
    {
        var query = ResolveQuery(request);
        if (query is null || string.IsNullOrWhiteSpace(query.Title))
        {
            return ApiJson(new { error = "无法识别要搜索的影片" }, StatusCodes.Status400BadRequest);
        }

        query = await WithTmdbNamesAsync(_runtime, query, request.Category, ct).ConfigureAwait(false);
        var result = await _runtime.Search.SearchAsync(query, request.Refresh, request.Stage ?? SearchStage.Full, ct).ConfigureAwait(false);
        var categories = _runtime.Rules.Discover.Categories;

        // 只下发干净名称和画质信息：不下发原始发布名、磁力、发布站、搜索词和出错的源地址，
        // 避免上游站点被识别、也避免绕过插件直接去资源站搜索
        return ApiJson(new
        {
            query = result.Query,
            releases = result.Releases.Select(r => new
            {
                id = r.InfoHash,
                displayName = ReleaseDisplay.Name(result.Query, r),
                coverage = result.Query.Kind == MediaKind.Series ? ReleaseDisplay.Coverage(r, _runtime.Rules, result.Query.SeasonEpisodes) : null,
                r.SizeBytes,
                r.CreatedAt,
                fileCount = r.Files.Count,
                preferred = r.KeywordRank is not null,
                demoted = SearchService.Demotion(r) > 0,
                traits = new { r.Traits.Resolution, r.Traits.Codec, r.Traits.Hdr, r.Traits.MediaSource, r.Traits.Audio, r.Traits.Subtitles },
            }),
            sourceErrors = result.Errors.Count,
            fromCache = result.FromCache,
            needsFallback = result.NeedsFallback,

            // 只给类型和数量，不给站点名和关键词
            plan = result.Plan is { } plan
                ? new
                {
                    plan.Category,
                    categoryLabel = categories.FirstOrDefault(c => c.Key == plan.Category)?.Label ?? plan.Category,
                    plan.Sources,
                    plan.Keywords,
                    plan.NoSiteForCategory,
                }
                : null,
            categories = categories.Select(c => new { c.Key, c.Label }),
        });
    }

    [HttpPost("tasks")]
    [Authorize(Policy = Elevated)]
    public async Task<IActionResult> Submit([FromBody] SubmitRequest request, CancellationToken ct)
    {
        var release = string.IsNullOrWhiteSpace(request.ReleaseId) ? null : _runtime.Search.FindRelease(request.ReleaseId);
        if (release is null)
        {
            return ApiJson(new { error = "这个版本的信息已过期，请点刷新重新搜索后再下载" }, StatusCodes.Status410Gone);
        }

        try
        {
            // 服务端重新补 TMDb 名字和 Emby 里已有的文件夹名：下载完移交整理目录时用来起名
            var query = await WithTmdbNamesAsync(_runtime, request.Query with { LibraryFolder = null }, request.Query.Category, ct).ConfigureAwait(false);
            query = query with { LibraryFolder = _emby.LibraryFolderName(query) };
            var task = await _runtime.App.SubmitAsync(query, release, ct).ConfigureAwait(false);
            return ApiJson(new { task = TaskView(task) });
        }
        catch (InvalidOperationException ex)
        {
            return ApiJson(new { error = ex.Message }, StatusCodes.Status400BadRequest);
        }
        catch (FireFly.Core.Downloads.DownloaderException ex)
        {
            return ApiJson(new { error = ex.Message }, StatusCodes.Status502BadGateway);
        }
    }

    [HttpGet("tasks")]
    [Authorize(Policy = Elevated)]
    public IActionResult Tasks() => ApiJson(_runtime.App.ListTasks().Select(TaskView));

    /// <summary>任务列表同样只给干净名称，不带原始发布名和磁力。</summary>
    internal static object TaskView(DownloadTask t) => new
    {
        t.Id,
        t.Query,
        state = t.State,
        displayName = t.Release.DisplayName ?? ReleaseDisplay.Name(t.Query, t.Release),
        t.SubmittedAt,
        t.UpdatedAt,
        t.BytesDone,
        t.BytesTotal,
        t.SpeedBps,
        t.Message,
        downloader = t.Downloader == FireFly.Core.Downloads.Downloaders.Quark ? t.Downloader : FireFly.Core.Downloads.Downloaders.Normalize(t.Downloader),
    };

    [HttpPost("tasks/{id}/dismiss")]
    [Authorize(Policy = Elevated)]
    public IActionResult Dismiss(string id, [FromQuery] bool cancel = false)
    {
        try
        {
            return _runtime.App.Dismiss(id, cancel) ? Ok() : NotFound();
        }
        catch (FireFly.Core.Downloads.DownloaderException ex)
        {
            return ApiJson(new { error = "没能取消：" + ex.Message }, StatusCodes.Status502BadGateway);
        }
    }

    /// <summary>
    /// 有 TMDb ID 时补上原名和中文别名，供资源搜索换名重试，并按 TMDb 类型判断资源类型；TMDb 不可用时照常用已有片名搜索。
    /// 前端指定了类型（用户在面板里切换）时用指定的。
    /// </summary>
    internal static async Task<MediaQuery> WithTmdbNamesAsync(FireFlyRuntime runtime, MediaQuery query, string? category, CancellationToken ct)
    {
        if (MediaCategories.IsKnown(category))
        {
            query = query with { Category = category };
        }

        if (string.IsNullOrWhiteSpace(query.TmdbId) || !runtime.Tmdb.Configured)
        {
            return query;
        }

        try
        {
            var names = await runtime.Tmdb.NamesAsync(query.Kind, query.TmdbId, ct).ConfigureAwait(false);
            return query with
            {
                OriginalTitle = query.OriginalTitle ?? Different(names.OriginalTitle, query.Title),
                AlternateTitles = names.AlternateTitles,
                SeasonEpisodes = query.Kind == MediaKind.Series && names.SeasonEpisodes?.TryGetValue(query.Season ?? 1, out var count) == true ? count : null,
                Category = query.Category ?? MediaCategories.Of(query.Kind, names.Genres),
                OriginalLanguage = query.OriginalLanguage ?? names.OriginalLanguage,
                EnglishTitle = query.EnglishTitle ?? names.EnglishTitle,
                Kids = query.Kids ?? (names.Genres.Contains(10751) || (query.Kind == MediaKind.Series && names.Genres.Contains(10762))),
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return query;
        }
    }

    private bool InLibrary(MediaKind kind, string tmdbId, string title, int? year) =>
        LibraryItemId(kind, tmdbId, title, year) is not null;

    private string? LibraryItemId(MediaKind kind, string tmdbId, string title, int? year) =>
        _runtime.Host.FindItemId(new MediaQuery { Kind = kind, Title = title, Year = year, TmdbId = tmdbId });

    private static MediaKind ParseKind(string kind) =>
        kind is "tv" or "Series" or "series" ? MediaKind.Series : MediaKind.Movie;

    private IActionResult TmdbFailed(HttpRequestException ex) =>
        ApiJson(new { error = "TMDb 请求失败：" + ex.Message }, StatusCodes.Status502BadGateway);

    /// <summary>独立版只有发现页，直接给片名年份（itemId 是 Jellyfin 详情页才有的，这里忽略）。</summary>
    internal static MediaQuery ResolveQuery(SearchRequest r) => new()
    {
        Kind = r.Kind ?? MediaKind.Movie,
        Title = r.Title?.Trim() ?? string.Empty,
        OriginalTitle = Different(r.OriginalTitle, r.Title),
        Year = r.Year,
        Season = (r.Kind ?? MediaKind.Movie) == MediaKind.Series ? r.Season ?? 1 : null,
        TmdbId = r.TmdbId,
    };

    private static string? Different(string? a, string? b) =>
        string.IsNullOrWhiteSpace(a) || string.Equals(a.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase) ? null : a.Trim();

    /// <summary>粗略判断两个目录是否在同一磁盘（macOS 外接盘都挂在 /Volumes 下）。</summary>
    private static bool? SameVolume(string a, string? b)
    {
        if (string.IsNullOrEmpty(b))
        {
            return null;
        }

        static string Root(string p)
        {
            var full = Path.GetFullPath(p);
            var parts = full.Split('/', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length >= 2 && parts[0] == "Volumes" ? "/Volumes/" + parts[1] : "/";
        }

        return Root(a) == Root(b);
    }
}
