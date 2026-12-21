using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using static Tests.BestCrush.Utils.EconomicTestData;

namespace Tests.BestCrush;

public sealed class ForgemagingCrushAssessmentTest
{
    private static ForgemagingSession Session() => new() { Level = 100, Sink = 50,
        Lines = [new() { Characteristic = Characteristic.Strength, Current = 10, Target = 20, Minimum = 0, Maximum = 100 }] };
    private static ForgemagingRune Force() => new(1, "Rune Fo", Characteristic.Strength, 1, 3);

    private static ForgemagingCrushContext Context(params (long Id, int Quantity, long Price)[] quotes) =>
        new(200, DateTime.UtcNow)
        {
            ResalePrices = quotes.ToDictionary(quote => (quote.Id, quote.Quantity), quote =>
                Price(quote.Id, quote.Quantity, quote.Price, type: MarketObjectType.Rune))
        };

    [Fact]
    public void AnOverUsesTheLowestUnitPriceEvenFromAnUnreachableBulkLot()
    {
        var session = Session();
        session.Level = 1;
        session.Lines[0].Current = 6;
        session.Lines[0].Target = 7;
        var context = Context((1, 1, 105), (1, 10, 930), (1, 1000, 79_998)) with
            { CoefficientPercent = 128.02008 };

        var result = ForgemagingCrushAssessment.Compare(session, [Force()], context);
        Assert.True(result.IsComplete);
        Assert.Equal(109.40, result.Current!.Value, 2);
        Assert.Equal(110.90, result.Target!.Value, 2);
        Assert.Equal(1.51, result.PreparationCeiling!.Value, 2);
    }

    [Fact]
    public void PreparationChoosesTheBestNetAttemptEvenWhenTheSavedTargetIsInvalid()
    {
        var session = Session();
        session.Lines[0].Target = 100_001;
        var pa = new ForgemagingRune(2, "Rune Pa Fo", Characteristic.Strength, 3, 4);
        var context = Context((1, 1, 11));

        var plan = CrushingPreparationPlanner.Plan(session, [Force(), pa], context);

        Assert.NotNull(plan.Next);
        Assert.Equal(pa, plan.Next.Rune);
        Assert.Equal(344.96, plan.Current!.Value, 2);
        Assert.Equal(441.98, plan.Next.OnCriticalSuccess.Value, 2);
        Assert.Equal(93.02, plan.Next.EstimatedNetGain, 2);
        Assert.True(plan.Next.CoveredBySink);
        Assert.Equal(100_001, session.Lines[0].Target);
        Assert.Equal(10, session.Lines[0].Current);
    }

    [Fact]
    public void SuggestionsRankDistinctAffordableRunesAndKeepTheSelectedFocus()
    {
        var session = Session();
        session.Budget = 15;
        var runes = Enumerable.Range(1, 15).Select(id => Force() with { Id = id, UnitPrice = 16 - id }).ToArray();
        var context = Context((1, 1, 20));
        var plan = CrushingPreparationPlanner.Plan(session, runes, context);
        Assert.Equal(Enumerable.Range(6, 10).Reverse().Select(id => (long)id),
            plan.Suggestions.Select(s => s.Rune.Id));
        Assert.Same(plan.Suggestions[0], plan.Next);
        Assert.All(plan.Suggestions, step => Assert.True(step.EstimatedNetGain > 0));
        Assert.Same(plan, plan.SelectRune(1));
        var chosen = plan.SelectRune(9);
        Assert.Equal(9, chosen.Next!.Rune.Id);
        Assert.Same(plan.Suggestions, chosen.Suggestions);
        Assert.Equal(15, plan.Next!.Rune.Id);
        session.Budget = 2;
        var manual = CrushingPreparationPlanner.Plan(session, runes, context, new CrushingFocusChoice(Characteristic.Strength));
        Assert.Equal(2, manual.Suggestions.Count);
        Assert.All(manual.Suggestions, step => Assert.Equal(Characteristic.Strength, step.OnCriticalSuccess.Focus));
        session.Budget = 0;
        Assert.Empty(CrushingPreparationPlanner.Plan(session, runes, context).Suggestions);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(12)]
    public void MenuOnlyIncludesProfitableAttempts(int profitable)
    {
        var session = Session();
        session.Sink = 0;
        var runes = Enumerable.Range(1, 15).Select(id => Force() with { Id = id, UnitPrice = id <= profitable ? 3 : 20 }).ToArray();
        var plan = CrushingPreparationPlanner.Plan(session, runes, Context((1, 1, 11)));
        Assert.Equal(Math.Min(profitable, 10), plan.Suggestions.Count);
        Assert.All(plan.Suggestions, step => Assert.True(step.EstimatedNetGain > 0));
        Assert.Same(plan.Suggestions.FirstOrDefault(), plan.Next);
        Assert.Same(plan, plan.SelectRune(15));
    }

