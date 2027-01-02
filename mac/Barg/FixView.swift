import BargCore
import SwiftUI

// "Fix with AI": what happens before, during and after a run. The same structure and copy as Barg for Windows.

// MARK: - Before

/// Says what a run sends, where and for how much, and starts it. The provider screen comes first when
/// nothing is set up yet.
struct FixSheet: View {
    let setup: AISetup
    let book: FixableBook
    /// Only the pages an earlier run missed; its changes stay.
    let isRest: Bool
    /// A new run starts from the text as it was read, without the changes of the last one.
    let replacesFixes: Bool
    let start: (AIService) -> Void
    @State private var service: AIService?
    @State private var isChoosing = false
    @Environment(\.dismiss) private var dismiss

    init(setup: AISetup, book: FixableBook, isRest: Bool, replacesFixes: Bool, start: @escaping (AIService) -> Void) {
        (self.setup, self.book, self.isRest, self.replacesFixes, self.start) = (setup, book, isRest, replacesFixes, start)
        _service = State(initialValue: setup.service)
    }

    var body: some View {
        if let service, !isChoosing {
            confirmation(service)
        } else {
            AIServiceView(setup: setup, book: book, doneTitle: "Continue", cancel: { if service == nil { dismiss() } else { isChoosing = false } }) {
                service = setup.service
                isChoosing = false
            }
        }
    }

    private func confirmation(_ service: AIService) -> some View {
        let estimate = setup.models.estimate(service.model, pages: book.pages, reader: book.reader)
        let pages = "\(book.pageCount.formatted()) \(book.pageCount == 1 ? "page" : "pages")"
        let receiver = service.provider == .custom ? service.address?.host() ?? "the service you entered" : service.provider.name
        return VStack(alignment: .leading, spacing: 20) {
            VStack(alignment: .leading, spacing: 4) {
                Text(isRest ? "Fix the Remaining Pages with AI" : "Fix This Book with AI")
                    .font(.title2.bold())
                Text(book.title)
                    .foregroundStyle(.secondary)
                    .lineLimit(2)
            }
            GroupBox {
                VStack(spacing: 10) {
                    fact("Service") {
                        Text(service.provider == .custom ? service.model.name : "\(service.model.name), \(service.provider.name)")
                            .lineLimit(1)
                        Button("Change…") { isChoosing = true }
                    }
                    Divider()
                    fact("Estimated cost") { Text(estimate?.costText ?? "Not known") }
                    Divider()
                    fact("Estimated time") { Text(estimate?.timeText ?? "Not known") }
                }
                .padding(8)
            }
            VStack(alignment: .leading, spacing: 12) {
                point("arrow.up.doc", "**The text of \(pages) goes to \(receiver).** The page images stay on this Mac. \(service.provider.dataPolicy)")
                point("checkmark.seal", "Barg checks every change against the page image. The ones it can confirm go into your book, and you can undo them. The others are only suggested.")
                if estimate != nil {
                    point("dollarsign.circle", "The cost is charged to your own account. It can be half as much as the estimate, or two and a half times as much.")
                }
                if replacesFixes {
                    point("arrow.counterclockwise", "This starts again from the original text and replaces the changes you have now.")
                }
            }
            if let policy = service.provider.policyPages.first {
                Link("How \(service.provider.name) handles your text", destination: policy)
                    .font(.callout)
            }
            HStack {
                Spacer()
                Button("Cancel", role: .cancel) { dismiss() }
                    .keyboardShortcut(.cancelAction)
                Button("Send Text and Fix") {
                    dismiss()
                    start(service)
                }
                .prominentButtonStyle()
                .keyboardShortcut(.defaultAction)
            }
            .controlSize(.large)
        }
        .fixedSize(horizontal: false, vertical: true)
        .padding(24)
        .frame(width: 480)
    }

    private func fact(_ title: LocalizedStringKey, @ViewBuilder _ value: () -> some View) -> some View {
        HStack {
            Text(title)
            Spacer()
            Group(content: value)
                .foregroundStyle(.secondary)
        }
    }

    private func point(_ symbol: String, _ markdown: String) -> some View {
        HStack(alignment: .firstTextBaseline, spacing: 10) {
            Image(systemName: symbol)
                .foregroundStyle(.tint)
                .frame(width: 20)
            Text(LocalizedStringKey(markdown))
        }
    }
}

