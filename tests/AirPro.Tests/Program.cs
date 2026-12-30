using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using AirPro.Core.Config;
using AirPro.Core.Crypto;
using AirPro.Core.Discovery;
using AirPro.Core.Media;
using AirPro.Core.Protocol;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

int passed = 0;
int failed = 0;

void Assert(bool condition, string message)
{
    if (!condition)
        throw new Exception($"Assertion failed: {message}");
}

async Task RunTest(string name, Func<Task> test)
{
    try
    {
        await test();
        passed++;
        Console.WriteLine($"[PASS] {name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.WriteLine($"[FAIL] {name}: {ex.Message}");
    }
}

await RunTest("BinaryPlist bplist00 round-trip", () =>
{
    var sample = new Dictionary<string, object?>
    {
        ["name"] = "AirPro Test",
        ["widthPixels"] = 2560,
        ["heightPixels"] = 1440,
        ["maxFPS"] = 120,
        ["refreshRate"] = 1.0 / 120.0,
        ["rotation"] = true,
        ["overscanned"] = false,
        ["features"] = (long)0x0000041E5A7FFFF7UL,
        ["pk"] = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 },
        ["displays"] = new List<object?>
        {
            new Dictionary<string, object?> { ["uuid"] = "abc-123", ["width"] = 2560 }
        }
    };

    byte[] bin = BinaryPlist.Serialize(sample);
    Assert(BinaryPlist.IsBinaryPlist(bin), "Magic header missing");
    var parsed = BinaryPlist.Parse(bin) as Dictionary<string, object?>;
    Assert(parsed != null, "Parsed root should be dict");
    Assert(BinaryPlist.GetString(parsed!, "name") == "AirPro Test", "name mismatch");
    Assert(BinaryPlist.GetInt64(parsed!, "widthPixels") == 2560, "width mismatch");
    Assert(BinaryPlist.GetInt64(parsed!, "features") == (long)0x0000041E5A7FFFF7UL, "features mismatch");
    Assert((bool)parsed!["rotation"]! == true, "rotation mismatch");
    Assert((bool)parsed!["overscanned"]! == false, "overscanned mismatch");
    Assert(BinaryPlist.GetBytes(parsed!, "pk")!.SequenceEqual(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }), "pk mismatch");
    return Task.CompletedTask;
});

await RunTest("Ed25519 & X25519 PairingSession cryptographic verification", () =>
{
    var serverPairing = new PairingSession();
    byte[] serverEdPub = serverPairing.HandlePairSetup(new byte[32]);
    Assert(serverEdPub.Length == 32, "Expected 32-byte Ed25519 pubkey");

    // Generate simulated iPhone X25519 keypair
    var xGen = new X25519KeyPairGenerator();
    xGen.Init(new X25519KeyGenerationParameters(new SecureRandom()));
    var clientKp = xGen.GenerateKeyPair();
    var clientPriv = (X25519PrivateKeyParameters)clientKp.Private;
    byte[] clientCurvePub = ((X25519PublicKeyParameters)clientKp.Public).GetEncoded();

    byte[] verifyReq1 = new byte[68];
    verifyReq1[0] = 1;
    Buffer.BlockCopy(clientCurvePub, 0, verifyReq1, 4, 32);

    byte[] verifyResp1 = serverPairing.HandlePairVerify(verifyReq1);
    Assert(verifyResp1.Length == 96, "Expected 96-byte pair-verify stage 1 response");

    byte[] serverCurvePub = verifyResp1[..32];
    byte[] encryptedSig = verifyResp1[32..96];

    var agree = new X25519Agreement();
    agree.Init(clientPriv);
    byte[] shared = new byte[agree.AgreementSize];
    agree.CalculateAgreement(new X25519PublicKeyParameters(serverCurvePub, 0), shared, 0);

    byte[] aesKey = SHA512.HashData(Encoding.ASCII.GetBytes("Pair-Verify-AES-Key").Concat(shared).ToArray())[..16];
    byte[] aesIv = SHA512.HashData(Encoding.ASCII.GetBytes("Pair-Verify-AES-IV").Concat(shared).ToArray())[..16];

    byte[] decryptedSig = new byte[64];
    using (var ctr = new AesCtrCipher(aesKey, aesIv))
        ctr.ProcessBytes(encryptedSig, decryptedSig);

    // Verify server's Ed25519 signature over (serverCurvePub || clientCurvePub)
    var verifier = new Ed25519Signer();
    verifier.Init(false, new Ed25519PublicKeyParameters(serverEdPub, 0));
    byte[] signedMsg = serverCurvePub.Concat(clientCurvePub).ToArray();
    verifier.BlockUpdate(signedMsg, 0, signedMsg.Length);
    Assert(verifier.VerifySignature(decryptedSig), "Server Ed25519 signature verification failed!");

    // Stage 2
    byte[] verifyReq2 = new byte[68];
    verifyReq2[0] = 0;
    byte[] verifyResp2 = serverPairing.HandlePairVerify(verifyReq2);
    Assert(verifyResp2.Length == 0 && serverPairing.IsVerified, "Stage 2 failed");
    return Task.CompletedTask;
});

