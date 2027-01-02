import AppKit
import BargCore
import QuickLookThumbnailing
import SwiftUI
import UniformTypeIdentifiers

struct ConversionView: View {
    @Bindable var conversion: Conversion
    let ai: AISetup
    let choosePDF: () -> Void
    let convert: (URL) -> Void
    @State private var isTargeted = false
    @State private var preparing: Preparing?
    @State private var removing: SavedReview.Summary?
    @Environment(\.motion) private var motion

    private struct Preparing: Identifiable {
        let book: FixableBook
        let isRest: Bool
        let id = UUID()
    }

    private enum Screen { case idle, running, finished, fixing, reviewing, failed }

    private var screen: Screen {
        switch conversion.phase {
        case .idle: .idle
        case .running: .running
        case .finished: conversion.fixRun != nil ? .fixing : conversion.isReviewingFixes ? .reviewing : .finished
        case .failed: .failed
        }
    }

    var body: some View {
        ZStack {
            content
                .transition(motion.transition)
                .id(screen)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .animation(motion.animation, value: screen)
        .dropDestination(for: URL.self) { urls, _ in
            guard !conversion.isRunning, let pdf = urls.first(where: { $0.pathExtension.lowercased() == "pdf" }) else { return false }
            convert(pdf)
            return true
        } isTargeted: { isTargeted = $0 && !conversion.isRunning }
        .overlay {
            // Over a finished book or an error, a drag shows the same well the empty window has.
            if isTargeted && screen != .idle {
                DropWell(isTargeted: true) { dropPrompt }
                    .background(.regularMaterial)
                    .transition(.opacity)
            }
        }
        .animation(motion.animation, value: isTargeted)
        .sheet(item: $preparing) { fix in
            FixSheet(setup: ai, book: fix.book, isRest: fix.isRest, replacesFixes: conversion.fixes != nil && !fix.isRest) {
                conversion.fix(with: $0, onlyUnchecked: fix.isRest)
            }
        }
        .alert("Continue the Review of “\(conversion.reopened?.review.title ?? "")”?",
               isPresented: Binding { conversion.reopened != nil } set: { if !$0 { conversion.reopened = nil } }, presenting: conversion.reopened) { book in
            Button("Continue Review") { conversion.resume(book.review, pdf: book.pdf) }
                .keyboardShortcut(.defaultAction)
            Button("Convert Again") { conversion.convert(book.pdf, models: book.models, checkSpelling: book.checkSpelling) }
            Button("Cancel", role: .cancel) {}
        } message: { _ in
            Text("You’ve fixed this book with AI before. Barg saved the changes, so you don’t have to pay for them again.")
        }
        .alert("Remove the Review of “\(removing?.title ?? "")”?",
               isPresented: Binding { removing != nil } set: { if !$0 { removing = nil } }, presenting: removing) { review in
            Button("Remove", role: .destructive) { conversion.remove(review) }
            Button("Cancel", role: .cancel) {}
        } message: { _ in
            Text("This can’t be undone. The EPUB stays as it is, but to review its changes you’d have to pay for a new run.")
        }
        .alert("Fix with AI", isPresented: Binding { conversion.fixFailure != nil } set: { if !$0 { conversion.fixFailure = nil } }) {
        } message: {
            Text(conversion.fixFailure ?? "")
        }
    }

    @ViewBuilder
    private var content: some View {
        switch conversion.phase {
        case .idle:
            VStack(spacing: 0) {
                DropWell(isTargeted: isTargeted) {
                    if isTargeted { dropPrompt } else { emptyPrompt }
                }
                if !conversion.reviews.isEmpty {
                    SavedReviewsView(reviews: conversion.reviews, resume: { conversion.resume($0) }) { removing = $0 }
                }
            }
        case .running(let run):
            RunningView(run: run, cancel: conversion.cancel)
        case .finished(let result, let pdf, let seconds):
            if let run = conversion.fixRun {
                FixingView(run: run, pdf: pdf, cancel: conversion.cancel)
            } else if conversion.isReviewingFixes, let fixes = conversion.fixes {
                FixReviewView(conversion: conversion, fixes: fixes, prepareFix: prepareFix)
            } else {
                ResultView(result: result, pdf: pdf, seconds: seconds, hasFixes: conversion.fixes != nil, savedResult: conversion.savedResult,
                           fixWithAI: { if conversion.fixes == nil { prepareFix(isRest: false) } else { conversion.isReviewingFixes = true } },
                           convertAnother: choosePDF)
            }
        case .failed(let pdf, let message):
            DropWell(isTargeted: false) {
                ContentUnavailableView {
                    Label("Couldn’t Convert “\(pdf.lastPathComponent)”", systemImage: "exclamationmark.triangle")
                } description: {
                    Text(message)
                        .textSelection(.enabled)
                } actions: {
                    Button("Try Again") { convert(pdf) }
                        .prominentButtonStyle()
                        .keyboardShortcut(.defaultAction)
                    Button("Choose Another PDF…", action: choosePDF)
                        .glassButtonStyle()
                }
                .controlSize(.large)
            }
        }
    }

    private func prepareFix(isRest: Bool) {
        if let book = conversion.fixableBook(onlyUnchecked: isRest) {
            preparing = Preparing(book: book, isRest: isRest)
        } else {
            conversion.fixFailure = "The reading model that read this book isn’t on this Mac any more. Choose it in Settings and download it, then try again."
        }
    }

    private var emptyPrompt: some View {
        ContentUnavailableView {
            Label {
                Text("Drop a Persian PDF")
            } icon: {
                Image(systemName: "arrow.down.doc")
            }
        } description: {
            Text("Barg reads a scanned or digital book and saves a right-to-left EPUB next to it.")
        } actions: {
            Button("Choose PDF…", action: choosePDF)
                .prominentButtonStyle()
                .controlSize(.large)
        }
    }

    private var dropPrompt: some View {
        ContentUnavailableView {
            Label {
                Text("Release to Convert")
            } icon: {
                Image(systemName: "arrow.down.doc.fill")
                    .foregroundStyle(.tint)
                    .symbolEffect(.bounce, options: .nonRepeating)
            }
        } description: {
            Text("The EPUB is saved next to the PDF.")
        }
    }
}

// MARK: - Drop well

/// The window's drop target: a dashed outline that turns solid and tinted while a file is over it.
private struct DropWell<Content: View>: View {
    let isTargeted: Bool
    @ViewBuilder let content: Content
    @Environment(\.colorSchemeContrast) private var contrast

