using System.Runtime.CompilerServices;
using Microsoft.Data.SqlClient;

namespace triaxis.DuckPg.Tests;

/// `AT TIME ZONE` over a zone the data names, the way a default asks for a site's own wall
/// clock: SQL Server's zone names are Windows', and the zone is a column rather than a literal.
public class TimeZoneTests : IDisposable
{
    const string Zone = "Central Europe Standard Time";

    const string SiteClock = """
        COALESCE((
            SELECT TOP (1) CAST({0} AT TIME ZONE 'UTC' AT TIME ZONE z.name AS DATETIME)
            FROM dbo.sites s
            JOIN dbo.zones z ON z.id = s.zone_id
            ORDER BY s.id), GETDATE())
        """;

    readonly TestLake lake = Site("zones").Materialized().Start();

    /// Only the first note says when it was created.
    static TestLake Site([CallerMemberName] string name = "")
    {
        var lake = new TestLake(name)
            .Json("base", "zones", $$"""
                [{"id": 1, "name": "{{Zone}}"}, {"id": 2, "name": "Tokyo Standard Time"}]
                """)
            .Json("base", "sites", """[{"id": 1, "zone_id": 1}]""")
            .Json("base", "notes", """[{"id": 1, "Created": "2026-01-01T00:00:00"}, {"id": 10}]""")
            .Stack("base")
            .WriteTo("local")
            .WithTds();

        Dacpac.Write(lake.At("schema", "test.dacpac"),
            [
                new Dacpac.TableModel("zones", [("id", "int"), ("name", "nvarchar")], ["id"]),
                new Dacpac.TableModel("sites",
                    [("id", "int"), ("zone_id", "int"), ("Created", "datetime")], ["id"],
                    Defaults: [("Created", "([dbo].[SiteNow]())")], NotNull: ["Created"]),
                new Dacpac.TableModel("notes", [("id", "int"), ("Created", "datetime"), ("Touched", "datetime")], ["id"],
                    Defaults: [("Created", "([dbo].[SiteNow]())"), ("Touched", "([dbo].[SiteNow]())")],
                    NotNull: ["Created"]),
            ],
            [], [],
            [
                new Dacpac.FunctionModel("SiteNow", [], "datetime",
                    $"BEGIN\n    RETURN {string.Format(SiteClock, "SYSUTCDATETIME()")};\nEND"),
                new Dacpac.FunctionModel("SiteTime", ["@utc"], "datetime",
                    $"BEGIN\n    RETURN {string.Format(SiteClock, "@utc")};\nEND"),
            ]);
        lake.Config.Dacpac = lake.At("schema", "test.dacpac");
        return lake;
    }

    public void Dispose() => lake.Dispose();

    object? Scalar(string sql) => Scalar(lake, sql);

    static object? Scalar(TestLake lake, string sql)
    {
        using var connection = new SqlConnection(lake.SqlConnectionString());
        connection.Open();
        return new SqlCommand(sql, connection).ExecuteScalar();
    }

    static DateTime Local(DateTime utc, string zone = "Europe/Budapest") =>
        TimeZoneInfo.ConvertTimeBySystemTimeZoneId(utc, zone);

    static void AssertNow(object? value, string zone = "Europe/Budapest")
    {
        var now = Local(DateTime.UtcNow, zone);
        Assert.InRange(Assert.IsType<DateTime>(value), now.AddMinutes(-1), now.AddMinutes(1));
    }

    [Theory]
    [InlineData("2026-07-01 12:00", "2026-07-01 14:00")]
    [InlineData("2026-01-15 12:00", "2026-01-15 13:00")]
    public void AWindowsZoneConvertsInSummerAndInWinter(string utc, string local)
    {
        Assert.Equal(DateTime.Parse(local), Scalar(
            $"SELECT CAST(CAST('{utc}' AS datetime2) AT TIME ZONE 'UTC' AT TIME ZONE '{Zone}' AS datetime)"));
        Assert.Equal(DateTime.Parse(local), Scalar($"SELECT [dbo].[SiteTime](CAST('{utc}' AS datetime2))"));
    }

    [Fact]
    public void AValueWithoutAnOffsetIsGivenTheZones()
    {
        var zoned = Assert.IsType<DateTimeOffset>(Scalar(
            $"SELECT CAST('2026-07-01 14:00' AS datetime2) AT TIME ZONE '{Zone}'"));
        Assert.Equal(new DateTime(2026, 7, 1, 12, 0, 0), zoned.UtcDateTime);
    }

    /// CLDR's names are ICU's too, or a converted value would be quietly wrong.
    [Fact]
    public void EveryMappedZoneIsOneDuckDbKnows()
    {
        var known = lake.Query("SELECT name FROM pg_timezone_names()").ToHashSet();
        var mapped = System.Text.RegularExpressions.Regex.Matches(TimeZones.Macro, "': '([^']+)'").Select(m => m.Groups[1].Value);
        Assert.All(mapped, zone => Assert.Contains(zone, known));
    }

    [Fact]
    public void ANullZoneIsANull()
    {
        Assert.Equal(DBNull.Value, Scalar(
            "SELECT CAST(SYSUTCDATETIME() AS datetimeoffset) AT TIME ZONE CAST(NULL AS nvarchar(50))"));
    }