await RunTest("FairPlay SAP v3 handshake & key decryption", () =>
{
    var fp = new FairPlaySap();
    byte[] req1 = new byte[16];
    req1[0] = 0x46; req1[1] = 0x50; req1[2] = 0x4c; req1[3] = 0x59;
    req1[4] = 0x03; req1[14] = 0x03; // mode 3
    byte[] resp1 = fp.HandleSetup(req1);
    Assert(resp1.Length == 142 && resp1[0] == 0x46 && resp1[4] == 0x03 && resp1[13] == 0x03, "Invalid fp-setup stage 1 reply");

    byte[] req2 = new byte[164];
    req2[0] = 0x46; req2[1] = 0x50; req2[2] = 0x4c; req2[3] = 0x59;
    req2[4] = 0x03; req2[12] = 0x03;
    for (int i = 16; i < 164; i++) req2[i] = (byte)((i * 37) & 0xFF);

    byte[] resp2 = fp.HandleSetup(req2);
    Assert(resp2.Length == 32 && resp2.AsSpan(12, 20).SequenceEqual(req2.AsSpan(144, 20)), "Invalid fp-setup stage 2 reply");

    byte[] ekey = new byte[72];
    for (int i = 0; i < 72; i++) ekey[i] = (byte)((i * 19 + 7) & 0xFF);
    byte[] aesKey = fp.DecryptKey(ekey);
    Assert(aesKey.Length == 16 && aesKey.Any(b => b != 0), "FairPlay decrypted key should be non-zero 16 bytes");

    // Verify determinism across modes 0..3
    for (byte mode = 0; mode < 4; mode++)
    {
        var fpM = new FairPlaySap();
        req1[14] = mode;
        req2[12] = mode;
        Assert(fpM.HandleSetup(req1).Length == 142, $"Mode {mode} stage 1 failed");
        Assert(fpM.HandleSetup(req2).Length == 32, $"Mode {mode} stage 2 failed");
        Assert(fpM.DecryptKey(ekey).Length == 16, $"Mode {mode} decrypt failed");
    }
    return Task.CompletedTask;
});

await RunTest("Continuous AES-128-CTR stream cipher across packet splits & counter carry", () =>
{
    byte[] key = RandomNumberGenerator.GetBytes(16);
    byte[] plain = RandomNumberGenerator.GetBytes(65537); // spans 16+ 4KB batches + misaligned tail
    byte[] encWhole = new byte[plain.Length];
    byte[] decSplit = new byte[plain.Length];

    using (var c1 = StreamCrypto.CreateMirrorVideoCipher(key, 123456789UL))
        c1.ProcessBytes(plain, encWhole);

    using (var c2 = StreamCrypto.CreateMirrorVideoCipher(key, 123456789UL))
    {
        int[] chunks = { 1, 15, 17, 137, 4095, 4097, 8192, 16385, 32598 };
        int pos = 0;
        foreach (int len in chunks)
        {
            c2.ProcessBytes(encWhole.AsSpan(pos, len), decSplit.AsSpan(pos, len));
            pos += len;
        }
        Assert(pos == plain.Length, "Chunk sum mismatch");
    }

    Assert(plain.SequenceEqual(decSplit), "Split AES-CTR decryption did not match plaintext!");

    // Verify 128-bit counter carry from low 64 bits to high 64 bits
    byte[] carryIv = { 0, 0, 0, 0, 0, 0, 0, 0x05, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF };
    byte[] msg = RandomNumberGenerator.GetBytes(64);
    byte[] enc = new byte[64];
    byte[] dec = new byte[64];
    using (var e = new AesCtrCipher(key, carryIv))
        e.ProcessBytes(msg, enc);
    using (var d = new AesCtrCipher(key, carryIv))
    {
        d.ProcessBytes(enc.AsSpan(0, 19), dec.AsSpan(0, 19));
        d.ProcessBytes(enc.AsSpan(19, 45), dec.AsSpan(19, 45));
    }
    Assert(msg.SequenceEqual(dec), "AES-CTR counter carry round-trip failed!");
    return Task.CompletedTask;
});

await RunTest("H.264 SPS exact cropped resolution parser (1920x1080)", () =>
{
    // Standard H.264 High Profile 1920x1080 SPS NAL unit (cropped from 1920x1088)
    byte[] sps1080p = { 0x67, 0x64, 0x00, 0x28, 0xAC, 0xD9, 0x40, 0x78, 0x02, 0x27, 0xE5, 0xC0, 0x44, 0x00, 0x00, 0x03, 0x00, 0x04, 0x00, 0x00, 0x03, 0x00, 0xF0, 0x3C, 0x60, 0xC6, 0x58 };
    bool ok = VideoSpsParser.TryParseH264Sps(sps1080p, out int w, out int h);
    Assert(ok && w == 1920 && h == 1080, $"Expected 1920x1080, got ok={ok} {w}x{h}");
    return Task.CompletedTask;
});

