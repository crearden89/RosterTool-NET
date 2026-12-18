// Port of src/app/(app)/admin/uploads/page.tsx (its reads) and src/app/api/uploads/[type]/route.ts,
// which the Uploader called over HTTP; the Blazor page calls the same pipeline in-process
// (Roster.Data.Feeds.IUploadIngest, the port of lib/csv/ingest).

using Microsoft.EntityFrameworkCore;
using Roster.Data;
using Roster.Data.Entities;
using Roster.Data.Feeds;
using Roster.Data.Scope;
using Roster.Engine.Core;
using Roster.Web.Features.Admin.Shared;

namespace Roster.Web.Features.Admin.Uploads;

public sealed record UploadBatchRow(
    Guid Id, string Type, string Filename, DateTimeOffset UploadedAt, int TotalRows, int AcceptedRows, int RejectedRows,
    IReadOnlyList<UploadRowError> Errors);

/// <param name="ExpectedStores">Stores already trading (opening date on or before today): those expected in uploads.</param>
public sealed record UploadsView(IReadOnlyList<UploadBatchRow> Batches, int ExpectedStores)
{
    /// <summary>New: the legacy regions the stores here are in (Store Attributes), to choose from for a POS file.</summary>
    public IReadOnlyList<int> LegacyRegions { get; init; } = [];
}

/// <summary>What the upload API answered (the Uploader's UploadResult): a validation, a commit, or an error.</summary>
public sealed record UploadOutcome
{
    public int TotalRows { get; init; }
    public int ValidCount { get; init; }
    public IReadOnlyList<RowError> Errors { get; init; } = [];
    public IReadOnlyList<string> FileErrors { get; init; } = [];
    public bool Committed { get; init; }
    public int? AcceptedRows { get; init; }
    public int? DuplicatesCollapsed { get; init; }
    public int? CreatedRows { get; init; }
    public int? UpdatedRows { get; init; }
    public IReadOnlyList<PosDerivationReport>? PosReports { get; init; }

    /// <summary>New: rows of a national export for stores (or people) not set up here, left out.</summary>
    public int Skipped { get; init; }

    /// <summary>New: things to put right that did not stop the rest loading.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    public string? Error { get; init; }

    public static UploadOutcome Failed(string error) => new() { Error = error };

    public static UploadOutcome From(IngestValidation v) => v switch
    {
        IngestCommit c => new UploadOutcome
        {
            TotalRows = c.TotalRows,
            ValidCount = c.ValidCount,
            Errors = c.Errors,
            FileErrors = c.FileErrors,
            DuplicatesCollapsed = c.DuplicatesCollapsed,
            Committed = c.Committed,
            AcceptedRows = c.AcceptedRows,
            CreatedRows = c.CreatedRows,
            UpdatedRows = c.UpdatedRows,
            PosReports = c.PosReports,
            Skipped = c.Skipped,
            Notes = c.Notes ?? [],
        },
        _ => new UploadOutcome
        {
            TotalRows = v.TotalRows,
            ValidCount = v.ValidCount,
            Errors = v.Errors,
            FileErrors = v.FileErrors,
            DuplicatesCollapsed = v.DuplicatesCollapsed,
            Skipped = v.Skipped,
            Notes = v.Notes ?? [],
        },
    };
}

/// <summary>
/// What a read from SPi returned: the rows as the matching file's CSV (checked and imported
/// exactly like an uploaded file), or why there are none.
/// </summary>
public sealed record SpiRead
{
    public string? Csv { get; init; }
    public string? FileName { get; init; }
    public int Rows { get; init; }
    public int Stores { get; init; }

    /// <summary>Store-days that came back more than once (usually a store number two regions share).</summary>
    public int RepeatedDays { get; init; }

    /// <summary>Stores whose legacy number came back from more than one region.</summary>
    public IReadOnlyList<SpiSharedStore> SharedStores { get; init; } = [];

    /// <summary>Stores that cannot be read (a legacy number clash, or no number), and why.</summary>
    public IReadOnlyList<string> Problems { get; init; } = [];

    public string? Error { get; init; }

