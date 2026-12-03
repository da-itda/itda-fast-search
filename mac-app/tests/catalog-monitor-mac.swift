import Foundation

@main
struct CatalogMonitorSmoke {
    @MainActor
    static func main() async throws {
        let directory = URL(fileURLWithPath: FileManager.default.currentDirectoryPath).resolvingSymlinksInPath()
            .appendingPathComponent("itda-monitor-" + UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: directory) }
        let root = directory.appendingPathComponent("Notes")
        let ignored = root.appendingPathComponent("node_modules")
        let buildOutput = root.appendingPathComponent("dist")
        let excluded = root.appendingPathComponent("Excluded")
        let catalog = root.appendingPathComponent("catalog")
        for folder in [ignored, buildOutput, excluded, catalog] {
            try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        }
        let scope = WatchedScope(roots: [root.path], exclusions: [excluded.path], restored: [], skipGenerated: true)
        var events: [CatalogMonitor.Change] = []
        let monitor = CatalogMonitor(directory: catalog) { events.append($0) }
        try monitor.watch(scope)
        defer { monitor.stop() }

        let note = root.appendingPathComponent("note.md")
        try "new note".write(to: note, atomically: true, encoding: .utf8)
        try await wait("file creation") { events.contains(.files) }
        try await Task.sleep(for: .milliseconds(1000))
        events.removeAll()
        try "{}".write(to: root.appendingPathComponent("package.json"), atomically: true, encoding: .utf8)
        try await Task.sleep(for: .milliseconds(1000))
        events.removeAll()
        for folder in [ignored, buildOutput, excluded, catalog] {
            try "ignore".write(to: folder.appendingPathComponent("noise"), atomically: true, encoding: .utf8)
        }
        try await Task.sleep(for: .milliseconds(1200))
        guard !events.contains(.files) else { throw CatalogError(message: "A filtered event caused a refresh.") }
        try "{}".write(to: catalog.appendingPathComponent("scope.json"), atomically: true, encoding: .utf8)
        try await wait("scope file change") { events.contains(.settings) }
        events.removeAll()
        try FileManager.default.removeItem(at: note)
        try await wait("file deletion") { events.contains(.files) }

        var starts = 0
        var active = 0
        var maximum = 0
        let queue = RefreshQueue(quiet: .milliseconds(40), maximumWait: .milliseconds(200), retry: .milliseconds(40)) {
            starts += 1
            active += 1
            maximum = max(maximum, active)
            defer { active -= 1 }
            try? await Task.sleep(for: .milliseconds(125))
            return starts != 1
        }
        defer { queue.stop() }
        for _ in 0..<8 { queue.request() }
        try await wait("writer retry") { starts == 2 && active == 1 }
        for _ in 0..<8 { queue.request() }
        try await wait("event received during an active refresh") { starts == 3 && active == 0 }
        try await Task.sleep(for: .milliseconds(220))
        guard starts == 3, maximum == 1 else {
            throw CatalogError(message: "Changes were dropped or jobs ran concurrently.")
        }
        print("PASS: macOS file events, config changes, ignored paths, debounce, writer retry and active-scan replay")
    }

    @MainActor
    private static func wait(_ event: String, _ condition: () -> Bool) async throws {
        for _ in 0..<200 {
            if condition() { return }
            try await Task.sleep(for: .milliseconds(25))
        }
        throw CatalogError(message: "Timed out waiting for \(event).")
    }
}
