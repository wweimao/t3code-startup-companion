import AppKit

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
        artwork.ignoresMouseEvents = true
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
    private let videoURL = Bundle.main.url(forResource: "Startup", withExtension: "mp4")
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
        let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        item.button?.image = NSImage(systemSymbolName: "sparkles", accessibilityDescription: "T3 Code 启动动画")
        let menu = NSMenu()
        let preview = NSMenuItem(title: "在 T3 Code 窗口预览", action: #selector(previewAnimation), keyEquivalent: "")
        preview.target = self
        menu.addItem(preview)
        if videoURL != nil {
            let sound = NSMenuItem(title: "播放动画声音", action: #selector(toggleSound(_:)), keyEquivalent: "")
            sound.target = self
            menu.addItem(sound)
        }
        menu.addItem(.separator())
        menu.addItem(withTitle: "退出启动动画伴侣", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        item.menu = menu
        statusItem = item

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

    @objc private func didLaunch(_ notification: Notification) {
        guard let application = application(in: notification),
              application.bundleIdentifier == bundleID,
              !workspace.accessibilityDisplayShouldReduceMotion else { return }
        pending[application.processIdentifier] = ProcessInfo.processInfo.systemUptime + 25
        scheduleTick()
        tick()
    }

    @objc private func didTerminate(_ notification: Notification) {
        guard let application = application(in: notification) else { return }
        pending.removeValue(forKey: application.processIdentifier)
        if overlay?.processID == application.processIdentifier { dismiss() }
        stopTimerIfIdle()
    }

    private func application(in notification: Notification) -> NSRunningApplication? {
        notification.userInfo?[NSWorkspace.applicationUserInfoKey] as? NSRunningApplication
    }

    @objc private func didActivate(_ notification: Notification) {
        nextWindowCheck = 0
        tick()
    }

    @objc private func modalContextDidChange(_ notification: Notification) {
        dismiss()
        if workspace.accessibilityDisplayShouldReduceMotion { pending.removeAll() }
        stopTimerIfIdle()
    }

    @objc private func previewAnimation() {
        guard overlay == nil,
              !workspace.accessibilityDisplayShouldReduceMotion,
              let application = workspace.frontmostApplication,
              application.bundleIdentifier == bundleID else { return }
        pending[application.processIdentifier] = ProcessInfo.processInfo.systemUptime + 1
        nextWindowCheck = 0
        scheduleTick()
        tick()
    }

    func validateMenuItem(_ menuItem: NSMenuItem) -> Bool {
        if menuItem.action == #selector(toggleSound(_:)) {
            menuItem.state = isMuted ? .off : .on
            return true
        }
        return workspace.frontmostApplication?.bundleIdentifier == bundleID
            && !workspace.accessibilityDisplayShouldReduceMotion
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
        guard pending.isEmpty && overlay == nil else { return }
        timer?.invalidate()
        timer = nil
    }

    @objc private func tick() {
        defer { stopTimerIfIdle() }
        let now = ProcessInfo.processInfo.systemUptime
        guard !pending.isEmpty || overlay != nil else { return }
        if workspace.accessibilityDisplayShouldReduceMotion {
            pending.removeAll()
            dismiss()
            return
        }
        pending = pending.filter { $0.value > now }
        let foreground = workspace.frontmostApplication
        if let overlay, foreground?.processIdentifier != overlay.processID {
            dismiss()
        }

        if now >= nextWindowCheck {
            nextWindowCheck = now + 0.05
            if let foreground, foreground.bundleIdentifier == bundleID,
               overlay != nil || pending[foreground.processIdentifier] != nil {
                updateWindow(for: foreground.processIdentifier)
            }
        }
        if let overlay, let cachedFrame, !overlay.update(frame: cachedFrame) { dismiss() }
    }

    private func updateWindow(for pid: pid_t) {
        guard let window = Self.visibleWindow(for: pid) else {
            dismiss()
            return
        }
        if let overlay {
            if overlay.windowID != window.id { dismiss() }
            else { cachedFrame = window.frame }
            return
        }
        guard pending.removeValue(forKey: pid) != nil else { return }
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
