namespace CarShow.Domain.Models
{
    public class Car : BaseEntity<long>
    {
        public const string CatalogSlugPrefix = "catalog-";

        // Existing Telegram rows may not have a company. Keep those rows intact
        // while the pre-Telegram listing selects only catalog cars.
        public long? CompanyId { get; set; }
        public long? CarModelId { get; set; }
        public long? TipId { get; set; }

        public string Name { get; set; } = string.Empty;
        public string Slug { get; set; } = string.Empty;
        public string ImageName { get; set; } = string.Empty;
        public bool IsReferenceApproved { get; set; }
        public string Description { get; set; } = string.Empty;

        public decimal MarketPrice { get; set; }
        public decimal FactoryPrice { get; set; }

        public string SourceUrl { get; set; } = string.Empty;
        public DateTime LastUpdated { get; set; }

        public Company? Company { get; set; }
        public CarModel? CarModel { get; set; }
        public Tip? Tip { get; set; }
    }
}
