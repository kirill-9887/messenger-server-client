using Messenger.Core.Cryptography.Enums;
using Messenger.Core.Cryptography.Interfaces;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Messenger.Core.Cryptography.Implementations;

public class SymmetricEncryptor
{
    public ICipher Cipher { get; init; }
    public CryptMode Mode { get; init; }
    public PaddMode Padding { get; init; }
    private readonly int _blockSize;
    private int BufferSize { get; }
    private readonly byte[]? _iv;
    public byte[]? IV => _iv;
    private const int ParallelThresholdBytes = 64 * 1024;

    public SymmetricEncryptor(
        ICipher cipher,
        CryptMode mode,
        PaddMode padding,
        byte[]? iv,
        int bufferSize = 1024 * 1024)
    {
        Cipher = cipher;
        Mode = mode;
        Padding = padding;

        _blockSize = Cipher.BlockBytes;
        BufferSize = Math.Max(_blockSize, (bufferSize / _blockSize) * _blockSize);

        if (Mode != CryptMode.ECB && iv is not null && iv.Length != _blockSize)
        {
            throw new ArgumentException("IV size must be equal to block size", nameof(iv));
        }

        if (iv is null)
        {
            if (Mode != CryptMode.ECB)
            {
                _iv = GenerateIV(_blockSize);
            }
        }
        else
        {
            _iv = new byte[_blockSize];
            iv.CopyTo(_iv, 0);
        }
    }

    public static byte[] GenerateIV(int sizeBytes)
    {
        return RandomNumberGenerator.GetBytes(sizeBytes);
    }

    private void GetCtrCounterForBlock(ulong blockIndex, Span<byte> dest)
    {
        unchecked
        {
            switch (_blockSize)
            {
                case 16:
                    {
                        UInt128 initial = BinaryPrimitives.ReadUInt128BigEndian(_iv);
                        BinaryPrimitives.WriteUInt128BigEndian(dest, initial + blockIndex);
                        return;
                    }
                case 8:
                    {
                        ulong initial = BinaryPrimitives.ReadUInt64BigEndian(_iv);
                        BinaryPrimitives.WriteUInt64BigEndian(dest, initial + blockIndex);
                        return;
                    }
                default:
                    throw new NotSupportedException($"Block size {_blockSize} bytes is not supported.");
            }
        }
    }

    private void GetRdCounterForBlock(ulong blockIndex, Span<byte> dest)
    {
        unchecked
        {
            switch (_blockSize)
            {
                case 16:
                    {
                        UInt128 initial = BinaryPrimitives.ReadUInt128BigEndian(_iv);
                        ulong delta = BinaryPrimitives.ReadUInt64BigEndian(_iv.AsSpan(8, 8));

                        UInt128 currentCounter = initial + (UInt128)delta * blockIndex;
                        BinaryPrimitives.WriteUInt128BigEndian(dest, currentCounter);
                        return;
                    }
                case 8:
                    {
                        ulong initial = BinaryPrimitives.ReadUInt64BigEndian(_iv);
                        uint delta = BinaryPrimitives.ReadUInt32BigEndian(_iv.AsSpan(4, 4));

                        ulong currentCounter = initial + delta * blockIndex;
                        BinaryPrimitives.WriteUInt64BigEndian(dest, currentCounter);
                        return;
                    }
                default:
                    throw new NotSupportedException($"Block size {_blockSize} bytes is not supported.");
            }
        }
    }

    private static void IncrementCounter(Span<byte> counterBlock)
    {
        unchecked
        {
            switch (counterBlock.Length)
            {
                case 16:
                    {
                        UInt128 val = BinaryPrimitives.ReadUInt128BigEndian(counterBlock);
                        BinaryPrimitives.WriteUInt128BigEndian(counterBlock, val + 1);
                        return;
                    }
                case 8:
                    {
                        ulong val = BinaryPrimitives.ReadUInt64BigEndian(counterBlock);
                        BinaryPrimitives.WriteUInt64BigEndian(counterBlock, val + 1);
                        return;
                    }
                default:
                    throw new NotSupportedException($"Block size {counterBlock.Length} bytes is not supported.");
            }
        }
    }

