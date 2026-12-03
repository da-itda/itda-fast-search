import CoreServices
import Foundation

struct WatchedScope: Equatable {
    let roots: [String]
    let exclusions: [String]
    let restored: [String]
    let skipGenerated: Bool
    // FSEvents reports real paths, such as /private/var for /var, so matching uses resolved folders.
    private let realRoots: [String]
    private let realExclusions: [String]
    private let realRestored: [String]

    init(roots: [String], exclusions: [String], restored: [String], skipGenerated: Bool) {
        self.roots = roots
        self.exclusions = exclusions
        self.restored = restored
        self.skipGenerated = skipGenerated
        realRoots = roots.map(Self.realPath)
        realExclusions = exclusions.map(Self.realPath)
        realRestored = restored.map(Self.realPath)
    }

    func contains(_ path: String) -> Bool {
        if realExclusions.contains(where: { Self.contains($0, path) }) { return false }
        let boundaries = realRoots + realRestored.filter { folder in realRoots.contains { Self.contains($0, folder) } }
        guard let root = boundaries.filter({ Self.contains($0, path) }).max(by: { $0.count < $1.count }) else {
            return false
        }
        if !skipGenerated || root == path { return true }
        // Mirrors the engine's GeneratedFolderPolicy so skipped folders do not trigger full rescans.
        var folder = root
        for name in path.dropFirst(root.count).split(separator: "/").dropLast().map(String.init) {
            let parent = folder
            folder += folder.hasSuffix("/") ? name : "/" + name
            if Self.isGenerated(name: name, folder: folder, parent: parent) { return false }
        }
        return true
    }

    private static let exactGenerated: Set<String> = ["node_modules", ".git", "__pycache__"]
    private static let virtualEnvironments: Set<String> = [".venv", "venv", "env"]
    private static let buildOutputs: Set<String> = ["build", "dist", "out", "target"]
    private static let projectMarkers = ["package.json", "pyproject.toml", "Cargo.toml", "CMakeLists.txt"]

    private static func isGenerated(name: String, folder: String, parent: String) -> Bool {
        let key = name.lowercased()
        if exactGenerated.contains(key) { return true }
        let files = FileManager.default
        if virtualEnvironments.contains(key) { return files.fileExists(atPath: folder + "/pyvenv.cfg") }
        if key == "bin" || key == "obj" {
            let entries = (try? files.contentsOfDirectory(atPath: parent)) ?? []
            return entries.contains { ["csproj", "fsproj", "vbproj"].contains(($0 as NSString).pathExtension.lowercased()) }
        }
        guard buildOutputs.contains(key) else { return false }
        if projectMarkers.contains(where: { files.fileExists(atPath: parent + "/" + $0) }) { return true }
        let entries = (try? files.contentsOfDirectory(atPath: parent)) ?? []
        return entries.contains { $0.hasSuffix(".sln") || $0.hasSuffix(".slnx") }
    }

    static func realPath(_ path: String) -> String {
        guard let resolved = realpath(path, nil) else { return path }
        defer { free(resolved) }
        return String(cString: resolved)
    }

    static func contains(_ folder: String, _ path: String) -> Bool {
        path == folder || path.hasPrefix(folder.hasSuffix("/") ? folder : folder + "/")
    }
}

@MainActor
final class CatalogMonitor {
    enum Change: Equatable { case files, settings, root }

    private var stream: FSEventStreamRef?
    private var scope: WatchedScope?
    private let catalogDirectory: URL
    private let config: URL
    // Event paths are real paths; these are resolved once the catalog folder exists.
    private var realCatalog: String
    private var realConfig: String
    private let library: URL
    private let preferenceName: String
    private let changed: (Change) -> Void

    init(directory: URL, changed: @escaping (Change) -> Void) {
        self.catalogDirectory = directory
        self.config = directory.appendingPathComponent("scope.json")
        self.realCatalog = directory.path
        self.realConfig = config.path
        self.library = URL(fileURLWithPath: WatchedScope.realPath(
            FileManager.default.homeDirectoryForCurrentUser.path)).appendingPathComponent("Library")
        self.preferenceName = (Bundle.main.bundleIdentifier ?? "com.itda.fast-search-itda") + ".plist"
        self.changed = changed
    }

