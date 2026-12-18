// New: which store a row of UKG's exports is for. The older exports carried a StoreID column.
// The current Contact Details and Leave Liability exports cover every store and give a Location
// instead: the store's legacy number with its region joined on (501043), found here through the
// stores' legacy numbers (Store Attributes). The ESS Leave Request Detail export gives only the
// Employee ID, so a booking's store is its team member's.

using Roster.Engine.Core;

namespace Roster.Data.Feeds;

public enum UkgStoreOutcome
{
    /// <summary>The row is for this store.</summary>
    Found,
    /// <summary>The row is for a store (or person) not set up here: left out, not refused.</summary>
    NotHere,
    /// <summary>The row's store cannot be told: refused, with a reason.</summary>
    Problem,
}

/// <param name="Code">The store's code when found; the store a problem is about, if known.</param>
/// <param name="Field">The column the store came from, for error reports.</param>
public readonly record struct UkgStore(UkgStoreOutcome Outcome, string? Code, string Field, string? Problem);

public sealed class UkgStores
{
    public const UkgStoreOutcome NotHere = UkgStoreOutcome.NotHere;
    private const string StoreIdColumn = "StoreID";
    private const string LocationColumn = "Location";
    private const string EmployeeIdColumn = "Employee ID";

    private readonly FeedStores _stores;
    private readonly string? _storeId;
    private readonly string? _location;
    // Stores found by their legacy number alone, with the regions their rows came from. More
    // than one region means two regions' stores share the number: their rows cannot be told
    // apart until the store is given its legacy region.
    private readonly Dictionary<string, SortedSet<int>> _regions = new(StringComparer.Ordinal);

    public UkgStores(FeedStores stores, IReadOnlyList<string> headers, IReadOnlyList<CsvRow> rows)
    {
        _stores = stores;
        _storeId = UkgLeave.Header(headers, StoreIdColumn);
        _location = UkgLeave.Header(headers, LocationColumn);
        if (_storeId is not null || _location is null) return;
        foreach (var row in rows)
        {
            if (ParseLocation(UkgLeave.Get(row, _location)) is not var (store, region) || region is not { } r) continue;
            if (stores.Legacy.Find(r, store) is { InRegion: false } hit)
            {
                if (!_regions.TryGetValue(hit.Code, out var seen)) _regions[hit.Code] = seen = [];
                seen.Add(r);
            }
        }
    }

    /// <summary>True when the file names stores by StoreID (the older exports).</summary>
    public bool ByStoreId => _storeId is not null;

    /// <summary>True when the file names stores by Location (a legacy number).</summary>
    public bool ByLocation => _storeId is null && _location is not null;

    /// <summary>
    /// A row's store. <paramref name="employeeId"/> is used when the file names no store at all
    /// (the leave request export): the store is then that team member's.
    /// </summary>
    public UkgStore Of(CsvRow row, string? employeeId = null)
    {
        if (_storeId is not null)
        {
            var code = JsText.ToUpper(UkgLeave.Get(row, _storeId));
            return code.Length == 0
                ? new UkgStore(UkgStoreOutcome.Problem, null, StoreIdColumn, "Missing StoreID")
                : new UkgStore(UkgStoreOutcome.Found, code, StoreIdColumn, null);
        }
        if (_location is not null)
        {
            var cell = UkgLeave.Get(row, _location);
            if (ParseLocation(cell) is not var (store, region))
                return new UkgStore(UkgStoreOutcome.Problem, null, LocationColumn,
                    cell.Length == 0 ? "Missing Location" : $"Location '{cell}' is not a legacy store number (e.g. 501043)");
            if (_stores.Legacy.Find(region, store) is not { } hit) return new UkgStore(UkgStoreOutcome.NotHere, null, LocationColumn, null);
            if (!hit.InRegion && _regions.TryGetValue(hit.Code, out var seen) && seen.Count > 1)
                return new UkgStore(UkgStoreOutcome.Problem, hit.Code, LocationColumn,
                    $"{hit.Code} is legacy store {store} as its code says, but this file has a store {store} in regions " +
                    $"{string.Join(" and ", seen)}. Set {hit.Code}'s legacy region under Store Attributes, then upload again.");
            return new UkgStore(UkgStoreOutcome.Found, hit.Code, LocationColumn, null);
        }
        if (employeeId is not null)
        {
            if (employeeId.Length == 0) return new UkgStore(UkgStoreOutcome.Problem, null, EmployeeIdColumn, "Missing Employee ID");
            return _stores.Employees.TryGetValue(employeeId, out var code)
                ? new UkgStore(UkgStoreOutcome.Found, code, EmployeeIdColumn, null)
                : new UkgStore(UkgStoreOutcome.NotHere, null, EmployeeIdColumn, null);
        }
        return new UkgStore(UkgStoreOutcome.Problem, null, LocationColumn,
            "The file has no StoreID or Location column, so its rows' stores are unknown");
    }

    // A Location: the legacy number with its region joined on ("501043") or apart ("501-043");
    // anything after it (a store name) is ignored.
    private static (int Store, int? Region)? ParseLocation(string cell)
    {
        var first = cell.Trim().Split([' ', '\t'], 2)[0];
        return first.Length == 0 ? null : LegacyStoreNumbers.Legacy(first);
    }
}
