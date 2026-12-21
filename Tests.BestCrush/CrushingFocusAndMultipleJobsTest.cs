using System.Reflection;
using System.Text.Json;
using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using BestCrush.Models;
using BestCrush.Services;
using Tests.BestCrush.Utils;
using static Tests.BestCrush.Utils.EconomicTestData;
using ServerPage = BestCrush.Components.Pages.Server;

namespace Tests.BestCrush;

public sealed class CrushingFocusAndMultipleJobsTest
{
    [Fact]
    public void MultipleProfessionsKeepUnionOfCraftsAndTypesOnBothDisplaysAndSavedFilters()
    {
        Equipment[] items = [new(1) {Name="Anneau",Type=EquipmentType.Ring},
            new(2) {Name="Chapeau",Type=EquipmentType.Hat}, new(3) {Name="Ã‰pÃ©e",Type=EquipmentType.Sword}];
        CraftingJob[] jobs = [new(16,"Bijoutier",[1]),new(27,"Tailleur",[2]),new(11,"Forgeron",[3])];
        var catalog = new EquipmentJobFilterCatalog(jobs,items);
        var model = new SearchItemsModel {CraftJobIds=[16,27]};
        var saved = JsonSerializer.Deserialize<SearchItemsModel>(JsonSerializer.Serialize(model))!;
        Assert.True(saved.CraftJobIds.SetEquals([16,27]));
        Assert.Equal(16,JsonSerializer.Deserialize<SearchItemsModel>("""{"CraftJobId":16}""")!.CraftJobId);
        Assert.Equal(new[]{EquipmentType.Hat,EquipmentType.Ring}.Order(),catalog.TypesForJobs(model.CraftJobIds).Order());
        var state = new OverlayEquipmentSearchState();state.Load(items,[]);state.LoadJobs(jobs);
        state.ImportFilters(CrushingSearchFilters.From(saved));state.Apply();
        Assert.Equal(new long[]{1,2},state.Results.Select(item=>item.DofusDbId));
        var page = new ServerPage {ServerName=Server};const BindingFlags hidden=BindingFlags.Instance|BindingFlags.NonPublic;
        typeof(ServerPage).GetProperty("Model",hidden)!.SetValue(page,model);
        typeof(ServerPage).GetField("_crushingJobCatalog",hidden)!.SetValue(page,catalog);
        var results=(IEnumerable<Equipment>)typeof(ServerPage).GetMethod("FilterItemsCore",hidden)!.Invoke(page,[items,true])!;
        Assert.Equal(state.Results.Select(item=>item.DofusDbId),results.Select(item=>item.DofusDbId));
        state.JobIds.Remove(16);state.JobIds.Add(11);
        state.ExportFilters().ApplyTo(model);
        Assert.True(model.CraftJobIds.SetEquals([11,27]));
        Assert.False(CrushingSearchFilters.From(saved).EquivalentTo(state.ExportFilters()));
    }

    [Fact]
    public void HuntingRemainsAFilterButPaAndRaCannotReturnThroughSavedFilters()
    {
        Rune[] runes = [new(1){Name="Rune de chasse",Characteristic=Characteristic.Hunting},
            new(2){Name="Rune Pa Fo",Characteristic=Characteristic.Strength},
            new(3){Name="Rune Ra Fo",Characteristic=Characteristic.Strength},
            new(4){Name="Rune Fo",Characteristic=Characteristic.Strength}];
        var state=new OverlayEquipmentSearchState();state.Load([],runes);
        Assert.Equal(new long[]{1,4},state.Runes.Select(r=>r.DofusDbId).Order());
        Assert.Equal("Rune de Chasse",runes[0].Name);
        var model=new SearchItemsModel {RuneFilters=runes.Select(r=>new RuneFilterCriterion{
            DofusDbId=r.DofusDbId,Characteristic=r.Characteristic,RuneName=r.Name}).ToList()};
        var filters=CrushingSearchFilters.From(model);state.ImportFilters(filters);
        Assert.True(state.RuneIds.SetEquals([1,4]));
        filters.ApplyTo(model);Assert.Equal(2,model.RuneFilters.Count);
    }

