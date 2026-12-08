// The menu-bar app: hosts the MCP server and shows permissions, the connection command,
// Pause, recent tool calls and Launch at login.
//
// It starts locked: the MCP server listens, so agents can connect and load their tools, but every
// tool call is refused until a human unlocks it with Touch ID or the Mac's login password.
// Anything can launch the app (`open`, a script, an agent), so launching alone must never hand
// out Keywright's Accessibility / Screen Recording grants.
import AppKit
import LocalAuthentication
import KeywrightCore
import ServiceManagement
import SwiftUI

/// Settings that affect safety, read once at launch. Agents can run `defaults write`, so a value
/// changed while Keywright runs must not take effect until a human restarts and unlocks it.
enum LaunchSettings {
    nonisolated(unsafe) private(set) static var port: UInt16 = 47615
    nonisolated(unsafe) private(set) static var refuseKeysTo: [String]?
    nonisolated(unsafe) private(set) static var humanQuietMs: Double = 0

    static func load() {
        let d = UserDefaults.standard
        let p = d.integer(forKey: "port")
        port = p > 0 && p < 65536 ? UInt16(p) : 47615
        refuseKeysTo = d.stringArray(forKey: "refuseKeysTo")
        humanQuietMs = d.double(forKey: "humanQuietMs")
    }
}

/// Asks the owner, one request at a time, whether a process may start an MCP session.
///
/// Approval is per program, not per process: the key is the executable's path plus the app macOS
/// holds responsible for it (the terminal), so approving "claude in Terminalo" once covers every
/// Claude session started there, including ones that start later. Approved programs are kept until
/// Keywright quits or the owner picks Forget approved agents; locking doesn't forget them, because
/// unlocking already needs Touch ID and a lock alone mustn't mean five prompts after the unlock.
/// A refusal is kept until the next lock, so a client that retries isn't asked again and again.
/// An unidentified process is refused.
actor SessionApprovals {
    private var approved: Set<String> = []
    private var refused: Set<String> = []
    private var tail: Task<Bool, Never>?

    static func key(_ peer: PeerProcess) -> String {
        peer.path + " in " + (Peer.responsibleApp(of: peer.pid) ?? "?")
    }

    /// Lock: refusals are forgotten, so the owner can change their mind after the next unlock.
    func lockReset() { refused = [] }
    /// Forget approved agents: every program asks again.
    func forgetAll() { approved = []; refused = [] }
    private func decided(_ key: String) -> Bool? {
        if approved.contains(key) { return true }
        if refused.contains(key) { return false }
        return nil
    }
    private func record(_ key: String, _ ok: Bool) {
        if ok { approved.insert(key) } else { refused.insert(key) }
    }

    func ask(_ peer: PeerProcess?) async -> Bool {
        guard let peer else {
            Log.write("connection refused: the connecting process couldn't be identified")
            return false
        }
        let key = Self.key(peer)
        if let d = decided(key) { return d }
        let previous = tail
        let t = Task { () -> Bool in
            _ = await previous?.value
            if let d = self.decided(key) { return d }
            guard let ok = await AppState.shared.askOwner(peer) else { return false }  // locked meanwhile
            self.record(key, ok)
            return ok
        }
        tail = t
        return await t.value
    }
}

@MainActor
final class AppState: ObservableObject {
    static let shared = AppState()
    /// From Info.plist, so it never drifts from the released version.
    nonisolated static let version = Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "dev"
    nonisolated static var port: UInt16 { LaunchSettings.port }
    nonisolated static var serverAddress: String { "http://127.0.0.1:\(port)/mcp" }

    @Published var paused = false
    @Published var busy = false
    @Published var recent: [CallRecord] = []
    @Published var permissions: [Permission: Bool] = [:]
    @Published var serverError: String?
    @Published var locked = true
    @Published var unlocking = false
    @Published var launchAtLogin = SMAppService.mainApp.status == .enabled
    @Published private(set) var token = TokenStore.loadOrCreate()
    /// Read once at launch and then only changed through the menu: an agent editing the defaults
    /// while Keywright runs changes nothing, and a value changed while it was quit is shown in the
    /// unlock prompt.
    @Published private(set) var limits = AppState.storedLimits()
    /// Why Keywright last locked itself (nil after a manual lock or at launch).
    @Published var lockReason: String?
    /// e.g. "locks in 12 min", refreshed by the timer.
    @Published var autoLockIn: String?
    private var unlockedAt: Date?
    /// Programs approved since Keywright started (or since Forget), for the menu ("claude 2.1.339 in Terminalo").
    @Published var approvedClients: [String] = []
    let approvals = SessionApprovals()

