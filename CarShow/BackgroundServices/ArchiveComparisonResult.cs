namespace CarShow.BackgroundServices;

public sealed record ArchiveComparisonResult
{
    public long? CompanyId { get; init; }
    public string? CompanyName { get; init; }
    public string? CatalogModelName { get; init; }
    public string Model { get; init; } = string.Empty;
    public string Trim { get; init; } = string.Empty;
    public int Year { get; init; }
    public int PersianYear { get; init; }
    public string Condition { get; init; } = "Unknown";
    public int? MinMileage { get; init; }
    public int? MaxMileage { get; init; }
    public int KnownMileageCount { get; init; }
    public int TotalCount { get; init; }
    public int ValidCount { get; init; }
    public int RemovedCount { get; init; }
    public decimal MedianPriceBillion { get; init; }
    public decimal? MinPriceBillion { get; init; }
    public decimal? MaxPriceBillion { get; init; }
    public decimal? ReferencePriceBillion { get; init; }
    public long? ReferencePriceToman { get; init; }
    public string Status { get; init; } = string.Empty;
    public int IndependentSourceCount { get; init; }
    public int AutomaticCount { get; init; }
    public int ManualCount { get; init; }
    public int UnresolvedTransmissionEvidenceCount { get; init; }
    public string Transmission { get; init; } = "Unknown";
    public string TransmissionSource { get; init; } = "Unknown";
    public string Color { get; init; } = "سفید";
    public string ColorSource { get; init; } = "DefaultWhite";
    public string[] AvailableColors { get; init; } = new[] { "سفید" };
    public int PeerGroupCount { get; init; }
    public decimal? PeerMinPriceBillion { get; init; }
    public decimal? PeerMaxPriceBillion { get; init; }
}

