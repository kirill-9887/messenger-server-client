using Messenger.Core.Cryptography.Implementations.RC5;
using Messenger.Core.Cryptography.Implementations.Serpent;
using Messenger.Core.Cryptography.Interfaces;
using Shouldly;
using Xunit;

namespace Messenger.UnitTests;

public sealed class CipherVectorsTests
{
    public static IEnumerable<object[]> KnownVectors()
    {
        yield return
        [
            new Serpent(),
            Convert.FromHexString("80000000000000000000000000000000"),
            Convert.FromHexString("00000000000000000000000000000000"),
            Convert.FromHexString("264E5481EFF42A4606ABDA06C0BFDA3D")
        ];

        yield return
        [
            new Serpent(),
            Convert.FromHexString("8000000000000000000000000000000000000000000000000000000000000000"),
            Convert.FromHexString("00000000000000000000000000000000"),
            Convert.FromHexString("A223AA1288463C0E2BE38EBD825616C0")
        ];

        yield return
        [
            new RC5(wordSize: 32, rounds: 12),
            Convert.FromHexString("00000000000000000000000000000000"),
            Convert.FromHexString("0000000000000000"),
            Convert.FromHexString("21A5DBEE154B8F6D")
        ];

        yield return
        [
            new RC5(wordSize: 32, rounds: 12),
            Convert.FromHexString("915F4619BE41B2516355A50110A9CE91"),
            Convert.FromHexString("21A5DBEE154B8F6D"),
            Convert.FromHexString("F7C013AC5B2B8952")
        ];
    }

    [Theory]
    [MemberData(nameof(KnownVectors))]
    public void EncryptAndDecryptBlock_WithStandardTestVectors_MatchesExpectedOutput(
        ICipher cipher, byte[] key, byte[] plaintext, byte[] expectedCiphertext)
    {
        using (cipher)
        {
            cipher.GenerateRoundKeys(key);

            var ciphertext = new byte[cipher.BlockBytes];
            var decryptedPlaintext = new byte[cipher.BlockBytes];

            cipher.EncryptBlock(plaintext, ciphertext);
            cipher.DecryptBlock(ciphertext, decryptedPlaintext);

            ciphertext.ShouldBe(expectedCiphertext);
            decryptedPlaintext.ShouldBe(plaintext);
        }
    }
}