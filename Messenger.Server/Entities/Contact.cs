namespace Messenger.Server.Entities
{
    public class Contact
    {
        public Guid Id { get; set; }
        public required Guid RequesterId { get; set; }
        public User Requester { get; set; } = null!;

        public required Guid AddresseeId { get; set; }
        public User Addressee { get; set; } = null!;

        public ContactStatus Status { get; set; } = ContactStatus.Pending;
        public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    }
}
