using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Isopoh.Cryptography.Argon2;
using Messenger.Core.Cryptography.Enums;
using Messenger.Server.Data;
using Messenger.Server.Entities;
using Messenger.ServiceContracts;
using Microsoft.EntityFrameworkCore;
using RabbitMQ.Client.Exceptions;
using System.Text.RegularExpressions;

namespace Messenger.Server.Services;

public partial class MessengerGrpcService(
    AppDbContext db,
    SessionManager sessions,
    ContactEventManager contactEvents,
    RabbitMqBrokerService broker)
    : MessengerService.MessengerServiceBase
{
    private const int MaxPasswordLength = 128;

    [GeneratedRegex(@"^[a-z0-9_]{1,32}\z")]
    private static partial Regex LoginRegex();

    private static string NormalizeLogin(string? login) => (login ?? string.Empty).Trim().ToLowerInvariant();

    public override async Task<SendStatus> Register(AuthRequest request, ServerCallContext context)
    {
        var login = NormalizeLogin(request.Login);

        if (!LoginRegex().IsMatch(login))
            return new SendStatus
            {
                Success = false,
                Message = "Login must be 1–32 characters and contain only lowercase letters, digits, or underscores."
            };

        if (string.IsNullOrWhiteSpace(request.Password) ||
            request.Password.Length > MaxPasswordLength)
        {
            return new SendStatus { Success = false, Message = "Invalid password length." };
        }

        var user = new User
        {
            Login = login,
            PasswordHash = Argon2.Hash(request.Password),
        };

        db.Users.Add(user);
        try
        {
            await db.SaveChangesAsync(context.CancellationToken);
        }
        catch (DbUpdateException)
        {
            return new SendStatus { Success = false, Message = "Login already exists." };
        }

        return new SendStatus { Success = true };
    }

    public override async Task<AuthResponse> Login(AuthRequest request, ServerCallContext context)
    {
        var login = NormalizeLogin(request.Login);

        if (!LoginRegex().IsMatch(login) ||
            string.IsNullOrEmpty(request.Password) ||
            request.Password.Length > MaxPasswordLength)
        {
            return new AuthResponse { Success = false, Message = "Invalid login or password." };
        }

        var user = await db.Users
            .Where(u => u.Login == login)
            .Select(u => new { u.Id, u.PasswordHash })
            .FirstOrDefaultAsync();

        if (user is null)
            return new AuthResponse { Success = false, Message = "Invalid login or password." };

        bool isValid = Argon2.Verify(user.PasswordHash, request.Password);

        if (!isValid)
            return new AuthResponse { Success = false, Message = "Invalid login or password." };

        var tokens = await sessions.AddSession(user.Id);

        return new AuthResponse
        {
            Success = true,
            AccessToken = tokens.AccessToken,
            RefreshToken = tokens.RefreshToken,
            AccountId = user.Id.ToString(),
        };
    }

    public override async Task<SendStatus> Logout(Auth request, ServerCallContext context)
    {
        await sessions.CloseSessionAsync(request.Token);
        return new SendStatus { Success = true };
    }

    public override async Task<AuthResponse> Refresh(Auth request, ServerCallContext context)
    {
        var accessToken = await sessions.RefreshTokenAsync(request.Token);
        if (accessToken is null)
        {
            return new AuthResponse { Success = false };
        }
        return new AuthResponse { Success = true, AccessToken = accessToken };
    }

    private async Task<Guid?> GetUserIdOrNullAsync(Auth? auth)
    {
        var session = await sessions.ValidateAccessTokenAsync(auth?.Token);
        return session?.UserId;
    }

    public override async Task<SendStatus> SendContactRequest(OutcomeContactRequest request, ServerCallContext context)
    {
        var userId = await GetUserIdOrNullAsync(request.Auth)
            ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid or expired token"));

        var adresseeLogin = NormalizeLogin(request.Login);
        var addresseeId = await db.Users
            .Where(u => u.Login == adresseeLogin)
            .Select(u => u.Id)
            .FirstOrDefaultAsync(context.CancellationToken);

        if (addresseeId == Guid.Empty)
            return new SendStatus { Success = false, Message = "Login is not exists." };

        if (addresseeId == userId)
            return new SendStatus { Success = false, Message = "Cannot add yourself to contacts." };

        var (userA, userB) = Entities.Contact.NormalizePair(userId, addresseeId);

        var newContact = new Entities.Contact
        {
            UserAId = userA,
            UserBId = userB,
            RequesterId = userId,
            Status = ContactStatus.Pending
        };

        db.Contacts.Add(newContact);
        try
        {
            await db.SaveChangesAsync(context.CancellationToken);
        }
        catch (DbUpdateException)
        {
            return new SendStatus { Success = false, Message = "Contact or pending request already exists." };
        }

        var currentLogin = await db.Users
            .Where(u => u.Id == userId)
            .Select(u => u.Login)
            .FirstAsync(context.CancellationToken);

        contactEvents.Notify(addresseeId, new ContactEvent
        {
            Request = new IncomeContactRequest { Login = currentLogin }
        });

        return new SendStatus { Success = true };
    }

    public override async Task<SendStatus> SendContactAccept(OutcomeContactAccept request, ServerCallContext context)
    {
        var userId = await GetUserIdOrNullAsync(request.Auth)
            ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid or expired token."));

        var requesterLogin = NormalizeLogin(request.Login);
        var requesterId = await db.Users
            .Where(u => u.Login == requesterLogin)
            .Select(u => u.Id)
            .FirstOrDefaultAsync(context.CancellationToken);

        if (requesterId == Guid.Empty)
            return new SendStatus { Success = false, Message = "Login does not exists." };

        var (userA, userB) = Entities.Contact.NormalizePair(userId, requesterId);
        var targetStatus = request.Accept ? ContactStatus.Accepted : ContactStatus.Rejected;

        int updated = await db.Contacts
            .Where(c => c.UserAId == userA
                     && c.UserBId == userB
                     && c.RequesterId == requesterId
                     && c.Status == ContactStatus.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.Status, targetStatus)
                .SetProperty(c => c.UpdatedAtUtc, DateTime.UtcNow),
                context.CancellationToken);

        if (updated == 0)
            return new SendStatus { Success = false, Message = "Pending request not found or already processed." };

        var currentUserLogin = await db.Users
            .Where(u => u.Id == userId)
            .Select(u => u.Login)
            .FirstAsync(context.CancellationToken);

        contactEvents.Notify(requesterId, new ContactEvent
        {
            Accept = new IncomeContactAccept { Login = currentUserLogin, Accept = request.Accept }
        });

        return new SendStatus { Success = true };
    }

    public override async Task<Contacts> GetContacts(Auth request, ServerCallContext context)
    {
        var userId = await GetUserIdOrNullAsync(request)
            ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid or expired token."));

        var userContacts = await db.Contacts
            .AsNoTracking()
            .Where(c => c.UserAId == userId || c.UserBId == userId)
            .Select(c => new
            {
                c.Status,
                IsOutgoing = c.RequesterId == userId,
                OtherLogin = c.UserAId == userId ? c.UserB.Login : c.UserA.Login
            })
            .ToListAsync(context.CancellationToken);

        var response = new Contacts();

        foreach (var item in userContacts)
        {
            var stat = item.Status switch
            {
                ContactStatus.Accepted => ContactStat.UsActive,
                ContactStatus.Rejected => item.IsOutgoing ? ContactStat.UsOutRejected : ContactStat.UsInRejected,
                _ => item.IsOutgoing ? ContactStat.UsOutgoing : ContactStat.UsIncoming
            };

            response.Contacts_.Add(new ServiceContracts.Contact
            {
                Login = item.OtherLogin,
                Status = stat
            });
        }

        return response;
    }

    public override async Task<SendStatus> SendContactDelete(ContactDelete request, ServerCallContext context)
    {
        var userId = await GetUserIdOrNullAsync(request.Auth)
            ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid or expired token."));

        var targetLogin = NormalizeLogin(request.Login);
        var targetId = await db.Users
            .Where(u => u.Login == targetLogin)
            .Select(u => u.Id)
            .FirstOrDefaultAsync(context.CancellationToken);

        if (targetId == Guid.Empty)
            return new SendStatus { Success = false, Message = "Login does not exist." };

        var (userA, userB) = Entities.Contact.NormalizePair(userId, targetId);

        int deleted = await db.Contacts
            .Where(c => c.UserAId == userA && c.UserBId == userB &&
                        (c.Status == ContactStatus.Accepted ||
                        (c.Status == ContactStatus.Pending && c.RequesterId == userId) ||
                        (c.Status == ContactStatus.Rejected && c.RequesterId != userId)))
            .ExecuteDeleteAsync(context.CancellationToken);

        if (deleted == 0)
            return new SendStatus { Success = false, Message = "Contact not found." };

        var currentUserLogin = await db.Users
            .Where(u => u.Id == userId)
            .Select(u => u.Login)
            .FirstAsync(context.CancellationToken);

        contactEvents.Notify(targetId, new ContactEvent
        {
            Deleted = new ContactWasDeleted { Login = currentUserLogin }
        });

        return new SendStatus { Success = true };
    }

    public override async Task SubscribeOnContactEvents(
        Auth request,
        IServerStreamWriter<ContactEvent> responseStream,
        ServerCallContext context)
    {
        var session = await sessions.ValidateAccessTokenAsync(request?.Token)
            ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid or expired token."));

        using var sessionCts = sessions.BindStreamToSession(session, context.CancellationToken);
        var ct = sessionCts.Token;

        var userId = session.UserId;

        var reader = contactEvents.Subscribe(userId);

        try
        {
            var pendingRooms = await db.Rooms
                .Where(r => r.AccepterId == userId && r.Status == RoomStatus.PendingHandshake)
                .Join(db.Users,
                      room => room.RequesterId,
                      user => user.Id,
                      (room, user) => new { Room = room, RequesterLogin = user.Login })
                .ToListAsync(ct);

            foreach (var item in pendingRooms)
            {
                await responseStream.WriteAsync(new ContactEvent
                {
                    NewRoomRequest = new IncomeNewRoomRequest
                    {
                        RoomId = item.Room.Id.ToString(),
                        Login = item.RequesterLogin,
                        CipherAlgo = (CipherAlgorithmEnum)item.Room.CipherAlgorithm,
                        KeySize = item.Room.KeySize,
                        CipherMode = (CipherModeEnum)item.Room.CryptMode,
                        PaddingMode = (PaddingModeEnum)item.Room.PaddingMode,
                        DhParams = new DhParams
                        {
                            P = item.Room.DhP ?? string.Empty,
                            G = item.Room.DhG ?? string.Empty,
                            PublicKey = item.Room.RequesterPublicKey ?? string.Empty
                        }
                    }
                }, ct);
            }

            var closedRoomIds = await db.Rooms
                .Where(r => r.Status == RoomStatus.Closed
                         && ((r.RequesterId == userId && !r.RequesterClosed)
                          || (r.AccepterId == userId && !r.AccepterClosed)))
                .Select(r => r.Id)
                .ToListAsync(ct);

            foreach (var closedRoomId in closedRoomIds)
            {
                await responseStream.WriteAsync(new ContactEvent
                {
                    RoomWasClosed = new RoomWasClosed { RoomId = closedRoomId.ToString() }
                }, ct);
            }

            await foreach (var contactEvent in reader.ReadAllAsync(ct))
            {
                await responseStream.WriteAsync(contactEvent, ct);
            }
        }
        catch (OperationCanceledException) when (!context.CancellationToken.IsCancellationRequested)
        {
            throw new RpcException(new Status(StatusCode.Unauthenticated, "Session expired or revoked."));
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            contactEvents.Unsubscribe(userId, reader);
        }
    }

    public override async Task<NewRoomOutgoingResponse> SendNewRoomRequest(
        NewRoomOutgoingRequest request, ServerCallContext context)
    {
        var userId = await GetUserIdOrNullAsync(request.Auth)
            ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid or expired token."));

        if (!((CipherAlgorithm)request.CipherAlgo).IsValidKeySize(request.KeySize))
            return new NewRoomOutgoingResponse();

        var userLogin = await db.Users
            .Where(u => u.Id == userId)
            .Select(u => u.Login)
            .FirstOrDefaultAsync(context.CancellationToken);

        var targetLogin = NormalizeLogin(request.Login);
        var targetUserId = await db.Users
            .Where(u => u.Login == targetLogin)
            .Select(u => u.Id)
            .FirstOrDefaultAsync(context.CancellationToken);

        if (targetUserId == Guid.Empty)
        {
            return new NewRoomOutgoingResponse();
        }

        var userContacts = await GetActiveContacts(userId, context);
        if (!userContacts.Contains(targetUserId))
        {
            return new NewRoomOutgoingResponse();
        }

        var room = new Room
        {
            RequesterId = userId,
            AccepterId = targetUserId,
            CipherAlgorithm = (CipherAlgorithm)request.CipherAlgo,
            KeySize = request.KeySize,
            CryptMode = (CryptMode)request.CipherMode,
            PaddingMode = (PaddMode)request.PaddingMode,
            DhP = request.DhParams.P,
            DhG = request.DhParams.G,
            RequesterPublicKey = request.DhParams.PublicKey
        };

        db.Rooms.Add(room);
        await db.SaveChangesAsync();

        contactEvents.Notify(targetUserId, new ContactEvent
        {
            NewRoomRequest = new IncomeNewRoomRequest
            {
                RoomId = room.Id.ToString(),
                Login = userLogin,
                CipherAlgo = (CipherAlgorithmEnum)room.CipherAlgorithm,
                KeySize = room.KeySize,
                CipherMode = (CipherModeEnum)room.CryptMode,
                PaddingMode = (PaddingModeEnum)room.PaddingMode,
                DhParams = new DhParams
                {
                    P = room.DhP,
                    G = room.DhG,
                    PublicKey = room.RequesterPublicKey
                }
            }
        });

        return new NewRoomOutgoingResponse { RoomId = room.Id.ToString() };
    }

    public override async Task<SendStatus> SendRoomAccept(AcceptRoomRequest request, ServerCallContext context)
    {
        var userId = await GetUserIdOrNullAsync(request.Auth)
            ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid or expired token."));

        if (!Guid.TryParse(request.RoomId, out var roomId))
            return new SendStatus { Success = false, Message = "Invalid room ID format." };

        if (string.IsNullOrWhiteSpace(request.PublicKey))
            return new SendStatus { Success = false, Message = "Public key is empty." };

        int updated = await db.Rooms
            .Where(r => r.Id == roomId
                     && r.AccepterId == userId
                     && r.Status == RoomStatus.PendingHandshake)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.AccepterPublicKey, request.PublicKey)
                .SetProperty(r => r.Status, RoomStatus.Active),
                context.CancellationToken);

        if (updated == 0)
            return new SendStatus { Success = false, Message = "Room not found, already accepted, or closed." };

        var requesterId = await db.Rooms
           .Where(r => r.Id == roomId)
           .Select(r => r.RequesterId)
           .FirstOrDefaultAsync(context.CancellationToken);

        if (requesterId != Guid.Empty)
        {
            await broker.CreateRoomQueuesAsync(roomId, requesterId, userId, context.CancellationToken);

            contactEvents.Notify(requesterId, new ContactEvent
            {
                NewRoomAccept = new IncomeNewRoomAccept
                {
                    RoomId = roomId.ToString(),
                    PublicKey = request.PublicKey
                }
            });
        }

        return new SendStatus { Success = true };
    }

    public override async Task<GetAcceptedRoomsResponse> GetAcceptedRooms(GetAcceptedRoomsRequest request, ServerCallContext context)
    {
        var userId = await GetUserIdOrNullAsync(request.Auth)
            ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid or expired token."));

        var roomIds = request.RoomsId
            .Select(id => Guid.TryParse(id, out var guid) ? guid : Guid.Empty)
            .Where(guid => guid != Guid.Empty)
            .Distinct()
            .ToList();

        if (roomIds.Count == 0)
        {
            return new GetAcceptedRoomsResponse();
        }

        var rooms = await db.Rooms
            .Where(r => r.RequesterId == userId && roomIds.Contains(r.Id))
            .Select(r => new
            {
                r.Id,
                r.Status,
                r.AccepterPublicKey
            })
            .ToListAsync(context.CancellationToken);

        var response = new GetAcceptedRoomsResponse();

        foreach (var room in rooms)
        {
            bool isAccepted = room.Status == RoomStatus.Active && !string.IsNullOrEmpty(room.AccepterPublicKey);

            response.Data.Add(new AcceptedRoomData
            {
                Id = room.Id.ToString(),
                Accepted = isAccepted,
                PublicKey = isAccepted ? room.AccepterPublicKey! : string.Empty
            });
        }

        return response;
    }

    private async Task<List<Guid>> GetActiveContacts(Guid userId, ServerCallContext context)
    {
        return await db.Contacts
            .AsNoTracking()
            .Where(c => (c.UserAId == userId || c.UserBId == userId)
                     && c.Status == ContactStatus.Accepted)
            .Select(c => c.UserAId == userId ? c.UserBId : c.UserAId)
            .ToListAsync(context.CancellationToken);
    }

    public override async Task<SendStatus> SendMessage(MessageRequest request, ServerCallContext context)
    {
        var userId = await GetUserIdOrNullAsync(request.Auth)
            ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid or expired token."));

        if (!Guid.TryParse(request.Msg.RoomId, out var roomId))
            return new SendStatus { Success = false, Message = "Invalid room ID." };

        var room = await db.Rooms
            .AsNoTracking()
            .Where(r => r.Id == roomId
                     && (r.RequesterId == userId || r.AccepterId == userId)
                     && r.Status == RoomStatus.Active)
            .Select(r => new { r.RequesterId, r.AccepterId })
            .FirstOrDefaultAsync(context.CancellationToken);

        if (room is null)
            return new SendStatus { Success = false, Message = "Room is not active or does not exist." };

        request.Msg.Id = Guid.NewGuid().ToString();
        request.Msg.SentAt = Timestamp.FromDateTime(DateTime.UtcNow);

        Guid recipientId = room.RequesterId == userId ? room.AccepterId : room.RequesterId;
        try
        {
            await broker.PublishMessageAsync(roomId, recipientId, request.Msg, context.CancellationToken);
        }
        catch (PublishException)
        {
            return new SendStatus { Success = false, Message = "Internal error (broker did not confirm message delivery)." };
        }

        return new SendStatus { Success = true };
    }

    public override async Task SubscribeOnMessages(
        IAsyncStreamReader<SubscribeRoomClientMessage> requestStream,
        IServerStreamWriter<Message> responseStream,
        ServerCallContext context)
    {
        if (!await requestStream.MoveNext(context.CancellationToken) ||
            requestStream.Current.PayloadCase != SubscribeRoomClientMessage.PayloadOneofCase.Init)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Expected init message."));
        }

        var init = requestStream.Current.Init;

        var session = await sessions.ValidateAccessTokenAsync(init.Auth?.Token)
            ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid or expired token."));
        var userId = session.UserId;

        if (!Guid.TryParse(init.RoomId, out var roomId))
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid room ID."));

        var room = await db.Rooms
            .AsNoTracking()
            .Where(r => r.Id == roomId
                     && (r.RequesterId == userId || r.AccepterId == userId))
            .Select(r => new { r.Status, r.RequesterId, r.RequesterClosed, r.AccepterClosed })
            .FirstOrDefaultAsync(context.CancellationToken);

        if (room is null)
            throw new RpcException(new Status(StatusCode.NotFound, "Room not found or access denied."));

        bool isUserClosed = room.RequesterId == userId ? room.RequesterClosed : room.AccepterClosed;

        bool canSubscribe = room.Status == RoomStatus.Active
                            || (room.Status == RoomStatus.Closed && !isUserClosed);

        if (!canSubscribe)
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Room is not active or already closed by you."));

        using var sessionCts = sessions.BindStreamToSession(session, context.CancellationToken);
        var sessionCt = sessionCts.Token;

        using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCt);
        var streamCt = streamCts.Token;

        Func<ulong, Task>? ackFunc = null;

        var ackTask = Task.Run(async () =>
            {
                try
                {
                    while (await requestStream.MoveNext(streamCt))
                    {
                        if (requestStream.Current.PayloadCase == SubscribeRoomClientMessage.PayloadOneofCase.Ack
                            && ackFunc is not null)
                        {
                            await ackFunc(requestStream.Current.Ack.UpToDeliveryTag);
                        }
                    }
                }
                catch (OperationCanceledException) { }
                finally
                {
                    streamCts.Cancel();
                }
            }, CancellationToken.None);

        try
        {
            await foreach (var (msg, ackAsync) in broker.ConsumeMessagesAsync(roomId, userId, streamCt))
            {
                ackFunc ??= ackAsync;
                await responseStream.WriteAsync(msg, streamCt);
            }
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException) when (sessionCt.IsCancellationRequested)
        {
            throw new RpcException(new Status(StatusCode.Unauthenticated, "Session expired or revoked."));
        }
        catch (OperationCanceledException)
        {
            if (ackTask.IsFaulted)
                throw new RpcException(new Status(StatusCode.Unavailable, "Message stream interrupted. Please reconnect."));
        }
        catch (RpcException)
        {
            throw;
        }
        catch (Exception)
        {
            if (!context.CancellationToken.IsCancellationRequested)
            {
                throw new RpcException(new Status(StatusCode.Unavailable, "Message stream interrupted. Please reconnect."));
            }
        }
        finally
        {
            streamCts.Cancel();
            try
            {
                await ackTask;
            }
            catch { }
        }
    }

    public override async Task<SendStatus> CloseRoom(RoomActionRequest request, ServerCallContext context)
    {
        var userId = await GetUserIdOrNullAsync(request.Auth)
            ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid or expired token."));

        if (!Guid.TryParse(request.RoomId, out var roomId))
            return new SendStatus { Success = false, Message = "Invalid room ID." };

        var room = await db.Rooms
            .AsNoTracking()
            .Where(r => r.Id == roomId && (r.RequesterId == userId || r.AccepterId == userId))
            .Select(r => new { r.Id, r.Status, r.RequesterId, r.AccepterId, r.RequesterClosed, r.AccepterClosed })
            .FirstOrDefaultAsync(context.CancellationToken);

        if (room is null)
            return new SendStatus { Success = true, Message = "Room not found." };

        bool isRequester = room.RequesterId == userId;
        Guid peerId = isRequester ? room.AccepterId : room.RequesterId;

        if (isRequester)
        {
            await db.Rooms
                .Where(r => r.Id == roomId && !r.RequesterClosed)
                .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, RoomStatus.Closed)
                .SetProperty(r => r.RequesterClosed, true),
                context.CancellationToken);
        }
        else
        {
            await db.Rooms
                .Where(r => r.Id == roomId && !r.AccepterClosed)
                .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, RoomStatus.Closed)
                .SetProperty(r => r.AccepterClosed, true),
                context.CancellationToken);
        }

        int deletedRows = await db.Rooms
            .Where(r => r.Id == roomId && r.RequesterClosed && r.AccepterClosed)
            .ExecuteDeleteAsync(context.CancellationToken);

        try
        {
            if (deletedRows > 0)
            {
                await broker.DeleteRoomQueuesAsync(roomId, room.RequesterId, room.AccepterId, context.CancellationToken);
            }
            else
            {
                await broker.DeleteUserQueueAsync(roomId, userId, context.CancellationToken);
                contactEvents.Notify(peerId, new ContactEvent
                {
                    RoomWasClosed = new RoomWasClosed { RoomId = roomId.ToString() }
                });
            }
        }
        catch
        {
        }

        return new SendStatus { Success = true };
    }
}