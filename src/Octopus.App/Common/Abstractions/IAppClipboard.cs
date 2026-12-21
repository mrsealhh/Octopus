namespace Octopus.App.Common.Abstractions;

/// <summary>Raw image bytes read from or written to the system clipboard.</summary>
public sealed record AppClipboardImage(byte[] Bytes, string MimeType = "image/png");

/// <summary>UI-framework-agnostic clipboard abstraction supporting plain text, HTML, and image bytes.</summary>
public interface IAppClipboard
{
    Task<string?> GetTextAsync(CancellationToken cancellationToken = default);

    Task SetTextAsync(string text, CancellationToken cancellationToken = default);

    Task<string?> GetHtmlAsync(CancellationToken cancellationToken = default);

    Task SetHtmlAsync(string plainText, string htmlFragment, CancellationToken cancellationToken = default);

    Task<AppClipboardImage?> GetImageAsync(CancellationToken cancellationToken = default);

    Task SetImageAsync(byte[] imageBytes, string mimeType = "image/png", CancellationToken cancellationToken = default);

    Task ClearAsync(CancellationToken cancellationToken = default);
}
