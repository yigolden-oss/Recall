using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

using Microsoft.JSInterop;

using Recall.Web.Contracts;

namespace Recall.Web;

internal sealed record Prompt(string Title, string Description, string Confirm, Func<string, string?, Task<OperationView>> Action,
    string? Field = null, string? Placeholder = null, string? Detail = null, bool Danger = false, string? Expected = null,
    Action<OperationView>? Completed = null, string? Success = null, bool NameSource = false);

internal sealed partial class WorkspaceState
{
    private Prompt? _pending;
    private CancellationTokenSource? _observer;
    private bool _disposed;
    public Prompt? Dialog { get; private set; }
    public OperationView? Operation { get; private set; }
    public bool StatusUnavailable { get; private set; }
    public bool Submitting { get; private set; }
    public bool Busy => Submitting || Connecting || Refreshing || Operation?.Status == "running" || api.Offline;
    public int DataVersion { get; private set; }

    public async Task AskAsync(Prompt prompt)
    {
        if (Busy || Dialog != null || !api.CanManage)
        {
            return;
        }

        await js.InvokeVoidAsync("recall.rememberFocus");
        Dialog = prompt;
        Notify();
    }

    public async Task CancelAsync()
    {
        if (Submitting)
        {
            return;
        }

        Dialog = null;
        Notify();
        await js.InvokeVoidAsync("recall.focus", (object?)null);
    }

    public void DismissOperation()
    {
        if (Operation?.Status == "running")
        {
            return;
        }

        Operation = null;
        Notify();
    }

