using System.Text;

namespace Octopus.Mobile.Notifications;

/// <summary>
/// Parsed payload of an <c>octopus://session?hostId=…&amp;projectId=…&amp;itemId=…&amp;entryId=…&amp;kind=…</c> deep link
/// produced by local background notifications.
/// </summary>
public sealed record SessionDeepLink(
    string HostId,
    string? ProjectId,
    string? ItemId,
    string? EntryId,
    string? Kind)
{
    public static string CategoryKey(MobileNotificationCategory category) => category switch
    {
        MobileNotificationCategory.Approval => "approval",
        MobileNotificationCategory.Completed => "completed",
        MobileNotificationCategory.Failed => "failed",
        _ => "status",
    };

    /// <summary>Builds the stable notification dedupe/cancellation identifier <c>{hostId}:{itemId}:{entryId ?? category}</c>.</summary>
    public static string BuildNotificationIdentifier(string hostId, string itemId, string? entryId, MobileNotificationCategory category) =>
        BuildNotificationIdentifier(hostId, itemId, entryId, CategoryKey(category));

    /// <summary>Builds the stable notification dedupe/cancellation identifier <c>{hostId}:{itemId}:{entryId ?? kind}</c>.</summary>
    public static string BuildNotificationIdentifier(string hostId, string itemId, string? entryId, string? kind)
    {
        var suffix = !string.IsNullOrWhiteSpace(entryId)
            ? entryId.Trim()
            : !string.IsNullOrWhiteSpace(kind)
                ? kind.Trim().ToLowerInvariant()
                : "status";
        return $"{hostId}:{itemId}:{suffix}";
    }

    /// <summary>Builds an <c>octopus://session?…</c> deep-link URI.</summary>
    public static string BuildUri(
        string hostId,
        string? projectId,
        string? itemId,
        string? entryId,
        MobileNotificationCategory category)
    {
        var sb = new StringBuilder("octopus://session?hostId=");
        sb.Append(Uri.EscapeDataString(hostId));
        if (!string.IsNullOrWhiteSpace(projectId))
        {
            sb.Append("&projectId=").Append(Uri.EscapeDataString(projectId));
        }
        if (!string.IsNullOrWhiteSpace(itemId))
        {
            sb.Append("&itemId=").Append(Uri.EscapeDataString(itemId));
        }
        if (!string.IsNullOrWhiteSpace(entryId))
        {
            sb.Append("&entryId=").Append(Uri.EscapeDataString(entryId));
        }
        sb.Append("&kind=").Append(CategoryKey(category));
        return sb.ToString();
    }

    /// <summary>Parses an <c>octopus://session?…</c> URI without reflection so it stays 100% NativeAOT-safe.</summary>
    public static bool TryParse(Uri? uri, out SessionDeepLink? target)
    {
        target = null;
        if (uri is null
            || !string.Equals(uri.Scheme, "octopus", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, "session", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string? hostId = null;
        string? projectId = null;
        string? itemId = null;
        string? entryId = null;
        string? kind = null;

        var query = uri.Query;
        if (!string.IsNullOrEmpty(query))
        {
            var span = query.AsSpan();
            if (span[0] == '?') span = span[1..];
            while (!span.IsEmpty)
            {
                var amp = span.IndexOf('&');
                ReadOnlySpan<char> pair;
                if (amp >= 0)
                {
                    pair = span[..amp];
                    span = span[(amp + 1)..];
                }
                else
                {
                    pair = span;
                    span = ReadOnlySpan<char>.Empty;
                }
                if (pair.IsEmpty) continue;
                var eq = pair.IndexOf('=');
                if (eq <= 0) continue;
                var rawKey = pair[..eq].ToString();
                var rawVal = pair[(eq + 1)..].ToString();
                string val;
                try
                {
                    val = Uri.UnescapeDataString(rawVal).Trim();
                }
                catch (UriFormatException)
                {
                    val = rawVal.Trim();
                }
                if (val.Length == 0) continue;

                if (string.Equals(rawKey, "hostId", StringComparison.OrdinalIgnoreCase)) hostId = val;
                else if (string.Equals(rawKey, "projectId", StringComparison.OrdinalIgnoreCase)) projectId = val;
                else if (string.Equals(rawKey, "itemId", StringComparison.OrdinalIgnoreCase)) itemId = val;
                else if (string.Equals(rawKey, "entryId", StringComparison.OrdinalIgnoreCase)) entryId = val;
                else if (string.Equals(rawKey, "kind", StringComparison.OrdinalIgnoreCase)) kind = val.ToLowerInvariant();
            }
        }

        if (string.IsNullOrWhiteSpace(hostId)) return false;
        target = new SessionDeepLink(hostId, projectId, itemId, entryId, kind);
        return true;
    }
}
