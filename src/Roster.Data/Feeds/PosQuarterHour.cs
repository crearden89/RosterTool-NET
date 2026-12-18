// Port of src/lib/csv/posQuarterHour.ts.
// ─── POS Quarter-Hour statistics (the replacement Quarter-Hour source) ───────
// The "Hourly and Quarterly POS Statistics" export, one row per
// store / date / register type / metric / 15-minute interval:
//
//   StoreID , RegisterType1 , Period , DataGroup , Interval , value
//   G999    , M             , 1/08/2026 , 2. Customer Count , 08:30 - 08:45 , 7
//
// New: the current export names the store by Store_Region instead of StoreID: a legacy store
// number with no region, so the region is chosen when the file is uploaded.
//
// It carries FOUR weeks of real trade, where the file it replaces carried a
// pre-computed weekly allocation curve. This module parses it into one record
// per store/date/block with the MCO and SCO figures side by side;
// PosAllocation turns those into the weekly curve the Till engine reads.
//
// Keeping the raw counts (rather than only the derived curve) is deliberate:
// customers-per-block is a measure the roster tool has never had, and the
// derivation throws it away.

using System.Text.RegularExpressions;
using Roster.Engine.Core;
using static Roster.Data.Feeds.CsvParse;

namespace Roster.Data.Feeds;

public static class PosQhColumns
{
    public const string StoreCode = "StoreID";
    /// <summary>New: the legacy store number, in the region chosen at upload (the file does not say).</summary>
    public const string StoreRegion = "Store_Region";
    public const string RegisterType = "RegisterType1";
    public const string Period = "Period";
    public const string DataGroup = "DataGroup";
    public const string Interval = "Interval";
    public const string Value = "value";

    /// <summary><c>Object.values(POS_QH_COLUMNS)</c>, in order.</summary>
    public static readonly IReadOnlyList<string> All = [StoreCode, RegisterType, Period, DataGroup, Interval, Value];

    /// <summary>The columns besides the store's (StoreID or Store_Region), which every file has.</summary>
    public static readonly IReadOnlyList<string> Measures = [RegisterType, Period, DataGroup, Interval, Value];
}

/// <summary>
/// One store's quarter-hour of measured trade, manned (MCO) and self-checkout (SCO) side by
/// side. <paramref name="BlockTime"/> is "HH:MM:00", the interval's START. D2's refdata
/// builds these from pos_interval_stats with <paramref name="Row"/> 0 and the store id as
/// <paramref name="StoreCode"/>, exactly as the TypeScript does.
/// </summary>
public sealed record PosQuarterHourRow(
    int Row,
    string StoreCode,
    DateOnly Date,
    string BlockTime,
    double McoCustomers,
    double ScoCustomers,
    double McoItems,
    double ScoItems) : IFeedRow;

public static partial class PosQuarterHour
{
    /// <summary>Register types the export distinguishes: manned checkout vs self-checkout.</summary>
    public const string Manned = "M", SelfCheckout = "S";

    [GeneratedRegex(@"^([0-9]{1,2}):([0-9]{2})")]
    private static partial Regex IntervalStart();

    // The interval label is "HH:MM - HH:MM". Only the START matters: the export
    // closes each hour's last quarter at :59 ("08:45 - 08:59"), so the end time is
    // not a reliable 15-minute boundary.
    public static int? IntervalStartMinutes(string raw)
    {
        var m = IntervalStart().Match(raw);
        if (!m.Success) return null;
        var h = Int(m.Groups[1].Value);
        var min = Int(m.Groups[2].Value);
        if (h < 0 || h > 23 || min < 0 || min > 59) return null;
        return h * 60 + min;
    }

    internal static string Hhmm(int min) => $"{min / 60:00}:{min % 60:00}:00";

    // DataGroup values are prefixed and numbered by the reporting tool
    // ("2. Customer Count", "5. Items Scanned"); match on the words, not the number.
    private static bool IsCustomers(string g) => JsText.ContainsAsciiIgnoreCase(g, "customer");
    private static bool IsItems(string g) => JsText.ContainsAsciiIgnoreCase(g, "item");

    // One line of the file: a store, date, register type, measure and quarter-hour.
    private sealed record Reading(
        int Row, string StoreCode, DateOnly Date, int StartMin, string RegisterType, bool Customers, double Value) : IFeedRow;

    private sealed class Block(int row, string storeCode, DateOnly date, string blockTime)
    {
        public double McoCustomers, ScoCustomers, McoItems, ScoItems;

        public PosQuarterHourRow ToRow() =>
            new(row, storeCode, date, blockTime, McoCustomers, ScoCustomers, McoItems, ScoItems);
    }