    public async Task SubmitAsync(string value, string? source)
    {
        if (Dialog == null || Busy)
        {
            return;
        }

        Prompt command = Dialog;
        Submitting = true;
        Notify();
        try
        {
            Operation = await command.Action(value, source);
            _pending = command;
            Dialog = null;
            Error = null;
            await js.InvokeVoidAsync("recall.focus", (object?)null);
            Observe(Operation.Id);
        }
        catch (RequestFailed e) when (e.Code is "offline" or "unauthorized")
        {
            Dialog = null;
            Report(e.Message);
        }
        finally
        {
            Submitting = false;
            Notify();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _observer?.Cancel();
    }

    private void Observe(string id)
    {
        if (_disposed)
        {
            return;
        }
        _observer?.Cancel();
        _observer = new();
        StatusUnavailable = false;
        _ = ObserveAsync(id, _observer);
    }

    private async Task ObserveAsync(string id, CancellationTokenSource observer)
    {
        CancellationToken cancellation = observer.Token;
        try
        {
            int attempts = 0;
            while (Operation is { Status: "running" } current && current.Id == id)
            {
                if (attempts < 3)
                {
                    if (attempts > 0)
                    {
                        await Task.Delay(250 * attempts, cancellation);
                    }
                    attempts++;
                    OperationView? terminal = await StreamAsync(id, cancellation);
                    if (terminal != null)
                    {
                        await FinishAsync(terminal, cancellation);
                        return;
                    }
                }
                else
                {
                    await Task.Delay(current.ElapsedMs < 1000 ? 180 : 600, cancellation);
                }

                // A missing stream may just be an older server. Only status can expire a job.
                cancellation.ThrowIfCancellationRequested();
                OperationView view = await api.Get($"operations/{Uri.EscapeDataString(id)}", Ui.Json.OperationView, cancellation);
                cancellation.ThrowIfCancellationRequested();
                if (!ApiClient.Valid(view, id))
                {
                    throw new RequestFailed("response", "Unexpected operation status.");
                }
                if (view.ElapsedMs < Operation.ElapsedMs)
                {
                    continue;
                }
                if (view.Status != "running")
                {
                    await FinishAsync(view, cancellation);
                    return;
                }
                UpdateProgress(view);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (RequestFailed e)
        {
            if (cancellation.IsCancellationRequested || Operation?.Id != id)
            {
                return;
            }
            if (e.Status == HttpStatusCode.NotFound)
            {
                _pending = null;
                Operation = null;
                await RefreshWorkspace();
                if (!cancellation.IsCancellationRequested)
                {
                    Report("Operation history expired. Review the refreshed workspace before trying again.");
                }
            }
            else
            {
                StatusUnavailable = true;
                Report(e.Message);
            }
        }
        finally
        {
            if (_observer == observer)
            {
                _observer = null;
                Notify();
            }
            observer.Dispose();
        }
    }

    private async Task<OperationView?> StreamAsync(string id, CancellationToken cancellation)
    {
        try
        {
            await foreach (OperationView view in api.WatchOperationAsync(id, cancellation))
            {
                cancellation.ThrowIfCancellationRequested();
                if (view.ElapsedMs < Operation?.ElapsedMs)
                {
                    continue;
                }
                if (view.Status != "running")
                {
                    return view;
                }
                UpdateProgress(view);
            }
        }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or
            JsonException or OperationCanceledException or JSException)
        {
            cancellation.ThrowIfCancellationRequested();
        }
        return null;
    }

    private void UpdateProgress(OperationView view)
    {
        if (Operation is { Status: "running" } current && current.Id == view.Id && view.ElapsedMs >= current.ElapsedMs)
        {
            Operation = view;
            Notify();
        }
    }

    private async Task FinishAsync(OperationView finished, CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested || Operation?.Id != finished.Id || Operation.Status != "running")
        {
            return;
        }
        Operation = finished;
        Prompt? command = _pending;
        _pending = null;
        if (finished.Error == null)
        {
            command?.Completed?.Invoke(finished);
        }
        await ReloadAsync(finished);
        if (!cancellation.IsCancellationRequested && finished.Error == null && finished.Changes == null && Operation == finished)
        {
            Operation = null;
            Toast(command?.Success ?? "Operation complete");
        }
    }

    public Task NewCollection() => AskAsync(new("Create collection", "Give this collection a name you can use in the CLI and MCP.",
        "Create collection", (name, _) => api.Write("collections", Ui.Json.OperationView,
            JsonContent.Create(new CreateCollection(name), Ui.Json.CreateCollection)),
        Field: "Collection name", Placeholder: "e.g. Project notes", Success: "Collection created"));

    public Task Add(bool folder)
    {
        string endpoint = Scope + "/sources";
        return AskAsync(new(folder ? "Add folder" : "Add file",
            folder ? "Import Markdown, text and PDF files from this folder and its subfolders. Preview future changes in Sync." :
            "Choose a Markdown (.md, .markdown), UTF-8 or BOM-marked text (.txt) file, or a PDF with extractable text.",
            folder ? "Add folder" : "Add file", (path, source) => api.Write(endpoint, Ui.Json.OperationView,
                JsonContent.Create(new AddSource(path, folder, string.IsNullOrEmpty(source) ? null : source), Ui.Json.AddSource)),
            NameSource: true, Field: $"Absolute {(folder ? "folder" : "file")} path on this computer",
            Placeholder: folder ? "/home/alex/notes" : "/home/alex/notes/guide.md"));
    }

    public Task Modify(DocumentView doc, bool remove)
    {
        string endpoint = $"{Scope}/documents/{doc.DocumentId}{(remove ? "" : "/update")}?revision={doc.Revision}";
        return AskAsync(new(remove ? "Remove document?" : "Update from file?",
            remove ? "Only the stored copy will be removed. The source file stays on disk. Sync can import it again if it belongs to a registered folder."
                : $"Read this file again and replace revision {doc.Revision} only if it changed. A failed read keeps the stored copy.",
            remove ? "Remove document" : "Update from file",
            (path, _) => api.Write(endpoint, Ui.Json.OperationView,
                remove ? null : JsonContent.Create(new UpdateFile(path), Ui.Json.UpdateFile), delete: remove),
            Field: remove ? null : "Absolute file path on this computer",
            Detail: doc.DisplayPath, Danger: remove, Success: "Document removed", Completed: op =>
            {
                if (remove && DocumentId == doc.DocumentId)
                {
                    Navigate(Link("documents"), true);
                }
            }));
    }

    public Task Reindex()
    {
        string endpoint = Scope + "/reindex";
        return AskAsync(new("Rebuild shared index?", "This rebuilds the index for all collections from stored text. The source files can stay offline.",
            "Rebuild index", (_, _) => api.Write(endpoint, Ui.Json.OperationView), Success: "Index rebuilt"));
    }

    public Task DeleteCollection()
    {
        CollectionView collection = Current!;
        string endpoint = Scope;
        return AskAsync(new("Remove collection?", $"This permanently removes {Ui.Count(collection.Documents, "stored document")} and the registered sources. Files on disk stay untouched.",
            "Remove collection", (_, _) => api.Write(endpoint, Ui.Json.OperationView, delete: true),
            Field: $"Type {collection.Name} to confirm", Danger: true, Expected: collection.Name, Success: "Collection removed"));
    }
}
