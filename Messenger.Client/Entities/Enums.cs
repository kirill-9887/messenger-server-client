namespace Messenger.Client.Entities
{
    public enum LocalRoomStatus
    {
        Pending = 1,
        Ready = 2,
        Closed = 3,
    }

    public enum MessageContentType
    {
        Text = 1,
        Image = 2,
        File = 3,
    }

    public enum MessageTransferState
    {
        Encrypting = 1,
        Uploading = 2,
        Downloading = 3,
        Decrypting = 4,
        Completed = 5,
        Canceled = 6,
        Failed = 7,
    }
}
