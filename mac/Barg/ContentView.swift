import BargCore
import SwiftUI

struct ContentView: View {
    let setup: ModelSetup
    let conversion: Conversion
    let ai: AISetup
    let choosePDF: () -> Void
    let convert: (URL) -> Void
    @Binding var readingModel: ReadingModel
    @Environment(\.motion) private var motion

    private enum Screen { case checking, setup, ready }

    private var screen: Screen {
        switch setup.phase {
        case .checking: .checking
        case .ready: .ready
        case .needsDownload, .downloading, .failed: .setup
        }
    }

    var body: some View {
        ZStack {
            switch screen {
            case .checking:
                ProgressView("Checking the reading model…")
                    .transition(motion.transition)
            case .ready:
                ConversionView(conversion: conversion, ai: ai, choosePDF: choosePDF, convert: convert)
                    .transition(motion.transition)
            case .setup:
                ModelSetupView(setup: setup, selection: $readingModel)
                    .transition(motion.transition)
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .animation(motion.animation, value: screen)
        .frame(minWidth: 600, minHeight: 480)
    }
}
