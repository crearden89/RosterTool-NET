// New: the SPi reader against SQL Server. Stand-in views with the column types the real
// ones have (int, date, real, float, bit) and invented rows: the date range, the store list
// (in batches past SQL Server's parameter limit), the optional regions, and a missing view.

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Roster.Data.Feeds;
using Roster.Data.Tests.Infrastructure;
using Roster.Engine.Core;

namespace Roster.Data.Tests.Feeds;

[Trait("Category", "SqlServer")]
public sealed class SpiReaderSqlServerTests(SqlServerDatabaseFixture db) : IClassFixture<SqlServerDatabaseFixture>, IAsyncLifetime
{
    private static readonly DateOnly Start = new(2026, 3, 2);
    private static readonly DateOnly End = new(2026, 3, 15);

    public async Task InitializeAsync()
    {
        if (!db.IsAvailable) return;
        await ExecuteAsync(
            "IF SCHEMA_ID('Spi') IS NULL EXEC('CREATE SCHEMA Spi')",
            "DROP VIEW IF EXISTS Spi.vwBenchmark",
            "DROP VIEW IF EXISTS Spi.vwActuals",
            "DROP TABLE IF EXISTS Spi.BenchmarkSource",
            "DROP TABLE IF EXISTS Spi.ActualsSource",
            """
            CREATE TABLE Spi.BenchmarkSource (
                RegionNo int, StoreNo int, [Date] date, Retail_Sales real, Customer_Count int, Total_Items int,
                Employeecount int, Has_Sco bit, Has_Esl bit, Is_Mhs bit, Has_Baler bit, AdminMgmt_Hours float,
                LoadRunning_Hours real, LoadReset_Hours real, Specials_Hours real, Cleaning_Hours real, Checkout_Hours real,
                Notes nvarchar(40))
            """,
            "CREATE VIEW Spi.vwBenchmark AS SELECT * FROM Spi.BenchmarkSource",
            """
            CREATE TABLE Spi.ActualsSource (
                Region int, Store int, Period date, Retail_Sales real, Customer_Count int, Total_Items int,
                Kronos_Actual_Hours float, LoadRunning_Hours real, Cleaning_Hours real, Specials_Hours real,
                LoadReset_Hours real, AdminMgmt_Hours float, Checkout_Hours real, Baler bit, Has_Esl bit, Is_Mhs bit, IPLH float)
            """,
            "CREATE VIEW Spi.vwActuals AS SELECT * FROM Spi.ActualsSource",
            // The same rows with region and store joined in the store column (501141 style).
            "DROP VIEW IF EXISTS Spi.vwBenchmarkJoined",
            "CREATE VIEW Spi.vwBenchmarkJoined AS SELECT RegionNo, RegionNo * 1000 + StoreNo AS StoreNo, [Date], Retail_Sales, Customer_Count, Total_Items, Employeecount, Has_Sco, Has_Esl, Is_Mhs, Has_Baler, AdminMgmt_Hours, LoadRunning_Hours, LoadReset_Hours, Specials_Hours, Cleaning_Hours, Checkout_Hours FROM Spi.BenchmarkSource",
            // Region 1's stores 35, 36 and 40 for the fortnight and the day after it; region 2
            // also has a store 35, with other figures.
            """
            WITH days AS (SELECT CAST('2026-03-02' AS date) AS d UNION ALL SELECT DATEADD(day, 1, d) FROM days WHERE d < '2026-03-16')
            INSERT Spi.BenchmarkSource
            SELECT r.RegionNo, s.StoreNo, days.d, CAST(20000.5 + s.StoreNo + r.RegionNo * 1000 AS real), 1800, 5000,
                   CASE WHEN days.d = '2026-03-03' THEN NULL ELSE 57 END, 1, 0, 0, 1, 11.75,
                   CAST(21.5 AS real), CAST(6 AS real), CAST(3.25 AS real), CAST(9.5 AS real), CAST(48.5 AS real), N'extra, ignored'
            FROM days
            CROSS JOIN (VALUES (1), (2)) r(RegionNo)
            CROSS JOIN (VALUES (35), (36), (40)) s(StoreNo)
            WHERE r.RegionNo = 1 OR s.StoreNo = 35
            """,
            """
            INSERT Spi.ActualsSource VALUES
                (1, 35, '2026-03-02', 22100.25, 1790, 4980, 112.5, 22, 9.5, 3.25, 6, 12, 47.75, 1, 0, 1, 44.3),
                (1, 35, '2026-03-03', 21000, 1700, 4700, 110, 21, 9, 3, 6, 12, 46, 1, 0, 1, 42.7),
                (1, 36, '2026-03-02', 18000, 1500, 4100, 98.25, 19, 8, 3, 5, 11, 40, NULL, NULL, NULL, 41.7)
            """);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task ExecuteAsync(params string[] batches)
    {
        await using var connection = new SqlConnection(db.ConnectionString);
        await connection.OpenAsync();
        foreach (var batch in batches)
        {
            await using var command = new SqlCommand(batch, connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    // The app's stores by their codes, each the number in its code unless a legacy number is given.
    private static SpiStoreMap Stores(params string[] codes) => SpiStoreMap.Build(codes.Select(c => new SpiStore(c)));

    private SpiReader Reader(string? regions = null) => new(Options.Create(new SpiOptions
    {
        ConnectionString = db.ConnectionString,
        BenchmarkView = "Spi.vwBenchmark",
        ActualsView = "[Spi].[vwActuals]",
        Regions = regions,
    }));

    [SqlServerFact]
    public async Task A_benchmark_read_is_the_fortnights_rows_for_the_stores_asked()
    {
        var extract = await Reader(regions: "1").ReadAsync("benchmark", Start, End, Stores("G036", "G035"));

        Assert.Equal(28, extract.Rows); // not store 40, not region 2, not the day after
        Assert.Equal("SPi benchmark 2026-03-02 to 2026-03-15", extract.FileName);
        var result = Benchmark.ValidateBenchmark(extract.Csv, new HashSet<string> { "G035", "G036" });
        Assert.Empty(result.FileErrors);
        Assert.Empty(result.Errors);
        Assert.Equal(28, result.ValidRows.Count);
        var first = result.ValidRows[0];
        Assert.Equal(("G035", Start), (first.StoreCode, first.Date)); // store, then date order
        Assert.Equal(21035.5, first.SalesForecast); // region 1's figure, a real read as written
        Assert.True(first.IsSco);
        Assert.Equal(21.5, first.LrHours100);
        Assert.Equal(11.75, first.AdminHours100);
        Assert.Equal(57, first.EmployeeCount);
        Assert.True(first.HasBaler);
        Assert.False(first.IsMhs);
        Assert.Equal(0, result.ValidRows[1].EmployeeCount); // NULL in the view
    }

    [SqlServerFact]
    public async Task Without_regions_a_store_number_two_regions_share_is_a_conflict_the_checks_name()
    {
        var extract = await Reader().ReadAsync("benchmark", Start, End, Stores("G035"));

        Assert.Equal(28, extract.Rows);
        Assert.Equal(14, extract.RepeatedDays);
        var shared = Assert.Single(extract.SharedStores);
        Assert.Equal(("G035", 35), (shared.Code, shared.LegacyStoreNumber));
        Assert.Equal([1, 2], shared.Regions);
        var result = Benchmark.ValidateBenchmark(extract.Csv, new HashSet<string> { "G035" });
        Assert.NotEmpty(result.Errors);
        Assert.All(result.Errors, e => Assert.Equal("G035", e.StoreCode));
        Assert.Empty(result.ValidRows);
    }

    [SqlServerFact]
    public async Task Stores_are_read_in_batches_past_the_parameter_limit()
    {
        var stores = SpiStoreMap.Build(Enumerable.Range(1, 2500).Select(n => new SpiStore(StoreIds.FormatStoreId(n.ToString()))));

        var extract = await Reader(regions: "1").ReadAsync("benchmark", Start, End, stores);

        Assert.Equal(42, extract.Rows); // stores 35, 36 and 40
    }

    [SqlServerFact]
    public async Task An_actuals_read_carries_the_payroll_hours_and_the_flags()
    {
        var extract = await Reader().ReadAsync("actuals", Start, new DateOnly(2026, 3, 2), Stores("G035", "G036"));

        Assert.Equal(2, extract.Rows);
        var result = Actuals.ValidateActuals(extract.Csv, new HashSet<string> { "G035", "G036" });
        Assert.Empty(result.FileErrors);
        Assert.Empty(result.Errors);
        var g035 = result.ValidRows.Single(r => r.StoreCode == "G035");
        Assert.Equal(112.5, g035.UkgActualHours);
        Assert.Equal(22 + 9.5 + 3.25 + 6 + 12 + 47.75, g035.ActualHours100, 9);
        Assert.Equal(22100.25, g035.ActualSales);
        Assert.True(g035.HasBaler);
        var g036 = result.ValidRows.Single(r => r.StoreCode == "G036");
        Assert.Null(g036.HasBaler);
        Assert.Null(g036.IsMhs);
    }

    [SqlServerFact]
    public async Task A_view_that_is_not_there_fails_with_the_servers_message()
    {
        var reader = new SpiReader(Options.Create(new SpiOptions { ConnectionString = db.ConnectionString, BenchmarkView = "Spi.vwMissing" }));

        var error = await Assert.ThrowsAsync<SqlException>(() => reader.ReadAsync("benchmark", Start, End, Stores("G035")));

        Assert.Contains("vwMissing", error.Message);
    }

    [SqlServerFact]
    public async Task A_view_that_joins_region_and_store_is_read_the_same()
    {
        var reader = new SpiReader(Options.Create(new SpiOptions
        {
            ConnectionString = db.ConnectionString, BenchmarkView = "Spi.vwBenchmarkJoined",
        }));
        var stores = SpiStoreMap.Build([new SpiStore("G512", 35, 2), new SpiStore("G036", 36, 1)]);

        var extract = await reader.ReadAsync("benchmark", Start, End, stores);

        Assert.Equal(28, extract.Rows); // 2035 and 1036; not 1035 (region 1's store 35) nor 1040
        var result = Benchmark.ValidateBenchmark(extract.Csv, new HashSet<string> { "G512", "G036" });
        Assert.Empty(result.Errors);
        Assert.Equal(22035.5, result.ValidRows.First(r => r.StoreCode == "G512").SalesForecast);
    }

    [SqlServerFact]
    public async Task A_legacy_number_and_region_find_the_store_its_ahead_code_does_not()
    {
        // G512 is legacy store 35 in region 2; region 1's store 35 is another store.
        var stores = SpiStoreMap.Build([new SpiStore("G512", 35, 2)]);

        var extract = await Reader().ReadAsync("benchmark", Start, End, stores);

        Assert.Equal(14, extract.Rows);
        Assert.Equal(14, extract.OtherRegionRows);
        Assert.Empty(extract.SharedStores);
        var result = Benchmark.ValidateBenchmark(extract.Csv, new HashSet<string> { "G512" });
        Assert.Empty(result.Errors);
        Assert.All(result.ValidRows, r => Assert.Equal("G512", r.StoreCode));
        Assert.Equal(22035.5, result.ValidRows[0].SalesForecast); // region 2's figures
    }
}
