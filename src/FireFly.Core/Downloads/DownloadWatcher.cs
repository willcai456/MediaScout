using FireFly.Core.Library;
using FireFly.Core.Models;
using FireFly.Core.Storage;

namespace FireFly.Core.Downloads;

public sealed class WatcherOptions
{
    /// <summary>提交后多久还没看到任何文件，就标记为停滞。</summary>
    public TimeSpan NoFileTimeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>下载中多久没有增长，就标记为停滞。</summary>
    public TimeSpan NoProgressTimeout { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>"已完成且大小不变"需要连续几次检查，才进入归档。</summary>
    public int StableChecksRequired { get; init; } = 2;

    /// <summary>
    /// 整理目录：返回非空时不改名入库，而是把整个下载原名移进这个目录，交给别的整理程序。
    /// 每次归档时读取，改设置后立即生效。
    /// </summary>
    public Func<string?>? HandoffDir { get; init; }
}

/// <summary>任务状态机：每次 Tick 检查所有进行中的任务，推进状态，完成的交给归档。</summary>
public sealed class DownloadWatcher
{
    private readonly JsonStore<TaskList> _store;
    private readonly IDownloader _downloader;
    private readonly Archiver _archiver;
    private readonly WatcherOptions _options;
    private readonly Func<DateTimeOffset> _now;

