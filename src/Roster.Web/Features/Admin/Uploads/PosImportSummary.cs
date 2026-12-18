// New: what a POS Quarter-Hour import did to the stores' trade curves, in a line rather than a
// sentence per store: how many were rebuilt, from how many trading days, which are manned-only,
// then only what differs. A weekday with no trade needs a look, so it is a warning of its own.

using Roster.Data.Feeds;
using Roster.Engine.Core;

namespace Roster.Web.Features.Admin.Uploads;

public static class PosImportSummary
{
    /// <summary>The import note's line about the curves, e.g. "Trade curves rebuilt for 60 stores from 28 trading days each (...)".</summary>
    public static string Summary(IReadOnlyList<PosDerivationReport> reports)
    {
        if (reports.Count == 0) return "";
        var parts = new List<string>();
        var days = reports.Select(p => p.DatesUsed).Distinct().Order().ToList();
        var span = days.Count == 1 ? $"{Count(days[0], "trading day")} each" : $"{days[0]} to {days[^1]} trading days";
        var manned = Codes(reports.Where(p => !p.HasSco));
        var weighting = manned.Count == 0 ? "all with self-checkout weighting"
            : manned.Count == reports.Count ? "all manned-only weighting"
            : $"{reports.Count - manned.Count} with self-checkout weighting; {manned.Count} manned-only: {Names(manned)}";
        parts.Add($"Trade curves rebuilt for {Count(reports.Count, "store")} from {span} ({weighting}).");

        if (days.Count > 1)
        {
            var most = days[^1];
            var fewer = reports.Where(p => p.DatesUsed < most).OrderBy(p => p.StoreCode, StringComparer.Ordinal)
                .Select(p => $"{p.StoreCode} ({p.DatesUsed})").ToList();
            parts.Add($"Fewer than {most} days: {Names(fewer)}.");
        }
        parts.AddRange(LeftOut(reports, p => p.ExcludedPublicHoliday, "public holiday"));
        parts.AddRange(LeftOut(reports, p => p.ExcludedNoTrade, "no-trade day"));
        return string.Join(" ", parts);
    }

    /// <summary>Stores with a weekday the file has no trade for: those days keep their previous curve.</summary>
    public static IReadOnlyList<string> Warnings(IReadOnlyList<PosDerivationReport> reports) =>
        [.. reports.Where(p => p.WeekdaysWithoutData.Count > 0)
            .OrderBy(p => p.StoreCode, StringComparer.Ordinal)
            .Select(p => $"{p.StoreCode} has no data for {string.Join(", ", p.WeekdaysWithoutData.Select(d => Period.DayLabels[d]))}: " +
                         "those days keep their previous curve.")];

    // "1 public holiday left out at every store." / "2 no-trade days left out at G470, G471."
    private static IEnumerable<string> LeftOut(IReadOnlyList<PosDerivationReport> reports, Func<PosDerivationReport, int> count, string what) =>
        reports.Where(p => count(p) > 0)
            .GroupBy(count)
            .OrderBy(g => g.Key)
            .Select(g => $"{Count(g.Key, what)} left out at {(g.Count() == reports.Count ? "every store" : Names(Codes(g)))}.");

    private static List<string> Codes(IEnumerable<PosDerivationReport> reports) =>
        [.. reports.Select(p => p.StoreCode).Order(StringComparer.Ordinal)];

    private static string Count(int n, string word) => $"{n} {word}{(n == 1 ? "" : "s")}";

    // Up to 20 named, then how many more.
    private static string Names(IReadOnlyList<string> names) =>
        names.Count <= 20 ? string.Join(", ", names) : $"{string.Join(", ", names.Take(20))} and {names.Count - 20} more";
}
