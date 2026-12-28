using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using static CarShow.BackgroundServices.TelegramScanService;

namespace CarShow.BackgroundServices
{
    internal static class ParserService
    {
        internal sealed record ArchivedVehicle(long? CarId, string Model, string? Trim, string? Year, string? Price, bool IsSale, string Evidence, string? DisplayName = null, string Transmission = "Unknown", string? Engine = null, string Condition = "Unknown", int? Mileage = null, string SaleStatus = "Unknown", string? BlockEvidence = null);
        internal sealed record ArchivePayload(int Version, string OriginalText, List<ArchivedVehicle> Vehicles);

        // Extraction uses only message evidence; catalog ownership is resolved by the scan.
        internal static ArchivePayload ExtractArchive(string message, IReadOnlyCollection<string>? catalogModels = null)
        {
            var vehicles = new List<ArchivedVehicle>();
            if (Regex.IsMatch(message, @"\bpinned\s+[«“]", RegexOptions.IgnoreCase)) return new ArchivePayload(0, message, vehicles);
            var lines = NormalizeArchiveEvidence(message).Replace("\r", "").Split('\n')
                .Select(CleanLine).Where(x => x.Length > 0).ToList();
            var knownModels = (catalogModels ?? Array.Empty<string>()).Concat(new[] { "هایما s8", "لوکانو l7", "لوکانو l8", "نیسان ترا", "مزدا 3", "تویوتا کمری", "پژو 405" }).Distinct().ToArray();
            var starts = Enumerable.Range(0, lines.Count).Where(index => IsArchiveHeader(lines[index]) &&
                !IsStandaloneArchiveTrimLine(lines[index]) &&
                (IsCatalogVehicleHeader(lines[index], knownModels) || FindArchiveYear(lines[index], true) != null ||
                 (index + 1 < lines.Count && FindArchiveYear(lines[index + 1], false) != null))).ToList();
            var sharedHeading = starts.Count == 0 ? "" : string.Join("\n", lines.Take(starts[0]));
            var sharedFacts = ExtractArchiveFacts(sharedHeading);
            for (var index = 0; index < starts.Count; index++)
            {
                var start = starts[index];
                var end = index + 1 < starts.Count ? starts[index + 1] : lines.Count;
                var block = string.Join("\n", lines.Skip(start).Take(end - start));
                
                var header = lines[start];
                var year = FindArchiveYear(header, true);
                if (year == null)
                {
                    var years = lines.Skip(start + 1).Take(end - start - 1)
                        .Select(line => FindArchiveYear(line, false)).Where(x => x != null).Distinct().ToList();
                    if (years.Count == 1) year = years[0];
                }
                var facts = ExtractArchiveFacts(block);
                // A message-wide label such as "حواله" or "موجودی کارکرده" applies
                // to every vehicle below it, not just the first vehicle.
                if (sharedFacts.SaleStatus != "Available") facts.SaleStatus = sharedFacts.SaleStatus;
                if (Regex.IsMatch(sharedHeading, @"(?:موجودی|خودروهای)\s*کارکرده")) facts.Condition = "Used";
                else if (facts.Condition == "Unknown" && Regex.IsMatch(sharedHeading, @"موجودی\s*صفر")) facts.Condition = "Zero";
                if (facts.SaleStatus == "Wanted") continue;
                var price = facts.SaleStatus == "Available" ? ExtractArchiveFullPrice(block) : null;
                // Preserve incomplete candidates; comparison validates year and price.
                var name = Regex.Split(header, @"(?:\s|^)(?:مدل|سال ساخت|سال تولید|تولید|قیمت|تحویل|پلاک|کارکرد|آمپر|امپر)(?:\s|$)")[0];
                name = Regex.Replace(name, @"(?<![\p{L}\d])(?:13\d{2}|14\d{2}|19[89]\d|20\d{2}|39\d|40\d)(?!\d)(?:\s*(?:برج|ب)\s*\d{1,2}|/\d{1,2})?", m =>
                    !Is405ModelNumber(name[..m.Index], m.Value) && FindArchiveYear(m.Value, false) == year ? " " : m.Value);
                name = ExtractName(name);
                // A compact listing can place gearbox/roof/engine on subsequent
                // standalone lines (e.g. "۲۰۷\nفلز\nدنده"). Keep only
                // positively identified technical lines, never colors or prices.
                var technicalLines = lines.Skip(start + 1).Take(end - start - 1).Take(6)
                    .Where(IsStandaloneArchiveTrimLine).Distinct().Take(3).ToArray();
                if (technicalLines.Length > 0) name += " " + string.Join(" ", technicalLines);
                name = Regex.Replace(name, @"^(?:فروش|موجودی)\s+|\s+(?:روز|موجود|برج|فردا|صفر)\s*$", "").Trim();
                if ((!Regex.IsMatch(name, @"\p{L}") && !Regex.IsMatch(name, @"^(?:207|206|405|301)$")) || name.Length < 2) continue;
                // Paint words are extracted from BlockEvidence, never from the technical identity.
                var identityName = ReferenceColorResolver.StripIdentityColor(name);
                var identity = SplitArchiveIdentity(identityName, null);
                if (catalogModels != null)
                {
                    var normalized = CleanArchiveIdentity(identityName);
                    normalized = Regex.Replace(normalized, @"^ایکس\s*33\s+x33(?=\s|$)", "ایکس 33");
                    var matched = ResolveCatalogModel(normalized, catalogModels);
                    if (matched != null && normalized.StartsWith(matched + " ", StringComparison.Ordinal))
                        identity = (matched, CleanArchiveIdentity(normalized[(matched.Length + 1)..]));
                    else if (matched == normalized) identity = (matched, "");
                }
                vehicles.Add(new ArchivedVehicle(null, identity.Model, identity.Trim, year, price,
                    facts.SaleStatus == "Available", name, string.Join(" ", new[] { identity.Model, identity.Trim }.Where(x => x.Length > 0)), ResolveArchiveTransmission(facts.Transmission, identity.Trim), facts.Engine,
                    facts.Condition, facts.Mileage, facts.SaleStatus, block));
            }
            return new ArchivePayload(2, message, vehicles);
        }