await RunTest("End-to-end RTSP + Mirror Connect + Portrait->Landscape + Disconnect + Restart", async () =>
{
    var settings = new AirProSettings
    {
        DeviceName = "AirPro-Integration",
        RtspPort = 17123,
        MirrorVideoPort = 17223,
        EventPort = 17124,
        TimingPort = 17125,
        AudioDataPort = 17126,
        AudioControlPort = 17127,
        QualityPreset = QualityPreset.High1440p,
        TargetFps = 60,
        VideoCodec = VideoCodecPreference.HevcH265,
        MdnsEngine = MdnsEnginePreference.BuiltInMulticast,
        EnableAudio = false
    };

    using var server = new AirPlayServer(settings);
    var connectedTcs = new TaskCompletionSource<string>();
    var portraitTcs = new TaskCompletionSource<(int W, int H)>();
    var landscapeTcs = new TaskCompletionSource<(int W, int H)>();
    var idrFrameTcs = new TaskCompletionSource<bool>();
    var hevcFormatTcs = new TaskCompletionSource<VideoCodecType>();
    var disconnectedTcs = new TaskCompletionSource<string>();

    server.ClientConnected += (name, _, _) => connectedTcs.TrySetResult(name);
    server.VideoFormatChanged += fmt =>
    {
        if (fmt.Codec == VideoCodecType.Hevc) hevcFormatTcs.TrySetResult(fmt.Codec);
        else if (fmt.Height > fmt.Width) portraitTcs.TrySetResult((fmt.Width, fmt.Height));
        else landscapeTcs.TrySetResult((fmt.Width, fmt.Height));
    };
    server.VideoFrameReceived += frame =>
    {
        if (frame.IsKeyFrame) idrFrameTcs.TrySetResult(true);
    };
    server.ClientDisconnected += reason => disconnectedTcs.TrySetResult(reason);

    await server.StartAsync(settings);
    Assert(server.State == ServerState.Listening, "Server should be listening");

    using (var client = new TcpClient())
    {
        await client.ConnectAsync("127.0.0.1", server.ActiveRtspPort);
        var stream = client.GetStream();

        async Task<(int Status, byte[] Body)> SendRtsp(string method, string uri, int cseq, string? contentType = null, byte[]? body = null)
        {
            var sb = new StringBuilder();
            sb.Append($"{method} {uri} RTSP/1.0\r\nCSeq: {cseq}\r\n");
            if (contentType != null) sb.Append($"Content-Type: {contentType}\r\n");
            sb.Append($"Content-Length: {body?.Length ?? 0}\r\n\r\n");
            byte[] hdr = Encoding.ASCII.GetBytes(sb.ToString());
            await stream.WriteAsync(hdr);
            if (body is { Length: > 0 }) await stream.WriteAsync(body);
            await stream.FlushAsync();

            using var ms = new MemoryStream();
            byte[] one = new byte[1];
            int match = 0;
            byte[] term = Encoding.ASCII.GetBytes("\r\n\r\n");
            while (match < 4)
            {
                int r = await stream.ReadAsync(one);
                if (r == 0) throw new EndOfStreamException();
                ms.WriteByte(one[0]);
                match = one[0] == term[match] ? match + 1 : (one[0] == term[0] ? 1 : 0);
            }
            string respText = Encoding.ASCII.GetString(ms.ToArray());
            string[] lines = respText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            int status = int.Parse(lines[0].Split(' ')[1]);
            int cl = 0;
            foreach (var l in lines.Skip(1))
            {
                if (l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    cl = int.Parse(l.Split(':')[1].Trim());
            }
            byte[] respBody = new byte[cl];
            if (cl > 0) await RtspCodec.ReadExactAsync(stream, respBody, CancellationToken.None);
            return (status, respBody);
        }

        // 1a. Initial GET /info qualifier=txtAirPlay, txtRAOP
        byte[] qualReq = BinaryPlist.Serialize(new Dictionary<string, object?> { ["qualifier"] = new List<object?> { "txtAirPlay", "txtRAOP" } });
        var (sQual, bQual) = await SendRtsp("GET", "/info", 1, "application/x-apple-binary-plist", qualReq);
        Assert(sQual == 200 && BinaryPlist.IsBinaryPlist(bQual), "GET /info qualifier failed");
        var qualDict = (Dictionary<string, object?>)BinaryPlist.Parse(bQual)!;
        byte[]? txtAirPlayBytes = BinaryPlist.GetBytes(qualDict, "txtAirPlay");
        Assert(txtAirPlayBytes is { Length: > 20 }, "txtAirPlay bytes missing");
        string txtAirPlayText = Encoding.UTF8.GetString(txtAirPlayBytes!);
        Assert(txtAirPlayText.Contains("flags=0x4"), $"Expected flags=0x4 in txtAirPlay, got: {txtAirPlayText}");
        Assert(txtAirPlayText.Contains("pw=false"), $"Expected pw=false in txtAirPlay, got: {txtAirPlayText}");
        Assert(!txtAirPlayText.Contains("flags=0x84"), $"Unexpected flags=0x84 (PasswordRequired) in txtAirPlay: {txtAirPlayText}");

        byte[]? txtRaopBytes = BinaryPlist.GetBytes(qualDict, "txtRAOP");
        Assert(txtRaopBytes is { Length: > 20 }, "txtRAOP bytes missing");
        string txtRaopText = Encoding.UTF8.GetString(txtRaopBytes!);
        Assert(txtRaopText.Contains("sf=0x4"), $"Expected sf=0x4 in txtRAOP, got: {txtRaopText}");
        Assert(txtRaopText.Contains("pw=false"), $"Expected pw=false in txtRAOP, got: {txtRaopText}");
        Assert(!txtRaopText.Contains("sf=0x84"), $"Unexpected sf=0x84 (PasswordRequired) in txtRAOP: {txtRaopText}");

        // 1b. Full GET /info
        var (sInfo, bInfo) = await SendRtsp("GET", "/info", 2);
        Assert(sInfo == 200 && BinaryPlist.IsBinaryPlist(bInfo), "GET /info failed");
        var infoDict = (Dictionary<string, object?>)BinaryPlist.Parse(bInfo)!;
        Assert(BinaryPlist.GetString(infoDict, "name") == "AirPro-Integration", "Info name mismatch");
        Assert(BinaryPlist.GetString(infoDict, "deviceID") != null, "Info deviceID missing");
        Assert(BinaryPlist.GetInt64(infoDict, "statusFlags") == 0x4, $"Expected statusFlags=0x4, got: {BinaryPlist.GetInt64(infoDict, "statusFlags")}");
        var disp = (Dictionary<string, object?>)((List<object?>)infoDict["displays"]!)[0]!;
        Assert(BinaryPlist.GetInt64(disp, "widthPixels") == 2560 && BinaryPlist.GetInt64(disp, "maxFPS") == 60, "Info display mismatch");

        // 2. Pair-Setup + Pair-Verify (so ECDH secret hashing is exercised!)
        var (sPs, _) = await SendRtsp("POST", "/pair-setup", 3, "application/octet-stream", new byte[32]);
        Assert(sPs == 200, "pair-setup failed");

        var xGen2 = new X25519KeyPairGenerator();
        xGen2.Init(new X25519KeyGenerationParameters(new SecureRandom()));
        var cKp2 = xGen2.GenerateKeyPair();
        var cPriv2 = (X25519PrivateKeyParameters)cKp2.Private;
        byte[] cPub2 = ((X25519PublicKeyParameters)cKp2.Public).GetEncoded();
        byte[] pv1 = new byte[68]; pv1[0] = 1; Buffer.BlockCopy(cPub2, 0, pv1, 4, 32);
        var (sPv1, bPv1) = await SendRtsp("POST", "/pair-verify", 4, "application/octet-stream", pv1);
        Assert(sPv1 == 200 && bPv1.Length == 96, "pair-verify 1 failed");
        var agree2 = new X25519Agreement();
        agree2.Init(cPriv2);
        byte[] ecdhSecret = new byte[32];
        agree2.CalculateAgreement(new X25519PublicKeyParameters(bPv1[..32], 0), ecdhSecret, 0);
        byte[] pv2 = new byte[68]; pv2[0] = 0;
        var (sPv2, _) = await SendRtsp("POST", "/pair-verify", 5, "application/octet-stream", pv2);
        Assert(sPv2 == 200, "pair-verify 2 failed");

        // 3. FairPlay /fp-setup stage 1 & 2
        byte[] fp1 = new byte[16]; fp1[4] = 3; fp1[14] = 3;
        var (sFp1, bFp1) = await SendRtsp("POST", "/fp-setup", 6, "application/octet-stream", fp1);
        Assert(sFp1 == 200 && bFp1.Length == 142, "fp-setup 1 failed");

        byte[] fp2 = new byte[164]; fp2[4] = 3; fp2[12] = 3;
        var (sFp2, bFp2) = await SendRtsp("POST", "/fp-setup", 7, "application/octet-stream", fp2);
        Assert(sFp2 == 200 && bFp2.Length == 32, "fp-setup 2 failed");

        // Compute expected derived AES key (FairPlay decrypted ekey hashed with SHA-512 + ecdhSecret)
        byte[] rawEkey = new byte[72];
        var clientFp = new FairPlaySap();
        clientFp.HandleSetup(fp1);
        clientFp.HandleSetup(fp2);
        byte[] fpKey = clientFp.DecryptKey(rawEkey);
        byte[] derivedAesKey = SHA512.HashData(fpKey.Concat(ecdhSecret).ToArray())[..16];

        // 4. SETUP Phase 1
        byte[] setup1Body = BinaryPlist.Serialize(new Dictionary<string, object?>
        {
            ["name"] = "Test iPhone 16 Pro",
            ["model"] = "iPhone17,1",
            ["ekey"] = rawEkey,
            ["eiv"] = new byte[16]
        });
        var (sSetup1, bSetup1) = await SendRtsp("SETUP", "rtsp://127.0.0.1/1", 8, "application/x-apple-binary-plist", setup1Body);
        Assert(sSetup1 == 200 && BinaryPlist.IsBinaryPlist(bSetup1), "SETUP 1 failed");

        // 5. SETUP Phase 2 (Mirror Video type 110)
        byte[] setup2Body = BinaryPlist.Serialize(new Dictionary<string, object?>
        {
            ["streams"] = new List<object?>
            {
                new Dictionary<string, object?> { ["type"] = 110, ["streamConnectionID"] = 99999L }
            }
        });
        var (sSetup2, bSetup2) = await SendRtsp("SETUP", "rtsp://127.0.0.1/1", 9, "application/x-apple-binary-plist", setup2Body);
        Assert(sSetup2 == 200, "SETUP 2 failed");
        var setup2Dict = (Dictionary<string, object?>)BinaryPlist.Parse(bSetup2)!;
        var s0 = (Dictionary<string, object?>)((List<object?>)setup2Dict["streams"]!)[0]!;
        int mirrorPort = (int)BinaryPlist.GetInt64(s0, "dataPort")!;
        Assert(mirrorPort > 0, "Invalid mirror dataPort");

        string connName = await connectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert(connName == "Test iPhone 16 Pro", $"Unexpected client name: {connName}");

        // 6. Connect to mirror video stream and send Portrait, encrypted IDR Keyframe (0x00 0x10), Landscape, and Apple hvc1!
        using var videoClient = new TcpClient();
        await videoClient.ConnectAsync("127.0.0.1", mirrorPort);
        var vStream = videoClient.GetStream();

        byte[] minimalAvcc = { 0x01, 0x64, 0x00, 0x28, 0xFF, 0xE1, 0x00, 0x04, 0x67, 0x42, 0x00, 0x1E, 0x01, 0x00, 0x02, 0x68, 0xCE };

        async Task SendCodecHeader(byte[] cfg, float w, float h)
        {
            byte[] hdr = new byte[128];
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0, 4), (uint)cfg.Length);
            hdr[4] = 0x01; // codec config
            BinaryPrimitives.WriteSingleLittleEndian(hdr.AsSpan(40, 4), w);
            BinaryPrimitives.WriteSingleLittleEndian(hdr.AsSpan(44, 4), h);
            BinaryPrimitives.WriteSingleLittleEndian(hdr.AsSpan(56, 4), w);
            BinaryPrimitives.WriteSingleLittleEndian(hdr.AsSpan(60, 4), h);
            await vStream.WriteAsync(hdr);
            await vStream.WriteAsync(cfg);
            await vStream.FlushAsync();
        }

        await SendCodecHeader(minimalAvcc, 1179f, 2556f);
        var pDim = await portraitTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert(pDim.W == 1179 && pDim.H == 2556, $"Portrait detection mismatch: {pDim}");

        // Send AES-CTR encrypted H.264 IDR keyframe packet with Apple's real header[4]=0x00, header[5]=0x10!
        byte[] idrNaluPlain = { 0x00, 0x00, 0x00, 0x05, 0x65, 0x88, 0x84, 0x21, 0xA0 };
        byte[] idrEncrypted = new byte[idrNaluPlain.Length];
        using (var encCipher = StreamCrypto.CreateMirrorVideoCipher(derivedAesKey, 99999UL))
            encCipher.ProcessBytes(idrNaluPlain, idrEncrypted);
        byte[] idrHdr = new byte[128];
        BinaryPrimitives.WriteUInt32LittleEndian(idrHdr.AsSpan(0, 4), (uint)idrEncrypted.Length);
        idrHdr[4] = 0x00;
        idrHdr[5] = 0x10; // IDR keyframe flag!
        await vStream.WriteAsync(idrHdr);
        await vStream.WriteAsync(idrEncrypted);
        await vStream.FlushAsync();
        Assert(await idrFrameTcs.Task.WaitAsync(TimeSpan.FromSeconds(3)), "Encrypted IDR keyframe (0x00 0x10) was not decrypted/delivered!");

        await SendCodecHeader(minimalAvcc, 2556f, 1179f);
        var lDim = await landscapeTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert(lDim.W == 2556 && lDim.H == 1179, $"Landscape detection mismatch: {lDim}");

        // Send Apple MP4 'hvc1' box containing embedded 'hvcC' with VPS(32), SPS(33), PPS(34)
        using var hvc1Ms = new MemoryStream();
        hvc1Ms.Write(new byte[] { 0, 0, 0, 0x80, (byte)'h', (byte)'v', (byte)'c', (byte)'1' });
        hvc1Ms.Write(new byte[20]);
        hvc1Ms.Write(new byte[] { (byte)'h', (byte)'v', (byte)'c', (byte)'C' });
        byte[] hvccHead = new byte[23];
        hvccHead[0] = 1; hvccHead[21] = 0xFF; hvccHead[22] = 3; // 3 arrays
        hvc1Ms.Write(hvccHead);
        hvc1Ms.Write(new byte[] { 0xA0, 0x00, 0x01, 0x00, 0x03, 0x40, 0x01, 0x0C }); // VPS
        hvc1Ms.Write(new byte[] { 0xA1, 0x00, 0x01, 0x00, 0x03, 0x42, 0x01, 0x01 }); // SPS
        hvc1Ms.Write(new byte[] { 0xA2, 0x00, 0x01, 0x00, 0x03, 0x44, 0x01, 0xC0 }); // PPS
        await SendCodecHeader(hvc1Ms.ToArray(), 2560f, 1440f);
        Assert(await hevcFormatTcs.Task.WaitAsync(TimeSpan.FromSeconds(3)) == VideoCodecType.Hevc, "Apple hvc1 HEVC config was not parsed!");

        // 7. Send TEARDOWN -> verify auto-disconnect fires cleanly
        var (sTear, _) = await SendRtsp("TEARDOWN", "rtsp://127.0.0.1/1", 10);
        Assert(sTear == 200, "TEARDOWN failed");
        await disconnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
    }

    // 7. Test live RestartAsync with updated settings (120fps)
    settings.DeviceName = "AirPro-120Hz";
    settings.TargetFps = 120;
    await server.RestartAsync(settings);
    Assert(server.State == ServerState.Listening, "Server did not resume listening after restart");
});

