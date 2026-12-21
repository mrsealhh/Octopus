import ActivityKit
import SwiftUI
import WidgetKit

@available(iOS 16.2, *)
private struct StageVisual {
    let color: Color
    let systemImage: String
    let label: String
    let ctaLabel: String

    static func from(_ stage: String) -> StageVisual {
        let isChinese = Locale.current.language.languageCode?.identifier == "zh"
        switch stage {
        case "waiting_approval":
            return StageVisual(
                color: Color(red: 0.96, green: 0.62, blue: 0.04),
                systemImage: "hand.raised.fill",
                label: isChinese ? "待审批" : "Approval",
                ctaLabel: isChinese ? "去审批" : "Review"
            )
        case "error":
            return StageVisual(
                color: Color(red: 0.94, green: 0.27, blue: 0.27),
                systemImage: "exclamationmark.triangle.fill",
                label: isChinese ? "需处理" : "Attention",
                ctaLabel: isChinese ? "查看异常" : "Inspect"
            )
        case "completed":
            return StageVisual(
                color: Color(red: 0.13, green: 0.77, blue: 0.37),
                systemImage: "checkmark.circle.fill",
                label: isChinese ? "已完成" : "Done",
                ctaLabel: isChinese ? "去查收" : "View"
            )
        default:
            return StageVisual(
                color: Color(red: 0.22, green: 0.74, blue: 0.97),
                systemImage: "sparkles",
                label: isChinese ? "运行中" : "Running",
                ctaLabel: isChinese ? "打开动态" : "Open"
            )
        }
    }
}

@available(iOS 16.2, *)
private struct LockScreenLiveActivityView: View {
    let state: OctopusLiveActivityAttributes.ContentState

    var body: some View {
        let visual = StageVisual.from(state.stage)
        let startDate = Date(timeIntervalSince1970: state.startedAtUnixSec > 0 ? state.startedAtUnixSec : Date().timeIntervalSince1970)

        VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 10) {
                ZStack {
                    Circle()
                        .fill(visual.color.opacity(0.22))
                        .frame(width: 34, height: 34)
                    Image(systemName: visual.systemImage)
                        .font(.system(size: 15, weight: .semibold))
                        .foregroundStyle(visual.color)
                }

                VStack(alignment: .leading, spacing: 2) {
                    Text(state.headline)
                        .font(.system(size: 15, weight: .semibold))
                        .foregroundStyle(.white)
                        .lineLimit(1)
                    if !state.subtitle.isEmpty {
                        Text(state.subtitle)
                            .font(.system(size: 12))
                            .foregroundStyle(.white.opacity(0.7))
                            .lineLimit(1)
                    }
                }

                Spacer(minLength: 8)

                VStack(alignment: .trailing, spacing: 2) {
                    Text(visual.label)
                        .font(.system(size: 11, weight: .semibold))
                        .foregroundStyle(visual.color)
                    if state.stage == "running" {
                        Text(startDate, style: .timer)
                            .font(.system(size: 11, design: .monospaced))
                            .foregroundStyle(.white.opacity(0.75))
                            .monospacedDigit()
                            .multilineTextAlignment(.trailing)
                    } else if !state.shortChipText.isEmpty {
                        Text(state.shortChipText)
                            .font(.system(size: 11, weight: .medium))
                            .foregroundStyle(.white.opacity(0.75))
                    }
                }
            }

            ProgressView(value: Double(min(100, max(5, state.progressPercent))), total: 100)
                .tint(visual.color)
                .scaleEffect(x: 1, y: 0.85, anchor: .center)
        }
        .padding(.horizontal, 16)
        .padding(.vertical, 14)
        .activityBackgroundTint(Color(red: 0.09, green: 0.09, blue: 0.11).opacity(0.92))
        .activitySystemActionForegroundColor(.white)
    }
}

