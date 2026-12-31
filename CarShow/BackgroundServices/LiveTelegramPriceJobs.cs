namespace CarShow.BackgroundServices;

// Request-scoped lookup work is tracked only in process memory, with bounded retention.
public sealed class LiveTelegramPriceJobs(IServiceScopeFactory scopes, IHostApplicationLifetime lifetime,
    ILogger<LiveTelegramPriceJobs> logger)
{
    private sealed record Job(Guid Owner, DateTimeOffset ExpiresAt, Task<LivePriceResult?> Work);
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Job> _jobs = new();

    public Guid? Start(Guid owner, string query)
    {
        lock (_gate)
        {
            foreach (var expired in _jobs.Where(x => x.Value.ExpiresAt <= DateTimeOffset.UtcNow && x.Value.Work.IsCompleted).Select(x => x.Key).ToArray())
                _jobs.Remove(expired);
            // Bound outbound Telegram work across all users, and bound in-memory results.
            if (_jobs.Count >= 100 || _jobs.Values.Any(x => !x.Work.IsCompleted)) return null;
            var id = Guid.NewGuid();
            var work = Task.Run(async () =>
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
                deadline.CancelAfter(TimeSpan.FromMinutes(5));
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    return await scope.ServiceProvider.GetRequiredService<TelegramScanService>().LookupLivePriceAsync(query, deadline.Token);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Live Telegram lookup did not complete.");
                    return null;
                }
            });
            _jobs[id] = new Job(owner, DateTimeOffset.UtcNow.AddMinutes(15), work);
            return id;
        }
    }

    public (string Status, LivePriceResult? Result)? Read(Guid owner, Guid id)
    {
        lock (_gate)
        {
            if (!_jobs.TryGetValue(id, out var job) || job.Owner != owner || job.ExpiresAt <= DateTimeOffset.UtcNow) return null;
            if (!job.Work.IsCompleted) return ("running", null);
            if (!job.Work.IsCompletedSuccessfully || job.Work.Result is null) return ("failed", null);
            return ("completed", job.Work.Result);
        }
    }
}
