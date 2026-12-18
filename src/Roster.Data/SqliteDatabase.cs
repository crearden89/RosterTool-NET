// New: a single-file SQLite database for trying the app on one computer that has no SQL
// Server (Roster:Data:Provider = Sqlite). SQL Server, built by the migrations, is the
// database the app is made for. SQLite has no migrations of its own, so this builds the
// tables from the model, as the unit tests do, then writes the reference rows the migrations
// insert (positions, load types, the Non-Op catalogue, tasks, settings) from Seed/ReferenceData,
// which a test keeps in step with the ReferenceData migration. A file an older version made
// is brought up to the model by adding the tables and columns it lacks (AddMissingAsync).

using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Roster.Data.Configurations;

namespace Roster.Data;

/// <param name="Created">True when the file's tables were made now.</param>
/// <param name="Added">What an older file was given: "table x" or "x.column".</param>
public sealed record SqliteReady(bool Created, IReadOnlyList<string> Added);

public static class SqliteDatabase
{
    /// <summary>
    /// Makes the file's tables and reference rows if they are missing; changes nothing that is
    /// there (ReferenceData writes a table only while it is empty). True when it made the
    /// tables. Use a system context.
    /// </summary>
    public static async Task<bool> EnsureReadyAsync(RosterDbContext db, CancellationToken cancellationToken = default) =>
        (await PrepareAsync(db, cancellationToken)).Created;

    /// <summary>
    /// <see cref="EnsureReadyAsync"/>, and for a file that was already there, the tables and
    /// columns added since the version that made it (see <see cref="AddMissingAsync"/>).
    /// </summary>
    public static async Task<SqliteReady> PrepareAsync(RosterDbContext db, CancellationToken cancellationToken = default)
    {
        if (db.Provider != DatabaseProvider.Sqlite)
            throw new InvalidOperationException("SqliteDatabase is for a SQLite database; SQL Server is built by the migrations.");

        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            // Write-ahead logging: the pages and the scheduled jobs can read while one of them writes.
            await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", cancellationToken);
            var created = await db.Database.EnsureCreatedAsync(cancellationToken);
            var added = created ? [] : await AddMissingOpenAsync(db, cancellationToken);
            await Seed.ReferenceData.EnsureAsync(db, cancellationToken);
            return new SqliteReady(created, added);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    /// <summary>
    /// Adds the tables and columns the model has and the file lacks, so a file made by an older
    /// version keeps its rows when the app gains a column (the job migrations do on SQL Server).
    /// It only ever adds: nothing is changed, dropped or rewritten, and running it again adds
    /// nothing. A new column must allow NULL or have a default, as SQLite requires.
    /// </summary>
    public static async Task<IReadOnlyList<string>> AddMissingAsync(RosterDbContext db, CancellationToken cancellationToken = default)
    {
        if (db.Provider != DatabaseProvider.Sqlite)
            throw new InvalidOperationException("SqliteDatabase is for a SQLite database; SQL Server is built by the migrations.");

        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            return await AddMissingOpenAsync(db, cancellationToken);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private static async Task<IReadOnlyList<string>> AddMissingOpenAsync(RosterDbContext db, CancellationToken cancellationToken)
    {
        var model = db.GetService<IDesignTimeModel>().Model;
        // Everything an empty database needs, as EnsureCreated would build it.
        var everything = db.GetService<IMigrationsModelDiffer>().GetDifferences(null, model.GetRelationalModel());
        var connection = db.Database.GetDbConnection();
        var tables = await NamesAsync(connection, "SELECT name FROM sqlite_master WHERE type = 'table'", cancellationToken);

        var operations = new List<MigrationOperation>();
        var added = new List<string>();
        foreach (var table in everything.OfType<CreateTableOperation>())
        {
            if (!tables.Contains(table.Name))
            {
                operations.Add(table);
                operations.AddRange(everything.OfType<CreateIndexOperation>().Where(i => i.Table == table.Name));
                added.Add($"table {table.Name}");
                continue;
            }
            // table_xinfo, not table_info: table_info leaves out generated columns (the 90% hours).
            var columns = await NamesAsync(
                connection, $"SELECT name FROM pragma_table_xinfo('{table.Name.Replace("'", "''", StringComparison.Ordinal)}')", cancellationToken);
            foreach (var column in table.Columns.Where(c => !columns.Contains(c.Name)))
            {
                var addable = column.ComputedColumnSql is not null
                    ? column.IsStored != true // SQLite adds a VIRTUAL generated column, never a STORED one
                    : column.IsNullable || column.DefaultValue is not null || column.DefaultValueSql is not null;
                if (!addable)
                    throw new InvalidOperationException(
                        $"The SQLite file is missing column {table.Name}.{column.Name}, which cannot be added to the rows already there. " +
                        "Start a new file: stop the app and move the old one aside.");
                operations.Add(column);
                added.Add($"{table.Name}.{column.Name}");
            }
        }
        if (operations.Count == 0) return added;

        foreach (var command in db.GetService<IMigrationsSqlGenerator>().Generate(operations, model))
            await db.Database.ExecuteSqlRawAsync(command.CommandText, cancellationToken);
        return added;
    }

    private static async Task<HashSet<string>> NamesAsync(DbConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) names.Add(reader.GetString(0));
        return names;
    }
}
