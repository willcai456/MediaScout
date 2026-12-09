# From-scratch setup: Emby + Media Scout + Auto Organizer on a Mac

**English** · [简体中文](SETUP.zh-CN.md)

This guide takes a Mac with nothing installed to a working home media system:

```
Media Scout (find + download)  →  Auto Organizer (sort)  →  Emby (watch)
```

It is the same guide in both repositories:
[Media Scout](https://github.com/willcai456/MediaScout) ·
[Auto Organizer](https://github.com/willcai456/AutoOrganizer).

Read **“What is NOT included”** in either README first. These apps come with no media and no download
sources; you are responsible for what you download and for following the law where you live.

> **Using an AI assistant?** Give it this guide and the two repository links. Steps marked **👤 You** need a
> person (accounts, passwords, keys, macOS permission prompts, choosing sources). Everything else an
> assistant can do or walk you through. See [AGENTS.md](../AGENTS.md).

---

## 0. What you need

| Item | Notes |
|---|---|
| A Mac | macOS 14 Sonoma or later, Apple silicon or Intel. A Mac mini that stays on is ideal. |
| Storage | The internal disk works. For a big library, an external drive (this guide calls it `/Volumes/Media`). |
| Time | About 1–2 hours the first time. |
| Accounts 👤 | A free [TMDb](https://www.themoviedb.org/signup) account (for an API key). Optional: Xunlei, Quark. |

Keep the Mac awake: **System Settings → Energy** (or Battery → Options on a laptop) → turn on
**Prevent automatic sleeping when the display is off**.

## 1. Plan your folders (do this first)

Pick **one** parent folder and create this layout. Use `~/Media` if you only have the internal disk.

```
/Volumes/Media/
├── Downloads/
│   ├── Xunlei/        ← Xunlei / qBittorrent save here         (Media Scout: 迅雷下载目录)
│   ├── Handoff/       ← Media Scout hands finished downloads here (Media Scout: 整理目录 · AO: source)
│   └── Quark/         ← Quark Cloud Drive downloads here         (AO: “Quark downloads” source)
└── Library/
    ├── Chinese Movies/     ← Emby library “Chinese Movies”   (content type: Movies)
    ├── Chinese TV Shows/   ← Emby library “Chinese TV Shows” (content type: TV Shows)
    ├── Foreign Movies/     ← Emby library “Foreign Movies”   (Movies)
    ├── Foreign TV Shows/   ← Emby library “Foreign TV Shows” (TV Shows)
    ├── Kids Movies/        ← Emby library “Kids Movies”      (Movies)
    └── Kids TV Shows/      ← Emby library “Kids TV Shows”    (TV Shows)
```

> **Already have Emby with your own libraries?** Keep them. Auto Organizer supports two layouts:
> **Movies + TV Shows** (one library each, the usual Emby setup) or **By category** (the six above). Pick the
> one closest to yours in step 5 and point it at your existing library folders. You still need the three
> `Downloads` folders, and they must not be inside any library folder. Skip creating libraries in step 3.
>
> Starting fresh and want it simpler? Create just `Library/Movies` and `Library/TV Shows` instead of the six.

```bash
M=/Volumes/Media   # or: M=~/Media
mkdir -p "$M"/Downloads/{Xunlei,Handoff,Quark} \
         "$M"/Library/{"Chinese Movies","Chinese TV Shows","Foreign Movies","Foreign TV Shows","Kids Movies","Kids TV Shows"}
```

Rules that matter:
- **Downloads and Library must be separate.** No download folder may be inside a library folder, or the
  other way round. Auto Organizer refuses to save settings that break this.
- `Handoff` must **not** be inside `Xunlei`.
- Keep Downloads and Library on the **same drive** so moves are instant.
- Create `Downloads/Quark` even if you won't use Quark — Auto Organizer needs that source to exist.

## 2. Install the tools

Open **Terminal**.

1. Command Line Tools (needed to build both apps):
   ```bash
   xcode-select --install
   ```
2. [Homebrew](https://brew.sh) (follow the instructions it prints at the end to add it to your PATH):
   ```bash
   /bin/bash -c "$(curl -fsSL https://raw.githubusercontent.com/Homebrew/install/HEAD/install.sh)"
   ```
3. Build tools for Media Scout, plus git:
   ```bash
   brew install git go
   brew install --cask dotnet-sdk
   ```
   Check: `dotnet --version` should print 10.x or later. (Media Scout's build script downloads the Go
   version it needs by itself.)
4. Optional, for better language detection in Auto Organizer:
   ```bash
   brew install ffmpeg
   ```

## 3. Install and configure Emby Server

1. 👤 Download **Emby Server for macOS** from the official site, <https://emby.media/download.html>, and move
   it to Applications. Open it. If macOS blocks it, use **System Settings → Privacy & Security → Open Anyway**.
2. Open <http://localhost:8096> in a browser. The setup wizard starts.
   - 👤 Choose your language and **create the admin user and password**.
   - You can skip adding libraries in the wizard; do it in the next step.
   - Preferred metadata language: e.g. Chinese (Simplified) or English, as you like.
3. Add the six libraries. Emby **Settings (gear) → Library → New Library**, once for each folder:

   | Display name | Content type | Folder |
   |---|---|---|
   | Chinese Movies | Movies | `…/Library/Chinese Movies` |
   | Chinese TV Shows | TV Shows | `…/Library/Chinese TV Shows` |
   | Foreign Movies | Movies | `…/Library/Foreign Movies` |
   | Foreign TV Shows | TV Shows | `…/Library/Foreign TV Shows` |
   | Kids Movies | Movies | `…/Library/Kids Movies` |
   | Kids TV Shows | TV Shows | `…/Library/Kids TV Shows` |

   Prefer two libraries? Create just **Movies** (Movies) and **TV Shows** (TV Shows) instead, and choose the
   2-library layout in step 5.

   If the folder picker can't see an external drive, macOS will ask whether Emby may access removable
   volumes — 👤 click **Allow**.
4. 👤 Create an API key: **Settings → Advanced → API Keys → New API Key**, name it `Media apps`. Copy the key;
   both apps use it.
5. Optional: make Emby start at login — **System Settings → General → Login Items → +** → Emby Server.

✅ **Check:** <http://localhost:8096> shows your libraries (six, or two), empty for now.

## 4. Install a downloader

Choose one. Both save into `Downloads/Xunlei`.

**Xunlei (迅雷) for Mac**
1. 👤 Install from the official site and sign in.
2. In Xunlei's settings: set the download folder to `…/Downloads/Xunlei`, and turn off the
   confirmation pop-up for new tasks (新建任务时弹出确认).

**qBittorrent**
1. 👤 Install from <https://www.qbittorrent.org>. The first time, right-click → **Open** (it isn't notarized).
2. qBittorrent → **Settings → Downloads**: default save path `…/Downloads/Xunlei`.
3. **Settings → Web UI**: tick **Web User Interface**; port **8081** (8080 belongs to Auto Organizer);
   IP address `127.0.0.1`; 👤 set any username and password; tick **Bypass authentication for clients on
   localhost**.
4. Add qBittorrent to **System Settings → General → Login Items**.

Remember: BitTorrent uploads to others while it runs. See “What is NOT included”.

## 5. Install Auto Organizer

```bash
mkdir -p ~/Apps && cd ~/Apps
git clone https://github.com/willcai456/AutoOrganizer.git
cd AutoOrganizer
Tools/build_app.sh --install
open /Applications/AutoOrganizer.app
```

If macOS blocks it: **System Settings → Privacy & Security → Open Anyway**.

The app opens on **Settings** (nothing is preset):

| Setting | Value |
|---|---|
| Download sources → Quark downloads | `…/Downloads/Quark` |
| **Add source folder** → name `Media Scout hand-off` | `…/Downloads/Handoff` |
| Emby libraries → Library layout | **By category (6 libraries)**, or **Movies + TV Shows (2 libraries)** if that's your Emby |
| Emby libraries (folder rows) | the matching `…/Library/…` folders |
| Emby server URL | `http://127.0.0.1:8096` |
| Emby API key | the key from step 3.4 → press **Test** |
| Schedule | leave on. If you won't use Quark, turn off **Include the Quark share check**. |
| Open at login | on |

Press **Save**. Every folder shows a green check when found.

**Quark → Emby automation (recommended if you use Quark).** Once this is set up, anything you save to
`来自：分享` in your Quark drive (from your phone, the web or the Mac) is downloaded and filed into Emby
automatically. Auto Organizer never deletes your Quark copy; remove it yourself when you like.

To set it up: 👤 install Quark Cloud Drive for Mac, sign in, set its download folder to
`…/Downloads/Quark`, then in Auto Organizer press **Request Accessibility access** and allow it in
**System Settings → Privacy & Security → Accessibility**. Leave **Dry run** on until a check lists the right items, then turn it off so downloads really start.
(After every rebuild of the app, remove and re-add it in that Accessibility list.)

✅ **Check:** press **Check local folders**. The Dashboard lists both sources as OK and your libraries
with counts (0 is fine).

## 6. Install Media Scout

```bash
cd ~/Apps
git clone https://github.com/willcai456/MediaScout.git
cd MediaScout
./scripts/build-mac-app.sh
cp -R "out/Media Scout.app" /Applications/
open "/Applications/Media Scout.app"
```

A binoculars icon appears in the menu bar and the settings page opens at <http://localhost:8099/settings>.
The page is in Chinese; the table gives the English meaning.

| Section | Field | Value |
|---|---|---|
| Emby 媒体库 (Emby library) | Emby 地址 (address) | `http://localhost:8096` |
| | API 密钥 (API key) | the key from step 3.4 → **测试连接** (Test), then **保存** (Save) |
| 下载器 (Downloader) | 下载器 | 迅雷 (Xunlei) or qBittorrent. For qBittorrent: `http://127.0.0.1:8081/` → **测试连接** |
| 交给 AutoOrganizer 整理 (hand off to AO) | 整理目录 (hand-off folder) | `…/Downloads/Handoff` → **保存** |
| 下载与媒体库 (Downloads & libraries) | 迅雷下载目录 (download folder) | `…/Downloads/Xunlei` |
| | 电影库目录 / 剧集库目录 | leave empty — not used while the hand-off folder is set |
| 元数据（TMDb） | TMDb API Key | 👤 from <https://www.themoviedb.org/settings/api> |
| 资源站点 (Sources) | ＋ 添加站点 | 👤 **your choice and your responsibility.** Nothing works until you add one. |
| 优选关键词 (Preferred keywords) | | optional, e.g. `2160p`, `中字` |
| 首页入口 (Home links) | | leave defaults |
| 网页访问 (Web access) | password | 👤 set one (6+ characters) to use it from a phone or iPad |
| 夸克网盘 (Quark) | Cookie | optional, 👤 only you should paste this; see docs/standalone-mac-app.md |

From the binoculars menu-bar icon, turn on **登录时自动启动** (start at login).

✅ **Check:** <http://localhost:8099/> shows three tiles — Emby, 找片 (Find) and 媒体库管理 (Library
manager / Auto Organizer) — all reachable.

## 7. End-to-end test

1. Copy any short video **you own** (over 100 MB) into `…/Downloads/Handoff`, inside a folder named like
   `Big Buck Bunny (2008)/Big Buck Bunny (2008).mp4`. ([Big Buck Bunny](https://peach.blender.org) is a free,
   openly licensed film you can use.)
2. Wait 3 minutes (downloads must settle), then in Auto Organizer press **Check local folders**.
3. It either moves the film into a Movies library, or lists it under **Review** — pick the library there.
4. In Emby, the film appears in that library (Emby may take a minute to scan).

If all four steps work, the whole chain works. From now on: find something in Media Scout → it downloads →
Media Scout hands it to `Handoff` → Auto Organizer files it → Emby shows it.

## 8. Using it from other devices

- At home: `http://<Mac name>.local:8099` (Media Scout) and `http://<Mac name>.local:8096` (Emby).
  Media Scout's settings page lists the exact addresses.
- Away from home: install [Tailscale](https://tailscale.com) on the Mac and your devices. **Do not** forward
  ports on your router.

## Troubleshooting

| Problem | Fix |
|---|---|
| “App can't be opened” | System Settings → Privacy & Security → Open Anyway. |
| Auto Organizer won't save | Read the orange list above Save: a folder is missing or two folders overlap. |
| A source shows “Unavailable” | The drive isn't mounted, or macOS denied access — check System Settings → Privacy & Security → Files and Folders / Full Disk Access. |
| Media Scout finds nothing | No sources added, or the TMDb key is missing. |
| qBittorrent “连不上” | qBittorrent isn't running, or Web UI isn't on port 8081. |
| Port 8080 in use | Something else (often qBittorrent) uses 8080. Move it, or change Auto Organizer's port in Settings → Web dashboard and Media Scout's 首页入口 → AutoOrganizer 本机地址 to match. |
| Quark pop-ups get in the way | Auto Organizer closes them before each step. To get fewer: in **Quark → 设置**, turn off the notifications you don't need (share updates, “other”/promotions) and the floating window (悬浮窗); and in **System Settings → Notifications → 夸克网盘**, turn off **Allow notifications**. |
| Quark check fails | Accessibility not granted (re-add after each rebuild), or Quark's UI changed — see Auto Organizer's docs/GUIDE.md. |

## Ports used

| Port | Service |
|---|---|
| 8096 | Emby |
| 8099 | Media Scout |
| 8080 | Auto Organizer web dashboard |
| 8081 | qBittorrent Web UI (localhost only) |
| 18098 | PanSou, inside Media Scout (localhost only) |
