// copypaste — 파일·이미지·텍스트를 복사하면 tailnet 전용 공유 링크를 만든다.
//
// 구성: (1) 클립보드 감시  (2) 공유 목록 저장소  (3) 127.0.0.1 HTTP 서버  (4) 메뉴 막대
// 외부 노출은 `tailscale serve`가 맡는다: https://<기기>.ts.net:8765 -> 127.0.0.1:48765

import AppKit
import CryptoKit
import Network
import Security
import ServiceManagement

// MARK: - 설정

// 바꾸려면: defaults write com.copypaste.agent port -int 9000  (그 뒤 앱을 다시 실행)
// 환경 변수(COPYPASTE_PORT 등)가 있으면 그것이 우선한다.
let env = ProcessInfo.processInfo.environment
func setting(_ key: String, _ envName: String, _ fallback: Double) -> Double {
    if let v = Double(env[envName] ?? "") { return v }
    if let v = UserDefaults.standard.object(forKey: key) as? NSNumber { return v.doubleValue }
    return fallback
}
func portSetting(_ key: String, _ envName: String, _ fallback: UInt16) -> UInt16 {
    let v = setting(key, envName, Double(fallback))
    return v >= 1024 && v <= 65535 ? UInt16(v) : fallback
}
let localPort = portSetting("localPort", "COPYPASTE_LOCAL_PORT", 48765)
let publicPort = portSetting("port", "COPYPASTE_PORT", 8765)
let shareTTL: TimeInterval = max(setting("ttlHours", "COPYPASTE_TTL_HOURS", 24), 0.1) * 3600
let logPath = NSHomeDirectory() + "/Library/Logs/copypaste.log"
let legacyAgentPlist = NSHomeDirectory() + "/Library/LaunchAgents/com.copypaste.agent.plist"
let legacyAppPath = NSHomeDirectory() + "/Applications/Copypaste.app"
let appVersion = Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "dev"
let markerType = NSPasteboard.PasteboardType("com.copypaste.marker")

/// 로그가 1MB를 넘으면 시작할 때 끝부분 200KB만 남긴다.
func trimLog() {
    let path = logPath
    guard let size = (try? FileManager.default.attributesOfItem(atPath: path)[.size] as? NSNumber)?.intValue, size > 1_000_000,
          let fh = FileHandle(forUpdatingAtPath: path) else { return }
    try? fh.seek(toOffset: UInt64(size - 200_000))
    let tail = (try? fh.readToEnd()) ?? Data()
    try? fh.truncate(atOffset: 0)
    try? fh.seek(toOffset: 0)
    try? fh.write(contentsOf: tail)
    try? fh.close()
}

/// 로그는 본인만 읽을 수 있는 파일에 덧붙여 쓴다.
let logHandle: FileHandle? = {
    try? FileManager.default.createDirectory(atPath: (logPath as NSString).deletingLastPathComponent, withIntermediateDirectories: true)
    let fd = open(logPath, O_WRONLY | O_APPEND | O_CREAT, 0o600)
    if fd >= 0 { fchmod(fd, 0o600) }
    return fd >= 0 ? FileHandle(fileDescriptor: fd, closeOnDealloc: true) : nil
}()
let logLock = NSLock()

func log(_ s: String) {
    let line = Data("[\(ISO8601DateFormatter().string(from: Date()))] \(s)\n".utf8)
    logLock.lock(); defer { logLock.unlock() }
    try? logHandle?.write(contentsOf: line)
}

// MARK: - 공유 목록

let maxTextShareBytes = 10 * 1024 * 1024  // 10 MB
let maxImageShareBytes = 50 * 1024 * 1024 // 50 MB
let maxBlobShares = 100
let syncMaxTextBytes = 256 * 1024         // 256 KB 초과 텍스트는 링크로 동기화
let syncMaxImageBytes = 5 * 1024 * 1024   // 5 MB 초과 이미지는 링크로 동기화
let syncMaxLinkBytes = 8 * 1024
let pngMagic = Data([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])

func randomToken(_ length: Int) -> String {
    let alphabet = Array("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789")
    var rng = SystemRandomNumberGenerator()
    return String((0..<length).map { _ in alphabet.randomElement(using: &rng)! })
}

func sha256Hex(_ data: Data) -> String {
    SHA256.hash(data: data).map { String(format: "%02x", $0) }.joined()
}

func textPreviewTitle(_ text: String) -> String {
    let line = text
        .split(whereSeparator: \.isNewline)
        .map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
        .first(where: { !$0.isEmpty }) ?? ""
    let collapsed = line.split(whereSeparator: \.isWhitespace).joined(separator: " ")
    let limit = 34
    let snippet = collapsed.count > limit ? String(collapsed.prefix(limit)) + "…" : collapsed
    return snippet.isEmpty ? "텍스트" : "텍스트: \(snippet)"
}

func isSensitiveText(_ text: String) -> Bool {
    text.contains("-----BEGIN ") && text.contains("PRIVATE KEY-----")
}

struct Share: Codable {
    var token: String
    var paths: [String]
    var name: String
    var isArchive: Bool
    var created: Date
    var kind: String?        // nil 또는 "file", "text", "image"
    var title: String?       // 메뉴·목록 표시 이름 (nil이면 name 사용)
    var blobFile: String?    // blobs/ 내부 파일명 (text/image 전용)
    var contentHash: String? // 중복 공유 방지용 SHA-256

    var resolvedKind: String { kind ?? "file" }
    var displayTitle: String { title ?? name }
    var expires: Date { created.addingTimeInterval(shareTTL) }
}

final class Store {
    private let q = DispatchQueue(label: "copypaste.store")
    private var shares: [Share] = []
    private let file: URL
    private let blobsDir: URL

    init() {
        let dir = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("copypaste")
        blobsDir = dir.appendingPathComponent("blobs")
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true,
                                                 attributes: [.posixPermissions: 0o700])
        try? FileManager.default.createDirectory(at: blobsDir, withIntermediateDirectories: true,
                                                 attributes: [.posixPermissions: 0o700])
        file = dir.appendingPathComponent("shares.json")
        if let d = try? Data(contentsOf: file), let s = try? JSONDecoder().decode([Share].self, from: d) {
            shares = s
        }
        q.sync { pruneAndSave() }
    }

    private func pruneAndSave() {
        let now = Date()
        shares.removeAll { $0.expires < now }
        // 텍스트·이미지 블롭은 최대 개수까지만 유지해 디스크 사용량을 제한한다.
        var blobCount = shares.filter { $0.blobFile != nil }.count
        if blobCount > maxBlobShares {
            shares.removeAll { s in
                if blobCount > maxBlobShares && s.blobFile != nil {
                    blobCount -= 1
                    return true
                }
                return false
            }
        }
        let activeBlobs = Set(shares.compactMap(\.blobFile))
        if let files = try? FileManager.default.contentsOfDirectory(atPath: blobsDir.path) {
            for f in files where !activeBlobs.contains(f) {
                try? FileManager.default.removeItem(at: blobsDir.appendingPathComponent(f))
            }
        }
        if let d = try? JSONEncoder().encode(shares) {
            try? d.write(to: file, options: .atomic)
            try? FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: file.path)
        }
    }

    func blobURL(for share: Share) -> URL? {
        guard let bf = share.blobFile, !bf.isEmpty, !bf.contains("/") else { return nil }
        return blobsDir.appendingPathComponent(bf)
    }

    /// 같은 파일을 다시 복사하면 같은 링크를 재사용하고 만료 시간만 갱신한다.
    func add(paths: [String]) -> Share {
        q.sync {
            if let i = shares.firstIndex(where: { $0.resolvedKind == "file" && $0.paths == paths }) {
                var s = shares.remove(at: i)
                s.created = Date()
                shares.append(s)
                pruneAndSave()
                return s
            }
            var isDir: ObjCBool = false
            let first = (paths[0] as NSString).lastPathComponent
            let name: String
            let archive: Bool
            if paths.count == 1 {
                FileManager.default.fileExists(atPath: paths[0], isDirectory: &isDir)
                archive = isDir.boolValue
                name = archive ? first + ".zip" : first
            } else {
                archive = true
                name = "\(first) 외 \(paths.count - 1)개.zip"
            }
            let token = randomToken(22) // 약 130비트
            let s = Share(token: token, paths: paths, name: name, isArchive: archive, created: Date(),
                          kind: "file", title: nil, blobFile: nil, contentHash: nil)
            shares.append(s)
            pruneAndSave()
            return s
        }
    }

    func addText(_ text: String) -> Share? {
        let data = Data(text.utf8)
        guard !data.isEmpty, data.count <= maxTextShareBytes else { return nil }
        let hash = sha256Hex(data)
        return q.sync {
            if let i = shares.firstIndex(where: { $0.resolvedKind == "text" && $0.contentHash == hash }),
               let url = blobURL(for: shares[i]), FileManager.default.fileExists(atPath: url.path) {
                var s = shares.remove(at: i)
                s.created = Date()
                shares.append(s)
                pruneAndSave()
                return s
            }
            let token = randomToken(22)
            let blobName = "\(token).txt"
            let dest = blobsDir.appendingPathComponent(blobName)
            do {
                try FileManager.default.createDirectory(at: blobsDir, withIntermediateDirectories: true,
                                                        attributes: [.posixPermissions: 0o700])
                try data.write(to: dest, options: .atomic)
                try? FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: dest.path)
            } catch {
                return nil
            }
            let s = Share(token: token, paths: [], name: "text.txt", isArchive: false, created: Date(),
                          kind: "text", title: textPreviewTitle(text), blobFile: blobName, contentHash: hash)
            shares.append(s)
            pruneAndSave()
            return s
        }
    }

    func addImage(_ pngData: Data, width: Int, height: Int) -> Share? {
        guard !pngData.isEmpty, pngData.count <= maxImageShareBytes else { return nil }
        let hash = sha256Hex(pngData)
        return q.sync {
            if let i = shares.firstIndex(where: { $0.resolvedKind == "image" && $0.contentHash == hash }),
               let url = blobURL(for: shares[i]), FileManager.default.fileExists(atPath: url.path) {
                var s = shares.remove(at: i)
                s.created = Date()
                shares.append(s)
                pruneAndSave()
                return s
            }
            let token = randomToken(22)
            let blobName = "\(token).png"
            let dest = blobsDir.appendingPathComponent(blobName)
            do {
                try FileManager.default.createDirectory(at: blobsDir, withIntermediateDirectories: true,
                                                        attributes: [.posixPermissions: 0o700])
                try pngData.write(to: dest, options: .atomic)
                try? FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: dest.path)
            } catch {
                return nil
            }
            let label = width > 0 && height > 0 ? "이미지 (\(width)×\(height))" : "이미지"
            let s = Share(token: token, paths: [], name: "image.png", isArchive: false, created: Date(),
                          kind: "image", title: label, blobFile: blobName, contentHash: hash)
            shares.append(s)
            pruneAndSave()
            return s
        }
    }

    func get(_ token: String) -> Share? {
        q.sync { shares.first { $0.token == token && $0.expires >= Date() } }
    }

    /// 최신순
    func all() -> [Share] {
        q.sync { pruneAndSave(); return Array(shares.reversed()) }
    }

    func clear() {
        q.sync { shares.removeAll(); pruneAndSave() }
    }
}

