// Media Scout 的 Mac 外壳：菜单栏小图标，负责启动 / 守护 / 停止自带的网页服务（Contents/Resources/server/FireFly），
// 界面本身在浏览器里（http://localhost:<端口>/）。没有 Dock 图标（LSUIElement）。
import Cocoa
import ServiceManagement

private let home = FileManager.default.homeDirectoryForCurrentUser
private let dataDir = home.appendingPathComponent("Library/Application Support/FireFly")
private let logDir = home.appendingPathComponent("Library/Logs/FireFly")
private let logURL = logDir.appendingPathComponent("server.log")
private let defaultPort = 8099

final class AppDelegate: NSObject, NSApplicationDelegate, NSMenuDelegate {
    private var statusItem: NSStatusItem!
    private var server: Process?
    private var quitting = false
    private var recentCrashes: [Date] = []
    private var statusLine = NSMenuItem(title: "正在启动…", action: nil, keyEquivalent: "")
    private var loginItem = NSMenuItem(title: "登录时自动启动", action: #selector(toggleLoginItem), keyEquivalent: "")

    func applicationDidFinishLaunching(_ notification: Notification) {
        // 只运行一份：已经在运行时直接打开网页
        let me = NSRunningApplication.current
        if NSRunningApplication.runningApplications(withBundleIdentifier: Bundle.main.bundleIdentifier ?? "")
            .contains(where: { $0.processIdentifier != me.processIdentifier }) {
            NSWorkspace.shared.open(url())
            NSApp.terminate(nil)
            return
        }

        buildMenu()
        let firstRun = !FileManager.default.fileExists(atPath: dataDir.appendingPathComponent("host.json").path)
        startServer()
        // 第一次打开（还没有设置）时直接带到设置页；登录时自动启动则安静地在后台运行
        if firstRun {
            whenReady { NSWorkspace.shared.open(self.url("/settings")) }
        }
    }

    // 在 Finder / 启动台里再次打开 App 时，打开网页
    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        openHome()
        return false
    }

    func applicationWillTerminate(_ notification: Notification) {
        quitting = true
        stopServer()
    }

    // MARK: 菜单

