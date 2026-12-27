using Messenger.Core.Cryptography.Enums;
using Messenger.Core.Cryptography.Implementations;
using Messenger.Core.Cryptography.Implementations.RC5;
using Messenger.Core.Cryptography.Implementations.Serpent;
using Messenger.Core.Cryptography.Interfaces;
using Shouldly;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace Messenger.UnitTests;

public sealed class CipherCombinationsTests
{
    public static IEnumerable<object[]> AllCipherCombinations()
    {
        foreach (var algo in Enum.GetValues<CipherAlgorithm>())
        {
            foreach (var keySizeBits in algo.GetAvailableKeySizesBits())
            {
                var keySizeBytes = keySizeBits / 8;
                foreach (var mode in Enum.GetValues<CryptMode>())
                {
                    foreach (var padding in Enum.GetValues<PaddMode>())
                    {
                        yield return [algo, keySizeBytes, mode, padding];
                    }
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(AllCipherCombinations))]
    public void EncryptAndDecrypt_AllCombinations_RestoresOriginalPlaintext(
        CipherAlgorithm algo, int keySizeBytes, CryptMode mode, PaddMode padding)
    {
        var key = RandomNumberGenerator.GetBytes(keySizeBytes);

        using var cipherA = InitCipher(algo, key);
        using var cipherB = InitCipher(algo, key);

        var originalText = "Test message.";
        var plaintext = Encoding.UTF8.GetBytes(originalText);

        var encryptor = new SymmetricEncryptor(cipherA, mode, padding, null);

        if (mode != CryptMode.ECB)
            encryptor.IV.ShouldNotBeEmpty();

        var ciphertext = encryptor.EncryptBytes(plaintext);

        var decryptor = new SymmetricEncryptor(cipherB, mode, padding, encryptor.IV);
        var decrypted = decryptor.DecryptBytes(ciphertext);

        Encoding.UTF8.GetString(decrypted, 0, plaintext.Length).ShouldBe(originalText);
    }

    private static ICipher InitCipher(CipherAlgorithm algo, byte[] key)
    {
        ICipher cipher = algo.IsRC5()
            ? new RC5(algo.GetWordSizeBits(), algo.GetRoundsCount())
            : new Serpent();

        cipher.GenerateRoundKeys(key);
        return cipher;
    }
}