    nonisolated(unsafe) private static var currentToken = ""
    private var host: MCPHTTPHost?
    private var timer: Timer?
    private var activity: NSObjectProtocol?

    var claudeCommand: String {
        "claude mcp add --transport http keywright \(Self.serverAddress) --header \"Authorization: Bearer \(token)\""
    }

    /// Shell command that runs the bundled permission check in whatever terminal it is pasted into.
    var checkCommand: String {
        let path = Bundle.main.resourceURL?.appendingPathComponent("keywright-check").path
            ?? "/Applications/Keywright.app/Contents/Resources/keywright-check"
        return "'\(path)'"
    }

    func start() {
        LaunchSettings.load()
        Self.currentToken = token
        Control.shared.onChange = { [weak self] in self?.syncControl() }
        refreshPermissions()
        let t = Timer(timeInterval: 2, repeats: true) { _ in
            Task { @MainActor in
                AppState.shared.refreshPermissions()
                AppState.shared.checkAutoLock()
            }
        }
        // .common, so it keeps firing while the menu is open.
        RunLoop.main.add(t, forMode: .common)
        timer = t
        Hotkey.register { AppState.shared.togglePause() }
        // Listening while locked: clients connect and load the tools, calls are refused. It also
        // keeps the port, so no other process can take it and collect the token from clients.
        startServer()
        unlock()
        // Event taps must be serviced promptly; keep App Nap from throttling this menu-bar app.
        activity = ProcessInfo.processInfo.beginActivity(options: [.userInitiatedAllowingIdleSystemSleep, .latencyCritical],
                                                         reason: "Keywright services event taps for tool calls")
        DispatchQueue.global(qos: .userInitiated).async {
            if !HumanInput.shared.ensureStarted() { Log.write("human-input monitor not started yet (Input Monitoring?)") }
        }
    }

    func startServer() {
        let host = MCPHTTPHost(port: Self.port, locked: true, token: { AppState.currentToken }, serverFactory: { await Tools.makeServer() })
        let approvals = self.approvals
        // Before listening, so no session can start unapproved.
        let gate = DispatchSemaphore(value: 0)
        Task.detached {
            await host.setApproveSession { peer in await approvals.ask(peer) }
            gate.signal()
        }
        gate.wait()
        host.onRequest = { method, path, status in
            if status >= 400 { Log.write("http \(method) \(path) → \(status)") }
        }
        do {
            try host.start()
            self.host = host
            serverError = nil
            Log.write("MCP server listening on \(Self.serverAddress)")
        } catch {
            serverError = "Could not listen on 127.0.0.1:\(Self.port): \(error)"
            Log.write(serverError!)
        }
    }

    /// Asks the human for Touch ID or the login password, then lets tool calls run.
    func unlock() {
        guard locked, !unlocking else { return }
        unlocking = true
        NSApp.activate(ignoringOtherApps: true)
        let ctx = LAContext()
        ctx.localizedCancelTitle = "Keep locked"
        Task { @MainActor in
            defer { unlocking = false }
            do {
                guard try await ctx.evaluatePolicy(.deviceOwnerAuthentication,
                                                   localizedReason: "unlock Keywright, which lets agents control this Mac. It locks again \(limits.summary)") else { return }
                locked = false
                lockReason = nil
                unlockedAt = Date()
                Control.shared.touch()
                Control.shared.setLocked(false)
                Log.write("unlocked by the owner (auto-lock \(limits.summary))")
                updateAutoLockIn()
                if host == nil { startServer() }  // couldn't listen at launch: try again
                if let host { Task { await host.setLocked(false) } }
            } catch {
                Log.write("unlock refused: \(error.localizedDescription)")
            }
        }
    }

