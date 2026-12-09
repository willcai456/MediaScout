# Media Scout

**English** · [简体中文](README.zh-CN.md)

**A macOS companion app for [Emby](https://emby.media) running on a Mac.** Media Scout helps you discover
movies and TV shows, find a version you want on the sources *you* configure, send it to your downloader, and
file the finished download into your Emby library — all from a web page you can open on the Mac, a phone or
an iPad on your home network.

> **Mac only.** Media Scout is a menu-bar app for macOS (Apple silicon or Intel). It is designed for a Mac
> that runs Emby Server, such as a Mac mini home server.

It is the partner of **[Auto Organizer](https://github.com/willcai456/AutoOrganizer)**:
**Media Scout finds → Auto Organizer organizes → Emby plays.** Each app also works on its own.

> **Based on [FireFly 萤火虫](https://github.com/leigangzhang/Firefly) by Zhang Ray** (MIT licence), a
> Jellyfin plugin. Media Scout is a standalone Emby edition of it. It does not need Jellyfin. The original
> README is kept in [docs/FireFly-original-README.md](docs/FireFly-original-README.md).

## Features

- **Discover:** trending lists for movies, TV, anime, documentaries and variety shows, with details, cast,
  seasons and ratings from TMDb. Search in Chinese or the original title.
- **Find releases on your own sources:** no sources are built in. Add the sites you use, rank versions with
  preferred keywords (`2160p`, `中字`…), and see quality, subtitles and size before you choose.
- **Download:** send a whole season, several episodes or one episode to **Xunlei (迅雷)** or
  **qBittorrent**. Progress is tracked and cancelled downloads are cleaned up.
- **File into Emby:** finished downloads are renamed the way Emby expects and moved into your Emby library
  with their subtitles, then Emby is asked to refresh. Or hand them to **Auto Organizer** instead.
- **Quark Cloud Drive (optional):** search shared Quark links through the bundled
  [PanSou](https://github.com/fish2018/pansou) and save them to your Quark drive.
- **Use it from any device:** a built-in web server (port 8099). Set an access password to open it from
  other devices; until then, only the Mac itself can open it.

## Requirements

- macOS (Apple silicon or Intel)
- Emby Server, usually on the same Mac, plus an Emby API key
- A free [TMDb API key](https://www.themoviedb.org/settings/api)
- Xunlei for Mac or qBittorrent
- To build: .NET 10 SDK, Go (`brew install go`) and the Xcode Command Line Tools

## Build and run

```bash
git clone https://github.com/willcai456/MediaScout.git
cd MediaScout
./scripts/build-mac-app.sh
```

This creates `out/Media Scout.app`, which includes its own .NET runtime. Move it to `/Applications` and
open it. A binoculars icon appears in the menu bar and the settings page opens in your browser.

## First-time setup

No folders, keys or passwords are preset. In **设置 (Settings)**:

1. **Emby 媒体库:** your Emby address (usually `http://localhost:8096`) and an API key
   (Emby → Dashboard → Advanced → API Keys). Click **测试连接** (Test), then **保存** (Save).
2. Your download folder, your movie and TV library folders, and your TMDb API key.
3. **Add at least one source** — Media Scout finds nothing until you do.
4. Optional: **网页访问** to set a password for other devices; **交给 AutoOrganizer 整理** to hand
   downloads to Auto Organizer; **下载器** to switch between Xunlei and qBittorrent.

Then open `http://localhost:8099/` on the Mac, or `http://<your Mac's LAN IP>:8099/` from another device.

Full details: **[docs/standalone-mac-app.md](docs/standalone-mac-app.md)** (English).

## Disclaimer

Media Scout does not provide any films or TV shows. It has no built-in sources, does not store or
distribute media, and only connects to the sites and downloaders you configure. You are responsible for
complying with copyright law where you live. Not affiliated with Emby, Jellyfin, TMDb, Xunlei or Quark.

## License

[MIT](LICENSE) — original work © Zhang Ray (FireFly). Bundled PanSou © fish2018, MIT
([third_party/PANSOU.md](third_party/PANSOU.md)).
