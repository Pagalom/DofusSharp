using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;

namespace BestCrush.Services.Sharing;

internal sealed class UpnpException(string message) : Exception(message);

internal static class UpnpDiscovery
{
    internal static IPAddress? RouterFor(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)) return null;
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up) continue;
            var properties = adapter.GetIPProperties();
            if (!properties.UnicastAddresses.Any(u => u.Address.Equals(address))) continue;
            foreach (var gateway in properties.GatewayAddresses)
            {
                var ip = gateway.Address;
                if (ip.AddressFamily == AddressFamily.InterNetwork && !ip.Equals(IPAddress.Any) &&
                    !IPAddress.IsLoopback(ip) && !ip.Equals(address)) return ip;
            }
        }
        return null;
    }

    // Only the actual IPv4 gateway on the chosen interface can supply descriptors or SOAP endpoints.
    internal static bool IsGateway(Uri url, IPAddress gateway) =>
        url.IsAbsoluteUri && url.Scheme == Uri.UriSchemeHttp && url.Port > 0 &&
        url.UserInfo.Length == 0 && url.Fragment.Length == 0 && url.Host == gateway.ToString();

    private static HashSet<Uri> WindowsLocations(IPAddress gateway)
    {
        var devices = new HashSet<Uri>();
#if WINDOWS
        try
        {
            using var provider = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Enum\SWD\DAFUPNPPROVIDER");
            if (provider == null) return devices;
            foreach (var key in provider.GetSubKeyNames())
            {
                using var device = provider.OpenSubKey(key);
                if (device?.GetValue("LocationInformation") is string text &&
                    Uri.TryCreate(text, UriKind.Absolute, out var url) && IsGateway(url,gateway))
                    devices.Add(url);
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException) { }
#endif
        return devices;
    }

    private static async Task<HashSet<Uri>> Search(IPAddress local, IPAddress router, CancellationToken ct)
    {
        using var udp = new UdpClient(new IPEndPoint(local, 0));
        udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, local.GetAddressBytes());
        udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 1);
        var multicast = new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900);
        var results = new HashSet<Uri>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        foreach (var type in new[] {"device:InternetGatewayDevice:2", "device:InternetGatewayDevice:1",
                                   "service:WANIPConnection:2", "service:WANIPConnection:1", "service:WANPPPConnection:1"})
        {
            var query = Encoding.ASCII.GetBytes("M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\n" +
                $"MAN: \"ssdp:discover\"\r\nMX: 2\r\nST: urn:schemas-upnp-org:{type}\r\n\r\n");
            await udp.SendAsync(query,multicast,ct).ConfigureAwait(false);
        }
        try
        {
            while (results.Count < 8)
            {
                var reply = await udp.ReceiveAsync(timeout.Token).ConfigureAwait(false);
                if (!reply.RemoteEndPoint.Address.Equals(router) || reply.Buffer.Length > 8192) continue;
                foreach (var header in Encoding.ASCII.GetString(reply.Buffer).Split('\n'))
                    if (header.StartsWith("location:",StringComparison.OrdinalIgnoreCase) &&
                        Uri.TryCreate(header[9..].Trim(), UriKind.Absolute, out var uri) && IsGateway(uri,router))
                        results.Add(uri);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        return results;
    }

    internal static (Uri Control, string Kind)? Endpoint(Uri location, IPAddress router, XDocument xml)
    {
        if (!IsGateway(location,router)) return null;
        var baseAddress = location;
        if (xml.Root?.Elements().FirstOrDefault(e=>e.Name.LocalName=="URLBase")?.Value.Trim() is { Length: >0 } value &&
            (!Uri.TryCreate(value,UriKind.Absolute,out baseAddress) || !IsGateway(baseAddress,router))) return null;
        var services = xml.Descendants().Where(e=>e.Name.LocalName=="service").ToList();
        foreach (var suffix in new[] { "WANIPConnection:2", "WANIPConnection:1", "WANPPPConnection:1" })
        {
            var kind = "urn:schemas-upnp-org:service:" + suffix;
            foreach (var service in services)
            {
                string? Field(string key) => service.Elements().FirstOrDefault(e=>e.Name.LocalName==key)?.Value.Trim();
                if (Field("serviceType")==kind && Field("controlURL") is {Length: >0} control &&
                    Uri.TryCreate(baseAddress,control,out var url) && IsGateway(url,router)) return (url,kind);
            }
        }
        return null;
    }

    internal static async Task<UpnpGateway> Find(IPAddress local, CancellationToken ct)
    {
        var router = RouterFor(local) ?? throw new UpnpException("Aucune passerelle sur cette interface.");
        var known = WindowsLocations(router);
        foreach (var cached in new[]{true,false})
        {
            var locations = cached ? known : await Search(local,router,ct).ConfigureAwait(false);
            foreach (var url in locations.Take(8))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var get = new HttpRequestMessage(HttpMethod.Get,url);
                    var doc = await UpnpGateway.Request(UpnpGateway.Http,get,ct).ConfigureAwait(false);
                    if (Endpoint(url,router,doc) is {} service)
                        return new UpnpGateway(UpnpGateway.Http,service.Control,service.Kind);
                }
                catch (Exception e) when (!ct.IsCancellationRequested &&
                    e is HttpRequestException or IOException or System.Xml.XmlException or OperationCanceledException or UpnpFault) { }
            }
        }
        throw new UpnpException("UPnP IGD introuvable sur cette connexion.");
    }
}
