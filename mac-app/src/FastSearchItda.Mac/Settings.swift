import AppKit
import ServiceManagement
import SwiftUI

/// All search settings live here. The Raycast extension only searches and opens this window.
struct MenuBarSettings: View {
    @ObservedObject var model: SearchModel
    @State private var draft = ScopeSettings()
    @State private var original = ScopeSettings()
    @State private var meaning = Meaning.off
    @State private var ollamaModel = ""
    @State private var originalModel = ""
    @State private var builtIn: BuiltInModelStatus?
    @State private var agreed = false
    @State private var downloaded: Int64?
    @State private var download: Task<Void, Never>?
    @State private var confirmRemove = false
    @State private var tab = Tab.general
    @State private var watching = true
    @State private var includeInSpotlight = true
    @State private var showSpotlight = false
    @State private var loginStatus: SMAppService.Status = .notRegistered
    @State private var estimate: Int?
    @State private var estimating = false
    @State private var saved = false
    @State private var problem: String?

    private enum Tab { case general, content, advanced, ai }
    private enum Meaning { case off, builtIn, ollama }

    private static let documentTypes = [(".pdf", "PDF"), (".docx", "Word")]
    private static let textTypes = [(".md", "Markdown"), (".markdown", "Markdown"), (".txt", "Plain text")]
    private static let tableTypes = [(".csv", "CSV"), (".tsv", "TSV")]
    private static let fullTypes = documentTypes + textTypes + tableTypes +
        [(".log", "Log"), (".jsonl", "JSONL"), (".json", "JSON"), (".yaml", "YAML"), (".yml", "YAML"),
         (".org", "Org"), (".rst", "reStructuredText")]

    var body: some View {
        VStack(spacing: 0) {
            TabView(selection: $tab) {
                general.tabItem { Label("General", systemImage: "gearshape") }.tag(Tab.general)
                content.tabItem { Label("Content", systemImage: "doc.text.magnifyingglass") }.tag(Tab.content)
                advanced.tabItem { Label("Advanced", systemImage: "slider.horizontal.3") }.tag(Tab.advanced)
                ai.tabItem { Label("AI Search", systemImage: "sparkles") }.tag(Tab.ai)
            }
            .padding([.horizontal, .top], 14)
            Divider()
            footer.padding(.horizontal, 20).padding(.vertical, 12)
        }
        .frame(width: 600, height: 560)
        .onAppear {
            load()
            watching = UserDefaults.standard.object(forKey: "watchSearchFolders") as? Bool ?? true
            loginStatus = SMAppService.mainApp.status
        }
        .onChange(of: model.roots) { previous, _ in
            if draft.roots == previous && draft == original { load() }
        }
        .onChange(of: draft) { _, _ in estimate = nil; saved = false; problem = nil }
        .onChange(of: selectedModel) { _, _ in saved = false; problem = nil }
        .task { builtIn = try? await Catalog.builtInModelStatus() }
        .confirmationDialog("Remove the built-in model?", isPresented: $confirmRemove) {
            Button("Remove", role: .destructive, action: removeBuiltIn)
        } message: {
            Text("AI semantic search stops using it. You can download it again later.")
        }
        .sheet(isPresented: $showSpotlight) {
            SpotlightSettings(spotlight: model.spotlight, searchFolders: model.roots)
        }
        .alert("Fast Search Itda", isPresented: Binding(get: { model.error != nil },
                                                        set: { if !$0 { model.error = nil } })) {
            Button("OK") { model.error = nil }
        } message: {
            Text(model.error ?? "")
        }
    }

    // MARK: General

    private var general: some View {
        Form {
            Section {
                folderRows($draft.roots, empty: "No folders selected")
                HStack {
                    Button("Add Folder…") { addFolders(to: $draft.roots) }
                    Spacer()
                    if let estimate {
                        Text(estimate == 1 ? "1 file in scope" : "\(estimate.formatted()) files in scope")
                            .font(.caption).foregroundStyle(.secondary)
                    }
                    Button("Preview Scope", action: previewScope).disabled(draft.roots.isEmpty || estimating)
                }
            } header: {
                Text("Search Folders")
            } footer: {
                Text("Fast Search Itda and its Raycast extension search the same folders.")
                    .font(.caption).foregroundStyle(.secondary)
            }

            Section("Updates") {
                Toggle("Automatically refresh when files change", isOn: $watching)
                Toggle("Open at Login", isOn: Binding(get: {
                    loginStatus == .enabled || loginStatus == .requiresApproval
                }, set: setLogin))
                if loginStatus == .requiresApproval {
                    Text("Approve Fast Search Itda in System Settings → General → Login Items.")
                        .font(.caption).foregroundStyle(.secondary)
                }
            }

            Section("Spotlight") {
                if model.spotlight.folders.isEmpty {
                    Toggle("Show these folders in Spotlight", isOn: $includeInSpotlight)
                }
                HStack {
                    Text(model.spotlight.folders.isEmpty ? "Spotlight is off" :
                            "\(model.spotlight.count.formatted()) documents in Spotlight")
                        .foregroundStyle(.secondary)
                    Spacer()
                    Button("Spotlight Settings…") { showSpotlight = true }.disabled(model.roots.isEmpty)
                }
            }
        }
        .formStyle(.grouped)
    }