// MARK: - During

struct FixingView: View {
    let run: Conversion.FixRun
    let pdf: URL
    let cancel: () -> Void

    var body: some View {
        CenteredColumn {
            BookCover(pdf: pdf, height: 150)
            Text(pdf.deletingPathExtension().lastPathComponent)
                .font(.title2.bold())
                .multilineTextAlignment(.center)
                .lineLimit(2)
            GroupBox {
                VStack(alignment: .leading, spacing: 6) {
                    Text("Fixing with \(run.service.model.name)")
                    ProgressView(value: Double(run.progress?.pagesDone ?? 0), total: Double(max(1, run.progress?.pageCount ?? 1)))
                    HStack {
                        Text(status)
                        Spacer(minLength: 8)
                        if let progress = run.progress, !run.isStopping, let left = timeLeft(progress.pagesDone, of: progress.pageCount, since: run.started) {
                            Text(left)
                        }
                    }
                    .foregroundStyle(.secondary)
                    Divider()
                        .padding(.vertical, 6)
                    HStack {
                        let progress = run.progress
                        Text("^[\(progress?.fixes ?? 0) fix](inflect: true), ^[\(progress?.suggestions ?? 0) suggestion](inflect: true)")
                        Spacer(minLength: 8)
                        if let cost = run.service.model.cost(of: progress?.usage ?? AIUsage()) {
                            Text("Cost so far: \(AIEstimate.actualCostText(cost))")
                        }
                    }
                    .foregroundStyle(.secondary)
                }
                .font(.callout)
                .monospacedDigit()
                .padding(8)
            }
            .frame(maxWidth: 400)
            VStack(spacing: 8) {
                Button("Stop", role: .cancel, action: cancel)
                    .glassButtonStyle()
                    .controlSize(.large)
                    .keyboardShortcut(.cancelAction)
                    .disabled(run.isStopping)
                Text("Pages that are done are saved, even if you close Barg.")
                    .font(.footnote)
                    .foregroundStyle(.secondary)
            }
        }
    }

    private var status: LocalizedStringKey {
        if run.isStopping { return "Stopping…" }
        guard let progress = run.progress, progress.pagesDone > 0 else { return "Waiting for the first pages…" }
        return "\(progress.pagesDone) of \(progress.pageCount) pages"
    }
}

// MARK: - After

/// Every change, with its place in the line: undo the ones in the book, accept the ones that aren't.
struct FixReviewView: View {
    let conversion: Conversion
    let fixes: Conversion.Fixes
    /// Asks before a run: for the whole book again, or only the pages that weren't checked.
    let prepareFix: (_ isRest: Bool) -> Void
    @State private var tab: Tab = .fixes

    private enum Tab { case fixes, suggestions }

    private var supported: [AIChange] { changes(supported: true) }
    private var suggested: [AIChange] { changes(supported: false) }

    private func changes(supported: Bool) -> [AIChange] {
        fixes.review.changes.filter { $0.isSupported == supported }.sorted { ($0.page, $0.id) < ($1.page, $1.id) }
    }

    var body: some View {
        let shown = tab == .fixes ? supported : suggested
        VStack(spacing: 0) {
            header
            if shown.isEmpty {
                ContentUnavailableView(tab == .fixes ? "No Fixes" : "No Suggestions", systemImage: "checkmark.circle",
                                       description: Text(tab == .fixes ? "The AI found nothing that the page images support changing." : "Every change the AI proposed was confirmed by the page images."))
                    .frame(maxHeight: .infinity)
            } else {
                List(shown) { change in
                    ChangeRow(change: change, context: fixes.review.context(of: change)) { conversion.setApplied(!change.isApplied, change) }
                }
                .listStyle(.inset)
                .id(tab)  // each list starts at its top
            }
        }
        .bottomBar {
            HStack {
                if !supported.isEmpty || fixes.review.applied > 0 {
                    if fixes.review.applied > 0 {
                        Button("Undo All") { conversion.undoAllFixes() }
                            .help("Puts back the text as it was read.")
                    } else {
                        Button("Put Back Fixes") { conversion.putBackFixes() }
                    }
                }
                Button("Run Again…") { prepareFix(false) }
                Spacer()
                Text("Your review is saved as you go.")
                    .font(.callout)
                    .foregroundStyle(.secondary)
                Button("Done") { conversion.isReviewingFixes = false }
                    .prominentButtonStyle()
                    .keyboardShortcut(.defaultAction)
            }
            .controlSize(.large)
            .scenePadding(.horizontal)
            .padding(.vertical, 12)
        }
    }

