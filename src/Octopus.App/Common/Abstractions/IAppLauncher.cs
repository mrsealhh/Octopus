namespace Octopus.App.Common.Abstractions;

/// <summary>UI-framework-agnostic launcher for opening URIs, local files, and folders in the host OS.</summary>
public interface IAppLauncher
{
    Task<bool> OpenUriAsync(Uri uri, CancellationToken cancellationToken = default);

    Task<bool> OpenFileAsync(string path, CancellationToken cancellationToken = default);

    Task<bool> OpenFolderAsync(string path, CancellationToken cancellationToken = default);

    Task<bool> RevealInFileManagerAsync(string path, CancellationToken cancellationToken = default);
}
