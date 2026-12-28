#nullable enable

using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CarShow.Domain.Models;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace CarShow.BackgroundServices;

public sealed partial class TelegramScanService
{
    private const string ApprovedStatus = "Approved";
    internal const int MaxUsedMileageDifference = 10_000;
    private static readonly SemaphoreSlim FinalScanGate = new(1, 1);
    private static readonly Lazy<string> ArchiveComparisonSql = new(() =>
    {
        using var stream = typeof(TelegramScanService).Assembly
            .GetManifestResourceStream("CarShow.ArchiveComparison.sql")
            ?? throw new InvalidOperationException("The archive comparison SQL resource is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    private async Task<(List<ArchiveComparisonResult> Results, List<Dictionary<string, object?>> Validation)> ExecuteArchiveComparisonAsync(CancellationToken ct)
    {
        var connectionString = _db.Database.GetConnectionString()
            ?? throw new InvalidOperationException("CarShow database connection string is missing.");
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);

        await using var command = connection.CreateCommand();
        command.CommandText = ArchiveComparisonSql.Value;
        command.CommandTimeout = 120;

        var results = new List<ArchiveComparisonResult>();
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.Default, ct);
        var paintEvidenceColumn = reader.GetOrdinal("ColorEvidence");
        var companyId = reader.GetOrdinal(nameof(ArchiveComparisonResult.CompanyId));
        var companyName = reader.GetOrdinal(nameof(ArchiveComparisonResult.CompanyName));
        var catalogModelName = reader.GetOrdinal(nameof(ArchiveComparisonResult.CatalogModelName));
        var model = reader.GetOrdinal(nameof(ArchiveComparisonResult.Model));
        var trim = reader.GetOrdinal(nameof(ArchiveComparisonResult.Trim));
        var year = reader.GetOrdinal(nameof(ArchiveComparisonResult.Year));
        var persianYear = reader.GetOrdinal(nameof(ArchiveComparisonResult.PersianYear));
        var totalCount = reader.GetOrdinal(nameof(ArchiveComparisonResult.TotalCount));
        var validCount = reader.GetOrdinal(nameof(ArchiveComparisonResult.ValidCount));
        var removedCount = reader.GetOrdinal(nameof(ArchiveComparisonResult.RemovedCount));
        var medianPriceBillion = reader.GetOrdinal(nameof(ArchiveComparisonResult.MedianPriceBillion));
        var minPriceBillion = reader.GetOrdinal(nameof(ArchiveComparisonResult.MinPriceBillion));
        var maxPriceBillion = reader.GetOrdinal(nameof(ArchiveComparisonResult.MaxPriceBillion));
        var referencePriceBillion = reader.GetOrdinal(nameof(ArchiveComparisonResult.ReferencePriceBillion));
        var referencePriceToman = reader.GetOrdinal(nameof(ArchiveComparisonResult.ReferencePriceToman));
        var status = reader.GetOrdinal(nameof(ArchiveComparisonResult.Status));
        while (await reader.ReadAsync(ct))
        {
            var row = new ArchiveComparisonResult
            {
                CompanyId = reader.IsDBNull(companyId) ? null : reader.GetInt64(companyId),
                CompanyName = reader.IsDBNull(companyName) ? null : reader.GetString(companyName),
                CatalogModelName = reader.IsDBNull(catalogModelName) ? null : reader.GetString(catalogModelName),
                Model = reader.GetString(model),
                Trim = reader.GetString(trim),
                Year = reader.GetInt32(year),
                PersianYear = reader.GetInt32(persianYear),
                Condition = reader.GetString(reader.GetOrdinal(nameof(ArchiveComparisonResult.Condition))),
                MinMileage = reader.IsDBNull(reader.GetOrdinal(nameof(ArchiveComparisonResult.MinMileage))) ? null : reader.GetInt32(reader.GetOrdinal(nameof(ArchiveComparisonResult.MinMileage))),
                MaxMileage = reader.IsDBNull(reader.GetOrdinal(nameof(ArchiveComparisonResult.MaxMileage))) ? null : reader.GetInt32(reader.GetOrdinal(nameof(ArchiveComparisonResult.MaxMileage))),
                KnownMileageCount = reader.GetInt32(reader.GetOrdinal(nameof(ArchiveComparisonResult.KnownMileageCount))),
                TotalCount = reader.GetInt32(totalCount),
                ValidCount = reader.GetInt32(validCount),
                RemovedCount = reader.GetInt32(removedCount),
                MedianPriceBillion = reader.GetDecimal(medianPriceBillion),
                MinPriceBillion = reader.IsDBNull(minPriceBillion) ? null : reader.GetDecimal(minPriceBillion),
                MaxPriceBillion = reader.IsDBNull(maxPriceBillion) ? null : reader.GetDecimal(maxPriceBillion),
                ReferencePriceBillion = reader.IsDBNull(referencePriceBillion) ? null : reader.GetDecimal(referencePriceBillion),
                ReferencePriceToman = reader.IsDBNull(referencePriceToman) ? null : reader.GetInt64(referencePriceToman),
                Status = reader.GetString(status),
                IndependentSourceCount = reader.GetInt32(reader.GetOrdinal(nameof(ArchiveComparisonResult.IndependentSourceCount))),
                AutomaticCount = reader.GetInt32(reader.GetOrdinal(nameof(ArchiveComparisonResult.AutomaticCount))),
                ManualCount = reader.GetInt32(reader.GetOrdinal(nameof(ArchiveComparisonResult.ManualCount))),
                UnresolvedTransmissionEvidenceCount = reader.GetInt32(reader.GetOrdinal(nameof(ArchiveComparisonResult.UnresolvedTransmissionEvidenceCount))),
                PeerGroupCount = reader.GetInt32(reader.GetOrdinal(nameof(ArchiveComparisonResult.PeerGroupCount))),
                PeerMinPriceBillion = reader.IsDBNull(reader.GetOrdinal(nameof(ArchiveComparisonResult.PeerMinPriceBillion))) ? null : reader.GetDecimal(reader.GetOrdinal(nameof(ArchiveComparisonResult.PeerMinPriceBillion))),
                PeerMaxPriceBillion = reader.IsDBNull(reader.GetOrdinal(nameof(ArchiveComparisonResult.PeerMaxPriceBillion))) ? null : reader.GetDecimal(reader.GetOrdinal(nameof(ArchiveComparisonResult.PeerMaxPriceBillion)))
            };
            var gearbox = ReferenceTransmissionResolver.Resolve(row.Model, row.Trim, row.Year,
                row.AutomaticCount, row.ManualCount, row.UnresolvedTransmissionEvidenceCount);
            var paint = ReferenceColorResolver.ResolveEvidence(reader.IsDBNull(paintEvidenceColumn) ? null : reader.GetString(paintEvidenceColumn));
            results.Add(row with { Transmission = gearbox.Transmission, TransmissionSource = gearbox.Source,
                Color = paint.Color, ColorSource = paint.Source, AvailableColors = paint.AvailableColors });
        }
        var validation = new List<Dictionary<string, object?>>();
        if (!await reader.NextResultAsync(ct)) throw new InvalidOperationException("Missing validation report.");
        while (await reader.ReadAsync(ct))
        {
            var row = new Dictionary<string, object?>();
            for (var i = 0; i < reader.FieldCount; i++) row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            validation.Add(row);
        }
        return (results, validation);
    }

    public async Task<TelegramScanOutcome> ScanAsync(CancellationToken cancellationToken)
    {
        if (!await FinalScanGate.WaitAsync(0, cancellationToken))
            return new TelegramScanOutcome(409, new { Message = "Another Telegram scan is running." });

        try
        {
            return await RunArchiveComparisonAsync(refreshCars: true, cancellationToken);
        }
        finally
        {
            FinalScanGate.Release();
        }
    }

    public Task<TelegramScanOutcome> DiagnoseRejectionsAsync(CancellationToken cancellationToken)
        => RunArchiveComparisonAsync(refreshCars: false, cancellationToken);

    private async Task<TelegramScanOutcome> RunArchiveComparisonAsync(bool refreshCars, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var (results, validation) = await ExecuteArchiveComparisonAsync(ct);
        var approved = results.Where(x => x.Status == ApprovedStatus).ToList();
        var rejected = results.Where(x => x.Status != ApprovedStatus).ToList();
        var rejectedByReason = rejected.GroupBy(x => x.Status).ToDictionary(x => x.Key, x => x.Count());

        if (approved.FirstOrDefault(x => x.ReferencePriceToman is null || x.ReferencePriceBillion is null) is { } invalid)
            throw new InvalidOperationException(
                $"SQL approved {invalid.Model} / {invalid.Trim} / {invalid.Year} without a reference price.");

        var primaryApprovedCount = approved.Count;
        var secondary = ConsolidateReferenceGroups(approved);
        approved = secondary.Rows;
        var catalogRows = await _db.Catalog.AsNoTracking().Where(x => !x.IsDelete)
            .Select(x => new { x.CarName, x.TrimName }).ToListAsync(ct);
        var displayCatalog = catalogRows.GroupBy(x => DisplayKey(x.CarName))
            .ToDictionary(g => g.Key, g => g.Select(x => DisplayKey(x.TrimName))
                .Where(x => x.Length > 0).Distinct().ToArray());
        var displays = approved.ToDictionary(x => x, x => CleanPublicDisplay(NormalizeReferenceDisplay(x.Model, x.Trim, ResolveDisplay(x, displayCatalog))));
        var skipped = refreshCars && approved.Count == 0;
        var refresh = refreshCars && !skipped
            ? await SaveReferenceCarsAsync(approved, displays, ct)
            : new ReferenceRefresh(0, 0, [], await CountActiveReferenceCarsAsync(ct),
                approved.Count == 0 ? new Dictionary<string, decimal>(StringComparer.Ordinal)
                    : await ReadActiveFactoryPricesAsync(ct));

        // The successful refresh already has its exact factory prices. Do not query
        // the database again after committing the reference transaction; a failure
        // there would incorrectly report a committed scan as failed.
        var factoryBySlug = refresh.FactoryPrices;
        FactoryMarketComparison FactoryComparison(ArchiveComparisonResult row) =>
            CompareFactoryMarket(row.Condition, row.ReferencePriceToman,
                factoryBySlug.GetValueOrDefault(ReferenceSlug(row.Model, row.Trim,
                    row.Year.ToString(CultureInfo.InvariantCulture), row.Condition)));

        var elapsed = watch.ElapsedMilliseconds;
        _logger.LogInformation(
            "Archive comparison ({Operation}): total groups {TotalGroups}, approved {ApprovedGroups}, rejected {RejectedGroups} " +
            "({RejectionsByStatus}), deleted cars {DeletedCars}, inserted cars {InsertedCars}, retained historical cars " +
            "{RetainedHistoricalCars}, active reference cars {ActiveReferenceCars}, execution time {ExecutionTimeMs} ms, " +
            "refresh skipped {RefreshSkipped}.",
            refreshCars ? "refresh" : "diagnostics", results.Count, approved.Count, rejected.Count,
            JsonSerializer.Serialize(rejectedByReason), refresh.Deleted, refresh.Inserted, refresh.Retained.Count,
            refresh.Active, elapsed, skipped);

        if (skipped)
            _logger.LogWarning("Reference refresh skipped because SQL returned zero approved vehicle groups.");

        return new TelegramScanOutcome(200, new
        {
            validationReport = new { Total = validation.Count, Eligible = validation.Count(x => (string?)x["Reason"] == "Eligible"), ByReason = validation.GroupBy(x => (string)x["Reason"]!).ToDictionary(g => g.Key, g => g.Count()), IndependentCounts = new[] { "NotAvailable", "IsUsed", "ConditionUnconfirmed", "InvalidIdentity", "InvalidPrice", "PriceEvidenceMissing", "InvalidYear", "IsDuplicate" }.ToDictionary(key => key, key => validation.Count(x => x[key] is true)), UnconfirmedEligible = validation.Count(x => (string?)x["Reason"] == "Eligible" && x["ConditionUnconfirmed"] is true), Items = validation },
            totalGroups = results.Count,
            approvedGroups = primaryApprovedCount,
            secondaryMergedCount = primaryApprovedCount - approved.Count,
            secondaryDecisions = secondary.Decisions,
            referenceEvidence = new
            {
                SingleSample = approved.Count(x => x.ValidCount == 1),
                MultipleSamples = approved.Count(x => x.ValidCount > 1),
                IndependentMultiSource = approved.Count(x => x.IndependentSourceCount > 1),
                SameChannelMultipleSamples = approved.Count(x => x.ValidCount > 1 && x.IndependentSourceCount <= 1),
                SingleSampleWithoutPeerRange = approved.Count(x => x.ValidCount == 1 && x.PeerGroupCount < 2),
                Zero = approved.Count(x => x.Condition == "Zero"),
                Used = approved.Count(x => x.Condition == "Used"),
                UnknownCondition = approved.Count(x => x.Condition == "Unknown"),
                MissingCompany = approved.Count(x => !x.CompanyId.HasValue),
                MissingCatalogModel = approved.Count(x => string.IsNullOrWhiteSpace(x.CatalogModelName)),
                ConfidenceByLevel = approved.GroupBy(PriceConfidence).ToDictionary(g => g.Key, g => g.Count())
            },
            suspiciousPriceCandidates = FindRepeatedRejectedPrices(rejected).Concat(FindSingleSampleOutliers(rejected)).ToArray(),
            repeatedAdvertisementPrices = FindRepeatedAdvertisementPrices(validation),
            maximumUsedMileageDifference = MaxUsedMileageDifference,
            factoryMarketDiagnostics = approved.Select(x => new { x.Model, x.Trim, x.Year, x.Condition,
                Comparison = FactoryComparison(x) }).ToArray(),
            usedMileageDiagnostics = results.Where(x => x.Condition == "Used").Select(x => new
            {
                x.Model, x.Trim, x.Year, x.Status, x.TotalCount, x.KnownMileageCount,
                UnknownMileageCount = x.TotalCount - x.KnownMileageCount,
                x.MinMileage, x.MaxMileage,
                MileageDifference = x.MaxMileage - x.MinMileage,
                MileageEvidence = x.KnownMileageCount == 0 ? "Missing" :
                    x.KnownMileageCount < x.TotalCount ? "Partial" : "Complete"
            }).ToArray(),
            rejectedGroups = rejected.Count,
            deletedCars = refresh.Deleted,
            insertedCars = refresh.Inserted,
            retainedHistoricalCars = refresh.Retained.Count,
            activeReferenceCars = refresh.Active,
            executionTimeMs = elapsed,
            refreshSkipped = skipped,
            refreshSkipReason = skipped ? "No approved vehicle groups returned by SQL." : null,
            RejectedByReason = rejectedByReason,
            retainedHistoricalRecords = refresh.Retained,
            Groups = results,
            // Keep the existing admin report fields while exposing every SQL column in Groups.
            ReferenceCount = approved.Count,
            SavedCars = refresh.Inserted,
            References = approved.Select(x => new
            {
                Name = CleanApprovedCarName(displays[x].Model, displays[x].Trim),
                x.CompanyName,
                ModelName = displays[x].Model,
                TipName = displays[x].Trim,
                Year = x.Year.ToString(CultureInfo.InvariantCulture),
                AdvertisementCount = x.ValidCount,
                CanonicalIdentity = CanonicalReferenceIdentity(x.Model, x.Trim, x.Year, x.Condition),
                x.ReferencePriceBillion,
                x.Condition, x.MinMileage, x.MaxMileage, x.KnownMileageCount,
                x.Transmission,
                x.TransmissionSource,
                x.Color,
                x.ColorSource,
                x.AvailableColors,
                PriceConfidence = PriceConfidence(x),
                FactoryMarketComparison = FactoryComparison(x),
                EvidenceLevel = x.ValidCount == 1 ? "SingleSample" : "MultipleSamples",
                x.IndependentSourceCount,
                x.PeerGroupCount,
                SourceEvidenceLevel = x.IndependentSourceCount > 1 ? "MultipleChannels" : "SingleChannel",
                PeerRangeCheck = x.ValidCount != 1 ? "NotApplicable" : x.PeerGroupCount >= 2 ? "WithinGrossOutlierGuard" : "InsufficientPeers",
                CatalogMatchStatus = x.CompanyId.HasValue && !string.IsNullOrWhiteSpace(x.CatalogModelName) ? "Matched" :
                    !string.IsNullOrWhiteSpace(x.CatalogModelName) ? "CompanyUnresolved" : "ModelUnresolved"
            }).ToList(),
            RejectedReferences = rejected.Select(x => new
            {
                Name = (x.Model + " " + x.Trim).Trim(),
                Year = x.Year.ToString(CultureInfo.InvariantCulture),
                x.Status,
                x.Condition, x.MinMileage, x.MaxMileage, x.KnownMileageCount,
                Reason = x.Status,
                AdvertisementCount = x.TotalCount
            }).ToList()
        })
        {
            ReferenceCount = approved.Count,
            SavedCars = refresh.Inserted
        };
    }

    // These are evidence levels, not statistical probabilities or verified transaction prices.
    internal static string PriceConfidence(ArchiveComparisonResult row) =>
        row.Status != ApprovedStatus ? "Rejected" :
        row.ValidCount <= 1 ? (row.PeerGroupCount >= 2 ? "LimitedPeerChecked" : "LowSingleSample") :
        row.Condition == "Used" && row.KnownMileageCount < row.ValidCount ? "LimitedMileageEvidence" :
        row.IndependentSourceCount >= 2 ? "MultiChannelCorroborated" :
        row.IndependentSourceCount == 1 ? "LimitedSameChannel" : "LimitedUnattributed";

    internal sealed record FactoryMarketComparison(string Status, decimal? FactoryPriceToman,
        long? MarketPriceToman, decimal? DifferenceToman, decimal? DifferencePercent);

    internal static FactoryMarketComparison CompareFactoryMarket(string condition, long? market, decimal factory)
    {
        if (market is null or <= 0) return new("MissingMarketPrice", factory > 0 ? factory : null, market, null, null);
        if (factory <= 0) return new("MissingFactoryPrice", null, market, null, null);
        if (condition != "Zero") return new("NotComparableCondition", factory, market, null, null);
        var difference = market.Value - factory;
        return new("Comparable", factory, market, difference, Math.Round(difference / factory * 100m, 2));
    }

    public sealed record SecondaryDecision(string Identity, int InputCount, string Status, string Reason,
        IReadOnlyList<ArchiveComparisonResult> Inputs, IReadOnlyList<ArchiveComparisonResult> Outputs, decimal? SpreadPercent);
    public static object[] FindRepeatedAdvertisementPrices(IEnumerable<Dictionary<string, object?>> rows) =>
        rows.Where(x => x["Reason"] as string == "Eligible" && x["PriceBillion"] is decimal p && p > 0)
            .GroupBy(x => (decimal)x["PriceBillion"]!)
            .Where(g => g.Select(x => x["Model"] as string).Distinct(StringComparer.Ordinal).Count() >= 3)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key)
            .Select(g => (object)new { PriceBillion = g.Key, Reason = "RepeatedPriceAcrossModels", Count = g.Count(), Items = g.ToArray() }).ToArray();

