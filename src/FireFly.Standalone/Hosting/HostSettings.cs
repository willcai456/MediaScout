using System.Security.Cryptography;
using System.Text.Json;
using FireFly.Jellyfin;

namespace FireFly.Standalone.Hosting;

/// <summary>独立版自己的设置（插件配置之外）：Emby 连接、网页端口、访问密码。存在数据目录的 host.json。</summary>
public sealed class HostSettings
{
    public const int DefaultPort = 8099;

    /// <summary>Emby 服务器地址，如 http://localhost:8096。</summary>
    public string EmbyUrl { get; set; } = "http://localhost:8096";

    /// <summary>Emby 控制台 → 高级 → API 密钥 里新建的密钥。</summary>
    public string EmbyApiKey { get; set; } = string.Empty;

    public int Port { get; set; } = DefaultPort;

    /// <summary>访问密码（PBKDF2）。没设密码时只允许本机访问。</summary>
    public string PasswordHash { get; set; } = string.Empty;

    public string PasswordSalt { get; set; } = string.Empty;

    /// <summary>签发登录 Cookie 用的随机密钥；改密码时换掉，旧的登录全部失效。</summary>
    public string SessionSecret { get; set; } = string.Empty;

    /// <summary>
    /// 首页上"Emby"和"媒体库管理"两个入口的地址。{host} 换成浏览器当前访问用的主机名，
    /// 所以在家用局域网 IP、在外用域名或 Tailscale 访问时都指向同一台 Mac。
    /// </summary>
    public string EmbyWebUrl { get; set; } = DefaultEmbyWebUrl;

    public string LibraryManagerUrl { get; set; } = DefaultLibraryManagerUrl;

    /// <summary>
    /// 整理目录（绝对路径）。非空时下载完成后不改名入库，而是把整个下载原名移进这里，交给 AutoOrganizer 之类的整理程序。
    /// 空 = 关闭，萤火虫自己改名移进 Emby 媒体库。
    /// </summary>
    public string HandoffDir { get; set; } = string.Empty;

    public const string DefaultEmbyWebUrl = "http://{host}:8096/";

    /// <summary>默认走萤火虫转发（/ao/），只开放 8099 一个端口、并且要登录萤火虫才能打开 AutoOrganizer。</summary>
    public const string DefaultLibraryManagerUrl = "/ao/";

    /// <summary>旧版默认值：直接连 AutoOrganizer 的 8080 端口。读到它就换成转发地址。</summary>
    public const string LegacyLibraryManagerUrl = "http://{host}:8080/";

    /// <summary>
    /// AutoOrganizer 网页在这台 Mac 上的地址，/ao/ 把请求转发到这里。
    /// 只用本机地址，不经过网络，也不需要在路由器上开放 8080。
    /// </summary>
    public string AutoOrganizerUrl { get; set; } = DefaultAutoOrganizerUrl;

    public const string DefaultAutoOrganizerUrl = "http://127.0.0.1:8080/";

    /// <summary>用哪个下载器：thunder（迅雷）或 qbittorrent。已经在下载的任务不受影响。</summary>
    public string Downloader { get; set; } = FireFly.Core.Downloads.Downloaders.Thunder;

    /// <summary>qBittorrent Web UI 地址。它默认用 8080，和 AutoOrganizer 冲突，所以建议改成 8081。</summary>
    public string QBittorrentUrl { get; set; } = FireFly.Core.Downloads.QBittorrentDownloader.DefaultUrl;

    /// <summary>
    /// 夸克网盘网页版登录后的 Cookie。只用来把选中的分享存进网盘「来自：分享」，之后由 AutoOrganizer 下载整理。
    /// 只在本机设置页填写，接口不会把它发给浏览器。
    /// </summary>
    public string QuarkCookie { get; set; } = string.Empty;

    /// <summary>
    /// 入库后删除夸克里的副本：存进「来自：分享」的内容在 Emby 里找到后（电影是保存之后才加入的那份，
    /// 剧集是这次存的每一集），把它们移进夸克回收站。3 天内没找到就放弃，副本保留。
    /// </summary>
    public bool QuarkCleanupAfterEmby { get; set; }

    /// <summary>打包的 PanSou（网盘搜索）用的本机端口，只监听 127.0.0.1。</summary>
    public int PanSouPort { get; set; } = DefaultPanSouPort;

    public const int DefaultPanSouPort = 18098;

    /// <summary>PanSou 搜的 Telegram 频道（逗号分隔）；空 = 用 PanSouService.DefaultChannels。</summary>
    public string PanSouChannels { get; set; } = string.Empty;

    /// <summary>PanSou 启用的插件（逗号分隔）；空 = 用 PanSouService.DefaultPlugins。</summary>
    public string PanSouPlugins { get; set; } = string.Empty;

    public bool HasPassword => !string.IsNullOrEmpty(PasswordHash);

    public void SetPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        PasswordSalt = Convert.ToBase64String(salt);
        PasswordHash = Convert.ToBase64String(Hash(password, salt));
        SessionSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    }

    public void ClearPassword()
    {
        PasswordHash = PasswordSalt = string.Empty;
        SessionSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    }

    public bool CheckPassword(string? password)
    {
        if (!HasPassword || string.IsNullOrEmpty(password))
        {
            return false;
        }

        var expected = Convert.FromBase64String(PasswordHash);
        return CryptographicOperations.FixedTimeEquals(expected, Hash(password, Convert.FromBase64String(PasswordSalt)));
    }

    private static byte[] Hash(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, 210_000, HashAlgorithmName.SHA512, 32);
}

public sealed class HostSettingsStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly object _lock = new();
    private readonly string _path;
    private HostSettings _current;

    public HostSettingsStore(string dataDir)
    {
        _path = Path.Combine(dataDir, "host.json");
        _current = File.Exists(_path) ? JsonSerializer.Deserialize<HostSettings>(File.ReadAllText(_path)) ?? new() : new();
        var changed = false;
        if (string.IsNullOrEmpty(_current.SessionSecret))
        {
            _current.SessionSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            changed = true;
        }

        // 旧版的默认入口直连 8080；没改过的话换成经过萤火虫登录的 /ao/
        if (_current.LibraryManagerUrl == HostSettings.LegacyLibraryManagerUrl)
        {
            _current.LibraryManagerUrl = HostSettings.DefaultLibraryManagerUrl;
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(_current.AutoOrganizerUrl))
        {
            _current.AutoOrganizerUrl = HostSettings.DefaultAutoOrganizerUrl;
            changed = true;
        }

        if (changed)
        {
            Save();
        }
    }

    public HostSettings Current
    {
        get
        {
            lock (_lock)
            {
                return _current;
            }
        }
    }

    public event Action? Changed;

    public void Update(Action<HostSettings> change)
    {
        lock (_lock)
        {
            // 改副本，写盘成功后再替换，读者不会看到改到一半的设置
            var copy = JsonSerializer.Deserialize<HostSettings>(JsonSerializer.Serialize(_current))!;
            change(copy);
            _current = copy;
            Save();
        }

        Changed?.Invoke();
    }

    private void Save()
    {
        AtomicFile.Write(_path, JsonSerializer.Serialize(_current, Json));
    }
}
