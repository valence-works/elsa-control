using System.Text.Json;
using System.Text.Json.Serialization;

namespace ElsaControl.Api.ImageBuilds;

[JsonConverter(typeof(JsonStringEnumConverter<ImageBuildState>))]
internal enum ImageBuildState { Queued, Building, Verifying, Cancelling, Publishing, Succeeded, Failed, Cancelled }

internal sealed record ImageBuildResult(string Image, string Compose, string? Platform = null);

internal sealed record ImageBuildJob(Guid Id, Guid WorkspaceId, Guid RequestId, string Revision,
    ImageBuildState State, DateTimeOffset CreatedAt, ImageBuildResult? Result = null, string? Failure = null, BuildProfile? Profile = null,
    bool CleanupPending = false);

internal sealed record ClaimedImageBuild(ImageBuildJob Job, CancellationTokenSource Cancellation) : IDisposable
{
    public void Dispose() => Cancellation.Dispose();
}

internal sealed class ImageBuildQueue : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly object _gate = new();
    private readonly string _directory;
    private readonly FileStream? _lease;
    private readonly Dictionary<Guid, ImageBuildJob> _jobs = [];
    private ClaimedImageBuild? _active;

    public ImageBuildQueue(ImageBuildRecipes recipes, bool runLocally = true)
    {
        _directory = recipes.Settings.StateDirectory;
        if (!runLocally || !recipes.Enabled || recipes.Settings.WorkerUrl.Length > 0)
            return;

        recipes.Validate();
        Directory.CreateDirectory(_directory);
        _lease = File.Open(Path.Combine(_directory, "worker.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            foreach (var file in Directory.EnumerateFiles(_directory, "*.json"))
            {
                var job = JsonSerializer.Deserialize<ImageBuildJob>(File.ReadAllBytes(file), Json)
                    ?? throw new InvalidOperationException("An image build record is unreadable.");
                _jobs.Add(job.Id, job);
                if (job.State == ImageBuildState.Queued && !recipes.Allows(job.WorkspaceId))
                    Save(job with { State = ImageBuildState.Failed, Failure = "The workspace no longer has access to image builds." });
                else if (!IsTerminal(job.State) && job.State != ImageBuildState.Queued)
                    Save(job.State == ImageBuildState.Cancelling
                        ? job with { State = ImageBuildState.Cancelled }
                        : job with { State = ImageBuildState.Failed, Failure = "The build worker restarted. Start a new build to retry." });
            }
        }
        catch
        {
            _lease.Dispose();
            throw;
        }
    }

    public ImageBuildJob[] List(Guid workspaceId)
    {
        lock (_gate)
            return _jobs.Values.Where(job => job.WorkspaceId == workspaceId).OrderByDescending(job => job.CreatedAt).Take(15).ToArray();
    }

    public ImageBuildJob? Get(Guid workspaceId, Guid id)
    {
        lock (_gate)
            return _jobs.TryGetValue(id, out var job) && job.WorkspaceId == workspaceId ? job : null;
    }

    public (ImageBuildJob? Job, string? Conflict) Enqueue(Guid workspaceId, Guid requestId, ImageBuildRecipe recipe)
    {
        lock (_gate)
        {
            var previous = _jobs.Values.FirstOrDefault(job => job.WorkspaceId == workspaceId && job.RequestId == requestId);
            if (previous is not null)
                return previous.Revision == recipe.Revision
                    ? (previous, null)
                    : (null, "That request already belongs to a different image build.");

            if (_jobs.Values.Any(job => job.WorkspaceId == workspaceId && !IsTerminal(job.State)))
                return (null, "This workspace already has an active image build.");

            var now = DateTimeOffset.UtcNow;
            if (_jobs.Values.Count(job => job.WorkspaceId == workspaceId && job.CreatedAt > now.AddDays(-1)) >= 5)
                return (null, "This workspace has reached its five-build daily pilot limit.");

            return (Save(new ImageBuildJob(Guid.NewGuid(), workspaceId, requestId, recipe.Revision, ImageBuildState.Queued, now, Profile: recipe.Profile)), null);
        }
    }

    public ClaimedImageBuild? Claim()
    {
        lock (_gate)
        {
            var job = _jobs.Values.Where(job => job.State == ImageBuildState.Queued).MinBy(job => job.CreatedAt);
            if (_active is not null || job is null)
                return null;

            _active = new ClaimedImageBuild(Save(job with { State = ImageBuildState.Building, CleanupPending = true }), new CancellationTokenSource());
            return _active;
        }
    }

    public ImageBuildJob[] ResourcesToReconcile()
    {
        lock (_gate)
            return _jobs.Values.Where(job => job.CleanupPending).ToArray();
    }

    public void MarkResourcesReconciled(Guid id)
    {
        lock (_gate)
            Save(_jobs[id] with { CleanupPending = false });
    }

    public ImageBuildJob? Cancel(Guid workspaceId, Guid id)
    {
        lock (_gate)
        {
            var job = Get(workspaceId, id);
            if (job?.State == ImageBuildState.Queued)
                return Save(job with { State = ImageBuildState.Cancelled });
            if (job?.State is ImageBuildState.Building or ImageBuildState.Verifying)
            {
                var cancelling = Save(job with { State = ImageBuildState.Cancelling });
                _active!.Cancellation.Cancel();
                return cancelling;
            }

            return job;
        }
    }

    public void Advance(Guid id, ImageBuildState state)
    {
        lock (_gate)
        {
            var job = _jobs[id];
            if (job.State == ImageBuildState.Cancelling)
                throw new OperationCanceledException();
            Save(job with { State = state });
        }
    }

    public void Finish(Guid id, ImageBuildResult? result, string? failure)
    {
        lock (_gate)
        {
            var job = _jobs[id];
            Save(job.State == ImageBuildState.Cancelling
                ? job with { State = ImageBuildState.Cancelled }
                : result is not null
                    ? job with { State = ImageBuildState.Succeeded, Result = result }
                    : job with { State = ImageBuildState.Failed, Failure = failure });
            _active = null;
        }
    }

    private ImageBuildJob Save(ImageBuildJob job)
    {
        var path = Path.Combine(_directory, $"{job.Id:N}.json");
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(job, Json));
        File.Move(temporary, path, overwrite: true);
        _jobs[job.Id] = job;
        return job;
    }

    private static bool IsTerminal(ImageBuildState state) =>
        state is ImageBuildState.Cancelled or ImageBuildState.Failed or ImageBuildState.Succeeded;

    public void Dispose() => _lease?.Dispose();
}
