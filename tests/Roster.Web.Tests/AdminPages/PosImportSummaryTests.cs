// New: the POS import's note says in a line what the trade curves were rebuilt from, naming
// only the manned-only stores and what differs; a weekday without data is a warning of its own.
// Every store here is invented.

using Roster.Data.Feeds;
using Roster.Web.Features.Admin.Uploads;

namespace Roster.Web.Tests.AdminPages;

public sealed class PosImportSummaryTests
{
    private static PosDerivationReport Store(string code, bool sco = true, int days = 28, int holidays = 0, int noTrade = 0, params int[] missing) =>
        new(code, sco, days, holidays, noTrade, missing);

    [Fact]
    public void A_clean_import_is_one_line_naming_only_the_manned_only_stores()
    {
        var reports = new[] { Store("G501"), Store("G502", sco: false), Store("G503"), Store("G504", sco: false) };

        Assert.Equal(
            "Trade curves rebuilt for 4 stores from 28 trading days each (2 with self-checkout weighting; 2 manned-only: G502, G504).",
            PosImportSummary.Summary(reports));
        Assert.Empty(PosImportSummary.Warnings(reports));
    }

    [Theory]
    [InlineData(true, "all with self-checkout weighting")]
    [InlineData(false, "all manned-only weighting")]
    public void When_every_store_weighs_the_same_it_says_all(bool sco, string says) =>
        Assert.Equal($"Trade curves rebuilt for 1 store from 1 trading day each ({says}).", PosImportSummary.Summary([Store("G501", sco, days: 1)]));

    [Fact]
    public void Fewer_days_and_days_left_out_are_named()
    {
        var reports = new[]
        {
            Store("G501", holidays: 1), Store("G502", holidays: 1, days: 14), Store("G503", holidays: 1, noTrade: 2),
        };

        Assert.Equal(
            "Trade curves rebuilt for 3 stores from 14 to 28 trading days (all with self-checkout weighting). " +
            "Fewer than 28 days: G502 (14). 1 public holiday left out at every store. 2 no-trade days left out at G503.",
            PosImportSummary.Summary(reports));
    }

    [Fact]
    public void A_weekday_without_data_is_a_warning()
    {
        var reports = new[] { Store("G501"), Store("G502", missing: [5, 6]) };

        Assert.Equal(["G502 has no data for Sat, Sun: those days keep their previous curve."], PosImportSummary.Warnings(reports));
    }

    [Fact]
    public void A_long_list_of_stores_is_cut_short()
    {
        var reports = Enumerable.Range(1, 25).Select(i => Store($"G{500 + i}", sco: false)).Append(Store("G599")).ToArray();

        Assert.EndsWith("25 manned-only: G501, G502, G503, G504, G505, G506, G507, G508, G509, G510, G511, G512, G513, G514, G515, G516, G517, G518, G519, G520 and 5 more).",
            PosImportSummary.Summary(reports));
    }
}
