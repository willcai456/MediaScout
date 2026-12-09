using System.Diagnostics;

namespace FireFly.Standalone.Hosting;

/// <summary>
/// 随萤火虫启动打包在 App 里的 PanSou（网盘搜索，见 third_party/PANSOU.md），只监听 127.0.0.1，萤火虫退出时一起停。
/// 意外退出会自动重启。没有打包 PanSou（开发时直接 dotnet run）时什么都不做，夸克搜索会提示服务没在运行。
/// </summary>
public sealed class PanSouService : BackgroundService
{
    /// <summary>默认搜的 Telegram 公开频道（PanSou 示例配置里和影视、夸克相关的那些）。不需要 Telegram 账号。</summary>
    public const string DefaultChannels =
        "tgsearchers7,Aliyun_4K_Movies,yunpanx,yp123pan,yunpanxunlei,tianyifc,peccxinpd,gotopan,PanjClub,baicaoZY,MCPH02,MCPH03,bdwpzhpd,"
        + "Q66Share,ucwpzy,shareAliyun,Quark_Movies,XiangxiuNBB,ucquark,xx123pan,yingshifenxiang123,zyfb123,taoxgzy,wp123zy,yunpan139,"
        + "yunpan189,yunpanuc,yydf_hzl,leoziyuan,yoyokuakeduanju,QukanMovie,Baidu_netdisk,KaiPanshare,QuarkFree,yunpanNB,kkdj001,"
        + "kuakedongman,xiangnikanj,guoman4K,kduanju,SharePanFilms,Netdisk_Movies,yunpanquark,dianying4k,quark_res,ucshare,gokuapan,yunpans";

    /// <summary>默认启用的插件（查询其他网盘搜索站）。去掉了只出磁力的站点。</summary>
    public const string DefaultPlugins =
        "dyyjpro,duoduo,djgou,feikuai,gaoqing888,hdmoli,haitunsou,hunhepan,ikantv,jutoushe,kkv,dy4k,libvio,lingjisp,lou1,melost,meitizy,"
        + "miosou,ouge,panlian,pansearch,qqpd,quark4k,quarksoo,quarktv,sousou,wanou,weibo,xb6v,xiaokupan,xiaozhang,xiaoyu,yingso,yunso,"
        + "yunsou,zxzj,quarkres,diduan,huban,labi,muou,shandian,zhizhen,susu,dygang,leso,aipan,sopanya,pan365,erxiaopan,woniu";

    private readonly HostSettingsStore _settings;
    private readonly string _dataDir;
    private readonly ILogger<PanSouService> _log;
    private readonly string _binary = Path.Combine(AppContext.BaseDirectory, "pansou");

    public PanSouService(HostSettingsStore settings, ILogger<PanSouService> log, string dataDir)
    {
        _settings = settings;
        _log = log;
        _dataDir = dataDir;
    }

    /// <summary>PanSou 在运行时的地址；没在运行为空。</summary>
    public Uri? Url { get; private set; }

    /// <summary>给设置页看的状态。</summary>
    public string Status { get; private set; } = "未启动";

    public bool Bundled => File.Exists(_binary);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (!Bundled)
        {
            Status = "这个版本没有打包 PanSou";
            _log.LogInformation("没有找到 PanSou（{Path}），夸克搜索不可用", _binary);
            return;
        }

        KillLeftovers();
        var failures = 0;
        while (!stop.IsCancellationRequested)
        {
            var started = DateTimeOffset.UtcNow;
            await RunOnceAsync(stop).ConfigureAwait(false);
            if (stop.IsCancellationRequested)
            {
                break;
            }

            // 跑了一阵才退出的算偶发，马上重启；一启动就退出的逐渐拉长间隔，免得刷日志
            failures = DateTimeOffset.UtcNow - started > TimeSpan.FromMinutes(1) ? 0 : failures + 1;
            var wait = TimeSpan.FromSeconds(Math.Min(300, 2 << Math.Min(failures, 7)));
            Status = $"意外退出，{(int)wait.TotalSeconds} 秒后重启";
            try
            {
                await Task.Delay(wait, stop).ConfigureAwait(false);
            }
            catch (TaskCanceledException)
            {
                break;
            }
        }
    }

    private async Task RunOnceAsync(CancellationToken stop)
    {
        var s = _settings.Current;
        var port = s.PanSouPort;
        var cache = Path.Combine(_dataDir, "pansou");
        Directory.CreateDirectory(cache);
        var info = new ProcessStartInfo(_binary)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = cache,
        };
        info.Environment["PORT"] = port.ToString();
        info.Environment["BIND_ADDR"] = "127.0.0.1";
        info.Environment["CHANNELS"] = string.IsNullOrWhiteSpace(s.PanSouChannels) ? DefaultChannels : s.PanSouChannels;
        info.Environment["ENABLED_PLUGINS"] = string.IsNullOrWhiteSpace(s.PanSouPlugins) ? DefaultPlugins : s.PanSouPlugins;
        info.Environment["CACHE_PATH"] = Path.Combine(cache, "cache");
        info.Environment["ASYNC_LOG_ENABLED"] = "false";

        using var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        var tail = new Queue<string>();
        void Keep(string? line)
        {
            if (line is null)
            {
                return;
            }

            lock (tail)
            {
                tail.Enqueue(line);
                while (tail.Count > 20)
                {
                    tail.Dequeue();
                }
            }
        }

        process.OutputDataReceived += (_, e) => Keep(e.Data);
        process.ErrorDataReceived += (_, e) => Keep(e.Data);
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            Status = "启动失败：" + ex.Message;
            _log.LogWarning(ex, "PanSou 启动失败");
            return;
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        Url = new Uri($"http://127.0.0.1:{port}/");
        Status = $"运行中（127.0.0.1:{port}）";
        _log.LogInformation("PanSou 已启动：127.0.0.1:{Port}", port);
        try
        {
            await process.WaitForExitAsync(stop).ConfigureAwait(false);
            string last;
            lock (tail)
            {
                last = string.Join(" | ", tail.TakeLast(3));
            }

            _log.LogWarning("PanSou 退出了（代码 {Code}）：{Tail}", process.ExitCode, last);
        }
        catch (OperationCanceledException)
        {
            Stop(process);
        }
        finally
        {
            Url = null;
        }
    }

    private static void Stop(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(3000);
            }
        }
        catch (InvalidOperationException)
        {
        }
    }

    /// <summary>萤火虫上次被强制退出时留下的 PanSou 会占着端口，先清掉（只认这个 App 里的那个文件）。</summary>
    private void KillLeftovers()
    {
        try
        {
            using var pkill = Process.Start(new ProcessStartInfo("/usr/bin/pkill", new[] { "-x", "-f", _binary }) { UseShellExecute = false });
            pkill?.WaitForExit(3000);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }
}
