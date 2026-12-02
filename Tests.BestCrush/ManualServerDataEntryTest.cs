using System.Reflection;
using BestCrush.Components.Pages;
using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using BestCrush.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Tests.BestCrush.Utils;

namespace Tests.BestCrush;

public sealed class ManualServerDataEntryTest
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;

    [Theory]
    [InlineData(typeof(Coefficients), "CoefficientRow", true, MarketObjectType.Equipment, 0)]
    [InlineData(typeof(EquipmentPrices), "EquipmentPriceRow", false, MarketObjectType.Equipment, 1)]
    [InlineData(typeof(ResourcePrices), "ResourcePriceRow", false, MarketObjectType.Resource, 100)]
    [InlineData(typeof(RunePrices), "RunePriceRow", false, MarketObjectType.Rune, 10)]
    public async Task ManualEditsWorkWithoutDofusAndStayOnTheViewedServer(Type pageType, string rowName,
        bool coefficient, MarketObjectType objectType, int lot)
    {
        using var database = new TestDatabase();
        using var db = database.CreateContext();
        var priority = new TestDataPriorityProvider();
        var changes = new MarketDataChangeNotifier();
        var prices = new MarketPriceService(db, priority);
        var coefficients = new CoefficientService(db, priority);
        var sources = new MarketSourceSelectionService(database, priority, changes);
        var view = new ServerViewFilterState();
        view.BrowseServer("Kourial");
        var clients = new CurrentDofusClientsState();
        var capture = new CurrentServerState(new WindowServerAttributionState(), automaticRoutingEnabled: true);
        Assert.Null(clients.SelectedClient);
        Assert.Null(capture.GetCaptureLease());

        // Existing game data on another server must stay separate from offline editing.
        if (coefficient)
            await coefficients.AddObservationAsync(123, "Tylezia", 456, CoefficientSource.InGameAutomatic);
        else
            await prices.AddObservationAsync(objectType, 123, "Tylezia", 456, lot, MarketPriceSource.InGameAutomatic);

        var page = Activator.CreateInstance(pageType)!;
        Set(page, "ServerName", "Kourial");
        Set(page, "ServerViewFilter", view);
        Set(page, "MarketDataChangeNotifier", changes);
        Set(page, "SourceSelection", sources);
        Set(page, coefficient ? "CoefficientService" : "MarketPriceService", coefficient ? coefficients : prices);
        var row = Activator.CreateInstance(pageType.GetNestedType(rowName, BindingFlags.NonPublic)!, true)!;
        Set(row, "DofusDbId", 123L);
        Set(row, "Name", "Objet test");
        var save = pageType.GetMethod(coefficient ? "SaveCoefficientAsync" : "SavePriceAsync", Hidden)!;
        async Task Save(string text)
        {
            var args = new ChangeEventArgs { Value = text };
            object[] parameters = coefficient || objectType == MarketObjectType.Equipment ? [row, args] : [row, lot, args];
            await (Task)save.Invoke(page, parameters)!;
        }

        await Save("321");
        if (coefficient)
        {
            var entered = await coefficients.GetLatestObservationAsync(123, "Kourial");
            Assert.Equal(321, entered!.CoefficientPercent);
            Assert.Equal(CoefficientSource.Manual, entered.Source);
            Assert.Equal(456, (await coefficients.GetLatestObservationAsync(123, "Tylezia"))!.CoefficientPercent);
        }
        else
        {
            var entered = await prices.GetLatestObservationAsync(objectType, 123, "Kourial", lot);
            Assert.Equal(321, entered!.Price);
            Assert.Equal(MarketPriceSource.Manual, entered.Source);
            Assert.Equal(456, (await prices.GetLatestObservationAsync(objectType, 123, "Tylezia", lot))!.Price);
        }
        Assert.True(view.IsBrowsingManually);
        Assert.Equal("Kourial", view.ServerName);
        Assert.Null(capture.GetCaptureLease());
        var choice = Assert.Single(await db.DataSourcePreferences.Where(p => p.ServerName == "Kourial").ToArrayAsync());
        Assert.Equal(MarketPriceSource.Manual, choice.Source);
        Assert.Equal(coefficient ? DataValueKind.CrushingCoefficient : DataValueKind.Price, choice.Kind);

        await Save("");
        if (coefficient) Assert.Null(await coefficients.GetLatestObservationAsync(123, "Kourial"));
        else Assert.Null(await prices.GetLatestObservationAsync(objectType, 123, "Kourial", lot));
        Assert.True(view.IsBrowsingManually);
        Assert.Null(capture.GetCaptureLease());
    }

    private static void Set(object instance, string property, object value) =>
        instance.GetType().GetProperty(property, Hidden | BindingFlags.Public)!.SetValue(instance, value);
}
