import AppKit
import AVFoundation
import ServiceManagement
import UniformTypeIdentifiers

@MainActor
private final class FlippedView: NSView {
    override var isFlipped: Bool { true }
}

@MainActor
private final class AnimationView: NSView {
    var time = 0.0 {
        didSet { needsDisplay = true }
    }

    override func draw(_ dirtyRect: NSRect) {
        guard let context = NSGraphicsContext.current?.cgContext else { return }
        context.clear(dirtyRect)
        StartupAnimation.draw(in: bounds, time: time, context: context)
    }
}

@MainActor
private final class StarsView: NSView {
    override func draw(_ dirtyRect: NSRect) {
        guard let ctx = NSGraphicsContext.current?.cgContext else { return }
        let t = ProcessInfo.processInfo.systemUptime
        for i in 0..<55 {
            let x = CGFloat((i * 71) % 101) / 101 * bounds.width
            let y = CGFloat((i * 53) % 97) / 97 * bounds.height
            let pulse = CGFloat((sin(t * 1.3 + Double(i)) + 1) / 2)
            ctx.setFillColor(red: 0.65, green: 0.48, blue: 1, alpha: 0.25 + pulse * 0.75)
            ctx.fillEllipse(in: CGRect(x: x, y: y, width: 2 + pulse * 4, height: 2 + pulse * 4))
        }
    }
}

@MainActor
private final class Overlay {
    let processID: pid_t
    let windowID: CGWindowID
    private var started = ProcessInfo.processInfo.systemUptime
    private let artwork: NSPanel
    private let controls: NSPanel
    private let animation: AnimationView
    private var video: StartupVideoView?

    init(processID: pid_t, windowID: CGWindowID, frame: CGRect, videoURL: URL?, isMuted: Bool,
         skipTarget: AnyObject, skip: Selector) {
        self.processID = processID
        self.windowID = windowID
        artwork = Self.makePanel(frame: frame, level: .floating)
        artwork.ignoresMouseEvents = false
        let contentFrame = CGRect(origin: .zero, size: frame.size)
        animation = AnimationView(frame: contentFrame)
        animation.autoresizingMask = [.width, .height]
        if let videoURL {
            let video = StartupVideoView(frame: contentFrame, url: videoURL, isMuted: isMuted)
            video.autoresizingMask = [.width, .height]
            artwork.contentView = video
            self.video = video
        } else {
            artwork.contentView = animation
        }

        let skipFrame = StartupAnimation.skipRect(in: frame)
        controls = Self.makePanel(frame: skipFrame, level: NSWindow.Level(rawValue: NSWindow.Level.floating.rawValue + 1))
        let button = NSButton(title: "跳过", target: skipTarget, action: skip)
        button.bezelStyle = .rounded
        button.refusesFirstResponder = true
        button.setAccessibilityLabel("跳过启动动画")
        button.appearance = NSAppearance(named: .darkAqua)
        button.frame = CGRect(origin: .zero, size: skipFrame.size)
        controls.contentView = button
        controls.alphaValue = 0

        artwork.orderFrontRegardless()
        controls.orderFrontRegardless()
        video?.play()
        _ = update(frame: frame)
    }

    func update(frame: CGRect) -> Bool {
        let now = ProcessInfo.processInfo.systemUptime
        if artwork.frame != frame {
            artwork.setFrame(frame, display: false)
            controls.setFrame(StartupAnimation.skipRect(in: frame), display: false)
        }
        if let video {
            switch video.playbackState(at: now) {
            case .playing:
                controls.alphaValue = 1
                return true
            case .finished:
                return false
            case .failed:
                video.stop()
                self.video = nil
                animation.frame = CGRect(origin: .zero, size: frame.size)
                artwork.contentView = animation
                started = now
            }
        }
        let elapsed = now - started
        guard elapsed < StartupAnimation.duration else { return false }
        animation.time = elapsed
        controls.alphaValue = StartupAnimation.opacity(at: elapsed)
        return true
    }

    func setMuted(_ muted: Bool) { video?.setMuted(muted) }

    func close() {
        video?.stop()
        controls.orderOut(nil)
        artwork.orderOut(nil)
    }

    private static func makePanel(frame: CGRect, level: NSWindow.Level) -> NSPanel {
        let panel = NSPanel(contentRect: frame, styleMask: [.borderless, .nonactivatingPanel],
                            backing: .buffered, defer: false)
        panel.level = level
        panel.backgroundColor = .clear
        panel.isOpaque = false
        panel.hasShadow = false
        panel.hidesOnDeactivate = false
        panel.animationBehavior = .none
        panel.collectionBehavior = [.moveToActiveSpace, .fullScreenAuxiliary, .ignoresCycle]
        return panel
    }
}

@MainActor
private final class Companion: NSObject, NSApplicationDelegate, NSMenuItemValidation {
    private static let mutePreference = "MuteStartupVideo"
    private let bundleID: String
    private var videoURL: URL? { clip("Intro") ?? Bundle.main.url(forResource: "Startup", withExtension: "mp4") }
    private let prefs = UserDefaults.standard
    private var settings: NSWindow?
    private var updateTimer: Timer?
    private var updateBusy = false
    private var notifiedVersion: String?
    private var updateItem: NSMenuItem?
    private var loginSwitch: NSSwitch?
    private var loginSubtitle: NSTextField?
    private var soundSwitch: NSSwitch?
    private var motionSwitch: NSSwitch?
    private var backgroundSwitch: NSSwitch?
    private var alphaSlider: NSSlider?
    private var alphaValueLabel: NSTextField?
    private var introStatusLabel: NSTextField?
    private var bgStatusLabel: NSTextField?
    private var optimizeLoopButton: NSButton?
    private var originalLoopButton: NSButton?
    private var loopBusy = false
    private var loopFallback = false
    private var updateSourceLabel: NSTextField?
    private var feed: URL? { SoftwareUpdate.feed(prefs.string(forKey: "UpdateSource") ?? "") }
    private var appVersion: String { Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String ?? "1.6.1" }