    var body: some View {
        let shape = RoundedRectangle(cornerRadius: 20, style: .continuous)
        content
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .background {
                shape.fill(.tint.opacity(isTargeted ? 0.08 : 0))
            }
            .overlay {
                shape.strokeBorder(isTargeted ? AnyShapeStyle(.tint) : AnyShapeStyle(contrast == .increased ? .secondary : .tertiary),
                                   style: StrokeStyle(lineWidth: isTargeted ? 2 : 1.5, dash: isTargeted ? [] : [6, 5]))
            }
            .safeAreaInset(edge: .bottom) {
                Label("Books are converted on this Mac. Nothing is uploaded unless you choose Fix with AI.", systemImage: "lock")
                    .font(.footnote)
                    .foregroundStyle(.secondary)
                    .padding(.bottom)
            }
            .scenePadding()
    }
}

// MARK: - Saved reviews

/// The books whose AI changes can still be reviewed, below the drop well.
private struct SavedReviewsView: View {
    let reviews: [SavedReview.Summary]
    let resume: (SavedReview.Summary) -> Void
    let remove: (SavedReview.Summary) -> Void
    private static let rowHeight = 52.0, rowsShown = 2

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            Text("AI Reviews")
                .font(.headline)
            ScrollView {
                VStack(spacing: 0) {
                    ForEach(reviews) { review in
                        row(review)
                            .frame(height: Self.rowHeight)
                            .overlay(alignment: .top) { if review.id != reviews.first?.id { Divider() } }
                    }
                }
                .padding(.horizontal, 12)
            }
            .scrollBounceBehavior(.basedOnSize)
            // Half a row more shows that the list goes on.
            .frame(height: Self.rowHeight * (reviews.count > Self.rowsShown ? Double(Self.rowsShown) + 0.5 : Double(reviews.count)))
            .background(.background.secondary, in: .rect(cornerRadius: 10))
        }
        .scenePadding([.horizontal, .bottom])
    }

    private func row(_ review: SavedReview.Summary) -> some View {
        HStack(spacing: 12) {
            VStack(alignment: .leading, spacing: 2) {
                Text(review.title)
                    .lineLimit(1)
                Text(status(review))
                    .font(.callout)
                    .foregroundStyle(.secondary)
                    .monospacedDigit()
                    .lineLimit(1)
            }
            Spacer(minLength: 12)
            Button("Continue") { resume(review) }
                .accessibilityLabel("Continue the review of \(review.title)")
            Button("Remove", systemImage: "trash") { remove(review) }
                .labelStyle(.iconOnly)
                .buttonStyle(.borderless)
                .help("Remove this review. The EPUB stays.")
                .accessibilityLabel("Remove the review of \(review.title)")
        }
    }

    private func status(_ review: SavedReview.Summary) -> LocalizedStringKey {
        let changes: LocalizedStringKey = "^[\(review.fixes) fix](inflect: true), ^[\(review.suggestions) suggestion](inflect: true)"
        return review.unchecked == 0 ? changes : "\(Text(changes)). \(review.unchecked) of \(review.pageCount) pages aren’t checked yet."
    }
}

