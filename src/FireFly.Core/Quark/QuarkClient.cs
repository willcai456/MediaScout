using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FireFly.Core.Quark;

/// <summary>夸克网盘出错：Cookie 没填 / 过期、链接失效、保存失败等。Message 直接给用户看。</summary>
public sealed class QuarkException : Exception
{
    public QuarkException(string message, bool cookieProblem = false) : base(message) => CookieProblem = cookieProblem;

    /// <summary>需要重新填 Cookie。</summary>
    public bool CookieProblem { get; }
}

/// <summary>分享里的一项（文件或文件夹）。</summary>
public sealed record QuarkEntry(string Fid, string Token, string Name, bool IsDir, long Size, int? Items);

/// <summary>自己网盘里的一项；Path 是相对于列出的那个文件夹的路径（/ 分隔）。</summary>
public sealed record QuarkFile(string Fid, string Path, bool IsDir, long Size);

/// <summary>存好了：存进了「来自：分享」里的哪个文件夹。</summary>
public sealed record QuarkSaved(string FolderFid, string FolderName, string? HolderFid = null);

/// <summary>移进「来自：分享」的一项：fid 和它在「来自：分享」里的路径（如 剧名 (2020)/Season 02）。</summary>
public sealed record QuarkOwned(string Fid, string Path);

/// <summary>
/// 暂存区整理好的内容移进「来自：分享」后的结果。Created = 片名文件夹是这次新建的（之前没有）；
/// Owned = 这次移进去的东西；Skipped = 已经有同名文件、没移进去的个数。
/// </summary>
public sealed record QuarkPublished(string Folder, bool Created, IReadOnlyList<QuarkOwned> Owned, int Skipped);

/// <summary>打开的分享：保存时要用 stoken。</summary>
public sealed record QuarkShare(string ShareId, string Passcode, string Stoken, string? Title, IReadOnlyList<QuarkEntry> Entries);

/// <summary>
/// 夸克网盘网页版接口（非公开，和 quark-auto-save 等开源工具用的同一套）。用浏览器里登录后的 Cookie。
/// 只做这些事：看分享里有什么、把整个分享存进"来自：分享"（可以放进一个按片名起的文件夹）、
/// 删掉刚存进来的那份里的无用文件、确认 Cookie 有效。不下载，也不动网盘里别的东西。
/// </summary>
public sealed partial class QuarkClient
{
    public const string ShareFolderName = "来自：分享";

    /// <summary>
    /// 网盘根目录下的暂存区：先存到这里整理好，再一次移进「来自：分享」，
    /// AutoOrganizer 每 30 分钟检查一次时不会看到整理到一半的文件夹。
    /// </summary>
    public const string StagingFolderName = "Media Scout 暂存";

