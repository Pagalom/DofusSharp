namespace BestCrush.Domain.Models;

public sealed class ForgemagingLine
{
    public Characteristic Characteristic { get; set; }
    public int? Minimum { get; set; }
    public int? Maximum { get; set; }
    public int? Current { get; set; }
    // Real FM rolls remain integral. Half points only exist in a simulated average.
    [System.Text.Json.Serialization.JsonIgnore] public bool UseAverage { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public double? CrushingValue =>
        UseAverage && IsNative ? (Minimum!.Value + (double)Maximum!.Value) / 2 : Current;
    public int Target { get; set; }
    public bool IsNative => Minimum.HasValue && Maximum.HasValue;
    public ForgemagingLine Copy() => (ForgemagingLine)MemberwiseClone();
}

public sealed record ForgemagingRune(long Id, string Name, Characteristic Characteristic, int Gain, double? UnitPrice)
{
    public long? IconId { get; init; }
    public bool IsSpecial { get; init; }
    public double Weight => IsSpecial ? 0 : Gain * Characteristic.GetWeight();
}

public sealed record ForgemagingOdds(double Critical, double Neutral, double Failure, string Regime, string? Blocked = null)
{
    public double Success => (Critical + Neutral) / 100;
}

public sealed record ForgemagingAdvice(ForgemagingRune Rune, ForgemagingOdds Odds, int UsefulGain,
    double? CostPerUsefulPoint, bool? SinkCovers, int Phase);

public enum ForgemagingOutcome { Critical, Neutral, Failure, Unconfirmed }

public sealed class ForgemagingAttempt
{
    public DateTime AtUtc { get; set; }
    public ForgemagingRune Rune { get; set; } = null!;
    public ForgemagingOutcome Outcome { get; set; }
    public bool FromGame { get; set; }
    public string? ObservationId { get; set; }
    // The existing observation key is segmentGuid:sequence. Preserve old logs without inventing visits.
    [System.Text.Json.Serialization.JsonIgnore]
    public string Visit => ObservationId is { } id && id.IndexOf(':') == 32 && Guid.TryParseExact(id[..32], "N", out _)
        ? id[..32] : "legacy";
    public int RuneCount { get; set; } = 1;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ForgemagingRune? Signature { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public double? Cost => Rune.UnitPrice * RuneCount + (Signature is null ? 0 : Signature.UnitPrice);
    public ForgemagingOdds? PredictedOdds { get; set; }
    public int? GameResultCode { get; set; }
    public double? SinkBefore { get; set; }
    public double? SinkAfter { get; set; }
    public List<ForgemagingLine> Before { get; set; } = [];
    public List<ForgemagingLine> After { get; set; } = [];
}

public sealed class ForgemagingSession
{
    public long ItemId { get; set; }
    public string ItemName { get; set; } = "";
    public int Level { get; set; }
    // An opaque recording id, never an account, HWND, PID or item instance UID.
    public string? GameRecordingId { get; set; }
    public DateTime? LastObservedRollAtUtc { get; set; }
    public List<ForgemagingLine> Lines { get; set; } = [];
    public double? Sink { get; set; }
    public double? Budget { get; set; }
    public List<ForgemagingAttempt> Attempts { get; set; } = [];
    [System.Text.Json.Serialization.JsonIgnore]
    public ForgemagingReceipt Receipt => ForgemagingReceipt.FromAttempts(Attempts);
    [System.Text.Json.Serialization.JsonIgnore]
    public double KnownSpent => Receipt.KnownCost;
    [System.Text.Json.Serialization.JsonIgnore]
    public int UnpricedAttempts => Attempts.Count(a => a.Cost is null);
}
