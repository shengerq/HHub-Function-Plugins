using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace Hhub.PhoneRemote;

internal sealed record RemoteSettings(string Host = "", string Bind = "", int Port = 8443, string Certificate = "")
{
    [System.Text.Json.Serialization.JsonIgnore]
    public Uri Address => new UriBuilder(Uri.UriSchemeHttps, Host.Trim(), Port).Uri;

    public RemoteSettings ResolveDefaults()
    {
        string bind = string.IsNullOrWhiteSpace(Bind) ? FindLanAddress() : Bind.Trim();
        return this with { Bind = bind, Host = string.IsNullOrWhiteSpace(Host) ? bind : Host.Trim(), Certificate = Certificate.Trim() };
    }

    private static string FindLanAddress() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up
            && adapter.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211
                or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.FastEthernetT)
        .Select(adapter => adapter.GetIPProperties())
        .OrderByDescending(properties => properties.GatewayAddresses.Any(gateway => IsPrivateLan(gateway.Address)))
        .SelectMany(properties => properties.UnicastAddresses)
        .Select(item => item.Address)
        .FirstOrDefault(IsPrivateLan)?.ToString() ?? "";

    private static bool IsPrivateLan(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var ip = address.GetAddressBytes();
        return ip[0] == 10 || ip[0] == 192 && ip[1] == 168 || ip[0] == 172 && ip[1] is >= 16 and <= 31;
    }

    public IPAddress Validate()
    {
        if (!IPAddress.TryParse(Bind.Trim(), out var address) || address.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException("未找到局域网 IPv4 地址，请连接网络或手动填写");
        if (!IPAddress.IsLoopback(address) && !IsPrivateLan(address))
            throw new ArgumentException("远控只允许监听私有 IPv4 地址");
        if (Uri.CheckHostName(Host.Trim()) is not (UriHostNameType.Dns or UriHostNameType.IPv4) || Port is < 1 or > 65535)
            throw new ArgumentException("请填写有效的访问地址和端口");
        return address;
    }

    public X509Certificate2 OpenCertificate()
    {
        Validate();
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        string thumbprint = Certificate.Replace(" ", "", StringComparison.Ordinal);
        var matches = store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false);
        try
        {
            var cert = matches.OfType<X509Certificate2>().FirstOrDefault(item => item.HasPrivateKey
                && item.NotBefore <= DateTime.Now && item.NotAfter >= DateTime.Now && item.MatchesHostname(Address.IdnHost, allowCommonName: false));
            return cert is null ? throw new InvalidOperationException("找不到有效且匹配访问地址的证书或私钥") : new X509Certificate2(cert);
        }
        finally { foreach (var cert in matches) cert.Dispose(); }
    }
}
