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
public sealed partial class SpiOptions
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

    /// <summary>
    /// Why the connection string cannot work as written, saying what to change, or null when it
    /// looks right. It catches the usual slips before SQL Server's vaguer "error: 25 - Connection
    /// string is not valid": a placeholder left in, a name copied from SSMS's Object Explorer, two
    /// backslashes, or a port after a colon.
    /// </summary>
    public string? ConnectionProblem()
    {
        const string Shape = "It should look like Server=SERVERNAME;Database=DATABASENAME;Integrated Security=True";
        if (string.IsNullOrWhiteSpace(ConnectionString)) return $"Roster:Spi:ConnectionString is not set. {Shape}.";
        SqlConnectionStringBuilder builder;
        try
        {
            builder = new SqlConnectionStringBuilder(ConnectionString);
        }
        catch (Exception e) when (e is ArgumentException or FormatException or InvalidOperationException)
        {
            return $"Roster:Spi:ConnectionString is not a connection string ({e.Message}). {Shape}.";
        }
        var server = (builder.DataSource ?? "").Trim();
        var database = (builder.InitialCatalog ?? "").Trim();
        if (server.Length == 0) return $"Roster:Spi:ConnectionString has no Server=. {Shape}.";
        if (server.IndexOfAny(['<', '>']) >= 0 || database.IndexOfAny(['<', '>']) >= 0)
            return "Roster:Spi:ConnectionString still has the <...> placeholders: put the real names in place of them, without the brackets.";
        var pipe = server.StartsWith("np:", StringComparison.OrdinalIgnoreCase);
        var localDb = server.StartsWith("(localdb)", StringComparison.OrdinalIgnoreCase);
        if (!localDb && (server.Contains('(') || server.Contains(" - ", StringComparison.Ordinal)))
            return $"The server '{server}' looks copied from SSMS's Object Explorer. Use only the name in the Server name box of SSMS's Connect window, without the '(SQL Server ...)' part.";
        if (!pipe && server.Contains(@"\\", StringComparison.Ordinal))
            return $@"The server '{server}' has two backslashes together. A named instance takes one: SERVER\INSTANCE.";
        if (!pipe && ColonProblem(server) is { } colon) return colon;
        if (!pipe && server.Any(char.IsWhiteSpace))
            return $"The server '{server}' has a space in it, which a server name never has. Use the name in the Server name box of SSMS's Connect window.";
        if (database.Length == 0) return $"Roster:Spi:ConnectionString has no Database= (the database the views are in). {Shape}.";
        return null;
    }

    // A server name never has a colon past its protocol (tcp:): a port goes after a comma, and an
    // address and a name are one or the other ("10.0.0.5:SERVERNAME,1435" is both).
    private static string? ColonProblem(string server)
    {
        var bare = ProtocolPrefix().Replace(server, "");
        if (!bare.Contains(':') || bare.StartsWith('[')) return null; // [IPv6] addresses have colons
        var comma = bare.IndexOf(',');
        var host = comma < 0 ? bare : bare[..comma];
        var port = comma < 0 ? null : bare[(comma + 1)..].Trim();
        var pieces = host.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (pieces.Length == 2 && port is null && pieces[1].All(char.IsAsciiDigit))
            return $"The server '{server}' gives its port after a colon. SQL Server wants a comma: {pieces[0]},{pieces[1]}.";
        var choices = pieces.Select(p => port is null ? p : $"{p},{port}");
        return $"The server '{server}' has a colon in it, which a server name never has: it looks like an address and a name " +
               $"together. Use one of them, with the port after a comma: {string.Join(" or ", choices)}.";
    }

    [GeneratedRegex(@"^(?:tcp|np|lpc|admin):", RegexOptions.IgnoreCase)]
    private static partial Regex ProtocolPrefix();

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
    /// The layout's columns, then the region (which tells apart two regions' stores with one legacy
    /// number), for <paramref name="storeCount"/> legacy store numbers (parameters @s0…) over
    /// @from..@to inclusive, optionally limited to @r0… regions, in store then date order. The
    /// store column is matched on its last three digits, so a view that writes region and store
    /// joined (501141) is read as well as one that writes the store alone (141).
    /// </summary>
    public static string Select(SpiLayout layout, string view, int storeCount, int regionCount = 0)
    {
        if (storeCount < 1) throw new ArgumentOutOfRangeException(nameof(storeCount), "At least one store is needed.");
        var columns = string.Join(", ", layout.Columns.Select(c => Quote(c.ViewColumn)).Append(Quote(layout.RegionColumn)));
        var store = Quote(layout.StoreColumn);
        var date = Quote(layout.DateColumn);
        var sql = new StringBuilder()
            .Append("SELECT ").Append(columns)
            .Append(" FROM ").Append(QuoteName(view))
            .Append(" WHERE ").Append(date).Append(" >= @from AND ").Append(date).Append(" <= @to")
            .Append(" AND (").Append(store).Append(" % 1000) IN (").Append(Parameters("@s", storeCount)).Append(')');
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
    /// The store numbers in the app's store codes: G035 is 35. A code that no number turns back
    /// into (the way an upload's StoreID becomes a code) is left out, as no row could match it.
    /// </summary>
    public static IReadOnlyList<int> StoreNumbers(IEnumerable<string> storeCodes) =>
        [.. storeCodes.Select(StoreNumberOf).OfType<int>().Distinct().Order()];

    /// <summary>
    /// A legacy store number as written: the store alone (141), or its region and store joined
    /// (501141 is store 141 in region 501: the last three digits are the store).
    /// </summary>
    public static (int Store, int? Region) SplitLegacy(int number) =>
        number >= 1000 ? (number % 1000, number / 1000) : (number, null);

    /// <summary>The number in a store code (G035 is 35), or null when the code is not "G" and a number.</summary>
    public static int? StoreNumberOf(string code)
    {
        var m = StoreCodePattern().Match(code);
        if (!m.Success || !int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return null;
        return StoreIds.FormatStoreId(n.ToString(CultureInfo.InvariantCulture)) == code ? n : null;
    }

    /// <summary>A store or region number as a view holds it (any whole number, or its text), else null.</summary>
    public static int? Number(object? value)
    {
        try
        {
            return value switch
            {
                null or DBNull => null,
                string text => int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null,
                IConvertible number when Convert.ToDecimal(number, CultureInfo.InvariantCulture) is var d && d == decimal.Truncate(d) =>
                    Convert.ToInt32(d, CultureInfo.InvariantCulture),
                _ => null,
            };
        }
        catch (Exception e) when (e is OverflowException or InvalidCastException or FormatException)
        {
            return null;
        }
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

    /// <summary>A whole file: the layout's header, then the lines.</summary>
    public static string Csv(SpiLayout layout, IEnumerable<string[]> lines)
    {
        var csv = new StringBuilder(Header(layout)).Append("\r\n");
        foreach (var line in lines) csv.AppendJoin(',', line).Append("\r\n");
        return csv.ToString();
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

/// <summary>
/// What one read returned: its rows as the matching file's CSV lines, with each row's StoreID
/// already the app's store code (the legacy number translated through <see cref="SpiStoreMap"/>).
/// </summary>
public sealed record SpiExtract(string Type, DateOnly From, DateOnly To, IReadOnlyList<string[]> Lines)
{
    /// <summary>Rows of another region's store that shares a legacy number with one here: left out.</summary>
    public int OtherRegionRows { get; init; }

    /// <summary>The app's stores whose legacy number came back from more than one region.</summary>
    public IReadOnlyList<SpiSharedStore> SharedStores { get; init; } = [];

    public int Rows => Lines.Count;

    /// <summary>What Recent uploads calls it, e.g. "SPi actuals 2026-03-02 to 2026-03-08".</summary>
    public string FileName => SpiQuery.FileName(Type, From, To);

    /// <summary>The rows as the file the upload checks take.</summary>
    public string Csv => SpiQuery.Csv(SpiLayouts.For(Type)!, Lines);

    /// <summary>Store-days that came back more than once (the upload checks reject those rows).</summary>
    public int RepeatedDays => Lines.GroupBy(l => (l[0], l[1])).Count(g => g.Count() > 1);

    /// <summary>The stores (codes) the rows are for.</summary>
    public IReadOnlySet<string> Stores => Lines.Select(l => l[0]).ToHashSet(StringComparer.Ordinal);

    /// <summary>Only these rows, by their 1-based number in <see cref="Lines"/> (as the checks number them).</summary>
    public SpiExtract Keep(IEnumerable<int> rows)
    {
        var keep = rows.ToHashSet();
        return this with { Lines = [.. Lines.Where((_, i) => keep.Contains(i + 1))] };
    }
}

/// <summary>One of the app's stores whose legacy number came back from more than one region.</summary>
public sealed record SpiSharedStore(string Code, int LegacyStoreNumber, IReadOnlyList<int> Regions);

/// <summary>One of the app's stores, as SPi knows it.</summary>
/// <param name="Code">The store's code here (an AHEAD number, e.g. G035).</param>
/// <param name="LegacyStoreNumber">Its legacy number when that differs from the one in its code.</param>
/// <param name="LegacyRegionNumber">Its legacy region, where another region uses the same legacy number.</param>
public sealed record SpiStore(string Code, int? LegacyStoreNumber = null, int? LegacyRegionNumber = null);

/// <summary>
/// Which legacy store number (and region) each of the app's stores is in SPi. SPi reports by the
/// legacy numbers; the stores here have AHEAD codes, which are mostly the same number. A store
/// with no legacy number set is the number in its code (G035 is 35) in any region; one that is
/// set wins over another store's default, and a clash is reported, never guessed.
/// </summary>
public sealed class SpiStoreMap
{
    private readonly Dictionary<(int Region, int Store), string> _inRegion = [];
    private readonly Dictionary<int, string> _anyRegion = [];
    private readonly Dictionary<string, int> _numbers = new(StringComparer.Ordinal);
    private readonly List<string> _problems = [];

    private SpiStoreMap() { }

    /// <summary>The legacy store numbers to ask SPi for.</summary>
    public IReadOnlyList<int> StoreNumbers => [.. _inRegion.Keys.Select(k => k.Store).Concat(_anyRegion.Keys).Distinct().Order()];

    /// <summary>The stores that will be read (codes).</summary>
    public IReadOnlyCollection<string> Stores => _numbers.Keys;

    /// <summary>Stores that cannot be read, and why (for the person to fix).</summary>
    public IReadOnlyList<string> Problems => _problems;

    /// <summary>A store's legacy number, when it will be read.</summary>
    public int? LegacyNumberOf(string code) => _numbers.TryGetValue(code, out var n) ? n : null;

    /// <summary>The app's store for an SPi row (its region and legacy store number), or null for a store not here.</summary>
    public string? CodeFor(int? region, int store) => Find(region, store)?.Code;

    /// <summary>
    /// <see cref="CodeFor"/>, saying also whether the store was found in its region (a legacy
    /// region set on it) or by its number alone (in any region).
    /// </summary>
    public (string Code, bool InRegion)? Find(int? region, int store) =>
        region is { } r && _inRegion.TryGetValue((r, store), out var code) ? (code, true)
        : _anyRegion.TryGetValue(store, out var any) ? (any, false)
        : null;

    public static SpiStoreMap Build(IEnumerable<SpiStore> stores)
    {
        var map = new SpiStoreMap();
        var all = stores.OrderBy(s => s.Code, StringComparer.Ordinal).ToList();
        // Numbers set by hand (or from the list) first, so they win over another store's default.
        foreach (var s in all.Where(s => s.LegacyStoreNumber is not null))
        {
            var (n, joinedRegion) = SpiQuery.SplitLegacy(s.LegacyStoreNumber!.Value);
            if (n == 0)
            {
                map._problems.Add($"{s.Code}'s legacy number {s.LegacyStoreNumber} has no store in its last three digits, so it is not read.");
                continue;
            }
            if ((s.LegacyRegionNumber ?? joinedRegion) is { } region)
            {
                if (map._inRegion.TryGetValue((region, n), out var other))
                    map._problems.Add($"{s.Code} and {other} both have legacy store {n} in region {region}, so {s.Code} is not read.");
                else
                    map.Claim(s.Code, n, () => map._inRegion[(region, n)] = s.Code);
            }
            else if (map._anyRegion.TryGetValue(n, out var other))
                map._problems.Add($"{s.Code} and {other} both have legacy store {n}, so {s.Code} is not read.");
            else
                map.Claim(s.Code, n, () => map._anyRegion[n] = s.Code);
        }
        foreach (var s in all.Where(s => s.LegacyStoreNumber is null))
        {
            if (SpiQuery.StoreNumberOf(s.Code) is not { } n)
                map._problems.Add($"{s.Code} has no number in its code, so it is not read: set its legacy number.");
            else if (n >= 1000)
                map._problems.Add($"{s.Code}'s number is longer than a legacy store number, so it is not read: set its legacy number.");
            else if (map._anyRegion.TryGetValue(n, out var other))
                map._problems.Add($"{s.Code} would be legacy store {n}, but that is {other}'s legacy number: set {s.Code}'s.");
            else
                map.Claim(s.Code, n, () => map._anyRegion[n] = s.Code);
        }
        return map;
    }

    private void Claim(string code, int number, Action add)
    {
        add();
        _numbers[code] = number;
    }
}

/// <summary>Reads the Benchmark and Actuals rows from SPi (read-only).</summary>
public interface ISpiReader
{
    /// <summary>True when SPi is set up for this upload type (a connection string and its view).</summary>
    bool IsConfigured(string type);

    /// <summary>
    /// The view's rows for these stores from <paramref name="from"/> to <paramref name="to"/>
    /// (both included), with each row's legacy store number turned into the store's code here.
    /// Throws <see cref="SpiException"/> for a setting that is wrong.
    /// </summary>
    Task<SpiExtract> ReadAsync(string type, DateOnly from, DateOnly to, SpiStoreMap stores, CancellationToken ct = default);
}

internal sealed class SpiReader(IOptions<SpiOptions> options) : ISpiReader
{
    public bool IsConfigured(string type) => SpiLayouts.For(type) is not null && options.Value.IsConfigured(type);

    public async Task<SpiExtract> ReadAsync(string type, DateOnly from, DateOnly to, SpiStoreMap stores, CancellationToken ct = default)
    {
        var settings = options.Value;
        var layout = SpiLayouts.For(type) ?? throw new SpiException($"SPi does not supply {type} rows.");
        if (!settings.IsConfigured(type))
            throw new SpiException($"SPi is not set up for {type}: set Roster:Spi:ConnectionString and the view name.");
        var view = settings.ViewFor(type)!;
        var regions = settings.RegionNumbers();
        SpiQuery.QuoteName(view); // a bad name fails before connecting
        if (settings.ConnectionProblem() is { } problem) throw new SpiException(problem);

        var lines = new List<string[]>();
        var otherRegion = 0;
        var regionsSeen = new Dictionary<string, SortedSet<int>>(StringComparer.Ordinal);
        var width = layout.Columns.Count;
        await using var connection = new SqlConnection(settings.ConnectionString);
        await connection.OpenAsync(ct);
        foreach (var batch in stores.StoreNumbers.Chunk(SpiQuery.StoresPerQuery))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = SpiQuery.Select(layout, view, batch.Length, regions.Count);
            command.CommandTimeout = Math.Max(1, settings.CommandTimeoutSeconds);
            SpiQuery.AddParameters(command, from, to, batch, regions);
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
            var values = new object[width + 1];
            while (await reader.ReadAsync(ct))
            {
                reader.GetValues(values); // in column order, as sequential access needs
                var region = SpiQuery.Number(values[width]);
                string? code = null;
                if (SpiQuery.Number(values[0]) is { } legacy)
                {
                    var (store, joinedRegion) = SpiQuery.SplitLegacy(legacy);
                    region = joinedRegion ?? region;
                    code = stores.CodeFor(region, store);
                }
                if (code is null)
                {
                    otherRegion++;
                    continue;
                }
                var cells = new string[width];
                cells[0] = code;
                for (var i = 1; i < width; i++) cells[i] = SpiQuery.Cell(values[i]);
                lines.Add(cells);
                if (region is { } r)
                {
                    if (!regionsSeen.TryGetValue(code, out var seen)) regionsSeen[code] = seen = [];
                    seen.Add(r);
                }
            }
        }
        return new SpiExtract(type, from, to, lines)
        {
            OtherRegionRows = otherRegion,
            SharedStores = [.. regionsSeen.Where(kv => kv.Value.Count > 1)
                .Select(kv => new SpiSharedStore(kv.Key, stores.LegacyNumberOf(kv.Key) ?? 0, [.. kv.Value]))],
        };
    }
}
