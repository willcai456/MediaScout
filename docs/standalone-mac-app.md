# Media Scout: the FireFly standalone Mac app (Emby edition)

A version of FireFly that does not need Jellyfin. The app is called **Media Scout**, the partner of AutoOrganizer: Media Scout finds, AutoOrganizer organizes, Emby plays. Code, folders and the data directory (`~/Library/Application Support/FireFly`) keep the FireFly name, so settings carry over. It runs its own small web server, so you open the interface in any browser on the Mac or on your home network. Finished downloads are filed into your **Emby** library.

## Build

Requirements: .NET 10 SDK, Go (`brew install go`, used to compile the bundled PanSou) and the Xcode command-line tools.

```bash
./scripts/build-mac-app.sh
```

The script builds `out/Media Scout.app`. The app includes its own .NET runtime, so the Mac that runs it doesn't need .NET installed. It builds for this Mac's architecture by default. To build for the other one, set `RID=osx-x64` (Intel) or `RID=osx-arm64` (Apple silicon).

## Use

1. Open `Media Scout.app` (you can move it to `/Applications` first). A binoculars icon appears in the menu bar. If an older `FireFly.app` is installed, quit and delete it first, then turn on 登录时打开 again in the new app. On first launch, the settings page opens in your browser.
2. In **设置** (Settings):
   - **Emby 媒体库**: Enter the Emby address (usually `http://localhost:8096`) and an API key. Create the key in Emby under Dashboard → Advanced → API Keys. Click **测试连接** (Test connection), then **保存** (Save).
   - **网页访问**: Set an access password if you want to use FireFly from your phone, iPad or another computer. Until you set one, only this Mac can open FireFly.
   - The remaining settings work the same as in the plugin: the Xunlei download folder, TMDb API key, download sites and preferred keywords.
3. Open `http://localhost:8099/` on the Mac, or `http://<Mac's LAN IP>:8099/` from other devices. The settings page lists the LAN addresses.

## Handing downloads to AutoOrganizer

Under Settings → **交给 AutoOrganizer 整理**, enter an inbox folder (for example `/Volumes/Media/Downloads/Handoff`). When a download finishes, FireFly then **doesn't file it into Emby**. It moves the whole download, the release folder or a loose video plus its subtitles, into the inbox under the same clean name a Quark save gets (see the Quark naming rules below): `Space Jam (1996) 儿童电影/Space Jam (1996).mp4`, `The Crown (2016) 外语/Season 01/The Crown S01E01.mkv`, or the show's existing Emby folder name. Site names such as `[www.domp4.cc]` therefore never reach AutoOrganizer, and the category tag after the year tells it Kids, Chinese or Foreign. The names come from TMDb when the download is submitted; files whose episode or title can't be recognised keep their original names. While this is on, the movie and TV library folders below are not used. Leave it empty to have FireFly rename and file into Emby itself.

- The inbox must be an AutoOrganizer download source, and must not be the Quark or Baidu folder. It can't be the Xunlei download folder, or inside it, or contain it.
- A download is handed off only when Xunlei has no temporary files (`.xltd`, `.td`) left in that release folder. Until then the task stays "downloading" and says what it's waiting for.
- Only real media is handed off. In the hidden staging folder, FireFly keeps videos of at least 100 MB that aren't samples, trailers or ads, plus subtitles named after them. It deletes everything else, `.nfo` files included, because AutoOrganizer and Emby write fresh ones after matching. What counts as a sample, trailer or ad:
  - anything in a `Sample`, `Samples`, `Trailer(s)`, `样片` or `预告片` folder;
  - a file name starting with "sample", or ending with "sample" or "trailer" (`Dune.2021.sample.mkv`, `Dune.2021.Trailer2.mp4`);
  - a file name containing 样片, 预告片 or 广告.

  Titles like *Trailer Park Boys* or *The Sample Collector* aren't affected. Also deleted: `.txt`, `.url`, images, `.torrent` files and Xunlei's hidden files. If a download has no real video, it isn't moved, and the task shows why.
