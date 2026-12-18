// New: the local SQLite database (Roster:Data:Provider = Sqlite): the setting, the file it
// opens, and what SqliteDatabase.EnsureReadyAsync builds in it.
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Roster.Data.Configurations;
using Roster.Data.Scope;
using Roster.Data.Seed;

namespace Roster.Data.Tests;

public sealed class SqliteDatabaseTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "roster-sqlite-" + Guid.NewGuid().ToString("N"));

    // A folder that does not exist yet: UseRosterSqlite makes it.
    private string DbPath => Path.Combine(_folder, "nested", "roster.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    private static RosterDbContext Open(string path) =>
        new(new DbContextOptionsBuilder<RosterDbContext>().UseRosterSqlite(path).Options,
            AccessContext.System("SQLite database test"), TimeProvider.System);

    [Fact]
    public async Task EnsureReady_makes_the_file_its_tables_and_the_reference_rows_once()
    {
        await using (var db = Open(DbPath))
        {
            Assert.True(await SqliteDatabase.EnsureReadyAsync(db));
            Assert.Equal(ReferenceData.Positions().Count, await db.Positions.CountAsync());
            Assert.Equal(ReferenceData.NonOpSubcategories.Count, await db.NonOpSubcategories.CountAsync());
            Assert.Equal(0, await db.Stores.CountAsync());
        }
        Assert.True(File.Exists(DbPath));

        // A second start finds everything there and changes nothing.
        await using (var db = Open(DbPath))
        {
            Assert.False(await SqliteDatabase.EnsureReadyAsync(db));
            Assert.Equal(ReferenceData.Positions().Count, await db.Positions.CountAsync());
            Assert.Equal(ReferenceData.NonOpSubcategories.Count, await db.NonOpSubcategories.CountAsync());
        }

        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode;";
        Assert.Equal("wal", (string?)await command.ExecuteScalarAsync());
    }

    [Fact]
    public async Task A_file_from_an_older_version_gets_the_new_columns_and_keeps_its_rows()
    {
        await using (var db = Open(DbPath))
        {
            await SqliteDatabase.EnsureReadyAsync(db);
            var group = new Entities.DirectorGroup { Name = "Example Group" };
            db.DirectorGroups.Add(group);
            await db.SaveChangesAsync();
            var region = new Entities.Region { Name = "901 - Example", DirectorGroupId = group.Id };
            db.Regions.Add(region);
            await db.SaveChangesAsync();
            db.Stores.Add(new Entities.Store { Code = "G035", Name = "Example", Slug = "g035", RegionId = region.Id, KioskToken = "k035" });
            await db.SaveChangesAsync();
        }
        // The file as a version before the legacy numbers made it: those columns not there.
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath }.ToString()))
        {
            await connection.OpenAsync();
            await using var drop = connection.CreateCommand();
            drop.CommandText = "ALTER TABLE stores DROP COLUMN legacy_store_number; ALTER TABLE stores DROP COLUMN legacy_region_number;";
            await drop.ExecuteNonQueryAsync();
        }
        SqliteConnection.ClearAllPools();

        await using (var db = Open(DbPath))
        {
            var ready = await SqliteDatabase.PrepareAsync(db);
            Assert.False(ready.Created);
            Assert.Equal(["stores.legacy_region_number", "stores.legacy_store_number"], ready.Added.Order());
            var store = await db.Stores.SingleAsync();
            Assert.Equal(("G035", null, null), (store.Code, store.LegacyStoreNumber, store.LegacyRegionNumber));
            store.LegacyStoreNumber = 77;
            await db.SaveChangesAsync();
        }

        // Again: nothing more to add, and the number saved is still there.
        await using (var db = Open(DbPath))
        {
            Assert.Empty((await SqliteDatabase.PrepareAsync(db)).Added);
            Assert.Empty(await SqliteDatabase.AddMissingAsync(db));
            Assert.Equal(77, (await db.Stores.SingleAsync()).LegacyStoreNumber);
        }
    }

    [Fact]
    public async Task A_file_from_an_older_version_gets_a_table_it_lacks()
    {
        await using (var db = Open(DbPath)) await SqliteDatabase.EnsureReadyAsync(db);
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath }.ToString()))
        {
            await connection.OpenAsync();
            await using var drop = connection.CreateCommand();
            drop.CommandText = "DROP TABLE cron_runs;";
            await drop.ExecuteNonQueryAsync();
        }
        SqliteConnection.ClearAllPools();

        await using (var db = Open(DbPath))
        {
            Assert.Contains("table cron_runs", (await SqliteDatabase.PrepareAsync(db)).Added);
            Assert.Equal(0, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM cron_runs").SingleAsync());
        }
    }

    [Fact]
    public async Task EnsureReady_refuses_a_SQL_Server_database()
    {
        await using var db = new RosterDbContext(
            new DbContextOptionsBuilder<RosterDbContext>().UseRosterSqlServer("Server=nowhere;Database=Roster").Options,
            AccessContext.System("SQLite database test"), TimeProvider.System);
        await Assert.ThrowsAsync<InvalidOperationException>(() => SqliteDatabase.EnsureReadyAsync(db));
    }

    [Theory]
    [InlineData("Sqlite", true)]
    [InlineData("sqlite", true)]
    [InlineData(" SQLite ", true)]
    [InlineData("SqlServer", false)]
    [InlineData("", false)]
    public void The_provider_setting_picks_the_database(string provider, bool sqlite) =>
        Assert.Equal(sqlite, new RosterDataOptions { Provider = provider }.UsesSqlite);

    [Fact]
    public void An_unknown_provider_is_refused_by_name()
    {
        var error = Assert.Throws<InvalidOperationException>(() => new RosterDataOptions { Provider = "Postgres" }.UsesSqlite);
        Assert.Contains("Postgres", error.Message);
    }

    [Fact]
    public void The_default_file_is_in_the_users_local_application_data()
    {
        var expected = Path.GetFullPath(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roster", "roster.db"));
        Assert.Equal(expected, new RosterDataOptions { Provider = "Sqlite" }.ResolvedSqlitePath());
        Assert.Equal(Path.GetFullPath(DbPath), new RosterDataOptions { Provider = "Sqlite", SqlitePath = DbPath }.ResolvedSqlitePath());
    }

    [Fact]
    public async Task AddRosterData_with_Provider_Sqlite_opens_the_configured_file_without_a_connection_string()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Roster:Data:Provider"] = "Sqlite",
            ["Roster:Data:SqlitePath"] = DbPath,
        }).Build();
        await using var services = new ServiceCollection().AddLogging().AddRosterData(configuration).BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<IRosterDbContextFactory>().CreateSystem("SQLite database test");

        Assert.Equal(DatabaseProvider.Sqlite, db.Provider);
        Assert.True(await SqliteDatabase.EnsureReadyAsync(db));
        Assert.True(File.Exists(DbPath));
    }
}
