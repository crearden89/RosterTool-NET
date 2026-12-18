// New: reading Benchmark and Actuals from SPi on the Uploads page. Which legacy store numbers
// are asked for, what is refused before anything is read, how a failed read is reported, that
// the rows read import exactly as a file's do, and "Update from SPi". The reader is a stand-in;
// every store and figure is invented.

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Roster.Data;
using Roster.Data.Entities;
using Roster.Data.Feeds;
using Roster.Data.Scope;
using Roster.Web.Features.Admin.Uploads;

namespace Roster.Web.Tests.AdminPages;

public sealed class UploadsSpiTests : IDisposable
{
    private static readonly Guid GroupId = Guid.Parse("d2000000-0000-4000-8000-000000000001");
    private static readonly Guid RegionId = Guid.Parse("e2000000-0000-4000-8000-000000000001");
    private static readonly Guid AdminId = Guid.Parse("a2000000-0000-4000-8000-000000000001");
    private static readonly DateOnly Monday = new(2026, 3, 2);

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly ServiceProvider _root;
    private readonly AsyncServiceScope _scope;
    private readonly StandInSpi _spi = new();

    public UploadsSpiTests()
    {
        _connection.Open();
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();
        services.AddScoped<ISpiReader>(_ => _spi); // before the data layer's own (TryAdd) reader
        services.AddRosterData(b => b.UseSqlite(_connection), configuration);
        new UploadsModule().Register(services, configuration);
        _root = services.BuildServiceProvider();
        _scope = _root.CreateAsyncScope();
        using (var db = Contexts.CreateSystem("test setup"))
        {
            db.Database.EnsureCreated();
            db.DirectorGroups.Add(new DirectorGroup { Id = GroupId, Name = "Group One" });
            db.Regions.Add(new Region { Id = RegionId, Name = "501 - Test Region", DirectorGroupId = GroupId });
            db.AppUsers.Add(new AppUser { Id = AdminId, Username = "admin@example.com", Tier = Tier.SuperUser }); // who uploaded
            db.SaveChanges();
        }
        SignIn(Tier.SuperUser);
    }

    public void Dispose()
    {
        _scope.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _root.Dispose();
        _connection.Dispose();
    }

    private IServiceProvider Services => _scope.ServiceProvider;
    private IRosterDbContextFactory Contexts => Services.GetRequiredService<IRosterDbContextFactory>();
    private IUploadsService Uploads => Services.GetRequiredService<IUploadsService>();

    private void SignIn(Tier tier, Guid? storeId = null) =>
        Services.GetRequiredService<AccessContextAccessor>().Current = AccessContext.ForUser(tier == Tier.SuperUser
            ? new ScopedUser(AdminId, "admin@example.com", tier, null, null, null, null)
            : new ScopedUser(Guid.NewGuid(), "store@example.com", tier, storeId, RegionId, null, GroupId));

    private Guid[] AddStores(params string[] codes)
    {
        using var db = Contexts.CreateSystem("test setup");
        var ids = new List<Guid>();
        foreach (var code in codes)
        {
            var store = new Store { Id = Guid.NewGuid(), Code = code, Name = $"Store {code}", Slug = code.ToLowerInvariant(), RegionId = RegionId, State = "NSW" };
            db.Stores.Add(store);
            ids.Add(store.Id);
        }
        db.SaveChanges();
        return [.. ids];
    }

    private void SetLegacyNumber(string code, int legacy)
    {
        using var db = Contexts.CreateSystem("test setup");
        db.Stores.Single(s => s.Code == code).LegacyStoreNumber = legacy;
        db.SaveChanges();
    }

    // An actuals line as the reader writes it: the store's code here, then the view's values.
    private static string[] ActualsLine(string code, DateOnly date, string kronos = "112.5") =>
        [code, date.ToString("yyyy-MM-dd"), "22100.25", "4980", "1790", kronos, "22", "9.5", "3.25", "6", "12", "47.75", "1", "0", "1"];