        internal static ArchivePayload ExtractArchiveWithCatalog(string message,
            IReadOnlyCollection<(string Model, string Trim)> catalog)
        {
            var models = catalog.Select(x => x.Model).Distinct().ToArray();
            var payload = ExtractArchive(message, models);
            return payload with { Vehicles = payload.Vehicles.Select(vehicle =>
            {
                var name = CleanArchiveIdentity(ReferenceColorResolver.StripIdentityColor(vehicle.Evidence));
                name = Regex.Replace(name, @"^207(?=\p{L})", "207 ");
                var model = ResolveCatalogModel(name, models);
                if (model == null) return vehicle;
                var prefix = models.Select(CatalogNormalize).Distinct()
                    .Where(x => x.Length > 0 && (name == x || name.StartsWith(x + " ", StringComparison.Ordinal)))
                    .OrderByDescending(x => x.Length).FirstOrDefault();
                if (prefix != model) return vehicle;
                var trim = CleanArchiveIdentity(name[model.Length..]);
                while (trim.StartsWith(model + " ", StringComparison.Ordinal)) trim = trim[(model.Length + 1)..];
                if (trim == model) trim = "";
                trim = Regex.Replace(trim, @"(?<!\S)(?:تیو\s*(?:تری|تیری|3)|tu3)(?:\s+(?:تیو\s*(?:تری|تیری|3)|tu3))+(?!\S)", "tu3");
                trim = Regex.Replace(trim, @"(?<!\S)(?:تیو\s*(?:فایو|5)|tu5)(?:\s+(?:تیو\s*(?:فایو|5)|tu5))+(?!\S)", "tu5");
                var candidates = catalog.Where(x => CatalogNormalize(x.Model) == model)
                    .Select(x => CleanArchiveIdentity(x.Trim)).Distinct().ToArray();
                var exact = candidates.Where(x => ArchiveTechnicalKey(x) == ArchiveTechnicalKey(trim)).ToArray();
                var compatible = exact.Length > 0 ? exact : candidates.Where(x =>
                    trim.Length > 0 && TrimContains(ArchiveTechnicalKey(x), ArchiveTechnicalKey(trim))).ToArray();
                var transmissions = compatible.Select(x => ExtractArchiveFacts(x).Transmission).Distinct().ToArray();
                var engines = compatible.Select(x => ExtractArchiveFacts(x).Engine).Distinct().ToArray();
                var gearbox = vehicle.Transmission;
                if (gearbox == "Unknown" && transmissions.Length == 1 && transmissions[0] != "Unknown"
                    && !Regex.IsMatch(CatalogNormalize(vehicle.BlockEvidence), @"(?<!\S)(?:اتومات|اتوماتیک|دنده|دستی|cvt|dct|at|mt)(?!\S)"))
                    gearbox = transmissions[0];
                if (gearbox != "Unknown" && transmissions.Length == 1 && transmissions[0] != "Unknown"
                    && transmissions[0] != gearbox) gearbox = "Unknown";
                return vehicle with { Model = model, Trim = trim, DisplayName = string.Join(" ", new[] { model, trim }.Where(x => x.Length > 0)), Transmission = gearbox,
                    Engine = ExtractArchiveEngines(vehicle.BlockEvidence).Length > 1 ? null : vehicle.Engine ?? (engines.Length == 1 ? engines[0] : null) };
            }).ToList() };
        }

        private static string ArchiveTrimKey(string value) => Regex.Replace(Regex.Replace(CatalogNormalize(value),
            @"(?<!\S)پانا(?!\S)", "پانوراما"), @"(?<!\S)اتومات(?!\S)", "اتوماتیک");

        private static string ArchiveTechnicalKey(string value)
        {
            var key = CleanArchiveIdentity(value);
            key = Regex.Replace(key, @"(?<!\p{L})اتومات(?:یک)?(?!\p{L})", "اتوماتیک");
            key = Regex.Replace(key, @"(?<!\p{L})پانا(?:وراما)?(?!\p{L})", "پانوراما");
            key = Regex.Replace(key, @"(?<!\p{L})تیو\s*(?:تری|تیری|3)(?!\p{L})", "tu3");
            key = Regex.Replace(key, @"(?<!\p{L})تیو\s*(?:فایو|5)(?!\p{L})", "tu5");
            return string.Join(" ", key.Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct());
        }

        internal static string ResolveArchiveTransmission(string evidence, string trim)
        {
            var inferred = ExtractArchiveFacts(trim).Transmission;
            if (evidence == "Automatic" && inferred == "Manual" &&
                !HasManualTransmission(NormalizeArchiveEvidence(trim).ToLowerInvariant(), true))
                inferred = "Unknown";
            return evidence == "Unknown" ? "Unknown" :
                inferred == "Unknown" || inferred == evidence ? evidence : "Unknown";
        }

        internal static string NormalizeArchiveEvidence(string? value)
        {
            var text = Regex.Replace(NormalizeText(value), @"[\u200E\u200F\u202A-\u202E\u2066-\u2069]", "");
            text = Regex.Replace(text, @"(?:مدل|سال ساخت|سال تولید)(?=\d)", "$0 ");
            text = Regex.Replace(text, @"(?<!\d)(207|206)(?=\p{L})", "$1 ");
            text = Regex.Replace(text, @"(?<=پانا)(?=اتومات(?:یک)?|اتو(?!\p{L}))", " ");
            text = Regex.Replace(text, @"(?<=\p{L})(?=v[1-4](?![a-z0-9]))", " ");
            text = Regex.Replace(text, @"(?<=\p{L})(?=[sl][78](?![a-z0-9]))", " ");
            text = Regex.Replace(text, @"(?<=\d)(?=روز|برج)", " ");
            // Formatting such as "3/390 /000" is one full asking price.
            text = Regex.Replace(text, @"(?<=\d)[^\S\r\n]*/[^\S\r\n]*(?=\d{3}(?!\d))", "/");
            return Regex.Replace(text, @"(?<=\d)(?=سفید|مشکی|خاکستری|طوسی|قرمز|آبی)", " ");
        }

        internal static string CleanArchiveIdentity(string? value)
        {
            // Remove slash-prefixed delivery months before CatalogNormalize
            // discards the slash and turns them into stray trim digits.
            var normalized = Regex.Replace(StripIdentityContact(NormalizeArchiveEvidence(value)), @"(?<!\S)/\d{1,2}(?!\S)", " ");
            var text = CatalogNormalize(normalized);
            text = Regex.Replace(text, @"^ایکس\s*33\s+x33(?=\s|$)", "ایکس 33");
            text = Regex.Replace(text, @"(?<!\S)اطلس\s+اس\s+s(?!\S)", "اطلس s");
            text = Regex.Replace(text, @"^(207|206|405|301|اریسان|ریرا)(?:\s+\1)+(?=\s|$)", "$1");
            text = Regex.Replace(text, @"^207(?=\p{L})", "207 ");
            text = Regex.Replace(text, @"\s+(?:سفید|مشکی|خاکستری|طوسی|قرمز|آبی)(?:\s|$).*$", "");
            // Seller presentation and delivery wording must never be treated as trim
            // identity. Condition is still read from the original vehicle block.
            text = Regex.Replace(text, @"(?<!\S)(?:به\s*ر[وؤ]یت(?:\s*صفر)?|ر[وؤ]یت|به\s*روی[تیت](?:\s*صفر)?|در\s*حد\s*صفر|مشابه\s*صفر|سند\s*آماده|آماده\s*تحویل|تحویل\s*فوری|قابل\s*تحویل|با\s*کفی)(?!\S)", " ");
            text = Regex.Replace(text, @"(?<!\S)(?:روز\s*(?:تهران|طهران|اصفهان)|روزتهران|روزاصفهان)(?!\S)", " ");
            text = Regex.Replace(text, @"(?<!\S)(?:روز+|رووز|روژ|فردایی|فردا|برج(?:\s+\d{1,2})?|اپکویی|طهران|تهران|قابل(?:\s+تحویل)?|مدل)(?!\S)", " ");
            text = Regex.Replace(text, @"(?<!\S)/\d{1,2}(?!\S)", " ");
            text = Regex.Replace(text, @"(?<!\S)\d+\s*دستگاه(?!\S)|(?<!\S)\d+(?:[/.,]\d{3})?\s*(?:هزار\s*کار|تا\s*کار)(?!\S)", " ");
            return Regex.Replace(Regex.Replace(text, @"\s+", " ").Trim(), @"(?:^|\s)(?:و|با|پشت)$", "").Trim();
        }

