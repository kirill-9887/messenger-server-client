using Messenger.Core.Cryptography.Enums;

namespace Messenger.Server.Entities
{
    public class Room
    {
        public Guid Id { get; set; }

        public Guid RequesterId { get; set; }
        public Guid AccepterId { get; set; }

        public RoomStatus Status { get; set; } = RoomStatus.PendingHandshake;
        public bool RequesterClosed { get; set; }
        public bool AccepterClosed { get; set; }

        public CipherAlgorithm CipherAlgorithm { get; set; }
        public int KeySize { get; set; }
        public CryptMode CryptMode { get; set; }
        public PaddMode PaddingMode { get; set; }

        public string? DhP { get; set; }
        public string? DhG { get; set; }
        public string? RequesterPublicKey { get; set; }
        public string? AccepterPublicKey { get; set; }

        public void ClearHandshakeData()
        {
            DhP = null;
            DhG = null;
            RequesterPublicKey = null;
            AccepterPublicKey = null;
            Status = RoomStatus.Active;
        }
    }
}
