using System;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Sidekick.Bridge;

// Manages the Bridge's ECDSA P-256 self-signed TLS certificate using SChannel-safe PKCS#12
// UserKeySet storage (never EphemeralKeySet) and Leaf X.509 DER SHA-256 pinning.
internal static class BridgeCertificate
{
    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Sidekick");

    public static string ComputeLeafDerSha256Hex(X509Certificate2 certificate)
        => Convert.ToHexStringLower(SHA256.HashData(certificate.RawData));

    public static X509Certificate2 LoadOrCreate(string? directory = null, IPAddress? lanAddress = null)
    {
        var dir = directory ?? DefaultDirectory;
        Directory.CreateDirectory(dir);
        var pfxPath = Path.Combine(dir, "bridge-cert.pfx");
        var pwdPath = Path.Combine(dir, "bridge-cert.pwd");

        if (File.Exists(pfxPath) && File.Exists(pwdPath))
        {
            try
            {
                var password = UnprotectPassword(File.ReadAllBytes(pwdPath));
                var loaded = X509CertificateLoader.LoadPkcs12FromFile(
                    pfxPath,
                    password,
                    X509KeyStorageFlags.UserKeySet);
                if (loaded.NotAfter > DateTime.UtcNow.AddDays(30) && loaded.HasPrivateKey)
                    return loaded;
                loaded.Dispose();
            }
            catch
            {
                // Corrupt or expired cert/key; regenerate below.
            }
        }

        return Rotate(dir, lanAddress);
    }

    public static X509Certificate2 Rotate(string? directory = null, IPAddress? lanAddress = null)
    {
        var dir = directory ?? DefaultDirectory;
        Directory.CreateDirectory(dir);
        var pfxPath = Path.Combine(dir, "bridge-cert.pfx");
        var pwdPath = Path.Combine(dir, "bridge-cert.pwd");

        // Clean up any prior persisted key container before generating a replacement.
        if (File.Exists(pfxPath) && File.Exists(pwdPath))
        {
            try
            {
                var oldPwd = UnprotectPassword(File.ReadAllBytes(pwdPath));
                using var oldCert = X509CertificateLoader.LoadPkcs12FromFile(pfxPath, oldPwd, X509KeyStorageFlags.UserKeySet);
                if (oldCert.GetECDsaPrivateKey() is ECDsaCng cng)
                    cng.Key.Delete();
            }
            catch { }
        }

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=Sidekick LAN Bridge", ecdsa, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, false));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false)); // Server Authentication

        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        if (lanAddress != null && !IPAddress.IsLoopback(lanAddress))
            san.AddIpAddress(lanAddress);
        req.CertificateExtensions.Add(san.Build());

        var now = DateTimeOffset.UtcNow;
        using var ephemeral = req.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(2));

        var passwordBytes = RandomNumberGenerator.GetBytes(32);
        var password = Convert.ToBase64String(passwordBytes);
        var pfxBytes = ephemeral.Export(X509ContentType.Pfx, password);

        WriteAtomic(pfxPath, pfxBytes);
        WriteAtomic(pwdPath, ProtectPassword(password));

        // Reload via UserKeySet so Windows SChannel SslStream can access the persisted private key.
        return X509CertificateLoader.LoadPkcs12FromFile(
            pfxPath,
            password,
            X509KeyStorageFlags.UserKeySet);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public nint pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        string? szDataDescr,
        nint pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        nint ppszDataDescr,
        nint pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint hMem);

    internal static byte[] ProtectPassword(string password)
    {
        var input = Encoding.UTF8.GetBytes(password);
        var inHandle = GCHandle.Alloc(input, GCHandleType.Pinned);
        try
        {
            var blobIn = new DATA_BLOB { cbData = input.Length, pbData = inHandle.AddrOfPinnedObject() };
            if (!CryptProtectData(ref blobIn, "SidekickBridgeCert", 0, 0, 0, 0x01 /* CRYPTPROTECT_UI_FORBIDDEN */, out var blobOut))
                throw new CryptographicException(Marshal.GetLastWin32Error());
            try
            {
                var result = new byte[blobOut.cbData];
                Marshal.Copy(blobOut.pbData, result, 0, blobOut.cbData);
                return result;
            }
            finally { LocalFree(blobOut.pbData); }
        }
        finally { inHandle.Free(); }
    }

    internal static string UnprotectPassword(byte[] encrypted)
    {
        var inHandle = GCHandle.Alloc(encrypted, GCHandleType.Pinned);
        try
        {
            var blobIn = new DATA_BLOB { cbData = encrypted.Length, pbData = inHandle.AddrOfPinnedObject() };
            if (!CryptUnprotectData(ref blobIn, 0, 0, 0, 0, 0x01 /* CRYPTPROTECT_UI_FORBIDDEN */, out var blobOut))
                throw new CryptographicException(Marshal.GetLastWin32Error());
            try
            {
                var result = new byte[blobOut.cbData];
                Marshal.Copy(blobOut.pbData, result, 0, blobOut.cbData);
                return Encoding.UTF8.GetString(result);
            }
            finally { LocalFree(blobOut.pbData); }
        }
        finally { inHandle.Free(); }
    }

    internal static void WriteAtomic(string path, byte[] data)
    {
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(data);
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }
}
