using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Messenger.Client.Entities;
using Messenger.Client.Models;
using Messenger.Core.Cryptography.Enums;
using Messenger.Core.Cryptography.Implementations;
using Messenger.Core.Cryptography.Implementations.RC5;
using Messenger.Core.Cryptography.Implementations.Serpent;
using Messenger.Core.Cryptography.Interfaces;
using Messenger.ServiceContracts;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Messenger.Client.Services;

public class MessengerApiService : IDisposable
{
    private readonly GrpcChannel _channel;
    private readonly MessengerService.MessengerServiceClient _client;
    private readonly UserDatabaseManager _dbFactory;
    private readonly string _appDir;

    public UserDatabaseManager DbFactory()
    {
        return _dbFactory;
    }

    public string? AccessToken { get; private set; }
    public string? RefreshToken { get; private set; }
    private readonly SemaphoreSlim _refreshSemaphore = new(1, 1);
    private readonly SemaphoreSlim _roomSyncLock = new(1, 1);

    private CancellationTokenSource _sessionCts = new();


    public MessengerApiService(UserDatabaseManager dbFactory, string serverUrl)
        : this(dbFactory, GrpcChannel.ForAddress(serverUrl))
    {
    }
    
    public MessengerApiService(UserDatabaseManager dbFactory, GrpcChannel channel, string? appDirectory = null)
    {
        _dbFactory = dbFactory;
        _channel = channel;
        _client = new MessengerService.MessengerServiceClient(_channel);
        _appDir = appDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MessengerClient");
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

        if (!response.Success)
            return response;

        if (!Guid.TryParse(response.AccountId, out var accountId) || accountId == Guid.Empty)
            return new AuthResponse { Success = false, Message = "Failed parse user id." };

        _dbFactory.InitializeForUser(accountId, _appDir);

        _sessionCts.Dispose();
        _sessionCts = new CancellationTokenSource();
        AccessToken = response.AccessToken;
        RefreshToken = response.RefreshToken;

        return response;
    }

    public async Task<AuthResponse> RefreshAsync(string? failedAccessToken = null, CancellationToken ct = default)
    {
        await _refreshSemaphore.WaitAsync(ct);
        try
        {
            if (failedAccessToken is not null && !string.IsNullOrEmpty(AccessToken)
                && AccessToken != failedAccessToken)
            {
                return new AuthResponse
                {
                    Success = true,
                    AccessToken = AccessToken
                };
            }

            return await RefreshCoreAsync();
        }
        finally
        {
            _refreshSemaphore.Release();
        }
    }

    private async Task<AuthResponse> RefreshCoreAsync()
    {
        var sessionToken = _sessionCts.Token;
        var currentRefresh = RefreshToken;

        if (string.IsNullOrEmpty(currentRefresh))
            return new AuthResponse { Success = false };

        var response = await _client.RefreshAsync(new Auth { Token = currentRefresh });

        if (sessionToken.IsCancellationRequested)
            return new AuthResponse { Success = false };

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
        await _sessionCts.CancelAsync();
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
        return await ExecuteWithRefreshAsync(async auth =>
        {
            var request = new OutcomeContactRequest { Auth = auth, Login = login };
            return await _client.SendContactRequestAsync(request, cancellationToken: ct);
        }, ct);
    }

    public async Task<SendStatus> SendContactAcceptAsync(string login, bool accept, CancellationToken ct = default)
    {
        return await ExecuteWithRefreshAsync(async auth =>
        {
            var request = new OutcomeContactAccept { Auth = auth, Login = login, Accept = accept };
            return await _client.SendContactAcceptAsync(request, cancellationToken: ct);
        }, ct);
    }

    public async Task<Contacts> GetContactsAsync(CancellationToken ct = default)
    {
        return await ExecuteWithRefreshAsync(async auth =>
        {
            var request = auth;
            return await _client.GetContactsAsync(request, cancellationToken: ct);
        }, ct);
    }

