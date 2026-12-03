import AppKit
import SwiftUI

struct RouteDelay: View {
    let cards: [SpeakerCard]
    @ObservedObject var engine: EngineClient
    var body: some View {
        let first = cards.first
        let group = first?.groupId.flatMap { $0.isEmpty ? nil : $0 }
        let label = first?.groupName.flatMap { $0.isEmpty ? nil : $0 } ?? first?.name
        DelayEditor(delays: cards.map(\.delayMilliseconds), name: label ?? "音箱", range: 0...2000,
                    enabled: engine.connected && cards.contains { $0.selected && $0.isActive }) { value in
            guard let first else { return }
            engine.setDelay(id: group ?? first.id, grouped: group != nil, milliseconds: value)
        }
    }
}

struct DelayEditor: View {
    let delays: [Int]
    let name: String
    let range: ClosedRange<Int>
    let enabled: Bool
    let submit: (Int) -> Void
    @State private var value = 1000
    @State private var draft = ""
    @State private var draftAtFocus: String?
    @State private var pending: Int?
    @State private var dragging = false
    @FocusState private var editing: Bool

    var body: some View {
        HStack(spacing: 6) {
            Text("延迟").foregroundStyle(.secondary).fixedSize()
            nudge("minus", by: -10).disabled(value == range.lowerBound)
            DelaySlider(value: value, name: name, range: range, adjust: apply, tracking: track)
                .frame(minWidth: 40, maxWidth: .infinity)
                .frame(height: 20)
            nudge("plus", by: 10).disabled(value == range.upperBound)
            TextField("毫秒", text: $draft)
                .focused($editing)
                .multilineTextAlignment(.trailing)
                .monospacedDigit()
                .frame(width: 52)
                .accessibilityLabel("\(name)延迟（毫秒）")
                .help("输入 \(range.lowerBound) 至 \(range.upperBound) 的整数毫秒，按回车或移出输入框应用。")
                .onSubmit { commit(); editing = false }
                .onExitCommand { draftAtFocus = nil; draft = String(value); editing = false }
            Text("ms").foregroundStyle(.secondary).fixedSize()
        }
        .font(.system(size: 11))
        .controlSize(.small)
        .disabled(!enabled)
        .onChange(of: delays, initial: true) { _, _ in readReportedDelay() }
        .onChange(of: editing) { _, focused in
            if focused { draftAtFocus = draft } else { commit() }
        }
        .task(id: pending) {
            guard pending != nil else { return }
            try? await Task.sleep(for: .seconds(2))
            guard !Task.isCancelled else { return }
            pending = nil
            readReportedDelay()
        }
    }

    private func nudge(_ icon: String, by change: Int) -> some View {
        let label = change < 0 ? "提前 10 毫秒" : "延后 10 毫秒"
        return Button { apply(value + change) } label: {
            Image(systemName: icon).frame(width: 14)
        }
        .accessibilityLabel(label)
        .help(label)
    }

    private func track(_ active: Bool) {
        dragging = active
        if !active { readReportedDelay() }
    }

    private func readReportedDelay() {
        if let pending, delays.allSatisfy({ $0 == pending }) { self.pending = nil }
        guard pending == nil, !dragging, let first = delays.first else { return }
        value = first
        if !editing { draft = String(first) }
    }

    private func commit() {
        let wasEdited = draftAtFocus.map { $0 != draft } ?? false
        draftAtFocus = nil
        let entered = draft.trimmingCharacters(in: .whitespaces)
        guard wasEdited, let parsed = Int(entered), range.contains(parsed), parsed != value else {
            draft = String(value)
            return
        }
        apply(parsed)
    }

    private func apply(_ milliseconds: Int) {
        guard enabled else { return }
        let target = min(range.upperBound, max(range.lowerBound, milliseconds))
        draftAtFocus = nil
        draft = String(target)
        editing = false
        guard target != value else { return }
        value = target
        pending = target
        submit(target)
    }
}

private struct DelaySlider: NSViewRepresentable {
    let value: Int
    let name: String
    let range: ClosedRange<Int>
    let adjust: (Int) -> Void
    let tracking: (Bool) -> Void
    @Environment(\.isEnabled) private var enabled

    func makeCoordinator() -> Coordinator { Coordinator(self) }

    func makeNSView(context: Context) -> PassiveDelaySlider {
        let slider = PassiveDelaySlider(value: Double(value), minValue: Double(range.lowerBound), maxValue: Double(range.upperBound),
            target: context.coordinator, action: #selector(Coordinator.changed(_:)))
        slider.isContinuous = true
        slider.controlSize = .small
        return slider
    }

    func updateNSView(_ slider: PassiveDelaySlider, context: Context) {
        context.coordinator.parent = self
        slider.isEnabled = enabled
        if !slider.isTracking { slider.doubleValue = Double(value) }
        slider.tracking = tracking
        slider.adjust = adjust
        slider.setAccessibilityLabel("\(name)延迟滑条，每格 10 毫秒")
    }

    final class Coordinator: NSObject {
        var parent: DelaySlider
        init(_ parent: DelaySlider) { self.parent = parent }

        @objc func changed(_ slider: NSSlider) {
            let target = Int((slider.doubleValue / 10).rounded()) * 10
            slider.doubleValue = Double(target)
            parent.adjust(target)
        }
    }
}

// Scrolling the speaker list over the slider must not change the configuration.
private final class PassiveDelaySlider: NSSlider {
    var tracking: ((Bool) -> Void)?
    var adjust: ((Int) -> Void)?
    private(set) var isTracking = false

    override func scrollWheel(with event: NSEvent) { nextResponder?.scrollWheel(with: event) }

    override func mouseDown(with event: NSEvent) {
        isTracking = true
        tracking?(true)
        super.mouseDown(with: event)
        isTracking = false
        tracking?(false)
    }

    override func keyDown(with event: NSEvent) {
        switch event.specialKey {
        case .leftArrow, .downArrow: adjust?(Int(doubleValue) - 10)
        case .rightArrow, .upArrow: adjust?(Int(doubleValue) + 10)
        default: super.keyDown(with: event)
        }
    }
}
