using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Messenger.Client.Entities;
using Messenger.Client.Models;
using Messenger.Client.Services;
using Messenger.Core.Cryptography.Interfaces;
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

public sealed partial class RoomViewModel : ViewModelBase, IDisposable
{
    private readonly MessengerApiService _apiService;
    private ICipher? _cipher;
    private readonly Action<string, int> _notify;
    private readonly Action<LocalRoomItem> _onRoomDisconnect;
    private readonly Action<LocalRoomItem> _onRoomClosed;
    private readonly CancellationTokenSource _roomCts = new();
    private readonly ConcurrentDictionary<string, IncomingFileState> _incomingFiles = new();
    private readonly SemaphoreSlim _incomeFilesSem = new(1, 1);
    private readonly int _fragSize = 64 * 1024;
    private int _unackedFragments;
    private const int CheckpointThreshold = 16;

    public LocalRoomItem RoomItem { get; }

    public ObservableCollection<MessageItem> Messages { get; } = new();

    [ObservableProperty]
    private string _messageText = string.Empty;

    private readonly FilePickerService _filePickerService;

    private void Notify(string message, int durationMs = 10000)
        => _notify(message, durationMs);

    public RoomViewModel(
        LocalRoomItem room,
        MessengerApiService apiService,
        FilePickerService filePickerService,
        Action<string, int> notify,
        Action<LocalRoomItem> onRoomDisconnect,
        Action<LocalRoomItem> onRoomClosed)
    {
        RoomItem = room;
        _apiService = apiService;
        _filePickerService = filePickerService;
        _notify = notify;
        _onRoomDisconnect = onRoomDisconnect;
        _onRoomClosed = onRoomClosed;

        _ = InitializeRoomAsync(room, _roomCts.Token);
    }

