using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using BestCrush.Network.Protocol;

namespace BestCrush.Services;

internal enum ForgemagingTrackingUpdate { Ignored, Recorded, Gap }

/// <summary>One verified workshop/item stream. Inventory decrements alone never create attempts.</summary>
internal sealed class ForgemagingWorkshopTracker(ForgemagingSession session, ForgemagingWireItem initial,
    IReadOnlyList<ForgemagingRune> runes, Func<ForgemagingWireItem, Dictionary<Characteristic,int>?> map)
{
    private ForgemagingWireItem? _before = initial;
    private readonly ulong _targetUid = initial.Uid;
    private readonly long _itemId = initial.ItemId;
    private IReadOnlyList<ForgemagingRune> _runes = runes;
    private readonly string _segment = Guid.NewGuid().ToString("N");
    private ulong _runeUid;
    private ulong? _remaining;
    private ForgemagingRune? _rune;
    private bool _request, _consumed;
    private bool _ingressSlot, _ingressReady;
    private long _sequence;
    internal string? LastGapReason { get; private set; }
    internal void RefreshRunes(IReadOnlyList<ForgemagingRune> values) => _runes = values;
    internal void Invalidate()
    {
        _before = null; _rune = null; _request = _consumed = false;
        session.Sink = null; foreach (var line in session.Lines) line.Current = null;
    }
    private ForgemagingTrackingUpdate Gap(string reason) { LastGapReason=reason; Invalidate(); return ForgemagingTrackingUpdate.Gap; }

    internal ForgemagingTrackingUpdate Observe(string direction, string key, byte[] body, DateTime atUtc)
    {
        if (_before is null) return ForgemagingTrackingUpdate.Ignored;
        if (direction == "C→S")
        {
            if (key == "jys")
            {
                var slot = LiveForgemagingProtocol.Fields(body);
                ulong? slotUid = LiveForgemagingProtocol.Scalar(slot, 1);
                ulong? rawQuantity = LiveForgemagingProtocol.Scalar(slot, 3);
                if (slotUid is not > 0 || LiveForgemagingProtocol.Scalar(slot, 13) != slotUid || rawQuantity is null)
                    return ForgemagingTrackingUpdate.Ignored;
                long quantity = unchecked((long)rawQuantity.Value);
                if (slotUid == _targetUid) return ForgemagingTrackingUpdate.Ignored;
                if (_consumed) return Gap("rune-slot-changed-during-attempt");
                if (quantity <= 0)
                {
                    if (slotUid != _runeUid) return ForgemagingTrackingUpdate.Ignored;
                    _runeUid = 0;
                }
                else _runeUid = slotUid.Value;
                _ingressSlot = true; _ingressReady = false;
                _rune = null; _remaining = null; _request = false;
                return ForgemagingTrackingUpdate.Ignored;
            }
            if (key == LiveForgemagingProtocol.ReadyKey)
            {
                // Ready has no rune UID in 3.8. The only possible rune is the
                // slot confirmed by its own subsequent catalogue description.
                var ready = LiveForgemagingProtocol.Fields(body);
                ulong? value = ready?.Any(field => field.Number == 1) == true
                    ? LiveForgemagingProtocol.Scalar(ready, 1) : 0;
                if (value is null or > 1) return Gap("ready-request-unrecognized");
                if (!_ingressSlot || _rune is null || _runeUid == 0) return ForgemagingTrackingUpdate.Ignored;
                if (value == 0) { _ingressReady = false; _request = false; return ForgemagingTrackingUpdate.Ignored; }
                if (_consumed) return Gap("overlapping-ready-requests");
                _ingressReady = true; _request = true;
                return ForgemagingTrackingUpdate.Ignored;
            }
            if (key != "jxu") return ForgemagingTrackingUpdate.Ignored;
            var fields = LiveForgemagingProtocol.Fields(body);
            ulong? uid = LiveForgemagingProtocol.Scalar(fields, 1);
            // A single confirmed result is one rune, even when the client later repeats the action.
            if (uid is not > 0 || LiveForgemagingProtocol.Scalar(fields, 2) != 1 || _consumed) return Gap("rune-request-unrecognized");
            if (_runeUid != uid) { _rune = null; _remaining = null; }
            else if (_rune is not null) _rune = _runes.FirstOrDefault(r => r.Id == _rune.Id);
            _runeUid = uid.Value; _request = true;
            return ForgemagingTrackingUpdate.Ignored;
        }
        if (direction != "S→C") return ForgemagingTrackingUpdate.Ignored;
        if (key == "kch")
        {
            if (LiveForgemagingProtocol.WorkshopItem(body) is not { } description || description.Item.Uid != _runeUid) return ForgemagingTrackingUpdate.Ignored;
            var candidate = _runes.FirstOrDefault(r => r.Id == description.Item.ItemId);
            var values = map(description.Item);
            if (candidate is null) return Gap("rune-not-in-catalogue");
            if (values is null) return Gap("rune-effects-unrecognized");
            if (values.Count != 1 || values.GetValueOrDefault(candidate.Characteristic) != candidate.Gain) return Gap("rune-description-mismatch");
            _rune = candidate; return ForgemagingTrackingUpdate.Ignored;
        }
        if (key is "irx" or "iqm")
        {
            var mutation = LiveStockProtocol.Decode(key, body);
            if (mutation is null || mutation.Uid != _runeUid || _rune is null) return ForgemagingTrackingUpdate.Ignored;
            if (_ingressSlot && !_ingressReady) return Gap("consumption-without-ready");
            ulong quantity = key == "iqm" ? 0 : mutation.Quantity;
            if (_remaining is { } old)
            {
                if (quantity == old) return ForgemagingTrackingUpdate.Ignored;
                if (old == 0 || quantity > old || old - quantity != 1) return Gap("rune-quantity-gap");
            }
            else if (!_request) return Gap("consumption-without-request");
            if (_consumed) return Gap("overlapping-consumptions");
            _remaining = quantity; _consumed = true; _sequence++;
            return ForgemagingTrackingUpdate.Ignored;
        }
        if (key != "kco") return ForgemagingTrackingUpdate.Ignored;
        if (!_consumed) return _request ? Gap("result-without-consumption") : ForgemagingTrackingUpdate.Ignored;
        var result = LiveForgemagingProtocol.Result(body);
        if (result is null || _rune is null) return Gap("result-unrecognized");
        if (result.Item is { } item && (item.Uid != _targetUid || item.ItemId != _itemId)) return Gap("result-item-mismatch");
        var before = map(_before); var after = result.Item is { } next ? map(next) : before;
        if (before is null || after is null) return Gap("item-effects-unrecognized");
        double? sink = result.Item is null ? session.Sink : result.Sink;
        var outcome = Classify(result, _rune, before, after, session.Sink);
        ForgemagingSessionActions.RecordObserved(session, _rune, outcome, before, after,
            $"{_segment}:{_sequence}", atUtc, sink, result.Code);
        _before = result.Item ?? _before; _consumed = _request = false;
        return ForgemagingTrackingUpdate.Recorded;
    }

    internal static ForgemagingOutcome Classify(ForgemagingWireResult result, ForgemagingRune rune,
        IReadOnlyDictionary<Characteristic,int> before, IReadOnlyDictionary<Characteristic,int> after, double? sinkBefore)
    {
        var stats = before.Keys.Union(after.Keys).ToArray();
        int Delta(Characteristic stat) => after.GetValueOrDefault(stat) - before.GetValueOrDefault(stat);
        if (result.Code is 1 or 3) return stats.Any(s => Delta(s) > 0) ? ForgemagingOutcome.Unconfirmed : ForgemagingOutcome.Failure;
        if (result.Code != 2 || stats.Any(s => s != rune.Characteristic && Delta(s) > 0) || Delta(rune.Characteristic) > rune.Gain)
            return ForgemagingOutcome.Unconfirmed;
        if (stats.Any(s => Delta(s) < 0) || Delta(rune.Characteristic) < rune.Gain || result.PoolStatus is 1 or 2 ||
            sinkBefore is { } previous && result.Sink is { } current && Math.Abs(previous - current) > 0.0001)
            return ForgemagingOutcome.Neutral;
        // No visible losses is insufficient without confirmation that the pool did not change.
        return result.PoolStatus == 0 ? ForgemagingOutcome.Critical : ForgemagingOutcome.Unconfirmed;
    }
}
