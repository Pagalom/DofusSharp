using BestCrush.Domain.Models;
using Microsoft.EntityFrameworkCore;

namespace BestCrush.Domain.Services;

public class CoefficientService(BestCrushDbContext context,
IDataPriorityProvider dataPriorityProvider)
{
    public async Task<CoefficientObservation> AddObservationAsync(
        long dofusDbId,
        string serverName,
        double coefficientPercent,
        CoefficientSource source,
        CancellationToken cancellationToken = default,
        DateTime? observedAtUtc = null,
        int captureOrder = 0)
    {
        if(source==CoefficientSource.Unknown)
            throw new ArgumentException("An unknown coefficient cannot be saved as an observation.",nameof(source));
        if (coefficientPercent <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(coefficientPercent),
                "Coefficient must be greater than zero."
            );
        }

        CoefficientObservation observation = new()
        {
            DofusDbId = dofusDbId,
            ServerName = serverName,
            CoefficientPercent = coefficientPercent,
            Source = source,
            IsCleared = false,
            ObservedAtUtc = observedAtUtc ?? DateTime.UtcNow,
            CaptureOrder = captureOrder
        };

        context.CoefficientObservations.Add(observation);
        await context.SaveChangesAsync(cancellationToken);

        return observation;
    }

    public async Task ClearLocalAsync(
        long dofusDbId,
        string serverName,
        CancellationToken cancellationToken = default)
    {
        DateTime observedAtUtc =
            DateTime.UtcNow;

        CoefficientObservation manualClear = new()
        {
            DofusDbId = dofusDbId,
            ServerName = serverName,
            CoefficientPercent = 0,
            Source = CoefficientSource.Manual,
            IsCleared = true,
            ObservedAtUtc = observedAtUtc
        };

        CoefficientObservation gameClear = new()
        {
            DofusDbId = dofusDbId,
            ServerName = serverName,
            CoefficientPercent = 0,
            Source = CoefficientSource.InGameAutomatic,
            IsCleared = true,
            ObservedAtUtc = observedAtUtc
        };

        context.CoefficientObservations.AddRange(
            manualClear,
            gameClear
        );

        await context.SaveChangesAsync(
            cancellationToken
        );
    }

    public async Task<
        IReadOnlyDictionary<
            (
                long DofusDbId,
                CoefficientSource Source
            ),
            CoefficientObservation
        >>
        GetLatestLocalSourceObservationsForServerAsync(
            string serverName,
            CancellationToken cancellationToken = default)
    {
        List<CoefficientObservation> observations =
            await context.CoefficientObservations
                .AsNoTracking()
                .Where(observation =>
                    observation.ServerName == serverName &&
                    (
                        observation.Source ==
                            CoefficientSource.Manual ||
                        observation.Source ==
                            CoefficientSource.InGameAutomatic
                    ))
                .OrderByDescending(observation =>
                    observation.ObservedAtUtc)
                .ThenByDescending(observation => observation.CaptureOrder)
                .ToListAsync(cancellationToken);

        return observations
            .GroupBy(observation =>
                (
                    observation.DofusDbId,
                    observation.Source
                ))
            .Select(group => group.First())
            .Where(observation =>
                !observation.IsCleared)
            .ToDictionary(
                observation =>
                    (
                        observation.DofusDbId,
                        observation.Source
                    ),
                observation => observation
            );
    }

    private CoefficientObservation? ResolveEffectiveObservation(
        IEnumerable<CoefficientObservation> observations,MarketPriceSource preferred)
    {
        CoefficientObservation[] ordered =
            observations
                .OrderByDescending(c => c.ObservedAtUtc)
                .ThenByDescending(c => c.CaptureOrder)
                .ToArray();

        CoefficientObservation? latestManual =
            ordered.FirstOrDefault(
                c => c.Source == CoefficientSource.Manual
            );

        CoefficientObservation? manual =
            latestManual is not null &&
            !latestManual.IsCleared
                ? latestManual
                : null;

        CoefficientObservation? latestGame =
            ordered.FirstOrDefault(
                c =>
                    c.Source ==
                        CoefficientSource.InGameAutomatic
            );

        CoefficientObservation? game =
            latestGame is not null &&
            !latestGame.IsCleared
                ? latestGame
                : null;

        // DoFocus reste toujours un fallback autorisé.
        // On ignore d'éventuels anciens marqueurs clear
        // créés par une version précédente du correctif.
        CoefficientObservation? dofocus =
            ordered.FirstOrDefault(
                c =>
                    c.Source ==
                        CoefficientSource.DofocusInitial &&
                    !c.IsCleared
            );

        if (preferred == MarketPriceSource.InGameAutomatic)
        {
            return game
                ?? manual
                ?? dofocus;
        }

        return manual
            ?? game
            ?? dofocus;
    }

    public async Task<CoefficientObservation?>
        GetLatestObservationAsync(
            long dofusDbId,
            string serverName,
            CancellationToken cancellationToken = default)
    {
        List<CoefficientObservation> observations =
            await context.CoefficientObservations
                .AsNoTracking()
                .Where(c =>
                    c.DofusDbId == dofusDbId &&
                    c.ServerName == serverName)
                .OrderByDescending(c => c.ObservedAtUtc)
                .ThenByDescending(c => c.CaptureOrder)
                .ToListAsync(cancellationToken);

        var choices=await DataSourceResolution.ReadAsync(context,dataPriorityProvider,serverName,MarketObjectType.Equipment,DataValueKind.CrushingCoefficient,cancellationToken);
        return ResolveEffectiveObservation(observations,DataSourceResolution.Resolve(dataPriorityProvider,choices,dofusDbId,0));
    }

    public async Task<Dictionary<long, CoefficientObservation>>
        GetLatestObservationsForServerAsync(
            string serverName,
            CancellationToken cancellationToken = default,
            long[]? equipmentIds = null)
    {
        var query = context.CoefficientObservations.AsNoTracking().Where(c => c.ServerName == serverName);
        if (equipmentIds is not null) query = query.Where(c => equipmentIds.Contains(c.DofusDbId));
        List<CoefficientObservation> observations =
            await query
                .OrderByDescending(c => c.ObservedAtUtc)
                .ThenByDescending(c => c.CaptureOrder)
                .ToListAsync(cancellationToken);

        var choices=await DataSourceResolution.ReadAsync(context,dataPriorityProvider,serverName,MarketObjectType.Equipment,DataValueKind.CrushingCoefficient,cancellationToken);
        return observations
            .GroupBy(c => c.DofusDbId)
            .Select(group => new
            {
                DofusDbId = group.Key,
                Observation =
                    ResolveEffectiveObservation(group,DataSourceResolution.Resolve(dataPriorityProvider,choices,group.Key,0))
            })
            .Where(result =>
                result.Observation is not null)
            .ToDictionary(
                result => result.DofusDbId,
                result => result.Observation!
            );
    }
}
