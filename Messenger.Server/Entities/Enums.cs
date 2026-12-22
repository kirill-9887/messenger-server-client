namespace Messenger.Server.Entities
{
    public enum ContactStatus
    {
        Pending = 1,
        Accepted = 2,
        Rejected = 3
    }

    public enum RoomStatus
    {
        PendingHandshake = 1,
        Active = 2,
        Closed = 3
    }
}