    [Fact]
    public void PreparationCanStopForRiskBudgetOrMissingPrices()
    {
        var session = Session();
        var context = Context((1, 1, 11));
        session.Sink = 0;
        var expensive = Force() with { UnitPrice = 20 };
        var risky = CrushingPreparationPlanner.Plan(session, [expensive], context);
        Assert.Equal(PreparationStatus.Stop, risky.Status);
        Assert.Null(risky.Next);
        Assert.Empty(risky.Suggestions);
        Assert.Contains("Conservez le jet actuel", risky.StopReason);

        var cheap = CrushingPreparationPlanner.Plan(session, [Force()], context).Next!;
        Assert.False(cheap.CoveredBySink);
        Assert.Equal(34.496, cheap.EstimatedLossOnNonCritical, 3);
        Assert.Equal(32.34 - .415 * 34.496 - 3, cheap.EstimatedNetGain, 4);

        session.Sink = 1;
        var safe = CrushingPreparationPlanner.Plan(session, [expensive], context).Next!;
        Assert.True(safe.CoveredBySink);
        Assert.Equal(12.34, safe.EstimatedNetGain, 2);
        session.Budget = 2;
        Assert.Equal(PreparationStatus.Budget, CrushingPreparationPlanner.Plan(session, [Force()], context).Status);

        session.Budget = null;
        var incomplete = CrushingPreparationPlanner.Plan(session, [Force()], Context());
        Assert.Null(incomplete.Next);
        Assert.Contains("données", incomplete.StopReason);
    }

    [Fact]
    public void FocusChangesTheRecommendedRuneAndNeverSwitchesDuringAnAttempt()
    {
        var session = Session();
        session.Lines.Add(new() { Characteristic = Characteristic.Intelligence, Current = 10, Minimum = 0, Maximum = 100 });
        ForgemagingRune[] runes = [Force(), new(2, "Rune Ine", Characteristic.Intelligence, 1, 1)];
        var prices = Context((1, 1, 10), (2, 1, 30));
        var auto = CrushingPreparationPlanner.Plan(session, runes, prices);
        Assert.Equal(Characteristic.Intelligence, auto.Current!.Focus);
        var all = CrushingPreparationPlanner.Plan(session, runes, prices, new CrushingFocusChoice(null));
        Assert.Null(all.Current!.Focus);
        Assert.Equal(2, all.Next!.Rune.Id);
        Assert.Equal(87.2, all.Next.EstimatedNetGain, 2);

        var focus = new CrushingFocusChoice(Characteristic.Strength);
        var fo = CrushingPreparationPlanner.Plan(session, runes, prices, focus);
        Assert.Equal(1, fo.Next!.Rune.Id);
        Assert.Equal(26.4, fo.Next.EstimatedNetGain, 2);
        Assert.Equal(focus.Stat, fo.Next.OnCriticalSuccess.Focus);
        var secondary = CrushingPreparationPlanner.Plan(session, [Force() with { UnitPrice = 50 }, runes[1]],
            Context((1, 1, 10)), focus);
        Assert.Equal(2, secondary.Next!.Rune.Id);
        Assert.Equal(13.7, secondary.Next.EstimatedNetGain, 2);
    }