    [Fact]
    public async Task HuntingAndExoticStatsYieldRunesButNeverOfferAFocusAndOverRemainsNative()
    {
        using TestDatabase database=new();using var db=database.CreateContext();
        Rune[] runes=[new(1){Name="Rune Fo",Characteristic=Characteristic.Strength},
            new(2){Name="Rune de chasse",Characteristic=Characteristic.Hunting},
            new(3){Name="Rune Ga Pa",Characteristic=Characteristic.Ap}];
        db.Runes.AddRange(runes);await db.SaveChangesAsync();
        var item=new Equipment(100){Name="Arme",Level=100};
        item.Characteristics.Add(new(item,Characteristic.Strength,1,10));
        item.Characteristics.Add(new(item,Characteristic.Hunting,1,1));
        var roll=new Dictionary<Characteristic,double>{{Characteristic.Strength,20},{Characteristic.Hunting,1},{Characteristic.Ap,1}};
        var pricing=new MarketPriceService(db,new TestDataPriorityProvider());
        var crush=new CrushService(database);
        var calculator=new EquipmentProfitabilityService(null!,crush,new CoefficientService(db,new TestDataPriorityProvider()),
            pricing,new CraftCostService(pricing),Moq.Mock.Of<IBestCrushSettingsProvider>());
        var context=new EquipmentProfitabilityContext{EquipmentPrices=Prices(Price(100,1,100,type:MarketObjectType.Equipment)),
            ResourcePrices=Prices(),RunePrices=Prices(runes.Select(r=>Price(r.DofusDbId,1,100,type:MarketObjectType.Rune)).ToArray()),Coefficients=new()};
        var result=await calculator.CalculateAsync(item,Server,context,includeThresholds:false,allowRemoteCoefficient:false,observedLines:roll);
        Assert.Equal(new Characteristic?[]{null,Characteristic.Strength},result.Scenarios.Select(s=>s.FocusedCharacteristic));
        Assert.Equal(3,result.Scenarios.Single(s=>s.FocusedCharacteristic is null).Runes.Count);
        Assert.Empty(crush.GetFocusedCrushResult(roll,Characteristic.Hunting,100,1));
        Assert.True(CrushingFocusRules.HasExo(item,roll));
        Assert.True(CrushingFocusRules.HasExo(item,new Dictionary<Characteristic,double>{{Characteristic.Hunting,1}}));
        Assert.False(CrushingFocusRules.HasExo(item,new Dictionary<Characteristic,double>{{Characteristic.Strength,20}}));
        var snapshot=new ProfitabilityOverlaySnapshot(item,Server,"Jet rÃ©el",result,100,null,null,[],[],[]){HasExo=true};
        var selection=new OverlayProfitabilitySelection();selection.Reset(snapshot,OverlayAcquisition.Purchase);
        Assert.Equal(Characteristic.Strength,selection.Focus);
        selection.Refresh(snapshot);Assert.Equal(Characteristic.Strength,selection.Focus);
        selection.SelectFocus(null);selection.Refresh(snapshot);Assert.Null(selection.Focus);
        Assert.True(selection.ManualFocus);
        selection.SelectFocus(Characteristic.Strength);selection.Refresh(snapshot);Assert.Equal(Characteristic.Strength,selection.Focus);
        Assert.DoesNotContain(OverlayRoute.PurchaseSale,snapshot.AvailableRoutes);
        selection.SelectRoute(OverlayRoute.PurchaseSale);selection.Refresh(snapshot);Assert.Equal(OverlayRoute.PurchaseCrush,selection.Route);

        var fm=ForgemagingCrushAssessment.EstimateRoll(100,[
            new(){Characteristic=Characteristic.Strength,Minimum=1,Maximum=10,Current=20},
            new(){Characteristic=Characteristic.Hunting,Minimum=1,Maximum=1,Current=1},
            new(){Characteristic=Characteristic.Ap,Current=1}],
            runes.Select(r=>new ForgemagingRune(r.DofusDbId,r.Name,r.Characteristic,1,100)).ToArray(),
            new(100,null){ResalePrices=context.RunePrices});
        Assert.Equal(snapshot.DefaultFocus,fm.Best!.Focus);
        Assert.Equal(snapshot.BestFocus!.AdjustedRuneValue,fm.Best.Value,6);
        Assert.NotNull(fm.Lines.Single(l=>l.Stat==Characteristic.Strength).FocusQuantity);
        Assert.Null(fm.Lines.Single(l=>l.Stat==Characteristic.Hunting).FocusQuantity);
        Assert.Null(fm.Lines.Single(l=>l.Stat==Characteristic.Ap).FocusQuantity);
    }
}
