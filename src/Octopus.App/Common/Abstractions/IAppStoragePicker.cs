namespace Octopus.App.Common.Abstractions;

/// <summary>File type filter used by <see cref="IAppStoragePicker"/>.</summary>
public sealed record AppFileTypeFilter(
    string Name,
    IReadOnlyList<string> Patterns,
    IReadOnlyList<string>? MimeTypes = null,
    IReadOnlyList<string>? AppleUniformTypeIdentifiers = null);

/// <summary>Options for opening one or more files via <see cref="IAppStoragePicker"/>.</summary>
public sealed record AppOpenFileOptions(
    string? Title = null,
    string? StartDirectory = null,
    bool AllowMultiple = false,
    IReadOnlyList<AppFileTypeFilter>? FileTypes = null);

/// <summary>Options for choosing a save path via <see cref="IAppStoragePicker"/>.</summary>
public sealed record AppSaveFileOptions(
    string SuggestedFileName,
    string? Title = null,
    string? StartDirectory = null,
    string? DefaultExtension = null,
    IReadOnlyList<AppFileTypeFilter>? FileTypes = null,
    bool ShowOverwritePrompt = true);

/// <summary>Options for picking one or more folders via <see cref="IAppStoragePicker"/>.</summary>
public sealed record AppFolderPickerOptions(
    string? Title = null,
    string? StartDirectory = null,
    bool AllowMultiple = false);

/// <summary>UI-framework-agnostic file and folder picker abstraction.</summary>
public interface IAppStoragePicker
{
    Task<string?> OpenFileAsync(AppOpenFileOptions? options = null, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> OpenFilesAsync(AppOpenFileOptions? options = null, CancellationToken cancellationToken = default);

    Task<string?> SaveFileAsync(AppSaveFileOptions options, CancellationToken cancellationToken = default);

    Task<string?> PickFolderAsync(AppFolderPickerOptions? options = null, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> PickFoldersAsync(AppFolderPickerOptions? options = null, CancellationToken cancellationToken = default);
}