    // MARK: Content

    private var content: some View {
        Form {
            Section {
                typeToggle("Documents", detail: "PDF and Word titles and text", Self.documentTypes)
                typeToggle("Notes and text", detail: "Markdown and plain text", Self.textTypes)
                typeToggle("Tables", detail: "CSV and TSV", Self.tableTypes)
                Toggle(isOn: $draft.photoDates) {
                    Text("Photo dates")
                    Text("Index the date each photo was taken").font(.caption).foregroundStyle(.secondary)
                }
            } header: {
                Text("Read Inside Files")
            } footer: {
                Text("Every file can be found by name and date. HWP, PowerPoint, and Excel files are found by name.")
                    .font(.caption).foregroundStyle(.secondary)
            }

            Section {
                Toggle(isOn: $draft.skipGenerated) {
                    Text("Skip development and installation folders")
                    Text("node_modules, .venv, .git, and build output").font(.caption).foregroundStyle(.secondary)
                }
                folderRows($draft.excludeRoots, empty: "No excluded folders")
                Button("Exclude Folder…") { addFolders(to: $draft.excludeRoots) }
                    .disabled(draft.roots.isEmpty)
            } header: {
                Text("Excluded Folders")
            } footer: {
                Text("Online-only files are indexed by name without downloading them.")
                    .font(.caption).foregroundStyle(.secondary)
            }
        }
        .formStyle(.grouped)
    }

    // MARK: Advanced

    private var advanced: some View {
        Form {
            Section {
                ForEach($draft.full, id: \.folder) { $rule in
                    HStack {
                        Label((rule.folder as NSString).abbreviatingWithTildeInPath, systemImage: "folder")
                            .lineLimit(1).truncationMode(.middle)
                        Spacer()
                        Menu(formatsTitle(rule.extensions)) {
                            ForEach(Self.fullTypes, id: \.0) { extensionName, label in
                                Toggle("\(label) (\(extensionName))", isOn: Binding(
                                    get: { rule.extensions.contains(extensionName) },
                                    set: { on in
                                        rule.extensions.removeAll { $0 == extensionName }
                                        if on { rule.extensions.append(extensionName) }
                                    }))
                            }
                        }
                        .fixedSize()
                        removeButton { draft.full.removeAll { $0.folder == rule.folder } }
                    }
                }
                Button("Add Folder…") {
                    var folders = draft.full.map(\.folder)
                    addFolders(to: Binding(get: { folders }, set: { folders = $0 }))
                    for folder in folders where !draft.full.contains(where: { $0.folder == folder }) {
                        draft.full.append(FullContentRule(folder: folder, extensions: [".md", ".txt"]))
                    }
                }
                .disabled(draft.roots.isEmpty)
            } header: {
                Text("Full Content by Folder")
            } footer: {
                Text("Normally only the beginning of each file is read. In these folders, the whole file is searched, including formats like logs and JSON.")
                    .font(.caption).foregroundStyle(.secondary)
            }

            Section("Reading Limits") {
                Stepper("Text preview: \(draft.previewKiB) KiB", value: $draft.previewKiB, in: 1...64)
                Stepper("PDF pages: \(draft.pdfPages)", value: $draft.pdfPages, in: 1...5)
                Stepper("CSV and TSV files up to \(draft.csvMiB) MiB", value: $draft.csvMiB, in: 1...1024)
            }

            Section("Indexing") {
                Toggle(isOn: $draft.pause) {
                    Text("Pause content indexing")
                    Text("Names stay searchable. File contents are not read until you turn this off.")
                        .font(.caption).foregroundStyle(.secondary)
                }
            }
        }
        .formStyle(.grouped)
    }

    // MARK: AI Search

    /// The model name saved for this app and the Raycast extension; empty turns AI semantic search off.
    private var selectedModel: String {
        switch meaning {
        case .off: return ""
        case .builtIn: return Catalog.builtInModelName
        case .ollama: return ollamaModel.trimmingCharacters(in: .whitespacesAndNewlines)
        }
    }