await RunTest("mDNS interface filter excludes 169.254.x.x APIPA link-local addresses", () =>
{
    var ips = MdnsAdvertiser.GetActiveLanAddresses();
    foreach (var ip in ips)
    {
        byte[] b = ip.GetAddressBytes();
        Assert(!(b[0] == 169 && b[1] == 254), $"APIPA address leaked into mDNS list: {ip}");
    }
    return Task.CompletedTask;
});

await RunTest("FFmpeg AAC-ELD & ALAC audio decoder initialization (avcodec)", () =>
{
    if (!FfmpegNative.EnsureLoaded())
    {
        Console.WriteLine("  (FFmpeg DLL not present in test environment — skipped)");
        return Task.CompletedTask;
    }

    using var eld = new FfmpegAudioDecoder();
    Assert(eld.Initialize(AudioCodecType.AacEld, 44100, 2, 480), "Failed to initialize AAC-ELD decoder");

    var lastLog = AirPro.Core.Diagnostics.AirProLogger.GetSnapshot().LastOrDefault(e => e.Message.Contains("Initialized AacEld"));
    Console.WriteLine($"  Decoder init: {lastLog?.Message}");
    Assert(lastLog != null && lastLog.Message.Contains("sr=44100Hz"), $"AAC-ELD sample rate not applied! Log: {lastLog?.Message}");

    using var alac = new FfmpegAudioDecoder();
    Assert(alac.Initialize(AudioCodecType.Alac, 44100, 2, 352), "Failed to initialize ALAC decoder");
    return Task.CompletedTask;
});

