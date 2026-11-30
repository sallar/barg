import SwiftUI

struct ContentView: View {
    let setup: ModelSetup
    let conversion: Conversion
    let choosePDF: () -> Void
    let convert: (URL) -> Void

    var body: some View {
        Group {
            switch setup.phase {
            case .checking:
                ProgressView("Checking the reading model…")
            case .ready:
                ConversionView(conversion: conversion, choosePDF: choosePDF, convert: convert)
            case .needsDownload, .downloading, .failed:
                ModelSetupView(setup: setup)
            }
        }
        .frame(minWidth: 560, idealWidth: 620, minHeight: 480, idealHeight: 560)
    }
}
