// New: the list of stores' legacy numbers, a spreadsheet saved as CSV. The stores here have
// AHEAD numbers (always "G" and a number); SPi reports by the legacy ones, which are mostly the
// same. A legacy number is a store within a region: written apart (region 501, store 141) or
// joined (501141, the last three digits being the store). The list says, for any store, which
// legacy store number and region it is.

using System.Globalization;
using System.Text.RegularExpressions;
using Roster.Engine.Core;

namespace Roster.Data.Feeds;

/// <summary>One line of the list: a store here (its code) and its legacy number and region.</summary>
public sealed record LegacyNumberLine(int Line, string StoreCode, int LegacyStoreNumber, int? LegacyRegionNumber);

/// <param name="Lines">The usable lines, one per store.</param>
/// <param name="Problems">Lines that were left out, and why.</param>
/// <param name="Error">Why the whole list could not be read (no usable columns), else null.</param>
public sealed record LegacyNumberList(IReadOnlyList<LegacyNumberLine> Lines, IReadOnlyList<string> Problems, string? Error = null);

public static partial class LegacyStoreNumbers
{
    // Column names, compared without case, spaces or punctuation ("Legacy Store No." is legacystoreno).
    private static readonly string[] AheadHeaders =
        ["aheadstore", "aheadstoreno", "aheadstorenumber", "aheadno", "aheadnumber", "ahead", "aheadid", "plant", "plantno"];
    private static readonly string[] StoreHeaders = ["storeid", "storecode", "store", "storeno", "storenumber", "code"];
    private static readonly string[] LegacyHeaders =
        ["legacystoreno", "legacystore", "legacystorenumber", "legacyno", "legacynumber", "legacy", "legacyid", "oldstoreno", "oldstore", "oldstorenumber"];
    private static readonly string[] RegionHeaders =
        ["legacyregionno", "legacyregion", "legacyregionnumber", "regionno", "region", "regionnumber"];

    /// <summary>The columns the list needs, as the page explains them.</summary>
    public const string Columns =
        "StoreID (the AHEAD store, e.g. G035) and LegacyStoreNo (the legacy store, e.g. 141, or with its region joined on, e.g. 501141), " +
        "with LegacyRegionNo (e.g. 501) where the legacy number is the store alone";

    public static LegacyNumberList Parse(string text)
    {
        var (headers, rows) = CsvParse.ParseCsv(text ?? "");
        // The AHEAD column: one that says so, else the one whose values are G-numbers, else "Store".
        var ahead = Find(headers, AheadHeaders) ?? GNumbers(headers, rows) ?? Find(headers, StoreHeaders);
        // The legacy column: one that says so; with the AHEAD column found apart, a plain "Store No" too.
        var legacy = Find(headers, LegacyHeaders, ahead) ?? (ahead is null ? null : Find(headers, StoreHeaders, ahead));
        var region = Find(headers, RegionHeaders, ahead, legacy);
        if (ahead is null || legacy is null)
            return new LegacyNumberList([], [], $"The list needs these columns: {Columns}.");

        var problems = new List<string>();
        var lines = new List<LegacyNumberLine>();
        for (var i = 0; i < rows.Count; i++)
        {
            var line = i + 2; // the header is line 1
            var storeCell = CsvParse.Cell(rows[i], ahead) ?? "";
            var legacyCell = CsvParse.Cell(rows[i], legacy) ?? "";
            var regionCell = region is null ? "" : CsvParse.Cell(rows[i], region) ?? "";
            if (storeCell.Length == 0 && legacyCell.Length == 0) continue; // a blank line
            var code = StoreIds.FormatStoreId(storeCell);
            if (code.Length == 0)
            {
                problems.Add($"Line {line}: no store.");
                continue;
            }
            if (Legacy(legacyCell) is not var (store, joinedRegion))
            {
                problems.Add($"Line {line}: {code}'s legacy store number '{legacyCell}' is not a store number (e.g. 141, or 501141 with its region).");
                continue;
            }
            int? regionNumber = joinedRegion;
            if (regionCell.Length > 0)
            {
                if (WholeNumber(regionCell) is not { } given)
                {
                    problems.Add($"Line {line}: {code}'s legacy region '{regionCell}' is not a whole number above 0.");
                    continue;
                }
                if (joinedRegion is { } joined && joined != given)
                {
                    problems.Add($"Line {line}: {code}'s legacy number '{legacyCell}' is in region {joined}, but its region column says {given}.");
                    continue;
                }
                regionNumber = given;
            }
            lines.Add(new LegacyNumberLine(line, code, store, regionNumber));
        }

        // A store listed twice: the same numbers are one line; different numbers are a question
        // only the list can answer, so neither is used.
        var kept = new List<LegacyNumberLine>();
        foreach (var group in lines.GroupBy(l => l.StoreCode, StringComparer.Ordinal))
        {
            var distinct = group.DistinctBy(l => (l.LegacyStoreNumber, l.LegacyRegionNumber)).ToList();
            if (distinct.Count == 1) kept.Add(group.First());
            else problems.Add($"{group.Key} is listed with different legacy numbers (lines {string.Join(", ", group.Select(l => l.Line))}), so none is used.");
        }
        return new LegacyNumberList([.. kept.OrderBy(l => l.Line)], problems);
    }

    /// <summary>
    /// A legacy store number as a list writes it: the store alone ("141", "141.0"), its region
    /// joined on ("501141"), or region and store apart in one cell ("501-141", "501/141").
    /// </summary>
    public static (int Store, int? Region)? Legacy(string cell)
    {
        var apart = Apart().Match(cell.Trim());
        if (apart.Success)
        {
            var region = int.Parse(apart.Groups[1].Value, CultureInfo.InvariantCulture);
            var store = int.Parse(apart.Groups[2].Value, CultureInfo.InvariantCulture);
            return region > 0 && store is > 0 and < 1000 ? (store, region) : null;
        }
        if (WholeNumber(cell) is not { } number) return null;
        var (s, r) = SpiQuery.SplitLegacy(number);
        return s > 0 ? (s, r) : null;
    }

    [GeneratedRegex(@"^(\d{1,6})\s*[-/_ ]\s*(\d{1,3})$")]
    private static partial Regex Apart();

    [GeneratedRegex(@"^\s*G\d+\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex GNumber();

    private static string? Find(IReadOnlyList<string> headers, string[] names, params string?[] except)
    {
        foreach (var name in names)
            foreach (var header in headers)
                if (Normalise(header) == name && !except.Contains(header)) return header;
        return null;
    }

    // The column whose filled cells are (nearly) all "G" and a number: AHEAD numbers always are.
    private static string? GNumbers(IReadOnlyList<string> headers, IReadOnlyList<CsvRow> rows)
    {
        foreach (var header in headers)
        {
            var cells = rows.Select(r => CsvParse.Cell(r, header) ?? "").Where(c => c.Length > 0).ToList();
            if (cells.Count > 0 && cells.Count(c => GNumber().IsMatch(c)) >= 0.8 * cells.Count) return header;
        }
        return null;
    }

    private static string Normalise(string header) =>
        new([.. header.Where(char.IsAsciiLetterOrDigit).Select(char.ToLowerInvariant)]);

    // "141", "0141" or "141.0" (as a spreadsheet may write a number); nothing else.
    private static int? WholeNumber(string cell) =>
        decimal.TryParse(cell.Trim(), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite,
            CultureInfo.InvariantCulture, out var d) && d == decimal.Truncate(d) && d is > 0 and <= int.MaxValue
            ? (int)d
            : null;
}
