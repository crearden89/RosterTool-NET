// New: how the app's stores (AHEAD codes) are found in SPi, which reports by legacy numbers:
// the number in the code unless one is set, a set one winning over another store's default, a
// region where two regions share a number, and clashes reported rather than guessed. Also the
// legacy numbers list (a spreadsheet saved as CSV). Every store and number here is invented.

using Roster.Data.Feeds;

namespace Roster.Data.Tests.Feeds;

public class SpiStoreMapTests
{
    [Fact]
    public void A_store_with_no_legacy_number_is_the_number_in_its_code_in_any_region()
    {
        var map = SpiStoreMap.Build([new SpiStore("G035"), new SpiStore("G512")]);

        Assert.Equal([35, 512], map.StoreNumbers);
        Assert.Equal("G035", map.CodeFor(1, 35));
        Assert.Equal("G035", map.CodeFor(7, 35));
        Assert.Equal("G035", map.CodeFor(null, 35));
        Assert.Null(map.CodeFor(1, 36));
        Assert.Empty(map.Problems);
        Assert.Equal(35, map.LegacyNumberOf("G035"));
    }

    [Fact]
    public void A_legacy_number_set_on_a_store_is_the_one_read()
    {
        var map = SpiStoreMap.Build([new SpiStore("G512", LegacyStoreNumber: 77)]);

        Assert.Equal([77], map.StoreNumbers);
        Assert.Equal("G512", map.CodeFor(1, 77));
        Assert.Null(map.CodeFor(1, 512));
    }

    [Fact]
    public void A_set_number_wins_over_another_stores_default_and_that_store_is_named()
    {
        // G512's legacy number is 35, so G035 (left as "the number in its code") has no number.
        var map = SpiStoreMap.Build([new SpiStore("G035"), new SpiStore("G512", 35)]);

        Assert.Equal("G512", map.CodeFor(1, 35));
        Assert.Equal([35], map.StoreNumbers);
        var problem = Assert.Single(map.Problems);
        Assert.Contains("G035", problem);
        Assert.Contains("G512", problem);
        Assert.DoesNotContain("G035", map.Stores);
    }

    [Fact]
    public void A_region_tells_apart_two_regions_stores_with_one_legacy_number()
    {
        var map = SpiStoreMap.Build([new SpiStore("G035", 35, 1), new SpiStore("G620", 35, 2), new SpiStore("G036")]);

        Assert.Equal("G035", map.CodeFor(1, 35));
        Assert.Equal("G620", map.CodeFor(2, 35));
        Assert.Null(map.CodeFor(3, 35)); // a third region's store 35 is not one of ours
        Assert.Null(map.CodeFor(null, 35));
        Assert.Equal([35, 36], map.StoreNumbers);
        Assert.Empty(map.Problems);
    }

    [Fact]
    public void A_store_in_a_region_and_one_in_any_other_share_a_number_without_a_clash()
    {
        var map = SpiStoreMap.Build([new SpiStore("G035"), new SpiStore("G620", 35, 2)]);

        Assert.Equal("G620", map.CodeFor(2, 35));
        Assert.Equal("G035", map.CodeFor(1, 35));
        Assert.Empty(map.Problems);
    }

    [Fact]
    public void Two_stores_given_one_legacy_number_is_a_clash_and_only_the_first_is_read()
    {
        var map = SpiStoreMap.Build([new SpiStore("G700", 77), new SpiStore("G701", 77), new SpiStore("G800", 80, 3), new SpiStore("G801", 80, 3)]);

        Assert.Equal("G700", map.CodeFor(1, 77));
        Assert.Equal("G800", map.CodeFor(3, 80));
        Assert.Equal(2, map.Problems.Count);
        Assert.Contains(map.Problems, p => p.Contains("G701") && p.Contains("G700"));
        Assert.Contains(map.Problems, p => p.Contains("G801") && p.Contains("region 3"));
    }

    [Fact]
    public void A_code_with_no_number_needs_one_set()
    {
        var map = SpiStoreMap.Build([new SpiStore("TEST1"), new SpiStore("TEST2", 44)]);

        Assert.Equal([44], map.StoreNumbers);
        Assert.Contains("TEST1", Assert.Single(map.Problems));
    }

    [Theory]
    [InlineData("G035", 35)]
    [InlineData("G512", 512)]
    [InlineData("G1234", 1234)]
    [InlineData("G005", 5)]
    [InlineData("G0035", null)]
    [InlineData("TEST1", null)]
    [InlineData("g036", null)]
    [InlineData("G", null)]
    public void The_number_in_a_code(string code, int? number) => Assert.Equal(number, SpiQuery.StoreNumberOf(code));

    [Fact]
    public void A_views_number_of_any_whole_type_is_read()
    {
        Assert.Equal(35, SpiQuery.Number(35));
        Assert.Equal(35, SpiQuery.Number((short)35));
        Assert.Equal(35, SpiQuery.Number(35L));
        Assert.Equal(35, SpiQuery.Number(35.0m));
        Assert.Equal(35, SpiQuery.Number(" 35 "));
        Assert.Null(SpiQuery.Number(35.5m));
        Assert.Null(SpiQuery.Number("north"));
        Assert.Null(SpiQuery.Number(DBNull.Value));
        Assert.Null(SpiQuery.Number(null));
        Assert.Null(SpiQuery.Number(long.MaxValue));
    }

