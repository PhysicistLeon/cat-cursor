import AppKit
import Combine
import ServiceManagement
import UniformTypeIdentifiers

final class Model: ObservableObject {
    /// Tests set CATCURSOR_DIR and get their own settings, so they never touch the real ones.
    private let d = ProcessInfo.processInfo.environment["CATCURSOR_DIR"] == nil ? UserDefaults.standard : UserDefaults(suiteName: "local.catcursor.test")!
    private let file = Store.folder.appendingPathComponent("styles.json")
    @Published var custom: [Style] = [] { didSet { scheduleSave() } }
    @Published var selected: String { didSet { d.set(selected, forKey: "selected"); changed() } }
    @Published var enabled: Bool { didSet { d.set(enabled, forKey: "enabled"); onToggle?(enabled) } }
    @Published var size: Double { didSet { d.set(size, forKey: "size") } }
    @Published var opacity: Double { didSet { d.set(opacity, forKey: "opacity") } }
    @Published var hidePointer: Bool { didSet { d.set(hidePointer, forKey: "hidePointer") } }
    @Published var showDot: Bool { didSet { d.set(showDot, forKey: "showDot") } }
    @Published var hideTyping: Bool { didSet { d.set(hideTyping, forKey: "hideTyping") } }
    @Published var naps: Bool { didSet { d.set(naps, forKey: "naps") } }
    @Published var quietFullscreen: Bool { didSet { d.set(quietFullscreen, forKey: "quietFullscreen") } }
    @Published var quietSystem: Bool { didSet { d.set(quietSystem, forKey: "quietSystem") } }
    @Published var pauseBattery: Bool { didSet { d.set(pauseBattery, forKey: "pauseBattery") } }
    @Published var pauseIdle: Bool { didSet { d.set(pauseIdle, forKey: "pauseIdle") } }
    @Published var breakReminder: Bool { didSet { d.set(breakReminder, forKey: "breakReminder") } }
    @Published var breakAfter: Int { didSet { d.set(breakAfter, forKey: "breakAfter") } }
    @Published var breakReset: Int { didSet { d.set(breakReset, forKey: "breakReset") } }
    @Published var pauseAfter: Int { didSet { d.set(pauseAfter, forKey: "pauseAfter") } }
    @Published var sounds: Bool { didSet { d.set(sounds, forKey: "sounds") } }
    @Published var soundVolume: Double { didSet { d.set(soundVolume, forKey: "soundVolume") } }
    @Published var disabledSounds: [String] { didSet { d.set(disabledSounds, forKey: "disabledSounds") } }
    @Published var disabledVariants: [String] { didSet { d.set(disabledVariants, forKey: "disabledVariants") } }
    @Published var customSounds: [String: String] { didSet { d.set(customSounds, forKey: "customSounds") } }
    @Published var language: String { didSet { d.set(language, forKey: "language"); Lang.use(language); onLanguage?() } }     // "" follows the computer
    @Published var look: Look { didSet { d.set(look.rawValue, forKey: "look"); Look.now = look; onLook?() } }
    @Published var toy: Plaything { didSet { d.set(toy.rawValue, forKey: "toy") } }      // what it plays with when left alone
    @Published var loginError: String?
    var onToggle: ((Bool) -> Void)?, onStyle: (() -> Void)?, onLanguage: (() -> Void)?, onLook: (() -> Void)?
    private var saving: DispatchWorkItem?

