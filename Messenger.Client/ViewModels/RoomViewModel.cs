using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Messenger.Client.Entities;
using Messenger.Client.Models;
using Messenger.Client.Services;
using Messenger.ServiceContracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Messenger.Client.ViewModels;

public partial class RoomViewModel : ViewModelBase, IDisposable
{
    private readonly MessengerApiService _apiService;
    private readonly Action<string, int> _notify;
    private readonly Action<LocalRoomItem> _onRoomClosed;
    private readonly CancellationTokenSource _roomCts = new();
    private readonly ConcurrentDictionary<string, IncomingFileState> _incomingFiles = new();
    private readonly int _fragSize = 64 * 1024;

    public LocalRoomItem RoomItem { get; }
    public ObservableCollection<MessageItem> Messages { get; } = new();

    [ObservableProperty]
    private string _messageText = string.Empty;

    private void Notify(string message, int durationMs = 3000)
        => _notify(message, durationMs);


    public RoomViewModel(
        LocalRoomItem room,
        MessengerApiService apiService,
        Action<string, int> notify,
        Action<LocalRoomItem> onRoomClosed)
    {
        RoomItem = room;
        _apiService = apiService;
        _notify = notify;
        _onRoomClosed = onRoomClosed;

        _ = InitializeRoomAsync(_roomCts.Token);
    }