// MARK: - Running

private struct RunningView: View {
    let run: Conversion.Run
    let cancel: () -> Void
    @Environment(\.motion) private var motion

    private enum Step: Int, CaseIterable, Identifiable {
        case reading, spelling, writing
        var id: Self { self }

        var title: LocalizedStringKey {
            switch self {
            case .reading: "Reading pages"
            case .spelling: "Checking spelling"
            case .writing: "Writing the EPUB"
            }
        }
    }

    private var steps: [Step] {
        run.checksSpelling ? Step.allCases : [.reading, .writing]
    }

    private var currentStep: Step {
        switch run.stage {
        case nil, .recognizing, .readingLatin: .reading
        case .checkingSpelling: .spelling
        case .writingBook: .writing
        }
    }

    var body: some View {
        CenteredColumn {
            BookCover(pdf: run.pdf, height: 150)
            Text(run.pdf.deletingPathExtension().lastPathComponent)
                .font(.title2.bold())
                .multilineTextAlignment(.center)
                .lineLimit(2)
            GroupBox {
                VStack(alignment: .leading, spacing: 14) {
                    ForEach(steps) { step in
                        row(step)
                    }
                }
                .padding(8)
                .frame(maxWidth: .infinity, alignment: .leading)
            }
            .frame(maxWidth: 400)
            .animation(motion.animation, value: currentStep)
            Button("Cancel", role: .cancel, action: cancel)
                .glassButtonStyle()
                .controlSize(.large)
                .keyboardShortcut(.cancelAction)
        }
    }

    private func row(_ step: Step) -> some View {
        HStack(alignment: .firstTextBaseline, spacing: 10) {
            Group {
                if step.rawValue < currentStep.rawValue {
                    Image(systemName: "checkmark.circle.fill")
                        .foregroundStyle(.green)
                        .transition(.symbolEffect(.automatic))
                } else if step == currentStep {
                    ProgressView()
                        .controlSize(.small)
                } else {
                    Image(systemName: "circle")
                        .foregroundStyle(.tertiary)
                }
            }
            .frame(width: 16)
            VStack(alignment: .leading, spacing: 6) {
                Text(step.title)
                    .foregroundStyle(step.rawValue > currentStep.rawValue ? .secondary : .primary)
                if step == currentStep {
                    // Indeterminate when the stage has no count, so the row keeps its height.
                    if let fraction = detail.fraction {
                        ProgressView(value: fraction)
                    } else {
                        ProgressView()
                            .progressViewStyle(.linear)
                    }
                    HStack {
                        Text(detail.text)
                        Spacer(minLength: 8)
                        if let remaining = detail.remaining {
                            Text(remaining)
                        }
                    }
                    .font(.callout)
                    .foregroundStyle(.secondary)
                    .monospacedDigit()
                }
            }
        }
        .accessibilityElement(children: .combine)
        .accessibilityValue(accessibilityStatus(step))
    }

    private func accessibilityStatus(_ step: Step) -> Text {
        if step.rawValue < currentStep.rawValue { Text("Done") }
        else if step == currentStep { Text("In progress") }
        else { Text("Waiting") }
    }

    private struct Detail {
        let text: LocalizedStringKey
        var fraction: Double?
        var remaining: LocalizedStringKey?
    }

    private var detail: Detail {
        switch run.stage {
        case nil:
            Detail(text: "Loading the reading model…")
        case .recognizing(let page, let count) where page == count:
            // BargCore places footnote markers and finds Latin lines before it reports again.
            Detail(text: "Finding footnotes and Latin text…")
        case .recognizing(let page, let count):
            Detail(text: "Page \(page) of \(count)", fraction: Double(page) / Double(count), remaining: remaining(page, count))
        case .readingLatin(let line, let count):
            Detail(text: "Latin line \(line) of \(count)", fraction: Double(line) / Double(count), remaining: remaining(line, count))
        case .checkingSpelling(let page, let count):
            Detail(text: "Page \(page) of \(count)", fraction: Double(page) / Double(count), remaining: remaining(page, count))
        case .writingBook:
            Detail(text: "Laying out chapters and footnotes…")
        }
    }