let store = Store()

/// tailscale serve만 아는 비밀 경로. 로컬 포트로 직접 들어오는 요청은 이 값을 모르므로
/// 헤더를 꾸며도 통과하지 못한다. (같은 Mac의 다른 사용자·샌드박스 앱 차단)
let upstreamSecret: String = {
    let dir = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
        .appendingPathComponent("copypaste")
    let file = dir.appendingPathComponent("secret")
    if let s = try? String(contentsOf: file, encoding: .utf8), s.count == 40, s.allSatisfy({ $0.isASCII && ($0.isLetter || $0.isNumber) }) {
        return s
    }
    let alphabet = Array("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789")
    var rng = SystemRandomNumberGenerator()
    let s = String((0..<40).map { _ in alphabet.randomElement(using: &rng)! })
    FileManager.default.createFile(atPath: file.path, contents: Data(s.utf8), attributes: [.posixPermissions: 0o600])
    return s
}()

// MARK: - Tailscale

struct Identity {
    var host: String   // case-macmini-1.tailXXXX.ts.net
    var login: String  // 이 기기 소유 계정
}

final class Tailscale {
    private let lock = NSLock()
    private var _identity: Identity?
    var identity: Identity? { lock.lock(); defer { lock.unlock() }; return _identity }

    /// 같은 계정의 온라인 피어 목록 (자기 자신·태그 기기 제외)
    private var _peers: [String] = []
    var peers: [String] { lock.lock(); defer { lock.unlock() }; return _peers }
    private var lastServeCheck: Date = .distantPast

    /// 링크를 만들 수 없는 이유. nil이면 정상. 메뉴 막대에 그대로 보여 준다.
    private var _problem: String? = "Tailscale 연결 확인 중…"
    var problem: String? { lock.lock(); defer { lock.unlock() }; return _problem }
    private func set(problem: String?) {
        lock.lock(); let changed = _problem != problem; _problem = problem; lock.unlock()
        if changed, let problem { log("사용 불가: \(problem)") }
        if changed { DispatchQueue.main.async { delegate.refreshIcon() } }
    }

    private var binary: String? {
        ["/Applications/Tailscale.app/Contents/MacOS/Tailscale",
         "/usr/local/bin/tailscale", "/opt/homebrew/bin/tailscale"]
            .first { FileManager.default.isExecutableFile(atPath: $0) }
    }

    private func run(_ args: [String]) -> (Int32, Data) {
        guard let bin = binary else { return (-1, Data()) }
        let p = Process()
        p.executableURL = URL(fileURLWithPath: bin)
        p.arguments = args
        // Tailscale.app의 실행 파일은 터미널 밖에서 부르면 GUI로 뜨려다 실패한다. CLI로 동작하게 강제한다.
        var e = ProcessInfo.processInfo.environment
        e["TAILSCALE_BE_CLI"] = "1"
        p.environment = e
        p.standardInput = FileHandle.nullDevice
        let out = Pipe()
        p.standardOutput = out
        p.standardError = out
        do { try p.run() } catch { return (-1, Data()) }
        // 사용자 입력을 기다리며 멈추는 경우(예: serve 사용 동의 대기)에 대비해 20초로 제한한다.
        let killer = DispatchWorkItem { if p.isRunning { p.terminate() } }
        DispatchQueue.global().asyncAfter(deadline: .now() + 20, execute: killer)
        let d = out.fileHandleForReading.readDataToEndOfFile()
        p.waitUntilExit()
        killer.cancel()
        return (p.terminationStatus, d)
    }

    /// 이 포트에 이미 다른 serve 설정이 있으면 절대 덮어쓰지 않는다.
    private func ensureServe(host: String) -> String? {
        let base = "http://127.0.0.1:\(localPort)"
        let target = base + "/" + upstreamSecret
        let (sc, sd) = run(["serve", "status", "--json"])
        guard sc == 0 else { return "tailscale serve 상태를 읽지 못했습니다" }
        let cfg = (try? JSONSerialization.jsonObject(with: sd) as? [String: Any]) ?? [:]
        let tcp = cfg["TCP"] as? [String: Any] ?? [:]
        let web = cfg["Web"] as? [String: Any] ?? [:]
        if tcp["\(publicPort)"] != nil {
            let handlers = (web["\(host):\(publicPort)"] as? [String: Any])?["Handlers"] as? [String: Any] ?? [:]
            let proxy = handlers.count == 1 ? (handlers["/"] as? [String: Any])?["Proxy"] as? String : nil
            if proxy == target { return nil }
            // 우리 로컬 포트를 가리키는 예전 설정(비밀 경로 없음/바뀜)만 갱신하고, 남의 설정은 건드리지 않는다.
            guard let proxy, proxy == base || proxy.hasPrefix(base + "/") else {
                return "포트 \(publicPort)를 다른 tailscale serve 설정이 쓰고 있습니다 (COPYPASTE_PORT로 변경 후 재설치)"
            }
        }
        let (c, out) = run(["serve", "--bg", "--https=\(publicPort)", target])
        if c == 0 { return nil }
        let msg = String(decoding: out, as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines)
        log("tailscale serve 실패: \(msg)")
        // 가장 흔한 원인: tailnet에서 HTTPS 인증서(또는 serve)가 아직 켜져 있지 않음
        if let url = msg.split(whereSeparator: { $0 == " " || $0 == "\n" }).first(where: { $0.hasPrefix("https://login.tailscale.com") }) {
            return "Tailscale에서 HTTPS/Serve를 켜야 합니다: \(url)"
        }
        return "tailscale serve 설정 실패 (로그 확인)"
    }

    /// 제거할 때: 이 포트의 serve 설정이 우리 것일 때만 끈다.
    func removeServe() {
        var host = identity?.host
        if host == nil, let j = try? JSONSerialization.jsonObject(with: run(["status", "--json"]).1) as? [String: Any],
           var dns = (j["Self"] as? [String: Any])?["DNSName"] as? String {
            if dns.hasSuffix(".") { dns.removeLast() }
            host = dns
        }
        guard let host, !host.isEmpty else { return }
        let (sc, sd) = run(["serve", "status", "--json"])
        guard sc == 0, let cfg = try? JSONSerialization.jsonObject(with: sd) as? [String: Any],
              let web = cfg["Web"] as? [String: Any],
              let handlers = (web["\(host):\(publicPort)"] as? [String: Any])?["Handlers"] as? [String: Any],
              let proxy = (handlers["/"] as? [String: Any])?["Proxy"] as? String,
              proxy.hasPrefix("http://127.0.0.1:\(localPort)") else { return }
        _ = run(["serve", "--https=\(publicPort)", "off"])
    }

    /// 기기 이름과 계정을 읽고 tailscale serve를 켠다. 실패하면 30초 뒤 다시 시도한다.
    func setup() {
        DispatchQueue.global().async {
            let (code, data) = self.run(["status", "--json"])
            if code == 0,
               let j = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
               let me = j["Self"] as? [String: Any],
               var dns = me["DNSName"] as? String, !dns.isEmpty {
                if dns.hasSuffix(".") { dns.removeLast() }
                var login = ""
                let selfUid = (me["UserID"] as? NSNumber)?.stringValue ?? ""
                if !selfUid.isEmpty,
                   let users = j["User"] as? [String: Any],
                   let u = users[selfUid] as? [String: Any] {
                    login = u["LoginName"] as? String ?? ""
                }
                var onlinePeers: [String] = []
                if !selfUid.isEmpty, let peerMap = j["Peer"] as? [String: Any] {
                    for (_, rawPeer) in peerMap {
                        guard let p = rawPeer as? [String: Any],
                              (p["Online"] as? Bool) == true,
                              let puid = (p["UserID"] as? NSNumber)?.stringValue, puid == selfUid,
                              var pdns = p["DNSName"] as? String, !pdns.isEmpty else { continue }
                        if let tags = p["Tags"] as? [String], !tags.isEmpty { continue }
                        if pdns.hasSuffix(".") { pdns.removeLast() }
                        if pdns.lowercased() != dns.lowercased() {
                            onlinePeers.append(pdns)
                        }
                    }
                }
                onlinePeers.sort()

                self.lock.lock()
                let first = self._identity == nil
                let prevHost = self._identity?.host
                self._identity = Identity(host: dns, login: login)
                self._peers = onlinePeers
                let needServeCheck = self._problem != nil || prevHost != dns || Date().timeIntervalSince(self.lastServeCheck) >= 600
                self.lock.unlock()
                if first { log("tailscale: \(dns) (\(login))") }
                if login.isEmpty || login == "tagged-devices" {
                    // 계정이 없는 기기는 "같은 계정" 확인을 할 수 없으므로 서비스하지 않는다.
                    self.set(problem: "태그된 기기에서는 사용할 수 없습니다 (소유 계정 없음)")
                } else if needServeCheck {
                    let problem = self.ensureServe(host: dns)
                    if problem == nil {
                        self.lock.lock(); self.lastServeCheck = Date(); self.lock.unlock()
                    }
                    if problem == nil && self.problem != nil { log("준비 완료: https://\(dns):\(publicPort)/") }
                    self.set(problem: problem)
                }
                // 피어 목록은 60초마다 갱신하고, serve 설정은 10분마다 다시 확인한다.
                DispatchQueue.global().asyncAfter(deadline: .now() + (self.problem == nil ? 60 : 30)) { self.setup() }
            } else {
                var why = self.binary == nil ? "Tailscale 앱을 찾을 수 없습니다" : "Tailscale에 로그인되어 있지 않거나 꺼져 있습니다"
                if code == 0, let j = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
                   let st = j["BackendState"] as? String, st != "Running" { why += " (\(st))" }
                self.lock.lock(); self._identity = nil; self._peers = []; self.lock.unlock()
                self.set(problem: why)
                DispatchQueue.global().asyncAfter(deadline: .now() + 30) { self.setup() }
            }
        }
    }
}

let tailscale = Tailscale()

// MARK: - 자동 업데이트 확인 및 설치

let githubRepo = "casewingit/copypaste"
let releaseDownloadPrefix = "https://github.com/\(githubRepo)/releases/download/"

struct UpdateInfo {
    var version: String
    var releaseURL: URL
    var dmgURL: URL?
    var dmgName: String?
    var sumsURL: URL?
}

func parseSemVer(_ v: String) -> [Int] {
    var s = v.trimmingCharacters(in: .whitespacesAndNewlines)
    if s.hasPrefix("v") || s.hasPrefix("V") { s.removeFirst() }
    if let dash = s.firstIndex(of: "-") { s = String(s[..<dash]) }
    let parts = s.split(separator: ".").compactMap { Int($0) }
    return parts.isEmpty ? [0, 0, 0] : parts
}

func isNewerVersion(_ candidate: String, than current: String) -> Bool {
    if current == "dev" { return false }
    let a = parseSemVer(candidate)
    let b = parseSemVer(current)
    let count = max(a.count, b.count)
    for i in 0..<count {
        let av = i < a.count ? a[i] : 0
        let bv = i < b.count ? b[i] : 0
        if av != bv { return av > bv }
    }
    return false
}

