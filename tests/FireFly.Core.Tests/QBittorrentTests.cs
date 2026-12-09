using System.Net;
using System.Text;
using System.Text.Json;
using FireFly.Core.Downloads;
using FireFly.Core.Library;
using FireFly.Core.Models;
using FireFly.Core.Storage;
using Xunit;

namespace FireFly.Core.Tests;

/// <summary>按 qBittorrent Web API（/api/v2）的样子回应的假服务器，记下收到的请求。</summary>
internal sealed class FakeQBittorrent : HttpMessageHandler
{
    public sealed class Torrent
    {
        public string Hash = string.Empty;
        public string State = "downloading";
        public double Progress;
        public long Size;
        public long Completed;
        public string SavePath = string.Empty;
        public List<(string Name, long Size, int Priority)> Files = new();
    }

    public List<(string Path, Dictionary<string, string> Form)> Requests { get; } = new();

    public Dictionary<string, Torrent> Torrents { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HttpStatusCode? FailWith { get; set; }

    public bool Down { get; set; }

    /// <summary>模拟 4.x：没有 /torrents/stop。</summary>
    public bool OldVersion { get; set; }

    public IEnumerable<Dictionary<string, string>> Calls(string path) => Requests.Where(r => r.Path == path).Select(r => r.Form);

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Down)
        {
            throw new HttpRequestException("Connection refused");
        }

        var path = request.RequestUri!.AbsolutePath.Replace("/api/v2/", string.Empty, StringComparison.Ordinal);
        var form = new Dictionary<string, string>();
        if (request.Content is not null)
        {
            foreach (var pair in request.Content.ReadAsStringAsync(cancellationToken).Result.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = pair.Split('=', 2);
                form[WebUtility.UrlDecode(kv[0])] = WebUtility.UrlDecode(kv.Length > 1 ? kv[1] : string.Empty);
            }
        }

        foreach (var kv in (request.RequestUri.Query.TrimStart('?')).Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var p = kv.Split('=', 2);
            form[p[0]] = WebUtility.UrlDecode(p[1]);
        }

        Requests.Add((path, form));
        if (FailWith is { } status)
        {
            return new HttpResponseMessage(status);
        }

        switch (path)
        {
            case "app/version":
                return Text("v5.0.4");
            case "torrents/add":
                // 5.2 的行为：成功回 JSON，已存在或链接不对回 409 Conflict
                if (!form["urls"].Contains("btih:", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("Conflict") };
                }

                var hash = form["urls"].Split("btih:")[1].Split('&')[0].ToLowerInvariant();
                if (!Torrents.TryAdd(hash, new Torrent { Hash = hash, SavePath = form["savepath"] }))
                {
                    return new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("Conflict") };
                }

                return Text("{\"added_torrent_ids\":[\"" + hash + "\"],\"failure_count\":0,\"pending_count\":0,\"success_count\":1}");
            case "torrents/info":
                var list = Torrents.Values.Where(t => t.Hash == form["hashes"]).Select(t => new
                {
                    hash = t.Hash, state = t.State, progress = t.Progress, size = t.Size, completed = t.Completed, save_path = t.SavePath,
                });
                return Text(JsonSerializer.Serialize(list));
            case "torrents/files":
                var files = Torrents.TryGetValue(form["hash"], out var tf) ? tf.Files.Select(f => new { name = f.Name, size = f.Size, priority = f.Priority, progress = 1.0 }) : null;
                return Text(JsonSerializer.Serialize(files ?? Enumerable.Empty<object>()));
            case "torrents/stop" when OldVersion:
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            case "torrents/stop":
            case "torrents/pause":
                if (Torrents.TryGetValue(form["hashes"], out var ts))
                {
                    ts.State = "stoppedUP";
                }

                return Text(string.Empty);
            case "torrents/delete":
                if (Torrents.Remove(form["hashes"], out var td) && form["deleteFiles"] == "true")
                {
                    foreach (var f in td.Files)
                    {
                        File.Delete(Path.Combine(td.SavePath, f.Name));
                    }
                }

