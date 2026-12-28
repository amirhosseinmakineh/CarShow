using System.Threading.Channels;
using Microsoft.Data.SqlClient;
using System.Data;
using System.Text.Json;

namespace CarShow.BackgroundServices;

public sealed class TelegramScanStatus
{
    private readonly string _connectionString;
    public TelegramScanStatus(IConfiguration config)
    {
        _connectionString = config.GetConnectionString("CarShow")
            ?? throw new InvalidOperationException("CarShow connection string missing.");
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

    public async Task UpdateAsync(long id, string status, int completed, TelegramScanOutcome? result,
        string? error, CancellationToken ct)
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
                Error = @error,
                ResultsJson = @results
            WHERE Id = @id;
            """;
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

    private async Task RecoverOrphanedOnReadAsync(SqlConnection readConnection, CancellationToken ct)
    {
        // Avoid competing with a worker during ordinary polling. The short age guard
        // is not a timeout: an older active worker is protected by its session lock.
        await using var probe = readConnection.CreateCommand();
        probe.CommandText = """
            SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.TelegramScanJobs WHERE Status = N'Running'
                    AND StartedAt <= DATEADD(second, -30, SYSDATETIMEOFFSET()))
                AND APPLOCK_TEST(N'public', @resource, N'Exclusive', N'Session') = 1 THEN 1 ELSE 0 END;
            """;
        probe.Parameters.AddWithValue("@resource", ScanLockResource);
        if (Convert.ToInt32(await probe.ExecuteScalarAsync(ct)) != 1) return;

        // APPLOCK_TEST is only a cheap probe; acquire the actual lock before recovery.
        await using var lockConnection = CreateLockConnection();
        await lockConnection.OpenAsync(ct);
        if (await AcquireScanLockAsync(lockConnection, 0, ct) >= 0)
            await RecoverRunningJobsAsync(lockConnection, ct);
    }

    public async Task<object> ReadResultsAsync(CancellationToken ct)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(ct);
        await RecoverOrphanedOnReadAsync(connection, ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT TOP (1) Status, ResultsJson, Error FROM dbo.TelegramScanJobs ORDER BY Id DESC";
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return new { status = "Pending", message = "No scan has been started." };
        var status = reader.GetString(0);
        JsonElement? results = reader.IsDBNull(1) ? null : JsonSerializer.Deserialize<JsonElement>(reader.GetString(1));
        var error = reader.IsDBNull(2) ? null : reader.GetString(2);
        return new { status, results, error };
    }

    public async Task<object> ReadAsync(CancellationToken ct)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(ct);
        await RecoverOrphanedOnReadAsync(connection, ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT TOP (1) Status, StartedAt, FinishedAt, TotalChannels,
                CompletedChannels, FailedChannels, MessagesProcessed, ParsedCars,
                ReferenceCount, SavedCars, ChannelErrors, Error
            FROM dbo.TelegramScanJobs ORDER BY Id DESC;
            """;
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return new { status = "Pending" };
        return new
        {
            status = reader.GetString(0),
            startedAt = reader.GetDateTimeOffset(1),
            finishedAt = reader.IsDBNull(2) ? (DateTimeOffset?)null : reader.GetDateTimeOffset(2),
            totalChannels = reader.GetInt32(3),
            completedChannels = reader.GetInt32(4),
            failedChannels = reader.GetInt32(5),
            messagesProcessed = reader.GetInt32(6),
            parsedCars = reader.GetInt32(7),
            referenceCount = reader.GetInt32(8),
            savedCars = reader.GetInt32(9),
            channelErrors = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(10)),
            error = reader.IsDBNull(11) ? null : reader.GetString(11)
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
            await using var scope = _scopes.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<TelegramScanService>();
            var result = await RunWithDeadlineAsync(service.ScanAsync, ScanTimeout, ct);
            completedResult = result;
            var finalStatus = result.StatusCode == 200 ? "Completed"
                : result.StatusCode == 207 ? "PartialSuccess" : "Failed";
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
        for (var attempt = 0; ; attempt++)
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
        }
    }
}