        private static bool IsStandaloneArchiveTrimLine(string line)
        {
            var clean = CleanArchiveIdentity(line);
            if (Regex.IsMatch(clean, @"^فول\s+(?:دوربین|مانیتور|سانروف)$")) return true;
            if (Regex.IsMatch(clean, @"^(?:با|بدون|فاقد)\s+(?:مانیتور|سانروف|مولتی(?:\s*مدیا)?|رینگ|ضبط)(?:\s|$)"))
                return Regex.IsMatch(clean, @"^(?:با|بدون|فاقد)\s+(?:مانیتور|سانروف|مولتی(?:\s*مدیا)?|رینگ|ضبط)$");
            const string token = @"(?:رینگ|تک|مخزن\s+(?:کوچک|بزرگ)|کنسول\s+وسط|اتو|اتومات(?:یک)?|دنده(?:\s*ای)?|دستی|فلز|سقف|پانا(?:وراما)?|پانوراما|هیدرولیک|برقی|tu[35]p?|ef7p?|xu7p?|v[1-4]|توربو|پلاس|تیوفایو|تیوتری|تیوتیری)";
            return Regex.IsMatch(clean, "^(?:" + token + ")(?:\\s+" + token + ")*$", RegexOptions.IgnoreCase);
        }

        // A numbered gear/speed specification is not a second transmission type
        // when the seller explicitly says automatic. Still retain genuinely manual
        // labels (including "دنده دستی") as conflicting evidence.
        private static bool HasManualTransmission(string text, bool automatic)
        {
            if (automatic)
                text = Regex.Replace(text, @"(?<![\p{L}\d])\d{1,2}[^\S\r\n]*(?:سرعته|دنده(?![^\S\r\n]*(?:ای|دستی)))(?![\p{L}\d])", " ");
            return Regex.IsMatch(text, @"(?<!\p{L})(?:دنده\s*ای|دنده\s*دستی|دنده|دستی|mt|[56]\s*سرعته)(?!\p{L})");
        }

        internal static (string Transmission, string? Engine, string Condition, int? Mileage, string SaleStatus) ExtractArchiveFacts(string block)
        {
            var text = Regex.Replace(NormalizeArchiveEvidence(block), @"(?<!\d)(?:\+98|0098|0)9(?:[\s_-]*\d){9}(?!\d)", " ").Replace('ي', 'ی').Replace('ك', 'ک').Replace('\u200c', ' ').ToLowerInvariant();
            text = new string(text.Select(c => c >= '۰' && c <= '۹' ? (char)('0' + c - '۰') :
                c >= '٠' && c <= '٩' ? (char)('0' + c - '٠') : c).ToArray());
            var automatic = Regex.IsMatch(text, @"(?<![\p{L}\d])(?:اتومات(?:یک)?|اتو|خودکار|cvt|dct|at)(?![\p{L}\d])");
            var manual = HasManualTransmission(text, automatic);
            var engines = ExtractArchiveEngines(text);
            var mileages = new HashSet<int>();
            const string number = @"(?<n>\d{1,6}(?:[/,٬.]\d{3})?)(?!\d)[^\S\r\n]*(?<k>هزار)?";
            const string prefix = @"(?:کارکرد|آمپر|امپر)[^\S\r\n]*[:：]?[^\S\r\n]*";
            const string suffix = @"[^\S\r\n]*(?:دونه[^\S\r\n]+پشت[^\S\r\n]*[\u0627\u0622]مپر|تا[^\S\r\n]*(?:کار(?:کرد)?|دونه|(?:پشت[^\S\r\n]*)?[\u0627\u0622]مپر)|پشت[^\S\r\n]*[\u0627\u0622]مپر|[\u0627\u0622]مپر|کار(?:کرد)?|کیلو[^\S\r\n]*متر|km)(?!\p{L})";
            foreach (var line in Regex.Replace(text, @"((?:کارکرد|آمپر|امپر)[^\S\r\n]*)\n[^\S\r\n]*(?=\d{1,6}[^\S\r\n]*هزار)", "$1 ").Split('\n'))
            {
                var explicitMatches = Regex.Matches(line, prefix + number);
                var matches = explicitMatches.Count > 0 ? explicitMatches : Regex.Matches(line, @"(?<![\d/.,])" + number + suffix);
                foreach (Match m in matches)
                {
                    if (int.TryParse(Regex.Replace(m.Groups["n"].Value, @"[/,٬.]", ""), out var n))
                    {
                        var distance = (long)n * (m.Groups["k"].Success ? 1000 : 1);
                        if (distance <= int.MaxValue) mileages.Add((int)distance);
                    }
                }
            }
            int? mileage = mileages.Count == 1 ? mileages.Single() : null;
            var used = mileages.Any(n => n > 0) || Regex.IsMatch(text, @"کارکرده|دست\s*دوم|(?:در\s*حد|مشابه)\s*نو|(?:مشابه|در\s*حد|به\s*رو[یئ]ت)\s*صفر");
            var zero = !Regex.IsMatch(text, @"(?:مشابه|به\s*روی[تیت]|در\s*حد)\s*صفر") && Regex.IsMatch(text, @"(?<!\p{L})(?:صفر(?:\s*کیلومتر)?|خشک)(?!\p{L})") || mileage == 0;
            var status = Regex.IsMatch(text, @"انجام\s*شد\s*(?:خدا\s*)?برکت|فروخته\s*شد|تمام\s*[❌✖]|تمام\s*برکت|تمام\s+تهران\s*[❌✖]|تمام\s*شد|فروش\s*تمام\s*شد|اتمام\s*موجودی|(?:^|\n)\s*تمام\s*(?:$|\n)") ? "Sold" :
                Regex.IsMatch(text, @"حواله|پیش\s*فروش|پیش\s*پرداخت|اقساط|بیعانه|قسطی|ودیعه|ثبت\s*نام") ? "NonFullSale" :
                Regex.IsMatch(text, @"خر+یدار|حریدار|خواهان|معاوضه") ? "Wanted" : "Available";
            return (automatic == manual ? "Unknown" : automatic ? "Automatic" : "Manual",
                engines.Length == 1 ? engines[0] : null, used ? "Used" : zero ? "Zero" : "Unknown", mileage, status);
        }

