using System.Text.Json;
using Microsoft.Extensions.Configuration;
using System.Data;
using Microsoft.Data.SqlClient;
using CarShow.ApplicationService.Contract.Dtos.CarDto;
using CarShow.ApplicationService.Contract.Dtos.CompanyDto;
using CarShow.ApplicationService.Contract.Dtos.ModelDto;
using CarShow.ApplicationService.Contract.Dtos.TipDto;
using CarShow.ApplicationService.Contract.IService;
using CarShow.Domain.IRepository;
using CarShow.Domain.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace CarShow.ApplicationService.Services
{
    public class CarService : ICarSErvicce
    {
        private readonly string connectionString;
        private readonly string imageDirectory;
        private readonly IBaseRepository<long, Car> carRepository;
        private readonly IBaseRepository<long, Tip> tipRepository;
        private readonly IBaseRepository<long, CarModel> carModelRepository;
        private readonly IBaseRepository<long, Company> companyRepository;

        public CarService(
            IBaseRepository<long, Car> carRepository,
            IBaseRepository<long, Tip> tipRepository,
            IBaseRepository<long, CarModel> carModelRepository,
            IBaseRepository<long, Company> companyRepository,
            IConfiguration configuration)
        {
            connectionString = configuration.GetConnectionString("CarShow") ?? throw new InvalidOperationException("CarShow connection string missing.");
            imageDirectory = GetImageDirectory(configuration);
            this.carRepository = carRepository;
            this.tipRepository = tipRepository;
            this.carModelRepository = carModelRepository;
            this.companyRepository = companyRepository;
        }

        public async Task<Result<object>> CreateCar(CreateCarDto dto)
        {
            var existingCar = await carRepository.GetAll()
                .FirstOrDefaultAsync(x => !x.IsDelete && x.CarModelId == dto.CarModelId && x.TipId == dto.TipId && x.Name == dto.Name);

            if (existingCar != null)
                return Result<object>.Failure("ماشین مورد نظر جهت ثبت در سیستم موجود می‌باشد");

            var imagePath = await SaveImageAsync(dto.ImageName);
            var car = new Car
            {
                Name = dto.Name,
                Description = dto.Description,
                ImageName = imagePath ?? string.Empty,
                IsDelete = false,
                CarModelId = dto.CarModelId,
                CompanyId = dto.CompanyId,
                TipId = dto.TipId
            };

            await carRepository.Create(car);
            await carRepository.SaveChanges();
            return Result<object>.Success(car, "ماشین مورد نظر با موفقیت ایجاد شد");
        }

        public async Task<string?> UpdateCarImage(long id, IFormFile image, string extension, CancellationToken cancellationToken)
        {
            var cars = carRepository.GetAll().Where(car => car.Id == id && !car.IsDelete);
            if (!await cars.AnyAsync(cancellationToken))
                return null;

            // Save the replacement before changing the existing car record.
            // If the database update fails, remove the newly uploaded file.
            var imagePath = await SaveImageAsync(image, extension, cancellationToken);
            if (imagePath is null)
                return null;

            try
            {
                var updated = await cars.ExecuteUpdateAsync(
                    setters => setters.SetProperty(car => car.ImageName, imagePath), cancellationToken);
                if (updated > 0)
                    return imagePath;
            }
            catch
            {
                DeleteImageIfExists(imagePath);
                throw;
            }

            DeleteImageIfExists(imagePath);
            return null;
        }

        public static string GetImageDirectory(IConfiguration? configuration = null)
        {
            var configured = configuration?["VehicleImages:Directory"];
            if (!string.IsNullOrWhiteSpace(configured))
                return Path.GetFullPath(configured);

            // Runflare mounts the existing persistent volume here. Local runs use wwwroot.
            const string persistentVolume = "/data/licensing";
            return Directory.Exists(persistentVolume)
                ? Path.Combine(persistentVolume, "vehicle-images")
                : Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "images", "cars");
        }

        private async Task<string?> SaveImageAsync(IFormFile? file, string? extension = null, CancellationToken cancellationToken = default)
        {
            if (file is null || file.Length == 0)
                return null;

            var uploadsFolder = imageDirectory;
            Directory.CreateDirectory(uploadsFolder);

            var uniqueFileName = $"{Guid.NewGuid()}{extension ?? Path.GetExtension(file.FileName)}";
            var filePath = Path.Combine(uploadsFolder, uniqueFileName);

            try
            {
                await using var stream = new FileStream(
                    filePath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    bufferSize: 81920, useAsync: true);
                await file.CopyToAsync(stream, cancellationToken);
            }
            catch
            {
                if (File.Exists(filePath))
                    File.Delete(filePath);
                throw;
            }

            return $"/images/cars/{uniqueFileName}";
        }

        private void DeleteImageIfExists(string imagePath)
        {
            var fileName = Path.GetFileName(imagePath);
            if (string.IsNullOrWhiteSpace(fileName))
                return;

            var path = Path.Combine(imageDirectory, fileName);
            if (File.Exists(path))
                File.Delete(path);
        }

        public async Task<Result<string>> DeleteCar(long id)
        {
            var car = await carRepository.GetById(id);
            if (car is null)
                return Result<string>.Failure("اتوموبیلی یافت نشد");

            await carRepository.Delete(car);
            await carRepository.SaveChanges();
            return Result<string>.Success("اتوموبیل با موفقیت حذف شد");
        }

        // The public list is derived from the exact approved references of the latest
        // completed Telegram scan, rather than from stale Cars.MarketPrice flags.
        private async Task<(List<CarDto> Rows, int ReferenceCount, int MissingCars)> LoadReferenceCars(
            float? minPrice, float? maxPrice, string? company, long? companyId, long? modelId, long offset = 0, int? limit = null, bool? domestic = null, long[]? familyIds = null)
        {
            // Cars is the source of truth for public visibility. Historical years
            // in Description are audit-only and must never reactivate stale prices.
            // Public company overrides must be applied BEFORE market/company filtering and
            // pagination. Do not write to Cars, Companies, or the archive/scan identity.
            var companyCandidates = await companyRepository.GetAll().AsNoTracking()
                .Where(c => !c.IsDelete)
                .Select(c => new { c.Id, c.Name }).ToListAsync();
            var companies = companyCandidates.Where(c => !string.IsNullOrWhiteSpace(c.Name))
                .ToDictionary(c => c.Id, c => c.Name);
            var saipaCompanyId = FindSaipaCompanyId(companies);
            if (companies.Count == 0) return (new List<CarDto>(), 0, 0);
            var eligibleCompanyIds = companies.Keys.ToArray();
            var eligibleCars = carRepository.GetAll().AsNoTracking()
                .Where(c => !c.IsDelete && c.IsReferenceApproved && c.Description != null && c.CompanyId.HasValue
                    && eligibleCompanyIds.Contains(c.CompanyId.Value)
                    && (!modelId.HasValue || c.CarModelId == modelId)
                    && (familyIds == null || (c.CarModelId.HasValue && familyIds.Contains(c.CarModelId.Value))));
            var approvedCars = await eligibleCars
                .OrderBy(c => c.Id)
                .Select(c => new
                {
                    c.Id, c.Name, c.Description, c.FactoryPrice, c.MarketPrice,
                    ImageName = c.CarModel != null && !c.CarModel.IsDelete && !string.IsNullOrWhiteSpace(c.CarModel.ImageName)
                    && (string.IsNullOrWhiteSpace(c.ImageName) || c.ImageName.StartsWith("/images/cars/model-"))
                        ? c.CarModel.ImageName ?? "" : c.ImageName,
                    c.SourceUrl, c.LastUpdated, c.CompanyId, c.CarModelId, c.TipId
                })
                .ToListAsync();

            if (approvedCars.Count == 0) return (new List<CarDto>(), 0, 0);

            var modelIds = approvedCars.Where(c => c.CarModelId.HasValue).Select(c => c.CarModelId!.Value).Distinct().ToArray();
            var tipIds = approvedCars.Where(c => c.TipId.HasValue).Select(c => c.TipId!.Value).Distinct().ToArray();
            var models = modelIds.Length == 0 ? new Dictionary<long, string>() : await carModelRepository.GetAll()
                .Where(c => modelIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Name);
            var tips = tipIds.Length == 0 ? new Dictionary<long, string>() : await tipRepository.GetAll()
                .Where(c => tipIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Name);


            var rows = new List<CarDto>();
            var totalCount = 0;
            foreach (var car in approvedCars)
            {
                if (!car.CompanyId.HasValue || string.IsNullOrWhiteSpace(companies.GetValueOrDefault(car.CompanyId.Value)))
                    continue;

                try
                {
                    using var doc = JsonDocument.Parse(car.Description);
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) continue;
                    var modelName = root.TryGetProperty("ModelName", out var modelNode) && modelNode.ValueKind == JsonValueKind.String
                        ? modelNode.GetString() ?? string.Empty
                        : car.CarModelId.HasValue ? models.GetValueOrDefault(car.CarModelId.Value, string.Empty) : string.Empty;
                    var catalogModelName = car.CarModelId.HasValue ? models.GetValueOrDefault(car.CarModelId.Value, string.Empty) : string.Empty;
                    var effectiveCompanyId = saipaCompanyId.HasValue && IsSainaModel(car.Name, modelName, catalogModelName)
                        ? saipaCompanyId.Value : car.CompanyId.Value;
                    var effectiveCompanyName = companies[effectiveCompanyId];
                    // Exclude Nissan from the public catalog only, before counting/paging.
                    // Archive comparisons and the stored approved references are untouched.
                    var identityModel = root.TryGetProperty("IdentityModel", out var identityNode) && identityNode.ValueKind == JsonValueKind.String
                        ? identityNode.GetString() : null;
                    if (IsExcludedNissan(effectiveCompanyName, car.Name, modelName, catalogModelName, identityModel))
                        continue;
                    var effectiveDomestic = IsDomesticBrand(effectiveCompanyName);
                    if ((companyId.HasValue && effectiveCompanyId != companyId.Value)
                        || (domestic.HasValue && effectiveDomestic != domestic.Value)
                        || (!string.IsNullOrWhiteSpace(company) && !string.Equals(effectiveCompanyName.Trim(), company.Trim(), StringComparison.OrdinalIgnoreCase)))
                        continue;

                    var references = new List<(string Year, decimal Price)>();
                    if (root.TryGetProperty("ReferencePriceToman", out _) &&
                        root.TryGetProperty("Year", out var sqlYear))
                    {
                        references.Add((sqlYear.ToString(), car.MarketPrice));
                    }
                    else if (root.TryGetProperty("CurrentYears", out var currentYears)
                        && currentYears.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var year in currentYears.EnumerateObject())
                        {
                            if (year.Value.ValueKind != JsonValueKind.Object || !year.Value.TryGetProperty("ReferencePriceBillion", out var priceNode)
                                || priceNode.ValueKind != JsonValueKind.Number
                                || !priceNode.TryGetDecimal(out var priceBillion)
                                || priceBillion <= 0) continue;
                            references.Add((year.Name, priceBillion * 1_000_000_000m));
                        }
                    }
                    else if (root.TryGetProperty("Year", out var yearNode)
                        && root.TryGetProperty("ReferencePriceBillion", out var priceNode)
                        && priceNode.ValueKind == JsonValueKind.Number
                        && priceNode.TryGetDecimal(out var priceBillion) && priceBillion > 0)
                    {
                        // Compatibility for cars approved before CurrentYears was added.
                        var year = yearNode.ToString();
                        if (!string.IsNullOrWhiteSpace(year))
                            references.Add((year, priceBillion * 1_000_000_000m));
                    }
    
                    // Once the requested page is full, only count eligible years.
                    // Ordering is irrelevant for rows that cannot be returned.
                    IEnumerable<(string Year, decimal Price)> orderedReferences =
                        limit.HasValue && rows.Count >= limit.Value
                            ? references
                            : references.OrderByDescending(r => r.Year, StringComparer.Ordinal);
                    foreach (var reference in orderedReferences)
                    {
                        if (!int.TryParse(reference.Year, out var manufacturingYear) ||
                            !(manufacturingYear is >= 1300 and <= 1499 or >= 1900 and <= 2099))
                            continue;
                        if ((minPrice.HasValue && reference.Price < (decimal)minPrice.Value)
                            || (maxPrice.HasValue && reference.Price > (decimal)maxPrice.Value))
                            continue;
                        var index = totalCount++;
                        if (index < offset || (limit.HasValue && rows.Count >= limit.Value)) continue;
                        rows.Add(new CarDto
                        {
                            Id = car.Id,
                            CarModelId = car.CarModelId,
                            CompanyId = effectiveCompanyId,
                            Name = car.Name,
                            carModeName = modelName,
                            tipName = root.TryGetProperty("TipName", out var tipName) && tipName.ValueKind == JsonValueKind.String ? tipName.GetString() ?? string.Empty : car.TipId.HasValue ? tips.GetValueOrDefault(car.TipId.Value, string.Empty) : string.Empty,
                            CompanyName = effectiveCompanyName,
                            StartDate = reference.Year,
                            Price = (float)reference.Price,
                            MarketPrice = reference.Price,
                            FactoryPrice = car.FactoryPrice,
                            ImageName = car.ImageName,
                            Description = car.Description,
                            Condition = root.TryGetProperty("Condition", out var condition) && condition.ValueKind == JsonValueKind.String
                                && condition.GetString() is "Zero" or "Used" ? condition.GetString() : "Unknown",
                            MinMileage = root.TryGetProperty("MinMileage", out var minMileage) && minMileage.ValueKind == JsonValueKind.Number && minMileage.TryGetInt32(out var minKm) && minKm > 0 ? minKm : null,
                            MaxMileage = root.TryGetProperty("MaxMileage", out var maxMileage) && maxMileage.ValueKind == JsonValueKind.Number && maxMileage.TryGetInt32(out var maxKm) && maxKm > 0 ? maxKm : null,
                            Transmission = root.TryGetProperty("Transmission", out var gearbox) && gearbox.ValueKind == JsonValueKind.String ? gearbox.GetString() : null,
                            TransmissionSource = root.TryGetProperty("TransmissionSource", out var gearboxSource) && gearboxSource.ValueKind == JsonValueKind.String ? gearboxSource.GetString() : null,
                            Color = root.TryGetProperty("Color", out var bodyColor) && bodyColor.ValueKind == JsonValueKind.String ? bodyColor.GetString() : null,
                            ColorSource = root.TryGetProperty("ColorSource", out var colorSource) && colorSource.ValueKind == JsonValueKind.String ? colorSource.GetString() : null,
                            AvailableColors = root.TryGetProperty("AvailableColors", out var availableColors) && availableColors.ValueKind == JsonValueKind.Array
                                ? availableColors.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray() : null,
                            SourceUrl = car.SourceUrl,
                            LastUpdated = car.LastUpdated,
                        });
                    }
                }
                catch (JsonException)
                {
                    // A malformed reference must not break the public list.
                    continue;
                }
            }
            // Resolve inherited photos only for rows actually returned to the caller.
            var missingImageIds = rows.Where(row => string.IsNullOrWhiteSpace(row.ImageName))
                .Select(row => row.Id).ToHashSet();
            if (missingImageIds.Count > 0)
            {
                var modelNamesByCar = approvedCars.Where(c => missingImageIds.Contains(c.Id))
                    .ToDictionary(c => c.Id, c => c.CarModelId.HasValue
                        ? models.GetValueOrDefault(c.CarModelId.Value) : null);
                var inheritedPhotos = await LoadJoinedModelPhotos(modelNamesByCar.Values);
                foreach (var row in rows.Where(row => missingImageIds.Contains(row.Id)))
                    row.ImageName = inheritedPhotos.GetValueOrDefault(
                        JoinedModelBase(modelNamesByCar.GetValueOrDefault(row.Id)), string.Empty);
            }
            return (rows, totalCount, 0);
        }

        // A numeric catalog model can be joined to the panorama roof label in archive text.
        // Resolve only its photo, keeping the approved reference and trim unchanged.
        private static string JoinedModelBase(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return string.Empty;
            var token = name.Trim().Split(' ', 2)[0];
            const string roof = "پانا";
            if (!token.EndsWith(roof, StringComparison.Ordinal)) return string.Empty;
            var prefix = token[..^roof.Length];
            return prefix.Length >= 2 && prefix.All(char.IsAsciiDigit) ? prefix : string.Empty;
        }

        private async Task<Dictionary<string, string>> LoadJoinedModelPhotos(IEnumerable<string?> modelNames)
        {
            var keys = modelNames.Select(JoinedModelBase).Where(k => k.Length > 0).Distinct().ToArray();
            if (keys.Length == 0) return new();
            var candidates = await carModelRepository.GetAll().AsNoTracking()
                .Where(m => !m.IsDelete && keys.Contains(m.Name))
                .Select(m => new { m.Name, m.ImageName }).ToListAsync();
            return candidates.GroupBy(m => m.Name)
                .Where(g => g.Count() == 1 && !string.IsNullOrWhiteSpace(g.First().ImageName))
                .ToDictionary(g => g.Key, g => g.First().ImageName!);
        }

        // Retain the original array response for existing clients.
        public async Task<List<CarDto>> GetAllCars(float? minPrice, float? maxPrice, string? company, int? pageSize = 10, int? pageNumber = 0, long? companyId = null, long? modelId = null)
        {
            var page = Math.Max(0, pageNumber.GetValueOrDefault());
            var size = Math.Clamp(pageSize.GetValueOrDefault(10), 1, 100);
            var (rows, _, _) = await LoadReferenceCars(minPrice, maxPrice, company, companyId, modelId, (long)page * size, size);
            return rows;
        }

        public Task<object> GetPagedReferenceCars(float? minPrice, float? maxPrice, string? company, int pageSize = 10, int pageNumber = 0, long? companyId = null, long? modelId = null) => GetMarketPage(null, minPrice, maxPrice, company, pageSize, pageNumber, companyId, modelId);

        public Task<object> GetMarketReferenceCars(bool domestic, float? minPrice, float? maxPrice, string? company, int pageSize, int pageNumber, long? companyId, long? modelId) => GetMarketPage(domestic, minPrice, maxPrice, company, pageSize, pageNumber, companyId, modelId);

        private async Task<object> GetMarketPage(bool? domestic, float? minPrice, float? maxPrice, string? company, int pageSize, int pageNumber, long? companyId, long? modelId)
        {
            var page = Math.Max(0, pageNumber);
            var size = Math.Clamp(pageSize, 1, 100);
            var offset = (long)page * size;
            var (rows, referenceCount, missingCars) = await LoadReferenceCars(minPrice, maxPrice, company, companyId, modelId, offset, size, domestic);
            return new
            {
                Items = rows,
                TotalCount = referenceCount,
                PageNumber = page,
                PageSize = size,
                TotalPages = (int)(((long)referenceCount + size - 1) / size),
                ApprovedReferenceCount = referenceCount,
                MissingCatalogMatches = missingCars
            };
        }

        private static string NormalizePublicBrand(string name) =>
            new string(name.Normalize(System.Text.NormalizationForm.FormKC)
                .Replace('ي', 'ی').Replace('ى', 'ی').Replace('ك', 'ک')
                .Where(c => !char.IsWhiteSpace(c) && c != '\u200c' && c != '\u200d' && c != '-').ToArray()).ToLowerInvariant();

        private static bool IsDomesticBrand(string name) =>
            NormalizePublicBrand(name) is "ایرانخودرو" or "سایپا" or "پارسخودرو" or "ikco" or "irankhodro" or "saipa" or "parskhodro";

        private static long? FindSaipaCompanyId(IReadOnlyDictionary<long, string> companies) =>
            companies.Where(c => NormalizePublicBrand(c.Value) is "سایپا" or "saipa")
                .OrderBy(c => NormalizePublicBrand(c.Value) == "سایپا" ? 0 : 1)
                .ThenBy(c => c.Key).Select(c => (long?)c.Key).FirstOrDefault();

        // Match a model name, not a random mention elsewhere in an advertisement.
        private static bool IsSainaModel(params string?[] names) =>
            names.Any(value => System.Text.RegularExpressions.Regex.IsMatch(
                System.Text.RegularExpressions.Regex.Replace((value ?? "").Normalize(System.Text.NormalizationForm.FormKC)
                    .Replace('ي', 'ی').Replace('ى', 'ی').Replace('ك', 'ک'), @"[\s\u200c\u200d-]+", " ").Trim(),
                @"^(?:(?:سایپا|saipa|پارس\s*خودرو|pars\s*khodro)\s*)?(?:ساینا|saina)(?:\s|$)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant));

        // Public visibility rule: all Nissan vehicles (including Zamyad's Nissan pickups).
        // Match brand/model identities, not arbitrary notes such as "معاوضه با نیسان".
        private static bool IsExcludedNissan(string? company, params string?[] models)
        {
            static string NormalizeLabel(string? value) =>
                System.Text.RegularExpressions.Regex.Replace((value ?? "").Normalize(System.Text.NormalizationForm.FormKC)
                    .Replace('ي', 'ی').Replace('ى', 'ی').Replace('ك', 'ک'), @"[\s\u200c\u200d-]+", " ").Trim();
            const System.Text.RegularExpressions.RegexOptions options =
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant;

            // Brand may be entered in Persian/English or with a company prefix.
            if (System.Text.RegularExpressions.Regex.IsMatch(NormalizeLabel(company),
                @"^(?:(?:شرکت|company)\s+)?(?:نیسان|nissan)", options))
                return true;

            foreach (var value in models)
            {
                var name = NormalizeLabel(value);
                if (System.Text.RegularExpressions.Regex.IsMatch(name,
                    @"^(?:(?:زامیاد|zamyad|سایپا|saipa|پارس\s*خودرو|pars\s*khodro|وانت|پیکاپ|pickup|پیک\s*آپ)\s*)*(?:نیسان|nissan)", options))
                    return true;

                // Some imported Nissans have no brand in their public model name.
                // Keep generic pickup/other brands and unrelated mentions intact.
                if (System.Text.RegularExpressions.Regex.IsMatch(name,
                    @"^(?:[اآ]لتیما|altima|ماکسیما|maxima|پاترول|patrol|مورانو|murano|جوک|juke|قشقایی|qashqai|ایکس\s*تریل|اکس\s*تریل|x\s*trail|سانی|sunny|سنترا|sentra|سیلفی|sylphy|تییدا|tiida|تیانا|تینا|teana|ariya|کیکس|kicks|ناوارا|navara|پث\s*فایندر|pathfinder|روگ|rogue|فرانتیر|frontier|leaf)(?=\s|$|[,،()])", options))
                    return true;
            }
            return false;
        }

        public async Task<object> GetReferenceFamilies(bool domestic)
        {
            var (rows, _, _) = await LoadReferenceCars(null, null, null, null, null, domestic: domestic);
            var catalog = await carModelRepository.GetAll().AsNoTracking().Where(x => !x.IsDelete)
                .Select(x => new { x.Id, x.Name }).ToListAsync();
            var names = catalog.ToDictionary(x => x.Id, x => x.Name);
            static string Key(string value) => System.Text.RegularExpressions.Regex.Replace(value.Normalize()
                .Replace('ي','ی').Replace('ك','ک').Replace('\u200c',' ').Trim().ToLowerInvariant(), @"\s+", " ");
            var candidates = catalog.Select(x => Key(x.Name)).Where(x => x.Length > 0).Distinct().OrderBy(x => x.Length).ToArray();
            var groups = rows.Where(x => x.CompanyId.HasValue && x.CarModelId.HasValue)
                .GroupBy(x => {
                    var name = Key(names.GetValueOrDefault(x.CarModelId!.Value, x.carModeName));
                    var family = candidates.FirstOrDefault(c => name == c || name.StartsWith(c + " ", StringComparison.Ordinal)) ?? name;
                    if (System.Text.RegularExpressions.Regex.IsMatch(name, @"^(?:پژو\s*)?(?:207|۲۰۷|٢٠٧)(?:\s|$)")) family = "پژو ۲۰۷";
                    return new { x.CompanyId, Family = family };
                })
                .Select(g => new { g.Key.CompanyId, Company = g.First().CompanyName, Title = g.Key.Family,
                    ModelIds = g.Select(x => x.CarModelId!.Value).Distinct().OrderBy(x => x).ToArray(),
                    Count = g.Count(), Cars = g.Take(8).ToArray() })
                .OrderBy(x => x.Company).ThenBy(x => x.Title).ToArray();
            return groups;
        }

        public async Task<object> GetFamilyReferences(bool domestic, long[] modelIds, long companyId, int pageSize, int pageNumber, float? minPrice, float? maxPrice)
        {
            var size = Math.Clamp(pageSize, 1, 100);
            var page = Math.Max(0, pageNumber);
            var (rows, count, missing) = await LoadReferenceCars(minPrice, maxPrice, null, companyId, null, (long)page * size, size, domestic, modelIds);
            return new { Items = rows, TotalCount = count, PageNumber = page, PageSize = size, TotalPages = (int)(((long)count + size - 1) / size), ApprovedReferenceCount = count, MissingCatalogMatches = missing };
        }

        public Task<object> GetReferenceFilters() => GetMarketFilters(null);
        public Task<object> GetMarketReferenceFilters(bool domestic) => GetMarketFilters(domestic);
        private async Task<object> GetMarketFilters(bool? domestic)
        {
            var (visibleRows, _, _) = await LoadReferenceCars(null, null, null, null, null, domestic: domestic);
            var visibleIds = visibleRows.Select(x => x.Id).Distinct().ToArray();
            var cars = carRepository.GetAll().Where(c => !c.IsDelete && c.IsReferenceApproved && visibleIds.Contains(c.Id));
            // Filter options must use the same effective company IDs as family/list responses.
            var companies = visibleRows.Where(row => row.CompanyId.HasValue)
                .GroupBy(row => row.CompanyId!.Value)
                .Select(group => new { Id = group.Key, Name = group.First().CompanyName })
                .OrderBy(c => c.Name).ThenBy(c => c.Id).ToList();
            var models = await carModelRepository.GetAll().Where(c => !c.IsDelete && cars.Any(x => x.CarModelId == c.Id))
                .OrderBy(c => c.Name).Select(c => new { c.Id, c.Name }).ToListAsync();
            return new { Companies = companies, Models = models };
        }

        public async Task<GetCarForCreateDto> GetCarInfoForCreate()
        {
            var companies = await companyRepository.GetAll()
                .Where(x => !x.IsDelete)
                .Select(x => new CompanyDto { Name = x.Name }).ToListAsync();
            var models = await carModelRepository.GetAll()
                .Where(x => !x.IsDelete)
                .Select(x => new ModelDto { Name = x.Name }).ToListAsync();
            var tips = await tipRepository.GetAll()
                .Where(x => !x.IsDelete)
                .Select(x => new TipDto { Name = x.Name }).ToListAsync();

            return new GetCarForCreateDto
            {
                Companys = companies,
                Models = models,
                Tips = tips
            };
        }

        public async Task<GetCarForUpdateDto> GetCarInfoForUpdate(long carId)
        {
            var car = await carRepository.GetById(carId);
            if (car is null)
                throw new Exception("اتوموبیلی یافت نشد");

            var companies = await companyRepository.GetAll().Where(x => !x.IsDelete).Select(x => new CompanyDto { Name = x.Name }).ToListAsync();
            var models = await carModelRepository.GetAll().Where(x => !x.IsDelete).Select(x => new ModelDto { Name = x.Name }).ToListAsync();
            var tips = await tipRepository.GetAll().Where(x => !x.IsDelete).Select(x => new TipDto { Name = x.Name }).ToListAsync();

            return new GetCarForUpdateDto
            {
                Companys = companies,
                Models = models,
                Tips = tips,
                dto = new UpdateCarDto
                {
                    Description = car.Description,
                    ImageName = car.ImageName,
                    IsDelete = car.IsDelete,
                    Name = car.Name,
                    Price = (float)car.MarketPrice
                }
            };
        }

        public async Task<Result<object>> UpdateCar(UpdateCarDto dto)
        {
            var car = await carRepository.GetById(dto.Id);
            if (car is null || car.IsDelete)
                return Result<object>.Failure("اتوموبیلی یافت نشد");

            if (car.IsReferenceApproved &&
                ((dto.CarModelId.HasValue && dto.CarModelId != car.CarModelId)
                 || (dto.TipId.HasValue && dto.TipId != car.TipId)))
                return Result<object>.Failure("مدل و تیپ خودروی مرجع را نمی‌توان بدون اسکن مجدد تغییر داد");

            string? newImagePath = null;
            if (dto.Image is { Length: > 0 } image)
            {
                if (image.Length < 12 || image.Length > 8 * 1024 * 1024)
                    return Result<object>.Failure("حجم عکس باید کمتر از ۸ مگابایت باشد");

                var header = new byte[12];
                await using (var input = image.OpenReadStream())
                    await input.ReadExactlyAsync(header);
                var extension = header switch
                {
                    [0xff, 0xd8, 0xff, ..] => ".jpg",
                    [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, ..] => ".png",
                    [0x52, 0x49, 0x46, 0x46, _, _, _, _, 0x57, 0x45, 0x42, 0x50] => ".webp",
                    _ => null
                };
                if (extension is null)
                    return Result<object>.Failure("فرمت تصویر پشتیبانی نمی‌شود");
                newImagePath = await SaveImageAsync(image, extension);
            }

            try
            {
                car.Name = dto.Name;
                if (!car.IsReferenceApproved)
                {
                    car.MarketPrice = (decimal)dto.Price;
                    car.Description = dto.Description;
                    if (dto.CarModelId.HasValue) car.CarModelId = dto.CarModelId;
                    if (dto.TipId.HasValue) car.TipId = dto.TipId;
                    if (dto.CompanyId.HasValue) car.CompanyId = dto.CompanyId;
                }

                // Never accept a client-supplied image path when replacing an image.
                if (newImagePath is not null)
                    car.ImageName = newImagePath;
                else if (!string.IsNullOrWhiteSpace(dto.ImageName))
                    car.ImageName = dto.ImageName;

                await carRepository.Update(car);
                await carRepository.SaveChanges();
                return Result<object>.Success(car, "ویرایش اتوموبیل مورد نظر با موفقیت انجام شد");
            }
            catch
            {
                if (newImagePath is not null)
                    DeleteImageIfExists(newImagePath);
                throw;
            }
        }

        private static string ReadReferenceField(string description, string field)
        {
            try
            {
                using var document = JsonDocument.Parse(description);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("Type", out var type) &&
                    type.ValueKind == JsonValueKind.String &&
                    type.GetString() == "TelegramPriceReference" &&
                    root.TryGetProperty(field, out var value) &&
                    value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                    return value.ToString();
            }
            catch (JsonException) { }
            return string.Empty;
        }

        private static string? ReferenceOptionalField(string description, string field)
        {
            if (string.IsNullOrWhiteSpace(description)) return null;
            var value = ReadReferenceField(description, field);
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }

        private static string[]? ReferenceColorArray(string description)
        {
            if (string.IsNullOrWhiteSpace(description)) return null;
            try
            {
                using var document = JsonDocument.Parse(description);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("Type", out var type) && type.GetString() == "TelegramPriceReference" &&
                    root.TryGetProperty("AvailableColors", out var colors) && colors.ValueKind == JsonValueKind.Array)
                    return colors.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String)
                        .Select(x => x.GetString()!).ToArray();
            }
            catch (JsonException) { }
            return null;
        }

        public async Task<Result<CarDto>> GetCarDetail(long carId)
        {
            var car = await carRepository.GetAll()
                .Include(x => x.Tip)
                .Include(x => x.Company)
                .Include(x => x.CarModel)
                .FirstOrDefaultAsync(x => x.Id == carId && !x.IsDelete && x.IsReferenceApproved);

            if (car is null)
                return Result<CarDto>.Failure("اتومبیلی یافت نشد");

            CarDetailsDto? details = null;
            if (!string.IsNullOrWhiteSpace(car.Description))
            {
                try
                {
                    details = JsonSerializer.Deserialize<CarDetailsDto>(car.Description);
                }
                catch (JsonException)
                {
                    // Older manually entered descriptions are plain text.
                }
            }

            var result = new CarDto
            {
                Id = car.Id,
                            CarModelId = car.CarModelId,
                            CompanyId = car.CompanyId,
                carModeName = car.CarModel?.Name ?? ReadReferenceField(car.Description, "ModelName"),
                CompanyName = car.Company?.Name ?? string.Empty,
                Description = details?.Description ?? car.Description,
                Details = details,
                ImageName = car.CarModel is { IsDelete: false } model && !string.IsNullOrWhiteSpace(model.ImageName)
                    && (string.IsNullOrWhiteSpace(car.ImageName) || car.ImageName.StartsWith("/images/cars/model-", StringComparison.Ordinal))
                    ? model.ImageName ?? string.Empty : car.ImageName,
                Name = car.Name,
                Price = (float)car.MarketPrice,
                MarketPrice = car.MarketPrice,
                FactoryPrice = car.FactoryPrice,
                SourceUrl = car.SourceUrl,
                LastUpdated = car.LastUpdated,
                tipName = car.Tip?.Name ?? ReadReferenceField(car.Description, "TipName"),
                StartDate = ReadReferenceField(car.Description, "Year"),
                Condition = ReferenceOptionalField(car.Description, "Condition") is "Zero" or "Used" ? ReferenceOptionalField(car.Description, "Condition") : "Unknown",
                MinMileage = int.TryParse(ReadReferenceField(car.Description, "MinMileage"), out var minKm) && minKm > 0 ? minKm : null,
                MaxMileage = int.TryParse(ReadReferenceField(car.Description, "MaxMileage"), out var maxKm) && maxKm > 0 ? maxKm : null,
                Transmission = ReferenceOptionalField(car.Description, "Transmission"),
                TransmissionSource = ReferenceOptionalField(car.Description, "TransmissionSource"),
                Color = ReferenceOptionalField(car.Description, "Color"),
                ColorSource = ReferenceOptionalField(car.Description, "ColorSource"),
                AvailableColors = ReferenceColorArray(car.Description)
            };

            if (IsSainaModel(result.Name, result.carModeName, ReadReferenceField(car.Description, "ModelName")))
            {
                var companies = await companyRepository.GetAll().AsNoTracking()
                    .Where(c => !c.IsDelete && !string.IsNullOrWhiteSpace(c.Name))
                    .ToDictionaryAsync(c => c.Id, c => c.Name);
                if (FindSaipaCompanyId(companies) is long saipaId)
                {
                    result.CompanyId = saipaId;
                    result.CompanyName = companies[saipaId];
                }
            }

            if (IsExcludedNissan(result.CompanyName, result.Name, result.carModeName,
                ReadReferenceField(car.Description, "ModelName"), ReadReferenceField(car.Description, "IdentityModel")))
                return Result<CarDto>.Failure("اتومبیلی یافت نشد");

            if (string.IsNullOrWhiteSpace(result.ImageName))
            {
                var photos = await LoadJoinedModelPhotos(new[] { car.CarModel?.Name });
                result.ImageName = photos.GetValueOrDefault(JoinedModelBase(car.CarModel?.Name), string.Empty);
            }
            return Result<CarDto>.Success(result);
        }
    }
}
