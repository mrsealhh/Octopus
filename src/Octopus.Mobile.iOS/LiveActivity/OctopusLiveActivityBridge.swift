import ActivityKit
import Foundation

/// Native C-ABI bridge called by C# IosLiveStatusPlatform via [DllImport("__Internal")].
/// Starts, updates, and dismisses the single active Octopus Dynamic Island / Lock Screen Live Activity.
/// On signed iPhones with Push Notifications enabled, requests pushType: .token and streams the hex
/// Live Activity push token back to C# (IosPushTokenProvider) so Octopus-Server can push APNs updates
/// while the app is suspended; on Simulator / unsigned builds, falls back seamlessly to pushType: nil.

public typealias OctopusLiveActivityTokenCallback = @convention(c) (UnsafePointer<CChar>?) -> Void

private final class TokenBridgeState: @unchecked Sendable {
    static let shared = TokenBridgeState()
    private let lock = NSLock()
    private var callback: OctopusLiveActivityTokenCallback?
    private var tokenTask: Task<Void, Never>?

    func setCallback(_ cb: OctopusLiveActivityTokenCallback?) {
        lock.lock()
        callback = cb
        lock.unlock()
    }

    func emitToken(_ hex: String) {
        lock.lock()
        let cb = callback
        lock.unlock()
        guard let cb else { return }
        hex.withCString { ptr in
            cb(ptr)
        }
    }

    @available(iOS 16.2, *)
    func observePushTokens(for activity: Activity<OctopusLiveActivityAttributes>) {
        lock.lock()
        tokenTask?.cancel()
        tokenTask = Task {
            for await tokenData in activity.pushTokenUpdates {
                let hex = tokenData.map { String(format: "%02x", $0) }.joined()
                if !hex.isEmpty {
                    TokenBridgeState.shared.emitToken(hex)
                }
            }
        }
        lock.unlock()
    }

    func cancelTokenObserver() {
        lock.lock()
        tokenTask?.cancel()
        tokenTask = nil
        lock.unlock()
    }
}

@_cdecl("octopus_live_activity_set_token_callback")
public func octopus_live_activity_set_token_callback(_ callback: OctopusLiveActivityTokenCallback?) {
    TokenBridgeState.shared.setCallback(callback)
}

@_cdecl("octopus_live_activity_is_supported")
public func octopus_live_activity_is_supported() -> Int32 {
    if #available(iOS 16.2, *) {
        return ActivityAuthorizationInfo().areActivitiesEnabled ? 1 : 0
    }
    return 0
}

@_cdecl("octopus_live_activity_upsert")
public func octopus_live_activity_upsert(
    _ stagePtr: UnsafePointer<CChar>?,
    _ runningCount: Int32,
    _ pendingApprovalCount: Int32,
    _ errorCount: Int32,
    _ headlinePtr: UnsafePointer<CChar>?,
    _ subtitlePtr: UnsafePointer<CChar>?,
    _ shortChipPtr: UnsafePointer<CChar>?,
    _ progressPercent: Int32,
    _ isIndeterminate: Int32,
    _ startedAtUnixSec: Double,
    _ deepLinkPtr: UnsafePointer<CChar>?
) {
    guard #available(iOS 16.2, *) else { return }

    let stage = stagePtr.map { String(cString: $0) } ?? "running"
    let headline = headlinePtr.map { String(cString: $0) } ?? "Octopus"
    let subtitle = subtitlePtr.map { String(cString: $0) } ?? ""
    let shortChipText = shortChipPtr.map { String(cString: $0) } ?? ""
    let deepLinkUri = deepLinkPtr.map { String(cString: $0) } ?? "octopus://activity"

    let state = OctopusLiveActivityAttributes.ContentState(
        stage: stage,
        runningCount: Int(max(0, runningCount)),
        pendingApprovalCount: Int(max(0, pendingApprovalCount)),
        errorCount: Int(max(0, errorCount)),
        headline: headline,
        subtitle: subtitle,
        shortChipText: shortChipText,
        progressPercent: Int(min(100, max(0, progressPercent))),
        isIndeterminate: isIndeterminate != 0,
        startedAtUnixSec: startedAtUnixSec,
        deepLinkUri: deepLinkUri
    )

    Task { @MainActor in
        let auth = ActivityAuthorizationInfo()
        guard auth.areActivitiesEnabled else { return }

        let content = ActivityContent(state: state, staleDate: Date().addingTimeInterval(60 * 30))
        let existing = Activity<OctopusLiveActivityAttributes>.activities

        if let active = existing.first {
            await active.update(content)
            if existing.count > 1 {
                for extra in existing.dropFirst() {
                    await extra.end(nil, dismissalPolicy: .immediate)
                }
            }
            return
        }

        let attributes = OctopusLiveActivityAttributes(channelId: "octopus.fleet")
        do {
            // Prefer pushType: .token on signed real devices so Octopus-Server can push background APNs updates.
            let started = try Activity<OctopusLiveActivityAttributes>.request(
                attributes: attributes,
                content: content,
                pushType: .token
            )
            TokenBridgeState.shared.observePushTokens(for: started)
            NSLog("[OctopusLiveActivity] Started Live Activity (push-enabled) id=%@ stage=%@", started.id, state.stage)
        } catch {
            // Simulator or builds without push entitlement fall back cleanly to local-only Live Activity.
            do {
                let started = try Activity<OctopusLiveActivityAttributes>.request(
                    attributes: attributes,
                    content: content,
                    pushType: nil
                )
                NSLog("[OctopusLiveActivity] Started Live Activity (local) id=%@ stage=%@", started.id, state.stage)
            } catch {
                NSLog("[OctopusLiveActivity] Failed to start Live Activity: %@", error.localizedDescription)
            }
        }
    }
}

@_cdecl("octopus_live_activity_clear")
public func octopus_live_activity_clear() {
    guard #available(iOS 16.2, *) else { return }
    TokenBridgeState.shared.cancelTokenObserver()

    Task { @MainActor in
        for activity in Activity<OctopusLiveActivityAttributes>.activities {
            await activity.end(nil, dismissalPolicy: .immediate)
        }
    }
}

@_cdecl("octopus_widgets_reload_all")
public func octopus_widgets_reload_all() {
    OctopusWidgetShared.reloadAllWidgetsAndControls()
}

@_cdecl("octopus_widgets_sync_mute_state")
public func octopus_widgets_sync_mute_state(_ isMuted: Int32) {
    OctopusWidgetShared.syncMuteFromMainApp(isMuted != 0)
}

@_cdecl("octopus_widgets_consume_mute_override")
public func octopus_widgets_consume_mute_override(_ outIsMuted: UnsafeMutablePointer<Int32>?) -> Int32 {
    guard let pending = OctopusWidgetShared.consumePendingMuteOverride() else {
        return 0
    }
    outIsMuted?.pointee = pending ? 1 : 0
    return 1
}
