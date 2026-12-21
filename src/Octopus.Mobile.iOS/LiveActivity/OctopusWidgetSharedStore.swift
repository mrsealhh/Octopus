import Foundation
import WidgetKit

/// Shared App Group storage for zero-plaintext widget snapshots and bidirectional Control Center mute state.
/// Compiled into both the main app bridge (libOctopusLiveActivityBridge.a) and the WidgetKit Extension (.appex).
public enum OctopusWidgetShared {
    public static let appGroupId = "group.com.aidotnet.octopus.mobile"
    public static let snapshotFileName = "widget-snapshot.json"
    public static let muteOverrideFileName = "control-mute-override.json"

    public struct RecentItem: Codable, Hashable, Sendable {
        public var stage: String
        public var title: String
        public var subtitle: String
        public var deepLinkUri: String

        public init(stage: String = "running", title: String = "", subtitle: String = "", deepLinkUri: String = "octopus://activity") {
            self.stage = stage
            self.title = title
            self.subtitle = subtitle
            self.deepLinkUri = deepLinkUri
        }
    }

    public struct QuickTarget: Codable, Hashable, Sendable {
        public var key: String
        public var kind: String
        public var label: String
        public var hostName: String
        public var isOnline: Bool
        public var deepLinkUri: String

        public init(
            key: String = "",
            kind: String = "project",
            label: String = "",
            hostName: String = "",
            isOnline: Bool = false,
            deepLinkUri: String = "octopus://dispatch"
        ) {
            self.key = key
            self.kind = kind
            self.label = label
            self.hostName = hostName
            self.isOnline = isOnline
            self.deepLinkUri = deepLinkUri
        }
    }

    public struct Snapshot: Codable, Hashable, Sendable {
        public var schemaVersion: Int?
        public var stage: String
        public var runningCount: Int
        public var pendingApprovalCount: Int
        public var errorCount: Int
        public var onlineHostCount: Int?
        public var totalHostCount: Int?
        public var isMuted: Bool?
        public var headline: String
        public var subtitle: String
        public var shortChip: String
        public var primaryDeepLink: String
        public var dispatchDeepLink: String
        public var voiceDispatchDeepLink: String?
        public var scanDeepLink: String?
        public var updatedAtUnixMs: Int64
        public var recentItems: [RecentItem]?
        public var quickTargets: [QuickTarget]?

        public static func idle() -> Snapshot {
            let isZh = Locale.current.language.languageCode?.identifier == "zh"
            return Snapshot(
                schemaVersion: 2,
                stage: "idle",
                runningCount: 0,
                pendingApprovalCount: 0,
                errorCount: 0,
                onlineHostCount: 0,
                totalHostCount: 0,
                isMuted: false,
                headline: isZh ? "一切平稳" : "All clear",
                subtitle: isZh ? "暂无待处理任务" : "No active tasks",
                shortChip: "",
                primaryDeepLink: "octopus://activity",
                dispatchDeepLink: "octopus://dispatch",
                voiceDispatchDeepLink: "octopus://dispatch?mode=voice",
                scanDeepLink: "octopus://scan",
                updatedAtUnixMs: Int64(Date().timeIntervalSince1970 * 1000),
                recentItems: [],
                quickTargets: []
            )
        }
    }

    public struct MuteOverride: Codable, Sendable {
        public var isMuted: Bool
        public var updatedAtUnixMs: Int64
        public var pendingConsume: Bool
    }

    public static func containerDirectory() -> URL? {
        FileManager.default.containerURL(forSecurityApplicationGroupIdentifier: appGroupId)
    }

    public static func loadSnapshot() -> Snapshot {
        guard let dir = containerDirectory() else {
            return Snapshot.idle()
        }
        let fileUrl = dir.appendingPathComponent(snapshotFileName)
        guard let data = try? Data(contentsOf: fileUrl),
              var decoded = try? JSONDecoder().decode(Snapshot.self, from: data) else {
            return Snapshot.idle()
        }

        if let override = loadMuteOverride(), override.updatedAtUnixMs >= decoded.updatedAtUnixMs {
            decoded.isMuted = override.isMuted
            if override.isMuted {
                let isZh = Locale.current.language.languageCode?.identifier == "zh"
                decoded.stage = "idle"
                decoded.headline = isZh ? "通知已静音" : "Notifications muted"
                decoded.subtitle = isZh ? "点按查看动态或派活" : "Tap to open Activity or dispatch"
                decoded.shortChip = ""
            }
        }
        return decoded
    }

    public static func loadMuteOverride() -> MuteOverride? {
        guard let dir = containerDirectory() else { return nil }
        let fileUrl = dir.appendingPathComponent(muteOverrideFileName)
        guard let data = try? Data(contentsOf: fileUrl) else { return nil }
        return try? JSONDecoder().decode(MuteOverride.self, from: data)
    }

    public static func setMuteFromControl(_ isMuted: Bool) {
        guard let dir = containerDirectory() else { return }
        let nowMs = Int64(Date().timeIntervalSince1970 * 1000)
        let payload = MuteOverride(isMuted: isMuted, updatedAtUnixMs: nowMs, pendingConsume: true)
        writeJsonAtomic(payload, to: dir.appendingPathComponent(muteOverrideFileName))

        // Update cached snapshot immediately so Home/Lock widgets mirror the toggle without waiting for the main app.
        var snap = loadSnapshot()
        snap.isMuted = isMuted
        snap.updatedAtUnixMs = nowMs
        if isMuted {
            let isZh = Locale.current.language.languageCode?.identifier == "zh"
            snap.stage = "idle"
            snap.headline = isZh ? "通知已静音" : "Notifications muted"
            snap.subtitle = isZh ? "点按查看动态或派活" : "Tap to open Activity or dispatch"
            snap.shortChip = ""
        }
        writeJsonAtomic(snap, to: dir.appendingPathComponent(snapshotFileName))
        reloadAllWidgetsAndControls()
    }

    public static func syncMuteFromMainApp(_ isMuted: Bool) {
        guard let dir = containerDirectory() else { return }
        let nowMs = Int64(Date().timeIntervalSince1970 * 1000)
        let payload = MuteOverride(isMuted: isMuted, updatedAtUnixMs: nowMs, pendingConsume: false)
        writeJsonAtomic(payload, to: dir.appendingPathComponent(muteOverrideFileName))
        reloadAllWidgetsAndControls()
    }

    public static func consumePendingMuteOverride() -> Bool? {
        guard let dir = containerDirectory() else { return nil }
        let fileUrl = dir.appendingPathComponent(muteOverrideFileName)
        guard var current = loadMuteOverride(), current.pendingConsume else { return nil }
        current.pendingConsume = false
        writeJsonAtomic(current, to: fileUrl)
        return current.isMuted
    }

    public static func reloadAllWidgetsAndControls() {
        WidgetCenter.shared.reloadAllTimelines()
        if #available(iOS 18.0, *) {
            ControlCenter.shared.reloadAllControls()
        }
    }

    private static func writeJsonAtomic<T: Encodable>(_ value: T, to url: URL) {
        guard let data = try? JSONEncoder().encode(value) else { return }
        let tmp = url.appendingPathExtension("tmp")
        do {
            try data.write(to: tmp, options: .atomic)
            if FileManager.default.fileExists(atPath: url.path) {
                try FileManager.default.removeItem(at: url)
            }
            try FileManager.default.moveItem(at: tmp, to: url)
        } catch {
            try? data.write(to: url, options: .atomic)
        }
    }
}
