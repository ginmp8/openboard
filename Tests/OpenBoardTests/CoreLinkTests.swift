import OpenBoardCore
import XCTest

final class CoreLinkTests: XCTestCase {
    // Exercise real UniFFI and SQLite calls from the XCTest bundle. A link-only
    // fixture could pass even if archive visibility broke the callable boundary.
    func testStoreRoundTrip() throws {
        let store = try ProjectStore.open(path: ":memory:")
        let project = try store.createProject(name: "SQLite link check")
        XCTAssertEqual(try store.projects(includeArchived: false).map(\.id), [project.id])
        let lane = try XCTUnwrap(store.lanes(projectId: project.id).first)
        var task = try store.createTask(laneId: lane.id, title: "Before", atTop: false)
        task.title = "After"
        _ = try store.updateTask(task: task)
        XCTAssertEqual(try store.tasks(projectId: project.id).map(\.title), ["After"])
    }
}
