import Foundation

struct Hit: Decodable, Identifiable, Sendable {
    let path: String
    let name: String
    let folder: String
    let kind: String
    let sources: [String]
    let via: String?
    let contentStatus: String?

    var id: String { path }
    var url: URL { URL(fileURLWithPath: path) }
    var onlineOnly: Bool { contentStatus == "Online only" }
    var displayName: String {
        kind == "application" && url.pathExtension.lowercased() == "app"
            ? String(name.dropLast(4)) : name
    }
}

struct RelatedItem: Decodable, Identifiable, Sendable {
    let path: String
    let name: String
    let folder: String
    let kind: String
    let reasons: [String]
    let openedTogether: Int

    var id: String { path }
    var url: URL { URL(fileURLWithPath: path) }

    /// Why this file is connected, in the words shown next to it.
    var because: String {
        reasons.map { reason in
            switch reason {
            case "sameName": return "Same name"
            case "linksTo": return "Linked in this note"
            case "linkedFrom": return "Links here"
            case "version": return "Other version"
            case "openedTogether": return openedTogether > 1 ? "Opened together ×\(openedTogether)" : "Opened together"
            case "sameDay": return "Same folder, same day"
            case "createdTogether": return "Created together"
            default: return reason
            }
        }.joined(separator: " · ")
    }
}

struct SearchResponse: Decodable, Sendable {
    let total: Int
    let hits: [Hit]
}

struct IndexStatus: Decodable, Sendable {
    let phase: String
    let total: Int
    let pending: Int
    let failed: Int
    let foldersFailed: Int
    let revision: String
    let error: String?
    /// Documents with meaning vectors, out of those with indexed text; present once an AI model was used.
    let embedded: Int?
    let embeddable: Int?
    let embedProblem: String?
}

/// The AI model that runs inside the engine (EmbeddingGemma), as `comfy-search model-status` reports it.
struct BuiltInModelStatus: Decodable, Sendable {
    let name: String
    /// False on Intel Macs, which have no ONNX Runtime library.
    let supported: Bool
    let installed: Bool
    let downloadSize: Int64
    let terms: String
    let prohibitedUse: String
}

struct SpotlightDocument: Codable, Sendable {
    let path: String
    let name: String
    let title: String
    let aliases: [String]
    let preview: String
    let modifiedUnixSeconds: Int64
}

struct SpotlightPage: Decodable, Sendable {
    let generation: String
    let next: Int64?
    let documents: [SpotlightDocument]
}

struct FullContentRule: Equatable, Hashable {
    var folder: String
    var extensions: [String]
}

/// The index settings shared with the Raycast extension through scope.json.
struct ScopeSettings: Equatable {
    static let defaultExtensions = [".pdf", ".docx", ".md", ".markdown", ".txt"]

    var roots: [String] = []
    var extensions = defaultExtensions
    var excludeRoots: [String] = []
    var skipGenerated = true
    var photoDates = false
    var pause = false
    var previewKiB = 64
    var pdfPages = 5
    var csvMiB = 10
    var full: [FullContentRule] = []
}

enum Catalog {
    private static let support = FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Library/Application Support")
    static let appSupport = support.appendingPathComponent("Fast Search Itda")
    private static let current = appSupport.appendingPathComponent("document-catalog")
    private static let legacy = support.appendingPathComponent("com.raycast.macos/extensions/comfy-search/document-catalog")
    static let directory: URL = {
        let config = "/scope.json"
        let files = FileManager.default
        return !files.fileExists(atPath: current.path + config) && files.fileExists(atPath: legacy.path + config)
            ? legacy : current
    }()
    static let config = directory.appendingPathComponent("scope.json")
    static let database = directory.appendingPathComponent("file-levels.sqlite")