func parseSha256Sums(_ text: String, filename: String) -> String? {
    for rawLine in text.split(whereSeparator: \.isNewline) {
        let parts = rawLine.split(whereSeparator: \.isWhitespace)
        guard parts.count >= 2 else { continue }
        let hash = String(parts[0]).lowercased()
        let name = String(parts[1]).trimmingCharacters(in: CharacterSet(charactersIn: "*"))
        if name.lowercased() == filename.lowercased(), hash.count == 64 {
            return hash
        }
    }
    return nil
}

final class Updater {
    private let lock = NSLock()
    private var _available: UpdateInfo?
    private var _busy = false
    var available: UpdateInfo? { lock.lock(); defer { lock.unlock() }; return _available }
    var busy: Bool { lock.lock(); defer { lock.unlock() }; return _busy }

    private let session: URLSession = {
        let cfg = URLSessionConfiguration.ephemeral
        cfg.timeoutIntervalForRequest = 15
        cfg.timeoutIntervalForResource = 120
        cfg.httpShouldSetCookies = false
        cfg.requestCachePolicy = .reloadIgnoringLocalCacheData
        return URLSession(configuration: cfg)
    }()

    func startPeriodicChecks() {
        DispatchQueue.global().asyncAfter(deadline: .now() + 10) {
            self.check(manual: false)
            self.scheduleNext()
        }
    }

    private func scheduleNext() {
        DispatchQueue.global().asyncAfter(deadline: .now() + 21600) { // 6시간마다
            self.check(manual: false)
            self.scheduleNext()
        }
    }

    func check(manual: Bool) {
        guard let apiURL = URL(string: "https://api.github.com/repos/\(githubRepo)/releases/latest") else { return }
        var req = URLRequest(url: apiURL)
        req.setValue("Copypaste/\(appVersion)", forHTTPHeaderField: "User-Agent")
        req.setValue("application/vnd.github+json", forHTTPHeaderField: "Accept")

        session.dataTask(with: req) { data, resp, err in
            guard err == nil,
                  let http = resp as? HTTPURLResponse, http.statusCode == 200,
                  let data,
                  let j = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
                  let tag = j["tag_name"] as? String else {
                if manual {
                    DispatchQueue.main.async {
                        let r = delegate.alert(
                            "업데이트를 확인할 수 없습니다",
                            "GitHub Releases에 연결하지 못했습니다. 네트워크 상태를 확인하거나 릴리스 페이지에서 직접 확인해 주세요.",
                            buttons: ["릴리스 페이지 열기", "닫기"])
                        if r == .alertFirstButtonReturn, let u = URL(string: "https://github.com/\(githubRepo)/releases/latest") {
                            NSWorkspace.shared.open(u)
                        }
                    }
                }
                return
            }

            let ver = tag.hasPrefix("v") || tag.hasPrefix("V") ? String(tag.dropFirst()) : tag
            let htmlStr = (j["html_url"] as? String) ?? "https://github.com/\(githubRepo)/releases/latest"
            guard let releaseURL = URL(string: htmlStr) else { return }

            var dmgURL: URL?
            var dmgName: String?
            var sumsURL: URL?
            if let assets = j["assets"] as? [[String: Any]] {
                for a in assets {
                    guard let name = a["name"] as? String,
                          let dl = a["browser_download_url"] as? String,
                          dl.hasPrefix(releaseDownloadPrefix),
                          let u = URL(string: dl) else { continue }
                    if name.lowercased().hasSuffix(".dmg") {
                        dmgURL = u
                        dmgName = name
                    } else if name.lowercased() == "sha256sums.txt" {
                        sumsURL = u
                    }
                }
            }

            if isNewerVersion(ver, than: appVersion) {
                let info = UpdateInfo(version: ver, releaseURL: releaseURL, dmgURL: dmgURL, dmgName: dmgName, sumsURL: sumsURL)
                self.lock.lock(); self._available = info; self.lock.unlock()
                log("새 버전 발견: v\(ver)")
                if manual {
                    DispatchQueue.main.async { self.promptAndInstall(info) }
                }
            } else {
                self.lock.lock(); self._available = nil; self.lock.unlock()
                if manual {
                    DispatchQueue.main.async {
                        _ = delegate.alert("최신 버전입니다", "현재 최신 버전(v\(appVersion))을 사용 중입니다.")
                    }
                }
            }
        }.resume()
    }

    func promptAndInstall(_ info: UpdateInfo) {
        let r = delegate.alert(
            "새 버전(v\(info.version))이 있습니다",
            "현재 버전은 v\(appVersion)입니다. 지금 v\(info.version)으로 업데이트할까요?",
            buttons: ["업데이트", "릴리스 페이지 열기", "취소"])
        if r == .alertFirstButtonReturn {
            install(info)
        } else if r == .alertSecondButtonReturn {
            NSWorkspace.shared.open(info.releaseURL)
        }
    }

    func install(_ info: UpdateInfo) {
        guard let dmgURL = info.dmgURL, let dmgName = info.dmgName else {
            NSWorkspace.shared.open(info.releaseURL)
            return
        }
        lock.lock()
        if _busy { lock.unlock(); return }
        _busy = true
        lock.unlock()

        DispatchQueue.global().async {
            let errMsg = self.performInstall(info: info, dmgURL: dmgURL, dmgName: dmgName)
            self.lock.lock(); self._busy = false; self.lock.unlock()
            if let errMsg {
                log("업데이트 실패: \(errMsg)")
                DispatchQueue.main.async {
                    let r = delegate.alert(
                        "업데이트를 완료하지 못했습니다",
                        "\(errMsg)\n\n릴리스 페이지에서 직접 다운로드할 수 있습니다.",
                        buttons: ["릴리스 페이지 열기", "닫기"])
                    if r == .alertFirstButtonReturn {
                        NSWorkspace.shared.open(info.releaseURL)
                    }
                }
            }
        }
    }

    private func downloadSync(_ url: URL) -> Data? {
        var req = URLRequest(url: url)
        req.setValue("Copypaste/\(appVersion)", forHTTPHeaderField: "User-Agent")
        let sem = DispatchSemaphore(value: 0)
        var result: Data?
        session.dataTask(with: req) { data, resp, err in
            if err == nil, let http = resp as? HTTPURLResponse, (200...299).contains(http.statusCode) {
                result = data
            }
            sem.signal()
        }.resume()
        _ = sem.wait(timeout: .now() + 120)
        return result
    }

    private func runTool(_ path: String, _ args: [String]) -> (Int32, String) {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: path)
        p.arguments = args
        let out = Pipe()
        p.standardOutput = out
        p.standardError = out
        do { try p.run() } catch { return (-1, "") }
        let d = out.fileHandleForReading.readDataToEndOfFile()
        p.waitUntilExit()
        return (p.terminationStatus, String(decoding: d, as: UTF8.self))
    }

    private func performInstall(info: UpdateInfo, dmgURL: URL, dmgName: String) -> String? {
        guard let dmgData = downloadSync(dmgURL), !dmgData.isEmpty else {
            return "설치 파일(\(dmgName)) 다운로드에 실패했습니다."
        }
        if let sumsURL = info.sumsURL, let sumsData = downloadSync(sumsURL) {
            let sumsText = String(decoding: sumsData, as: UTF8.self)
            if let expected = parseSha256Sums(sumsText, filename: dmgName) {
                let actual = sha256Hex(dmgData)
                guard actual == expected else {
                    return "다운로드 파일의 SHA-256 검증에 실패했습니다."
                }
            }
        }

        let fm = FileManager.default
        let work = fm.temporaryDirectory.appendingPathComponent("copypaste-update-\(randomToken(8))")
        do { try fm.createDirectory(at: work, withIntermediateDirectories: true) } catch {
            return "임시 폴더를 만들지 못했습니다."
        }
        let dmgPath = work.appendingPathComponent(dmgName)
        do { try dmgData.write(to: dmgPath) } catch {
            return "설치 파일을 저장하지 못했습니다."
        }

        let currentApp = Bundle.main.bundleURL
        let parentDir = currentApp.deletingLastPathComponent()
        // 앱 폴더에 쓰기 권한이 없으면 DMG를 열어 수동으로 끌어다 놓게 한다.
        guard currentApp.pathExtension == "app", fm.isWritableFile(atPath: parentDir.path) else {
            DispatchQueue.main.async { NSWorkspace.shared.open(dmgPath) }
            return nil
        }

        let (ac, attachOut) = runTool("/usr/bin/hdiutil", ["attach", "-nobrowse", "-readonly", "-noverify", dmgPath.path])
        guard ac == 0 else {
            try? fm.removeItem(at: work)
            return "디스크 이미지를 열지 못했습니다."
        }
        let mountLine = attachOut.split(whereSeparator: \.isNewline).reversed().first { $0.contains("/Volumes/") }
        let mountPath = mountLine?.split(separator: "\t").last.map { String($0).trimmingCharacters(in: .whitespaces) }
        defer {
            if let mp = mountPath { _ = runTool("/usr/bin/hdiutil", ["detach", "-quiet", mp]) }
            try? fm.removeItem(at: work)
        }
        guard let mountPath else { return "마운트된 볼륨을 찾지 못했습니다." }

        let srcApp = URL(fileURLWithPath: mountPath).appendingPathComponent("Copypaste.app")
        guard fm.fileExists(atPath: srcApp.path) else { return "디스크 이미지에서 Copypaste.app을 찾지 못했습니다." }

        let (vc, _) = runTool("/usr/bin/codesign", ["--verify", "--strict", srcApp.path])
        guard vc == 0 else { return "새 앱의 코드 서명 검증에 실패했습니다." }

        let staged = parentDir.appendingPathComponent(".Copypaste-update-\(randomToken(6)).app")
        let backup = parentDir.appendingPathComponent(".Copypaste-backup-\(randomToken(6)).app")
        do {
            try fm.copyItem(at: srcApp, to: staged)
            _ = runTool("/usr/bin/xattr", ["-dr", "com.apple.quarantine", staged.path])
            try fm.moveItem(at: currentApp, to: backup)
            do {
                try fm.moveItem(at: staged, to: currentApp)
            } catch {
                try? fm.moveItem(at: backup, to: currentApp)
                try? fm.removeItem(at: staged)
                return "새 버전으로 교체하지 못했습니다: \(error.localizedDescription)"
            }
            try? fm.removeItem(at: backup)
        } catch {
            try? fm.removeItem(at: staged)
            return "새 버전을 복사하지 못했습니다: \(error.localizedDescription)"
        }

        log("v\(info.version) 업데이트 설치 완료, 새 버전으로 재시작함")
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/usr/bin/open")
        p.arguments = ["-n", currentApp.path]
        p.standardOutput = FileHandle.nullDevice
        p.standardError = FileHandle.nullDevice
        try? p.run()
        return nil
    }
}

let updater = Updater()

