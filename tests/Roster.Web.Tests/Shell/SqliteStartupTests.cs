// New: Roster:Data:Provider = Sqlite through the whole app: it makes its database file at
// start-up, with the reference rows, and serves pages from it without SQL Server.
using System.Net;
using Microsoft.Data.Sqlite;
using Roster.Web.Tests.Infrastructure;

namespace Roster.Web.Tests.Shell;

public sealed class SqliteStartupTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "roster-web-sqlite-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task With_Provider_Sqlite_the_app_makes_its_file_and_serves_the_sign_in_page()
    {
        var path = Path.Combine(_folder, "roster.db");
        await using (var app = new AppFactory("Development", new Dictionary<string, string?>
        {
            ["Auth:Mode"] = "Development",
            ["Roster:Data:Provider"] = "Sqlite",
            ["Roster:Data:SqlitePath"] = path,
        }))
        {
            var response = await app.Browser().GetAsync("/dev/sign-in");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        Assert.True(File.Exists(path));
        SqliteConnection.ClearAllPools();
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM positions;";
        Assert.True((long)(await command.ExecuteScalarAsync())! > 0, "the reference positions were not written");
    }
}
