import AppKit
import CoreSpotlight
import CryptoKit
import SwiftUI
import UniformTypeIdentifiers

@MainActor
final class SpotlightDocuments: ObservableObject {
    private static let domain = "fast-search-itda.documents"
    private static let identifierPrefix = "fast-search-itda.document:"
    private static let foldersKey = "spotlightFolders"
    private static let domainsKey = "spotlightDomains"
    private static let revisionKey = "spotlightRevision"
    private static let countKey = "spotlightDocumentCount"
    private static let repairKey = "spotlightPublishIncomplete"
    private static let renewalKey = "spotlightLastRenewal"
    private let store = UserDefaults.standard
    private let index = CSSearchableIndex(name: "Fast Search Itda Documents")
    @Published private(set) var folders = UserDefaults.standard.stringArray(forKey: foldersKey) ?? []
    @Published private(set) var count = UserDefaults.standard.integer(forKey: countKey)
    @Published private(set) var busy = false
    @Published private(set) var error: String?
    private var pendingStatus: IndexStatus?
    private var pendingRemoval = false
    private var retryTask: Task<Void, Never>?
    private var resetBeforePublish = UserDefaults.standard.bool(forKey: "spotlightNeedsReset")
    private var fingerprintsFile: URL { Catalog.appSupport.appendingPathComponent("spotlight-fingerprints.json") }

    func indexAfterRefresh(folders: [String]) {
        guard folders != self.folders else { return }
        self.folders = folders
        store.set(folders, forKey: Self.foldersKey)
        resetBeforePublish = true
        store.set(true, forKey: "spotlightNeedsReset")
        if folders.isEmpty && busy { pendingRemoval = true }
    }

    func save(_ selection: [String]) {
        guard !busy else { return }
        retryTask?.cancel()
        indexAfterRefresh(folders: selection)
        perform {
            if selection.isEmpty {
                try await self.resetIfNeeded()
            } else {
                try await self.publish()
            }
        }
    }

    func syncIfNeeded(after status: IndexStatus) {
        guard status.phase == "ready" || status.phase == "paused" else { return }
        if folders.isEmpty {
            removeRevokedFolders()
            return
        }
        guard resetBeforePublish || needsRenewal || store.bool(forKey: Self.repairKey) ||
            status.revision != store.string(forKey: Self.revisionKey) else { return }
        if busy {
            pendingStatus = status
            return
        }
        perform { try await self.publish() }
    }

    func removeRevokedFolders() {
        if resetBeforePublish, folders.isEmpty, !busy { perform { try await self.resetIfNeeded() } }
    }

    func open(identifier: String) async throws {
        guard identifier.hasPrefix(Self.identifierPrefix) else { return }
        let path = String(identifier.dropFirst(Self.identifierPrefix.count))
        guard !folders.isEmpty, path.hasPrefix("/"),
              try await Catalog.containsSpotlightDocument(path: path, folders: folders),
              NSWorkspace.shared.open(URL(fileURLWithPath: path)) else {
            throw CatalogError(message: "This Spotlight result is no longer available. Update Spotlight Results to refresh it.")
        }
        try? await Catalog.recordOpen(path)
    }

    private func perform(_ work: @escaping @MainActor () async throws -> Void) {
        busy = true
        error = nil
        Task {
            defer {
                busy = false
                if let pending = pendingStatus {
                    pendingStatus = nil
                    syncIfNeeded(after: pending)
                }
                if pendingRemoval {
                    pendingRemoval = false
                    removeRevokedFolders()
                }
            }
            do { try await work() }
            catch {
                self.error = error.localizedDescription
                if error is CatalogChanged { scheduleRetry() }
            }
        }
    }

    private func scheduleRetry() {
        retryTask?.cancel()
        retryTask = Task {
            var seconds = 3
            while !Task.isCancelled, !folders.isEmpty {
                do {
                    try await Task.sleep(for: .seconds(seconds))
                    let status = try await Catalog.status()
                    if status.phase == "ready" || status.phase == "paused" {
                        syncIfNeeded(after: status)
                        return
                    }
                    seconds = min(seconds * 2, 30)
                } catch { return }
            }
        }
    }

    private struct CatalogChanged: LocalizedError {
        var errorDescription: String? { "The local index changed. Spotlight will retry when it is ready." }
    }