let syncSession: URLSession = {
    let cfg = URLSessionConfiguration.ephemeral
    cfg.timeoutIntervalForRequest = 4
    cfg.timeoutIntervalForResource = 10
    cfg.httpShouldSetCookies = false
    cfg.requestCachePolicy = .reloadIgnoringLocalCacheData
    return URLSession(configuration: cfg)
}()

func broadcastSync(kind: String, body: Data, hash: String, url: String) {
    guard tailscale.problem == nil, let id = tailscale.identity else { return }
    let peers = tailscale.peers
    guard !peers.isEmpty else { return }
    for peer in peers {
        guard let dest = URL(string: "https://\(peer):\(publicPort)/sync") else { continue }
        var req = URLRequest(url: dest)
        req.httpMethod = "POST"
        req.httpBody = body
        req.setValue("1", forHTTPHeaderField: "X-Copypaste-Sync")
        req.setValue(kind, forHTTPHeaderField: "X-Copypaste-Kind")
        req.setValue(hash, forHTTPHeaderField: "X-Copypaste-Hash")
        req.setValue(url, forHTTPHeaderField: "X-Copypaste-Url")
        req.setValue(id.host, forHTTPHeaderField: "X-Copypaste-From")
        req.setValue("application/octet-stream", forHTTPHeaderField: "Content-Type")
        syncSession.dataTask(with: req) { _, _, _ in }.resume()
    }
}

func pctEncode(_ s: String) -> String {
    var allowed = CharacterSet.alphanumerics
    allowed.insert(charactersIn: "-._~")
    return s.addingPercentEncoding(withAllowedCharacters: allowed) ?? s
}

func link(for s: Share) -> String? {
    guard tailscale.problem == nil, let id = tailscale.identity else { return nil }
    return "https://\(id.host):\(publicPort)/s/\(s.token)/\(pctEncode(s.name))"
}

// MARK: - HTTP 서버

func htmlEscape(_ s: String) -> String {
    s.replacingOccurrences(of: "&", with: "&amp;").replacingOccurrences(of: "<", with: "&lt;")
        .replacingOccurrences(of: ">", with: "&gt;").replacingOccurrences(of: "\"", with: "&quot;")
}

func remainingText(for s: Share) -> String {
    let left = Int(s.expires.timeIntervalSinceNow)
    return left >= 3600 ? "\(left / 3600)시간 남음" : "\(max(left / 60, 1))분 남음"
}

func indexPage() -> String {
    let fmt = ByteCountFormatter()
    var rows = ""
    for s in store.all() {
        var detail: String
        switch s.resolvedKind {
        case "text":
            let size = store.blobURL(for: s).flatMap { (try? FileManager.default.attributesOfItem(atPath: $0.path)[.size] as? NSNumber)?.int64Value }
            detail = "텍스트" + (size.map { " · " + fmt.string(fromByteCount: $0) } ?? "")
        case "image":
            let size = store.blobURL(for: s).flatMap { (try? FileManager.default.attributesOfItem(atPath: $0.path)[.size] as? NSNumber)?.int64Value }
            detail = "이미지" + (size.map { " · " + fmt.string(fromByteCount: $0) } ?? "")
        default:
            if s.isArchive {
                detail = s.paths.count == 1 ? "폴더" : "\(s.paths.count)개 항목"
            } else {
                let size = (try? FileManager.default.attributesOfItem(atPath: s.paths[0])[.size] as? NSNumber)?.int64Value
                detail = size.map { fmt.string(fromByteCount: $0) } ?? "파일 없음"
            }
        }
        detail += " · " + remainingText(for: s)
        rows += "<li><a href=\"/s/\(s.token)/\(pctEncode(s.name))\">\(htmlEscape(s.displayTitle))</a><span>\(htmlEscape(detail))</span></li>\n"
    }
    if rows.isEmpty { rows = "<li class=\"empty\">아직 공유한 항목이 없습니다. 파일·이미지·텍스트를 복사해 보세요.</li>" }
    let host = htmlEscape(tailscale.identity?.host ?? Host.current().localizedName ?? "")
    return """
    <!doctype html><html lang="ko"><head><meta charset="utf-8">
    <meta name="viewport" content="width=device-width,initial-scale=1">
    <title>copypaste</title>
    <style>
    :root{color-scheme:light dark}
    body{font:16px/1.5 -apple-system,system-ui,sans-serif;max-width:680px;margin:48px auto;padding:0 16px}
    h1{font-size:20px;margin:0}p{margin:4px 0 24px;opacity:.6;font-size:14px}
    ul{list-style:none;padding:0;margin:0}
    li{display:flex;justify-content:space-between;gap:16px;padding:12px 0;border-top:1px solid color-mix(in srgb,currentColor 15%,transparent)}
    a{word-break:break-all;text-decoration:none;color:#0a84ff}a:hover{text-decoration:underline}
    span{flex:none;opacity:.6;font-size:14px}.empty{opacity:.6}
    </style></head><body>
    <h1>copypaste</h1><p>\(host)에서 최근 복사한 항목</p>
    <ul>
    \(rows)</ul></body></html>
    """
}

func textViewerPage(_ s: Share, _ bodyText: String, _ byteCount: Int64, _ nonce: String) -> String {
    let fmt = ByteCountFormatter()
    let meta = "텍스트 · \(fmt.string(fromByteCount: byteCount)) · \(remainingText(for: s))"
    return """
    <!doctype html><html lang="ko"><head><meta charset="utf-8">
    <meta name="viewport" content="width=device-width,initial-scale=1">
    <title>\(htmlEscape(s.displayTitle)) — copypaste</title>
    <style>
    :root{color-scheme:light dark}
    body{font:16px/1.5 -apple-system,system-ui,sans-serif;max-width:820px;margin:36px auto;padding:0 16px}
    .top{display:flex;justify-content:space-between;align-items:center;gap:12px;flex-wrap:wrap;margin-bottom:16px}
    .back{text-decoration:none;color:#0a84ff;font-size:14px}.back:hover{text-decoration:underline}
    .meta{opacity:.6;font-size:14px;margin:4px 0 0}
    .actions{display:flex;gap:8px;flex-wrap:wrap}
    .btn{font:inherit;font-size:14px;padding:7px 14px;border-radius:8px;border:1px solid color-mix(in srgb,currentColor 20%,transparent);background:transparent;color:inherit;text-decoration:none;cursor:pointer}
    .btn.primary{background:#0a84ff;border-color:#0a84ff;color:#fff}
    .btn:hover{opacity:.85}
    pre{margin:0;padding:16px;border-radius:10px;border:1px solid color-mix(in srgb,currentColor 15%,transparent);background:color-mix(in srgb,currentColor 4%,transparent);font:14px/1.6 ui-monospace,SFMono-Regular,Menlo,Consolas,monospace;white-space:pre-wrap;word-break:break-word;overflow-x:auto}
    </style></head><body>
    <div class="top">
      <div><a class="back" href="/">← 목록</a><div class="meta">\(htmlEscape(meta))</div></div>
      <div class="actions">
        <button id="copyBtn" class="btn primary" type="button">텍스트 복사</button>
        <a class="btn" href="?download=1">다운로드</a>
        <a class="btn" href="?raw=1">원본</a>
      </div>
    </div>
    <pre id="content">\(htmlEscape(bodyText))</pre>
    <script nonce="\(nonce)">
    document.getElementById('copyBtn').addEventListener('click', async function() {
      var btn = this;
      var text = document.getElementById('content').textContent;
      try {
        await navigator.clipboard.writeText(text);
      } catch (e) {
        var ta = document.createElement('textarea');
        ta.value = text;
        document.body.appendChild(ta);
        ta.select();
        document.execCommand('copy');
        document.body.removeChild(ta);
      }
      var orig = btn.textContent;
      btn.textContent = '복사됨 ✓';
      setTimeout(function() { btn.textContent = orig; }, 1500);
    });
    </script></body></html>
    """
}

func imageViewerPage(_ s: Share, _ byteCount: Int64, _ nonce: String) -> String {
    let fmt = ByteCountFormatter()
    let meta = "\(s.displayTitle) · \(fmt.string(fromByteCount: byteCount)) · \(remainingText(for: s))"
    return """
    <!doctype html><html lang="ko"><head><meta charset="utf-8">
    <meta name="viewport" content="width=device-width,initial-scale=1">
    <title>\(htmlEscape(s.displayTitle)) — copypaste</title>
    <style>
    :root{color-scheme:light dark}
    body{font:16px/1.5 -apple-system,system-ui,sans-serif;max-width:960px;margin:36px auto;padding:0 16px}
    .top{display:flex;justify-content:space-between;align-items:center;gap:12px;flex-wrap:wrap;margin-bottom:16px}
    .back{text-decoration:none;color:#0a84ff;font-size:14px}.back:hover{text-decoration:underline}
    .meta{opacity:.6;font-size:14px;margin:4px 0 0}
    .actions{display:flex;gap:8px;flex-wrap:wrap}
    .btn{font:inherit;font-size:14px;padding:7px 14px;border-radius:8px;border:1px solid color-mix(in srgb,currentColor 20%,transparent);background:transparent;color:inherit;text-decoration:none;cursor:pointer}
    .btn.primary{background:#0a84ff;border-color:#0a84ff;color:#fff}
    .btn:hover{opacity:.85}
    .frame{display:flex;justify-content:center;align-items:center;padding:16px;border-radius:10px;border:1px solid color-mix(in srgb,currentColor 15%,transparent);background-image:linear-gradient(45deg,color-mix(in srgb,currentColor 7%,transparent) 25%,transparent 25%),linear-gradient(-45deg,color-mix(in srgb,currentColor 7%,transparent) 25%,transparent 25%),linear-gradient(45deg,transparent 75%,color-mix(in srgb,currentColor 7%,transparent) 75%),linear-gradient(-45deg,transparent 75%,color-mix(in srgb,currentColor 7%,transparent) 75%);background-size:16px 16px;background-position:0 0,0 8px,8px -8px,-8px 0}
    img{max-width:100%;max-height:75vh;height:auto;border-radius:4px;display:block}
    </style></head><body>
    <div class="top">
      <div><a class="back" href="/">← 목록</a><div class="meta">\(htmlEscape(meta))</div></div>
      <div class="actions">
        <button id="copyImgBtn" class="btn primary" type="button">이미지 복사</button>
        <a class="btn" href="?download=1">다운로드</a>
        <a class="btn" href="?raw=1">원본</a>
      </div>
    </div>
    <div class="frame"><img src="?raw=1" alt="\(htmlEscape(s.displayTitle))"></div>
    <script nonce="\(nonce)">
    document.getElementById('copyImgBtn').addEventListener('click', async function() {
      var btn = this;
      var orig = btn.textContent;
      try {
        var res = await fetch('?raw=1');
        var blob = await res.blob();
        await navigator.clipboard.write([new ClipboardItem({ 'image/png': blob })]);
        btn.textContent = '복사됨 ✓';
      } catch (e) {
        btn.textContent = '우클릭으로 복사하세요';
      }
      setTimeout(function() { btn.textContent = orig; }, 1800);
    });
    </script></body></html>
    """
}