    private var background: NSPanel?
    private var backgroundView: StartupVideoView?
    private var bgWindowID: CGWindowID?
    private var bgEnabled: Bool { prefs.bool(forKey: "DynamicBackground") }
    private var motionAllowed: Bool { prefs.bool(forKey: "AllowIntroMotion") || !workspace.accessibilityDisplayShouldReduceMotion }
    private var opacity: CGFloat { CGFloat(prefs.object(forKey: "BackgroundAlpha") as? Double ?? 18) / 100 }
    private func location(_ name: String) -> URL {
        FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/Application Support/T3BootCompanion", isDirectory: true)
            .appendingPathComponent(name + ".mp4")
    }

    private func clip(_ name: String) -> URL? {
        let url = location(name)
        return FileManager.default.fileExists(atPath: url.path) ? url : nil
    }

    private func choose(_ name: String) {
        guard name != "Loop" || !loopBusy else { return }
        let picker = NSOpenPanel()
        picker.canChooseDirectories = false
        picker.allowedContentTypes = [.mpeg4Movie]
        guard picker.runModal() == .OK, let input = picker.url else { return }
        let url = location(name)
        guard input.standardizedFileURL != url.standardizedFileURL else { return }
        if name == "Loop" { loopBusy = true; syncSettings() }
        Task {
            defer { if name == "Loop" { loopBusy = false; syncSettings() } }
            do {
                try await Task.detached(priority: .userInitiated) {
                    let fm = FileManager.default
                    let dir = url.deletingLastPathComponent()
                    try fm.createDirectory(at: dir, withIntermediateDirectories: true)
                    let temp = dir.appendingPathComponent(".\(name)-\(UUID().uuidString).tmp")
                    defer { try? fm.removeItem(at: temp) }
                    try fm.copyItem(at: input, to: temp)
                    if fm.fileExists(atPath: url.path) { _ = try fm.replaceItemAt(url, withItemAt: temp) }
                    else { try fm.moveItem(at: temp, to: url) }
                    if name == "Loop" { try? fm.removeItem(at: dir.appendingPathComponent("Loop.Light.mp4")) }
                }.value
                if name == "Loop" { loopFallback = false }
                closeBackground()
                syncSettings()
            } catch {
                NSAlert(error: error).runModal()
            }
        }
    }
    private let workspace = NSWorkspace.shared
    private var isMuted: Bool { UserDefaults.standard.bool(forKey: Self.mutePreference) }
    private var statusItem: NSStatusItem?
    private var pending: [pid_t: TimeInterval] = [:]
    private var timer: Timer?
    private var overlay: Overlay?
    private var cachedFrame: CGRect?
    private var nextWindowCheck = 0.0