        private static string[] ExtractArchiveEngines(string? evidence)
        {
            var text = NormalizeArchiveEvidence(evidence).ToLowerInvariant();
            return Regex.Matches(text, @"(?<![\p{L}\d])(?:tu[ \t-]*[35](?:[ \t-]*p)?|ef[ \t-]*7(?:[ \t-]*p)?|xu[ \t-]*7(?:[ \t-]*p)?|تیو[ \t-]*(?:فایو|5|تری|تیری|3))(?![\p{L}\d])")
                .Select(m => Regex.Replace(m.Value, @"[\s-]+", "").Replace("تیوفایو", "TU5").Replace("تیوتری", "TU3").Replace("تیوتیری", "TU3").Replace("تیو3", "TU3").Replace("تیو5", "TU5").ToUpperInvariant()).Distinct().ToArray();
        }

        internal static string? ExtractArchiveFullPrice(string block)
        {
            // Use one candidate set for all supported formats, including explicit units.
            // Exclude non-price lines before the existing unit-aware parser.
            var lines = NormalizeArchiveEvidence(block).Split('\n').Select(line =>
            {
                line = Regex.Replace(line, @"^\s*پلاک\s*(?:13|14|20)\d{2}\s*(?:روز|برج\s*\d{1,2}(?!\d))?\s*(?:حومه|تهران|اپکویی)?\s*(?:[\uD800-\uDBFF][\uDC00-\uDFFF]|[\p{S}\p{P}])(?:[\uD800-\uDBFF][\uDC00-\uDFFF]|[\p{S}\p{P}\s\uFE0F])*?(?:فردایی\s*)?(?<price>\d{4,5})(?:[\uD800-\uDBFF][\uDC00-\uDFFF]|[\p{S}\p{P}\s\uFE0F])*$", "قیمت ${price}");
                line = Regex.Replace(line, @"^(?:با\s*پلاک|رینگ)\s+(?=\d{1,3}(?:/\d{3}){1,3}\s*$)", "قیمت ");
                // Telegram sellers often append a formatted asking price to the
                // vehicle/delivery line, followed by emoji or a phone number.
                // Keep the price token, not the surrounding delivery text.
                var inlinePrices = Regex.Matches(line,
                    @"(?<![\d/.,])(?<price>(?:\d{1,3}(?:[/.,]\d{3}){2,3}|\d{1,2}[/.,]\d{3}))(?![\d/.,])");
                if (inlinePrices.Count == 1 &&
                    !Regex.IsMatch(line, @"کارکرد|آمپر|امپر|کیلو\s*متر|هزار\s*تا|بیعانه|اقساط|پیش\s*پرداخت|تخفیف|کاور|لوازم|بیمه|مالیات|شماره|کد|تاریخ"))
                    return "قیمت " + inlinePrices[0].Groups["price"].Value;
                // Keep an explicitly labelled full price even when the seller
                // appends "تخفیف" without a separator.
                return Regex.Replace(line, @"(?<=\d)(?=تخفیف\b)", " ");
            }).Where(line =>
                !Regex.IsMatch(line, @"کارکرد|آمپر|امپر|کیلو\s*متر|تا\s*(?:کار|دونه)|هزار\s*کار|بیعانه|اقساط|پیش\s*پرداخت|تخفیف|تماس|شماره|کد|تاریخ|برج|پلاک")
                || Regex.IsMatch(line, @"(?:^|\s)قیمت\s*[:：]?\s*\d"));
            return ExtractPrice(string.Join("\n", lines.Select(line =>
                Regex.Replace(Regex.Replace(line, @"\s+تخفیف\b.*$", "", RegexOptions.IgnoreCase), @"(?:^|[\s\p{S}])(?:قیمت|مبلغ|نرخ)\s*[:：]?\s*(?=\d)", " قیمت "))));

        }

        internal static (string Model, string Trim) SplitArchiveIdentity(string? name, string? explicitTrim)
        {
            var model = CleanArchiveIdentity(name);
            model = Regex.Replace(model, @"^(207|اریسان|ریرا)\s+\1(?=\s|$)", "$1");
            model = Regex.Replace(model, @"^207(?=\p{L})", "207 ");
            model = Regex.Replace(model, @"\s+(?:سفید|مشکی|خاکستری|طوسی|قرمز|آبی|خشک|وارداتی|آماده تحویل|فعال|موجود)(?:\s|$).*$", "").Trim();
            var trim = CleanArchiveIdentity(explicitTrim);
            if (trim.Length == 0)
            {
                var match = Regex.Match(model, @"(?<!\S)(?:اتوماتیک|اتومات|اتو|خودکار|دنده ای|دنده|[56] سرعته|پانوراما|پانا|سقف|تیپ|توربو|اپشنال|پلاس|v[1-4]|gl|g|cvt|mt|at|ef7p?|tu[35]p?|xu7p?|دوال|دوگانه)(?!\S)");
                if (match.Success && match.Index > 0)
                {
                    trim = model[match.Index..];
                    model = model[..match.Index].Trim();
                }
            }
            trim = Regex.Replace(trim, @"(?<!\S)اتومات(?!\S)", "اتوماتیک");
            return (model, trim);
        }

        private static bool IsArchiveHeader(string line)
        {
            if (Regex.IsMatch(line, @"^(?:207|206|405|301)$")) return true;
            if (!Regex.IsMatch(line, @"^[\p{L}\d]") || !Regex.IsMatch(line, @"\p{L}")) return false;
            if (Regex.IsMatch(line, @"^(?:موجودی|حواله|خریدارم|حریدارم|قیمت|مبلغ|مدل|سال|تولید|تحویل|پلاک|کارکرد|آمپر|امپر|برج|روز|با|بدون|فاقد|فول|مدارک|سند|گارانتی|تماس|شماره|آدرس|تبریک|تسلیت|سلام|خریدار|معاوضه|تومان|میلیون|میلیارد|رنگ|بدنه|داخل|کابین|صندلی|روکش|داشبورد|تودوزی|سفید|مشکی|خاکستری|طوسی|قرمز|آبی)(?:\s|$)")) return false;
            if (Regex.IsMatch(line, @"^\d+(?:[/.,]\d+)*\s*(?:تومان|تومن|میلیون|میلیارد|روز|برج|آمپر|کیلومتر|هزار|تا|عدد|ب\d)")) return false;
            return Regex.IsMatch(line, @"^(?:فروش\s+)?[\p{L}\d]+(?:[\s-]+[\p{L}\d]+){0,14}(?:\s*[/.,]\d+)?(?:\s|$)")
                && !Regex.IsMatch(line, @"https?://|@|عضویت|کانال|تخفیف|مبارک|تسلیت");
        }

