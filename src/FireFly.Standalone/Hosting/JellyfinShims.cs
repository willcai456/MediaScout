// 独立版里替代 Jellyfin 类型的同名替身，让插件的 FireFlyRuntime / RulesController / PluginConfiguration 不改一行就能编译。
using System.Text.Json;
using FireFly.Jellyfin.Configuration;

namespace MediaBrowser.Model.Plugins
{
    /// <summary>Jellyfin 插件配置基类的替身：独立版不需要它的任何成员。</summary>
    public class BasePluginConfiguration
    {
    }
}

namespace FireFly.Jellyfin
{
    /// <summary>
    /// Jellyfin 插件入口 <c>Plugin</c> 的替身：只提供共享代码用到的 Instance / Configuration / SaveConfiguration。
    /// 配置存在数据目录的 config.json（字段与插件配置相同，PascalCase）。
    /// </summary>
    public sealed class Plugin
    {
        private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
        private readonly object _lock = new();
        private readonly string _path;

        private Plugin(string dataDir)
        {
            DataFolderPath = dataDir;
            _path = Path.Combine(dataDir, "config.json");
            Configuration = Load(_path);
        }

        public static Plugin? Instance { get; private set; }

        public string DataFolderPath { get; }

        public PluginConfiguration Configuration { get; private set; }

        public static Plugin Initialize(string dataDir)
        {
            Directory.CreateDirectory(dataDir);
            Instance = new Plugin(dataDir);
            return Instance;
        }

        public void SaveConfiguration()
        {
            lock (_lock)
            {
                AtomicFile.Write(_path, JsonSerializer.Serialize(Configuration, Json));
            }
        }

        public void UpdateConfiguration(PluginConfiguration configuration)
        {
            Configuration = configuration;
            SaveConfiguration();
        }

        private static PluginConfiguration Load(string path)
        {
            try
            {
                return File.Exists(path) ? JsonSerializer.Deserialize<PluginConfiguration>(File.ReadAllText(path)) ?? new() : new();
            }
            catch (JsonException)
            {
                // 文件坏了：留个备份，用默认配置启动
                File.Copy(path, path + ".broken", overwrite: true);
                return new PluginConfiguration();
            }
        }
    }

    internal static class AtomicFile
    {
        /// <summary>先写临时文件再改名，写到一半断电也不会留下半个文件。</summary>
        public static void Write(string path, string content)
        {
            var temp = path + ".tmp";
            File.WriteAllText(temp, content);
            // 配置里有 TMDb / Emby 密钥，只让本人读
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            File.Move(temp, path, overwrite: true);
        }
    }
}