    public static object[] FindSingleSampleOutliers(IEnumerable<ArchiveComparisonResult> rows) =>
        rows.Where(x => x.Status == "SuspiciousSingleSample")
            .Select(x => (object)new
            {
                PriceBillion = x.MedianPriceBillion, Reason = x.Status, x.Model, x.Trim, x.Year,
                x.PeerGroupCount, x.PeerMinPriceBillion, x.PeerMaxPriceBillion, x.IndependentSourceCount
            }).ToArray();

    public static object[] FindRepeatedRejectedPrices(IEnumerable<ArchiveComparisonResult> rows) =>
        rows.Where(x => x.Status == "PriceSpreadExceeded")
            .SelectMany(x => new[] { x.MinPriceBillion, x.MaxPriceBillion }.Distinct()
                .Where(p => p is > 0).Select(p => new { Price = p, Row = x }))
            .GroupBy(x => x.Price)
            .Where(g => g.Select(x => x.Row.CatalogModelName ?? x.Row.Model).Distinct(StringComparer.Ordinal).Count() >= 3)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key)
            .Select(g => (object)new { PriceBillion = g.Key, Reason = "RepeatedRejectedExtremeAcrossModels", Groups = g.Select(x => x.Row).ToArray() }).ToArray();
    public static (List<ArchiveComparisonResult> Rows, List<SecondaryDecision> Decisions) ConsolidateReferenceGroups(IEnumerable<ArchiveComparisonResult> rows)
    {
        var output = new List<ArchiveComparisonResult>();
        var decisions = new List<SecondaryDecision>();
        foreach (var group in rows.GroupBy(x => (x.CompanyId, CompanyName: x.CompanyId.HasValue ? null : x.CompanyName, x.Year, Identity: CanonicalReferenceIdentity(x.Model, x.Trim, x.Year, x.Condition))))
        {
            var items = group.ToList();
            if (items.Count == 1) { output.Add(items[0]); continue; }
            var valid = items.All(x => x.Status == ApprovedStatus && x.ValidCount > 0
                && x.ReferencePriceBillion is > 0 && x.MinPriceBillion is > 0 && x.MaxPriceBillion is > 0
                && x.MinPriceBillion <= x.MaxPriceBillion
                && x.MinPriceBillion - 0.0005m <= x.ReferencePriceBillion
                && x.ReferencePriceBillion <= x.MaxPriceBillion + 0.0005m);
            var min = items.Min(x => x.MinPriceBillion);
            var max = items.Max(x => x.MaxPriceBillion);
            decimal? spread = min is > 0 && max.HasValue ? (max.Value / min.Value - 1m) * 100m : null;
            // A missing catalog company ID must not create two public cards
            // for the same proven technical identity and model year.
            // Different known companies remain in separate groups above.
            var distinctGearboxes = items.Where(x => x.Transmission != "Unknown")
                .Select(x => x.Transmission).Distinct().Count();
            var minMileage = items.Min(x => x.MinMileage);
            var maxMileage = items.Max(x => x.MaxMileage);
            var reason = !valid ? "InvalidPriceEvidence" :
                distinctGearboxes > 1 ? "TransmissionConflict" :
                max >= min * 1.015m ? "PriceSpreadExceeded" :
                items[0].Condition == "Used" && maxMileage - minMileage > MaxUsedMileageDifference
                    ? "MileageSpreadExceeded" : null;
            if (reason != null)
            {
                output.AddRange(items);
                decisions.Add(new(group.Key.Identity, items.Count, "KeptSeparatePriceOrEvidenceConflict", reason, items, items, spread));
                continue;
            }
            // Keep the strongest existing reference; do not invent sample counts or double-count overlapping ads.
            var winner = items.OrderByDescending(x => x.ValidCount).ThenBy(x => x.ReferencePriceBillion)
                .ThenBy(x => x.Model, StringComparer.Ordinal).ThenBy(x => x.Trim, StringComparer.Ordinal).First();
            var gearbox = ReferenceTransmissionResolver.Combine(items);
            var paint = ReferenceColorResolver.Combine(items.Select(x =>
                new ReferenceColorResolver.ColorResult(x.Color, x.ColorSource, x.AvailableColors)));
            // Retain the winning record's original color array when consensus is unchanged.
            // Replacing an equal array changes C# record reference equality for audit consumers.
            var combinedColors = paint.Color == winner.Color && paint.Source == winner.ColorSource &&
                                 paint.AvailableColors.SequenceEqual(winner.AvailableColors)
                ? winner.AvailableColors : paint.AvailableColors;
            winner = winner with { Transmission = gearbox.Transmission, TransmissionSource = gearbox.Source,
                Color = paint.Color, ColorSource = paint.Source, AvailableColors = combinedColors };
            output.Add(winner);
            decisions.Add(new(group.Key.Identity, items.Count, "Consolidated", "StrongestExistingReference", items, new[] { winner }, spread));
        }
        return (output, decisions);
    }

    private sealed record RetainedCar(long CarId, bool HasPriceHistory, bool HasOrders, bool Active);
    private sealed record ReferenceRefresh(int Deleted, int Inserted, List<RetainedCar> Retained, int Active,
        Dictionary<string, decimal> FactoryPrices);

    private async Task<Dictionary<string, decimal>> ReadActiveFactoryPricesAsync(CancellationToken ct)
    {
        // Read-only diagnostics use exact archive slugs in memory rather than a
        // provider-generated collection predicate with compatibility-specific SQL.
        var prices = await _db.Cars.AsNoTracking()
            .Where(x => x.IsReferenceApproved && !x.IsDelete && x.FactoryPrice > 0 && x.Slug.StartsWith("archive-"))
            .Select(x => new { x.Slug, x.FactoryPrice }).ToListAsync(ct);
        return prices.GroupBy(x => x.Slug, StringComparer.Ordinal)
            .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single().FactoryPrice, StringComparer.Ordinal);
    }

    private async Task<ReferenceRefresh> SaveReferenceCarsAsync(
        IReadOnlyList<ArchiveComparisonResult> approved, IReadOnlyDictionary<ArchiveComparisonResult, DisplayIdentity> displays, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var cars = new Dictionary<string, Car>(StringComparer.Ordinal);
        var identities = new Dictionary<string, ArchiveComparisonResult>(StringComparer.Ordinal);
        foreach (var row in approved.OrderBy(x => x.Model, StringComparer.Ordinal)
                     .ThenBy(x => x.Trim, StringComparer.Ordinal).ThenBy(x => x.Year).ThenBy(x => x.Condition, StringComparer.Ordinal)
                     .ThenBy(x => x.TotalCount).ThenBy(x => x.ReferencePriceToman)
                     .ThenBy(x => x.MinPriceBillion).ThenBy(x => x.MaxPriceBillion))
        {
            var car = CreateReferenceCar(row, now, displays[row]);
            // Never publish multiple references under numeric suffixes for an identical raw identity.
            // Abort before the transaction so the previous published snapshot remains intact.
            if (cars.ContainsKey(car.Slug))
                throw new InvalidOperationException($"Conflicting archive reference identity: {car.Slug}");
            cars.Add(car.Slug, car);
            identities.Add(car.Slug, row);
        }

        // Legacy slugs predate condition grouping. A legacy record can only
        // keep its ID when exactly one new reference corresponds to it. When
        // split, preserve its dependent history as inactive and copy only its photo.
        var legacyCandidates = identities.GroupBy(x => ReferenceSlug(x.Value.Model, x.Value.Trim,
                x.Value.Year.ToString(CultureInfo.InvariantCulture), null))
            .ToDictionary(g => g.Key, g => g.Select(x => x.Key).ToArray(), StringComparer.Ordinal);

        await using var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            await _db.Database.ExecuteSqlRawAsync(
                """
                DECLARE @result int;
                EXEC @result = sp_getapplock @Resource = 'CarShow.ArchiveReferenceRefresh',
                    @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 0;
                IF @result < 0 THROW 51000, 'Another reference refresh is running.', 1;
                """, ct);

            var companyLookup = (await _db.Companies.OrderBy(x => x.IsDelete).ThenBy(x => x.Id).ToListAsync(ct))
                .GroupBy(x => LookupKey(x.Name)).ToDictionary(x => x.Key, x => x.First());
            var modelLookup = (await _db.CarModels.OrderBy(x => x.IsDelete).ThenBy(x => x.Id).ToListAsync(ct))
                .GroupBy(x => LookupKey(x.Name)).ToDictionary(x => x.Key, x => x.First());
            var tipLookup = (await _db.Tips.OrderBy(x => x.IsDelete).ThenBy(x => x.Id).ToListAsync(ct))
                .GroupBy(x => LookupKey(x.Name)).ToDictionary(x => x.Key, x => x.First());
            foreach (var (slug, car) in cars)
            {
                var row = identities[slug];
                // Preserve the SQL-resolved catalog relationship independently of display cleanup.
                var modelName = !string.IsNullOrWhiteSpace(row.CatalogModelName)
                    ? row.CatalogModelName : displays[row].Model;
                var modelKey = LookupKey(modelName);
                if (!modelLookup.TryGetValue(modelKey, out var model))
                {
                    model = new CarModel { Name = modelName };
                    _db.CarModels.Add(model);
                    modelLookup.Add(modelKey, model);
                }
                model.IsDelete = false;
                car.CarModel = model;
                car.ImageName = model.ImageName ?? string.Empty;

                var displayTrim = displays[row].Trim;
                if (!string.IsNullOrWhiteSpace(displayTrim))
                {
                var tipKey = LookupKey(displayTrim);
                if (!tipLookup.TryGetValue(tipKey, out var tip))
                {
                    tip = new Tip { Name = displayTrim };
                    _db.Tips.Add(tip);
                    tipLookup.Add(tipKey, tip);
                }
                tip.IsDelete = false;
                car.Tip = tip;
                }

                if (!string.IsNullOrWhiteSpace(row.CompanyName) && !row.CompanyName.Contains('،'))
                {
                    var key = LookupKey(row.CompanyName);
                    if (!companyLookup.TryGetValue(key, out var company))
                    {
                        company = new Company { Name = row.CompanyName };
                        _db.Companies.Add(company);
                        companyLookup.Add(key, company);
                    }
                    company.IsDelete = false;
                    car.Company = company;
                }
            }
            await _db.SaveChangesAsync(ct);
            foreach (var car in cars.Values)
            {
                car.CarModelId = car.CarModel!.Id;
                car.TipId = car.Tip?.Id;
                car.CompanyId = car.Company?.Id;
            }

            // Catalog inventory lives in Cars alongside the scan results.
            var existing = await _db.Cars
                .Where(car => !car.Slug.StartsWith(Car.CatalogSlugPrefix))
                .Select(car => new
                {
                    Car = car,
                    HasPriceHistory = _db.CarPriceHistories.Any(history => history.CarId == car.Id),
                    HasOrders = _db.Orders.Any(order => order.CarId == car.Id)
                })
                .OrderByDescending(x => x.Car.IsReferenceApproved && !x.Car.IsDelete)
                .ThenByDescending(x => x.Car.LastUpdated)
                .ThenByDescending(x => x.Car.Id)
                .ToListAsync(ct);

            var removable = new List<Car>();
            var retained = new List<RetainedCar>();
            var images = new HashSet<string>(StringComparer.Ordinal);
            var companies = new HashSet<string>(StringComparer.Ordinal);
            var reused = new Dictionary<string, Car>(StringComparer.Ordinal);
            foreach (var old in existing.OrderByDescending(x => cars.ContainsKey(x.Car.Slug)))
            {
                ct.ThrowIfCancellationRequested();
                var (metadataSlug, conditionAware) = ReadReferenceSlug(old.Car.Description);
                // Unknown/manual inventory is not owned by the archive scanner.
                if (!old.Car.Slug.StartsWith("archive-", StringComparison.Ordinal) && metadataSlug is null &&
                    !IsLegacyMultiYearReference(old.Car.Description))
                    continue;
                string[] candidates = cars.ContainsKey(old.Car.Slug) ? new[] { old.Car.Slug }
                    : metadataSlug is not null && cars.ContainsKey(metadataSlug) ? new[] { metadataSlug }
                    : !conditionAware && legacyCandidates.TryGetValue(metadataSlug ?? old.Car.Slug, out var matches)
                        ? matches : Array.Empty<string>();
                var active = false;
                foreach (var slug in candidates)
                {
                    var replacement = cars[slug];
                    if (!string.IsNullOrWhiteSpace(old.Car.ImageName)
                        && !old.Car.ImageName.StartsWith("/images/cars/model-", StringComparison.Ordinal)
                        && images.Add(slug))
                        replacement.ImageName = old.Car.ImageName;
                    // If the latest catalog resolved the model but not the company,
                    // an old company ID must not override that explicit ambiguity.
                    if (candidates.Length == 1 && replacement.CompanyId is null && old.Car.CompanyId is not null &&
                        string.IsNullOrWhiteSpace(identities[slug].CatalogModelName) && companies.Add(slug))
                        replacement.CompanyId = old.Car.CompanyId;

                    // A mixed historical price must never become either new condition's history.
                    // An inactive legacy record may have been retired by a
                    // previous split. It must not be reattached when one of the
                    // new condition groups disappears in a later scan.
                    if (candidates.Length == 1 &&
                        (conditionAware || (old.Car.IsReferenceApproved && !old.Car.IsDelete)))
                        active = reused.TryAdd(slug, old.Car);
                }

                old.Car.IsReferenceApproved = active;
                old.Car.IsDelete = !active;
                retained.Add(new RetainedCar(old.Car.Id, old.HasPriceHistory, old.HasOrders, active));
            }

            var existingHistoryIds = existing.Where(x => x.HasPriceHistory).Select(x => x.Car.Id).ToHashSet();
            foreach (var (slug, previous) in reused)
            {
                var replacement = cars[slug];
                // A reference has a price event only on its initial observation or a real price change.
                // For legacy rows with a known prior observation time, preserve that old price first.
                if (previous.MarketPrice != replacement.MarketPrice || !existingHistoryIds.Contains(previous.Id))
                {
                    if (!existingHistoryIds.Contains(previous.Id) && previous.MarketPrice > 0 &&
                        previous.MarketPrice != replacement.MarketPrice && previous.LastUpdated.Year >= 1900 &&
                        previous.LastUpdated < now)
                        _db.CarPriceHistories.Add(new CarPriceHistory { CarId = previous.Id,
                            MarketPrice = previous.MarketPrice, FactoryPrice = previous.FactoryPrice, Date = previous.LastUpdated });
                    _db.CarPriceHistories.Add(new CarPriceHistory { CarId = previous.Id,
                        MarketPrice = replacement.MarketPrice, FactoryPrice = previous.FactoryPrice, Date = now });
                }
                previous.Name = replacement.Name;
                previous.Slug = replacement.Slug;
                previous.MarketPrice = replacement.MarketPrice;
                previous.LastUpdated = replacement.LastUpdated;
                previous.Description = replacement.Description;
                previous.ImageName = replacement.ImageName;
                previous.CompanyId = replacement.CompanyId;
                previous.CarModelId = replacement.CarModelId;
                previous.TipId = replacement.TipId;
            }

            var newCars = cars.Where(x => !reused.ContainsKey(x.Key)).Select(x => x.Value).ToList();
            _db.Cars.RemoveRange(removable);
            await _db.SaveChangesAsync(ct);
            _db.Cars.AddRange(newCars);
            await _db.SaveChangesAsync(ct);
            _db.CarPriceHistories.AddRange(newCars.Select(car => new CarPriceHistory
            {
                CarId = car.Id, MarketPrice = car.MarketPrice, FactoryPrice = car.FactoryPrice, Date = now
            }));
            await _db.SaveChangesAsync(ct);

            var activeCount = await CountActiveReferenceCarsAsync(ct);
            if (activeCount != approved.Count)
                throw new InvalidOperationException(
                    $"Reference refresh produced {activeCount} active cars for {approved.Count} approved SQL groups.");

            // Capture the exact active database state before committing. This also
            // preserves factory values written by defaults/triggers and skips any
            // duplicate slugs rather than guessing which factory price is correct.
            var factoryPrices = await ReadActiveFactoryPricesAsync(ct);
            await transaction.CommitAsync(ct);
            return new ReferenceRefresh(removable.Count, newCars.Count, retained, activeCount, factoryPrices);
        }
        catch (Exception error)
        {
            _logger.LogError(error, "Could not replace reference cars.");
            try
            {
                if (transaction.GetDbTransaction().Connection is not null)
                    await transaction.RollbackAsync(CancellationToken.None);
            }
            catch (Exception rollbackError)
            {
                _logger.LogWarning(rollbackError, "The reference refresh transaction could not be rolled back explicitly.");
            }
            _db.ChangeTracker.Clear();
            throw;
        }
    }

    private Task<int> CountActiveReferenceCarsAsync(CancellationToken ct)
        => _db.Cars.CountAsync(x => x.IsReferenceApproved && !x.IsDelete && x.Slug.StartsWith("archive-"), ct);

    private static Car CreateReferenceCar(ArchiveComparisonResult row, DateTime now, DisplayIdentity display) => new()
    {
        Name = CleanApprovedCarName(display.Model, display.Trim),
        Slug = ReferenceSlug(row.Model, row.Trim, row.Year.ToString(CultureInfo.InvariantCulture), row.Condition),
        MarketPrice = row.ReferencePriceToman!.Value,
        IsReferenceApproved = true,
        IsDelete = false,
        LastUpdated = now,
        // The current Cars entity stores per-reference year and price metadata in Description.
        Description = JsonSerializer.Serialize(new
        {
            Type = "TelegramPriceReference",
            row.CompanyName,
            ModelName = display.Model,
            IdentityModel = row.Model,
            TipName = display.Trim,
            IdentityTrim = row.Trim,
            CanonicalIdentity = CanonicalReferenceIdentity(row.Model, row.Trim, row.Year, row.Condition),
            Year = row.Year.ToString(CultureInfo.InvariantCulture),
            YearCalendar = "Gregorian",
            row.PersianYear,
            row.Condition, row.MinMileage, row.MaxMileage, row.KnownMileageCount,
            row.Transmission,
            row.TransmissionSource,
            row.Color,
            row.ColorSource,
            row.AvailableColors,
            PriceConfidence = PriceConfidence(row),
            PriceSampleCount = row.ValidCount,
            AdvertisementCount = row.ValidCount,
            row.IndependentSourceCount,
            row.PeerGroupCount,
            row.PeerMinPriceBillion,
            row.PeerMaxPriceBillion,
            row.ReferencePriceBillion,
            row.ReferencePriceToman,
            ComparisonApproved = true,
            PriceStatus = row.Status,
            PriceCalculatedAt = now,
            ComparedAtUtc = now
        })
    };

    private static string CleanApprovedCarName(string model, string trim)
    {
        var name = (model + " " + trim).Trim();
        var cleaned = System.Text.RegularExpressions.Regex.Replace(name,
            @"(?<!\S)(?:با\s+ر[یي]نگ|فور[یي]|صفر\s+[کك][یي]لومتر|فروش\s+فور[یي]|آماده\s+تحو[یي]ل|برج|فردا[یي][یي])(?!\S)", " ");
        cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, @"\s+", " ").Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? name : cleaned;
    }

    private static string DisplayKey(string value) =>
        System.Text.RegularExpressions.Regex.Replace(value.Trim().Replace('ي', 'ی').Replace('ك', 'ک')
            .Replace('\u200c', ' ').ToLowerInvariant(), @"\s+", " ");

    private sealed record DisplayIdentity(string Model, string Trim);

    private static DisplayIdentity ResolveDisplay(ArchiveComparisonResult row, Dictionary<string, string[]> catalog)
    {
        var full = DisplayKey(CleanApprovedCarName(row.Model, row.Trim));
        var model = catalog.Keys.Where(x => x.Length > 0 && (full == x || full.StartsWith(x + " ", StringComparison.Ordinal)))
            .OrderByDescending(x => x.Length).FirstOrDefault();
        if (model is null)
            return new(CleanApprovedCarName(row.Model, ""), string.IsNullOrWhiteSpace(row.Trim) ? "" : System.Text.RegularExpressions.Regex.Replace(row.Trim, @"(?<!\S)(?:برج|فردا[یي][یي])(?!\S)", " ").Trim());
        var remainder = full[model.Length..].Trim();
        var trim = ResolveDisplayTrim(remainder, catalog[model]);
        // Preserve the original display when no catalog trim supports splitting the model.
        if (DisplayKey(row.Model) != model && !catalog[model].Contains(trim, StringComparer.Ordinal) && remainder.Length > 0)
            return new(row.Model, row.Trim);
        return new(model, trim);
    }

    internal static string ResolveDisplayTrim(string trim, string[] candidates)
    {
        var key = DisplayKey(trim);
        if (candidates.Contains(key, StringComparer.Ordinal))
            return trim;
        var matches = candidates.Where(x => key.StartsWith(x + " ", StringComparison.Ordinal))
            .OrderByDescending(x => x.Length).ToArray();
        if (matches.Length == 0)
            return trim;
        var best = matches[0];
        // Do not shorten a trim when the catalog contains a competing extension
        // that is not represented by the selected prefix.
        if (candidates.Any(x => x.StartsWith(best + " ", StringComparison.Ordinal)
            && !key.StartsWith(x + " ", StringComparison.Ordinal) && key != x))
            return trim;
        // An unknown suffix may be a genuine feature, not a seller's wording.
        // Match the exact conservative SQL delivery-noise policy.
        var tail = key[(best.Length + 1)..];
        var delivery = new string[] { "فردا", "فردایی", "کفی", "قابل", "تحویل", "فوری", "روز" };
        return tail.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(delivery.Contains) ? best : trim;
    }


    private static string NormalizeReferenceText(string value)
    {
        var b = new StringBuilder();
        foreach (var rune in value.EnumerateRunes())
        {
            var n = rune.Value;
            if (n >= 0x660 && n <= 0x669) b.Append((char)('0' + n - 0x660));
            else if (n >= 0x6f0 && n <= 0x6f9) b.Append((char)('0' + n - 0x6f0));
            else if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.OtherSymbol or UnicodeCategory.Surrogate or UnicodeCategory.Format or UnicodeCategory.NonSpacingMark) b.Append(' ');
            else b.Append(rune.ToString());
        }
        var text = DisplayKey(b.ToString());
        text = System.Text.RegularExpressions.Regex.Replace(text, @"(?<!\S)(?:برج(?:\s*\d{1,2})?|فردایی|رو+ز|به\s*ر[وؤ]یت(?:\s*صفر)?|ر[وؤ]یت|به\s*روی[تیت](?:\s*صفر)?|تحویل\s+فوری|قابل\s+تحویل|آماده\s+تحویل|سند\s+آماده|با\s+کفی)(?!\S)", " ");
        return System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
    }

    private static DisplayIdentity NormalizeReferenceDisplay(string model, string trim, DisplayIdentity fallback)
    {
        var full = NormalizeReferenceText(model + " " + trim);
        var match = System.Text.RegularExpressions.Regex.Match(full, @"^(?:پژو\s*)?207(?=\s|$)\s*");
        if (match.Success)
        {
            var rest = full[match.Length..];
            rest = System.Text.RegularExpressions.Regex.Replace(rest, @"(?<!\S)هیدرو(?!\S)", "هیدرولیک");
            rest = System.Text.RegularExpressions.Regex.Replace(rest, @"(?<!\S)پانا(?!\S)", "پانوراما");
            rest = System.Text.RegularExpressions.Regex.Replace(rest, @"(?<!\S)دستی(?!\S)", "دنده");
            rest = System.Text.RegularExpressions.Regex.Replace(rest, @"(?<!\S)اتومات(?!\S)", "اتوماتیک");
            rest = System.Text.RegularExpressions.Regex.Replace(rest, @"^پانوراما (دنده|اتوماتیک)(?=\s|$)", "$1 پانوراما");
            return new("پژو 207", rest);
        }
        var cleanModel = NormalizeReferenceText(fallback.Model);
        var cleanTrim = NormalizeReferenceText(fallback.Trim);
        if (NormalizeReferenceText(model) == "دنا")
            cleanTrim = System.Text.RegularExpressions.Regex.Replace(cleanTrim, @"(?<!\S)6\s+دنده(?!\S)", "6 سرعته");
        return new(cleanModel.Length == 0 ? fallback.Model : cleanModel, cleanTrim);
    }

    internal static string CleanPublicLabel(string value)
    {
        var text = DisplayKey(value);
        text = System.Text.RegularExpressions.Regex.Replace(text,
            @"(?<!\S)(?:تکمیل\s+وجه(?:\s+شده)?|قابل(?:\s+تحویل)?|تحویل\s+فوری|آماده\s+تحویل|سند\s+آماده|به\s*ر[وؤ]یت(?:\s*صفر)?|ر[وؤ]یت|به\s*روی[تیت](?:\s*صفر)?|افشار|کفی|عصر\s+گل\s*ها|برج(?:\s*\d{1,2})?|فردایی)(?!\S)", " ");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"(?<=\d)\s*سرعته", " سرعته");
        return System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
    }

    private static DisplayIdentity CleanPublicDisplay(DisplayIdentity value)
        => new(CleanPublicLabel(value.Model), CleanPublicLabel(value.Trim));

    internal static string CanonicalReferenceIdentity(string model, string trim, int year, string condition = "Unknown")
    {
        // Use raw technical tokens, never catalog-derived shortening, for future comparisons.
        var identity = NormalizeReferenceDisplay(model, trim, new(model, trim));
        return JsonSerializer.Serialize(new[] { identity.Model, identity.Trim, year.ToString(CultureInfo.InvariantCulture), condition });
    }

    private static string LookupKey(string name) => name.Trim().Replace('ي', 'ی').Replace('ك', 'ک')
        .ToUpperInvariant();

    private static string ReferenceSlug(string model, string trim, string year, string? condition)
    {
        var identity = JsonSerializer.SerializeToUtf8Bytes(condition is null ? new[] { model, trim, year } : new[] { model, trim, year, condition });
        return "archive-" + Convert.ToHexStringLower(SHA256.HashData(identity));
    }

    private static bool IsLegacyMultiYearReference(string description)
    {
        if (string.IsNullOrWhiteSpace(description)) return false;
        try
        {
            using var document = JsonDocument.Parse(description);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("Type", out var type) && type.ValueKind == JsonValueKind.String &&
                type.GetString() == "TelegramPriceReference" &&
                root.TryGetProperty("CurrentYears", out var years) && years.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException) { return false; }
    }

    private static (string? Slug, bool ConditionAware) ReadReferenceSlug(string description)
    {
        if (string.IsNullOrWhiteSpace(description))
            return (null, false);
        try
        {
            using var document = JsonDocument.Parse(description);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("Type", out var type) && type.ValueKind == JsonValueKind.String &&
                type.GetString() == "TelegramPriceReference" &&
                root.TryGetProperty("ModelName", out var model) && model.ValueKind == JsonValueKind.String &&
                root.TryGetProperty("TipName", out var trim) && trim.ValueKind == JsonValueKind.String &&
                root.TryGetProperty("Year", out var year) && year.ValueKind is JsonValueKind.String or JsonValueKind.Number)
            {
                var condition = root.TryGetProperty("Condition", out var conditionField)
                        && conditionField.ValueKind == JsonValueKind.String
                    ? conditionField.GetString() : null;
                if (condition is not ("Zero" or "Used" or "Unknown")) condition = null;
                return (ReferenceSlug(root.TryGetProperty("IdentityModel", out var identityModel) && identityModel.ValueKind == JsonValueKind.String ? identityModel.GetString()! : model.GetString()!, root.TryGetProperty("IdentityTrim", out var identityTrim) && identityTrim.ValueKind == JsonValueKind.String ? identityTrim.GetString()! : trim.GetString()!, year.ToString(), condition), condition is not null);
            }
        }
        catch (JsonException)
        {
            // Manually entered descriptions may be plain text.
        }
        return (null, false);
    }
}


