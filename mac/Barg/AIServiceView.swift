import BargCore
import SwiftUI

/// Chooses the AI service for "Fix with AI": what each costs and does, side by side, then the user's
/// own key. Opened from Settings and before the first run. The same structure and copy as Barg for Windows.
struct AIServiceView: View {
    let setup: AISetup
    /// The open book, for estimates from its real text.
    var book: FixableBook?
    let doneTitle: LocalizedStringKey
    let cancel: () -> Void
    let done: () -> Void

    @State private var draft: AISetup.Draft
    @State private var check: Check = .none
    @State private var checking: Task<Void, Never>?
    @State private var confirmingRemoval = false

    private enum Check: Equatable {
        case none, running, passed
        case failed(String)
    }

    init(setup: AISetup, book: FixableBook? = nil, doneTitle: LocalizedStringKey, cancel: @escaping () -> Void, done: @escaping () -> Void) {
        (self.setup, self.book, self.doneTitle, self.cancel, self.done) = (setup, book, doneTitle, cancel, done)
        _draft = State(initialValue: setup.draft)
    }

    private var provider: AIProvider { setup.provider(of: draft.choice) }

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 20) {
                VStack(alignment: .leading, spacing: 4) {
                    Text("Choose an AI Service")
                        .font(.title2.bold())
                    Text("Fix with AI sends a book’s text to a service you choose, using your own account there. You pay that service directly for what you use.")
                        .foregroundStyle(.secondary)
                }
                VStack(alignment: .leading, spacing: 8) {
                    comparison
                    Text("\(estimateBasis) These are estimates from simulated book pages with known mistakes, checked on 12 real pages. Your cost could be half as much, or two and a half times as much. Prices were checked on \(setup.models.pricesChecked.formatted(Self.day)) and can change.")
                        .font(.footnote)
                        .foregroundStyle(.secondary)
                }
                keySection
            }
            .fixedSize(horizontal: false, vertical: true)
            .padding(24)
        }
        .scrollBounceBehavior(.basedOnSize)
        .bottomBar {
            HStack {
                Spacer()
                Button("Cancel", role: .cancel, action: cancel)
                    .keyboardShortcut(.cancelAction)
                Button(doneTitle, action: finish)
                    .prominentButtonStyle()
                    .keyboardShortcut(.defaultAction)
                    .disabled(!setup.isComplete(draft) || check == .running)
            }
            .controlSize(.large)
            .padding(.horizontal, 24)
            .padding(.vertical, 16)
        }
        .frame(width: 680, height: 740)
        .onChange(of: draft) { old, new in
            // A test is about the key and model it was made with. Saving the key empties the field.
            if old.choice != new.choice || !new.key.isEmpty || old.customAddress != new.customAddress || old.customModel != new.customModel {
                checking?.cancel()
                check = .none
            }
            if setup.provider(of: old.choice) != setup.provider(of: new.choice) { draft.key = "" }
        }
        .onDisappear { checking?.cancel() }
        .confirmationDialog(draft.choice == .custom ? "Remove this service’s key?" : "Remove your \(provider.name) key?", isPresented: $confirmingRemoval) {
            Button("Remove", role: .destructive) { setup.removeKey(of: provider); check = .none }
        } message: {
            Text("It’s deleted from this Mac’s keychain. To stop it from working anywhere, delete it on the provider’s page too.")
        }
    }

    private static let day = Date.FormatStyle(date: .long, time: .omitted, timeZone: .gmt)

    private var estimateBasis: String {
        if let book { "For this book, \(book.pageCount.formatted()) pages." } else { "For a typical 300-page book." }
    }

    // MARK: - Comparison

    private enum Column: CaseIterable {
        case cost, time, fixed, right

        var title: LocalizedStringKey {
            switch self {
            case .cost: "Cost"
            case .time: "Time"
            case .fixed: "Misread Words Fixed"
            case .right: "Changes That Are Right"
            }
        }

        func value(_ estimate: AIEstimate) -> String {
            switch self {
            case .cost: estimate.costText
            case .time: estimate.timeText
            case .fixed: estimate.misreadWordsFixedText
            case .right: estimate.changesRightText
            }
        }

        static let width: CGFloat = 92
    }

    private var comparison: some View {
        VStack(spacing: 0) {
            HStack(alignment: .bottom, spacing: 0) {
                Spacer()
                ForEach(Column.allCases, id: \.self) { column in
                    Text(column.title)
                        .multilineTextAlignment(.trailing)
                        .frame(width: Column.width, alignment: .trailing)
                }
            }
            .font(.caption)
            .foregroundStyle(.secondary)
            .padding(.horizontal, 14)
            .padding(.vertical, 8)
            .accessibilityHidden(true)  // each row says its own
            ForEach(setup.models.providers) { provider in
                ForEach(provider.models) { model in
                    Divider()
                    row(.model(model), name: model.name, detail: provider.name, model: model)
                }
            }
            Divider()
            row(.custom, name: AIProvider.custom.name, detail: "Any that works like OpenAI’s, or a server of your own", model: nil)
        }
        .background(.background.secondary)
        .clipShape(.rect(cornerRadius: 12, style: .continuous))
        .overlay(RoundedRectangle(cornerRadius: 12, style: .continuous).strokeBorder(.separator))
    }

    private func estimate(_ model: AIModel) -> AIEstimate? {
        if let book { setup.models.estimate(model, pages: book.pages, reader: book.reader) } else { setup.models.typicalEstimate(model) }
    }

    private func row(_ choice: AISetup.Choice, name: String, detail: String, model: AIModel?) -> some View {
        let isSelected = draft.choice == choice
        return Button { draft.choice = choice } label: {
            HStack(spacing: 0) {
                Image(systemName: isSelected ? "checkmark.circle.fill" : "circle")
                    .font(.title3)
                    .foregroundStyle(isSelected ? AnyShapeStyle(.tint) : AnyShapeStyle(.tertiary))
                    .padding(.trailing, 10)
                VStack(alignment: .leading, spacing: 2) {
                    HStack(spacing: 6) {
                        Text(name)
                            .fontWeight(.medium)
                        if model?.isSuggested == true {
                            Text("Suggested")
                                .font(.caption.weight(.medium))
                                .foregroundStyle(.tint)
                                .padding(.horizontal, 6)
                                .padding(.vertical, 1)
                                .background(.tint.opacity(0.12), in: .capsule)
                        }
                    }
                    Text(detail)
                        .font(.callout)
                        .foregroundStyle(.secondary)
                }
                Spacer(minLength: 8)
                if let estimate = model.flatMap(estimate) {
                    ForEach(Column.allCases, id: \.self) { column in
                        Text(column.value(estimate))
                            .monospacedDigit()
                            .frame(width: Column.width, alignment: .trailing)
                            .accessibilityLabel(Text(column.title) + Text(": \(column.value(estimate))"))
                    }
                } else {
                    VStack(alignment: .trailing, spacing: 2) {
                        Text(model == nil ? "Not tested" : "Not tested yet")
                        if let prices = model?.priceText {
                            Text(prices)
                                .font(.callout)
                        }
                    }
                    .foregroundStyle(.secondary)
                }
            }
            .padding(.horizontal, 14)
            .frame(minHeight: 48)
            .background(.tint.opacity(isSelected ? 0.08 : 0))
            .contentShape(.rect)
        }
        .buttonStyle(.plain)
        .accessibilityElement(children: .combine)
        .accessibilityAddTraits(isSelected ? [.isButton, .isSelected] : .isButton)
    }

    // MARK: - Key

    private var keySection: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text(draft.choice == .custom ? "Your Service" : "Your \(provider.name) Key")
                .font(.headline)
            if draft.choice == .custom {
                Text("Enter the address that ends before “/chat/completions”. Barg hasn’t tested other services, so it can’t say what they cost or how well they work.")
                    .foregroundStyle(.secondary)
                Grid(alignment: .leadingFirstTextBaseline, verticalSpacing: 10) {
                    field("Address") { TextField("Address", text: $draft.customAddress, prompt: Text(verbatim: "https://example.com/v1")) }
                    field("Model") { TextField("Model", text: $draft.customModel, prompt: Text("The model’s name on that service")) }
                    field("Key") { keyField }
                }
            } else if !setup.hasKey(for: draft), let keyPage = provider.keyPage, let billingPage = provider.billingPage {
                VStack(alignment: .leading, spacing: 6) {
                    step(1, "Sign in or make an account, then create a key on [\(provider.name)’s key page](\(keyPage.absoluteString)).")
                    step(2, "Add a few dollars of credit on [its billing page](\(billingPage.absoluteString)). \(provider.keyNote ?? "")")
                    step(3, "Paste the key here. It’s kept in this Mac’s keychain and only sent to \(provider.name).")
                }
                keyField
            } else {
                keyField
            }
            checkResult
            VStack(alignment: .leading, spacing: 4) {
                Text(provider.dataPolicy)
                    .foregroundStyle(.secondary)
                HStack(spacing: 12) {
                    ForEach(Array(provider.policyPages.enumerated()), id: \.element) { index, page in
                        Link(index == 0 ? "How \(provider.name) handles your text" : "More details", destination: page)
                    }
                }
            }
            .font(.callout)
        }
    }

    private func field(_ title: LocalizedStringKey, @ViewBuilder _ content: () -> some View) -> some View {
        GridRow {
            Text(title)
            content()
                .textFieldStyle(.roundedBorder)
                .labelsHidden()
        }
    }

    private func step(_ number: Int, _ markdown: String) -> some View {
        HStack(alignment: .firstTextBaseline, spacing: 8) {
            Text("\(number).")
                .monospacedDigit()
                .foregroundStyle(.secondary)
            Text(LocalizedStringKey(markdown))
        }
    }

    @ViewBuilder
    private var keyField: some View {
        HStack {
            if setup.hasKey(for: draft) && draft.key.isEmpty {
                Label("Saved in your keychain", systemImage: "key.fill")
                Spacer()
                testButton
                Button("Remove…") { confirmingRemoval = true }
            } else {
                SecureField("Key", text: $draft.key, prompt: Text(draft.choice == .custom ? "If the service needs one" : "Paste your key"))
                    .textFieldStyle(.roundedBorder)
                    .labelsHidden()
                testButton
            }
        }
        .disabled(check == .running)
    }

    private var testButton: some View {
        Button(draft.choice == .custom ? "Test" : "Test Key") { test() }
            .disabled(!setup.isComplete(draft))
            .help("Sends one made-up sentence. It costs less than a cent.")
    }

    @ViewBuilder
    private var checkResult: some View {
        switch check {
        case .none:
            EmptyView()
        case .running:
            HStack(spacing: 8) {
                ProgressView()
                    .controlSize(.small)
                Text("Asking \(draft.choice == .custom ? "the service" : provider.name) about one made-up sentence…")
                    .foregroundStyle(.secondary)
            }
        case .passed:
            Label(draft.choice == .custom ? "The service answered as it should." : "Your key works.", systemImage: "checkmark.circle.fill")
                .symbolRenderingMode(.multicolor)
        case .failed(let message):
            Label(message, systemImage: "exclamationmark.triangle.fill")
                .symbolRenderingMode(.multicolor)
                .textSelection(.enabled)
        }
    }

    private func test(then next: @escaping () -> Void = {}) {
        let tested = draft
        check = .running
        checking = Task {
            do {
                try await setup.test(tested)
                guard !Task.isCancelled else { return }
                draft.key = ""
                check = .passed
                next()
            } catch {
                guard !Task.isCancelled else { return }
                check = .failed(error.localizedDescription)
            }
        }
    }

    /// A key that hasn't been tried is tested first, so a typing mistake shows here and not mid-book.
    private func finish() {
        let choice = draft.choice
        func choose() {
            setup.choose(choice)
            done()
        }
        if setup.hasKey(for: draft) && draft.key.isEmpty && choice != .custom || check == .passed { choose() } else { test(then: choose) }
    }
}

/// What the AI screens need to know about the open book.
struct FixableBook {
    let title: String
    let pages: [OCRPage]
    let reader: ReadingModel
    /// Pages with text: the others aren't sent.
    let pageCount: Int
}
