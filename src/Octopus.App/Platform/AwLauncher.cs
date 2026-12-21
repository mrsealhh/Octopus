using AwAUI.Platform;

namespace Octopus.App.Platform;

/// <summary>Platform-neutral URI, file, and folder launcher adapter backed by <see cref="Launcher"/>.</summary>
public sealed class AwLauncher
{
    private readonly Func<Launcher?> _provider;

    public AwLauncher(Launcher? launcher)
        : this(() => launcher)
    {
    }

    public AwLauncher(Func<Launcher?> provider)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
    }

    public bool IsSupported => _provider() is { IsSupported: true };

    public bool CanLaunchUri(Uri? uri) => _provider()?.CanLaunchUri(uri) ?? false;

    public Task<bool> LaunchUriAsync(Uri uri, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        cancellationToken.ThrowIfCancellationRequested();
        return _provider() is { } launcher && launcher.CanLaunchUri(uri)
            ? launcher.LaunchUriAsync(uri)
            : Task.FromResult(false);
    }

    public Task<bool> LaunchFileAsync(StorageFile file, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        cancellationToken.ThrowIfCancellationRequested();
        return _provider() is { } launcher
            ? launcher.LaunchFileAsync(file)
            : Task.FromResult(false);
    }

    public Task<bool> LaunchFolderAsync(StorageFolder folder, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(folder);
        cancellationToken.ThrowIfCancellationRequested();
        return _provider() is { } launcher
            ? launcher.LaunchFolderAsync(folder)
            : Task.FromResult(false);
    }
}
