using Avalonia.Platform.Storage;
using Octopus.App.Localization;
using Octopus.App.Services;

namespace Octopus.App.Dialogs;

/// <summary>The system file and folder pickers of the main window.</summary>
public sealed class PickerService(IWindowAccessor windows) : IPickerService
{
    public async Task<string?> PickFolderAsync()
    {
        var storage = windows.Window?.StorageProvider;
        if (storage is null)
        {
            return null;
        }
        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = AppLangResources.Get(AppLangResourceKind.ChooseProjectFolder),
            AllowMultiple = false,
        });
        return folders.Count == 0 ? null : folders[0].TryGetLocalPath();
    }

    public async Task<string?> PickFileAsync(string? startDirectory)
    {
        var storage = windows.Window?.StorageProvider;
        if (storage is null)
        {
            return null;
        }
        IStorageFolder? start = null;
        if (startDirectory is not null && Directory.Exists(startDirectory))
        {
            start = await storage.TryGetFolderFromPathAsync(startDirectory);
        }
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = AppLangResources.Get(AppLangResourceKind.OpenFile),
            AllowMultiple = false,
            SuggestedStartLocation = start,
        });
        return files.Count == 0 ? null : files[0].TryGetLocalPath();
    }

    public async Task<string?> PickImageAsync()
    {
        var storage = windows.Window?.StorageProvider;
        if (storage is null)
        {
            return null;
        }
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = AppLangResources.Get(AppLangResourceKind.ProjectAppearanceChoosePicture),
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType(AppLangResources.Get(AppLangResourceKind.ProjectAppearancePictureFilter))
                {
                    Patterns = ["*.png", "*.jpg", "*.jpeg", "*.gif", "*.webp", "*.bmp", "*.ico"],
                    AppleUniformTypeIdentifiers = ["public.image"],
                    MimeTypes = ["image/*"],
                },
            ],
        });
        return files.Count == 0 ? null : files[0].TryGetLocalPath();
    }

    public async Task<string?> SaveFileAsync(
        string suggestedFileName,
        string? title = null,
        string? defaultExtension = null,
        IReadOnlyList<(string Name, IReadOnlyList<string> Patterns)>? filters = null)
    {
        var storage = windows.Window?.StorageProvider;
        if (storage is null)
        {
            return null;
        }
        var options = new FilePickerSaveOptions
        {
            Title = string.IsNullOrWhiteSpace(title) ? AppLangResources.Get(AppLangResourceKind.Save) : title,
            SuggestedFileName = suggestedFileName,
            DefaultExtension = defaultExtension,
            ShowOverwritePrompt = true,
        };
        if (filters is { Count: > 0 })
        {
            options.FileTypeChoices = filters
                .Select(f => new FilePickerFileType(f.Name) { Patterns = f.Patterns })
                .ToList();
        }
        var file = await storage.SaveFilePickerAsync(options);
        return file?.TryGetLocalPath();
    }

    public async Task<IReadOnlyList<string>> PickFilesAsync(string? title = null, string? startDirectory = null)
    {
        var storage = windows.Window?.StorageProvider;
        if (storage is null) return [];
        IStorageFolder? start = null;
        if (startDirectory is not null && Directory.Exists(startDirectory))
        {
            start = await storage.TryGetFolderFromPathAsync(startDirectory);
        }
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = string.IsNullOrWhiteSpace(title) ? AppLangResources.Get(AppLangResourceKind.ExplorerUploadFilesTitle) : title,
            AllowMultiple = true,
            SuggestedStartLocation = start,
        });
        return files.Select(static f => f.TryGetLocalPath()).Where(static p => !string.IsNullOrWhiteSpace(p)).Cast<string>().ToList();
    }

    public async Task<IReadOnlyList<string>> PickFoldersAsync(string? title = null)
    {
        var storage = windows.Window?.StorageProvider;
        if (storage is null) return [];
        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = string.IsNullOrWhiteSpace(title) ? AppLangResources.Get(AppLangResourceKind.ExplorerUploadFoldersTitle) : title,
            AllowMultiple = true,
        });
        return folders.Select(static f => f.TryGetLocalPath()).Where(static p => !string.IsNullOrWhiteSpace(p)).Cast<string>().ToList();
    }
}
