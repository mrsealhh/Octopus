using AwAUI.Graphics;
using AwAUI.Platform;

namespace Octopus.App.Platform;

/// <summary>Platform-neutral clipboard adapter backed by <see cref="Clipboard"/>.</summary>
public sealed class AwClipboard
{
    private readonly Func<Clipboard?> _provider;

    public AwClipboard(Clipboard? clipboard)
        : this(() => clipboard)
    {
    }

    public AwClipboard(Func<Clipboard?> provider)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
    }

    public bool IsSupported => _provider() is not null;

    public Task<string?> GetTextAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _provider() is { } clipboard
            ? clipboard.GetTextAsync()
            : Task.FromResult<string?>(null);
    }

    public Task<bool> SetTextAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        cancellationToken.ThrowIfCancellationRequested();
        return _provider() is { } clipboard
            ? clipboard.SetTextAsync(text)
            : Task.FromResult(false);
    }

    public Task<string?> GetHtmlAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _provider() is { } clipboard
            ? clipboard.GetHtmlAsync()
            : Task.FromResult<string?>(null);
    }

    public Task<bool> SetHtmlAsync(string html, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(html);
        cancellationToken.ThrowIfCancellationRequested();
        return _provider() is { } clipboard
            ? clipboard.SetHtmlAsync(html)
            : Task.FromResult(false);
    }

    public Task<Bitmap?> GetImageAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _provider() is { } clipboard
            ? clipboard.GetImageAsync()
            : Task.FromResult<Bitmap?>(null);
    }

    public Task<bool> SetImageAsync(Bitmap image, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        cancellationToken.ThrowIfCancellationRequested();
        return _provider() is { } clipboard
            ? clipboard.SetImageAsync(image)
            : Task.FromResult(false);
    }

    public Task<IReadOnlyList<StorageFile>> GetFilesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _provider() is { } clipboard
            ? clipboard.GetFilesAsync()
            : Task.FromResult<IReadOnlyList<StorageFile>>([]);
    }

    public Task<bool> ClearAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _provider() is { } clipboard
            ? clipboard.ClearAsync()
            : Task.FromResult(false);
    }
}
