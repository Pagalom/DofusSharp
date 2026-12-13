using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using BestCrush.Components.Pure;
using BestCrush.Domain.Models;
using BestCrush.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Moq;

namespace Tests.BestCrush;

public sealed class ItemEconomicChartTest
{
    private static async Task<string> RenderAsync(ItemEconomicGraphSnapshot snapshot, bool iterations = false,
        bool crushing = true, int horizon = 50, int days = 60)
    {
        using var provider = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        var root = await renderer.Dispatcher.InvokeAsync(() => renderer.RenderComponentAsync<ItemEconomicChart>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(ItemEconomicChart.Snapshot)] = snapshot,
                [nameof(ItemEconomicChart.Iterations)] = iterations,
                [nameof(ItemEconomicChart.Crushing)] = crushing,
                [nameof(ItemEconomicChart.Horizon)] = horizon,
                [nameof(ItemEconomicChart.Days)] = days
            })));
        return WebUtility.HtmlDecode(await renderer.Dispatcher.InvokeAsync(root.ToHtmlString));
    }

    private static double[] YCoordinates(string html, string color)
    {
        string line = Regex.Matches(html, "<polyline\\b[^>]*>").Cast<System.Text.RegularExpressions.Match>()
            .Select(match => match.Value).Single(value => value.Contains($"stroke=\"{color}\""));
        string coordinates = Regex.Match(line, "points=\"([^\"]+)\"").Groups[1].Value;
        return coordinates.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(point => double.Parse(point.Split(',')[1], CultureInfo.InvariantCulture)).ToArray();
    }

    [Fact]
    public async Task PurchaseAndCoefficientMeetExactlyWhenNetRuneValueEqualsPurchaseCost()
    {
        const int level = 100;
        const double currentCoefficient = 100;
        const double valueAt100 = 1000;
        double nextCoefficient = 1 / (1 / currentCoefficient + ItemEconomicGraphService.CoefficientStepFactor(level));
        double purchaseAtBreakEven = nextCoefficient / 100 * valueAt100;
        var snapshot = new ItemEconomicGraphSnapshot([], purchaseAtBreakEven, null, currentCoefficient,
            CoefficientSource.InGameAutomatic, valueAt100, level, true);

        string html = await RenderAsync(snapshot, iterations: true, horizon: 2);
        var purchase = YCoordinates(html, "#e4c27a");
        var coefficient = YCoordinates(html, "#c4b5fd");
        Assert.Equal(3, purchase.Length);
        Assert.Equal(3, coefficient.Length);
        Assert.Equal(purchase[1], coefficient[1], 2);
        Assert.True(coefficient[0] < purchase[0]);
        Assert.True(coefficient[2] > purchase[2]);
        Assert.Contains("stroke-dasharray=\"6 4\"", html);
    }

    [Fact]
    public async Task UnknownCoefficientIsBracketedAndMissingRunePricesDoNotProduceProfitabilityCounts()
    {
        var snapshot = new ItemEconomicGraphSnapshot([], 100, 90, 100, CoefficientSource.Unknown,
            null, 50, true);

        string html = await RenderAsync(snapshot, iterations: true, horizon: 2);
        Assert.Contains($"[{100d:N2} %]", html);
        Assert.Contains("Prix des runes incomplets.", html);
        Assert.DoesNotContain("economic-profit-count", html);
        Assert.Contains("stroke=\"#c4b5fd\"", html);
    }

    [Fact]
    public async Task TradingHistoryShowsDatesAndPricesWithoutCoefficientOrProjection()
    {
        DateTime now = DateTime.UtcNow;
        var snapshot = new ItemEconomicGraphSnapshot([
            new(now.AddDays(-2), 100, 80, 200), new(now.AddDays(-1), 120, 90, 180)
        ], 120, 90, 180, CoefficientSource.InGameAutomatic, 100, 100, true);

        string html = await RenderAsync(snapshot, crushing: false);
        Assert.Contains("stroke=\"#e4c27a\"", html);
        Assert.Contains("stroke=\"#87c6db\"", html);
        Assert.DoesNotContain("stroke=\"#c4b5fd\"", html);
        Assert.DoesNotContain("stroke-dasharray=", html);
        Assert.DoesNotContain("economic-profit-count", html);
        Assert.Contains(now.AddDays(-2).ToLocalTime().ToString("dd/MM/yy HH:mm"), html);
    }

    [Fact]
    public async Task UnavailableHistoricalPricesBreakThePolylineInsteadOfConnectingAcrossTheGap()
    {
        DateTime now = DateTime.UtcNow;
        var snapshot = new ItemEconomicGraphSnapshot([
            new(now.AddDays(-5), 100, null, null), new(now.AddDays(-4), 110, null, null),
            new(now.AddDays(-3), null, null, null),
            new(now.AddDays(-2), 120, null, null), new(now.AddDays(-1), 130, null, null)
        ], 130, null, null, null, null, 0, false);

        string html = await RenderAsync(snapshot, crushing: false);
        Assert.Equal(2, Regex.Matches(html, "<polyline\\b[^>]*stroke=\"#e4c27a\"").Count);
    }

    [Fact]
    public async Task SevenDayHistoryStartsWithTheLastKnownStateFromBeforeTheSelectedWindow()
    {
        DateTime now = DateTime.UtcNow;
        var snapshot = new ItemEconomicGraphSnapshot([
            new(now.AddDays(-30), 100, null, null),
            new(now.AddDays(-10), 120, null, null), new(now, 120, null, null)
        ], 120, null, null, null, null, 0, false);

        string html = await RenderAsync(snapshot, crushing: false, days: 7);
        var purchase = YCoordinates(html, "#e4c27a");
        Assert.Equal(2, purchase.Length);
        Assert.Equal(purchase[0], purchase[1], 2);
        Assert.Contains("120 K", html);
        Assert.Contains(now.AddDays(-7).ToLocalTime().ToString("dd/MM/yy HH:mm"), html);
    }

    [Fact]
    public async Task ClosedSharedDialogDoesNotOpenAnyDataScope()
    {
        var dataScopes = new Mock<IServiceScopeFactory>(MockBehavior.Strict);
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton(new ItemEconomicGraphState());
        services.AddSingleton(new ItemEconomicGraphService(dataScopes.Object));
        services.AddSingleton(new MarketDataChangeNotifier());
        services.AddSingleton(Mock.Of<IJSRuntime>());
        using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());

        var root = await renderer.Dispatcher.InvokeAsync(() => renderer.RenderComponentAsync<ItemEconomicGraphDialog>());
        string html = await renderer.Dispatcher.InvokeAsync(root.ToHtmlString);
        Assert.DoesNotContain("economic-graph-backdrop", html);
        dataScopes.Verify(scopes => scopes.CreateScope(), Times.Never);
    }
}