final class Conn {
    let c: NWConnection
    let q: DispatchQueue
    var buf = Data()
    var what = ""  // 로그용: "파일명 <- 요청 기기 주소"
    var gotRequest = false
    static let lock = NSLock()
    static var active = 0
    static let maxActive = 32

    init(_ c: NWConnection) {
        self.c = c
        q = DispatchQueue(label: "copypaste.conn")
    }

    func start() {
        Conn.lock.lock()
        let tooMany = Conn.active >= Conn.maxActive
        if !tooMany { Conn.active += 1 }
        Conn.lock.unlock()
        if tooMany { return c.cancel() }
        var released = false
        c.stateUpdateHandler = { state in
            switch state {
            case .cancelled, .failed:
                if !released { released = true; Conn.lock.lock(); Conn.active -= 1; Conn.lock.unlock() }
                if case .failed = state { self.c.cancel() }
            default: break
            }
        }
        c.start(queue: q)
        // 요청 헤더를 10초 안에 보내지 않는 연결은 끊는다.
        q.asyncAfter(deadline: .now() + 10) { if !self.gotRequest { self.c.cancel() } }
        read()
    }

    private func read() {
        c.receive(minimumIncompleteLength: 1, maximumLength: 16384) { data, _, done, err in
            if let data { self.buf.append(data) }
            if let r = self.buf.range(of: Data("\r\n\r\n".utf8)) {
                self.gotRequest = true
                let headerRaw = String(decoding: self.buf[..<r.lowerBound], as: UTF8.self)
                let rest = Data(self.buf[r.upperBound...])
                self.buf.removeAll(keepingCapacity: false)
                self.handle(headerRaw, rest)
            } else if done || err != nil || self.buf.count > 65536 {
                self.c.cancel()
            } else {
                self.read()
            }
        }
    }

    private func readBody(_ body: Data, expected: Int, then: @escaping (Data) -> Void) {
        if body.count >= expected {
            return then(Data(body.prefix(expected)))
        }
        c.receive(minimumIncompleteLength: 1, maximumLength: min(65536, expected - body.count)) { data, _, done, err in
            var next = body
            if let data { next.append(data) }
            if next.count >= expected {
                then(Data(next.prefix(expected)))
            } else if done || err != nil {
                self.c.cancel()
            } else {
                self.readBody(next, expected: expected, then: then)
            }
        }
    }

    private func send(_ d: Data, then: @escaping () -> Void) {
        c.send(content: d, completion: .contentProcessed { err in
            if err != nil { self.c.cancel() } else { then() }
        })
    }

    private func close() {
        c.send(content: nil, contentContext: .finalMessage, isComplete: true,
               completion: .contentProcessed { _ in self.c.cancel() })
    }

    private func header(_ status: String, _ fields: [(String, String)], csp: String = "default-src 'none'; style-src 'unsafe-inline'") -> Data {
        var s = "HTTP/1.1 \(status)\r\n"
        for (k, v) in fields + [("Connection", "close"), ("X-Content-Type-Options", "nosniff"), ("Cache-Control", "private, no-store"),
                                     ("Content-Security-Policy", csp),
                                     ("Referrer-Policy", "no-referrer")] {
            s += "\(k): \(v)\r\n"
        }
        return Data((s + "\r\n").utf8)
    }

    private func text(_ status: String, _ body: String, type: String = "text/plain; charset=utf-8", headOnly: Bool = false, csp: String = "default-src 'none'; style-src 'unsafe-inline'") {
        let b = Data(body.utf8)
        var d = header(status, [("Content-Type", type), ("Content-Length", "\(b.count)")], csp: csp)
        if !headOnly { d.append(b) }
        send(d) { self.close() }
    }

    private func handle(_ raw: String, _ initialBody: Data) {
        let lines = raw.components(separatedBy: "\r\n")
        let parts = lines[0].split(separator: " ")
        guard parts.count >= 2 else { return text("400 Bad Request", "bad request\n") }
        let method = String(parts[0])
        var headers: [String: String] = [:]
        for l in lines.dropFirst() {
            guard let i = l.firstIndex(of: ":") else { continue }
            headers[l[..<i].lowercased()] = l[l.index(after: i)...].trimmingCharacters(in: .whitespaces)
        }
        guard method == "GET" || method == "HEAD" || method == "POST" else {
            return text("405 Method Not Allowed", "method not allowed\n")
        }
        let headOnly = method == "HEAD"

        // 접근 통제 (모두 통과해야 함, 확인할 수 없으면 거부):
        // 1) Host가 이 기기의 tailnet 주소여야 한다 -> 웹페이지의 DNS 리바인딩/로컬 포트 직접 접근 차단
        // 2) tailscale serve가 붙여 주는 Tailscale-User-Login이 이 기기 소유 계정과 같아야 한다
        //    -> 같은 tailnet의 다른 사용자, 공유받은 기기, 태그 기기 차단
        guard let id = tailscale.identity, !id.login.isEmpty else {
            return text("503 Service Unavailable", "Tailscale 계정을 아직 확인하지 못했습니다.\n", headOnly: headOnly)
        }
        guard headers["host"]?.lowercased() == "\(id.host):\(publicPort)".lowercased(),
              headers["tailscale-user-login"]?.lowercased() == id.login.lowercased() else {
            return text("403 Forbidden", "이 기기의 소유 계정으로 Tailscale을 통해서만 접근할 수 있습니다.\n", headOnly: headOnly)
        }

        let targetParts = parts[1].split(separator: "?", maxSplits: 1, omittingEmptySubsequences: false)
        let path = String(targetParts[0])
        let query = targetParts.count > 1 ? String(targetParts[1]) : ""
        let queryItems = Set(query.split(separator: "&").map(String.init))
        let wantRaw = queryItems.contains("raw=1")
        let wantDownload = queryItems.contains("download=1")
        let acceptsHTML = (headers["accept"] ?? "").lowercased().contains("text/html")

        var comps = path.split(separator: "/").map(String.init)
        // 3) tailscale serve가 붙이는 비밀 경로로 들어온 요청만 받는다 -> 로컬 포트로 직접 온 요청 차단
        guard comps.first == upstreamSecret else {
            return text("404 Not Found", "not found\n", headOnly: headOnly)
        }
        comps.removeFirst()

        if method == "POST" {
            guard comps.count == 1, comps[0] == "sync" else {
                return text("405 Method Not Allowed", "method not allowed\n")
            }
            return handleSync(headers, initialBody)
        }
        if comps.isEmpty {
            return text("200 OK", indexPage(), type: "text/html; charset=utf-8", headOnly: headOnly)
        }
        guard comps.count >= 2, comps[0] == "s", let share = store.get(comps[1]) else {
            return text("404 Not Found", "링크가 없거나 만료되었습니다.\n", headOnly: headOnly)
        }
        let peer = (headers["x-forwarded-for"] ?? "?").filter { $0.isHexDigit || ".:, ".contains($0) }.prefix(64)
        what = "\(share.displayTitle) <- \(peer)"

        let kind = share.resolvedKind
        if kind == "text" || kind == "image" {
            guard let blobURL = store.blobURL(for: share), FileManager.default.fileExists(atPath: blobURL.path),
                  let size = (try? FileManager.default.attributesOfItem(atPath: blobURL.path)[.size] as? NSNumber)?.int64Value else {
                return text("404 Not Found", "링크가 없거나 만료되었습니다.\n", headOnly: headOnly)
            }
            if !headOnly { log("열람/다운로드: \(what)") }
            let disposition: (String, String)? = wantDownload
                ? ("Content-Disposition", "attachment; filename*=UTF-8''\(pctEncode(share.name))")
                : nil
            if kind == "text" {
                if !wantRaw && !wantDownload && acceptsHTML {
                    guard let data = try? Data(contentsOf: blobURL) else {
                        return text("500 Internal Server Error", "내용을 읽지 못했습니다.\n", headOnly: headOnly)
                    }
                    let nonce = randomToken(24)
                    let html = textViewerPage(share, String(decoding: data, as: UTF8.self), size, nonce)
                    return text("200 OK", html, type: "text/html; charset=utf-8", headOnly: headOnly,
                                csp: "default-src 'none'; style-src 'unsafe-inline'; script-src 'nonce-\(nonce)'")
                }
                return sendFile(blobURL.path, disposition, headers["range"], headOnly, contentType: "text/plain; charset=utf-8")
            } else {
                if !wantRaw && !wantDownload && acceptsHTML {
                    let nonce = randomToken(24)
                    let html = imageViewerPage(share, size, nonce)
                    return text("200 OK", html, type: "text/html; charset=utf-8", headOnly: headOnly,
                                csp: "default-src 'none'; style-src 'unsafe-inline'; img-src 'self'; connect-src 'self'; script-src 'nonce-\(nonce)'")
                }
                return sendFile(blobURL.path, disposition, headers["range"], headOnly, contentType: "image/png")
            }
        }

        // 복사한 뒤에 경로가 민감한 곳을 가리키도록 바뀌었을 수 있으므로(심볼릭 링크 등) 보낼 때 다시 확인한다.
        guard !share.paths.contains(where: isSensitive) else {
            return text("404 Not Found", "링크가 없거나 만료되었습니다.\n", headOnly: headOnly)
        }
        guard share.paths.allSatisfy({ FileManager.default.fileExists(atPath: $0) }) else {
            return text("404 Not Found", "원본 파일이 이동되었거나 삭제되었습니다.\n", headOnly: headOnly)
        }
        if !headOnly { log("다운로드 시작: \(what)") }
        let disposition = ("Content-Disposition", "attachment; filename*=UTF-8''\(pctEncode(share.name))")
        if share.isArchive {
            sendArchive(share, disposition, headOnly)
        } else {
            sendFile(share.paths[0], disposition, headers["range"], headOnly)
        }
    }

    private func handleSync(_ headers: [String: String], _ initialBody: Data) {
        guard headers["x-copypaste-sync"] == "1" else {
            return text("403 Forbidden", "forbidden\n")
        }
        let kind = headers["x-copypaste-kind"] ?? ""
        let maxLen: Int
        switch kind {
        case "text": maxLen = syncMaxTextBytes
        case "image": maxLen = syncMaxImageBytes
        case "link": maxLen = syncMaxLinkBytes
        default: return text("400 Bad Request", "invalid kind\n")
        }
        guard let lenStr = headers["content-length"], let contentLen = Int(lenStr), contentLen > 0, contentLen <= maxLen else {
            return text("413 Payload Too Large", "payload too large\n")
        }
        let hash = headers["x-copypaste-hash"] ?? ""
        let shareURL = headers["x-copypaste-url"] ?? ""
        let fromHost = String((headers["x-copypaste-from"] ?? "?").prefix(128))
        var done = false
        q.asyncAfter(deadline: .now() + 15) { if !done { self.c.cancel() } }
        readBody(initialBody, expected: contentLen) { body in
            done = true
            if kind == "image", !body.starts(with: pngMagic) {
                return self.text("400 Bad Request", "invalid png\n")
            }
            if kind == "link" {
                let s = String(decoding: body, as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines)
                guard s.hasPrefix("https://") else { return self.text("400 Bad Request", "invalid url\n") }
            }
            if kind == "text" {
                let s = String(decoding: body, as: UTF8.self)
                if isSensitiveText(s) { return self.text("204 No Content", "") }
            }
            DispatchQueue.main.async {
                delegate.applyRemoteSync(kind: kind, body: body, hash: hash, url: shareURL, from: fromHost)
            }
            self.text("204 No Content", "")
        }
    }

