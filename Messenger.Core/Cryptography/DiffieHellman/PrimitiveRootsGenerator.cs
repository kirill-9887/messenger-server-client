using System.Numerics;

namespace Messenger.Core.Cryptography.DiffieHellman
{
    public static class PrimitiveRootsGenerator
    {
        public static BigInteger Gcd(BigInteger a, BigInteger b)
        {
            a = BigInteger.Abs(a);
            b = BigInteger.Abs(b);
            while (b != 0)
            {
                BigInteger temp = b;
                b = a % b;
                a = temp;
            }
            return a;
        }

        public static BigInteger ModPow(BigInteger b, BigInteger exp, BigInteger m)
        {
            if (m == 1) return 0;

            BigInteger result = 1;
            b %= m;
            if (b < 0) b += m;

            while (exp > 0)
            {
                if ((exp & 1) == 1)
                {
                    result = (result * b) % m;
                }
                b = (b * b) % m;
                exp >>= 1;
            }
            return result;
        }

        public static List<BigInteger> GetPrimeFactors(BigInteger n)
        {
            var factors = new List<BigInteger>();
            if (n <= 1) return factors;

            if (n % 2 == 0)
            {
                factors.Add(2);
                while (n % 2 == 0)
                {
                    n /= 2;
                }
            }

            for (BigInteger d = 3; d * d <= n; d += 2)
            {
                if (n % d == 0)
                {
                    factors.Add(d);
                    while (n % d == 0)
                    {
                        n /= d;
                    }
                }
            }

            if (n > 1)
            {
                factors.Add(n);
            }

            return factors;
        }

        public static BigInteger EulerPhi(BigInteger n)
        {
            BigInteger result = n;
            var primeFactors = GetPrimeFactors(n);

            foreach (var p in primeFactors)
            {
                result -= result / p;
            }
            return result;
        }

        public static bool HasPrimitiveRoots(BigInteger n)
        {
            if (n < 2) return false;
            if (n == 2 || n == 4) return true;
            if (n % 4 == 0) return false;
            if (n % 2 == 0) n /= 2;
            var oddFactors = GetPrimeFactors(n);
            return oddFactors.Count == 1;
        }

        public static BigInteger FindFirstPrimitiveRoot(BigInteger n, BigInteger phi, List<BigInteger> phiFactors)
        {
            if (n == 2) return 1;

            for (BigInteger g = 2; g < n; g++)
            {
                if (Gcd(g, n) != 1) continue;

                bool isPrimitive = true;
                foreach (var p in phiFactors)
                {
                    if (ModPow(g, phi / p, n) == 1)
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
            throw new InvalidOperationException($"No primitive root found for n = {n}.");
        }

        public static List<BigInteger> GetAllPrimitiveRoots(BigInteger n)
        {
            var roots = new List<BigInteger>();

            if (!HasPrimitiveRoots(n))
                return roots;

            BigInteger phi = EulerPhi(n);
            var phiFactors = GetPrimeFactors(phi);
            BigInteger g = FindFirstPrimitiveRoot(n, phi, phiFactors);

            roots.Add(g);
            for (BigInteger i = 2; i < phi; i++)
            {
                if (Gcd(i, phi) == 1)
                {
                    roots.Add(ModPow(g, i, n));
                }
            }

            roots.Sort();
            return roots;
        }
    }
}