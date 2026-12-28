using System.Data;
using System.IO.Compression;
using System.Text.Json;
using CarShow.BackgroundServices;
using CarShow.Infrastracture.Context;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Mvc;
using CarShow.Controllers;

internal static class ReplayArchiveChecks
{
    internal static async Task RunAsync(SqlConnection connection, DbContextOptions<CarShowContext> options,
        string connectionString, Action<bool, string> check, CancellationToken ct)
    {
        // The bundled archive is a privacy-minimized replay of all exported records.
        // For exact private raw-message replay, supply a local export via this environment variable.
        var rawPath = Environment.GetEnvironmentVariable("CARSHOW_REPLAY_ARCHIVE");
        using var document = string.IsNullOrWhiteSpace(rawPath)
            ? await ReadFixtureAsync(ct)
            : JsonDocument.Parse(await File.ReadAllTextAsync(rawPath, ct));
        var root = document.RootElement;
        var source = string.IsNullOrWhiteSpace(rawPath)
            ? root.GetProperty("rows").EnumerateArray().ToArray()
            : root.GetProperty("items").EnumerateArray().ToArray();
        var now = DateTimeOffset.UtcNow.AddSeconds(-1);
        var latest = string.IsNullOrWhiteSpace(rawPath) ? now :
            source.Max(x => x.GetProperty("publishedAt").GetDateTimeOffset());
        using var table = new DataTable();
        table.Columns.Add("ChannelUsername", typeof(string));
        table.Columns.Add("TelegramMessageId", typeof(long));
        table.Columns.Add("PublishedAt", typeof(DateTimeOffset));
        table.Columns.Add("CollectedAt", typeof(DateTimeOffset));
        table.Columns.Add("Metadata", typeof(string));
        var vehicles = 0;
        foreach (var row in source)
        {
            var metadata = row.GetProperty("metadata");
            var channel = string.IsNullOrWhiteSpace(rawPath) ? row.GetProperty("channel").GetString() :
                row.GetProperty("channelUsername").GetString();
            var id = string.IsNullOrWhiteSpace(rawPath) ? row.GetProperty("id").GetInt64() :
                row.GetProperty("telegramMessageId").GetInt64();
            var age = string.IsNullOrWhiteSpace(rawPath) ? TimeSpan.FromSeconds(row.GetProperty("ageSeconds").GetInt32()) :
                latest - row.GetProperty("publishedAt").GetDateTimeOffset();
            if (metadata.ValueKind == JsonValueKind.Object && metadata.TryGetProperty("Version", out var version) &&
                version.GetInt32() == 2 && metadata.TryGetProperty("Vehicles", out var candidates))
                vehicles += candidates.GetArrayLength();
            table.Rows.Add(channel ?? "", id, now - age, now, metadata.GetRawText());
        }

        await using (var delete = connection.CreateCommand())
        {
            delete.CommandText = "DELETE dbo.TelegramRawArchiveSnapshots;";
            await delete.ExecuteNonQueryAsync(ct);
        }
        using (var bulk = new SqlBulkCopy(connection))
        {
            bulk.DestinationTableName = "dbo.TelegramRawArchiveSnapshots";
            foreach (DataColumn column in table.Columns) bulk.ColumnMappings.Add(column.ColumnName, column.ColumnName);
            await bulk.WriteToServerAsync(table, ct);
        }

        if (string.IsNullOrWhiteSpace(rawPath))
            check(source.Length == root.GetProperty("messageCount").GetInt32() && source.Length == 1486 &&
                  vehicles == root.GetProperty("vehicleCount").GetInt32() && vehicles == 1256,
                "21.6 all 1486 privacy-minimized archived messages and 1256 vehicle candidates replayed");

        async Task<JsonElement> Scan()
        {
            await using var db = new CarShowContext(options);
            var outcome = await new TelegramScanService(NullLogger<TelegramScanService>.Instance, db).ScanAsync(ct);
            check(outcome.StatusCode == 200, "21.6 archive replay scan completed");
            return JsonSerializer.SerializeToElement(outcome.Value);
        }

        var first = await Scan();
        var validation = first.GetProperty("validationReport");
        var groups = first.GetProperty("Groups").EnumerateArray().ToArray();
        var refs = first.GetProperty("References").EnumerateArray().ToArray();
        check(validation.GetProperty("Total").GetInt32() == vehicles &&
              validation.GetProperty("Eligible").GetInt32() == groups.Sum(g => g.GetProperty("TotalCount").GetInt32()),
            "21.6 replay accounts for every vehicle and eligible sample");
        check(refs.Length > 0 && refs.Length == first.GetProperty("activeReferenceCars").GetInt32() &&
              refs.All(x => x.GetProperty("ReferencePriceBillion").GetDecimal() > 0),
            "21.6 archive replay publishes only positive approved references");
        check(groups.Where(g => g.GetProperty("Status").GetString() == "Approved").All(g =>
            g.GetProperty("MaxPriceBillion").GetDecimal() < g.GetProperty("MinPriceBillion").GetDecimal() * 1.015m &&
            (g.GetProperty("Condition").GetString() != "Used" ||
             g.GetProperty("MinMileage").ValueKind == JsonValueKind.Null ||
             g.GetProperty("MaxMileage").GetInt32() - g.GetProperty("MinMileage").GetInt32() <= TelegramScanService.MaxUsedMileageDifference)),
            "21.6 replay approves no group violating price or mileage spread");
        async Task<(long[] Ids, int Histories)> Snapshot()
        {
            await using var db = new CarShowContext(options);
            var ids = await db.Cars.Where(c => c.IsReferenceApproved && !c.IsDelete && c.Slug.StartsWith("archive-"))
                .OrderBy(c => c.Id).Select(c => c.Id).ToArrayAsync(ct);
            return (ids, await db.CarPriceHistories.CountAsync(ct));
        }
        var before = await Snapshot();
        // Re-run the exact same archive through the real manual API, hosted queue,
        // worker, durable job status and report endpoints. A function-only replay
        // cannot catch a failure after archive comparison returns.
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:CarShow"] = connectionString }).Build();
        var scanStatus = new TelegramScanStatus(cfg);
        await using var provider = new ServiceCollection()
            .AddScoped(_ => new CarShowContext(options))
            .AddScoped(sp => new TelegramScanService(NullLogger<TelegramScanService>.Instance,
                sp.GetRequiredService<CarShowContext>())).BuildServiceProvider();
        using var worker = new TelegramScanBackgroundService(provider.GetRequiredService<IServiceScopeFactory>(),
            scanStatus, NullLogger<TelegramScanBackgroundService>.Instance, cfg);
        await using var controllerContext = new CarShowContext(options);
        var controller = new TelegramManagementController(worker, scanStatus, controllerContext);
        async Task<long> LatestId()
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT ISNULL(MAX(Id), 0) FROM dbo.TelegramScanJobs;";
            return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
        }
        var priorId = await LatestId();
        JsonElement second;
        await worker.StartAsync(ct);
        try
        {
            check(controller.StartScan() is AcceptedResult, "Manual archive replay: actual POST scan accepts queued request");
            JsonElement current;
            while (true)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
                if (await LatestId() <= priorId) continue;
                current = JsonSerializer.SerializeToElement(((OkObjectResult)await controller.GetStatus(ct)).Value);
                if (current.GetProperty("status").GetString() is not ("Running" or "Pending")) break;
            }
            check(current.GetProperty("status").GetString() == "Completed" &&
                  current.GetProperty("finishedAt").ValueKind != JsonValueKind.Null &&
                  current.GetProperty("referenceCount").GetInt32() == refs.Length &&
                  current.GetProperty("error").ValueKind == JsonValueKind.Null,
                "Manual archive replay: actual hosted worker reaches Completed with the full real archive and correct counts");
            var report = JsonSerializer.SerializeToElement(((OkObjectResult)await controller.GetResults(ct)).Value);
            second = report.GetProperty("results");
            check(report.GetProperty("status").GetString() == "Completed" &&
                  second.TryGetProperty("validationReport", out var replayValidation) &&
                  replayValidation.GetProperty("Total").GetInt32() == vehicles &&
                  second.GetProperty("References").GetArrayLength() == refs.Length,
                "Manual archive replay: actual GET results exports the full stored validation and reference report");
            static string[] ReferenceSnapshot(JsonElement outcome) => outcome.GetProperty("References").EnumerateArray()
                .Select(x => x.GetProperty("CanonicalIdentity").GetString() + ":" + x.GetProperty("ReferencePriceBillion").GetRawText())
                .OrderBy(x => x, StringComparer.Ordinal).ToArray();
            check(ReferenceSnapshot(first).SequenceEqual(ReferenceSnapshot(second)),
                "Manual archive replay: every reference identity and price matches direct comparison; orchestration cannot change algorithm decisions");
        }
        finally
        {
            using var stopDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await worker.StopAsync(stopDeadline.Token);
        }
        var after = await Snapshot();
        check(before.Ids.SequenceEqual(after.Ids) && before.Histories == after.Histories &&
              second.GetProperty("ReferenceCount").GetInt32() == refs.Length,
            "21.6 identical archive replay preserves reference IDs and does not duplicate price history");
        Console.WriteLine($"Archive replay ({(string.IsNullOrWhiteSpace(rawPath) ? "privacy-minimized structured" : "private raw export")}): messages={source.Length}, candidates={vehicles}, eligible={validation.GetProperty("Eligible").GetInt32()}, groups={groups.Length}, references={refs.Length}");
    }

    private static async Task<JsonDocument> ReadFixtureAsync(CancellationToken ct)
    {
        var encoded = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "ArchiveReplay.sanitized.json.gz.b64"), ct);
        using var memory = new MemoryStream(Convert.FromBase64String(encoded));
        using var gzip = new GZipStream(memory, CompressionMode.Decompress);
        return await JsonDocument.ParseAsync(gzip, cancellationToken: ct);
    }
}
