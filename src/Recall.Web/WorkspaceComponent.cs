using Microsoft.AspNetCore.Components;

using Recall.Web.Contracts;

namespace Recall.Web;

public abstract class WorkspaceComponent : ComponentBase
{
    [CascadingParameter] internal WorkspaceState State { get; set; } = default!;
}

// The keyed page keeps its own collection through its last render, even if a
// refresh just removed the selected collection or switched the workspace.
public abstract class CollectionPage : WorkspaceComponent
{
    [Parameter, EditorRequired] public CollectionView Current { get; set; } = default!;
    protected string Scope => $"collections/{Current.Id}";
}