    init() {
        d.register(defaults: ["selected": "midnight", "enabled": true, "size": 72, "opacity": 1, "hidePointer": true, "showDot": true, "hideTyping": true, "naps": true, "quietFullscreen": true, "quietSystem": true, "pauseBattery": true, "pauseIdle": true, "breakReminder": true, "breakAfter": 25, "breakReset": 1, "pauseAfter": 2, "sounds": true, "soundVolume": 0.5, "disabledSounds": [String](), "disabledVariants": [String](), "customSounds": [String: String]()])
        selected = d.string(forKey: "selected") ?? "midnight"; enabled = d.bool(forKey: "enabled")
        size = d.double(forKey: "size"); opacity = d.double(forKey: "opacity")
        hidePointer = d.bool(forKey: "hidePointer"); showDot = d.bool(forKey: "showDot"); hideTyping = d.bool(forKey: "hideTyping"); naps = d.bool(forKey: "naps"); quietFullscreen = d.bool(forKey: "quietFullscreen"); quietSystem = d.bool(forKey: "quietSystem"); pauseBattery = d.bool(forKey: "pauseBattery"); pauseIdle = d.bool(forKey: "pauseIdle")
        breakReminder = d.bool(forKey: "breakReminder")
        breakAfter = min(180, max(5, d.integer(forKey: "breakAfter"))); breakReset = min(10, max(1, d.integer(forKey: "breakReset"))); pauseAfter = min(60, max(1, d.integer(forKey: "pauseAfter")))
        sounds = d.bool(forKey: "sounds"); soundVolume = d.double(forKey: "soundVolume")
        disabledSounds = d.stringArray(forKey: "disabledSounds") ?? []
        disabledVariants = d.stringArray(forKey: "disabledVariants") ?? []
        customSounds = d.dictionary(forKey: "customSounds") as? [String: String] ?? [:]
        look = Look(rawValue: d.string(forKey: "look") ?? "") ?? .yarn; toy = Plaything(rawValue: d.string(forKey: "toy") ?? "") ?? .yarn
        language = d.string(forKey: "language") ?? ""; Lang.use(language); Look.now = look
        if let x = try? Data(contentsOf: file) {
            if let l = try? JSONDecoder().decode([Style].self, from: x) { custom = l }
            else { try? FileManager.default.copyItem(at: file, to: Store.folder.appendingPathComponent("styles-unreadable-\(Int(Date().timeIntervalSince1970)).json")) }
        }
    }
    var all: [Style] { Style.builtins + custom }
    var current: Style { custom.first { $0.id == selected } ?? Style.builtins.first { $0.id == selected } ?? Style.builtins[0] }

    /// Changing a built-in style makes a copy first, so the originals always stay.
    func edit(_ change: (inout Style) -> Void) {
        var s = current; let old = s; change(&s)
        guard s != old else { return }
        if s.isBuiltin { s.id = UUID().uuidString; if s.name == old.name { s.name = L("edit.copyName", ["name": old.title]) }; custom.append(s); selected = s.id }
        else if let i = custom.firstIndex(where: { $0.id == s.id }) { custom[i] = s; changed() }
    }
    func add(_ s: Style) { custom.append(s); selected = s.id }
    func duplicate() { var s = current; s.id = UUID().uuidString; s.name = Model.copyName(current.title); add(s) }
    /// "My Fox", and not "My My Fox" for a copy of a copy.
    static func copyName(_ n: String) -> String {
        let around = L("edit.copyName").components(separatedBy: "{name}"), a = around.first ?? "", b = around.last ?? ""
        return !(a + b).isEmpty && n.hasPrefix(a) && n.hasSuffix(b) && n.count > a.count + b.count ? n : L("edit.copyName", ["name": n])
    }
    func remove(_ s: Style) { custom.removeAll { $0.id == s.id }; if selected == s.id { selected = "midnight" } }

    func choosePicture() {
        let p = NSOpenPanel(); p.allowedContentTypes = [.png, .jpeg, .gif, .webP, .heic, .tiff]; p.message = L("picture.pick")
        guard p.runModal() == .OK, let u = p.url else { return }
        let name = UUID().uuidString + "." + u.pathExtension
        do { try FileManager.default.copyItem(at: u, to: Store.folder.appendingPathComponent(name)); edit { $0.animal = .picture; $0.imageFile = name } }
        catch { NSAlert(error: error).runModal() }
    }

