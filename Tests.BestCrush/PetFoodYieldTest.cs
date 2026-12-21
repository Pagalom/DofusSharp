using System.Net;
using BestCrush.Components.Pure;
using BestCrush.Domain.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests.BestCrush;

public sealed class PetFoodYieldTest
{
    [Theory]
    [InlineData(2L)]
    [InlineData(null)]
    public async Task ShowsExperienceAndLevel100QuantityWithCostWhenQuoted(long? price)
    {
        using var provider = new ServiceCollection().AddLogging().AddSingleton(new global::BestCrush.Services.BestCrushSettingsService(Moq.Mock.Of<Microsoft.Maui.Storage.IPreferences>())).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider,provider.GetRequiredService<ILoggerFactory>());
        var root=await renderer.Dispatcher.InvokeAsync(()=>renderer.RenderComponentAsync<PetFoodYield>(ParameterView.FromDictionary(new Dictionary<string,object?>
        {
            [nameof(PetFoodYield.Food)]=new PetFoodDefinition{DofusDbId=10,Name="Aliment",Experience=.5,ExperienceSource="Calcul client"},
            [nameof(PetFoodYield.Price1)]=price
        })));
        string html=WebUtility.HtmlDecode(await renderer.Dispatcher.InvokeAsync(root.ToHtmlString));
        const int quantity = 359_184; // 179 592 XP at 0.5 XP per unit.
        var cost = price is null ? "—" : $"{quantity * price.Value:N0} K";
        Assert.Contains($">{0.5:0.#####}</span>",html);
        Assert.Contains("XP/u",html);
        Assert.Contains("nb lvl100",html);
        Assert.Contains($">{quantity:N0}</span>",html);
        Assert.Contains($"title=\"prix lvl100 : {cost}\"",html);
        Assert.Contains("class=\"food-metric\"",html);
        Assert.DoesNotContain("XP/K",html);
        Assert.DoesNotContain("XP par kama",html);
        Assert.DoesNotContain("<input",html);
        Assert.DoesNotContain("Enregistrer",html);Assert.DoesNotContain("xp-origin",html);
    }
}
