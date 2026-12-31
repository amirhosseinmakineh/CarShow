using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace CarShow.BackgroundServices;

public sealed record LivePriceRow(string Model, string Trim, int Year, int PersianYear,
    long PriceToman, int SampleCount, int IndependentSources, string? Company);
public sealed record LivePriceResult(DateTimeOffset CheckedAt, int SuccessfulChannels, int FailedChannels,
    IReadOnlyList<LivePriceRow> Prices);

public sealed partial class TelegramScanService
{
    // Only the source of the existing SQL algorithm changes. Its intermediate #tables
    // are scoped to this SQL session; no application table is inserted/updated.
    internal static string LiveArchiveComparisonSql(string sql)
    {
        const string source = "FROM dbo.TelegramRawArchiveSnapshots";
        var first = sql.IndexOf(source, StringComparison.Ordinal);
        if (first < 0 || first != sql.LastIndexOf(source, StringComparison.Ordinal))
            throw new InvalidOperationException("The scan archive input must be unique.");
        return sql.Replace(source, """
            FROM OPENJSON(@LiveArchive) WITH
            (Id bigint, ChannelUsername nvarchar(128), TelegramMessageId bigint,
             CollectedAt datetimeoffset, Metadata nvarchar(max) AS JSON)
            """, StringComparison.Ordinal);
    }

    public async Task<LivePriceResult> LookupLivePriceAsync(string query, CancellationToken ct)
    {
        var checkedAt = DateTimeOffset.UtcNow;
        var posts = new System.Collections.Concurrent.ConcurrentBag<TelegramRawArchiveWorker.RawPost>();
        var successes = 0;
        var failures = 0;
        using var limit = new SemaphoreSlim(3);
        await Task.WhenAll(TelegramRawArchiveWorker.Channels.Select(async channel =>
        {
            await limit.WaitAsync(ct);
            try
            {
                var messages = await TelegramRawArchiveWorker.FetchChannelAsync(channel, checkedAt.AddHours(-24), checkedAt, ct);
                foreach (var post in messages) posts.Add(post);
                Interlocked.Increment(ref successes);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                Interlocked.Increment(ref failures);
                _logger.LogWarning(ex, "Live Telegram lookup failed for {Channel}", channel);
            }
            finally { limit.Release(); }
        }));
        if (successes == 0) throw new InvalidOperationException("Telegram is unavailable.");
        var catalog = await _db.Catalog.AsNoTracking().Where(x => !x.IsDelete)
            .Select(x => new { x.CarName, x.TrimName }).Distinct().ToListAsync(ct);
        var models = catalog.Where(x => !string.IsNullOrWhiteSpace(x.CarName))
            .Select(x => (Model: x.CarName, Trim: x.TrimName ?? "")).ToArray();
        // Keep all models for the production cross-model/peer validation. Filter only after pricing.
        var payloads = posts.DistinctBy(x => (x.Username, x.MessageId))
            .OrderBy(x => x.Username, StringComparer.Ordinal).ThenBy(x => x.MessageId)
            .Select((post, index) =>
            {
                ct.ThrowIfCancellationRequested();
                return new { Id = (long)index + 1, ChannelUsername = post.Username,
                    TelegramMessageId = post.MessageId, CollectedAt = checkedAt,
                    Metadata = ParserService.ExtractArchiveWithCatalog(post.Text, models) };
            }).Where(x => x.Metadata.Version == 2 && x.Metadata.Vehicles.Count > 0).ToArray();
        var rows = await CompareLiveArchiveAsync(query, JsonSerializer.Serialize(payloads), ct);
        return new LivePriceResult(checkedAt, successes, failures, rows);
    }

    internal async Task<IReadOnlyList<LivePriceRow>> CompareLiveArchiveAsync(string query, string archiveJson, CancellationToken ct)
    {
        var (groups, _) = await ExecuteArchiveComparisonAsync(ct, archiveJson);
        var approved = ConsolidateReferenceGroups(groups.Where(x => x.Status == ApprovedStatus &&
            x.ReferencePriceToman is > 0 && x.ReferencePriceBillion is > 0)).Rows;
        var catalogRows = await _db.Catalog.AsNoTracking().Where(x => !x.IsDelete)
            .Select(x => new { x.CarName, x.TrimName }).ToListAsync(ct);
        var catalog = catalogRows.GroupBy(x => DisplayKey(x.CarName)).ToDictionary(g => g.Key,
            g => g.Select(x => DisplayKey(x.TrimName)).Where(x => x.Length > 0).Distinct().ToArray());
        var noise = LearnDisplayNoise(groups, catalog);
        return approved.Select(row =>
        {
            var display = CleanPublicDisplay(NormalizeReferenceDisplay(row.Model, row.Trim, ResolveDisplay(row, catalog, noise)));
            return (Row: row, Display: display);
        }).Where(x => LiveMatches(query, x.Row, x.Display.Model + " " + x.Display.Trim))
        .OrderBy(x => x.Display.Model).ThenBy(x => x.Display.Trim).ThenByDescending(x => x.Row.Year)
        .Take(100).Select(x => new LivePriceRow(x.Display.Model, x.Display.Trim, x.Row.Year, x.Row.PersianYear,
            x.Row.ReferencePriceToman!.Value, x.Row.ValidCount, x.Row.IndependentSourceCount, x.Row.CompanyName)).ToArray();
    }

    internal static bool LiveMatches(string query, ArchiveComparisonResult row, string display)
    {
        static string Normalize(string value) => Regex.Replace(
            ParserService.CatalogNormalize(value), @"(?<!\S)اتومات(?!\S)", "اتوماتیک");
        var required = Normalize(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (required.Length == 0) return false;
        var actual = Normalize(string.Join(" ", display, row.Model, row.Trim, row.CatalogModelName,
            row.CompanyName, row.Year.ToString(CultureInfo.InvariantCulture), row.PersianYear.ToString(CultureInfo.InvariantCulture)))
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        return required.All(actual.Contains);
    }
}
