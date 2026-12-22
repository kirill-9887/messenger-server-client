using Messenger.Server.Data;
using Messenger.Server.Entities;
using Microsoft.EntityFrameworkCore;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Messenger.Server.Services
{
    public record ValidatedSession(Guid SessionId, Guid UserId, DateTime AccessTokenExpiresAtUtc);

    public class SessionManager(AppDbContext db)
    {
        private static readonly TimeSpan AccessTokenDuration = TimeSpan.FromMinutes(15);
        private static readonly TimeSpan RefreshTokenDuration = TimeSpan.FromDays(30);

        private static readonly ConcurrentDictionary<Guid, ConcurrentDictionary<CancellationTokenSource, byte>> ActiveStreams = new();

        public async Task<(string AccessToken, string RefreshToken)> AddSession(Guid userId)
        {
            if (userId == Guid.Empty)
                throw new InvalidOperationException("Empty guid.");

            var now = DateTime.UtcNow;
            var accessToken = GenerateToken();
            var refreshToken = GenerateToken();

            var session = new Session
            {
                UserId = userId,
                AccessToken = HashToken(accessToken),
                AccessTokenExpiresAtUtc = now.Add(AccessTokenDuration),
                RefreshToken = HashToken(refreshToken),
                RefreshTokenExpiresAtUtc = now.Add(RefreshTokenDuration),
                SignedInAtUtc = now
            };
            db.Sessions.Add(session);

            await db.SaveChangesAsync();

            return (accessToken, refreshToken);
        }

        public async Task<ValidatedSession?> ValidateAccessTokenAsync(string? accessToken)
        {
            if (string.IsNullOrEmpty(accessToken))
                return null;

            var hash = HashToken(accessToken);
            var now = DateTime.UtcNow;

            return await db.Sessions
                .Where(s => s.AccessToken == hash && s.AccessTokenExpiresAtUtc > now)
                .Select(s => new ValidatedSession(s.Id, s.UserId, s.AccessTokenExpiresAtUtc))
                .FirstOrDefaultAsync();
        }

        public async Task<string?> RefreshTokenAsync(string? refreshToken)
        {
            if (string.IsNullOrEmpty(refreshToken))
                return null;

            var hash = HashToken(refreshToken);
            var now = DateTime.UtcNow;

            var session = await db.Sessions
                .FirstOrDefaultAsync(s => s.RefreshToken == hash);

            if (session is null || session.RefreshTokenExpiresAtUtc <= now)
                return null;

            var newAccessToken = GenerateToken();
            session.AccessToken = HashToken(newAccessToken);
            session.AccessTokenExpiresAtUtc = now.Add(AccessTokenDuration);

            await db.SaveChangesAsync();

            CancelSessionStreams(session.Id);

            return newAccessToken;
        }

        public async Task CloseSessionAsync(string? refreshToken)
        {
            if (string.IsNullOrEmpty(refreshToken))
                return;

            var hash = HashToken(refreshToken);

            var sessionIds = await db.Sessions
                .Where(s => s.RefreshToken == hash)
                .Select(s => s.Id)
                .ToListAsync();

            await db.Sessions
                .Where(s => s.RefreshToken == hash)
                .ExecuteDeleteAsync();

            foreach (var id in sessionIds)
                CancelSessionStreams(id);
        }

        public CancellationTokenSource BindStreamToSession(ValidatedSession session,
            CancellationToken requestCt)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(requestCt);
            var remaining = session.AccessTokenExpiresAtUtc - DateTime.UtcNow;

            if (remaining <= TimeSpan.Zero)
            {
                cts.Cancel();
                return cts;
            }

            cts.CancelAfter(remaining);

            var set = ActiveStreams.GetOrAdd(session.SessionId, _ => new());
            set[cts] = 0;

            cts.Token.Register(() =>
            {
                if (ActiveStreams.TryGetValue(session.SessionId, out var s))
                    s.TryRemove(cts, out _);
            });

            return cts;
        }

        private static void CancelSessionStreams(Guid sessionId)
        {
            if (ActiveStreams.TryRemove(sessionId, out var set))
            {
                foreach (var cts in set.Keys)
                {
                    try
                    {
                        cts.Cancel();
                    }
                    catch { }
                }
            }
        }

        private static string GenerateToken()
        {
            return Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        }

        private static string HashToken(string token)
        {
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        }
    }
}
