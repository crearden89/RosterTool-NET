// New: a single-file SQLite database for trying the app on one computer that has no SQL
// Server (Roster:Data:Provider = Sqlite). SQL Server, built by the migrations, is the
// database the app is made for. SQLite has no migrations of its own, so this builds the
// tables from the model, as the unit tests do, then writes the reference rows the migrations
// insert (positions, load types, the Non-Op catalogue, tasks, settings) from Seed/ReferenceData,
// which a test keeps in step with the ReferenceData migration.

using Microsoft.EntityFrameworkCore;
using Roster.Data.Configurations;

namespace Roster.Data;

public static class SqliteDatabase
{
    /// <summary>
    /// Makes the file's tables and reference rows if they are missing; changes nothing that is
    /// there (ReferenceData writes a table only while it is empty). True when it made the
    /// tables. Use a system context.
    /// </summary>
    public static async Task<bool> EnsureReadyAsync(RosterDbContext db, CancellationToken cancellationToken = default)
    {
        if (db.Provider != DatabaseProvider.Sqlite)
            throw new InvalidOperationException("SqliteDatabase is for a SQLite database; SQL Server is built by the migrations.");

        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            // Write-ahead logging: the pages and the scheduled jobs can read while one of them writes.
            await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", cancellationToken);
            var created = await db.Database.EnsureCreatedAsync(cancellationToken);
            await Seed.ReferenceData.EnsureAsync(db, cancellationToken);
            return created;
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }
}
