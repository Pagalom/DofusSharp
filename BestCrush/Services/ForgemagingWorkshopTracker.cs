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
    private enum RuneMode { Legacy, Slot, Direct }
    private RuneMode _mode;
    private bool _ingressReady;
    private long _sequence;
    private (ulong Uid, ForgemagingRune Rune)? _signature, _previousSlot;
    private bool _signatureConsumed;
    private ulong? _signatureRemaining;
    private static bool IsSignature(ForgemagingRune rune) => rune.IsSpecial &&
        rune.Name.Equals("Rune de Signature", StringComparison.OrdinalIgnoreCase);
    private void KeepSignature(ulong uid, ForgemagingRune rune)
    {
        _signature = (uid, rune);
        _signatureRemaining = null;
        _signatureConsumed = false;
    }
    private void RememberSlot(ulong next)
    {
        _previousSlot = null;
        if (_mode != RuneMode.Slot || _runeUid == next || _rune is null || _remaining == 0) return;
        if (IsSignature(_rune)) KeepSignature(_runeUid, _rune);
        else _previousSlot = (_runeUid, _rune);
    }
    internal string Visit => _segment;
    internal bool IsRequestedSlot(ulong uid) => uid != 0 && uid == _runeUid && uid != _targetUid;
    internal void SetSpecial(ulong uid, ForgemagingRune rune)
    {
        if (!rune.IsSpecial || !IsRequestedSlot(uid) || _consumed) return;
        if (IsSignature(rune) && _previousSlot is { } main && _mode == RuneMode.Slot)
        {
            KeepSignature(uid, rune);
            (_runeUid, _rune) = main;
        }
        else _rune = rune;
        _previousSlot = null;
    }
    internal string? LastGapReason { get; private set; }
    internal void RefreshRunes(IReadOnlyList<ForgemagingRune> values)
    {
        _runes = values;
        if (!_consumed && _rune is { IsSpecial: false } pending)
            _rune = values.FirstOrDefault(r => r.Id == pending.Id) ?? pending with { UnitPrice = null };
    }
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
                if (_consumed || _signatureConsumed) return Gap("rune-slot-changed-during-attempt");
                if (quantity <= 0 && _signature?.Uid == slotUid)
                {
                    _signature = null;
                    return ForgemagingTrackingUpdate.Ignored;
                }
                if (quantity <= 0)
                {
                    if (slotUid != _runeUid) return ForgemagingTrackingUpdate.Ignored;
                    _runeUid = 0;
                }
                else
                {
                    RememberSlot(slotUid.Value);
                    _runeUid = slotUid.Value;
                }
                _mode = RuneMode.Slot; _ingressReady = false;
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
                if (_mode != RuneMode.Slot || _rune is null || _runeUid == 0) return ForgemagingTrackingUpdate.Ignored;
                if (value == 0) { _ingressReady = false; _request = false; return ForgemagingTrackingUpdate.Ignored; }
                if (_consumed) return Gap("overlapping-ready-requests");
                _ingressReady = true; _request = true;
                return ForgemagingTrackingUpdate.Ignored;
            }
            if (key is not ("jxu" or LiveForgemagingProtocol.DirectKey)) return ForgemagingTrackingUpdate.Ignored;
            var fields = LiveForgemagingProtocol.Fields(body);
            ulong? uid = LiveForgemagingProtocol.Scalar(fields, 1);
            bool direct = key == LiveForgemagingProtocol.DirectKey;
            if (uid is not > 0 || uid == _targetUid || LiveForgemagingProtocol.Scalar(fields, 2) != 1 ||
                (direct && LiveForgemagingProtocol.Scalar(fields, 3) != 1) || _consumed)
                return Gap("rune-request-unrecognized");

            // A direct click identifies the rune stack without a separate slot/ready
            // exchange. Require a fresh description, even for the same stack.
            if (_signatureConsumed) return Gap("signature-consumed-without-result");
            RememberSlot(uid.Value);
            if (_runeUid != uid) { _rune = null; _remaining = null; }
            if (direct) _rune = null;
            else if (_rune is { IsSpecial: false }) _rune = _runes.FirstOrDefault(r => r.Id == _rune.Id);
            _mode = direct ? RuneMode.Direct : RuneMode.Legacy;
            _ingressReady = false;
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
            if (mutation is null || _rune is null) return ForgemagingTrackingUpdate.Ignored;
            // A signature can accompany the main rune. Only the matching stack
            // decrement AND a confirmed result attach it to the same attempt.
            if (_signature is { } signature && mutation.Uid == signature.Uid && mutation.Uid != _runeUid)
            {
                if (!_request || _signatureConsumed) return ForgemagingTrackingUpdate.Ignored;
                ulong left = key == "iqm" ? 0 : mutation.Quantity;
                if (_signatureRemaining is { } prior && (prior <= left || prior - left != 1))
                    return ForgemagingTrackingUpdate.Ignored;
                _signatureRemaining = left;
                _signatureConsumed = true;
                return ForgemagingTrackingUpdate.Ignored;
            }
            if (mutation.Uid != _runeUid) return ForgemagingTrackingUpdate.Ignored;
            if (_mode == RuneMode.Slot && !_ingressReady) return Gap("consumption-without-ready");
            if (_mode == RuneMode.Direct && !_request) return ForgemagingTrackingUpdate.Ignored;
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
        // No inferred success, target statistic or odds for special effects.
        var outcome = _rune.IsSpecial ? ForgemagingOutcome.Unconfirmed :
            Classify(result, _rune, before, after, session.Sink);
        bool recorded = ForgemagingSessionActions.RecordObserved(session, _rune, outcome, before, after,
            $"{_segment}:{_sequence}", atUtc, sink, result.Code);
        if (recorded && _signatureConsumed) session.Attempts[^1].Signature = _signature?.Rune;
        if (_signatureRemaining == 0) _signature = null;
        _signatureConsumed = false;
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