    // ---- languages
    func addLanguage() {
        let p = NSOpenPanel(); p.allowedContentTypes = [.json]; p.message = L("language.pick")
        guard p.runModal() == .OK, let u = p.url else { return }
        do {
            let l = try Lang.add(u), e = Lang.english?.texts ?? [:], total = e.keys.filter { Language.base($0) == $0 }.count
            language = l.id; tell(L("language.added", ["name": l.name, "done": "\(l.texts.keys.filter { e[$0] != nil && Language.base($0) == $0 }.count)", "total": "\(total)"]))
        } catch { tell(L("language.bad", ["reason": (error as? Language.Problem).map { L($0 == .json ? "language.badJson" : "language.badEmpty") } ?? error.localizedDescription])) }
    }
    func createLanguage() {
        let p = NSSavePanel(); p.allowedContentTypes = [.json]; p.nameFieldStringValue = "my-language.json"
        guard p.runModal() == .OK, let u = p.url else { return }
        do { try Lang.template().write(to: u, atomically: true, encoding: .utf8); NSWorkspace.shared.activateFileViewerSelecting([u]); tell(L("language.created")) } catch { NSAlert(error: error).runModal() }
    }
    func removeLanguage() { if let l = Lang.now, l.file != nil { do { try Lang.remove(l); language = "" } catch { NSAlert(error: error).runModal() } } }
    private func tell(_ s: String) { let a = NSAlert(); a.messageText = s; a.runModal() }

    var atLogin: Bool {
        get { SMAppService.mainApp.status == .enabled }
        set {
            objectWillChange.send(); loginError = nil
            do { if newValue { try SMAppService.mainApp.register() } else { try SMAppService.mainApp.unregister() } } catch { loginError = error.localizedDescription }
        }
    }
    func soundEnabled(_ family: String) -> Bool { !disabledSounds.contains(family) }
    func setSound(_ family: String, on: Bool) {
        if on { disabledSounds.removeAll { $0 == family } }
        else if !disabledSounds.contains(family) { disabledSounds.append(family) }
    }
    func variantEnabled(_ variant: String) -> Bool { !disabledVariants.contains(variant) }
    func setVariant(_ variant: String, on: Bool) {
        if on { disabledVariants.removeAll { $0 == variant } }
        else if !disabledVariants.contains(variant) { disabledVariants.append(variant) }
    }
    func customSoundPath(_ key: String) -> URL? {
        guard let n = customSounds[key] else { return nil }
        let u = Store.folder.appendingPathComponent(n)
        return FileManager.default.fileExists(atPath: u.path) ? u : nil
    }
    func chooseSound(_ key: String) {
        let p = NSOpenPanel(); p.allowedContentTypes = [.wav]; p.message = L("sound.pick")
        guard p.runModal() == .OK, let u = p.url else { return }
        guard Sounds.validWav(u) else { tell(L("sound.bad")); return }
        let name = "sound-" + UUID().uuidString + ".wav"
        do {
            try FileManager.default.createDirectory(at: Store.folder, withIntermediateDirectories: true)
            try FileManager.default.copyItem(at: u, to: Store.folder.appendingPathComponent(name))
            customSounds[key] = name; disabledVariants.removeAll { $0 == key }; disabledSounds.removeAll { $0 == key }; previewVariant(key)
        } catch { NSAlert(error: error).runModal() }
    }
    func clearSound(_ key: String) { customSounds.removeValue(forKey: key) }
    func previewVariant(_ variant: String) {
        Sounds.shared.preview(variant: variant, custom: customSoundPath(variant)?.path, volume: soundVolume)
    }
    func previewFamily(_ family: String) {
        let all = Sounds.families[family] ?? [family]
        let on = all.filter { variantEnabled($0) }
        previewVariant(Sounds.pick(family, among: on.isEmpty ? all : on))
    }
    func sound(_ a: Act) {
        guard sounds, let f = Sounds.name(a, current.animal), soundEnabled(f) else { return }
        let all = Sounds.families[f] ?? [f]
        let on = all.filter { variantEnabled($0) }
        guard !on.isEmpty else { return }
        let v = Sounds.pick(f, among: on)
        Sounds.shared.play(family: f, variant: v, custom: customSoundPath(v)?.path, volume: soundVolume)
    }
    private func changed() { onStyle?() }
    private func scheduleSave() {
        saving?.cancel(); let w = DispatchWorkItem { [weak self] in self?.save() }; saving = w
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.4, execute: w)
    }
    func save() { if let x = try? JSONEncoder().encode(custom) { try? x.write(to: file, options: .atomic) } }
}
