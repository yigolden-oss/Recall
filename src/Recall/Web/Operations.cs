using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;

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
    private long _nextReport;
    private OperationProgress _previous;
    public Indexing Index => new(store, new Corpus(store.Home), models, Progress);
    public Ingestion Ingest => Program.Ingest(store, models, Progress);

    public void Progress(OperationProgress value)
    {
        long now = Environment.TickCount64;
        if (now < _nextReport && value.Phase == _previous.Phase && value.Unit == _previous.Unit &&
            value.Total == _previous.Total && value.Processed != value.Total)
        {
            return;
        }
        _nextReport = now + 200;
        _previous = value;
        Publish(value);
    }

    private void Publish(OperationProgress value) => report(x => x with
    {
        Phase = value.Phase,
        Processed = value.Processed,
        Total = value.Total,
        Unit = value.Unit switch
        {
            ProgressUnit.Files => "files",
            ProgressUnit.Documents => "documents",
            ProgressUnit.Chunks => "chunks",
            ProgressUnit.Bytes => "bytes",
            _ => null
        }
    });

    public void Created(string collectionId) => report(x => x with { CollectionId = collectionId });

    public static ChangeSummary Summary(Changes changes, int maxMessages = int.MaxValue)
    {
        string[] messages = changes.Diagnostics.Count <= maxMessages ? [.. changes.Diagnostics] :
            [.. changes.Diagnostics.Take(maxMessages), $"And {changes.Diagnostics.Count - maxMessages} more diagnostics."];
        return new(changes.Added, changes.Updated, changes.Missing, changes.Removed, changes.Unchanged, changes.Failed, messages);
    }

    public void Imported(Changes changes, Document? document = null)
    {
        ChangeSummary summary = Summary(changes, maxMessages: 100);
        report(x => x with { Changes = summary, DocumentId = document?.DocumentId, Revision = document?.Revision });
    }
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
        public DateTimeOffset? Finished { get; private set; }
        public HashSet<ChannelWriter<OperationView>> Subscribers { get; } = [];

        public void Report(Func<OperationView, OperationView> update)
        {
            _value = update(_value);
            if (Subscribers.Count != 0)
            {
                OperationView snapshot = Value;
                foreach (ChannelWriter<OperationView> subscriber in Subscribers)
                {
                    subscriber.TryWrite(snapshot);
                }
            }
        }

        public void Finish(ApiError? error)
        {
            _clock.Stop();
            Finished = DateTimeOffset.UtcNow;
            Report(x => x with { Status = error == null ? "completed" : "failed", Error = error });
            foreach (ChannelWriter<OperationView> subscriber in Subscribers)
            {
                subscriber.TryComplete();
            }
            Subscribers.Clear();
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

    private Job Find(string id)
    {
        Expire();
        return _jobs.TryGetValue(id, out Job? job) ? job : throw ApiFailure.Missing("Operation");
    }

    public IResult Status(string id)
    {
        OperationView snapshot;
        lock (_gate)
        {
            snapshot = Find(id).Value;
        }
        return TypedResults.Json(snapshot, ApiJson.Default.OperationView);
    }

    public IResult Events(string id, IHostApplicationLifetime lifetime)
    {
        // Resolve before the streaming result starts the response headers.
        Job job;
        lock (_gate)
        {
            job = Find(id);
        }
        return TypedResults.ServerSentEvents(SnapshotsAsync(job, lifetime.ApplicationStopping), eventType: "operation");
    }

    private async IAsyncEnumerable<string> SnapshotsAsync(Job job, CancellationToken stopping,
        [EnumeratorCancellation] CancellationToken cancellation = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, cancellation);
        var channel = Channel.CreateBounded<OperationView>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest,
            AllowSynchronousContinuations = false
        });
        lock (_gate)
        {
            channel.Writer.TryWrite(job.Value);
            if (job.Finished == null)
            {
                job.Subscribers.Add(channel.Writer);
            }
            else
            {
                channel.Writer.TryComplete();
            }
        }
        try
        {
            while (!linked.IsCancellationRequested)
            {
                OperationView snapshot;
                using (var silence = CancellationTokenSource.CreateLinkedTokenSource(linked.Token))
                {
                    silence.CancelAfter(TimeSpan.FromSeconds(10));
                    try
                    {
                        snapshot = await channel.Reader.ReadAsync(silence.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        if (linked.IsCancellationRequested)
                        {
                            yield break;
                        }
                        lock (_gate)
                        {
                            snapshot = job.Value;
                        }
                    }
                }
                yield return JsonSerializer.Serialize(snapshot, ApiJson.Default.OperationView);
                if (snapshot.Status is "completed" or "failed")
                {
                    yield break;
                }
            }
        }
        finally
        {
            lock (_gate)
            {
                job.Subscribers.Remove(channel.Writer);
            }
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
                try
                {
                    context.Index.Drain();
                    if (store.State().Pending != 0)
                    {
                        Report(x => x with { IndexStatus = "pending" });
                        throw new InvalidOperationException("Indexing incomplete.");
                    }
                }
                catch (Exception e)
                {
                    ApiError failure = ApiFailure.Describe(e).Error;
                    error = failure with { Message = $"Indexing failed. Saved changes remain in the workspace. {failure.Message}" };
                    return;
                }
                Report(x => x with { IndexStatus = "ready", Phase = "Finished", Processed = null, Total = null, Unit = null });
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
