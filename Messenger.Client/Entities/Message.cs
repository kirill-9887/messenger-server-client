using System;

namespace Messenger.Client.Entities
{
    public class LocalMessage
    {
        public Guid Id { get; set; }
        public Guid RoomId { get; set; }

        public bool IsIncoming { get; set; }
        public MessageContentType ContentType { get; set; }
        public MessageTransferState State { get; set; }

        public string? TextContent { get; set; }

        public string? FileName { get; set; }
        public string? LocalFilePath { get; set; }
        public long EncFileSize { get; set; }
        public long? OrigFileSize { get; set; }
        public uint TotalFrags { get; set; }
        public byte[]? ReceivedBitset { get; set; }
        public byte[]? Iv { get; set; }

        public DateTime Timestamp { get; set; }

        public LocalRoom? Room { get; set; }
    }
}