    private func remaining(_ done: Int, _ count: Int) -> LocalizedStringKey? {
        timeLeft(done, of: count, since: run.stageStarted)
    }
}

/// Time left, from the pace so far. Hidden until there's enough to go on.
func timeLeft(_ done: Int, of count: Int, since start: Date) -> LocalizedStringKey? {
    let elapsed = Date().timeIntervalSince(start)
    guard done >= 3, elapsed >= 2, done < count else { return nil }
    let seconds = elapsed / Double(done) * Double(count - done)
    if seconds < 5 { return "Almost done" }
    // Steps of five seconds, so the estimate doesn't flicker with every page.
    let rounded = Duration.seconds((seconds / 5).rounded(.up) * 5)
    return "About \(rounded.formatted(.units(allowed: [.hours, .minutes, .seconds], width: .wide, maximumUnitCount: 1))) left"
}

// MARK: - Result

private struct ResultView: View {
    let result: ConversionResult
    let pdf: URL
    let seconds: Double
    let hasFixes: Bool
    let savedResult: () async -> ConversionResult?
    let fixWithAI: () -> Void
    let convertAnother: () -> Void
    @State private var saveFailure: SaveFailure?
    private static let formatNames = FormatNames()  // the panel doesn't keep its delegate

    private struct SaveFailure {
        let name: String
        let message: String
    }

    var body: some View {
        HStack(spacing: 0) {
            CenteredColumn {
                BookCover(pdf: pdf, height: 150)
                VStack(spacing: 6) {
                    Text(result.title)
                        .font(.title2.bold())
                        .multilineTextAlignment(.center)
                        .lineLimit(3)
                        .environment(\.layoutDirection, .rightToLeft)
                    Label("Saved as \(result.output.lastPathComponent)", systemImage: "checkmark.circle.fill")
                        .font(.callout)
                        .foregroundStyle(.secondary)
                        .symbolRenderingMode(.multicolor)
                }
                stats
                actions
            }
            .frame(width: 300)

            contents
        }
        .alert("Couldn’t Save “\(saveFailure?.name ?? "")”", isPresented: Binding { saveFailure != nil } set: { if !$0 { saveFailure = nil } }) {
        } message: {
            Text(saveFailure?.message ?? "")
        }
    }

    private var stats: some View {
        Grid(horizontalSpacing: 24, verticalSpacing: 12) {
            GridRow {
                stat(result.pages.count, "Pages")
                stat(result.headingCount, "Headings")
            }
            GridRow {
                stat(result.noteCount, "Footnotes")
                stat(result.corrections.count, "Spelling Fixes")
            }
        }
        .padding(.vertical, 4)
    }

    private func stat(_ value: Int, _ label: LocalizedStringKey) -> some View {
        VStack(spacing: 2) {
            Text(value.formatted())
                .font(.title3.weight(.semibold))
                .monospacedDigit()
            Text(label)
                .font(.caption)
                .foregroundStyle(.secondary)
        }
        .frame(minWidth: 90)
        .accessibilityElement(children: .combine)
    }

    private var actions: some View {
        VStack(spacing: 10) {
            Button {
                Task {
                    _ = await savedResult()
                    openInBooks()
                }
            } label: {
                Label("Open in Books", systemImage: "book")
                    .frame(maxWidth: .infinity)
            }
            .prominentButtonStyle()
            .keyboardShortcut(.defaultAction)
            HStack(spacing: 10) {
                Button {
                    NSWorkspace.shared.activateFileViewerSelecting([result.output])
                } label: {
                    Text("Show in Finder").frame(maxWidth: .infinity)
                }
                Button(action: saveAs) {
                    Text("Save As…").frame(maxWidth: .infinity)
                }
                .help("Save the book as plain text or Markdown too.")
            }
            .glassButtonStyle()
            Button(action: fixWithAI) {
                Label(hasFixes ? "Review AI Fixes…" : "Fix with AI…", systemImage: "sparkles").frame(maxWidth: .infinity)
            }
            .glassButtonStyle()
            .help("Correct misread words with an AI service you choose.")
            Button(action: convertAnother) {
                Text("Convert Another…").frame(maxWidth: .infinity)
            }
            .glassButtonStyle()
            Text("Converted in \(Duration.seconds(seconds).formatted(.units(allowed: [.minutes, .seconds], width: .abbreviated)))")
                .font(.caption)
                .foregroundStyle(.secondary)
        }
        .controlSize(.large)
        .frame(maxWidth: 260)
    }

