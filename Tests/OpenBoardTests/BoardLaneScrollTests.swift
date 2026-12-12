import AppKit
import XCTest
@testable import OpenBoard

final class BoardLaneScrollTests: XCTestCase {
    @MainActor func testMissingNativeViewUsesFallback() async {
        XCTAssertNil(BoardLaneScroll().scroll(by: 20))
    }

    @MainActor func testNativeScrollingClampsAndReversesAtEdges() async {
        final class FlippedDocument: NSView {
            override var isFlipped: Bool { true }
        }
        let view = NSScrollView(frame: CGRect(x: 0, y: 0, width: 240, height: 400))
        view.documentView = FlippedDocument(frame: CGRect(x: 0, y: 0, width: 240, height: 2000))
        let driver = BoardLaneScroll()
        driver.scrollView = view
        XCTAssertEqual(driver.scroll(by: 120), true)
        XCTAssertEqual(view.contentView.bounds.origin.y, 120)
        XCTAssertEqual(driver.scroll(by: 10000), true)
        XCTAssertEqual(view.contentView.bounds.maxY, 2000)
        XCTAssertEqual(driver.scroll(by: 20), false)
        XCTAssertEqual(driver.scroll(by: -10000), true)
        XCTAssertEqual(view.contentView.bounds.origin.y, 0)
        XCTAssertEqual(driver.scroll(by: -20), false)
    }
}
