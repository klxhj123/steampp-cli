using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Operators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.OpenSsl;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.X509;
using Org.BouncyCastle.X509.Extension;

namespace SteamPP.CLI.Services;

/// <summary>
/// 证书管理服务 - 生成自签名根证书和域名证书（用于 HTTPS 反向代理 MITM）
/// </summary>
public class CertificateManager
{
    private readonly string _certDir;
    private X509Certificate2? _rootCert;
    private AsymmetricKeyParameter? _rootPrivateKey;
    private readonly Dictionary<string, (X509Certificate2 Cert, AsymmetricKeyParameter Key)> _domainCerts = new();
    private readonly object _lock = new();

    public CertificateManager(string certDir)
    {
        _certDir = certDir;
        Directory.CreateDirectory(_certDir);
    }

    /// <summary>
    /// 获取或创建根证书
    /// </summary>
    public (X509Certificate2 Cert, AsymmetricKeyParameter PrivateKey) GetOrCreateRootCertificate()
    {
        lock (_lock)
        {
            if (_rootCert != null && _rootPrivateKey != null)
                return (_rootCert, _rootPrivateKey);

            string rootCertPath = Path.Combine(_certDir, "root.crt");
            string rootKeyPath = Path.Combine(_certDir, "root.key");

            if (File.Exists(rootCertPath) && File.Exists(rootKeyPath))
            {
                try
                {
                    _rootCert = new X509Certificate2(rootCertPath);
                    _rootPrivateKey = LoadPrivateKey(rootKeyPath);
                    return (_rootCert, _rootPrivateKey);
                }
                catch
                {
                }
            }

            (_rootCert, _rootPrivateKey) = GenerateRootCertificate();
            SaveCertificate(_rootCert, rootCertPath);
            SavePrivateKey(_rootPrivateKey, rootKeyPath);
            RestrictPrivateKeyPermissions(rootKeyPath);

            return (_rootCert, _rootPrivateKey);
        }
    }

    /// <summary>
    /// 获取指定域名的证书（不存在则用根证书签发）
    /// </summary>
    public X509Certificate2 GetOrCreateDomainCertificate(string domain)
    {
        // 消毒域名：只允许字母数字、点、横线、星号（通配符），防止路径穿越
        var safeDomain = SanitizeDomainForFilename(domain);

        lock (_lock)
        {
            if (_domainCerts.TryGetValue(safeDomain, out var cached))
                return cached.Cert;

            string certPath = Path.Combine(_certDir, $"{safeDomain}.crt");
            string keyPath = Path.Combine(_certDir, $"{safeDomain}.key");

            if (File.Exists(certPath) && File.Exists(keyPath))
            {
                try
                {
                    var cert = new X509Certificate2(certPath);
                    var key = LoadPrivateKey(keyPath);
                    _domainCerts[safeDomain] = (cert, key);
                    return cert;
                }
                catch
                {
                }
            }

            var (rootCert, rootKey) = GetOrCreateRootCertificate();
            var (domainCert, domainKey) = GenerateDomainCertificate(domain, rootCert, rootKey);

            SaveCertificate(domainCert, certPath);
            SavePrivateKey(domainKey, keyPath);
            RestrictPrivateKeyPermissions(keyPath);

            _domainCerts[safeDomain] = (domainCert, domainKey);
            return domainCert;
        }
    }

    /// <summary>
    /// 把域名转换成安全文件名，防止路径穿越
    /// </summary>
    private static string SanitizeDomainForFilename(string domain)
    {
        var sb = new StringBuilder(domain.Length);
        foreach (var c in domain)
        {
            if (char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '*')
                sb.Append(c);
            else
                sb.Append('_');
        }
        // 不允许以点开头（隐藏文件）或包含连续点（路径穿越）
        var result = sb.ToString().TrimStart('.');
        while (result.Contains("..")) result = result.Replace("..", ".");
        return string.IsNullOrEmpty(result) ? "unknown" : result;
    }

