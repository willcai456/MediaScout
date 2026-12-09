using System.Text.Json;
using FireFly.Core.Models;

namespace FireFly.Core.Storage;

/// <summary>小体量状态的 JSON 文件持久化：先写临时文件再改名覆盖，避免半写的文件。</summary>
public sealed class JsonStore<T>
    where T : class, new()
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _path;
    private readonly object _gate = new();
    private T _value;

    public JsonStore(string path)
    {
        _path = path;
        _value = Read();
    }

    public TResult Read<TResult>(Func<T, TResult> read)
    {
        lock (_gate)
        {
            return read(_value);
        }
    }

    public TResult Update<TResult>(Func<T, TResult> update)
    {
        lock (_gate)
        {
            var result = update(_value);
            Write();
            return result;
        }
    }

    private T Read()
    {
        try
        {
            return File.Exists(_path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(_path), Options) ?? new T() : new T();
        }
        catch (JsonException)
        {
            File.Copy(_path, _path + ".corrupt", overwrite: true);
            return new T();
        }
    }

    private void Write()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(_value, Options));
        File.Move(temp, _path, overwrite: true);
    }
}

public sealed class TaskList
{
    public List<DownloadTask> Tasks { get; set; } = new();

    /// <summary>下载中被取消的任务：之后一段时间里继续清理迅雷在下载目录里留下 / 重建的文件。</summary>
    public List<CancelledDownload> Cancelled { get; set; } = new();
}

/// <summary>被取消的下载。迅雷没有接口可以删任务，萤火虫删掉它的文件后它会停在"资源连接中"，但刚删完时会重建一次空壳。</summary>
public sealed class CancelledDownload
{
    public string InfoHash { get; set; } = string.Empty;

    /// <summary>迅雷可能用的文件夹名：种子原名、交给迅雷的显示名。</summary>
    public List<string> Names { get; set; } = new();

    /// <summary>种子里直接放在根目录的文件名（单文件种子）。</summary>
    public List<string> LooseFiles { get; set; } = new();

    public DateTimeOffset CancelledAt { get; set; } = DateTimeOffset.UtcNow;

    public int RemovedCount { get; set; }
}