    public static SpiRead Failed(string error) => new() { Error = error };
}

/// <summary>What "Update from SPi" did, part by part, or why it could not run.</summary>
public sealed record SpiUpdateView(IReadOnlyList<SpiUpdateStep> Steps, IReadOnlyList<string> Notes, string? Error = null)
{
    public static SpiUpdateView Failed(string error) => new([], [], error);
}

public interface IUploadsService
{
    /// <summary>The last 20 batches and the number of stores expected in uploads.</summary>
    Task<UploadsView> LoadAsync(CancellationToken ct = default);

    /// <summary>
    /// POST /api/uploads/[type]: validate (mode "validate") or import (mode "commit") a
    /// file. Super User only. Leave Liability carries the pay period it belongs to; a POS file
    /// that names stores by Store_Region carries the legacy region chosen for it.
    /// </summary>
    Task<UploadOutcome> SendAsync(
        string type, string mode, bool acceptPartial, string? periodEnd, string text, string filename,
        int? legacyRegion = null, CancellationToken ct = default);

    /// <summary>True when this upload type can be read from SPi (Roster:Spi is set for it).</summary>
    bool SpiAvailable(string type);

    /// <summary>
    /// Read a Benchmark or Actuals type from SPi for every store set up here, from
    /// <paramref name="from"/> to <paramref name="to"/> (both included). Nothing is written:
    /// the rows come back as CSV for <see cref="SendAsync"/> to check and import. Super User only.
    /// </summary>
    Task<SpiRead> ReadFromSpiAsync(string type, DateOnly from, DateOnly to, CancellationToken ct = default);

    /// <summary>True when "Update from SPi" can run (SPi is set up for Benchmark, Actuals or both).</summary>
    bool SpiUpdateAvailable { get; }

    /// <summary>
    /// Brings Benchmark and Actuals up to date with SPi in one go, importing only what is new or
    /// changed (see <see cref="ISpiUpdater"/>). Super User only.
    /// </summary>
    Task<SpiUpdateView> UpdateFromSpiAsync(CancellationToken ct = default);
}

internal sealed class UploadsService(IServiceProvider services, TimeProvider clock) : IUploadsService
{
    // Resolved on first use, not when the page is built: a page opened with no database
    // reachable then shows its empty state (AdminLoad) instead of failing.
    private IRosterDbContextFactory contexts => services.GetRequiredService<IRosterDbContextFactory>();
    private IStoreScope scope => services.GetRequiredService<IStoreScope>();
    private IUploadIngest ingest => services.GetRequiredService<IUploadIngest>();
    private ISpiReader? spi => services.GetService<ISpiReader>();
    private ISpiUpdater? updater => services.GetService<ISpiUpdater>();

    /// <summary>The most days one read from SPi may cover (a year, plus a leap day).</summary>
    public const int MaxSpiDays = 366;

    public async Task<UploadsView> LoadAsync(CancellationToken ct = default)
    {
        scope.RequireSuperUser();
        var today = Dates.TodayAu(clock.GetUtcNow());
        await using var db = contexts.Create();
        var batches = await db.UploadBatches.AsNoTracking()
            .OrderByDescending(b => b.UploadedAt)
            .Take(20)
            .ToListAsync(ct);
        // Stores expected to appear in uploads = those already trading (opening date on
        // or before today). Stores opening later aren't expected yet.
        var expected = await db.StoreAttributes.AsNoTracking().CountAsync(a => a.OpeningDate != null && a.OpeningDate <= today, ct);
        var regions = await db.Stores.AsNoTracking()
            .Where(s => s.LegacyRegionNumber != null)
            .Select(s => s.LegacyRegionNumber!.Value)
            .Distinct()
            .ToListAsync(ct);
        return new UploadsView(
            batches.Select(b => new UploadBatchRow(b.Id, b.Type, b.Filename, b.UploadedAt, b.TotalRows, b.AcceptedRows, b.RejectedRows, b.ErrorReport)).ToList(),
            expected)
        {
            LegacyRegions = [.. regions.Order()],
        };
    }