    static func adoptLegacy() async throws {
        let files = FileManager.default
        guard files.fileExists(atPath: legacy.appendingPathComponent("scope.json").path),
              !files.fileExists(atPath: current.appendingPathComponent("scope.json").path) else { return }
        try files.createDirectory(at: current, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        let name = "file-levels.sqlite"
        let arguments = ["catalog-adopt", current.appendingPathComponent(name).path,
                         legacy.appendingPathComponent(name).path]
        for attempt in 0..<3 {
            let result = try await execute(arguments)
            if try JSONDecoder().decode(Bool.self, from: result) { return }
            if attempt < 2 { try await Task.sleep(for: .milliseconds(800)) }
        }
        throw CatalogError(message: "The previous index is busy. Fast Search Itda will retry migration the next time it opens.")
    }

    static func watchedScope() throws -> WatchedScope {
        let value = try settings()
        let options = value["options"] as? [String: Any]
        func paths(_ value: Any?) -> [String] {
            (value as? [String] ?? []).filter { $0.hasPrefix("/") }
                .map { URL(fileURLWithPath: $0).standardizedFileURL.path }
        }
        return WatchedScope(roots: paths(value["roots"]), exclusions: paths(value["excludeRoots"]),
                            restored: paths(options?["restoredRoots"]),
                            skipGenerated: options?["skipGenerated"] as? Bool ?? true)
    }

    static func scopeSettings() throws -> ScopeSettings {
        let value = try settings()
        let options = value["options"] as? [String: Any] ?? [:]
        var scope = ScopeSettings()
        scope.roots = (value["roots"] as? [String] ?? []).filter { $0.hasPrefix("/") }
        scope.extensions = value["extensions"] as? [String] ?? ScopeSettings.defaultExtensions
        scope.excludeRoots = (value["excludeRoots"] as? [String] ?? []).filter { $0.hasPrefix("/") }
        scope.skipGenerated = options["skipGenerated"] as? Bool ?? true
        scope.photoDates = options["photoDates"] as? Bool ?? false
        scope.pause = options["pause"] as? Bool ?? false
        if let bytes = options["previewBytes"] as? Int { scope.previewKiB = max(1, min(64, bytes / 1024)) }
        if let pages = options["pdfPages"] as? Int { scope.pdfPages = max(1, min(5, pages)) }
        if let bytes = options["csvMaxBytes"] as? Int { scope.csvMiB = max(1, bytes / 1_048_576) }
        scope.full = (options["full"] as? [[String: Any]] ?? []).compactMap { rule in
            guard let folder = rule["folder"] as? String, folder.hasPrefix("/") else { return nil }
            return FullContentRule(folder: folder, extensions: rule["extensions"] as? [String] ?? [])
        }
        return scope
    }

    static func save(_ scope: ScopeSettings, expectedRoots: [String]? = nil) throws {
        if let expectedRoots, try watchedScope().roots != expectedRoots {
            throw CatalogError(message: "Search folders changed in Raycast. Reload the folder list before saving.")
        }
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true,
                                                attributes: [.posixPermissions: 0o700])
        try JSONSerialization.data(withJSONObject: try merged(scope), options: [.prettyPrinted, .sortedKeys])
            .write(to: config, options: .atomic)
    }

    /// Files macOS adds beside real ones: AppleDouble "._" files (USB drives, unzipped Mac archives) and Finder's .DS_Store.
    private static let macExtras: [String: Any] = ["name": "Mac extras", "enabled": true, "patterns": ["._*", ".DS_Store"]]

    /// Adds default name exclusions once. A default the user later removes is not added again.
    private static func addDefaults(_ value: inout [String: Any]) -> Bool {
        var applied = value["appliedDefaults"] as? [String] ?? []
        guard !applied.contains("macExtras") else { return false }
        var options = value["options"] as? [String: Any] ?? [:]
        options["nameExclusions"] = (options["nameExclusions"] as? [[String: Any]] ?? []) + [macExtras]
        value["options"] = options
        applied.append("macExtras")
        value["appliedDefaults"] = applied
        return true
    }

