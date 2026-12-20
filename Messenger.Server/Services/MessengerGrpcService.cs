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
    [GeneratedRegex(@"^[a-z0-9_]\z")]
    private static partial Regex LoginRegex();

    public override async Task<SendStatus> Register(AuthRequest request, ServerCallContext context)
    {
        if (string.IsNullOrWhiteSpace(request.Login))
            return new SendStatus { Success = false, Message = "Login is empty." };

        if (request.Login.Length > 32)
            return new SendStatus { Success = false, Message = "Login is too long (> 32 symbols)." };

        if (!LoginRegex().IsMatch(request.Login))
            return new SendStatus
            {
                Success = false,
                Message = "Login must contain only lowercase letters, digits, or underscores."
            };

        if (string.IsNullOrWhiteSpace(request.Password))
            return new SendStatus { Success = false, Message = "Password is empty." };

        var userExists = await db.Users
            .AnyAsync(u => u.Login == request.Login, context.CancellationToken);

        if (userExists)
            return new SendStatus { Success = false, Message = "Login already exists." };

        var user = new User
        {
            Login = request.Login,
            PasswordHash = Argon2.Hash(request.Password),
        };

        db.Users.Add(user);
        await db.SaveChangesAsync(context.CancellationToken);

        return new SendStatus { Success = true };
    }

    public override async Task<AuthResponse> Login(AuthRequest request, ServerCallContext context)
    {
        var user = await db.Users
            .Where(u => u.Login == request.Login)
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
        if (auth is null)
            return null;
        return await sessions.TryGetUserId(auth.Token);
    }

    public override async Task<SendStatus> SendContactRequest(OutcomeContactRequest request, ServerCallContext context)
    {
        var userId = await GetUserIdOrNullAsync(request.Auth) ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid or expired token"));
        var adresseeLogin = request.Login;
        var addresseeId = await db.Users
            .Where(u => u.Login == adresseeLogin)
            .Select(u => u.Id)
            .FirstOrDefaultAsync();

        if (addresseeId == Guid.Empty)
        {
            return new SendStatus { Success = false, Message = "Login is not exists." };
        }
        if (addresseeId == userId)
        {
            return new SendStatus { Success = false, Message = "Cannot add yourself to contacts." };
        }

        var contact = await db.Contacts
            .Where(c => (c.RequesterId == userId && c.AddresseeId == addresseeId) ||
                         (c.RequesterId == addresseeId && c.AddresseeId == userId))
            .FirstOrDefaultAsync();

        if (contact is not null)
        {
            return new SendStatus { Success = false, Message = "Login is already in contacts." };
        }

        var newContact = new Entities.Contact
        {
            RequesterId = userId,
            AddresseeId = addresseeId,
        };

        db.Contacts.Add(newContact);
        await db.SaveChangesAsync();

        var currentUser = await db.Users
            .Where(u => u.Id == userId)
            .Select(u => new { u.Id, u.Login })
            .FirstAsync(context.CancellationToken);
        contactEvents.Notify(addresseeId, new ContactEvent
        {
            Request = new IncomeContactRequest { Login = currentUser.Login }
        });

        return new SendStatus { Success = true };
    }

    public override async Task<SendStatus> SendContactAccept(OutcomeContactAccept request, ServerCallContext context)
    {
        var userId = await GetUserIdOrNullAsync(request.Auth) ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid or expired token."));
        var requesterLogin = request.Login;
        var accepted = request.Accept;

        var requesterId = await db.Users
            .Where(u => u.Login == requesterLogin)
            .Select(u => u.Id)
            .FirstOrDefaultAsync();

        if (requesterId == Guid.Empty)
        {
            return new SendStatus { Success = false, Message = "Login does not exists." };
        }

        var contact = await db.Contacts
            .Where(c => (c.RequesterId == requesterId && c.AddresseeId == userId))
            .FirstOrDefaultAsync();

        if (contact is null)
        {
            return new SendStatus { Success = false, Message = "Request does not exists." };
        }

        var currentUserLogin = await db.Users
            .Where(u => u.Id == userId)
            .Select(u => u.Login)
            .FirstAsync(context.CancellationToken);

        if (accepted)
        {
            if (contact.Status == ContactStatus.Accepted)
            {
                return new SendStatus { Success = true, Message = "Contact is already accepted." };
            }
            if (contact.Status == ContactStatus.Rejected)
            {
                return new SendStatus { Success = false, Message = "Contact is already rejected." };
            }
            if (contact.Status == ContactStatus.Pending)
            {
                contact.Status = ContactStatus.Accepted;
                contact.UpdatedAtUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(context.CancellationToken);

                contactEvents.Notify(requesterId, new ContactEvent
                {
                    Accept = new IncomeContactAccept { Login = currentUserLogin, Accept = true }
                });
            }
        }
        else
        {
            if (contact.Status == ContactStatus.Accepted)
            {
                return new SendStatus { Success = false, Message = "Contact is already accepted." };
            }
            if (contact.Status == ContactStatus.Rejected)
            {
                return new SendStatus { Success = true, Message = "Contact is already rejected." };
            }
            if (contact.Status == ContactStatus.Pending)
            {
                contact.Status = ContactStatus.Rejected;
                contact.UpdatedAtUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(context.CancellationToken);

                contactEvents.Notify(requesterId, new ContactEvent
                {
                    Accept = new IncomeContactAccept { Login = currentUserLogin, Accept = false }
                });
            }
        }
        return new SendStatus { Success = true };
    }

    public override async Task<Contacts> GetContacts(Auth request, ServerCallContext context)
    {
        var userId = await GetUserIdOrNullAsync(request)
            ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid or expired token."));

        var userContacts = await db.Contacts
            .Where(c => c.RequesterId == userId || c.AddresseeId == userId)
            .Select(c => new
            {
                c.Status,
                IsOutgoing = c.RequesterId == userId,
                OtherUserLogin = c.RequesterId == userId ? c.Addressee.Login : c.Requester.Login
            })
            .ToListAsync(context.CancellationToken);

        var response = new Contacts();

        foreach (var item in userContacts)
        {
            var stat = item.Status == ContactStatus.Accepted
                ? ContactStat.UsActive
                : item.Status == ContactStatus.Rejected
                    ? (item.IsOutgoing ? ContactStat.UsOutRejected : ContactStat.UsInRejected)
                    : (item.IsOutgoing ? ContactStat.UsOutgoing : ContactStat.UsIncoming);

            response.Contacts_.Add(new ServiceContracts.Contact
            {
                Login = item.OtherUserLogin,
                Status = stat
            });
        }

        return response;
    }

    public override async Task<SendStatus> SendContactDelete(ContactDelete request, ServerCallContext context)
    {
        var userId = await GetUserIdOrNullAsync(request.Auth)
            ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid or expired token."));

        var targetUserId = await db.Users
            .Where(u => u.Login == request.Login)
            .Select(u => u.Id)
            .FirstOrDefaultAsync(context.CancellationToken);

        if (targetUserId == Guid.Empty)
        {
            return new SendStatus { Success = false, Message = "Login does not exist." };
        }

        var contact = await db.Contacts
            .Where(c => (((c.RequesterId == userId && c.AddresseeId == targetUserId) ||
                        (c.RequesterId == targetUserId && c.AddresseeId == userId)) &&
                        c.Status == ContactStatus.Accepted)
                        ||
                        (c.RequesterId == userId && c.AddresseeId == targetUserId) &&
                        (c.Status == ContactStatus.Pending)
                        ||
                        (c.RequesterId == targetUserId && c.AddresseeId == userId) &&
                        (c.Status == ContactStatus.Rejected))
            .FirstOrDefaultAsync(context.CancellationToken);

        if (contact is null)
        {
            return new SendStatus { Success = false, Message = "Contact not found." };
        }

        db.Contacts.Remove(contact);
        await db.SaveChangesAsync(context.CancellationToken);

        var currentUserLogin = await db.Users
            .Where(u => u.Id == userId)
            .Select(u => u.Login)
            .FirstAsync(context.CancellationToken);

        contactEvents.Notify(targetUserId, new ContactEvent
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
        var userId = await GetUserIdOrNullAsync(request)
            ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid or expired token."));

        var reader = contactEvents.Subscribe(userId);

        try
        {
            var pendingRooms = await db.Rooms
                .Where(r => r.AccepterId == userId && r.Status == RoomStatus.PendingHandshake)
                .Join(db.Users,
                      room => room.RequesterId,
                      user => user.Id,
                      (room, user) => new { Room = room, RequesterLogin = user.Login })
                .ToListAsync(context.CancellationToken);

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
                }, context.CancellationToken);
            }

            var closedRoomIds = await db.Rooms
                .Where(r => r.Status == RoomStatus.Closed
                         && ((r.RequesterId == userId && !r.RequesterClosed)
                          || (r.AccepterId == userId && !r.AccepterClosed)))
                .Select(r => r.Id)
                .ToListAsync(context.CancellationToken);

            foreach (var closedRoomId in closedRoomIds)
            {
                await responseStream.WriteAsync(new ContactEvent
                {
                    RoomWasClosed = new RoomWasClosed { RoomId = closedRoomId.ToString() }
                }, context.CancellationToken);
            }

            await foreach (var contactEvent in reader.ReadAllAsync(context.CancellationToken))
            {
                await responseStream.WriteAsync(contactEvent, context.CancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            contactEvents.Unsubscribe(userId, reader);
        }
    }

    public override async Task<NewRoomOutgoingResponse> SendNewRoomRequest(NewRoomOutgoingRequest request, ServerCallContext context)
    {
        var userId = await GetUserIdOrNullAsync(request.Auth)
            ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid or expired token."));

        if (!((CipherAlgorithm)request.CipherAlgo).IsValidKeySize(request.KeySize))
        {
            return new NewRoomOutgoingResponse();
        }

        var userLogin = await db.Users
            .Where(u => u.Id == userId)
            .Select(u => u.Login)
            .FirstOrDefaultAsync(context.CancellationToken);

        var targetUserId = await db.Users
            .Where(u => u.Login == request.Login)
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
           .Where(c => (c.RequesterId == userId ||
                       c.AddresseeId == userId) &&
                       c.Status == ContactStatus.Accepted)
           .Select(c => c.RequesterId == userId ? c.AddresseeId : c.RequesterId)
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

        var userId = await GetUserIdOrNullAsync(init.Auth)
            ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "Invalid or expired token."));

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

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        var linkedToken = linkedCts.Token;

        var writeLock = new SemaphoreSlim(1, 1);
        int ackReaderStarted = 0;

        try
        {
            await broker.ConsumeMessagesAsync(
                roomId,
                userId,
                async (msg, ackUpToAsync) =>
                {
                    if (Interlocked.Exchange(ref ackReaderStarted, 1) == 0)
                    {
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                while (await requestStream.MoveNext(linkedToken))
                                {
                                    if (requestStream.Current.PayloadCase == SubscribeRoomClientMessage.PayloadOneofCase.Ack)
                                    {
                                        await ackUpToAsync(requestStream.Current.Ack.UpToDeliveryTag);
                                    }
                                }
                            }
                            catch
                            {
                                linkedCts.Cancel();
                            }
                        }, linkedToken);
                    }
                    await writeLock.WaitAsync(linkedToken);
                    try
                    {
                        await responseStream.WriteAsync(msg, linkedToken);
                    }
                    finally
                    {
                        writeLock.Release();
                    }
                },
                linkedToken);
        }
        catch (OperationCanceledException)
        {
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