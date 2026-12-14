using System.Diagnostics;

using Microsoft.AspNetCore.Http;

using Recall.Core;
using Recall.Embeddings;
using Recall.Search;
using Recall.Sqlite;
using Recall.Web.Contracts;

namespace Recall.Web;

internal sealed record WritePlan(string Target, string Phase, Action<WriteContext> Apply);

internal sealed class WriteContext(Store store, Models models, Action<Func<OperationView, OperationView>> report)
{
    public Store Store => store;
    public Models Models => models;
    public Indexing Index { get; } = new(store, new Corpus(store.Home), models);
    public Ingestion Ingest => Program.Ingest(store, models);
    public void Created(string collectionId) => report(x => x with { CollectionId = collectionId });

    public static ChangeSummary Summary(Changes changes) => new(changes.Added, changes.Updated, changes.Missing,
        changes.Removed, changes.Unchanged, changes.Failed, [.. changes.Diagnostics]);

    public void Imported(Changes changes, Document? document = null) => report(x => x with
    {
        Changes = Summary(changes),
        DocumentId = document?.DocumentId,
        Revision = document?.Revision
    });
}

// The caller holds the cross-process writer lease from validation until indexing
// finishes. A lost HTTP connection cannot cancel or replay an accepted write.
internal sealed class Operations(Workspace home)
{
    private sealed class Job(OperationView initial)
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private OperationView _value = initial;
        public OperationView Value => _value with { ElapsedMs = _clock.ElapsedMilliseconds };
        public void Report(Func<OperationView, OperationView> update) => _value = update(_value);
        public DateTimeOffset? Finished { get; private set; }

        public void Finish(ApiError? error)
        {
            _clock.Stop();
            Finished = DateTimeOffset.UtcNow;
            _value = _value with { Status = error == null ? "completed" : "failed", Error = error };
        }
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Job> _jobs = [];
    private Task _active = Task.CompletedTask;
    private bool _closing;

    public Task Drain()
    {
        lock (_gate)
        {
            _closing = true;
            return _active;
        }
    }

    private void Expire()
    {
        DateTimeOffset cutoff = DateTimeOffset.UtcNow.AddMinutes(-30);
        foreach (string id in _jobs.Where(pair => pair.Value.Finished < cutoff).Select(pair => pair.Key).ToArray())
        {
            _jobs.Remove(id);
        }
    }

    public IResult Status(string id)
    {
        lock (_gate)
        {
            Expire();
            return _jobs.TryGetValue(id, out Job? job) ? TypedResults.Json(job.Value, ApiJson.Default.OperationView)
                : throw ApiFailure.Missing("Operation");
        }
    }

    public IResult Start(HttpResponse response, Func<Store, WritePlan> prepare)
    {
        IDisposable writer;
        try
        {
            writer = home.LockWriter(timeout: 0);
        }
        catch (IOException)
        {
            throw new ApiFailure(409, "busy", "Another operation is using this workspace. Wait for it to finish.");
        }
        try
        {
            using var store = new Store(home, false);
            WritePlan plan = prepare(store);
            string id = Id.New("op");
            var initial = new OperationView(id, "/api/operations/" + id, plan.Target, plan.Phase, "running", 0);
            var job = new Job(initial);
            lock (_gate)
            {
                if (_closing || !_active.IsCompleted)
                {
                    throw new ApiFailure(409, "busy", "Wait for the current operation to finish.");
                }
                Expire();
                if (_jobs.Count >= 64)
                {
                    _jobs.Remove(_jobs.MinBy(x => x.Value.Finished).Key);
                }
                _jobs.Add(id, job);
                _active = Task.Run(() => Execute(writer, plan, job));
            }
            response.Headers.Location = initial.StatusUrl;
            return TypedResults.Json(initial, ApiJson.Default.OperationView, statusCode: 202);
        }
        catch
        {
            writer.Dispose();
            throw;
        }
    }

    private void Execute(IDisposable writer, WritePlan plan, Job job)
    {
        void Report(Func<OperationView, OperationView> change)
        {
            lock (_gate)
            {
                job.Report(change);
            }
        }

        ApiError? error = null;
        try
        {
            using (writer)
            using (var store = new Store(home, true))
            using (var models = new Models(home))
            {
                var context = new WriteContext(store, models, Report);
                plan.Apply(context);
                Report(x => x with { Phase = "Updating index" });
                context.Index.Drain();
                Report(x => x with { IndexStatus = store.State().Pending == 0 ? "ready" : "pending", Phase = "Finished" });
            }
        }
        catch (Exception e)
        {
            error = ApiFailure.Describe(e).Error;
        }
        finally
        {
            lock (_gate)
            {
                job.Finish(error);
            }
        }
    }
}
