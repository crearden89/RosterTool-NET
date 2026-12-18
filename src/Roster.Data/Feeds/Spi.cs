// New (the TypeScript app only took files): reads the Benchmark and Actuals feeds straight
// from the SPi reporting views. It only ever runs a SELECT, with the signed-in Windows login,
// and turns the rows into the same CSV a file upload carries, so they go through exactly the
// same checks and the same import (IUploadIngest).

using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Roster.Engine.Core;

namespace Roster.Data.Feeds;

/// <summary>
/// Where to read the Benchmark and Actuals feeds from (section <c>Roster:Spi</c>). Nothing has a
/// default and nothing belongs in appsettings.json: the repository is public, so keep the
/// connection string and view names in user secrets (or environment variables).
/// </summary>
public sealed class SpiOptions
{
    public const string Section = "Roster:Spi";

    /// <summary>e.g. <c>Server=…;Database=…;Integrated Security=True</c>: your own Windows login, read-only use.</summary>
    public string? ConnectionString { get; set; }

    /// <summary>The view the Benchmark rows come from, as <c>schema.view</c>.</summary>
    public string? BenchmarkView { get; set; }

    /// <summary>The view the Actuals rows come from, as <c>schema.view</c>.</summary>
    public string? ActualsView { get; set; }

    /// <summary>
    /// Optional region numbers, comma-separated (e.g. "3" or "3,7"). Set it when the same store
    /// number exists in more than one region, so only your region's rows are read.
    /// </summary>
    public string? Regions { get; set; }

    /// <summary>How long one read may run before it is abandoned.</summary>
    public int CommandTimeoutSeconds { get; set; } = 120;

    /// <summary>The view for an upload type, or null for types SPi does not supply.</summary>
    public string? ViewFor(string type) => type switch
    {
        "benchmark" => BenchmarkView,
        "actuals" => ActualsView,
        _ => null,
    };

    /// <summary>True when there is a connection string and a view for <paramref name="type"/>.</summary>
    public bool IsConfigured(string type) =>
        !string.IsNullOrWhiteSpace(ConnectionString) && !string.IsNullOrWhiteSpace(ViewFor(type));

    /// <summary><see cref="Regions"/> as numbers (empty when not set).</summary>
    public IReadOnlyList<int> RegionNumbers()
    {
        if (string.IsNullOrWhiteSpace(Regions)) return [];
        var numbers = new List<int>();
        foreach (var part in Regions.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                throw new SpiException($"Roster:Spi:Regions should be region numbers separated by commas, not '{Regions}'.");
            numbers.Add(n);
        }
        return numbers.Distinct().Order().ToList();
    }
}

/// <summary>A problem reading from SPi that the person can act on (shown as is).</summary>
public sealed class SpiException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>One view column and the file header its values go under.</summary>
public sealed record SpiColumn(string ViewColumn, string FileHeader);

/// <summary>How one view maps onto one upload file.</summary>
/// <param name="StoreColumn">The view's store number column (e.g. 35, which the file calls G035).</param>
/// <param name="DateColumn">The view's day column (a SQL date).</param>
/// <param name="RegionColumn">The view's region number column, used only when regions are set.</param>
public sealed record SpiLayout(string Type, string StoreColumn, string DateColumn, string RegionColumn, IReadOnlyList<SpiColumn> Columns);

/// <summary>The two views' columns, under the headers the Benchmark and Actuals files use.</summary>
public static class SpiLayouts
{
    /// <summary>The benchmark (forecast) view: one row per store per day, hours at 100%.</summary>
    public static readonly SpiLayout Benchmark = new("benchmark", "StoreNo", "Date", "RegionNo",
    [
        new("StoreNo", BenchmarkColumns.StoreCode),
        new("Date", BenchmarkColumns.Date),
        new("Has_Sco", BenchmarkColumns.IsSco),
        new("Retail_Sales", BenchmarkColumns.SalesForecast),
        new("Total_Items", BenchmarkColumns.Items),
        new("Customer_Count", BenchmarkColumns.CustomerCount),
        new("LoadRunning_Hours", BenchmarkColumns.LoadRunning),
        new("Cleaning_Hours", BenchmarkColumns.Cleaning),
        new("Specials_Hours", BenchmarkColumns.Specials),
        new("LoadReset_Hours", BenchmarkColumns.Reset),
        new("AdminMgmt_Hours", BenchmarkColumns.Admin),
        new("Checkout_Hours", BenchmarkColumns.CheckoutHours),
        new("Employeecount", BenchmarkColumns.EmployeeCount),
        new("Is_Mhs", "Is_Mhs"),
        new("Has_Esl", "Has_Esl"),
        new("Has_Baler", "Has_Baler1"),
    ]);

