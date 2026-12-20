using Messenger.Core.Cryptography.Enums;
using System;

namespace Messenger.Client.Entities
{
    public class LocalRoom
    {
        public Guid Id { get; set; }
        public required string Login { get; set; }

        public CipherAlgorithm CipherAlgorithm { get; set; }
        public int KeySize { get; set; }
        public CryptMode CryptMode { get; set; }
        public PaddMode PaddingMode { get; set; }

        public LocalRoomStatus Status { get; set; }

        public bool IsConnected { get; set; }

        public byte[]? SessionKey { get; set; }

        public string? PrivateKey { get; set; }
        public string? DhP { get; set; }
        public string? DhG { get; set; }
        public string? OtherPublicKey { get; set; }

        public void CompleteHandshake(byte[] derivedSessionKey)
        {
            SessionKey = derivedSessionKey;
            DhP = null;
            DhG = null;
            PrivateKey = null;
            OtherPublicKey = null;
            Status = LocalRoomStatus.Ready;
        }

        public void CloseRoom(bool clearKey)
        {
            if (clearKey && SessionKey != null)
            {
                Array.Clear(SessionKey, 0, SessionKey.Length);
                SessionKey = null;
            }
            Status = LocalRoomStatus.Closed;
        }
    }
}
