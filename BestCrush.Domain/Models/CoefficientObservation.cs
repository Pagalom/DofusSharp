using System.ComponentModel.DataAnnotations;

namespace BestCrush.Domain.Models;

public class CoefficientObservation
{
    public Guid Id { get; private set; }

    public required long DofusDbId { get; init; }

    [MaxLength(64)]
    public required string ServerName { get; init; }

    public required double CoefficientPercent { get; init; }

    public required CoefficientSource Source { get; init; }
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public bool IsUnknown => Source==CoefficientSource.Unknown;
    public bool IsCleared { get; init; }

    public required DateTime ObservedAtUtc { get; init; }

    // Several exemplars of the same equipment can share one capture timestamp.
    // Preserve wire row order without changing their actual observation date.
    public int CaptureOrder { get; init; }
}
