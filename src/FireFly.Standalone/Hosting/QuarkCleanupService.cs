using System.Text.Json;
using FireFly.Core.Downloads;
using FireFly.Core.Models;
using FireFly.Core.Quark;
using FireFly.Jellyfin;

namespace FireFly.Standalone.Hosting;

/// <summary>
/// 入库后删除夸克里的副本（设置里的开关）。每次存进「来自：分享」都记一条；每 20 分钟看一次 Emby，
/// 这次存的内容都在库里了（AutoOrganizer 下载整理完、Emby 扫描到）就把移进去的东西放进夸克回收站，
/// 再删掉因此变空的文件夹（剧的季文件夹、片名文件夹）。3 天内没找到就放弃，副本保留。
/// 记录存在数据目录的 quark-cleanup.json；开关关着时记录照记，只是不删。
/// </summary>
public sealed class QuarkCleanupService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(20);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly object _lock = new();
    private readonly string _path;
    private readonly HostSettingsStore _settings;
    private readonly QuarkClient _quark;
    private readonly EmbyMediaHost _emby;
    private readonly FireFlyRuntime _runtime;
    private readonly ILogger<QuarkCleanupService> _log;
    private List<QuarkCleanupItem> _items;

    public QuarkCleanupService(string dataDir, HostSettingsStore settings, QuarkClient quark, EmbyMediaHost emby, FireFlyRuntime runtime, ILogger<QuarkCleanupService> log)
    {
        _path = Path.Combine(dataDir, "quark-cleanup.json");
        _settings = settings;
        _quark = quark;
        _emby = emby;
        _runtime = runtime;
        _log = log;
        try
        {
            _items = File.Exists(_path) ? JsonSerializer.Deserialize<List<QuarkCleanupItem>>(File.ReadAllText(_path), Json) ?? new() : new();
        }
        catch (JsonException)
        {
            _items = new();
        }
    }

    /// <summary>记下一次保存。同一个分享再存一次时替换旧记录。</summary>
    public void Track(QuarkCleanupItem item)
    {
        lock (_lock)
        {
            _items.RemoveAll(i => i.ShareId == item.ShareId);
            _items.Add(item);
            Save();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken).ConfigureAwait(false);
            while (!stoppingToken.IsCancellationRequested)
            {
                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
                await Task.Delay(Interval, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        List<QuarkCleanupItem> items;
        lock (_lock)
        {
            items = _items.ToList();
        }

        foreach (var item in items)
        {
            if (DateTimeOffset.UtcNow - item.SavedAt > QuarkCleanup.GiveUpAfter)
            {
                Forget(item);
                if (_settings.Current.QuarkCleanupAfterEmby)
                {
                    _log.LogInformation("夸克：{Folder} 3 天内没在 Emby 里找到，网盘里的副本保留", item.Folder);
                    Note(item, "3 天内没在 Emby 里找到这次存的内容，夸克「来自：分享/" + item.Folder + "」里的副本保留了");
                }

                continue;
            }

            if (!_settings.Current.QuarkCleanupAfterEmby || !_quark.HasCookie)
            {
                continue;
            }

            try
            {
                if (!await InEmbyAsync(item, ct).ConfigureAwait(false))
                {
                    continue;
                }

                var removed = await RemoveAsync(item, ct).ConfigureAwait(false);
                Forget(item);
                _log.LogInformation("夸克：{Folder} 已在 Emby 里，删掉了网盘里的副本（{Count} 项，进回收站）", item.Folder, removed);
                Note(item, "已入库 Emby，夸克「来自：分享/" + item.Folder + "」里的副本已删掉（在夸克回收站里）");
            }
            catch (Exception ex) when (ex is QuarkException or HttpRequestException or TaskCanceledException or JsonException)
            {
                // 下一轮再试
                _log.LogInformation("夸克：清理 {Folder} 暂时没成功：{Message}", item.Folder, ex.Message);
            }
        }
    }

    private async Task<bool> InEmbyAsync(QuarkCleanupItem item, CancellationToken ct)
    {
        if (item.Query.Kind == MediaKind.Movie)
        {
            return QuarkCleanup.MovieInEmby(item, _emby.MovieAddedAt(item.Query));
        }

        var episodes = await _emby.EpisodesAsync(item.Query, ct).ConfigureAwait(false);
        return episodes is not null && QuarkCleanup.EpisodesInEmby(item, episodes);
    }

    /// <summary>删掉移进去、现在还在的东西，再删掉因此变空的文件夹。返回删了几项。</summary>
    private async Task<int> RemoveAsync(QuarkCleanupItem item, CancellationToken ct)
    {
        var folder = await _quark.FindSharedFolderAsync(item.Folder, ct).ConfigureAwait(false);
        if (folder is null)
        {
            return 0;
        }

        var tree = await _quark.TreeAsync(folder, ct).ConfigureAwait(false);
        var present = tree.Select(f => f.Fid).ToHashSet(StringComparer.Ordinal);
        var mine = item.Owned.Where(o => present.Contains(o.Fid)).Select(o => o.Fid).ToList();
        await _quark.DeleteAsync(mine, ct).ConfigureAwait(false);

        tree = await _quark.TreeAsync(folder, ct).ConfigureAwait(false);
        if (!tree.Any(f => !f.IsDir))
        {
            // 片名文件夹里一个文件都不剩：整个删掉（下次存这部剧的下一季会重新建）
            await _quark.DeleteAsync([folder], ct).ConfigureAwait(false);
            return mine.Count + 1;
        }

        var empty = QuarkCleanup.EmptyFolders(tree);
        await _quark.DeleteAsync(empty.Select(e => e.Fid).ToList(), ct).ConfigureAwait(false);
        return mine.Count + empty.Count;
    }

    private void Forget(QuarkCleanupItem item)
    {
        lock (_lock)
        {
            _items.RemoveAll(i => i.ShareId == item.ShareId);
            Save();
        }
    }

    private void Note(QuarkCleanupItem item, string message) =>
        _runtime.App.NoteHandedOff(Downloaders.Quark, item.ShareId, message);

    private void Save() => AtomicFile.Write(_path, JsonSerializer.Serialize(_items, Json));
}
