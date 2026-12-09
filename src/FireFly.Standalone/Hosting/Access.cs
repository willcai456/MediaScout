using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;

namespace FireFly.Standalone.Hosting;

/// <summary>
/// 访问控制：
/// · 本机（127.0.0.1 / ::1，且 Host 头是 localhost 之类）直接放行，Mac 上打开不用登录；
/// · 其他设备要先登录（访问密码 + Cookie）；没设密码时一律拒绝，先到本机设置密码。
/// Host 头校验用来挡 DNS 重绑定：恶意网页把自己的域名解析到 127.0.0.1 时，Host 头是它的域名，不会被当成本机。
/// </summary>
public static class Access
{
    /// <summary>与插件版接口上的策略同名，RulesController 等共享代码不用改。</summary>
    public const string Policy = "RequiresElevation";

    public const string Scheme = CookieAuthenticationDefaults.AuthenticationScheme;

    private const string StampClaim = "ff:stamp";

    public static bool IsLocal(HttpContext context)
    {
        var ip = context.Connection.RemoteIpAddress;
        if (ip is null || !IPAddress.IsLoopback(ip))
        {
            return false;
        }

        var host = context.Request.Host.Host;
        return host is "localhost" or "127.0.0.1" or "[::1]" or "::1";
    }

    /// <summary>
    /// 只能在这台 Mac 上用的接口和页面（设置、插件配置、站点 / 关键词编辑、清缓存）。
    /// 按路由模板判断，不看原始网址，大小写或多余斜杠绕不过去。远程登录后仍然可以找片、下载、看任务。
    /// </summary>
    private static readonly string[] LocalOnlyRoutes =
    {
        "settings",
        "FireFly/host/config",
        "FireFly/host/settings",
        "FireFly/host/emby/test", "FireFly/host/qbittorrent/test", "FireFly/host/quark/test",
        "FireFly/host/password",
        "FireFly/cache",
    };

    private static readonly string[] LocalOnlyPrefixes = { "FireFly/rules/", "FireFly/sources/", "FireFly/keywords/" };

    public static bool IsLocalOnly(Endpoint? endpoint)
    {
        if (endpoint is not RouteEndpoint route)
        {
            return false;
        }

        var template = (route.RoutePattern.RawText ?? string.Empty).Trim('/');
        return LocalOnlyRoutes.Any(r => template.Equals(r, StringComparison.OrdinalIgnoreCase))
            || LocalOnlyPrefixes.Any(p => template.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsSignedIn(HttpContext context, HostSettings settings) =>
        settings.HasPassword
        && context.User.Identity?.IsAuthenticated == true
        && context.User.FindFirst(StampClaim)?.Value == Stamp(settings);

    public static bool IsAllowed(HttpContext context, HostSettings settings) =>
        IsLocal(context) || IsSignedIn(context, settings);

    public static Task SignInAsync(HttpContext context, HostSettings settings)
    {
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "admin"), new Claim(StampClaim, Stamp(settings))], Scheme);
        return context.SignInAsync(Scheme, new ClaimsPrincipal(identity), new AuthenticationProperties { IsPersistent = true });
    }

    /// <summary>改密码会换 SessionSecret，之前签发的 Cookie 随之失效。</summary>
    private static string Stamp(HostSettings settings) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(settings.SessionSecret)))[..16];

    public static void AddFireFlyAccess(this IServiceCollection services, string dataDir)
    {
        services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataDir, "keys")));
        services.AddAuthentication(Scheme).AddCookie(options =>
        {
            options.Cookie.Name = "firefly_session";
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.ExpireTimeSpan = TimeSpan.FromDays(30);
            options.SlidingExpiration = true;
            options.LoginPath = "/login";

            // 接口不跳登录页，直接 401，前端自己处理
            options.Events.OnRedirectToLogin = ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            };
            options.Events.OnRedirectToAccessDenied = ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            };
        });
        services.AddSingleton<IAuthorizationHandler, LocalOrSignedInHandler>();
        services.AddAuthorization(options => options.AddPolicy(Policy, p => p.AddRequirements(new LocalOrSignedIn())));
        services.AddSingleton<LoginThrottle>();
    }

    public sealed class LocalOrSignedIn : IAuthorizationRequirement
    {
    }

    private sealed class LocalOrSignedInHandler(IHttpContextAccessor accessor, HostSettingsStore settings) : AuthorizationHandler<LocalOrSignedIn>
    {
        protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, LocalOrSignedIn requirement)
        {
            if (accessor.HttpContext is { } http && IsAllowed(http, settings.Current))
            {
                context.Succeed(requirement);
            }

            return Task.CompletedTask;
        }
    }
}

/// <summary>登录防爆破：同一 IP 15 分钟内错 8 次就先锁住。</summary>
public sealed class LoginThrottle
{
    private const int MaxFailures = 8;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    private readonly ConcurrentDictionary<string, (int Count, DateTimeOffset Since)> _failures = new();

    public bool Blocked(string ip) =>
        _failures.TryGetValue(ip, out var f) && f.Count >= MaxFailures && DateTimeOffset.UtcNow - f.Since < Window;

    public void Fail(string ip) =>
        _failures.AddOrUpdate(ip, _ => (1, DateTimeOffset.UtcNow), (_, f) => DateTimeOffset.UtcNow - f.Since > Window ? (1, DateTimeOffset.UtcNow) : (f.Count + 1, f.Since));

    public void Succeed(string ip) => _failures.TryRemove(ip, out _);
}
