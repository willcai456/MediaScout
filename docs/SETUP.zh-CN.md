# 从零开始：在 Mac 上搭建 Emby + Media Scout + Auto Organizer

[English](SETUP.md) · **简体中文**

本指南带你从一台什么都没装的 Mac 开始，搭建一套完整的家庭影音系统：

```
Media Scout（找片 + 下载） →  Auto Organizer（整理） →  Emby（观看）
```

两个仓库中的指南内容相同：
[Media Scout](https://github.com/willcai456/MediaScout) ·
[Auto Organizer](https://github.com/willcai456/AutoOrganizer)。

请先阅读任一 README 中的 **「本项目不包含的内容」**。这两个应用不附带任何影视内容和下载来源；
下载什么、是否合法，由你本人负责，请遵守你所在地区的法律。

> **使用 AI 助手？** 把本指南和两个仓库链接交给它。标有 **👤 你本人** 的步骤需要你亲自完成（账号、密码、密钥、
> macOS 权限弹窗、选择资源来源），其余步骤 AI 助手可以代为完成或一步步指导你。详见 [AGENTS.md](../AGENTS.md)。

---

## 0. 准备

| 项目 | 说明 |
|---|---|
| 一台 Mac | macOS 14 Sonoma 或更高版本，Apple 芯片或 Intel 均可。最好是一直开着的 Mac mini。 |
| 存储空间 | 内置硬盘即可；片库较大时建议外接硬盘（本指南称为 `/Volumes/Media`）。 |
| 时间 | 第一次大约 1–2 小时。 |
| 账号 👤 | 免费的 [TMDb](https://www.themoviedb.org/signup) 账号（用于申请 API Key）。可选：迅雷、夸克。 |

让 Mac 保持唤醒：**系统设置 → 能耗**（笔记本为 电池 → 选项）→ 打开 **显示器关闭时，防止自动进入睡眠**。

## 1. 规划文件夹（第一步就做）

选定**一个**上级文件夹，建立下面的结构。如果只有内置硬盘，可以用 `~/Media`。

```
/Volumes/Media/
├── Downloads/
│   ├── Xunlei/        ← 迅雷 / qBittorrent 下载到这里           （Media Scout：迅雷下载目录）
│   ├── Handoff/       ← Media Scout 把下载完成的内容交到这里     （Media Scout：整理目录 · AO：下载来源）
│   └── Quark/         ← 夸克网盘下载到这里                       （AO：“Quark downloads” 来源）
└── Library/
    ├── Chinese Movies/     ← Emby 媒体库「Chinese Movies」  （内容类型：电影）
    ├── Chinese TV Shows/   ← Emby 媒体库「Chinese TV Shows」（内容类型：电视节目）
    ├── Foreign Movies/     ← Emby 媒体库「Foreign Movies」  （电影）
    ├── Foreign TV Shows/   ← Emby 媒体库「Foreign TV Shows」（电视节目）
    ├── Kids Movies/        ← Emby 媒体库「Kids Movies」     （电影）
    └── Kids TV Shows/      ← Emby 媒体库「Kids TV Shows」   （电视节目）
```

> **已经有 Emby 和自己的媒体库？** 保留即可。Auto Organizer 支持两种结构：**Movies + TV Shows**（电影、剧集各一个媒体库，
> 最常见的 Emby 设置）或 **By category**（上面的六个）。在第 5 步选择与你最接近的一种，指向你现有的媒体库文件夹。
> 仍然需要建好三个 `Downloads` 文件夹，并且它们不能放在任何媒体库文件夹里。第 3 步可以跳过建库。
>
> 全新搭建、想简单一点？只建 `Library/Movies` 和 `Library/TV Shows` 两个文件夹即可。

```bash
M=/Volumes/Media   # 或者：M=~/Media
mkdir -p "$M"/Downloads/{Xunlei,Handoff,Quark} \
         "$M"/Library/{"Chinese Movies","Chinese TV Shows","Foreign Movies","Foreign TV Shows","Kids Movies","Kids TV Shows"}
```

重要规则：
- **下载文件夹和媒体库文件夹必须分开**，不能互相包含。违反这一点时 Auto Organizer 会拒绝保存设置。
- `Handoff` **不能**放在 `Xunlei` 里面。
- Downloads 和 Library 最好在**同一块硬盘**上，这样移动是瞬间完成的。
- 即使不用夸克，也要建好 `Downloads/Quark`，Auto Organizer 需要这个来源。

## 2. 安装工具

打开 **终端**。

1. 命令行工具（编译两个应用都需要）：
   ```bash
   xcode-select --install
   ```
2. [Homebrew](https://brew.sh)（安装结束时按提示把它加入 PATH）：
   ```bash
   /bin/bash -c "$(curl -fsSL https://raw.githubusercontent.com/Homebrew/install/HEAD/install.sh)"
   ```
3. Media Scout 的编译工具和 git：
   ```bash
   brew install git go
   brew install --cask dotnet-sdk
   ```
   检查：`dotnet --version` 应显示 10.x 或更高。（Media Scout 的编译脚本会自动下载所需的 Go 版本。）
4. 可选，让 Auto Organizer 更好地识别音轨语言：
   ```bash
   brew install ffmpeg
   ```

## 3. 安装并配置 Emby Server

1. 👤 从官网 <https://emby.media/download.html> 下载 **Emby Server macOS 版**，移到「应用程序」并打开。
   如果被系统拦截：**系统设置 → 隐私与安全性 → 仍要打开**。
2. 在浏览器打开 <http://localhost:8096>，进入设置向导：
   - 👤 选择语言，**创建管理员用户名和密码**。
   - 向导里可以先跳过添加媒体库，下一步再加。
   - 首选元数据语言：按需选择，例如中文（简体）或英语。
3. 添加六个媒体库：Emby **设置（齿轮）→ 媒体库 → 新媒体库**，每个文件夹建一个：

   | 显示名称 | 内容类型 | 文件夹 |
   |---|---|---|
   | Chinese Movies | 电影 | `…/Library/Chinese Movies` |
   | Chinese TV Shows | 电视节目 | `…/Library/Chinese TV Shows` |
   | Foreign Movies | 电影 | `…/Library/Foreign Movies` |
   | Foreign TV Shows | 电视节目 | `…/Library/Foreign TV Shows` |
   | Kids Movies | 电影 | `…/Library/Kids Movies` |
   | Kids TV Shows | 电视节目 | `…/Library/Kids TV Shows` |

   想只用两个媒体库？只建 **Movies**（电影）和 **TV Shows**（电视节目），并在第 5 步选择 2 个媒体库的结构。

   如果看不到外接硬盘，macOS 会询问是否允许 Emby 访问可移除宗卷，👤 点 **允许**。
4. 👤 创建 API 密钥：**设置 → 高级 → API 密钥 → 新建 API 密钥**，命名为 `Media apps`。复制这个密钥，两个应用都要用。
5. 可选：让 Emby 开机自动启动：**系统设置 → 通用 → 登录项 → +** → Emby Server。

✅ **检查：** <http://localhost:8096> 中能看到你的媒体库（六个或两个），目前是空的。

## 4. 安装下载器

二选一，都下载到 `Downloads/Xunlei`。

**迅雷 Mac 版**
1. 👤 从官网安装并登录。
2. 在迅雷设置中：把下载目录改为 `…/Downloads/Xunlei`，并关闭「新建任务时弹出确认」。

**qBittorrent**
1. 👤 从 <https://www.qbittorrent.org> 安装。第一次打开时请右键 → **打开**（应用未经公证）。
2. qBittorrent → **设置 → 下载**：默认保存路径设为 `…/Downloads/Xunlei`。
3. **设置 → Web UI**：勾选 **Web 用户界面**；端口改为 **8081**（8080 留给 Auto Organizer）；IP 地址填 `127.0.0.1`；
   👤 设置任意用户名和密码；勾选 **对本地主机上的客户端跳过身份验证**。
4. 把 qBittorrent 加入 **系统设置 → 通用 → 登录项**。

注意：BT 下载在运行期间会把内容上传给其他人，请参阅「本项目不包含的内容」。

## 5. 安装 Auto Organizer

```bash
mkdir -p ~/Apps && cd ~/Apps
git clone https://github.com/willcai456/AutoOrganizer.git
cd AutoOrganizer
Tools/build_app.sh --install
open /Applications/AutoOrganizer.app
```

如果被系统拦截：**系统设置 → 隐私与安全性 → 仍要打开**。

应用会直接打开 **Settings（设置）**（没有任何预设）：

| 设置项 | 填写 |
|---|---|
| Download sources → Quark downloads | `…/Downloads/Quark` |
| **Add source folder** → 名称 `Media Scout hand-off` | `…/Downloads/Handoff` |
| Emby libraries → Library layout | **By category（6 个媒体库）**；如果你的 Emby 是电影、剧集各一个，选 **Movies + TV Shows（2 个媒体库）** |
| Emby libraries（文件夹各行） | 对应的 `…/Library/…` 文件夹 |
| Emby server URL | `http://127.0.0.1:8096` |
| Emby API key | 第 3.4 步的密钥 → 点 **Test** |
| Schedule（计划） | 保持开启。不用夸克的话，关闭 **Include the Quark share check**。 |
| Open at login（登录时打开） | 开启 |

点 **Save（保存）**。找到的文件夹旁会显示绿色对勾。

**夸克 → Emby 全自动（使用夸克的话推荐开启）。** 设置好之后，你在夸克网盘「来自：分享」里存的任何内容（用手机、网页或 Mac 都行）
都会被自动下载并整理进 Emby。Auto Organizer 不会删除夸克里的副本，需要时请自己删除。

设置方法：👤 安装夸克网盘 Mac 版并登录，把它的下载目录设为 `…/Downloads/Quark`；然后在 Auto Organizer 中点
**Request Accessibility access**，并在 **系统设置 → 隐私与安全性 → 辅助功能** 中允许。检查结果正确之前请保持
**Dry run（演练模式）** 开启，确认无误后再关闭，才会真正开始下载。（每次重新编译应用后，都要在辅助功能列表中把它删掉再重新添加。）

✅ **检查：** 点 **Check local folders**。仪表盘显示两个来源正常，各媒体库都有数量（0 也没问题）。

## 6. 安装 Media Scout

```bash
cd ~/Apps
git clone https://github.com/willcai456/MediaScout.git
cd MediaScout
./scripts/build-mac-app.sh
cp -R "out/Media Scout.app" /Applications/
open "/Applications/Media Scout.app"
```

菜单栏会出现望远镜图标，浏览器会打开设置页 <http://localhost:8099/settings>：

| 分区 | 字段 | 填写 |
|---|---|---|
| Emby 媒体库 | Emby 地址 | `http://localhost:8096` |
| | API 密钥 | 第 3.4 步的密钥 → **测试连接**，再点 **保存** |
| 下载器 | 下载器 | 迅雷或 qBittorrent。qBittorrent 填 `http://127.0.0.1:8081/` → **测试连接** |
| 交给 AutoOrganizer 整理 | 整理目录 | `…/Downloads/Handoff` → **保存** |
| 下载与媒体库 | 迅雷下载目录 | `…/Downloads/Xunlei` |
| | 电影库目录 / 剧集库目录 | 留空，设置了整理目录时不会用到 |
| 元数据（TMDb） | TMDb API Key | 👤 在 <https://www.themoviedb.org/settings/api> 申请 |
| 资源站点 | ＋ 添加站点 | 👤 **由你自己选择并承担责任。** 不添加任何站点就搜不到资源。 |
| 优选关键词 | | 可选，例如 `2160p`、`中字` |
| 首页入口 | | 保持默认 |
| 网页访问 | 密码 | 👤 设置一个（至少 6 位），才能在手机、iPad 上使用 |
| 夸克网盘 | Cookie | 可选，👤 只能由你本人粘贴，见 docs/standalone-mac-app.md |

在菜单栏望远镜图标中打开 **登录时自动启动**。

✅ **检查：** <http://localhost:8099/> 显示三个入口：Emby、找片、媒体库管理（Auto Organizer），且都能连上。

## 7. 端到端测试

1. 把一段**你有权使用**的短视频（大于 100 MB）复制到 `…/Downloads/Handoff`，放在类似
   `Big Buck Bunny (2008)/Big Buck Bunny (2008).mp4` 的文件夹中。（[Big Buck Bunny](https://peach.blender.org) 是一部免费、开放授权的影片，可以用来测试。）
2. 等 3 分钟（下载内容需要稳定），然后在 Auto Organizer 中点 **Check local folders**。
3. 它会把影片移进某个电影库，或者放进 **Review（待审核）** 列表，在那里选择媒体库即可。
4. 在 Emby 中，这部影片会出现在对应的媒体库里（Emby 扫描可能需要一分钟）。

四步都正常，就说明整套系统已经打通。之后的流程是：在 Media Scout 中找片 → 下载 → Media Scout 交给 `Handoff`
→ Auto Organizer 整理入库 → Emby 中可以观看。

## 8. 在其他设备上使用

- 在家：`http://<Mac 名称>.local:8099`（Media Scout）和 `http://<Mac 名称>.local:8096`（Emby）。Media Scout 设置页会列出具体地址。
- 在外：在 Mac 和你的设备上安装 [Tailscale](https://tailscale.com)。**不要**在路由器上做端口转发。

## 常见问题

| 问题 | 解决办法 |
|---|---|
| 「无法打开应用」 | 系统设置 → 隐私与安全性 → 仍要打开。 |
| Auto Organizer 无法保存 | 查看 Save 按钮上方的橙色提示：有文件夹没填，或有两个文件夹互相包含。 |
| 来源显示 “Unavailable” | 硬盘没挂载，或 macOS 拒绝了访问：检查 系统设置 → 隐私与安全性 → 文件和文件夹 / 完全磁盘访问权限。 |
| Media Scout 搜不到资源 | 没有添加资源站点，或没填 TMDb API Key。 |
| 提示「连不上 qBittorrent」 | qBittorrent 没运行，或 Web UI 不在 8081 端口。 |
| 8080 端口被占用 | 其他程序（常见是 qBittorrent）占用了 8080。改掉它，或者修改 Auto Organizer 的 Settings → Web dashboard 端口，并同步修改 Media Scout 的 首页入口 → AutoOrganizer 本机地址。 |
| 夸克弹窗挡住界面 | Auto Organizer 每一步之前会自动关闭弹窗。想减少弹窗：在 **夸克 → 设置** 中关闭不需要的通知（分享更新、其他/推广）和悬浮窗；并在 **系统设置 → 通知 → 夸克网盘** 中关闭 **允许通知**。 |
| 夸克检查失败 | 没有授予辅助功能权限（每次重新编译后需重新添加），或夸克界面有变化，见 Auto Organizer 的 docs/GUIDE.md。 |

## 使用的端口

| 端口 | 服务 |
|---|---|
| 8096 | Emby |
| 8099 | Media Scout |
| 8080 | Auto Organizer 网页面板 |
| 8081 | qBittorrent Web UI（仅本机） |
| 18098 | PanSou，Media Scout 内置（仅本机） |
