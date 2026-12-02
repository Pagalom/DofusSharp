using System.Reflection;
using BestCrush.Domain.Models;
using BestCrush.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tests.BestCrush;

public sealed class OverlayHidingTest
{
    private const BindingFlags Hidden=BindingFlags.Instance|BindingFlags.NonPublic;
    private sealed class UnusedScopes:IServiceScopeFactory
    {public IServiceScope CreateScope()=>throw new InvalidOperationException("No database needed for visibility tests.");}
    private static OverlayWorkspaceService Data()=>new(new UnusedScopes(),new CurrentServerState(),new(),null!,null!,new(),NullLogger<OverlayWorkspaceService>.Instance);
    private static OverlayWindowsService Host(OverlayWorkspaceService data,params WorkspaceOverlayKind[] kinds)
    {
        var host=new OverlayWindowsService(data,null!);
        var windows=(Dictionary<string,OverlayWindowView>)typeof(OverlayWindowsService).GetField("_windows",Hidden)!.GetValue(host)!;
        foreach(var kind in kinds)windows.Add(kind.ToString(),new(){Id=kind.ToString(),Kind=kind,Title=kind.ToString(),Visible=true,RequestedVisible=true});
        return host;
    }
    [Fact]
    public void AutomaticDisplayStillWorksBeforeAnyUserHiding()
    {
        var host=Host(Data(),WorkspaceOverlayKind.Profitability);
        var view=host.Get(WorkspaceOverlayKind.Profitability.ToString())!;view.Visible=false;view.RequestedVisible=false;
        host.ShowCore(WorkspaceOverlayKind.Profitability,automatic:true);
        Assert.True(host.IsVisible(WorkspaceOverlayKind.Profitability));Assert.True(view.RequestedVisible);
    }
    [Theory]
    [InlineData(WorkspaceOverlayKind.Forgemaging)]
    [InlineData(WorkspaceOverlayKind.Profitability)]
    public void AutomaticRequestsCannotUndoIndividualHiding(WorkspaceOverlayKind kind)
    {
        var host=Host(Data(),kind);
        host.HideCore(kind.ToString());
        for(int i=0;i<10;i++)host.ShowCore(kind,automatic:true);
        Assert.False(host.IsVisible(kind));Assert.False(host.Get(kind.ToString())!.RequestedVisible);
    }
    [Fact]
    public void AnExplicitShowReenablesProfitabilityWithoutUnhidingFm()
    {
        var host=Host(Data(),WorkspaceOverlayKind.Profitability,WorkspaceOverlayKind.Forgemaging);
        host.HideCore(WorkspaceOverlayKind.Profitability.ToString());host.HideCore(WorkspaceOverlayKind.Forgemaging.ToString());
        host.ShowCore(WorkspaceOverlayKind.Profitability);
        host.ShowCore(WorkspaceOverlayKind.Forgemaging,automatic:true);
        Assert.True(host.IsVisible(WorkspaceOverlayKind.Profitability));Assert.False(host.IsVisible(WorkspaceOverlayKind.Forgemaging));
        host.ShowCore(WorkspaceOverlayKind.Profitability,automatic:true);Assert.True(host.IsVisible(WorkspaceOverlayKind.Profitability));
    }
    [Fact]
    public void F7BlocksAutomaticOpeningIncludingAnOverlayThatDidNotExistYet()
    {
        var host=Host(Data(),WorkspaceOverlayKind.Profitability);
        host.ToggleAllCore();
        host.ShowCore(WorkspaceOverlayKind.Forgemaging,automatic:true);host.ShowCore(WorkspaceOverlayKind.Profitability,automatic:true);
        Assert.Null(host.Get(WorkspaceOverlayKind.Forgemaging.ToString()));Assert.False(host.IsVisible(WorkspaceOverlayKind.Profitability));
        host.ToggleAllCore();Assert.True(host.IsVisible(WorkspaceOverlayKind.Profitability));Assert.Null(host.Get(WorkspaceOverlayKind.Forgemaging.ToString()));
    }
    [Fact]
    public void F7RestoresOnlyItsOwnHiddenWindowsAndRespectsLaterIndividualChoices()
    {
        var host=Host(Data(),WorkspaceOverlayKind.Profitability,WorkspaceOverlayKind.Forgemaging);
        host.ToggleAllCore();host.HideCore(WorkspaceOverlayKind.Forgemaging.ToString());host.ToggleAllCore();
        Assert.True(host.IsVisible(WorkspaceOverlayKind.Profitability));Assert.False(host.IsVisible(WorkspaceOverlayKind.Forgemaging));
        host.ShowCore(WorkspaceOverlayKind.Forgemaging,automatic:true);Assert.False(host.IsVisible(WorkspaceOverlayKind.Forgemaging));
    }
    [Fact]
    public async Task FinishingAFocusCalculationDoesNotReopenAWindowHiddenWhileItWasRunning()
    {
        var data=Data();var host=Host(data,WorkspaceOverlayKind.Profitability);
        data.ShowRequested+=kind=>host.ShowCore(kind);
        var gate=(SemaphoreSlim)typeof(OverlayWorkspaceService).GetField("_calculationGate",Hidden)!.GetValue(data)!;
        await gate.WaitAsync();
        Task focus;
        try
        {
            focus=data.FocusAsync(new Equipment(10){Name="New item"},"A");
            Assert.True(data.Loading);Assert.True(host.IsVisible(WorkspaceOverlayKind.Profitability));
            host.HideCore(WorkspaceOverlayKind.Profitability.ToString());
        }
        finally{gate.Release();}
        await focus;
        Assert.False(host.IsVisible(WorkspaceOverlayKind.Profitability));Assert.False(data.Loading);
        Assert.Equal(10,data.Profitability!.Item.DofusDbId);
    }
}