    [Fact]
    public void An_extract_keeps_chosen_rows_and_counts_repeated_days()
    {
        var extract = new SpiExtract("actuals", new(2026, 3, 2), new(2026, 3, 3),
        [
            ["G035", "2026-03-02", "1"],
            ["G035", "2026-03-03", "2"],
            ["G036", "2026-03-02", "3"],
            ["G036", "2026-03-02", "4"],
        ]);

        Assert.Equal(4, extract.Rows);
        Assert.Equal(1, extract.RepeatedDays);
        Assert.Equal(["G035", "G036"], extract.Stores.Order());
        Assert.Equal("SPi actuals 2026-03-02 to 2026-03-03", extract.FileName);
        var kept = extract.Keep([2, 3]);
        Assert.Equal(new string[][] { ["G035", "2026-03-03", "2"], ["G036", "2026-03-02", "3"] }, kept.Lines);
        Assert.StartsWith(SpiQuery.Header(SpiLayouts.Actuals) + "\r\nG035,2026-03-03,2\r\n", kept.Csv);
    }

    // ─── The legacy numbers list ─────────────────────────────────────────────────

    [Fact]
    public void A_list_gives_each_store_its_legacy_number_and_region()
    {
        var list = LegacyStoreNumbers.Parse("StoreID,LegacyStoreNo,LegacyRegionNo\r\nG512,77,3\r\n35,35,\r\n\r\n735.0,0735,\r\n");

        Assert.Null(list.Error);
        Assert.Empty(list.Problems);
        Assert.Equal(
        [
            new LegacyNumberLine(2, "G512", 77, 3),
            new LegacyNumberLine(3, "G035", 35, null),
            new LegacyNumberLine(4, "G735", 735, null), // the blank line is skipped, as in an upload
        ], list.Lines);
    }

    [Theory]
    [InlineData("AHEAD Store,Legacy Store No.,Legacy Region\nG512,77,3")]
    [InlineData("\uFEFFStore,Legacy,Region No\nG512,77,3")]
    [InlineData("Store ID,Legacy store number,Region\n\"G512\",\"77\",\"3\"")]
    [InlineData("Plant,Old Store No,Legacy Region No\nG512,77,3")]
    public void Common_column_names_are_understood(string csv)
    {
        var list = LegacyStoreNumbers.Parse(csv);

        Assert.Null(list.Error);
        Assert.Equal(new LegacyNumberLine(2, "G512", 77, 3), Assert.Single(list.Lines));
    }

    [Fact]
    public void A_column_named_for_ahead_is_preferred_to_a_plain_store_column()
    {
        var list = LegacyStoreNumbers.Parse("Store,AHEAD Store,Legacy Store No\n77,G512,77");

        Assert.Equal("G512", Assert.Single(list.Lines).StoreCode);
    }

    [Fact]
    public void A_list_without_the_columns_says_which_it_needs()
    {
        var list = LegacyStoreNumbers.Parse("Name,Number\nNorthside,77");

        Assert.Contains("LegacyStoreNo", list.Error);
        Assert.Empty(list.Lines);
    }

    [Fact]
    public void Bad_lines_are_left_out_and_named()
    {
        var list = LegacyStoreNumbers.Parse("StoreID,LegacyStoreNo,LegacyRegionNo\nG512,seventy,\nG513,0,\nG514,14,north\n,15,\nG516,16,\nG517,17.5,");

        Assert.Equal([new LegacyNumberLine(6, "G516", 16, null)], list.Lines);
        Assert.Equal(5, list.Problems.Count);
        Assert.Contains(list.Problems, p => p.StartsWith("Line 2:") && p.Contains("seventy"));
        Assert.Contains(list.Problems, p => p.StartsWith("Line 4:") && p.Contains("north"));
        Assert.Contains(list.Problems, p => p.StartsWith("Line 5:"));
    }

    // ─── Region and store joined (501141) ───────────────────────────────────────

    [Theory]
    [InlineData(141, 141, null)]
    [InlineData(999, 999, null)]
    [InlineData(501141, 141, 501)]
    [InlineData(501041, 41, 501)]
    [InlineData(5141, 141, 5)]
    [InlineData(501000, 0, 501)]
    public void A_legacy_number_of_more_than_three_digits_is_region_and_store(int number, int store, int? region) =>
        Assert.Equal((store, region), SpiQuery.SplitLegacy(number));

    [Theory]
    [InlineData("141", 141, null)]
    [InlineData("141.0", 141, null)]
    [InlineData("501141", 141, 501)]
    [InlineData("501141.0", 141, 501)]
    [InlineData("501-141", 141, 501)]
    [InlineData("501/141", 141, 501)]
    [InlineData("501 41", 41, 501)]
    public void A_list_cell_may_carry_the_region(string cell, int store, int? region) =>
        Assert.Equal((store, region), LegacyStoreNumbers.Legacy(cell));

