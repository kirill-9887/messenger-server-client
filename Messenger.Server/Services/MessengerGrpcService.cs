using Grpc.Core;
using Isopoh.Cryptography.Argon2;
using Messenger.Server.Data;
using Messenger.Server.Entities;
using Messenger.ServiceContracts;
using Microsoft.EntityFrameworkCore;

namespace Messenger.Server.Services;

public class MessengerGrpcService(AppDbContext db, SessionManager sessions, ContactEventManager contactEvents) : MessengerService.MessengerServiceBase
{
    public override async Task<SendStatus> Register(AuthRequest request, ServerCallContext context)
    {
        if (string.IsNullOrWhiteSpace(request.Login))
        {
            return new SendStatus { Success = false, Message = "Login is empty." };
        }
        if (string.IsNullOrWhiteSpace(request.Password))
        {
            return new SendStatus { Success = false, Message = "Password is empty." };
        }
        if (request.Login.Length > 64)
        {
            return new SendStatus { Success = false, Message = "Login is too long (> 64 symbols)." };
        }
        var userExists = await db.Users
            .AnyAsync(u => u.Login == request.Login, context.CancellationToken);
        if (userExists)
        {
            return new SendStatus { Success = false, Message = "Login already exists." };
        }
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
        {
            return new AuthResponse { Success = false, Message = "Invalid login or password." };
        }

        bool isValid = Argon2.Verify(user.PasswordHash, request.Password);

        if (!isValid)
        {
            return new AuthResponse { Success = false, Message = "Invalid login or password." };
        }

        var tokens = await sessions.AddSession(user.Id);

        return new AuthResponse
        {
            Success = true,
            AccessToken = tokens.AccessToken,
            RefreshToken = tokens.RefreshToken,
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
        await contactEvents.NotifyAsync(addresseeId, new ContactEvent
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

                await contactEvents.NotifyAsync(requesterId, new ContactEvent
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

                await contactEvents.NotifyAsync(requesterId, new ContactEvent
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

        await contactEvents.NotifyAsync(targetUserId, new ContactEvent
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
            contactEvents.Unsubscribe(userId);
        }
    }
}