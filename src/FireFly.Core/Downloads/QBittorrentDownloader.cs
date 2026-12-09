using System.Net;
using System.Text.Json;
using FireFly.Core.Models;
using FireFly.Core.Rules;

namespace FireFly.Core.Downloads;

/// <summary>下载器连不上、拒绝请求或找不到任务。消息直接给用户看。</summary>
public sealed class DownloaderException : IOException
{
    public DownloaderException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}

/// <summary>
/// qBittorrent，通过它自带的 Web UI 接口（/api/v2）控制：添加磁力时指定保存目录，进度、完成状态直接问它，
/// 取消时连文件一起删掉，下载完、文件被 Media Scout 移走后把任务从它的列表里移除（保留文件）。
/// 需要在 qBittorrent 设置 → Web UI 里启用网页界面，并勾选"对本地主机上的客户端跳过身份验证"。
/// </summary>
public sealed class QBittorrentDownloader : IDownloader
{
    public const string DefaultUrl = "http://127.0.0.1:8081/";

    /// <summary>在 qBittorrent 里给 Media Scout 加的任务打上的标签，方便在它的界面里区分。</summary>
    public const string Tag = "FireFly";

    private readonly Func<string> _downloadDir;
    private readonly Func<RulesDocument> _rules;
    private readonly Func<string> _baseUrl;
    private readonly HttpClient _http;

    public QBittorrentDownloader(Func<string> downloadDir, Func<RulesDocument> rules, Func<string> baseUrl, HttpMessageHandler? handler = null)
    {
        _downloadDir = downloadDir;
        _rules = rules;
        _baseUrl = baseUrl;
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromSeconds(10);
    }

    public string Name => "qBittorrent";

    public string Key => Downloaders.QBittorrent;

    public string DownloadDir => _downloadDir();

