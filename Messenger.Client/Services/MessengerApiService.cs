using Grpc.Core;
using Grpc.Net.Client;
using Messenger.Client.Entities;
using Messenger.Core.Cryptography.Enums;
using Messenger.ServiceContracts;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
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

    public async Task<SendStatus> RegisterAsync(string login, string password)
    {
        var request = new AuthRequest { Login = login, Password = password };
        return await _client.RegisterAsync(request);
    }

    public async Task<AuthResponse> LoginAsync(string login, string password)
    {
        var request = new AuthRequest { Login = login, Password = password };
        var response = await _client.LoginAsync(request);

        if (response.Success)
        {
            AccessToken = response.AccessToken;
            RefreshToken = response.RefreshToken;

            _dbFactory.InitializeForUser(login);
        }

        return response;
    }

    public async Task<AuthResponse> RefreshAsync()
    {
        var request = new Auth { Token = RefreshToken };
        var response = await _client.RefreshAsync(request);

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

    public async Task LogoutAsync()
    {
        try
        {
            if (!string.IsNullOrEmpty(RefreshToken))
            {
                var request = new Auth { Token = RefreshToken };
                await _client.LogoutAsync(request);
            }
        }
        finally
        {
            ClearTokens();
            _dbFactory.Reset();
        }
    }

    public Auth GetAuthHeader() => new Auth { Token = AccessToken ?? string.Empty };

    private void ClearTokens()
    {
        AccessToken = null;
        RefreshToken = null;
    }

    public async Task<SendStatus> SendContactRequestAsync(string login)
    {
        return await ExecuteWithRefreshAsync(async () =>
        {
            var request = new OutcomeContactRequest { Auth = GetAuthHeader(), Login = login };
            return await _client.SendContactRequestAsync(request);
        });
    }

    public async Task<SendStatus> SendContactAcceptAsync(string login, bool accept)
    {
        return await ExecuteWithRefreshAsync(async () =>
        {
            var request = new OutcomeContactAccept { Auth = GetAuthHeader(), Login = login, Accept = accept };
            return await _client.SendContactAcceptAsync(request);
        });
    }

    public async Task<Contacts> GetContactsAsync()
    {
        return await ExecuteWithRefreshAsync(async () =>
        {
            var request = GetAuthHeader();
            return await _client.GetContactsAsync(request);
        });
    }

    public async Task<SendStatus> SendContactDeleteAsync(string login)
    {
        return await ExecuteWithRefreshAsync(async () =>
        {
            var request = new ContactDelete { Auth = GetAuthHeader(), Login = login };
            return await _client.SendContactDeleteAsync(request);
        });
    }

    public async IAsyncEnumerable<ContactEvent> SubscribeOnContactEventsAsync(
    [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var request = GetAuthHeader();
            using var call = _client.SubscribeOnContactEvents(request, cancellationToken: cancellationToken);
            var stream = call.ResponseStream;

            while (true)
            {
                ContactEvent currentEvent;
                try
                {
                    if (!await stream.MoveNext(cancellationToken))
                    {
                        yield break;
                    }
                    currentEvent = stream.Current;
                }
                catch (RpcException ex) when (ex.StatusCode == StatusCode.Unauthenticated)
                {
                    var refreshResult = await RefreshAsync();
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
        PaddingMode paddingMode)
    {
        var (p, q) = DiffieHellman.GenerateSafePrime(128);
        var g = DiffieHellman.FindPrimitiveRoot(p, q);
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
            return await _client.SendNewRoomRequestAsync(request);
        });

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

        await using var db = await _dbFactory.CreateDbContextAsync();
        await db.Rooms.AddAsync(localRoom);
        await db.SaveChangesAsync();

        return localRoom;
    }

    public async Task<SendStatus> SendRoomAcceptRequestAsync(IncomeNewRoomRequest incomeRequest)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();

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
            return await _client.SendRoomAcceptAsync(request);
        });

        if (!response.Success)
        {
            return response;
        }

        dh.ComputeSharedSecret(BigInteger.Parse(room.OtherPublicKey));
        var symmetricKey = dh.DeriveSymmetricKey(16);

        room.CompleteHandshake(symmetricKey);

        db.Rooms.Add(room);

        await db.SaveChangesAsync();

        return response;
    }

    public async Task<bool> HandleRoomAcceptAsync(IncomeNewRoomAccept request)
    {
        var roomId = Guid.Parse(request.RoomId);

        await using var db = await _dbFactory.CreateDbContextAsync();

        var room = await db.Rooms
            .Where(r => r.Id == roomId)
            .FirstOrDefaultAsync();

        if (room is null)
        {
            return false;
        }

        var dh = new DiffieHellman(BigInteger.Parse(room.DhP), BigInteger.Parse(room.DhG), BigInteger.Parse(room.PrivateKey));
        dh.ComputeSharedSecret(BigInteger.Parse(request.PublicKey));
        var symmetricKey = dh.DeriveSymmetricKey(16);

        room.CompleteHandshake(symmetricKey);

        await db.SaveChangesAsync();

        return true;
    }

    public async Task GetAcceptedRoomsAsync()
    {
        await using var db = await _dbFactory.CreateDbContextAsync();

        var pendingRooms = await db.Rooms
            .Where(r => r.Status == LocalRoomStatus.Pending)
            .ToListAsync();

        var request = new GetAcceptedRoomsRequest
        {
            Auth = GetAuthHeader(),
        };
        request.RoomsId.AddRange(pendingRooms.Select(r => r.Id.ToString()));

        var response = await ExecuteWithRefreshAsync(async () =>
        {
            return await _client.GetAcceptedRoomsAsync(request);
        });

        foreach (var item in response.Data)
        {
            if (item.Accepted)
            {
                await HandleRoomAcceptAsync(new IncomeNewRoomAccept { RoomId = item.Id, PublicKey = item.PublicKey });
            }
        }

        await db.SaveChangesAsync();
    }

    public async Task<List<LocalRoom>> GetLocalRoomsAsync()
    {
        await using var db = await _dbFactory.CreateDbContextAsync();

        var rooms = await db.Rooms.ToListAsync();

        return rooms;
    }

    private async Task<T> ExecuteWithRefreshAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Unauthenticated)
        {
            var refreshResult = await RefreshAsync();
            if (!refreshResult.Success)
            {
                throw;
            }
            return await action();
        }
    }

    public void Dispose()
    {
        _channel.Dispose();
    }
}