        private static bool Is405ModelNumber(string before, string token) =>
            token == "405" && Regex.IsMatch(before.Trim(), @"^(?:فروش(?:\s+|$))?(?:(?:پژو|peugeot)\s*)?$", RegexOptions.IgnoreCase);

        private static string? FindArchiveYear(string line, bool header)
        {
            var normalizedLine = NormalizeArchiveEvidence(line);
            if (Regex.IsMatch(normalizedLine, @"^\s*پلاک\s+(?:13|14|19|20)\d{2}")) return null;
            var text = Regex.Split(normalizedLine, @"تحویل|پلاک|کارکرد|آمپر|امپر|قیمت|مبلغ|بیعانه|اقساط")[0];
            var years = new HashSet<string>();
            foreach (Match match in Regex.Matches(text, @"(?<![\p{L}\d/.,-])(?:13\d{2}|14\d{2}|19[89]\d|20\d{2}|39\d|40\d|[89]\d|0\d)(?!\d)(?=$|\s|[/.,]|روز|برج|فعال|ب\d)"))
            {
                var before = text[..match.Index].Trim();
                var after = text[(match.Index + match.Length)..].Trim();
                if (header && Is405ModelNumber(before, match.Value)) continue;
                if (Regex.IsMatch(after, @"^(?:دو\s*لیتری|لیتر|سی\s*سی|cc|هیبرید\s*موتور)")) continue;
                var labelled = Regex.IsMatch(before, @"(?:مدل|سال ساخت|سال تولید|تولید)\s*[:：]?$");
                if (Regex.IsMatch(after, @"^(?:[/.,]\d{3,}|میلیون|میلیارد|تومان|تومن|هزار|کیلومتر|تا\b|یا\b|[-–]\s*\d)")) continue;
                if (!header && before.Length > 0 && !labelled && !Regex.IsMatch(before, @"لیتری|لیتر|هیبرید")) continue;
                if (header && !labelled && Regex.IsMatch(before, @"^(?:فروش\s+)?\p{L}+$") && match.Value.Length <= 3 && after.Length == 0) continue;
                // A bare 19xx line is also a realistic asking price in millions.
                // Outside the vehicle headline require an explicit year label or date qualifier.
                if (match.Value.StartsWith("19", StringComparison.Ordinal) && match.Value.Length == 4 &&
                    !header && !labelled && !Regex.IsMatch(after, @"^(?:روز|برج|/\d{1,2}(?!\d))")) continue;
                if (match.Value.Length == 2 && !labelled) continue;
                var raw = match.Value.StartsWith("39") ? "1" + match.Value : match.Value;
                if (raw.Length == 2 && labelled && int.TryParse(raw, out var shortYear))
                    raw = (shortYear >= 80 ? 1300 + shortYear : 1400 + shortYear).ToString(CultureInfo.InvariantCulture);
                var year = NormalizeManufacturingYear(raw);
                if (year != null && int.TryParse(year, out var y) && y >= 1980 && y <= DateTime.UtcNow.Year + 1) years.Add(year);
            }
            return years.Count == 1 ? years.Single() : null;
        }

        internal static string FormatArchive(ArchivePayload payload) =>
            string.Join("\n\n", payload.Vehicles.Select(FormatVehicle));

        private static string FormatVehicle(ArchivedVehicle vehicle)
        {
            var name = string.IsNullOrWhiteSpace(vehicle.DisplayName)
                ? string.Join(" ", new[] { vehicle.Model, vehicle.Trim }.Where(v => !string.IsNullOrWhiteSpace(v)))
                : vehicle.DisplayName;
            var year = int.TryParse(vehicle.Year, out var gregorian) && gregorian >= 1921 && gregorian <= 2099
                ? (gregorian - 621).ToString(CultureInfo.InvariantCulture)
                : "سال نامشخص";
            var price = vehicle.IsSale && CarPriceReferenceBuilder.TryConvertPrice(vehicle.Price, out var billion)
                ? (billion * 1000000000m).ToString("#,0", CultureInfo.InvariantCulture).Replace(",", "٬") + " تومان"
                : "نامشخص";
            return PersianDigits(name + " " + year + "\nقیمت: " + price)
                + (vehicle.IsSale ? "" : "\nآگهی غیر فروش");
        }

        private static string PersianDigits(string value) =>
            new string(value.Select(c => c >= '0' && c <= '9' ? (char)('۰' + c - '0') : c).ToArray());

        // Resolve the model before checking any trim. A partial name is accepted
        // only when its complete token identifies one catalog model unambiguously.
        internal static string? ResolveCatalogModel(string advertisement, IEnumerable<string> catalogModels)
        {
            var models = catalogModels.Select(CatalogNormalize)
                .Where(model => model.Length > 0).Distinct(StringComparer.Ordinal).ToList();
            var text = CatalogNormalize(advertisement);
            var fullMatches = models.Where(model => CatalogContains(text, model)).ToList();
            var specific = fullMatches.Where(model => !fullMatches.Any(other =>
                other != model && CatalogContains(other, model))).ToList();
            if (specific.Count > 1) return null;

            var tokens = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
            var partialMatches = models.Where(model => model.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Any(token => token.Length > 1 && tokens.Contains(token) &&
                    models.Count(other => CatalogContains(other, token)) == 1)).ToList();
            if (specific.Count == 1)
                return partialMatches.Any(model => model != specific[0] &&
                    !CatalogContains(specific[0], model)) ? null : specific[0];

            return partialMatches.Count == 1 ? partialMatches[0] : null;
        }

        internal static Dictionary<int, long> MatchAdvertisementOwners(
            IReadOnlyList<ParsedCar> advertisements,
            IReadOnlyCollection<(long Id, string Model, string Tip)> catalog)
        {
            var owners = new Dictionary<int, long>();
            for (var i = 0; i < advertisements.Count; i++)
            {
                var owner = MatchCatalogCar(advertisements[i].Name, catalog);
                if (owner.HasValue) owners[i] = owner.Value;
            }
            return owners;
        }

        internal static string CatalogNormalize(string? value)
        {
            var text = NormalizeText(value).Replace('آ', 'ا').Replace('أ', 'ا').Replace('إ', 'ا')
                .Replace('ي', 'ی').Replace('ك', 'ک').Replace('\u200c', ' ');
            text = new string(text.Select(c => c >= '۰' && c <= '۹' ? (char)('0' + c - '۰') :
                c >= '٠' && c <= '٩' ? (char)('0' + c - '٠') : c).ToArray());
            return Regex.Replace(Regex.Replace(text, @"[^\p{L}\p{N}]+", " "), @"\s+", " ").Trim().ToLowerInvariant();
        }

        // Only structural normalization; semantic aliases belong to stored data.
        internal static string NormalizeTrimTerms(string value)
        {
            return CatalogNormalize(value);
        }

