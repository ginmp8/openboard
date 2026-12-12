import SwiftUI

/// Lays children out in rows, wrapping when a row is full. SwiftUI invalidates the cache when
/// this layout or its subviews change; pointer motion and placement reuse the intrinsic sizes.
nonisolated struct FlowLayout: Layout {
    var spacing: CGFloat = 4

    nonisolated struct Cache {
        let sizes: [CGSize]
        private var width: CGFloat?
        private var spacing: CGFloat?
        private var measuredWidth: CGFloat?
        private var measuredSizes: [CGSize] = []
        private var result = Arrangement()

        init(sizes: [CGSize]) { self.sizes = sizes }

        mutating func arrangement(
            width: CGFloat, spacing: CGFloat,
            measureOversized: (Int, CGFloat) -> CGSize
        ) -> Arrangement {
            if self.width == width && self.spacing == spacing { return result }
            self.width = width
            self.spacing = spacing
            // Only oversized children need a width proposal. Keep these measurements
            // through placement and spacing changes; invalidate them when width changes.
            if measuredWidth != width {
                measuredWidth = width
                measuredSizes = sizes.enumerated().map { index, ideal in
                    ideal.width > width ? measureOversized(index, width) : ideal
                }
            }
            result = Arrangement(sizes: measuredSizes, width: width, spacing: spacing)
            #if TEST_TOOLS
            DragProfile.onMain { if DragProfile.active { DragProfile.flowLayouts += 1 } }
            #endif
            return result
        }
    }

    nonisolated struct Arrangement {
        var size: CGSize = .zero
        var origins: [CGPoint] = []
        var sizes: [CGSize] = []

        init() {}

        init(sizes: [CGSize], width: CGFloat, spacing: CGFloat) {
            self.sizes = sizes
            origins.reserveCapacity(sizes.count)
            var rowWidth: CGFloat = 0
            var rowHeight: CGFloat = 0
            var y: CGFloat = 0
            var rowIsEmpty = true
            for item in sizes {
                let needed = rowIsEmpty ? item.width : rowWidth + spacing + item.width
                if needed > width && !rowIsEmpty {
                    size.width = max(size.width, rowWidth)
                    y += rowHeight + spacing
                    rowWidth = 0; rowHeight = 0; rowIsEmpty = true
                }
                let x = rowIsEmpty ? 0 : rowWidth + spacing
                origins.append(CGPoint(x: x, y: y))
                rowWidth = x + item.width
                rowHeight = max(rowHeight, item.height)
                rowIsEmpty = false
            }
            size = CGSize(width: max(size.width, rowWidth), height: y + rowHeight)
        }
    }

    func makeCache(subviews: Subviews) -> Cache {
        #if TEST_TOOLS
        let timingStart = DragProfile.onMain { DragProfile.startTiming() } ?? nil
        defer { DragProfile.onMain { DragProfile.finishTiming("chip_measurement", since: timingStart) } }
        #endif
        #if TEST_TOOLS
        DragProfile.onMain { if DragProfile.active { DragProfile.chipMeasurements += subviews.count } }
        #endif
        return Cache(sizes: subviews.map { $0.sizeThatFits(.unspecified) })
    }

    // The default updateCache recreates intrinsic measurements for changed text, settings,
    // or children. Width changes remeasure only children wider than the available space.
    func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout Cache) -> CGSize {
        #if TEST_TOOLS
        let timingStart = DragProfile.onMain { DragProfile.startTiming() } ?? nil
        defer { DragProfile.onMain { DragProfile.finishTiming("chip_size_layout", since: timingStart) } }
        #endif
        return cache.arrangement(width: max(0, proposal.width ?? .infinity), spacing: spacing) { index, width in
            subviews[index].sizeThatFits(ProposedViewSize(width: width, height: nil))
        }.size
    }

    func placeSubviews(in bounds: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout Cache) {
        #if TEST_TOOLS
        let timingStart = DragProfile.onMain { DragProfile.startTiming() } ?? nil
        defer { DragProfile.onMain { DragProfile.finishTiming("chip_placement", since: timingStart) } }
        #endif
        let layout = cache.arrangement(width: max(0, bounds.width), spacing: spacing) { index, width in
            subviews[index].sizeThatFits(ProposedViewSize(width: width, height: nil))
        }
        for index in subviews.indices {
            let origin = layout.origins[index]
            subviews[index].place(at: CGPoint(x: bounds.minX + origin.x, y: bounds.minY + origin.y),
                                  proposal: ProposedViewSize(layout.sizes[index]))
        }
    }
}
