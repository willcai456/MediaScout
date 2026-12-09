using System.Net.Http.Headers;

namespace FireFly.Standalone.Hosting;

/// <summary>
/// 把 /ao/ 转发给本机的 AutoOrganizer 网页（默认 http://127.0.0.1:8080/）。
/// AutoOrganizer 自己没有登录；经过这里时先要通过 Media Scout 的访问控制（本机，或者已登录），
/// 所以远程只需要在路由器上开放 Media Scout 的端口，8080 不用开放。
/// </summary>
public static class AutoOrganizerProxy
{
    public const string Prefix = "/ao";

    // 逐跳头和不该带给 AutoOrganizer 的头：Media Scout 的 Cookie 不能转出去
    private static readonly HashSet<string> SkipRequestHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Cookie", "Authorization", "Connection", "Keep-Alive", "Transfer-Encoding", "TE", "Upgrade",
        "Proxy-Connection", "Proxy-Authorization", "Content-Length", "Expect", "Origin", "Referer",
    };

    private static readonly HashSet<string> SkipResponseHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Transfer-Encoding", "Set-Cookie", "Server", "Content-Length",
    };

    public static void MapAutoOrganizer(this WebApplication app)
    {
        var http = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false, UseProxy = false })
        {
            Timeout = TimeSpan.FromSeconds(60),
        };

        // "/ao/{**path}" 也匹配 "/ao"；不带斜杠时在 Forward 里补上
        app.Map(Prefix + "/{**path}", (HttpContext ctx, string? path, HostSettingsStore settings) => Forward(ctx, path, settings, http));
    }

    private static async Task Forward(HttpContext ctx, string? path, HostSettingsStore settings, HttpClient http)
    {
        // 页面里的相对地址 api/... 要落在 /ao/api/...，所以 /ao 先补上斜杠
        if (string.IsNullOrEmpty(path) && !(ctx.Request.Path.Value ?? string.Empty).EndsWith('/'))
        {
            ctx.Response.Redirect(Prefix + "/" + ctx.Request.QueryString);
            return;
        }

        var current = settings.Current;
        if (!Access.IsAllowed(ctx, current))
        {
            if (HttpMethods.IsGet(ctx.Request.Method) && string.IsNullOrEmpty(path))
            {
                ctx.Response.Redirect(current.HasPassword ? "/login?next=" + Uri.EscapeDataString(Prefix + "/") : "/");
                return;
            }

            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await ctx.Response.WriteAsJsonAsync(new { error = "请先登录 Media Scout" }).ConfigureAwait(false);
            return;
        }

        // 写操作只接受本站页面发起的请求（Cookie 本身是 SameSite=Strict，这里再挡一层跨站请求）
        if (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method) && !SameOrigin(ctx))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            await ctx.Response.WriteAsJsonAsync(new { error = "跨站请求被拒绝" }).ConfigureAwait(false);
            return;
        }

        if (!Uri.TryCreate(current.AutoOrganizerUrl, UriKind.Absolute, out var baseUri))
        {
            await Unavailable(ctx, "AutoOrganizer 地址设置不对：" + current.AutoOrganizerUrl).ConfigureAwait(false);
            return;
        }

        var target = new Uri(baseUri, "/" + (path ?? string.Empty) + ctx.Request.QueryString);
        using var request = new HttpRequestMessage(new HttpMethod(ctx.Request.Method), target);
        foreach (var (name, value) in ctx.Request.Headers)
        {
            if (!SkipRequestHeaders.Contains(name) && !name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase))
            {
                request.Headers.TryAddWithoutValidation(name, value.ToArray());
            }
        }

        if (ctx.Request.ContentLength > 0 || ctx.Request.Headers.TransferEncoding.Count > 0)
        {
            using var buffer = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(buffer, ctx.RequestAborted).ConfigureAwait(false);
            request.Content = new ByteArrayContent(buffer.ToArray());
            if (ctx.Request.ContentType is { } type && MediaTypeHeaderValue.TryParse(type, out var parsed))
            {
                request.Content.Headers.ContentType = parsed;
            }
        }

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ctx.RequestAborted.IsCancellationRequested)
        {
            await Unavailable(ctx, "连不上 AutoOrganizer（" + baseUri.GetLeftPart(UriPartial.Authority) + "）：请确认它在这台 Mac 上运行，并且打开了网页面板。").ConfigureAwait(false);
            return;
        }

        using (response)
        {
            ctx.Response.StatusCode = (int)response.StatusCode;
            foreach (var header in response.Headers.Concat(response.Content.Headers))
            {
                if (!SkipResponseHeaders.Contains(header.Key))
                {
                    ctx.Response.Headers[header.Key] = header.Value.ToArray();
                }
            }

            // AutoOrganizer 返回的跳转是相对它自己根目录的，换成 /ao/ 下面
            if (response.Headers.Location is { } location && !location.IsAbsoluteUri && location.OriginalString.StartsWith('/'))
            {
                ctx.Response.Headers.Location = Prefix + location.OriginalString;
            }

            ctx.Response.Headers.CacheControl = "no-store";
            await response.Content.CopyToAsync(ctx.Response.Body, ctx.RequestAborted).ConfigureAwait(false);
        }
    }

    private static bool SameOrigin(HttpContext ctx)
    {
        var origin = ctx.Request.Headers.Origin.ToString();
        if (string.IsNullOrEmpty(origin))
        {
            origin = ctx.Request.Headers.Referer.ToString();
        }

        // 没有 Origin / Referer 的请求不是浏览器跨站发起的（例如 curl），交给登录检查
        if (string.IsNullOrEmpty(origin))
        {
            return true;
        }

        return Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            && string.Equals(uri.Authority, ctx.Request.Host.Value, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task Unavailable(HttpContext ctx, string message)
    {
        ctx.Response.StatusCode = StatusCodes.Status502BadGateway;
        if (ctx.Request.Path.Value?.Contains("/api/", StringComparison.Ordinal) == true)
        {
            await ctx.Response.WriteAsJsonAsync(new { error = message }).ConfigureAwait(false);
            return;
        }

        ctx.Response.ContentType = "text/html; charset=utf-8";
        await ctx.Response.WriteAsync(
            "<!DOCTYPE html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">"
            + "<title>媒体库管理</title><link rel=\"stylesheet\" href=\"/FireFly/web/firefly.css\"><link rel=\"stylesheet\" href=\"/FireFly/web/standalone.css\"></head>"
            + "<body class=\"ffs-center\"><div class=\"ffs-card ffs-login\"><h1>媒体库管理暂时打不开</h1><p class=\"ffs-desc\">"
            + System.Net.WebUtility.HtmlEncode(message)
            + "</p><p><a class=\"ff-btn\" href=\"/\">← 回到首页</a></p></div></body></html>").ConfigureAwait(false);
    }
}
