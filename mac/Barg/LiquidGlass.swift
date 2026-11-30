import SwiftUI

// Barg runs on macOS 15, but Liquid Glass arrived in macOS 26. These pick the glass version
// when it exists and the closest standard look before it, so views don't repeat the checks.
extension View {
    @ViewBuilder
    func prominentButtonStyle() -> some View {
        if #available(macOS 26, *) {
            buttonStyle(.glassProminent)
        } else {
            buttonStyle(.borderedProminent)
        }
    }

    @ViewBuilder
    func glassButtonStyle() -> some View {
        if #available(macOS 26, *) {
            buttonStyle(.glass)
        } else {
            buttonStyle(.bordered)
        }
    }

    /// A bar along the bottom edge that the content scrolls under: the scroll edge effect on
    /// macOS 26, the bar material before it.
    @ViewBuilder
    func bottomBar(@ViewBuilder _ content: () -> some View) -> some View {
        if #available(macOS 26, *) {
            safeAreaBar(edge: .bottom, content: content)
        } else {
            safeAreaInset(edge: .bottom) { content().background(.bar) }
        }
    }
}

/// Animations that move things on screen, or a cross-fade when the user asks for reduced motion.
struct Motion {
    let reduced: Bool

    var animation: Animation { reduced ? .easeInOut(duration: 0.2) : .smooth }
    var transition: AnyTransition { reduced ? .opacity : AnyTransition(.blurReplace) }
}

extension EnvironmentValues {
    var motion: Motion { Motion(reduced: accessibilityReduceMotion) }
}
