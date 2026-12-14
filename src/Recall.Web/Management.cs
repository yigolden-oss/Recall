using System.Net.Http.Json;

using Recall.Web.Contracts;

namespace Recall.Web;

internal sealed record Prompt(string Title, string Description, string Confirm, Func<string, string?, Task<OperationView>> Action,
    string? Field = null, string? Placeholder = null, string? Detail = null, bool Danger = false, string? Expected = null,
    Action<OperationView>? Completed = null, string? Success = null, bool NameSource = false);

internal sealed partial class WorkspaceState
{
    private Prompt? _pending;
    private bool _polling;
    public Prompt? Dialog { get; private set; }
    public OperationView? Operation { get; private set; }
    public bool StatusUnavailable { get; private set; }
    public bool Submitting { get; private set; }
    public bool Busy => Submitting || Operation?.Status == "running" || api.Offline;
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
            _ = PollAsync();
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

    private async Task PollAsync()
    {
        if (_polling)
        {
            return;
        }

        _polling = true;
        StatusUnavailable = false;
        try
        {
            while (Operation is { Status: "running" } op)
            {
                await Task.Delay(op.ElapsedMs < 1000 ? 180 : 600);
                Operation = await api.Get($"operations/{op.Id}", Ui.Json.OperationView);
                if (Operation.Status == "running")
                {
                    Notify();
                    continue;
                }
                Prompt? command = _pending;
                _pending = null;
                if (Operation.Error == null)
                {
                    command?.Completed?.Invoke(Operation);
                }
                OperationView finished = Operation;
                DataVersion++;
                await ReloadAsync(finished);
                if (finished.Error == null && finished.Changes == null && Operation == finished)
                {
                    Operation = null;
                    Toast(command?.Success ?? "Operation complete");
                }
            }
        }
        catch (RequestFailed e)
        {
            if (e.Code == "not_found")
            {
                _pending = null;
                Operation = null;
                DataVersion++;
                await Refresh();
                Report("Operation history expired. Review the refreshed workspace before trying again.");
            }
            else
            {
                StatusUnavailable = true;
                Report(e.Message);
            }
        }
        finally
        {
            _polling = false;
            Notify();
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