    /// <summary>
    /// 限制私钥文件权限（仅所有者可读写）
    /// </summary>
    private static void RestrictPrivateKeyPermissions(string keyPath)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch { /* 老版本 .NET 或不支持的文件系统 */ }
    }

    /// <summary>
    /// 获取根证书的 PEM 内容
    /// </summary>
    public string GetRootCertificatePem()
    {
        var (rootCert, _) = GetOrCreateRootCertificate();
        return ExportCertificatePem(rootCert);
    }

    #region 证书生成

    private static string SanitizeDomain(string domain)
    {
        // BouncyCastle X509Name 不支持特殊字符，替换为下划线
        return new string(domain.Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '.' ? c : '_').ToArray());
    }

    private (X509Certificate2 Cert, AsymmetricKeyParameter Key) GenerateRootCertificate()
    {
        var secureRandom = new SecureRandom();
        var keyGenerator = new RsaKeyPairGenerator();
        keyGenerator.Init(new KeyGenerationParameters(secureRandom, 2048));
        var keyPair = keyGenerator.GenerateKeyPair();

        var subjectDN = new X509Name("CN=SteamPP Root CA,O=SteamPP,C=CN");
        var issuerDN = subjectDN;

        var serialNumber = BigInteger.ProbablePrime(120, new SecureRandom());
        var notBefore = DateTime.UtcNow.AddHours(-1);
        var notAfter = DateTime.UtcNow.AddYears(10);

        var certificateGenerator = new X509V3CertificateGenerator();
        certificateGenerator.SetSerialNumber(serialNumber);
        certificateGenerator.SetIssuerDN(issuerDN);
        certificateGenerator.SetSubjectDN(subjectDN);
        certificateGenerator.SetNotBefore(notBefore);
        certificateGenerator.SetNotAfter(notAfter);
        certificateGenerator.SetPublicKey(keyPair.Public);

        certificateGenerator.AddExtension(X509Extensions.BasicConstraints.Id, true,
            new BasicConstraints(true));
        certificateGenerator.AddExtension(X509Extensions.KeyUsage.Id, true,
            new KeyUsage(KeyUsage.KeyCertSign | KeyUsage.CrlSign));

        var signatureFactory = new Asn1SignatureFactory("SHA256WithRSA", keyPair.Private, secureRandom);
        var certificate = certificateGenerator.Generate(signatureFactory);

        var cert = new X509Certificate2(certificate.GetEncoded());
        return (cert, keyPair.Private);
    }

    private (X509Certificate2 Cert, AsymmetricKeyParameter Key) GenerateDomainCertificate(
        string domain, X509Certificate2 rootCert, AsymmetricKeyParameter rootPrivateKey)
    {
        var secureRandom = new SecureRandom();
        var keyGenerator = new RsaKeyPairGenerator();
        keyGenerator.Init(new KeyGenerationParameters(secureRandom, 2048));
        var keyPair = keyGenerator.GenerateKeyPair();

        var serialNumber = BigInteger.ProbablePrime(120, new SecureRandom());
        var notBefore = DateTime.UtcNow.AddHours(-1);
        var notAfter = DateTime.UtcNow.AddYears(2);

        var issuerCert = new X509CertificateParser().ReadCertificate(rootCert.RawData);
        var subjectDN = new X509Name($"CN={SanitizeDomain(domain)},O=SteamPP,C=CN");

        var certificateGenerator = new X509V3CertificateGenerator();
        certificateGenerator.SetSerialNumber(serialNumber);
        certificateGenerator.SetIssuerDN(issuerCert.SubjectDN);
        certificateGenerator.SetSubjectDN(subjectDN);
        certificateGenerator.SetNotBefore(notBefore);
        certificateGenerator.SetNotAfter(notAfter);
        certificateGenerator.SetPublicKey(keyPair.Public);

        certificateGenerator.AddExtension(X509Extensions.BasicConstraints.Id, true,
            new BasicConstraints(false));
        certificateGenerator.AddExtension(X509Extensions.KeyUsage.Id, true,
            new KeyUsage(KeyUsage.DigitalSignature | KeyUsage.KeyEncipherment));

        var subjectAltNames = new GeneralNames(new GeneralName[]
        {
            new GeneralName(GeneralName.DnsName, domain),
            new GeneralName(GeneralName.DnsName, "*." + domain)
        });
        certificateGenerator.AddExtension(X509Extensions.SubjectAlternativeName.Id, false, subjectAltNames);

        certificateGenerator.AddExtension(X509Extensions.ExtendedKeyUsage.Id, false,
            new ExtendedKeyUsage(KeyPurposeID.IdKPServerAuth));

        var signatureFactory = new Asn1SignatureFactory("SHA256WithRSA", rootPrivateKey, secureRandom);
        var certificate = certificateGenerator.Generate(signatureFactory);

        var cert = new X509Certificate2(certificate.GetEncoded());
        return (cert, keyPair.Private);
    }

    #endregion

    #region 序列化 / 反序列化

    private static void SaveCertificate(X509Certificate2 cert, string path)
    {
        var pem = ExportCertificatePem(cert);
        File.WriteAllText(path, pem);
    }

    private static void SavePrivateKey(AsymmetricKeyParameter key, string path)
    {
        using var textWriter = new StreamWriter(path, false, Encoding.ASCII);
        var pemWriter = new PemWriter(textWriter);
        pemWriter.WriteObject(key);
    }

    private static AsymmetricKeyParameter LoadPrivateKey(string path)
    {
        using var textReader = new StreamReader(path, Encoding.ASCII);
        var pemReader = new PemReader(textReader);
        var obj = pemReader.ReadObject();

        if (obj is AsymmetricCipherKeyPair keyPair)
            return keyPair.Private;

        if (obj is AsymmetricKeyParameter privateKey)
            return privateKey;

        throw new InvalidOperationException($"无法解析私钥文件: {path}");
    }

    private static string ExportCertificatePem(X509Certificate2 cert)
    {
        var sb = new StringBuilder();
        sb.AppendLine("-----BEGIN CERTIFICATE-----");
        foreach (var line in Convert.ToBase64String(cert.RawData)
                     .Chunk(64)
                     .Select(c => new string(c)))
        {
            sb.AppendLine(line);
        }
        sb.AppendLine("-----END CERTIFICATE-----");
        return sb.ToString();
    }

    #endregion
}