    private var header: some View {
        VStack(alignment: .leading, spacing: 12) {
            VStack(alignment: .leading, spacing: 2) {
                Text("AI Fixes")
                    .font(.title2.bold())
                Text(summary)
                    .foregroundStyle(.secondary)
            }
            if !fixes.unchecked.isEmpty {
                HStack {
                    Label {
                        Text("^[\(fixes.unchecked.count) page](inflect: true) weren’t checked. \(fixes.problem?.localizedDescription ?? (fixes.service == nil ? "The last run ended before they were done." : "You stopped before they were done."))")
                    } icon: {
                        Image(systemName: "exclamationmark.triangle.fill")
                            .symbolRenderingMode(.multicolor)
                    }
                    Spacer(minLength: 12)
                    if let service = fixes.service {
                        Button("Try Again") { conversion.fix(with: service, onlyUnchecked: true) }
                    } else {
                        Button("Check Them…") { prepareFix(true) }
                    }
                }
                .padding(12)
                .background(.background.secondary, in: .rect(cornerRadius: 10))
            }
            Picker("Show", selection: $tab) {
                Text("Fixes (\(supported.count.formatted()))").tag(Tab.fixes)
                Text("Suggestions (\(suggested.count.formatted()))").tag(Tab.suggestions)
            }
            .pickerStyle(.segmented)
            .labelsHidden()
            Text(tab == .fixes
                 ? "The page images support these, so they’re in your book. Undo any that look wrong."
                 : "These aren’t in your book. Barg couldn’t confirm them against the page images, so check each one before you accept it.")
                .font(.callout)
                .foregroundStyle(.secondary)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .scenePadding([.horizontal, .top])
        .padding(.bottom, 12)
    }

    private var summary: String {
        let cost = fixes.cost.map { " for \(AIEstimate.actualCostText($0))" } ?? ""
        let applied = fixes.review.applied
        return "\(applied.formatted()) \(applied == 1 ? "change" : "changes") in your book. Checked by \(fixes.model)\(cost)."
    }
}

private struct ChangeRow: View {
    let change: AIChange
    let context: (before: String, after: String)
    let toggle: () -> Void

    var body: some View {
        HStack(alignment: .center, spacing: 12) {
            VStack(alignment: .leading, spacing: 4) {
                Text("Page \(change.page + 1)")
                    .monospacedDigit()
                HStack(spacing: 4) {
                    Image(systemName: change.isApplied ? "checkmark.circle.fill" : "circle")
                    Text(change.isApplied ? "In your book" : change.isSupported ? "Undone" : "Not in your book")
                }
                .font(.caption)
                .foregroundStyle(change.isApplied ? AnyShapeStyle(.green) : AnyShapeStyle(.secondary))
            }
            .font(.callout)
            .frame(width: 112, alignment: .leading)
            line
                .font(.title3)
                .lineSpacing(4)
                .frame(maxWidth: .infinity, alignment: .leading)
                .environment(\.layoutDirection, .rightToLeft)
                .accessibilityLabel("\(change.old), changed to \(change.new)")
            Button(change.isApplied ? "Undo" : change.isSupported ? "Put Back" : "Accept", action: toggle)
                .frame(width: 80, alignment: .trailing)
        }
        .padding(.horizontal, 4)  // onto the header's edge
        .padding(.vertical, 6)
    }

    private var line: Text {
        let old = Text(change.old).strikethrough().foregroundStyle(.red)
        let new = Text(change.new).bold().foregroundStyle(change.isApplied ? AnyShapeStyle(.green) : AnyShapeStyle(.orange))
        return Text("\(Text(context.before).foregroundStyle(.secondary))\(old) \(new)\(Text(context.after).foregroundStyle(.secondary))")
    }
}
