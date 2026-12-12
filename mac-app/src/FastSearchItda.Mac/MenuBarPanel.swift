import AppKit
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
                if let ai = aiStatus {
                    Label(ai, systemImage: "sparkles").font(.caption).foregroundStyle(.secondary)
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

    private var aiStatus: String? {
        guard let index = model.index, let total = index.embeddable, let done = index.embedded, total > 0 else { return nil }
        if let problem = index.embedProblem { return problem }
        if done >= total { return "AI search ready for \(total.formatted()) documents" }
        return model.embedding ? "Preparing AI search: \(done.formatted()) of \(total.formatted()) documents"
            : "AI search covers \(done.formatted()) of \(total.formatted()) documents"
    }

    private var spotlightStatus: String {
        if spotlight.busy { return "Updating Spotlight…" }
        if spotlight.folders.isEmpty { return "Spotlight is off" }
        return spotlight.count == 1 ? "1 document sent to Spotlight" :
            "\(spotlight.count.formatted()) documents sent to Spotlight"
    }
}
