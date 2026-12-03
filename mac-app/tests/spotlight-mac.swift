import CoreSpotlight
import Foundation

@main
struct SpotlightSmoke {
    @MainActor
    static func main() async throws {
        let index = CSSearchableIndex(name: "Fast Search Itda Spotlight Check")
        let temporary = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: temporary, withIntermediateDirectories: false)
        defer { try? FileManager.default.removeItem(at: temporary) }
        let path = temporary.appendingPathComponent("Expedition Notes.md")
        try "Example content".write(to: path, atomically: true, encoding: .utf8)
        let alias = "itdazirconvoyager"
        let preview = "itdaglacierpreview"
        let domain = "fast-search-itda.test." + UUID().uuidString
        let data = SpotlightDocument(path: path.path, name: "Expedition Notes.md", title: "Field Notes",
                                     aliases: [alias], preview: preview, modifiedUnixSeconds: 0)
        let item = SpotlightDocuments.item(data, domain: domain)
        do {
            try await index.indexSearchableItems([item])
            try await waitFor(term: alias, identifier: item.uniqueIdentifier, present: true)
            try await waitFor(term: preview, identifier: item.uniqueIdentifier, present: true)
            try await index.deleteSearchableItems(withDomainIdentifiers: [domain])
            try await waitFor(term: alias, identifier: item.uniqueIdentifier, present: false)
        } catch {
            try? await index.deleteSearchableItems(withDomainIdentifiers: [domain])
            throw error
        }
        print("PASS: Apple's Core Spotlight searches the alias and preview and removes the document on opt-out")
    }

    private static func waitFor(term: String, identifier: String, present: Bool) async throws {
        for _ in 0..<30 {
            let context = CSUserQueryContext()
            context.disableSemanticSearch = true
            let query = CSUserQuery(userQueryString: term, userQueryContext: context)
            var found = false
            for try await result in query.responses {
                if case let .item(item) = result, item.item.uniqueIdentifier == identifier { found = true }
            }
            if found == present { return }
            try await Task.sleep(for: .milliseconds(350))
        }
        throw CatalogError(message: "Core Spotlight did not reflect the expected registration for \(term).")
    }
}
