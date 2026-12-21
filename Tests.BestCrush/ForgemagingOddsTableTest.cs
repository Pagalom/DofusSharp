using System.Net;
using BestCrush.Components.Pure;
using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests.BestCrush;

public sealed class ForgemagingOddsTableTest
{
    [Fact]
    public async Task LiveTableShowsAllThreeOddsImagesAndZeroExoWithoutObjectivesOrHistory()
    {
        var session=new ForgemagingSession{Level=100,Lines=[new(){Characteristic=Characteristic.Strength,Current=0,Target=0}]};
        var runes=new ForgemagingRune[]{new(1,"Rune Fo",Characteristic.Strength,1,10){IconId=100},
            new(2,"Rune Pa Fo",Characteristic.Strength,3,20){IconId=101},new(3,"Rune Ra Fo",Characteristic.Strength,10,40){IconId=102}};
        using var provider=new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        var html=await renderer.Dispatcher.InvokeAsync(async()=>WebUtility.HtmlDecode((await renderer.RenderComponentAsync<ForgemagingOddsTable>(
            ParameterView.FromDictionary(new Dictionary<string,object?>{{"Session",session},{"Runes",runes}}))).ToHtmlString()));
        foreach(var rune in runes)
        {
            var odds=ForgemagingPlanner.Evaluate(100,session.Lines,rune);
            Assert.Contains($"img/runes/{rune.IconId}.png",html);
            Assert.Contains($"Succès critique {odds.Critical:0.#} %, succès neutre {odds.Neutral:0.#} %, échec critique {odds.Failure:0.#} %",html);
        }
        Assert.Contains("class=\"sc\"",html);Assert.Contains("class=\"sn\"",html);Assert.Contains("class=\"ec\"",html);
        Assert.DoesNotContain("Objectif",html);Assert.DoesNotContain("Historique",html);Assert.DoesNotContain("type=\"number\"",html);
        Assert.Contains("+ Exo",html);Assert.Contains("rune-exo-picker",html);
        Assert.Contains("Supprimer l’objectif : Force",html);
        Assert.Equal(0,session.Lines[0].Current);
    }

    [Fact]
    public async Task OverlayShowsSuggestedExoOddsWithoutAddingItToTheRoll()
    {
        var session = new ForgemagingSession { Level = 22, Lines = [
            new() { Characteristic = Characteristic.Vitality, Minimum = 26, Maximum = 35, Current = 29 }] };
        var rune = new ForgemagingRune(1, "Rune Fo", Characteristic.Strength, 1, 35);
        var odds = ForgemagingPlanner.Evaluate(session.Level, session.Lines, rune);
        var advice = new CrushingPreparationPlan(null, new(rune, odds, new(Characteristic.Vitality, 4949), 28, false), null, []);
        using var provider = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        var html = await renderer.Dispatcher.InvokeAsync(async () => WebUtility.HtmlDecode(
            (await renderer.RenderComponentAsync<ForgemagingOddsTable>(ParameterView.FromDictionary(
                new Dictionary<string, object?> { ["Session"] = session, ["Runes"] = new[] { rune }, ["Advice"] = advice }))).ToHtmlString()));
        Assert.Contains("Rune Fo", html);
        Assert.Contains($"Succès critique {odds.Critical:0.#} %", html);
        Assert.DoesNotContain("fm-overlay-remove-goal", html);
        Assert.DoesNotContain("<th>Min</th>", html);
        Assert.DoesNotContain("<th>Poids</th>", html);
        Assert.Single(session.Lines);
    }

    [Fact]
    public async Task CompactAdvisorShowsAnActionThenStopsWhenThePurchaseCostExceedsTheGain()
    {
        var session = new ForgemagingSession { Level = 100, Sink = 1, Lines = [
            new() { Characteristic = Characteristic.Strength, Minimum = 1, Maximum = 20, Current = 8 }] };
        var rune = new ForgemagingRune(1, "Rune Fo", Characteristic.Strength, 1, 3) { IconId = 100 };
        var context = new ForgemagingCrushContext(200, DateTime.UtcNow) {
            ResalePrices = new Dictionary<(long,int),MarketPriceObservation> {
                [(1,1)] = Utils.EconomicTestData.Price(1, 1, 11, type: MarketObjectType.Rune) } };
        using var provider = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        Task<string> Render(CrushingPreparationPlan plan, bool compact = true) => renderer.Dispatcher.InvokeAsync(async () =>
            WebUtility.HtmlDecode((await renderer.RenderComponentAsync<FmCrushingAdvice>(
                ParameterView.FromDictionary(new Dictionary<string,object?> {
                    ["Session"] = session, ["Plan"] = plan, ["Compact"] = compact,
                    ["Choice"] = new CrushingFocusChoice(Characteristic.Strength)
                }))).ToHtmlString()));

        var action = CrushingPreparationPlanner.Plan(session, [rune], context, new CrushingFocusChoice(Characteristic.Strength));
        Assert.Same(action.Next!.Odds, action.OddsByRune![1]);
        var html = await Render(action);
        Assert.Contains("Rune Fo", html);
        Assert.Contains("100 %", html);
        Assert.Contains("K / essai", html);
        Assert.DoesNotContain("Après succès critique", html);
        var plan = CrushingPreparationPlanner.Plan(session, [rune with { UnitPrice = 40 }], context);
        foreach (bool compact in new[] { true, false })
        {
            var stop = await Render(plan, compact);
            Assert.Contains("FM suffisante", stop);
            Assert.DoesNotContain("Arrêt", stop);
            Assert.DoesNotContain("K / essai", stop);
            Assert.Contains("Prix incomplets", await Render(plan with { Notices = ["Prix de runes incomplets"] }, compact));
        }
    }

    [Fact]
    public async Task OverlayHidesRemovalForAnExoThatWasGainedThenLost()
    {
        var stat=Characteristic.Chance;
        var session=new ForgemagingSession{Lines=[new(){Characteristic=stat,Current=0,Target=1}],Attempts=[
            new(){Rune=new(1,"Rune Cha",stat,1,10),Before=[new(){Characteristic=stat,Current=0}],After=[new(){Characteristic=stat,Current=1}]},
            new(){Rune=new(2,"Rune Fo",Characteristic.Strength,1,10),Before=[new(){Characteristic=stat,Current=1}],After=[new(){Characteristic=stat,Current=0}]}]};
        using var provider=new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer=new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        var html=await renderer.Dispatcher.InvokeAsync(async()=>(await renderer.RenderComponentAsync<ForgemagingOddsTable>(
            ParameterView.FromDictionary(new Dictionary<string,object?>{{"Session",session}}))).ToHtmlString());
        Assert.DoesNotContain("fm-overlay-remove-goal",html);
    }
}
