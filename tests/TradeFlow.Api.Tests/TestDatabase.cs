using Microsoft.Data.SqlClient;

namespace TradeFlow.Api.Tests;

internal sealed class TestDatabase : IDisposable
{
    private readonly string name = "TradeFlowTest_" + Guid.NewGuid().ToString("N");
    private readonly string master;
    public string Settings { get; }

    public TestDatabase()
    {
        SqlConnectionStringBuilder config = new(Environment.GetEnvironmentVariable("TRADEFLOW_TEST_SERVER") ?? Database.Local)
        {
            InitialCatalog = "master", Pooling = false
        };
        master = config.ConnectionString;
        config.InitialCatalog = name;
        Settings = config.ConnectionString;
        Execute(master, $"CREATE DATABASE [{name}]");
    }

    private static object? Execute(string settings, string sql)
    {
        using SqlConnection connection = new(settings);
        connection.Open();
        using SqlCommand command = new(sql, connection);
        return command.ExecuteScalar();
    }

    public int Count(string table) => (int)Execute(Settings, $"SELECT COUNT(*) FROM dbo.[{table}]")!;
    public void Change(string sql) => Execute(Settings, sql);
    public string Scalar(string sql) => (string)Execute(Settings, sql)!;

    // Only the randomly named database created by this instance is eligible for cleanup.
    public void Dispose() => Execute(master, $"DROP DATABASE [{name}]");
}
