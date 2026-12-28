using System.Text.Json;
using CarShow.ApplicationService.Services;
using CarShow.Domain.Models;
using CarShow.Infrastracture.Context;
using CarShow.Infrastracture.Repository;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

internal static class PublicMarketChecks
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new CarShowContext(new DbContextOptionsBuilder<CarShowContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        db.Companies.AddRange(
            new Company { Id = 1, Name = "ایران خودرو" },
            new Company { Id = 2, Name = "سایپا" },
            new Company { Id = 3, Name = "پارس‌خودرو" },
            new Company { Id = 4, Name = "کیا" },
            new Company { Id = 5, Name = "Pars Khodro" });
        db.CarModels.AddRange(
            new CarModel { Id = 11, Name = "تارا" },
            new CarModel { Id = 12, Name = "ساینا" },
            new CarModel { Id = 13, Name = "سهند" },
            new CarModel { Id = 14, Name = "سراتو" },
            new CarModel { Id = 15, Name = "کوییک" });
        Car Row(long id, long companyId, long modelId, string model, string name, decimal price, bool approved = true, bool deleted = false) => new()
        {
            Id = id, CompanyId = companyId, CarModelId = modelId, Name = name,
            Slug = "archive-market-test-" + id, IsReferenceApproved = approved, IsDelete = deleted,
            MarketPrice = price, ImageName = "/images/cars/test.jpg",
            Description = JsonSerializer.Serialize(new { Type = "TelegramPriceReference", ModelName = model, Year = "2026", ReferencePriceToman = price })
        };
        // Include misplaced Saina rows, actual Pars Khodro cars, and unaffected foreign/domestic cars.
        db.Cars.AddRange(
            Row(101, 1, 11, "تارا", "تارا v4", 4100000000m),
            Row(102, 4, 12, "ساینا", "ساینا s", 1990000000m),
            Row(103, 3, 12, "سایپا ساینا", "سایپا ساینا دوگانه", 2010000000m),
            Row(104, 3, 13, "سهند", "سهند s", 2300000000m),
            Row(105, 4, 14, "سراتو", "سراتو", 6500000000m),
            Row(106, 5, 15, "کوییک", "کوییک gx", 1900000000m),
            Row(107, 2, 12, "ساینا", "ساینا اتوماتیک", 2100000000m),
            Row(108, 4, 12, "ساینا", "ساینا ردشده", 1m, approved: false),
            Row(109, 4, 12, "ساینا", "ساینا حذف‌شده", 1m, deleted: true));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:CarShow"] = "Data Source=:memory:",
            ["VehicleImages:Directory"] = Path.GetTempPath()
        }).Build();
        var service = new CarService(new BaseRepository<long, Car>(db), new BaseRepository<long, Tip>(db),
            new BaseRepository<long, CarModel>(db), new BaseRepository<long, Company>(db), config);
        static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);
        static long[] Ids(JsonElement page) => page.GetProperty("Items").EnumerateArray().Select(row => row.GetProperty("Id").GetInt64()).ToArray();
        static int Count(JsonElement page) => page.GetProperty("TotalCount").GetInt32();

        var all = Json(await service.GetPagedReferenceCars(null, null, null, 100, 0));
        var domestic = Json(await service.GetMarketReferenceCars(true, null, null, null, 100, 0, null, null));
        var foreign = Json(await service.GetMarketReferenceCars(false, null, null, null, 100, 0, null, null));
        check(Count(all) == 7 && Count(domestic) == 6 && Count(foreign) == 1, "Public market counts remain exhaustive; Pars Khodro and Saina are domestic");
        check(Ids(domestic).SequenceEqual(new long[] {101,102,103,104,106,107}) && Ids(foreign).SequenceEqual(new long[]{105}), "Domestic/foreign pages classify exact reference rows");
        check(Ids(all).Intersect(new long[]{108,109}).Count() == 0, "Classification never reactivates rejected or deleted cars");

        var saipa = Json(await service.GetMarketReferenceCars(true, null, null, null, 100, 0, 2, null));
        check(Count(saipa) == 3 && Ids(saipa).SequenceEqual(new long[]{102,103,107})
            && saipa.GetProperty("Items").EnumerateArray().All(row => row.GetProperty("CompanyId").GetInt64() == 2 && row.GetProperty("CompanyName").GetString() == "سایپا"),
            "Saina effective company, ID and company filter all resolve to Saipa");
        var pars = Json(await service.GetMarketReferenceCars(true, null, null, null, 100, 0, 3, null));
        check(Count(pars) == 1 && Ids(pars).SequenceEqual(new long[]{104}), "Saina no longer appears in the Pars Khodro company filter");
        var saipaByName = Json(await service.GetMarketReferenceCars(true, null, null, "سایپا", 100, 0, null, null));
        check(Ids(saipaByName).SequenceEqual(Ids(saipa)), "Company-name filter uses the same projected company");

        var first = Json(await service.GetFamilyReferences(true, new long[]{12}, 2, 2, 0, null, null));
        var second = Json(await service.GetFamilyReferences(true, new long[]{12}, 2, 2, 1, null, null));
        check(Count(first) == 3 && Count(second) == 3 && Ids(first).Concat(Ids(second)).SequenceEqual(Ids(saipa)), "Family links and pagination retain all Saina rows without duplicates");
        var domesticFamilies = Json(await service.GetReferenceFamilies(true));
        var foreignFamilies = Json(await service.GetReferenceFamilies(false));
        check(domesticFamilies.EnumerateArray().Any(g => g.GetProperty("CompanyId").GetInt64() == 2 && g.GetProperty("Count").GetInt32() == 3)
            && foreignFamilies.EnumerateArray().All(g => g.GetProperty("CompanyId").GetInt64() == 4 && g.GetProperty("Count").GetInt32() == 1),
            "Homepage/mega-menu families use effective companies and categories");
        var domesticFilters = Json(await service.GetMarketReferenceFilters(true));
        var foreignFilters = Json(await service.GetMarketReferenceFilters(false));
        check(domesticFilters.GetProperty("Companies").EnumerateArray().Select(c => c.GetProperty("Id").GetInt64()).Order().SequenceEqual(new long[]{1,2,3,5})
            && foreignFilters.GetProperty("Companies").EnumerateArray().Select(c => c.GetProperty("Id").GetInt64()).SequenceEqual(new long[]{4}),
            "Public filter options match projected company IDs, including Pars Khodro aliases");

        var detail = Json(await service.GetCarDetail(102));
        var detailData = detail.GetProperty("Data");
        check(detailData.GetProperty("CompanyId").GetInt64() == 2 && detailData.GetProperty("CompanyName").GetString() == "سایپا", "Saina detail agrees with list and family company");
        check(detailData.GetProperty("MarketPrice").GetDecimal() == 1990000000m && detailData.GetProperty("StartDate").GetString() == "2026", "Price and raw model year remain unchanged");
        check(await db.Cars.AsNoTracking().CountAsync() == 9
            && (await db.Cars.AsNoTracking().SingleAsync(c => c.Id == 102)).CompanyId == 4
            && (await db.Cars.AsNoTracking().SingleAsync(c => c.Id == 103)).CompanyId == 3,
            "Public classification does not modify scan rows, stored companies, or row counts");
        // Add hidden Nissan rows before the visible IDs to prove exclusion happens before paging.
        // Nissan may be stored under its own company, Zamyad, or an importer.
        db.Companies.AddRange(
            new Company { Id = 6, Name = "نیسان" },
            new Company { Id = 7, Name = "زامیاد" },
            new Company { Id = 8, Name = "جهان نوین آریا" },
            new Company { Id = 9, Name = "NISSAN" });
        db.CarModels.AddRange(
            new CarModel { Id = 16, Name = "نیسان دوگانه" },
            new CarModel { Id = 17, Name = "التیما" },
            new CarModel { Id = 18, Name = "وانت" },
            new CarModel { Id = 19, Name = "پادرا" },
            new CarModel { Id = 20, Name = "مورانو" },
            new CarModel { Id = 21, Name = "جک t9" },
            new CarModel { Id = 22, Name = "آریا" });
        db.Cars.AddRange(
            Row(91, 6, 16, "نیسان دوگانه", "نیسان دوگانه ex", 2870000000m),
            Row(92, 7, 16, "نیسان تکسوز", "زامیاد نیسان تکسوز", 2770000000m),
            Row(93, 8, 17, "التیما", "التیما فول", 8000000000m),
            Row(94, 9, 18, "مدل آزمایشی", "مدل آزمایشی", 8000000000m),
            Row(95, 8, 18, "ایکس تریل", "Nissan X-Trail", 7900000000m),
            Row(96, 7, 18, "وانت", "نيسان‌دوگانه", 2800000000m),
            Row(97, 8, 18, "نیسان التیما", "مدل آزمایشی", 7800000000m),
            Row(98, 8, 20, "مدل آزمایشی", "مدل آزمایشی", 7500000000m),
            Row(99, 7, 18, "وانت", "نیساندوگانه", 2700000000m),
            Row(110, 7, 19, "پادرا", "زامیاد پادرا پلاس", 2000000000m),
            Row(111, 4, 21, "جک t9", "جک t9 معاوضه با نیسان", 8800000000m),
            Row(112, 2, 22, "آریا", "آریا", 2500000000m));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var hiddenIds = Enumerable.Range(91, 9).Select(id => (long)id).ToArray();
        all = Json(await service.GetPagedReferenceCars(null, null, null, 100, 0));
        domestic = Json(await service.GetMarketReferenceCars(true, null, null, null, 100, 0, null, null));
        foreign = Json(await service.GetMarketReferenceCars(false, null, null, null, 100, 0, null, null));
        check(Count(all) == 10 && Count(domestic) == 7 && Count(foreign) == 3
            && Ids(all).Intersect(hiddenIds).Count() == 0
            && Ids(domestic).Concat(Ids(foreign)).Order().SequenceEqual(Ids(all).Order()),
            "Nissan is excluded from all public reference endpoints with consistent counts");
        check(Ids(all).Contains(110) && Ids(all).Contains(111) && Ids(all).Contains(112),
            "Do not hide Zamyad Padra, a non-Nissan trade-in mention, or Saipa Aria");
        first = Json(await service.GetPagedReferenceCars(null, null, null, 3, 0));
        second = Json(await service.GetPagedReferenceCars(null, null, null, 3, 1));
        check(Count(first) == 10 && Count(second) == 10 && Ids(first).Concat(Ids(second)).SequenceEqual(Ids(all).Take(6)),
            "Public pagination is applied after Nissan exclusion");
        check((await service.GetAllCars(null,null,null,100,0)).Select(x => x.Id).SequenceEqual(Ids(all)),
            "Legacy unpaged vehicle endpoint has the same Nissan exclusion");
        var byNissanCompany = Json(await service.GetPagedReferenceCars(null, null, null, 100, 0, 6));
        var byNissanModel = Json(await service.GetPagedReferenceCars(null, null, null, 100, 0, null, 16));
        var byNissanName = Json(await service.GetPagedReferenceCars(null, null, "نیسان", 100, 0));
        var oldFamily = Json(await service.GetFamilyReferences(false, new long[]{16}, 7, 10, 0, null, null));
        check(Count(byNissanCompany) == 0 && Count(byNissanModel) == 0 && Count(byNissanName) == 0 && Count(oldFamily) == 0,
            "Direct Nissan company/model filters and existing Nissan family URLs cannot reveal references");
        domesticFamilies = Json(await service.GetReferenceFamilies(true));
        foreignFamilies = Json(await service.GetReferenceFamilies(false));
        check(domesticFamilies.EnumerateArray().Concat(foreignFamilies.EnumerateArray())
            .SelectMany(family => family.GetProperty("Cars").EnumerateArray())
            .All(row => !hiddenIds.Contains(row.GetProperty("Id").GetInt64())),
            "Homepage and mega-menu family previews exclude all Nissan entries");
        var allFilters = Json(await service.GetReferenceFilters());
        check(allFilters.GetProperty("Companies").EnumerateArray().All(c => c.GetProperty("Id").GetInt64() is not (6 or 8 or 9))
            && allFilters.GetProperty("Models").EnumerateArray().All(m => m.GetProperty("Id").GetInt64() is not (16 or 17 or 18 or 20))
            && allFilters.GetProperty("Companies").EnumerateArray().Any(c => c.GetProperty("Id").GetInt64() == 7),
            "Public filters remove Nissan-only brands and models but retain Zamyad's unrelated models");
        var controller = new CarShow.Controllers.CarController(service);
        foreach (var hidden in hiddenIds)
        {
            var hiddenDetail = await service.GetCarDetail(hidden);
            check(hiddenDetail.IsFailure && hiddenDetail.Data == null, "Direct detail hides Nissan ID " + hidden);
            check(await controller.GetCarDetail(hidden) is Microsoft.AspNetCore.Mvc.NotFoundObjectResult,
                "Direct detail HTTP endpoint returns 404 for Nissan ID " + hidden);
        }
        check(await controller.GetCarDetail(110) is Microsoft.AspNetCore.Mvc.OkObjectResult, "Visible non-Nissan detail endpoint still returns 200");
        check((await service.GetCarDetail(110)).IsSuccess && (await service.GetCarDetail(111)).IsSuccess && (await service.GetCarDetail(112)).IsSuccess,
            "Visible non-Nissan details remain accessible");
        check(await db.Cars.AsNoTracking().CountAsync() == 21
            && await db.Cars.AsNoTracking().CountAsync(c => hiddenIds.Contains(c.Id) && c.IsReferenceApproved && !c.IsDelete) == 9
            && (await db.Cars.AsNoTracking().SingleAsync(c => c.Id == 91)).MarketPrice == 2870000000m,
            "Nissan exclusion never deletes, unapproves, or reprices stored archive references");

    }
}
