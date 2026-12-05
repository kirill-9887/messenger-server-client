namespace Messenger.Server.Entities
{
    public class User
    {
        public Guid Id { get; set; }
        public required string Login { get; set; }
        public required string PasswordHash { get; set; }
        public DateTime RegisteredAtUtc { get; set; } = DateTime.UtcNow;
        public ICollection<Contact> OutContactRequests { get; set; } = [];
        public ICollection<Contact> InContactRequests { get; set; } = [];
        public ICollection<Session> Sessions { get; set; } = [];
    }
}
