namespace Octopus.App.Services;

/// <summary>The system pickers, anchored to the main window.</summary>
public interface IPickerService
{
    Task<string?> PickFolderAsync();
    Task<string?> PickFileAsync(string? startDirectory);
    /// <summary>An image file (png, jpg, gif, webp, bmp, ico); null when cancelled.</summary>
    Task<string?> PickImageAsync();

    /// <summary>Prompts for a destination file path to save/export content; null when cancelled or unsupported.</summary>
    Task<string?> SaveFileAsync(string suggestedFileName, string? title = null, string? defaultExtension = null, IReadOnlyList<(string Name, IReadOnlyList<string> Patterns)>? filters = null) =>
        Task.FromResult<string?>(null);

    /// <summary>Prompts for one or more local files; empty when cancelled.</summary>
    Task<IReadOnlyList<string>> PickFilesAsync(string? title = null, string? startDirectory = null) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>Prompts for one or more local folders; empty when cancelled.</summary>
    Task<IReadOnlyList<string>> PickFoldersAsync(string? title = null) =>
        Task.FromResult<IReadOnlyList<string>>([]);
}