    private async Task InitializeRoomAsync(CancellationToken ct = default)
    {
        await LoadHistoryAsync(ct);

        int retryDelaySeconds = 2;

        while (!ct.IsCancellationRequested)
        {
            using var delOldIncompleteDownloadsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            var now = DateTime.UtcNow;
            foreach (var fileState in _incomingFiles.Values)
            {
                fileState.LastActivityUtc = now;
            }

            var listenTask = ListenIncomingMessagesAsync(delOldIncompleteDownloadsCts, () => retryDelaySeconds = 2);
            var deleteOldTask = DeleteOldIncompleteDownloadsAsync(delOldIncompleteDownloadsCts.Token);

            await Task.WhenAll(listenTask, deleteOldTask);

            if (ct.IsCancellationRequested)
                break;

            if (!await listenTask)
                break;

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(retryDelaySeconds), ct);
                retryDelaySeconds = Math.Min(retryDelaySeconds * 2, 15);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task LoadHistoryAsync(CancellationToken ct = default)
    {
        try
        {
            var history = await _apiService.GetLocalMessagesAsync(RoomItem.Id, ct);
            Messages.Clear();
            foreach (var msg in history)
            {
                Messages.Add(new MessageItem
                {
                    Id = msg.Id,
                    RoomId = msg.RoomId,
                    IsIncoming = msg.IsIncoming,
                    ContentType = msg.ContentType,
                    State = msg.State,
                    TextContent = msg.TextContent,
                    FileName = msg.FileName,
                    LocalFilePath = msg.LocalFilePath,
                    FileSize = msg.FileSize,
                    Timestamp = msg.Timestamp
                });
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Notify($"Failed to load history: {ex.Message}");
        }
    }

    private async Task<bool> ListenIncomingMessagesAsync(
        CancellationTokenSource cts,
        Action onConnected)
    {
        bool shouldReconnect = true;

        try
        {
            await foreach (var (msg, ackAsync) in _apiService.SubscribeOnMessagesAsync(RoomItem.Id, cts.Token))
            {
                onConnected();

                if (!Guid.TryParse(msg.RoomId, out var msgRoomId))
                {
                    continue;
                }

                if (msgRoomId != RoomItem.Id)
                {
                    continue;
                }

                switch (msg.EventCase)
                {
                    case Message.EventOneofCase.TextMsg:
                        await HandleIncomingTextAsync(msg, cts.Token);
                        await ackAsync(msg.DeliveryTag);
                        break;

                    case Message.EventOneofCase.FileDescription:
                        await HandleIncomingFileDescriptionAsync(msg, cts.Token);
                        await ackAsync(msg.DeliveryTag);
                        break;

                    case Message.EventOneofCase.FileFrag:
                        bool checkpointSaved = await HandleIncomingFileFragmentAsync(msg, cts.Token);
                        if (checkpointSaved)
                        {
                            await ackAsync(msg.DeliveryTag);
                        }
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            shouldReconnect = false;
        }
        catch (RpcException ex)
        {
            Notify($"Connection with room failed: {ex.StatusCode}");
        }
        catch (Exception ex)
        {
            Notify($"Failed to receive new messages: {ex.Message}");
        }
        finally
        {
            cts.Cancel();
        }

        return shouldReconnect;
    }

    private async Task HandleIncomingTextAsync(Message msg, CancellationToken ct = default)
    {
        await FlushAllIncomeFiles(ct);

        string text = Encoding.UTF8.GetString(msg.TextMsg.Text.Span);
        Guid.TryParse(msg.Id, out var msgId);

        var entity = new LocalMessage
        {
            Id = msgId == Guid.Empty ? Guid.NewGuid() : msgId,
            RoomId = RoomItem.Id,
            IsIncoming = true,
            ContentType = MessageContentType.Text,
            State = MessageTransferState.Completed,
            TextContent = text,
            Timestamp = msg.SentAt.ToDateTime(),
        };

        await _apiService.SaveLocalMessageAsync(entity, ct);

        Dispatcher.UIThread.Post(() =>
        {
            if (!Messages.Any(m => m.Id == entity.Id))
            {
                Messages.Add(new MessageItem
                {
                    Id = entity.Id,
                    RoomId = entity.RoomId,
                    IsIncoming = entity.IsIncoming,
                    ContentType = entity.ContentType,
                    State = entity.State,
                    TextContent = text,
                    Timestamp = entity.Timestamp
                });
            }
        });
    }

    private async Task HandleIncomingFileDescriptionAsync(Message msg, CancellationToken ct)
    {
        await FlushAllIncomeFiles(ct);

        string fileId = msg.FileDescription.Meta.FileId;
        string fileName = Encoding.UTF8.GetString(msg.FileDescription.EncryptedFilename.Span);

        var fileState = await GetOrAddFileState(msg.FileDescription.Meta, msg.SentAt, ct);
        fileState.FileName = fileName;
        var contentType = MessageItem.DetectContentType(fileName);
        fileState.LastActivityUtc = DateTime.UtcNow;

        await using var db = _apiService.DbFactory().CreateDbContext();
        if (Guid.TryParse(fileId, out var fileGuid))
        {
            var localMsg = await db.Messages.Where(m => m.Id == fileGuid).FirstOrDefaultAsync(ct);

            if (localMsg is not null)
            {
                localMsg.FileName = fileName;
                localMsg.ContentType = contentType;
                localMsg.Iv = msg.Iv.ToByteArray();
                await db.SaveChangesAsync(ct);
            }
        }

        Dispatcher.UIThread.Post(() =>
        {
            fileState.UiItem.FileName = fileName;
            fileState.UiItem.ContentType = contentType;
        });

        await TryCompleteIncomingFileAsync(fileState, ct);
    }

    private async Task FlushAllIncomeFiles(CancellationToken ct = default)
    {
        foreach (var item in _incomingFiles)
        {
            item.Value.FlushToDisk();
            await SaveCheckpointAsync(item.Value, ct);
        }
    }

    private async Task<bool> HandleIncomingFileFragmentAsync(Message msg, CancellationToken ct)
    {
        var frag = msg.FileFrag;
        var meta = frag.Meta;

        if (meta.TotalFrags <= 0 || meta.FragIndex < 0 || meta.FragIndex >= meta.TotalFrags)
        {
            await FlushAllIncomeFiles(ct);
            return true;
        }

        var fileState = await GetOrAddFileState(meta, msg.SentAt, ct);

        if (fileState.HasFragment((int)meta.FragIndex))
        {
            await FlushAllIncomeFiles(ct);
            return true;
        }

        long offset = meta.FragIndex * _fragSize;

        await fileState.WriteFragmentAsync(offset, frag.Data.Memory, ct);

        var (received, shouldCheckpoint, completed) = fileState.SetFragment((int)meta.FragIndex);

        if (shouldCheckpoint)
        {
            fileState.FlushToDisk();
            await SaveCheckpointAsync(fileState, ct);
        }

        double progress = 100.0 * received / meta.TotalFrags;

        Dispatcher.UIThread.Post(() =>
        {
            fileState.UiItem.Progress = progress;
        });

        if (completed)
            await TryCompleteIncomingFileAsync(fileState, ct);

        return shouldCheckpoint;
    }

    private async Task SaveCheckpointAsync(IncomingFileState fileState, CancellationToken ct)
    {
        await using var db = _apiService.DbFactory().CreateDbContext();
        var msg = await db.Messages.Where(m => m.Id == fileState.FileId).FirstOrDefaultAsync(ct);
        if (msg is null) return;
        msg.ReceivedBitset = fileState.ReceivedBitset.ToArray();
        await db.SaveChangesAsync(ct);
    }

    private async Task<IncomingFileState> GetOrAddFileState(
        FileMeta meta, Timestamp dateTime, CancellationToken ct = default)
    {
        var fileId = Guid.Parse(meta.FileId);

        await using var db = _apiService.DbFactory().CreateDbContext();
        var msg = await db.Messages.Where(m => m.Id == fileId).FirstOrDefaultAsync(ct);

        if (msg is null)
        {
            int bitsetLen = meta.TotalFrags > 0 ? (int)((meta.TotalFrags + 7) / 8) : 0;
            msg = new LocalMessage
            {
                Id = fileId,
                RoomId = RoomItem.Id,
                IsIncoming = true,
                ContentType = MessageContentType.File,
                State = MessageTransferState.Downloading,
                FileSize = meta.TotalEncryptedSize,
                TotalFrags = meta.TotalFrags,
                ReceivedBitset = bitsetLen > 0 ? new byte[bitsetLen] : null,
                Timestamp = dateTime.ToDateTime(),
            };

            db.Messages.Add(msg);
            await db.SaveChangesAsync(ct);
        }
        else
        {
            var minTimestamp = DateTime.Compare(msg.Timestamp, dateTime.ToDateTime()) < 0 ? msg.Timestamp : dateTime.ToDateTime();
            msg.Timestamp = minTimestamp;
            await db.SaveChangesAsync(ct);
        }

        if (_incomingFiles.TryGetValue(meta.FileId, out var existing))
            return existing;

        var uiItem = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var item = Messages.FirstOrDefault(m => m.Id == fileId);
            if (item is null)
            {
                item = new MessageItem
                {
                    Id = fileId,
                    RoomId = RoomItem.Id,
                    IsIncoming = true,
                    ContentType = string.IsNullOrEmpty(msg.FileName)
                        ? MessageContentType.File
                        : MessageItem.DetectContentType(msg.FileName),
                    FileName = msg.FileName ?? "Receiving...",
                    State = MessageTransferState.Downloading,
                    FileSize = meta.TotalEncryptedSize,
                    Timestamp = msg.Timestamp,
                };
                Messages.Add(item);
            }
            return item;
        });

        return _incomingFiles.GetOrAdd(meta.FileId, _ =>
        {
            var fileState = new IncomingFileState(meta, uiItem, msg.ReceivedBitset, _apiService.GetDownloadsDirectory())
            {
                FileName = msg.FileName
            };

            if (meta.TotalFrags > 0)
            {
                uiItem.Progress = 100.0 * fileState.ReceivedFrags / meta.TotalFrags;
            }

            return fileState;
        });
    }

    private async Task TryCompleteIncomingFileAsync(
        IncomingFileState fileState, CancellationToken ct = default)
    {
        if (fileState.Meta.TotalFrags == 0 || fileState.ReceivedFrags < fileState.Meta.TotalFrags ||
            fileState.FileName is null)
        {
            return;
        }

        if (Interlocked.Exchange(ref fileState.IsFinalizing, 1) == 1)
            return;

        try
        {
            string safeName = Path.GetFileName(fileState.FileName);
            string finalPath = Path.Combine(_apiService.GetDownloadsDirectory(), $"{fileState.FileId}_{safeName}");

            fileState.Dispose();
            File.Move(fileState.TempPath, finalPath, overwrite: true);

            var contentType = MessageItem.DetectContentType(safeName);

            await using var db = await _apiService.DbFactory().CreateDbContextAsync(ct);
            var localMsg = await db.Messages
                .Where(m => m.Id == fileState.FileId)
                .FirstOrDefaultAsync(ct);

            if (localMsg is not null)
            {
                localMsg.State = MessageTransferState.Completed;
                localMsg.LocalFilePath = finalPath;
                localMsg.ReceivedBitset = null;
                await db.SaveChangesAsync(ct);
            }

            Dispatcher.UIThread.Post(() =>
            {
                fileState.UiItem.LocalFilePath = finalPath;
                fileState.UiItem.Progress = 100;
                fileState.UiItem.State = MessageTransferState.Completed;
                fileState.UiItem.Timestamp = localMsg?.Timestamp ?? DateTime.UtcNow;
            });
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => fileState.UiItem.State = MessageTransferState.Failed);
            Notify($"Failed to save file: {ex.Message}");
        }
        finally
        {
            _incomingFiles.TryRemove(fileState.Meta.FileId, out _);
        }
    }

    private async Task DeleteOldIncompleteDownloadsAsync(CancellationToken ct)
    {
        var oldTimeout = TimeSpan.FromSeconds(20);

        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            while (await timer.WaitForNextTickAsync(ct))
            {
                var now = DateTime.UtcNow;

                foreach (var item in _incomingFiles)
                {
                    var fileState = item.Value;

                    if (now - fileState.LastActivityUtc > oldTimeout)
                    {
                        if (Interlocked.Exchange(ref fileState.IsFinalizing, 1) == 1)
                            continue;

                        if (_incomingFiles.TryRemove(item.Key, out var removed))
                        {
                            await RemoveIncompleteFileAsync(removed, ct);
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Notify($"Unexpected error: {ex.Message}");
        }
    }

    private async Task RemoveIncompleteFileAsync(
        IncomingFileState fileState, CancellationToken ct = default)
    {
        fileState.Dispose();
        if (File.Exists(fileState.TempPath))
            File.Delete(fileState.TempPath);

        await using var db = await _apiService.DbFactory().CreateDbContextAsync(ct);
        var localMsg = await db.Messages.FirstOrDefaultAsync(m => m.Id == fileState.FileId, ct);

        if (localMsg is not null)
        {
            db.Messages.Remove(localMsg);
            await db.SaveChangesAsync(ct);
        }

        Dispatcher.UIThread.Post(() =>
        {
            Messages.Remove(fileState.UiItem);
        });
    }

    [RelayCommand]
    private async Task CloseRoomAsync(CancellationToken ct = default)
    {
        try
        {
            Dispose();
            await _apiService.CloseAndRemoveLocalRoomAsync(RoomItem.Id, ct);
            RoomItem.Status = LocalRoomStatus.Closed;
            _onRoomClosed(RoomItem);
        }
        catch (Exception ex)
        {
            Notify($"Failed to close room: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task SendTextAsync()
    {
        if (string.IsNullOrWhiteSpace(MessageText)) return;

        var text = MessageText.Trim();
        MessageText = string.Empty;

        var sendingCts = CancellationTokenSource.CreateLinkedTokenSource(_roomCts.Token);

        var item = new MessageItem
        {
            Id = Guid.NewGuid(),
            RoomId = RoomItem.Id,
            IsIncoming = false,
            ContentType = MessageContentType.Text,
            TextContent = text,
            State = MessageTransferState.Uploading,
            Timestamp = DateTime.UtcNow,
            ctSourse = sendingCts,
        };

        Messages.Add(item);

        try
        {
            await _apiService.SendTextMessageAsync(RoomItem.Id, item, sendingCts.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException
                                   || (ex is RpcException { StatusCode: StatusCode.Cancelled }))
        {
            try
            {
                await _apiService.DeleteLocalMessageAsync(item.Id);
            }
            catch (Exception ex2)
            {
                Notify($"Failed to remove message from local db: {ex2.Message}");
            }
        }
        catch (RpcException ex)
        {
            Messages.Remove(item);
            MessageText = text;
            Notify($"Failed to connect to the server (error {ex.StatusCode})");
        }
        catch (Exception ex)
        {
            if (item.State != MessageTransferState.Completed)
            {
                item.State = MessageTransferState.Failed;
            }
            Notify($"Error: {ex.Message}");
        }
        finally
        {
            sendingCts.Dispose();
        }
    }

    public async Task SendFileAsync(string sourceFilePath)
    {
        if (!File.Exists(sourceFilePath)) return;
        var fileInfo = new FileInfo(sourceFilePath);

        var sendingCts = CancellationTokenSource.CreateLinkedTokenSource(_roomCts.Token);

        var item = new MessageItem
        {
            Id = Guid.NewGuid(),
            RoomId = RoomItem.Id,
            IsIncoming = false,
            ContentType = MessageItem.DetectContentType(fileInfo.Name),
            FileName = fileInfo.Name,
            LocalFilePath = sourceFilePath,
            FileSize = fileInfo.Length,
            State = MessageTransferState.Uploading,
            Timestamp = DateTime.UtcNow,
            ctSourse = sendingCts,
        };

        Messages.Add(item);

        try
        {
            await _apiService.SendFileMessageAsync(RoomItem.Id, sourceFilePath, item, sendingCts.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException
                                   || (ex is RpcException { StatusCode: StatusCode.Cancelled }))
        {
            item.State = MessageTransferState.Canceled;
        }
        catch (Exception ex)
        {
            if (item.State != MessageTransferState.Completed)
            {
                item.State = MessageTransferState.Failed;
            }
            Notify($"Error: {ex.Message}");
        }
        finally
        {
            sendingCts.Dispose();
        }
    }

    [RelayCommand]
    private void CancelTransfer(MessageItem item)
    {
        item.CancelTransfer();
    }

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _roomCts.Cancel();
        _roomCts.Dispose();

        foreach (var item in _incomingFiles)
        {
            item.Value.Dispose();
        }
        _incomingFiles.Clear();
    }

    private sealed class IncomingFileState : IDisposable
    {
        public Guid FileId { get; private set; }
        public FileMeta Meta { get; set; }
        private int _receivedFrags;
        private int _sinceCheckpoint;
        public string TempPath { get; }
        public MessageItem UiItem { get; }
        public byte[] ReceivedBitset { get; set; }
        public int ReceivedFrags => _receivedFrags;
        private int CountReceivedFrags()
        {
            int count = 0;
            foreach (byte b in ReceivedBitset)
                count += BitOperations.PopCount(b);
            return count;
        }
        public string? FileName { get; set; }
        public int IsFinalizing;
        public SafeFileHandle Handle { get; }
        public DateTime LastActivityUtc { get; set; } = DateTime.UtcNow;

        public IncomingFileState(
            FileMeta meta,
            MessageItem uiItem,
            byte[] receivedBitset,
            string dirPath)
        {
            Meta = meta;
            UiItem = uiItem;

            int bitsetLen = meta.TotalFrags > 0 ? (int)((meta.TotalFrags + 7) / 8) : 0;
            ReceivedBitset = receivedBitset ?? new byte[bitsetLen];

            _receivedFrags = CountReceivedFrags();
            FileId = Guid.Parse(meta.FileId);

            TempPath = Path.Combine(dirPath, $"in_{meta.FileId}.tmp");
            Directory.CreateDirectory(Path.GetDirectoryName(TempPath)!);

            Handle = File.OpenHandle(
                TempPath,
                FileMode.OpenOrCreate,
                FileAccess.Write,
                FileShare.Read,
                FileOptions.Asynchronous | FileOptions.RandomAccess);
        }

        public ValueTask WriteFragmentAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken ct)
            => RandomAccess.WriteAsync(Handle, data, offset, ct);

        public void FlushToDisk()
        {
            RandomAccess.FlushToDisk(Handle);
            _sinceCheckpoint = 0;
        }

        public void Dispose()
            => Handle.Dispose();

        public bool HasPendingCheckpoint => _sinceCheckpoint > 0;

        public bool HasFragment(int fragIndex)
        {
            if (fragIndex < 0)
                return false;

            int byteIdx = fragIndex >> 3;
            if (byteIdx >= ReceivedBitset.Length)
                return false;

            byte mask = (byte)(1 << (fragIndex & 7));
            return (ReceivedBitset[byteIdx] & mask) != 0;
        }

        public (int Received, bool ShouldCheckpoint, bool ReadyToFinalize) SetFragment(int fragIndex)
        {
            LastActivityUtc = DateTime.UtcNow;

            if (fragIndex < 0)
                return (_receivedFrags, false, Meta.TotalFrags > 0 && _receivedFrags >= Meta.TotalFrags && FileName is not null); ;

            int byteIdx = fragIndex >> 3;
            if (byteIdx >= ReceivedBitset.Length)
                return (_receivedFrags, false, Meta.TotalFrags > 0 && _receivedFrags >= Meta.TotalFrags && FileName is not null); ;

            byte mask = (byte)(1 << (fragIndex & 7));
            if ((ReceivedBitset[byteIdx] & mask) == 0)
            {
                ReceivedBitset[byteIdx] |= mask;
                _receivedFrags++;
                _sinceCheckpoint++;
            }

            bool allFrags = Meta.TotalFrags > 0 && _receivedFrags >= Meta.TotalFrags;
            bool shouldCheckpoint = _sinceCheckpoint >= 16 || allFrags;
            return (_receivedFrags, shouldCheckpoint, allFrags && FileName is not null);
        }
    }
}