    /// Refuses every tool call until the next unlock, stops a running one and forgets every
    /// approval. The server keeps listening. [reason] is set when it locks itself.
    func lock(reason: String? = nil) {
        guard !locked else { return }
        // First, so a call that is running right now stops at its next check.
        Control.shared.setLocked(true)
        _ = FocusWatch.shared.stop()
        AudioRecorder.discardAll(reason: "locked")
        Driver.shared.releaseAll()
        if let host { Task { await host.setLocked(true) } }
        locked = true
        unlockedAt = nil
        let approvals = self.approvals
        Task { await approvals.lockReset() }
        lockReason = reason
        autoLockIn = nil
        Log.write("locked: tool calls refused" + (reason.map { " (auto-lock: \($0))" } ?? ""))
    }

    // MARK: Connection approval

    /// Touch ID / password prompt for one connecting program. Nil when locked (no answer).
    func askOwner(_ peer: PeerProcess) async -> Bool? {
        guard !locked else { return nil }
        let app = Peer.responsibleApp(of: peer.pid)
        let who = peer.name + (app.map { " in \($0)" } ?? "")
        let ctx = LAContext()
        ctx.localizedCancelTitle = "Refuse"
        NSApp.activate(ignoringOtherApps: true)
        do {
            let ok = try await ctx.evaluatePolicy(.deviceOwnerAuthentication,
                                                  localizedReason: "let \(who) control this Mac through Keywright, now and in its later sessions, until you quit Keywright or forget it. Program: \(peer.path)")
            guard !locked else { return nil }
            guard ok else { return false }
            approvedClients.append(who)
            Log.write("program approved: \(who) (pid \(peer.pid)) \(peer.path)")
            return true
        } catch {
            guard !locked else { return nil }
            Log.write("program refused by the owner until the next lock: \(who) (pid \(peer.pid)) \(peer.path)")
            return false
        }
    }

    /// Every program asks for Touch ID again at its next tool call.
    func forgetApprovals() {
        approvedClients = []
        if let host { Task { await host.forgetApprovals() } }
        let approvals = self.approvals
        Task { await approvals.forgetAll() }
        Log.write("approved agents forgotten")
    }

    // MARK: Auto-lock

    nonisolated static func storedLimits() -> AutoLockLimits {
        let d = UserDefaults.standard
        let idle = d.object(forKey: "autoLockIdleMinutes") as? Int ?? AutoLockLimits.defaults.idleMinutes
        let cap = d.object(forKey: "autoLockMaxHours") as? Int ?? AutoLockLimits.defaults.maxHours
        return AutoLockLimits(idleMinutes: idle, maxHours: cap)
    }

    func checkAutoLock() {
        guard !locked, let unlockedAt else { return }
        if let why = limits.reason(now: Date(), unlockedAt: unlockedAt, lastActivity: Control.shared.lastActivity,
                                   busy: Control.shared.busy) {
            lock(reason: why)
        } else {
            updateAutoLockIn()
        }
    }

    private func updateAutoLockIn() {
        guard let unlockedAt, let left = limits.remaining(now: Date(), unlockedAt: unlockedAt,
                                                          lastActivity: Control.shared.lastActivity,
                                                          busy: Control.shared.busy) else {
            if autoLockIn != nil { autoLockIn = nil }
            return
        }
        let m = Int((left / 60).rounded(.up))
        let text = m >= 120 ? "locks in \(m / 60) h \(m % 60) min" : "locks in \(max(1, m)) min"
        if text != autoLockIn { autoLockIn = text }
    }

    /// Stricter limits apply at once. Looser ones (longer, or off) need Touch ID or the password,
    /// so an agent clicking this menu can't keep the Mac unlocked longer.
    func setLimits(_ new: AutoLockLimits) {
        guard new != limits else { return }
        guard limits.loosens(to: new) else { applyLimits(new); return }
        authorize("let Keywright stay unlocked longer: lock \(new.summary)") { self.applyLimits(new) }
    }

    private func applyLimits(_ new: AutoLockLimits) {
        limits = new
        UserDefaults.standard.set(new.idleMinutes, forKey: "autoLockIdleMinutes")
        UserDefaults.standard.set(new.maxHours, forKey: "autoLockMaxHours")
        Log.write("auto-lock: \(new.summary)")
        updateAutoLockIn()
        checkAutoLock()
    }

    func stop() {
        Control.shared.setLocked(true)
        AudioRecorder.discardAll(reason: "quit")
        Driver.shared.releaseAll()
        host?.stop()
    }

