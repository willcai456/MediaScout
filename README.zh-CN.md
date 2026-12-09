# Media Scout（找片助手）

[English](README.md) · **简体中文**

**专为在 Mac 上运行 [Emby](https://emby.media) 的用户打造的配套应用。** Media Scout 帮你发现热门影视，
在**你自己配置**的资源站上找到想要的版本，交给下载器下载，下载完成后自动归档进 Emby 媒体库。
所有操作都在网页里完成，可以在 Mac 上用，也可以在家里的网络上用手机、iPad 打开。

> **仅支持 Mac。** Media Scout 是一款 macOS 菜单栏应用（Apple 芯片或 Intel 均可），适合在一台运行 Emby Server
> 的 Mac（例如作为家庭服务器的 Mac mini）上使用。

它是 **[Auto Organizer](https://github.com/willcai456/AutoOrganizer)** 的搭档：
**Media Scout 负责找片 → Auto Organizer 负责整理 → Emby 负责播放。** 两个应用也都可以单独使用。

> **本项目基于 Zhang Ray 的 [FireFly 萤火虫](https://github.com/leigangzhang/Firefly)**（MIT 许可证）。
> 萤火虫是一款 Jellyfin 插件，Media Scout 是它面向 Emby 的独立版，不需要安装 Jellyfin。
> 原项目的说明保留在 [docs/FireFly-original-README.md](docs/FireFly-original-README.md)。

## 功能

- **发现好片：** 电影、剧集、动漫、纪录片、综艺热门榜单；简介、主创、分季分集和评分来自 TMDb；中文名、原名都能搜。
- **按你的规则找资源：** 不内置任何资源站。添加你自己常用的站点，用优选关键词（如 `2160p`、`中字`）给版本排序，
  画质、字幕、体积一目了然。
- **一键下载：** 整季、多集或单集，交给 **迅雷** 或 **qBittorrent** 下载；自动跟踪进度，取消的任务会自动清理。
- **自动入库：** 下载完成后按 Emby 的命名规范改名，连同字幕移入 Emby 媒体库，并通知 Emby 刷新；也可以改为交给
  **Auto Organizer** 整理。
- **夸克网盘（可选）：** 通过内置的 [PanSou](https://github.com/fish2018/pansou) 搜索夸克分享链接，并转存到你的夸克网盘。
- **任何设备都能用：** 内置网页服务（端口 8099）。设置访问密码后，其他设备也能打开；未设置密码时只有本机可以访问。

## 系统要求

- macOS（Apple 芯片或 Intel）
- Emby Server（通常在同一台 Mac 上）及 Emby API 密钥
- 免费的 [TMDb API Key](https://www.themoviedb.org/settings/api)
- 迅雷 Mac 版或 qBittorrent
- 编译需要：.NET 10 SDK、Go（`brew install go`）和 Xcode 命令行工具

## 编译与运行

```bash
git clone https://github.com/willcai456/MediaScout.git
cd MediaScout
./scripts/build-mac-app.sh
```

会生成 `out/Media Scout.app`，已自带 .NET 运行时。把它拖进「应用程序」文件夹后打开，菜单栏会出现一个望远镜图标，
浏览器会自动打开设置页。

## 首次设置

应用没有预设任何文件夹、密钥或密码。在 **设置** 页面：

1. **Emby 媒体库：** 填写 Emby 地址（通常是 `http://localhost:8096`）和 API 密钥（Emby → 控制台 → 高级 → API 密钥），
   点 **测试连接**，再点 **保存**。
2. 填写下载文件夹、电影和剧集媒体库文件夹，以及 TMDb API Key。
3. **至少添加一个资源站**，否则搜不到任何资源。
4. 可选：**网页访问** 设置访问密码；**交给 AutoOrganizer 整理** 把下载交给 Auto Organizer；**下载器** 在迅雷和
   qBittorrent 之间切换。

之后在 Mac 上打开 `http://localhost:8099/`，或在其他设备上打开 `http://<Mac 的局域网 IP>:8099/`。

完整说明见 **[docs/standalone-mac-app.md](docs/standalone-mac-app.md)**（英文），原项目的中文文档在 [docs](docs) 文件夹中。

## 免责声明

Media Scout 不提供任何影视资源：不内置任何资源站点，不存储、不分发任何影视内容，只连接你自己配置的站点和下载器。
请遵守你所在地区的版权法律。本项目与 Emby、Jellyfin、TMDb、迅雷、夸克均无关联。

## 许可证

[MIT](LICENSE)，原作品版权归 Zhang Ray（FireFly）所有。内置的 PanSou 版权归 fish2018 所有，MIT 许可证
（见 [third_party/PANSOU.md](third_party/PANSOU.md)）。
