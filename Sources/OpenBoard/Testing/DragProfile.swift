#if TEST_TOOLS
import AppKit
import OpenBoardCore
import SwiftUI

/// Opt-in release-build diagnostic. Records main-run-loop display callbacks, NOT GPU presentations.
/// All fixtures and output must live in /tmp; no per-frame logging or observable metric state.
final class DragProfile: NSObject {
    static var active = false
    static var taskBodies = 0
    static var cardBodies = 0
    static var laneBodies = 0
    static var chipMeasurements = 0
    static var flowLayouts = 0
    struct Timing {
        var calls = 0
        var total: Double = 0
        var maximum: Double = 0
    }
    static var timings: [String: Timing] = [:]
    static func startTiming() -> CFTimeInterval? { active ? CACurrentMediaTime() : nil }
    static func finishTiming(_ name: String, since start: CFTimeInterval?) {
        guard let start else { return }
        let duration = CACurrentMediaTime() - start
        var value = timings[name, default: Timing()]
        value.calls += 1; value.total += duration; value.maximum = max(value.maximum, duration)
        timings[name] = value
    }
    // SwiftUI may measure Layout on a background executor. These diagnostics count
    // main-thread work only; never hop or touch shared counters from layout workers.
    nonisolated static func onMain<T: Sendable>(_ operation: @MainActor () -> T) -> T? {
        guard Thread.isMainThread else { return nil }
        return MainActor.assumeIsolated { operation() }
    }

    private weak var window: NSWindow?
    private var occludedCallbacks = 0
    private var inactiveCallbacks = 0
    private var link: CADisplayLink?
    private var previous: CFTimeInterval?
    private var intervals: [Double] = []
    private var action: ((Double) -> Void)?
    private var started: CFTimeInterval = 0

    @objc private func frame(_ link: CADisplayLink) {
        let now = CACurrentMediaTime()
        if window?.occlusionState.contains(.visible) != true { occludedCallbacks += 1 }
        if !NSApp.isActive { inactiveCallbacks += 1 }
        if let previous { intervals.append((now - previous) * 1000) }
        previous = now
        action?(now - started)
    }

