using Messenger.Server.Data;
using Messenger.Server.Entities;
using Messenger.ServiceContracts;
using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;

namespace Messenger.Server.Services
{
    public class SessionManager(AppDbContext db) : MessengerService.MessengerServiceBase
    {
        private static readonly TimeSpan AccessTokenDuration = TimeSpan.FromMinutes(15);
        private static readonly TimeSpan RefreshTokenDuration = TimeSpan.FromDays(30);

        public async Task<(string AccessToken, string RefreshToken)> AddSession(Guid userId)
        {
            if (userId == Guid.Empty)
            {
                throw new InvalidOperationException("Empty guid.");
            }

            var now = DateTime.UtcNow;
            var session = new Session
            {
                UserId = userId,
                AccessToken = GenerateToken(),
                AccessTokenExpiresAtUtc = now.Add(AccessTokenDuration),
                RefreshToken = GenerateToken(),
                RefreshTokenExpiresAtUtc = now.Add(RefreshTokenDuration),
                SignedInAtUtc = now
            };
            db.Sessions.Add(session);

            await db.SaveChangesAsync();

            return (session.AccessToken, session.RefreshToken);
        }

        public async Task<Guid?> TryGetUserId(string accessToken)
        {
            var now = DateTime.UtcNow;
            var userId = await db.Sessions
                .Where(s => s.AccessToken == accessToken && s.AccessTokenExpiresAtUtc > DateTime.UtcNow)
                .Select(s => (Guid?)s.UserId)
                .FirstOrDefaultAsync();
            return userId;
        }

        public async Task<string?> RefreshToken(string refreshToken)
        {
            var now = DateTime.UtcNow;

            var session = await db.Sessions
                .FirstOrDefaultAsync(s => s.RefreshToken == refreshToken);

            if (session is null || session.RefreshTokenExpiresAtUtc <= now)
            {
                return null;
            }

            session.AccessToken = GenerateToken();
            session.AccessTokenExpiresAtUtc = now.Add(AccessTokenDuration);

            await db.SaveChangesAsync();

            return session.AccessToken;
        }

        public async Task CloseSession(string accessToken)
        {
            await db.Sessions
                .Where(s => s.AccessToken == accessToken)
                .ExecuteDeleteAsync();
        }

        private static string GenerateToken()
        {
            return Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        }
    }
}
