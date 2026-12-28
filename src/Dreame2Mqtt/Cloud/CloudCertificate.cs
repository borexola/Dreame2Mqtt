using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Dreame2Mqtt.Cloud;

/// <summary>The certificate files cannot be used, said in words for the person who has to fix it.</summary>
public sealed class CloudCertificateException(string message) : Exception(message);

/// <summary>
/// The certificate the bridge shows to the robots, with the intermediate that
/// signed it. A robot accepts only a chain that ends at Dreame's own root, so
/// the files come from the Dreamehome app and never from this project.
/// </summary>
public sealed class CloudCertificate : IDisposable
{
    private readonly X509Certificate2 _leaf;

    private CloudCertificate(X509Certificate2 leaf, SslStreamCertificateContext context, string? warning)
    {
        _leaf = leaf;
        Context = context;
        Warning = warning;
    }

    internal SslStreamCertificateContext Context { get; }

    public string Subject => _leaf.Subject;

    /// <summary>Usable, but probably not what a robot accepts.</summary>
    public string? Warning { get; }

    /// <param name="certificatePath">A PEM file with the certificate and its intermediate, in any order.</param>
    /// <param name="keyPath">A PEM file with the certificate's RSA key, PKCS#1 or PKCS#8, without a password.</param>
    public static CloudCertificate Load(string certificatePath, string keyPath)
    {
        var chainText = Read(certificatePath, "cloud_certificate");
        var keyText = Read(keyPath, "cloud_key");

        var certificates = new X509Certificate2Collection();
        try
        {
            certificates.ImportFromPem(chainText);
        }
        catch (CryptographicException ex)
        {
            throw new CloudCertificateException($"cloud_certificate: {certificatePath} has a certificate that cannot be read: {ex.Message}");
        }

        if (certificates.Count == 0)
        {
            throw new CloudCertificateException($"cloud_certificate: {certificatePath} has no certificate in PEM form (-----BEGIN CERTIFICATE-----)");
        }

        using var key = RSA.Create();
        try
        {
            key.ImportFromPem(keyText);
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            // The library's own message is left out: nothing about the key's content belongs in a log.
            throw new CloudCertificateException(
                $"cloud_key: {keyPath} has no usable RSA key. It must be one PEM key without a password " +
                "(-----BEGIN RSA PRIVATE KEY----- or -----BEGIN PRIVATE KEY-----)");
        }

        var modulus = key.ExportParameters(false).Modulus!;
        var own = certificates.FirstOrDefault(c =>
        {
            using var rsa = c.GetRSAPublicKey();
            return rsa is not null && rsa.ExportParameters(false).Modulus.AsSpan().SequenceEqual(modulus);
        }) ?? throw new CloudCertificateException(
            $"cloud_key: the key in {keyPath} does not belong to any certificate in {certificatePath}");

        var leaf = own.CopyWithPrivateKey(key);
        var others = new X509Certificate2Collection(certificates.Where(c => !ReferenceEquals(c, own)).ToArray());
        var warning = others.Any(c => c.SubjectName.RawData.AsSpan().SequenceEqual(leaf.IssuerName.RawData))
            ? null
            : $"cloud_certificate: {certificatePath} does not hold the intermediate certificate '{leaf.Issuer}'; a robot will probably refuse the connection";

        // Offline: nothing is fetched to complete the chain.
        return new CloudCertificate(leaf, SslStreamCertificateContext.Create(leaf, others, offline: true), warning);
    }

    private static string Read(string path, string setting)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new CloudCertificateException($"{setting}: there is no file {path}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new CloudCertificateException($"{setting}: cannot read {path}: {ex.Message}");
        }
    }

    public void Dispose() => _leaf.Dispose();
}
