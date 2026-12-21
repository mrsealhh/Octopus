import AppIntents
import Foundation
import SwiftUI
import WidgetKit

// MARK: - iOS 18+ Control Center App Intents

@available(iOS 18.0, *)
struct OpenOctopusDispatchIntent: AppIntent {
    static var title: LocalizedStringResource = "Quick Dispatch"
    static var description = IntentDescription("Open Octopus Quick Dispatch to send a task to an agent or bot.")
    static var openAppWhenRun: Bool = true

    func perform() async throws -> some IntentResult & OpensIntent {
        return .result(opensIntent: OpenURLIntent(URL(string: "octopus://dispatch")!))
    }
}

@available(iOS 18.0, *)
struct OpenOctopusVoiceDispatchIntent: AppIntent {
    static var title: LocalizedStringResource = "Voice Dispatch"
    static var description = IntentDescription("Open Octopus Quick Dispatch in voice input mode.")
    static var openAppWhenRun: Bool = true

    func perform() async throws -> some IntentResult & OpensIntent {
        return .result(opensIntent: OpenURLIntent(URL(string: "octopus://dispatch?mode=voice")!))
    }
}

@available(iOS 18.0, *)
struct OpenOctopusActivityIntent: AppIntent {
    static var title: LocalizedStringResource = "Open Activity"
    static var description = IntentDescription("Open Octopus Activity inbox and pending approvals.")
    static var openAppWhenRun: Bool = true

    func perform() async throws -> some IntentResult & OpensIntent {
        let snap = OctopusWidgetShared.loadSnapshot()
        let url = URL(string: snap.primaryDeepLink) ?? URL(string: "octopus://activity")!
        return .result(opensIntent: OpenURLIntent(url))
    }
}

@available(iOS 18.0, *)
struct OpenOctopusScanIntent: AppIntent {
    static var title: LocalizedStringResource = "Scan QR Code"
    static var description = IntentDescription("Open Octopus QR scanner to pair a computer or relay.")
    static var openAppWhenRun: Bool = true

    func perform() async throws -> some IntentResult & OpensIntent {
        return .result(opensIntent: OpenURLIntent(URL(string: "octopus://scan")!))
    }
}

@available(iOS 18.0, *)
struct ToggleOctopusMuteIntent: SetValueIntent {
    static var title: LocalizedStringResource = "Mute Octopus Notifications"
    static var description = IntentDescription("Toggle Octopus notification mute directly from Control Center.")

    @Parameter(title: "Muted")
    var value: Bool

    init() {
        self.value = false
    }

    init(value: Bool) {
        self.value = value
    }

    func perform() async throws -> some IntentResult {
        OctopusWidgetShared.setMuteFromControl(value)
        return .result()
    }
}

// MARK: - iOS 18+ Control Center Value Providers

@available(iOS 18.0, *)
struct OctopusActivityControlValue: Sendable {
    let label: String
    let symbolName: String
    let hasAttention: Bool
}

@available(iOS 18.0, *)
struct OctopusActivityControlValueProvider: ControlValueProvider {
    var previewValue: OctopusActivityControlValue {
        OctopusActivityControlValue(label: "Octopus", symbolName: "sparkles", hasAttention: false)
    }

    func currentValue() async throws -> OctopusActivityControlValue {
        let snap = OctopusWidgetShared.loadSnapshot()
        let isZh = Locale.current.language.languageCode?.identifier == "zh"
        let hasAttention = snap.pendingApprovalCount > 0 || snap.errorCount > 0
        let symbol: String
        switch snap.stage {
        case "waiting_approval": symbol = "hand.raised.fill"
        case "error": symbol = "exclamationmark.triangle.fill"
        case "running": symbol = "sparkles"
        default: symbol = "tray.full.fill"
        }
        let label = !snap.shortChip.isEmpty
            ? snap.shortChip
            : (isZh ? "动态" : "Activity")
        return OctopusActivityControlValue(label: label, symbolName: symbol, hasAttention: hasAttention)
    }
}

@available(iOS 18.0, *)
struct OctopusMuteControlValueProvider: ControlValueProvider {
    var previewValue: Bool { false }

    func currentValue() async throws -> Bool {
        let snap = OctopusWidgetShared.loadSnapshot()
        return snap.isMuted ?? false
    }
}

// MARK: - iOS 18+ Control Center Widgets

@available(iOS 18.0, *)
struct OctopusDispatchControlWidget: ControlWidget {
    static let kind = "com.aidotnet.octopus.mobile.control.dispatch"

    var body: some ControlWidgetConfiguration {
        StaticControlConfiguration(kind: Self.kind) {
            ControlWidgetButton(action: OpenOctopusDispatchIntent()) {
                Label("Octopus Dispatch", systemImage: "bolt.fill")
            }
        }
        .displayName("Octopus Dispatch")
        .description("Quickly dispatch a task to your Octopus agents or bots.")
    }
}

@available(iOS 18.0, *)
struct OctopusVoiceDispatchControlWidget: ControlWidget {
    static let kind = "com.aidotnet.octopus.mobile.control.voice"

    var body: some ControlWidgetConfiguration {
        StaticControlConfiguration(kind: Self.kind) {
            ControlWidgetButton(action: OpenOctopusVoiceDispatchIntent()) {
                Label("Octopus Voice", systemImage: "mic.fill")
            }
        }
        .displayName("Octopus Voice")
        .description("Launch Octopus Quick Dispatch directly in voice mode.")
    }
}

@available(iOS 18.0, *)
struct OctopusActivityControlWidget: ControlWidget {
    static let kind = "com.aidotnet.octopus.mobile.control.activity"

    var body: some ControlWidgetConfiguration {
        StaticControlConfiguration(kind: Self.kind, provider: OctopusActivityControlValueProvider()) { value in
            ControlWidgetButton(action: OpenOctopusActivityIntent()) {
                Label(value.label, systemImage: value.symbolName)
            }
            .tint(value.hasAttention ? .orange : .cyan)
        }
        .displayName("Octopus Activity")
        .description("Check live agent status and jump straight to approvals.")
    }
}

@available(iOS 18.0, *)
struct OctopusScanControlWidget: ControlWidget {
    static let kind = "com.aidotnet.octopus.mobile.control.scan"

    var body: some ControlWidgetConfiguration {
        StaticControlConfiguration(kind: Self.kind) {
            ControlWidgetButton(action: OpenOctopusScanIntent()) {
                Label("Octopus Scan", systemImage: "qrcode.viewfinder")
            }
        }
        .displayName("Octopus Scan QR")
        .description("Open the QR scanner to pair a desktop host or relay.")
    }
}

@available(iOS 18.0, *)
struct OctopusMuteControlWidget: ControlWidget {
    static let kind = "com.aidotnet.octopus.mobile.control.mute"

    var body: some ControlWidgetConfiguration {
        StaticControlConfiguration(kind: Self.kind, provider: OctopusMuteControlValueProvider()) { isMuted in
            ControlWidgetToggle(
                "Octopus Mute",
                isOn: isMuted,
                action: ToggleOctopusMuteIntent()
            ) { on in
                Label(on ? "Muted" : "Alerts On", systemImage: on ? "bell.slash.fill" : "bell.fill")
            }
            .tint(.orange)
        }
        .displayName("Octopus Mute")
        .description("Silence or re-enable Octopus background notifications.")
    }
}