    private void AddDelta(Span<byte> counterBlock)
    {
        unchecked
        {
            switch (_blockSize)
            {
                case 16:
                    {
                        UInt128 val = BinaryPrimitives.ReadUInt128BigEndian(counterBlock);
                        ulong delta = BinaryPrimitives.ReadUInt64BigEndian(_iv.AsSpan(8, 8));
                        BinaryPrimitives.WriteUInt128BigEndian(counterBlock, val + delta);
                        return;
                    }
                case 8:
                    {
                        ulong val = BinaryPrimitives.ReadUInt64BigEndian(counterBlock);
                        uint delta = BinaryPrimitives.ReadUInt32BigEndian(_iv.AsSpan(4, 4));
                        BinaryPrimitives.WriteUInt64BigEndian(counterBlock, val + delta);
                        return;
                    }
                default:
                    throw new NotSupportedException($"Block size {_blockSize} bytes is not supported.");
            }
        }
    }

    private void XorInplace(Span<byte> a, ReadOnlySpan<byte> b)
    {
        if (a.Length != b.Length)
        {
            throw new Exception("a.Length != b.Length in xor.");
        }
        for (int i = 0; i < a.Length; i++)
        {
            a[i] ^= b[i];
        }
    }

    public static bool CanBeParalleled(CryptMode mode, bool decrypt) => (mode, decrypt) switch
    {
        (CryptMode.ECB or CryptMode.CTR or CryptMode.RandomDelta, false) => true,
        (CryptMode.CBC or CryptMode.PCBC or CryptMode.CFB or CryptMode.OFB, false) => false,

        (CryptMode.ECB or CryptMode.CBC or CryptMode.CFB or CryptMode.CTR or CryptMode.RandomDelta, true) => true,
        (CryptMode.PCBC or CryptMode.OFB, true) => false,

        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown crypt method.")
    };

