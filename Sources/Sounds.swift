import AVFoundation
import Foundation

/// Short sounds for what the cat does. The files are made by promo/sound.py.
final class Sounds {
    static let shared = Sounds()
    static let families: [String: [String]] = {
        var f: [String: [String]] = [
            "tap": ["tap", "tap-2", "tap-3"],
            "tap2": ["tap2", "tap2-2", "tap2-3"],
            "roll": ["roll-2", "roll-4", "roll-5"],
            "purr": ["purr", "purr-3"],
            "fall": ["fall", "fall-2", "fall-3"],
        ]
        for a in Animal.allCases { let n = "voice-\(a.rawValue)"; f[n] = a == .dog ? [n, "\(n)-3"] : [n, "\(n)-2", "\(n)-3"] }
        return f
    }()
    static let names = families.values.flatMap { $0 }.sorted()
    private static let choiceLock = NSLock()
    private static var lastIndex: [String: Int] = [:]

    static func name(_ a: Act, _ animal: Animal) -> String? {
        switch a {
        case .leftPaw, .bothPaws: return "tap"
        case .rightPaw: return "tap2"
        case .roll, .purr, .fall: return a.rawValue
        case .meow: return "voice-\(animal.rawValue)"
        default: return nil
        }
    }

    /// A user's WAV has to be one the player understands: 16-bit PCM, mono or stereo, 0.01–8 s.
    static func validWav(_ url: URL) -> Bool {
        guard let data = try? Data(contentsOf: url) else { return false }
        let b = [UInt8](data)
        guard b.count >= 44 else { return false }
        func tag(_ i: Int) -> String { String(bytes: b[i..<(i + 4)], encoding: .ascii) ?? "" }
        func u16(_ i: Int) -> Int { Int(b[i]) | Int(b[i + 1]) << 8 }
        func u32(_ i: Int) -> Int { Int(b[i]) | Int(b[i + 1]) << 8 | Int(b[i + 2]) << 16 | Int(b[i + 3]) << 24 }
        guard tag(0) == "RIFF", tag(8) == "WAVE" else { return false }
        var at = 12, tagID = 0, channels = 0, bits = 0, rate = 0, bytes = 0, dataLen = 0
        var hasFmt = false, hasData = false
        while at + 8 <= b.count {
            let id = tag(at), size = u32(at + 4), body = at + 8
            if body + size > b.count { return false }
            if id == "fmt " {
                if size < 16 { return false }
                tagID = u16(body); channels = u16(body + 2); rate = u32(body + 4); bytes = u32(body + 8); bits = u16(body + 14); hasFmt = true
            } else if id == "data" { hasData = true; dataLen = size }
            at = body + size + (size & 1)
            if hasFmt && hasData { break }
        }
        guard hasFmt, hasData, tagID == 1, bits == 16, channels == 1 || channels == 2, rate >= 8000, rate <= 192000, bytes == rate * channels * 2, dataLen > 0 else { return false }
        let secs = Double(dataLen) / Double(bytes)
        return secs >= 0.01 && secs <= 8
    }

    /// A different variant every time, never the same one twice in a row.
    static func pick(_ family: String, among allowed: [String]? = nil) -> String {
        let list = (allowed?.isEmpty == false ? allowed! : families[family]) ?? [family]
        if list.isEmpty { return family }
        if list.count == 1 { return list[0] }
        choiceLock.lock(); defer { choiceLock.unlock() }
        var i = Int.random(in: 0..<list.count)
        if let prev = lastIndex[family], i == prev {
            let k = Int.random(in: 0..<(list.count - 1)); i = k < prev ? k : k + 1
        }
        lastIndex[family] = i
        return list[i]
    }

    private let queue = DispatchQueue(label: "sounds", qos: .userInteractive)   // waking the speakers must never stall the cat
    private var players: [String: [AVAudioPlayer]] = [:]
    private var began: [String: TimeInterval] = [:]      // touched only on `queue`

    func play(family: String, variant: String, custom: String?, volume: Double) {
        queue.async {
            let now = ProcessInfo.processInfo.systemUptime
            if !family.hasPrefix("tap"), let t = self.began[family], now - t < 0.45 { return }
            self.began[family] = now
            _ = self.startVariant(variant, custom, Float(volume))
        }
    }
    /// Audition one variant, bypassing the repeat cooldown.
    func preview(variant: String, custom: String?, volume: Double) {
        queue.async { _ = self.startVariant(variant, custom, Float(volume)) }
    }
    /// For the tests: loads and plays every sound silently, and returns the ones that failed.
    func broken() -> [String] { queue.sync { Self.names.filter { !start($0, 0) } } }

    private func startVariant(_ variant: String, _ custom: String?, _ volume: Float) -> Bool {
        if let c = custom, !c.isEmpty, startFile(c, variant, volume) { return true }
        return start(variant, volume)
    }

    private func emit(_ l: [AVAudioPlayer], _ volume: Float) -> Bool {
        guard let p = l.first(where: { !$0.isPlaying }) ?? l.first else { return false }
        if p.isPlaying { if l.count == 1, p.currentTime < 0.45 { return true }; p.currentTime = 0 }   // holding a volume key must not stutter
        p.volume = volume
        return p.play()
    }

    private func start(_ n: String, _ volume: Float) -> Bool {
        if players[n] == nil {
            guard let u = Bundle.main.url(forResource: n, withExtension: "wav", subdirectory: "Sounds") else { return false }
            players[n] = (0..<(n.hasPrefix("tap") ? 4 : 1)).compactMap { _ in try? AVAudioPlayer(contentsOf: u) }
        }
        guard let l = players[n] else { return false }
        return emit(l, volume)
    }

    private func startFile(_ path: String, _ family: String, _ volume: Float) -> Bool {
        let key = "file:" + path
        if players[key] == nil {
            players[key] = (0..<(family.hasPrefix("tap") ? 4 : 1)).compactMap { _ in try? AVAudioPlayer(contentsOf: URL(fileURLWithPath: path)) }
        }
        guard let l = players[key], !l.isEmpty else { return false }
        return emit(l, volume)
    }
}
