using Microsoft.Data.SqlClient;
using Npgsql;

namespace triaxis.DuckPg.Tests;

/// A column the dacpac declares NOT NULL is a rule about one row, held over the rows a statement
/// writes the way a declared `CHECK` is.
public class NotNullTests
{
    static readonly Dacpac.TableModel Codes = new("codes",
        [("code_id", "int"), ("label", "nvarchar"), ("slot", "int"), ("note", "nvarchar")], ["code_id"],
        Defaults: [("slot", "((1))")], Identity: ["code_id"], NotNull: ["code_id", "label", "slot"]);

    static TestLake Started(bool materialized = false, string file = "codes",
                            [System.Runtime.CompilerServices.CallerMemberName] string name = "")
    {
        var lake = new TestLake($"{name}{materialized}")
            .Json("base", file, """[{"code_id": 1, "label": "a", "slot": 1}, {"code_id": 2, "slot": 1}]""")
            .Stack("base")
            .WriteTo("local")
            .WithTds();
        Dacpac.Write(lake.At("schema", "test.dacpac"), Codes);
        lake.Config.Dacpac = lake.At("schema", "test.dacpac");
        if (materialized) lake.Materialized();
        return lake.Start();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ANullWrittenIntoSuchAColumnIsRefused(bool materialized)
    {
        using var lake = Started(materialized);

        var refused = Assert.Throws<PostgresException>(() =>
            lake.Execute("INSERT INTO lake.codes (code_id, label, slot) VALUES (3, NULL, 1)"));

        Assert.Equal("23502", refused.SqlState);
        Assert.Contains("column 'label'", refused.MessageText);
        Assert.Equal(2, lake.Query("SELECT code_id FROM lake.codes").Count);
    }

    /// The file names the table, and need not spell it as the dacpac does.
    [Fact]
    public void TheRuleHoldsWhateverTheCaseOfTheFile()
    {
        using var lake = Started(file: "Codes");

        Assert.Throws<PostgresException>(() =>
            lake.Execute("INSERT INTO lake.codes (code_id, label, slot) VALUES (3, NULL, 1)"));
    }

    /// A column left out holds what it defaults to, and one with no default holds a null.
    [Fact]
    public void AColumnLeftOutIsAskedAsWhatItDefaultsTo()
    {
        using var lake = Started();

        Assert.Equal(1, lake.Execute("INSERT INTO lake.codes (code_id, label) VALUES (3, 'c')"));
        Assert.Throws<PostgresException>(() => lake.Execute("INSERT INTO lake.codes (code_id, slot) VALUES (4, 1)"));
    }

    [Fact]
    public void AColumnThatAllowsNullsTakesOne()
    {
        using var lake = Started();

        Assert.Equal(1, lake.Execute("INSERT INTO lake.codes (code_id, label, slot, note) VALUES (3, 'c', 1, NULL)"));
    }

    /// The store fills an identity in, so leaving one out is not leaving it null.
    [Fact]
    public void AStoreGeneratedKeyIsNotAsked()
    {
        using var lake = Started();

        Assert.Equal(1, lake.Execute("INSERT INTO lake.codes (label) VALUES ('c')"));
    }

    /// A null a read layer already holds is served, and an update not assigning that column keeps it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ANullTheFilesHoldIsKept(bool materialized)
    {
        using var lake = Started(materialized);

        Assert.Equal(1, lake.Execute("UPDATE lake.codes SET note = 'x' WHERE code_id = 2"));
        Assert.Equal([""], lake.Query("SELECT label FROM lake.codes WHERE code_id = 2"));
    }

    /// An update is asked only about what it assigns.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUpdateAssigningANullIsRefused(bool materialized)
    {
        using var lake = Started(materialized);

        Assert.Throws<PostgresException>(() => lake.Execute("UPDATE lake.codes SET slot = NULL"));
        Assert.Equal(1, lake.Execute("UPDATE lake.codes SET note = 'x' WHERE code_id = 1"));
        Assert.Equal(["1", "1"], lake.Query("SELECT slot FROM lake.codes"));
    }

    [Fact]
    public void ATdsClientIsRefusedWith515()
    {
        using var lake = Started();
        using var connection = new SqlConnection(lake.SqlConnectionString());
        connection.Open();

        var refused = Assert.Throws<SqlException>(() =>
            new SqlCommand("INSERT INTO [codes] ([code_id], [label]) VALUES (3, NULL)", connection).ExecuteNonQuery());

        Assert.Equal(515, refused.Number);
        Assert.Contains("column does not allow nulls. INSERT fails.", refused.Message);
    }
}
