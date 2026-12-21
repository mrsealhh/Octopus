import ActivityKit
import Foundation

/// Shared zero-plaintext ActivityAttributes compiled identically into both the main app bridge
/// (libOctopusLiveActivityBridge.a) and the Widget Extension (OctopusLiveActivity.appex).
@available(iOS 16.2, *)
public struct OctopusLiveActivityAttributes: ActivityAttributes {
    public struct ContentState: Codable, Hashable {
        public var stage: String
        public var runningCount: Int
        public var pendingApprovalCount: Int
        public var errorCount: Int
        public var headline: String
        public var subtitle: String
        public var shortChipText: String
        public var progressPercent: Int
        public var isIndeterminate: Bool
        public var startedAtUnixSec: Double
        public var deepLinkUri: String

        public init(
            stage: String,
            runningCount: Int,
            pendingApprovalCount: Int,
            errorCount: Int,
            headline: String,
            subtitle: String,
            shortChipText: String,
            progressPercent: Int,
            isIndeterminate: Bool,
            startedAtUnixSec: Double,
            deepLinkUri: String
        ) {
            self.stage = stage
            self.runningCount = runningCount
            self.pendingApprovalCount = pendingApprovalCount
            self.errorCount = errorCount
            self.headline = headline
            self.subtitle = subtitle
            self.shortChipText = shortChipText
            self.progressPercent = progressPercent
            self.isIndeterminate = isIndeterminate
            self.startedAtUnixSec = startedAtUnixSec
            self.deepLinkUri = deepLinkUri
        }
    }

    public var channelId: String

    public init(channelId: String = "octopus.fleet") {
        self.channelId = channelId
    }
}
