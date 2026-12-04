using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ControlPlane.Api.Features.Notifications;
using Xunit;

namespace ControlPlane.Api.Tests.Notifications;

public class WebPushCryptoTests
{
    [Fact]
    public void GenerateVapidKeyPair_ProducesValidUncompressedP256Keys()
    {
        var (publicKey, privateKey) = WebPushCrypto.GenerateVapidKeyPair();

        var pubBytes = WebPushCrypto.FromBase64Url(publicKey);
        var privBytes = WebPushCrypto.FromBase64Url(privateKey);

        Assert.Equal(65, pubBytes.Length);
        Assert.Equal(0x04, pubBytes[0]);
        Assert.Equal(32, privBytes.Length);
    }

    [Fact]
    public void CreateVapidAuthorizationHeader_ProducesVerifiableEs256Jwt()
    {
        var (publicKey, privateKey) = WebPushCrypto.GenerateVapidKeyPair();
        var endpoint = new Uri("https://fcm.googleapis.com/fcm/send/sample-token-123");
        var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

        var header = WebPushCrypto.CreateVapidAuthorizationHeader(
            endpoint,
            "mailto:admin@controlplane.local",
            publicKey,
            privateKey,
            now);

        Assert.StartsWith("vapid t=", header);
        Assert.Contains($", k={publicKey}", header);

        var jwt = header["vapid t=".Length..header.IndexOf(", k=", StringComparison.Ordinal)];
        var parts = jwt.Split('.');
        Assert.Equal(3, parts.Length);

        var claimsJson = Encoding.UTF8.GetString(WebPushCrypto.FromBase64Url(parts[1]));
        using var doc = JsonDocument.Parse(claimsJson);
        Assert.Equal("https://fcm.googleapis.com", doc.RootElement.GetProperty("aud").GetString());
        Assert.Equal("mailto:admin@controlplane.local", doc.RootElement.GetProperty("sub").GetString());
        Assert.Equal(now.AddHours(12).ToUnixTimeSeconds(), doc.RootElement.GetProperty("exp").GetInt64());

        var pubBytes = WebPushCrypto.FromBase64Url(publicKey);
        using var ecdsa = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint
            {
                X = pubBytes[1..33],
                Y = pubBytes[33..65]
            }
        });

        var signingInput = Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}");
        var signature = WebPushCrypto.FromBase64Url(parts[2]);

        Assert.True(ecdsa.VerifyData(
            signingInput,
            signature,
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    }

    [Fact]
    public void EncryptPayload_MatchesRfc8291AppendixATestVector()
    {
        // RFC 8291 Appendix A test vector
        var uaPublic = WebPushCrypto.FromBase64Url(
            "BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4");
        var authSecret = WebPushCrypto.FromBase64Url("BTBZMqHH6r4Tts7J_aSIgg");
        var asPrivate = WebPushCrypto.FromBase64Url("yfWPiYE-n46HLnH0KqZOF1fJJU3MYrct3AELtAQ-oRw");
        var asPublic = WebPushCrypto.FromBase64Url(
            "BP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8");
        var salt = WebPushCrypto.FromBase64Url("DGv6ra1nlYgDCS1FRnbzlw");
        var plaintext = Encoding.UTF8.GetBytes("When I grow up, I want to be a watermelon");

        var encrypted = WebPushCrypto.EncryptPayload(
            plaintext,
            uaPublic,
            authSecret,
            ephemeralPrivateKey: asPrivate,
            ephemeralPublicKey: asPublic,
            salt: salt);

        var actualBase64Url = WebPushCrypto.ToBase64Url(encrypted);
        const string expectedBase64Url =
            "DGv6ra1nlYgDCS1FRnbzlwAAEABBBP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A_yl95bQpu6cVPTpK4Mqgkf1CXztLVBSt2Ks3oZwbuwXPXLWyouBWLVWGNWQexSgSxsj_Qulcy4a-fN";

        Assert.Equal(expectedBase64Url, actualBase64Url);
    }
}