    private var ai: some View {
        Form {
            Section {
                Picker("Search by meaning", selection: $meaning) {
                    Text("Off").tag(Meaning.off)
                    if builtIn?.supported != false || meaning == .builtIn {
                        Text("Built-in model (EmbeddingGemma)").tag(Meaning.builtIn)
                    }
                    Text("Ollama model").tag(Meaning.ollama)
                }
                if meaning == .ollama {
                    TextField("Ollama model", text: $ollamaModel, prompt: Text("embeddinggemma"))
                }
            } header: {
                Text("AI Semantic Search")
            } footer: {
                Text(meaning == .ollama
                     ? "Uses an embedding model in Ollama running on this Mac, such as embeddinggemma or bge-m3."
                     : "Also lists documents close in meaning, after the word matches. Documents are prepared in the "
                        + "background after indexing, and search works meanwhile. Nothing leaves this Mac.")
                    .font(.caption).foregroundStyle(.secondary)
            }

            if meaning == .builtIn {
                builtInSection
            }
        }
        .formStyle(.grouped)
    }

    @ViewBuilder private var builtInSection: some View {
        Section {
            if let builtIn {
                if !builtIn.supported {
                    Text("The built-in model needs a Mac with Apple silicon. Choose an Ollama model instead.")
                        .foregroundStyle(.secondary)
                } else if builtIn.installed {
                    HStack {
                        Label("Downloaded", systemImage: "checkmark.circle.fill")
                        Text(Self.size(builtIn.downloadSize)).foregroundStyle(.secondary)
                        Spacer()
                        Button("Remove…") { confirmRemove = true }
                    }
                } else if let downloaded {
                    ProgressView(value: Double(downloaded), total: Double(max(builtIn.downloadSize, 1))) {
                        Text("Downloading \(Self.size(downloaded)) of \(Self.size(builtIn.downloadSize))…")
                    }
                    Button("Cancel") { download?.cancel() }
                } else {
                    Text("EmbeddingGemma runs on this Mac without Ollama. It is made by Google and is "
                         + "\(Self.size(builtIn.downloadSize)) to download.")
                    HStack(spacing: 16) {
                        if let terms = URL(string: builtIn.terms) { Link("Gemma Terms of Use", destination: terms) }
                        if let policy = URL(string: builtIn.prohibitedUse) { Link("Prohibited Use Policy", destination: policy) }
                    }
                    Toggle("I agree to the Gemma Terms of Use and its Prohibited Use Policy", isOn: $agreed)
                    Button("Download") { startDownload(builtIn) }.disabled(!agreed)
                }
            } else {
                ProgressView().controlSize(.small)
            }
        } header: {
            Text("Built-in Model")
        } footer: {
            Text("Gemma is provided under and subject to the Gemma Terms of Use found at ai.google.dev/gemma/terms.")
                .font(.caption).foregroundStyle(.secondary)
        }
    }

    private static func size(_ bytes: Int64) -> String {
        ByteCountFormatter.string(fromByteCount: bytes, countStyle: .file)
    }

    private func startDownload(_ status: BuiltInModelStatus) {
        downloaded = 0
        problem = nil
        download = Task {
            defer { downloaded = nil; download = nil }
            do {
                try await Catalog.downloadBuiltInModel { done in
                    Task { @MainActor in if downloaded != nil { downloaded = done } }
                }
                builtIn = try await Catalog.builtInModelStatus()
                if builtIn?.installed == true { problem = nil; saved = false }
            } catch is CancellationError {
            } catch {
                problem = error.localizedDescription
            }
        }
    }

    private func removeBuiltIn() {
        Task {
            do {
                try await Catalog.removeBuiltInModel()
                builtIn = try await Catalog.builtInModelStatus()
                if originalModel == Catalog.builtInModelName {
                    try Catalog.saveEmbeddingModel("")
                    originalModel = ""
                    meaning = .off
                    model.embeddingModelChanged()
                }
            } catch {
                problem = error.localizedDescription
            }
        }
    }

    // MARK: Footer

    private var footer: some View {
        HStack(spacing: 10) {
            if let problem {
                Label(problem, systemImage: "exclamationmark.triangle").font(.caption)
                    .foregroundStyle(.orange).lineLimit(2)
            } else if saved {
                Text("Search settings saved.").font(.caption).foregroundStyle(.secondary)
            }
            Spacer()
            if original.roots != model.roots {
                Button("Reload") { load() }
            }
            Button("Save & Refresh", action: save)
                .disabled(draft.roots.isEmpty || model.spotlight.busy)
                .keyboardShortcut(.defaultAction)
        }
    }