    public DownloadWatcher(JsonStore<TaskList> store, IDownloader downloader, Archiver archiver, WatcherOptions? options = null, Func<DateTimeOffset>? now = null)
    {
        _store = store;
        _downloader = downloader;
        _archiver = archiver;
        _options = options ?? new WatcherOptions();
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public bool HasActiveDownloads => _store.Read(l => l.Tasks.Any(t => t.State is TaskState.Submitted or TaskState.Downloading));

    public void Tick()
    {
        var active = _store.Read(l => l.Tasks.Where(t => t.IsActive && t.State != TaskState.Archiving).Select(t => t.Id).ToList());
        foreach (var id in active)
        {
            Step(id);
        }

        CancelSweeper.SweepAll(_store, _downloader.DownloadDir, _now(), FireFlyApp.CancelSweepWindow);
    }

    private void Step(string id)
    {
        var task = _store.Read(l => l.Tasks.FirstOrDefault(t => t.Id == id));
        if (task is null)
        {
            return;
        }

        DownloadProgress progress;
        try
        {
            progress = _downloader.Probe(task);
        }
        catch (IOException ex)
        {
            Save(id, t => t.Message = ex is DownloaderException ? ex.Message : "读取下载目录失败：" + ex.Message);
            return;
        }

        var now = _now();
        var readyToArchive = false;
        Save(id, t =>
        {
            var previous = t.BytesDone;
            if (progress.BytesDone > previous)
            {
                var seconds = t.LastProgressAt is { } last ? Math.Max(1, (now - last).TotalSeconds) : 0;
                t.SpeedBps = seconds > 0 ? (progress.BytesDone - previous) / seconds : 0;
                t.LastProgressAt = now;
                t.BytesDone = progress.BytesDone;
                t.StableChecks = 0;
                if (t.State is TaskState.Submitted or TaskState.Stalled)
                {
                    t.State = TaskState.Downloading;
                    t.Message = null;
                }
            }
            else
            {
                t.SpeedBps = 0;
            }

            t.BytesTotal = Math.Max(progress.BytesTotal, t.BytesTotal);

            if (progress.Complete)
            {
                t.StableChecks = progress.BytesDone == previous ? t.StableChecks + 1 : 1;
                if (t.StableChecks >= _options.StableChecksRequired)
                {
                    t.State = TaskState.Archiving;
                    t.Message = string.IsNullOrWhiteSpace(_options.HandoffDir?.Invoke()) ? "正在移入媒体库" : "正在移交整理目录";
                    readyToArchive = true;
                }
                else if (t.State != TaskState.Downloading)
                {
                    t.State = TaskState.Downloading;
                }

                return;
            }

            if (t.State == TaskState.Submitted && progress.BytesDone == 0 && now - t.SubmittedAt > _options.NoFileTimeout)
            {
                t.State = TaskState.Stalled;
                t.Message = t.Downloader == Downloaders.QBittorrent
                    ? "qBittorrent 还没有开始下载（可能还在找种子、连不上做种的人），可以继续等待或换一个版本"
                    : "迅雷还没有开始下载：请确认迅雷已接收任务、下载目录与 FireFly 设置一致；也可以换一个版本";
            }
            else if (t.State == TaskState.Downloading && t.LastProgressAt is { } lp && now - lp > _options.NoProgressTimeout)
            {
                t.State = TaskState.Stalled;
                t.Message = t.Downloader == Downloaders.QBittorrent
                    ? "下载长时间没有进展（可能缺少做种），可以继续等待或换一个版本"
                    : "下载长时间没有进展（可能缺少做种或被迅雷拦截），可以继续等待或换一个版本";
            }
        });

        if (readyToArchive)
        {
            Archive(id, progress.CompletedFiles);
        }
    }

    private void Archive(string id, IReadOnlyList<string> files)
    {
        var task = _store.Read(l => l.Tasks.First(t => t.Id == id));
        try
        {
            _downloader.BeforeArchive(task);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            Save(id, t =>
            {
                t.State = TaskState.Downloading;
                t.StableChecks = 0;
                t.Message = "下载完成，但没法让下载器停下这个任务，稍后重试：" + ex.Message;
            });
            return;
        }

        var handoff = _options.HandoffDir?.Invoke();
        if (!string.IsNullOrWhiteSpace(handoff))
        {
            Handoff(id, files, handoff.Trim());
            return;
        }

        try
        {
            var moved = _archiver.Archive(task.Query, files);
            IReadOnlyList<string> cleaned;
            var cleanupNote = string.Empty;
            try
            {
                cleaned = _archiver.CleanupSources(files, _downloader.DownloadDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                cleaned = Array.Empty<string>();
                cleanupNote = "；下载目录清理失败：" + ex.Message;
            }

            Save(id, t =>
            {
                t.State = TaskState.Done;
                t.ArchivedPaths = moved.ToList();
                t.Message = $"已入库 {moved.Count} 个文件"
                    + (cleaned.Count > 0 ? $"，已清理 {cleaned.Count} 个下载目录" : string.Empty)
                    + cleanupNote;
            });
            Release(id, task);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Save(id, t =>
            {
                t.State = TaskState.Failed;
                t.Message = "归档失败：" + ex.Message;
            });
        }
    }

    private void Handoff(string id, IReadOnlyList<string> files, string inbox)
    {
        try
        {
            var task = _store.Read(l => l.Tasks.First(t => t.Id == id));
            var result = _archiver.Handoff(files, _downloader.DownloadDir, inbox, task.Query);
            Save(id, t =>
            {
                t.State = TaskState.Done;
                t.ArchivedPaths = result.Moved.ToList();
                t.Message = "已移交整理目录：" + string.Join("、", result.Moved.Select(Path.GetFileName))
                    + (result.Removed > 0 ? $"（清理了 {result.Removed} 个样片、广告等非正片文件）" : string.Empty);
            });
            Release(id, _store.Read(l => l.Tasks.First(t => t.Id == id)));
        }
        catch (HandoffNotReadyException ex)
        {
            Save(id, t =>
            {
                t.State = TaskState.Downloading;
                t.StableChecks = 0;
                t.Message = ex.Message;
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Save(id, t =>
            {
                t.State = TaskState.Failed;
                t.Message = "移交整理目录失败：" + ex.Message;
            });
        }
    }

    /// <summary>文件已经移走：让下载器放手（qBittorrent 从列表里移除任务）。失败只提示，不影响结果。</summary>
    private void Release(string id, DownloadTask task)
    {
        try
        {
            _downloader.AfterArchive(task);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            Save(id, t => t.Message += $"（{_downloader.Name}里的任务没能自动移除，可以手动删掉：{ex.Message}）");
        }
    }

    private void Save(string id, Action<DownloadTask> change) =>
        _store.Update(l =>
        {
            var t = l.Tasks.FirstOrDefault(x => x.Id == id);
            if (t is not null)
            {
                change(t);
                t.UpdatedAt = _now();
            }

            return 0;
        });
}
