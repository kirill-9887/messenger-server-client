using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using System.IO;
using System.Threading.Tasks;

public class FilePickerService(Visual rootVisual)
{
    public async Task<string?> OpenFileAsync()
    {
        var topLevel = TopLevel.GetTopLevel(rootVisual);
        if (topLevel?.StorageProvider is not { CanOpen: true } provider)
            return null;

        var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose file for send...",
            AllowMultiple = false
        });

        if (files.Count > 0)
        {
            return files[0].TryGetLocalPath();
        }
        return null;
    }

    public async Task<Stream?> SaveFileAsync(string suggestedFileName)
    {
        var topLevel = TopLevel.GetTopLevel(rootVisual);
        if (topLevel?.StorageProvider is not { CanSave: true } provider)
            return null;

        var file = await provider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save file as...",
            SuggestedFileName = suggestedFileName
        });

        return file is not null ? await file.OpenWriteAsync() : null;
    }
}