    private async Task InitializeRoomAsync(LocalRoomItem room, CancellationToken ct = default)
    {
        await LoadHistoryAsync(ct);

        _cipher = await _apiService.LoadCipher(room.Id, ct);
        if (_cipher is null)
        {
            Notify("Failed to load room cipher.");
            return;
        }
        await DecryptInterruptedAsync(ct);
        await RestoreIncompleteDownloadsAsync(ct);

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

            await ClearDeliveryTags(ct);
        }
    }

    private async Task ClearDeliveryTags(CancellationToken ct = default)
    {
        await _incomeFilesSem.WaitAsync(ct);
        try
        {
            foreach (var fileState in _incomingFiles.Values)
            {
                fileState.AckCallback = null;
                fileState.LastDeliveryTag = 0;
            }
            _unackedFragments = 0;
        }
        finally
        {
            _incomeFilesSem.Release();
        }
    }

    private async Task LoadHistoryAsync(CancellationToken ct = default)
    {
        try
        {
            var history = await _apiService.GetLocalMessagesAsync(RoomItem.Id, ct);
            foreach (var msg in Messages)
            {
                msg.Dispose();
            }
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
                    FileSize = msg.EncFileSize,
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

    private async Task DecryptInterruptedAsync(CancellationToken ct = default)
    {
        try
        {
            await using var db = await _apiService.DbFactory().CreateDbContextAsync(ct);

            var pendingMessages = await db.Messages
                .Where(m => m.RoomId == RoomItem.Id && m.State == MessageTransferState.Decrypting)
                .ToListAsync(ct);

            if (pendingMessages.Count == 0)
                return;

            bool hasFailedChanges = false;

            foreach (var msg in pendingMessages)
            {
                var encPath = Path.Combine(_apiService.GetDownloadsDirectory(), $"{msg.Id}.enc");
                var uiItem = Messages.FirstOrDefault(m => m.Id == msg.Id);

                if (File.Exists(encPath) && msg.FileName is not null)
                {
                    string safeName = Path.GetFileName(msg.FileName);
                    var finalPath = Path.Combine(_apiService.GetDownloadsDirectory(), $"{msg.Id}_{safeName}");

                    var itemCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    uiItem?.CtSourse = itemCts;

                    _ = ResumeDecryptSingleFileAsync(
                        msg.Id, msg.Iv, safeName, encPath, finalPath, msg.OrigFileSize, uiItem, itemCts, ct);
                }
                else
                {
                    msg.State = MessageTransferState.Failed;
                    hasFailedChanges = true;
                    if (uiItem is not null)
                    {
                        Dispatcher.UIThread.Post(() => uiItem.State = MessageTransferState.Failed);
                    }
                }
            }

            if (hasFailedChanges)
            {
                await db.SaveChangesAsync(ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Notify($"Failed to resume decryption: {ex.Message}");
        }
    }

    private async Task ResumeDecryptSingleFileAsync(Guid messageId, byte[]? iv, string safeName,
        string encPath, string finalPath, long? originalSize, MessageItem? uiItem,
        CancellationTokenSource itemCts, CancellationToken roomCt = default)
    {
        try
        {
            using var cipherCopy = _cipher?.Clone() ?? throw new OperationCanceledException(itemCts.Token);
            await _apiService.DecryptFileAsync(
                RoomItem.Id, cipherCopy, RoomItem.CryptMode, RoomItem.PaddingMode,
                iv, encPath, finalPath, uiItem?.GetProgress(), originalSize, itemCts.Token);

            await using var db = await _apiService.DbFactory().CreateDbContextAsync(CancellationToken.None);
            await db.Messages
                .Where(m => m.Id == messageId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.LocalFilePath, finalPath)
                    .SetProperty(m => m.State, MessageTransferState.Completed),
                    CancellationToken.None);

            if (uiItem is not null)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    uiItem.LocalFilePath = finalPath;
                    uiItem.ContentType = MessageItem.DetectContentType(safeName);
                    uiItem.State = MessageTransferState.Completed;
                });
            }
        }
        catch (OperationCanceledException)
        {
            if (!roomCt.IsCancellationRequested)
            {
                await CleanupCanceledDecryptionAsync(messageId, encPath, uiItem);
            }
        }
        catch (Exception ex)
        {
            try
            {
                await using var db = await _apiService.DbFactory().CreateDbContextAsync(CancellationToken.None);
                await db.Messages
                    .Where(m => m.Id == messageId)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(m => m.State, MessageTransferState.Failed),
                        CancellationToken.None);
            }
            catch { }

            if (uiItem is not null)
            {
                Dispatcher.UIThread.Post(() => uiItem.State = MessageTransferState.Failed);
            }
            Notify($"Failed to decrypt file: {ex.Message}");
        }
        finally
        {
            uiItem?.CtSourse = null;
            itemCts.Dispose();
        }
    }

    private async Task RestoreIncompleteDownloadsAsync(CancellationToken ct = default)
    {
        try
        {
            await using var db = await _apiService.DbFactory().CreateDbContextAsync(ct);

            var downloadingMessages = await db.Messages
                .Where(m => m.RoomId == RoomItem.Id && m.State == MessageTransferState.Downloading)
                .ToListAsync(ct);

            if (downloadingMessages.Count == 0)
                return;

            var downloadsDir = _apiService.GetDownloadsDirectory();

            foreach (var msg in downloadingMessages)
            {
                var uiItem = Messages.FirstOrDefault(m => m.Id == msg.Id);
                if (uiItem is null)
                    continue;

                var meta = new FileMeta
                {
                    FileId = msg.Id.ToString(),
                    TotalFrags = msg.TotalFrags,
                    TotalEncryptedSize = msg.EncFileSize
                };

                var fileState = new IncomingFileState(meta, uiItem, msg.ReceivedBitset, downloadsDir)
                {
                    FileName = msg.FileName,
                    LastActivityUtc = DateTime.UtcNow
                };

                if (meta.TotalFrags > 0)
                {
                    uiItem.Progress = 100.0 * fileState.ReceivedFrags / meta.TotalFrags;
                }

                var itemCts = new CancellationTokenSource();
                uiItem.CtSourse = itemCts;
                itemCts.Token.Register(() => _ = CancelIncomingFileAsync(msg.Id, uiItem));

                _incomingFiles.TryAdd(meta.FileId, fileState);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Notify($"Failed to restore incomplete downloads: {ex.Message}");
        }
    }

    private async Task<bool> ListenIncomingMessagesAsync(
        CancellationTokenSource cts,
        Action onConnected)
    {
        bool shouldReconnect = true;

        try
        {
            await foreach (var (msg, ackAsync) in _apiService.SubscribeOnMessagesAsync(RoomItem.Id, ClearDeliveryTags, cts.Token))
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
                        await HandleIncomingFileDescriptionAsync(msg, ackAsync, cts.Token);
                        break;

                    case Message.EventOneofCase.FileFrag:
                        await HandleIncomingFileFragmentAsync(msg, ackAsync, cts.Token);
                        break;

                    case Message.EventOneofCase.FileCancel:
                        await HandleIncomingFileCancelAsync(msg, ackAsync, cts.Token);
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or RpcException { StatusCode: StatusCode.Cancelled })
        {
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.FailedPrecondition)
        {
            shouldReconnect = false;
            await _apiService.MarkRoomClosedAsync(RoomItem.Id, clearKey: false, cts.Token);
            Dispatcher.UIThread.Post(() =>
            {
                RoomItem.Status = LocalRoomStatus.Closed;
            });
        }
        catch (RpcException)
        {
        }
        catch (Exception)
        {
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

        using var cipherCopy = _cipher?.Clone() ?? throw new OperationCanceledException(ct);

        var textBytes = _apiService.DecryptTextMessage(RoomItem.Id, cipherCopy, RoomItem.CryptMode, RoomItem.PaddingMode,
            msg.Iv.ToByteArray(), msg.TextMsg.Text.ToByteArray(), msg.TextMsg.OriginalSize);
        string text = Encoding.UTF8.GetString(textBytes);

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

    private async Task HandleIncomingFileDescriptionAsync(Message msg, Func<ulong, Task> ack, CancellationToken ct)
    {
        string fileId = msg.FileDescription.Meta.FileId;

        using var cipherCopy = _cipher?.Clone() ?? throw new OperationCanceledException(ct);
        var nameBytes = _apiService.DecryptFileName(RoomItem.Id, cipherCopy, RoomItem.CryptMode, RoomItem.PaddingMode,
            msg.FileDescription.Iv.ToByteArray(), msg.FileDescription.EncryptedFilename.ToByteArray(),
            msg.FileDescription.OriginalFilenameSize, ct);

        string fileName = Encoding.UTF8.GetString(nameBytes);

        var fileState = await GetOrAddFileState(msg.FileDescription.Meta, msg.SentAt, ct);
        if (fileState is null)
        {
            await FlushAllIncomeFiles(ct);
            await ack(msg.DeliveryTag);
            return;
        }
        fileState.AckCallback = ack;
        fileState.LastDeliveryTag = msg.DeliveryTag;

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
                if (msg.FileDescription.Meta.OriginalSize >= 0)
                    localMsg.OrigFileSize = msg.FileDescription.Meta.OriginalSize;
                await db.SaveChangesAsync(ct);
            }
        }

        await FlushAllIncomeFiles(ct);

        Dispatcher.UIThread.Post(() =>
        {
            fileState.UiItem.FileName = fileName;
            fileState.UiItem.ContentType = contentType;
        });

        await TryCompleteIncomingFileAsync(fileState, ct);
    }

    private async Task FlushAllIncomeFiles(CancellationToken ct = default)
    {
        await _incomeFilesSem.WaitAsync(ct);
        try
        {
            foreach (var item in _incomingFiles)
            {
                await item.Value.FlushToDiskAsync(ct);
                await SaveCheckpointAsync(item.Value, ct);
            }

            var maxState = _incomingFiles.Values
                .Where(f => f.AckCallback is not null && f.LastDeliveryTag > 0)
                .MaxBy(f => f.LastDeliveryTag);

            if (maxState is not null)
            {
                ulong tagToAck = maxState.LastDeliveryTag;
                foreach (var item in _incomingFiles.Values)
                {
                    item.LastDeliveryTag = 0;
                }
                await maxState.AckCallback!(tagToAck);
                _unackedFragments = 0;
            }
            else
            {
                _unackedFragments = 0;
            }
        }
        finally
        {
            _incomeFilesSem.Release();
        }
    }

    private async Task HandleIncomingFileFragmentAsync(Message msg, Func<ulong, Task> ack, CancellationToken ct)
    {
        var frag = msg.FileFrag;
        var meta = frag.Meta;

        if (meta.TotalFrags <= 0 || meta.FragIndex < 0 || meta.FragIndex >= meta.TotalFrags)
        {
            await FlushAllIncomeFiles(ct);
            await ack(msg.DeliveryTag);
            return;
        }

        var fileState = await GetOrAddFileState(meta, msg.SentAt, ct);
        if (fileState is null)
        {
            await FlushAllIncomeFiles(ct);
            await ack(msg.DeliveryTag);
            return;
        }
        fileState.AckCallback = ack;
        fileState.LastDeliveryTag = msg.DeliveryTag;

        if (fileState.HasFragment((int)meta.FragIndex))
        {
            await FlushAllIncomeFiles(ct);
            return;
        }

        long offset = meta.FragIndex * _fragSize;

        await fileState.WriteFragmentAsync(offset, frag.Data.Memory, ct);

        var (received, isNewFragment, completed) = fileState.SetFragment((int)meta.FragIndex);

        if (isNewFragment)
        {
            _unackedFragments++;
        }

        if (_unackedFragments >= CheckpointThreshold || completed)
        {
            await FlushAllIncomeFiles(ct);
        }

        double progress = 100.0 * received / meta.TotalFrags;

        Dispatcher.UIThread.Post(() =>
        {
            fileState.UiItem.Progress = progress;
        });

        if (completed)
            await TryCompleteIncomingFileAsync(fileState, ct);
    }

    private async Task HandleIncomingFileCancelAsync(Message msg, Func<ulong, Task> ack, CancellationToken ct)
    {
        string fileIdStr = msg.FileCancel.FileId;

        if (_incomingFiles.TryRemove(fileIdStr, out var fileState))
        {
            if (Interlocked.Exchange(ref fileState.IsFinalizing, 1) == 0)
            {
                await RemoveIncompleteFileAsync(fileState, ct);
            }
        }
        else if (Guid.TryParse(fileIdStr, out var fileGuid))
        {
            var tempPath = Path.Combine(_apiService.GetDownloadsDirectory(), $"{fileIdStr}.enc.tmp");
            if (File.Exists(tempPath))
                File.Delete(tempPath);

            await using var db = await _apiService.DbFactory().CreateDbContextAsync(ct);
            await db.Messages
                .Where(m => m.Id == fileGuid && m.State == MessageTransferState.Downloading)
                .ExecuteDeleteAsync(ct);

            Dispatcher.UIThread.Post(() =>
            {
                var uiItem = Messages.FirstOrDefault(m => m.Id == fileGuid);
                RemoveMessage(uiItem);
            });
        }

        await FlushAllIncomeFiles(ct);
        await ack(msg.DeliveryTag);
    }

    private void RemoveMessage(MessageItem? item)
    {
        if (item is null) return;
        Messages.Remove(item);
        item.Dispose();
    }

    private async Task SaveCheckpointAsync(IncomingFileState fileState, CancellationToken ct)
    {
        await using var db = _apiService.DbFactory().CreateDbContext();
        var msg = await db.Messages.Where(m => m.Id == fileState.FileId).FirstOrDefaultAsync(ct);
        if (msg is null) return;
        msg.ReceivedBitset = fileState.ReceivedBitset.ToArray();
        await db.SaveChangesAsync(ct);
    }

    private async Task<IncomingFileState?> GetOrAddFileState(
        FileMeta meta, Timestamp dateTime, CancellationToken ct = default)
    {
        var fileId = Guid.Parse(meta.FileId);

        await using var db = _apiService.DbFactory().CreateDbContext();
        var msg = await db.Messages.Where(m => m.Id == fileId).FirstOrDefaultAsync(ct);

        if (msg is not null && msg.State is not MessageTransferState.Downloading)
        {
            return null;
        }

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
                EncFileSize = meta.TotalEncryptedSize,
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
                var itemCts = new CancellationTokenSource();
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
                    CtSourse = itemCts,
                };
                itemCts.Token.Register(() => _ = CancelIncomingFileAsync(fileId, item));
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

        string? encPath = null;
        LocalMessage? localMsg = null;

        fileState.UiItem.CtSourse?.Dispose();
        fileState.UiItem.CtSourse = null;

        using var decryptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        fileState.UiItem.CtSourse = decryptCts;

        try
        {
            fileState.Dispose();

            encPath = Path.Combine(_apiService.GetDownloadsDirectory(), $"{fileState.FileId}.enc");
            File.Move(fileState.TempPath, encPath, overwrite: true);

            await using var db = await _apiService.DbFactory().CreateDbContextAsync(ct);
            localMsg = await db.Messages
                .Where(m => m.Id == fileState.FileId)
                .FirstOrDefaultAsync(ct) ?? throw new InvalidOperationException();

            localMsg.State = MessageTransferState.Decrypting;
            localMsg.ReceivedBitset = null;
            await db.SaveChangesAsync(CancellationToken.None);

            Dispatcher.UIThread.Post(() =>
            {
                fileState.UiItem.Progress = 0;
                fileState.UiItem.State = MessageTransferState.Decrypting;
                fileState.UiItem.Timestamp = localMsg?.Timestamp ?? DateTime.UtcNow;
            });

            string safeName = Path.GetFileName(fileState.FileName);
            var finalPath = Path.Combine(_apiService.GetDownloadsDirectory(), $"{fileState.FileId}_{safeName}");

            using var cipherCopy = _cipher?.Clone() ?? throw new OperationCanceledException(ct);

            await _apiService.DecryptFileAsync(RoomItem.Id, cipherCopy, RoomItem.CryptMode, RoomItem.PaddingMode,
                localMsg.Iv, encPath, finalPath, fileState.UiItem.GetProgress(), localMsg.OrigFileSize, decryptCts.Token);

            localMsg.LocalFilePath = finalPath;
            localMsg.State = MessageTransferState.Completed;
            await db.SaveChangesAsync(CancellationToken.None);

            Dispatcher.UIThread.Post(() =>
            {
                fileState.UiItem.State = MessageTransferState.Completed;
                fileState.UiItem.LocalFilePath = finalPath;
                fileState.UiItem.ContentType = MessageItem.DetectContentType(safeName);
            });
        }
        catch (OperationCanceledException)
        {
            if (!ct.IsCancellationRequested)
            {
                await CleanupCanceledDecryptionAsync(fileState.FileId, encPath, fileState.UiItem);
            }
        }
        catch (Exception ex)
        {
            if (encPath is not null && File.Exists(encPath))
            {
                File.Delete(encPath);
            }
            if (localMsg is not null)
            {
                try
                {
                    await using var db = await _apiService.DbFactory()
                        .CreateDbContextAsync(CancellationToken.None);
                    await db.Messages
                        .Where(m => m.Id == fileState.FileId)
                        .ExecuteUpdateAsync(s => s.SetProperty(m => m.State, MessageTransferState.Failed),
                                            CancellationToken.None);
                }
                catch { }
            }
            Dispatcher.UIThread.Post(() => fileState.UiItem.State = MessageTransferState.Failed);
            Notify($"Failed to save file: {ex.Message}");
        }
        finally
        {
            fileState.UiItem.CtSourse = null;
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

                        await FlushAllIncomeFiles(ct);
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
            RemoveMessage(fileState.UiItem);
        });
    }

    [RelayCommand]
    private Task DisconnectRoomAsync(CancellationToken ct = default)
    {
        try
        {
            _onRoomDisconnect(RoomItem);
            Dispose();
        }
        catch (Exception ex)
        {
            Notify($"Failed to disconnect room: {ex.Message}");
        }
        return Task.CompletedTask;
    }

    [RelayCommand]
    private async Task CloseRoomAsync(CancellationToken ct = default)
    {
        try
        {
            Dispose();
            await _apiService.CloseAndRemoveLocalRoomAsync(RoomItem.Id, CancellationToken.None);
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
            CtSourse = sendingCts,
        };

        Messages.Add(item);

        try
        {
            using var cipherCopy = _cipher?.Clone() ?? throw new OperationCanceledException(sendingCts.Token);
            await _apiService.SendTextMessageAsync(RoomItem.Id, cipherCopy, RoomItem.CryptMode, RoomItem.PaddingMode, item, sendingCts.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException
                                   || (ex is RpcException { StatusCode: StatusCode.Cancelled }))
        {
            Notify("Message sending was cancelled.");
            try
            {
                await _apiService.DeleteLocalTextMessageAsync(item.Id);
            }
            catch
            {
            }
        }
        catch (RpcException ex)
        {
            RemoveMessage(item);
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
            CtSourse = sendingCts,
        };

        Messages.Add(item);

        try
        {
            using var cipherCopy = _cipher?.Clone() ?? throw new OperationCanceledException(sendingCts.Token);
            await _apiService.SendFileMessageAsync(RoomItem.Id, cipherCopy, RoomItem.CryptMode,
                RoomItem.PaddingMode, sourceFilePath, item, sendingCts.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException
                                   || (ex is RpcException { StatusCode: StatusCode.Cancelled }))
        {
            Notify("File sending was cancelled.");
            RemoveMessage(item);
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

    private async Task CancelIncomingFileAsync(Guid fileId, MessageItem uiItem)
    {
        if (_incomingFiles.TryRemove(fileId.ToString(), out var state))
        {
            Interlocked.Exchange(ref state.IsFinalizing, 1);
            state.Dispose();
        }

        var downloadsDir = _apiService.GetDownloadsDirectory();
        var pathsToDelete = new[]
        {
            Path.Combine(downloadsDir, $"{fileId}.enc.tmp"),
            Path.Combine(downloadsDir, $"{fileId}.enc")
        };

        foreach (var p in pathsToDelete)
        {
            if (File.Exists(p))
            {
                try
                {
                    File.Delete(p);
                }
                catch { }
            }
        }

        await using var db = await _apiService.DbFactory().CreateDbContextAsync(CancellationToken.None);
        await db.Messages
            .Where(m => m.Id == fileId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.State, MessageTransferState.Canceled)
                .SetProperty(m => m.ReceivedBitset, (byte[]?)null),
                CancellationToken.None);

        Dispatcher.UIThread.Post(() => uiItem.State = MessageTransferState.Canceled);
    }

    private async Task CleanupCanceledDecryptionAsync(Guid fileId, string? encPath, MessageItem? uiItem)
    {
        var path = encPath ?? Path.Combine(_apiService.GetDownloadsDirectory(), $"{fileId}.enc");
        if (File.Exists(path))
        {
            try
            {
                File.Delete(path);
            }
            catch { }
        }

        await using var db = await _apiService.DbFactory().CreateDbContextAsync(CancellationToken.None);
        await db.Messages
            .Where(m => m.Id == fileId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.State, MessageTransferState.Canceled)
                .SetProperty(m => m.ReceivedBitset, (byte[]?)null),
                CancellationToken.None);

        if (uiItem is not null)
        {
            Dispatcher.UIThread.Post(() => uiItem.State = MessageTransferState.Canceled);
        }
    }

    [RelayCommand]
    private async Task AttachFileAsync()
    {
        try
        {
            var path = await _filePickerService.OpenFileAsync();
            if (string.IsNullOrEmpty(path)) return;

            _ = SendFileAsync(path);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Notify($"Failed to attach and send file: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task SaveFileAsync(MessageItem item)
    {
        try
        {
            if (string.IsNullOrEmpty(item.LocalFilePath)) return;

            await using var destStream = await _filePickerService.SaveFileAsync(item.FileName);
            if (destStream is null) return;

            await using var sourceStream = File.OpenRead(item.LocalFilePath);
            await sourceStream.CopyToAsync(destStream, _roomCts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Notify($"Failed to save file: {ex.Message}");
        }
    }

    private int _disposed;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
            return;

        _roomCts.Cancel();

        foreach (var item in _incomingFiles)
        {
            item.Value.Dispose();
        }
        _incomingFiles.Clear();

        foreach (var msg in Messages)
        {
            msg.Dispose();
        }
        Messages.Clear();

        _roomCts.Dispose();
        _cipher?.Dispose();
        _cipher = null;
    }

    private sealed class IncomingFileState : IDisposable
    {
        private readonly SemaphoreSlim _ioLock = new(1, 1);
        private SafeFileHandle _handle { get; }
        public Guid FileId { get; private set; }
        public FileMeta Meta { get; set; }
        private int _receivedFrags;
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
        public DateTime LastActivityUtc { get; set; } = DateTime.UtcNow;
        public Func<ulong, Task>? AckCallback { get; set; }
        public ulong LastDeliveryTag { get; set; }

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

            TempPath = Path.Combine(dirPath, $"{meta.FileId}.enc.tmp");
            Directory.CreateDirectory(Path.GetDirectoryName(TempPath)!);

            _handle = File.OpenHandle(
                TempPath,
                FileMode.OpenOrCreate,
                FileAccess.Write,
                FileShare.Read,
                FileOptions.Asynchronous | FileOptions.RandomAccess);
        }

        public async Task WriteFragmentAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            if (IsDisposed) return;
            await _ioLock.WaitAsync(ct);
            try
            {
                if (IsDisposed) return;
                await RandomAccess.WriteAsync(_handle, data, offset, ct);
            }
            finally
            {
                _ioLock.Release();
            }
        }

        public async Task FlushToDiskAsync(CancellationToken ct = default)
        {
            if (IsDisposed) return;
            await _ioLock.WaitAsync(ct);
            try
            {
                if (IsDisposed) return;
                RandomAccess.FlushToDisk(_handle);
            }
            finally
            {
                _ioLock.Release();
            }
        }

        private int _disposed;

        private bool IsDisposed => Volatile.Read(ref _disposed) == 1;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
                return;

            _handle.Dispose();
        }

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

        public (int Received, bool IsNewFragment, bool ReadyToFinalize) SetFragment(int fragIndex)
        {
            LastActivityUtc = DateTime.UtcNow;

            bool allFragsBefore = Meta.TotalFrags > 0 && _receivedFrags >= Meta.TotalFrags;

            if (fragIndex < 0)
                return (_receivedFrags, false, allFragsBefore && FileName is not null); ;

            int byteIdx = fragIndex >> 3;
            if (byteIdx >= ReceivedBitset.Length)
                return (_receivedFrags, false, allFragsBefore && FileName is not null); ;

            bool isNew = false;
            byte mask = (byte)(1 << (fragIndex & 7));
            if ((ReceivedBitset[byteIdx] & mask) == 0)
            {
                ReceivedBitset[byteIdx] |= mask;
                _receivedFrags++;
                isNew = true;
            }

            bool allFrags = Meta.TotalFrags > 0 && _receivedFrags >= Meta.TotalFrags;
            return (_receivedFrags, isNew, allFrags && FileName is not null);
        }
    }
}