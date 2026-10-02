using System.Security.Cryptography;

namespace DotSpark.Viewer;

/// <summary>
/// spark's viewer socket uses RSASSA-PKCS1-v1_5 with SHA-256 over 2048-bit RSA keys
/// (`ViewerSocketConnection.CRYPTO = CryptoAlgorithm.RSA2048`), public keys exchanged as SPKI and
/// private keys stored as PKCS#8.
/// </summary>
public static class SparkCrypto
{
    public const int KeySizeBits = 2048;

    public static RSA CreateKeyPair() => RSA.Create(KeySizeBits);

    public static byte[] ExportPublicKey(AsymmetricAlgorithm key) => key switch
    {
        RSA rsa => rsa.ExportSubjectPublicKeyInfo(),
        _ => throw new NotSupportedException(key.GetType().Name)
    };

    public static byte[] ExportPrivateKey(AsymmetricAlgorithm key) => key switch
    {
        RSA rsa => rsa.ExportPkcs8PrivateKey(),
        _ => throw new NotSupportedException(key.GetType().Name)
    };

    public static RSA ImportPublicKey(ReadOnlySpan<byte> spki)
    {
        var rsa = RSA.Create();
        rsa.ImportSubjectPublicKeyInfo(spki, out _);
        return rsa;
    }

    public static RSA ImportPrivateKey(ReadOnlySpan<byte> pkcs8)
    {
        var rsa = RSA.Create();
        rsa.ImportPkcs8PrivateKey(pkcs8, out _);
        return rsa;
    }

    public static byte[] Sign(RSA key, ReadOnlySpan<byte> data) =>
        key.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

    public static bool Verify(RSA key, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature) =>
        key.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
}
