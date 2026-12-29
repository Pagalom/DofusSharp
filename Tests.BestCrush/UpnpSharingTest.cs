using System.Net;
using System.Xml.Linq;
using BestCrush.Services;
using BestCrush.Services.Sharing;
using Microsoft.Extensions.Logging.Abstractions;
using Tests.BestCrush.Utils;

namespace Tests.BestCrush;

public class UpnpSharingTest
{
    private const string Kind = "urn:schemas-upnp-org:service:WANIPConnection:2";
    private static readonly Uri Url = new("http://192.168.1.1:60001/device/root.xml");
    private static readonly IPEndPoint Local = new(IPAddress.Parse("192.168.1.25"), 45000);

    [Theory]
    [InlineData("/control",true)]
    [InlineData("control",true)]
    [InlineData("http://192.168.1.2/control",false)]
    [InlineData("//example.org/",false)]
    [InlineData("http://localhost/control",false)]
    public void DiscoveryOnlyUsesSelectedRouter(string control,bool allowed)
    {
        var doc = XDocument.Parse($"<root xmlns='urn:schemas-upnp-org:device-1-0'><service><serviceType>{Kind}</serviceType><controlURL>{control}</controlURL></service></root>");
        Assert.Equal(allowed,UpnpDiscovery.Endpoint(Url,IPAddress.Parse(Url.Host),doc)!=null);
        doc.Root!.AddFirst(new XElement("URLBase","http://192.168.1.2/"));
        Assert.Null(UpnpDiscovery.Endpoint(Url,IPAddress.Parse(Url.Host),doc));
    }

