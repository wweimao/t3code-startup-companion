import AppKit
import AVFoundation

@MainActor
final class StartupVideoView: NSView {
    enum PlaybackState {
        case playing
        case finished
        case failed
    }

    private let player: AVPlayer
    private let videoLayer: AVPlayerLayer
    private let loops: Bool
    private var reachedEnd = false
    private var failed = false
    private var lastProgress = ProcessInfo.processInfo.systemUptime
    private var lastPosition = CMTime.zero

    init(frame: CGRect, url: URL, isMuted: Bool, loops: Bool = false) {
        self.loops = loops
        let item = AVPlayerItem(url: url)
        player = AVPlayer(playerItem: item)
        player.isMuted = isMuted
        player.actionAtItemEnd = .pause
        videoLayer = AVPlayerLayer(player: player)
        videoLayer.videoGravity = .resizeAspect
        videoLayer.backgroundColor = NSColor.black.cgColor
        videoLayer.cornerRadius = 12
        videoLayer.masksToBounds = true
        super.init(frame: frame)
        layer = videoLayer
        wantsLayer = true

        let notifications = NotificationCenter.default
        notifications.addObserver(self, selector: #selector(didReachEnd(_:)),
                                  name: AVPlayerItem.didPlayToEndTimeNotification, object: item)
        notifications.addObserver(self, selector: #selector(didFail(_:)),
                                  name: AVPlayerItem.failedToPlayToEndTimeNotification, object: item)
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("Programmatic view") }

    func play() { player.play() }

    func setMuted(_ muted: Bool) { player.isMuted = muted }

    func stop() {
        player.pause()
        videoLayer.player = nil
    }

    func playbackState(at time: TimeInterval) -> PlaybackState {
        if reachedEnd { return .finished }
        if failed || player.status == .failed || player.currentItem?.status == .failed {
            return .failed
        }
        let position = player.currentTime()
        if position.isNumeric && CMTimeCompare(position, lastPosition) != 0 && videoLayer.isReadyForDisplay {
            lastPosition = position
            lastProgress = time
        }
        return time - lastProgress < 3 ? .playing : .failed
    }

    @objc private nonisolated func didReachEnd(_ notification: Notification) {
        DispatchQueue.main.async { [weak self] in
            guard let self else { return }
            if self.loops {
                self.lastProgress = ProcessInfo.processInfo.systemUptime
                self.player.seek(to: .zero)
                self.player.play()
            } else { self.reachedEnd = true }
        }
    }

    @objc private nonisolated func didFail(_ notification: Notification) {
        DispatchQueue.main.async { [weak self] in self?.failed = true }
    }
}
