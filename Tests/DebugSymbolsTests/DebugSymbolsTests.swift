import XCTest

// Keep the KeyPath debug-index reproduction in a real XCTest bundle. A successful
// test alone is insufficient: also check its build log and verify its DWARF inputs.
final class DebugSymbolsTests: XCTestCase {
    private struct Item {
        var value: Int
        var title: String
    }

    @inline(never)
    private func total(_ items: [Item], at keyPath: KeyPath<Item, Int>) -> Int {
        items.reduce(0) { $0 + $1[keyPath: keyPath] }
    }

    func testKeyPathDebugInfoFixture() {
        XCTAssertEqual(total([Item(value: 19, title: "first"),
                              Item(value: 23, title: "second")], at: \.value), 42)
    }
}