await RunTest("Security: BinaryPlist rejects malformed, oversized, and cyclic payloads", () =>
{
    // 1. Huge numObjects (OOM attempt)
    byte[] hugeObjects = new byte[40];
    Encoding.ASCII.GetBytes("bplist00").CopyTo(hugeObjects, 0);
    hugeObjects[8 + 6] = 1; // offsetIntSize
    hugeObjects[8 + 7] = 1; // objectRefSize
    BinaryPrimitives.WriteInt64BigEndian(hugeObjects.AsSpan(8 + 8, 8), 10_000_000L);
    BinaryPrimitives.WriteInt64BigEndian(hugeObjects.AsSpan(8 + 24, 8), 8L);
    bool threwOom = false;
    try { BinaryPlist.Parse(hugeObjects); } catch (FormatException) { threwOom = true; }
    Assert(threwOom, "BinaryPlist did not reject oversized numObjects");

    // 2. Cyclic self-referencing array (StackOverflow attempt)
    byte[] cyclic = new byte[8 + 2 + 1 + 32];
    Encoding.ASCII.GetBytes("bplist00").CopyTo(cyclic, 0);
    cyclic[8] = 0xA1; // 1-element array
    cyclic[9] = 0x00; // self-reference to object 0
    cyclic[10] = 8;   // offset table: object 0 at offset 8
    int tOff = 11;
    cyclic[tOff + 6] = 1; // offsetIntSize
    cyclic[tOff + 7] = 1; // objectRefSize
    BinaryPrimitives.WriteInt64BigEndian(cyclic.AsSpan(tOff + 8, 8), 1);
    BinaryPrimitives.WriteInt64BigEndian(cyclic.AsSpan(tOff + 16, 8), 0);
    BinaryPrimitives.WriteInt64BigEndian(cyclic.AsSpan(tOff + 24, 8), 10);
    bool threwCycle = false;
    try { BinaryPlist.Parse(cyclic); } catch (FormatException) { threwCycle = true; }
    Assert(threwCycle, "BinaryPlist did not reject cyclic array");

    // 3. Invalid offsetIntSize
    byte[] badSize = new byte[40];
    Encoding.ASCII.GetBytes("bplist00").CopyTo(badSize, 0);
    badSize[8 + 6] = 99;
    badSize[8 + 7] = 1;
    bool threwBadSize = false;
    try { BinaryPlist.Parse(badSize); } catch (FormatException) { threwBadSize = true; }
    Assert(threwBadSize, "BinaryPlist did not reject invalid offsetIntSize");
    return Task.CompletedTask;
});