    private const string Api = "https://drive-pc.quark.cn/1/clouddrive";
    private const string UserAgent = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) "
        + "quark-cloud-drive/3.14.2 Chrome/112.0.5615.165 Electron/24.1.3.8 Safari/537.36 Channel/pckk_other_ch";

    private readonly HttpClient _http;
    private readonly Func<string?> _cookie;

    /// <summary>测试用：存完之后轮询保存任务的间隔。</summary>
    internal TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);

    public QuarkClient(HttpClient http, Func<string?> cookie)
    {
        _http = http;
        _cookie = cookie;
    }

    public bool HasCookie => !string.IsNullOrWhiteSpace(_cookie());

    /// <summary>认得的分享链接：pan.quark.cn/s/&lt;id&gt;，可带 ?pwd= 或"提取码"。</summary>
    public static bool TryParseLink(string? link, out string shareId, out string passcode)
    {
        shareId = passcode = string.Empty;
        var m = LinkRegex().Match(link ?? string.Empty);
        if (!m.Success)
        {
            return false;
        }

        shareId = m.Groups[1].Value;
        var p = PasscodeRegex().Match(link!);
        passcode = p.Success ? p.Groups[1].Value : string.Empty;
        return true;
    }

    /// <summary>Cookie 对应的夸克账号昵称；Cookie 无效时抛 QuarkException。</summary>
    public async Task<string> AccountAsync(CancellationToken ct)
    {
        using var req = Request(HttpMethod.Get, "https://pan.quark.cn/account/info?fr=pc&platform=pc");
        using var resp = await SendAsync(req, ct).ConfigureAwait(false);
        var json = await ReadAsync(resp, ct).ConfigureAwait(false);
        var data = json?["data"];
        if (data is not JsonObject)
        {
            throw new QuarkException("夸克 Cookie 无效或已过期，请在设置里重新粘贴", cookieProblem: true);
        }

        return data["nickname"]?.GetValue<string>() is { Length: > 0 } name ? name : "（没有昵称）";
    }

    /// <summary>打开分享，列出第一层。passcode 为空时用链接里带的提取码。</summary>
    public async Task<QuarkShare> OpenAsync(string link, string? passcode, CancellationToken ct)
    {
        if (!TryParseLink(link, out var shareId, out var linkCode))
        {
            throw new QuarkException("不是夸克网盘的分享链接");
        }

        var code = string.IsNullOrWhiteSpace(passcode) ? linkCode : passcode.Trim();
        var token = await CallAsync(HttpMethod.Post, "/share/sharepage/token", null, new JsonObject { ["pwd_id"] = shareId, ["passcode"] = code }, ct).ConfigureAwait(false);
        var stoken = token["data"]?["stoken"]?.GetValue<string>();
        if (string.IsNullOrEmpty(stoken))
        {
            throw new QuarkException("夸克没有返回分享凭证，链接可能已失效");
        }

        var (entries, title) = await ListPageAsync(shareId, stoken, "0", fetchShare: true, ct).ConfigureAwait(false);
        return new QuarkShare(shareId, code, stoken, title, entries);
    }

    /// <summary>列出分享里某个文件夹的内容（预览时点开子文件夹）。</summary>
    public async Task<IReadOnlyList<QuarkEntry>> ListAsync(QuarkShare share, string folderFid, CancellationToken ct) =>
        (await ListPageAsync(share.ShareId, share.Stoken, folderFid, fetchShare: false, ct).ConfigureAwait(false)).Entries;

    /// <summary>把分享第一层的全部内容存进网盘根目录的"来自：分享"（没有就新建），等夸克确认存好。返回存了几项。</summary>
    public async Task<int> SaveAsync(QuarkShare share, CancellationToken ct)
    {
        await SaveIntoAsync(share, await ShareFolderAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        return share.Entries.Count;
    }

    /// <summary>
    /// 在"来自：分享"里建一个叫 folderName 的文件夹（已有就用它），把分享第一层的全部内容存进去。
    /// AutoOrganizer 按这个文件夹名识别是哪部片，所以分享者打乱的名字不影响整理。
    /// </summary>
    public async Task<QuarkSaved> SaveAsync(QuarkShare share, string folderName, CancellationToken ct)
    {
        var name = FolderSafe(folderName);
        var shareFolder = await ShareFolderAsync(ct).ConfigureAwait(false);
        var target = await EnsureFolderAsync(shareFolder, name, ct).ConfigureAwait(false);
        await SaveIntoAsync(share, target, ct).ConfigureAwait(false);
        return new QuarkSaved(target, name);
    }

    /// <summary>
    /// 存进暂存区「Media Scout 暂存/分享ID/片名 (年份)」。同一个分享上次没整理完留下的东西先删掉。
    /// 之后用 TreeAsync 整理、PublishAsync 移进「来自：分享」。
    /// </summary>
    public async Task<QuarkSaved> SaveStagedAsync(QuarkShare share, string folderName, CancellationToken ct)
    {
        var name = FolderSafe(folderName);
        var staging = await EnsureFolderAsync("0", StagingFolderName, ct).ConfigureAwait(false);
        var holder = await EnsureFolderAsync(staging, FolderSafe(share.ShareId), ct).ConfigureAwait(false);
        var leftovers = await ListOwnAsync(holder, ct).ConfigureAwait(false);
        await DeleteAsync(leftovers.Select(l => l.Fid).ToList(), ct).ConfigureAwait(false);
        var target = await EnsureFolderAsync(holder, name, ct).ConfigureAwait(false);
        await SaveIntoAsync(share, target, ct).ConfigureAwait(false);
        return new QuarkSaved(target, name, holder);
    }

    /// <summary>
    /// 把暂存区整理好的片名文件夹移进「来自：分享」。那里还没有同名文件夹时整个移过去（一步完成）；
    /// 已经有了（如同一部剧之前存过别的季）就合并进去：同名文件夹逐层合并，同名文件保留原有的那份。
    /// 最后删掉暂存区里这次用的文件夹。
    /// </summary>
    public async Task<QuarkPublished> PublishAsync(QuarkSaved staged, CancellationToken ct)
    {
        var shareFolder = await ShareFolderAsync(ct).ConfigureAwait(false);
        var existing = (await ListOwnAsync(shareFolder, ct).ConfigureAwait(false)).FirstOrDefault(f => f.IsDir && f.Name == staged.FolderName);
        var owned = new List<QuarkOwned>();
        var skipped = 0;
        var created = existing.Fid is null;
        if (created)
        {
            var top = await ListOwnAsync(staged.FolderFid, ct).ConfigureAwait(false);
            await MoveAsync([staged.FolderFid], shareFolder, ct).ConfigureAwait(false);
            owned.AddRange(top.Select(t => new QuarkOwned(t.Fid, staged.FolderName + "/" + t.Name)));
        }
        else
        {
            skipped = await MergeAsync(staged.FolderFid, existing.Fid!, staged.FolderName, owned, ct).ConfigureAwait(false);
        }

        if (staged.HolderFid is not null)
        {
            await DeleteAsync([staged.HolderFid], ct).ConfigureAwait(false);
        }

        return new QuarkPublished(staged.FolderName, created, owned, skipped);
    }

    private async Task<int> MergeAsync(string from, string into, string path, List<QuarkOwned> owned, CancellationToken ct)
    {
        var have = (await ListOwnAsync(into, ct).ConfigureAwait(false)).GroupBy(h => h.Name).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var moves = new List<string>();
        var skipped = 0;
        foreach (var child in await ListOwnAsync(from, ct).ConfigureAwait(false))
        {
            if (have.TryGetValue(child.Name, out var h))
            {
                skipped += child.IsDir && h.IsDir
                    ? await MergeAsync(child.Fid, h.Fid, path + "/" + child.Name, owned, ct).ConfigureAwait(false)
                    : 1;
                continue;
            }

            moves.Add(child.Fid);
            owned.Add(new QuarkOwned(child.Fid, path + "/" + child.Name));
        }

        await MoveAsync(moves, into, ct).ConfigureAwait(false);
        return skipped;
    }

    /// <summary>「来自：分享」里叫 name 的文件夹的 fid；没有返回 null（不新建）。</summary>
    public async Task<string?> FindSharedFolderAsync(string name, CancellationToken ct)
    {
        var shareFolder = await ShareFolderAsync(ct).ConfigureAwait(false);
        return (await ListOwnAsync(shareFolder, ct).ConfigureAwait(false)).FirstOrDefault(f => f.IsDir && f.Name == name).Fid;
    }

    /// <summary>夸克文件名不能有 / \ : * ? " &lt; &gt; |，也不要太长。</summary>
    internal static string FolderSafe(string name)
    {
        var cleaned = new string(name.Select(c => "/\\:*?\"<>|".Contains(c) || char.IsControl(c) ? ' ' : c).ToArray());
        cleaned = string.Join(' ', cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim().TrimEnd('.');
        if (cleaned.Length > 100)
        {
            cleaned = cleaned[..100].Trim();
        }

        return cleaned.Length == 0 ? "Media Scout" : cleaned;
    }

    /// <summary>
    /// 列出自己网盘里一个文件夹下的全部内容（含子文件夹），最多 depth 层、limit 项。
    /// </summary>
    public async Task<IReadOnlyList<QuarkFile>> TreeAsync(string folderFid, CancellationToken ct, int depth = 8, int limit = 3000)
    {
        var all = new List<QuarkFile>();
        var queue = new Queue<(string Fid, string Path, int Level)>();
        queue.Enqueue((folderFid, string.Empty, 0));
        while (queue.Count > 0 && all.Count < limit)
        {
            var (fid, path, level) = queue.Dequeue();
            foreach (var f in await ListOwnAsync(fid, ct).ConfigureAwait(false))
            {
                var item = new QuarkFile(f.Fid, path.Length == 0 ? f.Name : path + "/" + f.Name, f.IsDir, f.Size);
                all.Add(item);
                if (item.IsDir && level + 1 < depth)
                {
                    queue.Enqueue((item.Fid, item.Path, level + 1));
                }
            }
        }

        return all;
    }

    /// <summary>删除自己网盘里的文件 / 文件夹（夸克把它们放进回收站），等夸克确认。</summary>
    public async Task DeleteAsync(IReadOnlyCollection<string> fids, CancellationToken ct)
    {
        if (fids.Count == 0)
        {
            return;
        }

        var j = await CallAsync(HttpMethod.Post, "/file/delete", null, new JsonObject
        {
            ["action_type"] = 2,
            ["filelist"] = new JsonArray(fids.Select(f => (JsonNode)JsonValue.Create(f)!).ToArray()),
            ["exclude_fids"] = new JsonArray(),
        }, ct).ConfigureAwait(false);
        if (j["data"]?["task_id"]?.GetValue<string>() is { Length: > 0 } task)
        {
            await WaitAsync(task, ct).ConfigureAwait(false);
        }
    }

    /// <summary>把自己网盘里的文件 / 文件夹移到 toFolder 下，等夸克确认。</summary>
    public async Task MoveAsync(IReadOnlyCollection<string> fids, string toFolder, CancellationToken ct)
    {
        if (fids.Count == 0)
        {
            return;
        }

        var j = await CallAsync(HttpMethod.Post, "/file/move", null, new JsonObject
        {
            ["action_type"] = 1,
            ["to_pdir_fid"] = toFolder,
            ["filelist"] = new JsonArray(fids.Select(f => (JsonNode)JsonValue.Create(f)!).ToArray()),
            ["exclude_fids"] = new JsonArray(),
        }, ct).ConfigureAwait(false);
        if (j["data"]?["task_id"]?.GetValue<string>() is { Length: > 0 } task)
        {
            await WaitAsync(task, ct).ConfigureAwait(false);
        }
    }

    /// <summary>改名；同一文件夹里已有同名文件时夸克会拒绝（23008）。</summary>
    public Task RenameAsync(string fid, string name, CancellationToken ct) =>
        CallAsync(HttpMethod.Post, "/file/rename", null, new JsonObject { ["fid"] = fid, ["file_name"] = FolderSafe(name) }, ct);

    /// <summary>parent 下叫 name 的文件夹（没有就新建）。</summary>
    public Task<string> FolderAsync(string parent, string name, CancellationToken ct) => EnsureFolderAsync(parent, FolderSafe(name), ct);

    private async Task SaveIntoAsync(QuarkShare share, string folder, CancellationToken ct)
    {
        if (share.Entries.Count == 0)
        {
            throw new QuarkException("这个分享是空的，没有可保存的内容");
        }

        var body = new JsonObject
        {
            ["fid_list"] = new JsonArray(share.Entries.Select(e => (JsonNode)JsonValue.Create(e.Fid)!).ToArray()),
            ["fid_token_list"] = new JsonArray(share.Entries.Select(e => (JsonNode)JsonValue.Create(e.Token)!).ToArray()),
            ["to_pdir_fid"] = folder,
            ["pwd_id"] = share.ShareId,
            ["stoken"] = share.Stoken,
            ["pdir_fid"] = "0",
            ["scene"] = "link",
        };
        var saved = await CallAsync(HttpMethod.Post, "/share/sharepage/save", Stamp(new() { ["app"] = "clouddrive", ["__dt"] = "600" }), body, ct).ConfigureAwait(false);
        var taskId = saved["data"]?["task_id"]?.GetValue<string>();
        if (string.IsNullOrEmpty(taskId))
        {
            throw new QuarkException("夸克没有接受保存请求");
        }

        await WaitAsync(taskId, ct).ConfigureAwait(false);
    }

    private async Task WaitAsync(string taskId, CancellationToken ct)
    {
        for (var i = 0; i < 30; i++)
        {
            var t = await CallAsync(HttpMethod.Get, "/task", Stamp(new() { ["task_id"] = taskId, ["retry_index"] = i.ToString(), ["__dt"] = "21192" }), null, ct).ConfigureAwait(false);
            var data = t["data"];
            var status = data?["status"]?.GetValue<int>();
            if (status == 2)
            {
                return;
            }

            // 3 = 失败（如空间不足、文件已被和谐）
            if (status == 3)
            {
                var why = data?["message"]?.GetValue<string>() ?? t["message"]?.GetValue<string>();
                throw new QuarkException("夸克保存失败" + (string.IsNullOrWhiteSpace(why) ? string.Empty : "：" + why));
            }

            await Task.Delay(PollInterval, ct).ConfigureAwait(false);
        }

        throw new QuarkException("夸克迟迟没有确认保存，稍后到网盘的「来自：分享」里看一下");
    }

    /// <summary>"来自：分享"文件夹的 fid；网盘根目录没有时新建。</summary>
    private Task<string> ShareFolderAsync(CancellationToken ct) => EnsureFolderAsync("0", ShareFolderName, ct);

    /// <summary>parent 下叫 name 的文件夹的 fid；没有就新建。</summary>
    private async Task<string> EnsureFolderAsync(string parent, string name, CancellationToken ct)
    {
        foreach (var f in await ListOwnAsync(parent, ct).ConfigureAwait(false))
        {
            if (f.IsDir && f.Name == name)
            {
                return f.Fid;
            }
        }

        var made = await CallAsync(HttpMethod.Post, "/file", null, new JsonObject
        {
            ["pdir_fid"] = parent, ["file_name"] = name, ["dir_path"] = string.Empty, ["dir_init_lock"] = false,
        }, ct).ConfigureAwait(false);
        return made["data"]?["fid"]?.GetValue<string>() ?? throw new QuarkException($"没能在网盘里新建文件夹「{name}」");
    }

    /// <summary>自己网盘里一个文件夹的直接内容。</summary>
    private async Task<IReadOnlyList<(string Fid, string Name, bool IsDir, long Size)>> ListOwnAsync(string folder, CancellationToken ct)
    {
        var items = new List<(string, string, bool, long)>();
        for (var page = 1; page <= 50; page++)
        {
            var j = await CallAsync(HttpMethod.Get, "/file/sort", new()
            {
                ["pdir_fid"] = folder, ["_page"] = page.ToString(), ["_size"] = "100", ["_fetch_total"] = "1", ["_sort"] = "file_type:asc,updated_at:desc",
            }, null, ct).ConfigureAwait(false);
            var list = j["data"]?["list"]?.AsArray() ?? new JsonArray();
            foreach (var f in list)
            {
                if (f?["fid"]?.GetValue<string>() is { Length: > 0 } fid)
                {
                    items.Add((fid, f["file_name"]?.GetValue<string>() ?? string.Empty, f["dir"]?.GetValue<bool>() == true, f["size"]?.GetValue<long>() ?? 0));
                }
            }

            var total = j["metadata"]?["_total"]?.GetValue<int>() ?? 0;
            if (list.Count == 0 || items.Count >= total)
            {
                break;
            }
        }

        return items;
    }

    private async Task<(IReadOnlyList<QuarkEntry> Entries, string? Title)> ListPageAsync(string shareId, string stoken, string folder, bool fetchShare, CancellationToken ct)
    {
        var entries = new List<QuarkEntry>();
        string? title = null;
        for (var page = 1; page <= 20; page++)
        {
            var j = await CallAsync(HttpMethod.Get, "/share/sharepage/detail", new()
            {
                ["pwd_id"] = shareId, ["stoken"] = stoken, ["pdir_fid"] = folder, ["force"] = "0", ["_page"] = page.ToString(), ["_size"] = "100",
                ["_fetch_banner"] = "0", ["_fetch_share"] = fetchShare && page == 1 ? "1" : "0", ["_fetch_total"] = "1", ["_sort"] = "file_type:asc,file_name:asc",
            }, null, ct).ConfigureAwait(false);
            title ??= j["data"]?["share"]?["title"]?.GetValue<string>();
            var list = j["data"]?["list"]?.AsArray() ?? new JsonArray();
            foreach (var f in list)
            {
                if (f is null)
                {
                    continue;
                }

                var dir = f["dir"]?.GetValue<bool>() == true;
                entries.Add(new QuarkEntry(
                    f["fid"]?.GetValue<string>() ?? string.Empty,
                    f["share_fid_token"]?.GetValue<string>() ?? string.Empty,
                    f["file_name"]?.GetValue<string>() ?? string.Empty,
                    dir,
                    f["size"]?.GetValue<long>() ?? 0,
                    dir ? f["include_items"]?.GetValue<int>() : null));
            }

            var total = j["metadata"]?["_total"]?.GetValue<int>() ?? 0;
            if (list.Count == 0 || entries.Count >= total)
            {
                break;
            }
        }

        return (entries, title);
    }

    private static Dictionary<string, string> Stamp(Dictionary<string, string> q)
    {
        q["__t"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        return q;
    }

    private async Task<JsonNode> CallAsync(HttpMethod method, string path, Dictionary<string, string>? query, JsonObject? body, CancellationToken ct)
    {
        var q = new Dictionary<string, string> { ["pr"] = "ucpro", ["fr"] = "pc", ["uc_param_str"] = string.Empty };
        foreach (var kv in query ?? new())
        {
            q[kv.Key] = kv.Value;
        }

        var url = Api + path + "?" + string.Join("&", q.Select(kv => kv.Key + "=" + Uri.EscapeDataString(kv.Value)));
        using var req = Request(method, url);
        if (body is not null)
        {
            req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        using var resp = await SendAsync(req, ct).ConfigureAwait(false);
        var json = await ReadAsync(resp, ct).ConfigureAwait(false) ?? throw new QuarkException($"夸克返回了看不懂的内容（HTTP {(int)resp.StatusCode}）");
        var code = json["code"]?.GetValue<int>() ?? 0;
        if (code == 0 && resp.IsSuccessStatusCode)
        {
            return json;
        }

        var message = json["message"]?.GetValue<string>() ?? string.Empty;
        throw Explain(code, message, resp.StatusCode);
    }

    /// <summary>把夸克的错误码翻成用户能看懂的话。</summary>
    internal static QuarkException Explain(int code, string message, HttpStatusCode status)
    {
        if (status == HttpStatusCode.Unauthorized || code is 31001 or 31002 || message.Contains("login", StringComparison.OrdinalIgnoreCase) || message.Contains("登录", StringComparison.Ordinal))
        {
            return new QuarkException("夸克 Cookie 无效或已过期，请在设置里重新粘贴", cookieProblem: true);
        }

        if (code == 41008 || message.Contains("提取码", StringComparison.Ordinal) || message.Contains("passcode", StringComparison.OrdinalIgnoreCase))
        {
            return new QuarkException("这个链接需要提取码，或提取码不对");
        }

        if (code is 41004 or 41006 or 41010 or 41011 || message.Contains("取消", StringComparison.Ordinal) || message.Contains("失效", StringComparison.Ordinal)
            || message.Contains("删除", StringComparison.Ordinal) || message.Contains("违规", StringComparison.Ordinal) || message.Contains("过期", StringComparison.Ordinal))
        {
            return new QuarkException("分享已失效" + (string.IsNullOrWhiteSpace(message) ? string.Empty : "：" + message));
        }

        if (message.Contains("容量", StringComparison.Ordinal) || message.Contains("空间", StringComparison.Ordinal) || message.Contains("capacity", StringComparison.OrdinalIgnoreCase))
        {
            return new QuarkException("夸克网盘空间不够：" + message);
        }

        return new QuarkException("夸克返回错误" + (string.IsNullOrWhiteSpace(message) ? $"（{code}）" : "：" + message));
    }

    private HttpRequestMessage Request(HttpMethod method, string url)
    {
        var cookie = _cookie();
        if (string.IsNullOrWhiteSpace(cookie))
        {
            throw new QuarkException("还没有填夸克 Cookie：在本机打开 设置 → 夸克网盘 粘贴", cookieProblem: true);
        }

        var req = new HttpRequestMessage(method, url);
        req.Headers.TryAddWithoutValidation("cookie", CleanCookie(cookie));
        req.Headers.TryAddWithoutValidation("user-agent", UserAgent);
        req.Headers.TryAddWithoutValidation("referer", "https://pan.quark.cn/");
        req.Headers.TryAddWithoutValidation("origin", "https://pan.quark.cn");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return req;
    }

    /// <summary>从开发者工具整行复制时会带上"Cookie:"前缀和换行，去掉。</summary>
    public static string CleanCookie(string cookie)
    {
        var c = cookie.Trim();
        if (c.StartsWith("cookie:", StringComparison.OrdinalIgnoreCase))
        {
            c = c[7..].Trim();
        }

        return Regex.Replace(c, @"[\r\n]+", string.Empty);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        try
        {
            return await _http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new QuarkException("连不上夸克网盘：" + ex.Message);
        }
    }

    private static async Task<JsonNode?> ReadAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"pan\.quark\.cn/s/([0-9A-Za-z]+)")]
    private static partial Regex LinkRegex();

    [GeneratedRegex(@"(?:[?&#]pwd=|提取码[:：]?\s*)([0-9A-Za-z]{4})")]
    private static partial Regex PasscodeRegex();
}