    /// <summary>连一下 qBittorrent，返回它的版本号；连不上或被拒绝时抛出带说明的 DownloaderException。</summary>
    public async Task<string> TestAsync(CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, "app/version", null, ct).ConfigureAwait(false);
        return (await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)).Trim();
    }

    public async Task SubmitAsync(Release release, CancellationToken ct)
    {
        if (!release.Magnet.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("不是磁力链接");
        }

        var dir = DownloadFolder.Prepare(_downloadDir());
        using var response = await RunAsync(() => _http.SendAsync(Request(HttpMethod.Post, "torrents/add", new Dictionary<string, string>
        {
            ["urls"] = release.Magnet,
            ["savepath"] = dir,
            ["tags"] = Tag,
            ["autoTMM"] = "false",
            ["paused"] = "false",
            ["stopped"] = "false",
        }), ct), check: false).ConfigureAwait(false);
        var body = (await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)).Trim();

        // 已经有这个任务时：4.x 回 "Fails."，5.x 回 409 Conflict（链接不对时也是 409）。确认一下它在不在
        var rejected = response.StatusCode == HttpStatusCode.Conflict
            || body.StartsWith("Fails", StringComparison.OrdinalIgnoreCase)
            || (body.Contains("\"failure_count\"", StringComparison.Ordinal) && !body.Contains("\"failure_count\":0", StringComparison.Ordinal));
        if (rejected)
        {
            if (Info(release.InfoHash) is null)
            {
                throw new InvalidOperationException("qBittorrent 没有接受这个磁力链接");
            }

            return;
        }

        Check(response);
    }

    public DownloadProgress Probe(DownloadTask task)
    {
        var info = Info(task.Release.InfoHash)
            ?? throw new DownloaderException("qBittorrent 里没有这个任务（可能在 qBittorrent 里被删掉了），可以移除后重新下载");

        var expected = task.Release.Files.Count > 0 ? task.Release.Files.Sum(f => f.Size) : task.Release.SizeBytes;
        var total = info.Size > 0 ? info.Size : expected;
        var done = Math.Min(info.Completed, total);
        if (!IsFinished(info))
        {
            return new DownloadProgress(done, total, false, Array.Empty<string>());
        }

        var rules = _rules();
        var files = Files(info.Hash).Where(f => f.Priority > 0).ToList();
        var videos = files.Where(f => rules.IsVideo(f.Name) && f.Size >= rules.MinVideoBytes).ToList();
        var chosen = (videos.Count > 0 ? videos : files)
            .Select(f => Path.GetFullPath(Path.Combine(info.SavePath, f.Name)))
            .ToList();
        return new DownloadProgress(total, total, true, chosen);
    }

    /// <summary>从 qBittorrent 里删掉任务和已下载的文件。任务已经不在也算成功。</summary>
    public bool Cancel(DownloadTask task)
    {
        Delete(task.Release.InfoHash, deleteFiles: true);
        return true;
    }

    /// <summary>移走文件之前先让 qBittorrent 停下这个任务（不再做种、不再占着文件）。</summary>
    public void BeforeArchive(DownloadTask task)
    {
        var hash = Hash(task.Release.InfoHash);
        var form = new Dictionary<string, string> { ["hashes"] = hash };
        try
        {
            Send(HttpMethod.Post, "torrents/stop", form).Dispose(); // 5.x
        }
        catch (DownloaderException ex) when (ex.InnerException is NotFoundException)
        {
            Send(HttpMethod.Post, "torrents/pause", form).Dispose(); // 4.x
        }
    }

    /// <summary>文件已经移走：把任务从 qBittorrent 列表里移除，不删文件。</summary>
    public void AfterArchive(DownloadTask task) => Delete(task.Release.InfoHash, deleteFiles: false);

    private void Delete(string infoHash, bool deleteFiles) =>
        Send(HttpMethod.Post, "torrents/delete", new Dictionary<string, string>
        {
            ["hashes"] = Hash(infoHash),
            ["deleteFiles"] = deleteFiles ? "true" : "false",
        }).Dispose();

    /// <summary>做种、已停止的完成状态都算完成；校验、移动中、出错的不算。</summary>
    private static bool IsFinished(TorrentInfo info) =>
        info.Progress >= 1
        && info.State is not ("checkingUP" or "checkingDL" or "checkingResumeData" or "moving" or "error" or "missingFiles" or "metaDL" or "forcedMetaDL" or "allocating");

    internal TorrentInfo? Info(string infoHash)
    {
        using var response = Send(HttpMethod.Get, "torrents/info?hashes=" + Hash(infoHash), null);
        using var doc = JsonDocument.Parse(response.Content.ReadAsStream());
        var t = doc.RootElement.EnumerateArray().FirstOrDefault();
        if (t.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return new TorrentInfo(
            Str(t, "hash") ?? Hash(infoHash),
            Str(t, "state") ?? string.Empty,
            Num(t, "progress"),
            (long)Num(t, "size"),
            (long)Num(t, "completed"),
            Str(t, "save_path") ?? _downloadDir());
    }

    private List<TorrentFile> Files(string hash)
    {
        using var response = Send(HttpMethod.Get, "torrents/files?hash=" + hash, null);
        using var doc = JsonDocument.Parse(response.Content.ReadAsStream());
        return doc.RootElement.EnumerateArray()
            .Select(f => new TorrentFile(Str(f, "name") ?? string.Empty, (long)Num(f, "size"), (int)Num(f, "priority", 1)))
            .Where(f => f.Name.Length > 0 && !f.Name.Split('/', '\\').Contains(".."))
            .ToList();
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double Num(JsonElement e, string name, double fallback = 0) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : fallback;

    /// <summary>qBittorrent 用小写 40 位十六进制哈希；磁力里的 32 位 base32 哈希先换算。</summary>
    internal static string Hash(string infoHash)
    {
        var h = infoHash.Trim();
        if (h.Length == 32 && h.All(c => char.IsAsciiLetter(c) || c is >= '2' and <= '7'))
        {
            var bytes = new byte[20];
            int buffer = 0, bits = 0, at = 0;
            foreach (var c in h.ToUpperInvariant())
            {
                buffer = (buffer << 5) | (c >= 'A' ? c - 'A' : c - '2' + 26);
                bits += 5;
                if (bits >= 8)
                {
                    bits -= 8;
                    bytes[at++] = (byte)(buffer >> bits);
                }
            }

            return Convert.ToHexString(bytes).ToLowerInvariant();
        }

        return h.ToLowerInvariant();
    }

    private HttpResponseMessage Send(HttpMethod method, string path, Dictionary<string, string>? form) =>
        Run(() => _http.Send(Request(method, path, form)));

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, Dictionary<string, string>? form, CancellationToken ct) =>
        RunAsync(() => _http.SendAsync(Request(method, path, form), ct));

    private HttpRequestMessage Request(HttpMethod method, string path, Dictionary<string, string>? form)
    {
        var request = new HttpRequestMessage(method, new Uri(BaseUri(), "api/v2/" + path));
        if (form is not null)
        {
            request.Content = new FormUrlEncodedContent(form);
        }

        return request;
    }

    private Uri BaseUri()
    {
        var url = (_baseUrl() ?? string.Empty).Trim();
        url = url.Length == 0 ? DefaultUrl : url.TrimEnd('/') + "/";
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? uri
            : throw new DownloaderException($"qBittorrent 地址不对：{url}");
    }

    private HttpResponseMessage Run(Func<HttpResponseMessage> send)
    {
        try
        {
            return Check(send());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            throw Unreachable(ex);
        }
    }

    private async Task<HttpResponseMessage> RunAsync(Func<Task<HttpResponseMessage>> send, bool check = true)
    {
        try
        {
            var response = await send().ConfigureAwait(false);
            return check ? Check(response) : response;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw Unreachable(ex);
        }
    }

    private DownloaderException Unreachable(Exception ex) =>
        new($"连不上 qBittorrent（{BaseUri()}）：请确认 qBittorrent 已打开，设置 → Web UI 里已启用网页界面、端口与 Media Scout 设置一致", ex);

    private static HttpResponseMessage Check(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        var status = response.StatusCode;
        response.Dispose();
        throw status switch
        {
            HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized => new DownloaderException(
                "qBittorrent 拒绝了 Media Scout：请在 qBittorrent 设置 → Web UI 里勾选\"对本地主机上的客户端跳过身份验证\""),
            HttpStatusCode.NotFound => new DownloaderException("qBittorrent 不支持这个接口", new NotFoundException()),
            _ => new DownloaderException($"qBittorrent 返回错误（{(int)status}）"),
        };
    }

    private sealed class NotFoundException : Exception
    {
    }

    internal sealed record TorrentInfo(string Hash, string State, double Progress, long Size, long Completed, string SavePath);

    private sealed record TorrentFile(string Name, long Size, int Priority);
}