    init(bundleID: String) {
        self.bundleID = bundleID
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        if let icon = Bundle.main.url(forResource: "StatusIcon", withExtension: "png").flatMap(NSImage.init(contentsOf:)) {
            icon.size = NSSize(width: 16, height: 16)
            icon.isTemplate = false
            icon.accessibilityDescription = "T3 Code 启动伴侣"
            item.button?.image = icon
        } else {
            item.button?.image = NSImage(systemSymbolName: "sparkles", accessibilityDescription: "T3 Code 启动伴侣")
        }
        item.button?.imagePosition = .imageLeft
        item.button?.toolTip = "T3 Code 启动伴侣"

        // Unified menu bar hierarchy matching Windows tray menu
        let menu = NSMenu()
        let config = menu.addItem(withTitle: "设置…", action: #selector(openSettings), keyEquivalent: ",")
        config.target = self
        let preview = NSMenuItem(title: "预览启动动画", action: #selector(previewAnimation), keyEquivalent: "")
        preview.target = self
        menu.addItem(preview)
        let sound = NSMenuItem(title: "播放开屏声音", action: #selector(toggleSound(_:)), keyEquivalent: "")
        sound.target = self
        menu.addItem(sound)
        menu.addItem(.separator())
        let check = menu.addItem(withTitle: "检查软件更新…", action: #selector(checkUpdate), keyEquivalent: "")
        check.target = self
        updateItem = check
        let login = menu.addItem(withTitle: "登录时启动", action: #selector(toggleLoginMenu), keyEquivalent: "")
        login.target = self
        let alias = menu.addItem(withTitle: "创建桌面快捷方式", action: #selector(createDesktopAlias), keyEquivalent: "")
        alias.target = self
        menu.addItem(.separator())
        menu.addItem(withTitle: "退出启动伴侣", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        item.menu = menu
        statusItem = item
        if bgEnabled { scheduleTick() }
        resetUpdateTimer()

        let notifications = workspace.notificationCenter
        notifications.addObserver(self, selector: #selector(didLaunch(_:)),
                                  name: NSWorkspace.didLaunchApplicationNotification, object: nil)
        notifications.addObserver(self, selector: #selector(didTerminate(_:)),
                                  name: NSWorkspace.didTerminateApplicationNotification, object: nil)
        notifications.addObserver(self, selector: #selector(didActivate(_:)),
                                  name: NSWorkspace.didActivateApplicationNotification, object: nil)
        notifications.addObserver(self, selector: #selector(modalContextDidChange(_:)),
                                  name: NSWorkspace.activeSpaceDidChangeNotification, object: nil)
        notifications.addObserver(self, selector: #selector(modalContextDidChange(_:)),
                                  name: NSWorkspace.accessibilityDisplayOptionsDidChangeNotification, object: nil)
    }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        openSettings()
        return true
    }

    private func present(_ title: String, _ description: String) {
        NSApp.activate(ignoringOtherApps: true)
        let dialog = NSAlert()
        dialog.messageText = title
        dialog.informativeText = description
        dialog.runModal()
    }

    @objc private func createDesktopAlias() {
        do {
            let fm = FileManager.default
            let desktop = try fm.url(for: .desktopDirectory, in: .userDomainMask, appropriateFor: nil, create: false)
            let alias = desktop.appendingPathComponent("T3 Code 启动伴侣.alias")
            if !fm.fileExists(atPath: alias.path) {
                let live = Bundle.main.bundleURL
                let bookmark = try live.bookmarkData(options: .suitableForBookmarkFile, includingResourceValuesForKeys: nil, relativeTo: nil)
                try URL.writeBookmarkData(bookmark, to: alias)
            }
            workspace.activateFileViewerSelecting([alias])
        } catch { present("未能创建桌面快捷方式", error.localizedDescription) }
    }

    @objc private func toggleLoginMenu() {
        changeLogin(enabled: SMAppService.mainApp.status != .enabled && SMAppService.mainApp.status != .requiresApproval)
    }

    @objc private func toggleLoginSwitch(_ sender: NSSwitch) { changeLogin(enabled: sender.state == .on) }

    private func syncLogin() {
        switch SMAppService.mainApp.status {
        case .enabled:
            loginSwitch?.state = .on
            loginSubtitle?.stringValue = "随系统静默启动到菜单栏"
        case .requiresApproval:
            loginSwitch?.state = .on
            loginSubtitle?.stringValue = "需在「系统设置 → 登录项与扩展」中允许"
        default:
            loginSwitch?.state = .off
            loginSubtitle?.stringValue = "随系统静默启动到菜单栏"
        }
    }

    private func syncSettings() {
        syncLogin()
        soundSwitch?.state = isMuted ? .off : .on
        motionSwitch?.state = prefs.bool(forKey: "AllowIntroMotion") ? .on : .off
        backgroundSwitch?.state = bgEnabled ? .on : .off
        let pct = Int(round(opacity * 100))
        alphaSlider?.doubleValue = Double(pct)
        alphaValueLabel?.stringValue = "\(pct)%"
        introStatusLabel?.stringValue = clip("Intro") != nil ? "当前：自定义 MP4" : "当前：默认开屏动画"
        bgStatusLabel?.stringValue = loopBusy ? "正在处理循环视频…" : useLightLoop ? "当前：省资源循环视频" : clip("Loop") != nil ? "当前：原始循环视频" : "当前：内置星光背景"
        optimizeLoopButton?.isEnabled = !loopBusy && clip("Loop") != nil
        originalLoopButton?.isEnabled = !loopBusy && validLightLoop
        originalLoopButton?.title = useLightLoop ? "用原片" : "用省资源版"
        let src = (prefs.string(forKey: "UpdateSource") ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        updateSourceLabel?.stringValue = src.isEmpty ? "未配置（已关闭自动检查）" : src
    }

    private func changeLogin(enabled: Bool) {
        defer { syncLogin() }
        do {
            if enabled {
                let appPath = Bundle.main.bundleURL.path
                guard appPath.hasPrefix("/Applications/") ||
                      appPath.hasPrefix(FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Applications").path + "/") else {
                    present("请先将伴侣放到「应用程序」", "从应用程序文件夹启动伴侣后，再开启登录自动启动。")
                    return
                }
                try SMAppService.mainApp.register()
                if SMAppService.mainApp.status == .requiresApproval {
                    present("需要在系统设置中允许", "请打开「通用 → 登录项与扩展」，允许 T3 Code 启动伴侣。")
                    SMAppService.openSystemSettingsLoginItems()
                }
            } else { try SMAppService.mainApp.unregister() }
        } catch { present("未能更改登录启动", error.localizedDescription) }
    }

    private func resetUpdateTimer() {
        updateTimer?.invalidate()
        updateTimer = nil
        guard feed != nil else { return }
        let timer = Timer(timeInterval: 3600, target: self, selector: #selector(pollUpdate), userInfo: nil, repeats: true)
        updateTimer = timer
        RunLoop.main.add(timer, forMode: .common)
        pollUpdate()
    }

    @objc private func configureUpdate() {
        NSApp.activate(ignoringOtherApps: true)
        let dialog = NSAlert()
        dialog.messageText = "软件更新源"
        dialog.informativeText = "输入发布目录的 HTTPS 地址，或已挂载文件夹的绝对路径。留空关闭自动检查。配置后每小时检查新版，安装前会提示确认。"
        let field = NSTextField(string: prefs.string(forKey: "UpdateSource") ?? "")
        field.frame = NSRect(x: 0, y: 0, width: 380, height: 24)
        dialog.accessoryView = field
        dialog.window.initialFirstResponder = field
        dialog.addButton(withTitle: "保存")
        dialog.addButton(withTitle: "取消")
        guard dialog.runModal() == .alertFirstButtonReturn else { return }
        let text = field.stringValue.trimmingCharacters(in: .whitespacesAndNewlines)
        guard text.isEmpty || SoftwareUpdate.feed(text) != nil else {
            present("更新源地址无效", "请用 HTTPS 目录地址，或以 / 开头的本机或 NAS 挂载文件夹路径。")
            return
        }
        prefs.set(text, forKey: "UpdateSource")
        notifiedVersion = nil
        updateItem?.title = "检查软件更新…"
        statusItem?.button?.toolTip = "T3 Code 启动伴侣"
        statusItem?.button?.title = ""
        syncSettings()
        resetUpdateTimer()
    }

    @objc private func pollUpdate() { runUpdateCheck(manual: false) }
    @objc private func checkUpdate() { runUpdateCheck(manual: true) }

    private func runUpdateCheck(manual: Bool) {
        guard !updateBusy else {
            if manual { present("正在检查或安装更新", "请稍候。") }
            return
        }
        guard let source = feed else { if manual { configureUpdate() }; return }
        let live = Bundle.main.bundleURL.resolvingSymlinksInPath()
        let current = appVersion
        guard let id = Bundle.main.bundleIdentifier else { return }
        updateBusy = true
        Task { @MainActor in
            defer { updateBusy = false }
            do {
                guard let entry = try await SoftwareUpdate.check(source, current: current) else {
                    if feed == source {
                        updateItem?.title = "检查软件更新…"
                        statusItem?.button?.title = ""
                        statusItem?.button?.toolTip = "T3 Code 启动伴侣"
                        notifiedVersion = nil
                        if manual { present("当前已是最新版本", "当前版本：\(current)") }
                    }
                    return
                }
                guard feed == source else { return }
                updateItem?.title = "安装更新 \(entry.version)…"
                if !manual {
                    if notifiedVersion != entry.version {
                        notifiedVersion = entry.version
                        statusItem?.button?.toolTip = "发现新版 \(entry.version)；点开菜单可安装"
                        statusItem?.button?.title = "↑"
                    }
                    return
                }
                NSApp.activate(ignoringOtherApps: true)
                let confirmation = NSAlert()
                confirmation.messageText = "更新至 \(entry.version)？"
                confirmation.informativeText = "将校验安装包并重启伴侣。T3 Code、你的动画和设置不会被改动。"
                confirmation.addButton(withTitle: "安装更新")
                confirmation.addButton(withTitle: "稍后")
                guard confirmation.runModal() == .alertFirstButtonReturn else { return }
                let staged = try await SoftwareUpdate.stage(source, item: entry, live: live, bundleID: id)
                var keepBackup = false
                defer { if !keepBackup { SoftwareUpdate.cleanup(staged) } }
                guard feed == source else { return }
                try SoftwareUpdate.swap(staged, live)
                let configuration = NSWorkspace.OpenConfiguration()
                configuration.activates = false
                configuration.createsNewApplicationInstance = true
                do {
                    _ = try await workspace.openApplication(at: live, configuration: configuration)
                    // Explicitly clean up before terminate(), because NSApp.terminate calls exit(0) and skips defer.
                    SoftwareUpdate.cleanup(staged)
                    keepBackup = true
                    NSApp.terminate(nil)
                } catch {
                    do { try SoftwareUpdate.swap(staged, live) }
                    catch {
                        keepBackup = true
                        throw UpdateError("新版未能打开，自动回退也失败。旧版备份仍在应用目录内，设置和动画未被删除。")
                    }
                    throw UpdateError("新版未能打开，已恢复原版本。")
                }
            } catch { if manual { present("未能完成更新", error.localizedDescription) } }
        }
    }

    @objc private func didLaunch(_ notification: Notification) {
        guard let application = application(in: notification),
              application.bundleIdentifier == bundleID,
              motionAllowed else { return }
        pending[application.processIdentifier] = ProcessInfo.processInfo.systemUptime + 25
        scheduleTick()
        tick()
    }

    @objc private func didTerminate(_ notification: Notification) {
        guard let application = application(in: notification) else { return }
        pending.removeValue(forKey: application.processIdentifier)
        if overlay?.processID == application.processIdentifier { dismiss() }
        if application.bundleIdentifier == bundleID { closeBackground() }
        stopTimerIfIdle()
    }

    private func application(in notification: Notification) -> NSRunningApplication? {
        notification.userInfo?[NSWorkspace.applicationUserInfoKey] as? NSRunningApplication
    }

    @objc private func didActivate(_ notification: Notification) {
        nextWindowCheck = 0
        if bgEnabled && workspace.frontmostApplication?.bundleIdentifier == bundleID { scheduleTick() }
        tick()
    }

    @objc private func modalContextDidChange(_ notification: Notification) {
        dismiss()
        closeBackground()
        if !motionAllowed { pending.removeAll() }
        stopTimerIfIdle()
    }

    @objc private func previewAnimation() {
        guard overlay == nil,
              motionAllowed,
              let application = workspace.frontmostApplication,
              application.bundleIdentifier == bundleID else { return }
        pending[application.processIdentifier] = ProcessInfo.processInfo.systemUptime + 1
        nextWindowCheck = 0
        scheduleTick()
        tick()
    }

    func validateMenuItem(_ menuItem: NSMenuItem) -> Bool {
        if menuItem.action == #selector(toggleLoginMenu) {
            let status = SMAppService.mainApp.status
            menuItem.state = status == .enabled ? .on : status == .requiresApproval ? .mixed : .off
            return true
        }
        if menuItem.action == #selector(checkUpdate) || menuItem.action == #selector(createDesktopAlias) ||
           menuItem.action == #selector(openSettings) || menuItem.action == #selector(NSApplication.terminate(_:)) { return true }
        if menuItem.action == #selector(toggleSound(_:)) {
            menuItem.state = isMuted ? .off : .on
            return true
        }
        return workspace.frontmostApplication?.bundleIdentifier == bundleID
            && motionAllowed
            && overlay == nil
    }

    @objc private func toggleSound(_ item: NSMenuItem) {
        let muted = !isMuted
        UserDefaults.standard.set(muted, forKey: Self.mutePreference)
        item.state = muted ? .off : .on
        soundSwitch?.state = muted ? .off : .on
        overlay?.setMuted(muted)
    }

    private func scheduleTick() {
        guard timer == nil else { return }
        let timer = Timer(timeInterval: 1.0 / 60.0, target: self, selector: #selector(tick),
                          userInfo: nil, repeats: true)
        RunLoop.main.add(timer, forMode: .common)
        self.timer = timer
    }

    private func stopTimerIfIdle() {
        guard pending.isEmpty && overlay == nil && !(bgEnabled && workspace.frontmostApplication?.bundleIdentifier == bundleID) else { return }
        timer?.invalidate()
        timer = nil
    }

    @objc private func tick() {
        defer { stopTimerIfIdle() }
        let now = ProcessInfo.processInfo.systemUptime
        guard !pending.isEmpty || overlay != nil || bgEnabled else { return }
        if !motionAllowed && (overlay != nil || !pending.isEmpty) {
            pending.removeAll()
            dismiss()
        }
        pending = pending.filter { $0.value > now }
        let foreground = workspace.frontmostApplication
        if foreground?.bundleIdentifier != bundleID { closeBackground() }
        if let overlay, foreground?.processIdentifier != overlay.processID {
            dismiss()
        }

        if now >= nextWindowCheck {
            nextWindowCheck = now + 0.05
            if let foreground, foreground.bundleIdentifier == bundleID,
               overlay != nil || pending[foreground.processIdentifier] != nil || bgEnabled {
                updateWindow(for: foreground.processIdentifier)
            }
        }
        if let overlay, let cachedFrame, !overlay.update(frame: cachedFrame) { dismiss() }
    }

    private func updateWindow(for pid: pid_t) {
        guard let window = Self.visibleWindow(for: pid) else {
            dismiss()
            closeBackground()
            return
        }
        if let overlay {
            if overlay.windowID != window.id { dismiss() }
            else { cachedFrame = window.frame }
            return
        }
        guard pending.removeValue(forKey: pid) != nil, motionAllowed else {
            updateBackground(window.id, window.frame)
            return
        }
        closeBackground()
        cachedFrame = window.frame
        overlay = Overlay(processID: pid, windowID: window.id, frame: window.frame,
                          videoURL: videoURL, isMuted: isMuted,
                          skipTarget: self, skip: #selector(dismiss))
    }

    @objc private func dismiss() {
        overlay?.close()
        overlay = nil
        cachedFrame = nil
        stopTimerIfIdle()
    }

    @objc private func openSettings() {
        if let settings {
            NSApp.activate(ignoringOtherApps: true)
            syncSettings()
            settings.makeKeyAndOrderFront(nil)
            return
        }
        let window = NSWindow(contentRect: CGRect(x: 0, y: 0, width: 520, height: 600),
                              styleMask: [.titled, .closable, .miniaturizable],
                              backing: .buffered, defer: false)
        window.title = "T3 Code 启动伴侣 · 设置"
        window.titlebarAppearsTransparent = false
        window.isReleasedWhenClosed = false
        window.backgroundColor = .windowBackgroundColor

        let scroll = NSScrollView()
        scroll.hasVerticalScroller = true
        scroll.drawsBackground = false
        scroll.autohidesScrollers = true

        let doc = FlippedView()
        doc.translatesAutoresizingMaskIntoConstraints = false
        let root = NSStackView()
        root.orientation = .vertical
        root.alignment = .leading
        root.spacing = 14
        root.translatesAutoresizingMaskIntoConstraints = false
        doc.addSubview(root)
        NSLayoutConstraint.activate([
            root.topAnchor.constraint(equalTo: doc.topAnchor, constant: 18),
            root.leadingAnchor.constraint(equalTo: doc.leadingAnchor, constant: 20),
            root.trailingAnchor.constraint(equalTo: doc.trailingAnchor, constant: -20),
            root.bottomAnchor.constraint(equalTo: doc.bottomAnchor, constant: -20)
        ])

        func makeCard() -> (NSBox, NSStackView) {
            let box = NSBox()
            box.boxType = .custom
            box.cornerRadius = 10
            box.borderWidth = 0.5
            box.borderColor = .separatorColor
            box.fillColor = .controlBackgroundColor
            box.contentViewMargins = .zero
            box.translatesAutoresizingMaskIntoConstraints = false
            let stack = NSStackView()
            stack.orientation = .vertical
            stack.alignment = .leading
            stack.spacing = 0
            stack.translatesAutoresizingMaskIntoConstraints = false
            box.contentView = stack
            return (box, stack)
        }

        func addSection(_ title: String) -> NSStackView {
            let sectionStack = NSStackView()
            sectionStack.orientation = .vertical
            sectionStack.alignment = .leading
            sectionStack.spacing = 6
            sectionStack.translatesAutoresizingMaskIntoConstraints = false
            let heading = NSTextField(labelWithString: title)
            heading.font = .systemFont(ofSize: 12, weight: .semibold)
            heading.textColor = .secondaryLabelColor
            let headingWrap = NSStackView(views: [heading])
            headingWrap.edgeInsets = NSEdgeInsets(top: 0, left: 6, bottom: 0, right: 0)
            let (box, card) = makeCard()
            sectionStack.addArrangedSubview(headingWrap)
            sectionStack.addArrangedSubview(box)
            box.widthAnchor.constraint(equalTo: sectionStack.widthAnchor).isActive = true
            root.addArrangedSubview(sectionStack)
            sectionStack.widthAnchor.constraint(equalTo: root.widthAnchor).isActive = true
            return card
        }

        func addDivider(to card: NSStackView) {
            let sep = NSBox()
            sep.boxType = .separator
            sep.translatesAutoresizingMaskIntoConstraints = false
            let wrap = NSView()
            wrap.translatesAutoresizingMaskIntoConstraints = false
            wrap.addSubview(sep)
            NSLayoutConstraint.activate([
                sep.leadingAnchor.constraint(equalTo: wrap.leadingAnchor, constant: 14),
                sep.trailingAnchor.constraint(equalTo: wrap.trailingAnchor, constant: -14),
                sep.topAnchor.constraint(equalTo: wrap.topAnchor),
                sep.bottomAnchor.constraint(equalTo: wrap.bottomAnchor),
                wrap.heightAnchor.constraint(equalToConstant: 1)
            ])
            card.addArrangedSubview(wrap)
            wrap.widthAnchor.constraint(equalTo: card.widthAnchor).isActive = true
        }

        @discardableResult
        func addRow(to card: NSStackView, title: String, subtitle: String? = nil, trailing: NSView) -> NSTextField? {
            let row = NSView()
            row.translatesAutoresizingMaskIntoConstraints = false
            let textStack = NSStackView()
            textStack.orientation = .vertical
            textStack.alignment = .leading
            textStack.spacing = 2
            textStack.translatesAutoresizingMaskIntoConstraints = false
            let titleField = NSTextField(labelWithString: title)
            titleField.font = .systemFont(ofSize: 13)
            titleField.textColor = .labelColor
            textStack.addArrangedSubview(titleField)
            var subField: NSTextField?
            if let subtitle {
                let sub = NSTextField(wrappingLabelWithString: subtitle)
                sub.font = .systemFont(ofSize: 11)
                sub.textColor = .secondaryLabelColor
                sub.lineBreakMode = .byTruncatingMiddle
                textStack.addArrangedSubview(sub)
                subField = sub
            }
            trailing.translatesAutoresizingMaskIntoConstraints = false
            trailing.setContentHuggingPriority(.required, for: .horizontal)
            trailing.setContentCompressionResistancePriority(.required, for: .horizontal)
            row.addSubview(textStack)
            row.addSubview(trailing)
            NSLayoutConstraint.activate([
                textStack.leadingAnchor.constraint(equalTo: row.leadingAnchor, constant: 14),
                textStack.topAnchor.constraint(equalTo: row.topAnchor, constant: 10),
                textStack.bottomAnchor.constraint(equalTo: row.bottomAnchor, constant: -10),
                textStack.trailingAnchor.constraint(lessThanOrEqualTo: trailing.leadingAnchor, constant: -12),
                trailing.trailingAnchor.constraint(equalTo: row.trailingAnchor, constant: -14),
                trailing.centerYAnchor.constraint(equalTo: row.centerYAnchor)
            ])
            card.addArrangedSubview(row)
            row.widthAnchor.constraint(equalTo: card.widthAnchor).isActive = true
            return subField
        }

        func makeSwitch(_ action: Selector) -> NSSwitch {
            let sw = NSSwitch()
            sw.controlSize = .small
            sw.target = self
            sw.action = action
            return sw
        }

        func makeButton(_ title: String, _ action: Selector, primary: Bool = false) -> NSButton {
            let btn = NSButton(title: title, target: self, action: action)
            btn.bezelStyle = .rounded
            btn.controlSize = .regular
            if primary { btn.keyEquivalent = "\r" }
            return btn
        }

        // Header card
        let (headerBox, headerCard) = makeCard()
        let headerRow = NSView()
        headerRow.translatesAutoresizingMaskIntoConstraints = false
        let iconView = NSImageView(image: NSApp.applicationIconImage)
        iconView.translatesAutoresizingMaskIntoConstraints = false
        iconView.imageScaling = .scaleProportionallyUpOrDown
        let headText = NSStackView()
        headText.orientation = .vertical
        headText.alignment = .leading
        headText.spacing = 2
        headText.translatesAutoresizingMaskIntoConstraints = false
        let headTitle = NSTextField(labelWithString: "T3 Code 启动伴侣")
        headTitle.font = .systemFont(ofSize: 16, weight: .semibold)
        let headSub = NSTextField(labelWithString: "独立伴侣，不修改 T3 Code 本体")
        headSub.font = .systemFont(ofSize: 11.5)
        headSub.textColor = .secondaryLabelColor
        headText.addArrangedSubview(headTitle)
        headText.addArrangedSubview(headSub)
        let verPill = NSBox()
        verPill.boxType = .custom
        verPill.cornerRadius = 9
        verPill.borderWidth = 0
        verPill.fillColor = .quaternaryLabelColor
        verPill.contentViewMargins = NSSize(width: 8, height: 2)
        verPill.translatesAutoresizingMaskIntoConstraints = false
        let verLabel = NSTextField(labelWithString: "v" + appVersion)
        verLabel.font = .systemFont(ofSize: 11, weight: .medium)
        verLabel.textColor = .secondaryLabelColor
        verPill.contentView = verLabel
        headerRow.addSubview(iconView)
        headerRow.addSubview(headText)
        headerRow.addSubview(verPill)
        NSLayoutConstraint.activate([
            iconView.leadingAnchor.constraint(equalTo: headerRow.leadingAnchor, constant: 14),
            iconView.topAnchor.constraint(equalTo: headerRow.topAnchor, constant: 12),
            iconView.bottomAnchor.constraint(equalTo: headerRow.bottomAnchor, constant: -12),
            iconView.widthAnchor.constraint(equalToConstant: 40),
            iconView.heightAnchor.constraint(equalToConstant: 40),
            headText.leadingAnchor.constraint(equalTo: iconView.trailingAnchor, constant: 12),
            headText.centerYAnchor.constraint(equalTo: headerRow.centerYAnchor),
            verPill.trailingAnchor.constraint(equalTo: headerRow.trailingAnchor, constant: -14),
            verPill.centerYAnchor.constraint(equalTo: headerRow.centerYAnchor)
        ])
        headerCard.addArrangedSubview(headerRow)
        headerRow.widthAnchor.constraint(equalTo: headerCard.widthAnchor).isActive = true
        root.addArrangedSubview(headerBox)
        headerBox.widthAnchor.constraint(equalTo: root.widthAnchor).isActive = true

        // Section 1: Startup Animation
        let introCard = addSection("启动动画")
        let introBtns = NSStackView(views: [
            makeButton("选择 MP4…", #selector(chooseIntro)),
            makeButton("恢复默认", #selector(resetIntro))
        ])
        introBtns.spacing = 6
        introStatusLabel = addRow(to: introCard, title: "开屏素材", subtitle: "", trailing: introBtns)
        addDivider(to: introCard)
        let sSwitch = makeSwitch(#selector(changeSound(_:)))
        soundSwitch = sSwitch
        addRow(to: introCard, title: "播放开屏声音", subtitle: "播放开屏视频时保留原声", trailing: sSwitch)
        addDivider(to: introCard)
        let mSwitch = makeSwitch(#selector(changeMotion(_:)))
        motionSwitch = mSwitch
        addRow(to: introCard, title: "无视系统减少动态效果", subtitle: "开启辅助功能「减少动态效果」时仍在 T3 播放", trailing: mSwitch)

        // Section 2: Dynamic Background
        let bgCard = addSection("动态背景")
        let bSwitch = makeSwitch(#selector(changeBackground(_:)))
        backgroundSwitch = bSwitch
        addRow(to: bgCard, title: "在 T3 窗口上显示动态背景", subtitle: "静音悬浮且不拦截点击，切回 T3 即可查看", trailing: bSwitch)
        addDivider(to: bgCard)
        let bgBtns = NSStackView(views: [
            makeButton("选择 MP4…", #selector(chooseLoop)),
            makeButton("恢复内置", #selector(resetLoop))
        ])
        bgBtns.spacing = 6
        bgStatusLabel = addRow(to: bgCard, title: "背景素材", subtitle: "", trailing: bgBtns)
        addDivider(to: bgCard)
        let optimize = makeButton("生成省资源版", #selector(optimizeLoop), primary: true)
        let swap = makeButton("用原片", #selector(switchLoop))
        optimizeLoopButton = optimize
        originalLoopButton = swap
        let loopButtons = NSStackView(views: [optimize, swap])
        loopButtons.spacing = 6
        addRow(to: bgCard, title: "循环播放优化", subtitle: "最多 720p / 24 帧，保留原片，不影响开屏", trailing: loopButtons)
        addDivider(to: bgCard)
        let slider = NSSlider(value: Double(opacity * 100), minValue: 5, maxValue: 45, target: self, action: #selector(changeAlpha(_:)))
        slider.setAccessibilityLabel("背景不透明度")
        slider.widthAnchor.constraint(equalToConstant: 140).isActive = true
        let pctLabel = NSTextField(labelWithString: "\(Int(round(opacity * 100)))%")
        pctLabel.font = .monospacedDigitSystemFont(ofSize: 12, weight: .regular)
        pctLabel.textColor = .secondaryLabelColor
        pctLabel.alignment = .right
        pctLabel.widthAnchor.constraint(equalToConstant: 36).isActive = true
        alphaSlider = slider
        alphaValueLabel = pctLabel
        let alphaGroup = NSStackView(views: [slider, pctLabel])
        alphaGroup.spacing = 8
        addRow(to: bgCard, title: "背景不透明度", subtitle: "控制动态背景叠加在 T3 上的显色强度", trailing: alphaGroup)

        // Section 3: General & Updates
        let genCard = addSection("通用与更新")
        let lSwitch = makeSwitch(#selector(toggleLoginSwitch(_:)))
        loginSwitch = lSwitch
        loginSubtitle = addRow(to: genCard, title: "登录 macOS 时自动启动", subtitle: "随系统静默启动到菜单栏", trailing: lSwitch)
        addDivider(to: genCard)
        let updateBtns = NSStackView(views: [
            makeButton("配置…", #selector(configureUpdate)),
            makeButton("检查更新", #selector(checkUpdate), primary: true)
        ])
        updateBtns.spacing = 6
        updateSourceLabel = addRow(to: genCard, title: "软件更新源", subtitle: "", trailing: updateBtns)
        addDivider(to: genCard)
        addRow(to: genCard, title: "桌面快捷方式", subtitle: "在桌面创建伴侣替身，方便快速打开设置", trailing: makeButton("创建替身", #selector(createDesktopAlias)))

        scroll.documentView = doc
        doc.widthAnchor.constraint(equalTo: scroll.contentView.widthAnchor).isActive = true
        window.contentView = scroll
        syncSettings()
        settings = window
        window.center()
        NSApp.activate(ignoringOtherApps: true)
        window.makeKeyAndOrderFront(nil)
    }

    @objc private func chooseIntro() { choose("Intro") }
    @objc private func chooseLoop() { choose("Loop") }
    @objc private func resetIntro() { reset("Intro") }
    @objc private func resetLoop() {
        guard !loopBusy else { return }
        try? FileManager.default.removeItem(at: location("Loop.Light"))
        loopFallback = false
        reset("Loop")
    }

    private var validLightLoop: Bool {
        guard let source = clip("Loop"), let light = clip("Loop.Light"),
              let original = try? source.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate,
              let generated = try? light.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate else { return false }
        return generated >= original
    }
    private var useLightLoop: Bool { validLightLoop && !loopFallback && !prefs.bool(forKey: "UseOriginalLoop") }

    @objc private func switchLoop() {
        guard !loopBusy, validLightLoop else { return }
        prefs.set(useLightLoop, forKey: "UseOriginalLoop")
        loopFallback = false
        closeBackground()
        syncSettings()
        scheduleTick()
    }

    @objc private func optimizeLoop() {
        guard !loopBusy, let source = clip("Loop") else { return }
        let light = location("Loop.Light")
        let temp = light.deletingLastPathComponent().appendingPathComponent(".light-" + UUID().uuidString + ".mp4")
        loopBusy = true
        syncSettings()
        Task {
            defer { loopBusy = false; syncSettings(); try? FileManager.default.removeItem(at: temp) }
            do {
                let identityKeys: Set<URLResourceKey> = [.contentModificationDateKey, .fileSizeKey]
                let before = try source.resourceValues(forKeys: identityKeys)
                let asset = AVURLAsset(url: source)
                guard let track = try await asset.loadTracks(withMediaType: .video).first,
                      let export = AVAssetExportSession(asset: asset, presetName: AVAssetExportPreset1280x720),
                      export.supportedFileTypes.contains(.mp4) else {
                    throw NSError(domain: "T3Loop", code: 1, userInfo: [NSLocalizedDescriptionKey: "当前视频无法生成省资源副本。"])
                }
                let rate = try await track.load(.nominalFrameRate)
                _ = try await asset.load(.duration, .tracks)
                let composition = AVMutableVideoComposition(propertiesOf: asset)
                let cap = CMTime(value: 1, timescale: 24)
                if rate > 24 || !composition.frameDuration.isNumeric || CMTimeCompare(composition.frameDuration, cap) < 0 {
                    composition.frameDuration = cap
                }
                export.videoComposition = composition
                export.outputURL = temp
                export.outputFileType = .mp4
                await export.export()
                guard export.status == .completed else {
                    throw export.error ?? NSError(domain: "T3Loop", code: 2, userInfo: [NSLocalizedDescriptionKey: "视频转码失败，原片没有改变。"])
                }
                let result = AVURLAsset(url: temp)
                guard let encoded = try await result.loadTracks(withMediaType: .video).first else {
                    throw NSError(domain: "T3Loop", code: 3, userInfo: [NSLocalizedDescriptionKey: "转换结果没有视频轨。"])
                }
                let dimensions = try await encoded.load(.naturalSize)
                let encodedRate = try await encoded.load(.nominalFrameRate)
                guard max(dimensions.width, dimensions.height) <= 1280,
                      min(dimensions.width, dimensions.height) <= 720,
                      encodedRate <= 24.1 else {
                    throw NSError(domain: "T3Loop", code: 4, userInfo: [NSLocalizedDescriptionKey: "转换结果超出省资源规格，原片没有改变。"])
                }
                let after = try URL(fileURLWithPath: source.path).resourceValues(forKeys: identityKeys)
                guard before.contentModificationDate == after.contentModificationDate, before.fileSize == after.fileSize else {
                    throw NSError(domain: "T3Loop", code: 5, userInfo: [NSLocalizedDescriptionKey: "转换期间原片有变化，请重试。"])
                }
                let fm = FileManager.default
                closeBackground()
                if fm.fileExists(atPath: light.path) { _ = try fm.replaceItemAt(light, withItemAt: temp) }
                else { try fm.moveItem(at: temp, to: light) }
                prefs.set(false, forKey: "UseOriginalLoop")
                loopFallback = false
                scheduleTick()
            } catch { NSAlert(error: error).runModal() }
        }
    }
    private func reset(_ name: String) {
        guard let url = clip(name) else { return }
        do { try FileManager.default.removeItem(at: url); closeBackground(); syncSettings() }
        catch { NSAlert(error: error).runModal() }
    }
    @objc private func changeSound(_ sender: NSSwitch) {
        prefs.set(sender.state != .on, forKey: Self.mutePreference)
        overlay?.setMuted(isMuted)
    }
    @objc private func changeMotion(_ sender: NSSwitch) {
        prefs.set(sender.state == .on, forKey: "AllowIntroMotion")
    }
    @objc private func changeBackground(_ sender: NSSwitch) {
        prefs.set(sender.state == .on, forKey: "DynamicBackground")
        if bgEnabled { scheduleTick() } else { closeBackground(); stopTimerIfIdle() }
    }
    @objc private func changeAlpha(_ sender: NSSlider) {
        let value = round(sender.doubleValue)
        prefs.set(value, forKey: "BackgroundAlpha")
        alphaValueLabel?.stringValue = "\(Int(value))%"
        background?.alphaValue = opacity
    }

    private func closeBackground() {
        backgroundView?.stop()
        backgroundView = nil
        background?.contentView = nil
        background?.orderOut(nil)
        background = nil
        bgWindowID = nil
    }

    private func updateBackground(_ id: CGWindowID, _ frame: CGRect) {
        guard bgEnabled else { closeBackground(); return }
        if bgWindowID != id { closeBackground() }
        let rect = CGRect(origin: .zero, size: frame.size)
        if let background {
            if background.frame != frame { background.setFrame(frame, display: false) }
            (background.contentView as? StarsView)?.needsDisplay = true
            if let player = backgroundView, case .failed = player.playbackState(at: ProcessInfo.processInfo.systemUptime) {
                player.stop()
                backgroundView = nil
                if useLightLoop, let original = clip("Loop") {
                    loopFallback = true
                    syncSettings()
                    let fallback = StartupVideoView(frame: rect, url: original, isMuted: true, loops: true)
                    fallback.autoresizingMask = [.width, .height]
                    background.contentView = fallback
                    backgroundView = fallback
                    fallback.play()
                } else { background.contentView = StarsView(frame: rect) }
            }
            return
        }
        let panel = NSPanel(contentRect: frame, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        panel.level = .floating
        panel.ignoresMouseEvents = true
        panel.hasShadow = false
        panel.hidesOnDeactivate = false
        panel.backgroundColor = .clear
        panel.isOpaque = false
        panel.alphaValue = opacity
        panel.collectionBehavior = [.moveToActiveSpace, .fullScreenAuxiliary, .ignoresCycle]
        if let url = (useLightLoop ? clip("Loop.Light") : nil) ?? clip("Loop") {
            let player = StartupVideoView(frame: rect, url: url, isMuted: true, loops: true)
            player.autoresizingMask = [.width, .height]
            panel.contentView = player
            backgroundView = player
        } else { panel.contentView = StarsView(frame: rect) }
        background = panel
        bgWindowID = id
        panel.orderFrontRegardless()
        backgroundView?.play()
    }

    private static func visibleWindow(for pid: pid_t) -> (id: CGWindowID, frame: CGRect)? {
        guard let windows = CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements],
                                                       kCGNullWindowID) as? [[String: Any]],
              let primaryScreen = NSScreen.screens.first else { return nil }
        for window in windows {
            guard (window[kCGWindowOwnerPID as String] as? NSNumber)?.int32Value == pid,
                  (window[kCGWindowLayer as String] as? NSNumber)?.intValue == 0,
                  let id = (window[kCGWindowNumber as String] as? NSNumber)?.uint32Value,
                  let bounds = window[kCGWindowBounds as String] as? [String: Any],
                  let frame = CGRect(dictionaryRepresentation: bounds as CFDictionary),
                  frame.width >= 160, frame.height >= 120 else { continue }
            return (id, CGRect(x: frame.minX, y: primaryScreen.frame.maxY - frame.maxY,
                               width: frame.width, height: frame.height))
        }
        return nil
    }
}

@main
struct StartupCompanion {
    @MainActor
    static func main() {
        let args = Array(CommandLine.arguments.dropFirst())
        let bundleID: String
        switch args.count {
        case 0:
            bundleID = "com.t3tools.t3code"
        case 2 where args[0] == "--bundle-id" && !args[1].isEmpty:
            bundleID = args[1]
        default:
            fputs("Usage: T3BootCompanion [--bundle-id <bundle-id>]\n", stderr)
            exit(64)
        }
        let app = NSApplication.shared
        app.setActivationPolicy(.accessory)
        let companion = Companion(bundleID: bundleID)
        app.delegate = companion
        withExtendedLifetime(companion) { app.run() }
    }
}
