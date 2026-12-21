using AwAUI.Platform;

namespace Octopus.App.Platform;

/// <summary>Platform-neutral file and folder picker adapter backed by <see cref="StorageProvider"/>.</summary>
public sealed class AwStoragePicker
{
    private readonly Func<StorageProvider?> _provider;

    public AwStoragePicker(StorageProvider? storageProvider)
        : this(() => storageProvider)
    {
    }

    public AwStoragePicker(Func<StorageProvider?> provider)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
    }

    public bool IsSupported => _provider() is { IsSupported: true };

    public Task<StorageFile?> OpenFileAsync(FilePickerOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();
        return _provider() is { } storage
            ? storage.OpenFileAsync(options)
            : Task.FromResult<StorageFile?>(null);
    }

    public Task<IReadOnlyList<StorageFile>> OpenFilesAsync(FilePickerOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();
        return _provider() is { } storage
            ? storage.OpenFilesAsync(options)
            : Task.FromResult<IReadOnlyList<StorageFile>>([]);
    }

    public Task<StorageFile?> SaveFileAsync(FilePickerOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();
        return _provider() is { } storage
            ? storage.SaveFileAsync(options)
            : Task.FromResult<StorageFile?>(null);
    }

    public Task<StorageFolder?> OpenFolderAsync(FilePickerOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();
        return _provider() is { } storage
            ? storage.OpenFolderAsync(options)
            : Task.FromResult<StorageFolder?>(null);
    }

    public Task<StorageFile?> TryGetFileFromPathAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        cancellationToken.ThrowIfCancellationRequested();
        return _provider() is { } storage
            ? storage.TryGetFileFromPathAsync(path)
            : Task.FromResult<StorageFile?>(null);
    }

    public Task<StorageFolder?> TryGetFolderFromPathAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        cancellationToken.ThrowIfCancellationRequested();
        return _provider() is { } storage
            ? storage.TryGetFolderFromPathAsync(path)
            : Task.FromResult<StorageFolder?>(null);
    }
}