await RunTest("Security: AirProSettings.Sanitize clamps out-of-range values", () =>
{
    var s = new AirProSettings
    {
        DeviceName = "   ",
        WindowScreenFillPercent = 500,
        CustomWidth = 99999,
        CustomHeight = 10,
        TargetFps = 999,
        AudioVolume = 5.0,
        AudioBufferMs = 1,
        AudioSyncOffsetMs = -9999,
        RtspPort = 80,
        MirrorVideoPort = 99999,
        EventPort = 0,
        AudioDataPort = 100,
        AudioControlPort = 70000,
        TimingPort = -1,
        DisconnectTimeoutSeconds = 999
    };
    s.Sanitize();
    Assert(s.DeviceName == "AirPro", "DeviceName not defaulted");
    Assert(s.WindowScreenFillPercent == 100.0, "WindowScreenFillPercent not clamped");
    Assert(s.CustomWidth == 3840 && s.CustomHeight == 480, "Custom dimensions not clamped");
    Assert(s.TargetFps == 120, "TargetFps not clamped");
    Assert(s.AudioVolume == 1.0, "AudioVolume not clamped");
    Assert(s.AudioBufferMs == 15, "AudioBufferMs not clamped");
    Assert(s.AudioSyncOffsetMs == -200, "AudioSyncOffsetMs not clamped");
    Assert(s.RtspPort == 7000 && s.MirrorVideoPort == 7100 && s.EventPort == 7001, "Ports not reset to safe defaults");
    Assert(s.AudioDataPort == 6000 && s.AudioControlPort == 6001 && s.TimingPort == 6002, "Audio/timing ports not reset");
    Assert(s.DisconnectTimeoutSeconds == 60, "DisconnectTimeoutSeconds not clamped");
    return Task.CompletedTask;
});