    private func sendFile(_ path: String, _ disposition: (String, String)?, _ range: String?, _ headOnly: Bool, contentType: String = "application/octet-stream") {
        guard let fh = FileHandle(forReadingAtPath: path),
              let size = (try? FileManager.default.attributesOfItem(atPath: path)[.size] as? NSNumber)?.uint64Value else {
            return text("403 Forbidden", "파일을 읽을 수 없습니다. 이 Mac에서 copypaste의 폴더 접근 권한을 확인하세요.\n", headOnly: headOnly)
        }
        var start: UInt64 = 0
        var end: UInt64 = size == 0 ? 0 : size - 1
        var partial = false
        if let range, range.hasPrefix("bytes="), !range.contains(","), size > 0 {
            let r = range.dropFirst(6).split(separator: "-", omittingEmptySubsequences: false)
            if r.count == 2 {
                if r[0].isEmpty, let n = UInt64(r[1]), n > 0 {
                    start = size > n ? size - n : 0
                    partial = true
                } else if let a = UInt64(r[0]) {
                    start = a
                    if let b = UInt64(r[1]) { end = min(b, size - 1) }
                    partial = true
                }
            }
            if partial && (start > end || start >= size) {
                try? fh.close()
                send(header("416 Range Not Satisfiable", [("Content-Range", "bytes */\(size)"), ("Content-Length", "0")])) { self.close() }
                return
            }
        }
        let length = size == 0 ? 0 : end - start + 1
        var fields = [("Content-Type", contentType), ("Content-Length", "\(length)"),
                      ("Accept-Ranges", "bytes")]
        if let disposition { fields.append(disposition) }
        if partial { fields.append(("Content-Range", "bytes \(start)-\(end)/\(size)")) }
        send(header(partial ? "206 Partial Content" : "200 OK", fields)) {
            if headOnly || length == 0 { try? fh.close(); return self.close() }
            try? fh.seek(toOffset: start)
            self.pump(fh, length)
        }
    }

    private func pump(_ fh: FileHandle, _ remaining: UInt64) {
        let n = Int(min(remaining, 1 << 20))
        guard n > 0, let chunk = try? fh.read(upToCount: n), !chunk.isEmpty else {
            try? fh.close()
            log(remaining == 0 ? "다운로드 완료: \(what)" : "다운로드 중단(파일 읽기 실패): \(what)")
            return close()
        }
        c.send(content: chunk, completion: .contentProcessed { err in
            if err != nil {
                try? fh.close()
                log("다운로드 중단(연결 끊김): \(self.what)")
                self.c.cancel()
            } else { self.pump(fh, remaining - UInt64(chunk.count)) }
        })
    }

    /// 폴더나 여러 파일은 받는 순간 zip으로 묶어 흘려보낸다 (디스크에 임시 파일을 만들지 않음).
    private func sendArchive(_ share: Share, _ disposition: (String, String), _ headOnly: Bool) {
        let fields = [("Content-Type", "application/zip"), ("Transfer-Encoding", "chunked"), disposition]
        if headOnly { return send(header("200 OK", fields)) { self.close() } }

        let parents = Set(share.paths.map { ($0 as NSString).deletingLastPathComponent })
        let cwd: String
        let names: [String]
        if parents.count == 1 {
            cwd = parents.first!
            names = share.paths.map { "./" + ($0 as NSString).lastPathComponent }
        } else {
            cwd = "/"
            names = share.paths.map { "." + $0 }
        }
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/usr/bin/zip")
        // 이름은 모두 "./"로 시작하므로 옵션으로 해석되지 않는다. 폴더 안의 민감한 파일은 제외한다.
        p.arguments = ["-r", "-q", "-y", "-"] + names + ["-x"] + zipExcludes
        p.currentDirectoryURL = URL(fileURLWithPath: cwd)
        let out = Pipe()
        p.standardOutput = out
        p.standardError = FileHandle.nullDevice
        do { try p.run() } catch { return text("500 Internal Server Error", "zip 실행 실패\n") }
        send(header("200 OK", fields)) { self.pumpZip(p, out.fileHandleForReading) }
    }

    private func pumpZip(_ p: Process, _ fh: FileHandle) {
        let chunk = fh.availableData
        if chunk.isEmpty {
            p.waitUntilExit()
            log(p.terminationStatus == 0 ? "다운로드 완료: \(what)" : "다운로드 중단(zip 오류 \(p.terminationStatus)): \(what)")
            return send(Data("0\r\n\r\n".utf8)) { self.close() }
        }
        var framed = Data("\(String(chunk.count, radix: 16))\r\n".utf8)
        framed.append(chunk)
        framed.append(Data("\r\n".utf8))
        c.send(content: framed, completion: .contentProcessed { err in
            if err != nil { p.terminate(); self.c.cancel() } else { self.pumpZip(p, fh) }
        })
    }
}

func startServer() throws -> NWListener {
    let params = NWParameters.tcp
    params.allowLocalEndpointReuse = true
    params.requiredLocalEndpoint = .hostPort(host: "127.0.0.1", port: NWEndpoint.Port(rawValue: localPort)!)
    let l = try NWListener(using: params)
    l.newConnectionHandler = { Conn($0).start() }
    l.stateUpdateHandler = { state in
        if case .failed(let e) = state {
            log("서버 실패: \(e)")
            exit(1)
        }
    }
    l.start(queue: .global())
    return l
}

// MARK: - 클립보드 감시 + 메뉴 막대

/// 복사만으로 공유되면 곤란한 것들. 이런 파일은 복사해도 링크를 만들지 않는다.
/// 심볼릭 링크는 실제 위치로 풀어서 판단하고, 대소문자를 구분하지 않는다.
let sensitiveDirs = [".ssh", ".gnupg", ".aws", ".azure", ".kube", ".docker", ".config/gcloud", ".config/gh",
                     ".password-store", "Library/Keychains", "Library/Cookies",
                     "Library/Application Support/copypaste"]
let sensitiveNames: Set<String> = [".env", ".netrc", ".npmrc", ".pypirc", ".git-credentials", ".pgpass", "credentials.json"]
let sensitivePrefixes = [".env.", "id_rsa", "id_dsa", "id_ecdsa", "id_ed25519"]
let sensitiveExtensions: Set<String> = ["pem", "p12", "pfx", "keychain", "keychain-db", "kdbx", "ovpn"]

func isSensitive(_ rawPath: String) -> Bool {
    let path = URL(fileURLWithPath: rawPath).resolvingSymlinksInPath().path.lowercased()
    let home = URL(fileURLWithPath: NSHomeDirectory()).resolvingSymlinksInPath().path.lowercased()
    func contains(_ outer: String, _ inner: String) -> Bool {
        outer == inner || inner.hasPrefix(outer == "/" ? "/" : outer + "/")
    }
    // 홈 폴더 자체나 그 상위 폴더 전체
    if contains(path, home) { return true }
    for d in sensitiveDirs {
        let full = home + "/" + d.lowercased()
        // 민감한 폴더 안이거나, 민감한 폴더를 통째로 품은 상위 폴더(~/Library, ~/.config 등)
        if contains(full, path) || contains(path, full) { return true }
    }
    let name = (path as NSString).lastPathComponent
    // .key 는 개인 키일 수도, Keynote 문서일 수도 있다. Keynote(zip 형식 또는 폴더)만 통과시킨다.
    if (name as NSString).pathExtension == "key" {
        var isDir: ObjCBool = false
        FileManager.default.fileExists(atPath: path, isDirectory: &isDir)
        let magic = isDir.boolValue ? nil : FileHandle(forReadingAtPath: path).flatMap { try? $0.read(upToCount: 2) }
        if !isDir.boolValue && magic != Data("PK".utf8) { return true }
    }
    return sensitiveNames.contains(name) || sensitivePrefixes.contains(where: name.hasPrefix)
        || sensitiveExtensions.contains((name as NSString).pathExtension)
}

/// 폴더를 zip으로 묶을 때 안에 들어 있는 민감한 파일을 빼는 패턴.
let zipExcludes: [String] = sensitiveNames.sorted().map { "*/" + $0 }
    + sensitivePrefixes.map { "*/" + $0 + "*" }
    + sensitiveExtensions.sorted().map { "*." + $0 }
    + ["*/.ssh/*", "*/.gnupg/*", "*/.aws/*", "*/.kube/*"]

final class App: NSObject, NSApplicationDelegate, NSMenuDelegate {
    var statusItem: NSStatusItem!
    var listener: NWListener?
    var lastChange = NSPasteboard.general.changeCount
    var paused = false

    func applicationDidFinishLaunching(_ n: Notification) {
        guard checkLocation() else { return }
        migrateLegacyInstall()
        guard ensureSingleInstance() else { return }

        do { listener = try startServer() } catch {
            log("포트 \(localPort)를 열 수 없음: \(error)")
            alert("Copypaste를 시작할 수 없습니다",
                  "로컬 포트 \(localPort)를 다른 프로그램이 쓰고 있습니다.\n터미널에서 다음을 실행한 뒤 다시 여세요:\n\ndefaults write com.copypaste.agent localPort -int 48800")
            return NSApp.terminate(nil)
        }
        log("시작: Copypaste \(appVersion)")
        if #available(macOS 15.4, *) {
            // 시스템 설정 > 개인정보 보호 및 보안 > "다른 앱에서 붙여넣기"의 현재 값
            let names: [NSPasteboard.AccessBehavior: String] = [.default: "default", .ask: "ask", .alwaysAllow: "alwaysAllow", .alwaysDeny: "alwaysDeny"]
            log("클립보드 접근 설정: \(names[NSPasteboard.general.accessBehavior] ?? "unknown")")
        }

        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        refreshIcon()
        tailscale.setup()
        let menu = NSMenu()
        menu.delegate = self
        statusItem.menu = menu

        let t = Timer(timeInterval: 0.4, repeats: true) { _ in self.checkPasteboard() }
        t.tolerance = 0.2 // 시스템이 깨우는 시점을 다른 작업과 묶을 수 있게 해 전력 소모를 줄인다
        RunLoop.main.add(t, forMode: .common)

        launchedIdentity = executableIdentity()
        let u = Timer(timeInterval: 5, repeats: true) { _ in self.checkForReplacement() }
        u.tolerance = 2
        RunLoop.main.add(u, forMode: .common)

