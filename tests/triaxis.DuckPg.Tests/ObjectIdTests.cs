using Microsoft.Data.SqlClient;

namespace triaxis.DuckPg.Tests;

public class ObjectIdTests : IDisposable
{
    readonly TestLake lake = new TestLake("objects")
        .Json("base", "orders", """[{"id": 1}]""")
        .Stack("base")
        .WithTds();

    public ObjectIdTests()
    {
        Dacpac.Write(lake.At("schema", "test.dacpac"),
            [new Dacpac.TableModel("orders", [("id", "int")], ["id"])],
            [new Dacpac.ViewModel("vOrders", "SELECT [id] FROM [dbo].[orders]")], [],
            [new Dacpac.FunctionModel("Doubled", ["@n"], "int", "BEGIN RETURN @n * 2 END")]);
        lake.Config.Dacpac = lake.At("schema", "test.dacpac");
        lake.Start();
    }

    public void Dispose() => lake.Dispose();

    object? Scalar(string sql, params SqlParameter[] parameters)
    {
        using var connection = new SqlConnection(lake.SqlConnectionString());
        connection.Open();
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddRange(parameters);
        var value = command.ExecuteScalar();
        return value is DBNull ? null : value;
    }

    [Fact]
    public void APublishedNameHasAnId()
    {
        var id = Assert.IsType<int>(Scalar("SELECT OBJECT_ID('orders')"));

        Assert.Equal(id, Scalar("SELECT OBJECT_ID(N'[dbo].[orders]')"));
        Assert.NotNull(Scalar("SELECT OBJECT_ID('vOrders')"));
        Assert.NotNull(Scalar("SELECT OBJECT_ID('dbo.Doubled')"));
        Assert.NotEqual(id, Scalar("SELECT OBJECT_ID('vOrders')"));
    }

    [Fact]
    public void ANameNothingPublishesHasNone()
    {
        Assert.Null(Scalar("SELECT OBJECT_ID('missing')"));
        Assert.Null(Scalar("SELECT OBJECT_ID(NULL)"));
    }

    [Fact]
    public void ANameBoundAsAParameterResolves()
    {
        Assert.Equal(Scalar("SELECT OBJECT_ID('orders')"),
                     Scalar("SELECT OBJECT_ID(@name)", new SqlParameter("@name", "orders")));
    }

    [Fact]
    public void TheTypeNarrowsWhatAnswers()
    {
        Assert.NotNull(Scalar("SELECT OBJECT_ID('orders', 'U')"));
        Assert.Null(Scalar("SELECT OBJECT_ID('orders', 'V')"));
        Assert.NotNull(Scalar("SELECT OBJECT_ID('vOrders', N'V')"));
        Assert.NotNull(Scalar("SELECT OBJECT_ID('Doubled', 'FN')"));
    }
}
