using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Operators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.OpenSsl;
using Org.BouncyCastle.Pkcs;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.X509;
using Org.BouncyCastle.X509.Extension;

namespace SteamPP.CLI.Services;

/// <summary>
/// 证书管理服务 - 生成自签名根证书和域名证书（用于 HTTPS 反向代理 MITM）
/// </summary>
public class CertificateManager
{
    // 内存中最多缓存多少个域名证书，防止任意 SNI 把内存/磁盘撑爆
    private const int MaxCachedDomainCerts = 256;

    private readonly string _certDir;
    private X509Certificate2? _rootCert;
    private AsymmetricKeyParameter? _rootPrivateKey;
    private readonly Dictionary<string, (X509Certificate2 Cert, AsymmetricKeyParameter Key)> _domainCerts = new();
    private readonly Queue<string> _domainCertOrder = new();
    private readonly object _lock = new();

    public CertificateManager(string certDir)
    {
        _certDir = certDir;
        EnsureCertDir();
    }

    /// <summary>
    /// 证书目录里放的是根 CA 私钥，必须是只有当前用户可以进入/写入的目录。
    /// </summary>
    private void EnsureCertDir()
    {
        Directory.CreateDirectory(_certDir);

        if (OperatingSystem.IsWindows())
        {
            RestrictWindowsAcl(_certDir, isDirectory: true);
            return;
        }

        try
        {
            var mode = File.GetUnixFileMode(_certDir);
            if ((mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
            {
                throw new InvalidOperationException(
                    $"证书目录 {_certDir} 允许组或其他用户写入，其他人可以替换根证书与私钥，已拒绝使用。请执行 chmod 700 \"{_certDir}\" 后重试。");
            }

            File.SetUnixFileMode(_certDir,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch
        {
            // 文件系统不支持 Unix 权限位时无法加固，不阻断启动
        }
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
                    var key = LoadPrivateKey(rootKeyPath);
                    _rootCert = AttachPrivateKey(LoadCertificate(rootCertPath), key);
                    _rootPrivateKey = key;
                    return (_rootCert, _rootPrivateKey);
                }
                catch (Exception ex)
                {
                    // 不再自动重建：重建会换掉已经装进系统信任库的根证书，导致所有 HTTPS 静默失效
                    throw new InvalidOperationException(
                        $"根证书加载失败: {rootCertPath} / {rootKeyPath}。" +
                        "为避免静默更换已安装到系统信任库的根证书，已中止启动。" +
                        "请修复这两个文件，或删除整个证书目录后重新执行 'steampp cert install'。" +
                        $"原始错误: {ex.Message}", ex);
                }
            }

            (_rootCert, _rootPrivateKey) = GenerateRootCertificate();
            SaveCertificate(_rootCert, rootCertPath);
            SavePrivateKey(_rootPrivateKey, rootKeyPath);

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
        }

        string certPath = Path.Combine(_certDir, $"{safeDomain}.crt");
        string keyPath = Path.Combine(_certDir, $"{safeDomain}.key");

        // 磁盘加载 / 签发都在锁外完成：RSA 生成很慢，放在锁内会让所有握手串行阻塞
        (X509Certificate2 Cert, AsymmetricKeyParameter Key)? loaded = null;
        if (File.Exists(certPath) && File.Exists(keyPath))
        {
            try
            {
                var key = LoadPrivateKey(keyPath);
                loaded = (AttachPrivateKey(LoadCertificate(certPath), key), key);
            }
            catch
            {
                // 文件损坏则重新签发覆盖
                loaded = null;
            }
        }

        var result = loaded ?? GenerateAndSaveDomainCertificate(domain, certPath, keyPath);

        lock (_lock)
        {
            // 并发下可能已被另一个握手写入，优先复用
            if (_domainCerts.TryGetValue(safeDomain, out var existing))
                return existing.Cert;

            _domainCerts[safeDomain] = result;
            if (!_domainCertOrder.Contains(safeDomain))
                _domainCertOrder.Enqueue(safeDomain);

            while (_domainCertOrder.Count > MaxCachedDomainCerts)
            {
                var evicted = _domainCertOrder.Dequeue();
                if (evicted == safeDomain) continue;

                _domainCerts.Remove(evicted);
                TryDeleteCertFiles(evicted);
            }

            return result.Cert;
        }
    }

    private (X509Certificate2 Cert, AsymmetricKeyParameter Key) GenerateAndSaveDomainCertificate(
        string domain, string certPath, string keyPath)
    {
        var (rootCert, rootKey) = GetOrCreateRootCertificate();
        var generated = GenerateDomainCertificate(domain, rootCert, rootKey);

        SaveCertificate(generated.Cert, certPath);
        SavePrivateKey(generated.Key, keyPath);

        return generated;
    }

    private void TryDeleteCertFiles(string safeDomain)
    {
        try { File.Delete(Path.Combine(_certDir, $"{safeDomain}.crt")); } catch { }
        try { File.Delete(Path.Combine(_certDir, $"{safeDomain}.key")); } catch { }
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
    /// 限制私钥文件权限（仅当前用户可读写）
    /// </summary>
    private static void RestrictPrivateKeyPermissions(string keyPath)
    {
        if (OperatingSystem.IsWindows())
        {
            RestrictWindowsAcl(keyPath, isDirectory: false);
            return;
        }

        try
        {
            File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch { /* 老版本 .NET 或不支持的文件系统 */ }
    }

    [SupportedOSPlatform("windows")]
    private static void RestrictWindowsAcl(string path, bool isDirectory)
    {
        try
        {
            var currentUser = WindowsIdentity.GetCurrent().User;
            if (currentUser == null) return;

            if (isDirectory)
            {
                var dirSecurity = new DirectorySecurity();
                dirSecurity.SetAccessRuleProtection(true, false);
                dirSecurity.AddAccessRule(new FileSystemAccessRule(currentUser, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None,
                    AccessControlType.Allow));
                new DirectoryInfo(path).SetAccessControl(dirSecurity);
            }
            else
            {
                var fileSecurity = new FileSecurity();
                fileSecurity.SetAccessRuleProtection(true, false);
                fileSecurity.AddAccessRule(new FileSystemAccessRule(currentUser, FileSystemRights.FullControl,
                    AccessControlType.Allow));
                new FileInfo(path).SetAccessControl(fileSecurity);
            }
        }
        catch
        {
            // 非 NTFS / 无权限时不阻断启动
        }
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

        var cert = AttachPrivateKey(new X509Certificate2(certificate.GetEncoded()), keyPair.Private);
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

        var cert = AttachPrivateKey(new X509Certificate2(certificate.GetEncoded()), keyPair.Private);
        return (cert, keyPair.Private);
    }

    /// <summary>
    /// 把 BouncyCastle 私钥绑定到证书上（Kestrel 握手要求证书带私钥）。
    /// 通过一次 PKCS#12 往返生成不依赖外部 RSA 实例的自包含证书。
    /// </summary>
    private static X509Certificate2 AttachPrivateKey(X509Certificate2 cert, AsymmetricKeyParameter privateKey)
    {
        if (cert.HasPrivateKey) return cert;

        var privateKeyInfo = PrivateKeyInfoFactory.CreatePrivateKeyInfo(privateKey);
        using var rsa = RSA.Create();
        rsa.ImportPkcs8PrivateKey(privateKeyInfo.GetEncoded(), out _);

        using var withKey = cert.CopyWithPrivateKey(rsa);
        var pfx = withKey.Export(X509ContentType.Pkcs12);

        var result = new X509Certificate2(pfx, (string?)null, X509KeyStorageFlags.EphemeralKeySet);
        if (!result.HasPrivateKey)
            throw new InvalidOperationException("证书私钥绑定失败");

        return result;
    }

    #endregion

    #region 序列化 / 反序列化

    private static X509Certificate2 LoadCertificate(string path)
    {
        var pem = File.ReadAllText(path);
        return pem.Contains("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal)
            ? X509Certificate2.CreateFromPem(pem)
            : new X509Certificate2(path);
    }

    private static void SaveCertificate(X509Certificate2 cert, string path)
    {
        var pem = ExportCertificatePem(cert);
        File.WriteAllText(path, pem);
    }

    private static void SavePrivateKey(AsymmetricKeyParameter key, string path)
    {
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);

        // 先把权限收紧，再写入私钥内容，避免出现“内容已落盘但权限还是默认值”的窗口
        RestrictPrivateKeyPermissions(path);

        using var textWriter = new StreamWriter(stream, Encoding.ASCII);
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