    func syncControl() {
        paused = Control.shared.paused
        busy = Control.shared.busy
        recent = Control.shared.recent
    }

    func refreshPermissions() {
        var p: [Permission: Bool] = [:]
        for perm in Permission.allCases { p[perm] = perm.granted }
        if p != permissions { permissions = p }
        let login = SMAppService.mainApp.status == .enabled
        if login != launchAtLogin { launchAtLogin = login }
    }

    /// Runs [action] once the owner confirms with Touch ID or the login password. Every action
    /// that hands out the token or weakens a protection goes through here, so an agent that clicks
    /// Keywright's menu (by screen position) gets nothing.
    func authorize(_ reason: String, then action: @escaping @MainActor () -> Void) {
        let ctx = LAContext()
        NSApp.activate(ignoringOtherApps: true)
        Task { @MainActor in
            do {
                if try await ctx.evaluatePolicy(.deviceOwnerAuthentication, localizedReason: reason) { action() }
            } catch {
                Log.write("not authorized (\(reason)): \(error.localizedDescription)")
            }
        }
    }

    /// Copies a secret, then clears the clipboard after 60 s unless something else was copied since.
    func copySecret(_ s: String, what: String) {
        copy(s, what: what)
        let stamp = NSPasteboard.general.changeCount
        DispatchQueue.main.asyncAfter(deadline: .now() + 60) {
            if NSPasteboard.general.changeCount == stamp {
                NSPasteboard.general.clearContents()
                Log.write("menu: cleared \(what) from the clipboard")
            }
        }
    }

    func togglePause() { Control.shared.setPaused(!Control.shared.paused) }

    func regenerateToken() {
        let t = TokenStore.generate()
        TokenStore.save(t)
        token = t
        Self.currentToken = t
        Log.write("token regenerated")
    }

    func copy(_ s: String, what: String) {
        NSPasteboard.general.clearContents()
        let ok = NSPasteboard.general.setString(s, forType: .string)
        Log.write("menu: copied \(what) ok=\(ok) changeCount=\(NSPasteboard.general.changeCount)")
    }

    func setLaunchAtLogin(_ on: Bool) {
        do {
            if on { try SMAppService.mainApp.register() } else { try SMAppService.mainApp.unregister() }
        } catch {
            Log.write("launch at login: \(error)")
        }
        launchAtLogin = SMAppService.mainApp.status == .enabled
    }

    /// Menu-bar icon: cursor symbol, a dot while a tool runs, a pause symbol while paused.
    var icon: NSImage {
        let name = paused ? "pause.circle" : "cursorarrow.motionlines"
        let size = NSSize(width: 22, height: 18)
        let showDot = busy && !paused
        let img = NSImage(size: size, flipped: false) { rect in
            let cfg = NSImage.SymbolConfiguration(pointSize: 14, weight: .regular)
            if let s = NSImage(systemSymbolName: name, accessibilityDescription: "Keywright")?.withSymbolConfiguration(cfg) {
                let r = NSRect(x: 0, y: (rect.height - s.size.height) / 2, width: s.size.width, height: s.size.height)
                s.draw(in: r)
            }
            if showDot {
                NSColor.black.setFill()
                NSBezierPath(ovalIn: NSRect(x: rect.width - 7, y: 1, width: 6, height: 6)).fill()
            }
            return true
        }
        img.isTemplate = true
        return img
    }
}

struct MenuContent: View {
    @ObservedObject var state: AppState
    private static let time: DateFormatter = {
        let f = DateFormatter(); f.dateFormat = "HH:mm:ss"; return f
    }()

