// New: the list of stores' legacy numbers, a spreadsheet saved as CSV. The stores here have
// AHEAD numbers; SPi reports by the legacy ones, which are mostly the same. The list says, for
// any store, which legacy store number (and, where two regions share one, which region) it is.

using System.Globalization;
using Roster.Engine.Core;

namespace Roster.Data.Feeds;

/// <summary>One line of the list: a store here (its code) and its legacy number and region.</summary>
public sealed record LegacyNumberLine(int Line, string StoreCode, int LegacyStoreNumber, int? LegacyRegionNumber);

/// <param name="Lines">The usable lines, one per store.</param>
/// <param name="Problems">Lines that were left out, and why.</param>
/// <param name="Error">Why the whole list could not be read (no usable columns), else null.</param>
public sealed record LegacyNumberList(IReadOnlyList<LegacyNumberLine> Lines, IReadOnlyList<string> Problems, string? Error = null);

public static class LegacyStoreNumbers
{
    // Column names, compared without case, spaces or punctuation ("Legacy Store No." is legacystoreno),
    // in order of preference: a column that says AHEAD beats a plain "Store".
    private static readonly string[] StoreHeaders =
        ["aheadstore", "aheadstoreno", "aheadstorenumber", "aheadno", "aheadnumber", "ahead", "storeid", "storecode", "store", "storeno", "storenumber", "code", "plant"];
    private static readonly string[] LegacyHeaders =
        ["legacystoreno", "legacystore", "legacystorenumber", "legacyno", "legacynumber", "legacy", "oldstoreno", "oldstore", "oldstorenumber"];
    private static readonly string[] RegionHeaders =
        ["legacyregionno", "legacyregion", "legacyregionnumber", "regionno", "region", "regionnumber"];

    /// <summary>The columns the list needs, as the page explains them.</summary>
    public const string Columns =
        "StoreID (the store's number here, e.g. G035 or 35) and LegacyStoreNo, with LegacyRegionNo optional";

    public static LegacyNumberList Parse(string text)
    {
        var (headers, rows) = CsvParse.ParseCsv(text ?? "");
        var store = Find(headers, StoreHeaders);
        var legacy = Find(headers, LegacyHeaders);
        var region = Find(headers, RegionHeaders);
        if (store is null || legacy is null)
            return new LegacyNumberList([], [], $"The list needs these columns: {Columns}.");

        var problems = new List<string>();
        var lines = new List<LegacyNumberLine>();
        for (var i = 0; i < rows.Count; i++)
        {
            var line = i + 2; // the header is line 1
            var storeCell = CsvParse.Cell(rows[i], store) ?? "";
            var legacyCell = CsvParse.Cell(rows[i], legacy) ?? "";
            var regionCell = region is null ? "" : CsvParse.Cell(rows[i], region) ?? "";
            if (storeCell.Length == 0 && legacyCell.Length == 0) continue; // a blank line
            var code = StoreIds.FormatStoreId(storeCell);
            if (code.Length == 0)
            {
                problems.Add($"Line {line}: no store.");
                continue;
            }
            if (WholeNumber(legacyCell) is not { } legacyNumber)
            {
                problems.Add($"Line {line}: {code}'s legacy store number '{legacyCell}' is not a whole number above 0.");
                continue;
            }
            int? regionNumber = null;
            if (regionCell.Length > 0)
            {
                regionNumber = WholeNumber(regionCell);
                if (regionNumber is null)
                {
                    problems.Add($"Line {line}: {code}'s legacy region '{regionCell}' is not a whole number above 0.");
                    continue;
                }
            }
            lines.Add(new LegacyNumberLine(line, code, legacyNumber, regionNumber));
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

    private static string? Find(IReadOnlyList<string> headers, string[] names)
    {
        foreach (var name in names)
            foreach (var header in headers)
                if (Normalise(header) == name) return header;
        return null;
    }

    private static string Normalise(string header) =>
        new([.. header.Where(char.IsAsciiLetterOrDigit).Select(char.ToLowerInvariant)]);

    // "35", "035" or "35.0" (as a spreadsheet may write a number); nothing else.
    private static int? WholeNumber(string cell) =>
        decimal.TryParse(cell.Trim(), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite,
            CultureInfo.InvariantCulture, out var d) && d == decimal.Truncate(d) && d is > 0 and <= int.MaxValue
            ? (int)d
            : null;
}