    [Fact]
    public void PartialSinkOnlyExposesTheUncoveredWeightEvenWithAnAssumedCoefficient()
    {
        var session = Session();
        session.Sink = 1;
        var pa = new ForgemagingRune(2, "Rune Pa Fo", Characteristic.Strength, 3, 4);
        var prices = Context((1, 1, 11)) with { Source = CoefficientSource.Unknown };
        var plan = CrushingPreparationPlanner.Plan(session, [Force(), pa], prices);
        Assert.True(plan.AssumedCoefficient);
        Assert.Equal(pa, plan.Next!.Rune);
        Assert.Equal(34.496, plan.Next.EstimatedLossOnNonCritical, 3);
        Assert.Equal(48.51 - .415 * 34.496 - 4, plan.Next.EstimatedNetGain, 4);
    }

    [Fact]
    public void OverOnKatarIsWorthLessOnAverageThanAfterACriticalSuccess()
    {
        var session = Session();
        session.Level = 162;
        session.Budget = 500;
        session.Lines = [
            new() { Characteristic = Characteristic.Strength, Current = 44, Minimum = 31, Maximum = 50 },
            new() { Characteristic = Characteristic.Critical, Current = 5, Minimum = 4, Maximum = 5 }];
        var prices = Context((2, 100, 399803)) with { CoefficientPercent = 363.63159 };
        var plan = CrushingPreparationPlanner.Plan(session,
            [new(1, "Rune Ra Fo", Characteristic.Strength, 10, 463),
             new(2, "Rune Cri", Characteristic.Critical, 1, 3998.03)], prices, new CrushingFocusChoice(Characteristic.Critical));
        var next = plan.Next!;
        Assert.Equal("Over", next.Odds.Regime);
        double increase = next.OnCriticalSuccess.Value - plan.Current!.Value;
        Assert.Equal(16848, Math.Round(increase - 463));
        Assert.Equal(increase * next.Odds.Success - 463, next.EstimatedNetGain, 4);
        Assert.InRange(next.EstimatedNetGain, 1, 16847);
    }

    [Fact]
    public void ExoContributesWeightButNeitherExoNorHuntingCanBeFocused()
    {
        var session = Session();
        session.Lines.Add(new() { Characteristic = Characteristic.Intelligence, Current = 2 });
        session.Lines.Add(new() { Characteristic = Characteristic.Hunting, Current = 1, Minimum = 1, Maximum = 1 });
        var context = Context((1, 1, 11));
        foreach (var stat in new[] { Characteristic.Intelligence, Characteristic.Hunting })
            Assert.Equal(PreparationStatus.InvalidFocus,
                CrushingPreparationPlanner.Plan(session, [Force()], context, new CrushingFocusChoice(stat)).Status);
        var plan = CrushingPreparationPlanner.Plan(session, [Force()], context, new CrushingFocusChoice(Characteristic.Strength));
        Assert.True(plan.Current!.Value > 344.96);
        Assert.True(plan.Next!.EstimatedLossOnNonCritical > 0);
    }

    [Fact]
    public void MissingPricesNeverMakeAnAttemptFreeAndDoNotHideAUsableFocus()
    {
        var session = Session();
        session.Lines.Add(new() { Characteristic = Characteristic.Intelligence, Current = 10, Minimum = 0, Maximum = 100 });
        var context = Context((1, 1, 11));
        var unknown = new ForgemagingRune(2, "Rune Ine", Characteristic.Intelligence, 1, null);
        var priced = CrushingPreparationPlanner.Plan(session, [Force(), unknown], context);
        Assert.Equal(Characteristic.Strength, priced.Current!.Focus);
        Assert.Equal(1, priced.Next!.Rune.Id);
        Assert.NotEmpty(priced.Notices);
        var stop = CrushingPreparationPlanner.Plan(session, [Force() with { UnitPrice = 99 }, unknown], context);
        Assert.Equal(PreparationStatus.Stop, stop.Status);
        Assert.NotEmpty(stop.Notices);
        var noPrice = CrushingPreparationPlanner.Plan(session, [Force() with { UnitPrice = null }, unknown], context);
        Assert.Equal(PreparationStatus.Incomplete, noPrice.Status);
        Assert.Null(noPrice.Next);
    }

