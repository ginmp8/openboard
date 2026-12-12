#if TEST_TOOLS
import Foundation

/// Disable compositing only for controlled release-build comparisons.
enum CardRasterExperiment {
    static let glassEnabled = ProcessInfo.processInfo.environment["APP_DRAG_PROFILE_COMPOSITE_GLASS"] != "0"
    static let enabled = ProcessInfo.processInfo.environment["APP_DRAG_PROFILE_RASTER_CARDS"] != "0"
}
#endif
