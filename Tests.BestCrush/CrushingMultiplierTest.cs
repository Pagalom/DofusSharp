using System.Net;
using BestCrush.Components.Pure;
using BestCrush.Domain.Models;
using BestCrush.Domain.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests.BestCrush;

public sealed class CrushingMultiplierTest
{
    [Theory]
    [InlineData(90, 102d, 1.377)]
    [InlineData(20, 12.36, .03708)]
    [InlineData(200, 565.86, 16.9758)]
    [InlineData(150, null, 2.25)]
    public void BaseMatchesMarginalDensityOfAnExistingLine(int level, double? percent, double expected)
    {
        double baseRate = CrushingCoefficient.Multiplier(level, percent);
        Assert.Equal(expected, baseRate, 9);
        var stat = Characteristic.Strength;
        double delta = CrushService.GetCrushWeight(stat, 11, level) - CrushService.GetCrushWeight(stat, 10, level);
        Assert.Equal(delta * CrushingCoefficient.Percent(percent) / 100, baseRate, 9);
        Assert.Equal(1d, CrushingCoefficient.FocusShare(stat, null));
        Assert.Equal(1d, CrushingCoefficient.FocusShare(stat, stat));
        Assert.Equal(.5, CrushingCoefficient.FocusShare(stat, Characteristic.Vitality));
    }

    [Fact]
    public async Task DisplayTracksCoefficientSourceAndUsesHalfOfUnroundedRate()
    {
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        Task<string> Render(CoefficientSource source, double? percent, Characteristic? focus) =>
            renderer.Dispatcher.InvokeAsync(async () => WebUtility.HtmlDecode((await renderer.RenderComponentAsync<CrushMultiplier>(
                ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["Level"] = 90, ["Percent"] = percent, ["Source"] = source, ["IncludePercent"] = true,
                    ["Stat"] = Characteristic.Strength, ["Focus"] = focus,
                    ["ObservedAtUtc"] = new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Local).ToUniversalTime()
                }))).ToHtmlString()));

        var assumed = await Render(CoefficientSource.Unknown, null, null);
        Assert.Contains("crush-multiplier unknown", assumed);
        Assert.Contains($"[100 %] · [×{1.35:0.00}]", assumed);
        var known = await Render(CoefficientSource.Manual, 100, null);
        Assert.Contains($"100 % · ×{1.35:0.00}", known);
        Assert.DoesNotContain("[", known);
        var projected = await Render(CoefficientSource.DofocusInitial, 102, Characteristic.Vitality);
        Assert.Contains("crush-multiplier dofocus", projected);
        Assert.Contains($"~{101.32:0.##} % · ×{.68:0.00}", projected);
        Assert.DoesNotContain("→", projected);
        Assert.Contains("précédent coeff réel : 102% date : 21/12/26", projected);
        Assert.DoesNotContain("précédent coeff réel", known);
        Assert.DoesNotContain("précédent coeff réel", assumed);
        // 1.389015 / 2 rounds to 0.69, whereas 1.39 / 2 would round to 0.70.
        var fractional = await Render(CoefficientSource.Manual, 102.89, Characteristic.Vitality);
        Assert.Contains($"×{.69:0.00}", fractional);
    }
}
