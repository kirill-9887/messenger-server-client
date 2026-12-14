using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Messenger.Client.Entities;
using Messenger.Client.Models;
using Messenger.Core.Cryptography.Enums;
using Messenger.ServiceContracts;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Messenger.Client.Services;

public class MessengerApiService : IDisposable
{
    private readonly GrpcChannel _channel;
    private readonly MessengerService.MessengerServiceClient _client;
    private readonly UserDatabaseManager _dbFactory;

    public UserDatabaseManager DbFactory()
    {
        return _dbFactory;
    }

    public string? AccessToken { get; private set; }
    public string? RefreshToken { get; private set; }

    public MessengerApiService(UserDatabaseManager dbFactory, string serverUrl)
    {
        _dbFactory = dbFactory;
        _channel = GrpcChannel.ForAddress(serverUrl);
        _client = new MessengerService.MessengerServiceClient(_channel);
    }

    public async Task<SendStatus> RegisterAsync(string login, string password, CancellationToken ct = default)
    {
        var request = new AuthRequest { Login = login, Password = password };
        return await _client.RegisterAsync(request, cancellationToken: ct);
    }

    public async Task<AuthResponse> LoginAsync(string login, string password, CancellationToken ct = default)
    {
        var request = new AuthRequest { Login = login, Password = password };
        var response = await _client.LoginAsync(request, cancellationToken: ct);

        if (response.Success)
        {
            AccessToken = response.AccessToken;
            RefreshToken = response.RefreshToken;

            _dbFactory.InitializeForUser(login, _appDir);
        }

        return response;
    }

    public async Task<AuthResponse> RefreshAsync(CancellationToken ct = default)
    {
        var request = new Auth { Token = RefreshToken };
        var response = await _client.RefreshAsync(request, cancellationToken: ct);

        if (response.Success)
        {
            AccessToken = response.AccessToken;
            if (!string.IsNullOrEmpty(response.RefreshToken))
            {
                RefreshToken = response.RefreshToken;
            }
        }
        else
        {
            ClearTokens();
        }

        return response;
    }

    public async Task LogoutAsync(CancellationToken ct = default)
    {
        try
        {
            if (!string.IsNullOrEmpty(RefreshToken))
            {
                var request = new Auth { Token = RefreshToken };
                await _client.LogoutAsync(request, cancellationToken: ct);
            }
        }
        finally
        {
            ClearTokens();
            _dbFactory.Reset();
        }
    }

    public Auth GetAuthHeader() => new() { Token = AccessToken ?? string.Empty };

    private void ClearTokens()
    {
        AccessToken = null;
        RefreshToken = null;
    }

    public async Task<SendStatus> SendContactRequestAsync(string login, CancellationToken ct = default)
    {
        return await ExecuteWithRefreshAsync(async () =>
        {
            var request = new OutcomeContactRequest { Auth = GetAuthHeader(), Login = login };
            return await _client.SendContactRequestAsync(request, cancellationToken: ct);
        }, ct);
    }

    public async Task<SendStatus> SendContactAcceptAsync(string login, bool accept, CancellationToken ct = default)
    {
        return await ExecuteWithRefreshAsync(async () =>
        {
            var request = new OutcomeContactAccept { Auth = GetAuthHeader(), Login = login, Accept = accept };
            return await _client.SendContactAcceptAsync(request, cancellationToken: ct);
        }, ct);
    }

    public async Task<Contacts> GetContactsAsync(CancellationToken ct = default)
    {
        return await ExecuteWithRefreshAsync(async () =>
        {
            var request = GetAuthHeader();
            return await _client.GetContactsAsync(request, cancellationToken: ct);
        }, ct);
    }

    public async Task<SendStatus> SendContactDeleteAsync(string login, CancellationToken ct = default)
    {
        return await ExecuteWithRefreshAsync(async () =>
        {
            var request = new ContactDelete { Auth = GetAuthHeader(), Login = login };
            return await _client.SendContactDeleteAsync(request, cancellationToken: ct);
        }, ct);
    }

    public async IAsyncEnumerable<ContactEvent> SubscribeOnContactEventsAsync(
    [EnumeratorCancellation] CancellationToken ct = default)
    {
        while (!ct.IsCancellationRequested)
        {
            var request = GetAuthHeader();
            using var call = _client.SubscribeOnContactEvents(request, cancellationToken: ct);
            var stream = call.ResponseStream;

            while (true)
            {
                ContactEvent currentEvent;
                try
                {
                    if (!await stream.MoveNext(ct))
                    {
                        yield break;
                    }
                    currentEvent = stream.Current;
                }
                catch (RpcException ex) when (ex.StatusCode == StatusCode.Unauthenticated)
                {
                    var refreshResult = await RefreshAsync(ct);
                    if (!refreshResult.Success)
                    {
                        throw;
                    }
                    break;
                }
                yield return currentEvent;
            }
        }
    }