    /// <summary>The actuals view: one row per store per day, with the payroll hours.</summary>
    public static readonly SpiLayout Actuals = new("actuals", "Store", "Period", "Region",
    [
        new("Store", ActualsColumns.StoreCode),
        new("Period", ActualsColumns.Date),
        new("Retail_Sales", ActualsColumns.ActualSales),
        new("Total_Items", ActualsColumns.ActualItems),
        new("Customer_Count", ActualsColumns.ActualCustomers),
        new("Kronos_Actual_Hours", ActualsColumns.UkgActualHours),
        .. ActualsColumns.HourCategories.Select(c => new SpiColumn(c, c)),
        new("Is_Mhs", "Is_Mhs"),
        new("Has_Esl", "Has_Esl"),
        new("Baler", "Baler"),
    ]);

    /// <summary>The layout for an upload type, or null when SPi does not supply it.</summary>
    public static SpiLayout? For(string type) => type switch
    {
        "benchmark" => Benchmark,
        "actuals" => Actuals,
        _ => null,
    };
}

/// <summary>The SELECT the reader runs, and the CSV it writes. Public so the tests can check both.</summary>
public static partial class SpiQuery
{
    /// <summary>SQL Server allows 2,100 parameters a command; stores are read in batches well under that.</summary>
    public const int StoresPerQuery = 1000;

    // One part of a name: a plain identifier, or one in [brackets] as SSMS writes it.
    [GeneratedRegex(@"^(?:[A-Za-z_][A-Za-z0-9_]*|\[[A-Za-z0-9_ \-]+\])\z")]
    private static partial Regex NamePart();

    /// <summary>
    /// <c>schema.view</c> (or <c>database.schema.view</c>) as <c>[schema].[view]</c>. Anything that
    /// is not a plain name is refused, so a setting can never add SQL of its own.
    /// </summary>
    public static string QuoteName(string name)
    {
        var parts = (name ?? "").Trim().Split('.');
        if (parts.Length > 3 || parts.Any(p => !NamePart().IsMatch(p.Trim())))
            throw new SpiException($"'{name}' is not a view name: expected schema.view, using letters, digits and underscores.");
        return string.Join(".", parts.Select(p => Quote(p.Trim().TrimStart('[').TrimEnd(']'))));
    }

    /// <summary>A column name in brackets (the layouts' names are plain identifiers).</summary>
    public static string Quote(string identifier) => $"[{identifier.Replace("]", "]]", StringComparison.Ordinal)}]";

    /// <summary>
    /// The layout's columns for <paramref name="storeCount"/> stores (parameters @s0…) over
    /// @from..@to inclusive, optionally limited to @r0… regions, in store then date order.
    /// </summary>
    public static string Select(SpiLayout layout, string view, int storeCount, int regionCount = 0)
    {
        if (storeCount < 1) throw new ArgumentOutOfRangeException(nameof(storeCount), "At least one store is needed.");
        var columns = string.Join(", ", layout.Columns.Select(c => Quote(c.ViewColumn)));
        var store = Quote(layout.StoreColumn);
        var date = Quote(layout.DateColumn);
        var sql = new StringBuilder()
            .Append("SELECT ").Append(columns)
            .Append(" FROM ").Append(QuoteName(view))
            .Append(" WHERE ").Append(date).Append(" >= @from AND ").Append(date).Append(" <= @to")
            .Append(" AND ").Append(store).Append(" IN (").Append(Parameters("@s", storeCount)).Append(')');
        if (regionCount > 0)
            sql.Append(" AND ").Append(Quote(layout.RegionColumn)).Append(" IN (").Append(Parameters("@r", regionCount)).Append(')');
        return sql.Append(" ORDER BY ").Append(store).Append(", ").Append(date).ToString();
    }

    private static string Parameters(string prefix, int count) =>
        string.Join(", ", Enumerable.Range(0, count).Select(i => prefix + i.ToString(CultureInfo.InvariantCulture)));

    /// <summary>The parameters <see cref="Select"/> expects.</summary>
    public static void AddParameters(
        DbCommand command, DateOnly from, DateOnly to, IReadOnlyList<int> stores, IReadOnlyList<int> regions)
    {
        Add(command, "@from", DbType.Date, from.ToDateTime(TimeOnly.MinValue));
        Add(command, "@to", DbType.Date, to.ToDateTime(TimeOnly.MinValue));
        for (var i = 0; i < stores.Count; i++) Add(command, "@s" + i.ToString(CultureInfo.InvariantCulture), DbType.Int32, stores[i]);
        for (var i = 0; i < regions.Count; i++) Add(command, "@r" + i.ToString(CultureInfo.InvariantCulture), DbType.Int32, regions[i]);
    }

    private static void Add(DbCommand command, string name, DbType type, object value)
    {
        var p = command.CreateParameter();
        p.ParameterName = name;
        p.DbType = type;
        p.Value = value;
        command.Parameters.Add(p);
    }

    /// <summary>
    /// The SPi store numbers of the app's stores: G035 is store 35. A code that no number turns
    /// back into (the way an upload's StoreID becomes a code) is left out, as no row could match it.
    /// </summary>
    public static IReadOnlyList<int> StoreNumbers(IEnumerable<string> storeCodes)
    {
        var numbers = new SortedSet<int>();
        foreach (var code in storeCodes)
        {
            var m = StoreCodePattern().Match(code);
            if (!m.Success || !int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) continue;
            if (StoreIds.FormatStoreId(n.ToString(CultureInfo.InvariantCulture)) == code) numbers.Add(n);
        }
        return [.. numbers];
    }

    [GeneratedRegex(@"^G([0-9]{1,9})\z")]
    private static partial Regex StoreCodePattern();

    /// <summary>The upload's file name in Recent uploads, e.g. "SPi benchmark 2026-03-02 to 2026-03-15".</summary>
    public static string FileName(string type, DateOnly from, DateOnly to) =>
        $"SPi {type} {from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} to {to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";

    /// <summary>The header line of the CSV for a layout.</summary>
    public static string Header(SpiLayout layout) => string.Join(",", layout.Columns.Select(c => Csv(c.FileHeader)));

    /// <summary>One data line: the record's columns in layout order.</summary>
    public static string Line(IDataRecord record) => string.Join(",", Cells(record));

    /// <summary>The record's columns as CSV cells, in layout order (store first, then the day).</summary>
    public static string[] Cells(IDataRecord record)
    {
        var cells = new string[record.FieldCount];
        for (var i = 0; i < cells.Length; i++) cells[i] = Cell(record.GetValue(i));
        return cells;
    }

    /// <summary>
    /// A value as an export writes it: numbers in invariant culture and in full (a SQL real keeps
    /// its own digits, not a widened double's), bits as 1/0, dates as yyyy-MM-dd, NULL as blank.
    /// </summary>
    public static string Cell(object? value) => value switch
    {
        null or DBNull => "",
        bool b => b ? "1" : "0",
        DateTime d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTimeOffset d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        float f => f.ToString("R", CultureInfo.InvariantCulture),
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        IFormattable n => n.ToString(null, CultureInfo.InvariantCulture),
        _ => Csv(Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""),
    };

    private static string Csv(string s) =>
        s.IndexOfAny([',', '"', '\r', '\n']) < 0 ? s : $"\"{s.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
}

