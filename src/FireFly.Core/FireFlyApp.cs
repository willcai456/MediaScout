using FireFly.Core.Downloads;
using FireFly.Core.Models;
using FireFly.Core.Parsing;
using FireFly.Core.Storage;

namespace FireFly.Core;

/// <summary>提交下载的入口：交给下载器 → 建任务。</summary>
public sealed class FireFlyApp
{
    private readonly JsonStore<TaskList> _tasks;
    private readonly IDownloader _downloader;

    public FireFlyApp(JsonStore<TaskList> tasks, IDownloader downloader)
    {
        _tasks = tasks;
        _downloader = downloader;
    }

    public async Task<DownloadTask> SubmitAsync(MediaQuery query, Release release, CancellationToken ct)
    {
        var existing = _tasks.Read(l => l.Tasks.FirstOrDefault(t => t.IsActive && string.Equals(t.Release.InfoHash, release.InfoHash, StringComparison.OrdinalIgnoreCase)));
        if (existing is not null)
        {
            return existing;
        }

        // 之前取消过同一个版本、现在又要下载：不再清理它的文件
        _tasks.Update(l => l.Cancelled.RemoveAll(c => string.Equals(c.InfoHash, release.InfoHash, StringComparison.OrdinalIgnoreCase)));

        // 交给下载器的磁力只带干净的显示名，不带发布站信息
        var displayName = ReleaseDisplay.Name(query, release);
        release = release with { DisplayName = displayName, Magnet = ReleaseDisplay.WithDisplayName(release.Magnet, displayName) };
        await _downloader.SubmitAsync(release, ct).ConfigureAwait(false);

        var task = new DownloadTask
        {
            Query = query,
            Release = release,
            BytesTotal = release.Files.Count > 0 ? release.Files.Sum(f => f.Size) : release.SizeBytes,
            Message = $"已交给 {_downloader.Name}，等待开始下载",
            Downloader = _downloader.Key,
        };
        _tasks.Update(l =>
        {
            l.Tasks.Insert(0, task);
            return 0;
        });
        return task;
    }

    /// <summary>
    /// 记下一个已经交给别处的资源（如存进夸克网盘、由 AutoOrganizer 下载整理）。任务直接是完成状态，
    /// DownloadWatcher 不会去找它的文件。同一个资源已经记过就返回原来那条。
    /// </summary>
    public DownloadTask AddHandedOff(MediaQuery query, Release release, string downloader, string message)
    {
        return _tasks.Update(l =>
        {
            var existing = l.Tasks.FirstOrDefault(t => t.Downloader == downloader && string.Equals(t.Release.InfoHash, release.InfoHash, StringComparison.Ordinal));
            if (existing is not null)
            {
                existing.UpdatedAt = DateTimeOffset.UtcNow;
                existing.Message = message;
                return existing;
            }

            var task = new DownloadTask
            {
                Query = query,
                Release = release,
                State = TaskState.Done,
                BytesTotal = release.SizeBytes,
                BytesDone = release.SizeBytes,
                Message = message,
                Downloader = downloader,
            };
            l.Tasks.Insert(0, task);
            return task;
        });
    }

    /// <summary>更新一条交出去的任务的说明（如夸克副本已删掉）；任务已被移除时什么都不做。</summary>
    public void NoteHandedOff(string downloader, string infoHash, string message)
    {
        _tasks.Update(l =>
        {
            var existing = l.Tasks.FirstOrDefault(t => t.Downloader == downloader && string.Equals(t.Release.InfoHash, infoHash, StringComparison.Ordinal));
            if (existing is not null)
            {
                existing.UpdatedAt = DateTimeOffset.UtcNow;
                existing.Message = message;
            }

            return existing;
        });
    }

    public IReadOnlyList<DownloadTask> ListTasks() => _tasks.Read(l => l.Tasks.ToList());

    /// <summary>从列表里移除任务（不动文件）。</summary>
    public bool Dismiss(string id) => Dismiss(id, cancel: false);

    /// <summary>
    /// 移除任务。cancel 为 true 且任务还在下载时，同时删掉迅雷已经下载的部分，并在之后一段时间里继续清理
    /// （迅雷没有可调用的接口来删除任务；文件被删后它会停在"资源连接中"，不再下载）。
    /// </summary>
    public bool Dismiss(string id, bool cancel)
    {
        var current = _tasks.Read(l => l.Tasks.FirstOrDefault(t => t.Id == id && t.State != TaskState.Archiving));
        if (current is null)
        {
            return false;
        }

        // 下载器自己能删（qBittorrent）就交给它；连不上时抛出，任务留在列表里
        var downloading = cancel && current.State is TaskState.Submitted or TaskState.Downloading or TaskState.Stalled
            && !string.IsNullOrWhiteSpace(current.Release.InfoHash);
        var sweep = downloading && !_downloader.Cancel(current);

        CancelledDownload? cancelled = null;
        var removed = _tasks.Update(l =>
        {
            var task = l.Tasks.FirstOrDefault(t => t.Id == id && t.State != TaskState.Archiving);
            if (task is null)
            {
                return false;
            }

            l.Tasks.Remove(task);
            if (sweep)
            {
                cancelled = CancelSweeper.From(task.Release);
                l.Cancelled.RemoveAll(c => string.Equals(c.InfoHash, cancelled.InfoHash, StringComparison.OrdinalIgnoreCase));
                l.Cancelled.Add(cancelled);
            }

            return true;
        });

        if (removed && cancelled is not null)
        {
            SweepCancelled();
        }

        return removed;
    }

    /// <summary>取消后多久内继续清理迅雷重建的文件。</summary>
    public static readonly TimeSpan CancelSweepWindow = TimeSpan.FromHours(24);

    /// <summary>删除已取消下载留在迅雷下载目录里的文件；过了清理期限的记录丢掉。DownloadWatcher 每次 Tick 也会做。</summary>
    public int SweepCancelled(DateTimeOffset? now = null) =>
        CancelSweeper.SweepAll(_tasks, _downloader.DownloadDir, now ?? DateTimeOffset.UtcNow, CancelSweepWindow);
}
