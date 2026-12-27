using System.Text.RegularExpressions;

namespace CarShow.BackgroundServices;

/// <summary>Reference-only lookup for reviewed Iran-market variants. Never alters price identity.</summary>
internal static class ReferenceTransmissionResolver
{
    internal static (string Transmission, string Source) Resolve(string model, string trim, int year,
        int automaticCount, int manualCount, int unresolvedEvidenceCount)
    {
        if (unresolvedEvidenceCount > 0 || (automaticCount > 0 && manualCount > 0))
            return ("Unknown", "Conflict");
        if (automaticCount > 0) return ("Automatic", "ArchiveEvidence");
        if (manualCount > 0) return ("Manual", "ArchiveEvidence");

        var identity = Normalize(model + " " + trim);
        // Only reviewed local market model/trim/year combinations. Generic Corolla, Cerato,
        // Vitara, and unrecognized model codes deliberately remain unknown.
        if (year is >= 2021 and <= 2024 &&
            Regex.IsMatch(identity, @"^(?:جک تی ?8 kmc t8|جک کی ام سی kmc t8|(?:جک )?کی ام سی t8|kmc t8|جک t8)(?: |$)"))
            return ("Manual", "ModelSpecification");

        if (year is >= 2025 and <= 2026 &&
            Regex.IsMatch(identity, @"^(?:(?:فونیکس )?fx (?:برقی|ev)|مزدا (?:ای زد )?ez ?60)(?: |$)"))
            return ("SingleSpeed", "ModelSpecification");

        // All listed transmission choices in these specific local variants are automatic;
        // the detailed mechanism (CVT, DCT, AT) is intentionally not guessed.
        if (year is >= 2024 and <= 2026 && Regex.IsMatch(identity,
            @"^(?:(?:فونیکس )?اریزو ?8|(?:فونیکس )?تیگو ?7 پرو ?مکس|فونیکس fx|(?:جک |کی ام سی |kmc |جی سون )j7|(?:جک |کی ام سی |kmc )sr3|لوکانو l8|هایما (?:s7 پرو|اس ?7 پرو|s8|8s|اس ?8)|چانگان (?:cs ?55|uni ?t)|(?:بهمن موتور |بهمن )g9|دیگینیتی پرایم|دیگنیتی پرایم|فیدلیتی پرستیژ)(?: |$)"))
            return ("Automatic", "ModelSpecification");
        if (year is >= 2021 and <= 2026 && Regex.IsMatch(identity, @"^فیدلیتی (?:نیو )?پرایم(?: |$)"))
            return ("Automatic", "ModelSpecification");
        if (year is >= 2017 and <= 2018 && Regex.IsMatch(identity, @"^(?:رنو )?(?:تالیسمان|تلیسمان) e3(?: |$)"))
            return ("Automatic", "ModelSpecification");
        if (year == 2025 && Regex.IsMatch(identity, @"^(?:هیوندای )?(?:النترا|الانترا) (?:فول کرمان|ktl)(?: |$)") &&
            !Regex.IsMatch(identity, @"(?:^| )هرمس(?: |$)"))
            return ("Automatic", "ModelSpecification");
        if (year == 2026 && (identity == "تیسان" || Regex.IsMatch(identity, @"^(?:تیگارد )?تیسان s05(?: |$)")))
            return ("Automatic", "ModelSpecification");
        if (year is >= 2025 and <= 2026 && Regex.IsMatch(identity, @"^(?:تویوتا )?کرولا الیت(?: |$)"))
            return ("Automatic", "ModelSpecification");
        if (year == 2026 && Regex.IsMatch(identity, @"^(?:تویوتا )?(?:رافور|rav4) (?:فلکشیب|فلگشیپ|لاکچری)(?: |$)"))
            return ("Automatic", "ModelSpecification");
        if (year == 2025 && Regex.IsMatch(identity,
            @"^(?:(?:هیوندای )?سوناتا هرمس|(?:میتسوبیشی )?اکلیپس (?:کراس|داخل)|(?:تویوتا )?کرولا کراس فیس جدید نامی|(?:تویوتا )?وایلندر|(?:کمیاب )?تویوتا ونزا)(?: |$)"))
            return ("Automatic", "ModelSpecification");
        if (year is >= 2024 and <= 2025 &&
            Regex.IsMatch(identity, @"^(?:تویوتا )?لوین (?:ساتیار|معین|هیبرید)(?: |$)"))
            return ("Automatic", "ModelSpecification");
        return ("Unknown", "Unknown");
    }

    // Consolidation only transfers gearbox evidence, never price or sample counts.
    internal static (string Transmission, string Source) Combine(IEnumerable<ArchiveComparisonResult> rows)
    {
        var items = rows.ToArray();
        if (items.Any(x => x.TransmissionSource == "Conflict")) return ("Unknown", "Conflict");
        var known = items.Where(x => x.Transmission != "Unknown").ToArray();
        if (known.Select(x => x.Transmission).Distinct().Count() > 1) return ("Unknown", "Conflict");
        if (known.Length == 0) return ("Unknown", "Unknown");
        return (known[0].Transmission,
            known.Any(x => x.TransmissionSource == "ArchiveEvidence") ? "ArchiveEvidence" : "ModelSpecification");
    }

    private static string Normalize(string value)
    {
        value = value.ToLowerInvariant().Replace('آ', 'ا').Replace('ي', 'ی').Replace('ك', 'ک').Replace('\u200c', ' ');
        value = new string(value.Select(c => c >= '۰' && c <= '۹' ? (char)('0' + c - '۰') :
            c >= '٠' && c <= '٩' ? (char)('0' + c - '٠') : c).ToArray());
        return Regex.Replace(value, @"[^\p{L}\p{Nd}]+", " ").Trim();
    }
}
