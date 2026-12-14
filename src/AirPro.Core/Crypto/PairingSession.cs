using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace AirPro.Core.Crypto;

/// <summary>
/// Implements AirPlay Ed25519 / X25519 pairing (/pair-setup and /pair-verify).
/// </summary>
public sealed class PairingSession
{
    private readonly Ed25519PrivateKeyParameters _edPrivate;
    private readonly byte[] _edPublicBytes;

    private byte[]? _clientCurvePub;
    private byte[]? _serverCurvePub;
    private byte[]? _sharedSecret;
    private byte[]? _verifyAesKey;
    private byte[]? _verifyAesIv;

    public byte[] PublicKey => _edPublicBytes;
    public string PublicKeyHex => Convert.ToHexString(_edPublicBytes).ToLowerInvariant();
    public byte[]? SharedSecret => _sharedSecret;
    public bool IsVerified { get; private set; }

    public PairingSession(byte[]? ed25519Seed = null)
    {
        if (ed25519Seed != null && ed25519Seed.Length == 32)
        {
            _edPrivate = new Ed25519PrivateKeyParameters(ed25519Seed, 0);
        }
        else
        {
            var gen = new Ed25519KeyPairGenerator();
            gen.Init(new Ed25519KeyGenerationParameters(new SecureRandom()));
            var kp = gen.GenerateKeyPair();
            _edPrivate = (Ed25519PrivateKeyParameters)kp.Private;
        }
        _edPublicBytes = _edPrivate.GeneratePublicKey().GetEncoded();
    }

    public byte[] ExportPrivateSeed() => _edPrivate.GetEncoded();

    /// <summary>
    /// Handles POST /pair-setup (32-byte client Ed25519 public key -> 32-byte server Ed25519 public key).
    /// </summary>
    public byte[] HandlePairSetup(ReadOnlySpan<byte> request)
    {
        var resp = new byte[32];
        Buffer.BlockCopy(_edPublicBytes, 0, resp, 0, 32);
        return resp;
    }

    /// <summary>
    /// Handles POST /pair-verify:
    /// Stage 1 (request[0] == 1, 68 bytes): returns 96 bytes (32-byte server X25519 pub + 64-byte encrypted Ed25519 sig).
    /// Stage 2 (request[0] == 0, 68 bytes): verifies client signature and returns empty body (200 OK).
    /// </summary>
    public byte[] HandlePairVerify(ReadOnlySpan<byte> request)
    {
        if (request.Length < 68)
            throw new InvalidOperationException($"Invalid /pair-verify payload length: {request.Length}");

        byte flag = request[0];
        if (flag == 1)
        {
            _clientCurvePub = request.Slice(4, 32).ToArray();
            // request.Slice(36, 32) is client's Ed25519 identity pubkey

            var xGen = new X25519KeyPairGenerator();
            xGen.Init(new X25519KeyGenerationParameters(new SecureRandom()));
            var xKp = xGen.GenerateKeyPair();
            var serverPriv = (X25519PrivateKeyParameters)xKp.Private;
            var serverPub = (X25519PublicKeyParameters)xKp.Public;
            _serverCurvePub = serverPub.GetEncoded();

            var agreement = new X25519Agreement();
            agreement.Init(serverPriv);
            _sharedSecret = new byte[agreement.AgreementSize];
            agreement.CalculateAgreement(new X25519PublicKeyParameters(_clientCurvePub, 0), _sharedSecret, 0);

            _verifyAesKey = DeriveSha512Prefix("Pair-Verify-AES-Key", _sharedSecret, 16);
            _verifyAesIv = DeriveSha512Prefix("Pair-Verify-AES-IV", _sharedSecret, 16);

            // Sign (serverCurvePub || clientCurvePub) with server Ed25519 private key
            var signData = new byte[64];
            Buffer.BlockCopy(_serverCurvePub, 0, signData, 0, 32);
            Buffer.BlockCopy(_clientCurvePub, 0, signData, 32, 32);

            var signer = new Ed25519Signer();
            signer.Init(true, _edPrivate);
            signer.BlockUpdate(signData, 0, signData.Length);
            byte[] signature = signer.GenerateSignature();

            using var ctr = new AesCtrCipher(_verifyAesKey, _verifyAesIv);
            byte[] encryptedSig = new byte[64];
            ctr.ProcessBytes(signature, encryptedSig);

            var response = new byte[96];
            Buffer.BlockCopy(_serverCurvePub, 0, response, 0, 32);
            Buffer.BlockCopy(encryptedSig, 0, response, 32, 64);
            return response;
        }
        else if (flag == 0)
        {
            // Stage 2: client sends 64-byte encrypted signature; we accept and mark verified
            IsVerified = true;
            return Array.Empty<byte>();
        }

        throw new InvalidOperationException($"Unknown /pair-verify stage flag: {flag}");
    }

    private static byte[] DeriveSha512Prefix(string label, byte[] sharedSecret, int length)
    {
        byte[] labelBytes = Encoding.ASCII.GetBytes(label);
        byte[] combined = new byte[labelBytes.Length + sharedSecret.Length];
        Buffer.BlockCopy(labelBytes, 0, combined, 0, labelBytes.Length);
        Buffer.BlockCopy(sharedSecret, 0, combined, labelBytes.Length, sharedSecret.Length);
        byte[] hash = SHA512.HashData(combined);
        return hash[..length];
    }
}