    private func resetIfNeeded() async throws {
        guard resetBeforePublish || store.bool(forKey: Self.repairKey) || store.object(forKey: Self.domainsKey) != nil else {
            return
        }
        try await clearIndex()
        resetBeforePublish = false
        store.removeObject(forKey: "spotlightNeedsReset")
    }

    private func clearIndex() async throws {
        try await index.deleteSearchableItems(withDomainIdentifiers: [Self.domain])
        store.removeObject(forKey: Self.domainsKey)
        store.removeObject(forKey: Self.revisionKey)
        store.removeObject(forKey: Self.countKey)
        store.removeObject(forKey: Self.repairKey)
        store.removeObject(forKey: Self.renewalKey)
        if FileManager.default.fileExists(atPath: fingerprintsFile.path) {
            try FileManager.default.removeItem(at: fingerprintsFile)
        }
        count = 0
    }

    private func publish() async throws {
        guard CSSearchableIndex.isIndexingAvailable() else {
            throw CatalogError(message: "Spotlight indexing is unavailable. Check your macOS Spotlight settings.")
        }
        let status = try await Catalog.status()
        if status.phase == "discovering" || status.phase == "indexing" { throw CatalogChanged() }
        guard status.phase == "ready" || status.phase == "paused" else {
            throw CatalogError(message: "Let the local index finish, then update Spotlight Results.")
        }
        try await resetIfNeeded()
        if store.bool(forKey: Self.repairKey) {
            // A partial publish can contain paths absent from the last complete manifest.
            try await clearIndex()
        }
        let previous: [String: String]
        do { previous = try loadFingerprints() }
        catch is DecodingError {
            try await clearIndex()
            previous = [:]
        }
        let renew = needsRenewal
        let encoder = JSONEncoder()
        encoder.outputFormatting = .sortedKeys
        let selection = folders
        var fingerprints: [String: String] = [:]
        store.set(true, forKey: Self.repairKey)

        var after: Int64? = 0
        var generation: String?
        while let cursor = after {
            guard let page = try await Catalog.spotlightPage(folders: selection, after: cursor, generation: generation) else {
                throw CatalogChanged()
            }
            var changed: [CSSearchableItem] = []
            for document in page.documents {
                let hash = Data(SHA256.hash(data: try encoder.encode(document))).base64EncodedString()
                fingerprints[document.path] = hash
                if renew || previous[document.path] != hash {
                    changed.append(Self.item(document, domain: Self.domain))
                }
            }
            if !changed.isEmpty { try await index.indexSearchableItems(changed) }
            generation = page.generation
            after = page.next
        }
        let latest = try await Catalog.status()
        guard latest.revision == status.revision, folders == selection else { throw CatalogChanged() }
        var removals: [String] = []
        for path in previous.keys where fingerprints[path] == nil {
            removals.append(Self.identifierPrefix + path)
            if removals.count == 128 {
                try await index.deleteSearchableItems(withIdentifiers: removals)
                removals.removeAll(keepingCapacity: true)
            }
        }
        if !removals.isEmpty { try await index.deleteSearchableItems(withIdentifiers: removals) }
        try FileManager.default.createDirectory(at: Catalog.appSupport, withIntermediateDirectories: true,
                                                attributes: [.posixPermissions: 0o700])
        try encoder.encode(fingerprints).write(to: fingerprintsFile, options: .atomic)
        store.removeObject(forKey: Self.repairKey)
        if renew { store.set(Date(), forKey: Self.renewalKey) }
        store.set(status.revision, forKey: Self.revisionKey)
        store.set(fingerprints.count, forKey: Self.countKey)
        count = fingerprints.count
    }

    private func loadFingerprints() throws -> [String: String] {
        do { return try JSONDecoder().decode([String: String].self, from: Data(contentsOf: fingerprintsFile)) }
        catch let error as CocoaError where error.code == .fileReadNoSuchFile { return [:] }
    }

    private var needsRenewal: Bool {
        let renewed = store.object(forKey: Self.renewalKey) as? Date ?? .distantPast
        return Date().timeIntervalSince(renewed) >= 30 * 24 * 60 * 60
    }

