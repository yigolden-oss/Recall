using Microsoft.AspNetCore.Components;

namespace Recall.Web;

public abstract class WorkspaceComponent : ComponentBase
{
    [CascadingParameter] internal WorkspaceState State { get; set; } = default!;
}
