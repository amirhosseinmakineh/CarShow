using CarShow.Infrastracture.Context;
using Microsoft.EntityFrameworkCore;
using System.Text.Json.Nodes;
using CarShow.BackgroundServices;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CarShow.Controllers;

/// <summary>Administrative Telegram scan operations. Does not affect the catalog crawler.</summary>
[ApiController]
[Route("api/admin/telegram")]
[Authorize(Roles = "Admin")]
public sealed class TelegramManagementController : ControllerBase
{
    private readonly TelegramScanBackgroundService _worker;
    private readonly TelegramScanStatus _status;
    private readonly CarShowContext _db;

    public TelegramManagementController(TelegramScanBackgroundService worker, TelegramScanStatus status, CarShowContext db)
    {
        _worker = worker;
        _status = status;
        _db = db;
    }

    [HttpGet("scan-lab/step1")]
    public async Task<IActionResult> GetScanLabStep1(int page = 1, int pageSize = 10, CancellationToken cancellationToken = default)
    {
        if (page < 1 || pageSize < 1 || pageSize > 100 || (long)(page - 1) * pageSize > int.MaxValue)
            return BadRequest("Invalid pagination.");

        var totalCount = await _db.Database.SqlQueryRaw<int>(
            "SELECT COUNT(*) AS [Value] FROM dbo.TelegramRawArchiveSnapshots")
            .SingleAsync(cancellationToken);

        const string sql = """
            SELECT CAST(Id AS bigint) AS Id,
                TRIM(REPLACE(LEFT([Text], CHARINDEX(CHAR(10), [Text] + CHAR(10)) - 1), CHAR(13), '')) AS CarName
            FROM dbo.TelegramRawArchiveSnapshots
            """;
        var query = _db.Database.SqlQueryRaw<ScanLabRow>(sql)
            .OrderBy(row => row.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize);
        var executedSql = query.ToQueryString();
        var items = await query.ToListAsync(cancellationToken);

        return Ok(new { items, totalCount, page, pageSize, sql, executedSql });
    }

    public sealed class ScanLabRow
    {
        public long Id { get; set; }
        public string? CarName { get; set; }
    }

    [HttpPost("scan")]
    public IActionResult StartScan()
    {
        if (!_worker.TryQueueManualScan())
            return Conflict(new { message = "A Telegram scan is already queued or running." });

        return Accepted(new { status = "Queued", message = "Telegram scan queued successfully." });
    }

    [HttpGet("status")]
    public async Task<IActionResult> GetStatus(CancellationToken cancellationToken)
    {
        await _status.EnsureSchemaAsync(cancellationToken);
        return Ok(await _status.ReadAsync(cancellationToken));
    }

    // Current SQL scanner stores one year per Car; older archives stored CurrentYears.
    // Return only positive, approved price evidence and do not invent a missing year/price.
    internal static IReadOnlyList<JsonObject> ReadPersistedReferences(string name, string description,
        decimal marketPrice, decimal factoryPrice)
    {
        var items = new List<JsonObject>();
        if (string.IsNullOrWhiteSpace(description)) return items;
        JsonObject? metadata;
        try { metadata = JsonNode.Parse(description) as JsonObject; }
        catch (System.Text.Json.JsonException) { return items; }
        if (metadata is null || metadata["Type"] is not JsonValue type ||
            !type.TryGetValue<string>(out var marker) || marker != "TelegramPriceReference") return items;
        if (metadata["ComparisonApproved"] is JsonValue approval && approval.TryGetValue<bool>(out var approved) && !approved)
            return items;

        static decimal Positive(JsonNode? node) =>
            node is JsonValue value && value.TryGetValue<decimal>(out var price) && price > 0 ? price : 0;
        static bool ValidYear(string? raw) => int.TryParse(raw,
            System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var year)
            && (year is >= 1300 and <= 1499 || year is >= 1900 && year <= DateTime.UtcNow.Year + 1);
        void Add(JsonObject source, string year, decimal priceToman)
        {
            if (!ValidYear(year) || priceToman <= 0 || priceToman >= 1_000_000_000_000m) return;
            var item = (JsonObject)source.DeepClone();
            item.Remove("CurrentYears");
            item["Name"] = name;
            item["Year"] = year;
            item["ModelName"] = metadata["ModelName"]?.DeepClone();
            item["TipName"] = metadata["TipName"]?.DeepClone();
            item["ReferencePriceToman"] = priceToman;
            item["ReferencePriceBillion"] = priceToman / 1_000_000_000m;
            // A legacy mixed-year car has no proven year-specific factory price.
            if (ReferenceEquals(source, metadata) && factoryPrice > 0) item["FactoryPriceToman"] = factoryPrice;
            items.Add(item);
        }

        if (metadata["Year"] is JsonValue yearNode && ValidYear(yearNode.ToString()))
        {
            var price = metadata.ContainsKey("ReferencePriceToman") ?
                (Positive(metadata["ReferencePriceToman"]) > 0 ? marketPrice : 0) :
                Positive(metadata["ReferencePriceBillion"]) * 1_000_000_000m;
            Add(metadata, yearNode.ToString(), price);
        }
        else if (metadata["CurrentYears"] is JsonObject years)
        {
            foreach (var year in years)
                if (year.Value is JsonObject reference)
                    Add(reference, year.Key, Positive(reference["ReferencePriceBillion"]) * 1_000_000_000m);
        }
        return items;
    }

