using Messenger.Core.Cryptography.DiffieHellman;
using System.Numerics;
using System.Security.Cryptography;

public class DiffieHellman
{
    public BigInteger P { get; }
    public BigInteger G { get; }
    public BigInteger PrivateKey { get; }
    public BigInteger PublicKey { get; }
    public BigInteger SharedSecret { get; private set; }

    public DiffieHellman(BigInteger p, BigInteger g, BigInteger? privateKey = null)
    {
        P = p;
        G = g;
        PrivateKey = privateKey ?? RandomBigInteger(2, p - 2);
        PublicKey = PrimitiveRootsGenerator.ModPow(G, PrivateKey, P);
    }

    public void ComputeSharedSecret(BigInteger otherPublicKey)
    {
        if (otherPublicKey <= 1 || otherPublicKey >= P - 1)
            throw new ArgumentException("Incorrect other public key.");

        SharedSecret = PrimitiveRootsGenerator.ModPow(otherPublicKey, PrivateKey, P);
    }

    public byte[] DeriveSymmetricKey(int keySizeBytes)
    {
        if (keySizeBytes <= 0 || keySizeBytes > 32)
            throw new ArgumentOutOfRangeException(nameof(keySizeBytes), $"Key size must be in (0, 32] bytes (current: {keySizeBytes}).");

        byte[] secretBytes = SharedSecret.ToByteArray(isUnsigned: true, isBigEndian: true);
        byte[] hash = SHA256.HashData(secretBytes);
        byte[] symmetricKey = new byte[keySizeBytes];
        Array.Copy(hash, 0, symmetricKey, 0, keySizeBytes);

        return symmetricKey;
    }

    private static BigInteger RandomBigInteger(BigInteger min, BigInteger max)
    {
        if (min > max)
            throw new ArgumentException("min must be less than or equal to max");
        if (min == max)
            return min;

        var range = max - min + 1;
        int byteCount = range.GetByteCount(isUnsigned: true);
        byte[] bytes = new byte[byteCount];
        BigInteger result;

        do
        {
            RandomNumberGenerator.Fill(bytes);
            result = new BigInteger(bytes, isUnsigned: true);
        } while (result >= range);

        return min + result;
    }

    private static bool IsProbablePrime(BigInteger n, double minProbability = 0.99999, int? roundsCount = null)
    {
        if (minProbability < 0.5 || minProbability >= 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(minProbability), "Probability must be in range [0.5, 1.0)");
        }
        if (n <= 1)
        {
            return false;
        }
        if (n <= 3)
        {
            return true;
        }
        if (n.IsEven)
        {
            return false;
        }

        double errorAllowed = 1.0 - minProbability;
        double singleRoundError = 0.25;
        int k = roundsCount ?? (int)Math.Ceiling(Math.Log(errorAllowed) / Math.Log(singleRoundError));

        for (int i = 0; i < k; ++i)
        {
            BigInteger a = RandomBigInteger(2, n - 2);
            if (!MillerRabinPrimalityTest(n, a))
            {
                return false;
            }
        }

        return true;
    }

    private static bool MillerRabinPrimalityTest(BigInteger n, BigInteger a)
    {
        BigInteger d = n - 1;
        BigInteger s = 0;

        while (d.IsEven)
        {
            d >>= 1;
            ++s;
        }

        BigInteger x = PrimitiveRootsGenerator.ModPow(a, d, n);
        if (x == 1 || x == n - 1)
        {
            return true;
        }

        for (BigInteger r = 1; r < s; ++r)
        {
            x = PrimitiveRootsGenerator.ModPow(x, 2, n);
            if (x == n - 1)
            {
                return true;
            }
            if (x == 1)
            {
                return false;
            }
        }

        return false;
    }

    public static BigInteger GenerateSafePrime(int bitLength)
    {
        int byteLength = bitLength / 8;
        var bytes = new byte[byteLength];

        while (true)
        {
            RandomNumberGenerator.Fill(bytes);
            bytes[^1] |= 0x80;
            bytes[0] |= 0x01;

            var q = new BigInteger(bytes, isUnsigned: true);
            if (!IsProbablePrime(q)) continue;

            BigInteger p = 2 * q + 1;
            if (!IsProbablePrime(p)) continue;

            return p;
        }
    }

    public static BigInteger FindPrimitiveRoot(BigInteger p)
    {
        BigInteger q = (p - 1) >> 1;
        BigInteger phi = p - 1;
        var phiFactors = new List<BigInteger> { 2, q };

        for (BigInteger g = 2; g < p; g++)
        {
            bool isPrimitive = true;
            foreach (var factor in phiFactors)
            {
                if (PrimitiveRootsGenerator.ModPow(g, phi / factor, p) == 1)
                {
                    isPrimitive = false;
                    break;
                }
            }

            if (isPrimitive)
            {
                return g;
            }
        }

        throw new InvalidOperationException($"No primitive root found for p = {p}.");
    }
}
