using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AirCastWin.Core.Interfaces;

namespace AirCastWin.GoogleCast;

/// <summary>
/// Proveedor de certificados modular para CastV2 TLS/DeviceAuth.
/// Si existe un archivo PKCS#12 provisionado (cast-cert.pfx), lo usa;
/// de lo contrario genera un certificado autofirmado en memoria para entorno local/Open Screen.
/// </summary>
public sealed class DefaultCastAuthProvider : ICastAuthProvider
{
    private readonly X509Certificate2 _tlsCertificate;
    public bool HasProvisionedCertificate { get; }

    public DefaultCastAuthProvider(string? pfxPath = null, string? pfxPassword = null)
    {
        if (!string.IsNullOrWhiteSpace(pfxPath) && File.Exists(pfxPath))
        {
            _tlsCertificate = new X509Certificate2(pfxPath, pfxPassword, X509KeyStorageFlags.Exportable);
            HasProvisionedCertificate = true;
        }
        else
        {
            _tlsCertificate = CreateSelfSignedCertificate("CN=WinCast CastV2 Receiver");
            HasProvisionedCertificate = false;
        }
    }

    public X509Certificate2 GetTlsCertificate() => _tlsCertificate;

    public byte[]? GetClientAuthCertificateDer() => _tlsCertificate.RawData;

    public byte[]? SignDeviceAuthChallenge(byte[] challengeNonce)
    {
        using var rsa = _tlsCertificate.GetRSAPrivateKey();
        if (rsa is null) return null;
        return rsa.SignData(challengeNonce, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    private static X509Certificate2 CreateSelfSignedCertificate(string subjectName)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest(subjectName, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5));
        // Re-exportar como PFX para que SslStream en Windows pueda acceder a la clave privada
        return new X509Certificate2(cert.Export(X509ContentType.Pfx));
    }
}
