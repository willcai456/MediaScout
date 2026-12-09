using System.Net.Http.Json;
using System.Text.Json.Serialization;
using FireFly.Core.Library;
using FireFly.Core.Models;
using FireFly.Jellyfin;

namespace FireFly.Standalone.Hosting;

/// <summary>
/// IMediaHost 的 Emby 实现，走 Emby 的 HTTP 接口（X-Emby-Token）。
/// "已在库"判断每页要查几十次，所以把库里的电影 / 剧集（TMDb ID、片名、年份）整份缓存在内存里，
/// 每分钟、以及通知 Emby 扫描后过一会儿各刷新一次。
/// </summary>
public sealed class EmbyMediaHost : IMediaHost, IDisposable
{
    private static readonly TimeSpan IndexInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan AfterScanDelay = TimeSpan.FromSeconds(45);

    private readonly HostSettingsStore _settings;
    private readonly HttpClient _http;
    private readonly ILogger<EmbyMediaHost> _logger;
    private readonly SemaphoreSlim _indexGate = new(1, 1);
    private readonly Timer _timer;
    private volatile Snapshot _snapshot = Snapshot.Empty;

    public EmbyMediaHost(HostSettingsStore settings, ILogger<EmbyMediaHost> logger)
    {
        _settings = settings;
        _logger = logger;
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _timer = new Timer(_ => _ = RefreshIndexAsync(CancellationToken.None), null, TimeSpan.Zero, IndexInterval);
    }

    /// <summary>最近一次连接 Emby 的结果，状态接口和设置页用。</summary>
    public EmbyState State => _snapshot.State;

    public LibraryPaths GetLibraryPaths()
    {
        var config = Plugin.Instance?.Configuration;
        var folders = _snapshot.Folders;
        if (folders.Count == 0 && Configured)
        {
            // 刚启动还没取到：入库时等一次
            RefreshIndexAsync(CancellationToken.None).GetAwaiter().GetResult();
            folders = _snapshot.Folders;
        }

        string? First(string type) => folders
            .Where(f => string.Equals(f.CollectionType, type, StringComparison.OrdinalIgnoreCase))
            .SelectMany(f => f.Locations ?? [])
            .FirstOrDefault();

        var movie = string.IsNullOrWhiteSpace(config?.MovieLibraryPath) ? First("movies") : FireFlyRuntime.ExpandHome(config!.MovieLibraryPath.Trim());
        var series = string.IsNullOrWhiteSpace(config?.SeriesLibraryPath) ? First("tvshows") : FireFlyRuntime.ExpandHome(config!.SeriesLibraryPath.Trim());
        return new LibraryPaths(movie, series);
    }

    /// <summary>所有媒体库目录，状态接口用。</summary>
    public IReadOnlyList<(string Library, string? Type, string Path)> AllLocations() =>
        _snapshot.Folders.SelectMany(f => (f.Locations ?? []).Select(p => (f.Name ?? string.Empty, f.CollectionType, p))).ToList();