    public async Task<SendStatus> SendContactDeleteAsync(string login, CancellationToken ct = default)
    {
        return await ExecuteWithRefreshAsync(async auth =>
        {
            var request = new ContactDelete { Auth = auth, Login = login };
            return await _client.SendContactDeleteAsync(request, cancellationToken: ct);
        }, ct);
    }

    public async IAsyncEnumerable<ContactEvent> SubscribeOnContactEventsAsync(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _sessionCts.Token);
        var token = linkedCts.Token;

        while (!token.IsCancellationRequested)
        {
            var request = GetAuthHeader();
            using var call = _client.SubscribeOnContactEvents(request, cancellationToken: token);
            var stream = call.ResponseStream;

            while (true)
            {
                ContactEvent currentEvent;
                try
                {
                    if (!await stream.MoveNext(token))
                    {
                        yield break;
                    }
                    currentEvent = stream.Current;
                }
                catch (RpcException ex) when (ex.StatusCode == StatusCode.Unauthenticated)
                {
                    var refreshResult = await RefreshAsync(request.Token, token);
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
        int keySize,
        CryptMode cipherMode,
        PaddMode paddingMode,
        CancellationToken ct = default)
    {
        var p = DiffieHellman.GenerateSafePrime(128);
        var g = DiffieHellman.FindPrimitiveRoot(p);
        var dh = new DiffieHellman(p, g);

        await _roomSyncLock.WaitAsync(ct);
        try
        {
            var response = await ExecuteWithRefreshAsync(async auth =>
            {
                var request = new NewRoomOutgoingRequest
                {
                    Auth = auth,
                    Login = login,
                    CipherAlgo = (CipherAlgorithmEnum)cipherAlgo,
                    KeySize = keySize,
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

            await using var db = await _dbFactory.CreateDbContextAsync(CancellationToken.None);

            var existingRoom = await db.Rooms.FirstOrDefaultAsync(r => r.Id == roomId, CancellationToken.None);
            if (existingRoom is not null)
            {
                return existingRoom;
            }

            var localRoom = new LocalRoom
            {
                Id = Guid.Parse(response.RoomId),
                Login = login,
                CipherAlgorithm = cipherAlgo,
                KeySize = keySize,
                CryptMode = cipherMode,
                PaddingMode = paddingMode,
                Status = LocalRoomStatus.Pending,
                IsConnected = true,
                PrivateKey = dh.PrivateKey.ToString(),
                DhP = p.ToString(),
                DhG = g.ToString(),
            };

            db.Rooms.Add(localRoom);
            await db.SaveChangesAsync(CancellationToken.None);

            return localRoom;
        }
        finally
        {
            _roomSyncLock.Release();
        }
    }

    public async Task<SendStatus> SendRoomAcceptRequestAsync(IncomeNewRoomRequest incomeRequest, CancellationToken ct = default)
    {
        var roomId = Guid.Parse(incomeRequest.RoomId);
        DiffieHellman dh;
        byte[] symmetricKey;

        await _roomSyncLock.WaitAsync(ct);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(CancellationToken.None);
            var room = await db.Rooms.FirstOrDefaultAsync(r => r.Id == roomId, CancellationToken.None);

            if (room is not null && room.Status == LocalRoomStatus.Ready)
            {
                return new SendStatus { Success = true };
            }

            if (room is not null && !string.IsNullOrEmpty(room.PrivateKey))
            {
                dh = new DiffieHellman(
                    BigInteger.Parse(room.DhP!),
                    BigInteger.Parse(room.DhG!),
                    BigInteger.Parse(room.PrivateKey));

                dh.ComputeSharedSecret(BigInteger.Parse(incomeRequest.DhParams.PublicKey));
                symmetricKey = dh.DeriveSymmetricKey(room.KeySize);
            }
            else
            {
                var p = BigInteger.Parse(incomeRequest.DhParams.P);
                var g = BigInteger.Parse(incomeRequest.DhParams.G);
                dh = new DiffieHellman(p, g);

                dh.ComputeSharedSecret(BigInteger.Parse(incomeRequest.DhParams.PublicKey));
                symmetricKey = dh.DeriveSymmetricKey(incomeRequest.KeySize);

                if (room is null)
                {
                    room = new LocalRoom
                    {
                        Id = roomId,
                        Login = incomeRequest.Login,
                        CipherAlgorithm = (CipherAlgorithm)incomeRequest.CipherAlgo,
                        KeySize = incomeRequest.KeySize,
                        CryptMode = (CryptMode)incomeRequest.CipherMode,
                        PaddingMode = (PaddMode)incomeRequest.PaddingMode,
                        DhP = incomeRequest.DhParams.P,
                        DhG = incomeRequest.DhParams.G,
                        OtherPublicKey = incomeRequest.DhParams.PublicKey,
                        PrivateKey = dh.PrivateKey.ToString(),
                        Status = LocalRoomStatus.Pending,
                    };
                    db.Rooms.Add(room);
                }
                else
                {
                    room.PrivateKey = dh.PrivateKey.ToString();
                    room.OtherPublicKey = incomeRequest.DhParams.PublicKey;
                    room.Status = LocalRoomStatus.Pending;
                }
                await db.SaveChangesAsync(CancellationToken.None);
            }
        }
        finally
        {
            _roomSyncLock.Release();
        }

        var response = await ExecuteWithRefreshAsync(async auth =>
        {
            var request = new AcceptRoomRequest
            {
                Auth = auth,
                RoomId = roomId.ToString(),
                PublicKey = dh.PublicKey.ToString(),
            };
            return await _client.SendRoomAcceptAsync(request, cancellationToken: ct);
        }, ct);

        if (response.Success)
        {
            await _roomSyncLock.WaitAsync(CancellationToken.None);
            try
            {
                await using var db = await _dbFactory.CreateDbContextAsync(CancellationToken.None);
                var room = await db.Rooms.FirstOrDefaultAsync(r => r.Id == roomId, CancellationToken.None);

                if (room is not null && room.Status != LocalRoomStatus.Ready)
                {
                    room.CompleteHandshake(symmetricKey);
                    await db.SaveChangesAsync(CancellationToken.None);
                }
            }
            finally
            {
                _roomSyncLock.Release();
            }
        }

        CryptographicOperations.ZeroMemory(symmetricKey);
        return response;
    }

    public async Task<bool> HandleRoomAcceptAsync(IncomeNewRoomAccept request,
        CancellationToken ct = default)
    {
        var roomId = Guid.Parse(request.RoomId);

        await _roomSyncLock.WaitAsync(ct);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(CancellationToken.None);

            var room = await db.Rooms
                .Where(r => r.Id == roomId)
                .FirstOrDefaultAsync(CancellationToken.None);

            if (room is null)
                return false;

            if (room.Status == LocalRoomStatus.Ready)
                return true;

            var dh = new DiffieHellman(
                BigInteger.Parse(room.DhP!),
                BigInteger.Parse(room.DhG!),
                BigInteger.Parse(room.PrivateKey!));

            dh.ComputeSharedSecret(BigInteger.Parse(request.PublicKey));
            var symmetricKey = dh.DeriveSymmetricKey(room.KeySize);

            room.CompleteHandshake(symmetricKey);
            await db.SaveChangesAsync(CancellationToken.None);

            CryptographicOperations.ZeroMemory(symmetricKey);
            return true;
        }
        finally
        {
            _roomSyncLock.Release();
        }
    }

    public async Task GetAcceptedRoomsAsync(CancellationToken ct = default)
    {
        List<string> pendingRoomIds;

        await _roomSyncLock.WaitAsync(ct);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            pendingRoomIds = await db.Rooms
               .Where(r => r.Status == LocalRoomStatus.Pending)
               .Select(r => r.Id.ToString())
               .ToListAsync(ct);
        }
        finally
        {
            _roomSyncLock.Release();
        }

        if (pendingRoomIds.Count == 0)
            return;

        var response = await ExecuteWithRefreshAsync(async auth =>
        {
            var request = new GetAcceptedRoomsRequest
            {
                Auth = auth,
            };
            request.RoomsId.AddRange(pendingRoomIds);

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

    private async Task<T> ExecuteWithRefreshAsync<T>(Func<Auth, Task<T>> action, CancellationToken ct = default)
    {
        var auth = GetAuthHeader();
        try
        {
            return await action(auth);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Unauthenticated)
        {
            var refreshResult = await RefreshAsync(auth.Token, ct);
            if (!refreshResult.Success)
            {
                throw;
            }
            return await action(GetAuthHeader());
        }
    }

    public async Task<SendStatus> SendMessageAsync(Message message, CancellationToken ct = default)
    {
        return await ExecuteWithRefreshAsync(async auth =>
        {
            var request = new MessageRequest
            {
                Auth = auth,
                Msg = message
            };
            return await _client.SendMessageAsync(request, cancellationToken: ct);
        }, ct);
    }

    public async Task<ICipher?> LoadCipher(Guid roomId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var roomData = await db.Rooms
            .Where(r => r.Id == roomId)
            .Select(r => new { r.CipherAlgorithm, r.SessionKey })
            .FirstOrDefaultAsync(ct);

        if (roomData?.SessionKey is null || roomData.SessionKey.Length == 0)
            return null;

        ICipher cipher;
        if (roomData.CipherAlgorithm.IsRC5())
        {
            cipher = new RC5(roomData.CipherAlgorithm.GetWordSizeBits(),
                             roomData.CipherAlgorithm.GetRoundsCount());
        }
        else if (roomData.CipherAlgorithm.IsSerpent())
        {
            cipher = new Serpent();
        }
        else
        {
            throw new NotSupportedException("Unknown cipher.");
        }

        cipher.GenerateRoundKeys(roomData.SessionKey);
        CryptographicOperations.ZeroMemory(roomData.SessionKey);
        return cipher;
    }

    public async IAsyncEnumerable<(Message Msg, Func<ulong, Task> AckAsync)> SubscribeOnMessagesAsync(
        Guid roomId, Func<CancellationToken, Task> OnReconnect, [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _sessionCts.Token);
        var token = linkedCts.Token;

        using var writeLock = new SemaphoreSlim(1, 1);

        while (!token.IsCancellationRequested)
        {
            await OnReconnect(ct);

            var auth = GetAuthHeader();
            using var call = _client.SubscribeOnMessages(cancellationToken: token);

            try
            {
                await call.RequestStream.WriteAsync(new SubscribeRoomClientMessage
                {
                    Init = new SubscribeRoomRequest
                    {
                        Auth = auth,
                        RoomId = roomId.ToString(),
                    }
                }, token);
            }
            catch (RpcException ex) when (ex.StatusCode == StatusCode.Unauthenticated)
            {
                var refreshResult = await RefreshAsync(auth.Token, token);
                if (!refreshResult.Success)
                {
                    throw;
                }
                continue;
            }

            async Task AckAsync(ulong deliveryTag)
            {
                await writeLock.WaitAsync(token);
                try
                {
                    await call.RequestStream.WriteAsync(new SubscribeRoomClientMessage
                    {
                        Ack = new AckMessages { UpToDeliveryTag = deliveryTag }
                    }, token);
                }
                catch { }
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
                    if (!await stream.MoveNext(token))
                    {
                        await writeLock.WaitAsync(token);
                        try
                        {
                            await call.RequestStream.CompleteAsync();
                        }
                        finally
                        {
                            writeLock.Release();
                        }
                        yield break;
                    }
                    currentMessage = stream.Current;
                }
                catch (RpcException ex) when (ex.StatusCode == StatusCode.Unauthenticated)
                {
                    var refreshResult = await RefreshAsync(auth.Token, token);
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
        return await ExecuteWithRefreshAsync(async auth =>
        {
            var request = new RoomActionRequest
            {
                Auth = auth,
                RoomId = roomId.ToString()
            };
            return await _client.CloseRoomAsync(request, cancellationToken: ct);
        }, ct);
    }

    private string UserDir
    {
        get
        {
            var userId = DbFactory().UserId ?? throw new InvalidOperationException("Required user id for get user directory.");
            return Path.Combine(_appDir, userId);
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

    public async Task MarkRoomClosedAsync(Guid roomId, bool clearKey, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var room = await db.Rooms.FirstOrDefaultAsync(r => r.Id == roomId, ct);
        if (room is not null)
        {
            room.CloseRoom(clearKey);
            await db.SaveChangesAsync(ct);
        }
    }

    public async Task CloseAndRemoveLocalRoomAsync(Guid roomId, CancellationToken ct = default)
    {
        await CloseRoomOnServerAsync(roomId, ct);

        await using var db = await _dbFactory.CreateDbContextAsync(CancellationToken.None);

        var roomFiles = await db.Messages
            .Where(m => m.RoomId == roomId && m.ContentType != MessageContentType.Text)
            .Select(m => new { m.Id, m.LocalFilePath })
            .ToListAsync(CancellationToken.None);

        var downloadsDir = DownloadsDir;

        foreach (var file in roomFiles)
        {
            try
            {
                if (!string.IsNullOrEmpty(file.LocalFilePath) && File.Exists(file.LocalFilePath))
                {
                    File.Delete(file.LocalFilePath);
                }

                var encTmpPath = Path.Combine(downloadsDir, $"{file.Id}.enc.tmp");
                if (File.Exists(encTmpPath))
                {
                    File.Delete(encTmpPath);
                }

                var encPath = Path.Combine(downloadsDir, $"{file.Id}.enc");
                if (File.Exists(encPath))
                {
                    File.Delete(encPath);
                }
            }
            catch
            {
            }
        }

        var room = await db.Rooms.FirstOrDefaultAsync(r => r.Id == roomId, CancellationToken.None);
        if (room is not null)
        {
            room.CloseRoom(clearKey: true);
            db.Rooms.Remove(room);
            await db.SaveChangesAsync(CancellationToken.None);
        }
    }

    public async Task SendTextMessageAsync(Guid roomId, ICipher cipher, CryptMode mode,
        PaddMode paddMode, MessageItem item, CancellationToken ct)
    {
        item.State = MessageTransferState.Encrypting;
        item.Progress = 50;

        byte[] textBytes = Encoding.UTF8.GetBytes(item.TextContent ?? string.Empty);

        var encryptor = new SymmetricEncryptor(cipher, mode, paddMode, null);
        var encrypted = encryptor.EncryptBytes(textBytes, ct);

        item.State = MessageTransferState.Uploading;

        var msg = new Message
        {
            RoomId = roomId.ToString(),
            Iv = encryptor.IV is null ? ByteString.Empty : ByteString.CopyFrom(encryptor.IV),
            TextMsg = new TextMessage
            {
                Text = ByteString.CopyFrom(encrypted),
                OriginalSize = textBytes.Length,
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
        }, CancellationToken.None);
    }

    public byte[] DecryptTextMessage(Guid roomId, ICipher cipher, CryptMode mode, PaddMode paddMode,
        byte[]? iv, byte[] textBytes, int? originalSize = null, CancellationToken ct = default)
    {
        var encryptor = new SymmetricEncryptor(cipher, mode, paddMode, iv);
        return encryptor.DecryptBytes(textBytes, originalSize, ct);
    }

    public async Task SendFileMessageAsync(Guid roomId, ICipher cipher, CryptMode mode, PaddMode paddMode,
        string sourceFilePath, MessageItem item, CancellationToken ct)
    {
        string fileId = item.Id.ToString();
        string destFilePath = Path.Combine(Path.GetTempPath(), $"{fileId}.enc");

        try
        {
            item.State = MessageTransferState.Encrypting;

            var encryptor = new SymmetricEncryptor(cipher, mode, paddMode, null);
            var ivByteString = encryptor.IV is null ? ByteString.Empty : ByteString.CopyFrom(encryptor.IV);

            await Task.Run(() => encryptor.EncryptFileAsync(sourceFilePath, destFilePath, item.GetProgress(), ct), ct);

            item.State = MessageTransferState.Uploading;

            byte[] nameBytes = Encoding.UTF8.GetBytes(item.FileName ?? "file");

            const int fragSize = 64 * 1024;
            await using var fs = new FileStream(destFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            {
                long totalSize = fs.Length;
                uint totalFrags = (uint)Math.Max(1, (fs.Length + fragSize - 1) / fragSize);

                var encryptorForName = new SymmetricEncryptor(cipher, mode, paddMode, null);
                var encryptedNameBytes = encryptorForName.EncryptBytes(nameBytes, ct);

                var fileDescriptionMsg = new Message
                {
                    RoomId = roomId.ToString(),
                    Iv = ivByteString,
                    FileDescription = new FileDescription
                    {
                        Meta = new FileMeta
                        {
                            FileId = fileId,
                            TotalFrags = totalFrags,
                            TotalEncryptedSize = totalSize,
                            OriginalSize = item.FileSize,
                        },
                        Iv = encryptorForName.IV is null ? ByteString.Empty : ByteString.CopyFrom(encryptorForName.IV),
                        EncryptedFilename = ByteString.CopyFrom(encryptedNameBytes),
                        OriginalFilenameSize = nameBytes.Length,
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
                        Iv = ivByteString,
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
                EncFileSize = item.FileSize,
                Timestamp = DateTime.UtcNow,
            };

            await SaveLocalMessageAsync(localMsg, CancellationToken.None);

            item.Timestamp = localMsg.Timestamp;
        }
        catch (Exception ex) when (ex is OperationCanceledException or RpcException { StatusCode: StatusCode.Cancelled })
        {
            try
            {
                var cancelMsg = new Message
                {
                    RoomId = roomId.ToString(),
                    FileCancel = new FileCancel { FileId = fileId }
                };
                await SendMessageAsync(cancelMsg, CancellationToken.None);
            }
            catch
            {
            }
            throw;
        }
        finally
        {
            if (File.Exists(destFilePath))
            {
                File.Delete(destFilePath);
            }
        }
    }

    public byte[] DecryptFileName(Guid roomId, ICipher cipher, CryptMode mode, PaddMode paddMode,
        byte[]? iv, byte[] nameBytes, int? originalSize = null, CancellationToken ct = default)
    {
        var encryptor = new SymmetricEncryptor(cipher, mode, paddMode, iv);
        return encryptor.DecryptBytes(nameBytes, originalSize, ct);
    }

    public async Task DecryptFileAsync(Guid roomId, ICipher cipher, CryptMode mode, PaddMode paddMode, byte[]? iv,
        string sourceFilePath, string destFilePath, IProgress<double>? progress,
        long? originalSize = null, CancellationToken ct = default)
    {
        try
        {
            var encryptor = new SymmetricEncryptor(cipher, mode, paddMode, iv);

            await Task.Run(() => encryptor.DecryptFileAsync(sourceFilePath, destFilePath, progress, originalSize, ct),
                                                            ct);

            if (File.Exists(sourceFilePath))
            {
                File.Delete(sourceFilePath);
            }
        }
        catch
        {
            if (File.Exists(destFilePath))
            {
                File.Delete(destFilePath);
            }
            throw;
        }
    }

    public async Task DeleteLocalTextMessageAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await db.Messages.Where(m => m.Id == id).ExecuteDeleteAsync(ct);
    }

    private bool _disposed = false;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _sessionCts.Cancel();
        _sessionCts.Dispose();

        _refreshSemaphore.Dispose();
        _roomSyncLock.Dispose();
        _channel.Dispose();
    }
}