    @ViewBuilder
    private var contents: some View {
        if headings.isEmpty {
            ContentUnavailableView("No Headings Found", systemImage: "list.bullet.indent",
                                   description: Text("The book is one long chapter."))
                .background(.background)
        } else {
            List {
                Section("Contents") {
                    ForEach(headings) { heading in
                        Text(heading.text)
                            .font(heading.level == 1 ? .body.weight(.semibold) : .body)
                            .padding(.leading, CGFloat(heading.level - 1) * 16)
                            .frame(maxWidth: .infinity, alignment: .leading)
                            .environment(\.layoutDirection, .rightToLeft)
                            .listRowSeparator(.hidden)
                    }
                }
            }
            .listStyle(.inset)
        }
    }

    private struct Heading: Identifiable {
        let id: Int
        let level: Int
        let text: String
    }

    private var headings: [Heading] {
        result.blocks.enumerated().filter { $0.element.kind == .heading }.map { Heading(id: $0.offset, level: $0.element.level, text: $0.element.plainText) }
    }

    /// Saves the finished book as text too. The panel's own pop-up chooses the format.
    private func saveAs() {
        let panel = NSSavePanel()
        panel.allowedContentTypes = [.plainText, .bargMarkdown]
        panel.showsContentTypes = true
        panel.delegate = Self.formatNames
        panel.directoryURL = pdf.deletingLastPathComponent()
        panel.nameFieldStringValue = pdf.deletingPathExtension().lastPathComponent + ".txt"
        guard panel.runModal() == .OK, let url = panel.url else { return }
        Task {
            do {
                guard let result = await savedResult() else { return }
                try result.write(TextFormat(for: url), to: url)
            } catch {
                saveFailure = SaveFailure(name: url.lastPathComponent, message: error.localizedDescription)
            }
        }
    }

    private func openInBooks() {
        let books = NSWorkspace.shared.urlForApplication(withBundleIdentifier: "com.apple.iBooksX")
        if let books {
            NSWorkspace.shared.open([result.output], withApplicationAt: books, configuration: NSWorkspace.OpenConfiguration())
        } else {
            NSWorkspace.shared.open(result.output)
        }
    }
}

private extension UTType {
    /// macOS 27 has `.markdown`; earlier versions know the type by its extension.
    static let bargMarkdown = UTType(filenameExtension: "md", conformingTo: .plainText) ?? .plainText
}

/// The save panel's names for the formats: macOS calls plain text just "text".
private final class FormatNames: NSObject, NSOpenSavePanelDelegate {
    func panel(_ sender: Any, displayNameFor type: UTType) -> String? {
        type == .bargMarkdown ? "Markdown" : "Plain Text"
    }
}

// MARK: - Shared pieces

/// A centred column that scrolls only when the window is too short for it.
struct CenteredColumn<Content: View>: View {
    @ViewBuilder let content: Content

    var body: some View {
        ScrollView {
            VStack(spacing: 20) {
                content
            }
            .frame(maxWidth: .infinity)
            .scenePadding()
        }
        .scrollBounceBehavior(.basedOnSize)
        .defaultScrollAnchor(.center, for: .alignment)
    }
}

/// The PDF's first page, drawn like a book cover; the file's icon until the thumbnail is ready.
struct BookCover: View {
    let pdf: URL
    let height: CGFloat
    @State private var cover: NSImage?
    @Environment(\.displayScale) private var displayScale

    var body: some View {
        Group {
            if let cover {
                Image(nsImage: cover)
                    .resizable()
                    .aspectRatio(contentMode: .fit)
                    .clipShape(.rect(cornerRadius: 4))
                    .overlay(RoundedRectangle(cornerRadius: 4).strokeBorder(.separator))
                    .shadow(color: .black.opacity(0.2), radius: 10, y: 4)
            } else {
                Image(nsImage: NSWorkspace.shared.icon(forFile: pdf.path))
                    .resizable()
                    .aspectRatio(contentMode: .fit)
            }
        }
        .frame(height: height)
        .accessibilityHidden(true)
        .task(id: pdf) {
            let request = QLThumbnailGenerator.Request(fileAt: pdf, size: CGSize(width: height, height: height),
                                                       scale: displayScale, representationTypes: .thumbnail)
            cover = try? await QLThumbnailGenerator.shared.generateBestRepresentation(for: request).nsImage
        }
    }
}
