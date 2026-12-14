using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace AirPro.Core.Crypto;

/// <summary>
/// High-throughput continuous AES-128-CTR stream cipher matching OpenSSL AES_ctr128_encrypt behavior
/// (big-endian 128-bit counter increment, persistent keystream offset across packets).
/// Uses batched ECB keystream generation (4 KB / 256 AES blocks per CNG call) and SIMD XOR.
/// </summary>
public sealed class AesCtrCipher : IDisposable
{
    private const int BatchBlocks = 256;
    private const int BatchBytes = BatchBlocks * 16; // 4096 bytes per bulk AES-NI call

    private readonly Aes _aes;
    private readonly byte[] _counterBatch = new byte[BatchBytes];
    private readonly byte[] _keystreamBatch = new byte[BatchBytes];
    private ulong _ctrHi;
    private ulong _ctrLo;
    private int _ksPos;
    private int _ksLen;

    public AesCtrCipher(ReadOnlySpan<byte> key16, ReadOnlySpan<byte> iv16)
    {
        _aes = Aes.Create();
        _aes.Mode = CipherMode.ECB;
        _aes.Padding = PaddingMode.None;
        _aes.Key = key16.ToArray();
        _ctrHi = BinaryPrimitives.ReadUInt64BigEndian(iv16.Slice(0, 8));
        _ctrLo = BinaryPrimitives.ReadUInt64BigEndian(iv16.Slice(8, 8));
        _ksPos = 0;
        _ksLen = 0;
    }

    public void ProcessBytes(ReadOnlySpan<byte> input, Span<byte> output)
    {
        int len = input.Length;
        if (len == 0) return;

        int offset = 0;
        while (offset < len)
        {
            if (_ksPos == _ksLen)
            {
                int remaining = len - offset;
                int blocksNeeded = Math.Min(BatchBlocks, (remaining + 15) >> 4);
                GenerateKeystreamBatch(blocksNeeded);
            }

            int chunk = Math.Min(len - offset, _ksLen - _ksPos);
            XorSimd(
                input.Slice(offset, chunk),
                _keystreamBatch.AsSpan(_ksPos, chunk),
                output.Slice(offset, chunk));

            _ksPos += chunk;
            offset += chunk;
        }
    }

    public void ProcessInPlace(Span<byte> data)
    {
        ProcessBytes(data, data);
    }

    private void GenerateKeystreamBatch(int blockCount)
    {
        int byteCount = blockCount << 4;
        Span<byte> ctrSpan = _counterBatch.AsSpan(0, byteCount);
        ulong hi = _ctrHi;
        ulong lo = _ctrLo;

        for (int off = 0; off < byteCount; off += 16)
        {
            BinaryPrimitives.WriteUInt64BigEndian(ctrSpan.Slice(off, 8), hi);
            BinaryPrimitives.WriteUInt64BigEndian(ctrSpan.Slice(off + 8, 8), lo);
            if (++lo == 0) hi++;
        }

        _ctrHi = hi;
        _ctrLo = lo;

        _aes.TryEncryptEcb(ctrSpan, _keystreamBatch.AsSpan(0, byteCount), PaddingMode.None, out _);
        _ksPos = 0;
        _ksLen = byteCount;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void XorSimd(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> dst)
    {
        int len = a.Length;
        int i = 0;

        if (Vector.IsHardwareAccelerated && len >= Vector<byte>.Count)
        {
            int vecSize = Vector<byte>.Count;
            ref byte rA = ref MemoryMarshal.GetReference(a);
            ref byte rB = ref MemoryMarshal.GetReference(b);
            ref byte rD = ref MemoryMarshal.GetReference(dst);

            int vecLimit = len - vecSize;
            for (; i <= vecLimit; i += vecSize)
            {
                var va = Unsafe.ReadUnaligned<Vector<byte>>(ref Unsafe.Add(ref rA, i));
                var vb = Unsafe.ReadUnaligned<Vector<byte>>(ref Unsafe.Add(ref rB, i));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref rD, i), va ^ vb);
            }
        }

        if (len - i >= sizeof(ulong))
        {
            ref byte rA = ref MemoryMarshal.GetReference(a);
            ref byte rB = ref MemoryMarshal.GetReference(b);
            ref byte rD = ref MemoryMarshal.GetReference(dst);

            for (; i <= len - sizeof(ulong); i += sizeof(ulong))
            {
                ulong ua = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref rA, i));
                ulong ub = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref rB, i));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref rD, i), ua ^ ub);
            }
        }

        for (; i < len; i++)
        {
            dst[i] = (byte)(a[i] ^ b[i]);
        }
    }

    public void Dispose()
    {
        _aes.Dispose();
    }
}

/// <summary>
/// Derives AirPlay Mirroring video AES-128-CTR cipher and decrypts RAOP audio AES-128-CBC packets.
/// </summary>
public static class StreamCrypto
{
    public static AesCtrCipher CreateMirrorVideoCipher(ReadOnlySpan<byte> aesKey16, ulong streamConnectionId)
    {
        string connId = streamConnectionId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        byte[] keyLabel = Encoding.ASCII.GetBytes($"AirPlayStreamKey{connId}");
        byte[] ivLabel = Encoding.ASCII.GetBytes($"AirPlayStreamIV{connId}");

        byte[] keyInput = new byte[keyLabel.Length + 16];
        Buffer.BlockCopy(keyLabel, 0, keyInput, 0, keyLabel.Length);
        aesKey16.CopyTo(keyInput.AsSpan(keyLabel.Length));
        byte[] derivedKey = SHA512.HashData(keyInput);

        byte[] ivInput = new byte[ivLabel.Length + 16];
        Buffer.BlockCopy(ivLabel, 0, ivInput, 0, ivLabel.Length);
        aesKey16.CopyTo(ivInput.AsSpan(ivLabel.Length));
        byte[] derivedIv = SHA512.HashData(ivInput);

        return new AesCtrCipher(derivedKey.AsSpan(0, 16), derivedIv.AsSpan(0, 16));
    }

    /// <summary>
    /// Decrypts a RAOP audio packet payload using AES-128-CBC (zero-allocation using .NET 10 TryDecryptCbc).
    /// Per Apple RAOP specification, any trailing bytes (&lt; 16 bytes) remain unencrypted.
    /// </summary>
    public static void DecryptAudioPacket(Aes cachedAes, ReadOnlySpan<byte> aesIv16, ReadOnlySpan<byte> input, Span<byte> output)
    {
        int fullBlocks = (input.Length / 16) * 16;
        if (fullBlocks > 0)
        {
            cachedAes.TryDecryptCbc(input.Slice(0, fullBlocks), aesIv16, output.Slice(0, fullBlocks), out _, PaddingMode.None);
        }
        int remainder = input.Length - fullBlocks;
        if (remainder > 0)
        {
            input.Slice(fullBlocks, remainder).CopyTo(output.Slice(fullBlocks, remainder));
        }
    }

    public static void DecryptAudioPacket(ReadOnlySpan<byte> aesKey16, ReadOnlySpan<byte> aesIv16, ReadOnlySpan<byte> input, Span<byte> output)
    {
        using var aes = Aes.Create();
        aes.Key = aesKey16.ToArray();
        DecryptAudioPacket(aes, aesIv16, input, output);
    }
}