    private func phase(_ name: String, screen: NSScreen, action: ((Double) -> Void)? = nil) async -> [String: Any] {
        intervals = []; intervals.reserveCapacity(1000)
        previous = nil
        BoardLaneScroll.calls = 0
        Self.timings = [:]; occludedCallbacks = 0; inactiveCallbacks = 0
        self.action = action
        Self.taskBodies = 0; Self.cardBodies = 0; Self.laneBodies = 0; Self.chipMeasurements = 0; Self.flowLayouts = 0
        Self.active = true
        var before = rusage(); getrusage(RUSAGE_SELF, &before)
        started = CACurrentMediaTime()
        let link = screen.displayLink(target: self, selector: #selector(frame(_:)))
        let rate = Float(screen.maximumFramesPerSecond)
        link.preferredFrameRateRange = CAFrameRateRange(minimum: rate, maximum: rate, preferred: rate)
        self.link = link
        link.add(to: .main, forMode: .common)
        print("PROFILE BEGIN \(name) uptime \(started)")
        fflush(stdout)
        let seconds = min(30, max(6, Double(ProcessInfo.processInfo.environment["APP_DRAG_PROFILE_SECONDS"] ?? "6") ?? 6))
        try? await Task.sleep(for: .seconds(seconds))
        link.invalidate(); self.link = nil; self.action = nil
        let elapsed = CACurrentMediaTime() - started
        Self.active = false
        var after = rusage(); getrusage(RUSAGE_SELF, &after)
        func cpu(_ value: rusage) -> Double {
            Double(value.ru_utime.tv_sec + value.ru_stime.tv_sec) + Double(value.ru_utime.tv_usec + value.ru_stime.tv_usec) / 1_000_000
        }
        guard !intervals.isEmpty else { print("PROFILE invalid: no display callbacks"); exit(2) }
        let timings = Self.timings.mapValues { value in
            ["calls": Double(value.calls), "total_ms": value.total * 1000,
             "mean_us": value.total * 1_000_000 / Double(value.calls), "max_ms": value.maximum * 1000]
        }
        let ordered = intervals.sorted()
        func percentile(_ p: Double) -> Double { ordered.isEmpty ? 0 : ordered[min(ordered.count - 1, Int(Double(ordered.count - 1) * p))] }
        let result: [String: Any] = ["phase": name, "seconds": elapsed, "callbacks": ordered.count,
            "interval_p50_ms": percentile(0.5), "interval_p95_ms": percentile(0.95), "interval_p99_ms": percentile(0.99),
            "interval_max_ms": ordered.last ?? 0, "intervals_over_1_5_budget": intervals.filter { $0 > 1500 / Double(rate) }.count,
            "cpu_percent_one_core": (cpu(after) - cpu(before)) / elapsed * 100,
            "task_bodies": Self.taskBodies, "card_bodies": Self.cardBodies, "lane_bodies": Self.laneBodies,
            "chip_measurements": Self.chipMeasurements, "flow_layouts": Self.flowLayouts,
            "intervals_ms": intervals, "timings": timings,
            "native_scroll_calls": BoardLaneScroll.calls, "native_scroll_requested": BoardLaneScroll.enabled,
            "card_compositing": CardRasterExperiment.enabled,
            "glass_content_compositing": CardRasterExperiment.glassEnabled,
            "occluded_callbacks": occludedCallbacks, "inactive_callbacks": inactiveCallbacks]
        print("PROFILE \(name): p95 \(percentile(0.95)) ms; cards \(Self.cardBodies); chip measurements \(Self.chipMeasurements)")
        fflush(stdout)
        return result
    }

    static func runIfRequested(model: AppModel) async {
        guard let output = ProcessInfo.processInfo.environment["APP_DRAG_PROFILE"] else { return }
        guard let store = ProcessInfo.processInfo.environment["APP_STORE"], Launch.isTemporary(store), Launch.isTemporary(output) else { exit(2) }
        try? await Task.sleep(for: .seconds(1))
        guard let window = NSApp.windows.first(where: { $0.isVisible && $0.canBecomeMain }),
              let project = model.projects.first else { exit(2) }
        window.setContentSize(NSSize(width: 1500, height: 900))
        NSApp.activate(); window.makeKeyAndOrderFront(nil)
        model.destination = .project(project.id); model.projectTab = .workItems
        model.defaults.set(WorkLayout.kanban.rawValue, forKey: SettingKey.workLayout)
        // The fixture selects persisted values, independent of the UI enum's name.
        let cardStyle = ProcessInfo.processInfo.environment["APP_DRAG_PROFILE_CARD_STYLE"] == "glass" ? "glass" : "solid"
        model.defaults.set(cardStyle, forKey: SettingKey.cardStyle)
        model.clearFilters()
        guard let lane = model.lanes.first(where: { $0.status == .todo }) else { exit(2) }
        do {
            let labels = try model.store.labels(projectId: project.id)
            for i in 0..<80 {
                var task = try model.store.createTask(laneId: lane.id, title: i.isMultiple(of: 3) ? "A wrapping card title for repeatable rendering measurements \(i)" : "Profile card \(i)", atTop: false)
                task.priority = .high
                task.dueDate = "2026-12-20"
                _ = try model.store.updateTask(task: task)
                _ = try model.store.setTaskLabels(taskId: task.id, labelIds: Array(labels.prefix(2).map(\.id)))
            }
        } catch { print("PROFILE fixture error: \(error)"); exit(2) }
        model.reloadTasks()
        try? await Task.sleep(for: .seconds(2))
        guard let screen = window.screen, let task = model.tasks(in: lane).first,
              let frame = model.boardDrag.geometry.cards[task.id], let viewport = model.boardDrag.geometry.viewports[lane.id] else { exit(2) }
        let profiler = DragProfile()
        profiler.window = window
        let drag = model.boardDrag
        let start = CGPoint(x: frame.midX, y: frame.midY)
        var results: [[String: Any]] = []
        results.append(await profiler.phase("idle", screen: screen))
        let environment = ProcessInfo.processInfo.environment
        let phases = Set((environment["APP_DRAG_PROFILE_PHASES"] ?? "sweep,down,up").split(separator: ",").map(String.init))
        guard !phases.isEmpty, phases.isSubset(of: ["sweep", "down", "up"]) else { exit(2) }
        let rounds = min(3, max(1, Int(environment["APP_DRAG_PROFILE_ROUNDS"] ?? "3") ?? 3))
        for round in 1...rounds {
            if phases.contains("sweep") {
                results.append(await profiler.phase("sweep-\(round)", screen: screen) { elapsed in
                    let y = viewport.midY + CGFloat(sin(elapsed * .pi)) * (viewport.height / 2 - 90)
                    drag.update(task, location: CGPoint(x: viewport.midX, y: y), start: start, model: model)
                })
            }
            if phases.contains("down") {
                drag.update(task, location: CGPoint(x: viewport.midX, y: viewport.maxY - 4), start: start, model: model)
                results.append(await profiler.phase("down-\(round)", screen: screen))
            }
            if phases.contains("up") {
                drag.update(task, location: CGPoint(x: viewport.midX, y: viewport.minY + 4), start: start, model: model)
                results.append(await profiler.phase("up-\(round)", screen: screen))
            }
            guard drag.pointer.task?.id == task.id, model.dragging != nil else {
                print("PROFILE lost active drag"); exit(2)
            }
        }
        drag.abandon(task, model: model)
        try? await Task.sleep(for: .seconds(1))
        guard model.dragging == nil else { print("PROFILE drag did not finish"); exit(2) }
        results.append(await profiler.phase("settled", screen: screen))
        let report: [String: Any] = ["measurement": "main-run-loop display callback intervals, not presentation times", "display_hz": screen.maximumFramesPerSecond,
            "os": ProcessInfo.processInfo.operatingSystemVersionString, "window_points": [1500, 900], "card_style": cardStyle, "results": results]
        do { try JSONSerialization.data(withJSONObject: report, options: [.prettyPrinted, .sortedKeys]).write(to: URL(fileURLWithPath: output)) }
        catch { print(error); exit(2) }
        NSApp.terminate(nil)
    }
}
#endif
