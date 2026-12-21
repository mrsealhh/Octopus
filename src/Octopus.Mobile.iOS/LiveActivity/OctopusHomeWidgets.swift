import SwiftUI
import WidgetKit

private struct OctopusWidgetEntry: TimelineEntry {
    let date: Date
    let snapshot: OctopusWidgetShared.Snapshot
}

private struct OctopusWidgetTimelineProvider: TimelineProvider {
    func placeholder(in context: Context) -> OctopusWidgetEntry {
        OctopusWidgetEntry(date: Date(), snapshot: .idle())
    }

    func getSnapshot(in context: Context, completion: @escaping (OctopusWidgetEntry) -> Void) {
        completion(OctopusWidgetEntry(date: Date(), snapshot: OctopusWidgetShared.loadSnapshot()))
    }

    func getTimeline(in context: Context, completion: @escaping (Timeline<OctopusWidgetEntry>) -> Void) {
        let entry = OctopusWidgetEntry(date: Date(), snapshot: OctopusWidgetShared.loadSnapshot())
        let nextRefresh = Calendar.current.date(byAdding: .minute, value: 15, to: Date()) ?? Date().addingTimeInterval(900)
        completion(Timeline(entries: [entry], policy: .after(nextRefresh)))
    }
}

private func stageAccentColor(_ stage: String) -> Color {
    switch stage {
    case "waiting_approval":
        return Color(red: 0.96, green: 0.62, blue: 0.04)
    case "error":
        return Color(red: 0.94, green: 0.27, blue: 0.27)
    case "completed":
        return Color(red: 0.13, green: 0.77, blue: 0.37)
    case "running":
        return Color(red: 0.22, green: 0.74, blue: 0.97)
    default:
        return Color.secondary
    }
}

private func stageSymbolName(_ stage: String) -> String {
    switch stage {
    case "waiting_approval": return "hand.raised.fill"
    case "error": return "exclamationmark.triangle.fill"
    case "completed": return "checkmark.circle.fill"
    case "running": return "sparkles"
    default: return "circle.grid.2x2.fill"
    }
}

private func resolvedURL(_ raw: String?, fallback: String) -> URL {
    if let raw, raw.lowercased().hasPrefix("octopus://"), let url = URL(string: raw) {
        return url
    }
    return URL(string: fallback)!
}

private extension View {
    @ViewBuilder
    func octopusContainerBackground() -> some View {
        if #available(iOS 17.0, *) {
            self.containerBackground(.fill.tertiary, for: .widget)
        } else {
            self.padding(12)
        }
    }
}

private struct OctopusStatusHomeWidgetView: View {
    @Environment(\.widgetFamily) private var family
    let entry: OctopusWidgetEntry

    var body: some View {
        switch family {
        case .systemMedium:
            mediumBody
        case .accessoryCircular:
            circularLockBody
        case .accessoryRectangular:
            rectangularLockBody
        default:
            smallBody
        }
    }

    private var smallBody: some View {
        let snap = entry.snapshot
        let accent = stageAccentColor(snap.stage)
        let isZh = Locale.current.language.languageCode?.identifier == "zh"

        return VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 6) {
                Image(systemName: stageSymbolName(snap.stage))
                    .font(.system(size: 13, weight: .semibold))
                    .foregroundStyle(accent)
                Text("Octopus")
                    .font(.system(size: 12, weight: .semibold))
                    .foregroundStyle(.secondary)
                Spacer(minLength: 4)
                if let total = snap.totalHostCount, total > 0 {
                    Text("\(snap.onlineHostCount ?? 0)/\(total)")
                        .font(.system(size: 11, weight: .semibold, design: .monospaced))
                        .foregroundStyle(.secondary)
                }
            }

            VStack(alignment: .leading, spacing: 3) {
                Text(snap.headline)
                    .font(.system(size: 15, weight: .bold))
                    .lineLimit(2)
                if !snap.subtitle.isEmpty {
                    Text(snap.subtitle)
                        .font(.system(size: 11))
                        .foregroundStyle(.secondary)
                        .lineLimit(1)
                }
            }

            Spacer(minLength: 4)

            HStack(spacing: 6) {
                Link(destination: resolvedURL(snap.dispatchDeepLink, fallback: "octopus://dispatch")) {
                    HStack(spacing: 4) {
                        Image(systemName: "bolt.fill")
                            .font(.system(size: 11, weight: .bold))
                        Text(isZh ? "派活" : "Dispatch")
                            .font(.system(size: 11, weight: .semibold))
                    }
                    .frame(maxWidth: .infinity)
                    .padding(.vertical, 6)
                    .background(Color.accentColor, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                    .foregroundStyle(.white)
                }

                Link(destination: resolvedURL(snap.voiceDispatchDeepLink, fallback: "octopus://dispatch?mode=voice")) {
                    Image(systemName: "mic.fill")
                        .font(.system(size: 12, weight: .semibold))
                        .frame(width: 32, height: 28)
                        .background(.quaternary, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                        .foregroundStyle(.primary)
                }
            }
        }
        .widgetURL(resolvedURL(snap.primaryDeepLink, fallback: "octopus://activity"))
        .octopusContainerBackground()
    }

