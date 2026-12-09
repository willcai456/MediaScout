using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using FireFly.Jellyfin;
using FireFly.Jellyfin.Configuration;
using FireFly.Standalone.Hosting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace FireFly.Standalone.Api;

public sealed record LoginRequest(string? Password);

public sealed record PasswordRequest(string? Password);

/// <summary>EmbyApiKey 为 null 表示不改（页面上不回显已保存的密钥）。</summary>
public sealed record HostSettingsRequest(string? EmbyUrl, string? EmbyApiKey, int? Port, string? EmbyWebUrl = null, string? LibraryManagerUrl = null, string? HandoffDir = null, string? AutoOrganizerUrl = null, string? Downloader = null, string? QBittorrentUrl = null, string? QuarkCookie = null, bool? QuarkCleanupAfterEmby = null);

public sealed record QBittorrentTestRequest(string? Url);

/// <summary>Cookie 为空时测试已保存的那个。</summary>
public sealed record QuarkTestRequest(string? Cookie);

public sealed record EmbyTestRequest(string? EmbyUrl, string? EmbyApiKey);

/// <summary>独立版特有的接口：登录、插件配置的读写（替代 Jellyfin 的插件配置接口）、Emby 连接和网页访问设置。</summary>
[ApiController]
[Route("FireFly/host")]
public sealed class HostController : ControllerBase
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>插件配置保持 PascalCase，和 Jellyfin 的插件配置接口一致，配置页脚本原样可用。</summary>
    private static readonly JsonSerializerOptions Pascal = new();

    private readonly HostSettingsStore _settings;
    private readonly EmbyMediaHost _emby;
    private readonly LoginThrottle _throttle;
    private readonly FireFlyRuntime _runtime;
    private readonly PanSouService _panSou;
    private readonly IHttpClientFactory _http;

    public HostController(HostSettingsStore settings, EmbyMediaHost emby, LoginThrottle throttle, FireFlyRuntime runtime, PanSouService panSou, IHttpClientFactory http)
    {
        _settings = settings;
        _emby = emby;
        _throttle = throttle;
        _runtime = runtime;
        _panSou = panSou;
        _http = http;
    }

    [HttpGet("session")]
    [AllowAnonymous]
    public IActionResult Session() => Json(new
    {
        local = Access.IsLocal(HttpContext),
        hasPassword = _settings.Current.HasPassword,
        signedIn = Access.IsSignedIn(HttpContext, _settings.Current),
    });

    [HttpPost("login")]
    [AllowAnonymous]
    public async Task<IActionResult> Login([FromBody] LoginRequest request)
    {
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "?";
        if (_throttle.Blocked(ip))
        {
            return Json(new { error = "密码错误次数太多，请 15 分钟后再试" }, StatusCodes.Status429TooManyRequests);
        }

        var settings = _settings.Current;
        if (!settings.HasPassword)
        {
            return Json(new { error = "还没有设置访问密码，请先在这台 Mac 上打开 FireFly 设置密码" }, StatusCodes.Status403Forbidden);
        }

        if (!settings.CheckPassword(request.Password))
        {
            _throttle.Fail(ip);
            await Task.Delay(800).ConfigureAwait(false);
            return Json(new { error = "密码不对" }, StatusCodes.Status401Unauthorized);
        }

        _throttle.Succeed(ip);
        await Access.SignInAsync(HttpContext, settings).ConfigureAwait(false);
        return Json(new { ok = true });
    }

    [HttpPost("logout")]
    [AllowAnonymous]
    public async Task<IActionResult> Logout()
    {
        await HttpContext.SignOutAsync(Access.Scheme).ConfigureAwait(false);
        return Json(new { ok = true });
    }

    [HttpGet("config")]
    [Authorize(Policy = Access.Policy)]
    public IActionResult GetConfig() => Content(JsonSerializer.Serialize(Plugin.Instance!.Configuration, Pascal), "application/json; charset=utf-8");

    [HttpPost("config")]
    [Authorize(Policy = Access.Policy)]
    public IActionResult SaveConfig([FromBody] JsonElement body)
    {
        PluginConfiguration? config;
        try
        {
            config = body.Deserialize<PluginConfiguration>(Pascal);
        }
        catch (JsonException ex)
        {
            return Json(new { error = "配置格式不对：" + ex.Message }, StatusCodes.Status400BadRequest);
        }

        if (config is null)
        {
            return Json(new { error = "配置为空" }, StatusCodes.Status400BadRequest);
        }

        Plugin.Instance!.UpdateConfiguration(config);
        return Json(new { ok = true });
    }

    /// <summary>首页的入口地址（{host} 由前端换成当前主机名）。</summary>
    [HttpGet("links")]
    [Authorize(Policy = Access.Policy)]
    public IActionResult Links() => Json(new { emby = _settings.Current.EmbyWebUrl, libraryManager = _settings.Current.LibraryManagerUrl });

    [HttpGet("settings")]
    [Authorize(Policy = Access.Policy)]
    public IActionResult GetSettings()
    {
        var s = _settings.Current;
        return Json(new
        {
            embyUrl = s.EmbyUrl,
            embyApiKeySet = !string.IsNullOrWhiteSpace(s.EmbyApiKey),
            embyWebUrl = s.EmbyWebUrl,
            libraryManagerUrl = s.LibraryManagerUrl,
            handoffDir = s.HandoffDir,
            autoOrganizerUrl = s.AutoOrganizerUrl,
            downloader = FireFly.Core.Downloads.Downloaders.Normalize(s.Downloader),
            qbittorrentUrl = s.QBittorrentUrl,
            quarkCookieSet = !string.IsNullOrWhiteSpace(s.QuarkCookie),
            quarkCleanupAfterEmby = s.QuarkCleanupAfterEmby,
            panSou = new { running = _panSou.Url is not null, status = _panSou.Status },
            downloadDir = _runtime.DownloadDir,
            port = s.Port,
            runningPort = HttpContext.Connection.LocalPort,
            hasPassword = s.HasPassword,
            local = Access.IsLocal(HttpContext),
            emby = _emby.State,
            addresses = LanAddresses().Select(a => $"http://{a}:{HttpContext.Connection.LocalPort}/"),
            dataDir = Plugin.Instance!.DataFolderPath,
            version = typeof(HostController).Assembly.GetName().Version?.ToString(),
        });
    }

    [HttpPost("settings")]
    [Authorize(Policy = Access.Policy)]
    public async Task<IActionResult> SaveSettings([FromBody] HostSettingsRequest request)
    {
        if (request.Port is int port && (port < 1024 || port > 65535))
        {
            return Json(new { error = "端口要在 1024 到 65535 之间" }, StatusCodes.Status400BadRequest);
        }

        string? aoUrl = null;
        if (request.AutoOrganizerUrl is not null)
        {
            aoUrl = string.IsNullOrWhiteSpace(request.AutoOrganizerUrl) ? HostSettings.DefaultAutoOrganizerUrl : request.AutoOrganizerUrl.Trim();
            if (!Uri.TryCreate(aoUrl, UriKind.Absolute, out var ao) || (ao.Scheme != Uri.UriSchemeHttp && ao.Scheme != Uri.UriSchemeHttps))
            {
                return Json(new { error = "AutoOrganizer 地址要以 http:// 开头，例如 http://127.0.0.1:8080/" }, StatusCodes.Status400BadRequest);
            }
        }

        string? qbUrl = null;
        if (request.QBittorrentUrl is not null)
        {
            qbUrl = string.IsNullOrWhiteSpace(request.QBittorrentUrl) ? FireFly.Core.Downloads.QBittorrentDownloader.DefaultUrl : request.QBittorrentUrl.Trim();
            if (!IsHttpUrl(qbUrl))
            {
                return Json(new { error = "qBittorrent 地址要以 http:// 开头，例如 http://127.0.0.1:8081/" }, StatusCodes.Status400BadRequest);
            }
        }

        string? handoff = null;
        if (request.HandoffDir is not null)
        {
            var error = CheckHandoffDir(request.HandoffDir, out handoff);
            if (error is not null)
            {
                return Json(new { error }, StatusCodes.Status400BadRequest);
            }
        }

        _settings.Update(s =>
        {
            if (request.EmbyUrl is not null)
            {
                s.EmbyUrl = request.EmbyUrl.Trim();
            }

            if (request.EmbyApiKey is not null)
            {
                s.EmbyApiKey = request.EmbyApiKey.Trim();
            }

            // 留空 = 恢复默认地址
            if (request.EmbyWebUrl is not null)
            {
                s.EmbyWebUrl = string.IsNullOrWhiteSpace(request.EmbyWebUrl) ? HostSettings.DefaultEmbyWebUrl : request.EmbyWebUrl.Trim();
            }

            if (request.LibraryManagerUrl is not null)
            {
                s.LibraryManagerUrl = string.IsNullOrWhiteSpace(request.LibraryManagerUrl) ? HostSettings.DefaultLibraryManagerUrl : request.LibraryManagerUrl.Trim();
            }

            if (request.Port is int p)
            {
                s.Port = p;
            }

            if (aoUrl is not null)
            {
                s.AutoOrganizerUrl = aoUrl;
            }

            if (request.Downloader is not null)
            {
                s.Downloader = FireFly.Core.Downloads.Downloaders.Normalize(request.Downloader);
            }

            if (qbUrl is not null)
            {
                s.QBittorrentUrl = qbUrl;
            }

            // null = 不改；空 = 清除
            if (request.QuarkCookie is not null)
            {
                s.QuarkCookie = FireFly.Core.Quark.QuarkClient.CleanCookie(request.QuarkCookie);
            }

            if (request.QuarkCleanupAfterEmby is { } cleanup)
            {
                s.QuarkCleanupAfterEmby = cleanup;
            }

            // 空 = 关闭移交，萤火虫自己入库
            if (handoff is not null)
            {
                s.HandoffDir = handoff;
            }
        });
        await _emby.RefreshIndexAsync(HttpContext.RequestAborted, wait: true).ConfigureAwait(false);
        return Json(new
        {
            ok = true,
            emby = _emby.State,
            restartNeeded = _settings.Current.Port != HttpContext.Connection.LocalPort,
        });
    }

    /// <summary>检查整理目录：绝对路径、和迅雷下载目录不相同也不互相包含、能创建。返回错误说明，null = 可以用。</summary>
    private string? CheckHandoffDir(string input, out string normalized)
    {
        normalized = string.Empty;
        var raw = input.Trim();
        if (raw.Length == 0)
        {
            return null;
        }

        raw = FireFlyRuntime.ExpandHome(raw);
        if (!Path.IsPathRooted(raw))
        {
            return "整理目录要填完整路径，例如 /Volumes/Media/Downloads/Handoff";
        }

        var full = Path.GetFullPath(raw).TrimEnd(Path.DirectorySeparatorChar);
        var downloads = Path.GetFullPath(_runtime.DownloadDir).TrimEnd(Path.DirectorySeparatorChar);
        if (full.Length == 0 || full == downloads
            || full.StartsWith(downloads + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || downloads.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            return "整理目录不能和迅雷下载目录（" + downloads + "）相同，也不能互相包含";
        }

        // /Volumes 下的磁盘没挂载时不要在系统盘上建出同名目录
        var parts = full.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && parts[0] == "Volumes" && !Directory.Exists("/Volumes/" + parts[1]))
        {
            return "磁盘 /Volumes/" + parts[1] + " 没有挂载";
        }

        try
        {
            Directory.CreateDirectory(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "无法创建整理目录：" + ex.Message;
        }

        normalized = full;
        return null;
    }

    /// <summary>连一下 qBittorrent：能连上、没被拒绝就返回它的版本号。</summary>
    [HttpPost("qbittorrent/test")]
    [Authorize(Policy = Access.Policy)]
    public async Task<IActionResult> TestQBittorrent([FromBody] QBittorrentTestRequest request, CancellationToken ct)
    {
        var url = string.IsNullOrWhiteSpace(request.Url) ? _settings.Current.QBittorrentUrl : request.Url.Trim();
        if (!IsHttpUrl(url))
        {
            return Json(new { ok = false, message = "qBittorrent 地址要以 http:// 开头，例如 http://127.0.0.1:8081/" });
        }

        try
        {
            var client = new FireFly.Core.Downloads.QBittorrentDownloader(() => _runtime.DownloadDir, () => _runtime.Rules, () => url);
            var version = await client.TestAsync(ct).ConfigureAwait(false);
            return Json(new { ok = true, message = $"已连接 qBittorrent {version}" });
        }
        catch (FireFly.Core.Downloads.DownloaderException ex)
        {
            return Json(new { ok = false, message = ex.Message });
        }
    }

    /// <summary>用 Cookie 登录夸克看一下账号昵称。</summary>
    [HttpPost("quark/test")]
    [Authorize(Policy = Access.Policy)]
    public async Task<IActionResult> TestQuark([FromBody] QuarkTestRequest request, CancellationToken ct)
    {
        var cookie = string.IsNullOrWhiteSpace(request.Cookie) ? _settings.Current.QuarkCookie : request.Cookie;
        try
        {
            var client = new FireFly.Core.Quark.QuarkClient(_http.CreateClient(QuarkHttp.Name), () => cookie);
            var name = await client.AccountAsync(ct).ConfigureAwait(false);
            return Json(new { ok = true, message = "已登录夸克：" + name });
        }
        catch (FireFly.Core.Quark.QuarkException ex)
        {
            return Json(new { ok = false, message = ex.Message });
        }
    }

    private static bool IsHttpUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);

    [HttpPost("emby/test")]
    [Authorize(Policy = Access.Policy)]
    public async Task<IActionResult> TestEmby([FromBody] EmbyTestRequest request, CancellationToken ct)
    {
        var url = string.IsNullOrWhiteSpace(request.EmbyUrl) ? _settings.Current.EmbyUrl : request.EmbyUrl;
        var key = string.IsNullOrWhiteSpace(request.EmbyApiKey) ? _settings.Current.EmbyApiKey : request.EmbyApiKey;
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(key))
        {
            return Json(new EmbyState(false, "请填写 Emby 地址和 API 密钥", null, null, 0, DateTimeOffset.Now));
        }

        return Json(await _emby.TestAsync(url, key, ct).ConfigureAwait(false));
    }

    /// <summary>设置或修改访问密码；清除密码（之后只能本机访问）只允许在本机操作。</summary>
    [HttpPost("password")]
    [Authorize(Policy = Access.Policy)]
    public async Task<IActionResult> SetPassword([FromBody] PasswordRequest request)
    {
        if (string.IsNullOrEmpty(request.Password))
        {
            if (!Access.IsLocal(HttpContext))
            {
                return Json(new { error = "清除密码只能在这台 Mac 上操作" }, StatusCodes.Status403Forbidden);
            }

            _settings.Update(s => s.ClearPassword());
            return Json(new { ok = true, hasPassword = false });
        }

        if (request.Password.Length < 6)
        {
            return Json(new { error = "密码至少 6 位" }, StatusCodes.Status400BadRequest);
        }

        _settings.Update(s => s.SetPassword(request.Password));

        // 改完密码，当前浏览器换一张新 Cookie，不用重新登录
        await Access.SignInAsync(HttpContext, _settings.Current).ConfigureAwait(false);
        return Json(new { ok = true, hasPassword = true });
    }

    private ContentResult Json(object? value, int status = StatusCodes.Status200OK) => new()
    {
        Content = JsonSerializer.Serialize(value, Web),
        ContentType = "application/json; charset=utf-8",
        StatusCode = status,
    };

    /// <summary>本机在局域网里的 IPv4 地址，设置页显示"其他设备用这个地址打开"。</summary>
    private static IEnumerable<string> LanAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a) && !a.ToString().StartsWith("169.254.", StringComparison.Ordinal))
            .Select(a => a.ToString())
            .Distinct();
}
