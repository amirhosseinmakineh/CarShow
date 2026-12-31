using System.Reflection;
using CarShow.BackgroundServices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

var count = 0;
void Check(bool ok, string name)
{
    if (!ok) throw new Exception("FAILED: " + name);
    Console.WriteLine("PASS: " + name);
    count++;
}

// Verify the schedule defaults and manual queue without connecting to Telegram or SQL Server.
using (var serviceProvider = new ServiceCollection().BuildServiceProvider())
{
    var scopeFactory = serviceProvider.GetRequiredService<IServiceScopeFactory>();
    foreach (var scheduled in new bool?[] { null, false, true })
    {
        var settings = new Dictionary<string, string?> { ["ConnectionStrings:CarShow"] = "Server=localhost;Database=Test;Integrated Security=true" };
        if (scheduled.HasValue)
        {
            settings["TelegramScan:EnableBackgroundScan"] = scheduled.Value.ToString();
            settings["TelegramArchive:EnableBackgroundArchive"] = scheduled.Value.ToString();
        }
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        using var scan = new TelegramScanBackgroundService(scopeFactory, new TelegramScanStatus(config), NullLogger<TelegramScanBackgroundService>.Instance, config);
        using var archive = new TelegramRawArchiveWorker(config, NullLogger<TelegramRawArchiveWorker>.Instance, scopeFactory);
        foreach (var worker in new object[] { scan, archive })
        {
            var type = worker.GetType();
            Check((TimeSpan)type.GetField("Interval", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)! == TimeSpan.FromHours(5), type.Name + " five-hour interval");
            Check((bool)type.GetField("_enableScheduled", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(worker)! == (scheduled ?? true), type.Name + " scheduling flag");
        }
        Check(scan.TryQueueManualScan() && !scan.TryQueueManualScan(), "Manual scan accepted; duplicate rejected");
        Check(archive.TryQueueManualRefresh() && !archive.TryQueueManualRefresh(), "Manual archive accepted; duplicate rejected");
    }
}

foreach (var sql in new[] { "SELECT 1", "WITH c AS (SELECT 1 AS n) SELECT n FROM c" })
    Check(CarShow.Controllers.ScanLabQueryController.IsReadOnlyQuery(sql), "SQL editor accepts " + sql);
foreach (var sql in new[] { "DELETE FROM Cars", "UPDATE Cars SET Name = 'x'", "DROP TABLE Cars", "SELECT 1; DELETE FROM Cars", "SELECT * INTO CopyCars FROM Cars", "EXEC sp_help", "SELECT 1\nGO\nSELECT 2", "SELECT FROM", "" })
    Check(!CarShow.Controllers.ScanLabQueryController.IsReadOnlyQuery(sql), "SQL editor rejects " + sql);

var scanner = typeof(TelegramScanService);
var parser = scanner.Assembly.GetType("CarShow.BackgroundServices.ParserService")
    ?? throw new Exception("Telegram parser missing");
var parseMethod = parser.GetMethod("ParseCatalog", BindingFlags.Public | BindingFlags.Static)
    ?? throw new Exception("ParseCatalog missing");
var builder = scanner.GetNestedType("CarPriceReferenceBuilder", BindingFlags.NonPublic)
    ?? throw new Exception("Reference builder missing");
var buildMethod = builder.GetMethod("Build", BindingFlags.Public | BindingFlags.Static)
    ?? throw new Exception("Build missing");

List<TelegramScanService.ParsedCar> Parse(string message, params string[] models) =>
    (List<TelegramScanService.ParsedCar>)parseMethod.Invoke(null, new object[] { message, models })!;

List<TelegramScanService.CarPriceReference> Build(params TelegramScanService.ParsedCar[] cars) =>
    (List<TelegramScanService.CarPriceReference>)buildMethod.Invoke(null,
        new object[] { cars.AsEnumerable() })!;

TelegramScanService.ParsedCar Ad(string year, string price) =>
    new() { Name = "catalog:75354", Year = year, Price = price };

var normalize = parser.GetMethod("NormalizeArchiveYears", BindingFlags.NonPublic | BindingFlags.Static)!;
string NormalizeArchive(string message, params string[] models) =>
    (string)normalize.Invoke(null, new object[] { message, models })!;
Check(NormalizeArchive("لوکانو l7 سفید 405 برج روز", "لوکانو l7") == "لوکانو l7 سفید 2026 برج روز", "Short archive year");
Check(NormalizeArchive("دنا سفید 1405/3", "دنا") == "دنا سفید 2026/3", "Full solar year with month");
Check(NormalizeArchive("شاهین سفید 1405برج5", "شاهین") == "شاهین سفید 2026برج5", "Attached year");
Check(NormalizeArchive("پژو 405", "پژو 405") == "پژو 405", "Numeric model preserved");
Check(NormalizeArchive("آریزو 8 مشکی 403 تحویل 404", "آریزو 8") == "آریزو 8 مشکی 2024 تحویل 404", "Delivery year preserved");
Check(Parse("دنا سفید مدل 1405\n3/385/000", "دنا")[0].Price == "3385", "Grouped price");
foreach (var (raw, expected) in new (string, string?)[] {
    ("۳/۰۶۰", "3060"), ("٣.٠٦٠", "3060"), ("3٫060", "3060"),
    ("۳٬۰۶۰٬۰۰۰٬۰۰۰ تومان", "3060"), ("قیمت 3060000000", "3060"),
    ("قیمت ۳/۰۶۰ کارکرد ۲۰۰۰", "3060"), ("کارکرد 3060", null),
    ("بیعانه 3060", null), ("قیمت 50 میلیون", null),
    ("قیمت 1405/06", null), ("09123456789", null),
    ("قیمت 3060\nقیمت 3200", null)
})
    Check(Parse("دنا سفید مدل 1405\n" + raw, "دنا")[0].Price == expected, "Phase 1: " + raw);
foreach (var (raw, expected) in new (string, string?)[] {
    ("2/005💵", "2005"), ("2/778💵", "2778"), ("4/220💵", "4220"),
    ("4/585💵", "4585"), ("2690/000/000", "2690"), ("4400/000/000", "4400"),
    ("قیمت : 4/600 💵 تحویل : فردایی کفی", "4600"),
    ("قیمت ۳۳۵۰🔥", "3350"), ("قیمت ۴/۲۲۰/۰۰۰🔥 📞", "4220"),
    ("۱/۰۰۰ آمپر", null), ("کارت طلایی ۵۰ میلیونی", null),
    ("خوش قیمت 09133644083", null), ("قیمت 3060\nقیمت 3200", null)
})
    Check(Parse("دنا سفید مدل 1405\n" + raw, "دنا")[0].Price == expected, "Phase 1.1: " + raw);
var extractArchive = parser.GetMethod("ExtractArchive", BindingFlags.NonPublic | BindingFlags.Static)!;
System.Text.Json.JsonElement ExtractArchive(string message)
{
    var payload = extractArchive.Invoke(null, new object?[] { message, null });
    return System.Text.Json.JsonSerializer.SerializeToElement(payload);
}
Check(ExtractArchive("تسلیت و تشکر").GetProperty("Vehicles").GetArrayLength() == 0, "Unrelated archive message ignored");
foreach (var (raw, expected) in new (string, string?)[] {
    ("02177679903", null), ("۰۲۱۷۷۶۷۹۹۰۳", null),
    ("021-77679903", null), ("021 7767 9903", null),
    ("0912 486 9124", null), ("+98 912 486 9124", null),
    ("0098 21 77679903", null), ("قیمت 02177679903", null),
    ("قیمت 4200\n02177679903", "4200"),
    ("قیمت 4200000000", "4200"),
    ("قیمت 4/200/000", "4200"),
    ("کارکرد 23000\n02177679903", null)
})
{
    var v = ExtractArchive("دنا سفید مدل 1405\n" + raw).GetProperty("Vehicles")[0];
    Check(v.GetProperty("Price").GetString() == expected, "Contact price evidence: " + raw);
}
var extractedVehicle = ExtractArchive("دنا پلاس توربو سفید 405 برج 7\n4380").GetProperty("Vehicles")[0];
Check(extractedVehicle.GetProperty("CarId").ValueKind == System.Text.Json.JsonValueKind.Null && extractedVehicle.GetProperty("Year").GetString() == "2026", "Archive independent of catalog");
Check(ExtractArchive("خریدار دنا پلاس توربو سفید 405 برج 7\n4380").GetProperty("Vehicles").GetArrayLength() == 0, "Buyer ignored");
Check(ExtractArchive("دنا پلاس سفید").GetProperty("Vehicles").GetArrayLength() == 0, "Incomplete vehicle ignored");
Check(ExtractArchive("شاهین سفید 1405\n1850").GetProperty("Vehicles").GetArrayLength() == 1, "Trim optional");
var parsed = Parse("تیگو 8 پرو مکس مدل 1404\nقیمت 4 تومن", "تیگو");
Check(parsed.Count == 1 && parsed[0].Year == "2025" && parsed[0].Price == "4 میلیارد",
    "Colloquial 4 toman means 4 billion in car advertisements");

parsed = Parse("تیگو 8 پرو مکس مدل 1404\nقیمت 4200", "تیگو");
Check(parsed.Count == 1 && parsed[0].Price == "4200", "Labeled unitless prices remain supported");

parsed = Parse("تیگو 8 پرو مکس مدل 1404\nکد 8000", "تیگو");
Check(parsed.Count == 1 && parsed[0].Price == null, "Unlabeled numbers are not assumed prices");

parsed = Parse("تیگو 8 پرو مکس مدل 1404\nپیش پرداخت 4 تومن", "تیگو");
Check(parsed.Count == 1 && parsed[0].Price == null, "Down payments are not sale prices");

parsed = Parse("تیگو 8 پرو مکس مدل 1404\nقیمت 4 میلیارد", "تیگو");
Check(parsed.Count == 1 && parsed[0].Price == "4 میلیارد", "Explicit units are not double-counted");

Check(Build(Ad("1405", "4290 میلیون"), Ad("1405", "4295 میلیون"), Ad("1405", "16 میلیارد"))
    is [{ ReferencePriceBillion: 4.293m, AdvertisementCount: 2 }],
    "Isolated extreme high outlier excluded");

Check(Build(Ad("1405", "7950 میلیون"), Ad("1405", "7960 میلیون"),
    Ad("1405", "912 میلیون")) is [{ AdvertisementCount: 2 }],
    "Isolated extreme low outlier excluded");

Check(Build(Ad("1405", "912 میلیون"), Ad("1405", "11840 میلیون")).Count == 0,
    "Two conflicting ads produce no reference");

Check(Build(Ad("1405", "4290 میلیون"), Ad("1404", "4295 میلیون"))
    is [{ Year: "2025", AdvertisementCount: 1 }, { Year: "2026", AdvertisementCount: 1 }],
    "Different model years produce separate single-ad references");

Check(Build(Ad("1405", "4290 میلیون"))
    is [{ ReferencePriceBillion: 4.290m, AdvertisementCount: 1 }],
    "Single validated advertisement produces its own reference");

Check(Build(Ad("1405", "نامشخص")).Count == 0,
    "Single advertisement with invalid price produces no reference");

Check(Build(Ad("نامشخص", "4290 میلیون")).Count == 0,
    "Single advertisement with invalid year produces no reference");

var catalog = new (long Id, string Model, string Tip)[]
{
    (1, "پژو 207", "اتومات"),
    (2, "پژو 207", "اتوماتیک"),
    (3, "پژو 207", "دنده ای"),
    (4, "پژو 207 sd", "اتوماتیک"),
    (5, "دنا", "اتوماتیک")
};
Check(TelegramScanService.MatchCatalogCar("پژو 207 اتوماتیک", catalog) == null,
    "Duplicate normalized automatic trims are ambiguous");
Check(TelegramScanService.MatchCatalogCar("پژو 207 sd اتوماتیک", catalog) == 4,
    "Specific model wins over contained shorter model");
Check(TelegramScanService.MatchCatalogCar("پژو 207 دنده ای", catalog) == 3,
    "Different trims stay distinct");
Check(TelegramScanService.MatchCatalogCar("پژو 207", catalog) == null,
    "Missing trim does not guess");
Check(TelegramScanService.MatchCatalogCar("پژو 207 اتوماتیک دنده ای", catalog) == null,
    "Conflicting trim evidence is rejected");
Check(Parse("پژو 207 اتوماتیک مدل 1404\nقیمت 4 میلیارد\nمعاوضه با پژو 207 دنده ای", "پژو 207").Count == 1,
    "Trade-in mention does not create another vehicle");

Console.WriteLine($"PASS: {count} scanner regression checks");
await CatalogUploadChecks.RunAsync(Check);
await PublicMarketChecks.RunAsync(Check);

await ArchiveComparisonChecks.RunAsync(Check);
