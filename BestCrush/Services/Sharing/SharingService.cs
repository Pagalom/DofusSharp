using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace BestCrush.Services.Sharing;

internal sealed class SharingService(ObservationStore store,MarketDataChangeNotifier changes,ILogger<SharingService> logger,LiveForgemagingService? fm=null) : IDisposable
{
    private readonly object gate=new();
    private string? workshop;
    private SharedSheet? live;
    internal bool Duo {get; private set;}
    internal void EnableDuo(bool enabled)
    {
        lock(gate)
        {
            Duo=enabled;
            if(!enabled) { workshop=null;live=null;Post(new("workshop")); }
        }
        if(enabled) UpdateWorkshop(life.Token);
    }
    private void UpdateWorkshop(CancellationToken ct)
    {
        if(fm==null || !Duo || !Connected)return;
        var (server,view)=fm.ActiveWorkshop();
        lock(gate)
        {
            if(ct.IsCancellationRequested || !Duo || !Connected)return;
            if(!view.CanTrack || view.Session is not {} item || view.StockKey==null)
            {
                if(workshop!=null){ workshop=null;live=null;Post(new("workshop")); }
                return;
            }
            // Only a group-specific marker for the exact physical item, never a character or inventory ID.
            var key=Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{Members.First(p=>p.Slot==0).Id}:{view.StockKey}")));
            if(workshop==key && live!=null && live.Sink==item.Sink && live.Stats.Length==item.Lines.Count &&
               live.Stats.Zip(item.Lines).All(p=>p.First.Stat==p.Second.Characteristic && p.First.Current==p.Second.Current))return;
            live=SharedSheet.Roll(SheetKind.Forgemagie,server,item.ItemName,item.ItemId,item.Level,item.Lines,view.Runes,view.Crushing,view.CrushFocus) with {Sink=item.Sink};
            if(workshop!=key){ workshop=key;Post(new("workshop",Secret:key)); }
            else if(Rooms.FirstOrDefault(r=>r.Workshop==key) is {} room) Post(new("roll",room.Id,Sheet:live));
        }
    }
    private readonly SemaphoreSlim connections=new(10);
    private readonly SemaphoreSlim history=new(1);
    private CancellationTokenSource life=new();
    private TcpListener? listener;
    private GroupHub? hub;
    private X509Certificate2? cert;
    private GroupLink? host;
    private JoinCode? invite;
    private IPEndPoint? internet;
    private Task portLifetime=Task.CompletedTask;
    private readonly Dictionary<Guid,GroupLink> links=[];
    private Channel<Observation[]> inbox=Channel.CreateBounded<Observation[]>(64);
    internal event Action? Changed;
    internal event Action<SharedSheet>? Select;
    internal event Action<Guid>? Open;
    internal Guid Me { get; private set; }
    internal GroupMember[] Members { get; private set; }=[];
    internal RoomState[] Rooms { get; private set; }=[];
    internal Invitation[] Invitations { get; private set; }=[];
    internal string? Error { get; private set; }
    internal bool IsHost=>hub!=null;
    internal bool Connected=>Members.Length>0;
    internal bool Paused { get; private set; }
    internal int Days { get; private set; }=10;
    internal string? Code=>invite?.ToString();
    internal string? InternetCode
    {
        get
        {
            lock(gate) return internet is {} endpoint && invite is {} code
                ? (code with {Address=endpoint.Address,Port=endpoint.Port}).ToString() : null;
        }
    }
    internal static IPAddress[] Addresses()=>Dns.GetHostAddresses(Dns.GetHostName())
        .Where(ip=>ip.AddressFamily==AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip)).Append(IPAddress.Loopback).Distinct().ToArray();
    internal string Color(GroupMember person)=>GroupHub.Color(Members.FirstOrDefault(x=>x.Id==Me)?.Slot ?? 0,person.Slot);
    internal void Pick(SharedSheet sheet)=>Select?.Invoke(sheet);
    internal void Show(Guid id)=>Open?.Invoke(id);
    internal void Post(Message m)
    {
        lock(gate)
        {
            if(hub!=null) hub.Handle(Me,m);
            else host?.Post(m);
        }
    }

    private void Start(string alias,int days)
    {
        if(!GroupHub.ValidAlias(alias)) throw new InvalidDataException("Pseudo invalide.");
        Stop();
        Days=Math.Clamp(days,1,30);
        Paused=false;
        Error=null;
        Me=Guid.NewGuid();
        inbox=Channel.CreateBounded<Observation[]>(64);
        var ct=life.Token;
        changes.Scanned+=OnScan;
        var reader=inbox.Reader;
        _=Task.Run(()=>ImportLoop(reader,ct),ct);
        _=Task.Run(()=>Watch(ct),ct);
    }
    private IPEndPoint Bind(string alias, IPAddress address, int days)
    {
        Start(alias,days);
        try
        {
            cert=GroupLink.Certificate();
            listener=new TcpListener(address,0);
            listener.Start(10);
            return (IPEndPoint)listener.LocalEndpoint;
        }
        catch { Stop(); throw; }
    }

    private void Publish(string alias, IPEndPoint local, IPEndPoint? external=null)
    {
        internet=external;
        invite=new(local.Address,local.Port,cert!.GetCertHashString(HashAlgorithmName.SHA256),JoinCode.NewSecret());
        hub=new(Send);
        hub.Join(Me,alias,Days);
        _=Accept(listener!,life.Token);
    }

    internal void Host(string alias,IPAddress address,int days)
    {
        lock(gate)
        {
            var local=Bind(alias,address,days);
            try { Publish(alias,local); }
            catch { Stop(); throw; }
        }
    }

    internal Task HostInternet(string alias, IPAddress address, int days,
        Func<IPAddress,CancellationToken,Task<UpnpGateway>>? discover=null)
    {
        lock(gate)
        {
            var local=Bind(alias,address,days);
            var ct=life.Token;
            var ready=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var session=Task.Run(()=>ManagePort(alias,local,discover ?? UpnpDiscovery.Find,ready,ct));
            portLifetime=portLifetime.IsCompleted ? session : Task.WhenAll(portLifetime,session);
            return ready.Task;
        }
    }

    private async Task ManagePort(string alias,IPEndPoint local,
        Func<IPAddress,CancellationToken,Task<UpnpGateway>> discover,TaskCompletionSource ready,CancellationToken ct)
    {
        UpnpGateway.Lease? lease=null;
        try
        {
            using(var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                var gateway=await discover(local.Address,timeout.Token).ConfigureAwait(false);
                lease=await gateway.Open(local,timeout.Token).ConfigureAwait(false);
                lock(gate)
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    Publish(alias,local,lease.Internet);
                    ready.SetResult();
                }
            }
            while(true)
            {
                await Task.Delay(lease.RefreshAfter,ct).ConfigureAwait(false);
                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                await lease.Renew(timeout.Token).ConfigureAwait(false);
            }
        }
        catch(Exception ex) when(ex is not OutOfMemoryException)
        {
            lock(gate)
            {
                if(ct.IsCancellationRequested) ready.TrySetCanceled(ct);
                else
                {
                    var error=ex switch
                    {
                        UpnpException upnp => upnp.Message,
                        UpnpFault f => $"Refus UPnP de la box ({f.Code}).",
                        OperationCanceledException => "La box ne répond pas à temps.",
                        _ => "Accès UPnP impossible. Vérifie la box."
                    };
                    logger.LogWarning("UPnP hosting interrupted ({Reason})",ex.GetType().Name);
                    Stop(ready.Task.IsCompleted ? "Groupe fermé. "+error : null);
                    ready.TrySetException(new UpnpException(error));
                }
            }
        }
        finally
        {
            if(lease!=null && !await lease.Release().ConfigureAwait(false))
                logger.LogWarning("UPnP removal not confirmed; temporary lease left to expire");
        }
    }
    internal async Task Join(string alias,string code,int days)
    {
        var address=JoinCode.Parse(code);
        CancellationToken ct;
        lock(gate) { Start(alias,days); ct=life.Token; }
        var tcp=new TcpClient();
        try
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await tcp.ConnectAsync(address.Address,address.Port,timeout.Token).ConfigureAwait(false);
            var link=new GroupLink(tcp);
            await link.Client(Convert.FromHexString(address.Pin),timeout.Token);
            _=link.WriteLoop(ct);
            link.Post(new("join",Alias:alias,Secret:address.Secret,Days:Days));
            var welcome=await link.Read(timeout.Token);
            if(welcome.Op!="members" || welcome.People==null) throw new InvalidDataException();
            lock(gate)
            {
                ct.ThrowIfCancellationRequested();
                host=link;
                Receive(welcome);
                _=Listen(link,ct);
                Post(new("sync",Days:Days));
                _=SendHistory(Guid.Empty,ct);
            }
        }
        catch
        {
            tcp.Dispose();
            lock(gate) if(!ct.IsCancellationRequested) Stop();
            throw;
        }
    }
    private async Task Accept(TcpListener server,CancellationToken ct)
    {
        try
        {
            while(!ct.IsCancellationRequested)
            {
                var client=await server.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                if(!connections.Wait(0)) { client.Dispose(); continue; }
                _=Serve(client,ct);
            }
        }
        catch(Exception) when(ct.IsCancellationRequested) { }
        catch(Exception ex) { logger.LogWarning(ex,"Group listener stopped"); lock(gate) if(!ct.IsCancellationRequested) Stop("Groupe interrompu."); }
    }
    private async Task Serve(TcpClient tcp,CancellationToken ct)
    {
        using var link=new GroupLink(tcp);
        var id=Guid.NewGuid();
        try
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await link.Server(cert!,timeout.Token);
            var join=await link.Read(timeout.Token,2048);
            lock(gate)
            {
                if(ct.IsCancellationRequested || invite==null || join.Op!="join" || join.Secret is not {Length:48} secret ||
                    !CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(secret),
                        System.Text.Encoding.UTF8.GetBytes(invite.Secret))) return;
                links.Add(id,link);
                _=link.WriteLoop(ct);
                hub!.Join(id,join.Alias!,join.Days);
            }
            while(!ct.IsCancellationRequested)
            {
                var m=await link.Read(ct);
                lock(gate) if(!ct.IsCancellationRequested && links.ContainsKey(id)) hub?.Handle(id,m);
            }
        }
        catch(Exception ex) when(ex is not OutOfMemoryException) { logger.LogDebug("Group peer ended ({Reason})",ex.GetType().Name); }
        finally
        {
            lock(gate) if(links.Remove(id)) hub?.Disconnect(id);
            connections.Release();
        }
    }
    private async Task Listen(GroupLink link,CancellationToken ct)
    {
        try
        {
            while(!ct.IsCancellationRequested)
            {
                var m=await link.Read(ct);
                lock(gate) if(!ct.IsCancellationRequested) Receive(m);
            }
        }
        catch(Exception) { lock(gate) if(!ct.IsCancellationRequested) Stop("Connexion terminée."); }
    }
    private void Send(Guid id,Message m)
    {
        if(id==Me) Receive(m);
        else if(links.TryGetValue(id,out var link)) link.Post(m);
    }
    private void Receive(Message m)
    {
        switch(m.Op)
        {
            case "members" when m.People is {Length: >0 and <=8} people && people.All(p=>p.Slot is >=0 and <8 && GroupHub.ValidAlias(p.Alias)):
                Me=m.Self; Members=people; break;
            case "duo" when Duo && workshop!=null && workshop==m.Secret && live!=null:
                Post(new("create",Targets:[m.Self],Sheet:live,Secret:workshop));return;
            case "invite" when m.Invite!=null:
                if(Invitations.Length<8) Invitations=[..Invitations,m.Invite]; break;
            case "closed":
            case "state":
                var added=Rooms.All(r=>r.Id!=m.Room);
                Invitations=Invitations.Where(x=>x.Room!=m.Room).ToArray();
                Rooms=Rooms.Where(x=>x.Id!=m.Room).ToArray();
                if(m.State is {} room && room.Sheet.Valid() && room.Members.Contains(Me) && Rooms.Length<8)
                {
                    Rooms=[..Rooms,room];
                    if(added) Show(room.Id);
                }
                break;
            case "catchup" when !Paused:
                _=SendHistory(m.Self,life.Token); return;
            case "data" when !Paused && m.Days is >=1 and <=30 && m.Data is {Length: >0 and <=512} rows:
                if(!inbox.Writer.TryWrite(rows.Where(x=>x!=null && x.Valid(m.Days)).ToArray())) { Error="Synchronisation saturée. Relance le rattrapage."; break; }
                return;
            default: return;
        }
        Changed?.Invoke();
    }
    internal void Answer(Invitation invitation,bool accept)
    {
        lock(gate)
        {
            Invitations=Invitations.Where(x=>x.Room!=invitation.Room).ToArray();
            Post(new(accept?"accept":"leave",invitation.Room));
            Changed?.Invoke();
        }
    }
    internal void Rotate(Guid? kick=null)
    {
        lock(gate)
        {
            if(invite==null) return;
            invite=invite with {Secret=JoinCode.NewSecret()};
            if(kick is Guid id && links.Remove(id,out var link)) { hub?.Disconnect(id); link.Dispose(); }
            Changed?.Invoke();
        }
    }
    internal void Pause(bool pause)
    {
        lock(gate)
        {
            Paused=pause;
            fresh.Clear();
            Post(new("sync",Days:pause?0:Days));
            if(!pause) _=SendHistory(Guid.Empty,life.Token);
            Changed?.Invoke();
        }
    }
    private async Task SendHistory(Guid target,CancellationToken ct)
    {
        await Task.Yield();
        try
        {
            await history.WaitAsync(ct);
            try
            {
                await foreach(var data in store.Read(DateTime.UtcNow.AddDays(-Days),ct))
                {
                    lock(gate)
                    {
                        if(ct.IsCancellationRequested || Paused) return;
                        Post(new(target==Guid.Empty?"data":"backfill",Self:target,Data:data));
                    }
                    await Task.Delay(150,ct);
                }
            }
            finally { history.Release(); }
        }
        catch(Exception ex) { Report(ex,ct); }
    }
    private readonly Dictionary<Guid,Observation> fresh=[];
    private void OnScan(Observation data)
    {
        lock(gate)
        {
            if(Connected && !Paused && data.Valid(Days)) fresh[data.Id]=data;
        }
    }
    private async Task Watch(CancellationToken ct)
    {
        while(!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(500,ct);
                UpdateWorkshop(ct);
                lock(gate)
                {
                    if(ct.IsCancellationRequested || !Connected || Paused || fresh.Count==0)continue;
                    foreach(var rows in fresh.Values.Chunk(512)) Post(new("data",Data:rows));
                    fresh.Clear();
                }
            }
            catch(Exception ex) { Report(ex,ct); }
        }
    }
    private async Task ImportLoop(ChannelReader<Observation[]> queue,CancellationToken ct)
    {
        try
        {
            await foreach(var rows in queue.ReadAllAsync(ct))
                if(!Paused && rows.Length>0)
                    try { await store.Import(rows,ct); } catch(Exception ex) { Report(ex,ct); }
        }
        catch(OperationCanceledException) { }
    }
    private void Report(Exception ex,CancellationToken ct)
    {
        if(ct.IsCancellationRequested) return;
        logger.LogWarning(ex,"Group sync interrupted");
        Error="Synchronisation incomplète.";
        Changed?.Invoke();
    }
    internal void Stop(string? error=null)
    {
        lock(gate)
        {
            changes.Scanned-=OnScan;
            fresh.Clear();
            var old=life;
            life=new();
            old.Cancel();
            old.Dispose();
            listener?.Stop(); listener=null;
            host?.Dispose(); host=null;
            foreach(var client in links.Values.ToArray()) client.Dispose();
            links.Clear();
            cert?.Dispose(); cert=null;
            workshop=null;live=null;Duo=false;hub=null; invite=null; internet=null; Members=[]; Rooms=[]; Invitations=[]; Error=error;
            Changed?.Invoke();
        }
    }
    internal Task StopAsync()
    {
        lock(gate) { Stop(); return portLifetime; }
    }
    public void Dispose()=>StopAsync().Wait(TimeSpan.FromSeconds(4));
}