        updater.startPeriodicChecks()
        firstRunSetup()
    }

    func alert(_ title: String, _ text: String, buttons: [String] = ["확인"]) -> NSApplication.ModalResponse {
        let a = NSAlert()
        a.messageText = title
        a.informativeText = text
        buttons.forEach { a.addButton(withTitle: $0) }
        NSApp.activate(ignoringOtherApps: true)
        return a.runModal()
    }

    /// 디스크 이미지 안이나 임시 격리 위치에서 실행하면 자동 실행 등록이 깨지므로 먼저 옮기게 한다.
    func checkLocation() -> Bool {
        let path = Bundle.main.bundlePath
        guard path.hasPrefix("/Volumes/") || path.contains("/AppTranslocation/") else { return true }
        _ = alert("먼저 응용 프로그램 폴더로 옮겨 주세요",
                  "Copypaste 아이콘을 응용 프로그램(Applications) 폴더로 끌어다 놓은 뒤, 그곳에서 열어 주세요.")
        NSApp.terminate(nil)
        return false
    }

    /// 예전 방식(install.sh가 만든 LaunchAgent와 ~/Applications 사본)을 정리한다.
    func migrateLegacyInstall() {
        let fm = FileManager.default
        guard Bundle.main.bundlePath != legacyAppPath else { return }
        if fm.fileExists(atPath: legacyAgentPlist) {
            let p = Process()
            p.executableURL = URL(fileURLWithPath: "/bin/launchctl")
            p.arguments = ["bootout", "gui/\(getuid())/com.copypaste.agent"]
            p.standardOutput = FileHandle.nullDevice
            p.standardError = FileHandle.nullDevice
            try? p.run()
            p.waitUntilExit()
            try? fm.removeItem(atPath: legacyAgentPlist)
            log("예전 자동 실행 설정을 정리함")
        }
        if fm.fileExists(atPath: legacyAppPath) { try? fm.removeItem(atPath: legacyAppPath) }
    }

    /// 먼저 떠 있던 Copypaste(업데이트 전 버전)는 내리고 이어받는다. 나보다 늦게 뜬 것이 있으면 내가 물러난다.
    func ensureSingleInstance() -> Bool {
        let me = NSRunningApplication.current
        let myStart = me.launchDate ?? Date()
        func others() -> [NSRunningApplication] {
            NSRunningApplication.runningApplications(withBundleIdentifier: Bundle.main.bundleIdentifier ?? "com.copypaste.agent")
                .filter { $0.processIdentifier != me.processIdentifier }
        }
        func waitGone(_ tries: Int) -> Bool {
            for _ in 0..<tries where !others().isEmpty { usleep(200_000) }
            return others().isEmpty
        }
        if waitGone(5) { return true }
        if others().contains(where: { ($0.launchDate ?? .distantPast) >= myStart }) {
            NSApp.terminate(nil)
            return false
        }
        others().forEach { _ = $0.terminate() }
        if !waitGone(15) {
            others().forEach { _ = $0.forceTerminate() }
            if !waitGone(10) {
                NSApp.terminate(nil)
                return false
            }
        }
        log("먼저 실행 중이던 Copypaste를 종료하고 이어받음")
        return true
    }

    // MARK: 업데이트 감지

    var launchedIdentity: String?
    var pendingIdentity: String?

    /// 지금 디스크에 있는 실행 파일의 신원. 앱이 교체되면 달라진다.
    func executableIdentity() -> String? {
        guard let path = Bundle.main.executablePath else { return nil }
        var st = stat()
        guard stat(path, &st) == 0 else { return nil }
        return "\(st.st_ino)-\(st.st_mtimespec.tv_sec)-\(st.st_size)"
    }

    /// 복사가 끝나 서명이 온전한 앱인지 확인한다(복사 도중의 반쪽짜리 앱을 띄우지 않기 위해).
    func bundleIsIntact() -> Bool {
        var code: SecStaticCode?
        guard SecStaticCodeCreateWithPath(Bundle.main.bundleURL as CFURL, [], &code) == errSecSuccess, let code else { return false }
        return SecStaticCodeCheckValidity(code, [], nil) == errSecSuccess
    }

    /// 실행 중에 앱이 새 버전으로 덮어써지면 새 버전을 띄운다. 새 버전이 뜨면서 이 프로세스를 내린다.
    func checkForReplacement() {
        guard let id = executableIdentity(), id != launchedIdentity else { pendingIdentity = nil; return }
        guard id == pendingIdentity else { pendingIdentity = id; return } // 두 번 연속 같아야 복사가 끝난 것
        guard bundleIsIntact() else { return }
        launchedIdentity = id
        pendingIdentity = nil
        log("앱이 교체된 것을 감지해 새 버전을 실행함")
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/usr/bin/open")
        p.arguments = ["-n", Bundle.main.bundlePath]
        p.standardOutput = FileHandle.nullDevice
        p.standardError = FileHandle.nullDevice
        try? p.run()
    }

    var launchAtLogin: Bool {
        get { SMAppService.mainApp.status == .enabled }
        set {
            do { if newValue { try SMAppService.mainApp.register() } else { try SMAppService.mainApp.unregister() } }
            catch { log("로그인 시 자동 실행 설정 실패: \(error.localizedDescription)") }
        }
    }

    var syncEnabled: Bool {
        get {
            if let e = env["COPYPASTE_SYNC"]?.lowercased() {
                return e != "0" && e != "false" && e != "off"
            }
            if UserDefaults.standard.object(forKey: "syncEnabled") == nil { return true }
            return UserDefaults.standard.bool(forKey: "syncEnabled")
        }
        set {
            UserDefaults.standard.set(newValue, forKey: "syncEnabled")
        }
    }

    var recentRemoteHashes: [String: Date] = [:]

    func markRemoteHash(_ hash: String) {
        guard !hash.isEmpty else { return }
        let now = Date()
        recentRemoteHashes = recentRemoteHashes.filter { now.timeIntervalSince($0.value) < 15 }
        recentRemoteHashes[hash] = now
    }

    func isRecentRemoteHash(_ hash: String) -> Bool {
        guard !hash.isEmpty, let ts = recentRemoteHashes[hash] else { return false }
        return Date().timeIntervalSince(ts) < 15
    }

    func applyRemoteSync(kind: String, body: Data, hash: String, url: String, from: String) {
        guard !paused, syncEnabled else { return }
        let effectiveHash = hash.isEmpty ? sha256Hex(body) : hash
        if isRecentRemoteHash(effectiveHash) { return }
        markRemoteHash(effectiveHash)

        let pb = NSPasteboard.general
        let item = NSPasteboardItem()
        switch kind {
        case "text", "link":
            let str = String(decoding: body, as: UTF8.self)
            guard !str.isEmpty else { return }
            item.setString(str, forType: .string)
            item.setString("1", forType: markerType)
        case "image":
            item.setData(body, forType: .png)
            if let img = NSImage(data: body), let tiff = img.tiffRepresentation {
                item.setData(tiff, forType: .tiff)
            }
            if url.hasPrefix("https://") {
                item.setString(url, forType: .string)
            }
            item.setString("1", forType: markerType)
        default:
            return
        }
        pb.clearContents()
        pb.writeObjects([item])
        lastChange = pb.changeCount
        log("클립보드 수신(\(kind)): \(from)")
        setIcon("arrow.down.circle.fill")
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.2) { self.refreshIcon() }
    }

    /// 처음 실행할 때: 로그인 시 자동 실행을 켜고, 창이 없는 앱이라 어디 있는지 알려 준다.
    func firstRunSetup() {
        guard !UserDefaults.standard.bool(forKey: "didFirstRun") else { return }
        UserDefaults.standard.set(true, forKey: "didFirstRun")
        launchAtLogin = true
        _ = alert("Copypaste가 메뉴 막대에서 실행 중입니다",
                  "파일·이미지·텍스트를 복사(⌘C)하면 같은 Tailscale 계정의 기기에서만 열리는 공유 링크가 자동으로 만들어집니다.\n\n• 파일·이미지: 원본은 유지되고 텍스트 칸에 붙여넣으면 링크가 들어갑니다.\n• 텍스트: 원본 클립보드는 그대로 두고, 메뉴 막대의 최근 공유와 공유 목록 페이지에 링크가 등록됩니다.")
    }

    func refreshIcon() {
        guard statusItem != nil else { return }
        setIcon(tailscale.problem != nil ? "exclamationmark.triangle" : paused ? "pause.circle" : "link")
    }

    func setIcon(_ symbol: String) {
        statusItem.button?.image = NSImage(systemSymbolName: symbol, accessibilityDescription: "copypaste")
    }

    func flashCopiedIcon() {
        setIcon("checkmark.circle.fill")
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.2) { self.refreshIcon() }
    }

    func isOwnShareLink(_ text: String) -> Bool {
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard let id = tailscale.identity else { return false }
        let prefix = "https://\(id.host):\(publicPort)/"
        return trimmed.lowercased().hasPrefix(prefix.lowercased())
    }

    func checkPasteboard() {
        let pb = NSPasteboard.general
        guard pb.changeCount != lastChange else { return }
        lastChange = pb.changeCount
        let seen = pb.changeCount
        guard !paused, let items = pb.pasteboardItems, !items.isEmpty else { return }
        let allTypes = Set(items.flatMap { $0.types.map(\.rawValue) })
        // 우리가 이미 처리한 것, 비밀번호 관리자 등이 "기록하지 말라"고 표시한 것은 건드리지 않는다.
        if allTypes.contains(markerType.rawValue) ||
            allTypes.contains(where: { $0.hasPrefix("org.nspasteboard.") || $0.hasPrefix("com.agilebits.") }) {
            return
        }

        // 1) 순수한 파일 복사: 모든 항목이 fileURL을 가짐
        var paths: [String] = []
        var allFiles = true
        for it in items {
            if let s = it.string(forType: .fileURL), let u = URL(string: s), u.isFileURL,
               let p = (u as NSURL).filePathURL?.standardizedFileURL.path {
                paths.append(p)
            } else {
                allFiles = false
                break
            }
        }
        if allFiles && !paths.isEmpty {
            log("파일 복사 감지: \(paths.count)개")
            if let blocked = paths.first(where: isSensitive) {
                return log("민감한 경로라 공유하지 않음: \((blocked as NSString).lastPathComponent)")
            }
            if let problem = tailscale.problem { return log("링크를 만들지 않음: \(problem)") }

            // 파일 정보는 그대로 두고 텍스트만 링크로 바꾼다.
            // -> Finder에 붙여넣으면 파일, 텍스트 칸에 붙여넣으면 링크.
            // 원본 데이터를 하나라도 읽지 못하면 클립보드를 건드리지 않는다.
            let textTypes: Set<String> = ["public.utf8-plain-text", "public.utf16-plain-text",
                                          "public.utf16-external-plain-text", "NSStringPboardType"]
            var copied: [[(NSPasteboard.PasteboardType, Data)]] = []
            for it in items {
                var one: [(NSPasteboard.PasteboardType, Data)] = []
                for t in it.types where !textTypes.contains(t.rawValue) {
                    guard let d = it.data(forType: t) else { return log("클립보드 형식 \(t.rawValue)을 읽지 못해 그대로 둠") }
                    one.append((t, d))
                }
                copied.append(one)
            }
            guard pb.changeCount == seen else { return log("읽는 사이 클립보드가 바뀌어 건드리지 않음") }

            let share = store.add(paths: paths)
            guard let url = link(for: share) else { return }
            var rebuilt: [NSPasteboardItem] = []
            for (i, one) in copied.enumerated() {
                let n = NSPasteboardItem()
                for (t, d) in one { n.setData(d, forType: t) }
                if i == 0 {
                    n.setString(url, forType: .string)
                    n.setString("1", forType: markerType)
                }
                rebuilt.append(n)
            }
            pb.clearContents()
            pb.writeObjects(rebuilt)
            lastChange = pb.changeCount
            log("공유: \(share.name)")
            if syncEnabled {
                let linkData = Data(url.utf8)
                broadcastSync(kind: "link", body: linkData, hash: sha256Hex(linkData), url: url)
            }
            flashCopiedIcon()
            return
        }

        let plainText = pb.string(forType: .string)
        let hasNonEmptyText = plainText?.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty == false
        let hasRtf = allTypes.contains("public.rtf") || allTypes.contains("com.apple.flat-rtfd")

        // 2) 이미지 복사: PNG 또는 TIFF가 있고 서식 텍스트/일반 텍스트 복사가 아닌 경우
        if !hasRtf && !hasNonEmptyText && (allTypes.contains("public.png") || allTypes.contains("public.tiff")) {
            var pngData: Data? = pb.data(forType: .png)
            var width = 0
            var height = 0
            if let d = pngData, let rep = NSBitmapImageRep(data: d) {
                width = rep.pixelsWide
                height = rep.pixelsHigh
            } else if let tiff = pb.data(forType: .tiff), let rep = NSBitmapImageRep(data: tiff),
                      let converted = rep.representation(using: .png, properties: [:]) {
                pngData = converted
                width = rep.pixelsWide
                height = rep.pixelsHigh
            }
            guard let imgData = pngData, !imgData.isEmpty else { return }
            if imgData.count > maxImageShareBytes {
                return log("이미지가 너무 커서 공유하지 않음 (\(imgData.count) bytes)")
            }
            if let problem = tailscale.problem { return log("링크를 만들지 않음: \(problem)") }
            guard pb.changeCount == seen else { return }
            let imgHash = sha256Hex(imgData)
            if isRecentRemoteHash(imgHash) { return }

            guard let share = store.addImage(imgData, width: width, height: height),
                  let url = link(for: share) else { return }

            // 원본 이미지 데이터는 모두 유지하고 텍스트 슬롯에만 링크를 덧붙인다.
            let textTypes: Set<String> = ["public.utf8-plain-text", "public.utf16-plain-text",
                                          "public.utf16-external-plain-text", "NSStringPboardType"]
            var copied: [[(NSPasteboard.PasteboardType, Data)]] = []
            var canRewrite = true
            for it in items {
                var one: [(NSPasteboard.PasteboardType, Data)] = []
                for t in it.types where !textTypes.contains(t.rawValue) {
                    guard let d = it.data(forType: t) else {
                        canRewrite = false
                        break
                    }
                    one.append((t, d))
                }
                if !canRewrite { break }
                copied.append(one)
            }

            if canRewrite && pb.changeCount == seen {
                var rebuilt: [NSPasteboardItem] = []
                for (i, one) in copied.enumerated() {
                    let n = NSPasteboardItem()
                    for (t, d) in one { n.setData(d, forType: t) }
                    if i == 0 {
                        n.setString(url, forType: .string)
                        n.setString("1", forType: markerType)
                    }
                    rebuilt.append(n)
                }
                pb.clearContents()
                pb.writeObjects(rebuilt)
                lastChange = pb.changeCount
            }
            log("공유: \(share.displayTitle)")
            if syncEnabled {
                if imgData.count <= syncMaxImageBytes {
                    broadcastSync(kind: "image", body: imgData, hash: imgHash, url: url)
                } else {
                    let linkData = Data(url.utf8)
                    broadcastSync(kind: "link", body: linkData, hash: sha256Hex(linkData), url: url)
                }
            }
            flashCopiedIcon()
            return
        }

        // 3) 텍스트 복사: 원본 클립보드는 그대로 유지하고 공유 목록·메뉴에 링크만 자동 등록한다.
        if let txt = plainText, hasNonEmptyText {
            if isOwnShareLink(txt) { return }
            if isSensitiveText(txt) { return log("민감한 텍스트라 공유하지 않음") }
            let txtData = Data(txt.utf8)
            if txtData.count > maxTextShareBytes {
                return log("텍스트가 너무 커서 공유하지 않음 (\(txtData.count) bytes)")
            }
            if let problem = tailscale.problem { return log("링크를 만들지 않음: \(problem)") }
            guard pb.changeCount == seen else { return }
            let txtHash = sha256Hex(txtData)
            if isRecentRemoteHash(txtHash) { return }
            guard let share = store.addText(txt), let url = link(for: share) else { return }
            log("공유: \(share.displayTitle)")
            if syncEnabled {
                if txtData.count <= syncMaxTextBytes {
                    broadcastSync(kind: "text", body: txtData, hash: txtHash, url: url)
                } else {
                    let linkData = Data(url.utf8)
                    broadcastSync(kind: "link", body: linkData, hash: sha256Hex(linkData), url: url)
                }
            }
            flashCopiedIcon()
        }
    }

    func menuNeedsUpdate(_ menu: NSMenu) {
        menu.removeAllItems()
        if let problem = tailscale.problem {
            menu.addItem(withTitle: "⚠︎ " + problem, action: nil, keyEquivalent: "")
            menu.addItem(withTitle: "로그 보기", action: #selector(openLog), keyEquivalent: "").target = self
        } else {
            let host = tailscale.identity?.host ?? ""
            let peerCount = tailscale.peers.count
            let headerTitle = peerCount > 0 ? "\(host) (온라인 기기 \(peerCount)대)" : host
            menu.addItem(withTitle: headerTitle, action: nil, keyEquivalent: "")
        }
        menu.addItem(.separator())
        let shares = store.all().prefix(8)
        if shares.isEmpty {
            menu.addItem(withTitle: "파일·이미지·텍스트를 복사하면 링크가 만들어집니다", action: nil, keyEquivalent: "")
        } else {
            menu.addItem(withTitle: "최근 공유 (누르면 링크만 복사)", action: nil, keyEquivalent: "")
            for s in shares {
                let it = menu.addItem(withTitle: s.displayTitle, action: #selector(copyLink(_:)), keyEquivalent: "")
                it.target = self
                it.representedObject = s.token
            }
        }
        menu.addItem(.separator())
        let syncItem = menu.addItem(withTitle: "다른 기기와 클립보드 자동 동기화", action: #selector(toggleSync), keyEquivalent: "")
        syncItem.target = self
        syncItem.state = syncEnabled ? .on : .off
        let pause = menu.addItem(withTitle: "일시 정지", action: #selector(togglePause), keyEquivalent: "")
        pause.target = self
        pause.state = paused ? .on : .off
        menu.addItem(withTitle: "공유 목록 페이지 열기", action: #selector(openIndex), keyEquivalent: "").target = self
        menu.addItem(withTitle: "모든 공유 링크 끊기", action: #selector(clearAll), keyEquivalent: "").target = self
        menu.addItem(.separator())
        let login = menu.addItem(withTitle: "로그인 시 자동 실행", action: #selector(toggleLogin), keyEquivalent: "")
        login.target = self
        login.state = launchAtLogin ? .on : .off
        menu.addItem(withTitle: "Copypaste 제거…", action: #selector(uninstall), keyEquivalent: "").target = self
        if updater.busy {
            menu.addItem(withTitle: "업데이트 다운로드 중…", action: nil, keyEquivalent: "")
        } else if let avail = updater.available {
            menu.addItem(withTitle: "업데이트 가능 (v\(avail.version) 설치…)", action: #selector(installUpdate), keyEquivalent: "").target = self
        } else {
            menu.addItem(withTitle: "업데이트 확인…", action: #selector(checkUpdates), keyEquivalent: "").target = self
        }
        menu.addItem(withTitle: "버전 \(appVersion)", action: nil, keyEquivalent: "")
        menu.addItem(.separator())
        menu.addItem(withTitle: "종료", action: #selector(quit), keyEquivalent: "q").target = self
    }

    @objc func copyLink(_ sender: NSMenuItem) {
        guard let token = sender.representedObject as? String, let s = store.get(token), let url = link(for: s) else { return }
        let pb = NSPasteboard.general
        pb.clearContents()
        pb.setString(url, forType: .string)
        lastChange = pb.changeCount
    }

    @objc func toggleSync() { syncEnabled.toggle() }

    @objc func togglePause() {
        paused.toggle()
        refreshIcon()
    }

    @objc func openIndex() {
        guard let id = tailscale.identity, let u = URL(string: "https://\(id.host):\(publicPort)/") else { return }
        NSWorkspace.shared.open(u)
    }

    @objc func checkUpdates() { updater.check(manual: true) }

    @objc func installUpdate() {
        if let avail = updater.available { updater.promptAndInstall(avail) }
        else { updater.check(manual: true) }
    }

    @objc func toggleLogin() { launchAtLogin.toggle() }

    /// 남기는 것 없이 지운다: 자동 실행, tailscale serve 설정, 공유 목록·비밀 값, 설정, 앱 자체(휴지통으로).
    @objc func uninstall() {
        let r = alert("Copypaste를 제거할까요?",
                      "자동 실행 등록, Tailscale 공유 설정, 공유 목록을 지우고 앱을 휴지통으로 옮깁니다. 만들어 둔 링크는 모두 끊깁니다.",
                      buttons: ["제거", "취소"])
        guard r == .alertFirstButtonReturn else { return }
        listener?.cancel()
        App.removeEverything()
        NSApp.terminate(nil)
    }

    /// 메뉴의 "제거"와 `copypaste --uninstall` 이 함께 쓴다.
    static func removeEverything() {
        try? SMAppService.mainApp.unregister()
        tailscale.removeServe()
        let fm = FileManager.default
        try? fm.removeItem(at: fm.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0].appendingPathComponent("copypaste"))
        if let id = Bundle.main.bundleIdentifier { UserDefaults.standard.removePersistentDomain(forName: id) }
        try? fm.removeItem(atPath: logPath)
        try? fm.trashItem(at: Bundle.main.bundleURL, resultingItemURL: nil)
    }

    @objc func openLog() {
        NSWorkspace.shared.open(URL(fileURLWithPath: logPath))
    }

    @objc func clearAll() { store.clear() }

    @objc func quit() { NSApp.terminate(nil) }
}

// 터미널에서 확인 없이 제거: /Applications/Copypaste.app/Contents/MacOS/copypaste --uninstall
if CommandLine.arguments.contains("--uninstall") {
    let me = ProcessInfo.processInfo.processIdentifier
    NSRunningApplication.runningApplications(withBundleIdentifier: Bundle.main.bundleIdentifier ?? "com.copypaste.agent")
        .filter { $0.processIdentifier != me }.forEach { $0.terminate() }
    usleep(800_000)
    App.removeEverything()
    print("Copypaste를 제거했습니다.")
    exit(0)
}

trimLog()
let app = NSApplication.shared
let delegate = App()
app.delegate = delegate
app.setActivationPolicy(.accessory)
app.run()