                return Text(string.Empty);
            default:
                return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(Send(request, cancellationToken));

    private static HttpResponseMessage Text(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8) };
}

public partial class DownloadTests
{
    private const string QbHash = "08ada5a7a6183aae1e09d831df6748d566095a10";

    private static Release QbRelease => new()
    {
        InfoHash = QbHash.ToUpperInvariant(),
        Name = "Sintel",
        Magnet = "magnet:?xt=urn:btih:" + QbHash.ToUpperInvariant() + "&dn=Sintel",
        SizeBytes = 120 * Mb,
    };

    private sealed record QbSetup(FakeQBittorrent Qb, FireFlyApp App, DownloadWatcher Watcher, JsonStore<TaskList> Store, string Downloads, Action<string> Choose, Action Advance);

    private static QbSetup QbittorrentSetup(TempDir dir, string? handoff = null)
    {
        var downloads = Path.Combine(dir.Path, "dl");
        var qb = new FakeQBittorrent();
        var choice = Downloaders.QBittorrent;
        var store = new JsonStore<TaskList>(Path.Combine(dir.Path, "state", "tasks.json"));
        var thunder = new MacThunderDownloader(() => downloads, () => Rules, (_, _) => Task.FromResult(0), (_, _) => Task.CompletedTask);
        var qbt = new QBittorrentDownloader(() => downloads, () => Rules, () => "http://127.0.0.1:8081", qb);
        var downloader = new SelectableDownloader(() => choice, thunder, qbt);
        var clock = DateTimeOffset.UtcNow;
        var host = new FakeHost(Path.Combine(dir.Path, "Movies"), Path.Combine(dir.Path, "TV"));
        var watcher = new DownloadWatcher(store, downloader, new Archiver(host, () => Rules), new WatcherOptions { HandoffDir = () => handoff }, () => clock);
        return new QbSetup(qb, new FireFlyApp(store, downloader), watcher, store, downloads, c => choice = c, () => clock = clock.AddSeconds(10));
    }

    private static readonly MediaQuery SintelQuery = new() { Kind = MediaKind.Movie, Title = "Sintel", Year = 2010 };

    [Fact]
    public async Task QBittorrentGetsMagnetWithDownloadFolder()
    {
        using var dir = new TempDir();
        var s = QbittorrentSetup(dir);

        var task = await s.App.SubmitAsync(SintelQuery, QbRelease, default);

        var add = Assert.Single(s.Qb.Calls("torrents/add"));
        Assert.StartsWith("magnet:?xt=urn:btih:" + QbHash.ToUpperInvariant(), add["urls"]);
        Assert.Equal(s.Downloads + Path.DirectorySeparatorChar, add["savepath"]);
        Assert.Equal("false", add["autoTMM"]);
        Assert.Equal(QBittorrentDownloader.Tag, add["tags"]);
        Assert.True(Directory.Exists(s.Downloads));
        Assert.Equal(Downloaders.QBittorrent, task.Downloader);
        Assert.Contains("已交给 qBittorrent", task.Message);
    }

