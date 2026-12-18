// New: reading Benchmark and Actuals from the SPi views. The SELECT the reader builds, how a
// value becomes CSV text, and that a view's rows, written out, pass the same checks a file does.
// Every view name, store and figure here is invented.

using System.Data;
using Roster.Data.Feeds;

namespace Roster.Data.Tests.Feeds;

public class SpiTests
{
    [Theory]
    [InlineData("Spi.vwBenchmark", "[Spi].[vwBenchmark]")]
    [InlineData(" Spi.vwBenchmark ", "[Spi].[vwBenchmark]")]
    [InlineData("[Spi].[vwBenchmark]", "[Spi].[vwBenchmark]")]
    [InlineData("Reporting.Spi.vw_Actuals_2", "[Reporting].[Spi].[vw_Actuals_2]")]
    [InlineData("vwBenchmark", "[vwBenchmark]")]
    public void A_view_name_is_quoted_part_by_part(string name, string quoted) =>
        Assert.Equal(quoted, SpiQuery.QuoteName(name));

    [Theory]
    [InlineData("")]
    [InlineData("Spi.vwBenchmark; DROP TABLE x")]
    [InlineData("Spi.vw]--")]
    [InlineData("Spi.[vw]]x]")]
    [InlineData("a.b.c.d")]
    [InlineData("Spi..vw")]
    [InlineData("Spi.vw Benchmark")]
    [InlineData("1Spi.vw")]
    public void Anything_but_a_plain_name_is_refused(string name) =>
        Assert.Throws<SpiException>(() => SpiQuery.QuoteName(name));

    [Fact]
    public void The_select_reads_the_layouts_columns_for_the_stores_and_dates()
    {
        var sql = SpiQuery.Select(SpiLayouts.Actuals, "Spi.vwActuals", storeCount: 2);
        Assert.Equal(
            "SELECT [Store], [Period], [Retail_Sales], [Total_Items], [Customer_Count], [Kronos_Actual_Hours], " +
            "[LoadRunning_Hours], [Cleaning_Hours], [Specials_Hours], [LoadReset_Hours], [AdminMgmt_Hours], [Checkout_Hours], " +
            "[Is_Mhs], [Has_Esl], [Baler], [Region] FROM [Spi].[vwActuals] " +
            "WHERE [Period] >= @from AND [Period] <= @to AND ([Store] % 1000) IN (@s0, @s1) ORDER BY [Store], [Period]",
            sql);
    }

    [Fact]
    public void Regions_narrow_the_select_when_set()
    {
        var sql = SpiQuery.Select(SpiLayouts.Benchmark, "Spi.vwBenchmark", storeCount: 1, regionCount: 2);
        Assert.Contains("([StoreNo] % 1000) IN (@s0) AND [RegionNo] IN (@r0, @r1) ORDER BY [StoreNo], [Date]", sql);
    }