    static func item(_ document: SpotlightDocument, domain: String) -> CSSearchableItem {
        let url = URL(fileURLWithPath: document.path)
        let attributes = CSSearchableItemAttributeSet(contentType: UTType(filenameExtension: url.pathExtension) ?? .text)
        let title = document.title.split(whereSeparator: \.isNewline).first.map(String.init)
        let fileName = url.deletingPathExtension().lastPathComponent.precomposedStringWithCanonicalMapping
        let names = ([fileName, title ?? ""] + document.aliases).filter { !$0.isEmpty }
        attributes.title = fileName
        attributes.displayName = document.name
        attributes.alternateNames = names
        attributes.keywords = document.aliases
        attributes.textContent = document.preview
        attributes.contentDescription = String(document.preview.prefix(280))
        attributes.contentModificationDate = Date(timeIntervalSince1970: TimeInterval(document.modifiedUnixSeconds))
        attributes.contentURL = url
        attributes.userCreated = true
        let item = CSSearchableItem(uniqueIdentifier: identifierPrefix + document.path, domainIdentifier: domain,
                                    attributeSet: attributes)
        item.expirationDate = Date().addingTimeInterval(90 * 24 * 60 * 60)
        return item
    }
}

struct SpotlightSettings: View {
    @ObservedObject var spotlight: SpotlightDocuments
    let searchFolders: [String]
    @Environment(\.dismiss) private var dismiss
    @State private var draft: [String] = []
    @State private var chosen: String?
    @State private var folderError: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("Spotlight Results").font(.headline)
            Text("Find indexed documents and Obsidian notes in Spotlight by title, alias, or preview text.")
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)

            List(draft, id: \.self, selection: $chosen) { folder in
                Label((folder as NSString).abbreviatingWithTildeInPath, systemImage: "folder").tag(folder)
            }
            .overlay {
                if draft.isEmpty {
                    Text("Choose folders already in your search index.")
                        .foregroundStyle(.secondary)
                        .padding()
                }
            }
            .frame(height: 110)
            .accessibilityLabel("Folders to Show in Spotlight")

            HStack {
                Button("Add Folder…", action: addFolder).disabled(searchFolders.isEmpty || spotlight.busy)
                Button("Remove") {
                    draft.removeAll { $0 == chosen }
                    chosen = nil
                    folderError = nil
                }
                .disabled(chosen == nil || spotlight.busy)
                Spacer()
                if spotlight.busy { ProgressView().controlSize(.small) }
            }

            if let error = folderError ?? spotlight.error {
                Label(error, systemImage: "exclamationmark.circle")
            } else if spotlight.busy {
                Text("Updating Spotlight…").foregroundStyle(.secondary)
            } else if spotlight.folders.isEmpty {
                Text("Spotlight integration is off.").foregroundStyle(.secondary)
            } else {
                Text(spotlight.count == 1 ? "1 document sent to Spotlight." :
                        "\(spotlight.count.formatted()) documents sent to Spotlight.")
                    .foregroundStyle(.secondary)
            }

            HStack {
                if !spotlight.folders.isEmpty {
                    Button("Turn Off") {
                        draft = []
                        spotlight.save([])
                    }
                    .disabled(spotlight.busy)
                }
                Spacer()
                Button("Done") { dismiss() }.keyboardShortcut(.cancelAction)
                Button("Update Spotlight") { spotlight.save(draft) }
                    .keyboardShortcut(.defaultAction)
                    .disabled(draft.isEmpty || spotlight.busy)
            }
        }
        .frame(width: 500)
        .padding(22)
        .onAppear { draft = spotlight.folders }
    }

    private func addFolder() {
        let panel = NSOpenPanel()
        panel.canChooseDirectories = true
        panel.canChooseFiles = false
        panel.allowsMultipleSelection = true
        panel.prompt = "Add"
        panel.directoryURL = searchFolders.first.map { URL(fileURLWithPath: $0) }
        guard panel.runModal() == .OK else { return }
        folderError = nil
        for url in panel.urls {
            let path = url.standardizedFileURL.path
            guard searchFolders.contains(where: { path == $0 || path.hasPrefix($0 == "/" ? "/" : $0 + "/") }) else {
                folderError = "Add this folder to Search Folders before using it in Spotlight."
                continue
            }
            if !draft.contains(path) { draft.append(path) }
        }
    }
}
