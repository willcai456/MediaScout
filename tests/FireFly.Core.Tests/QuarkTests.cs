using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FireFly.Core.Downloads;
using FireFly.Core.Models;
using FireFly.Core.Quark;
using FireFly.Core.Storage;
using Xunit;

namespace FireFly.Core.Tests;

/// <summary>按夸克网页版接口的样子回应的假服务器；也能当 PanSou 用。</summary>
internal sealed class FakeQuark : HttpMessageHandler
{
    public string GoodCookie = "__pus=ok; __puus=ok";
    public bool HasShareFolder = true;
    public string ShareFolderFid = "share-folder";
    public string? ShareError;
    public int TaskStatus = 2;
    public JsonArray PanSouLinks = new();

    /// <summary>自己网盘里的内容：fid → (父 fid, 名字, 是否文件夹, 大小)。</summary>
    public Dictionary<string, (string Parent, string Name, bool Dir, long Size)> Drive = new()
    {
        ["other"] = ("0", "电影", true, 0),
        ["share-folder"] = ("0", QuarkClient.ShareFolderName, true, 0),
    };

    /// <summary>保存时放进网盘的分享内容（相对路径 → 大小；以 / 结尾是文件夹）。</summary>
    public Dictionary<string, long> SharedTree = new()
    {
        ["FK动z物z城 4K/"] = 0,
        ["FK动z物z城 4K/Zootopia.2016.2160p.mkv"] = 30_000_000_000,
        ["FK动z物z城 4K/zootopia.sample.mkv"] = 80_000_000,
        ["FK动z物z城 4K/更多资源.txt"] = 1_000,
        ["FK动z物z城 4K/Zootopia.2016.2160p.chs.ass"] = 50_000,
        ["FK动z物z城 4K/Sample/"] = 0,
        ["FK动z物z城 4K/Sample/clip.mkv"] = 200_000_000,
        ["FK动z物z城 4K/扫码领会员.mp4"] = 20_000_000,
    };

    public List<string> Deleted { get; } = new();

    private int _next;
    public List<(string Path, string Query, JsonNode? Body, string? Cookie)> Requests { get; } = new();

