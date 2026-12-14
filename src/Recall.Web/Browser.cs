using Microsoft.JSInterop;

namespace Recall.Web;

// Browser preferences and focus are optional. Restrictive storage policies or
// a closing tab should never prevent access to the underlying workspace.
internal sealed class Browser(IJSRuntime runtime)
{
    public async ValueTask<T?> InvokeAsync<T>(string name, params object?[] args)
    {
        try
        {
            return await runtime.InvokeAsync<T>(name, args);
        }
        catch (JSException)
        {
            return default;
        }
    }

    public async ValueTask InvokeVoidAsync(string name, params object?[] args)
    {
        try
        {
            await runtime.InvokeVoidAsync(name, args);
        }
        catch (JSException) { }
    }
}
