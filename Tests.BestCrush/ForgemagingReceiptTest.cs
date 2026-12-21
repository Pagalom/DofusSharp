using BestCrush.Domain.Models;
using BestCrush.Services;

namespace Tests.BestCrush;

public sealed class ForgemagingReceiptTest
{
    private static ForgemagingAttempt Use(long id, double? price, int count, ForgemagingOutcome outcome) =>
        new() { Rune = new(id, "Rune Fo", Characteristic.Strength, 1, price), RuneCount = count, Outcome = outcome };

    [Fact]
    public void RepeatedAttemptsStaySeparateWhileTheReceiptUsesWeightedPrices()
    {
        var session = new ForgemagingSession { Attempts = [
            Use(10, 2, 1, ForgemagingOutcome.Critical), Use(10, 6, 3, ForgemagingOutcome.Failure),
            Use(11, null, 2, ForgemagingOutcome.Neutral), Use(11, 4, 1, ForgemagingOutcome.Neutral)] };
        var receipt = ForgemagingSessionStore.Copy(session).Receipt;
        Assert.Equal(4, session.Attempts.Count);
        Assert.Equal(7, receipt.Count);
        Assert.Equal(24, receipt.KnownCost);
        Assert.Equal(2, receipt.Unpriced);
        Assert.Equal(2, receipt.Lines.Count);
        var first = receipt.Lines.Single(l => l.Count == 4);
        Assert.Equal(5, first.UnitPrice);
        Assert.Equal(3, first.Outcomes[ForgemagingOutcome.Failure]);
        Assert.Null(receipt.Lines.Single(l => l.Count == 3).UnitPrice);
        var history = ForgemagingReceipt.FromHistory(receipt.Breakdown);
        Assert.Equal(receipt.Count, history.Count);
        Assert.Equal(receipt.KnownCost, history.KnownCost);
        Assert.Equal(receipt.Unpriced, history.Unpriced);
    }

    [Fact]
    public void OldEntriesWithoutIdsStayDistinctByName()
    {
        var receipt = ForgemagingReceipt.FromHistory([
            new("Rune Fo", ForgemagingOutcome.Critical, 1, 25, 0),
            new("Rune Fo", ForgemagingOutcome.Neutral, 1, 15, 0),
            new("Rune Ine", ForgemagingOutcome.Failure, 1, 0, 1)]);
        Assert.Equal(2, receipt.Lines.Count);
        Assert.Equal(20, receipt.Lines.Single(l => l.Name == "Rune Fo").UnitPrice);
        Assert.Null(receipt.Lines.Single(l => l.Name == "Rune Ine").UnitPrice);
    }
}
