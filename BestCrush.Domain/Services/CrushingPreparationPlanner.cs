using BestCrush.Domain.Models;

namespace BestCrush.Domain.Services;

public sealed record CrushingPreparationStep(ForgemagingRune Rune, ForgemagingOdds Odds,
    ForgemagingCrushValue OnCriticalSuccess, double EstimatedNetGain, bool CoveredBySink)
{
    public double EstimatedLossOnNonCritical { get; init; }
}

public enum PreparationStatus { Continue, Stop, Budget, Incomplete, InvalidFocus }

public sealed record CrushingPreparationPlan(ForgemagingCrushValue? Current, CrushingPreparationStep? Next,
    string? StopReason, IReadOnlyList<string> Notices)
{
    public IReadOnlyList<CrushingPreparationStep> Suggestions { get; init; } = [];

    public CrushingPreparationPlan SelectRune(long runeId) =>
        Suggestions.FirstOrDefault(s => s.Rune.Id == runeId) is { } step && Next != step
            ? this with { Next = step } : this;

    public PreparationStatus Status { get; init; }
    public double? CoefficientPercent { get; init; }
    public DateTime? ObservedAtUtc { get; init; }
    public CoefficientSource? Source { get; init; }
    public bool AssumedCoefficient => CrushingCoefficient.IsUnknown(CoefficientPercent, Source);
    public IReadOnlyDictionary<long, ForgemagingOdds>? OddsByRune { get; init; }

    public Characteristic? FocusForRune(long runeId, CrushingFocusChoice? choice) =>
        choice is { } manual ? manual.Stat :
        Next is { } next && next.Rune.Id == runeId ? next.OnCriticalSuccess.Focus : Current?.Focus;
}

