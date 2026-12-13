using BestCrush.Domain;
using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Tests.BestCrush.Utils;

namespace Tests.BestCrush;

public sealed class CoefficientCaptureOrderTest
{
    private const string Server = "TEST";
    private static readonly DateTime At = new(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task MigrationPreservesExistingCoefficientsAndDates()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        using var db = new BestCrushDbContext(new DbContextOptionsBuilder<BestCrushDbContext>()
            .UseSqlite(connection).Options);
        await db.GetService<IMigrator>().MigrateAsync("20261121160000_AddSourceChoicesAndFoodOrigin");
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO CoefficientObservations(Id,DofusDbId,ServerName,CoefficientPercent,Source,IsCleared,ObservedAtUtc)
            VALUES('11111111-1111-1111-1111-111111111111',42,'TEST',84.38,1,0,'2026-12-03 10:00:00');
            """);
        await db.Database.MigrateAsync();

        var saved = Assert.Single(await db.CoefficientObservations.AsNoTracking().ToArrayAsync());
        saved.DofusDbId.Should().Be(42);
        saved.CoefficientPercent.Should().Be(84.38);
        saved.ServerName.Should().Be(Server);
        saved.ObservedAtUtc.Should().Be(At);
        saved.CaptureOrder.Should().Be(0);
        db.Database.HasPendingModelChanges().Should().BeFalse();
    }

    [Fact]
    public async Task SameTimestampUsesLastCaptureRowInIndividualAndServerAndSourceQueries()
    {
        using var database = new TestDatabase();
        using var db = database.CreateContext();
        var priority = new TestDataPriorityProvider { Priority = DataPriority.InGameAutomatic };
        var service = new CoefficientService(db, priority);
        var first = await service.AddObservationAsync(42, Server, 150, CoefficientSource.InGameAutomatic,
            observedAtUtc: At, captureOrder: 1);
        var last = await service.AddObservationAsync(42, Server, 125, CoefficientSource.InGameAutomatic,
            observedAtUtc: At, captureOrder: 2);
        await service.AddObservationAsync(43, Server, 75, CoefficientSource.InGameAutomatic,
            observedAtUtc: At, captureOrder: 3);
        await service.AddObservationAsync(42, "OTHER_SERVER", 300, CoefficientSource.InGameAutomatic,
            observedAtUtc: At, captureOrder: 4);
        var manual = await service.AddObservationAsync(42, Server, 200, CoefficientSource.Manual,
            observedAtUtc: At);

        (await service.GetLatestObservationAsync(42, Server))!.Id.Should().Be(last.Id);
        (await service.GetLatestObservationsForServerAsync(Server))[42].Id.Should().Be(last.Id);
        var sources = await service.GetLatestLocalSourceObservationsForServerAsync(Server);
        sources[(42, CoefficientSource.InGameAutomatic)].Id.Should().Be(last.Id);
        sources[(42, CoefficientSource.Manual)].Id.Should().Be(manual.Id);
        first.ObservedAtUtc.Should().Be(At);
        last.ObservedAtUtc.Should().Be(At);
        (await db.CoefficientObservations.CountAsync()).Should().Be(5);

        // A later operation takes precedence over any row position of the earlier one.
        var next = await service.AddObservationAsync(42, Server, 100, CoefficientSource.InGameAutomatic,
            observedAtUtc: At.AddSeconds(1), captureOrder: 1);
        (await service.GetLatestObservationAsync(42, Server))!.Id.Should().Be(next.Id);
        (await service.GetLatestObservationsForServerAsync(Server))[42].Id.Should().Be(next.Id);
        priority.Priority = DataPriority.Manual;
        (await service.GetLatestObservationAsync(42, Server))!.Id.Should().Be(manual.Id);
    }

    [Theory]
    [InlineData(HistorySortDirection.Ascending)]
    [InlineData(HistorySortDirection.Descending)]
    public async Task HistoryRetainsEveryIdenticalEquipmentCoefficientInCaptureOrder(HistorySortDirection direction)
    {
        using var database = new TestDatabase();
        using var db = database.CreateContext();
        db.Equipments.Add(new Equipment(42) { Name = "Equipment" });
        await db.SaveChangesAsync();
        var service = new CoefficientService(db, new TestDataPriorityProvider());
        await service.AddObservationAsync(42, Server, 150, CoefficientSource.InGameAutomatic,
            observedAtUtc: At, captureOrder: 1);
        await service.AddObservationAsync(42, Server, 125, CoefficientSource.InGameAutomatic,
            observedAtUtc: At, captureOrder: 2);

        var history = await new HistoryService(db).GetItemHistoryAsync(Server, null, null, null, null, null,
            HistorySortColumn.Date, direction, 10);
        history.Rows.Select(row => row.Value).Should().Equal(direction == HistorySortDirection.Ascending
            ? new double[] { 150, 125 } : [125, 150]);
        history.Rows.Should().OnlyContain(row => row.ObservedAtUtc == At && row.DofusDbId == 42);
    }
}
