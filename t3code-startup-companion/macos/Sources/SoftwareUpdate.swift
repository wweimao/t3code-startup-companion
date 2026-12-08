import AppKit
import CryptoKit
import Security

struct UpdateManifest: Decodable, Sendable {
    let version: String
    let file: String
    let sha256: String
}

struct UpdateError: LocalizedError {
    let errorDescription: String?
    init(_ message: String) { errorDescription = message }
}

enum SoftwareUpdate {
    static let manifestName = "macos.json"
    private static let publicKey = """
    MIIBojANBgkqhkiG9w0BAQEFAAOCAY8AMIIBigKCAYEAk3ogemx8EsC1WYEJm+3w
    LEt7LPW6qGu/CwF8gR7Q8mx/A5ISsj1Zf32BUlsPpcy6d/gaBjCPGy/bgXpmhGrr
    HP6zvzt+6g+1H93k36gE8a5kHGitSqqP5Y/LMuTuo29VsblMr54wsv8RTTlkgW7s
    G7eSWZq/UjwQioBG3X2mLD6hd/Fd2stirDP1DrAKpYkmJwZmWLEDo4lHFnHdhm3V
    Ly5aJTmwC16XSYDymdtEaavvn7NY7aB/F9QRt0BuncXlvFLhbdHu3+GRG2vAUeAz
    Wktu1JzUdemR5RJHPiEpd84Vr9kxAzHLIgKzL1aKjvDSQhy5OJkmJuOJbAgemeSt
    C1ZjJpUH5JSmjln5dXLDiIldIRTCLt0b02N3jPVYR/TOprouv8NfSU4GhQytJJFa
    +olefhobxpc0MjhlZkA1+pUHpp7ZTER9yoKpvLoihGsmgg3bZ6/RPKKXRoFNrddg
    SlX7tfyObFatEoaGg5TZyLFR+NclBS5YcYKxwSlHFHCPAgMBAAE=
    """

    static func feed(_ text: String) -> URL? {
        if text.hasPrefix("/") { return URL(fileURLWithPath: text, isDirectory: true).standardizedFileURL }
        guard let parts = URLComponents(string: text), parts.scheme?.lowercased() == "https",
              let host = parts.host, !host.isEmpty, parts.user == nil, parts.password == nil,
              parts.query == nil, parts.fragment == nil else { return nil }
        return parts.url
    }

    private final class StreamFetcher: NSObject, URLSessionDataDelegate, @unchecked Sendable {
        private let maxBytes: Int
        private let target: URL?
        private var output: FileHandle?
        private var buffer = Data()
        private var total = 0
        private var failure: Error?
        private var continuation: CheckedContinuation<Data, Error>?

        init(maxBytes: Int, target: URL?) {
            self.maxBytes = maxBytes
            self.target = target
        }

        func start(_ url: URL, session: URLSession) async throws -> Data {
            try await withCheckedThrowingContinuation { cont in
                self.continuation = cont
                session.dataTask(with: url).resume()
            }
        }

        func urlSession(_ session: URLSession, task: URLSessionTask,
                        willPerformHTTPRedirection response: HTTPURLResponse,
                        newRequest request: URLRequest,
                        completionHandler: @escaping (URLRequest?) -> Void) {
            completionHandler(nil)
        }

        func urlSession(_ session: URLSession, dataTask: URLSessionDataTask,
                        didReceive response: URLResponse,
                        completionHandler: @escaping (URLSession.ResponseDisposition) -> Void) {
            guard let http = response as? HTTPURLResponse, http.statusCode == 200 else {
                failure = UpdateError("更新源没有返回文件（请检查地址；不支持重定向）。")
                completionHandler(.cancel)
                return
            }
            if response.expectedContentLength > Int64(maxBytes) {
                failure = UpdateError("更新文件超过大小限制。")
                completionHandler(.cancel)
                return
            }
            if let target {
                guard FileManager.default.createFile(atPath: target.path, contents: nil) else {
                    failure = UpdateError("无法创建下载文件。")
                    completionHandler(.cancel)
                    return
                }
                do {
                    output = try FileHandle(forWritingTo: target)
                } catch {
                    failure = error
                    completionHandler(.cancel)
                    return
                }
            }
            completionHandler(.allow)
        }