    [Fact]
    public async Task Every_store_is_read_by_its_legacy_number()
    {
        AddStores("G035", "G512", "TEST1");
        SetLegacyNumber("G512", 77); // AHEAD G512 is legacy store 77
        _spi.Lines.Add(ActualsLine("G035", Monday));

        var read = await Uploads.ReadFromSpiAsync("actuals", Monday, Monday.AddDays(6));

        Assert.Null(read.Error);
        var call = Assert.Single(_spi.Calls);
        Assert.Equal(("actuals", Monday, Monday.AddDays(6)), (call.Type, call.From, call.To));
        Assert.Equal([35, 77], call.Stores);
        Assert.Equal(2, read.Stores);
        Assert.Contains("TEST1", Assert.Single(read.Problems)); // no number in its code, none set
        Assert.Equal(1, read.Rows);
        Assert.StartsWith(SpiQuery.Header(SpiLayouts.Actuals) + "\r\nG035,2026-03-02,", read.Csv);
        Assert.Equal("SPi actuals 2026-03-02 to 2026-03-08", read.FileName);
    }

    [Fact]
    public async Task Only_a_super_user_may_read_from_spi()
    {
        var stores = AddStores("G035");
        SignIn(Tier.Store, stores[0]);

        var read = await Uploads.ReadFromSpiAsync("actuals", Monday, Monday);

        Assert.Equal("Not authorised", read.Error);
        Assert.Empty(_spi.Calls);
    }

    [Fact]
    public async Task A_type_spi_is_not_set_up_for_is_refused()
    {
        AddStores("G035");
        _spi.Configured = false;

        Assert.False(Uploads.SpiAvailable("benchmark"));
        Assert.Equal("SPi is not set up for Benchmark.", (await Uploads.ReadFromSpiAsync("benchmark", Monday, Monday.AddDays(13))).Error);
        Assert.Empty(_spi.Calls);
    }

    [Fact]
    public async Task Spi_only_supplies_benchmark_and_actuals()
    {
        Assert.True(Uploads.SpiAvailable("benchmark"));
        Assert.True(Uploads.SpiAvailable("actuals"));
        Assert.False(Uploads.SpiAvailable("contacts"));
        Assert.NotNull((await Uploads.ReadFromSpiAsync("contacts", Monday, Monday)).Error);
    }

    [Theory]
    [InlineData("actuals", 0, -1, "The 'To' date is before the 'From' date.")]
    [InlineData("actuals", 0, 366, "Read at most 366 days at a time.")]
    [InlineData("benchmark", 0, 6, "A benchmark covers one fortnight: read 14 days, as a benchmark file carries.")]
    [InlineData("benchmark", 0, 14, "A benchmark covers one fortnight: read 14 days, as a benchmark file carries.")]
    public async Task Dates_that_cannot_be_read_are_refused_first(string type, int fromDays, int toDays, string error)
    {
        AddStores("G035");

        var read = await Uploads.ReadFromSpiAsync(type, Monday.AddDays(fromDays), Monday.AddDays(toDays));

        Assert.Equal(error, read.Error);
        Assert.Empty(_spi.Calls);
    }

    [Fact]
    public async Task With_no_stores_there_is_nothing_to_read()
    {
        var read = await Uploads.ReadFromSpiAsync("actuals", Monday, Monday);

        Assert.StartsWith("There are no stores to read", read.Error);
        Assert.Empty(_spi.Calls);
    }

    [Fact]
    public async Task A_failed_read_says_why()
    {
        AddStores("G035");
        _spi.Throws = new InvalidOperationException("Login failed for user 'EXAMPLE\\someone'.");
        Assert.Equal("Could not read from SPi: Login failed for user 'EXAMPLE\\someone'.",
            (await Uploads.ReadFromSpiAsync("actuals", Monday, Monday)).Error);

        _spi.Throws = new SpiException("'Spi.vw;' is not a view name.");
        Assert.Equal("'Spi.vw;' is not a view name.", (await Uploads.ReadFromSpiAsync("actuals", Monday, Monday)).Error);
    }

