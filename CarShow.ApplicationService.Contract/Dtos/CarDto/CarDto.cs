namespace CarShow.ApplicationService.Contract.Dtos.CarDto
{
    public record CarDto
    {
        public long Id { get; set; }
        public long? CarModelId { get; set; }
        public long? CompanyId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string carModeName { get; set; } = string.Empty;
        public string StartDate { get; set; } = string.Empty;
        public float Price { get; set; }
        public decimal MarketPrice { get; set; }
        public decimal FactoryPrice { get; set; }
        public string ImageName { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string SourceUrl { get; set; } = string.Empty;
        public DateTime LastUpdated { get; set; }
        public string tipName { get; set; } = string.Empty;
        public string? Condition { get; set; }
        public int? MinMileage { get; set; }
        public int? MaxMileage { get; set; }
        public string? Transmission { get; set; }
        public string? TransmissionSource { get; set; }
        public string? Color { get; set; }
        public string? ColorSource { get; set; }
        public string[]? AvailableColors { get; set; }
        public string CompanyName { get; set; } = string.Empty;
        public CarDetailsDto? Details { get; set; }
    }
}
