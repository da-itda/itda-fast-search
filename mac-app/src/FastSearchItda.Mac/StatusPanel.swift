import AppKit
import OSLog
import SwiftUI


@MainActor
final class StatusPanel: NSPanel {
    private static let mouseDown: NSEvent.EventTypeMask = [.leftMouseDown, .rightMouseDown, .otherMouseDown]
    private let logger = Logger(subsystem: "com.itda.fast-search-itda", category: "StatusPanel")

    private weak var anchor: NSStatusBarButton?
    private var localMonitor: Any?
    private var globalMonitor: Any?

    init(content: MenuBarPanel) {
        super.init(contentRect: .zero, styleMask: [.borderless],
                   backing: .buffered, defer: false)
        title = "Fast Search Itda"
        level = .popUpMenu
        isOpaque = false
        backgroundColor = .clear
        hasShadow = true
        // macOS may refuse to activate a menu bar app; the panel must still show. Outside clicks and Esc close it.
        hidesOnDeactivate = false
        isReleasedWhenClosed = false
        collectionBehavior = [.moveToActiveSpace, .fullScreenAuxiliary]

        contentView = NSHostingView(rootView: content
            .fixedSize()
            .background(Color(nsColor: .windowBackgroundColor), in: RoundedRectangle(cornerRadius: 14))
            .onGeometryChange(for: CGSize.self, of: { $0.size }) { [weak self] size in
                self?.reposition(size: size)
            })
    }

    override var canBecomeKey: Bool { true }

    func show(attachedTo button: NSStatusBarButton) {
        logger.debug("Menu panel requested; visible \(self.isVisible), active \(NSApplication.shared.isActive)")
        guard !isVisible, let contentView else { return }
        anchor = button
        guard reposition(size: contentView.fittingSize) else {
            logger.debug("Menu panel has no place to open")
            anchor = nil
            return
        }
        NSApplication.shared.activate()
        makeKeyAndOrderFront(nil)
        startMonitoring()
        logger.debug("Menu panel opened")
    }

    func dismiss() {
        guard anchor != nil else { return }
        if let localMonitor {
            NSEvent.removeMonitor(localMonitor)
            self.localMonitor = nil
        }
        if let globalMonitor {
            NSEvent.removeMonitor(globalMonitor)
            self.globalMonitor = nil
        }
        anchor = nil
        orderOut(nil)
        logger.debug("Menu panel dismissed")
    }

    @discardableResult
    private func reposition(size: CGSize) -> Bool {
        guard let anchor, size.width > 0, size.height > 0 else { return false }
        var buttonFrame = CGRect.null
        var area: CGRect?
        if let window = anchor.window {
            buttonFrame = window.convertToScreen(anchor.convert(anchor.bounds, to: nil))
            area = NSScreen.screens.first { $0.frame.contains(CGPoint(x: buttonFrame.midX, y: buttonFrame.midY)) }?.visibleFrame
        }
        // A crowded menu bar can hide the icon behind the notch; then open at the top right of the main screen.
        if area == nil {
            guard let screen = NSScreen.main ?? NSScreen.screens.first else { return false }
            area = screen.visibleFrame
            buttonFrame = CGRect(x: screen.visibleFrame.maxX - 60, y: screen.visibleFrame.maxY, width: 24, height: 0)
            logger.debug("Menu bar icon is hidden; using the screen corner")
        }
        let placement = Self.placement(size: size, under: buttonFrame, within: area!)
        guard !placement.isEmpty else { return false }
        if frame != placement { setFrame(placement, display: isVisible) }
        return true
    }

    static func placement(size: CGSize, under button: CGRect, within screen: CGRect) -> CGRect {
        let spacing: CGFloat = 6
        let left = screen.minX + spacing
        let right = screen.maxX - spacing
        let top = min(button.minY, screen.maxY) - spacing
        let bottom = screen.minY + spacing
        let width = min(ceil(size.width), right - left)
        let height = min(ceil(size.height), top - bottom)
        let x = min(max(floor(button.midX - width / 2), left), right - width)
        return CGRect(x: x, y: top - height, width: width, height: height)
    }

    private func startMonitoring() {
        localMonitor = NSEvent.addLocalMonitorForEvents(matching: Self.mouseDown.union(.keyDown)) { [weak self] event in
            guard let self else { return event }
            if event.type == .keyDown {
                if self.isKeyWindow, event.keyCode == 53 {
                    self.dismiss()
                    return nil
                }
            } else if event.window !== self {
                self.dismissIfOutside()
            }
            return event
        }
        globalMonitor = NSEvent.addGlobalMonitorForEvents(matching: Self.mouseDown) { [weak self] _ in
            self?.dismissIfOutside()
        }
    }

    private func dismissIfOutside() {
        // The status button handles its own click so it can toggle the panel.
        if let anchor, let window = anchor.window,
           window.convertToScreen(anchor.convert(anchor.bounds, to: nil)).contains(NSEvent.mouseLocation) {
            return
        }
        dismiss()
    }
}
