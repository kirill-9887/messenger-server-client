using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Messenger.Client.Models;
using Messenger.Client.ViewModels;
using System.IO;

namespace Messenger.Client.Views;

public partial class RoomView : UserControl
{
    public RoomView()
    {
        InitializeComponent();
    }

    private async void OnAttachFileClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not RoomViewModel vm) return;

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null) return;

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Выберите файл для шифрования и отправки",
            AllowMultiple = false
        });

        if (files.Count > 0)
        {
            var localPath = files[0].TryGetLocalPath();
            if (!string.IsNullOrEmpty(localPath))
            {
                await vm.SendFileAsync(localPath);
            }
        }
    }

    private async void OnSaveFileClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MessageItem item } || string.IsNullOrEmpty(item.LocalFilePath))
            return;

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null) return;

        var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Сохранить расшифрованный файл",
            SuggestedFileName = item.FileName
        });

        if (file is not null)
        {
            await using var sourceStream = File.OpenRead(item.LocalFilePath);
            await using var destStream = await file.OpenWriteAsync();
            await sourceStream.CopyToAsync(destStream);
        }
    }
}