    public async Task<UploadOutcome> SendAsync(
        string type, string mode, bool acceptPartial, string? periodEnd, string text, string filename,
        int? legacyRegion = null, CancellationToken ct = default)
    {
        if (!scope.HasTier(Tier.SuperUser) || scope.User is not { } user) return UploadOutcome.Failed("Not authorised");
        if (!FeedTypes.Uploads.Contains(type)) return UploadOutcome.Failed($"Unknown upload type '{type}'");
        try
        {
            var options = new UploadOptions(string.IsNullOrEmpty(periodEnd) ? null : periodEnd, legacyRegion);
            if (mode == "commit")
                return UploadOutcome.From(await ingest.CommitUploadAsync(type, text, filename, user.Id, acceptPartial, options, ct));
            return UploadOutcome.From(await ingest.ValidateUploadAsync(type, text, options, ct));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return UploadOutcome.Failed(string.IsNullOrEmpty(e.Message) ? "Upload failed" : e.Message);
        }
    }

    public bool SpiAvailable(string type) => spi?.IsConfigured(type) ?? false;

    public async Task<SpiRead> ReadFromSpiAsync(string type, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        if (!scope.HasTier(Tier.SuperUser)) return SpiRead.Failed("Not authorised");
        var label = Roster.Engine.Core.UploadTypes.Labels.TryGetValue(type, out var l) ? l : type;
        if (spi is not { } reader || !reader.IsConfigured(type)) return SpiRead.Failed($"SPi is not set up for {label}.");
        if (to < from) return SpiRead.Failed("The 'To' date is before the 'From' date.");
        if (to.DayNumber - from.DayNumber + 1 > MaxSpiDays)
            return SpiRead.Failed($"Read at most {MaxSpiDays} days at a time.");
        if (type == FeedTypes.Benchmark && to.DayNumber - from.DayNumber != 13)
            return SpiRead.Failed("A benchmark covers one fortnight: read 14 days, as a benchmark file carries.");
        try
        {
            var map = await StoreMapAsync(ct);
            if (map.StoreNumbers.Count == 0)
                return SpiRead.Failed("There are no stores to read: add your stores under Store Attributes first.") with { Problems = map.Problems };
            var extract = await reader.ReadAsync(type, from, to, map, ct);
            return new SpiRead
            {
                Csv = extract.Csv, FileName = extract.FileName, Rows = extract.Rows, Stores = map.Stores.Count,
                RepeatedDays = extract.RepeatedDays, SharedStores = extract.SharedStores, Problems = map.Problems,
            };
        }
        catch (SpiException e)
        {
            return SpiRead.Failed(e.Message);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return SpiRead.Failed($"Could not read from SPi: {e.Message}");
        }
    }

    // Each store as SPi knows it: its legacy number, which is the one in its code unless set.
    private async Task<SpiStoreMap> StoreMapAsync(CancellationToken ct)
    {
        await using var db = contexts.Create();
        var stores = await db.Stores.AsNoTracking()
            .Select(s => new { s.Code, s.LegacyStoreNumber, s.LegacyRegionNumber })
            .ToListAsync(ct);
        return SpiStoreMap.Build(stores.Select(s => new SpiStore(s.Code, s.LegacyStoreNumber, s.LegacyRegionNumber)));
    }

    public bool SpiUpdateAvailable => updater?.IsConfigured ?? false;

    public async Task<SpiUpdateView> UpdateFromSpiAsync(CancellationToken ct = default)
    {
        if (!scope.HasTier(Tier.SuperUser) || scope.User is not { } user) return SpiUpdateView.Failed("Not authorised");
        if (updater is not { IsConfigured: true } run) return SpiUpdateView.Failed("SPi is not set up: see the README.");
        try
        {
            var result = await run.UpdateAsync(user.Id, ct);
            return new SpiUpdateView(result.Steps, result.Notes);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return SpiUpdateView.Failed($"Could not update from SPi: {e.Message}");
        }
    }
}

public sealed class UploadsModule : IFeatureModule
{
    public void Register(IServiceCollection services, IConfiguration configuration) =>
        services.AddScoped<IUploadsService, UploadsService>();
}
