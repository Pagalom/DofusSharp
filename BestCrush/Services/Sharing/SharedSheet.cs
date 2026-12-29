using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using BestCrush.Models;

namespace BestCrush.Services.Sharing;

public enum SheetKind { Concassage, Craft, Forgemagie, Analyses }
public record SharedStat(Characteristic Stat, int? Min, int? Max, int? Current, bool Average)
{
    public ForgemagingLine Line() => new() { Characteristic=Stat, Minimum=Min, Maximum=Max, Current=Current, UseAverage=Average };
}
public record Material(string Name, int Quantity, double? Cost);
public record Offer(long Id, int Lot, long Price);
public record SharedFilters(CrushingSearchFilters Search, double? MinimumRoi, double? MinimumGain, bool Complete, bool Fresh)
{
    public static SharedFilters From(SearchItemsModel criteria) => new(CrushingSearchFilters.From(criteria),
        criteria.MinimumRoiPercent,criteria.MinimumBenefit,criteria.CompleteDataOnly,criteria.FreshDataOnly);

    public void ApplyTo(SearchItemsModel criteria)
    {
        Search.ApplyTo(criteria);
        criteria.MinimumRoiPercent=MinimumRoi;
        criteria.MinimumBenefit=MinimumGain;
        criteria.CompleteDataOnly=Complete;
        criteria.FreshDataOnly=Fresh;
    }
}
public record SheetEdit(string Field, int Index = 0, double? Value = null, MarketAnalyticsPreset? Chart = null, SharedFilters? Filters = null);

// Deliberately separate from inventory, FM sessions, price observations and saved presets.
public record SharedSheet(SheetKind Kind, string Server, string Name, long ItemId=0, int Level=0)
{
    public SharedFilters? Filters { get; init; }
    public SharedStat[] Stats { get; init; } = [];
    public ForgemagingRune[] Runes { get; init; } = [];
    public Offer[] Offers { get; init; } = [];
    public Material[] Materials { get; init; } = [];
    public double? Purchase { get; init; }
    public double? Sale { get; init; }
    public double? Sink { get; init; }
    public double Percent { get; init; } = 100;
    public CrushingFocusChoice? Choice { get; init; }
    public MarketAnalyticsPreset? Chart { get; init; }

    public static SharedSheet Roll(SheetKind kind, string server, string name, long id, int level,
        IEnumerable<ForgemagingLine> lines, IEnumerable<ForgemagingRune> runes, ForgemagingCrushContext? context,
        CrushingFocusChoice? choice, double? preview=null) =>
        new(kind, server, name, id, level)
        {
            Stats=lines.Select(x=>new SharedStat(x.Characteristic,x.Minimum,x.Maximum,x.Current,x.UseAverage)).ToArray(),
            Runes=runes.Where(x=>!x.IsSpecial).Select(x=>x with { UnitPrice=null }).ToArray(),
            Offers=context?.ResalePrices.Values.Where(p=>p.Source==MarketPriceSource.InGameAutomatic && !p.IsCleared && p.Price>0)
                .Select(p=>new Offer(p.DofusDbId,p.Quantity,p.Price)).ToArray() ?? [],
            Percent=preview ?? CrushingCoefficient.ForCrush(level,context?.CoefficientPercent,context?.Source),
            Choice=choice
        };

    public CrushingRollEstimate Estimate()
    {
        var prices=Offers.ToDictionary(x=>(x.Id,x.Lot),x=>new MarketPriceObservation {
            ServerName=Server,ObjectType=MarketObjectType.Rune,DofusDbId=x.Id,Quantity=x.Lot,
            Price=x.Price,Source=MarketPriceSource.Manual,ObservedAtUtc=DateTime.UtcNow });
        return ForgemagingCrushAssessment.EstimateRoll(Level, Stats.Select(s=>s.Line()).ToArray(), Runes,
            new(Percent,null){ Source=CoefficientSource.Manual,ResalePrices=prices });
    }

    private static bool Amount(double? n) => n is null or >=0 and <= 1e14;
    public bool Valid() => Enum.IsDefined(Kind) && Server is {Length: >0 and <=64} && Name is {Length: >0 and <=160}
        && (Filters==null || Filters.Search is {Text.Length: <=512,Types.Length: <=128,Runes.Length: <=256,JobIds.Length: <=128}
            && Filters.Search.Runes.All(x=>x is {RuneName.Length: <=256}))
        && Amount(Purchase) && Amount(Sale) && Amount(Sink) && Percent is >0 and <=100000
        && Stats is {Length: <=128} && Stats.All(s=>s!=null && Enum.IsDefined(s.Stat) &&
            s.Current is null or >=-100000 and <=100000 && s.Min is null or >=-100000 and <=100000 &&
            s.Max is null or >=-100000 and <=100000) && Stats.DistinctBy(s=>s.Stat).Count()==Stats.Length
        && Materials is {Length: <=128} && Materials.All(m=>m!=null && m.Name is {Length: <=160} &&
            m.Quantity is >0 and <=1000000 && Amount(m.Cost))
        && Runes is {Length: <=1024} && Runes.All(r=>r!=null && r.Name is {Length: <=160} && Enum.IsDefined(r.Characteristic))
        && Offers is {Length: <=4096} && Offers.All(o=>o!=null && o.Id>0 && o.Lot is 1 or 10 or 100 or 1000 && o.Price>0)
        && Offers.DistinctBy(o=>(o.Id,o.Lot)).Count()==Offers.Length
        && (Kind==SheetKind.Analyses ? Chart is {Series.Count: <=100,MaxQuoteAgeHours: >=1 and <=8760}
            && Chart.Series.All(s=>s is {Members.Count: <=10000, EquipmentTypes.Count: <=256,ItemName.Length: <=256}
                && s.Members.All(m=>m is { Name.Length: <=256 }) && Enum.IsDefined(s.ObjectType))
            : Chart is null && ItemId>0 && Level is >=1 and <=200);

    public SharedSheet Apply(SheetEdit edit)
    {
        var v=edit.Value;
        int i=edit.Index;
        switch(edit.Field)
        {
            case "filters" when Kind==SheetKind.Concassage: return this with {Filters=edit.Filters};
            case "chart" when Kind==SheetKind.Analyses: return this with {Chart=edit.Chart};
            case "purchase": return this with {Purchase=v};
            case "sale": return this with {Sale=v};
            case "sink": return this with {Sink=v};
            case "percent" when v>0: return this with {Percent=v.Value};
            case "auto": return this with {Choice=null};
            case "none": return this with {Choice=new CrushingFocusChoice(null)};
            case "focus" when Stats.Any(s=>(int)s.Stat==i && CrushingFocusRules.CanFocus(s.Line())):
                return this with {Choice=new CrushingFocusChoice((Characteristic)i)};
            case "material" when i>=0 && i<Materials.Length:
                var parts=Materials.ToArray();
                parts[i]=parts[i] with {Cost=v};
                return this with {Materials=parts};
            case "stat" when v is >=-100000 and <=100000 && v==Math.Truncate(v.Value):
                var stats=Stats.ToList();
                var index=stats.FindIndex(x=>(int)x.Stat==i);
                if(index>=0) stats[index]=stats[index] with {Current=(int)v,Average=false};
                else if(Runes.Any(r=>(int)r.Characteristic==i)) stats.Add(new((Characteristic)i,null,null,(int)v,false));
                return this with {Stats=stats.ToArray()};
            default: return this;
        }
    }
}
