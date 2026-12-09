using System.Text;
using FireFly.Jellyfin;
using FireFly.Standalone.Hosting;

// Media Scout 独立版：自带网页服务，浏览器打开 http://<这台 Mac>:8099/ 使用；媒体库对接 Emby。
// 参数：--port <端口>（覆盖设置里的端口）、--data-dir <目录>（默认 ~/Library/Application Support/FireFly）。
var dataDir = Arg(args, "--data-dir")
    ?? Environment.GetEnvironmentVariable("FIREFLY_DATA_DIR")
    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "FireFly");
Plugin.Initialize(dataDir);
var settings = new HostSettingsStore(dataDir);
var port = int.TryParse(Arg(args, "--port"), out var p) ? p : settings.Current.Port;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
builder.WebHost.UseUrls($"http://*:{port}");
builder.Logging.SetMinimumLevel(LogLevel.Information);
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);

builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton<EmbyMediaHost>();
builder.Services.AddSingleton(sp => new FireFlyRuntime(
    sp.GetRequiredService<EmbyMediaHost>(),
    dataDir,
    () => settings.Current.HandoffDir,
    () => settings.Current.Downloader,
    () => settings.Current.QBittorrentUrl));
builder.Services.AddHostedService<TaskMonitorService>();

// 夸克网盘：PanSou 找分享链接，Cookie 存进网盘「来自：分享」，AutoOrganizer 下载整理
builder.Services.AddHttpClient(FireFly.Standalone.Api.QuarkHttp.Name, c => c.Timeout = TimeSpan.FromSeconds(90));
builder.Services.AddSingleton(sp => new PanSouService(settings, sp.GetRequiredService<ILogger<PanSouService>>(), dataDir));
builder.Services.AddHostedService(sp => sp.GetRequiredService<PanSouService>());
builder.Services.AddSingleton(sp => new FireFly.Core.Quark.QuarkClient(
    sp.GetRequiredService<IHttpClientFactory>().CreateClient(FireFly.Standalone.Api.QuarkHttp.Name), () => settings.Current.QuarkCookie));
builder.Services.AddSingleton(sp => new FireFly.Core.Quark.QuarkSearch(
    sp.GetRequiredService<IHttpClientFactory>().CreateClient(FireFly.Standalone.Api.QuarkHttp.Name), () => sp.GetRequiredService<PanSouService>().Url));
builder.Services.AddSingleton(sp => new QuarkCleanupService(dataDir, settings, sp.GetRequiredService<FireFly.Core.Quark.QuarkClient>(),
    sp.GetRequiredService<EmbyMediaHost>(), sp.GetRequiredService<FireFlyRuntime>(), sp.GetRequiredService<ILogger<QuarkCleanupService>>()));
builder.Services.AddHostedService(sp => sp.GetRequiredService<QuarkCleanupService>());
builder.Services.AddFireFlyAccess(dataDir);
builder.Services.AddControllers();

var app = builder.Build();
app.UseRouting();

// 设置只能在这台 Mac 上改：远程（局域网 / Tailscale）即使登录了也打不开设置页、改不了配置
app.Use(async (ctx, next) =>
{
    if (!Access.IsLocalOnly(ctx.GetEndpoint()) || Access.IsLocal(ctx))
    {
        await next(ctx).ConfigureAwait(false);
        return;
    }

    if (ctx.Request.Path.StartsWithSegments("/FireFly", StringComparison.OrdinalIgnoreCase))
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        await ctx.Response.WriteAsJsonAsync(new { error = "设置只能在运行 Media Scout 的这台 Mac 上修改" }).ConfigureAwait(false);
        return;
    }

    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
    ctx.Response.ContentType = "text/html; charset=utf-8";
    await ctx.Response.WriteAsync(Resource("local-only.html")!).ConfigureAwait(false);
});

app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();