    [Fact]
    public void A_select_needs_a_store() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => SpiQuery.Select(SpiLayouts.Benchmark, "Spi.vwBenchmark", 0));

    [Fact]
    public void Every_view_column_is_a_plain_name()
    {
        foreach (var layout in new[] { SpiLayouts.Benchmark, SpiLayouts.Actuals })
            foreach (var name in layout.Columns.Select(c => c.ViewColumn).Append(layout.RegionColumn))
                Assert.Matches("^[A-Za-z_][A-Za-z0-9_]*$", name);
    }

    [Fact]
    public void The_benchmark_layout_carries_every_column_the_file_does()
    {
        var headers = SpiLayouts.Benchmark.Columns.Select(c => c.FileHeader).ToList();
        Assert.Equal(BenchmarkColumns.All, headers.Take(BenchmarkColumns.All.Count));
        Assert.Contains(BenchmarkColumns.EmployeeCount, headers);
        Assert.Contains("Is_Mhs", headers);
        Assert.Contains("Has_Esl", headers);
        Assert.Contains("Has_Baler1", headers);
        Assert.Equal(headers.Count, headers.Distinct().Count());
        Assert.Equal(BenchmarkColumns.StoreCode, Header(SpiLayouts.Benchmark, SpiLayouts.Benchmark.StoreColumn));
        Assert.Equal(BenchmarkColumns.Date, Header(SpiLayouts.Benchmark, SpiLayouts.Benchmark.DateColumn));
    }

    [Fact]
    public void The_actuals_layout_carries_every_column_the_file_does()
    {
        var headers = SpiLayouts.Actuals.Columns.Select(c => c.FileHeader).ToList();
        foreach (var required in ActualsColumns.All.Concat(ActualsColumns.HourCategories)) Assert.Contains(required, headers);
        Assert.Contains("Is_Mhs", headers);
        Assert.Contains("Has_Esl", headers);
        Assert.Contains("Baler", headers);
        Assert.Equal(headers.Count, headers.Distinct().Count());
        Assert.Equal(ActualsColumns.StoreCode, Header(SpiLayouts.Actuals, SpiLayouts.Actuals.StoreColumn));
        Assert.Equal(ActualsColumns.Date, Header(SpiLayouts.Actuals, SpiLayouts.Actuals.DateColumn));
    }

    private static string Header(SpiLayout layout, string viewColumn) => layout.Columns.Single(c => c.ViewColumn == viewColumn).FileHeader;

    [Fact]
    public void Values_are_written_as_an_export_writes_them()
    {
        Assert.Equal("", SpiQuery.Cell(null));
        Assert.Equal("", SpiQuery.Cell(DBNull.Value));
        Assert.Equal("1", SpiQuery.Cell(true));
        Assert.Equal("0", SpiQuery.Cell(false));
        Assert.Equal("2026-03-02", SpiQuery.Cell(new DateTime(2026, 3, 2)));
        Assert.Equal("2026-03-02", SpiQuery.Cell(new DateOnly(2026, 3, 2)));
        // A SQL real keeps its own digits: widened to a double it would read 1234.56005859375.
        Assert.Equal("1234.56", SpiQuery.Cell(1234.56f));
        Assert.Equal("12.345", SpiQuery.Cell(12.345d));
        Assert.Equal("0.1", SpiQuery.Cell(0.1d));
        Assert.Equal("42", SpiQuery.Cell(42));
        Assert.Equal("7.5", SpiQuery.Cell(7.5m));
        Assert.Equal("\"North, East\"", SpiQuery.Cell("North, East"));
        Assert.Equal("\"say \"\"hi\"\"\"", SpiQuery.Cell("say \"hi\""));
        Assert.Equal("plain", SpiQuery.Cell("plain"));
    }

    [Fact]
    public void Numbers_are_written_the_same_in_any_culture()
    {
        var before = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            Assert.Equal("1234.5", SpiQuery.Cell(1234.5f));
            Assert.Equal("0.25", SpiQuery.Cell(0.25d));
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = before;
        }
    }

    [Fact]
    public void Store_numbers_come_from_the_stores_codes()
    {
        Assert.Equal([5, 35, 512, 1234], SpiQuery.StoreNumbers(["G512", "G035", "G1234", "G005", "G0035", "TEST1", "g036", "G", "G12a"]));
        Assert.Empty(SpiQuery.StoreNumbers([]));
    }

    [Fact]
    public void Regions_are_read_from_a_list()
    {
        Assert.Empty(new SpiOptions().RegionNumbers());
        Assert.Equal([3], new SpiOptions { Regions = "3" }.RegionNumbers());
        Assert.Equal([3, 7], new SpiOptions { Regions = " 7, 3;3 " }.RegionNumbers());
        Assert.Throws<SpiException>(() => new SpiOptions { Regions = "north" }.RegionNumbers());
    }

    [Fact]
    public void Spi_is_set_up_per_type()
    {
        var options = new SpiOptions { ConnectionString = "Server=example;Database=example;Integrated Security=True", BenchmarkView = "Spi.vwBenchmark" };
        Assert.True(options.IsConfigured("benchmark"));
        Assert.False(options.IsConfigured("actuals"));
        Assert.False(options.IsConfigured("leave_requests"));
        Assert.False(new SpiOptions { BenchmarkView = "Spi.vwBenchmark" }.IsConfigured("benchmark"));
        Assert.Null(SpiLayouts.For("contacts"));
    }

    [Fact]
    public void The_file_name_says_where_and_when_from() =>
        Assert.Equal("SPi actuals 2026-03-02 to 2026-03-15", SpiQuery.FileName("actuals", new(2026, 3, 2), new(2026, 3, 15)));

    // ─── A view's rows, as CSV, through the file checks ───────────────────────────

    // The view's columns with the types SQL Server hands back: int, date (DateTime), bit
    // (bool), real (float) and float (double).
    private static DataTable BenchmarkView()
    {
        var t = new DataTable();
        t.Columns.Add("StoreNo", typeof(int));
        t.Columns.Add("Date", typeof(DateTime));
        t.Columns.Add("Has_Sco", typeof(bool));
        t.Columns.Add("Retail_Sales", typeof(float));
        t.Columns.Add("Total_Items", typeof(int));
        t.Columns.Add("Customer_Count", typeof(int));
        t.Columns.Add("LoadRunning_Hours", typeof(float));
        t.Columns.Add("Cleaning_Hours", typeof(float));
        t.Columns.Add("Specials_Hours", typeof(float));
        t.Columns.Add("LoadReset_Hours", typeof(float));
        t.Columns.Add("AdminMgmt_Hours", typeof(double));
        t.Columns.Add("Checkout_Hours", typeof(float));
        t.Columns.Add("Employeecount", typeof(int));
        t.Columns.Add("Is_Mhs", typeof(bool));
        t.Columns.Add("Has_Esl", typeof(bool));
        t.Columns.Add("Has_Baler", typeof(bool));
        return t;
    }

    private static string Csv(SpiLayout layout, DataTable table)
    {
        Assert.Equal(layout.Columns.Select(c => c.ViewColumn), table.Columns.Cast<DataColumn>().Select(c => c.ColumnName));
        var lines = new List<string> { SpiQuery.Header(layout) };
        using var reader = table.CreateDataReader();
        while (reader.Read()) lines.Add(SpiQuery.Line(reader));
        return string.Join("\r\n", lines) + "\r\n";
    }

    [Fact]
    public void Benchmark_rows_from_the_view_pass_the_benchmark_checks()
    {
        var view = BenchmarkView();
        view.Rows.Add(35, new DateTime(2026, 3, 2), true, 23456.78f, 5120, 1830, 21.5f, 9.25f, 3.5f, 6f, 11.75d, 48.5f, 57, false, true, true);
        view.Rows.Add(35, new DateTime(2026, 3, 3), false, 19876.5f, 4410, 1702, 20f, 9f, 3f, 5.5f, 11.5d, 44.25f, DBNull.Value, DBNull.Value, true, false);
        // The rest of the fortnight: a benchmark covers 14 days.
        for (var day = 4; day <= 15; day++)
            view.Rows.Add(35, new DateTime(2026, 3, day), true, 20000f, 4500, 1750, 20f, 9f, 3f, 6f, 11d, 45f, 57, false, true, true);

        var result = Benchmark.ValidateBenchmark(Csv(SpiLayouts.Benchmark, view), new HashSet<string> { "G035" });

        Assert.Empty(result.FileErrors);
        Assert.Empty(result.Errors);
        Assert.Equal(14, result.ValidRows.Count);
        var first = result.ValidRows[0];
        Assert.Equal("G035", first.StoreCode);
        Assert.Equal(new DateOnly(2026, 3, 2), first.Date);
        Assert.True(first.IsSco);
        Assert.Equal(23456.78, first.SalesForecast);
        Assert.Equal(5120, first.Items);
        Assert.Equal(1830, first.CustomerCount);
        Assert.Equal(21.5, first.LrHours100);
        Assert.Equal(11.75, first.AdminHours100);
        Assert.Equal(48.5, first.CheckoutHours100);
        Assert.Equal(57, first.EmployeeCount);
        Assert.False(first.IsMhs);
        Assert.True(first.HasEsl);
        Assert.True(first.HasBaler);
        var second = result.ValidRows[1];
        Assert.False(second.IsSco);
        Assert.Equal(0, second.EmployeeCount); // NULL in the view: blank, as in a file
        Assert.Null(second.IsMhs);
        Assert.False(second.HasBaler);
    }

    [Fact]
    public void Actuals_rows_from_the_view_pass_the_actuals_checks()
    {
        var view = new DataTable();
        view.Columns.Add("Store", typeof(int));
        view.Columns.Add("Period", typeof(DateTime));
        view.Columns.Add("Retail_Sales", typeof(float));
        view.Columns.Add("Total_Items", typeof(int));
        view.Columns.Add("Customer_Count", typeof(int));
        view.Columns.Add("Kronos_Actual_Hours", typeof(double));
        foreach (var c in ActualsColumns.HourCategories) view.Columns.Add(c, c == "AdminMgmt_Hours" ? typeof(double) : typeof(float));
        view.Columns.Add("Is_Mhs", typeof(bool));
        view.Columns.Add("Has_Esl", typeof(bool));
        view.Columns.Add("Baler", typeof(bool));
        view.Rows.Add(35, new DateTime(2026, 3, 2), 22100.25f, 4980, 1790, 112.5d, 22f, 9.5f, 3.25f, 6f, 12d, 47.75f, true, false, true);

        var result = Actuals.ValidateActuals(Csv(SpiLayouts.Actuals, view), new HashSet<string> { "G035" });

        Assert.Empty(result.FileErrors);
        Assert.Empty(result.Errors);
        var row = Assert.Single(result.ValidRows);
        Assert.Equal("G035", row.StoreCode);
        Assert.Equal(new DateOnly(2026, 3, 2), row.Date);
        Assert.Equal(22100.25, row.ActualSales);
        Assert.Equal(4980, row.ActualItems);
        Assert.Equal(1790, row.ActualCustomers);
        Assert.Equal(112.5, row.UkgActualHours);
        Assert.Equal(22 + 9.5 + 3.25 + 6 + 12 + 47.75, row.ActualHours100, 9);
        Assert.True(row.IsMhs);
        Assert.False(row.HasEsl);
        Assert.True(row.HasBaler);
    }

    [Fact]
    public void A_store_the_app_does_not_have_is_flagged_as_in_a_file()
    {
        var view = BenchmarkView();
        view.Rows.Add(77, new DateTime(2026, 3, 2), true, 1000f, 100, 50, 1f, 1f, 1f, 1f, 1d, 1f, 10, false, false, false);

        var result = Benchmark.ValidateBenchmark(Csv(SpiLayouts.Benchmark, view), new HashSet<string> { "G035" });

        var error = Assert.Single(result.Errors);
        Assert.Equal("G077", error.StoreCode);
        Assert.Contains("not recognised", error.Message);
    }
}
