// New: "Update from SPi" - SpiUpdater against the roster database (in-memory SQLite) through the
// real import, with a stand-in for the SPi views. What a first update imports, that a second one
// with nothing new imports nothing, that only new and changed days go in, how legacy numbers and
// a number two regions share are handled, and which days of actuals are read. Every store, number
// and figure here is invented.

using Roster.Data.Entities;
using Roster.Data.Feeds;
using Roster.Data.Scope;
using Roster.Data.Tests.Support;
using Roster.Engine.Core;

namespace Roster.Data.Tests.Feeds;

public sealed class SpiUpdateTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 3, 18); // a Wednesday
    private static readonly DateOnly Current = Period.CurrentPeriodStart(Today);
    private static readonly DateOnly Previous = Period.AddPeriods(Current, -1);
    private static readonly DateOnly Planning = Period.AddPeriods(Current, 1);
    private static readonly DateOnly Next = Period.AddPeriods(Current, 2);

    private readonly Clock _clock = new(new DateTimeOffset(2026, 3, 18, 1, 0, 0, TimeSpan.Zero)); // noon in Sydney
    private readonly TestDatabase _db;
    private readonly StandInSpi _spi = new();
    private readonly SpiUpdater _updater;
    private readonly Guid _regionId;

    public SpiUpdateTests()
    {
        _db = new TestDatabase(_clock);
        using (var sys = _db.System())
        {
            var group = new DirectorGroup { Name = "Example Group" };
            sys.DirectorGroups.Add(group);
            sys.SaveChanges();
            var region = new Region { Name = "901 - Example Region", DirectorGroupId = group.Id };
            sys.Regions.Add(region);
            sys.SaveChanges();
            _regionId = region.Id;
        }
        AddStore("G035");
        AddStore("G036");
        var contexts = new TestContexts(_db, AccessContext.System("SPi update tests"));
        _updater = new SpiUpdater(_spi, UploadIngest.WithCsvFeeds(new EfFeedStore(contexts), _clock), contexts, _clock);
    }

    public void Dispose() => _db.Dispose();

    private void AddStore(string code, int? legacy = null, int? legacyRegion = null)
    {
        using var sys = _db.System();
        sys.Stores.Add(new Store
        {
            Code = code, Name = $"Example {code}", Slug = code.ToLowerInvariant(), RegionId = _regionId, KioskToken = $"kiosk-{code}",
            LegacyStoreNumber = legacy, LegacyRegionNumber = legacyRegion,
        });
        sys.SaveChanges();
    }

    private Guid StoreId(string code)
    {
        using var sys = _db.System();
        return sys.Stores.Single(s => s.Code == code).Id;
    }

    private static IEnumerable<DateOnly> Days(DateOnly from, DateOnly to)
    {
        for (var d = from; d <= to; d = d.AddDays(1)) yield return d;
    }

    // A benchmark view row (the layout's columns, then the region), and one of actuals.
    private static object?[] Bench(int store, DateOnly date, float sales = 20000f, int region = 1) =>
        [store, date.ToDateTime(TimeOnly.MinValue), true, sales, 5000, 1800, 21.5f, 9.5f, 3.25f, 6f, 11.75d, 48.5f, 57, false, true, true, region];

    private static object?[] Actual(int store, DateOnly date, double kronos = 110.5, int region = 1) =>
        [store, date.ToDateTime(TimeOnly.MinValue), 21000.25f, 4800, 1750, kronos, 22f, 9.5f, 3.25f, 6f, 12d, 47.75f, true, false, true, region];

    private void Fortnight(int store, DateOnly start, int days = 14, float sales = 20000f, int region = 1) =>
        _spi.Benchmark.AddRange(Days(start, start.AddDays(days - 1)).Select(d => Bench(store, d, sales, region)));

    private void ActualsUpToYesterday(int store, DateOnly from) =>
        _spi.Actuals.AddRange(Days(from, Today.AddDays(-1)).Select(d => Actual(store, d)));

    private void UsualSpi()
    {
        foreach (var store in new[] { 35, 36 })
        {
            Fortnight(store, Previous);
            Fortnight(store, Current);
            Fortnight(store, Planning);
            Fortnight(store, Next, days: 6); // SPi has only part of the fortnight after planning yet
            ActualsUpToYesterday(store, Previous);
        }
    }

    private int Count<T>(Func<RosterDbContext, IQueryable<T>> set)
    {
        using var db = _db.System();
        return set(db).Count();
    }

    [Fact]
    public async Task A_first_update_imports_the_whole_fortnights_and_the_actuals_spi_has()
    {
        UsualSpi();

        var result = await _updater.UpdateAsync(null);

        Assert.Equal(5, result.Steps.Count);
        foreach (var (step, start) in result.Steps.Take(3).Zip([Previous, Current, Planning]))
        {
            Assert.Equal((FeedTypes.Benchmark, start, start.AddDays(13), SpiUpdateOutcome.Imported), (step.Type, step.From, step.To, step.Outcome));
            Assert.Equal((28, 0), (step.New, step.Changed));
            Assert.Equal("Imported 28 row(s): 28 new.", step.Message);
        }
        var next = result.Steps[3];
        Assert.Equal((Next, SpiUpdateOutcome.Incomplete), (next.From, next.Outcome));
        Assert.StartsWith("Not imported yet:", next.Message);
        var actuals = result.Steps[4];
        var days = Today.DayNumber - Previous.DayNumber;
        Assert.Equal((FeedTypes.Actuals, Previous, Today.AddDays(-1), SpiUpdateOutcome.Imported), (actuals.Type, actuals.From, actuals.To, actuals.Outcome));
        Assert.Equal(2 * days, actuals.New);
        Assert.Empty(result.Notes);
        Assert.Equal(84, Count(db => db.BenchmarkDays));
        Assert.Equal(2 * days, Count(db => db.ActualsDays));
        Assert.Equal(4, Count(db => db.UploadBatches));
        using var check = _db.System();
        var day = check.ActualsDays.Single(a => a.StoreId == StoreId("G035") && a.Date == Previous);
        Assert.Equal((110.5, 100.5), (day.UkgActualHours, day.ActualHours100));
    }

    [Fact]
    public async Task A_second_update_with_nothing_new_imports_nothing()
    {
        UsualSpi();
        await _updater.UpdateAsync(null);

        var result = await _updater.UpdateAsync(null);

        Assert.Equal(
            [SpiUpdateOutcome.UpToDate, SpiUpdateOutcome.UpToDate, SpiUpdateOutcome.UpToDate, SpiUpdateOutcome.Incomplete, SpiUpdateOutcome.UpToDate],
            result.Steps.Select(s => s.Outcome));
        Assert.Equal("Up to date.", result.Steps[0].Message);
        Assert.Equal(4, Count(db => db.UploadBatches)); // no new upload in the history
    }

    [Fact]
    public async Task Only_new_and_changed_actuals_days_go_in()
    {
        UsualSpi();
        await _updater.UpdateAsync(null);
        // A day later: a new day for both stores, and one earlier day corrected in SPi.
        _clock.Now = _clock.Now.AddDays(1);
        _spi.Actuals.Add(Actual(35, Today));
        _spi.Actuals.Add(Actual(36, Today));
        var corrected = _spi.Actuals.FindIndex(r => (int)r[0]! == 35 && (DateTime)r[1]! == Previous.AddDays(3).ToDateTime(TimeOnly.MinValue));
        _spi.Actuals[corrected] = Actual(35, Previous.AddDays(3), kronos: 99.25);

        var result = await _updater.UpdateAsync(null);

        var actuals = result.Steps.Single(s => s.Type == FeedTypes.Actuals);
        Assert.Equal((SpiUpdateOutcome.Imported, 2, 1), (actuals.Outcome, actuals.New, actuals.Changed));
        Assert.Equal("Imported 3 row(s): 2 new, 1 changed.", actuals.Message);
        using var check = _db.System();
        Assert.Equal(3, check.UploadBatches.Where(b => b.Type == FeedTypes.Actuals).OrderBy(b => b.UploadedAt).Last().AcceptedRows);
        Assert.Equal(99.25, check.ActualsDays.Single(a => a.StoreId == StoreId("G035") && a.Date == Previous.AddDays(3)).UkgActualHours);
    }

    [Fact]
    public async Task A_changed_benchmark_day_brings_in_its_whole_fortnight()
    {
        UsualSpi();
        await _updater.UpdateAsync(null);
        var changed = _spi.Benchmark.FindIndex(r => (int)r[0]! == 36 && (DateTime)r[1]! == Planning.AddDays(5).ToDateTime(TimeOnly.MinValue));
        _spi.Benchmark[changed] = Bench(36, Planning.AddDays(5), sales: 23456.5f);

        var result = await _updater.UpdateAsync(null);

        var planning = result.Steps.Single(s => s.Type == FeedTypes.Benchmark && s.From == Planning);
        Assert.Equal((SpiUpdateOutcome.Imported, 0, 1), (planning.Outcome, planning.New, planning.Changed));
        Assert.Equal("Imported 28 row(s): 1 changed.", planning.Message);
        Assert.All(result.Steps.Where(s => s.Type == FeedTypes.Benchmark && s.From != Planning && s.From != Next),
            s => Assert.Equal(SpiUpdateOutcome.UpToDate, s.Outcome));
        using var check = _db.System();
        Assert.Equal(23456.5, check.BenchmarkDays.Single(b => b.StoreId == StoreId("G036") && b.Date == Planning.AddDays(5)).SalesForecast);
    }

    [Fact]
    public async Task A_stores_legacy_number_is_read_for_it()
    {
        AddStore("G512", legacy: 77); // AHEAD G512 is legacy store 77
        Fortnight(77, Previous, sales: 17777f);
        Fortnight(512, Previous, sales: 15120f); // legacy store 512 is another store, not ours

        var result = await _updater.UpdateAsync(null);

        Assert.Equal(SpiUpdateOutcome.Imported, result.Steps[0].Outcome);
        using var check = _db.System();
        var days = check.BenchmarkDays.Where(b => b.StoreId == StoreId("G512")).ToList();
        Assert.Equal(14, days.Count);
        Assert.All(days, d => Assert.Equal(17777, d.SalesForecast));
        Assert.Contains(result.Notes, n => n.StartsWith("SPi had no rows for G035, G036."));
    }

    [Fact]
    public async Task A_legacy_number_two_regions_share_is_named_and_its_rows_refused()
    {
        Fortnight(35, Previous, sales: 20000f, region: 1);
        Fortnight(35, Previous, sales: 31000f, region: 2); // another region's store 35
        Fortnight(36, Previous);

        var result = await _updater.UpdateAsync(null);

        var step = result.Steps[0];
        Assert.Equal((SpiUpdateOutcome.Imported, 14), (step.Outcome, step.New));
        Assert.Equal(28, step.Refused.Count);
        Assert.All(step.Refused, e => Assert.Equal("G035", e.StoreCode));
        Assert.Equal("Imported 14 row(s): 14 new. Refused 28 row(s) for G035.", step.Message);
        Assert.Contains(result.Notes, n => n.StartsWith("G035: legacy store 35 came back from regions 1 and 2"));
        Assert.Equal(0, Count(db => db.BenchmarkDays.Where(b => b.StoreId == StoreId("G035"))));
    }

    [Fact]
    public async Task A_legacy_region_settles_a_number_two_regions_share()
    {
        using (var sys = _db.System())
        {
            var store = sys.Stores.Single(s => s.Code == "G035");
            store.LegacyStoreNumber = 35;
            store.LegacyRegionNumber = 2;
            sys.SaveChanges();
        }
        Fortnight(35, Previous, sales: 20000f, region: 1);
        Fortnight(35, Previous, sales: 31000f, region: 2);

        var result = await _updater.UpdateAsync(null);

        Assert.Equal((SpiUpdateOutcome.Imported, 14), (result.Steps[0].Outcome, result.Steps[0].New));
        Assert.Empty(result.Steps[0].Refused);
        using var check = _db.System();
        Assert.All(check.BenchmarkDays.Where(b => b.StoreId == StoreId("G035")), d => Assert.Equal(31000, d.SalesForecast));
    }

    [Fact]
    public async Task Region_and_store_joined_in_spi_find_the_store()
    {
        AddStore("G512", legacy: 141, legacyRegion: 501);
        Fortnight(501141, Previous, sales: 14141f, region: 501); // the view writes region and store joined
        Fortnight(502141, Previous, sales: 99999f, region: 502); // another region's store 141

        var result = await _updater.UpdateAsync(null);

        Assert.Equal((SpiUpdateOutcome.Imported, 14), (result.Steps[0].Outcome, result.Steps[0].New));
        using var check = _db.System();
        Assert.All(check.BenchmarkDays.Where(b => b.StoreId == StoreId("G512")), d => Assert.Equal(14141, d.SalesForecast));
        Assert.Equal(14, check.BenchmarkDays.Count(b => b.StoreId == StoreId("G512")));
    }

    [Fact]
    public async Task Actuals_are_read_from_the_day_after_the_stalest_stores_last()
    {
        using (var sys = _db.System())
        {
            var g035 = sys.Stores.Single(s => s.Code == "G035").Id;
            var g036 = sys.Stores.Single(s => s.Code == "G036").Id;
            sys.ActualsDays.Add(new ActualsDay { StoreId = g035, Date = Today.AddDays(-1) });
            sys.ActualsDays.Add(new ActualsDay { StoreId = g036, Date = Previous.AddDays(-10) });
            sys.SaveChanges();
        }

        await _updater.UpdateAsync(null);

        Assert.Contains((FeedTypes.Actuals, Previous.AddDays(-9), Today.AddDays(-1)), _spi.Reads);
    }

    [Fact]
    public async Task With_recent_actuals_stored_the_last_fortnight_is_still_checked()
    {
        using (var sys = _db.System())
        {
            foreach (var store in sys.Stores.ToList())
                sys.ActualsDays.Add(new ActualsDay { StoreId = store.Id, Date = Today.AddDays(-1) });
            sys.SaveChanges();
        }

        await _updater.UpdateAsync(null);

        Assert.Contains((FeedTypes.Actuals, Previous, Today.AddDays(-1)), _spi.Reads);
    }

    [Fact]
    public async Task When_spi_has_nothing_the_update_says_so()
    {
        var result = await _updater.UpdateAsync(null);

        Assert.All(result.Steps, s => Assert.Equal(SpiUpdateOutcome.NotInSpi, s.Outcome));
        Assert.Empty(result.Notes);
        Assert.Equal(0, Count(db => db.UploadBatches));
    }

    [Fact]
    public async Task A_read_that_fails_is_reported_and_the_rest_still_runs()
    {
        UsualSpi();
        _spi.FailBenchmark = new InvalidOperationException("Login failed for user 'EXAMPLE\\someone'.");

        var result = await _updater.UpdateAsync(null);

        Assert.All(result.Steps.Take(4), s =>
        {
            Assert.Equal(SpiUpdateOutcome.Failed, s.Outcome);
            Assert.Equal("Could not read from SPi: Login failed for user 'EXAMPLE\\someone'.", s.Message);
        });
        Assert.Equal(SpiUpdateOutcome.Imported, result.Steps[4].Outcome);
    }

    [Fact]
    public async Task With_no_stores_there_is_nothing_to_read()
    {
        using (var sys = _db.System())
        {
            sys.Stores.RemoveRange(sys.Stores);
            sys.SaveChanges();
        }

        var result = await _updater.UpdateAsync(null);

        Assert.Empty(result.Steps);
        Assert.StartsWith("There are no stores to read", Assert.Single(result.Notes));
        Assert.Empty(_spi.Reads);
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>The views, as rows of the layout's columns then the region, read as SpiReader reads them.</summary>
    private sealed class StandInSpi : ISpiReader
    {
        public List<object?[]> Benchmark { get; } = [];
        public List<object?[]> Actuals { get; } = [];
        public List<(string Type, DateOnly From, DateOnly To)> Reads { get; } = [];
        public Exception? FailBenchmark { get; set; }

        public bool IsConfigured(string type) => type is FeedTypes.Benchmark or FeedTypes.Actuals;

        public Task<SpiExtract> ReadAsync(string type, DateOnly from, DateOnly to, SpiStoreMap stores, CancellationToken ct = default)
        {
            Reads.Add((type, from, to));
            if (type == FeedTypes.Benchmark && FailBenchmark is not null) throw FailBenchmark;
            var lines = new List<string[]>();
            var regions = new Dictionary<string, SortedSet<int>>();
            foreach (var row in type == FeedTypes.Benchmark ? Benchmark : Actuals)
            {
                var date = DateOnly.FromDateTime((DateTime)row[1]!);
                var (store, joined) = SpiQuery.SplitLegacy((int)row[0]!);
                var region = joined ?? (int)row[^1]!;
                if (date < from || date > to || stores.CodeFor(region, store) is not { } code) continue;
                var cells = row[..^1].Select(SpiQuery.Cell).ToArray();
                cells[0] = code;
                lines.Add(cells);
                if (!regions.TryGetValue(code, out var seen)) regions[code] = seen = [];
                seen.Add(region);
            }
            return Task.FromResult(new SpiExtract(type, from, to, lines)
            {
                SharedStores = [.. regions.Where(kv => kv.Value.Count > 1)
                    .Select(kv => new SpiSharedStore(kv.Key, stores.LegacyNumberOf(kv.Key) ?? 0, [.. kv.Value]))],
            });
        }
    }
}
