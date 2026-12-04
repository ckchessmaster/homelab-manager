using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ControlPlane.Api.Features.Notifications;

/// <summary>
/// Zero-dependency .NET implementation of RFC 8291 (Message Encryption for Web Push, aes128gcm)
/// and RFC 8292 (Voluntary Application Server Identification, VAPID ES256 JWT).
/// </summary>
public static class WebPushCrypto
{
    private static readonly byte[] WebPushInfoPrefix = "WebPush: info\0"u8.ToArray();
    private static readonly byte[] CekInfo = "Content-Encoding: aes128gcm\0"u8.ToArray();
    private static readonly byte[] NonceInfo = "Content-Encoding: nonce\0"u8.ToArray();

    public static string ToBase64Url(ReadOnlySpan<byte> bytes)
    {
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    public static byte[] FromBase64Url(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            throw new ArgumentException("Base64Url input cannot be empty.", nameof(input));
        }

        var normalized = input.Trim()
            .Replace('-', '+')
            .Replace('_', '/');

        switch (normalized.Length % 4)
        {
            case 2:
                normalized += "==";
                break;
            case 3:
                normalized += "=";
                break;
            case 0:
                break;
            default:
                throw new FormatException("Invalid Base64Url length.");
        }

        return Convert.FromBase64String(normalized);
    }

    public static (string PublicKey, string PrivateKey) GenerateVapidKeyPair()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var parameters = ecdsa.ExportParameters(includePrivateParameters: true);

        var publicKey = ExportUncompressedPoint(parameters.Q);
        var privateKey = PadTo32Bytes(parameters.D!);

