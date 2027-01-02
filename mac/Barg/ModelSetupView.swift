import BargCore
import SwiftUI

/// First run: choose a reading model, then install it. Nothing is downloaded until the user
/// accepts the chosen model's licence. The same structure and copy as Barg for Windows.
struct ModelSetupView: View {
    /// The selected model's setup.
    let setup: ModelSetup
    @Binding var selection: ReadingModel
    @State private var accepted = false
    /// Cards side by side when there's room for two readable columns, stacked otherwise.
    @State private var sideBySide = true
    /// The scroll view's visible height: what the page can fill without scrolling.
    @State private var visibleHeight: CGFloat = 0

    private var model: ModelDescriptor { setup.descriptor }
    private var size: String { model.downloadSize.formatted(.byteCount(style: .file)) }

    var body: some View {
        // The welcome sits at the top and the cards take the spare height (up to a point), so a tall
        // window doesn't leave an empty band. The page fills exactly the visible area (the scroll
        // container, which excludes the title bar and the bottom bar), so it scrolls only when it
        // doesn't fit.
        ScrollView {
            VStack(alignment: .leading, spacing: 32) {
                welcome
                VStack(alignment: .leading, spacing: 16) {
                    Text("Choose a Reading Model")
                        .font(.title3.bold())
                    let layout = sideBySide ? AnyLayout(HStackLayout(alignment: .top, spacing: 12)) : AnyLayout(VStackLayout(spacing: 12))
                    layout { cards }
                        .frame(minHeight: sideBySide ? 230 : nil, maxHeight: sideBySide ? 280 : nil)
                        .onGeometryChange(for: Bool.self) { $0.size.width >= 2 * 280 + 12 } action: { sideBySide = $0 }
                    Label("Each can work better on different books. You can download the other one later in Settings and try both.", systemImage: "gearshape")
                        .font(.callout)
                        .foregroundStyle(.secondary)
                }
            }
            .frame(maxWidth: 760, alignment: .leading)
            .scenePadding()
            .frame(maxWidth: .infinity, minHeight: visibleHeight, alignment: .top)
        }
        .scrollBounceBehavior(.basedOnSize)
        .onScrollGeometryChange(for: CGFloat.self) { $0.containerSize.height } action: { _, height in
            visibleHeight = height
        }
        .bottomBar { installBar.scenePadding() }
        .onChange(of: selection) { accepted = false }
    }

