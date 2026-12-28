using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace CarShow.BackgroundServices;

/// <summary>
/// Body paint is a property of the archived advertisement, not part of a price-reference identity.
/// Never use colors found in another vehicle's block or inside the cabin/seat description.
/// </summary>
internal static class ReferenceColorResolver
{
    private const string ColorPattern =
        @"سفید\s+صدفی|نوک\s+مدادی|نقره\s*ای|قهوه\s*ای|سرمه\s*ای|سفید|مشکی|سیاه|طوسی|خاکستری|بادمجانی|بادمجونی|قرمز|زرشکی|آبی|سبز|زرد|طلایی|کرم|نارنجی|بنفش|صدفی|دلفینی";

    private static readonly Regex ColorToken = new(
        @"(?<![\p{L}\p{N}])(?<color>" + ColorPattern + @")(?![\p{L}\p{N}])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ExplicitBody = new(
        @"(?:^|\s)(?:رنگ\s*(?:بدنه|خودرو|ماشین)?|بدنه)\s*[:：\-]?\s*(?<color>" + ColorPattern + @")(?![\p{L}\p{N}])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // A qualified body label can appear after a cabin description on the same line.
    private static readonly Regex QualifiedBody = new(
        @"(?:^|\s)(?:رنگ\s*(?:بدنه|خودرو|ماشین)|بدنه)\s*[:：\-]?\s*(?<color>" + ColorPattern + @")(?![\p{L}\p{N}])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex InteriorPaint = new(
        @"(?<![\p{L}\p{N}])(?:رنگ\s*)?(?:داخل|داخلی|کابین|صندلی(?:\s*ها)?|روکش|داشبورد|تودوزی|سقف)\s*(?:رنگ\s*)?[:：\-]?\s*(?:" + ColorPattern + @")(?![\p{L}\p{N}])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex Interior = new(
        @"(?<![\p{L}\p{N}])(?:رنگ\s*)?(?:داخل|داخلی|کابین|صندلی|صندلیها|صندلی‌ها|روکش|داشبورد|تودوزی|سقف(?=\s*(?:رنگ\s*)?[:：\-]?\s*(?:" + ColorPattern + @")(?![\p{L}\p{N}])))\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal sealed record ColorResult(string Color, string Source, string[] AvailableColors);

    internal static string StripIdentityColor(string identity)
    {
        if (string.IsNullOrWhiteSpace(identity)) return identity;
        var normalized = InteriorPaint.Replace(Normalize(identity), " ");
        normalized = ColorToken.Replace(normalized, " ");
        normalized = Regex.Replace(normalized, @"(?<!\S)(?:رنگ|بدنه)(?!\S)", " ");
        return Regex.Replace(normalized, @"\s+", " ").Trim();
    }

    private static string Normalize(string value) =>
        value.Replace('ي', 'ی').Replace('ك', 'ک').Replace('‌', ' ')
            .ToLowerInvariant();

    private static string NormalizeColor(string raw)
    {
        var normalized = Regex.Replace(Normalize(raw), @"\s+", " ").Trim();
        return normalized switch
        {
            "سیاه" => "مشکی",
            "بادمجونی" => "بادمجانی",
            "نقره ای" => "نقره‌ای",
            "قهوه ای" => "قهوه‌ای",
            "سرمه ای" => "سرمه‌ای",
            "نوک مدادی" => "نوک‌مدادی",
            "سفید صدفی" => "سفید صدفی",
            _ => normalized
        };
    }

    internal static ColorResult ResolveEvidence(string? blocks)
    {
        if (string.IsNullOrWhiteSpace(blocks)) return Default();
        var colors = new HashSet<string>(StringComparer.Ordinal);
        foreach (var block in blocks.Split('\u001f'))
        {
            var lines = block.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
            for (var index = 0; index < lines.Length; index++)
            {
                var line = Normalize(lines[index]).Trim();
                if (line.Length == 0) continue;

                // Body labels are authoritative even after the interior marker.
                var qualified = QualifiedBody.Matches(line);
                if (qualified.Count > 0)
                {
                    foreach (Match match in qualified)
                        colors.Add(NormalizeColor(match.Groups["color"].Value));
                    continue;
                }

                // Only the part preceding an interior/roof description can
                // contain implicit body paint; interior-only lines default to white.
                var interior = Interior.Match(line);
                var body = interior.Success ? line[..interior.Index].Trim() : line;
                if (body.Length == 0) continue;
                body = Regex.Replace(body, @"(?:بدون|بی)\s*رنگ(?!\p{L})", "").Trim();

                var explicitMatch = ExplicitBody.Match(body);
                if (explicitMatch.Success)
                {
                    colors.Add(NormalizeColor(explicitMatch.Groups["color"].Value));
                    continue;
                }

                if (index == 0 || Regex.IsMatch(body, @"^(?:رنگ\s*[:：\-]?\s*)?(?:" + ColorPattern + @")\s*$"))
                {
                    foreach (Match match in ColorToken.Matches(body))
                        colors.Add(NormalizeColor(match.Groups["color"].Value));
                }
            }
        }
        return FromColors(colors);
    }

    internal static ColorResult Combine(IEnumerable<ColorResult> inputs)
    {
        var explicitColors = inputs.Where(x => x.Source != "DefaultWhite")
            .SelectMany(x => x.AvailableColors);
        return FromColors(explicitColors);
    }

    private static ColorResult Default() => new("سفید", "DefaultWhite", new[] { "سفید" });

    private static ColorResult FromColors(IEnumerable<string> colors)
    {
        var distinct = colors.Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        return distinct.Length switch
        {
            0 => Default(),
            1 => new(distinct[0], "ArchiveEvidence", distinct),
            _ => new("چند رنگ", "MultipleColors", distinct)
        };
    }
}

