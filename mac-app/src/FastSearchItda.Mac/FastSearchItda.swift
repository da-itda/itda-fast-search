import AppKit
import CoreSpotlight
import SwiftUI

@main
enum FastSearchItda {
    @MainActor
    static func main() {
        let application = NSApplication.shared
        let delegate = SearchAppDelegate()
        application.setActivationPolicy(.accessory)
        application.delegate = delegate
        application.run()
        withExtendedLifetime(delegate) {}
    }
}

@MainActor
final class SearchAppDelegate: NSObject, NSApplicationDelegate {
    private let model = SearchModel()
    private var window: NSWindow?
    private var settingsWindow: NSWindow?
    private var statusItem: NSStatusItem?
    private lazy var statusPanel = StatusPanel(content: MenuBarPanel(
        model: model, openSettings: { [weak self] in self?.showSettings() },
        quit: { NSApplication.shared.terminate(nil) }))
    private lazy var startup = Task { await model.prepare() }

    private var openedByLink = false

    func applicationDidFinishLaunching(_ notification: Notification) {
        installMenu()
        installStatusItem()
        repairStatusItemIfNeeded(attempt: 0)
        // Open at Login cannot pass --background through SMAppService, so the launch event tells us instead.
        let event = NSAppleEventManager.shared().currentAppleEvent
        let loginLaunch = event?.eventID == kAEOpenApplication &&
            event?.paramDescriptor(forKeyword: keyAEPropData)?.enumCodeValue == keyAELaunchedAsLogInItem
        Task {
            await startup.value
            if !model.hasSavedSettings, !openedByLink, !loginLaunch,
               !ProcessInfo.processInfo.arguments.contains("--background") {
                presentSettings()
            }
        }
    }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows: Bool) -> Bool {
        Task {
            await startup.value
            if model.hasSavedSettings { showStatusPanel() }
            else { presentSettings() }
        }
        return false
    }

    func applicationWillTerminate(_ notification: Notification) {
        statusPanel.dismiss()
        model.stop()
    }

    func applicationDidResignActive(_ notification: Notification) {
        statusPanel.dismiss()
    }

    func application(_ application: NSApplication, open urls: [URL]) {
        openedByLink = true
        for url in urls {
            guard let link = URLComponents(url: url, resolvingAgainstBaseURL: false),
                  link.scheme == "fast-search-itda",
                  link.path.isEmpty || link.path == "/", link.user == nil, link.password == nil,
                  link.port == nil, link.fragment == nil else { continue }
            // Launchers often encode spaces as "+"; a literal plus arrives as %2B.
            let parameters = (link.percentEncodedQueryItems ?? []).map { item in
                URLQueryItem(name: item.name, value: item.value.map {
                    $0.replacingOccurrences(of: "+", with: "%20").removingPercentEncoding ?? $0
                })
            }
            if link.host == "settings", parameters.isEmpty {
                showSettings()
                continue
            }
            guard link.host == "search" else { continue }
            guard parameters.count <= 1, parameters.allSatisfy({ $0.name == "q" }),
                  parameters.first?.value?.count ?? 0 <= 2048 else { continue }
            let query = parameters.first?.value ?? ""
            Task {
                await startup.value
                showSearch()
                model.query = query
            }
        }
    }

    func application(_ application: NSApplication, willContinueUserActivityWithType type: String) -> Bool {
        type == CSSearchableItemActionType
    }

    func application(_ application: NSApplication, continue userActivity: NSUserActivity,
                     restorationHandler: @escaping ([any NSUserActivityRestoring]) -> Void) -> Bool {
        guard userActivity.activityType == CSSearchableItemActionType,
              let identifier = userActivity.userInfo?[CSSearchableItemActivityIdentifier] as? String else {
            return false
        }
        Task {
            await startup.value
            do { try await model.spotlight.open(identifier: identifier) }
            catch {
                showSettings()
                model.error = error.localizedDescription
            }
        }
        return true
    }

    private func installStatusItem() {
        if let statusItem { NSStatusBar.system.removeStatusItem(statusItem) }
        let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        // Keeps the place the user drags the icon to across launches and reinstalls.
        item.autosaveName = "FastSearchItdaStatusItem"
        item.button?.image = NSImage(systemSymbolName: "bolt.fill", accessibilityDescription: "Fast Search Itda")
        item.button?.toolTip = "Fast Search Itda"
        item.button?.target = self
        item.button?.action = #selector(toggleStatusPanel)
        statusItem = item
    }

    // Right after an update, macOS can leave a background-launched menu bar item with an empty window
    // that draws the icon but never receives clicks. Recreating the item gives it a real place.
    private func repairStatusItemIfNeeded(attempt: Int) {
        guard attempt < 4 else { return }
        DispatchQueue.main.asyncAfter(deadline: .now() + .seconds(attempt == 0 ? 1 : 3)) { [weak self] in
            guard let self, let window = self.statusItem?.button?.window else { return }
            if window.frame.height < 1 || window.frame.width < 1 {
                self.installStatusItem()
                self.repairStatusItemIfNeeded(attempt: attempt + 1)
            }
        }
    }

    @objc private func toggleStatusPanel() {
        if statusPanel.isVisible { statusPanel.dismiss() }
        else { showStatusPanel() }
    }

    private func showStatusPanel() {
        guard let button = statusItem?.button else { return }
        statusPanel.show(attachedTo: button)
    }

    @objc private func showSettings() {
        Task {
            await startup.value
            presentSettings()
        }
    }

    private func presentSettings() {
        statusPanel.dismiss()
        if settingsWindow == nil {
            let created = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 600, height: 560),
                                   styleMask: [.titled, .closable, .miniaturizable], backing: .buffered, defer: false)
            created.title = "Fast Search Itda Settings"
            created.isReleasedWhenClosed = false
            created.center()
            settingsWindow = created
        }
        // Start from the saved settings each time, so unsaved edits and Raycast changes never linger.
        if settingsWindow?.isVisible == false {
            settingsWindow?.contentView = NSHostingView(rootView: MenuBarSettings(model: model))
        }
        NSApplication.shared.activate()
        settingsWindow?.makeKeyAndOrderFront(nil)
    }

    private func showSearch() {
        statusPanel.dismiss()
        if window == nil {
            let created = NSWindow(
                contentRect: NSRect(x: 0, y: 0, width: 960, height: 500),
                styleMask: [.titled, .closable, .miniaturizable, .resizable],
                backing: .buffered, defer: false)
            created.title = "Fast Search Itda"
            created.contentMinSize = NSSize(width: 560, height: 350)
            created.isReleasedWhenClosed = false
            created.contentView = NSHostingView(rootView: SearchWindow(model: model, openSettings: { [weak self] in self?.showSettings() }))
            created.center()
            window = created
        }
        Catalog.warmMeaning()
        window?.makeKeyAndOrderFront(nil)
        NSApplication.shared.activate()
    }

    private func installMenu() {
        let menu = NSMenu()
        let app = NSMenuItem()
        let actions = NSMenu()
        actions.addItem(withTitle: "About Fast Search Itda",
                        action: #selector(NSApplication.orderFrontStandardAboutPanel(_:)), keyEquivalent: "")
        actions.addItem(.separator())
        let launcher = actions.addItem(withTitle: "Copy Launcher Link",
            action: #selector(copyLauncherLink), keyEquivalent: "")
        launcher.target = self
        actions.addItem(withTitle: "Hide Fast Search Itda", action: #selector(NSApplication.hide(_:)), keyEquivalent: "h")
        actions.addItem(withTitle: "Quit Fast Search Itda", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        app.submenu = actions
        menu.addItem(app)
        let edit = NSMenuItem()
        let editing = NSMenu(title: "Edit")
        for (title, action, key) in [("Cut", "cut:", "x"), ("Copy", "copy:", "c"),
                                     ("Paste", "paste:", "v"), ("Select All", "selectAll:", "a")] {
            editing.addItem(withTitle: title, action: Selector(action), keyEquivalent: key)
        }
        edit.submenu = editing
        menu.addItem(edit)
        NSApplication.shared.mainMenu = menu
    }

    @objc private func copyLauncherLink() {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString("fast-search-itda://search", forType: .string)
    }
}

@MainActor
final class SearchModel: ObservableObject {
    @Published var query = "" { didSet { if query != oldValue { search(clear: true) } } }
    @Published var selected: String? { didSet { if selected != oldValue { loadRelated() } } }
    @Published private(set) var related: [RelatedItem] = []
    @Published private(set) var relatedLoading = false
    private var relatedTask: Task<Void, Never>?
    @Published private(set) var hits: [Hit] = []
    @Published private(set) var total = 0
    @Published private(set) var roots: [String] = []
    @Published private(set) var checking = false
    @Published private(set) var index: IndexStatus?
    @Published private(set) var watching = UserDefaults.standard.bool(forKey: "watchSearchFolders")
    var hasSavedSettings: Bool { UserDefaults.standard.object(forKey: "watchSearchFolders") != nil }
    @Published private(set) var refreshing = false
    @Published private(set) var embedding = false
    private var embedTask: Task<Void, Never>?
    @Published private(set) var lastRefresh = UserDefaults.standard.object(forKey: "lastIndexRefresh") as? Date
    @Published private(set) var watchError: String?
    @Published var error: String?
    let spotlight = SpotlightDocuments()
    private var searchTask: Task<Void, Never>?
    private var statusTask: Task<Void, Never>?
    private lazy var monitor = CatalogMonitor(directory: Catalog.directory) { [weak self] change in
        self?.handle(change)
    }
    private lazy var refreshQueue = RefreshQueue { [weak self] in
        await self?.scan() ?? true
    }

    func prepare() async {
        do { try await Catalog.adoptLegacy() }
        catch { watchError = error.localizedDescription }
        do { try Catalog.applyDefaults() }
        catch { watchError = error.localizedDescription }
        do {
            try reloadScope()
            guard !roots.isEmpty else { return }
            statusTask = Task {
                do {
                    let status = try await Catalog.status()
                    index = status
                    search(clear: false)
                    if watching { refreshQueue.request() }
                    else { spotlight.syncIfNeeded(after: status) }
                } catch is CancellationError {} catch { watchError = error.localizedDescription }
            }
        } catch {
            self.error = error.localizedDescription
        }
    }

    func save(_ scope: ScopeSettings, expectedRoots: [String]? = nil,
              watching nextWatching: Bool, spotlightEnabled: Bool) -> Bool {
        do {
            try Catalog.save(scope, expectedRoots: expectedRoots)
            watching = nextWatching
            UserDefaults.standard.set(watching, forKey: "watchSearchFolders")
            if !watching { monitor.stop() }
            try reloadScope()
            if spotlightEnabled { spotlight.indexAfterRefresh(folders: roots) }
            search(clear: true)
            refresh()
            return true
        } catch {
            self.error = error.localizedDescription
            return false
        }
    }

    func refresh() {
        refreshQueue.request(immediate: true)
    }

    /// Builds meaning vectors in the background when an AI model is set. Search works meanwhile.
    func startEmbedding() {
        embedTask?.cancel()
        let name = Catalog.embeddingModel()
        guard !name.isEmpty, !roots.isEmpty else { return }
        embedTask = Task {
            embedding = true
            let poll = Task {
                while !Task.isCancelled {
                    try? await Task.sleep(for: .seconds(2))
                    if let snapshot = try? await Catalog.status(), !Task.isCancelled { index = snapshot }
                }
            }
            defer { poll.cancel(); embedding = false }
            _ = try? await Catalog.embed(name)
            guard !Task.isCancelled else { return }
            if let snapshot = try? await Catalog.status() { index = snapshot }
            search(clear: false)
        }
    }

    func embeddingModelChanged() {
        search(clear: false)
        startEmbedding()
    }

    func stop() {
        embedTask?.cancel()
        monitor.stop()
        refreshQueue.stop()
        statusTask?.cancel()
        searchTask?.cancel()
    }

    private func reloadScope(force: Bool = false) throws {
        let scope = try Catalog.watchedScope()
        roots = scope.roots
        let eligible = spotlight.folders.filter { folder in
            scope.roots.contains { WatchedScope.contains($0, folder) } &&
                !scope.exclusions.contains { WatchedScope.contains($0, folder) }
        }
        if eligible != spotlight.folders { spotlight.indexAfterRefresh(folders: eligible) }
        if watching {
            do {
                try monitor.watch(scope, force: force)
                watchError = nil
            } catch {
                watchError = error.localizedDescription
            }
        }
    }

    private func handle(_ change: CatalogMonitor.Change) {
        guard watching else { return }
        if change != .files {
            do { try reloadScope(force: change == .root) }
            catch { watchError = error.localizedDescription; return }
        }
        refreshQueue.request()
    }

    private func scan() async -> Bool {
        do { try reloadScope() } catch { watchError = error.localizedDescription; return true }
        guard !roots.isEmpty else {
            spotlight.removeRevokedFolders()
            return true
        }
        // Give a publishing pass a stable catalog generation before advancing the writer.
        guard !spotlight.busy else { return false }
        // Content comes first; meaning vectors resume after the refresh.
        embedTask?.cancel()
        refreshing = true
        pollStatus()
        defer { refreshing = false }
        do {
            let didScan = try await Catalog.start()
            let snapshot = try await Catalog.status()
            index = snapshot
            if didScan && ["ready", "paused"].contains(snapshot.phase) {
                lastRefresh = Date()
                UserDefaults.standard.set(lastRefresh, forKey: "lastIndexRefresh")
                spotlight.syncIfNeeded(after: snapshot)
            }
            if didScan && snapshot.phase == "ready" { startEmbedding() }
            search(clear: false)
            return didScan
        } catch is CancellationError {
            return true
        } catch {
            watchError = error.localizedDescription
            return true
        }
    }

    private func pollStatus() {
        statusTask?.cancel()
        statusTask = Task {
            var previous: String?
            repeat {
                do {
                    try await Task.sleep(for: .seconds(1))
                    let snapshot = try await Catalog.status()
                    guard !Task.isCancelled else { return }
                    index = snapshot
                    if previous != snapshot.revision {
                        previous = snapshot.revision
                        search(clear: false)
                    }
                } catch is CancellationError { return } catch {
                    watchError = error.localizedDescription
                    return
                }
            } while refreshing
        }
    }

    private func search(clear: Bool) {
        searchTask?.cancel()
        if clear {
            hits = []
            total = 0
            selected = nil
        }
        let term = query.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !term.isEmpty, !roots.isEmpty else { checking = false; return }
        checking = true
        searchTask = Task {
            defer { if !Task.isCancelled { checking = false } }
            do {
                if clear { try await Task.sleep(for: .milliseconds(160)) }
                for try await results in Catalog.search(term) {
                    guard !Task.isCancelled else { return }
                    total = results.total
                    hits = results.hits
                    if !hits.contains(where: { $0.id == selected }) { selected = hits.first?.id }
                }
            } catch is CancellationError {} catch { self.error = error.localizedDescription }
        }
    }

    var selectedHit: Hit? { hits.first { $0.id == selected } }

    private func loadRelated() {
        relatedTask?.cancel()
        guard let hit = selectedHit, hit.kind == "document" || hit.kind == "other" else {
            related = []
            relatedLoading = false
            return
        }
        relatedLoading = true
        relatedTask = Task {
            do {
                try await Task.sleep(for: .milliseconds(150))
                let items = try await Catalog.related(hit.path)
                guard !Task.isCancelled else { return }
                related = items
            } catch is CancellationError { return } catch {
                related = []
            }
            relatedLoading = false
        }
    }

    func open(_ item: RelatedItem) {
        if NSWorkspace.shared.open(item.url) {
            Task { try? await Catalog.recordOpen(item.path) }
        } else {
            error = "macOS could not open “\(item.name)”."
        }
    }

    func openSelection() {
        if let hit = hits.first(where: { $0.id == selected }) { open(hit) }
    }

    func open(_ hit: Hit) {
        if NSWorkspace.shared.open(hit.url) {
            Task { try? await Catalog.recordOpen(hit.path) }
        } else {
            error = "macOS could not open “\(hit.displayName)”."
        }
    }
}

struct SearchWindow: View {
    @ObservedObject var model: SearchModel
    let openSettings: () -> Void
    @FocusState private var focusSearch: Bool
    @State private var showSpotlight = false
    @AppStorage("showRelatedFiles") private var showRelated = true

    // Files found only by meaning are listed last, as their own section.
    private let sections = [("application", "Apps"), ("folder", "Folders"),
                            ("document", "Documents"), ("other", "Other"), ("meaning", "Similar in Meaning")]

    var body: some View {
        VStack(spacing: 0) {
            HStack(spacing: 11) {
                Image(systemName: "magnifyingglass").foregroundStyle(.secondary).font(.system(size: 17))
                TextField("Search apps, files, and Obsidian notes", text: $model.query)
                    .textFieldStyle(.plain)
                    .font(.system(size: 17))
                    .focused($focusSearch)
                    .onSubmit(model.openSelection)
                if !model.query.isEmpty {
                    Button { model.query = ""; focusSearch = true } label: {
                        Image(systemName: "xmark.circle.fill").foregroundStyle(.secondary)
                    }
                    .buttonStyle(.plain)
                    .accessibilityLabel("Clear Search")
                }
                Divider().frame(height: 23).padding(.horizontal, 3)
                Toggle(isOn: $showRelated) { Label("Related", systemImage: "link") }
                    .toggleStyle(.button)
                    .help("Show files related to the selected result")
                Button { showSpotlight = true } label: {
                    Label("Spotlight", systemImage: "magnifyingglass.circle")
                }
                .help("Choose what appears in Spotlight")
                Button(action: openSettings) { Label("Settings", systemImage: "gearshape") }
                    .controlSize(.large)
            }
            .padding(.horizontal, 20).padding(.vertical, 15)
            Divider()
            if !model.hits.isEmpty {
                HStack(spacing: 0) {
                List(selection: $model.selected) {
                    ForEach(sections, id: \.0) { kind, title in
                        let matches = model.hits.filter { ($0.sources == ["Semantic"] ? "meaning" : $0.kind) == kind }
                        if !matches.isEmpty {
                            Section(title) {
                                ForEach(matches) { hit in
                                    ResultRow(hit: hit)
                                        .tag(hit.id)
                                        .onTapGesture(count: 2) { model.open(hit) }
                                        .contextMenu {
                                            Button("Open") { model.open(hit) }
                                            Button("Show in Finder") {
                                                NSWorkspace.shared.activateFileViewerSelecting([hit.url])
                                            }
                                            Button("Show Related Files") {
                                                showRelated = true
                                                model.selected = hit.id
                                            }
                                            .disabled(hit.kind == "application" || hit.kind == "folder")
                                            Button("Copy Path") {
                                                NSPasteboard.general.clearContents()
                                                NSPasteboard.general.setString(hit.path, forType: .string)
                                            }
                                        }
                                }
                            }
                        }
                    }
                }
                .listStyle(.inset)
                .onKeyPress(.return) {
                    model.openSelection()
                    return .handled
                }
                if showRelated, let hit = model.selectedHit, hit.kind == "document" || hit.kind == "other" {
                    Divider()
                    RelatedPane(model: model, hit: hit).frame(width: 280)
                }
                }
            } else {
                emptyState.frame(maxWidth: .infinity, maxHeight: .infinity)
            }
            Divider()
            HStack(spacing: 9) {
                if model.checking || ["discovering", "indexing"].contains(model.index?.phase ?? "") {
                    ProgressView().controlSize(.small)
                }
                Text(statusText).font(.caption).foregroundStyle(.secondary).lineLimit(1)
                Spacer()
                Button(action: model.refresh) { Label("Refresh Index", systemImage: "arrow.clockwise") }
                    .disabled(model.roots.isEmpty)
                Button("Open", action: model.openSelection).disabled(model.selected == nil)
                    .keyboardShortcut(.return, modifiers: [])
            }
            .padding(.horizontal, 18).padding(.vertical, 10)
        }
        .onAppear { focusSearch = true }
        .sheet(isPresented: $showSpotlight) {
            SpotlightSettings(spotlight: model.spotlight, searchFolders: model.roots)
        }
        .alert("Fast Search Itda", isPresented: Binding(
            get: { model.error != nil }, set: { if !$0 { model.error = nil } })
        ) {
            Button("OK") { model.error = nil }
        } message: {
            Text(model.error ?? "")
        }
    }

    private var emptyState: some View {
        VStack(spacing: 11) {
            Image(systemName: model.roots.isEmpty ? "folder" : "magnifyingglass")
                .font(.system(size: 31, weight: .light)).foregroundStyle(.secondary)
            Text(model.roots.isEmpty ? "Choose folders to search" :
                    model.query.isEmpty ? "Search your Mac" : model.checking ? "Searching…" : "No results")
                .font(.title3.weight(.semibold))
            if model.roots.isEmpty {
                Text("Search local files and Obsidian vaults on this Mac.")
                    .foregroundStyle(.secondary)
                Button("Choose Search Folders", action: openSettings)
            } else if model.query.isEmpty {
                Text("Try a name, a note alias, or a filter like ext:pdf last 7 days.")
                    .foregroundStyle(.secondary)
            }
        }
        .padding(24)
    }

    private var statusText: String {
        if let error = model.index?.error, !error.isEmpty { return error }
        if model.checking { return "Searching…" }
        if model.total > 0 { return model.total == 1 ? "1 match" : "\(model.total.formatted()) matches" }
        switch model.index?.phase {
        case "discovering", "indexing": return "Updating the index…"
        case "paused": return "Content indexing paused"
        case "ready":
            if let index = model.index, index.failed + index.foldersFailed > 0 { return "Some files could not be indexed" }
            return "Index up to date"
        default: return ""
        }
    }

}

struct RelatedPane: View {
    @ObservedObject var model: SearchModel
    let hit: Hit

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            VStack(alignment: .leading, spacing: 3) {
                Text("Related Files").font(.headline)
                Text(hit.displayName).font(.caption).foregroundStyle(.secondary).lineLimit(1).truncationMode(.middle)
            }
            .padding(.horizontal, 14).padding(.vertical, 11)
            Divider()
            if model.related.isEmpty {
                VStack(spacing: 8) {
                    if model.relatedLoading { ProgressView().controlSize(.small) }
                    else {
                        Image(systemName: "link").font(.title2).foregroundStyle(.tertiary)
                        Text("No related files").foregroundStyle(.secondary)
                        Text("Other versions, files from the same folder and day, files opened together, and note links appear here.")
                            .font(.caption).foregroundStyle(.tertiary).multilineTextAlignment(.center)
                    }
                }
                .padding(18).frame(maxWidth: .infinity, maxHeight: .infinity)
            } else {
                List(model.related) { item in
                    HStack(alignment: .top, spacing: 8) {
                        Image(nsImage: NSWorkspace.shared.icon(forFile: item.path)).resizable()
                            .frame(width: 20, height: 20)
                        VStack(alignment: .leading, spacing: 2) {
                            Text(item.name).lineLimit(1).truncationMode(.middle)
                            Text(item.because).font(.caption).foregroundStyle(.secondary).lineLimit(2)
                        }
                    }
                    .padding(.vertical, 2)
                    .contentShape(Rectangle())
                    .help((item.folder as NSString).abbreviatingWithTildeInPath)
                    .onTapGesture(count: 2) { model.open(item) }
                    .contextMenu {
                        Button("Open") { model.open(item) }
                        Button("Show in Finder") { NSWorkspace.shared.activateFileViewerSelecting([item.url]) }
                        Button("Copy Path") {
                            NSPasteboard.general.clearContents()
                            NSPasteboard.general.setString(item.path, forType: .string)
                        }
                    }
                }
                .listStyle(.plain)
            }
        }
    }
}

struct ResultRow: View {
    let hit: Hit

    var body: some View {
        HStack(spacing: 10) {
            if hit.kind == "application", hit.url.pathExtension.lowercased() == "app", !hit.onlineOnly {
                Image(nsImage: NSWorkspace.shared.icon(forFile: hit.path)).resizable()
                    .aspectRatio(contentMode: .fit).frame(width: 24, height: 24)
            } else {
                Image(systemName: hit.kind == "folder" ? "folder.fill" : hit.kind == "application" ? "app" : "doc")
                    .foregroundStyle(hit.kind == "folder" ? Color.orange : Color.secondary)
                    .frame(width: 24)
            }
            VStack(alignment: .leading, spacing: 3) {
                Text(hit.displayName).lineLimit(1)
                Text(subtitle).font(.caption).foregroundStyle(.secondary)
                    .lineLimit(1).truncationMode(.middle)
            }
            Spacer()
            if hit.onlineOnly { Label("Online only", systemImage: "icloud.and.arrow.down").foregroundStyle(.secondary) }
        }
        .padding(.vertical, 4)
        .contentShape(Rectangle())
    }

    private var subtitle: String {
        let folder = (hit.folder as NSString).abbreviatingWithTildeInPath
        if let via = hit.via { return "Linked from \(via) · \(folder)" }
        if hit.sources.contains("Alias") { return "Note alias · \(folder)" }
        if hit.sources.contains("Body") { return "Content match · \(folder)" }
        return folder
    }
}