    /// Brings settings saved by an earlier version up to the current defaults.
    static func applyDefaults() throws {
        guard FileManager.default.fileExists(atPath: config.path) else { return }
        var value = try settings()
        guard addDefaults(&value) else { return }
        try JSONSerialization.data(withJSONObject: value, options: [.prettyPrinted, .sortedKeys])
            .write(to: config, options: .atomic)
    }

    /// Writes the editable settings over the saved file, keeping keys this app does not edit
    /// (restored folders, retry requests, name exclusions).
    private static func merged(_ scope: ScopeSettings) throws -> [String: Any] {
        var value = try settings()
        _ = addDefaults(&value)
        value["roots"] = scope.roots
        value["extensions"] = scope.extensions
        value["excludeRoots"] = scope.excludeRoots
        var options = value["options"] as? [String: Any] ?? [:]
        options["skipGenerated"] = scope.skipGenerated
        options["photoDates"] = scope.photoDates
        options["pause"] = scope.pause
        options["previewBytes"] = scope.previewKiB * 1024
        options["pdfPages"] = scope.pdfPages
        options["csvMaxBytes"] = scope.csvMiB * 1_048_576
        options["full"] = scope.full.filter { !$0.extensions.isEmpty }
            .map { ["folder": $0.folder, "extensions": $0.extensions] as [String: Any] }
        value["options"] = options
        return value
    }

    static var preferences: URL { directory.appendingPathComponent("preferences.json") }

    /// The model name that selects the built-in model instead of an Ollama model.
    static let builtInModelName = "builtin:embeddinggemma-300m"
    /// Where the built-in model is kept; the Raycast extension passes the same folder to the engine.
    static let builtInModelFolder = appSupport.appendingPathComponent("models/embeddinggemma-300m-q8")

    static func builtInModelStatus() async throws -> BuiltInModelStatus {
        try JSONDecoder().decode(BuiltInModelStatus.self, from: await execute(["model-status"]))
    }

    /// Downloads the built-in model (resumed and checked by the engine); `progress` receives the bytes done.
    static func downloadBuiltInModel(progress: @escaping @Sendable (Int64) -> Void) async throws {
        try FileManager.default.createDirectory(at: builtInModelFolder.deletingLastPathComponent(),
                                                withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        let job = EngineJob(engine: engineURL, arguments: ["model-download"]) { line in
            guard let done = Int64(String(decoding: line, as: UTF8.self).trimmingCharacters(in: .whitespaces)) else { return false }
            progress(done)
            return true
        }
        _ = try await withTaskCancellationHandler {
            try await Task.detached { try job.run() }.value
        } onCancel: {
            job.cancel()
        }
    }

    static func removeBuiltInModel() async throws {
        _ = try await execute(["model-remove"])
    }

    /// The model used for AI semantic search, by this app and the Raycast extension: an Ollama model name,
    /// or `builtInModelName`. Empty turns it off.
    static func embeddingModel() -> String {
        guard let bytes = try? Data(contentsOf: preferences),
              let value = try? JSONSerialization.jsonObject(with: bytes) as? [String: Any] else { return "" }
        return value["embeddingModel"] as? String ?? ""
    }

    static func saveEmbeddingModel(_ name: String) throws {
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true,
                                                attributes: [.posixPermissions: 0o700])
        let trimmed = name.trimmingCharacters(in: .whitespacesAndNewlines)
        try JSONSerialization.data(withJSONObject: ["embeddingModel": trimmed], options: [.prettyPrinted])
            .write(to: preferences, options: .atomic)
    }

    private static func settings() throws -> [String: Any] {
        do {
            let bytes = try Data(contentsOf: config)
            guard let config = try JSONSerialization.jsonObject(with: bytes) as? [String: Any] else {
                throw CatalogError(message: "The search settings are not a JSON object.")
            }
            return config
        } catch let error as CocoaError where error.code == .fileReadNoSuchFile {
            return [:]
        }
    }

    static func start() async throws -> Bool {
        try await JSONDecoder().decode(Bool.self, from: request("catalog-index", "--report"))
    }