    [Fact]
    public async Task QBittorrentAlreadyHavingTheTorrentIsFine()
    {
        using var dir = new TempDir();
        var s = QbittorrentSetup(dir);
        var qbt = new QBittorrentDownloader(() => s.Downloads, () => Rules, () => "http://127.0.0.1:8081", s.Qb);

        await qbt.SubmitAsync(QbRelease, default);
        await qbt.SubmitAsync(QbRelease, default);
        Assert.Single(s.Qb.Torrents);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => qbt.SubmitAsync(QbRelease with { InfoHash = "1111111111111111111111111111111111111111", Magnet = "magnet:?xt=urn:sha1:x" }, default));
        Assert.Contains("没有接受", ex.Message);
    }

    [Fact]
    public async Task QBittorrentDownloadIsHandedOffAndRemovedFromItsList()
    {
        using var dir = new TempDir();
        var inbox = Path.Combine(dir.Path, "inbox");
        var s = QbittorrentSetup(dir, inbox);
        await s.App.SubmitAsync(SintelQuery, QbRelease, default);
        var t = s.Qb.Torrents[QbHash];

        t.Size = 120 * Mb;
        t.Completed = 30 * Mb;
        s.Advance();
        s.Watcher.Tick();
        var task = s.App.ListTasks()[0];
        Assert.Equal(TaskState.Downloading, task.State);
        Assert.Equal(30 * Mb, task.BytesDone);

        // 下完：qBittorrent 在做种
        dir.File(Path.Combine("dl", "Sintel", "Sintel.mkv"), 120 * Mb);
        dir.File(Path.Combine("dl", "Sintel", "Sintel.en.srt"), 10);
        dir.File(Path.Combine("dl", "Sintel", "sample.mkv"), 5 * Mb);
        t.Files.AddRange(new[] { ("Sintel/Sintel.mkv", 120 * Mb, 1), ("Sintel/Sintel.en.srt", 10L, 1), ("Sintel/sample.mkv", 5 * Mb, 1) });
        t.Progress = 1;
        t.Completed = 120 * Mb;
        t.State = "stalledUP";
        for (var i = 0; i < 3 && s.App.ListTasks()[0].State != TaskState.Done; i++)
        {
            s.Advance();
            s.Watcher.Tick();
        }

        task = s.App.ListTasks()[0];
        Assert.Equal(TaskState.Done, task.State);
        Assert.True(File.Exists(Path.Combine(inbox, "Sintel (2010)", "Sintel (2010).mkv")));
        Assert.True(File.Exists(Path.Combine(inbox, "Sintel (2010)", "Sintel (2010).en.srt")));
        Assert.Equal(2, Directory.EnumerateFiles(Path.Combine(inbox, "Sintel (2010)")).Count());
        Assert.Single(s.Qb.Calls("torrents/stop"));
        var delete = Assert.Single(s.Qb.Calls("torrents/delete"));
        Assert.Equal("false", delete["deleteFiles"]);
        Assert.Empty(s.Qb.Torrents);
        Assert.DoesNotContain("没能自动移除", task.Message);
    }

    [Fact]
    public async Task QBittorrentOldVersionIsPausedInsteadOfStopped()
    {
        using var dir = new TempDir();
        var s = QbittorrentSetup(dir);
        var task = await s.App.SubmitAsync(SintelQuery, QbRelease, default);
        s.Qb.OldVersion = true;
        var qbt = (QBittorrentDownloader)((SelectableDownloader)new SelectableDownloader(() => Downloaders.QBittorrent,
            new QBittorrentDownloader(() => s.Downloads, () => Rules, () => "http://127.0.0.1:8081", s.Qb))).Current;

        qbt.BeforeArchive(task);

        Assert.Single(s.Qb.Calls("torrents/stop"));
        Assert.Single(s.Qb.Calls("torrents/pause"));
        Assert.Equal("stoppedUP", s.Qb.Torrents[QbHash].State);
    }

    [Fact]
    public async Task QBittorrentCancelDeletesTaskWithFilesAndNeedsNoSweeping()
    {
        using var dir = new TempDir();
        var s = QbittorrentSetup(dir);
        var task = await s.App.SubmitAsync(SintelQuery, QbRelease, default);
        var partial = dir.File(Path.Combine("dl", "Sintel", "Sintel.mkv"), 10 * Mb);
        s.Qb.Torrents[QbHash].Files.Add(("Sintel/Sintel.mkv", 120 * Mb, 1));

        Assert.True(s.App.Dismiss(task.Id, cancel: true));

        var delete = Assert.Single(s.Qb.Calls("torrents/delete"));
        Assert.Equal(QbHash, delete["hashes"]);
        Assert.Equal("true", delete["deleteFiles"]);
        Assert.False(File.Exists(partial));
        Assert.Empty(s.App.ListTasks());
        Assert.Empty(s.Store.Read(l => l.Cancelled.ToList()));
    }

    [Fact]
    public async Task QBittorrentCancelKeepsTaskWhenQBittorrentIsDown()
    {
        using var dir = new TempDir();
        var s = QbittorrentSetup(dir);
        var task = await s.App.SubmitAsync(SintelQuery, QbRelease, default);
        s.Qb.Down = true;

        var ex = Assert.Throws<DownloaderException>(() => s.App.Dismiss(task.Id, cancel: true));
        Assert.Contains("连不上 qBittorrent", ex.Message);
        Assert.Single(s.App.ListTasks());

        // 只从列表移除（不取消）不需要连 qBittorrent
        Assert.True(s.App.Dismiss(task.Id));
        Assert.Empty(s.App.ListTasks());
    }

    [Fact]
    public async Task QBittorrentProblemsShowOnTheTask()
    {
        using var dir = new TempDir();
        var s = QbittorrentSetup(dir);
        await s.App.SubmitAsync(SintelQuery, QbRelease, default);

        s.Qb.FailWith = HttpStatusCode.Forbidden;
        s.Advance();
        s.Watcher.Tick();
        Assert.Contains("跳过身份验证", s.App.ListTasks()[0].Message);

        s.Qb.FailWith = null;
        s.Qb.Torrents.Clear();
        s.Advance();
        s.Watcher.Tick();
        Assert.Contains("qBittorrent 里没有这个任务", s.App.ListTasks()[0].Message);

        s.Qb.Down = true;
        s.Advance();
        s.Watcher.Tick();
        Assert.Contains("连不上 qBittorrent", s.App.ListTasks()[0].Message);
    }

    [Fact]
    public async Task SwitchingDownloaderKeepsRunningTasksOnTheirOwn()
    {
        using var dir = new TempDir();
        var s = QbittorrentSetup(dir);
        s.Choose(Downloaders.Thunder);
        var thunderTask = await s.App.SubmitAsync(SintelQuery, Movie, default);
        Assert.Equal(Downloaders.Thunder, thunderTask.Downloader);
        Assert.Empty(s.Qb.Requests);

        s.Choose(Downloaders.QBittorrent);
        s.Advance();
        s.Watcher.Tick();
        Assert.Empty(s.Qb.Requests);

        // 迅雷的任务取消时仍由萤火虫自己清理
        Assert.True(s.App.Dismiss(thunderTask.Id, cancel: true));
        Assert.Empty(s.Qb.Requests);
        Assert.Single(s.Store.Read(l => l.Cancelled.ToList()));
    }

    [Fact]
    public async Task QBittorrentTestReportsVersionOrReason()
    {
        var qb = new FakeQBittorrent();
        var client = new QBittorrentDownloader(() => "/tmp", () => Rules, () => "http://127.0.0.1:8081/", qb);
        Assert.Equal("v5.0.4", await client.TestAsync(default));

        qb.FailWith = HttpStatusCode.Forbidden;
        var ex = await Assert.ThrowsAsync<DownloaderException>(() => client.TestAsync(default));
        Assert.Contains("跳过身份验证", ex.Message);

        var bad = new QBittorrentDownloader(() => "/tmp", () => Rules, () => "ftp://x", qb);
        await Assert.ThrowsAsync<DownloaderException>(() => bad.TestAsync(default));
    }

    [Theory]
    [InlineData("08ADA5A7A6183AAE1E09D831DF6748D566095A10", "08ada5a7a6183aae1e09d831df6748d566095a10")]
    [InlineData("BCW2LJ5GDA5K4HQJ3AY56Z2I2VTASWQQ", "08ada5a7a6183aae1e09d831df6748d566095a10")]
    [InlineData("bcw2lj5gda5k4hqj3ay56z2i2vtaswqq", "08ada5a7a6183aae1e09d831df6748d566095a10")]
    public void QBittorrentHashIsLowercaseHex(string input, string expected) =>
        Assert.Equal(expected, QBittorrentDownloader.Hash(input));

    [Fact]
    public void OldTasksWithoutDownloaderAreThunderTasks()
    {
        Assert.Equal(Downloaders.Thunder, Downloaders.Normalize(null));
        Assert.Equal(Downloaders.Thunder, Downloaders.Normalize("whatever"));
        Assert.Equal(Downloaders.QBittorrent, Downloaders.Normalize(" QBittorrent "));
    }
}