public static class CrushingPreparationPlanner
{
    // Auto compares every (rune, focus) pair against the best immediate sale.
    // A manual choice constrains both the immediate sale and the next attempt.
    public static CrushingPreparationPlan Plan(ForgemagingSession session, IReadOnlyList<ForgemagingRune> runes,
        ForgemagingCrushContext? context, CrushingFocusChoice? choice = null)
    {
        Dictionary<long, ForgemagingOdds> oddsByRune = [];
        CrushingPreparationPlan Halt(PreparationStatus status, string reason, ForgemagingCrushValue? current = null) =>
            new(current, null, reason, []) { Status = status, CoefficientPercent = context?.CoefficientPercent, Source = context?.Source, ObservedAtUtc = context?.ObservedAtUtc, OddsByRune = oddsByRune };

        if (ForgemagingPlanner.ValidateObservedRoll(session) is { } error)
            return Halt(PreparationStatus.Incomplete, error);
        if (choice?.Stat is { } selected && !CrushingFocusRules.IsAvailable(session.Lines, selected))
            return Halt(PreparationStatus.InvalidFocus, "Focus indisponible");

        var estimate = ForgemagingCrushAssessment.EstimateRoll(session.Level, session.Lines, runes, context);
        var baseline = choice is { } requested
            ? estimate.Scenarios.FirstOrDefault(s => s.Focus == requested.Stat)
            : estimate.Best;
        if (baseline is null)
            return Halt(PreparationStatus.Incomplete, "Il manque des données pour conseiller une rune.");

        double? remaining = session.Budget - session.KnownSpent;
        if (remaining is <= 0) return Halt(PreparationStatus.Budget, "Budget atteint", baseline);
        if (remaining.HasValue && session.UnpricedAttempts > 0)
            return Halt(PreparationStatus.Incomplete, "Budget restant inconnu", baseline);

        double coefficient = CrushingCoefficient.ForCrush(session.Level, context?.CoefficientPercent, context?.Source) / 100;
        var lines = session.Lines.ToDictionary(l => l.Characteristic);
        var units = runes.Where(r => CrushingFocusRules.IsFilterRune(r.Name))
            .GroupBy(r => r.Characteristic).ToDictionary(g => g.Key, g => context is null ? 0 :
                RuneMarketRanking.Quote(g.Min(r => r.Id), context.ResalePrices)?.UnitPrice ?? 0);

        bool missing = choice is null && estimate.Missing.Count > 0, overBudget = false, evaluated = false;
        // In auto mode retain just the best focus per rune so the menu offers distinct attempts.
        Dictionary<long, CrushingPreparationStep> candidates = [];
        // An exo need not already be present. Its success odds and limits do
        // not depend on the crushing focus, so compute them only once.
        List<(ForgemagingRune Rune, int Before, ForgemagingOdds Odds)> attempts = [];
        foreach (var rune in runes)
        {
            var stat = rune.Characteristic;
            int before = lines.GetValueOrDefault(stat)?.Current ?? 0;
            if (rune.Gain <= 0 || before + rune.Gain <= 0 || stat == Characteristic.Hunting && !lines.ContainsKey(stat))
                continue;
            var odds = ForgemagingPlanner.Evaluate(session.Level, session.Lines, rune);
            oddsByRune[rune.Id] = odds;
            if (odds.Blocked is not null) continue;
            if (rune.UnitPrice is not > 0 || !double.IsFinite(rune.UnitPrice.Value))
            {
                missing = true;
                continue;
            }
            attempts.Add((rune, before, odds));
        }

        static double Loss(double exposed, double weight, double value) =>
            weight <= 0 ? 0 : Math.Clamp(exposed / weight, 0, 1) * value;

        foreach (var mode in estimate.Scenarios)
        {
            if (choice.HasValue && mode.Focus != baseline.Focus) continue;
            double Rate(Characteristic stat)
            {
                var output = mode.Focus ?? stat;
                double share = CrushingCoefficient.FocusShare(stat, mode.Focus);
                return units.GetValueOrDefault(output) * coefficient * share *
                    RuneSaleValuation.NetMultiplier / output.GetBasicRuneWeight();
            }
            double Value(Characteristic stat, int amount) => amount <= 0 ? 0 :
                CrushService.GetCrushWeight(stat, amount, session.Level) * Rate(stat);

            // Losing the same weight can cost different amounts under each focus.
            double extraWeight = 0, extraValue = 0, nativeWeight = 0, nativeValue = 0;
            foreach (var line in session.Lines)
            {
                int amount = Math.Max(0, line.Current!.Value);
                int native = CrushingFocusRules.CanFocus(line)
                    ? Math.Clamp(Math.Max(line.Minimum!.Value, line.Maximum!.Value), 0, amount) : 0;
                double weight = line.Characteristic.GetWeight();
                nativeWeight += native * weight;
                extraWeight += (amount - native) * weight;
                double normal = Value(line.Characteristic, native);
                nativeValue += normal;
                extraValue += Value(line.Characteristic, amount) - normal;
            }
            foreach (var (rune, before, odds) in attempts)
            {
                var stat = rune.Characteristic;
                if (Rate(stat) <= 0) { missing = true; continue; }
                evaluated = true;
                double price = rune.UnitPrice!.Value;
                double increase = Value(stat, before + rune.Gain) - Value(stat, before);
                double uncovered = Math.Max(0, rune.Weight - extraWeight - (session.Sink ?? 0));
                double damage = Loss(rune.Weight, extraWeight, extraValue) +
                    Loss(uncovered, nativeWeight, nativeValue);
                double net = mode.Value - baseline.Value + (odds.Critical * increase +
                    odds.Neutral * (increase - damage) - odds.Failure * damage) / 100 - price;
                if (!double.IsFinite(net) || net <= 0) continue;
                if (price > remaining) { overBudget = true; continue; }
                if (candidates.TryGetValue(rune.Id, out var previous) && previous.EstimatedNetGain >= net) continue;
                candidates[rune.Id] = new(rune, odds, new(mode.Focus, mode.Value + increase), net,
                    extraWeight == 0 && uncovered <= 1e-9) { EstimatedLossOnNonCritical = damage };
            }
        }

        var suggestions = candidates.Values.OrderByDescending(step => step.EstimatedNetGain)
            .ThenByDescending(step => step.Odds.Critical).ThenBy(step => step.Rune.Id).Take(10).ToArray();
        var best = suggestions.FirstOrDefault();
        if (best is null && !evaluated && missing)
            return Halt(PreparationStatus.Incomplete, "Prix de runes incomplets", baseline);
        var status = best is not null ? PreparationStatus.Continue :
            overBudget ? PreparationStatus.Budget : PreparationStatus.Stop;
        string? reason = status switch
        {
            PreparationStatus.Budget => "Budget insuffisant",
            PreparationStatus.Stop => "Conservez le jet actuel",
            _ => null
        };
        return new(baseline, best, reason, missing ? ["Prix de runes incomplets"] : [])
            { Suggestions = suggestions, Status = status, CoefficientPercent = context?.CoefficientPercent, Source = context?.Source, ObservedAtUtc = context?.ObservedAtUtc, OddsByRune = oddsByRune };
    }
}
