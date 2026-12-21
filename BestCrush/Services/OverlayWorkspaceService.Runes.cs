using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BestCrush.Services;

public sealed record RuneRankingEntry(Rune Rune,double? Weight,double? Ratio,(int Lot,long Price)? Reference)
{
    public RuneQuote? Quote { get; init; }
    public double? UnitPrice => Quote?.UnitPrice ?? (Reference is { Lot: > 0 } quote ? quote.Price / (double)quote.Lot : null);
    public string Tooltip=>UnitPrice is { } unitPrice
        ? $"{unitPrice:N2} K/u · Densité {Weight:0.##}"
        : "Prix à relever à l’HDV";
}

public sealed partial class OverlayWorkspaceService
{
    public IReadOnlyList<RuneRankingEntry> RuneRanking {get;private set;}=[];
    public string? RuneRankingServer {get;private set;}
    public string? RuneRankingError {get;private set;}
    private volatile bool _runesRequested,_runesDirty=true;
    private int _runesLoading;
    public bool RuneRankingLoading=>Volatile.Read(ref _runesLoading)!=0;
    private void RuneInputsChanged(){_runesDirty=true;}
    internal string? RuneMarketServer => servers.GetMarketViewServer(TargetWindow);
    private string? _runeContextServer;
    private void ReconcileRuneServer()
    {
        var server = RuneMarketServer;
        if (_runeContextServer == server) return;
        _runeContextServer = server;
        RuneRanking = [];
        RuneRankingServer = server;
        RuneRankingError = null;
        RuneInputsChanged();
    }

    internal async Task LoadRuneRankingAsync()
    {
        if(Interlocked.Exchange(ref _runesLoading,1)!=0)return;
        _runesDirty=false;
        var server=RuneMarketServer;
        try
        {
            RuneRankingError=null;
            if(server is null){RuneRanking=[];RuneRankingServer=null;return;}
            using var scope=scopes.CreateScope();var services=scope.ServiceProvider;
            var runes=await services.GetRequiredService<RunesService>().GetLocalRunesAsync(_stop.Token);
            var quotes=await services.GetRequiredService<MarketPriceService>().GetRunePricesAsync(server, _stop.Token);
            var rows=RankRunes(runes,quotes);
            if(server!=RuneMarketServer){RuneInputsChanged();return;}
            RuneRanking=rows;RuneRankingServer=server;
        }
        catch(OperationCanceledException) when(_stop.IsCancellationRequested){}
        catch(Exception ex)
        {
            if(server==RuneMarketServer)RuneRankingError="Classement indisponible";
            logger.LogWarning(ex,"Rune ranking unavailable.");
        }
        finally{Interlocked.Exchange(ref _runesLoading,0);Notify();}
    }
    internal static IReadOnlyList<RuneRankingEntry> RankRunes(IEnumerable<Rune> runes,
        IReadOnlyDictionary<(long DofusDbId,int Quantity),MarketPriceObservation> quotes)=>
        runes.Select(rune=>
        {
            var quote = RuneMarketRanking.Quote(rune.DofusDbId, quotes);
            var weight = RuneMarketRanking.Weight(rune);
            return new RuneRankingEntry(rune, weight, weight is > 0 ? quote?.UnitPrice / weight : null,
                quote is null ? null : (quote.Reference.Quantity, quote.Reference.Price)) { Quote = quote };
        }).OrderByDescending(row=>row.Ratio).ThenBy(row=>row.Rune.Name,StringComparer.CurrentCultureIgnoreCase).ThenBy(row=>row.Rune.DofusDbId).ToArray();
}