    public async Task<LocalRoom> SendNewRoomRequestAsync(
        string login,
        CipherAlgorithm cipherAlgo,
        CryptMode cipherMode,
        PaddingMode paddingMode,
        CancellationToken ct = default)
    {
        var p = DiffieHellman.GenerateSafePrime(128);
        var g = DiffieHellman.FindPrimitiveRoot(p);
        var dh = new DiffieHellman(p, g);

        var response = await ExecuteWithRefreshAsync(async () =>
        {
            var request = new NewRoomOutgoingRequest
            {
                Auth = GetAuthHeader(),
                Login = login,
                CipherAlgo = (CipherAlgorithmEnum)cipherAlgo,
                CipherMode = (CipherModeEnum)cipherMode,
                PaddingMode = (PaddingModeEnum)paddingMode,
                DhParams = new DhParams
                {
                    P = p.ToString(),
                    G = g.ToString(),
                    PublicKey = dh.PublicKey.ToString()
                }
            };
            return await _client.SendNewRoomRequestAsync(request, cancellationToken: ct);
        }, ct);

        if (!Guid.TryParse(response.RoomId, out var roomId))
        {
            throw new Exception(message: "Failed to initialize room.");
        }

        var localRoom = new LocalRoom
        {
            Id = Guid.Parse(response.RoomId),
            Login = login,
            CipherAlgorithm = cipherAlgo,
            CryptMode = cipherMode,
            PaddingMode = paddingMode,
            Status = LocalRoomStatus.Pending,
            IsConnected = true,
            PrivateKey = dh.PrivateKey.ToString(),
            DhP = p.ToString(),
            DhG = g.ToString(),
        };

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.Rooms.Add(localRoom);
        await db.SaveChangesAsync(ct);

        return localRoom;
    }

    public async Task<SendStatus> SendRoomAcceptRequestAsync(IncomeNewRoomRequest incomeRequest, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var room = new LocalRoom
        {
            Id = Guid.Parse(incomeRequest.RoomId),
            Login = incomeRequest.Login,
            CipherAlgorithm = (CipherAlgorithm)incomeRequest.CipherAlgo,
            CryptMode = (CryptMode)incomeRequest.CipherMode,
            PaddingMode = (PaddingMode)incomeRequest.PaddingMode,
            DhP = incomeRequest.DhParams.P,
            DhG = incomeRequest.DhParams.G,
            OtherPublicKey = incomeRequest.DhParams.PublicKey,
            Status = LocalRoomStatus.Ready,
        };

        var dh = new DiffieHellman(BigInteger.Parse(room.DhP), BigInteger.Parse(room.DhG));

        var request = new AcceptRoomRequest
        {
            Auth = GetAuthHeader(),
            RoomId = room.Id.ToString(),
            PublicKey = dh.PublicKey.ToString(),
        };

        var response = await ExecuteWithRefreshAsync(async () =>
        {
            return await _client.SendRoomAcceptAsync(request, cancellationToken: ct);
        }, ct);

        if (!response.Success)
        {
            return response;
        }

        dh.ComputeSharedSecret(BigInteger.Parse(room.OtherPublicKey));
        var symmetricKey = dh.DeriveSymmetricKey(16);

        room.CompleteHandshake(symmetricKey);

        db.Rooms.Add(room);

        await db.SaveChangesAsync(ct);

        return response;
    }

    public async Task<bool> HandleRoomAcceptAsync(IncomeNewRoomAccept request, CancellationToken ct = default)
    {
        var roomId = Guid.Parse(request.RoomId);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var room = await db.Rooms
            .Where(r => r.Id == roomId)
            .FirstOrDefaultAsync(ct);

        if (room is null)
        {
            return false;
        }

        var dh = new DiffieHellman(BigInteger.Parse(room.DhP), BigInteger.Parse(room.DhG), BigInteger.Parse(room.PrivateKey));
        dh.ComputeSharedSecret(BigInteger.Parse(request.PublicKey));
        var symmetricKey = dh.DeriveSymmetricKey(16);

        room.CompleteHandshake(symmetricKey);

        await db.SaveChangesAsync(ct);

        return true;
    }

    public async Task GetAcceptedRoomsAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var pendingRooms = await db.Rooms
            .Where(r => r.Status == LocalRoomStatus.Pending)
            .ToListAsync(ct);