await RunTest("Security: MirrorStreamReceiver rejects integer-overflow NALU length", () =>
{
    byte[] packet = new byte[12];
    BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(0, 4), 0x7FFFFFFFu);
    packet[4] = 0x65;
    bool ok = MirrorStreamReceiver.ConvertLengthPrefixedToAnnexB(packet, VideoCodecType.H264, out _);
    Assert(!ok, "Integer-overflow NALU length should be rejected cleanly");
    return Task.CompletedTask;
});

await RunTest("Protocol: PinMode != None advertises flags=0x4c, pw=true, and statusFlags=0x4c", async () =>
{
    var pinSettings = new AirProSettings
    {
        DeviceName = "AirPro-PinTest",
        RtspPort = 17224,
        MirrorVideoPort = 17324,
        EventPort = 17225,
        TimingPort = 17226,
        AudioDataPort = 17227,
        AudioControlPort = 17228,
        PinMode = PinAccessMode.FixedPin,
        MdnsEngine = MdnsEnginePreference.BuiltInMulticast,
        EnableAudio = false
    };

    using var server = new AirPlayServer(pinSettings);
    await server.StartAsync(pinSettings);
    using var client = new TcpClient();
    await client.ConnectAsync("127.0.0.1", server.ActiveRtspPort);
    var stream = client.GetStream();

    async Task<(int Status, byte[] Body)> SendRtsp(string method, string uri, int cseq, string? contentType = null, byte[]? body = null)
    {
        var sb = new StringBuilder();
        sb.Append($"{method} {uri} RTSP/1.0\r\nCSeq: {cseq}\r\n");
        if (contentType != null) sb.Append($"Content-Type: {contentType}\r\n");
        sb.Append($"Content-Length: {body?.Length ?? 0}\r\n\r\n");
        byte[] hdr = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(hdr);
        if (body is { Length: > 0 }) await stream.WriteAsync(body);
        await stream.FlushAsync();

        using var ms = new MemoryStream();
        byte[] one = new byte[1];
        int match = 0;
        byte[] term = Encoding.ASCII.GetBytes("\r\n\r\n");
        while (match < 4)
        {
            int r = await stream.ReadAsync(one);
            if (r == 0) throw new EndOfStreamException();
            ms.WriteByte(one[0]);
            match = one[0] == term[match] ? match + 1 : (one[0] == term[0] ? 1 : 0);
        }
        string respText = Encoding.ASCII.GetString(ms.ToArray());
        string[] lines = respText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        int status = int.Parse(lines[0].Split(' ')[1]);
        int cl = 0;
        foreach (var l in lines.Skip(1))
        {
            if (l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                cl = int.Parse(l.Split(':')[1].Trim());
        }
        byte[] respBody = new byte[cl];
        if (cl > 0) await RtspCodec.ReadExactAsync(stream, respBody, CancellationToken.None);
        return (status, respBody);
    }

    byte[] qualReq = BinaryPlist.Serialize(new Dictionary<string, object?> { ["qualifier"] = new List<object?> { "txtAirPlay", "txtRAOP" } });
    var (sQual, bQual) = await SendRtsp("GET", "/info", 1, "application/x-apple-binary-plist", qualReq);
    Assert(sQual == 200 && BinaryPlist.IsBinaryPlist(bQual), "PIN GET /info qualifier failed");
    var qualDict = (Dictionary<string, object?>)BinaryPlist.Parse(bQual)!;

    string txtAirPlay = Encoding.UTF8.GetString(BinaryPlist.GetBytes(qualDict, "txtAirPlay")!);
    Assert(txtAirPlay.Contains("flags=0x4c"), $"Expected flags=0x4c in txtAirPlay, got: {txtAirPlay}");
    Assert(txtAirPlay.Contains("pw=true"), $"Expected pw=true in txtAirPlay, got: {txtAirPlay}");

    string txtRaop = Encoding.UTF8.GetString(BinaryPlist.GetBytes(qualDict, "txtRAOP")!);
    Assert(txtRaop.Contains("sf=0x4c"), $"Expected sf=0x4c in txtRAOP, got: {txtRaop}");
    Assert(txtRaop.Contains("pw=true"), $"Expected pw=true in txtRAOP, got: {txtRaop}");

    var (sInfo, bInfo) = await SendRtsp("GET", "/info", 2);
    Assert(sInfo == 200 && BinaryPlist.IsBinaryPlist(bInfo), "PIN GET /info failed");
    var infoDict = (Dictionary<string, object?>)BinaryPlist.Parse(bInfo)!;
    Assert(BinaryPlist.GetInt64(infoDict, "statusFlags") == 0x4C, $"Expected statusFlags=0x4c (76), got: {BinaryPlist.GetInt64(infoDict, "statusFlags")}");

    await server.StopAsync();
});

await RunTest("FfmpegCodecManager: ParseExpectedSha256 handles valid, case, missing, malformed", () =>
{
    string expectedLower = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    string expectedUpper = expectedLower.ToUpperInvariant();
    string checksums = $"""
        {expectedUpper}  {FfmpegCodecManager.ArchiveFileName}
        aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa  other.zip
        not-a-valid-hash  broken.zip
        12345  short.zip
        """;

    Assert(FfmpegCodecManager.ParseExpectedSha256(checksums, FfmpegCodecManager.ArchiveFileName) == expectedLower,
        "Expected uppercase hash to be parsed and lowercased");
    Assert(FfmpegCodecManager.ParseExpectedSha256(checksums, "other.zip") == new string('a', 64),
        "Expected lowercase hash to be parsed");
    Assert(FfmpegCodecManager.ParseExpectedSha256(checksums, "missing.zip") == null,
        "Expected missing file to return null");
    Assert(FfmpegCodecManager.ParseExpectedSha256(checksums, "broken.zip") == null,
        "Expected malformed hash line to return null");
    Assert(FfmpegCodecManager.ParseExpectedSha256(checksums, "short.zip") == null,
        "Expected short hash line to return null");
    return Task.CompletedTask;
});

await RunTest("FfmpegCodecManager: IsAllowedRuntimeDll enforces strict allowlist", () =>
{
    Assert(FfmpegCodecManager.IsAllowedRuntimeDll("avcodec-62.dll"), "avcodec-62.dll should be allowed");
    Assert(FfmpegCodecManager.IsAllowedRuntimeDll("avutil-60.dll"), "avutil-60.dll should be allowed");
    Assert(FfmpegCodecManager.IsAllowedRuntimeDll("swresample-6.dll"), "swresample-6.dll should be allowed");
    Assert(FfmpegCodecManager.IsAllowedRuntimeDll("AVCODEC-61.DLL"), "Case-insensitive avcodec DLL should be allowed");

    Assert(!FfmpegCodecManager.IsAllowedRuntimeDll("../avcodec-62.dll"), "Path traversal must be rejected");
    Assert(!FfmpegCodecManager.IsAllowedRuntimeDll(@"bin\avcodec-62.dll"), "Subdirectory path must be rejected");
    Assert(!FfmpegCodecManager.IsAllowedRuntimeDll("ffmpeg.exe"), "ffmpeg.exe must be rejected");
    Assert(!FfmpegCodecManager.IsAllowedRuntimeDll("evil.dll"), "evil.dll must be rejected");
    Assert(!FfmpegCodecManager.IsAllowedRuntimeDll("avcodec-.dll"), "Missing version digits must be rejected");
    Assert(!FfmpegCodecManager.IsAllowedRuntimeDll(""), "Empty filename must be rejected");
    return Task.CompletedTask;
});

await RunTest("FfmpegCodecManager.GetStatus() and FfmpegNative.Reload()", () =>
{
    var status = FfmpegCodecManager.GetStatus();
    Assert(!string.IsNullOrWhiteSpace(status.ManagedLibsDirectory), "ManagedLibsDirectory should not be empty");
    Assert(status.ManagedLibsDirectory.EndsWith("libs", StringComparison.OrdinalIgnoreCase),
        $"Expected ManagedLibsDirectory to end with 'libs', got: {status.ManagedLibsDirectory}");

    bool reloaded = FfmpegNative.Reload();
    Assert(reloaded == FfmpegNative.IsAvailable, "Reload() return value should match FfmpegNative.IsAvailable");
    return Task.CompletedTask;
});

Console.WriteLine($"\n=== AirPro Test Summary: {passed} passed, {failed} failed ===");
return failed == 0 ? 0 : 1;