    private func buildMenu() {
        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        if let button = statusItem.button {
            let image = NSImage(systemSymbolName: "binoculars.fill", accessibilityDescription: "Media Scout")
            image?.isTemplate = true
            button.image = image
            button.toolTip = "Media Scout"
        }

        let menu = NSMenu()
        menu.delegate = self
        statusLine.isEnabled = false
        menu.addItem(statusLine)
        menu.addItem(.separator())
        menu.addItem(item("打开 Media Scout", #selector(openHome), "o"))
        menu.addItem(item("设置…", #selector(openSettings), ","))
        menu.addItem(.separator())
        loginItem.target = self
        menu.addItem(loginItem)
        menu.addItem(item("重启服务", #selector(restartServer), ""))
        menu.addItem(item("查看日志", #selector(openLog), ""))
        menu.addItem(item("打开数据目录", #selector(openDataDir), ""))
        menu.addItem(.separator())
        menu.addItem(item("退出 Media Scout", #selector(quit), "q"))
        statusItem.menu = menu
    }

    private func item(_ title: String, _ action: Selector, _ key: String) -> NSMenuItem {
        let i = NSMenuItem(title: title, action: action, keyEquivalent: key)
        i.target = self
        return i
    }

    func menuWillOpen(_ menu: NSMenu) {
        let running = server?.isRunning == true
        statusLine.title = running ? "运行中 · http://localhost:\(port())/" : "服务未运行"
        if #available(macOS 13.0, *) {
            loginItem.state = SMAppService.mainApp.status == .enabled ? .on : .off
        } else {
            loginItem.isHidden = true
        }
    }

    @objc private func openHome() { NSWorkspace.shared.open(url()) }

    @objc private func openSettings() { NSWorkspace.shared.open(url("/settings")) }

    @objc private func openLog() { NSWorkspace.shared.open(logURL) }

    @objc private func openDataDir() {
        try? FileManager.default.createDirectory(at: dataDir, withIntermediateDirectories: true)
        NSWorkspace.shared.open(dataDir)
    }

    @objc private func quit() { NSApp.terminate(nil) }

    @objc private func restartServer() {
        stopServer()
        recentCrashes.removeAll()
        startServer()
    }

    @objc private func toggleLoginItem() {
        guard #available(macOS 13.0, *) else { return }
        do {
            if SMAppService.mainApp.status == .enabled {
                try SMAppService.mainApp.unregister()
            } else {
                try SMAppService.mainApp.register()
            }
        } catch {
            alert("无法更改登录项", "\(error.localizedDescription)\n\n也可以在 系统设置 → 通用 → 登录项 里手动添加 Media Scout。")
        }
    }

    // MARK: 网页服务

    private func serverExecutable() -> URL {
        Bundle.main.resourceURL!.appendingPathComponent("server/FireFly")
    }

    private func startServer() {
        try? FileManager.default.createDirectory(at: logDir, withIntermediateDirectories: true)
        rotateLog()
        if !FileManager.default.fileExists(atPath: logURL.path) {
            FileManager.default.createFile(atPath: logURL.path, contents: nil)
        }

        guard let log = try? FileHandle(forWritingTo: logURL) else {
            alert("无法写入日志", logURL.path)
            return
        }
        log.seekToEndOfFile()

        let process = Process()
        process.executableURL = serverExecutable()
        process.arguments = ["--data-dir", dataDir.path, "--parent-pid", String(ProcessInfo.processInfo.processIdentifier)]
        process.currentDirectoryURL = serverExecutable().deletingLastPathComponent()
        var env = ProcessInfo.processInfo.environment
        env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
        env["DOTNET_NOLOGO"] = "1"
        process.environment = env
        process.standardOutput = log
        process.standardError = log
        process.terminationHandler = { [weak self] p in
            DispatchQueue.main.async { self?.serverExited(p) }
        }

        do {
            try process.run()
            server = process
        } catch {
            alert("Media Scout 服务启动失败", error.localizedDescription)
        }
    }

    private func stopServer() {
        guard let process = server else { return }
        server = nil
        process.terminationHandler = nil
        if process.isRunning {
            process.terminate()  // SIGTERM：ASP.NET Core 会正常收尾（保存任务列表）
            let deadline = Date().addingTimeInterval(5)
            while process.isRunning && Date() < deadline { usleep(100_000) }
            if process.isRunning { kill(process.processIdentifier, SIGKILL) }
        }
    }

    /// 服务意外退出：1 分钟内退出不到 3 次就自动重启，否则提示看日志（多半是端口被占用或配置有误）。
    private func serverExited(_ process: Process) {
        guard !quitting, process === server else { return }
        server = nil
        let now = Date()
        recentCrashes = recentCrashes.filter { now.timeIntervalSince($0) < 60 } + [now]
        if recentCrashes.count < 3 {
            DispatchQueue.main.asyncAfter(deadline: .now() + 2) { [weak self] in self?.startServer() }
            return
        }

        let response = alert(
            "Media Scout 服务无法运行",
            "服务反复退出。常见原因：端口 \(port()) 已被其他程序占用。\n\n最近的日志：\n\(logTail())",
            buttons: ["查看日志", "重试", "好"])
        switch response {
        case .alertFirstButtonReturn: openLog()
        case .alertSecondButtonReturn: restartServer()
        default: break
        }
    }

    /// 等服务能响应后再执行（最多 20 秒）。
    private func whenReady(_ action: @escaping () -> Void, attempt: Int = 0) {
        var request = URLRequest(url: url("/FireFly/host/session"))
        request.timeoutInterval = 1
        URLSession.shared.dataTask(with: request) { _, response, _ in
            DispatchQueue.main.async {
                if (response as? HTTPURLResponse)?.statusCode == 200 {
                    action()
                } else if attempt < 40 {
                    DispatchQueue.main.asyncAfter(deadline: .now() + 0.5) { self.whenReady(action, attempt: attempt + 1) }
                }
            }
        }.resume()
    }

    // MARK: 工具

    /// 端口以服务的设置文件为准（设置页可以改端口，重启服务后生效）。
    private func port() -> Int {
        guard let data = try? Data(contentsOf: dataDir.appendingPathComponent("host.json")),
              let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let port = json["Port"] as? Int, port > 0 else { return defaultPort }
        return port
    }

    private func url(_ path: String = "/") -> URL {
        URL(string: "http://localhost:\(port())\(path)")!
    }

    private func rotateLog() {
        let attributes = try? FileManager.default.attributesOfItem(atPath: logURL.path)
        if let size = attributes?[.size] as? NSNumber, size.intValue > 5 * 1024 * 1024 {
            let old = logDir.appendingPathComponent("server.old.log")
            try? FileManager.default.removeItem(at: old)
            try? FileManager.default.moveItem(at: logURL, to: old)
        }
    }

    private func logTail() -> String {
        guard let text = try? String(contentsOf: logURL, encoding: .utf8) else { return "（没有日志）" }
        return text.split(separator: "\n", omittingEmptySubsequences: false).suffix(8).joined(separator: "\n")
    }

    @discardableResult
    private func alert(_ title: String, _ text: String, buttons: [String] = ["好"]) -> NSApplication.ModalResponse {
        NSApp.activate(ignoringOtherApps: true)
        let alert = NSAlert()
        alert.messageText = title
        alert.informativeText = text
        buttons.forEach { alert.addButton(withTitle: $0) }
        return alert.runModal()
    }
}

let app = NSApplication.shared
let delegate = AppDelegate()
app.delegate = delegate
app.setActivationPolicy(.accessory)
app.run()