    public void RequestRefresh()
    {
        if (!Configured)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                using var response = await SendAsync(HttpMethod.Post, "Library/Refresh", CancellationToken.None).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                _logger.LogInformation("已通知 Emby 扫描媒体库");
                await Task.Delay(AfterScanDelay).ConfigureAwait(false);
                await RefreshIndexAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "通知 Emby 扫描媒体库失败");
            }
        });
    }

    public string? FindItemId(MediaQuery query)
    {
        var items = _snapshot.Items;
        var type = query.Kind == MediaKind.Movie ? "Movie" : "Series";
        if (!string.IsNullOrEmpty(query.TmdbId) && _snapshot.ByTmdb.TryGetValue(type + ":" + query.TmdbId, out var id))
        {
            return id;
        }

        var title = Normalize(query.Title);
        var original = Normalize(query.OriginalTitle);
        return items.FirstOrDefault(i =>
            i.Type == type
            && (query.Year is null || i.ProductionYear is null || Math.Abs(i.ProductionYear.Value - query.Year.Value) <= 1)
            && (Normalize(i.Name) == title || (original.Length > 0 && Normalize(i.OriginalTitle) == original)))?.Id;
    }

    /// <summary>
    /// 这部片 / 剧在媒体库里的文件夹名（剧：剧的文件夹；电影：影片文件所在的文件夹）。
    /// 库里没有、或电影文件直接放在媒体库根目录时返回 null。
    /// </summary>
    public string? LibraryFolderName(MediaQuery query)
    {
        var id = FindItemId(query);
        var path = id is null ? null : _snapshot.Items.FirstOrDefault(i => i.Id == id)?.Path;
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        path = path.TrimEnd('/', '\\');
        var folder = query.Kind == MediaKind.Movie ? System.IO.Path.GetDirectoryName(path) : path;
        if (string.IsNullOrEmpty(folder))
        {
            return null;
        }

        var roots = _snapshot.Folders.SelectMany(f => f.Locations ?? []).Select(l => l.TrimEnd('/', '\\'));
        return roots.Contains(folder, StringComparer.OrdinalIgnoreCase) ? null : System.IO.Path.GetFileName(folder);
    }

    /// <summary>电影加入 Emby 媒体库的时间；库里没有（或还没连上 Emby）返回 null。</summary>
    public DateTimeOffset? MovieAddedAt(MediaQuery query)
    {
        var id = FindItemId(query with { Kind = MediaKind.Movie });
        return id is null ? null : _snapshot.Items.FirstOrDefault(i => i.Id == id)?.DateCreated;
    }

    /// <summary>剧集在 Emby 里的全部集；库里没有这部剧返回 null。连不上 Emby 时抛 HttpRequestException。</summary>
    public async Task<IReadOnlyList<FireFly.Core.Quark.EmbyEpisode>?> EpisodesAsync(MediaQuery query, CancellationToken ct)
    {
        var id = FindItemId(query with { Kind = MediaKind.Series });
        if (id is null || !Configured)
        {
            return null;
        }

        var page = await GetAsync<ItemsPage>(BaseUrl, _settings.Current.EmbyApiKey.Trim(),
            $"Items?ParentId={Uri.EscapeDataString(id)}&Recursive=true&IncludeItemTypes=Episode&Fields=DateCreated&EnableImages=false&EnableUserData=false", ct).ConfigureAwait(false);
        return (page?.Items ?? [])
            .Where(e => e.ParentIndexNumber is not null && e.IndexNumber is not null)
            .Select(e => new FireFly.Core.Quark.EmbyEpisode(e.ParentIndexNumber!.Value, e.IndexNumber!.Value, e.IndexNumberEnd, e.DateCreated))
            .ToList();
    }

    /// <summary>浏览器里打开 Emby 条目的地址；主机名由前端换成当前访问的主机（Emby 地址写 localhost 时）。</summary>
    public string? ItemUrl(string? itemId) =>
        itemId is null || !Configured
            ? null
            : $"{BaseUrl}/web/index.html#!/item?id={Uri.EscapeDataString(itemId)}&serverId={Uri.EscapeDataString(_snapshot.ServerId ?? string.Empty)}";

    /// <summary>设置页"测试连接"：用给定的地址和密钥（可能还没保存）请求一次。</summary>
    public async Task<EmbyState> TestAsync(string url, string apiKey, CancellationToken ct)
    {
        try
        {
            var info = await GetAsync<SystemInfo>(Trim(url), apiKey, "System/Info", ct).ConfigureAwait(false);
            var folders = await GetAsync<List<VirtualFolder>>(Trim(url), apiKey, "Library/VirtualFolders", ct).ConfigureAwait(false);
            return new EmbyState(true, null, info?.ServerName, info?.Version, folders?.Count ?? 0, DateTimeOffset.Now);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or UriFormatException)
        {
            return new EmbyState(false, Describe(ex), null, null, 0, DateTimeOffset.Now);
        }
    }

    /// <summary>wait = true：已有一次刷新在跑时等它结束后再刷一次（设置刚改过，要拿到新结果）；false：在跑就跳过。</summary>
    public async Task RefreshIndexAsync(CancellationToken ct, bool wait = false)
    {
        if (!Configured)
        {
            _snapshot = Snapshot.Empty with { State = new EmbyState(false, "还没填写 Emby 地址和 API 密钥", null, null, 0, DateTimeOffset.Now) };
            return;
        }

        if (!await _indexGate.WaitAsync(wait ? Timeout.Infinite : 0, ct).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            var url = BaseUrl;
            var key = _settings.Current.EmbyApiKey.Trim();
            var info = await GetAsync<SystemInfo>(url, key, "System/Info", ct).ConfigureAwait(false);
            var folders = await GetAsync<List<VirtualFolder>>(url, key, "Library/VirtualFolders", ct).ConfigureAwait(false) ?? [];
            var page = await GetAsync<ItemsPage>(url, key, "Items?Recursive=true&IncludeItemTypes=Movie,Series&Fields=ProviderIds,ProductionYear,OriginalTitle,DateCreated,Path&EnableImages=false&EnableUserData=false", ct).ConfigureAwait(false);
            var items = page?.Items ?? [];
            var byTmdb = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                var tmdb = item.ProviderIds?.FirstOrDefault(p => string.Equals(p.Key, "Tmdb", StringComparison.OrdinalIgnoreCase)).Value;
                if (!string.IsNullOrEmpty(tmdb) && item.Id is not null)
                {
                    byTmdb.TryAdd(item.Type + ":" + tmdb, item.Id);
                }
            }

            _snapshot = new Snapshot(folders, items, byTmdb, info?.Id, new EmbyState(true, null, info?.ServerName, info?.Version, folders.Count, DateTimeOffset.Now));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or UriFormatException)
        {
            // 连不上时保留上一份索引，只更新状态
            _snapshot = _snapshot with { State = new EmbyState(false, Describe(ex), null, null, _snapshot.Folders.Count, DateTimeOffset.Now) };
            _logger.LogDebug(ex, "读取 Emby 媒体库失败");
        }
        finally
        {
            _indexGate.Release();
        }
    }

    public void Dispose()
    {
        _timer.Dispose();
        _http.Dispose();
    }

    private bool Configured => !string.IsNullOrWhiteSpace(_settings.Current.EmbyUrl) && !string.IsNullOrWhiteSpace(_settings.Current.EmbyApiKey);

    private string BaseUrl => Trim(_settings.Current.EmbyUrl);

    private static string Trim(string url)
    {
        url = url.Trim().TrimEnd('/');
        if (url.EndsWith("/emby", StringComparison.OrdinalIgnoreCase))
        {
            url = url[..^5];
        }

        return url.Contains("://", StringComparison.Ordinal) ? url : "http://" + url;
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, CancellationToken ct)
    {
        var request = new HttpRequestMessage(method, $"{BaseUrl}/emby/{path}");
        request.Headers.Add("X-Emby-Token", _settings.Current.EmbyApiKey.Trim());
        return _http.SendAsync(request, ct);
    }

    private async Task<T?> GetAsync<T>(string baseUrl, string apiKey, string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/emby/{path}");
        request.Headers.Add("X-Emby-Token", apiKey);
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
        {
            throw new HttpRequestException("API 密钥无效（Emby 拒绝了请求）", null, response.StatusCode);
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(ct).ConfigureAwait(false);
    }

    private static string Describe(Exception ex) => ex switch
    {
        TaskCanceledException => "连接 Emby 超时",
        HttpRequestException { StatusCode: null } => "连不上 Emby：" + ex.Message,
        HttpRequestException h => h.Message.StartsWith("API", StringComparison.Ordinal) ? h.Message : $"Emby 返回错误 {(int)h.StatusCode!}",
        UriFormatException => "Emby 地址格式不对",
        _ => "Emby 返回的内容无法识别",
    };

    private static string Normalize(string? s) =>
        string.IsNullOrWhiteSpace(s) ? string.Empty : new string(s.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

    private sealed record Snapshot(IReadOnlyList<VirtualFolder> Folders, IReadOnlyList<EmbyItem> Items, IReadOnlyDictionary<string, string> ByTmdb, string? ServerId, EmbyState State)
    {
        public static readonly Snapshot Empty = new([], [], new Dictionary<string, string>(), null, new EmbyState(false, "正在连接 Emby…", null, null, 0, DateTimeOffset.Now));
    }

    private sealed class SystemInfo
    {
        public string? Id { get; set; }

        public string? ServerName { get; set; }

        public string? Version { get; set; }
    }

    public sealed class VirtualFolder
    {
        public string? Name { get; set; }

        public string? CollectionType { get; set; }

        public List<string>? Locations { get; set; }
    }

    private sealed class ItemsPage
    {
        public List<EmbyItem>? Items { get; set; }
    }

    private sealed class EmbyItem
    {
        public string? Id { get; set; }

        public string? Name { get; set; }

        public string? OriginalTitle { get; set; }

        public string? Type { get; set; }

        public int? ProductionYear { get; set; }

        public DateTimeOffset? DateCreated { get; set; }

        public string? Path { get; set; }

        public int? ParentIndexNumber { get; set; }

        public int? IndexNumber { get; set; }

        public int? IndexNumberEnd { get; set; }

        [JsonPropertyName("ProviderIds")]
        public Dictionary<string, string>? ProviderIds { get; set; }
    }
}

public sealed record EmbyState(bool Ok, string? Error, string? ServerName, string? Version, int LibraryCount, DateTimeOffset CheckedAt);
