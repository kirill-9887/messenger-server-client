using Messenger.Core.Cryptography.Interfaces;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Messenger.Core.Cryptography.Implementations.RC5;

public sealed class RC5 : ICipher, IDisposable
{
    private readonly ICipher _implementation;

    public int BlockBytes => _implementation.BlockBytes;

    public int BlockBits => _implementation.BlockBits;

    public RC5(int wordSize = 32, int rounds = 12)
    {
        _implementation = wordSize switch
        {
            16 => new RC5Core<ushort>(rounds, 0xB7E1, 0x9E37),
            32 => new RC5Core<uint>(rounds, 0xB7E15163, 0x9E3779B9),
            64 => new RC5Core<ulong>(rounds, 0xB7E151628AED2A6B, 0x9E3779B97F4A7C15),
            _ => throw new ArgumentOutOfRangeException(nameof(wordSize), "Permissible values ​​for w: 16, 32, or 64 bits.")
        };
    }

    private RC5(ICipher implementation)
    {
        _implementation = implementation;
    }

    public ICipher Clone() => new RC5(_implementation.Clone());

    public void GenerateRoundKeys(ReadOnlySpan<byte> key) => _implementation.GenerateRoundKeys(key);

    public void EncryptBlock(ReadOnlySpan<byte> block, Span<byte> destination) => _implementation.EncryptBlock(block, destination);

    public void DecryptBlock(ReadOnlySpan<byte> block, Span<byte> destination) => _implementation.DecryptBlock(block, destination);

    public void Dispose()
    {
        (_implementation as IDisposable)?.Dispose();
    }
}

internal sealed class RC5Core<TWord> : ICipher, IDisposable
    where TWord : unmanaged, IUnsignedNumber<TWord>, IBinaryInteger<TWord>
{
    private readonly int _rounds;
    private readonly TWord _pw;
    private readonly TWord _qw;
    private readonly TWord[] _rkeys;
    private bool _hasRoundKeys;

    private static int WordBytes => Marshal.SizeOf<TWord>();
    private static int WordBits => WordBytes * 8;

    public int BlockBytes => WordBytes * 2;
    public int BlockBits => BlockBytes * 8;

    public RC5Core(int rounds, TWord pw, TWord qw)
    {
        _rounds = rounds;
        _pw = pw;
        _qw = qw;
        _rkeys = new TWord[2 * (rounds + 1)];
    }

    private RC5Core(RC5Core<TWord> source)
    {
        _rounds = source._rounds;
        _pw = source._pw;
        _qw = source._qw;
        _rkeys = (TWord[])source._rkeys.Clone();
        _hasRoundKeys = source._hasRoundKeys;
    }

    public ICipher Clone() => new RC5Core<TWord>(this);

    public void GenerateRoundKeys(ReadOnlySpan<byte> key)
    {
        if (key.Length > 255)
            throw new ArgumentException("The key length must be between 0 and 255 bytes.", nameof(key));
        int i = 0;
        int j = 0;

        int u = WordBytes;

        int c = Math.Max(1, (key.Length + u - 1) / u);
        Span<TWord> L = stackalloc TWord[c];
        L.Clear();

        for (i = key.Length - 1; i >= 0; i--)
        {
            L[i / u] = unchecked((L[i / u] << 8) + TWord.CreateTruncating(key[i]));
        }

        _rkeys[0] = _pw;
        for (i = 1; i < _rkeys.Length; i++)
        {
            _rkeys[i] = unchecked(_rkeys[i - 1] + _qw);
        }

        i = j = 0;
        TWord a = TWord.Zero;
        TWord b = TWord.Zero;
        for (int k = 0; k < 3 * Math.Max(_rkeys.Length, c); k++)
        {
            a = _rkeys[i] = RotateLeft(unchecked(_rkeys[i] + a + b), 3);
            TWord sum = unchecked(a + b);
            b = L[j] = RotateLeft(unchecked(L[j] + sum), int.CreateTruncating(sum));
            i = (i + 1) % _rkeys.Length;
            j = (j + 1) % c;
        }

        CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(L));
        _hasRoundKeys = true;
    }

    public void EncryptBlock(ReadOnlySpan<byte> block, Span<byte> destination)
    {
        ValidateBuffers(block, destination);

        TWord a = unchecked(ReadWord(block[..WordBytes]) + _rkeys[0]);
        TWord b = unchecked(ReadWord(block[WordBytes..BlockBytes]) + _rkeys[1]);

        for (int i = 1; i <= _rounds; i++)
        {
            a = unchecked(RotateLeft(a ^ b, int.CreateTruncating(b)) + _rkeys[2 * i]);
            b = unchecked(RotateLeft(b ^ a, int.CreateTruncating(a)) + _rkeys[2 * i + 1]);
        }

        WriteWord(destination[..WordBytes], a);
        WriteWord(destination[WordBytes..BlockBytes], b);
    }

    public void DecryptBlock(ReadOnlySpan<byte> block, Span<byte> destination)
    {
        ValidateBuffers(block, destination);

        TWord a = ReadWord(block[..WordBytes]);
        TWord b = ReadWord(block[WordBytes..BlockBytes]);

        for (int i = _rounds; i >= 1; i--)
        {
            b = RotateRight(unchecked(b - _rkeys[2 * i + 1]), int.CreateTruncating(a)) ^ a;
            a = RotateRight(unchecked(a - _rkeys[2 * i]), int.CreateTruncating(b)) ^ b;
        }

        WriteWord(destination[..WordBytes], unchecked(a - _rkeys[0]));
        WriteWord(destination[WordBytes..BlockBytes], unchecked(b - _rkeys[1]));
    }

    private static TWord RotateLeft(TWord value, int offset)
    {
        int shift = offset & (WordBits - 1);
        return (value << shift) | (value >>> (WordBits - shift));
    }

    private static TWord RotateRight(TWord value, int offset)
    {
        int shift = offset & (WordBits - 1);
        return (value >>> shift) | (value << (WordBits - shift));
    }

    private static TWord ReadWord(ReadOnlySpan<byte> source)
    {
        return TWord.ReadLittleEndian(source, isUnsigned: true);
    }

    private static void WriteWord(Span<byte> destination, TWord value)
    {
        value.WriteLittleEndian(destination);
    }

    private void ValidateBuffers(ReadOnlySpan<byte> block, Span<byte> destination)
    {
        if (!_hasRoundKeys)
            throw new InvalidOperationException("Round keys have not been generated.");
        if (block.Length < BlockBytes)
            throw new ArgumentException($"The input block length must be at least {BlockBytes} bytes.", nameof(block));
        if (destination.Length < BlockBytes)
            throw new ArgumentException($"The output buffer length must be at least {BlockBytes} bytes.", nameof(destination));
    }

    public void Clear()
    {
        CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(_rkeys.AsSpan()));
        _hasRoundKeys = false;
    }

    public void Dispose()
    {
        Clear();
    }
}