import AppKit
import ServiceManagement
import SwiftUI

struct MenuBarPanel: View {
    @ObservedObject var model: SearchModel
    let openSettings: () -> Void
    let quit: () -> Void

    var body: some View {
        MenuBarContents(model: model, spotlight: model.spotlight, openSettings: openSettings, quit: quit)
    }
}

private struct MenuBarContents: View {
    @ObservedObject var model: SearchModel
    @ObservedObject var spotlight: SpotlightDocuments
    let openSettings: () -> Void
    let quit: () -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack(alignment: .top, spacing: 10) {
                VStack(alignment: .leading, spacing: 4) {
                    HStack(spacing: 6) {
                        Text("Fast Search Itda").font(.headline)
                        Circle().fill(statusColor).frame(width: 7, height: 7).accessibilityHidden(true)
                    }
                    Text(summary).font(.caption).foregroundStyle(.secondary)
                }
                Spacer()
                Button("Refresh Now", action: model.refresh)
                    .disabled(model.roots.isEmpty || model.refreshing)
            }
            .padding(15)

            Divider()
            VStack(alignment: .leading, spacing: 9) {
                Label(spotlightStatus, systemImage: "magnifyingglass.circle")
                    .font(.subheadline.weight(.medium))
                if let date = model.lastRefresh {
                    Text("Last updated \(date.formatted(date: .abbreviated, time: .shortened))")
                        .font(.caption).foregroundStyle(.secondary)
                }
                if let error = model.watchError ?? model.index?.error ?? spotlight.error {
                    Text(error).font(.caption).foregroundStyle(.secondary)
                        .lineLimit(3).help(error)
                }
            }
            .padding(15)

            Divider()
            VStack(alignment: .leading, spacing: 10) {
                Text("Search Folders").font(.subheadline.weight(.semibold))
                if model.roots.isEmpty {
                    Button("Choose Search Folders…", action: openSettings)
                }
                ForEach(model.roots.prefix(4), id: \.self) { folder in
                    HStack(spacing: 9) {
                        Image(systemName: "folder").foregroundStyle(.secondary)
                        VStack(alignment: .leading, spacing: 2) {
                            Text(URL(fileURLWithPath: folder).lastPathComponent).lineLimit(1)
                            Text((folder as NSString).abbreviatingWithTildeInPath)
                                .font(.caption).foregroundStyle(.secondary).lineLimit(1).truncationMode(.middle)
                        }
                    }
                    .accessibilityElement(children: .combine)
                }
                if model.roots.count > 4 {
                    Button("Show All \(model.roots.count) Folders…", action: openSettings)
                }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(15)

            Divider()
            HStack {
                Spacer()
                Button("Settings…", action: openSettings)
                    .keyboardShortcut(",", modifiers: .command)
                Button("Quit", action: quit)
            }
            .padding(12)
        }
        .frame(width: 340)
    }

    private var statusColor: Color {
        if model.watchError != nil || model.index?.error != nil || (model.index?.foldersFailed ?? 0) > 0 { return .orange }
        if model.refreshing || spotlight.busy { return .accentColor }
        return model.watching && !model.roots.isEmpty ? .green : .secondary
    }

    private var summary: String {
        if model.roots.isEmpty { return "Choose folders to get started" }
        if model.index?.phase == "paused" { return "Content indexing paused" }
        if model.refreshing {
            if let index = model.index, index.phase == "indexing", index.pending > 0 {
                return "Indexing \(index.pending.formatted()) remaining"
            }
            return "Checking for changes…"
        }
        let folders = model.roots.count == 1 ? "1 folder" : "\(model.roots.count.formatted()) folders"
        return model.watching ? "Watching \(folders)" : "Automatic refresh is off"
    }

    private var spotlightStatus: String {
        if spotlight.busy { return "Updating Spotlight…" }
        if spotlight.folders.isEmpty { return "Spotlight is off" }
        return spotlight.count == 1 ? "1 document sent to Spotlight" :
            "\(spotlight.count.formatted()) documents sent to Spotlight"
    }
}