    private sealed class Router : HttpMessageHandler
    {
        public string Ip = "23.45.67.89";
        public XElement? Mapping;
        public int Adds, Deletes;
        public bool Busy, PermanentOnly, LostResponse;
        public int? ReturnedLease;
        public UpnpGateway Gateway(HttpClient client) => new(client,Url,Kind);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            XNamespace soap = "http://schemas.xmlsoap.org/soap/envelope/";
            var args = XDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).Root!.Element(soap+"Body")!.Elements().Single();
            var name = args.Name.LocalName;
            Assert.Equal(Url,request.RequestUri);
            Assert.Equal($"\"{Kind}#{name}\"",request.Headers.GetValues("SOAPAction").Single());
            Assert.Equal(Kind,args.Name.NamespaceName);
            HttpResponseMessage Reply(XElement result,HttpStatusCode status=HttpStatusCode.OK) => new(status)
            {
                Content = new StringContent(new XElement(soap+"Envelope",new XElement(soap+"Body",result)).ToString())
            };
            HttpResponseMessage Fault(int error) => Reply(new XElement(soap+"Fault",new XElement("errorCode",error)),HttpStatusCode.InternalServerError);
            var response = new XElement(XName.Get(name+"Response",Kind));
            if(name=="GetExternalIPAddress")
            {
                response.Add(new XElement("NewExternalIPAddress",Ip));
                return Reply(response);
            }
            Assert.Equal("TCP",args.Element("NewProtocol")!.Value);
            Assert.Empty(args.Element("NewRemoteHost")!.Value);
            switch(name)
            {
                case "GetSpecificPortMappingEntry":
                    if (Mapping==null) return Fault(714);
                    Assert.Equal(Mapping.Element("NewExternalPort")!.Value,args.Element("NewExternalPort")!.Value);
                    response.Add(Mapping.Elements().Skip(3));
                    if(ReturnedLease!=null)response.SetElementValue("NewLeaseDuration",ReturnedLease);
                    break;
                case "AddPortMapping":
                    Adds++;
                    Assert.Equal("600",args.Element("NewLeaseDuration")!.Value);
                    if (PermanentOnly) return Fault(725);
                    if (Busy && Adds==1) return Fault(718);
                    Mapping=args;
                    if(LostResponse)throw new HttpRequestException();
                    break;
                case "DeletePortMapping":
                    Deletes++;
                    Assert.Equal(Mapping!.Element("NewExternalPort")!.Value,args.Element("NewExternalPort")!.Value);
                    Mapping=null;
                    break;
                default:throw new InvalidOperationException();
            }
            return Reply(response);
        }
    }

    [Fact] public async Task SingleGroupSupportsBothInvitationsAndRevokesBothTogether()
    {
        using var a=new TestDatabase();using var b=new TestDatabase();
        using var host=new SharingService(new(a,new()),new(),NullLogger<SharingService>.Instance);
        using var guest=new SharingService(new(b,new()),new(),NullLogger<SharingService>.Instance);
        var router=new Router();
        using var client=new HttpClient(router);
        await host.HostInternet("Hote",IPAddress.Loopback,10,(_,_)=>Task.FromResult(router.Gateway(client)));
        var local=JoinCode.Parse(host.Code!);
        var external=JoinCode.Parse(host.InternetCode!);
        Assert.Equal(IPAddress.Loopback,local.Address);
        Assert.Equal(local with {Address=IPAddress.Parse(router.Ip)},external);
        Assert.Equal(local.Port.ToString(),router.Mapping!.Element("NewInternalPort")!.Value);
        Assert.Equal(local.Address.ToString(),router.Mapping!.Element("NewInternalClient")!.Value);
        await guest.Join("Local",host.Code!,10);
        Assert.Equal(2,host.Members.Length);
        host.Rotate();
        Assert.NotEqual(local.Secret,JoinCode.Parse(host.Code!).Secret);
        Assert.Equal(JoinCode.Parse(host.Code!).Secret,JoinCode.Parse(host.InternetCode!).Secret);
        await host.StopAsync();
        Assert.Null(host.InternetCode);
        Assert.Null(host.Code);
        Assert.Equal(1,router.Deletes);
        host.Host("Hote",IPAddress.Loopback,10);
        Assert.Null(host.InternetCode);
        Assert.Equal(1,router.Adds);
    }

    [Fact] public async Task ConflictUsesDifferentPortAndRenewsOnlyItsOwnLease()
    {
        var router=new Router{Busy=true};
        using var client=new HttpClient(router);
        var lease=await router.Gateway(client).Open(Local,default);
        Assert.NotEqual(Local.Port,lease.Internet.Port);
        Assert.Equal(TimeSpan.FromMinutes(5),lease.RefreshAfter);
        await lease.Renew(default);
        Assert.Equal(3,router.Adds);
        router.Mapping!.SetElementValue("NewPortMappingDescription","Another app");
        await Assert.ThrowsAsync<UpnpException>(()=>lease.Renew(default));
        await lease.Release();
        Assert.Equal(3,router.Adds);
        Assert.Equal(0,router.Deletes);
    }

    [Theory]
    [InlineData("10.0.0.1")]
    [InlineData("100.64.1.10")]
    [InlineData("192.168.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("127.0.0.1")]
    public async Task NoMappingBehindAnotherNat(string ip)
    {
        var router=new Router{Ip=ip};
        using var client=new HttpClient(router);
        await Assert.ThrowsAsync<UpnpException>(()=>router.Gateway(client).Open(Local,default));
        Assert.Equal(0,router.Adds);
    }

    [Fact] public async Task LostResponseStillTriggersCleanup()
    {
        var router=new Router{LostResponse=true};
        using var client=new HttpClient(router);
        await Assert.ThrowsAsync<HttpRequestException>(()=>router.Gateway(client).Open(Local,default));
        Assert.Equal(1,router.Deletes);
    }

    [Fact] public async Task RejectPermanentRuleEvenIfAcceptedByRouter()
    {
        var router=new Router{PermanentOnly=true};
        using var client=new HttpClient(router);
        await Assert.ThrowsAsync<UpnpException>(()=>router.Gateway(client).Open(Local,default));
        Assert.Equal(1,router.Adds);
        router.PermanentOnly=false;
        router.ReturnedLease=0;
        await Assert.ThrowsAsync<UpnpException>(()=>router.Gateway(client).Open(Local,default));
        Assert.Equal(1,router.Deletes);
    }

    [Fact] public async Task FailedHostingClearsBothCodesAndAllowsLocalRetry()
    {
        using var db=new TestDatabase();
        using var host=new SharingService(new(db,new()),new(),NullLogger<SharingService>.Instance);
        var router=new Router{PermanentOnly=true};
        using var client=new HttpClient(router);
        await Assert.ThrowsAsync<UpnpException>(()=>host.HostInternet("Hote",IPAddress.Loopback,10,
            (_,_)=>Task.FromResult(router.Gateway(client))));
        Assert.False(host.Connected);
        Assert.Null(host.Code);
        Assert.Null(host.InternetCode);
        host.Host("Hote",IPAddress.Loopback,10);
        Assert.True(host.Connected);
        Assert.NotNull(host.Code);
        Assert.Null(host.InternetCode);
    }

    [Fact] public async Task PublicAddressChangeInvalidatesTheLease()
    {
        var router=new Router();
        using var client=new HttpClient(router);
        var lease=await router.Gateway(client).Open(Local,default);
        router.Ip="23.45.67.90";
        await Assert.ThrowsAsync<UpnpException>(()=>lease.Renew(default));
        Assert.Equal(1,router.Adds);
        Assert.True(await lease.Release());
        Assert.Equal(1,router.Deletes);
    }

    [Fact] public async Task CancelDuringDiscoveryDoesNotPublishGroup()
    {
        using var db=new TestDatabase();
        using var host=new SharingService(new(db,new()),new(),NullLogger<SharingService>.Instance);
        var starting=host.HostInternet("Hote",IPAddress.Loopback,10,async (_,ct)=>{
            await Task.Delay(Timeout.Infinite,ct);
            throw new InvalidOperationException();
        });
        await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(4));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>starting);
        Assert.False(host.Connected);
        Assert.Null(host.Code);
        Assert.Null(host.InternetCode);
    }
}