        // All required trim tokens must be present, independently of word order.
        internal static bool TrimContains(string advertisement, string trim)
        {
            var actual = NormalizeTrimTerms(advertisement).Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .ToHashSet(StringComparer.Ordinal);
            var required = NormalizeTrimTerms(trim).Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .ToHashSet(StringComparer.Ordinal);
            if (required.Count == 0 || !required.IsSubsetOf(actual)) return false;
            return true;
        }

        // Compare normalized trim feature tokens independent of word order.
        // Only a strict superset can eliminate a less-specific trim; equal token
        // sets (including duplicate catalog rows) remain ambiguous.
        internal static bool IsStrictlyMoreSpecificTrim(string candidate, string other)
        {
            var candidateTokens = NormalizeTrimTerms(candidate).Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .ToHashSet(StringComparer.Ordinal);
            var otherTokens = NormalizeTrimTerms(other).Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .ToHashSet(StringComparer.Ordinal);
            return candidateTokens.IsProperSupersetOf(otherTokens);
        }

        internal static bool CatalogContains(string advertisement, string term)
        {
            var value = CatalogNormalize(advertisement);
            var token = CatalogNormalize(term);
            return token.Length > 0 && (" " + value + " ").Contains(" " + token + " ", StringComparison.Ordinal);
        }

        // Match model first, then trim within that model. Ambiguity is never
        // resolved using string length: a wrong CarId would corrupt reference prices.
        public static long? MatchCatalogCar(string advertisement,
            IReadOnlyCollection<(long Id, string Model, string Tip)> catalog)
        {
            var text = CatalogNormalize(advertisement);
            if (text.Length == 0) return null;

            var modelName = ResolveCatalogModel(text, catalog.Select(x => x.Model));
            if (modelName == null) return null;
            var modelTrims = catalog.Where(item => CatalogNormalize(item.Model) == modelName).ToList();
            var candidates = modelTrims.Where(item => TrimContains(text, item.Tip)).ToList();
            var specificTrims = candidates.Where(item => !candidates.Any(other =>
                item.Id != other.Id && IsStrictlyMoreSpecificTrim(other.Tip, item.Tip))).ToList();
            if (specificTrims.Count != 1) return null;

            return specificTrims[0].Id;
        }

        // Canonical comparison key: 1405 / 405 / 05 => 2026.
        // This is a model-year convention, not a calendar-date conversion.
        internal static string NormalizeManufacturingYear(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var value = CatalogNormalize(raw).Trim();
            if (!Regex.IsMatch(value, @"^\d{2,4}$")) return null;
            if (!int.TryParse(value, out var year)) return null;
            if (year >= 1980 && year <= 2099) return year.ToString(CultureInfo.InvariantCulture);
            if (year >= 1300 && year <= 1399) return (year + 621).ToString(CultureInfo.InvariantCulture);
            if (year >= 1400 && year <= 1499) return (year + 621).ToString(CultureInfo.InvariantCulture);
            if (year >= 400 && year <= 499) return (year + 1621).ToString(CultureInfo.InvariantCulture);
            if (value.Length == 2 && year <= 30) return (2021 + year).ToString(CultureInfo.InvariantCulture);
            return null;
        }


            private static readonly Regex FullYearRegex = new Regex(
                @"(?<!\d)(?:13\d{2}|14\d{2}|20\d{2})(?!\d)",
                RegexOptions.Compiled);

            private static readonly Regex ShortYearRegex = new Regex(
                @"(?<!\d)(?<year>40[0-9])(?=\s*(?:روز|رووز|برج|ب\s*\d+|مدل))",
                RegexOptions.Compiled);

            private static readonly Regex PriceTokenRegex = new Regex(
                @"(?<!\d)(?:\d{1,3}(?:[.,/]\d{3,6})+|\d{4,8})(?!\d)",
                RegexOptions.Compiled);

            private static readonly Regex ExplicitPriceRegex = new Regex(
                @"(?<!\d)\d+(?:[.,/]\d{1,3})?\s*(?:میلیارد|میلیون)",
                RegexOptions.Compiled);

            // Colloquial Iranian car-ad prices: "4 تومن" means four billion in this context.
            private static readonly Regex ColloquialPriceRegex = new Regex(
                @"(?<![\p{L}\d])(?<amount>\d+(?:[.,/]\d{1,3})?)\s*(?:تومن|تومان)(?![\p{L}])",
                RegexOptions.Compiled);

            private static readonly Regex PhoneRegex = new Regex(
                @"(?<![\d.,/])(?:(?:\+98|0098|0)[ \t\u200c\-()]*(?:9(?:[ \t\u200c\-()]*\d){9}|[1-8](?:[ \t\u200c\-()]*\d){9})|9(?:[ \t\u200c\-()]*\d){9,10})(?![\d.,/])",
                RegexOptions.Compiled);

            private static readonly Regex MileageRegex = new Regex(
                @"کارکرد|کیلومتر|آمپر|هزار\s*تا",
                RegexOptions.Compiled);

            private static readonly Regex NoiseRegex = new Regex(
                @"(?<![\p{L}\p{N}])(?:قابل\s+تحویل|تحویل|سفید|مشکی|سیاه|" +
                @"خاکستری|طوسی|نقره\s*ای|ذغالی|کرم|قرمز|آبی|سبز|تهران|" +
                @"اصفهان|قم|پلاک|سند|آماده|گارانتی|خودرو)(?![\p{L}\p{N}])",
                RegexOptions.Compiled);

            public static List<ParsedCar> ParseCatalog(string message, IReadOnlyCollection<string> models)
            {
                var result = new List<ParsedCar>();
                if (string.IsNullOrWhiteSpace(message) || models.Count == 0) return result;
                var prepared = Regex.Replace(NormalizeText(message), @"(?m)^([\s\p{P}\p{S}]*)(?:فروشنده|فروش|خریدارم|خریدار|موجودی|حواله)\s*[:：]?\s+", "$1");
                var lines = NormalizeArchiveYears(prepared, models).Replace("\r", "").Split('\n');
                var starts = Enumerable.Range(0, lines.Length)
                    .Where(index => IsCatalogVehicleHeader(CleanLine(lines[index]), models))
                    .ToList();
                for (var i = 0; i < starts.Count; i++)
                {
                    var start = starts[i];
                    var end = i + 1 < starts.Count ? starts[i + 1] : lines.Length;
                    var block = string.Join("\n", lines.Skip(start).Take(end - start));
                    result.Add(new ParsedCar
                    {
                        Name = ExtractName(CleanLine(lines[start])),
                        Price = ExtractPrice(block),
                        Year = ExtractYearCatalog(block, lines[start])
                    });
                }
                return result;
            }