    private var mediumBody: some View {
        let snap = entry.snapshot
        let accent = stageAccentColor(snap.stage)
        let isZh = Locale.current.language.languageCode?.identifier == "zh"
        let recent = Array((snap.recentItems ?? []).prefix(2))
        let targets = Array((snap.quickTargets ?? []).prefix(2))

        return VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 6) {
                Image(systemName: stageSymbolName(snap.stage))
                    .font(.system(size: 13, weight: .semibold))
                    .foregroundStyle(accent)
                Text(snap.headline)
                    .font(.system(size: 14, weight: .bold))
                    .lineLimit(1)
                Spacer(minLength: 6)
                if let total = snap.totalHostCount, total > 0 {
                    Text(isZh ? "\(snap.onlineHostCount ?? 0)/\(total) 在线" : "\(snap.onlineHostCount ?? 0)/\(total) online")
                        .font(.system(size: 11, weight: .medium))
                        .foregroundStyle(.secondary)
                        .padding(.horizontal, 8)
                        .padding(.vertical, 3)
                        .background(.quaternary, in: Capsule())
                }
            }

            if !recent.isEmpty {
                VStack(spacing: 5) {
                    ForEach(recent, id: \.self) { item in
                        Link(destination: resolvedURL(item.deepLinkUri, fallback: "octopus://activity")) {
                            HStack(spacing: 8) {
                                Circle()
                                    .fill(stageAccentColor(item.stage))
                                    .frame(width: 7, height: 7)
                                Text(item.title)
                                    .font(.system(size: 12, weight: .semibold))
                                    .foregroundStyle(.primary)
                                    .lineLimit(1)
                                Spacer(minLength: 4)
                                Text(item.subtitle)
                                    .font(.system(size: 11))
                                    .foregroundStyle(.secondary)
                                    .lineLimit(1)
                            }
                            .padding(.horizontal, 10)
                            .padding(.vertical, 6)
                            .background(.quaternary.opacity(0.6), in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                        }
                    }
                }
            } else if !targets.isEmpty {
                VStack(spacing: 5) {
                    ForEach(targets, id: \.self) { target in
                        Link(destination: resolvedURL(target.deepLinkUri, fallback: "octopus://dispatch")) {
                            HStack(spacing: 8) {
                                Circle()
                                    .fill(target.isOnline ? Color.green : Color.secondary)
                                    .frame(width: 7, height: 7)
                                Text(target.label)
                                    .font(.system(size: 12, weight: .semibold))
                                    .foregroundStyle(.primary)
                                    .lineLimit(1)
                                Spacer(minLength: 4)
                                Text(target.hostName)
                                    .font(.system(size: 11))
                                    .foregroundStyle(.secondary)
                                    .lineLimit(1)
                            }
                            .padding(.horizontal, 10)
                            .padding(.vertical, 6)
                            .background(.quaternary.opacity(0.6), in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                        }
                    }
                }
            } else {
                Text(snap.subtitle)
                    .font(.system(size: 12))
                    .foregroundStyle(.secondary)
                    .lineLimit(2)
                Spacer(minLength: 2)
            }

            Spacer(minLength: 0)

            HStack(spacing: 6) {
                Link(destination: resolvedURL(snap.dispatchDeepLink, fallback: "octopus://dispatch")) {
                    Label(isZh ? "派活" : "Dispatch", systemImage: "bolt.fill")
                        .font(.system(size: 12, weight: .semibold))
                        .frame(maxWidth: .infinity)
                        .padding(.vertical, 6)
                        .background(Color.accentColor, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                        .foregroundStyle(.white)
                }

                Link(destination: resolvedURL(snap.voiceDispatchDeepLink, fallback: "octopus://dispatch?mode=voice")) {
                    Label(isZh ? "语音" : "Voice", systemImage: "mic.fill")
                        .font(.system(size: 12, weight: .semibold))
                        .frame(maxWidth: .infinity)
                        .padding(.vertical, 6)
                        .background(.quaternary, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                        .foregroundStyle(.primary)
                }

                Link(destination: resolvedURL(snap.scanDeepLink, fallback: "octopus://scan")) {
                    Label(isZh ? "扫一扫" : "Scan", systemImage: "qrcode.viewfinder")
                        .font(.system(size: 12, weight: .semibold))
                        .frame(maxWidth: .infinity)
                        .padding(.vertical, 6)
                        .background(.quaternary, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                        .foregroundStyle(.primary)
                }
            }
        }
        .widgetURL(resolvedURL(snap.primaryDeepLink, fallback: "octopus://activity"))
        .octopusContainerBackground()
    }

    private var circularLockBody: some View {
        let snap = entry.snapshot
        let count = snap.pendingApprovalCount > 0
            ? snap.pendingApprovalCount
            : snap.errorCount > 0
                ? snap.errorCount
                : snap.runningCount

        return ZStack {
            VStack(spacing: 2) {
                Image(systemName: stageSymbolName(snap.stage))
                    .font(.system(size: 16, weight: .semibold))
                Text(count > 0 ? "\(count)" : "OK")
                    .font(.system(size: 11, weight: .bold, design: .rounded))
            }
        }
        .widgetURL(resolvedURL(snap.primaryDeepLink, fallback: "octopus://activity"))
        .octopusContainerBackground()
    }

    private var rectangularLockBody: some View {
        let snap = entry.snapshot
        return VStack(alignment: .leading, spacing: 2) {
            HStack(spacing: 4) {
                Image(systemName: stageSymbolName(snap.stage))
                    .font(.system(size: 12, weight: .semibold))
                Text("Octopus")
                    .font(.system(size: 12, weight: .bold))
            }
            Text(snap.headline)
                .font(.system(size: 13, weight: .semibold))
                .lineLimit(1)
            if !snap.subtitle.isEmpty {
                Text(snap.subtitle)
                    .font(.system(size: 11))
                    .foregroundStyle(.secondary)
                    .lineLimit(1)
            }
        }
        .widgetURL(resolvedURL(snap.primaryDeepLink, fallback: "octopus://activity"))
        .octopusContainerBackground()
    }
}

private struct OctopusQuickToolsHomeWidgetView: View {
    let entry: OctopusWidgetEntry

    var body: some View {
        let snap = entry.snapshot
        let isZh = Locale.current.language.languageCode?.identifier == "zh"
        let accent = stageAccentColor(snap.stage)

        VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 5) {
                Circle()
                    .fill(accent)
                    .frame(width: 7, height: 7)
                Text(snap.headline)
                    .font(.system(size: 12, weight: .bold))
                    .lineLimit(1)
            }

            Grid(horizontalSpacing: 6, verticalSpacing: 6) {
                GridRow {
                    toolTile(
                        title: isZh ? "派活" : "Dispatch",
                        systemImage: "bolt.fill",
                        url: resolvedURL(snap.dispatchDeepLink, fallback: "octopus://dispatch"),
                        prominent: true
                    )
                    toolTile(
                        title: isZh ? "语音" : "Voice",
                        systemImage: "mic.fill",
                        url: resolvedURL(snap.voiceDispatchDeepLink, fallback: "octopus://dispatch?mode=voice"),
                        prominent: false
                    )
                }
                GridRow {
                    toolTile(
                        title: isZh ? "扫一扫" : "Scan",
                        systemImage: "qrcode.viewfinder",
                        url: resolvedURL(snap.scanDeepLink, fallback: "octopus://scan"),
                        prominent: false
                    )
                    toolTile(
                        title: snap.shortChip.isEmpty ? (isZh ? "动态" : "Activity") : snap.shortChip,
                        systemImage: stageSymbolName(snap.stage),
                        url: resolvedURL(snap.primaryDeepLink, fallback: "octopus://activity"),
                        prominent: false
                    )
                }
            }
        }
        .octopusContainerBackground()
    }

    private func toolTile(title: String, systemImage: String, url: URL, prominent: Bool) -> some View {
        Link(destination: url) {
            VStack(spacing: 4) {
                Image(systemName: systemImage)
                    .font(.system(size: 14, weight: .semibold))
                Text(title)
                    .font(.system(size: 11, weight: .semibold))
                    .lineLimit(1)
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .background(
                prominent ? AnyShapeStyle(Color.accentColor) : AnyShapeStyle(.quaternary),
                in: RoundedRectangle(cornerRadius: 12, style: .continuous)
            )
            .foregroundStyle(prominent ? .white : .primary)
        }
    }
}

@available(iOS 16.0, *)
struct OctopusStatusHomeWidget: Widget {
    let kind = "com.aidotnet.octopus.mobile.widget.status"

    var body: some WidgetConfiguration {
        StaticConfiguration(kind: kind, provider: OctopusWidgetTimelineProvider()) { entry in
            OctopusStatusHomeWidgetView(entry: entry)
        }
        .configurationDisplayName("Octopus Fleet")
        .description("Live agent status, pending approvals, and quick dispatch.")
        .supportedFamilies([.systemSmall, .systemMedium, .accessoryCircular, .accessoryRectangular])
    }
}

@available(iOS 16.0, *)
struct OctopusQuickToolsHomeWidget: Widget {
    let kind = "com.aidotnet.octopus.mobile.widget.quicktools"

    var body: some WidgetConfiguration {
        StaticConfiguration(kind: kind, provider: OctopusWidgetTimelineProvider()) { entry in
            OctopusQuickToolsHomeWidgetView(entry: entry)
        }
        .configurationDisplayName("Octopus Quick Tools")
        .description("One-tap grid for Dispatch, Voice, QR Scan, and Activity.")
        .supportedFamilies([.systemSmall])
    }
}
