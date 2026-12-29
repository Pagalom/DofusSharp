using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace BestCrush.Services.Sharing;

internal sealed class UpnpFault(int code) : Exception
{
    internal int Code => code;
}

internal sealed class UpnpGateway(HttpClient http, Uri control, string kind)
{
    internal static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        UseProxy = false, AllowAutoRedirect = false, UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(2)
    })
    {
        Timeout = TimeSpan.FromSeconds(4), MaxResponseContentBufferSize = 262144
    };

    internal static async Task<XDocument> Request(HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = XmlReader.Create(body, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 262144
        });
        var xml = XDocument.Load(reader);
        if (xml.Descendants().FirstOrDefault(e => e.Name.LocalName == "errorCode") is {} fault &&
            int.TryParse(fault.Value, out int code)) throw new UpnpFault(code);
        response.EnsureSuccessStatusCode();
        return xml;
    }

    private async Task<XElement> Call(string name, CancellationToken ct, params XElement[] fields)
    {
        XNamespace soap = "http://schemas.xmlsoap.org/soap/envelope/";
        XNamespace service = kind;
        var envelope = new XElement(soap + "Envelope",
            new XAttribute(XNamespace.Xmlns + "s", soap.NamespaceName),
            new XAttribute(soap + "encodingStyle", "http://schemas.xmlsoap.org/soap/encoding/"),
            new XElement(soap + "Body", new XElement(service + name, new XAttribute(XNamespace.Xmlns + "u", kind), fields)));
        using var post = new HttpRequestMessage(HttpMethod.Post, control);
        post.Headers.Add("SOAPAction", $"\"{kind}#{name}\"");
        post.Content = new StringContent(envelope.ToString(SaveOptions.DisableFormatting), Encoding.UTF8, "text/xml");
        var doc = await Request(http, post, ct).ConfigureAwait(false);
        return doc.Root?.Element(soap + "Body")?.Element(service + (name + "Response"))
            ?? throw new UpnpException("Réponse UPnP invalide.");
    }

    private static string? Field(XElement response, string name) =>
        response.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim();

    internal static bool Public(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        return ip.GetAddressBytes() is not ([0 or 10 or 127 or >= 224, ..] or [100, >= 64 and <= 127, ..]
            or [169, 254, ..] or [172, >= 16 and <= 31, ..] or [192, 168, ..] or [192, 0, 0 or 2, _]
            or [192, 88, 99, _] or [198, 18 or 19, ..] or [198, 51, 100, _] or [203, 0, 113, _]);
    }

    internal async Task<IPAddress> External(CancellationToken ct)
    {
        var result = await Call("GetExternalIPAddress", ct).ConfigureAwait(false);
        if (!IPAddress.TryParse(Field(result, "NewExternalIPAddress"), out var ip) || !Public(ip))
            throw new UpnpException("La box ne dispose pas d’une IPv4 publique.");
        return ip;
    }

    internal async Task<Lease> Open(IPEndPoint local, CancellationToken ct)
    {
        var ip = await External(ct).ConfigureAwait(false);
        for (int attempt = 0; attempt < 4; attempt++)
        {
            int port = attempt == 0 ? local.Port : RandomNumberGenerator.GetInt32(49152, 65536);
            var lease = new Lease(this, local, new IPEndPoint(ip, port));
            if (await lease.Read(ct).ConfigureAwait(false) != null) continue;
            try
            {
                await lease.Apply(ct).ConfigureAwait(false);
                return lease;
            }
            catch (UpnpFault e) when (e.Code == 718) { continue; }
            catch (UpnpFault e) when (e.Code == 725)
            {
                throw new UpnpException("La box n’accepte que les ouvertures permanentes.");
            }
            catch
            {
                // A lost response does not imply the gateway rejected the request.
                await lease.Release().ConfigureAwait(false);
                throw;
            }
        }
        throw new UpnpException("Aucun port UPnP disponible.");
    }

    internal sealed class Lease(UpnpGateway gateway, IPEndPoint local, IPEndPoint internet)
    {
        private const int Seconds = 600;
        private readonly string tag = "BestCrush-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6));
        internal IPEndPoint Internet => internet;
        internal TimeSpan RefreshAfter { get; private set; }

        private XElement[] Key() => [new("NewRemoteHost", ""), new("NewExternalPort", internet.Port), new("NewProtocol", "TCP")];

        internal async Task<XElement?> Read(CancellationToken ct)
        {
            try { return await gateway.Call("GetSpecificPortMappingEntry", ct, Key()).ConfigureAwait(false); }
            catch (UpnpFault e) when (e.Code == 714) { return null; }
        }

        private bool Owns(XElement? entry) => entry != null &&
            Field(entry, "NewPortMappingDescription") == tag &&
            Field(entry, "NewInternalClient") == local.Address.ToString() &&
            Field(entry, "NewInternalPort") == local.Port.ToString();

        internal async Task Apply(CancellationToken ct)
        {
            await gateway.Call("AddPortMapping", ct, [..Key(), new("NewInternalPort", local.Port),
                new("NewInternalClient", local.Address.ToString()), new("NewEnabled", 1),
                new("NewPortMappingDescription", tag), new("NewLeaseDuration", Seconds)]).ConfigureAwait(false);
            var entry = await Read(ct).ConfigureAwait(false);
            if (!Owns(entry) || Field(entry!, "NewEnabled") is not ("1" or "true") ||
                !int.TryParse(Field(entry!, "NewLeaseDuration"), out var seconds) || seconds is < 30 or > Seconds)
                throw new UpnpException("La box n’a pas confirmé l’ouverture temporaire.");
            RefreshAfter = TimeSpan.FromSeconds(seconds / 2);
        }

        internal async Task Renew(CancellationToken ct)
        {
            if (!(await gateway.External(ct).ConfigureAwait(false)).Equals(internet.Address) ||
                !Owns(await Read(ct).ConfigureAwait(false)))
                throw new UpnpException("Accès Internet modifié. Relance l’hébergement.");
            await Apply(ct).ConfigureAwait(false);
        }

        internal async Task<bool> Release()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try
            {
                if (Owns(await Read(timeout.Token).ConfigureAwait(false)))
                    await gateway.Call("DeletePortMapping", timeout.Token, Key()).ConfigureAwait(false);
                return true;
            }
            catch (Exception e) when (e is not OutOfMemoryException) { return false; }
        }
    }
}
