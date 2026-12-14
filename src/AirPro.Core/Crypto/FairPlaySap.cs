using System.Buffers.Binary;

namespace AirPro.Core.Crypto;

/// <summary>
/// Implements Apple FairPlay SAP v3 handshake (/fp-setup) and AES stream key decryption
/// required for iOS/iPadOS AirPlay Screen Mirroring and Audio sessions.
/// </summary>
public sealed class FairPlaySap
{
    private static readonly byte[][] ReplyMessage =
    {
        new byte[] { 0x46,0x50,0x4c,0x59,0x03,0x01,0x02,0x00,0x00,0x00,0x00,0x82,0x02,0x00,0x0f,0x9f,0x3f,0x9e,0x0a,0x25,0x21,0xdb,0xdf,0x31,0x2a,0xb2,0xbf,0xb2,0x9e,0x8d,0x23,0x2b,0x63,0x76,0xa8,0xc8,0x18,0x70,0x1d,0x22,0xae,0x93,0xd8,0x27,0x37,0xfe,0xaf,0x9d,0xb4,0xfd,0xf4,0x1c,0x2d,0xba,0x9d,0x1f,0x49,0xca,0xaa,0xbf,0x65,0x91,0xac,0x1f,0x7b,0xc6,0xf7,0xe0,0x66,0x3d,0x21,0xaf,0xe0,0x15,0x65,0x95,0x3e,0xab,0x81,0xf4,0x18,0xce,0xed,0x09,0x5a,0xdb,0x7c,0x3d,0x0e,0x25,0x49,0x09,0xa7,0x98,0x31,0xd4,0x9c,0x39,0x82,0x97,0x34,0x34,0xfa,0xcb,0x42,0xc6,0x3a,0x1c,0xd9,0x11,0xa6,0xfe,0x94,0x1a,0x8a,0x6d,0x4a,0x74,0x3b,0x46,0xc3,0xa7,0x64,0x9e,0x44,0xc7,0x89,0x55,0xe4,0x9d,0x81,0x55,0x00,0x95,0x49,0xc4,0xe2,0xf7,0xa3,0xf6,0xd5,0xba },
        new byte[] { 0x46,0x50,0x4c,0x59,0x03,0x01,0x02,0x00,0x00,0x00,0x00,0x82,0x02,0x01,0xcf,0x32,0xa2,0x57,0x14,0xb2,0x52,0x4f,0x8a,0xa0,0xad,0x7a,0xf1,0x64,0xe3,0x7b,0xcf,0x44,0x24,0xe2,0x00,0x04,0x7e,0xfc,0x0a,0xd6,0x7a,0xfc,0xd9,0x5d,0xed,0x1c,0x27,0x30,0xbb,0x59,0x1b,0x96,0x2e,0xd6,0x3a,0x9c,0x4d,0xed,0x88,0xba,0x8f,0xc7,0x8d,0xe6,0x4d,0x91,0xcc,0xfd,0x5c,0x7b,0x56,0xda,0x88,0xe3,0x1f,0x5c,0xce,0xaf,0xc7,0x43,0x19,0x95,0xa0,0x16,0x65,0xa5,0x4e,0x19,0x39,0xd2,0x5b,0x94,0xdb,0x64,0xb9,0xe4,0x5d,0x8d,0x06,0x3e,0x1e,0x6a,0xf0,0x7e,0x96,0x56,0x16,0x2b,0x0e,0xfa,0x40,0x42,0x75,0xea,0x5a,0x44,0xd9,0x59,0x1c,0x72,0x56,0xb9,0xfb,0xe6,0x51,0x38,0x98,0xb8,0x02,0x27,0x72,0x19,0x88,0x57,0x16,0x50,0x94,0x2a,0xd9,0x46,0x68,0x8a },
        new byte[] { 0x46,0x50,0x4c,0x59,0x03,0x01,0x02,0x00,0x00,0x00,0x00,0x82,0x02,0x02,0xc1,0x69,0xa3,0x52,0xee,0xed,0x35,0xb1,0x8c,0xdd,0x9c,0x58,0xd6,0x4f,0x16,0xc1,0x51,0x9a,0x89,0xeb,0x53,0x17,0xbd,0x0d,0x43,0x36,0xcd,0x68,0xf6,0x38,0xff,0x9d,0x01,0x6a,0x5b,0x52,0xb7,0xfa,0x92,0x16,0xb2,0xb6,0x54,0x82,0xc7,0x84,0x44,0x11,0x81,0x21,0xa2,0xc7,0xfe,0xd8,0x3d,0xb7,0x11,0x9e,0x91,0x82,0xaa,0xd7,0xd1,0x8c,0x70,0x63,0xe2,0xa4,0x57,0x55,0x59,0x10,0xaf,0x9e,0x0e,0xfc,0x76,0x34,0x7d,0x16,0x40,0x43,0x80,0x7f,0x58,0x1e,0xe4,0xfb,0xe4,0x2c,0xa9,0xde,0xdc,0x1b,0x5e,0xb2,0xa3,0xaa,0x3d,0x2e,0xcd,0x59,0xe7,0xee,0xe7,0x0b,0x36,0x29,0xf2,0x2a,0xfd,0x16,0x1d,0x87,0x73,0x53,0xdd,0xb9,0x9a,0xdc,0x8e,0x07,0x00,0x6e,0x56,0xf8,0x50,0xce },
        new byte[] { 0x46,0x50,0x4c,0x59,0x03,0x01,0x02,0x00,0x00,0x00,0x00,0x82,0x02,0x03,0x90,0x01,0xe1,0x72,0x7e,0x0f,0x57,0xf9,0xf5,0x88,0x0d,0xb1,0x04,0xa6,0x25,0x7a,0x23,0xf5,0xcf,0xff,0x1a,0xbb,0xe1,0xe9,0x30,0x45,0x25,0x1a,0xfb,0x97,0xeb,0x9f,0xc0,0x01,0x1e,0xbe,0x0f,0x3a,0x81,0xdf,0x5b,0x69,0x1d,0x76,0xac,0xb2,0xf7,0xa5,0xc7,0x08,0xe3,0xd3,0x28,0xf5,0x6b,0xb3,0x9d,0xbd,0xe5,0xf2,0x9c,0x8a,0x17,0xf4,0x81,0x48,0x7e,0x3a,0xe8,0x63,0xc6,0x78,0x32,0x54,0x22,0xe6,0xf7,0x8e,0x16,0x6d,0x18,0xaa,0x7f,0xd6,0x36,0x25,0x8b,0xce,0x28,0x72,0x6f,0x66,0x1f,0x73,0x88,0x93,0xce,0x44,0x31,0x1e,0x4b,0xe6,0xc0,0x53,0x51,0x93,0xe5,0xef,0x72,0xe8,0x68,0x62,0x33,0x72,0x9c,0x22,0x7d,0x82,0x0c,0x99,0x94,0x45,0xd8,0x92,0x46,0xc8,0xc3,0x59 }
    };

    private static readonly byte[] FpHeader = { 0x46, 0x50, 0x4c, 0x59, 0x03, 0x01, 0x04, 0x00, 0x00, 0x00, 0x00, 0x14 };

    private static readonly byte[] IndexMangle = { 0x01, 0x02, 0x04, 0x08, 0x10, 0x20, 0x40, 0x80, 0x1B, 0x36, 0x6C };
    private static readonly byte[] InitialSessionKey = { 0xDC, 0xDC, 0xF3, 0xB9, 0x0B, 0x74, 0xDC, 0xFB, 0x86, 0x7F, 0xF7, 0x60, 0x16, 0x72, 0x90, 0x51 };
    private static readonly byte[] StaticSource1 = { 0xFA, 0x9C, 0xAD, 0x4D, 0x4B, 0x68, 0x26, 0x8C, 0x7F, 0xF3, 0x88, 0x99, 0xDE, 0x92, 0x2E, 0x95, 0x1E };
    private static readonly byte[] StaticSource2 =
    {
        0xEC, 0x4E, 0x27, 0x5E, 0xFD, 0xF2, 0xE8, 0x30, 0x97, 0xAE, 0x70, 0xFB, 0xE0, 0x00, 0x3F, 0x1C,
        0x39, 0x80, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x10, 0x09, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00
    };