    [Fact]
    public async Task The_rows_read_are_checked_and_imported_as_a_file_is()
    {
        var stores = AddStores("G035");
        _spi.Lines.Add(ActualsLine("G035", Monday));
        _spi.Lines.Add(["G035", "2026-03-03", "21000", "4700", "1700", "110", "21", "9", "3", "6", "12", "46", "", "", ""]);
        var read = await Uploads.ReadFromSpiAsync("actuals", Monday, Monday.AddDays(1));

        var check = await Uploads.SendAsync("actuals", "validate", false, null, read.Csv!, read.FileName!);
        Assert.Null(check.Error);
        Assert.Equal((2, 2, 0), (check.TotalRows, check.ValidCount, check.Errors.Count));
        Assert.False(check.Committed);

        var import = await Uploads.SendAsync("actuals", "commit", false, null, read.Csv!, read.FileName!);
        Assert.Null(import.Error);
        Assert.True(import.Committed);
        Assert.Equal(2, import.AcceptedRows);

        await using var db = Contexts.CreateSystem("test read");
        var days = await db.ActualsDays.AsNoTracking().Where(a => a.StoreId == stores[0]).OrderBy(a => a.Date).ToListAsync();
        Assert.Equal([Monday, Monday.AddDays(1)], days.Select(d => d.Date));
        Assert.Equal(112.5, days[0].UkgActualHours);
        Assert.Equal(100.5, days[0].ActualHours100, 9);
        Assert.True(days[0].HasBaler);
        Assert.Null(days[1].HasBaler);
        var batch = await db.UploadBatches.AsNoTracking().SingleAsync();
        Assert.Equal(("actuals", "SPi actuals 2026-03-02 to 2026-03-03", 2), (batch.Type, batch.Filename, batch.AcceptedRows));
    }

    [Fact]
    public async Task Update_from_spi_runs_as_the_signed_in_super_user()
    {
        AddStores("G035");
        _spi.Lines.Add(ActualsLine("G035", DateOnly.FromDateTime(DateTime.Today).AddDays(-2)));

        Assert.True(Uploads.SpiUpdateAvailable);
        var update = await Uploads.UpdateFromSpiAsync();

        Assert.Null(update.Error);
        Assert.Contains(update.Steps, s => s.Type == "actuals" && s.Outcome == SpiUpdateOutcome.Imported);
        await using var db = Contexts.CreateSystem("test read");
        var batch = await db.UploadBatches.AsNoTracking().SingleAsync(b => b.Type == "actuals");
        Assert.Equal(AdminId, batch.UploadedBy);
    }

    [Fact]
    public async Task Only_a_super_user_may_update_from_spi_and_only_when_it_is_set_up()
    {
        var stores = AddStores("G035");
        SignIn(Tier.Store, stores[0]);
        Assert.Equal("Not authorised", (await Uploads.UpdateFromSpiAsync()).Error);

        SignIn(Tier.SuperUser);
        _spi.Configured = false;
        Assert.False(Uploads.SpiUpdateAvailable);
        Assert.Equal("SPi is not set up: see the README.", (await Uploads.UpdateFromSpiAsync()).Error);
        Assert.Empty(_spi.Calls);
    }

    private sealed class StandInSpi : ISpiReader
    {
        public bool Configured { get; set; } = true;
        public List<string[]> Lines { get; } = [];
        public Exception? Throws { get; set; }
        public List<(string Type, DateOnly From, DateOnly To, int[] Stores)> Calls { get; } = [];

        public bool IsConfigured(string type) => Configured && type is "benchmark" or "actuals";

        public Task<SpiExtract> ReadAsync(string type, DateOnly from, DateOnly to, SpiStoreMap stores, CancellationToken ct = default)
        {
            Calls.Add((type, from, to, [.. stores.StoreNumbers]));
            if (Throws is not null) throw Throws;
            var lines = type == "actuals"
                ? Lines.Where(l => DateOnly.ParseExact(l[1], "yyyy-MM-dd") is var d && d >= from && d <= to).ToList()
                : [];
            return Task.FromResult(new SpiExtract(type, from, to, lines));
        }
    }
}