    var body: some View {
        if state.locked {
            Text("🔒 Locked — agents can connect, every tool call is refused")
            if let why = state.lockReason { Text("Locked itself: \(why)") }
            Button(state.unlocking ? "Waiting for Touch ID or password…" : "Unlock…") { state.unlock() }
                .disabled(state.unlocking)
        }
        if let err = state.serverError {
            Text("⚠️ \(err)")
        } else if !state.locked {
            Text("MCP server: \(AppState.serverAddress)")
        }
        if !state.locked {
            if state.approvedClients.isEmpty {
                Text("No agent approved yet — each new program asks for Touch ID once")
            } else {
                Menu("Approved agents (\(state.approvedClients.count))") {
                    ForEach(state.approvedClients, id: \.self) { Text($0) }
                    Divider()
                    Button("Forget approved agents (each asks again)") { state.forgetApprovals() }
                }
            }
            Text((state.paused ? "Paused — tool calls fail with \"paused\"" : (state.busy ? "Running a tool call…" : "Ready"))
                 + (state.autoLockIn.map { " · \($0)" } ?? ""))
            Button("Lock (refuse every tool call)") { state.lock() }
        }
        Divider()
        Section("Permissions") {
            ForEach(Permission.allCases) { p in
                let ok = state.permissions[p] ?? false
                Button("\(ok ? "✅" : "❌") \(p.rawValue)\(ok ? "" : " — click to request")") { p.request() }
            }
            // Only Keywright should hold these: a terminal that does lets agents skip the lock.
            Button("Copy terminal check command") { state.copy(state.checkCommand, what: "terminal check command") }
        }
        Section("Auto-lock") {
            Menu("When idle: \(state.limits.idleMinutes == 0 ? "never" : "after \(state.limits.idleMinutes) min")") {
                ForEach(AutoLockLimits.idleChoices, id: \.self) { m in
                    Button("\(m == state.limits.idleMinutes ? "✓ " : "")\(m == 0 ? "Never" : "After \(m) min without a tool call")") {
                        state.setLimits(AutoLockLimits(idleMinutes: m, maxHours: state.limits.maxHours))
                    }
                }
            }
            Menu("At most: \(state.limits.maxHours == 0 ? "no limit" : "\(state.limits.maxHours) h after unlocking")") {
                ForEach(AutoLockLimits.maxChoices, id: \.self) { h in
                    Button("\(h == state.limits.maxHours ? "✓ " : "")\(h == 0 ? "No limit" : "\(h) h after unlocking, busy or not")") {
                        state.setLimits(AutoLockLimits(idleMinutes: state.limits.idleMinutes, maxHours: h))
                    }
                }
            }
        }
        Divider()
        // The token never shows in the menu, and getting or changing it needs Touch ID.
        Button("Copy Claude Code command…") {
            state.authorize("copy the Keywright token (in the Claude Code command) to the clipboard") {
                state.copySecret(state.claudeCommand, what: "Claude Code command")
            }
        }
        Menu("Token") {
            Button("Copy token…") {
                state.authorize("copy the Keywright token to the clipboard") { state.copySecret(state.token, what: "token") }
            }
            Button("Regenerate token…") {
                state.authorize("replace the Keywright token (connected agents must be added again)") { state.regenerateToken() }
            }
            Text("Copied secrets clear from the clipboard after 60 s")
        }
        Divider()
        Toggle("Pause  (⌃⌥⌘⎋)", isOn: Binding(get: { state.paused }, set: { Control.shared.setPaused($0) }))
        Menu("Recent tool calls") {
            if state.recent.isEmpty { Text("None yet") }
            ForEach(state.recent.prefix(25)) { r in
                Text("\(Self.time.string(from: r.time))  \(r.ok ? "✓" : "✗") \(r.tool)  \(r.ms) ms\(r.ok ? "" : " — \(r.note.prefix(60))")")
            }
            Divider()
            Button("Clear") { Control.shared.clearRecent() }
            Button("Open log") { NSWorkspace.shared.open(Log.url) }
        }
        Toggle("Launch at login", isOn: Binding(get: { state.launchAtLogin }, set: { state.setLaunchAtLogin($0) }))
        Divider()
        Button("Quit Keywright") { NSApp.terminate(nil) }.keyboardShortcut("q")
    }
}

final class AppDelegate: NSObject, NSApplicationDelegate {
    func applicationDidFinishLaunching(_ notification: Notification) {
        Task { @MainActor in AppState.shared.start() }
    }

    func applicationWillTerminate(_ notification: Notification) {
        MainActor.assumeIsolated { AppState.shared.stop() }
    }
}

struct KeywrightApp: App {
    @NSApplicationDelegateAdaptor(AppDelegate.self) var delegate
    @ObservedObject private var state = AppState.shared

    var body: some Scene {
        MenuBarExtra {
            MenuContent(state: state)
        } label: {
            Image(nsImage: state.icon)
        }
    }
}