    private static readonly byte[] DefaultSap =
    {
        0x00, 0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79,
        0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79,
        0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79,
        0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79, 0x79,
        0x79, 0x79, 0x79, 0x79, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x02, 0x03, 0x02, 0x53,
        0x00, 0x01, 0xcc, 0x34, 0x2a, 0x5e, 0x5b, 0x1a, 0x67, 0x73, 0xc2, 0x0e, 0x21, 0xb8, 0x22, 0x4d,
        0xf8, 0x62, 0x48, 0x18, 0x64, 0xef, 0x81, 0x0a, 0xae, 0x2e, 0x37, 0x03, 0xc8, 0x81, 0x9c, 0x23,
        0x53, 0x9d, 0xe5, 0xf5, 0xd7, 0x49, 0xbc, 0x5b, 0x7a, 0x26, 0x6c, 0x49, 0x62, 0x83, 0xce, 0x7f,
        0x03, 0x93, 0x7a, 0xe1, 0xf6, 0x16, 0xde, 0x0c, 0x15, 0xff, 0x33, 0x8c, 0xca, 0xff, 0xb0, 0x9e,
        0xaa, 0xbb, 0xe4, 0x0f, 0x5d, 0x5f, 0x55, 0x8f, 0xb9, 0x7f, 0x17, 0x31, 0xf8, 0xf7, 0xda, 0x60,
        0xa0, 0xec, 0x65, 0x79, 0xc3, 0x3e, 0xa9, 0x83, 0x12, 0xc3, 0xb6, 0x71, 0x35, 0xa6, 0x69, 0x4f,
        0xf8, 0x23, 0x05, 0xd9, 0xba, 0x5c, 0x61, 0x5f, 0xa2, 0x54, 0xd2, 0xb1, 0x83, 0x45, 0x83, 0xce,
        0xe4, 0x2d, 0x44, 0x26, 0xc8, 0x35, 0xa7, 0xa5, 0xf6, 0xc8, 0x42, 0x1c, 0x0d, 0xa3, 0xf1, 0xc7,
        0x00, 0x50, 0xf2, 0xe5, 0x17, 0xf8, 0xd0, 0xfa, 0x77, 0x8d, 0xfb, 0x82, 0x8d, 0x40, 0xc7, 0x8e,
        0x94, 0x1e, 0x1e, 0x1e
    };

    private static readonly int[] Md5Shift =
    {
        7, 12, 17, 22, 7, 12, 17, 22, 7, 12, 17, 22, 7, 12, 17, 22,
        5,  9, 14, 20, 5,  9, 14, 20, 5,  9, 14, 20, 5,  9, 14, 20,
        4, 11, 16, 23, 4, 11, 16, 23, 4, 11, 16, 23, 4, 11, 16, 23,
        6, 10, 15, 21, 6, 10, 15, 21, 6, 10, 15, 21, 6, 10, 15, 21
    };

    private byte[]? _keyMessage;

    /// <summary>
    /// Handles both stage 1 (16-byte request -> 142-byte response) and stage 2 (164-byte request -> 32-byte response)
    /// of POST /fp-setup.
    /// </summary>
    public byte[] HandleSetup(ReadOnlySpan<byte> request)
    {
        if (request.Length == 16)
        {
            if (request[4] != 0x03 || request[14] >= 4)
                throw new InvalidOperationException($"Unsupported FairPlay SAP version={request[4]} mode={request[14]}.");

            _keyMessage = null;
            int mode = request[14];
            var response = new byte[142];
            Buffer.BlockCopy(ReplyMessage[mode], 0, response, 0, 142);
            return response;
        }

        if (request.Length == 164)
        {
            if (request[4] != 0x03 || request[12] >= 4)
                throw new InvalidOperationException($"Unsupported FairPlay handshake version={request[4]} mode={request[12]}.");

            _keyMessage = request.ToArray();
            var response = new byte[32];
            Buffer.BlockCopy(FpHeader, 0, response, 0, 12);
            request.Slice(144, 20).CopyTo(response.AsSpan(12));
            return response;
        }

        throw new InvalidOperationException($"Unexpected /fp-setup payload length: {request.Length}");
    }

    /// <summary>
    /// Decrypts the 72-byte FairPlay ekey from RTSP SETUP into the 16-byte AES key.
    /// </summary>
    public byte[] DecryptKey(ReadOnlySpan<byte> encryptedKey72)
    {
        if (_keyMessage == null || _keyMessage.Length != 164)
            throw new InvalidOperationException("FairPlay SAP handshake not completed.");
        if (encryptedKey72.Length != 72)
            throw new ArgumentException("Expected 72-byte FairPlay ekey.", nameof(encryptedKey72));

        var keyOut = new byte[16];
        PlayfairDecrypt(_keyMessage, encryptedKey72, keyOut);
        return keyOut;
    }

    public static void PlayfairDecrypt(ReadOnlySpan<byte> message3, ReadOnlySpan<byte> cipherText72, Span<byte> keyOut16)
    {
        unchecked
        {
            var chunk1 = cipherText72.Slice(16, 16);
            var chunk2 = cipherText72.Slice(56, 16);
            Span<byte> blockIn = stackalloc byte[16];
            Span<byte> sapKey = stackalloc byte[16];
            var keySchedule = new uint[11, 4];

            GenerateSessionKey(DefaultSap, message3, sapKey);
            GenerateKeySchedule(sapKey, keySchedule);
            ZXor(chunk2, blockIn);
            Cycle(blockIn, keySchedule);

            for (int i = 0; i < 16; i++)
                keyOut16[i] = (byte)(blockIn[i] ^ chunk1[i]);

            XXor(keyOut16, keyOut16);
            ZXor(keyOut16, keyOut16);
        }
    }

    private static void ZXor(ReadOnlySpan<byte> input, Span<byte> output)
    {
        for (int i = 0; i < 16; i++)
            output[i] = (byte)(input[i] ^ FairPlayTables.z_key[i]);
    }

    private static void XXor(ReadOnlySpan<byte> input, Span<byte> output)
    {
        for (int i = 0; i < 16; i++)
            output[i] = (byte)(input[i] ^ FairPlayTables.x_key[i]);
    }

    private static void TXor(ReadOnlySpan<byte> input, Span<byte> output)
    {
        for (int i = 0; i < 16; i++)
            output[i] = (byte)(input[i] ^ FairPlayTables.t_key[i]);
    }

    private static void XorBlocks(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> output)
    {
        for (int i = 0; i < 16; i++)
            output[i] = (byte)(a[i] ^ b[i]);
    }

    private static int TableS1Offset(int i) => ((31 * i) % 0x28) << 8;
    private static int TableS2Offset(int i) => ((97 * i) % 144) << 8;
    private static int TableS4Offset(uint i) => (int)(((71 * i) % 144) << 8);

    private static void PermuteBlock1(Span<byte> block)
    {
        var s3 = FairPlayTables.table_s3;
        block[0] = s3[block[0]];
        block[4] = s3[0x400 + block[4]];
        block[8] = s3[0x800 + block[8]];
        block[12] = s3[0xc00 + block[12]];

        byte tmp = block[13];
        block[13] = s3[0x100 + block[9]];
        block[9] = s3[0xd00 + block[5]];
        block[5] = s3[0x900 + block[1]];
        block[1] = s3[0x500 + tmp];

        tmp = block[2];
        block[2] = s3[0xa00 + block[10]];
        block[10] = s3[0x200 + tmp];
        tmp = block[6];
        block[6] = s3[0xe00 + block[14]];
        block[14] = s3[0x600 + tmp];

        tmp = block[3];
        block[3] = s3[0xf00 + block[7]];
        block[7] = s3[0x300 + block[11]];
        block[11] = s3[0x700 + block[15]];
        block[15] = s3[0xb00 + tmp];
    }

