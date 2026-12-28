using System.Data;
using System.IO.Compression;
using System.Text.Json;
using CarShow.BackgroundServices;
using CarShow.Infrastracture.Context;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

internal static class ReplayArchiveChecks
{
    internal static async Task RunAsync(SqlConnection connection, DbContextOptions<CarShowContext> options,
        Action<bool, string> check, CancellationToken ct)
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
        var second = await Scan();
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
