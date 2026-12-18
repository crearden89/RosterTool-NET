// New: one press of "Update from SPi". It reads both feeds for the days that can have changed,
// compares SPi's rows with the stored ones, and imports only what is new or different, through
// the same checks and import a file goes through (IUploadIngest). Nothing is written to SPi.

using Microsoft.EntityFrameworkCore;
using Roster.Data.Entities;
using Roster.Engine.Core;

namespace Roster.Data.Feeds;

public enum SpiUpdateOutcome
{
    /// <summary>SPi's rows are the ones already stored.</summary>
    UpToDate,
    /// <summary>New or changed rows were imported.</summary>
    Imported,
    /// <summary>SPi has no rows for these days yet.</summary>
    NotInSpi,
    /// <summary>SPi has some of a benchmark fortnight, not all 14 days yet: nothing imported.</summary>
    Incomplete,
    /// <summary>The read or the import failed; the message says why.</summary>
    Failed,
}

/// <summary>One part of an update: a benchmark fortnight, or the actuals days.</summary>
public sealed record SpiUpdateStep(string Type, DateOnly From, DateOnly To, SpiUpdateOutcome Outcome, string Message)
{
    /// <summary>Store-days SPi has that were not stored.</summary>
    public int New { get; init; }

    /// <summary>Store-days whose figures SPi now has differently.</summary>
    public int Changed { get; init; }

    /// <summary>Rows the checks refused (they are not imported).</summary>
    public IReadOnlyList<RowError> Refused { get; init; } = [];
}

/// <param name="Notes">Things the person may need to put right: stores that cannot be read, or got no rows.</param>
public sealed record SpiUpdateResult(IReadOnlyList<SpiUpdateStep> Steps, IReadOnlyList<string> Notes);

/// <summary>Brings the stored Benchmark and Actuals up to date with SPi.</summary>
public interface ISpiUpdater
{
    /// <summary>True when SPi is set up for Benchmark, Actuals or both.</summary>
    bool IsConfigured { get; }

    /// <summary>
    /// Benchmark: last fortnight, this one, the planning one and the one after; a fortnight is
    /// imported whole when any of its rows is new or changed, and only once SPi has all 14 days.
    /// Actuals: from the day after the stalest store's latest stored day (or the start of last
    /// fortnight, whichever is earlier, to catch late corrections) to yesterday, importing only
    /// new or changed days.
    /// </summary>
    Task<SpiUpdateResult> UpdateAsync(Guid? uploadedBy, CancellationToken ct = default);
}

internal sealed class SpiUpdater(ISpiReader reader, IUploadIngest ingest, IRosterDbContextFactory contexts, TimeProvider clock) : ISpiUpdater
{
    private const string Reason = "SPi update: compares SPi's rows with the stored ones";

    /// <summary>The most days of actuals one update reads (a year).</summary>
    public const int MaxActualsDays = 366;

    public bool IsConfigured => reader.IsConfigured(FeedTypes.Benchmark) || reader.IsConfigured(FeedTypes.Actuals);

    private sealed record Run(SpiStoreMap Map, IReadOnlyDictionary<string, Guid> Ids, IReadOnlySet<string> Codes, Guid? UploadedBy)
    {
        public HashSet<string> Seen { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, SpiSharedStore> Shared { get; } = new(StringComparer.Ordinal);
        public bool AnyRows { get; set; }

        public void Saw(SpiExtract extract)
        {
            Seen.UnionWith(extract.Stores);
            AnyRows |= extract.Rows > 0;
            foreach (var s in extract.SharedStores) Shared[s.Code] = s;
        }
    }

    public async Task<SpiUpdateResult> UpdateAsync(Guid? uploadedBy, CancellationToken ct = default)
    {
        var today = Dates.TodayAu(clock.GetUtcNow());
        Dictionary<string, Guid> ids;
        SpiStoreMap map;
        await using (var db = contexts.CreateSystem(Reason))
        {
            var stores = await db.Stores.AsNoTracking()
                .Select(s => new { s.Id, s.Code, s.LegacyStoreNumber, s.LegacyRegionNumber })
                .ToListAsync(ct);
            ids = stores.ToDictionary(s => s.Code, s => s.Id, StringComparer.Ordinal);
            map = SpiStoreMap.Build(stores.Select(s => new SpiStore(s.Code, s.LegacyStoreNumber, s.LegacyRegionNumber)));
        }
        var notes = new List<string>(map.Problems);
        if (map.StoreNumbers.Count == 0)
            return new SpiUpdateResult([], [.. notes, "There are no stores to read: add your stores under Store Attributes first."]);

        var run = new Run(map, ids, ids.Keys.ToHashSet(StringComparer.Ordinal), uploadedBy);
        var steps = new List<SpiUpdateStep>();
        if (reader.IsConfigured(FeedTypes.Benchmark))
        {
            var current = Period.CurrentPeriodStart(today);
            for (var k = -1; k <= 2; k++)
            {
                var start = Period.AddPeriods(current, k);
                steps.Add(await BenchmarkAsync(start, Period.PeriodEndFrom(start), run, ct));
            }
        }
        if (reader.IsConfigured(FeedTypes.Actuals))
            steps.Add(await ActualsAsync(today, run, ct));

        foreach (var s in run.Shared.Values.OrderBy(s => s.Code, StringComparer.Ordinal))
            notes.Add($"{s.Code}: legacy store {s.LegacyStoreNumber} came back from regions {string.Join(" and ", s.Regions)}, " +
                      "so its rows were refused. Set its legacy region under Store Attributes.");
        var unseen = map.Stores.Where(c => !run.Seen.Contains(c)).Order(StringComparer.Ordinal).ToList();
        if (run.AnyRows && unseen.Count > 0)
            notes.Add($"SPi had no rows for {string.Join(", ", unseen)}. If a store's legacy number is not the number in its code, " +
                      "set it under Store Attributes.");
        return new SpiUpdateResult(steps, notes);
    }