    [Fact]
    public void AutoStillComparesNativeFocusOnExoticRollAndRespectsExplicitNoFocus()
    {
        var session = Session();
        session.Lines.Add(new() { Characteristic = Characteristic.Intelligence, Current = 1 });
        var prices = Context((1, 1, 500), (2, 1, 1));
        ForgemagingRune[] runes = [Force(), new(2, "Rune Ine", Characteristic.Intelligence, 1, 1)];
        var auto = CrushingPreparationPlanner.Plan(session, runes, prices);
        var manual = CrushingPreparationPlanner.Plan(session, runes, prices, new CrushingFocusChoice(Characteristic.Strength));
        var none = CrushingPreparationPlanner.Plan(session, runes, prices, new CrushingFocusChoice(null));
        Assert.Equal(Characteristic.Strength, auto.Current!.Focus);
        Assert.Equal(manual.Current!.Value, auto.Current.Value);
        Assert.Null(none.Current!.Focus);
        Assert.True(auto.Current.Value > none.Current.Value);
        var expensiveExo = CrushingPreparationPlanner.Plan(session, runes, Context((1, 1, 1), (2, 1, 500)));
        Assert.Null(expensiveExo.Current!.Focus);
    }

    [Fact]
    public void ExoCanImproveAnIntelligenceFocusWithoutBecomingAFocus()
    {
        var session = Session();
        session.Lines = [new() { Characteristic = Characteristic.Intelligence, Current = 10, Minimum = 0, Maximum = 100 }];
        ForgemagingRune[] runes = [new(2, "Rune Ine", Characteristic.Intelligence, 1, 10000), Force()];
        var prices = Context((2, 1, 500), (1, 1, 3));
        var plan = CrushingPreparationPlanner.Plan(session, runes, prices);
        Assert.Equal(Characteristic.Strength, plan.Next!.Rune.Characteristic);
        Assert.Equal("Exo", plan.Next.Odds.Regime);
        Assert.Equal(Characteristic.Intelligence, plan.Next.OnCriticalSuccess.Focus);
        Assert.True(plan.Next.EstimatedNetGain > 0);
        session.Lines.Add(new() { Characteristic = Characteristic.Strength, Current = 1 });
        var after = CrushingPreparationPlanner.Plan(session, runes, prices);
        Assert.Equal(Characteristic.Intelligence, after.Current!.Focus);
        Assert.Equal(plan.Next.OnCriticalSuccess.Value, after.Current.Value, 6);
    }

    [Fact]
    public void AutoComparesRuneAndFocusTogetherAgainstBestCurrentSale()
    {
        var session = Session();
        foreach (var stat in new[] { Characteristic.Intelligence, Characteristic.Agility, Characteristic.Chance })
            session.Lines.Add(new() { Characteristic = stat, Current = 10, Minimum = 0, Maximum = 100 });
        ForgemagingRune[] runes = [Force() with { UnitPrice = 1000 },
            new(2, "Rune Ine", Characteristic.Intelligence, 1, 1),
            new(3, "Rune Age", Characteristic.Agility, 1, 1000), new(4, "Rune Cha", Characteristic.Chance, 1, 1000)];
        var prices = Context((1, 1, 30), (2, 10, 299), (3, 1, 1), (4, 1, 1));
        var auto = CrushingPreparationPlanner.Plan(session, runes, prices);
        var manual = CrushingPreparationPlanner.Plan(session, runes, prices, new CrushingFocusChoice(Characteristic.Strength));
        Assert.Equal(Characteristic.Strength, auto.Current!.Focus);
        Assert.Equal(Characteristic.Intelligence, auto.Next!.OnCriticalSuccess.Focus);
        Assert.Equal(Characteristic.Strength, manual.Next!.OnCriticalSuccess.Focus);
        Assert.True(auto.Next.EstimatedNetGain > manual.Next.EstimatedNetGain);
        Assert.Equal(auto.Next.OnCriticalSuccess.Value - auto.Current.Value - 1, auto.Next.EstimatedNetGain, 6);
        var cheaper = CrushingPreparationPlanner.Plan(session, runes, Context((1, 1, 30), (2, 1, 25), (3, 1, 1), (4, 1, 1)));
        Assert.Equal(Characteristic.Strength, cheaper.Next!.OnCriticalSuccess.Focus);
    }

