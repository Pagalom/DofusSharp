namespace BestCrush.Services;

/// <summary>User hiding takes precedence over later automatic display requests, for this app session.</summary>
internal sealed class OverlayVisibilityIntent
{
    private readonly HashSet<WorkspaceOverlayKind> _hidden=[];
    internal bool AllHidden {get;private set;}
    internal bool AllowsAutomatic(WorkspaceOverlayKind kind)=>!AllHidden && !_hidden.Contains(kind);
    internal void Hide(WorkspaceOverlayKind kind)=>_hidden.Add(kind);
    internal void Show(WorkspaceOverlayKind kind)=>_hidden.Remove(kind);
    internal void HideAll()=>AllHidden=true;
    internal void RestoreAll()=>AllHidden=false;
}
