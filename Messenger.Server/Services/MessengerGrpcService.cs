using Grpc.Core;
using Isopoh.Cryptography.Argon2;
using Messenger.Server.Data;
using Messenger.Server.Entities;
using Messenger.ServiceContracts;
using Microsoft.EntityFrameworkCore;

namespace Messenger.Server.Services;

public class MessengerGrpcService(AppDbContext db, SessionManager sessions) : MessengerService.MessengerServiceBase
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

    private async Task<Guid?> GetUserIdOrNull(Auth? auth)
    {
        if (auth is null)
            return null;
        return await sessions.TryGetUserId(auth.Token);
    }
}