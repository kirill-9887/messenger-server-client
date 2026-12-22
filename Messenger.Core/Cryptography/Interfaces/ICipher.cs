namespace Messenger.Core.Cryptography.Interfaces;

public interface ICipher
{
    int BlockBytes { get; }

    int BlockBits { get; }

    void GenerateRoundKeys(ReadOnlySpan<byte> key);

    void EncryptBlock(ReadOnlySpan<byte> block, Span<byte> destination);

    void DecryptBlock(ReadOnlySpan<byte> block, Span<byte> destination);
}