            // A catalog model mentioned in a delivery date, comparison or description
            // is not a new vehicle. Require the model to begin the cleaned header.
            private static bool IsCatalogVehicleHeader(string line, IReadOnlyCollection<string> models)
            {
                if (string.IsNullOrWhiteSpace(line) ||
                    Regex.IsMatch(line, @"^(?:معاوضه|تعویض|مقایسه|مشابه|در\s+حد|با\s+خودروی|برج|روز|مدل|قیمت|مبلغ|فروش|تحویل|رینگ|قالپاق)(?:\s|$)"))
                    return false;

                return models.Any(model =>
                {
                    var token = CatalogNormalize(NormalizeArchiveEvidence(model));
                    if (token.Length == 0) return false;
                    // Avoid interpreting numeric catalog names as delivery months.
                    if (Regex.IsMatch(token, @"^\d{1,2}$")) return false;
                    var normalized = Regex.Replace(CatalogNormalize(NormalizeArchiveEvidence(line)), @"(?<=\d)(?=\p{L})", " ");
                    token = Regex.Replace(token, @"(?<=\d)(?=\p{L})", " ");
                    return normalized.Equals(token, StringComparison.Ordinal) ||
                        normalized.StartsWith(token + " ", StringComparison.Ordinal);
                });
            }

            private static string ExtractYearCatalog(string block, string header)
            {
                var candidates = new HashSet<string>(StringComparer.Ordinal);
                var first = true;
                foreach (var line in block.Split('\n'))
                {
                    var text = Regex.Split(NormalizeText(line), @"تحویل|پلاک|کارکرد|آمپر|امپر|قیمت|بیعانه|اقساط")[0];
                    var pattern = first
                        ? @"(?<![\p{L}\d/.,-])(?:19\d{2}|20\d{2})(?!\d)(?=$|\s|[/.,]|روز|برج|ب\d)"
                        : @"^\s*(?:مدل\s*[:.]?\s*(?:19\d{2}|20\d{2})(?!\d)|(?:19\d{2}|20\d{2})(?=\s*(?:روز|برج|ب\d|/0?[1-9](?!\d)|/1[0-2](?!\d))))";
                    foreach (Match match in Regex.Matches(text, pattern))
                    {
                        var year = Regex.Match(match.Value, @"(?:19|20)\d{2}").Value;
                        if (year.Length > 0) candidates.Add(year);
                    }
                    first = false;
                }
                return candidates.Count == 1 ? candidates.Single() : null;
            }

            // Keep the technical identity before a phone/contact suffix. The original
            // advertisement remains available separately as evidence.
            private static string StripIdentityContact(string value)
            {
                var phone = PhoneRegex.Match(value);
                if (phone.Success) value = value[..phone.Index];
                return Regex.Replace(value, @"(?:^|\s)(?:تماس|شماره تماس|شماره تلفن|خانم|آقای|اقای)(?:\s|[:：]|$).*$", "").Trim();
            }

            private static string ExtractName(string header)
            {
                var name = StripIdentityContact(NormalizeText(header));

                name = FullYearRegex.Replace(name, " ");
                name = ShortYearRegex.Replace(name, " ");
                name = Regex.Replace(name, @"مدل\s*(?:40[0-9]|0[0-9])(?=\D|$)", " ");
                name = ExplicitPriceRegex.Replace(name, " ");
                name = PriceTokenRegex.Replace(name, " ");
                name = NoiseRegex.Replace(name, " ");
                // Remove delivery and presentation details, never the preceding trim.
                // A standalone "405" in "مدل 405 روز" is not the model of a 207.
                name = Regex.Replace(name,
                    @"\b(?:برج\s*\d{1,2}|روز{2,}\S*|قالپاق|با\s+رینگ\s+شرکتی|رینگ\s+شرکتی)\b",
                    " ");
                name = Regex.Replace(name, @"\s+", " ").Trim();
                return name.Trim(' ', '-', '/', ',', '،', ':', '؛');
            }

            private static string ExtractPrice(string block)
            {
                var candidates = new HashSet<decimal>();
                var explicitUnits = new HashSet<decimal>();
                foreach (var rawLine in block.Split('\n'))
                {
                    var normalizedLine = NormalizeText(rawLine);
                    var line = PhoneRegex.Replace(normalizedLine, match =>
                    {
                        // An explicitly labelled full Toman figure may start
                        // with 9; avoid confusing that price with a bare phone.
                        var before = normalizedLine[..match.Index];
                        return match.Value.StartsWith("9", StringComparison.Ordinal) &&
                            Regex.IsMatch(before, @"(?:^|[\s\p{S}])(?:قیمت|مبلغ|نرخ)\s*[:：]?\s*$")
                                ? match.Value : " ";
                    }).Replace('٬', ',').Replace('٫', '.').Trim();
                    if (Regex.IsMatch(line, @"پیش\s*پرداخت|بیعانه|اقساط|قسط|ودیعه|کاور|لوازم|بیمه|مالیات|تخفیف"))
                        continue;
                    var label = Regex.Match(line, @"(?:^|[\s\p{S}])(?:قیمت|مبلغ|نرخ)\s*[:：]?\s*(?=\d)");
                    if (label.Success) line = line[(label.Index + label.Length)..];
                    else if (MileageRegex.IsMatch(line)) continue;
                    line = Regex.Split(line, @"کارکرد|کیلومتر|آمپر|امپر|تحویل|پلاک|شماره|تماس")[0];
                    var whole = Regex.Replace(line, @"^[\s\p{S}\p{P}\p{M}\p{Cf}\uD800-\uDFFF]+|[\s\p{S}\p{P}\p{M}\p{Cf}\uD800-\uDFFF]+$", "");
                    var match = Regex.Match(whole, @"^(?<n>\d+(?:[/.,]\d+)*)(?:\s*(?<u>میلیارد|میلیون|تومان|تومن|ریال))?(?:\s*تومان)?$");
                    if (!match.Success)
                    {
                        // An inline shorthand is accepted only at the end of a vehicle line.
                        match = Regex.Match(whole, @"(?<![\d/.,])(?<n>\d{1,2}[/.,]\d{3})\s*$");
                        if (!match.Success || Regex.IsMatch(whole, @"مدل\s*$|سال\s*$|کد|تاریخ|برج\s*\d{1,2}\s*$|تا\s*کار|کارکرد|کیلومتر|آمپر|امپر|شماره")) continue;
                    }
                    var token = match.Groups["n"].Value;
                    var unit = match.Groups["u"].Value;
                    decimal amount;
                    if (Regex.IsMatch(token, @"^\d{1,3}(?:[/.,]\d{3}){2,3}$|^\d{4}[/.,]\d{3}(?:[/.,]\d{3})?$"))
                    {
                        if (!decimal.TryParse(Regex.Replace(token, @"\D", ""), NumberStyles.None, CultureInfo.InvariantCulture, out amount)) continue;
                        if (unit == "ریال") amount /= 10m;
                        else if (unit == "میلیون" || unit == "میلیارد") continue;
                        amount /= amount >= 100_000_000m || unit == "تومان" || unit == "تومن" || unit == "ریال" ? 1_000_000_000m : 1_000_000m;
                    }
                    else
                    {
                        if (!decimal.TryParse(token.Replace('/', '.').Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out amount)) continue;
                        if (unit == "میلیون") amount /= 1000m;
                        else if (unit == "ریال") amount /= 10_000_000_000m;
                        else if (unit == "تومان" || unit == "تومن")
                        {
                            if (amount >= 100_000_000m) amount /= 1_000_000_000m;
                            else if (amount >= 1000m) amount /= 1000m;
                            else if (amount >= 100m) continue;
                        }
                        else if (unit != "میلیارد")
                        {
                            if (Regex.IsMatch(token, @"^\d{1,2}[/.,]\d{3}$")) { }
                            else if (Regex.IsMatch(token, @"^\d{4,5}$"))
                            {
                                if (!label.Success && Regex.IsMatch(token, @"^(?:13\d{2}|14\d{2}|20\d{2})$")) continue;
                                amount /= 1000m;
                            }
                            else if (Regex.IsMatch(token, @"^\d{6,8}$")) amount /= 1_000_000m;
                            else if (Regex.IsMatch(token, @"^\d{9,11}$"))
                            {
                                // Bare long numbers are indistinguishable from contact
                                // numbers; require an explicit asking-price label.
                                if (!label.Success) continue;
                                amount /= 1_000_000_000m;
                            }
                            else continue;
                        }
                    }
                    // Conservative full-vehicle asking-price floor; not a market valuation.
                    if (amount >= 0.1m && amount < 1000m)
                    {
                        candidates.Add(amount);
                        if (unit == "میلیارد" || ((unit == "تومان" || unit == "تومن") && amount < 100m && token.Length <= 5)) explicitUnits.Add(amount);
                    }
                }
                if (candidates.Count != 1) return null;
                var candidate = candidates.Single();
                // Preserve the existing SQL archive contract (millions or explicit billion).
                return !explicitUnits.Contains(candidate) && candidate >= 1m && candidate < 100m && candidate * 1000m == decimal.Truncate(candidate * 1000m)
                    ? (candidate * 1000m).ToString("0", CultureInfo.InvariantCulture)
                    : candidate.ToString("0.#########", CultureInfo.InvariantCulture) + " میلیارد";
            }