    private async Task<SpiUpdateStep> BenchmarkAsync(DateOnly from, DateOnly to, Run run, CancellationToken ct)
    {
        var type = FeedTypes.Benchmark;
        try
        {
            var extract = await reader.ReadAsync(type, from, to, run.Map, ct);
            run.Saw(extract);
            if (extract.Rows == 0) return new SpiUpdateStep(type, from, to, SpiUpdateOutcome.NotInSpi, "Not in SPi yet.");

            var check = Benchmark.ValidateBenchmark(extract.Csv, run.Codes);
            if (check.FileErrors.Count > 0)
                return new SpiUpdateStep(type, from, to, SpiUpdateOutcome.Incomplete, $"Not imported yet: {string.Join(" ", check.FileErrors)}");

            Dictionary<(Guid, DateOnly), BenchmarkDay> stored;
            await using (var db = contexts.CreateSystem(Reason))
                stored = await db.BenchmarkDays.AsNoTracking()
                    .Where(b => b.Date >= from && b.Date <= to)
                    .ToDictionaryAsync(b => (b.StoreId, b.Date), ct);
            int fresh = 0, changed = 0;
            foreach (var r in check.ValidRows)
            {
                if (!stored.TryGetValue((run.Ids[r.StoreCode], r.Date), out var day)) fresh++;
                else if (!Same(r, day)) changed++;
            }
            if (fresh + changed == 0)
                return new SpiUpdateStep(type, from, to, SpiUpdateOutcome.UpToDate, WithRefused("Up to date.", check.Errors)) { Refused = check.Errors };

            // The fortnight goes in whole, as a benchmark file does (its checks want all 14 days).
            var commit = await ingest.CommitUploadAsync(type, extract.Csv, extract.FileName, run.UploadedBy, acceptPartial: true, new UploadOptions(), ct);
            return Imported(type, from, to, commit, fresh, changed, check.Errors);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return Failed(type, from, to, e);
        }
    }

    private async Task<SpiUpdateStep> ActualsAsync(DateOnly today, Run run, CancellationToken ct)
    {
        var type = FeedTypes.Actuals;
        var to = today.AddDays(-1);
        var lastFortnight = Period.AddPeriods(Period.CurrentPeriodStart(today), -1);
        // From the day after the stalest store's latest stored day, so a store that fell behind
        // catches up too (a store with none yet starts from last fortnight).
        var readIds = run.Map.Stores.Select(c => run.Ids[c]).ToList();
        List<DateOnly> latestByStore;
        await using (var db = contexts.CreateSystem(Reason))
            latestByStore = await db.ActualsDays.AsNoTracking()
                .Where(a => readIds.Contains(a.StoreId))
                .GroupBy(a => a.StoreId)
                .Select(g => g.Max(a => a.Date))
                .ToListAsync(ct);
        var from = latestByStore.Count > 0 && latestByStore.Min().AddDays(1) < lastFortnight ? latestByStore.Min().AddDays(1) : lastFortnight;
        if (to.DayNumber - from.DayNumber + 1 > MaxActualsDays) from = to.AddDays(1 - MaxActualsDays);
        try
        {
            var extract = await reader.ReadAsync(type, from, to, run.Map, ct);
            run.Saw(extract);
            if (extract.Rows == 0) return new SpiUpdateStep(type, from, to, SpiUpdateOutcome.NotInSpi, "SPi has no actuals for these days yet.");

            var check = Actuals.ValidateActuals(extract.Csv, run.Codes);
            if (check.FileErrors.Count > 0)
                return new SpiUpdateStep(type, from, to, SpiUpdateOutcome.Failed, $"Not imported: {string.Join(" ", check.FileErrors)}");

            Dictionary<(Guid, DateOnly), ActualsDay> stored;
            await using (var db = contexts.CreateSystem(Reason))
                stored = await db.ActualsDays.AsNoTracking()
                    .Where(a => a.Date >= from && a.Date <= to)
                    .ToDictionaryAsync(a => (a.StoreId, a.Date), ct);
            var rows = new List<int>();
            int fresh = 0, changed = 0;
            foreach (var r in check.ValidRows)
            {
                if (!stored.TryGetValue((run.Ids[r.StoreCode], r.Date), out var day)) fresh++;
                else if (!Same(r, day)) changed++;
                else continue;
                rows.Add(r.Row);
            }
            if (rows.Count == 0)
                return new SpiUpdateStep(type, from, to, SpiUpdateOutcome.UpToDate, WithRefused("Up to date.", check.Errors)) { Refused = check.Errors };

            // Actuals have no fortnight rule, so only the new and changed days go in.
            var only = extract.Keep(rows);
            var commit = await ingest.CommitUploadAsync(type, only.Csv, only.FileName, run.UploadedBy, acceptPartial: true, new UploadOptions(), ct);
            return Imported(type, from, to, commit, fresh, changed, check.Errors);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return Failed(type, from, to, e);
        }
    }

