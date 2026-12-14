using Microsoft.AspNetCore.Components;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.JSInterop;

using Recall.Web.Contracts;

namespace Recall.Web;

internal static class Ui
{
    public static ApiJson Json => ApiJson.Default;
    public static string FileName(string path) => path.Split('/')[^1];
    public static string Parent(string path) => path[..Math.Max(0, path.LastIndexOf('/'))];
    public static string Count(int n, string item) => $"{n:N0} {item}{(n == 1 ? "" : "s")}";
    public static string Reference(Hit hit) => hit.Page != null ? $"Page {hit.Page}" :
        hit.FirstLine == hit.LastLine ? $"Line {hit.FirstLine}" : $"Lines {hit.FirstLine}–{hit.LastLine}";
    public static string ModeName(string mode) => mode switch
    {
        "semantic" => "Semantic",
        "hybrid" => "Hybrid",
        "keyword" => "Keyword",
        _ => "Auto"
    };
}

internal sealed class DocumentState
{
    public string Filter { get; set; } = "";
    public int Position { get; set; }
    public int Offset { get; set; }
    public string? Selected { get; set; }
}

internal sealed class SearchState
{
    public string Query { get; set; } = "";
    public string Mode { get; set; } = "";
    public int Limit { get; set; } = 10;
    public Hits? Results { get; set; }
    public string? Submitted { get; set; }
    public int Offset { get; set; }
    public HashSet<string> JsonVisible { get; } = [];
    public Dictionary<string, PassageContext> Expanded { get; } = [];
}

internal sealed partial class WorkspaceState(ApiClient api, NavigationManager nav, Browser js) : IDisposable
{
    private int _refresh;
    private int _notice;
    public event Action? Changed;
    public WorkspaceView? Library { get; private set; }
    public CollectionView? Current { get; private set; }
    public string Page { get; private set; } = "documents";
    public string? DocumentId { get; private set; }
    public string? Anchor { get; private set; }
    public bool FromSearch => Anchor?.StartsWith("chunk_") == true;
    public DocumentState Documents { get; private set; } = new();
    public SearchState Search { get; private set; } = new();
    public DesignThemeModes Theme { get; private set; }
    public string? Error { get; private set; }
    public string? Notice { get; private set; }
    public bool Refreshing { get; private set; }
    public bool Connecting { get; private set; }
    public string Scope => $"collections/{Current?.Id}";
    public string Link(string page) => page == "models" ? "/models" : Current == null ? "/" : $"/{Scope}/{page}";
    public void Navigate(string path, bool replace = false) => nav.NavigateTo(path, replace: replace);
    public void Notify() => Changed?.Invoke();

    public async Task ConnectAsync()
    {
        if (Connecting)
        {
            return;
        }
        Connecting = true;
        Notify();
        try
        {
            await api.ConnectAsync();
            string? stored = await js.InvokeAsync<string?>("recall.read", "theme");
            Theme = stored switch { "Dark" => DesignThemeModes.Dark, "Light" => DesignThemeModes.Light, _ => DesignThemeModes.System };
            await js.InvokeVoidAsync("recall.theme", Theme.ToString());
            if (Operation is { Status: "running" } op)
            {
                Error = null;
                Observe(op.Id);
                Notify();
            }
            else
            {
                await RefreshWorkspace();
            }
        }
        catch (RequestFailed e)
        {
            Report(e.Message);
        }
        finally
        {
            Connecting = false;
            Notify();
        }
    }

    public async Task SetThemeAsync(DesignThemeModes theme)
    {
        Theme = theme;
        await js.InvokeVoidAsync("recall.theme", theme.ToString());
        await js.InvokeVoidAsync("recall.save", "theme", theme.ToString());
        Notify();
    }

    public Task Refresh() => ReloadAsync(null);

    public Task RefreshWorkspace() => ReloadAsync(null, invalidate: true);

    private async Task ReloadAsync(OperationView? finished, bool invalidate = false)
    {
        int update = ++_refresh;
        Refreshing = true;
        Notify();
        if (invalidate || finished != null)
        {
            DataVersion++;
        }
        try
        {
            WorkspaceView library = await api.Get("collections", Ui.Json.WorkspaceView);
            if (update != _refresh)
            {
                return;
            }
            Error = null;
            Library = library;
            if (finished is { CollectionId: not null, Status: "completed" } created)
            {
                Navigate($"/collections/{created.CollectionId}/documents", replace: true);
            }
            else
            {
                await RouteAsync(finished?.Status == "completed");
            }
        }
        catch (RequestFailed e)
        {
            Report(e.Message);
        }
        finally
        {
            if (update == _refresh)
            {
                Refreshing = false;
                Notify();
            }
        }
    }

    public async Task RouteAsync(bool afterWrite = false)
    {
        if (Library == null)
        {
            return;
        }
        Uri url = new(nav.Uri);
        string[] parts = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string? requested = parts is ["collections", _, _, ..] ? parts[1] : null;
        string? saved = requested ?? Current?.Id ?? await js.InvokeAsync<string?>("recall.read", "collection");
        CollectionView? target = Library.Collections.FirstOrDefault(c => c.Id == saved) ?? Library.Collections.FirstOrDefault();
        if (target?.Id != Current?.Id)
        {
            Documents = new();
            Search = new();
            Error = null;
            await js.InvokeVoidAsync("recall.resetScroll");
        }
        Current = target;
        if (target != null)
        {
            await js.InvokeVoidAsync("recall.save", "collection", target.Id);
        }
        Page = parts is ["models"] ? "models" : requested != null && target?.Id == requested ? parts[2] : "documents";
        DocumentId = Page == "documents" && parts.Length == 4 && requested == target?.Id ? parts[3] : null;
        Anchor = DocumentId != null ? url.Fragment.TrimStart('#') : null;
        if (Page != "models" && requested != target?.Id)
        {
            if (requested != null && !afterWrite)
            {
                Error = "This collection no longer exists. The workspace has been refreshed.";
            }
            Navigate(Link("documents"), replace: true);
        }
        Notify();
    }

    public void Report(string? message)
    {
        Error = message;
        Notify();
    }

    public async Task CopyAsync(string content, string label)
    {
        if (await js.InvokeAsync<bool>("recall.copy", content))
        {
            Toast($"{label} copied");
        }
        else
        {
            Report("Clipboard unavailable. Select and copy the text manually.");
        }
    }

    public void Toast(string message)
    {
        Notice = message;
        Notify();
        _ = ClearNoticeAsync(++_notice);
    }

    private async Task ClearNoticeAsync(int id)
    {
        await Task.Delay(3200);
        if (id == _notice)
        {
            Notice = null;
            Notify();
        }
    }
}