struct MenuBarSettings: View {
    @ObservedObject var model: SearchModel
    @State private var folders: [String] = []
    @State private var originalFolders: [String] = []
    @State private var selection: String?
    @State private var watching = true
    @State private var includeInSpotlight = true
    @State private var showSpotlight = false
    @State private var loginStatus: SMAppService.Status = .notRegistered
    @State private var estimate: Int?
    @State private var estimating = false
    @State private var saved = false

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text("Search Settings").font(.title2.weight(.semibold))
            Text("Choose where Fast Search Itda looks for documents and Obsidian notes.")
                .foregroundStyle(.secondary)

            List(folders, id: \.self, selection: $selection) { folder in
                Label((folder as NSString).abbreviatingWithTildeInPath, systemImage: "folder").tag(folder)
            }
            .overlay {
                if folders.isEmpty {
                    Text("No folders selected").foregroundStyle(.secondary)
                }
            }
            .frame(height: 128)
            .accessibilityLabel("Search Folders")
            HStack {
                Button("Add Folder…", action: addFolders)
                Button("Remove") {
                    folders.removeAll { $0 == selection }
                    selection = nil
                }
                .disabled(selection == nil)
                Spacer()
                if let estimate {
                    Text(estimate == 1 ? "1 file in scope" : "\(estimate.formatted()) files in scope")
                        .font(.caption).foregroundStyle(.secondary)
                }
                Button("Preview Scope", action: previewScope).disabled(folders.isEmpty || estimating)
            }

            Divider()
            Toggle("Automatically refresh when files change", isOn: $watching)
            if model.spotlight.folders.isEmpty {
                Toggle("Show these folders in Spotlight", isOn: $includeInSpotlight)
            }
            HStack {
                Button("Spotlight Settings…") { showSpotlight = true }
                    .disabled(model.roots.isEmpty)
                Spacer()
                Toggle("Open at Login", isOn: Binding(get: {
                    loginStatus == .enabled || loginStatus == .requiresApproval
                }, set: setLogin))
            }
            if loginStatus == .requiresApproval {
                Text("Approve Fast Search Itda in System Settings → General → Login Items.")
                    .font(.caption).foregroundStyle(.secondary)
            }
            HStack {
                if saved { Text("Search settings saved.").font(.caption).foregroundStyle(.secondary) }
                if folders != originalFolders && originalFolders != model.roots {
                    Button("Reload Folders") { loadFolders() }
                }
                Spacer()
                Button("Save & Refresh") {
                    saved = model.save(folders, expectedRoots: originalFolders, watching: watching,
                                       spotlightEnabled: model.spotlight.folders.isEmpty && includeInSpotlight)
                    if saved { loadFolders() }
                }
                .disabled(folders.isEmpty || model.spotlight.busy)
                .keyboardShortcut(.defaultAction)
            }
        }
        .padding(22)
        .frame(width: 540)
        .onAppear {
            loadFolders()
            watching = UserDefaults.standard.object(forKey: "watchSearchFolders") as? Bool ?? true
            loginStatus = SMAppService.mainApp.status
        }
        .onChange(of: model.roots) { previous, latest in
            if folders == previous { loadFolders() }
        }
        .onChange(of: folders) { _, _ in estimate = nil }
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

    private func loadFolders() {
        folders = model.roots
        originalFolders = model.roots
    }

    private func previewScope() {
        let selection = folders
        estimating = true
        Task {
            defer { estimating = false }
            do {
                let count = try await Catalog.estimate(folders: selection)
                if folders == selection { estimate = count }
            } catch { model.error = error.localizedDescription }
        }
    }

    private func addFolders() {
        NSApplication.shared.activate()
        let picker = NSOpenPanel()
        picker.canChooseDirectories = true
        picker.canChooseFiles = false
        picker.allowsMultipleSelection = true
        picker.prompt = "Add"
        guard picker.runModal() == .OK else { return }
        for url in picker.urls where !folders.contains(url.path) { folders.append(url.path) }
    }

    private func setLogin(_ enabled: Bool) {
        do {
            if enabled { try SMAppService.mainApp.register() }
            else { try SMAppService.mainApp.unregister() }
        } catch { model.error = error.localizedDescription }
        loginStatus = SMAppService.mainApp.status
    }
}