        var request = new GetAcceptedRoomsRequest
        {
            Auth = GetAuthHeader(),
        };
        request.RoomsId.AddRange(pendingRooms.Select(r => r.Id.ToString()));

        var response = await ExecuteWithRefreshAsync(async () =>
        {
            return await _client.GetAcceptedRoomsAsync(request, cancellationToken: ct);
        }, ct);

        foreach (var item in response.Data)
        {
            if (item.Accepted)
            {
                await HandleRoomAcceptAsync(new IncomeNewRoomAccept { RoomId = item.Id, PublicKey = item.PublicKey }, ct);
            }
        }
    }

    public async Task<List<LocalRoom>> GetLocalRoomsAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var rooms = await db.Rooms.ToListAsync(ct);

        return rooms;
    }

    private async Task<T> ExecuteWithRefreshAsync<T>(Func<Task<T>> action, CancellationToken ct = default)
    {
        try
        {
            return await action();
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Unauthenticated)
        {
            var refreshResult = await RefreshAsync(ct);
            if (!refreshResult.Success)
            {
                throw;
            }
            return await action();
        }
    }

    public async Task<SendStatus> SendMessageAsync(Message message, CancellationToken ct = default)
    {
        return await ExecuteWithRefreshAsync(async () =>
        {
            var request = new MessageRequest
            {
                Auth = GetAuthHeader(),
                Msg = message
            };
            return await _client.SendMessageAsync(request, cancellationToken: ct);
        }, ct);
    }

    public async IAsyncEnumerable<(Message Msg, Func<ulong, Task> AckAsync)> SubscribeOnMessagesAsync(
        Guid roomId,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        while (!ct.IsCancellationRequested)
        {
            using var call = _client.SubscribeOnMessages(cancellationToken: ct);
            using var writeLock = new SemaphoreSlim(1, 1);

            await call.RequestStream.WriteAsync(new SubscribeRoomClientMessage
            {
                Init = new SubscribeRoomRequest
                {
                    Auth = GetAuthHeader(),
                    RoomId = roomId.ToString(),
                }
            }, ct);

            async Task AckAsync(ulong deliveryTag)
            {
                await writeLock.WaitAsync(ct);
                try
                {
                    await call.RequestStream.WriteAsync(new SubscribeRoomClientMessage
                    {
                        Ack = new AckMessages { UpToDeliveryTag = deliveryTag }
                    }, ct);
                }
                finally
                {
                    writeLock.Release();
                }
            }

            var stream = call.ResponseStream;

            while (true)
            {
                Message currentMessage;
                try
                {
                    if (!await stream.MoveNext(ct))
                    {
                        yield break;
                    }
                    currentMessage = stream.Current;
                }
                catch (RpcException ex) when (ex.StatusCode == StatusCode.Unauthenticated)
                {
                    var refreshResult = await RefreshAsync(ct);
                    if (!refreshResult.Success)
                    {
                        throw;
                    }
                    break;
                }

                yield return (currentMessage, AckAsync);
            }
        }
    }

    public async Task<SendStatus> CloseRoomOnServerAsync(Guid roomId, CancellationToken ct = default)
    {
        return await ExecuteWithRefreshAsync(async () =>
        {
            var request = new RoomActionRequest
            {
                Auth = GetAuthHeader(),
                RoomId = roomId.ToString()
            };
            return await _client.CloseRoomAsync(request, cancellationToken: ct);
        }, ct);
    }

    private readonly string _appDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MessengerClient");

    private string UserDir
    {
        get
        {
            var login = DbFactory().Login ?? throw new InvalidOperationException("Required login for get user directory.");
            return Path.Combine(_appDir, login);
        }
    }

    private string DownloadsDir => Path.Combine(UserDir, "Files");

    public string GetDownloadsDirectory()
    {
        var downloadsDir = DownloadsDir;
        Directory.CreateDirectory(downloadsDir);
        return downloadsDir;
    }

    public async Task<List<LocalMessage>> GetLocalMessagesAsync(Guid roomId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.Messages
            .Where(m => m.RoomId == roomId)
            .OrderBy(m => m.Timestamp)
            .ToListAsync(ct);
    }

    public async Task SaveLocalMessageAsync(LocalMessage message, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        if (await db.Messages.AnyAsync(m => m.Id == message.Id, ct))
            return;

        db.Messages.Add(message);
        await db.SaveChangesAsync(ct);
    }

    public async Task CloseAndRemoveLocalRoomAsync(Guid roomId, CancellationToken ct = default)
    {
        await CloseRoomOnServerAsync(roomId, ct);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var room = await db.Rooms.FirstOrDefaultAsync(r => r.Id == roomId, ct);
        if (room is not null)
        {
            room.CloseRoom();
            db.Rooms.Remove(room);
            await db.SaveChangesAsync(ct);
        }
    }

    public async Task SendTextMessageAsync(Guid roomId, MessageItem item, CancellationToken ct)
    {
        item.State = MessageTransferState.Uploading;
        item.Progress = 50;

        byte[] textBytes = Encoding.UTF8.GetBytes(item.TextContent ?? string.Empty);

        var msg = new Message
        {
            RoomId = roomId.ToString(),
            Iv = ByteString.Empty,
            TextMsg = new TextMessage
            {
                Text = ByteString.CopyFrom(textBytes)
            }
        };

        var status = await SendMessageAsync(msg, ct);
        if (!status.Success)
        {
            throw new Exception(status.Message);
        }

        item.Progress = 100;
        item.State = MessageTransferState.Completed;

        await SaveLocalMessageAsync(new LocalMessage
        {
            Id = item.Id,
            RoomId = roomId,
            IsIncoming = false,
            ContentType = MessageContentType.Text,
            State = MessageTransferState.Completed,
            TextContent = item.TextContent,
            Timestamp = item.Timestamp
        }, ct);
    }

    public async Task SendFileMessageAsync(Guid roomId, string sourceFilePath, MessageItem item, CancellationToken ct)
    {
        string fileId = item.Id.ToString();
        item.State = MessageTransferState.Uploading;

        byte[] nameBytes = Encoding.UTF8.GetBytes(item.FileName ?? "file");

        const int fragSize = 64 * 1024;
        await using var fs = new FileStream(sourceFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);

        long totalSize = fs.Length;
        uint totalFrags = (uint)Math.Max(1, (fs.Length + fragSize - 1) / fragSize);

        var fileDescriptionMsg = new Message
        {
            RoomId = roomId.ToString(),
            Iv = ByteString.Empty,
            FileDescription = new FileDescription
            {
                Meta = new FileMeta
                {
                    FileId = fileId,
                    TotalFrags = totalFrags,
                    TotalEncryptedSize = totalSize,
                },
                EncryptedFilename = ByteString.CopyFrom(nameBytes)
            }
        };

        var status = await SendMessageAsync(fileDescriptionMsg, ct);
        if (!status.Success)
        {
            throw new Exception(status.Message);
        }

        byte[] buffer = new byte[fragSize];

        for (uint i = 0; i < totalFrags; i++)
        {
            ct.ThrowIfCancellationRequested();

            int bytesRead = await fs.ReadAsync(buffer.AsMemory(0, fragSize), ct);

            var fragMsg = new Message
            {
                RoomId = roomId.ToString(),
                Iv = ByteString.Empty,
                FileFrag = new FileFragment
                {
                    Meta = new FileMeta
                    {
                        FileId = fileId,
                        FragIndex = i,
                        TotalFrags = totalFrags,
                        TotalEncryptedSize = totalSize,
                    },
                    Data = ByteString.CopyFrom(buffer, 0, bytesRead)
                }
            };

            var fragStatus = await SendMessageAsync(fragMsg, ct);
            if (!fragStatus.Success)
            {
                throw new Exception(fragStatus.Message);
            }

            item.Progress = 100.0 * (i + 1) / totalFrags;
        }

        Directory.CreateDirectory(DownloadsDir);
        string storedPath = Path.Combine(DownloadsDir, $"{fileId}_{item.FileName}");
        File.Copy(sourceFilePath, storedPath, overwrite: true);

        item.LocalFilePath = storedPath;
        item.State = MessageTransferState.Completed;

        var localMsg = new LocalMessage
        {
            Id = item.Id,
            RoomId = roomId,
            IsIncoming = false,
            ContentType = item.ContentType,
            State = MessageTransferState.Completed,
            FileName = item.FileName,
            LocalFilePath = storedPath,
            FileSize = item.FileSize,
            Timestamp = DateTime.UtcNow,
        };

        await SaveLocalMessageAsync(localMsg, ct);

        item.Timestamp = localMsg.Timestamp;
    }

    public async Task DeleteLocalMessageAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var msg = await db.Messages.FirstOrDefaultAsync(m => m.Id == id, ct);
        if (msg is not null)
        {
            db.Messages.Remove(msg);
            await db.SaveChangesAsync(ct);
        }
    }

    private bool _disposed = false;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _channel.Dispose();
    }
}