    private static void PermuteBlock2(Span<byte> block, int round)
    {
        var s4 = FairPlayTables.table_s4;
        uint r = (uint)(round * 16);
        block[0] = s4[TableS4Offset(r + 0) + block[0]];
        block[4] = s4[TableS4Offset(r + 4) + block[4]];
        block[8] = s4[TableS4Offset(r + 8) + block[8]];
        block[12] = s4[TableS4Offset(r + 12) + block[12]];

        byte tmp = block[13];
        block[13] = s4[TableS4Offset(r + 13) + block[9]];
        block[9] = s4[TableS4Offset(r + 9) + block[5]];
        block[5] = s4[TableS4Offset(r + 5) + block[1]];
        block[1] = s4[TableS4Offset(r + 1) + tmp];

        tmp = block[2];
        block[2] = s4[TableS4Offset(r + 2) + block[10]];
        block[10] = s4[TableS4Offset(r + 10) + tmp];
        tmp = block[6];
        block[6] = s4[TableS4Offset(r + 6) + block[14]];
        block[14] = s4[TableS4Offset(r + 14) + tmp];

        tmp = block[3];
        block[3] = s4[TableS4Offset(r + 3) + block[7]];
        block[7] = s4[TableS4Offset(r + 7) + block[11]];
        block[11] = s4[TableS4Offset(r + 11) + block[15]];
        block[15] = s4[TableS4Offset(r + 15) + tmp];
    }