    // MARK: Pieces

    private func folderRows(_ folders: Binding<[String]>, empty: String) -> some View {
        Group {
            if folders.wrappedValue.isEmpty {
                Text(empty).foregroundStyle(.secondary)
            }
            ForEach(folders.wrappedValue, id: \.self) { folder in
                HStack {
                    Label((folder as NSString).abbreviatingWithTildeInPath, systemImage: "folder")
                        .lineLimit(1).truncationMode(.middle)
                    Spacer()
                    removeButton { folders.wrappedValue.removeAll { $0 == folder } }
                }
            }
        }
    }

    private func removeButton(_ action: @escaping () -> Void) -> some View {
        Button(action: action) { Image(systemName: "minus.circle.fill").foregroundStyle(.secondary) }
            .buttonStyle(.plain)
            .accessibilityLabel("Remove")
    }

    private func typeToggle(_ title: String, detail: String, _ types: [(String, String)]) -> some View {
        let names = types.map(\.0)
        return Toggle(isOn: Binding(
            get: { names.contains { draft.extensions.contains($0) } },
            set: { on in
                draft.extensions.removeAll { names.contains($0) }
                if on { draft.extensions.append(contentsOf: names) }
            })) {
            Text(title)
            Text(detail).font(.caption).foregroundStyle(.secondary)
        }
    }

    private func formatsTitle(_ extensions: [String]) -> String {
        extensions.isEmpty ? "Choose Formats" :
            extensions.count <= 3 ? extensions.joined(separator: ", ") : "\(extensions.count) formats"
    }

    // MARK: Actions

    private func load() {
        do {
            draft = try Catalog.scopeSettings()
            original = draft
        } catch { model.error = error.localizedDescription }
        let name = Catalog.embeddingModel()
        meaning = name.isEmpty ? .off : name == Catalog.builtInModelName ? .builtIn : .ollama
        if meaning == .ollama { ollamaModel = name }
        originalModel = name
    }

    private func validate() -> String? {
        if draft.roots.isEmpty { return "Choose at least one search folder." }
        let inRoots = { (folder: String) in draft.roots.contains { WatchedScope.contains($0, folder) } }
        if draft.excludeRoots.contains(where: { draft.roots.contains($0) || !inRoots($0) }) {
            return "Choose excluded folders inside your search folders."
        }
        if draft.full.contains(where: { rule in
            !inRoots(rule.folder) || draft.excludeRoots.contains { WatchedScope.contains($0, rule.folder) }
        }) {
            return "Choose full-content folders inside your search folders and outside excluded folders."
        }
        return nil
    }

    private func save() {
        if let message = validate() { problem = message; return }
        if meaning == .builtIn && builtIn?.installed != true {
            tab = .ai
            problem = "Download the built-in model first, or choose another AI search option."
            return
        }
        if meaning == .ollama && selectedModel.isEmpty {
            tab = .ai
            problem = "Enter an Ollama model name, or turn AI semantic search off."
            return
        }
        if selectedModel != originalModel {
            do { try Catalog.saveEmbeddingModel(selectedModel) }
            catch { model.error = error.localizedDescription; return }
            originalModel = selectedModel
            model.embeddingModelChanged()
        }
        if draft == original && watching == model.watching && !(model.spotlight.folders.isEmpty && includeInSpotlight) {
            saved = true
            return
        }
        saved = model.save(draft, expectedRoots: original.roots, watching: watching,
                           spotlightEnabled: model.spotlight.folders.isEmpty && includeInSpotlight)
        if saved { load() }
    }

    private func previewScope() {
        if let message = validate() { problem = message; return }
        let selection = draft
        estimating = true
        Task {
            defer { estimating = false }
            do {
                let count = try await Catalog.estimate(selection)
                if draft == selection { estimate = count }
            } catch { model.error = error.localizedDescription }
        }
    }

    private func addFolders(to folders: Binding<[String]>) {
        NSApplication.shared.activate()
        let picker = NSOpenPanel()
        picker.canChooseDirectories = true
        picker.canChooseFiles = false
        picker.allowsMultipleSelection = true
        picker.prompt = "Add"
        guard picker.runModal() == .OK else { return }
        for url in picker.urls where !folders.wrappedValue.contains(url.path) {
            folders.wrappedValue.append(url.path)
        }
    }

    private func setLogin(_ enabled: Bool) {
        do {
            if enabled { try SMAppService.mainApp.register() }
            else { try SMAppService.mainApp.unregister() }
        } catch { model.error = error.localizedDescription }
        loginStatus = SMAppService.mainApp.status
    }
}
