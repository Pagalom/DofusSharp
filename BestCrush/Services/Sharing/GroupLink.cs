using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.Channels;

namespace BestCrush.Services.Sharing;

internal sealed class GroupLink(TcpClient client) : IDisposable
{
    private const int MaxFrame=2*1024*1024;
    private readonly SslStream stream=new(client.GetStream(),false);
    private readonly Channel<Message> outgoing=Channel.CreateBounded<Message>(64);
    private int closed;

    internal static X509Certificate2 Certificate()
    {
        using var key=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req=new CertificateRequest("CN=BestCrush",key,HashAlgorithmName.SHA256);
        // Schannel needs a key container for the server certificate on Windows.
        using var created=req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-2),DateTimeOffset.UtcNow.AddDays(7));
        var pfx=created.Export(X509ContentType.Pfx);
        try { return X509CertificateLoader.LoadPkcs12(pfx,null,X509KeyStorageFlags.UserKeySet); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }
    internal Task Server(X509Certificate2 cert,CancellationToken ct) =>
        stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions {
            EnabledSslProtocols=SslProtocols.Tls12|SslProtocols.Tls13,ServerCertificate=cert
        },ct);
    internal Task Client(byte[] pin,CancellationToken ct) =>
        stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions {
            TargetHost="BestCrush",EnabledSslProtocols=SslProtocols.Tls12|SslProtocols.Tls13,
            RemoteCertificateValidationCallback=(_,cert,_,_)=>cert!=null &&
                CryptographicOperations.FixedTimeEquals(pin,cert.GetCertHash(HashAlgorithmName.SHA256))
        },ct);

    internal async Task<Message> Read(CancellationToken ct,int limit=MaxFrame)
    {
        var prefix=new byte[4];
        await stream.ReadExactlyAsync(prefix,ct);
        int size=BinaryPrimitives.ReadInt32BigEndian(prefix);
        if(size<=0 || size>limit) throw new InvalidDataException();
        var body=new byte[size];
        await stream.ReadExactlyAsync(body,ct);
        return JsonSerializer.Deserialize<Message>(body) ?? throw new InvalidDataException();
    }

    internal void Post(Message m)
    {
        if(!outgoing.Writer.TryWrite(m)) Dispose();
    }
    internal async Task WriteLoop(CancellationToken ct)
    {
        try
        {
            await foreach(var m in outgoing.Reader.ReadAllAsync(ct))
            {
                var body=JsonSerializer.SerializeToUtf8Bytes(m);
                if(body.Length>MaxFrame) throw new InvalidDataException();
                var prefix=new byte[4];
                BinaryPrimitives.WriteInt32BigEndian(prefix,body.Length);
                await stream.WriteAsync(prefix,ct);
                await stream.WriteAsync(body,ct);
            }
        }
        catch(Exception) { Dispose(); }
    }
    public void Dispose()
    {
        if(Interlocked.Exchange(ref closed,1)!=0) return;
        outgoing.Writer.TryComplete();
        client.Dispose();
        stream.Dispose();
    }
}

internal record JoinCode(IPAddress Address,int Port,string Pin,string Secret)
{
    internal static string NewSecret()=>Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    internal static JoinCode Parse(string code)
    {
        string[] fields=code.Trim().Split(':');
        if(fields.Length!=5 || fields[0]!="BC1" || !IPAddress.TryParse(fields[1],out var ip) ||
           ip.AddressFamily!=AddressFamily.InterNetwork || !int.TryParse(fields[2],out int port) ||
           port is <1024 or >65535 || fields[3].Length!=64 || fields[4].Length!=48 ||
           !fields[3].All(Uri.IsHexDigit) || !fields[4].All(Uri.IsHexDigit))
            throw new InvalidDataException("Invitation incorrecte.");
        return new(ip,port,fields[3],fields[4]);
    }
    public override string ToString()=>$"BC1:{Address}:{Port}:{Pin}:{Secret}";
}
