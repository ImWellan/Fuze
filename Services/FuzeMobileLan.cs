using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace FusePlayer.Services;

internal sealed class FuzeMobileLan : IDisposable
{
    private static readonly byte[] CertificateEntropy = "Fuze.Mobile.Lan.Tls.v1"u8.ToArray();
    private sealed record Interface(IPAddress Address, IPAddress Mask);
    private readonly Interface[] _interfaces;
    internal X509Certificate2 Certificate { get; }
    internal string Fingerprint { get; }
    internal IEnumerable<IPAddress> Addresses => _interfaces.Select(item => item.Address);

    internal FuzeMobileLan()
    {
        _interfaces = NetworkInterface.GetAllNetworkInterfaces()
            .Where(nic => nic.OperationalStatus == OperationalStatus.Up && nic.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .Select(nic => nic.GetIPProperties())
            .OrderByDescending(properties => properties.GatewayAddresses.Any(gateway => gateway.Address.AddressFamily == AddressFamily.InterNetwork))
            .SelectMany(properties => properties.UnicastAddresses)
            .Where(item => IsPrivate(item.Address) && item.IPv4Mask is not null)
            .Select(item => new Interface(item.Address, item.IPv4Mask))
            .DistinctBy(item => item.Address).Take(8).ToArray();
        if (_interfaces.Length == 0) throw new InvalidOperationException("Connectez ce PC à un réseau local IPv4 privé.");
        Certificate = LoadOrCreateCertificate();
        Fingerprint = Convert.ToHexString(SHA256.HashData(Certificate.RawData));
    }

    internal bool Contains(IPAddress? address)
    {
        if (address is null || !IsPrivate(address)) return false;
        var bytes = address.GetAddressBytes();
        return _interfaces.Any(item =>
        {
            var local = item.Address.GetAddressBytes();
            var mask = item.Mask.GetAddressBytes();
            return mask.Any(value => value != 0) && Enumerable.Range(0, 4).All(i => (local[i] & mask[i]) == (bytes[i] & mask[i]));
        });
    }

    internal IPAddress? AddressForCastReceiver(IPAddress remote)
    {
        if (!IsPrivate(remote)) return null;
        var bytes = remote.GetAddressBytes();
        return _interfaces.FirstOrDefault(item =>
        {
            var mask = item.Mask.GetAddressBytes();
            var local = item.Address.GetAddressBytes();
            return !item.Address.Equals(remote) && mask.Any(value => value != 0) &&
                Enumerable.Range(0, 4).All(i => (local[i] & mask[i]) == (bytes[i] & mask[i]));
        })?.Address;
    }

    private static bool IsPrivate(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var bytes = address.GetAddressBytes();
        return bytes[0] == 10 || (bytes[0] == 192 && bytes[1] == 168) ||
            (bytes[0] == 172 && bytes[1] is >= 16 and <= 31);
    }

    private static X509Certificate2 LoadOrCreateCertificate()
    {
        var path = Path.Combine(StorageRootService.AppDataRoot, "mobile-lan-tls.dat");
        Directory.CreateDirectory(StorageRootService.AppDataRoot);
        if (!File.Exists(path))
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=Fuze Mobile LAN", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
            using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5));
            var exported = created.Export(X509ContentType.Pfx);
            try
            {
                var wrapped = ProtectedData.Protect(exported, CertificateEntropy, DataProtectionScope.CurrentUser);
                var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        output.Write(wrapped);
                        output.Flush(flushToDisk: true);
                    }
                    File.Move(temporary, path, overwrite: false);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
            finally { CryptographicOperations.ZeroMemory(exported); }
        }
        var bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), CertificateEntropy, DataProtectionScope.CurrentUser);
        try { return X509CertificateLoader.LoadPkcs12(bytes, null, X509KeyStorageFlags.UserKeySet); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public void Dispose() => Certificate.Dispose();
}
