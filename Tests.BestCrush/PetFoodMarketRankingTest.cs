using BestCrush.Domain.Models;
using BestCrush.Services;

namespace Tests.BestCrush;

public sealed class PetFoodMarketRankingTest
{
    private static PetFoodMarketRow Row(long id,long cost,int quantity=100) => new(
        new PetFoodDefinition{DofusDbId=id,Name=$"Aliment {id}"},[],null,null,quantity,
        new MarketPurchaseResult(cost,quantity,quantity,new Dictionary<int,int>()));

    [Fact]
    public void NoBudgetAddsTenPercentToEachFollowingFoodCostAndItsLotCeilings()
    {
        var rows=PetFoodMarketService.Rank([Row(3,3000),Row(1,1000),Row(2,2000)],null);
        Assert.Equal(new long[]{1,2,3},rows.Select(row=>row.Food.Id));
        Assert.Equal(2200,rows[0].Limit);
        Assert.Equal(22,rows[0].Ceiling());
        Assert.Equal(220,rows[0].Ceiling(10));
        Assert.Equal(2200,rows[0].Ceiling(100));
        Assert.Equal(3300,rows[1].Limit);
        Assert.Null(rows[2].Limit);
        Assert.All(rows,row=>Assert.False(row.OverBudget));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1500)]
    public void ExplicitBudgetOverridesTheTenPercentMargin(long budget)
    {
        var rows=PetFoodMarketService.Rank([Row(1,1000),Row(2,2000)],budget);
        Assert.All(rows,row=>Assert.Equal(budget,row.Limit));
        Assert.Equal(budget/10,rows[0].Ceiling(10));
        Assert.True(rows[1].OverBudget);
    }

    [Fact]
    public void VeryLargeCeilingsAreClampedWithoutOverflow()
    {
        var rows=PetFoodMarketService.Rank([Row(1,1),Row(2,long.MaxValue)],null);
        Assert.Equal(long.MaxValue,rows[0].Limit);
    }
}
