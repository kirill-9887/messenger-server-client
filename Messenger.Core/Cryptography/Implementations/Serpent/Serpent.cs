using Messenger.Core.Cryptography.Interfaces;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Messenger.Core.Cryptography.Implementations.Serpent;


public sealed class Serpent : ICipher, IDisposable
{
    private const int BlockSizeBytes = 16;
    private const int Rounds = 32;
    private const int SubkeyCount = 33;

    private readonly UInt128[] _roundKeys = new UInt128[SubkeyCount];
    private bool _hasRoundKeys;

    public int BlockBytes => BlockSizeBytes;
    public int BlockBits => BlockSizeBytes * 8;

    public Serpent() { }

    private Serpent(Serpent source)
    {
        _roundKeys = (UInt128[])source._roundKeys.Clone();
        _hasRoundKeys = source._hasRoundKeys;
    }

    public ICipher Clone() => new Serpent(this);

    public void GenerateRoundKeys(ReadOnlySpan<byte> key)
    {
        if (key.Length is not (16 or 24 or 32))
            throw new ArgumentException("Key length must be 128, 192, or 256 bits.", nameof(key));

        Span<byte> paddedKey = stackalloc byte[32];
        paddedKey.Clear();
        key.CopyTo(paddedKey);
        if (key.Length < 32)
        {
            paddedKey[key.Length] = 0x01;
        }

        Span<uint> w = stackalloc uint[140];
        for (int i = 0; i < 8; i++)
        {
            w[i] = BinaryPrimitives.ReadUInt32LittleEndian(paddedKey.Slice(i * 4, 4));
        }

        const uint phi = 0x9E3779B9;
        for (int i = 0; i < 132; i++)
        {
            uint raw = w[i] ^ w[i + 3] ^ w[i + 5] ^ w[i + 7] ^ phi ^ (uint)i;
            w[i + 8] = BitOperations.RotateLeft(raw, 11);
        }

        Span<uint> k = stackalloc uint[132];
        for (int i = 0; i < SubkeyCount; i++)
        {
            int sboxIndex = (Rounds + 3 - i) % 8;
            int offset = i * 4;

            ApplySBoxBitslice(
                sboxIndex,
                w[offset + 8], w[offset + 9], w[offset + 10], w[offset + 11],
                out k[offset], out k[offset + 1], out k[offset + 2], out k[offset + 3]);

            UInt128 rawSubkey = AssembleUInt128(k[offset], k[offset + 1], k[offset + 2], k[offset + 3]);
            _roundKeys[i] = Permute(rawSubkey, SerpentTables.IP);
        }

        CryptographicOperations.ZeroMemory(paddedKey);
        CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(w));
        CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(k));

        _hasRoundKeys = true;
    }

    public void EncryptBlock(ReadOnlySpan<byte> block, Span<byte> dest)
    {
        ValidateBuffers(block, dest);

        UInt128 state = BinaryPrimitives.ReadUInt128LittleEndian(block);
        state = Encrypt(state, _roundKeys);
        BinaryPrimitives.WriteUInt128LittleEndian(dest, state);
    }

    public void DecryptBlock(ReadOnlySpan<byte> block, Span<byte> dest)
    {
        ValidateBuffers(block, dest);

        UInt128 state = BinaryPrimitives.ReadUInt128LittleEndian(block);
        state = Decrypt(state, _roundKeys);
        BinaryPrimitives.WriteUInt128LittleEndian(dest, state);
    }

    private static UInt128 AssembleUInt128(uint w0, uint w1, uint w2, uint w3)
    {
        ulong lower = w0 | ((ulong)w1 << 32);
        ulong upper = w2 | ((ulong)w3 << 32);
        return new UInt128(upper, lower);
    }

    private static void DisassembleUInt128(UInt128 value, out uint w0, out uint w1, out uint w2, out uint w3)
    {
        ulong lower = (ulong)value;
        ulong upper = (ulong)(value >>> 64);
        w0 = (uint)lower;
        w1 = (uint)(lower >> 32);
        w2 = (uint)upper;
        w3 = (uint)(upper >> 32);
    }

    private void ValidateBuffers(ReadOnlySpan<byte> block, Span<byte> dest)
    {
        if (!_hasRoundKeys)
            throw new InvalidOperationException("Round keys have not been generated.");
        if (block.Length < BlockBytes)
            throw new ArgumentException($"The input block length must be at least {BlockBytes} bytes.", nameof(block));
        if (dest.Length < BlockBytes)
            throw new ArgumentException($"The output buffer length must be at least {BlockBytes} bytes.", nameof(dest));
    }

    public void Clear()
    {
        CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(_roundKeys.AsSpan()));
        _hasRoundKeys = false;
    }

    public void Dispose()
    {
        Clear();
    }

    private static UInt128 Encrypt(UInt128 plainBlock, ReadOnlySpan<UInt128> rKeys)
    {
        UInt128 block = Permute(plainBlock, SerpentTables.IP);

        for (int round = 0; round < Rounds - 1; round++)
        {
            block ^= rKeys[round];
            block = SBoxApply(block, round % 8);
            block = LinearTransform(block);
        }

        block ^= rKeys[31];
        block = SBoxApply(block, 31 % 8);
        block ^= rKeys[32];

        return Permute(block, SerpentTables.FP);
    }

    private static UInt128 Decrypt(UInt128 cipherBlock, ReadOnlySpan<UInt128> rKeys)
    {
        UInt128 block = Permute(cipherBlock, SerpentTables.IP);

        block ^= rKeys[32];
        block = SBoxApply(block, 31 % 8, inv: true);
        block ^= rKeys[31];

        for (int round = Rounds - 2; round >= 0; round--)
        {
            block = LinearTransform(block, inv: true);
            block = SBoxApply(block, round % 8, inv: true);
            block ^= rKeys[round];
        }

        return Permute(block, SerpentTables.FP);
    }

    private static UInt128 SBoxApply(UInt128 block, int sboxIdx, bool inv = false)
    {
        ReadOnlySpan<byte> sbox = inv
            ? SerpentTables.InvSBoxes[sboxIdx]
            : SerpentTables.SBoxes[sboxIdx];

        UInt128 result = UInt128.Zero;
        for (int i = 0; i < 32; i++)
        {
            int shift = i * 4;
            UInt128 sboxValue = sbox[(int)((block >>> shift) & 0xF)];
            result |= sboxValue << shift;
        }
        return result;
    }

    private static UInt128 LinearTransform(UInt128 block, bool inv = false)
    {
        UInt128 bitslice = Permute(block, SerpentTables.FP);
        DisassembleUInt128(bitslice, out uint x0, out uint x1, out uint x2, out uint x3);

        if (!inv)
        {
            x0 = BitOperations.RotateLeft(x0, 13);
            x2 = BitOperations.RotateLeft(x2, 3);
            x1 ^= x0 ^ x2;
            x3 ^= x2 ^ (x0 << 3);
            x1 = BitOperations.RotateLeft(x1, 1);
            x3 = BitOperations.RotateLeft(x3, 7);
            x0 ^= x1 ^ x3;
            x2 ^= x3 ^ (x1 << 7);
            x0 = BitOperations.RotateLeft(x0, 5);
            x2 = BitOperations.RotateLeft(x2, 22);
        }
        else
        {
            x2 = BitOperations.RotateRight(x2, 22);
            x0 = BitOperations.RotateRight(x0, 5);
            x2 ^= x3 ^ (x1 << 7);
            x0 ^= x1 ^ x3;
            x3 = BitOperations.RotateRight(x3, 7);
            x1 = BitOperations.RotateRight(x1, 1);
            x3 ^= x2 ^ (x0 << 3);
            x1 ^= x0 ^ x2;
            x2 = BitOperations.RotateRight(x2, 3);
            x0 = BitOperations.RotateRight(x0, 13);
        }

        UInt128 transformed = AssembleUInt128(x0, x1, x2, x3);
        return Permute(transformed, SerpentTables.IP);
    }

    private static UInt128 Permute(UInt128 block, ReadOnlySpan<byte> table)
    {
        UInt128 res = UInt128.Zero;
        for (int p = 0; p < 128; p++)
        {
            UInt128 bit = (block >>> table[p]) & UInt128.One;
            res |= bit << p;
        }
        return res;
    }

    private static void ApplySBoxBitslice(
        int sboxIdx,
        uint w0, uint w1, uint w2, uint w3,
        out uint k0, out uint k1, out uint k2, out uint k3)
    {
        ReadOnlySpan<byte> sbox = SerpentTables.SBoxes[sboxIdx];
        k0 = k1 = k2 = k3 = 0;

        for (int bit = 0; bit < 32; bit++)
        {
            int slice =
                (int)(((w0 >> bit) & 1) |
                     (((w1 >> bit) & 1) << 1) |
                     (((w2 >> bit) & 1) << 2) |
                     (((w3 >> bit) & 1) << 3));
            byte outNibble = sbox[slice];
            k0 |= (uint)(outNibble & 1) << bit;
            k1 |= (uint)((outNibble >> 1) & 1) << bit;
            k2 |= (uint)((outNibble >> 2) & 1) << bit;
            k3 |= (uint)((outNibble >> 3) & 1) << bit;
        }
    }
}