    func watch(_ next: WatchedScope, force: Bool = false) throws {
        if next == scope, stream != nil, !force { return }
        stop()
        scope = next
        try FileManager.default.createDirectory(at: catalogDirectory, withIntermediateDirectories: true,
                                                attributes: [.posixPermissions: 0o700])
        realCatalog = WatchedScope.realPath(catalogDirectory.path)
        realConfig = realCatalog + "/" + config.lastPathComponent
        let paths = Array(Set(next.roots + [catalogDirectory.path])).sorted()
        var context = FSEventStreamContext(version: 0, info: Unmanaged.passUnretained(self).toOpaque(),
                                            retain: nil, release: nil, copyDescription: nil)
        let flags = FSEventStreamCreateFlags(
            kFSEventStreamCreateFlagUseCFTypes | kFSEventStreamCreateFlagFileEvents | kFSEventStreamCreateFlagWatchRoot)
        guard let newStream = FSEventStreamCreate(nil, { _, rawContext, count, rawPaths, rawFlags, _ in
            guard let rawContext else { return }
            let monitor = Unmanaged<CatalogMonitor>.fromOpaque(rawContext).takeUnretainedValue()
            let paths = Unmanaged<CFArray>.fromOpaque(rawPaths).takeUnretainedValue() as NSArray
            let locations = paths.compactMap { $0 as? String }
            let flags = Array(UnsafeBufferPointer(start: rawFlags, count: count))
            Task { @MainActor [weak monitor] in monitor?.receive(locations, flags) }
        }, &context, paths as CFArray, FSEventStreamEventId(kFSEventStreamEventIdSinceNow), 0.5, flags) else {
            throw CatalogError(message: "Could not watch search folders. Use Refresh Now to update the index.")
        }
        FSEventStreamSetDispatchQueue(newStream, .main)
        guard FSEventStreamStart(newStream) else {
            FSEventStreamInvalidate(newStream)
            FSEventStreamRelease(newStream)
            throw CatalogError(message: "Could not watch search folders. Use Refresh Now to update the index.")
        }
        stream = newStream
    }

    func stop() {
        if let stream {
            FSEventStreamStop(stream)
            FSEventStreamInvalidate(stream)
            FSEventStreamRelease(stream)
        }
        stream = nil
    }

    private func receive(_ paths: [String], _ flags: [FSEventStreamEventFlags]) {
        guard let scope else { return }
        var change: Change?
        for (path, event) in zip(paths, flags) {
            if event & FSEventStreamEventFlags(kFSEventStreamEventFlagHistoryDone) != 0 { continue }
            if event & FSEventStreamEventFlags(kFSEventStreamEventFlagRootChanged) != 0 {
                changed(.root)
                return
            }
            let missed = event & FSEventStreamEventFlags(kFSEventStreamEventFlagMustScanSubDirs |
                kFSEventStreamEventFlagUserDropped | kFSEventStreamEventFlagKernelDropped) != 0
            if path == realConfig || missed {
                change = .settings
            } else if change == nil, !isAppWrite(path), scope.contains(path) {
                change = .files
            }
        }
        if let change { changed(change) }
    }

    private func isAppWrite(_ path: String) -> Bool {
        if WatchedScope.contains(realCatalog, path) { return true }
        let libraryNoise = [
            "Application Support/Fast Search Itda", "Metadata/CoreSpotlight",
            "Caches/com.apple.corespotlightd", "Saved Application State/com.itda.fast-search-itda.savedState",
        ]
        if libraryNoise.contains(where: { WatchedScope.contains(library.appendingPathComponent($0).path, path) }) {
            return true
        }
        let preferences = library.appendingPathComponent("Preferences")
        return WatchedScope.contains(preferences.path, path) &&
            URL(fileURLWithPath: path).lastPathComponent.contains(preferenceName)
    }
}

@MainActor
final class RefreshQueue {
    private let clock = ContinuousClock()
    private let quiet: Duration
    private let maximumWait: Duration
    private let retry: Duration
    private let work: () async -> Bool
    private var firstChange: ContinuousClock.Instant?
    private var retryAfter: ContinuousClock.Instant?
    private var delay: Task<Void, Never>?
    private var running: Task<Void, Never>?

    init(quiet: Duration = .seconds(2), maximumWait: Duration = .seconds(10),
         retry: Duration = .seconds(4), work: @escaping () async -> Bool) {
        self.quiet = quiet
        self.maximumWait = maximumWait
        self.retry = retry
        self.work = work
    }

    func request(immediate: Bool = false) {
        if firstChange == nil { firstChange = clock.now }
        arm(immediate: immediate)
    }

    func stop() {
        firstChange = nil
        delay?.cancel()
        running?.cancel()
    }

    private func arm(immediate: Bool = false) {
        guard running == nil, let firstChange else { return }
        delay?.cancel()
        let now = clock.now
        let scheduled = immediate ? now : min(now + quiet, firstChange + maximumWait)
        let when = max(scheduled, retryAfter ?? now)
        delay = Task { [weak self, clock] in
            do { try await clock.sleep(until: when) } catch { return }
            self?.start()
        }
    }

    private func start() {
        delay = nil
        firstChange = nil
        running = Task { [weak self] in
            guard let self else { return }
            let completed = await work()
            running = nil
            guard !Task.isCancelled else { return }
            if !completed {
                retryAfter = clock.now + retry
                if firstChange == nil { firstChange = clock.now }
            } else {
                retryAfter = nil
            }
            arm()
        }
    }
}
