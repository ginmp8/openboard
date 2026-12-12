import AppKit
import SwiftUI

/// Move the scroll view's clip origin directly at display cadence. SwiftUI still owns the content,
/// lazy layout and scroll geometry. If its native scroll view is unavailable, the caller falls back
/// to ScrollPosition. No private view types or hierarchy assumptions are required.
final class BoardLaneScroll {
    #if TEST_TOOLS
    static let enabled = ProcessInfo.processInfo.environment["APP_DRAG_PROFILE_NATIVE_SCROLL"] != "0"
    static var calls = 0
    #endif
    weak var scrollView: NSScrollView?

    func scroll(by step: CGFloat) -> Bool? {
        guard let scrollView, let document = scrollView.documentView else { return nil }
        let clip = scrollView.contentView
        var proposed = clip.bounds
        proposed.origin.y += document.isFlipped ? step : -step
        let origin = clip.constrainBoundsRect(proposed).origin
        guard origin != clip.bounds.origin else { return false }
        clip.scroll(to: origin)
        scrollView.reflectScrolledClipView(clip)
        #if TEST_TOOLS
        if DragProfile.active { Self.calls += 1 }
        #endif
        return true
    }
}

struct BoardLaneScrollProbe: NSViewRepresentable {
    let driver: BoardLaneScroll
    func makeNSView(context: Context) -> Probe { Probe(driver: driver) }
    func updateNSView(_ view: Probe, context: Context) { view.resolve() }

    final class Probe: NSView {
        let driver: BoardLaneScroll
        init(driver: BoardLaneScroll) {
            self.driver = driver
            super.init(frame: .zero)
        }
        required init?(coder: NSCoder) { fatalError("init(coder:) has not been implemented") }
        override func hitTest(_ point: NSPoint) -> NSView? { nil }
        override func viewDidMoveToWindow() { super.viewDidMoveToWindow(); resolve() }
        override func viewDidMoveToSuperview() { super.viewDidMoveToSuperview(); resolve() }
        func resolve() { driver.scrollView = enclosingScrollView }
    }
}