    public void EncryptBuffer(ReadOnlySpan<byte> p, Span<byte> c, Span<byte> prev)
    {
        for (int offset = 0; offset < p.Length; offset += _blockSize)
        {
            ReadOnlySpan<byte> bp = p.Slice(offset, _blockSize);
            Span<byte> bc = c.Slice(offset, _blockSize);
            switch (Mode)
            {
                case CryptMode.ECB:
                    Cipher.EncryptBlock(bp, bc);
                    break;
                case CryptMode.CBC:
                    XorInplace(prev, bp);
                    Cipher.EncryptBlock(prev, bc);
                    bc.CopyTo(prev);
                    break;
                case CryptMode.PCBC:
                    XorInplace(prev, bp);
                    Cipher.EncryptBlock(prev, bc);
                    bp.CopyTo(prev);
                    XorInplace(prev, bc);
                    break;
                case CryptMode.CFB:
                    Cipher.EncryptBlock(prev, bc);
                    XorInplace(bc, bp);
                    bc.CopyTo(prev);
                    break;
                case CryptMode.OFB:
                    Cipher.EncryptBlock(prev, bc);
                    bc.CopyTo(prev);
                    XorInplace(bc, bp);
                    break;
                case CryptMode.CTR:
                    Cipher.EncryptBlock(prev, bc);
                    XorInplace(bc, bp);
                    IncrementCounter(prev);
                    break;
                case CryptMode.RandomDelta:
                    Cipher.EncryptBlock(prev, bc);
                    XorInplace(bc, bp);
                    AddDelta(prev);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(Mode), Mode, "Unknown crypt method.");
            }
        }
    }

    public void DecryptBuffer(ReadOnlySpan<byte> c, Span<byte> p, Span<byte> prev)
    {
        for (int offset = 0; offset < p.Length; offset += _blockSize)
        {
            ReadOnlySpan<byte> bc = c.Slice(offset, _blockSize);
            Span<byte> bp = p.Slice(offset, _blockSize);
            switch (Mode)
            {
                case CryptMode.ECB:
                    Cipher.DecryptBlock(bc, bp);
                    break;
                case CryptMode.CBC:
                    Cipher.DecryptBlock(bc, bp);
                    XorInplace(bp, prev);
                    bc.CopyTo(prev);
                    break;
                case CryptMode.PCBC:
                    Cipher.DecryptBlock(bc, bp);
                    XorInplace(bp, prev);
                    bc.CopyTo(prev);
                    XorInplace(prev, bp);
                    break;
                case CryptMode.CFB:
                    Cipher.EncryptBlock(prev, bp);
                    XorInplace(bp, bc);
                    bc.CopyTo(prev);
                    break;
                case CryptMode.OFB:
                    Cipher.EncryptBlock(prev, bp);
                    bp.CopyTo(prev);
                    XorInplace(bp, bc);
                    break;
                case CryptMode.CTR:
                    Cipher.EncryptBlock(prev, bp);
                    XorInplace(bp, bc);
                    IncrementCounter(prev);
                    break;
                case CryptMode.RandomDelta:
                    Cipher.EncryptBlock(prev, bp);
                    XorInplace(bp, bc);
                    AddDelta(prev);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(Mode), Mode, "Unknown crypt method.");
            }
        }
    }

    public int AddPadding(ref byte[] buf, int length)
    {
        if (buf.Length % _blockSize != 0)
            throw new ArgumentException("Incorrect buffer size", nameof(buf));

        int padding_size = CalcPaddingSize(length);
        int total_size = length + padding_size;

        if (total_size > buf.Length)
            return total_size;

        switch (Padding)
        {
            case PaddMode.Zeros:
                buf.AsSpan(length..total_size).Clear();
                break;
            case PaddMode.AnsiX923:
                buf.AsSpan(length..(total_size - 1)).Clear();
                buf[total_size - 1] = (byte)padding_size;
                break;
            case PaddMode.Pkcs7:
                buf.AsSpan(length..total_size).Fill((byte)padding_size);
                break;
            case PaddMode.Iso10126:
                RandomNumberGenerator.Fill(buf.AsSpan(length..(total_size - 1)));
                buf[total_size - 1] = (byte)padding_size;
                break;
            default:
                throw new NotSupportedException($"Unknown padding mode: {Padding}.");
        }
        return total_size;
    }

    public int RemovePadding(ReadOnlySpan<byte> buf, int length)
    {
        if (Padding is PaddMode.Zeros)
            return length;

        if (length <= 0)
            throw new ArgumentException("Padding is empty.", nameof(length));

        int paddingSize = 0;

        switch (Padding)
        {
            case PaddMode.AnsiX923:
            case PaddMode.Pkcs7:
            case PaddMode.Iso10126:
                paddingSize = buf[length - 1];
                if (paddingSize <= 0 || paddingSize > _blockSize || paddingSize > length)
                {
                    throw new Exception("Wrong padding size.");
                }
                if (Padding is PaddMode.AnsiX923 or PaddMode.Pkcs7)
                {
                    int mustByte = Padding is PaddMode.AnsiX923 ? 0 : paddingSize;
                    for (int j = length - paddingSize; j < length - 1; j++)
                    {
                        if (buf[j] != mustByte)
                            throw new Exception("Padding integrity has been compromised.");
                    }
                }
                return length - paddingSize;
            default:
                throw new NotSupportedException("Unknown addition mode.");
        }
    }

    public int CalcPaddingSize(int len)
    {
        if (Padding == PaddMode.Zeros && len % _blockSize == 0)
            return 0;
        return _blockSize - len % _blockSize;
    }

    public async Task EncryptFileAsync(string pathIn, string pathOut,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        await using var fileIn = new FileStream(
            pathIn, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 65536, FileOptions.Asynchronous);

        await using var fileOut = new FileStream(
            pathOut, FileMode.Create, FileAccess.Write, FileShare.None,
            bufferSize: 65536, FileOptions.Asynchronous);

        long totalBytes = fileIn.Length;
        long totalBytesProcessed = 0;

        byte[] readBuf = new byte[BufferSize + _blockSize];
        byte[] writeBuf = new byte[BufferSize + _blockSize];

        byte[] prev = new byte[_blockSize];
        _iv?.CopyTo(prev, 0);

        ulong globalBlockIndex = 0;
        bool isFinalBlockWritten = false;

        while (!isFinalBlockWritten)
        {
            ct.ThrowIfCancellationRequested();

            int bytesRead = await fileIn.ReadAtLeastAsync(
                readBuf.AsMemory(0, BufferSize), BufferSize,
                throwOnEndOfStream: false, cancellationToken: ct);

            int bytesToEncrypt = bytesRead;

            if (totalBytesProcessed + bytesRead == totalBytes)
            {
                bytesToEncrypt = AddPadding(ref readBuf, bytesRead);
                isFinalBlockWritten = true;
            }

            if (bytesToEncrypt > 0)
            {
                if (CanBeParalleled(Mode, decrypt: false) && bytesToEncrypt >= ParallelThresholdBytes)
                {
                    EncryptBufferParallel(readBuf, writeBuf, bytesToEncrypt, globalBlockIndex, ct);
                }
                else
                {
                    EncryptBuffer(readBuf.AsSpan(0, bytesToEncrypt),
                        writeBuf.AsSpan(0, bytesToEncrypt), prev);
                }

                globalBlockIndex += (ulong)(bytesToEncrypt / _blockSize);

                await fileOut.WriteAsync(writeBuf.AsMemory(0, bytesToEncrypt), ct);
            }

            totalBytesProcessed += bytesRead;
            if (totalBytes > 0)
            {
                progress?.Report((double)totalBytesProcessed / totalBytes * 100.0);
            }
            else
            {
                progress?.Report(100.0);
            }
        }
    }

    private void EncryptBufferParallel(byte[] src, byte[] dest, int length,
        ulong startBlockGlobIdx, CancellationToken ct)
    {
        int totalBlocks = length / _blockSize;
        int workerCount = Environment.ProcessorCount;
        int blocksPerWorker = (totalBlocks + workerCount - 1) / workerCount;

        Parallel.For(0, workerCount, new ParallelOptions { CancellationToken = ct }, workerId =>
        {
            int firstBlockIdx = workerId * blocksPerWorker;
            int endBlockIdx = Math.Min(firstBlockIdx + blocksPerWorker, totalBlocks);
            if (firstBlockIdx >= endBlockIdx) return;

            Span<byte> localCtr = stackalloc byte[_blockSize];
            ulong curBlockGlobIdx = startBlockGlobIdx + (ulong)firstBlockIdx;

            if (Mode == CryptMode.CTR)
            {
                GetCtrCounterForBlock(curBlockGlobIdx, localCtr);
            }
            else if (Mode == CryptMode.RandomDelta)
            {
                GetRdCounterForBlock(curBlockGlobIdx, localCtr);
            }

            int byteOffset = firstBlockIdx * _blockSize;
            int byteLength = (endBlockIdx - firstBlockIdx) * _blockSize;

            EncryptBuffer(src.AsSpan(byteOffset, byteLength),
                dest.AsSpan(byteOffset, byteLength), localCtr);
        });
    }

    public async Task DecryptFileAsync(string pathIn, string pathOut,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        await using var fileIn = new FileStream(
            pathIn, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 65536, FileOptions.Asynchronous);

        await using var fileOut = new FileStream(
            pathOut, FileMode.Create, FileAccess.Write, FileShare.None,
            bufferSize: 65536, FileOptions.Asynchronous);

        long totalBytes = fileIn.Length;
        if (totalBytes % _blockSize != 0)
        {
            throw new CryptographicException("Encrypted file length is not a multiple of block size.");
        }

        long totalBytesProcessed = 0;

        byte[] readBuf = new byte[BufferSize];
        byte[] writeBuf = new byte[BufferSize];

        byte[] prev = new byte[_blockSize];
        _iv?.CopyTo(prev, 0);

        ulong bufFirstBlockIdx = 0;

        if (totalBytes == 0)
        {
            if (Padding != PaddMode.Zeros)
                throw new CryptographicException("Encrypted file cannot be empty for this padding mode.");

            progress?.Report(100.0);
            return;
        }

        while (totalBytesProcessed < totalBytes)
        {
            ct.ThrowIfCancellationRequested();

            int bytesRead = await fileIn.ReadAtLeastAsync(
                readBuf.AsMemory(0, BufferSize), BufferSize,
                throwOnEndOfStream: false, cancellationToken: ct);

            if (bytesRead == 0)
                break;

            if (CanBeParalleled(Mode, decrypt: true) && bytesRead >= ParallelThresholdBytes)
            {
                DecryptBufferParallel(readBuf, writeBuf, bytesRead, prev, bufFirstBlockIdx, ct);
            }
            else
            {
                DecryptBuffer(readBuf.AsSpan(0, bytesRead),
                    writeBuf.AsSpan(0, bytesRead), prev);
            }

            bufFirstBlockIdx += (ulong)(bytesRead / _blockSize);
            totalBytesProcessed += bytesRead;

            int bytesToWrite = bytesRead;

            if (totalBytesProcessed == totalBytes)
            {
                bytesToWrite = RemovePadding(writeBuf.AsSpan(0, bytesRead), bytesRead);
            }

            if (bytesToWrite > 0)
            {
                await fileOut.WriteAsync(writeBuf.AsMemory(0, bytesToWrite), ct);
            }

            progress?.Report((double)totalBytesProcessed / totalBytes * 100.0);
        }
    }

    private void DecryptBufferParallel(byte[] src, byte[] dest, int length,
        byte[] prev, ulong startBlockGlobIdx, CancellationToken ct)
    {
        int totalBlocks = length / _blockSize;
        int workerCount = Environment.ProcessorCount;
        int blocksPerWorker = (totalBlocks + workerCount - 1) / workerCount;

        Parallel.For(0, workerCount, new ParallelOptions { CancellationToken = ct }, workerId =>
        {
            int firstBlockIdx = workerId * blocksPerWorker;
            int endBlockIdx = Math.Min(firstBlockIdx + blocksPerWorker, totalBlocks);
            if (firstBlockIdx >= endBlockIdx) return;

            Span<byte> localPrev = stackalloc byte[_blockSize];
            ulong curBlockGlobIdx = startBlockGlobIdx + (ulong)firstBlockIdx;

            switch (Mode)
            {
                case CryptMode.ECB:
                    break;

                case CryptMode.CBC:
                case CryptMode.CFB:
                    if (firstBlockIdx == 0)
                    {
                        prev.CopyTo(localPrev);
                    }
                    else
                    {
                        src.AsSpan((firstBlockIdx - 1) * _blockSize, _blockSize).CopyTo(localPrev);
                    }
                    break;

                case CryptMode.CTR:
                    GetCtrCounterForBlock(curBlockGlobIdx, localPrev);
                    break;

                case CryptMode.RandomDelta:
                    GetRdCounterForBlock(curBlockGlobIdx, localPrev);
                    break;
            }

            int byteOffset = firstBlockIdx * _blockSize;
            int byteLength = (endBlockIdx - firstBlockIdx) * _blockSize;

            DecryptBuffer(src.AsSpan(byteOffset, byteLength),
                dest.AsSpan(byteOffset, byteLength), localPrev);
        });

        if (Mode is CryptMode.CBC or CryptMode.CFB)
        {
            src.AsSpan(length - _blockSize, _blockSize).CopyTo(prev);
        }
    }
}