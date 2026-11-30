using BestCrush.Domain.Models;
using BestCrush.Services;

namespace Tests.BestCrush;

public sealed class PetFoodFocusTest
{
    private static PetFoodMarketRow Row(long id,bool priced=true)=>new(
        new PetFoodDefinition{DofusDbId=id,Name=$"Aliment {id}",Experience=1},[],null,null,100,
        priced?new MarketPurchaseResult(100,100,100,new Dictionary<int,int>()):null);

    [Fact]
    public void ClickingARowSelectsItsFoodOnceForAllConsumersAndKeepsEarlierSnapshotsImmutable()
    {
        var preferences=new PetFoodPreferences();var previous=preferences.Selection;
        int changes=0;preferences.Changed+=()=>changes++;
        PetFoodMarketRow[] rows=[Row(10),Row(20),Row(30)];
        preferences.Select(20,rows.Select(row=>row.Food.Id));
        var page=preferences.Selection.Resolve(rows);var overlay=preferences.Selection.Resolve(rows);
        Assert.Same(rows[1],page);Assert.Same(page,overlay);
        Assert.Equal(new long[]{10},preferences.Selection.Skipped);
        Assert.Null(previous.FocusedFoodId);Assert.Empty(previous.Skipped);
        preferences.Select(20,rows.Select(row=>row.Food.Id));
        Assert.Equal(1,changes);
    }

    [Fact]
    public void ArrowsAndResetContinueFromTheClickedFood()
    {
        var preferences=new PetFoodPreferences();PetFoodMarketRow[] rows=[Row(10),Row(20),Row(30)];
        preferences.Select(20,[10,20,30]);
        preferences.Skip(20);Assert.Equal(30,preferences.Selection.Resolve(rows)!.Food.Id);
        preferences.Previous();Assert.Equal(20,preferences.Selection.Resolve(rows)!.Food.Id);
        preferences.Previous();Assert.Equal(10,preferences.Selection.Resolve(rows)!.Food.Id);
        preferences.Select(30,[10,20,30]);preferences.Reset();
        Assert.Equal(10,preferences.Selection.Resolve(rows)!.Food.Id);Assert.Equal(0,preferences.Selection.ChoiceDepth);
    }

    [Fact]
    public void ExplicitFocusSurvivesReorderingAndCanSelectAnUnpricedFood()
    {
        var preferences=new PetFoodPreferences();PetFoodMarketRow[] rows=[Row(10),Row(20,false),Row(30)];
        preferences.Select(20,[10,20,30]);
        Assert.Same(rows[1],preferences.Selection.Resolve([rows[2],rows[0],rows[1]]));
        preferences.Reset();Assert.Same(rows[2],preferences.Selection.Resolve([rows[2],rows[0],rows[1]]));
    }

    [Fact]
    public void SelectingFirstFoodStillAllowsReturningToAutomaticBestFood()
    {
        var preferences=new PetFoodPreferences();PetFoodMarketRow[] rows=[Row(10),Row(20)];
        preferences.Select(10,[10,20]);Assert.Equal(1,preferences.Selection.ChoiceDepth);
        preferences.Previous();Assert.Null(preferences.Selection.FocusedFoodId);Assert.Equal(0,preferences.Selection.ChoiceDepth);
        preferences.Select(10,[10,20]);preferences.Reset();Assert.Same(rows[1],preferences.Selection.Resolve([rows[1],rows[0]]));
    }

    [Fact]
    public void UnknownFoodDoesNotChangeTheSharedSelection()
    {
        var preferences=new PetFoodPreferences();var before=preferences.Selection;
        preferences.Select(99,[10,20]);Assert.Same(before,preferences.Selection);
    }
}
