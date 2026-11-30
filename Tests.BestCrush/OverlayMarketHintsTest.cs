using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using BestCrush.Services;
using Tests.BestCrush.Utils;

namespace Tests.BestCrush;

public sealed class OverlayMarketHintsTest
{
    [Fact]
    public void PriceHintsContainOnlyTotalsAndRunesHaveNoHint()
    {
        var craft=new OverlayMarketIndicator("craft","Craft","bi-tools",[new("A",4,100),new("B",2,200)]);
        Assert.Equal($"{300:N0} K",craft.HoverValue);
        Assert.Equal("",new OverlayMarketIndicator("runes","Runes","bi-hexagon",craft.Lines).HoverValue);
        Assert.Equal("—",new OverlayMarketIndicator("craft","Craft","bi-tools",[new("A",1,null)]).HoverValue);
    }

    [Fact]
    public void DofocusCoefficientKeepsItsProvenanceAndPercentageInIndicators()
    {
        var item=new Equipment(1){Name="Barbe de Zatoïshwan"};
        var result=new EquipmentProfitabilityResult(item,new(){DofusDbId=1,ServerName="A",CoefficientPercent=392,Source=CoefficientSource.DofocusInitial,
            ObservedAtUtc=DateTime.UtcNow},null,new([]),[],[]);
        var coefficient=OverlayMarketFreshness.From(item,result).Groups.Single(group=>group.Key=="coefficient");
        Assert.True(coefficient.IsDofocus);
        Assert.Equal($"{392:N2} %",coefficient.HoverValue);
        Assert.Equal("Dofocus",Assert.Single(coefficient.Lines).ObservationLabel);
    }

    [Fact]
    public void MarketPointHintContainsOnlyLocalDateAndTime()
    {
        var at=new DateTime(2026,11,29,12,34,0,DateTimeKind.Utc);
        var line=new OverlayPriceLine("A",1,100){ObservedAtUtc=at};
        Assert.Equal(at.ToLocalTime().ToString("dd/MM/yyyy HH:mm"),line.ObservationLabel);
        Assert.Equal("",(line with{ObservedAtUtc=null}).ObservationLabel);
    }

    [Fact]
    public void CoefficientPopupHasASeparateCompactLayout()
    {
        var popup=new OverlayPopup("coefficient:1:market:A","Coefficient",[]);
        var view=new OverlayWindowView{Id=popup.Key,Title=popup.Title,Kind=WorkspaceOverlayKind.Popup,Popup=popup};
        Assert.Equal(OverlayLayoutKind.PopupCoefficient,OverlayWindowsService.LayoutKind(view));
        Assert.Equal(84,OverlayWindowsService.MinimumHeight(view));
        var layouts=new OverlayLayoutSettingsService(Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".json"));
        var layout=layouts.GetDefaultLayout(OverlayLayoutKind.PopupCoefficient);
        var placed=OverlayLayoutSettingsService.CalculatePopupPlacement(new(0,0,320,500),layout,new(0,0,1920,1080),minimumHeight:84);
        Assert.Equal(92,placed.Height);
    }

    [Fact]
    public async Task DofocusSourceReachesBothWorkshopAndCrushingPage()
    {
        using var database=new TestDatabase();using var db=database.CreateContext();
        db.Equipments.Add(new(1){Name="Objet",Type=EquipmentType.Hat});
        db.CoefficientObservations.Add(new(){DofusDbId=1,ServerName="A",CoefficientPercent=392,
            Source=CoefficientSource.DofocusInitial,ObservedAtUtc=DateTime.UtcNow});
        await db.SaveChangesAsync();
        var priority=new TestDataPriorityProvider();
        var data=new ForgemagingDataService(db,new MarketPriceService(db,priority),new CoefficientService(db,priority));
        Assert.Equal(CoefficientSource.DofocusInitial,(await data.LoadAsync(1,"A",default)).Crushing!.Source);
        Assert.Equal(CoefficientSource.DofocusInitial,(await data.GetCrushingItemMarketAsync(1,"A",default)).Context.Source);
    }
}