            private static string CleanLine(string value)
            {
                var line = NormalizeText(value);
                line = Regex.Replace(line, @"^[\s\p{P}\p{S}]+", string.Empty);
                return Regex.Replace(line, @"\s+", " ").Trim();
            }

            // Archive-only rewriting: preserve calendar and require explicit year evidence.
            internal static string NormalizeArchiveYears(string message, IReadOnlyCollection<string> models)
            {
                var text = NormalizeText(message);
                var lines = text.Replace("\r", "").Split('\n');
                var active = false;
                for (var i = 0; i < lines.Length; i++)
                {
                    var line = lines[i];
                    var header = IsCatalogVehicleHeader(CleanLine(line), models);
                    if (header) active = true;
                    if (Regex.IsMatch(line, @"خریدار|معاوضه|تعویض|مقایسه")) active = false;
                    lines[i] = RewriteYears(line, models, header, active);
                }
                return string.Join("\n", lines);
            }

            private static string RewriteYears(string line, IReadOnlyCollection<string> models, bool header, bool active)
            {
                return Regex.Replace(line, @"(?<![\p{L}\d/.,-])(?:13\d{2}|14\d{2}|20\d{2}|[34]\d{2}|0\d)(?!\d)(?=$|[ \t\p{P}\p{S}]|روز|برج|ب[ \t]*\d)", match =>
                {
                    var before = line[..match.Index];
                    var after = line[(match.Index + match.Length)..];
                    var prefix = CatalogNormalize(before + match.Value);
                    if (models.Any(model => {
                        var name = CatalogNormalize(model);
                        return name == prefix || name.StartsWith(prefix + " ", StringComparison.Ordinal);
                    })) return match.Value;
                    if (Regex.IsMatch(before, @"(?:تحویل|پلاک|ثبت[ \t]*نام|کارکرد|آمپر|امپر|قیمت|مبلغ|بیعانه|اقساط|تیپ|تا|یا)[ \t.:：]*$") ||
                        Regex.IsMatch(before, @"\d[ \t]*[-–—/][ \t]*$") ||
                        Regex.IsMatch(after, @"^[ \t]*(?:تا\b|یا\b|[-–—][ \t]*\d|[/.,]\d{3,}|کیلومتر|آمپر|امپر|میلیون|میلیارد|تومان|ریال|هزار|دانه|عدد)") ||
                        Regex.IsMatch(before, @"تحویل|ثبت[ \t]*نام|کارکرد|قیمت|بیعانه|اقساط"))
                        return match.Value;
                    var labelled = Regex.IsMatch(before, @"(?:مدل|سال[ \t]+ساخت|سال[ \t]+تولید|تولید)[ \t.:：]*$");
                    var qualifier = Regex.IsMatch(after, @"^[ \t.]*(?:روز|برج|ب[ \t]*\d|/0?[1-9](?!\d)|/1[0-2](?!\d))");
                    var standalone = string.IsNullOrWhiteSpace(before) && qualifier;
                    var plausible = match.Value.Length == 4 || Regex.IsMatch(match.Value, @"^(?:39\d|40\d)$");
                    if (!labelled && !(plausible && (header || (active && standalone)))) return match.Value;
                    if (match.Value.Length == 4 && !match.Value.StartsWith("13") && !match.Value.StartsWith("14")) return match.Value;
                    if (!labelled && !qualifier && !string.IsNullOrWhiteSpace(after) &&
                        !Regex.IsMatch(after, @"^[ \t]+(?:سفید|مشکی|خاکستری|برقی|موجود|تحویل|کارشناسی|تیپ|داخل|پلاک|گارانتی|اس\b|s\b)")) return match.Value;
                    var raw = match.Value;
                    if (raw.Length == 3 && raw.StartsWith("39")) raw = "1" + raw;
                    return NormalizeManufacturingYear(raw) ?? match.Value;
                });
            }

            internal static string NormalizeText(string value)
            {
                if (string.IsNullOrEmpty(value))
                    return string.Empty;

                var builder = new StringBuilder(value.Length);

                foreach (var c in value)
                {
                    if (c >= '۰' && c <= '۹')
                        builder.Append((char)('0' + c - '۰'));
                    else if (c >= '٠' && c <= '٩')
                        builder.Append((char)('0' + c - '٠'));
                    else
                    {
                        builder.Append(c switch
                        {
                            'ي' => 'ی',
                            'ك' => 'ک',
                            '\u200c' => ' ',
                            _ => c
                        });
                    }
                }

                return builder.ToString().ToLowerInvariant();
            }
        
    }
}