    public IEnumerable<JsonNode?> Bodies(string path) => Requests.Where(r => r.Path == path).Select(r => r.Body);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(ct));
        request.Headers.TryGetValues("cookie", out var cookies);
        var cookie = cookies?.FirstOrDefault();
        Requests.Add((path, request.RequestUri.Query, body, cookie));

        if (request.RequestUri.Host == "pansou.local")
        {
            return Json(new JsonObject { ["code"] = 0, ["data"] = new JsonObject { ["merged_by_type"] = new JsonObject { ["quark"] = PanSouLinks.DeepClone() } } });
        }

        if (path == "/account/info")
        {
            return cookie == GoodCookie
                ? Json(new JsonObject { ["success"] = true, ["data"] = new JsonObject { ["nickname"] = "夸父" } })
                : Json(new JsonObject { ["success"] = false, ["msg"] = "未登录" });
        }

        if (cookie != GoodCookie)
        {
            return Json(new JsonObject { ["status"] = 401, ["code"] = 31001, ["message"] = "require login [guest]" }, HttpStatusCode.Unauthorized);
        }

        switch (path)
        {
            case "/1/clouddrive/share/sharepage/token":
                if (ShareError is not null)
                {
                    return Json(new JsonObject { ["status"] = 400, ["code"] = 41004, ["message"] = ShareError }, HttpStatusCode.BadRequest);
                }

                return Json(new JsonObject { ["code"] = 0, ["data"] = new JsonObject { ["stoken"] = "st-" + body!["pwd_id"] } });
            case "/1/clouddrive/share/sharepage/detail":
                var folder = Query(request, "pdir_fid");
                var list = folder == "0"
                    ? new JsonArray(Entry("f1", "我们的蓝调时光 (2026) 4K", true, 0, 15))
                    : new JsonArray(Entry("e1", "S01E01.mkv", false, 6_000_000_000, null), Entry("e2", "S01E02.mkv", false, 6_100_000_000, null));
                return Json(new JsonObject
                {
                    ["code"] = 0,
                    ["data"] = new JsonObject { ["list"] = list, ["share"] = new JsonObject { ["title"] = "我们的蓝调时光" } },
                    ["metadata"] = new JsonObject { ["_total"] = list.Count },
                });
            case "/1/clouddrive/file/sort":
                if (!HasShareFolder)
                {
                    Drive.Remove(ShareFolderFid);
                }

                var parent = Query(request, "pdir_fid");
                var children = new JsonArray(Drive.Where(kv => kv.Value.Parent == parent)
                    .Select(kv => (JsonNode)new JsonObject { ["fid"] = kv.Key, ["file_name"] = kv.Value.Name, ["dir"] = kv.Value.Dir, ["size"] = kv.Value.Size }).ToArray());
                return Json(new JsonObject { ["code"] = 0, ["data"] = new JsonObject { ["list"] = children }, ["metadata"] = new JsonObject { ["_total"] = children.Count } });
            case "/1/clouddrive/file":
                var made = body!["file_name"]!.GetValue<string>() == QuarkClient.ShareFolderName ? ShareFolderFid : "dir" + ++_next;
                HasShareFolder = true;
                Drive[made] = (body["pdir_fid"]!.GetValue<string>(), body["file_name"]!.GetValue<string>(), true, 0);
                return Json(new JsonObject { ["code"] = 0, ["data"] = new JsonObject { ["fid"] = made } });
            case "/1/clouddrive/share/sharepage/save":
                var into = body!["to_pdir_fid"]!.GetValue<string>();
                var fids = new Dictionary<string, string> { [string.Empty] = into };
                foreach (var (rel, size) in SharedTree.OrderBy(kv => kv.Key.Length))
                {
                    var dir = rel.EndsWith('/');
                    var clean = rel.TrimEnd('/');
                    var cut = clean.LastIndexOf('/');
                    var fid = "s" + ++_next;
                    Drive[fid] = (fids[cut < 0 ? string.Empty : clean[..cut]], clean[(cut + 1)..], dir, size);
                    fids[clean] = fid;
                }

                return Json(new JsonObject { ["code"] = 0, ["data"] = new JsonObject { ["task_id"] = "task1" } });
            case "/1/clouddrive/file/move":
                foreach (var f in body!["filelist"]!.AsArray())
                {
                    var fid = f!.GetValue<string>();
                    Drive[fid] = Drive[fid] with { Parent = body["to_pdir_fid"]!.GetValue<string>() };
                }

                return Json(new JsonObject { ["code"] = 0, ["data"] = new JsonObject { ["task_id"] = "task3" } });
            case "/1/clouddrive/file/rename":
                var target = body!["fid"]!.GetValue<string>();
                var newName = body["file_name"]!.GetValue<string>();
                if (Drive.Any(kv => kv.Key != target && kv.Value.Parent == Drive[target].Parent && kv.Value.Name == newName))
                {
                    return Json(new JsonObject { ["status"] = 400, ["code"] = 23008, ["message"] = "file is doloading[存在同名文件]" }, HttpStatusCode.BadRequest);
                }

                Drive[target] = Drive[target] with { Name = newName };
                return Json(new JsonObject { ["code"] = 0 });
            case "/1/clouddrive/file/delete":
                foreach (var f in body!["filelist"]!.AsArray())
                {
                    var fid = f!.GetValue<string>();
                    Deleted.Add(Drive[fid].Name);
                    Drive.Remove(fid);
                }

                return Json(new JsonObject { ["code"] = 0, ["data"] = new JsonObject { ["task_id"] = "task2" } });
            case "/1/clouddrive/task":
                return Json(new JsonObject { ["code"] = 0, ["data"] = new JsonObject { ["status"] = TaskStatus, ["message"] = TaskStatus == 3 ? "容量不足" : null } });
            default:
                return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private static JsonObject Entry(string fid, string name, bool dir, long size, int? items) => new()
    {
        ["fid"] = fid, ["share_fid_token"] = "tok-" + fid, ["file_name"] = name, ["dir"] = dir, ["size"] = size, ["include_items"] = items,
    };

    private static string? Query(HttpRequestMessage r, string key) =>
        r.RequestUri!.Query.TrimStart('?').Split('&').Select(p => p.Split('=', 2)).FirstOrDefault(p => p[0] == key)?.ElementAtOrDefault(1);

    private static HttpResponseMessage Json(JsonNode node, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json") };
}

public sealed class QuarkTests
{
    private static (FakeQuark Fake, QuarkClient Client) Setup(string? cookie = null)
    {
        var fake = new FakeQuark();
        var client = new QuarkClient(new HttpClient(fake), () => cookie ?? fake.GoodCookie) { PollInterval = TimeSpan.Zero };
        return (fake, client);
    }

    [Theory]
    [InlineData("https://pan.quark.cn/s/dc5d99708d4f#/list/share", "dc5d99708d4f", "")]
    [InlineData("https://pan.quark.cn/s/fa38caec2886?pwd=sib3", "fa38caec2886", "sib3")]
    [InlineData("链接：https://pan.quark.cn/s/abc123 提取码：Xy9Z", "abc123", "Xy9Z")]
    public void ParsesShareLinks(string link, string id, string code)
    {
        Assert.True(QuarkClient.TryParseLink(link, out var shareId, out var passcode));
        Assert.Equal(id, shareId);
        Assert.Equal(code, passcode);
    }

    [Fact]
    public void RejectsOtherLinks()
    {
        Assert.False(QuarkClient.TryParseLink("https://pan.baidu.com/s/1abc", out _, out _));
        Assert.False(QuarkClient.TryParseLink(null, out _, out _));
    }

    [Fact]
    public void CleansPastedCookie() =>
        Assert.Equal("a=1; b=2", QuarkClient.CleanCookie("Cookie: a=1;\n b=2\r\n"));

    [Fact]
    public async Task OpensShareAndListsSubfolder()
    {
        var (_, client) = Setup();
        var share = await client.OpenAsync("https://pan.quark.cn/s/dc5d99708d4f", null, default);
        Assert.Equal("我们的蓝调时光", share.Title);
        var folder = Assert.Single(share.Entries);
        Assert.True(folder.IsDir);
        Assert.Equal(15, folder.Items);
        var files = await client.ListAsync(share, folder.Fid, default);
        Assert.Equal(new[] { "S01E01.mkv", "S01E02.mkv" }, files.Select(f => f.Name));
    }

    [Fact]
    public async Task SavesWholeShareIntoShareFolder()
    {
        var (fake, client) = Setup();
        var share = await client.OpenAsync("https://pan.quark.cn/s/dc5d99708d4f?pwd=abcd", null, default);
        Assert.Equal(1, await client.SaveAsync(share, default));
        var save = Assert.Single(fake.Bodies("/1/clouddrive/share/sharepage/save"))!;
        Assert.Equal("share-folder", save["to_pdir_fid"]!.GetValue<string>());
        Assert.Equal("f1", save["fid_list"]![0]!.GetValue<string>());
        Assert.Equal("tok-f1", save["fid_token_list"]![0]!.GetValue<string>());
        Assert.Equal("abcd", Assert.Single(fake.Bodies("/1/clouddrive/share/sharepage/token"))!["passcode"]!.GetValue<string>());
        Assert.Empty(fake.Bodies("/1/clouddrive/file"));
    }

    [Fact]
    public async Task CreatesShareFolderWhenMissing()
    {
        var (fake, client) = Setup();
        fake.HasShareFolder = false;
        var share = await client.OpenAsync("https://pan.quark.cn/s/x1", null, default);
        await client.SaveAsync(share, default);
        Assert.Equal(QuarkClient.ShareFolderName, Assert.Single(fake.Bodies("/1/clouddrive/file"))!["file_name"]!.GetValue<string>());
    }

    [Fact]
    public async Task ReportsFailedSave()
    {
        var (fake, client) = Setup();
        fake.TaskStatus = 3;
        var share = await client.OpenAsync("https://pan.quark.cn/s/x1", null, default);
        var ex = await Assert.ThrowsAsync<QuarkException>(() => client.SaveAsync(share, default));
        Assert.Contains("容量不足", ex.Message);
    }

    [Fact]
    public async Task ExplainsDeadShare()
    {
        var (fake, client) = Setup();
        fake.ShareError = "分享已取消";
        var ex = await Assert.ThrowsAsync<QuarkException>(() => client.OpenAsync("https://pan.quark.cn/s/x1", null, default));
        Assert.StartsWith("分享已失效", ex.Message);
        Assert.False(ex.CookieProblem);
    }

    [Fact]
    public async Task ExplainsBadOrMissingCookie()
    {
        var (_, client) = Setup("__pus=expired");
        var ex = await Assert.ThrowsAsync<QuarkException>(() => client.OpenAsync("https://pan.quark.cn/s/x1", null, default));
        Assert.True(ex.CookieProblem);
        Assert.True((await Assert.ThrowsAsync<QuarkException>(() => client.AccountAsync(default))).CookieProblem);

        var none = new QuarkClient(new HttpClient(new FakeQuark()), () => " ");
        Assert.False(none.HasCookie);
        Assert.True((await Assert.ThrowsAsync<QuarkException>(() => none.AccountAsync(default))).CookieProblem);
    }

    [Fact]
    public async Task AccountShowsNickname()
    {
        var (_, client) = Setup();
        Assert.Equal("夸父", await client.AccountAsync(default));
    }

    private static JsonObject Link(string url, string note, string? password = null, string date = "2026-12-05T10:00:00Z") =>
        new() { ["url"] = url, ["password"] = password, ["note"] = note, ["datetime"] = date, ["source"] = "tg:test" };

    [Fact]
    public async Task SearchKeepsMatchingQuarkLinksOnce()
    {
        var fake = new FakeQuark();
        fake.PanSouLinks = new JsonArray(
            Link("https://pan.quark.cn/s/aaa", "【标题】：我们的蓝调时光 (2026) 4K 全15集", date: "2026-12-04T00:00:00Z"),
            Link("https://pan.quark.cn/s/aaa?pwd=1111", "我们的蓝调时光 重复"),
            Link("https://pan.quark.cn/s/bbb", "我們的藍調時光 1080P", "b1b1", "2026-12-06T00:00:00Z"),
            Link("https://pan.quark.cn/s/ccc", "繁花视频号AI图书带货训练营"),
            Link("https://pan.baidu.com/s/ddd", "我们的蓝调时光 百度"),
            Link("https://pan.quark.cn/s/eee", "我们的蓝调时光 第二季"),
            Link("https://pan.quark.cn/s/fff", "我们的蓝调时光 (2026) 4K 全15集", date: "2026-11-01T00:00:00Z"));
        var search = new QuarkSearch(new HttpClient(fake), () => new Uri("http://pansou.local/"));
        var query = new MediaQuery { Kind = MediaKind.Series, Title = "我们的蓝调时光", AlternateTitles = new[] { "我們的藍調時光" }, Season = 1 };

        var links = await search.SearchAsync(query, refresh: false, default);

        Assert.Equal(new[] { "bbb", "aaa" }, links.Select(l => l.ShareId));
        Assert.Equal("我们的蓝调时光 (2026) 4K 全15集", links[1].Title);
        Assert.Equal(2160, links[1].Traits.Resolution);
        Assert.Equal("b1b1", search.Find("bbb")!.Passcode);
        var sent = fake.Bodies("/api/search").First()!;
        Assert.Equal("quark", sent["cloud_types"]![0]!.GetValue<string>());
    }

    [Theory]
    [InlineData("庆余年 第二季 (2024)", 2, true)]
    [InlineData("庆余年 第一季", 2, false)]
    [InlineData("庆余年(两季合集)【4K】", 2, true)]
    [InlineData("庆余年-有声书", 1, true)]
    [InlineData("余年", 1, false)]
    [InlineData("庆余年2 (2024) 4K 全集", 2, true)]
    [InlineData("庆余年2 (2024) 4K 全集", 1, false)]
    public void FiltersSeriesBySeason(string title, int season, bool keep)
    {
        var q = new MediaQuery { Kind = MediaKind.Series, Title = "庆余年", Season = season };
        Assert.Equal(keep, QuarkSearch.Matches(q, QuarkSearch.Names(q), title));
    }

    [Theory]
    [InlineData("沙丘2 (2024) 4K", true)]
    [InlineData("沙丘 (1984)", false)]
    [InlineData("Dune Part Two 2024 2160p", true)]
    public void FiltersMoviesByYear(string title, bool keep)
    {
        var q = new MediaQuery { Kind = MediaKind.Movie, Title = "沙丘2", OriginalTitle = "Dune: Part Two", AlternateTitles = new[] { "沙丘" }, Year = 2024 };
        Assert.Equal(keep, QuarkSearch.Matches(q, QuarkSearch.Names(q), title));
    }

    [Fact]
    public async Task SearchWithoutPanSouExplains()
    {
        var search = new QuarkSearch(new HttpClient(new FakeQuark()), () => null);
        var ex = await Assert.ThrowsAsync<QuarkException>(() => search.SearchAsync(new MediaQuery { Title = "x" }, false, default));
        Assert.Contains("PanSou", ex.Message);
    }

    [Fact]
    public void HandedOffTaskIsDoneAndRecordedOnce()
    {
        using var dir = new TempDir();
        var store = new JsonStore<TaskList>(Path.Combine(dir.Path, "state", "tasks.json"));
        var app = new FireFlyApp(store, new MacThunderDownloader(() => Path.Combine(dir.Path, "dl"), () => FireFly.Core.Rules.RulesLoader.LoadDefault(), (_, _) => Task.FromResult(0), (_, _) => Task.CompletedTask));
        var query = new MediaQuery { Kind = MediaKind.Series, Title = "我们的蓝调时光", Season = 1 };
        var release = new Release { InfoHash = "dc5d99708d4f", Name = "我们的蓝调时光", SizeBytes = 92_300_000_000 };

        var first = app.AddHandedOff(query, release, Downloaders.Quark, "已存到夸克");
        var again = app.AddHandedOff(query, release, Downloaders.Quark, "又存了一次");

        Assert.Equal(first.Id, again.Id);
        var task = Assert.Single(app.ListTasks());
        Assert.Equal(TaskState.Done, task.State);
        Assert.False(task.IsActive);
        Assert.Equal("quark", task.Downloader);
        Assert.Equal("又存了一次", task.Message);
        Assert.True(app.Dismiss(task.Id, cancel: true));
        Assert.Empty(app.ListTasks());
    }

    [Fact]
    public async Task SavesIntoCleanFolderAndRemovesJunk()
    {
        var (fake, client) = Setup();
        var rules = FireFly.Core.Rules.RulesLoader.LoadDefault();
        var share = await client.OpenAsync("https://pan.quark.cn/s/zoo", null, default);
        var query = new MediaQuery { Kind = MediaKind.Movie, Title = "疯狂动物城", Year = 2016 };

        var saved = await client.SaveAsync(share, QuarkNames.Folder(query), default);
        Assert.Equal("疯狂动物城 (2016)", saved.FolderName);
        Assert.Equal(("share-folder", "疯狂动物城 (2016)"), (fake.Drive[saved.FolderFid].Parent, fake.Drive[saved.FolderFid].Name));

        var tree = await client.TreeAsync(saved.FolderFid, default);
        var (delete, kept) = QuarkJunk.Plan(tree, rules);
        Assert.Equal(1, kept);
        Assert.Equal(new[] { "FK动z物z城 4K/Sample", "FK动z物z城 4K/zootopia.sample.mkv", "FK动z物z城 4K/扫码领会员.mp4", "FK动z物z城 4K/更多资源.txt" },
            delete.Select(d => d.Path).OrderBy(p => p, StringComparer.Ordinal));

        await client.DeleteAsync(delete.Select(d => d.Fid).ToList(), default);
        var left = (await client.TreeAsync(saved.FolderFid, default)).Select(f => f.Path).OrderBy(p => p, StringComparer.Ordinal);
        Assert.Equal(new[] { "FK动z物z城 4K", "FK动z物z城 4K/Zootopia.2016.2160p.chs.ass", "FK动z物z城 4K/Zootopia.2016.2160p.mkv" }, left);

        // 再存一次同一部：用已有的文件夹，不重复新建
        var again = await client.SaveAsync(share, "疯狂动物城 (2016)", default);
        Assert.Equal(saved.FolderFid, again.FolderFid);
    }

    [Fact]
    public void KeepsEverythingWhenNoRealVideoIsLeft()
    {
        var rules = FireFly.Core.Rules.RulesLoader.LoadDefault();
        var tree = new[] { new QuarkFile("a", "x/trailer.mkv", false, 5_000_000), new QuarkFile("b", "x/readme.txt", false, 10) };
        var (delete, kept) = QuarkJunk.Plan(tree, rules);
        Assert.Empty(delete);
        Assert.Equal(0, kept);
    }

    [Theory]
    [InlineData("Movie/Zootopia.2016.mkv", false, 9_000_000_000, false)]
    [InlineData("Movie/Zootopia.2016.chs.srt", false, 40_000, false)]
    [InlineData("Movie/Zootopia.2016-sample.mkv", false, 9_000_000_000, true)]
    [InlineData("Movie/广告.mp4", false, 300_000_000, true)]
    [InlineData("Movie/tiny.mp4", false, 50_000_000, true)]
    [InlineData("Movie/封面.jpg", false, 200_000, true)]
    [InlineData("Movie/Samples", true, 0, true)]
    [InlineData("Movie/Season 1", true, 0, false)]
    [InlineData("Movie/Trailers/x.mkv", false, 900_000_000, true)]
    public void ClassifiesJunk(string path, bool dir, long size, bool junk) =>
        Assert.Equal(junk, QuarkJunk.IsJunk(path, dir, size, FireFly.Core.Rules.RulesLoader.LoadDefault()));

    [Theory]
    [InlineData("FK动z物z城 4K", "疯狂动物城", 1)]
    [InlineData("疯狂动物城 2016", "疯狂动物城", 2)]
    [InlineData("漫·长·的·季·节", "漫长的季节", 2)]
    [InlineData("漫x长x的x季x节", "漫长的季节", 1)]
    [InlineData("动物世界", "疯狂动物城", 0)]
    [InlineData("城市动物", "疯狂动物城", 0)]
    [InlineData("疯狂动物城2", "疯狂动物城", 0)]
    [InlineData("疯狂动物城 2 (2025)", "疯狂动物城", 0)]
    [InlineData("疯狂动物城 2016 4K", "疯狂动物城", 2)]
    public void MatchesGarbledNames(string title, string name, int expected)
    {
        var q = new MediaQuery { Kind = MediaKind.Movie, Title = name };
        Assert.Equal(expected, QuarkSearch.Match(q, QuarkSearch.Names(q), title));
    }

    [Fact]
    public void NamesFoldersForAutoOrganizer()
    {
        var show = new MediaQuery { Kind = MediaKind.Series, Title = "我们的蓝调时光", Year = 2026, Season = 1 };
        Assert.Equal("我们的蓝调时光 (2026)", QuarkNames.Folder(show));
        Assert.Equal("我们的蓝调时光 (2026)/Season 01", QuarkNames.Target(show));
        Assert.Equal("Mission Impossible (2025)", QuarkClient.FolderSafe("Mission: Impossible (2025)").Replace("  ", " "));
    }

    private static QuarkFile F(string path, long size = 0) => new("fid:" + path, path, false, size);

    private static QuarkFile D(string path) => new("fid:" + path, path, true, 0);

    private static string Describe(QuarkLayoutPlan p) =>
        string.Join("; ", p.Moves.Select(m => $"{m.File.Path} -> {(m.Folder.Length == 0 ? "." : m.Folder)}/{m.NewName ?? "="}"))
        + " | delete: " + string.Join(", ", p.Delete.Select(d => d.Path));

    [Fact]
    public void MovieGetsEmbyNameAndWrapperIsRemoved()
    {
        var q = new MediaQuery { Kind = MediaKind.Movie, Title = "调音师", Year = 2026 };
        var tree = new[]
        {
            D("调音师 2026 4K"), F("调音师 2026 4K/2025.2160p.mp4", 30_000_000_000), F("调音师 2026 4K/2025.2160p.chs.srt", 60_000),
            D("调音师 2026 4K/广告位招租 加V"), F("调音师 2026 4K/更多资源.txt", 100), D("关注公众号"),
        };
        var plan = QuarkLayout.Plan(q, tree, FireFly.Core.Rules.RulesLoader.LoadDefault());
        Assert.Equal("调音师 2026 4K/2025.2160p.mp4 -> ./调音师 (2026).mp4; 调音师 2026 4K/2025.2160p.chs.srt -> ./调音师 (2026).chs.srt | delete: 调音师 2026 4K, 关注公众号", Describe(plan));
        Assert.Empty(plan.Folders);
    }

    [Fact]
    public void EpisodesGoIntoSeasonFolderWithShowName()
    {
        var q = new MediaQuery { Kind = MediaKind.Series, Title = "我们的蓝调时光", Year = 2026, Season = 1 };
        var tree = new[]
        {
            D("我·们·的·蓝·调·时·光 (2026)"), D("我·们·的·蓝·调·时·光 (2026)/4K"),
            F("我·们·的·蓝·调·时·光 (2026)/4K/01.mp4", 1_000_000_000), F("我·们·的·蓝·调·时·光 (2026)/4K/02.mp4", 1_100_000_000),
            F("我·们·的·蓝·调·时·光 (2026)/海报.jpg", 300_000), D("我·们·的·蓝·调·时·光 (2026)/Sample"), F("我·们·的·蓝·调·时·光 (2026)/Sample/s.mp4", 200_000_000),
        };
        var plan = QuarkLayout.Plan(q, tree, FireFly.Core.Rules.RulesLoader.LoadDefault());
        Assert.Equal(new[] { "Season 01" }, plan.Folders);
        Assert.Equal("我·们·的·蓝·调·时·光 (2026)/4K/01.mp4 -> Season 01/我们的蓝调时光 S01E01.mp4; 我·们·的·蓝·调·时·光 (2026)/4K/02.mp4 -> Season 01/我们的蓝调时光 S01E02.mp4 | delete: 我·们·的·蓝·调·时·光 (2026)", Describe(plan));
    }

    [Fact]
    public void SeasonsComeFromFileNamesOrFolders()
    {
        var q = new MediaQuery { Kind = MediaKind.Series, Title = "庆余年", Year = 2019, Season = 1 };
        var tree = new[]
        {
            D("庆余年 合集"), D("庆余年 合集/Season 1"), F("庆余年 合集/Season 1/Joy.of.Life.S01E03.2160p.mkv", 3_000_000_000),
            D("庆余年 合集/第二季"), F("庆余年 合集/第二季/第05集.mkv", 3_000_000_000), F("庆余年 合集/第二季/第05集.chs.ass", 50_000),
            F("庆余年 合集/彩蛋.mkv", 900_000_000),
        };
        var plan = QuarkLayout.Plan(q, tree, FireFly.Core.Rules.RulesLoader.LoadDefault());
        Assert.Equal(new[] { "Season 01", "Season 02" }, plan.Folders.OrderBy(f => f));
        var d = Describe(plan);
        Assert.Contains("Season 1/Joy.of.Life.S01E03.2160p.mkv -> Season 01/庆余年 S01E03.mkv", d);
        Assert.Contains("第二季/第05集.mkv -> Season 02/庆余年 S02E05.mkv", d);
        Assert.Contains("第二季/第05集.chs.ass -> Season 02/庆余年 S02E05.chs.ass", d);
        Assert.Contains("庆余年 合集/彩蛋.mkv -> Season 01/=", d);
        Assert.EndsWith("delete: 庆余年 合集", d);
    }

    [Fact]
    public void SavingAgainKeepsWhatIsAlreadyArranged()
    {
        var q = new MediaQuery { Kind = MediaKind.Series, Title = "我们的蓝调时光", Year = 2026, Season = 1 };
        var tree = new[]
        {
            D("Season 01"), F("Season 01/我们的蓝调时光 S01E01.mp4", 1_000_000_000),
            D("新的分享"), F("新的分享/我们的蓝调时光.S01E01.2160p.mkv", 6_000_000_000), F("新的分享/我们的蓝调时光.S01E02.2160p.mkv", 6_000_000_000),
        };
        Array.Reverse(tree);
        var plan = QuarkLayout.Plan(q, tree, FireFly.Core.Rules.RulesLoader.LoadDefault());
        Assert.Equal("新的分享/我们的蓝调时光.S01E01.2160p.mkv -> Season 01/=; 新的分享/我们的蓝调时光.S01E02.2160p.mkv -> Season 01/我们的蓝调时光 S01E02.mkv | delete: 新的分享", Describe(plan));
    }

    [Fact]
    public void NoRealVideoMeansNoChanges()
    {
        var q = new MediaQuery { Kind = MediaKind.Movie, Title = "x", Year = 2020 };
        var plan = QuarkLayout.Plan(q, new[] { D("a"), F("a/cover.jpg", 1000), F("a/trailer.mp4", 50_000_000) }, FireFly.Core.Rules.RulesLoader.LoadDefault());
        Assert.Same(QuarkLayoutPlan.Nothing, plan);
    }

    [Fact]
    public async Task MovesAndRenamesInDrive()
    {
        var (fake, client) = Setup();
        var share = await client.OpenAsync("https://pan.quark.cn/s/zoo", null, default);
        var saved = await client.SaveAsync(share, "疯狂动物城 (2016)", default);
        var tree = await client.TreeAsync(saved.FolderFid, default);
        var video = tree.Single(f => f.Path.EndsWith("2160p.mkv", StringComparison.Ordinal));
        await client.MoveAsync(new[] { video.Fid }, saved.FolderFid, default);
        await client.RenameAsync(video.Fid, "疯狂动物城 (2016).mkv", default);
        Assert.Equal((saved.FolderFid, "疯狂动物城 (2016).mkv"), (fake.Drive[video.Fid].Parent, fake.Drive[video.Fid].Name));
        var other = tree.First(f => f.Path.EndsWith(".txt", StringComparison.Ordinal));
        await client.MoveAsync(new[] { other.Fid }, saved.FolderFid, default);
        await Assert.ThrowsAsync<QuarkException>(() => client.RenameAsync(other.Fid, "疯狂动物城 (2016).mkv", default));
    }

    private static string PathOf(FakeQuark fake, string fid)
    {
        var parts = new List<string>();
        while (fid != "0" && fake.Drive.TryGetValue(fid, out var e))
        {
            parts.Insert(0, e.Name);
            fid = e.Parent;
        }

        return fid == "0" ? string.Join("/", parts) : "(orphan)";
    }

    private static List<string> Files(FakeQuark fake, string prefix) =>
        fake.Drive.Keys.Select(k => PathOf(fake, k)).Where(p => p.StartsWith(prefix, StringComparison.Ordinal)).OrderBy(p => p, StringComparer.Ordinal).ToList();

    private static async Task<QuarkShare> OpenShare(QuarkClient client) =>
        await client.OpenAsync("https://pan.quark.cn/s/dc5d99708d4f", null, default);

    [Fact]
    public async Task StagedSaveMovesWholeFolderIntoShareWhenNew()
    {
        var (fake, client) = Setup();
        fake.SharedTree = new() { ["4K/"] = 0, ["4K/S01E01.mkv"] = 5_000_000_000, ["4K/S01E02.mkv"] = 5_000_000_000 };
        var staged = await client.SaveStagedAsync(await OpenShare(client), "蓝调 (2026)", default);
        Assert.StartsWith(QuarkClient.StagingFolderName + "/dc5d99708d4f/蓝调 (2026)", PathOf(fake, staged.FolderFid));
        Assert.Null(await client.FindSharedFolderAsync("蓝调 (2026)", default));

        var published = await client.PublishAsync(staged, default);
        Assert.True(published.Created);
        Assert.Equal(new[] { "蓝调 (2026)/4K" }, published.Owned.Select(o => o.Path));
        Assert.Equal(QuarkClient.ShareFolderName + "/蓝调 (2026)/4K/S01E02.mkv", Files(fake, QuarkClient.ShareFolderName + "/蓝调").Last());
        // 暂存区里这次用的文件夹删掉了
        Assert.Empty(Files(fake, QuarkClient.StagingFolderName + "/dc5d99708d4f"));
    }

    [Fact]
    public async Task StagedSaveMergesIntoExistingShowFolder()
    {
        var (fake, client) = Setup();
        fake.Drive["show"] = (fake.ShareFolderFid, "蓝调 (2026)", true, 0);
        fake.Drive["s1"] = ("show", "Season 01", true, 0);
        fake.Drive["e1"] = ("s1", "蓝调 S01E01.mkv", false, 5);
        fake.SharedTree = new()
        {
            ["Season 01/"] = 0, ["Season 01/蓝调 S01E01.mkv"] = 5, ["Season 01/蓝调 S01E02.mkv"] = 5,
            ["Season 02/"] = 0, ["Season 02/蓝调 S02E01.mkv"] = 5,
        };
        var staged = await client.SaveStagedAsync(await OpenShare(client), "蓝调 (2026)", default);
        var published = await client.PublishAsync(staged, default);

        Assert.False(published.Created);
        Assert.Equal(1, published.Skipped);
        Assert.Equal(new[] { "蓝调 (2026)/Season 01/蓝调 S01E02.mkv", "蓝调 (2026)/Season 02" }, published.Owned.Select(o => o.Path).OrderBy(p => p, StringComparer.Ordinal));
        var share = QuarkClient.ShareFolderName + "/蓝调 (2026)";
        Assert.Equal(new[]
        {
            share, share + "/Season 01", share + "/Season 01/蓝调 S01E01.mkv", share + "/Season 01/蓝调 S01E02.mkv", share + "/Season 02", share + "/Season 02/蓝调 S02E01.mkv",
        }, Files(fake, share));
        Assert.Equal("e1", fake.Drive.Single(kv => PathOf(fake, kv.Key) == share + "/Season 01/蓝调 S01E01.mkv").Key);
    }

    [Fact]
    public async Task StagedSaveClearsLeftoversFromAnEarlierTry()
    {
        var (fake, client) = Setup();
        var first = await client.SaveStagedAsync(await OpenShare(client), "蓝调 (2026)", default);
        var second = await client.SaveStagedAsync(await OpenShare(client), "蓝调 (2026)", default);
        Assert.NotEqual(first.FolderFid, second.FolderFid);
        Assert.Contains("蓝调 (2026)", fake.Deleted);
    }

    [Fact]
    public void EpisodesComeFromArrangedNames()
    {
        var eps = QuarkCleanup.Episodes(new[] { "Season 01/蓝调 S01E01.mkv", "Season 01/蓝调 S01E01.mp4", "Season 02/蓝调 S02E10.mkv", "Season 01/extra.mkv" });
        Assert.Equal(new[] { "1x1", "2x10" }, eps.Select(e => e[0] + "x" + e[1]));
    }

    [Fact]
    public void MovieCountsOnlyWhenAddedAfterSaving()
    {
        var saved = DateTimeOffset.Parse("2026-12-08T10:00:00Z");
        var item = new QuarkCleanupItem { SavedAt = saved };
        Assert.False(QuarkCleanup.MovieInEmby(item, null));
        Assert.False(QuarkCleanup.MovieInEmby(item, saved.AddDays(-30)));
        Assert.True(QuarkCleanup.MovieInEmby(item, saved.AddHours(2)));
    }

    [Fact]
    public void EpisodesCountWhenAllPresentAndOneIsNew()
    {
        var saved = DateTimeOffset.Parse("2026-12-08T10:00:00Z");
        var item = new QuarkCleanupItem { SavedAt = saved, Episodes = new() { new[] { 2, 1 }, new[] { 2, 2 } } };
        var old = saved.AddDays(-100);
        var later = saved.AddHours(3);
        Assert.False(QuarkCleanup.EpisodesInEmby(item, new[] { new EmbyEpisode(2, 1, null, later) }));
        Assert.False(QuarkCleanup.EpisodesInEmby(item, new[] { new EmbyEpisode(2, 1, null, old), new EmbyEpisode(2, 2, null, old) }));
        Assert.True(QuarkCleanup.EpisodesInEmby(item, new[] { new EmbyEpisode(1, 1, null, old), new EmbyEpisode(2, 1, 2, later) }));
        Assert.False(QuarkCleanup.EpisodesInEmby(new QuarkCleanupItem { SavedAt = saved }, new[] { new EmbyEpisode(2, 1, null, later) }));
    }

    [Fact]
    public void EmptyFoldersAreTheTopMostOnesWithoutFiles()
    {
        var tree = new[] { D("Season 01"), F("Season 01/a S01E01.mkv"), D("Season 02"), D("Season 02/sub"), D("Season 03") };
        Assert.Equal(new[] { "Season 02", "Season 03" }, QuarkCleanup.EmptyFolders(tree).Select(f => f.Path));
    }

    [Theory]
    [InlineData("en", "通灵男孩诺曼 (2012) 英语原声")]
    [InlineData("ja", "通灵男孩诺曼 (2012) 日语原声")]
    [InlineData("zh", "通灵男孩诺曼 (2012) 华语电影")]
    [InlineData("cn", "通灵男孩诺曼 (2012) 华语电影")]
    [InlineData("es", "通灵男孩诺曼 (2012)")]
    [InlineData(null, "通灵男孩诺曼 (2012)")]
    public void MovieFolderCarriesLanguageHintForAutoOrganizer(string? language, string folder)
    {
        var q = new MediaQuery { Kind = MediaKind.Movie, Title = "通灵男孩诺曼", Year = 2012, OriginalLanguage = language };
        Assert.Equal(folder, QuarkNames.Folder(q));
    }

    [Theory]
    [InlineData(MediaKind.Movie, "en", "ParaNorman", true, null, "ParaNorman (2012) 儿童电影")]
    [InlineData(MediaKind.Movie, "en", "ParaNorman", false, null, "ParaNorman (2012)")]
    [InlineData(MediaKind.Movie, "ja", "Spirited Away", false, null, "Spirited Away (2012)")]
    [InlineData(MediaKind.Movie, "zh", "The Wandering Earth", false, null, "通灵男孩诺曼 (2012) 华语电影")]
    [InlineData(MediaKind.Movie, "zh", null, true, null, "通灵男孩诺曼 (2012) 儿童电影")]
    [InlineData(MediaKind.Movie, "en", "ParaNorman", true, "通灵男孩诺曼 (2012)", "通灵男孩诺曼 (2012)")]
    [InlineData(MediaKind.Series, "en", "ParaNorman", false, null, "ParaNorman (2012) 外语/Season 01")]
    [InlineData(MediaKind.Series, "en", "ParaNorman", true, null, "ParaNorman (2012) 儿童/Season 01")]
    [InlineData(MediaKind.Series, "zh", "X", false, null, "通灵男孩诺曼 (2012) 华语/Season 01")]
    [InlineData(MediaKind.Series, "en", "ParaNorman", false, "黑镜", "黑镜/Season 01")]
    [InlineData(MediaKind.Series, null, null, null, null, "通灵男孩诺曼 (2012)/Season 01")]
    public void FolderUsesEnglishNameLibraryNameAndCategoryTag(MediaKind kind, string? language, string? english, bool? kids, string? library, string target)
    {
        var q = new MediaQuery { Kind = kind, Title = "通灵男孩诺曼", Year = 2012, Season = kind == MediaKind.Series ? 1 : null, OriginalLanguage = language, EnglishTitle = english, Kids = kids, LibraryFolder = library };
        Assert.Equal(target, QuarkNames.Target(q));
    }

    [Fact]
    public void LayoutNamesFilesWithTheFolderTitle()
    {
        var show = new MediaQuery { Kind = MediaKind.Series, Title = "黑镜", Year = 2011, Season = 2, OriginalLanguage = "en", EnglishTitle = "Black Mirror", Kids = false };
        Assert.Equal("Black Mirror", QuarkNames.Layout(show).Title);
        Assert.Equal("黑镜", QuarkNames.Layout(show with { LibraryFolder = "黑镜 (2011)" }).Title);
        var plan = QuarkLayout.Plan(QuarkNames.Layout(show), new[] { F("x/01.mkv", 1_000_000_000) }, FireFly.Core.Rules.RulesLoader.LoadDefault());
        Assert.Equal("Black Mirror S02E01.mkv", plan.Moves.Single().NewName);
    }

    [Theory]
    [InlineData("ja", "千と千尋の神隠し", "Spirited Away")]
    [InlineData("en", "ParaNorman", "ParaNorman")]
    public void TmdbGivesEnglishTitleAndLanguage(string language, string original, string english)
    {
        var usTitle = language == "en" ? string.Empty : english;
        var json = "{\"original_title\":\"" + original + "\",\"original_language\":\"" + language + "\",\"genres\":[{\"id\":16},{\"id\":10751}],"
            + "\"translations\":{\"translations\":["
            + "{\"iso_639_1\":\"en\",\"iso_3166_1\":\"GB\",\"data\":{\"title\":\"\"}},"
            + "{\"iso_639_1\":\"en\",\"iso_3166_1\":\"US\",\"data\":{\"title\":\"" + usTitle + "\"}},"
            + "{\"iso_639_1\":\"zh\",\"iso_3166_1\":\"CN\",\"data\":{\"title\":\"千与千寻\"}}]}}";
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var names = FireFly.Core.Metadata.TmdbClient.ParseNames(MediaKind.Movie, doc.RootElement);
        Assert.Equal(english, names.EnglishTitle);
        Assert.Equal(language, names.OriginalLanguage);
        Assert.Contains(10751, names.Genres);
    }
}

