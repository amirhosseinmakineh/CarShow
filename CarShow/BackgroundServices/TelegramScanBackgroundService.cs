using System.Threading.Channels;
using Microsoft.Data.SqlClient;
using System.Data;
using System.Text.Json;

namespace CarShow.BackgroundServices;

public sealed class TelegramScanStatus
{
    private readonly string _connectionString;
    private readonly ILogger<TelegramScanStatus>? _logger;
    public TelegramScanStatus(IConfiguration config, ILogger<TelegramScanStatus>? logger = null)
    {
        _connectionString = config.GetConnectionString("CarShow")
            ?? throw new InvalidOperationException("CarShow connection string missing.");
        _logger = logger;
    }

    public SqlConnection CreateConnection() => new(_connectionString);

    public SqlConnection CreateLockConnection()
        => new(new SqlConnectionStringBuilder(_connectionString) { Pooling = false }.ConnectionString);

    // Additive, guarded schema change; no Cars or existing tables are altered.
    public async Task EnsureSchemaAsync(CancellationToken ct)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            IF OBJECT_ID(N'dbo.TelegramScanJobs', N'U') IS NULL
            BEGIN
                CREATE TABLE dbo.TelegramScanJobs (
                    Id bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
                    Status nvarchar(32) NOT NULL,
                    StartedAt datetimeoffset NOT NULL,
                    FinishedAt datetimeoffset NULL,
                    TotalChannels int NOT NULL DEFAULT 0,
                    CompletedChannels int NOT NULL DEFAULT 0,
                    FailedChannels int NOT NULL DEFAULT 0,
                    MessagesProcessed int NOT NULL DEFAULT 0,
                    ParsedCars int NOT NULL DEFAULT 0,
                    ReferenceCount int NOT NULL DEFAULT 0,
                    SavedCars int NOT NULL DEFAULT 0,
                    ChannelErrors nvarchar(max) NOT NULL DEFAULT N'{}',
                    Error nvarchar(max) NULL,
                    ResultsJson nvarchar(max) NULL
                );
            END
            IF COL_LENGTH(N'dbo.TelegramScanJobs', N'ResultsJson') IS NULL
                ALTER TABLE dbo.TelegramScanJobs ADD ResultsJson nvarchar(max) NULL;
            """;
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<long> StartAsync(SqlConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO dbo.TelegramScanJobs (Status, StartedAt)
            OUTPUT INSERTED.Id VALUES (N'Running', SYSDATETIMEOFFSET());
            """;
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct));
    }

    public Task UpdateAsync(long id, string status, int completed, TelegramScanOutcome? result,
        string? error, CancellationToken ct)
        => WriteStatusAsync(id, status, completed, result, error, includeReport: true, ct);

    // A report write can fail independently of the already committed comparison.
    // Record the actual terminal outcome without touching the report column. Only
    // update a still-Running job: a previous write may have committed even if its
    // response was lost, and recovery must never overwrite that saved report.
    internal Task UpdateTerminalSummaryAsync(long id, string status, TelegramScanOutcome? result,
        string? error, CancellationToken ct)
        => WriteStatusAsync(id, status, 0, result, error, includeReport: false, ct);

    private async Task WriteStatusAsync(long id, string status, int completed, TelegramScanOutcome? result,
        string? error, bool includeReport, CancellationToken ct)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE dbo.TelegramScanJobs SET
                Status = @status,
                FinishedAt = CASE WHEN @status = N'Running' THEN NULL ELSE SYSDATETIMEOFFSET() END,
                TotalChannels = @total,
                CompletedChannels = @completed,
                FailedChannels = @failed,
                MessagesProcessed = @messages,
                ParsedCars = @parsed,
                ReferenceCount = @references,
                SavedCars = @saved,
                ChannelErrors = @errors,
                Error = @error
            """ + (includeReport
                ? ", ResultsJson = @results WHERE Id = @id;"
                : " WHERE Id = @id AND Status = N'Running';");
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@status", status);
        command.Parameters.AddWithValue("@total", result?.TotalChannels ?? 0);
        command.Parameters.AddWithValue("@completed", completed);
        command.Parameters.AddWithValue("@failed", result?.FailedChannels ?? 0);
        command.Parameters.AddWithValue("@messages", result?.MessagesProcessed ?? 0);
        command.Parameters.AddWithValue("@parsed", result?.ParsedCars ?? 0);
        command.Parameters.AddWithValue("@references", result?.ReferenceCount ?? 0);
        command.Parameters.AddWithValue("@saved", result?.SavedCars ?? 0);
        command.Parameters.AddWithValue("@errors", JsonSerializer.Serialize(result?.ChannelErrors ?? new Dictionary<string, string>()));
        command.Parameters.Add("@error", SqlDbType.NVarChar, -1).Value = (object?)error ?? DBNull.Value;
        if (includeReport)
            command.Parameters.Add("@results", SqlDbType.NVarChar, -1).Value = result == null ? DBNull.Value : (object)JsonSerializer.Serialize(result.Value);
        await command.ExecuteNonQueryAsync(ct);
    }

    private const string ScanLockResource = "CarShow.TelegramScan";

    internal static async Task<int> AcquireScanLockAsync(SqlConnection connection, int waitMilliseconds, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DECLARE @code int;
            EXEC @code = sys.sp_getapplock @Resource = @resource, @LockMode = 'Exclusive',
                @LockOwner = 'Session', @LockTimeout = @wait;
            SELECT @code;
            """;
        command.Parameters.AddWithValue("@resource", ScanLockResource);
        command.Parameters.AddWithValue("@wait", waitMilliseconds);
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct));
    }

    // Caller owns the exclusive scan lock: no live worker can be modifying these jobs.
    // Never recover by age alone and never change Cars, histories, or archive snapshots.
    internal static async Task RecoverRunningJobsAsync(SqlConnection lockedConnection, CancellationToken ct)
    {
        await using var command = lockedConnection.CreateCommand();
        command.CommandText = """
            UPDATE dbo.TelegramScanJobs SET Status = N'Failed', FinishedAt = SYSDATETIMEOFFSET(),
                Error = N'Previous worker stopped without recording a final scan result.'
            WHERE Status = N'Running';
            """;
        await command.ExecuteNonQueryAsync(ct);
    }

    private const string RecoveryWarning = "The saved scan status is available, but automatic recovery could not be completed. No final result is confirmed.";

    private static bool IsStaleRunning(string status, DateTimeOffset startedAt) =>
        status == "Running" && startedAt <= DateTimeOffset.UtcNow.AddSeconds(-30);

    // First read the state. Only a genuinely old Running record needs the optional
    // recovery path. Never make an ordinary status/results GET depend on a write,
    // APPLOCK_TEST, DDL, or a second SQL connection for an already-terminal job.
    private async Task<(T? Snapshot, string? Warning)> ReadWithRecoveryAsync<T>(
        Func<CancellationToken, Task<T?>> read, Func<T, bool> needsRecovery, CancellationToken ct) where T : class
    {
        var snapshot = await read(ct);
        if (snapshot is null || !needsRecovery(snapshot)) return (snapshot, null);

        // Bound optional work independently of the primary read. A locked/live scan
        // is not a failure; the existing session lock still protects it.
        using var recovery = CancellationTokenSource.CreateLinkedTokenSource(ct);
        recovery.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await using var lockConnection = CreateLockConnection();
            await lockConnection.OpenAsync(recovery.Token);
            var code = await AcquireScanLockAsync(lockConnection, 0, recovery.Token);
            if (code == -1) return (snapshot, null); // Another session owns the scan lock.
            if (code < 0)
            {
                _logger?.LogWarning("Optional Telegram scan recovery lock returned {LockCode}.", code);
                return (snapshot, RecoveryWarning);
            }
            await RecoverRunningJobsAsync(lockConnection, recovery.Token);
            return (await read(recovery.Token), null);
        }
        catch (SqlException ex) when (!ct.IsCancellationRequested)
        {
            _logger?.LogWarning("Optional Telegram scan recovery failed (SQL error {SqlNumber}). Returning previously read status.", ex.Number);
            return (snapshot, RecoveryWarning);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && recovery.IsCancellationRequested)
        {
            _logger?.LogWarning("Optional Telegram scan recovery exceeded its deadline. Returning previously read status.");
            return (snapshot, RecoveryWarning);
        }
    }

    private sealed record StatusSnapshot(string Status, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt,
        int? TotalChannels, int? CompletedChannels, int? FailedChannels, int? MessagesProcessed,
        int? ParsedCars, int? ReferenceCount, int? SavedCars, string? ChannelErrors, string? Error);
    private sealed record ResultSnapshot(string Status, DateTimeOffset StartedAt, string? ResultsJson, string? Error, bool LegacySchema);

    private static int? ReadCount(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);
    private static string? ReadString(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private async Task<StatusSnapshot?> ReadStatusSnapshotAsync(CancellationToken ct)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT TOP (1) Status, StartedAt, FinishedAt, TotalChannels,
                CompletedChannels, FailedChannels, MessagesProcessed, ParsedCars,
                ReferenceCount, SavedCars, ChannelErrors, Error
            FROM dbo.TelegramScanJobs ORDER BY Id DESC;
            """;
        try
        {
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;
            return new StatusSnapshot(reader.GetString(0), reader.GetDateTimeOffset(1),
                reader.IsDBNull(2) ? null : reader.GetDateTimeOffset(2),
                ReadCount(reader, 3), ReadCount(reader, 4), ReadCount(reader, 5), ReadCount(reader, 6),
                ReadCount(reader, 7), ReadCount(reader, 8), ReadCount(reader, 9),
                ReadString(reader, 10), ReadString(reader, 11));
        }
        catch (SqlException ex) when (ex.Number == 208)
        {
            // No scan job table yet. Only the worker creates/upgrades it.
            // Do not swallow permission errors, connection errors or other SQL failures.
            return null;
        }
    }

    private async Task<ResultSnapshot?> ReadResultSnapshotAsync(CancellationToken ct)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(ct);
        // A pre-upgrade production DB may not have ResultsJson yet. The read-only
        // endpoint still exposes status, and the controller can use persisted references.
        await using var metadata = connection.CreateCommand();
        metadata.CommandText = "SELECT CASE WHEN COL_LENGTH(N'dbo.TelegramScanJobs', N'ResultsJson') IS NULL THEN 0 ELSE 1 END;";
        var hasReport = Convert.ToInt32(await metadata.ExecuteScalarAsync(ct)) == 1;
        await using var command = connection.CreateCommand();
        command.CommandText = hasReport
            ? "SELECT TOP (1) Status, StartedAt, ResultsJson, Error FROM dbo.TelegramScanJobs ORDER BY Id DESC;"
            : "SELECT TOP (1) Status, StartedAt, CAST(NULL AS nvarchar(max)), Error FROM dbo.TelegramScanJobs ORDER BY Id DESC;";
        try
        {
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;
            return new ResultSnapshot(reader.GetString(0), reader.GetDateTimeOffset(1),
                ReadString(reader, 2), ReadString(reader, 3), !hasReport);
        }
        catch (SqlException ex) when (ex.Number == 208) { return null; }
    }

    public async Task<object> ReadResultsAsync(CancellationToken ct)
    {
        var (snapshot, recoveryWarning) = await ReadWithRecoveryAsync(ReadResultSnapshotAsync,
            x => IsStaleRunning(x.Status, x.StartedAt), ct);
        if (snapshot is null) return new { status = "Pending", message = "No scan has been started." };
        JsonElement? results = null;
        string? reportWarning = snapshot.LegacySchema ? "The scan report column is not initialized; no stored report is available." : null;
        if (!string.IsNullOrWhiteSpace(snapshot.ResultsJson))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<JsonElement>(snapshot.ResultsJson);
                if (parsed.ValueKind == JsonValueKind.Object) results = parsed;
                else if (parsed.ValueKind != JsonValueKind.Null) reportWarning = "The stored scan report is not a JSON object.";
            }
            catch (JsonException)
            {
                reportWarning = "The stored scan report contains invalid JSON.";
                _logger?.LogWarning("Invalid persisted Telegram scan report JSON; returning saved status without the report.");
            }
        }
        return new { status = snapshot.Status, results, error = snapshot.Error ?? recoveryWarning ?? reportWarning,
            recoveryWarning, reportWarning };
    }

    public async Task<object> ReadAsync(CancellationToken ct)
    {
        var (snapshot, recoveryWarning) = await ReadWithRecoveryAsync(ReadStatusSnapshotAsync,
            x => IsStaleRunning(x.Status, x.StartedAt), ct);
        if (snapshot is null) return new { status = "Pending" };
        Dictionary<string, string>? channelErrors = null;
        string? dataWarning = null;
        if (!string.IsNullOrWhiteSpace(snapshot.ChannelErrors))
        {
            try { channelErrors = JsonSerializer.Deserialize<Dictionary<string, string>>(snapshot.ChannelErrors); }
            catch (JsonException)
            {
                dataWarning = "The stored channel error details contain invalid JSON.";
                _logger?.LogWarning("Invalid persisted Telegram channel error JSON; returning saved scan status without channel details.");
            }
        }
        return new
        {
            status = snapshot.Status,
            startedAt = snapshot.StartedAt,
            finishedAt = snapshot.FinishedAt,
            totalChannels = snapshot.TotalChannels,
            completedChannels = snapshot.CompletedChannels,
            failedChannels = snapshot.FailedChannels,
            messagesProcessed = snapshot.MessagesProcessed,
            parsedCars = snapshot.ParsedCars,
            referenceCount = snapshot.ReferenceCount,
            savedCars = snapshot.SavedCars,
            channelErrors,
            error = snapshot.Error ?? recoveryWarning ?? dataWarning,
            recoveryWarning,
            dataWarning
        };
    }
}

public sealed class TelegramScanBackgroundService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(5);
    private static readonly TimeSpan ScanTimeout = TimeSpan.FromMinutes(5);
    private readonly Channel<bool> _requests = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });
    private int _queuedOrRunning;
    private readonly bool _enableScheduled;
    private readonly IServiceScopeFactory _scopes;
    private readonly TelegramScanStatus _status;
    private readonly ILogger<TelegramScanBackgroundService> _logger;

    public TelegramScanBackgroundService(IServiceScopeFactory scopes, TelegramScanStatus status,
        ILogger<TelegramScanBackgroundService> logger, IConfiguration configuration)
    {
        _scopes = scopes;
        _status = status;
        _logger = logger;
        _enableScheduled = configuration.GetValue<bool>("TelegramScan:EnableBackgroundScan");
    }

    public bool TryQueueManualScan()
    {
        if (Interlocked.CompareExchange(ref _queuedOrRunning, 1, 0) != 0)
            return false;
        if (_requests.Writer.TryWrite(true))
            return true;
        Interlocked.Exchange(ref _queuedOrRunning, 0);
        return false;
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        _requests.Writer.TryComplete();
        return base.StopAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var schedule = _enableScheduled ? ScheduleAsync(stoppingToken) : Task.CompletedTask;

        try
        {
            await foreach (var request in _requests.Reader.ReadAllAsync(stoppingToken))
            {
                try { await RunOnceAsync(stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex) { _logger.LogError(ex, "Telegram scan failed."); }
                finally { Interlocked.Exchange(ref _queuedOrRunning, 0); }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { await schedule; }
    }

    private async Task ScheduleAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
                TryQueueManualScan();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    public async Task<TelegramScanOutcome> RunOnceAsync(CancellationToken ct)
    {
        await _status.EnsureSchemaAsync(ct);
        // Keep this dedicated SQL session open throughout the scan. SQL Server releases
        // the exclusive application lock when the connection closes, including on crashes.
        await using var lockConnection = _status.CreateLockConnection();
        await lockConnection.OpenAsync(ct);
        // A status read may briefly hold the lock while recovering an orphan; allow
        // that small operation to finish but never wait indefinitely for another scan.
        var code = await TelegramScanStatus.AcquireScanLockAsync(lockConnection, 1000, ct);
        if (code < 0)
        {
            _logger.LogInformation("Telegram scan skipped: another instance holds the lock ({Code}).", code);
            return new TelegramScanOutcome(409, new { Message = "Another Telegram scan is already running. Check GET /api/admin/telegram/status." });
        }

        long jobId = 0;
        TelegramScanOutcome? completedResult = null;
        try
        {
            await TelegramScanStatus.RecoverRunningJobsAsync(lockConnection, ct);
            jobId = await _status.StartAsync(lockConnection, ct);
            _logger.LogInformation("Telegram scan {JobId} started. Beginning archive comparison.", jobId);
            await using var scope = _scopes.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<TelegramScanService>();
            var result = await RunWithDeadlineAsync(service.ScanAsync, ScanTimeout, ct);
            completedResult = result;
            var finalStatus = result.StatusCode == 200 ? "Completed"
                : result.StatusCode == 207 ? "PartialSuccess" : "Failed";
            _logger.LogInformation("Telegram scan {JobId} comparison returned {Status}; {References} reference cars. Persisting final report.",
                jobId, finalStatus, result.ReferenceCount);
            await PersistTerminalAsync(jobId, finalStatus, result, null);
            _logger.LogInformation("Telegram scan {JobId}: {Status}, {SavedCars} reference cars saved.",
                jobId, finalStatus, result.SavedCars);
            return result;
        }
        catch (Exception ex)
        {
            // If scan data has already committed, do not overwrite a successful
            // result with a misleading failure merely because status persistence failed.
            if (jobId != 0 && completedResult is null)
            {
                try { await PersistTerminalAsync(jobId, "Failed", null, ex.Message); }
                catch (Exception updateError) { _logger.LogError(updateError, "Could not persist scan failure."); }
            }
            throw;
        }
    }

    internal static async Task<TelegramScanOutcome> RunWithDeadlineAsync(
        Func<CancellationToken, Task<TelegramScanOutcome>> operation, TimeSpan timeout, CancellationToken stoppingToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        deadline.CancelAfter(timeout);
        try
        {
            // Cooperative cancellation: await the operation and its rollback before
            // releasing the SQL scan lock. Never start overlapping work on timeout.
            return await operation(deadline.Token);
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested && !stoppingToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Telegram scan exceeded its {timeout.TotalSeconds:0}-second deadline.", ex);
        }
    }

    private async Task PersistTerminalAsync(long jobId, string state, TelegramScanOutcome? result, string? error)
    {
        // The operation may have timed out or the host may be stopping. Persist its
        // final state independently, allowing a bounded retry for transient failures.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await _status.UpdateAsync(jobId, state, 0, result, error, deadline.Token);
                return;
            }
            catch (Exception ex) when (attempt == 0)
            {
                _logger.LogWarning(ex, "Retrying terminal state {Status} for scan {JobId}.", state, jobId);
            }
            catch (Exception ex)
            {
                // Preserve the actual outcome, not a fictional orphan failure. This
                // also preserves the original comparison exception if it failed.
                _logger.LogError(ex, "Final report write failed for scan {JobId}; attempting terminal summary only.", jobId);
                var detail = ex is SqlException sql ? $" (SQL {sql.Number})" : "";
                var warning = $"Detailed scan report could not be saved{detail}. Only the recorded summary and previously persisted approved references are available.";
                using var summaryDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await _status.UpdateTerminalSummaryAsync(jobId, state, result,
                    string.IsNullOrWhiteSpace(error) ? warning : $"{error} {warning}", summaryDeadline.Token);
                return;
            }
        }
    }
}