// ---------- 页面 ----------
// 首页和设置页需要访问权限；没有权限时：外部设备跳登录页，没设密码时提示先在本机设置
app.MapGet("/", (HttpContext ctx) => Page(ctx, "home.html"));
app.MapGet("/find", (HttpContext ctx) => Page(ctx, "index.html"));
app.MapGet("/settings", (HttpContext ctx) => Page(ctx, "settings.html"));
app.MapAutoOrganizer();
app.MapGet("/login", (HttpContext ctx) => Html(Resource("login.html")!));
app.MapGet("/favicon.ico", () => Results.Bytes(Encoding.UTF8.GetBytes(Resource("favicon.svg")!), "image/svg+xml"));

// 前端脚本和样式：插件的那一套 + 独立版的适配脚本。公开（登录页也要用样式），不含任何数据
app.MapGet("/FireFly/web/{name}", (HttpContext ctx, string name) =>
{
    var type = Path.GetExtension(name) switch
    {
        ".js" => "application/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".svg" => "image/svg+xml",
        _ => null,
    };
    var text = type is null || name.Contains('/') || name.EndsWith(".html", StringComparison.Ordinal) ? null : Resource(name);
    if (text is null)
    {
        return Results.NotFound();
    }

    ctx.Response.Headers.CacheControl = "no-cache";
    return Results.Text(text, type);
});

// 由 Mac App 启动时带 --parent-pid：App 被强制退出后服务也跟着退出，不会留下占着端口的孤儿进程
if (int.TryParse(Arg(args, "--parent-pid"), out var parentPid))
{
    _ = Task.Run(async () =>
    {
        while (!app.Lifetime.ApplicationStopping.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            if (!ProcessAlive(parentPid))
            {
                app.Logger.LogInformation("Mac App 已退出，服务随之停止");
                app.Lifetime.StopApplication();
                return;
            }
        }
    });
}

app.Logger.LogInformation("Media Scout 已启动：http://localhost:{Port}/  数据目录：{Dir}", port, dataDir);
app.Run();

static bool ProcessAlive(int pid)
{
    try
    {
        using var process = System.Diagnostics.Process.GetProcessById(pid);
        return !process.HasExited;
    }
    catch (ArgumentException)
    {
        return false;
    }
}

IResult Page(HttpContext ctx, string name)
{
    var current = settings.Current;
    if (!Access.IsAllowed(ctx, current))
    {
        return current.HasPassword
            ? Results.Redirect("/login?next=" + Uri.EscapeDataString(ctx.Request.Path + ctx.Request.QueryString))
            : Html(Resource("locked.html")!, StatusCodes.Status403Forbidden);
    }

    var html = Resource(name)!;
    if (name == "settings.html")
    {
        html = html.Replace("<!--CONFIG_PAGE-->", ConfigPage(), StringComparison.Ordinal);
    }

    return Html(html);
}

static IResult Html(string html, int status = StatusCodes.Status200OK) =>
    Results.Content(html, "text/html; charset=utf-8", Encoding.UTF8, status);

/// <summary>插件的配置页（站点、关键词、TMDb、目录）原样嵌进设置页，只把说明里的 Jellyfin 换成独立版的说法。</summary>
static string ConfigPage()
{
    var html = Resource("configPage.html")!;
    var start = html.IndexOf("<body>", StringComparison.Ordinal);
    var end = html.LastIndexOf("</body>", StringComparison.Ordinal);
    var body = start >= 0 && end > start ? html[(start + 6)..end] : html;
    return body
        .Replace("留空则自动使用 Jellyfin 第一个", "留空则自动使用 Emby 第一个", StringComparison.Ordinal)
        .Replace("，不需要重启 Jellyfin", "，不需要重启", StringComparison.Ordinal)
        .Replace("浏览器只从 Jellyfin 加载", "浏览器只从 Media Scout 加载", StringComparison.Ordinal)
        .Replace("Jellyfin", "Emby", StringComparison.Ordinal);
}

static string? Resource(string name)
{
    using var stream = typeof(HostSettings).Assembly.GetManifestResourceStream("FireFly.Web." + name);
    if (stream is null)
    {
        return null;
    }

    using var reader = new StreamReader(stream, Encoding.UTF8);
    return reader.ReadToEnd();
}

static string? Arg(string[] args, string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}