    private var welcome: some View {
        HStack(spacing: 16) {
            Image(nsImage: NSApp.applicationIconImage)
                .resizable()
                .frame(width: 72, height: 72)
                .accessibilityHidden(true)
            VStack(alignment: .leading, spacing: 4) {
                Text("Welcome to Barg")
                    .font(.largeTitle.bold())
                Text("Barg reads your Persian books with an OCR model that runs on this Mac. Models aren’t part of the app: choose one and Barg downloads it once. Your books stay on this Mac unless you choose to fix them with AI.")
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
    }

    @ViewBuilder
    private var cards: some View {
        ForEach(ReadingModel.allCases) { candidate in
            ModelCard(model: candidate, isSelected: candidate == selection) { selection = candidate }
                .disabled(isInstalling)
        }
    }

    // MARK: - Install

    private var installBar: some View {
        HStack(alignment: .center, spacing: 16) {
            VStack(alignment: .leading, spacing: 4) {
                status
                Toggle(isOn: $accepted) {
                    Text("I accept the \(model.licenseName) license")
                }
                .disabled(isInstalling)
                HStack(spacing: 4) {
                    Text(model.isNonCommercial
                         ? "Non-commercial use only."
                         : "Free for any use, as long as its notices are kept.")
                        .foregroundStyle(.secondary)
                    Link("Read the license", destination: model.licenseURL)
                }
                .font(.callout)
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            // Stays in place while installing, so the bar keeps its layout.
            Button(buttonTitle, action: install)
                .prominentButtonStyle()
                .controlSize(.large)
                .keyboardShortcut(.defaultAction)
                .disabled(!accepted || isInstalling)
        }
    }

    private var shortName: String { setup.model.shortName }

    private var buttonTitle: String {
        switch setup.phase {
        case .downloading: "Downloading \(shortName)…"
        case .failed, .needsDownload(damaged: true): "Download \(shortName) Again (\(size))"
        default: "Download \(shortName) (\(size))"
        }
    }

    private func install() {
        Task { await setup.download() }
    }

    private var isInstalling: Bool {
        if case .downloading = setup.phase { true } else { false }
    }

    @ViewBuilder
    private var status: some View {
        switch setup.phase {
        case .downloading(let fraction):
            let total = model.downloadSize
            let format = ByteCountFormatStyle(style: .file, spellsOutZero: false)
            HStack(spacing: 12) {
                ProgressView(value: fraction)
                    .accessibilityLabel("Downloading \(shortName)")
                Text("\(Int(fraction * Double(total)).formatted(format)) of \(total.formatted(format))")
                    .foregroundStyle(.secondary)
                    .monospacedDigit()
                    .fixedSize()
            }
        case .needsDownload(damaged: true):
            Label("The model files on this Mac didn’t pass their check.", systemImage: "exclamationmark.triangle.fill")
                .symbolRenderingMode(.multicolor)
        case .failed(let message):
            Label(message, systemImage: "exclamationmark.triangle.fill")
                .symbolRenderingMode(.multicolor)
                .textSelection(.enabled)
        case .needsDownload(damaged: false), .checking, .ready:
            EmptyView()
        }
    }
}

// MARK: - Model card

/// One reading model to choose: its name, a plain summary, and a few labelled indicators.
private struct ModelCard: View {
    let model: ReadingModel
    let isSelected: Bool
    let select: () -> Void

    var body: some View {
        let shape = RoundedRectangle(cornerRadius: 16, style: .continuous)
        Button(action: select) {
            VStack(alignment: .leading, spacing: 12) {
                HStack(alignment: .top) {
                    Image(systemName: model.symbol)
                        .font(.title)
                        .foregroundStyle(.tint)
                        .frame(width: 52, height: 52)
                        .background(.tint.opacity(0.12), in: RoundedRectangle(cornerRadius: 12, style: .continuous))
                    Spacer()
                    Image(systemName: isSelected ? "checkmark.circle.fill" : "circle")
                        .font(.title2)
                        .foregroundStyle(isSelected ? AnyShapeStyle(.tint) : AnyShapeStyle(.tertiary))
                }
                Text(model.displayName)
                    .font(.title3.weight(.semibold))
                // Two lines kept for every summary, so both cards line up whatever the wording.
                Text(model.summary)
                    .foregroundStyle(.secondary)
                    .lineLimit(2, reservesSpace: true)
                // The facts sit at the foot of the card, however tall the window makes it.
                Spacer(minLength: 4)
                Divider()
                Grid(alignment: .leading, horizontalSpacing: 16, verticalSpacing: 8) {
                    ForEach(model.indicators, id: \.label) { indicator in
                        GridRow {
                            Text(indicator.label)
                                .foregroundStyle(.secondary)
                            Text(indicator.value)
                        }
                    }
                }
                .font(.callout)
            }
            .padding(20)
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
            .contentShape(shape)
        }
        .buttonStyle(.plain)
        .background(shape.fill(.background.secondary))
        .overlay {
            shape.strokeBorder(isSelected ? AnyShapeStyle(.tint) : AnyShapeStyle(.separator), lineWidth: isSelected ? 2 : 1)
        }
        .accessibilityElement(children: .combine)
        .accessibilityAddTraits(isSelected ? [.isButton, .isSelected] : .isButton)
    }
}

// MARK: - Copy

/// How the setup screen and Settings describe each model: each on its own terms, with facts only
/// (size, licence). Barg doesn't recommend one over the other; each can work better on different books.
extension ReadingModel {
    var shortName: String {
        switch self {
        case .bina: "Bina"
        case .ketab: "Ketab"
        }
    }

    /// Neutral: what each model was made for, not how good it is.
    var symbol: String {
        switch self {
        case .bina: "doc.viewfinder"
        case .ketab: "book.closed"
        }
    }

    var displayName: String {
        switch self {
        case .bina: "Bina 0.4 Microscopy"
        case .ketab: "Ketab OCR"
        }
    }

    var summary: String {
        switch self {
        case .bina: "The model Barg launched with, made for Persian scans."
        case .ketab: "A newer model, made for printed Persian books."
        }
    }

    var indicators: [(label: String, value: String)] {
        let size = descriptor.downloadSize.formatted(.byteCount(style: .file))
        return switch self {
        case .bina: [("Download", size), ("License", "CC BY-NC 4.0, non-commercial use only")]
        case .ketab: [("Download", size), ("License", "Apache 2.0, free for any use")]
        }
    }
}
