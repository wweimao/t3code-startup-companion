import AppKit
import ServiceManagement
import UniformTypeIdentifiers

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
    private var loginButton: NSButton?
    private var feed: URL? { SoftwareUpdate.feed(prefs.string(forKey: "UpdateSource") ?? "") }
    private var appVersion: String { Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String ?? "1.5.0" }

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
        let picker = NSOpenPanel()
        picker.canChooseDirectories = false
        picker.allowedContentTypes = [.mpeg4Movie]
        guard picker.runModal() == .OK, let input = picker.url else { return }
        let url = location(name)
        guard input.standardizedFileURL != url.standardizedFileURL else { return }
        do {
            try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
            try Data(contentsOf: input, options: .mappedIfSafe).write(to: url, options: .atomic)
            closeBackground()
        } catch { NSAlert(error: error).runModal() }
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
        let menu = NSMenu()
        let config = menu.addItem(withTitle: "设置…", action: #selector(openSettings), keyEquivalent: ",")
        config.target = self
        let preview = NSMenuItem(title: "在 T3 Code 窗口预览", action: #selector(previewAnimation), keyEquivalent: "")
        preview.target = self
        menu.addItem(preview)
        do {
            let sound = NSMenuItem(title: "播放动画声音", action: #selector(toggleSound(_:)), keyEquivalent: "")
            sound.target = self
            menu.addItem(sound)
        }
        menu.addItem(.separator())
        let check = menu.addItem(withTitle: "检查程序更新…", action: #selector(checkUpdate), keyEquivalent: "")
        check.target = self
        updateItem = check
        let alias = menu.addItem(withTitle: "创建桌面快捷方式", action: #selector(createDesktopAlias), keyEquivalent: "")
        alias.target = self
        let login = menu.addItem(withTitle: "登录时启动", action: #selector(toggleLoginMenu), keyEquivalent: "")
        login.target = self
        menu.addItem(.separator())
        menu.addItem(withTitle: "退出启动动画伴侣", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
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

    @objc private func toggleLoginButton(_ sender: NSButton) { changeLogin(enabled: sender.state == .on) }

    private func syncLogin() {
        switch SMAppService.mainApp.status {
        case .enabled: loginButton?.state = .on
        case .requiresApproval: loginButton?.state = .mixed
        default: loginButton?.state = .off
        }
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
        dialog.messageText = "程序更新源"
        dialog.informativeText = "输入发布目录的 HTTPS 地址，或输入已挂载文件夹的绝对路径。留空关闭自动检查。配置后，每小时检查是否有新版；安装前会提示确认。"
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
        updateItem?.title = "检查程序更新…"
        statusItem?.button?.toolTip = "T3 Code 启动伴侣"
        statusItem?.button?.title = ""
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
                        updateItem?.title = "检查程序更新…"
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
            syncLogin()
            settings.makeKeyAndOrderFront(nil)
            return
        }
        let window = NSWindow(contentRect: CGRect(x: 0, y: 0, width: 540, height: 565), styleMask: [.titled, .closable], backing: .buffered, defer: false)
        window.title = "T3 Code 启动伴侣 · 设置"
        window.isReleasedWhenClosed = false
        let shell = NSView()
        let stack = NSStackView()
        stack.orientation = .vertical
        stack.alignment = .leading
        stack.spacing = 12
        stack.translatesAutoresizingMaskIntoConstraints = false
        shell.addSubview(stack)
        NSLayoutConstraint.activate([
            stack.leadingAnchor.constraint(equalTo: shell.leadingAnchor, constant: 24),
            stack.topAnchor.constraint(equalTo: shell.topAnchor, constant: 24)
        ])
        func label(_ text: String, size: CGFloat = 13) {
            let field = NSTextField(labelWithString: text)
            field.font = .systemFont(ofSize: size, weight: size > 13 ? .semibold : .regular)
            stack.addArrangedSubview(field)
        }
        func toggle(_ text: String, _ checked: Bool, _ action: Selector) {
            let button = NSButton(checkboxWithTitle: text, target: self, action: action)
            button.state = checked ? .on : .off
            stack.addArrangedSubview(button)
        }
        func row(_ buttons: [NSButton]) { stack.addArrangedSubview(NSStackView(views: buttons)) }
        label("T3 Code 启动伴侣", size: 23)
        label("开屏动画", size: 16)
        row([NSButton(title: "选择开屏 MP4…", target: self, action: #selector(chooseIntro)),
             NSButton(title: "恢复默认开屏", target: self, action: #selector(resetIntro))])
        toggle("播放开屏声音", !isMuted, #selector(changeSound(_:)))
        toggle("开启「减少动态效果」时，仍在 T3 播放", prefs.bool(forKey: "AllowIntroMotion"), #selector(changeMotion(_:)))
        label("动态背景", size: 16)
        toggle("在 T3 前台窗口上显示静音背景", bgEnabled, #selector(changeBackground(_:)))
        row([NSButton(title: "选择循环 MP4…", target: self, action: #selector(chooseLoop)),
             NSButton(title: "恢复内置星光", target: self, action: #selector(resetLoop))])
        let slider = NSSlider(value: Double(opacity * 100), minValue: 5, maxValue: 45, target: self, action: #selector(changeAlpha(_:)))
        slider.setAccessibilityLabel("背景不透明度")
        slider.widthAnchor.constraint(equalToConstant: 200).isActive = true
        stack.addArrangedSubview(NSStackView(views: [NSTextField(labelWithString:"背景不透明度"), slider]))
        label("切回 T3 查看效果。开屏预览在菜单栏 ✦ 菜单里。")
        label("系统集成与程序更新", size: 16)
        let login = NSButton(checkboxWithTitle: "登录 macOS 时启动伴侣", target: self, action: #selector(toggleLoginButton(_:)))
        login.allowsMixedState = true
        loginButton = login
        syncLogin()
        stack.addArrangedSubview(login)
        row([NSButton(title: "创建桌面快捷方式", target: self, action: #selector(createDesktopAlias)),
             NSButton(title: "检查程序更新…", target: self, action: #selector(checkUpdate)),
             NSButton(title: "更新源…", target: self, action: #selector(configureUpdate))])
        label("版本 " + appVersion)
        window.contentView = shell
        settings = window
        window.center()
        NSApp.activate(ignoringOtherApps: true)
        window.makeKeyAndOrderFront(nil)
    }

    @objc private func chooseIntro() { choose("Intro") }
    @objc private func chooseLoop() { choose("Loop") }
    @objc private func resetIntro() { reset("Intro") }
    @objc private func resetLoop() { reset("Loop") }
    private func reset(_ name: String) {
        guard let url = clip(name) else { return }
        do { try FileManager.default.removeItem(at: url); closeBackground() }
        catch { NSAlert(error: error).runModal() }
    }
    @objc private func changeSound(_ sender: NSButton) {
        prefs.set(sender.state != .on, forKey: Self.mutePreference)
        overlay?.setMuted(isMuted)
    }
    @objc private func changeMotion(_ sender: NSButton) {
        prefs.set(sender.state == .on, forKey: "AllowIntroMotion")
    }
    @objc private func changeBackground(_ sender: NSButton) {
        prefs.set(sender.state == .on, forKey: "DynamicBackground")
        if bgEnabled { scheduleTick() } else { closeBackground(); stopTimerIfIdle() }
    }
    @objc private func changeAlpha(_ sender: NSSlider) {
        prefs.set(sender.doubleValue, forKey: "BackgroundAlpha")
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
                background.contentView = StarsView(frame: rect)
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
        if let url = clip("Loop") {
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