    private static void GenerateKeySchedule(ReadOnlySpan<byte> keyMaterial, uint[,] keySchedule)
    {
        unchecked
        {
            Span<byte> buffer = stackalloc byte[16];
            TXor(keyMaterial, buffer);
            var s1 = FairPlayTables.table_s1;
            int ti = 0;

            for (int round = 0; round < 11; round++)
            {
                keySchedule[round, 0] = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(0, 4));

                int o1 = TableS1Offset(ti);
                int o2 = TableS1Offset(ti + 1);
                int o3 = TableS1Offset(ti + 2);
                int o4 = TableS1Offset(ti + 3);
                ti += 4;

                buffer[0] ^= (byte)(s1[o1 + buffer[0x0d]] ^ IndexMangle[round]);
                buffer[1] ^= s1[o2 + buffer[0x0e]];
                buffer[2] ^= s1[o3 + buffer[0x0f]];
                buffer[3] ^= s1[o4 + buffer[0x0c]];

                uint w0 = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(0, 4));
                uint w1 = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(4, 4));
                uint w2 = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(8, 4));
                uint w3 = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(12, 4));

                keySchedule[round, 1] = w1;
                w1 ^= w0;
                keySchedule[round, 2] = w2;
                w2 ^= w1;
                keySchedule[round, 3] = w3;
                w3 ^= w2;

                BinaryPrimitives.WriteUInt32LittleEndian(buffer.Slice(4, 4), w1);
                BinaryPrimitives.WriteUInt32LittleEndian(buffer.Slice(8, 4), w2);
                BinaryPrimitives.WriteUInt32LittleEndian(buffer.Slice(12, 4), w3);
            }
        }
    }

    private static void Cycle(Span<byte> block, uint[,] keySchedule)
    {
        unchecked
        {
            var s5 = FairPlayTables.table_s5;
            var s6 = FairPlayTables.table_s6;
            var s7 = FairPlayTables.table_s7;
            var s8 = FairPlayTables.table_s8;

            for (int w = 0; w < 4; w++)
            {
                uint val = BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(w * 4, 4)) ^ keySchedule[10, w];
                BinaryPrimitives.WriteUInt32LittleEndian(block.Slice(w * 4, 4), val);
            }

            PermuteBlock1(block);

            Span<byte> keyBytes = stackalloc byte[4];
            for (int round = 0; round < 9; round++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(keyBytes, keySchedule[9 - round, 0]);
                uint ab0 = s5[block[3] ^ keyBytes[3]] ^
                           s6[block[2] ^ keyBytes[2]] ^
                           s8[block[0] ^ keyBytes[0]] ^
                           s7[block[1] ^ keyBytes[1]];
                BinaryPrimitives.WriteUInt32LittleEndian(block.Slice(0, 4), ab0);

                BinaryPrimitives.WriteUInt32LittleEndian(keyBytes, keySchedule[9 - round, 1]);
                uint ab1 = s5[block[7] ^ keyBytes[3]] ^
                           s6[block[6] ^ keyBytes[2]] ^
                           s7[block[5] ^ keyBytes[1]] ^
                           s8[block[4] ^ keyBytes[0]];
                BinaryPrimitives.WriteUInt32LittleEndian(block.Slice(4, 4), ab1);

                BinaryPrimitives.WriteUInt32LittleEndian(keyBytes, keySchedule[9 - round, 2]);
                uint ab2 = s5[block[11] ^ keyBytes[3]] ^
                           s6[block[10] ^ keyBytes[2]] ^
                           s7[block[9] ^ keyBytes[1]] ^
                           s8[block[8] ^ keyBytes[0]];
                BinaryPrimitives.WriteUInt32LittleEndian(block.Slice(8, 4), ab2);

                BinaryPrimitives.WriteUInt32LittleEndian(keyBytes, keySchedule[9 - round, 3]);
                uint ab3 = s5[block[15] ^ keyBytes[3]] ^
                           s6[block[14] ^ keyBytes[2]] ^
                           s7[block[13] ^ keyBytes[1]] ^
                           s8[block[12] ^ keyBytes[0]];
                BinaryPrimitives.WriteUInt32LittleEndian(block.Slice(12, 4), ab3);

                PermuteBlock2(block, 8 - round);
            }

            for (int w = 0; w < 4; w++)
            {
                uint val = BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(w * 4, 4)) ^ keySchedule[0, w];
                BinaryPrimitives.WriteUInt32LittleEndian(block.Slice(w * 4, 4), val);
            }
        }
    }

    private static void DecryptMessage(ReadOnlySpan<byte> messageIn, Span<byte> decryptedMessage)
    {
        unchecked
        {
            Span<byte> buffer = stackalloc byte[16];
            int mode = messageIn[12];
            var msgKey = FairPlayTables.MessageKey[mode];
            var msgIv = FairPlayTables.MessageIv[mode];
            var s2 = FairPlayTables.table_s2;
            var s9 = FairPlayTables.table_s9;
            var s10 = FairPlayTables.table_s10;

            for (int i = 0; i < 8; i++)
            {
                if (mode == 3)
                    messageIn.Slice(0x80 - 0x10 * i, 16).CopyTo(buffer);
                else
                    messageIn.Slice(0x10 * (i + 1), 16).CopyTo(buffer);

                for (int j = 0; j < 9; j++)
                {
                    int b = 0x80 - 0x10 * j;
                    buffer[0x0] = (byte)(s2[TableS2Offset(b + 0x0) + buffer[0x0]] ^ msgKey[b + 0x0]);
                    buffer[0x4] = (byte)(s2[TableS2Offset(b + 0x4) + buffer[0x4]] ^ msgKey[b + 0x4]);
                    buffer[0x8] = (byte)(s2[TableS2Offset(b + 0x8) + buffer[0x8]] ^ msgKey[b + 0x8]);
                    buffer[0xc] = (byte)(s2[TableS2Offset(b + 0xc) + buffer[0xc]] ^ msgKey[b + 0xc]);

                    byte tmp = buffer[0x0d];
                    buffer[0xd] = (byte)(s2[TableS2Offset(b + 0xd) + buffer[0x9]] ^ msgKey[b + 0xd]);
                    buffer[0x9] = (byte)(s2[TableS2Offset(b + 0x9) + buffer[0x5]] ^ msgKey[b + 0x9]);
                    buffer[0x5] = (byte)(s2[TableS2Offset(b + 0x5) + buffer[0x1]] ^ msgKey[b + 0x5]);
                    buffer[0x1] = (byte)(s2[TableS2Offset(b + 0x1) + tmp] ^ msgKey[b + 0x1]);

                    tmp = buffer[0x02];
                    buffer[0x2] = (byte)(s2[TableS2Offset(b + 0x2) + buffer[0xa]] ^ msgKey[b + 0x2]);
                    buffer[0xa] = (byte)(s2[TableS2Offset(b + 0xa) + tmp] ^ msgKey[b + 0xa]);
                    tmp = buffer[0x06];
                    buffer[0x6] = (byte)(s2[TableS2Offset(b + 0x6) + buffer[0xe]] ^ msgKey[b + 0x6]);
                    buffer[0xe] = (byte)(s2[TableS2Offset(b + 0xe) + tmp] ^ msgKey[b + 0xe]);

                    tmp = buffer[0x3];
                    buffer[0x3] = (byte)(s2[TableS2Offset(b + 0x3) + buffer[0x7]] ^ msgKey[b + 0x3]);
                    buffer[0x7] = (byte)(s2[TableS2Offset(b + 0x7) + buffer[0xb]] ^ msgKey[b + 0x7]);
                    buffer[0xb] = (byte)(s2[TableS2Offset(b + 0xb) + buffer[0xf]] ^ msgKey[b + 0xb]);
                    buffer[0xf] = (byte)(s2[TableS2Offset(b + 0xf) + tmp] ^ msgKey[b + 0xf]);

                    uint w0 = s9[0x000 + buffer[0x0]] ^ s9[0x100 + buffer[0x1]] ^ s9[0x200 + buffer[0x2]] ^ s9[0x300 + buffer[0x3]];
                    uint w1 = s9[0x000 + buffer[0x4]] ^ s9[0x100 + buffer[0x5]] ^ s9[0x200 + buffer[0x6]] ^ s9[0x300 + buffer[0x7]];
                    uint w2 = s9[0x000 + buffer[0x8]] ^ s9[0x100 + buffer[0x9]] ^ s9[0x200 + buffer[0xa]] ^ s9[0x300 + buffer[0xb]];
                    uint w3 = s9[0x000 + buffer[0xc]] ^ s9[0x100 + buffer[0xd]] ^ s9[0x200 + buffer[0xe]] ^ s9[0x300 + buffer[0xf]];

                    BinaryPrimitives.WriteUInt32LittleEndian(buffer.Slice(0, 4), w0);
                    BinaryPrimitives.WriteUInt32LittleEndian(buffer.Slice(4, 4), w1);
                    BinaryPrimitives.WriteUInt32LittleEndian(buffer.Slice(8, 4), w2);
                    BinaryPrimitives.WriteUInt32LittleEndian(buffer.Slice(12, 4), w3);
                }

                buffer[0x0] = s10[(0x0 << 8) + buffer[0x0]];
                buffer[0x4] = s10[(0x4 << 8) + buffer[0x4]];
                buffer[0x8] = s10[(0x8 << 8) + buffer[0x8]];
                buffer[0xc] = s10[(0xc << 8) + buffer[0xc]];

                byte t = buffer[0x0d];
                buffer[0xd] = s10[(0xd << 8) + buffer[0x9]];
                buffer[0x9] = s10[(0x9 << 8) + buffer[0x5]];
                buffer[0x5] = s10[(0x5 << 8) + buffer[0x1]];
                buffer[0x1] = s10[(0x1 << 8) + t];

                t = buffer[0x02];
                buffer[0x2] = s10[(0x2 << 8) + buffer[0xa]];
                buffer[0xa] = s10[(0xa << 8) + t];
                t = buffer[0x06];
                buffer[0x6] = s10[(0x6 << 8) + buffer[0xe]];
                buffer[0xe] = s10[(0xe << 8) + t];

                t = buffer[0x3];
                buffer[0x3] = s10[(0x3 << 8) + buffer[0x7]];
                buffer[0x7] = s10[(0x7 << 8) + buffer[0xb]];
                buffer[0xb] = s10[(0xb << 8) + buffer[0xf]];
                buffer[0xf] = s10[(0xf << 8) + t];

                if (mode <= 2)
                {
                    if (i > 0)
                        XorBlocks(buffer, messageIn.Slice(0x10 * i, 16), decryptedMessage.Slice(0x10 * i, 16));
                    else
                        XorBlocks(buffer, msgIv, decryptedMessage.Slice(0, 16));
                }
                else
                {
                    int off = 0x70 - 0x10 * i;
                    if (i < 7)
                        XorBlocks(buffer, messageIn.Slice(off, 16), decryptedMessage.Slice(off, 16));
                    else
                        XorBlocks(buffer, msgIv, decryptedMessage.Slice(off, 16));
                }
            }
        }
    }

    private static void GenerateSessionKey(ReadOnlySpan<byte> oldSap, ReadOnlySpan<byte> messageIn, Span<byte> sessionKey)
    {
        unchecked
        {
            Span<byte> decryptedMessage = stackalloc byte[128];
            Span<byte> newSap = stackalloc byte[320];
            Span<byte> md5 = stackalloc byte[16];

            DecryptMessage(messageIn, decryptedMessage);

            StaticSource1.AsSpan().CopyTo(newSap.Slice(0x000, 0x11));
            decryptedMessage.CopyTo(newSap.Slice(0x011, 0x80));
            oldSap.Slice(0x80, 0x80).CopyTo(newSap.Slice(0x091, 0x80));
            StaticSource2.AsSpan().CopyTo(newSap.Slice(0x111, 0x2f));
            InitialSessionKey.AsSpan().CopyTo(sessionKey);

            for (int round = 0; round < 5; round++)
            {
                var blockBase = newSap.Slice(round * 64, 64);
                ModifiedMd5(blockBase, sessionKey, md5);
                SapHash(blockBase, sessionKey);

                for (int i = 0; i < 4; i++)
                {
                    uint sw = BinaryPrimitives.ReadUInt32LittleEndian(sessionKey.Slice(i * 4, 4));
                    uint mw = BinaryPrimitives.ReadUInt32LittleEndian(md5.Slice(i * 4, 4));
                    BinaryPrimitives.WriteUInt32LittleEndian(sessionKey.Slice(i * 4, 4), sw + mw);
                }
            }

            for (int i = 0; i < 16; i += 4)
            {
                (sessionKey[i], sessionKey[i + 3]) = (sessionKey[i + 3], sessionKey[i]);
                (sessionKey[i + 1], sessionKey[i + 2]) = (sessionKey[i + 2], sessionKey[i + 1]);
            }

            for (int i = 0; i < 16; i++)
                sessionKey[i] ^= 121;
        }
    }

    private static uint Rol32(uint input, int count) => (input << count) | (input >> (32 - count));

    private static void ModifiedMd5(ReadOnlySpan<byte> originalBlockIn, ReadOnlySpan<byte> keyIn, Span<byte> keyOut)
    {
        unchecked
        {
            Span<byte> blockIn = stackalloc byte[64];
            originalBlockIn.CopyTo(blockIn);
            Span<uint> blockWords = stackalloc uint[16];
            for (int k = 0; k < 16; k++)
                blockWords[k] = BinaryPrimitives.ReadUInt32LittleEndian(blockIn.Slice(k * 4, 4));

            uint k0 = BinaryPrimitives.ReadUInt32LittleEndian(keyIn.Slice(0, 4));
            uint k1 = BinaryPrimitives.ReadUInt32LittleEndian(keyIn.Slice(4, 4));
            uint k2 = BinaryPrimitives.ReadUInt32LittleEndian(keyIn.Slice(8, 4));
            uint k3 = BinaryPrimitives.ReadUInt32LittleEndian(keyIn.Slice(12, 4));

            uint A = k0, B = k1, C = k2, D = k3;
            for (int i = 0; i < 64; i++)
            {
                int j = i < 16 ? i
                    : i < 32 ? (5 * i + 1) % 16
                    : i < 48 ? (3 * i + 5) % 16
                    : (7 * i) % 16;

                uint input = ((uint)blockIn[4 * j] << 24)
                           | ((uint)blockIn[4 * j + 1] << 16)
                           | ((uint)blockIn[4 * j + 2] << 8)
                           | blockIn[4 * j + 3];

                uint sinConst = (uint)(long)((1L << 32) * Math.Abs(Math.Sin(i + 1)));
                uint Z = A + input + sinConst;

                uint mix = i < 16 ? (B & C) | (~B & D)
                         : i < 32 ? (B & D) | (C & ~D)
                         : i < 48 ? B ^ C ^ D
                         : C ^ (B | ~D);

                Z = Rol32(Z + mix, Md5Shift[i]) + B;
                uint tmp = D;
                D = C;
                C = B;
                B = Z;
                A = tmp;

                if (i == 31)
                {
                    // Synchronize bytes -> words, swap, write back to bytes (exact match to C alias)
                    for (int k = 0; k < 16; k++)
                        blockWords[k] = BinaryPrimitives.ReadUInt32LittleEndian(blockIn.Slice(k * 4, 4));

                    SwapWords(blockWords, (int)(A & 15), (int)(B & 15));
                    SwapWords(blockWords, (int)(C & 15), (int)(D & 15));
                    SwapWords(blockWords, (int)((A & (15u << 4)) >> 4), (int)((B & (15u << 4)) >> 4));
                    SwapWords(blockWords, (int)((A & (15u << 8)) >> 8), (int)((B & (15u << 8)) >> 8));
                    SwapWords(blockWords, (int)((A & (15u << 12)) >> 12), (int)((B & (15u << 12)) >> 12));

                    for (int k = 0; k < 16; k++)
                        BinaryPrimitives.WriteUInt32LittleEndian(blockIn.Slice(k * 4, 4), blockWords[k]);
                }
            }

            BinaryPrimitives.WriteUInt32LittleEndian(keyOut.Slice(0, 4), k0 + A);
            BinaryPrimitives.WriteUInt32LittleEndian(keyOut.Slice(4, 4), k1 + B);
            BinaryPrimitives.WriteUInt32LittleEndian(keyOut.Slice(8, 4), k2 + C);
            BinaryPrimitives.WriteUInt32LittleEndian(keyOut.Slice(12, 4), k3 + D);
        }
    }

    private static void SwapWords(Span<uint> words, int a, int b)
    {
        (words[a], words[b]) = (words[b], words[a]);
    }

    private static byte Rol8(byte input, int count) =>
        (byte)(((input << count) & 0xff) | ((input & 0xff) >> (8 - count)));

    private static uint Rol8x(byte input, int count) =>
        unchecked(((uint)input << count) | ((uint)input >> (8 - count)));

    private static uint WeirdRor8(byte input, int count)
    {
        if (count == 0) return 0;
        return unchecked((((uint)input >> count) & 0xff) | (((uint)input & 0xff) << (8 - count)));
    }

    private static uint WeirdRol8(byte input, int count)
    {
        if (count == 0) return 0;
        return unchecked((((uint)input << count) & 0xff) | (((uint)input & 0xff) >> (8 - count)));
    }

    private static uint WeirdRol32(byte input, int count)
    {
        if (count == 0) return 0;
        return unchecked(((uint)input << count) ^ ((uint)input >> (8 - count)));
    }

    private static void SapHash(ReadOnlySpan<byte> blockIn, Span<byte> keyOut)
    {
        unchecked
        {
            Span<uint> blockWords = stackalloc uint[16];
            for (int k = 0; k < 16; k++)
                blockWords[k] = BinaryPrimitives.ReadUInt32LittleEndian(blockIn.Slice(k * 4, 4));

            Span<byte> buffer0 = stackalloc byte[20] { 0x96, 0x5F, 0xC6, 0x53, 0xF8, 0x46, 0xCC, 0x18, 0xDF, 0xBE, 0xB2, 0xF8, 0x38, 0xD7, 0xEC, 0x22, 0x03, 0xD1, 0x20, 0x8F };
            Span<byte> buffer1 = stackalloc byte[210];
            Span<byte> buffer2 = stackalloc byte[35] { 0x43, 0x54, 0x62, 0x7A, 0x18, 0xC3, 0xD6, 0xB3, 0x9A, 0x56, 0xF6, 0x1C, 0x14, 0x3F, 0x0C, 0x1D, 0x3B, 0x36, 0x83, 0xB1, 0x39, 0x51, 0x4A, 0xAA, 0x09, 0x3E, 0xFE, 0x44, 0xAF, 0xDE, 0xC3, 0x20, 0x9D, 0x42, 0x3A };
            Span<byte> buffer3 = stackalloc byte[132];
            Span<byte> buffer4 = stackalloc byte[21] { 0xED, 0x25, 0xD1, 0xBB, 0xBC, 0x27, 0x9F, 0x02, 0xA2, 0xA9, 0x11, 0x00, 0x0C, 0xB3, 0x52, 0xC0, 0xBD, 0xE3, 0x1B, 0x49, 0xC7 };
            ReadOnlySpan<int> i0Index = stackalloc int[11] { 18, 22, 23, 0, 5, 19, 32, 31, 10, 21, 30 };

            for (int i = 0; i < 210; i++)
            {
                uint inWord = blockWords[(i % 64) >> 2];
                buffer1[i] = (byte)((inWord >> ((3 - (i % 4)) << 3)) & 0xff);
            }

            for (int i = 0; i < 840; i++)
            {
                byte x = buffer1[(int)((uint)(i - 155) % 210u)];
                byte y = buffer1[(int)((uint)(i - 57) % 210u)];
                byte z = buffer1[(int)((uint)(i - 13) % 210u)];
                byte w = buffer1[(int)((uint)i % 210u)];
                buffer1[i % 210] = (byte)((Rol8(y, 5) + (Rol8(z, 3) ^ w) - Rol8(x, 7)) & 0xff);
            }

            Garble(buffer0, buffer1, buffer2, buffer3, buffer4);

            for (int i = 0; i < 16; i++)
                keyOut[i] = 0xE1;

            for (int i = 0; i < 11; i++)
            {
                if (i == 3)
                    keyOut[i] = 0x3d;
                else
                    keyOut[i] = (byte)((keyOut[i] + buffer3[i0Index[i] * 4]) & 0xff);
            }

            for (int i = 0; i < 20; i++) keyOut[i % 16] ^= buffer0[i];
            for (int i = 0; i < 35; i++) keyOut[i % 16] ^= buffer2[i];
            for (int i = 0; i < 210; i++) keyOut[i % 16] ^= buffer1[i];

            for (int j = 0; j < 16; j++)
            {
                for (int i = 0; i < 16; i++)
                {
                    byte x = keyOut[(int)((uint)(i - 7) % 16u)];
                    byte y = keyOut[i % 16];
                    byte z = keyOut[(int)((uint)(i - 37) % 16u)];
                    byte w = keyOut[(int)((uint)(i - 177) % 16u)];
                    keyOut[i] = (byte)(Rol8(x, 1) ^ y ^ Rol8(z, 6) ^ Rol8(w, 5));
                }
            }
        }
    }

    private static void Garble(Span<byte> buffer0, Span<byte> buffer1, Span<byte> buffer2, Span<byte> buffer3, Span<byte> buffer4)
    {
        unchecked
        {
            uint tmp, tmp2, tmp3;
            uint A, B, C, D, E, M, J, G, F, H, K, R, S, T, U, V, W, X, Y, Z;

            buffer2[12] = (byte)(0x14u + ((((uint)buffer1[64] & 92u) | (((uint)buffer1[99] / 3u) & 35u)) & buffer4[(int)(Rol8x(buffer4[buffer1[206] % 21], 4) % 21u)]));
            buffer1[4] = (byte)((buffer1[99] / 5) * (buffer1[99] / 5) * 2);
            buffer2[34] = 0xb8;
            buffer1[153] ^= (byte)(buffer2[buffer1[203] % 35] * buffer2[buffer1[203] % 35] * buffer1[190]);
            buffer0[3] = (byte)(buffer0[3] - ((((uint)buffer4[buffer1[205] % 21] >> 1) & 80u) | 0xe6440u));
            buffer0[16] = 0x93;
            buffer0[13] = 0x62;
            buffer1[33] = (byte)(buffer1[33] - (buffer4[buffer1[36] % 21] & 0xf6));

            tmp2 = buffer2[buffer1[67] % 35];
            buffer2[12] = 0x07;

            tmp = buffer0[buffer1[181] % 20];
            buffer1[2] = (byte)(buffer1[2] - 3136);
            buffer0[19] = buffer4[buffer1[58] % 21];
            buffer3[0] = (byte)(92 - buffer2[buffer1[32] % 35]);
            buffer3[4] = (byte)(buffer2[buffer1[15] % 35] + 0x9e);
            buffer1[34] = (byte)(buffer1[34] + (buffer4[((buffer2[buffer1[15] % 35] + 0x9e) & 0xff) % 21] / 5));
            buffer0[19] = (byte)(buffer0[19] + 0xfffffee6u - (uint)((buffer0[buffer3[4] % 20] >> 1) & 102));

            int sh15 = (7 - (buffer4[buffer1[190] % 21] - 1)) & 7;
            buffer1[15] = (byte)((3 * (((buffer1[72] >> (buffer4[buffer1[190] % 21] & 7)) ^ (buffer1[72] << sh15)) - (3 * buffer4[buffer1[126] % 21]))) ^ buffer1[15]);
            buffer0[15] ^= (byte)(buffer2[buffer1[181] % 35] * buffer2[buffer1[181] % 35] * buffer2[buffer1[181] % 35]);
            buffer2[4] ^= (byte)(buffer1[202] / 3);

            A = (uint)(92 - buffer0[buffer3[0] % 20]);
            E = (A & 0xc6u) | (~(uint)buffer1[105] & 0xc6u) | (A & ~(uint)buffer1[105]);
            buffer2[1] = (byte)(buffer2[1] + (E * E * E));

            buffer0[19] ^= (byte)(((224 | (buffer4[buffer1[92] % 21] & 27)) * buffer2[buffer1[41] % 35]) / 3);
            buffer1[140] = (byte)(buffer1[140] + WeirdRor8(92, buffer1[5] & 7));
            buffer2[12] = (byte)(buffer2[12] + (((((~(uint)buffer1[4]) ^ buffer2[buffer1[12] % 35]) | buffer1[182]) & 192u) | (((~(uint)buffer1[4]) ^ buffer2[buffer1[12] % 35]) & buffer1[182])));
            buffer1[36] = (byte)(buffer1[36] + 125);
            buffer1[124] = (byte)Rol8x((byte)((((74 & buffer1[138]) | ((74 | buffer1[138]) & buffer0[15])) & buffer0[buffer1[43] % 20]) | (((74 & buffer1[138]) | ((74 | buffer1[138]) & buffer0[15]) | buffer0[buffer1[43] % 20]) & 95)), 4);
            buffer3[8] = (byte)(((((buffer0[buffer3[4] % 20] & 95)) & ((buffer4[buffer1[68] % 21] & 46) << 1)) | 16) ^ 92);

            A = (uint)(buffer1[177] + buffer4[buffer1[79] % 21]);
            D = (((A >> 1) | (uint)((3 * buffer1[148]) / 5)) & buffer2[1]) | ((A >> 1) & (uint)((3 * buffer1[148]) / 5));
            buffer3[12] = (byte)(uint)(-34 - (int)D);

            A = (uint)(8 - (buffer2[22] & 7));
            B = (uint)buffer1[33] >> (int)(A & 7);
            C = (uint)buffer1[33] << (buffer2[22] & 7);
            buffer2[16] = (byte)(buffer2[16] + (((uint)(buffer2[buffer3[0] % 35] & 159) | buffer0[buffer3[4] % 20] | 8u) - ((B ^ C) | 128u)));
            buffer0[14] ^= buffer2[buffer3[12] % 35];

            A = WeirdRol8(buffer4[buffer0[buffer1[201] % 20] % 21], (buffer2[buffer1[112] % 35] << 1) & 7);
            D = (uint)((buffer0[buffer1[208] % 20] & 131) | (buffer0[buffer1[164] % 20] & 124));
            buffer1[19] = (byte)(buffer1[19] + ((A & (D / 5u)) | ((A | (D / 5u)) & 37u)));

            buffer2[8] = (byte)WeirdRor8(140, ((buffer4[buffer1[45] % 21] + 92) * (buffer4[buffer1[45] % 21] + 92)) & 7);
            buffer1[190] = 56;
            buffer2[8] ^= buffer3[0];
            buffer1[53] = (byte)~((buffer0[buffer1[83] % 20] | 204) / 5);
            buffer0[13] = (byte)(buffer0[13] + buffer0[buffer1[41] % 20]);
            buffer0[10] = (byte)(((buffer2[buffer3[0] % 35] & buffer1[2]) | ((buffer2[buffer3[0] % 35] | buffer1[2]) & buffer3[12])) / 15);

            A = (uint)((((56 | (buffer4[buffer1[2] % 21] & 68)) | buffer2[buffer3[8] % 35]) & 42) | (((buffer4[buffer1[2] % 21] & 68) | 56) & buffer2[buffer3[8] % 35]));
            buffer3[16] = (byte)((A * A) + 110u);
            buffer3[20] = (byte)(202 - buffer3[16]);
            buffer3[24] = buffer1[151];
            buffer2[13] ^= buffer4[buffer3[0] % 21];

            B = (uint)(((buffer2[buffer1[179] % 35] - 38) & 177) | (buffer3[12] & 177));
            C = (uint)((buffer2[buffer1[179] % 35] - 38) & buffer3[12]);
            buffer3[28] = (byte)(30u + ((B | C) * (B | C)));
            buffer3[32] = (byte)(buffer3[28] + 62);

            A = ((uint)(buffer3[20] + (buffer3[0] & 74)) | ~(uint)buffer4[buffer3[0] % 21]) & 121u;
            B = (uint)(buffer3[20] + (buffer3[0] & 74)) & ~(uint)buffer4[buffer3[0] % 21];
            tmp3 = A | B;
            C = ((((A | B) ^ 0xffffffa6u) | buffer3[0]) & 4u) | (((A | B) ^ 0xffffffa6u) & buffer3[0]);
            buffer1[47] = (byte)((buffer2[buffer1[89] % 35] + C) ^ buffer1[47]);

            buffer3[36] = (byte)(((uint)(Rol8((byte)((tmp & 179u) + 68u), 2) & buffer0[3]) | (tmp2 & ~(uint)buffer0[3])) - 15u);
            buffer1[123] ^= 221;

            A = (uint)((buffer4[buffer3[0] % 21] / 3) - buffer2[buffer3[4] % 35]);
            C = (uint)((((buffer3[0] & 163) + 92) & 246) | (buffer3[0] & 92));
            E = ((C | buffer3[24]) & 54u) | (C & buffer3[24]);
            buffer3[40] = (byte)(A - E);

            buffer3[44] = (byte)(tmp3 ^ 81u ^ (uint)(((buffer3[0] >> 1) & 101) + 26));
            buffer3[48] = (byte)(buffer2[buffer3[4] % 35] & 27);
            buffer3[52] = 27;
            buffer3[56] = 199;

            buffer3[64] = (byte)(buffer3[4] + ((((((((uint)buffer3[40] | buffer3[24]) & 177u) | ((uint)buffer3[40] & buffer3[24])) & ((((uint)buffer4[buffer3[0] % 20] & 177u) | 176u) | ((uint)buffer4[buffer3[0] % 21] & ~3u))) | (((((uint)buffer3[40] & buffer3[24]) | (((uint)buffer3[40] | buffer3[24]) & 177u)) & 199u) | (((((uint)buffer4[buffer3[0] % 21] & 1u) + 176u) | ((uint)buffer4[buffer3[0] % 21] & ~3u)) & buffer3[56]))) & ~(uint)buffer3[52]) | buffer3[48]));

            buffer2[33] ^= buffer1[26];
            buffer1[106] ^= (byte)(buffer3[20] ^ 133);
            buffer2[30] = (byte)(((buffer3[64] / 3) - (275 | (buffer3[0] & 247))) ^ buffer0[buffer1[122] % 20]);
            buffer1[22] = (byte)((buffer2[buffer1[90] % 35] & 95) | 68);

            A = ((uint)buffer4[buffer3[36] % 21] & 184u) | ((uint)buffer2[buffer3[44] % 35] & ~184u);
            buffer2[18] = (byte)(buffer2[18] + ((A * A * A) >> 1));
            buffer2[5] = (byte)(buffer2[5] - buffer4[buffer1[92] % 21]);

            A = ((((uint)buffer1[41] & ~24u) | ((uint)buffer2[buffer1[183] % 35] & 24u)) & (uint)(buffer3[16] + 53)) | ((uint)buffer3[20] & buffer2[buffer3[20] % 35]);
            B = ((uint)buffer1[17] & ~(uint)buffer3[44]) | ((uint)buffer0[buffer1[59] % 20] & buffer3[44]);
            buffer2[18] ^= (byte)(A * B);

            A = WeirdRor8(buffer1[11], buffer2[buffer1[28] % 35] & 7) & 7u;
            B = ((((uint)buffer0[buffer1[93] % 20] & ~(uint)buffer0[14]) | ((uint)buffer0[14] & 150u)) & ~28u) | ((uint)buffer1[7] & 28u);
            uint wr = WeirdRol8(buffer2[buffer3[0] % 35], (int)A);
            buffer2[22] = (byte)(((((B | wr) & buffer2[33]) | (B & wr)) + 74u) & 0xffu);

            A = buffer4[(buffer0[buffer1[39] % 20] ^ 217) % 21];
            uint m1 = (((uint)buffer3[20] | buffer3[0]) & 214u) | ((uint)buffer3[20] & buffer3[0]);
            buffer0[15] = (byte)(buffer0[15] - ((m1 & A) | ((m1 | A) & buffer3[32])));

            B = ((((uint)buffer2[buffer1[57] % 35] & buffer0[buffer3[64] % 20]) | (((uint)buffer0[buffer3[64] % 20] | buffer2[buffer1[57] % 35]) & 95u) | ((uint)buffer3[64] & 45u) | 82u) & 32u);
            C = (((uint)buffer2[buffer1[57] % 35] & buffer0[buffer3[64] % 20]) | (((uint)buffer2[buffer1[57] % 35] | buffer0[buffer3[64] % 20]) & 95u)) & (((uint)buffer3[64] & 45u) | 82u);
            D = (uint)((buffer3[0] / 3) - (buffer3[64] | buffer1[22])) ^ (uint)(buffer3[28] + 62) ^ (B | C);
            T = buffer0[(int)((D & 0xffu) % 20u)];

            uint t68 = buffer0[buffer1[99] % 20];
            buffer3[68] = (byte)((t68 * t68 * t68 * t68) | buffer2[buffer3[64] % 35]);

            U = buffer0[buffer1[50] % 20];
            W = buffer2[buffer1[138] % 35];
            X = buffer4[buffer1[39] % 21];
            Y = buffer0[buffer1[4] % 20];
            Z = buffer4[buffer1[202] % 21];
            V = buffer0[buffer1[151] % 20];
            S = buffer2[buffer1[14] % 35];
            R = buffer0[buffer1[145] % 20];

            A = ((uint)buffer2[buffer3[68] % 35] & buffer0[buffer1[209] % 20]) | (((uint)buffer2[buffer3[68] % 35] | buffer0[buffer1[209] % 20]) & 24u);
            B = WeirdRol8(buffer4[buffer1[127] % 21], buffer2[buffer3[68] % 35] & 7);
            C = (A & buffer0[10]) | (B & ~(uint)buffer0[10]);
            D = 7u ^ ((uint)buffer4[buffer2[buffer3[36] % 35] % 21] << 1);
            buffer3[72] = (byte)((C & 71u) | (D & ~71u));

            buffer2[2] = (byte)(buffer2[2] + (((((uint)buffer0[buffer3[20] % 20] << 1) & 159u) | ((uint)buffer4[buffer1[190] % 21] & ~159u)) & (((((uint)buffer4[buffer3[64] % 21] & 110u) | ((uint)buffer0[buffer1[25] % 20] & ~110u)) & ~150u) | ((uint)buffer1[25] & 150u))));
            buffer2[14] = (byte)(buffer2[14] - (((uint)(buffer2[buffer3[20] % 35] & (buffer3[72] ^ buffer2[buffer1[100] % 35])) & ~34u) | ((uint)buffer1[97] & 34u)));
            buffer0[17] = 115;

            uint m23 = (((uint)buffer4[buffer1[17] % 21] | buffer0[buffer3[20] % 20]) & buffer3[72]) | ((uint)buffer4[buffer1[17] % 21] & buffer0[buffer3[20] % 20]);
            buffer1[23] ^= (byte)(((m23 & (uint)(buffer1[50] / 3)) | ((m23 | (uint)(buffer1[50] / 3)) & 246u)) << 1);

            buffer0[13] = (byte)((((((((uint)buffer0[buffer3[40] % 20] | buffer1[10]) & 82u) | ((uint)buffer0[buffer3[40] % 20] & buffer1[10])) & 209u) | (((uint)buffer0[buffer1[39] % 20] << 1) & 46u)) >> 1));
            buffer2[33] = (byte)(buffer2[33] - (buffer1[113] & 9));
            buffer2[28] = (byte)(buffer2[28] - (((((2u | ((uint)buffer1[110] & 222u)) >> 1) & ~223u) | ((uint)buffer3[20] & 223u))));

            J = WeirdRol8((byte)(V | Z), (int)(U & 7u));
            A = ((uint)buffer2[16] & T) | (W & ~(uint)buffer2[16]);
            B = ((uint)buffer1[33] & 17u) | (X & ~17u);
            E = ((Y | ((A + B) / 5u)) & 147u) | (Y & ((A + B) / 5u));
            uint b4Idx = (buffer3[8] + J + E) & 0xffu;
            M = ((uint)buffer3[40] & buffer4[(int)(b4Idx % 21u)]) | (((uint)buffer3[40] | buffer4[(int)(b4Idx % 21u)]) & buffer2[23]);

            uint sub48 = (uint)(buffer4[buffer3[20] % 21] - 48);
            buffer0[15] = (byte)(((sub48 & ~(uint)buffer1[184]) | (sub48 & 189u) | (189u & ~(uint)buffer1[184])) & (M * M * M));
            buffer2[22] = (byte)(buffer2[22] + buffer1[183]);
            buffer3[76] = (byte)((3 * buffer4[buffer1[1] % 21]) ^ buffer3[0]);

            A = buffer2[(int)(((buffer3[8] + (J + E)) & 0xffu) % 35u)];
            F = ((((uint)buffer4[buffer1[178] % 21] & A) | (((uint)buffer4[buffer1[178] % 21] | A) & 209u)) * buffer0[buffer1[13] % 20]) * (uint)(buffer4[buffer1[26] % 21] >> 1);
            G = (F + 0x733ffff9u) * 198u - (((F + 0x733ffff9u) * 396u + 212u) & 212u) + 85u;
            buffer3[80] = (byte)(buffer3[36] + (G ^ 148u) + ((G ^ 107u) << 1) - 127u);
            buffer3[84] = (byte)((buffer2[buffer3[64] % 35] & 245) | (buffer2[buffer3[20] % 35] & 10));

            A = (uint)(buffer0[buffer3[68] % 20] | 81);
            buffer2[18] = (byte)(buffer2[18] - (((A * A * A) & ~(uint)buffer0[15]) | ((uint)(buffer3[80] / 15) & buffer0[15])));
            buffer3[88] = (byte)(buffer3[8] + J + E - buffer0[buffer1[160] % 20] + (uint)(buffer4[buffer0[(int)(((buffer3[8] + J + E) & 255u) % 20u)] % 21] / 3));

            B = ((R ^ buffer3[72]) & ~198u) | ((S * S) & 198u);
            F = ((uint)buffer4[buffer1[69] % 21] & buffer1[172]) | (((uint)buffer4[buffer1[69] % 21] | buffer1[172]) & (buffer3[12] - B + 77u));
            buffer0[16] = (byte)(147u - (((uint)buffer3[72] & ((F & 251u) | 1u)) | (((F & 250u) | buffer3[72]) & 198u)));

            C = ((uint)buffer4[buffer1[168] % 21] & buffer0[buffer1[29] % 20] & 7u) | (((uint)buffer4[buffer1[168] % 21] | buffer0[buffer1[29] % 20]) & 6u);
            F = ((uint)buffer4[buffer1[155] % 21] & buffer1[105]) | (((uint)buffer4[buffer1[155] % 21] | buffer1[105]) & 141u);
            buffer0[3] = (byte)(buffer0[3] - buffer4[(int)(WeirdRol32((byte)F, (int)C) % 21u)]);

            buffer1[5] = (byte)(WeirdRor8(buffer0[12], (buffer0[buffer1[61] % 20] / 5) & 7) ^ (~(uint)buffer2[buffer3[84] % 35] / 5u));
            buffer1[198] = (byte)(buffer1[198] + buffer1[3]);

            A = (uint)(162 | buffer2[buffer3[64] % 35]);
            buffer1[164] = (byte)(buffer1[164] + ((A * A) / 5u));

            G = WeirdRor8(139, buffer3[80] & 7);
            uint b64 = buffer4[buffer3[64] % 21];
            C = ((b64 * b64 * b64) & 95u) | ((uint)buffer0[buffer3[40] % 20] & ~95u);
            buffer3[92] = (byte)((G & 12u) | ((uint)buffer0[buffer3[20] % 20] & 12u) | (G & buffer0[buffer3[20] % 20]) | C);

            buffer2[12] = (byte)(buffer2[12] + (((buffer1[103] & 32) | (buffer3[92] & (buffer1[103] | 60)) | 16) / 3));
            buffer3[96] = buffer1[143];
            buffer3[100] = 27;
            buffer3[104] = (byte)(((((uint)buffer3[40] & ~(uint)buffer2[8]) | ((uint)buffer1[35] & buffer2[8])) & buffer3[64]) ^ 119u);
            buffer3[108] = (byte)(238u & (((((uint)buffer3[40] & ~(uint)buffer2[8]) | ((uint)buffer1[35] & buffer2[8])) & buffer3[64]) << 1));
            buffer3[112] = (byte)((~(uint)buffer3[64] & (uint)(buffer3[84] / 3)) ^ 49u);
            buffer3[116] = (byte)(98u & ((~(uint)buffer3[64] & (uint)(buffer3[84] / 3)) << 1));

            A = ((uint)buffer1[35] & buffer2[8]) | ((uint)buffer3[40] & ~(uint)buffer2[8]);
            B = (A & buffer3[64]) | ((uint)(buffer3[84] / 3) & ~(uint)buffer3[64]);
            buffer1[143] = (byte)(buffer3[96] - ((B & (uint)(86 + ((buffer1[172] & 64) >> 1))) | (((((uint)(buffer1[172] & 65) >> 1) ^ 86u) | ((~(uint)buffer3[64] & (uint)(buffer3[84] / 3)) | ((((uint)buffer3[40] & ~(uint)buffer2[8]) | ((uint)buffer1[35] & buffer2[8])) & buffer3[64]))) & buffer3[100])));
            buffer2[29] = 162;

            A = (((uint)buffer4[buffer3[88] % 21] & 160u) | ((uint)buffer0[buffer1[125] % 20] & 95u)) >> 1;
            B = (uint)(buffer2[buffer1[149] % 35] ^ (buffer1[43] * buffer1[43]));
            buffer0[15] = (byte)(buffer0[15] + ((B & A) | ((A | B) & 115u)));

            buffer3[120] = (byte)(buffer3[64] - buffer0[buffer3[40] % 20]);
            buffer1[95] = buffer4[buffer3[20] % 21];

            int b17 = buffer2[buffer1[17] % 35];
            A = WeirdRor8(buffer2[buffer3[80] % 35], (b17 * b17 * b17) & 7);
            buffer0[7] = (byte)(buffer0[7] - (A * A));

            int b202 = buffer4[buffer1[202] % 21];
            buffer2[8] = (byte)(buffer2[8] - buffer1[184] + (b202 * b202 * b202));
            buffer0[16] = (byte)((buffer2[buffer1[102] % 35] << 1) & 132);
            buffer3[124] = (byte)((buffer4[buffer3[40] % 21] >> 1) ^ buffer3[68]);
            buffer0[7] = (byte)(buffer0[7] - (buffer0[buffer1[191] % 20] - ((((uint)buffer4[buffer1[80] % 21] << 1) & ~177u) | ((uint)buffer4[buffer4[buffer3[88] % 21] % 21] & 177u))));
            buffer0[6] = buffer0[buffer1[119] % 20];

            A = ((uint)buffer4[buffer1[190] % 21] & ~209u) | ((uint)buffer1[118] & 209u);
            B = (uint)(buffer0[buffer3[120] % 20] * buffer0[buffer3[120] % 20]);
            buffer0[12] = (byte)(((uint)(buffer0[buffer3[84] % 20] ^ (buffer2[buffer1[71] % 35] + buffer2[buffer1[15] % 35]))) & ((A & B) | ((A | B) & 27u)));

            B = ((uint)buffer1[32] & buffer2[buffer3[88] % 35]) | (((uint)buffer1[32] | buffer2[buffer3[88] % 35]) & 23u);
            D = (((uint)buffer4[buffer1[57] % 21] * 231u) & 169u) | (B & 86u);
            F = ((((uint)buffer0[buffer1[82] % 20] & ~29u) | ((uint)buffer4[buffer3[124] % 21] & 29u)) & 190u) | ((uint)buffer4[(int)((D / 5u) % 21u)] & ~190u);
            uint h0 = buffer0[buffer3[40] % 20];
            H = h0 * h0 * h0;
            K = (H & buffer1[82]) | (H & 92u) | ((uint)buffer1[82] & 92u);
            buffer3[128] = (byte)(((F & K) | ((F | K) & 192u)) ^ (D / 5u));

            buffer2[25] ^= (byte)((((uint)buffer0[buffer3[120] % 20] << 1) * buffer1[5]) - (WeirdRol8(buffer3[76], buffer4[buffer3[124] % 21] & 7) & (uint)(buffer3[20] + 110)));
        }
    }
}