    [Theory]
    [InlineData("501000")]
    [InlineData("501-0")]
    [InlineData("501-1410")]
    [InlineData("north")]
    [InlineData("")]
    public void A_list_cell_without_a_store_is_refused(string cell) => Assert.Null(LegacyStoreNumbers.Legacy(cell));

    [Fact]
    public void A_list_of_joined_numbers_gives_region_and_store()
    {
        var list = LegacyStoreNumbers.Parse(
            "AHEAD Store,Legacy Store No,Legacy Region\nG512,501141,\nG513,501142,501\nG514,143,502\nG515,501144,502\nG516,503-145,");

        Assert.Equal(
        [
            new LegacyNumberLine(2, "G512", 141, 501),
            new LegacyNumberLine(3, "G513", 142, 501),
            new LegacyNumberLine(4, "G514", 143, 502),
            new LegacyNumberLine(6, "G516", 145, 503),
        ], list.Lines);
        Assert.Contains("region 501, but its region column says 502", Assert.Single(list.Problems));
    }

    [Fact]
    public void The_ahead_column_is_known_by_its_g_numbers()
    {
        // Plain headings: "Store" holds the G-numbers, so "Store Number" is the legacy one.
        var list = LegacyStoreNumbers.Parse("Store,Region,Store Number\nG512,501,141\nG513,501,142");

        Assert.Null(list.Error);
        Assert.Equal([new LegacyNumberLine(2, "G512", 141, 501), new LegacyNumberLine(3, "G513", 142, 501)], list.Lines);
    }

    [Fact]
    public void A_joined_number_set_on_a_store_is_read_in_its_region()
    {
        var map = SpiStoreMap.Build([new SpiStore("G512", LegacyStoreNumber: 501141)]);

        Assert.Equal([141], map.StoreNumbers);
        Assert.Equal("G512", map.CodeFor(501, 141));
        Assert.Null(map.CodeFor(502, 141));
    }

    [Fact]
    public void A_code_longer_than_a_legacy_store_number_needs_one_set()
    {
        var map = SpiStoreMap.Build([new SpiStore("G1234")]);

        Assert.Empty(map.StoreNumbers);
        Assert.Contains("G1234", Assert.Single(map.Problems));
    }

    // ─── The connection string ───────────────────────────────────────────────────

    [Theory]
    [InlineData("Server=SPISERVER;Database=SpiData;Integrated Security=True")]
    [InlineData("Server=SPISERVER\\REPORTS;Database=SpiData;Integrated Security=True;TrustServerCertificate=True")]
    [InlineData("Server=tcp:spiserver.example.com,1433;Database=SpiData;Integrated Security=True")]
    [InlineData("Data Source=spiserver.example.com;Initial Catalog=SpiData;Integrated Security=SSPI")]
    [InlineData("Server=10.0.0.5,1435;Database=SpiData;Integrated Security=True;TrustServerCertificate=True")]
    [InlineData("Server=tcp:SPISERVER01,1435;Database=SpiData;Integrated Security=True")]
    public void A_connection_string_that_looks_right_passes(string connection) =>
        Assert.Null(new SpiOptions { ConnectionString = connection }.ConnectionProblem());

    [Theory]
    [InlineData("Server=<SPi server>;Database=<SPi database>;Integrated Security=True", "placeholders")]
    [InlineData("Server=SPISERVER (SQL Server 16.0.1000 - EXAMPLE\\someone);Database=SpiData;Integrated Security=True", "Object Explorer")]
    [InlineData("Server=SPISERVER\\\\REPORTS;Database=SpiData;Integrated Security=True", "two backslashes")]
    [InlineData("Server=SPISERVER:1433;Database=SpiData;Integrated Security=True", "comma: SPISERVER,1433")]
    [InlineData("Server=10.0.0.5:SPISERVER01,1435;Database=SpiData;Integrated Security=True", "10.0.0.5,1435 or SPISERVER01,1435")]
    [InlineData("Server=tcp:10.0.0.5:SPISERVER01;Database=SpiData;Integrated Security=True", "10.0.0.5 or SPISERVER01")]
    [InlineData("Server=SPI SERVER;Database=SpiData;Integrated Security=True", "space")]
    [InlineData("Server=SPISERVER;Integrated Security=True", "Database=")]
    [InlineData("Database=SpiData;Integrated Security=True", "Server=")]
    [InlineData("SPISERVER/SpiData", "not a connection string")]
    [InlineData("", "not set")]
    public void A_connection_string_slip_is_named(string connection, string says) =>
        Assert.Contains(says, new SpiOptions { ConnectionString = connection }.ConnectionProblem());

    [Fact]
    public void A_store_listed_twice_differently_is_not_used()
    {
        var list = LegacyStoreNumbers.Parse("StoreID,LegacyStoreNo\nG512,77\nG512,78\nG513,13\nG513,13");

        Assert.Equal([new LegacyNumberLine(4, "G513", 13, null)], list.Lines);
        Assert.Contains("G512", Assert.Single(list.Problems));
    }
}
