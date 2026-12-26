using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using Messenger.Client.Entities;
using System;
using System.IO;
using System.Threading;

namespace Messenger.Client.Models;

public partial class MessageItem : ObservableObject
{
    public Guid Id { get; set; }
    public Guid RoomId { get; set; }
    public bool IsIncoming { get; set; }
    public DateTime Timestamp { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsText))]
    [NotifyPropertyChangedFor(nameof(IsImage))]
    [NotifyPropertyChangedFor(nameof(IsFile))]
    [NotifyPropertyChangedFor(nameof(ShowImagePreview))]
    [NotifyPropertyChangedFor(nameof(ShowFileCard))]
    public MessageContentType _contentType;

    public bool IsText => ContentType == MessageContentType.Text;
    public bool IsImage => ContentType == MessageContentType.Image;
    public bool IsFile => ContentType == MessageContentType.File;

    [ObservableProperty]
    private string? _textContent;

    [ObservableProperty]
    private string? _fileName;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOpen))]
    [NotifyPropertyChangedFor(nameof(ImageBitmap))]
    [NotifyPropertyChangedFor(nameof(ShowImagePreview))]
    [NotifyPropertyChangedFor(nameof(ShowFileCard))]
    private string? _localFilePath;

    public long FileSize { get; set; }
    public string FormattedFileSize => FormatBytes(FileSize);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private double _progress;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsInProgress))]
    [NotifyPropertyChangedFor(nameof(CanCancel))]
    [NotifyPropertyChangedFor(nameof(CanOpen))]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyPropertyChangedFor(nameof(ImageBitmap))]
    [NotifyPropertyChangedFor(nameof(ShowImagePreview))]
    [NotifyPropertyChangedFor(nameof(ShowFileCard))]
    private MessageTransferState _state;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCancel))]
    private CancellationTokenSource? _ctSourse;

    public bool IsInProgress => State is MessageTransferState.Encrypting
                                      or MessageTransferState.Uploading
                                      or MessageTransferState.Downloading
                                      or MessageTransferState.Decrypting;

    public bool CanCancel => IsInProgress && CtSourse is not null && !CtSourse.IsCancellationRequested;

    public bool CanOpen => State == MessageTransferState.Completed
                                 && !string.IsNullOrEmpty(LocalFilePath)
                                 && File.Exists(LocalFilePath);

    private Bitmap? _cachedBitmap;
    public Bitmap? ImageBitmap
    {
        get
        {
            if (!IsImage || State != MessageTransferState.Completed || string.IsNullOrEmpty(LocalFilePath)
                || !File.Exists(LocalFilePath))
                return null;

            if (_cachedBitmap is null)
            {
                try
                {
                    using var stream = File.OpenRead(LocalFilePath);
                    _cachedBitmap = Bitmap.DecodeToWidth(stream, 400);
                }
                catch
                {
                    return null;
                }
            }
            return _cachedBitmap;
        }
    }

    public bool ShowImagePreview => IsImage && ImageBitmap is not null;
    public bool ShowFileCard => IsFile || (IsImage && ImageBitmap is null);

    public string StatusText => State switch
    {
        MessageTransferState.Encrypting => $"Encrypting... {Progress:F0}%",
        MessageTransferState.Uploading => $"Sending... {Progress:F0}%",
        MessageTransferState.Downloading => $"Receiving... {Progress:F0}%",
        MessageTransferState.Decrypting => $"Decrypting... {Progress:F0}%",
        MessageTransferState.Completed => Timestamp.ToLocalTime().ToString("HH:mm"),
        MessageTransferState.Canceled => $"Cancelled {Timestamp.ToLocalTime().ToString("HH:mm")}",
        MessageTransferState.Failed => $"Failed {Timestamp.ToLocalTime().ToString("HH:mm")}",
        _ => string.Empty
    };

    public void CancelTransfer()
    {
        if (CanCancel)
        {
            CtSourse?.Cancel();
            OnPropertyChanged(nameof(CanCancel));
        }
    }

    public static MessageContentType DetectContentType(string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext is ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".bmp"
            ? MessageContentType.Image
            : MessageContentType.File;
    }

    private static string FormatBytes(long bytes)
    {
        string[] suffixes = ["B", "KB", "MB", "GB"];
        int i = 0;
        double dblBytes = bytes;
        while (dblBytes >= 1024 && i < suffixes.Length - 1)
        {
            dblBytes /= 1024;
            i++;
        }
        return $"{dblBytes:0.##} {suffixes[i]}";
    }

    public IProgress<double> GetProgress(double minStep = 0.5)
    {
        double lastReported = -1;

        return new Progress<double>(percent =>
        {
            if (percent - lastReported >= minStep || percent >= 100.0 || percent <= 0.0)
            {
                lastReported = percent;
                Progress = percent;
            }
        });
    }

    public void Dispose()
    {
        _cachedBitmap?.Dispose();
        _cachedBitmap = null;

        CtSourse?.Dispose();
        CtSourse = null;
    }
}