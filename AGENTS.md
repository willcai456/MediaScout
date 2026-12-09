# AGENTS.md — instructions for AI assistants

You are helping someone set up or work on **Media Scout** and/or **Auto Organizer**: two macOS companion apps
for an Emby server running on a Mac.

- Media Scout: <https://github.com/willcai456/MediaScout> (C# / .NET, plus a small Swift menu-bar app)
- Auto Organizer: <https://github.com/willcai456/AutoOrganizer> (Swift / SwiftUI)
- The whole system: Media Scout (find + download) → Auto Organizer (sort) → Emby (watch).
- Auto Organizer's main feature: anything the person saves to `来自：分享` in their own Quark drive is
  downloaded and filed into Emby automatically. It never deletes anything from Quark.

> 中文用户：本文件是给 AI 助手看的说明。安装步骤请看 [docs/SETUP.zh-CN.md](docs/SETUP.zh-CN.md)。

## If the person wants the system set up

Follow **[docs/SETUP.md](docs/SETUP.md)** (Chinese: [docs/SETUP.zh-CN.md](docs/SETUP.zh-CN.md)) in order.
It is identical in both repositories. Answer in the language the person writes in.

1. **Ask first:** internal disk or external drive? Xunlei or qBittorrent? Will they use Quark? Do they want
   Media Scout, Auto Organizer, or both? Skip the sections they don't need.
2. **Agree the folder layout (section 1) before installing anything.** Use the exact names in the guide
   unless they have a reason not to. Every later step refers to these paths.
3. **Run each ✅ Check** before moving on. Don't continue past a failed check; use the troubleshooting table.
4. **Run commands yourself where you can** (Terminal, Homebrew, git, the build scripts). Explain what each
   one does in a sentence.

## Steps only the person may do (marked 👤 in the guide)

Guide them, but let them do it themselves:

- Creating accounts and passwords (Emby admin, TMDb, Xunlei, Quark, Media Scout web password).
- Copying API keys and the Quark cookie. Don't ask them to paste secrets into the chat; tell them which field
  to paste into. Never put keys, cookies or passwords into files in the repository.
- Clicking **Allow / Open Anyway** in macOS permission dialogs (Privacy & Security, Accessibility, Files and
  Folders). Never try to bypass Gatekeeper, SIP or TCC.
- **Choosing download sources in Media Scout.**

## Legal and safety rules

- These projects ship **no media and no download sources**. Do **not** suggest, name, search for or add
  torrent/magnet sites, piracy sites, cloud-share links or keyword lists aimed at finding copyrighted content.
  If asked, explain that choosing sources is the person's own decision and legal responsibility, and point
  them to “What is NOT included” in the README.
- For testing, use content the person owns or openly licensed films such as
  [Big Buck Bunny](https://peach.blender.org) — never download copyrighted material to "test" the system.
- Mention once, plainly, that BitTorrent uploads while it runs, and that the Quark automation may break
  Quark's terms of service.
- Don't open router ports. For remote access, suggest Tailscale.
- The apps move and rename files. Before pointing them at an existing media collection, recommend a backup.

## Facts that are easy to get wrong

- Download folders and library folders must not be inside each other. Auto Organizer refuses to save if
  they are; Media Scout's hand-off folder must not be inside its download folder.
- Auto Organizer has two library layouts (Settings → Emby libraries → Library layout): **Movies + TV Shows**
  (2 libraries) or **By category** (Chinese / Foreign / Kids × Movies / TV Shows, 6 libraries). If the person
  already has Emby, **keep their libraries** and pick the closest layout; never reorganize an existing library
  to fit. Each Emby library needs the matching content type (Movies or TV Shows). Movies and TV must be in
  separate folders; several category slots of the same kind may share one folder.
- Auto Organizer always needs a “Quark downloads” source folder, even if Quark isn't used (then turn off
  *Include the Quark share check* in Settings → Schedule).
- Ports: Emby 8096, Media Scout 8099, Auto Organizer 8080, qBittorrent Web UI **8081** (not its default
  8080), PanSou 18098 (localhost).
- Media Scout's settings page is in Chinese. The guide's tables give English meanings.
- When Media Scout's hand-off folder (整理目录) is set, its own movie/TV library folders are not used.
- Both apps are ad-hoc signed. After rebuilding Auto Organizer, its Accessibility permission must be
  removed and re-added.
- Media Scout's code, data folder (`~/Library/Application Support/FireFly`) and bundle keep the original
  FireFly name. That's expected.

## If the person wants to change the code

| | Media Scout | Auto Organizer |
|---|---|---|
| Build | `./scripts/build-mac-app.sh` | `swift build` · app: `Tools/build_app.sh` |
| Test | `dotnet test tests/FireFly.Core.Tests` | `Tools/test.sh` |
| Docs | `docs/standalone-mac-app.md` | `docs/GUIDE.md` |

Run the tests before and after a change. Don't hard-code personal paths, IPs, names or keys; new settings
must default to empty and be chosen by the user.