/// <summary>下载器的名字（设置里存的值）。</summary>
public static class Downloaders
{
    public const string Thunder = "thunder";
    public const string QBittorrent = "qbittorrent";

    /// <summary>不是下载器：存进夸克网盘「来自：分享」，由 AutoOrganizer 下载整理。只出现在任务记录里。</summary>
    public const string Quark = "quark";

    public static string Normalize(string? key) =>
        string.Equals(key?.Trim(), QBittorrent, StringComparison.OrdinalIgnoreCase) ? QBittorrent : Thunder;
}

/// <summary>按设置选下载器；已经提交的任务一直用当初交给的那个下载器，中途改设置不影响它们。</summary>
public sealed class SelectableDownloader : IDownloader
{
    private readonly Func<string?> _choice;
    private readonly IReadOnlyList<IDownloader> _all;

    public SelectableDownloader(Func<string?> choice, params IDownloader[] downloaders)
    {
        _choice = choice;
        _all = downloaders;
    }

    public IDownloader Current => Find(Downloaders.Normalize(_choice()));

    public string Name => Current.Name;

    public string Key => Current.Key;

    public string DownloadDir => Current.DownloadDir;

    public Task SubmitAsync(Release release, CancellationToken ct) => Current.SubmitAsync(release, ct);

    public DownloadProgress Probe(DownloadTask task) => For(task).Probe(task);

    public bool Cancel(DownloadTask task) => For(task).Cancel(task);

    public void BeforeArchive(DownloadTask task) => For(task).BeforeArchive(task);

    public void AfterArchive(DownloadTask task) => For(task).AfterArchive(task);

    public IDownloader For(DownloadTask task) => Find(Downloaders.Normalize(task.Downloader));

    private IDownloader Find(string key) => _all.FirstOrDefault(d => d.Key == key) ?? _all[0];
}