    static func status() async throws -> IndexStatus {
        try await JSONDecoder().decode(IndexStatus.self, from: request("catalog-status"))
    }

    static func estimate(_ scope: ScopeSettings) async throws -> Int {
        struct Estimate: Decodable { let files: Int }
        let value = try merged(scope)
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true,
                                                attributes: [.posixPermissions: 0o700])
        let temporary = directory.appendingPathComponent(UUID().uuidString + ".json")
        defer { try? FileManager.default.removeItem(at: temporary) }
        try JSONSerialization.data(withJSONObject: value).write(to: temporary, options: .atomic)
        let data = try await execute(["catalog-estimate", database.path, temporary.path])
        return try JSONDecoder().decode(Estimate.self, from: data).files
    }

    /// Word matches first when the AI model is slow (loading, or busy preparing documents), then the full list
    /// with files close in meaning. Without a model, or with a quick one, a single complete list.
    static func search(_ query: String) -> AsyncThrowingStream<SearchResponse, Error> {
        let model = embeddingModel()
        let arguments = ["catalog-search", database.path, config.path, query] + (model.isEmpty ? [] : [model, "--stream"])
        let job = EngineJob(engine: engineURL, arguments: arguments)
        return AsyncThrowingStream { continuation in
            let worker = Task.detached {
                do {
                    _ = try job.run { line in
                        if let response = try? JSONDecoder().decode(SearchResponse.self, from: line) {
                            continuation.yield(response)
                        }
                    }
                    continuation.finish()
                } catch {
                    continuation.finish(throwing: error)
                }
            }
            continuation.onTermination = { _ in
                job.cancel()
                worker.cancel()
            }
        }
    }

    /// Loads the AI model in Ollama while the user types, so the first query still gets meaning results.
    static func warmMeaning() {
        let model = embeddingModel()
        // The built-in model lives in the engine process, which ends after the warm-up, so there is nothing to keep.
        guard !model.isEmpty, model != builtInModelName else { return }
        Task.detached(priority: .utility) { _ = try? await execute(["meaning-warm", model]) }
    }

    /// Embeds indexed documents that have no meaning vectors yet. False when another process is already doing it.
    static func embed(_ model: String) async throws -> Bool {
        try await JSONDecoder().decode(Bool.self, from: request("catalog-embed", model))
    }

    static func related(_ path: String) async throws -> [RelatedItem] {
        try await JSONDecoder().decode([RelatedItem].self, from: request("catalog-related", path))
    }

    static func spotlightPage(folders: [String], after: Int64, generation: String?) async throws -> SpotlightPage? {
        let arguments = ["catalog-spotlight", database.path, config.path, try encodedFolders(folders), String(after)]
        let bytes = try await execute(arguments + (generation.map { [$0] } ?? []))
        return try JSONDecoder().decode(SpotlightPage?.self, from: bytes)
    }

    static func containsSpotlightDocument(path: String, folders: [String]) async throws -> Bool {
        let bytes = try await execute(["catalog-spotlight-contains", database.path, config.path,
                                       try encodedFolders(folders), path])
        return try JSONDecoder().decode(Bool.self, from: bytes)
    }

    private static func encodedFolders(_ folders: [String]) throws -> String {
        String(decoding: try JSONEncoder().encode(folders), as: UTF8.self)
    }

    static func recordOpen(_ path: String) async throws {
        _ = try await execute(["catalog-open", database.path, path])
    }

    private static func request(_ command: String, _ argument: String? = nil) async throws -> Data {
        try await execute([command, database.path, config.path] + (argument.map { [$0] } ?? []))
    }

    private static var engineURL: URL { Bundle.main.bundleURL.appendingPathComponent("Contents/MacOS/comfy-search") }

    private static func execute(_ parameters: [String]) async throws -> Data {
        let job = EngineJob(engine: engineURL, arguments: parameters)
        return try await withTaskCancellationHandler {
            try await Task.detached { try job.run() }.value
        } onCancel: {
            job.cancel()
        }
    }
}

