using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CarShow.BackgroundServices;
using CarShow.ApplicationService.Services;
using CarShow.Infrastracture.Repository;
using CarShow.Domain.Models;
using CarShow.Infrastracture.Context;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Mvc;
using CarShow.Controllers;

internal static class ArchiveComparisonChecks
{

    internal static async Task RunAsync(Action<bool, string> check)
    {
        // 21.4: body-paint evidence belongs to one vehicle block, not to the catalog identity.
        var painted = ReferenceColorResolver.ResolveEvidence("مزدا EZ60 بادمجانی مدل 1405\nقیمت 20000");
        check(painted.Color == "بادمجانی" && painted.Source == "ArchiveEvidence",
            "21.4 header paint extracted from the specific vehicle");
        check(ReferenceColorResolver.ResolveEvidence("مزدا EZ60 بادمجونی مدل 1405").Color == "بادمجانی",
            "21.4 colloquial archived aubergine spelling");
        check(ReferenceColorResolver.StripIdentityColor("مزدا ez60 بادمجانی") == "مزدا ez60",
            "21.4 paint is not a technical trim");
        check(ReferenceColorResolver.ResolveEvidence("مزدا ez60\nرنگ داخل: مشکی\nقیمت 20000").Source == "DefaultWhite",
            "21.4 cabin color never becomes body paint");
        check(ReferenceColorResolver.ResolveEvidence("مزدا ez60\nبدون رنگ\nقیمت 20000").Source == "DefaultWhite",
            "21.4 accident free phrase is not a paint color");
        check(ReferenceColorResolver.ResolveEvidence("مزدا ez60\nرنگ بدنه: سفید صدفی").Color == "سفید صدفی",
            "21.4 compound pearl white");
        check(ReferenceColorResolver.ResolveEvidence("پژو 207\nقیمت 3000").Color == "سفید",
            "21.4 missing paint defaults to white");
        var multiPaint = ReferenceColorResolver.ResolveEvidence(
            "خودرو الف\nرنگ: سفید\nقیمت 3000" + '\u001f' + "خودرو الف\nرنگ: مشکی\nقیمت 3010");
        check(multiPaint.Color == "چند رنگ" && multiPaint.AvailableColors.Length == 2,
            "21.4 multiple genuine ad colors never collapse to arbitrary white");
        check(ReferenceColorResolver.Combine(new[] { multiPaint,
            ReferenceColorResolver.ResolveEvidence("خودرو ب\nقیمت 2900") }).AvailableColors.Length == 2,
            "21.4 default-white advertisements cannot invent an observed color");
        var paintedParser = ParserService.ExtractArchive("مزدا EZ60 بادمجانی مدل 1405\n20000").Vehicles;
        check(paintedParser.Count == 1 && !paintedParser[0].DisplayName!.Contains("بادمجانی")
            && paintedParser[0].BlockEvidence!.Contains("بادمجانی"),
            "21.4 parser removes paint only from identity, preserving ad evidence");

        // 21.3/22.4/22.7/22.14: do not infer technical features or missing price evidence.
        check(TelegramScanService.ResolveDisplayTrim("نسخه تیتانیوم بهینه", new[] { "نسخه تیتانیوم" }) == "نسخه تیتانیوم بهینه" &&
              TelegramScanService.ResolveDisplayTrim("نسخه تیتانیوم فردایی", new[] { "نسخه تیتانیوم" }) == "نسخه تیتانیوم",
            "21.3 unknown equipment preserved; known delivery suffix cleaned");
        check(ParserService.CleanArchiveIdentity("دنا اتومات 09120000000 خانم نمونه") == "دنا اتومات",
            "21.3 contact suffix removed from technical identity");
        check(TelegramScanService.PriceConfidence(new ArchiveComparisonResult { Status = "Approved", ValidCount = 1 }) == "LowSingleSample" &&
              TelegramScanService.PriceConfidence(new ArchiveComparisonResult { Status = "Approved", ValidCount = 2, IndependentSourceCount = 1 }) == "LimitedSameChannel" &&
              TelegramScanService.PriceConfidence(new ArchiveComparisonResult { Status = "Approved", ValidCount = 2, IndependentSourceCount = 2 }) == "MultiChannelCorroborated" &&
              TelegramScanService.PriceConfidence(new ArchiveComparisonResult { Status = "Approved", Condition = "Used", ValidCount = 2, IndependentSourceCount = 2, KnownMileageCount = 1 }) == "LimitedMileageEvidence",
            "22.4 confidence reflects channel and mileage evidence without certifying a sale price");
        check(TelegramScanService.CompareFactoryMarket("Zero", 4_000_000_000, 3_000_000_000m) is
                { Status: "Comparable", DifferenceToman: 1_000_000_000m, DifferencePercent: 33.33m } &&
              TelegramScanService.CompareFactoryMarket("Zero", 4_000_000_000, 0) is { Status: "MissingFactoryPrice", DifferenceToman: null } &&
              TelegramScanService.CompareFactoryMarket("Used", 4_000_000_000, 3_000_000_000m) is { Status: "NotComparableCondition", DifferenceToman: null },
            "22.7 factory-market difference only when both prices and comparable condition exist");
        var modernFallback = CarShow.Controllers.TelegramManagementController.ReadPersistedReferences("Modern",
            """{"Type":"TelegramPriceReference","Year":"2026","ModelName":"model","TipName":"trim","ReferencePriceToman":4200000000,"Condition":"Used","Color":"مشکی","ComparisonApproved":true}""", 4_200_000_000m, 0);
        var legacyFallback = CarShow.Controllers.TelegramManagementController.ReadPersistedReferences("Legacy",
            """{"Type":"TelegramPriceReference","ModelName":"model","TipName":"trim","CurrentYears":{"2025":{"ReferencePriceBillion":3.2},"2026":{"ReferencePriceBillion":0},"2099":{"ReferencePriceBillion":5}}}""", 0, 3_000_000_000m);
        check(modernFallback.Count == 1 && modernFallback[0]["ReferencePriceBillion"]!.GetValue<decimal>() == 4.2m &&
              modernFallback[0]["Color"]!.GetValue<string>() == "مشکی" && legacyFallback.Count == 1 &&
              legacyFallback[0]["Year"]!.GetValue<string>() == "2025" && legacyFallback[0]["FactoryPriceToman"] is null &&
              CarShow.Controllers.TelegramManagementController.ReadPersistedReferences("Bad", "not-json", 4000, 0).Count == 0,
            "22.14 persisted fallback restores current and legacy years without invalid prices or mixed-year factory values");

        // 22.12/22.13: prevent cabin paint, numeric model codes and gear counts from corrupting evidence.
        check(ReferenceColorResolver.ResolveEvidence("دیگنیتی پرایم مشکی داخل مشکی مدل 1404").Color == "مشکی",
            "22.12 same-line body and cabin paint");
        check(ReferenceColorResolver.ResolveEvidence("دیگنیتی پرایم سفید داخل مشکی مدل 1404").AvailableColors.SequenceEqual(new[] { "سفید" }),
            "22.12 white body and black cabin are not multiple body colors");
        check(ReferenceColorResolver.ResolveEvidence("دیگنیتی\nرنگ داخل: مشکی رنگ بدنه: قرمز").Color == "قرمز",
            "22.12 qualified body label after cabin");
        check(ReferenceColorResolver.ResolveEvidence("دیگنیتی\nداخل مشکی").Source == "DefaultWhite",
            "22.12 missing body remains default white");
        check(ReferenceColorResolver.ResolveEvidence("207 سقف پانوراما مشکی مدل 1405").Color == "مشکی",
            "22.12 roof equipment is not a roof color");
        check(ReferenceColorResolver.ResolveEvidence("دنا سفید بدون رنگ").Source == "ArchiveEvidence",
            "22.12 accident-free wording does not erase real body paint");
        check(ReferenceColorResolver.StripIdentityColor("دیگنیتی پرایم مشکی داخل قرمز") == "دیگنیتی پرایم",
            "22.12 cabin paint label is not technical identity");
        check(ReferenceColorResolver.StripIdentityColor("اکلیپس داخل") == "اکلیپس داخل",
            "22.12 existing variant wording stays intact");
        check(ParserService.ExtractArchive("پژو 405 دوگانه\nقیمت 1200").Vehicles is [{ Year: null, Model: "پژو 405" }],
            "22.13 Peugeot 405 model code cannot supply a manufacturing year");
        check(ParserService.ExtractArchive("پژو 405 دوگانه مدل 1405\nقیمت 1200").Vehicles is [{ Year: "2026", Model: "پژو 405" }],
            "22.13 year 1405 never removes Peugeot 405 model code");
        check(ParserService.ExtractArchive("بنز e200 مدل 1999\nقیمت 3100").Vehicles is [{ Year: "1999", Price: "3100" }],
            "22.13 older Gregorian manufacturing year");
        check(ParserService.ExtractArchive("پژو 405 دوگانه مدل 1404\n1999").Vehicles is [{ Year: "2025", Price: "1999" }] &&
              ParserService.ExtractArchive("پژو 405 دوگانه\n1999").Vehicles is [{ Year: null, Price: "1999" }],
            "22.13 unlabeled 19xx asking price is not mistaken for a Gregorian year");
        check(ParserService.ExtractArchiveFacts("گیربکس اتوماتیک 6 سرعته").Transmission == "Automatic" &&
              ParserService.ExtractArchiveFacts("6 دنده اتوماتیک").Transmission == "Automatic" &&
              ParserService.ExtractArchiveFacts("دنا 6 سرعته").Transmission == "Manual" &&
              ParserService.ExtractArchiveFacts("اتوماتیک 6 دنده دستی").Transmission == "Unknown",
            "22.13 speed count is neutral only with automatic evidence; explicit ambiguity remains");
        check(ParserService.ResolveArchiveTransmission("Automatic", "6 سرعته") == "Automatic",
            "22.13 trim speed count does not override explicit transmission");

        // 21.5: reviewed identities from the 27 December production scan (not raw ad text).
        var knownGearboxes = new (string Model, string Trim, int Year, string Type)[]
        {
            ("اریزو 8", "", 2025, "Automatic"), ("آریزو۸", "", 2025, "Automatic"),
            ("النترا", "فول کرمان", 2025, "Automatic"), ("اکلیپس داخل", "", 2025, "Automatic"),
            ("بهمن موتور g9", "", 2024, "Automatic"), ("تالیسمان", "e3 بژ", 2017, "Automatic"),
            ("تویوتا رافور فلکشیب", "", 2026, "Automatic"), ("تویوتا رافور لاکچری", "", 2026, "Automatic"),
            ("تویوتا لوین ساتیار", "", 2025, "Automatic"), ("تویوتا لوین معین", "", 2024, "Automatic"),
            ("تویوتا کرولا الیت ایرتویا", "", 2025, "Automatic"), ("تیسان", "", 2026, "Automatic"),
            ("تیگو 7 پرومکس دو دف", "", 2026, "Automatic"), ("جک j7", "", 2024, "Automatic"),
            ("جک sr3", "", 2026, "Automatic"), ("جک تی 8 kmc t8", "", 2023, "Manual"),
            ("جک کی ام سی kmc t8", "", 2023, "Manual"), ("کی ام سی t8", "", 2023, "Manual"),
            ("جی سون j7", "", 2025, "Automatic"), ("چانگان cs 55 وارادتی", "", 2024, "Automatic"),
            ("چانگان uni t", "", 2026, "Automatic"), ("دیگینیتی پرایم داخل مارون", "", 2025, "Automatic"),
            ("سوناتا", "هرمس", 2025, "Automatic"), ("فونیکس fx", "", 2024, "Automatic"),
            ("فونیکس fx", "", 2026, "Automatic"), ("فونیکس fx برقی", "", 2026, "SingleSpeed"),
            ("فیدلیتی", "پرایم 5 نفره 10 پر", 2023, "Automatic"),
            ("فیدلیتی", "پرستیژ 7نفره داخل", 2026, "Automatic"), ("لوکانو l8", "", 2025, "Automatic"),
            ("مزدا ای زد ez60 تو", "", 2026, "SingleSpeed"), ("مزدا ای زد ez60 تو بادمجونی", "", 2026, "SingleSpeed"),
            ("هایما s7 پرو", "", 2025, "Automatic"), ("هایما اس 8", "", 2026, "Automatic"),
            ("وایلندر تیتانیوم دو دف ایرتویا با 360 با کارشناسی", "", 2025, "Automatic"),
            ("کرولا", "الیت", 2025, "Automatic"), ("کرولا", "الیت هیبرید یاسین", 2026, "Automatic"),
            ("کرولا", "الیت یاسین موتور", 2026, "Automatic"),
            ("کرولا کراس", "فیس جدید نامی باپلاک", 2025, "Automatic"),
            ("کمیاب تویوتا ونزا داخل پرتقالی", "", 2025, "Automatic")
        };
        foreach (var item in knownGearboxes)
            check(ReferenceTransmissionResolver.Resolve(item.Model, item.Trim, item.Year, 0, 0, 0) ==
                (item.Type, "ModelSpecification"), "21.5 specification replay: " + item.Model + " " + item.Trim + " " + item.Year);
        foreach (var item in new[] {
            ("سراتو", "اپشنال", 2018), ("ویتارا", "", 2008), ("کرولا", "", 2025),
            ("تارا", "v4", 2026), ("تیسان", "t9", 2026), ("تیسان", "", 2025),
            ("کی ام سی t80", "", 2023), ("کی ام سی t8", "", 2026), ("النترا", "فول کرمان هرمس", 2025)
        })
            check(ReferenceTransmissionResolver.Resolve(item.Item1, item.Item2, item.Item3, 0, 0, 0) ==
                ("Unknown", "Unknown"), "21.5 ambiguous or unreviewed variant: " + item.Item1 + " " + item.Item2);
        check(ReferenceTransmissionResolver.Resolve("اریزو 8", "", 2025, 0, 1, 0) == ("Manual", "ArchiveEvidence"),
            "21.5 explicit archive evidence overrides model fallback");
        check(ReferenceTransmissionResolver.Resolve("اریزو 8", "", 2025, 1, 1, 0) == ("Unknown", "Conflict"),
            "21.5 conflicting eligible advertisements cannot be inferred");
        check(ReferenceTransmissionResolver.Resolve("اریزو 8", "", 2025, 0, 0, 1) == ("Unknown", "Conflict"),
            "21.5 conflicting block cannot be inferred");
        check(ReferenceTransmissionResolver.Combine(new[] {
            new ArchiveComparisonResult { Transmission = "Automatic", TransmissionSource = "ModelSpecification" },
            new ArchiveComparisonResult { Transmission = "Manual", TransmissionSource = "ArchiveEvidence" }
        }) == ("Unknown", "Conflict"), "21.5 secondary identity conflict is preserved");
        var usedFacts = ParserService.ExtractArchiveFacts("207 اتومات TU5\n۳۷ تا کار");
        check(usedFacts.Transmission == "Automatic" && usedFacts.Engine == "TU5" && usedFacts.Condition == "Used" && usedFacts.Mileage == 37, "Archive facts: explicit gearbox engine and mileage");
        check(ParserService.ExtractArchiveFacts("دیگنیتی\nکارکرد ۵/۰۰۰").Mileage == 5000, "Archive facts: grouped mileage");
        check(ParserService.CleanArchiveIdentity("دنا اپشنال به رویت") == "دنا اپشنال",
            "Phase 21: seller viewing text is not part of car trim");
        check(ParserService.CleanArchiveIdentity("تارا v4 به رؤیت صفر قابل تحویل") == "تارا v4",
            "Phase 21: viewing and delivery marketing does not split Tara variants");
        check(ParserService.ExtractArchiveFacts("تارا v4 مدل 1405 به رویت صفر").Condition == "Used",
            "Phase 21: used condition is retained before name cleanup");
        check(TelegramScanService.CleanPublicLabel("تارا v4 به رویت تحویل فوری") == "تارا v4",
            "Phase 21: public card strips viewing and delivery words");
        check(TelegramScanService.CanonicalReferenceIdentity("تارا", "v4 به رویت", 2026) ==
              TelegramScanService.CanonicalReferenceIdentity("تارا", "v4", 2026),
            "Phase 21: viewing noise does not create duplicate reference identity");
        check(TelegramScanService.CanonicalReferenceIdentity("تارا", "v4 اتوماتیک", 2026) !=
              TelegramScanService.CanonicalReferenceIdentity("تارا", "v4 دنده", 2026),
            "Phase 21: proven automatic and manual Tara identities remain distinct");
        check(ParserService.ExtractArchiveFacts("207 پانا").Transmission == "Unknown", "Archive facts: no inferred gearbox");
        check(ParserService.ExtractArchiveFacts("تارا\nتمام❌برکت").SaleStatus == "Sold", "Archive facts: sold");
        check(ParserService.ExtractArchiveFacts("تارا حواله").SaleStatus == "NonFullSale", "Archive facts: allocation");
        check(ParserService.ExtractArchiveFullPrice("تارا\n۳/۲۲۳") == "3223", "Archive price: Persian shorthand");
        // Production Telegram archive 2026-12-22: price versus phone and delivery-line evidence.
        check(ParserService.ExtractArchiveFullPrice("تیگو 7 پرومکس سفید دو دف\nمدل ۴۰۵ برج روز\nتحویل فردایی با کفی\n99121142854\nبهبودیان") == null,
            "Real archive 35644: missing-zero phone is not a 99 billion Toman price");
        check(ParserService.ExtractArchiveFullPrice("207 اتومات فلز تیتانیوم 405/9\nقابل تحویل 4.240\n09122590805") == "4240",
            "Real archive 65855: inline delivery price");
        check(ParserService.ExtractArchiveFullPrice("دنا 6 دنده سفید قالپاق روز تحویل الان از نمایندگی 3.250.000🔥 09122517827") == "3250",
            "Real archive 23448: inline grouped price and phone");
        check(ParserService.ExtractArchiveFullPrice("207 پانا ارتقا مشکی بارینگ روز گلها قابل تحویل باکفی سند اماده 3.450.000🔥 09122517827") == "3450",
            "Real archive 23425: inline grouped price after delivery details");
        check(ParserService.ExtractArchiveFullPrice("ساینا اس سفید با ضبط 1405 برج 8 1/932/000 09001651070 خانم مرادپور") == "1932",
            "Real archive 33008: inline grouped price before mobile");
        check(ParserService.ExtractArchiveFullPrice("دنا 1405\nکارکرد 1/932/000") == null,
            "Safety: formatted mileage is not a sale price");
        check(ParserService.ExtractArchiveFullPrice("دنا 1405\nقیمت 9000000000") == "9000",
            "Safety: explicit nine-billion-Toman price is not treated as an unlabeled phone");
        check(ParserService.ExtractArchiveFullPrice("تارا\n۳/۲۲۳\n۳/۴۰۰") == null, "Archive price: ambiguous standalone values");
        check(ParserService.ExtractArchiveFacts("سورن تیوفایو").Engine == "TU5", "Archive facts: Persian engine alias");
        check(ParserService.ExtractArchiveFullPrice("تارا\nکارکرد ۵/۰۰۰\n۳/۲۲۳") == "3223", "Archive price: mileage excluded");
        check(ParserService.ExtractArchiveFullPrice("تارا\n۳/۲۲۳\nقیمت ۴ میلیارد") == null, "Archive price: conflicting units");
        check(ParserService.ExtractArchive("مزدا 3 مدل ۹۶\n۶/۳۰۰").Vehicles.Any(v => v.Year == "2017"), "Archive year: labelled short Persian year");
        check(ParserService.ExtractArchive("سورن تیو فایو مدل۱۴۰۵ روز تهران\n۳/۲۶۰/۰۰۰").Vehicles.Any(v => v.Year == "2026" && v.Price == "3260"), "Archive real data: attached year and grouped price");
        check(ParserService.CleanArchiveIdentity("ریرا تیتانیوم روز طهران") == "ریرا تیتانیوم", "Archive real data: delivery noise");
        check(ParserService.CleanArchiveIdentity("تیگارد x35مشکی") == "تیگارد x35", "Archive real data: attached color");
        check(ParserService.ExtractArchiveFacts("کارکرد ۵.۰۰۰").Mileage == 5000, "Archive real data: dotted mileage");
        check(ParserService.ExtractArchiveFacts("۲۰۷ اتومات دنده دستی").Transmission == "Unknown", "Archive real data: conflicting gearbox");
        check(ParserService.ResolveArchiveTransmission("Unknown", "اتومات") == "Unknown", "Archive real data: no unsupported gearbox inference");
        check(ParserService.ExtractArchiveFullPrice("تارا\n۳/۲۶۰/۰۰۰\nشماره 09123456789") == "3260", "Archive real data: grouped price and phone");
        check(ParserService.ExtractArchiveFullPrice("تارا\n۳/۲۶۰\n۳۷ تا کار") == "3260", "Archive real data: mileage not price");
        var gearboxCatalog = new[] { (Model: "تارا", Trim: "v1 دنده"), (Model: "تارا", Trim: "v4 اتومات") };
        check(ParserService.ExtractArchiveWithCatalog("تارا v1 مدل۱۴۰۵\n۳/۲۶۰", gearboxCatalog).Vehicles.Any(v => v.Model == "تارا" && v.Transmission == "Manual"), "Catalog archive: unique compatible manual trim");
        check(ParserService.ExtractArchiveWithCatalog("تارا v4 مدل۱۴۰۵\n۴/۲۶۰", gearboxCatalog).Vehicles.Any(v => v.Transmission == "Automatic"), "Catalog archive: unique compatible automatic trim");
        check(ParserService.ExtractArchiveWithCatalog("تارا مدل۱۴۰۵\n۳/۲۶۰", gearboxCatalog).Vehicles.Any(v => v.Transmission == "Unknown"), "Catalog archive: ambiguous gearbox remains unknown");
        check(ParserService.ExtractArchiveWithCatalog("تارا v1 اتومات دنده مدل۱۴۰۵\n۳/۲۶۰", gearboxCatalog).Vehicles.Any(v => v.Transmission == "Unknown"), "Catalog archive: contradictory evidence remains unknown");
        check(ParserService.ExtractArchiveFacts("1500 تا پشت امپر\n09128163578").Mileage == 1500, "Production: phone is not mileage");
        check(ParserService.ExtractArchiveFacts("600 تا امپر\nبه رویت صفر").Condition == "Used", "Production: positive mileage overrides zero");
        check(ParserService.ExtractArchiveFacts("8هزار کار").Mileage == 8000, "Production: thousand mileage");
        check(ParserService.ExtractArchiveFacts("2/500تادونه مشابه صفر").Mileage == 2500, "Production: grouped mileage");
        check(ParserService.ExtractArchiveFacts("تیوتیری").Engine == "TU3", "Production: engine alias");
        check(ParserService.ExtractArchiveFacts("فروش تمام شد").SaleStatus == "Sold", "Production: sold");
        check(ParserService.ExtractArchiveFacts("فروش قسطی").SaleStatus == "NonFullSale", "Production: installment");
        check(ParserService.ExtractArchiveFullPrice("با پلاک 9/450/000/000") == "9450", "Production: plate and full price");
        check(ParserService.ExtractArchiveFullPrice("رینگ 3/360/000") == "3360", "Production: wheel and full price");
        check(ParserService.CleanArchiveIdentity("سورن برقی 2 دستگاه") == "سورن برقی", "Production: quantity is not trim");
        check(ParserService.ExtractArchive("تویوتا کمری\n۲۰۰۰ دولیتری هیبرید سفید ۲۰۲۵ پلاک روز", new[] { "تویوتا کمری" }).Vehicles.Any(v => v.Year == "2025"), "Production: engine displacement is not year");
        check(ParserService.ExtractArchiveFacts("۸هزار کار").Condition == "Used", "Production: Persian mileage");
        check(ParserService.ExtractArchiveFacts("حواله تارا v4").SaleStatus == "NonFullSale", "Production: allocation");
        check(ParserService.ExtractArchiveFacts("تمام شد").SaleStatus == "Sold", "Production: sold wording");
        check(ParserService.ExtractArchiveFullPrice("۳/۲۶۰\n۸هزار کار\n09128163578") == "3260", "Production: price separated from mileage");
        check(ParserService.ExtractArchiveWithCatalog("207 پانا اتومات مدل 1405\n4600", new[] { (Model: "207", Trim: "پانوراما اتوماتیک tu5") }).Vehicles.Any(v => v.Transmission == "Automatic" && v.Engine == "TU5"), "Production: technical catalog aliases");

        // Regression fixtures from the 2026-12-19 Telegram archive after deployment.
        check(ParserService.NormalizeArchiveEvidence("207اتومات فلز").Contains("207 اتومات فلز"), "Real archive: glued model and automatic gearbox");
        check(ParserService.NormalizeArchiveEvidence("207 پانااتومات").Contains("پانا اتومات"), "Real archive: glued panorama and automatic");
        check(ParserService.ExtractArchiveFacts("207اتومات فلز").Transmission == "Automatic", "Real archive: automatic without model separator");
        check(ParserService.ExtractArchiveFacts("207 اتو فلز").Transmission == "Automatic", "Real archive: abbreviated automatic");
        check(ParserService.ExtractArchiveFacts("207 پانااتومات").Transmission == "Automatic", "Real archive: glued panorama automatic recognized");
        check(ParserService.ExtractArchiveFullPrice("دنا 6 سرعته\n3/390 /000") == "3390", "Real archive: whitespace inside full price grouping");
        check(ParserService.ExtractArchiveFacts("هایما s7\n800 امپر").Mileage == 800, "Real archive: bare odometer suffix");
        check(ParserService.ExtractArchiveFacts("چانگان cs55\n270 امپر").Condition == "Used", "Real archive: bare odometer implies used");
        check(ParserService.CleanArchiveIdentity("سورن موتور پارس برقی /8 با رینگ") == "سورن موتور پارس برقی با رینگ", "Real archive: delivery month removed from trim");
        check(ParserService.ExtractArchive("حواله\n207اتومات فلز مدل 1405\n3/600", new[] { "207" })
            .Vehicles.Any(v => v.SaleStatus == "NonFullSale" && !v.IsSale && v.Price == null), "Real archive: message-wide allocation excludes full price");
        check(ParserService.ExtractArchive("موجودی کارکرده نمایشگاه\nکوییک gxr مدل 1405\n2/500 تا دونه\n2/100\nتارا v1 مدل 1405\n3/300",
            new[] { "کوییک", "تارا" }).Vehicles.Count(v => v.Condition == "Used") == 2, "Real archive: multi-vehicle used inventory heading");
        check(ParserService.ExtractArchive("موجودی صفر\nتارا v1 مدل 1405\n3/390", new[] { "تارا" })
            .Vehicles.Any(v => v.Condition == "Zero"), "Real archive: zero inventory heading applies to block");
        check(ParserService.ExtractArchive("207\nفلز\nدنده\nروز\nسفید", new[] { "207" })
            .Vehicles.Any(v => v.Model == "207" && v.Transmission == "Manual" && v.Trim != null && v.Trim.Contains("فلز")), "Real archive: split technical trim across lines");
        check(ParserService.ExtractArchive("تاراv4\nسفید\nروز", new[] { "تارا" })
            .Vehicles.Any(v => v.Model == "تارا" && v.Trim != null && v.Trim.Contains("v4")), "Real archive: attached catalog trim");
        check(ParserService.ExtractArchive("207 پانااتومات مدل 1405\n4/460", new[] { "207" })
            .Vehicles.Any(v => v.Transmission == "Automatic" && v.Price == "4460" && v.Year == "2026"), "Real archive: normalized gearbox with price and year");
        check(ParserService.ExtractArchiveFullPrice("پراید بار\nمدل 1404\nقیمت :1550تخفیف پایه معامله\n09142084538") == "1550",
            "Real archive: explicitly labelled price before discount");
        check(ParserService.ExtractArchiveFacts("200 امپر\nبه رویت صفر").Condition == "Used",
            "Real archive: positive odometer takes precedence over sales wording");
        const string archiveOriginal = "حواله\n207اتومات فلز مدل 1405\n3/600";
        check(ParserService.ExtractArchive(archiveOriginal, new[] { "207" }).OriginalText == archiveOriginal,
            "Real archive: original raw message preserved");
        
        check(ParserService.ExtractArchiveFacts("دنا\nمدل 1402\nکارکرد 56هزار").Mileage == 56000, "Line safety: year is not mileage");
        check(ParserService.ExtractArchiveFacts("207\nبرج 10\nکارکرد 4هزار").Mileage == 4000, "Line safety: month is not mileage");
        check(ParserService.ExtractArchiveFacts("تیگارد\nمدل 1403\nکارکرد 13هزار").Mileage == 13000, "Line safety: Tigard mileage");
        check(ParserService.ExtractArchiveFacts("مدل 1405\nکارکرد 0").Condition == "Zero", "Line safety: explicit zero");
        check(ParserService.ExtractArchiveFacts("سورن tu5 تیوفایو").Engine == "TU5", "Line safety: equivalent engine aliases");
        check(ParserService.ExtractArchive("207\nمدل 1405\n3/200", new[] { "207" }).Vehicles.Any(v => v.Model == "207" && v.Year == "2026"), "Line safety: numeric model and explicit year");
        check(ParserService.ExtractArchive("اریسان مدل 1405\nبدون مانیتور\n2/165", new[] { "اریسان" }).Vehicles.Any(v => v.Trim != null && v.Trim.Contains("بدون مانیتور")), "Line safety: explicit equipment");
        check(ParserService.ExtractArchive("207 مدل 1405\n3/200\nتارا مدل 1404\n4/100", new[] { "207", "تارا" }).Vehicles.Count == 2, "Line safety: separate vehicle blocks");
        check(ParserService.ExtractArchiveFullPrice("دنا\nمدل 1402\nکارکرد 56هزار\n3/390 /000") == "3390", "Line safety: price and mileage separation");

        foreach (var sample in new[] { (Year: "402", Km: 47000), ("400", 82000), ("1404", 45000), ("2024", 67000), ("403", 15000), ("404", 37000), ("404", 20000), ("404", 12000), ("2", 13000), ("6", 2000), ("402", 90000) })
            check(ParserService.ExtractArchiveFacts(sample.Item1 + " کارکرد " + (sample.Item2 / 1000) + " هزار").Mileage == sample.Item2, "Explicit mileage: " + sample.Item1 + "/" + sample.Item2);
        check(ParserService.ExtractArchive("channel pinned «سورن مدل 1405»").Vehicles.Count == 0, "Service message excluded");
        check(ParserService.ExtractArchiveFacts("حریدارم").SaleStatus == "Wanted", "Buyer typo");
        check(ParserService.ExtractArchiveFacts("تمام تهران❌").SaleStatus == "Sold", "Sold Tehran");
        check(ParserService.ExtractArchive("207\nپانا\nرینگ\nمدل 1405", new[] { "207" }).Vehicles.Any(v => v.Trim.Contains("رینگ")), "Standalone rim");
        var sportageCamera = ParserService.ExtractArchive("اسپورتیج سفید کوشا\nفول (دوربین)\nبا کارشناسی مدل 2026\nقابل تحویل پلاک تهران", new[] { "اسپورتیج" }).Vehicles;
        check(sportageCamera.Count == 1 && sportageCamera[0].Year == "2026" && sportageCamera[0].DisplayName!.Contains("دوربین"), "Camera equipment stays with Sportage");
        check(ParserService.ExtractArchiveFacts("500 دونه پشت امپر").Mileage == 500, "Odometer pieces format");
        check(ParserService.ExtractArchiveFacts("500 دونه پشت امپر").Condition == "Used", "Odometer pieces used");
        check(ParserService.ExtractArchiveFacts("پشت آمپر\n49 هزار").Mileage == 49000, "Multiline odometer thousands");
        check(ParserService.ExtractArchiveFacts("پشت آمپر\n30هزار").Mileage == 30000, "Multiline compact odometer");
        check(ParserService.ExtractArchiveFacts("کارکرد\n3100").Mileage == null, "Unlabelled next line not mileage");
        var usedInventory = ParserService.ExtractArchive("خودروهای کارکرده\n207 پانا 1402\nدنا بورسی 1403").Vehicles;
        check(usedInventory.Count == 2 && usedInventory.All(v => v.Condition == "Used"), "Shared used inventory heading");
        check(ParserService.CleanArchiveIdentity("207 پانا پشت") == "207 پانا", "Dangling odometer word removed");
        check(ParserService.CleanArchiveIdentity("اسپورتیج فول دوربین").Contains("فول دوربین"), "Camera trim preserved");
        var equipment = ParserService.ExtractArchive("آریسان اریسان خاکستری\nفاقد مولتی\nمدل 405 برج روز اپکویی\nکالج\n2.190", new[] { "اریسان" }).Vehicles;
        check(equipment.Count == 1 && equipment[0].Price == "2190" && equipment[0].Trim.Contains("مولتی"), "Equipment is not a second vehicle");
        check(ParserService.CleanArchiveIdentity("کرولا کراس با") == "کرولا کراس", "Dangling with removed");
        check(ParserService.CleanArchiveIdentity("کرولا کراس با مانیتور").Contains("با مانیتور"), "Real equipment preserved");
        var incompleteHaima = ParserService.ExtractArchive("هایماS8مشکی\nپلاک1405 برج 2").Vehicles;
        check(incompleteHaima.Count == 1 && incompleteHaima[0].Year == null, "Known Haima without catalog year");
        var incompleteLucano = ParserService.ExtractArchive("لوکانو L8 سفید\nلوکانو L8 مشکی\nپلاک1405 روز").Vehicles;
        check(incompleteLucano.Count == 2, "Known Lucano multiple incomplete vehicles");
        check(ParserService.ExtractArchiveFacts("در حد نو").Condition == "Used", "Near new condition");
        check(ParserService.ExtractArchiveFacts("انجام شدخدا برکت").SaleStatus == "Sold", "Sold blessing attached");
        check(ParserService.ExtractArchiveFacts("انجام شد برکت").SaleStatus == "Sold", "Sold blessing");
        check(ParserService.ExtractArchiveFacts("گارانتی فعال سرویس انجام شده").SaleStatus == "Available", "Maintenance not sold");
        var soldBlessing = ParserService.ExtractArchive("207 دنده مدل 1405\n3107\nانجام شد خدا برکت").Vehicles;
        check(soldBlessing.Count == 1 && !soldBlessing[0].IsSale && soldBlessing[0].Price == null, "Sold price excluded");
        check(ParserService.ExtractArchiveFullPrice("پلاک1405 برج8حومه🔥 2945") == "2945", "Plate suburb price");
        check(ParserService.ExtractArchiveFullPrice("پلاک1405 برج7🔥 فردایی2935") == "2935", "Plate next-day price");
        check(ParserService.ExtractArchiveFullPrice("پلاک1405 روز اپکویی🔥 2630") == "2630", "Plate delivery qualifier price");
        check(ParserService.ExtractArchiveFullPrice("پلاک2025🔥11000کارکرد") == null, "Plate mileage not price");
        check(ParserService.ExtractArchiveFullPrice("پلاک1405 برج 8🔥") == null, "Plate month not price");
        check(ParserService.ExtractArchiveFacts("به رویت صفر").Condition == "Used", "Near-zero viewing condition");
        check(ParserService.CleanArchiveIdentity("اطلس اس s") == "اطلس s", "Duplicate Atlas trim alias");
        var x33Display = ParserService.ExtractArchive("ایکس 33 x33 li کراس اتومات مدل 1404\n4330").Vehicles;
        check(x33Display.Count == 1 && !x33Display[0].DisplayName!.Contains("x33"), "Fallback display identity");
        var glued = ParserService.ExtractArchive("هایماS8مشکی\nپلاک1405 برج 2", new[] { "هایما s8" }).Vehicles;
        check(glued.Count == 1 && glued[0].Year == null, "Catalog glued model without manufacturing year");
        var lucano = ParserService.ExtractArchive("لوکانو L8 سفید\nلوکانو L8 مشکی\nپلاک1405 روز", new[] { "لوکانو l8" }).Vehicles;
        check(lucano.Count == 2 && lucano.All(v => v.Year == null && v.Price == null), "Two catalog vehicles without price or year");
        var repeated = ParserService.ExtractArchiveWithCatalog("207 207 دنده فلز مدل 1405\n3107", new[] { (Model: "207", Trim: "دنده فلز") }).Vehicles;
        check(repeated.Count == 1 && repeated[0].Trim == "دنده فلز", "Catalog repeated model removed");
        check(ParserService.CleanArchiveIdentity("ایکس 33 x33 li کراس") == "ایکس 33 li کراس", "Bilingual repeated model removed");
        check(ParserService.ExtractArchiveFullPrice("پلاک1405روز🔥 2965😉🚨") == "2965", "Plate line separate price");
        check(ParserService.ExtractArchiveFullPrice("پلاک1405 برج 7") == null, "Plate date is not price");
        check(ParserService.ExtractArchiveFacts("در حد صفر").Condition == "Used", "Near zero is used");
        check(ParserService.NormalizeArchiveEvidence("تاراV1سفید").Contains("تارا v1 سفید"), "Attached catalog variant");
        var separate = ParserService.ExtractArchive("207 دنده مدل 1405\n3107\nتارا v1 مدل 1404\n3155", new[] { "207", "تارا" }).Vehicles;
        check(separate.Count == 2 && separate[0].Price == "3107" && separate[1].Price == "3155", "Separate vehicle price blocks");
        check(ParserService.ExtractArchiveFacts("tu-5 تیوفایو").Engine == "TU5", "Engine: equivalent aliases");
        check(ParserService.ExtractArchiveFacts("ef-7 p").Engine == "EF7P", "Engine: EF7P");
        check(ParserService.ExtractArchiveFacts("xu-7 p").Engine == "XU7P", "Engine: XU7P");
        check(ParserService.ExtractArchiveFacts("tu3 tu5").Engine == null, "Engine: conflicting evidence");
        check(ParserService.ExtractArchiveWithCatalog("207 پانا مدل 1405\ntu3 tu5", new[] { (Model: "207", Trim: "پانا tu5") }).Vehicles.All(v => v.Engine == null), "Engine: catalog cannot override conflict");
        string Identity(string model, string trim, int year = 2026) =>
            TelegramScanService.CanonicalReferenceIdentity(model, trim, year);
        check(Identity("207 هیدرو", "") == Identity("پژو ۲۰۷", "هیدرولیک روز🔥"), "Phase 2: Peugeot aliases and noise");
        check(Identity("207 پانا دنده", "") == Identity("۲۰۷", "دستی پانوراما"), "Phase 2: manual panorama aliases");
        check(Identity("207", "اتومات پانا") != Identity("207", "دنده پانا"), "Phase 2: gearbox preserved");
        check(Identity("207", "دنده فلز") != Identity("207", "دنده پانا"), "Phase 2: roof preserved");
        check(Identity("207", "tu3") != Identity("207", "tu5"), "Phase 2: engine preserved");
        check(Identity("دنا", "۶ دنده فردایی") == Identity("دنا", "6 سرعته روووز"), "Phase 2: Dena aliases");
        check(Identity("دنا", "6 دنده", 2025) != Identity("دنا", "6 دنده", 2026), "Phase 2: year preserved");
        check(Identity("207", "اتومات تیتانیوم") != Identity("207", "اتومات"), "Phase 2: equipment preserved");
        ArchiveComparisonResult Sample(string model, string trim, decimal price, int year = 2026, long company = 1, int count = 2) => new()
        { Model = model, Trim = trim, Year = year, CompanyId = company, Status = "Approved", ValidCount = count,
          ReferencePriceBillion = price, MinPriceBillion = price, MaxPriceBillion = price };
        var a = Sample("207", "دنده پانا", 4m);
        var b = Sample("پژو ۲۰۷", "دستی پانوراما", 4.04m, count: 3);
        check(TelegramScanService.ConsolidateReferenceGroups(new[] { a,b }).Rows.Single() == b, "Phase 3: strongest compatible reference");
        check(TelegramScanService.ConsolidateReferenceGroups(new[] { a with { ReferencePriceBillion=3.00051m, MinPriceBillion=3.00051m, MaxPriceBillion=3.00051m }, b with { ReferencePriceBillion=3.04560m, MinPriceBillion=3.04560m, MaxPriceBillion=3.04560m } }).Rows.Count == 2, "22.11: raw spread above 1.5 percent is not rounded into acceptance");
        check(TelegramScanService.ConsolidateReferenceGroups(new[] { a with { CompanyId=1, CompanyName="Alias A" }, b with { CompanyId=1, CompanyName="Alias B" } }).Rows.Count == 1, "22.1: same catalog company ID consolidates label variants");
        check(TelegramScanService.ConsolidateReferenceGroups(new[] { a,b with { ReferencePriceBillion=4.06m, MinPriceBillion=4.06m, MaxPriceBillion=4.06m } }).Rows.Count == 2, "Phase 3: exact 1.5 percent stays separate");
        check(TelegramScanService.ConsolidateReferenceGroups(new[] { a,b with { Year=2025 } }).Rows.Count == 2, "Phase 3: year preserved");
        check(TelegramScanService.ConsolidateReferenceGroups(new[] { a,b with { CompanyId=2 } }).Rows.Count == 2, "Phase 3: company preserved");
        check(TelegramScanService.ConsolidateReferenceGroups(new[] { a,b with { Trim="اتومات پانوراما" } }).Rows.Count == 2, "Phase 3: gearbox preserved");
        check(TelegramScanService.ConsolidateReferenceGroups(new[] { a,b with { MaxPriceBillion=4.08m } }).Rows.Count == 2, "Phase 3: full sample spread protected");
        check(TelegramScanService.ConsolidateReferenceGroups(new[] { a with { Condition = "Zero" },
            b with { Condition = "Used" }, b with { Condition = "Unknown" } }).Rows.Count == 3,
            "21.1 canonical aliases cannot merge different vehicle conditions even within 1.5 percent");
        check(TelegramScanService.ConsolidateReferenceGroups(new[] { a with { Transmission = "Automatic" },
            b with { Transmission = "Manual" } }).Decisions.Single().Reason == "TransmissionConflict",
            "22.13 alias consolidation cannot combine conflicting known gearboxes");
        check(TelegramScanService.ConsolidateReferenceGroups(new[] { a with { Condition = "Used", MinMileage = 10_000, MaxMileage = 15_000 },
            b with { Condition = "Used", MinMileage = 20_001, MaxMileage = 30_000 } }).Decisions.Single().Reason == "MileageSpreadExceeded",
            "22.18 secondary aliases never consolidate incompatible known mileages");
        check(TelegramScanService.ConsolidateReferenceGroups(new[] { a with { Condition = "Used", MinMileage = 10_000, MaxMileage = 15_000 },
            b with { Condition = "Used", MinMileage = 15_000, MaxMileage = 20_000 } }).Rows.Count == 1,
            "22.18 exact 10k difference remains eligible");
        var audit = TelegramScanService.ConsolidateReferenceGroups(new[] { a,b }).Decisions.Single();
        check(audit.Inputs.Count == 2 && audit.Outputs.Single() == b && audit.SpreadPercent == 1m, "Phase 3 audit: input output and spread");
        check(TelegramScanService.ConsolidateReferenceGroups(new[] { a with { CompanyId=null },b with { CompanyId=null } }).Rows.Count == 1,
            "Phase 21: absent catalog company ID cannot duplicate same technical identity");
        check(TelegramScanService.ConsolidateReferenceGroups(new[] { a,b with { ValidCount=0 } }).Decisions.Single().Reason == "InvalidPriceEvidence", "Phase 3 audit: invalid evidence");
        check(TelegramScanService.ConsolidateReferenceGroups(new[] { a,b with { MaxPriceBillion=4.08m } }).Decisions.Single().Reason == "PriceSpreadExceeded", "Phase 3 audit: price conflict");
        var extremes = new[] { a,b,Sample("Other","",5m) }.Select((x,i) => x with { Model="Model"+i, Status="PriceSpreadExceeded", MinPriceBillion=2.178m }).ToArray();
        check(TelegramScanService.FindRepeatedRejectedPrices(extremes).Length == 1, "Phase 3 audit: repeated rejected extreme");
        check(TelegramScanService.FindRepeatedRejectedPrices(extremes.Take(2)).Length == 0, "Phase 3 audit: insufficient cross-model evidence");
        var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "ArchiveComparison.sql"));
        check(sql.Contains("FROM CatalogLookup L") && sql.Contains("F.CleanModel AS Model"),
            "Archive SQL includes catalog lookup and cleaned model");
        check(sql.Contains("Proof.PriceEvidenceMissing = 1") && sql.Contains("FROM #Validation WHERE Reason = 'Eligible'"),
            "SQL excludes prices without their own vehicle evidence before grouping");
        check(sql.Contains("WHEN Transmission = 'Automatic'") && sql.Contains("WHEN Transmission = 'Manual'"),
            "Phase 21 SQL: technical gearbox evidence is retained during grouping");
        check(!System.Text.RegularExpressions.Regex.IsMatch(sql, @"\b(?:GREATEST|LEAST)\s*\(", System.Text.RegularExpressions.RegexOptions.IgnoreCase) &&
              sql.Contains("OPENJSON(N'[\"' + REPLACE(STRING_ESCAPE"),
            "Scan recovery: stable ordered token splitting and mileage peers do not require SQL Server 2022");

        // The deadline must cancel the underlying task and await cooperative cleanup,
        // not release the scan lock while the operation continues in the background.
        var cleanedUp = false;
        try
        {
            await TelegramScanBackgroundService.RunWithDeadlineAsync(async token =>
            {
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                finally { cleanedUp = true; }
                return new TelegramScanOutcome(200, new { });
            }, TimeSpan.FromMilliseconds(50), CancellationToken.None);
            check(false, "Scan deadline rejects an indefinitely waiting operation");
        }
        catch (TimeoutException)
        {
            check(cleanedUp, "Scan deadline cancels the operation and waits for cleanup");
        }
        using (var shutdown = new CancellationTokenSource())
        {
            shutdown.Cancel();
            try
            {
                await TelegramScanBackgroundService.RunWithDeadlineAsync(async token =>
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    return new TelegramScanOutcome(200, new { });
                }, TimeSpan.FromSeconds(1), shutdown.Token);
                check(false, "Host shutdown cancellation must propagate");
            }
            catch (OperationCanceledException) { check(true, "Host shutdown is not misclassified as a scan timeout"); }
        }
        var fastResult = await TelegramScanBackgroundService.RunWithDeadlineAsync(
            _ => Task.FromResult(new TelegramScanOutcome(200, new { })), TimeSpan.FromSeconds(1), CancellationToken.None);
        check(fastResult.StatusCode == 200, "Scan deadline preserves a successful outcome");

        var server = Environment.GetEnvironmentVariable("CARSHOW_TEST_SQL_SERVER");
        if (string.IsNullOrWhiteSpace(server))
        {
            Console.WriteLine("SKIP: SQL Server integration checks require CARSHOW_TEST_SQL_SERVER.");
            return;
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = deadline.Token;
        var configuration = new SqlConnectionStringBuilder(server)
        {
            InitialCatalog = "master",
            Pooling = false,
            ConnectTimeout = 3
        };
        await using var admin = new SqlConnection(configuration.ConnectionString);
        while (true)
        {
            try
            {
                await admin.OpenAsync(ct);
                break;
            }
            catch (SqlException) when (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }

        var databaseName = "CarShowArchiveTest_" + Guid.NewGuid().ToString("N");
        configuration.InitialCatalog = databaseName;
        var options = new DbContextOptionsBuilder<CarShowContext>()
            .UseSqlServer(configuration.ConnectionString).Options;
        await using var cleanup = new CarShowContext(options);
        try
        {
            await cleanup.Database.EnsureCreatedAsync(ct);
            await using var sqlConnection = new SqlConnection(configuration.ConnectionString);
            await sqlConnection.OpenAsync(ct);
            await VerifyScanJobRecoveryAsync(configuration.ConnectionString, sqlConnection, check, ct);
            await VerifyStatusReadIsolationAsync(configuration.ConnectionString, sqlConnection, check, ct);
            await VerifyAsync(sqlConnection, options, configuration.ConnectionString, sql, check, ct);
        }
        finally
        {
            await using var drop = admin.CreateCommand();
            drop.CommandText = $"DROP DATABASE IF EXISTS [{databaseName}]";
            await drop.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    private static async Task VerifyScanJobRecoveryAsync(string connectionString, SqlConnection sqlConnection,
        Action<bool, string> check, CancellationToken ct)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:CarShow"] = connectionString }).Build();
        var status = new TelegramScanStatus(configuration);
        await status.EnsureSchemaAsync(ct);
        check(JsonSerializer.SerializeToElement(await status.ReadAsync(ct)).GetProperty("status").GetString() == "Pending",
            "Scan recovery: empty jobs report Pending");
        long completedId;
        await using (var live = status.CreateLockConnection())
        {
            await live.OpenAsync(ct);
            check(await TelegramScanStatus.AcquireScanLockAsync(live, 0, ct) >= 0,
                "Scan recovery: worker owns exclusive session lock");
            completedId = await status.StartAsync(live, ct);
            await status.UpdateAsync(completedId, "Completed", 0, new TelegramScanOutcome(200, new { ReferenceCount = 1 }), null, ct);
            await status.StartAsync(live, ct);
            // Make the job old enough for a recovery probe without waiting 30s.
            await ExecuteAsync(sqlConnection, "UPDATE dbo.TelegramScanJobs SET StartedAt = DATEADD(minute, -10, SYSDATETIMEOFFSET()) WHERE Status = N'Running';", ct);
            var active = JsonSerializer.SerializeToElement(await status.ReadAsync(ct));
            check(active.GetProperty("status").GetString() == "Running" && active.GetProperty("error").ValueKind == JsonValueKind.Null,
                "Scan recovery: old but locked active job is never marked failed");
            var activeResults = JsonSerializer.SerializeToElement(await status.ReadResultsAsync(ct));
            check(activeResults.GetProperty("status").GetString() == "Running", "Scan recovery: results polling does not interrupt an active scan");
        } // Simulate process loss: dedicated SQL session and its lock are released.
        var recovered = JsonSerializer.SerializeToElement(await status.ReadAsync(ct));
        check(recovered.GetProperty("status").GetString() == "Failed" &&
              recovered.GetProperty("finishedAt").ValueKind != JsonValueKind.Null &&
              recovered.GetProperty("error").GetString()!.Contains("without recording a final scan result"),
            "Scan recovery: status polling terminates an orphaned Running job with explicit error");
        var failedResults = JsonSerializer.SerializeToElement(await status.ReadResultsAsync(ct));
        check(failedResults.GetProperty("status").GetString() == "Failed" && failedResults.GetProperty("error").ValueKind == JsonValueKind.String,
            "Scan recovery: failure is available without a completed scan export");
        await using (var command = sqlConnection.CreateCommand())
        {
            command.CommandText = "SELECT COUNT(*) FROM dbo.TelegramScanJobs WHERE Id = @id AND Status = N'Completed' AND ResultsJson IS NOT NULL";
            command.Parameters.AddWithValue("@id", completedId);
            check(Convert.ToInt32(await command.ExecuteScalarAsync(ct)) == 1,
                "Scan recovery: prior completed result remains intact");
        }
        // Verify recovery also works when the caller uses only the results endpoint.
        await using (var live = status.CreateLockConnection())
        {
            await live.OpenAsync(ct);
            check(await TelegramScanStatus.AcquireScanLockAsync(live, 0, ct) >= 0,
                "Scan recovery: another worker can acquire the released lock");
            await status.StartAsync(live, ct);
            await ExecuteAsync(sqlConnection, "UPDATE dbo.TelegramScanJobs SET StartedAt = DATEADD(minute, -10, SYSDATETIMEOFFSET()) WHERE Status = N'Running';", ct);
        }
        var resultRecovery = JsonSerializer.SerializeToElement(await status.ReadResultsAsync(ct));
        check(resultRecovery.GetProperty("status").GetString() == "Failed", "Scan recovery: results polling independently reconciles an orphan");
    }

    private static async Task VerifyStatusReadIsolationAsync(string connectionString, SqlConnection sqlConnection,
        Action<bool, string> check, CancellationToken ct)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:CarShow"] = connectionString }).Build();
        var owner = new TelegramScanStatus(configuration);
        var login = "ScanStatusReader_" + Guid.NewGuid().ToString("N");
        var password = "Test!aA1" + Guid.NewGuid().ToString("N");
        // Dedicated least-privilege SQL identity in the disposable integration DB.
        // No production credentials, permissions, or schema are touched by this test.
        await ExecuteAsync(sqlConnection, $"CREATE LOGIN [{login}] WITH PASSWORD = '{password}', CHECK_POLICY = OFF;", ct);
        try
        {
            await ExecuteAsync(sqlConnection, $"CREATE USER [{login}] FOR LOGIN [{login}]; GRANT SELECT ON dbo.TelegramScanJobs TO [{login}]; GRANT SELECT ON dbo.Cars TO [{login}];", ct);
            var limitedConnection = new SqlConnectionStringBuilder(connectionString)
                { UserID = login, Password = password, IntegratedSecurity = false, Pooling = false }.ConnectionString;
            var limitedConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:CarShow"] = limitedConnection }).Build();
            var reader = new TelegramScanStatus(limitedConfig);
            var options = new DbContextOptionsBuilder<CarShowContext>().UseSqlServer(limitedConnection).Options;
            await using var context = new CarShowContext(options);
            // These GET actions do not use the queue; the controller is tested with the
            // actual restricted SQL connection and context rather than a mocked status.
            var controller = new TelegramManagementController(null!, reader, context);
            long staleId;
            await using (var c = owner.CreateLockConnection())
            {
                await c.OpenAsync(ct);
                staleId = await owner.StartAsync(c, ct);
            }
            await ExecuteAsync(sqlConnection, $"UPDATE dbo.TelegramScanJobs SET StartedAt = DATEADD(minute, -10, SYSDATETIMEOFFSET()) WHERE Id = {staleId};", ct);
            // Reproduce the old regression: GET called this UPDATE before reading and
            // threw a real SQL permission error despite the SELECT being permitted.
            await using (var limitedLock = reader.CreateLockConnection())
            {
                await limitedLock.OpenAsync(ct);
                check(await TelegramScanStatus.AcquireScanLockAsync(limitedLock, 0, ct) >= 0,
                    "Status API regression: restricted login can acquire the session lock");
                try
                {
                    await TelegramScanStatus.RecoverRunningJobsAsync(limitedLock, ct);
                    check(false, "Status API regression must reproduce denied recovery UPDATE");
                }
                catch (SqlException ex) when (ex.Number == 229)
                {
                    check(true, "Status API regression reproduced: optional recovery UPDATE gets SQL 229 with SELECT-only account");
                }
            }
            var deniedRecovery = JsonSerializer.SerializeToElement(((OkObjectResult)await controller.GetStatus(ct)).Value);
            check(deniedRecovery.GetProperty("status").GetString() == "Running" &&
                  deniedRecovery.GetProperty("recoveryWarning").ValueKind == JsonValueKind.String &&
                  deniedRecovery.GetProperty("error").ValueKind == JsonValueKind.String,
                "Status API: actual GET returns saved Running state and explicit warning even when recovery SQL is denied");
            var reportDespiteRecovery = JsonSerializer.SerializeToElement(((OkObjectResult)await controller.GetResults(ct)).Value);
            check(reportDespiteRecovery.GetProperty("status").GetString() == "Running" &&
                  reportDespiteRecovery.GetProperty("recoveryWarning").ValueKind == JsonValueKind.String &&
                  reportDespiteRecovery.GetProperty("results").GetProperty("ReferenceSource").GetString() == "PersistedApprovedCars",
                "Status API: actual report GET preserves status and existing approved-reference fallback despite denied recovery");
            // Now recover with the real writer and confirm the restricted GET displays
            // final status without needing to acquire a scan lock or perform an UPDATE.
            var recovered = JsonSerializer.SerializeToElement(await owner.ReadAsync(ct));
            check(recovered.GetProperty("status").GetString() == "Failed", "Status API: authorized recovery remains functional");
            var terminal = JsonSerializer.SerializeToElement(((OkObjectResult)await controller.GetStatus(ct)).Value);
            check(terminal.GetProperty("status").GetString() == "Failed" && terminal.GetProperty("recoveryWarning").ValueKind == JsonValueKind.Null,
                "Status API: terminal status read requires no recovery authority");

            // Reproduce the other old GET failure on a legacy schema: the previous
            // controller called EnsureSchemaAsync and tried ALTER TABLE on every poll.
            await ExecuteAsync(sqlConnection, "ALTER TABLE dbo.TelegramScanJobs DROP COLUMN ResultsJson;", ct);
            try
            {
                await reader.EnsureSchemaAsync(ct);
                check(false, "Status API regression must reproduce denied legacy schema ALTER");
            }
            catch (SqlException ex) when (ex.Number is 229 or 1088 or 15151 or 4902)
            {
                check(true, "Status API regression reproduced: legacy report column cannot be initialized by restricted login");
            }
            var legacyStatus = JsonSerializer.SerializeToElement(((OkObjectResult)await controller.GetStatus(ct)).Value);
            var legacyReport = JsonSerializer.SerializeToElement(((OkObjectResult)await controller.GetResults(ct)).Value);
            check(legacyStatus.GetProperty("status").GetString() == "Failed" &&
                  legacyReport.GetProperty("status").GetString() == "Failed" &&
                  legacyReport.GetProperty("reportWarning").ValueKind == JsonValueKind.String,
                "Status API: both actual GET actions work against legacy report schema without DDL");
            await using (var columnCheck = sqlConnection.CreateCommand())
            {
                columnCheck.CommandText = "SELECT CASE WHEN COL_LENGTH(N'dbo.TelegramScanJobs', N'ResultsJson') IS NULL THEN 0 ELSE 1 END;";
                check(Convert.ToInt32(await columnCheck.ExecuteScalarAsync(ct)) == 0,
                    "Status API: legacy report GET does not modify schema");
            }
            await owner.EnsureSchemaAsync(ct);
            await ExecuteAsync(sqlConnection, "UPDATE dbo.TelegramScanJobs SET ChannelErrors = N'not-json', ResultsJson = N'not-json' WHERE Id = (SELECT MAX(Id) FROM dbo.TelegramScanJobs);", ct);
            var badChannels = JsonSerializer.SerializeToElement(((OkObjectResult)await controller.GetStatus(ct)).Value);
            var badReport = JsonSerializer.SerializeToElement(((OkObjectResult)await controller.GetResults(ct)).Value);
            check(badChannels.GetProperty("status").GetString() == "Failed" && badChannels.GetProperty("dataWarning").ValueKind == JsonValueKind.String &&
                  badReport.GetProperty("status").GetString() == "Failed" && badReport.GetProperty("reportWarning").ValueKind == JsonValueKind.String,
                "Status API: corrupt saved JSON cannot hide scan status; explicit warnings and fallback remain available");
        }
        finally
        {
            await ExecuteAsync(sqlConnection, $"DROP USER IF EXISTS [{login}]; DROP LOGIN [{login}];", CancellationToken.None);
        }
    }

    private static async Task VerifyAsync(SqlConnection sqlConnection, DbContextOptions<CarShowContext> options,
        string configuredConnectionString, string sql, Action<bool, string> check, CancellationToken ct)
    {
        await ExecuteAsync(sqlConnection, """
            CREATE TABLE dbo.TelegramRawArchiveSnapshots (
                Id bigint IDENTITY PRIMARY KEY,
                ChannelUsername nvarchar(128) NOT NULL,
                TelegramMessageId bigint NOT NULL,
                PublishedAt datetimeoffset NOT NULL,
                CollectedAt datetimeoffset NOT NULL,
                Metadata nvarchar(max) NULL
            );
            """, ct);
        // Exercise the same RunOnceAsync orchestration used by the manual scan queue,
        // not just TelegramScanService or the query in isolation.
        var workerConfiguration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:CarShow"] = configuredConnectionString }).Build();
        var workerStatus = new TelegramScanStatus(workerConfiguration);
        var workerServices = new ServiceCollection()
            .AddScoped(_ => new CarShowContext(options))
            .AddScoped(sp => new TelegramScanService(NullLogger<TelegramScanService>.Instance,
                sp.GetRequiredService<CarShowContext>()));
        await using var workerProvider = workerServices.BuildServiceProvider();
        using var worker = new TelegramScanBackgroundService(workerProvider.GetRequiredService<IServiceScopeFactory>(),
            workerStatus, NullLogger<TelegramScanBackgroundService>.Instance, workerConfiguration);
        var emptyWorker = await worker.RunOnceAsync(ct);
        var workerCompleted = JsonSerializer.SerializeToElement(await workerStatus.ReadResultsAsync(ct));
        check(emptyWorker.StatusCode == 200 && workerCompleted.GetProperty("status").GetString() == "Completed" &&
              workerCompleted.GetProperty("results").ValueKind == JsonValueKind.Object,
            "Scan recovery: actual worker writes Completed and exportable results even for empty archive");
        await ExecuteAsync(sqlConnection, "INSERT dbo.Catalog (CompanyName, CarName, TrimName, IsDelete) VALUES (N'ایران خودرو', N'دنا', N'اتومات', 0), (N'ایران خودرو', N'دنا', N'دنده', 0);", ct);
        var baseTime = DateTimeOffset.UtcNow.AddMinutes(-10);
        long id = 0;

        async Task AddAd(string model, string trim, string year, string price, string? text = null,
            long? messageId = null, int seconds = 0, bool isSale = true, int version = 2, string condition = "Zero", int? mileage = null, string transmission = "Manual", bool priceEvidence = true, string? blockEvidence = null, string channel = "test", DateTimeOffset? publishedAt = null)
        {
            var currentId = ++id;
            var metadata = JsonSerializer.Serialize(new
            {
                Version = version,
                OriginalText = (text ?? "Ad " + currentId) + (priceEvidence ? "\nقیمت " + price : ""),
                Vehicles = new[] { new { Model = model, Trim = trim, Year = year, Price = price, IsSale = isSale, Condition = condition, Mileage = mileage, Transmission = transmission, BlockEvidence = blockEvidence, SaleStatus = isSale ? "Available" : "Sold" } }
            });
            await using var command = sqlConnection.CreateCommand();
            command.CommandText = """
                INSERT dbo.TelegramRawArchiveSnapshots (ChannelUsername, TelegramMessageId, PublishedAt, CollectedAt, Metadata)
                VALUES (@channel, @id, @published, @collected, @metadata);
                """;
            command.Parameters.Add("@channel", SqlDbType.NVarChar, 128).Value = channel;
            command.Parameters.Add("@id", SqlDbType.BigInt).Value = messageId ?? currentId;
            command.Parameters.Add("@published", SqlDbType.DateTimeOffset).Value = publishedAt ?? baseTime;
            command.Parameters.Add("@collected", SqlDbType.DateTimeOffset).Value = baseTime.AddSeconds(seconds);
            command.Parameters.Add("@metadata", SqlDbType.NVarChar, -1).Value = metadata;
            await command.ExecuteNonQueryAsync(ct);
        }

        await AddAd("Validation used", "Trim", "2026", "3000", condition: "Used");
        await AddAd("Validation mileage", "Trim", "2025", "3000", mileage: 500);
        await AddAd("صفر", "", "2026", "3000");
        await AddAd("Validation multiple", "Trim", "2099", "bad", condition: "Used");
        await AddAd("207", "Validation unknown gearbox", "2026", "3000", transmission: "Unknown");
        await AddAd("Validation future", "Trim", "2099", "3000");
        await AddAd("دنا", "اتوماتیک", "۱۴۰۵", "۳,۹ میلیارد", "duplicate");
        await AddAd("دنا", "اتوماتیک", "۱۴۰۵", "۳,۹ میلیارد", "duplicate");
        await AddAd("دنا", "اتوماتیک", "405", "4050", messageId: 500);
        await AddAd("دنا", "اتوماتیک", "405", "4000", messageId: 500, seconds: 1);
        await AddAd("دنا", "اتوماتیک", "405", "3950", messageId: 500, seconds: 1);
        await AddAd("دنا", "اتوماتیک", "۰۴", "4100000");
        await AddAd("دنا", "اتوماتیک", "2025", "۴۱۵۰ میلیون");
        await AddAd("دنا", "اتوماتیک", "1405", "3940", "دنا ۱۲ هزار کیلومتر کارکرد");
        await AddAd("دنا", "اتوماتیک", "1405", "3955", "دنا ۵ هزار کیلومتر کارکرد");
        await AddAd("Used only", "Trim", "1405", "3000", "کارکرد 12000 کیلومتر");
        await AddAd("ایران خودرو دنا", "دنده", "2026", "2500");
        await AddAd("ایران خودرو دنا", "دنده", "1405", "2530");
        await AddAd("دنا", "   ", "1405", "2500");
        await AddAd("دنا", "   ", "1405", "2530");
        await AddAd("Ignored buyer", "Trim", "2026", "4000", isSale: false);
        await AddAd("Ignored archive version", "Trim", "2026", "4000", version: 1);
        await AddAd("Single Single", "Trim", "2026", "2500", condition: "Unknown");
        await AddAd("Conflicting", "Trim", "2026", "2000");
        await AddAd("Conflicting", "Trim", "2026", "4000");
        foreach (var price in new[] { "1000", "2000", "3000", "4000" })
            await AddAd("No consensus", "Trim", "2026", price);
        foreach (var price in new[] { "2800", "3000", "3200" })
            await AddAd("Dispersion", "Trim", "2026", price);
        foreach (var price in new[] { "3000", "3050", "3100", "5500" })
            await AddAd("Outlier", "Trim", "2026", price);

        var oldYear = new Car
        {
            Name = "دنا اتومات", ImageName = "2025.jpg", IsReferenceApproved = true,
            Description = LegacyDescription("دنا", "اتوماتیک", "2025")
        };
        var sameTrimOtherYear = new Car
        {
            Name = "دنا اتومات", ImageName = "2026.jpg", IsReferenceApproved = true,
            Description = LegacyDescription("دنا", "اتوماتیک", "2026")
        };
        var historyOnly = new Car { Name = "Historical", Slug = "archive-test-historical", IsReferenceApproved = true };
        var orderOnly = new Car { Name = "Ordered", Slug = "archive-test-ordered", IsReferenceApproved = true };
        var existingTip = new Tip { Name = "اتوماتیک" };
        var catalogCompany = new Company { Name = "ایران خودرو" };
        var catalogModel = new CarModel { Name = "دنا", ImageName = "/images/cars/model-dena.png" };
        var catalogCar = new Car
        {
            Name = "Catalog Dena", Slug = "catalog-test-dena", ImageName = "/images/cars/catalog-dena.png",
            Company = catalogCompany, CarModel = catalogModel, Tip = existingTip
        };
        await using (var setup = new CarShowContext(options))
        {
            setup.Tips.Add(existingTip);
            setup.Companies.Add(catalogCompany);
            setup.Cars.AddRange(oldYear, sameTrimOtherYear, historyOnly, orderOnly, catalogCar, new Car { Name = "Obsolete" });
            await setup.SaveChangesAsync(ct);
            setup.CarPriceHistories.AddRange(new CarPriceHistory { CarId = oldYear.Id },
                new CarPriceHistory { CarId = historyOnly.Id });
            setup.Orders.Add(new Order
            {
                CarId = orderOnly.Id, User = new User { Name = "Test" }, Role = new Role { RoleName = "Test" }
            });
            await setup.SaveChangesAsync(ct);
        }

        var before = await ReadCarsAsync(options, ct);
        var manualRows = new List<string>();
        await using (var command = sqlConnection.CreateCommand())
        {
            command.CommandText = sql;
            await using var reader = await command.ExecuteReaderAsync(ct);
            // The SQL supplies raw gearbox counts and per-block paint evidence; resolved public fields are computed by C#.
            var resultProperties = typeof(ArchiveComparisonResult).GetProperties();
            var resultOrdinals = resultProperties.Select(property =>
                property.Name is nameof(ArchiveComparisonResult.Transmission)
                    or nameof(ArchiveComparisonResult.TransmissionSource)
                    or nameof(ArchiveComparisonResult.Color)
                    or nameof(ArchiveComparisonResult.ColorSource)
                    or nameof(ArchiveComparisonResult.AvailableColors)
                    ? -1 : reader.GetOrdinal(property.Name)).ToArray();
            var displayTrim = reader.GetOrdinal("تیپ از آرشیو");
            var displayYear = reader.GetOrdinal("سال ساخت میلادی");
            var trim = reader.GetOrdinal(nameof(ArchiveComparisonResult.Trim));
            var year = reader.GetOrdinal(nameof(ArchiveComparisonResult.Year));
            var displayFieldsMatch = true;
            while (await reader.ReadAsync(ct))
            {
                var gearbox = ReferenceTransmissionResolver.Resolve(
                    reader.GetString(reader.GetOrdinal(nameof(ArchiveComparisonResult.Model))),
                    reader.GetString(trim), reader.GetInt32(year),
                    reader.GetInt32(reader.GetOrdinal(nameof(ArchiveComparisonResult.AutomaticCount))),
                    reader.GetInt32(reader.GetOrdinal(nameof(ArchiveComparisonResult.ManualCount))),
                    reader.GetInt32(reader.GetOrdinal(nameof(ArchiveComparisonResult.UnresolvedTransmissionEvidenceCount))));
                var paint = ReferenceColorResolver.ResolveEvidence(
                    reader.IsDBNull(reader.GetOrdinal("ColorEvidence"))
                        ? null : reader.GetString(reader.GetOrdinal("ColorEvidence")));
                manualRows.Add(Key(resultOrdinals.Select((ordinal, index) => ordinal < 0
                    ? resultProperties[index].Name switch
                    {
                        nameof(ArchiveComparisonResult.Transmission) => gearbox.Transmission,
                        nameof(ArchiveComparisonResult.TransmissionSource) => gearbox.Source,
                        nameof(ArchiveComparisonResult.Color) => paint.Color,
                        nameof(ArchiveComparisonResult.ColorSource) => paint.Source,
                        nameof(ArchiveComparisonResult.AvailableColors) => JsonSerializer.Serialize(paint.AvailableColors),
                        _ => null
                    }
                    : reader.IsDBNull(ordinal) ? null : Convert.ToString(reader.GetValue(ordinal), CultureInfo.InvariantCulture))));
                displayFieldsMatch &= reader.GetString(displayTrim) == reader.GetString(trim)
                    && reader.GetInt32(displayYear) == reader.GetInt32(year);
            }
            check(displayFieldsMatch, "The SQL display columns use the archived trim and normalized year");
        }

        await using (var context = new CarShowContext(options))
        {
            var diagnosis = await new TelegramScanService(NullLogger<TelegramScanService>.Instance, context)
                .DiagnoseRejectionsAsync(ct);
            var validation = JsonSerializer.SerializeToElement(diagnosis.Value).GetProperty("validationReport");
            var reasons = validation.GetProperty("ByReason");
            var usedValidation = validation.GetProperty("Items").EnumerateArray().Where(x => x.GetProperty("IsUsed").GetBoolean()).ToArray();
            check(usedValidation.Count(x => x.GetProperty("Reason").GetString() == "Eligible") == 5,
                "Market reference includes used and positive mileage across years: " +
                string.Join("; ", usedValidation.Select(x => x.GetProperty("Model") + "/" + x.GetProperty("Reason") + "/" + x.GetProperty("RawPrice"))));
            check(validation.GetProperty("UnconfirmedEligible").GetInt32() == 1 && validation.GetProperty("Items").EnumerateArray().All(x => !x.GetProperty("IsUsed").GetBoolean() || !x.GetProperty("ConditionUnconfirmed").GetBoolean()), "Validation retains unconfirmed condition without claiming zero and distinguishes confirmed used evidence");
            var flags = validation.GetProperty("IndependentCounts");
            check(flags.GetProperty("InvalidPrice").GetInt32() >= 1 && flags.GetProperty("InvalidYear").GetInt32() >= 2, "Independent price and year checks include used rows");
            check(validation.GetProperty("Items").EnumerateArray().Any(x => x.GetProperty("Model").GetString() == "صفر" && x.GetProperty("InvalidIdentity").GetBoolean()), "Reject zero as vehicle model");
            check(reasons.GetProperty("UnknownIdentity").GetInt32() == 2, "Validation quarantines unknown 207 gearbox");
            check(reasons.GetProperty("InvalidYear").GetInt32() >= 1, "Validation rejects future year");
            check(reasons.GetProperty("DuplicateAdvertisement").GetInt32() >= 1, "Validation reports duplicate advertisement");
            check(validation.GetProperty("Total").GetInt32() == validation.GetProperty("Items").GetArrayLength(), "Validation report reconciles every extracted row");
            var groups = JsonSerializer.SerializeToElement(diagnosis.Value).GetProperty("Groups").EnumerateArray().ToArray();
            var appRows = groups.Select(group => Key(group.EnumerateObject().Select(property =>
                property.Value.ValueKind == JsonValueKind.Null ? null : property.Value.ToString())));
            check(manualRows.Order(StringComparer.Ordinal).SequenceEqual(appRows.Order(StringComparer.Ordinal)),
                "Application rows match direct SQL execution across all scan data columns");
            Console.WriteLine("Market reference groups: " + JsonSerializer.Serialize(groups));
            check(groups.Length == 13 && groups.Count(group => group.GetProperty("Status").GetString() == "Approved") == 9 &&
                  groups.Count(group => group.GetProperty("Status").GetString() == "PriceSpreadExceeded") == 4,
                "Nine groups are approved and four wide-spread groups are rejected after condition separation");
            var single = groups.Single(group => group.GetProperty("Model").GetString() == "single");
            check(single.GetProperty("TotalCount").GetInt32() == 1 &&
                  single.GetProperty("CompanyId").ValueKind == JsonValueKind.Null &&
                  single.GetProperty("CompanyName").ValueKind == JsonValueKind.Null &&
                  single.GetProperty("ReferencePriceToman").GetInt64() == 2_500_000_000L,
                "A single eligible advertisement provides its own reference price");
            var pair = groups.Single(group => group.GetProperty("Model").GetString() == "conflicting");
            check(pair.GetProperty("ReferencePriceToman").ValueKind == JsonValueKind.Null &&
                  pair.GetProperty("Status").GetString() == "PriceSpreadExceeded",
                "Two eligible prices with a wide spread are rejected");
            var outlier = groups.Single(group => group.GetProperty("Model").GetString() == "outlier");
            check(outlier.GetProperty("ReferencePriceToman").ValueKind == JsonValueKind.Null &&
                  outlier.GetProperty("Status").GetString() == "PriceSpreadExceeded" &&
                  outlier.GetProperty("ValidCount").GetInt32() == 4 &&
                  outlier.GetProperty("RemovedCount").GetInt32() == 0,
                "A wider group is rejected without silently removing prices");
            var deduplicated = groups.Single(group => group.GetProperty("Trim").GetString() == "اتوماتیک" &&
                                                       group.GetProperty("Year").GetInt32() == 2026 &&
                                                       group.GetProperty("Condition").GetString() == "Zero");
            check(deduplicated.GetProperty("CompanyName").GetString() == "ایران خودرو" &&
                  deduplicated.GetProperty("CompanyId").GetInt64() == catalogCompany.Id &&
                  deduplicated.GetProperty("Model").GetString() == "دنا" &&
                  deduplicated.GetProperty("TotalCount").GetInt32() == 2 &&
                  deduplicated.GetProperty("ReferencePriceBillion").GetDecimal() == 3.925m &&
                  deduplicated.GetProperty("ReferencePriceToman").GetInt64() == 3_925_000_000L,
                "The newest tied snapshot wins; duplicate ads across messages count once in the zero group");
            var usedDena = groups.Single(group => group.GetProperty("Model").GetString() == "دنا" &&
                group.GetProperty("Trim").GetString() == "اتوماتیک" &&
                group.GetProperty("Year").GetInt32() == 2026 &&
                group.GetProperty("Condition").GetString() == "Used");
            check(usedDena.GetProperty("TotalCount").GetInt32() == 2 &&
                  usedDena.GetProperty("ReferencePriceToman").GetInt64() == 3_948_000_000L,
                "21.1 legacy positive mileage forms its own reference even inside the former spread threshold");
        }
        check((await ReadCarsAsync(options, ct)).SequenceEqual(before), "Diagnostics leaves cars intact");

        await ExecuteAsync(sqlConnection, """
            ALTER TABLE dbo.Cars WITH NOCHECK ADD CONSTRAINT CK_Test_Archive_Reject
                CHECK (Name <> N'ایران خودرو دنا دنده');
            """, ct);
        try
        {
            await ScanAsync(options, ct);
            check(false, "Insertion should have failed");
        }
        catch (DbUpdateException)
        {
            check((await ReadCarsAsync(options, ct)).SequenceEqual(before), "Failed insertion rolls back deletion and updates");
        }
        await ExecuteAsync(sqlConnection, "ALTER TABLE dbo.Cars DROP CONSTRAINT CK_Test_Archive_Reject;", ct);

        // Hold the archive table to keep the first scan in progress while the second attempts entry.
        await using (var blocker = sqlConnection.CreateCommand())
        {
            blocker.CommandText = "BEGIN TRANSACTION; SELECT COUNT(*) FROM dbo.TelegramRawArchiveSnapshots WITH (TABLOCKX, HOLDLOCK);";
            await blocker.ExecuteScalarAsync(ct);
        }
        var scan = ScanAsync(options, ct);
        TelegramScanOutcome concurrent;
        try
        {
            concurrent = await ScanAsync(options, ct);
        }
        finally
        {
            await ExecuteAsync(sqlConnection, "ROLLBACK TRANSACTION;", ct);
        }
        check(concurrent.StatusCode == 409, "Overlapping final scans are prevented");
        var result = JsonSerializer.SerializeToElement((await scan).Value);
        var rejections = result.GetProperty("RejectedByReason");
        check(result.GetProperty("activeReferenceCars").GetInt32() == 9 &&
              result.GetProperty("deletedCars").GetInt32() == 0 &&
              result.GetProperty("insertedCars").GetInt32() == 8 &&
              result.GetProperty("retainedHistoricalCars").GetInt32() == 4 &&
              rejections.GetProperty("PriceSpreadExceeded").GetInt32() == 4 && result.GetProperty("rejectedGroups").GetInt32() == 4,
            "Refresh counts actual writes, retained dependents, active references and SQL rejection statuses");

        var cars = await ReadCarsAsync(options, ct);
        var active = cars.Where(car => car.Approved && !car.Deleted).ToList();
        check(cars.Single(car => car.Name == "Obsolete") == before.Single(car => car.Name == "Obsolete"), "22.8: manual inventory is unchanged");
        check(active.Count == 9 && active.Select(car => car.Slug).Distinct().Count() == 9 &&
              active.Count(car => car.Name.Contains("دنا", StringComparison.Ordinal)) == 5 &&
              active.Single(car => car.Name == "single trim").Price == 2_500_000_000m &&
              !active.Any(car => car.Name == "conflicting Trim" || car.Name == "conflicting trim"),
            "One active vehicle per approved SQL row, across manufacturing years and trims");
        check(active.Single(car => car.Id == oldYear.Id).Image == "2025.jpg" &&
              active.Single(car => car.Price == 3_925_000_000m).Image == "2026.jpg" &&
              active.Single(car => car.Price == 3_948_000_000m).Image == "2026.jpg",
            "Exact identity retains each model year's image");
        check(cars.Single(car => car.Id == catalogCar.Id).Image == catalogCar.ImageName &&
              active.Single(car => car.Name == "ایران خودرو دنا دنده").Image == catalogModel.ImageName &&
              active.Single(car => car.Name == "دنا").Image == catalogModel.ImageName &&
              active.Single(car => car.Name == "single trim").Image == "",
            "Catalog rows survive scans and exact or unambiguous archive model matches inherit the uploaded image");
        check(cars.Single(car => car.Id == historyOnly.Id).Deleted && cars.Single(car => car.Id == orderOnly.Id).Deleted,
            "Unmatched vehicles with history or orders are retired");
        await using (var context = new CarShowContext(options))
        {
            var refreshed = await context.Cars.Where(car => car.IsReferenceApproved && !car.IsDelete)
                .Select(car => new { car.Id, car.Name, car.MarketPrice, car.CarModelId, car.TipId, Trim = car.Tip!.Name })
                .ToListAsync(ct);
            check(refreshed.Single(car => car.Name == "دنا").TipId is null &&
                  refreshed.Where(car => car.Name.Contains("دنا")).All(car => car.CarModelId == catalogModel.Id) &&
                  refreshed.Single(car => car.Id == oldYear.Id).TipId == existingTip.Id &&
                  refreshed.Single(car => car.MarketPrice == 3_925_000_000m).TipId == existingTip.Id &&
                  refreshed.Single(car => car.MarketPrice == 3_948_000_000m).TipId == existingTip.Id &&
                  refreshed.Single(car => car.Name == "single trim").Trim == "trim",
                "Reference refresh stores a trim relation for new and retained cars and reuses existing trims");
            check(await context.CarPriceHistories.CountAsync(h => h.MarketPrice > 0, ct) == 9 &&
                  await context.CarPriceHistories.CountAsync(h => h.MarketPrice == 0, ct) == 2 &&
                  await context.Orders.CountAsync(ct) == 1,
                "22.6 initial reference history added; dependent history and orders survive replacement");
        }

        await ScanAsync(options, ct);
        var afterRepeat = await ReadCarsAsync(options, ct);
        check(afterRepeat.Where(car => car.Approved && !car.Deleted).Select(car => car.Slug).Order()
                .SequenceEqual(active.Select(car => car.Slug).Order()), "Repeated refreshes do not duplicate active vehicles");
        check(afterRepeat.Where(car => car.Approved && !car.Deleted).Select(car => car.Id).Order()
                .SequenceEqual(active.Select(car => car.Id).Order()), "22.9: repeated refresh preserves all active reference IDs");
        await ExecuteAsync(sqlConnection, "DELETE dbo.TelegramRawArchiveSnapshots;", ct);
        var empty = JsonSerializer.SerializeToElement((await ScanAsync(options, ct)).Value);
        check(empty.GetProperty("refreshSkipped").GetBoolean() &&
              empty.GetProperty("activeReferenceCars").GetInt32() == 9 &&
              (await ReadCarsAsync(options, ct)).SequenceEqual(afterRepeat), "Zero approved SQL groups preserve cars");

        // Isolated identity checks after the existing refresh regression checks.
        await ExecuteAsync(sqlConnection, "INSERT dbo.Catalog (CompanyName, CarName, TrimName, IsDelete) VALUES (N'ایران خودرو', N'207', N'اتوماتیک فلز', 0), (N'ایران خودرو', N'207', N'دنده فلز', 0);", ct);
        await AddAd("207", "اتوماتیک فلز", "2026", "4225");
        await AddAd("207", "اتوماتیک فلز فردا کفی", "2026", "4300", condition: "Used", mileage: 12000);
        await AddAd("207", "دنده فلز", "2026", "3000");
        await AddAd("207", "دنده فلز قابل", "2025", "3000");
        await AddAd("Archive model", "base trim", "2026", "3000");
        await AddAd("Archive model", "base trim", "2026", "3010");
        await AddAd("Archive model", "base trim", "2026", "3020");
        await AddAd("Archive model", "base trim extra", "2026", "3030");
        await AddAd("Archive model", "base trim different", "2026", "4000");
        await AddAd("Unknown model", "Unknown trim extra", "2026", "2500");
        await AddAd("Archive model", "base trim", "2026", "9000", publishedAt: baseTime.AddDays(-2));
        await using (var identityCommand = sqlConnection.CreateCommand())
        {
            identityCommand.CommandText = sql;
            await using var reader = await identityCommand.ExecuteReaderAsync(ct);
            var identityRows = new List<(string Model, string Trim, string Status, int Count)>();
            while (await reader.ReadAsync(ct))
                identityRows.Add((reader.GetString(reader.GetOrdinal("Model")),
                    reader.GetString(reader.GetOrdinal("Trim")),
                    reader.GetString(reader.GetOrdinal("Status")),
                    reader.GetInt32(reader.GetOrdinal("TotalCount"))));
            check(identityRows.Count == 8 &&
                identityRows.Count(x => x == ("207", "اتوماتیک فلز", "Approved", 1)) == 2 &&
                identityRows.Contains(("207", "دنده فلز", "Approved", 1)) &&
                identityRows.Contains(("unknown model", "unknown trim extra", "Approved", 1)) &&
                identityRows.Contains(("archive model", "base trim", "Approved", 3)) &&
                identityRows.Contains(("archive model", "base trim extra", "Approved", 1)) &&
                identityRows.Contains(("archive model", "base trim different", "Approved", 1)),
                "22.3/22.10: exclude stale ads, merge delivery suffixes only, preserve distinct trims and conditions");
        }
        // Regression: a fake 99-billion price copied from a mobile number
        // must not poison a legitimate 4.2-billion price group.
        await AddAd("Evidence isolated", "trim", "2026", "4200",
            "Evidence isolated 1405\n4/200", priceEvidence: false);
        await AddAd("Evidence isolated", "trim", "2026", "99.121142854 میلیارد",
            "Evidence isolated 1405\n99121142854", priceEvidence: false);
        await AddAd("Evidence year", "trim", "2026", "2026", "Evidence year مدل 2026", priceEvidence: false);
        await AddAd("Evidence mileage", "trim", "2026", "4200", "کارکرد 4200 کیلومتر", priceEvidence: false);
        await AddAd("Evidence substring", "trim", "2026", "4200", "قیمت 14200", priceEvidence: false);
        await AddAd("Evidence inline", "trim", "2026", "4240", blockEvidence: "خودرو نمونه مدل 2026\nقابل تحویل 4.240🔥", priceEvidence: false);
        await AddAd("Evidence grouped", "trim", "2026", "3250", blockEvidence: "خودرو نمونه مدل 2026\n3.250.000🔥", priceEvidence: false);
        await AddAd("Evidence toman", "trim", "2026", "4200", blockEvidence: "خودرو نمونه مدل 2026\nقیمت ۴٬۲۰۰٬۰۰۰٬۰۰۰ تومان", priceEvidence: false);
        await AddAd("Evidence decimal conflict", "trim", "2026", "3.9 میلیارد", blockEvidence: "قیمت 39 میلیارد", priceEvidence: false);
        await AddAd("Evidence affordable", "trim", "2026", "900", blockEvidence: "قیمت 900 میلیون", priceEvidence: false);
        await AddAd("Evidence contact 09120000000", "trim", "2026", "4200");
        await AddAd("Repeat Repeat", "option option", "2026", "4200");
        await AddAd("Ordered escape", "zeta zeta a\"b a\"b path\\name path\\name zeta", "2026", "4200");
        await using (var evidenceCommand = sqlConnection.CreateCommand())
        {
            evidenceCommand.CommandText = sql;
            await using var evidenceReader = await evidenceCommand.ExecuteReaderAsync(ct);
            var validIsolatedGroup = false;
            while (await evidenceReader.ReadAsync(ct))
            {
                if (evidenceReader.GetString(evidenceReader.GetOrdinal("Model")) == "evidence isolated" &&
                    evidenceReader.GetString(evidenceReader.GetOrdinal("Status")) == "Approved" &&
                    evidenceReader.GetInt32(evidenceReader.GetOrdinal("TotalCount")) == 1 &&
                    evidenceReader.GetDecimal(evidenceReader.GetOrdinal("ReferencePriceBillion")) == 4.2m)
                    validIsolatedGroup = true;
            }
            check(validIsolatedGroup, "SQL: invalid phone-derived price cannot reject healthy 4.2B group");
            check(await evidenceReader.NextResultAsync(ct), "SQL: evidence validation result set exists");
            var rejectedPhone = false;
            var invalidEvidenceModels = new HashSet<string>();
            var normalizedRepeat = false;
            var escapedOrderPreserved = false;
            var eligibleEvidence = new HashSet<string>();
            var identityContactRejected = false;
            while (await evidenceReader.ReadAsync(ct))
            {
                var model = evidenceReader.GetString(evidenceReader.GetOrdinal("Model"));
                if (evidenceReader.GetString(evidenceReader.GetOrdinal("Reason")) == "InvalidPrice")
                    invalidEvidenceModels.Add(model);
                if (evidenceReader.GetString(evidenceReader.GetOrdinal("Reason")) == "Eligible") eligibleEvidence.Add(model);
                if (model.StartsWith("evidence contact", StringComparison.Ordinal))
                    identityContactRejected = evidenceReader.GetString(evidenceReader.GetOrdinal("Reason")) == "UnknownIdentity";
                if (model == "repeat" && evidenceReader.GetString(evidenceReader.GetOrdinal("Trim")) == "option")
                    normalizedRepeat = true;
                if (model == "ordered escape" && evidenceReader.GetString(evidenceReader.GetOrdinal("Trim")) == "zeta a\"b path\\name zeta")
                    escapedOrderPreserved = true;
                var raw = evidenceReader.GetOrdinal("RawPrice");
                if (!evidenceReader.IsDBNull(raw) && evidenceReader.GetString(raw).StartsWith("99.121142854", StringComparison.Ordinal))
                    rejectedPhone = evidenceReader.GetString(evidenceReader.GetOrdinal("Reason")) == "InvalidPrice" &&
                                    evidenceReader.GetBoolean(evidenceReader.GetOrdinal("PriceEvidenceMissing"));
            }
            check(rejectedPhone, "SQL: historical mobile number price rejected before eligibility");
            check(invalidEvidenceModels.Contains("evidence year") && invalidEvidenceModels.Contains("evidence mileage") &&
                  invalidEvidenceModels.Contains("evidence substring"), "22.2: year, mileage and substring are not price evidence");
            check(normalizedRepeat, "21.2: adjacent duplicate trim tokens are normalized");
            check(escapedOrderPreserved, "Scan recovery: quotes and backslashes survive ordered token normalization; nonadjacent repetitions stay distinct");
            check(new[] { "evidence inline", "evidence grouped", "evidence toman", "evidence affordable" }.All(eligibleEvidence.Contains) &&
                invalidEvidenceModels.Contains("evidence decimal conflict") && identityContactRejected,
                "21.3/22.4 SQL accepts documented price formats, rejects decimal mismatch and contact identities");
        }
        // Phase 21: same Tara V4 / same model year / proven same gearbox must
        // form one price reference (4.150B and 4.160B differ by < 1.5%).
        // A proven manual or an unknown gearbox must never be guessed as auto.
        await AddAd("تارا", "v4", "2026", "4150", transmission: "Automatic", blockEvidence: "تارا v4 اتومات\\nقیمت 4150");
        await AddAd("تارا", "v4", "2026", "4160", transmission: "Automatic", blockEvidence: "تارا v4 اتومات\\nقیمت 4160");
        await AddAd("تارا", "v4", "2026", "4190", transmission: "Manual", blockEvidence: "تارا v4 دنده\\nقیمت 4190");
        await AddAd("تارا", "v4", "2026", "4200", transmission: "Unknown", blockEvidence: "تارا v4\\nقیمت 4200");
        await using (var gearboxCommand = sqlConnection.CreateCommand())
        {
            gearboxCommand.CommandText = sql;
            await using var gearboxReader = await gearboxCommand.ExecuteReaderAsync(ct);
            var variants = new List<(string Trim, int Count, decimal? Price)>();
            while (await gearboxReader.ReadAsync(ct))
            {
                if (gearboxReader.GetString(gearboxReader.GetOrdinal("Model")) != "تارا") continue;
                variants.Add((
                    gearboxReader.GetString(gearboxReader.GetOrdinal("Trim")),
                    gearboxReader.GetInt32(gearboxReader.GetOrdinal("TotalCount")),
                    gearboxReader.IsDBNull(gearboxReader.GetOrdinal("ReferencePriceBillion")) ? null :
                        gearboxReader.GetDecimal(gearboxReader.GetOrdinal("ReferencePriceBillion"))));
            }
            check(variants.Count == 3 &&
                variants.Any(x => x.Trim == "v4 اتوماتیک" && x.Count == 2 && x.Price == 4.155m) &&
                variants.Any(x => x.Trim == "v4 دنده" && x.Count == 1 && x.Price == 4.190m) &&
                variants.Any(x => x.Trim == "v4" && x.Count == 1 && x.Price == 4.200m),
                "Phase 21 SQL: Tara automatic grouped; manual and unknown separated");
        }
        // Real-scan regression: use the observed Dena price levels, without
        // requiring private Telegram message text in the test repository.
        await ExecuteAsync(sqlConnection, "DELETE dbo.TelegramRawArchiveSnapshots;", ct);
        await ExecuteAsync(sqlConnection, """
            INSERT dbo.Catalog (CompanyName, CarName, TrimName, IsDelete) VALUES
            (N'ایران خودرو', N'آریزو 8', N'پایه', 0),
            (N'ایران خودرو', N'shared model', N'first trim', 0),
            (N'سایپا', N'shared model', N'second trim', 0);
            """, ct);
        await AddAd("دنا", "اپشنال", "2025", "4000", condition: "Used");
        await AddAd("دنا", "اتوماتیک اپشنال", "2025", "3780", condition: "Used");
        await AddAd("دنا", "اپشنال تیتانیوم", "2025", "10000", condition: "Used");
        await AddAd("دنا", "پرت ارزان", "2025", "1500", condition: "Used");
        await AddAd("دنا", "تیتانیوم", "2026", "10000"); // Do not compare against another year.
        await AddAd("Source one", "trim", "2026", "3000");
        await AddAd("Source one", "trim", "2026", "3010");
        await AddAd("Source two", "trim", "2026", "3000");
        await AddAd("Source two", "trim", "2026", "3010", channel: "other");
        await AddAd("اریزو8", "پایه", "2026", "10400");
        await AddAd("shared model", "first trim", "2026", "6000");
        await AddAd("shared model", "unknown trim", "2026", "6010");
        await AddAd("207", "هیدرولیک", "2026", "3090", blockEvidence: "207 دنده هیدرولیک قیمت 3090");
        await AddAd("پژو 207 هیدرولیک", "", "2026", "3130", blockEvidence: "پژو 207 دنده هیدرولیک قیمت 3130");
        var quality = JsonSerializer.SerializeToElement((await ScanAsync(options, ct)).Value);
        var qualityGroups = quality.GetProperty("Groups").EnumerateArray().ToArray();
        JsonElement FindQuality(string model, string trim, int year = 2026) =>
            qualityGroups.Single(g => g.GetProperty("Model").GetString() == model &&
                g.GetProperty("Trim").GetString() == trim && g.GetProperty("Year").GetInt32() == year);
        check(FindQuality("دنا", "اپشنال تیتانیوم", 2025).GetProperty("Status").GetString() == "SuspiciousSingleSample" &&
              FindQuality("دنا", "پرت ارزان", 2025).GetProperty("Status").GetString() == "SuspiciousSingleSample" &&
              FindQuality("دنا", "اپشنال تیتانیوم", 2025).GetProperty("ReferencePriceToman").ValueKind == JsonValueKind.Null &&
              quality.GetProperty("suspiciousPriceCandidates").EnumerateArray().Count(x => x.GetProperty("Reason").GetString() == "SuspiciousSingleSample") == 2,
            "Quality: gross high and low single-sample outliers withheld and reported");
        check(FindQuality("دنا", "اپشنال", 2025).GetProperty("Status").GetString() == "Approved" &&
              FindQuality("دنا", "اتوماتیک اپشنال", 2025).GetProperty("Status").GetString() == "Approved" &&
              FindQuality("دنا", "تیتانیوم").GetProperty("Status").GetString() == "Approved" &&
              FindQuality("دنا", "تیتانیوم").GetProperty("PeerGroupCount").GetInt32() == 0,
            "Quality: healthy singleton and different model-year price retained");
        check(FindQuality("source one","trim").GetProperty("IndependentSourceCount").GetInt32() == 1 &&
              FindQuality("source two","trim").GetProperty("IndependentSourceCount").GetInt32() == 2 &&
              quality.GetProperty("referenceEvidence").GetProperty("SameChannelMultipleSamples").GetInt32() >= 1 &&
              quality.GetProperty("referenceEvidence").GetProperty("IndependentMultiSource").GetInt32() == 1,
            "Quality: distinct channels rather than ad count establish cross-channel corroboration");
        check(FindQuality("اریزو8", "پایه").GetProperty("CompanyId").GetInt64() == catalogCompany.Id &&
              FindQuality("shared model","first trim").GetProperty("CompanyId").GetInt64() == catalogCompany.Id &&
              FindQuality("shared model","unknown trim").GetProperty("CompanyId").ValueKind == JsonValueKind.Null &&
              FindQuality("shared model","unknown trim").GetProperty("CatalogModelName").GetString() == "shared model",
            "Quality: exact compact model and unique trim map catalog; ambiguous importer stays unresolved");
        var aliases = qualityGroups.Where(g => g.GetProperty("Model").GetString() == "207").ToArray();
        check(aliases.Length == 1 && aliases[0].GetProperty("TotalCount").GetInt32() == 2 &&
              aliases[0].GetProperty("ReferencePriceBillion").GetDecimal() == 3.11m,
            "Quality: 207 and Peugeot 207 embedded technical trim compare as one identity");
        var beforeSqlFailure = await ReadCarsAsync(options, ct);
        check(!beforeSqlFailure.Any(x => x.Approved && !x.Deleted &&
                (x.Name.Contains("پرت ارزان") || x.Name.Contains("اپشنال تیتانیوم"))) &&
            beforeSqlFailure.Any(x => x.Approved && !x.Deleted && x.Price == 10_000_000_000m),
            "Quality: suspect group not persisted; uncorroborated other-year singleton still eligible");

        // Replay the unresolved identities from the 26 Dec scan with a representative
        // subset of the versioned catalog. No private message text is required.
        // This is a catalog/display resolution test, not a reconstruction of raw ads.
        await ExecuteAsync(sqlConnection, "DELETE dbo.TelegramRawArchiveSnapshots; DELETE dbo.Catalog;", ct);
        await ExecuteAsync(sqlConnection, """
            INSERT dbo.Catalog (CompanyName, CarName, TrimName, IsDelete) VALUES
            (N'ایران خودرو', N'تارا', N'V1', 0),
            (N'ایران خودرو', N'سورن', N'پلاس', 0),
            (N'ایران خودرو', N'پارس', N'پایه', 0),
            (N'ایران خودرو', N'8S', N'پایه', 0),
            (N'آرین موتور پویا', N'اکلیپس کراس', N'1.5literturbo', 0),
            (N'مدیران خودرو', N'X33 Cross', N'اتوماتیک', 0),
            (N'مدیران خودرو', N'X33', N'پایه', 0),
            (N'مدیران خودرو', N'تیگو 7 پرو', N'مکس دو دیفرانسیل', 0),
            (N'بهمن موتور', N'دیگنیتی', N'پرایم', 0),
            (N'زامیاد', N'وانت نیسان دوگانه سوز', N'دوگانه سوز', 0),
            (N'آریاک کار', N'راوفور', N'2WD', 0),
            (N'آذریوردسال', N'RAV4', N'2WD', 0),
            (N'معین خودرو ایرانیان', N'لوین', N'توربو 1200cc', 0),
            (N'برساوش تجارت نیک', N'لوین', N'۱۸۰۰ هیبرید', 0),
            (N'نگین تندیس الماس', N'Levin', N'۱۸۰۰ هیبرید', 0),
            (N'ایرتویا', N'کرولا', N'هیبرید ۱۸۰۰ الیت', 0),
            (N'معین خودرو ایرانیان', N'کرولا', N'هیبرید ۱۸۰۰ الیت', 0),
            (N'یاسین موتور', N'کرولا کراس', N'هیبرید ۲ لیتری', 0),
            (N'الماس خودرو نامی', N'کرولا کراس', N'Hybrid', 0),
            (N'نامی خودرو پیشرو', N'Corolla Cross', N'Hybrid', 0),
            (N'سایپا', N'کوییک', N'GX', 0),
            (N'پارس خودرو', N'کوییک', N'GX', 0),
            (N'سایپا', N'کوییک', N'GXR', 0),
            (N'پارس خودرو', N'کوییک', N'GXR', 0),
            (N'سایپا', N'کوییک', N'RS', 0),
            (N'پارس خودرو', N'کوییک', N'RS', 0),
            (N'آسان موتور', N'النترا', N'GL', 0),
            (N'هرمس خودرو', N'النترا', N'GL', 0),
            (N'آسان موتور', N'سوناتا', N'پایه', 0),
            (N'راسا موتور خاورمیانه', N'گرند ویتارا', N'2000', 0),
            (N'سایپا', N'151', N'GX', 1);
            """, ct);
        var displayCases = new (string Model, string Trim, string Year, string? Catalog, string? Company)[]
        {
            ("پراید وانت جی ایکس", "", "2026", null, null),
            ("تارا71", "", "2026", "تارا", "ایران خودرو"),
            ("اریزو 8", "", "2025", null, null),
            ("اکلیپس داخل", "", "2025", "اکلیپس کراس", "آرین موتور پویا"),
            ("ایکس 33 کراس", "اتوماتیک", "2026", "X33 Cross", "مدیران خودرو"),
            ("بهمن موتور g9", "", "2024", null, null),
            ("پراید وانت پاششی", "", "2026", null, null),
            ("پراید وانت دیلات و پاششی", "", "2026", null, null),
            ("تویوتا رافور فلکشیب", "", "2026", "RAV4", null),
            ("تویوتا رافور لاکچری", "", "2026", "RAV4", null),
            ("تیسان", "", "2026", null, null),
            ("تیگو 7 پرومکس دو دف", "", "2026", "تیگو 7 پرو", "مدیران خودرو"),
            ("چانگان cs 55 وارادتی", "", "2024", null, null),
            ("چانگان uni t", "", "2026", null, null),
            ("دیگینیتی پرایم داخل مارون", "", "2025", "دیگنیتی", "بهمن موتور"),
            ("سورن پارس برقی", "", "2026", "سورن", "ایران خودرو"),
            ("سورن پارس برقی گلها", "", "2026", "سورن", "ایران خودرو"),
            ("سورن موتور پارس برقی", "", "2026", "سورن", "ایران خودرو"),
            ("مزدا ای زد ez60 تو", "", "2026", null, null),
            ("مزدا ای زد ez60 تو بادمجونی", "", "2026", null, null),
            ("نیسان", "دوگانه ex", "2026", "وانت نیسان دوگانه سوز", "زامیاد"),
            ("هایما اس 8", "", "2026", "8S", "ایران خودرو"),
            ("وایلندر تیتانیوم دو دف ایرتویا با 360 با کارشناسی", "", "2025", null, null),
            ("ویتارا", "اتوماتیک", "2008", null, null),
            ("کمیاب تویوتا ونزا داخل پرتقالی", "", "2025", null, null),
            ("النترا", "فول کرمان", "2026", "النترا", null),
            ("تویوتا لوین ساتیار", "", "2026", "لوین", null),
            ("تویوتا لوین معین", "", "2026", "لوین", "معین خودرو ایرانیان"),
            ("تویوتا کرولا الیت ایرتویا", "", "2026", "کرولا", "ایرتویا"),
            ("کرولا", "الیت", "2026", "کرولا", null),
            ("کرولا", "الیت هیبرید یاسین", "2026", "کرولا", null),
            ("کرولا", "الیت یاسین موتور", "2026", "کرولا", null),
            ("کرولا کراس", "فیس جدید نامی باپلاک", "2026", "کرولا کراس", null),
            ("کوییک", "gx", "2026", "کوییک", "سایپا"),
            ("کوییک", "gxr 7", "2026", "کوییک", "پارس خودرو"),
            ("کوییک", "rs 6", "2026", "کوییک", "پارس خودرو"),
            ("کوییک", "اس s", "2026", "کوییک", "سایپا"),
            // Negative and positive controls: never pick an importer not in this family,
            // do not infer from a partial token, and require a unique compatible full name.
            ("سوناتا", "هرمس", "2026", "سوناتا", null),
            ("کرولا", "الیت ایرتویا معین", "2026", "کرولا", null),
            ("کرولا", "الیت ایرتویایی", "2026", "کرولا", null),
            ("کرولا کراس", "نامی خودرو پیشرو", "2026", "کرولا کراس", "نامی خودرو پیشرو"),
            ("تویوتا راوفور ایرتویا", "", "2026", "RAV4", null),
            ("هایما s8", "", "2026", "8S", "ایران خودرو"),
            ("کوییک", "gx سایپا", "2026", "کوییک", "سایپا"),
            ("کوییک", "gx", "2025", "کوییک", null),
            ("کوییک", "gx پارس خودرو", "2026", "کوییک", null),
            ("کوییک", "gxr سایپا", "2026", "کوییک", null),
            ("کوییک", "rs سایپا", "2026", "کوییک", null),
            ("کوییک", "gxr 77", "2026", "کوییک", null)
        };
        foreach (var item in displayCases)
            await AddAd(item.Model, item.Trim, item.Year, "5000");
        var displayScan = JsonSerializer.SerializeToElement((await ScanAsync(options, ct)).Value);
        var displayGroups = displayScan.GetProperty("Groups").EnumerateArray().ToArray();
        check(displayGroups.Length == displayCases.Length &&
              displayGroups.All(g => g.GetProperty("Status").GetString() == "Approved" &&
                  g.GetProperty("TotalCount").GetInt32() == 1 &&
                  g.GetProperty("ReferencePriceToman").GetInt64() == 5_000_000_000L),
            "Catalog replay: aliases never merge price groups or change technical approval or price");
        foreach (var expected in displayCases)
        {
            var model = expected.Model.Replace('آ', 'ا').ToLowerInvariant();
            var trim = expected.Trim.Replace('آ', 'ا').ToLowerInvariant();
            var group = displayGroups.Single(g => g.GetProperty("Model").GetString() == model &&
                g.GetProperty("Trim").GetString() == trim &&
                g.GetProperty("Year").GetInt32().ToString(CultureInfo.InvariantCulture) == expected.Year);
            var actualModel = group.GetProperty("CatalogModelName").GetString();
            var actualCompany = group.GetProperty("CompanyName").GetString();
            check(actualModel == expected.Catalog &&
                  (expected.Company == null
                      ? group.GetProperty("CompanyId").ValueKind == JsonValueKind.Null &&
                        (actualCompany == null || actualCompany.Contains('،'))
                      : actualCompany == expected.Company),
                "Catalog replay: " + expected.Model + " " + expected.Trim + " => " +
                (expected.Catalog ?? "unresolved") + " / " + (expected.Company ?? "unresolved") +
                " (actual " + actualModel + " / " + actualCompany + ")");
        }
        // Simulate an older scan's stale company on a known model whose explicit
        // importer hint contradicts the catalog. It must not be copied forward.
        await using (var context = new CarShowContext(options))
        {
            var stale = await context.Cars.SingleAsync(c => c.IsReferenceApproved && !c.IsDelete && c.Name.Contains("سوناتا"), ct);
            stale.CompanyId = catalogCompany.Id;
            await context.SaveChangesAsync(ct);
        }
        // Verify a second scan finds persisted company IDs for safely resolved cases.
        var displayRescan = JsonSerializer.SerializeToElement((await ScanAsync(options, ct)).Value);
        var rescanGroups = displayRescan.GetProperty("Groups").EnumerateArray().ToArray();
        check(rescanGroups.Any(g => g.GetProperty("Model").GetString() == "تویوتا لوین معین" &&
                  g.GetProperty("CompanyId").ValueKind == JsonValueKind.Number) &&
              rescanGroups.Any(g => g.GetProperty("Model").GetString() == "هایما اس 8" &&
                  g.GetProperty("CompanyId").ValueKind == JsonValueKind.Number) &&
              rescanGroups.Count(g => g.GetProperty("Model").GetString() == "کوییک" &&
                  g.GetProperty("Year").GetInt32() == 2026 &&
                  new[] { "gx", "gxr 7", "rs 6", "اس s" }.Contains(g.GetProperty("Trim").GetString()) &&
                  g.GetProperty("CompanyId").ValueKind == JsonValueKind.Number) == 4 &&
              rescanGroups.Where(g => g.GetProperty("Model").GetString() == "کوییک" &&
                  g.GetProperty("Year").GetInt32() == 2025).All(g => g.GetProperty("CompanyId").ValueKind == JsonValueKind.Null),
            "Catalog replay: reviewed 2026 Quick manufacturer IDs persist; prior-year ambiguous trim remains unresolved");
        await using (var context = new CarShowContext(options))
        {
            check(await context.Cars.AnyAsync(c => c.IsReferenceApproved && !c.IsDelete &&
                    c.Name.Contains("سوناتا") && c.CompanyId == null, ct),
                "Catalog replay: stale prior company is not copied onto a known model with conflicting importer evidence");
        }
        // Replay the 26 unresolved identities from the post-#235 production report.
        // Import the real versioned primary catalog and the actual supplemental HTML
        // through the production importer, not a separately hand-crafted seed.
        // Price tokens are reconstructed from the approved group prices only; this
        // is not a replay of the original Telegram message text.
        await ExecuteAsync(sqlConnection, "DELETE dbo.TelegramRawArchiveSnapshots; DELETE dbo.Catalog;", ct);
        async Task<CarShow.ApplicationService.Contract.Dtos.CarDto.CatalogImportResultDto> ImportSeedAsync(string file)
        {
            await using var context = new CarShowContext(options);
            var service = new CatalogImportService(new BaseRepository<long, Car>(context),
                new BaseRepository<long, Catalog>(context), new BaseRepository<long, Company>(context),
                new BaseRepository<long, CarModel>(context), new BaseRepository<long, Tip>(context),
                new UnitOfWork(context), NullLogger<CatalogImportService>.Instance);
            await using var stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Seed", file));
            return await service.ImportAsync(stream, ct);
        }
        var originalCatalog = await ImportSeedAsync("CarShow_Final_Trimmed_Cars_Catalog_1405.html");
        check(originalCatalog.TotalRows == 1644 && originalCatalog.RejectedRows == 0,
            "Supplement: real primary catalog imported successfully");
        var supplementCases = new (string Model, string Trim, string Year, string Price, string? Catalog, string? Company)[]
        {
            ("پراید وانت جی ایکس", "", "2026", "1770", "151", "سایپا"),
            ("اریزو 8", "", "2025", "10400", "آریزو 8", "مدیران خودرو"),
            ("النترا", "فول کرمان", "2025", "9720", "النترا", "KTL"),
            ("بهمن موتور g9", "", "2024", "10500", "G9", "بهمن موتور"),
            ("پراید وانت پاششی", "", "2026", "1782", "151", "سایپا"),
            ("پراید وانت دیلات و پاششی", "", "2026", "1730", "151", "سایپا"),
            ("تویوتا رافور فلکشیب", "", "2026", "25600", "RAV4", null),
            ("تویوتا رافور لاکچری", "", "2026", "24500", "RAV4", null),
            ("تویوتا لوین ساتیار", "", "2025", "9190", "لوین", "ساتیار خودرو آسیا"),
            ("تیسان", "", "2026", "6050", "تیسان S05", "تیگارد موتور"),
            ("چانگان cs 55 وارادتی", "", "2024", "8100", "CS55 Plus", "سایپا"),
            ("چانگان uni t", "", "2026", "10070", "UNI-T", "آرینا درایو"),
            ("سوناتا", "هرمس", "2025", "15200", "سوناتا", "هرمس خودرو"),
            ("مزدا ای زد ez60 تو", "", "2026", "20900", "EZ-60", null),
            ("مزدا ای زد ez60 تو بادمجونی", "", "2026", "20900", "EZ-60", null),
            ("وایلندر تیتانیوم دو دف ایرتویا با 360 با کارشناسی", "", "2025", "16050", "Wildlander", "ایرتویا"),
            ("ویتارا", "اتوماتیک", "2008", "3480", "گرند ویتارا نسل سوم", null),
            ("کرولا", "الیت", "2025", "8500", "کرولا", null),
            ("کرولا", "الیت هیبرید یاسین", "2026", "9390", "کرولا", "یاسین موتور"),
            ("کرولا", "الیت یاسین موتور", "2026", "9600", "کرولا", "یاسین موتور"),
            ("کرولا کراس", "فیس جدید نامی باپلاک", "2025", "10550", "کرولا کراس", null),
            ("کمیاب تویوتا ونزا داخل پرتقالی", "", "2025", "18490", "Venza", "ایرتویا"),
            ("کوییک", "gx", "2026", "1930", "کوییک", "سایپا"),
            ("کوییک", "gxr 7", "2026", "2065", "کوییک", "پارس خودرو"),
            ("کوییک", "rs 6", "2026", "1968", "کوییک", "پارس خودرو"),
            ("کوییک", "اس s", "2026", "1980", "کوییک", "سایپا")
        };
        foreach (var item in supplementCases)
            await AddAd(item.Model, item.Trim, item.Year, item.Price);
        // Negative controls for year-scoped and conflicting company evidence.
        await AddAd("النترا", "فول کرمان", "2026", "9700");
        await AddAd("النترا", "فول کرمان هرمس", "2025", "9700");
        await AddAd("النترا", "ktl", "2025", "9700");
        // Current-year aliases must not guess across model-year boundaries or
        // override a specific model code. A 2008 Vitara must not inherit the
        // modern importer merely because the same family name is used.
        await AddAd("تیسان", "", "2025", "6050");
        await AddAd("تیسان", "", "2027", "6050");
        await AddAd("تیسان", "t9", "2026", "6050");
        await AddAd("تیسان", "t1", "2027", "12500");
        await AddAd("تیسان", "t2", "2027", "14000");
        await AddAd("تیسان", "g700", "2027", "24900");
        await AddAd("ویتارا", "اتوماتیک", "2026", "3480");
        await AddAd("ویتارا", "اتوماتیک ایران خودرو", "2008", "3480");
        await AddAd("ویتارا", "اتوماتیک راسا موتور خاورمیانه", "2008", "3480");
        var beforeSupplement = JsonSerializer.SerializeToElement((await ScanAsync(options, ct)).Value);
        var oldGroups = beforeSupplement.GetProperty("Groups").EnumerateArray().ToArray();
        JsonElement Lookup(JsonElement[] groups, string model, string trim, string year)
            => groups.Single(g => g.GetProperty("Model").GetString() == model.Replace('آ', 'ا').ToLowerInvariant() &&
                g.GetProperty("Trim").GetString() == trim.Replace('آ', 'ا').ToLowerInvariant() &&
                g.GetProperty("Year").GetInt32().ToString(CultureInfo.InvariantCulture) == year);
        var oldCases = supplementCases.Select(item => Lookup(oldGroups, item.Model, item.Trim, item.Year)).ToArray();
        check(oldCases.Length == 26 && oldCases.Count(g => g.GetProperty("CatalogModelName").ValueKind == JsonValueKind.Null) == 13 &&
              oldCases.Count(g => g.GetProperty("CatalogModelName").ValueKind != JsonValueKind.Null &&
                                  g.GetProperty("CompanyId").ValueKind == JsonValueKind.Number) == 4,
            "Supplement: primary seed resolves the four reviewed Quick trims; remaining 22 historical gaps need supplemental records or explicit evidence");
        var imported = await ImportSeedAsync("CarShow_Catalog_Supplement_2026-12-26.html");
        var importedAgain = await ImportSeedAsync("CarShow_Catalog_Supplement_2026-12-26.html");
        check(imported.TotalRows == 23 && imported.RejectedRows == 0 &&
              imported.ImportedCars == 23 && importedAgain.TotalRows == 23 &&
              importedAgain.ExistingCars == 23 && importedAgain.ImportedCars == 0 &&
              importedAgain.CreatedModels == 0 && importedAgain.CreatedCompanies == 0,
            "Supplement: startup asset is importable and a second import is idempotent");
        var afterSupplement = JsonSerializer.SerializeToElement((await ScanAsync(options, ct)).Value);
        var supplementGroups = afterSupplement.GetProperty("Groups").EnumerateArray().ToArray();
        string PriceIdentity(JsonElement group) => string.Join("|", new[] {
            "Model", "Trim", "Year", "TotalCount", "Status", "ReferencePriceToman", "MinPriceBillion",
            "MaxPriceBillion", "MedianPriceBillion", "IndependentSourceCount", "PeerGroupCount"
        }.Select(key => group.GetProperty(key).ToString()));
        check(oldGroups.Select(PriceIdentity).Order(StringComparer.Ordinal)
                  .SequenceEqual(supplementGroups.Select(PriceIdentity).Order(StringComparer.Ordinal)) &&
              beforeSupplement.GetProperty("ReferenceCount").GetInt32() == afterSupplement.GetProperty("ReferenceCount").GetInt32(),
            "Supplement: every group, price, approval, sample count and year unchanged");
        foreach (var item in supplementCases)
        {
            var group = Lookup(supplementGroups, item.Model, item.Trim, item.Year);
            var actualModel = group.GetProperty("CatalogModelName").GetString();
            var actualCompany = group.GetProperty("CompanyName").GetString();
            check(actualModel == item.Catalog && (item.Company == null
                ? group.GetProperty("CompanyId").ValueKind == JsonValueKind.Null &&
                  (actualCompany == null || actualCompany.Contains('،'))
                : actualCompany == item.Company && group.GetProperty("CompanyId").ValueKind == JsonValueKind.Number),
                "Supplement: " + item.Model + " " + item.Trim + " => " + (item.Catalog ?? "unresolved") +
                " / " + (item.Company ?? "unresolved") + " (actual " + actualModel + " / " + actualCompany + ")");
        }
        check(Lookup(supplementGroups, "النترا", "فول کرمان", "2026").GetProperty("CompanyId").ValueKind == JsonValueKind.Null &&
              Lookup(supplementGroups, "النترا", "فول کرمان هرمس", "2025").GetProperty("CompanyId").ValueKind == JsonValueKind.Null &&
              Lookup(supplementGroups, "النترا", "ktl", "2025").GetProperty("CompanyName").GetString() == "KTL",
            "Supplement: Elantra KTL hint is year-scoped; conflicting hints remain unresolved");
        check(supplementCases.All(item =>
            {
                var group = Lookup(supplementGroups, item.Model, item.Trim, item.Year);
                return group.GetProperty("Status").GetString() == "Approved" &&
                    group.GetProperty("TotalCount").GetInt32() == 1 &&
                    group.GetProperty("ReferencePriceToman").GetInt64() ==
                        long.Parse(item.Price, CultureInfo.InvariantCulture) * 1_000_000L;
            }), "Remaining 12 replay: every observed approved price in the 26-case fixture is preserved exactly");
        check(Lookup(supplementGroups, "تیسان", "", "2025").GetProperty("CatalogModelName").ValueKind == JsonValueKind.Null &&
              Lookup(supplementGroups, "تیسان", "", "2027").GetProperty("CatalogModelName").ValueKind == JsonValueKind.Null &&
              Lookup(supplementGroups, "تیسان", "t9", "2026").GetProperty("CatalogModelName").ValueKind == JsonValueKind.Null,
            "Remaining 12 replay: bare Tissan is year-scoped and never overrides a specific unknown model code");
        foreach (var code in new[] { "t1", "t2", "g700" })
        {
            var explicitlyNamed = Lookup(supplementGroups, "تیسان", code, "2027");
            check(explicitlyNamed.GetProperty("CatalogModelName").GetString() == "تیسان " + code.ToUpperInvariant() &&
                  explicitlyNamed.GetProperty("CompanyName").GetString() == "تیگارد موتور",
                "Remaining 12 replay: explicit Tissan " + code + " is distinct from S05");
        }
        check(Lookup(supplementGroups, "ویتارا", "اتوماتیک", "2026").GetProperty("CatalogModelName").ValueKind == JsonValueKind.Null &&
              Lookup(supplementGroups, "ویتارا", "اتوماتیک ایران خودرو", "2008").GetProperty("CompanyName").GetString() == "ایران خودرو" &&
              Lookup(supplementGroups, "ویتارا", "اتوماتیک راسا موتور خاورمیانه", "2008").GetProperty("CompanyId").ValueKind == JsonValueKind.Null &&
              Lookup(supplementGroups, "ویتارا", "اتوماتیک", "2008").GetProperty("CompanyId").ValueKind == JsonValueKind.Null,
            "Remaining 12 replay: historical Vitara does not inherit a modern importer or guess a company; compatible explicit evidence works");
        var resultingCases = supplementCases.Select(item => Lookup(supplementGroups, item.Model, item.Trim, item.Year)).ToArray();
        check(resultingCases.Count(g => g.GetProperty("CatalogModelName").ValueKind != JsonValueKind.Null &&
                  g.GetProperty("CompanyId").ValueKind == JsonValueKind.Number) == 19 &&
              resultingCases.Count(g => g.GetProperty("CatalogModelName").ValueKind == JsonValueKind.Null) == 0 &&
              resultingCases.Count(g => g.GetProperty("CatalogModelName").ValueKind != JsonValueKind.Null &&
                  g.GetProperty("CompanyId").ValueKind == JsonValueKind.Null) == 7,
            "Supplement: 19 complete matches, all 26 models resolved, 7 companies still need explicit evidence");
        await using (var context = new CarShowContext(options))
        {
            check(await context.Catalog.CountAsync(ct) == 1644 + 23 &&
                  await context.Cars.CountAsync(c => c.Slug.StartsWith(Car.CatalogSlugPrefix) &&
                      c.SourceUrl.Contains("32045-mazda-ez-60-new-sale"), ct) == 1,
                "Supplement: durable catalog rows and source URLs persisted without duplicates");
        }

        // 21.5: run the SQL, scanner, persistence and public DTO together on a fresh replay.
        await ExecuteAsync(sqlConnection, "DELETE dbo.TelegramRawArchiveSnapshots;", ct);
        await AddAd("اریزو 8", "", "2025", "10400", transmission: "Unknown");
        await AddAd("اریزو 8", "", "2025", "10450", transmission: "Unknown");
        await AddAd("کی ام سی t8", "", "2023", "3400", transmission: "Unknown");
        await AddAd("فونیکس fx برقی", "", "2026", "4500", transmission: "Unknown");
        await AddAd("سراتو", "اپشنال", "2018", "3500", transmission: "Unknown");
        await AddAd("النترا", "فول کرمان", "2025", "9700", transmission: "Unknown",
            blockEvidence: "النترا فول کرمان اتومات دنده دستی قیمت 9700");
        await AddAd("ویتارا", "اتوماتیک", "2008", "3480", transmission: "Automatic");
        var gearboxScan = JsonSerializer.SerializeToElement((await ScanAsync(options, ct)).Value);
        var gearboxGroups = gearboxScan.GetProperty("Groups").EnumerateArray().ToArray();
        JsonElement GearboxGroup(string model) => gearboxGroups.Single(x => x.GetProperty("Model").GetString() == model);
        bool GearboxIs(string model, string transmission, string source) =>
            GearboxGroup(model).GetProperty("Transmission").GetString() == transmission &&
            GearboxGroup(model).GetProperty("TransmissionSource").GetString() == source;
        check(GearboxIs("اریزو 8", "Automatic", "ModelSpecification") &&
            GearboxGroup("اریزو 8").GetProperty("ReferencePriceToman").GetInt64() == 10425000000L &&
            GearboxGroup("اریزو 8").GetProperty("TotalCount").GetInt32() == 2,
            "21.5 SQL fallback preserves exact average price and sample count");
        check(GearboxIs("کی ام سی t8", "Manual", "ModelSpecification"), "21.5 SQL manual pickup");
        check(GearboxIs("فونیکس fx برقی", "SingleSpeed", "ModelSpecification"), "21.5 SQL electric reduction gear");
        check(GearboxIs("سراتو", "Unknown", "Unknown"), "21.5 SQL ambiguous Cerato");
        check(GearboxIs("النترا", "Unknown", "Conflict") &&
            GearboxGroup("النترا").GetProperty("UnresolvedTransmissionEvidenceCount").GetInt32() == 1,
            "21.5 SQL conflicting block prevents automatic fallback");
        check(GearboxIs("ویتارا", "Automatic", "ArchiveEvidence"), "21.5 SQL explicit evidence survives");
        check(gearboxScan.GetProperty("References").EnumerateArray().All(x => x.TryGetProperty("Transmission", out _)),
            "21.5 scan references include transmission");
        await using (var context = new CarShowContext(options))
        {
            var gearboxCars = await context.Cars.Where(x => x.IsReferenceApproved && !x.IsDelete).ToListAsync(ct);
            var expected = new Dictionary<string, string> { ["اریزو 8"] = "Automatic", ["کی ام سی t8"] = "Manual",
                ["فونیکس fx برقی"] = "SingleSpeed", ["سراتو"] = "Unknown", ["النترا"] = "Unknown", ["ویتارا"] = "Automatic" };
            foreach (var car in gearboxCars)
            {
                using var metadata = JsonDocument.Parse(car.Description);
                if (!metadata.RootElement.TryGetProperty("IdentityModel", out var identityField)) continue;
                var identity = identityField.GetString()!;
                if (expected.TryGetValue(identity, out var type))
                    check(metadata.RootElement.GetProperty("Transmission").GetString() == type,
                        "21.5 persistent reference metadata: " + identity);
            }
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:CarShow"] = sqlConnection.ConnectionString }).Build();
            var service = new CarService(new BaseRepository<long, Car>(context), new BaseRepository<long, Tip>(context),
                new BaseRepository<long, CarModel>(context), new BaseRepository<long, Company>(context), configuration);
            var publicRows = await service.GetAllCars(null, null, null, 100, 0);
            check(publicRows.Any(x => x.Transmission == "Manual" && x.TransmissionSource == "ModelSpecification") &&
                  publicRows.Any(x => x.Transmission == "Automatic" && x.TransmissionSource == "ModelSpecification"),
                "21.5 public listing includes saved manual and automatic evidence");
            var electricCar = gearboxCars.Single(x =>
            {
                using var metadata = JsonDocument.Parse(x.Description);
                return metadata.RootElement.TryGetProperty("IdentityModel", out var field) && field.GetString() == "فونیکس fx برقی";
            });
            var detail = JsonSerializer.SerializeToElement(await service.GetCarDetail(electricCar.Id));
            check(detail.ToString().Contains("SingleSpeed", StringComparison.Ordinal), "21.5 detail endpoint includes electric gearbox");
        }

        // 21.4: verify real SQL aggregation, unchanged reference pricing and public API persistence.
        await ExecuteAsync(sqlConnection, "DELETE dbo.TelegramRawArchiveSnapshots;", ct);
        await AddAd("دنا", "بادمجانی", "2026", "20900",
            blockEvidence: "دنا بادمجانی مدل 2026\nقیمت 20900");
        await AddAd("دنا", "", "2026", "20900",
            blockEvidence: "دنا\nرنگ: سفید\nقیمت 20900");
        await AddAd("دنا", "", "2026", "20900",
            blockEvidence: "دنا\nرنگ داخل: مشکی\nقیمت 20900");
        await AddAd("خودرو بی رنگ", "نسخه", "2026", "3300",
            blockEvidence: "خودرو بی رنگ نسخه\nقیمت 3300");
        var colorScan = JsonSerializer.SerializeToElement((await ScanAsync(options, ct)).Value);
        var colorGroups = colorScan.GetProperty("Groups").EnumerateArray().ToArray();
        var denaPaint = colorGroups.Single(x => x.GetProperty("Model").GetString() == "دنا");
        check(denaPaint.GetProperty("TotalCount").GetInt32() == 3 &&
              denaPaint.GetProperty("ReferencePriceToman").GetInt64() == 20900000000L &&
              denaPaint.GetProperty("Color").GetString() == "چند رنگ" &&
              denaPaint.GetProperty("AvailableColors").GetArrayLength() == 2,
            "21.4 SQL strips color from identity, preserves sample count and price, reports both observed colors");
        check(colorScan.GetProperty("References").EnumerateArray().Any(x =>
            x.GetProperty("ModelName").GetString() == "دنا" &&
            x.GetProperty("ColorSource").GetString() == "MultipleColors"),
            "21.4 admin reference list includes body-color provenance");
        await using (var context = new CarShowContext(options))
        {
            var service = new CarService(new BaseRepository<long, Car>(context), new BaseRepository<long, Tip>(context),
                new BaseRepository<long, CarModel>(context), new BaseRepository<long, Company>(context),
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                    { ["ConnectionStrings:CarShow"] = sqlConnection.ConnectionString }).Build());
            var car = await context.Cars.SingleAsync(x => x.IsReferenceApproved && x.Name.Contains("دنا"), ct);
            using var metadata = JsonDocument.Parse(car.Description);
            check(metadata.RootElement.GetProperty("ColorSource").GetString() == "MultipleColors" &&
                  metadata.RootElement.GetProperty("AvailableColors").GetArrayLength() == 2,
                "21.4 persisted reference colors survive scanner refresh");
            var list = await service.GetAllCars(null, null, null, 100, 0);
            check(list.Any(x => x.Color == "چند رنگ" && x.AvailableColors?.Length == 2),
                "21.4 public list API exposes observed colors");
            var detail = await service.GetCarDetail(car.Id);
            check(detail.IsSuccess && detail.Data.AvailableColors?.Contains("بادمجانی") == true &&
                  detail.Data.AvailableColors?.Contains("سفید") == true &&
                  detail.Data.ColorSource == "MultipleColors",
                "21.4 detail API exposes available paint choices");
        }

        // 21.1: same exact identity and year, three independent condition groups.
        // The large cross-condition spread must not reject any of them.
        await ExecuteAsync(sqlConnection, "DELETE dbo.TelegramRawArchiveSnapshots;", ct);
        await AddAd("دنا", "اتوماتیک", "2026", "5000", condition: "Zero");
        await AddAd("دنا", "اتوماتیک", "2026", "5010", condition: "Unknown", mileage: 0);
        await AddAd("دنا", "اتوماتیک", "2026", "3500", condition: "Zero", mileage: 10000);
        await AddAd("دنا", "اتوماتیک", "2026", "3510", condition: "Used", mileage: 20000);
        await AddAd("دنا", "اتوماتیک", "2026", "4400", condition: "Unknown");
        await AddAd("دنا", "اتوماتیک", "2025", "6000", condition: "Zero");
        await AddAd("دنا", "مرز", "2026", "4000", condition: "Used");
        await AddAd("دنا", "مرز", "2026", "4060", condition: "Used");
        // Only zero-condition peers; never gate the used price using them.
        await AddAd("دنا", "صفر یک", "2026", "9000");
        await AddAd("دنا", "صفر دو", "2026", "9000");
        await AddAd("دنا", "کارکرده ارزان", "2026", "1000", condition: "Used");
        // Simulate a pre-split price with dependent history; do not attach it to any of the new conditions.
        long mixedId;
        await using (var context = new CarShowContext(options))
        {
            var mixed = new Car { Name = "Legacy mixed", ImageName = "mixed.jpg", IsReferenceApproved = true,
                Description = LegacyDescription("دنا", "اتوماتیک", "2026") };
            context.Cars.Add(mixed);
            await context.SaveChangesAsync(ct);
            mixedId = mixed.Id;
            context.CarPriceHistories.Add(new CarPriceHistory { CarId = mixedId });
            await context.SaveChangesAsync(ct);
        }
        var priorConditionCars = await ReadCarsAsync(options, ct);
        var conditionScan = JsonSerializer.SerializeToElement((await ScanAsync(options, ct)).Value);
        var conditionGroups = conditionScan.GetProperty("Groups").EnumerateArray().ToArray();
        JsonElement ConditionGroup(string condition) => conditionGroups.Single(x =>
            x.GetProperty("Model").GetString() == "دنا" && x.GetProperty("Trim").GetString() == "اتوماتیک" &&
            x.GetProperty("Year").GetInt32() == 2026 && x.GetProperty("Condition").GetString() == condition);
        check(ConditionGroup("Zero").GetProperty("ReferencePriceToman").GetInt64() == 5_005_000_000L &&
              ConditionGroup("Zero").GetProperty("TotalCount").GetInt32() == 2 &&
              ConditionGroup("Zero").GetProperty("MinMileage").ValueKind == JsonValueKind.Null &&
              ConditionGroup("Used").GetProperty("ReferencePriceToman").GetInt64() == 3_505_000_000L &&
              ConditionGroup("Used").GetProperty("MinMileage").GetInt32() == 10000 &&
              ConditionGroup("Used").GetProperty("MaxMileage").GetInt32() == 20000 &&
              ConditionGroup("Unknown").GetProperty("ReferencePriceToman").GetInt64() == 4_400_000_000L,
            "21.1 SQL condition-specific prices, mileage range, zero odometer and unknown evidence");
        check(conditionGroups.Single(x => x.GetProperty("Trim").GetString() == "مرز").GetProperty("Status").GetString() == "PriceSpreadExceeded" &&
              conditionGroups.Single(x => x.GetProperty("Trim").GetString() == "کارکرده ارزان").GetProperty("PeerGroupCount").GetInt32() == 1 &&
              conditionGroups.Single(x => x.GetProperty("Trim").GetString() == "کارکرده ارزان").GetProperty("Status").GetString() == "Approved",
            "21.1 exact 1.5 percent rejected within condition; gross outlier peers exclude other conditions");
        var allConditionRefs = conditionScan.GetProperty("References").EnumerateArray().Where(x =>
            x.GetProperty("ModelName").GetString() == "دنا" && x.GetProperty("TipName").GetString() == "اتوماتیک" &&
            x.GetProperty("Year").GetString() == "2026").ToArray();
        check(allConditionRefs.Length == 3 && allConditionRefs.Select(x => x.GetProperty("CanonicalIdentity").GetString()).Distinct().Count() == 3,
            "21.1 canonical identity is unique per condition");
        await using (var context = new CarShowContext(options))
        {
            var retired = await context.Cars.SingleAsync(x => x.Id == mixedId, ct);
            check(retired.IsDelete && !retired.IsReferenceApproved &&
                  await context.CarPriceHistories.AnyAsync(x => x.CarId == mixedId, ct),
                "21.1 legacy mixed-condition history is preserved without reassigning it");
            var service = new CarService(new BaseRepository<long, Car>(context), new BaseRepository<long, Tip>(context),
                new BaseRepository<long, CarModel>(context), new BaseRepository<long, Company>(context),
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                    { ["ConnectionStrings:CarShow"] = sqlConnection.ConnectionString }).Build());
            var rows = (await service.GetAllCars(null, null, null, 100, 0)).Where(x =>
                x.StartDate == "2026" && x.tipName == "اتوماتیک").ToArray();
            check(rows.Length == 3 && rows.Select(x => x.Id).Distinct().Count() == 3 &&
                  rows.Select(x => x.Condition).Distinct().Count() == 3 &&
                  rows.All(x => x.ImageName == "mixed.jpg" || priorConditionCars.Any(p => p.Id == x.Id && p.Image == x.ImageName && !string.IsNullOrWhiteSpace(p.Image))),
                "21.1 public list keeps three condition-specific cars and preserves exact prior or legacy photo");
            var used = rows.Single(x => x.Condition == "Used");
            var detail = await service.GetCarDetail(used.Id);
            check(detail.IsSuccess && detail.Data.Condition == "Used" &&
                  detail.Data.MinMileage == 10000 && detail.Data.MaxMileage == 20000,
                "21.1 car detail exposes condition and reported mileage range");
        }
        var conditionSlugs = (await ReadCarsAsync(options, ct)).Where(x => x.Approved && !x.Deleted)
            .Select(x => x.Slug).Order().ToArray();
        await ScanAsync(options, ct);
        check(conditionSlugs.SequenceEqual((await ReadCarsAsync(options, ct)).Where(x => x.Approved && !x.Deleted)
            .Select(x => x.Slug).Order()), "21.1 repeated refresh retains condition-specific slug set");
        await ExecuteAsync(sqlConnection, "DELETE dbo.TelegramRawArchiveSnapshots;", ct);
        await AddAd("دنا", "اتوماتیک", "2026", "3500", condition: "Used", mileage: 10000);
        await ScanAsync(options, ct);
        await using (var context = new CarShowContext(options))
        {
            var retired = await context.Cars.SingleAsync(x => x.Id == mixedId, ct);
            check(retired.IsDelete && !retired.IsReferenceApproved &&
                  await context.CarPriceHistories.AnyAsync(x => x.CarId == mixedId, ct),
                "21.1 retired legacy mixed history stays retired when only one condition returns");
        }

        // 22.12, 22.13, 22.18: exercise the SQL and actual scanner response.
        await ExecuteAsync(sqlConnection, "DELETE dbo.TelegramRawArchiveSnapshots;", ct);
        await AddAd("بنز e200", "", "1999", "3100", transmission: "Automatic",
            blockEvidence: "بنز e200 مشکی داخل قرمز مدل 1999\nقیمت 3100");
        await AddAd("گیربکس نمونه", "نسخه", "2026", "4200", transmission: "Automatic",
            blockEvidence: "گیربکس نمونه نسخه اتو\nقیمت 4200");
        await AddAd("گیربکس نمونه", "نسخه", "2026", "4210", transmission: "Manual",
            blockEvidence: "گیربکس نمونه نسخه دنده\nقیمت 4210");
        await AddAd("متناقض", "یک", "2026", "4200", transmission: "Automatic");
        await AddAd("متناقض", "یک", "2026", "4210", transmission: "Manual");
        await AddAd("کارکرد نمونه", "نسخه", "2025", "3000", condition: "Used", mileage: 10000);
        await AddAd("کارکرد نمونه", "نسخه", "2025", "3010", condition: "Used", mileage: 70000);
        await AddAd("کارکرد نمونه", "نسخه", "2025", "3020", condition: "Used");
        await AddAd("Mileage boundary", "trim", "2025", "3000", condition: "Used", mileage: 10_000);
        await AddAd("Mileage boundary", "trim", "2025", "3010", condition: "Used", mileage: 20_000);
        await AddAd("Mileage missing", "trim", "2025", "3000", condition: "Used");
        await AddAd("Peer mileage", "target", "2025", "3000", condition: "Used", mileage: 10_000);
        await AddAd("Peer mileage", "exact", "2025", "3000", condition: "Used", mileage: 20_000);
        await AddAd("Peer mileage", "outside", "2025", "3000", condition: "Used", mileage: 20_001);
        var evidenceScan = JsonSerializer.SerializeToElement((await ScanAsync(options, ct)).Value);
        var evidenceGroups = evidenceScan.GetProperty("Groups").EnumerateArray().ToArray();
        check(evidenceGroups.Single(x => x.GetProperty("Model").GetString() == "بنز e200").GetProperty("Year").GetInt32() == 1999 &&
              evidenceGroups.Single(x => x.GetProperty("Model").GetString() == "بنز e200").GetProperty("Color").GetString() == "مشکی",
            "22.12/22.13 scanner retains old year and actual body paint");
        check(evidenceGroups.Count(x => x.GetProperty("Model").GetString() == "گیربکس نمونه") == 2 &&
              evidenceGroups.Single(x => x.GetProperty("Model").GetString() == "متناقض").GetProperty("Status").GetString() == "TransmissionConflict",
            "22.13 abbreviated automatic is separated and same-identity conflicting gearbox rejected");
        var mileageDiagnostic = evidenceScan.GetProperty("usedMileageDiagnostics").EnumerateArray()
            .Single(x => x.GetProperty("Model").GetString() == "کارکرد نمونه");
        check(mileageDiagnostic.GetProperty("KnownMileageCount").GetInt32() == 2 &&
              mileageDiagnostic.GetProperty("UnknownMileageCount").GetInt32() == 1 &&
              mileageDiagnostic.GetProperty("MileageDifference").GetInt32() == 60000 &&
              mileageDiagnostic.GetProperty("MileageEvidence").GetString() == "Partial" &&
              mileageDiagnostic.GetProperty("Status").GetString() == "MileageSpreadExceeded" &&
              evidenceGroups.Single(x => x.GetProperty("Model").GetString() == "mileage boundary").GetProperty("Status").GetString() == "Approved" &&
              evidenceGroups.Single(x => x.GetProperty("Model").GetString() == "mileage missing").GetProperty("Status").GetString() == "Approved",
            "22.18 mileage spread over 10k rejected; exact boundary and missing single evidence preserved");
        check(evidenceGroups.Single(x => x.GetProperty("Model").GetString() == "peer mileage" &&
              x.GetProperty("Trim").GetString() == "target").GetProperty("PeerGroupCount").GetInt32() == 1,
            "Scan recovery: mileage peer range includes exactly 10,000 and excludes 10,001 without GREATEST/LEAST");

        // A legacy mixed-year record cannot remain as a second public reference after a fresh scan.
        long legacyMultiId, manualApprovedId;
        await using (var context = new CarShowContext(options))
        {
            var legacy = new Car { Name = "Legacy multi-year", IsReferenceApproved = true,
                Description = """{"Type":"TelegramPriceReference","ModelName":"history exact","TipName":"trim","CurrentYears":{"2025":{"ReferencePriceBillion":3.2},"2026":{"ReferencePriceBillion":3.5}}}""" };
            var manualApproved = new Car { Name = "Manual approved inventory", Slug = "manual-approved", IsReferenceApproved = true };
            context.Cars.AddRange(legacy, manualApproved);
            await context.SaveChangesAsync(ct);
            legacyMultiId = legacy.Id; manualApprovedId = manualApproved.Id;
            context.CarPriceHistories.Add(new CarPriceHistory { CarId = legacy.Id, MarketPrice = 3_200_000_000m, Date = DateTime.UtcNow });
            await context.SaveChangesAsync(ct);
        }
        // An actual price transition, repeated scan, disappearance and return must preserve the same ID/history.
        await ExecuteAsync(sqlConnection, "DELETE dbo.TelegramRawArchiveSnapshots;", ct);
        await AddAd("History exact", "trim", "2025", "4000");
        await ScanAsync(options, ct);
        long priceHistoryId;
        await using (var context = new CarShowContext(options))
        {
            var car = await context.Cars.SingleAsync(c => c.IsReferenceApproved && !c.IsDelete && c.Name == "history exact trim", ct);
            priceHistoryId = car.Id;
            check(await context.Cars.AnyAsync(c => c.Id == legacyMultiId && c.IsDelete && !c.IsReferenceApproved, ct) &&
                  await context.CarPriceHistories.AnyAsync(h => h.CarId == legacyMultiId, ct) &&
                  await context.Cars.AnyAsync(c => c.Id == manualApprovedId && !c.IsDelete && c.IsReferenceApproved, ct),
                "22.14 retire typed mixed-year archive record without deleting history or manual approved inventory");
            car.FactoryPrice = 3_000_000_000m;
            await context.SaveChangesAsync(ct);
        }
        await ScanAsync(options, ct);
        await ExecuteAsync(sqlConnection, "DELETE dbo.TelegramRawArchiveSnapshots;", ct);
        await AddAd("History exact", "trim", "2025", "4100");
        var changed = JsonSerializer.SerializeToElement((await ScanAsync(options, ct)).Value);
        var factory = changed.GetProperty("factoryMarketDiagnostics").EnumerateArray().Single().GetProperty("Comparison");
        check(factory.GetProperty("Status").GetString() == "Comparable" &&
              factory.GetProperty("DifferenceToman").GetDecimal() == 1_100_000_000m,
            "22.7 scanner uses persisted exact-reference factory price without overwriting it");
        var beforeFactoryDiagnosis = await ReadCarsAsync(options, ct);
        await using (var context = new CarShowContext(options))
        {
            var diagnostics = await new TelegramScanService(NullLogger<TelegramScanService>.Instance, context).DiagnoseRejectionsAsync(ct);
            var diagnosedFactory = JsonSerializer.SerializeToElement(diagnostics.Value).GetProperty("factoryMarketDiagnostics")
                .EnumerateArray().Single().GetProperty("Comparison");
            check(diagnosedFactory.GetProperty("Status").GetString() == "Comparable" &&
                  diagnosedFactory.GetProperty("DifferenceToman").GetDecimal() == 1_100_000_000m,
                "Scan recovery: read-only diagnostics preserve exact factory comparison");
        }
        check((await ReadCarsAsync(options, ct)).SequenceEqual(beforeFactoryDiagnosis),
            "Scan recovery: factory diagnostics do not modify vehicle rows");
        await ScanAsync(options, ct);
        await ExecuteAsync(sqlConnection, "DELETE dbo.TelegramRawArchiveSnapshots;", ct);
        await AddAd("History exact", "trim", "2026", "4200");
        var differentYear = JsonSerializer.SerializeToElement((await ScanAsync(options, ct)).Value);
        check(differentYear.GetProperty("factoryMarketDiagnostics").EnumerateArray().Single().GetProperty("Comparison")
            .GetProperty("Status").GetString() == "MissingFactoryPrice", "22.7 never inherits factory price across model years");
        await ExecuteAsync(sqlConnection, "DELETE dbo.TelegramRawArchiveSnapshots;", ct);
        await AddAd("History exact", "trim", "2025", "4100");
        await ScanAsync(options, ct);
        await using (var context = new CarShowContext(options))
        {
            var car = await context.Cars.SingleAsync(c => c.Id == priceHistoryId, ct);
            var events = await context.CarPriceHistories.Where(h => h.CarId == priceHistoryId)
                .OrderBy(h => h.Date).ThenBy(h => h.Id).ToListAsync(ct);
            check(car.IsReferenceApproved && !car.IsDelete && car.MarketPrice == 4_100_000_000m &&
                  car.FactoryPrice == 3_000_000_000m && events.Select(h => h.MarketPrice)
                    .SequenceEqual(new decimal[] { 4_000_000_000m, 4_100_000_000m }) &&
                  events[1].FactoryPrice == 3_000_000_000m,
                "22.6 price history records exactly two observations across repeat, retirement and return");
        }

        // The real Production symptom is an orphan error after a Running job
        // disappears. Reproduce that exact path using an actual SQL report-write
        // rejection, then exercise the fixed worker on the nonempty archive.
        var beforeReportFailure = await ReadCarsAsync(options, ct);
        await ExecuteAsync(sqlConnection, "ALTER TABLE dbo.TelegramScanJobs WITH NOCHECK ADD CONSTRAINT CK_ScanTestRejectReport CHECK (ResultsJson IS NULL);", ct);
        try
        {
            long lostReportId;
            await using (var locked = workerStatus.CreateLockConnection())
            {
                await locked.OpenAsync(ct);
                check(await TelegramScanStatus.AcquireScanLockAsync(locked, 0, ct) >= 0,
                    "Terminal report regression: actual scan lock acquired");
                lostReportId = await workerStatus.StartAsync(locked, ct);
                try
                {
                    await workerStatus.UpdateAsync(lostReportId, "Completed", 0,
                        new TelegramScanOutcome(200, new { ReferenceCount = 1 }), null, ct);
                    check(false, "Terminal report regression: full write must be rejected");
                }
                catch (SqlException ex) when (ex.Number == 547)
                {
                    check(true, "Terminal report regression: SQL rejects the full terminal report while the job remains Running");
                }
                await ExecuteAsync(sqlConnection, $"UPDATE dbo.TelegramScanJobs SET StartedAt = DATEADD(minute, -10, SYSDATETIMEOFFSET()) WHERE Id = {lostReportId};", ct);
            }
            var orphan = JsonSerializer.SerializeToElement(await workerStatus.ReadAsync(ct));
            check(orphan.GetProperty("status").GetString() == "Failed" &&
                  orphan.GetProperty("error").GetString() == "Previous worker stopped without recording a final scan result.",
                "Terminal report regression: rejected report reproduces exact orphan message from Production screenshot");

            var completedDespiteRejectedReport = await worker.RunOnceAsync(ct);
            var summary = JsonSerializer.SerializeToElement(await workerStatus.ReadAsync(ct));
            var noDetailedReport = JsonSerializer.SerializeToElement(await workerStatus.ReadResultsAsync(ct));
            await using var reportContext = new CarShowContext(options);
            var reportController = new TelegramManagementController(worker, workerStatus, reportContext);
            var fallbackReport = JsonSerializer.SerializeToElement(((OkObjectResult)await reportController.GetResults(ct)).Value);
            check(completedDespiteRejectedReport.StatusCode == 200 && completedDespiteRejectedReport.ReferenceCount > 0 &&
                  summary.GetProperty("status").GetString() == "Completed" &&
                  summary.GetProperty("finishedAt").ValueKind != JsonValueKind.Null &&
                  summary.GetProperty("referenceCount").GetInt32() == completedDespiteRejectedReport.ReferenceCount &&
                  summary.GetProperty("error").GetString()!.Contains("SQL 547") &&
                  noDetailedReport.GetProperty("results").ValueKind == JsonValueKind.Null,
                "Terminal report recovery: real nonempty scan records Completed, truthful counts and explicit missing-detail warning despite rejected JSON");
            check(fallbackReport.GetProperty("results").GetProperty("ReferenceSource").GetString() == "PersistedApprovedCars" &&
                  (await ReadCarsAsync(options, ct)).SequenceEqual(beforeReportFailure),
                "Terminal report recovery: existing approved references remain exportable and identical scan preserves car data");
        }
        finally
        {
            await ExecuteAsync(sqlConnection, "ALTER TABLE dbo.TelegramScanJobs DROP CONSTRAINT CK_ScanTestRejectReport;", CancellationToken.None);
        }
        // If a terminal write succeeded but the response was lost, summary fallback
        // must never overwrite that already stored report.
        long existingFinalId;
        await using (var c = workerStatus.CreateLockConnection())
        {
            await c.OpenAsync(ct);
            existingFinalId = await workerStatus.StartAsync(c, ct);
            await workerStatus.UpdateAsync(existingFinalId, "Completed", 0,
                new TelegramScanOutcome(200, new { ReferenceCount = 123 }) { ReferenceCount = 123 }, null, ct);
        }
        await workerStatus.UpdateTerminalSummaryAsync(existingFinalId, "Failed", null, "Do not replace an already persisted report.", ct);
        var existingFinal = JsonSerializer.SerializeToElement(await workerStatus.ReadResultsAsync(ct));
        check(existingFinal.GetProperty("status").GetString() == "Completed" &&
              existingFinal.GetProperty("results").GetProperty("ReferenceCount").GetInt32() == 123 &&
              existingFinal.GetProperty("error").ValueKind == JsonValueKind.Null,
            "Terminal report recovery: summary fallback cannot overwrite a previously persisted terminal report");

        await ReplayArchiveChecks.RunAsync(sqlConnection, options, configuredConnectionString, check, ct);

        beforeSqlFailure = await ReadCarsAsync(options, ct);

        await ExecuteAsync(sqlConnection, "DELETE dbo.TelegramRawArchiveSnapshots;", ct);
        await ExecuteAsync(sqlConnection, "DROP TABLE dbo.TelegramRawArchiveSnapshots;", ct);
        try
        {
            await ScanAsync(options, ct);
            check(false, "SQL execution should have failed");
        }
        catch (SqlException)
        {
            check((await ReadCarsAsync(options, ct)).SequenceEqual(beforeSqlFailure), "Failed SQL execution preserves cars");
        }
        try
        {
            await worker.RunOnceAsync(ct);
            check(false, "Missing archive must fail the actual background worker");
        }
        catch (SqlException)
        {
            var workerFailed = JsonSerializer.SerializeToElement(await workerStatus.ReadAsync(ct));
            var failureResults = JsonSerializer.SerializeToElement(await workerStatus.ReadResultsAsync(ct));
            check(workerFailed.GetProperty("status").GetString() == "Failed" &&
                  workerFailed.GetProperty("error").ValueKind == JsonValueKind.String &&
                  workerFailed.GetProperty("finishedAt").ValueKind != JsonValueKind.Null &&
                  failureResults.GetProperty("status").GetString() == "Failed" &&
                  (await ReadCarsAsync(options, ct)).SequenceEqual(beforeSqlFailure),
                "Scan recovery: actual worker writes terminal error and preserves cars when SQL fails");
        }
    }

    private static string Key(IEnumerable<string?> fields) => JsonSerializer.Serialize(fields);

    private static string LegacyDescription(string model, string trim, string year)
        => JsonSerializer.Serialize(new { Type = "TelegramPriceReference", ModelName = model, TipName = trim, Year = year });

    private static async Task ExecuteAsync(SqlConnection connection, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<TelegramScanOutcome> ScanAsync(DbContextOptions<CarShowContext> options, CancellationToken ct)
    {
        await using var context = new CarShowContext(options);
        return await new TelegramScanService(NullLogger<TelegramScanService>.Instance, context).ScanAsync(ct);
    }

    private sealed record CarState(long Id, string Name, string Slug, string Image, decimal Price, bool Approved, bool Deleted);

    private static async Task<List<CarState>> ReadCarsAsync(DbContextOptions<CarShowContext> options, CancellationToken ct)
    {
        await using var context = new CarShowContext(options);
        return await context.Cars.OrderBy(car => car.Id).Select(car =>
            new CarState(car.Id, car.Name, car.Slug, car.ImageName, car.MarketPrice, car.IsReferenceApproved, car.IsDelete))
            .ToListAsync(ct);
    }
}