- The 100 MB minimum (`minVideoBytes` in the rules) also decides which search results count as having a real video and when a download counts as finished, so the three always agree.
- Items are first moved into a hidden `.firefly-incoming` folder inside the inbox, then renamed into place. AutoOrganizer skips hidden folders, so it never sees a half-copied file when the inbox is on another drive. On the same drive the move is instant.
- A movie name that already exists in the inbox gets ` - 2`. A show folder that is still in the inbox (AutoOrganizer hasn't taken it yet) gets the new episodes merged into it. Nothing is overwritten.

## Downloader: Xunlei or qBittorrent

Settings → 下载器 chooses which program FireFly gives magnet links to. Both save to the same download folder, the one set on the 找片 settings page. Changing the setting only affects new downloads; tasks already running stay with the downloader they started on.

**qBittorrent** is controlled through its built-in Web UI API, so FireFly can:

- read exact progress and completion;
- delete a cancelled download together with its files;
- once a download is finished and FireFly has moved the files, stop it and remove it from qBittorrent's list, keeping the files and not seeding.

FireFly's downloads are tagged `FireFly` in qBittorrent.

One-time setup on the Mac:

1. Install qBittorrent from qbittorrent.org. The Homebrew cask is disabled because the app is not notarized, so the first time, right-click → Open, or use System Settings → Privacy & Security → Open Anyway.
2. In qBittorrent → Settings → Web UI:
   - tick **Web User Interface (Remote control)**;
   - change the port to **8081** (8080 is AutoOrganizer's);
   - set any username and password (qBittorrent 5 will not start the Web UI without them; FireFly does not use them);
   - tick **Bypass authentication for clients on localhost**;
   - set **IP address** to `127.0.0.1`, so only programs on this Mac can connect (nothing from the network; do not forward port 8081).
3. Add qBittorrent to System Settings → General → Login Items. qBittorrent's own "start at login" option exists only on Windows.
4. In FireFly → Settings → 下载器, choose qBittorrent and click 测试连接 (test connection).

If qBittorrent is closed, starting a download shows an error, and running tasks show "连不上 qBittorrent" (can't connect to qBittorrent) until it is open again.

## Quark Drive (夸克网盘)

The search drawer has a second source, **夸克网盘**, next to **磁力**:

1. FireFly searches for Quark share links with **PanSou**, an open-source 网盘 search service bundled in the app (`third_party/pansou`, MIT; see `third_party/PANSOU.md`).
   - FireFly starts PanSou when it starts and stops it when it quits, and restarts it if it crashes. It listens on `127.0.0.1:18098` only.
   - PanSou reads public Telegram channels through Telegram's public web preview, with no account, and also queries other 网盘 search sites through its plugins. The Mac needs to be able to reach Telegram.
   - Results are filtered to ones whose title contains the film's name. Series results that name a different season (and aren't collections) are dropped, and so are movies whose year is more than one off.
   - Garbled names (e.g. "FK动z物z城", letters mixed into the title to dodge filters) are accepted when at least 60% of the title's characters (and at least 3) appear in order with at most 2 other characters between them. They are listed after the exact matches under a warning. PanSou's sources search by keyword, so few garbled shares come back at all.
   - A number right after the title counts as a sequel or season ("疯狂动物城2", "庆余年2"): sequels are dropped for movies, and for series the number must be the season being searched. Years (4 digits) and "2160p" don't count.
   - Reposts with an identical title are collapsed into the newest one.
   - Each card shows a clean name (title, year or season, episode range), the same as magnet results, with the sharer's original title underneath.
2. **查看文件** opens the share and lists its files. Folders can be opened to check episodes and sizes. Nothing is saved yet. Files that will be removed after saving are struck through and tagged **会删掉**. These are the magnet hand-off rules:
   - sample, trailer and ad videos, and `Sample`/`Trailers`/`样片` folders;
   - videos under the minimum size (100 MB);
   - every non-video file except subtitles: `.txt`, `.url`, images, `.nfo`, torrents and so on.
3. **存到夸克** first saves the share into a staging folder at the drive root, `Media Scout 暂存/<share id>/<片名 (年份)>`, and arranges it there (step 4). Only then is it moved into **「来自：分享」** in one step, so AutoOrganizer's 30-minute check never sees a half-arranged folder. The folder is named after the search: `疯狂动物城 (2016)` for a movie, `我们的蓝调时光 (2026)` for a show.
   - Folder names come from TMDb so AutoOrganizer files them on its own:
     - **Already in Emby** (e.g. season 1 is there): the existing library folder name is reused, so AutoOrganizer puts it back in the same place.
     - **Foreign** (original language not Chinese or Cantonese): the English title, `ParaNorman (2012)`, `Black Mirror (2011)`. Files inside use it too (`Black Mirror S02E01.mkv`). If TMDb has no English title, the Chinese title is kept with a hint like `英语原声`.
     - **Chinese:** the Chinese title.
     - **Category tag after the year:** movies get `儿童电影` (Kids) or `华语电影`; shows get `儿童`, `华语` or `外语`. Kids means TMDb's Family genre (and Kids for shows). AutoOrganizer ignores the tag when naming, so the library folder is `ParaNorman (2012)`. Movie tags are words AutoOrganizer already knew; show tags need AutoOrganizer from Dec 8 or later.
   - If 「来自：分享」 already has that folder (another season of the same show, say), the new content is merged in: folders with the same name are merged level by level, and a file that already exists there is kept and the new copy dropped.
   - Leftovers from an earlier failed save of the same share are cleared from the staging folder first.
4. Media Scout rearranges the saved copy into Emby's layout, so AutoOrganizer reads the right name no matter how the sharer named things:
   - **Movie:** `疯狂动物城 (2016)/疯狂动物城 (2016).mkv`. The file is renamed only when there is exactly one main video; several videos keep their names. Subtitles that share the video's name are renamed with it, keeping suffixes like `.chs.ass`.
   - **Show:** `我们的蓝调时光 (2026)/Season 01/我们的蓝调时光 S01E01.mp4`. The season comes from the file name (`S02E05`), then the folder name (`Season 2`, `S02`, `第二季`), then the season you searched. The episode comes from `S01E05`, `E05`, `第05集` or a bare number (`05.mp4`). A file without a recognisable episode number keeps its name. A second copy of an episode that's already there keeps its own name.
   - **Removed:** the sharer's wrapper folders, empty folders (often named as ads), sample/trailer/ad videos, videos under 100 MB, and all other non-video files except subtitles.
   - **Recycle bin:** deleted items go to Quark's recycle bin. If no real video is found, the share is left exactly as saved.
5. After the move, Media Scout tells AutoOrganizer:
   - **Folder is new in 「来自：分享」:** it marks the folder for download (`POST /api/quark/choice`, the same as **Download anyway** on AO's dashboard). Without that, AO skips a show already in the library, so a later season saved here would never download. The mark makes AO check Quark straight away, or right after the job it's busy with. It applies once: after the download starts AO records it as downloaded.
   - **Folder already existed:** AO notices the new items inside by itself, so Media Scout only asks for a check (`POST /api/quark`). AO doesn't queue that request when it's busy, so Media Scout asks again every minute for up to 20 minutes. AO's own 30-minute schedule is the fallback.
6. The task list shows the share as **已存到夸克**. ✕ only removes it from the list.
7. **入库后删除夸克里的副本** (Settings → 夸克网盘, off by default): every 20 minutes Media Scout checks Emby for what was saved.
   - A movie counts once Emby has it with a date added after the save, so an older copy already in the library doesn't count.
   - A show counts once Emby has every episode that was saved, and at least one of them was added after the save.
   - Then the items this save moved into 「来自：分享」 go to Quark's recycle bin, along with folders left empty. When the show folder has no files left it is removed too; the next season saved recreates it, and AutoOrganizer downloads it (see step 5).
   - After 3 days without a match Media Scout gives up and the copy stays. The task's message says which happened. Saves are recorded in `quark-cleanup.json` in the data directory, also while the switch is off.

Setup: Settings → 夸克网盘 → paste the `cookie` header from a signed-in pan.quark.cn request (DevTools → Network → any `drive-pc.quark.cn` request). The cookie is checked before it's saved, is stored only in `host.json` on this Mac, and is never sent to the browser. When it expires, saving to Quark fails with a message asking for a new one.

The Quark web API is private, the same one quark-auto-save and similar tools use. Quark can change it without notice.

## Cancelling a download

Clicking ✕ on a task that is still downloading asks for confirmation, then cancels the download and deletes what has been downloaded so far. On a finished or failed task, ✕ only removes the task from the list.

With qBittorrent, the task and its files are deleted in qBittorrent in one step; nothing is left behind. The rest of this section is about Xunlei.

Xunlei has no interface for deleting a task. What does stop it is deleting the task's files: the task then stays in Xunlei's list at "资源连接中" (connecting) and downloads nothing. Delete the task in Xunlei whenever convenient.

Right after the files are deleted, Xunlei recreates an empty skeleton once. For 24 hours FireFly keeps watching for leftovers and deletes them on each check. It deletes only top-level entries in the download folder that clearly belong to that task:

- the folder that contains `.{infohash}.js`;
- a folder named after the torrent that contains Xunlei marker files;
- loose files whose names match the torrent's files.

Submitting the same release again stops this cleanup.

Xunlei 5.x writes straight to the final file name and keeps a hidden `.{file name}.js` next to the file while it downloads. FireFly treats that file as still downloading: it does not mark the task done or hand it off until the marker is gone, even if the file has reached its full size.

## Home page

`/` is a home page with three tiles: **Emby** (port 8096), **找片** (FireFly, at `/find`) and **媒体库管理** (library manager: AutoOrganizer, via `/ao/`). Each tile shows whether that service is reachable. The links use the address you opened FireFly with (`{host}`): at home that's the LAN IP, such as `192.168.1.10`, and from outside it's whatever address you use to reach the Mac. Change them under Settings → 首页入口.

### AutoOrganizer through FireFly (`/ao/`)

The 媒体库管理 tile opens `/ao/` by default. FireFly forwards it to AutoOrganizer's web dashboard on this Mac (default `http://127.0.0.1:8080/`, changeable under Settings → 首页入口), but only after FireFly's own access check: local, or signed in. AutoOrganizer has no login of its own, so with this only FireFly's port needs forwarding on the router. Keep 8080 closed.

- FireFly's cookie is never passed on to AutoOrganizer. Write requests from another site are refused. If AutoOrganizer isn't running, `/ao/` shows a "can't open" page, and the home tile shows 连不上 (can't connect).
- Requires an AutoOrganizer build whose dashboard uses relative API paths (`api/state`); older builds call `/api/...` and won't work under `/ao/`.
- Settings that still have the old default link (`http://{host}:8080/`) are switched to `/ao/` automatically.
- Port forwarding is still plain HTTP: the password and the session cookie are unencrypted over the internet. Tailscale avoids that.

The menu bar icon offers: open FireFly, open settings, launch at login, restart the service, view the log, open the data folder, and quit.

| Item | Location |
|---|---|
| Data (settings, tasks, favorites, cache) | `~/Library/Application Support/FireFly/` |
| Log | `~/Library/Logs/FireFly/server.log` |
| Default port | 8099 (change it under Settings → 网页访问, then restart the service) |

## Differences from the Jellyfin plugin

- The trending charts page is the home page. The "Get resources" button on Jellyfin detail pages doesn't exist here, because there is no Jellyfin page to add it to.
- "In library" status and the folder that downloads are filed into come from Emby. After filing, FireFly asks Emby to scan the library. The 已在库 ("In library") button opens the title in Emby's web interface in a new tab.
- Settings are local only. The settings page and every settings API (Emby, folders, hand-off, sites and keywords, password, port, clearing the cache) work only on this Mac, at `localhost` or through the menu bar icon. From other devices, even when signed in, `/settings` shows a "settings can only be changed on this Mac" page, the APIs return 403, and the gear icons are hidden. Remote users can still browse, search, download and see tasks. The check uses the matched route, not the raw URL, so case changes or extra slashes can't bypass it.
- Access: requests from this Mac (`localhost`) are always allowed. Other devices need the access password. Logins use a cookie and last 30 days, and changing the password signs everyone out. Eight wrong passwords from the same IP within 15 minutes lock that IP out for 15 minutes.

## Code layout

```
src/FireFly.Standalone/   ASP.NET Core web service
  Program.cs              Startup, pages, static assets, parent-process watchdog
  Api/FireFlyController.cs  Adapted from the plugin's controller; same routes and responses, so the UI is reused as-is
  Api/HostController.cs   Login, plugin-config read/write, Emby connection, web access settings
  Hosting/EmbyMediaHost.cs  IMediaHost for Emby (keeps an in-memory index of the library)
  Hosting/Access.cs       Access control (local or signed in), login throttling
  Hosting/JellyfinShims.cs  Stand-ins for Jellyfin's Plugin and BasePluginConfiguration
  Hosting/PanSouService.cs  Starts/stops the bundled PanSou
  Api/QuarkController.cs  Quark search, share preview, staged save + AutoOrganizer approve/nudge
  Hosting/QuarkCleanupService.cs  Deletes the Quark copy once Emby has it (setting)
  Web/                    Home, settings and login pages; shim.js adapter layer
src/FireFly.Core/Quark/   QuarkClient (Quark web API, staging + merge), QuarkSearch (PanSou + filtering), QuarkLayout (Emby layout), QuarkCleanup (in-Emby checks)
src/FireFly.MacApp/       Menu bar app (Swift), Info.plist, icon generator
third_party/pansou/       PanSou source (one local change: BIND_ADDR)
scripts/build-mac-app.sh  Packaging script
```

These plugin files are compiled into the standalone app as links, not copies, so upstream fixes carry over automatically: `FireFlyRuntime.cs`, `TaskMonitorService.cs`, `Configuration/PluginConfiguration.cs`, `Api/RulesController.cs`, everything in `Web/`, and `configPage.html`. The changes to plugin code are hooks the plugin never sets, so its behavior is unchanged: `firefly-detail.js` calls `F.openLibraryItem` for the 已在库 button, and `firefly-drawer.js` shows the Quark source only when `F.quark` is set and uses `F.cancelDownload` for ✕.