    private static SpiUpdateStep Imported(string type, DateOnly from, DateOnly to, IngestCommit commit, int fresh, int changed, IReadOnlyList<RowError> refused)
    {
        if (!commit.Committed)
        {
            var why = commit.FileErrors.Concat(commit.Errors.Select(e => e.Message)).FirstOrDefault() ?? "the import was refused";
            return new SpiUpdateStep(type, from, to, SpiUpdateOutcome.Failed, $"Not imported: {why}") { Refused = refused };
        }
        var parts = new List<string>();
        if (fresh > 0) parts.Add($"{fresh} new");
        if (changed > 0) parts.Add($"{changed} changed");
        var message = $"Imported {commit.AcceptedRows} row(s): {string.Join(", ", parts)}.";
        return new SpiUpdateStep(type, from, to, SpiUpdateOutcome.Imported, WithRefused(message, refused))
        {
            New = fresh, Changed = changed, Refused = refused,
        };
    }

    private static SpiUpdateStep Failed(string type, DateOnly from, DateOnly to, Exception e) =>
        new(type, from, to, SpiUpdateOutcome.Failed, e is SpiException ? e.Message : $"Could not read from SPi: {e.Message}");

    // The rows the checks refused, by store; the page lists why (Refused).
    private static string WithRefused(string message, IReadOnlyList<RowError> refused)
    {
        if (refused.Count == 0) return message;
        var stores = refused.Select(e => e.StoreCode ?? "?").Distinct().Order(StringComparer.Ordinal).ToList();
        var named = stores.Count <= 5 ? string.Join(", ", stores) : $"{string.Join(", ", stores.Take(5))} and {stores.Count - 5} more";
        return $"{message} Refused {refused.Count} row(s) for {named}.";
    }

    // ─── Is SPi's row the stored one? Every field the import writes is compared. ───────

    private static bool Same(BenchmarkRow r, BenchmarkDay d) =>
        r.IsSco == d.IsSco && Near(r.SalesForecast, d.SalesForecast) && Near(r.Items, d.Items) &&
        Near(r.CustomerCount, d.CustomerCount) && Near(r.LrHours100, d.LrHours100) &&
        Near(r.CleaningHours100, d.CleaningHours100) && Near(r.SpecialsHours100, d.SpecialsHours100) &&
        Near(r.ResetHours100, d.ResetHours100) && Near(r.AdminHours100, d.AdminHours100) &&
        Near(r.CheckoutHours100, d.CheckoutHours100) && Near(r.EmployeeCount, d.EmployeeCount) &&
        r.IsMhs == d.IsMhs && r.HasEsl == d.HasEsl && r.HasBaler == d.HasBaler;

    private static bool Same(ActualsRow r, ActualsDay d) =>
        Near(r.ActualSales, d.ActualSales) && Near(r.ActualItems, d.ActualItems) &&
        Near(r.ActualCustomers, d.ActualCustomers) && Near(r.ActualHours100, d.ActualHours100) &&
        Near(r.UkgActualHours, d.UkgActualHours) &&
        Near(Category(r, "LoadRunning_Hours"), d.LrHours) && Near(Category(r, "Cleaning_Hours"), d.CleaningHours) &&
        Near(Category(r, "Specials_Hours"), d.SpecialsHours) && Near(Category(r, "LoadReset_Hours"), d.ResetHours) &&
        Near(Category(r, "AdminMgmt_Hours"), d.AdminHours) && Near(Category(r, "Checkout_Hours"), d.CheckoutHours) &&
        r.IsMhs == d.IsMhs && r.HasEsl == d.HasEsl && r.HasBaler == d.HasBaler;

    private static double? Category(ActualsRow r, string column) => r.CategoryHours.TryGetValue(column, out var v) ? v : null;

    private static bool Near(double? a, double? b) =>
        a is null || b is null ? a is null && b is null : Math.Abs(a.Value - b.Value) <= 1e-9 * Math.Max(1, Math.Abs(a.Value));
}
