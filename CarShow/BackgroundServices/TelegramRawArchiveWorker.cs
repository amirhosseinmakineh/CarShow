using System.Data;
using CarShow.Infrastracture.Context;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Threading.Channels;
using System.Globalization;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;

namespace CarShow.BackgroundServices;

// Independent snapshot collector. Reuses text normalization without invoking the price scan.
public sealed class TelegramRawArchiveWorker : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(5);
    private readonly bool _enableScheduled;
    private static readonly string[] Channels = new[]
    {
        "autopalermo",
        "davoodkelasii",
        "tajcarsefr",
        "autozamanzade",
        "miladforoud",
        "autoland41",
        "haminkhodroo",
        "adib_khodro_qom",
        "gallery20moradi",
        "car_sales_gandomi",
        "autosolhi",
        "behzadsaberi_oxinkhodro",
        "auto_ap",
        "avatttgalry",
        "tehrankhodro97",
        "mohamadrezamansoor",
        "payamkhodrooo",
        "auto_teymouri",
        "hahabbesharaty",
        "autoesmieh",
        "omidabbasicarsale",
        "otoeiliya",
        "autogalerymhmood",
        "kharid0forosh0mashin",
        "eshraghicar",
        "irankodroohadiali",
        "namayeshgahdarantehran21",
        "hashemi_car2",
        "bazarkhodroh",
        "modern_khodrooooo",
        "thehhrankhodrow",
        "autoplack",
        "automarkethamidnasiri",
        "goroohmashin",
        "khodro_mashin_tehran_divar_bama",
        "otosefr_farzadakbari",
        "rafieicar",
        "hhirsa",
        "wolfkhodro",
        "sefidgarali",
        "aradkhodro96",
        "payamrahnama",
        "uotobehroz",
        "autoluxy",
        "otoadelkhani",
        "autogorgangolbini",
        "ehsaaant",
        "autoramin9787",
        "automeysamsaghi",
        "auto_dayy",
        "shakiba_iran_16",
        "hoseinbabaieqom",
        "auto_royal_meshkin",
        "auto_najafiqom",
        "mehrdadloghmanii",
        "alavicarexhibition",
        "mamatir_khodro_hosseini",
        "grohcobrotehran",
        "khazarrkhodro",
        "auto_1abdolmaleki1",
        "autopasdaran",
        "hakimghailarrr",
        "auto_yektaa",
        "jamshidsamadiiii",
        "auto_jahan",
        "ilam98khodro",
        "autosardarr",
        "khodro_nasri",
        "autovalayati",
        "outorashidiyan",
        "sahracar",
        "arasmehri",
        "parsiankhodroqolizade",
        "kiu2016",
        "arsinkhodro",
        "bakshabadi",
        "automojtaba66",
        "autoeightasgarinia",
        "keyvancar",
        "pejman2616",
        "auto_tabrizi",
        "hesamfatemikaraj",
        "autofezolahi",
        "irankhodromonirikashan",
    };
    private static readonly HttpClient Client = CreateClient();
    private readonly IConfiguration _config;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<TelegramRawArchiveWorker> _logger;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly SemaphoreSlim _schemaLock = new(1, 1);
    private volatile bool _archiveTableReady;
    private readonly Channel<bool> _requests = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
        SingleWriter = false
    });
    private int _pendingOrRunning;
    private volatile string _status = "Idle";
    private DateTimeOffset? _lastStartedAt;
    private DateTimeOffset? _lastFinishedAt;
    private string? _lastError;
    private volatile int _successfulChannels;
    private volatile int _failedChannels;
    private volatile int _receivedMessages;
    private volatile int _savedMessages;
    private Dictionary<string, string> _channelErrors = new();
    private object? _archiveAudit;
    private static string DuplicateKey(string text) => Regex.Replace(
        text.Normalize(System.Text.NormalizationForm.FormKC).Replace('ي', 'ی').Replace('ك', 'ک').Replace('\u200c', ' '),
        @"\s+", " ").Trim();
    private readonly object _diagnosticsLock = new();
    public object Status
    {
        get
        {
            lock (_diagnosticsLock)
                return new { status = _status, lastStartedAt = _lastStartedAt,
                    lastFinishedAt = _lastFinishedAt, lastError = _lastError,
                    successfulChannels = _successfulChannels, failedChannels = _failedChannels,
                    receivedMessages = _receivedMessages, savedMessages = _savedMessages,
                    channelErrors = _channelErrors.ToDictionary(x => x.Key, x => x.Value), archiveAudit = _archiveAudit };
        }
    }
    public bool TryQueueManualRefresh()
    {
        if (Interlocked.CompareExchange(ref _pendingOrRunning, 1, 0) != 0) return false;
        _status = "Queued";
        if (_requests.Writer.TryWrite(true)) return true;
        Interlocked.Exchange(ref _pendingOrRunning, 0);
        _status = "Idle";
        return false;
    }
    public TelegramRawArchiveWorker(IConfiguration config, ILogger<TelegramRawArchiveWorker> logger, IServiceScopeFactory scopeFactory)
    {
        _config = config;
        _logger = logger;
        _scopeFactory = scopeFactory;
        _enableScheduled = config.GetValue("TelegramArchive:EnableBackgroundArchive", true);
    }
    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; CarShowRawArchive/1.0)");
        return client;
    }
    private SqlConnection OpenConnection() => new(_config.GetConnectionString("CarShow")
        ?? throw new InvalidOperationException("CarShow connection string missing."));

    // Dedicated archive table: never mutate the legacy TelegramRawMessages table.
    public async Task EnsureArchiveTableAsync(CancellationToken ct)
    {
        if (_archiveTableReady) return;
        await _schemaLock.WaitAsync(ct);
        try
        {
        if (_archiveTableReady) return;
        await using var connection = OpenConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 30;
        command.CommandText = """
            IF OBJECT_ID(N'dbo.TelegramRawArchiveSnapshots', N'U') IS NULL
            BEGIN
                CREATE TABLE dbo.TelegramRawArchiveSnapshots (
                    Id bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
                    TelegramMessageId bigint NOT NULL,
                    ChannelId bigint NULL,
                    ChannelName nvarchar(256) NULL,
                    ChannelUsername nvarchar(128) NOT NULL,
                    SenderName nvarchar(256) NULL,
                    [Text] nvarchar(max) NOT NULL,
                    MessageUrl nvarchar(512) NOT NULL,
                    PublishedAt datetimeoffset NOT NULL,
                    CollectedAt datetimeoffset NOT NULL,
                    Metadata nvarchar(max) NULL
                );
            END;
            """;
        await command.ExecuteNonQueryAsync(ct);
        _archiveTableReady = true;
        }
        finally { _schemaLock.Release(); }
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        _requests.Writer.TryComplete();
        return base.StopAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var scheduleCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var schedule = _enableScheduled ? ScheduleAsync(scheduleCancellation.Token) : Task.CompletedTask;
        try
        {
            // Schema changes belong to EF migrations/deployment, never request or worker startup.
            // Manual and scheduled requests share the same queue; no initial scan at startup.
            await foreach (var _ in _requests.Reader.ReadAllAsync(stoppingToken))
            {
                _status = "Running";
                _lastStartedAt = DateTimeOffset.UtcNow;
                _lastError = null;
                _successfulChannels = 0;
                _failedChannels = 0;
                _receivedMessages = 0;
                _savedMessages = 0;
                lock (_diagnosticsLock) { _channelErrors = new(); _archiveAudit = null; }
                try
                {
                    await RefreshAsync(stoppingToken);
                    _status = _failedChannels > 0 ? "CompletedWithWarnings" : "Completed";
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    _status = "Cancelled";
                    _lastError = "Server is shutting down.";
                    throw;
                }
                catch (Exception ex)
                {
                    _lastError = ex.Message;
                    _status = "Failed";
                    _logger.LogError(ex, "Telegram raw archive refresh failed.");
                }
                finally
                {
                    _lastFinishedAt = DateTimeOffset.UtcNow;
                    Interlocked.Exchange(ref _pendingOrRunning, 0);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _status = "Failed";
            _lastError = ex.Message;
            _logger.LogError(ex, "Telegram raw archive worker could not start.");
        }
        finally
        {
            scheduleCancellation.Cancel();
            await schedule;
        }
    }

    private async Task ScheduleAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
                TryQueueManualRefresh();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private sealed record RawPost(long MessageId, string Username, string? ChannelName,
        string? SenderName, string Text, DateTimeOffset PublishedAt)
    {
        public string Url => "https://t.me/" + Username + "/" + MessageId;
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        if (!await _refreshLock.WaitAsync(0, ct)) return;
        try
        {
            var windowEnd = DateTimeOffset.UtcNow;
            var cutoff = windowEnd.AddHours(-24);
            var posts = new List<RawPost>();
            var successfulChannels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var channelErrors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var channelPostCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var channelLatestPosts = new Dictionary<string, DateTimeOffset?>(StringComparer.OrdinalIgnoreCase);
            using var semaphore = new SemaphoreSlim(3);
            var tasks = Channels.Select(async username =>
            {
                await semaphore.WaitAsync(ct);
                try
                {
                    var result = await FetchChannelAsync(username, cutoff, windowEnd, ct);
                    lock (posts)
                    {
                        posts.AddRange(result);
                        successfulChannels.Add(username);
                        channelPostCounts[username] = result.Count;
                        channelLatestPosts[username] = result.Count == 0 ? null : result.Max(p => p.PublishedAt);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    lock (posts) channelErrors[username] = ex.GetType().Name + ": " + ex.Message;
                    _logger.LogWarning(ex, "Raw Telegram fetch failed for {Channel}", username);
                }
                finally { semaphore.Release(); }
            });
            await Task.WhenAll(tasks);
            _successfulChannels = successfulChannels.Count;
            _failedChannels = channelErrors.Count;
            _receivedMessages = posts.Count;
            lock (_diagnosticsLock) _channelErrors = channelErrors;
            if (successfulChannels.Count == 0)
                throw new InvalidOperationException("All Telegram channels failed. See channelErrors in archive status.");
            if (posts.Count == 0)
                throw new InvalidOperationException("Telegram channels responded but no posts were found in the last 24 hours. Existing snapshot was preserved.");

            await EnsureArchiveTableAsync(ct);
            await using var connection = OpenConnection();
            await connection.OpenAsync(ct);
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct);
            // Stage the full successful snapshot before deleting any existing rows.
            await using (var create = connection.CreateCommand())
            {
                create.Transaction = transaction;
                create.CommandText = """
                    CREATE TABLE #Incoming (
                        TelegramMessageId bigint NOT NULL, ChannelUsername nvarchar(128) NOT NULL,
                        ChannelName nvarchar(256) NULL, SenderName nvarchar(256) NULL,
                        [Text] nvarchar(max) NOT NULL, MessageUrl nvarchar(512) NOT NULL,
                        PublishedAt datetimeoffset NOT NULL, CollectedAt datetimeoffset NOT NULL, Metadata nvarchar(max) NOT NULL
                    );
                    """;
                await create.ExecuteNonQueryAsync(ct);
            }
            var now = DateTimeOffset.UtcNow;
            var batch = new DataTable();
            batch.Columns.Add("TelegramMessageId", typeof(long));
            batch.Columns.Add("ChannelUsername", typeof(string));
            batch.Columns.Add("ChannelName", typeof(string));
            batch.Columns.Add("SenderName", typeof(string));
            batch.Columns.Add("Text", typeof(string));
            batch.Columns.Add("MessageUrl", typeof(string));
            batch.Columns.Add("PublishedAt", typeof(DateTimeOffset));
            batch.Columns.Add("CollectedAt", typeof(DateTimeOffset));
            batch.Columns.Add("Metadata", typeof(string));
            var uniquePosts = posts.DistinctBy(p => (p.Username, p.MessageId)).ToList();
            var duplicateGroups = uniquePosts.Where(p => !string.IsNullOrWhiteSpace(p.Text))
                .GroupBy(p => DuplicateKey(p.Text), StringComparer.Ordinal)
                .Where(g => g.Select(p => p.Username).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
                .Select(g => new { count = g.Count(), messages = g.Select(p => p.Url).ToArray() }).ToArray();
            var multiVehicleMessages = 0;
            var extractedVehicles = 0;
            var unparsedMessages = 0;
            using var catalogScope = _scopeFactory.CreateScope();
            var catalogDb = catalogScope.ServiceProvider.GetRequiredService<CarShowContext>();
            var catalogModels = await catalogDb.Catalog.AsNoTracking().Where(x => !x.IsDelete)
                .Select(x => new { x.CarName, x.TrimName }).Distinct().ToListAsync(ct);
            var activeModels = catalogModels.Where(x => !string.IsNullOrWhiteSpace(x.CarName)).Select(x => (Model: x.CarName, Trim: x.TrimName ?? "")).ToArray();
            foreach (var post in uniquePosts)
            {
                var payload = ParserService.ExtractArchiveWithCatalog(post.Text, activeModels);
                var accepted = payload.Vehicles.Count > 0;
                extractedVehicles += payload.Vehicles.Count;
                if (payload.Vehicles.Count > 1) multiVehicleMessages++;
                if (!accepted) unparsedMessages++;
                batch.Rows.Add(post.MessageId, post.Username,
                    (object?)post.ChannelName ?? DBNull.Value,
                    (object?)post.SenderName ?? DBNull.Value,
                    accepted ? ParserService.FormatArchive(payload) : post.Text, post.Url, post.PublishedAt, now,
                    accepted ? System.Text.Json.JsonSerializer.Serialize(payload)
                        : System.Text.Json.JsonSerializer.Serialize(new { Version = 0, OriginalText = post.Text, Vehicles = Array.Empty<object>() }));
            }
            using (var bulk = new SqlBulkCopy(connection, SqlBulkCopyOptions.Default, transaction)
            {
                DestinationTableName = "#Incoming", BatchSize = 1000, BulkCopyTimeout = 120
            })
            {
                foreach (DataColumn column in batch.Columns)
                    bulk.ColumnMappings.Add(column.ColumnName, column.ColumnName);
                await bulk.WriteToServerAsync(batch, ct);
            }
            await using (var swap = connection.CreateCommand())
            {
                swap.Transaction = transaction;
                swap.CommandText = """
                    DELETE FROM dbo.TelegramRawArchiveSnapshots
                    WHERE ChannelUsername IN (SELECT ChannelUsername FROM #Incoming)
                       OR ChannelUsername IN (SELECT value FROM STRING_SPLIT(@successful, ','));
                    INSERT INTO dbo.TelegramRawArchiveSnapshots
                        (TelegramMessageId,ChannelUsername,ChannelName,SenderName,[Text],MessageUrl,PublishedAt,CollectedAt,Metadata)
                    SELECT TelegramMessageId,ChannelUsername,ChannelName,SenderName,[Text],MessageUrl,PublishedAt,CollectedAt,Metadata FROM #Incoming;
                    DELETE FROM dbo.TelegramRawArchiveSnapshots WHERE PublishedAt < @cutoff;
                    """;
                swap.CommandTimeout = 120;
                swap.Parameters.AddWithValue("@successful", string.Join(",", successfulChannels));
                swap.Parameters.AddWithValue("@cutoff", cutoff);
                await swap.ExecuteNonQueryAsync(ct);
            }
            await transaction.CommitAsync(ct);
            _savedMessages = batch.Rows.Count;
            lock (_diagnosticsLock)
                _archiveAudit = new {
                    windowStart = cutoff, windowEnd, configuredChannels = Channels.Length,
                    successfulChannels = successfulChannels.OrderBy(x => x).ToArray(),
                    failedChannels = channelErrors.Keys.OrderBy(x => x).ToArray(),
                    failedChannelReasons = channelErrors.OrderBy(x => x.Key)
                        .Select(x => new { channel = x.Key, error = x.Value }).ToArray(),
                    channelCoverage = channelPostCounts.OrderBy(x => x.Key)
                        .Select(x => new { channel = x.Key, messagesInWindow = x.Value,
                            latestMessageAt = channelLatestPosts[x.Key] }).ToArray(),
                    channelsWithoutRecentPosts = channelPostCounts.Where(x => x.Value == 0)
                        .Select(x => x.Key).OrderBy(x => x).ToArray(),
                    receivedMessages = posts.Count, storedMessages = batch.Rows.Count,
                    duplicateMessageIds = posts.Count - uniquePosts.Count,
                    crossChannelDuplicateGroups = duplicateGroups.Length,
                    crossChannelDuplicateMessages = duplicateGroups.Sum(g => g.count),
                    duplicateExamples = duplicateGroups.Take(20).ToArray(),
                    multiVehicleMessages, extractedVehicles, unparsedMessages,
                    parsedMessages = batch.Rows.Count - unparsedMessages,
                    originalTextLocation = "Metadata.OriginalText"
                };
            _logger.LogInformation("Telegram raw snapshot refreshed: {Count} messages from {Channels} channels.", posts.Count, successfulChannels.Count);
        }
        finally { _refreshLock.Release(); }
    }

    private static async Task<List<RawPost>> FetchChannelAsync(string username, DateTimeOffset cutoff, DateTimeOffset windowEnd, CancellationToken ct)
    {
        var result = new Dictionary<long, RawPost>();
        long? before = null;
        for (var page = 0; page < 100; page++)
        {
            var url = "https://t.me/s/" + username + (before.HasValue ? "?before=" + before.Value : "");
            using var response = await Client.GetAsync(url, ct);
            response.EnsureSuccessStatusCode();
            var html = await response.Content.ReadAsStringAsync(ct);
            var document = new HtmlDocument();
            document.LoadHtml(html);
            var nodes = document.DocumentNode.SelectNodes("//*[@data-post]");
            if (nodes == null || nodes.Count == 0) throw new InvalidOperationException("No public Telegram posts found; coverage cannot be verified.");
            long? oldest = null;
            var foundOld = false;
            foreach (var node in nodes)
            {
                var postId = node.GetAttributeValue("data-post", "");
                var split = postId.LastIndexOf('/');
                if (split <= 0 || !postId[..split].Equals(username, StringComparison.OrdinalIgnoreCase)
                    || !long.TryParse(postId[(split+1)..], out var id) || id <= 0) continue;
                if (before.HasValue && id >= before.Value) continue;
                oldest = Math.Min(oldest ?? id, id);
                var dateString = node.SelectSingleNode(".//time[@datetime]")?.GetAttributeValue("datetime", "");
                if (!DateTimeOffset.TryParse(dateString, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var published))
                    throw new InvalidOperationException($"Missing or invalid timestamp for post {id}; channel snapshot preserved.");
                if (published < cutoff) { foundOld = true; continue; }
                if (published > windowEnd) continue;
                var textNode = node.SelectSingleNode(".//*[contains(concat(' ',normalize-space(@class),' '),' tgme_widget_message_text ')]");
                // Clone before replacing BR elements to avoid mutating other nodes.
                var clone = textNode?.CloneNode(true);
                if (clone != null)
                    foreach (var br in clone.Descendants("br").ToList())
                        br.ParentNode?.ReplaceChild(document.CreateTextNode("\n"), br);
                var text = clone == null ? "" : HtmlEntity.DeEntitize(clone.InnerText).Trim();
                var title = node.SelectSingleNode(".//*[contains(concat(' ',normalize-space(@class),' '),' tgme_widget_message_author ')]")?.InnerText.Trim();
                result[id] = new RawPost(id, username, HtmlEntity.DeEntitize(title ?? username), null, text, published);
            }
            if (foundOld) return result.Values.ToList();
            if (!oldest.HasValue || (before.HasValue && oldest.Value >= before.Value))
                throw new InvalidOperationException("Pagination stalled before reaching the 24-hour boundary; channel snapshot preserved.");
            before = oldest;
            await Task.Delay(300, ct);
        }
        throw new InvalidOperationException("Pagination limit reached before the 24-hour boundary; channel snapshot preserved.");
    }
}

[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/admin/telegram/messages")]
public sealed class TelegramRawMessagesController : ControllerBase
{
    private readonly IConfiguration _config;
    private readonly TelegramRawArchiveWorker _worker;
    public TelegramRawMessagesController(IConfiguration config, TelegramRawArchiveWorker worker)
    { _config = config; _worker = worker; }
    [HttpPost("refresh")]
    public IActionResult Refresh()
    {
        if (!_worker.TryQueueManualRefresh()) return Accepted(new { status = "AlreadyQueuedOrRunning", message = "Refresh already queued or running." });
        return Accepted(new { status = "Queued" });
    }
    [HttpGet("status")]
    public IActionResult GetStatus() => Ok(_worker.Status);

    [HttpGet("export")]
    public async Task<IActionResult> Export(CancellationToken cancellationToken, [FromQuery] long afterId = 0, [FromQuery] long? snapshotId = null, [FromQuery] int pageSize = 50)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        try
        {
            await using var connection = new SqlConnection(_config.GetConnectionString("CarShow"));
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 15;
            command.CommandText = """
                SELECT TOP (@take) TelegramMessageId, ChannelUsername, ChannelName, [Text], MessageUrl, PublishedAt, CollectedAt, Metadata, Id, ChannelId, SenderName
                FROM dbo.TelegramRawArchiveSnapshots WHERE Id > @after AND Id <= @snapshot ORDER BY Id;
                """;
            pageSize = Math.Clamp(pageSize, 1, 100);
            if (!snapshotId.HasValue)
            {
                await using var boundary = connection.CreateCommand();
                boundary.CommandTimeout = 15;
                boundary.CommandText = "SELECT COALESCE(MAX(Id), CONVERT(bigint, 0)) FROM dbo.TelegramRawArchiveSnapshots;";
                snapshotId = Convert.ToInt64(await boundary.ExecuteScalarAsync(ct));
            }
            command.Parameters.Add("@take", SqlDbType.Int).Value = pageSize;
            command.Parameters.Add("@after", SqlDbType.BigInt).Value = afterId;
            command.Parameters.Add("@snapshot", SqlDbType.BigInt).Value = snapshotId.Value;
            var lastId = afterId;
            using var buffer = new MemoryStream();
            using var writer = new System.Text.Json.Utf8JsonWriter(buffer,
                new System.Text.Json.JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            writer.WriteStartObject();
            writer.WriteString("exportedAt", DateTimeOffset.UtcNow);
            writer.WriteStartArray("items");
            var count = 0;
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                ct.ThrowIfCancellationRequested();
                var rawMetadata = reader.IsDBNull(7) ? null : reader.GetString(7);
                System.Text.Json.Nodes.JsonObject? metadata = null;
                try
                {
                    if (rawMetadata != null)
                        metadata = System.Text.Json.Nodes.JsonNode.Parse(rawMetadata) as System.Text.Json.Nodes.JsonObject;
                }
                catch (System.Text.Json.JsonException) { }
                var accepted = metadata?["Version"] is System.Text.Json.Nodes.JsonValue version
                    && version.TryGetValue<int>(out var value) && value == 2;
                System.Text.Json.JsonSerializer.Serialize(writer, new {
                    id = reader.GetInt64(8), channelId = reader.IsDBNull(9) ? null : Convert.ToString(reader.GetValue(9), CultureInfo.InvariantCulture), senderName = reader.IsDBNull(10) ? null : reader.GetString(10),
                    telegramMessageId = reader.GetInt64(0), channelUsername = reader.GetString(1),
                    channelName = reader.IsDBNull(2) ? null : reader.GetString(2),
                    text = reader.GetString(3), messageUrl = reader.GetString(4),
                    publishedAt = reader.GetDateTimeOffset(5), collectedAt = reader.GetDateTimeOffset(6),
                    accepted, metadata, invalidMetadata = metadata == null ? rawMetadata : null
                });
                lastId = reader.GetInt64(8);
                count++;
            }
            writer.WriteEndArray();
            writer.WriteNumber("snapshotId", snapshotId.Value);
            writer.WriteNumber("nextAfterId", lastId);
            writer.WriteBoolean("hasMore", count == pageSize && lastId < snapshotId.Value);
            writer.WriteNumber("totalCount", count);
            writer.WriteEndObject();
            writer.Flush();
            return Content(System.Text.Encoding.UTF8.GetString(buffer.ToArray()), "application/json; charset=utf-8");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return StatusCode(504, new { message = "Archive export timed out." });
        }
        catch (SqlException ex) when (ex.Number == -2)
        {
            return StatusCode(504, new { message = "Archive database query timed out." });
        }
    }

    [HttpGet("channels")]
    public async Task<IActionResult> GetChannels(CancellationToken cancellationToken)
    {
        // Read-only endpoint: archive table is created by migration or manual collection.
        await using var connection = new SqlConnection(_config.GetConnectionString("CarShow"));
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 30;
        command.CommandText = """
            SELECT ChannelUsername, MAX(ChannelName) AS ChannelName, COUNT_BIG(*) AS MessageCount
            FROM dbo.TelegramRawArchiveSnapshots
            WHERE ISJSON(Metadata) = 1 AND JSON_VALUE(CASE WHEN ISJSON(Metadata) = 1 THEN Metadata ELSE N'{}' END, '$.Version') = '2'
            GROUP BY ChannelUsername
            ORDER BY ChannelUsername;
            """;
        var channels = new List<object>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            channels.Add(new {
                channelUsername = reader.GetString(0),
                channelName = reader.IsDBNull(1) ? null : reader.GetString(1),
                messageCount = reader.GetInt64(2)
            });
        return Ok(channels);
    }

    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] int page = 1, [FromQuery] int pageSize = 25,
        [FromQuery] string? search = null, [FromQuery] string? channel = null,
        [FromQuery] string? channelUsername = null,
        [FromQuery] DateTimeOffset? fromDate = null, [FromQuery] DateTimeOffset? toDate = null,
        CancellationToken cancellationToken = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        // Read-only endpoint: archive table is created by migration or manual collection.
        await using var connection = new SqlConnection(_config.GetConnectionString("CarShow"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        await connection.OpenAsync(ct);
        var sql = """
            FROM dbo.TelegramRawArchiveSnapshots
            WHERE ISJSON(Metadata) = 1 AND JSON_VALUE(CASE WHEN ISJSON(Metadata) = 1 THEN Metadata ELSE N'{}' END, '$.Version') = '2'
              AND (@search IS NULL OR [Text] LIKE N'%' + @search + N'%' OR CONVERT(nvarchar(30),TelegramMessageId) LIKE N'%' + @search + N'%')
              AND (@channel IS NULL OR ChannelUsername LIKE N'%' + @channel + N'%' OR ChannelName LIKE N'%' + @channel + N'%')
              AND (@channelUsername IS NULL OR ChannelUsername = @channelUsername)
              AND (@fromDate IS NULL OR PublishedAt >= @fromDate)
              AND (@toDate IS NULL OR PublishedAt < DATEADD(day,1,@toDate))
            """;
        await using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = 15;
        cmd.CommandText = "SELECT COUNT_BIG(*) " + sql + "; SELECT Id,TelegramMessageId,ChannelId,ChannelName,ChannelUsername,SenderName,[Text],MessageUrl,PublishedAt,CollectedAt,Metadata " + sql
            + " ORDER BY PublishedAt DESC, Id DESC OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;";
        cmd.Parameters.Add("@search", SqlDbType.NVarChar, 500).Value = string.IsNullOrWhiteSpace(search) ? DBNull.Value : search.Trim();
        cmd.Parameters.Add("@channel", SqlDbType.NVarChar, 128).Value = string.IsNullOrWhiteSpace(channel) ? DBNull.Value : channel.Trim();
        cmd.Parameters.Add("@channelUsername", SqlDbType.NVarChar, 128).Value = string.IsNullOrWhiteSpace(channelUsername) ? DBNull.Value : channelUsername.Trim();
        cmd.Parameters.Add("@fromDate", SqlDbType.DateTimeOffset).Value = (object?)fromDate ?? DBNull.Value;
        cmd.Parameters.Add("@toDate", SqlDbType.DateTimeOffset).Value = (object?)toDate ?? DBNull.Value;
        cmd.Parameters.AddWithValue("@skip", (page - 1L) * pageSize);
        cmd.Parameters.AddWithValue("@take", pageSize);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        var count = reader.GetInt64(0);
        await reader.NextResultAsync(ct);
        var items = new List<object>();
        while (await reader.ReadAsync(ct))
            items.Add(new {
                id = Convert.ToInt64(reader.GetValue(0)), telegramMessageId = Convert.ToInt64(reader.GetValue(1)),
                channelId = reader.IsDBNull(2) ? null : Convert.ToString(reader.GetValue(2), CultureInfo.InvariantCulture),
                channelName = reader.IsDBNull(3) ? null : reader.GetString(3),
                channelUsername = reader.GetString(4),
                senderName = reader.IsDBNull(5) ? null : reader.GetString(5),
                text = reader.GetString(6), messageUrl = reader.GetString(7),
                publishedAt = reader.GetDateTimeOffset(8), collectedAt = reader.GetDateTimeOffset(9),
                metadata = reader.IsDBNull(10) ? null : System.Text.Json.JsonSerializer.Deserialize<object>(reader.GetString(10))
            });
        return Ok(new { items, totalCount = count, page, pageSize });
    }
}