    /// The function reads tables, which DuckDB refuses in a column's DEFAULT, so the insert is what
    /// stamps it -- with or without an OUTPUT asking for it back.
    [Fact]
    public void ADefaultCallingItFillsTheRowAndItsOutput()
    {
        using var connection = new SqlConnection(lake.SqlConnectionString());
        connection.Open();
        var output = (DateTime)new SqlCommand(
            "INSERT INTO [notes] ([id]) OUTPUT INSERTED.[Created] VALUES (2)", connection).ExecuteScalar()!;

        new SqlCommand("INSERT INTO [notes] ([id]) VALUES (3)", connection).ExecuteNonQuery();

        Assert.InRange(output, Local(DateTime.UtcNow).AddMinutes(-1), Local(DateTime.UtcNow).AddMinutes(1));
        Assert.Equal(output, Scalar("SELECT [Created] FROM [notes] WHERE [id] = 2"));
        Assert.InRange((DateTime)Scalar("SELECT [Created] FROM [notes] WHERE [id] = 3")!, output, output.AddMinutes(1));
    }

    [Theory]
    [InlineData("views")]
    [InlineData("materialized")]
    [InlineData("lazy")]
    [InlineData("inlined")]
    [InlineData("cached")]
    [InlineData("stored")]
    public void ARowInAFileIsFilledToo(string published)
    {
        using var lake = Site($"{nameof(ARowInAFileIsFilledToo)}_{published}");
        switch (published)
        {
            case "materialized": lake.Materialized(); break;
            case "lazy": lake.Materialized().Lazily(); break;
            case "inlined": lake.Inlined(); break;
            case "cached": lake.Json("over", "notes", """[{"id": 11}]""").Stack("base", "over").WithCache(); break;
            case "stored": lake.Materialized().StoredAt(); break;
        }
        lake.Start();

        AssertNow(Scalar(lake, "SELECT [Created] FROM [notes] WHERE [id] = 10"));
        AssertNow(Scalar(lake, "SELECT [Created] FROM [sites]"));
        Assert.Equal(new DateTime(2026, 1, 1), Scalar(lake, "SELECT [Created] FROM [notes] WHERE [id] = 1"));
        // One answer for the run, or a table read twice would disagree with itself.
        Assert.Equal(Scalar(lake, "SELECT [Created] FROM [notes] WHERE [id] = 10"),
                     Scalar(lake, "SELECT [Created] FROM [notes] WHERE [id] = 10"));

        lake.Restart();
        AssertNow(Scalar(lake, "SELECT [Created] FROM [notes] WHERE [id] = 10"));
    }

    /// The fill is in the baseline as well as in the table, so it is not a change the run made; and a
    /// null somebody wrote is one.
    [Fact]
    public void AFillIsNotAWriteAndAWrittenNullIsNotAGap()
    {
        lake.Execute("INSERT INTO lake.notes (id, \"Touched\") VALUES (4, NULL)");
        lake.Restart();

        Assert.Equal(["4"], lake.Query($"SELECT id FROM read_parquet('{lake.At("local", "notes.parquet")}')"));
        Assert.False(File.Exists(lake.At("local", "sites.parquet")));
        Assert.Equal(DBNull.Value, Scalar("SELECT [Touched] FROM [notes] WHERE [id] = 4"));
        AssertNow(Scalar("SELECT [Touched] FROM [notes] WHERE [id] = 10"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheFillReadsWhatAPreviousRunWrote(bool materialized)
    {
        using var lake = Site($"{nameof(TheFillReadsWhatAPreviousRunWrote)}_{materialized}");
        lake.Config.Materialize = materialized;
        lake.Start();
        lake.Execute("UPDATE lake.\"sites\" SET \"zone_id\" = 2");
        lake.Restart();

        AssertNow(Scalar(lake, "SELECT [Created] FROM [notes] WHERE [id] = 10"), "Asia/Tokyo");
    }

    /// Served without the dacpac, whose other defaults DuckDB itself carries.
    [Fact]
    public void ABakedDatabaseCarriesItsRowsAndItsDefault()
    {
        using var lake = Site();
        lake.Config.Write = null;
        lake.Baked("baked.duckdb");

        lake.Config.Dacpac = null;
        lake.FromBase().WriteTo("local").Start();
        AssertNow(Scalar(lake, "SELECT [Created] FROM [notes] WHERE [id] = 10"));

        AssertNow(Scalar(lake, "INSERT INTO [notes] ([id]) OUTPUT INSERTED.[Created] VALUES (2)"));
        lake.Execute("INSERT INTO lake.notes (id) VALUES (3)");
        AssertNow(Scalar(lake, "SELECT [Created] FROM [notes] WHERE [id] = 3"));

        lake.Restart();
        AssertNow(Scalar(lake, "SELECT [Created] FROM [notes] WHERE [id] = 3"));
        Assert.Equal(["2", "3"], lake.Query(
            $"SELECT id FROM read_parquet('{lake.At("local", "notes.parquet")}') ORDER BY id"));
    }

    /// What the function cannot answer over the files it may answer by the time a row is written, so
    /// the default outlives the start that could not use it.
    [Fact]
    public void ADefaultWithNoAnswerAtTheStartStillStampsAnInsert()
    {
        using var lake = Site()
            .Json("base", "zones", """[{"id": 1, "name": "No Such Time"}]""");
        lake.Start();
        Assert.Contains(lake.Logged, m => m.Contains("fills no row a file leaves it out of"));
        Assert.Equal(DBNull.Value, Scalar(lake, "SELECT [Created] FROM [notes] WHERE [id] = 10"));

        lake.Execute($"UPDATE lake.\"zones\" SET \"name\" = '{Zone}'");
        AssertNow(Scalar(lake, "INSERT INTO [notes] ([id]) OUTPUT INSERTED.[Created] VALUES (2)"));
    }
}
