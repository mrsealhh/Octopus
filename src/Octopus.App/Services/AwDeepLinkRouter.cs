using Octopus.App.Bots;
using Octopus.App.Composition;
using Octopus.App.Runtime;
using Octopus.Core.Agents;
using Octopus.Plugins.Marketplace;

namespace Octopus.App.Services;

/// <summary>Normalized classification of an incoming <c>octopus://</c> desktop protocol URI.</summary>
public enum AwDeepLinkKind
{
    Unknown,
    AuthDone,
    BotImport,
    PluginInstall,
    ProviderImport,
}

/// <summary>
/// Central dispatcher for incoming <c>octopus://</c> desktop protocol URIs (<c>auth-done</c>, <c>bot/import</c>,
/// <c>plugin/install</c>, <c>provider/import</c>).
/// </summary>
public static class AwDeepLinkRouter
{
    /// <summary>Raised for every valid <c>octopus://</c> URI dispatched through <see cref="Dispatch"/>.</summary>
    public static event Action<Uri, AwDeepLinkKind>? DeepLinkReceived;

    /// <summary>Classifies an <c>octopus://</c> protocol URI without side effects.</summary>
    public static AwDeepLinkKind Classify(Uri? uri)
    {
        if (uri is null || !string.Equals(uri.Scheme, "octopus", StringComparison.OrdinalIgnoreCase))
        {
            return AwDeepLinkKind.Unknown;
        }

        if (string.Equals(uri.Host, "auth-done", StringComparison.OrdinalIgnoreCase))
        {
            return AwDeepLinkKind.AuthDone;
        }

        if (BotShareCodec.IsBotImportUri(uri))
        {
            return AwDeepLinkKind.BotImport;
        }

        if (PluginInstallLink.IsPluginInstallUri(uri))
        {
            return AwDeepLinkKind.PluginInstall;
        }

        if (ProviderImportLink.IsProviderImportUri(uri))
        {
            return AwDeepLinkKind.ProviderImport;
        }

        return AwDeepLinkKind.Unknown;
    }

    /// <summary>Dispatches a valid <c>octopus://</c> URI to the active workbench runtime and subscribers.</summary>
    public static AwDeepLinkKind Dispatch(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!string.Equals(uri.Scheme, "octopus", StringComparison.OrdinalIgnoreCase))
        {
            return AwDeepLinkKind.Unknown;
        }

        var kind = Classify(uri);
        var runtime = AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<AwWorkbenchRuntime>() : null;

        switch (kind)
        {
            case AwDeepLinkKind.AuthDone:
                runtime?.OpenSettings("account-devices");
                break;

            case AwDeepLinkKind.PluginInstall:
                runtime?.OpenPluginMarketplace();
                break;

            case AwDeepLinkKind.ProviderImport:
                runtime?.OpenSettings("providers");
                break;

            case AwDeepLinkKind.BotImport:
                break;
        }

        DeepLinkReceived?.Invoke(uri, kind);
        return kind;
    }
}
