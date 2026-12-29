namespace BestCrush.Services.Sharing;

public record GroupMember(Guid Id,string Alias,int Slot);
public record Invitation(Guid Room,string Alias,SheetKind Kind,string Name);
public record RoomState(Guid Id,Guid Owner,Guid[] Members,SharedSheet Sheet,Guid Editor,string? Workshop=null);
internal record Message(string Op,Guid Room=default,Guid[]? Targets=null,SharedSheet? Sheet=null,SheetEdit? Edit=null,
    GroupMember[]? People=null,Invitation? Invite=null,RoomState? State=null,Guid Self=default,
    string? Alias=null,string? Secret=null,Observation[]? Data=null,int Days=10);

internal sealed class GroupHub(Action<Guid,Message> send)
{
    internal const int Limit=8;
    internal readonly Dictionary<Guid,GroupMember> People=[];
    private readonly Dictionary<Guid,RoomState> rooms=[];
    private readonly HashSet<(Guid Room,Guid Person)> pending=[];
    private readonly Dictionary<Guid,int> sharedDays=[];
    private readonly Dictionary<Guid,string> workshops=[];
    private static readonly string[] Colors=["#E4C27A","#83C5FF","#FF918B","#91D8A5","#C0A2FF","#62DBD8","#F6A2D3","#FFAA69"];
    internal static string Color(int own,int slot) => Colors[own==slot ? 0 : slot==0 ? own : slot];

    internal void Join(Guid id,string alias,int days)
    {
        if(People.Count>=Limit || !ValidAlias(alias) || People.Values.Any(p=>string.Equals(alias,p.Alias,StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Groupe complet ou pseudo indisponible.");
        var slot=Enumerable.Range(0,Limit).First(i=>People.Values.All(p=>p.Slot!=i));
        People.Add(id,new(id,alias,slot));
        sharedDays[id]=Math.Clamp(days,1,30);
        ListMembers();
    }
    internal static bool ValidAlias(string? s)=>s is {Length: >0 and <=24} && s.Trim()==s && !s.Any(char.IsControl);
    private void ListMembers()
    {
        var people=People.Values.OrderBy(p=>p.Slot).ToArray();
        foreach(var id in People.Keys) send(id,new("members",People:people,Self:id));
    }
    internal void Disconnect(Guid id)
    {
        if(!People.Remove(id)) return;
        sharedDays.Remove(id); workshops.Remove(id);
        foreach(var room in rooms.Values.ToArray()) Leave(room,id);
        ListMembers();
    }
    private void Leave(RoomState room,Guid id)
    {
        pending.Remove((room.Id,id));
        if(room.Owner==id || room.Members.All(m=>m==id || m==room.Owner) && !pending.Any(x=>x.Room==room.Id))
        {
            foreach(var who in room.Members.Concat(pending.Where(x=>x.Room==room.Id).Select(x=>x.Person)))
                send(who,new("closed",room.Id));
            pending.RemoveWhere(x=>x.Room==room.Id);
            rooms.Remove(room.Id);
        }
        else if(room.Members.Contains(id))
        {
            send(id,new("closed",room.Id));
            Publish(room with {Members=room.Members.Where(m=>m!=id).ToArray()});
        }
    }
    private void Publish(RoomState room)
    {
        rooms[room.Id]=room;
        foreach(var id in room.Members) send(id,new("state",room.Id,State:room));
    }
    internal void Handle(Guid id,Message m)
    {
        if(!People.TryGetValue(id,out var user)) return;
        if(m.Op=="workshop")
        {
            workshops.Remove(id);
            if(m.Secret is not {Length:64} key)return;
            var peer=workshops.FirstOrDefault(x=>x.Value==key).Key;
            workshops[id]=key;
            if(peer!=Guid.Empty && !rooms.Values.Any(r=>r.Workshop==key || r.Owner==id || r.Owner==peer))
                send(id,new("duo",Self:peer,Secret:key));
            return;
        }
        if(m.Op=="sync")
        {
            sharedDays[id]=Math.Clamp(m.Days,0,30);
            if(sharedDays[id]>0)
                foreach(var (other,days) in sharedDays)
                    if(other!=id && days>0) send(other,new("catchup",Days:days,Self:id));
            return;
        }
        if(m.Op is "data" or "backfill")
        {
            // Zero suspends this participant only. Every other limit belongs to the sender.
            int days=sharedDays[id];
            if(days==0 || m.Data is not {Length: >0 and <=512}) return;
            var rows=m.Data.Where(x=>x!=null && x.Valid(days)).ToArray();
            if(rows.Length==0) return;
            var outbound=new Message("data",Data:rows,Days:days);
            foreach(var (other,activeDays) in sharedDays)
                if(other!=id && activeDays>0 && (m.Op=="data" || m.Self==other))
                    send(other,outbound);
            return;
        }
        if(m.Op=="create" && m.Sheet is { } sheet && sheet.Valid() && rooms.Values.All(x=>x.Owner!=id))
        {
            if(m.Targets is not {Length: >0 and <Limit} || !m.Targets.Any(t=>t!=id && People.ContainsKey(t))) return;
            if(m.Secret!=null)
            {
                if(sheet.Kind!=SheetKind.Forgemagie || m.Targets.Length!=1 || workshops.GetValueOrDefault(id)!=m.Secret ||
                   workshops.GetValueOrDefault(m.Targets[0])!=m.Secret || rooms.Values.Any(r=>r.Workshop==m.Secret))return;
                Publish(new(Guid.NewGuid(),id,[id,m.Targets[0]],sheet,id,m.Secret));
                return;
            }
            var created=new RoomState(Guid.NewGuid(),id,[id],sheet,id);
            Publish(created);
            Invite(created,user,m.Targets);
            return;
        }
        if(!rooms.TryGetValue(m.Room,out var room)) return;
        if(m.Op=="leave") { Leave(room,id); return; }
        if(m.Op=="accept" && pending.Remove((room.Id,id)))
            Publish(room with {Members=[..room.Members,id]});
        if(!room.Members.Contains(id)) return;
        if(m.Op=="invite" && room.Owner==id && m.Targets is {Length: >0 and <Limit}) Invite(room,user,m.Targets);
        if(m.Op=="roll" && room.Workshop is {} match && workshops.GetValueOrDefault(id)==match &&
            m.Sheet is {Kind:SheetKind.Forgemagie} roll && roll.ItemId==room.Sheet.ItemId && roll.Server==room.Sheet.Server && roll.Valid())
        {
            Publish(room with { Editor=id, Sheet=room.Sheet with {Stats=roll.Stats,Sink=roll.Sink} });
        }
        if(m.Op=="edit" && m.Edit!=null)
        {
            var next=room.Sheet.Apply(m.Edit);
            if(!ReferenceEquals(next,room.Sheet) && next.Valid()) Publish(room with {Sheet=next,Editor=id});
        }
    }
    private void Invite(RoomState room,GroupMember user,Guid[] targets)
    {
        foreach(var target in targets.Where(id=>People.ContainsKey(id) && !room.Members.Contains(id)))
            if(pending.Add((room.Id,target)))
                send(target,new("invite",room.Id,Invite:new(room.Id,user.Alias,room.Sheet.Kind,room.Sheet.Name)));
    }
}