@available(iOS 16.2, *)
struct OctopusLiveActivityWidget: Widget {
    var body: some WidgetConfiguration {
        ActivityConfiguration(for: OctopusLiveActivityAttributes.self) { context in
            LockScreenLiveActivityView(state: context.state)
                .widgetURL(URL(string: context.state.deepLinkUri))
        } dynamicIsland: { context in
            let visual = StageVisual.from(context.state.stage)
            let startDate = Date(timeIntervalSince1970: context.state.startedAtUnixSec > 0 ? context.state.startedAtUnixSec : Date().timeIntervalSince1970)
            let deepLink = URL(string: context.state.deepLinkUri)

            return DynamicIsland {
                DynamicIslandExpandedRegion(.leading) {
                    HStack(spacing: 5) {
                        Image(systemName: visual.systemImage)
                            .font(.system(size: 13, weight: .semibold))
                            .foregroundStyle(visual.color)
                        Text(visual.label)
                            .font(.system(size: 12, weight: .semibold))
                            .foregroundStyle(visual.color)
                    }
                    .padding(.leading, 4)
                }

                DynamicIslandExpandedRegion(.trailing) {
                    if context.state.stage == "running" {
                        Text(startDate, style: .timer)
                            .font(.system(size: 12, weight: .medium, design: .monospaced))
                            .foregroundStyle(.white.opacity(0.82))
                            .monospacedDigit()
                            .frame(maxWidth: 68, alignment: .trailing)
                            .padding(.trailing, 4)
                    } else {
                        Text(context.state.shortChipText.isEmpty ? visual.label : context.state.shortChipText)
                            .font(.system(size: 12, weight: .semibold))
                            .foregroundStyle(visual.color)
                            .padding(.trailing, 4)
                    }
                }

                DynamicIslandExpandedRegion(.center) {
                    Text(context.state.headline)
                        .font(.system(size: 15, weight: .semibold))
                        .foregroundStyle(.white)
                        .lineLimit(1)
                }

                DynamicIslandExpandedRegion(.bottom) {
                    VStack(alignment: .leading, spacing: 8) {
                        if !context.state.subtitle.isEmpty {
                            Text(context.state.subtitle)
                                .font(.system(size: 12))
                                .foregroundStyle(.white.opacity(0.72))
                                .lineLimit(1)
                        }

                        HStack(spacing: 10) {
                            ProgressView(value: Double(min(100, max(5, context.state.progressPercent))), total: 100)
                                .tint(visual.color)

                            Text(visual.ctaLabel)
                                .font(.system(size: 11, weight: .semibold))
                                .foregroundStyle(.black)
                                .padding(.horizontal, 10)
                                .padding(.vertical, 4)
                                .background(visual.color, in: Capsule())
                        }
                    }
                    .padding(.horizontal, 4)
                    .padding(.top, 2)
                }
            } compactLeading: {
                Image(systemName: visual.systemImage)
                    .font(.system(size: 13, weight: .semibold))
                    .foregroundStyle(visual.color)
                    .padding(.leading, 2)
            } compactTrailing: {
                Text(context.state.shortChipText.isEmpty ? visual.label : context.state.shortChipText)
                    .font(.system(size: 12, weight: .semibold))
                    .foregroundStyle(visual.color)
                    .lineLimit(1)
                    .padding(.trailing, 2)
            } minimal: {
                Image(systemName: visual.systemImage)
                    .font(.system(size: 12, weight: .semibold))
                    .foregroundStyle(visual.color)
            }
            .widgetURL(deepLink)
            .keylineTint(visual.color)
        }
    }
}

@main
@available(iOS 16.2, *)
struct OctopusLiveActivityWidgetBundle: WidgetBundle {
    var body: some Widget {
        OctopusLiveActivityWidget()
        OctopusStatusHomeWidget()
        OctopusQuickToolsHomeWidget()
        if #available(iOS 18.0, *) {
            OctopusDispatchControlWidget()
            OctopusVoiceDispatchControlWidget()
            OctopusActivityControlWidget()
            OctopusScanControlWidget()
            OctopusMuteControlWidget()
        }
    }
}
