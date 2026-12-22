namespace Messenger.Server.Entities
{
    public class Session
    {
        public Guid Id { get; set; }
        public required Guid UserId { get; set; }
        public User User { get; set; } = null!;

        public required string AccessToken { get; set; }
        public required DateTime AccessTokenExpiresAtUtc { get; set; }

        public required string RefreshToken { get; set; }
        public required DateTime RefreshTokenExpiresAtUtc { get; set; }

        public required DateTime SignedInAtUtc { get; set; } = DateTime.UtcNow;
    }
}