/// <summary>What one read returned: the rows as CSV, ready for the upload checks.</summary>
/// <param name="FileName">What Recent uploads calls it, e.g. "SPi actuals 2026-03-02 to 2026-03-08".</param>
/// <param name="RepeatedDays">
/// Store-days that came back more than once: usually a store number another region uses too
/// (see <see cref="SpiOptions.Regions"/>). The upload checks reject those rows.
/// </param>
public sealed record SpiExtract(string Csv, string FileName, int Rows, int RepeatedDays = 0);

/// <summary>Reads the Benchmark and Actuals rows from SPi (read-only).</summary>
public interface ISpiReader
{
    /// <summary>True when SPi is set up for this upload type (a connection string and its view).</summary>
    bool IsConfigured(string type);

    /// <summary>
    /// The view's rows for these store numbers from <paramref name="from"/> to <paramref name="to"/>
    /// (both included), as the CSV the matching upload takes. Throws <see cref="SpiException"/>
    /// for a setting that is wrong.
    /// </summary>
    Task<SpiExtract> ReadAsync(string type, DateOnly from, DateOnly to, IReadOnlyCollection<int> storeNumbers, CancellationToken ct = default);
}

internal sealed class SpiReader(IOptions<SpiOptions> options) : ISpiReader
{
    public bool IsConfigured(string type) => SpiLayouts.For(type) is not null && options.Value.IsConfigured(type);

    public async Task<SpiExtract> ReadAsync(
        string type, DateOnly from, DateOnly to, IReadOnlyCollection<int> storeNumbers, CancellationToken ct = default)
    {
        var settings = options.Value;
        var layout = SpiLayouts.For(type) ?? throw new SpiException($"SPi does not supply {type} rows.");
        if (!settings.IsConfigured(type))
            throw new SpiException($"SPi is not set up for {type}: set Roster:Spi:ConnectionString and the view name.");
        var view = settings.ViewFor(type)!;
        var regions = settings.RegionNumbers();
        SpiQuery.QuoteName(view); // a bad name fails before connecting

        var csv = new StringBuilder(SpiQuery.Header(layout)).Append("\r\n");
        var rows = 0;
        var days = new Dictionary<(string Store, string Date), int>();
        await using var connection = new SqlConnection(settings.ConnectionString);
        await connection.OpenAsync(ct);
        foreach (var batch in storeNumbers.Distinct().Order().Chunk(SpiQuery.StoresPerQuery))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = SpiQuery.Select(layout, view, batch.Length, regions.Count);
            command.CommandTimeout = Math.Max(1, settings.CommandTimeoutSeconds);
            SpiQuery.AddParameters(command, from, to, batch, regions);
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
            while (await reader.ReadAsync(ct))
            {
                var cells = SpiQuery.Cells(reader);
                csv.AppendJoin(',', cells).Append("\r\n");
                rows++;
                var day = (cells[0], cells[1]); // every layout starts with the store and the day
                days[day] = days.GetValueOrDefault(day) + 1;
            }
        }
        return new SpiExtract(csv.ToString(), SpiQuery.FileName(type, from, to), rows, days.Values.Count(n => n > 1));
    }
}
