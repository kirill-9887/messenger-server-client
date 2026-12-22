namespace Messenger.Server.Entities
{
    public class Contact
    {
        public Guid Id { get; set; }
        public Guid UserAId { get; set; }
        public Guid UserBId { get; set; }
        public Guid RequesterId { get; set; }
        public ContactStatus Status { get; set; } = ContactStatus.Pending;
        public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

        public User UserA { get; set; } = null!;
        public User UserB { get; set; } = null!;

        public static (Guid A, Guid B) NormalizePair(Guid u1, Guid u2)
            => u1.CompareTo(u2) < 0 ? (u1, u2) : (u2, u1);
    }
}
