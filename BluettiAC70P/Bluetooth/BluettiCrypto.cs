using System.Buffers.Binary;
using System.Security.Cryptography;

namespace BluettiAC70P.Bluetooth;

/// <summary>
/// Implements BLUETTI V2 encrypted BLE handshake (<c>**</c> key exchange):
/// MD5 seed IV, static XOR AES-128-CBC phase, ECDSA P-256 mutual verification,
/// ECDH P-256 session key agreement, and AES-256-CBC frame wrapping.
/// </summary>
internal sealed class BluettiCrypto : IDisposable
{
    private const string LocalAesKeyHex = "459FC535808941F17091E0993EE3E93D";
    private const string PrivateKeyL1Hex = "4F19A16E3E87BDD9BD24D3E5495B88041511943CBC8B969ADE9641D0F56AF337";
    private const string PrivateKeyL1XHex = "3F29E1B8B29D8422BBB0E0F09000CF2EE2931DA13CDAC8129F8C09DEAC07F519";
    private const string PrivateKeyL1YHex = "B5AC5509CA3F3F59B234B7777A231AE595CA5AA1745FD7A62BC4D02037117DD1";
    private const string PublicKeyK2Hex =
        "3059301306072A8648CE3D020106082A8648CE3D03010703420004" +
        "A73ABF5D2232C8C1C72E68304343C272495E3A8FD6F30EA96DE2F4B3CE60B251" +
        "EE21AC667CF8A71E18B46B664EAEFFE3C489F24F695B6411DB7E22CCC85A8594";

    private const int AesBlockSize = 16;

    private byte[]? _unsecureAesKey;
    private byte[]? _unsecureAesIv;
    private byte[]? _secureAesKey;
    private byte[]? _peerPubkeyRaw;
    private ECDiffieHellman? _ephemeralEcdh;
    private readonly List<byte> _rxBuffer = [];

    public bool HasStartedHandshake => _unsecureAesKey is not null;
    public bool IsReadyForCommands => _secureAesKey is not null && _peerPubkeyRaw is not null;

    public static bool IsPreKeyExchange(ReadOnlySpan<byte> data) =>
        data.Length >= 6 && data[0] == 0x2A && data[1] == 0x2A;

    public void Reset()
    {
        _unsecureAesKey = null;
        _unsecureAesIv = null;
        _secureAesKey = null;
        _peerPubkeyRaw = null;
        _ephemeralEcdh?.Dispose();
        _ephemeralEcdh = null;
        _rxBuffer.Clear();
    }

    /// <summary>
    /// Feeds raw BLE notification bytes. Returns outgoing handshake bytes to write to FF02 (if any)
    /// and zero or more decrypted Modbus payload frames.
    /// </summary>
    public (byte[]? HandshakeResponse, List<byte[]> Payloads) ProcessNotification(ReadOnlySpan<byte> data)
    {
        var payloads = new List<byte[]>();

        if (!HasStartedHandshake && IsPreKeyExchange(data))
        {
            VerifyKexChecksum(data);
            var msgType = data[2];
            if (msgType == 1) // CHALLENGE
            {
                var challengeData = data.Slice(4, data.Length - 6);
                var resp = HandleChallenge(challengeData);
                return (resp, payloads);
            }
            return (null, payloads);
        }

        if (IsPreKeyExchange(data) && data[2] == 3) // CHALLENGE_ACCEPTED
        {
            VerifyKexChecksum(data);
            return (null, payloads);
        }

        if (_unsecureAesKey is null)
            return (null, payloads);

        _rxBuffer.AddRange(data);

        byte[]? outbound = null;
        while (true)
        {
            var expectedLen = CalculateExpectedEncryptedLength(_rxBuffer);
            if (expectedLen is null || _rxBuffer.Count < expectedLen.Value)
                break;

            var packet = _rxBuffer.GetRange(0, expectedLen.Value).ToArray();
            _rxBuffer.RemoveRange(0, expectedLen.Value);

            var (key, iv) = GetKeyAndIv();
            var decrypted = AesDecrypt(packet, key!, iv);

            if (IsPreKeyExchange(decrypted))
            {
                VerifyKexChecksum(decrypted);
                var kexType = decrypted[2];
                var kexData = decrypted.AsSpan(4, decrypted.Length - 6);

                if (kexType == 4) // PEER_PUBKEY
                {
                    outbound = HandlePeerPubKey(kexData);
                }
                else if (kexType == 6) // PUBKEY_ACCEPTED
                {
                    HandlePubKeyAccepted(kexData);
                }
            }
            else
            {
                payloads.Add(decrypted);
            }
        }

        return (outbound, payloads);
    }

