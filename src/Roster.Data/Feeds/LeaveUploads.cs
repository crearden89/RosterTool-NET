// Port of src/lib/csv/leaveUploads.ts.
// ─── Leave exports as first-class uploads ────────────────────────────────────
// Adapters that put the two UKG leave exports through the SAME validate →
// review → commit pipeline as Benchmark, Actuals and Quarter-Hour, so there is
// one place a super user goes to load data and one batch history covering all
// of it.
//
// The parsing itself lives in UkgLeave (preamble stripping, accounting
// brackets, DD-MM-YYYY dates); this file only reshapes the result into the
// shared ValidationResult and adds the referential store-code check the other
// uploads do.

namespace Roster.Data.Feeds;

public static class LeaveUploads
{
    private static ValidationResult<T> Referential<T>(LeaveParseResult<T> parsed, IReadOnlySet<string> validStoreCodes)
        where T : IFeedRow
    {
        if (parsed.FileErrors.Count > 0) return new ValidationResult<T>(0, [], [], parsed.FileErrors);
        var errors = new List<RowError>(parsed.Errors);
        var validRows = new List<T>();
        foreach (var r in parsed.Rows)
        {
            if (!validStoreCodes.Contains(r.StoreCode!))
            {
                // The row's own line - this used to be its position among the rows
                // that parsed, which pointed at the wrong line of the file.
                errors.Add(new RowError(r.Row, r.StoreCode, "StoreID", $"Unknown store code '{r.StoreCode}'"));
                continue;
            }
            validRows.Add(r);
        }
        return new ValidationResult<T>(
            parsed.Rows.Count + parsed.Errors.Count + (parsed.Collapsed ?? 0),
            validRows,
            Duplicates.ByRow(errors),
            [],
            parsed.Collapsed ?? 0)
        {
            Skipped = parsed.Skipped,
        };
    }

    public static ValidationResult<ParsedLiabilityRow> ValidateLeaveLiability(string text, IReadOnlySet<string> validStoreCodes) =>
        ValidateLeaveLiability(text, new FeedStores(validStoreCodes));

    public static ValidationResult<ParsedLiabilityRow> ValidateLeaveLiability(string text, FeedStores stores)
    {
        var parsed = UkgLeave.ParseLiability(text, stores);
        if (parsed.FileErrors.Count == 0 && parsed.Rows.Count == 0 && (parsed.Errors.Count == 0 || parsed.Skipped > 0))
        {
            return new ValidationResult<ParsedLiabilityRow>(parsed.Errors.Count, [], parsed.Errors,
            [
                parsed.Skipped > 0
                    ? $"None of the file's {parsed.Skipped} rows are for a store set up here. The export names stores by legacy " +
                      "number (Location, e.g. 501043): check the stores' legacy store numbers under Store Attributes."
                    : "No data rows found. Check this is the UKG Leave Liability export, with a Location (or StoreID) column.",
            ]) { Skipped = parsed.Skipped };
        }
        return Referential(parsed, stores.Codes);
    }

    public static ValidationResult<ParsedRequestRow> ValidateLeaveRequests(string text, IReadOnlySet<string> validStoreCodes) =>
        ValidateLeaveRequests(text, new FeedStores(validStoreCodes));

    public static ValidationResult<ParsedRequestRow> ValidateLeaveRequests(string text, FeedStores stores)
    {
        var parsed = UkgLeave.ParseLeaveRequests(text, stores);
        if (parsed.FileErrors.Count == 0 && parsed.Rows.Count == 0 && (parsed.Errors.Count == 0 || parsed.Skipped > 0))
        {
            return new ValidationResult<ParsedRequestRow>(parsed.Errors.Count, [], parsed.Errors,
            [
                parsed.Skipped > 0
                    ? $"None of the file's {parsed.Skipped} bookings are for a team member here. The export has no store " +
                      "column, so each booking goes to its team member's store: import UKG Contacts first."
                    : "No data rows found. Check this is the UKG leave request export (Leave Request Dataview or ESS Leave Request Detail).",
            ]) { Skipped = parsed.Skipped };
        }
        return Referential(parsed, stores.Codes);
    }
}