        return (ToBase64Url(publicKey), ToBase64Url(privateKey));
    }

    public static string CreateVapidAuthorizationHeader(
        Uri endpoint,
        string subject,
        string publicKeyBase64Url,
        string privateKeyBase64Url,
        DateTimeOffset? now = null)
    {
        if (endpoint is null) throw new ArgumentNullException(nameof(endpoint));
        if (string.IsNullOrWhiteSpace(subject)) throw new ArgumentException("VAPID subject is required.", nameof(subject));

        var pubBytes = FromBase64Url(publicKeyBase64Url);
        var privBytes = FromBase64Url(privateKeyBase64Url);
        if (pubBytes.Length != 65 || pubBytes[0] != 0x04)
        {
            throw new ArgumentException("VAPID public key must be a 65-byte uncompressed P-256 point.", nameof(publicKeyBase64Url));
        }
        if (privBytes.Length != 32)
        {
            throw new ArgumentException("VAPID private key must be a 32-byte P-256 scalar.", nameof(privateKeyBase64Url));
        }

        var audience = endpoint.GetLeftPart(UriPartial.Authority);
        var exp = (now ?? DateTimeOffset.UtcNow).AddHours(12).ToUnixTimeSeconds();

        var headerJson = JsonSerializer.SerializeToUtf8Bytes(new { typ = "JWT", alg = "ES256" });
        var claimsJson = JsonSerializer.SerializeToUtf8Bytes(new { aud = audience, exp, sub = subject });

        var signingInput = $"{ToBase64Url(headerJson)}.{ToBase64Url(claimsJson)}";
        var signingBytes = Encoding.ASCII.GetBytes(signingInput);

        var ecParams = new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint
            {
                X = pubBytes[1..33],
                Y = pubBytes[33..65]
            },
            D = privBytes
        };

        using var ecdsa = ECDsa.Create(ecParams);
        var signature = ecdsa.SignData(
            signingBytes,
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        var jwt = $"{signingInput}.{ToBase64Url(signature)}";
        return $"vapid t={jwt}, k={publicKeyBase64Url}";
    }

    public static byte[] EncryptPayload(
        ReadOnlySpan<byte> plaintext,
        ReadOnlySpan<byte> userPublicKey,
        ReadOnlySpan<byte> userAuthSecret,
        byte[]? ephemeralPrivateKey = null,
        byte[]? ephemeralPublicKey = null,
        byte[]? salt = null)
    {
        if (userPublicKey.Length != 65 || userPublicKey[0] != 0x04)
        {
            throw new ArgumentException("User agent public key (p256dh) must be a 65-byte uncompressed P-256 point.", nameof(userPublicKey));
        }

        if (userAuthSecret.Length != 16)
        {
            throw new ArgumentException("User agent auth secret must be 16 bytes.", nameof(userAuthSecret));
        }

        var effectiveSalt = salt ?? RandomNumberGenerator.GetBytes(16);
        if (effectiveSalt.Length != 16)
        {
            throw new ArgumentException("Salt must be 16 bytes.", nameof(salt));
        }

        var userParams = new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint
            {
                X = userPublicKey[1..33].ToArray(),
                Y = userPublicKey[33..65].ToArray()
            }
        };

        using var userEcdh = ECDiffieHellman.Create(userParams);
        using var ephemeralEcdh = CreateEphemeralEcdh(ephemeralPrivateKey, ephemeralPublicKey);

        var asParams = ephemeralEcdh.ExportParameters(includePrivateParameters: false);
        var asPublic = ExportUncompressedPoint(asParams.Q);

        var ecdhSecret = ephemeralEcdh.DeriveRawSecretAgreement(userEcdh.PublicKey);

        // PRK_key = HMAC-SHA-256(auth_secret, ecdh_secret)
        var prkKey = HKDF.Extract(HashAlgorithmName.SHA256, ecdhSecret, userAuthSecret.ToArray());

        // key_info = "WebPush: info" || 0x00 || ua_public || as_public
        var keyInfo = new byte[WebPushInfoPrefix.Length + 65 + 65];
        WebPushInfoPrefix.CopyTo(keyInfo, 0);
        userPublicKey.CopyTo(keyInfo.AsSpan(WebPushInfoPrefix.Length));
        asPublic.CopyTo(keyInfo.AsSpan(WebPushInfoPrefix.Length + 65));

        var ikm = HKDF.Expand(HashAlgorithmName.SHA256, prkKey, 32, keyInfo);

        // PRK = HMAC-SHA-256(salt, IKM)
        var prk = HKDF.Extract(HashAlgorithmName.SHA256, ikm, effectiveSalt);
        var cek = HKDF.Expand(HashAlgorithmName.SHA256, prk, 16, CekInfo);
        var nonce = HKDF.Expand(HashAlgorithmName.SHA256, prk, 12, NonceInfo);

        // RFC 8291 Section 4: plaintext || 0x02 delimiter
        var paddedPlaintext = new byte[plaintext.Length + 1];
        plaintext.CopyTo(paddedPlaintext);
        paddedPlaintext[^1] = 0x02;

        var ciphertext = new byte[paddedPlaintext.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(cek, 16))
        {
            aes.Encrypt(nonce, paddedPlaintext, ciphertext, tag);
        }

        // RFC 8188 aes128gcm header: salt(16) || rs(4, BE=4096) || idlen(1=65) || keyid(65)
        const int headerLength = 16 + 4 + 1 + 65;
        var output = new byte[headerLength + ciphertext.Length + tag.Length];

        effectiveSalt.CopyTo(output, 0);
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(16, 4), 4096);
        output[20] = 65;
        asPublic.CopyTo(output, 21);
        ciphertext.CopyTo(output, headerLength);
        tag.CopyTo(output, headerLength + ciphertext.Length);

        return output;
    }

    private static ECDiffieHellman CreateEphemeralEcdh(byte[]? privateKey, byte[]? publicKey)
    {
        if (privateKey is null)
        {
            return ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        }

        if (privateKey.Length != 32)
        {
            throw new ArgumentException("Ephemeral private key must be 32 bytes.", nameof(privateKey));
        }

        if (publicKey is null || publicKey.Length != 65 || publicKey[0] != 0x04)
        {
            throw new ArgumentException("Ephemeral public key must be a 65-byte uncompressed P-256 point when private key is specified.", nameof(publicKey));
        }

        return ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint
            {
                X = publicKey[1..33],
                Y = publicKey[33..65]
            },
            D = privateKey
        });
    }

    private static byte[] ExportUncompressedPoint(ECPoint point)
    {
        var x = PadTo32Bytes(point.X!);
        var y = PadTo32Bytes(point.Y!);
        var result = new byte[65];
        result[0] = 0x04;
        x.CopyTo(result, 1);
        y.CopyTo(result, 33);
        return result;
    }

    private static byte[] PadTo32Bytes(byte[] bytes)
    {
        if (bytes.Length == 32) return bytes;
        if (bytes.Length > 32) return bytes[^32..];
        var padded = new byte[32];
        bytes.CopyTo(padded, 32 - bytes.Length);
        return padded;
    }
}