    public byte[] EncryptCommand(ReadOnlySpan<byte> modbusFrame)
    {
        if (_secureAesKey is null)
            throw new InvalidOperationException("Encryption handshake is not complete.");
        return AesEncrypt(modbusFrame, _secureAesKey, fixedIv: null);
    }

    private (byte[]? Key, byte[]? Iv) GetKeyAndIv() =>
        _secureAesKey is null ? (_unsecureAesKey, _unsecureAesIv) : (_secureAesKey, null);

    private int? CalculateExpectedEncryptedLength(List<byte> buffer)
    {
        if (buffer.Count < 2)
            return null;

        int dataLen = (buffer[0] << 8) | buffer[1];
        var (_, iv) = GetKeyAndIv();
        int headerSize = iv is null ? 6 : 2;
        int paddedLen = ((dataLen + AesBlockSize - 1) / AesBlockSize) * AesBlockSize;
        if (paddedLen == 0)
            paddedLen = AesBlockSize;
        return headerSize + paddedLen;
    }

    private byte[] HandleChallenge(ReadOnlySpan<byte> seed)
    {
        if (seed.Length != 4)
            throw new InvalidOperationException($"Unexpected challenge seed length {seed.Length}.");

        Span<byte> reversed = [seed[3], seed[2], seed[1], seed[0]];
        _unsecureAesIv = MD5.HashData(reversed);

        var staticKey = Convert.FromHexString(LocalAesKeyHex);
        _unsecureAesKey = new byte[16];
        for (int i = 0; i < 16; i++)
            _unsecureAesKey[i] = (byte)(_unsecureAesIv[i] ^ staticKey[i]);

        Span<byte> body = stackalloc byte[6];
        body[0] = 0x02;
        body[1] = 0x04;
        _unsecureAesIv.AsSpan(8, 4).CopyTo(body[2..]);
        return BuildKexFrame(body);
    }

    private byte[] HandlePeerPubKey(ReadOnlySpan<byte> messageData)
    {
        if (messageData.Length != 128)
            throw new InvalidOperationException($"Unexpected peer pubkey length {messageData.Length}.");

        var peerPubRaw = messageData[..64].ToArray();
        var signature = messageData[64..128];

        var signedData = new byte[64 + 16];
        peerPubRaw.CopyTo(signedData, 0);
        _unsecureAesIv!.CopyTo(signedData, 64);

        using var verifyKey = ECDsa.Create();
        verifyKey.ImportSubjectPublicKeyInfo(Convert.FromHexString(PublicKeyK2Hex), out _);
        if (!verifyKey.VerifyData(signedData, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new CryptographicException("Invalid BLUETTI peer public key signature.");

        _peerPubkeyRaw = peerPubRaw;

        _ephemeralEcdh?.Dispose();
        _ephemeralEcdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var myParams = _ephemeralEcdh.ExportParameters(includePrivateParameters: false);
        var myPubRaw = new byte[64];
        myParams.Q.X!.CopyTo(myPubRaw, 0);
        myParams.Q.Y!.CopyTo(myPubRaw, 32);

        var toSign = new byte[64 + 16];
        myPubRaw.CopyTo(toSign, 0);
        _unsecureAesIv!.CopyTo(toSign, 64);

        using var signingKey = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = Convert.FromHexString(PrivateKeyL1Hex),
            Q = new ECPoint
            {
                X = Convert.FromHexString(PrivateKeyL1XHex),
                Y = Convert.FromHexString(PrivateKeyL1YHex)
            }
        });

        var mySig = signingKey.SignData(toSign, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var body = new byte[2 + 64 + 64];
        body[0] = 0x05;
        body[1] = 0x80;
        myPubRaw.CopyTo(body, 2);
        mySig.CopyTo(body, 66);

        var kexFrame = BuildKexFrame(body);
        return AesEncrypt(kexFrame, _unsecureAesKey!, _unsecureAesIv);
    }

    private void HandlePubKeyAccepted(ReadOnlySpan<byte> data)
    {
        if (data.Length != 1 || data[0] != 0)
            throw new CryptographicException("BLUETTI key exchange rejected by station.");

        if (_ephemeralEcdh is null || _peerPubkeyRaw is null)
            throw new InvalidOperationException("Missing ephemeral ECDH key.");

        using var peerEcdh = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint
            {
                X = _peerPubkeyRaw[..32],
                Y = _peerPubkeyRaw[32..64]
            }
        });