    [HttpGet("results")]
    public async Task<IActionResult> GetResults(CancellationToken cancellationToken)
    {
        await _status.EnsureSchemaAsync(cancellationToken);
        var payload = await _status.ReadResultsAsync(cancellationToken);
        var json = System.Text.Json.JsonSerializer.SerializeToNode(payload);
        var results = json?["results"] as JsonObject;
        var references = results?["References"] as JsonArray ?? results?["references"] as JsonArray;
        if (references is null && json is JsonObject response)
        {
            var rows = await _db.Cars.AsNoTracking()
                .Where(car => car.IsReferenceApproved && !car.IsDelete)
                .Select(car => new { car.Name, car.Description, car.MarketPrice, car.FactoryPrice })
                .ToListAsync(cancellationToken);
            references = new JsonArray();
            foreach (var row in rows)
            {
                foreach (var item in ReadPersistedReferences(row.Name, row.Description, row.MarketPrice, row.FactoryPrice))
                    references.Add(item);
            }
            results ??= new JsonObject();
            results["References"] = references;
            results["ReferenceCount"] = references.Count;
            results["ReferenceSource"] = "PersistedApprovedCars";
            if (results.Parent is null) response["results"] = results;
        }
        if (references is not null)
        {
            var ids = references
                .Select(item => item?["Name"]?.GetValue<string>() ?? item?["name"]?.GetValue<string>())
                .Where(name => name is not null && name.StartsWith("catalog:", StringComparison.Ordinal))
                .Select(name => long.TryParse(name!["catalog:".Length..], out var id) ? id : 0)
                .Where(id => id > 0).Distinct().ToArray();

            if (ids.Length > 0)
            {
                var cars = await _db.Cars.AsNoTracking()
                    .Where(car => ids.Contains(car.Id))
                    .Select(car => new {
                        car.Id, car.Name,
                        CompanyName = car.Company != null ? car.Company.Name : "",
                        ModelName = car.CarModel != null ? car.CarModel.Name : "",
                        TipName = car.Tip != null ? car.Tip.Name : ""
                    }).ToDictionaryAsync(car => car.Id, cancellationToken);

                foreach (var item in references.OfType<JsonObject>())
                {
                    var rawName = item["Name"]?.GetValue<string>() ?? item["name"]?.GetValue<string>();
                    if (rawName is null || !rawName.StartsWith("catalog:", StringComparison.Ordinal)
                        || !long.TryParse(rawName["catalog:".Length..], out var id)
                        || !cars.TryGetValue(id, out var car)) continue;

                    item["CarName"] = car.Name;
                    item["CompanyName"] = car.CompanyName;
                    item["ModelName"] = car.ModelName;
                    item["TipName"] = car.TipName;
                }
            }
        }
        return Ok(json);
    }
}

