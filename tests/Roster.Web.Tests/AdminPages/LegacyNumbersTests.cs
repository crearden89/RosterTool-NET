// New: Store Attributes' legacy store numbers (SPi reports by them; the stores here have AHEAD
// numbers, mostly the same). Checking a list changes nothing; applying it, or numbers typed in,
// saves only what differs from "the number in the store's code". Every store here is invented.

using Microsoft.EntityFrameworkCore;
using Roster.Data.Entities;
using Roster.Data.Scope;
using Roster.Web.Features.Admin.Shared;
using Roster.Web.Features.Admin.StoreAttributes;

namespace Roster.Web.Tests.AdminPages;

public sealed class LegacyNumbersTests : IDisposable
{
    private readonly AdminTestDb _db = new();

    public void Dispose() => _db.Dispose();

    private LegacyNumbersService Service => new(_db.Services);

    private (int? Store, int? Region) Saved(string code)
    {
        using var db = _db.System();
        var store = db.Stores.AsNoTracking().Single(s => s.Code == code);
        return (store.LegacyStoreNumber, store.LegacyRegionNumber);
    }

    [Fact]
    public async Task Only_a_super_user_may_see_or_change_legacy_numbers()
    {
        var (_, stores) = _db.Organisation("G035");
        _db.SignInAs(new ScopedUser(Guid.NewGuid(), "store.manager", Tier.Store, stores[0], null, null, null));

        await Assert.ThrowsAsync<SuperUserRequiredException>(() => Service.LoadAsync());
        await Assert.ThrowsAsync<SuperUserRequiredException>(() => Service.CheckListAsync("StoreID,LegacyStoreNo\nG035,77"));
        await Assert.ThrowsAsync<SuperUserRequiredException>(() => Service.SaveAsync([new LegacyNumberSet(stores[0], 77, null)]));
    }

    [Fact]
    public async Task Every_store_is_listed_with_its_number_and_the_clashes_are_named()
    {
        _db.Organisation("G512", "G035", "G077");
        using (var db = _db.System())
        {
            db.Stores.Single(s => s.Code == "G512").LegacyStoreNumber = 77; // takes G077's default
            db.SaveChanges();
        }

        var view = await Service.LoadAsync();

        Assert.Equal(["G035", "G077", "G512"], view.Stores.Select(s => s.Code));
        Assert.Equal((77, 512), (view.Stores[2].LegacyStoreNumber, view.Stores[2].CodeNumber));
        Assert.Contains("G077", Assert.Single(view.Problems));
    }

    [Fact]
    public async Task Checking_a_list_says_what_would_change_and_saves_nothing()
    {
        _db.Organisation("G035", "G512", "G600");
        var csv = "StoreID,LegacyStoreNo,LegacyRegionNo\n" +
                  "G035,35,\n" +      // the number in its code: nothing to do
                  "G512,77,\n" +      // differs
                  "G600,600,4\n" +    // same number, but in region 4
                  "G999,99,\n" +      // not set up here
                  "G777,seven,\n";    // not a number

        var check = await Service.CheckListAsync(csv);

        Assert.Null(check.Error);
        Assert.Equal((1, 1), (check.Unchanged, check.NotHere));
        Assert.Equal(
            [("G512", (int?)77, (int?)null), ("G600", 600, 4)],
            check.Changes.Select(c => (c.Store.Code, c.ToStore, c.ToRegion)));
        Assert.Contains("seven", Assert.Single(check.Problems));
        Assert.Equal((null, null), Saved("G512"));
    }

    [Fact]
    public async Task A_list_without_the_columns_is_refused_whole()
    {
        _db.Organisation("G035");

        var check = await Service.CheckListAsync("Name,Number\nNorthside,77");

        Assert.Contains("LegacyStoreNo", check.Error);
        Assert.Empty(check.Changes);
    }

    [Fact]
    public async Task Applying_a_checked_list_saves_its_changes()
    {
        _db.Organisation("G035", "G512", "G600");
        var check = await Service.CheckListAsync("StoreID,LegacyStoreNo,LegacyRegionNo\nG512,77,\nG600,600,4");

        Assert.True((await Service.SaveAsync(check.ToSave)).Ok);

        Assert.Equal((77, null), Saved("G512"));
        Assert.Equal((600, 4), Saved("G600"));
        Assert.Equal((null, null), Saved("G035"));
        var again = await Service.CheckListAsync("StoreID,LegacyStoreNo,LegacyRegionNo\nG512,77,\nG600,600,4");
        Assert.Equal((0, 2), (again.Changes.Count, again.Unchanged));
    }

    [Fact]
    public async Task Typed_numbers_keep_only_what_differs_from_the_code()
    {
        var (_, stores) = _db.Organisation("G035", "G512", "G600", "G700");
        using (var db = _db.System())
        {
            db.Stores.Single(s => s.Code == "G700").LegacyStoreNumber = 70;
            db.SaveChanges();
        }

        var result = await Service.SaveAsync(
        [
            new LegacyNumberSet(stores[0], 35, null),   // its own number: stays "as its code"
            new LegacyNumberSet(stores[1], 77, null),
            new LegacyNumberSet(stores[2], null, 4),    // a region alone: its own number, in that region
            new LegacyNumberSet(stores[3], null, null), // cleared: back to its own number
        ]);

        Assert.True(result.Ok);
        Assert.Equal((null, null), Saved("G035"));
        Assert.Equal((77, null), Saved("G512"));
        Assert.Equal((600, 4), Saved("G600"));
        Assert.Equal((null, null), Saved("G700"));
    }

    [Fact]
    public async Task A_typed_number_with_its_region_joined_on_is_split()
    {
        var (_, stores) = _db.Organisation("G512", "G513");

        Assert.True((await Service.SaveAsync([new LegacyNumberSet(stores[0], 501141, null)])).Ok);
        Assert.Equal((141, 501), Saved("G512"));

        var clash = await Service.SaveAsync([new LegacyNumberSet(stores[1], 501142, 502)]);
        Assert.False(clash.Ok);
        Assert.Contains("region 501", clash.Error);
        Assert.Equal((null, null), Saved("G513"));
    }

    [Fact]
    public async Task A_list_of_joined_numbers_is_checked_and_applied()
    {
        _db.Organisation("G512", "G513");
        var check = await Service.CheckListAsync("Store,Store Number\nG512,501141\nG513,502-142");

        Assert.Equal([("G512", (int?)141, (int?)501), ("G513", 142, 502)], check.Changes.Select(c => (c.Store.Code, c.ToStore, c.ToRegion)));
        Assert.True((await Service.SaveAsync(check.ToSave)).Ok);
        Assert.Equal((142, 502), Saved("G513"));
    }

    [Fact]
    public async Task A_number_below_one_is_refused()
    {
        var (_, stores) = _db.Organisation("G035");

        var result = await Service.SaveAsync([new LegacyNumberSet(stores[0], 0, null)]);

        Assert.False(result.Ok);
        Assert.Equal((null, null), Saved("G035"));
    }

    [Fact]
    public async Task A_region_alone_on_a_store_with_no_number_in_its_code_is_refused()
    {
        var (_, stores) = _db.Organisation("TEST1");

        var result = await Service.SaveAsync([new LegacyNumberSet(stores[0], null, 4)]);

        Assert.False(result.Ok);
        Assert.Contains("TEST1", result.Error);
    }
}