struct CatalogError: LocalizedError {
    let message: String
    var errorDescription: String? { message }
}

private final class EngineJob: @unchecked Sendable {
    private let executable: URL
    private let arguments: [String]
    /// When set, standard error is read on its own, one line at a time; lines it does not take count as error text.
    private let errorLine: (@Sendable (Data) -> Bool)?
    private var errorText = Data()
    private let lock = NSLock()
    private var active: Process?
    private var cancelled = false

    init(engine: URL, arguments: [String], errorLine: (@Sendable (Data) -> Bool)? = nil) {
        self.executable = engine
        self.arguments = arguments
        self.errorLine = errorLine
    }

    func cancel() {
        lock.withLock {
            cancelled = true
            if let active, active.isRunning { active.terminate() }
        }
    }

    /// Runs the engine and returns everything it printed. `line`, when given, receives each output line as it arrives.
    func run(line: ((Data) -> Void)? = nil) throws -> Data {
        let process = Process()
        let output = Pipe()
        if arguments.first == "catalog-index" || arguments.first == "catalog-embed" {
            process.executableURL = URL(fileURLWithPath: "/usr/bin/nice")
            process.arguments = ["-n", "8", executable.path] + arguments
        } else {
            process.executableURL = executable
            process.arguments = arguments
        }
        var environment = ProcessInfo.processInfo.environment
        environment["FAST_SEARCH_ITDA_LANGUAGE"] = "en-US"
        environment["COMFY_SEARCH_MODEL_DIR"] = Catalog.builtInModelFolder.path
        process.environment = environment
        process.standardInput = FileHandle.nullDevice
        process.standardOutput = output
        let errors = Pipe()
        if let errorLine {
            var pending = Data()
            errors.fileHandleForReading.readabilityHandler = { handle in
                pending.append(handle.availableData)
                while let end = pending.firstIndex(of: UInt8(ascii: "\n")) {
                    let text = pending[pending.startIndex..<end]
                    if !errorLine(text) { self.lock.withLock { self.errorText.append(text + [UInt8(ascii: "\n")]) } }
                    pending.removeSubrange(pending.startIndex...end)
                }
            }
            process.standardError = errors
        } else {
            process.standardError = output
        }
        defer { errors.fileHandleForReading.readabilityHandler = nil }

        try lock.withLock {
            guard !cancelled else { throw CancellationError() }
            try process.run()
            active = process
        }
        var bytes = Data()
        if let line {
            var pending = Data()
            while true {
                let chunk = output.fileHandleForReading.availableData
                if chunk.isEmpty { break }
                bytes.append(chunk)
                pending.append(chunk)
                while let end = pending.firstIndex(of: UInt8(ascii: "\n")) {
                    line(pending[pending.startIndex..<end])
                    pending.removeSubrange(pending.startIndex...end)
                }
            }
            if !pending.isEmpty { line(pending) }
        } else {
            bytes = output.fileHandleForReading.readDataToEndOfFile()
        }
        process.waitUntilExit()
        try lock.withLock {
            active = nil
            if cancelled { throw CancellationError() }
        }
        if process.terminationStatus != 0 {
            if let errorLine {
                // What the reader had not reached yet when the engine exited.
                errors.fileHandleForReading.readabilityHandler = nil
                let rest = errors.fileHandleForReading.readDataToEndOfFile()
                for text in rest.split(separator: UInt8(ascii: "\n")) where !errorLine(Data(text)) {
                    lock.withLock { errorText.append(Data(text) + [UInt8(ascii: "\n")]) }
                }
            }
            let detail = String(decoding: bytes + lock.withLock { errorText }, as: UTF8.self)
                .trimmingCharacters(in: .whitespacesAndNewlines)
            throw CatalogError(message: detail.isEmpty ? "The search engine could not finish the request." : detail)
        }
        return bytes
    }
}