        _secureAesKey = _ephemeralEcdh.DeriveRawSecretAgreement(peerEcdh.PublicKey);
    }

    private static byte[] AesEncrypt(ReadOnlySpan<byte> plain, byte[] key, byte[]? fixedIv)
    {
        var headerLen = fixedIv is null ? 6 : 2;
        var paddedLen = ((plain.Length + AesBlockSize - 1) / AesBlockSize) * AesBlockSize;
        if (paddedLen == 0) paddedLen = AesBlockSize;

        var padded = new byte[paddedLen];
        plain.CopyTo(padded);

        byte[] iv;
        byte[]? ivSeed = null;
        if (fixedIv is null)
        {
            ivSeed = RandomNumberGenerator.GetBytes(4);
            iv = MD5.HashData(ivSeed);
        }
        else
        {
            iv = fixedIv;
        }

        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;

        using var encryptor = aes.CreateEncryptor();
        var encrypted = encryptor.TransformFinalBlock(padded, 0, padded.Length);

        var output = new byte[headerLen + encrypted.Length];
        BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(0, 2), (ushort)plain.Length);
        if (ivSeed is not null)
            ivSeed.CopyTo(output, 2);
        encrypted.CopyTo(output, headerLen);
        return output;
    }

    private static byte[] AesDecrypt(ReadOnlySpan<byte> packet, byte[] key, byte[]? fixedIv)
    {
        int plainLen = BinaryPrimitives.ReadUInt16BigEndian(packet[..2]);
        byte[] iv;
        int offset;
        if (fixedIv is null)
        {
            iv = MD5.HashData(packet.Slice(2, 4));
            offset = 6;
        }
        else
        {
            iv = fixedIv;
            offset = 2;
        }

        var cipherSlice = packet[offset..];
        if (cipherSlice.Length % AesBlockSize != 0)
            throw new CryptographicException("Encrypted payload is not aligned to AES block size.");

        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;

        using var decryptor = aes.CreateDecryptor();
        var decrypted = decryptor.TransformFinalBlock(cipherSlice.ToArray(), 0, cipherSlice.Length);
        return plainLen <= decrypted.Length ? decrypted[..plainLen] : decrypted;
    }

    private static byte[] BuildKexFrame(ReadOnlySpan<byte> body)
    {
        var frame = new byte[2 + body.Length + 2];
        frame[0] = 0x2A;
        frame[1] = 0x2A;
        body.CopyTo(frame.AsSpan(2));
        ushort sum = ComputeHexSum(body);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2 + body.Length, 2), sum);
        return frame;
    }

    private static void VerifyKexChecksum(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 6)
            throw new CryptographicException("KEX frame too short.");
        var body = frame[2..^2];
        ushort expected = ComputeHexSum(body);
        ushort actual = BinaryPrimitives.ReadUInt16BigEndian(frame[^2..]);
        if (expected != actual)
            throw new CryptographicException($"KEX checksum mismatch (expected {expected:X4}, got {actual:X4}).");
    }

    private static ushort ComputeHexSum(ReadOnlySpan<byte> body)
    {
        int sum = 0;
        foreach (byte b in body) sum += b;
        return unchecked((ushort)sum);
    }

    public void Dispose()
    {
        _ephemeralEcdh?.Dispose();
        _ephemeralEcdh = null;
    }
}
