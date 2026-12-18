// New: each store's legacy number, which SPi reports by. The stores here have AHEAD numbers,
// mostly the same as the legacy ones; the ones that differ are set from a list (a spreadsheet
// saved as CSV) or by hand. A store with none set is the number in its code (G035 is 35).

using Microsoft.EntityFrameworkCore;
using Roster.Data;
using Roster.Data.Feeds;
using Roster.Data.Scope;
using Roster.Web.Features.Admin.Shared;

namespace Roster.Web.Features.Admin.StoreAttributes;

/// <summary>A store and its legacy numbers (null: the number in its code, in any region).</summary>
public sealed record LegacyNumberRow(Guid StoreId, string Code, string Name, int? LegacyStoreNumber, int? LegacyRegionNumber)
{
    /// <summary>The number in the store's code (G035 is 35), its legacy number unless one is set.</summary>
    public int? CodeNumber => SpiQuery.StoreNumberOf(Code);
}

/// <param name="Problems">Stores SPi cannot be asked about as things stand (a clash, or no number).</param>
public sealed record LegacyNumbersView(IReadOnlyList<LegacyNumberRow> Stores, IReadOnlyList<string> Problems);

/// <summary>A store's legacy numbers to save (null store number: the number in its code).</summary>
public sealed record LegacyNumberSet(Guid StoreId, int? LegacyStoreNumber, int? LegacyRegionNumber);

/// <summary>What a list would change for one store.</summary>
public sealed record LegacyNumberChange(LegacyNumberRow Store, int? ToStore, int? ToRegion);

/// <param name="Changes">Stores whose legacy numbers the list changes.</param>
/// <param name="Unchanged">Stores here that the list agrees with already.</param>
/// <param name="NotHere">Lines for stores that are not set up here (skipped).</param>
/// <param name="Problems">Lines left out, and why.</param>
/// <param name="Error">Why the list could not be read at all.</param>
public sealed record LegacyListCheck(
    IReadOnlyList<LegacyNumberChange> Changes, int Unchanged, int NotHere, IReadOnlyList<string> Problems, string? Error = null)
{
    /// <summary>The changes, as <see cref="ILegacyNumbersService.SaveAsync"/> takes them.</summary>
    public IReadOnlyList<LegacyNumberSet> ToSave => [.. Changes.Select(c => new LegacyNumberSet(c.Store.StoreId, c.ToStore, c.ToRegion))];
}

public interface ILegacyNumbersService
{
    /// <summary>Every store with its legacy numbers, and the stores SPi cannot be asked about. Super User only.</summary>
    Task<LegacyNumbersView> LoadAsync(CancellationToken ct = default);

    /// <summary>What a list (CSV) would change, without saving anything. Super User only.</summary>
    Task<LegacyListCheck> CheckListAsync(string csv, CancellationToken ct = default);

    /// <summary>Saves stores' legacy numbers (from a checked list, or typed in). Super User only.</summary>
    Task<AdminResult> SaveAsync(IReadOnlyList<LegacyNumberSet> changes, CancellationToken ct = default);
}

internal sealed class LegacyNumbersService(IServiceProvider services) : ILegacyNumbersService
{
    // Resolved on first use, as the page's other services do.
    private IRosterDbContextFactory contexts => services.GetRequiredService<IRosterDbContextFactory>();
    private IStoreScope scope => services.GetRequiredService<IStoreScope>();

    public async Task<LegacyNumbersView> LoadAsync(CancellationToken ct = default)
    {
        scope.RequireSuperUser();
        var stores = await StoresAsync(ct);
        var map = SpiStoreMap.Build(stores.Select(s => new SpiStore(s.Code, s.LegacyStoreNumber, s.LegacyRegionNumber)));
        return new LegacyNumbersView(stores, map.Problems);
    }

    public async Task<LegacyListCheck> CheckListAsync(string csv, CancellationToken ct = default)
    {
        scope.RequireSuperUser();
        var list = LegacyStoreNumbers.Parse(csv);
        if (list.Error is not null) return new LegacyListCheck([], 0, 0, list.Problems, list.Error);
        var stores = (await StoresAsync(ct)).ToDictionary(s => s.Code, StringComparer.Ordinal);
        var changes = new List<LegacyNumberChange>();
        int unchanged = 0, notHere = 0;
        foreach (var line in list.Lines)
        {
            if (!stores.TryGetValue(line.StoreCode, out var store))
            {
                notHere++;
                continue;
            }
            var (number, region, _) = Normalise(store.Code, line.LegacyStoreNumber, line.LegacyRegionNumber);
            if (number == store.LegacyStoreNumber && region == store.LegacyRegionNumber) unchanged++;
            else changes.Add(new LegacyNumberChange(store, number, region));
        }
        return new LegacyListCheck(changes, unchanged, notHere, list.Problems);
    }

    public async Task<AdminResult> SaveAsync(IReadOnlyList<LegacyNumberSet> changes, CancellationToken ct = default)
    {
        scope.RequireSuperUser();
        if (changes.Count == 0) return AdminResult.Success;
        if (changes.Any(c => c.LegacyStoreNumber is <= 0 || c.LegacyRegionNumber is <= 0))
            return AdminResult.Fail("Legacy numbers are whole numbers above 0.");
        await using var db = contexts.Create();
        var ids = changes.Select(c => c.StoreId).Distinct().ToList();
        var stores = await db.Stores.Where(s => ids.Contains(s.Id)).ToDictionaryAsync(s => s.Id, ct);
        foreach (var change in changes)
        {
            if (!stores.TryGetValue(change.StoreId, out var store))
                return AdminResult.Fail("A store has been removed since the page opened: reload it.");
            var (number, region, error) = Normalise(store.Code, change.LegacyStoreNumber, change.LegacyRegionNumber);
            if (error is not null) return AdminResult.Fail(error);
            if (number is null && region is not null)
                return AdminResult.Fail($"{store.Code} has no number in its code: give it a legacy store number as well as the region.");
            store.LegacyStoreNumber = number;
            store.LegacyRegionNumber = region;
        }
        return await AdminDb.WriteAsync(() => db.SaveChangesAsync(ct));
    }

    /// <summary>
    /// What is kept: a number with its region joined on (501141) is region 501, store 141; a
    /// legacy number the same as the code's, with no region, is the default and kept as null; a
    /// region on its own means the code's number in that region. A joined number whose region is
    /// not the region given is refused.
    /// </summary>
    internal static (int? Store, int? Region, string? Error) Normalise(string code, int? store, int? region)
    {
        if (store is { } typed && typed >= 1000)
        {
            var (number, joined) = SpiQuery.SplitLegacy(typed);
            if (number == 0) return (null, null, $"{code}: {typed} has no store in its last three digits.");
            if (region is { } given && given != joined)
                return (null, null, $"{code}: {typed} is store {number} in region {joined}, but the region given is {given}.");
            (store, region) = (number, joined);
        }
        var own = SpiQuery.StoreNumberOf(code);
        store ??= region is null ? null : own;
        return region is null && store == own ? (null, null, null) : (store, region, null);
    }

    private async Task<List<LegacyNumberRow>> StoresAsync(CancellationToken ct)
    {
        await using var db = contexts.Create();
        var stores = await db.Stores.AsNoTracking()
            .Select(s => new LegacyNumberRow(s.Id, s.Code, s.Name, s.LegacyStoreNumber, s.LegacyRegionNumber))
            .ToListAsync(ct);
        return [.. stores.OrderBy(s => s.Code, StringComparer.Ordinal)];
    }
}