    public static ValidationResult<PosQuarterHourRow> ValidatePosQuarterHour(string text, IReadOnlySet<string> validStoreCodes) =>
        ValidatePosQuarterHour(text, new FeedStores(validStoreCodes));

    /// <summary>
    /// The POS export. A row's store is its StoreID (G035) or, in the current export, its
    /// Store_Region: a legacy store number in the legacy region chosen at upload
    /// (<see cref="FeedStores.Region"/>), found through the stores' legacy numbers. Rows for stores
    /// not set up here are left out (<see cref="ValidationResult{T}.Skipped"/>).
    /// </summary>
    public static ValidationResult<PosQuarterHourRow> ValidatePosQuarterHour(string text, FeedStores stores)
    {
        var (headers, rows) = ParseCsv(text);
        var errors = new List<RowError>();
        var fileErrors = new List<string>();
        var validStoreCodes = stores.Codes;

        var byStoreId = MissingHeaders(headers, [PosQhColumns.StoreCode]).Count == 0;
        var byLegacy = !byStoreId && MissingHeaders(headers, [PosQhColumns.StoreRegion]).Count == 0;
        var missing = MissingHeaders(headers, PosQhColumns.Measures);
        if (!byStoreId && !byLegacy) missing.Insert(0, $"{PosQhColumns.StoreCode} (or {PosQhColumns.StoreRegion})");
        if (missing.Count > 0)
        {
            fileErrors.Add($"Missing required column(s): {string.Join(", ", missing)}");
            return new ValidationResult<PosQuarterHourRow>(rows.Count, [], errors, fileErrors);
        }
        // Store_Region numbers are stores within a region the file does not name.
        if (byLegacy && stores.Region is null && rows.Any(r => Js.Trim(Cell(r, PosQhColumns.StoreRegion) ?? "").Length is > 0 and < 4))
        {
            fileErrors.Add("This file names its stores by Store_Region, a legacy store number, without their region: choose the legacy region, then check it again.");
            return new ValidationResult<PosQuarterHourRow>(rows.Count, [], errors, fileErrors);
        }
        var skipped = 0;
        // Stores found only by the number in their code (no legacy region set): a file of one
        // region cannot show it is theirs, so their rows wait until the region is set.
        var byCodeOnly = new SortedDictionary<string, (int Number, int? Region)>(StringComparer.Ordinal);

        // Each line is one reading: a store, date, register type, measure and
        // quarter-hour. They are collected first so a reading listed twice can be
        // settled before anything is added up - folded as they came, a repeated
        // line was silently counted twice.
        var readings = new List<Reading>();

        for (var i = 0; i < rows.Count; i++)
        {
            var raw = rows[i];
            var rowNo = i + 1;
            string storeCode;
            string? storeProblem = null;
            if (byStoreId)
            {
                storeCode = StoreIds.FormatStoreId(Js.Trim(Cell(raw, PosQhColumns.StoreCode) ?? ""));
                if (storeCode.Length == 0) storeProblem = "Missing store ID";
                else if (!validStoreCodes.Contains(storeCode)) storeProblem = $"Store ID '{storeCode}' not recognised";
            }
            else
            {
                var cell = Js.Trim(Cell(raw, PosQhColumns.StoreRegion) ?? "");
                storeCode = "";
                if (LegacyStoreNumbers.Legacy(cell) is not var (number, joined))
                    storeProblem = cell.Length == 0 ? "Missing store number" : $"Store_Region '{cell}' is not a store number";
                else
                {
                    var found = stores.Legacy.Find(joined ?? stores.Region, number);
                    if (found is not { } hit)
                    {
                        skipped++;
                        continue;
                    }
                    if (!hit.InRegion)
                    {
                        byCodeOnly[hit.Code] = (number, joined ?? stores.Region);
                        skipped++;
                        continue;
                    }
                    storeCode = hit.Code;
                }
            }
            var bad = false;
            void Flag(string field, string message)
            {
                errors.Add(new RowError(rowNo, storeCode.Length > 0 ? storeCode : null, field, message));
                bad = true;
            }

            if (storeProblem is not null) Flag(byStoreId ? PosQhColumns.StoreCode : PosQhColumns.StoreRegion, storeProblem);

            var iso = ToIsoDate(Cell(raw, PosQhColumns.Period));
            if (iso is null) Flag(PosQhColumns.Period, $"Unparseable date '{Cell(raw, PosQhColumns.Period) ?? ""}'");

            var rawInterval = Cell(raw, PosQhColumns.Interval) ?? "";
            var startMin = IntervalStartMinutes(rawInterval);
            if (startMin is null) Flag(PosQhColumns.Interval, $"Unparseable interval '{rawInterval}'");
            else if (startMin % 15 != 0)
                Flag(PosQhColumns.Interval, $"Interval '{rawInterval}' does not start on a 15-minute boundary");

            var rt = JsText.ToUpper(Js.Trim(Cell(raw, PosQhColumns.RegisterType) ?? ""));
            if (rt != Manned && rt != SelfCheckout)
                Flag(PosQhColumns.RegisterType, $"Unknown register type '{rt}' - expected M or S");

            var group = Cell(raw, PosQhColumns.DataGroup) ?? "";
            var customers = IsCustomers(group);
            var items = IsItems(group);
            if (!customers && !items)
                Flag(PosQhColumns.DataGroup, $"Unknown data group '{group}' - expected Customer Count or Items Scanned");

            // A blank value is a real reading: no trade in that block, not bad data.
            var rawValue = Js.Trim(Cell(raw, PosQhColumns.Value) ?? "");
            var value = rawValue.Length == 0 ? 0 : ParseDecimal(rawValue);
            if (!double.IsFinite(value)) Flag(PosQhColumns.Value, $"Invalid number '{rawValue}'");
            else if (value < 0) Flag(PosQhColumns.Value, $"Negative value not allowed ({Js.NumberToString(value)})");

            if (bad || startMin is null || iso is null) continue;
            readings.Add(new Reading(rowNo, storeCode, Date(iso), startMin.Value, rt, customers, value));
        }

        var dupes = Duplicates.CheckDuplicates(
            readings,
            r => $"{r.StoreCode}|{r.Date.ToIso()}|{r.StartMin}|{r.RegisterType}|{(r.Customers ? "customers" : "items")}",
            r => $"{r.StoreCode} {r.Date.ToIso()} {Hhmm(r.StartMin)[..5]} " +
                 $"(register type {r.RegisterType}, {(r.Customers ? "customer count" : "items scanned")})",
            PosQhColumns.Interval);
        errors.AddRange(dupes.Errors);

        // Fold the long format into one record per store/date/block.
        var byKey = new OrderedDictionary<string, Block>(StringComparer.Ordinal);
        var datesByStore = new OrderedDictionary<string, HashSet<DateOnly>>(StringComparer.Ordinal);
        foreach (var r in dupes.Rows)
        {
            var key = $"{r.StoreCode}|{r.Date.ToIso()}|{r.StartMin}";
            if (!byKey.TryGetValue(key, out var rec))
                byKey[key] = rec = new Block(r.Row, r.StoreCode, r.Date, Hhmm(r.StartMin));
            if (r.Customers)
            {
                if (r.RegisterType == Manned) rec.McoCustomers += r.Value;
                else rec.ScoCustomers += r.Value;
            }
            else
            {
                if (r.RegisterType == Manned) rec.McoItems += r.Value;
                else rec.ScoItems += r.Value;
            }

            if (!datesByStore.TryGetValue(r.StoreCode, out var seen)) datesByStore[r.StoreCode] = seen = [];
            seen.Add(r.Date);
        }

        // The curve is a weekly pattern, so a store needs every weekday represented
        // at least once or that day would have no shape to plan against.
        foreach (var (store, dates) in datesByStore)
        {
            var dows = dates.Select(Period.DowMon0).ToHashSet();
            if (dows.Count < 7)
                fileErrors.Add(
                    $"{store}: only {dows.Count} of the 7 weekdays appear in this file - every weekday needs at least one trading date to build its curve.");
        }

        var notes = byCodeOnly.Select(kv =>
            $"{kv.Key} is legacy store {kv.Value.Number} with no legacy region set, so this file cannot show that region {kv.Value.Region}'s " +
            $"store {kv.Value.Number} is it: its rows were left out. If it is, set {kv.Key}'s legacy region under Store Attributes, then upload again.").ToList();
        if (byKey.Count == 0 && errors.Count == 0 && skipped > 0 && fileErrors.Count == 0)
            fileErrors.Add($"None of the file's {skipped} rows are for a store set up here" +
                           (stores.Region is { } chosen ? $" in region {chosen}" : "") +
                           ": check the region chosen, and the stores' legacy numbers under Store Attributes.");

        return new ValidationResult<PosQuarterHourRow>(
            rows.Count - skipped,
            byKey.Values.Select(b => b.ToRow()).ToList(),
            Duplicates.ByRow(errors),
            fileErrors,
            dupes.Collapsed)
        {
            Skipped = skipped,
            Notes = notes,
        };
    }
}
