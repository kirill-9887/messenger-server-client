namespace Messenger.Core.Cryptography.Enums
{
    public enum CipherAlgorithm
    {
        RC5_16_12 = 1,
        RC5_16_16 = 2,
        RC5_16_32 = 3,

        RC5_32_12 = 4,
        RC5_32_16 = 5,
        RC5_32_32 = 6,

        RC5_64_12 = 7,
        RC5_64_16 = 8,
        RC5_64_32 = 9,

        Serpent = 10,
    }

    public static class CipherAlgorithmExtensions
    {
        public static bool IsRC5(this CipherAlgorithm algorithm) => algorithm switch
        {
            >= CipherAlgorithm.RC5_16_12 and <= CipherAlgorithm.RC5_64_32 => true,
            CipherAlgorithm.Serpent => false,
            _ => throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm, "Unknown cipher algorithm")
        };

        public static bool IsSerpent(this CipherAlgorithm algorithm) => algorithm switch
        {
            >= CipherAlgorithm.RC5_16_12 and <= CipherAlgorithm.RC5_64_32 => false,
            CipherAlgorithm.Serpent => true,
            _ => throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm, "Unknown cipher algorithm")
        };

        public static bool IsValidKeySize(this CipherAlgorithm algorithm, int keySizeBytes) => algorithm switch
        {
            >= CipherAlgorithm.RC5_16_12 and <= CipherAlgorithm.RC5_64_32 => keySizeBytes is >= 0 and <= 255,
            CipherAlgorithm.Serpent => keySizeBytes == 16 || keySizeBytes == 24 || keySizeBytes == 32,
            _ => throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm, "Unknown cipher algorithm")
        };

        public static int GetWordSizeBits(this CipherAlgorithm algorithm) => algorithm switch
        {
            CipherAlgorithm.RC5_16_12 or CipherAlgorithm.RC5_16_16 or CipherAlgorithm.RC5_16_32 => 16,
            CipherAlgorithm.RC5_32_12 or CipherAlgorithm.RC5_32_16 or CipherAlgorithm.RC5_32_32 => 32,
            CipherAlgorithm.RC5_64_12 or CipherAlgorithm.RC5_64_16 or CipherAlgorithm.RC5_64_32 => 64,
            CipherAlgorithm.Serpent => 32,
            _ => throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm, "Unknown cipher algorithm")
        };

        public static int GetRoundsCount(this CipherAlgorithm algorithm) => algorithm switch
        {
            CipherAlgorithm.RC5_16_12 or CipherAlgorithm.RC5_32_12 or CipherAlgorithm.RC5_64_12 => 12,
            CipherAlgorithm.RC5_16_16 or CipherAlgorithm.RC5_32_16 or CipherAlgorithm.RC5_64_16 => 16,
            CipherAlgorithm.RC5_16_32 or CipherAlgorithm.RC5_32_32 or CipherAlgorithm.RC5_64_32 => 32,
            CipherAlgorithm.Serpent => 32,
            _ => throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm, "Unknown cipher algorithm")
        };

        public static IReadOnlyList<int> GetAvailableKeySizesBytes(this CipherAlgorithm algorithm) => algorithm switch
        {
            >= CipherAlgorithm.RC5_16_12 and <= CipherAlgorithm.RC5_16_32 => new[] { 8, 16, 32 },
            >= CipherAlgorithm.RC5_32_12 and <= CipherAlgorithm.RC5_64_32 => new[] { 8, 16, 24, 32 },
            CipherAlgorithm.Serpent => new[] { 16, 24, 32 },
            _ => throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm, "Unknown cipher algorithm")
        };

        public static IReadOnlyList<int> GetAvailableKeySizesBits(this CipherAlgorithm algorithm) => algorithm switch
        {
            >= CipherAlgorithm.RC5_16_12 and <= CipherAlgorithm.RC5_16_32 => new[] { 64, 128, 256 },
            >= CipherAlgorithm.RC5_32_12 and <= CipherAlgorithm.RC5_64_32 => new[] { 64, 128, 192, 256 },
            CipherAlgorithm.Serpent => new[] { 128, 192, 256 },

            _ => throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm, "Unknown cipher algorithm")
        };
    }
}