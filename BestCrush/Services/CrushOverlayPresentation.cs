using BestCrush.Domain.Models;
using BestCrush.Domain.Services;

namespace BestCrush.Services;

internal static class CrushOverlayPresentation
{
    internal static OverlayModuleView Build(CrushHistorySessionWriteModel session, string? fallbackTitle = null)
    {
        var items = session.Equipments.OrderBy(e => e.RowY).ToArray();
        var key = $"{session.ServerName}:{session.StartedAtUtc.Ticks}:{session.CompletedAtUtc.Ticks}";
        var subtitle = $"{session.CompletedAtUtc.ToLocalTime():dd/MM HH:mm} · {session.ServerName}";
        var title = items.Length switch
        {
            0 => fallbackTitle ?? "Total",
            1 => items[0].EquipmentName,
            _ => "Total"
        };
        // Keep the HDV quote and the accounting inputs gross. Only the displayed proceeds are net.
        double multiplier = 1 - session.DiscountPercent / 100;
        OverlayPriceLine Net(OverlayPriceLine line) => line with { Total = line.Total * multiplier };
        var all = session.Runes.OrderBy(r => r.RuneName).Select(r => Net(Line(r, r.Quantity))).ToArray();
        var total = Summary(items, session.TotalValue, session.DiscountedTotalValue ?? session.TotalValue * multiplier, session.DiscountPercent);
        List<OverlayActionCard> cards = [new(title, subtitle, [], all) { Key = key, Crush = total }];

        if (items.Length > 1)
        {
            var byId = session.Runes.ToLookup(r => r.DofusDbId);
            var byName = session.Runes.ToLookup(r => r.RuneName, StringComparer.OrdinalIgnoreCase);
            var counts = items.CountBy(e => e.EquipmentName).ToDictionary();
            Dictionary<string, int> numbers = [];
            foreach (var item in items)
            {
                string name = item.EquipmentName;
                if (counts[name] > 1)
                {
                    numbers[name] = numbers.GetValueOrDefault(name) + 1;
                    name += $" #{numbers[name]}";
                }
                List<OverlayPriceLine> lines = [];
                if (item.Comparison is { } comparison)
                {
                    foreach (var rune in comparison.Runes.Where(r => r.Obtained > 0).OrderBy(r => r.Name))
                    {
                        // Only old recordings can require a name lookup. Never guess between homonyms.
                        var matches = rune.DofusDbId > 0 ? byId[rune.DofusDbId] : byName[rune.Name];
                        lines.Add(matches.Count() == 1 ? Line(matches.First(), rune.Obtained) :
                            new OverlayPriceLine(rune.Name, rune.Obtained, null, null, Warning: true));
                    }
                }
                double? gross = item.Comparison is not null && lines.All(l => l.Total.HasValue)
                    ? lines.Sum(l => l.Total!.Value) : null;
                double? gain = gross * multiplier;
                cards.Add(new(name, subtitle, [], lines.Select(Net).ToArray())
                {
                    Key = $"{key}:{item.RowY}", Crush = Summary([item], gross, gain, session.DiscountPercent)
                });
            }
        }
        return new("Résultat du concassage", cards, "", "concassage");
    }

    private static OverlayPriceLine Line(CrushHistoryRuneWriteModel rune, int quantity)
    {
        var lot = rune.Lots.Count == 1 ? rune.Lots[0] : null;
        double? unit = rune.Quantity > 0 ? rune.Value / rune.Quantity : null;
        if (lot is { LotQuantity: > 0 } && unit.HasValue)
        {
            double reference = (double)lot.LotPrice / lot.LotQuantity;
            // Keep the original lot calculation for old, non-unit valuations.
            if (Math.Abs(reference * rune.Quantity - rune.Value!.Value) < 1e-6) unit = reference;
        }
        var total = quantity == rune.Quantity ? rune.Value : unit * quantity;
        return new(rune.RuneName, quantity, total, unit, Warning: total is null, ItemId: rune.DofusDbId)
        {
            ObservedAtUtc = total is null ? null : rune.Lots.Min(l => l.PriceObservedAtUtc),
            PriceSource = lot?.PriceSource, ReferenceLot = lot?.LotQuantity
        };
    }

    private static OverlayCrushSummary Summary(CrushHistoryEquipmentWriteModel[] items,
        double? gross, double? net, double percent)
    {
        var results = items.Select(e => e.Comparison).ToArray();
        var costs = results.Where(c => c is not null).Select(c => c!).GroupBy(c =>
            c.RecordedAcquisitionCost.HasValue ? "Achat" : c.Crafted ? "Craft" : "Craft estimé")
            .Select(g => (Label: g.Key, Value: g.Sum(c => (double)(c.RecordedAcquisitionCost ?? c.EstimatedCraftCost ?? 0))))
            .ToArray();
        bool complete = results.Length > 0 && results.All(c => (c?.RecordedAcquisitionCost ?? c?.EstimatedCraftCost) is not null);
        double? cost = complete ? costs.Sum(part => part.Value) : null;
        double? fm = results.Length > 0 && results.All(c => c is { CostsAvailable: true, UnpricedFmRunes: 0 })
            ? results.Sum(c => c!.KnownFmCost) : null;
        double? estimate = results.Length > 0 && results.All(c => c?.EstimatedValue is not null)
            ? results.Sum(c => c!.EstimatedValue) : null;
        double? initial = results.Length > 0 && results.All(c => c?.Initial is not null)
            ? results.Sum(c => c!.Initial!.Value) : null;
        return new(cost, fm, initial, net, results.Any(c => c?.RecordedAcquisitionCost is null && c?.EstimatedCraftCost is not null))
        {
            Detail = results.Length == 1 ? results[0] : null,
            RecalculatedEstimate = estimate,
            ReconstructedInitial = results.Any(c => c?.Initial?.Reconstructed == true),
            LegacyEstimate = results.Any(c => c is { FocusEvidence: CrushFocusEvidence.Legacy }),
            CostLabel = !complete ? "Coût inconnu" : string.Join(" + ", costs.Select(part => part.Label)),
            CostBreakdown = complete && costs.Length > 1
                ? string.Join("\n", costs.Select(part => $"{part.Label} · {part.Value:N0} K")) : null,
            Receipt = ForgemagingReceipt.FromHistory(results.OfType<CrushEquipmentComparison>().SelectMany(c => c.FmBreakdown)),
            Tax = gross - net, TaxPercent = percent,
            Coefficient = items.Length == 1 ? items[0].CoefficientPercent : null
        };
    }
}