    [Fact]
    public void CeilingIsTheDifferenceOfTerminalValuesNotAnEstimatedFmExpense()
    {
        var session = Session(); var context = Context((1, 1, 11));
        var result = ForgemagingCrushAssessment.Compare(session, [Force()], context);
        Assert.True(result.IsComplete); Assert.Equal(344.96, result.Current!.Value, 2); Assert.Equal(668.36, result.Target!.Value, 2);
        Assert.Equal(323.40, result.PreparationCeiling!.Value, 2); Assert.Equal(10, session.Lines[0].Current);
        Assert.Equal(50, session.Sink); Assert.Empty(session.Attempts);
    }

    [Fact]
    public void SacrificingHeavyLineDeductsItsExistingCrushValue()
    {
        var session = Session(); session.Lines[0].Current = 0; session.Lines[0].Target = 50;
        session.Lines.Add(new() { Characteristic = Characteristic.Ap, Current = 1, Target = 0, Minimum = 1, Maximum = 1 });
        var result = ForgemagingCrushAssessment.Compare(session, [Force(), new(2, "Rune Ga Pa", Characteristic.Ap, 1, 1000)], Context((1, 1, 11), (2, 1, 1001)));
        Assert.Equal(2962.56, result.Current!.Value, 2); Assert.Equal(1638.56, result.Target!.Value, 2);
        Assert.Equal(-1324.00, result.PreparationCeiling!.Value, 2);
    }

    [Fact]
    public void PuitsAndConsumedRuneVariantsDoNotBecomeCrushingOutput()
    {
        var session = Session(); session.Sink = 0;
        ForgemagingRune[] runes = [Force(), new(3, "Rune Ra Fo", Characteristic.Strength, 10, 999999)];
        var first = ForgemagingCrushAssessment.Compare(session, runes, Context((1, 1, 11)));
        session.Sink = 100;
        Assert.Equal(first, ForgemagingCrushAssessment.Compare(session, runes, Context((1, 1, 11))) with { Missing = first.Missing });
        Assert.Equal(323.40, first.PreparationCeiling!.Value, 2);
    }

    [Fact]
    public void MissingCoefficientPriceOrRollCannotProduceAFakeCeiling()
    {
        var session = Session();
        Assert.Null(ForgemagingCrushAssessment.Compare(session, [Force()], null).PreparationCeiling);
        Assert.Null(ForgemagingCrushAssessment.Compare(session, [Force()], Context()).PreparationCeiling);
        session.Lines[0].Current = null;
        Assert.Null(ForgemagingCrushAssessment.Compare(session, [Force()], Context((1, 1, 11))).Current);
    }

    [Fact]
    public void FocusUsesAllPositiveLinesAndMissingPricesKeepTheGlobalComparisonIncomplete()
    {
        var session = Session();
        session.Lines.Add(new() { Characteristic = Characteristic.Wisdom, Current = 10, Target = 10, Minimum = 0, Maximum = 20 });
        var result = ForgemagingCrushAssessment.Compare(session,
            [Force(), new(2, "Rune Sa", Characteristic.Wisdom, 1, null)], Context((1, 1, 11)));
        Assert.False(result.IsComplete); Assert.Null(result.PreparationCeiling);
        Assert.Equal(Characteristic.Strength, result.Current!.Focus);
        Assert.Equal(840.84, result.Current.Value, 2);
        Assert.Contains(result.Missing, n => n.Contains("Rune Sa"));
    }
}