        func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive data: Data) {
            guard failure == nil else { return }
            total += data.count
            if total > maxBytes {
                failure = UpdateError("更新文件超过大小限制。")
                dataTask.cancel()
                return
            }
            if let output {
                do { try output.write(contentsOf: data) }
                catch { failure = error; dataTask.cancel() }
            } else {
                buffer.append(data)
            }
        }

        func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
            try? output?.close()
            output = nil
            guard let cont = continuation else { return }
            continuation = nil
            if let failure { cont.resume(throwing: failure) }
            else if let error { cont.resume(throwing: error) }
            else { cont.resume(returning: target == nil ? buffer : Data()) }
        }
    }

    private static func copyLocalRegularFile(_ url: URL, max: Int, into target: URL?) throws -> Data {
        // Open with O_NOFOLLOW to prevent symlink-following TOCTOU attacks on local/NAS feeds.
        let fd = url.withUnsafeFileSystemRepresentation { path -> Int32 in
            guard let path else { return -1 }
            return Darwin.open(path, O_RDONLY | O_NOFOLLOW)
        }
        guard fd >= 0 else {
            throw UpdateError("无法读取更新文件（不支持符号链接或文件不可访问）。")
        }
        var st = stat()
        guard fstat(fd, &st) == 0, (st.st_mode & S_IFMT) == S_IFREG else {
            Darwin.close(fd)
            throw UpdateError("更新源必须是普通文件，未安装。")
        }
        let input = FileHandle(fileDescriptor: fd, closeOnDealloc: true)
        var output: FileHandle?
        if let target {
            guard FileManager.default.createFile(atPath: target.path, contents: nil) else {
                throw UpdateError("无法创建下载文件。")
            }
            output = try FileHandle(forWritingTo: target)
        }
        defer { try? output?.close() }
        var result = Data()
        var total = 0
        while let chunk = try input.read(upToCount: 128 * 1024), !chunk.isEmpty {
            total += chunk.count
            guard total <= max else { throw UpdateError("更新文件超过大小限制。") }
            if let output { try output.write(contentsOf: chunk) }
            else { result.append(chunk) }
        }
        return result
    }

    private static func fetch(_ url: URL, max: Int, into target: URL? = nil) async throws -> Data {
        if url.isFileURL {
            return try await Task.detached(priority: .userInitiated) {
                try copyLocalRegularFile(url, max: max, into: target)
            }.value
        }
        let config = URLSessionConfiguration.ephemeral
        config.urlCache = nil
        config.httpCookieStorage = nil
        config.urlCredentialStorage = nil
        config.timeoutIntervalForRequest = 15
        config.timeoutIntervalForResource = 120
        config.requestCachePolicy = .reloadIgnoringLocalCacheData
        let fetcher = StreamFetcher(maxBytes: max, target: target)
        let session = URLSession(configuration: config, delegate: fetcher, delegateQueue: nil)
        defer { session.finishTasksAndInvalidate() }
        return try await fetcher.start(url, session: session)
    }

    static func verify(_ manifest: Data, signature: Data) throws -> UpdateManifest {
        // Fixed RSA-3072 SPKI wrapper (24 bytes) precedes the PKCS#1 key expected by Security.
        guard let spki = Data(base64Encoded: publicKey, options: .ignoreUnknownCharacters),
              spki.count == 422,
              let key = SecKeyCreateWithData(Data(spki.dropFirst(24)) as CFData,
                [kSecAttrKeyType: kSecAttrKeyTypeRSA, kSecAttrKeyClass: kSecAttrKeyClassPublic] as CFDictionary, nil),
              SecKeyVerifySignature(key, .rsaSignatureMessagePKCS1v15SHA256, manifest as CFData, signature as CFData, nil)
        else { throw UpdateError("更新签名验证失败，未安装。") }
        let item = try JSONDecoder().decode(UpdateManifest.self, from: manifest)
        guard version(item.version) != nil,
              item.file.range(of: #"^[A-Za-z0-9][A-Za-z0-9._-]{0,159}\.zip$"#, options: .regularExpression) != nil,
              item.file.last == "p",
              item.sha256.count == 64,
              item.sha256.utf8.allSatisfy({ (48...57).contains($0) || (97...102).contains($0) })
        else { throw UpdateError("更新清单内容无效，未安装。") }
        return item
    }

    static func version(_ value: String) -> [Int]? {
        let fields = value.split(separator: ".", omittingEmptySubsequences: false)
        guard (2...3).contains(fields.count), fields.allSatisfy({
            (1...5).contains($0.count) && $0.utf8.allSatisfy({ (48...57).contains($0) })
        }) else { return nil }
        let numbers = fields.compactMap { Int($0) }
        return numbers + Array(repeating: 0, count: 3 - numbers.count)
    }

    static func newer(_ candidate: String, than current: String) -> Bool {
        guard let a = version(candidate), let b = version(current) else { return false }
        return b.lexicographicallyPrecedes(a)
    }

    static func check(_ base: URL, current: String) async throws -> UpdateManifest? {
        let trust = try await fetch(base.appendingPathComponent(manifestName + ".sig"), max: 1024)
        let bytes = try await fetch(base.appendingPathComponent(manifestName), max: 8192)
        let entry = try verify(bytes, signature: trust)
        return newer(entry.version, than: current) ? entry : nil
    }

    static func stage(_ base: URL, item: UpdateManifest, live: URL, bundleID: String) async throws -> URL {
        let fm = FileManager.default
        let parent = live.deletingLastPathComponent()
        guard live.pathExtension == "app", fm.isWritableFile(atPath: parent.path),
              !live.path.contains("/AppTranslocation/"), parent.path != "/",
              !parent.path.hasPrefix("/Volumes/") else {
            throw UpdateError("请先将伴侣移到个人的「应用程序」文件夹或其他可写位置，再更新。")
        }
        let work = parent.appendingPathComponent(".t3-update-" + UUID().uuidString, isDirectory: true)
        try fm.createDirectory(at: work, withIntermediateDirectories: false, attributes: [.posixPermissions: 0o700])
        do {
            let archive = work.appendingPathComponent("Update.zip")
            _ = try await fetch(base.appendingPathComponent(item.file), max: 200 * 1024 * 1024, into: archive)
            let digest = SHA256.hash(data: try Data(contentsOf: archive, options: .mappedIfSafe))
                .map { String(format: "%02x", $0) }.joined()
            guard digest == item.sha256 else { throw UpdateError("安装包 SHA-256 校验失败，未安装。") }
            let contents = work.appendingPathComponent("Unpacked", isDirectory: true)
            try run("/usr/bin/ditto", ["-x", "-k", archive.path, contents.path])
            let items = try fm.contentsOfDirectory(at: contents, includingPropertiesForKeys: [.isDirectoryKey, .isSymbolicLinkKey], options: [.skipsHiddenFiles])
            guard items.count == 1, let app = items.first, app.pathExtension == "app",
                  let props = try? app.resourceValues(forKeys: [.isDirectoryKey, .isSymbolicLinkKey]),
                  props.isDirectory == true, props.isSymbolicLink == false,
                  let bundle = Bundle(url: app), bundle.bundleIdentifier == bundleID,
                  bundle.infoDictionary?["CFBundleShortVersionString"] as? String == item.version,
                  bundle.infoDictionary?["CFBundleExecutable"] as? String == "T3BootCompanion"
            else { throw UpdateError("安装包内不是对应版本的启动伴侣，未安装。") }
            try run("/usr/bin/codesign", ["--verify", "--strict", app.path])
            return app
        } catch {
            try? fm.removeItem(at: work)
            throw error
        }
    }

    static func cleanup(_ staged: URL) {
        try? FileManager.default.removeItem(at: staged.deletingLastPathComponent().deletingLastPathComponent())
    }

    static func swap(_ staged: URL, _ live: URL) throws {
        let status = staged.withUnsafeFileSystemRepresentation { new in
            live.withUnsafeFileSystemRepresentation { old in
                renameatx_np(AT_FDCWD, new, AT_FDCWD, old, UInt32(RENAME_SWAP))
            }
        }
        if status != 0 { let code = errno; throw UpdateError("无法替换原程序（系统错误 \(code)），原程序未被覆盖。") }
    }

    private static func run(_ path: String, _ arguments: [String]) throws {
        let process = Process()
        process.executableURL = URL(fileURLWithPath: path)
        process.arguments = arguments
        process.standardOutput = FileHandle.nullDevice
        process.standardError = FileHandle.nullDevice
        try process.run()
        process.waitUntilExit()
        guard process.terminationStatus == 0 else { throw UpdateError("解包或应用签名检查失败，未安装。") }
    }
}
